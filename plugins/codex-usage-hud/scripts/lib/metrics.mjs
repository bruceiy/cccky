/**
 * Metric computation over Codex rollout events.
 *
 * The core is a pure function over an event array so it can be unit tested and
 * re-run incrementally while a session is still streaming.
 *
 * Rollout vocabulary this relies on:
 *   session_meta             session id / cwd / model / cli_version / fork point
 *   turn_context             per-turn model + cwd
 *   event_msg/task_started   turn boundary (unix seconds)
 *   event_msg/item_completed item end + started_at_ms/completed_at_ms
 *   event_msg/token_count    cumulative thread usage + context window + limits
 *   token_usage_record       per-request usage for one LLM step
 *
 * Timing model (one "step" = one LLM request):
 *   step start   turn start, or the end of the previous tool/compaction, or the
 *                previous response completion — whichever happened last
 *   step end     the step's token_usage_record timestamp
 *   TTFT         step start -> first model-output item's started_at_ms
 *   decode window first -> last model-output item of that step (the span during
 *                which tokens actually streamed), so throughput is a true
 *                decode rate rather than wall-time throughput
 */

/** Item kinds that represent tool execution rather than model output. */
const TOOL_ITEMS = new Set([
  'CommandExecution',
  'FileChange',
  'McpToolCall',
  'ImageView',
  'WebSearch',
  'WebFetch',
  'Download',
  'PatchApply',
  'TerminalInteraction',
  'BrowserAction',
  'SubagentCall',
  'ToolCall',
]);

/** Model-output item kinds; these delimit the streaming window. */
const OUTPUT_ITEMS = new Set(['Reasoning', 'AgentMessage', 'AssistantMessage']);

function tsOf(event) {
  const t = Date.parse(event?.timestamp ?? '');
  return Number.isFinite(t) ? t : null;
}

function emptyUsage() {
  return {
    inputTokens: 0,
    cachedInputTokens: 0,
    cacheWriteInputTokens: 0,
    outputTokens: 0,
    reasoningOutputTokens: 0,
    totalTokens: 0,
  };
}

function addUsage(target, usage) {
  target.inputTokens += usage?.input_tokens ?? 0;
  target.cachedInputTokens += usage?.cached_input_tokens ?? 0;
  target.cacheWriteInputTokens += usage?.cache_write_input_tokens ?? 0;
  target.outputTokens += usage?.output_tokens ?? 0;
  target.reasoningOutputTokens += usage?.reasoning_output_tokens ?? 0;
  target.totalTokens += usage?.total_tokens ?? 0;
  return target;
}

function newTurn(turnId) {
  return {
    turnId,
    startedAtMs: null,
    endedAtMs: null,
    steps: 0,
    llmMs: 0,
    toolMs: 0,
    compactionMs: 0,
    otherMs: 0,
    ttftMs: 0,
    ttftSteps: 0,
    /** Per-step first-token latencies; the median survives user-wait outliers. */
    ttftSamples: [],
    decodeMs: 0,
    decodeTokens: 0,
    usage: emptyUsage(),
  };
}

/**
 * Compute the full metric set for one session.
 *
 * @param {object[]} events - rollout events, in file order
 * @param {{model?: string}} [opts]
 */
