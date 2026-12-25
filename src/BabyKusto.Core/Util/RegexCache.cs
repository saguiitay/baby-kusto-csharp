// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Concurrent;
using System.Text.RegularExpressions;

namespace BabyKusto.Core.Util
{
    /// <summary>
    /// Bounded cache of constructed regexes, shared by the regex functions so a pattern is parsed once per
    /// process rather than once per chunk or row. Patterns that apply to a whole column are compiled; patterns
    /// that vary per row stay interpreted, since compiling each of many distinct patterns costs more than it saves.
    /// </summary>
    internal static class RegexCache
    {
        private const int Capacity = 256;

        // Compiling costs about a millisecond; below this many rows the interpreter is cheaper overall.
        private const int CompileThreshold = 1024;
        private static readonly ConcurrentDictionary<(string Pattern, RegexOptions Options), Regex> Cache = new();

        public static Regex Get(string? pattern, RegexOptions options = RegexOptions.None)
        {
            var key = (pattern ?? string.Empty, options);
            if (Cache.TryGetValue(key, out var regex))
            {
                return regex;
            }

            regex = new Regex(key.Item1, options);
            if (Cache.Count >= Capacity)
            {
                Cache.Clear();
            }

            return Cache.GetOrAdd(key, regex);
        }

        /// <summary>
        /// Returns the regex for each row of <paramref name="patterns"/>, compiling it when every row has the same
        /// pattern (the common case of a constant pattern) over enough rows to pay for compiling, and reusing the previous row's regex when unchanged.
        /// </summary>
        public static RowRegexes ForColumn(Column<string?> patterns, RegexOptions options = RegexOptions.None) =>
            new(patterns.Data, patterns.RowCount >= CompileThreshold && IsConstant(patterns.Data) ? options | RegexOptions.Compiled : options);

        private static bool IsConstant(string?[] values)
        {
            if (values.Length == 0)
            {
                return true;
            }

            var first = values[0];
            for (int i = 1; i < values.Length; i++)
            {
                if (!ReferenceEquals(values[i], first) && !string.Equals(values[i], first, StringComparison.Ordinal))
                {
                    return false;
                }
            }

            return true;
        }

        internal struct RowRegexes
        {
            private readonly string?[] _patterns;
            private readonly RegexOptions _options;
            private string? _lastPattern;
            private Regex? _last;

            public RowRegexes(string?[] patterns, RegexOptions options)
            {
                _patterns = patterns;
                _options = options;
                _lastPattern = null;
                _last = null;
            }

            public Regex this[int row]
            {
                get
                {
                    var pattern = _patterns[row];
                    if (_last is null || !(ReferenceEquals(pattern, _lastPattern) || string.Equals(pattern, _lastPattern, StringComparison.Ordinal)))
                    {
                        _last = Get(pattern, _options);
                        _lastPattern = pattern;
                    }

                    return _last;
                }
            }
        }
    }
}
