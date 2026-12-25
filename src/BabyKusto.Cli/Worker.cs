// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Text.Json;
using System.Text.Json.Nodes;
using BabyKusto.Cli.Sources;
using BabyKusto.Core;
using BabyKusto.Core.Evaluation;
using Kusto.Language;
using Kusto.Language.Symbols;
using Kusto.Language.Syntax;

namespace BabyKusto.Cli;

internal sealed record Binding(string Name, string Source);

internal sealed class WorkerRequest
{
    public string Op { get; set; } = "query";
    public string? Query { get; set; }
    public List<Binding> Bindings { get; set; } = [];
    public string? Session { get; set; }
    public int MaxRows { get; set; } = 1000;
    public int MaxCellChars { get; set; } = 2000;
    public string? Recipe { get; set; }
    public bool Compact { get; set; }
    public int SampleRows { get; set; }
}

/// <summary>A failure reported to the caller as structured JSON.</summary>
internal sealed class ToolException(string message, object? details = null) : Exception(message)
{
    public object? Details { get; } = details;
}

/// <summary>
/// Executes one request in the isolated worker process: resolves tables, reads sources and evaluates
/// KQL. The parent enforces the time limit by killing this process.
/// </summary>
internal static class Worker
{
    public const int MaxQueryChars = 16_384;
    private static readonly string[] AutoTables = ["Processes", "Perf"];

    public static async Task<object> ExecuteAsync(WorkerRequest request, CancellationToken ct)
    {
        if (request.MaxRows is < 1 or > 10_000) throw new ArgumentException("maxRows must be between 1 and 10000.");
        if (request.SampleRows is < 0 or > 3 || (request.SampleRows != 0 && request.Op != "schema"))
            throw new ArgumentException("Use --sample 1 to 3 with schema only.");
        if (request.MaxCellChars is < 20 or > 100_000) throw new ArgumentException("maxCellChars must be between 20 and 100000.");
        var limits = Limits.Default with { MaxOutputRows = request.MaxRows, MaxCellChars = request.MaxCellChars };
        var session = Session.Open(request.Session);
        foreach (var b in request.Bindings)
            if (!Snapshots.IsIdentifier(b.Name)) throw new ArgumentException($"Invalid table name '{b.Name}'. Use a KQL identifier.");

        return request.Op switch
        {
            "query" => Query(request, session, limits, ct),
            "schema" when request.Bindings.Count > 0 => Schema(request, session, limits, ct),
            "profile" => Profile(request, session, limits, ct),
            "load" => await Load(request, session, limits, ct),
            _ => throw new ArgumentException($"Unknown worker op '{request.Op}'.")
        };
    }

    private static Dictionary<string, string[]> Schemas(Dictionary<string, SourceTable> tables) =>
        tables.Values.ToDictionary(t => t.Name, t => t.Columns.Select(c => c.ToString()).ToArray());

    private static object Schema(WorkerRequest request, Session session, Limits limits, CancellationToken ct)
    {
        if (request.SampleRows == 0) return Schemas(OpenBindings(request, session, limits, ct));
        var samples = new JsonObject();
        OpenBindings(request, session, limits, ct, samples);
        return samples;
    }

    private static Dictionary<string, SourceTable> OpenBindings(WorkerRequest request, Session session, Limits limits, CancellationToken ct, JsonObject? samples = null)
    {
        var tables = new Dictionary<string, SourceTable>(StringComparer.Ordinal);
        foreach (var b in request.Bindings)
        {
            if (tables.ContainsKey(b.Name)) throw new ArgumentException($"Table {b.Name} is bound twice.");
            var preview = samples == null ? null : new SchemaPreview(request.SampleRows, Math.Min(80, request.MaxCellChars));
            tables[b.Name] = session.TryGet(b.Source, out _) ? session.OpenTable(b.Source, limits, ct, preview).Rename(b.Name) : SourceCatalog.Open(SourceSpec.Parse(b.Source), b.Name, limits, ct, preview);
            if (samples != null && preview != null) samples[b.Name] = preview.Result(tables[b.Name].Columns);
        }
        return tables;
    }

