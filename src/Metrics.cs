// Metrics engine: read a Codex session rollout and derive token throughput,
// cache-hit rate, TTFT, context occupancy and the model currently in use.
//
// Ported from the Node implementation (scripts/lib/metrics.mjs) and kept
// behaviourally identical, including the timing model:
//   step start   turn start, or the end of the previous tool/compaction, or the
//                previous response completion -- whichever happened last
//   step end     the step's token_usage_record timestamp
//   TTFT         step start -> first model-output item's started_at_ms
//   decode       first -> last model-output item of that step, so throughput is
//                a true decode rate and not wall-clock throughput
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;

namespace CcckyHud
{
    public class TokenUsage
    {
        public long InputTokens;
        public long CachedInputTokens;
        public long CacheWriteInputTokens;
        public long OutputTokens;
        public long ReasoningOutputTokens;
        public long TotalTokens;

        public void Add(Dictionary<string, object> u)
        {
            if (u == null) return;
            InputTokens += Json.L(u, "input_tokens");
            CachedInputTokens += Json.L(u, "cached_input_tokens");
            CacheWriteInputTokens += Json.L(u, "cache_write_input_tokens");
            OutputTokens += Json.L(u, "output_tokens");
            ReasoningOutputTokens += Json.L(u, "reasoning_output_tokens");
            long total = Json.L(u, "total_tokens");
            TotalTokens += total > 0 ? total : Json.L(u, "input_tokens")
                + Json.L(u, "cache_write_input_tokens") + Json.L(u, "output_tokens");
        }
    }

    public class TurnStat
    {
        public string TurnId = "";
        public long StartedAtMs = -1;
        public long EndedAtMs = -1;
        public int Steps;
        public double LlmMs;
        public double ToolMs;
        public double CompactionMs;
        public double OtherMs;
        public double TtftMs;
        public int TtftSteps;
        public double DecodeMs;
        public long DecodeTokens;
        public TokenUsage Usage = new TokenUsage();

        public double? TtftAvgMs { get { return TtftSteps > 0 ? (double?)(TtftMs / TtftSteps) : null; } }
        public double? TokensPerSecond { get { return DecodeMs > 0 ? (double?)(DecodeTokens / (DecodeMs / 1000.0)) : null; } }
        public double? CacheHitPercent
        {
            get
            {
                long billed = Usage.InputTokens + Usage.CacheWriteInputTokens;
                if (billed <= 0) return null;
                return Math.Min(100, Math.Round(Usage.CachedInputTokens * 100.0 / billed));
            }
        }
    }

    public class ModelChange
    {
        public string Model = "";
        public string Effort = "";
        public string Provider = "";
        public long AtMs = -1;
    }

    public class Stats
    {
        public string SessionId = "";
        public string Phase = "空闲";
        public List<double> Trend = new List<double>();
        public string Activity(long age)
        {
            if (!TurnOpen) return Phase;
            if (age >= 180000) return "暂无新记录";
            return Phase;
        }
        public string Cwd = "";
        public string Model = "";
        public string ModelProvider = "";
        public string Effort = "";
        public string CliVersion = "";
        public string Originator = "";
        public long ModelChangedAtMs = -1;
        public List<ModelChange> ModelHistory = new List<ModelChange>();

        public int Turns;
        public int Steps;
        public double LlmMs;
        public double ToolMs;
        public double CompactionMs;
        public double OtherMs;
        public double TtftMs;
        public int TtftSteps;
        public double DecodeMs;
        public long DecodeTokens;

        public TokenUsage Totals = new TokenUsage();
        public bool TotalsKnown;
        public long BilledInputTokens;

        public long ContextUsed = -1;
        public long ContextWindow = -1;

        public List<TurnStat> TurnList = new List<TurnStat>();
        /// <summary>Per-step first-token latencies, for the median.</summary>
        public List<double> TtftSamples = new List<double>();

        // Activity state, refreshed with the events rather than with wall time.
        public bool TurnOpen;
        public long LastBoundaryMs = -1;

