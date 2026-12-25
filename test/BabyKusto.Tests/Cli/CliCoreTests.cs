// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using BabyKusto.Cli;
using BabyKusto.Cli.Sources;
using BabyKusto.Core;
using BabyKusto.Core.Evaluation;
using FluentAssertions;
using Xunit;

namespace BabyKusto.Tests.Cli;

// Tests here and in LogSourceTests set the process-wide AGENT_KQL_HOME, so they must not run in parallel.
[Collection("AgentKqlHome")]
public sealed class CliCoreTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("akq-tests-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string Write(string name, string content)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, content);
        return path;
    }

    [Theory]
    [InlineData("perf?seconds=10&interval=2", "perf", "")]
    [InlineData(@"files:src\sub", "files", @"src\sub")]
    [InlineData(@"C:\data\x.csv", "csv", @"C:\data\x.csv")]
    [InlineData(@"jsonl:C:\data\x.txt", "jsonl", @"C:\data\x.txt")]
    [InlineData("eventlog:System?hours=2", "eventlog", "System")]
    public void SourceSpec_ParsesKindsPathsAndOptions(string text, string kind, string path)
    {
        var spec = SourceSpec.Parse(text);
        spec.Kind.Should().Be(kind);
        spec.Path.Should().Be(path);
    }

    [Fact]
    public void SourceSpec_RejectsUnknownExtensionAndBadOptions()
    {
        ((Action)(() => SourceSpec.Parse("data.bin"))).Should().Throw<ArgumentException>();
        ((Action)(() => SourceSpec.Parse("perf?seconds=0").IntOption("seconds", 2, 1, 600))).Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Take_ExactChunkDoesNotPullNextChunk()
    {
        var source = new SourceTable("T", "test", [new("n", "long")],
            _ => Enumerable.Range(0, SourceTable.ChunkSize * 2).Select(i => new object?[] { (long)i }), long.MaxValue);
        var engine = new BabyKustoEngine();
        engine.AddGlobalTable(source);
        var result = Assert.IsType<TabularResult>(engine.Evaluate($"T | take {SourceTable.ChunkSize}"));
        result.Value.GetData().Single().RowCount.Should().Be(SourceTable.ChunkSize);
        source.Stats.RowsRead.Should().Be(SourceTable.ChunkSize);
    }

    [Fact]
    public void Json_StreamsLargeObjectsAndPreservesNestedValuesAfterBufferReuse()
    {
        var text = new string('z', 140000);
        var path = Write("large.json", "\uFEFF[ {\"a\":[\"first\"],\"n\":1}, {\"a\":[\"" + text + "\"],\"n\":2.5}, {\"a\":[],\"n\":null} ] ");
        var table = TabularSource.Open(SourceSpec.Parse(path), "T", long.MaxValue, long.MaxValue);
        var rows = table.Rows().ToArray();
        rows.Length.Should().Be(3);
        ((JsonArray)rows[0][0]!)[0]!.GetValue<string>().Should().Be("first");
        ((JsonArray)rows[1][0]!)[0]!.GetValue<string>().Should().Be(text);
        rows[0][1].Should().Be(1.0);
        rows[2][1].Should().BeNull();
    }

    [Theory]
    [InlineData("[{\"n\":1}")]
    [InlineData("[{\"n\":")]
    [InlineData("[{}] trailing")]
    public void Json_RejectsIncompleteOrTrailingInput(string content)
    {
        var path = Write("broken.json", content);
        Assert.ThrowsAny<JsonException>(() => TabularSource.Open(SourceSpec.Parse(path), "T", long.MaxValue, long.MaxValue));
    }

    [Fact]
    public void JsonLines_SkipsMalformedRecordsAndRetainsNestedValues()
    {
        var path = Write("values.jsonl", "{\"a\":1,\"flag\":true}\n\nnot json\n42\n{\"a\":{\"id\":7},\"flag\":false}\n");
        var table = TabularSource.Open(SourceSpec.Parse(path), "T", long.MaxValue, long.MaxValue);
        var rows = table.Rows().ToArray();
        rows.Length.Should().Be(2);
        ((JsonNode)rows[1][0]!)["id"]!.GetValue<int>().Should().Be(7);
        table.Stats.Metadata["malformedRecords"].Should().Be(2L);
        table.Stats.Metadata["inferredFromRecords"].Should().Be(2L);
    }

    [Fact]
    public void Json_InfersDynamicForNestedValues_AndRenamesHeaders()
    {
        var path = Write("a.json", """[{"id":1,"user name":"ann","tags":["x","y"],"meta":{"k":1}},{"id":2,"user name":"bob","tags":[],"meta":null}]""");
        var table = TabularSource.Open(SourceSpec.Parse(path), "T", long.MaxValue, long.MaxValue);
        table.Columns.Select(c => c.ToString()).Should().Equal("id:long", "user_name:string", "tags:dynamic", "meta:dynamic");
        var rows = table.Rows().ToList();
        rows[0][2].Should().BeAssignableTo<JsonArray>();
        rows[1][3].Should().BeNull();
        table.Stats.Metadata["renamedColumns"].Should().BeEquivalentTo(new Dictionary<string, string> { ["user_name"] = "user name" });
    }

    [Fact]
    public void Csv_SamplingWidensNumbersAndIgnoresEmptyAndMalformedFields()
    {
        var path = Write("types.tsv", "n\tflag\tt\tempty\tmixed\n1\ttrue\t2026-01-01\t\t7\nbad\trow\n2.5\t\t\t\tfalse\n");
        var table = TabularSource.Open(SourceSpec.Parse(path), "T", long.MaxValue, long.MaxValue);
        table.Columns.Select(c => c.type).Should().Equal("real", "bool", "datetime", "string", "string");
        table.Rows().Last().Should().Equal(2.5, null, null, "", "false");
        table.Stats.Metadata["inferredFromRecords"].Should().Be(2L);
    }

    [Fact]
    public void Csv_ValuesNotMatchingSampledType_BecomeNullAndAreReported()
    {
        var lines = Enumerable.Range(1, TabularSource.SampleSize).Select(i => $"{i},a").Append("oops,b");
        var path = Write("b.csv", "n,s\n" + string.Join("\n", lines));
        var table = TabularSource.Open(SourceSpec.Parse(path), "T", long.MaxValue, long.MaxValue);
        table.Columns[0].type.Should().Be("long");
        var rows = table.Rows().ToList();
        rows.Should().HaveCount(TabularSource.SampleSize + 1);
        rows[^1][0].Should().BeNull();
        table.Stats.Metadata["conversionFailures"].Should().Be(1L);
        table.Stats.Warnings.Should().ContainSingle(w => w.Contains("became null"));
    }

    [Fact]
    public void Csv_HandlesQuotingBlankLinesAndMalformedRecords()
    {
        var path = Write("q.csv", "a,b\r\n\"x,1\",\"say \"\"hi\"\"\"\r\n\r\n\"multi\nline\",\r\n\"bad\"tail,z\nlast,\"\"\n\"open,never closed");
        var table = TabularSource.Open(SourceSpec.Parse(path), "T", long.MaxValue, long.MaxValue);
        table.Rows().Select(r => $"{r[0]}|{r[1]}").Should().Equal("x,1|say \"hi\"", "multi\nline|", "last|");
        table.Stats.Metadata["malformedRecords"].Should().Be(2L);
    }

    [Theory]
    [InlineData("2026-01-02", "2026-01-02T00:00:00.0000000Z")]
    [InlineData("2026-01-02 03:04", "2026-01-02T03:04:00.0000000Z")]
    [InlineData("2026-01-02T03:04:05.1234567Z", "2026-01-02T03:04:05.1234567Z")]
    [InlineData("2026-01-02t03:04:05.5+02:00", "2026-01-02T01:04:05.5000000Z")]
    [InlineData("2026-01-02T03:04:05-0130", "2026-01-02T04:34:05.0000000Z")]
    [InlineData("2026-02-30", null)]
    [InlineData("2026-01-02T03:04:05.12345678", null)]
    [InlineData("2026-01-02T24:00", null)]
    [InlineData("2026-01-02T03:04Zx", null)]
    public void DateTimeParser_MatchesIsoSubset(string text, string? expected)
    {
        var parsed = TabularSource.TryParseDateTime(text, out var value);
        if (expected == null) { parsed.Should().BeFalse(); return; }
        parsed.Should().BeTrue();
        value.Kind.Should().Be(DateTimeKind.Utc);
        value.ToString("O").Should().Be(expected);
        TabularSource.IsoDateTime.IsMatch(text).Should().BeTrue();
    }

    [Fact]
    public void Batch_ReadsEachSourceOnce()
    {
        var path = Write("once.csv", "n\n1\n2\n3\n");
        var reads = 0;
        var columns = new[] { new ColumnDef("n", "long") };
        var table = new SourceTable("T", path, columns, _ => { reads++; return File.ReadLines(path).Skip(1).Select(l => new object?[] { long.Parse(l) }); }, long.MaxValue);
        table.Rows().Count().Should().Be(3);
        table.Rows().Count().Should().Be(3);
        reads.Should().Be(1);
        table.Stats.EndOfInput.Should().BeTrue();
    }

    [Fact]
    public void RowLimit_IsReportedAsTruncation()
    {
        var path = Write("c.csv", "n\n1\n2\n3\n");
        var table = TabularSource.Open(SourceSpec.Parse(path), "T", maxRows: 2, maxBytes: long.MaxValue);
        table.Rows().Count().Should().Be(2);
        table.Stats.EndOfInput.Should().BeFalse();
        table.Stats.TruncatedReason.Should().Contain("row limit");
    }

    [Fact]
    public void Files_ReportsExcludedEntries_AndOptInIncludesHidden()
    {
        var root = Path.Combine(Directory.GetCurrentDirectory(), "akq-files-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(Path.Combine(root, ".store"));
            File.WriteAllText(Path.Combine(root, ".store", "a.dll"), "x");
            File.WriteAllText(Path.Combine(root, "b.cs"), "x");
            File.WriteAllText(Path.Combine(root, "secrets.json"), "x");
            var relative = Path.GetRelativePath(Directory.GetCurrentDirectory(), root);

            var table = LocalSources.Open(SourceSpec.Parse("files:" + relative), "F", long.MaxValue, CancellationToken.None);
            table.Rows().Select(r => (string)r[0]!).Should().Equal("b.cs");
            table.Stats.Warnings.Should().Contain(w => w.Contains("includeHidden")).And.Contain(w => w.Contains("sensitive"));

            var all = LocalSources.Open(SourceSpec.Parse($"files:{relative}?includeHidden=true"), "F", long.MaxValue, CancellationToken.None);
            all.Rows().Select(r => (string)r[0]!).Should().BeEquivalentTo("b.cs", Path.Combine(".store", "a.dll"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Profile_ReportsColumnStatsAndJsonKeys()
    {
        var path = Write("p.jsonl", "{\"level\":\"info\",\"ctx\":{\"a\":1}}\n{\"level\":\"error\",\"ctx\":{\"a\":2,\"b\":3}}\n{\"level\":\"info\",\"ctx\":null}\n");
        var table = TabularSource.Open(SourceSpec.Parse(path), "T", long.MaxValue, long.MaxValue);
        var profile = JsonSerializer.SerializeToElement(Profiler.Profile(table, 2000), Json.Options);
        profile.GetProperty("rows").GetInt64().Should().Be(3);
        var level = profile.GetProperty("columns")[0];
        level.GetProperty("distinct").GetInt32().Should().Be(2);
        level.GetProperty("topValues")[0].GetProperty("value").GetString().Should().Be("info");
        var ctx = profile.GetProperty("columns")[1];
        ctx.GetProperty("nulls").GetInt64().Should().Be(1);
        ctx.GetProperty("topKeys").GetProperty("a").GetInt64().Should().Be(2);
    }

    [Fact]
    public async Task Schema_SamplesDuringInferenceWithoutScanningRemainingRecords()
    {
        var csv = Write("quoted.csv", "a,b\n\"x,y\",1\nz,2\nw,3\n");
        var data = Write("nested.jsonl", "{\"items\":[{\"qty\":4},{\"qty\":8}]}\n" +
            string.Concat(Enumerable.Repeat("{\"active\":true}\n", 999)) + "{\"bad\":");
        var request = new WorkerRequest { Op = "schema", SampleRows = 2, Bindings = [new Binding("C", csv), new Binding("J", data)] };
        var result = await Worker.RespondAsync(request, default);
        result.ExitCode.Should().Be(0);
        var json = JsonNode.Parse(result.Stdout)!;
        json["C"]!["sample"]!.AsArray().Count.Should().Be(2);
        json["C"]!["sample"]![0]![0]!.GetValue<string>().Should().Be("x,y");
        json["J"]!["nested"]!["items[].qty"]!.GetValue<string>().Should().Be("number");
        json["J"]!["sample"]![0]![0]![0]!["qty"]!.GetValue<int>().Should().Be(4);
        json["J"]!["sample"]![0]![1].Should().BeNull();
        json["J"]!["sampleTruncated"]!.GetValue<bool>().Should().BeTrue();
    }

    [Fact]
    public async Task Schema_ReturnsOnlyBoundColumnNamesAndTypesWithoutScanningPastSample()
    {
        var csv = Write("columns.csv", "status\n200\n");
        var jsonl = Write("columns.jsonl", string.Concat(Enumerable.Repeat("{\"service\":\"payments\"}\n", 1000)) + "invalid\n");
        var request = new WorkerRequest { Op = "schema", Bindings = [new Binding("R", csv), new Binding("D", jsonl)] };
        var json = JsonSerializer.SerializeToElement(await Worker.ExecuteAsync(request, CancellationToken.None), Json.Options);
        json.GetProperty("R").EnumerateArray().Select(c => c.GetString()).Should().Equal("status:long");
        json.GetProperty("D").EnumerateArray().Select(c => c.GetString()).Should().Equal("service:string");
        json.EnumerateObject().Should().HaveCount(2);
    }

    [Fact]
    public async Task HttpRecipes_FilterDroppedRequestsAndKeepUnmatchedVersionsAndHours()
    {
        var requests = Write("http.csv", """
            timestamp,status,endpoint,userId,service,version,latencyMs
            2026-01-01T00:00:00Z,599,/a,u,Api,v2,50
            2026-01-01T00:10:00Z,200,/a,u,api,v1,20
            2026-01-01T00:20:00Z,,/a,z,api,v2,15
            2026-01-01T01:00:00Z,500,/b,u,API,v2,10
            """);
        var args = new Dictionary<string, string> { ["requests"] = requests, ["minRequests"] = "2" };
        var http = JsonSerializer.SerializeToElement(await Worker.ExecuteAsync(Recipes.Expand("http-requests", args), default), Json.Options).GetProperty("results");
        http[0].GetProperty("rows")[0][0].GetInt64().Should().Be(3);
        http[1].GetProperty("rows").GetArrayLength().Should().Be(1);
        http[1].GetProperty("rows")[0][3].GetDouble().Should().Be(50);
        http[3].GetProperty("rows")[0][0].GetInt64().Should().Be(1);

        args.Remove("minRequests");
        args["deploys"] = Write("deploys.csv", "service,version,author\nApi,v1,Ada\n");
        args["path"] = Write("app.log", "2026-01-01T00:00:00Z ERROR System.TimeoutException: expired\n");
        var triage = JsonSerializer.SerializeToElement(await Worker.ExecuteAsync(Recipes.Expand("service-triage", args), default), Json.Options).GetProperty("results");
        triage[2].GetProperty("rows")[0][1].GetString().Should().Be("v2");
        triage[2].GetProperty("rows")[1][2].GetString().Should().Be("Ada");
        triage[3].GetProperty("rows")[0][1].GetDouble().Should().Be(20);
        triage[4].GetProperty("rows")[0][0].GetString().Should().Be("System.TimeoutException");
        triage[5].GetProperty("rows").EnumerateArray().Select(r => r[2].GetInt64()).Should().BeEquivalentTo(new long[] { 0, 1 });
    }

    [Fact]
    public async Task GitHistory_CountsCommitsOnceButSumsAllFileChanges()
    {
        var csv = Write("changes.csv", "commit,author,file,added,isMerge\na,Lee,x,3,false\na,Lee,y,4,false\nb,Kim,x,5,false\nc,Kim,,100,true\n");
        var request = Recipes.Expand("git-history", new Dictionary<string, string> { ["branch"] = "main", ["since"] = "2026-01-01" });
        request.Bindings = [new Binding("Git", csv)];
        var json = JsonSerializer.SerializeToElement(await Worker.ExecuteAsync(request, CancellationToken.None), Json.Options);
        var results = json.GetProperty("results");
        results[0].GetProperty("rows")[0][0].GetInt64().Should().Be(2);
        results[1].GetProperty("rows").EnumerateArray().Should().OnlyContain(row => row[1].GetInt64() == 1);
        results[2].GetProperty("rows")[0][1].GetInt64().Should().Be(2);
        results[3].GetProperty("rows")[0][1].GetInt64().Should().Be(7);
    }

    [Fact]
    public async Task Compact_StillReportsRowAndCellTruncationAndInputCoverage()
    {
        var csv = Write("compact.csv", "s\nabcdefghijklmnopqrstuvwxyz\nsecond\n");
        var request = new WorkerRequest { Query = "T; T | count", Bindings = [new Binding("T", csv)], Compact = true, MaxRows = 1, MaxCellChars = 20 };
        var result = await Worker.RespondAsync(request, default);
        result.ExitCode.Should().Be(0);
        var json = JsonNode.Parse(result.Stdout)!;
        json["results"]![0]!["columns"]![0]!.GetValue<string>().Should().Be("s");
        json["results"]![0]!["truncated"]!.GetValue<bool>().Should().BeTrue();
        json["results"]![1]!["rows"]![0]![0]!.GetValue<int>().Should().Be(2);
        json["warnings"]!.AsArray().Should().HaveCount(2);
        json["inputs"]!["T"]!["readToEnd"]!.GetValue<bool>().Should().BeTrue();
        result.Stdout.Should().NotContain("compact.csv").And.NotContain("rowCount");
    }

    [Fact]
    public async Task Query_Batch_ReturnsOneResultPerStatement()
    {
        var csv = Write("batch.csv", "s,n\na,1\nb,2\n");
        var request = new WorkerRequest { Query = "let big = T | where n > 1; T | count; big | project s", Bindings = [new Binding("T", csv)], Session = "b-" + Guid.NewGuid().ToString("N") };
        var json = JsonSerializer.SerializeToElement(await Worker.ExecuteAsync(request, CancellationToken.None), Json.Options);
        var results = json.GetProperty("results");
        results.GetArrayLength().Should().Be(2);
        results[0].GetProperty("rows")[0][0].GetInt64().Should().Be(2);
        results[1].GetProperty("rows")[0][0].GetString().Should().Be("b");
        json.GetProperty("inputs").TryGetProperty("T", out _).Should().BeTrue();
    }

    [Fact]
    public async Task Query_SuggestsExecutableUnambiguousCorrectionsWithoutChangingLiterals()
    {
        var csv = Write("hints.csv", "endpoint,cat,cut\nabc,1,2\n");
        var request = new WorkerRequest { Bindings = [new Binding("T", csv)] };
        foreach (var (bad, good) in new[]
        {
            ("T | project endpiont", "T | project endpoint"),
            ("T | where ENDPOINT == 'ENDPOINT'", "T | where endpoint == 'ENDPOINT'"),
            ("T | project x=lower(endpoint)", "T | project x=tolower(endpoint)"),
        })
        {
            request.Query = bad;
            var failure = await Worker.RespondAsync(request, default);
            failure.ExitCode.Should().NotBe(0);
            request.Query = JsonNode.Parse(failure.Stderr)!["suggestedQuery"]!.GetValue<string>();
            request.Query.Should().Be(good);
            (await Worker.RespondAsync(request, default)).ExitCode.Should().Be(0);
        }
        request.Query = "T | project cot";
        var ambiguous = await Worker.RespondAsync(request, default);
        ambiguous.ExitCode.Should().NotBe(0);
        ambiguous.Stderr.Should().NotContain("suggestedQuery");
    }

    [Fact]
    public async Task Query_UnsupportedConstruct_IsNamedInTheError()
    {
        var csv = Write("u.csv", "s\na-b\n");
        var request = new WorkerRequest { Query = "T | parse s with x '-' y", Bindings = [new Binding("T", csv)], Session = "u-" + Guid.NewGuid().ToString("N") };
        var ex = (await ((Func<Task>)(() => Worker.ExecuteAsync(request, CancellationToken.None))).Should().ThrowAsync<ToolException>()).Which;
        ex.Message.Should().Contain("the 'parse' operator").And.Contain("extract(");
        JsonSerializer.SerializeToElement(ex.Details, Json.Options).GetProperty("at").GetString().Should().Be("parse s with x '-' y");
    }

    [Fact]
    public async Task Session_MaterializesLiveSources_AndReplaysWarnings()
    {
        var previous = Environment.GetEnvironmentVariable("AGENT_KQL_HOME");
        Environment.SetEnvironmentVariable("AGENT_KQL_HOME", Path.Combine(_dir, "home"));
        try
        {
            var session = Session.Open("t1");
            await session.LoadAsync("Procs", "processes", Limits.Default, CancellationToken.None);
            var csv = Write("d.csv", "n\n1\n");
            await session.LoadAsync("Nums", csv, Limits.Default, CancellationToken.None);

            var reopened = Session.Open("t1");
            reopened.Tables["Procs"].Kind.Should().Be("snapshot");
            reopened.Tables["Nums"].Kind.Should().Be("reference");
            reopened.Tables["Nums"].Source.Should().Be("csv:" + csv);

            var procs = reopened.OpenTable("Procs", Limits.Default, CancellationToken.None);
            procs.Rows().Count().Should().Be((int)reopened.Tables["Procs"].Rows!.Value);
            procs.Stats.Warnings.Should().BeEquivalentTo(reopened.Tables["Procs"].Warnings ?? []);

            reopened.Clear().Should().Be(2);
            Session.Open("t1").Tables.Should().BeEmpty();
        }
        finally
        {
            Environment.SetEnvironmentVariable("AGENT_KQL_HOME", previous);
        }
    }

    [Fact]
    public void FileCache_RoundTripsTypedColumns_AndInvalidatesOnChange()
    {
        var previous = Environment.GetEnvironmentVariable("AGENT_KQL_HOME");
        Environment.SetEnvironmentVariable("AGENT_KQL_HOME", Path.Combine(_dir, "home"));
        try
        {
            var lines = Enumerable.Range(0, 40_000).Select(i =>
                $"2026-01-02T03:04:{i % 60:00}.{i % 1000:000}Z,{(i % 7 == 0 ? "" : i.ToString())},{i * 0.5},{(i % 3 == 0 ? "" : i % 2 == 0 ? "true" : "false")},\"name {i % 50}, x{(i % 1000 == 0 ? new string('y', 200) : "")}\"");
            var path = Write("big.csv", "t,n,r,b,s\n" + string.Join("\n", lines));
            new FileInfo(path).Length.Should().BeGreaterThan(FileCache.MinFileBytes);

            TabularSource.Open(SourceSpec.Parse(path), "T", long.MaxValue, long.MaxValue).Rows().Take(5).Count().Should().Be(5);
            var parsed = TabularSource.Open(SourceSpec.Parse(path), "T", long.MaxValue, long.MaxValue);
            var first = parsed.Rows().ToList();
            parsed.Stats.Metadata.Should().NotContainKey("readFromCache", "an abandoned read must not commit a cache entry");

            var cached = TabularSource.Open(SourceSpec.Parse(path), "T", long.MaxValue, long.MaxValue);
            var second = cached.Rows().ToList();
            cached.Stats.Metadata["readFromCache"].Should().Be(true);
            cached.Stats.EndOfInput.Should().BeTrue();
            second.Should().BeEquivalentTo(first, o => o.WithStrictOrdering());
            ((DateTime)second[1][0]!).Kind.Should().Be(DateTimeKind.Utc);

            File.AppendAllText(path, "\n2026-01-03T00:00:00Z,1,1,true,new");
            var changed = TabularSource.Open(SourceSpec.Parse(path), "T", long.MaxValue, long.MaxValue);
            changed.Rows().Count().Should().Be(first.Count + 1);
            changed.Stats.Metadata.Should().NotContainKey("readFromCache");
        }
        finally
        {
            Environment.SetEnvironmentVariable("AGENT_KQL_HOME", previous);
        }
    }

    [Fact]
    public async Task Mcp_HandlesHandshakeToolListAndErrors()
    {
        var server = new McpServer(TextWriter.Null);
        var init = JsonNode.Parse((await server.HandleAsync("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2024-11-05"}}""", CancellationToken.None))!)!;
        init["result"]!["protocolVersion"]!.GetValue<string>().Should().Be("2024-11-05");

        (await server.HandleAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""", CancellationToken.None)).Should().BeNull();

        var tools = JsonNode.Parse((await server.HandleAsync("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}""", CancellationToken.None))!)!;
        tools["result"]!["tools"]!.AsArray().Select(t => t!["name"]!.GetValue<string>())
            .Should().Equal("kql_query", "kql_profile", "kql_load", "kql_tables", "kql_drop", "kql_recipe");

        var badRecipe = JsonNode.Parse((await server.HandleAsync("""{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"kql_recipe","arguments":{"name":"nope"}}}""", CancellationToken.None))!)!;
        badRecipe["result"]!["isError"]!.GetValue<bool>().Should().BeTrue();

        var unknown = JsonNode.Parse((await server.HandleAsync("""{"jsonrpc":"2.0","id":4,"method":"bogus"}""", CancellationToken.None))!)!;
        unknown["error"]!["code"]!.GetValue<int>().Should().Be(-32601);
    }
}
