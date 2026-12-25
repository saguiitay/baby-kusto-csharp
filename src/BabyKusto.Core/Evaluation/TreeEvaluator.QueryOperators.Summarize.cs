// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using BabyKusto.Core.Evaluation.BuiltIns.Impl;
using BabyKusto.Core.Extensions;
using BabyKusto.Core.InternalRepresentation;
using BabyKusto.Core.Util;
using Kusto.Language.Symbols;

namespace BabyKusto.Core.Evaluation
{
    internal partial class TreeEvaluator
    {
        public override EvaluationResult? VisitSummarizeOperator(IRSummarizeOperatorNode node, EvaluationContext context)
        {
            Debug.Assert(context.Left != null);
            var byExpressions = new List<IRExpressionNode>();
            for (int i = 0; i < node.ByColumns.ChildCount; i++)
            {
                byExpressions.Add(node.ByColumns.GetTypedChild(i));
            }

            var aggregationExpressions = new List<IRExpressionNode>();
            for (int i = 0; i < node.Aggregations.ChildCount; i++)
            {
                aggregationExpressions.Add(node.Aggregations.GetTypedChild(i));
            }

            var result = new SummarizeResultTable(this, context.Left.Value, context, byExpressions, aggregationExpressions, (TableSymbol)node.ResultType);
            return new TabularResult(result, context.Left.VisualizationState);
        }

        /// <summary>
        /// Groups rows by typed key codes (no boxing or string keys) and keeps, per group, only the input
        /// columns the aggregations read; each group is then aggregated as its own chunk.
        /// </summary>
        private sealed class SummarizeResultTable : DerivedTableSourceBase<SummarizeState>
        {
            private readonly TreeEvaluator _owner;
            private readonly EvaluationContext _context;
            private readonly List<IRExpressionNode> _byExpressions;
            private readonly List<IRExpressionNode> _aggregationExpressions;
            private readonly bool[] _referencedColumns;

            public SummarizeResultTable(TreeEvaluator owner, ITableSource input, EvaluationContext context, List<IRExpressionNode> byExpressions, List<IRExpressionNode> aggregationExpressions, TableSymbol resultType)
                : base(input)
            {
                _owner = owner;
                _context = context;
                _byExpressions = byExpressions;
                _aggregationExpressions = aggregationExpressions;
                _referencedColumns = FindReferencedColumns(aggregationExpressions, input.Type.Columns.Count);
                Type = resultType;
            }

            public override TableSymbol Type { get; }

            protected override SummarizeState Init() => new(_byExpressions.Count, Source.Type.Columns.Count);

            protected override (SummarizeState NewContext, ITableChunk? NewChunk, bool ShouldBreak) ProcessChunk(SummarizeState state, ITableChunk chunk)
            {
                int rowCount = chunk.RowCount;
                if (rowCount == 0)
                {
                    return (state, null, false);
                }

                var chunkContext = _context with { Chunk = chunk };
                var groups = ArrayPool<int>.Shared.Rent(rowCount);
                var codes = ArrayPool<int>.Shared.Rent(rowCount * Math.Max(1, _byExpressions.Count));
                try
                {
                    for (int i = 0; i < _byExpressions.Count; i++)
                    {
                        var byExpression = _byExpressions[i];
                        var byResult = (ColumnarResult?)byExpression.Accept(_owner, chunkContext);
                        Debug.Assert(byResult != null);
                        Debug.Assert(byResult.Type.Simplify() == byExpression.ResultType.Simplify(), $"By expression produced wrong type {byResult.Type}, expected {byExpression.ResultType}.");
                        state.Encoders[i] ??= byResult.Column.CreateKeyEncoder();
                        state.Encoders[i]!.Encode(byResult.Column, codes.AsSpan(i * rowCount, rowCount));
                    }

                    var groupIds = groups.AsSpan(0, rowCount);
                    state.AssignGroups(codes, rowCount, groupIds);

                    for (int j = 0; j < _referencedColumns.Length; j++)
                    {
                        if (_referencedColumns[j])
                        {
                            state.Buffers[j] ??= chunk.Columns[j].CreateGroupBuffer();
                            state.Buffers[j]!.Append(chunk.Columns[j], groupIds);
                        }
                    }
                }
                finally
                {
                    ArrayPool<int>.Shared.Return(groups);
                    ArrayPool<int>.Shared.Return(codes);
                }

                return (state, null, false);
            }

