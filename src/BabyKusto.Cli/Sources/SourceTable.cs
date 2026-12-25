// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Text.Json.Nodes;
using BabyKusto.Core;
using Kusto.Language.Symbols;

namespace BabyKusto.Cli.Sources;

internal sealed record ColumnDef(string name, string type)
{
    public static readonly string[] Types = ["string", "long", "real", "bool", "datetime", "dynamic"];

    public ScalarSymbol Symbol => type switch
    {
        "string" => ScalarTypes.String,
        "long" => ScalarTypes.Long,
        "real" => ScalarTypes.Real,
        "bool" => ScalarTypes.Bool,
        "datetime" => ScalarTypes.DateTime,
        "dynamic" => ScalarTypes.Dynamic,
        _ => throw new ArgumentException($"Unsupported column type '{type}'.")
    };

    public ColumnKind Kind => type switch
    {
        "string" => ColumnKind.String,
        "long" => ColumnKind.Long,
        "real" => ColumnKind.Real,
        "bool" => ColumnKind.Bool,
        "datetime" => ColumnKind.DateTime,
        "dynamic" => ColumnKind.Dynamic,
        _ => throw new ArgumentException($"Unsupported column type '{type}'.")
    };

    public override string ToString() => $"{name}:{type}";
}

/// <summary>A failure while reading a source (as opposed to a query failure).</summary>
internal sealed class SourceException(string table, Exception inner)
    : Exception($"Reading table {table} failed: {Describe(inner)}", inner)
{
    public string Table { get; } = table;

    private static string Describe(Exception ex) => ex switch
    {
        ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException or System.Text.Json.JsonException or System.Xml.XmlException => ex.Message,
        _ => ex.GetType().Name
    };
}

/// <summary>Per-enumeration statistics a source reports alongside query results.</summary>
internal sealed class SourceStats
{
    public long RowsRead;
    public bool EndOfInput;
    public string? TruncatedReason;
    public readonly Dictionary<string, object?> Metadata = new(StringComparer.Ordinal);
    public readonly List<string> Warnings = [];

    public void Count(string key, long amount = 1) =>
        Metadata[key] = (Metadata.TryGetValue(key, out var v) && v is long n ? n : 0) + amount;
}

/// <summary>
/// A streaming <see cref="ITableSource"/> fed by a producer of typed column chunks (or, for small
/// sources, of rows whose values are already the column's CLR type). Chunks are pulled lazily, so
/// filters, aggregations and take work over inputs larger than memory. A complete enumeration that
/// fits <see cref="CacheCellBudget"/> is kept, so later statements of the same call (batches, let
/// reuse, self-joins) don't read the source again.
/// </summary>
internal sealed class SourceTable : ITableSource
{
    public const int ChunkSize = 4096;
    public const long CacheCellBudget = 40_000_000;

    private readonly Func<SourceStats, IEnumerable<Column[]>> _chunks;
    private readonly long _maxRows;
    private List<Column[]>? _cache;
    private SourceStats? _cacheStats;

    public SourceTable(string name, string source, ColumnDef[] columns, Func<SourceStats, IEnumerable<object?[]>> rows, long maxRows)
        : this(name, source, columns, maxRows, stats => FromRows(columns, rows(stats)))
    {
    }

    private SourceTable(string name, string source, ColumnDef[] columns, long maxRows, Func<SourceStats, IEnumerable<Column[]>> chunks)
    {
        if (columns.Length is 0 or > 64) throw new ArgumentException("A table needs 1-64 columns.");
        Name = name;
        Source = source;
        Columns = columns;
        _chunks = chunks;
        _maxRows = maxRows;
        Type = new TableSymbol(name, columns.Select(c => new ColumnSymbol(c.name, c.Symbol)));
        Stats = new SourceStats();
    }

    /// <summary>Creates a table whose producer yields typed chunks (see <see cref="ChunkWriter"/>).</summary>
    public static SourceTable FromChunks(string name, string source, ColumnDef[] columns, Func<SourceStats, IEnumerable<Column[]>> chunks, long maxRows) =>
        new(name, source, columns, maxRows, chunks);

