using System.Text.Json;
using System.Text.RegularExpressions;
using Hive.Contracts;
using Hive.Domain.Audit;
using Hive.Domain.Devices;
using Hive.Domain.Enrollment;
using Hive.Domain.Identity;
using Hive.Infrastructure.Repositories;
using Hive.Server.Authentication;
using Hive.Server.Middleware;
using Hive.Server.Services;

namespace Hive.Server.Endpoints;

/// <summary>
/// Device aliases, automatic assignment to the most frequent signed-in user, and the directory of Windows
/// account / display names reported by agents.
/// </summary>
public static partial class DeviceIdentityEndpoints
{
    public const string AutoAssignmentActor = "auto-assignment";

    /// <summary>Sign-ins older than this do not count towards automatic assignment.</summary>
    public static readonly TimeSpan AssignmentWindow = TimeSpan.FromDays(30);

    private const int MaxAliasLength = 64;
    private const int MaxNameLength = 256;
    private const int MaxReportedUsers = 32;

    public static RouteGroupBuilder MapDeviceIdentityEndpoints(this RouteGroupBuilder api)
    {
        api.MapPut("/agent/sign-ins", ReportSignIns)
            .RequireAuthorization(HiveAuthPolicies.DeviceOnly);

        api.MapPut("/workstations/{id:guid}/profile", UpdateProfile)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        return api;
    }

    /// <summary>"CCU\48348" → "48348".</summary>
    public static string? ShortAccountName(string? accountName)
    {
        if (string.IsNullOrWhiteSpace(accountName))
        {
            return null;
        }

        var trimmed = accountName.Trim();
        var slash = trimmed.LastIndexOf('\\');
        return slash >= 0 && slash < trimmed.Length - 1 ? trimmed[(slash + 1)..] : trimmed;
    }

    internal static string? CleanName(string? value)
    {
        var trimmed = value?.Trim();
        return string.IsNullOrEmpty(trimmed) || trimmed.Length > MaxNameLength || trimmed.Any(char.IsControl)
            ? null
            : trimmed;
    }

    private static async Task<IResult> ReportSignIns(
        AgentSignInReportRequest? request,
        HttpContext context,
        IDeviceRepository deviceRepository,
        IDeviceIdentityRepository identityRepository,
        IAuditRepository auditRepository,
        IOutboxRepository outboxRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var actor = context.User.ToActorIdentity();
        if (!actor.IsDevice || actor.DeviceId is not Guid deviceId || !ScopeAuthorizationService.CanSendHeartbeat(actor, deviceId))
        {
            return HiveApiEndpoints.ForbiddenProblem("Valid device certificate authentication is required.");
        }

        var device = await deviceRepository.GetByIdAsync(deviceId, cancellationToken);
        if (device is null || device.EnrollmentState != EnrollmentState.Active)
        {
            return HiveApiEndpoints.ForbiddenProblem("Device is not active.");
        }

        var users = request?.Users ?? [];
        if (users.Count > MaxReportedUsers)
        {
            return HiveApiEndpoints.ValidationProblem($"At most {MaxReportedUsers} signed-in users are accepted.");
        }

        if (users.Any(u => !AgentVouchedAccounts.IsValidAccountSid(u.UserSid)))
        {
            return HiveApiEndpoints.ValidationProblem("UserSid must be a Windows account SID (S-1-5-21-...).");
        }

        var nowUtc = timeProvider.GetUtcNow();
        await identityRepository.UpsertDirectoryUsersAsync(
            users
                .Select(u => new DirectoryUser(
                    u.UserSid.Trim().ToUpperInvariant(),
                    CleanName(u.AccountName),
                    CleanName(u.DisplayName),
                    nowUtc))
                .ToArray(),
            cancellationToken);

        // A logon time in the future (clock skew) or missing is ignored for counting.
        var signIns = users
            .Where(u => u.LogonAtUtc is { } at && at <= nowUtc.AddMinutes(5))
            .Select(u => new ObservedSignIn(u.UserSid.Trim().ToUpperInvariant(), u.LogonAtUtc!.Value))
            .DistinctBy(s => (s.UserSid, s.LogonAtUtc))
            .ToArray();
        await identityRepository.RecordSignInsAsync(deviceId, signIns, nowUtc, cancellationToken);

        await RefreshAutomaticAssignmentAsync(
            device,
            deviceRepository,
            identityRepository,
            auditRepository,
            outboxRepository,
            nowUtc,
            CorrelationIdMiddleware.GetCorrelationId(context),
            cancellationToken);

        return Results.NoContent();
    }

