// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using BabyKusto.Core.Extensions;
using BabyKusto.Core.InternalRepresentation;
using BabyKusto.Core.Util;
using Kusto.Language.Symbols;

namespace BabyKusto.Core.Evaluation.BuiltIns
{
    internal static class BuiltInsHelper
    {
        internal static T? PickOverload<T>(IReadOnlyList<T> overloads, IRExpressionNode[] arguments)
            where T : OverloadInfoBase
        {
            foreach (var overload in overloads)
            {
                if (overload.ParameterTypes.Count != arguments.Length)
                {
                    continue;
                }

                bool compatible = true;
                for (int i = 0; i < arguments.Length; i++)
                {
                    var argument = arguments[i];
                    var parameterType = overload.ParameterTypes[i];

                    var simplifiedArgType = argument.ResultType.Simplify();
                    var simplifiedParamType = parameterType.Simplify();

                    bool thisCompatible =
                        simplifiedArgType == simplifiedParamType ||
                        (simplifiedArgType is ScalarSymbol scalarArg && simplifiedParamType is ScalarSymbol scalarParam && scalarParam.IsWiderThan(scalarArg)) ||
                        simplifiedParamType == ScalarTypes.String; // TODO: Is it true that anything is coercible to string?

                    if (!thisCompatible)
                    {
                        compatible = false;
                        break;
                    }
                }

                if (!compatible)
                {
                    continue;
                }

                return overload;
            }

            return null;
        }

        // TODO: Support named parameters
        public static Func<EvaluationResult[], EvaluationResult> GetScalarImplementation(IRExpressionNode[] argumentExpressions, IScalarFunctionImpl impl, EvaluatedExpressionKind resultKind, TypeSymbol expectedResultType)
        {
            if (resultKind == EvaluatedExpressionKind.Scalar)
            {
                int expectedNumArgs = argumentExpressions.Length;
                return (EvaluationResult[] arguments) =>
                {
                    Debug.Assert(arguments.Length == expectedNumArgs);
                    var scalarArgs = new ScalarResult[arguments.Length];
                    for (int i = 0; i < arguments.Length; i++)
                    {
                        scalarArgs[i] = (ScalarResult)arguments[i];
                    }
                    var result = impl.InvokeScalar(scalarArgs);
                    Debug.Assert(result.Type.Simplify() == expectedResultType.Simplify(), $"Evaluation produced wrong type {SchemaDisplay.GetText(result.Type)}, expected {SchemaDisplay.GetText(expectedResultType)}");
                    return result;
                };
            }
            else if (resultKind == EvaluatedExpressionKind.Columnar)
            {
                int firstColumnarArgIndex = -1;
                var argNeedsExpansion = new bool[argumentExpressions.Length];
                for (int i = 0; i < argumentExpressions.Length; i++)
                {
                    if (argumentExpressions[i].ResultKind == EvaluatedExpressionKind.Columnar)
                    {
                        if (firstColumnarArgIndex < 0)
                        {
                            firstColumnarArgIndex = i;
                        }
                    }
                    else
                    {
                        argNeedsExpansion[i] = true;
                    }
                }

                Debug.Assert(firstColumnarArgIndex >= 0);
                if (firstColumnarArgIndex < 0)
                {
                    throw new InvalidOperationException();
                }

                var expanded = new ExpandedScalarCache(argumentExpressions.Length);
                return (EvaluationResult[] arguments) =>
                {
                    Debug.Assert(arguments.Length == argNeedsExpansion.Length);

                    var numRows = ((ColumnarResult)arguments[firstColumnarArgIndex]).Column.RowCount;
                    var columnarArgs = new ColumnarResult[arguments.Length];
                    for (int i = 0; i < arguments.Length; i++)
                    {
                        columnarArgs[i] = argNeedsExpansion[i]
                            ? expanded.Get(i, (ScalarResult)arguments[i], numRows)
                            : (ColumnarResult)arguments[i];
                    }

                    var result = impl.InvokeColumnar(columnarArgs);
                    Debug.Assert(result.Type.Simplify() == expectedResultType.Simplify(), $"Evaluation produced wrong type {SchemaDisplay.GetText(result.Type)}, expected {SchemaDisplay.GetText(expectedResultType)}");
                    return result;
                };
            }
            else
            {
                throw new InvalidOperationException($"Unexpected result kind {resultKind}");
            }
        }

