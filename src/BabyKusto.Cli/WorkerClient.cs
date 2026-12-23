// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using BabyKusto.Cli.Sources;

namespace BabyKusto.Cli;

internal sealed record WorkerResult(int ExitCode, string Stdout, string Stderr);

/// <summary>Runs a request in a child worker process so a runaway query can be killed at the time limit.</summary>
internal static class WorkerClient
{
    public const int DefaultTimeoutSeconds = 60, MaxTimeoutSeconds = 600;

    public static async Task<WorkerResult> RunAsync(WorkerRequest request, int timeoutSeconds, CancellationToken ct)
    {
        timeoutSeconds = Math.Max(timeoutSeconds, MinimumTimeout(request));
        var launcher = Environment.ProcessPath ?? throw new InvalidOperationException("Could not find the worker launcher.");
        var info = new ProcessStartInfo(launcher)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardErrorEncoding = System.Text.Encoding.UTF8,
        };
        if (string.Equals(Path.GetFileNameWithoutExtension(launcher), "dotnet", StringComparison.OrdinalIgnoreCase))
            info.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
        info.ArgumentList.Add("_worker");
        info.Environment.Remove("GA4_ACCESS_TOKEN");

        using var process = Process.Start(info) ?? throw new InvalidOperationException("Could not launch the KQL worker.");
        var stdout = process.StandardOutput.ReadToEndAsync(ct);
        var stderr = process.StandardError.ReadToEndAsync(ct);
        await process.StandardInput.WriteAsync(JsonSerializer.Serialize(request, Json.Options));
        process.StandardInput.Close();

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            var message = ct.IsCancellationRequested ? "Cancelled." : $"Timed out after {timeoutSeconds}s. Narrow the source or query, or raise the timeout (max {MaxTimeoutSeconds}s).";
            return new WorkerResult(2, "", JsonSerializer.Serialize(new { error = message }, Json.Options));
        }
        return new WorkerResult(process.ExitCode, await stdout, await stderr);
    }

    /// <summary>Sampling sources take wall-clock time; make sure the limit covers them.</summary>
    private static int MinimumTimeout(WorkerRequest request)
    {
        var seconds = 0;
        foreach (var b in request.Bindings)
        {
            try
            {
                var spec = SourceSpec.Parse(b.Source);
                if (spec.Kind == "perf") seconds = Math.Max(seconds, spec.IntOption("seconds", 2, 1, 600) + 30);
            }
            catch (ArgumentException) { }
        }
        return seconds;
    }
}