    private static object Query(WorkerRequest request, Session session, Limits limits, CancellationToken ct)
    {
        var query = (request.Query ?? "").Trim();
        if (query.Length is 0 or > MaxQueryChars || query.StartsWith('.'))
            throw new ArgumentException($"Pass a tabular KQL query, or several separated by ';' (max {MaxQueryChars / 1024} KiB).");

        var tables = OpenBindings(request, session, limits, ct);
        var referenced = KustoCode.Parse(query).Syntax.GetDescendants<NameReference>().Select(n => n.SimpleName).ToHashSet(StringComparer.Ordinal);
        foreach (var name in referenced.Where(n => !tables.ContainsKey(n)))
        {
            if (session.TryGet(name, out _)) tables[name] = session.OpenTable(name, limits, ct);
            else if (AutoTables.Contains(name)) tables[name] = SourceCatalog.Open(SourceSpec.Parse(name.ToLowerInvariant()), name, limits, ct);
        }
        if (tables.Count == 0)
            throw new ToolException("No table bound. Reference Processes or Perf, a session table, or bind Table=source.", new { sessionTables = session.Tables.Keys, sources = SourceCatalog.Kinds.Select(k => k.Form) });

        var globals = GlobalState.Default.WithDatabase(new DatabaseSymbol("db", tables.Values.Select(t => t.Type).ToArray()));
        var analyzed = KustoCode.ParseAndAnalyze(query, globals);
        var diagnostics = analyzed.GetDiagnostics().Where(d => d.Severity == "Error")
            .Select(d => new { position = d.Start, near = Near(query, d.Start), message = d.Message }).Take(5).ToArray();
        if (diagnostics.Length > 0)
        {
            var schemas = Schemas(tables);
            var sessions = session.Tables.Keys.Where(k => !tables.ContainsKey(k));
            var suggestion = SuggestQuery(query, diagnostics[0].position, globals, tables);
            throw new ToolException("Query is invalid.", suggestion == null
                ? new { diagnostics, tables = schemas, sessionTables = sessions }
                : new { diagnostics, tables = schemas, sessionTables = sessions, suggestedQuery = suggestion });
        }

        var engine = new BabyKustoEngine();
        foreach (var t in tables.Values) engine.AddGlobalTable(t);
        var results = new List<QueryResult>();
        var truncatedCells = 0;
        try
        {
            // The engine writes diagnostics to stdout; keep the worker's stdout machine-readable.
            var stdout = Console.Out;
            Console.SetOut(TextWriter.Null);
            try
            {
                foreach (var evaluated in engine.EvaluateBatch(analyzed))
                {
                    if (evaluated is not TabularResult result) throw new ArgumentException("Only tabular KQL results are supported.");
                    var columns = ((TableSymbol)result.Type).Columns.Select(c => new ResultColumn(c.Name, c.Type.Name)).ToArray();
                    var rows = new List<object?[]>();
                    var truncated = false;
                    foreach (var chunk in result.Value.GetData())
                    {
                        ct.ThrowIfCancellationRequested();
                        var chunkColumns = chunk.Columns;
                        for (var row = 0; row < chunk.RowCount; row++)
                        {
                            if (rows.Count == limits.MaxOutputRows) { truncated = true; break; }
                            var cells = new object?[chunkColumns.Length];
                            for (var c = 0; c < cells.Length; c++)
                            {
                                cells[c] = Output.Cell(chunkColumns[c].GetValue(row), limits.MaxCellChars, out var cut);
                                if (cut) truncatedCells++;
                            }
                            rows.Add(cells);
                        }
                        if (truncated) break;
                    }
                    results.Add(new QueryResult(columns, rows, rows.Count, truncated));
                }
            }
            finally
            {
                Console.SetOut(stdout);
            }
        }
        catch (Exception ex) when (FindSource(ex) is { } source)
        {
            throw new ToolException(source.Message, new { tables = Schemas(tables) });
        }
        catch (Exception ex) when (Find<UnsupportedKqlException>(ex) is { } unsupported)
        {
            throw new ToolException(
                $"BabyKusto doesn't support {unsupported.Construct}. Rewrite that part without changing what the query asks.{RewriteHint(unsupported.Construct)} `describe` lists the supported operators and functions.",
                new { unsupported = unsupported.Construct, at = unsupported.QueryText, tables = Schemas(tables) });
        }
        catch (Exception ex) when (ex is not (ToolException or OperationCanceledException))
        {
            if (Environment.GetEnvironmentVariable("AGENT_KQL_DEBUG") == "1") Console.Error.WriteLine(ex);
            var inner = ex.GetBaseException();
            throw new ToolException($"Query failed in BabyKusto: {inner.GetType().Name}: {inner.Message}", new { tables = Schemas(tables) });
        }

