// Generates the agent-kql evaluation datasets, prompts and answer key.
// Usage: node generate.mjs [root]   (default: %TEMP%/akql-eval)
// Everything is seeded, so the same root always gets the same data and answers.
import fs from 'node:fs';
import path from 'node:path';
import os from 'node:os';
import { execFileSync } from 'node:child_process';
import { scenarios, variantNames } from './scenarios.mjs';

const root = path.resolve(process.argv[2] ?? path.join(os.tmpdir(), 'akql-eval'));
if (fs.existsSync(root) && fs.readdirSync(root).length) throw new Error(`Use an empty evaluation directory: ${root}`);
for (const d of ['data', 'key', 'out', 'prompts']) fs.mkdirSync(path.join(root, d), { recursive: true });

// ---------- helpers ----------
function rng(seed) {
  let a = seed >>> 0;
  const next = () => {
    a = (a + 0x6d2b79f5) >>> 0;
    let t = a;
    t = Math.imul(t ^ (t >>> 15), t | 1);
    t ^= t + Math.imul(t ^ (t >>> 7), t | 61);
    return ((t ^ (t >>> 14)) >>> 0) / 4294967296;
  };
  const int = (lo, hi) => lo + Math.floor(next() * (hi - lo + 1));
  const pick = (arr) => arr[Math.floor(next() * arr.length)];
  const hex = (n) => Array.from({ length: n }, () => '0123456789abcdef'[int(0, 15)]).join('');
  const guid = () => `${hex(8)}-${hex(4)}-4${hex(3)}-${'89ab'[int(0, 3)]}${hex(3)}-${hex(12)}`;
  const weighted = (pairs) => {
    const total = pairs.reduce((s, p) => s + p[1], 0);
    let r = next() * total;
    for (const [v, w] of pairs) if ((r -= w) < 0) return v;
    return pairs[pairs.length - 1][0];
  };
  const shuffle = (arr) => { for (let i = arr.length - 1; i > 0; i--) { const j = int(0, i); [arr[i], arr[j]] = [arr[j], arr[i]]; } return arr; };
  return { next, int, pick, hex, guid, weighted, shuffle };
}

const pad = (n, w = 2) => String(n).padStart(w, '0');
const isoSec = (ms) => new Date(ms).toISOString().slice(0, 19) + 'Z';
const textTs = (ms) => { const d = new Date(ms); return `${d.getUTCFullYear()}-${pad(d.getUTCMonth() + 1)}-${pad(d.getUTCDate())} ${pad(d.getUTCHours())}:${pad(d.getUTCMinutes())}:${pad(d.getUTCSeconds())},${pad(d.getUTCMilliseconds(), 3)}`; };

class Writer {
  constructor(file) { this.fd = fs.openSync(file, 'w'); this.buf = []; this.size = 0; }
  line(s) { this.buf.push(s); this.size += s.length; if (this.size > 1 << 20) this.flush(); }
  flush() { if (this.buf.length) fs.writeSync(this.fd, this.buf.join('\n') + '\n'); this.buf = []; this.size = 0; }
  close() { this.flush(); fs.closeSync(this.fd); }
}

function assertMargin(label, sorted, key) {
  if (sorted.length > 1 && sorted[0][key] === sorted[1][key]) throw new Error(`Tie in ${label}; change the seed.`);
}

const answers = {};

// ---------- 1. incident logs ----------
function genLogs(dir) {
  const r = rng(101);
  const day1 = Date.UTC(2026, 11, 21), day2 = Date.UTC(2026, 11, 22), day3 = Date.UTC(2026, 11, 23);
  const orderPool = Array.from({ length: 1300 }, () => r.guid());
  const timedOutOrders = new Set();
  const fatalTimes = [];
  const loggers = ['Api.OrdersController', 'Api.CheckoutController', 'Payments.PaymentClient', 'Data.OrderRepository', 'Api.HealthCheck'];

  const textEvent = (kind) => {
    switch (kind) {
      case 'timeout': {
        const order = r.pick(orderPool); timedOutOrders.add(order);
        const lines = [`ERROR [${r.int(3, 40)}] Payments.PaymentClient - Timeout calling payment-service after ${r.int(3000, 3200)} ms (order ${order})`];
        if (r.next() < 0.5) lines.push('System.TimeoutException: The operation has timed out.',
          '   at Payments.Client.PaymentClient.SendAsync(PaymentRequest request) in C:\\src\\Payments\\PaymentClient.cs:line 88',
          '   at Payments.ErrorPolicy.ExecuteAsync[T](Func`1 action) in C:\\src\\Payments\\ErrorPolicy.cs:line 41');
        return lines;
      }
      case 'deadlock': return [`ERROR [${r.int(3, 40)}] Data.OrderRepository - Database deadlock detected, transaction ${r.int(100000, 999999)} rolled back`];
      case 'fatal': return [`FATAL [1] Api.Program - Unhandled exception, process terminating`, 'System.OutOfMemoryException: Insufficient memory to continue the execution of the program.', '   at Api.Program.Main(String[] args)'];
      case 'warn': return [`WARN  [${r.int(3, 40)}] Payments.PaymentClient - Retrying after transient error (attempt ${r.int(1, 3)})`];
      case 'debug': return [`DEBUG [${r.int(3, 40)}] ${r.pick(loggers)} - Cache lookup for key orders:${r.int(1, 99999)} took ${r.int(0, 4)} ms`];
      default: return [r.next() < 0.3
        ? `INFO  [${r.int(3, 40)}] Api.OrdersController - Request GET /api/orders/${r.int(1, 99999)} completed in ${r.int(5, 900)} ms with 0 errors`
        : `INFO  [${r.int(3, 40)}] ${r.pick(loggers)} - Request ${r.pick(['GET', 'POST'])} /api/${r.pick(['orders', 'checkout', 'health', 'cart'])} completed in ${r.int(5, 900)} ms`];
    }
  };

  const writeText = (file, start, end, counts, infoCount) => {
    const events = [];
    for (const [kind, n] of Object.entries(counts)) for (let i = 0; i < n; i++) events.push(kind);
    for (let i = 0; i < infoCount; i++) events.push(r.next() < 0.1 ? 'warn' : r.next() < 0.2 ? 'debug' : 'info');
    const times = events.map(() => r.int(start, end - 1)).sort((a, b) => a - b);
    r.shuffle(events);
    const w = new Writer(path.join(dir, file));
    events.forEach((kind, i) => {
      if (kind === 'fatal') fatalTimes.push(times[i]);
      const lines = textEvent(kind);
      w.line(`${textTs(times[i])} ${lines[0]}`);
      for (const l of lines.slice(1)) w.line(l);
    });
    w.close();
  };

  writeText('api.2026-12-21.log', day1, day2, { timeout: 900, deadlock: 500, fatal: 1 }, 110000);
  writeText('api.log', day2, day3, { timeout: 750, deadlock: 600, fatal: 2 }, 120000);

  const jsonEvents = [];
  for (let i = 0; i < 1720; i++) jsonEvents.push('process');
  for (let i = 0; i < 300; i++) jsonEvents.push('ack');
  for (let i = 0; i < 2; i++) jsonEvents.push('fatal');
  for (let i = 0; i < 60000; i++) jsonEvents.push('info');
  const jt = jsonEvents.map(() => r.int(day1, day3 - 1)).sort((a, b) => a - b);
  r.shuffle(jsonEvents);
  const w = new Writer(path.join(dir, 'worker.jsonl'));
  jsonEvents.forEach((kind, i) => {
    const t = new Date(jt[i]).toISOString().replace('Z', '1234Z');
    let o;
    if (kind === 'process') o = { '@t': t, '@mt': 'Failed to process message {MessageId} from queue {Queue}', '@l': 'Error', '@x': 'System.InvalidOperationException: Message payload could not be deserialized.\n   at Worker.Handlers.OrderHandler.HandleAsync(Message m)', MessageId: r.guid(), Queue: 'orders' };
    else if (kind === 'ack') o = { '@t': t, '@mt': 'Failed to acknowledge message {MessageId}', '@l': 'Error', MessageId: r.guid() };
    else if (kind === 'fatal') { fatalTimes.push(jt[i]); o = { '@t': t, '@mt': 'Worker crashed: {Reason}', '@l': 'Fatal', Reason: 'Broker connection lost' }; }
    else o = { '@t': t, '@mt': 'Processed message {MessageId} in {Elapsed} ms', MessageId: r.guid(), Elapsed: r.int(1, 400) };
    w.line(JSON.stringify(o));
  });
  w.close();

  return {
    totalErrors: { value: 900 + 500 + 1 + 750 + 600 + 2 + 1720 + 300 + 2, type: 'number' },
    topErrorTemplate: { value: 'failed to process message', type: 'contains' },
    topErrorCount: { value: 1720, type: 'number' },
    firstFatal: { value: isoSec(Math.min(...fatalTimes)), type: 'timestamp' },
    timedOutOrders: { value: timedOutOrders.size, type: 'number' },
  };
}

