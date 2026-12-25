// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using BabyKusto.Core.Evaluation.BuiltIns.Impl;
using BabyKusto.Core.Extensions;
using BabyKusto.Core.InternalRepresentation;
using Kusto.Language.Symbols;

namespace BabyKusto.Core.Evaluation
{
    internal partial class TreeEvaluator
    {
        private static readonly TermMatchOperatorImpl HasTerm = new(TermMatchKind.Term, caseSensitive: false, negate: false);

        public override EvaluationResult? VisitInExpression(IRInExpressionNode node, EvaluationContext context)
        {
            var left = node.Left.Accept(this, context);
            Debug.Assert(left != null);
            bool leftIsString = node.Left.ResultType.Simplify() == ScalarTypes.String;

            var staticValues = new List<object>();
            var rowValues = new List<Array>();
            var rowValueResults = new List<EvaluationResult>();
            for (int i = 0; i < node.Values.ChildCount; i++)
            {
                switch (node.Values.GetTypedChild(i).Accept(this, context))
                {
                    case ScalarResult s:
                        AddInValue(staticValues, s.Value);
                        break;
                    case ColumnarResult c:
                        rowValues.Add(c.Column.RawData);
                        rowValueResults.Add(c);
                        break;
                    case TabularResult t:
                        foreach (var chunk in t.Value.GetData())
                        {
                            if (chunk.Columns.Length == 0)
                            {
                                continue;
                            }

                            var raw = chunk.Columns[0].RawData;
                            for (int r = 0; r < chunk.RowCount; r++)
                            {
                                AddInValue(staticValues, raw.GetValue(r));
                            }
                        }

                        break;
                    default:
                        throw new InvalidOperationException("Unexpected result type for an 'in' value.");
                }
            }

            var comparer = node.Mode == InMatchMode.Equal ? InValueComparer.CaseSensitive : InValueComparer.IgnoreCase;
            var set = new HashSet<object>(staticValues, comparer);
            var terms = staticValues.Select(v => v as string ?? Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty).ToArray();

            bool? Test(object? value, int row)
            {
                if (leftIsString)
                {
                    value ??= string.Empty;
                }

                var normalized = NormalizeInValue(value);
                bool hit;
                if (node.Mode is InMatchMode.HasAny or InMatchMode.HasAll)
                {
                    var text = normalized as string ?? string.Empty;
                    var rowTerms = terms.Concat(rowValues.Select(a => Convert.ToString(NormalizeInValue(a.GetValue(row)), System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty));
                    hit = node.Mode == InMatchMode.HasAny ? rowTerms.Any(t => HasTerm.Matches(text, t)) : rowTerms.All(t => HasTerm.Matches(text, t));
                }
                else if (normalized == null)
                {
                    hit = false;
                }
                else
                {
                    hit = set.Contains(normalized) || rowValues.Any(a => NormalizeInValue(a.GetValue(row)) is { } v && comparer.Equals(v, normalized));
                }

                return hit != node.Negated;
            }

            return EvaluateRowwise(node.ResultKind, rowValueResults.Prepend(left).ToArray(), (values, row) => Test(values[0], row));
        }

        public override EvaluationResult? VisitBetweenExpression(IRBetweenExpressionNode node, EvaluationContext context)
        {
            var left = node.Left.Accept(this, context);
            var low = node.Low.Accept(this, context);
            var high = node.High.Accept(this, context);
            Debug.Assert(left != null && low != null && high != null);

            return EvaluateRowwise(node.ResultKind, new[] { left, low, high }, (values, _) =>
            {
                var (v, lo, hi) = (values[0], values[1], values[2]);
                if (v == null || lo == null || hi == null)
                {
                    return null;
                }

                bool inRange;
                switch (v)
                {
                    case DateTime d:
                        var dLow = (DateTime)lo;
                        var dHigh = hi is TimeSpan dSpan ? dLow + dSpan : (DateTime)hi;
                        inRange = d >= dLow && d <= dHigh;
                        break;
                    case TimeSpan t:
                        var tLow = (TimeSpan)lo;
                        inRange = t >= tLow && t <= (TimeSpan)hi;
                        break;
                    default:
                        var n = Convert.ToDouble(v);
                        inRange = n >= Convert.ToDouble(lo) && n <= Convert.ToDouble(hi);
                        break;
                }

                return inRange != node.Negated;
            });
        }

        private static EvaluationResult EvaluateRowwise(EvaluatedExpressionKind kind, EvaluationResult[] inputs, Func<object?[], int, bool?> test)
        {
            if (kind == EvaluatedExpressionKind.Scalar)
            {
                return new ScalarResult(ScalarTypes.Bool, test(inputs.Select(i => ((ScalarResult)i).Value).ToArray(), 0));
            }

            var rowCount = inputs.OfType<ColumnarResult>().First().Column.RowCount;
            var data = new bool?[rowCount];
            var values = new object?[inputs.Length];
            for (int row = 0; row < rowCount; row++)
            {
                for (int i = 0; i < inputs.Length; i++)
                {
                    values[i] = inputs[i] is ColumnarResult c ? c.Column.RawData.GetValue(row) : ((ScalarResult)inputs[i]).Value;
                }

                data[row] = test(values, row);
            }

            return new ColumnarResult(Column.Create(ScalarTypes.Bool, data));
        }

        private static void AddInValue(List<object> values, object? value)
        {
            if (value is JsonArray array)
            {
                foreach (var element in array)
                {
                    AddInValue(values, element);
                }

                return;
            }

            if (NormalizeInValue(value) is { } normalized)
            {
                values.Add(normalized);
            }
        }

        private static object? NormalizeInValue(object? value) =>
            value switch
            {
                null => null,
                string s => s,
                int or long or double or decimal or float => Convert.ToDouble(value),
                JsonValue v => v.GetValueKind() switch
                {
                    JsonValueKind.String => v.GetValue<string>(),
                    JsonValueKind.Number => v.GetValue<double>(),
                    JsonValueKind.True => true,
                    JsonValueKind.False => false,
                    _ => null,
                },
                JsonNode n => n.ToJsonString(),
                _ => value,
            };

        private sealed class InValueComparer : IEqualityComparer<object>
        {
            public static readonly InValueComparer CaseSensitive = new(StringComparer.Ordinal);
            public static readonly InValueComparer IgnoreCase = new(StringComparer.OrdinalIgnoreCase);
            private readonly StringComparer _strings;

            private InValueComparer(StringComparer strings) => _strings = strings;

            public new bool Equals(object? x, object? y) =>
                x is string a && y is string b ? _strings.Equals(a, b) : object.Equals(x, y);

            public int GetHashCode(object obj) => obj is string s ? _strings.GetHashCode(s) : obj.GetHashCode();
        }
    }
}
