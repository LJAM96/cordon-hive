namespace Hive.Domain.Software;

/// <summary>What happens on lab PCs running an older version once a newer release of a tool is approved.</summary>
public enum SoftwareUpdatePolicy
{
    /// <summary>The PC's user is told a new version is available and installs it from Software Centre.</summary>
    NotifyOnly,

    /// <summary>The approved, signed release is queued for the PC and the agent installs it quietly (no restarts).</summary>
    ForceUpdate
}

public sealed record SoftwareUpdatePolicySetting(
    Guid ProductId,
    SoftwareUpdatePolicy Policy,
    string UpdatedBySid,
    DateTimeOffset UpdatedAtUtc);

public static class SoftwareUpdatePolicies
{
    /// <summary>Tools without an explicit setting only notify.</summary>
    public const SoftwareUpdatePolicy Default = SoftwareUpdatePolicy.NotifyOnly;

    public static bool TryParse(string? value, out SoftwareUpdatePolicy policy)
    {
        policy = Default;
        var normalized = value?.Trim().Replace(" ", string.Empty, StringComparison.Ordinal);
        return !string.IsNullOrEmpty(normalized) &&
               Enum.TryParse(normalized, ignoreCase: true, out policy) &&
               Enum.IsDefined(policy);
    }

    /// <summary>
    /// True when the device runs an older version than <paramref name="approvedRelease"/> (and has no exemption).
    /// PCs without the tool, with conflicting or unverified versions, or already up to date are left alone.
    /// </summary>
    public static bool NeedsUpdate(
        Guid deviceId,
        SoftwareProduct product,
        SoftwareRelease approvedRelease,
        IReadOnlyList<DeviceSoftwareInstallation> inventoryItems,
        bool inventoryIsComplete,
        IReadOnlyList<SoftwareExemption> exemptions,
        DateTimeOffset nowUtc)
    {
        ArgumentNullException.ThrowIfNull(inventoryItems);
        var matching = inventoryItems.Where(i => SoftwareComplianceEvaluator.MatchesProduct(i, product)).ToArray();
        var evaluation = SoftwareComplianceEvaluator.Evaluate(
            deviceId, product, approvedRelease, matching, inventoryIsComplete, exemptions, nowUtc);
        return evaluation.Status == ComplianceStatus.UpdateRequired;
    }

    /// <summary>
    /// The PC has exactly a version that was withdrawn (the tool was rolled back past it), so the approved, older
    /// release must be put back. A newer build someone installed by hand is left alone.
    /// </summary>
    public static bool NeedsRollback(
        Guid deviceId,
        SoftwareProduct product,
        SoftwareRelease approvedRelease,
        IReadOnlyList<SoftwareRelease> withdrawnReleases,
        IReadOnlyList<DeviceSoftwareInstallation> inventoryItems,
        bool inventoryIsComplete,
        IReadOnlyList<SoftwareExemption> exemptions,
        DateTimeOffset nowUtc)
    {
        ArgumentNullException.ThrowIfNull(inventoryItems);
        var matching = inventoryItems.Where(i => SoftwareComplianceEvaluator.MatchesProduct(i, product)).ToArray();
        var evaluation = SoftwareComplianceEvaluator.Evaluate(
            deviceId, product, approvedRelease, matching, inventoryIsComplete, exemptions, nowUtc);
        if (evaluation.Status != ComplianceStatus.AheadUnapproved)
        {
            return false;
        }

        return matching.Any(item => withdrawnReleases.Any(w =>
            SoftwareVersionComparer.Compare(item.ObservedVersionRaw, w.VersionRaw, product.VersionScheme) ==
            VersionComparisonOutcome.Equal));
    }
}

/// <summary>How the agent runs a release's installer: the main package plus any side files it needs next to it.</summary>
public sealed record SoftwareReleaseInstallOptions(
    Guid ReleaseId,
    string InstallerFamily,
    string SilentArgs,
    IReadOnlyList<Guid> AdditionalPackageIds,
    IReadOnlyList<string> ProtectedProcesses,
    DateTimeOffset UpdatedAtUtc,
    PortableInstallSpec? Portable = null);