export function computeStats(events, opts = {}) {
  const session = {
    id: null,
    cwd: null,
    model: opts.model ?? null,
    modelProvider: null,
    effort: null,
    cliVersion: null,
    originator: null,
    startedAt: null,
    /** When the model or effort last changed, so a surface can flash it. */
    modelChangedAtMs: null,
    /** Every distinct model/effort seen, in order. */
    modelHistory: [],
  };

  /**
   * Record the effective model at this point in the session.
   * `thread_settings_applied` fires the instant the user switches model or
   * reasoning effort, so the display follows the switch immediately instead of
   * waiting for the next turn to report it.
   */
  const applyModel = (from, atMs) => {
    if (!from) return;
    const model = from.model ?? from.collaboration_mode?.settings?.model ?? null;
    const effort =
      from.reasoning_effort ?? from.collaboration_mode?.settings?.reasoning_effort ?? null;
    if (from.model_provider_id) session.modelProvider = from.model_provider_id;
    if (effort) session.effort = effort;
    if (!model) return;
    if (session.model === model) return;
    const isInitial = session.model === null && session.modelHistory.length === 0;
    session.model = model;
    session.modelHistory.push({
      model,
      effort: session.effort,
      provider: session.modelProvider,
      atMs: Number.isFinite(atMs) ? atMs : null,
    });
    // The model a session starts on is not a switch; only a later change is
    // something a surface should flash on.
    session.modelChangedAtMs = isInitial ? null : Number.isFinite(atMs) ? atMs : null;
  };

  // A forked rollout replays parent history; events at or below this ordinal
  // belong to the parent session and must not be counted twice.
  let skipThroughOrdinal = -1;

  const totals = emptyUsage();
  let totalsKnown = false;
  let contextUsed = null;
  let contextWindow = null;
  let rateLimits = null;

  const turns = new Map();
  let currentTurn = null;

  // Step-phase state.
  let phase = 'idle'; // idle | llm | tool
  let stepStartMs = null;
  let firstOutputStartMs = null;
  let lastOutputEndMs = null;

  const turnFor = (turnId) => {
    let turn = turns.get(turnId);
    if (!turn) {
      turn = newTurn(turnId);
      turns.set(turnId, turn);
    }
    currentTurn = turn;
    return turn;
  };

  for (const event of events) {
    const ordinal = typeof event?.ordinal === 'number' ? event.ordinal : null;
    if (ordinal !== null && ordinal <= skipThroughOrdinal) continue;

    const type = event?.type;
    const payload = event?.payload ?? {};
    const ts = tsOf(event);

    if (type === 'session_meta') {
      session.id = payload.id ?? payload.session_id ?? session.id;
      session.cwd = payload.cwd ?? session.cwd;
      if (payload.model) applyModel({ model: payload.model, model_provider_id: payload.model_provider }, ts);
      session.cliVersion = payload.cli_version ?? session.cliVersion;
      session.originator = payload.originator ?? session.originator;
      session.startedAt = payload.timestamp ?? event.timestamp ?? session.startedAt;
      if (typeof payload.forked_from_ordinal_exclusive === 'number') {
        skipThroughOrdinal = Math.max(skipThroughOrdinal, payload.forked_from_ordinal_exclusive);
      }
      continue;
    }

    if (type === 'turn_context') {
      session.cwd = payload.cwd ?? session.cwd;
      applyModel(
        {
          model: payload.model,
          reasoning_effort: payload.effort,
          collaboration_mode: payload.collaboration_mode,
        },
        ts,
      );
      continue;
    }

    if (type === 'token_usage_record') {
      const turnId = payload.root_turn_id ?? payload.turn_id ?? currentTurn?.turnId ?? 'unknown';
      if (currentTurn && currentTurn.turnId !== turnId) currentTurn.endedAtMs ??= ts;
      const turn = turnFor(turnId);

      const usage = payload.usage ?? payload.turn_token_usage ?? {};
      addUsage(turn.usage, usage);
      turn.steps += 1;
      if (turn.startedAtMs === null) turn.startedAtMs = stepStartMs ?? ts;
      if (ts !== null) turn.endedAtMs = ts;

      if (stepStartMs !== null && ts !== null) {
        const stepMs = Math.max(0, ts - stepStartMs);
        turn.llmMs += stepMs;

        if (firstOutputStartMs !== null && firstOutputStartMs >= stepStartMs) {
          turn.ttftMs += Math.max(0, Math.min(stepMs, firstOutputStartMs - stepStartMs));
          turn.ttftSteps += 1;
          turn.ttftSamples.push(Math.max(0, Math.min(stepMs, firstOutputStartMs - stepStartMs)));
        }

        // Only steps that actually streamed model output contribute to the
        // decode rate; a compaction or an unobserved step must not dilute it.
        if (
          firstOutputStartMs !== null &&
          lastOutputEndMs !== null &&
          lastOutputEndMs > firstOutputStartMs
        ) {
          turn.decodeMs += lastOutputEndMs - firstOutputStartMs;
          turn.decodeTokens += usage.output_tokens ?? 0;
        }
      }

      phase = 'tool';
      stepStartMs = ts ?? stepStartMs;
      firstOutputStartMs = null;
      lastOutputEndMs = null;
      continue;
    }

    if (type !== 'event_msg') continue;

    if (payload.type === 'thread_settings_applied') {
      // The user switched model / effort in the UI. This lands immediately, so
      // the displayed model tracks the switch rather than the next turn.
      applyModel(payload.thread_settings ?? payload, ts);
      continue;
    }

    if (payload.type === 'task_started') {
      const startMs = typeof payload.started_at === 'number' ? payload.started_at * 1000 : ts;
      const turn = turnFor(payload.turn_id ?? 'unknown');
      turn.startedAtMs ??= startMs;
      phase = 'llm';
      stepStartMs = startMs;
      firstOutputStartMs = null;
      lastOutputEndMs = null;
      if (typeof payload.model_context_window === 'number') {
        contextWindow = payload.model_context_window;
      }
      continue;
    }

    if (payload.type === 'item_completed') {
      const item = payload.item ?? {};
      const kind = item.type ?? 'Unknown';
      const startMs = payload.started_at_ms ?? null;
      const endMs = payload.completed_at_ms ?? null;
      const duration = startMs !== null && endMs !== null ? Math.max(0, endMs - startMs) : 0;
      const turn = turnFor(payload.turn_id ?? currentTurn?.turnId ?? 'unknown');
      if (endMs !== null) turn.endedAtMs = Math.max(turn.endedAtMs ?? 0, endMs);

      if (kind === 'ContextCompaction') {
        // Compaction is its own model call. It is charged to neither LLM step
        // time nor tool time, but the step clock must jump past it.
        turn.compactionMs += duration;
        if (endMs !== null) stepStartMs = endMs;
        phase = 'llm';
        firstOutputStartMs = null;
        lastOutputEndMs = null;
        continue;
      }

      if (TOOL_ITEMS.has(kind)) {
        turn.toolMs += duration;
        if (endMs !== null) {
          stepStartMs = endMs;
          phase = 'tool';
        }
        continue;
      }

      if (OUTPUT_ITEMS.has(kind)) {
        if (firstOutputStartMs === null) firstOutputStartMs = startMs ?? endMs;
        if (endMs !== null) lastOutputEndMs = endMs;
        phase = 'llm';
        continue;
      }

      turn.otherMs += duration;
      continue;
    }

    if (payload.type === 'token_count') {
      const info = payload.info ?? {};
      if (info.total_token_usage) {
        Object.assign(totals, emptyUsage());
        addUsage(totals, info.total_token_usage);
        totalsKnown = true;
      }
      if (typeof info.model_context_window === 'number') contextWindow = info.model_context_window;
      if (info.last_token_usage) {
        const used = (info.last_token_usage.input_tokens ?? 0) + (info.last_token_usage.output_tokens ?? 0);
        if (used > 0) contextUsed = used;
      }
      if (payload.rate_limits !== undefined) rateLimits = payload.rate_limits;
      continue;
    }
  }

  const turnList = [...turns.values()].filter((t) => t.steps > 0);
  const sum = (pick) => turnList.reduce((acc, t) => acc + pick(t), 0);

  const llmMs = sum((t) => t.llmMs);
  const toolMs = sum((t) => t.toolMs);
  const compactionMs = sum((t) => t.compactionMs);
  const otherMs = sum((t) => t.otherMs);
  const ttftMs = sum((t) => t.ttftMs);
  const ttftSteps = sum((t) => t.ttftSteps);
  const decodeMs = sum((t) => t.decodeMs);
  const decodeTokens = sum((t) => t.decodeTokens);
  const steps = sum((t) => t.steps);
  const outputTokens = sum((t) => t.usage.outputTokens);
  const ttftSamples = turnList.flatMap((t) => t.ttftSamples);

  const median = (values) => {
    if (values.length === 0) return null;
    const sorted = [...values].sort((a, b) => a - b);
    const n = sorted.length;
    return n % 2 === 1 ? sorted[(n - 1) / 2] : (sorted[n / 2 - 1] + sorted[n / 2]) / 2;
  };
  const ttftAvgMs = ttftSteps > 0 ? ttftMs / ttftSteps : null;
  const ttftMedianMs = median(ttftSamples);

  // Codex reports input_tokens INCLUSIVE of cached tokens
  // (input = cached + uncached), so the billed prompt side is
  // input + cache_write. See the plugin README for the DSH-side comparison.
  const billedInputTokens = totals.inputTokens + totals.cacheWriteInputTokens;
  const cacheHitPercent =
    billedInputTokens === 0
      ? null
      : Math.min(100, Math.round((totals.cachedInputTokens / billedInputTokens) * 100));

  const context =
    contextUsed !== null && typeof contextWindow === 'number' && contextWindow > 0
      ? {
          usedTokens: contextUsed,
          window: contextWindow,
          percent: Math.min(100, Math.round((contextUsed / contextWindow) * 100)),
        }
      : null;

  return {
    session,
    turns: turnList.length,
    steps,
    llmMs,
    toolMs,
    compactionMs,
    otherMs,
    ttftMs,
    ttftSteps,
    ttftAvgMs,
    ttftMedianMs,
    /**
     * Mean well above median means a few steps were almost certainly blocked on
     * the user rather than slow to start; the UI says so instead of reporting a
     * wildly inflated "first token" figure.
     */
    ttftSkewed:
      ttftAvgMs !== null && ttftMedianMs !== null && ttftMedianMs > 0
        ? ttftAvgMs > ttftMedianMs * 4 && ttftAvgMs - ttftMedianMs > 3000
        : false,
    decodeMs,
    decodeTokens,
    tokensPerSecond: decodeMs > 0 ? decodeTokens / (decodeMs / 1000) : null,
    effectiveTokensPerSecond: llmMs > 0 ? outputTokens / (llmMs / 1000) : null,
    tokens: { ...totals, billedInputTokens, known: totalsKnown },
    cacheHitPercent,
    context,
    rateLimits,
    lastTurn: turnList.length > 0 ? summarizeTurn(turnList[turnList.length - 1]) : null,
    turnBreakdown: turnList.map(summarizeTurn),
  };
}

