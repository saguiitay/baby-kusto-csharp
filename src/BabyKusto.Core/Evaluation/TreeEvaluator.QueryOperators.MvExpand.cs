// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using BabyKusto.Core.Extensions;
using BabyKusto.Core.InternalRepresentation;
using BabyKusto.Core.Util;
using Kusto.Language.Symbols;

namespace BabyKusto.Core.Evaluation
{
    internal partial class TreeEvaluator
    {
        public override EvaluationResult? VisitMvExpandOperator(IRMvExpandOperatorNode node, EvaluationContext context)
        {
            Debug.Assert(context.Left != null);

            int rowLimit = int.MaxValue;
            if (node.RowLimit != null)
            {
                var rowLimitResult = node.RowLimit.Accept(this, context);
                if (rowLimitResult is not ScalarResult rowLimitScalar)
                {
                    throw new InvalidOperationException("mv-expand limit must be a scalar value.");
                }

                rowLimit = rowLimitScalar.Value == null ? int.MaxValue : (int)Math.Clamp(Convert.ToInt64(rowLimitScalar.Value), 0, int.MaxValue);
            }

            var expressions = new List<IRExpressionNode>(node.Expressions.ChildCount);
            for (int i = 0; i < node.Expressions.ChildCount; i++)
            {
                expressions.Add(node.Expressions.GetTypedChild(i));
            }

            var result = new MvExpandResultTable(this, context.Left.Value, context, node, expressions, rowLimit);
            return new TabularResult(result, context.Left.VisualizationState);
        }

        private class MvExpandResultTable : DerivedTableSourceBase<NoContext>
        {
            private readonly TreeEvaluator _owner;
            private readonly EvaluationContext _context;
            private readonly IRMvExpandOperatorNode _node;
            private readonly List<IRExpressionNode> _expressions;
            private readonly int _rowLimit;

            public MvExpandResultTable(TreeEvaluator owner, ITableSource input, EvaluationContext context, IRMvExpandOperatorNode node, List<IRExpressionNode> expressions, int rowLimit)
                : base(input)
            {
                _owner = owner;
                _context = context;
                _node = node;
                _expressions = expressions;
                _rowLimit = rowLimit;
                Type = (TableSymbol)node.ResultType;
            }

            public override TableSymbol Type { get; }

            protected override (NoContext NewContext, ITableChunk? NewChunk, bool ShouldBreak) ProcessChunk(NoContext _, ITableChunk chunk)
            {
                var chunkContext = _context with { Chunk = chunk };
                var expanded = new EvaluationResult[_expressions.Count];
                for (int k = 0; k < _expressions.Count; k++)
                {
                    var evaluated = _expressions[k].Accept(_owner, chunkContext);
                    Debug.Assert(evaluated != null);
                    expanded[k] = evaluated;
                }

                var outputColumns = Type.Columns;
                var builders = new ColumnBuilder[outputColumns.Count];
                for (int c = 0; c < builders.Length; c++)
                {
                    var passThroughIndex = _node.PassThroughColumnIndexes[c];
                    builders[c] = passThroughIndex >= 0
                        ? chunk.Columns[passThroughIndex].CreateBuilder()
                        : ColumnHelpers.CreateBuilder(outputColumns[c].Type);
                }

                var targetTypes = new TypeSymbol[_expressions.Count];
                for (int k = 0; k < _expressions.Count; k++)
                {
                    targetTypes[k] = outputColumns[_node.ExpandedColumnIndexes[k]].Type.Simplify();
                }

                var items = new List<JsonNode?>[_expressions.Count];
                for (int k = 0; k < items.Length; k++)
                {
                    items[k] = new List<JsonNode?>();
                }
                var indexBuilder = _node.ItemIndexColumnIndex >= 0
                    ? (ColumnBuilder<long?>)builders[_node.ItemIndexColumnIndex]
                    : null;
                for (int row = 0; row < chunk.RowCount; row++)
                {
                    int count = 0;
                    for (int k = 0; k < _expressions.Count; k++)
                    {
                        var value = expanded[k] switch
                        {
                            ColumnarResult columnar => columnar.Column.GetValue(row),
                            ScalarResult scalar => scalar.Value,
                            _ => throw new InvalidOperationException($"Unexpected mv-expand expression result: {expanded[k]}."),
                        };
                        GetItems((JsonNode?)value, items[k]);
                        count = Math.Max(count, items[k].Count);
                    }

                    for (int j = 0; j < count; j++)
                    {
                        for (int c = 0; c < builders.Length; c++)
                        {
                            var passThroughIndex = _node.PassThroughColumnIndexes[c];
                            if (passThroughIndex >= 0)
                            {
                                chunk.Columns[passThroughIndex].AppendTo(builders[c], row);
                            }
                        }

                        for (int k = 0; k < _expressions.Count; k++)
                        {
                            var item = j < items[k].Count ? items[k][j] : null;
                            builders[_node.ExpandedColumnIndexes[k]].Add(ConvertItem(item, targetTypes[k]));
                        }

                        indexBuilder?.Add(j);
                    }
                }

                var columns = new Column[builders.Length];
                for (int c = 0; c < builders.Length; c++)
                {
                    columns[c] = builders[c].ToColumn();
                }

                return (default, new TableChunk(this, columns), false);
            }