    /// <summary>
    /// Assigns the device to the user with the most sign-ins in the last 30 days (latest sign-in breaks ties),
    /// unless an administrator set the assignment manually.
    /// </summary>
    internal static async Task RefreshAutomaticAssignmentAsync(
        Device device,
        IDeviceRepository deviceRepository,
        IDeviceIdentityRepository identityRepository,
        IAuditRepository auditRepository,
        IOutboxRepository outboxRepository,
        DateTimeOffset nowUtc,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var profile = await identityRepository.GetProfileAsync(device.DeviceId, cancellationToken)
            ?? DeviceProfile.Default(device.DeviceId);
        if (!string.Equals(profile.AssignmentMode, DeviceAssignmentModes.Automatic, StringComparison.Ordinal))
        {
            return;
        }

        var counts = await identityRepository.CountSignInsAsync(device.DeviceId, nowUtc - AssignmentWindow, cancellationToken);
        var top = counts.FirstOrDefault();
        if (top is null || string.Equals(top.UserSid, device.AssignedUserSid, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var result = await deviceRepository.UpdateAssignmentAsync(
            device.DeviceId,
            device.AssetNumber,
            top.UserSid,
            AutoAssignmentActor,
            device.RowVersion,
            nowUtc,
            cancellationToken);
        if (result.Status != AssignmentUpdateStatus.Success || result.Device is null)
        {
            return; // A concurrent change wins; the next report re-evaluates.
        }

        var updated = result.Device;
        await auditRepository.AppendAsync(
            AuditEvent.Create(
                "System",
                AutoAssignmentActor,
                "WorkstationAssignmentUpdated",
                "Device",
                updated.DeviceId.ToString("D"),
                "Success",
                updated.SiteId,
                correlationId,
                nowUtc,
                JsonSerializer.Serialize(new
                {
                    automatic = true,
                    previousUserSid = device.AssignedUserSid,
                    assignedUserSid = updated.AssignedUserSid,
                    signInsInWindow = top.SignIns,
                    windowDays = (int)AssignmentWindow.TotalDays
                })),
            cancellationToken);

        await outboxRepository.EnqueueAsync(
            new OutboxEventRecord(
                Guid.NewGuid(),
                "WorkstationAssignmentUpdated",
                updated.DeviceId,
                updated.RowVersion,
                updated.SiteId,
                updated.AssignedUserSid,
                nowUtc),
            cancellationToken);
    }

    private static async Task<IResult> UpdateProfile(
        Guid id,
        UpdateDeviceProfileRequest? request,
        HttpContext context,
        IDeviceRepository deviceRepository,
        IDeviceIdentityRepository identityRepository,
        IAuditRepository auditRepository,
        IOutboxRepository outboxRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var device = await deviceRepository.GetByIdAsync(id, cancellationToken);
        if (device is null)
        {
            return HiveApiEndpoints.Problem(StatusCodes.Status404NotFound, "Workstation not found", $"Workstation '{id}' was not found.");
        }

        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanManageAssignment(actor, device.SiteId))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to manage workstations in this site.");
        }

        if (request is null)
        {
            return HiveApiEndpoints.ValidationProblem("A request body is required.");
        }

        var current = await identityRepository.GetProfileAsync(id, cancellationToken) ?? DeviceProfile.Default(id);

        var alias = current.Alias;
        if (request.UpdateAlias)
        {
            alias = string.IsNullOrWhiteSpace(request.Alias) ? null : request.Alias.Trim();
            if (alias is not null && (alias.Length > MaxAliasLength || !AliasRegex().IsMatch(alias)))
            {
                return HiveApiEndpoints.ValidationProblem(
                    $"Alias must be 1-{MaxAliasLength} characters of letters, digits, spaces, and - _ . ( ) # /.");
            }
        }

        var mode = current.AssignmentMode;
        if (request.AssignmentMode is not null && !DeviceAssignmentModes.TryNormalize(request.AssignmentMode, out mode))
        {
            return HiveApiEndpoints.ValidationProblem("AssignmentMode must be \"Automatic\" or \"Manual\".");
        }

        var nowUtc = timeProvider.GetUtcNow();
        var saved = await identityRepository.UpsertProfileAsync(
            new DeviceProfile(id, alias, mode, actor.UserSid, nowUtc),
            cancellationToken);

        var correlationId = CorrelationIdMiddleware.GetCorrelationId(context);
        await auditRepository.AppendAsync(
            AuditEvent.Create(
                "User",
                actor.UserSid,
                "WorkstationProfileUpdated",
                "Device",
                id.ToString("D"),
                "Success",
                device.SiteId,
                correlationId,
                nowUtc,
                JsonSerializer.Serialize(new
                {
                    hostname = device.Hostname,
                    previousAlias = current.Alias,
                    alias = saved.Alias,
                    previousAssignmentMode = current.AssignmentMode,
                    assignmentMode = saved.AssignmentMode
                })),
            cancellationToken);

        // Switching back to automatic applies the most frequent user straight away.
        if (saved.AssignmentMode == DeviceAssignmentModes.Automatic && current.AssignmentMode != DeviceAssignmentModes.Automatic)
        {
            await RefreshAutomaticAssignmentAsync(
                device, deviceRepository, identityRepository, auditRepository, outboxRepository, nowUtc, correlationId, cancellationToken);
        }

        var refreshed = await deviceRepository.GetByIdAsync(id, cancellationToken) ?? device;
        await outboxRepository.EnqueueAsync(
            new OutboxEventRecord(
                Guid.NewGuid(),
                "WorkstationAssignmentUpdated",
                refreshed.DeviceId,
                refreshed.RowVersion,
                refreshed.SiteId,
                refreshed.AssignedUserSid,
                nowUtc),
            cancellationToken);

        return Results.Ok(new { alias = saved.Alias, assignmentMode = saved.AssignmentMode, assignedUserSid = refreshed.AssignedUserSid });
    }

    [GeneratedRegex(@"^[\p{L}\p{N} _\-\.\(\)#/]+$")]
    private static partial Regex AliasRegex();
}
