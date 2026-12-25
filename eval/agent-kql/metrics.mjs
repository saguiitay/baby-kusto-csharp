import fs from 'node:fs';
import path from 'node:path';

const read = file => JSON.parse(fs.readFileSync(file, 'utf8'));
const sum = (rows, field) => rows.length && rows.every(row => Number.isFinite(row[field]))
  ? rows.reduce((n, row) => n + row[field], 0) : null;
const ratio = (n, d) => n != null && d ? n / d : null;

export function usageMetrics(usage) {
  const models = Object.values(usage.modelMetrics ?? {}).map(m => m.usage ?? m);
  return {
    aiu: Number.isFinite(usage.totalNanoAiu) ? usage.totalNanoAiu / 1e9 : null,
    inputTokens: sum(models, 'inputTokens'), outputTokens: sum(models, 'outputTokens'),
    cachedInputTokens: sum(models, 'cacheReadTokens') ?? sum(models, 'cachedInputTokens'),
    cacheWriteTokens: sum(models, 'cacheWriteTokens'), reasoningTokens: sum(models, 'reasoningTokens'),
  };
}

export function callMetrics(calls) {
  calls.sort((a, b) => a.startedUtc.localeCompare(b.startedUtc));
  const queries = calls.filter(c => ['recipe', 'run', 'query'].includes(c.command));
  const recipes = queries.filter(c => c.command === 'recipe').length;
  let end = 0, busy = 0;
  for (const call of calls) {
    const start = Date.parse(call.startedUtc);
    busy += Math.max(0, start + call.milliseconds - Math.max(start, end));
    end = Math.max(end, start + call.milliseconds);
  }
  return {
    calls: calls.length, failures: calls.filter(c => c.exitCode !== 0).length,
    recipes, customQueries: queries.length - recipes, failedQueries: queries.filter(c => c.exitCode !== 0).length,
    retries: queries.slice(1).filter((_, i) => queries[i].exitCode !== 0).length,
    firstQuerySuccess: queries.length ? queries[0].exitCode === 0 : null,
    cacheHits: sum(calls, 'cacheHits') ?? 0, responseBytes: sum(calls, 'responseBytes') ?? 0,
    kqlSeconds: busy / 1000,
  };
}

export function trialMetrics(dir) {
  const status = path.join(dir, 'status.json');
  if (!fs.existsSync(status)) throw new Error(`Incomplete trial: ${dir}`);
  const usage = path.join(dir, 'usage.json');
  const traces = path.join(dir, 'calls');
  const calls = fs.readdirSync(traces).filter(f => f.endsWith('.json')).map(f => read(path.join(traces, f)));
  const { seconds, exitCode } = read(status);
  const metrics = callMetrics(calls);
  return { seconds, exitCode, ...usageMetrics(fs.existsSync(usage) ? read(usage) : {}), ...metrics,
    otherSeconds: Math.max(0, seconds - metrics.kqlSeconds) };
}

export function summarize(rows) {
  const totals = { runs: rows.length };
  for (const field of ['score', 'max', 'seconds', 'aiu', 'cost', 'inputTokens', 'cachedInputTokens', 'outputTokens',
    'cacheWriteTokens', 'reasoningTokens', 'calls', 'failures', 'recipes', 'customQueries', 'failedQueries',
    'retries', 'responseBytes', 'cacheHits', 'kqlSeconds', 'otherSeconds']) totals[field] = sum(rows, field);
  const attempted = rows.filter(r => r.firstQuerySuccess != null);
  const observed = rows.filter(r => r.calls != null);
  return { ...totals,
    secondsPerCorrect: ratio(totals.seconds, totals.score), aiuPerCorrect: ratio(totals.aiu, totals.score),
    completePct: 100 * rows.filter(r => r.score === r.max).length / rows.length,
    firstQuerySuccessRate: ratio(attempted.filter(r => r.firstQuerySuccess).length, attempted.length),
    adoptionRate: ratio(attempted.length, observed.length),
  };
}

export function variation(rows) {
  const stats = field => {
    const mean = ratio(sum(rows, field), rows.length);
    if (mean == null) return null;
    const variance = rows.reduce((n, r) => n + (r[field] - mean) ** 2, 0) / (rows.length - 1);
    return { mean, sampleStdDev: Math.sqrt(variance) };
  };
  return { runs: rows.length, score: stats('score'), seconds: stats('seconds'), aiu: stats('aiu') };
}
