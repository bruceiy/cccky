#!/usr/bin/env node
/**
 * Local dashboard + data source for the Usage HUD.
 *
 * Binds to 127.0.0.1 only, reads nothing but the local Codex rollouts, and
 * pushes a formatted snapshot over SSE so the desktop bar and the dashboard
 * page stay in sync without either of them re-implementing the metrics.
 *
 * Usage:
 *   node hud-server.mjs [--port 8724] [--session <id>] [--cwd <dir>] [--lang zh|en]
 */
import { createServer } from 'node:http';
import { statSync } from 'node:fs';
import {
  findRolloutById,
  listRollouts,
  parseEvents,
  pickActiveRollout,
  readFrom,
} from './lib/sessions.mjs';
import { computeLiveness, computeStats, liveView } from './lib/metrics.mjs';
import {
  formatCompactLine,
  formatDuration,
  formatStatsLine,
  formatTokens,
  formatTokensPerSecond,
} from './lib/format.mjs';

const argv = process.argv.slice(2);
const argOf = (name, fallback) => {
  const i = argv.indexOf(name);
  return i >= 0 && argv[i + 1] ? argv[i + 1] : fallback;
};
const PORT = Number(argOf('--port', process.env.HUD_PORT ?? 8724));
const LANG = argOf('--lang', 'zh');
const PINNED_SESSION = argOf('--session', null);
const PINNED_CWD = argOf('--cwd', null);

/** How long a rollout may sit untouched before we stop considering it "active". */
const ACTIVE_WINDOW_MS = 30 * 60 * 1000;

const state = {
  path: null,
  events: [],
  offset: 0,
  carry: '',
  stats: null,
  /** Static activity state, refreshed whenever new bytes land. */
  activity: { turnOpen: false, lastBoundaryMs: null },
  updatedAt: 0,
  fileMtimeMs: 0,
};

const listeners = new Set();

function switchTo(entry) {
  if (state.path === entry.path) return false;
  state.path = entry.path;
  state.events = [];
  state.offset = 0;
  state.carry = '';
  state.stats = null;
  return true;
}

/**
 * Ingest only the bytes appended since the last poll, keeping just the events
 * the metric core reads. A long session's rollout can reach tens of megabytes
 * whose response payloads are never needed, so filtering here is what keeps
 * the HUD's memory flat.
 */
function ingest(text) {
  const combined = state.carry + text;
  const lastNl = combined.lastIndexOf('\n');
  if (lastNl === -1) {
    state.carry = combined;
    return 0;
  }
  state.carry = combined.slice(lastNl + 1);
  const events = parseEvents(combined.slice(0, lastNl), { relevantOnly: true });
  if (events.length > 0) state.events.push(...events);
  return events.length;
}

/**
 * Re-read only the bytes appended since the last poll.
 *
 * Guarded against re-entry: the poll timer and any explicit caller must never
 * read the same byte range twice, or the overlap gets counted twice. A slow
 * read of a 40MB rollout makes that overlap likely, not exotic.
 */
let inFlight = null;
function refresh() {
  if (inFlight) return inFlight;
  inFlight = doRefresh().finally(() => {
    inFlight = null;
  });
  return inFlight;
}

async function doRefresh() {
  if (PINNED_SESSION && !state.path) {
    const found = findRolloutById(PINNED_SESSION);
    if (found) switchTo(found);
  }
  if (!state.path) {
    const active = pickActiveRollout({ cwd: PINNED_CWD ?? undefined });
    if (!active) return false;
    switchTo(active);
  } else if (!PINNED_SESSION) {
    // Follow the user if they move to a newer session.
    const active = pickActiveRollout({ cwd: PINNED_CWD ?? undefined });
    if (active && active.path !== state.path && active.mtimeMs > state.updatedAt) {
      switchTo(active);
    }
  }

  let appended = 0;
  let appendedBytes = 0;
  try {
    const { text, offset } = await readFrom(state.path, state.offset);
    state.offset = offset;
    state.fileMtimeMs = statSync(state.path).mtimeMs;
    if (text !== '') {
      appendedBytes = text.length;
      appended = ingest(text);
    }
  } catch {
    return false;
  }

  // Bytes we cannot use (response payloads are filtered out) still mean the
  // session is alive, so they must not be treated as "nothing happened".
  if (appended === 0 && appendedBytes === 0 && state.stats) return false;

  state.stats = computeStats(state.events);
  state.activity = computeLiveness(state.events);
  state.updatedAt = Date.now();
  return true;
}

