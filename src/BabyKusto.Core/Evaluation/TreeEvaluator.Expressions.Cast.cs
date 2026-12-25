// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Diagnostics;
using BabyKusto.Core.Extensions;
using BabyKusto.Core.InternalRepresentation;
using BabyKusto.Core.Util;
using Kusto.Language.Symbols;

namespace BabyKusto.Core.Evaluation
{
    internal partial class TreeEvaluator
    {
        public override EvaluationResult? VisitCastExpression(IRCastExpressionNode node, EvaluationContext context)
        {
            var impl = node.GetOrSetCache<Func<EvaluationResult[], EvaluationResult>>(
                () =>
                {
                    if (node.ResultKind == EvaluatedExpressionKind.Scalar)
                    {
                        if (node.ResultType == ScalarTypes.Int)
                        {
                            return (EvaluationResult[] arguments) =>
                            {
                                Debug.Assert(arguments.Length == 1);
                                var value = ((ScalarResult)arguments[0]).Value;
                                return new ScalarResult(node.ResultType, value == null ? null : Convert.ToInt32(value));
                            };
                        }
                        else if (node.ResultType == ScalarTypes.Long)
                        {
                            return (EvaluationResult[] arguments) =>
                            {
                                Debug.Assert(arguments.Length == 1);
                                var value = ((ScalarResult)arguments[0]).Value;
                                return new ScalarResult(node.ResultType, value == null ? null : Convert.ToInt64(value));
                            };
                        }
                        else if (node.ResultType == ScalarTypes.Real)
                        {
                            return (EvaluationResult[] arguments) =>
                            {
                                Debug.Assert(arguments.Length == 1);
                                var value = ((ScalarResult)arguments[0]).Value;
                                return new ScalarResult(node.ResultType, value == null ? null : Convert.ToDouble(value));
                            };
                        }
                        else if (node.ResultType == ScalarTypes.String)
                        {
                            return (EvaluationResult[] arguments) =>
                            {
                                Debug.Assert(arguments.Length == 1);
                                var value = ((ScalarResult)arguments[0]).Value;
                                return new ScalarResult(node.ResultType, value == null ? null : Convert.ToString(value));
                            };
                        }
                        else
                        {
                            throw new InvalidOperationException($"Unexpected target cast type for scalar value: {SchemaDisplay.GetText(node.ResultType)}");
                        }
                    }
                    else if (node.ResultKind == EvaluatedExpressionKind.Columnar)
                    {
                        var target = node.ResultType.Simplify();
                        if (target != ScalarTypes.Int && target != ScalarTypes.Long && target != ScalarTypes.Real && target != ScalarTypes.String)
                        {
                            throw new InvalidOperationException($"Unexpected target cast type for columnar value: {SchemaDisplay.GetText(node.ResultType)}");
                        }

                        return (EvaluationResult[] arguments) =>
                        {
                            Debug.Assert(arguments.Length == 1);
                            return new ColumnarResult(CastColumn(((ColumnarResult)arguments[0]).Column, target));
                        };
                    }                    else
                    {
                        throw new InvalidOperationException($"Unexpected expression result kind {node.ResultKind}");
                    }
                });

            var expressionResult = node.Expression.Accept(this, context);
            Debug.Assert(expressionResult != null);
            return impl(new[] { expressionResult });
        }

        /// <summary>
        /// Converts a column with the same typed <see cref="Convert"/> overloads the scalar path uses, without
        /// boxing each value. Unlisted source types fall back to the boxed conversion.
        /// </summary>
        private static Column CastColumn(Column column, TypeSymbol target)
        {
            if (target == ScalarTypes.Int)
            {
                return column switch
                {
                    Column<long?> c => Map(c, target, static v => (int?)Convert.ToInt32(v)),
                    Column<double?> c => Map(c, target, static v => (int?)Convert.ToInt32(v)),
                    Column<bool?> c => Map(c, target, static v => (int?)Convert.ToInt32(v)),
                    _ => Boxed<int?>(column, target, static v => Convert.ToInt32(v)),
                };
            }
            if (target == ScalarTypes.Long)
            {
                return column switch
                {
                    Column<int?> c => Map(c, target, static v => (long?)v),
                    Column<double?> c => Map(c, target, static v => (long?)Convert.ToInt64(v)),
                    Column<bool?> c => Map(c, target, static v => (long?)Convert.ToInt64(v)),
                    _ => Boxed<long?>(column, target, static v => Convert.ToInt64(v)),
                };
            }
            if (target == ScalarTypes.Real)
            {
                return column switch
                {
                    Column<int?> c => Map(c, target, static v => (double?)v),
                    Column<long?> c => Map(c, target, static v => (double?)v),
                    Column<bool?> c => Map(c, target, static v => (double?)Convert.ToDouble(v)),
                    _ => Boxed<double?>(column, target, static v => Convert.ToDouble(v)),
                };
            }

            return column switch
            {
                Column<int?> c => Map(c, target, static v => Convert.ToString(v)),
                Column<long?> c => Map(c, target, static v => Convert.ToString(v)),
                Column<double?> c => Map(c, target, static v => Convert.ToString(v)),
                Column<bool?> c => Map(c, target, static v => Convert.ToString(v)),
                Column<DateTime?> c => Map(c, target, static v => Convert.ToString(v)),
                Column<TimeSpan?> c => Map(c, target, static v => Convert.ToString(v)),
                _ => Boxed<string?>(column, target, static v => Convert.ToString(v)),
            };
        }

        private static Column Map<TIn, TOut>(Column<TIn?> column, TypeSymbol target, Func<TIn, TOut> convert)
            where TIn : struct
        {
            var input = column.Data;
            var data = new TOut?[input.Length];
            for (int i = 0; i < input.Length; i++)
            {
                if (input[i] is { } value)
                {
                    data[i] = convert(value);
                }
            }
            return Column.Create(target, data);
        }

        private static Column Boxed<TOut>(Column column, TypeSymbol target, Func<object, TOut> convert)
        {
            var data = new TOut?[column.RowCount];
            for (int i = 0; i < data.Length; i++)
            {
                if (column.GetValue(i) is { } value)
                {
                    data[i] = convert(value);
                }
            }
            return Column.Create(target, data);
        }
    }
}