// ---------- 2. flaky tests ----------
function genTests(dir) {
  const r = rng(202);
  const namespaces = ['Contoso.Orders.Tests', 'Contoso.Payments.Tests', 'Contoso.Inventory.Tests'];
  const verbs = ['Creates', 'Rejects', 'Updates', 'Cancels', 'Refunds', 'Validates', 'Reserves', 'Releases', 'Calculates', 'Serializes'];
  const nouns = ['Order', 'Payment', 'Invoice', 'Stock', 'Customer', 'Discount', 'Shipment', 'Cart', 'Coupon', 'Refund'];
  const conds = ['WhenValid', 'WhenMissingId', 'WhenExpired', 'WithZeroQuantity', 'WithLargeAmount', 'Concurrently'];
  const tests = new Map();
  while (tests.size < 600) {
    const ns = r.pick(namespaces);
    const cls = `${r.pick(nouns)}ServiceTests`;
    const m = `${r.pick(verbs)}${r.pick(nouns)}_${r.pick(conds)}`;
    const full = `${ns}.${cls}.${m}`;
    if (!tests.has(full)) tests.set(full, { ns, cls, m, full, id: r.guid() });
  }
  const all = [...tests.values()];
  const runs = 6;
  const picks = r.shuffle([...all]);
  const flaky = picks.slice(0, 7);
  const broken = picks.slice(7, 9);
  const skipped = picks.slice(9, 12);
  const slow = picks[12];
  const spiky = picks[13];
  const flakyFails = new Map(flaky.map((t) => {
    const k = r.int(1, 3);
    return [t.full, new Set(r.shuffle([0, 1, 2, 3, 4, 5]).slice(0, k))];
  }));

  const durations = new Map();
  let failedResults = 0;
  const xmlEsc = (s) => s.replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;').replace(/"/g, '&quot;');
  const dur = (ms) => { const s = ms / 1000; const h = 0, mi = Math.floor(s / 60), sec = s - mi * 60; return `${pad(h)}:${pad(mi)}:${sec.toFixed(7).padStart(10, '0')}`; };

  for (let run = 0; run < runs; run++) {
    let t = Date.UTC(2026, 11, 15 + run, 2, 0, 0);
    const results = [], counters = { total: 0, passed: 0, failed: 0, notExecuted: 0 };
    for (const test of all) {
      let outcome = 'Passed';
      if (skipped.includes(test)) outcome = 'NotExecuted';
      else if (broken.includes(test) || flakyFails.get(test.full)?.has(run)) outcome = 'Failed';
      let ms = r.int(2, 400);
      if (test === slow) ms = r.int(7600, 8400);
      if (test === spiky) ms = run === 4 ? 41000 : r.int(100, 200);
      if (outcome === 'NotExecuted') ms = 0;
      else { const d = durations.get(test.full) ?? []; d.push(ms); durations.set(test.full, d); }
      if (outcome === 'Failed') failedResults++;
      counters.total++; counters[outcome === 'Passed' ? 'passed' : outcome === 'Failed' ? 'failed' : 'notExecuted']++;
      const start = new Date(t).toISOString(); t += ms; const end = new Date(t).toISOString();
      const err = outcome === 'Failed'
        ? `<Output><ErrorInfo><Message>${xmlEsc(broken.includes(test) ? 'Assert.Equal() Failure: Expected 42, Actual 0' : 'System.TimeoutException : Timed out waiting for the test server after 5000 ms')}</Message><StackTrace>${xmlEsc(`   at ${test.ns}.${test.cls}.${test.m}() in C:\\src\\tests\\${test.cls}.cs:line ${r.int(20, 300)}`)}</StackTrace></ErrorInfo></Output>`
        : outcome === 'NotExecuted' ? '<Output><StdOut>Skipped: Requires a live payment sandbox</StdOut></Output>' : '';
      results.push(`    <UnitTestResult executionId="${r.guid()}" testId="${test.id}" testName="${test.full}" computerName="BUILD-AGENT-07" duration="${dur(ms)}" startTime="${start}" endTime="${end}" testType="13cdc9d9-ddb5-4fa4-a97d-d965ccfc6d4b" outcome="${outcome}" testListId="8c84fa94-04c1-424b-9868-57a2d4851a1d" relativeResultsDirectory="${r.guid()}">${err}</UnitTestResult>`);
    }
    const defs = all.map((x) => `    <UnitTest name="${x.full}" storage="c:\\src\\tests\\bin\\release\\net10.0\\${x.ns.toLowerCase()}.dll" id="${x.id}"><Execution id="${r.guid()}" /><TestMethod codeBase="C:\\src\\tests\\bin\\Release\\net10.0\\${x.ns}.dll" adapterTypeName="executor://xunit/VsTestRunner2/netcoreapp" className="${x.ns}.${x.cls}" name="${x.m}" /></UnitTest>`);
    const xml = `<?xml version="1.0" encoding="utf-8"?>
<TestRun id="${r.guid()}" name="builder@BUILD-AGENT-07 2026-12-${15 + run} 02:00:00" xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
  <Times creation="${new Date(Date.UTC(2026, 11, 15 + run, 2)).toISOString()}" start="${new Date(Date.UTC(2026, 11, 15 + run, 2)).toISOString()}" finish="${new Date(t).toISOString()}" />
  <Results>
${results.join('\n')}
  </Results>
  <TestDefinitions>
${defs.join('\n')}
  </TestDefinitions>
  <ResultSummary outcome="Failed"><Counters total="${counters.total}" executed="${counters.total - counters.notExecuted}" passed="${counters.passed}" failed="${counters.failed}" error="0" timeout="0" aborted="0" inconclusive="0" passedButRunAborted="0" notRunnable="0" notExecuted="${counters.notExecuted}" disconnected="0" warning="0" completed="0" inProgress="0" pending="0" /></ResultSummary>
</TestRun>
`;
    fs.writeFileSync(path.join(dir, `run-${pad(run + 1)}.trx`), xml);
  }
  fs.writeFileSync(path.join(dir, 'coverage.cobertura.xml'), `<?xml version="1.0"?>\n<coverage line-rate="0.81" branch-rate="0.66" version="1.9"><packages><package name="Contoso.Orders" line-rate="0.84" /></packages></coverage>\n`);

  const avgs = [...durations.entries()].map(([k, v]) => ({ k, avg: v.reduce((a, b) => a + b, 0) / v.length })).sort((a, b) => b.avg - a.avg);
  if (avgs[0].k !== slow.full) throw new Error('slow test is not the slowest');
  return {
    flakyTests: { value: flaky.map((t) => t.full), type: 'set' },
    alwaysFailing: { value: broken.map((t) => t.full), type: 'set' },
    slowestByAverage: { value: slow.full, type: 'string' },
    slowestAverageMs: { value: Math.round(avgs[0].avg), type: 'number', tolerance: 2 },
    failedResults: { value: failedResults, type: 'number' },
  };
}

