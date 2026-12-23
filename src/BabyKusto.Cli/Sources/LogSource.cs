// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

namespace BabyKusto.Cli.Sources;

internal static class LogSource
{
    public static SourceTable Open(SourceSpec spec, string name, long maxRows, long maxBytes, CancellationToken ct) =>
        throw new NotImplementedException("The log source is not implemented yet.");
}