/**
 * Activity state that cannot be derived from totals: is a turn still open, and
 * when did the current step last produce something.
 *
 * Codex writes its rollout in bursts at item boundaries, so a long generation
 * can leave the file untouched for tens of seconds. These fields let a surface
 * show that work is in flight instead of looking frozen.
 *
 * @param {object[]} events - relevant rollout events, in file order
 * @returns {{turnOpen: boolean, lastBoundaryMs: number|null}}
 */
export function computeLiveness(events) {
  let turnOpen = false;
  let lastBoundaryMs = null;
  const bump = (ms) => {
    if (!Number.isFinite(ms)) return;
    if (lastBoundaryMs === null || ms > lastBoundaryMs) lastBoundaryMs = ms;
  };

  for (const event of events) {
    const payload = event?.payload ?? {};
    if (event?.type === 'token_usage_record') {
      bump(Date.parse(event.timestamp ?? ''));
      continue;
    }
    if (event?.type !== 'event_msg') continue;
    switch (payload.type) {
      case 'task_started':
        turnOpen = true;
        bump(typeof payload.started_at === 'number' ? payload.started_at * 1000 : Date.parse(event.timestamp ?? ''));
        break;
      case 'task_complete':
        turnOpen = false;
        bump(Date.parse(event.timestamp ?? ''));
        break;
      case 'item_completed':
        bump(payload.completed_at_ms ?? Date.parse(event.timestamp ?? ''));
        break;
      case 'token_count':
        bump(Date.parse(event.timestamp ?? ''));
        break;
      default:
        break;
    }
  }
  return { turnOpen, lastBoundaryMs };
}

