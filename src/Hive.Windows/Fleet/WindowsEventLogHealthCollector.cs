using System.Globalization;
using System.Runtime.InteropServices;
using System.Xml.Linq;
using Hive.Contracts;
using Hive.Domain.Fleet;

namespace Hive.Windows.Fleet;

public sealed record RawWindowsEventRecord(
    string Channel,
    string Provider,
    int EventId,
    string Level,
    long RecordId,
    long ChannelGeneration,
    DateTimeOffset OccurredAtUtc,
    string RawMessageOrXml);

public sealed record EventLogReadResult(
    IReadOnlyList<RawWindowsEventRecord> Events,
    string? UpdatedChannelBookmarkXml,
    bool LogGapDetected = false,
    string? GapReason = null);

public interface IWindowsEventLogReader
{
    EventLogReadResult ReadChannelEvents(
        string channel,
        string? previousBookmarkXml,
        long? previousLastRecordId,
        long? previousChannelGeneration,
        int maxEvents);
}

public interface IEventLogHealthCollector
{
    (HealthEventBatchRequest Batch, string UpdatedBookmarkXml) Collect(
        Guid bootId,
        long sequence,
        string? bookmarkXml,
        IReadOnlyList<HealthRule>? customRules = null,
        IReadOnlyList<string>? channels = null);
}

/// <summary>
/// Clean XML parser for Windows Event Log rendered XML (<c>EvtRenderEventXml</c>).
/// Exposed publicly for deterministic unit testing (<c>V27</c>).
/// </summary>
public static class WindowsEventXmlParser
{
    public static bool TryParse(
        string eventXml,
        string? fallbackChannel,
        long channelGeneration,
        out RawWindowsEventRecord? record)
    {
        record = null;
        if (string.IsNullOrWhiteSpace(eventXml))
        {
            return false;
        }

        XDocument doc;
        try
        {
            doc = XDocument.Parse(eventXml);
        }
        catch
        {
            return false;
        }

        var root = doc.Root;
        if (root is null)
        {
            return false;
        }

        var ns = root.Name.Namespace;
        var system = root.Element(ns + "System");
        if (system is null)
        {
            return false;
        }

        var channel = system.Element(ns + "Channel")?.Value?.Trim();
        if (string.IsNullOrWhiteSpace(channel))
        {
            channel = fallbackChannel?.Trim();
        }

        var provider = system.Element(ns + "Provider")?.Attribute("Name")?.Value?.Trim();
        var eventIdStr = system.Element(ns + "EventID")?.Value?.Trim();
        var recordIdStr = system.Element(ns + "EventRecordID")?.Value?.Trim();

        if (string.IsNullOrWhiteSpace(channel) ||
            string.IsNullOrWhiteSpace(provider) ||
            !int.TryParse(eventIdStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var eventId) ||
            !long.TryParse(recordIdStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var recordId))
        {
            return false;
        }

        var levelRaw = system.Element(ns + "Level")?.Value?.Trim();
        var level = NormalizeLevel(levelRaw);

        var timeCreatedRaw = system.Element(ns + "TimeCreated")?.Attribute("SystemTime")?.Value?.Trim();
        var occurredAtUtc = DateTimeOffset.TryParse(
            timeCreatedRaw,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out var parsedTime)
            ? parsedTime
            : DateTimeOffset.UtcNow;

        var messageParts = new List<string>();
        var renderingInfoMessage = root.Element(ns + "RenderingInfo")?.Element(ns + "Message")?.Value;
        if (!string.IsNullOrWhiteSpace(renderingInfoMessage))
        {
            messageParts.Add(renderingInfoMessage.Trim());
        }

        var eventData = root.Element(ns + "EventData");
        if (eventData is not null)
        {
            foreach (var dataEl in eventData.Elements(ns + "Data"))
            {
                var val = dataEl.Value?.Trim();
                if (!string.IsNullOrWhiteSpace(val))
                {
                    var dataName = dataEl.Attribute("Name")?.Value?.Trim();
                    messageParts.Add(string.IsNullOrWhiteSpace(dataName) ? val : $"{dataName}={val}");
                }
            }
        }

        var rawReason = messageParts.Count > 0
            ? string.Join("; ", messageParts)
            : $"{provider} Event {eventId}";

        record = new RawWindowsEventRecord(
            Channel: channel,
            Provider: provider,
            EventId: eventId,
            Level: level,
            RecordId: recordId,
            ChannelGeneration: channelGeneration,
            OccurredAtUtc: occurredAtUtc,
            RawMessageOrXml: rawReason);

        return true;
    }

