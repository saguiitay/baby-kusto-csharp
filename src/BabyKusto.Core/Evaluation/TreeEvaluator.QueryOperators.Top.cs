// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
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

            var sortColumns = new (IRExpressionNode Expression, IComparer Comparer)[node.Expressions.ChildCount];
            for (int i = 0; i < node.Expressions.ChildCount; i++)
            {
                var orderedExpression = node.Expressions.GetTypedChild(i);
                sortColumns[i] = (orderedExpression.Expression, BuiltInComparers.GetComparer(orderedExpression.SortDirection, orderedExpression.NullsDirection, orderedExpression.Expression.ResultType));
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
            private readonly (IRExpressionNode Expression, IComparer Comparer)[] _sortColumns;
            private readonly int _count;

            public TopResultTable(TreeEvaluator evaluator, EvaluationContext context, ITableSource input, (IRExpressionNode Expression, IComparer Comparer)[] sortColumns, int count)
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
                var candidates = new List<Candidate>();
                var comparer = Comparer<Candidate>.Create(Compare);
                var compactThreshold = _count <= int.MaxValue / 2 ? Math.Max(_count * 2, _count + 1024) : int.MaxValue;
                long sequence = 0;
                Candidate? worstKept = null;

                if (_count > 0)
                {
                    foreach (var chunk in _input.GetData())
                    {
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
                            var keys = new object?[keyColumns.Length];
                            for (int i = 0; i < keys.Length; i++)
                            {
                                keys[i] = keyColumns[i].RawData.GetValue(row);
                            }

                            var candidate = new Candidate(keys, sequence++, null);

                            // After a compaction, rows that can't beat the worst kept row can never make the result.
                            if (worstKept != null && Compare(candidate, worstKept) >= 0)
                            {
                                continue;
                            }

                            var values = new object?[chunk.Columns.Length];
                            for (int i = 0; i < values.Length; i++)
                            {
                                values[i] = chunk.Columns[i].RawData.GetValue(row);
                            }

                            candidates.Add(candidate with { Values = values });
                            if (candidates.Count >= compactThreshold)
                            {
                                candidates.Sort(comparer);
                                candidates.RemoveRange(_count, candidates.Count - _count);
                                worstKept = candidates[_count - 1];
                            }
                        }
                    }

                    candidates.Sort(comparer);
                    if (candidates.Count > _count)
                    {
                        candidates.RemoveRange(_count, candidates.Count - _count);
                    }
                }

                var resultColumns = new ColumnBuilder[_input.Type.Columns.Count];
                for (int i = 0; i < resultColumns.Length; i++)
                {
                    resultColumns[i] = ColumnHelpers.CreateBuilder(_input.Type.Columns[i].Type);
                    foreach (var candidate in candidates)
                    {
                        resultColumns[i].Add(candidate.Values![i]);
                    }
                }

                yield return new TableChunk(this, resultColumns.Select(c => c.ToColumn()).ToArray());
            }

            public IAsyncEnumerable<ITableChunk> GetDataAsync(CancellationToken cancellation = default)
            {
                throw new NotImplementedException();
            }

            private int Compare(Candidate a, Candidate b)
            {
                for (int i = 0; i < _sortColumns.Length; i++)
                {
                    int result = _sortColumns[i].Comparer.Compare(a.Keys[i], b.Keys[i]);
                    if (result != 0)
                    {
                        return result;
                    }
                }

                return a.Sequence.CompareTo(b.Sequence);
            }

            private record Candidate(object?[] Keys, long Sequence, object?[]? Values);
        }
    }
}
