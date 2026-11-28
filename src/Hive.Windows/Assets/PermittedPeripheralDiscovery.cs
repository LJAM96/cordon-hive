using System.Net.NetworkInformation;
using System.Security;
using Hive.Domain.Assets;
using Microsoft.Win32;

namespace Hive.Windows.Assets;

public sealed record PermittedPeripheralSnapshot(
    IReadOnlyList<DiscoveredPeripheral> Peripherals,
    IReadOnlyList<string> ExcludedNotes,
    DateTimeOffset ObservedAtUtc);

public sealed record DiscoveredPeripheral(
    string Category,
    string Description,
    string? Identifier,
    string Provenance,
    bool RequiresManualVerification);

public interface IPermittedPeripheralDiscoverer
{
    PermittedPeripheralSnapshot Discover();
}

/// <summary>
/// Discovers only safe, non-evidence laboratory workstation peripherals on Windows (FR21, V30).
/// Enumerates displays from <c>SYSTEM\CurrentControlSet\Enum\DISPLAY</c>, wired Ethernet NICs,
/// and optional write-blocker/dongle PnP metadata while strictly excluding <c>USBSTOR</c>,
/// removable/evidential media, and never claiming automatic calibration or operational readiness.
/// </summary>
public sealed class WindowsPermittedPeripheralDiscoverer : IPermittedPeripheralDiscoverer
{
    internal const string DisplayEnumKeyPath = @"SYSTEM\CurrentControlSet\Enum\DISPLAY";
    internal const string UsbEnumKeyPath = @"SYSTEM\CurrentControlSet\Enum\USB";
    internal const string UsbStorEnumKeyPath = @"SYSTEM\CurrentControlSet\Enum\USBSTOR";

    private static readonly string[] MassStorageTokens =
    [
        "usbstor",
        "mass storage",
        "diskdrive",
        "cdrom",
        "portable device",
        "wpd"
    ];

    private static readonly string[] WriteBlockerTokens =
    [
        "write-blocker",
        "write blocker",
        "writeblocker",
        "tableau",
        "wiebetech",
        "forensic bridge",
        "ultrakit"
    ];

    private static readonly string[] LicenceDongleTokens =
    [
        "dongle",
        "hasp",
        "sentinel",
        "codemeter",
        "wibu",
        "aladdin",
        "licence key",
        "license key"
    ];

    private readonly IPeripheralDiscoverySource _source;
    private readonly Func<DateTimeOffset> _utcNowProvider;

    public WindowsPermittedPeripheralDiscoverer(Func<DateTimeOffset>? utcNowProvider = null)
        : this(new WindowsPeripheralDiscoverySource(), utcNowProvider)
    {
    }

    internal WindowsPermittedPeripheralDiscoverer(
        IPeripheralDiscoverySource source,
        Func<DateTimeOffset>? utcNowProvider = null)
    {
        _source = source ?? throw new ArgumentNullException(nameof(source));
        _utcNowProvider = utcNowProvider ?? (() => DateTimeOffset.UtcNow);
    }

    public PermittedPeripheralSnapshot Discover()
    {
        var peripherals = new List<DiscoveredPeripheral>();
        var excludedNotes = new List<string>();

        CollectDisplays(peripherals, excludedNotes);
        CollectWiredNics(peripherals, excludedNotes);
        CollectNonStorageUsbPeripherals(peripherals, excludedNotes);
        RecordExcludedStorageAndUsbStor(excludedNotes);

        return new PermittedPeripheralSnapshot(
            Peripherals: peripherals,
            ExcludedNotes: excludedNotes,
            ObservedAtUtc: _utcNowProvider());
    }

    private void CollectDisplays(List<DiscoveredPeripheral> peripherals, List<string> excludedNotes)
    {
        foreach (var entry in _source.ReadDisplayEntries())
        {
            if (IsMassStorageOrRemovable(entry) ||
                AssetEvidenceExclusionValidator.IsExcludedAsExhibit(entry.Class, entry.Description, out _))
            {
                excludedNotes.Add($"Excluded display entry '{entry.Identifier ?? entry.Description}' due to removable/exhibit filter.");
                continue;
            }

            var description = NormalizeDescription(entry.Description) ?? "Display Monitor";
            peripherals.Add(new DiscoveredPeripheral(
                Category: nameof(AssetCategory.Monitor),
                Description: description,
                Identifier: NormalizeOptional(entry.Identifier),
                Provenance: "WindowsRegistry:DISPLAY",
                RequiresManualVerification: false));
        }
    }

