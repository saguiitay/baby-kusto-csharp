// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.RegularExpressions;
using Kusto.Language.Symbols;

namespace BabyKusto.Core.Evaluation.BuiltIns.Impl
{
    /// <summary>
    /// trim(regex, source), trim_start(regex, source) and trim_end(regex, source):
    /// removes repeated leading and/or trailing matches of the regex.
    /// </summary>
    internal class TrimFunctionImpl : IScalarFunctionImpl
    {
        private static readonly ConcurrentDictionary<(string, bool, bool), Regex> Cache = new();
        private readonly bool _start;
        private readonly bool _end;

        public TrimFunctionImpl(bool start, bool end)
        {
            _start = start;
            _end = end;
        }

        public ScalarResult InvokeScalar(ScalarResult[] arguments)
        {
            Debug.Assert(arguments.Length == 2);
            return new ScalarResult(ScalarTypes.String, Impl((string?)arguments[0].Value, (string?)arguments[1].Value));
        }

        public ColumnarResult InvokeColumnar(ColumnarResult[] arguments)
        {
            Debug.Assert(arguments.Length == 2);
            var patterns = (Column<string?>)arguments[0].Column;
            var sources = (Column<string?>)arguments[1].Column;
            var data = new string?[sources.RowCount];
            string? lastPattern = null;
            Regex? lastRegex = null;
            for (int i = 0; i < data.Length; i++)
            {
                var pattern = patterns[i];
                var source = sources[i] ?? string.Empty;
                if (string.IsNullOrEmpty(pattern) || source.Length == 0)
                {
                    data[i] = source;
                    continue;
                }

                if (lastRegex is null || !ReferenceEquals(pattern, lastPattern) && !string.Equals(pattern, lastPattern, System.StringComparison.Ordinal))
                {
                    lastRegex = GetRegex(pattern);
                    lastPattern = pattern;
                }

                data[i] = lastRegex.Replace(source, string.Empty);
            }

            return new ColumnarResult(Column.Create(ScalarTypes.String, data));
        }

        private string Impl(string? pattern, string? source)
        {
            source ??= string.Empty;
            if (string.IsNullOrEmpty(pattern) || source.Length == 0)
            {
                return source;
            }

            return GetRegex(pattern).Replace(source, string.Empty);
        }

        private Regex GetRegex(string pattern)
        {
            if (Cache.Count >= 256 && !Cache.ContainsKey((pattern, _start, _end)))
            {
                Cache.Clear();
            }

            return Cache.GetOrAdd((pattern, _start, _end), static key =>
            {
                var (p, s, e) = key;
                var parts = new System.Collections.Generic.List<string>();
                if (s) parts.Add($"^(?:{p})+");
                if (e) parts.Add($"(?:{p})+$");
                return new Regex(string.Join("|", parts), RegexOptions.CultureInvariant);

            });

        }
    }
}
