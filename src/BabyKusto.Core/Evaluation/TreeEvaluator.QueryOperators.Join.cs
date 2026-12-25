// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using BabyKusto.Core.Extensions;
using BabyKusto.Core.InternalRepresentation;
using BabyKusto.Core.Util;
using Kusto.Language.Symbols;

namespace BabyKusto.Core.Evaluation
{
    internal partial class TreeEvaluator
    {
        public override EvaluationResult? VisitJoinOperator(IRJoinOperatorNode node, EvaluationContext context)
        {
            Debug.Assert(context.Left != null);
            var result = new JoinResultTable(this, context.Left.Value, node.Expression, node.Kind, context, node.OnClauses, (TableSymbol)node.ResultType);
            return new TabularResult(result, context.Left.VisualizationState);
        }

        /// <summary>
        /// Hash join over typed key codes. Both sides share one <see cref="KeyEncoder"/> per on-clause, so equal
        /// keys get equal codes without boxing; rows are kept as (chunk, row) references and the output columns
        /// are gathered once at the end.
        /// </summary>
        private class JoinResultTable : ITableSource
        {
            private readonly TreeEvaluator _owner;
            private readonly ITableSource _left;
            private readonly IRExpressionNode _rightExpression;
            private readonly IRJoinKind _joinKind;
            private readonly EvaluationContext _context;
            private readonly IRExpressionNode[] _leftOn;
            private readonly IRExpressionNode[] _rightOn;

            public JoinResultTable(TreeEvaluator owner, ITableSource left, IRExpressionNode rightExpression, IRJoinKind joinKind, EvaluationContext context, List<IRJoinOnClause> onClauses, TableSymbol resultType)
            {
                _owner = owner;
                _left = left;
                _rightExpression = rightExpression;
                _joinKind = joinKind;
                _context = context;
                _leftOn = new IRExpressionNode[onClauses.Count];
                _rightOn = new IRExpressionNode[onClauses.Count];
                for (int i = 0; i < onClauses.Count; i++)
                {
                    _leftOn[i] = onClauses[i].Left;
                    _rightOn[i] = onClauses[i].Right;
                }
                Type = resultType;
            }

            public TableSymbol Type { get; }

            public IEnumerable<ITableChunk> GetData()
            {
                var rightContext = new EvaluationContext(_context.Scope);
                var rightResult = _rightExpression.Accept(_owner, rightContext);
                if (rightResult == null || !rightResult.IsTabular)
                {
                    throw new InvalidOperationException($"Expected right expression to produce tabular result, got {SchemaDisplay.GetText(rightResult?.Type)}");
                }

                var right = ((TabularResult)rightResult).Value;

                var keys = new JoinKeyCoder(_leftOn, _rightOn);
                var leftRows = ReadSide(_left, _leftOn, keys);
                var rightRows = ReadSide(right, _rightOn, keys);
                leftRows.BuildBuckets(keys.Count);
                rightRows.BuildBuckets(keys.Count);

                var leftOut = new List<int>();
                var rightOut = new List<int>();
                switch (_joinKind)
                {
                    case IRJoinKind.InnerUnique:
                        Inner(leftRows, rightRows, dedupeLeft: true, leftOut, rightOut);
                        break;
                    case IRJoinKind.Inner:
                        Inner(leftRows, rightRows, dedupeLeft: false, leftOut, rightOut);
                        break;
                    case IRJoinKind.LeftOuter:
                        Outer(leftRows, rightRows, leftOut, rightOut, outerIsLeft: true);
                        break;
                    case IRJoinKind.RightOuter:
                        Outer(rightRows, leftRows, rightOut, leftOut, outerIsLeft: false);
                        break;
                    case IRJoinKind.FullOuter:
                        Outer(leftRows, rightRows, leftOut, rightOut, outerIsLeft: true);
                        Unmatched(rightRows, leftRows, rightOut, leftOut);
                        break;
                    case IRJoinKind.LeftSemi:
                        Semi(rightRows, leftRows, leftOut);
                        return new[] { Build(leftRows, leftOut, null, null) };
                    case IRJoinKind.RightSemi:
                        Semi(leftRows, rightRows, rightOut);
                        return new[] { Build(rightRows, rightOut, null, null) };
                    case IRJoinKind.LeftAnti:
                        Unmatched(leftRows, rightRows, leftOut, null);
                        return new[] { Build(leftRows, leftOut, null, null) };
                    case IRJoinKind.RightAnti:
                        Unmatched(rightRows, leftRows, rightOut, null);
                        return new[] { Build(rightRows, rightOut, null, null) };
                    default:
                        throw new NotImplementedException($"Join kind {_joinKind} is not supported yet.");
                }

                return new[] { Build(leftRows, leftOut, rightRows, rightOut) };
            }

