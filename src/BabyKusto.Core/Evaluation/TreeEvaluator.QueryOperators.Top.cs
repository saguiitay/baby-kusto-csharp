// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using BabyKusto.Core.Evaluation.BuiltIns;
using BabyKusto.Core.InternalRepresentation;
using BabyKusto.Core.Util;
using Kusto.Language.Symbols;

namespace BabyKusto.Core.Evaluation
{
    internal partial class TreeEvaluator
    {
        public override EvaluationResult? VisitTopOperator(IRTopOperatorNode node, EvaluationContext context)
        {
            Debug.Assert(context.Left != null);

            var countResult = node.Count.Accept(this, context);
            Debug.Assert(countResult != null);
            var countValue = ((ScalarResult)countResult).Value;
            var count = countValue == null ? 0 : Convert.ToInt64(countValue);
            if (count < 0)
            {
                throw new InvalidOperationException($"top count must not be negative, but was {count}.");
            }

            var sortColumns = new SortKey[node.Expressions.ChildCount];
            for (int i = 0; i < node.Expressions.ChildCount; i++)
            {
                sortColumns[i] = new SortKey(node.Expressions.GetTypedChild(i));
            }

            var result = new TopResultTable(this, context, context.Left.Value, sortColumns, (int)Math.Min(count, int.MaxValue));
            return new TabularResult(result, context.Left.VisualizationState);
        }

        /// <summary>
        /// Streams the input and keeps only the best <c>count</c> rows, so memory is bounded by the
        /// requested count rather than the input size.
        /// </summary>
        private class TopResultTable : ITableSource
        {
            private readonly TreeEvaluator _evaluator;
            private readonly EvaluationContext _context;
            private readonly ITableSource _input;
            private readonly SortKey[] _sortColumns;
            private readonly int _count;

            public TopResultTable(TreeEvaluator evaluator, EvaluationContext context, ITableSource input, SortKey[] sortColumns, int count)
            {
                _evaluator = evaluator ?? throw new ArgumentNullException(nameof(evaluator));
                _context = context ?? throw new ArgumentNullException(nameof(context));
                _input = input;
                _sortColumns = sortColumns;
                _count = count;
            }

            public TableSymbol Type => _input.Type;

            public IEnumerable<ITableChunk> GetData()
            {
                // The worst retained row is evicted first, including the latest row on a tie.
                var candidates = new PriorityQueue<ITableChunk, Rank>(Comparer<Rank>.Create((a, b) => Compare(b, a)));
                long sequence = 0;
                if (_count > 0)
                {
                    foreach (var chunk in _input.GetData())
                    {
                        if (chunk.RowCount == 0)
                        {
                            continue;
                        }

                        var chunkContext = _context with { Chunk = chunk };
                        var keyColumns = new Column[_sortColumns.Length];
                        for (int i = 0; i < _sortColumns.Length; i++)
                        {
                            var keyResult = _sortColumns[i].Expression.Accept(_evaluator, chunkContext);
                            Debug.Assert(keyResult != null);
                            keyColumns[i] = ((ColumnarResult)keyResult).Column;
                        }

                        for (int row = 0; row < chunk.RowCount; row++)
                        {
                            var rank = new Rank(keyColumns, sequence++, row);
                            if (candidates.Count < _count) candidates.Enqueue(chunk, rank);
                            else candidates.EnqueueDequeue(chunk, rank);
                        }
                    }
                }

                var resultColumns = new Column[_input.Type.Columns.Count];
                var count = candidates.Count;
                var rows = ArrayPool<(ITableChunk Chunk, int Row)>.Shared.Rent(count);
                try
                {
                    while (candidates.TryDequeue(out var chunk, out var rank))
                    {
                        rows[candidates.Count] = (chunk, rank.Row);
                    }
                    for (int i = 0; i < resultColumns.Length; i++)
                    {
                        var builder = ColumnHelpers.CreateBuilder(_input.Type.Columns[i].Type);
                        for (int k = 0; k < count; k++)
                        {
                            rows[k].Chunk.Columns[i].AppendTo(builder, rows[k].Row);
                        }
                        resultColumns[i] = builder.ToColumn();
                    }
                }
                finally { ArrayPool<(ITableChunk, int)>.Shared.Return(rows, clearArray: true); }

                yield return new TableChunk(this, resultColumns);
            }

            public IAsyncEnumerable<ITableChunk> GetDataAsync(CancellationToken cancellation = default)
            {
                throw new NotImplementedException();
            }

            private int Compare(Rank a, Rank b)
            {
                int result = SortKey.Compare(_sortColumns, a.Keys, a.Row, b.Keys, b.Row);
                return result != 0 ? result : a.Sequence.CompareTo(b.Sequence);
            }

            private readonly record struct Rank(Column[] Keys, long Sequence, int Row);
        }
    }
}