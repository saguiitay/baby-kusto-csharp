// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using BabyKusto.Core.Extensions;
using Kusto.Language.Symbols;

namespace BabyKusto.Core.Evaluation.BuiltIns.Impl
{
    /// <summary>
    /// Shared implementation of isnull/isnotnull/isempty/isnotempty for any argument type.
    /// Strings are never null in Kusto (a missing string is empty), so isnull(string) is always false.
    /// </summary>
    internal class NullCheckFunctionImpl : IScalarFunctionImpl
    {
        private readonly bool _checkEmpty;
        private readonly bool _negate;

        public NullCheckFunctionImpl(bool checkEmpty, bool negate)
        {
            _checkEmpty = checkEmpty;
            _negate = negate;
        }

        public ScalarResult InvokeScalar(ScalarResult[] arguments)
        {
            Debug.Assert(arguments.Length == 1);
            return new ScalarResult(ScalarTypes.Bool, Check(arguments[0].Value, arguments[0].Type));
        }

        public ColumnarResult InvokeColumnar(ColumnarResult[] arguments)
        {
            Debug.Assert(arguments.Length == 1);
            var column = arguments[0].Column;
            var data = new bool?[column.RowCount];
            switch (column)
            {
                case Column<string> strings:
                    var values = strings.Data;
                    for (int i = 0; i < data.Length; i++)
                    {
                        data[i] = (_checkEmpty && string.IsNullOrEmpty(values[i])) != _negate;
                    }
                    break;
                case Column<JsonNode> nodes:
                    for (int i = 0; i < data.Length; i++)
                    {
                        data[i] = Check(nodes.Data[i], ScalarTypes.Dynamic);
                    }
                    break;
                default:
                    for (int i = 0; i < data.Length; i++)
                    {
                        data[i] = column.IsNull(i) != _negate;
                    }
                    break;
            }

            return new ColumnarResult(Column.Create(ScalarTypes.Bool, data));
        }

        private bool Check(object? value, TypeSymbol type)
        {
            bool matches;
            if (type.Simplify() == ScalarTypes.String)
            {
                matches = _checkEmpty && string.IsNullOrEmpty((string?)value);
            }
            else
            {
                matches = value switch
                {
                    null => true,
                    JsonValue v when _checkEmpty && v.GetValueKind() == JsonValueKind.String => v.GetValue<string>().Length == 0,
                    JsonValue v => v.GetValueKind() == JsonValueKind.Null,
                    _ => false,
                };
            }

            return matches != _negate;
        }
    }
}
