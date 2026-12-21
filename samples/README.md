# Optional reference examples

The maintained solution consists of three projects. Start with [Agent KQL](../src/BabyKusto.Cli/README.md). The original HelloWorld and ProcessesCli sources are preserved as examples, but their project manifests have an `.example` suffix and are not part of the solution.

To run an old example, copy its `*.csproj.example` to the corresponding `*.csproj` file locally (do not commit that generated file), then use `dotnet run --project <path-to-csproj>`. These examples require .NET 10.
