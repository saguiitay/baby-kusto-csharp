// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace BabyKusto.Cli.Sources;

/// <summary>
/// Git history of HEAD via <c>git log --numstat</c>: one row per commit and changed file. Merge commits
/// (isMerge) and commits without file changes yield a single row with an empty file. Renames report the new path.
/// </summary>
internal static class GitSource
{
    private const char RecordSeparator = '\u001e';
    private const char FieldSeparator = '\u001f';

    public static SourceTable Open(SourceSpec spec, string name, long maxRows, CancellationToken ct)
    {
        spec.RejectUnknownOptions("max", "days", "branch", "since");
        var max = spec.IntOption("max", 2000, 1, 1_000_000);
        int? days = spec.Options.ContainsKey("days") ? spec.IntOption("days", 0, 1, 36_500) : null;
        DateTime? since = days.HasValue ? DateTime.UtcNow.AddDays(-days.Value) : null;
        if (spec.Options.TryGetValue("since", out var raw))
        {
            if (days.HasValue) throw new ArgumentException("Use either since or days, not both.");
            if (!DateTime.TryParseExact(raw, ["yyyy-MM-dd", "yyyy-MM-dd'T'HH:mm:ss'Z'"], CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var date))
                throw new ArgumentException("Use since=YYYY-MM-DD or since=YYYY-MM-DDTHH:mm:ssZ (UTC author date).");
            since = date;
        }
        var dir = Path.GetFullPath(spec.Path);
        if (!Directory.Exists(dir)) throw new ArgumentException($"Directory not found: {spec.Path}");

        var (code, output, error) = RunGit(dir, ["rev-parse", "--is-inside-work-tree"], ct);
        if (code != 0 || output.Trim() != "true")
            throw new ArgumentException($"{spec.Path} is not inside a git work tree. {error.Trim()}".Trim());

        string? revision = null;
        if (spec.Options.TryGetValue("branch", out var branch))
        {
            revision = "refs/heads/" + branch;
            if (RunGit(dir, ["check-ref-format", revision], ct).Code != 0)
                throw new ArgumentException($"Invalid local branch name: {branch}");
        }

        return new SourceTable(name, spec.Text, SourceCatalog.GitColumns, SourceTable.Cached(stats => Collect(dir, max, days, since, revision, stats, ct)), maxRows);
    }