            public IAsyncEnumerable<ITableChunk> GetDataAsync(CancellationToken cancellation = default)
            {
                throw new NotSupportedException();
            }

            private SideRows ReadSide(ITableSource table, IRExpressionNode[] onExpressions, JoinKeyCoder keys)
            {
                var side = new SideRows(table);
                var keyColumns = new Column[onExpressions.Length];
                foreach (var chunk in table.GetData())
                {
                    var chunkContext = new EvaluationContext(_context.Scope, Chunk: chunk);
                    for (int i = 0; i < onExpressions.Length; i++)
                    {
                        var onResult = (ColumnarResult?)onExpressions[i].Accept(_owner, chunkContext);
                        Debug.Assert(onResult != null);
                        keyColumns[i] = onResult.Column;
                    }

                    side.AddChunk(chunk, keyColumns, keys);
                }

                return side;
            }

            private static void Inner(SideRows left, SideRows right, bool dedupeLeft, List<int> leftOut, List<int> rightOut)
            {
                foreach (var key in left.KeyOrder)
                {
                    var rightRows = right.RowsOf(key);
                    if (rightRows.IsEmpty)
                    {
                        continue;
                    }

                    var leftRows = left.RowsOf(key);
                    if (dedupeLeft)
                    {
                        leftRows = leftRows.Slice(0, 1);
                    }

                    foreach (var l in leftRows)
                    {
                        foreach (var r in rightRows)
                        {
                            leftOut.Add(l);
                            rightOut.Add(r);
                        }
                    }
                }
            }

            /// <summary>Every <paramref name="outer"/> row, joined with its <paramref name="inner"/> matches or with nulls.</summary>
            private static void Outer(SideRows outer, SideRows inner, List<int> outerOut, List<int> innerOut, bool outerIsLeft)
            {
                foreach (var key in outer.KeyOrder)
                {
                    var outerRows = outer.RowsOf(key);
                    var innerRows = inner.RowsOf(key);
                    if (innerRows.IsEmpty)
                    {
                        foreach (var o in outerRows)
                        {
                            outerOut.Add(o);
                            innerOut.Add(-1);
                        }
                        continue;
                    }

                    // Matches are emitted left-major regardless of which side drives the join.
                    if (outerIsLeft)
                    {
                        foreach (var o in outerRows)
                        {
                            foreach (var i in innerRows)
                            {
                                outerOut.Add(o);
                                innerOut.Add(i);
                            }
                        }
                    }
                    else
                    {
                        foreach (var i in innerRows)
                        {
                            foreach (var o in outerRows)
                            {
                                outerOut.Add(o);
                                innerOut.Add(i);
                            }
                        }
                    }
                }
            }

            /// <summary>Rows of <paramref name="side"/> whose key has no match in <paramref name="other"/>.</summary>
            private static void Unmatched(SideRows side, SideRows other, List<int> sideOut, List<int>? otherOut)
            {
                foreach (var key in side.KeyOrder)
                {
                    if (!other.RowsOf(key).IsEmpty)
                    {
                        continue;
                    }

                    foreach (var row in side.RowsOf(key))
                    {
                        sideOut.Add(row);
                        otherOut?.Add(-1);
                    }
                }
            }

