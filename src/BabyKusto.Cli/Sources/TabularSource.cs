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
/// Streams CSV, TSV, JSON Lines and JSON array files. Column types are inferred from the first
/// <see cref="SampleSize"/> records; nested JSON becomes <c>dynamic</c>. Later values that don't fit
/// the inferred type become null and are counted, never silently dropped. Values are parsed straight
/// into typed column chunks.
/// </summary>
internal static partial class TabularSource
{
    public const int SampleSize = 1000;
    private const int ByteCheckInterval = 256;

    [GeneratedRegex(@"\A\d{4}-\d{2}-\d{2}(?:[Tt ]\d{2}:\d{2}(?::\d{2}(?:\.\d{1,7})?)?(?:[Zz]|[+-]\d{2}:?\d{2})?)?\z", RegexOptions.CultureInvariant)]
    public static partial Regex IsoDateTime { get; }

    [GeneratedRegex("[^A-Za-z0-9_]+")]
    private static partial Regex NonIdentifierChars { get; }

    private static readonly JsonDocumentOptions DocumentOptions = new() { MaxDepth = 64 };

    public static SourceTable Open(SourceSpec spec, string name, long maxRows, long maxBytes, SchemaPreview? preview = null)
    {
        spec.RejectUnknownOptions();
        var path = Path.GetFullPath(spec.Path);
        if (!File.Exists(path)) throw new ArgumentException($"File not found: {spec.Path}");
        var format = spec.Kind;

        var fields = new List<string>();
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int sampled;
        ColumnDef[] columns;
        if (format is "csv" or "tsv")
        {
            using var stream = OpenRead(path);
            using var text = new StreamReader(stream);
            using var csv = new CsvReader(text, format == "csv" ? ',' : '\t');
            if (csv.Read(out _)) fields.AddRange(csv.GetFields());
            if (fields.Distinct(StringComparer.Ordinal).Count() != fields.Count) throw new ArgumentException("Header fields must be unique.");
            if (fields.Count > 64) throw new ArgumentException("Input has more than 64 columns; export fewer fields.");
            var candidates = new CsvType[fields.Count];
            sampled = 0;
            while (sampled < SampleSize && csv.Read(out var malformed))
            {
                if (malformed || csv.FieldCount != fields.Count) continue;
                if (preview is { HasRoom: true }) preview.AddCsv(csv);
                for (int i = 0; i < candidates.Length; i++) candidates[i].Observe(csv[i]);
                sampled++;
            }
            columns = fields.Select((f, i) => new ColumnDef(UniqueIdentifier(f, used), candidates[i].Type)).ToArray();
        }
        else
        {
            using var stream = OpenRead(path);
            var types = new Dictionary<string, string?>(StringComparer.Ordinal);
            var record = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            sampled = 0;
            var records = format switch
            {
                "jsonl" => ReadLines(stream, keepValues: false),
                "json" => ReadArray(stream),
                _ => throw new ArgumentException($"Unsupported tabular format {format}."),
            };
            foreach (var element in records)
            {
                if (element.ValueKind != JsonValueKind.Object) continue;
                // A repeated property contributes only its last value to schema inference.
                record.Clear();
                foreach (var property in element.EnumerateObject()) record[property.Name] = property.Value;
                foreach (var (key, value) in record)
                {
                    if (!types.TryGetValue(key, out var previous))
                    {
                        if (fields.Count == 64) continue;
                        fields.Add(key);
                    }
                    types[key] = InferJsonType(previous, value);
                }
                if (preview is { HasRoom: true }) preview.AddJson(record, fields);
                if (++sampled == SampleSize) break;
            }
            columns = fields.Select(f => new ColumnDef(UniqueIdentifier(f, used), types[f] ?? "string")).ToArray();
        }
        if (sampled == 0 || fields.Count == 0) throw new ArgumentException($"No records or fields found in {spec.Path}.");

        var renamed = fields.Select((f, i) => (f, columns[i].name)).Where(x => x.f != x.name).ToDictionary(x => x.name, x => x.f);

        var cache = FileCache.For(path, format, maxBytes);
        return SourceTable.FromChunks(name, spec.Text, columns, stats =>
        {
            if (cache?.TryRead(columns, stats) is { } cached) return cached;
            stats.Metadata["format"] = format;
            stats.Metadata["inferredFromRecords"] = (long)sampled;
            if (renamed.Count > 0) stats.Metadata["renamedColumns"] = renamed;
            var reader = new ChunkReader(fields, columns, stats, cache);
            return format is "csv" or "tsv"
                ? reader.ReadCsv(path, format == "csv" ? ',' : '\t', maxBytes)
                : reader.ReadJson(path, format, maxBytes);
        }, maxRows);
    }