    public string Name { get; }
    public string Source { get; }
    public ColumnDef[] Columns { get; }
    public TableSymbol Type { get; }

    /// <summary>Statistics of the most recent enumeration.</summary>
    public SourceStats Stats { get; private set; }

    public SourceTable Rename(string name) => new(name, Source, Columns, _maxRows, _chunks);

    /// <summary>Enumerates typed column chunks with limits applied, updating <see cref="Stats"/>.</summary>
    public IEnumerable<Column[]> Chunks()
    {
        if (_cache is { } cached)
        {
            Stats = _cacheStats!;
            foreach (var chunk in cached) yield return chunk;
            yield break;
        }

        var stats = new SourceStats();
        Stats = stats;
        List<Column[]>? collected = [];
        long cells = 0;
        IEnumerator<Column[]>? chunks = null;
        try
        {
            while (true)
            {
                bool moved;
                try
                {
                    chunks ??= _chunks(stats).GetEnumerator();
                    moved = chunks.MoveNext();
                }
                catch (Exception ex) when (ex is not (SourceException or OperationCanceledException))
                {
                    throw new SourceException(Name, ex);
                }
                if (!moved) break;

                var chunk = chunks.Current;
                var count = chunk[0].RowCount;
                if (count == 0) continue;
                var room = _maxRows - stats.RowsRead;
                if (count > room)
                {
                    stats.TruncatedReason ??= $"row limit {_maxRows:N0} reached";
                    if (room == 0) break;
                    chunk = Array.ConvertAll(chunk, c => c.Slice(0, (int)room));
                    count = (int)room;
                }
                stats.RowsRead += count;
                if (collected != null)
                {
                    cells += (long)count * chunk.Length;
                    if (cells <= CacheCellBudget) collected.Add(chunk);
                    else collected = null;
                }
                yield return chunk;
                if (stats.TruncatedReason != null) break;
            }
            stats.EndOfInput = stats.TruncatedReason == null;
            if (collected != null)
            {
                _cache = collected;
                _cacheStats = stats;
            }
        }
        finally
        {
            chunks?.Dispose();
        }
    }

    /// <summary>Enumerates rows as boxed values (for profiling, snapshots and tests; queries use chunks).</summary>
    public IEnumerable<object?[]> Rows()
    {
        foreach (var chunk in Chunks())
        {
            var count = chunk[0].RowCount;
            for (var row = 0; row < count; row++)
            {
                var values = new object?[chunk.Length];
                for (var j = 0; j < chunk.Length; j++) values[j] = chunk[j].RawData.GetValue(row);
                yield return values;
            }
        }
    }

    public IEnumerable<ITableChunk> GetData()
    {
        foreach (var columns in Chunks()) yield return new TableChunk(this, columns);
    }

    public async IAsyncEnumerable<ITableChunk> GetDataAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellation = default)
    {
        foreach (var chunk in GetData())
        {
            cancellation.ThrowIfCancellationRequested();
            yield return chunk;
        }
        await Task.CompletedTask;
    }

    private static IEnumerable<Column[]> FromRows(ColumnDef[] columns, IEnumerable<object?[]> rows)
    {
        var writer = new ChunkWriter(columns);
        foreach (var row in rows)
        {
            for (var j = 0; j < columns.Length; j++) writer.Set(j, row[j]);
            writer.EndRow();
            if (writer.IsFull) yield return writer.Flush();
        }
        if (writer.Count > 0) yield return writer.Flush();
    }

    /// <summary>Wraps materialized rows (e.g. a live collection) so repeated enumeration sees the same data.</summary>
    public static Func<SourceStats, IEnumerable<object?[]>> Cached(Func<SourceStats, List<object?[]>> collect)
    {
        List<object?[]>? rows = null;
        Dictionary<string, object?>? metadata = null;
        List<string>? warnings = null;
        return stats =>
        {
            if (rows == null)
            {
                rows = collect(stats);
                metadata = new(stats.Metadata);
                warnings = [.. stats.Warnings];
            }
            else
            {
                foreach (var (k, v) in metadata!) stats.Metadata[k] = v;
                stats.Warnings.AddRange(warnings!);
            }
            return rows;
        };
    }
}
