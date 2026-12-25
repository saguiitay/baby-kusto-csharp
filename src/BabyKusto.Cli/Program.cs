// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Reflection;
using System.Text.Json;
using BabyKusto.Cli;
using BabyKusto.Cli.Sources;
using BabyKusto.Core;

if (args is ["_worker"]) return await Worker.MainAsync();
if (args is ["mcp"]) return await McpServer.RunAsync();

using var trace = EvaluationTrace.Start();
try
{
    var (rest, options) = ParseOptions(args);
    if (trace != null) trace.Command = rest.FirstOrDefault() ?? "describe";
    using var cancel = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancel.Cancel(); };
    var ct = cancel.Token;

    switch (rest)
    {
        case [] or ["describe"] or ["--help"] or ["help"]:
            Write(Describe());
            return 0;
        case ["describe", var snapshot]:
            using (var doc = Snapshots.ReadDocument(snapshot))
            {
                var x = doc.RootElement;
                Write(new { columns = x.GetProperty("columns"), rowCount = x.GetProperty("rows").GetArrayLength(), metadata = x.TryGetProperty("metadata", out var m) ? m : (JsonElement?)null });
            }
            return 0;
        case ["demo"]:
            return await DemoAsync(options, ct);
        case ["run", var inlineQuery, .. var sources]:
            return await Run(new WorkerRequest { Query = inlineQuery, Bindings = ParseBindings(sources) }, options, ct);
        case ["query", var queryFile, .. var sources]:
            return await Run(new WorkerRequest { Query = ReadQueryFile(queryFile), Bindings = ParseBindings(sources) }, options, ct);
        case ["schema", .. var targets] when targets.Length > 1:
            return await Run(new WorkerRequest { Op = "schema", Bindings = ParseBindings(targets) }, options, ct);
        case ["schema" or "profile", var target]:
            var binding = target.Contains('=') && Snapshots.IsIdentifier(target.Split('=', 2)[0]) ? ParseBindings([target])[0] : new Binding("T", target);
            return await Run(new WorkerRequest { Op = rest[0], Bindings = [binding] }, options, ct);
        case ["load", .. var loads] when loads.Length > 0:
            return await Run(new WorkerRequest { Op = "load", Bindings = ParseBindings(loads) }, options, ct);
        case ["tables"]:
            Write(McpServer.TablesInfo(Session.Open(options.Session)));
            return 0;
        case ["drop", var dropTable]:
            Write(new { dropped = Session.Open(options.Session).Drop(dropTable) });
            return 0;
        case ["clear"]:
            Write(new { dropped = Session.Open(options.Session).Clear(), cachedFilesRemoved = FileCache.Clear() });
            return 0;
        case ["recipes"]:
            Write(Recipes.List());
            return 0;
        case ["recipes", var name]:
            Write(Recipes.List(name));
            return 0;
        case ["recipe", var recipeName, .. var recipeArgs]:
            var parsed = recipeArgs.Select(a => a.Split('=', 2)).ToArray();
            if (parsed.Any(p => p.Length != 2 || p[0].Length == 0)) throw new ArgumentException("Recipe parameters use name=value.");
            return await Run(Recipes.Expand(recipeName, parsed.ToDictionary(p => p[0], p => p[1], StringComparer.OrdinalIgnoreCase)), options, ct);
        case ["import", var format, var input, var schema, var imported]:
            await FileImports.RunAsync(format, input, schema, imported, ct);
            PrintSnapshot(imported);
            return 0;
        case ["import", var format, var input, var imported]:
            if (format is not ("csv" or "tsv" or "jsonl" or "json")) throw new ArgumentException("Import format must be csv, tsv, jsonl, or json.");
            var table = TabularSource.Open(new SourceSpec(format, input, new Dictionary<string, string>(), $"{format}:{input}"), "T", 10_000_000, Limits.Default.MaxInputBytes);
            await Snapshots.WriteAsync(table, imported, null, ct);
            PrintSnapshot(imported);
            return 0;
        case ["fetch-local", var source, var output, .. var dir] when dir.Length <= 1:
            if ((source == "files") != (dir.Length == 1))
                throw new ArgumentException("Only files accepts and requires a workspace subdirectory.");
            await LocalSources.FetchAsync(source, dir.SingleOrDefault(), output, ct);
            PrintSnapshot(output);
            return 0;
        case ["fetch-ga4", var property, var start, var end, var dims, var metrics, var destination]:
            await Ga4Source.FetchAsync(property, start, end, dims == "-" ? [] : dims.Split(','), metrics.Split(','), destination, ct);
            PrintSnapshot(destination);
            return 0;
        default:
            if (trace != null) trace.Command = "invalid";
            throw new ArgumentException("Unknown command or arguments. Run agent-kql describe.");
    }
}
catch (OperationCanceledException)
{
    return Fail(JsonSerializer.Serialize(new { error = "Operation cancelled." }));
}
catch (Exception ex)
{
    // Don't echo external response bodies, evaluator internals, or file contents.
    return Fail(Json.Error(ex));
}

