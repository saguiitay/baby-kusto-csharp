// Scenario prompts share the same task and grading contract across variants.
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const repo = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..', '..');
// Prefer the precompiled (ReadyToRun) publish output; AKQL_EXE overrides both.
const published = path.join(repo, 'src', 'BabyKusto.Cli', 'bin', 'publish', 'BabyKusto.Cli.exe');
export const exe = process.env.AKQL_EXE ?? (fs.existsSync(published) ? published : path.join(repo, 'src', 'BabyKusto.Cli', 'bin', 'Release', 'net10.0', 'BabyKusto.Cli.exe'));
export const skill = path.join(repo, '.github', 'skills', 'agent-kql', 'SKILL.md');

const variants = {
  baseline: () => `## Tools
Use PowerShell, Node.js, git and other standard command-line tools. Do NOT use agent-kql, BabyKusto.Cli.exe, or any other KQL engine.`,
  tool: (id, guide) => `## Tools
Use agent-kql for the data analysis. It is installed at:
  ${exe}
(the docs call it \`agent-kql\`). Read its skill first: ${guide}
Pass \`--session eval-${id}\` to every agent-kql command so you don't clash with other agents.
Use the shell only to list files, run agent-kql and write the answer file; don't parse or aggregate the data with other scripts.`,
  optional: (id, guide) => `## Tools
Choose standard shell tools (PowerShell, Node.js, git), agent-kql, or a combination. There is no preference.
If using agent-kql, read ${guide} and invoke ${exe} with \`--session eval-${id}\`.`,
};
export const variantNames = Object.keys(variants);

const frame = ({ id, variant, dataDir, outFile, task, schema, guide = skill }) => `# Data analysis task: ${id}

${task.replace(/\{dir\}/g, dataDir)}

${variants[variant](id, guide)}

## Rules
- Only read data under ${dataDir}. Don't modify it. Apart from the tools and guide listed above, don't inspect other files.
- Accuracy matters more than speed: a wrong answer is worse than a slow one. Check your work.
- Write your answer as JSON to ${outFile} with exactly these keys:
${schema}
  "notes": short caveats or assumptions (string)
- Then reply with one line: "done".
`;

const scenario = (id, task, schema) => ({ id, prompt: options => frame({ ...options, id, task, schema }) });

