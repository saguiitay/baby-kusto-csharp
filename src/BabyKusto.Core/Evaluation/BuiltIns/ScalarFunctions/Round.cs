// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Diagnostics;
using Kusto.Language.Symbols;

namespace BabyKusto.Core.Evaluation.BuiltIns.Impl
{
    internal class RoundRealFunctionImpl : IScalarFunctionImpl
    {
        public ScalarResult InvokeScalar(ScalarResult[] arguments)
        {
            Debug.Assert(arguments.Length is 1 or 2);
            var value = (double?)arguments[0].Value;
            var precision = arguments.Length == 2 ? (long?)arguments[1].Value : 0;
            return new ScalarResult(ScalarTypes.Real, Impl(value, precision));
        }

        public ColumnarResult InvokeColumnar(ColumnarResult[] arguments)
        {
            Debug.Assert(arguments.Length is 1 or 2);
            var values = (Column<double?>)arguments[0].Column;
            var precisions = arguments.Length == 2 ? (Column<long?>)arguments[1].Column : null;

            var data = new double?[values.RowCount];
            for (int i = 0; i < values.RowCount; i++)
            {
                data[i] = Impl(values[i], precisions == null ? 0 : precisions[i]);
            }

            return new ColumnarResult(Column.Create(ScalarTypes.Real, data));
        }

        internal static double? Impl(double? value, long? precision)
        {
            if (value == null || precision == null)
            {
                return null;
            }

            if (precision >= 0)
            {
                return precision <= 15
                    ? Math.Round(value.Value, (int)precision.Value, MidpointRounding.AwayFromZero)
                    : value.Value;
            }

            var scale = Math.Pow(10, -precision.Value);
            return Math.Round(value.Value / scale, MidpointRounding.AwayFromZero) * scale;
        }
    }

    internal class RoundLongFunctionImpl : IScalarFunctionImpl
    {
        public ScalarResult InvokeScalar(ScalarResult[] arguments)
        {
            Debug.Assert(arguments.Length is 1 or 2);
            var value = (long?)arguments[0].Value;
            var precision = arguments.Length == 2 ? (long?)arguments[1].Value : 0;
            return new ScalarResult(ScalarTypes.Long, Impl(value, precision));
        }

        public ColumnarResult InvokeColumnar(ColumnarResult[] arguments)
        {
            Debug.Assert(arguments.Length is 1 or 2);
            var values = (Column<long?>)arguments[0].Column;
            var precisions = arguments.Length == 2 ? (Column<long?>)arguments[1].Column : null;

            var data = new long?[values.RowCount];
            for (int i = 0; i < values.RowCount; i++)
            {
                data[i] = Impl(values[i], precisions == null ? 0 : precisions[i]);
            }

            return new ColumnarResult(Column.Create(ScalarTypes.Long, data));
        }

        internal static long? Impl(long? value, long? precision)
        {
            if (value == null || precision == null)
            {
                return null;
            }

            if (precision >= 0)
            {
                return value;
            }

            if (precision < -18)
            {
                return 0;
            }

            long scale = 1;
            for (long i = 0; i < -precision.Value; i++)
            {
                scale *= 10;
            }

            var quotient = Math.DivRem(value.Value, scale, out var remainder);
            if (Math.Abs(remainder) * 2 >= scale)
            {
                quotient += Math.Sign(value.Value);
            }

            return quotient * scale;
        }
    }

    internal class RoundIntFunctionImpl : IScalarFunctionImpl
    {
        public ScalarResult InvokeScalar(ScalarResult[] arguments)
        {
            Debug.Assert(arguments.Length is 1 or 2);
            var value = (int?)arguments[0].Value;
            var precision = arguments.Length == 2 ? (long?)arguments[1].Value : 0;
            return new ScalarResult(ScalarTypes.Int, (int?)RoundLongFunctionImpl.Impl(value, precision));
        }

        public ColumnarResult InvokeColumnar(ColumnarResult[] arguments)
        {
            Debug.Assert(arguments.Length is 1 or 2);
            var values = (Column<int?>)arguments[0].Column;
            var precisions = arguments.Length == 2 ? (Column<long?>)arguments[1].Column : null;

            var data = new int?[values.RowCount];
            for (int i = 0; i < values.RowCount; i++)
            {
                data[i] = (int?)RoundLongFunctionImpl.Impl(values[i], precisions == null ? 0 : precisions[i]);
            }

            return new ColumnarResult(Column.Create(ScalarTypes.Int, data));
        }
    }
}
