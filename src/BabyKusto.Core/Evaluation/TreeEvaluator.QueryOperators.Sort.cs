// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using BabyKusto.Core.Evaluation.BuiltIns;
using BabyKusto.Core.InternalRepresentation;
using BabyKusto.Core.Util;
using Kusto.Language.Symbols;

namespace BabyKusto.Core.Evaluation
{
    internal partial class TreeEvaluator
    {
        public override EvaluationResult? VisitSortOperator(IRSortOperatorNode node, EvaluationContext context)
        {
            Debug.Assert(context.Left != null);
            var sortColumns = new SortKey[node.Expressions.ChildCount];
            for (int i = 0; i < node.Expressions.ChildCount; i++)
            {
                sortColumns[i] = new SortKey(node.Expressions.GetTypedChild(i));
            }

            var result = new SortResultTable(this, context, context.Left.Value, sortColumns);
            return new TabularResult(result, context.Left.VisualizationState);
        }

        private class SortResultTable : ITableSource
        {
            private readonly ITableSource _input;
            private readonly SortKey[] _sortColumns;
            private readonly TreeEvaluator _evaluator;
            private readonly EvaluationContext _context;

            public SortResultTable(TreeEvaluator evaluator, EvaluationContext context, ITableSource input, SortKey[] sortColumns)
            {
                _input = input;
                _sortColumns = sortColumns;
                _evaluator = evaluator ?? throw new ArgumentNullException(nameof(evaluator));
                _context = context ?? throw new ArgumentNullException(nameof(context));
            }

            public TableSymbol Type => _input.Type;

            public IEnumerable<ITableChunk> GetData()
            {
                var parts = new List<Column>[_input.Type.Columns.Count];
                for (int i = 0; i < parts.Length; i++)
                {
                    parts[i] = new List<Column>();
                }

                var sortKeys = new List<Column[]>();

                foreach (var chunk in _input.GetData())
                {
                    if (chunk.RowCount == 0)
                    {
                        continue;
                    }

                    for (int i = 0; i < parts.Length; i++)
                    {
                        parts[i].Add(chunk.Columns[i]);
                    }

                    var chunkContext = _context with { Chunk = chunk };
                    var keys = new Column[_sortColumns.Length];
                    for (int i = 0; i < _sortColumns.Length; i++)
                    {
                        var sortExpressionResult = _sortColumns[i].Expression.Accept(_evaluator, chunkContext);
                        Debug.Assert(sortExpressionResult != null);
                        keys[i] = ((ColumnarResult)sortExpressionResult).Column;
                    }
                    sortKeys.Add(keys);
                }

                int rowCount = parts.Length == 0 ? 0 : parts[0].Sum(c => c.RowCount);
                var resultColumns = new Column[parts.Length];
                if (rowCount == 0)
                {
                    for (int i = 0; i < resultColumns.Length; i++)
                    {
                        resultColumns[i] = ColumnHelpers.CreateBuilder(_input.Type.Columns[i].Type).ToColumn();
                    }

                    yield return new TableChunk(this, resultColumns);
                    yield break;
                }

                var pooled = ArrayPool<(int Part, int Row)>.Shared.Rent(rowCount);
                var pooledParts = ArrayPool<int>.Shared.Rent(rowCount);
                var pooledRows = ArrayPool<int>.Shared.Rent(rowCount);
                try
                {
                    var sortedIndexes = pooled.AsSpan(0, rowCount);
                    int next = 0;
                    for (int p = 0; p < parts[0].Count; p++)
                    {
                        for (int r = 0; r < parts[0][p].RowCount; r++) sortedIndexes[next++] = (p, r);
                    }

                    // Ties keep input order (Array.Sort alone isn't stable).
                    sortedIndexes.Sort((a, b) =>
                    {
                        int result = SortKey.Compare(_sortColumns, sortKeys[a.Part], a.Row, sortKeys[b.Part], b.Row);
                        return result != 0 ? result : a.CompareTo(b);
                    });

                    var partIndexes = pooledParts.AsSpan(0, rowCount);
                    var rowIndexes = pooledRows.AsSpan(0, rowCount);
                    for (int i = 0; i < rowCount; i++)
                    {
                        (partIndexes[i], rowIndexes[i]) = sortedIndexes[i];
                    }

                    for (int i = 0; i < resultColumns.Length; i++)
                    {
                        resultColumns[i] = parts[i][0].GatherFrom(parts[i], partIndexes, rowIndexes);
                    }
                }
                finally
                {
                    ArrayPool<(int, int)>.Shared.Return(pooled);
                    ArrayPool<int>.Shared.Return(pooledParts);
                    ArrayPool<int>.Shared.Return(pooledRows);
                }

                yield return new TableChunk(this, resultColumns);
            }

            public IAsyncEnumerable<ITableChunk> GetDataAsync(CancellationToken cancellation = default)
            {
                throw new NotImplementedException();
            }
        }
    }
}
