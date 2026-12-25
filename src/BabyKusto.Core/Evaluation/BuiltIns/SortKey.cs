// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using BabyKusto.Core.InternalRepresentation;
using Kusto.Language.Symbols;

namespace BabyKusto.Core.Evaluation.BuiltIns
{
    internal sealed class SortKey
    {
        private delegate int CompareRows(Column left, int a, Column right, int b);
        private readonly CompareRows _compare;

        public SortKey(IROrderedExpressionNode order)
        {
            Expression = order.Expression;
            var type = Expression.ResultType;
            if (order.SortDirection is not (SortDirections.Asc or SortDirections.Desc))
                throw new InvalidOperationException($"Comparer not implemented for {SchemaDisplay.GetText(type)} {order.SortDirection} nulls {order.NullsDirection}");
            var ascending = order.SortDirection == SortDirections.Asc;
            var nullOrder = order.NullsDirection == NullsDirections.First ? -1 : 1;

            CompareRows Typed<T>(IComparer<T> comparer) => (left, a, right, b) =>
            {
                var x = ((Column<T>)left)[a];
                var y = ((Column<T>)right)[b];
                if (x is null) return y is null ? 0 : nullOrder;
                if (y is null) return -nullOrder;
                return ascending ? comparer.Compare(x, y) : comparer.Compare(y, x);
            };

            if (type == ScalarTypes.Int) _compare = Typed(Comparer<int?>.Default);
            else if (type == ScalarTypes.Long) _compare = Typed(Comparer<long?>.Default);
            else if (type == ScalarTypes.Real) _compare = Typed(Comparer<double?>.Default);
            else if (type == ScalarTypes.Bool) _compare = Typed(Comparer<bool?>.Default);
            else if (type == ScalarTypes.DateTime) _compare = Typed(Comparer<DateTime?>.Default);
            else if (type == ScalarTypes.TimeSpan) _compare = Typed(Comparer<TimeSpan?>.Default);
            else if (type == ScalarTypes.String) _compare = Typed<string>(StringComparer.Ordinal);
            else throw new InvalidOperationException($"Comparer not implemented for {SchemaDisplay.GetText(type)} {order.SortDirection} nulls {order.NullsDirection}");
        }

        public IRExpressionNode Expression { get; }

        public int BestRow(Column column)
        {
            int best = 0;
            for (int i = 1; i < column.RowCount; i++)
            {
                if (_compare(column, i, column, best) < 0) best = i;
            }
            return column.RowCount == 0 ? -1 : best;
        }

        public static int Compare(SortKey[] keys, Column[] left, int a, Column[] right, int b)
        {
            for (int i = 0; i < keys.Length; i++)
            {
                int comparison = keys[i]._compare(left[i], a, right[i], b);
                if (comparison != 0) return comparison;
            }
            return 0;
        }
    }
}