        public double? TtftAvgMs { get { return TtftSteps > 0 ? (double?)(TtftMs / TtftSteps) : null; } }
        public double? TokensPerSecond { get { return DecodeMs > 0 ? (double?)(DecodeTokens / (DecodeMs / 1000.0)) : null; } }
        public double? EffectiveTokensPerSecond
        {
            get
            {
                if (LlmMs <= 0) return null;
                long outTokens = 0;
                foreach (TurnStat t in TurnList) outTokens += t.Usage.OutputTokens;
                return outTokens / (LlmMs / 1000.0);
            }
        }
        public double? CacheHitPercent
        {
            get
            {
                if (BilledInputTokens <= 0) return null;
                return Math.Min(100, Math.Round(Totals.CachedInputTokens * 100.0 / BilledInputTokens));
            }
        }
        public int? ContextPercent
        {
            get
            {
                if (ContextUsed < 0 || ContextWindow <= 0) return null;
                return (int)Math.Min(100, Math.Round(ContextUsed * 100.0 / ContextWindow));
            }
        }

        /// <summary>
        /// Median first-token latency. The mean is what a naive reading gives,
        /// but a step can sit waiting on the user (an approval, a pause before
        /// the next message) and that lands in the same window -- which is how
        /// a 295 tok/s model reported a "2m36s first token". The median survives
        /// those outliers; the mean is kept alongside for reference.
        /// </summary>
        public double? TtftMedianMs
        {
            get
            {
                if (TtftSamples == null || TtftSamples.Count == 0) return null;
                List<double> sorted = new List<double>(TtftSamples);
                sorted.Sort();
                int n = sorted.Count;
                return n % 2 == 1 ? sorted[n / 2] : (sorted[n / 2 - 1] + sorted[n / 2]) / 2.0;
            }
        }

        /// <summary>Mean is far above median -> a few steps were probably blocked on the user.</summary>
        public bool TtftSkewed
        {
            get
            {
                double? med = TtftMedianMs;
                if (!med.HasValue || med.Value <= 0 || !TtftAvgMs.HasValue) return false;
                return TtftAvgMs.Value > med.Value * 4 && TtftAvgMs.Value - med.Value > 3000;
            }
        }
    }

    public static class Metrics
    {
        internal static readonly HashSet<string> ToolItems = new HashSet<string>(new string[] {
            "CommandExecution", "FileChange", "McpToolCall", "ImageView", "WebSearch",
            "WebFetch", "Download", "PatchApply", "TerminalInteraction", "BrowserAction",
            "SubagentCall", "ToolCall"
        });

        internal static readonly HashSet<string> OutputItems = new HashSet<string>(new string[] {
            "Reasoning", "AgentMessage", "AssistantMessage"
        });

