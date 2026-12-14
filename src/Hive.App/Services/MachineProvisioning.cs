using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Win32;

namespace Hive.App.Services;

/// <summary>
/// Machine-wide setup run from the Velopack install/update/uninstall hooks of the per-machine (MSI) package:
/// trusts the lab CA, creates the device certificate, installs/updates the Rust agent service with the lab
/// enrollment key (the agent enrolls itself, retrying until the server is reachable) and registers the app to
/// start at logon for every user. Needs elevation; does nothing for a per-user install or when the package was
/// built without a provisioning folder. Hooks have 15-30 s, so nothing here waits on the network.
/// </summary>
public static class MachineProvisioning
{
    public const string ServiceName = "CordonHiveAgent";
    private const string ProvisioningFolder = "provisioning";
    private const string ProvisioningFile = "lab-provisioning.json";
    private const string AgentFolder = "agent";
    private const string AgentExe = "hive-agent.exe";
    private const string RunKeyPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "CordonHive";
    private const string ClientAuthOid = "1.3.6.1.5.5.7.3.2";

    private static string ProgramDataDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "CordonHive");

    private static string AgentInstallDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "CordonHive", "Agent");

    public static void OnInstalled(string appDir) => Run("install", () => Provision(appDir));

    public static void OnUpdated(string appDir) => Run("update", () => Provision(appDir));

    public static void OnUninstalling() => Run("uninstall", () =>
    {
        RunSc("stop", ServiceName);
        WaitForServiceStopped(TimeSpan.FromSeconds(10));
        RunSc("delete", ServiceName);
        using var run = Registry.LocalMachine.OpenSubKey(RunKeyPath, writable: true);
        run?.DeleteValue(RunValueName, throwOnMissingValue: false);
        // The device certificate and agent.db are kept so a reinstall reuses the same enrolled identity.
    });

    private static void Run(string phase, Action action)
    {
        try
        {
            if (!IsElevated())
            {
                Log($"{phase}: not elevated (per-user install); machine provisioning skipped.");
                return;
            }

            Log($"{phase}: starting.");
            action();
            Log($"{phase}: done.");
        }
        catch (Exception ex)
        {
            // Never fail the install/update itself; the log says what to fix.
            Log($"{phase}: FAILED {ex}");
        }
    }

    private static void Provision(string appDir)
    {
        RegisterLogonAutostart(appDir);

        var provisioningPath = Path.Combine(appDir, ProvisioningFolder, ProvisioningFile);
        if (!File.Exists(provisioningPath))
        {
            Log("No provisioning file in package; agent setup skipped.");
            return;
        }

        var settings = JsonSerializer.Deserialize(
            File.ReadAllText(provisioningPath), ProvisioningJsonContext.Default.LabProvisioning)
            ?? throw new InvalidDataException("Provisioning file is empty.");
        if (string.IsNullOrWhiteSpace(settings.ApiBaseUrl))
        {
            throw new InvalidDataException("Provisioning file has no ApiBaseUrl.");
        }

        foreach (var caFile in Directory.EnumerateFiles(Path.Combine(appDir, ProvisioningFolder), "*.crt"))
        {
            TrustRootCertificate(caFile);
        }

        var thumbprint = EnsureDeviceCertificate();
        Log($"Device certificate {thumbprint}.");

        var agentBinary = InstallAgentBinary(Path.Combine(appDir, AgentFolder, AgentExe));
        // Velopack layout: <root>\Update.exe + <root>\current\ (appDir). The agent updates the install from here.
        var installRoot = Path.GetFullPath(Path.Combine(appDir, ".."));
        WriteAgentConfig(settings, thumbprint, installRoot);
        EnsureServiceRegisteredAndRestarted(agentBinary);
    }

    private static void RegisterLogonAutostart(string appDir)
    {
        var exe = Path.Combine(appDir, "Hive.App.exe");
        using var run = Registry.LocalMachine.CreateSubKey(RunKeyPath, writable: true);
        run.SetValue(RunValueName, $"\"{exe}\" {Program.BackgroundArgument}");
    }

    private static void TrustRootCertificate(string path)
    {
        using var ca = X509CertificateLoader.LoadCertificateFromFile(path);
        using var root = new X509Store(StoreName.Root, StoreLocation.LocalMachine);
        root.Open(OpenFlags.ReadWrite);
        if (root.Certificates.Find(X509FindType.FindByThumbprint, ca.Thumbprint, validOnly: false).Count == 0)
        {
            root.Add(ca);
            Log($"Trusted CA {ca.Subject} ({ca.Thumbprint}).");
        }
    }

    /// <summary>Reuses a valid device certificate, else creates a non-exportable machine key + self-signed cert.</summary>
    private static string EnsureDeviceCertificate()
    {
        var subject = $"CN={Environment.MachineName} Cordon Hive Device";
        using var my = new X509Store(StoreName.My, StoreLocation.LocalMachine);
        my.Open(OpenFlags.ReadWrite);

        var existing = my.Certificates
            .Where(c => c.Subject == subject && c.HasPrivateKey && c.NotAfter > DateTime.Now.AddDays(30))
            .OrderByDescending(c => c.NotAfter)
            .FirstOrDefault();
        if (existing is not null)
        {
            return existing.Thumbprint;
        }

        var keyParameters = new CngKeyCreationParameters
        {
            Provider = CngProvider.MicrosoftSoftwareKeyStorageProvider,
            KeyCreationOptions = CngKeyCreationOptions.MachineKey,
            ExportPolicy = CngExportPolicies.None,
            KeyUsage = CngKeyUsages.AllUsages,
        };
        keyParameters.Parameters.Add(new CngProperty("Length", BitConverter.GetBytes(2048), CngPropertyOptions.None));
        using var key = CngKey.Create(CngAlgorithm.Rsa, $"CordonHiveDevice-{Guid.NewGuid():N}", keyParameters);
        using var rsa = new RSACng(key);

        var request = new CertificateRequest(subject, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid(ClientAuthOid)], critical: false));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, critical: false));
        using var certificate = request.CreateSelfSigned(DateTimeOffset.Now.AddMinutes(-5), DateTimeOffset.Now.AddYears(2));
        my.Add(certificate);
        return certificate.Thumbprint;
    }

    /// <summary>
    /// Copies the agent to a content-addressed file name (hive-agent-&lt;hash&gt;.exe). The running agent locks its
    /// own exe, and hooks only get 15-30 s, so the hook never waits for the service to stop: the new binary goes
    /// next to the old one and the service is repointed and restarted in the background.
    /// </summary>
    private static string InstallAgentBinary(string source)
    {
        if (!File.Exists(source))
        {
            throw new FileNotFoundException("Agent binary missing from package.", source);
        }

        Directory.CreateDirectory(AgentInstallDir);
        string hash;
        using (var stream = File.OpenRead(source))
        {
            hash = Convert.ToHexString(SHA256.HashData(stream))[..12].ToLowerInvariant();
        }

        var target = Path.Combine(AgentInstallDir, $"hive-agent-{hash}.exe");
        if (!File.Exists(target) || !FilesEqual(source, target))
        {
            File.Copy(source, target, overwrite: true);
            Log($"Agent binary staged at {target}.");
        }

        // Best-effort cleanup of binaries from earlier versions (the running one stays locked and is skipped).
        foreach (var old in Directory.EnumerateFiles(AgentInstallDir, "hive-agent*.exe"))
        {
            if (!string.Equals(old, target, StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    File.Delete(old);
                }
                catch (IOException)
                {
                }
                catch (UnauthorizedAccessException)
                {
                }
            }
        }

        return target;
    }

    /// <summary>Merges installer-owned keys into the agent config, keeping anything else an admin set.</summary>
    private static void WriteAgentConfig(LabProvisioning settings, string thumbprint, string installRoot)
    {
        Directory.CreateDirectory(ProgramDataDir);
        var path = Path.Combine(ProgramDataDir, "appsettings.json");
        var root = File.Exists(path) ? JsonNode.Parse(File.ReadAllText(path)) as JsonObject ?? new() : new JsonObject();
        if (root["Agent"] is not JsonObject agent)
        {
            agent = new JsonObject();
            root["Agent"] = agent;
        }

        agent["ApiBaseUrl"] = settings.ApiBaseUrl;
        agent["SiteId"] = settings.SiteId;
        agent["CertificateThumbprint"] = thumbprint;
        agent["AppInstallRoot"] = installRoot;
        // Hardware inventory, Windows edition/build, BitLocker and pending-restart reporting (off by default).
        agent["EnableFleetIntelligenceCollection"] = true;
        if (!string.IsNullOrWhiteSpace(settings.EnrollmentKey))
        {
            agent["EnrollmentToken"] = settings.EnrollmentKey;
        }

        // The agent keeps Remote Desktop on (NLA, firewall limited to private addresses) and these accounts in
        // Remote Desktop Users, arms wired NICs for Wake-on-LAN, reports the wake capability and relays wakes
        // for its own subnet.
        agent["ConfigureRemoteDesktop"] = true;
        var wanted = settings.RemoteDesktopSids ?? [];
        var revoke = RemoteDesktopRevokeList(
            StringsOf(agent["RemoteDesktopUserSids"]), StringsOf(agent["RemoteDesktopRevokeSids"]), wanted);
        agent["RemoteDesktopUserSids"] = new JsonArray(wanted.Select(sid => (JsonNode?)JsonValue.Create(sid)).ToArray());
        agent["RemoteDesktopRevokeSids"] = new JsonArray(revoke.Select(sid => (JsonNode?)JsonValue.Create(sid)).ToArray());
        agent["ConfigureWakeOnLan"] = true;
        agent["EnableWakeRelay"] = true;

        File.WriteAllText(path, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));

        // The enrollment key is only for the agent: SYSTEM and Administrators only.
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var sid in new[] { WellKnownSidType.LocalSystemSid, WellKnownSidType.BuiltinAdministratorsSid })
        {
            security.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(sid, null), FileSystemRights.FullControl, AccessControlType.Allow));
        }

        new FileInfo(path).SetAccessControl(security);
    }

    /// <summary>
    /// Accounts the agent should take out of Remote Desktop Users: those an earlier package listed (or already
    /// marked for removal) that this package no longer lists. Kept until listed again, so removal is retried.
    /// </summary>
    internal static string[] RemoteDesktopRevokeList(
        IEnumerable<string> previouslyListed,
        IEnumerable<string> previouslyRevoked,
        IReadOnlyCollection<string> nowListed) =>
        previouslyListed.Concat(previouslyRevoked)
            .Select(sid => sid.Trim())
            .Where(sid => sid.Length > 0 && !nowListed.Contains(sid, StringComparer.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

    private static string[] StringsOf(JsonNode? node) =>
        node is JsonArray array
            ? array.Select(item => item is JsonValue value && value.TryGetValue<string>(out var text) ? text : null)
                .OfType<string>()
                .ToArray()
            : [];

    private static void EnsureServiceRegisteredAndRestarted(string agentBinary)
    {
        var binPath = $"\"{agentBinary}\"";
        if (RunSc("query", ServiceName) != 0)
        {
            RunSc("create", ServiceName, "binPath=", binPath, "start=", "auto", "DisplayName=", "Cordon Hive Agent");
            RunSc("description", ServiceName, "Cordon Hive workstation agent");
        }
        else
        {
            RunSc("config", ServiceName, "binPath=", binPath, "start=", "auto");
        }

        // Service recovery restarts the agent 5 s after it ends unexpectedly (also re-applied to services
        // created by older installers).
        RunSc("failure", ServiceName, "reset=", "86400", "actions=", "restart/5000/restart/5000/restart/5000");

        // Hooks get 15-30 s and a graceful agent stop can take longer, so instead of stop/wait/start the old agent
        // is ended and service recovery starts the new binary from the updated path. Its durable queue is SQLite.
        var running = Process.GetProcesses()
            .Where(p => p.ProcessName.StartsWith("hive-agent", StringComparison.OrdinalIgnoreCase))
            .ToList();
        foreach (var process in running)
        {
            try
            {
                process.Kill();
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // Already exited.
            }
            finally
            {
                process.Dispose();
            }
        }

        if (running.Count == 0)
        {
            RunSc("start", ServiceName);
            Log("Agent service started.");
        }
        else
        {
            Log("Agent service repointed; service recovery restarts it on the new binary.");
        }
    }

    private static void WaitForServiceStopped(TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            var output = RunScOutput("query", ServiceName);
            if (output is null || !output.Contains("STATE", StringComparison.Ordinal) ||
                output.Contains("STOPPED", StringComparison.Ordinal))
            {
                return;
            }

            Thread.Sleep(250);
        }
    }

    private static int RunSc(params string[] args)
    {
        using var process = StartSc(args);
        process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return process.ExitCode;
    }

    private static string? RunScOutput(params string[] args)
    {
        using var process = StartSc(args);
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return process.ExitCode == 0 ? output : null;
    }

    private static Process StartSc(string[] args)
    {
        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "sc.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
        };
        foreach (var arg in args)
        {
            info.ArgumentList.Add(arg);
        }

        return Process.Start(info) ?? throw new InvalidOperationException("Could not start sc.exe.");
    }

    private static bool FilesEqual(string a, string b)
    {
        using var fa = File.OpenRead(a);
        using var fb = File.OpenRead(b);
        return fa.Length == fb.Length && SHA256.HashData(fa).AsSpan().SequenceEqual(SHA256.HashData(fb));
    }

    private static bool IsElevated()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator) || identity.IsSystem;
    }

    private static void Log(string message)
    {
        try
        {
            Directory.CreateDirectory(ProgramDataDir);
            File.AppendAllText(Path.Combine(ProgramDataDir, "install.log"), $"{DateTimeOffset.Now:O} {message}{Environment.NewLine}");
        }
        catch
        {
            // Logging must never break the hook.
        }
    }
}

/// <summary>provisioning/lab-provisioning.json, generated by scripts/package-installer.ps1 (never committed).</summary>
public sealed record LabProvisioning(
    string ApiBaseUrl,
    string SiteId,
    string? EnrollmentKey,
    string[]? RemoteDesktopSids = null);

[System.Text.Json.Serialization.JsonSerializable(typeof(LabProvisioning))]
[System.Text.Json.Serialization.JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
internal sealed partial class ProvisioningJsonContext : System.Text.Json.Serialization.JsonSerializerContext;