/// <summary>
/// A portable tool: the signed folder archive is unpacked over <see cref="InstallDir"/>, replacing only the files it
/// contains (their old copies go to <c>.previous</c>; cases, hash databases and settings are never touched) and an all-users
/// Start menu and desktop shortcut named <see cref="ShortcutName"/> starts <see cref="LaunchExe"/>.
/// </summary>
public sealed record PortableInstallSpec(string InstallDir, string LaunchExe, string ShortcutName)
{
    private static readonly string[] AllowedRoots =
    {
        @"C:\Program Files\", @"C:\Program Files (x86)\", @"C:\Tools\", @"C:\Forensic Tools\", @"C:\ProgramData\"
    };

    /// <summary>Null when valid, otherwise why not.</summary>
    public static string? Validate(string? installDir, string? launchExe, string? shortcutName)
    {
        var dir = installDir?.Trim().TrimEnd('\\') ?? string.Empty;
        if (dir.Length is < 6 or > 200 || dir.Contains("..", StringComparison.Ordinal) || dir.Contains('/') ||
            dir.IndexOfAny(Path.GetInvalidPathChars()) >= 0 || dir.IndexOfAny(new[] { '*', '?', '"', '<', '>', '|' }) >= 0 ||
            !AllowedRoots.Any(root => dir.StartsWith(root, StringComparison.OrdinalIgnoreCase) && dir.Length > root.Length))
        {
            return @"Install folder must be a sub-folder of C:\Program Files, C:\Program Files (x86), C:\Tools, C:\Forensic Tools or C:\ProgramData.";
        }

        if (!IsPlainName(launchExe) || !launchExe!.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            return "The program to start must be an .exe file name in the folder (e.g. xwb64.exe).";
        }

        return IsPlainName(shortcutName) ? null : "The shortcut name can't contain \\ / : * ? \" < > |.";
    }

    public static PortableInstallSpec Normalize(string installDir, string launchExe, string shortcutName) =>
        new(installDir.Trim().TrimEnd('\\'), launchExe.Trim(), shortcutName.Trim());

    private static bool IsPlainName(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.Trim().Length <= 100 && value.Trim() is var name &&
        !name.StartsWith('.') && name.IndexOfAny(new[] { '\\', '/', ':', '*', '?', '"', '<', '>', '|' }) < 0 &&
        name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;
}

/// <summary>
/// Known installer technologies and the switches that make each fully silent with restarts suppressed. The agent
/// runs installers as SYSTEM in the hidden service session, so the user never sees a window either way.
/// </summary>
public static class SoftwareInstallerFamilies
{
    public const string Msi = "MSI";
    public const string InnoSetup = "InnoSetup";
    public const string WixBurn = "WixBurn";
    public const string Nsis = "NSIS";
    public const string Custom = "Custom";

    /// <summary>No installer: a folder copied to the PC with a shortcut (e.g. X-Ways Forensics).</summary>
    public const string Portable = "Portable";

    public const int MaxArgumentTokens = 24;

    public static IReadOnlyList<string> All { get; } = new[] { Msi, InnoSetup, WixBurn, Nsis, Custom, Portable };

    public static bool TryNormalize(string? value, out string family)
    {
        family = All.FirstOrDefault(f => string.Equals(f, value?.Trim(), StringComparison.OrdinalIgnoreCase)) ?? string.Empty;
        return family.Length > 0;
    }

    /// <summary>"MSI" for Windows Installer packages, "ZIP" for portable folders, otherwise "EXE".</summary>
    public static string InstallerType(string family) =>
        string.Equals(family, Msi, StringComparison.OrdinalIgnoreCase) ? "MSI"
        : string.Equals(family, Portable, StringComparison.OrdinalIgnoreCase) ? "ZIP"
        : "EXE";

    public static string DefaultSilentArgs(string family) => family switch
    {
        Msi => "/qn /norestart",
        InnoSetup => "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /SP- /NOCANCEL",
        WixBurn => "/quiet /norestart",
        Nsis => "/S",
        _ => string.Empty
    };

    /// <summary>
    /// Arguments must be simple tokens (letters, digits and <c>/-_=.:+,</c>): the agent drops anything else, so
    /// reject it here where the publisher can see why.
    /// </summary>
    public static bool AreSafeArguments(string? args) =>
        string.IsNullOrWhiteSpace(args) ||
        (args.Split(' ', StringSplitOptions.RemoveEmptyEntries) is { Length: <= MaxArgumentTokens } tokens &&
         tokens.All(t => t.Length <= 256 && t.All(c => char.IsAsciiLetterOrDigit(c) || "/-_=.:+,".Contains(c))));
}