        var warnings = new List<string>();
        var inputs = tables.Values.ToDictionary(t => t.Name, t => Summarize(t, warnings));
        if (results.Count == 0) throw new ArgumentException("The query has no tabular statement to return.");
        if (results.Any(r => r.Truncated)) warnings.Add($"Output stopped at {limits.MaxOutputRows} rows; aggregate or filter further (or raise maxRows).");
        if (truncatedCells > 0) warnings.Add($"{truncatedCells} long cells were cut to {limits.MaxCellChars} chars.");

        if (request.Compact)
        {
            static string[] Names(QueryResult r) => Array.ConvertAll(r.Columns, c => c.Name);
            var compact = new Dictionary<string, object?>();
            if (results.Count == 1)
            {
                compact["columns"] = Names(results[0]);
                compact["rows"] = results[0].Rows;
                if (results[0].Truncated) compact["truncated"] = true;
            }
            else
            {
                compact["results"] = results.Select(r => new CompactResult(Names(r), r.Rows, r.Truncated)).ToArray();
            }
            compact["inputs"] = inputs.ToDictionary(k => k.Key, k => new CompactInput(k.Value.RowsRead, k.Value.ReadToEnd, k.Value.LimitReached));
            compact["warnings"] = warnings;
            return compact;
        }

        // A batch (statements separated by ';') returns one entry per statement; a single query keeps the flat shape.
        var response = results.Count == 1
            ? new Dictionary<string, object?> { ["columns"] = results[0].Columns, ["rows"] = results[0].Rows, ["rowCount"] = results[0].RowCount, ["truncated"] = results[0].Truncated }
            : new Dictionary<string, object?> { ["results"] = results };
        response["inputs"] = inputs;
        response["warnings"] = warnings;
        if (request.Recipe != null) { response["recipe"] = request.Recipe; response["query"] = query; }
        return response;
    }

    public static InputSummary Summarize(SourceTable t, List<string> warnings)
    {
        foreach (var w in t.Stats.Warnings) warnings.Add($"{t.Name}: {w}");
        if (t.Stats.TruncatedReason != null) warnings.Add($"{t.Name}: input stopped early ({t.Stats.TruncatedReason}); results are partial.");
        return new InputSummary(t.Source, t.Stats.RowsRead, t.Stats.EndOfInput, t.Stats.TruncatedReason, t.Stats.Metadata.Count > 0 ? t.Stats.Metadata : null);
    }

    private static object Profile(WorkerRequest request, Session session, Limits limits, CancellationToken ct)
    {
        if (request.Bindings.Count != 1) throw new ArgumentException("Profile one source or session table.");
        var b = request.Bindings[0];
        var table = session.TryGet(b.Source, out _) ? session.OpenTable(b.Source, limits, ct) : SourceCatalog.Open(SourceSpec.Parse(b.Source), b.Name, limits, ct);
        try
        {
            return Profiler.Profile(table, limits.MaxCellChars);
        }
        catch (SourceException ex)
        {
            throw new ToolException(ex.Message);
        }
    }

