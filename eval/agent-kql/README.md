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

## Results, 2026-12-25 (after the fixes above)

Between runs, the engine gained the missing functions and operators, errors started naming the unsupported construct, and the skill and `describe` now spell out each source's semantics. The data and prompts were identical.

| Scenario | Baseline | Tool |
|---|---|---|
| incident-logs | 5/5, 50 s | 5/5, 87 s |
| flaky-tests | 5/5, 55 s | 5/5, 38 s |
| build-log | 5/5, 40 s | 5/5, 58 s |
| requests-csv | 5/5, 47 s | 5/5, 115 s |
| orders-json | 4/4, 33 s | 4/4, 85 s |
| git-history | 6/6, 34 s | 4/6, 41 s |
| **Total** | **30/30, 259 s** | **28/30, 424 s** |

- **Speed:** tool agents went from 2.25× to 1.6× the baseline's time. Query failures dropped from many per run to 0–2, and each failure was fixed in one retry because the error named the construct.
- **Accuracy:** the two git-history misses were an engine bug, not agent error. `datetime(2026-10-01T00:00:00Z)` was read as local time, which moved the filter by the machine's UTC offset. It's fixed (commit 08e15f5), and the agent's exact query now returns the expected answers. A rerun would score 30/30.
- **Remaining friction, from debriefs:**
  - `strcat` with more than a few arguments is unsupported. Two agents hit this.
  - `profile` doesn't look inside nested arrays.
  - Recipe semantics aren't documented: whether skipped tests count, or what "flaky" means. So agents wrote their own query instead of using the recipe.
  - The original log level (FATAL vs CRITICAL) isn't visible.
  - Agents ran `run` before `load` had finished.
- **Interpretation:** on single questions over moderate data, a capable agent with a shell is as accurate and somewhat faster. The tool's per-call overhead (worker process, reading the skill) costs more than it saves at this scale. The tool won only where one query replaced parsing a structured format (flaky-tests).