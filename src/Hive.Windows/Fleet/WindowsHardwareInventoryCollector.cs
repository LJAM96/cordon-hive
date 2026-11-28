using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Security;
using Hive.Contracts;
using Microsoft.Win32;

namespace Hive.Windows.Fleet;

public interface IHardwareInventoryCollector
{
    HardwareObservationRequest Collect(Guid bootId, long sequence);
}

/// <summary>
/// Read-only Windows hardware inventory collector using built-in .NET and Win32 APIs.
/// Strictly enumerates <see cref="DriveType.Fixed"/> volumes only (never removable, CD, or network media),
/// leaves unsupported/unsafe thermal and SMART sensors as <c>null</c>, and never invokes WMI or <c>Win32_Product</c>.
/// </summary>
public sealed class WindowsHardwareInventoryCollector : IHardwareInventoryCollector
{
    public const string SensorNotQueriedSafelyReason = "sensor_not_queried_safely";

    private const string CentralProcessorKeyPath = @"HARDWARE\DESCRIPTION\System\CentralProcessor\0";
    private const string BiosKeyPath = @"HARDWARE\DESCRIPTION\System\BIOS";
    private const string DisplayClassKeyPath = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";
    private const string SecureBootStateKeyPath = @"SYSTEM\CurrentControlSet\Control\SecureBoot\State";

    private readonly Func<DateTimeOffset> _utcNowProvider;

    public WindowsHardwareInventoryCollector(Func<DateTimeOffset>? utcNowProvider = null)
    {
        _utcNowProvider = utcNowProvider ?? (() => DateTimeOffset.UtcNow);
    }

    public HardwareObservationRequest Collect(Guid bootId, long sequence)
    {
        var observedAtUtc = _utcNowProvider();
        var cpu = CollectCpu();
        var gpus = CollectGpus();
        var memory = CollectMemory();
        var disks = CollectFixedDisks();
        var networkAdapters = CollectNetworkAdapters();
        var systemBoard = CollectSystemBoard();

        return new HardwareObservationRequest(
            BootId: bootId,
            Sequence: sequence,
            ObservedAtUtc: observedAtUtc,
            Cpu: cpu,
            Gpus: gpus,
            Memory: memory,
            ManagedDisks: disks,
            NetworkAdapters: networkAdapters,
            SystemBoard: systemBoard,
            Displays: Array.Empty<DisplayDeviceDto>(),
            Source: "WindowsNativeReadOnly",
            Confidence: cpu is not null && memory is not null ? "Partial" : "Unknown");
    }

    private static CpuHardwareDto CollectCpu()
    {
        var logicalCores = Math.Max(1, Environment.ProcessorCount);
        var physicalCores = QueryPhysicalCoreCount() ?? logicalCores;
        var name = ReadRegistryString(RegistryHive.LocalMachine, CentralProcessorKeyPath, "ProcessorNameString")
            ?? "Unknown CPU";
        var maxClockMhz = ReadRegistryDouble(RegistryHive.LocalMachine, CentralProcessorKeyPath, "~MHz");

        return new CpuHardwareDto(
            Name: name,
            LogicalCores: logicalCores,
            PhysicalCores: physicalCores,
            MaxClockMhz: maxClockMhz,
            TemperatureCelsius: null,
            IsThrottling: null,
            ReasonIfUnavailable: SensorNotQueriedSafelyReason);
    }

