// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using BabyKusto.Cli.Sources;
using BabyKusto.Core;

namespace BabyKusto.Cli;

/// <summary>One-pass column statistics so an agent can understand a dataset's shape in a single call.</summary>
internal static class Profiler
{
    private const int DistinctCap = 10_000, AllValuesUpTo = 25, TopValues = 10, TopKeys = 20, SampleRows = 3, SampleCellChars = 500;

    private sealed class ColumnStats(ColumnDef def)
    {
        public readonly ColumnDef Def = def;
        public long Nulls;
        public int Distinct;
        public bool DistinctCapped;
        public object? Min, Max;
        public double Sum;
        public long Numeric;
        public int MinLength = int.MaxValue, MaxLength;
        public readonly Dictionary<string, long> Strings = new(StringComparer.Ordinal);
        public readonly Dictionary<long, long> Longs = [];
        public readonly Dictionary<double, long> Reals = [];
        public readonly Dictionary<DateTime, long> Dates = [];
        public readonly Dictionary<bool, long> Bools = [];
        public readonly Dictionary<string, long> Kinds = new(StringComparer.Ordinal);
        public readonly Dictionary<string, long> Keys = new(StringComparer.Ordinal);

        /// <summary>Counts a value, tracking at most <see cref="DistinctCap"/> distinct values per column.</summary>
        public void Count<T>(Dictionary<T, long> values, T value) where T : notnull
        {
            ref var count = ref CollectionsMarshal.GetValueRefOrNullRef(values, value);
            if (!Unsafe.IsNullRef(ref count)) count++;
            else if (Distinct < DistinctCap) { values[value] = 1; Distinct++; }
            else DistinctCapped = true;
        }

        /// <summary>Distinct values keyed by their display text, built once at the end.</summary>
        public Dictionary<string, long> Values()
        {
            var result = new Dictionary<string, long>(Strings, StringComparer.Ordinal);
            foreach (var (v, n) in Longs) result[v.ToString(CultureInfo.InvariantCulture)] = n;
            foreach (var (v, n) in Reals) result[v.ToString("R", CultureInfo.InvariantCulture)] = n;
            foreach (var (v, n) in Dates) result[v.ToString("O")] = n;
            foreach (var (v, n) in Bools) result[v ? "true" : "false"] = n;
            return result;
        }
    }

    public static object Profile(SourceTable table, int maxCellChars)
    {
        var stats = table.Columns.Select(c => new ColumnStats(c)).ToArray();
        var samples = new List<object?[]>();
        long rows = 0;
        foreach (var chunk in table.Chunks())
        {
            var count = chunk[0].RowCount;
            rows += count;
            for (var row = 0; row < count && samples.Count < SampleRows; row++)
                samples.Add([.. chunk.Select(c => c.GetValue(row))]);
            for (var i = 0; i < stats.Length; i++) Observe(stats[i], chunk[i]);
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

    private static void Observe(ColumnStats s, Column column)
    {
        switch (column)
        {
            case Column<string> strings:
                foreach (var value in strings.Span)
                {
                    if (string.IsNullOrEmpty(value)) { s.Nulls++; continue; }
                    s.MinLength = Math.Min(s.MinLength, value.Length);
                    s.MaxLength = Math.Max(s.MaxLength, value.Length);
                    s.Count(s.Strings, value);
                }
                break;
            case Column<long?> longs:
            {
                long min = long.MaxValue, max = long.MinValue;
                var any = false;
                foreach (var value in longs.Span)
                {
                    if (value is not { } v) { s.Nulls++; continue; }
                    any = true;
                    min = Math.Min(min, v);
                    max = Math.Max(max, v);
                    s.Sum += v;
                    s.Numeric++;
                    s.Count(s.Longs, v);
                }
                if (any) Track(s, min, max);
                break;
            }
            case Column<double?> reals:
            {
                double min = double.PositiveInfinity, max = double.NegativeInfinity;
                var any = false;
                foreach (var value in reals.Span)
                {
                    if (value is not { } v) { s.Nulls++; continue; }
                    if (double.IsFinite(v))
                    {
                        any = true;
                        min = Math.Min(min, v);
                        max = Math.Max(max, v);
                        s.Sum += v;
                        s.Numeric++;
                    }
                    s.Count(s.Reals, v);
                }
                if (any) Track(s, min, max);
                break;
            }
            case Column<DateTime?> dates:
            {
                DateTime min = DateTime.MaxValue, max = DateTime.MinValue;
                var any = false;
                foreach (var value in dates.Span)
                {
                    if (value is not { } v) { s.Nulls++; continue; }
                    any = true;
                    if (v < min) min = v;
                    if (v > max) max = v;
                    s.Count(s.Dates, v);
                }
                if (any) Track(s, min, max);
                break;
            }
            case Column<bool?> bools:
                foreach (var value in bools.Span)
                {
                    if (value is not { } v) { s.Nulls++; continue; }
                    s.Count(s.Bools, v);
                }
                break;
            case Column<JsonNode> nodes:
                foreach (var node in nodes.Span)
                {
                    if (node is null) { s.Nulls++; continue; }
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
                    s.Count(s.Strings, node.ToJsonString());
                }
                break;
        }
    }

    private static void Track<T>(ColumnStats s, T min, T max) where T : IComparable<T>
    {
        if (s.Min is not T currentMin || min.CompareTo(currentMin) < 0) s.Min = min;
        if (s.Max is not T currentMax || max.CompareTo(currentMax) > 0) s.Max = max;
    }

    private static object Summarize(ColumnStats s)
    {
        var result = new Dictionary<string, object?>
        {
            ["name"] = s.Def.name,
            ["type"] = s.Def.type,
            ["nulls"] = s.Nulls,
            ["distinct"] = s.Distinct,
        };
        if (s.DistinctCapped) result["distinctIsLowerBound"] = true;
        if (s.Min != null) { result["min"] = s.Min; result["max"] = s.Max; }
        if (s.Numeric > 0) result["avg"] = s.Sum / s.Numeric;
        if (s.MaxLength > 0 || s.MinLength != int.MaxValue)
        {
            result[s.Def.type == "dynamic" ? "minArrayLength" : "minLength"] = s.MinLength;
            result[s.Def.type == "dynamic" ? "maxArrayLength" : "maxLength"] = s.MaxLength;
        }
        if (s.Def.type is "string" or "bool" or "long" && s.Distinct > 0)
        {
            var complete = !s.DistinctCapped && s.Distinct <= AllValuesUpTo;
            // Unique-ish columns (ids, timestamps as text) don't benefit from a top list.
            var top = s.Values().OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key, StringComparer.Ordinal)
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
