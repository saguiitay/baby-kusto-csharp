// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using BabyKusto.Core.Util;
using Kusto.Language.Symbols;
using Microsoft.Extensions.Internal;

namespace BabyKusto.Core
{
    public abstract class Column
    {
        public Column(TypeSymbol type)
        {
            Type = type ?? throw new ArgumentNullException(nameof(type));
        }

        public TypeSymbol Type { get; }
        public abstract int RowCount { get; }
        public abstract Array RawData { get; }

        public abstract Column Slice(int start, int end);
        public abstract void ForEach(Action<object?> action);
        internal abstract ColumnBuilder CreateBuilder();
        internal abstract KeyEncoder CreateKeyEncoder();
        internal abstract GroupBuffer CreateGroupBuffer();

        /// <summary>Returns the rows where <paramref name="mask"/> is true; <paramref name="selected"/> is their count.</summary>
        internal abstract Column Where(ReadOnlySpan<bool?> mask, int selected);

        internal abstract bool IsNull(int index);

        /// <summary>Appends the value at <paramref name="index"/> to a builder of this column's type, without boxing.</summary>
        internal abstract void AppendTo(ColumnBuilder builder, int index);

        /// <summary>Returns a value as an object (boxing value types). Prefer typed access in hot paths.</summary>
        public abstract object? GetValue(int index);

        /// <summary>
        /// Builds a column from rows of <paramref name="parts"/> (columns of this column's type): row i is
        /// <c>parts[partIndexes[i]]</c> at <c>rowIndexes[i]</c>, or null when <c>partIndexes[i]</c> is negative.
        /// </summary>
        internal abstract Column GatherFrom(IReadOnlyList<Column> parts, ReadOnlySpan<int> partIndexes, ReadOnlySpan<int> rowIndexes);

        /// <summary>Returns the rows at <paramref name="indexes"/>, in that order.</summary>
        internal abstract Column Gather(ReadOnlySpan<int> indexes);

        public static Column<T> Create<T>(TypeSymbol type, T[] data)
        {
            return new Column<T>(type, data);
        }
    }

    public class Column<T> : Column
    {
        private readonly T?[] _data;

        public Column(TypeSymbol type, T?[] data)
            : base(type)
        {
            ValidateTypes(type, typeof(T));
            _data = data ?? throw new ArgumentNullException(nameof(data));
        }

        private static void ValidateTypes(TypeSymbol typeSymbol, Type type)
        {
            bool valid = false;
            if (typeSymbol == ScalarTypes.Int)
            {
                valid = type == typeof(int?);
            }
            else if (typeSymbol == ScalarTypes.Long)
            {
                valid = type == typeof(long?);
            }
            else if (typeSymbol == ScalarTypes.Real)
            {
                valid = type == typeof(double?);
            }
            else if (typeSymbol == ScalarTypes.Bool)
            {
                valid = type == typeof(bool?);
            }
            else if (typeSymbol == ScalarTypes.String)
            {
                valid = type == typeof(string);
            }
            else if (typeSymbol == ScalarTypes.DateTime)
            {
                valid = type == typeof(DateTime?);
            }
            else if (typeSymbol == ScalarTypes.TimeSpan)
            {
                valid = type == typeof(TimeSpan?);
            }
            else if (typeSymbol == ScalarTypes.Dynamic)
            {
                valid = type == typeof(JsonNode);
            }

            if (!valid)
            {
                throw new InvalidOperationException($"Invalid column type {TypeNameHelper.GetTypeDisplayName(type)} for type symbol {SchemaDisplay.GetText(typeSymbol)}. Types must be nullable.");
            }
        }

        public override int RowCount => _data.Length;
        public override Array RawData => _data;

        /// <summary>The typed backing array; callers must not modify it.</summary>
        internal T?[] Data => _data;

        /// <summary>Read-only, zero-copy view of the values.</summary>
        public ReadOnlySpan<T?> Span => _data;

        public T? this[int index]
        {
            get => _data[index];
            set => _data[index] = value;
        }

        public override Column Slice(int start, int length)
        {
            var slicedData = new T[length];
            Array.Copy(_data, start, slicedData, 0, length);
            return Column.Create(Type, slicedData);
        }

        public override void ForEach(Action<object?> action)
        {
            foreach (var item in _data)
            {
                action(item);
            }
        }

        internal override ColumnBuilder CreateBuilder()
        {
            return new ColumnBuilder<T>(Type);
        }

        internal override KeyEncoder CreateKeyEncoder()
        {
            if (typeof(T) == typeof(string))
            {
                return new StringKeyEncoder();
            }
            if (typeof(T) == typeof(JsonNode))
            {
                return new DynamicKeyEncoder();
            }
            return new KeyEncoder<T>();
        }

        internal override GroupBuffer CreateGroupBuffer()
        {
            return new GroupBuffer<T>(Type);
        }

        internal override Column Where(ReadOnlySpan<bool?> mask, int selected)
        {
            if (selected == _data.Length)
            {
                return this;
            }

            var result = new T?[selected];
            int k = 0;
            for (int i = 0; i < mask.Length; i++)
            {
                if (mask[i] == true)
                {
                    result[k++] = _data[i];
                }
            }
            return new Column<T>(Type, result);
        }

        internal override bool IsNull(int index) => _data[index] is null;

        internal override void AppendTo(ColumnBuilder builder, int index) => ((ColumnBuilder<T>)builder).Add(_data[index]!);

        public override object? GetValue(int index) => _data[index];

        internal override Column GatherFrom(IReadOnlyList<Column> parts, ReadOnlySpan<int> partIndexes, ReadOnlySpan<int> rowIndexes)
        {
            var sources = new T?[parts.Count][];
            for (int p = 0; p < sources.Length; p++)
            {
                sources[p] = ((Column<T>)parts[p])._data;
            }

            var result = new T?[rowIndexes.Length];
            for (int i = 0; i < result.Length; i++)
            {
                var part = partIndexes[i];
                result[i] = part < 0 ? default : sources[part][rowIndexes[i]];
            }
            return new Column<T>(Type, result);
        }
        internal override Column Gather(ReadOnlySpan<int> indexes)
        {
            var result = new T?[indexes.Length];
            for (int i = 0; i < indexes.Length; i++)
            {
                result[i] = _data[indexes[i]];
            }
            return new Column<T>(Type, result);
        }
    }
}
