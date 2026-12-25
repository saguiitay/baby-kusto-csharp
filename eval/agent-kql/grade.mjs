// Grades agent answers against the generated key.
// Usage: node grade.mjs [root] [timings.json | --replay]
// timings.json (optional): { "<scenario>.<variant>": { "seconds": n, "inputTokens": n, "outputTokens": n, "cost": n } }
// recorded by whoever ran the agents (token and cost fields are optional; cost is in the runner's billing unit).
import fs from 'node:fs';
import path from 'node:path';
import os from 'node:os';
import { summarize, trialMetrics, variation } from './metrics.mjs';

const root = path.resolve(process.argv[2] ?? path.join(os.tmpdir(), 'akql-eval'));
const key = JSON.parse(fs.readFileSync(path.join(root, 'key', 'answers.json'), 'utf8'));
const replay = process.argv[3] === '--replay';

const norm = (s) => String(s ?? '').trim().toLowerCase();
const normPath = (s) => norm(s).replace(/\\/g, '/').replace(/^\.\//, '');
const check = (spec, actual) => {
  if (actual === undefined || actual === null) return false;
  switch (spec.type) {
    case 'number': return (typeof actual === 'number' || (typeof actual === 'string' && actual.trim() !== '')) && Math.abs(Number(actual) - spec.value) <= (spec.tolerance ?? 0);
    case 'string': return norm(actual) === norm(spec.value);
    case 'path': return normPath(actual) === normPath(spec.value);
    case 'contains': return norm(actual).includes(spec.value);
    case 'timestamp': return norm(actual).replace(/\.\d+/, '').replace(/z$/, '') === norm(spec.value).replace(/z$/, '');
    case 'hour': return norm(actual).replace(' ', 't').slice(0, 13) === norm(spec.value);
    case 'set': return Array.isArray(actual) && actual.length === spec.value.length && spec.value.every((v) => actual.some((a) => norm(a) === norm(v)));
    case 'list': return Array.isArray(actual) && actual.length === spec.value.length && spec.value.every((v, i) => norm(actual[i]) === norm(v));
    default: throw new Error(`unknown type ${spec.type}`);
  }
};

if (replay) {
  const { runReplay } = await import('./replay.mjs');
  process.exitCode = runReplay(root, key, check) ? 0 : 1;
} else {
  gradeAgents();
}

function gradeAgents() {
  const timings = process.argv[3] ? JSON.parse(fs.readFileSync(process.argv[3], 'utf8')) : {};
  const rows = [], details = [];
  const manifest = path.join(root, 'runs.json');
  const plan = fs.existsSync(manifest) ? JSON.parse(fs.readFileSync(manifest, 'utf8')) : null;
  const variants = ['baseline', 'tool'];
  if (fs.existsSync(path.join(root, 'prompts', `${Object.keys(key)[0]}.optional.md`))) variants.push('optional');
  const runs = plan?.runs ?? Object.keys(key).flatMap(id => variants.map(variant => ({ id, variant, trial: 1, name: `${id}.${variant}` })));
  for (const { id, variant, trial, name } of runs) {
    const file = path.join(root, 'out', `${name}.json`);
    let answer = null;
    try { answer = JSON.parse(fs.readFileSync(file, 'utf8').replace(/^\uFEFF/, '')); }
    catch (e) { if (!(e instanceof SyntaxError) && e.code !== 'ENOENT') throw e; }
    const wrong = [];
    for (const [q, s] of Object.entries(key[id])) {
      if (!check(s, answer?.[q])) wrong.push(`${q}: expected ${JSON.stringify(s.value)}, got ${JSON.stringify(answer?.[q])}`);
    }
    const max = Object.keys(key[id]).length;
    const t = plan ? trialMetrics(path.join(root, 'runs', name)) : timings[name] ?? {};
    const violation = plan && (variant === 'baseline' ? t.calls > 0 : variant === 'tool' && t.firstQuerySuccess == null);
    rows.push({ ...t, scenario: id, variant, trial, score: max - wrong.length, max, answered: !!answer, violation });
    if (wrong.length) details.push({ name, wrong });
    if (violation) console.warn(`${name}: unexpected KQL usage or missing required query; review session.log`);
    if (plan && (t.aiu == null || t.inputTokens == null || t.cachedInputTokens == null || t.outputTokens == null))
      console.warn(`${name}: incomplete billing or token metrics; inspect usage.json`);
  }
  // Targeted repeats must not reweight the primary comparison.
  const totals = Object.fromEntries(variants.map(v => [v, summarize(rows.filter(r => r.variant === v && r.trial === 1))]));
  const repeats = {};
  for (const [name, group] of Object.entries(Object.groupBy(rows, r => `${r.scenario}.${r.variant}`))) {
    if (group.length > 1) repeats[name] = variation(group);
  }
  console.table(rows, ['scenario', 'variant', 'trial', 'score', 'max', 'seconds', 'aiu', 'calls', 'failedQueries', 'cacheHits']);
  console.table(totals, ['score', 'max', 'completePct', 'seconds', 'aiu', 'secondsPerCorrect', 'aiuPerCorrect', 'firstQuerySuccessRate', 'adoptionRate']);
  for (const d of details) { console.log(`\n${d.name}`); for (const w of d.wrong) console.log(`  - ${w}`); }
  fs.writeFileSync(path.join(root, 'results.json'), JSON.stringify({ model: plan?.model, rows, totals, repeats, details }, null, 2));
}