    private void CollectWiredNics(List<DiscoveredPeripheral> peripherals, List<string> excludedNotes)
    {
        foreach (var nic in _source.ReadNetworkInterfaces())
        {
            if (!IsWiredEthernet(nic.InterfaceType))
            {
                if (nic.InterfaceType != NetworkInterfaceType.Loopback)
                {
                    excludedNotes.Add($"Excluded non-wired network interface ({nic.InterfaceType}).");
                }

                continue;
            }

            var description = NormalizeOptional(nic.Description) ?? NormalizeOptional(nic.Name) ?? "Wired LAN Adapter";
            if (AssetEvidenceExclusionValidator.IsExcludedAsExhibit(null, description, out _))
            {
                excludedNotes.Add("Excluded network interface matching exhibit exclusion policy.");
                continue;
            }

            peripherals.Add(new DiscoveredPeripheral(
                Category: "WiredNetworkAdapter",
                Description: description,
                Identifier: NormalizeOptional(nic.Identifier),
                Provenance: "NetworkInterface",
                RequiresManualVerification: false));
        }
    }

    private void CollectNonStorageUsbPeripherals(List<DiscoveredPeripheral> peripherals, List<string> excludedNotes)
    {
        foreach (var entry in _source.ReadUsbEntries())
        {
            if (IsMassStorageOrRemovable(entry))
            {
                excludedNotes.Add($"Excluded USB storage/removable entry '{entry.Identifier ?? "unknown"}'.");
                continue;
            }

            if (AssetEvidenceExclusionValidator.IsExcludedAsExhibit(entry.Class, entry.Description, out _))
            {
                excludedNotes.Add($"Excluded USB entry matching exhibit policy '{entry.Identifier ?? "unknown"}'.");
                continue;
            }

            var text = $"{entry.Description} {entry.Manufacturer} {entry.Service} {entry.HardwareId}";
            if (ContainsAnyToken(text, WriteBlockerTokens))
            {
                peripherals.Add(new DiscoveredPeripheral(
                    Category: nameof(AssetCategory.ForensicWriteBlocker),
                    Description: NormalizeDescription(entry.Description) ?? "Forensic Write-Blocker",
                    Identifier: NormalizeOptional(entry.Identifier),
                    Provenance: "WindowsRegistry:USB",
                    RequiresManualVerification: true));
            }
            else if (ContainsAnyToken(text, LicenceDongleTokens))
            {
                peripherals.Add(new DiscoveredPeripheral(
                    Category: nameof(AssetCategory.LicenceDongle),
                    Description: NormalizeDescription(entry.Description) ?? "Licence Dongle",
                    Identifier: NormalizeOptional(entry.Identifier),
                    Provenance: "WindowsRegistry:USB",
                    RequiresManualVerification: true));
            }
        }
    }

    private void RecordExcludedStorageAndUsbStor(List<string> excludedNotes)
    {
        var usbStorCount = _source.CountUsbStorEntries();
        if (usbStorCount > 0)
        {
            excludedNotes.Add($"Excluded {usbStorCount} USBSTOR PnP device(s): mass storage is never imported as a lab asset.");
        }

        foreach (var drive in _source.ReadNonFixedDrives())
        {
            excludedNotes.Add($"Excluded {drive.DriveType} volume ({drive.DriveName}): removable/evidential media is never enumerated.");
        }
    }

    private static bool IsWiredEthernet(NetworkInterfaceType interfaceType) =>
        interfaceType is NetworkInterfaceType.Ethernet
            or NetworkInterfaceType.GigabitEthernet
            or NetworkInterfaceType.FastEthernetT
            or NetworkInterfaceType.FastEthernetFx
            or NetworkInterfaceType.Ethernet3Megabit;

    private static bool IsMassStorageOrRemovable(PnpDeviceEntry entry)
    {
        var combined = $"{entry.Identifier} {entry.Class} {entry.Service} {entry.HardwareId} {entry.Description}";
        return ContainsAnyToken(combined, MassStorageTokens);
    }