            /// <summary>Rows of <paramref name="kept"/> that have a match, in <paramref name="driver"/>'s key order.</summary>
            private static void Semi(SideRows driver, SideRows kept, List<int> keptOut)
            {
                foreach (var key in driver.KeyOrder)
                {
                    foreach (var row in kept.RowsOf(key))
                    {
                        keptOut.Add(row);
                    }
                }
            }

            private TableChunk Build(SideRows first, List<int> firstRows, SideRows? second, List<int>? secondRows)
            {
                var firstColumns = first.Gather(CollectionsMarshal.AsSpan(firstRows));
                if (second == null)
                {
                    return new TableChunk(this, firstColumns);
                }

                var secondColumns = second.Gather(CollectionsMarshal.AsSpan(secondRows));
                var columns = new Column[firstColumns.Length + secondColumns.Length];
                firstColumns.CopyTo(columns, 0);
                secondColumns.CopyTo(columns, firstColumns.Length);
                return new TableChunk(this, columns);
            }
        }

        /// <summary>One join input: its chunks, each row's (chunk, row) location and key code, and rows grouped by key.</summary>
        private sealed class SideRows
        {
            private readonly ITableSource _table;
            private readonly List<ITableChunk> _chunks = new();
            private readonly List<int> _partIndexes = new();
            private readonly List<int> _rowIndexes = new();
            private readonly List<int> _codes = new();
            private int[] _keyStart = Array.Empty<int>();
            private int[] _rowsByKey = Array.Empty<int>();

            public SideRows(ITableSource table)
            {
                _table = table;
            }

            /// <summary>Distinct keys of this side in first-seen order.</summary>
            public List<int> KeyOrder { get; } = new();

            public void AddChunk(ITableChunk chunk, Column[] keyColumns, JoinKeyCoder keys)
            {
                int rows = chunk.RowCount;
                if (rows == 0)
                {
                    return;
                }

                int part = _chunks.Count;
                _chunks.Add(chunk);
                int start = _codes.Count;
                CollectionsMarshal.SetCount(_codes, start + rows);
                keys.Encode(keyColumns, CollectionsMarshal.AsSpan(_codes).Slice(start, rows));

                CollectionsMarshal.SetCount(_partIndexes, start + rows);
                CollectionsMarshal.SetCount(_rowIndexes, start + rows);
                CollectionsMarshal.AsSpan(_partIndexes).Slice(start, rows).Fill(part);
                var rowIndexes = CollectionsMarshal.AsSpan(_rowIndexes).Slice(start, rows);
                for (int i = 0; i < rows; i++)
                {
                    rowIndexes[i] = i;
                }
            }

            /// <summary>Groups rows by key code (a stable counting sort), recording first-seen key order.</summary>
            public void BuildBuckets(int keyCount)
            {
                var codes = CollectionsMarshal.AsSpan(_codes);
                _keyStart = new int[keyCount + 1];
                foreach (var code in codes)
                {
                    if (_keyStart[code + 1]++ == 0)
                    {
                        KeyOrder.Add(code);
                    }
                }

                for (int k = 0; k < keyCount; k++)
                {
                    _keyStart[k + 1] += _keyStart[k];
                }

                _rowsByKey = new int[codes.Length];
                var next = _keyStart.AsSpan(0, keyCount).ToArray();
                for (int row = 0; row < codes.Length; row++)
                {
                    _rowsByKey[next[codes[row]]++] = row;
                }
            }

            public ReadOnlySpan<int> RowsOf(int key) =>
                key < _keyStart.Length - 1
                    ? _rowsByKey.AsSpan(_keyStart[key], _keyStart[key + 1] - _keyStart[key])
                    : ReadOnlySpan<int>.Empty;

