// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Runtime.CompilerServices;
using Kusto.Language.Symbols;

namespace BabyKusto.Core.Evaluation.BuiltIns.Impl
{
    internal class ToIntStringFunctionImpl : IScalarFunctionImpl
    {
        public ScalarResult InvokeScalar(ScalarResult[] arguments)
        {
            Debug.Assert(arguments.Length == 1);
            var stringValue = (string?)arguments[0].Value;
            return new ScalarResult(ScalarTypes.Int, Impl(stringValue));
        }

        public ColumnarResult InvokeColumnar(ColumnarResult[] arguments)
        {
            Debug.Assert(arguments.Length == 1);
            var column = (Column<string?>)arguments[0].Column;

            var data = new int?[column.RowCount];
            for (int i = 0; i < column.RowCount; i++)
            {
                data[i] = Impl(column[i]);
            }
            return new ColumnarResult(Column.Create(ScalarTypes.Int, data));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static int? Impl(string? input)
        {
            return int.TryParse(input, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedResult)
                ? parsedResult
                : (double.TryParse(input, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out var parsedDouble) && !double.IsNaN(parsedDouble) && !double.IsInfinity(parsedDouble))
                    ? (int)parsedDouble
                    : null;
        }
    }

    internal class ToLongStringFunctionImpl : IScalarFunctionImpl
    {
        public ScalarResult InvokeScalar(ScalarResult[] arguments)
        {
            Debug.Assert(arguments.Length == 1);
            var stringValue = (string?)arguments[0].Value;
            return new ScalarResult(ScalarTypes.Long, Impl(stringValue));
        }

        public ColumnarResult InvokeColumnar(ColumnarResult[] arguments)
        {
            Debug.Assert(arguments.Length == 1);
            var column = (Column<string?>)arguments[0].Column;

            var data = new long?[column.RowCount];
            for (int i = 0; i < column.RowCount; i++)
            {
                data[i] = Impl(column[i]);
            }
            return new ColumnarResult(Column.Create(ScalarTypes.Long, data));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static long? Impl(string? input)
        {
            return long.TryParse(input, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedResult)
                ? parsedResult
                : (double.TryParse(input, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out var parsedDouble) && !double.IsNaN(parsedDouble) && !double.IsInfinity(parsedDouble))
                    ? (long)parsedDouble
                    : null;
        }
    }

    internal class ToDoubleStringFunctionImpl : IScalarFunctionImpl
    {
        public ScalarResult InvokeScalar(ScalarResult[] arguments)
        {
            Debug.Assert(arguments.Length == 1);
            var stringValue = (string?)arguments[0].Value;
            return new ScalarResult(ScalarTypes.Real, Impl(stringValue));
        }

        public ColumnarResult InvokeColumnar(ColumnarResult[] arguments)
        {
            Debug.Assert(arguments.Length == 1);
            var column = (Column<string?>)arguments[0].Column;

            var data = new double?[column.RowCount];
            for (int i = 0; i < column.RowCount; i++)
            {
                data[i] = Impl(column[i]);
            }
            return new ColumnarResult(Column.Create(ScalarTypes.Real, data));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static double? Impl(string? input)
        {
            return double.TryParse(input, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out var parsedResult) ? parsedResult : null;
        }
    }

    internal class ToBoolStringFunctionImpl : IScalarFunctionImpl
    {
        public ScalarResult InvokeScalar(ScalarResult[] arguments)
        {
            Debug.Assert(arguments.Length == 1);
            var stringValue = (string?)arguments[0].Value;
            return new ScalarResult(ScalarTypes.Bool, Impl(stringValue));
        }

        public ColumnarResult InvokeColumnar(ColumnarResult[] arguments)
        {
            Debug.Assert(arguments.Length == 1);
            var column = (Column<string?>)arguments[0].Column;

            var data = new bool?[column.RowCount];
            for (int i = 0; i < column.RowCount; i++)
            {
                data[i] = Impl(column[i]);
            }
            return new ColumnarResult(Column.Create(ScalarTypes.Bool, data));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool? Impl(string? input)
        {
            return bool.TryParse(input, out var parsedResult)
                ? parsedResult
                : long.TryParse(input, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedLong)
                    ? parsedLong != 0
                    : null;
        }
    }