// ---------- 3. build log ----------
function genBuild(dir) {
  const r = rng(303);
  const projects = [
    { name: 'Contoso.Core', tfms: ['net8.0', 'net10.0'] }, { name: 'Contoso.Orders', tfms: ['net10.0'] },
    { name: 'Contoso.Payments', tfms: ['net8.0', 'net10.0'] }, { name: 'Contoso.Inventory', tfms: ['net10.0'] },
    { name: 'Contoso.Api', tfms: ['net10.0'] }, { name: 'Contoso.Worker', tfms: ['net10.0'] },
    { name: 'Contoso.Shared', tfms: ['netstandard2.0'] }, { name: 'Contoso.Tests', tfms: ['net10.0'] },
  ];
  const codes = {
    CS8618: () => `Non-nullable property '${r.pick(['Name', 'Id', 'Customer', 'Items', 'Status'])}' must contain a non-null value when exiting constructor. Consider adding the 'required' modifier or declaring the property as nullable.`,
    CS0168: () => `The variable '${r.pick(['ex', 'e', 'result', 'tmp'])}' is declared but never used`,
    CS1998: () => 'This async method lacks \'await\' operators and will run synchronously. Consider using the \'await\' operator to await non-blocking API calls, or \'await Task.Run(...)\' to do CPU-bound work on a background thread.',
    CA1822: () => `Member '${r.pick(['Validate', 'Map', 'Format', 'Compute'])}' does not access instance data and can be marked as static`,
    CA2007: () => 'Consider calling ConfigureAwait on the awaited task',
    CS0618: () => `'${r.pick(['HttpClientHandler.ServerCertificateCustomValidationCallback', 'WebClient', 'Rfc2898DeriveBytes.Rfc2898DeriveBytes(string, byte[])'])}' is obsolete`,
  };
  const weights = { 'Contoso.Core': { CS8618: 9, CA2007: 12, CA1822: 4 }, 'Contoso.Orders': { CS8618: 15, CS1998: 5, CA1822: 6 }, 'Contoso.Payments': { CA2007: 15, CS0618: 3, CS0168: 2 },
    'Contoso.Inventory': { CS8618: 6, CS0168: 3 }, 'Contoso.Api': { CS1998: 7, CA1822: 5, CS8618: 4 }, 'Contoso.Worker': { CA2007: 6, CS0168: 1 }, 'Contoso.Shared': { CS8618: 3 }, 'Contoso.Tests': { CS1998: 9, CS0168: 4 } };
  const diags = [];
  const keys = new Set();
  for (const p of projects) {
    for (const [code, n] of Object.entries(weights[p.name])) {
      for (let i = 0; i < n; i++) {
        let d;
        do d = { p, code, sev: 'warning', file: `C:\\src\\${p.name}\\${r.pick(['Services', 'Models', 'Handlers', 'Infrastructure'])}\\${r.pick(['Order', 'Payment', 'Stock', 'Customer', 'Report', 'Queue'])}${r.pick(['Service', 'Model', 'Handler', 'Client'])}.cs`, line: r.int(10, 400), col: r.int(5, 40), msg: codes[code]() };
        while (keys.has(`${d.file}|${d.line}|${d.col}|${d.code}`));
        keys.add(`${d.file}|${d.line}|${d.col}|${d.code}`); diags.push(d);
      }
    }
  }
  const api = projects.find((p) => p.name === 'Contoso.Api');
  diags.push({ p: api, code: 'NU1603', sev: 'warning', file: `C:\\src\\Contoso.Api\\Contoso.Api.csproj`, nuget: true, msg: 'Contoso.Api depends on Polly (>= 8.0.1) but Polly 8.0.1 was not found. An approximate best match of Polly 8.1.0 was resolved.' });
  const inv = projects.find((p) => p.name === 'Contoso.Inventory');
  for (const [line, col, code, msg] of [[77, 21, 'CS1061', `'Stock' does not contain a definition for 'Reserve' and no accessible extension method 'Reserve' accepting a first argument of type 'Stock' could be found (are you missing a using directive or an assembly reference?)`], [12, 7, 'CS0246', `The type or namespace name 'IStockClock' could not be found (are you missing a using directive or an assembly reference?)`], [140, 13, 'CS1061', `'Stock' does not contain a definition for 'Release' and no accessible extension method 'Release' accepting a first argument of type 'Stock' could be found (are you missing a using directive or an assembly reference?)`]])
    diags.push({ p: inv, code, sev: 'error', file: `C:\\src\\Contoso.Inventory\\Services\\StockService.cs`, line, col, msg });

  const fmt = (d, tfm) => {
    const proj = `C:\\src\\${d.p.name}\\${d.p.name}.csproj${d.p.tfms.length > 1 ? `::TargetFramework=${tfm}` : ''}`;
    if (d.nuget) return `${d.file} : ${d.sev} ${d.code}: ${d.msg} [C:\\src\\Contoso.sln]`;
    return `${d.file}(${d.line},${d.col}): ${d.sev} ${d.code}: ${d.msg} [${proj}]`;
  };
  const lines = ['MSBuild version 17.14.8+a7a4d5af0 for .NET', '  Determining projects to restore...'];
  const printed = [];
  for (const d of diags.filter((x) => x.nuget)) { lines.push(fmt(d)); printed.push(fmt(d)); }
  projects.forEach((p, i) => lines.push(`  Restored C:\\src\\${p.name}\\${p.name}.csproj (in ${r.int(80, 900)} ms).`));
  lines.push('  Skipping analyzer warnings for generated code in obj/ (GeneratedCodeAnalysisFlags.None)');
  projects.forEach((p, i) => {
    for (const tfm of p.tfms) {
      const node = i + 2 + (tfm === 'net8.0' ? 10 : 0);
      for (let k = 0; k < r.int(20, 60); k++) lines.push(`${node}>  ${r.pick(['_CopyFilesMarkedCopyLocal:', 'CoreCompile:', 'GenerateTargetFrameworkMonikerAttribute:', `  Skipping target "CoreGenerateAssemblyInfo" because all output files are up-to-date with respect to the input files.`, `  Copying file from "C:\\Users\\builder\\.nuget\\packages\\polly\\8.1.0\\lib\\net6.0\\Polly.dll" to "bin\\Release\\${tfm}\\Polly.dll".`])}`);
      for (const d of diags.filter((x) => x.p === p && !x.nuget)) { const l = fmt(d, tfm); lines.push(`${node}>${l}`); printed.push(l); }
      if (p.name !== 'Contoso.Inventory') lines.push(`${node}>  ${p.name} -> C:\\src\\${p.name}\\bin\\Release\\${tfm}\\${p.name}.dll`);
    }
  });
  lines.push('', 'Build FAILED.', '');
  for (const l of printed.filter((x) => x.includes(': warning '))) lines.push(l);
  for (const l of printed.filter((x) => x.includes(': error '))) lines.push(l);
  const wc = printed.filter((x) => x.includes(': warning ')).length, ec = printed.filter((x) => x.includes(': error ')).length;
  lines.push(`    ${wc} Warning(s)`, `    ${ec} Error(s)`, '', 'Time Elapsed 00:01:27.41');
  fs.writeFileSync(path.join(dir, 'build.log'), lines.join('\r\n') + '\r\n');

  const warnings = diags.filter((d) => d.sev === 'warning');
  const byCode = Object.entries(warnings.reduce((a, d) => ((a[d.code] = (a[d.code] ?? 0) + 1), a), {})).map(([k, n]) => ({ k, n })).sort((a, b) => b.n - a.n);
  const byProj = Object.entries(warnings.reduce((a, d) => ((a[d.p.name] = (a[d.p.name] ?? 0) + 1), a), {})).map(([k, n]) => ({ k, n })).sort((a, b) => b.n - a.n);
  assertMargin('build code', byCode, 'n'); assertMargin('build project', byProj, 'n');
  return {
    uniqueWarnings: { value: warnings.length, type: 'number' },
    uniqueErrors: { value: diags.length - warnings.length, type: 'number' },
    topWarningCode: { value: byCode[0].k, type: 'string' },
    topWarningCodeCount: { value: byCode[0].n, type: 'number' },
    projectWithMostWarnings: { value: byProj[0].k, type: 'string' },
  };
}