/**
 * Combine the static activity state with wall-clock time.
 * Called per request so a countdown keeps moving even while the file is quiet.
 *
 * @param {{turnOpen: boolean, lastBoundaryMs: number|null}} activity
 * @param {{now?: number, fileMtimeMs?: number, quietAfterMs?: number}} opts
 */
export function liveView(activity, opts = {}) {
  const now = opts.now ?? Date.now();
  const quietAfterMs = opts.quietAfterMs ?? 2500;
  const quietTurnMs = opts.quietTurnMs ?? 60000;
  const sinceWriteMs =
    typeof opts.fileMtimeMs === 'number' && opts.fileMtimeMs > 0 ? Math.max(0, now - opts.fileMtimeMs) : null;
  // A killed session never writes its closing task_complete, so a turn that has
  // gone quiet for a whole minute is treated as over regardless.
  const turnOpen =
    activity.turnOpen && !(sinceWriteMs !== null && sinceWriteMs > quietTurnMs);
  const stepElapsedMs =
    turnOpen && activity.lastBoundaryMs !== null ? Math.max(0, now - activity.lastBoundaryMs) : null;
  return {
    turnOpen,
    sinceWriteMs,
    streaming: sinceWriteMs !== null && sinceWriteMs <= quietAfterMs,
    stepElapsedMs,
  };
}

function summarizeTurn(turn) {  const billed = turn.usage.inputTokens + turn.usage.cacheWriteInputTokens;
  return {
    turnId: turn.turnId,
    startedAtMs: turn.startedAtMs,
    endedAtMs: turn.endedAtMs,
    steps: turn.steps,
    llmMs: turn.llmMs,
    toolMs: turn.toolMs,
    compactionMs: turn.compactionMs,
    ttftAvgMs: turn.ttftSteps > 0 ? turn.ttftMs / turn.ttftSteps : null,
    tokensPerSecond: turn.decodeMs > 0 ? turn.decodeTokens / (turn.decodeMs / 1000) : null,
    cacheHitPercent:
      billed === 0 ? null : Math.min(100, Math.round((turn.usage.cachedInputTokens / billed) * 100)),
    tokens: { ...turn.usage },
  };
}
