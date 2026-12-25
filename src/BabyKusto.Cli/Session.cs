// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Text.Json;
using System.Text.RegularExpressions;
using BabyKusto.Cli.Sources;

namespace BabyKusto.Cli;

internal sealed record SessionTable(string Source, string Kind, string? File, DateTime LoadedAt, ColumnDef[] Columns, long? Rows, Dictionary<string, object?>? Metadata, List<string>? Warnings);

/// <summary>
/// Named tables that persist between calls. Live sources (processes, perf, files, git, eventlog) are
/// materialized so repeated queries see the same data; file sources are stored as absolute references.
/// </summary>
internal sealed class Session
{
    private static readonly Regex ValidName = new(@"\A[A-Za-z0-9_-]{1,64}\z", RegexOptions.CultureInvariant);
    private readonly Dictionary<string, SessionTable> _tables;

    private Session(string name, string dir, Dictionary<string, SessionTable> tables)
    {
        Name = name;
        Directory = dir;
        _tables = tables;
    }

    public string Name { get; }
    public string Directory { get; }
    public IReadOnlyDictionary<string, SessionTable> Tables => _tables;

    public static string Root => Environment.GetEnvironmentVariable("AGENT_KQL_HOME") is { Length: > 0 } home
        ? home
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create), "agent-kql");

    public static Session Open(string? name)
    {
        name ??= Environment.GetEnvironmentVariable("AGENT_KQL_SESSION") is { Length: > 0 } env ? env : "default";
        if (!ValidName.IsMatch(name)) throw new ArgumentException("Session names use 1-64 letters, digits, '-' or '_'.");
        var dir = Path.Combine(Root, "sessions", name);
        var manifest = Path.Combine(dir, "tables.json");
        var tables = File.Exists(manifest)
            ? JsonSerializer.Deserialize(File.ReadAllText(manifest), ManifestJsonContext.Default.DictionaryStringSessionTable) ?? []
            : [];
        return new Session(name, dir, new Dictionary<string, SessionTable>(tables, StringComparer.OrdinalIgnoreCase));
    }

    public bool TryGet(string table, out SessionTable entry) => _tables.TryGetValue(table, out entry!);

    public SourceTable OpenTable(string name, Limits limits, CancellationToken ct, SchemaPreview? preview = null)
    {
        var entry = _tables[name];
        if (entry.Kind == "snapshot") return Snapshots.Open(name, Path.Combine(Directory, entry.File!), limits.MaxInputRows);
        return SourceCatalog.Open(SourceSpec.Parse(entry.Source), name, limits, ct, preview);
    }

    /// <summary>Materializes or references a source under a table name, replacing any previous table.</summary>
    public async Task<object> LoadAsync(string table, string source, Limits limits, CancellationToken ct)
    {
        var spec = SourceSpec.Parse(source);
        System.IO.Directory.CreateDirectory(Directory);
        Drop(table, save: false);
        SessionTable entry;
        if (SourceCatalog.IsLive(spec))
        {
            var opened = SourceCatalog.Open(spec, table, limits, ct);
            var file = $"{table}-{Guid.NewGuid():N}.json";
            var loadedAt = DateTime.UtcNow;
            var rows = await Snapshots.WriteAsync(opened, Path.Combine(Directory, file), new Dictionary<string, object?> { ["source"] = spec.Text, ["loadedAt"] = loadedAt }, ct);
            entry = new SessionTable(spec.Text, "snapshot", file, loadedAt, opened.Columns, rows, new(opened.Stats.Metadata), opened.Stats.Warnings.Count > 0 ? [.. opened.Stats.Warnings] : null);
        }
        else
        {
            var absolute = SourceCatalog.Absolutize(spec);
            var opened = SourceCatalog.Open(SourceSpec.Parse(absolute), table, limits, ct);
            entry = new SessionTable(absolute, "reference", null, DateTime.UtcNow, opened.Columns, null, null, null);
        }
        _tables[table] = entry;
        Save();
        return Describe(table, entry);
    }

    public bool Drop(string table, bool save = true)
    {
        if (!_tables.Remove(table, out var entry)) return false;
        if (entry.File != null) TryDelete(Path.Combine(Directory, entry.File));
        if (save) Save();
        return true;
    }

    public int Clear()
    {
        var count = _tables.Count;
        _tables.Clear();
        if (System.IO.Directory.Exists(Directory))
        {
            try { System.IO.Directory.Delete(Directory, recursive: true); }
            catch (IOException) { foreach (var f in System.IO.Directory.EnumerateFiles(Directory)) TryDelete(f); }
        }
        return count;
    }

    public static object Describe(string name, SessionTable t) => new
    {
        table = name,
        source = t.Source,
        stored = t.Kind == "snapshot" ? "materialized copy" : "reference (re-read on each query)",
        loadedAt = t.LoadedAt,
        rows = t.Rows,
        columns = t.Columns.Select(c => c.ToString()).ToArray(),
        warnings = t.Warnings
    };

    private void Save()
    {
        System.IO.Directory.CreateDirectory(Directory);
        var manifest = Path.Combine(Directory, "tables.json");
        var temp = manifest + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(_tables, ManifestJsonContext.Default.DictionaryStringSessionTable));
        File.Move(temp, manifest, overwrite: true);
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
