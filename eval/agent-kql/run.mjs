// One model per fixture root. Running without --execute only prints the plan.
import fs from 'node:fs';
import path from 'node:path';
import { spawnSync } from 'node:child_process';
import { parseArgs } from 'node:util';
import { exe, scenarios, skill, variantNames } from './scenarios.mjs';

const { positionals, values } = parseArgs({ allowPositionals: true, options: {
  execute: { type: 'boolean' }, repeat: { type: 'string' }, count: { type: 'string', default: '1' },
} });
if (positionals.length !== 2) throw new Error('Usage: node run.mjs ROOT MODEL [--repeat id,id --count N] [--execute]');
const [directory, model] = positionals;
const root = path.resolve(directory);
const ids = Object.keys(JSON.parse(fs.readFileSync(path.join(root, 'key', 'answers.json'), 'utf8')));
const selected = values.repeat?.split(',') ?? ids;
const count = Number(values.count);
if (!selected.length || new Set(selected).size !== selected.length ||
    selected.some(id => !ids.includes(id) || !scenarios.some(s => s.id === id)) ||
    !Number.isSafeInteger(count) || count < 1 || (!values.repeat && count !== 1))
  throw new Error('Select valid distinct scenarios for repeats and a positive integer count.');

const manifest = path.join(root, 'runs.json');
const plan = fs.existsSync(manifest) ? JSON.parse(fs.readFileSync(manifest, 'utf8')) : { model, runs: [] };
if (plan.model !== model) throw new Error('Use a separate root per model.');
const pending = plan.runs.filter(run => !fs.existsSync(path.join(root, 'runs', run.name, 'status.json')));
if (values.repeat && (pending.length || !plan.runs.length)) throw new Error('Complete the initial run before repeating scenarios.');
if (!plan.runs.length || values.repeat) {
  for (let i = 0; i < count; i++) {
    for (const id of selected) {
      const trial = 1 + Math.max(0, ...plan.runs.filter(r => r.id === id).map(r => r.trial));
      for (let j = 0; j < variantNames.length; j++) {
        const variant = variantNames[(ids.indexOf(id) + trial - 1 + j) % variantNames.length];
        const name = `${id}.${variant}` + (trial === 1 ? '' : `.${trial}`);
        pending.push({ id, variant, trial, name });
      }
    }
  }
  plan.runs.push(...pending);
}
console.log(`${model}: ${pending.length} sessions`, pending.map(r => r.name).join(', '));
if (!values.execute || !pending.length) process.exit(0);
if (!path.isAbsolute(exe) || !fs.existsSync(exe)) throw new Error('Publish agent-kql or set AKQL_EXE to its absolute path.');
const probe = fs.mkdtempSync(path.join(root, 'probe-'));
const check = spawnSync(exe, ['describe'], { env: { ...process.env, AKQL_TRACE_DIR: probe } });
const records = fs.readdirSync(probe);
if (check.status !== 0 || records.length !== 1) throw new Error('CLI tracing unavailable. Republish agent-kql.');
fs.unlinkSync(path.join(probe, records[0]));
fs.rmdirSync(probe);
for (const run of pending) {
  if (fs.existsSync(path.join(root, 'out', `${run.name}.json`)) || fs.existsSync(path.join(root, 'runs', run.name)))
    throw new Error(`Review existing artifacts for ${run.name} before retrying.`);
}
fs.writeFileSync(manifest, JSON.stringify(plan, null, 2));

for (const { id, variant, name } of pending) {
  const dir = path.join(root, 'runs', name);
  const work = path.join(dir, 'work');
  const traces = path.join(dir, 'calls');
  const home = path.join(dir, 'home');
  const dataDir = path.join(root, 'data', id);
  const guide = path.join(work, 'guide.md');
  const outFile = path.join(work, 'answer.json');
  fs.mkdirSync(work, { recursive: true });
  fs.mkdirSync(traces);
  fs.mkdirSync(home);
  if (variant !== 'baseline') fs.copyFileSync(skill, guide);
  const prompt = scenarios.find(s => s.id === id).prompt({ variant, dataDir, outFile, guide });
  fs.writeFileSync(path.join(dir, 'prompt.md'), prompt);
  const args = ['-p', prompt, '--model', model, '--no-auto-update', '--disable-builtin-mcps', '--sandbox',
    '--add-dir', traces, '--add-dir', home,
    '--usage-output-file', path.join(dir, 'usage.json'), '--add-dir', dataDir,
    '--allow-tool', 'shell', '--allow-tool', 'write'];
  if (variant !== 'baseline') args.push('--add-dir', path.dirname(exe));
  const log = fs.openSync(path.join(dir, 'session.log'), 'wx');
  console.log(`Starting ${name}`);
  const start = performance.now();
  // Pass arguments as data, never as PowerShell source (including paths and prompt text).
  const child = spawnSync('pwsh', ['-NoProfile', '-NonInteractive', '-Command',
    '$a = ConvertFrom-Json $env:AKQL_ARGS; Remove-Item Env:AKQL_ARGS; & copilot @a; exit $LASTEXITCODE'], {
    cwd: work, stdio: ['ignore', log, log],
    env: { ...process.env, AKQL_ARGS: JSON.stringify(args), AKQL_TRACE_DIR: traces, AGENT_KQL_HOME: home },
  });
  const seconds = (performance.now() - start) / 1000;
  fs.closeSync(log);
  if (child.error) throw child.error;
  if (fs.existsSync(outFile)) fs.copyFileSync(outFile, path.join(root, 'out', `${name}.json`), fs.constants.COPYFILE_EXCL);
  fs.writeFileSync(path.join(dir, 'status.json'), JSON.stringify({ seconds, exitCode: child.status }));
  if (child.status !== 0 || !fs.existsSync(path.join(dir, 'usage.json')))
    throw new Error(`Session failed or usage missing; inspect ${dir} before resuming.`);
}
