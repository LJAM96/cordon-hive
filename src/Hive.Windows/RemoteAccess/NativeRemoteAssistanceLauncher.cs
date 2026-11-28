using System.ComponentModel;
using System.Diagnostics;
using System.Text.RegularExpressions;

namespace Hive.Windows.RemoteAccess;

/// <summary>
/// Validates target hostnames strictly against RFC-1123 and launches Windows Remote
/// Assistance (<c>msra.exe /offerra</c>) without shell execution.
/// </summary>
public static partial class NativeRemoteAssistanceLauncher
{
    private const int MaxHostnameLength = 253;

    [GeneratedRegex(
        @"\A[A-Za-z0-9]([A-Za-z0-9-]{0,61}[A-Za-z0-9])?(\.[A-Za-z0-9]([A-Za-z0-9-]{0,61}[A-Za-z0-9])?)*\z",
        RegexOptions.CultureInvariant)]
    private static partial Regex Rfc1123HostnameRegex();

    public static bool IsValidHostname(string? hostname)
    {
        if (string.IsNullOrWhiteSpace(hostname) || hostname.Length > MaxHostnameLength)
        {
            return false;
        }

        return Rfc1123HostnameRegex().IsMatch(hostname);
    }

    public static ProcessStartInfo BuildStartInfo(string hostname)
    {
        if (!IsValidHostname(hostname))
        {
            throw new ArgumentException("Hostname failed strict RFC-1123 validation.", nameof(hostname));
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = "msra.exe",
            UseShellExecute = false
        };
        startInfo.ArgumentList.Add("/offerra");
        startInfo.ArgumentList.Add(hostname);
        return startInfo;
    }

    public static bool Launch(string hostname, Func<ProcessStartInfo, bool>? processStarter = null)
    {
        var startInfo = BuildStartInfo(hostname);
        var starter = processStarter ?? DefaultStart;
        return starter(startInfo);
    }

    private static bool DefaultStart(ProcessStartInfo startInfo)
    {
        try
        {
            using var process = Process.Start(startInfo);
            return process is not null;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            return false;
        }
    }
}