    /// <summary>
    /// Converts records into typed chunks, tracking conversion failures and unknown fields, and streams
    /// them into the file cache when one applies.
    /// </summary>
    private sealed class ChunkReader(List<string> fields, ColumnDef[] columns, SourceStats stats, FileCache? cache)
    {
        private readonly ChunkWriter _writer = new(columns, trackStringIds: true);
        private readonly StringPool[] _pools = [.. columns.Select(_ => new StringPool())];
        private readonly bool[] _failedColumns = new bool[columns.Length];
        private long _failures, _unknown;

        public IEnumerable<Column[]> ReadCsv(string path, char delimiter, long maxBytes)
        {
            using var stream = OpenRead(path);
            using var text = new StreamReader(stream);
            using var csv = new CsvReader(text, delimiter);
            using var entry = cache?.BeginWrite(columns);
            if (!csv.Read(out _)) yield break;
            var headers = csv.GetFields();
            if (headers.Distinct(StringComparer.Ordinal).Count() != headers.Length) throw new ArgumentException("Header fields must be unique.");
            var positions = new Dictionary<string, int>(fields.Count, StringComparer.Ordinal);
            for (int i = 0; i < fields.Count; i++) positions.Add(fields[i], i);
            var target = Array.ConvertAll(headers, h => positions.GetValueOrDefault(h, -1));

            long records = 0, bad = 0;
            var kinds = _writer.Kinds;
            while (csv.Read(out var malformed))
            {
                if (++records % ByteCheckInterval == 0 && stream.Position > maxBytes)
                {
                    stats.TruncatedReason ??= $"byte limit {maxBytes:N0} reached";
                    break;
                }
                if (malformed || csv.FieldCount != headers.Length) { bad++; continue; }
                for (var i = 0; i < target.Length; i++)
                {
                    var c = target[i];
                    if (c < 0) continue;
                    if (!TryWriteText(c, kinds[c], csv[i])) Fail(c);
                }
                if (EndRow()) yield return Emit(entry);
            }
            if (_writer.Count > 0) yield return Emit(entry);
            if (bad > 0)
            {
                stats.Metadata["malformedRecords"] = bad;
                stats.Warnings.Add($"{bad} malformed records (wrong field count or bad quoting) were skipped.");
            }
            Report();
            entry?.Complete(stats, Tables());
        }

        public IEnumerable<Column[]> ReadJson(string path, string format, long maxBytes)
        {
            var index = new Dictionary<string, int>(StringComparer.Ordinal);
            for (var i = 0; i < fields.Count; i++) index[fields[i]] = i;
            // Dynamic values wrap the parsed element, so its document must outlive the row.
            var keepDocuments = _writer.Kinds.Contains(ColumnKind.Dynamic);

            using var stream = OpenRead(path);
            using var entry = cache?.BeginWrite(columns);
            long records = 0, bad = 0;
            bool OverLimit()
            {
                if (++records % ByteCheckInterval != 0 || stream.Position <= maxBytes) return false;
                stats.TruncatedReason ??= $"byte limit {maxBytes:N0} reached";
                return true;
            }

            if (format == "jsonl")
            {
                foreach (var element in ReadLines(stream, keepDocuments))
                {
                    if (OverLimit()) break;
                    if (element.ValueKind == JsonValueKind.Undefined) continue;
                    if (element.ValueKind != JsonValueKind.Object) { bad++; continue; }
                    WriteObject(element, index);
                    if (EndRow()) yield return Emit(entry);
                }
                if (bad > 0)
                {
                    stats.Metadata["malformedRecords"] = bad;
                    stats.Warnings.Add($"{bad} lines were not JSON objects and were skipped.");
                }
            }
            else
            {
                foreach (var element in ReadArray(stream))
                {
                    if (OverLimit()) break;
                    WriteObject(element, index);
                    if (EndRow()) yield return Emit(entry);
                }
            }
            if (_writer.Count > 0) yield return Emit(entry);
            Report();
            entry?.Complete(stats, Tables());
        }

