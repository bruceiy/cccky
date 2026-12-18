#!/usr/bin/env node
/**
 * End-to-end test for the HUD server's session discovery and incremental tail.
 *
 * Run: node --test tests/
 *
 * Uses a throwaway CODEX_HOME so the real sessions are never touched.
 */
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { mkdtempSync, mkdirSync, writeFileSync, appendFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';

const T0 = Date.UTC(2026, 0, 1, 0, 0, 0);
const iso = (ms) => new Date(T0 + ms).toISOString();

let ordinal = 0;
const event = (type, payload, offsetMs) =>
  `${JSON.stringify({ timestamp: iso(offsetMs), ordinal: (ordinal += 1), type, payload })}\n`;

function seedRollout(dir) {
  const file = join(dir, 'sessions', '2026', '01', '01', 'rollout-2026-01-01T00-00-00-test.jsonl');
  mkdirSync(join(dir, 'sessions', '2026', '01', '01'), { recursive: true });
  writeFileSync(
    file,
    [
      event('session_meta', { id: 'hud-test-session', cwd: 'C:\\tmp', model: 'synthetic' }, -10),
      event('event_msg', { type: 'task_started', turn_id: 't1', started_at: T0 / 1000 }, 0),
      event(
        'event_msg',
        {
          type: 'item_completed',
          turn_id: 't1',
          item: { type: 'Reasoning' },
          started_at_ms: T0 + 1000,
          completed_at_ms: T0 + 3000,
        },
        3000,
      ),
      event('token_usage_record', {
        turn_id: 't1',
        usage: {
          input_tokens: 1000,
          cached_input_tokens: 900,
          cache_write_input_tokens: 0,
          output_tokens: 200,
          total_tokens: 1200,
        },
      }, 4000),
      event('event_msg', {
        type: 'token_count',
        info: {
          total_token_usage: {
            input_tokens: 1000,
            cached_input_tokens: 900,
            output_tokens: 200,
            total_tokens: 1200,
          },
          last_token_usage: { input_tokens: 1000, output_tokens: 200 },
          model_context_window: 10000,
        },
      }, 4000),
    ].join(''),
  );
  return file;
}

const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

test('hud server discovers a session and follows appended events', async () => {
  const home = mkdtempSync(join(tmpdir(), 'usage-hud-'));
  const rollout = seedRollout(home);

  // The module reads these at import time.
  process.env.CODEX_HOME = home;
  process.env.HUD_PORT = '8791';
  process.argv = [process.argv[0], 'hud-server.mjs', '--port', '8791'];

  const mod = await import(
    new URL('../plugins/codex-usage-hud/scripts/hud-server.mjs', import.meta.url).href
  );
  try {
    await mod.refresh();
    const first = mod.toSnapshot();
    assert.equal(first.ok, true);
    assert.equal(first.session.id, 'hud-test-session');
    assert.equal(first.raw.steps, 1);
    assert.equal(first.raw.cacheHitPercent, 90);
    assert.equal(first.raw.contextPercent, 12);
    // 200 output tokens over a 2000ms streaming window
    assert.equal(first.raw.tokensPerSecond, 100);
    assert.ok(first.display.line.includes('1 轮 · 1 步'));

    // Appending a second step must be picked up without re-reading the file.
    appendFileSync(
      rollout,
      event('event_msg', { type: 'task_started', turn_id: 't2', started_at: (T0 + 10000) / 1000 }, 10000) +
        event('event_msg', {
          type: 'item_completed',
          turn_id: 't2',
          item: { type: 'AgentMessage' },
          started_at_ms: T0 + 11000,
          completed_at_ms: T0 + 13000,
        }, 13000) +
        event('token_usage_record', {
          turn_id: 't2',
          usage: {
            input_tokens: 500,
            cached_input_tokens: 500,
            cache_write_input_tokens: 0,
            output_tokens: 100,
            total_tokens: 600,
          },
        }, 14000),
    );

    await sleep(200); // let the append land
    await mod.refresh();
    const second = mod.toSnapshot();
    assert.equal(second.raw.steps, 2);
    assert.equal(second.raw.turns, 2);
    assert.ok(second.turns.length === 2);
    assert.notEqual(second.updatedAt, first.updatedAt);

    // Idempotent: a refresh with nothing new must not double count.
    await mod.refresh();
    assert.equal(mod.toSnapshot().raw.steps, 2);
  } finally {
    clearInterval(mod.pollTimer);
    mod.server.close();
    await sleep(50);
  }
});
