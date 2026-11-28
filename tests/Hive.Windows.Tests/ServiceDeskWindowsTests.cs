using System.Security.Principal;
using Hive.Contracts;
using Hive.Domain.Support;
using Hive.Windows.Support;
using Xunit;

namespace Hive.Windows.Tests;

public sealed class ServiceDeskWindowsTests
{
    [Fact]
    public void V31_DiagnosticPreviewBuilder_BuildPreview_OptOutFields_RemovesContentAndUpdatesFieldLists()
    {
        var deviceId = Guid.NewGuid();
        var capturedAt = new DateTimeOffset(2026, 11, 28, 18, 0, 0, TimeSpan.Zero);

        var preview = DiagnosticPreviewBuilder.BuildPreview(
            deviceId: deviceId,
            hostname: "DFIR-WS-01",
            osVersion: "Microsoft Windows NT 10.0.26100.0",
            agentVersion: "2.4.1",
            userSid: "S-1-5-21-1001-2002-3003-1001",
            networkSummary: "NetworkAvailable=True; ActiveNonLoopbackInterfaces=1",
            healthSummary: "OSArch=X64; UptimeMs=120000",
            recentEventSummary: "Event 1001 in System channel",
            optOutFields: ["NetworkSummary", "RecentEventSummary"],
            capturedAtUtc: capturedAt);

        Assert.False(string.IsNullOrWhiteSpace(preview.BundleId));
        Assert.Equal(deviceId, preview.DeviceId);
        Assert.Equal("DFIR-WS-01", preview.Hostname);
        Assert.Equal("Microsoft Windows NT 10.0.26100.0", preview.OsVersion);
        Assert.Equal("2.4.1", preview.AgentVersion);
        Assert.Equal(capturedAt, preview.CapturedAtUtc);
        Assert.Equal("S-1-***-1001", preview.RedactedUserSid);
        Assert.Equal("OSArch=X64; UptimeMs=120000", preview.HealthSummary);

        Assert.Null(preview.NetworkSummary);
        Assert.Null(preview.RecentEventSummary);

        Assert.Contains("NetworkSummary", preview.RemovedFields, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("RecentEventSummary", preview.RemovedFields, StringComparer.OrdinalIgnoreCase);

        Assert.DoesNotContain("NetworkSummary", preview.IncludedFields, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("RecentEventSummary", preview.IncludedFields, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("Hostname", preview.IncludedFields, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("HealthSummary", preview.IncludedFields, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void V31_DiagnosticPreviewBuilder_BuildPreview_RedactsPathsUncSharesCredentialsAndSids()
    {
        var rawSid = "S-1-5-21-3948271654-1122334455-6677889900-1001";
        var preview = DiagnosticPreviewBuilder.BuildPreview(
            deviceId: Guid.NewGuid(),
            hostname: "LAB-PC-09",
            osVersion: "Windows 11",
            agentVersion: "2.4.1",
            userSid: rawSid,
            networkSummary: @"Mapped \\fileserver\evidence\case42 with bearer eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.abc.def",
            healthSummary: @"Profile C:\Users\alice\Desktop\notes.txt password=SuperSecretValue123! token=tok_live_999",
            recentEventSummary: $@"Session for {rawSid} accessed evidence\case-99\image.e01",
            capturedAtUtc: DateTimeOffset.UtcNow);

        Assert.Equal("S-1-***-1001", preview.RedactedUserSid);
        Assert.DoesNotContain(rawSid, preview.RedactedUserSid, StringComparison.OrdinalIgnoreCase);

        Assert.NotNull(preview.NetworkSummary);
        Assert.DoesNotContain("fileserver", preview.NetworkSummary, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("eyJhbGciOi", preview.NetworkSummary, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(@"\\<redacted-host>\<redacted-share>", preview.NetworkSummary, StringComparison.Ordinal);
        Assert.Contains("<redacted-secret>", preview.NetworkSummary, StringComparison.Ordinal);

        Assert.NotNull(preview.HealthSummary);
        Assert.DoesNotContain("alice", preview.HealthSummary, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SuperSecretValue123", preview.HealthSummary, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("tok_live_999", preview.HealthSummary, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(@"C:\Users\<redacted>", preview.HealthSummary, StringComparison.Ordinal);
        Assert.Contains("<redacted-secret>", preview.HealthSummary, StringComparison.Ordinal);

        Assert.NotNull(preview.RecentEventSummary);
        Assert.DoesNotContain(rawSid, preview.RecentEventSummary, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("S-1-***-1001", preview.RecentEventSummary, StringComparison.Ordinal);
        Assert.DoesNotContain("image.e01", preview.RecentEventSummary, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("<redacted-evidence-path>", preview.RecentEventSummary, StringComparison.Ordinal);
    }

    [Fact]
    public void V31_DiagnosticPreviewBuilder_CaptureLocalPreview_ProducesValidSanitizedDto()
    {
        var deviceId = Guid.NewGuid();
        var preview = DiagnosticPreviewBuilder.CaptureLocalPreview(
            deviceId: deviceId,
            agentVersion: "2.4.1-test",
            optOutFields: ["RecentEventSummary"]);

        Assert.False(string.IsNullOrWhiteSpace(preview.BundleId));
        Assert.Equal(deviceId, preview.DeviceId);
        Assert.Equal(Environment.MachineName, preview.Hostname);
        Assert.Equal(Environment.OSVersion.VersionString, preview.OsVersion);
        Assert.Equal("2.4.1-test", preview.AgentVersion);
        Assert.NotEqual(default, preview.CapturedAtUtc);

        Assert.NotNull(preview.NetworkSummary);
        Assert.NotNull(preview.HealthSummary);
        Assert.Null(preview.RecentEventSummary);

        Assert.Contains("RecentEventSummary", preview.RemovedFields, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("RecentEventSummary", preview.IncludedFields, StringComparer.OrdinalIgnoreCase);

        var currentSid = WindowsIdentity.GetCurrent().User?.Value;
        if (!string.IsNullOrWhiteSpace(currentSid))
        {
            Assert.Equal(DiagnosticBundleSanitizer.RedactSid(currentSid), preview.RedactedUserSid);
            if (currentSid.Contains('-', StringComparison.Ordinal) && currentSid.Length > 10)
            {
                Assert.DoesNotContain(currentSid, preview.RedactedUserSid ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            }
        }
    }
}
