// One fixed CLI invocation per scenario. Keep these queries out of agent prompts.
import { execFileSync } from 'node:child_process';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const exe = process.env.AKQL_EXE ?? fileURLToPath(new URL('../../src/BabyKusto.Cli/bin/publish/BabyKusto.Cli.exe', import.meta.url));
const cases = {
  'audit-window': {
    args: ['run', `A | where ts >= datetime(2026-11-01T00:30:00Z) and ts < datetime(2026-11-01T01:30:00Z) and outcome =~ 'deny'
      | summarize n=count() by u=tostring(actor.user) | summarize sum(n), count(), countif(n>=25)`, 'A=audit.jsonl'],
    read: ([[[denied, users, frequent]]]) => ({ denied, users, frequent }),
  },
  'ci-regression': {
    args: ['run', `let J=B | where result=='pass' | summarize b=avg(ms) by job
      | join kind=inner (A | where result=='pass' | summarize a=avg(ms) by job) on job | extend delta=a-b;
      J | top 1 by delta desc | project job, round(delta,0); J | where delta>100 | count`, 'B=before.csv', 'A=after.csv'],
    read: ([[[slowestChange, increaseMs]], [[regressions]]]) => ({ slowestChange, increaseMs, regressions }),
  },
  'payment-revisions': {
    args: ['run', `P | summarize arg_max(revision, *) by payment | where state=='paid'
      | join kind=inner (C | where region=='EU') on customer | summarize count(), sum(cents), dcount(customer)`,
      'P=payments.csv', 'C=customers.csv'],
    read: ([[[paid, cents, buyers]]]) => ({ paid, cents, buyers }),
  },
  'small-stock': {
    args: ['run', `T | where warehouse=='East' and units<target | summarize count(), sum(target-units)`, 'T=stock.csv'],
    read: ([[[low, needed]]]) => ({ low, needed }),
  },
  'git-history': {
    args: ['recipe', 'git-history', 'repo=repo', 'branch=main', 'since=2026-10-01T00:00:00Z', 'top=1'],
    read: ([[[nonMergeCommits]], [[topAuthor, topAuthorCommits]], [[mostChangedFile, mostChangedFileCommits]], [[mostLinesAddedAuthor]]]) =>
      ({ nonMergeCommits, topAuthor, topAuthorCommits, mostChangedFile, mostChangedFileCommits, mostLinesAddedAuthor }),
  },
  'incident-logs': {
    args: ['run', String.raw`
      let E=L | where level in ('error','critical');
      E | count;
      E | summarize n=count() by pattern | top 1 by n desc;
      E | where level=='critical' | summarize min(timestamp);
      E | where message contains 'Timeout calling payment-service'
        | extend id=extract(@'order ([\w-]+)',1,message) | where isnotempty(id) | summarize dcount(id)`, 'L=log:.'],
    read: ([[[totalErrors]], [[topErrorTemplate, topErrorCount]], [[firstFatal]], [[timedOutOrders]]]) =>
      ({ totalErrors, topErrorTemplate, topErrorCount, firstFatal, timedOutOrders }),
  },
  'flaky-tests': {
    args: ['run', `
      let runs=toscalar(T | summarize dcount(resultsFile));
      let S=T | summarize p=countif(outcome=='passed'), f=dcountif(resultsFile,outcome=='failed') by fullName;
      S | where p>0 and f>0 | project fullName;
      S | where f==runs | project fullName;
      T | where outcome in ('passed','failed') | summarize ms=avg(durationMs) by fullName | top 1 by ms desc;
      T | where outcome=='failed' | count`, 'T=tests:*.trx'],
    read: ([flaky, failing, [[slowestByAverage, slowestAverageMs]], [[failedResults]]]) =>
      ({ flakyTests: flaky.flat(), alwaysFailing: failing.flat(), slowestByAverage, slowestAverageMs, failedResults }),
  },
  'build-log': {
    args: ['run', `
      let W=B | where severity=='warning';
      B | summarize countif(severity=='warning'), countif(severity=='error');
      W | summarize n=count() by code | top 1 by n desc;
      W | summarize n=count() by projectName | top 1 by n desc`, 'B=build:build.log'],
    read: ([[[uniqueWarnings, uniqueErrors]], [[topWarningCode, topWarningCodeCount]], [[project]]]) =>
      ({ uniqueWarnings, uniqueErrors, topWarningCode, topWarningCodeCount, projectWithMostWarnings: path.win32.basename(project, '.csproj') }),
  },
  'requests-csv': {
    args: ['run', `
      let V=R | where isnotnull(status);
      let E=V | where status between (500 .. 599);
      V | summarize n=count(), errors=countif(status between (500 .. 599)) by endpoint | where n>=10000
        | extend pct=100.0*errors/n | top 1 by pct desc | project endpoint, round(pct,2);
      E | summarize n=count() by bin(timestamp,1h) | top 1 by n desc;
      E | summarize dcount(userId)`, 'R=requests.csv'],
    read: ([[[worstEndpoint, worstEndpointRatePct]], [[worstHour, worstHourCount]], [[usersWith5xx]]]) =>
      ({ worstEndpoint, worstEndpointRatePct, worstHour, worstHourCount, usersWith5xx }),
  },
  'orders-json': {
    args: ['run', `
      let I=materialize(O | where status =~ 'completed' | mv-expand item=items
        | project cat=tostring(item.category), country=tostring(customer.country), price=todouble(item.unitPrice), qty=tolong(item.quantity));
      I | where isnotnull(price) | summarize revenue=sum(price*qty) by cat | top 3 by revenue desc | project cat, round(revenue,2);
      I | where isnull(price) | count;
      I | where isnotnull(price) | summarize revenue=sum(price*qty) by country | top 1 by revenue desc`, 'O=orders.json'],
    read: ([cats, [[itemsMissingPrice]], [[topCountry]]]) =>
      ({ topCategories: cats.map(row => row[0]), topCategoryRevenue: cats[0][1], itemsMissingPrice, topCountry }),
  },
  'service-triage': {
    args: ['run', String.raw`
      let V=R | where isnotnull(status) | extend svc=tolower(service), bad=status between (500 .. 599);
      let S=V | summarize rate=1.0*countif(bad)/count() by svc | top 1 by rate desc;
      let E=L | where level=='error';
      V | summarize count(), round(100.0*countif(bad)/count(),2);
      V | summarize rate=1.0*countif(bad)/count() by svc, version | join kind=inner (S | project svc) on svc
        | top 1 by rate desc | join kind=inner (D | extend svc=tolower(service)) on svc, version | project svc, version, author;
      V | where endpoint=='/api/checkout' and status between (200 .. 299) | summarize round(avg(latencyMs),1);
      E | extend ex=extract(@'(\w+(\.\w+)*Exception)',1,message) | where isnotempty(ex) | summarize n=count() by ex | top 1 by n desc;
      V | where bad | summarize n=count() by h=bin(timestamp,1h) | top 1 by n desc
        | join kind=inner (E | summarize errors=count() by h=bin(timestamp,1h)) on h | project h, errors`,
      'R=requests.csv', 'D=deploys.json', 'L=log:app.log'],
    read: ([[[validRequests, overall5xxRatePct]], [[worstService, worstVersion, worstVersionAuthor]], [[avgCheckoutLatencyMs]], [[topExceptionType]], [[worstHour, errorLogsInWorstHour]]]) =>
      ({ validRequests, overall5xxRatePct, worstService, worstVersion, worstVersionAuthor, avgCheckoutLatencyMs, topExceptionType, worstHour, errorLogsInWorstHour }),
  },
};

