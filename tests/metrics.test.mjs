#!/usr/bin/env node
/**
 * Unit tests for the metric core.
 *
 * Run: node --test tests/
 *
 * The fixture is fully synthetic so every expected value below is derived by
 * hand from the documented timing model, not copied from real output.
 */
import { test } from 'node:test';
import assert from 'node:assert/strict';

import { computeStats, computeLiveness, liveView } from '../plugins/codex-usage-hud/scripts/lib/metrics.mjs';
import { parseEvents } from '../plugins/codex-usage-hud/scripts/lib/sessions.mjs';
import { formatTokens, formatDuration, formatStatsLine } from '../plugins/codex-usage-hud/scripts/lib/format.mjs';

// 2026-01-01T00:00:00.000Z
const T0 = 1767225600000;
const iso = (offsetMs) => new Date(T0 + offsetMs).toISOString();

let ordinal = 0;
const ev = (type, payload, offsetMs) => ({
  timestamp: iso(offsetMs),
  ordinal: (ordinal += 1),
  type,
  payload,
});

/**
 * One turn, two LLM steps, one tool call, one compaction.
 *
 *   step 1: starts at 0ms, first output at 2000ms, streams until 6000ms,
 *           response lands at 7000ms, 200 output tokens
 *   tool:   8000ms -> 9000ms
 *   step 2: starts at 9000ms, no observed output items, response at 12000ms
 *   compaction: 13000ms -> 15000ms
 */
function fixture() {
  return [
    ev(
      'session_meta',
      {
        id: 'synthetic-session',
        cwd: 'C:\\work',
        model: 'synthetic-model',
        cli_version: '0.0.0',
        timestamp: iso(0),
      },
      -10,
    ),
    ev('event_msg', { type: 'task_started', turn_id: 'turn-1', started_at: T0 / 1000 }, 0),
    ev(
      'event_msg',
      {
        type: 'item_completed',
        turn_id: 'turn-1',
        item: { type: 'Reasoning' },
        started_at_ms: T0 + 2000,
        completed_at_ms: T0 + 4000,
      },
      4000,
    ),
    ev(
      'event_msg',
      {
        type: 'item_completed',
        turn_id: 'turn-1',
        item: { type: 'AgentMessage' },
        started_at_ms: T0 + 4000,
        completed_at_ms: T0 + 6000,
      },
      6000,
    ),
    ev(
      'token_usage_record',
      {
        turn_id: 'turn-1',
        usage: {
          input_tokens: 1000,
          cached_input_tokens: 800,
          cache_write_input_tokens: 0,
          output_tokens: 200,
          reasoning_output_tokens: 100,
          total_tokens: 1200,
        },
      },
      7000,
    ),
    ev(
      'event_msg',
      {
        type: 'item_completed',
        turn_id: 'turn-1',
        item: { type: 'CommandExecution' },
        started_at_ms: T0 + 8000,
        completed_at_ms: T0 + 9000,
      },
      9000,
    ),
    ev(
      'token_usage_record',
      {
        turn_id: 'turn-1',
        usage: {
          input_tokens: 1500,
          cached_input_tokens: 1400,
          cache_write_input_tokens: 0,
          output_tokens: 100,
          reasoning_output_tokens: 0,
          total_tokens: 1600,
        },
      },
      12000,
    ),
    ev(
      'event_msg',
      {
        type: 'item_completed',
        turn_id: 'turn-1',
        item: { type: 'ContextCompaction' },
        started_at_ms: T0 + 13000,
        completed_at_ms: T0 + 15000,
      },
      15000,
    ),
    ev(
      'event_msg',
      {
        type: 'token_count',
        info: {
          total_token_usage: {
            input_tokens: 2500,
            cached_input_tokens: 2200,
            cache_write_input_tokens: 0,
            output_tokens: 300,
            reasoning_output_tokens: 100,
            total_tokens: 2800,
          },
          last_token_usage: { input_tokens: 1500, output_tokens: 100 },
          model_context_window: 10000,
        },
        rate_limits: { limit_id: 'synthetic' },
      },
      15000,
    ),
  ];
}

test('turn, step and duration accounting', () => {
  const stats = computeStats(fixture());
  assert.equal(stats.turns, 1);
  assert.equal(stats.steps, 2);
  // step 1: 0 -> 7000, step 2: 9000 -> 12000
  assert.equal(stats.llmMs, 7000 + 3000);
  assert.equal(stats.toolMs, 1000);
  assert.equal(stats.compactionMs, 2000);
});

test('TTFT is measured from step start to the first output item', () => {
  const stats = computeStats(fixture());
  assert.equal(stats.ttftSteps, 1);
  assert.equal(stats.ttftAvgMs, 2000);
});

