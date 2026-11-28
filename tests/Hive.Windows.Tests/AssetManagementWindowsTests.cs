using System.Net.NetworkInformation;
using Hive.Contracts;
using Hive.Domain.Assets;
using Hive.Windows.Assets;
using Xunit;

namespace Hive.Windows.Tests;

public sealed class AssetManagementWindowsTests
{
    private static readonly string[] ForbiddenCalibrationOrReadinessClaims =
    [
        "calibrated",
        "calibration",
        "operational",
        "ready for use",
        "certified",
        "passed verification"
    ];

    [Fact]
    public void V30_WindowsPermittedPeripheralDiscoverer_RealHost_RunsSafelyWithoutCalibrationClaimsOrRemovableMedia()
    {
        var discoverer = new WindowsPermittedPeripheralDiscoverer();

        var snapshot = discoverer.Discover();

        Assert.NotEqual(default, snapshot.ObservedAtUtc);
        Assert.NotNull(snapshot.Peripherals);
        Assert.NotNull(snapshot.ExcludedNotes);

        foreach (var peripheral in snapshot.Peripherals)
        {
            Assert.False(string.IsNullOrWhiteSpace(peripheral.Category));
            Assert.False(string.IsNullOrWhiteSpace(peripheral.Description));
            Assert.False(string.IsNullOrWhiteSpace(peripheral.Provenance));
            Assert.DoesNotContain("USBSTOR", peripheral.Identifier ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("USBSTOR", peripheral.Description, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Removable", peripheral.Category, StringComparison.OrdinalIgnoreCase);
            Assert.False(AssetEvidenceExclusionValidator.IsExcludedAsExhibit(peripheral.Category, peripheral.Description, out _));

            AssertNoCalibrationOrOperationalClaim(peripheral.Description);
            AssertNoCalibrationOrOperationalClaim(peripheral.Provenance);

            if (string.Equals(peripheral.Category, nameof(AssetCategory.ForensicWriteBlocker), StringComparison.OrdinalIgnoreCase) ||
                string.Equals(peripheral.Category, nameof(AssetCategory.LicenceDongle), StringComparison.OrdinalIgnoreCase))
            {
                Assert.True(peripheral.RequiresManualVerification);
            }
        }

        foreach (var note in snapshot.ExcludedNotes)
        {
            AssertNoCalibrationOrOperationalClaim(note);
        }
    }

    [Fact]
    public void V30_WindowsPermittedPeripheralDiscoverer_SyntheticSource_ExcludesUsbStorRemovableAndExhibits_AndFlagsWriteBlockersAndDongles()
    {
        var fixedNow = new DateTimeOffset(2026, 6, 15, 9, 30, 0, TimeSpan.Zero);
        var fakeSource = new FakePeripheralDiscoverySource
        {
            DisplayEntries =
            [
                new WindowsPermittedPeripheralDiscoverer.PnpDeviceEntry(
                    Identifier: @"DISPLAY\IVM663A\5&39542758&0&UID4352",
                    Description: "@monitor.inf,%pnpmonitor.devicedesc%;Generic PnP Monitor",
                    Manufacturer: "(Standard monitor types)",
                    Class: "Monitor",
                    Service: "monitor",
                    HardwareId: @"MONITOR\IVM663A"),
                new WindowsPermittedPeripheralDiscoverer.PnpDeviceEntry(
                    Identifier: @"DISPLAY\FAKE\1",
                    Description: "USBSTOR Evidence Monitor",
                    Manufacturer: "Unknown",
                    Class: "DiskDrive",
                    Service: "USBSTOR",
                    HardwareId: @"USBSTOR\DiskVendor")
            ],
            NetworkInterfaces =
            [
                new WindowsPermittedPeripheralDiscoverer.NetworkNicEntry(
                    NetworkInterfaceType.GigabitEthernet,
                    "Ethernet",
                    "Intel(R) Ethernet Controller I225-V",
                    "AA:BB:CC:DD:EE:01"),
                new WindowsPermittedPeripheralDiscoverer.NetworkNicEntry(
                    NetworkInterfaceType.Wireless80211,
                    "Wi-Fi",
                    "Intel(R) Wi-Fi 6E",
                    "AA:BB:CC:DD:EE:02"),
                new WindowsPermittedPeripheralDiscoverer.NetworkNicEntry(
                    NetworkInterfaceType.Loopback,
                    "Loopback",
                    "Software Loopback Interface 1",
                    "00:00:00:00:00:00")
            ],
            UsbEntries =
            [
                new WindowsPermittedPeripheralDiscoverer.PnpDeviceEntry(
                    Identifier: @"USB\VID_1234&PID_0001\001",
                    Description: "Tableau T35u Forensic Bridge Write-Blocker",
                    Manufacturer: "Guidance Software",
                    Class: "USB",
                    Service: "WinUSB",
                    HardwareId: @"USB\VID_1234&PID_0001"),
                new WindowsPermittedPeripheralDiscoverer.PnpDeviceEntry(
                    Identifier: @"USB\VID_0529&PID_0001\002",
                    Description: "SafeNet Sentinel HASP HL Licence Dongle",
                    Manufacturer: "Thales",
                    Class: "USB",
                    Service: "akshasp",
                    HardwareId: @"USB\VID_0529&PID_0001"),
                new WindowsPermittedPeripheralDiscoverer.PnpDeviceEntry(
                    Identifier: @"USB\VID_0781&PID_5581\003",
                    Description: "USB Mass Storage Device",
                    Manufacturer: "SanDisk",
                    Class: "USB",
                    Service: "USBSTOR",
                    HardwareId: @"USB\Class_08"),
                new WindowsPermittedPeripheralDiscoverer.PnpDeviceEntry(
                    Identifier: @"USB\VID_9999&PID_0001\004",
                    Description: "Suspect Seized Exhibit Drive",
                    Manufacturer: "Generic",
                    Class: "Exhibit",
                    Service: "WinUSB",
                    HardwareId: @"USB\VID_9999&PID_0001")
            ],
            UsbStorCount = 2,
            NonFixedDrives =
            [
                new WindowsPermittedPeripheralDiscoverer.ExcludedDriveEntry(DriveType.Removable, "E:"),
                new WindowsPermittedPeripheralDiscoverer.ExcludedDriveEntry(DriveType.CDRom, "F:")
            ]
        };

        var discoverer = new WindowsPermittedPeripheralDiscoverer(fakeSource, () => fixedNow);
        var snapshot = discoverer.Discover();

        Assert.Equal(fixedNow, snapshot.ObservedAtUtc);
        Assert.Equal(4, snapshot.Peripherals.Count);

        var monitor = Assert.Single(snapshot.Peripherals, p => p.Category == nameof(AssetCategory.Monitor));
        Assert.Equal("Generic PnP Monitor", monitor.Description);
        Assert.Equal(@"DISPLAY\IVM663A\5&39542758&0&UID4352", monitor.Identifier);
        Assert.Equal("WindowsRegistry:DISPLAY", monitor.Provenance);
        Assert.False(monitor.RequiresManualVerification);

        var nic = Assert.Single(snapshot.Peripherals, p => p.Category == "WiredNetworkAdapter");
        Assert.Equal("Intel(R) Ethernet Controller I225-V", nic.Description);
        Assert.Equal("AA:BB:CC:DD:EE:01", nic.Identifier);
        Assert.False(nic.RequiresManualVerification);

        var writeBlocker = Assert.Single(snapshot.Peripherals, p => p.Category == nameof(AssetCategory.ForensicWriteBlocker));
        Assert.Equal("Tableau T35u Forensic Bridge Write-Blocker", writeBlocker.Description);
        Assert.True(writeBlocker.RequiresManualVerification);

        var dongle = Assert.Single(snapshot.Peripherals, p => p.Category == nameof(AssetCategory.LicenceDongle));
        Assert.Equal("SafeNet Sentinel HASP HL Licence Dongle", dongle.Description);
        Assert.True(dongle.RequiresManualVerification);

        Assert.DoesNotContain(snapshot.Peripherals, p => p.Description.Contains("Wi-Fi", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(snapshot.Peripherals, p => p.Description.Contains("Mass Storage", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(snapshot.Peripherals, p => p.Description.Contains("Exhibit", StringComparison.OrdinalIgnoreCase));

        Assert.Contains(snapshot.ExcludedNotes, n => n.Contains("USBSTOR", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(snapshot.ExcludedNotes, n => n.Contains("Removable", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(snapshot.ExcludedNotes, n => n.Contains("CDRom", StringComparison.OrdinalIgnoreCase));

        foreach (var peripheral in snapshot.Peripherals)
        {
            AssertNoCalibrationOrOperationalClaim(peripheral.Description);
            AssertNoCalibrationOrOperationalClaim(peripheral.Provenance);
        }
    }

    [Fact]
    public void V30_AssetQrLabelFormatter_BuildLabel_ProducesOpaqueUriWithZeroPiiSerialOrCredentials()
    {
        var assetId = Guid.NewGuid();
        var asset = CreateSummaryDto(
            assetId: assetId,
            assetNumber: "LAB-WB-0042",
            serialNumber: "SN-9988776655",
            allocatedUserSid: "S-1-5-21-1001-2002-3003-1104",
            qrLabelRevoked: false);

        var label = AssetQrLabelFormatter.BuildLabel(asset);

        Assert.Equal("LAB-WB-0042", label.AssetNumber);
        Assert.Equal("site-dfir-01", label.SiteId);
        Assert.Equal("ForensicWriteBlocker", label.Category);
        Assert.False(label.QrLabelRevoked);
        Assert.Equal($"cordon-hive://asset/{assetId:D}", label.OpaqueUri);

        Assert.DoesNotContain(asset.SerialNumber!, label.OpaqueUri, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(asset.AllocatedUserSid!, label.OpaqueUri, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(asset.AssetNumber, label.OpaqueUri, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("token", label.OpaqueUri, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("password", label.OpaqueUri, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("?", label.OpaqueUri, StringComparison.Ordinal);
        Assert.DoesNotContain("@", label.OpaqueUri, StringComparison.Ordinal);
    }

    [Fact]
    public void V30_AssetQrLabelFormatter_BuildLabel_RejectsRevokedQrLabel()
    {
        var asset = CreateSummaryDto(
            assetId: Guid.NewGuid(),
            assetNumber: "LAB-MON-0007",
            serialNumber: "MON-12345",
            allocatedUserSid: null,
            qrLabelRevoked: true);

        var ex = Assert.Throws<InvalidOperationException>(() => AssetQrLabelFormatter.BuildLabel(asset));
        Assert.Contains("revoked", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("https://evil.example/asset/11111111-1111-1111-1111-111111111111")]
    [InlineData("http://cordon-hive/asset/11111111-1111-1111-1111-111111111111")]
    [InlineData("https://hive.internal/assets?id=11111111-1111-1111-1111-111111111111&token=abc")]
    [InlineData("cordon-hive://asset/00000000-0000-0000-0000-000000000000")]
    [InlineData("cordon-hive://asset/11111111-1111-1111-1111-111111111111?secret=123")]
    [InlineData("cordon-hive://asset/11111111-1111-1111-1111-111111111111/extra")]
    [InlineData("cordon-hive://asset/not-a-guid")]
    public void V30_AssetQrLabelFormatter_TryParseScannedPayload_RejectsExternalAndMalformedPayloads(string? scannedText)
    {
        var ok = AssetQrLabelFormatter.TryParseScannedPayload(scannedText, out var parsedAssetId);

        Assert.False(ok);
        Assert.Equal(Guid.Empty, parsedAssetId);
    }

    [Fact]
    public void V30_AssetQrLabelFormatter_TryParseScannedPayload_ParsesValidOpaqueUri()
    {
        var assetId = Guid.Parse("a3f1c2d4-5b6e-4789-9abc-def012345678");
        var label = AssetQrLabelFormatter.BuildLabel(CreateSummaryDto(
            assetId: assetId,
            assetNumber: "LAB-DNG-0011",
            serialNumber: "DNG-9988",
            allocatedUserSid: "S-1-5-21-123-456-789-1001",
            qrLabelRevoked: false));

        Assert.True(AssetQrLabelFormatter.TryParseScannedPayload(label.OpaqueUri, out var parsed));
        Assert.Equal(assetId, parsed);

        Assert.True(AssetQrLabelFormatter.TryParseScannedPayload($"  {label.OpaqueUri.ToUpperInvariant()}  ", out var parsedTrimmed));
        Assert.Equal(assetId, parsedTrimmed);
    }

    private static AssetSummaryDto CreateSummaryDto(
        Guid assetId,
        string assetNumber,
        string? serialNumber,
        string? allocatedUserSid,
        bool qrLabelRevoked) =>
        new(
            AssetId: assetId,
            AssetNumber: assetNumber,
            Category: "ForensicWriteBlocker",
            SiteId: "site-dfir-01",
            Status: "Available",
            Condition: "Good",
            Manufacturer: "Tableau",
            Model: "T35u",
            SerialNumber: serialNumber,
            SerialProvenance: "Manual",
            LocationLabel: "Bench-A",
            LinkedDeviceId: null,
            AllocatedUserSid: allocatedUserSid,
            QrLabelRevoked: qrLabelRevoked,
            RowVersion: 1,
            UpdatedAtUtc: DateTimeOffset.UtcNow);

    private static void AssertNoCalibrationOrOperationalClaim(string text)
    {
        foreach (var forbidden in ForbiddenCalibrationOrReadinessClaims)
        {
            Assert.DoesNotContain(forbidden, text, StringComparison.OrdinalIgnoreCase);
        }
    }

    private sealed class FakePeripheralDiscoverySource : WindowsPermittedPeripheralDiscoverer.IPeripheralDiscoverySource
    {
        public IReadOnlyList<WindowsPermittedPeripheralDiscoverer.PnpDeviceEntry> DisplayEntries { get; init; } = [];
        public IReadOnlyList<WindowsPermittedPeripheralDiscoverer.PnpDeviceEntry> UsbEntries { get; init; } = [];
        public int UsbStorCount { get; init; }
        public IReadOnlyList<WindowsPermittedPeripheralDiscoverer.NetworkNicEntry> NetworkInterfaces { get; init; } = [];
        public IReadOnlyList<WindowsPermittedPeripheralDiscoverer.ExcludedDriveEntry> NonFixedDrives { get; init; } = [];

        public IReadOnlyList<WindowsPermittedPeripheralDiscoverer.PnpDeviceEntry> ReadDisplayEntries() => DisplayEntries;
        public IReadOnlyList<WindowsPermittedPeripheralDiscoverer.PnpDeviceEntry> ReadUsbEntries() => UsbEntries;
        public int CountUsbStorEntries() => UsbStorCount;
        public IReadOnlyList<WindowsPermittedPeripheralDiscoverer.NetworkNicEntry> ReadNetworkInterfaces() => NetworkInterfaces;
        public IReadOnlyList<WindowsPermittedPeripheralDiscoverer.ExcludedDriveEntry> ReadNonFixedDrives() => NonFixedDrives;
    }
}
