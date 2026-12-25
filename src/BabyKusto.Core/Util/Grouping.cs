// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Kusto.Language.Symbols;

namespace BabyKusto.Core.Util
{
    /// <summary>
    /// Maps a key column's values to dense integer codes in first-seen order, without boxing. Nulls get
    /// their own code; null strings group with empty strings and dynamic values group by their JSON text.
    /// </summary>
    internal abstract class KeyEncoder
    {
        public abstract int Count { get; }

        /// <summary>Writes the code of each of the column's values into <paramref name="codes"/>.</summary>
        public abstract void Encode(Column column, Span<int> codes);

        /// <summary>The first value seen for a code.</summary>
        public abstract object? GetValue(int code);
    }

#pragma warning disable CS8714 // Nullable value-type keys are fine: nulls never reach the dictionary.
    internal sealed class KeyEncoder<T> : KeyEncoder
    {
        private readonly Dictionary<T, int> _codes = new();
        private readonly List<T?> _values = new();
        private int _nullCode = -1;

        public override int Count => _values.Count;

        public override void Encode(Column column, Span<int> codes)
        {
            var data = ((Column<T>)column).Data;
            for (int i = 0; i < codes.Length; i++)
            {
                var value = data[i];
                if (value is null)
                {
                    if (_nullCode < 0)
                    {
                        _nullCode = _values.Count;
                        _values.Add(value);
                    }
                    codes[i] = _nullCode;
                    continue;
                }

                ref var code = ref CollectionsMarshal.GetValueRefOrAddDefault(_codes, value, out var exists);
                if (!exists)
                {
                    code = _values.Count;
                    _values.Add(value);
                }
                codes[i] = code;
            }
        }

        public override object? GetValue(int code) => _values[code];
    }
#pragma warning restore CS8714

    internal sealed class StringKeyEncoder : KeyEncoder
    {
        private readonly Dictionary<string, int> _codes = new(StringComparer.Ordinal);
        private readonly List<string> _values = new();

        public override int Count => _values.Count;

        public override void Encode(Column column, Span<int> codes)
        {
            var data = ((Column<string>)column).Data;
            for (int i = 0; i < codes.Length; i++)
            {
                var value = data[i] ?? string.Empty;
                ref var code = ref CollectionsMarshal.GetValueRefOrAddDefault(_codes, value, out var exists);
                if (!exists)
                {
                    code = _values.Count;
                    _values.Add(value);
                }
                codes[i] = code;
            }
        }

        public override object? GetValue(int code) => _values[code];
    }

    internal sealed class DynamicKeyEncoder : KeyEncoder
    {
        private readonly Dictionary<string, int> _codes = new(StringComparer.Ordinal);
        private readonly List<JsonNode?> _values = new();
        private int _nullCode = -1;

        public override int Count => _values.Count;

        public override void Encode(Column column, Span<int> codes)
        {
            var data = ((Column<JsonNode>)column).Data;
            for (int i = 0; i < codes.Length; i++)
            {
                var value = data[i];
                if (value is null)
                {
                    if (_nullCode < 0)
                    {
                        _nullCode = _values.Count;
                        _values.Add(null);
                    }
                    codes[i] = _nullCode;
                    continue;
                }

                ref var code = ref CollectionsMarshal.GetValueRefOrAddDefault(_codes, value.ToJsonString(), out var exists);
                if (!exists)
                {
                    code = _values.Count;
                    _values.Add(value);
                }
                codes[i] = code;
            }
        }

        public override object? GetValue(int code) => _values[code];
    }

    /// <summary>Collects one column's values per group, typed, so each group can be evaluated as its own chunk.</summary>
    internal abstract class GroupBuffer
    {
        public abstract void Append(Column column, ReadOnlySpan<int> groups);
        public abstract Column ToColumn(int group);
    }

    internal sealed class GroupBuffer<T> : GroupBuffer
    {
        private readonly TypeSymbol _type;
        private readonly List<List<T?>> _groups = new();

