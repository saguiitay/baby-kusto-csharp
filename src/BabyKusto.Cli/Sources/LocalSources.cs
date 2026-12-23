// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Diagnostics;
using System.Security;
using System.Text.Json;

namespace BabyKusto.Cli.Sources;

public static class LocalSources
{
    private const FileAttributes Excluded = FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint;

    internal static readonly ColumnDef[] ProcessColumns =
    [
        new("timestamp", "datetime"), new("pid", "long"), new("started", "datetime"),
        new("name", "string"), new("workingSetBytes", "long"), new("cpuSeconds", "real")
    ];

    internal static readonly ColumnDef[] FileColumns =
    [
        new("relativePath", "string"), new("directory", "string"), new("topDirectory", "string"),
        new("extension", "string"), new("sizeBytes", "long"), new("lastModified", "datetime")
    ];

    /// <summary>Legacy fetch-local: collects a source into a snapshot file.</summary>
    public static async Task FetchAsync(string source, string? root, string output, CancellationToken ct)
    {
        if (root is not null && source != "files")
            throw new ArgumentException("A root can only be supplied for the files source.");
        var spec = source switch
        {
            "files" => SourceSpec.Parse("files:" + (root ?? throw new ArgumentException("The files source requires an explicit workspace root."))),
            "processes" or "perf" => SourceSpec.Parse(source),
            _ => throw new ArgumentException("Unknown local source. Choose processes, perf, or files.")
        };
        var table = Open(spec, "T", long.MaxValue, ct);
        await Snapshots.WriteAsync(table, output, null, ct);
    }

    internal static SourceTable Open(SourceSpec spec, string name, long maxRows, CancellationToken ct) => spec.Kind switch
    {
        "processes" => Processes(spec, name, maxRows, ct),
        "perf" => Processes(spec, name, maxRows, ct),
        "files" => Files(spec, name, maxRows, ct),
        _ => throw new ArgumentException($"Not a local source: {spec.Kind}")
    };