    private static ProcessStartInfo StartInfo(string dir, IEnumerable<string> args)
    {
        var psi = new ProcessStartInfo("git")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in new[] { "-c", "core.quotepath=off", "-c", "i18n.logOutputEncoding=UTF-8", "-C", dir }) psi.ArgumentList.Add(a);
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.Environment["GIT_TERMINAL_PROMPT"] = "0";
        psi.Environment["GIT_PAGER"] = "cat";
        return psi;
    }

    private static Process Start(ProcessStartInfo psi)
    {
        try
        {
            var process = Process.Start(psi) ?? throw new InvalidOperationException("Could not start git.");
            process.StandardInput.Close();
            return process;
        }
        catch (Win32Exception)
        {
            throw new ArgumentException("git was not found. Install git and make sure it is on PATH to use the git source.");
        }
    }

    private static (int Code, string Output, string Error) RunGit(string dir, string[] args, CancellationToken ct)
    {
        using var process = Start(StartInfo(dir, args));
        var error = process.StandardError.ReadToEndAsync(ct);
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, output, error.GetAwaiter().GetResult());
    }

    private static List<object?[]> Collect(string dir, int max, int? days, DateTime? since, string? revision, SourceStats stats, CancellationToken ct)
    {
        var args = new List<string>
        {
            "log", "--no-color", "--numstat", "-M", "-n", max.ToString(CultureInfo.InvariantCulture),
            $"--format={RecordSeparator}%H{FieldSeparator}%an{FieldSeparator}%aI{FieldSeparator}%P{FieldSeparator}%s",
        };
        if (revision != null) args.Add(revision);
        args.Add("--");

        var rows = new List<object?[]>();
        long scanned = 0, commits = 0, binary = 0;
        using var process = Start(StartInfo(dir, args));
        var error = process.StandardError.ReadToEndAsync(ct);
        try
        {
            object?[]? header = null;
            var headerHasFiles = false;
            void Flush()
            {
                if (header != null && !headerHasFiles) rows.Add([header[0], header[1], header[2], header[3], "", null, null, header[4]]);
            }

            string? line;
            while ((line = process.StandardOutput.ReadLine()) != null)
            {
                ct.ThrowIfCancellationRequested();
                if (line.Length > 0 && line[0] == RecordSeparator)
                {
                    Flush();
                    var f = line[1..].Split(FieldSeparator, 5);
                    if (f.Length < 5) throw new InvalidOperationException("Unexpected git log output.");
                    DateTime? timestamp = DateTimeOffset.TryParse(f[2], CultureInfo.InvariantCulture, DateTimeStyles.None, out var t) ? t.UtcDateTime : null;
                    scanned++;
                    // git log --since uses committer dates and can prune ancestors with newer author dates.
                    if (since.HasValue && !(timestamp >= since))
                    {
                        header = null;
                        continue;
                    }
                    header = [f[0], f[1], timestamp, f[4], f[3].Contains(' ')];
                    headerHasFiles = false;
                    commits++;
                    continue;
                }
                if (header == null || line.Length == 0) continue;
                var parts = line.Split('\t', 3);
                if (parts.Length != 3) continue;
                var added = ParseCount(parts[0]);
                var deleted = ParseCount(parts[1]);
                if (added == null && deleted == null) binary++;
                rows.Add([header[0], header[1], header[2], header[3], NewPath(parts[2]), added, deleted, header[4]]);
                headerHasFiles = true;
            }
            Flush();
        }
        catch
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            throw;
        }
        process.WaitForExit();
        var stderr = error.GetAwaiter().GetResult().Trim();
        if (process.ExitCode != 0)
        {
            // An empty repository has no history to show.
            if (stderr.Contains("does not have any commits", StringComparison.OrdinalIgnoreCase)) return rows;
            throw new InvalidOperationException($"git log failed (exit {process.ExitCode}): {stderr}");
        }

        stats.Metadata["commits"] = commits;
        stats.Metadata["rowUnit"] = "file change (dcount(commit) for commits)";
        stats.Metadata["maxCommits"] = (long)max;
        if (days != null) stats.Metadata["days"] = (long)days.Value;
        if (binary > 0) stats.Metadata["binaryFileChanges"] = binary;
        if (scanned >= max)
            stats.Warnings.Add($"Commit limit reached (max={max}); older history is not included. Add ?max=N to the git source to read more.");
        return rows;
    }

    private static long? ParseCount(string value) =>
        long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : null;

    /// <summary>Resolves numstat rename notation ("old => new", "dir/{old => new}/file") to the new path.</summary>
    internal static string NewPath(string path)
    {
        path = Unquote(path);
        var arrow = path.IndexOf(" => ", StringComparison.Ordinal);
        if (arrow < 0) return path;
        var open = path.LastIndexOf('{', arrow);
        var close = path.IndexOf('}', arrow);
        if (open >= 0 && close > arrow)
            return (path[..open] + path[(arrow + 4)..close] + path[(close + 1)..]).Replace("//", "/");
        return path[(arrow + 4)..];
    }

    /// <summary>Undoes git's C-style quoting of paths with special characters.</summary>
    private static string Unquote(string path)
    {
        if (path.Length < 2 || path[0] != '"' || path[^1] != '"') return path;
        var bytes = new List<byte>();
        var end = path.Length - 1;
        for (var i = 1; i < end; i++)
        {
            var c = path[i];
            if (c != '\\' || i + 1 >= end)
            {
                var len = char.IsHighSurrogate(c) && i + 1 < end ? 2 : 1;
                bytes.AddRange(Encoding.UTF8.GetBytes(path.Substring(i, len)));
                i += len - 1;
                continue;
            }
            var e = path[++i];
            switch (e)
            {
                case 'n': bytes.Add((byte)'\n'); break;
                case 't': bytes.Add((byte)'\t'); break;
                case 'r': bytes.Add((byte)'\r'); break;
                case 'a': bytes.Add(7); break;
                case 'b': bytes.Add(8); break;
                case 'f': bytes.Add(12); break;
                case 'v': bytes.Add(11); break;
                case >= '0' and <= '7' when i + 2 < end:
                    bytes.Add((byte)Convert.ToInt32(path.Substring(i, 3), 8));
                    i += 2;
                    break;
                default: bytes.AddRange(Encoding.UTF8.GetBytes(e.ToString())); break;
            }
        }
        return Encoding.UTF8.GetString(bytes.ToArray());
    }
}
