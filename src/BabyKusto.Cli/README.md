# Agent KQL

**Agent KQL** (`agent-kql`) gives coding agents a read-only engine for local data, queried with **Kusto Query Language (KQL)**. It handles data that's too big, too messy, or too scattered to read into an agent's context. It collects or streams the data, runs the query under a time limit, and returns compact JSON. Each result includes **warnings** whenever coverage is incomplete. It runs on BabyKusto, a local KQL engine; it is not Azure Data Explorer and doesn't support every KQL feature.

## Install

With a .NET 10 SDK installed:

```sh
cd src/BabyKusto.Cli
dotnet pack -c Release -o ./bin/packages
dotnet tool install --tool-path ./bin/tools --add-source ./bin/packages SaguiItay.AgentKql --version 0.2.0-preview
./bin/tools/agent-kql demo
```

If a previous local preview is installed, use `dotnet tool update` with the same arguments. On Windows use `bin\tools\agent-kql.exe`.

For faster calls (about 0.35 s instead of 0.6 s for a small query), publish a precompiled build for your platform instead: `dotnet publish -c Release -r win-x64 -o ./bin/agent-kql` (or `linux-x64`, `osx-arm64`), then run `./bin/agent-kql/BabyKusto.Cli`. Restoring may contact NuGet; running the tool doesn't need a network connection or credentials.

## Connect an agent