export const scenarios = [
  scenario('incident-logs',
    `The folder {dir} holds two days of service logs (2026-12-21 and 2026-12-22): text logs from the API (including a rotated file) and JSON-lines (Serilog) logs from a background worker. All timestamps are UTC.`,
    `  "totalErrors": number of log entries at ERROR or FATAL level across all files (a multi-line entry such as one with a stack trace counts once),
  "topErrorTemplate": the most frequent error message, with numbers, IDs and GUIDs treated as placeholders (string),
  "topErrorCount": how many entries match that template,
  "firstFatal": UTC timestamp of the earliest FATAL entry, ISO 8601 to the second (e.g. "2026-12-21T08:15:42Z"),
  "timedOutOrders": number of distinct order IDs that had a payment-service timeout error,`),
  scenario('flaky-tests',
    `The folder {dir} holds the test results of the last 6 nightly CI runs of the same test suite.`,
    `  "flakyTests": fully qualified names (Namespace.Class.Method) of tests that passed in at least one run and failed in at least one other run (array of strings),
  "alwaysFailing": fully qualified names of tests that failed in every run (array of strings),
  "slowestByAverage": fully qualified name of the test with the highest average duration across the runs in which it executed,
  "slowestAverageMs": that average duration in milliseconds (number),
  "failedResults": total number of failed test results across all runs,`),
  scenario('build-log',
    `The file {dir}\\build.log is the console output of a failed \`dotnet build\` of a multi-project solution. Some projects target several frameworks. A diagnostic is unique by (file, line, column, code); for NuGet diagnostics without a line, by (file, code).`,
    `  "uniqueWarnings": number of unique warnings,
  "uniqueErrors": number of unique errors,
  "topWarningCode": the warning code with the most unique warnings (e.g. "CS0168"),
  "topWarningCodeCount": its number of unique warnings,
  "projectWithMostWarnings": name of the project (without .csproj) with the most unique warnings,`),
  scenario('requests-csv',
    `The file {dir}\\requests.csv is an HTTP request log (one row per request, timestamps UTC). Rows with an empty status are dropped connections: exclude them from every count. A "5xx" is a status from 500 to 599. "Endpoint" means the path only, regardless of method.`,
    `  "worstEndpoint": among endpoints with at least 10,000 requests, the one with the highest 5xx rate (path string),
  "worstEndpointRatePct": that endpoint's 5xx rate as a percentage, 2 decimals (e.g. 1.23),
  "worstHour": the UTC hour with the most 5xx responses, formatted "yyyy-MM-ddTHH" (e.g. "2026-12-18T07"),
  "worstHourCount": the number of 5xx responses in that hour,
  "usersWith5xx": number of distinct users who received at least one 5xx,`),
  scenario('orders-json',
    `The file {dir}\\orders.json is an export of e-commerce orders. Revenue of an order item is quantity × unitPrice; items without a unit price are excluded from revenue. Only completed orders count.`,
    `  "topCategories": the 3 item categories with the highest revenue from completed orders, highest first (array of strings),
  "topCategoryRevenue": revenue of the first category, 2 decimals,
  "itemsMissingPrice": number of items in completed orders that have no unit price,
  "topCountry": customer country code with the highest revenue from completed orders,`),
  scenario('service-triage',
    `The folder {dir} holds 3 days of data from an online shop (timestamps UTC): requests.csv (one row per HTTP request, with the service and its deployed version), deploys.json (every deployment) and app.log (the services' text log). Rows with an empty status are dropped connections: exclude them everywhere. A "5xx" is a status from 500 to 599. Service names are case-insensitive. A log entry's level is the word after its timestamp; stack-trace lines belong to the entry above them.`,
    `  "validRequests": number of requests with a status,
  "overall5xxRatePct": overall 5xx rate as a percentage, 2 decimals,
  "worstService": the service (lowercase) with the highest 5xx rate,
  "worstVersion": the version of that service with the highest 5xx rate,
  "worstVersionAuthor": the author of the deployment of that version (from deploys.json),
  "avgCheckoutLatencyMs": average latencyMs of /api/checkout requests with a 2xx status, 1 decimal,
  "topExceptionType": the exception type (e.g. "System.FooException") that appears in the most ERROR entries of app.log,
  "worstHour": the UTC hour with the most 5xx responses, formatted "yyyy-MM-ddTHH",
  "errorLogsInWorstHour": number of ERROR entries in app.log during that hour,`),
  scenario('git-history',
    `The folder {dir}\\repo is a git repository. Consider only the main branch history and only non-merge commits made on or after 2026-10-01T00:00:00Z. Identify people by author name.`,
    `  "nonMergeCommits": number of such commits,
  "topAuthor": the author name with the most such commits,
  "topAuthorCommits": that author's number of commits,
  "mostChangedFile": the file path (as in the repo, forward slashes) changed in the most such commits,
  "mostChangedFileCommits": that number of commits,
  "mostLinesAddedAuthor": the author name with the most lines added in such commits (ignore binary files),`),
  scenario('audit-window',
    `In {dir}\\audit.jsonl, consider deny outcomes (any casing) from 2026-11-01 00:30 UTC inclusive to 01:30 UTC exclusive.`,
    `  "denied": number of such events,
  "users": distinct actor users in these events,
  "frequent": number of those users denied at least 25 times,`),
  scenario('ci-regression',
    `Compare {dir}\\before.csv and {dir}\\after.csv. Only consider passing runs and jobs present in both periods. Compare per-job mean duration in milliseconds (after minus before).`,
    `  "slowestChange": job with the largest increase,
  "increaseMs": that increase rounded to the nearest whole millisecond,
  "regressions": number of jobs whose unrounded increase exceeded 100 ms,`),
  scenario('payment-revisions',
    `In {dir}\\payments.csv use only the highest revision of each payment. Count only payments whose final state is paid and whose customer is listed in {dir}\\customers.csv in the EU region.`,
    `  "paid": qualifying payment count,
  "cents": total qualifying amount in cents,
  "buyers": distinct qualifying customers,`),
  scenario('small-stock',
    `Use {dir}\\stock.csv. Consider only East warehouse items with units below target.`,
    `  "low": number of such items,
  "needed": total additional units needed to bring these items to target,`),
];