    internal static string NormalizeLevel(string? rawLevel)
    {
        if (string.IsNullOrWhiteSpace(rawLevel))
        {
            return "Information";
        }

        return rawLevel.Trim().ToLowerInvariant() switch
        {
            "1" or "critical" => "Critical",
            "2" or "error" => "Error",
            "3" or "warning" => "Warning",
            "0" or "4" or "5" or "information" or "info" or "verbose" => "Information",
            _ => "Information"
        };
    }
}

/// <summary>
/// Native Windows Event Log reader backed by <c>wevtapi.dll</c> P/Invoke.
/// Gracefully handles missing channels, empty logs, and log rollover/clear bookmarks.
/// </summary>
public sealed class NativeWindowsEventLogReader : IWindowsEventLogReader
{
    public EventLogReadResult ReadChannelEvents(
        string channel,
        string? previousBookmarkXml,
        long? previousLastRecordId,
        long? previousChannelGeneration,
        int maxEvents)
    {
        if (!EventHealthSanitizer.IsChannelAllowed(channel))
        {
            return new EventLogReadResult(Array.Empty<RawWindowsEventRecord>(), previousBookmarkXml);
        }

        var cap = Math.Clamp(maxEvents, 1, 500);
        var events = new List<RawWindowsEventRecord>();
        var logGapDetected = false;
        string? gapReason = null;

        var channelGeneration = QueryChannelCreationTime(channel, out var oldestRecordNumber);

        if (previousChannelGeneration.HasValue &&
            channelGeneration > 0 &&
            previousChannelGeneration.Value > 0 &&
            channelGeneration != previousChannelGeneration.Value)
        {
            logGapDetected = true;
            gapReason = $"Channel '{channel}' generation changed (log cleared or recreated).";
        }

        if (!logGapDetected &&
            previousLastRecordId.HasValue &&
            oldestRecordNumber.HasValue &&
            oldestRecordNumber.Value > (ulong)Math.Max(0L, previousLastRecordId.Value) + 1UL)
        {
            logGapDetected = true;
            gapReason = $"Channel '{channel}' rolled over past record {previousLastRecordId.Value} (oldest={oldestRecordNumber.Value}).";
        }

        IntPtr hQuery = IntPtr.Zero;
        IntPtr hBookmark = IntPtr.Zero;
        try
        {
            hQuery = NativeMethods.EvtQuery(
                IntPtr.Zero,
                channel,
                "*",
                NativeMethods.EvtQueryChannelPath | NativeMethods.EvtQueryForwardDirection | NativeMethods.EvtQueryTolerateQueryErrors);

            if (hQuery == IntPtr.Zero)
            {
                return new EventLogReadResult(events, previousBookmarkXml, logGapDetected, gapReason);
            }

            if (!string.IsNullOrWhiteSpace(previousBookmarkXml))
            {
                hBookmark = NativeMethods.EvtCreateBookmark(previousBookmarkXml);
                if (hBookmark != IntPtr.Zero)
                {
                    if (!NativeMethods.EvtSeek(hQuery, 1, hBookmark, 0, NativeMethods.EvtSeekRelativeToBookmark))
                    {
                        var err = Marshal.GetLastWin32Error();
                        if (err is NativeMethods.ErrorEvtEventNotFound or NativeMethods.ErrorEvtInvalidBookmark)
                        {
                            logGapDetected = true;
                            gapReason ??= $"Bookmark for channel '{channel}' is no longer present in the log; rebaselining.";
                        }

                        NativeMethods.EvtClose(hBookmark);
                        hBookmark = NativeMethods.EvtCreateBookmark(null);
                    }
                }
            }

            if (hBookmark == IntPtr.Zero)
            {
                hBookmark = NativeMethods.EvtCreateBookmark(null);
            }

            var batchSize = Math.Min(cap, 32);
            var handles = new IntPtr[batchSize];
            while (events.Count < cap)
            {
                var toFetch = (uint)Math.Min(batchSize, cap - events.Count);
                if (!NativeMethods.EvtNext(hQuery, toFetch, handles, 0, 0, out var returned) || returned == 0)
                {
                    break;
                }

                for (var i = 0; i < returned; i++)
                {
                    var hEvent = handles[i];
                    if (hEvent == IntPtr.Zero)
                    {
                        continue;
                    }

                    try
                    {
                        if (hBookmark != IntPtr.Zero)
                        {
                            NativeMethods.EvtUpdateBookmark(hBookmark, hEvent);
                        }

                        var xml = RenderXml(hEvent, NativeMethods.EvtRenderEventXml);
                        if (xml is not null && WindowsEventXmlParser.TryParse(xml, channel, channelGeneration, out var parsed) && parsed is not null)
                        {
                            events.Add(parsed);
                        }
                    }
                    finally
                    {
                        NativeMethods.EvtClose(hEvent);
                    }
                }
            }

            var updatedBookmarkXml = hBookmark != IntPtr.Zero
                ? RenderXml(hBookmark, NativeMethods.EvtRenderBookmark) ?? previousBookmarkXml
                : previousBookmarkXml;

            return new EventLogReadResult(events, updatedBookmarkXml, logGapDetected, gapReason);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            // Safe fallback on non-event environments.
            return new EventLogReadResult(events, previousBookmarkXml, logGapDetected, gapReason);
        }
        finally
        {
            if (hBookmark != IntPtr.Zero)
            {
                NativeMethods.EvtClose(hBookmark);
            }

            if (hQuery != IntPtr.Zero)
            {
                NativeMethods.EvtClose(hQuery);
            }
        }
    }

