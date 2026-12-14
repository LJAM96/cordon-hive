namespace Hive.Contracts;

public sealed record LoginRequest(
    string Username,
    string Password,
    string? ClientLabel = null);

public sealed record LoginResponse(
    string AccessToken,
    DateTimeOffset AccessTokenExpiresAtUtc,
    string RefreshToken,
    DateTimeOffset RefreshTokenExpiresAtUtc,
    bool MustChangePassword,
    MeResponse User);

/// <summary>
/// Sent by an enrolled agent (device certificate) to vouch for the Windows user connected to its
/// local pipe. All values are OS-derived by the agent; the server maps SIDs to roles.
/// </summary>
public sealed record AgentUserSessionRequest(
    string UserSid,
    string? AccountName,
    IReadOnlyList<string>? GroupSids,
    string? DisplayName = null);

public sealed record RefreshTokenRequest(
    string RefreshToken);

public sealed record LogoutRequest(
    string? RefreshToken = null);

public sealed record ChangePasswordRequest(
    string CurrentPassword,
    string NewPassword);

public sealed record UserAccountDto(
    Guid UserId,
    string Username,
    string DisplayName,
    IReadOnlyList<string> Roles,
    IReadOnlyList<string> AllowedSiteIds,
    bool AllSitesAccess,
    bool IsActive,
    bool MustChangePassword,
    DateTimeOffset CreatedAtUtc,
    string? AccountName = null);

public sealed record CreateUserRequest(
    string Username,
    string DisplayName,
    string InitialPassword,
    IReadOnlyList<string> Roles,
    IReadOnlyList<string> AllowedSiteIds,
    bool AllSitesAccess);

public sealed record UpdateUserRequest(
    string? DisplayName,
    IReadOnlyList<string>? Roles,
    IReadOnlyList<string>? AllowedSiteIds,
    bool? AllSitesAccess,
    bool? IsActive);

/// <summary>
/// Who has which Hive access. The app combines this with the CCU directory: AD group membership (the mapped groups
/// below) is the default, and an administrator's choice on the Users page wins over it.
/// </summary>
public sealed record UserAccessOverviewDto(
    IReadOnlyList<string> AdministratorSourceSids,
    IReadOnlyList<string> UserSourceSids,
    IReadOnlyList<UserAccessOverrideDto> Overrides,
    string CallerSid);

/// <summary>Level: "Administrator" or "User".</summary>
public sealed record UserAccessOverrideDto(
    string UserSid,
    string Level,
    string? AccountName,
    string? DisplayName,
    string UpdatedBySid,
    DateTimeOffset UpdatedAtUtc);

/// <summary>Level: "Administrator", "User", or "Default" (back to AD groups).</summary>
public sealed record SetUserAccessRequest(string Level, string? AccountName, string? DisplayName);
