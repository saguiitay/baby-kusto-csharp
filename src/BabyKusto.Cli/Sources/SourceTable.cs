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
/// A streaming <see cref="ITableSource"/> fed by a row producer. Values must already be the CLR type
/// of their column (string, long?, double?, bool?, DateTime?, JsonNode?). Rows are pulled lazily in
/// chunks, so filters, aggregations and take work over inputs much larger than memory.
/// </summary>
internal sealed class SourceTable : ITableSource
{
    public const int ChunkSize = 4096;

    private readonly Func<SourceStats, IEnumerable<object?[]>> _rows;
    private readonly long _maxRows;

    public SourceTable(string name, string source, ColumnDef[] columns, Func<SourceStats, IEnumerable<object?[]>> rows, long maxRows)
    {
        if (columns.Length is 0 or > 64) throw new ArgumentException("A table needs 1-64 columns.");
        Name = name;
        Source = source;
        Columns = columns;
        _rows = rows;
        _maxRows = maxRows;
        Type = new TableSymbol(name, columns.Select(c => new ColumnSymbol(c.name, c.Symbol)));
        Stats = new SourceStats();
    }

    public string Name { get; }
    public string Source { get; }
    public ColumnDef[] Columns { get; }
    public TableSymbol Type { get; }

    /// <summary>Statistics of the most recent enumeration.</summary>
    public SourceStats Stats { get; private set; }

    public SourceTable Rename(string name) => new(name, Source, Columns, _rows, _maxRows);

    /// <summary>Enumerates rows with limits applied, updating <see cref="Stats"/>.</summary>
    public IEnumerable<object?[]> Rows()
    {
        var stats = new SourceStats();
        Stats = stats;
        IEnumerator<object?[]>? rows = null;
        try
        {
            while (true)
            {
                bool moved;
                try
                {
                    rows ??= _rows(stats).GetEnumerator();
                    moved = rows.MoveNext();
                }
                catch (Exception ex) when (ex is not (SourceException or OperationCanceledException))
                {
                    throw new SourceException(Name, ex);
                }
                if (!moved) break;
                if (stats.RowsRead == _maxRows)
                {
                    stats.TruncatedReason ??= $"row limit {_maxRows:N0} reached";
                    yield break;
                }
                stats.RowsRead++;
                yield return rows.Current;
            }
            stats.EndOfInput = stats.TruncatedReason == null;
        }
        finally
        {
            rows?.Dispose();
        }
    }

    public IEnumerable<ITableChunk> GetData()
    {
        var buffer = new List<object?[]>(ChunkSize);
        foreach (var row in Rows())
        {
            buffer.Add(row);
            if (buffer.Count == ChunkSize)
            {
                yield return ToChunk(buffer);
                buffer.Clear();
            }
        }
        if (buffer.Count > 0) yield return ToChunk(buffer);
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

    private TableChunk ToChunk(List<object?[]> rows)
    {
        var columns = new Column[Columns.Length];
        for (var j = 0; j < Columns.Length; j++)
        {
            var symbol = Columns[j].Symbol;
            columns[j] = Columns[j].type switch
            {
                "string" => Column.Create(symbol, rows.Select(r => r[j] as string ?? "").ToArray()),
                "long" => Column.Create(symbol, rows.Select(r => (long?)r[j]).ToArray()),
                "real" => Column.Create(symbol, rows.Select(r => (double?)r[j]).ToArray()),
                "bool" => Column.Create(symbol, rows.Select(r => (bool?)r[j]).ToArray()),
                "datetime" => Column.Create(symbol, rows.Select(r => (DateTime?)r[j]).ToArray()),
                "dynamic" => Column.Create(symbol, rows.Select(r => (JsonNode?)r[j]).ToArray()),
                _ => throw new InvalidOperationException()
            };
        }
        return new TableChunk(this, columns);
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
