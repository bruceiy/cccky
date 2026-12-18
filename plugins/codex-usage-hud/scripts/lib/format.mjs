/**
 * Human-readable formatting, matching DeepSeek Harness's stats line verbatim
 * (same rounding rules, same labels, same separators).
 */

/** 517 / 12.2K / 517K / 1.2M — one decimal below three digits. */
export function formatTokens(n) {
  const scale = (v) => (v >= 100 ? String(Math.round(v)) : String(Math.round(v * 10) / 10));
  if (!Number.isFinite(n)) return '—';
  if (n < 1e3) return String(Math.round(n));
  if (n < 1e6) return `${scale(n / 1e3)}K`;
  return `${scale(n / 1e6)}M`;
}

/** 45.2s under a minute, 2m42s from there on. */
export function formatDuration(ms) {
  if (!Number.isFinite(ms)) return '—';
  const s = ms / 1e3;
  if (s < 60) return `${Math.round(s * 10) / 10}s`;
  const whole = Math.round(s);
  return `${Math.floor(whole / 60)}m${whole % 60}s`;
}

/** Throughput with one decimal, e.g. 87.3. */
export function formatTokensPerSecond(v) {
  if (!Number.isFinite(v)) return '—';
  return String(Math.round(v * 10) / 10);
}

const STRINGS = {
  zh: {
    counts: (v) => `${v.turns} 轮 · ${v.steps} 步`,
    llm: (v) => `LLM ${v.duration}`,
    toolCall: (v) => `工具调用 ${v.duration}`,
    compaction: (v) => `压缩 ${v.duration}`,
    ttftAverage: (v) => `首 token 平均 ${v.duration}`,
    ttftMedian: (v) => `首 token 中位 ${v.duration}`,
    tokensPerSecond: (v) => `${v.throughput} tok/s`,
    cacheHit: (v) => `缓存命中 ${v.percent}%`,
    tokens: (v) => `输入 ${v.input} tok · 输出 ${v.output} tok`,
    context: (v) => `上下文 ${v.percent}% (${v.used} / ${v.window})`,
    noSession: '没有找到任何 Codex 会话记录。',
  },
  en: {
    counts: (v) => `${v.turns} turns · ${v.steps} steps`,
    llm: (v) => `LLM ${v.duration}`,
    toolCall: (v) => `Tool call ${v.duration}`,
    compaction: (v) => `Compaction ${v.duration}`,
    ttftAverage: (v) => `TTFT avg ${v.duration}`,
    ttftMedian: (v) => `TTFT median ${v.duration}`,
    tokensPerSecond: (v) => `${v.throughput} tok/s`,
    cacheHit: (v) => `Cache hit ${v.percent}%`,
    tokens: (v) => `Input ${v.input} tok · Output ${v.output} tok`,
    context: (v) => `Context ${v.percent}% (${v.used} / ${v.window})`,
    noSession: 'No Codex sessions found.',
  },
};

/**
 * Build the DSH-identical stats line.
 * @param {object} stats - result of computeStats
 * @param {{lang?: 'zh'|'en', withContext?: boolean}} [opts]
 */
export function formatStatsLine(stats, opts = {}) {
  const t = STRINGS[opts.lang === 'en' ? 'en' : 'zh'];
  const groups = [];

  if (stats.steps > 0) {
    groups.push(t.counts({ turns: stats.turns, steps: stats.steps }));

    const durations = [];
    if (stats.llmMs > 0) durations.push(t.llm({ duration: formatDuration(stats.llmMs) }));
    if (stats.toolMs > 0) durations.push(t.toolCall({ duration: formatDuration(stats.toolMs) }));
    if (stats.compactionMs > 0) {
      durations.push(t.compaction({ duration: formatDuration(stats.compactionMs) }));
    }
    if (durations.length > 0) groups.push(durations.join(' · '));

    const speeds = [];
    if (stats.ttftMedianMs !== null && stats.ttftMedianMs !== undefined) {
      speeds.push(t.ttftMedian({ duration: formatDuration(stats.ttftMedianMs) }));
    } else if (stats.ttftAvgMs !== null) {
      speeds.push(t.ttftAverage({ duration: formatDuration(stats.ttftAvgMs) }));
    }
    if (stats.tokensPerSecond !== null) {
      speeds.push(t.tokensPerSecond({ throughput: formatTokensPerSecond(stats.tokensPerSecond) }));
    }
    if (speeds.length > 0) groups.push(speeds.join(' · '));
  }

  const { tokens } = stats;
  if (tokens.billedInputTokens > 0 || tokens.outputTokens > 0) {
    if (stats.cacheHitPercent !== null) {
      groups.push(t.cacheHit({ percent: stats.cacheHitPercent }));
    }
    groups.push(
      t.tokens({
        input: formatTokens(tokens.billedInputTokens),
        output: formatTokens(tokens.outputTokens),
      }),
    );
  }

  if (opts.withContext !== false && stats.context) {
    groups.push(
      t.context({
        percent: stats.context.percent,
        used: formatTokens(stats.context.usedTokens),
        window: formatTokens(stats.context.window),
      }),
    );
  }

  return groups.join(' | ');
}

/** Short form for a compact HUD bar. */
export function formatCompactLine(stats, opts = {}) {
  const t = STRINGS[opts.lang === 'en' ? 'en' : 'zh'];
  const parts = [];
  if (stats.tokensPerSecond !== null) {
    parts.push(t.tokensPerSecond({ throughput: formatTokensPerSecond(stats.tokensPerSecond) }));
  }
  if (stats.ttftAvgMs !== null) {
    parts.push(t.ttftAverage({ duration: formatDuration(stats.ttftAvgMs) }));
  }
  if (stats.cacheHitPercent !== null) parts.push(t.cacheHit({ percent: stats.cacheHitPercent }));
  if (stats.context) {
    parts.push(t.context({ percent: stats.context.percent, used: '', window: '' }).split(' (')[0]);
  }
  return parts.join(' · ');
}
