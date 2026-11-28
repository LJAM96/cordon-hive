using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Hive.Domain.Lifecycle;

namespace Hive.Installer;

public sealed record ComponentUpdateJournalEntry(
    Guid AttemptId,
    string Component,
    long FromSequence,
    long ToSequence,
    ComponentUpdateState State,
    bool PreservedProtectionLockActive,
    string? RecoveryReference,
    DateTimeOffset UpdatedAtUtc);

/// <summary>
/// Atomic crash-safe journal for component update attempts and restart/power-loss recovery (FR19, V28).
/// </summary>
public static class ComponentUpdateJournal
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };

    public static void Save(string journalPath, ComponentUpdateJournalEntry entry)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(journalPath);
        ArgumentNullException.ThrowIfNull(entry);

        var fullPath = Path.GetFullPath(journalPath);
        var directory = Path.GetDirectoryName(fullPath)
                        ?? throw new InvalidOperationException($"Cannot determine directory for journal path '{journalPath}'.");
        Directory.CreateDirectory(directory);

        var tempPath = Path.Combine(directory, $".{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp");
        var json = JsonSerializer.Serialize(entry, SerializerOptions);

        try
        {
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)))
            {
                writer.Write(json);
                writer.Flush();
                stream.Flush(flushToDisk: true);
            }

            File.Move(tempPath, fullPath, overwrite: true);
        }
        catch
        {
            TryDeleteQuietly(tempPath);
            throw;
        }
    }

    public static ComponentUpdateJournalEntry? Load(string journalPath)
    {
        if (string.IsNullOrWhiteSpace(journalPath) || !File.Exists(journalPath))
        {
            return null;
        }

        var json = File.ReadAllText(journalPath, Encoding.UTF8);
        return JsonSerializer.Deserialize<ComponentUpdateJournalEntry>(json, SerializerOptions);
    }

    public static void Clear(string journalPath)
    {
        if (string.IsNullOrWhiteSpace(journalPath))
        {
            return;
        }

        if (File.Exists(journalPath))
        {
            File.Delete(journalPath);
        }
    }

    public static ComponentUpdateJournalEntry? RecoverAfterUnexpectedRestart(
        string journalPath,
        DateTimeOffset? utcNow = null)
    {
        var entry = Load(journalPath);
        if (entry is null)
        {
            return null;
        }

        if (entry.State is ComponentUpdateState.Installing
            or ComponentUpdateState.Downloading
            or ComponentUpdateState.Verifying)
        {
            var recovered = entry with
            {
                State = ComponentUpdateState.Unknown,
                UpdatedAtUtc = utcNow ?? DateTimeOffset.UtcNow
            };

            // Persist the recovered Unknown state while preserving PreservedProtectionLockActive
            // and without clearing any safety or recovery references.
            Save(journalPath, recovered);
            return recovered;
        }

        return entry;
    }

    private static void TryDeleteQuietly(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Best-effort cleanup of orphaned temp journal file.
        }
    }
}