// ---------- 4. large CSV ----------
function genRequests(dir) {
  const r = rng(404);
  const endpoints = [
    ['/api/orders', 'GET', 22, 0.004], ['/api/orders', 'POST', 9, 0.011], ['/api/cart', 'GET', 18, 0.003], ['/api/cart/items', 'POST', 10, 0.006],
    ['/api/payments/authorize', 'POST', 6, 0.019], ['/api/payments/capture', 'POST', 4, 0.021], ['/api/search', 'GET', 14, 0.008],
    ['/api/products', 'GET', 12, 0.002], ['/api/inventory/reserve', 'POST', 5, 0.016], ['/api/health', 'GET', 0.2, 0.0],
    ['/api/admin/reindex', 'POST', 0.03, 0.35],
  ];
  const start = Date.UTC(2026, 11, 18), span = 3 * 86400000;
  const spikeStart = Date.UTC(2026, 11, 19, 14), spikeEnd = spikeStart + 3600000;
  const n = 1500000;
  const times = Array.from({ length: n }, () => start + Math.floor(r.next() * span)).sort((a, b) => a - b);
  const stats = new Map(), hours = new Map(), users = new Set();
  const w = new Writer(path.join(dir, 'requests.csv'));
  w.line('timestamp,endpoint,method,status,latencyMs,region,userId');
  for (let i = 0; i < n; i++) {
    const t = times[i];
    const [ep, method, , rate] = r.weighted(endpoints.map((e) => [e, e[2]]));
    const user = `u${r.int(1, 80000)}`;
    const region = r.pick(['westeurope', 'eastus', 'eastus2', 'southeastasia']);
    if (r.next() < 0.003) { w.line(`${new Date(t).toISOString()},${ep},${method},,,${region},${user}`); continue; }
    let p = rate; if (t >= spikeStart && t < spikeEnd && ep === '/api/orders' && method === 'GET') p = 0.3;
    const is5xx = r.next() < p;
    const status = is5xx ? r.pick([500, 502, 503, 504]) : r.weighted([[200, 90], [201, 4], [204, 2], [400, 2], [404, 1.5], [429, 0.5]]);
    const latency = Math.round((is5xx ? 900 : 40) + r.next() * r.next() * 1500);
    w.line(`${new Date(t).toISOString()},${ep},${method},${status},${latency},${region},${user}`);
    const key = ep;
    const s = stats.get(key) ?? { total: 0, err: 0 }; s.total++; if (is5xx) s.err++; stats.set(key, s);
    if (is5xx) { const h = new Date(t).toISOString().slice(0, 13); hours.set(h, (hours.get(h) ?? 0) + 1); users.add(user); }
  }
  w.close();
  const eligible = [...stats.entries()].filter(([, s]) => s.total >= 10000).map(([k, s]) => ({ k, rate: (100 * s.err) / s.total })).sort((a, b) => b.rate - a.rate);
  const topHours = [...hours.entries()].map(([k, n]) => ({ k, n })).sort((a, b) => b.n - a.n);
  assertMargin('endpoint rate', eligible, 'rate'); assertMargin('hour', topHours, 'n');
  return {
    worstEndpoint: { value: eligible[0].k, type: 'string' },
    worstEndpointRatePct: { value: Math.round(eligible[0].rate * 100) / 100, type: 'number', tolerance: 0.011 },
    worstHour: { value: topHours[0].k, type: 'hour' },
    worstHourCount: { value: topHours[0].n, type: 'number' },
    usersWith5xx: { value: users.size, type: 'number' },
  };
}