        public static Stats Compute(List<Dictionary<string, object>> events)
        {
            Stats s = new Stats();
            long skipThroughOrdinal = -1;

            long contextUsed = -1, contextWindow = -1;
            Dictionary<string, TurnStat> turns = new Dictionary<string, TurnStat>();
            TurnStat current = null;
            long stepStartMs = -1;
            long firstOutputStartMs = -1;
            long lastOutputEndMs = -1;
            long lastBoundaryMs = -1;
            bool turnOpen = false;

            foreach (Dictionary<string, object> ev in events)
            {
                long ordinal = Json.L(ev, "ordinal", -1);
                if (ordinal >= 0 && ordinal <= skipThroughOrdinal) continue;

                string type = Json.S(ev, "type");
                Dictionary<string, object> payload = Json.O(ev, "payload");
                if (payload == null) payload = new Dictionary<string, object>();
                long ts = Json.TimestampMs(ev, "timestamp");

                if (type == "session_meta")
                {
                    string id = Json.S(payload, "id");
                    if (id.Length > 0) s.SessionId = id;
                    string cwd = Json.S(payload, "cwd");
                    if (cwd.Length > 0) s.Cwd = cwd;
                    string model = Json.S(payload, "model");
                    if (model.Length > 0) ApplyModel(s, model, Json.S(payload, "model_provider"), null, ts);
                    string cli = Json.S(payload, "cli_version");
                    if (cli.Length > 0) s.CliVersion = cli;
                    string orig = Json.S(payload, "originator");
                    if (orig.Length > 0) s.Originator = orig;
                    long forked = Json.L(payload, "forked_from_ordinal_exclusive", -1);
                    if (forked >= 0) skipThroughOrdinal = Math.Max(skipThroughOrdinal, forked);
                    continue;
                }

                if (type == "turn_context")
                {
                    string cwd = Json.S(payload, "cwd");
                    if (cwd.Length > 0) s.Cwd = cwd;
                    Dictionary<string, object> collab = Json.O(payload, "collaboration_mode");
                    Dictionary<string, object> settings = collab != null ? Json.O(collab, "settings") : null;
                    string model = Json.S(payload, "model");
                    if (model.Length == 0 && settings != null) model = Json.S(settings, "model");
                    string effort = Json.S(payload, "effort");
                    if (effort.Length == 0 && settings != null) effort = Json.S(settings, "reasoning_effort");
                    if (model.Length > 0) ApplyModel(s, model, null, effort, ts);
                    else if (effort.Length > 0) s.Effort = effort;
                    continue;
                }

                if (type == "token_usage_record")
                {
                    string turnId = Json.S(payload, "root_turn_id");
                    if (turnId.Length == 0) turnId = Json.S(payload, "turn_id");
                    if (turnId.Length == 0) turnId = current != null ? current.TurnId : "unknown";
                    if (current != null && current.TurnId != turnId && current.EndedAtMs < 0) current.EndedAtMs = ts;
                    TurnStat turn = TurnFor(turns, turnId, ref current);

                    Dictionary<string, object> usage = Json.O(payload, "usage");
                    if (usage == null) usage = Json.O(payload, "turn_token_usage");
                    // A complete token_count snapshot supersedes the per-step fallback.
                    if(!s.TotalsKnown)s.Totals.Add(usage);
                    turn.Usage.Add(usage);
                    turn.Steps++;
                    if (turn.StartedAtMs < 0) turn.StartedAtMs = stepStartMs >= 0 ? stepStartMs : ts;
                    if (ts >= 0) turn.EndedAtMs = ts;

                    if (stepStartMs >= 0 && ts >= 0)
                    {
                        double stepMs = Math.Max(0, ts - stepStartMs);
                        turn.LlmMs += stepMs;

                        if (firstOutputStartMs >= 0 && firstOutputStartMs >= stepStartMs)
                        {
                            double ttft = Math.Max(0, Math.Min(stepMs, firstOutputStartMs - stepStartMs));
                            turn.TtftMs += ttft;
                            turn.TtftSteps++;
                            s.TtftSamples.Add(ttft);
                        }

                        // Only steps that actually streamed model output feed the
                        // decode rate; a compaction or an unobserved step must not
                        // dilute it, and the window is first->last output item
                        // rather than the whole step.
                        if (firstOutputStartMs >= 0 && lastOutputEndMs >= 0
                            && lastOutputEndMs > firstOutputStartMs)
                        {
                            double speed = Json.L(usage, "output_tokens") * 1000.0 / (lastOutputEndMs - firstOutputStartMs);
                            s.Trend.Add(Math.Round(speed, 1));
                            if (s.Trend.Count > 24) s.Trend.RemoveAt(0);
                            turn.DecodeMs += lastOutputEndMs - firstOutputStartMs;
                            turn.DecodeTokens += Json.L(usage, "output_tokens");
                        }
                    }
                    stepStartMs = ts >= 0 ? ts : stepStartMs;
                    firstOutputStartMs = -1;
                    lastOutputEndMs = -1;
                    continue;
                }

                if (type == "response_item" && turnOpen)
                {
                    string op = Json.S(payload,"type");
                    string name = Json.S(payload,"name").ToLowerInvariant();
                    if (op == "function_call" || op == "custom_tool_call")
                        s.Phase = name.Contains("request_user_input") ? "等待答复" :
                            name.Contains("imagegen") ? "生成图片" :
                            name.Contains("exec_command") ? "执行命令" : "调用工具";
                    if (op == "function_call_output" || op == "custom_tool_call_output") s.Phase = "工具已返回";
                    continue;
                }
                if (type != "event_msg") continue;
                string ptype = Json.S(payload, "type");

                if (ptype == "thread_settings_applied")
                {
                    // The user switched model / effort in the UI. This lands at
                    // once, so the display follows the switch, not the next turn.
                    Dictionary<string, object> settings = Json.O(payload, "thread_settings");
                    if (settings == null) settings = payload;
                    Dictionary<string, object> collab = Json.O(settings, "collaboration_mode");
                    Dictionary<string, object> modeSettings = collab != null ? Json.O(collab, "settings") : null;
                    string model = Json.S(settings, "model");
                    if (model.Length == 0 && modeSettings != null) model = Json.S(modeSettings, "model");
                    string effort = Json.S(settings, "reasoning_effort");
                    if (effort.Length == 0 && modeSettings != null) effort = Json.S(modeSettings, "reasoning_effort");
                    ApplyModel(s, model, Json.S(settings, "model_provider_id"), effort, ts);
                    continue;
                }

                if (ptype == "task_started")
                {
                    long startMs = Json.L(payload, "started_at", -1);
                    if (startMs > 0) startMs = startMs * 1000; else startMs = ts;
                    string turnId = Json.S(payload, "turn_id");
                    if (turnId.Length == 0) turnId = "unknown";
                    TurnStat turn = TurnFor(turns, turnId, ref current);
                    if (turn.StartedAtMs < 0) turn.StartedAtMs = startMs;
                    stepStartMs = startMs;
                    firstOutputStartMs = -1;
                    lastOutputEndMs = -1;
                    long window = Json.L(payload, "model_context_window", -1);
                    if (window > 0) contextWindow = window;
                    turnOpen = true; s.Phase = "处理中";
                    lastBoundaryMs = Math.Max(lastBoundaryMs, startMs);
                    continue;
                }

                if (ptype == "turn_aborted" || ptype == "task_failed" || ptype == "task_complete")
                {
                    turnOpen = false; s.Phase = ptype == "task_complete" ? "已完成" : ptype == "turn_aborted" ? "已中止" : "执行失败";
                    if (ts >= 0) lastBoundaryMs = Math.Max(lastBoundaryMs, ts);
                    continue;
                }

                if (turnOpen && (ptype == "item_started" || ptype == "item_completed"))
                {
                    string k = Json.S(Json.O(payload,"item"),"type");
                    bool began = ptype == "item_started";
                    if (k == "ContextCompaction") s.Phase = began ? "压缩上下文" : "压缩完成";
                    else if (ToolItems.Contains(k)) s.Phase = !began ? "工具已返回" :
                        k == "CommandExecution" ? "执行命令" : k == "WebSearch" ? "搜索中" : "调用工具";
                    else if (OutputItems.Contains(k)) s.Phase = began ? (k == "Reasoning" ? "推理中" : "生成中") : "处理中";
                }
                if (ptype == "item_completed")
                {
                    Dictionary<string, object> item = Json.O(payload, "item");
                    string kind = item != null ? Json.S(item, "type") : "Unknown";
                    long startMs = Json.L(payload, "started_at_ms", -1);
                    long endMs = Json.L(payload, "completed_at_ms", -1);
                    double duration = (startMs >= 0 && endMs >= 0) ? Math.Max(0, endMs - startMs) : 0;
                    string turnId = Json.S(payload, "turn_id");
                    if (turnId.Length == 0) turnId = current != null ? current.TurnId : "unknown";
                    TurnStat turn = TurnFor(turns, turnId, ref current);
                    if (endMs >= 0) turn.EndedAtMs = Math.Max(turn.EndedAtMs, endMs);
                    if (endMs >= 0) lastBoundaryMs = Math.Max(lastBoundaryMs, endMs);

                    if (kind == "ContextCompaction")
                    {
                        // Compaction is its own model call: charged to neither LLM
                        // step time nor tool time, but the step clock jumps past it.
                        turn.CompactionMs += duration;
                        if (endMs >= 0) stepStartMs = endMs;
                        firstOutputStartMs = -1;
                        lastOutputEndMs = -1;
                        continue;
                    }
                    if (ToolItems.Contains(kind))
                    {
                        turn.ToolMs += duration;
                        if (endMs >= 0) stepStartMs = endMs;
                        continue;
                    }
                    if (OutputItems.Contains(kind))
                    {
                        if (firstOutputStartMs < 0) firstOutputStartMs = startMs >= 0 ? startMs : endMs;
                        if (endMs >= 0) lastOutputEndMs = endMs;
                        continue;
                    }
                    turn.OtherMs += duration;
                    continue;
                }

                if (ptype == "token_count")
                {
                    Dictionary<string, object> info = Json.O(payload, "info");
                    if (info != null)
                    {
                        Dictionary<string, object> total = Json.O(info, "total_token_usage");
                        if (total != null)
                        {
                            s.Totals = new TokenUsage();
                            s.Totals.Add(total);
                            s.TotalsKnown = true;
                        }
                        long window = Json.L(info, "model_context_window", -1);
                        if (window > 0) contextWindow = window;
                        Dictionary<string, object> last = Json.O(info, "last_token_usage");
                        if (last != null)
                        {
                            long used = Json.L(last, "input_tokens") + Json.L(last, "output_tokens");
                            if (used > 0) contextUsed = used;
                        }
                    }
                    if (ts >= 0) lastBoundaryMs = Math.Max(lastBoundaryMs, ts);
                    continue;
                }
            }

            foreach (TurnStat t in turns.Values)
            {
                if (t.Steps <= 0) continue;
                s.TurnList.Add(t);
                s.Turns++;
                s.Steps += t.Steps;
                s.LlmMs += t.LlmMs;
                s.ToolMs += t.ToolMs;
                s.CompactionMs += t.CompactionMs;
                s.OtherMs += t.OtherMs;
                s.TtftMs += t.TtftMs;
                s.TtftSteps += t.TtftSteps;
                s.DecodeMs += t.DecodeMs;
                s.DecodeTokens += t.DecodeTokens;
            }

            // Codex reports input_tokens INCLUSIVE of cached tokens
            // (input = cached + uncached), so the billed prompt side is
            // input + cache_write rather than input - cached.
            s.BilledInputTokens = s.Totals.InputTokens + s.Totals.CacheWriteInputTokens;
            s.ContextUsed = contextUsed;
            s.ContextWindow = contextWindow;
            s.TurnOpen = turnOpen;
            s.LastBoundaryMs = lastBoundaryMs;
            return s;
        }

