// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Text.Json.Nodes;
using BabyKusto.Core;

namespace BabyKusto.Cli.Sources;

internal enum ColumnKind : byte { String, Long, Real, Bool, DateTime, Dynamic }

/// <summary>
/// Accumulates rows straight into typed column arrays, so sources never box values. Call the typed
/// setters for the current row, <see cref="EndRow"/>, and <see cref="Flush"/> once <see cref="IsFull"/>.
/// Unset cells are null (empty for strings).
/// </summary>
internal sealed class ChunkWriter
{
    private readonly ColumnDef[] _defs;
    private readonly int _capacity;
    private readonly string?[]?[] _strings;
    private readonly long?[]?[] _longs;
    private readonly double?[]?[] _reals;
    private readonly bool?[]?[] _bools;
    private readonly DateTime?[]?[] _dates;
    private readonly JsonNode?[]?[] _dynamics;
    private readonly int[]?[] _stringIds;

    /// <param name="trackStringIds">
    /// Also keep a caller-supplied id per string cell (see <see cref="SetString(int, string, int)"/>), read
    /// back with <see cref="StringIds"/> after <see cref="Flush"/>.
    /// </param>
    public ChunkWriter(ColumnDef[] defs, int capacity = SourceTable.ChunkSize, bool trackStringIds = false)
    {
        _defs = defs;
        _capacity = capacity;
        Kinds = [.. defs.Select(d => d.Kind)];
        var n = defs.Length;
        _strings = new string?[]?[n];
        _longs = new long?[]?[n];
        _reals = new double?[]?[n];
        _bools = new bool?[]?[n];
        _dates = new DateTime?[]?[n];
        _dynamics = new JsonNode?[]?[n];
        _stringIds = new int[]?[n];
        if (trackStringIds)
            for (var i = 0; i < n; i++)
                if (Kinds[i] == ColumnKind.String) _stringIds[i] = new int[capacity];
        Allocate();
    }

    public ColumnKind[] Kinds { get; }
    public int Count { get; private set; }
    public bool IsFull => Count == _capacity;

    public void SetString(int column, string? value) => _strings[column]![Count] = value;

    public void SetString(int column, string value, int id)
    {
        _strings[column]![Count] = value;
        _stringIds[column]![Count] = id;
    }

    /// <summary>The ids of the last flushed chunk's string column (unset cells are 0). Valid until <see cref="ClearStringIds"/>.</summary>
    public Span<int> StringIds(int column, int count) => _stringIds[column].AsSpan(0, count);

    public void ClearStringIds()
    {
        foreach (var ids in _stringIds) ids?.AsSpan().Clear();
    }
    public void SetLong(int column, long? value) => _longs[column]![Count] = value;
    public void SetReal(int column, double? value) => _reals[column]![Count] = value;
    public void SetBool(int column, bool? value) => _bools[column]![Count] = value;
    public void SetDateTime(int column, DateTime? value) => _dates[column]![Count] = value;
    public void SetDynamic(int column, JsonNode? value) => _dynamics[column]![Count] = value;

    /// <summary>Sets a value that is already the column's CLR type (the boxed row path).</summary>
    public void Set(int column, object? value)
    {
        switch (Kinds[column])
        {
            case ColumnKind.String: SetString(column, (string?)value); break;
            case ColumnKind.Long: SetLong(column, (long?)value); break;
            case ColumnKind.Real: SetReal(column, (double?)value); break;
            case ColumnKind.Bool: SetBool(column, (bool?)value); break;
            case ColumnKind.DateTime: SetDateTime(column, (DateTime?)value); break;
            default: SetDynamic(column, (JsonNode?)value); break;
        }
    }

    public void EndRow() => Count++;

    /// <summary>Returns the buffered rows as columns and starts a new chunk.</summary>
    public Column[] Flush()
    {
        var columns = new Column[_defs.Length];
        for (var i = 0; i < columns.Length; i++)
        {
            var symbol = _defs[i].Symbol;
            columns[i] = Kinds[i] switch
            {
                ColumnKind.String => Column.Create(symbol, FillEmpty(Trim(_strings[i]!))),
                ColumnKind.Long => Column.Create(symbol, Trim(_longs[i]!)),
                ColumnKind.Real => Column.Create(symbol, Trim(_reals[i]!)),
                ColumnKind.Bool => Column.Create(symbol, Trim(_bools[i]!)),
                ColumnKind.DateTime => Column.Create(symbol, Trim(_dates[i]!)),
                _ => Column.Create(symbol, Trim(_dynamics[i]!)),
            };
        }
        Count = 0;
        Allocate();
        return columns;
    }

    private T[] Trim<T>(T[] data) => Count == data.Length ? data : data.AsSpan(0, Count).ToArray();

    private static string[] FillEmpty(string?[] data)
    {
        for (var i = 0; i < data.Length; i++) data[i] ??= "";
        return data!;
    }

    private void Allocate()
    {
        for (var i = 0; i < _defs.Length; i++)
        {
            switch (Kinds[i])
            {
                case ColumnKind.String: _strings[i] = new string?[_capacity]; break;
                case ColumnKind.Long: _longs[i] = new long?[_capacity]; break;
                case ColumnKind.Real: _reals[i] = new double?[_capacity]; break;
                case ColumnKind.Bool: _bools[i] = new bool?[_capacity]; break;
                case ColumnKind.DateTime: _dates[i] = new DateTime?[_capacity]; break;
                default: _dynamics[i] = new JsonNode?[_capacity]; break;
            }
        }
    }
}
