// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

namespace BabyKusto.Cli.Sources;

internal static class GitSource
{
    public static SourceTable Open(SourceSpec spec, string name, long maxRows, CancellationToken ct) =>
        throw new NotImplementedException("The git source is not implemented yet.");
}