        static TurnStat TurnFor(Dictionary<string, TurnStat> turns, string turnId, ref TurnStat current)
        {
            TurnStat turn;
            if (!turns.TryGetValue(turnId, out turn))
            {
                turn = new TurnStat();
                turn.TurnId = turnId;
                turns[turnId] = turn;
            }
            current = turn;
            return turn;
        }

        static void ApplyModel(Stats s, string model, string provider, string effort, long atMs)
        {
            if (!string.IsNullOrEmpty(provider)) s.ModelProvider = provider;
            if (!string.IsNullOrEmpty(effort)) s.Effort = effort;
            if (string.IsNullOrEmpty(model) || model == s.Model) return;
            bool isInitial = s.Model.Length == 0 && s.ModelHistory.Count == 0;
            s.Model = model;
            ModelChange c = new ModelChange();
            c.Model = model;
            c.Effort = s.Effort;
            c.Provider = s.ModelProvider;
            c.AtMs = atMs;
            s.ModelHistory.Add(c);
            // The model a session starts on is not a switch; only a later change
            // is something a surface should flash on.
            s.ModelChangedAtMs = isInitial ? -1 : atMs;
        }

        public static bool LineRelevant(string line)
        {
            return line.Contains("\"item_started\"") || line.Contains("\"turn_aborted\"") || line.Contains("\"task_failed\"")
                  || (line.Contains("\"response_item\"") && (line.Contains("function_call") || line.Contains("custom_tool_call")))
                  || line.IndexOf("\"session_meta\"", StringComparison.Ordinal) >= 0
                || line.IndexOf("\"turn_context\"", StringComparison.Ordinal) >= 0
                || line.IndexOf("\"token_usage_record\"", StringComparison.Ordinal) >= 0
                || line.IndexOf("\"task_started\"", StringComparison.Ordinal) >= 0
                || line.IndexOf("\"task_complete\"", StringComparison.Ordinal) >= 0
                || line.IndexOf("\"item_completed\"", StringComparison.Ordinal) >= 0
                || line.IndexOf("\"token_count\"", StringComparison.Ordinal) >= 0
                || line.IndexOf("\"thread_settings_applied\"", StringComparison.Ordinal) >= 0;
        }
    }