            protected override ITableChunk? ProcessLastChunk(SummarizeState state)
            {
                var resultsData = new ColumnBuilder[Type.Columns.Count];
                for (int i = 0; i < resultsData.Length; i++)
                {
                    resultsData[i] = ColumnHelpers.CreateBuilder(Type.Columns[i].Type);
                }

                var inputColumns = Source.Type.Columns;
                var bucketColumns = new Column[inputColumns.Count];
                for (int group = 0; group < state.GroupCount; group++)
                {
                    for (int i = 0; i < _byExpressions.Count; i++)
                    {
                        resultsData[i].Add(state.GetKeyValue(group, i));
                    }

                    for (int j = 0; j < bucketColumns.Length; j++)
                    {
                        bucketColumns[j] = state.Buffers[j]?.ToColumn(group) ?? (_referencedColumns[j]
                            ? ColumnHelpers.CreateBuilder(inputColumns[j].Type).ToColumn()
                            : new PlaceholderColumn(inputColumns[j].Type, state.GroupSizes[group]));
                    }

                    var bucketChunk = new TableChunk(Source, (Column[])bucketColumns.Clone());
                    var chunkContext = _context with { Chunk = bucketChunk };
                    int output = _byExpressions.Count;
                    for (int i = 0; i < _aggregationExpressions.Count; i++)
                    {
                        var aggregationExpression = _aggregationExpressions[i];
                        var aggregationResult = (ScalarResult?)aggregationExpression.Accept(_owner, chunkContext);
                        Debug.Assert(aggregationResult != null);
                        Debug.Assert(aggregationResult.Type.Simplify() == aggregationExpression.ResultType.Simplify(), $"Aggregation expression produced wrong type {SchemaDisplay.GetText(aggregationResult.Type)}, expected {SchemaDisplay.GetText(aggregationExpression.ResultType)}.");
                        if (aggregationResult.Value is ArgExtremum.SelectedRow selected)
                        {
                            foreach (var value in selected.Values)
                            {
                                var builder = resultsData[output++];
                                if (selected.Index < 0) builder.Add(null);
                                else value.Column.AppendTo(builder, selected.Index);
                            }
                        }
                        else
                        {
                            resultsData[output++].Add(aggregationResult.Value);
                        }
                    }
                }

                return new TableChunk(this, resultsData.Select(c => c.ToColumn()).ToArray());
            }

            /// <summary>
            /// Marks the input columns the aggregations read. Expressions with nodes whose children aren't
            /// fully visible (functions, subqueries) conservatively mark every column.
            /// </summary>
            private static bool[] FindReferencedColumns(IEnumerable<IRNode> expressions, int columnCount)
            {
                var referenced = new bool[columnCount];
                if (!expressions.All(Visit))
                {
                    Array.Fill(referenced, true);
                }
                return referenced;

                bool Visit(IRNode node)
                {
                    switch (node)
                    {
                        case IRRowScopeNameReferenceNode reference:
                            if (reference.ReferencedColumnIndex >= columnCount)
                            {
                                return false;
                            }
                            referenced[reference.ReferencedColumnIndex] = true;
                            return true;
                        case IRMemberAccessNode member:
                            return Visit(member.Expression);
                        case IRAggregateCallNode or IRBinaryExpressionNode or IRBuiltInScalarFunctionCallNode or IRCastExpressionNode
                            or IRInExpressionNode or IRBetweenExpressionNode or IRUnaryExpressionNode or IRListNode or IROutputColumnNode
                            or IRLiteralExpressionNode or IRNameReferenceNode:
                            for (int i = 0; i < node.ChildCount; i++)
                            {
                                if (!Visit(node.GetChild(i)))
                                {
                                    return false;
                                }
                            }
                            return true;
                        default:
                            return false;
                    }
                }
            }
        }

        private sealed class SummarizeState
        {
            private readonly int _keyCount;
            private readonly Dictionary<int[], int> _compositeGroups = new(CodesComparer.Instance);
            private readonly List<int[]> _groupCodes = new();
            private readonly int[] _scratch;

            public SummarizeState(int keyCount, int columnCount)
            {
                _keyCount = keyCount;
                // Without a by-clause, summarize has one group even when every row was filtered out.
                if (keyCount == 0) GroupSizes.Add(0);
                _scratch = new int[keyCount];
                Encoders = new KeyEncoder?[keyCount];
                Buffers = new GroupBuffer?[columnCount];
            }

            public KeyEncoder?[] Encoders { get; }
            public GroupBuffer?[] Buffers { get; }
            public List<int> GroupSizes { get; } = new();
            public int GroupCount => GroupSizes.Count;

            /// <summary>Maps each row's key codes (laid out key-major in <paramref name="codes"/>) to a group id, in first-seen order.</summary>
            public void AssignGroups(int[] codes, int rowCount, Span<int> groupIds)
            {
                if (_keyCount == 0)
                {
                    groupIds.Clear();
                }
                else if (_keyCount == 1)
                {
                    // Single-key codes are already dense and first-seen ordered.
                    codes.AsSpan(0, rowCount).CopyTo(groupIds);
                }
                else
                {
                    for (int row = 0; row < rowCount; row++)
                    {
                        for (int k = 0; k < _keyCount; k++)
                        {
                            _scratch[k] = codes[k * rowCount + row];
                        }

                        if (!_compositeGroups.TryGetValue(_scratch, out var group))
                        {
                            group = _groupCodes.Count;
                            var key = (int[])_scratch.Clone();
                            _groupCodes.Add(key);
                            _compositeGroups.Add(key, group);
                        }
                        groupIds[row] = group;
                    }
                }

                var sizes = GroupSizes;
                foreach (var group in groupIds)
                {
                    while (sizes.Count <= group)
                    {
                        sizes.Add(0);
                    }
                    sizes[group]++;
                }
            }

            public object? GetKeyValue(int group, int key) =>
                Encoders[key]!.GetValue(_keyCount == 1 ? group : _groupCodes[group][key]);
        }

        private sealed class CodesComparer : IEqualityComparer<int[]>
        {
            public static readonly CodesComparer Instance = new();

            public bool Equals(int[]? x, int[]? y) => x.AsSpan().SequenceEqual(y);

            public int GetHashCode(int[] codes)
            {
                var hash = new HashCode();
                hash.AddBytes(System.Runtime.InteropServices.MemoryMarshal.AsBytes(codes.AsSpan()));
                return hash.ToHashCode();
            }
        }
    }
}
