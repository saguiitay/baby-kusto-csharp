// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Text.Json;
using System.Text.Json.Nodes;

namespace BabyKusto.Cli.Sources;

// Capture examples during inference, without opening a second reader or populating the file cache.
internal sealed class SchemaPreview(int limit, int maxChars)
{
    private readonly JsonArray _rows = [];
    private readonly JsonObject _paths = [];
    private bool _clipped;

    public bool HasRoom => _rows.Count < limit;

    public void AddCsv(CsvReader csv)
    {
        var row = new JsonArray();
        for (int i = 0; i < csv.FieldCount; i++) row.Add(Clip(csv[i]));
        _rows.Add(row);
    }

    public void AddJson(Dictionary<string, JsonElement> record, List<string> fields)
    {
        var row = new JsonArray();
        int budget = 64;
        foreach (var field in fields)
            row.Add(record.TryGetValue(field, out var value) ? Sample(value, field, 0, ref budget) : null);
        _rows.Add(row);
    }

    private string Clip(ReadOnlySpan<char> text)
    {
        if (text.Length <= maxChars) return text.ToString();
        _clipped = true;
        return text[..maxChars].ToString() + "...";
    }

    private JsonNode? Sample(JsonElement value, string path, int depth, ref int budget)
    {
        if (--budget < 0 || depth > 4) { _clipped = true; return null; }
        if (depth > 0 && value.ValueKind != JsonValueKind.Null)
            _paths[path] = value.ValueKind is JsonValueKind.True or JsonValueKind.False ? "bool" : value.ValueKind.ToString().ToLowerInvariant();
        if (value.ValueKind == JsonValueKind.Array)
        {
            if (value.GetArrayLength() == 0) return new JsonArray();
            if (value.GetArrayLength() > 1) _clipped = true;
            return new JsonArray(Sample(value[0], path + "[]", depth + 1, ref budget));
        }
        if (value.ValueKind == JsonValueKind.Object)
        {
            var obj = new JsonObject();
            foreach (var p in value.EnumerateObject())
            {
                if (budget <= 0 || obj.Count == 8) { _clipped = true; break; }
                var key = Clip(p.Name);
                obj[key] = Sample(p.Value, path + "." + key, depth + 1, ref budget);
            }
            return obj;
        }
        return value.ValueKind == JsonValueKind.String ? JsonValue.Create(Clip(value.GetString())) : JsonValue.Create(value.Clone());
    }

    public JsonObject Result(ColumnDef[] columns)
    {
        var result = new JsonObject { ["columns"] = new JsonArray(columns.Select(c => (JsonNode)c.ToString()).ToArray()) };
        if (_rows.Count > 0)
        {
            foreach (var row in _rows)
                while (row!.AsArray().Count < columns.Length) row.AsArray().Add(null);
            result["sample"] = _rows;
        }
        if (_paths.Count > 0) result["nested"] = _paths;
        if (_clipped) result["sampleTruncated"] = true;
        return result;
    }
}
