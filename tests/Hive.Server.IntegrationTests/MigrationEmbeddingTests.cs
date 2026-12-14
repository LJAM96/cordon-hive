using Hive.Infrastructure.Repositories;
using Xunit;

namespace Hive.Server.IntegrationTests;

/// <summary>Integration tests use in-memory stores, so a migration left out of the build would only fail on a real server.</summary>
public sealed class MigrationEmbeddingTests
{
    [Fact]
    public void EveryMigrationFile_IsBuiltIntoTheServer()
    {
        var dir = Path.GetDirectoryName(typeof(MigrationEmbeddingTests).Assembly.Location)!;
        while (!Directory.Exists(Path.Combine(dir, "src", "Hive.Infrastructure", "Migrations")))
        {
            dir = Path.GetDirectoryName(dir) ?? throw new DirectoryNotFoundException("Repository root not found.");
        }

        var files = Directory.GetFiles(Path.Combine(dir, "src", "Hive.Infrastructure", "Migrations"), "*.sql")
            .Select(Path.GetFileName)
            .Order(StringComparer.Ordinal)
            .ToArray();
        var embedded = typeof(PackageStorageOptions).Assembly.GetManifestResourceNames();

        Assert.NotEmpty(files);
        Assert.All(files, file => Assert.Contains(embedded, name => name.EndsWith("." + file, StringComparison.Ordinal)));
    }
}