    private static SourceTable Processes(SourceSpec spec, string name, long maxRows, CancellationToken ct)
    {
        var perf = spec.Kind == "perf";
        if (perf) spec.RejectUnknownOptions("seconds", "interval"); else spec.RejectUnknownOptions();
        var seconds = perf ? spec.IntOption("seconds", 2, 1, 600) : 0;
        var interval = perf ? spec.IntOption("interval", 1, 1, 60) : 1;
        if (perf && interval > seconds) throw new ArgumentException("interval must not exceed seconds.");
        var samples = perf ? seconds / interval + 1 : 1;

        return new SourceTable(name, spec.Text, ProcessColumns, SourceTable.Cached(stats =>
        {
            var rows = new List<object?[]>();
            long seen = 0, skipped = 0;
            for (var n = 0; n < samples; n++)
            {
                ct.ThrowIfCancellationRequested();
                if (n > 0) Thread.Sleep(TimeSpan.FromSeconds(interval));
                var now = DateTime.UtcNow;
                var processes = Process.GetProcesses();
                try
                {
                    foreach (var process in processes.OrderBy(p => p.Id))
                    {
                        seen++;
                        try
                        {
                            rows.Add([now, (long)process.Id, process.StartTime.ToUniversalTime(), process.ProcessName, process.WorkingSet64, process.TotalProcessorTime.TotalSeconds]);
                        }
                        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or UnauthorizedAccessException or NotSupportedException)
                        {
                            skipped++;
                        }
                    }
                }
                finally
                {
                    foreach (var process in processes) process.Dispose();
                }
            }
            stats.Metadata["samples"] = (long)samples;
            stats.Metadata["intervalSeconds"] = perf ? (long)interval : 0L;
            stats.Metadata["processSamplesSeen"] = seen;
            stats.Metadata["processSamplesSkipped"] = skipped;
            if (perf) stats.Metadata["cpu"] = "cpuSeconds is cumulative; use max(cpuSeconds)-min(cpuSeconds) by pid, name for CPU used in the window.";
            if (skipped > 0)
                stats.Warnings.Add($"{skipped} of {seen} process samples could not be read (access denied or exited); results cover only readable processes. Run elevated for full coverage.");
            return rows;
        }), maxRows);
    }

    private static SourceTable Files(SourceSpec spec, string name, long maxRows, CancellationToken ct)
    {
        spec.RejectUnknownOptions("includeHidden", "maxEntries", "maxDepth");
        var includeHidden = spec.Options.TryGetValue("includeHidden", out var ih) && bool.TryParse(ih, out var b) && b;
        var maxEntries = spec.IntOption("maxEntries", 200_000, 1, 2_000_000);
        var maxDepth = spec.IntOption("maxDepth", 32, 0, 256);

        var workspace = Path.GetFullPath(Directory.GetCurrentDirectory());
        var workspaceLength = Path.TrimEndingDirectorySeparator(workspace).Length;
        bool BelowWorkspace(DirectoryInfo d) => Path.TrimEndingDirectorySeparator(d.FullName).Length > workspaceLength;
        var folder = Path.GetFullPath(spec.Path, workspace);
        var relativeRoot = Path.GetRelativePath(workspace, folder);
        if (Path.IsPathRooted(relativeRoot) || relativeRoot == ".." ||
            relativeRoot.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new ArgumentException("The files source root must be within the current working directory.");

        bool Eligible(FileSystemInfo entry, out bool sensitive)
        {
            sensitive = Sensitive(entry.Name);
            if (sensitive) return false;
            if ((entry.Attributes & FileAttributes.ReparsePoint) != 0) return false;
            if (includeHidden) return true;
            return (entry.Attributes & (FileAttributes.Hidden | FileAttributes.System)) == 0 && !entry.Name.StartsWith('.');
        }

        var parent = new DirectoryInfo(folder);
        if (!parent.Exists) throw new ArgumentException($"Directory not found: {spec.Path}");
        for (DirectoryInfo? ancestor = parent; ancestor is not null && BelowWorkspace(ancestor); ancestor = ancestor.Parent)
        {
            if (!Eligible(ancestor, out _))
                throw new ArgumentException("The files root crosses a hidden, sensitive, or linked directory.");
        }

        return new SourceTable(name, spec.Text, FileColumns, SourceTable.Cached(stats =>
        {
            var rows = new List<object?[]>();
            var pending = new Stack<(DirectoryInfo Folder, int Depth)>();
            pending.Push((parent, 0));
            long scanned = 0, skipped = 0, excludedHidden = 0, excludedSensitive = 0;
            var truncated = false;
            while (pending.Count > 0 && !truncated)
            {
                ct.ThrowIfCancellationRequested();
                var (directory, depth) = pending.Pop();
                try
                {
                    foreach (var entry in directory.EnumerateFileSystemInfos())
                    {
                        if (scanned == maxEntries) { truncated = true; break; }
                        scanned++;
                        try
                        {
                            if (!Eligible(entry, out var sensitive))
                            {
                                if (sensitive) excludedSensitive++; else excludedHidden++;
                                continue;
                            }
                            if (entry is DirectoryInfo child)
                            {
                                if (depth < maxDepth) pending.Push((child, depth + 1));
                                else truncated = true;
                            }
                            else if (entry is FileInfo file)
                            {
                                var rel = Path.GetRelativePath(folder, file.FullName);
                                var dir = Path.GetDirectoryName(rel) ?? "";
                                var sep = rel.IndexOfAny(['\\', '/']);
                                rows.Add([rel, dir, sep < 0 ? "" : rel[..sep], Path.GetExtension(file.Name).ToLowerInvariant(), file.Length, file.LastWriteTimeUtc]);
                            }
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
                        {
                            skipped++;
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
                {
                    skipped++;
                }
            }

            truncated |= pending.Count > 0;
            stats.Metadata["scanned"] = scanned;
            stats.Metadata["unreadable"] = skipped;
            stats.Metadata["excludedHidden"] = excludedHidden;
            stats.Metadata["excludedSensitive"] = excludedSensitive;
            stats.Metadata["maxDepth"] = (long)maxDepth;
            if (excludedHidden > 0)
                stats.Warnings.Add($"{excludedHidden} hidden, system or dot-prefixed entries were excluded (directories count once; their contents aren't scanned). Add ?includeHidden=true to the files source to include them.");
            if (excludedSensitive > 0)
                stats.Warnings.Add($"{excludedSensitive} entries with sensitive names (credential/secret/token/key files, node_modules) were excluded.");
            if (skipped > 0) stats.Warnings.Add($"{skipped} entries could not be read.");
            if (truncated) stats.Warnings.Add($"Scan stopped early (maxEntries={maxEntries}, maxDepth={maxDepth}); results are incomplete.");
            return rows;
        }), maxRows);
    }

    private static readonly string[] CodeOrBinaryExtensions = [".cs", ".dll", ".pdb", ".exe", ".xml", ".ts", ".js", ".py", ".java", ".go", ".rs", ".md", ".cpp", ".h"];

    private static bool Sensitive(string name)
    {
        var ext = Path.GetExtension(name);
        var secretish = name.Contains("credential", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("secret", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("token", StringComparison.OrdinalIgnoreCase);
        return (secretish && !CodeOrBinaryExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase)) ||
            name.Equals("node_modules", StringComparison.OrdinalIgnoreCase) ||
            name.Equals(".git", StringComparison.OrdinalIgnoreCase) ||
            name.Equals(".ssh", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith(".env", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".pem", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".pfx", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".p12", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".key", StringComparison.OrdinalIgnoreCase);
    }
}
