// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

namespace BabyKusto.Cli.Sources;

internal sealed record SourceKindInfo(string Form, string Description, ColumnDef[]? Columns, string? AutoTable = null);

/// <summary>Opens sources by spec and documents every source kind for describe/MCP.</summary>
internal static class SourceCatalog
{
    public static readonly ColumnDef[] LogColumns =
    [
        new("file", "string"), new("line", "long"), new("timestamp", "datetime"), new("level", "string"),
        new("message", "string"), new("pattern", "string"), new("props", "dynamic")
    ];

    public static readonly ColumnDef[] BuildColumns =
    [
        new("project", "string"), new("file", "string"), new("line", "long"), new("column", "long"),
        new("severity", "string"), new("code", "string"), new("message", "string")
    ];

    public static readonly ColumnDef[] TestColumns =
    [
        new("resultsFile", "string"), new("suite", "string"), new("name", "string"), new("fullName", "string"),
        new("outcome", "string"), new("durationMs", "real"), new("startTime", "datetime"),
        new("message", "string"), new("stackTrace", "string")
    ];

    public static readonly ColumnDef[] GitColumns =
    [
        new("commit", "string"), new("author", "string"), new("timestamp", "datetime"), new("subject", "string"),
        new("file", "string"), new("added", "long"), new("deleted", "long")
    ];

    public static readonly ColumnDef[] EventLogColumns =
    [
        new("timestamp", "datetime"), new("logName", "string"), new("level", "string"), new("provider", "string"),
        new("eventId", "long"), new("message", "string")
    ];

    public static readonly SourceKindInfo[] Kinds =
    [
        new("processes", "Live process list, one sample. Auto-bound as Processes.", LocalSources.ProcessColumns, "Processes"),
        new("perf[?seconds=2&interval=1]", "Process CPU/memory sampled over a window (cpuSeconds is cumulative: use max-min per pid). Auto-bound as Perf.", LocalSources.ProcessColumns, "Perf"),
        new("files:<workspace-dir>[?includeHidden=true]", "File metadata (never contents) under a directory inside the current directory. Exclusions are reported as warnings.", LocalSources.FileColumns),
        new("log:<file|dir|glob>", "Text or JSON-lines logs. Multi-line entries (stack traces) are joined; level is normalized to trace/debug/info/warning/error/critical; pattern is the message's first line with numbers/ids replaced, for grouping; props holds JSON log fields.", LogColumns),
        new("build:<file>", "dotnet/MSBuild build output (text). One row per distinct warning/error.", BuildColumns),
        new("tests:<file|dir|glob>", "Test results: .trx (VSTest) and JUnit .xml. outcome is passed/failed/skipped/other. Bind several runs to find flaky tests.", TestColumns),
        new("git:<repo-dir>[?max=2000&days=N]", "Git history, one row per commit and changed file (added/deleted lines; null for binary). Needs git on PATH.", GitColumns),
        new("eventlog:<Application|System|...>[?hours=24&max=5000]", "Windows Event Log entries, newest first within the window.", EventLogColumns),
        new("<file>.csv | .tsv | .jsonl | .ndjson | .json", "Tabular files, streamed; types inferred from the first 1000 records; nested JSON becomes dynamic. Prefix csv:/tsv:/jsonl:/json: for other extensions. A .json with columns/rows is a snapshot.", null),
        new("snapshot:<file.json>", "A saved snapshot (columns/rows/metadata).", null),
    ];

    public static SourceTable Open(SourceSpec spec, string name, Limits limits, CancellationToken ct) => spec.Kind switch
    {
        "processes" or "perf" or "files" => LocalSources.Open(spec, name, limits.MaxInputRows, ct),
        "csv" or "tsv" or "jsonl" => TabularSource.Open(spec, name, limits.MaxInputRows, limits.MaxInputBytes),
        "json" when Snapshots.LooksLikeSnapshot(Path.GetFullPath(spec.Path)) => Snapshots.Open(name, spec.Path, limits.MaxInputRows),
        "json" => TabularSource.Open(spec, name, limits.MaxInputRows, limits.MaxInputBytes),
        "snapshot" => Snapshots.Open(name, spec.Path, limits.MaxInputRows),
        "log" => LogSource.Open(spec, name, limits.MaxInputRows, limits.MaxInputBytes, ct),
        "build" => BuildLogSource.Open(spec, name, limits.MaxInputRows, limits.MaxInputBytes, ct),
        "tests" => TestResultsSource.Open(spec, name, limits.MaxInputRows, limits.MaxInputBytes, ct),
        "git" => GitSource.Open(spec, name, limits.MaxInputRows, ct),
        "eventlog" => EventLogSource.Open(spec, name, limits.MaxInputRows, ct),
        _ => throw new ArgumentException($"Unknown source kind '{spec.Kind}'.")
    };

    /// <summary>Live sources change over time, so sessions store a materialized copy rather than a reference.</summary>
    public static bool IsLive(SourceSpec spec) => spec.Kind is "processes" or "perf" or "files" or "git" or "eventlog";

    /// <summary>Makes file paths absolute so a stored reference still resolves from another directory.</summary>
    public static string Absolutize(SourceSpec spec)
    {
        if (spec.Path.Length == 0 || spec.Kind is "eventlog") return spec.Text;
        var full = Path.GetFullPath(spec.Path);
        var options = spec.Options.Count == 0 ? "" : "?" + string.Join("&", spec.Options.Select(kv => $"{kv.Key}={kv.Value}"));
        return $"{spec.Kind}:{full}{options}";
    }
}

internal sealed record Limits(long MaxInputRows, long MaxInputBytes, int MaxOutputRows, int MaxCellChars)
{
    public static Limits Default => new(5_000_000, 4L * 1024 * 1024 * 1024, 1000, 2000);
}
