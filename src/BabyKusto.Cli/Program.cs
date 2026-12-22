using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using BabyKusto.Cli;
using BabyKusto.Core;
using BabyKusto.Core.Evaluation;
using Kusto.Language.Symbols;

const int maxRows = 10_000, maxOutputRows = 1_000, maxBytes = 8 * 1024 * 1024;
var stdout = Console.Out;
var processColumns = new[] { "timestamp:datetime", "pid:long", "started:datetime", "name:string", "workingSetBytes:long", "cpuSeconds:real" };
var BuiltInTables = new Dictionary<string, object>
{
    ["Processes"] = new { source = "processes (auto-bound)", grain = "one row per process, single sample", columns = processColumns },
    ["Perf"] = new { source = "perf (auto-bound)", grain = "one row per process per sample; 3 samples 1s apart (~2s)", columns = processColumns,
        note = "cpuSeconds is cumulative; use max(cpuSeconds)-min(cpuSeconds) by pid, name for CPU used during the window." },
    ["Files"] = new { source = "files:<workspace-subdirectory> (bind explicitly)", grain = "one row per file; hidden/sensitive entries skipped",
        columns = new[] { "relativePath:string", "sizeBytes:long", "lastModified:datetime" } },
};
try
{
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; deadline.Cancel(); };
    switch (args)
    {
        case ["describe"] or ["--help"]:
            Write(new {
                usage = "agent-kql run \"<KQL>\" [Table=source ...]  — one call: collects sources, runs KQL, prints JSON. Processes and Perf bind automatically when referenced.",
                sources = new[] {
                    "processes | perf  (built-in local collectors)",
                    "files:<workspace-subdirectory>  (file metadata, never contents)",
                    "<file>.csv | .tsv | .jsonl | .ndjson | .json  (schema inferred; a .json with columns/rows is used as a snapshot)",
                    "csv:<file> | tsv:<file> | jsonl:<file> | json:<file>  (force a format)"
                },
                tables = BuiltInTables,
                examples = new[] {
                    "agent-kql run \"Processes | order by workingSetBytes desc | take 5 | project name, pid, workingSetBytes\"",
                    "agent-kql run \"Perf | summarize cpu=max(cpuSeconds)-min(cpuSeconds), mem=max(workingSetBytes) by pid, name | order by cpu desc | take 5\"",
                    "agent-kql run \"Files | summarize n=count(), bytes=sum(sizeBytes) | extend mb=bytes/1048576\" Files=files:src",
                    "agent-kql run \"Jobs | where Status == 'failed' | count\" Jobs=jobs.csv"
                },
                commands = new[] {
                    "run <KQL> [Table=source ...]",
                    "demo",
                    "describe",
                    "describe <snapshot.json>",
                    "import <csv|tsv|jsonl|json> <input-file> [schema.json] <snapshot.json>",
                    "fetch-local <processes|perf|files> <snapshot.json> [workspace-subdirectory]",
                    "fetch-ga4 <property-id> <YYYY-MM-DD> <YYYY-MM-DD> <dimensions-csv-or-> <metrics-csv> <snapshot.json>",
                    "query <query.kql> <TableName=snapshot.json> [OtherTable=snapshot.json...]"
                },
                semantics = "KQL executes locally in an isolated worker on data captured for the call, never on the live source.",
                maxInputRowsPerTable = maxRows, maxOutputRows, maxTablesPerQuery = 4
            });
            break;
        case ["run", var inlineQuery, .. var sources] when sources.Length <= 4:
            return await RunInlineAsync(inlineQuery, sources, deadline.Token);
        case ["demo"]:
            var demo = new BabyKustoEngine();
            using (var data = Assembly.GetExecutingAssembly().GetManifestResourceStream("Builds.json"))
            using (var kql = Assembly.GetExecutingAssembly().GetManifestResourceStream("FailedBuilds.kql"))
            using (var reader = new StreamReader(kql!))
            using (var doc = JsonDocument.Parse(data!))
            {
                var table = doc.RootElement;
                demo.AddGlobalTable(ToTable("Builds", table));
                var query = reader.ReadToEnd();
                var (columns, rows, truncated) = RunQuery(demo, query);
                Write(new { query, columns, rows, truncated, metadata = Metadata(table) });
            }
            break;
        case ["describe", var snapshot]:
            using (var doc = ReadDoc(snapshot))
            {
                var x = doc.RootElement;
                Write(new { columns = x.GetProperty("columns"), rowCount = x.GetProperty("rows").GetArrayLength(), metadata = Metadata(x) });
            }
            break;
        case ["import", var format, var input, var schema, var imported]:
            await FileImports.RunAsync(format, input, schema, imported, deadline.Token);
            PrintSnapshot(imported);
            break;
        case ["import", var format, var input, var imported]:
            await FileImports.RunAsync(format, input, null, imported, deadline.Token);
            PrintSnapshot(imported);
            break;
        case ["fetch-local", var source, var output, .. var rest] when rest.Length <= 1:
            if ((source == "files") != (rest.Length == 1))
                throw new ArgumentException("Only files accepts and requires a workspace subdirectory.");
            await LocalSources.FetchAsync(source, rest.SingleOrDefault(), output, deadline.Token);
            PrintSnapshot(output);
            break;
        case ["fetch-ga4", var property, var start, var end, var dims, var metrics, var destination]:
            await Ga4Source.FetchAsync(property, start, end, dims == "-" ? [] : dims.Split(','), metrics.Split(','), destination, deadline.Token);
            PrintSnapshot(destination);
            break;
        case ["query", .. var queryArgs] when queryArgs.Length is >= 2 and <= 5:
            return await RunWorkerAsync(queryArgs, deadline.Token);
        case ["_evaluate", var file, .. var bindings] when bindings.Length is >= 1 and <= 4:
            return Evaluate(file, bindings);
        default:
            throw new ArgumentException("Unknown command or arguments. Run agent-kql describe.");
    }
    return 0;
}
catch (OperationCanceledException)
{
    Console.Error.WriteLine(JsonSerializer.Serialize(new { error = "Operation cancelled or exceeded 30 seconds." }));
    return 2;
}
catch (Exception ex)
{
    // Do not include external response bodies, evaluator diagnostics, query text, or file contents.
    var reason = args.FirstOrDefault() == "_evaluate"
        ? "Query failed: check the snapshot schema and use a supported BabyKusto operator or function."
        : ex is ArgumentException or InvalidOperationException ? ex.Message : "Operation failed; check the requested source, paths and input format.";
    Console.Error.WriteLine(JsonSerializer.Serialize(new { error = reason }));
    return 2;
}

