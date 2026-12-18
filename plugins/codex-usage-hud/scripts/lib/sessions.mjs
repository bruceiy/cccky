/**
 * Session discovery + rollout reading.
 *
 * Codex writes one JSONL "rollout" per session under
 * `$CODEX_HOME/sessions/YYYY/MM/DD/rollout-<iso>-<threadId>[_<fork>].jsonl`.
 * Every line is one event; lines are appended as the turn progresses.
 */
import {
  createReadStream,
  statSync,
  readdirSync,
  existsSync,
  openSync,
  readSync,
  closeSync,
} from 'node:fs';
import { readFile } from 'node:fs/promises';
import { homedir } from 'node:os';
import { join, basename } from 'node:path';

/** Resolve the Codex home directory. */
export function codexHome() {
  const fromEnv = process.env.CODEX_HOME;
  if (fromEnv && fromEnv.trim() !== '') return fromEnv.trim();
  return join(homedir(), '.codex');
}

/** Directory holding all rollout files. */
export function sessionsRoot() {
  return join(codexHome(), 'sessions');
}

function normalizePath(p) {
  if (typeof p !== 'string') return '';
  return p.replace(/[\\/]+$/, '').replace(/\//g, '\\').toLowerCase();
}

/** Read the first `bytes` of a file as UTF-8, without loading the whole thing. */
function readPrefix(path, bytes) {
  const size = statSync(path).size;
  const len = Math.min(bytes, size);
  const buf = Buffer.allocUnsafe(len);
  const fd = openSync(path, 'r');
  try {
    readSync(fd, buf, 0, len, 0);
  } finally {
    closeSync(fd);
  }
  return buf.toString('utf8');
}

/**
 * Every rollout file on disk, newest first.
 * @returns {{path: string, mtimeMs: number, size: number}[]}
 */
export function listRollouts() {
  const root = sessionsRoot();
  if (!existsSync(root)) return [];
  const found = [];
  const walk = (dir) => {
    let entries;
    try {
      entries = readdirSync(dir, { withFileTypes: true });
    } catch {
      return;
    }
    for (const entry of entries) {
      const full = join(dir, entry.name);
      if (entry.isDirectory()) {
        walk(full);
        continue;
      }
      if (!entry.name.startsWith('rollout-') || !entry.name.endsWith('.jsonl')) continue;
      try {
        const st = statSync(full);
        found.push({ path: full, mtimeMs: st.mtimeMs, size: st.size });
      } catch {
        /* file vanished mid-scan */
      }
    }
  };
  walk(root);
  found.sort((a, b) => b.mtimeMs - a.mtimeMs);
  return found;
}

/** Read just the session_meta line of a rollout. */
export function peekSessionMeta(path) {
  try {
    for (const line of readPrefix(path, 64 * 1024).split('\n')) {
      if (!line.includes('"session_meta"')) continue;
      try {
        const parsed = JSON.parse(line);
        if (parsed?.type === 'session_meta') return parsed.payload ?? {};
      } catch {
        /* partial line */
      }
    }
  } catch {
    /* unreadable */
  }
  return null;
}

/**
 * The rollout most likely to be the one the user is looking at right now.
 * Prefers recently-touched files, and among those the one whose session cwd
 * matches `opts.cwd`.
 * @param {{cwd?: string, withinMs?: number}} [opts]
 */
export function pickActiveRollout(opts = {}) {
  const withinMs = opts.withinMs ?? 30 * 60 * 1000;
  const candidates = listRollouts();
  if (candidates.length === 0) return null;
  const cutoff = Date.now() - withinMs;
  const fresh = candidates.filter((c) => c.mtimeMs >= cutoff);
  const pool = fresh.length > 0 ? fresh : candidates;
  if (!opts.cwd) return pool[0];
  const wanted = normalizePath(opts.cwd);
  for (const candidate of pool.slice(0, 40)) {
    const meta = peekSessionMeta(candidate.path);
    if (meta && normalizePath(meta.cwd) === wanted) return candidate;
  }
  return pool[0];
}

/** Find a rollout by session/thread id (substring match accepted). */
export function findRolloutById(id) {
  const needle = String(id).toLowerCase();
  return listRollouts().find((c) => basename(c.path).toLowerCase().includes(needle)) ?? null;
}

/**
 * Parse rollout text into event objects, tolerating a trailing partial line.
 * @param {string} text
 * @param {{relevantOnly?: boolean}} [opts] - drop events the metric core ignores
 */
export function parseEvents(text, opts = {}) {
  const events = [];
  let start = 0;
  while (start < text.length) {
    const nl = text.indexOf('\n', start);
    const end = nl === -1 ? text.length : nl;
    const line = text.slice(start, end).trim();
    start = end + 1;
    if (line === '' || line[0] !== '{') continue;
    try {
      const parsed = JSON.parse(line);
      if (opts.relevantOnly && !isRelevantEvent(parsed)) continue;
      events.push(parsed);
    } catch {
      // A rollout being appended to right now ends in a partial line — expected.
    }
  }
  return events;
}

/**
 * Event kinds the metric core actually reads. Response payloads (reasoning
 * text, tool output, images) are the bulk of a rollout and are never needed,
 * so callers that hold a whole session in memory should filter them out.
 */
const RELEVANT_EVENT_TYPES = new Set(['session_meta', 'turn_context', 'token_usage_record']);
const RELEVANT_EVENT_MSG_TYPES = new Set([
  'task_started',
  'task_complete',
  'item_completed',
  'token_count',
  // Emitted the moment the user switches model / reasoning effort.
  'thread_settings_applied',
]);

export function isRelevantEvent(event) {
  if (RELEVANT_EVENT_TYPES.has(event?.type)) return true;
  if (event?.type === 'event_msg') return RELEVANT_EVENT_MSG_TYPES.has(event?.payload?.type);
  return false;
}

/** Read and parse a whole rollout file. */
export async function readRollout(path, opts = {}) {
  return parseEvents(await readFile(path, 'utf8'), opts);
}

export async function fileSize(path) {
  return statSync(path).size;
}

/** Read everything appended after `offset`; returns the new offset. */
export async function readFrom(path, offset) {
  const size = statSync(path).size;
  if (size <= offset) return { text: '', offset: size };
  return { text: await readRange(path, offset, size), offset: size };
}

function readRange(path, start, end) {
  return new Promise((resolve, reject) => {
    const chunks = [];
    const stream = createReadStream(path, { start, end: end - 1 });
    stream.on('data', (c) => chunks.push(c));
    stream.on('end', () => resolve(Buffer.concat(chunks).toString('utf8')));
    stream.on('error', reject);
  });
}

function sleep(ms) {
  return new Promise((r) => setTimeout(r, ms));
}

/**
 * Stream a rollout file, following appended bytes until `signal` aborts.
 * @param {string} path
 * @param {{fromByte?: number, pollMs?: number, signal?: AbortSignal, onBatch: (events: object[], offset: number) => void}} opts
 */
export async function tailRollout(path, opts) {
  const pollMs = opts.pollMs ?? 400;
  let offset = opts.fromByte ?? 0;
  let carry = '';
  while (!opts.signal?.aborted) {
    let size = 0;
    try {
      size = statSync(path).size;
    } catch {
      await sleep(pollMs);
      continue;
    }
    if (size > offset) {
      const chunk = await readRange(path, offset, size);
      offset = size;
      const text = carry + chunk;
      const lastNl = text.lastIndexOf('\n');
      if (lastNl === -1) {
        carry = text;
      } else {
        carry = text.slice(lastNl + 1);
        const events = parseEvents(text.slice(0, lastNl));
        if (events.length > 0) opts.onBatch(events, offset);
      }
    }
    await sleep(pollMs);
  }
}
