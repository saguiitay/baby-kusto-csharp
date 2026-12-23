// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using BabyKusto.Cli.Sources;
using FluentAssertions;
using Xunit;

namespace BabyKusto.Tests.Cli;

public sealed class LogSourceTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("agent-kql-logs-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string Write(string name, string content)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, content);
        return path;
    }

    private static object?[][] Rows(SourceTable table) => table.Rows().ToArray();

    private static SourceTable Log(string path, long maxBytes = long.MaxValue) =>
        LogSource.Open(SourceSpec.Parse("log:" + path), "Logs", long.MaxValue, maxBytes, CancellationToken.None);

    private static SourceTable Build(string path, long maxBytes = long.MaxValue) =>
        BuildLogSource.Open(SourceSpec.Parse("build:" + path), "Build", long.MaxValue, maxBytes, CancellationToken.None);

    [Fact]
    public void TextLog_JoinsStackTraceLinesIntoPreviousEntry()
    {
        var path = Write("app.log",
            "2026-12-23 10:00:00,123 INFO Started\n" +
            "2026-12-23T10:00:05.5Z [ERROR] Failed to connect\n" +
            "System.TimeoutException: timed out\n" +
            "   at Foo.Bar() in C:\\src\\Foo.cs:line 12\n" +
            "[2026-12-23 10:01:00] WARN Disk full\n");

        var rows = Rows(Log(path));

        rows.Should().HaveCount(3);
        rows[0].Should().Equal("app.log", 1L, new DateTime(2026, 12, 23, 10, 0, 0, 123, DateTimeKind.Utc), "info", "Started", "Started", null);
        rows[1][1].Should().Be(2L);
        rows[1][2].Should().Be(new DateTime(2026, 12, 23, 10, 0, 5, 500, DateTimeKind.Utc));
        rows[1][3].Should().Be("error");
        rows[1][4].Should().Be("Failed to connect\nSystem.TimeoutException: timed out\n   at Foo.Bar() in C:\\src\\Foo.cs:line 12");
        rows[1][5].Should().Be("Failed to connect");
        rows[2][1].Should().Be(5L);
        rows[2][3].Should().Be("warning");
    }

    [Theory]
    [InlineData("2026-12-23 10:00:00 VERBOSE x", "trace")]
    [InlineData("2026-12-23 10:00:00 dbg x", "debug")]
    [InlineData("2026-12-23 10:00:00 Information x", "info")]
    [InlineData("2026-12-23 10:00:00 [Warning] x", "warning")]
    [InlineData("2026-12-23 10:00:00 fail: x", "error")]
    [InlineData("2026-12-23 10:00:00 level=err x", "error")]
    [InlineData("2026-12-23 10:00:00 [thread-1] CRIT x", "critical")]
    [InlineData("2026-12-23 10:00:00 FATAL x", "critical")]
    [InlineData("2026-12-23 10:00:00 Connection error x", "")]
    public void TextLog_NormalizesLevel(string line, string level)
    {
        var row = Rows(Log(Write("l.log", line + "\n"))).Single();
        row[3].Should().Be(level);
        if (level.Length > 0) row[4].Should().Be("x");
    }

    [Fact]
    public void TextLog_ConvertsOffsetsToUtc()
    {
        var row = Rows(Log(Write("l.log", "2026-12-23T10:00:00+02:00 info x\n"))).Single();
        row[2].Should().Be(new DateTime(2026, 12, 23, 8, 0, 0, DateTimeKind.Utc));
    }

    [Fact]
    public void JsonLog_ReadsWellKnownFieldsAndKeepsProps()
    {
        var path = Write("j.log",
            "{\"@t\":\"2026-12-23T09:59:00Z\",\"@mt\":\"Request {Path} failed\",\"Path\":\"/api/x\",\"@l\":\"Error\",\"@x\":\"System.Exception: boom\"}\n" +
            "   at X.Y()\n" +
            "{\"timestamp\":\"2026-12-23T10:04:00Z\",\"level\":\"warning\",\"msg\":\"slow request 1234 ms\"}\n");

        var rows = Rows(Log(path));

        rows.Should().HaveCount(2);
        rows[0][2].Should().Be(new DateTime(2026, 12, 23, 9, 59, 0, DateTimeKind.Utc));
        rows[0][3].Should().Be("error");
        rows[0][4].Should().Be("Request /api/x failed\nSystem.Exception: boom\n   at X.Y()");
        rows[0][5].Should().Be("Request {Path} failed");
        ((JsonNode)rows[0][6]!)["Path"]!.GetValue<string>().Should().Be("/api/x");
        rows[1][3].Should().Be("warning");
        rows[1][4].Should().Be("slow request 1234 ms");
        rows[1][5].Should().Be("slow request <n> ms");
    }

    [Fact]
    public void Pattern_ReplacesVariableParts()
    {
        LogSource.Pattern("Request 1f2e3d4c-aaaa-bbbb-cccc-0123456789ab from 'bob' at 2026-12-23T10:00:00Z took 12.5 ms, code 0x8007000E sha 3fa9c0de12\nsecond line")
            .Should().Be("Request <guid> from <str> at <ts> took <n> ms, code <hex> sha <hex>");
        LogSource.Pattern("Can't open \"C:\\x.txt\" for user42 (CS0168)").Should().Be("Can't open <str> for user42 (CS0168)");
        LogSource.Pattern(new string('a', 500)).Should().HaveLength(LogSource.MaxPatternChars);
    }

    [Fact]
    public void TextLog_WithoutTimestamps_SplitsOnNonContinuationLines()
    {
        var rows = Rows(Log(Write("c.log", "info: Started\n      details\nfail: Broke\n")));
        rows.Should().HaveCount(2);
        rows[0][4].Should().Be("Started\n      details");
        rows[1][3].Should().Be("error");
        rows[1][2].Should().BeNull();
    }

    [Fact]
    public void TextLog_StopsAtByteLimitAndReportsIt()
    {
        var sb = new StringBuilder();
        for (var i = 0; i < 1000; i++) sb.Append("2026-12-23 10:00:00 INFO entry ").Append(i).Append('\n');
        var table = Log(Write("big.log", sb.ToString()), maxBytes: 10_000);

        var rows = Rows(table);

        rows.Length.Should().BeInRange(250, 350);
        table.Stats.TruncatedReason.Should().Contain("byte limit");
        table.Stats.EndOfInput.Should().BeFalse();
    }

    [Fact]
    public void LongMessages_AreCappedAndCounted()
    {
        var table = Log(Write("long.log", "2026-12-23 10:00:00 ERROR " + new string('x', LogSource.MaxMessageChars + 10) + "\n"));
        var row = Rows(table).Single();
        ((string)row[4]!).Length.Should().Be(LogSource.MaxMessageChars);
        table.Stats.Metadata["truncatedMessages"].Should().Be(1L);
    }

    [Fact]
    public void Directory_ReadsFilesInOrderAndSkipsBinary()
    {
        Write("b.log", "2026-12-23 10:00:00 INFO second\n");
        Write("a.log", "2026-12-23 10:00:00 INFO first\n");
        File.WriteAllBytes(Path.Combine(_dir, "c.bin"), [1, 0, 2, 0, 3]);
        var table = Log(_dir);

        var rows = Rows(table);

        rows.Select(r => r[0]).Should().Equal("a.log", "b.log");
        table.Stats.Warnings.Should().ContainSingle(w => w.Contains("c.bin"));
    }

    [Fact]
    public void BuildOutput_ParsesVariantsAndDeduplicates()
    {
        var path = Write("build.txt",
            "  Determining projects to restore...\n" +
            "C:\\src\\Foo.cs(12,34): warning CS0168: The variable 'x' is declared but never used [C:\\src\\Foo.csproj::TargetFramework=net8.0]\n" +
            "1>C:\\src\\Foo.cs(20): error CS1002: ; expected [C:\\src\\Foo.csproj]\n" +
            "C:\\src\\Bar.cs(1,2,1,9): warning CA1822: Member 'Baz' does not access instance data [C:\\src\\Bar.csproj]\n" +
            "CSC : error CS5001: Program does not contain a static 'Main' method [C:\\src\\App.csproj]\n" +
            "MSBUILD : error MSB1009: Project file does not exist.\n" +
            "C:\\src\\App.csproj : warning NU1603: App depends on Foo (>= 1.0.0) but Foo 1.0.0 was not found.\n" +
            "error: pathspec 'x' did not match\n" +
            "Build FAILED.\n" +
            "C:\\src\\Foo.cs(12,34): warning CS0168: The variable 'x' is declared but never used [C:\\src\\Foo.csproj::TargetFramework=net8.0]\n" +
            "    2 Warning(s)\n    3 Error(s)\n");
        var table = Build(path);

        var rows = Rows(table);

        rows.Should().HaveCount(6);
        rows[0].Should().Equal("C:\\src\\Foo.csproj", "C:\\src\\Foo.cs", 12L, 34L, "warning", "CS0168", "The variable 'x' is declared but never used");
        rows[1].Should().Equal("C:\\src\\Foo.csproj", "C:\\src\\Foo.cs", 20L, null, "error", "CS1002", "; expected");
        rows[2].Should().Equal("C:\\src\\Bar.csproj", "C:\\src\\Bar.cs", 1L, 2L, "warning", "CA1822", "Member 'Baz' does not access instance data");
        rows[3].Should().Equal("C:\\src\\App.csproj", "", null, null, "error", "CS5001", "Program does not contain a static 'Main' method");
        rows[4].Should().Equal("", "", null, null, "error", "MSB1009", "Project file does not exist.");
        rows[5].Should().Equal("C:\\src\\App.csproj", "C:\\src\\App.csproj", null, null, "warning", "NU1603", "App depends on Foo (>= 1.0.0) but Foo 1.0.0 was not found.");
        table.Stats.Metadata["duplicatesRemoved"].Should().Be(1L);
    }
}
