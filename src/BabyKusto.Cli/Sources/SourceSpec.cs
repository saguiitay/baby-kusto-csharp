// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

namespace BabyKusto.Cli.Sources;

/// <summary>
/// A data source reference such as <c>processes</c>, <c>perf?seconds=10</c>, <c>files:src</c>,
/// <c>log:logs\*.log</c> or a bare file path. Options follow a '?' as <c>k=v&amp;k=v</c>.
/// </summary>
internal sealed record SourceSpec(string Kind, string Path, IReadOnlyDictionary<string, string> Options, string Text)
{
    public static readonly string[] PathlessKinds = ["processes", "perf"];
    public static readonly string[] PathKinds = ["files", "log", "build", "tests", "git", "eventlog", "csv", "tsv", "jsonl", "json", "snapshot"];

    public static SourceSpec Parse(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) throw new ArgumentException("Empty source.");
        var query = text.IndexOf('?');
        var body = query < 0 ? text : text[..query];
        var options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (query >= 0)
        {
            foreach (var pair in text[(query + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var kv = pair.Split('=', 2);
                if (kv.Length != 2 || kv[0].Length == 0 || !options.TryAdd(kv[0], kv[1]))
                    throw new ArgumentException($"Invalid source option '{pair}'. Use source?name=value&name=value.");
            }
        }

        if (PathlessKinds.Contains(body, StringComparer.OrdinalIgnoreCase))
            return new SourceSpec(body.ToLowerInvariant(), "", options, text);

        var colon = body.IndexOf(':');
        // A single letter before ':' is a Windows drive, not a source kind.
        if (colon > 1 && PathKinds.Contains(body[..colon], StringComparer.OrdinalIgnoreCase))
        {
            var path = body[(colon + 1)..];
            if (path.Length == 0) throw new ArgumentException($"Source '{body[..colon]}:' needs a path or name.");
            return new SourceSpec(body[..colon].ToLowerInvariant(), path, options, text);
        }

        var kind = System.IO.Path.GetExtension(body).ToLowerInvariant() switch
        {
            ".csv" => "csv",
            ".tsv" => "tsv",
            ".jsonl" or ".ndjson" => "jsonl",
            ".json" => "json",
            ".log" => "log",
            ".trx" => "tests",
            _ => throw new ArgumentException($"Unknown source '{text}'. Use processes, perf, files:<dir>, log:<path>, build:<path>, tests:<path>, git:<repo>, eventlog:<name>, or a .csv/.tsv/.jsonl/.json/.log/.trx file. Run agent-kql describe.")
        };
        return new SourceSpec(kind, body, options, text);
    }

    public int IntOption(string name, int fallback, int min, int max)
    {
        if (!Options.TryGetValue(name, out var raw)) return fallback;
        if (!int.TryParse(raw, out var value) || value < min || value > max)
            throw new ArgumentException($"Option '{name}' must be an integer between {min} and {max}.");
        return value;
    }

    public void RejectUnknownOptions(params string[] allowed)
    {
        var unknown = Options.Keys.FirstOrDefault(k => !allowed.Contains(k, StringComparer.OrdinalIgnoreCase));
        if (unknown != null)
            throw new ArgumentException(allowed.Length == 0
                ? $"Source '{Kind}' takes no options."
                : $"Unknown option '{unknown}' for source '{Kind}'. Allowed: {string.Join(", ", allowed)}.");
    }

    /// <summary>Expands a file path or a glob in the last segment (e.g. logs\*.log) into existing files.</summary>
    public static string[] ExpandFiles(string pattern, int max = 1000)
    {
        var full = System.IO.Path.GetFullPath(pattern);
        if (File.Exists(full)) return [full];
        var dir = System.IO.Path.GetDirectoryName(full) ?? throw new ArgumentException($"Invalid path: {pattern}");
        var name = System.IO.Path.GetFileName(full);
        if (Directory.Exists(full)) { dir = full; name = "*"; }
        else if (name.IndexOfAny(['*', '?']) < 0 || !Directory.Exists(dir))
            throw new ArgumentException($"File not found: {pattern}");
        var files = Directory.EnumerateFiles(dir, name, SearchOption.TopDirectoryOnly).Order(StringComparer.OrdinalIgnoreCase).Take(max + 1).ToArray();
        if (files.Length == 0) throw new ArgumentException($"No files match: {pattern}");
        if (files.Length > max) throw new ArgumentException($"More than {max} files match {pattern}; narrow the pattern.");
        return files;
    }
}
