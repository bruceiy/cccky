#!/usr/bin/env node
/**
 * Renders the dashboard's inline JavaScript against a DOM stub and asserts that
 * render() actually populates the elements.
 *
 * A page whose script parses can still render nothing -- that is exactly the
 * regression this guards: the markup looked fine while the data never arrived.
 * Syntax checking alone (tools/check-pages.mjs) is not enough, and window
 * screenshots are unreliable when several browsers are open.
 *
 * Usage: node tools/check-render.mjs [port]
 */
import { readFileSync } from 'node:fs';
import { createContext, runInContext } from 'node:vm';
import { get } from 'node:http';
import { resolve } from 'node:path';

const args = process.argv.slice(2);
const dirIndex = args.indexOf('--html-dir');
const htmlDir = dirIndex >= 0 ? resolve(args[dirIndex + 1]) : null;
const portIndex = args.indexOf('--port');
const legacyPort = args.find((arg) => /^\d+$/.test(arg));
const port = Number(portIndex >= 0 ? args[portIndex + 1] : (legacyPort ?? 8724));

function fetchText(path) {
  return new Promise((resolve, reject) => {
    const req = get({ host: '127.0.0.1', port, path }, (res) => {
      let body = '';
      res.setEncoding('utf8');
      res.on('data', (c) => { body += c; });
      res.on('end', () => resolve(body));
    });
    req.on('error', reject);
    req.setTimeout(5000, () => req.destroy(new Error('timeout')));
  });
}

/** Minimal element/DOM stand-ins; any id is created on demand. */
function makeDom() {
  const nodes = new Map();
  const document = {
    getElementById(id) {
      if (!nodes.has(id)) nodes.set(id, { id, textContent: '', innerHTML: '', style: {}, attributes: {}, setAttribute(name, value) { this.attributes[name] = String(value); }, getAttribute(name) { return this.attributes[name] ?? null; } });
      return nodes.get(id);
    },
    // The recent-sessions table wires click handlers through querySelectorAll.
    body: { classList: { toggle() {}, contains() { return false; } } },
    querySelectorAll(selector) {
      if (selector === '#nav3 button') return [{dataset:{tab:'live'},textContent:'实时监控',setAttribute(){}}];
      return [];
    },
  };
  return { nodes, document };
}

function loadScript(html) {
  const match = html.match(/<script>([\s\S]*?)<\/script>/);
  if (!match) throw new Error('no inline <script> block');
  return Array.from(html.matchAll(/<script>([\s\S]*?)<\/script>/g), m => m[1]).join('\n;\n');
}

