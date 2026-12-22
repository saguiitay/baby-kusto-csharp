// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.VisualBasic.FileIO;

namespace BabyKusto.Cli;

internal static class FileImports
{
    private const int MaxBytes = 8 * 1024 * 1024, MaxRows = 10_000;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private sealed record Column(string name, string type);
    private static readonly Regex IsoDateTime = new(@"\A\d{4}-\d{2}-\d{2}(?:[Tt]\d{2}:\d{2}:\d{2}(?:\.\d{1,7})?(?:[Zz]|[+-]\d{2}:\d{2}))?\z", RegexOptions.CultureInvariant);

    public static async Task RunAsync(string format, string input, string? schema, string output, CancellationToken token)
    {
        if (format is not ("csv" or "tsv" or "jsonl" or "json"))
            throw new ArgumentException("Import format must be csv, tsv, jsonl, or json.");
        if (schema is null)
        {
            await InferAndWriteAsync(format, input, output, token);
            return;
        }
        using var schemaDoc = JsonDocument.Parse(await ReadText(schema, 16_384, token), new JsonDocumentOptions { MaxDepth = 4 });
        if (schemaDoc.RootElement.ValueKind != JsonValueKind.Array || schemaDoc.RootElement.GetArrayLength() is < 1 or > 32)
            throw new ArgumentException("Schema must be an array of 1–32 column definitions.");
        var columns = JsonSerializer.Deserialize<Column[]>(schemaDoc.RootElement)!;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var col in columns)
        {
            if (string.IsNullOrEmpty(col?.name) || !Regex.IsMatch(col.name, @"\A[A-Za-z_][A-Za-z0-9_]{0,63}\z") ||
                !names.Add(col.name) || col.type is not ("string" or "long" or "real" or "bool" or "datetime"))
                throw new ArgumentException("Schema requires unique KQL identifiers and supported column types.");
        }

        var contents = await ReadText(input, MaxBytes, token);
        var rows = new List<object?[]>();
        void AddRow(Func<Column, object?> getValue)
        {
            token.ThrowIfCancellationRequested();
            if (rows.Count == MaxRows) throw new ArgumentException("Import exceeds 10,000 records. Export a smaller slice.");
            var values = new object?[columns.Length];
            for (var i = 0; i < columns.Length; i++)
            {
                try { values[i] = getValue(columns[i]); }
                catch (Exception ex) when (ex is FormatException or OverflowException)
                {
                    throw new ArgumentException($"Invalid value for column {columns[i].name} at data record {rows.Count + 1}.");
                }
            }
            rows.Add(values);
        }

