// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using BabyKusto.Core.Extensions;
using Kusto.Language.Symbols;

namespace BabyKusto.Core.Evaluation.BuiltIns.Impl
{
    internal class GetTypeFunctionImpl : IScalarFunctionImpl
    {
        public ScalarResult InvokeScalar(ScalarResult[] arguments)
        {
            Debug.Assert(arguments.Length == 1);
            return new ScalarResult(ScalarTypes.String, Impl(arguments[0].Value, arguments[0].Type));
        }

        public ColumnarResult InvokeColumnar(ColumnarResult[] arguments)
        {
            Debug.Assert(arguments.Length == 1);
            var column = arguments[0].Column;
            var raw = column.RawData;
            var data = new string?[column.RowCount];
            for (int i = 0; i < data.Length; i++)
            {
                data[i] = Impl(raw.GetValue(i), column.Type);
            }

            return new ColumnarResult(Column.Create(ScalarTypes.String, data));
        }

        internal static string Impl(object? value, TypeSymbol type)
        {
            if (type.Simplify() != ScalarTypes.Dynamic)
            {
                return type.Simplify()!.Name;
            }

            return value switch
            {
                null => "null",
                JsonObject => "dictionary",
                JsonArray => "array",
                JsonValue v => v.GetValueKind() switch
                {
                    JsonValueKind.String => "string",
                    JsonValueKind.True or JsonValueKind.False => "bool",
                    JsonValueKind.Number => v.TryGetValue<long>(out _) ? "long" : IsIntegral(v) ? "long" : "real",
                    JsonValueKind.Null => "null",
                    _ => "string",
                },
                _ => "string",
            };
        }

        private static bool IsIntegral(JsonValue v)
        {
            var text = v.ToJsonString();
            return text.IndexOfAny(new[] { '.', 'e', 'E' }) < 0;
        }
    }
}
