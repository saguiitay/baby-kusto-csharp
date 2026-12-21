// Licensed under the MIT License.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace BabyKusto.Cli;

public static class Ga4Source
{
    private const int RowLimit = 5000;
    private const int ResponseLimit = 8 * 1024 * 1024;

    public static async Task FetchAsync(string property, string start, string end,
        string[] dimensions, string[] metrics, string output, CancellationToken ct)
    {
        if (!Regex.IsMatch(property, @"\A[1-9][0-9]{0,18}\z"))
            throw new ArgumentException("Use a numeric GA4 property ID, not a measurement ID.");
        if (!DateOnly.TryParseExact(start, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var first) ||
            !DateOnly.TryParseExact(end, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var last) ||
            last < first || last.DayNumber - first.DayNumber >= 92)
            throw new ArgumentException("Specify an inclusive date range of 1–92 days using YYYY-MM-DD.");
        var names = dimensions.Concat(metrics).ToArray();
        if (dimensions.Length > 9 || metrics.Length is < 1 or > 10 ||
            names.Any(n => !Regex.IsMatch(n, @"\A[A-Za-z][A-Za-z0-9_]{0,63}\z")) ||
            names.Distinct(StringComparer.OrdinalIgnoreCase).Count() != names.Length)
            throw new ArgumentException("Use up to 9 dimensions and 1–10 metrics with distinct, simple GA4 API names.");

        var token = Environment.GetEnvironmentVariable("GA4_ACCESS_TOKEN");
        if (string.IsNullOrWhiteSpace(token) || token.Length > 8192 || token.Any(char.IsWhiteSpace))
            throw new InvalidOperationException("Set GA4_ACCESS_TOKEN outside the agent with a read-only Google OAuth access token.");

        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            MaxResponseContentBufferSize = ResponseLimit,
            Timeout = TimeSpan.FromSeconds(35)
        };
        using var request = new HttpRequestMessage(HttpMethod.Post,
            $"https://analyticsdata.googleapis.com/v1beta/properties/{property}:runReport");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Content = JsonContent.Create(new
        {
            dateRanges = new[] { new { startDate = start, endDate = end } },
            dimensions = dimensions.Select(name => new { name }),
            metrics = metrics.Select(name => new { name }),
            limit = RowLimit.ToString(CultureInfo.InvariantCulture)
        });
        using var reply = await http.SendAsync(request, ct).ConfigureAwait(false);
        if (!reply.IsSuccessStatusCode)
            throw new InvalidOperationException($"GA4 runReport returned HTTP {(int)reply.StatusCode}. Check property permissions, token scope or expiry, and field compatibility.");
        using var data = JsonDocument.Parse(await reply.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false));

        var snapshot = BuildSnapshot(data.RootElement, property, start, end, dimensions, metrics);
        // Do not overwrite user data. Stage in the destination directory and publish the complete file atomically.
        var target = Path.GetFullPath(output);
        var temp = Path.Combine(Path.GetDirectoryName(target)!, $".ga4-{Guid.NewGuid():N}.tmp");
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        var created = false;
        try
        {
            await using (var stream = new FileStream(temp, options))
            {
                created = true;
                await JsonSerializer.SerializeAsync(stream, snapshot, cancellationToken: ct).ConfigureAwait(false);
            }
            File.Move(temp, target);
            created = false;
        }
        finally
        {
            if (created)
                File.Delete(temp);
        }
    }

    internal static object BuildSnapshot(JsonElement report, string property, string start, string end,
        string[] dimensions, string[] metrics)
    {
        var dimensionHeaders = GetArray(report, "dimensionHeaders");
        var metricHeaders = GetArray(report, "metricHeaders");
        static string Name(JsonElement header) => header.GetProperty("name").GetString() ?? "";
        if (!dimensions.SequenceEqual(dimensionHeaders.Select(Name)) ||
            !metrics.SequenceEqual(metricHeaders.Select(Name)))
            throw new InvalidDataException("GA4 report headers do not match the requested report grain.");

        var metricTypes = metricHeaders.Select(h => h.GetProperty("type").GetString()).ToArray();
        if (metricTypes.Any(t => t is null or "METRIC_TYPE_UNSPECIFIED" || !t.StartsWith("TYPE_", StringComparison.Ordinal)))
            throw new InvalidDataException("GA4 returned an unknown metric type.");
        var columns = dimensions.Select(name => new { name, type = "string" })
            .Concat(metrics.Select((name, i) => new { name, type = metricTypes[i] == "TYPE_INTEGER" ? "long" : "real" })).ToArray();

        var inputRows = GetArray(report, "rows");
        if (inputRows.Length > RowLimit)
            throw new InvalidDataException("GA4 response exceeded the requested row cap.");
        var rows = new List<object?[]>(inputRows.Length);
        foreach (var row in inputRows)
        {
            var dimensionValues = GetArray(row, "dimensionValues");
            var metricValues = GetArray(row, "metricValues");
            if (dimensionValues.Length != dimensions.Length || metricValues.Length != metrics.Length)
                throw new InvalidDataException("GA4 row does not match the report schema.");
            var cells = new object?[columns.Length];
            for (var i = 0; i < dimensionValues.Length; ++i)
                cells[i] = dimensionValues[i].GetProperty("value").GetString() ?? "";
            for (var i = 0; i < metricValues.Length; ++i)
            {
                var value = metricValues[i].TryGetProperty("value", out var entry) ? entry.GetString() : null;
                if (string.IsNullOrEmpty(value))
                    continue;
                if (metricTypes[i] == "TYPE_INTEGER")
                {
                    if (!long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number))
                        throw new InvalidDataException("Invalid GA4 integer metric.");
                    cells[dimensions.Length + i] = number;
                }
                else
                {
                    if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) || !double.IsFinite(number))
                        throw new InvalidDataException("Invalid GA4 real metric.");
                    cells[dimensions.Length + i] = number;
                }
            }
            rows.Add(cells);
        }

        var total = report.TryGetProperty("rowCount", out var count) ? count.GetInt32() : rows.Count;
        if (total < rows.Count)
            throw new InvalidDataException("GA4 returned an inconsistent row count.");
        var metadata = new
        {
            source = "ga4-data-api",
            property, startDate = start, endDate = end, dimensions, metrics, metricTypes,
            returnedRows = rows.Count, totalRows = total, truncated = total > rows.Count,
            reporting = report.TryGetProperty("metadata", out var reportMetadata) ? reportMetadata.Clone() : (JsonElement?)null
        };
        return new { columns, rows, metadata };
    }

    private static JsonElement[] GetArray(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out var value) ? value.EnumerateArray().ToArray() : Array.Empty<JsonElement>();
}
