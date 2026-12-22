// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace BabyKusto.Cli;

public static class LocalSources
{
    private const int ProcessLimit = 512;
    private const int EntriesLimit = 4096;
    private const int DepthLimit = 8;
    private const FileAttributes Excluded = FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint;

    private sealed record Column(string name, string type);
    private sealed record Snapshot(Column[] columns, List<object[]> rows, object metadata);

    public static async Task FetchAsync(string source, string? root, string output, CancellationToken ct)
    {
        if (root is not null && source != "files")
            throw new ArgumentException("A root can only be supplied for the files source.");

        var snapshot = source switch
        {
            "files" => Files(root ?? throw new ArgumentException("The files source requires an explicit workspace root."), ct),
            "processes" => await Processes(false, ct),
            "perf" => await Processes(true, ct),
            _ => throw new ArgumentException("Unknown local source. Choose processes, perf, or files.")
        };
        await using var stream = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await JsonSerializer.SerializeAsync(stream, snapshot, cancellationToken: ct);
    }

    private static async Task<Snapshot> Processes(bool perf, CancellationToken ct)
    {
        var rows = new List<object[]>();
        var seen = 0;
        var skipped = 0;
        var truncated = false;
        var samples = perf ? 3 : 1;

        for (var n = 0; n < samples; n++)
        {
            ct.ThrowIfCancellationRequested();
            if (n > 0)
                await Task.Delay(TimeSpan.FromSeconds(1), ct);

            var now = DateTime.UtcNow;
            var processes = Process.GetProcesses();
            try
            {
                truncated |= processes.Length > ProcessLimit;
                foreach (var process in processes.OrderBy(p => p.Id).Take(ProcessLimit))
                {
                    ct.ThrowIfCancellationRequested();
                    seen++;
                    try
                    {
                        var id = (long)process.Id;
                        var start = process.StartTime.ToUniversalTime();
                        var name = process.ProcessName;
                        var bytes = process.WorkingSet64;
                        var cpu = process.TotalProcessorTime.TotalSeconds;
                        rows.Add(new object[] { now, id, start, name, bytes, cpu });
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or UnauthorizedAccessException or NotSupportedException)
                    {
                        skipped++;
                    }
                }
            }
            finally
            {
                foreach (var process in processes)
                    process.Dispose();
            }
        }

        return new Snapshot(
            new Column[] { new("timestamp", "datetime"), new("pid", "long"), new("started", "datetime"),
                new("name", "string"), new("workingSetBytes", "long"), new("cpuSeconds", "real") },
            rows, new { source = perf ? "perf" : "processes", samples, seen, skipped, truncated,
                intervalMilliseconds = perf ? 1000 : 0, cpu = "Cumulative CPU seconds; use deltas for the same PID and start time." });
    }

    private static Snapshot Files(string root, CancellationToken ct)
    {
        var workspace = Path.GetFullPath(Directory.GetCurrentDirectory());
        // Only directories inside the workspace are checked; drive roots and the user's chosen cwd may carry Hidden/System flags.
        var workspaceLength = Path.TrimEndingDirectorySeparator(workspace).Length;
        bool BelowWorkspace(DirectoryInfo d) => Path.TrimEndingDirectorySeparator(d.FullName).Length > workspaceLength;
        var folder = Path.GetFullPath(root, workspace);
        var relative = Path.GetRelativePath(workspace, folder);
        if (Path.IsPathRooted(relative) || relative == ".." ||
            relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new ArgumentException("The files source root must be within the current working directory.");

        var parent = new DirectoryInfo(folder);
        for (DirectoryInfo? ancestor = parent; ancestor is not null && BelowWorkspace(ancestor); ancestor = ancestor.Parent)
        {
            if ((ancestor.Attributes & Excluded) != 0 || Sensitive(ancestor.Name))
                throw new ArgumentException("The files root crosses a hidden, sensitive, or linked directory.");
        }

        var rows = new List<object[]>();
        var pending = new Stack<(DirectoryInfo Folder, int Depth)>();
        pending.Push((parent, 0));
        var scanned = 0;
        var skipped = 0;
        var truncated = false;
        while (pending.Count > 0 && scanned < EntriesLimit)
        {
            ct.ThrowIfCancellationRequested();
            var (directory, depth) = pending.Pop();
            try
            {
                for (DirectoryInfo? ancestor = directory; ancestor is not null && BelowWorkspace(ancestor); ancestor = ancestor.Parent)
                {
                    ancestor.Refresh();
                    if ((ancestor.Attributes & Excluded) != 0 || Sensitive(ancestor.Name))
                        throw new IOException("Directory is no longer eligible.");
                }
                foreach (var entry in directory.EnumerateFileSystemInfos())
                {
                    ct.ThrowIfCancellationRequested();
                    if (scanned == EntriesLimit)
                    {
                        truncated = true;
                        break;
                    }
                    scanned++;
                    try
                    {
                        entry.Refresh();
                        if ((entry.Attributes & Excluded) != 0 || Sensitive(entry.Name))
                            continue;
                        if (entry is DirectoryInfo child)
                        {
                            if (depth < DepthLimit)
                                pending.Push((child, depth + 1));
                            else
                                truncated = true;
                        }
                        else if (entry is FileInfo file)
                        {
                            rows.Add(new object[] { Path.GetRelativePath(folder, file.FullName), file.Length, file.LastWriteTimeUtc });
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

        return new Snapshot(
            new Column[] { new("relativePath", "string"), new("sizeBytes", "long"), new("lastModified", "datetime") }, rows,
            new { source = "files", scanned, skipped, truncated = truncated || pending.Count > 0, depthLimit = DepthLimit, scanLimit = EntriesLimit });
    }

    private static bool Sensitive(string name)
    {
        return name.StartsWith(".", StringComparison.Ordinal) ||
            name.Contains("credential", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("secret", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("token", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("node_modules", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith(".pem", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith(".pfx", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith(".p12", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith(".key", StringComparison.OrdinalIgnoreCase);
    }
}
