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
try
{
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; deadline.Cancel(); };
    switch (args)
    {
        case ["describe"] or ["--help"]:
            Write(new {
                commands = new[] {
                    "demo",
                    "describe",
                    "describe <snapshot.json>",
                    "import <csv|tsv|jsonl|json> <input-file> <schema.json> <snapshot.json>",
                    "fetch-local <processes|perf|files> <snapshot.json> [workspace-subdirectory]",
                    "fetch-ga4 <property-id> <YYYY-MM-DD> <YYYY-MM-DD> <dimensions-csv-or-> <metrics-csv> <snapshot.json>",
                    "query <query.kql> <TableName=snapshot.json> [OtherTable=snapshot.json...]"
                },
                semantics = "Query executes KQL locally on explicitly bound snapshots, never on the live source.",
                maxInputRowsPerTable = maxRows, maxOutputRows
            });
            break;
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
            Evaluate(file, bindings);
            break;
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
void Evaluate(string path, string[] bindings)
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
    foreach (var binding in bindings)
    {
        var split = binding.Split('=', 2);
        if (split.Length != 2 || !IsIdentifier(split[0]) || !names.Add(split[0]))
            throw new ArgumentException("Use unique explicit TableName=snapshot.json bindings.");
        using var doc = ReadDoc(split[1]);
        var x = doc.RootElement;
        engine.AddGlobalTable(ToTable(split[0], x));
        inputs.Add(split[0], new { rows = x.GetProperty("rows").GetArrayLength(), metadata = Metadata(x)?.Clone() });
    }

    var (columns, rows, truncated) = RunQuery(engine, query);
    Write(new { columns, rows, truncated, inputs });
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