    public static class Json
    {
        [ThreadStatic] static JavaScriptSerializer parser;
        static JavaScriptSerializer Ser { get { return parser ?? (parser = new JavaScriptSerializer { MaxJsonLength=16*1024*1024 }); } }

        public static Dictionary<string, object> Parse(string line)
        {
            try { return Ser.DeserializeObject(line) as Dictionary<string, object>; }
            catch { return null; }
        }

        public static Dictionary<string, object> O(Dictionary<string, object> d, string key)
        {
            if (d == null) return null;
            object v;
            if (!d.TryGetValue(key, out v)) return null;
            return v as Dictionary<string, object>;
        }

        public static object Raw(Dictionary<string, object> d, string key)
        {
            if (d == null) return null;
            object v;
            if (!d.TryGetValue(key, out v)) return null;
            return v;
        }

        public static string S(Dictionary<string, object> d, string key)
        {
            object v = Raw(d, key);
            if (v == null) return "";
            return v as string ?? Convert.ToString(v, CultureInfo.InvariantCulture);
        }

        public static long L(Dictionary<string, object> d, string key)
        {
            return L(d, key, 0);
        }

        public static long L(Dictionary<string, object> d, string key, long fallback)
        {
            object v = Raw(d, key);
            if (v == null) return fallback;
            if (v is int) return (int)v;
            if (v is long) return (long)v;
            if (v is double) return (long)(double)v;
            if (v is decimal) return (long)(decimal)v;
            if (v is bool) return ((bool)v) ? 1 : 0;
            string str = v as string;
            if (str != null)
            {
                long parsed;
                if (long.TryParse(str, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed)) return parsed;
            }
            return fallback;
        }

