---
name: usage-stats
description: "Report Codex session token usage for the current or a past session: the model currently being invoked (with its reasoning effort), token throughput (tok/s), time-to-first-token, cache-hit rate, context-window occupancy, and per-turn breakdown. Use when the user asks about 用量, 模型, token 速率, 速度, 缓存命中, 上下文占用, cost/efficiency of a session, or wants a usage dashboard. Do not use for OpenAI account billing or quota questions."
---

# Usage Stats

Answer usage questions from the local session rollouts — never estimate or invent numbers.

## Where the numbers come from

Codex appends one JSONL rollout per session under `$CODEX_HOME/sessions/YYYY/MM/DD/`.
Each line is an event. The metrics come from:

| Event | Carries |
| --- | --- |
| `session_meta` | session id, cwd, model, cli version, fork point |
| `turn_context` | per-turn model, reasoning effort, cwd |
| `event_msg` / `thread_settings_applied` | the model / effort the user just switched to |
| `event_msg` / `task_started` | turn boundary (`started_at`, unix seconds) |
| `event_msg` / `item_completed` | `started_at_ms` + `completed_at_ms` of one item |
| `token_usage_record` | per-request `usage` — one LLM step |
| `event_msg` / `token_count` | cumulative thread usage, `model_context_window`, rate limits |

Do not read these files by hand when the bundled tool answers the question —
rollouts reach tens of megabytes.

## Commands

All commands are relative to `scripts/` inside this plugin directory.

```bash
# newest session still being written to
node usage.mjs

# a specific session, by id prefix or exact rollout file
node usage.mjs --session 11111111
node usage.mjs --file "$CODEX_HOME/sessions/2026/09/14/rollout-....jsonl"

# per-turn breakdown, machine-readable output, the list of recent sessions
node usage.mjs --turns
node usage.mjs --json
node usage.mjs --list

# English labels instead of the default Chinese ones
node usage.mjs --lang en
```

Default output is one line, in the same shape as the DeepSeek Harness stats
line:

```
2 轮 · 20 步 | LLM 5m29s · 工具调用 20.4s · 压缩 23.7s | 首 token 平均 13s · 232.5 tok/s | 缓存命中 69% | 输入 23.1M tok · 输出 67K tok | 上下文 50% (60.5K / 122K)
```

## Reading the numbers

- **模型** is the one in use right now, not the one the session started on. Switching
  model or reasoning effort in the Codex UI writes `thread_settings_applied`
  immediately, so the answer follows the switch. `session.modelHistory` in `--json`
  lists every model the session passed through.
- **tok/s** is a true decode rate: output tokens divided by the span during
  which output items actually streamed, excluding time-to-first-token and any
  tool wait. `effectiveTokensPerSecond` in `--json` is the slower wall-clock
  figure (output tokens over the whole step).
- **TTFT** is step start to the first model-output item. In Codex it includes
  any gap between a tool finishing and the model's first token, so a slow
  provider or an approval wait shows up here.
- **缓存命中** is `cached_input_tokens / (input_tokens + cache_write_input_tokens)`.
  Codex's `input_tokens` already includes cached tokens, which is why the
  denominator is not simply the input count.
- **上下文** is the last request's input+output over `model_context_window`.
- Compaction is reported separately; it is a billable model call but not part of
  generation throughput.

## Dashboard

For a visual answer, start the local dashboard server and point the user at it:

```bash
node hud-server.mjs --port 8724
```

`http://127.0.0.1:8724/` renders the live stats bar plus per-turn charts.
`/api/stats` returns the same JSON as `usage.mjs --json`.

## Always-on-top HUD

```bash
powershell -NoProfile -ExecutionPolicy Bypass -File hud-window.ps1
```

Opens a small always-on-top bar that follows the newest active session. Pass
`-Stop` to close it. This reads only local files and binds the dashboard server
to `127.0.0.1`.

## Reporting

Give the headline line first, then only the parts the user asked about. If the
user asks about a specific session, name it (id prefix + cwd) so the answer is
unambiguous. When comparing sessions, use `--json` and compare like-for-like
fields rather than re-deriving numbers.
