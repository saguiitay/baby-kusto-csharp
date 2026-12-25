// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Diagnostics;
using Kusto.Language.Symbols;

namespace BabyKusto.Core.Evaluation.BuiltIns.Impl
{
    internal enum TermMatchKind
    {
        WholeString,
        Term,
        Prefix,
        Suffix,
    }

    /// <summary>
    /// has / hasprefix / hassuffix and their case-sensitive and negated forms. A term is a maximal run of
    /// letters and digits, so <c>"order-42 failed" has "42"</c> is true but <c>has "4"</c> is false.
    /// </summary>
    internal class TermMatchOperatorImpl : IScalarFunctionImpl
    {
        private readonly TermMatchKind _kind;
        private readonly StringComparison _comparison;
        private readonly bool _negate;

        public TermMatchOperatorImpl(TermMatchKind kind, bool caseSensitive, bool negate)
        {
            _kind = kind;
            _comparison = caseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
            _negate = negate;
        }

        public ScalarResult InvokeScalar(ScalarResult[] arguments)
        {
            Debug.Assert(arguments.Length == 2);
            return new ScalarResult(ScalarTypes.Bool, Matches((string?)arguments[0].Value, (string?)arguments[1].Value) != _negate);
        }

        public ColumnarResult InvokeColumnar(ColumnarResult[] arguments)
        {
            Debug.Assert(arguments.Length == 2);
            var left = (Column<string?>)arguments[0].Column;
            var right = (Column<string?>)arguments[1].Column;
            var data = new bool?[left.RowCount];
            for (int i = 0; i < data.Length; i++)
            {
                data[i] = Matches(left[i], right[i]) != _negate;
            }

            return new ColumnarResult(Column.Create(ScalarTypes.Bool, data));
        }

        internal bool Matches(string? text, string? term)
        {
            text ??= string.Empty;
            term ??= string.Empty;
            if (_kind == TermMatchKind.WholeString)
            {
                return string.Equals(text, term, _comparison);
            }

            term = term.Trim();
            if (term.Length == 0)
            {
                return true;
            }

            bool checkStart = _kind != TermMatchKind.Suffix && IsTermChar(term[0]);
            bool checkEnd = _kind != TermMatchKind.Prefix && IsTermChar(term[term.Length - 1]);
            for (int i = text.IndexOf(term, _comparison); i >= 0; i = text.IndexOf(term, i + 1, _comparison))
            {
                bool startOk = !checkStart || i == 0 || !IsTermChar(text[i - 1]);
                int end = i + term.Length;
                bool endOk = !checkEnd || end == text.Length || !IsTermChar(text[end]);
                if (startOk && endOk)
                {
                    return true;
                }

                if (i + 1 >= text.Length)
                {
                    break;
                }
            }

            return false;
        }

        private static bool IsTermChar(char c) => char.IsLetterOrDigit(c);
    }
}
