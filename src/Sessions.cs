// Session discovery and incremental rollout reading.
//
// Codex appends one JSONL rollout per session under
// `$CODEX_HOME/sessions/YYYY/MM/DD/`. File size growth is observed as a
// best-effort activity signal because LastWriteTime may lag while a writer is
// still open. This is not a signal for which conversation is selected in the UI.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace CcckyHud
{
    public class RolloutFile
    {
        public string Path;
        public long MtimeMs;
        public long ActivityMs;
        public long Size;
    }

    public static class Sessions
    {
        class Observation
        {
            public long Size;
            public long MtimeMs;
            public long ActivityMs;
        }

        public static string CodexHome()
        {
            string env = Environment.GetEnvironmentVariable("CODEX_HOME");
            if (!string.IsNullOrEmpty(env) && env.Trim().Length > 0) return env.Trim();
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
        }

        public static string SessionsRoot()
        {
            return Path.Combine(CodexHome(), "sessions");
        }

        public static long ToMs(DateTime utc)
        {
            return (long)(utc - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds;
        }

        // The refresh loop asks for this list twice per tick, and the tree can
        // hold hundreds of rollouts, so a short cache keeps the directory walk
        // to at most once per second instead of ~170 times a minute.
        const int ListCacheMs = 1000;

        static List<RolloutFile> _cached;
        static int _cachedAt;
        static readonly object _listGate = new object();
        static readonly Dictionary<string, Observation> Observations = new Dictionary<string, Observation>(StringComparer.OrdinalIgnoreCase);

        public static List<RolloutFile> List()
        {
            // Keep scanning and publication under one lock so an older concurrent
            // scan cannot overwrite a more recent size observation.
            lock (_listGate)
            {
                if (_cached != null && unchecked(Environment.TickCount - _cachedAt) < ListCacheMs)
                    return _cached;

                List<RolloutFile> found = Scan();
                _cached = found;
                _cachedAt = Environment.TickCount;
                return found;
            }
        }

        static List<RolloutFile> Scan()
        {
            List<RolloutFile> found = new List<RolloutFile>();
            string root = SessionsRoot();
            if (!Directory.Exists(root)) return found;
            string[] files;
            try { files = Directory.GetFiles(root, "rollout-*.jsonl", SearchOption.AllDirectories); }
            catch { return found; }

            long observedAt = ToMs(DateTime.UtcNow);
            HashSet<string> present = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string f in files)
            {
                try
                {
                    FileInfo fi = new FileInfo(f);
                    RolloutFile r = new RolloutFile();
                    r.Path = f;
                    r.MtimeMs = ToMs(fi.LastWriteTimeUtc);
                    r.Size = fi.Length;
                    present.Add(f);

                    Observation previous;
                    if (!Observations.TryGetValue(f, out previous))
                    {
                        previous = new Observation();
                        previous.Size = r.Size;
                        previous.MtimeMs = r.MtimeMs;
                        // On startup there is no observed delta yet; use mtime as
                        // a fallback until a later size change is seen.
                        previous.ActivityMs = r.MtimeMs;
                        Observations[f] = previous;
                    }
                    else if (previous.Size != r.Size || previous.MtimeMs != r.MtimeMs)
                    {
                        previous.Size = r.Size;
                        previous.MtimeMs = r.MtimeMs;
                        previous.ActivityMs = observedAt;
                    }
                    r.ActivityMs = previous.ActivityMs;
                    found.Add(r);
                }
                catch { }
            }

            List<string> removed = new List<string>();
            foreach (string path in Observations.Keys)
                if (!present.Contains(path)) removed.Add(path);
            foreach (string path in removed) Observations.Remove(path);

            found.Sort(delegate(RolloutFile a, RolloutFile b)
            {
                int byActivity = b.ActivityMs.CompareTo(a.ActivityMs);
                return byActivity != 0 ? byActivity : b.MtimeMs.CompareTo(a.MtimeMs);
            });
            return found;
        }

        public static RolloutFile FindById(string id)
        {
            if (string.IsNullOrEmpty(id)) return null;
            string needle = id.ToLowerInvariant();
            foreach (RolloutFile r in List())
            {
                if (System.IO.Path.GetFileName(r.Path).ToLowerInvariant().IndexOf(needle, StringComparison.Ordinal) >= 0)
                    return r;
            }
            return null;
        }

        /// <summary>Most recently observed rollout activity, optionally matching a cwd.</summary>
        public static RolloutFile PickActive(string cwd, long withinMs, long nowMs)
        {
            List<RolloutFile> all = List();
            if (all.Count == 0) return null;
            List<RolloutFile> fresh = new List<RolloutFile>();
            foreach (RolloutFile r in all) if (nowMs - r.ActivityMs < withinMs) fresh.Add(r);
            List<RolloutFile> pool = fresh.Count > 0 ? fresh : all;
            if (string.IsNullOrEmpty(cwd)) return pool[0];
            string wanted = Normalize(cwd);
            int limit = Math.Min(40, pool.Count);
            for (int i = 0; i < limit; i++)
            {
                string c = PeekCwd(pool[i].Path);
                if (c != null && Normalize(c) == wanted) return pool[i];
            }
            return pool[0];
        }

        static string Normalize(string p)
        {
            if (string.IsNullOrEmpty(p)) return "";
            return p.TrimEnd('\\', '/').Replace('/', '\\').ToLowerInvariant();
        }

        /// <summary>Read the session_meta line from the head of a rollout.</summary>
        public static string PeekCwd(string path)
        {
            try
            {
                using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    byte[] buf = new byte[65536];
                    int n = fs.Read(buf, 0, buf.Length);
                    string text = Encoding.UTF8.GetString(buf, 0, n);
                    foreach (string line in text.Split('\n'))
                    {
                        if (line.IndexOf("\"session_meta\"", StringComparison.Ordinal) < 0) continue;
                        Dictionary<string, object> o = Json.Parse(line.Trim());
                        if (o == null) continue;
                        if (Json.S(o, "type") != "session_meta") continue;
                        Dictionary<string, object> p = Json.O(o, "payload");
                        if (p != null) return Json.S(p, "cwd");
                    }
                }
            }
            catch { }
            return null;
        }
    }

    /// <summary>
    /// Follows one rollout, ingesting only appended bytes and only the events the
    /// metric engine reads. A long session's rollout can reach tens of megabytes
    /// whose response payloads are never needed.
    /// </summary>
    public class RolloutFollower
    {
        public string Path;
        public long FileMtimeMs;
        public long LastActivityMs;
        public List<Dictionary<string, object>> Events = new List<Dictionary<string, object>>();

        long _offset;

        bool _hasPolled;
        public string ReadError { get; private set; }
        bool Failed(string message)
        {
            bool changed=ReadError!=message;
            ReadError=message;
            return changed;
        }

        public void SwitchTo(string path)
        {
            long activity = 0;
            try { activity = Sessions.ToMs(File.GetLastWriteTimeUtc(path)); }
            catch { }
            SwitchTo(path, activity);
        }

        public void SwitchTo(string path, long activityMs)
        {
            Path = path;
            Events = new List<Dictionary<string, object>>();
            _offset = 0;

            _hasPolled = false; ReadError=null;
            FileMtimeMs = 0;
            LastActivityMs = activityMs;
        }

        /// <summary>Returns true when relevant content changed or the file reset.</summary>
        public bool Poll()
        {
            if (Path == null) return false;
            bool reset=false,initialRead=!_hasPolled;
            int added=0, countBefore=Events.Count;
            long offsetBefore=_offset;
            try
            {
                using (var fs=new FileStream(Path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete))
                {
                    // Query the open handle, since directory metadata can lag a live writer.
                    long previousMtime=FileMtimeMs;
                    FileMtimeMs=Sessions.ToMs(File.GetLastWriteTimeUtc(Path));
                    long size=fs.Length;
                    ReadError=null;
                    if (size<_offset || (size==_offset && _offset>0 && FileMtimeMs!=previousMtime))
                    {
                        _offset=offsetBefore=0; Events.Clear(); countBefore=0;
                        LastActivityMs=Sessions.ToMs(DateTime.UtcNow);
                        reset=true;
                    }
                    if(size<=_offset){_hasPolled=true;return reset;}
                    long before=_offset;
                    long endLimit=fs.Length;
                    byte[] tail=new byte[8192];
                    while(endLimit>_offset)
                    {
                        long start=Math.Max(_offset,endLimit-tail.Length);
                        fs.Position=start;
                        int n=fs.Read(tail,0,(int)(endLimit-start));
                        int last=Array.LastIndexOf(tail,(byte)10,n-1,n);
                        if(last>=0){endLimit=start+last+1;break;}
                        endLimit=start;
                    }
                    if(endLimit<=before) return reset;
                    fs.Position=_offset;
                    using(var buffer=new MemoryStream())
                    {
                        byte[] chunk=new byte[65536];
                        while(fs.Position<endLimit)
                        {
                            int n=fs.Read(chunk,0,(int)Math.Min(chunk.Length,endLimit-fs.Position));
                            if(n==0) break;
                            int start=0;
                            for(int k=0;k<n;k++)
                            {
                                if(chunk[k]!=10) continue;
                                buffer.Write(chunk,start,k-start);
                                string line=Encoding.UTF8.GetString(buffer.GetBuffer(),0,(int)buffer.Length);
                                buffer.SetLength(0);
                                start=k+1;
                                _offset=fs.Position-n+start;
                                line=line.Trim();
                                if (line.Length == 0 || line[0] != '{') continue;
                                if (!Metrics.LineRelevant(line)) continue;
                                Dictionary<string, object> ev = Json.Parse(line);
                                if (ev == null) continue;
                                // Keep timing and usage metadata, never retain tool bodies or chat text.
                                var payload = Json.O(ev,"payload");
                                if (payload != null)
                                {
                                    string type = Json.S(ev,"type");
                                    if (type == "response_item")
                                    {
                                        string op = Json.S(payload,"type");
                                        if (!op.StartsWith("function_call") && !op.StartsWith("custom_tool_call")) continue;
                                        ev["payload"] = new Dictionary<string,object> { {"type",op},{"name",Json.S(payload,"name")} };
                                    }
                                    else if (type == "event_msg")
                                    {
                                        var item = Json.O(payload,"item");
                                        if (item != null) payload["item"] = new Dictionary<string,object>{{"type",Json.S(item,"type")}};
                                        payload.Remove("last_agent_message");
                                    }
                                    else if (type == "session_meta" || type == "turn_context")
                                    {
                                        payload.Remove("base_instructions"); payload.Remove("dynamic_tools");
                                        payload.Remove("developer_instructions"); payload.Remove("user_instructions");
                                    }
                                    else if (type != "token_usage_record") continue;
                                }
                                Events.Add(ev); added++;
                            }
                            buffer.Write(chunk,start,n-start);
                        }
                    }
                }
                if (_offset==0) return reset;
                _hasPolled=true;
                if(!initialRead && !reset) LastActivityMs=Sessions.ToMs(DateTime.UtcNow);
            }
            catch (Exception ex)
            {
                if(Events.Count>countBefore) Events.RemoveRange(countBefore,Events.Count-countBefore);
                _offset=offsetBefore;
                return Failed(ex is UnauthorizedAccessException ? "日志访问受限" :
                    ex is IOException ? "日志暂不可读" : "日志解析失败");
            }
            return reset || added > 0;
        }
    }
}


