// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using BabyKusto.Core.InternalRepresentation;
using Kusto.Language.Symbols;

namespace BabyKusto.Core.Evaluation.BuiltIns.Impl
{
    internal sealed class ArgExtremum(IRExpressionNode key, bool maximum, TypeSymbol resultType) : IAggregateImpl
    {
        private readonly SortKey _order = new(new IROrderedExpressionNode(key,
            maximum ? SortDirections.Desc : SortDirections.Asc, NullsDirections.Last, key.ResultType));

        internal sealed record SelectedRow(ColumnarResult[] Values, int Index);

        public ScalarResult Invoke(ITableChunk chunk, ColumnarResult[] arguments)
        {
            var column = arguments[0].Column;
            int row = _order.BestRow(column);
            return new ScalarResult(resultType, resultType is TupleSymbol
                ? new SelectedRow(arguments, row)
                : row < 0 ? null : column.GetValue(row));
        }
    }
}