        public static Func<EvaluationResult[], EvaluationResult> GetWindowImplementation(IRExpressionNode[] argumentExpressions, IWindowFunctionImpl impl, EvaluatedExpressionKind resultKind, TypeSymbol expectedResultType)
        {
            if (resultKind != EvaluatedExpressionKind.Columnar)
            {
                throw new InvalidOperationException($"Unexpected result kind {resultKind}");
            }

            int firstColumnarArgIndex = -1;
            var argNeedsExpansion = new bool[argumentExpressions.Length];
            for (int i = 0; i < argumentExpressions.Length; i++)
            {
                if (argumentExpressions[i].ResultKind == EvaluatedExpressionKind.Columnar)
                {
                    if (firstColumnarArgIndex < 0)
                    {
                        firstColumnarArgIndex = i;
                    }
                }
                else
                {
                    argNeedsExpansion[i] = true;
                }
            }

            Debug.Assert(firstColumnarArgIndex >= 0);
            if (firstColumnarArgIndex < 0)
            {
                throw new InvalidOperationException();
            }

            ColumnarResult[]? lastWindowArgs = null;
            ColumnarResult? previousResult = null;
            return (EvaluationResult[] arguments) =>
            {
                Debug.Assert(arguments.Length == argNeedsExpansion.Length);

                var numRows = ((ColumnarResult)arguments[firstColumnarArgIndex]).Column.RowCount;
                var columnarArgs = new ColumnarResult[arguments.Length];
                for (int i = 0; i < arguments.Length; i++)
                {
                    if (!argNeedsExpansion[i])
                    {
                        columnarArgs[i] = (ColumnarResult)arguments[i];
                    }
                    else
                    {
                        var scalarValue = (ScalarResult)arguments[i];
                        columnarArgs[i] = new ColumnarResult(ColumnHelpers.CreateFromScalar(scalarValue.Value, scalarValue.Type, numRows));
                    }
                }

                var result = impl.InvokeWindow(columnarArgs, lastWindowArgs, previousResult);
                Debug.Assert(result.Type.Simplify() == expectedResultType.Simplify(), $"Evaluation produced wrong type {SchemaDisplay.GetText(result.Type)}, expected {SchemaDisplay.GetText(expectedResultType)}");
                lastWindowArgs = columnarArgs;
                previousResult = result;
                return result;
            };
        }
    }

    /// <summary>
    /// Remembers the column a scalar argument was last expanded into, per argument position, so a constant
    /// argument (e.g. the "foo" in <c>where x == "foo"</c>) is expanded once rather than once per chunk.
    /// Function implementations never modify their inputs, so the column can be shared.
    /// </summary>
    internal sealed class ExpandedScalarCache
    {
        private readonly object?[] _values;
        private readonly ColumnarResult?[] _columns;

        public ExpandedScalarCache(int count)
        {
            _values = new object?[count];
            _columns = new ColumnarResult?[count];
        }

        public ColumnarResult Get(int index, ScalarResult scalar, int numRows)
        {
            var cached = _columns[index];
            if (cached is null || cached.Column.RowCount != numRows || !Equals(_values[index], scalar.Value) ||
                cached.Type.Simplify() != scalar.Type.Simplify())
            {
                cached = new ColumnarResult(ColumnHelpers.CreateFromScalar(scalar.Value, scalar.Type, numRows));
                _columns[index] = cached;
                _values[index] = scalar.Value;
            }

            return cached;
        }
    }
}