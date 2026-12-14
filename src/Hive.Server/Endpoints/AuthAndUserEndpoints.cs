using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text.Json;
using Hive.Contracts;
using Hive.Domain.Audit;
using Hive.Domain.Enrollment;
using Hive.Domain.Identity;
using Hive.Infrastructure.Repositories;
using Hive.Server.Authentication;
using Hive.Server.Middleware;
using Microsoft.Extensions.Options;

namespace Hive.Server.Endpoints;

public static class AuthAndUserEndpoints
{
    private const int MaxFailedLoginAttempts = 5;
    private static readonly TimeSpan LockoutDuration = TimeSpan.FromMinutes(15);

    public static RouteGroupBuilder MapAuthAndUserEndpoints(this RouteGroupBuilder api)
    {
        api.MapPost("/auth/login", Login)
            .AllowAnonymous();

        api.MapPost("/auth/refresh", Refresh)
            .AllowAnonymous();

        api.MapPost("/agent/user-sessions", CreateAgentVouchedSession)
            .RequireAuthorization(HiveAuthPolicies.DeviceOnly);

        api.MapPost("/auth/logout", Logout)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapPost("/auth/change-password", ChangePassword)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapGet("/users", ListUsers)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapPost("/users", CreateUser)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapPatch("/users/{id:guid}", UpdateUser)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapGet("/users/access", GetUserAccess)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapPut("/users/access/{userSid}", SetUserAccess)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        return api;
    }