    private static IReadOnlyList<GpuHardwareDto> CollectGpus()
    {
        var gpus = new List<GpuHardwareDto>();
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var classKey = baseKey.OpenSubKey(DisplayClassKeyPath, writable: false);
            if (classKey is null)
            {
                return gpus;
            }

            foreach (var subKeyName in classKey.GetSubKeyNames())
            {
                if (subKeyName.Length != 4 || !subKeyName.All(char.IsAsciiDigit))
                {
                    continue;
                }

                try
                {
                    using var adapterKey = classKey.OpenSubKey(subKeyName, writable: false);
                    if (adapterKey is null)
                    {
                        continue;
                    }

                    var driverDesc = NormalizeOptional(adapterKey.GetValue("DriverDesc")?.ToString());
                    if (driverDesc is null)
                    {
                        continue;
                    }

                    var driverVersion = NormalizeOptional(adapterKey.GetValue("DriverVersion")?.ToString());
                    var dedicatedVram = TryReadLong(adapterKey.GetValue("HardwareInformation.qwMemorySize"))
                        ?? TryReadLong(adapterKey.GetValue("HardwareInformation.MemorySize"));

                    gpus.Add(new GpuHardwareDto(
                        Name: driverDesc,
                        DriverVersion: driverVersion,
                        DedicatedVramBytes: dedicatedVram > 0 ? dedicatedVram : null,
                        TemperatureCelsius: null,
                        ReasonIfUnavailable: SensorNotQueriedSafelyReason));
                }
                catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException or ObjectDisposedException)
                {
                    // Skip inaccessible adapter subkeys cleanly.
                }
            }
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException or ObjectDisposedException)
        {
            // Display class registry key unavailable; return empty list.
        }

        return gpus;
    }

    private static MemoryHardwareDto? CollectMemory()
    {
        var status = new NativeMethods.MEMORYSTATUSEX
        {
            dwLength = (uint)Marshal.SizeOf<NativeMethods.MEMORYSTATUSEX>()
        };

        if (!NativeMethods.GlobalMemoryStatusEx(ref status) || status.ullTotalPhys == 0)
        {
            return null;
        }

        var totalBytes = (long)Math.Min(status.ullTotalPhys, (ulong)long.MaxValue);
        var availableBytes = (long)Math.Min(status.ullAvailPhys, (ulong)totalBytes);

        return new MemoryHardwareDto(
            TotalBytes: totalBytes,
            AvailableBytes: availableBytes,
            ConfiguredSpeedMhz: null,
            SlotCount: null,
            ReasonIfUnavailable: SensorNotQueriedSafelyReason);
    }

    private static IReadOnlyList<ManagedDiskDto> CollectFixedDisks()
    {
        var disks = new List<ManagedDiskDto>();
        DriveInfo[] drives;
        try
        {
            drives = DriveInfo.GetDrives();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return disks;
        }

        foreach (var drive in drives)
        {
            try
            {
                // Strictly Fixed drives only; never touch Removable, CDRom, or Network evidence media.
                if (drive.DriveType != DriveType.Fixed)
                {
                    continue;
                }

                var diskKey = drive.Name.Trim().TrimEnd('\\').ToUpperInvariant();
                if (string.IsNullOrWhiteSpace(diskKey))
                {
                    continue;
                }

                long? capacityBytes = null;
                var model = "FixedDisk";
                if (drive.IsReady)
                {
                    capacityBytes = Math.Max(0L, drive.TotalSize);
                    var format = NormalizeOptional(drive.DriveFormat);
                    if (format is not null)
                    {
                        model = $"FixedDisk ({format})";
                    }
                }

                disks.Add(new ManagedDiskDto(
                    DiskKey: diskKey,
                    Model: model,
                    FirmwareVersion: null,
                    SerialNumber: null,
                    CapacityBytes: capacityBytes,
                    TemperatureCelsius: null,
                    WearPercentRemaining: null,
                    HealthStatus: "Unknown",
                    ReasonIfUnavailable: SensorNotQueriedSafelyReason));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DriveNotFoundException)
            {
                // Skip transiently unavailable fixed drive without failing collection.
            }
        }

        return disks;
    }

    private static IReadOnlyList<NetworkAdapterDto> CollectNetworkAdapters()
    {
        var adapters = new List<NetworkAdapterDto>();
        NetworkInterface[] interfaces;
        try
        {
            interfaces = NetworkInterface.GetAllNetworkInterfaces();
        }
        catch (NetworkInformationException)
        {
            return adapters;
        }

        foreach (var nic in interfaces)
        {
            if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
            {
                continue;
            }

            try
            {
                var macBytes = nic.GetPhysicalAddress().GetAddressBytes();
                var macAddress = macBytes.Length > 0
                    ? string.Join(':', macBytes.Select(static b => b.ToString("X2")))
                    : null;

                var description = NormalizeOptional(nic.Description) ?? NormalizeOptional(nic.Name) ?? nic.Id;
                var speed = nic.Speed > 0 ? nic.Speed : (long?)null;

                adapters.Add(new NetworkAdapterDto(
                    AdapterKey: nic.Id,
                    Description: description,
                    MacAddress: macAddress,
                    LinkSpeedBitsPerSec: speed,
                    IsUp: nic.OperationalStatus == OperationalStatus.Up));
            }
            catch (NetworkInformationException)
            {
                // Skip adapter that changed state during enumeration.
            }
        }

        return adapters;
    }

    private static SystemBoardHardwareDto CollectSystemBoard()
    {
        var manufacturer = ReadRegistryString(RegistryHive.LocalMachine, BiosKeyPath, "SystemManufacturer")
            ?? ReadRegistryString(RegistryHive.LocalMachine, BiosKeyPath, "BaseBoardManufacturer");
        var model = ReadRegistryString(RegistryHive.LocalMachine, BiosKeyPath, "SystemProductName")
            ?? ReadRegistryString(RegistryHive.LocalMachine, BiosKeyPath, "BaseBoardProduct");
        var biosVersion = ReadRegistryString(RegistryHive.LocalMachine, BiosKeyPath, "BIOSVersion");
        var secureBootEnabled = ReadSecureBootEnabled();

        return new SystemBoardHardwareDto(
            Manufacturer: manufacturer,
            Model: model,
            SerialNumber: null,
            BiosVersion: biosVersion,
            TpmPresent: null,
            TpmReady: null,
            SecureBootEnabled: secureBootEnabled);
    }

    private static bool? ReadSecureBootEnabled()
    {
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = baseKey.OpenSubKey(SecureBootStateKeyPath, writable: false);
            var raw = key?.GetValue("UEFISecureBootEnabled");
            return raw switch
            {
                int i => i == 1,
                long l => l == 1L,
                _ => null
            };
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException or ObjectDisposedException)
        {
            return null;
        }
    }

    private static int? QueryPhysicalCoreCount()
    {
        try
        {
            var returnLength = 0;
            NativeMethods.GetLogicalProcessorInformation(IntPtr.Zero, ref returnLength);
            if (returnLength <= 0)
            {
                return null;
            }

            var buffer = Marshal.AllocHGlobal(returnLength);
            try
            {
                if (!NativeMethods.GetLogicalProcessorInformation(buffer, ref returnLength))
                {
                    return null;
                }

                var structSize = Marshal.SizeOf<NativeMethods.SYSTEM_LOGICAL_PROCESSOR_INFORMATION>();
                if (structSize <= 0)
                {
                    return null;
                }

                var count = returnLength / structSize;
                var cores = 0;
                for (var i = 0; i < count; i++)
                {
                    var item = Marshal.PtrToStructure<NativeMethods.SYSTEM_LOGICAL_PROCESSOR_INFORMATION>(
                        IntPtr.Add(buffer, i * structSize));
                    if (item.Relationship == NativeMethods.RelationProcessorCore)
                    {
                        cores++;
                    }
                }

                return cores > 0 ? cores : null;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        catch
        {
            return null;
        }
    }

    private static string? ReadRegistryString(RegistryHive hive, string subKeyPath, string valueName)
    {
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
            using var key = baseKey.OpenSubKey(subKeyPath, writable: false);
            var raw = key?.GetValue(valueName);
            return raw switch
            {
                string s => NormalizeOptional(s),
                string[] arr => NormalizeOptional(string.Join(" ", arr.Where(static x => !string.IsNullOrWhiteSpace(x)))),
                _ => NormalizeOptional(raw?.ToString())
            };
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException or ObjectDisposedException)
        {
            return null;
        }
    }

    private static double? ReadRegistryDouble(RegistryHive hive, string subKeyPath, string valueName)
    {
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
            using var key = baseKey.OpenSubKey(subKeyPath, writable: false);
            var raw = key?.GetValue(valueName);
            return raw switch
            {
                int i when i > 0 => i,
                long l when l > 0 => l,
                string s when double.TryParse(s, out var parsed) && parsed > 0 => parsed,
                _ => null
            };
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException or ObjectDisposedException)
        {
            return null;
        }
    }

    private static long? TryReadLong(object? raw) => raw switch
    {
        int i => i,
        uint u => u,
        long l => l,
        ulong ul when ul <= long.MaxValue => (long)ul,
        byte[] bytes when bytes.Length == 8 => BitConverter.ToInt64(bytes, 0),
        byte[] bytes when bytes.Length == 4 => BitConverter.ToUInt32(bytes, 0),
        _ => null
    };

    private static string? NormalizeOptional(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static class NativeMethods
    {
        internal const int RelationProcessorCore = 0;

        [StructLayout(LayoutKind.Sequential)]
        internal struct MEMORYSTATUSEX
        {
            public uint dwLength;
            public uint dwMemoryLoad;
            public ulong ullTotalPhys;
            public ulong ullAvailPhys;
            public ulong ullTotalPageFile;
            public ulong ullAvailPageFile;
            public ulong ullTotalVirtual;
            public ulong ullAvailVirtual;
            public ulong ullAvailExtendedVirtual;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct SYSTEM_LOGICAL_PROCESSOR_INFORMATION
        {
            public UIntPtr ProcessorMask;
            public int Relationship;
            public ulong Reserved1;
            public ulong Reserved2;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool GetLogicalProcessorInformation(
            IntPtr buffer,
            ref int returnLength);
    }
}
