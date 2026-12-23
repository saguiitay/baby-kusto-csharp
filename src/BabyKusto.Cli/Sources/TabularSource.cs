// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.VisualBasic.FileIO;

namespace BabyKusto.Cli.Sources;

/// <summary>
/// Streams CSV, TSV, JSON Lines and JSON array files. Column types are inferred from the first
/// <see cref="SampleSize"/> records; nested JSON becomes <c>dynamic</c>. Later values that don't fit
/// the inferred type become null and are counted, never silently dropped.
/// </summary>
internal static class TabularSource
{
    public const int SampleSize = 1000;
    public static readonly Regex IsoDateTime = new(@"\A\d{4}-\d{2}-\d{2}(?:[Tt ]\d{2}:\d{2}(?::\d{2}(?:\.\d{1,7})?)?(?:[Zz]|[+-]\d{2}:?\d{2})?)?\z", RegexOptions.CultureInvariant);

    public static SourceTable Open(SourceSpec spec, string name, long maxRows, long maxBytes)
    {
        spec.RejectUnknownOptions();
        var path = Path.GetFullPath(spec.Path);
        if (!File.Exists(path)) throw new ArgumentException($"File not found: {spec.Path}");
        var format = spec.Kind;

        var fields = new List<string>();
        var sample = new List<IReadOnlyDictionary<string, object?>>();
        var extraFields = new HashSet<string>(StringComparer.Ordinal);
        foreach (var record in Records(format, path, long.MaxValue, null))
        {
            foreach (var key in record.Keys)
                if (!fields.Contains(key))
                {
                    if (format is "csv" or "tsv" || fields.Count < 64) fields.Add(key);
                    else extraFields.Add(key);
                }
            sample.Add(record);
            if (sample.Count == SampleSize) break;
        }
        if (fields.Count == 0) throw new ArgumentException($"No records or fields found in {spec.Path}.");
        if (fields.Count > 64) throw new ArgumentException("Input has more than 64 columns; export fewer fields.");

        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var columns = fields.Select(f => new ColumnDef(UniqueIdentifier(f, used), InferType(sample.Select(r => r.GetValueOrDefault(f))))).ToArray();
        var renamed = fields.Select((f, i) => (f, columns[i].name)).Where(x => x.f != x.name).ToDictionary(x => x.name, x => x.f);

        return new SourceTable(name, spec.Text, columns, stats =>
        {
            stats.Metadata["format"] = format;
            stats.Metadata["inferredFromRecords"] = (long)sample.Count;
            if (renamed.Count > 0) stats.Metadata["renamedColumns"] = renamed;
            return Convert(Records(format, path, maxBytes, stats), fields, columns, stats);
        }, maxRows);
    }

    private static IEnumerable<object?[]> Convert(IEnumerable<IReadOnlyDictionary<string, object?>> records, List<string> fields, ColumnDef[] columns, SourceStats stats)
    {
        var known = new HashSet<string>(fields, StringComparer.Ordinal);
        var failedColumns = new HashSet<string>();
        long failures = 0, unknown = 0;
        foreach (var record in records)
        {
            var row = new object?[columns.Length];
            for (var i = 0; i < columns.Length; i++)
            {
                try { row[i] = ConvertValue(record.GetValueOrDefault(fields[i]), columns[i].type); }
                catch (Exception ex) when (ex is FormatException or OverflowException or InvalidOperationException)
                {
                    failures++;
                    failedColumns.Add(columns[i].name);
                }
            }
            if (record.Count > fields.Count || record.Keys.Any(k => !known.Contains(k))) unknown++;
            yield return row;
        }
        if (failures > 0)
        {
            stats.Metadata["conversionFailures"] = failures;
            stats.Warnings.Add($"{failures} values didn't match the type inferred from the first {SampleSize} records and became null (columns: {string.Join(", ", failedColumns)}).");
        }
        if (unknown > 0) stats.Warnings.Add($"{unknown} records had fields not seen in the first {SampleSize} records; those fields were ignored.");
    }