    private static async Task<object> Load(WorkerRequest request, Session session, Limits limits, CancellationToken ct)
    {
        if (request.Bindings.Count == 0) throw new ArgumentException("Load needs at least one Table=source.");
        var loaded = new List<object>();
        foreach (var b in request.Bindings)
        {
            try { loaded.Add(await session.LoadAsync(b.Name, b.Source, limits, ct)); }
            catch (SourceException ex) { throw new ToolException(ex.Message); }
        }
        return new { session = session.Name, loaded };
    }

    private static string Near(string query, int position)
    {
        var start = Math.Clamp(position - 20, 0, query.Length);
        var end = Math.Clamp(position + 30, start, query.Length);
        return query[start..end];
    }

    // Only offer a single, unambiguous identifier edit that passes analysis. Never run a suggestion.
    private static string? SuggestQuery(string query, int start, GlobalState globals, Dictionary<string, SourceTable> tables)
    {
        if ((uint)start >= query.Length) return null;
        var end = start;
        while (end < query.Length && (char.IsAsciiLetterOrDigit(query[end]) || query[end] == '_')) end++;
        if (end == start || end - start > 128) return null;
        var name = query[start..end];
        var function = query.AsSpan(end).TrimStart().StartsWith("(");
        IEnumerable<string> names = function
            ? BabyKustoCapabilities.ScalarFunctions.Concat(BabyKustoCapabilities.AggregateFunctions)
            : tables.Keys.Concat(tables.Values.SelectMany(t => t.Columns.Select(c => c.name)));
        var candidates = names.Distinct(StringComparer.Ordinal).ToArray();
        var matches = candidates.Where(n => n.Equals(name, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matches.Length == 0 && function)
        {
            matches = name.ToLowerInvariant() switch
            {
                "lower" => ["tolower"],
                "upper" => ["toupper"],
                "length" => ["strlen"],
                "mean" => ["avg"],
                "if" => ["iff"],
                _ => []
            };
        }
        if (matches.Length == 0 && name.Length >= 3)
            matches = candidates.Where(n => OneEdit(name, n)).Take(2).ToArray();
        if (matches.Length != 1 || !Snapshots.IsIdentifier(matches[0])) return null;
        var replacement = matches[0] == name && !function ? $"['{name}']" : matches[0];
        var corrected = query[..start] + replacement + query[end..];
        if (corrected == query || corrected.Length > MaxQueryChars) return null;
        return KustoCode.ParseAndAnalyze(corrected, globals).GetDiagnostics().Any(d => d.Severity == "Error") ? null : corrected;
    }

    private static bool OneEdit(ReadOnlySpan<char> a, ReadOnlySpan<char> b)
    {
        if (a.Length > b.Length) return OneEdit(b, a);
        if (b.Length - a.Length > 1) return false;
        int i = 0;
        while (i < a.Length && a[i] == b[i]) i++;
        if (a.Length != b.Length) return a[i..].SequenceEqual(b[(i + 1)..]);
        if (i == a.Length) return false;
        return a[(i + 1)..].SequenceEqual(b[(i + 1)..]) ||
            (i + 1 < a.Length && a[i] == b[i + 1] && a[i + 1] == b[i] && a[(i + 2)..].SequenceEqual(b[(i + 2)..]));
    }

    private static string RewriteHint(string construct) => construct switch
    {
        _ when construct.Contains("'parse'") => " Use extract(@\"regex\", group, text) for each field instead.",
        _ when construct.Contains("'make-series'") => " Use summarize ... by bin(timestamp, 1h) instead.",
        _ when construct.Contains("'lookup'") => " Use join kind=leftouter instead.",
        _ when construct.Contains("'top-nested'") => " Use summarize then top, per level.",
        _ => "",
    };

    private static T? Find<T>(Exception? ex) where T : Exception
    {
        for (; ex != null; ex = ex.InnerException)
        {
            if (ex is T match) return match;
            if (ex is AggregateException agg) return agg.InnerExceptions.Select(Find<T>).FirstOrDefault(s => s != null);
        }
        return null;
    }

    private static SourceException? FindSource(Exception? ex)
    {
        for (; ex != null; ex = ex.InnerException)
        {
            if (ex is SourceException s) return s;
            if (ex is AggregateException agg) return agg.InnerExceptions.Select(FindSource).FirstOrDefault(s => s != null);
        }
        return null;
    }

    /// <summary>Entry point of the worker process: reads a request from stdin, writes JSON to stdout or an error to stderr.</summary>
    public static async Task<int> MainAsync()
    {
        try
        {
            var request = JsonSerializer.Deserialize<WorkerRequest>(await Console.In.ReadToEndAsync(), Json.Options)
                ?? throw new ArgumentException("Empty worker request.");
            var result = await RespondAsync(request, CancellationToken.None);
            if (result.Stdout.Length > 0) Console.Out.Write(result.Stdout);
            if (result.Stderr.Length > 0) Console.Error.Write(result.Stderr);
            return result.ExitCode;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(Json.Error(ex));
            return 2;
        }
    }

    /// <summary>Executes a request and renders it as the JSON the CLI prints: output on success, an error otherwise.</summary>
    public static async Task<WorkerResult> RespondAsync(WorkerRequest request, CancellationToken ct)
    {
        try
        {
            var result = await ExecuteAsync(request, ct);
            var json = JsonSerializer.Serialize(result, Json.Options);
            if (System.Text.Encoding.UTF8.GetByteCount(json) > Json.MaxOutputBytes) throw new ToolException("Result is too large. Project fewer columns, aggregate, or lower maxRows/maxCellChars.");
            return new WorkerResult(0, json + "\n", "");
        }
        catch (OperationCanceledException)
        {
            return new WorkerResult(2, "", JsonSerializer.Serialize(new { error = "Cancelled." }, Json.Options) + "\n");
        }
        catch (Exception ex)
        {
            return new WorkerResult(2, "", Json.Error(ex) + "\n");
        }
    }
}

internal static class Json
{
    public const int MaxOutputBytes = 8 * 1024 * 1024;
    /// <summary>Source-generated metadata first; reflection only for ad-hoc command payloads it doesn't cover.</summary>
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        TypeInfoResolver = System.Text.Json.Serialization.Metadata.JsonTypeInfoResolver.Combine(WebJsonContext.Default, new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver())
    };

    /// <summary>Default (as-declared) naming for session manifests and snapshot files, source-generated first.</summary>
    public static readonly JsonSerializerOptions ManifestOptions = new()
    {
        TypeInfoResolver = System.Text.Json.Serialization.Metadata.JsonTypeInfoResolver.Combine(ManifestJsonContext.Default, new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver())
    };

    public static string Error(Exception ex)
    {
        var (message, details) = ex switch
        {
            ToolException t => (t.Message, t.Details),
            SourceException s => (s.Message, null),
            ArgumentException or InvalidOperationException or FileNotFoundException or DirectoryNotFoundException or UnauthorizedAccessException or NotImplementedException => (ex.Message, null),
            JsonException => ("Invalid JSON input: " + ex.Message, null),
            _ => ("Operation failed; check the requested source, paths and input format.", (object?)null)
        };
        var error = new Dictionary<string, object?> { ["error"] = message };
        if (details != null)
            foreach (var p in JsonSerializer.SerializeToElement(details, Options).EnumerateObject())
                error[p.Name] = p.Value;
        return JsonSerializer.Serialize(error, Options);
    }
}