// ---------- 5. nested JSON orders ----------
function genOrders(dir) {
  const r = rng(505);
  const cats = { electronics: [80, 900], books: [8, 40], garden: [15, 220], toys: [10, 90], grocery: [2, 25], apparel: [12, 150], sports: [20, 400], beauty: [5, 70] };
  const countries = [['US', 30], ['DE', 14], ['GB', 12], ['FR', 10], ['IL', 6], ['JP', 9], ['CA', 8], ['IN', 11]];
  const orders = [], revByCat = {}, revByCountry = {};
  let missing = 0;
  for (let i = 0; i < 50000; i++) {
    const statusBase = r.weighted([['completed', 78], ['cancelled', 9], ['refunded', 5], ['pending', 8]]);
    const status = statusBase === 'completed' ? r.weighted([['completed', 80], ['Completed', 15], ['COMPLETED', 5]]) : statusBase;
    const country = r.weighted(countries);
    const items = Array.from({ length: r.int(1, 5) }, () => {
      const category = r.pick(Object.keys(cats));
      const [lo, hi] = cats[category];
      const price = r.next() < 0.02 ? null : Math.round((lo + r.next() * (hi - lo)) * 100) / 100;
      return { sku: `${category.slice(0, 3).toUpperCase()}-${r.int(1000, 9999)}`, category, quantity: r.weighted([[1, 70], [2, 20], [3, 7], [10, 3]]), unitPrice: price };
    });
    if (statusBase === 'completed') {
      for (const it of items) {
        if (it.unitPrice === null) { missing++; continue; }
        const v = it.quantity * it.unitPrice;
        revByCat[it.category] = (revByCat[it.category] ?? 0) + v;
        revByCountry[country] = (revByCountry[country] ?? 0) + v;
      }
    }
    orders.push({ orderId: `ORD-${pad(i + 1, 6)}`, placedAt: new Date(Date.UTC(2026, 10, 1) + Math.floor(r.next() * 60 * 86400000)).toISOString(), status, customer: { id: `C${r.int(1, 20000)}`, country, tier: r.pick(['standard', 'plus', 'business']) }, items, shipping: { method: r.pick(['ground', 'express']), cost: r.pick([0, 4.99, 9.99]) } });
  }
  fs.writeFileSync(path.join(dir, 'orders.json'), JSON.stringify(orders, null, 2));
  const cat = Object.entries(revByCat).map(([k, v]) => ({ k, v })).sort((a, b) => b.v - a.v);
  const ctry = Object.entries(revByCountry).map(([k, v]) => ({ k, v })).sort((a, b) => b.v - a.v);
  return {
    topCategories: { value: cat.slice(0, 3).map((c) => c.k), type: 'list' },
    topCategoryRevenue: { value: Math.round(cat[0].v * 100) / 100, type: 'number', tolerance: 0.05 },
    itemsMissingPrice: { value: missing, type: 'number' },
    topCountry: { value: ctry[0].k, type: 'string' },
  };
}