            private void GetItems(JsonNode? value, List<JsonNode?> result)
            {
                result.Clear();
                if (_rowLimit == 0) return;
                switch (value)
                {
                    case null:
                        // Per ADX semantics, a null dynamic value produces a single (null) record.
                        result.Add(null);
                        break;
                    case JsonArray array:
                        var count = Math.Min(array.Count, _rowLimit);
                        for (int i = 0; i < count; i++)
                        {
                            result.Add(array[i]?.DeepClone());
                        }
                        break;
                    case JsonObject obj:
                        foreach (var property in obj)
                        {
                            if (_node.BagExpansionAsArray)
                            {
                                result.Add(new JsonArray(JsonValue.Create(property.Key), property.Value?.DeepClone()));
                            }
                            else
                            {
                                result.Add(new JsonObject { [property.Key] = property.Value?.DeepClone() });
                            }
                            if (result.Count == _rowLimit) break;
                        }
                        break;
                    default:
                        result.Add(value);
                        break;
                }

            }

            private static object? ConvertItem(JsonNode? item, TypeSymbol targetType)
            {
                if (targetType == ScalarTypes.Dynamic)
                {
                    return item;
                }

                if (item is not JsonValue jsonValue)
                {
                    // Arrays, bags and nulls do not conform to scalar types.
                    return null;
                }

                var kind = jsonValue.GetValueKind();
                if (targetType == ScalarTypes.String)
                {
                    return kind == JsonValueKind.String ? jsonValue.GetValue<string>() : null;
                }
                else if (targetType == ScalarTypes.Long)
                {
                    return kind == JsonValueKind.Number && jsonValue.TryGetValue<long>(out var l) ? l : null;
                }
                else if (targetType == ScalarTypes.Int)
                {
                    return kind == JsonValueKind.Number && jsonValue.TryGetValue<int>(out var i) ? i : null;
                }
                else if (targetType == ScalarTypes.Real)
                {
                    return kind == JsonValueKind.Number && jsonValue.TryGetValue<double>(out var d) ? d : null;
                }
                else if (targetType == ScalarTypes.Bool)
                {
                    return kind switch
                    {
                        JsonValueKind.True => true,
                        JsonValueKind.False => false,
                        _ => null,
                    };
                }
                else if (targetType == ScalarTypes.DateTime)
                {
                    return kind == JsonValueKind.String &&
                        DateTime.TryParse(jsonValue.GetValue<string>(), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var dt)
                        ? dt
                        : null;
                }
                else if (targetType == ScalarTypes.TimeSpan)
                {
                    return kind == JsonValueKind.String && TimeSpan.TryParse(jsonValue.GetValue<string>(), CultureInfo.InvariantCulture, out var ts) ? ts : null;
                }

                throw new NotSupportedException($"mv-expand to typeof({SchemaDisplay.GetText(targetType)}) is not supported.");
            }
        }
    }
}
