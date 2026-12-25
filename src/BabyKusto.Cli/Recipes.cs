// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Text.RegularExpressions;
using BabyKusto.Cli.Sources;

namespace BabyKusto.Cli;

/// <param name="Kind">int (into KQL), path (into a source only), name (eventlog name, source only), table (session table, binding only).</param>
internal sealed record RecipeParam(string Name, string Kind, string Description, string? Default = null, int Min = 1, int Max = 100_000);

internal sealed record Recipe(string Name, string Description, RecipeParam[] Params, Dictionary<string, string> Bindings, string Query);

/// <summary>Named, parameterized analyses an agent can run without writing KQL.</summary>
internal static class Recipes
{
    private static RecipeParam Top(int fallback) => new("top", "int", "Rows to return.", fallback.ToString(), 1, 1000);
    private static RecipeParam Dir => new("dir", "path", "Directory inside the current directory.", ".");
    private static RecipeParam TestPath => new("path", "path", "A .trx/JUnit .xml file, a directory, or a glob such as TestResults\\*.trx.");
    private static RecipeParam LogPath => new("path", "path", "A log file, a directory, or a glob such as logs\\*.log.");
    private const string Errors = "(level == 'error' or level == 'critical')";
    private static RecipeParam Requests => new("requests", "path", "Request file with timestamp, status and endpoint.");
    private const string RequestTotals = """
        let V=R | where isnotnull(status) | extend bad=status between (500 .. 599);
        V | summarize valid=count(), errors=countif(bad), ratePct=round(100.0*countif(bad)/count(),2);
        """;

