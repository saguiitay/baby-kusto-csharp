// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Generic;
using System.Linq;
using BabyKusto.Core.Evaluation.BuiltIns;

namespace BabyKusto.Core
{
    /// <summary>The KQL surface BabyKusto implements, for tools that want to tell users what they can write.</summary>
    public static class BabyKustoCapabilities
    {
        /// <summary>Tabular operators (and statements) the translator handles.</summary>
        public static IReadOnlyList<string> QueryOperators { get; } = new[]
        {
            "where", "project", "project-away", "project-keep", "project-rename", "project-reorder", "extend",
            "summarize ... by", "count", "distinct", "join (inner, innerunique, leftouter, rightouter, fullouter, leftanti, rightanti, leftsemi, rightsemi)",
            "union", "order by / sort by", "take / limit", "top", "mv-expand", "serialize", "print", "render",
            "let", "datatable", "materialize", "toscalar",
        };

        /// <summary>Expression operators that are not plain functions.</summary>
        public static IReadOnlyList<string> ExpressionOperators { get; } = new[]
        {
            "=~", "!~", "in", "in~", "!in", "!in~", "has_any", "has_all", "between", "!between",
        };

        public static IReadOnlyList<string> ScalarFunctions => BuiltInScalarFunctions.Names.Append("pack_all").Append("case").Distinct().OrderBy(n => n).ToArray();

        public static IReadOnlyList<string> AggregateFunctions => BuiltInAggregates.Names.Append("arg_max").Append("arg_min").Distinct().OrderBy(n => n).ToArray();

        public static IReadOnlyList<string> WindowFunctions => BuiltInWindowFunctions.Names.Distinct().OrderBy(n => n).ToArray();

        public static IReadOnlyList<string> Operators => BuiltInOperators.Names.Distinct().OrderBy(n => n).ToArray();
    }
}
