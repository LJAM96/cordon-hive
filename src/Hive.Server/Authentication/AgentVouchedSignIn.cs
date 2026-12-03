using System.Text.RegularExpressions;

namespace Hive.Server.Authentication;

/// <summary>
/// Agent-vouched sign-in lets an enrolled agent (authenticated by its device certificate) vouch for the
/// Windows user connected to its local pipe, so domain users are signed in without a prompt even when the
/// Hive server itself has no Active Directory identity (no domain join, SPN or keytab).
///
/// Trust model: the server trusts enrolled, non-revoked devices to report the interactive Windows user
/// truthfully. A standard user cannot forge the identity (the agent derives it from OS impersonation), but
/// a local administrator on an enrolled device can. Disabled by default; enable only where every enrolled
/// device's administrators are trusted (for example, a controlled lab).
/// </summary>
public sealed class AgentVouchedSignInOptions
{
    public const string SectionName = "Authentication:AgentVouchedSignIn";

    public bool Enabled { get; init; }

    public int MaxGroupSids { get; init; } = 1024;
}

public static partial class AgentVouchedAccounts
{
    /// <summary>Username prefix reserved for just-in-time accounts provisioned from vouched Windows identities.</summary>
    public const string UsernamePrefix = "ad:";

    /// <summary>
    /// Stored in place of a password hash. It is not a valid PBKDF2 encoding, so password login and password
    /// changes always fail for vouched accounts.
    /// </summary>
    public const string ExternalPasswordHashSentinel = "external:agent-vouched";

    public const int MaxDisplayNameLength = 256;

    private const int MaxSidLength = 184;

    public static string UsernameFor(string userSid) => UsernamePrefix + userSid.Trim().ToUpperInvariant();

    /// <summary>The Windows SID behind an agent-vouched username ("ad:S-1-5-21-…"), else null.</summary>
    public static string? WindowsSidFor(string? username) =>
        IsReservedUsername(username) ? username!.Trim()[UsernamePrefix.Length..] : null;

    public static bool IsReservedUsername(string? username) =>
        !string.IsNullOrWhiteSpace(username) &&
        username.Trim().StartsWith(UsernamePrefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>Accepts domain or local account SIDs only (S-1-5-21-…); rejects well-known service SIDs.</summary>
    public static bool IsValidAccountSid(string? sid) =>
        !string.IsNullOrWhiteSpace(sid) && sid.Length <= MaxSidLength && AccountSidRegex().IsMatch(sid.Trim());

    public static bool IsValidGroupSid(string? sid) =>
        !string.IsNullOrWhiteSpace(sid) && sid.Length <= MaxSidLength && GroupSidRegex().IsMatch(sid.Trim());

    public static string ResolveDisplayName(string? accountName, string userSid)
    {
        var trimmed = accountName?.Trim();
        if (string.IsNullOrEmpty(trimmed) ||
            trimmed.Length > MaxDisplayNameLength ||
            trimmed.Any(char.IsControl))
        {
            return userSid.Trim().ToUpperInvariant();
        }

        return trimmed;
    }

    [GeneratedRegex(@"^S-1-5-21(-\d{1,10}){4}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AccountSidRegex();

    [GeneratedRegex(@"^S-1(-\d{1,15}){1,15}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex GroupSidRegex();
}