            /// <summary>Builds this side's output columns for <paramref name="rows"/>; -1 produces a null row.</summary>
            public Column[] Gather(ReadOnlySpan<int> rows)
            {
                var allParts = CollectionsMarshal.AsSpan(_partIndexes);
                var allRows = CollectionsMarshal.AsSpan(_rowIndexes);
                var partIndexes = new int[rows.Length];
                var rowIndexes = new int[rows.Length];
                for (int i = 0; i < rows.Length; i++)
                {
                    var row = rows[i];
                    if (row < 0)
                    {
                        partIndexes[i] = -1;
                    }
                    else
                    {
                        partIndexes[i] = allParts[row];
                        rowIndexes[i] = allRows[row];
                    }
                }

                var columnTypes = _table.Type.Columns;
                var result = new Column[columnTypes.Count];
                var parts = new Column[_chunks.Count];
                for (int c = 0; c < result.Length; c++)
                {
                    for (int p = 0; p < parts.Length; p++)
                    {
                        parts[p] = _chunks[p].Columns[c];
                    }

                    var template = parts.Length > 0 ? parts[0] : ColumnHelpers.CreateFromScalar(null, columnTypes[c].Type, 0);
                    result[c] = template.GatherFrom(parts, partIndexes, rowIndexes);
                }

                return result;
            }
        }

        /// <summary>
        /// Maps a row's on-clause values to one dense key code. Each clause has an encoder shared by both sides
        /// (typed when both sides have the same type), and multi-clause codes are combined pairwise.
        /// </summary>
        private sealed class JoinKeyCoder
        {
            private readonly KeyEncoder?[] _encoders;
            private readonly Dictionary<long, int>[] _combiners;
            private int[] _scratch = Array.Empty<int>();

            public JoinKeyCoder(IRExpressionNode[] left, IRExpressionNode[] right)
            {
                _encoders = new KeyEncoder?[left.Length];
                for (int i = 0; i < left.Length; i++)
                {
                    if (left[i].ResultType.Simplify() != right[i].ResultType.Simplify())
                    {
                        _encoders[i] = new BoxedKeyEncoder();
                    }
                }

                _combiners = new Dictionary<long, int>[Math.Max(0, left.Length - 1)];
                for (int i = 0; i < _combiners.Length; i++)
                {
                    _combiners[i] = new Dictionary<long, int>();
                }
            }

            public int Count => _combiners.Length > 0 ? _combiners[^1].Count : _encoders.Length > 0 ? _encoders[0]?.Count ?? 0 : 1;

            public void Encode(Column[] keyColumns, Span<int> codes)
            {
                if (_encoders.Length == 0)
                {
                    codes.Clear();
                    return;
                }

                EncodeClause(0, keyColumns[0], codes);
                if (_encoders.Length == 1)
                {
                    return;
                }

                if (_scratch.Length < codes.Length)
                {
                    _scratch = new int[codes.Length];
                }

                var clauseCodes = _scratch.AsSpan(0, codes.Length);
                for (int k = 1; k < _encoders.Length; k++)
                {
                    EncodeClause(k, keyColumns[k], clauseCodes);
                    var combiner = _combiners[k - 1];
                    for (int i = 0; i < codes.Length; i++)
                    {
                        long pair = ((long)codes[i] << 32) | (uint)clauseCodes[i];
                        ref var code = ref CollectionsMarshal.GetValueRefOrAddDefault(combiner, pair, out var exists);
                        if (!exists)
                        {
                            code = combiner.Count - 1;
                        }
                        codes[i] = code;
                    }
                }
            }

            private void EncodeClause(int clause, Column column, Span<int> codes)
            {
                var encoder = _encoders[clause] ??= column.CreateKeyEncoder();
                encoder.Encode(column, codes);
            }
        }
    }
}