async function renderPage(name, path, statusPath) {
  const html = htmlDir
    ? readFileSync(resolve(htmlDir, name === 'dashboard' ? 'dashboard.html' : 'compact.html'), 'utf8')
    : await fetchText(path);
  const snapshot = JSON.parse(await fetchText(statusPath));
  const dom = makeDom();

  let streamHandler = null;
  let streamErrorHandler = null;
  let initialFetch = null;

  // Stand-in for /api/sessions so the recent-session list has something to render.
  const fakeSessions = {
    ok: true,
    current: '/fake/current.jsonl',
    rows: [
      {
        id: 'history-session', cwd: 'C:\\fake\\proj', ageMs: 60000, sizeBytes: 1024,
        current: false, ok: true, model: 'fake-model', effort: 'high', turns: 2, steps: 9,
        llmMs: 45000, toolMs: 3000, ttftAvgMs: 1500, tokensPerSecond: 42.5,
        cacheHitPercent: 88, contextPercent: 12, inputTokens: 1000, outputTokens: 500, totalTokens: 1500,
        line: 'fake line',
      },
    ],
  };

  const historySnapshot = snapshot.ok ? JSON.parse(JSON.stringify(snapshot)) : snapshot;
  if (historySnapshot.ok) {
    historySnapshot.path = '/fake/history.jsonl';
    historySnapshot.session.id = 'history-session-full-id';
    historySnapshot.session.shortId = 'history-session';
    historySnapshot.session.model = 'history-model';
    historySnapshot.display.modelBadge = 'history-model';
    historySnapshot.display.line = 'history data';
  }

  const sandbox = {
    document: dom.document,
    location: {hash:''}, addEventListener() {}, scrollTo() {},
    console,
    JSON,
    Math,
    String,
    Object,
    Array,
    Number,
    Date,
    encodeURIComponent,
    decodeURIComponent,
    // The page polls the session list and falls back to setInterval when the
    // event stream drops; both must exist or the script throws on load.
    setInterval: () => 0,
    clearInterval: () => {},
    setTimeout: () => 0,
    clearTimeout: () => {},
    // Route by path: the page reads both the live snapshot and the session list.
    fetch: (url) => {
      const path = String(url).split('?')[0];
      if (path === '/api/sessions') {
        return Promise.resolve({ json: () => Promise.resolve(fakeSessions) });
      }
      if (path === '/api/session') {
        return Promise.resolve({ json: () => Promise.resolve(historySnapshot) });
      }
      initialFetch = true;
      return Promise.resolve({ json: () => Promise.resolve(snapshot) });
    },
    EventSource: function EventSource() {
      return {
        set onmessage(fn) { streamHandler = fn; },
        get onmessage() { return streamHandler; },
        set onerror(fn) { streamErrorHandler = fn; this._err = fn; },
        get onerror() { return this._err; },
      };
    },
  };
  sandbox.window = sandbox;
  sandbox.globalThis = sandbox;
  sandbox.testSnapshot = snapshot;
  sandbox.testSnapshot = snapshot;

  const context = createContext(sandbox);
  runInContext(loadScript(html), context);

  if (typeof streamHandler !== 'function') {
    throw new Error('the page never subscribed to /api/stream');
  }
  if (!initialFetch) {
    throw new Error('the page never did its initial /api/stats fetch');
  }
  if (typeof streamErrorHandler !== 'function') {
    throw new Error('the page never subscribed to EventSource transport errors');
  }

  // Drive a real frame the way the SSE stream would.
  streamHandler({ data: JSON.stringify(snapshot) });
  // Let the page's own fetch().then() chains settle (initial snapshot + session list).
  for (let i = 0; i < 8; i += 1) await Promise.resolve();
  await new Promise((r) => setImmediate(r));

  const text = (id) => (dom.nodes.get(id)?.textContent ?? '');
  const inner = (id) => (dom.nodes.get(id)?.innerHTML ?? '');
  // Some fields are written as innerHTML (they embed a <span class="unit">).
  const shown = (id) => text(id) || inner(id);

  // A broken push channel must remain visibly distinct from successful fallback polling.
  streamErrorHandler();
  if (name === 'dashboard' && !text('connectionText').includes('实时推送中断')) {
    throw new Error('dashboard did not show its EventSource reconnect state');
  }
  if (name === 'compact' && !text('statusLabel').includes('实时推送中断')) {
    throw new Error('compact view did not show its EventSource reconnect state');
  }
  runInContext('render(testSnapshot)', context);
  if (name === 'compact' && !text('statusLabel').includes('实时推送中断')) {
    throw new Error('fallback polling render erased the EventSource reconnect warning');
  }
  const olderThanLatest = JSON.parse(JSON.stringify(snapshot));
  olderThanLatest.updatedAt = Math.max(0, Number(snapshot.updatedAt || 1) - 1);
  streamHandler({ data: JSON.stringify(olderThanLatest) });
  if (name === 'compact' && text('statusLabel').includes('实时推送中断')) {
    throw new Error('compact view stayed disconnected after a stale but live stream event');
  }
  if (name === 'dashboard' && text('connectionText') !== '已连接') {
    throw new Error('dashboard did not clear reconnect state after EventSource resumed');
  }
  if (snapshot.ok) {
    const checks = [
      ['rate', () => shown('rate').length > 0 && shown('rate') !== '—'],
      // The dashboard writes this with innerHTML (it embeds a unit span) and the
      // compact bar with textContent, so accept whichever the page used.
      ['cache', () => shown('cache').includes('%')],
      ['ttft', () => shown('ttft').length > 0],
    ];
    for (const [id, ok] of checks) {
      if (!ok()) throw new Error(`#${id} was not populated (got ${JSON.stringify(shown(id))})`);
    }
    if (name === 'dashboard') {
      if (!inner('sub').includes(snapshot.display.modelBadge)) {
        throw new Error('#sub does not show the model badge; got ' + JSON.stringify(inner('sub')));
      }
      if (!text('line').includes('tok/s') && !text('line').includes('轮')) {
        throw new Error('#line was not populated; got ' + JSON.stringify(text('line')));
      }
      if (snapshot.turns.length > 0 && !inner('turns').includes('</tr>')) {
        throw new Error('#turns was not populated');
      }
      if (text('tok').indexOf('/') < 0) throw new Error('#tok was not populated');
      const rows = inner('sessions');
      if (!rows.includes('1,500') || !rows.includes('12%')) throw new Error('session total or context missing');
      if (!rows.includes('history-session')) {
        throw new Error('#sessions (recent session list) was not populated; got ' + JSON.stringify(rows.slice(0, 120)));
      }
    }
    if (name === 'dashboard') {
      // Live SSE updates may continue while a history row is open, but may not
      // replace the selected historical view. Returning must reveal the newest live snapshot.
      runInContext("showSession('history-session')", context);
      for (let i = 0; i < 6; i += 1) await Promise.resolve();
      await new Promise((r) => setImmediate(r));
      if (!inner('sub').includes('history-model')) {
        throw new Error('history selection did not render its own session');
      }
      const latest = JSON.parse(JSON.stringify(snapshot));
      latest.updatedAt = Number(snapshot.updatedAt || 0) + 1000;
      latest.path = '/fake/new-live.jsonl';
      latest.session.id = 'new-live-session';
      latest.session.shortId = 'new-live';
      latest.display.modelBadge = 'new-live-model';
      streamHandler({ data: JSON.stringify(latest) });
      if (!inner('sub').includes('history-model')) {
        throw new Error('a live update overwrote the selected history view');
      }
      runInContext('backToLive()', context);
      if (!inner('sub').includes('new-live-model')) {
        throw new Error('returning to live did not show the newest snapshot');
      }
    }

    const switching = {
      ok: false, reason: 'switching', message: '正在切换会话并读取数据…',
      path: '/fake/pending.jsonl', updatedAt: Number(snapshot.updatedAt || 0) + 2000,
    };
    streamHandler({ data: JSON.stringify(switching) });
    if (name === 'dashboard') {
      if (!text('sub').includes(switching.message) || !text('rate').includes('—')
          || !text('cache').includes('—') || !inner('turns').includes(switching.message)) {
        throw new Error('dashboard kept old session metrics visible during a switch');
      }
    } else if (!text('rate').includes('切换中') || !text('model').includes('—')) {
      throw new Error('compact bar did not clear old session values during a switch');
    }
    return `${name}: rendered and cleared stale values on session switch (turns=${snapshot.turns.length})`;
  }

  // No session: the page must say so instead of staying blank. The dashboard
  // explains it in #sub and the turns table; the compact bar has neither, so it
  // writes the reason over the rate.
  const said = name === 'dashboard' ? shown('sub') : shown('rate');
  if (!said || (name === 'dashboard' && !said.includes(snapshot.message))) {
    throw new Error(`${name}: empty state did not surface a reason; got ${JSON.stringify(said)}`);
  }
  return `${name}: empty state explained ("${said}")`;
}

const results = [];
try {
  results.push(await renderPage('dashboard', '/', '/api/stats'));
  results.push(await renderPage('compact', '/?compact=1', '/api/stats'));
} catch (err) {
  console.log(`FAIL  ${err.message}`);
  process.exit(1);
}
for (const r of results) console.log(`ok    ${r}`);
console.log('\nrender checks passed');
