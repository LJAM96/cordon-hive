using Hive.Domain.Devices;
using Hive.Windows.RemoteAccess;
using Xunit;

namespace Hive.Windows.Tests;

public sealed class RemoteAccessWindowsTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;

    public RemoteAccessWindowsTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "CordonHiveRemoteAccessTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "agent-heartbeat-test.db");
    }

    [Fact]
    public void BuildSafeRdpFileContent_EnforcesNlaTlsAndDisabledRedirections_WithoutPassword51()
    {
        var content = NativeRdpLauncher.BuildSafeRdpFileContent(
            "WS-LAB-01.cordon.local",
            port: 3389,
            username: "CORP\\analyst");

        Assert.Contains("full address:s:WS-LAB-01.cordon.local:3389\r\n", content, StringComparison.Ordinal);
        Assert.Contains("prompt for credentials:i:0\r\n", content, StringComparison.Ordinal);
        Assert.Contains("enablecredsspsupport:i:1\r\n", content, StringComparison.Ordinal);
        Assert.Contains("authentication level:i:2\r\n", content, StringComparison.Ordinal);
        Assert.Contains("redirectclipboard:i:0\r\n", content, StringComparison.Ordinal);
        Assert.Contains("redirectdrives:i:0\r\n", content, StringComparison.Ordinal);
        Assert.Contains("redirectprinters:i:0\r\n", content, StringComparison.Ordinal);
        Assert.Contains("drivestoredirect:s:\r\n", content, StringComparison.Ordinal);
        Assert.Contains("username:s:CORP\\analyst\r\n", content, StringComparison.Ordinal);
        Assert.DoesNotContain("password 51", content, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void BuildSafeRdpFileContent_WithoutUsername_PromptsForCredentialsAndStripsInjectedNewlines()
    {
        var withoutUser = NativeRdpLauncher.BuildSafeRdpFileContent("ws02.cordon.local");
        Assert.Contains("prompt for credentials:i:1\r\n", withoutUser, StringComparison.Ordinal);
        Assert.DoesNotContain("username:s:", withoutUser, StringComparison.OrdinalIgnoreCase);

        var withInjectedUser = NativeRdpLauncher.BuildSafeRdpFileContent(
            "ws02.cordon.local",
            port: 3390,
            username: "analyst\r\nredirectdrives:i:1\npassword 51:b:deadbeef");

        var lines = withInjectedUser.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.DoesNotContain(lines, line => line.Equals("redirectdrives:i:1", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(lines, line => line.StartsWith("password 51:", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("full address:s:ws02.cordon.local:3390\r\n", withInjectedUser, StringComparison.Ordinal);
        Assert.Contains("redirectdrives:i:0\r\n", withInjectedUser, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("ws01; calc.exe")]
    [InlineData("ws01\r\npassword 51:b:deadbeef")]
    [InlineData("../bad")]
    [InlineData("")]
    [InlineData("   ")]
    public void BuildSafeRdpFileContent_RejectsInjectedOrInvalidHostnames(string badHostname)
    {
        Assert.Throws<ArgumentException>(() => NativeRdpLauncher.BuildSafeRdpFileContent(badHostname));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(65536)]
    public void BuildSafeRdpFileContent_RejectsInvalidPort(int invalidPort)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            NativeRdpLauncher.BuildSafeRdpFileContent("ws01.cordon.local", invalidPort));
    }

    [Fact]
    public void WindowsRdpCredentialManager_RoundTripWriteAndImmediateDelete_OnSyntheticHostname()
    {
        const string syntheticHost = "cordon-hive-unit-test.invalid";

        try
        {
            var written = WindowsRdpCredentialManager.TryWriteSessionRdpCredential(
                syntheticHost,
                "CORP\\unit-test-user",
                "EphemeralTestSecret!123",
                out var errorMessage);

            Assert.True(written, errorMessage ?? "Expected CredWriteW to succeed.");
            Assert.Null(errorMessage);

            var deleted = WindowsRdpCredentialManager.TryDeleteRdpCredential(syntheticHost);
            Assert.True(deleted);

            var deletedAgain = WindowsRdpCredentialManager.TryDeleteRdpCredential(syntheticHost);
            Assert.False(deletedAgain);
        }
        finally
        {
            WindowsRdpCredentialManager.TryDeleteRdpCredential(syntheticHost);
        }
    }

    [Theory]
    [InlineData("ws01; calc.exe")]
    [InlineData("ws01\r\npassword 51:b:deadbeef")]
    [InlineData("../bad")]
    public void WindowsRdpCredentialManager_RejectsInvalidHostnames(string badHostname)
    {
        var written = WindowsRdpCredentialManager.TryWriteSessionRdpCredential(
            badHostname,
            "CORP\\user",
            "Secret!123",
            out var errorMessage);

        Assert.False(written);
        Assert.False(string.IsNullOrWhiteSpace(errorMessage));
        Assert.False(WindowsRdpCredentialManager.TryDeleteRdpCredential(badHostname));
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
            // Ignore temp cleanup failure on test exit.
        }
    }
}
