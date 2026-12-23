// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Diagnostics;
using Kusto.Language.Symbols;

namespace BabyKusto.Core.Evaluation.BuiltIns.Impl
{
    internal class ToLowerFunctionImpl : IScalarFunctionImpl
    {
        public ScalarResult InvokeScalar(ScalarResult[] arguments)
        {
            Debug.Assert(arguments.Length == 1);
            return new ScalarResult(ScalarTypes.String, ((string?)arguments[0].Value ?? string.Empty).ToLowerInvariant());
        }

        public ColumnarResult InvokeColumnar(ColumnarResult[] arguments)
        {
            Debug.Assert(arguments.Length == 1);
            var column = (Column<string?>)arguments[0].Column;

            var data = new string?[column.RowCount];
            for (int i = 0; i < column.RowCount; i++)
            {
                data[i] = (column[i] ?? string.Empty).ToLowerInvariant();
            }

            return new ColumnarResult(Column.Create(ScalarTypes.String, data));
        }
    }

    internal class ToUpperFunctionImpl : IScalarFunctionImpl
    {
        public ScalarResult InvokeScalar(ScalarResult[] arguments)
        {
            Debug.Assert(arguments.Length == 1);
            return new ScalarResult(ScalarTypes.String, ((string?)arguments[0].Value ?? string.Empty).ToUpperInvariant());
        }

        public ColumnarResult InvokeColumnar(ColumnarResult[] arguments)
        {
            Debug.Assert(arguments.Length == 1);
            var column = (Column<string?>)arguments[0].Column;

            var data = new string?[column.RowCount];
            for (int i = 0; i < column.RowCount; i++)
            {
                data[i] = (column[i] ?? string.Empty).ToUpperInvariant();
            }

            return new ColumnarResult(Column.Create(ScalarTypes.String, data));
        }
    }
}