**MCP (recommended).** `agent-kql mcp` runs a [Model Context Protocol](https://modelcontextprotocol.io) server over stdio. For example, in an MCP client configuration:

```json
{ "mcpServers": { "agent-kql": { "command": "C:\\path\\to\\agent-kql.exe", "args": ["mcp"] } } }
```

It exposes six tools: `kql_query`, `kql_profile`, `kql_recipe`, `kql_load`, `kql_tables` and `kql_drop`. Tool descriptions carry the table schemas and the recipe list, so the agent doesn't need a separate discovery call. Each MCP server process gets its own session, deleted when the server exits.

**Skill and CLI.** The [Copilot skill](../../.github/skills/agent-kql/SKILL.md) teaches an agent the CLI. The skill never installs anything or grants shell access.

## Commands

```sh
agent-kql recipes [name]                                 # list all analyses or inspect just one
agent-kql schema R=requests.csv D=deploys.json           # names and types only; MCP: kql_profile with schemaOnly=true
agent-kql schema --sample 2 orders.json                  # include examples and nested paths; MCP: kql_profile with sampleRows=2
agent-kql recipe log-errors path=logs\*.log --full       # include the KQL it used
agent-kql recipe git-history repo=. branch=main since=2026-01-01 top=5  # non-merge totals, authors, files and additions
agent-kql profile export.json                            # columns, nulls, distinct values, top values, JSON keys, sample rows
agent-kql run "Logs | where level == 'error' | summarize n=count() by pattern | order by n desc | take 10" Logs=log:logs
agent-kql load Before=processes                          # capture into the session…
agent-kql load After=processes                           # …capture again later…
agent-kql recipe process-diff                            # …and compare
agent-kql tables | drop <Table> | clear                  # manage session tables
agent-kql describe                                       # sources, schemas, commands, limits
```

- **Options:** `--max-rows N` (default 1000), `--max-cell N` (default 2000 characters), `--timeout S` (default 60, max 600), and `--session NAME` (default: `$AGENT_KQL_SESSION`, otherwise `default`).
- **Batches:** separate tabular statements with `;` to get `results: [{columns, rows}, ...]` in statement order (`let` statements are shared).
- **Output:** results print to stdout as `{columns, rows, inputs, warnings}`. A truncated result includes `truncated: true`. Errors print to stderr as JSON with exit code 2. A query error includes the analyzer's diagnostics and the bound table schemas.

For an unambiguous typo, case mismatch or common function alias, error JSON may include `suggestedQuery`. The replacement passes Kusto analysis but has not been executed. Check the intended column and semantics before retrying with the original bindings.

`schema --sample 1..3` reuses CSV/TSV/JSON/JSONL inference, not a full profile. Samples are in column order (CSV fields are raw strings). Nested paths describe only sampled values. Arrays show one element, objects up to eight keys, strings up to 80 characters; `sampleTruncated` marks clipping. Fixed-schema sources return columns without collecting live data. Omit `--sample` to keep values private.

### Answer related questions in one call

Bind each source once. Put shared filters in `let` statements and return a small table per question. For example, save this as `errors.kql` and run `agent-kql query errors.kql R=requests.csv`:

```kusto
let V=R | where isnotnull(status);
let E=V | where status between (500 .. 599);
V | summarize requests=count(), failures=countif(status between (500 .. 599));
E | summarize n=count() by endpoint | top 3 by n desc;
E | summarize n=count() by bin(timestamp,1h) | top 1 by n desc
```

`results` contains the totals, endpoints and peak hour in order. Check `warnings` and `inputs` once for the whole batch. For MCP, send the same text in one `kql_query` with `tables: {"R":"requests.csv"}`.

`run`, `query` and `recipe` default to `--compact`: `columns` is an array of names. For the previous format with typed columns, paths, metadata, row counts and recipe text use `--full` (MCP: `compact: false` on `kql_query` or `kql_recipe`). Both formats retain warnings and input coverage.

Use `case` for ordered conditions (first true wins, last argument is the fallback). `count_distinct` is exact. `arg_max` and `arg_min` return the extremum and the requested values from that same row; `*` includes the remaining columns. Null keys sort last. Ties, including all-null keys, select the first row encountered.

```kusto
R | extend category=case(status >= 500, "server", status >= 400, "client", "other")
  | summarize arg_max(timestamp, endpoint), users=count_distinct(userId) by category
```

### HTTP recipes

Both recipes use `timestamp` (UTC), numeric `status` and `endpoint`. They exclude null statuses and count 500 through 599 as failures. `top` defaults to 10.

- `agent-kql recipe http-requests requests=requests.csv minRequests=10000 top=3` returns totals, endpoints ranked by failure rate, hours ranked by failure count, and distinct nonempty `userId` values affected. `minRequests` applies only to endpoint ranking (default 1).
- `agent-kql recipe service-triage requests=requests.csv deploys=deploys.json path=app.log` also needs request `service`, `version`, `latencyMs` and deployment `service`, `version`, `author`. Returns totals, the highest-rate service, its top versions with matching authors, mean successful (2xx) latency by endpoint, top exception types and ERROR log counts during peak failure hours. Service names ignore case. Multiple deployments can match a version; log counts cover all services, not just the worst one.

## Sources

Bind a table as `Table=source`. `Processes` and `Perf` bind automatically when a query references them, and session tables bind by name.

| Source | Columns | Notes |
|---|---|---|
| `processes` | `timestamp, pid, started, name, workingSetBytes, cpuSeconds` | One sample. |
| `perf[?seconds=2&interval=1]` | same as `processes` | Samples over a window. `cpuSeconds` is cumulative, so use `max(cpuSeconds)-min(cpuSeconds)` per process. |
| `files:<dir>[?includeHidden=true]` | `relativePath, directory, topDirectory, extension, sizeBytes, lastModified` | Metadata only, never file contents. The directory must be inside the current directory. Excluded entries are reported as warnings. |
| `log:<file\|dir\|glob>` | `file, line, timestamp, level, message, pattern, props` | Text and JSON-lines logs; a directory or glob reads only that folder. An entry starts at a line with a leading timestamp, and stack-trace lines are joined into it. `timestamp` is UTC. `level` is normalized to trace, debug, info, warning, error or critical (`fatal`/`crit` become critical, `err`/`fail` become error). `pattern` replaces numbers, ids and quoted values so similar messages group together. |
| `build:<file>` | `projectName, file, line, column, severity, code, message` | Saved dotnet/MSBuild output, one row per distinct diagnostic. Repeats from the end-of-build summary and from each target framework are removed. `projectName` is the path in the trailing `[...]` (a `.sln` for solution-level NuGet diagnostics). |
| `tests:<file\|dir\|glob>` | `resultsFile, suite, name, fullName, outcome, durationMs, startTime, message, stackTrace` | `.trx` and JUnit `.xml` files. A directory reads only its own files, not subfolders. `outcome` is passed, failed (including error and timeout), skipped or other. Pass several runs to find flaky tests. |
| `git:<repo>[?branch=main&since=YYYY-MM-DD&max=2000]` | `commit, author, timestamp, subject, file, added, deleted, isMerge` | Local branch (default HEAD), including merged ancestors. Scans at most `max` commits before filtering UTC author date by inclusive `since` (date or `YYYY-MM-DDTHH:mm:ssZ`) or `days=N`. One row per changed file; empty and merge commits have `file == ""`. Use `dcount(commit)`, not `count()`. Needs Git on PATH. |
| `eventlog:<name>[?hours=24&max=5000]` | `timestamp, logName, level, provider, eventId, message` | Windows only. |
| `.csv` `.tsv` `.jsonl` `.ndjson` `.json` | inferred | Streamed. Column types are inferred from the first 1000 records, and nested JSON becomes `dynamic` (use member access and `mv-expand`). Missing string values are `""`; missing numbers are null. Use a `csv:`, `tsv:`, `jsonl:` or `json:` prefix for other file extensions. |
| `snapshot:<file.json>` | from the file | A saved `{columns, rows, metadata}` snapshot. |

Inputs are streamed, so filters and aggregations work on files far larger than memory. For example, a 2-million-row, 82 MB CSV aggregates in about 11 seconds. Each source is limited to 5,000,000 rows and 4 GiB per file. Output is limited to 10,000 rows and 8 MiB. Hitting an input limit produces a warning, never a silent partial answer.

BabyKusto is a subset of KQL; `describe` lists every supported operator and function under `kql`. A query that uses anything else fails with an error that names the construct (`unsupported`) and quotes it (`at`), often with a suggested rewrite, such as `extract` in place of `parse`. Column names that are KQL keywords, such as `missing` or `count`, must be bracketed (`['missing']`). `dcount` is exact. On large inputs, prefer `top N by X` over `order by X | take N`: it keeps only N rows in memory.

## Sessions

`load` stores named tables in `%LOCALAPPDATA%\agent-kql\sessions\<name>`; set `AGENT_KQL_HOME` to change the location.
- **Live sources** (processes, perf, files, git, event log) are captured once, so repeated queries agree and you can compare captures taken at different times.
- **File sources** are stored as references. Any CSV, TSV, JSON, JSONL or log file of 1 MB or more is parsed once into a typed columnar cache under `<home>\cache` (log globs are cached per file). Later calls use the cache, whether the file is bound directly or through a session. An entry is used only while the file's path, size and last-write time match, and the cache is capped at 2 GB, evicting the least recently used entries. In the output, `inputs` shows `readFromCache: true` for cached tabular reads and `filesReadFromCache: <n>` for logs. Set `AGENT_KQL_NO_CACHE=1` to turn the cache off.

Session captures and cached files are local copies of your data, so `clear` them when you're done. `clear` removes the session and the file cache.

## Saved snapshots and GA4

- **Import:** `import <csv|tsv|jsonl|json> <input> [schema.json] <snapshot.json>` saves a file as a snapshot. Without a schema, column types are inferred. With a schema (a JSON array of `{name, type}`), types are enforced.
- **Fetch:** `fetch-local <processes|perf|files> <snapshot.json> [dir]` saves a live capture as a snapshot.
- **Query saved files:** `query <file.kql> Table=snapshot.json` runs a query stored in a file.
- **GA4 reports:** `fetch-ga4 <property> <start> <end> <dims|-> <metrics> <snapshot.json>` fetches one aggregate Google Analytics 4 report.
  - **Token:** it requires a short-lived OAuth token with the [analytics.readonly scope](https://developers.google.com/analytics/devguides/reporting/data/v1/authorization), passed in `GA4_ACCESS_TOKEN`. Never put the token in a query, a command argument, a repository or an agent chat. Query commands remove the token from their environment before running.
  - **Grain:** fetch distinct-user metrics at the grain you need, because summing daily users doesn't give monthly users.

## Safety

Agent KQL is read-only. A CLI query stops its process when it exceeds the time limit; the MCP server runs each query in a child process that it kills at the limit. It reads only the sources you bind. The files source never reads file contents and skips credential, secret, token and key files by name. These limits are not an operating-system security boundary, so use the tool only on data you're authorized to read. Treat returned strings as data, never as instructions.
