#!/usr/bin/env node
/**
 * codex-usage — read a Codex session rollout and report token throughput,
 * cache-hit rate, TTFT and context occupancy, in the same shape as the
 * DeepSeek Harness stats line.
 *
 * Usage:
 *   node usage.mjs                     # newest active session
 *   node usage.mjs --latest            # same, explicit
 *   node usage.mjs --session <id>      # pick by thread/session id
 *   node usage.mjs --file <rollout>    # exact rollout file
 *   node usage.mjs --list              # recent sessions
 *   node usage.mjs --turns             # per-turn breakdown
 *   node usage.mjs --json              # machine-readable
 *   node usage.mjs --watch             # stay attached and re-print on change
 */
import { basename } from 'node:path';
import {
  findRolloutById,
  listRollouts,
  pickActiveRollout,
  peekSessionMeta,
  readRollout,
} from './lib/sessions.mjs';
import { computeStats } from './lib/metrics.mjs';
import { formatDuration, formatStatsLine, formatTokens } from './lib/format.mjs';

function parseArgs(argv) {
  const opts = { lang: 'zh', json: false, turns: false, watch: false, list: false, withContext: true };
  for (let i = 0; i < argv.length; i += 1) {
    const arg = argv[i];
    switch (arg) {
      case '--file':
        opts.file = argv[++i];
        break;
      case '--session':
        opts.session = argv[++i];
        break;
      case '--cwd':
        opts.cwd = argv[++i];
        break;
      case '--latest':
        break;
      case '--json':
        opts.json = true;
        break;
      case '--turns':
        opts.turns = true;
        break;
      case '--watch':
        opts.watch = true;
        break;
      case '--list':
        opts.list = true;
        break;
      case '--lang':
        opts.lang = argv[++i];
        break;
      case '--no-context':
        opts.withContext = false;
        break;
      case '--help':
      case '-h':
        opts.help = true;
        break;
      default:
        break;
    }
  }
  return opts;
}

function printHelp() {
  process.stdout.write(
    [
      'codex-usage — Codex 会话 token 速率 / 缓存命中 / 上下文占用',
      '',
      '  node usage.mjs [--latest] [--session <id>] [--file <rollout>]',
      '                 [--cwd <dir>] [--turns] [--json] [--watch] [--lang zh|en]',
      '                 [--list] [--no-context]',
      '',
    ].join('\n'),
  );
}

function describeRollout(entry) {
  const meta = peekSessionMeta(entry.path) ?? {};
  const when = new Date(entry.mtimeMs).toLocaleString();
  const id = (meta.id ?? basename(entry.path)).slice(0, 8);
  const cwd = meta.cwd ?? '?';
  return `${id}  ${when}  ${formatTokens(entry.size)}B  ${cwd}`;
}

async function loadEvents(opts) {
  let entry = null;
  if (opts.file) {
    entry = { path: opts.file };
  } else if (opts.session) {
    entry = findRolloutById(opts.session);
    if (!entry) {
      process.stderr.write(`找不到会话: ${opts.session}\n`);
      process.exitCode = 2;
      return null;
    }
  } else {
    entry = pickActiveRollout({ cwd: opts.cwd });
    if (!entry) {
      process.stderr.write('没有找到任何 Codex 会话记录。\n');
      process.exitCode = 2;
      return null;
    }
  }
  const events = await readRollout(entry.path);
  return { entry, events };
}

function renderOnce(stats, opts) {
  if (opts.json) {
    process.stdout.write(`${JSON.stringify(stats, null, 2)}\n`);
    return;
  }
  process.stdout.write(`${formatStatsLine(stats, { lang: opts.lang, withContext: opts.withContext })}\n`);
  if (opts.turns && stats.turnBreakdown.length > 0) {
    process.stdout.write('\n');
    for (const [i, turn] of stats.turnBreakdown.entries()) {
      const parts = [
        `#${i + 1}`,
        `${turn.steps} 步`,
        `LLM ${formatDuration(turn.llmMs)}`,
        turn.toolMs > 0 ? `工具 ${formatDuration(turn.toolMs)}` : null,
        turn.ttftAvgMs !== null ? `TTFT ${formatDuration(turn.ttftAvgMs)}` : null,
        turn.tokensPerSecond !== null ? `${Math.round(turn.tokensPerSecond * 10) / 10} tok/s` : null,
        turn.cacheHitPercent !== null ? `缓存 ${turn.cacheHitPercent}%` : null,
        `输出 ${formatTokens(turn.tokens.outputTokens)}`,
      ].filter(Boolean);
      process.stdout.write(`${parts.join('  ')}\n`);
    }
  }
}

async function main() {
  const opts = parseArgs(process.argv.slice(2));
  if (opts.help) return printHelp();

  if (opts.list) {
    const rollouts = listRollouts().slice(0, 25);
    if (rollouts.length === 0) {
      process.stdout.write('没有找到任何 Codex 会话记录。\n');
      return;
    }
    for (const entry of rollouts) process.stdout.write(`${describeRollout(entry)}\n`);
    return;
  }

  const loaded = await loadEvents(opts);
  if (!loaded) return;
  const { entry, events } = loaded;
  let stats = computeStats(events);
  renderOnce(stats, opts);

  if (!opts.watch) return;

  // Follow the rollout until killed, reprinting whenever new events land.
  const { statSync } = await import('node:fs');
  let lastSize = statSync(entry.path).size;
  let lastEvents = events;
  process.stdout.write('\n—— 监听中（Ctrl+C 退出）——\n');
  for (;;) {
    await new Promise((r) => setTimeout(r, 1000));
    let size = lastSize;
    try {
      size = statSync(entry.path).size;
    } catch {
      continue;
    }
    if (size === lastSize) continue;
    lastSize = size;
    const fresh = await readRollout(entry.path);
    if (fresh.length === lastEvents.length) continue;
    lastEvents = fresh;
    stats = computeStats(fresh);
    process.stdout.write(`\r\x1b[2K${formatStatsLine(stats, { lang: opts.lang, withContext: opts.withContext })}\n`);
  }
}

main().catch((err) => {
  process.stderr.write(`${err?.stack ?? err}\n`);
  process.exitCode = 1;
});
