// Grades agent answers against the generated key.
// Usage: node grade.mjs [root] [timings.json | --replay]
// timings.json (optional): { "<scenario>.<variant>": { "seconds": n, "inputTokens": n, "outputTokens": n, "cost": n } }
// recorded by whoever ran the agents (token and cost fields are optional; cost is in the runner's billing unit).
import fs from 'node:fs';
import path from 'node:path';
import os from 'node:os';

const root = path.resolve(process.argv[2] ?? path.join(os.tmpdir(), 'akql-eval'));
const key = JSON.parse(fs.readFileSync(path.join(root, 'key', 'answers.json'), 'utf8'));
const replay = process.argv[3] === '--replay';

const norm = (s) => String(s ?? '').trim().toLowerCase();
const normPath = (s) => norm(s).replace(/\\/g, '/').replace(/^\.\//, '');
const check = (spec, actual) => {
  if (actual === undefined || actual === null) return false;
  switch (spec.type) {
    case 'number': return typeof Number(actual) === 'number' && Math.abs(Number(actual) - spec.value) <= (spec.tolerance ?? 0);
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
  const blank = () => ({ score: 0, max: 0, seconds: 0, commands: 0, runs: 0, inputTokens: 0, outputTokens: 0, cost: 0 });
  const variants = ['baseline', 'tool'];
  if (fs.existsSync(path.join(root, 'prompts', `${Object.keys(key)[0]}.optional.md`))) variants.push('optional');
  const totals = Object.fromEntries(variants.map(v => [v, blank()]));
  for (const [id, spec] of Object.entries(key)) {
    for (const variant of variants) {
      const file = path.join(root, 'out', `${id}.${variant}.json`);
      let answer = null;
      try { answer = JSON.parse(fs.readFileSync(file, 'utf8')); } catch { /* missing or invalid answer scores zero */ }
      let score = 0;
      const wrong = [];
      for (const [q, s] of Object.entries(spec)) {
        if (answer && check(s, answer[q])) score++;
        else wrong.push(`${q}: expected ${JSON.stringify(s.value)}, got ${JSON.stringify(answer?.[q])}`);
      }
      const max = Object.keys(spec).length;
      const t = timings[`${id}.${variant}`] ?? {};
      const tot = totals[variant];
      tot.score += score; tot.max += max; tot.seconds += t.seconds ?? 0; tot.commands += Number(answer?.commandsRun) || 0; tot.runs++;
      tot.inputTokens += t.inputTokens ?? 0; tot.outputTokens += t.outputTokens ?? 0; tot.cost += t.cost ?? 0;
      rows.push({ scenario: id, variant, score: `${score}/${max}`, seconds: t.seconds ?? '', commands: answer?.commandsRun ?? '', tokensIn: t.inputTokens ?? '', tokensOut: t.outputTokens ?? '', cost: t.cost ?? '', answered: answer ? 'yes' : 'NO' });
      if (wrong.length) details.push({ scenario: id, variant, wrong });
    }
  }
  console.table(rows);
  for (const [v, t] of Object.entries(totals)) console.log(`${v.padEnd(8)} correct ${t.score}/${t.max} (${((100 * t.score) / t.max).toFixed(0)}%), total ${t.seconds}s, ${t.commands} commands` + (t.inputTokens ? `, ${t.inputTokens} input / ${t.outputTokens} output tokens, cost ${+t.cost.toFixed(3)}` : ''));
  for (const d of details) { console.log(`\n${d.scenario} [${d.variant}]`); for (const w of d.wrong) console.log(`  - ${w}`); }
  fs.writeFileSync(path.join(root, 'results.json'), JSON.stringify({ rows, totals, details }, null, 2));
}