    private static long QueryChannelCreationTime(string channel, out ulong? oldestRecordNumber)
    {
        oldestRecordNumber = null;
        IntPtr hLog = IntPtr.Zero;
        try
        {
            hLog = NativeMethods.EvtOpenLog(IntPtr.Zero, channel, NativeMethods.EvtOpenChannelPath);
            if (hLog == IntPtr.Zero)
            {
                return 0L;
            }

            oldestRecordNumber = ReadLogUInt64Property(hLog, NativeMethods.EvtLogOldestRecordNumber);
            var creationTime = ReadLogUInt64Property(hLog, NativeMethods.EvtLogCreationTime);
            return creationTime.HasValue
                ? (long)Math.Min(creationTime.Value, (ulong)long.MaxValue)
                : 0L;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return 0L;
        }
        finally
        {
            if (hLog != IntPtr.Zero)
            {
                NativeMethods.EvtClose(hLog);
            }
        }
    }

    private static ulong? ReadLogUInt64Property(IntPtr hLog, uint propertyId)
    {
        // EVT_VARIANT is 16 bytes (8 bytes value + 4 bytes count + 4 bytes type)
        var buffer = Marshal.AllocHGlobal(32);
        try
        {
            if (!NativeMethods.EvtGetLogInfo(hLog, propertyId, 32, buffer, out _))
            {
                return null;
            }

            return (ulong)Marshal.ReadInt64(buffer, 0);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static string? RenderXml(IntPtr handle, uint flags)
    {
        NativeMethods.EvtRender(IntPtr.Zero, handle, flags, 0, null, out var bufferUsed, out _);
        if (bufferUsed == 0 || Marshal.GetLastWin32Error() != NativeMethods.ErrorInsufficientBuffer)
        {
            return null;
        }

        var charCount = (int)((bufferUsed + 1) / 2);
        var buffer = new char[charCount];
        if (!NativeMethods.EvtRender(IntPtr.Zero, handle, flags, bufferUsed, buffer, out _, out _))
        {
            return null;
        }

        return new string(buffer).TrimEnd('\0');
    }

    private static class NativeMethods
    {
        internal const uint EvtQueryChannelPath = 0x1;
        internal const uint EvtQueryForwardDirection = 0x100;
        internal const uint EvtQueryTolerateQueryErrors = 0x1000;
        internal const uint EvtSeekRelativeToBookmark = 3;
        internal const uint EvtRenderEventXml = 1;
        internal const uint EvtRenderBookmark = 2;
        internal const uint EvtOpenChannelPath = 0x1;
        internal const uint EvtLogCreationTime = 0;
        internal const uint EvtLogOldestRecordNumber = 6;
        internal const int ErrorInsufficientBuffer = 122;
        internal const int ErrorEvtInvalidBookmark = 15002;
        internal const int ErrorEvtEventNotFound = 15007;

        [DllImport("wevtapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        internal static extern IntPtr EvtQuery(
            IntPtr session,
            string path,
            string? query,
            uint flags);

        [DllImport("wevtapi.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool EvtSeek(
            IntPtr resultSet,
            long position,
            IntPtr bookmark,
            uint timeout,
            uint flags);

        [DllImport("wevtapi.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool EvtNext(
            IntPtr resultSet,
            uint eventsSize,
            [Out] IntPtr[] events,
            uint timeout,
            uint flags,
            out uint returned);

        [DllImport("wevtapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        internal static extern IntPtr EvtCreateBookmark(string? bookmarkXml);

        [DllImport("wevtapi.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool EvtUpdateBookmark(IntPtr bookmark, IntPtr @event);

        [DllImport("wevtapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool EvtRender(
            IntPtr context,
            IntPtr fragment,
            uint flags,
            uint bufferSize,
            [Out] char[]? buffer,
            out uint bufferUsed,
            out uint propertyCount);

        [DllImport("wevtapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        internal static extern IntPtr EvtOpenLog(
            IntPtr session,
            string path,
            uint flags);

        [DllImport("wevtapi.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool EvtGetLogInfo(
            IntPtr log,
            uint propertyId,
            uint propertyValueBufferSize,
            IntPtr propertyValueBuffer,
            out uint propertyValueBufferUsed);

        [DllImport("wevtapi.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool EvtClose(IntPtr @object);
    }
}

/// <summary>
/// Allowlist-enforcing Windows Event Log health collector.
/// Explicitly rejects the <c>Security</c> channel, detects log rollover/clear gaps,
/// redacts paths/XML/<c>DOMAIN\user</c> tokens via <see cref="EventHealthSanitizer"/>,
/// and tracks durable per-channel bookmarks.
/// </summary>
public sealed class WindowsEventLogHealthCollector : IEventLogHealthCollector
{
    private const int DefaultMaxEventsPerChannel = 100;

    private static readonly string[] DefaultChannels =
    [
        "System",
        "Application",
        "Microsoft-Windows-WHEA-Logger/Operational",
        "Microsoft-Windows-StorageSpaces-Driver/Operational",
        "Microsoft-Windows-Ntfs/Operational",
        "Microsoft-Windows-Kernel-Power/Thermal",
        "Microsoft-Windows-WindowsUpdateClient/Operational"
    ];

    private readonly IWindowsEventLogReader _reader;
    private readonly int _maxEventsPerChannel;

    public WindowsEventLogHealthCollector(
        IWindowsEventLogReader? reader = null,
        int maxEventsPerChannel = DefaultMaxEventsPerChannel)
    {
        _reader = reader ?? new NativeWindowsEventLogReader();
        _maxEventsPerChannel = Math.Clamp(maxEventsPerChannel, 1, 500);
    }

    public (HealthEventBatchRequest Batch, string UpdatedBookmarkXml) Collect(
        Guid bootId,
        long sequence,
        string? bookmarkXml,
        IReadOnlyList<HealthRule>? customRules = null,
        IReadOnlyList<string>? channels = null)
    {
        var stateByChannel = ParseBookmarksXml(bookmarkXml);
        var targetChannels = (channels is { Count: > 0 } ? channels : DefaultChannels)
            .Where(static c => !string.IsNullOrWhiteSpace(c))
            .Select(static c => c.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var sanitizedEvents = new List<SanitizedHealthEventDto>();
        var logGapDetected = false;
        var gapReasons = new List<string>();

        foreach (var channel in targetChannels)
        {
            // Enforce channel allowlist before reading any events (explicitly blocking "Security").
            if (!EventHealthSanitizer.IsChannelAllowed(channel))
            {
                continue;
            }

            stateByChannel.TryGetValue(channel, out var prevState);

            var readResult = _reader.ReadChannelEvents(
                channel,
                prevState?.BookmarkXml,
                prevState?.LastRecordId,
                prevState?.ChannelGeneration,
                _maxEventsPerChannel);

            if (readResult.LogGapDetected)
            {
                logGapDetected = true;
                if (!string.IsNullOrWhiteSpace(readResult.GapReason))
                {
                    gapReasons.Add(readResult.GapReason);
                }
            }

            var nextLastRecordId = prevState?.LastRecordId;
            var nextGeneration = prevState?.ChannelGeneration;

            foreach (var rawEvent in readResult.Events)
            {
                var eventChannel = string.IsNullOrWhiteSpace(rawEvent.Channel) ? channel : rawEvent.Channel.Trim();

                if (prevState is not null &&
                    ((prevState.ChannelGeneration.HasValue && rawEvent.ChannelGeneration != prevState.ChannelGeneration.Value) ||
                     (prevState.LastRecordId.HasValue && rawEvent.RecordId <= prevState.LastRecordId.Value)))
                {
                    logGapDetected = true;
                    gapReasons.Add($"Channel '{eventChannel}' record sequence reset or rolled over.");
                }

                if (nextLastRecordId is null || rawEvent.RecordId > nextLastRecordId.Value ||
                    (nextGeneration.HasValue && rawEvent.ChannelGeneration != nextGeneration.Value))
                {
                    nextLastRecordId = rawEvent.RecordId;
                }

                nextGeneration = rawEvent.ChannelGeneration;

                if (!EventHealthSanitizer.IsEventAllowed(eventChannel, rawEvent.Provider, customRules))
                {
                    continue;
                }

                var level = WindowsEventXmlParser.NormalizeLevel(rawEvent.Level);
                var category = ResolveCategory(eventChannel, rawEvent.Provider, rawEvent.EventId, customRules);
                var sanitizedReason = EventHealthSanitizer.SanitizeReason(rawEvent.RawMessageOrXml);

                sanitizedEvents.Add(new SanitizedHealthEventDto(
                    Channel: eventChannel,
                    Provider: rawEvent.Provider.Trim(),
                    EventId: rawEvent.EventId,
                    Level: level,
                    Category: category,
                    SanitisedReason: sanitizedReason,
                    RecordId: rawEvent.RecordId,
                    ChannelGeneration: rawEvent.ChannelGeneration,
                    OccurredAtUtc: rawEvent.OccurredAtUtc));
            }

            var updatedChannelBookmark = !string.IsNullOrWhiteSpace(readResult.UpdatedChannelBookmarkXml)
                ? readResult.UpdatedChannelBookmarkXml
                : prevState?.BookmarkXml;

            if (updatedChannelBookmark is not null || nextLastRecordId.HasValue || nextGeneration.HasValue)
            {
                stateByChannel[channel] = new ChannelBookmarkState(
                    Channel: channel,
                    BookmarkXml: updatedChannelBookmark,
                    LastRecordId: nextLastRecordId,
                    ChannelGeneration: nextGeneration);
            }
        }

        var combinedGapReason = logGapDetected
            ? EventHealthSanitizer.SanitizeReason(
                gapReasons.Count > 0 ? string.Join(" | ", gapReasons.Distinct()) : "Event log gap or clear detected.")
            : null;

        var batch = new HealthEventBatchRequest(
            BootId: bootId,
            Sequence: sequence,
            LogGapDetected: logGapDetected,
            GapReason: combinedGapReason,
            Events: sanitizedEvents);

        var serializedBookmarkXml = SerializeBookmarksXml(stateByChannel.Values);
        return (batch, serializedBookmarkXml);
    }

    private static string ResolveCategory(
        string channel,
        string provider,
        int eventId,
        IReadOnlyList<HealthRule>? customRules)
    {
        var matchingRule = customRules?.FirstOrDefault(r =>
            r.IsEnabled &&
            string.Equals(r.Channel, channel, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(r.Provider, provider, StringComparison.OrdinalIgnoreCase) &&
            r.EventId == eventId);

        if (matchingRule is not null && !string.IsNullOrWhiteSpace(matchingRule.Category))
        {
            return matchingRule.Category.Trim();
        }

        if (provider.Contains("WHEA", StringComparison.OrdinalIgnoreCase))
        {
            return "Hardware";
        }

        if (provider.Equals("disk", StringComparison.OrdinalIgnoreCase) ||
            provider.Equals("stornvme", StringComparison.OrdinalIgnoreCase) ||
            provider.Contains("Ntfs", StringComparison.OrdinalIgnoreCase))
        {
            return "Storage";
        }

        if (provider.Contains("Kernel-Power", StringComparison.OrdinalIgnoreCase) ||
            provider.Equals("BugCheck", StringComparison.OrdinalIgnoreCase))
        {
            return "Power";
        }

        if (provider.Contains("WindowsUpdate", StringComparison.OrdinalIgnoreCase))
        {
            return "WindowsUpdate";
        }

        if (provider.Equals("Service Control Manager", StringComparison.OrdinalIgnoreCase))
        {
            return "Service";
        }

        if (provider.Equals("Application Error", StringComparison.OrdinalIgnoreCase))
        {
            return "Application";
        }

        return "System";
    }

    internal static Dictionary<string, ChannelBookmarkState> ParseBookmarksXml(string? bookmarkXml)
    {
        var map = new Dictionary<string, ChannelBookmarkState>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(bookmarkXml))
        {
            return map;
        }

        try
        {
            var doc = XDocument.Parse(bookmarkXml);
            var root = doc.Root;
            if (root is null)
            {
                return map;
            }

            if (string.Equals(root.Name.LocalName, "HiveBookmarks", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var el in root.Elements("Channel"))
                {
                    var name = el.Attribute("Name")?.Value?.Trim();
                    if (string.IsNullOrWhiteSpace(name))
                    {
                        continue;
                    }

                    long? lastRecordId = long.TryParse(
                        el.Attribute("LastRecordId")?.Value,
                        NumberStyles.Integer,
                        CultureInfo.InvariantCulture,
                        out var parsedRec)
                        ? parsedRec
                        : null;

                    long? generation = long.TryParse(
                        el.Attribute("Generation")?.Value,
                        NumberStyles.Integer,
                        CultureInfo.InvariantCulture,
                        out var parsedGen)
                        ? parsedGen
                        : null;

                    var rawInner = string.IsNullOrWhiteSpace(el.Value) ? null : el.Value.Trim();
                    map[name] = new ChannelBookmarkState(name, rawInner, lastRecordId, generation);
                }
            }
            else if (string.Equals(root.Name.LocalName, "BookmarkList", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var bm in root.Elements("Bookmark"))
                {
                    var name = bm.Attribute("Channel")?.Value?.Trim();
                    if (string.IsNullOrWhiteSpace(name))
                    {
                        continue;
                    }

                    long? recordId = long.TryParse(
                        bm.Attribute("RecordId")?.Value,
                        NumberStyles.Integer,
                        CultureInfo.InvariantCulture,
                        out var parsedRec)
                        ? parsedRec
                        : null;

                    var singleList = new XElement("BookmarkList", bm).ToString(SaveOptions.DisableFormatting);
                    map[name] = new ChannelBookmarkState(name, singleList, recordId, null);
                }
            }
        }
        catch
        {
            // Ignore malformed bookmark XML and rebaseline cleanly.
        }

        return map;
    }

    internal static string SerializeBookmarksXml(IEnumerable<ChannelBookmarkState> states)
    {
        var root = new XElement("HiveBookmarks");
        foreach (var state in states.OrderBy(static s => s.Channel, StringComparer.OrdinalIgnoreCase))
        {
            var el = new XElement("Channel", new XAttribute("Name", state.Channel));
            if (state.LastRecordId.HasValue)
            {
                el.Add(new XAttribute("LastRecordId", state.LastRecordId.Value.ToString(CultureInfo.InvariantCulture)));
            }

            if (state.ChannelGeneration.HasValue)
            {
                el.Add(new XAttribute("Generation", state.ChannelGeneration.Value.ToString(CultureInfo.InvariantCulture)));
            }

            if (!string.IsNullOrWhiteSpace(state.BookmarkXml))
            {
                el.Value = state.BookmarkXml;
            }

            root.Add(el);
        }

        return root.ToString(SaveOptions.DisableFormatting);
    }

    internal sealed record ChannelBookmarkState(
        string Channel,
        string? BookmarkXml,
        long? LastRecordId,
        long? ChannelGeneration);
}
