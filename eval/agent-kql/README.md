# Agent KQL evaluation harness

Measures whether coding agents answer data questions better or faster with agent-kql than with a plain shell.

Each scenario has seeded data and a known answer key. Compare **baseline** (shell only), **tool** (required agent-kql) and **optional** (free choice). The last four scenarios are holdouts from recipe development.

| Scenario | Data | Traps |
|---|---|---|
| `incident-logs` | 33 MB of text and Serilog JSON logs, including a rotated file | stack traces, "error" inside INFO lines, top template only in the JSON log |
| `flaky-tests` | 6 TRX runs × 600 tests, plus a coverage XML | a 41 s outlier that tops `max` but not the average; skipped tests |
| `build-log` | MSBuild output with node prefixes and multi-targeted projects | each warning printed per framework and repeated in the summary |
| `requests-csv` | 1.5M-row, 97 MB CSV | dropped rows with an empty status; a rare endpoint with a high error rate |
| `orders-json` | 32 MB nested JSON export | inconsistent status casing; items with no price |
| `git-history` | generated repo with merges and a binary file | one author under two emails; merge commits |
| `service-triage` | 400k-row CSV, deploy JSON and a 160k-entry text log | 9 questions across sources; a bad deploy; `error` in INFO lines; mixed-case service names |
| `audit-window` | 120k nested JSONL events | half-open time window, case variation, per-user thresholds |
| `ci-regression` | before/after job timings | failed runs, unmatched jobs, rounding order |
| `payment-revisions` | payment history and customer CSVs | shuffled revisions, changed amounts, missing customers |
| `small-stock` | 100 CSV rows | quoted commas, per-item shortfalls, tool startup overhead |

## Run

```powershell
dotnet publish src\BabyKusto.Cli -c Release -r win-x64 -o src\BabyKusto.Cli\bin\publish   # precompiled; prompts use it
$root = Join-Path $env:TEMP "akql-haiku-$([guid]::NewGuid())"
$model = 'claude-haiku-4.5'
node eval\agent-kql\generate.mjs $root
node eval\agent-kql\run.mjs $root $model     # dry run: 33 sessions, no model calls
```

**Live runs incur model charges and preapprove shell and write tools.** Use a disposable, isolated Windows environment with PowerShell 7, Node 22+, Git and authenticated Copilot CLI supporting `--usage-output-file` and `--sandbox`. The runner enables command sandboxing and grants access to the trial's fixture, trace and cache directories plus the CLI directory for KQL variants. Keep logs private. Use a fresh empty root per model, the same published binary and skill, and no globally configured KQL tools. Set `AKQL_EVAL_ONLY=a,b` before generation for a subset.

```powershell
node eval\agent-kql\run.mjs $root $model --execute
node eval\agent-kql\grade.mjs $root
# Optional: two additional trials per arm for just these tasks (12 more sessions).
node eval\agent-kql\run.mjs $root $model --repeat small-stock,audit-window --count 2 --execute
node eval\agent-kql\grade.mjs $root
```

The runner rotates variant order, uses fresh working and cache directories per trial, and saves the prompt, log, status, usage and CLI traces under `runs`. Rerun without `--repeat` to resume unstarted trials. Inspect failed sessions before resuming; completed sessions are never overwritten. `AKQL_TRACE_DIR` records CLI command names, elapsed time, exit status, UTF-8 response bytes and file-cache hits, not query text or data.

`results.json` separates first-trial totals from repeat statistics (mean and sample standard deviation including trial one). AIU and wall seconds per correct field include the cost of failures. `completePct` counts fully correct scenarios. Missing usage and zero-denominator ratios are null. Token totals use model metrics only, not the overlapping agent breakdown. Cached input is part of input. `kqlSeconds` measures the union of CLI execution intervals; other wall time includes model work, shell commands, startup and waiting, not just reasoning.

Adoption means at least one `run`, `query` or `recipe`, even if unsuccessful. First-query success is exit code zero among adopters, not answer correctness. A retry is a subsequent query following a failed one. Discovery calls count toward CLI totals but not adoption. Review flagged protocol violations before interpreting comparisons. Manual prompts and `grade.mjs ROOT timings.json` remain available; legacy `cost` is not assumed to be AIU.

### Capability replay (no model)

```powershell
node eval\agent-kql\grade.mjs $root --replay
```

Runs one fixed CLI batch per generated scenario with a fresh cache, checks the same answer key, and reports milliseconds and response characters. It exits nonzero on mismatches, warnings or incomplete reads. It does not write agent answers or replace `results.json`. Set `AKQL_EXE` to test another published executable.

This measures what the tool can answer, not whether an agent writes the right query. Keep the reference queries and answer key out of agent prompts. Compare actual agent calls, retries, tokens and cost separately.

