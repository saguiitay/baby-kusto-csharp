// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Diagnostics;
using Kusto.Language.Symbols;

namespace BabyKusto.Core.Evaluation.BuiltIns.Impl
{
    /// <summary>min/max over a string column (ordinal comparison; empty strings are ignored like nulls).</summary>
    internal class StringMinMaxAggregateImpl : IAggregateImpl
    {
        private readonly bool _max;

        public StringMinMaxAggregateImpl(bool max)
        {
            _max = max;
        }

        public ScalarResult Invoke(ITableChunk chunk, ColumnarResult[] arguments)
        {
            Debug.Assert(arguments.Length == 1);
            var column = (Column<string?>)arguments[0].Column;
            string? best = null;
            for (int i = 0; i < column.RowCount; i++)
            {
                var v = column[i];
                if (string.IsNullOrEmpty(v))
                {
                    continue;
                }

                if (best == null || (string.CompareOrdinal(v, best) is var cmp && (_max ? cmp > 0 : cmp < 0)))
                {
                    best = v;
                }
            }

            return new ScalarResult(ScalarTypes.String, best ?? string.Empty);
        }
    }

    /// <summary>Wraps an aggregate so extra trailing arguments (such as dcount's accuracy hint) are ignored.</summary>
    internal class IgnoreTrailingArgumentsAggregateImpl : IAggregateImpl
    {
        private readonly IAggregateImpl _inner;
        private readonly int _keep;

        public IgnoreTrailingArgumentsAggregateImpl(IAggregateImpl inner, int keep)
        {
            _inner = inner;
            _keep = keep;
        }

        public ScalarResult Invoke(ITableChunk chunk, ColumnarResult[] arguments)
        {
            return _inner.Invoke(chunk, arguments.AsSpan(0, _keep).ToArray());
        }
    }
}
