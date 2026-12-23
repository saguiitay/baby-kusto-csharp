// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Globalization;
using System.Xml;
using System.Xml.Linq;

namespace BabyKusto.Cli.Sources;

/// <summary>
/// Streams test results from VSTest .trx files and JUnit XML (testsuites/testsuite/testcase).
/// Data-driven TRX results are expanded into their inner results (one row per data row).
/// </summary>
internal static class TestResultsSource
{
    public static SourceTable Open(SourceSpec spec, string name, long maxRows, long maxBytes, CancellationToken ct)
    {
        spec.RejectUnknownOptions();
        var explicitFile = File.Exists(Path.GetFullPath(spec.Path));
        var candidates = SourceSpec.ExpandFiles(spec.Path);
        var files = new List<(string Path, string Format)>();
        long skipped = 0;
        foreach (var file in candidates)
        {
            var ext = Path.GetExtension(file);
            if (!explicitFile && !ext.Equals(".trx", StringComparison.OrdinalIgnoreCase) && !ext.Equals(".xml", StringComparison.OrdinalIgnoreCase))
                continue;
            var format = Sniff(file);
            if (format == null)
            {
                if (explicitFile) throw new ArgumentException($"{spec.Path} is not a .trx or JUnit XML test results file.");
                skipped++;
                continue;
            }
            files.Add((file, format));
        }
        if (files.Count == 0)
            throw new ArgumentException($"No .trx or JUnit XML test result files found in {spec.Path}{(skipped > 0 ? $" ({skipped} other XML files skipped)" : "")}.");

        return new SourceTable(name, spec.Text, SourceCatalog.TestColumns, stats => Rows(files, skipped, maxBytes, stats, ct), maxRows);
    }

