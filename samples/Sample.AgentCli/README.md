# Agent KQL

Learn and use **Kusto Query Language (KQL)** over data you can inspect locally. This is a small, packable .NET tool powered by BabyKusto, not Microsoft ADX, a cloud service, or a general KQL compatibility claim.

## First query (no accounts)

With a .NET 10 SDK installed, build and install the local preview package from this directory:

```sh
cd samples/Sample.AgentCli
dotnet pack -c Release -o ./bin/packages
dotnet tool install --tool-path ./bin/tools --add-source ./bin/packages SaguiItay.AgentKql --version 0.1.1-preview
./bin/tools/agent-kql demo
./bin/tools/agent-kql query examples/failed-builds.kql Builds=examples/builds.json
```

If the previous local preview is installed, use `dotnet tool update` with the same arguments instead of `install`.

On Windows use `bin\tools\agent-kql.exe`. Building/restoring the package may contact NuGet. The installed demo has no network or credential requirement. The query uses `where` to select failed builds, `summarize` to count by pipeline, and `order by` to rank them. Expect two failures for **test** and one for **compile**. The demo prints the exact query and results as JSON.

## Use it from an agent

This fork includes a [Copilot skill](../../.github/skills/agent-kql/SKILL.md). Open the checkout in your agent's workspace, expose the reviewed executable on its PATH, and ask “Show me a KQL query that ranks failures by pipeline, and explain each pipe.” The skill never installs anything or grants shell access. It also works as portable instructions for agents that support the SKILL.md convention.

`agent-kql describe` shows the CLI. `agent-kql describe snapshot.json` reports schema, row count and metadata without returning the rows. Use `query <query.kql> <TableName=snapshot.json>` to bind up to four snapshots. To add a data source, output JSON with `columns: [{name,type}]`, `rows: [[...]]`, and optional `metadata`. Types are `string`, `long`, `real`, `bool` and `datetime` (ISO 8601). Use ordinary KQL identifiers and make the dataset's grain explicit. A small working snapshot is in [examples](examples/).

## Query your own data without an account

Import spreadsheet exports (**CSV** or **TSV**), structured log exports (**JSON Lines / NDJSON**), or **JSON arrays** (e.g. an API export). The tool only reads files you explicitly choose; it does not contact the originating service. Give it a JSON array of column definitions, such as `[{"name":"Status","type":"string"},{"name":"DurationMs","type":"long"}]`.

```sh
agent-kql import csv examples/jobs.csv examples/jobs-schema.json jobs.snapshot.json
agent-kql describe jobs.snapshot.json
agent-kql query examples/slow-jobs.kql Jobs=jobs.snapshot.json
```

Use exact column names. CSV/TSV needs a header and supports quoted fields; JSON/JSONL uses flat records with exactly the declared fields. Empty delimited non-string cells and JSON nulls are treated as null (BabyKusto represents missing strings as empty). Date-times require ISO 8601 with a time-zone offset, or a date alone interpreted at midnight UTC. An input exceeding 8 MiB or 10,000 rows fails rather than silently producing a partial result. The tool never overwrites an existing snapshot. Explicitly review both the source and the output location before reading potentially private data.

## Optional data sources

- **Local:** `agent-kql fetch-local processes process.json` and `agent-kql fetch-local perf samples.json` gather basic process data and three short samples of cumulative CPU and working-set memory. This is not a Windows PerfMon or EventPipe provider. `agent-kql fetch-local files artifacts.json build` inventories names, sizes and times under an explicitly selected directory; no content is read. Use only trusted workspaces. These bounds aren't an operating-system security boundary.
- **GA4:** Supply a short-lived Google OAuth token obtained out of band with the [analytics.readonly scope](https://developers.google.com/analytics/devguides/reporting/data/v1/authorization) and access to the selected property. Inject it as `GA4_ACCESS_TOKEN` only for the fetch, never in a query, a command argument, a repository, or agent chat. `agent-kql fetch-ga4 123456789 2026-11-01 2026-11-30 country sessions analytics.json` requests one aggregate report. Replace the example property, dates, and fields with explicitly approved values. The snapshot records the report grain, coverage and available quality flags. Fetch distinct-user metrics at the grain required; don't reconstruct monthly active users by summing daily users. This does not fetch raw events or handle Google sign-in.

Queries run offline on explicit bindings, with a worker time limit and bounded input and output. Some valid KQL does not execute in BabyKusto. Use reviewable inputs, no data you are not authorized to read, and no untrusted workloads you would otherwise sandbox. Snapshots can be sensitive: use private scratch storage, don't commit them, and delete them when no longer needed.