// ---------- 6. git history ----------
function genGit(dir) {
  const r = rng(606);
  const repo = path.join(dir, 'repo');
  fs.mkdirSync(repo, { recursive: true });
  const git = (...args) => execFileSync('git', args, { cwd: repo, encoding: 'utf8', maxBuffer: 1 << 28 });
  git('init', '-q', '-b', 'main');
  const people = [
    ['Alex Kim', 'alex@contoso.com', 22], ['Dana Lee', 'dana@contoso.com', 13], ['Dana Lee', 'dana.lee@users.noreply.github.com', 13],
    ['Priya Shah', 'priya@contoso.com', 17], ['Tom Becker', 'tom@contoso.com', 15], ['Mia Chen', 'mia@contoso.com', 12],
  ];
  const files = [
    ...['PaymentClient', 'RefundService', 'CardValidator', 'Ledger'].map((f) => `src/Payments/${f}.cs`),
    ...['OrderService', 'OrderRepository', 'Checkout', 'OrderValidator', 'Pricing'].map((f) => `src/Orders/${f}.cs`),
    ...['StockService', 'Warehouse'].map((f) => `src/Inventory/${f}.cs`),
    ...['PaymentClientTests', 'OrderServiceTests', 'CheckoutTests', 'PricingTests'].map((f) => `tests/${f}.cs`),
    'docs/architecture.md', 'README.md', 'build/pipeline.yml',
  ];
  const content = new Map(files.map((f) => [f, []]));
  let lineSeq = 0;
  const hot = 'src/Orders/Checkout.cs';
  const out = [];
  let mark = 0;
  const blob = (s) => { const b = Buffer.from(s); out.push(Buffer.from(`data ${b.length}\n`), b, Buffer.from('\n')); };
  const commit = (ref, who, t, msg, changes, from, merge) => {
    const m = ++mark;
    out.push(Buffer.from(`commit ${ref}\nmark :${m}\nauthor ${who[0]} <${who[1]}> ${Math.floor(t / 1000)} +0000\ncommitter ${who[0]} <${who[1]}> ${Math.floor(t / 1000)} +0000\n`));
    blob(msg);
    if (from) out.push(Buffer.from(`from :${from}\n`));
    if (merge) out.push(Buffer.from(`merge :${merge}\n`));
    for (const [f, data] of changes) { out.push(Buffer.from(`M ${f === 'assets/logo.png' ? '100644' : '100644'} inline ${f}\n`)); blob(data); }
    return m;
  };
  const edit = (f) => {
    const c = content.get(f);
    const del = Math.min(c.length, r.int(0, 8));
    for (let i = 0; i < del; i++) c.splice(r.int(0, c.length - 1), 1);
    const add = r.int(1, 30);
    for (let i = 0; i < add; i++) c.splice(r.int(0, c.length), 0, `    // ${f.split('/').pop()} change ${++lineSeq}: ${r.hex(12)}`);
    return [f, c.join('\n') + '\n'];
  };
  const binary = () => ['assets/logo.png', Buffer.concat([Buffer.from([0x89, 0x50, 0x4e, 0x47, 0, 0, 0, 0x0d]), Buffer.from(r.hex(400), 'hex')])];

  let t = Date.UTC(2026, 5, 1, 9);
  const end = Date.UTC(2026, 11, 20, 18);
  let last = commit('refs/heads/main', people[0], t, 'Initial commit', files.map((f) => edit(f)), null, null);
  let branchN = 0;
  while (t < end) {
    t += r.int(2, 14) * 3600000;
    const who = r.weighted(people.map((p) => [p, p[2]]));
    if (r.next() < 0.06) {
      const ref = `refs/heads/feature-${++branchN}`;
      let b = last;
      for (let k = 0; k < r.int(2, 4); k++) { t += r.int(1, 5) * 3600000; b = commit(ref, who, t, `WIP feature ${branchN} part ${k + 1}`, [edit(r.pick(files))], b, null); }
      t += 3600000;
      last = commit('refs/heads/main', who, t, `Merge pull request #${100 + branchN} from contoso/feature-${branchN}`, [], last, b);
      continue;
    }
    const n = r.int(1, 3);
    const touched = new Set();
    if (t >= Date.UTC(2026, 9, 1) && r.next() < 0.25) touched.add(hot);
    while (touched.size < n) touched.add(r.pick(files));
    const changes = [...touched].map((f) => edit(f));
    if (r.next() < 0.03) changes.push(binary());
    last = commit('refs/heads/main', who, t, `${r.pick(['Fix', 'Improve', 'Refactor', 'Add', 'Update'])} ${[...touched][0].split('/').pop().replace('.cs', '')} ${r.pick(['validation', 'logging', 'retry logic', 'tests', 'error handling', 'naming'])}`, changes, last, null);
  }
  execFileSync('git', ['fast-import', '--quiet'], { cwd: repo, input: Buffer.concat(out) });
  git('checkout', '-q', '-f', 'main');

  // Ground truth straight from git, which is authoritative for numstat.
  const since = '2026-10-01T00:00:00Z';
  const log = git('log', 'main', `--since=${since}`, '--no-merges', '--numstat', '--format=@@%H|%an');
  const commitsByAuthor = {}, fileCommits = {}, addedByAuthor = {};
  let author = null, nonMerge = 0;
  for (const line of log.split('\n')) {
    if (line.startsWith('@@')) { author = line.split('|')[1]; nonMerge++; commitsByAuthor[author] = (commitsByAuthor[author] ?? 0) + 1; continue; }
    const m = line.match(/^(\d+|-)\t(\d+|-)\t(.+)$/);
    if (!m) continue;
    fileCommits[m[3]] = (fileCommits[m[3]] ?? 0) + 1;
    if (m[1] !== '-') addedByAuthor[author] = (addedByAuthor[author] ?? 0) + Number(m[1]);
  }
  const merges = git('log', 'main', `--since=${since}`, '--merges', '--format=%H').trim().split('\n').filter(Boolean).length;
  const top = (o) => Object.entries(o).map(([k, n]) => ({ k, n })).sort((a, b) => b.n - a.n);
  const ca = top(commitsByAuthor), fc = top(fileCommits), aa = top(addedByAuthor);
  assertMargin('git author', ca, 'n'); assertMargin('git file', fc, 'n'); assertMargin('git added', aa, 'n');
  const byEmail = top(git('log', 'main', `--since=${since}`, '--no-merges', '--format=%ae').trim().split('\n').reduce((a, e) => ((a[e] = (a[e] ?? 0) + 1), a), {}));
  if (byEmail[0].k.startsWith('dana')) throw new Error('email trap not effective; change the seed');
  if (merges === 0) throw new Error('no merges after since date; change the seed');
  return {
    nonMergeCommits: { value: nonMerge, type: 'number' },
    topAuthor: { value: ca[0].k, type: 'string' },
    topAuthorCommits: { value: ca[0].n, type: 'number' },
    mostChangedFile: { value: fc[0].k, type: 'path' },
    mostChangedFileCommits: { value: fc[0].n, type: 'number' },
    mostLinesAddedAuthor: { value: aa[0].k, type: 'string' },
  };
}