int Fail(string error)
{
    Console.Error.WriteLine(error);
    trace?.Record(error + Environment.NewLine, 2);
    return 2;
}

async Task<int> Run(WorkerRequest request, CliOptions options, CancellationToken ct)
{
    request.Session = options.Session;
    request.Compact = options.Compact;
    request.SampleRows = options.SampleRows;
    if (options.MaxRows is { } maxRows) request.MaxRows = maxRows;
    if (options.MaxCellChars is { } maxCell) request.MaxCellChars = maxCell;
    var result = await WorkerClient.RunInProcessAsync(request, options.TimeoutSeconds, ct);
    if (result.Stdout.Length > 0) Console.Out.Write(result.Stdout);
    var stderr = result.Stderr;
    if (stderr.Length > 0)
    {
        if (!stderr.EndsWith('\n')) stderr += "\n";
        Console.Error.Write(stderr);
    }
    trace?.Record(result.Stdout + stderr, result.ExitCode);
    return result.ExitCode;
}

async Task<int> DemoAsync(CliOptions options, CancellationToken ct)
{
    var assembly = Assembly.GetExecutingAssembly();
    var temp = Path.Combine(Path.GetTempPath(), $"agent-kql-demo-{Guid.NewGuid():N}.json");
    try
    {
        await using (var data = assembly.GetManifestResourceStream("Builds.json")!)
        await using (var file = File.Create(temp))
            await data.CopyToAsync(file, ct);
        using var reader = new StreamReader(assembly.GetManifestResourceStream("FailedBuilds.kql")!);
        var query = await reader.ReadToEndAsync(ct);
        var header = JsonSerializer.Serialize(new { query }, Json.Options);
        Console.Out.WriteLine(header);
        trace?.Record(header + Environment.NewLine, 0);
        return await Run(new WorkerRequest { Query = query, Bindings = [new Binding("Builds", "snapshot:" + temp)] }, options, ct);
    }
    finally
    {
        File.Delete(temp);
    }
}

static List<Binding> ParseBindings(IEnumerable<string> sources)
{
    var bindings = new List<Binding>();
    foreach (var item in sources)
    {
        var split = item.Split('=', 2);
        if (split.Length != 2 || !Snapshots.IsIdentifier(split[0]) || split[1].Length == 0)
            throw new ArgumentException($"Invalid binding '{item}'. Use Table=source; run agent-kql describe for source forms.");
        if (bindings.Count == 8) throw new ArgumentException("At most 8 tables per call.");
        bindings.Add(new Binding(split[0], split[1]));
    }
    return bindings;
}

static string ReadQueryFile(string path)
{
    var info = new FileInfo(path);
    if (!info.Exists || info.Length is 0 or > Worker.MaxQueryChars) throw new ArgumentException("Query file missing or invalid length.");
    return File.ReadAllText(path).TrimStart('\uFEFF');
}

static (string[] Positional, CliOptions Options) ParseOptions(string[] args)
{
    var rest = new List<string>();
    var options = new CliOptions();
    for (var i = 0; i < args.Length; i++)
    {
        if (!args[i].StartsWith("--", StringComparison.Ordinal) || args[i] == "--help") { rest.Add(args[i]); continue; }
        if (args[i] == "--compact") { options = options with { Compact = true }; continue; }
        if (args[i] == "--full") { options = options with { Compact = false }; continue; }
        if (i + 1 >= args.Length) throw new ArgumentException($"Option {args[i]} needs a value.");
        var value = args[++i];
        int Int(int min, int max) => int.TryParse(value, out var n) && n >= min && n <= max ? n : throw new ArgumentException($"{args[i - 1]} must be between {min} and {max}.");
        switch (args[i - 1])
        {
            case "--max-rows": options = options with { MaxRows = Int(1, 10_000) }; break;
            case "--sample": options = options with { SampleRows = Int(1, 3) }; break;
            case "--max-cell": options = options with { MaxCellChars = Int(20, 100_000) }; break;
            case "--timeout": options = options with { TimeoutSeconds = Int(1, WorkerClient.MaxTimeoutSeconds) }; break;
            case "--session": options = options with { Session = value }; break;
            default: throw new ArgumentException($"Unknown option {args[i - 1]}.");
        }
    }
    return (rest.ToArray(), options);
}

