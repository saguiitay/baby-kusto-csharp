// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Text.RegularExpressions;
using Kusto.Language.Syntax;

namespace BabyKusto.Core
{
    /// <summary>
    /// Thrown when a query is valid KQL but uses a construct that BabyKusto does not implement.
    /// </summary>
    public class UnsupportedKqlException : NotImplementedException
    {
        public UnsupportedKqlException(string construct, string queryText)
            : base($"{construct} is not supported by BabyKusto (in `{queryText}`).")
        {
            Construct = construct;
            QueryText = queryText;
        }

        /// <summary>Short description of the unsupported construct, e.g. "function gettype(dynamic)".</summary>
        public string Construct { get; }

        /// <summary>The part of the query that uses the construct.</summary>
        public string QueryText { get; }

        internal static UnsupportedKqlException For(string construct, SyntaxNode node) => new(construct, Snippet(node));

        internal static string Snippet(SyntaxNode node)
        {
            var text = Regex.Replace(node.ToString(IncludeTrivia.Interior), @"\s+", " ").Trim();
            return text.Length <= 120 ? text : text.Substring(0, 117) + "...";
        }
    }
}
