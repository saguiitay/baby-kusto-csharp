# Agent KQL evaluation harness

Measures whether coding agents answer data questions better or faster with agent-kql than with a plain shell.

Each scenario has generated data with a known answer key, and traps that catch common shortcuts. Each scenario runs twice: a **baseline** agent (PowerShell, Node.js, git) and a **tool** agent (agent-kql plus its skill).

| Scenario | Data | Traps |
|---|---|---|
| `incident-logs` | 33 MB of text and Serilog JSON logs, including a rotated file | stack traces, "error" inside INFO lines, top template only in the JSON log |
| `flaky-tests` | 6 TRX runs × 600 tests, plus a coverage XML | a 41 s outlier that tops `max` but not the average; skipped tests |
| `build-log` | MSBuild output with node prefixes and multi-targeted projects | each warning printed per framework and repeated in the summary |
| `requests-csv` | 1.5M-row, 97 MB CSV | dropped rows with an empty status; a rare endpoint with a high error rate |
| `orders-json` | 32 MB nested JSON export | inconsistent status casing; items with no price |
| `git-history` | generated repo with merges and a binary file | one author under two emails; merge commits |

## Run

```powershell
dotnet build src\BabyKusto.Cli -c Release
node eval\agent-kql\generate.mjs              # data, prompts and key in %TEMP%\akql-eval
```

Give each agent `%TEMP%\akql-eval\prompts\<scenario>.<variant>.md` as its task. The prompt names the answer file, and agents must not read the `key` folder. Record each agent's wall time in `timings.json` (`{"<scenario>.<variant>": {"seconds": n}}`), then grade:

```powershell
node eval\agent-kql\grade.mjs $env:TEMP\akql-eval $env:TEMP\akql-eval\timings.json
```

Data is seeded, so reruns are comparable. Set `AKQL_EVAL_ONLY=a,b` to generate only some scenarios.

## Results, 2026-12-23 (agent-kql 0.2.0-preview)

| Scenario | Baseline | Tool |
|---|---|---|
| incident-logs | 5/5, 71 s | 5/5, 167 s |
| flaky-tests | 5/5, 65 s | 5/5, 57 s |
| build-log | 5/5, 53 s | 5/5, 91 s |
| requests-csv | 5/5, 83 s | 5/5, 239 s |
| orders-json | 4/4, 51 s | 4/4, 189 s |
| git-history | 6/6, 58 s | 6/6, 115 s |
| **Total** | **30/30, 381 s** | **30/30, 858 s** |

Both variants avoided every trap, so the tool brought no accuracy gain. It was slower everywhere except flaky-tests, the only run where no query failed.

Debriefs from the tool agents showed that most of the extra time was spent bisecting queries the engine rejected with a generic error. Commonly used constructs that fail:
- filters: `isnotempty`, `isnotnull`, `in`, `!in`, `between`, `has`
- functions: `gettype`, `trim`, `pack_all`
- aggregates: `min` on a string column, `dcount(x, accuracy)`
- column names: `project` and `missing`, which must be bracketed

The error message doesn't name the failing construct.