/**
 * Every user-visible string is served from here so the PowerShell bar can stay
 * pure ASCII: Windows PowerShell 5.1 reads .ps1 files in the system ANSI
 * codepage, so non-ASCII literals in the script would corrupt on copy.
 */
const LABELS = {
  zh: {
    rateUnit: 'tok/s',
    ttft: 'TTFT',
    cache: '缓存',
    context: '上下文',
    idle: '空闲',
    generating: '生成中',
    working: '运行中',
    lastWrite: '最近写入',
    reading: '正在读取会话…',
    offline: 'HUD 离线',
    refresh: '刷新',
    dashboard: '打开看板',
    copyLine: '复制统计行',
    close: '关闭悬浮条',
    noSession: '没有找到任何 Codex 会话记录。',
  },
  en: {
    rateUnit: 'tok/s',
    ttft: 'TTFT',
    cache: 'Cache',
    context: 'Context',
    idle: 'idle',
    generating: 'generating',
    working: 'working',
    lastWrite: 'last write',
    reading: 'Reading session...',
    offline: 'HUD offline',
    refresh: 'Refresh',
    dashboard: 'Open dashboard',
    copyLine: 'Copy stats line',
    close: 'Close bar',
    noSession: 'No Codex sessions found.',
  },
};

const LABEL_SET = LABELS[LANG] ?? LABELS.zh;

