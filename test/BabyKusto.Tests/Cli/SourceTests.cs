// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using BabyKusto.Cli.Sources;
using FluentAssertions;
using Xunit;

namespace BabyKusto.Tests.Cli;

public class SourceTests : IDisposable
{
    private readonly string _dir = Path.Combine(AppContext.BaseDirectory, "source-tests", Guid.NewGuid().ToString("N"));

    public SourceTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try
        {
            foreach (var f in Directory.EnumerateFiles(_dir, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private const string Trx = """
        <?xml version="1.0" encoding="utf-8"?>
        <TestRun id="1" xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
          <Results>
            <UnitTestResult testId="t1" testName="Ns.Calc.Adds" outcome="Passed" duration="00:00:01.2500000" startTime="2026-01-02T03:04:05.000+02:00" />
            <UnitTestResult testId="t2" testName="Divides" outcome="Failed" duration="00:00:00.0100000">
              <Output><ErrorInfo><Message>Expected 2 but was 3</Message><StackTrace>at Ns.Calc.Divides()</StackTrace></ErrorInfo></Output>
            </UnitTestResult>
            <UnitTestResult testId="t3" testName="Ignored" outcome="NotExecuted" />
            <UnitTestResult testId="t4" testName="Rows" outcome="Failed" duration="00:00:00.2000000">
              <InnerResults>
                <UnitTestResult testId="t4" testName="Rows (1)" outcome="Passed" duration="00:00:00.1000000" />
                <UnitTestResult testId="t4" testName="Rows (2)" outcome="Timeout" duration="00:00:00.1000000" />
              </InnerResults>
            </UnitTestResult>
            <UnitTestResult testId="t5" testName="Odd" outcome="Inconclusive" />
          </Results>
          <TestDefinitions>
            <UnitTest id="t1"><TestMethod className="Ns.Calc, Calc.Tests, Version=1.0.0.0" name="Adds" /></UnitTest>
            <UnitTest id="t2"><TestMethod className="Ns.Calc" name="Divides" /></UnitTest>
            <UnitTest id="t3"><TestMethod className="Ns.Calc" name="Ignored" /></UnitTest>
            <UnitTest id="t4"><TestMethod className="Ns.Data" name="Rows" /></UnitTest>
          </TestDefinitions>
        </TestRun>
        """;

    private const string JUnit = """
        <?xml version="1.0" encoding="UTF-8"?>
        <testsuites>
          <testsuite name="Suite" timestamp="2026-01-02T03:04:05">
            <testcase classname="pkg.Calc" name="Adds" time="0.25"/>
            <testcase classname="pkg.Calc" name="Divides" time="1.5"><failure message="boom">trace line 1
        trace line 2</failure></testcase>
            <testcase name="NoClass" time="0"><error>first line
        second</error></testcase>
            <testcase classname="pkg.Calc" name="Later"><skipped message="not now"/></testcase>
          </testsuite>
        </testsuites>
        """;

    private static List<object?[]> Read(SourceTable table) => table.Rows().ToList();

    private List<object?[]> ReadTests(string path) =>
        Read(TestResultsSource.Open(SourceSpec.Parse("tests:" + path), "T", long.MaxValue, long.MaxValue, default));

    [Fact]
    public void Tests_ParsesTrx()
    {
        var file = Path.Combine(_dir, "run.trx");
        File.WriteAllText(file, Trx);
        var rows = ReadTests(file).ToDictionary(r => (string)r[3]!);

        rows.Keys.Should().BeEquivalentTo("Ns.Calc.Adds", "Ns.Calc.Divides", "Ns.Calc.Ignored", "Ns.Data.Rows (1)", "Ns.Data.Rows (2)", "Odd");
        rows["Ns.Calc.Adds"].Should().Equal("run.trx", "Ns.Calc", "Adds", "Ns.Calc.Adds", "passed", 1250.0, new DateTime(2026, 1, 2, 1, 4, 5, DateTimeKind.Utc), "", "");
        ((DateTime)rows["Ns.Calc.Adds"][6]!).Kind.Should().Be(DateTimeKind.Utc);
        rows["Ns.Calc.Divides"][4].Should().Be("failed");
        rows["Ns.Calc.Divides"][7].Should().Be("Expected 2 but was 3");
        rows["Ns.Calc.Divides"][8].Should().Be("at Ns.Calc.Divides()");
        rows["Ns.Calc.Ignored"][4].Should().Be("skipped");
        rows["Ns.Calc.Ignored"][5].Should().BeNull();
        rows["Ns.Data.Rows (1)"][4].Should().Be("passed");
        rows["Ns.Data.Rows (2)"][4].Should().Be("failed");
        rows["Odd"][4].Should().Be("other");
    }

    [Fact]
    public void Tests_ParsesJUnit()
    {
        var file = Path.Combine(_dir, "junit.xml");
        File.WriteAllText(file, JUnit);
        var rows = ReadTests(file).ToDictionary(r => (string)r[2]!);

        var suiteTime = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        rows["Adds"].Should().Equal("junit.xml", "pkg.Calc", "Adds", "pkg.Calc.Adds", "passed", 250.0, suiteTime, "", "");
        rows["Divides"][4].Should().Be("failed");
        rows["Divides"][7].Should().Be("boom");
        ((string)rows["Divides"][8]!).Should().StartWith("trace line 1").And.Contain("trace line 2");
        rows["NoClass"][1].Should().Be("Suite");
        rows["NoClass"][3].Should().Be("Suite.NoClass");
        rows["NoClass"][7].Should().Be("first line");
        rows["Later"][4].Should().Be("skipped");
        rows["Later"][5].Should().BeNull();
        rows["Later"][7].Should().Be("not now");
    }

    [Fact]
    public void Tests_DirectorySkipsOtherXml()
    {
        File.WriteAllText(Path.Combine(_dir, "a.trx"), Trx);
        File.WriteAllText(Path.Combine(_dir, "b.xml"), "<testsuite name=\"S\"><testcase classname=\"C\" name=\"T\" time=\"1\"/></testsuite>");
        File.WriteAllText(Path.Combine(_dir, "project.xml"), "<Project/>");
        File.WriteAllText(Path.Combine(_dir, "notes.txt"), "hi");
        var table = TestResultsSource.Open(SourceSpec.Parse("tests:" + _dir), "T", long.MaxValue, long.MaxValue, default);

        var rows = Read(table);
        rows.Select(r => (string)r[0]!).Distinct().Should().BeEquivalentTo("a.trx", "b.xml");
        rows.Should().Contain(r => (string)r[3]! == "C.T" && (double?)r[5] == 1000.0);
        table.Stats.Metadata["skippedFiles"].Should().Be(1L);
        table.Stats.Warnings.Should().ContainSingle();
    }

    [Fact]
    public void Tests_RejectsNonTestFile()
    {
        var file = Path.Combine(_dir, "project.xml");
        File.WriteAllText(file, "<Project/>");
        var act = () => TestResultsSource.Open(SourceSpec.Parse("tests:" + file), "T", long.MaxValue, long.MaxValue, default);
        act.Should().Throw<ArgumentException>();
    }

    [Theory]
    [InlineData("a.txt", "a.txt")]
    [InlineData("old.txt => new.txt", "new.txt")]
    [InlineData("src/{old => new}/file.cs", "src/new/file.cs")]
    [InlineData("src/{ => sub}/file.cs", "src/sub/file.cs")]
    [InlineData("src/{sub => }/file.cs", "src/file.cs")]
    [InlineData("\"tab\\there.txt\"", "tab\there.txt")]
    public void Git_ResolvesRenamedPaths(string numstatPath, string expected) =>
        GitSource.NewPath(numstatPath).Should().Be(expected);

    private string? Git(params string[] args)
    {
        var psi = new ProcessStartInfo("git") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, WorkingDirectory = _dir };
        foreach (var a in args) psi.ArgumentList.Add(a);
        try
        {
            using var p = Process.Start(psi)!;
            var output = p.StandardOutput.ReadToEnd();
            p.StandardError.ReadToEnd();
            p.WaitForExit();
            if (p.ExitCode != 0) throw new InvalidOperationException($"git {string.Join(' ', args)} failed");
            return output;
        }
        catch (Win32Exception)
        {
            return null;
        }
    }

    [Fact]
    public void Git_ReadsCommitsFilesRenamesAndBinary()
    {
        if (Git("init", "-q") == null) return; // git not installed
        Git("config", "user.name", "Test Author");
        Git("config", "user.email", "test@example.com");
        Git("config", "commit.gpgsign", "false");
        File.WriteAllText(Path.Combine(_dir, "a.txt"), "1\n2\n3\n4\n5\n6\n7\n8\n");
        File.WriteAllBytes(Path.Combine(_dir, "img.bin"), [0, 1, 2, 0, 255, 0]);
        Git("add", ".");
        Git("commit", "-q", "--date=2001-01-01T00:00:00Z", "-m", "first");
        Git("branch", "initial");
        Directory.CreateDirectory(Path.Combine(_dir, "sub"));
        Git("mv", "a.txt", "sub/b.txt");
        File.WriteAllText(Path.Combine(_dir, "sub", "b.txt"), "1\n2\n3\n4\n5\n6\n7\nchanged\n");
        Git("add", ".");
        Git("commit", "-q", "-m", "rename");
        Git("commit", "-q", "--allow-empty", "-m", "empty");
        Git("checkout", "-q", "-b", "side", "HEAD~1");
        File.WriteAllText(Path.Combine(_dir, "c.txt"), "x\n");
        Git("add", ".");
        Git("commit", "-q", "-m", "side");
        Git("checkout", "-q", "-");
        Git("merge", "-q", "--no-ff", "--no-edit", "-m", "merge", "side");

        var table = GitSource.Open(SourceSpec.Parse("git:" + _dir), "Git", long.MaxValue, default);
        var rows = Read(table);

        rows.Select(r => (string)r[3]!).Where(s => s is not ("side" or "merge")).Distinct().Should().Equal("empty", "rename", "first");
        rows.Should().OnlyContain(r => (string)r[1]! == "Test Author" && ((DateTime)r[2]!).Kind == DateTimeKind.Utc && ((string)r[0]!).Length == 40);
        rows.Single(r => (string)r[3]! == "empty").Skip(4).Should().Equal(new object?[] { "", null, null, false });
        rows.Single(r => (string)r[3]! == "merge").Skip(4).Should().Equal(new object?[] { "", null, null, true });
        rows.Single(r => (string)r[3]! == "side").Skip(4).Should().Equal("c.txt", 1L, 0L, false);
        rows.Single(r => (string)r[3]! == "rename").Skip(4).Should().Equal("sub/b.txt", 1L, 1L, false);
        var first = rows.Where(r => (string)r[3]! == "first").ToDictionary(r => (string)r[4]!);
        first["a.txt"].Skip(5).Should().Equal(8L, 0L, false);
        first["img.bin"].Skip(5).Should().Equal(new object?[] { null, null, false });
        table.Stats.Metadata["commits"].Should().Be(5L);

        // Repeated enumeration sees the same captured data.
        Read(table).Should().HaveCount(rows.Count);

        SourceTable History(string options) => GitSource.Open(SourceSpec.Parse($"git:{_dir}?{options}"), "Git", long.MaxValue, default);
        Read(History("branch=initial&since=2001-01-01T00:00:00Z")).Should().HaveCount(2);
        Read(History("branch=initial&since=2001-01-02")).Should().BeEmpty();
        Read(History("days=1")).Should().HaveCount(4);
        var invalid = () => History("branch=initial~1");
        invalid.Should().Throw<ArgumentException>();
        var conflicting = () => History("days=1&since=2001-01-01");
        conflicting.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Git_RejectsNonRepository()
    {
        var plain = Path.Combine(Path.GetPathRoot(_dir)!, "Windows");
        if (!Directory.Exists(plain) || Git("--version") == null) return;
        var act = () => GitSource.Open(SourceSpec.Parse("git:" + plain), "Git", long.MaxValue, default);
        act.Should().Throw<ArgumentException>().WithMessage("*not inside a git work tree*");
    }

    [Fact]
    public void EventLog_ReadsApplicationLogOnWindows()
    {
        var spec = SourceSpec.Parse("eventlog:Application?hours=1&max=5");
        if (!OperatingSystem.IsWindows())
        {
            var act = () => EventLogSource.Open(spec, "Events", long.MaxValue, default);
            act.Should().Throw<ArgumentException>();
            return;
        }

        var rows = Read(EventLogSource.Open(spec, "Events", long.MaxValue, default));
        rows.Count.Should().BeLessOrEqualTo(5);
        var cutoff = DateTime.UtcNow.AddHours(-1).AddMinutes(-1);
        foreach (var row in rows)
        {
            row.Should().HaveCount(6);
            ((DateTime)row[0]!).Should().BeAfter(cutoff);
            row[1].Should().Be("Application");
            row[2].Should().BeOneOf("critical", "error", "warning", "info", "verbose");
            row[4].Should().BeOfType<long>();
            row[5].Should().BeOfType<string>();
        }
    }
}
