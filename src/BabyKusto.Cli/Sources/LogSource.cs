// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using BabyKusto.Core;

namespace BabyKusto.Cli.Sources;

/// <summary>
/// Streams text and JSON-lines log files as one row per entry. An entry starts at a line with a
/// leading timestamp (or a JSON object); following lines without one (stack traces) are appended.
/// </summary>
internal static class LogSource
{
    public const int MaxMessageChars = 64 * 1024;
    public const int MaxPatternChars = 200;

    private static readonly Regex LeadingTimestamp = new(
        @"\A\[?(?<date>\d{4}[-/]\d{2}[-/]\d{2})[Tt ](?<time>\d{2}:\d{2}(?::\d{2})?)(?:[.,](?<frac>\d{1,9}))?\s?(?<off>[Zz]|[+-]\d{2}(?::?\d{2})?)?\]?(?=[\s|\]:,;]|\z)",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex PatternTokens = new(
        @"(?<ts>\d{4}-\d{2}-\d{2}[Tt ]\d{2}:\d{2}(?::\d{2}(?:[.,]\d+)?)?(?:[Zz]|[+-]\d{2}:?\d{2})?)" +
        @"|(?<guid>\b[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}\b)" +
        @"|(?<str>(?<!\w)""[^""]*""|(?<!\w)'[^']*'(?!\w))" +
        @"|(?<hex>\b0[xX][0-9A-Fa-f]+\b|\b(?=[0-9A-Fa-f]*\d)(?=[0-9A-Fa-f]*[A-Fa-f])[0-9A-Fa-f]{8,}\b)" +
        @"|(?<n>(?<![A-Za-z_\d])-?\d+(?:\.\d+)?)",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex TemplateHole = new(@"\{[@$]?(?<name>[A-Za-z0-9_]+)(?:[,:][^}]*)?\}", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex Ansi = new(@"\x1B\[[0-9;?]*[A-Za-z]", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Dictionary<string, string> Levels = new(StringComparer.OrdinalIgnoreCase)
    {
        ["trace"] = "trace", ["verbose"] = "trace", ["trc"] = "trace", ["vrb"] = "trace",
        ["debug"] = "debug", ["dbg"] = "debug",
        ["info"] = "info", ["information"] = "info", ["inf"] = "info",
        ["warn"] = "warning", ["warning"] = "warning", ["wrn"] = "warning",
        ["error"] = "error", ["err"] = "error", ["fail"] = "error", ["eror"] = "error",
        ["fatal"] = "critical", ["critical"] = "critical", ["crit"] = "critical", ["ftl"] = "critical",
    };

    private static readonly string[] TimestampKeys = ["@t", "timestamp", "time", "ts", "@timestamp", "Timestamp"];
    private static readonly string[] LevelKeys = ["@l", "level", "lvl", "severity", "Level"];
    private static readonly string[] MessageKeys = ["@m", "message", "msg", "Message"];
    private static readonly string[] ExceptionKeys = ["@x", "exception", "Exception"];

    public static SourceTable Open(SourceSpec spec, string name, long maxRows, long maxBytes, CancellationToken ct)
    {
        spec.RejectUnknownOptions();
        var files = SourceSpec.ExpandFiles(spec.Path);
        return SourceTable.FromChunks(name, spec.Text, SourceCatalog.LogColumns, stats => Read(files, maxBytes, stats, ct), maxRows);
    }

    private const int FileColumn = 0, LineColumn = 1, TimestampColumn = 2, LevelColumn = 3, MessageColumn = 4, PatternColumn = 5, PropsColumn = 6;

    private sealed class Entry(string file, long line)
    {
        public readonly string File = file;
        public readonly long Line = line;
        public DateTime? Timestamp;
        public string Level = "";
        public readonly StringBuilder Message = new();
        public string? Template;
        public JsonNode? Props;
        public bool Truncated;

        public void Append(string text, bool newLine)
        {
            if (Truncated) return;
            var room = MaxMessageChars - Message.Length - (newLine ? 1 : 0);
            if (room <= 0) { Truncated = true; return; }
            if (newLine) Message.Append('\n');
            if (text.Length > room) { Message.Append(text, 0, room); Truncated = true; }
            else Message.Append(text);
        }
    }

    /// <summary>Per-file counters; kept in a file's cache entry so cached reads report the same warnings.</summary>
    private sealed class Counters
    {
        public long NoTimestamp, TruncatedMessages, BadJson;

        public void Save(SourceStats stats)
        {
            stats.Metadata["entriesWithoutTimestamp"] = NoTimestamp;
            stats.Metadata["truncatedMessages"] = TruncatedMessages;
            stats.Metadata["unparsedJsonLines"] = BadJson;
        }

        public void AddFrom(SourceStats stats)
        {
            NoTimestamp += Get(stats, "entriesWithoutTimestamp");
            TruncatedMessages += Get(stats, "truncatedMessages");
            BadJson += Get(stats, "unparsedJsonLines");
        }

        private static long Get(SourceStats stats, string key) => stats.Metadata.TryGetValue(key, out var v)
            ? v switch { long n => n, JsonElement { ValueKind: JsonValueKind.Number } e => e.GetInt64(), _ => 0 }
            : 0;
    }

    /// <summary>
    /// Reads each file into typed chunks (a file's entries never share a chunk with another file's). Files
    /// large enough for the <see cref="FileCache"/> are loaded from it when unchanged, and streamed into it
    /// otherwise.
    /// </summary>
    private static IEnumerable<Column[]> Read(string[] files, long maxBytes, SourceStats stats, CancellationToken ct)
    {
        stats.Metadata["files"] = (long)files.Length;
        var totals = new Counters();
        long binary = 0;
        foreach (var path in files)
        {
            if (LooksBinary(path))
            {
                binary++;
                stats.Warnings.Add($"Skipped {Path.GetFileName(path)}: it looks binary, not a text log.");
                continue;
            }
            stats.Count("filesRead");

            var cache = FileCache.For(path, "log", maxBytes);
            var fileStats = new SourceStats();
            if (cache?.TryRead(SourceCatalog.LogColumns, fileStats) is { } cached)
            {
                stats.Count("filesReadFromCache");
                totals.AddFrom(fileStats);
                foreach (var chunk in cached) yield return chunk;
                continue;
            }

            var counters = new Counters();
            foreach (var chunk in ReadFile(path, maxBytes, cache, counters, fileStats, ct)) yield return chunk;
            totals.NoTimestamp += counters.NoTimestamp;
            totals.TruncatedMessages += counters.TruncatedMessages;
            totals.BadJson += counters.BadJson;
            if (fileStats.TruncatedReason != null)
            {
                stats.TruncatedReason ??= fileStats.TruncatedReason;
                break;
            }
        }

        if (binary > 0) stats.Metadata["skippedBinaryFiles"] = binary;
        if (totals.TruncatedMessages > 0)
        {
            stats.Metadata["truncatedMessages"] = totals.TruncatedMessages;
            stats.Warnings.Add($"{totals.TruncatedMessages} entries had messages longer than {MaxMessageChars:N0} characters and were truncated.");
        }
        if (totals.BadJson > 0)
        {
            stats.Metadata["unparsedJsonLines"] = totals.BadJson;
            stats.Warnings.Add($"{totals.BadJson} lines started with '{{' but were not JSON objects; they were read as text.");
        }
        if (totals.NoTimestamp > 0)
        {
            stats.Metadata["entriesWithoutTimestamp"] = totals.NoTimestamp;
            stats.Warnings.Add($"{totals.NoTimestamp} entries have no recognized timestamp (timestamp is null); time filters and bins exclude them.");
        }
    }

    private static IEnumerable<Column[]> ReadFile(string path, long maxBytes, FileCache? cache, Counters counters, SourceStats fileStats, CancellationToken ct)
    {
        var columns = SourceCatalog.LogColumns;
        var writer = new ChunkWriter(columns, trackStringIds: true);
        var pools = new StringPool?[columns.Length];
        foreach (var c in (int[])[FileColumn, LevelColumn, MessageColumn, PatternColumn]) pools[c] = new StringPool();
        using var entry = cache?.BeginWrite(columns);

        var fileName = pools[FileColumn]!.Get(Path.GetFileName(path), out var fileId);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, FileOptions.SequentialScan);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, 1 << 16);
        Entry? pending = null;
        var fileHasTimestamps = false;
        long lineNumber = 0, bytes = 0;

        Column[] Emit()
        {
            var chunk = writer.Flush();
            entry?.Append(chunk, writer);
            writer.ClearStringIds();
            return chunk;
        }

        // Writes the pending entry as a row; true when the chunk is full.
        bool Write()
        {
            var e = pending!;
            pending = null;
            if (e.Timestamp == null) counters.NoTimestamp++;
            if (e.Truncated) counters.TruncatedMessages++;
            var message = e.Message.ToString();
            writer.SetString(FileColumn, fileName, fileId);
            writer.SetLong(LineColumn, e.Line);
            writer.SetDateTime(TimestampColumn, e.Timestamp);
            writer.SetString(LevelColumn, pools[LevelColumn]!.Get(e.Level, out var levelId), levelId);
            writer.SetString(MessageColumn, pools[MessageColumn]!.Get(message, out var messageId), messageId);
            writer.SetString(PatternColumn, pools[PatternColumn]!.Get(Pattern(e.Template ?? message), out var patternId), patternId);
            writer.SetDynamic(PropsColumn, e.Props);
            writer.EndRow();
            return writer.IsFull;
        }

        while (reader.ReadLine() is { } raw)
        {
            lineNumber++;
            bytes += reader.CurrentEncoding.GetByteCount(raw) + 1;
            if (bytes > maxBytes)
            {
                fileStats.TruncatedReason ??= $"byte limit {maxBytes:N0} reached in {fileName}";
                break;
            }
            if ((lineNumber & 1023) == 0) ct.ThrowIfCancellationRequested();

            var line = raw.Contains('\x1B') ? Ansi.Replace(raw, "") : raw;
            if (string.IsNullOrWhiteSpace(line)) continue;

            Entry? next = null;
            if (line[0] == '{')
            {
                next = ParseJson(fileName, lineNumber, line);
                if (next == null) counters.BadJson++;
            }
            if (next == null)
            {
                var m = LeadingTimestamp.Match(line);
                DateTime? ts = m.Success ? ParseTimestamp(m) : null;
                if (ts != null) fileHasTimestamps = true;
                var starts = ts != null || pending == null || (!fileHasTimestamps && !LooksLikeContinuation(line));
                if (!starts)
                {
                    pending!.Append(line, newLine: true);
                    continue;
                }
                next = new Entry(fileName, lineNumber) { Timestamp = ts };
                var rest = ts != null ? line[m.Length..] : line;
                var (level, message) = SplitLevel(rest);
                next.Level = level;
                next.Append(message, newLine: false);
            }
            if (pending != null && Write()) yield return Emit();
            pending = next;
        }
        if (pending != null) Write();
        if (writer.Count > 0) yield return Emit();
        counters.Save(fileStats);
        entry?.Complete(fileStats, [.. pools.Select(p => (IReadOnlyList<string>?)p?.Values)]);
    }

    private static bool LooksBinary(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 1);
        var buffer = ArrayPool<byte>.Shared.Rent(4096);
        try
        {
            var read = stream.ReadAtLeast(buffer.AsSpan(0, 4096), 4096, throwOnEndOfStream: false);
            if (read >= 2 && ((buffer[0] == 0xFF && buffer[1] == 0xFE) || (buffer[0] == 0xFE && buffer[1] == 0xFF))) return false;
            return buffer.AsSpan(0, read).Contains((byte)0);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static bool LooksLikeContinuation(string line) =>
        char.IsWhiteSpace(line[0]) || line[0] is ')' or '}' or ']' ||
        line.StartsWith("at ", StringComparison.Ordinal) || line.StartsWith("---", StringComparison.Ordinal) ||
        line.StartsWith("...", StringComparison.Ordinal) || line.StartsWith("Caused by", StringComparison.Ordinal);

    private static DateTime? ParseTimestamp(Match m)
    {
        var date = m.Groups["date"].ValueSpan;
        var time = m.Groups["time"].ValueSpan;
        if (!TryInt(date[..4], out var year) || !TryInt(date.Slice(5, 2), out var month) || !TryInt(date.Slice(8, 2), out var day) ||
            !TryInt(time[..2], out var hour) || !TryInt(time.Slice(3, 2), out var minute))
            return null;
        var second = 0;
        if (time.Length == 8 && !TryInt(time.Slice(6, 2), out second)) return null;
        if (year < 1 || month is < 1 or > 12 || day < 1 || day > DateTime.DaysInMonth(year, month) || hour > 23 || minute > 59 || second > 59)
            return null;

        long fraction = 0;
        var frac = m.Groups["frac"].ValueSpan;
        if (frac.Length > 7) frac = frac[..7];
        foreach (var c in frac) fraction = fraction * 10 + (c - '0');
        for (var i = frac.Length; i < 7; i++) fraction *= 10;

        var offset = TimeSpan.Zero;
        var off = m.Groups["off"].ValueSpan;
        if (off.Length > 1)
        {
            if (!TryInt(off.Slice(1, 2), out var offHours)) return null;
            var offMinutes = 0;
            var minutes = off.Length switch { 5 => off.Slice(3, 2), 6 => off.Slice(4, 2), _ => default };
            if (off.Length is 5 or 6 && !TryInt(minutes, out offMinutes)) return null;
            if (offHours * 60 + offMinutes > 14 * 60 || offMinutes > 59) return null;
            offset = new TimeSpan(offHours, offMinutes, 0);
            if (off[0] == '-') offset = -offset;
        }

        var ticks = new DateTime(year, month, day, hour, minute, second).Ticks + fraction - offset.Ticks;
        return ticks is >= 0 and <= 3155378975999999999 ? new DateTime(ticks, DateTimeKind.Utc) : null;
    }

    private static bool TryInt(ReadOnlySpan<char> digits, out int value) =>
        int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out value);

    /// <summary>Parses a timestamp string from a JSON field (ISO 8601 or anything DateTimeOffset accepts).</summary>
    private static DateTime? ParseTimestamp(string text)
    {
        var m = LeadingTimestamp.Match(text.Trim());
        if (m.Success && m.Length == text.Trim().Length) return ParseTimestamp(m);
        return DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dto) ? dto.UtcDateTime : null;
    }

    public static string NormalizeLevel(string token) => Levels.TryGetValue(token, out var level) ? level : "";

    /// <summary>Finds a level token among the first few tokens; returns the level and the text after it.</summary>
    private static (string Level, string Message) SplitLevel(string rest)
    {
        var i = 0;
        for (var t = 0; t < 3; t++)
        {
            while (i < rest.Length && (char.IsWhiteSpace(rest[i]) || rest[i] is '|' or '-' or ':')) i++;
            if (i >= rest.Length) break;
            var start = i;
            while (i < rest.Length && !char.IsWhiteSpace(rest[i]) && rest[i] != '|') i++;
            var token = rest[start..i];
            var bracketed = token.Length > 1 && token[0] is '[' or '<' or '(';
            var core = token.Trim('[', ']', '<', '>', '(', ')', '"', '\'', ':', ',', ';');
            var eq = core.IndexOf('=');
            var keyed = false;
            if (eq > 0)
            {
                var key = core[..eq];
                if (!(key.Equals("level", StringComparison.OrdinalIgnoreCase) || key.Equals("lvl", StringComparison.OrdinalIgnoreCase) ||
                      key.Equals("severity", StringComparison.OrdinalIgnoreCase) || key.Equals("loglevel", StringComparison.OrdinalIgnoreCase)))
                    continue;
                core = core[(eq + 1)..].Trim('"', '\'');
                keyed = true;
            }
            var level = NormalizeLevel(core);
            // Past the first token, only accept unambiguous forms so words like "error" mid-sentence don't count.
            if (level.Length == 0 || (t > 0 && !keyed && !bracketed && core != core.ToUpperInvariant())) continue;
            var after = i;
            while (after < rest.Length && (char.IsWhiteSpace(rest[after]) || rest[after] is ']' or '>' or ':' or '|' or '-')) after++;
            return (level, rest[after..]);
        }
        return ("", rest.TrimStart());
    }

    private static Entry? ParseJson(string file, long line, string text)
    {
        JsonObject obj;
        try
        {
            if (JsonNode.Parse(text, documentOptions: new JsonDocumentOptions { MaxDepth = 64 }) is not JsonObject o) return null;
            obj = o;
        }
        catch (JsonException) { return null; }

        var entry = new Entry(file, line) { Props = obj };
        var ts = Field(obj, TimestampKeys);
        entry.Timestamp = ts switch
        {
            JsonValue v when v.TryGetValue<string>(out var s) => ParseTimestamp(s),
            JsonValue v when v.TryGetValue<double>(out var d) => FromEpoch(d),
            _ => null
        };

        var level = Field(obj, LevelKeys);
        if (level is JsonValue lv)
        {
            if (lv.TryGetValue<string>(out var s)) entry.Level = NormalizeLevel(s.Trim());
            else if (lv.TryGetValue<double>(out var n)) entry.Level = n switch // pino/bunyan numeric levels
            {
                <= 10 => "trace", <= 20 => "debug", <= 30 => "info", <= 40 => "warning", <= 50 => "error", _ => "critical"
            };
        }
        else if (obj.ContainsKey("@t") || obj.ContainsKey("@mt")) entry.Level = "info"; // CLEF: absent @l means Information

        var template = obj.TryGetPropertyValue("@mt", out var mt) && mt is JsonValue mv && mv.TryGetValue<string>(out var mts) ? mts : null;
        var message = Field(obj, MessageKeys) is { } msg ? AsText(msg) : template != null ? Render(template, obj) : "";
        entry.Template = template;
        entry.Append(message, newLine: false);
        if (Field(obj, ExceptionKeys) is { } ex && AsText(ex) is { Length: > 0 } exText) entry.Append(exText, newLine: true);
        return entry;
    }

    private static JsonNode? Field(JsonObject obj, string[] keys)
    {
        foreach (var key in keys)
            if (obj.TryGetPropertyValue(key, out var value) && value != null) return value;
        return null;
    }

    private static string AsText(JsonNode node) =>
        node is JsonValue v && v.TryGetValue<string>(out var s) ? s : node.ToJsonString();

    private static DateTime? FromEpoch(double value)
    {
        try
        {
            return value > 1e11
                ? DateTime.UnixEpoch.AddMilliseconds(value)
                : DateTime.UnixEpoch.AddSeconds(value);
        }
        catch (ArgumentOutOfRangeException) { return null; }
    }

    private static string Render(string template, JsonObject props) =>
        TemplateHole.Replace(template, m => props.TryGetPropertyValue(m.Groups["name"].Value, out var v) && v != null ? AsText(v) : m.Value);

    /// <summary>
    /// The message's first line with timestamps, GUIDs, quoted strings, hex ids and numbers replaced by
    /// placeholders, so entries that differ only in values group together.
    /// </summary>
    public static string Pattern(string message)
    {
        var newline = message.IndexOf('\n');
        var first = (newline < 0 ? message : message[..newline]).Trim();
        if (first.Length > 4 * MaxPatternChars) first = first[..(4 * MaxPatternChars)];
        var pattern = PatternTokens.Replace(first, m =>
            m.Groups["ts"].Success ? "<ts>" :
            m.Groups["guid"].Success ? "<guid>" :
            m.Groups["str"].Success ? "<str>" :
            m.Groups["hex"].Success ? "<hex>" : "<n>");
        return pattern.Length > MaxPatternChars ? pattern[..MaxPatternChars] : pattern;
    }
}
