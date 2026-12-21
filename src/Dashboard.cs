// Local dashboard: a minimal HTTP/1.1 server on a raw TcpListener.
//
// HttpListener would need an administrative URL ACL for a non-localhost prefix
// on many machines, which would break the "runs anywhere" promise; a socket
// listener needs no privileges. Binds 127.0.0.1 only and reads nothing but the
// local Codex rollouts.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace CcckyHud
{
    public class Dashboard
    {
        readonly HudState _state;
        readonly int _port;
        TcpListener _listener;
        volatile bool _running;
        readonly List<TcpClient> _streams = new List<TcpClient>();
        readonly object _streamGate = new object();

        public Dashboard(HudState state, int port)
        {
            _state = state;
            _port = port;
        }

        public int Port { get { return _port; } }

        public bool Start()
        {
            try
            {
                _listener = new TcpListener(IPAddress.Loopback, _port);
                _listener.Start();
            }
            catch { return false; }
            _running = true;
            Thread t = new Thread(AcceptLoop);
            t.IsBackground = true;
            t.Start();
            return true;
        }

        public void Stop()
        {
            _running = false;
            try { if (_listener != null) _listener.Stop(); } catch { }
            lock (_streamGate)
            {
                foreach (TcpClient c in _streams) { try { c.Close(); } catch { } }
                _streams.Clear();
            }
        }

        void AcceptLoop()
        {
            while (_running)
            {
                TcpClient client = null;
                try { client = _listener.AcceptTcpClient(); }
                catch { if (!_running) return; continue; }
                try
                {
                    Thread t = new Thread(delegate() { Handle(client); });
                    t.IsBackground = true;
                    t.Start();
                }
                catch (Exception ex)
                {
                    // Never let a failed thread spawn kill the accept loop: an
                    // escaped exception here would take the whole app down.
                    Log.Line("accept: cannot spawn handler thread: " + ex.Message);
                    try { client.Close(); } catch { }
                }
            }
        }

        void Handle(object arg)
        {
            TcpClient client = (TcpClient)arg;
            try
            {
                client.ReceiveTimeout = 5000;
                client.SendTimeout = 5000;
                NetworkStream ns = client.GetStream();
                string requestLine = ReadLine(ns);
                if (requestLine == null) { client.Close(); return; }
                string host=null;
                bool invalid=false;
                while (true)
                {
                    string h = ReadLine(ns);
                    if (h == null || h.Length == 0) break;
                    if(h.StartsWith("Host:",StringComparison.OrdinalIgnoreCase))
                    {
                        if(host!=null)invalid=true;
                        host=h.Substring(5).Trim().ToLowerInvariant();
                    }
                }
                string suffix=":"+_port.ToString(CultureInfo.InvariantCulture);
                if(invalid || (host!="127.0.0.1"+suffix && host!="localhost"+suffix &&
                    !(_port==80 && (host=="127.0.0.1" || host=="localhost"))))
                {Send(ns,"403 Forbidden","text/plain","Local dashboard only");return;}
                string[] parts = requestLine.Split(' ');
                string path = parts.Length >= 2 ? parts[1] : "/";
                string query = "";
                int q = path.IndexOf('?');
                if (q >= 0) { query = path.Substring(q + 1); path = path.Substring(0, q); }

                if (path == "/api/insights") Send(ns,"200 OK","application/json; charset=utf-8",Insights.Read());
                else if (path == "/api/today") Send(ns, "200 OK", "application/json; charset=utf-8", DailyTotals.Read());
                else if (path == "/api/stats")
                {
                    Send(ns, "200 OK", "application/json; charset=utf-8", _state.SnapshotJson());
                }
                else if (path == "/api/sessions")
                {
                    int page;
                    int.TryParse(QueryValue(query, "page"), out page);
                    Send(ns, "200 OK", "application/json; charset=utf-8", SessionsJson(12, page));
                }
                else if (path == "/api/session")
                {
                    string id = QueryValue(query, "id");
                    SessionRow row = SessionLibrary.Find(id);
                    if (row == null || row.Metrics == null)
                        Send(ns, "404 Not Found", "application/json; charset=utf-8",
                            "{\"ok\":false,\"message\":\"会话不存在或日志暂不可读\"}");
                    else
                        Send(ns, "200 OK", "application/json; charset=utf-8",
                            HudState.SnapshotJson(row.Metrics, row.Path, row.MtimeMs, row.ActivityMs, row.MtimeMs, null,row.Title));
                }
                else if (path == "/api/stream")
                {
                    ServeStream(client, ns);
                    return;
                }
                else
                {
                    bool compact = query.IndexOf("compact=1", StringComparison.Ordinal) >= 0;
                    Send(ns, "200 OK", "text/html; charset=utf-8", compact ? Pages.Compact() : Pages.Dashboard());
                }
            }
            catch { }
            finally { try { client.Close(); } catch { } }
        }

        static string QueryValue(string query, string key)
        {
            if (string.IsNullOrEmpty(query)) return "";
            foreach (string part in query.Split('&'))
            {
                int eq = part.IndexOf('=');
                if (eq < 0) continue;
                if (part.Substring(0, eq) != key) continue;
                return Uri.UnescapeDataString(part.Substring(eq + 1));
            }
            return "";
        }

        /// <summary>
        /// Recent sessions with their key metrics: this is the comparison view.
        /// Metrics come from the cache, so only the first load is expensive.
        /// </summary>
        string SessionsJson(int limit, int page)
        {
            string currentPath = _state.CurrentPath;
            int pages;
            List<SessionRow> rows = SessionLibrary.Page(limit, ref page, out pages);
            System.Text.StringBuilder b = new System.Text.StringBuilder(4096);
            b.Append("{\"ok\":true,\"page\":").Append(page).Append(",\"pages\":").Append(pages).Append(",\"current\":\"").Append(Json.Escape(currentPath ?? "")).Append("\",\"rows\":[");
            long now = HudState.NowMs();
            for (int i = 0; i < rows.Count; i++)
            {
                SessionRow r = rows[i];
                if (i > 0) b.Append(',');
                b.Append("{\"id\":\"").Append(Json.Escape(r.Id)).Append("\",");
                b.Append("\"title\":\"").Append(Json.Escape(string.IsNullOrEmpty(r.Title) ? r.Id : r.Title)).Append("\",");
                b.Append("\"cwd\":\"").Append(Json.Escape(r.Cwd)).Append("\",");
                b.Append("\"ageMs\":").Append(Math.Max(0, now - r.ActivityMs)).Append(',');
                b.Append("\"sizeBytes\":").Append(r.SizeBytes).Append(',');
                b.Append("\"current\":").Append(r.Path == currentPath ? "true" : "false").Append(',');
                Stats m = r.Metrics;
                if (m!=null) b.Append("\"phase\":\"").Append(m.Activity(now-r.ActivityMs)).Append("\",");
                if (m == null)
                {
                    b.Append("\"ok\":false}");
                    continue;
                }
                b.Append("\"ok\":true,");
                b.Append("\"model\":\"").Append(Json.Escape(m.Model)).Append("\",");
                b.Append("\"effort\":\"").Append(Json.Escape(m.Effort)).Append("\",");
                b.Append("\"turns\":").Append(m.Turns).Append(',');
                b.Append("\"steps\":").Append(m.Steps).Append(',');
                b.Append("\"llmMs\":").Append(Math.Round(m.LlmMs)).Append(',');
                b.Append("\"toolMs\":").Append(Math.Round(m.ToolMs)).Append(',');
                b.Append("\"ttftAvgMs\":").Append(NumOrNull(m.TtftAvgMs)).Append(',');
                b.Append("\"tokensPerSecond\":").Append(NumOrNull(m.TokensPerSecond)).Append(',');
                b.Append("\"cacheHitPercent\":").Append(NumOrNull(m.CacheHitPercent)).Append(',');
                b.Append("\"contextPercent\":").Append(m.ContextPercent.HasValue
                    ? m.ContextPercent.Value.ToString(System.Globalization.CultureInfo.InvariantCulture) : "null").Append(',');
                b.Append("\"inputTokens\":").Append(m.BilledInputTokens).Append(',');
                b.Append("\"totalTokens\":").Append(m.Totals.TotalTokens).Append(',');
                b.Append("\"outputTokens\":").Append(m.Totals.OutputTokens).Append(',');
                b.Append("\"line\":\"").Append(Json.Escape(Fmt.StatsLine(m, true))).Append("\"}");
            }
            b.Append("]}");
            return b.ToString();
        }

        static string NumOrNull(double? v)
        {
            if (!v.HasValue) return "null";
            return (Math.Round(v.Value * 1000) / 1000.0).ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        void ServeStream(TcpClient client, NetworkStream ns)
        {
            byte[] header = Encoding.UTF8.GetBytes(
                "HTTP/1.1 200 OK\r\n" +
                "Content-Type: text/event-stream; charset=utf-8\r\n" +
                "Cache-Control: no-store\r\n" +
                "Connection: keep-alive\r\n\r\n");
            ns.Write(header, 0, header.Length);
            lock (_streamGate) { _streams.Add(client); }
            try
            {
                SendEvent(ns, _state.SnapshotJson());
                while (_running && client.Connected)
                {
                    Thread.Sleep(700);
                    SendEvent(ns, _state.SnapshotJson());
                }
            }
            catch { }
            finally { lock (_streamGate) { _streams.Remove(client); } }
        }

        static void SendEvent(NetworkStream ns, string payload)
        {
            byte[] data = Encoding.UTF8.GetBytes("data: " + payload + "\n\n");
            ns.Write(data, 0, data.Length);
            ns.Flush();
        }

        static void Send(NetworkStream ns, string status, string contentType, string body)
        {
            byte[] payload = Encoding.UTF8.GetBytes(body);
            StringBuilder h = new StringBuilder();
            h.Append("HTTP/1.1 ").Append(status).Append("\r\n");
            h.Append("Content-Type: ").Append(contentType).Append("\r\n");
            h.Append("Content-Length: ").Append(payload.Length.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
            h.Append("Cache-Control: no-store\r\n");
            h.Append("Connection: close\r\n\r\n");
            byte[] head = Encoding.ASCII.GetBytes(h.ToString());
            ns.Write(head, 0, head.Length);
            ns.Write(payload, 0, payload.Length);
            ns.Flush();
        }

        static string ReadLine(NetworkStream ns)
        {
            StringBuilder sb = new StringBuilder(128);
            int b;
            while ((b = ns.ReadByte()) >= 0)
            {
                if (b == '\n') break;
                if (b != '\r') sb.Append((char)b);
                if (sb.Length > 4096) break;
            }
            if (b < 0 && sb.Length == 0) return null;
            return sb.ToString();
        }
    }

    static class Pages
    {
        /// <summary>Build stamp of the running executable.</summary>
        public static string BuildStamp()
        {
            try
            {
                string exe = System.Reflection.Assembly.GetEntryAssembly().Location;
                return System.IO.File.GetLastWriteTime(exe).ToString("MM-dd HH:mm");
            }
            catch { return "?"; }
        }

        const string Style =
            ":root{color-scheme:dark;--bg:#0C1322;--panel:#17243B;--raised:#273A59;--line:#2C3D59;" +
            "--fg:#F2F6FF;--dim:#A4B6D2;--active:#75E5D5;--warn:#E4B36D;--error:#E18478;" +
            "--mono:Consolas,'Cascadia Mono',monospace;--ui:'Segoe UI','Microsoft YaHei UI',sans-serif}" +
            "*{box-sizing:border-box}html{min-width:320px;background:var(--bg);scrollbar-color:var(--line) var(--bg)}" +
            "body{margin:0;background:var(--bg);color:var(--fg);font:14px/1.55 var(--ui);}" +
            ".masthead{max-width:1180px;margin:0 auto;padding:24px 30px 0}" +
            ".mast-top{display:flex;align-items:flex-start;justify-content:space-between;gap:20px}" +
            ".brand-kicker,.eyebrow{font:10px/1.4 var(--mono);letter-spacing:.12em;text-transform:uppercase;color:var(--dim)}" +
            ".brand-kicker{display:flex;align-items:center;gap:9px}.brand-mark{width:18px;height:2px;background:var(--active);display:inline-block}" +
            "h1{font-size:20px;line-height:1.25;font-weight:600;letter-spacing:-.025em;margin:8px 0 0}" +
            "#build{font:10px/1.4 var(--mono);font-weight:400;color:var(--dim);margin-left:10px;letter-spacing:0}" +
            ".connection{display:flex;align-items:center;gap:8px;padding:7px 10px;border:1px solid var(--line);" +
            "border-radius:999px;color:var(--dim);font-size:11px;white-space:nowrap;margin-top:7px}" +
            ".connection-mark{width:7px;height:7px;border-radius:50%;background:var(--dim)}" +
            ".connection.online .connection-mark{background:var(--active)}.connection.reconnecting{color:var(--error);border-color:#58403C}" +
            ".connection.reconnecting .connection-mark{background:var(--error)}" +
            ".session-meta{margin-top:18px;padding:12px 0 13px;border-top:1px solid var(--line);border-bottom:1px solid var(--line)}" +
            ".sub{font-size:13px;color:var(--fg);overflow-wrap:anywhere}.session-summary{margin-top:4px;color:var(--dim);font:11px/1.5 var(--mono)}" +
            ".shell{max-width:1180px;margin:0 auto;padding:20px 30px 42px}" +
            ".live-instrument{position:relative;overflow:hidden;background:var(--panel);border:1px solid var(--line);" +
            "border-radius:8px;padding:20px 22px 18px 27px}" +
            ".live-instrument.activity-rail:before{content:'';position:absolute;left:0;top:15px;bottom:15px;width:3px;background:var(--line)}" +
            ".live-instrument.active:before{background:var(--active)}.live-instrument.switching:before{background:var(--warn)}" +
            ".live-instrument.empty:before{background:var(--error)}" +
            ".instrument-head{display:flex;align-items:center;justify-content:space-between;gap:12px;margin-bottom:15px}" +
            ".state-badge{display:inline-flex;align-items:center;gap:7px;color:var(--dim);font-size:11px}" +
            ".state-badge:before{content:'';width:6px;height:6px;border-radius:50%;background:currentColor}" +
            ".live-instrument.active .state-badge{color:var(--active)}.live-instrument.switching .state-badge{color:var(--warn)}" +
            ".live-instrument.empty .state-badge{color:var(--error)}" +
            ".instrument-grid{display:grid;grid-template-columns:minmax(0,1.15fr) minmax(250px,.85fr);gap:26px;align-items:stretch}" +
            ".rate-panel{padding-right:24px;border-right:1px solid var(--line)}.metric-label{font-size:11px;color:var(--dim)}" +
            ".rate-value{font:600 clamp(40px,6vw,62px)/1.08 var(--mono);letter-spacing:-.07em;color:var(--active);margin-top:7px}" +
            ".unit{font:12px/1.4 var(--ui);letter-spacing:0;color:var(--dim);margin-left:9px}" +
            ".note{font-size:11px;color:var(--dim);margin-top:7px;min-height:17px}" +
            ".context-panel{display:flex;flex-direction:column;justify-content:center;min-width:0}" +
            ".context-top{display:flex;align-items:baseline;justify-content:space-between;gap:12px}" +
            ".context-value{font:500 25px/1.3 var(--mono);letter-spacing:-.04em}" +
            ".context-track{height:7px;background:var(--raised);border-radius:99px;overflow:hidden;margin:13px 0 2px}" +
            ".context-fill{height:100%;width:0;background:var(--active);transition:width .2s ease,background-color .2s ease}" +
            ".context-note{font-size:11px;color:var(--dim)}" +
            ".metric-row{display:grid;grid-template-columns:repeat(3,minmax(0,1fr));margin-top:18px;border-top:1px solid var(--line)}" +
            ".metric{padding:14px 14px 0 0;min-width:0}.metric+.metric{border-left:1px solid var(--line);padding-left:18px}" +
            ".metric-value{font:500 17px/1.35 var(--mono);margin-top:5px;overflow-wrap:anywhere}" +
            ".metric-note{font-size:10px;color:var(--dim);margin-top:4px}" +
            ".section{margin-top:28px}.section-head{display:flex;align-items:center;justify-content:space-between;gap:16px;margin-bottom:10px}" +
            "h2{margin:0;font-size:13px;line-height:1.4;font-weight:600;letter-spacing:.01em}" +
            ".hint{color:var(--dim);font-size:11px;font-weight:400;margin-left:8px}" +
            ".mini{display:none;padding:6px 10px;border-radius:5px;background:var(--raised);border:1px solid var(--line);" +
            "color:var(--fg);font:11px var(--ui);cursor:pointer}.mini:hover{border-color:var(--active);color:var(--active)}" +
            ".table-wrap{overflow:auto;border:1px solid var(--line);border-radius:7px;background:var(--panel)}" +
            "table{width:100%;border-collapse:collapse}th,td{text-align:right;padding:9px 11px;border-bottom:1px solid var(--line);" +
            "font-size:11px;white-space:nowrap}th:first-child,td:first-child{text-align:left}th{color:var(--dim);font-weight:500}" +
            "tbody tr:last-child td{border-bottom:0}.barcell{width:23%;min-width:100px}" +
            ".track{height:6px;background:var(--raised);border-radius:99px;overflow:hidden}.fill{height:100%;background:var(--active);border-radius:99px}" +
            "tr.row{cursor:pointer}tr.row:hover td,tr.row:focus td{background:var(--raised)}tr.row:focus{outline:none}" +
            "tr.row:focus td:first-child{box-shadow:inset 3px 0 var(--active)}tr.cur td:first-child{color:var(--active);font-weight:600}" +
            "#stale{color:var(--warn)}#lock{color:var(--active)}.sub #stateDot{display:inline-block;width:7px;height:7px;border-radius:50%;background:var(--dim);margin-right:7px}.sub #stateDot.on{background:var(--active)}.empty-cell{color:var(--dim);text-align:left!important}" +
            "button:focus-visible,tr.row:focus-visible{outline:2px solid var(--active);outline-offset:2px}" +
            "@keyframes live-pulse{0%,100%{opacity:1}50%{opacity:.55}}.live-instrument.active .state-badge:before{animation:live-pulse 1.6s ease-in-out infinite}" +
            "@media(max-width:760px){.masthead{padding:20px 20px 0}.shell{padding:17px 20px 34px}" +
            ".instrument-grid{grid-template-columns:minmax(0,1fr) minmax(190px,.8fr);gap:18px}.rate-panel{padding-right:18px}" +
            ".barcell{min-width:80px}}" +
            "@media(max-width:560px){.masthead{padding:18px 15px 0}.mast-top{align-items:center}.connection{font-size:0;padding:9px}" +
            ".connection-mark{width:8px;height:8px}.shell{padding:14px 15px 30px}.live-instrument{padding:17px 15px 15px 20px}" +
            ".instrument-grid{grid-template-columns:1fr;gap:15px}.rate-panel{border-right:0;border-bottom:1px solid var(--line);padding:0 0 14px}" +
            ".rate-value{font-size:48px}.context-panel{padding-right:2px}.metric-row{grid-template-columns:repeat(2,minmax(0,1fr))}" +
            ".metric:last-child{grid-column:1/-1;border-left:0;padding-left:0;padding-top:11px}.metric:nth-child(2){padding-left:14px}" +
            ".metric{padding-top:11px}.section-head{align-items:flex-start}h1{font-size:18px}" +
            "#turns table{min-width:640px}}" +
            "@media(max-width:370px){.connection{display:none}.metric-value{font-size:15px}.rate-value{font-size:42px}}" +
            "@media(prefers-reduced-motion:reduce){*,*::before,*::after{scroll-behavior:auto!important;animation:none!important;transition:none!important}}";

        const string Script =
            "var $=function(id){return document.getElementById(id)};" +
            "function dur(ms){if(ms==null)return '\\u2014';var s=ms/1000;if(s<60)return (Math.round(s*10)/10)+'s';" +
            "var w=Math.round(s);return Math.floor(w/60)+'m'+(w%60)+'s'}" +
            "function esc(s){return String(s).replace(/[&<>]/g,function(c){return {'&':'&amp;','<':'&lt;','>':'&gt;'}[c]})}" +
            "function setConnection(state,label){var e=$('connection');pushDisconnected=state==='reconnecting';if(e)e.className='connection '+state;" +
            "var t=$('connectionText');if(t)t.textContent=label;var c=$('statusLabel');if(c&&state==='reconnecting'){c.textContent=label;c.className='status-label warning'}}" +
            "var viewingHistory=false,lastLive=null,pushDisconnected=false;" +
            "function acceptLive(s,source){if(source==='stream')setConnection('online','已连接');if(lastLive&&Number(lastLive.updatedAt||0)>Number(s.updatedAt||0)){if(source==='stream'&&!viewingHistory)render(lastLive);return;}" +
            "var changed=!lastLive||lastLive.path!==s.path||lastLive.ok!==s.ok||" +
            "(lastLive.session&&s.session&&lastLive.session.id!==s.session.id);" +
            "lastLive=s;if(source!=='poll'&&source!=='stream')setConnection('online','已连接');if(!viewingHistory)render(s);" +
            "if(changed&&typeof loadSessions==='function')loadSessions()}" +
            "fetch('/api/stats').then(function(r){return r.json()}).then(acceptLive).catch(function(){" +
            "setConnection('reconnecting','连接中断 · 正在重连')});" +
            "var es=new EventSource('/api/stream');" +
            "es.onmessage=function(e){if(window.__poll){clearInterval(window.__poll);window.__poll=null}" +
            "acceptLive(JSON.parse(e.data),'stream')};" +
            "es.onerror=function(){setConnection('reconnecting','实时推送中断 · 正在重连');" +
            "var el=$('sub');if(el&&!viewingHistory)el.textContent='与 HUD 服务断开，正在重连…';" +
            "if(!window.__poll){window.__poll=setInterval(function(){" +
            "fetch('/api/stats').then(function(r){return r.json()}).then(function(s){acceptLive(s,'poll')}).catch(function(){" +
            "setConnection('reconnecting','本机服务不可用 · 正在重试')})},1000)}};";

        public static string Dashboard()
        {
            StringBuilder b = new StringBuilder(12288);
            b.Append("<!doctype html><html lang=\"zh-CN\"><head><meta charset=\"utf-8\">");
            b.Append("<link rel='icon' href='data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAGAAAABgCAYAAADimHc4AAA0g0lEQVR4nL19B7hdVZ3vb5dT7j2339ybXmjBJHREGAIGUKqMjkgErCgD6PcsiPIsICHYZpzRsb2ZAYFBRnFIFGToIMEYisGEEiCQhED6ze33nHv6bu/7r7bX2udcgr753oaTe84uq/x7W2tb+CuOKIqsG/4AZ+Xplq+f/+hNxZlWS+6gMMJcv4b+KERrEMJCCPqfH4nvb/cItXtt+ag6F6h7zGuhfhmh/C2uharRkD/Hfst76KEQiOi/sAxgCAh2W6XCm4/8aPGAPrZlK55w195wWgDLivAXHtZfdntkrYpgf9iy2JQOPefBzBlXnntK6OPccjlcWpksL6yWaz2eB/hegMAPEIkhsT+R+KtOgF23LPOe+KJ5M28rYoOO6EdE0BEX2MWIn9eu807FveqesOEcojA+L57hvwkhEWzLZvB1UukxN5XdmnJTT1nAQ3s2P/Lk6w9/sUZ9Ll8eOatXE9bePiLeNgKWr4qc1R/mgL/4p6VZ/Ye2XlYu+h+fGK8dNjY4idF9e1GaGEG9UkTo18MoDIhyeCcEYQll1S2N0Uqc0cbNgEvAFld0YEoA6b/ZMwREeS6cEuiqPXk/o3oNIQLo8T3sWcuyHdtJZZBp7UGucwZa2rqRyea2pdzMfwbloVufvu2sfRwRq5zVqz8c/I8hYFUUOUT1i5e/3HbelUu+XCzVPz+wq9T75stbML5/bxh41dBGYFtWaBGXsEHrMkP1Rpd1XFgS2s05QLGMhgCBnBhATRBiAFBei6m76XkJbIP6NYQpzgujMAyiKAxD23bsbHu/3TVjIXIdvaPpdPanE68+8oPNa1cWOTdwgv3rERBF1grAWmlZ4VX/7Z3l5twf73pz8h0vrduA/PB+37YC24Zvh34NYeAhIrkZBoKSBfAYtLVuiBkUB8CAN7uVPRYDVKFIB7aBhCRgk9Rs3hcjSTvPxHyCa/R2FKdp47cdWJaDKArCKPDDdGu3O23esWjvnv5aCv4Xn77t7EexIrKxkpFc9BcjgBQtB4oVfe2JaOVkyb9+w5qXsevV13zX8Rwr8iy/XkHk1xjgaSKxYOHNyl6ZCJqiq4hd0WQ+MYlSHBrAdaBqokfpAg1gzTjCFEVcXJltEtdKcYTmiFW/JV1ZsEg32C57IvDrQVvPfLd//jFoaWm9cf3t565gEoFDoSkSpoBKxO62rJvdr6+74hfDg/4la+56NKwWx5ByfdurlhB6FU7tbCKyD/6XIUCT+TpS3vqIJPINoEtkGDJfAT0GpoEcjZL5c/G9pghKiByNK8x7tL4a9I8Fy3Fg2y4Cvx7aTgqzDj/Nbuvo+XW0+b5Pbtx4kz8VEuypxA4D/h+vuGfXm+VLHrztd55fHbXtqGzXi2MIqpOkaGMAGIJd0bNADIFecIDgBKKa+Ld+WAre8ReOECXWlOjSkJQ0mBhskuJKIlHe1oTLJFUzNpQntH/Zvfr8pGgMEfl1BPUKAc6OAs/evekBb2xwxyXhwrPuOf74K90VK1gD1oEQYK0g+96ywq8+fsUdu96svG/Nnfd5KbeSCmqT8Ct5BF6VsampSPmgSdTIjyn344nQNTZ5xTRWPBkBPW41mbrBGHnEdYPUGewZpUxMwDM9oj+soBcD0iBLJl/EOAXCOC4SBKPGJsQt46IAUVBjf23HTQ1sWeOND+18X3Doe+5YudIKly37g5OUOgYCVkWRTc7V1Q8FK4dHooufuOs+L52qpfxKAX51ElHg8WEr6jBFT9x2TO0K+GICsThqFEkcqLYmghIQMq1Uk8oNJyO+mfpSkknvR94jKF4Sjd6VIihNgMpWk9yrEBFGCH0ySHy4qXRqcOtab3Js4OKjl9+xcu3a0/3ly1cZMLd1O59Mzc/91jujUrOvf2L1fb5jVVwCvF+bBEI/1pI6hUuWZRRjDi6m7imADTlh/T5B3Wq6OpBNbMQWkimIlHhhN+jf9RZMP8R08syR6iJV51g5CzbC2OLg1jYzxRknuANb1/qVyfz1xy2/4wzyD8hPSCAgshYvR3Tml1/IRY778w1rNka1yVE78itWUCsKZSumxW0jwZEx8NXgdEWsf9NESgzWKAEcTe43oIw3bVsWbBtwbPprqb+2GI+puHWLKmlVmciMEWICmJ6PyUIyjXkfh4ExEQ4v7gtZUVi3h3ZsiCrl4s+P+tgdudWLX1HYZwhYtQo2yf2FS4/+8sCeyYN3v7YpcJ3A9mtFxkpsEAnZnqR2BaEmANRtfXOY4tBkhAQYAdpxLLiOzQBMFOV5HsqVGiaLFeQny8gXSuxvqVxBtVaH7/usLcex1XMSKbpY4/I67ltxYUzGiUHHSrkZ+vgPPZ4S0xuN27ZTdmVib1AY3XMwCpUvY+XKUIoiCytW2LjhhujiHw/2Z3p6tjzz0O/by+N7rbBetIJ6SZmZnLqlxOKAN83NZuGGZkdSvkfqPAGdmgiCgAG0Wq0hCHykXBttLS462zLobM+iI5dGJu0qxE0UyiiWahgvlFGYrKBcqSMIQ6RTLlqyafY8HdRuGDaPD+m+Ayl0zvHCtzHCG0K8CL8n6QxKZy42jUUoI/Aiy3aiWYedPNmb6zt8/X2XDwErLHfFaTcQ9fu5X0dX7Ns10lkY2eu7tueStaNsfEEA1v9jKM/EAac8aoIonQBTKldRqVbRkrFx0OwuHL3wEBy7eDaOWDgD82f1YFp3Dm25DFxHiVB11GoeQ8D+4Ty27RjEC5t347mXd+KlLXuxfyjP+sq1ZhniGDyEQyVJVRdVirkpqiIdNyWGtPiWZtYKwa8p+1jmsm+2Y3m1YjA5vr8z3dJxBYBvLVsGh3qwzvnCtnTPUfNee+HJJ+dPDLwewS/ZZNMa1J+U9YIdTXmo24tJ7Oiz5V9d24Ln+yhMluHaIY48rB/nnno4zlx6GI46fBaj3qb400UIiStSAFMcA0MTeHrDNty/5kX8/snN2LN/AplMGm2tWdYOcYohAqXTpYVEDLM24XEnI6ic8mPqjz3xAKFfDR03a8045F07F2bf+Y6HHz6v7lKMddpt0dL8WGFBfnBnaFuh7Xlky04drNfNOeMwjXVT82pPEsWTOBgZK6Izl8JFZy/CJz5wHE494WCDuv1AhAekwpcGQKJb4h7OVMJuF5RoOzZm9nfhQ+edwD6DwxO455GNuH31Ojz74g64bgod7a0sD0DBWzkFRukkh8LYH0iYRhIfYt5SfwiHlHGOJjPEOdt2ba88HlaL4wv2te9YCmANBTEQ+OH5Y0NDEY9qejZhawqhow2SNzz1XTqq+CEtlfF8Ea1p4LIPHo3/9dGTseiQGWpCdY/yGmTVCBvcaWy9qYXE9KDwMDRdREgkBNG56X1d+MzH3oPLP3I67nnoz/iXnz+Mpze+jpbWVrS0pOH7gdm4ikvphKQr66SFIZzM5DMxA7GwX6UwbNW6pp+vEFAt1ZeOD+6yLIR2FNSNDhTVMWBrpqVErgH+KdARRXBdG9VqHcVSCe9792G47jNn4JhFc9hlz+fxGdu24ZCN+VfolmZI4ePn1hTdIPtxXQcXvu9EXHDuCbh91Vp8+yf34s1do+ju6UTIzEfda4tDEEnsUIJGN0+VscqMFWpDev2xwUJcUC0OW7XK5FJ2fvn3izMKtfKrr/35sS6vPBqFtaIVhp50BblnqjqMdYBMleimmRlWiOHoOhbGJibR353Bt79wFj76/uPZ+bpHPM5Nzv+fB8GTxA4RBfkRw6N5fP17v8Ztd61j3JBOp1g2jwNfRlLFrJqEsvXfDORGOJvrBPIJyKQPvXIU+jWrf8HxE7MPOX6RHbi5Q2qVapdXLdDNVkgx/QQ5GVSu2DL2OmP/SwbNOFq44xRhcHgcp79zDtbecSUDvheEqHkhLLLTpSfZRFskzyfvaXburdpQ97JwPre8qvUAfb2duOWfP4M7f/ZZJhqLkyU4rqNRvmnjG8Boglx+KfbllQFDBG3bFgUy/Vqpq1wcP8QOrWCe7/kU52GqXwIzdrzk87GHqzzgJocMijGqjkKMjU/gmk+djPv+/TLMm9XDJkyD5NfRACkj75I4n7yn2bm3asP8cMCSyCNioHFd/IFT8Me7V2DRof0oThaZQ8dhKf0gE7jxeRlYEUDW4ktKaqj/ePo/8OoU2Jxnh7Wwz6tTUsXnOdyEx6hjXjklGt1xwjchScqWHKjJyQJ+/PX34TtfOg9BCNTq5BXySR0QPpCewtu9V/JfdIDrjecZp9oWylUfiw6bg4f+82uYOa0VtWrVdPT1WJCKguo6WCdL0/tWEVZOIVHg1xD4Xp8dRWFLwKJ3AZdT0h42zC6tAkE4MGwyUs4pj49zEIUESsUC/uM7H8IVF53MqMsPIqGbhILTQ5SRTtb6bzClKInBzAEnnlPnNM+14TNVX/w5Cl8UKx5mz+zFP1z7UVRKJUZMsm9+u/bsFGJIDiUZ7FNzYLaQTzBvsYMwtIzEipp0nCmSCRFTGcVcIk0vwm8Y+ChO5vEf312OC885FpUaRVFlhDBBfVEzqkymXkxiIAOF+U7J57S2D8w11pQcQX4IiaTzzzwBSw6fiVKpwpAQk7s2TglMjUD0MejSw/gaE4lls2KkhHIxwjta9J7nAqYQ3MzOjzA+MYF/+fr5DPjlGtn0VE+TIFaNEOl4SyZo+PCJkgI1PsI7PuBHAYt13XBd+g7tbVmccPRB8KoVZixIRRrTghkZMCICemRUk2FShOngZn5ATM7xhTixzqSkkv8qC6X9pUGlXAuDQ2P4yqdOwRUXncKBb0RO48PwYyLzmn5O9km/mXPm2BQ8aeB6GcMnRASkbERWzYzdy8YP0Lf2d+b0LgqiabkJGQPivwnpJng5QJKec0M36iFbIiC+VQRvRR9c88dZMK1JjYIopjM+nsd7T1yA71z9t4yFGdBsNda/2LmKKLzAlKMDzw8wNjaBvfsGMTAwhJGxCeTzk2yi2WwG03o6Mb1/GubNnYkZ06ch15pGEFB1nt9gzSmIHCBYS25AuULpV030GpShpzGSIBbcoSavd27mm10SqApjlinbmMmkPG/u0RkxDqIA20KtVkd3m4Obvn0xgzoBjBwc0aQ5jrc4LCbjeQCQet+7bxjPrH8e655+Di9s2oJde4dRKFZQ96nANG6QLJhsxkV/bwcWLZyPpScdg/ecdhKOPGIhUimbRUqZKNTpNUFTup9L4y6Va9iybScFrlRsSTG+ZvUovdBgtAjpoYAtidqcs8sLVmPgywa5TRu9hVjih2NFGM3n8aPvXYR5s3oxWfaZ/ayz8ts6ogg+o3oLO3buw2/vfRS/vfdxbNm+D37owM22IZPtQLZrGlpZUVRMBOQ8ktk7MFHFjrWb8dBjG/HPP70TZ5x6LP7+0g/h3aecwAiCEjqOCPYlx6UsHAZXG69t3Y4Nz29BtrVFEZ3yhZiLkwhXiNiAIlCL8gqyuMAoujTYT6QqzNNxoZTkNSnLqRoijo3QpMYnCjj31MPwsb/7G6F0dUX1dmEfMoKm7NavVz+Am2+/G9t3DCOd60bbtAVw3DR5F0KJ6nV1Yrx2CNeJ4KZzaG3vZiZ1vVbG3Q9uwP2Prsf5Z52Ia796JY5acjBKZY+Zm6YMkrRtMROaAqM33X43RkZL6OjrJmMFtuvAp6yb5zFfxqWEEHE5yTqpAQwRZY5SFSUk8lYuM0CFCJJGFBcdmpDTpQ4LD/PEBCm9lB3gW1edz57x/EhMrgHEDZiXjYYUCo6AV7fuwI3/+G946PcbkGnrRc+sQwHLZYAPSZmo6oQ4TyvbkSKUmcFk1VkOUlkHXTNyrIzm7gf+jLVPvoB/+u5V+OQl56JcocwYJ5a4rITrLSpUv/WO3+BXdz2GXOdMNkav7sGrFNE7sxsd0/pRKVUxunsIgRcg09mKSISyTS6IRZMhtvTaJ64DmgGLTtqG82WEHiii6FAQawKf/MCxOHrxfExWhNyXCFWaSgs5KOqQwA8QRBb+8OSf8ZVrf4A3dhfQPfMQWHYKERxYJGqYHorFjSAnzSsX1KcYk0oFbUQhq9tk4ezumfNRnJzA33/+H/Da1jfxuSs/imm9napJ+lAoes++Idx6+yr82y2/Q6q1F046jWqxgt7ZPTj/y5dh7mlLYPXmUKvWMfTKHjz5f36HrQ9uQLarPS6LT9CcyicYuiMmRpdF6lQdfKyQWdWwAprGXuJRzwtZ4OrqT7+XUXAQUDLc0tSGVsevI1f8JOCHIfDQ40/i81/5R0zW0uiduQBB5DDKJyBKiyFphegOUPJ8LCGpd4eJCT8MkMl1IpXJ4vs/ugv3PvBHvO/spViy+FC0t7VhPF/AK69sxaOPP4PXtu5DS/dMuJkchekx/eDpuOLX18Gb1YXdGIfvj8PKWmg9YQ7Ovf1qZK67GS/dtAaZ7naxEEToU4kADSN8bJrusJN+gPqeIFldtgmrY2ysgAvOXMxiJ4VyoNKCrAMzRG48y4FPNrSFtU9vxOev+T7KQSs6eqYhhEN1NCr5H4sa0/nTK+LMcTcezPqhzGtIctxC5/T52L53Aj/8yWrAjVjCnqw2+IDd2oH2vvmISPRFFKqO8MEffwb5WW3YPbkTKTelNNBYMA7XdXHMjRdhYMM2jL+4D25bi1LOSlfK3LLupGm+jMvS0yLkwFbYCE9TwYuSDrHY5/hgDFPHp5dTVo3Yl8fWDSc5eWjXaIzb3tiNa677IaN8Aj5RPhW3EvBjM7iRgwwKakCAdILMcxwKvCqQEN/a3gurvZuFTYgTMzaVsJDIIuuNEOaiWijisFMXI3fMIXijtAeO7WohGp7eq9c9ONkUZl3wTow8uwpue0ti7oZXpYWtBHRDoQNURF6LASneaVLvQvGRJYf04d0nLkK5TpmshMc7hfhnwA9DFCs1fOefbsbruyYwbeb8GPgKuwLYuqt9IKoX1zSLW0OaHBelOFM86Ej9UEWzCPsz2rIpbGIzjzv0PPQcOQeTUR1+PQBSmhjWmg9rdaQWTIOTJYuIJ5jiwELCjGe0YNa9Mh0Qx1TjNVEx4cXKhUWzbaBULOK8ZSchk05htMDNuqSoNxCi7GxaRWfjN797DPc9+ix6+gn4NGmZiE+shGGnZFl43KgMB0gHUY5Nmc8GsmLbnaic1QWxajoSMxQ8NAuN+Tj5Ir0wFaFm+bxyoiFmJpytIISnw07VTmmAFwMS9QXaIUIRseIVET2yHoxbBYVbPNaSdkOcfdpRAh7R2w83RBb27R/Gz39xD9It3YCd4pookWWLKV4ixCCrJkiK2dzoTgyMOLRe81AulpFOu0i5DkpVDra2zjbBmVK3xNFdEk8+QgTMymhSJSLGRxUeDQXFKjoUl3SqQJxijFB4wqrSS2CReaQapcliJFio1qqYN7MTxx5xkBA/POBjmp8SI9pYw4gp2HsfeAKvvT6A7unzmTxmg2KkobnvdARGsCURb4m/J8WCzrjUFnnlxUIRfX0duPTys7H45CVItbdgYNcQ1j34LNbdvx6pbBY2CzlIbhMUiwgBQwDBxIxiMngIDmIIEsQbR64TBCWJVY80xH6ALvdjRWOYniy/C1TKZRx10mK051owWvCZSErK3KaHZWF4bBx33/cEUtkOphQtHukzAEyTYhyRDNbICWr1+E27kXfTklLbRqlQxJIj5+OGf78aLXOmYQQRPIQ47KiDceT5J2HxOU/itqtv5gxMYQrNfKR5MQ6g+qQmxV8MAeRIiriUMu/ZFCTCpDJU65qMBQ/CDxApilhNaw9oSKR4jVfDsUvms3NEGcxeVws/xECMoB3XJ2SybXx+M17ZshutHTNUiDnSAoECzNKUbkACx5WO7iSS9HsteLUaeqe14Ru3XoPC9E5srgzDFfkJFkqOgOPefwqGJ0bwm6/eidbuLsOQkBzghyGcsImHLxAQyDpRI10puUGUMJIBIEASQ9UmAczFT8OHpc1ItmkfqndHiCMXzdOQIgEfK2s9cyZ/B1GEp9e/iCqJLREQC5N9yjJB7XvDmBjQG9f86lk7XmMElPIFnPvJMxFN78aO0jDjiNCymL9EAKHvA9VRLL7wZPQf3odaqaykgGyH64Amn0D76JV50gxWdKwti9KsWG7KinB0vHBN6ADd8ohijFLH2bSN+XP64Guc1UAYTb5PFkt4ftMWOOlsbK9Do2UtvKxyPabGEkPiYoj7LVOoBuaZB8ikbcw7eTEGoioTE3Vt7bICApmk2RSmHzUXQ5v3A7kWdQ9xCVE/efmwiQCmEkFiZaWmeLW71BxkkVsMU+EJcz8tNkXjJkzTz/M9dLSl0dfbhZonG59SCijxTubf0PAYduweQiYTh3fpkHa7KWEbkRGLN66LiIK5GEsiSLoTAVzXQtiWRtnyyNGNS9P1XkSBrtVCXBlo4yGThCwc4l7iSGtqESR1gGbja5Yti6ZypSIqCvVoKHUul9OwLqUI0OMvIvgVeB46OjNob2tlkU8trtZohgrnRiZthofHMFEowU2TnJVWTySd6zjdqZmPmmpjv0mEUNigwhIsFis1pwKqgEoO9YCh0Fc0p1rkw4lC1AMSnyZyOb1xKmd1odJBU7qLI4fBSOkA83luBcm1xRzBRiBaRhaM9c9xE+T0aTJcF0OcK7j04c4ZJT0oWZ3JpBhlqKemqPiQLROwxiYKqNdpzZSsm5SDFX/lqJVsiGfJKD4MMTY6gYwT4YhDZ2DRQX2wEWB8dIJxQWN5I2+M1gGQ6PHCCJ76K75HETxaeUMFvGosIg0rxBtDDuWalfyn7zx5JH/z3LC52E9fvsUKjRNl/pHBAWrBNZUlxvs86DY1Y9XARyblcKpji/YaENrgBUjsT06W4YvkhYy2WgnxkpRlzI63KOZSh4MI3/3qRfjA370b3bOnwY8i7NmxH7+48zHcftuDSGdbhC1vjooAbDPAh3F5ibqD+zyeJkak1caom815ajM0KYIatlaQ5rwmJGIjy5KeMAFdUL4KBUglrFmj7GlKnjRuQZMEmo4GU+pyfaOKvywlb5oedJkyVC4C3Hnb13DKKUdjG4DRiCO/9bA5+NqKT2HukQtw41U/Q7a1TQsn8J59UtYaAszeeGSQrvFctIzm8vGTzmBKmBFpEwQQFzixCGpahZHICSQaoLmJFR0S8PpSfhUOoCU2YrkOk5OaSdWw+t5Mxcn7qHohXvys6RcYboBGLTy7lh/L49s3fhrHnHI0/lAuIkWL78REi2EN+8MIZ19wOp7buBn33PIoOqf1iNIU3hgLOIQhE0MNRCxkJV1rtq0J4wCJgKAZB3BfSHGPRu0K6MJiMzEvRZD0A6QiVnvjCKQwzAogkTNiWygUy6zOn0IQqlogafcmCp1ofD09nUinHIQsbqJtjhRpD4vG5AK4WrWGmTO6cNpF78GmoM7kNAG0FoWoEVWTiEGEwaCGpRecipYWB4En1zNzO5Y4gOuAxk+ddID4zqk4SRiSA6Tc5/qAf2J/gMSQit3qNaNJutSWfKtQBK+M47Kfi57YD4i9Ui44KKhVLJZRrtbgplPMtNOIYcqDFHZfbw9yrRlUPB+uiAFHcmxaxFmN1yIEVDH3yDkIO9uRrxT4dbaVmNlp3asj29eJzr42TIzUkMpkFJcRAmiOXBeY8pj1w/wDbnIaNC6qRGjsBGxbiSDNRGYIspmTGVtgsbnMzE+5zk4jM309tQpFKMAzbtAZkqW6WcPEAROFIkbH8pg9px3VKnm1DYK1AfUkx6lgataMaXj19UGkUmme3LDkePkX6SbJ7QWiwKe6F5QQoeIHsaVj2nkkH1FhVBiwJEsUpZUnSxaPRSFjtnldk0MgIBYjcdjggDpAF1GmOaF9aZKh0MxEiiwY++nE61ylOOBKmq5TzpeSMRRSTqdEEe8UwNcFC7FpV2cbjlp8KLxa1ai4sKTpa4yan6NrNLkqIlSjANUwaPwbhqjRd5bditfuSn+HOICJmynEkPyYZYbSRRAAFuGGxpAERxDvt0mwLl5sESNDnVOlD7HYUfEYbYExi04KG5koMKh7rGIsRVJE7n2U/CRPsGwTsPRvjgFFYgz5H8WIZ0CTv4UBQP5PBSFqQciA3exTCUJUSDTpZZRC1sTAj6ZERC0IhBKOvXMesAM8uiYArst/5QfIcLS2sEXZ+oZYlYvbVQ9MBRsZMbV9V2KJalxsym1XKhNUMk0C2LBxze80qGo1wNKTjsOc2X0YHq8ik8mavoLOqsJDJaetMJ7HRK2EmrBmkruUSDt5ZCyParHMSlpYA7aFoOqhMDyB7Lx+eKwOiMINJsuSDiiW66iM5PmWCHLMto3qSB4pjwq1RL2RzqRsRX3ExhWMFuCSN87KH+N5mznZxJ4T4rClzKfsj7KGpHMWxueZD0DufCbNgmrFasjK/OJ6GCmy9OyhzAbxBPbcOdNw/llLUZ0s8BWGYWwNqXUI8jdtNZDNYO+rO7Dtpa0sYFb2PC52gvhTo4XeUYjXnn0Z5eE87BRPNRLSQy/A7jXPwafKB8/nFC/0QT0IWRk6cdDA7kFUX94BK5PhOpBESiaN0p+3oTxSQGjbbNEep3YenmZ/gxDFUgXWxm1AoKUztcUcuidkRAiUDhAiQQXkxHczrsCBQ1TQks3gtW27sP2NPWhpSfFF0kb4QVtJIgfBwsNUxBviEx/5ALp72uDV6+JeyX2iFklbjU4c4NdDPPi925H3PNQdG1XPYyKjFkrgR9i8dQdevP1+EWmVKiREqqMd++76IwbWvwKvo5VVuJE3LuV2zQ+wq1LF0K8ehb2/CGQzyh2yW7IIdk4g/8vHUWlJM6RJJFD8h2JS+cCH98xLcJ/eBuRyInqb3CtJT8Jo1C++cyWc8AO4FSQDU/EyJBodJVZKE0Wse2oDcq3cEYmBLu/UYuAS/5aFSqWORe+Yi0suPBul8TFexqgbAJrxTF9potnODrz++Au453Pfw77hUUyQWLKBiSjCXq+Ojc+/grVf/RFKb47CbW3jZe1SrLkugirwxtX/hr1PvoARC5iwLPbsfs/Dlv3D2POz1bDv3cDKVNTKeIINWU8dHfDvfBrlWx9AoVpFERFKUYii7yNfmET98T/DvekR2GEWcEj0NfeEdYpXCBHByrg6WgvASYsgjhSYET7LTeHBR/6Iyy69QOxwpffU9CvHNvMjPHzpcx9jVWg7946iNZcTJmDSzuYjIFs629OLbfeux77ntmDGGcehdcEsRs3jm9/E6LoXEOYDpLum8XAvOYjSlA0tOLk2hCMFDH3xX2GdvBDR4gWIMin4+0Zgb9iKljfG4XT1Azb5DhRxklRMxQIunNZuWHc8Df+ZV+EdNR9RdxswWYG9ZTfclwdg221Aa5sooZTbL8l/NBUsXQLVPl1zREJG80Dj9KR0GoQYESxDjklLexue/tMLePW13ViwYA5KZfKMp8Z+PAiLbUXQ29OBf/7O1bjw49cgDLJsW+CwoaxQWBasKtpBS28/asOT2H7bo4Ati3EdpNo74XblACppFCsw5Yx5ujSC3dYBy8sgWrMV0e9fZuZ0Cg5qUQplNweMVwHbh5XJojXXwsLeFDek0hVmKnZPR2pHAdGW5xBZZBkS7NKw2qbBcjIMkFTHKiNdeum8lEpsOqzuSEZb+YJV7ogJJRtv06tt0SKDUyrTESGVSiE/Oozf3vMgvnndlShMUmki7d+TwHuiqpEmQ5MbG6/gPacfi5XXfgbXXvcTdPb3ixXmzVmHcRlVkeU64Oba41ABW4LDKYkDP06Ex7ldB2xDXzcL9ExH2rFQrdTgV2s46ODZOPaIgzF7Zh8jos1b92DDph2s0q+9sx0B5TxYhbbFRJTV1iXEs9j5kSVaaK2CKCDWrTnNBJc58zgRFRMrN0OFpJaKuCFyl4AMK0tva8d//eYBXHn5x5BOZ1gKUMVB1HNaE9pf2qtheKSKL3z2QoyN5fGDH/wCndP7pE8ocpFGYEJQWJzcUDY7A7xWQa0xf6Q9S2WHFIvKTxQwd1YPVn7lYpx/zt+gp6eD0MeOihfh+Re34sYfrsIjv38e7d1dPIsWyT3ZOUL4Ifa0kKWUImSjgN8sMqo7ZPShkkjdE1YrZKTyNXaCiq0VGhTtqbBz+y7c9Zv70dnpqli/UsaJ5IyupOVgRkZrWHndZfjGNz6N/MgoW/zguHq+WCcjAUyy5WnLYEZ1JLPj8DNvPxESEH1RFV9+aBwnHnso/vTg93HpR85GHa3YMVDD6/uq7DM47mPJEYfj3l99E1/87N9hcpz7BpKTwGpX5SeW+Q1r0BIrI+WAeEwtRoLyhFVCXqXk4ioD9l3Yxsmi2VSuAzf9/JcYGppEOsVN0qahCd3AUZFu7ikODtfwza9eittuuhYZF8iPTvD93qQFoNUncYQmFmwn+ctwx/nia/JfxgeGcfqyI3HfL7+Jjp4+bN1TQY0ydFSZIPaYo7kPjVYwMFTHt7/5Cbz/vBMxOZFXWxbw5oVxoIwEbZpK4MeISI4wFs9cB4iW9ViQubu42vVDE1PMYicuyOWwY9tO3HzLr9DZmWJ51cbQRKNJqjtoFoA9A1VcdOGZWPvgz3D2e45j3EBRV7YbIq05UOZYTACJqcYCR2w74KZ4pVt+ZAwOAnx7xcfxyG++AzvbhYHhKsvsqZ2/tI37SDySg5UvBPjfV30UnZ1ZtrZMSj2lRPXfggvMNcCmuJE7zPDNoOQ1myK0TbZ11+x+I6elearUBDkl2e4e/PtNd+DFTW8gl8syXRD7cZpnrDcrJx3xJB4BbM++CmbOmoe77/w+7vrFCpx03CEo5PMojE4wL5rGzCnVYRRJypxtYWlZxnlqs1gqIz84ysr+rrj0bKx/5Ae49kuXYP94iPF8VRUTy/HF3MXPUdvliocF82fh1JOWoFosclFk2PKmba8xXVN/QIkiRky6EtbMUH2FTAx0+aDKIRrUnEpnMDlWwHXXfw//dedNyhQzj7j6ofGI+EBcGxOFKgpFG+eddxrOPWsZ1q57Fqvufhzr/vQydu4dQURl4iR3qbCLxAKLmLESPRUnau1oxfFL5uFvz3oXLrrgdBx+yGyMlYGte6uco1i8x3RcTK0hr3NVvvgdC3D/A89otzeUOMd+h0H/Ujzxq+yaStTHfMxXSaqEvPDDNaGhy27+ihTdvuBc0N7di3VrnsJPfnYrvnL15RgdLSMlYjLaiN4q/csOrvAi7N1fYaLg1GUn4uwzT8ToaBGbX92OF17aim3b92L/8DjGJ4pMDNIGfNN6OjB3Vh+OWLQAxx69EIcdMg/ZlIWREgc8y2UIOX6gMai5U+Q3jFgJDl+kkpDi+u41ouG4+jnOjinkGtwhM2M2ecKitFoqOxn7kWPRsK1jNB4AX+nY0tOHH/zTz3D0UUtw+mknI58vs7BFnP890MT5QW0yERFG2D9YYSdasq047oSjWVKe7dQviqfpC9tFVzxLKcrJMrBvzEOt7jNFToDXVg6oPg6MB14RQfsdUcYw9tO19b/8RCwVEkhKzp0Xe8nrKiMmMSbL0+OqBXktXpVoRgwkH9B52jPfSrXgqqu+jlWrbsdBBy1ApVxRC6Pf7hFp3x3iz4j2BK1jf4UvZ+WLRPhHDo8HBPnU+DbGFkvem+Ns3seU46DV8pUq4zxaRiMNHGNHIMUscQJeXtDLJnm4prG0kY2XSR6lNfXYf1L5xopZ07JcZIlq40xrG4ZG8rji8i9gaHgE6UyG+QeNltHb/ERiBGzjPYctrCBdoYc9aKIstMCu0VInrhv+6j4lJdNq+S1vYP2zLyLdkuNBvgaTU/+uebhS9EgrS4mSRGSULeKkjETC1GwwQxM2t7n4QOgHynUFIdo6e7B16w5c9qnPYmR0jCVeWNmfpEYTr8bRkCRLTFK3WvjJhLNnGnDmdU2X6f2b+QveB5mhhVIVt9x2JyYmyszQkDJdHklHt5ndY8h9aa7qt4RWZAe0RboqRRfutkEPfNRx9bQOOZN2LKG42nr6sOnFV/HpS6/Arj17mddMCRHjqSmAIA+DCwwFZgJd3W/Sg/quH0mvPHmNrhARVbwQN918Bx55eB1au6aJfUFij1aOxVhpj6kOXVloC9kpomChQmHIYbHDuFr5pmx0facs6Y0qLtG5RuvOokhiiLbefrz88jZ84iOfwsbnXkCuLceqI6TTkxQzkWj7rcWD6v1tPWciUq0uUOsM9PNkSNC2aqP5Mn74w3/FLbfciWzndKYm2duSZKWGIFEdceZ70rQNDdVKGBXcl6Wf9E4yOJYzbDshaMdWApwmWWOgqiR5AhGy98awgERChFx3H3YPjOLSj12GO+9chXS2lQ2E7cmpIRiKpPV9zZJ/JY1I0o+JxWAVTY8ZotTAhkZvwpSmLRNee30XvvH1G/CrO36Lls6ZPNTMYk98VU2SpiWMZdvNucE0I9mrvhDZVMdqpVK7bAe17Y6dmnCcNF3knjK72XwTHW+gyduFVK2nzjU8SkjWSWtbJ2qhi29ccx2+/tVvYHh0HJmW1nhfaCS5IA5VNFJsI6U3wFWcnZKLtLbl+q5SNcB/P/AYvvi5r2DdH59D67R5gE3pTQq6CStOdpaURIoLTIAbLz7RNwQJPdp7hXaAmehsm7udXTnmgpvX79n61LvKE3uoCNJmBVFKc2to5prIwG/yHvmvfDrWKyHKI4OYf8g8fP6qL+Csc85iEUraMrPZ9mLJ/Jg8N7Wsja8f6D5pr3uhhS3b3sAv77gTD97/GCK3HS3tPQgj2qtCAl+Ys0KUaFBpPr4GT0+9gY+9+ssrjVCezu5bcNyzg89//0TmB7hu6qmW9mknlMZ2hvQapobmFfa1/Q/kMiMFKU3JSHEnZSMrQraR65uJ3QNj+MpV1+DUZb/DpZd9Gie86wRkUi48j+9ZrQJkyTcnHQCo+vUwcSLeJIOblwT4nbv24sEHHsbdv7kXw4N5ZLunw3ZbEEaOBnwzwxUvj4orThSyNb8oOVJuv1Ay30PkVcN02wzLzbQ+Re0xBNi2c3821/0lnnmInQkD7iIcJCcmYxsm/4khSVc8YTEQu2db2xG1tGLd2j/hmWfW493LTsUHP/QhvPNdJ6C7s4PJSFqHQOJJ37L+Lz90k5UQ6qBcq2P79jew5vE1ePjBR7F7xwCcth7k+uYywNMmHSzhoocQhPI1Zqg5Wfx3vNyWI0Nu0yn2D2IlOIF466BvZ9q6rHS2/X66lW3Q0DMx/lQp07Ij09o9v1YcYXkCQ+Qp6jazUYlRaFhK7Lkor4l95Cj53drTT2+dw5rH1mLNmrU4YskinHHme3Hy0qVYcNACtLe38Xp+eu2ISpWaIObNNgYaOEC491ohL3r/MF5+6WWsW7sO69dvwNjwBOyWLrT2zaMieLZLC23QQeLGFPWaKNWmmHB6xV/Jbmbci/1h+ZQ6iaDQdjJWOtuxY+ER73jqjSdgWcuWrXDXrl3pH/PBf/3m6L5tNw5uf8p3UhlXvjkpjj1poSet84ZXVem8qZ/X4+Ca9WPbFiuorZYmgVoZue4OHH74Qhx97LE44ogjMP+gBZjW14ec2NWcQsW6upCKlbiLfA16Bcr4+AT27R3A69tex6ZNL2HzK5uxd+8gq/F3c11IZ9sYRzBXlOV0uaWjakEExGNpHL/GRYdGA6k1ezcyK2irIagW4BcH/dbuBe60+Udev+up67+FZStcd+1aHin2/frNuY7eL6eybe2BVxGrbWJvR+NmTbbGslEXhnEoNn7PAFfGtjZwm7Emi4ZbLloo6d3RzZTyc8+9gufWPwcqQO3s7MT0Gf2YPn0G+vr70N3dg7Z22sCPv4KEPpOTk5gsTGJkZATDQ8MYHBzC6Mg4amzbSRd2Szsy7dNhk6XHsrA0Di7rVZJER6nY2E3FxGQMKLYsRHidixcdQIo7lClMrzmsIayXIrI+Wzr68h09M29mj68lX0x7AfEx7/+X60cG3lg5uP1J33EzFE9urObSFYPsWMsKxQFBkzPUNRXQMt87oK/K4WXowjnyaLuYGm0CytcGSGTr7csxkPJ0UrBTGbjpLFw3IwJpFAyT+WSRy5XvsxScaY5pqjdCJc8lbSKdL4XZ6VXhV/MIJgf91t5D3J65R6zY86cVN4Je5rb6w2rdDb3Oyjrq6bYWD9VN+7Y9fVBlcjCynZRug5mdN1WO8qVtCQArWaq/+Iff11SMSYtDddXsxZ/6WPi28CxRr+VrVbWEMCfjV3Hpb/DTEaAD3xy//lud1elRFzsCCUT5frWAoDxK+3VZPQcd/+aso44/atMvt1eAlUxAqcWvyzdvtjY9dk0p5WYv751zJC+QCzx6c3RiAZ/oRci3ZHRM3aG/t106atIFkmGNSONbjZM5kiSVOkxk0M4q/EPfSYw46iMVqbzGvVftowNV954NtOthjsbwi+kCGlNWvmlsj5I7RW9XLSGsFaKoXg7bpx9udfTOuXzTLz9RwvLNCl/K5l+9ejV7x+Gmh65Z05LruLH/oHe5gVfxEbFt1rmNrnpM/k0gIbngQvkOYsLKRIOWANS3ctFsavWGVk10CMVJMpy/TFmeox0TpfOUdFnj8gDOTDFAm69gjMfClKvGCQphcryKOUV7oQ96BWRQzSMsj/u5/kVuW+/sG9944po1XPSsVkuQGmTIsmUrHLKKFr33hl+PDWy7eGTHs56Tbk3RxNmGekqMNNvytVH2a2ZUE1lqqWdi8cQT5tLEVGZlQkTIpdE6devXm55XCJX1rMkKZm7DN6xoEQ6cQRhSqGqGCJP5tJiwXubAL4162Z6DU92zF//XwMbvXkJWD9aulK+oaooAfm7FCuv4+wecYkf/PWMDW983umuj56QyKVr8wChMUKKUzdJDbFBSzYCuzNRm5416jwbgxTlWCYzGl8zFtrsuyxP3qX6kitOvab+NuUwxbgZ9LqbprRghUX6tgKg8wYDfNesdD8w+YfkHN958XwDc0PB++Sk0Gx/h8cdf4Rbbe3+RH955yfCOZ5knZLstNttQlbE/t50VImKbpxG4yclogG28VzvfcG+sNDkRN+OEJr9VpDIe71txiTEm7W9y0TUPsNHbkSpkaiKs5sOoVkFr/+F218xDfz3zuA99cuPN76S3jNLzDbJuKtNCIYG+HL7sayuL4/uuH9n9IuqlUd9OtTi2m7IYEljJHld0skjVtGx0Sk0G9KwEpyQmKu+ZSsRoz8eWimbVJO9jsxIv0hF98rHqtaXN+pI/Y1dYAZ5e7e5XSOZHUbUQWE7WbZ9xONr7Fty4d/2NK3gjzYF/AASI6ytWWPT61SWnX3tWqTj64/zQm+8oDG1F4Fd9x83alpu2ORKII3RE6ABObNn1VuxtSR6Kn+X+gw7URkqWzl1Dv1NxRBKZiqtE/wlTlHcqYjr0/pfAQ8gcrHIY1Yu0QMzNds1F27T5r7X1zP3ijnX/+1FghS3NzakB/HYO4TQsXrairR7kv1yaGPx8aXRPb2l8N5la9Gqk0LJTtu2kRC2h3Vx58pkZ3UcK3E2Un3pOPquVmAikyS3TlDjSwgfNxY3eZoK7lH5olPNySx96LW3o16PIr5CXaMPJ2Nm2frR0zRjNdc/+acf8I36wefWHixJmBwLt20MAQ8JyZT4d+94Vs/Kl8csqhcGPVydHDqtOjqBeHkdQL/NV92Z1V3MEGMrO0q41A3yT+wxgTSGemuiAtwf8pNhhtj13QthWyGmkMh1IU1wp17Mt29n/n+3T59265b//fl8SVv9zCJD3L19uy8bPOefHmTeKO0+plsbOrZcnl9ar+YV+rdRDcjEI6oxVze3rpPiIWTwJFMURzURNUyvpAOKmiR5Q57Vrcagk0Y/weEnfURrRcbNjbqZta6qlg3IoDy088v1PPvzThTUN8E2I738OAeKILCy7wcHalWq7CJrAcWd9a2axMHZQzSvODYNaf+AHrXzDBDps+b9ImLCdQniNvLa0SL/GvWCh45XPmNy9UDvPvurXk9d4m43t6NfNftimBRbKtpMectzc7q6uOW8+97sLBwznjdn3N1Dh6tsGvDz+LwTRNEHkKCGqAAAAAElFTkSuQmCC'>");
            b.Append("<meta name=\"viewport\" content=\"width=device-width,initial-scale=1\">");
            b.Append("<title>Codex 用量看板</title><style>").Append(Style).Append("</style></head><body>");
            b.Append("<header class=\"masthead\"><div class=\"mast-top\"><div><div class=\"brand-kicker\">");
            b.Append("<span class=\"brand-mark\"></span>CCCKY  /  CODEX   3.1.7</div>");
            b.Append("<h1><span id='pageName'>实时监控</span> <span id=\"build\">构建 ").Append(BuildStamp()).Append("</span></h1></div>");
            b.Append("<div id=\"connection\" class=\"connection reconnecting\" role=\"status\" aria-live=\"polite\">");
            b.Append("<span class=\"connection-mark\" aria-hidden=\"true\"></span><span id=\"connectionText\">正在连接本机 HUD…</span></div></div>");
            b.Append("<div class=\"session-meta\"><div class=\"sub\" id=\"sub\">正在读取当前会话…</div>");
            b.Append("<div class=\"session-summary\" id=\"line\">正在读取本机用量记录</div></div></header>");
            b.Append(Insights.Html());
            b.Append("<main class=\"shell\"><section id=\"instrument\" class=\"live-instrument waiting\" aria-label=\"当前会话实时用量\">");
            b.Append("<div class=\"instrument-head\"><div class=\"eyebrow\">当前会话</div>");
            b.Append("<div id=\"activityState\" class=\"state-badge\" aria-live=\"polite\">等待数据</div></div>");
            b.Append("<div class=\"instrument-grid\"><div class=\"rate-panel\"><div class=\"metric-label\">平均生成速度</div>");
            b.Append("<div class=\"rate-value\" id=\"rate\">—<span class=\"unit\">tok/s</span></div>");
            b.Append("<div class=\"note\" id=\"rateNote\">等待会话数据</div></div>");
            b.Append("<div class=\"context-panel\"><div class=\"context-top\"><div class=\"metric-label\">上下文占用</div>");
            b.Append("<div class=\"context-value\" id=\"ctx\">—<span class=\"unit\">%</span></div></div>");
            b.Append("<div id=\"ctxTrack\" class=\"context-track\" role=\"progressbar\" aria-label=\"上下文占用\" aria-valuemin=\"0\" aria-valuemax=\"100\" aria-valuenow=\"0\">");
            b.Append("<div class=\"context-fill\" id=\"ctxFill\"></div></div><div class=\"context-note\" id=\"ctxNote\">—</div></div></div>");
            b.Append("<div class=\"metric-row\"><div class=\"metric\"><div class=\"metric-label\">首字延迟</div>");
            b.Append("<div class=\"metric-value\" id=\"ttft\">—</div><div class=\"metric-note\">有记录步骤的中位数</div></div>");
            b.Append("<div class=\"metric\"><div class=\"metric-label\">缓存命中</div><div class=\"metric-value\" id=\"cache\">—<span class=\"unit\">%</span></div>");
            b.Append("<div class=\"metric-note\" id=\"cacheNote\">等待会话数据</div></div>");
            b.Append("<div class=\"metric\"><div class=\"metric-label\">输入 / 输出 token</div><div class=\"metric-value\" id=\"tok\">—</div>");
            b.Append("<div class=\"metric-note\">本会话累计用量</div></div></div></section>");
            b.Append(@"<section class='section'><div class='section-head'><h2>今日用量 <span class='hint' id='day'>正在汇总本机记录…</span></h2></div>
              <div style='display:grid;grid-template-columns:repeat(auto-fit,minmax(148px,1fr));gap:16px;padding:16px 0'>
              <div>输入（含缓存）<div class='metric-value' id='din'>—</div></div>
              <div>缓存读取<div class='metric-value' id='dcache'>—</div></div>
              <div>输出<div class='metric-value' id='dout'>—</div></div>
              <div>有用量的会话<div class='metric-value' id='dcount'>—</div></div></div>
              <div class='hint'>本机日期 · 按用量记录统计，跨日会话仅计今日部分</div></section>
              <section class='section'><div class='section-head'><h2>解码速度趋势 <span class='hint' id='sample'></span></h2></div>
              <svg id='spark' viewBox='0 0 720 68' preserveAspectRatio='none' style='width:100%;height:72px'></svg></section>");
            b.Append("<section class=\"section\"><div class=\"section-head\"><h2>最近会话");
            b.Append(" <span class=\"hint\" id=\"sessionsHint\"></span></h2><button id=\"back\" class=\"mini\" type=\"button\">返回当前会话</button></div>");
            b.Append("<div class=\"table-wrap\"><table id=\"sessionsTable\"><thead><tr><th>会话 / 工作目录</th><th>模型</th>");
            b.Append("<th>步数</th><th>tok/s</th><th>缓存</th><th>上下文</th><th>输出</th><th>总 Token</th></tr></thead>");
            b.Append("<tbody id=\"sessions\"><tr><td colspan=\"8\" class=\"empty-cell\">正在读取历史会话…</td></tr></tbody></table></div><div id='pager' hidden><button id='prevPage' class='mini' type='button'>上一页</button><span id='pageCount' aria-live='polite'></span><button id='nextPage' class='mini' type='button'>下一页</button></div></section>");
            b.Append("<section class=\"section\"><div class=\"section-head\"><h2>按轮次</h2></div>");
            b.Append("<div class=\"table-wrap\"><table><thead><tr><th>轮次</th><th>步数</th><th>LLM</th><th>工具</th><th>TTFT</th>");
            b.Append("<th>tok/s</th><th>缓存</th><th>输出</th><th class=\"barcell\">相对速率</th></tr></thead>");
            b.Append("<tbody id=\"turns\"><tr><td colspan=\"9\" class=\"empty-cell\">等待当前会话数据</td></tr></tbody></table></div></section></main><script>");
            b.Append(Script);
            b.Append("function render(s){drawTrend(s.ok?s.raw.trend:[]);var instrument=$('instrument');if(!s.ok){var msg=s.message||'暂无会话数据';");
            b.Append("var switching=s.reason==='switching';instrument.className='live-instrument activity-rail '+(switching?'switching':'empty');");
            b.Append("$('activityState').textContent=s.summary?'索引模式':switching?'正在切换':'暂无当前会话';$('sub').textContent=(s.session&&s.session.title?s.session.title+' · ':'')+msg;");
            b.Append("$('line').textContent=s.summary||msg;$('rate').textContent='—';$('rateNote').textContent=msg;");
            b.Append("$('ttft').textContent='—';$('cache').textContent='—';$('cacheNote').textContent='—';$('ctx').textContent='—';$('ctxNote').textContent='—';$('ctxFill').style.width='0';");
            b.Append("$('ctxTrack').setAttribute('aria-valuenow','0');$('tok').textContent='—';$('turns').innerHTML='<tr><td colspan=\"9\" class=\"empty-cell\">'+esc(msg)+'</td></tr>';return}");
            b.Append("instrument.className='live-instrument activity-rail '+(s.raw.turnOpen?'active':(s.raw.stale?'idle':'recent'));");
            b.Append("$('activityState').textContent=s.display.state||'空闲';");
            b.Append("$('sub').innerHTML='<span id=\"stateDot\" class=\"'+(s.raw.turnOpen?'on':'')+'\"></span>'");
            b.Append("+'<span id=\"modelName\">'+esc(s.display.modelBadge)+'</span> · <strong id=\"sessionTitle\">'+esc(s.session.title===s.session.id?s.session.shortId:(s.session.title||s.session.shortId))+'</strong> · '+esc(s.session.shortId)");
            b.Append("+' · '+esc(s.display.state)");
            b.Append("+(s.raw.locked?' · <span id=\"lock\">已固定</span>':'')");
            b.Append("+(s.raw.turnOpen&&s.display.stepTimer?' · 本步 '+esc(s.display.stepTimer):'')");
            b.Append("+(s.raw.stale?' · <span id=\"stale\">会话空闲</span>':'');$('sub').title=s.session.cwd||'';$('line').textContent=s.display.line;");
            b.Append("$('rate').innerHTML=esc(s.display.rate)+'<span class=\"unit\">tok/s</span>';");
            b.Append("$('rateNote').textContent=(s.raw.effectiveTokensPerSecond?'含等待的有效速率 '+(Math.round(s.raw.effectiveTokensPerSecond*10)/10)+' tok/s · ':'')");
            b.Append("+(s.raw.turnOpen?s.display.state+'，本步已用 '+(s.display.stepTimer||'—'):s.display.state);");
            b.Append("$('ttft').textContent=s.display.ttft;$('cache').innerHTML=esc(s.display.cache)+'<span class=\"unit\">%</span>';");
            b.Append("$('cacheNote').textContent='缓存读 '+s.raw.cachedInputTokens.toLocaleString()+' / 计费输入 '+s.raw.inputTokens.toLocaleString();");
            b.Append("$('ctx').innerHTML=esc(s.display.context)+'<span class=\"unit\">%</span>';$('ctxNote').textContent=s.display.contextText;");
            b.Append("var cp=Math.max(0,Math.min(100,Number(s.raw.contextPercent)||0));$('ctxFill').style.width=cp+'%';");
            b.Append("$('ctxFill').style.background=cp>85?'var(--warn)':'linear-gradient(90deg,#6b92ff,#69e2d2)';$('ctxTrack').setAttribute('aria-valuenow',String(cp));");
            b.Append("$('tok').textContent=s.display.input+' / '+s.display.output+(s.raw.totalTokens==null?'':' · 共 '+s.raw.totalTokens.toLocaleString());");
            b.Append("var maxRate=1;for(var i=0;i<s.turns.length;i++){var v=s.turns[i].tokensPerSecond||0;if(v>maxRate)maxRate=v}");
            b.Append("var html='';for(var i=0;i<s.turns.length;i++){var t=s.turns[i];var w=((t.tokensPerSecond||0)/maxRate)*100;");
            b.Append("html+='<tr><td>#'+t.index+'</td><td>'+t.steps+'</td><td>'+dur(t.llmMs)+'</td><td>'");
            b.Append("+(t.toolMs>0?dur(t.toolMs):'—')+'</td><td>'+dur(t.ttftAvgMs)+'</td><td>'");
            b.Append("+(t.tokensPerSecond?Math.round(t.tokensPerSecond*10)/10:'—')+'</td><td>'");
            b.Append("+(t.cacheHitPercent==null?'—':t.cacheHitPercent+'%')+'</td><td>'+t.outputTokens.toLocaleString()+'</td>'");
            b.Append("+'<td class=\"barcell\"><div class=\"track\"><div class=\"fill\" style=\"width:'+w+'%\"></div></div></td></tr>'}");
            b.Append("$('turns').innerHTML=html||'<tr><td colspan=\"9\" class=\"empty-cell\">当前会话暂无轮次数据</td></tr>'}");
            b.Append("function ago(ms){if(ms==null)return '\\u2014';var s=ms/1000;if(s<60)return Math.round(s)+'s';" +
                "if(s<3600)return Math.round(s/60)+'m';if(s<86400)return Math.round(s/3600)+'h';return Math.round(s/86400)+'d'}");
            b.Append(@"function drawTrend(v){
                var a=v||[],n=a.length,max=Math.max.apply(null,[1].concat(a));
                $('sample').textContent=n?'最近 '+n+' 个有效步骤 · 最新 '+a[n-1]+' tok/s · 峰值 '+Math.max.apply(null,a):'暂无有效步骤';
                var pts=a.map(function(x,i){return (4+712*i/Math.max(1,n-1))+','+(64-60*x/max)}).join(' ');
                $('spark').innerHTML=n>1?`<polyline fill='none' stroke='#57ba9f' stroke-width='2.5' points='${pts}'/>`:'';
            }
            function daily(){if(document.hidden||document.body.classList.contains('reports')){setTimeout(daily,30000);return}fetch('/api/today').then(function(r){return r.json()}).then(function(d){
              $('day').textContent=d.date+(d.errors?' · 部分文件未能统计':'');
              ['din','dcache','dout','dcount'].forEach(function(k){$(k).textContent=d[k].toLocaleString()})
            }).catch(function(){$('day').textContent='暂时无法更新'}).then(function(){setTimeout(daily,30000)})}daily();");
            b.Append("var pageNo=1,listRequest=0,detailRequest=0;function loadSessions(target){var ticket=++listRequest;fetch('/api/sessions?page='+(target||pageNo)).then(function(r){return r.json()}).then(function(d){");
            b.Append("if(ticket!==listRequest)return;pageNo=d.page||1;$('pager').hidden=!(d.pages>1);$('prevPage').disabled=pageNo<=1;$('nextPage').disabled=pageNo>=d.pages;$('pageCount').textContent=pageNo+' / '+(d.pages||1);if(target)$('sessionsTable').scrollIntoView({block:'start'});if(!d.ok||!d.rows||!d.rows.length){$('sessions').innerHTML='<tr><td colspan=\"8\" class=\"empty-cell\">还没有历史会话</td></tr>';return}");
            b.Append("var h='';");
            b.Append("function attr(v){return esc(v).replace(/\"/g,'&quot;')}");
            b.Append("function metric(label,v){return '<td data-label=\"'+label+'\">'+esc(v)+'</td>'}");
            b.Append("function num(n){return n==null?'—':Number(n).toLocaleString('en-US')}");
            b.Append("for(var i=0;i<d.rows.length;i++){var r=d.rows[i];var title=r.title&&r.title!==r.id?r.title:r.id.slice(0,8);");
            b.Append("h+='<tr class=\"row'+(r.current?' cur':'')+'\" data-id=\"'+attr(r.id)+'\" tabindex=\"0\"><td><strong>'+esc(title)+'</strong>';");
            b.Append("h+='<small>'+esc(r.phase||'—')+' · '+esc(ago(r.ageMs))+'</small><small class=\"cwd\" title=\"'+attr(r.cwd||'')+'\">'+esc(r.cwd||'—')+'</small></td>';");
            b.Append("if(!r.ok){h+='<td colspan=\"7\" class=\"empty-cell\">读取失败</td></tr>';continue}");
            b.Append("h+=metric('模型',(r.model||'—')+(r.effort?' · '+r.effort:''))+metric('步数',r.steps);");
            b.Append("h+=metric('tok/s',r.tokensPerSecond==null?'—':Math.round(r.tokensPerSecond*10)/10);");
            b.Append("h+=metric('缓存',r.cacheHitPercent==null?'—':r.cacheHitPercent+'%')+metric('上下文',r.contextPercent==null?'—':r.contextPercent+'%');");
            b.Append("h+=metric('输出',num(r.outputTokens))+'<td data-label=\"总 Token\" title=\"输入 '+num(r.inputTokens)+' · 输出 '+num(r.outputTokens)+'\">'+num(r.totalTokens)+'</td></tr>'}");
            b.Append("$('sessions').innerHTML=h;var rows=document.querySelectorAll('#sessions tr.row');");
            b.Append("for(var i=0;i<rows.length;i++){(function(el){el.onclick=function(){showSession(el.getAttribute('data-id'))};");
            b.Append("el.onkeydown=function(e){if(e.key==='Enter'||e.key===' '){e.preventDefault();showSession(el.getAttribute('data-id'))}}})(rows[i])}");
            b.Append("}).catch(function(){if(ticket===listRequest)$('sessionsHint').textContent='历史列表更新失败，稍后重试'})}function showSession(id){var ticket=++detailRequest;viewingHistory=true;$('back').style.display='inline-block';$('sessionsHint').textContent='正在读取历史会话…';render({ok:false,reason:'switching',message:'正在读取历史会话…'});");
            b.Append("fetch('/api/session?id='+encodeURIComponent(id)).then(function(r){return r.json()}).then(function(s){");
            b.Append("if(ticket!==detailRequest||!viewingHistory)return;render(s);$('sessionsHint').textContent=s.ok?'正在查看历史会话':s.message}).catch(function(){if(ticket!==detailRequest||!viewingHistory)return;backToLive();$('sessionsHint').textContent='历史会话加载失败，已返回实时监控'})}");
            b.Append("function backToLive(){++detailRequest;viewingHistory=false;$('back').style.display='none';$('sessionsHint').textContent='';");
            b.Append("if(lastLive)render(lastLive);loadSessions()}$('back').onclick=backToLive;$('prevPage').onclick=function(){loadSessions(pageNo-1)};$('nextPage').onclick=function(){loadSessions(pageNo+1)};loadSessions();setInterval(function(){if(!document.hidden&&!document.body.classList.contains('reports'))loadSessions()},10000);");
            b.Append("</script></body></html>");
            return b.ToString();
        }

        public static string Compact()
        {
            StringBuilder b = new StringBuilder(5000);
            b.Append("<!doctype html><html lang=\"zh-CN\"><head><meta charset=\"utf-8\">");
            b.Append("<link rel='icon' href='data:image/png;base64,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'>");
            b.Append("<meta name=\"viewport\" content=\"width=device-width,initial-scale=1\"><title>cccky · Codex HUD</title><style>");
            b.Append(":root{color-scheme:dark;--bg:#0C1322;--panel:#17243B;--raised:#273A59;--line:#2C3D59;--fg:#F2F6FF;--dim:#A4B6D2;--active:#75E5D5;--warn:#E4B36D;--error:#E18478}");
            b.Append("*{box-sizing:border-box}html,body{margin:0;min-width:320px;height:100%;overflow:hidden;background:var(--bg);color:var(--fg)}");
            b.Append("body{font:12px/1.4 'Segoe UI','Microsoft YaHei UI',sans-serif}#bar{height:60px;display:grid;grid-template-rows:27px 31px;gap:0;padding:0 14px;position:relative;background:var(--panel);border:1px solid var(--line);border-radius:20px}");
            b.Append("#bar:before{content:'';position:absolute;left:0;top:10px;bottom:10px;width:3px;background:var(--line)}#bar.active:before{background:var(--active)}#bar.switching:before{background:var(--warn)}");
            b.Append(".toprow,.bottomrow{display:flex;align-items:center;gap:12px;min-width:0;white-space:nowrap;overflow:hidden}.toprow{border-bottom:1px solid var(--line)}");
            b.Append(".status-label{color:var(--dim);font-size:10px;overflow:hidden;text-overflow:ellipsis}.status-label.active{color:var(--active)}.status-label.warning{color:var(--warn)}");
            b.Append("#dot{width:7px;height:7px;border-radius:50%;background:var(--dim);flex:none}#dot.on{background:var(--active)}#model{color:var(--active);font-weight:600;max-width:32%;overflow:hidden;text-overflow:ellipsis}");
            b.Append("#id{color:var(--dim);font:10px Consolas,'Cascadia Mono',monospace;overflow:hidden;text-overflow:ellipsis;flex:1;min-width:0}");
            b.Append("#rate{font:600 17px/1 Consolas,'Cascadia Mono',monospace;color:var(--active)}.k{color:var(--dim);font-size:10px}.v{color:var(--fg);font:11px Consolas,'Cascadia Mono',monospace}");
            b.Append(".metric{display:inline-flex;align-items:center;gap:5px}.context{margin-left:auto;display:flex;align-items:center;gap:7px;min-width:110px}");
            b.Append("#ctx{height:6px;flex:1;min-width:28px;border-radius:99px;background:var(--raised);overflow:hidden}#ctxfill{height:100%;width:0;background:var(--active)}#ctxtext{min-width:30px;text-align:right}");
            b.Append("#timer{color:var(--dim);font-size:10px}.empty #rate{font:11px 'Segoe UI',sans-serif;color:var(--dim)}");
            b.Append("@media(max-width:640px){.optional{display:none}.toprow,.bottomrow{gap:8px}#model{max-width:34%}.context{min-width:85px}}");
            b.Append("@media(max-width:420px){#id{display:none}.context{min-width:78px}.k.cache-label{display:none}}");
            b.Append("@media(prefers-reduced-motion:reduce){*,*::before,*::after{animation:none!important;transition:none!important}}");
            b.Append("</style></head><body><div id=\"bar\" class=\"waiting\" role=\"status\" aria-live=\"polite\">");
            b.Append("<div class=\"toprow\"><span id=\"dot\" aria-hidden=\"true\"></span><span id=\"model\">—</span>");
            b.Append("<span id=\"id\">等待当前会话</span><span id=\"statusLabel\" class=\"status-label\">正在连接</span></div>");
            b.Append("<div class=\"bottomrow\"><span id=\"rate\">—</span><span class=\"k\">tok/s</span>");
            b.Append("<span class=\"metric optional\"><span class=\"k\">TTFT</span><span class=\"v\" id=\"ttft\">—</span></span>");
            b.Append("<span class=\"metric\"><span class=\"k cache-label\">缓存</span><span class=\"v\" id=\"cache\">—</span></span>");
            b.Append("<span class=\"context\"><span class=\"k optional\">上下文</span><span id=\"ctx\"><span id=\"ctxfill\" style=\"display:block\"></span></span>");
            b.Append("<span class=\"v\" id=\"ctxtext\">—</span></span><span id=\"timer\"></span></div></div><script>");
            b.Append(Script);
            b.Append("function render(s){if(!s.ok){var switching=s.reason==='switching';$('bar').className=switching?'switching empty':'empty';");
            b.Append("$('model').textContent=s.summary||'—';$('rate').textContent=s.summary?'—':switching?'切换中':'无会话';$('ttft').textContent='—';$('cache').textContent='—';");
            b.Append("$('ctxtext').textContent='—';$('ctxfill').style.width='0';$('dot').className='';$('timer').textContent='';");
            b.Append("$('id').textContent=(s.session&&s.session.title?s.session.title+' · ':'')+(switching?'正在切换会话并读取数据':(s.message||'运行 Codex 后显示本机用量'));$('statusLabel').textContent=s.summary?'索引模式':switching?'正在切换':'暂无会话';");
            b.Append("$('statusLabel').className='status-label '+(switching?'warning':'');return}");
            b.Append("var sw=s.raw.modelChangedAgoMs!==null&&s.raw.modelChangedAgoMs<10000;var active=!!s.raw.turnOpen;");
            b.Append("$('bar').className=active?'active':'idle';$('model').textContent=s.display.modelBadge;");
            b.Append("$('model').style.color=sw?'var(--warn)':'var(--active)';$('rate').textContent=s.display.rate;");
            b.Append("$('ttft').textContent=s.display.ttft;$('cache').textContent=s.display.cache+'%';$('ctxtext').textContent=s.display.context+'%';");
            b.Append("$('ctxfill').style.width=Math.max(0,Math.min(100,Number(s.raw.contextPercent)||0))+'%';");
            b.Append("$('ctxfill').style.background=(s.raw.contextPercent||0)>85?'var(--warn)':'var(--active)';$('dot').className=active?'on':'';");
            b.Append("$('timer').textContent=active&&s.display.stepTimer?'本步 '+s.display.stepTimer:'';");
            b.Append("$('id').textContent=(s.session.title||s.session.shortId)+' · '+s.raw.steps+' 步';$('id').title=s.session.title||s.session.shortId;$('statusLabel').textContent=s.display.state;");
            b.Append("$('statusLabel').className='status-label '+(active?'active':'');if(pushDisconnected){$('statusLabel').textContent='实时推送中断 · 轮询中';$('statusLabel').className='status-label warning'}}");
            b.Append("</script></body></html>");
            return b.ToString();
        }
    }
    static class DailyTotals
    {
        class Entry
        {
            public long Offset,Skip=-1,Modified;
            public TokenUsage Total=new TokenUsage();
        }
        static DateTime date;
        static readonly Dictionary<string,Entry> cache=new Dictionary<string,Entry>(StringComparer.OrdinalIgnoreCase);
        public static string Read()
        {
            lock(cache)
            {
                if (date!=DateTime.Today) { date=DateTime.Today; cache.Clear(); }
                long start=Sessions.ToMs(date.ToUniversalTime()),end=Sessions.ToMs(date.AddDays(1).ToUniversalTime());
                long input=0,output=0,cached=0,count=0,errors=0;
                foreach(var file in Sessions.List())
                {
                    Entry e;
                    if (!cache.TryGetValue(file.Path,out e) && file.ActivityMs<start && file.MtimeMs<start) continue;
                    if(e==null || e.Offset>file.Size || (file.Size==e.Offset && e.Modified!=file.MtimeMs))
                        cache[file.Path]=e=new Entry();
                    try
                    {
                        if(file.Size>e.Offset)
                        using(var fs=new FileStream(file.Path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete))
                        {
                            fs.Position=e.Offset;
                            using(var sr=new StreamReader(fs,Encoding.UTF8,false,65536))
                            {
                                string line;
                                while((line=sr.ReadLine())!=null)
                                {
                                    if(sr.EndOfStream && fs.Position>0)
                                    {
                                        long pos=fs.Position;fs.Position=pos-1;
                                        if(fs.ReadByte()!=10)
                                        {
                                            // A writer is still appending. Resume at the last complete newline.
                                            long tailStart=pos;
                                            byte[] tail=new byte[4096];
                                            while(tailStart>e.Offset)
                                            {
                                                long at=Math.Max(e.Offset,tailStart-tail.Length);
                                                fs.Position=at;
                                                int n=fs.Read(tail,0,(int)(tailStart-at));
                                                int k=Array.LastIndexOf(tail,(byte)10,n-1,n);
                                                if(k>=0){tailStart=at+k+1;break;}
                                                tailStart=at;
                                            }
                                            fs.Position=tailStart;
                                            break;
                                        }
                                    }
                                    if(!line.Contains("\"token_usage_record\"") && !line.Contains("\"session_meta\"")) continue;
                                    var obj=Json.Parse(line);
                                    var p=Json.O(obj,"payload");
                                    if(Json.S(obj,"type")=="session_meta") e.Skip=Json.L(p,"forked_from_ordinal_exclusive",-1);
                                    if(Json.S(obj,"type")!="token_usage_record") continue;
                                    long ordinal=Json.L(obj,"ordinal",-1);
                                    if(ordinal>=0 && ordinal<=e.Skip) continue;
                                    long ts=Json.TimestampMs(obj,"timestamp");
                                    if(ts>=start && ts<end) e.Total.Add(Json.O(p,"usage")??Json.O(p,"turn_token_usage"));
                                }
                                e.Offset=fs.Position;

                            }
                        }
                        e.Modified=file.MtimeMs;
                        if(e.Total.InputTokens+e.Total.OutputTokens>0)count++;
                        input+=e.Total.InputTokens+e.Total.CacheWriteInputTokens;
                        output+=e.Total.OutputTokens; cached+=e.Total.CachedInputTokens;
                    }
                    catch { cache.Remove(file.Path); errors++; }
                }
                return "{\"date\":\""+date.ToString("yyyy-MM-dd")+"\",\"din\":"+input+",\"dcache\":"+cached+",\"dout\":"+output+",\"dcount\":"+count+",\"errors\":"+errors+"}";
            }
        }
    }
}