static object Describe() => new
{
    usage = "agent-kql run \"<KQL>\" [Table=source ...]: collects sources, runs KQL in an isolated worker, prints JSON {columns, rows, inputs, warnings}. Separate several tabular statements with ';' to get {results:[...]} from one call. Processes and Perf bind automatically; session tables bind by name.",
    autoTables = SourceCatalog.Kinds.Where(k => k.AutoTable != null).ToDictionary(k => k.AutoTable!, k => k.Columns!.Select(c => c.ToString()).ToArray()),
    sources = SourceCatalog.Kinds.Select(k => new { form = k.Form, description = k.Description, columns = k.Columns?.Select(c => c.ToString()).ToArray() }).ToArray(),
    commands = new[]
    {
        "run <KQL> [Table=source ...]",
        "query <query.kql> [Table=source ...]",
        "profile <source | Table=source | session-table>",
        "schema <source | session-table | Table=source ...> [--sample 1..3]   (types; optional file samples and nested JSON paths)",
        "recipes [name]",
        "recipe <name> [param=value ...]",
        "load Table=source [...]   (session tables; live sources are captured once)",
        "tables | drop <Table> | clear",
        "mcp   (Model Context Protocol server over stdio)",
        "demo",
        "describe [snapshot.json]",
        "import <csv|tsv|jsonl|json> <input-file> [schema.json] <snapshot.json>",
        "fetch-local <processes|perf|files> <snapshot.json> [workspace-subdirectory]",
        "fetch-ga4 <property-id> <YYYY-MM-DD> <YYYY-MM-DD> <dimensions-csv-or-> <metrics-csv> <snapshot.json>",
    },
    options = new[] { "--compact (default for queries and recipes); --full for types, source metadata and recipe text", "--max-rows N (default 1000)", "--max-cell N (default 2000 chars)", $"--timeout S (default {WorkerClient.DefaultTimeoutSeconds}, max {WorkerClient.MaxTimeoutSeconds})", "--session NAME (default: $AGENT_KQL_SESSION or 'default')" },
    recipes = Recipes.All.Select(r => r.Name).ToArray(),
    kql = new
    {
        queryOperators = BabyKustoCapabilities.QueryOperators,
        expressionOperators = BabyKustoCapabilities.ExpressionOperators,
        scalarFunctions = BabyKustoCapabilities.ScalarFunctions,
        aggregateFunctions = BabyKustoCapabilities.AggregateFunctions,
        windowFunctions = BabyKustoCapabilities.WindowFunctions,
        notes = new[]
        {
            "Anything not listed fails with an error naming the unsupported construct.",
            "dcount is exact (the accuracy argument is accepted and ignored); percentile is approximate (t-digest).",
            "Keywords used as column names must be bracketed: ['project'], ['missing'], ['count'], ['first'], ['last'].",
            "On Windows PowerShell, put KQL in a single-quoted string ('...' with '' for a literal quote) or in a .kql file passed to 'query'.",
        },
    },
    limits = new { maxInputRowsPerTable = Limits.Default.MaxInputRows, maxInputBytesPerFile = Limits.Default.MaxInputBytes, Limits.Default.MaxOutputRows, maxOutputBytes = Json.MaxOutputBytes },
    semantics = "Read-only. Queries run locally on data collected for the call (or captured in a session), never on live systems. Check 'warnings' before treating a result as complete."
};

void Write(object data)
{
    var bytes = JsonSerializer.SerializeToUtf8Bytes(data, Json.Options);
    if (bytes.Length > Json.MaxOutputBytes) throw new InvalidOperationException("Result is too large.");
    using var stdout = Console.OpenStandardOutput();
    stdout.Write(bytes);
    stdout.WriteByte((byte)'\n');
    if (trace != null) trace.ResponseBytes += bytes.Length + 1;
}

void PrintSnapshot(string path)
{
    using var doc = Snapshots.ReadDocument(path);
    var x = doc.RootElement;
    Write(new { snapshot = path, columns = x.GetProperty("columns"), rowCount = x.GetProperty("rows").GetArrayLength(), metadata = x.TryGetProperty("metadata", out var m) ? m : (JsonElement?)null });
}

internal sealed record CliOptions(int? MaxRows = null, int? MaxCellChars = null, int TimeoutSeconds = WorkerClient.DefaultTimeoutSeconds, string? Session = null, bool Compact = true, int SampleRows = 0);