// ---------- 7. multi-question service triage (CSV + JSON + text log) ----------
function genTriage(dir) {
  const r = rng(707);
  const start = Date.UTC(2026, 11, 18), hours = 72, end = start + hours * 3600000;
  const services = { checkout: 0.006, catalog: 0.004, payments: 0.007, search: 0.003, accounts: 0.005 };
  const people = ['Alex Kim', 'Dana Lee', 'Priya Shah', 'Tom Becker', 'Mia Chen'];
  // Each service deploys a few versions; payments 5.0.0 is bad until the 5.0.1 hotfix.
  const badFrom = start + 40 * 3600000 + 17 * 60000, badTo = badFrom + 5 * 3600000 + 25 * 60000;
  const deploys = [];
  for (const svc of Object.keys(services)) {
    let t = start - 86400000;
    const [maj, min] = [r.int(1, 4), r.int(0, 9)];
    for (let i = 0; i < 4; i++) {
      deploys.push({ service: svc, version: `${maj}.${min + i}.0`, deployedAt: t, author: r.pick(people) });
      t += r.int(14, 24) * 3600000;
    }
  }
  const pd = deploys.filter((d) => d.service === 'payments');
  for (const d of pd) if (d.deployedAt >= badFrom - 86400000) d.deployedAt -= 3 * 86400000; // keep the bad window clean
  const badVersion = '5.0.0', fixVersion = '5.0.1'; // generated versions are 1.x-4.x, so these are unique
  deploys.push({ service: 'payments', version: badVersion, deployedAt: badFrom, author: 'Priya Shah' });
  deploys.push({ service: 'payments', version: fixVersion, deployedAt: badTo, author: 'Tom Becker' });
  deploys.sort((a, b) => a.deployedAt - b.deployedAt);
  const versionAt = (svc, t) => { let v = null; for (const d of deploys) if (d.service === svc && d.deployedAt <= t) v = d.version; return v; };
  fs.writeFileSync(path.join(dir, 'deploys.json'), JSON.stringify(deploys.map((d) => ({ ...d, deployedAt: new Date(d.deployedAt).toISOString() })), null, 2));

  const endpoints = { checkout: ['/api/checkout', '/api/cart'], catalog: ['/api/products', '/api/products/{id}'], payments: ['/api/payments/authorize', '/api/payments/capture'], search: ['/api/search'], accounts: ['/api/login', '/api/profile'] };
  const n = 400000;
  const times = Array.from({ length: n }, () => start + Math.floor(r.next() * hours * 3600000)).sort((a, b) => a - b);
  const w = new Writer(path.join(dir, 'requests.csv'));
  w.line('timestamp,service,endpoint,status,latencyMs,version');
  let valid = 0, err = 0, checkoutOkSum = 0, checkoutOk = 0;
  const bySvc = {}, byVer = {}, byHour = {};
  for (const t of times) {
    const svc = r.weighted([['checkout', 25], ['catalog', 30], ['payments', 15], ['search', 20], ['accounts', 10]]);
    const ep = r.pick(endpoints[svc]);
    const version = versionAt(svc, t);
    const shown = r.next() < 0.1 ? svc[0].toUpperCase() + svc.slice(1) : svc;
    if (r.next() < 0.004) { w.line(`${new Date(t).toISOString()},${shown},${ep},,,${version}`); continue; }
    const p = svc === 'payments' && version === badVersion ? 0.09 : services[svc];
    const is5xx = r.next() < p;
    const status = is5xx ? r.pick([500, 502, 503, 504]) : r.weighted([[200, 92], [201, 3], [400, 3], [404, 2]]);
    const latency = Math.round((is5xx ? 1200 : 60) + r.next() * r.next() * 900);
    w.line(`${new Date(t).toISOString()},${shown},${ep},${status},${latency},${version}`);
    valid++;
    const s = (bySvc[svc] ??= { total: 0, err: 0 }); s.total++;
    const vk = `${svc}@${version}`; const v = (byVer[vk] ??= { total: 0, err: 0, svc, version }); v.total++;
    if (is5xx) { err++; s.err++; v.err++; const h = new Date(t).toISOString().slice(0, 13); byHour[h] = (byHour[h] ?? 0) + 1; }
    if (ep === '/api/checkout' && status >= 200 && status < 300) { checkoutOkSum += latency; checkoutOk++; }
  }
  w.close();
  const svcRank = Object.entries(bySvc).map(([k, s]) => ({ k, rate: s.err / s.total })).sort((a, b) => b.rate - a.rate);
  const worstSvc = svcRank[0].k;
  const verRank = Object.values(byVer).filter((v) => v.svc === worstSvc).map((v) => ({ k: v.version, rate: v.err / v.total })).sort((a, b) => b.rate - a.rate);
  const hourRank = Object.entries(byHour).map(([k, n]) => ({ k, n })).sort((a, b) => b.n - a.n);
  assertMargin('triage service', svcRank, 'rate'); assertMargin('triage version', verRank, 'rate'); assertMargin('triage hour', hourRank, 'n');
  const worstHour = hourRank[0].k;

  // Text log: ERROR entries carry an exception type; INFO lines sometimes mention "error" as a trap.
  const lw = new Writer(path.join(dir, 'app.log'));
  const exTypes = [['System.TimeoutException', 30], ['System.Net.Http.HttpRequestException', 22], ['System.InvalidOperationException', 18], ['System.Data.SqlClient.SqlException', 14], ['System.NullReferenceException', 9]];
  const exCount = {};
  let errInWorstHour = 0;
  const logTimes = Array.from({ length: 160000 }, () => start + Math.floor(r.next() * hours * 3600000)).sort((a, b) => a - b);
  for (const t of logTimes) {
    const svc = r.pick(Object.keys(services));
    const bad = svc === 'payments' && t >= badFrom && t < badTo;
    const level = r.weighted([['INFO', 88], ['WARN', 8], ['ERROR', bad ? 30 : 3], ['DEBUG', 4]]);
    const ts = textTs(t);
    if (level === 'ERROR') {
      const ex = bad && r.next() < 0.7 ? 'System.Net.Http.HttpRequestException' : r.weighted(exTypes);
      exCount[ex] = (exCount[ex] ?? 0) + 1;
      if (new Date(t).toISOString().slice(0, 13) === worstHour) errInWorstHour++;
      lw.line(`${ts} ERROR [${svc}] Request ${r.guid()} failed: ${ex}: ${r.pick(['upstream call failed', 'operation timed out', 'invalid state', 'query failed'])}`);
      if (r.next() < 0.3) lw.line(`   at ${svc[0].toUpperCase() + svc.slice(1)}.Handler.ExecuteAsync() in C:\\src\\${svc}\\Handler.cs:line ${r.int(20, 300)}`);
    } else if (level === 'INFO' && r.next() < 0.02) {
      lw.line(`${ts} INFO [${svc}] Retried after transient error: ${r.weighted(exTypes)} (attempt ${r.int(1, 3)})`);
    } else {
      lw.line(`${ts} ${level} [${svc}] Handled request ${r.guid()} in ${r.int(5, 900)} ms`);
    }
  }
  lw.close();
  const exRank = Object.entries(exCount).map(([k, n]) => ({ k, n })).sort((a, b) => b.n - a.n);
  assertMargin('triage exception', exRank, 'n');
  const author = deploys.find((d) => d.service === worstSvc && d.version === verRank[0].k).author;
  return {
    validRequests: { value: valid, type: 'number' },
    overall5xxRatePct: { value: Math.round((10000 * err) / valid) / 100, type: 'number', tolerance: 0.011 },
    worstService: { value: worstSvc, type: 'string' },
    worstVersion: { value: verRank[0].k, type: 'string' },
    worstVersionAuthor: { value: author, type: 'string' },
    avgCheckoutLatencyMs: { value: Math.round((10 * checkoutOkSum) / checkoutOk) / 10, type: 'number', tolerance: 0.15 },
    topExceptionType: { value: exRank[0].k, type: 'string' },
    worstHour: { value: worstHour, type: 'hour' },
    errorLogsInWorstHour: { value: errInWorstHour, type: 'number' },
  };
}

