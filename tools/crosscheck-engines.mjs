#!/usr/bin/env node
/**
 * Cross-check the shipped C# engine against the Node reference implementation.
 *
 * The two engines are independent ports of the same timing model, and only the
 * Node one has unit tests. This runs both over real rollouts and diffs the
 * numbers, so a drift in the shipping engine cannot go unnoticed.
 *
 * Usage: node tools/crosscheck-engines.mjs [count]
 */
import { execFileSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';
import { dirname, join } from 'node:path';
import { existsSync, readdirSync, statSync } from 'node:fs';
import { homedir } from 'node:os';

const here = dirname(fileURLToPath(import.meta.url));
const root = join(here, '..');
const exe = join(root, 'dist', 'cccky codex悬浮窗.exe');
const nodeEngine = join(root, 'plugins', 'codex-usage-hud', 'scripts', 'usage.mjs');
const count = Number(process.argv[2] ?? 5);

if (!existsSync(exe)) {
  console.error('FAIL  the exe has not been built yet: ' + exe);
  process.exit(1);
}

/** Every rollout on disk, newest first. */
function rollouts() {
  const home = process.env.CODEX_HOME ?? join(homedir(), '.codex');
  const base = join(home, 'sessions');
  const out = [];
  const walk = (dir) => {
    for (const e of readdirSync(dir, { withFileTypes: true })) {
      const full = join(dir, e.name);
      if (e.isDirectory()) walk(full);
      else if (e.name.startsWith('rollout-') && e.name.endsWith('.jsonl')) {
        out.push({ path: full, name: e.name, mtime: statSync(full).mtimeMs, size: statSync(full).size });
      }
    }
  };
  if (existsSync(base)) walk(base);
  out.sort((a, b) => b.mtime - a.mtime);
  return out;
}

/** The 8-char session id inside a rollout file name. */
function idOf(path) {
  const name = path.split(/[\\/]/).pop();
  const i = name.indexOf('rollout-');
  return i < 0 ? '' : name.substr(i + 8 + 20, 8);
}

function run(cmd, args) {
  const out = execFileSync(cmd, args, { encoding: 'utf8', maxBuffer: 64 * 1024 * 1024 });
  return JSON.parse(out);
}

/**
 * Fields both engines must agree on, with the tolerance used for each.
 * The exe's snapshot keeps scalars under `raw` (its `turns` is the per-turn
 * array), while the Node engine's --json is flat -- so read the exe shape first.
 */
const checks = [
  ['turns', (s) => s.raw?.turns ?? s.turns, 0],
  ['steps', (s) => s.raw?.steps ?? s.steps, 0],
  ['outputTokens', (s) => s.raw?.outputTokens ?? s.tokens?.outputTokens, 0],
  ['cachedInputTokens', (s) => s.raw?.cachedInputTokens ?? s.tokens?.cachedInputTokens, 0],
  ['billedInput', (s) => s.raw?.inputTokens ?? s.tokens?.billedInputTokens, 0],
  ['llmMs', (s) => s.raw?.llmMs ?? s.llmMs, 1],
  ['toolMs', (s) => s.raw?.toolMs ?? s.toolMs, 1],
  ['compactionMs', (s) => s.raw?.compactionMs ?? s.compactionMs, 1],
  ['ttftAvgMs', (s) => s.raw?.ttftAvgMs ?? s.ttftAvgMs, 1],
  ['ttftMedianMs', (s) => s.raw?.ttftMedianMs ?? s.ttftMedianMs, 1],
  ['tokensPerSecond', (s) => s.raw?.tokensPerSecond ?? s.tokensPerSecond, 0.05],
  ['cacheHitPercent', (s) => s.raw?.cacheHitPercent ?? s.cacheHitPercent, 0.001],
  ['contextPercent', (s) => s.raw?.contextPercent ?? s.context?.percent, 0.001],
  ['model', (s) => s.session?.model, null],
];

function near(a, b, tol) {
  if (a === null || a === undefined || b === null || b === undefined) return a === b;
  if (typeof a === 'string' || typeof b === 'string') return a === b;
  return Math.abs(Number(a) - Number(b)) <= tol;
}

const all = rollouts();
if (all.length === 0) {
  console.error('FAIL  no rollouts found to compare');
  process.exit(1);
}

let failed = 0;
let compared = 0;
for (const r of all.slice(0, count)) {
  const id = idOf(r.path);
  let a;
  let b;
  try {
    a = run(process.execPath, [nodeEngine, '--session', id, '--json']);
    b = run(exe, ['--session', id, '--json']);
  } catch (err) {
    console.log(`FAIL  ${id}: could not run both engines (${err.message.split('\n')[0]})`);
    failed += 1;
    continue;
  }

  const diffs = [];
  for (const [label, pick, tol] of checks) {
    const va = pick(a);
    const vb = pick(b);
    if (!near(va, vb, tol)) diffs.push(`${label}: node=${va} csharp=${vb}`);
  }

  compared += 1;
  if (diffs.length === 0) {
    console.log(`ok    ${id}  (steps=${a.steps ?? a.raw?.steps}, size=${(r.size / 1024 / 1024).toFixed(1)}MB)`);
  } else {
    failed += 1;
    console.log(`FAIL  ${id}`);
    for (const d of diffs) console.log('        ' + d);
  }
}

console.log(`\ncompared ${compared} session(s), ${failed} mismatch(es)`);
if (failed > 0) process.exit(1);
