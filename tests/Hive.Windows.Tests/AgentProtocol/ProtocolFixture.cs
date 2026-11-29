using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Hive.Windows.Ipc;
using Xunit;

namespace Hive.Windows.Tests.AgentProtocol;

/// <summary>
/// Shared helper for reading, comparing, and optionally regenerating language-neutral
/// v1 agent protocol fixtures under repository-root <c>protocol/agent-v1/</c>.
/// </summary>
internal static class ProtocolFixture
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static readonly DateTimeOffset FixedUtc = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public static JsonSerializerOptions PrettySerializerOptions { get; } = CreatePrettyOptions();

    public static JsonSerializerOptions SchemaSerializerOptions { get; } = CreateSchemaOptions();

    public static string RepoRoot { get; } = FindRepoRoot();

    public static string ProtocolRoot => Path.Combine(RepoRoot, "protocol", "agent-v1");

    public static string ResolvePath(string relativePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);
        var normalized = relativePath.Replace('/', Path.DirectorySeparatorChar);
        return Path.Combine(ProtocolRoot, normalized);
    }

    public static string NormalizeLineEndings(string content)
    {
        var lf = content.Replace("\r\n", "\n", StringComparison.Ordinal)
                        .Replace("\r", "\n", StringComparison.Ordinal);
        return lf.TrimEnd('\n') + "\n";
    }

    public static string SerializePretty<T>(T value) =>
        NormalizeLineEndings(JsonSerializer.Serialize(value, PrettySerializerOptions));

    public static string SerializeCompact<T>(T value) =>
        JsonSerializer.Serialize(value, NamedPipeFraming.SerializerOptions);

    public static byte[] SerializeCompactUtf8<T>(T value) =>
        JsonSerializer.SerializeToUtf8Bytes(value, NamedPipeFraming.SerializerOptions);

    public static T Deserialize<T>(string json) =>
        JsonSerializer.Deserialize<T>(json, NamedPipeFraming.SerializerOptions)
        ?? throw new InvalidDataException($"Deserializing {typeof(T).Name} returned null.");

    public static string ReadFixtureText(string relativePath)
    {
        var fullPath = ResolvePath(relativePath);
        if (!File.Exists(fullPath))
        {
            Assert.Fail($"Missing protocol fixture '{relativePath}'. Set HIVE_UPDATE_FIXTURES=1 and re-run AgentProtocol tests to generate.");
        }

        return NormalizeLineEndings(File.ReadAllText(fullPath, Utf8NoBom));
    }

    public static void AssertMatches(string relativePath, string actualContent)
    {
        var fullPath = ResolvePath(relativePath);
        var normalizedActual = NormalizeLineEndings(actualContent);

        if (string.Equals(Environment.GetEnvironmentVariable("HIVE_UPDATE_FIXTURES"), "1", StringComparison.Ordinal))
        {
            var dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            File.WriteAllText(fullPath, normalizedActual, Utf8NoBom);
            return;
        }

        if (!File.Exists(fullPath))
        {
            Assert.Fail($"Missing protocol fixture '{relativePath}'. Set HIVE_UPDATE_FIXTURES=1 and re-run AgentProtocol tests to generate.");
        }

        var expected = NormalizeLineEndings(File.ReadAllText(fullPath, Utf8NoBom));
        Assert.Equal(expected, normalizedActual);
    }

    private static JsonSerializerOptions CreatePrettyOptions()
    {
        var options = new JsonSerializerOptions(NamedPipeFraming.SerializerOptions)
        {
            TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
            WriteIndented = true
        };
        options.MakeReadOnly();
        return options;
    }

    private static JsonSerializerOptions CreateSchemaOptions()
    {
        var options = new JsonSerializerOptions(NamedPipeFraming.SerializerOptions)
        {
            TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
            WriteIndented = true
        };
        options.MakeReadOnly();
        return options;
    }

    private static string FindRepoRoot()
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

        throw new DirectoryNotFoundException("Could not locate CordonHive.sln above AppContext.BaseDirectory.");
    }
}