    private static IEnumerable<object?[]> Rows(List<(string Path, string Format)> files, long skipped, long maxBytes, SourceStats stats, CancellationToken ct)
    {
        stats.Metadata["files"] = (long)files.Count;
        if (skipped > 0)
        {
            stats.Metadata["skippedFiles"] = skipped;
            stats.Warnings.Add($"{skipped} XML files were not test results (no TestRun/testsuites/testsuite root) and were skipped.");
        }

        long bytesBefore = 0;
        foreach (var (path, format) in files)
        {
            ct.ThrowIfCancellationRequested();
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 16);
            var resultsFile = Path.GetFileName(path);
            var rows = format == "trx" ? Trx(stream, path, resultsFile, stats) : JUnit(stream, resultsFile);
            foreach (var row in rows)
            {
                if (bytesBefore + stream.Position > maxBytes)
                {
                    stats.TruncatedReason ??= $"byte limit {maxBytes:N0} reached";
                    yield break;
                }
                yield return row;
            }
            bytesBefore += stream.Length;
        }
    }

    private static XmlReader CreateReader(Stream stream) => XmlReader.Create(stream, new XmlReaderSettings
    {
        DtdProcessing = DtdProcessing.Ignore,
        XmlResolver = null,
        IgnoreComments = true,
        IgnoreWhitespace = true,
        CloseInput = false,
    });

    /// <summary>Returns "trx", "junit" or null from the document's root element.</summary>
    internal static string? Sniff(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = CreateReader(stream);
            if (reader.MoveToContent() != XmlNodeType.Element) return null;
            return reader.LocalName switch
            {
                "TestRun" => "trx",
                "testsuites" or "testsuite" => "junit",
                _ => null
            };
        }
        catch (XmlException)
        {
            return null;
        }
    }

    private static IEnumerable<object?[]> Trx(FileStream stream, string path, string resultsFile, SourceStats stats)
    {
        // TestDefinitions (class names) follow Results in TRX files, so read them in a first pass.
        var classes = TrxClassNames(path);
        using var reader = CreateReader(stream);
        var inResults = false;
        while (!reader.EOF)
        {
            if (reader.NodeType == XmlNodeType.Element && reader.Depth == 1 && reader.LocalName == "Results")
            {
                if (reader.IsEmptyElement) yield break;
                inResults = true;
                reader.Read();
                continue;
            }
            if (inResults && reader.NodeType == XmlNodeType.EndElement && reader.Depth == 1) yield break;
            if (inResults && reader.NodeType == XmlNodeType.Element && reader.Depth == 2)
            {
                var result = (XElement)XNode.ReadFrom(reader);
                if (result.Name.LocalName == "UnitTestResult")
                    foreach (var row in TrxRows(result, classes, resultsFile, stats)) yield return row;
                continue;
            }
            reader.Read();
        }
    }

    private static Dictionary<string, string> TrxClassNames(string path)
    {
        var classes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 16);
        using var reader = CreateReader(stream);
        while (!reader.EOF)
        {
            if (reader.NodeType == XmlNodeType.Element && reader.Depth == 1 && reader.LocalName == "Results")
            {
                reader.Skip();
                continue;
            }
            if (reader.NodeType == XmlNodeType.Element && reader.Depth == 2 && reader.LocalName == "UnitTest")
            {
                var test = (XElement)XNode.ReadFrom(reader);
                var id = (string?)test.Attribute("id");
                var className = (string?)Child(test, "TestMethod")?.Attribute("className");
                if (id != null && className != null)
                {
                    // className may be assembly-qualified ("Ns.Class, Assembly, Version=...").
                    var comma = className.IndexOf(',');
                    classes[id] = (comma < 0 ? className : className[..comma]).Trim();
                }
                continue;
            }
            reader.Read();
        }
        return classes;
    }

    private static IEnumerable<object?[]> TrxRows(XElement result, Dictionary<string, string> classes, string resultsFile, SourceStats stats)
    {
        var inner = Child(result, "InnerResults")?.Elements().Where(e => e.Name.LocalName == "UnitTestResult").ToList();
        if (inner is { Count: > 0 })
        {
            stats.Count("dataDrivenResults");
            foreach (var child in inner)
            {
                // Inner results usually share the parent's testId; fall back to it for the class name.
                if (child.Attribute("testId") == null && result.Attribute("testId") is { } parentId) child.SetAttributeValue("testId", parentId.Value);
                foreach (var row in TrxRows(child, classes, resultsFile, stats)) yield return row;
            }
            yield break;
        }

        var testName = (string?)result.Attribute("testName") ?? "";
        var suite = classes.GetValueOrDefault((string?)result.Attribute("testId") ?? "") ?? "";
        var shortName = suite.Length > 0 && testName.StartsWith(suite + ".", StringComparison.Ordinal) ? testName[(suite.Length + 1)..] : testName;
        var fullName = suite.Length > 0 ? suite + "." + shortName : testName;
        var errorInfo = Child(Child(result, "Output"), "ErrorInfo");
        yield return
        [
            resultsFile, suite, shortName, fullName,
            TrxOutcome((string?)result.Attribute("outcome")),
            TimeSpan.TryParse((string?)result.Attribute("duration"), CultureInfo.InvariantCulture, out var d) ? d.TotalMilliseconds : null,
            ParseTime((string?)result.Attribute("startTime")),
            Child(errorInfo, "Message")?.Value.Trim() ?? "",
            Child(errorInfo, "StackTrace")?.Value.Trim() ?? "",
        ];
    }

    internal static string TrxOutcome(string? outcome) => outcome?.ToLowerInvariant() switch
    {
        "passed" or "passedbutrunaborted" => "passed",
        "failed" or "error" or "timeout" or "aborted" => "failed",
        "notexecuted" or "notrunnable" or "pending" => "skipped",
        _ => "other"
    };

    private static IEnumerable<object?[]> JUnit(FileStream stream, string resultsFile)
    {
        using var reader = CreateReader(stream);
        var suites = new Stack<(string Name, DateTime? Timestamp)>();
        while (!reader.EOF)
        {
            if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "testsuite")
            {
                if (!reader.IsEmptyElement)
                {
                    var parent = suites.Count > 0 ? suites.Peek() : default;
                    suites.Push((reader.GetAttribute("name") ?? "", ParseTime(reader.GetAttribute("timestamp")) ?? parent.Timestamp));
                }
            }
            else if (reader.NodeType == XmlNodeType.EndElement && reader.LocalName == "testsuite" && suites.Count > 0)
            {
                suites.Pop();
            }
            else if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "testcase")
            {
                var testcase = (XElement)XNode.ReadFrom(reader);
                var current = suites.Count > 0 ? suites.Peek() : default;
                yield return JUnitRow(testcase, current.Name ?? "", current.Timestamp, resultsFile);
                continue;
            }
            reader.Read();
        }
    }

    private static object?[] JUnitRow(XElement testcase, string suiteName, DateTime? suiteTime, string resultsFile)
    {
        var name = (string?)testcase.Attribute("name") ?? "";
        var suite = (string?)testcase.Attribute("classname") is { Length: > 0 } cls ? cls : suiteName;
        var failure = Child(testcase, "failure") ?? Child(testcase, "error");
        var skipped = Child(testcase, "skipped");
        string outcome, message = "", stackTrace = "";
        if (failure != null)
        {
            outcome = "failed";
            var text = failure.Value.Trim();
            message = (string?)failure.Attribute("message") is { Length: > 0 } m ? m : FirstLine(text);
            stackTrace = text;
        }
        else if (skipped != null)
        {
            outcome = "skipped";
            message = (string?)skipped.Attribute("message") is { Length: > 0 } m ? m : skipped.Value.Trim();
        }
        else
        {
            outcome = "passed";
        }

        double? durationMs = double.TryParse(((string?)testcase.Attribute("time"))?.Replace(",", ""), NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
            ? seconds * 1000.0 : null;
        return
        [
            resultsFile, suite, name, suite.Length > 0 ? suite + "." + name : name,
            outcome, durationMs, ParseTime((string?)testcase.Attribute("timestamp")) ?? suiteTime, message, stackTrace,
        ];
    }

    private static XElement? Child(XElement? parent, string localName) =>
        parent?.Elements().FirstOrDefault(e => e.Name.LocalName == localName);

    private static string FirstLine(string text)
    {
        var nl = text.IndexOfAny(['\r', '\n']);
        return nl < 0 ? text : text[..nl];
    }

    /// <summary>Parses an ISO timestamp; values without an offset are taken as UTC.</summary>
    private static DateTime? ParseTime(string? value) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? t.UtcDateTime : null;
}
