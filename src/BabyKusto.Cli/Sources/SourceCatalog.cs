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
        new("projectName", "string"), new("file", "string"), new("line", "long"), new("column", "long"),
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
        new("file", "string"), new("added", "long"), new("deleted", "long"), new("isMerge", "bool")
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
        new("log:<file|dir|glob>", "Text or JSON-lines logs; a directory or glob reads matching files in that folder only (not subfolders). An entry starts at a line with a leading ISO-like timestamp (or a JSON object); following lines without one (stack traces) are appended to its message, and line is the entry's first line. timestamp is UTC (null when not recognized, with a warning). level is the first level token near the start, normalized: trace/verbose/trc/vrb->trace, debug/dbg->debug, info/information/inf->info, warn/warning/wrn->warning, error/err/fail->error, fatal/critical/crit/ftl->critical, otherwise empty; Serilog numeric levels map too. pattern is the message's first line (or JSON message template) with timestamps, GUIDs, quoted strings, hex ids and numbers replaced by placeholders, for grouping. props holds the other JSON fields (JSON-lines only).", LogColumns),
        new("build:<file>", "dotnet/MSBuild console output (text). One row per distinct diagnostic: rows identical in every column are deduplicated within a file (dotnet repeats each diagnostic in its summary and per target framework; the [project::TargetFramework] suffix is dropped, so multi-targeted duplicates collapse). projectName is the full path from the trailing [..] bracket (a .sln for solution-level NuGet diagnostics), or the file itself when the file is a project. file is empty for tool diagnostics (e.g. MSB/NETSDK without a path); line/column are null when absent. severity is warning/error.", BuildColumns),
        new("tests:<file|dir|glob>", "Test results: .trx (VSTest) and JUnit .xml; a directory or glob reads matching files in that folder only (not subfolders). One row per test result per file; resultsFile tells runs apart, so bind a folder of runs to find flaky tests (passed in one run, failed in another). outcome is normalized: passed; failed (also error/timeout/aborted); skipped (also notexecuted/pending); other. durationMs is real milliseconds.", TestColumns),
        new("git:<repo-dir>[?max=2000&days=N]", "Git history of the checked-out HEAD (all ancestors, not other branches), newest first, one row per commit and changed file. timestamp is the author date in UTC. added/deleted are line counts (null for binary files); renames report the new path. Merge commits (isMerge=true) and empty commits produce one row with file=\"\" and null counts, so filter isMerge==false or file!=\"\" for file stats and use dcount(commit) for commit counts. Reads at most max commits (default 2000); a warning says when the limit was hit. Needs git on PATH.", GitColumns),
        new("eventlog:<Application|System|...>[?hours=24&max=5000]", "Windows Event Log entries, newest first within the window.", EventLogColumns),
        new("<file>.csv | .tsv | .jsonl | .ndjson | .json", "Tabular files, streamed; types (long, real, bool, datetime, string) are inferred from the first 1000 records and values that later don't fit become null with a warning; nested JSON becomes dynamic; a missing or null value is null for non-string columns and \"\" for string columns (test with isempty()); header names that aren't identifiers are renamed (see renamedColumns). Prefix csv:/tsv:/jsonl:/json: for other extensions. A .json with columns/rows is a snapshot.", null),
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
