// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace BabyKusto.Cli;

// One file per CLI process so concurrent calls cannot interleave records.
internal sealed class EvaluationTrace : IDisposable
{
    private readonly string _directory;
    private readonly long _start = Stopwatch.GetTimestamp();
    private int _hits;
    private static EvaluationTrace? _current;

    private EvaluationTrace(string directory) => _directory = directory;

    public static EvaluationTrace? Start()
    {
        var directory = Environment.GetEnvironmentVariable("AKQL_TRACE_DIR");
        if (string.IsNullOrWhiteSpace(directory)) return null;
        return _current = new EvaluationTrace(directory);
    }

    public static void CacheHit()
    {
        if (_current is { } trace) Interlocked.Increment(ref trace._hits);
    }

    public DateTime StartedUtc { get; } = DateTime.UtcNow;
    public string Command { get; set; } = "invalid";
    public int ExitCode { get; private set; }
    public int ResponseBytes { get; set; }
    public int CacheHits => _hits;
    public double Milliseconds => Stopwatch.GetElapsedTime(_start).TotalMilliseconds;

    public void Record(string response, int exitCode)
    {
        ResponseBytes += Encoding.UTF8.GetByteCount(response);
        ExitCode = exitCode;
    }

    public void Dispose()
    {
        _current = null;
        var file = Path.Combine(_directory, $"{Guid.NewGuid():N}.json");
        File.WriteAllText(file, JsonSerializer.Serialize(this, Json.Options));
    }
}