    public static readonly Recipe[] All =
    [
        new("http-requests", "HTTP totals, endpoints by 5xx rate, busiest 5xx hours and distinct affected users. Requires userId; null status excluded.",
            [Requests, new("minRequests", "int", "Minimum requests per endpoint.", "1", 1, 5_000_000), Top(10)],
            new() { ["R"] = "{requests}" },
            RequestTotals + """

            V | summarize requests=count(), errors=countif(bad) by endpoint | where requests >= {minRequests}
              | extend pct=100.0*errors/requests | top {top} by pct desc | project endpoint, requests, errors, ratePct=round(pct,2);
            V | where bad | summarize errors=count() by hour=bin(timestamp,1h) | top {top} by errors desc;
            V | where bad and isnotempty(userId) | summarize users=dcount(userId)
            """),
        new("service-triage", "HTTP totals, worst service and versions with deployment authors, mean 2xx latency per endpoint, top ERROR exceptions and ERROR counts in peak 5xx hours. Service names ignore case.",
            [Requests, new("deploys", "path", "Deployment file with service, version, author."), LogPath, Top(10)],
            new() { ["R"] = "{requests}", ["D"] = "{deploys}", ["L"] = "log:{path}" },
            RequestTotals + """

            let A=V | extend svc=tolower(service);
            let S=A | summarize rate=100.0*countif(bad)/count() by svc | top 1 by rate desc;
            let E=L | where level=='error';
            S | project svc, ratePct=round(rate,2);
            A | summarize pct=100.0*countif(bad)/count() by svc, version | join kind=inner (S | project svc) on svc
              | top {top} by pct desc | join kind=leftouter (D | extend svc=tolower(service)) on svc, version
              | project svc, version, author, ratePct=round(pct,2) | order by ratePct desc;
            A | where status between (200 .. 299) | summarize avgMs=round(avg(latencyMs),1) by endpoint | order by avgMs desc;
            E | extend ex=extract(@'(\w+(\.\w+)*Exception)',1,message) | where isnotempty(ex)
              | summarize entries=count() by ex | top {top} by entries desc;
            A | where bad | summarize failures=count() by hour=bin(timestamp,1h) | top {top} by failures desc
              | join kind=leftouter (E | summarize entries=count() by hour=bin(timestamp,1h)) on hour
              | project hour, failures, errorLogs=coalesce(entries,0) | order by failures desc
            """),
        new("top-cpu", "Processes using the most CPU over a sampling window.",
            [new("seconds", "int", "Sampling window in seconds.", "5", 1, 120), Top(10)],
            new() { ["Perf"] = "perf?seconds={seconds}" },
            "Perf | summarize cpuSeconds=max(cpuSeconds)-min(cpuSeconds), memMB=max(workingSetBytes)/1048576, samples=count() by pid, name, started | where samples > 1 | extend pctOfOneCore=100.0*cpuSeconds/{seconds} | order by cpuSeconds desc | take {top} | project name, pid, cpuSeconds, pctOfOneCore, memMB"),
        new("top-memory", "Processes with the largest working set.", [Top(10)],
            new() { ["Processes"] = "processes" },
            "Processes | top {top} by workingSetBytes desc | project name, pid, memMB=workingSetBytes/1048576, started"),
        new("memory-by-app", "Working set summed per executable name (e.g. all browser processes together).", [Top(10)],
            new() { ["Processes"] = "processes" },
            "Processes | summarize processes=count(), memMB=sum(workingSetBytes)/1048576 by name | order by memMB desc | take {top}"),
        new("process-diff", "Compare two process captures loaded into the session (e.g. load Before=processes, wait, load After=processes): memory growth and CPU used per process.",
            [new("before", "table", "Session table captured first.", "Before"), new("after", "table", "Session table captured later.", "After"), Top(20)],
            new() { ["Before"] = "{before}", ["After"] = "{after}" },
            "After | summarize memAfter=max(workingSetBytes), cpuAfter=max(cpuSeconds) by pid, name | join kind=leftouter (Before | summarize memBefore=max(workingSetBytes), cpuBefore=max(cpuSeconds) by pid, name) on pid, name | extend memGrowthMB=(memAfter-memBefore)/1048576, cpuSecondsUsed=cpuAfter-cpuBefore | order by memGrowthMB desc | take {top} | project name, pid, memBeforeMB=memBefore/1048576, memAfterMB=memAfter/1048576, memGrowthMB, cpuSecondsUsed"),
        new("largest-dirs", "Top-level directories by total file size.", [Dir, Top(10)],
            new() { ["Files"] = "files:{dir}" },
            "Files | summarize files=count(), bytes=sum(sizeBytes) by topDirectory | order by bytes desc | take {top}"),
        new("largest-extensions", "File extensions by total size.", [Dir, Top(10)],
            new() { ["Files"] = "files:{dir}" },
            "Files | summarize files=count(), bytes=sum(sizeBytes) by extension | order by bytes desc | take {top}"),
        new("largest-files", "Largest individual files.", [Dir, Top(20)],
            new() { ["Files"] = "files:{dir}" },
            "Files | top {top} by sizeBytes desc | project relativePath, sizeBytes, lastModified"),
        new("recent-files", "Files modified in the last N hours, newest first.", [Dir, new("hours", "int", "Look-back window in hours.", "24", 1, 87_600), Top(50)],
            new() { ["Files"] = "files:{dir}" },
            "Files | where lastModified > ago({hours}h) | top {top} by lastModified desc | project relativePath, sizeBytes, lastModified"),
        new("test-summary", "Per results file (run): total, passed, failed (includes error/timeout), skipped, and summed duration of all results.", [TestPath],
            new() { ["Tests"] = "tests:{path}" },
            "Tests | summarize total=count(), passed=countif(outcome == 'passed'), failed=countif(outcome == 'failed'), skipped=countif(outcome == 'skipped'), seconds=sum(durationMs)/1000.0 by resultsFile | order by resultsFile asc"),
        new("test-failures", "Tests with failed results: failures = failed results, runs = results files with a failure, plus one sample message; most failures first.", [TestPath, Top(20)],
            new() { ["Tests"] = "tests:{path}" },
            "Tests | where outcome == 'failed' | summarize failures=count(), runs=dcount(resultsFile), message=take_any(message) by fullName | order by failures desc | take {top}"),
        new("slow-tests", "Slowest tests by average duration over executed results (skipped excluded); also max and number of executed results.", [TestPath, Top(20)],
            new() { ["Tests"] = "tests:{path}" },
            "Tests | where outcome != 'skipped' | summarize avgMs=avg(durationMs), maxMs=max(durationMs), runs=count() by fullName | order by avgMs desc | take {top}"),
        new("flaky-tests", "Flaky = at least one passed and one failed result for the same fullName across the files; skipped results are ignored. Most failures first.", [TestPath, Top(50)],
            new() { ["Tests"] = "tests:{path}" },
            "Tests | summarize passed=countif(outcome == 'passed'), failed=countif(outcome == 'failed') by fullName | where passed > 0 and failed > 0 | order by failed desc | take {top}"),
        new("log-errors", "Entries with level error or critical, grouped by pattern (numbers, ids and quoted values normalized), with counts, first/last time and an example.", [LogPath, Top(20)],
            new() { ["Logs"] = "log:{path}" },
            $"Logs | where {Errors} | summarize occurrences=count(), firstSeen=min(timestamp), lastSeen=max(timestamp), example=take_any(message) by pattern | order by occurrences desc | take {{top}}"),
        new("first-errors", "The earliest error/critical entries, to find where a failure started.", [LogPath, Top(5)],
            new() { ["Logs"] = "log:{path}" },
            $"Logs | where {Errors} | top {{top}} by timestamp asc | project timestamp, file, line, level, message"),
        new("error-timeline", "Error/critical entries per time bucket, to spot spikes.", [LogPath, new("minutes", "int", "Bucket size in minutes.", "1", 1, 1440), Top(200)],
            new() { ["Logs"] = "log:{path}" },
            $"Logs | where {Errors} | summarize errors=count() by window=bin(timestamp, {{minutes}}m) | order by window asc | take {{top}}"),
        new("log-levels", "Entry counts and first/last time per file and normalized level.", [LogPath],
            new() { ["Logs"] = "log:{path}" },
            "Logs | summarize entries=count(), firstSeen=min(timestamp), lastSeen=max(timestamp) by file, level | order by file asc, entries desc"),
        new("build-issues", "Distinct build diagnostics (already deduplicated) grouped by severity and code: occurrences = distinct diagnostics, files = distinct files.", [new("path", "path", "A saved dotnet/MSBuild build output file."), Top(30)],
            new() { ["Build"] = "build:{path}" },
            "Build | summarize occurrences=count(), files=dcount(file), example=take_any(message) by severity, code | order by severity asc, occurrences desc | take {top}"),
        new("git-history", "Non-merge activity since a UTC author date: totals, authors by distinct commits, files by distinct commits, authors by lines added.",
            [new("repo", "path", "Repository directory.", "."), new("branch", "path", "Local branch."), new("since", "path", "Inclusive UTC date YYYY-MM-DD or YYYY-MM-DDTHH:mm:ssZ."), new("max", "int", "Commits to scan before filtering.", "2000", 1, 1_000_000), Top(10)],
            new() { ["Git"] = "git:{repo}?branch={branch}&since={since}&max={max}" },
            "let G = Git | where isMerge == false; " +
            "G | summarize commits=dcount(commit), authors=dcount(author); " +
            "G | summarize commits=dcount(commit) by author | top {top} by commits desc; " +
            "G | where file != '' | summarize commits=dcount(commit) by file | top {top} by commits desc; " +
            "G | where isnotnull(added) | summarize linesAdded=sum(added) by author | top {top} by linesAdded desc"),
        new("churn-hotspots", "Files changed in the most non-merge commits within the last N days of HEAD history (author date): commits, authors, lines added/deleted.", [new("repo", "path", "Repository directory.", "."), new("days", "int", "Look-back window in days.", "90", 1, 36_500), Top(20)],
            new() { ["Git"] = "git:{repo}?days={days}" },
            "Git | where file != '' | summarize commits=dcount(commit), authors=dcount(author), added=sum(added), deleted=sum(deleted) by file | order by commits desc | take {top}"),
        new("eventlog-errors", "Windows Event Log errors grouped by provider and event id.", [new("log", "name", "Event log name.", "Application"), new("hours", "int", "Look-back window in hours.", "24", 1, 8760), Top(20)],
            new() { ["Events"] = "eventlog:{log}?hours={hours}" },
            "Events | where level == 'error' or level == 'critical' | summarize occurrences=count(), lastSeen=max(timestamp), example=take_any(message) by provider, eventId | order by occurrences desc | take {top}"),
    ];

