// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Globalization;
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
    private static readonly JsonSerializerOptions SerializerOptions = new() { MaxDepth = 64 };

    public static SourceTable Open(SourceSpec spec, string name, long maxRows, long maxBytes)
    {
        spec.RejectUnknownOptions();
        var path = Path.GetFullPath(spec.Path);
        if (!File.Exists(path)) throw new ArgumentException($"File not found: {spec.Path}");
        var format = spec.Kind;

        var fields = new List<string>();
        var sample = new List<IReadOnlyDictionary<string, object?>>();
        foreach (var record in Records(format, path))
        {
            foreach (var key in record.Keys)
                if (!fields.Contains(key) && (format is "csv" or "tsv" || fields.Count < 64)) fields.Add(key);
            sample.Add(record);
            if (sample.Count == SampleSize) break;
        }
        if (fields.Count == 0) throw new ArgumentException($"No records or fields found in {spec.Path}.");
        if (fields.Count > 64) throw new ArgumentException("Input has more than 64 columns; export fewer fields.");

        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var columns = fields.Select(f => new ColumnDef(UniqueIdentifier(f, used), InferType(sample.Select(r => r.GetValueOrDefault(f))))).ToArray();
        var renamed = fields.Select((f, i) => (f, columns[i].name)).Where(x => x.f != x.name).ToDictionary(x => x.name, x => x.f);

        var cache = FileCache.For(path, format, maxBytes);
        return SourceTable.FromChunks(name, spec.Text, columns, stats =>
        {
            if (cache?.TryRead(columns, stats) is { } cached) return cached;
            stats.Metadata["format"] = format;
            stats.Metadata["inferredFromRecords"] = (long)sample.Count;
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
            var target = headers.Select(h => fields.IndexOf(h)).ToArray();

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
                using var reader = new StreamReader(stream);
                while (reader.ReadLine() is { } line)
                {
                    if (OverLimit()) break;
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    JsonDocument doc;
                    try { doc = JsonDocument.Parse(line, DocumentOptions); }
                    catch (JsonException) { bad++; continue; }
                    try
                    {
                        if (doc.RootElement.ValueKind != JsonValueKind.Object) { bad++; continue; }
                        WriteObject(doc.RootElement, index);
                    }
                    finally
                    {
                        if (!keepDocuments) doc.Dispose();
                    }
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
                foreach (var element in JsonSerializer.DeserializeAsyncEnumerable<JsonElement>(stream, SerializerOptions).ToBlockingEnumerable())
                {
                    if (OverLimit()) break;
                    if (element.ValueKind != JsonValueKind.Object) throw new ArgumentException("JSON input must be an array of objects.");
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

    /// <summary>
    /// Deduplicates a column's repeated short strings, so low-cardinality text is allocated once. Pooled
    /// strings get a stable id (an index into <see cref="Values"/>, with 0 for empty); others get -1.
    /// </summary>
    private sealed class StringPool
    {
        private const int MaxEntries = 50_000, MaxLength = 128;
        private readonly Dictionary<string, int> _ids = new(StringComparer.Ordinal) { [""] = 0 };
        private readonly Dictionary<string, int>.AlternateLookup<ReadOnlySpan<char>> _lookup;

        public StringPool() => _lookup = _ids.GetAlternateLookup<ReadOnlySpan<char>>();

        public List<string> Values { get; } = [""];

        public string Get(ReadOnlySpan<char> text, out int id)
        {
            if (text.Length > MaxLength) { id = -1; return new string(text); }
            if (_lookup.TryGetValue(text, out id)) return Values[id];
            var value = new string(text);
            id = Add(value);
            return value;
        }

        public string Get(string text, out int id)
        {
            if (text.Length > MaxLength) { id = -1; return text; }
            if (_ids.TryGetValue(text, out id)) return Values[id];
            id = Add(text);
            return text;
        }

        private int Add(string value)
        {
            if (value.Length > MaxLength || Values.Count >= MaxEntries) return -1;
            _ids.Add(value, Values.Count);
            Values.Add(value);
            return Values.Count - 1;
        }
    }
    private static FileStream OpenRead(string path) =>
        new(path, new FileStreamOptions { Mode = FileMode.Open, Access = FileAccess.Read, Share = FileShare.ReadWrite, BufferSize = 1 << 16, Options = FileOptions.SequentialScan });

    /// <summary>Yields the first records as field→value maps for type inference. CSV values are strings; JSON values are JsonElements.</summary>
    private static IEnumerable<IReadOnlyDictionary<string, object?>> Records(string format, string path)
    {
        using var stream = OpenRead(path);
        switch (format)
        {
            case "csv" or "tsv":
            {
                using var text = new StreamReader(stream);
                using var csv = new CsvReader(text, format == "csv" ? ',' : '\t');
                if (!csv.Read(out _)) yield break;
                var headers = csv.GetFields();
                if (headers.Distinct(StringComparer.Ordinal).Count() != headers.Length) throw new ArgumentException("Header fields must be unique.");
                while (csv.Read(out var malformed))
                {
                    if (malformed || csv.FieldCount != headers.Length) continue;
                    var record = new Dictionary<string, object?>(headers.Length, StringComparer.Ordinal);
                    for (var i = 0; i < headers.Length; i++) record[headers[i]] = csv.GetString(i);
                    yield return record;
                }
                break;
            }
            case "jsonl":
            {
                using var reader = new StreamReader(stream);
                while (reader.ReadLine() is { } line)
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    JsonElement element;
                    try
                    {
                        using var doc = JsonDocument.Parse(line, DocumentOptions);
                        element = doc.RootElement.Clone();
                    }
                    catch (JsonException) { continue; }
                    if (element.ValueKind == JsonValueKind.Object) yield return ToRecord(element);
                }
                break;
            }
            case "json":
            {
                foreach (var element in JsonSerializer.DeserializeAsyncEnumerable<JsonElement>(stream, SerializerOptions).ToBlockingEnumerable())
                {
                    if (element.ValueKind != JsonValueKind.Object) throw new ArgumentException("JSON input must be an array of objects.");
                    yield return ToRecord(element);
                }
                break;
            }
            default:
                throw new ArgumentException($"Unsupported tabular format {format}.");
        }
    }

    private static Dictionary<string, object?> ToRecord(JsonElement element)
    {
        var record = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var p in element.EnumerateObject()) record[p.Name] = p.Value;
        return record;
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

    public static string InferType(IEnumerable<object?> values)
    {
        var present = values.Where(v => v is string { Length: > 0 } || v is JsonElement { ValueKind: not JsonValueKind.Null }).ToArray();
        if (present.Length == 0) return "string";
        if (present.All(v => v is string))
        {
            var texts = present.Cast<string>().ToArray();
            if (texts.All(t => long.TryParse(t, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))) return "long";
            if (texts.All(t => double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && double.IsFinite(d))) return "real";
            if (texts.All(t => bool.TryParse(t, out _))) return "bool";
            if (texts.All(t => IsoDateTime.IsMatch(t))) return "datetime";
            return "string";
        }
        var elements = present.OfType<JsonElement>().ToArray();
        if (elements.Any(e => e.ValueKind is JsonValueKind.Object or JsonValueKind.Array)) return "dynamic";
        if (elements.All(e => e.ValueKind == JsonValueKind.Number))
            return elements.All(e => e.TryGetInt64(out _)) ? "long" : "real";
        if (elements.All(e => e.ValueKind is JsonValueKind.True or JsonValueKind.False)) return "bool";
        if (elements.All(e => e.ValueKind == JsonValueKind.String && IsoDateTime.IsMatch(e.GetString()!))) return "datetime";
        return "string";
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
