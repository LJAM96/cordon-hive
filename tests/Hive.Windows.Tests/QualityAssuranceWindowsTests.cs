using System.Security.Cryptography;
using System.Text;
using Hive.Contracts;
using Hive.Windows.Inventory;
using Xunit;

namespace Hive.Windows.Tests;

public sealed class QualityAssuranceWindowsTests : IDisposable
{
    private readonly string _rootDir = Path.Combine(Path.GetTempPath(), $"hive-qa-modules-{Guid.NewGuid():N}");

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_rootDir))
            {
                Directory.Delete(_rootDir, recursive: true);
            }
        }
        catch
        {
            // Best-effort cleanup.
        }
    }

    [Fact]
    public void ControlledModuleCollector_ComputesSha256ReadOnlyAndEnforcesPathSizeAndBudgetGuards()
    {
        Directory.CreateDirectory(_rootDir);
        var modulePath = Path.Combine(_rootDir, "core.bin");
        var largePath = Path.Combine(_rootDir, "oversize.bin");
        var extraPath = Path.Combine(_rootDir, "budget-skip.bin");

        var content = Encoding.UTF8.GetBytes("controlled-forensic-module-bytes");
        var expectedSha = Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();
        File.WriteAllBytes(modulePath, content);
        File.WriteAllBytes(largePath, new byte[4096]);
        File.WriteAllBytes(extraPath, Encoding.UTF8.GetBytes("extra"));

        var collector = new ControlledModuleIntegrityCollector();
        var options = new ControlledModuleCollectionOptions([_rootDir], DefaultMaxFileSizeBytes: 512, MaxFilesPerRun: 1);
        var nowUtc = new DateTimeOffset(2026, 11, 29, 15, 0, 0, TimeSpan.Zero);

        var observed = collector.InspectModules(
            options,
            [
                new ControlledModuleTarget("core.bin", "core.bin"),
                new ControlledModuleTarget("traversal.bin", @"..\outside.bin"),
                new ControlledModuleTarget("unc.bin", @"\\server\share\bad.dll"),
                new ControlledModuleTarget("missing.bin", "does-not-exist.dll"),
                new ControlledModuleTarget("budget.bin", "budget-skip.bin")
            ],
            nowUtc);

        Assert.Equal(5, observed.Count);

        var core = observed[0];
        Assert.Equal("ControlledModuleRead", core.Source);
        Assert.Equal(expectedSha, core.ObservedSha256);

        Assert.Equal("RejectedPath", observed[1].Source);
        Assert.Null(observed[1].ObservedSha256);

        Assert.Equal("RejectedPath", observed[2].Source);
        Assert.Null(observed[2].ObservedSha256);

        Assert.Equal("BudgetExceeded", observed[3].Source);
        Assert.Equal("BudgetExceeded", observed[4].Source);

        // Verify file size limit enforcement when budget permits reading largePath
        var oversizeResult = collector.InspectModules(
            new ControlledModuleCollectionOptions([_rootDir], DefaultMaxFileSizeBytes: 512, MaxFilesPerRun: 5),
            [
                new ControlledModuleTarget("oversize.bin", "oversize.bin"),
                new ControlledModuleTarget("missing.bin", "does-not-exist.dll")
            ],
            nowUtc);

        Assert.Equal("FileSizeLimitExceeded", oversizeResult[0].Source);
        Assert.Null(oversizeResult[0].ObservedSha256);
        Assert.Equal("Missing", oversizeResult[1].Source);
    }
}
