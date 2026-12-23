// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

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
        return new SourceTable(name, spec.Text, SourceCatalog.LogColumns, stats => Read(files, maxBytes, stats, ct), maxRows);
    }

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

        public object?[] ToRow()
        {
            var message = Message.ToString();
            return [File, Line, Timestamp, Level, message, Pattern(Template ?? message), Props];
        }
    }

    private static IEnumerable<object?[]> Read(string[] files, long maxBytes, SourceStats stats, CancellationToken ct)
    {
        stats.Metadata["files"] = (long)files.Length;
        long noTimestamp = 0, truncatedMessages = 0, badJson = 0, binary = 0;
        foreach (var path in files)
        {
            if (LooksBinary(path))
            {
                binary++;
                stats.Warnings.Add($"Skipped {Path.GetFileName(path)}: it looks binary, not a text log.");
                continue;
            }
            stats.Count("filesRead");
            var fileName = Path.GetFileName(path);
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, 1 << 16);
            Entry? pending = null;
            var fileHasTimestamps = false;
            long lineNumber = 0, bytes = 0;
            var stop = false;

            object?[] Flush()
            {
                if (pending!.Timestamp == null) noTimestamp++;
                if (pending.Truncated) truncatedMessages++;
                var row = pending.ToRow();
                pending = null;
                return row;
            }

            while (reader.ReadLine() is { } raw)
            {
                lineNumber++;
                bytes += reader.CurrentEncoding.GetByteCount(raw) + 1;
                if (bytes > maxBytes)
                {
                    stats.TruncatedReason ??= $"byte limit {maxBytes:N0} reached in {fileName}";
                    stop = true;
                    break;
                }
                if ((lineNumber & 1023) == 0) ct.ThrowIfCancellationRequested();

                var line = raw.Contains('\x1B') ? Ansi.Replace(raw, "") : raw;
                if (string.IsNullOrWhiteSpace(line)) continue;

                Entry? next = null;
                if (line[0] == '{')
                {
                    next = ParseJson(fileName, lineNumber, line);
                    if (next == null) badJson++;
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
                if (pending != null) yield return Flush();
                pending = next;
            }
            if (pending != null) yield return Flush();
            if (stop) break;
        }

        if (binary > 0) stats.Metadata["skippedBinaryFiles"] = binary;
        if (truncatedMessages > 0)
        {
            stats.Metadata["truncatedMessages"] = truncatedMessages;
            stats.Warnings.Add($"{truncatedMessages} entries had messages longer than {MaxMessageChars:N0} characters and were truncated.");
        }
        if (badJson > 0)
        {
            stats.Metadata["unparsedJsonLines"] = badJson;
            stats.Warnings.Add($"{badJson} lines started with '{{' but were not JSON objects; they were read as text.");
        }
        if (noTimestamp > 0)
        {
            stats.Metadata["entriesWithoutTimestamp"] = noTimestamp;
            stats.Warnings.Add($"{noTimestamp} entries have no recognized timestamp (timestamp is null); time filters and bins exclude them.");
        }
    }

    private static bool LooksBinary(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var buffer = new byte[4096];
        var read = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
        if (read >= 2 && ((buffer[0] == 0xFF && buffer[1] == 0xFE) || (buffer[0] == 0xFE && buffer[1] == 0xFF))) return false;
        return Array.IndexOf(buffer, (byte)0, 0, read) >= 0;
    }

    private static bool LooksLikeContinuation(string line) =>
        char.IsWhiteSpace(line[0]) || line[0] is ')' or '}' or ']' ||
        line.StartsWith("at ", StringComparison.Ordinal) || line.StartsWith("---", StringComparison.Ordinal) ||
        line.StartsWith("...", StringComparison.Ordinal) || line.StartsWith("Caused by", StringComparison.Ordinal);

    private static DateTime? ParseTimestamp(Match m)
    {
        var time = m.Groups["time"].Value;
        var text = new StringBuilder(m.Groups["date"].Value.Replace('/', '-')).Append('T').Append(time);
        if (time.Length == 5) text.Append(":00");
        var frac = m.Groups["frac"].Value;
        if (frac.Length > 0) text.Append('.').Append(frac.Length > 7 ? frac[..7] : frac);
        var off = m.Groups["off"].Value;
        if (off.Length == 0 || off is "Z" or "z") text.Append('Z');
        else if (off.Length == 3) text.Append(off).Append(":00");
        else if (off.Length == 5) text.Append(off, 0, 3).Append(':').Append(off, 3, 2);
        else text.Append(off);
        return DateTimeOffset.TryParse(text.ToString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dto) ? dto.UtcDateTime : null;
    }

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