test('throughput uses the streaming window, not the whole step', () => {
  const stats = computeStats(fixture());
  assert.equal(stats.decodeMs, 4000); // 2000ms -> 6000ms
  assert.equal(stats.decodeTokens, 200);
  assert.equal(stats.tokensPerSecond, 50);
  // The unobserved second step must not dilute the decode rate.
  assert.ok(stats.effectiveTokensPerSecond !== stats.tokensPerSecond);
});

test('cache hit is cached / (input + cache_write)', () => {
  const stats = computeStats(fixture());
  assert.equal(stats.tokens.inputTokens, 2500);
  assert.equal(stats.tokens.cachedInputTokens, 2200);
  assert.equal(stats.tokens.billedInputTokens, 2500);
  assert.equal(stats.cacheHitPercent, 88);
  assert.equal(stats.tokens.outputTokens, 300);
});

test('context occupancy comes from the last sample over the window', () => {
  const stats = computeStats(fixture());
  assert.deepEqual(stats.context, { usedTokens: 1600, window: 10000, percent: 16 });
});

test('a partial trailing line never breaks parsing', () => {
  const text = [
    JSON.stringify({ timestamp: iso(0), ordinal: 1, type: 'session_meta', payload: { id: 'x' } }),
    '{"timestamp":"2026-01-01T00:00:01.000Z","ordinal":2,"type":"event_msg","payl',
  ].join('\n');
  const events = parseEvents(text);
  assert.equal(events.length, 1);
});

test('replayed parent history in a forked rollout is not double counted', () => {
  const replay = [
    ev('session_meta', { id: 'fork', forked_from_ordinal_exclusive: 5 }, 0),
    ev('token_usage_record', { turn_id: 'old', usage: { output_tokens: 9999 } }, 100),
    ev('event_msg', { type: 'task_started', turn_id: 'new', started_at: (T0 + 1000) / 1000 }, 1000),
    ev('token_usage_record', { turn_id: 'new', usage: { output_tokens: 7 } }, 2000),
    ev('event_msg', {
      type: 'token_count',
      info: {
        total_token_usage: { input_tokens: 10, cached_input_tokens: 5, output_tokens: 7 },
        model_context_window: 100,
        last_token_usage: { input_tokens: 10, output_tokens: 7 },
      },
    }, 2000),
  ];
  // The replay event carries an ordinal at or below the fork point once we
  // give it one; simulate that by stamping ordinals explicitly.
  replay[1].ordinal = 3;
  replay[2].ordinal = 6;
  replay[3].ordinal = 7;
  replay[4].ordinal = 8;
  const stats = computeStats(replay);
  assert.equal(stats.turns, 1);
  assert.equal(stats.steps, 1);
  assert.equal(stats.tokens.outputTokens, 7);
});

test('formatters match the DeepSeek Harness rounding rules', () => {
  assert.equal(formatTokens(517), '517');
  assert.equal(formatTokens(12345), '12.3K');
  assert.equal(formatTokens(517000), '517K');
  assert.equal(formatTokens(1234567), '1.2M');
  assert.equal(formatDuration(45200), '45.2s');
  assert.equal(formatDuration(162000), '2m42s');
});

test('the invoked model follows a mid-session switch', () => {
  const events = [
    ev('session_meta', { id: 's', model: 'model-a' }, 0),
    ev('turn_context', { model: 'model-a', effort: 'high' }, 100),
    ev('event_msg', { type: 'task_started', turn_id: 't1', started_at: (T0 + 200) / 1000 }, 200),
    ev('token_usage_record', { turn_id: 't1', usage: { output_tokens: 10 } }, 400),
  ];
  const before = computeStats(events).session;
  assert.equal(before.model, 'model-a');
  assert.equal(before.effort, 'high');
  assert.equal(before.modelHistory.length, 1);

  // The user switches model in the UI. thread_settings_applied lands at once,
  // without waiting for the next turn to report it.
  const switched = computeStats([
    ...events,
    ev(
      'event_msg',
      {
        type: 'thread_settings_applied',
        thread_settings: {
          model: 'model-b',
          model_provider_id: 'provider-x',
          reasoning_effort: 'ultra',
        },
      },
      900,
    ),
  ]).session;

  assert.equal(switched.model, 'model-b');
  assert.equal(switched.effort, 'ultra');
  assert.equal(switched.modelProvider, 'provider-x');
  assert.equal(switched.modelHistory.length, 2);
  assert.deepEqual(
    switched.modelHistory.map((h) => h.model),
    ['model-a', 'model-b'],
  );
  // modelChangedAtMs is what a surface flashes on.
  assert.equal(switched.modelChangedAtMs, T0 + 900);
});

test('an unchanged model is not recorded as a switch', () => {
  const events = [
    ev('session_meta', { id: 's', model: 'model-a' }, 0),
    ev('event_msg', { type: 'thread_settings_applied', thread_settings: { model: 'model-a' } }, 500),
    ev('event_msg', { type: 'thread_settings_applied', thread_settings: { model: 'model-a' } }, 900),
  ];
  const s = computeStats(events).session;
  assert.equal(s.model, 'model-a');
  assert.equal(s.modelHistory.length, 1);
  assert.equal(s.modelChangedAtMs, null);
});

