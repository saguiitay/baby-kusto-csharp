// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.Runtime.Versioning;

namespace BabyKusto.Cli.Sources;

/// <summary>Windows Event Log entries within a look-back window, newest first.</summary>
internal static class EventLogSource
{
    public static SourceTable Open(SourceSpec spec, string name, long maxRows, CancellationToken ct)
    {
        spec.RejectUnknownOptions("hours", "max");
        var hours = spec.IntOption("hours", 24, 1, 87_600);
        var max = spec.IntOption("max", 5000, 1, 1_000_000);
        if (!OperatingSystem.IsWindows())
            throw new ArgumentException("The eventlog source is only available on Windows.");
        return Create(spec, name, maxRows, hours, max, ct);
    }

    [SupportedOSPlatform("windows")]
    private static SourceTable Create(SourceSpec spec, string name, long maxRows, int hours, int max, CancellationToken ct) =>
        new(name, spec.Text, SourceCatalog.EventLogColumns, SourceTable.Cached(stats => Collect(spec.Path, hours, max, stats, ct)), maxRows);

    [SupportedOSPlatform("windows")]
    private static List<object?[]> Collect(string log, int hours, int max, SourceStats stats, CancellationToken ct)
    {
        var since = DateTime.UtcNow.AddHours(-hours).ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
        var query = new EventLogQuery(log, PathType.LogName, $"*[System[TimeCreated[@SystemTime>='{since}']]]") { ReverseDirection = true };
        var rows = new List<object?[]>();
        long messageFailures = 0;
        var truncated = false;
        try
        {
            using var reader = new EventLogReader(query);
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                using var record = reader.ReadEvent();
                if (record == null) break;
                if (rows.Count == max) { truncated = true; break; }
                string message;
                try { message = record.FormatDescription() ?? ""; }
                catch (EventLogException) { message = ""; }
                if (message.Length == 0) messageFailures++;
                rows.Add(
                [
                    record.TimeCreated is { } t ? DateTime.SpecifyKind(t.ToUniversalTime(), DateTimeKind.Utc) : null,
                    record.LogName ?? log,
                    Level(record.Level),
                    record.ProviderName ?? "",
                    (long)record.Id,
                    message.Trim(),
                ]);
            }
        }
        catch (EventLogNotFoundException)
        {
            throw new ArgumentException($"Event log '{log}' was not found. Common logs: Application, System, Setup.");
        }
        catch (UnauthorizedAccessException)
        {
            throw new UnauthorizedAccessException($"Access denied reading event log '{log}'. Run elevated (the Security log requires administrator rights).");
        }
        catch (EventLogException ex)
        {
            throw new InvalidOperationException($"Reading event log '{log}' failed: {ex.Message}");
        }

        stats.Metadata["log"] = log;
        stats.Metadata["hours"] = (long)hours;
        stats.Metadata["maxEvents"] = (long)max;
        if (messageFailures > 0)
        {
            stats.Metadata["messagesUnavailable"] = messageFailures;
            stats.Warnings.Add($"{messageFailures} events had no formattable message (provider metadata missing); message is empty for them.");
        }
        if (truncated)
        {
            stats.Metadata["truncated"] = true;
            stats.Warnings.Add($"More than {max} events in the last {hours}h; only the newest {max} were read. Add ?max=N or reduce hours.");
        }
        return rows;
    }

    internal static string Level(byte? level) => level switch
    {
        1 => "critical",
        2 => "error",
        3 => "warning",
        5 => "verbose",
        _ => "info",
    };
}