    private static readonly Regex Placeholder = new(@"\{([a-zA-Z]+)\}", RegexOptions.CultureInvariant);
    private static readonly Regex EventLogName = new(@"\A[A-Za-z0-9 ._/-]{1,128}\z", RegexOptions.CultureInvariant);

    public static object List(string? name = null) => (name == null ? All : [Find(name)]).Select(r => new
    {
        name = r.Name,
        description = r.Description,
        parameters = r.Params.Select(p => new { name = p.Name, kind = p.Kind, p.Description, @default = p.Default }).ToArray(),
        query = r.Query
    }).ToArray();

    public static Recipe Find(string name) =>
        All.FirstOrDefault(r => r.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
        ?? throw new ArgumentException($"Unknown recipe '{name}'. Available: {string.Join(", ", All.Select(r => r.Name))}.");

    /// <summary>Validates arguments and expands a recipe into a worker request.</summary>
    public static WorkerRequest Expand(string name, IReadOnlyDictionary<string, string> args)
    {
        var recipe = Find(name);
        var unknown = args.Keys.FirstOrDefault(k => !recipe.Params.Any(p => p.Name.Equals(k, StringComparison.OrdinalIgnoreCase)));
        if (unknown != null)
            throw new ArgumentException($"Unknown parameter '{unknown}' for recipe {recipe.Name}. Parameters: {string.Join(", ", recipe.Params.Select(p => p.Name))}.");

        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var p in recipe.Params)
        {
            var given = args.FirstOrDefault(kv => kv.Key.Equals(p.Name, StringComparison.OrdinalIgnoreCase)).Value;
            var value = given ?? p.Default ?? throw new ArgumentException($"Recipe {recipe.Name} requires {p.Name}: {p.Description}");
            values[p.Name] = p.Kind switch
            {
                "int" when int.TryParse(value, out var n) && n >= p.Min && n <= p.Max => n.ToString(System.Globalization.CultureInfo.InvariantCulture),
                "int" => throw new ArgumentException($"{p.Name} must be an integer between {p.Min} and {p.Max}."),
                "path" when value.Length > 0 && value.IndexOfAny(['?', '&', '\n', '\r']) < 0 => value,
                "path" => throw new ArgumentException($"{p.Name} must be a path without '?' or '&'."),
                "name" when EventLogName.IsMatch(value) => value,
                "table" when Snapshots.IsIdentifier(value) => value,
                _ => throw new ArgumentException($"Invalid value for {p.Name}.")
            };
        }

        var kinds = recipe.Params.ToDictionary(p => p.Name, p => p.Kind);
        string Fill(string template, bool kql) => Placeholder.Replace(template, m =>
        {
            var key = m.Groups[1].Value;
            if (kql && kinds[key] is not ("int" or "table")) throw new InvalidOperationException($"Recipe {recipe.Name} would place a {kinds[key]} value in KQL.");
            return values[key];
        });

        return new WorkerRequest
        {
            Query = Fill(recipe.Query, kql: true),
            Bindings = recipe.Bindings.Select(kv => new Binding(kv.Key, Fill(kv.Value, kql: false))).ToList(),
            Recipe = recipe.Name,
        };
    }
}