    private static bool ContainsAnyToken(string? text, string[] tokens)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        foreach (var token in tokens)
        {
            if (text.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string? NormalizeDescription(string? raw)
    {
        var normalized = NormalizeOptional(raw);
        if (normalized is null)
        {
            return null;
        }

        // Windows PnP strings often look like "@monitor.inf,%desc%;Generic PnP Monitor".
        if (normalized.StartsWith('@'))
        {
            var lastSemi = normalized.LastIndexOf(';');
            if (lastSemi >= 0 && lastSemi + 1 < normalized.Length)
            {
                normalized = NormalizeOptional(normalized[(lastSemi + 1)..]);
            }
        }

        return normalized;
    }

    private static string? NormalizeOptional(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    internal sealed record PnpDeviceEntry(
        string? Identifier,
        string? Description,
        string? Manufacturer,
        string? Class,
        string? Service,
        string? HardwareId);

    internal sealed record NetworkNicEntry(
        NetworkInterfaceType InterfaceType,
        string? Name,
        string? Description,
        string? Identifier);

    internal sealed record ExcludedDriveEntry(
        DriveType DriveType,
        string DriveName);

    internal interface IPeripheralDiscoverySource
    {
        IReadOnlyList<PnpDeviceEntry> ReadDisplayEntries();
        IReadOnlyList<PnpDeviceEntry> ReadUsbEntries();
        int CountUsbStorEntries();
        IReadOnlyList<NetworkNicEntry> ReadNetworkInterfaces();
        IReadOnlyList<ExcludedDriveEntry> ReadNonFixedDrives();
    }

    private sealed class WindowsPeripheralDiscoverySource : IPeripheralDiscoverySource
    {
        public IReadOnlyList<PnpDeviceEntry> ReadDisplayEntries() =>
            ReadPnpEnumSubtree(DisplayEnumKeyPath, "DISPLAY");

        public IReadOnlyList<PnpDeviceEntry> ReadUsbEntries() =>
            ReadPnpEnumSubtree(UsbEnumKeyPath, "USB");

        public int CountUsbStorEntries()
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                using var usbStorKey = baseKey.OpenSubKey(UsbStorEnumKeyPath, writable: false);
                return usbStorKey?.SubKeyCount ?? 0;
            }
            catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException or ObjectDisposedException)
            {
                return 0;
            }
        }

        public IReadOnlyList<NetworkNicEntry> ReadNetworkInterfaces()
        {
            var results = new List<NetworkNicEntry>();
            NetworkInterface[] interfaces;
            try
            {
                interfaces = NetworkInterface.GetAllNetworkInterfaces();
            }
            catch (NetworkInformationException)
            {
                return results;
            }

            foreach (var nic in interfaces)
            {
                try
                {
                    var macBytes = nic.GetPhysicalAddress().GetAddressBytes();
                    var macAddress = macBytes.Length > 0
                        ? string.Join(':', macBytes.Select(static b => b.ToString("X2")))
                        : nic.Id;

                    results.Add(new NetworkNicEntry(
                        nic.NetworkInterfaceType,
                        nic.Name,
                        nic.Description,
                        macAddress));
                }
                catch (NetworkInformationException)
                {
                    // Skip transiently changing interface without failing discovery.
                }
            }

            return results;
        }

        public IReadOnlyList<ExcludedDriveEntry> ReadNonFixedDrives()
        {
            var results = new List<ExcludedDriveEntry>();
            DriveInfo[] drives;
            try
            {
                drives = DriveInfo.GetDrives();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return results;
            }

            foreach (var drive in drives)
            {
                try
                {
                    if (drive.DriveType == DriveType.Fixed)
                    {
                        continue;
                    }

                    var driveName = drive.Name.Trim().TrimEnd('\\').ToUpperInvariant();
                    results.Add(new ExcludedDriveEntry(
                        drive.DriveType,
                        string.IsNullOrWhiteSpace(driveName) ? drive.DriveType.ToString() : driveName));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DriveNotFoundException)
                {
                    // Skip transiently unavailable drive without probing media contents.
                }
            }

            return results;
        }

        private static IReadOnlyList<PnpDeviceEntry> ReadPnpEnumSubtree(string enumKeyPath, string rootPrefix)
        {
            var entries = new List<PnpDeviceEntry>();
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                using var rootKey = baseKey.OpenSubKey(enumKeyPath, writable: false);
                if (rootKey is null)
                {
                    return entries;
                }

                foreach (var deviceCode in rootKey.GetSubKeyNames())
                {
                    try
                    {
                        using var deviceKey = rootKey.OpenSubKey(deviceCode, writable: false);
                        if (deviceKey is null)
                        {
                            continue;
                        }

                        foreach (var instanceId in deviceKey.GetSubKeyNames())
                        {
                            try
                            {
                                using var instanceKey = deviceKey.OpenSubKey(instanceId, writable: false);
                                if (instanceKey is null)
                                {
                                    continue;
                                }

                                var friendlyName = ReadStringValue(instanceKey, "FriendlyName");
                                var deviceDesc = ReadStringValue(instanceKey, "DeviceDesc");
                                var mfg = ReadStringValue(instanceKey, "Mfg");
                                var deviceClass = ReadStringValue(instanceKey, "Class");
                                var service = ReadStringValue(instanceKey, "Service");
                                var hardwareId = ReadStringValue(instanceKey, "HardwareID");

                                entries.Add(new PnpDeviceEntry(
                                    Identifier: $"{rootPrefix}\\{deviceCode}\\{instanceId}",
                                    Description: friendlyName ?? deviceDesc ?? deviceCode,
                                    Manufacturer: mfg,
                                    Class: deviceClass,
                                    Service: service,
                                    HardwareId: hardwareId));
                            }
                            catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException or ObjectDisposedException)
                            {
                                // Skip inaccessible PnP instance key.
                            }
                        }
                    }
                    catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException or ObjectDisposedException)
                    {
                        // Skip inaccessible PnP device key.
                    }
                }
            }
            catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException or ObjectDisposedException)
            {
                // Registry enumerator key unavailable.
            }

            return entries;
        }

        private static string? ReadStringValue(RegistryKey key, string valueName)
        {
            var raw = key.GetValue(valueName);
            return raw switch
            {
                string s => NormalizeOptional(s),
                string[] arr => NormalizeOptional(string.Join(" ", arr.Where(static x => !string.IsNullOrWhiteSpace(x)))),
                _ => NormalizeOptional(raw?.ToString())
            };
        }
    }
}