    private static async Task<IResult> Login(
        LoginRequest request,
        HttpContext context,
        IUserAccountRepository userRepository,
        IAuditRepository auditRepository,
        JwtTokenService jwtTokenService,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Username) || string.IsNullOrWhiteSpace(request.Password))
        {
            return HiveApiEndpoints.ValidationProblem("Username and Password are required.");
        }

        var nowUtc = timeProvider.GetUtcNow();
        var correlationId = CorrelationIdMiddleware.GetCorrelationId(context);
        var normalizedUsername = UserAccount.NormalizeUsername(request.Username);
        var user = await userRepository.GetByUsernameAsync(request.Username, cancellationToken);

        if (user is null)
        {
            await auditRepository.AppendAsync(
                AuditEvent.Create(
                    "User",
                    normalizedUsername,
                    "UserLoginFailed",
                    "UserAccount",
                    "unknown",
                    "Failure",
                    null,
                    correlationId,
                    nowUtc,
                    JsonSerializer.Serialize(new { reason = "UserNotFound" })),
                cancellationToken);

            return HiveApiEndpoints.Problem(StatusCodes.Status401Unauthorized, "Invalid credentials", "Invalid username or password.");
        }

        if (!user.IsActive)
        {
            await auditRepository.AppendAsync(
                AuditEvent.Create(
                    "User",
                    user.SubjectId,
                    "UserLoginFailed",
                    "UserAccount",
                    user.UserId.ToString("D"),
                    "Failure",
                    null,
                    correlationId,
                    nowUtc,
                    JsonSerializer.Serialize(new { reason = "AccountDisabled" })),
                cancellationToken);

            return HiveApiEndpoints.Problem(StatusCodes.Status401Unauthorized, "Account disabled", "User account is disabled.");
        }

        if (user.IsLockedAt(nowUtc))
        {
            await auditRepository.AppendAsync(
                AuditEvent.Create(
                    "User",
                    user.SubjectId,
                    "UserLoginFailed",
                    "UserAccount",
                    user.UserId.ToString("D"),
                    "Locked",
                    null,
                    correlationId,
                    nowUtc,
                    JsonSerializer.Serialize(new { reason = "AccountLocked", lockedUntilUtc = user.LockedUntilUtc })),
                cancellationToken);

            return HiveApiEndpoints.Problem(
                StatusCodes.Status423Locked,
                "Account locked",
                "Account is temporarily locked due to repeated failed login attempts.");
        }

        if (!PasswordHasher.VerifyPassword(request.Password, user.PasswordHash))
        {
            var updatedAfterFailure = await userRepository.RecordLoginFailureAsync(
                user.UserId,
                MaxFailedLoginAttempts,
                LockoutDuration,
                nowUtc,
                cancellationToken);

            var isLockedNow = updatedAfterFailure is not null && updatedAfterFailure.IsLockedAt(nowUtc);

            await auditRepository.AppendAsync(
                AuditEvent.Create(
                    "User",
                    user.SubjectId,
                    "UserLoginFailed",
                    "UserAccount",
                    user.UserId.ToString("D"),
                    isLockedNow ? "Locked" : "Failure",
                    null,
                    correlationId,
                    nowUtc,
                    JsonSerializer.Serialize(new
                    {
                        failedLoginCount = updatedAfterFailure?.FailedLoginCount,
                        lockedUntilUtc = updatedAfterFailure?.LockedUntilUtc
                    })),
                cancellationToken);

            if (isLockedNow)
            {
                return HiveApiEndpoints.Problem(
                    StatusCodes.Status423Locked,
                    "Account locked",
                    "Account is temporarily locked due to repeated failed login attempts.");
            }

            return HiveApiEndpoints.Problem(StatusCodes.Status401Unauthorized, "Invalid credentials", "Invalid username or password.");
        }

        await userRepository.RecordLoginSuccessAsync(user.UserId, nowUtc, cancellationToken);

        var response = await IssueSessionTokensAsync(
            user,
            request.ClientLabel,
            nowUtc,
            userRepository,
            jwtTokenService,
            cancellationToken);

        await auditRepository.AppendAsync(
            AuditEvent.Create(
                "User",
                user.SubjectId,
                "UserLoginSucceeded",
                "UserAccount",
                user.UserId.ToString("D"),
                "Success",
                null,
                correlationId,
                nowUtc,
                string.IsNullOrWhiteSpace(request.ClientLabel)
                    ? null
                    : JsonSerializer.Serialize(new { clientLabel = request.ClientLabel.Trim() })),
            cancellationToken);

        return Results.Ok(response);
    }

    /// <summary>
    /// Agent-vouched sign-in: an enrolled device vouches for the Windows user on its local pipe. Roles come
    /// exclusively from <see cref="AdRoleMappingOptions"/>; a just-in-time <c>ad:&lt;SID&gt;</c> account is
    /// created or re-synced on every call so group changes take effect at the next sign-in.
    /// </summary>
    private static async Task<IResult> CreateAgentVouchedSession(
        AgentUserSessionRequest request,
        HttpContext context,
        IUserAccountRepository userRepository,
        IDeviceIdentityRepository identityRepository,
        IAuditRepository auditRepository,
        JwtTokenService jwtTokenService,
        IOptionsMonitor<AgentVouchedSignInOptions> vouchOptions,
        IOptionsMonitor<AdRoleMappingOptions> roleMappingOptions,
        IUserAccessRepository accessRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var options = vouchOptions.CurrentValue;
        if (!options.Enabled)
        {
            return HiveApiEndpoints.Problem(
                StatusCodes.Status404NotFound,
                "Agent-vouched sign-in disabled",
                "Agent-vouched sign-in is not enabled on this server.");
        }

        var deviceId = context.User.FindFirstValue(HiveClaimTypes.DeviceId) ?? "unknown";
        var deviceHostname = context.User.FindFirstValue(ClaimTypes.Name) ?? "unknown";
        var nowUtc = timeProvider.GetUtcNow();
        var correlationId = CorrelationIdMiddleware.GetCorrelationId(context);

        if (!AgentVouchedAccounts.IsValidAccountSid(request.UserSid))
        {
            return HiveApiEndpoints.ValidationProblem("UserSid must be a Windows account SID (S-1-5-21-...).");
        }

        var userSid = request.UserSid.Trim().ToUpperInvariant();
        var groupSids = (request.GroupSids ?? Array.Empty<string>())
            .Where(g => !string.IsNullOrWhiteSpace(g))
            .Select(g => g.Trim().ToUpperInvariant())
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        if (groupSids.Length > Math.Max(1, options.MaxGroupSids))
        {
            return HiveApiEndpoints.ValidationProblem($"At most {options.MaxGroupSids} group SIDs are accepted.");
        }

        if (groupSids.Any(g => !AgentVouchedAccounts.IsValidGroupSid(g)))
        {
            return HiveApiEndpoints.ValidationProblem("GroupSids must contain only Windows SIDs.");
        }

        // AD groups decide by default; an administrator's choice on the Users page wins.
        var accessOverride = await accessRepository.GetAsync(userSid, cancellationToken);
        var mapping = AdRoleMapper.ApplyOverride(
            AdRoleMapper.Map(roleMappingOptions.CurrentValue, userSid, groupSids),
            accessOverride?.Level);
        var username = AgentVouchedAccounts.UsernameFor(userSid);
        // The AD display name ("Luke Mulvaney") when the agent could read it, else DOMAIN\user.
        var displayName = AgentVouchedAccounts.ResolveDisplayName(
            DeviceIdentityEndpoints.CleanName(request.DisplayName) ?? request.AccountName, userSid);
        await identityRepository.UpsertDirectoryUsersAsync(
            [new DirectoryUser(
                userSid,
                DeviceIdentityEndpoints.CleanName(request.AccountName),
                DeviceIdentityEndpoints.CleanName(request.DisplayName),
                nowUtc)],
            cancellationToken);
        var existing = await userRepository.GetByUsernameAsync(username, cancellationToken);

        async Task AuditAsync(string action, string outcome, string targetId, object details) =>
            await auditRepository.AppendAsync(
                AuditEvent.Create(
                    "Device",
                    deviceId,
                    action,
                    "UserAccount",
                    targetId,
                    outcome,
                    null,
                    correlationId,
                    nowUtc,
                    JsonSerializer.Serialize(details)),
                cancellationToken);

        if (!mapping.HasAnyRole)
        {
            if (existing is not null)
            {
                // Removed from every mapped group: strip roles and kill outstanding sessions immediately.
                await userRepository.UpdateAsync(
                    existing.UserId, displayName, new HashSet<HiveRole>(), new HashSet<string>(), false,
                    null, null, null, nowUtc, cancellationToken);
                await userRepository.RevokeAllUserRefreshTokensAsync(existing.UserId, nowUtc, cancellationToken);
            }

            await AuditAsync(
                "UserVouchedSignInDenied",
                "Failure",
                existing?.UserId.ToString("D") ?? "unknown",
                new { reason = "NoMappedRoles", userSid, deviceHostname, groupCount = groupSids.Length });

            return HiveApiEndpoints.ForbiddenProblem("No Hive role is mapped to this Windows account or its groups.");
        }

        UserAccount? user;
        if (existing is null)
        {
            var candidate = new UserAccount(
                Guid.NewGuid(),
                username,
                UserAccount.NormalizeUsername(username),
                displayName,
                AgentVouchedAccounts.ExternalPasswordHashSentinel,
                mapping.Roles,
                mapping.SiteIds,
                mapping.AllSitesAccess,
                IsActive: true,
                MustChangePassword: false,
                FailedLoginCount: 0,
                LockedUntilUtc: null,
                CreatedAtUtc: nowUtc,
                UpdatedAtUtc: nowUtc);

            // A concurrent first sign-in may win the insert; fall back to re-syncing the winner's row.
            user = await userRepository.CreateAsync(candidate, cancellationToken)
                ? candidate
                : await userRepository.GetByUsernameAsync(username, cancellationToken);
            existing = ReferenceEquals(user, candidate) ? null : user;
        }
        else
        {
            user = existing;
        }

        if (user is null)
        {
            return HiveApiEndpoints.Problem(
                StatusCodes.Status500InternalServerError,
                "Provisioning failed",
                "The vouched user account could not be provisioned.");
        }

        if (existing is not null)
        {
            if (!existing.IsActive)
            {
                await AuditAsync(
                    "UserVouchedSignInDenied",
                    "Failure",
                    existing.UserId.ToString("D"),
                    new { reason = "AccountDisabled", userSid, deviceHostname });
                return HiveApiEndpoints.ForbiddenProblem("This Hive account has been disabled by an administrator.");
            }

            user = await userRepository.UpdateAsync(
                existing.UserId, displayName, mapping.Roles, mapping.SiteIds, mapping.AllSitesAccess,
                null, null, null, nowUtc, cancellationToken) ?? existing;
        }

        await userRepository.RecordLoginSuccessAsync(user.UserId, nowUtc, cancellationToken);

        var response = await IssueSessionTokensAsync(
            user,
            $"agent-vouched:{deviceHostname}",
            nowUtc,
            userRepository,
            jwtTokenService,
            cancellationToken);

        await AuditAsync(
            "UserVouchedSignInSucceeded",
            "Success",
            user.UserId.ToString("D"),
            new
            {
                userSid,
                deviceHostname,
                roles = user.Roles.Select(r => r.ToString()).OrderBy(r => r, StringComparer.Ordinal).ToArray(),
                allSitesAccess = user.AllSitesAccess
            });

        return Results.Ok(response);
    }

    private static async Task<IResult> Refresh(
        RefreshTokenRequest request,
        IUserAccountRepository userRepository,
        JwtTokenService jwtTokenService,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.RefreshToken))
        {
            return HiveApiEndpoints.Problem(StatusCodes.Status401Unauthorized, "Invalid refresh token", "Refresh token is required.");
        }

        var nowUtc = timeProvider.GetUtcNow();
        var tokenHash = EnrollmentTokenHasher.ComputeSha256Hex(request.RefreshToken);
        var existingToken = await userRepository.GetRefreshTokenByHashAsync(tokenHash, cancellationToken);

        if (existingToken is null || !existingToken.IsActiveAt(nowUtc))
        {
            return HiveApiEndpoints.Problem(StatusCodes.Status401Unauthorized, "Invalid refresh token", "Refresh token is invalid, expired, or revoked.");
        }

        var user = await userRepository.GetByIdAsync(existingToken.UserId, cancellationToken);
        if (user is null || !user.IsActive)
        {
            return HiveApiEndpoints.Problem(StatusCodes.Status401Unauthorized, "Account disabled", "User account is missing or disabled.");
        }

        if (!await userRepository.RevokeRefreshTokenAsync(tokenHash, nowUtc, cancellationToken))
        {
            return HiveApiEndpoints.Problem(StatusCodes.Status401Unauthorized, "Refresh token replay", "Refresh token has already been used.");
        }

        var response = await IssueSessionTokensAsync(
            user,
            existingToken.ClientLabel,
            nowUtc,
            userRepository,
            jwtTokenService,
            cancellationToken);

        return Results.Ok(response);
    }

    private static async Task<IResult> Logout(
        LogoutRequest? request,
        HttpContext context,
        IUserAccountRepository userRepository,
        IAuditRepository auditRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        if (!TryGetCallerUserId(context.User, out var userId))
        {
            return HiveApiEndpoints.Problem(StatusCodes.Status401Unauthorized, "Unauthorized", "Caller user identity is invalid.");
        }

        var nowUtc = timeProvider.GetUtcNow();
        var actor = context.User.ToActorIdentity();

        if (!string.IsNullOrWhiteSpace(request?.RefreshToken))
        {
            var tokenHash = EnrollmentTokenHasher.ComputeSha256Hex(request.RefreshToken);
            var existingToken = await userRepository.GetRefreshTokenByHashAsync(tokenHash, cancellationToken);
            if (existingToken is not null && existingToken.UserId == userId)
            {
                await userRepository.RevokeRefreshTokenAsync(tokenHash, nowUtc, cancellationToken);
            }
        }
        else
        {
            await userRepository.RevokeAllUserRefreshTokensAsync(userId, nowUtc, cancellationToken);
        }

        await auditRepository.AppendAsync(
            AuditEvent.Create(
                "User",
                actor.UserSid,
                "UserLoggedOut",
                "UserAccount",
                userId.ToString("D"),
                "Success",
                null,
                CorrelationIdMiddleware.GetCorrelationId(context),
                nowUtc),
            cancellationToken);

        return Results.NoContent();
    }

    private static async Task<IResult> ChangePassword(
        ChangePasswordRequest request,
        HttpContext context,
        IUserAccountRepository userRepository,
        IAuditRepository auditRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        if (!TryGetCallerUserId(context.User, out var userId))
        {
            return HiveApiEndpoints.Problem(StatusCodes.Status401Unauthorized, "Unauthorized", "Caller user identity is invalid.");
        }

        if (string.IsNullOrWhiteSpace(request.CurrentPassword))
        {
            return HiveApiEndpoints.ValidationProblem("CurrentPassword is required.");
        }

        var user = await userRepository.GetByIdAsync(userId, cancellationToken);
        if (user is null || !user.IsActive)
        {
            return HiveApiEndpoints.Problem(StatusCodes.Status401Unauthorized, "Unauthorized", "User account is missing or disabled.");
        }

        if (!PasswordHasher.VerifyPassword(request.CurrentPassword, user.PasswordHash))
        {
            return HiveApiEndpoints.Problem(StatusCodes.Status401Unauthorized, "Invalid password", "Current password is incorrect.");
        }

        var (isValid, error) = PasswordPolicy.Validate(request.NewPassword);
        if (!isValid)
        {
            return HiveApiEndpoints.ValidationProblem(error ?? "NewPassword does not meet password policy requirements.");
        }

        var nowUtc = timeProvider.GetUtcNow();
        var newHash = PasswordHasher.HashPassword(request.NewPassword);

        await userRepository.UpdateAsync(
            userId,
            displayName: null,
            roles: null,
            allowedSiteIds: null,
            allSitesAccess: null,
            isActive: null,
            newPasswordHash: newHash,
            mustChangePassword: false,
            updatedAtUtc: nowUtc,
            ct: cancellationToken);

        await userRepository.RevokeAllUserRefreshTokensAsync(userId, nowUtc, cancellationToken);

        var actor = context.User.ToActorIdentity();
        await auditRepository.AppendAsync(
            AuditEvent.Create(
                "User",
                actor.UserSid,
                "UserPasswordChanged",
                "UserAccount",
                userId.ToString("D"),
                "Success",
                null,
                CorrelationIdMiddleware.GetCorrelationId(context),
                nowUtc),
            cancellationToken);

        return Results.NoContent();
    }

    private static async Task<IResult> ListUsers(
        HttpContext context,
        IUserAccountRepository userRepository,
        IDeviceIdentityRepository identityRepository,
        CancellationToken cancellationToken)
    {
        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanManageUsers(actor))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to manage user accounts.");
        }

        var users = await userRepository.ListAsync(cancellationToken);
        var directory = await identityRepository.ListDirectoryUsersAsync(cancellationToken);
        return Results.Ok(users
            .Select(u => ToUserAccountDto(u) with
            {
                AccountName = directory.TryGetValue(u.SubjectId, out var entry)
                    ? DeviceIdentityEndpoints.ShortAccountName(entry.AccountName)
                    : null
            })
            .ToArray());
    }

    private static async Task<IResult> CreateUser(
        CreateUserRequest request,
        HttpContext context,
        IUserAccountRepository userRepository,
        IAuditRepository auditRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanManageUsers(actor))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to create user accounts.");
        }

        if (string.IsNullOrWhiteSpace(request.Username) || string.IsNullOrWhiteSpace(request.DisplayName))
        {
            return HiveApiEndpoints.ValidationProblem("Username and DisplayName are required.");
        }

        if (AgentVouchedAccounts.IsReservedUsername(request.Username))
        {
            return HiveApiEndpoints.ValidationProblem(
                $"Usernames starting with '{AgentVouchedAccounts.UsernamePrefix}' are reserved for Windows (agent-vouched) accounts.");
        }

        var (isValidPassword, passwordError) = PasswordPolicy.Validate(request.InitialPassword);
        if (!isValidPassword)
        {
            return HiveApiEndpoints.ValidationProblem(passwordError ?? "InitialPassword does not meet password policy requirements.");
        }

        if (!TryParseRoles(request.Roles, out var roles, out var roleError))
        {
            return HiveApiEndpoints.ValidationProblem(roleError!);
        }

        var allowedSites = (request.AllowedSiteIds ?? Array.Empty<string>())
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var nowUtc = timeProvider.GetUtcNow();
        var newUser = new UserAccount(
            Guid.NewGuid(),
            request.Username.Trim(),
            UserAccount.NormalizeUsername(request.Username),
            request.DisplayName.Trim(),
            PasswordHasher.HashPassword(request.InitialPassword),
            roles,
            allowedSites,
            request.AllSitesAccess,
            IsActive: true,
            MustChangePassword: true,
            FailedLoginCount: 0,
            LockedUntilUtc: null,
            CreatedAtUtc: nowUtc,
            UpdatedAtUtc: nowUtc);

        if (!await userRepository.CreateAsync(newUser, cancellationToken))
        {
            return HiveApiEndpoints.Problem(
                StatusCodes.Status409Conflict,
                "Duplicate username",
                $"A user account with username '{newUser.Username}' already exists.");
        }

        await auditRepository.AppendAsync(
            AuditEvent.Create(
                "User",
                actor.UserSid,
                "UserAccountCreated",
                "UserAccount",
                newUser.UserId.ToString("D"),
                "Success",
                null,
                CorrelationIdMiddleware.GetCorrelationId(context),
                nowUtc,
                JsonSerializer.Serialize(new
                {
                    username = newUser.Username,
                    roles = newUser.Roles.Select(r => r.ToString()).OrderBy(r => r, StringComparer.Ordinal).ToArray(),
                    allSitesAccess = newUser.AllSitesAccess
                })),
            cancellationToken);

        return Results.Created(
            $"{ProtocolConstants.ApiPrefix}/users/{newUser.UserId:D}",
            ToUserAccountDto(newUser));
    }

    private static async Task<IResult> UpdateUser(
        Guid id,
        UpdateUserRequest request,
        HttpContext context,
        IUserAccountRepository userRepository,
        IAuditRepository auditRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanManageUsers(actor))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to update user accounts.");
        }

        if (request.DisplayName is not null && string.IsNullOrWhiteSpace(request.DisplayName))
        {
            return HiveApiEndpoints.ValidationProblem("DisplayName cannot be empty.");
        }

        HashSet<HiveRole>? parsedRoles = null;
        if (request.Roles is not null)
        {
            if (!TryParseRoles(request.Roles, out parsedRoles, out var roleError))
            {
                return HiveApiEndpoints.ValidationProblem(roleError!);
            }
        }

        HashSet<string>? parsedSites = request.AllowedSiteIds?
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var nowUtc = timeProvider.GetUtcNow();
        var updated = await userRepository.UpdateAsync(
            id,
            request.DisplayName?.Trim(),
            parsedRoles,
            parsedSites,
            request.AllSitesAccess,
            request.IsActive,
            newPasswordHash: null,
            mustChangePassword: null,
            updatedAtUtc: nowUtc,
            ct: cancellationToken);

        if (updated is null)
        {
            return HiveApiEndpoints.Problem(StatusCodes.Status404NotFound, "User not found", $"User '{id}' was not found.");
        }

        if (request.IsActive == false)
        {
            await userRepository.RevokeAllUserRefreshTokensAsync(id, nowUtc, cancellationToken);
        }

        await auditRepository.AppendAsync(
            AuditEvent.Create(
                "User",
                actor.UserSid,
                "UserAccountUpdated",
                "UserAccount",
                updated.UserId.ToString("D"),
                "Success",
                null,
                CorrelationIdMiddleware.GetCorrelationId(context),
                nowUtc,
                JsonSerializer.Serialize(new
                {
                    isActive = updated.IsActive,
                    roles = updated.Roles.Select(r => r.ToString()).OrderBy(r => r, StringComparer.Ordinal).ToArray(),
                    allSitesAccess = updated.AllSitesAccess
                })),
            cancellationToken);

        return Results.Ok(ToUserAccountDto(updated));
    }

    private static async Task<IResult> GetUserAccess(
        HttpContext context,
        IOptionsMonitor<AdRoleMappingOptions> roleMappingOptions,
        IUserAccessRepository accessRepository,
        CancellationToken cancellationToken)
    {
        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanManageUsers(actor))
        {
            return HiveApiEndpoints.ForbiddenProblem("Only administrators can manage who has access.");
        }

        string[] SidsFor(HiveRole role) =>
            roleMappingOptions.CurrentValue.RoleGroupMappings
                .Where(m => Enum.TryParse<HiveRole>(m.Key, ignoreCase: true, out var r) && r == role)
                .SelectMany(m => m.Value)
                .Where(v => !string.IsNullOrWhiteSpace(v))
                .Select(v => v.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

        var overrides = await accessRepository.ListAsync(cancellationToken);
        return Results.Ok(new UserAccessOverviewDto(
            SidsFor(HiveRole.Administrator),
            SidsFor(HiveRole.Examiner),
            overrides.Select(ToAccessDto).OrderBy(o => o.DisplayName ?? o.AccountName ?? o.UserSid, StringComparer.OrdinalIgnoreCase).ToArray(),
            actor.WindowsSid ?? actor.UserSid));
    }

    private static async Task<IResult> SetUserAccess(
        string userSid,
        SetUserAccessRequest request,
        HttpContext context,
        IUserAccessRepository accessRepository,
        IUserAccountRepository userRepository,
        IAuditRepository auditRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanManageUsers(actor))
        {
            return HiveApiEndpoints.ForbiddenProblem("Only administrators can change who has access.");
        }

        userSid = userSid.Trim();
        if (!userSid.StartsWith("S-1-5-21-", StringComparison.OrdinalIgnoreCase))
        {
            return HiveApiEndpoints.ValidationProblem("Choose a CCU domain account (S-1-5-21-...).");
        }

        // Nobody can lock themselves out: another administrator must change your access.
        if (string.Equals(userSid, actor.WindowsSid, StringComparison.OrdinalIgnoreCase))
        {
            return HiveApiEndpoints.Problem(
                StatusCodes.Status409Conflict, "That's you", "Ask another administrator to change your own access.");
        }

        var requested = request.Level?.Trim() ?? "";
        UserAccessLevel? level;
        if (string.Equals(requested, "Default", StringComparison.OrdinalIgnoreCase))
        {
            level = null;
        }
        else if (Enum.TryParse<UserAccessLevel>(requested, ignoreCase: true, out var parsed) && Enum.IsDefined(parsed))
        {
            level = parsed;
        }
        else
        {
            return HiveApiEndpoints.ValidationProblem("Level must be Administrator, User or Default.");
        }

        var nowUtc = timeProvider.GetUtcNow();
        var accountName = DeviceIdentityEndpoints.CleanName(request.AccountName);
        var displayName = DeviceIdentityEndpoints.CleanName(request.DisplayName);
        var previous = await accessRepository.GetAsync(userSid, cancellationToken);
        if (level is { } chosen)
        {
            await accessRepository.UpsertAsync(
                new UserAccessOverride(userSid, chosen, accountName, displayName, actor.UserSid, nowUtc), cancellationToken);
        }
        else
        {
            await accessRepository.RemoveAsync(userSid, cancellationToken);
        }

        // Already signed in to Hive: change their account now. Losing administrator also ends their sessions so it
        // applies at once (the app signs them in again through the agent, with the new access).
        var account = await userRepository.GetByUsernameAsync(AgentVouchedAccounts.UsernameFor(userSid), cancellationToken);
        if (account is not null && level is { } apply)
        {
            var roles = new HashSet<HiveRole>(account.Roles);
            if (apply == UserAccessLevel.Administrator)
            {
                roles.Add(HiveRole.Administrator);
            }
            else
            {
                roles.Remove(HiveRole.Administrator);
                roles.Add(HiveRole.Examiner);
            }

            await userRepository.UpdateAsync(
                account.UserId, null, roles, null, allSitesAccess: true, isActive: null,
                newPasswordHash: null, mustChangePassword: null, updatedAtUtc: nowUtc, ct: cancellationToken);
        }

        if (account is not null && (level != UserAccessLevel.Administrator))
        {
            await userRepository.RevokeAllUserRefreshTokensAsync(account.UserId, nowUtc, cancellationToken);
        }

        await auditRepository.AppendAsync(
            AuditEvent.Create(
                "User",
                actor.UserSid,
                "UserAccessChanged",
                "WindowsAccount",
                userSid,
                "Success",
                null,
                CorrelationIdMiddleware.GetCorrelationId(context),
                nowUtc,
                JsonSerializer.Serialize(new
                {
                    account = accountName,
                    displayName,
                    from = previous?.Level.ToString() ?? "Default",
                    to = level?.ToString() ?? "Default"
                })),
            cancellationToken);

        var overrides = await accessRepository.ListAsync(cancellationToken);
        return Results.Ok(overrides.FirstOrDefault(o => string.Equals(o.UserSid, userSid, StringComparison.OrdinalIgnoreCase)) is { } saved
            ? ToAccessDto(saved)
            : new UserAccessOverrideDto(userSid, "Default", accountName, displayName, actor.UserSid, nowUtc));
    }

    private static UserAccessOverrideDto ToAccessDto(UserAccessOverride o) =>
        new(o.UserSid, o.Level.ToString(), o.AccountName, o.DisplayName, o.UpdatedBySid, o.UpdatedAtUtc);

    private static async Task<LoginResponse> IssueSessionTokensAsync(
        UserAccount user,
        string? clientLabel,
        DateTimeOffset nowUtc,
        IUserAccountRepository userRepository,
        JwtTokenService jwtTokenService,
        CancellationToken cancellationToken)
    {
        var issuedJwt = jwtTokenService.CreateAccessToken(user);

        var rawRefreshToken = EnrollmentTokenHasher.GenerateRawToken();
        var refreshHash = EnrollmentTokenHasher.ComputeSha256Hex(rawRefreshToken);
        var refreshDays = Math.Clamp(jwtTokenService.CurrentOptions.RefreshTokenDays, 1, 90);
        var refreshExpiresAtUtc = nowUtc.AddDays(refreshDays);

        var refreshRecord = new UserRefreshToken(
            Guid.NewGuid(),
            user.UserId,
            refreshHash,
            string.IsNullOrWhiteSpace(clientLabel) ? null : clientLabel.Trim(),
            nowUtc,
            refreshExpiresAtUtc,
            null);

        await userRepository.CreateRefreshTokenAsync(refreshRecord, cancellationToken);

        var me = new MeResponse(
            user.SubjectId,
            user.DisplayName,
            user.Roles.Select(r => r.ToString()).OrderBy(r => r, StringComparer.Ordinal).ToArray(),
            user.AllowedSiteIds.OrderBy(s => s, StringComparer.OrdinalIgnoreCase).ToArray(),
            user.AllSitesAccess,
            AgentVouchedAccounts.WindowsSidFor(user.Username));

        return new LoginResponse(
            issuedJwt.Token,
            issuedJwt.ExpiresAtUtc,
            rawRefreshToken,
            refreshExpiresAtUtc,
            user.MustChangePassword,
            me);
    }

    private static bool TryParseRoles(
        IReadOnlyList<string>? rawRoles,
        out HashSet<HiveRole> roles,
        out string? errorMessage)
    {
        roles = new HashSet<HiveRole>();
        errorMessage = null;

        if (rawRoles is null)
        {
            return true;
        }

        foreach (var rawRole in rawRoles)
        {
            if (string.IsNullOrWhiteSpace(rawRole) || !Enum.TryParse<HiveRole>(rawRole.Trim(), ignoreCase: true, out var parsed))
            {
                errorMessage = $"Unknown role '{rawRole}'.";
                return false;
            }

            roles.Add(parsed);
        }

        return true;
    }

    private static bool TryGetCallerUserId(ClaimsPrincipal principal, out Guid userId)
    {
        var sub = principal.FindFirstValue(JwtRegisteredClaimNames.Sub)
            ?? principal.FindFirstValue(ClaimTypes.NameIdentifier);
        if (Guid.TryParse(sub, out userId))
        {
            return true;
        }

        var userSid = principal.FindFirstValue(HiveClaimTypes.UserSid);
        if (!string.IsNullOrWhiteSpace(userSid) &&
            userSid.StartsWith("hive-user:", StringComparison.OrdinalIgnoreCase) &&
            Guid.TryParse(userSid["hive-user:".Length..], out userId))
        {
            return true;
        }

        userId = Guid.Empty;
        return false;
    }

    private static UserAccountDto ToUserAccountDto(UserAccount user) =>
        new(
            user.UserId,
            user.Username,
            user.DisplayName,
            user.Roles.Select(r => r.ToString()).OrderBy(r => r, StringComparer.Ordinal).ToArray(),
            user.AllowedSiteIds.OrderBy(s => s, StringComparer.OrdinalIgnoreCase).ToArray(),
            user.AllSitesAccess,
            user.IsActive,
            user.MustChangePassword,
            user.CreatedAtUtc);
}