/** Server-side formatting so every surface renders identical text. */
function toSnapshot() {
  const stats = state.stats;
  if (!stats) {
    return {
      ok: false,
      reason: 'no-session',
      message: LABEL_SET.noSession,
      labels: LABEL_SET,
      rollouts: listRollouts().length,
    };
  }
  const { session, tokens, context } = stats;
  // Recomputed per request so the step timer keeps counting between writes.
  const live = liveView(state.activity, { fileMtimeMs: state.fileMtimeMs });
  const stateLabel = live.turnOpen
    ? LABEL_SET.generating
    : live.streaming
      ? LABEL_SET.working
      : LABEL_SET.idle;
  return {
    ok: true,
    path: state.path,
    updatedAt: state.updatedAt,
    session: {
      id: session.id,
      shortId: (session.id ?? '????????').slice(0, 8),
      cwd: session.cwd,
      model: session.model,
      modelProvider: session.modelProvider,
      effort: session.effort,
      cliVersion: session.cliVersion,
      originator: session.originator,
      modelHistory: session.modelHistory,
    },
    raw: {
      turns: stats.turns,
      steps: stats.steps,
      llmMs: stats.llmMs,
      toolMs: stats.toolMs,
      compactionMs: stats.compactionMs,
      ttftAvgMs: stats.ttftAvgMs,
      tokensPerSecond: stats.tokensPerSecond,
      effectiveTokensPerSecond: stats.effectiveTokensPerSecond,
      cacheHitPercent: stats.cacheHitPercent,
      inputTokens: tokens.billedInputTokens,
      outputTokens: tokens.outputTokens,
      cachedInputTokens: tokens.cachedInputTokens,
      contextPercent: context?.percent ?? null,
      contextUsed: context?.usedTokens ?? null,
      contextWindow: context?.window ?? null,
      stale: Date.now() - state.fileMtimeMs > ACTIVE_WINDOW_MS,
      turnOpen: live.turnOpen,
      streaming: live.streaming,
      sinceWriteMs: live.sinceWriteMs,
      stepElapsedMs: live.stepElapsedMs,
      modelChangedAgoMs:
        session.modelChangedAtMs === null ? null : Math.max(0, Date.now() - session.modelChangedAtMs),
    },
    display: {
      labels: LABEL_SET,
      line: formatStatsLine(stats, { lang: LANG }),
      compact: formatCompactLine(stats, { lang: LANG }),
      header: `${(session.id ?? '????????').slice(0, 8)} · ${stats.turns} 轮 · ${stats.steps} 步 · 输出 ${formatTokens(tokens.outputTokens)} tok`,
      /** The model currently being called, with its reasoning effort. */
      model: session.model ?? '—',
      modelBadge: session.model
        ? session.effort
          ? `${session.model} · ${session.effort}`
          : session.model
        : '—',
      modelProvider: session.modelProvider ?? '',
      modelChanged: session.modelHistory.length > 1,
      state: stateLabel,
      stepTimer: live.stepElapsedMs === null ? '' : formatDuration(live.stepElapsedMs),
      sinceWrite: live.sinceWriteMs === null ? '' : formatDuration(live.sinceWriteMs),
      statusText:
        live.turnOpen && live.stepElapsedMs !== null
          ? `${stateLabel} ${formatDuration(live.stepElapsedMs)}`
          : live.sinceWriteMs !== null && live.sinceWriteMs > 5000
            ? `${stateLabel} · ${LABEL_SET.lastWrite} ${formatDuration(live.sinceWriteMs)}`
            : stateLabel,
      rate: stats.tokensPerSecond === null ? '—' : formatTokensPerSecond(stats.tokensPerSecond),
      ttft: stats.ttftAvgMs === null ? '—' : formatDuration(stats.ttftAvgMs),
      cache: stats.cacheHitPercent === null ? '—' : String(stats.cacheHitPercent),
      context: context === null ? '—' : String(context.percent),
      contextText:
        context === null
          ? `${LABEL_SET.context} —`
          : `${LABEL_SET.context} ${formatTokens(context.usedTokens)} / ${formatTokens(context.window)}`,
      input: formatTokens(tokens.billedInputTokens),
      output: formatTokens(tokens.outputTokens),
    },
    turns: stats.turnBreakdown.map((turn, i) => ({
      index: i + 1,
      steps: turn.steps,
      llmMs: turn.llmMs,
      toolMs: turn.toolMs,
      ttftAvgMs: turn.ttftAvgMs,
      tokensPerSecond: turn.tokensPerSecond,
      cacheHitPercent: turn.cacheHitPercent,
      outputTokens: turn.tokens.outputTokens,
    })),
  };
}

function broadcast() {
  const snapshot = JSON.stringify(toSnapshot());
  for (const res of listeners) {
    try {
      res.write(`data: ${snapshot}\n\n`);
    } catch {
      listeners.delete(res);
    }
  }
}

const server = createServer((req, res) => {
  const url = new URL(req.url, `http://127.0.0.1:${PORT}`);

  if (url.pathname === '/api/stats') {
    const body = JSON.stringify(toSnapshot(), null, 2);
    res.writeHead(200, {
      'content-type': 'application/json; charset=utf-8',
      'cache-control': 'no-store',
    });
    res.end(body);
    return;
  }

  if (url.pathname === '/api/stream') {
    res.writeHead(200, {
      'content-type': 'text/event-stream; charset=utf-8',
      'cache-control': 'no-store',
      connection: 'keep-alive',
    });
    res.write(`data: ${JSON.stringify(toSnapshot())}\n\n`);
    listeners.add(res);
    req.on('close', () => listeners.delete(res));
    return;
  }

  res.writeHead(200, { 'content-type': 'text/html; charset=utf-8', 'cache-control': 'no-store' });
  res.end(url.searchParams.get('compact') === '1' ? compactPage() : dashboardPage());
});

function escapeJsonForHtml(value) {
  return JSON.stringify(value).replace(/</g, '\\u003c');
}

