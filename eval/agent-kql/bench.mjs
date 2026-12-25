// Times typical agent-kql calls over the eval datasets, to track engine and source performance.
// Usage: node bench.mjs [dataRoot] [runs]
//   dataRoot: a generate.mjs root (default %TEMP%/akql-bench); generate it with
//             AKQL_EVAL_ONLY=requests-csv,service-triage,incident-logs,orders-json node generate.mjs <root>
//   AKQL_EXE overrides the executable (default: the ReadyToRun publish output).
import { execFileSync } from 'node:child_process';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const repo = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..', '..');
const root = path.resolve(process.argv[2] ?? path.join(os.tmpdir(), 'akql-bench'));
const runs = Number(process.argv[3] ?? 3);
const exe = process.env.AKQL_EXE ?? path.join(repo, 'src', 'BabyKusto.Cli', 'bin', 'publish', 'BabyKusto.Cli.exe');
const d = (...p) => path.join(root, 'data', ...p);

const csv = `R=${d('requests-csv', 'requests.csv')}`;
const triage = [`Req=${d('service-triage', 'requests.csv')}`, `Dep=${d('service-triage', 'deploys.json')}`, `Log=log:${d('service-triage', 'app.log')}`];
const cases = [
  ['csv: count', ['run', 'R | count', csv]],
  ['csv: 5xx rate by endpoint', ['run', "R | where isnotnull(status) | summarize total=count(), errors=countif(status between (500 .. 599)) by endpoint | extend pct=round(100.0*errors/total, 2) | top 3 by pct desc", csv]],
  ['csv: 5xx per hour + dcount users', ['run', 'R | where status >= 500 | summarize n=count(), users=dcount(userId) by bin(timestamp, 1h) | top 3 by n desc', csv]],
  ['csv: filter + top rows', ['run', "R | where endpoint == '/api/payments/capture' and latencyMs > 1500 | top 5 by latencyMs desc", csv]],
  ['csv: 3-statement batch', ['run', 'R | count; R | summarize dcount(userId); R | summarize avg(latencyMs) by region', csv]],
  ['csv: profile', ['profile', d('requests-csv', 'requests.csv')]],
  ['logs: errors by pattern', ['run', "L | where level in ('error', 'critical') | summarize n=count() by pattern | top 3 by n desc", `L=log:${path.join(d('incident-logs'), '*')}`]],
  ['json: revenue by category', ['run', "O | where tolower(status) == 'completed' | mv-expand item=items | extend price=todouble(item.unitPrice), qty=tolong(item.quantity), cat=tostring(item.category) | where isnotnull(price) | summarize revenue=sum(price*qty) by cat | top 3 by revenue desc", `O=${d('orders-json', 'orders.json')}`]],
  ['triage: 6-statement batch', ['run', [
    'let R = Req | where isnotnull(status) | extend svc = tolower(service), is5xx = status between (500 .. 599);',
    'R | summarize valid = count(), pct = round(100.0 * countif(is5xx) / count(), 2);',
    'R | summarize rate = 1.0 * countif(is5xx) / count() by svc, version | top 3 by rate desc;',
    "R | where endpoint == '/api/checkout' and status between (200 .. 299) | summarize avg(latencyMs);",
    "Log | where level == 'error' | extend ex = extract(@'(\\w+(\\.\\w+)*Exception)', 1, message) | summarize n = count() by ex | top 1 by n desc;",
    'Dep | count',
  ].join('\n'), ...triage]],
];

// Each case starts with an empty cache: "cold" is the first call (parses the files and writes the
// cache), "warm" the median of the next runs (what repeated agent calls on the same files see).
const home = fs.mkdtempSync(path.join(os.tmpdir(), 'akql-bench-home-'));
const env = { ...process.env, AGENT_KQL_HOME: home };
const time = (args) => {
  const start = process.hrtime.bigint();
  try { execFileSync(exe, args, { stdio: ['ignore', 'pipe', 'pipe'], maxBuffer: 1 << 26, env }); }
  catch (e) { return { error: (e.stderr?.toString() || e.message).slice(0, 300) }; }
  return { ms: Number(process.hrtime.bigint() - start) / 1e6 };
};

const results = [];
for (const [name, args] of cases) {
  fs.rmSync(path.join(home, 'cache'), { recursive: true, force: true });
  const cold = time(args);
  const times = [];
  let error = cold.error;
  for (let i = 0; i < runs && !error; i++) { const r = time(args); if (r.error) error = r.error; else times.push(r.ms); }
  times.sort((a, b) => a - b);
  results.push(error
    ? { case: name, coldMs: 'ERROR', warmMs: 'ERROR' }
    : { case: name, coldMs: Math.round(cold.ms), warmMs: Math.round(times[Math.floor(times.length / 2)]) });
  if (error) console.error(`${name}: ${error}`);
}
fs.rmSync(home, { recursive: true, force: true });
console.table(results);
for (const key of ['coldMs', 'warmMs']) {
  const total = results.reduce((s, r) => s + (typeof r[key] === 'number' ? r[key] : 0), 0);
  console.log(`total ${key.replace('Ms', '')}: ${(total / 1000).toFixed(1)} s`);
}
if (process.env.AKQL_BENCH_OUT) fs.writeFileSync(process.env.AKQL_BENCH_OUT, JSON.stringify(results, null, 2));