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
            var rowValues = new List<Column>();
            var rowValueResults = new List<EvaluationResult>();
            for (int i = 0; i < node.Values.ChildCount; i++)
            {
                switch (node.Values.GetTypedChild(i).Accept(this, context))
                {
                    case ScalarResult s:
                        AddInValue(staticValues, s.Value);
                        break;
                    case ColumnarResult c:
                        rowValues.Add(c.Column);
                        rowValueResults.Add(c);
                        break;
                    case TabularResult t:
                        foreach (var chunk in t.Value.GetData())
                        {
                            if (chunk.Columns.Length == 0)
                            {
                                continue;
                            }

                            var raw = chunk.Columns[0];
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
            var terms = new string[staticValues.Count];
            for (int i = 0; i < terms.Length; i++)
            {
                terms[i] = ToTermText(staticValues[i]);
            }

            if (left is ColumnarResult leftColumn && rowValues.Count == 0 &&
                TryEvaluateStaticIn(node, leftColumn.Column, staticValues, terms) is { } fast)
            {
                return fast;
            }

            var set = new HashSet<object>(staticValues, comparer);
            var rowTerms = new string[terms.Length + rowValues.Count];
            terms.CopyTo(rowTerms, 0);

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
                    for (int i = 0; i < rowValues.Count; i++)
                    {
                        rowTerms[terms.Length + i] = ToTermText(NormalizeInValue(rowValues[i].GetValue(row)));
                    }

                    hit = MatchesTerms(text, rowTerms, all: node.Mode == InMatchMode.HasAll);
                }
                else if (normalized == null)
                {
                    hit = false;
                }
                else
                {
                    hit = set.Contains(normalized);
                    for (int i = 0; !hit && i < rowValues.Count; i++)
                    {
                        hit = NormalizeInValue(rowValues[i].GetValue(row)) is { } v && comparer.Equals(v, normalized);
                    }
                }

                return hit != node.Negated;
            }

            var inputs = new EvaluationResult[rowValueResults.Count + 1];
            inputs[0] = left;
            rowValueResults.CopyTo(inputs, 1);
            return EvaluateRowwise(node.ResultKind, inputs, (values, row) => Test(values[0], row));
        }

        /// <summary>
        /// Typed, non-boxing evaluation of <c>in</c>/<c>has_any</c>/<c>has_all</c> against a constant list, with the
        /// same semantics as the row-wise path. Returns null for column types it doesn't specialize.
        /// </summary>
        private static ColumnarResult? TryEvaluateStaticIn(IRInExpressionNode node, Column column, List<object> staticValues, string[] terms)
        {
            var negated = node.Negated;
            if (column is Column<string> strings)
            {
                var data = strings.Data;
                var result = new bool?[data.Length];
                if (node.Mode is InMatchMode.HasAny or InMatchMode.HasAll)
                {
                    bool all = node.Mode == InMatchMode.HasAll;
                    for (int i = 0; i < data.Length; i++)
                    {
                        result[i] = MatchesTerms(data[i] ?? string.Empty, terms, all) != negated;
                    }
                }
                else
                {
                    var set = new HashSet<string>(node.Mode == InMatchMode.Equal ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
                    foreach (var value in staticValues)
                    {
                        if (value is string s)
                        {
                            set.Add(s);
                        }
                    }

                    for (int i = 0; i < data.Length; i++)
                    {
                        result[i] = set.Contains(data[i] ?? string.Empty) != negated;
                    }
                }

                return new ColumnarResult(Column.Create(ScalarTypes.Bool, result));
            }

            if (node.Mode is InMatchMode.HasAny or InMatchMode.HasAll)
            {
                return null;
            }

            var numbers = new HashSet<double>();
            foreach (var value in staticValues)
            {
                if (value is double d)
                {
                    numbers.Add(d);
                }
            }

            return column switch
            {
                Column<long?> longs => new ColumnarResult(Column.Create(ScalarTypes.Bool, InNumbers(longs.Data, numbers, negated))),
                Column<int?> ints => new ColumnarResult(Column.Create(ScalarTypes.Bool, InNumbers(ints.Data, numbers, negated))),
                Column<double?> doubles => new ColumnarResult(Column.Create(ScalarTypes.Bool, InNumbers(doubles.Data, numbers, negated))),
                _ => null,
            };
        }

        private static bool?[] InNumbers<T>(T?[] data, HashSet<double> numbers, bool negated)
            where T : struct
        {
            var result = new bool?[data.Length];
            for (int i = 0; i < data.Length; i++)
            {
                var value = data[i];
                result[i] = (value.HasValue && numbers.Contains(ToDouble(value.GetValueOrDefault()))) != negated;
            }
            return result;
        }

        private static bool MatchesTerms(string text, string[] terms, bool all)
        {
            foreach (var term in terms)
            {
                if (HasTerm.Matches(text, term) != all)
                {
                    return !all;
                }
            }
            return all;
        }

        /// <summary>Numeric widening resolved at JIT time per value type, so it neither boxes nor dispatches.</summary>
        private static double ToDouble<T>(T value)
            where T : struct =>
            typeof(T) == typeof(long) ? (long)(object)value :
            typeof(T) == typeof(int) ? (int)(object)value :
            (double)(object)value;

        private static string ToTermText(object? value) =>
            value as string ?? Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;

        /// <summary>Typed <c>between</c> over a column with constant bounds; null for unspecialized types.</summary>
        private static ColumnarResult? TryEvaluateStaticBetween(Column column, object? low, object? high, bool negated)
        {
            if (low == null || high == null)
            {
                return column is Column<DateTime?> or Column<TimeSpan?> or Column<long?> or Column<int?> or Column<double?>
                    ? new ColumnarResult(Column.Create(ScalarTypes.Bool, new bool?[column.RowCount]))
                    : null;
            }

            switch (column)
            {
                case Column<DateTime?> dates when low is DateTime dLow:
                    var dHigh = high is TimeSpan span ? dLow + span : (DateTime)high;
                    return InRange(dates.Data, dLow, dHigh, negated);
                case Column<TimeSpan?> spans when low is TimeSpan tLow && high is TimeSpan tHigh:
                    return InRange(spans.Data, tLow, tHigh, negated);
                case Column<long?> or Column<int?> or Column<double?>:
                    double nLow, nHigh;
                    try
                    {
                        nLow = Convert.ToDouble(low, System.Globalization.CultureInfo.InvariantCulture);
                        nHigh = Convert.ToDouble(high, System.Globalization.CultureInfo.InvariantCulture);
                    }
                    catch (InvalidCastException)
                    {
                        return null;
                    }

                    return column switch
                    {
                        Column<long?> longs => InRangeNumeric(longs.Data, nLow, nHigh, negated),
                        Column<int?> ints => InRangeNumeric(ints.Data, nLow, nHigh, negated),
                        _ => InRangeNumeric(((Column<double?>)column).Data, nLow, nHigh, negated),
                    };
                default:
                    return null;
            }
        }

        private static ColumnarResult InRange<T>(T?[] data, T low, T high, bool negated)
            where T : struct, IComparable<T>
        {
            var result = new bool?[data.Length];
            for (int i = 0; i < data.Length; i++)
            {
                if (data[i] is { } v)
                {
                    result[i] = (v.CompareTo(low) >= 0 && v.CompareTo(high) <= 0) != negated;
                }
            }
            return new ColumnarResult(Column.Create(ScalarTypes.Bool, result));
        }

        private static ColumnarResult InRangeNumeric<T>(T?[] data, double low, double high, bool negated)
            where T : struct
        {
            var result = new bool?[data.Length];
            for (int i = 0; i < data.Length; i++)
            {
                if (data[i] is { } v)
                {
                    var n = ToDouble(v);
                    result[i] = (n >= low && n <= high) != negated;
                }
            }
            return new ColumnarResult(Column.Create(ScalarTypes.Bool, result));
        }

        public override EvaluationResult? VisitBetweenExpression(IRBetweenExpressionNode node, EvaluationContext context)
        {
            var left = node.Left.Accept(this, context);
            var low = node.Low.Accept(this, context);
            var high = node.High.Accept(this, context);
            Debug.Assert(left != null && low != null && high != null);

            if (left is ColumnarResult leftColumn && low is ScalarResult lowScalar && high is ScalarResult highScalar &&
                TryEvaluateStaticBetween(leftColumn.Column, lowScalar.Value, highScalar.Value, node.Negated) is { } fast)
            {
                return fast;
            }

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
                    values[i] = inputs[i] is ColumnarResult c ? c.Column.GetValue(row) : ((ScalarResult)inputs[i]).Value;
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