        void AddObject(JsonElement record)
        {
            if (record.ValueKind != JsonValueKind.Object) throw new ArgumentException("Each JSON record must be a flat object.");
            var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var field in record.EnumerateObject())
                if (!fields.TryAdd(field.Name, field.Value)) throw new ArgumentException("Duplicate field in JSON record.");
            if (fields.Count != columns.Length || columns.Any(col => !fields.ContainsKey(col.name)))
                throw new ArgumentException("JSON record fields must match the declared schema exactly.");
            AddRow(col => ConvertJson(fields[col.name], col.type));
        }

        var options = new JsonDocumentOptions { MaxDepth = 8 };
        switch (format)
        {
            case "csv" or "tsv":
                using (var parser = new TextFieldParser(new StringReader(contents)) { TrimWhiteSpace = false, HasFieldsEnclosedInQuotes = true })
                {
                    parser.SetDelimiters(format == "csv" ? "," : "\t");
                    var headers = parser.ReadFields() ?? [];
                    if (headers.Length != columns.Length ||
                        !headers.ToHashSet(StringComparer.Ordinal).SetEquals(columns.Select(c => c.name)))
                        throw new ArgumentException("Header fields must match the declared schema exactly.");
                    var indexes = headers.Select((name, i) => (name, i)).ToDictionary(x => x.name, x => x.i, StringComparer.Ordinal);
                    while (!parser.EndOfData)
                    {
                        var row = parser.ReadFields()!;
                        if (row.Length != headers.Length) throw new ArgumentException("Delimited record has the wrong field count.");
                        AddRow(col => ConvertText(row[indexes[col.name]], col.type));
                    }
                }
                break;
            case "jsonl":
                using (var reader = new StringReader(contents))
                    while (reader.ReadLine() is { } line)
                    {
                        if (string.IsNullOrWhiteSpace(line)) continue;
                        using var doc = JsonDocument.Parse(line, options);
                        AddObject(doc.RootElement);
                    }
                break;
            case "json":
                using (var doc = JsonDocument.Parse(contents, options))
                {
                    if (doc.RootElement.ValueKind != JsonValueKind.Array) throw new ArgumentException("JSON input must be an array of objects.");
                    foreach (var record in doc.RootElement.EnumerateArray()) AddObject(record);
                }
                break;
        }

        var bytes = JsonSerializer.SerializeToUtf8Bytes(new { columns, rows, metadata = new { source = format, grain = "one row per input record" } });
        if (bytes.Length > MaxBytes) throw new ArgumentException("Snapshot exceeds 8 MiB. Export a smaller slice.");
        token.ThrowIfCancellationRequested();
        await using var destination = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await destination.WriteAsync(bytes);
    }

    private static async Task InferAndWriteAsync(string format, string input, string output, CancellationToken token)
    {
        var contents = await ReadText(input, MaxBytes, token);
        var fields = new List<string>();
        var known = new HashSet<string>(StringComparer.Ordinal);
        var records = new List<Dictionary<string, object>>();
        void Add(Dictionary<string, object> record)
        {
            token.ThrowIfCancellationRequested();
            if (records.Count == MaxRows) throw new ArgumentException("Import exceeds 10,000 records. Export a smaller slice.");
            records.Add(record);
        }
        void AddObject(JsonElement element)
        {
            if (element.ValueKind != JsonValueKind.Object) throw new ArgumentException("Each JSON record must be an object.");
            var record = new Dictionary<string, object>(StringComparer.Ordinal);
            foreach (var field in element.EnumerateObject())
            {
                if (!record.TryAdd(field.Name, field.Value.Clone())) throw new ArgumentException("Duplicate field in JSON record.");
                if (known.Add(field.Name)) fields.Add(field.Name);
            }
            Add(record);
        }

        var options = new JsonDocumentOptions { MaxDepth = 8 };
        switch (format)
        {
            case "csv" or "tsv":
                using (var parser = new TextFieldParser(new StringReader(contents)) { TrimWhiteSpace = false, HasFieldsEnclosedInQuotes = true })
                {
                    parser.SetDelimiters(format == "csv" ? "," : "\t");
                    var headers = parser.ReadFields() ?? [];
                    if (headers.Any(h => !known.Add(h))) throw new ArgumentException("Header fields must be unique.");
                    fields.AddRange(headers);
                    while (!parser.EndOfData)
                    {
                        var row = parser.ReadFields()!;
                        if (row.Length != headers.Length) throw new ArgumentException($"Delimited record {records.Count + 1} has the wrong field count.");
                        Add(headers.Select((h, i) => (h, v: (object)row[i])).ToDictionary(x => x.h, x => x.v, StringComparer.Ordinal));
                    }
                }
                break;
            case "jsonl":
                using (var reader = new StringReader(contents))
                    while (reader.ReadLine() is { } line)
                    {
                        if (string.IsNullOrWhiteSpace(line)) continue;
                        using var doc = JsonDocument.Parse(line, options);
                        AddObject(doc.RootElement);
                    }
                break;
            case "json":
                using (var doc = JsonDocument.Parse(contents, options))
                {
                    if (doc.RootElement.ValueKind != JsonValueKind.Array) throw new ArgumentException("JSON input must be an array of objects.");
                    foreach (var record in doc.RootElement.EnumerateArray()) AddObject(record);
                }
                break;
        }
        if (fields.Count is < 1 or > 32) throw new ArgumentException("Input must have 1–32 fields.");

        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var columns = fields.Select(f => new Column(UniqueIdentifier(f, used),
            InferType(records.Select(r => r.GetValueOrDefault(f))))).ToArray();
        var rows = records.Select(r => fields.Select((f, i) =>
        {
            try { return ConvertInferred(r.GetValueOrDefault(f), columns[i].type); }
            catch (Exception ex) when (ex is FormatException or OverflowException)
            {
                throw new ArgumentException($"Invalid value for column {columns[i].name}.");
            }
        }).ToArray()).ToList();
        var renamed = fields.Select((f, i) => (f, columns[i].name)).Where(x => x.f != x.name)
            .ToDictionary(x => x.name, x => x.f);

        var bytes = JsonSerializer.SerializeToUtf8Bytes(new { columns, rows, metadata = new {
            source = format, grain = "one row per input record", inferredSchema = true,
            renamedColumns = renamed.Count > 0 ? renamed : null } });
        if (bytes.Length > MaxBytes) throw new ArgumentException("Snapshot exceeds 8 MiB. Export a smaller slice.");
        await using var destination = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await destination.WriteAsync(bytes, token);
    }

    private static string UniqueIdentifier(string field, HashSet<string> used)
    {
        var name = Regex.Replace(field.Trim(), "[^A-Za-z0-9_]+", "_").Trim('_');
        if (name.Length == 0 || char.IsDigit(name[0])) name = "_" + name;
        if (name.Length > 60) name = name[..60];
        var candidate = name;
        for (var n = 2; !used.Add(candidate); n++) candidate = $"{name}_{n}";
        return candidate;
    }

    private static string InferType(IEnumerable<object?> values)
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
        if (elements.Length != present.Length) return "string";
        if (elements.All(e => e.ValueKind == JsonValueKind.Number))
            return elements.All(e => e.TryGetInt64(out _)) ? "long" : "real";
        if (elements.All(e => e.ValueKind is JsonValueKind.True or JsonValueKind.False)) return "bool";
        if (elements.All(e => e.ValueKind == JsonValueKind.String && IsoDateTime.IsMatch(e.GetString()!))) return "datetime";
        return "string";
    }

    private static object? ConvertInferred(object? value, string type) => value switch
    {
        null => null,
        string text => ConvertText(text, type),
        JsonElement { ValueKind: JsonValueKind.Null } => null,
        JsonElement { ValueKind: JsonValueKind.String } e when type == "string" => e.GetString(),
        JsonElement e when type == "string" => e.GetRawText(),
        JsonElement e => ConvertJson(e, type),
        _ => throw new FormatException()
    };

    private static async Task<string> ReadText(string path, int maxBytes, CancellationToken token)
    {
        await using var stream = File.OpenRead(path);
        if (stream.Length > maxBytes) throw new ArgumentException("Import input exceeds its size limit.");
        var data = new byte[(int)stream.Length];
        await stream.ReadExactlyAsync(data, token);
        if (stream.ReadByte() != -1) throw new ArgumentException("Import input changed while reading.");
        return Utf8.GetString(data).TrimStart('\uFEFF');
    }

    private static object? ConvertText(string text, string type) => type switch
    {
        "string" => text,
        _ when text.Length == 0 => null,
        "long" => long.Parse(text, NumberStyles.Integer, CultureInfo.InvariantCulture),
        "real" when double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && double.IsFinite(d) => d,
        "bool" => bool.Parse(text),
        "datetime" when IsoDateTime.IsMatch(text)
            => DateTimeOffset.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal).UtcDateTime,
        _ => throw new FormatException()
    };

    private static object? ConvertJson(JsonElement value, string type) => (value.ValueKind, type) switch
    {
        (JsonValueKind.Null, _) => null,
        (JsonValueKind.String, "string") => value.GetString(),
        (JsonValueKind.String, "datetime") => ConvertText(value.GetString()!, type) ?? throw new FormatException(),
        (JsonValueKind.Number, "long") when value.TryGetInt64(out var n) => n,
        (JsonValueKind.Number, "real") when value.TryGetDouble(out var d) && double.IsFinite(d) => d,
        (JsonValueKind.True or JsonValueKind.False, "bool") => value.GetBoolean(),
        _ => throw new FormatException()
    };
}