        public static long TimestampMs(Dictionary<string, object> d, string key)
        {
            string raw = S(d, key);
            if (raw.Length == 0) return -1;
            DateTimeOffset parsed;
            if (!DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind, out parsed)) return -1;
            return parsed.ToUnixTimeMilliseconds();
        }

        public static string Escape(string s)
        {
            if (s == null) return "";
            StringBuilder b = new StringBuilder(s.Length + 16);
            foreach (char c in s)
            {
                switch (c)
                {
                    case '"': b.Append("\\\""); break;
                    case '\\': b.Append("\\\\"); break;
                    case '\n': b.Append("\\n"); break;
                    case '\r': b.Append("\\r"); break;
                    case '\t': b.Append("\\t"); break;
                    default:
                        if (c < ' ') b.Append("\\u").Append(((int)c).ToString("x4"));
                        else b.Append(c);
                        break;
                }
            }
            return b.ToString();
        }
    }

    public static class Fmt
    {
        public static string Tokens(long n)
        {
            if (n < 1000) return n.ToString(CultureInfo.InvariantCulture);
            double scaled = n < 1000000 ? n / 1000.0 : n / 1000000.0;
            string v = scaled >= 100
                ? Math.Round(scaled).ToString(CultureInfo.InvariantCulture)
                : (Math.Round(scaled * 10) / 10).ToString(CultureInfo.InvariantCulture);
            return v + (n < 1000000 ? "K" : "M");
        }

        public static string Duration(double ms)
        {
            double sec = ms / 1000.0;
            if (sec < 60) return (Math.Round(sec * 10) / 10).ToString(CultureInfo.InvariantCulture) + "s";
            int whole = (int)Math.Round(sec);
            return (whole / 60) + "m" + (whole % 60) + "s";
        }

        public static string Rate(double v)
        {
            return (Math.Round(v * 10) / 10).ToString(CultureInfo.InvariantCulture);
        }

        /// <summary>Same shape as the DeepSeek Harness stats line.</summary>
        public static string StatsLine(Stats s, bool withContext)
        {
            List<string> groups = new List<string>();
            if (s.Steps > 0)
            {
                groups.Add(s.Turns + " 轮 · " + s.Steps + " 步");
                List<string> durations = new List<string>();
                if (s.LlmMs > 0) durations.Add("LLM " + Duration(s.LlmMs));
                if (s.ToolMs > 0) durations.Add("工具调用 " + Duration(s.ToolMs));
                if (s.CompactionMs > 0) durations.Add("压缩 " + Duration(s.CompactionMs));
                if (durations.Count > 0) groups.Add(string.Join(" · ", durations.ToArray()));

                List<string> speeds = new List<string>();
                if (s.TtftMedianMs.HasValue) speeds.Add("首 token 中位 " + Duration(s.TtftMedianMs.Value));
                if (s.TokensPerSecond.HasValue) speeds.Add(Rate(s.TokensPerSecond.Value) + " tok/s");
                if (speeds.Count > 0) groups.Add(string.Join(" · ", speeds.ToArray()));
            }
            if (s.BilledInputTokens > 0 || s.Totals.OutputTokens > 0)
            {
                if (s.CacheHitPercent.HasValue) groups.Add("缓存命中 " + (long)s.CacheHitPercent.Value + "%");
                groups.Add("输入 " + Tokens(s.BilledInputTokens) + " tok · 输出 " + Tokens(s.Totals.OutputTokens) + " tok");
            }
            if (withContext && s.ContextPercent.HasValue)
            {
                groups.Add("上下文 " + s.ContextPercent.Value + "% (" + Tokens(s.ContextUsed) + " / " + Tokens(s.ContextWindow) + ")");
            }
            return string.Join(" | ", groups.ToArray());
        }
    }
}
