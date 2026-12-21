// Live state, refreshed off the UI thread.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Threading;

namespace CcckyHud
{
    /// <summary>Append-only lifecycle log; the only way to tell why a hidden app left.</summary>
    public static class Log
    {
        static readonly object Gate = new object();
        public static readonly string Path = System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "codex-usage-hud", "hud.log");

        public static void Line(string message)
        {
            try
            {
                lock (Gate)
                {
                    string dir = System.IO.Path.GetDirectoryName(Path);
                    if (!System.IO.Directory.Exists(dir)) System.IO.Directory.CreateDirectory(dir);
                    // Keep it bounded: this is a diagnostic, not an audit trail.
                    if (System.IO.File.Exists(Path) && new System.IO.FileInfo(Path).Length > 256 * 1024)
                        System.IO.File.Delete(Path);
                    System.IO.File.AppendAllText(Path,
                        DateTime.Now.ToString("MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture) + "  " + message
                        + Environment.NewLine);
                }
            }
            catch { }
        }
    }

    public class LiveView
    {
        public bool TurnOpen;
        public bool Streaming;
        public bool Locked;
        public long SinceWriteMs = -1;
        public long StepElapsedMs = -1;
        public string State = "空闲";
        public string StatusText = "";
    }

    public class HudDisplaySnapshot
    {
        public Stats Stats;
        public LiveView Live;
        public string Title;
        public string EmptyMessage;
        public string IndexSummary;
    }

    public class HudState
    {
        public RolloutFollower Follower = new RolloutFollower();
        public Stats Stats;
        public long UpdatedAtMs;
        public string PinnedSession;
        public string PinnedCwd;

        readonly IDesktopSessionSource _desktop;
        string _selectedId = "";
        string _title = "";
        string _emptyMessage = "";
        string _summary = "";
        string _selectionMode = "activity";
        public HudState() : this(new DesktopSessionTracker()) { }
        public HudState(IDesktopSessionSource desktop) { _desktop = desktop; }

        readonly object _gate = new object();
        bool _inFlight;
        bool _switching;
        Thread _poller;
        volatile bool _polling;

        public const long ActiveWindowMs = 30 * 60 * 1000;
        const long QuietAfterMs = 2500;
        public volatile bool FollowActivity;
        const int PollIntervalMs = 250;

        /// <summary>
        /// Refresh on a background thread.
        ///
        /// Parsing a fresh rollout is not cheap -- a 10MB session means thousands
        /// of JSON objects -- and doing that on the UI thread froze the bar for
        /// seconds, which is indistinguishable from a hung app. The UI now only
        /// reads the published Stats reference, which is swapped atomically.
        /// </summary>
        readonly AutoResetEvent wake=new AutoResetEvent(false);
        public void RequestRefresh() { wake.Set(); }

        public void StartBackgroundRefresh()
        {
            if (_poller != null) return;
            _polling = true;
            _poller = new Thread(delegate()
            {
                while (_polling)
                {
                    try { Refresh(); }
                    catch (Exception ex) { Log.Line("refresh failed: " + ex); }
                    var current=Stats;
                    wake.WaitOne(_selectionMode=="window" || (current!=null && current.TurnOpen && NowMs()-Follower.LastActivityMs<180000) ? PollIntervalMs : 750);
                }
            });
            _poller.IsBackground = true;
            _poller.Name = "usage-hud-refresh";
            _poller.Start();
        }

        public void StopBackgroundRefresh()
        {
            _polling = false;
            wake.Set();
        }

