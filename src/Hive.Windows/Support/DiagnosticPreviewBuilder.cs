using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.RegularExpressions;
using Hive.Contracts;
using Hive.Domain.Support;

namespace Hive.Windows.Support;

/// <summary>
/// Side-effect-free builder for workstation diagnostic bundle previews (FR23, V31).
/// Never queries <c>Win32_Product</c>, never accesses evidence/case files, and always
/// enforces <see cref="DiagnosticBundleSanitizer"/> redaction and opt-out rules.
/// </summary>
public static partial class DiagnosticPreviewBuilder
{
    [GeneratedRegex(@"\bS-1-\d+(?:-\d+)+\b", RegexOptions.CultureInvariant)]
    private static partial Regex WindowsSidRegex();

    public static DiagnosticBundlePreviewDto BuildPreview(
        Guid? deviceId = null,
        string? hostname = null,
        string? osVersion = null,
        string? agentVersion = null,
        string? userSid = null,
        string? networkSummary = null,
        string? healthSummary = null,
        string? recentEventSummary = null,
        IReadOnlyCollection<string>? optOutFields = null,
        DateTimeOffset? capturedAtUtc = null,
        string? bundleId = null)
    {
        var rawPreview = new DiagnosticBundlePreviewDto(
            BundleId: string.IsNullOrWhiteSpace(bundleId) ? Guid.NewGuid().ToString("N") : bundleId.Trim(),
            DeviceId: deviceId,
            Hostname: RedactInlineSids(hostname),
            OsVersion: RedactInlineSids(osVersion),
            AgentVersion: RedactInlineSids(agentVersion),
            CapturedAtUtc: capturedAtUtc ?? DateTimeOffset.UtcNow,
            RedactedUserSid: DiagnosticBundleSanitizer.RedactSid(userSid),
            NetworkSummary: RedactInlineSids(networkSummary),
            HealthSummary: RedactInlineSids(healthSummary),
            RecentEventSummary: RedactInlineSids(recentEventSummary),
            IncludedFields: Array.Empty<string>(),
            RemovedFields: Array.Empty<string>());

        return DiagnosticBundleSanitizer.Sanitize(rawPreview, optOutFields);
    }

    public static DiagnosticBundlePreviewDto CaptureLocalPreview(
        Guid? deviceId,
        string? agentVersion,
        IReadOnlyCollection<string>? optOutFields = null)
    {
        var currentSid = TryGetCurrentUserSid();
        var redactedSid = DiagnosticBundleSanitizer.RedactSid(currentSid);

        return BuildPreview(
            deviceId: deviceId,
            hostname: Environment.MachineName,
            osVersion: Environment.OSVersion.VersionString,
            agentVersion: agentVersion,
            userSid: redactedSid,
            networkSummary: CaptureSafeNetworkSummary(),
            healthSummary: CaptureSafeHealthSummary(),
            recentEventSummary: "Allowlisted diagnostic channels only; Security log and evidence paths excluded.",
            optOutFields: optOutFields,
            capturedAtUtc: DateTimeOffset.UtcNow);
    }

    private static string? RedactInlineSids(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return value;
        }

        return WindowsSidRegex().Replace(
            value,
            static match => DiagnosticBundleSanitizer.RedactSid(match.Value) ?? "***");
    }

    private static string? TryGetCurrentUserSid()
    {
        try
        {
            return WindowsIdentity.GetCurrent().User?.Value;
        }
        catch
        {
            return null;
        }
    }

    private static string CaptureSafeNetworkSummary()
    {
        try
        {
            var isNetworkAvailable = NetworkInterface.GetIsNetworkAvailable();
            var activeInterfaces = NetworkInterface.GetAllNetworkInterfaces()
                .Count(static nic =>
                    nic.NetworkInterfaceType != NetworkInterfaceType.Loopback &&
                    nic.OperationalStatus == OperationalStatus.Up);

            return $"NetworkAvailable={isNetworkAvailable}; ActiveNonLoopbackInterfaces={activeInterfaces}";
        }
        catch
        {
            return "NetworkAvailable=Unknown";
        }
    }

    private static string CaptureSafeHealthSummary()
    {
        var uptimeMs = Math.Max(0, Environment.TickCount64);
        return $"OSArch={RuntimeInformation.OSArchitecture}; ProcessArch={RuntimeInformation.ProcessArchitecture}; UptimeMs={uptimeMs}; ProcessorCount={Environment.ProcessorCount}";
    }
}