test('an open turn keeps reporting a growing step timer while the file is quiet', () => {
  const openTurn = [
    ev('event_msg', { type: 'task_started', turn_id: 't1', started_at: T0 / 1000 }, 0),
    ev(
      'event_msg',
      {
        type: 'item_completed',
        turn_id: 't1',
        item: { type: 'CommandExecution' },
        started_at_ms: T0 + 5000,
        completed_at_ms: T0 + 9000,
      },
      9000,
    ),
  ];
  const activity = computeLiveness(openTurn);
  assert.equal(activity.turnOpen, true);
  assert.equal(activity.lastBoundaryMs, T0 + 9000);

  const at10s = liveView(activity, { now: T0 + 10000, fileMtimeMs: T0 + 9000 });
  assert.equal(at10s.stepElapsedMs, 1000);
  assert.equal(at10s.streaming, true);

  // Same events, ten seconds later: the timer must have moved on its own even
  // though nothing was written, and the bar must stop claiming to be streaming.
  const at20s = liveView(activity, { now: T0 + 20000, fileMtimeMs: T0 + 9000 });
  assert.equal(at20s.stepElapsedMs, 11000);
  assert.equal(at20s.streaming, false);
  assert.equal(at20s.sinceWriteMs, 11000);
});

test('a turn nobody closed stops counting after the quiet timeout', () => {
  // A killed session never writes task_complete; the turn must not stay open forever.
  const abandoned = [
    ev('event_msg', { type: 'task_started', turn_id: 't1', started_at: T0 / 1000 }, 0),
  ];
  const activity = computeLiveness(abandoned);
  assert.equal(activity.turnOpen, true);
  const stillRunning = liveView(activity, { now: T0 + 20000, fileMtimeMs: T0 });
  assert.equal(stillRunning.turnOpen, true);
  const abandonedView = liveView(activity, { now: T0 + 120000, fileMtimeMs: T0 });
  assert.equal(abandonedView.turnOpen, false);
  assert.equal(abandonedView.stepElapsedMs, null);
});

test('a finished turn has no step timer', () => {
  const closed = [
    ev('event_msg', { type: 'task_started', turn_id: 't1', started_at: T0 / 1000 }, 0),
    ev('event_msg', { type: 'task_complete', turn_id: 't1' }, 5000),
  ];
  const activity = computeLiveness(closed);
  assert.equal(activity.turnOpen, false);
  assert.equal(liveView(activity, { now: T0 + 99999, fileMtimeMs: T0 + 5000 }).stepElapsedMs, null);
});

test('the rendered line matches the DSH shape', () => {
  const stats = computeStats(fixture());
  const line = formatStatsLine(stats, { lang: 'zh', withContext: false });
  assert.equal(
    line,
    '1 轮 · 2 步 | LLM 10s · 工具调用 1s · 压缩 2s | 首 token 中位 2s · 50 tok/s | 缓存命中 88% | 输入 2.5K tok · 输出 300 tok',
  );
});

test('a step that waited on the user does not inflate the reported first-token latency', () => {
  // Three steps in one turn. Two are fast; the third has a 120s gap between the
  // step starting and the model producing anything, which is a pause in the
  // conversation rather than a slow first token. The mean is dominated by it,
  // the median is not -- which is why the UI reports the median.
  const step = (startOffset, ttft, output) => [
    ev('event_msg', {
      type: 'item_completed', turn_id: 't1', item: { type: 'Reasoning' },
      started_at_ms: T0 + startOffset + ttft, completed_at_ms: T0 + startOffset + ttft + 500,
    }, startOffset + ttft + 500),
    ev('token_usage_record', { turn_id: 't1', usage: { output_tokens: output } }, startOffset + ttft + 1000),
    ev('event_msg', {
      type: 'item_completed', turn_id: 't1', item: { type: 'CommandExecution' },
      started_at_ms: T0 + startOffset + ttft + 1000, completed_at_ms: T0 + startOffset + ttft + 1100,
    }, startOffset + ttft + 1100),
  ];
  const events = [
    ev('session_meta', { id: 's' }, -10),
    ev('event_msg', { type: 'task_started', turn_id: 't1', started_at: T0 / 1000 }, 0),
    ...step(0, 2000, 100),
    ...step(3100, 2000, 100),
    ...step(6200, 120000, 100),
  ];
  const stats = computeStats(events);

  assert.equal(stats.ttftSteps, 3);
  assert.equal(stats.ttftMedianMs, 2000, 'median ignores the one stalled step');
  assert.ok(stats.ttftAvgMs > 40000, `mean should be dominated by the stall, got ${stats.ttftAvgMs}`);
  assert.equal(stats.ttftSkewed, true, 'the skew must be flagged so the UI can say why');
});
