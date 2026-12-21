# Optional reference examples

The maintained solution consists of four projects. Start with [Agent KQL](Sample.AgentCli/README.md). The original HelloWorld, ProcessesCli and ProcessesServer sources are preserved as examples, but their project manifests have an `.example` suffix and are not part of the solution.

To run an old example, copy its `*.csproj.example` to the corresponding `*.csproj` file locally (do not commit that generated file), then use `dotnet run --project <path-to-csproj>`. ProcessesServer also needs the ProcessesCli manifest restored because it shares its table source. These examples require .NET 10. Keep the example server local and do not expose process information to untrusted networks.