        private void WriteObject(JsonElement element, Dictionary<string, int> index)
        {
            var unknown = false;
            foreach (var property in element.EnumerateObject())
            {
                if (!index.TryGetValue(property.Name, out var c)) { unknown = true; continue; }
                if (!TryWriteElement(c, _writer.Kinds[c], property.Value)) Fail(c);
            }
            if (unknown) _unknown++;
        }

        private Column[] Emit(FileCache.EntryWriter? entry)
        {
            var chunk = _writer.Flush();
            entry?.Append(chunk, _writer);
            _writer.ClearStringIds();
            return chunk;
        }

        private IReadOnlyList<string>?[] Tables() => [.. _pools.Select(p => (IReadOnlyList<string>)p.Values)];

        private bool EndRow()
        {
            _writer.EndRow();
            return _writer.IsFull;
        }

        private void Fail(int column)
        {
            _failures++;
            _failedColumns[column] = true;
        }

        private bool TryWriteText(int c, ColumnKind kind, ReadOnlySpan<char> text)
        {
            if (kind == ColumnKind.String) { _writer.SetString(c, _pools[c].Get(text, out var id), id); return true; }
            if (text.IsEmpty) return true;
            switch (kind)
            {
                case ColumnKind.Long:
                    if (!long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l)) return false;
                    _writer.SetLong(c, l);
                    return true;
                case ColumnKind.Real:
                    if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) return false;
                    _writer.SetReal(c, d);
                    return true;
                case ColumnKind.Bool:
                    if (!bool.TryParse(text, out var b)) return false;
                    _writer.SetBool(c, b);
                    return true;
                case ColumnKind.DateTime:
                    if (!TryParseDateTime(text, out var dt)) return false;
                    _writer.SetDateTime(c, dt);
                    return true;
                default:
                    _writer.SetDynamic(c, JsonValue.Create(text.ToString()));
                    return true;
            }
        }

        private bool TryWriteElement(int c, ColumnKind kind, JsonElement e)
        {
            var valueKind = e.ValueKind;
            if (valueKind == JsonValueKind.Null) return true;
            switch (kind)
            {
                case ColumnKind.String:
                    if (valueKind == JsonValueKind.String) _writer.SetString(c, _pools[c].Get(e.GetString()!, out var id), id);
                    else _writer.SetString(c, e.GetRawText(), -1);
                    return true;
                case ColumnKind.Long:
                    if (valueKind != JsonValueKind.Number || !e.TryGetInt64(out var l)) return false;
                    _writer.SetLong(c, l);
                    return true;
                case ColumnKind.Real:
                    if (valueKind != JsonValueKind.Number || !e.TryGetDouble(out var d)) return false;
                    _writer.SetReal(c, d);
                    return true;
                case ColumnKind.Bool:
                    if (valueKind is not (JsonValueKind.True or JsonValueKind.False)) return false;
                    _writer.SetBool(c, valueKind == JsonValueKind.True);
                    return true;
                case ColumnKind.DateTime:
                    if (valueKind != JsonValueKind.String || !TryParseDateTime(e.GetString(), out var dt)) return false;
                    _writer.SetDateTime(c, dt);
                    return true;
                default:
                    _writer.SetDynamic(c, valueKind switch
                    {
                        JsonValueKind.Object => JsonObject.Create(e),
                        JsonValueKind.Array => JsonArray.Create(e),
                        _ => JsonValue.Create(e),
                    });
                    return true;
            }
        }

        private void Report()
        {
            if (_failures > 0)
            {
                var names = columns.Where((_, i) => _failedColumns[i]).Select(c => c.name);
                stats.Metadata["conversionFailures"] = _failures;
                stats.Warnings.Add($"{_failures} values didn't match the type inferred from the first {SampleSize} records and became null (columns: {string.Join(", ", names)}).");
            }
            if (_unknown > 0) stats.Warnings.Add($"{_unknown} records had fields not seen in the first {SampleSize} records; those fields were ignored.");
        }
    }

    private static FileStream OpenRead(string path) =>
        new(path, new FileStreamOptions { Mode = FileMode.Open, Access = FileAccess.Read, Share = FileShare.ReadWrite, BufferSize = 1 << 16, Options = FileOptions.SequentialScan });

    private struct CsvType
    {
        private string? _type;
        public readonly string Type => _type ?? "string";

        public void Observe(ReadOnlySpan<char> value)
        {
            if (value.IsEmpty || _type == "string") return;
            if (_type is null or "long" && long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
                _type = "long";
            else if (_type is null or "long" or "real" && double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && double.IsFinite(d))
                _type = "real";
            else if (_type is null or "bool" && bool.TryParse(value, out _))
                _type = "bool";
            else if (_type is null or "datetime" && IsoDateTime.IsMatch(value))
                _type = "datetime";
            else
                _type = "string";
        }
    }

    private static readonly JsonElement InvalidLine = JsonElement.Parse("null"u8);

    private static IEnumerable<JsonElement> ReadLines(Stream stream, bool keepValues)
    {
        using var reader = new StreamReader(stream);
        while (reader.ReadLine() is { } line)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                yield return default;
                continue;
            }
            JsonDocument? document = null;
            JsonElement element;
            try
            {
                element = keepValues ? JsonElement.Parse(line, DocumentOptions)
                    : (document = JsonDocument.Parse(line, DocumentOptions)).RootElement;
            }
            catch (JsonException) { element = InvalidLine; }
            using (document) yield return element;
        }
    }

    private static IEnumerable<JsonElement> ReadArray(Stream stream)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(65536);
        try
        {
            int end = stream.ReadAtLeast(buffer, 3, throwOnEndOfStream: false);
            int start = buffer.AsSpan(0, end).StartsWith(Encoding.UTF8.Preamble) ? 3 : 0;
            var state = new JsonReaderState(new JsonReaderOptions { MaxDepth = DocumentOptions.MaxDepth });
            bool final = false, opened = false, closed = false;
            while (true)
            {
                var reader = new Utf8JsonReader(buffer.AsSpan(start, end - start), final, state);
                JsonElement? item = null;
                if (reader.Read())
                {
                    if (!opened && reader.TokenType == JsonTokenType.StartArray) opened = true;
                    else if (opened && reader.TokenType == JsonTokenType.EndArray) closed = true;
                    else if (opened && reader.TokenType == JsonTokenType.StartObject)
                    {
                        // Retry from before the separator if the object straddles two reads.
                        if (!JsonElement.TryParseValue(ref reader, out item)) goto Refill;
                    }
                    else throw new ArgumentException("JSON input must be an array of objects.");
                    start += (int)reader.BytesConsumed;
                    state = reader.CurrentState;
                    if (item.HasValue) yield return item.Value;
                    continue;
                }
                if (final)
                {
                    if (!closed) throw new JsonException("Incomplete JSON array.");
                    yield break;
                }
                start += (int)reader.BytesConsumed;
                state = reader.CurrentState;

            Refill:
                if (final) throw new JsonException("Incomplete JSON object.");
                if (end - start == buffer.Length)
                {
                    var larger = ArrayPool<byte>.Shared.Rent(checked(buffer.Length * 2));
                    buffer.CopyTo(larger, 0);
                    ArrayPool<byte>.Shared.Return(buffer);
                    buffer = larger;
                }
                else if (start > 0) buffer.AsSpan(start, end - start).CopyTo(buffer);
                end -= start;
                start = 0;
                var read = stream.Read(buffer.AsSpan(end));
                final = read == 0;
                end += read;
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    public static string UniqueIdentifier(string field, HashSet<string> used)
    {
        var name = NonIdentifierChars.Replace(field.Trim(), "_").Trim('_');
        if (name.Length == 0 || char.IsDigit(name[0])) name = "_" + name;
        if (name.Length > 60) name = name[..60];
        var candidate = name;
        for (var n = 2; !used.Add(candidate); n++) candidate = $"{name}_{n}";
        return candidate;
    }

    private static string? InferJsonType(string? previous, JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Null || previous == "dynamic") return previous;
        var current = value.ValueKind switch
        {
            JsonValueKind.Object or JsonValueKind.Array => "dynamic",
            JsonValueKind.Number => value.TryGetInt64(out _) ? "long" : "real",
            JsonValueKind.True or JsonValueKind.False => "bool",
            JsonValueKind.String when previous is null or "datetime" && IsoDateTime.IsMatch(value.GetString()!) => "datetime",
            _ => "string",
        };
        if (previous == null || previous == current || current == "dynamic") return current;
        return previous is "long" or "real" && current is "long" or "real" ? "real" : "string";
    }

    /// <summary>
    /// Parses the ISO 8601 subset matched by <see cref="IsoDateTime"/> without allocating: a date,
    /// optionally a time with seconds and up to 7 fractional digits, and a Z or ±hh[:]mm offset.
    /// Values without an offset are UTC; the result is a UTC DateTime.
    /// </summary>
    public static bool TryParseDateTime(ReadOnlySpan<char> s, out DateTime value)
    {
        value = default;
        if (s.Length < 10 || s[4] != '-' || s[7] != '-'
            || !TryDigits(s, 0, 4, out var year) || !TryDigits(s, 5, 2, out var month) || !TryDigits(s, 8, 2, out var day))
            return false;

        int hour = 0, minute = 0, second = 0;
        long fraction = 0, offset = 0;
        if (s.Length > 10)
        {
            if (s[10] is not ('T' or 't' or ' ') || s.Length < 16 || s[13] != ':' || !TryDigits(s, 11, 2, out hour) || !TryDigits(s, 14, 2, out minute))
                return false;
            var i = 16;
            if (i < s.Length && s[i] == ':')
            {
                if (!TryDigits(s, i + 1, 2, out second)) return false;
                i += 3;
                if (i < s.Length && s[i] == '.')
                {
                    var start = ++i;
                    while (i < s.Length && i - start < 7 && char.IsAsciiDigit(s[i])) fraction = fraction * 10 + (s[i++] - '0');
                    var digits = i - start;
                    if (digits == 0) return false;
                    for (; digits < 7; digits++) fraction *= 10;
                }
            }
            if (i < s.Length)
            {
                var sign = s[i];
                if (sign is 'Z' or 'z') i++;
                else if (sign is '+' or '-')
                {
                    if (!TryDigits(s, i + 1, 2, out var offsetHours)) return false;
                    i += 3;
                    if (i < s.Length && s[i] == ':') i++;
                    if (!TryDigits(s, i, 2, out var offsetMinutes) || offsetMinutes > 59) return false;
                    i += 2;
                    offset = (offsetHours * 60L + offsetMinutes) * TimeSpan.TicksPerMinute;
                    if (offset > 14 * TimeSpan.TicksPerHour) return false;
                    if (sign == '-') offset = -offset;
                }
                else return false;
            }
            if (i != s.Length) return false;
        }

        if (year < 1 || month is < 1 or > 12 || day < 1 || day > DateTime.DaysInMonth(year, month) || hour > 23 || minute > 59 || second > 59)
            return false;
        var ticks = new DateTime(year, month, day, hour, minute, second).Ticks + fraction - offset;
        if (ticks < DateTime.MinValue.Ticks || ticks > DateTime.MaxValue.Ticks) return false;
        value = new DateTime(ticks, DateTimeKind.Utc);
        return true;
    }

    public static bool TryParseDateTime(string? text, out DateTime value)
    {
        if (text != null) return TryParseDateTime(text.AsSpan(), out value);
        value = default;
        return false;
    }

    public static DateTime ParseDateTime(string text) =>
        TryParseDateTime(text.AsSpan(), out var value) ? value : throw new FormatException($"Not an ISO 8601 datetime: {text}");

    private static bool TryDigits(ReadOnlySpan<char> s, int start, int count, out int value)
    {
        value = 0;
        if (start + count > s.Length) return false;
        foreach (var c in s.Slice(start, count))
        {
            if (!char.IsAsciiDigit(c)) return false;
            value = value * 10 + (c - '0');
        }
        return true;
    }
}
