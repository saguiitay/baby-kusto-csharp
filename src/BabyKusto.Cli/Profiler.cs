// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Text.Json;
using System.Text.Json.Nodes;
using BabyKusto.Cli.Sources;

namespace BabyKusto.Cli;

/// <summary>One-pass column statistics so an agent can understand a dataset's shape in a single call.</summary>
internal static class Profiler
{
    private const int DistinctCap = 10_000, AllValuesUpTo = 25, TopValues = 10, TopKeys = 20, SampleRows = 3, SampleCellChars = 500;

    private sealed class ColumnStats(ColumnDef def)
    {
        public readonly ColumnDef Def = def;
        public long Nulls;
        public readonly Dictionary<string, long> Values = new(StringComparer.Ordinal);
        public bool DistinctCapped;
        public object? Min, Max;
        public double Sum;
        public long Numeric;
        public int MinLength = int.MaxValue, MaxLength;
        public readonly Dictionary<string, long> Kinds = new(StringComparer.Ordinal);
        public readonly Dictionary<string, long> Keys = new(StringComparer.Ordinal);
    }

    public static object Profile(SourceTable table, int maxCellChars)
    {
        var stats = table.Columns.Select(c => new ColumnStats(c)).ToArray();
        var samples = new List<object?[]>();
        long rows = 0;
        foreach (var row in table.Rows())
        {
            rows++;
            if (samples.Count < SampleRows) samples.Add(row);
            for (var i = 0; i < stats.Length; i++) Observe(stats[i], row[i]);
        }

        return new
        {
            table = table.Name,
            source = table.Source,
            rows,
            readToEnd = table.Stats.EndOfInput,
            limitReached = table.Stats.TruncatedReason,
            columns = stats.Select(Summarize).ToArray(),
            sample = samples.Select(r => table.Columns.Select((c, i) => (c.name, value: Output.Cell(r[i], Math.Min(maxCellChars, SampleCellChars), out _))).ToDictionary(x => x.name, x => x.value)).ToArray(),
            notes = "distinct is exact up to 10,000 values per column (distinctIsLowerBound marks larger ones). topValues lists every value when a column has at most 25 distinct values (topValuesComplete), otherwise the 10 most frequent values that occur more than once. Empty strings count as nulls.",
            metadata = table.Stats.Metadata,
            warnings = table.Stats.Warnings
        };
    }

    private static void Observe(ColumnStats s, object? value)
    {
        if (value is null or "") { s.Nulls++; return; }
        string key;
        switch (value)
        {
            case string str:
                key = str;
                s.MinLength = Math.Min(s.MinLength, str.Length);
                s.MaxLength = Math.Max(s.MaxLength, str.Length);
                break;
            case long l:
                key = l.ToString(System.Globalization.CultureInfo.InvariantCulture);
                Track(s, l, Comparer<long>.Default);
                s.Sum += l; s.Numeric++;
                break;
            case double d:
                key = d.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
                if (double.IsFinite(d)) { Track(s, d, Comparer<double>.Default); s.Sum += d; s.Numeric++; }
                break;
            case DateTime dt:
                key = dt.ToString("O");
                Track(s, dt, Comparer<DateTime>.Default);
                break;
            case bool b:
                key = b ? "true" : "false";
                break;
            case JsonNode node:
                var kind = node.GetValueKind().ToString().ToLowerInvariant();
                s.Kinds[kind] = s.Kinds.GetValueOrDefault(kind) + 1;
                if (node is JsonObject obj)
                    foreach (var (k, _) in obj)
                        if (s.Keys.Count < DistinctCap || s.Keys.ContainsKey(k)) s.Keys[k] = s.Keys.GetValueOrDefault(k) + 1;
                if (node is JsonArray arr)
                {
                    s.MinLength = Math.Min(s.MinLength, arr.Count);
                    s.MaxLength = Math.Max(s.MaxLength, arr.Count);
                }
                key = node.ToJsonString();
                break;
            default:
                key = value.ToString() ?? "";
                break;
        }
        if (s.Values.TryGetValue(key, out var count)) s.Values[key] = count + 1;
        else if (s.Values.Count < DistinctCap) s.Values[key] = 1;
        else s.DistinctCapped = true;
    }

    private static void Track<T>(ColumnStats s, T value, IComparer<T> comparer)
    {
        if (s.Min is not T min || comparer.Compare(value, min) < 0) s.Min = value;
        if (s.Max is not T max || comparer.Compare(value, max) > 0) s.Max = value;
    }

    private static object Summarize(ColumnStats s)
    {
        var result = new Dictionary<string, object?>
        {
            ["name"] = s.Def.name,
            ["type"] = s.Def.type,
            ["nulls"] = s.Nulls,
            ["distinct"] = s.Values.Count,
        };
        if (s.DistinctCapped) result["distinctIsLowerBound"] = true;
        if (s.Min != null) { result["min"] = s.Min; result["max"] = s.Max; }
        if (s.Numeric > 0) result["avg"] = s.Sum / s.Numeric;
        if (s.MaxLength > 0 || s.MinLength != int.MaxValue)
        {
            result[s.Def.type == "dynamic" ? "minArrayLength" : "minLength"] = s.MinLength;
            result[s.Def.type == "dynamic" ? "maxArrayLength" : "maxLength"] = s.MaxLength;
        }
        if (s.Def.type is "string" or "bool" or "long" && s.Values.Count > 0)
        {
            var complete = !s.DistinctCapped && s.Values.Count <= AllValuesUpTo;
            // Unique-ish columns (ids, timestamps as text) don't benefit from a top list.
            var top = s.Values.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key, StringComparer.Ordinal)
                .Take(complete ? AllValuesUpTo : TopValues).Where(kv => complete || kv.Value > 1).ToArray();
            if (top.Length > 0)
                result["topValues"] = top.Select(kv => new { value = kv.Key.Length > 100 ? kv.Key[..100] + "…" : kv.Key, count = kv.Value }).ToArray();
            if (complete) result["topValuesComplete"] = true;
        }
        if (s.Kinds.Count > 0) result["jsonKinds"] = s.Kinds;
        if (s.Keys.Count > 0)
            result["topKeys"] = s.Keys.OrderByDescending(kv => kv.Value).Take(TopKeys).ToDictionary(kv => kv.Key, kv => kv.Value);
        return result;
    }
}