    /// <summary>Yields records as field→value maps. CSV values are strings; JSON values are JsonElements.</summary>
    public static IEnumerable<IReadOnlyDictionary<string, object?>> Records(string format, string path, long maxBytes, SourceStats? stats)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 16);
        long n = 0;
        bool OverLimit()
        {
            if (++n % 256 != 0 || stream.Position <= maxBytes) return false;
            if (stats != null) stats.TruncatedReason ??= $"byte limit {maxBytes:N0} reached";
            return true;
        }

        switch (format)
        {
            case "csv" or "tsv":
            {
                using var reader = new StreamReader(stream);
                using var parser = new TextFieldParser(reader) { TrimWhiteSpace = false, HasFieldsEnclosedInQuotes = true };
                parser.SetDelimiters(format == "csv" ? "," : "\t");
                var headers = parser.ReadFields() ?? [];
                if (headers.Distinct(StringComparer.Ordinal).Count() != headers.Length) throw new ArgumentException("Header fields must be unique.");
                long bad = 0;
                while (!parser.EndOfData)
                {
                    if (OverLimit()) yield break;
                    string[] fields;
                    try { fields = parser.ReadFields() ?? []; }
                    catch (MalformedLineException) { bad++; continue; }
                    if (fields.Length != headers.Length) { bad++; continue; }
                    var record = new Dictionary<string, object?>(headers.Length, StringComparer.Ordinal);
                    for (var i = 0; i < headers.Length; i++) record[headers[i]] = fields[i];
                    yield return record;
                }
                if (bad > 0 && stats != null)
                {
                    stats.Metadata["malformedRecords"] = bad;
                    stats.Warnings.Add($"{bad} malformed records (wrong field count or bad quoting) were skipped.");
                }
                break;
            }
            case "jsonl":
            {
                using var reader = new StreamReader(stream);
                long bad = 0;
                while (reader.ReadLine() is { } line)
                {
                    if (OverLimit()) yield break;
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    JsonElement element;
                    try
                    {
                        using var doc = JsonDocument.Parse(line, new JsonDocumentOptions { MaxDepth = 64 });
                        element = doc.RootElement.Clone();
                    }
                    catch (JsonException) { bad++; continue; }
                    if (element.ValueKind != JsonValueKind.Object) { bad++; continue; }
                    yield return ToRecord(element);
                }
                if (bad > 0 && stats != null)
                {
                    stats.Metadata["malformedRecords"] = bad;
                    stats.Warnings.Add($"{bad} lines were not JSON objects and were skipped.");
                }
                break;
            }
            case "json":
            {
                var elements = JsonSerializer.DeserializeAsyncEnumerable<JsonElement>(stream, new JsonSerializerOptions { MaxDepth = 64 }).ToBlockingEnumerable();
                foreach (var element in elements)
                {
                    if (OverLimit()) yield break;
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
        var name = Regex.Replace(field.Trim(), "[^A-Za-z0-9_]+", "_").Trim('_');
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

    public static object? ConvertValue(object? value, string type)
    {
        switch (value)
        {
            case null: return type == "string" ? "" : null;
            case string text:
                if (type == "string") return text;
                if (text.Length == 0) return null;
                return type switch
                {
                    "long" => long.Parse(text, NumberStyles.Integer, CultureInfo.InvariantCulture),
                    "real" => double.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture),
                    "bool" => bool.Parse(text),
                    "datetime" => ParseDateTime(text),
                    "dynamic" => (object?)JsonValue.Create(text),
                    _ => throw new FormatException()
                };
            case JsonElement e:
                if (e.ValueKind == JsonValueKind.Null) return type == "string" ? "" : null;
                return type switch
                {
                    "string" => e.ValueKind == JsonValueKind.String ? e.GetString() : e.GetRawText(),
                    "long" when e.ValueKind == JsonValueKind.Number => e.GetInt64(),
                    "real" when e.ValueKind == JsonValueKind.Number => e.GetDouble(),
                    "bool" when e.ValueKind is JsonValueKind.True or JsonValueKind.False => e.GetBoolean(),
                    "datetime" when e.ValueKind == JsonValueKind.String => ParseDateTime(e.GetString()!),
                    "dynamic" => (object?)JsonSerializer.Deserialize<JsonNode>(e.GetRawText()),
                    _ => throw new FormatException()
                };
            default: throw new FormatException();
        }
    }

    public static DateTime ParseDateTime(string text)
    {
        if (!IsoDateTime.IsMatch(text)) throw new FormatException();
        return DateTimeOffset.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal).UtcDateTime;
    }
}