    /// <summary>
    /// toint/tolong/todouble/tobool over dynamic values, without the string round trip: numbers and
    /// booleans convert directly, strings parse like the string overloads, and anything else is null.
    /// </summary>
    internal sealed class ToScalarFromDynamicFunctionImpl<T> : IScalarFunctionImpl
        where T : struct
    {
        private readonly TypeSymbol _type;
        private readonly Func<JsonNode?, T?> _convert;

        private ToScalarFromDynamicFunctionImpl(TypeSymbol type, Func<JsonNode?, T?> convert)
        {
            _type = type;
            _convert = convert;
        }

        public static ToScalarFromDynamicFunctionImpl<int> ToInt() => new(ScalarTypes.Int, static n => n switch
        {
            JsonValue v when v.GetValueKind() == JsonValueKind.Number => v.TryGetValue<int>(out var i) ? i : ToIntStringFunctionImpl.Impl(v.ToString()),
            JsonValue v when v.TryGetValue<string>(out var s) => ToIntStringFunctionImpl.Impl(s),
            _ => null,
        });

        public static ToScalarFromDynamicFunctionImpl<long> ToLong() => new(ScalarTypes.Long, static n => n switch
        {
            JsonValue v when v.GetValueKind() == JsonValueKind.Number => v.TryGetValue<long>(out var l) ? l : ToLongStringFunctionImpl.Impl(v.ToString()),
            JsonValue v when v.TryGetValue<string>(out var s) => ToLongStringFunctionImpl.Impl(s),
            _ => null,
        });

        public static ToScalarFromDynamicFunctionImpl<double> ToDouble() => new(ScalarTypes.Real, static n => n switch
        {
            JsonValue v when v.GetValueKind() == JsonValueKind.Number => v.TryGetValue<double>(out var d) ? d : ToDoubleStringFunctionImpl.Impl(v.ToString()),
            JsonValue v when v.TryGetValue<string>(out var s) => ToDoubleStringFunctionImpl.Impl(s),
            _ => null,
        });

        public static ToScalarFromDynamicFunctionImpl<bool> ToBool() => new(ScalarTypes.Bool, static n => n switch
        {
            JsonValue v when v.GetValueKind() is JsonValueKind.True or JsonValueKind.False => v.GetValueKind() == JsonValueKind.True,
            JsonValue v when v.GetValueKind() == JsonValueKind.Number => ToBoolStringFunctionImpl.Impl(v.ToString()),
            JsonValue v when v.TryGetValue<string>(out var s) => ToBoolStringFunctionImpl.Impl(s),
            _ => null,
        });

        public ScalarResult InvokeScalar(ScalarResult[] arguments)
        {
            Debug.Assert(arguments.Length == 1);
            return new ScalarResult(_type, _convert((JsonNode?)arguments[0].Value));
        }

        public ColumnarResult InvokeColumnar(ColumnarResult[] arguments)
        {
            Debug.Assert(arguments.Length == 1);
            var input = ((Column<JsonNode?>)arguments[0].Column).Data;
            var data = new T?[input.Length];
            for (int i = 0; i < data.Length; i++)
            {
                data[i] = _convert(input[i]);
            }
            return new ColumnarResult(Column.Create(_type, data));
        }
    }

    /// <summary>tolong(real): truncates toward zero; NaN and infinities are null.</summary>
    internal sealed class ToLongFromRealFunctionImpl : IScalarFunctionImpl
    {
        public ScalarResult InvokeScalar(ScalarResult[] arguments) =>
            new(ScalarTypes.Long, Impl((double?)arguments[0].Value));

        public ColumnarResult InvokeColumnar(ColumnarResult[] arguments)
        {
            var input = ((Column<double?>)arguments[0].Column).Data;
            var data = new long?[input.Length];
            for (int i = 0; i < data.Length; i++)
            {
                data[i] = Impl(input[i]);
            }
            return new ColumnarResult(Column.Create(ScalarTypes.Long, data));
        }

        private static long? Impl(double? value) => value is { } d && double.IsFinite(d) ? (long)d : null;
    }

    /// <summary>A conversion whose input already has the result type (e.g. todouble(real)).</summary>
    internal sealed class IdentityFunctionImpl : IScalarFunctionImpl
    {
        public ScalarResult InvokeScalar(ScalarResult[] arguments) => arguments[0];

        public ColumnarResult InvokeColumnar(ColumnarResult[] arguments) => arguments[0];
    }
}