export function runReplay(root, key, check) {
  const home = fs.mkdtempSync(path.join(os.tmpdir(), 'akql-replay-'));
  const rows = [];
  let passed = true;
  try {
    for (const [id, fields] of Object.entries(key)) {
      const { args, read } = cases[id];
      const start = performance.now();
      const output = execFileSync(exe, args, {
        cwd: path.join(root, 'data', id), encoding: 'utf8', env: { ...process.env, AGENT_KQL_HOME: home },
      });
      const ms = Math.round(performance.now() - start);
      const result = JSON.parse(output);
      if (result.warnings.length || Object.values(result.inputs).some(input => !input.readToEnd))
        throw new Error(`${id}: incomplete input or warnings: ${JSON.stringify(result.warnings)}`);
      const answer = read((result.results ?? [result]).map(r => r.rows));
      const wrong = Object.keys(fields).filter(k => !check(fields[k], answer[k]));
      if (wrong.length) {
        passed = false;
        for (const k of wrong) console.error(`${id}.${k}: expected ${fields[k].value}, got ${answer[k]}`);
      }
      const n = Object.keys(fields).length;
      rows.push({ id, score: `${n - wrong.length}/${n}`, ms, responseChars: output.length });
    }
    console.table(rows);
    return passed && rows.length > 0;
  } finally {
    fs.rmSync(home, { recursive: true, force: true });
  }
}
