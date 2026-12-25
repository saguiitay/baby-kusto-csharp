// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

namespace BabyKusto.Core.Evaluation.BuiltIns.Impl
{
    internal sealed class CaseFunctionImpl : IScalarFunctionImpl
    {
        public ScalarResult InvokeScalar(ScalarResult[] arguments)
        {
            for (int i = 0; i < arguments.Length - 1; i += 2)
            {
                if (arguments[i].Value is true) return arguments[i + 1];
            }
            return arguments[^1];
        }

        public ColumnarResult InvokeColumnar(ColumnarResult[] arguments)
        {
            var fallback = arguments[^1].Column;
            var result = fallback.CreateBuilder();
            for (int row = 0; row < fallback.RowCount; row++)
            {
                var selected = fallback;
                for (int i = 0; i < arguments.Length - 1; i += 2)
                {
                    if (((Column<bool?>)arguments[i].Column)[row] == true)
                    {
                        selected = arguments[i + 1].Column;
                        break;
                    }
                }
                selected.AppendTo(result, row);
            }
            return new ColumnarResult(result.ToColumn());
        }
    }
}
