using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Hive.Windows.Tests;

public sealed class HighAvailabilityDrillScriptTests : IDisposable
{
    private readonly string _tempDir;

    public HighAvailabilityDrillScriptTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"CordonHive.HaDrillTests.{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
            // Best-effort cleanup.
        }
    }

    [Fact]
    public async Task HaFailoverDrillScript_DryRun_VerifiesArtifactsAndEscrowKeyVersion_AndFailsOnTamper()
    {
        var repoRoot = ResolveRepoRoot();
        var scriptPath = Path.Combine(repoRoot, "scripts", "ha-failover-drill.ps1");
        Assert.True(File.Exists(scriptPath), $"Missing script: {scriptPath}");

        var artifactRoot = Path.Combine(_tempDir, "artifacts");
        Directory.CreateDirectory(artifactRoot);
        var pkgPath = Path.Combine(artifactRoot, "sample.pkg");
        var pkgBytes = Encoding.UTF8.GetBytes("IMMUTABLE-SIGNED-PACKAGE-BYTES");
        await File.WriteAllBytesAsync(pkgPath, pkgBytes);
        var sha = Convert.ToHexString(SHA256.HashData(pkgBytes)).ToLowerInvariant();

        var manifestPath = Path.Combine(_tempDir, "drill-manifest.json");
        var manifestJson = JsonSerializer.Serialize(new
        {
            lastBackupUtc = DateTimeOffset.UtcNow.AddMinutes(-15).ToString("O"),
            artifacts = new[]
            {
                new { relativePath = "sample.pkg", sha256 = sha }
            }
        });
        await File.WriteAllTextAsync(manifestPath, manifestJson);

        var (exitCode, stdout, stderr) = await RunPwshAsync(
            $"-NoProfile -ExecutionPolicy Bypass -File \"{scriptPath}\" -ManifestPath \"{manifestPath}\" -ArtifactRoot \"{artifactRoot}\" -DryRun");
        Assert.True(exitCode == 0, $"Drill script failed unexpectedly: {stderr}");

        using (var doc = JsonDocument.Parse(stdout))
        {
            Assert.True(doc.RootElement.GetProperty("artifactVerified").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("escrowKeyVersionVerified").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("meetsRpo").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("meetsRto").GetBoolean());
        }

        // Escrow key version mismatch must fail closed.
        var (badKeyCode, _, _) = await RunPwshAsync(
            $"-NoProfile -ExecutionPolicy Bypass -File \"{scriptPath}\" -ManifestPath \"{manifestPath}\" -ArtifactRoot \"{artifactRoot}\" -ExpectedEscrowKeyVersion 1 -ObservedEscrowKeyVersion 2 -DryRun");
        Assert.NotEqual(0, badKeyCode);

        // Tampered artifact must fail closed.
        await File.WriteAllTextAsync(pkgPath, "TAMPERED-BYTES");
        var (tamperCode, _, _) = await RunPwshAsync(
            $"-NoProfile -ExecutionPolicy Bypass -File \"{scriptPath}\" -ManifestPath \"{manifestPath}\" -ArtifactRoot \"{artifactRoot}\" -DryRun");
        Assert.NotEqual(0, tamperCode);
    }

    private static string ResolveRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "CordonHive.sln")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new InvalidOperationException("Could not locate CordonHive.sln from test base directory.");
    }

    private static async Task<(int ExitCode, string StdOut, string StdErr)> RunPwshAsync(string arguments)
    {
        var psi = new ProcessStartInfo("pwsh", arguments)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start pwsh.");
        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        var stderrTask = proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync();
        return (proc.ExitCode, await stdoutTask, await stderrTask);
    }
}