function compactPage() {
  return `<!doctype html>
<html lang="zh"><head><meta charset="utf-8"><title>Usage HUD</title>
<style>
  :root { color-scheme: dark; }
  html,body { margin:0; height:100%; background:#181a1f; overflow:hidden;
    font:12px/1.4 "Cascadia Mono", Consolas, ui-monospace, monospace; color:#e6e8ee; }
  #bar { display:flex; align-items:center; gap:14px; padding:0 12px; height:44px; }
  #rate { font-size:17px; font-weight:600; color:#7ee2a8; font-variant-numeric:tabular-nums; }
  .k { color:#8b93a7; }
  .v { color:#e6e8ee; font-variant-numeric:tabular-nums; }
  #ctx { flex:1; height:6px; border-radius:999px; background:#2a2e39; overflow:hidden; min-width:60px; }
  #ctxfill { height:100%; width:0%; background:#4d6bfe; transition:width .25s ease; }
  #id { color:#5f6678; }
  #model { color:#9fb0ff; font-weight:600; }
  #dot { width:7px; height:7px; border-radius:999px; background:#5f6678; flex:none; }
  #dot.on { background:#7ee2a8; animation:pulse 1.1s ease-in-out infinite; }
  @keyframes pulse { 0%,100% { opacity:1 } 50% { opacity:.25 } }
  #timer { color:#8b93a7; font-variant-numeric:tabular-nums; min-width:44px; }
</style></head>
<body>
  <div id="bar">
    <span id="dot"></span>
    <span id="model">—</span>
    <span id="rate">—</span>
    <span><span class="k">TTFT</span> <span class="v" id="ttft">—</span></span>
    <span><span class="k">缓存</span> <span class="v" id="cache">—</span></span>
    <span id="ctx"><span id="ctxfill"></span></span>
    <span class="v" id="ctxtext">—</span>
    <span id="timer"></span>
    <span id="id"></span>
  </div>
<script>
  const es = new EventSource('/api/stream');
  const $ = (id) => document.getElementById(id);
  es.onmessage = (e) => {
    const s = JSON.parse(e.data);
    if (!s.ok) { $('rate').textContent = '无会话'; return; }
    const justSwitched = s.raw.modelChangedAgoMs !== null && s.raw.modelChangedAgoMs < 10000;
    $('model').textContent = s.display.modelBadge;
    $('model').style.color = justSwitched ? '#f59e0b' : '#9fb0ff';
    $('rate').textContent = s.display.rate + ' tok/s';
    $('ttft').textContent = s.display.ttft;
    $('cache').textContent = s.display.cache + '%';
    $('ctxtext').textContent = s.display.context + '%';
    $('ctxfill').style.width = (s.raw.contextPercent ?? 0) + '%';
    $('ctxfill').style.background = (s.raw.contextPercent ?? 0) > 85 ? '#f59e0b' : '#4d6bfe';
    $('dot').className = s.raw.turnOpen ? 'on' : '';
    $('timer').textContent = s.raw.turnOpen && s.display.stepTimer ? '本步 ' + s.display.stepTimer : '';
    $('id').textContent = s.session.shortId + ' · ' + s.raw.steps + ' 步 · ' + s.display.state;
  };
</script>
</body></html>`;
}

