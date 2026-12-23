// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Text;
using System.Text.RegularExpressions;

namespace BabyKusto.Cli.Sources;

/// <summary>
/// Parses dotnet/MSBuild text output into one row per distinct warning or error, in the canonical
/// MSBuild format <c>origin(line,col): [fatal] warning|error CODE: text [project]</c>.
/// </summary>
internal static class BuildLogSource
{
    private static readonly Regex Diagnostic = new(
        @"\A(?:(?<origin>\S.*?)(?:\((?<pos>\d+(?:,\d+){0,3})\))?\s*:\s+)?(?:fatal\s+)?(?<sev>warning|error)(?:\s+(?<code>[A-Za-z][A-Za-z0-9_]*\d))?\s*:\s*(?<msg>.*?)(?:\s+\[(?<proj>[^\[\]]+)\])?\s*\z",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex Ansi = new(@"\x1B\[[0-9;?]*[A-Za-z]", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex NodePrefix = new(@"\A\s*\d+>", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly string[] ProjectExtensions = [".csproj", ".vbproj", ".fsproj", ".vcxproj", ".proj", ".sln", ".slnx", ".sqlproj", ".props", ".targets"];

    public static SourceTable Open(SourceSpec spec, string name, long maxRows, long maxBytes, CancellationToken ct)
    {
        spec.RejectUnknownOptions();
        var files = SourceSpec.ExpandFiles(spec.Path);
        return new SourceTable(name, spec.Text, SourceCatalog.BuildColumns, stats => Read(files, maxBytes, stats, ct), maxRows);
    }

    private static IEnumerable<object?[]> Read(string[] files, long maxBytes, SourceStats stats, CancellationToken ct)
    {
        stats.Metadata["files"] = (long)files.Length;
        long duplicates = 0;
        foreach (var path in files)
        {
            stats.Count("filesRead");
            // Dedup per file: dotnet repeats each diagnostic in its end-of-build summary.
            var seen = new HashSet<(string, string, long?, long?, string, string, string)>();
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, 1 << 16);
            long lineNumber = 0, bytes = 0;
            var stop = false;
            while (reader.ReadLine() is { } raw)
            {
                lineNumber++;
                bytes += reader.CurrentEncoding.GetByteCount(raw) + 1;
                if (bytes > maxBytes)
                {
                    stats.TruncatedReason ??= $"byte limit {maxBytes:N0} reached in {Path.GetFileName(path)}";
                    stop = true;
                    break;
                }
                if ((lineNumber & 1023) == 0) ct.ThrowIfCancellationRequested();
                if (Parse(raw) is not { } d) continue;
                if (!seen.Add(d))
                {
                    duplicates++;
                    continue;
                }
                stats.Count("diagnostics");
                yield return [d.Project, d.File, d.Line, d.Column, d.Severity, d.Code, d.Message];
            }
            if (stop) break;
        }
        stats.Metadata["duplicatesRemoved"] = duplicates;
    }

    /// <summary>Parses one output line; null if it isn't a warning/error diagnostic.</summary>
    public static (string Project, string File, long? Line, long? Column, string Severity, string Code, string Message)? Parse(string raw)
    {
        var line = raw.Contains('\x1B') ? Ansi.Replace(raw, "") : raw;
        if (line.IndexOf("warning", StringComparison.Ordinal) < 0 && line.IndexOf("error", StringComparison.Ordinal) < 0) return null;
        line = NodePrefix.Replace(line, "").Trim();
        var m = Diagnostic.Match(line);
        if (!m.Success) return null;
        var origin = m.Groups["origin"].Value.Trim();
        var code = m.Groups["code"].Value;
        // Without an origin or a code, "error: ..." is too generic (git, scripts) to be a build diagnostic.
        if (origin.Length == 0 && code.Length == 0) return null;

        long? lineNo = null, column = null;
        if (m.Groups["pos"].Success)
        {
            var parts = m.Groups["pos"].Value.Split(',');
            lineNo = long.Parse(parts[0]);
            if (parts.Length > 1) column = long.Parse(parts[1]);
        }

        var project = m.Groups["proj"].Value.Trim();
        var tfm = project.IndexOf("::", StringComparison.Ordinal);
        if (tfm >= 0) project = project[..tfm];

        var isTool = origin.Length > 0 && origin.IndexOfAny(['\\', '/', '.']) < 0;
        var file = isTool ? "" : origin;
        if (project.Length == 0 && file.Length > 0 && ProjectExtensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase))
            project = file;
        return (project, file, lineNo, column, m.Groups["sev"].Value, code, m.Groups["msg"].Value.Trim());
    }
}
