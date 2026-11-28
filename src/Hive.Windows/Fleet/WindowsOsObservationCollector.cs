using System.Globalization;
using System.Runtime.InteropServices;
using System.Security;
using System.Text.RegularExpressions;
using Hive.Contracts;
using Hive.Domain.Fleet;
using Microsoft.Win32;

namespace Hive.Windows.Fleet;

public interface IOsObservationCollector
{
    OsObservationRequest Collect(Guid bootId, long sequence);
}

public interface IWindowsOsRegistryReader
{
    object? GetLocalMachineValue(string subKeyPath, string valueName);
    bool LocalMachineSubKeyExists(string subKeyPath);
    IReadOnlyList<string> GetLocalMachineSubKeyNames(string subKeyPath);
    string? ReadBitLockerProtectionStatus();
}

public sealed class DefaultWindowsOsRegistryReader : IWindowsOsRegistryReader
{
    public object? GetLocalMachineValue(string subKeyPath, string valueName)
    {
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = baseKey.OpenSubKey(subKeyPath, writable: false);
            return key?.GetValue(valueName);
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException or ObjectDisposedException)
        {
            return null;
        }
    }

    public bool LocalMachineSubKeyExists(string subKeyPath)
    {
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = baseKey.OpenSubKey(subKeyPath, writable: false);
            return key is not null;
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException or ObjectDisposedException)
        {
            return false;
        }
    }

    public IReadOnlyList<string> GetLocalMachineSubKeyNames(string subKeyPath)
    {
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = baseKey.OpenSubKey(subKeyPath, writable: false);
            return key is null ? Array.Empty<string>() : key.GetSubKeyNames();
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException or ObjectDisposedException)
        {
            return Array.Empty<string>();
        }
    }

    /// <summary>
    /// Reads safe BitLocker status metadata without ever querying BitLocker recovery keys or protectors.
    /// </summary>
    public string? ReadBitLockerProtectionStatus() => null;
}

/// <summary>
/// Read-only Windows OS observation collector reading <c>CurrentVersion</c>,
/// pending reboot registry flags, CBS KB identifiers, and sanitized BitLocker status.
/// Never reads BitLocker recovery keys.
/// </summary>
public sealed partial class WindowsOsObservationCollector : IOsObservationCollector
{
    internal const string CurrentVersionKeyPath = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion";
    internal const string CbsRebootPendingKeyPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending";
    internal const string WindowsUpdateRebootRequiredKeyPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired";
    internal const string CbsPackagesKeyPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\Packages";

    private readonly IWindowsOsRegistryReader _registryReader;
    private readonly Func<DateTimeOffset> _utcNowProvider;
    private readonly Func<string> _architectureProvider;

    public WindowsOsObservationCollector(
        IWindowsOsRegistryReader? registryReader = null,
        Func<DateTimeOffset>? utcNowProvider = null,
        Func<string>? architectureProvider = null)
    {
        _registryReader = registryReader ?? new DefaultWindowsOsRegistryReader();
        _utcNowProvider = utcNowProvider ?? (() => DateTimeOffset.UtcNow);
        _architectureProvider = architectureProvider ?? (() => RuntimeInformation.OSArchitecture.ToString());
    }

    public OsObservationRequest Collect(Guid bootId, long sequence)
    {
        var observedAtUtc = _utcNowProvider();

        var edition = ReadOptionalString(CurrentVersionKeyPath, "ProductName")
            ?? ReadOptionalString(CurrentVersionKeyPath, "EditionID");
        var displayVersion = ReadOptionalString(CurrentVersionKeyPath, "DisplayVersion")
            ?? ReadOptionalString(CurrentVersionKeyPath, "ReleaseId");
        var buildNumber = ReadPositiveInt(CurrentVersionKeyPath, "CurrentBuildNumber")
            ?? ReadPositiveInt(CurrentVersionKeyPath, "CurrentBuild");
        var ubr = ReadNonNegativeInt(CurrentVersionKeyPath, "UBR");
        var installDateUtc = ReadInstallDateUtc();
        var architecture = NormalizeOptional(_architectureProvider());

        var pendingRestart = _registryReader.LocalMachineSubKeyExists(CbsRebootPendingKeyPath)
            || _registryReader.LocalMachineSubKeyExists(WindowsUpdateRebootRequiredKeyPath);

        var observedKbs = CollectObservedKbs();
        var bitLockerStatus = WindowsOsPolicyEvaluator.SanitizeBitLockerStatus(
            _registryReader.ReadBitLockerProtectionStatus());

        var confidence = edition is not null && architecture is not null && buildNumber is > 0 && ubr is >= 0
            ? "Verified"
            : "Partial";

        return new OsObservationRequest(
            BootId: bootId,
            Sequence: sequence,
            ObservedAtUtc: observedAtUtc,
            Edition: edition,
            Architecture: architecture,
            DisplayVersion: displayVersion,
            BuildNumber: buildNumber,
            Ubr: ubr,
            InstallDateUtc: installDateUtc,
            ObservedKbs: observedKbs,
            PendingRestart: pendingRestart,
            BitLockerStatus: bitLockerStatus,
            Source: "WindowsRegistry",
            Confidence: confidence);
    }

    private IReadOnlyList<string> CollectObservedKbs()
    {
        var packageNames = _registryReader.GetLocalMachineSubKeyNames(CbsPackagesKeyPath);
        if (packageNames.Count == 0)
        {
            return Array.Empty<string>();
        }

        var kbs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in packageNames)
        {
            var match = KbRegex().Match(name);
            if (match.Success)
            {
                kbs.Add(match.Value.ToUpperInvariant());
            }
        }

        return kbs.OrderBy(static k => k, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private DateTimeOffset? ReadInstallDateUtc()
    {
        var raw = _registryReader.GetLocalMachineValue(CurrentVersionKeyPath, "InstallDate");
        var epochSeconds = TryParseInt64(raw);
        if (epochSeconds is null or <= 0)
        {
            return null;
        }

        try
        {
            return DateTimeOffset.FromUnixTimeSeconds(epochSeconds.Value).ToUniversalTime();
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    private string? ReadOptionalString(string subKeyPath, string valueName)
    {
        var raw = _registryReader.GetLocalMachineValue(subKeyPath, valueName);
        return NormalizeOptional(raw?.ToString());
    }

    private int? ReadPositiveInt(string subKeyPath, string valueName)
    {
        var parsed = TryParseInt32(_registryReader.GetLocalMachineValue(subKeyPath, valueName));
        return parsed is > 0 ? parsed : null;
    }

    private int? ReadNonNegativeInt(string subKeyPath, string valueName)
    {
        var parsed = TryParseInt32(_registryReader.GetLocalMachineValue(subKeyPath, valueName));
        return parsed is >= 0 ? parsed : null;
    }

    private static int? TryParseInt32(object? raw) => raw switch
    {
        int i => i,
        long l when l is >= int.MinValue and <= int.MaxValue => (int)l,
        string s when int.TryParse(s.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) => parsed,
        _ => null
    };

    private static long? TryParseInt64(object? raw) => raw switch
    {
        int i => i,
        uint u => u,
        long l => l,
        string s when long.TryParse(s.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) => parsed,
        _ => null
    };

    private static string? NormalizeOptional(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    [GeneratedRegex(@"KB\d{6,8}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex KbRegex();
}