void Write(object data)
{
    var bytes = JsonSerializer.SerializeToUtf8Bytes(data);
    if (bytes.Length > maxBytes) throw new InvalidOperationException("Result is too large. Project fewer columns or use a smaller row limit.");
    stdout.WriteLine(System.Text.Encoding.UTF8.GetString(bytes));
}
void PrintSnapshot(string path)
{
    using var doc = ReadDoc(path);
    var x = doc.RootElement;
    Write(new { snapshot = path, columns = x.GetProperty("columns"), rowCount = x.GetProperty("rows").GetArrayLength(), metadata = Metadata(x) });
}
static JsonElement? Metadata(JsonElement root) => root.TryGetProperty("metadata", out var m) ? m : null;
static JsonDocument ReadDoc(string path)
{
    using var stream = File.OpenRead(path);
    if (stream.Length > maxBytes) throw new ArgumentException("Snapshot exceeds 8 MiB.");
    var bytes = new byte[(int)stream.Length];
    stream.ReadExactly(bytes);
    if (stream.ReadByte() != -1) throw new ArgumentException("Snapshot changed while opening.");
    return JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 16 });
}
async Task<int> RunInlineAsync(string query, string[] sources, CancellationToken token)
{
    query = query.Trim();
    if (query.Length is 0 or > 16_384 || query.StartsWith('.'))
        throw new ArgumentException("Pass one tabular KQL query (max 16 KiB) as the first argument.");
    var bindings = new List<(string Name, string Source)>();
    bool IsBound(string name) => bindings.Any(b => string.Equals(b.Name, name, StringComparison.OrdinalIgnoreCase));
    foreach (var binding in sources)
    {
        var split = binding.Split('=', 2);
        if (split.Length != 2 || !IsIdentifier(split[0]) || split[1].Length == 0 || IsBound(split[0]))
            throw new ArgumentException("Use unique Table=source bindings. Run agent-kql describe for source forms.");
        bindings.Add((split[0], split[1]));
    }
    var referenced = Kusto.Language.KustoCode.Parse(query).Syntax
        .GetDescendants<Kusto.Language.Syntax.NameReference>().Select(n => n.SimpleName).ToHashSet(StringComparer.Ordinal);
    foreach (var (name, source) in new[] { ("Processes", "processes"), ("Perf", "perf") })
        if (referenced.Contains(name) && !IsBound(name)) bindings.Add((name, source));
    if (referenced.Contains("Files") && !IsBound("Files"))
        throw new ArgumentException("Files needs an explicit directory: add Files=files:<workspace-subdirectory>.");
    if (bindings.Count == 0)
        throw new ArgumentException("No table bound. Reference Processes or Perf, or add Table=source. Run agent-kql describe.");
    if (bindings.Count > 4) throw new ArgumentException("At most 4 tables per query.");

    var scratch = Directory.CreateTempSubdirectory("agent-kql-");
    try
    {
        var queryFile = Path.Combine(scratch.FullName, "query.kql");
        await File.WriteAllTextAsync(queryFile, query, token);
        var workerArgs = new List<string> { queryFile };
        for (var i = 0; i < bindings.Count; i++)
        {
            var path = await ResolveSourceAsync(bindings[i].Source, Path.Combine(scratch.FullName, $"{i}.json"), token);
            workerArgs.Add($"{bindings[i].Name}={path}");
        }
        return await RunWorkerAsync(workerArgs.ToArray(), token);
    }
    finally
    {
        try { scratch.Delete(recursive: true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
static async Task<string> ResolveSourceAsync(string source, string scratchFile, CancellationToken token)
{
    if (source is "processes" or "perf")
    {
        await LocalSources.FetchAsync(source, null, scratchFile, token);
        return scratchFile;
    }
    if (source.StartsWith("files:", StringComparison.Ordinal))
    {
        await LocalSources.FetchAsync("files", source["files:".Length..], scratchFile, token);
        return scratchFile;
    }
    var format = new[] { "csv", "tsv", "jsonl", "json" }.FirstOrDefault(f => source.StartsWith(f + ":", StringComparison.Ordinal));
    var path = format is null ? source : source[(format.Length + 1)..];
    if (!File.Exists(path)) throw new ArgumentException($"Unknown source or missing file: {source}. Run agent-kql describe.");
    format ??= Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".csv" => "csv",
        ".tsv" => "tsv",
        ".jsonl" or ".ndjson" => "jsonl",
        ".json" => IsSnapshot(path) ? null : "json",
        _ => throw new ArgumentException("Can't tell the file format; prefix it with csv:, tsv:, jsonl: or json:.")
    };
    if (format is null) return path;
    await FileImports.RunAsync(format, path, null, scratchFile, token);
    return scratchFile;
}
static bool IsSnapshot(string path)
{
    using var doc = ReadDoc(path);
    return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("columns", out _) && doc.RootElement.TryGetProperty("rows", out _);
}
static async Task<int> RunWorkerAsync(string[] args, CancellationToken token)
{
    var launcher = Environment.ProcessPath ?? throw new InvalidOperationException("Could not find the query worker launcher.");
    var info = new ProcessStartInfo(launcher) { UseShellExecute = false };
    if (string.Equals(Path.GetFileNameWithoutExtension(launcher), "dotnet", StringComparison.OrdinalIgnoreCase))
        info.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
    info.ArgumentList.Add("_evaluate");
    foreach (var arg in args) info.ArgumentList.Add(arg);
    info.Environment.Remove("GA4_ACCESS_TOKEN");
    using var process = Process.Start(info) ?? throw new InvalidOperationException("Could not launch the KQL query worker.");
    try { await process.WaitForExitAsync(token); }
    catch (OperationCanceledException)
    {
        if (!process.HasExited) {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
        }
        throw;
    }
    return process.ExitCode;
}
int Evaluate(string path, string[] bindings)
{
    using var queryStream = File.OpenRead(path);
    if (queryStream.Length is 0 or > 16_384) throw new ArgumentException("Invalid query length.");
    var queryBytes = new byte[(int)queryStream.Length];
    queryStream.ReadExactly(queryBytes);
    if (queryStream.ReadByte() != -1) throw new ArgumentException("Query changed while opening.");
    var query = System.Text.Encoding.UTF8.GetString(queryBytes).TrimStart('\uFEFF').Trim();
    if (query.Length == 0 || query.StartsWith('.')) throw new ArgumentException("Only tabular queries are supported.");
    var engine = new BabyKustoEngine();
    var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    var inputs = new Dictionary<string, object?>();
    var tables = new List<TableSymbol>();
    foreach (var binding in bindings)
    {
        var split = binding.Split('=', 2);
        if (split.Length != 2 || !IsIdentifier(split[0]) || !names.Add(split[0]))
            throw new ArgumentException("Use unique explicit TableName=snapshot.json bindings.");
        using var doc = ReadDoc(split[1]);
        var x = doc.RootElement;
        var table = ToTable(split[0], x);
        engine.AddGlobalTable(table);
        tables.Add(table.Type);
        inputs.Add(split[0], new { rows = x.GetProperty("rows").GetArrayLength(), metadata = Metadata(x)?.Clone() });
    }

    // Report only parser/analyzer messages and column schemas: they derive from the query and
    // schema, not from row values, so they're safe to show and let an agent fix the query in one step.
    var schemas = tables.ToDictionary(t => t.Name, t => t.Columns.Select(c => $"{c.Name}:{c.Type.Name}").ToArray());
    var analyzed = Kusto.Language.KustoCode.ParseAndAnalyze(query,
        Kusto.Language.GlobalState.Default.WithDatabase(new DatabaseSymbol("MyDb", tables.ToArray())));
    var diagnostics = analyzed.GetDiagnostics().Where(d => d.Severity == "Error")
        .Select(d => new { position = d.Start, message = d.Message }).Take(5).ToArray();
    if (diagnostics.Length > 0)
    {
        Console.Error.WriteLine(JsonSerializer.Serialize(new { error = "Query is invalid.", diagnostics, tables = schemas }));
        return 2;
    }

    (object columns, List<object?[]> rows, bool truncated) result;
    try
    {
        result = RunQuery(engine, query);
    }
    catch (Exception ex) when (ex is not OperationCanceledException)
    {
        Console.Error.WriteLine(JsonSerializer.Serialize(new {
            error = "Query is valid KQL but failed in BabyKusto; it may use an unsupported operator or function (e.g. use 'order by X desc | take N' instead of 'top'). Simplify it.",
            tables = schemas }));
        return 2;
    }
    Write(new { result.columns, result.rows, result.truncated, inputs });
    return 0;
}

static (object columns, List<object?[]> rows, bool truncated) RunQuery(BabyKustoEngine engine, string query)
{
    // Upstream writes parse diagnostics to stdout. Keep stdout machine-readable and avoid echoing input.
    Console.SetOut(TextWriter.Null);
    if (engine.Evaluate(query) is not TabularResult result) throw new ArgumentException("Only tabular KQL results are supported.");
    var columns = ((TableSymbol)result.Type).Columns.Select(c => new { name = c.Name, type = c.Type.Name }).ToArray();
    var rows = new List<object?[]>();
    var truncated = false;
    foreach (var chunk in result.Value.GetData())
    {
        for (var row = 0; row < chunk.RowCount; row++)
        {
            if (rows.Count == maxOutputRows) { truncated = true; break; }
            rows.Add(chunk.Columns.Select(c => Normalize(c.RawData.GetValue(row))).ToArray());
        }
        if (truncated) break;
    }
    return (columns, rows, truncated);
}

static object? Normalize(object? value) => value is double d && !double.IsFinite(d) ? null : value;
static bool IsIdentifier(string name) => Regex.IsMatch(name, @"\A[A-Za-z_][A-Za-z0-9_]{0,63}\z", RegexOptions.CultureInvariant);
static ITableSource ToTable(string name, JsonElement root)
{
    var schema = root.GetProperty("columns").EnumerateArray().ToArray();
    var rows = root.GetProperty("rows").EnumerateArray().ToArray();
    if (schema.Length is 0 or > 32 || rows.Length > maxRows || rows.Any(row => row.GetArrayLength() != schema.Length))
        throw new ArgumentException("Snapshot shape exceeds limits or doesn't match schema.");
    var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    var columns = new Column[schema.Length];
    var symbols = new ColumnSymbol[schema.Length];
    for (var j = 0; j < schema.Length; j++)
    {
        var columnName = schema[j].GetProperty("name").GetString() ?? "";
        if (!IsIdentifier(columnName) || !names.Add(columnName))
            throw new ArgumentException("Snapshot contains invalid or duplicate column names.");
        var values = rows.Select(r => r[j]).ToArray();
        columns[j] = schema[j].GetProperty("type").GetString() switch
        {
            "string" => Column.Create(ScalarTypes.String, values.Select(v => v.GetString() ?? "").ToArray()),
            "long" => Column.Create(ScalarTypes.Long, values.Select(v => v.ValueKind == JsonValueKind.Null ? (long?)null : v.GetInt64()).ToArray()),
            "real" => Column.Create(ScalarTypes.Real, values.Select(v => v.ValueKind == JsonValueKind.Null ? (double?)null : v.GetDouble()).ToArray()),
            "bool" => Column.Create(ScalarTypes.Bool, values.Select(v => v.ValueKind == JsonValueKind.Null ? (bool?)null : v.GetBoolean()).ToArray()),
            "datetime" => Column.Create(ScalarTypes.DateTime, values.Select(v => v.ValueKind == JsonValueKind.Null ? (DateTime?)null : DateTimeOffset.Parse(v.GetString()!, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal).UtcDateTime).ToArray()),
            _ => throw new ArgumentException("Unsupported snapshot column type.")
        };
        symbols[j] = new ColumnSymbol(columnName, columns[j].Type);
    }
    return new InMemoryTableSource(new TableSymbol(name, symbols), columns);
}