## Results, 2026-12-25 (three variants)

Published CLI `7d288a1`, sandboxed runner `9f92bd0`. One session per model, scenario and variant; 66 complete billing records. The two models ran concurrently, each running its own 33 sessions sequentially. Times sum wall seconds per variant. Cached reads are included in input. Earlier runs used different tasks and execution conditions.

| Model | Variant | Correct | Perfect tasks | Input | Cached reads | Output | AI credits | Seconds | Credits/correct |
|---|---|---:|---:|---:|---:|---:|---:|---:|---:|
| Haiku 4.5 | Baseline | 47/50 | 9/11 | 5,445,305 | 5,151,344 | 56,279 | 116.38 | 1,173 | 2.48 |
| Haiku 4.5 | Required | 41/50 | 8/11 | 9,963,741 | 9,688,764 | 69,557 | 166.01 | 2,011 | 4.05 |
| Haiku 4.5 | Optional | 42/50 | 6/11 | 6,032,904 | 5,772,441 | 50,664 | 115.59 | 1,538 | 2.75 |
| Opus 5.5 | Baseline | 50/50 | 11/11 | 3,539,602 | 3,250,031 | 26,385 | 262.54 | 705 | 5.25 |
| Opus 5.5 | Required | 50/50 | 11/11 | 4,075,933 | 3,826,969 | 24,570 | 250.14 | 765 | 5.00 |
| Opus 5.5 | Optional | 50/50 | 11/11 | 3,335,047 | 3,085,457 | 28,930 | 244.35 | 683 | 4.89 |

Haiku attempted the CLI in seven optional tasks but executed queries in four. Opus never invoked it voluntarily. Required Haiku sessions for `service-triage` and `ci-regression` hit permission denials before the executable started. The table retains both as assigned. Excluding those tasks from every Haiku variant gives baseline 35/38 (89.77 credits, 902 s), required 32/38 (128.50 credits, 1,422 s), optional 31/38 (96.34 credits, 1,353 s).

Haiku's first query succeeded in 3/9 required sessions that reached the CLI, versus 9/11 for Opus. Haiku issued 113 queries (38 failed, no recipes); Opus issued 40 (9 failed, 3 recipes). Recorded CLI work accounted for 48 s and 29 s respectively. Remaining time includes model, shell, waiting and startup overhead. Haiku's largest accuracy loss was Git history (6/6 baseline, 2/6 required). The audit prompt did not explicitly request a numeric user count; Haiku returned a list in baseline and optional, scored incorrect by the numeric key.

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

## Results, 2026-12-25: cheap vs high-capability models, with tokens and cost

The tool was made lighter between runs:
- Queries run in-process instead of a child worker.
- Builds are precompiled (ReadyToRun).
- KQL batches (`q1; q2`) answer several questions in one call.
- The skill shrank from 8.2 KB to 4.9 KB.

A small query now takes about 0.35 s, down from about 1 s. The new multi-question `service-triage` scenario was added. Each model ran all 7 scenarios in both variants. Tokens and cost come from the agent runner's usage log; cost is in its billing unit (AIU).

| Model | Variant | Correct | Time | Input tokens | Output tokens | Cost |
|---|---|---|---|---|---|---|
| claude-haiku-4.5 | baseline | 33/39 (85%) | 1101 s | 3.78M | 39.1k | 95.1 |
| claude-haiku-4.5 | **tool** | **39/39 (100%)** | **825 s** | 3.86M | **22.3k** | **87.0** |
| claude-opus-5.5 | baseline | 39/39 (100%) | 267 s | 2.20M | 17.0k | 129.6 |
| claude-opus-5.5 | tool | 39/39 (100%) | 502 s | 2.76M | 16.0k | 148.0 |

- **The cheap model gains accuracy, speed and cost.** Without the tool, Haiku missed 6 answers in 3 scenarios:
  - incident-logs: counted every line containing "error", not entries at ERROR level.
  - orders-json: missed the case-variant `Completed` statuses.
  - build-log: one duplicate warning wasn't removed.

  With the tool it missed none, finished 25% faster, wrote 43% fewer output tokens, and cost 9% less.
- **Haiku with the tool matched Opus's accuracy at 67% of Opus's baseline cost** (87.0 vs 129.6), but took about 3× as long.
- **The high-capability model doesn't benefit.** Opus was already perfect with a shell, and was 1.9× slower and 14% more expensive with the tool. Its baseline wins come from writing one streaming script per task. The tool is slowest where a query rescans a large CSV several times (requests-csv: 166 s vs 37 s).
- **Where the tool won for both models:** flaky-tests and build-log, where the tool's source already handles a messy format (TRX, MSBuild output).