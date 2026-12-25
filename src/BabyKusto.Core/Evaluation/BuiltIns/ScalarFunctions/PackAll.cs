// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using Kusto.Language.Symbols;

namespace BabyKusto.Core.Evaluation.BuiltIns.Impl
{
    /// <summary>
    /// pack_all([ignore_null_empty]): the translator passes every column of the row scope as an argument.
    /// </summary>
    internal class PackAllFunctionImpl : IScalarFunctionImpl
    {
        private readonly string[] _names;
        private readonly bool _ignoreNullEmpty;

        public PackAllFunctionImpl(string[] names, bool ignoreNullEmpty)
        {
            _names = names;
            _ignoreNullEmpty = ignoreNullEmpty;
        }

        public ScalarResult InvokeScalar(ScalarResult[] arguments)
        {
            Debug.Assert(arguments.Length == _names.Length);
            var obj = new JsonObject();
            for (int c = 0; c < arguments.Length; c++)
            {
                Add(obj, _names[c], arguments[c].Value);
            }

            return new ScalarResult(ScalarTypes.Dynamic, obj);
        }

        public ColumnarResult InvokeColumnar(ColumnarResult[] arguments)
        {
            Debug.Assert(arguments.Length == _names.Length);
            var rowCount = arguments.Length == 0 ? 0 : arguments[0].Column.RowCount;
            var raw = new Array[arguments.Length];
            for (int c = 0; c < arguments.Length; c++)
            {
                raw[c] = arguments[c].Column.RawData;
            }

            var data = new JsonNode?[rowCount];
            for (int i = 0; i < rowCount; i++)
            {
                var obj = new JsonObject();
                for (int c = 0; c < raw.Length; c++)
                {
                    Add(obj, _names[c], raw[c].GetValue(i));
                }

                data[i] = obj;
            }

            return new ColumnarResult(Column.Create(ScalarTypes.Dynamic, data));
        }

        private void Add(JsonObject obj, string name, object? value)
        {
            if (_ignoreNullEmpty && (value is null || value is string { Length: 0 }))
            {
                return;
            }

            obj[name] = value switch
            {
                null => null,
                JsonNode n => n.DeepClone(),
                string s => JsonValue.Create(s),
                bool b => JsonValue.Create(b),
                int n => JsonValue.Create(n),
                long n => JsonValue.Create(n),
                double d => JsonValue.Create(d),
                decimal d => JsonValue.Create(d),
                DateTime dt => JsonValue.Create(dt.ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ", CultureInfo.InvariantCulture)),
                TimeSpan ts => JsonValue.Create(ts.ToString("c", CultureInfo.InvariantCulture)),
                _ => JsonValue.Create(Convert.ToString(value, CultureInfo.InvariantCulture)),
            };
        }
    }
}
