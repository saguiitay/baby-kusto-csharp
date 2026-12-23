// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace BabyKusto.Cli.Sources;

/// <summary>Reads and writes the snapshot format: {"columns":[{name,type}], "rows":[[...]], "metadata":{...}}.</summary>
internal static class Snapshots
{
    public const long MaxSnapshotBytes = 256L * 1024 * 1024;
    private static readonly Regex Identifier = new(@"\A[A-Za-z_][A-Za-z0-9_]{0,63}\z", RegexOptions.CultureInvariant);

    public static bool IsIdentifier(string name) => Identifier.IsMatch(name);

    public static bool LooksLikeSnapshot(string path)
    {
        using var stream = File.OpenRead(path);
        var buffer = new byte[Math.Min(4096, stream.Length)];
        stream.ReadExactly(buffer);
        var head = System.Text.Encoding.UTF8.GetString(buffer).TrimStart('\uFEFF').TrimStart();
        return head.StartsWith('{') && head.Contains("\"columns\"", StringComparison.Ordinal);
    }

    public static JsonDocument ReadDocument(string path)
    {
        using var stream = File.OpenRead(path);
        if (stream.Length > MaxSnapshotBytes) throw new ArgumentException($"Snapshot exceeds {MaxSnapshotBytes / 1024 / 1024} MiB.");
        var bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1) throw new ArgumentException("Snapshot changed while opening.");
        return JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 64 });
    }

    public static SourceTable Open(string name, string path, long maxRows)
    {
        var full = Path.GetFullPath(path);
        var columns = ReadColumns(full);
        return new SourceTable(name, "snapshot:" + full, columns, SourceTable.Cached(stats =>
        {
            using var doc = ReadDocument(full);
            var root = doc.RootElement;
            if (root.TryGetProperty("metadata", out var metadata) && metadata.ValueKind == JsonValueKind.Object)
                foreach (var p in metadata.EnumerateObject())
                {
                    if (p.Name == "warnings" && p.Value.ValueKind == JsonValueKind.Array)
                        stats.Warnings.AddRange(p.Value.EnumerateArray().Select(w => w.ToString()));
                    else if (p.Name == "truncated" && p.Value.ValueKind == JsonValueKind.String)
                        stats.Warnings.Add($"The snapshot itself is partial: {p.Value.GetString()}.");
                    else
                        stats.Metadata[p.Name] = JsonSerializer.Deserialize<JsonNode>(p.Value.GetRawText());
                }
            var rows = new List<object?[]>();
            foreach (var row in root.GetProperty("rows").EnumerateArray())
            {
                if (row.GetArrayLength() != columns.Length) throw new ArgumentException("Snapshot row doesn't match its columns.");
                var values = new object?[columns.Length];
                var i = 0;
                foreach (var cell in row.EnumerateArray()) { values[i] = FromJson(cell, columns[i].type); i++; }
                rows.Add(values);
            }
            return rows;
        }), maxRows);
    }

    public static ColumnDef[] ReadColumns(string path)
    {
        using var doc = ReadDocument(path);
        if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("columns", out var cols) || !doc.RootElement.TryGetProperty("rows", out _))
            throw new ArgumentException("Not a snapshot: expected an object with columns and rows.");
        var columns = cols.EnumerateArray().Select(c => new ColumnDef(c.GetProperty("name").GetString() ?? "", c.GetProperty("type").GetString() ?? "")).ToArray();
        ValidateColumns(columns);
        return columns;
    }

    public static void ValidateColumns(ColumnDef[] columns)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (columns.Length is 0 or > 64) throw new ArgumentException("A table needs 1-64 columns.");
        foreach (var c in columns)
        {
            if (!IsIdentifier(c.name) || !names.Add(c.name)) throw new ArgumentException("Column names must be unique KQL identifiers.");
            if (!ColumnDef.Types.Contains(c.type)) throw new ArgumentException($"Unsupported column type '{c.type}'.");
        }
    }

    public static object? FromJson(JsonElement cell, string type) => (cell.ValueKind, type) switch
    {
        (JsonValueKind.Null, "string") => "",
        (JsonValueKind.Null, _) => null,
        (_, "string") => cell.ValueKind == JsonValueKind.String ? cell.GetString() : cell.GetRawText(),
        (_, "long") => cell.GetInt64(),
        (_, "real") => cell.GetDouble(),
        (_, "bool") => cell.GetBoolean(),
        (_, "datetime") => DateTimeOffset.Parse(cell.GetString()!, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal).UtcDateTime,
        (_, "dynamic") => (object?)JsonSerializer.Deserialize<JsonNode>(cell.GetRawText()),
        _ => throw new ArgumentException("Unsupported snapshot column type.")
    };

    /// <summary>Writes all rows of a table to a new snapshot file (never overwrites).</summary>
    public static async Task<long> WriteAsync(SourceTable table, string output, IDictionary<string, object?>? extraMetadata, CancellationToken token)
    {
        await using var stream = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await using var writer = new Utf8JsonWriter(stream);
        writer.WriteStartObject();
        writer.WritePropertyName("columns");
        JsonSerializer.Serialize(writer, table.Columns);
        writer.WriteStartArray("rows");
        foreach (var row in table.Rows())
        {
            token.ThrowIfCancellationRequested();
            writer.WriteStartArray();
            foreach (var value in row) WriteValue(writer, value);
            writer.WriteEndArray();
            if (writer.BytesPending > 64 * 1024) await writer.FlushAsync(token);
            if (writer.BytesCommitted > MaxSnapshotBytes) throw new ArgumentException("Snapshot would exceed its size limit; narrow the source.");
        }
        writer.WriteEndArray();
        writer.WritePropertyName("metadata");
        var metadata = new Dictionary<string, object?>(table.Stats.Metadata);
        if (table.Stats.TruncatedReason != null) metadata["truncated"] = table.Stats.TruncatedReason;
        if (table.Stats.Warnings.Count > 0) metadata["warnings"] = table.Stats.Warnings.ToArray();
        if (extraMetadata != null) foreach (var (k, v) in extraMetadata) metadata[k] = v;
        JsonSerializer.Serialize(writer, metadata);
        writer.WriteEndObject();
        await writer.FlushAsync(token);
        return table.Stats.RowsRead;
    }

    public static void WriteValue(Utf8JsonWriter writer, object? value)
    {
        switch (value)
        {
            case null: writer.WriteNullValue(); break;
            case string s: writer.WriteStringValue(s); break;
            case long l: writer.WriteNumberValue(l); break;
            case double d when double.IsFinite(d): writer.WriteNumberValue(d); break;
            case double: writer.WriteNullValue(); break;
            case bool b: writer.WriteBooleanValue(b); break;
            case DateTime dt: writer.WriteStringValue(DateTime.SpecifyKind(dt, DateTimeKind.Utc).ToString("O", CultureInfo.InvariantCulture)); break;
            case JsonNode node: node.WriteTo(writer); break;
            default: JsonSerializer.Serialize(writer, value, value.GetType()); break;
        }
    }
}