        public static long NowMs()
        {
            return (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds;
        }

        /// <summary>Ingest appended bytes. Guarded: the UI timer and the HTTP poller
        /// must never read the same byte range twice.</summary>
        public bool Refresh()
        {
            lock (_gate)
            {
                if (_inFlight) return false;
                _inFlight = true;
                try { return DoRefresh(); }
                finally { _inFlight = false; }
            }
        }

        bool DoRefresh()
        {
            long now = NowMs();
            DesktopSelection selected = FollowActivity || _desktop == null ? null : _desktop.Read();
            bool pinned = !string.IsNullOrEmpty(PinnedSession);
            bool exactSelection = pinned || selected != null;
            string wanted = pinned ? PinnedSession : (selected == null ? "" : selected.Id);
            string mode = pinned ? "locked" : (selected != null ? "window" : "activity");
            string priorMessage=_emptyMessage, priorSummary=_summary;
            _summary="";
            DesktopSelection row=null;
            RolloutFile target = null;
            if (exactSelection && wanted.Length > 0)
            {
                row = pinned ? SessionNames.Resolve(wanted) : selected;
                if(pinned && row!=null && row.Id.StartsWith(wanted,StringComparison.OrdinalIgnoreCase))wanted=row.Id;
                if (row != null && !string.IsNullOrEmpty(row.Path) && System.IO.File.Exists(row.Path))
                {
                    long mtime=0;
                    try { mtime=Sessions.ToMs(System.IO.File.GetLastWriteTimeUtc(row.Path)); }
                    catch(System.IO.IOException) { }
                    catch(UnauthorizedAccessException) { }
                    target = new RolloutFile { Path = row.Path, MtimeMs = mtime, ActivityMs = mtime };
                }
                else target = Sessions.FindById(wanted);
            }
            else if (!exactSelection)
                target = Sessions.PickActive(PinnedCwd, ActiveWindowMs, now);

            string title = wanted.Length > 0 ? SessionNames.Title(wanted)
                : (!exactSelection && Stats != null ? SessionNames.Title(Stats.SessionId) : "");
            if (selected != null && !pinned && selected.Title.Length > 0) title = selected.Title;
            bool identityChanged = _selectedId != wanted || _title != title || _selectionMode != mode;
            _selectedId = wanted; _title = title; _selectionMode = mode;
            if (identityChanged) UpdatedAtMs = now;
            if(!exactSelection && target==null)
            {
                bool hadSession=Stats!=null || Follower.Path!=null;
                if(hadSession)Follower.SwitchTo(null,0);
                Stats=null;_switching=false;_title="";
                _emptyMessage="暂无可读取的本机会话。";
                if(hadSession || priorMessage!=_emptyMessage)UpdatedAtMs=now;
                return hadSession || identityChanged || priorMessage!=_emptyMessage;
            }
            if (exactSelection && target == null)
            {
                if(wanted.Length>0 && row!=null && row.Tokens>=0)
                {
                    if(Follower.Path!=null)Follower.SwitchTo(null,0);
                    return Limited(row,"暂无本机日志",identityChanged,priorMessage,priorSummary,now);
                }
                bool hadStats = Stats != null || Follower.Path != null;
                if (Follower.Path != null) Follower.SwitchTo(null, 0);
                Stats = null; _switching = false;
                _emptyMessage = wanted.Length == 0 ? "当前窗口尚未选择本机会话。" : "当前会话暂无可读取的本机用量记录。";
                if (hadStats) UpdatedAtMs = now;
                return hadStats || identityChanged;
            }
            _emptyMessage = "";
            if (Follower.Path == null)
            {
                if (target == null) { Stats = null; _switching = false; return identityChanged; }
                SwitchTo(target, now);
            }
            else if (target != null && !string.Equals(target.Path, Follower.Path, StringComparison.OrdinalIgnoreCase)
                && (exactSelection || target.ActivityMs > Follower.LastActivityMs || !System.IO.File.Exists(Follower.Path)))
                SwitchTo(target, now);

            bool changed = Follower.Poll();
            if(!string.IsNullOrEmpty(Follower.ReadError))
                return Limited(row,Follower.ReadError,identityChanged || changed,priorMessage,priorSummary,now);
            if(!exactSelection && !string.IsNullOrEmpty(Follower.Path) && Stats==null && Follower.Events.Count==0)
                _title="";
            if (changed || Stats == null || _switching)
            {
                Stats next = Metrics.Compute(Follower.Events);
                // A long first read may outlast the user's visit to this thread.
                if(selected!=null && !pinned && NowMs()-now>=200)
                {
                    var current=_desktop.Read();
                    if(current!=null && current.Id!=wanted)
                    {
                        Stats=null;_switching=true;_title="";_selectedId="";
                        UpdatedAtMs=NowMs();RequestRefresh();
                        return true;
                    }
                }
                if (!string.IsNullOrEmpty(next.SessionId)
                    && (!exactSelection || next.SessionId.StartsWith(wanted, StringComparison.OrdinalIgnoreCase)))
                {
                    // Publish the title from the same accepted Stats identity. In
                    // activity mode the old title belongs to the previous rollout;
                    // updating it here prevents a one-refresh B-metrics/A-name mix.
                    Stats = next;
                    _title = selected != null && !pinned && selected.Title.Length > 0
                        ? selected.Title : SessionNames.Title(next.SessionId);
                    _switching = false;
                }
                else
                {
                    Stats = null;
                    _switching = true;
                }
                UpdatedAtMs = now;
                return true;
            }
            if (Stats != null && !exactSelection)
            {
                string nextTitle = SessionNames.Title(Stats.SessionId);
                if (_title != nextTitle) { _title = nextTitle; UpdatedAtMs = now; return true; }
            }
            return identityChanged;
        }

        bool Limited(DesktopSelection row,string message,bool changed,string oldMessage,string oldSummary,long now)
        {
            changed=changed || Stats!=null || _switching;
            Stats=null; _switching=false; _emptyMessage=message;
            if(row!=null && row.Id==_selectedId && (row.Model.Length>0 || row.Tokens>=0))
                _summary=(row.Model.Length==0?"Codex":row.Model)+(row.Tokens>=0?"  ·  累计 "+row.Tokens.ToString("N0",CultureInfo.InvariantCulture)+" tok":"");
            changed=changed || _summary!=oldSummary || _emptyMessage!=oldMessage;
            if(changed)UpdatedAtMs=now;
            return changed;
        }
        void SwitchTo(RolloutFile file, long now)
        {
            lastView=new HudDisplaySnapshot {Live=new LiveView(),Title=_title,EmptyMessage="正在读取会话…"};
            Follower.SwitchTo(file.Path, file.ActivityMs);
            Stats = null;
            _switching = true;
            UpdatedAtMs = now;
        }

        public string CurrentPath
        {
            get { lock (_gate) { return Follower.Path; } }
        }

        volatile HudDisplaySnapshot lastView=new HudDisplaySnapshot{Live=new LiveView(),EmptyMessage="正在读取会话…"};
        public HudDisplaySnapshot DisplaySnapshot()
        {
            if(!Monitor.TryEnter(_gate))return lastView;
            try
            {
                HudDisplaySnapshot snapshot = new HudDisplaySnapshot();
                snapshot.Stats = Stats;
                snapshot.Live = LiveUnsafe();
                snapshot.Title = _title;
                snapshot.EmptyMessage = _emptyMessage;
                snapshot.IndexSummary=_summary;
                lastView=snapshot;
                return snapshot;
            }
            finally { Monitor.Exit(_gate); }
        }

        public LiveView Live()
        {
            lock (_gate) { return LiveUnsafe(); }
        }

        LiveView LiveUnsafe()
        {
            LiveView v = new LiveView();
            long now = NowMs();
            long sinceWrite = Follower.LastActivityMs > 0 ? Math.Max(0, now - Follower.LastActivityMs) : -1;
            bool turnOpen = Stats != null && Stats.TurnOpen;
            v.SinceWriteMs = sinceWrite;
            v.Streaming = sinceWrite >= 0 && sinceWrite <= QuietAfterMs;
            v.TurnOpen = turnOpen;
            v.Locked = !string.IsNullOrEmpty(PinnedSession);
            v.StepElapsedMs = (turnOpen && Stats.LastBoundaryMs >= 0) ? Math.Max(0, now - Stats.LastBoundaryMs) : -1;
            v.State = Stats == null ? "空闲" : Stats.Activity(sinceWrite);
            if (turnOpen && v.StepElapsedMs >= 0) v.StatusText = v.State + " " + Fmt.Duration(v.StepElapsedMs);
            else if (sinceWrite > 5000) v.StatusText = v.State + " · 最近活动 " + Fmt.Duration(sinceWrite);
            else v.StatusText = v.State;
            // A locked bar deliberately follows one rollout, not the newest observed writer.
            v.StatusText = (v.Locked ? "锁定" : _selectionMode == "window" ? "窗口" : "活跃") + " · " + v.StatusText;
            return v;
        }

        /// <summary>Stop following the newest session and stay on the current one.</summary>
        public bool LockToCurrent()
        {
            lock (_gate)
            {
                if(Stats==null && _summary.Length>0 && _selectedId.Length>0)
                { PinnedSession=_selectedId;return true; }
                if (Stats == null || string.IsNullOrEmpty(Stats.SessionId)) return false;
                PinnedSession = Stats.SessionId;
                return true;
            }
        }

        public void SelectSession(string id)
        {
            lock (_gate) PinnedSession=id;
            RequestRefresh();
        }

        public void Unlock()
        {
            lock (_gate) { PinnedSession = null; }
            RequestRefresh();
        }

        public string ModelBadge()
        {
            return ModelBadge(Stats);
        }

        public static string ModelBadge(Stats s)
        {
            if (s == null || string.IsNullOrEmpty(s.Model)) return "—";
            return string.IsNullOrEmpty(s.Effort) ? s.Model : s.Model + " · " + s.Effort;
        }

        public string Header()
        {
            return Header(Stats);
        }

        public static string Header(Stats s)
        {
            if (s == null) return "";
            string id = string.IsNullOrEmpty(s.SessionId) ? "????????" : s.SessionId.Substring(0, Math.Min(8, s.SessionId.Length));
            return id + " · " + s.Turns + " 轮 · " + s.Steps + " 步 · 输出 " + Fmt.Tokens(s.Totals.OutputTokens) + " tok";
        }

        /// <summary>Snapshot for /api/stats and SSE, same field names as the Node server.</summary>
        public string SnapshotJson()
        {
            lock (_gate)
            {
                if (Stats == null && _summary.Length>0)
                    return "{\"ok\":false,\"reason\":\"limited\",\"message\":\""+Json.Escape(_emptyMessage)
                        +"\",\"summary\":\""+Json.Escape(_summary)+"\",\"path\":\"\",\"updatedAt\":"+UpdatedAtMs
                        +",\"session\":{\"id\":\""+Json.Escape(_selectedId)+"\",\"title\":\""+Json.Escape(_title)+"\"}}";
                if (Stats == null && _emptyMessage.Length > 0)
                    return "{\"ok\":false,\"reason\":\"no-local-data\",\"message\":\"" + Json.Escape(_emptyMessage)
                        + "\",\"path\":\"\",\"updatedAt\":" + UpdatedAtMs.ToString(CultureInfo.InvariantCulture)
                        + ",\"session\":{\"id\":\"" + Json.Escape(_selectedId) + "\",\"title\":\"" + Json.Escape(_title) + "\"}}";
                if (Stats == null && _switching)
                {
                    return "{\"ok\":false,\"reason\":\"switching\",\"message\":\"正在切换会话并读取数据…\",\"path\":\""
                        + Json.Escape(Follower.Path ?? "") + "\",\"updatedAt\":"
                        + UpdatedAtMs.ToString(CultureInfo.InvariantCulture) + "}";
                }
                return SnapshotJson(Stats, Follower.Path, Follower.FileMtimeMs,
                    Follower.LastActivityMs, UpdatedAtMs, LiveUnsafe(), _title);
            }
        }

        /// <summary>
        /// Snapshot for /api/stats, SSE, and the history detail view. Shared so a
        /// historical session renders through exactly the same formatter as the
        /// live one; pass a null live view for a session that is not being followed.
        /// </summary>
        public static string SnapshotJson(Stats stats, string path, long fileMtimeMs, long activityMs, long updatedAt, LiveView live, string title = null)
        {
            StringBuilder b = new StringBuilder(2048);
            Stats s = stats;
            if (s == null)
            {
                b.Append("{\"ok\":false,\"reason\":\"no-session\",\"message\":\"没有找到任何 Codex 会话记录。\"}");
                return b.ToString();
            }
            LiveView v = live;
            if (v == null)
            {
                v = new LiveView();
                v.Locked = false;
                v.TurnOpen = false;
                v.Streaming = false;
                v.SinceWriteMs = activityMs > 0 ? Math.Max(0, NowMs() - activityMs) : -1;
                v.State = "历史记录";
                v.StatusText = "历史记录 · 最近写入 " + Fmt.Duration(v.SinceWriteMs);
            }
            string id = string.IsNullOrEmpty(s.SessionId) ? "????????" : s.SessionId;
            double? rate = s.TokensPerSecond;
            double? eff = s.EffectiveTokensPerSecond;

            b.Append("{\"ok\":true,");
            b.Append("\"path\":\"").Append(Json.Escape(path ?? "")).Append("\",");
            b.Append("\"updatedAt\":").Append(updatedAt.ToString(CultureInfo.InvariantCulture)).Append(',');
            b.Append("\"session\":{");
            b.Append("\"id\":\"").Append(Json.Escape(id)).Append("\",");
            b.Append("\"title\":\"").Append(Json.Escape(title ?? SessionNames.Title(id))).Append("\",");
            b.Append("\"shortId\":\"").Append(Json.Escape(id.Substring(0, Math.Min(8, id.Length)))).Append("\",");
            b.Append("\"cwd\":\"").Append(Json.Escape(s.Cwd)).Append("\",");
            b.Append("\"model\":\"").Append(Json.Escape(s.Model)).Append("\",");
            b.Append("\"modelProvider\":\"").Append(Json.Escape(s.ModelProvider)).Append("\",");
            b.Append("\"effort\":\"").Append(Json.Escape(s.Effort)).Append("\",");
            b.Append("\"cliVersion\":\"").Append(Json.Escape(s.CliVersion)).Append("\",");
            b.Append("\"modelHistory\":[");
            for (int i = 0; i < s.ModelHistory.Count; i++)
            {
                ModelChange c = s.ModelHistory[i];
                if (i > 0) b.Append(',');
                b.Append("{\"model\":\"").Append(Json.Escape(c.Model)).Append("\",\"effort\":\"")
                 .Append(Json.Escape(c.Effort)).Append("\",\"provider\":\"").Append(Json.Escape(c.Provider))
                 .Append("\",\"atMs\":").Append(c.AtMs.ToString(CultureInfo.InvariantCulture)).Append('}');
            }
            b.Append("]},");

            b.Append("\"raw\":{");
            b.Append("\"turns\":").Append(s.Turns).Append(',');
            b.Append("\"steps\":").Append(s.Steps).Append(',');
            b.Append("\"llmMs\":").Append(Num(s.LlmMs)).Append(',');
            b.Append("\"toolMs\":").Append(Num(s.ToolMs)).Append(',');
            b.Append("\"compactionMs\":").Append(Num(s.CompactionMs)).Append(',');
            b.Append("\"ttftAvgMs\":").Append(NumN(s.TtftAvgMs)).Append(',');
            b.Append("\"ttftMedianMs\":").Append(NumN(s.TtftMedianMs)).Append(',');
            b.Append("\"ttftSkewed\":").Append(s.TtftSkewed ? "true" : "false").Append(',');
            b.Append("\"ttftSteps\":").Append(s.TtftSteps).Append(',');
            b.Append("\"tokensPerSecond\":").Append(NumN(rate)).Append(',');
            b.Append("\"effectiveTokensPerSecond\":").Append(NumN(eff)).Append(',');
            b.Append("\"cacheHitPercent\":").Append(NumN(s.CacheHitPercent)).Append(',');
            b.Append("\"inputTokens\":").Append(s.BilledInputTokens).Append(',');
            b.Append("\"totalTokens\":").Append(s.Totals.TotalTokens).Append(',');
            b.Append("\"outputTokens\":").Append(s.Totals.OutputTokens).Append(',');
            b.Append("\"cachedInputTokens\":").Append(s.Totals.CachedInputTokens).Append(',');
            b.Append("\"contextPercent\":").Append(s.ContextPercent.HasValue ? s.ContextPercent.Value.ToString(CultureInfo.InvariantCulture) : "null").Append(',');
            b.Append("\"contextUsed\":").Append(s.ContextUsed >= 0 ? s.ContextUsed.ToString(CultureInfo.InvariantCulture) : "null").Append(',');
            b.Append("\"contextWindow\":").Append(s.ContextWindow > 0 ? s.ContextWindow.ToString(CultureInfo.InvariantCulture) : "null").Append(',');
            b.Append("\"fileMtimeMs\":").Append(fileMtimeMs > 0 ? fileMtimeMs.ToString(CultureInfo.InvariantCulture) : "null").Append(',');
            b.Append("\"activityMs\":").Append(activityMs > 0 ? activityMs.ToString(CultureInfo.InvariantCulture) : "null").Append(',');
            b.Append("\"stale\":").Append((activityMs > 0 && NowMs() - activityMs > ActiveWindowMs) ? "true" : "false").Append(',');
            b.Append("\"trend\":[").Append(string.Join(",", s.Trend.ConvertAll(x => Num(x)))).Append("],");
            b.Append("\"turnOpen\":").Append(v.TurnOpen ? "true" : "false").Append(',');
            b.Append("\"streaming\":").Append(v.Streaming ? "true" : "false").Append(',');
            b.Append("\"sinceWriteMs\":").Append(v.SinceWriteMs >= 0 ? v.SinceWriteMs.ToString(CultureInfo.InvariantCulture) : "null").Append(',');
            b.Append("\"stepElapsedMs\":").Append(v.StepElapsedMs >= 0 ? v.StepElapsedMs.ToString(CultureInfo.InvariantCulture) : "null").Append(',');
            b.Append("\"modelChangedAgoMs\":").Append(s.ModelChangedAtMs >= 0
                ? Math.Max(0, NowMs() - s.ModelChangedAtMs).ToString(CultureInfo.InvariantCulture) : "null").Append(',');
            b.Append("\"locked\":").Append(v.Locked ? "true" : "false");
            b.Append("},");

            b.Append("\"display\":{");
            b.Append("\"line\":\"").Append(Json.Escape(Fmt.StatsLine(s, true))).Append("\",");
            b.Append("\"header\":\"").Append(Json.Escape(Header(s))).Append("\",");
            b.Append("\"model\":\"").Append(Json.Escape(string.IsNullOrEmpty(s.Model) ? "—" : s.Model)).Append("\",");
            b.Append("\"modelBadge\":\"").Append(Json.Escape(ModelBadge(s))).Append("\",");
            b.Append("\"modelProvider\":\"").Append(Json.Escape(s.ModelProvider)).Append("\",");
            b.Append("\"modelChanged\":").Append(s.ModelHistory.Count > 1 ? "true" : "false").Append(',');
            b.Append("\"state\":\"").Append(Json.Escape(v.State)).Append("\",");
            b.Append("\"statusText\":\"").Append(Json.Escape(v.StatusText)).Append("\",");
            b.Append("\"stepTimer\":\"").Append(Json.Escape(v.StepElapsedMs >= 0 ? Fmt.Duration(v.StepElapsedMs) : "")).Append("\",");
            b.Append("\"sinceWrite\":\"").Append(Json.Escape(v.SinceWriteMs >= 0 ? Fmt.Duration(v.SinceWriteMs) : "")).Append("\",");
            b.Append("\"rate\":\"").Append(Json.Escape(rate.HasValue ? Fmt.Rate(rate.Value) : "—")).Append("\",");
            b.Append("\"ttft\":\"").Append(Json.Escape(s.TtftMedianMs.HasValue ? Fmt.Duration(s.TtftMedianMs.Value) : "—")).Append("\",");
            b.Append("\"ttftAvg\":\"").Append(Json.Escape(s.TtftAvgMs.HasValue ? Fmt.Duration(s.TtftAvgMs.Value) : "—")).Append("\",");
            b.Append("\"ttftNote\":\"").Append(s.TtftSkewed
                ? "部分步的首 token 耗时含等待（审批或停顿），均值被拉高" : "").Append("\",");
            b.Append("\"cache\":\"").Append(Json.Escape(s.CacheHitPercent.HasValue ? ((long)s.CacheHitPercent.Value).ToString(CultureInfo.InvariantCulture) : "—")).Append("\",");
            b.Append("\"context\":\"").Append(Json.Escape(s.ContextPercent.HasValue ? s.ContextPercent.Value.ToString(CultureInfo.InvariantCulture) : "—")).Append("\",");
            b.Append("\"contextText\":\"").Append(Json.Escape(s.ContextPercent.HasValue
                ? "上下文 " + Fmt.Tokens(s.ContextUsed) + " / " + Fmt.Tokens(s.ContextWindow) : "上下文 —")).Append("\",");
            b.Append("\"input\":\"").Append(Json.Escape(Fmt.Tokens(s.BilledInputTokens))).Append("\",");
            b.Append("\"output\":\"").Append(Json.Escape(Fmt.Tokens(s.Totals.OutputTokens))).Append("\"");
            b.Append("},");

            b.Append("\"turns\":[");
            for (int i = 0; i < s.TurnList.Count; i++)
            {
                TurnStat t = s.TurnList[i];
                if (i > 0) b.Append(',');
                b.Append("{\"index\":").Append(i + 1).Append(',');
                b.Append("\"steps\":").Append(t.Steps).Append(',');
                b.Append("\"llmMs\":").Append(Num(t.LlmMs)).Append(',');
                b.Append("\"toolMs\":").Append(Num(t.ToolMs)).Append(',');
                b.Append("\"ttftAvgMs\":").Append(NumN(t.TtftAvgMs)).Append(',');
                b.Append("\"tokensPerSecond\":").Append(NumN(t.TokensPerSecond)).Append(',');
                b.Append("\"cacheHitPercent\":").Append(NumN(t.CacheHitPercent)).Append(',');
                b.Append("\"outputTokens\":").Append(t.Usage.OutputTokens).Append('}');
            }
            b.Append("]}");
            return b.ToString();
        }

        static string Num(double v)
        {
            return Math.Round(v).ToString(CultureInfo.InvariantCulture);
        }

        static string NumN(double? v)
        {
            if (!v.HasValue) return "null";
            // InvariantCulture keeps the decimal point a "." so the payload stays valid JSON.
            return (Math.Round(v.Value * 1000) / 1000.0).ToString(CultureInfo.InvariantCulture);
        }
    }
}
