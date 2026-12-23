// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

namespace BabyKusto.Cli.Sources;

internal static class EventLogSource
{
    public static SourceTable Open(SourceSpec spec, string name, long maxRows, CancellationToken ct) =>
        throw new NotImplementedException("The eventlog source is not implemented yet.");
}