// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Globalization;
using System.Text.Json.Nodes;

namespace BabyKusto.Cli;

internal static class Output
{
    /// <summary>Converts a result value to a JSON-friendly, size-bounded cell.</summary>
    public static object? Cell(object? value, int maxChars, out bool truncated)
    {
        truncated = false;
        switch (value)
        {
            case null: return null;
            case double d: return double.IsFinite(d) ? d : null;
            case DateTime dt: return DateTime.SpecifyKind(dt, DateTimeKind.Utc).ToString("O", CultureInfo.InvariantCulture);
            case TimeSpan ts: return ts.ToString("c", CultureInfo.InvariantCulture);
            case string s when s.Length > maxChars:
                truncated = true;
                return s[..maxChars] + $"…[+{s.Length - maxChars} chars]";
            case JsonNode node:
                var json = node.ToJsonString();
                if (json.Length <= maxChars) return node;
                truncated = true;
                return json[..maxChars] + $"…[+{json.Length - maxChars} chars]";
            default: return value;
        }
    }
}