function dashboardPage() {
  return `<!doctype html>
<html lang="zh"><head><meta charset="utf-8"><title>Codex Usage</title>
<style>
  :root { color-scheme: dark; --bg:#0f1116; --panel:#171a21; --line:#262b36;
          --fg:#e8eaf0; --dim:#8b93a7; --accent:#7ee2a8; --blue:#4d6bfe; }
  * { box-sizing:border-box; }
  body { margin:0; background:var(--bg); color:var(--fg);
         font:13px/1.5 ui-sans-serif, system-ui, "Segoe UI", "Microsoft YaHei", sans-serif; }
  header { padding:20px 24px 0; }
  h1 { font-size:15px; font-weight:600; margin:0 0 2px; letter-spacing:.01em; }
  .sub { color:var(--dim); font-size:12px; font-variant-numeric:tabular-nums; }
  .line { margin:14px 24px 0; padding:10px 14px; background:var(--panel);
          border:1px solid var(--line); border-radius:10px; color:var(--dim);
          font:12px/1.5 "Cascadia Mono", Consolas, ui-monospace, monospace;
          overflow-x:auto; white-space:nowrap; }
  .cards { display:grid; grid-template-columns:repeat(auto-fit,minmax(150px,1fr));
           gap:12px; padding:16px 24px 0; }
  .card { background:var(--panel); border:1px solid var(--line); border-radius:10px; padding:14px 16px; }
  .card .label { color:var(--dim); font-size:11px; letter-spacing:.04em; text-transform:uppercase; }
  .card .value { font-size:24px; font-weight:600; margin-top:6px; font-variant-numeric:tabular-nums;
                 letter-spacing:-.01em; }
  .card .unit { font-size:12px; color:var(--dim); font-weight:400; margin-left:4px; }
  .card .note { color:var(--dim); font-size:11px; margin-top:4px; }
  section { padding:22px 24px 32px; }
  h2 { font-size:12px; color:var(--dim); font-weight:600; text-transform:uppercase;
       letter-spacing:.06em; margin:0 0 12px; }
  table { width:100%; border-collapse:collapse; font-variant-numeric:tabular-nums; }
  th,td { text-align:right; padding:7px 10px; border-bottom:1px solid var(--line); font-size:12px; }
  th:first-child, td:first-child { text-align:left; }
  th { color:var(--dim); font-weight:500; }
  .barcell { width:38%; }
  .track { height:8px; background:#22262f; border-radius:999px; overflow:hidden; }
  .fill { height:100%; background:var(--blue); border-radius:999px; }
  #stale { color:#f59e0b; }
  #stateDot { display:inline-block; width:7px; height:7px; border-radius:999px;
              background:#5f6678; margin-right:6px; vertical-align:middle; }
  #stateDot.on { background:var(--accent); animation:pulse 1.1s ease-in-out infinite; }
  @keyframes pulse { 0%,100% { opacity:1 } 50% { opacity:.25 } }
  #modelName { color:#9fb0ff; font-weight:600; }
</style></head>
<body>
  <header>
    <h1>Codex 会话用量</h1>
    <div class="sub" id="sub">加载中…</div>
  </header>
  <div class="line" id="line">—</div>
  <div class="cards">
    <div class="card"><div class="label">解码速率</div>
      <div class="value" id="rate">—<span class="unit">tok/s</span></div>
      <div class="note" id="rateNote">按实际流式窗口计算</div></div>
    <div class="card"><div class="label">首 token 平均</div>
      <div class="value" id="ttft">—</div>
      <div class="note">步开始 → 首个输出块</div></div>
    <div class="card"><div class="label">缓存命中</div>
      <div class="value" id="cache">—<span class="unit">%</span></div>
      <div class="note" id="cacheNote">—</div></div>
    <div class="card"><div class="label">上下文占用</div>
      <div class="value" id="ctx">—<span class="unit">%</span></div>
      <div class="note" id="ctxNote">—</div></div>
    <div class="card"><div class="label">Token 收发</div>
      <div class="value" id="tok" style="font-size:19px">—</div>
      <div class="note" id="tokNote">输入 / 输出</div></div>
  </div>
  <section>
    <h2>按轮次</h2>
    <table>
      <thead><tr><th>轮次</th><th>步数</th><th>LLM</th><th>工具</th><th>TTFT</th>
        <th>tok/s</th><th>缓存</th><th>输出</th><th class="barcell">相对速率</th></tr></thead>
      <tbody id="turns"><tr><td colspan="9" style="color:#8b93a7">暂无数据</td></tr></tbody>
    </table>
  </section>
<script>
  const $ = (id) => document.getElementById(id);
  const dur = (ms) => {
    if (ms == null) return '—';
    const s = ms / 1000;
    if (s < 60) return (Math.round(s * 10) / 10) + 's';
    const w = Math.round(s);
    return Math.floor(w / 60) + 'm' + (w % 60) + 's';
  };
  const esc = (s) => String(s).replace(/[&<>]/g, (c) => ({'&':'&amp;','<':'&lt;','>':'&gt;'}[c]));

  function render(s) {
    if (!s.ok) { $('sub').textContent = s.message ?? '无数据'; return; }
    $('sub').innerHTML = '<span id="stateDot" class="' + (s.raw.turnOpen ? 'on' : '') + '"></span>'
      + '<span id="modelName">' + esc(s.display.modelBadge) + '</span>'
      + ' · ' + esc(s.session.shortId)
      + ' · ' + esc(s.session.cwd ?? '?')
      + ' · ' + esc(s.display.state)
      + (s.raw.turnOpen && s.display.stepTimer ? ' · 本步 ' + esc(s.display.stepTimer) : '')
      + (s.raw.stale ? ' · <span id="stale">会话空闲</span>' : '');
    $('line').textContent = s.display.line;
    $('rate').innerHTML = esc(s.display.rate) + '<span class="unit">tok/s</span>';
    const card = s.raw.turnOpen ? '正在生成，本步已用 ' + (s.display.stepTimer || '—') : s.display.state;
    $('rateNote').textContent = (s.raw.effectiveTokensPerSecond
      ? '含等待的有效速率 ' + (Math.round(s.raw.effectiveTokensPerSecond * 10) / 10) + ' tok/s · '
      : '')
      + card;
    $('ttft').textContent = esc(s.display.ttft);
    $('cache').innerHTML = esc(s.display.cache) + '<span class="unit">%</span>';
    $('cacheNote').textContent = '缓存读 ' + s.raw.cachedInputTokens.toLocaleString()
      + ' / 计费输入 ' + s.raw.inputTokens.toLocaleString();
    $('ctx').innerHTML = esc(s.display.context) + '<span class="unit">%</span>';
    $('ctxNote').textContent = s.display.contextText;
    $('tok').textContent = s.display.input + ' / ' + s.display.output;

    const maxRate = Math.max(...s.turns.map((t) => t.tokensPerSecond ?? 0), 1);
    $('turns').innerHTML = s.turns.map((t) => {
      const w = ((t.tokensPerSecond ?? 0) / maxRate) * 100;
      const hot = (t.cacheHitPercent ?? 0) >= 90;
      return '<tr>'
        + '<td>#' + t.index + '</td>'
        + '<td>' + t.steps + '</td>'
        + '<td>' + dur(t.llmMs) + '</td>'
        + '<td>' + (t.toolMs > 0 ? dur(t.toolMs) : '—') + '</td>'
        + '<td>' + dur(t.ttftAvgMs) + '</td>'
        + '<td>' + (t.tokensPerSecond ? Math.round(t.tokensPerSecond * 10) / 10 : '—') + '</td>'
        + '<td>' + (t.cacheHitPercent ?? '—') + (t.cacheHitPercent == null ? '' : '%') + '</td>'
        + '<td>' + t.outputTokens.toLocaleString() + '</td>'
        + '<td class="barcell"><div class="track"><div class="fill" style="width:' + w
        + '%;background:' + (hot ? 'var(--accent)' : 'var(--blue)') + '"></div></div></td>'
        + '</tr>';
    }).join('') || '<tr><td colspan="9" style="color:#8b93a7">暂无数据</td></tr>';
  }

  const es = new EventSource('/api/stream');
  es.onmessage = (e) => render(JSON.parse(e.data));
  es.onerror = () => { $('sub').textContent = '与 HUD 服务断开，正在重连…'; };
</script>
</body></html>`;
}

server.listen(PORT, '127.0.0.1', async () => {
  await refresh();
  broadcast();
  process.stdout.write(`usage-hud listening on http://127.0.0.1:${PORT}/\n`);
  if (!state.stats) {
    process.stdout.write('warning: no Codex session rollout found under ~/.codex/sessions\n');
  }
});

// Poll for appended bytes. Every tick pushes a snapshot even when nothing was
// appended, because the step timer and the since-write age keep moving while
// the rollout file is quiet — that is what makes the surfaces look alive.
const pollTimer = setInterval(async () => {
  await refresh();
  broadcast();
}, 700);

process.on('SIGINT', () => {
  clearInterval(pollTimer);
  server.close(() => process.exit(0));
});

export { server, refresh, toSnapshot, pollTimer };
