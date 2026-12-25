// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Buffers;
using System.Collections;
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
            var sortColumns = new (IRExpressionNode Expression, IComparer Comparer)[node.Expressions.ChildCount];
            for (int i = 0; i < node.Expressions.ChildCount; i++)
            {
                var orderedExpression = node.Expressions.GetTypedChild(i);
                sortColumns[i] = (orderedExpression.Expression, BuiltInComparers.GetComparer(orderedExpression.SortDirection, orderedExpression.NullsDirection, orderedExpression.Expression.ResultType));
            }

            var result = new SortResultTable(this, context, context.Left.Value, sortColumns);
            return new TabularResult(result, context.Left.VisualizationState);
        }

        private class SortResultTable : ITableSource
        {
            private readonly ITableSource _input;
            private readonly (IRExpressionNode Expression, IComparer Comparer)[] _sortColumns;
            private readonly TreeEvaluator _evaluator;
            private readonly EvaluationContext _context;

            public SortResultTable(TreeEvaluator evaluator, EvaluationContext context, ITableSource input, (IRExpressionNode Expression, IComparer Comparer)[] sortColumns)
            {
                _input = input;
                _sortColumns = sortColumns;
                _evaluator = evaluator ?? throw new ArgumentNullException(nameof(evaluator));
                _context = context ?? throw new ArgumentNullException(nameof(context));
            }

            public TableSymbol Type => _input.Type;

            public IEnumerable<ITableChunk> GetData()
            {
                // Input columns stay typed (concatenated, then gathered in sorted order); only sort keys are boxed for the comparers.
                var parts = new List<Column>[_input.Type.Columns.Count];
                for (int i = 0; i < parts.Length; i++)
                {
                    parts[i] = new List<Column>();
                }

                var sortKeys = new List<object?>[_sortColumns.Length];
                for (int i = 0; i < _sortColumns.Length; i++)
                {
                    sortKeys[i] = new List<object?>();
                }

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
                    for (int i = 0; i < _sortColumns.Length; i++)
                    {
                        var sortExpressionResult = _sortColumns[i].Expression.Accept(_evaluator, chunkContext);
                        Debug.Assert(sortExpressionResult != null);
                        var sortedChunkColumn = ((ColumnarResult)sortExpressionResult).Column;
                        var keys = sortKeys[i];
                        keys.EnsureCapacity(keys.Count + sortedChunkColumn.RowCount);
                        for (int j = 0; j < sortedChunkColumn.RowCount; j++)
                        {
                            keys.Add(sortedChunkColumn.GetValue(j));
                        }
                    }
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

                var pooled = ArrayPool<int>.Shared.Rent(rowCount);
                var pooledParts = ArrayPool<int>.Shared.Rent(rowCount);
                var pooledRows = ArrayPool<int>.Shared.Rent(rowCount);
                try
                {
                    var sortedIndexes = pooled.AsSpan(0, rowCount);
                    for (int i = 0; i < sortedIndexes.Length; i++)
                    {
                        sortedIndexes[i] = i;
                    }

                    // Ties keep input order (Array.Sort alone isn't stable).
                    sortedIndexes.Sort((a, b) =>
                    {
                        for (int i = 0; i < _sortColumns.Length; i++)
                        {
                            var keys = sortKeys[i];
                            int result = _sortColumns[i].Comparer.Compare(keys[a], keys[b]);
                            if (result != 0)
                            {
                                return result;
                            }
                        }

                        return a.CompareTo(b);
                    });

                    // Map global row numbers to (chunk, row) once; every column gathers with the same map.
                    var chunkStarts = new int[parts[0].Count];
                    for (int p = 1; p < chunkStarts.Length; p++)
                    {
                        chunkStarts[p] = chunkStarts[p - 1] + parts[0][p - 1].RowCount;
                    }

                    var partIndexes = pooledParts.AsSpan(0, rowCount);
                    var rowIndexes = pooledRows.AsSpan(0, rowCount);
                    for (int i = 0; i < rowCount; i++)
                    {
                        var global = sortedIndexes[i];
                        var part = Array.BinarySearch(chunkStarts, global);
                        if (part < 0)
                        {
                            part = ~part - 1;
                        }
                        partIndexes[i] = part;
                        rowIndexes[i] = global - chunkStarts[part];
                    }

                    for (int i = 0; i < resultColumns.Length; i++)
                    {
                        resultColumns[i] = parts[i][0].GatherFrom(parts[i], partIndexes, rowIndexes);
                    }
                }
                finally
                {
                    ArrayPool<int>.Shared.Return(pooled);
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