        public GroupBuffer(TypeSymbol type)
        {
            _type = type;
        }

        public override void Append(Column column, ReadOnlySpan<int> groups)
        {
            var data = ((Column<T>)column).Data;
            for (int i = 0; i < groups.Length; i++)
            {
                var group = groups[i];
                while (_groups.Count <= group)
                {
                    _groups.Add(new List<T?>());
                }
                _groups[group].Add(data[i]);
            }
        }

        public override Column ToColumn(int group) =>
            Column.Create(_type, group < _groups.Count ? _groups[group].ToArray() : Array.Empty<T?>());
    }

    /// <summary>
    /// Stands in for a column an expression never reads (e.g. columns unused by a summarize's aggregates),
    /// so per-group chunks don't copy data nobody looks at. Only its type and row count are meaningful.
    /// </summary>
    internal sealed class PlaceholderColumn : Column
    {
        private readonly int _rowCount;

        public PlaceholderColumn(TypeSymbol type, int rowCount)
            : base(type)
        {
            _rowCount = rowCount;
        }

        public override int RowCount => _rowCount;
        public override Array RawData => throw new InvalidOperationException("Placeholder column data was read; the referenced-column analysis missed a reference.");
        public override Column Slice(int start, int length) => new PlaceholderColumn(Type, length);
        public override void ForEach(Action<object?> action) => throw new InvalidOperationException("Placeholder column data was read.");
        internal override ColumnBuilder CreateBuilder() => throw new InvalidOperationException("Placeholder column data was read.");
        internal override KeyEncoder CreateKeyEncoder() => throw new InvalidOperationException("Placeholder column data was read.");
        internal override GroupBuffer CreateGroupBuffer() => throw new InvalidOperationException("Placeholder column data was read.");
        internal override Column Where(ReadOnlySpan<bool?> mask, int selected) => new PlaceholderColumn(Type, selected);
        internal override bool IsNull(int index) => throw new InvalidOperationException("Placeholder column data was read.");
        internal override void AppendTo(ColumnBuilder builder, int index) => throw new InvalidOperationException("Placeholder column data was read.");
        public override object? GetValue(int index) => throw new InvalidOperationException("Placeholder column data was read.");
        internal override Column GatherFrom(IReadOnlyList<Column> parts, ReadOnlySpan<int> partIndexes, ReadOnlySpan<int> rowIndexes) => throw new InvalidOperationException("Placeholder column data was read.");
        internal override Column Gather(ReadOnlySpan<int> indexes) => throw new InvalidOperationException("Placeholder column data was read.");
    }

    /// <summary>
    /// Structural equality for join keys: values compare by type equality, empty strings equal null, and
    /// dynamic values compare by JSON text.
    /// </summary>
    internal sealed class JoinKeyComparer : IEqualityComparer<object?[]>
    {
        public static readonly JoinKeyComparer Instance = new();

        public bool Equals(object?[]? x, object?[]? y)
        {
            if (ReferenceEquals(x, y))
            {
                return true;
            }
            if (x is null || y is null || x.Length != y.Length)
            {
                return false;
            }
            for (int i = 0; i < x.Length; i++)
            {
                var a = Normalize(x[i]);
                var b = Normalize(y[i]);
                if (a is JsonNode na && b is JsonNode nb)
                {
                    if (!string.Equals(na.ToJsonString(), nb.ToJsonString(), StringComparison.Ordinal))
                    {
                        return false;
                    }
                }
                else if (!Equals(a, b))
                {
                    return false;
                }
            }
            return true;
        }

        public int GetHashCode(object?[] values)
        {
            var hash = new HashCode();
            foreach (var value in values)
            {
                hash.Add(Normalize(value) switch
                {
                    null => 0,
                    JsonNode node => StringComparer.Ordinal.GetHashCode(node.ToJsonString()),
                    var other => other.GetHashCode(),
                });
            }
            return hash.ToHashCode();
        }

        private static object? Normalize(object? value) => value is string { Length: 0 } ? null : value;
    }
}