const number = value => ({ type: 'number', value });

function genAudit(dir) {
  const r = rng(913);
  const file = new Writer(path.join(dir, 'audit.jsonl'));
  const counts = new Map();
  let denied = 0;
  for (let i = 0; i < 120000; i++) {
    const seconds = i % 7200;
    const user = `u${r.int(1, 1500)}`;
    const outcome = r.pick(['allow', 'allow', 'deny', 'DENY']);
    file.line(JSON.stringify({ ts: isoSec(Date.UTC(2026, 10, 1, 0, 0, seconds)), actor: { user }, outcome }));
    if (seconds >= 1800 && seconds < 5400 && outcome !== 'allow') {
      denied++;
      counts.set(user, (counts.get(user) ?? 0) + 1);
    }
  }
  file.close();
  return { denied: number(denied), users: number(counts.size), frequent: number([...counts.values()].filter(n => n >= 25).length) };
}

function genCi(dir) {
  const r = rng(1729);
  const averages = ['before', 'after'].map((period, index) => {
    const file = new Writer(path.join(dir, `${period}.csv`));
    file.line('job,result,ms');
    const means = new Map();
    for (let j = index; j < 60 + index; j++) {
      let sum = 0, n = 0;
      for (let i = 0; i < 150; i++) {
        const ok = r.int(1, 10) !== 1;
        const ms = ok ? r.int(500, 1500) + index * r.int(-200, 12 * j) : 9000;
        file.line(`job${j},${ok ? 'pass' : 'fail'},${ms}`);
        if (ok) { sum += ms; n++; }
      }
      means.set(`job${j}`, sum / n);
    }
    file.close();
    return means;
  });
  const [before, after] = averages;
  const ranked = [...before].filter(([job]) => after.has(job))
    .map(([job, mean]) => ({ job, delta: after.get(job) - mean })).sort((a, b) => b.delta - a.delta);
  assertMargin('ci regression', ranked, 'delta');
  return { slowestChange: { type: 'string', value: ranked[0].job }, increaseMs: number(Math.round(ranked[0].delta)),
    regressions: number(ranked.filter(x => x.delta > 100).length) };
}

function genPayments(dir) {
  const r = rng(817);
  const customers = new Writer(path.join(dir, 'customers.csv'));
  const events = new Writer(path.join(dir, 'payments.csv'));
  customers.line('customer,region');
  events.line('payment,revision,customer,state,cents');
  const regions = Array.from({ length: 1000 }, (_, id) => {
    const region = r.pick(['EU', 'US', 'APAC']);
    customers.line(`${id},${region}`);
    return region;
  });
  let paid = 0, total = 0;
  const buyers = new Set();
  for (let id = 0; id < 50000; id++) {
    const customer = r.int(0, 1050);
    const versions = Array.from({ length: r.int(1, 4) }, (_, i) =>
      ({ revision: i + 1, state: r.pick(['paid', 'pending', 'void']), cents: r.int(1, 50000) }));
    const latest = versions.at(-1);
    if (regions[customer] === 'EU' && latest.state === 'paid') {
      paid++; total += latest.cents; buyers.add(customer);
    }
    for (const v of r.shuffle(versions)) events.line(`${id},${v.revision},${customer},${v.state},${v.cents}`);
  }
  customers.close();
  events.close();
  return { paid: number(paid), cents: number(total), buyers: number(buyers.size) };
}

function genSmall(dir) {
  const r = rng(193);
  const file = new Writer(path.join(dir, 'stock.csv'));
  file.line('sku,warehouse,units,target');
  let low = 0, needed = 0;
  for (let i = 0; i < 100; i++) {
    const warehouse = r.pick(['East', 'West']);
    const units = r.int(0, 25), target = r.int(5, 20);
    file.line(`"item,${i}",${warehouse},${units},${target}`);
    if (warehouse === 'East' && units < target) { low++; needed += target - units; }
  }
  file.close();
  return { low: number(low), needed: number(needed) };
}

const generators = { 'audit-window': genAudit, 'ci-regression': genCi, 'payment-revisions': genPayments, 'small-stock': genSmall,
  'service-triage': genTriage, 'incident-logs': genLogs, 'flaky-tests': genTests, 'build-log': genBuild, 'requests-csv': genRequests, 'orders-json': genOrders, 'git-history': genGit };
const only = process.env.AKQL_EVAL_ONLY?.split(',');
if (only?.some(id => !scenarios.some(s => s.id === id))) throw new Error('Unknown scenario in AKQL_EVAL_ONLY');
for (const s of scenarios) {
  if (only && !only.includes(s.id)) continue;
  const dir = path.join(root, 'data', s.id);
  fs.mkdirSync(dir, { recursive: true });
  const started = Date.now();
  answers[s.id] = generators[s.id](dir);
  for (const variant of variantNames) fs.writeFileSync(path.join(root, 'prompts', `${s.id}.${variant}.md`), s.prompt({ variant, dataDir: dir, outFile: path.join(root, 'out', `${s.id}.${variant}.json`) }));
  console.log(`${s.id}: ${((Date.now() - started) / 1000).toFixed(1)}s`);
}
fs.writeFileSync(path.join(root, 'key', 'answers.json'), JSON.stringify(answers, null, 2));
console.log(`Generated ${Object.keys(answers).length} scenarios in ${root}`);
