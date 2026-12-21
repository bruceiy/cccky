using System;
using System.Diagnostics;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace CcckyHud
{
    public static class DesktopTests
    {
        const string A = "11111111-0000-7000-8000-000000000001";
        const string B = "22222222-0000-7000-8000-000000000002";
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        static extern int sqlite3_open(byte[] path, out IntPtr db);
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        static extern int sqlite3_exec(IntPtr db, byte[] sql, IntPtr callback, IntPtr arg, out IntPtr error);
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        static extern int sqlite3_close(IntPtr db);

        static int Main(string[] args)
        {
            try
            {
                using (Fixture f = new Fixture())
                {
                    if (args[0] == "updates") Updates(f);
                    else if (args[0] == "window") WindowSelection(f);
                    else if (args[0] == "accuracy") Accuracy(f);
                    else if (args[0] == "limited") Limited(f);
                    else if (args[0] == "partial") PartialAndRestart(f);
                    else if (args[0] == "names") Names(f);
                    else if (args[0] == "focus") Focus(f);
                    else if (args[0] == "rotation") RotationKeepsWindowMapping(f);
                    else if (args[0] == "oldlog") OldDateLogIsDiscovered(f);
                    else if (args[0] == "prefix") PrefixLockUsesFormalTitle(f);
                    else if (args[0] == "activity-title") ActivitySwitchPublishesMatchingTitle(f);
                    else if (args[0] == "history-title") HistoryRowsExposeFormalTitle(f);
                    else throw new Exception("Unknown scenario");
                }
                Console.WriteLine("PASS desktop-" + args[0]); return 0;
            }
            catch (Exception ex) { Console.Error.WriteLine("FAIL desktop-" + args[0] + ": " + ex.GetBaseException().Message); return 1; }
        }
        static object Tracker(Fixture f)
        {
            Type t = typeof(HudState).Assembly.GetType("CcckyHud.DesktopSessionTracker");
            Check(t != null, "missing selected-window tracker; file activity cannot identify the viewed session");
            return Activator.CreateInstance(t, new object[] { f.LogRoot, f.Home });
        }
        static object Read(object tracker) { return tracker.GetType().GetMethod("Read").Invoke(tracker, null); }
        static string Value(object obj, string field)
        { return obj == null ? "<unknown>" : Convert.ToString(obj.GetType().GetField(field).GetValue(obj)); }
        static HudState State(object tracker)
        {
            Type source = typeof(HudState).Assembly.GetType("CcckyHud.IDesktopSessionSource");
            Check(source != null, "HUD must use a selected-window source");
            return (HudState)typeof(HudState).GetConstructor(new Type[] { source }).Invoke(new object[] { tracker });
        }
        static void WindowSelection(Fixture f)
        {
            f.Rollout(A, 10); string b = f.Rollout(B, 20);
            File.SetLastWriteTimeUtc(b, DateTime.UtcNow.AddDays(-3));
            f.Event(A, 1, true); object tracker = Tracker(f); HudState state = State(tracker);
            state.Refresh(); Equal(A, state.Stats.SessionId, "initial view A");
            f.Event(B, 1, true); state.Refresh();
            Equal(B, state.Stats.SessionId, "viewing old B without any rollout write must switch to B");
            f.RolloutAppend(A, 90); Thread.Sleep(1100); state.Refresh();
            Equal(B, state.Stats.SessionId, "background writes must not steal selection");
            Check(state.SnapshotJson().Contains("示例任务乙"), "snapshot title must match named B");
            state.LockToCurrent(); f.Event(A, 1, true); state.Refresh();
            Equal(B, state.Stats.SessionId, "manual pin retains priority");
            state.Unlock(); state.Refresh(); Equal(A, state.Stats.SessionId, "unlock follows current window immediately");
            f.Route("/", 1); state.Refresh(); Check(state.Stats == null, "home/new task must not retain old metrics");
            f.Event("33333333-0000-7000-8000-000000000003", 1, true); state.Refresh();
            Check(state.Stats == null, "selected task without a rollout cannot fall back to another task");
            Check(state.SnapshotJson().Contains("no-local-data"), "missing data needs explicit state");
        }
        static void Accuracy(Fixture f)
        {
            string other=A.Substring(0,8)+"-abcd-7123-8123-000000000009";
            string a=f.Rollout(A,10);f.Rollout(other,21);
            Check(SessionLibrary.Find(A.Substring(0,8))==null,"ambiguous short id");
            Check(SessionLibrary.Find(a)==null,"no path parameters");
            Equal(other,SessionLibrary.Find(other).Metrics.SessionId,"full id");
            Equal(A,SessionLibrary.Find(A).Metrics.SessionId,"exact identity");
            using(File.Open(a,FileMode.Open,FileAccess.ReadWrite,FileShare.None))
                Check(SessionLibrary.Find(A).Metrics==null,"no stale history on lock");
            Equal(A,SessionLibrary.Find(A).Metrics.SessionId,"unlock restores history");
            f.Rollout(A,30);
            File.SetLastWriteTimeUtc(a,DateTime.UtcNow.AddSeconds(3));
            var updated=SessionLibrary.Find(A).Metrics;
            Check(updated.TurnList[0].Usage.OutputTokens==30,"same-size replacement");
            Check(updated.Totals.TotalTokens==130,"input + output fallback");
            var usage = new TokenUsage();
            usage.Add(new Dictionary<string,object>{{"input_tokens",100},{"cached_input_tokens",90},{"output_tokens",20},{"reasoning_output_tokens",10}});
            usage.Add(new Dictionary<string,object>{{"input_tokens",10},{"total_tokens",15}});
            Check(usage.TotalTokens==135,"never count cache hits or reasoning twice");
            Check(updated.Totals.OutputTokens==30,"step totals fallback");
            File.AppendAllText(a,"{\"type\":\"event_msg\",\"payload\":{\"type\":\"token_count\",\"info\":{\"total_token_usage\":{\"output_tokens\":37}}}}\n");
            Check(SessionLibrary.Find(A).Metrics.Totals.OutputTokens==37,"snapshot replaces step totals");

            var state=new HudState(null);state.Refresh();
            string chosen=state.CurrentPath; File.Delete(chosen);
            Thread.Sleep(1100);state.Refresh();
            Check(state.Stats!=null && state.CurrentPath!=chosen,"deleted active session");
            File.Delete(state.CurrentPath);Thread.Sleep(1100);state.Refresh();
            Check(state.Stats==null && state.CurrentPath==null,"clear last session");
            var ledger=new Ledger();
            ledger.Accept("{\"type\":\"turn_context\",\"payload\":{\"collaboration_mode\":{\"settings\":{\"model\":\"first\"}}}}");
            const string step="{\"timestamp\":\"2026-10-11T09:00:00Z\",\"type\":\"token_usage_record\",\"payload\":{\"usage\":{\"output_tokens\":19}}}";
            ledger.Accept(step);
            ledger.Accept("{\"type\":\"event_msg\",\"payload\":{\"type\":\"thread_settings_applied\",\"thread_settings\":{\"model\":\"second\"}}}");
            ledger.Accept("{\"type\":\"turn_context\",\"payload\":{}}");
            ledger.Accept(step);
            bool one=false,two=false;
            foreach(var row in ledger.rows.Values){
                if(row.output==19 && row.label=="first")one=true;
                if(row.output==19 && row.label=="second")two=true;
            }
            Check(one && two && ledger.rows.Count==2,"attribute unnamed usage to selected model");
        }
        static void Limited(Fixture f)
        {
            f.Rollout(A,10);string path=f.Rollout(B,20);
            f.Sql("ALTER TABLE threads ADD COLUMN model TEXT; ALTER TABLE threads ADD COLUMN tokens_used INTEGER; UPDATE threads SET model='demo',tokens_used=12345 WHERE id='"+B+"'");
            f.Event(A,1,true);
            HudState state=State(Tracker(f));state.Refresh();
            Equal(A,state.Stats.SessionId,"start A");
            using(File.Open(path,FileMode.Open,FileAccess.ReadWrite,FileShare.None))
            {
                f.Event(B,1,true);state.Refresh();
                var view=state.DisplaySnapshot();
                Check(view.Stats==null && view.IndexSummary.Contains("12,345"),"locked file uses B index");
                string json=state.SnapshotJson();
                Check(json.Contains("limited") && json.Contains(B) && !json.Contains(A) && !json.Contains("switching"),"never show A or endless switch");
                Check(state.LockToCurrent(),"lock limited session");
                f.Event(A,1,true);
                f.Sql("UPDATE threads SET tokens_used=13579 WHERE id='"+B+"'");
                Thread.Sleep(1100);state.Refresh();
                Check(state.DisplaySnapshot().IndexSummary.Contains("13,579"),"refresh pinned totals");
            }
            state.Refresh();Equal(B,state.Stats.SessionId,"automatic recovery");
            Check(string.IsNullOrEmpty(state.DisplaySnapshot().IndexSummary),"clear fallback");
            using(File.Open(path,FileMode.Open,FileAccess.ReadWrite,FileShare.None))
            {
                state.Refresh();Check(state.Stats==null,"must detect lock even without size change");
            }
            state.Refresh(); Equal(B,state.Stats.SessionId,"recover without new events");
            state.Unlock();state.Refresh();Equal(A,state.Stats.SessionId,"return to current window");
        }
        static void PartialAndRestart(Fixture f)
        {
            f.Event(A, 1, true); object tracker = Tracker(f); Equal(A, Value(Read(tracker), "Id"), "initial selection");
            string line = f.EventLine(B, 1, true);
            File.AppendAllText(f.LogFile, line.Substring(0, line.Length - 1), new UTF8Encoding(false));
            Equal(A, Value(Read(tracker), "Id"), "partial line must not change selection");
            File.AppendAllText(f.LogFile, "\n", new UTF8Encoding(false));
            Equal(B, Value(Read(tracker), "Id"), "completed line switches selection");
            File.WriteAllText(f.LogFile, f.EventLine(A, 1, true), new UTF8Encoding(false));
            Equal(A, Value(Read(tracker), "Id"), "truncation must reset log cursor");
            File.Delete(f.LogFile); Check(Read(tracker) == null, "deleted log loses stale signal");
            File.WriteAllText(f.LogFile, f.EventLine(B, 1, true), new UTF8Encoding(false));
            Equal(B, Value(Read(tracker), "Id"), "recreated log can publish new selection");
        }
        static void Names(Fixture f)
        {
            f.Event(A, 1, true); object tracker = Tracker(f);
            Equal("示例任务甲", Value(Read(tracker), "Title"), "UTF-8 name, not raw prompt title");
            f.Sql("UPDATE threads SET name='新名称 & <测试>' WHERE id='" + A + "'");
            Thread.Sleep(1100); Equal("新名称 & <测试>", Value(Read(tracker), "Title"), "rename updates without rollout writes");
            HudState state = State(tracker); f.Rollout(A, 10); state.Refresh();
            Check(state.SnapshotJson().Contains("新名称 & <测试>"), "API publishes the same title as the bar snapshot");
            f.Sql("UPDATE threads SET name=NULL WHERE id='" + A + "'");
            File.WriteAllText(Path.Combine(f.Home, "session_index.jsonl"), "{\"id\":\"" + A + "\",\"thread_name\":\"索引正式名称\"}\n", new UTF8Encoding(false));
            Thread.Sleep(1100); Equal("索引正式名称", Value(Read(tracker), "Title"), "legacy index name beats raw prompt");
        }
        static void Focus(Fixture f)
        {
            f.Event(A, 1, true); object tracker = Tracker(f); Equal(A, Value(Read(tracker), "Id"), "focused primary");
            f.Event(B, 2, false); Equal(A, Value(Read(tracker), "Id"), "unfocused window cannot steal selection");
            File.AppendAllText(f.LogFile, "2026-10-11T09:20:00.000Z info [electron-message-handler] window_check rendererWindowFocused=true rendererWindowId=2\n");
            Equal(B, Value(Read(tracker), "Id"), "focus switch selects window's retained conversation");
            File.AppendAllText(f.LogFile, "2026-10-11T09:20:01.000Z info [electron-message-handler] Reasoning completed threadId=" + A + " rendererWindowFocused=true rendererWindowId=2\n");
            Equal(B, Value(Read(tracker), "Id"), "background thread IDs are not UI selection");
            f.Route("/local/" + A, 2); Equal(A, Value(Read(tracker), "Id"), "exact route beats client-new-thread token");
        }

        static void RotationKeepsWindowMapping(Fixture f)
        {
            f.Event(A, 1, true); object tracker = Tracker(f);
            Equal(A, Value(Read(tracker), "Id"), "initial rotation mapping");
            File.Delete(f.LogFile);
            f.LogFile = f.NewLog();
            File.WriteAllText(f.LogFile,
                "2026-10-11T09:20:02.000Z info [electron-message-handler] window_check rendererWindowFocused=true rendererWindowId=1\n",
                new UTF8Encoding(false));
            Thread.Sleep(1100);
            Equal(A, Value(Read(tracker), "Id"), "window-to-session mapping must survive log rotation");
        }

        static void OldDateLogIsDiscovered(Fixture f)
        {
            f.LogFile = f.NewLog(DateTime.Now.AddDays(-3));
            f.Event(A, 1, true);
            object tracker = Tracker(f);
            Equal(A, Value(Read(tracker), "Id"), "live Codex process logs must be found outside the two newest dates");
        }

        static void PrefixLockUsesFormalTitle(Fixture f)
        {
            f.Rollout(A, 10);
            HudState state = new HudState(null);
            state.PinnedSession = A.Substring(0, 8);
            state.Refresh();
            Equal(A, state.Stats.SessionId, "prefix lock must resolve the full session");
            Check(state.SnapshotJson().Contains("示例任务甲"), "prefix lock must publish the formal session title");
        }

        static void ActivitySwitchPublishesMatchingTitle(Fixture f)
        {
            f.Rollout(A, 10);
            HudState state = new HudState(null);
            state.Refresh();
            f.Rollout(B, 20);
            Thread.Sleep(1100);
            state.Refresh();
            Equal(B, state.Stats.SessionId, "activity fallback should switch to the newest session");
            Check(state.SnapshotJson().Contains("示例任务乙"), "activity switch must publish the new session title atomically");
        }

        static void HistoryRowsExposeFormalTitle(Fixture f)
        {
            string original = f.Rollout(A, 10);
            File.Move(original, Path.ChangeExtension(original, null) + "_" + B + ".jsonl");
            Thread.Sleep(1100);
            List<SessionRow> rows = SessionLibrary.Recent(12, null);
            f.Rollout(B, 20);
            Thread.Sleep(1100);
            int page = 1, pages;
            var first = SessionLibrary.Page(1, ref page, out pages);
            Check(pages == 2 && first.Count==1, "two history pages");
            page = int.MaxValue;
            var second = SessionLibrary.Page(1, ref page, out pages);
            Check(page==2 && second[0].Id!=first[0].Id, "clamp page and load distinct sessions");
            Check(rows.Count > 0, "history rows should include the fixture session");
            SessionRow row = null;
            foreach (SessionRow candidate in rows) if (candidate.Metrics != null && candidate.Metrics.SessionId == A) { row = candidate; break; }
            Check(row != null, "history rows should include the session identity");
            Check(row.GetType().GetField("Title") != null, "history rows must expose a title field");
            Equal("示例任务甲", Convert.ToString(row.GetType().GetField("Title").GetValue(row)), "history rows must use the formal title");
        }

        static void Equal(string expected, string actual, string why) { Check(expected == actual, why + " (expected=" + expected + ", actual=" + actual + ")"); }
        static void Updates(Fixture f)
        {
            byte[] bytes = File.ReadAllBytes(Assembly.GetExecutingAssembly().Location);
            string digest;
            using (var sha = System.Security.Cryptography.SHA256.Create())
                digest = BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "");
            var release = HudUpdate.Parse(HudUpdate.Current.ToString(3) + " " + digest);
            Check(release.Version == HudUpdate.Current, "same version");
            try { HudUpdate.Parse("3.1.8 http://invalid"); throw new Exception("bad manifest"); }
            catch (InvalidDataException) { }
            string exe = Path.Combine(f.Home, "test.exe");
            Directory.CreateDirectory(f.Home);
            File.WriteAllText(exe, "original");
            try { release.StageBytes(exe, new byte[2]); throw new Exception("bad hash"); }
            catch (InvalidDataException) { }
            var newer = HudUpdate.Parse("3.1.10 " + digest);
            Check(newer.Version > new Version(3,1,9,0), "numeric order");
            newer.Version = new Version(65535,0,0,0);
            try { newer.StageBytes(exe, bytes); throw new Exception("bad assembly version"); }
            catch (InvalidDataException) { }
            string staged = release.StageBytes(exe, bytes);
            try { newer.Replace(exe, staged, delegate { throw new IOException("launch failed"); }); }
            catch (IOException) { }
            Check(File.ReadAllText(exe)=="original" && !File.Exists(staged), "rollback");
            staged = release.StageBytes(exe, bytes);
            bool started = false;
            newer.Replace(exe, staged, delegate { started=true; });
            Check(started && !File.Exists(staged), "replace and restart");
            release.Verify(File.ReadAllBytes(exe));
        }

        static void Check(bool value, string why) { if (!value) throw new Exception(why); }

        sealed class Fixture : IDisposable
        {
            public string Home, LogRoot, LogFile;
            string _root, _previous;
            public Fixture()
            {
                _root = Path.Combine(Path.GetTempPath(), "hud-desktop-tests-" + Guid.NewGuid().ToString("N"));
                Home = Path.Combine(_root, "home"); LogRoot = Path.Combine(_root, "logs");
                Directory.CreateDirectory(Home); Directory.CreateDirectory(LogRoot);
                LogFile = Path.Combine(LogRoot, "codex-desktop-aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa-" + Process.GetCurrentProcess().Id + "-t0-i1-092000-0.log");
                File.WriteAllText(LogFile, ""); _previous = Environment.GetEnvironmentVariable("CODEX_HOME"); Environment.SetEnvironmentVariable("CODEX_HOME", Home);
                Sql("CREATE TABLE threads(id TEXT PRIMARY KEY, name TEXT, title TEXT, rollout_path TEXT); INSERT INTO threads VALUES('" + A + "','示例任务甲','RAW USER PROMPT',''); INSERT INTO threads VALUES('" + B + "','示例任务乙','RAW USER PROMPT B','')");
            }
            public void Sql(string sql)
            {
                IntPtr db, error; Check(sqlite3_open(Utf8(Path.Combine(Home, "state_5.sqlite")), out db) == 0, "fixture DB open");
                try { Check(sqlite3_exec(db, Utf8(sql), IntPtr.Zero, IntPtr.Zero, out error) == 0, "fixture SQL failed"); } finally { sqlite3_close(db); }
            }
            static byte[] Utf8(string s) { return Encoding.UTF8.GetBytes(s + "\0"); }
            public string Rollout(string id, int count)
            {
                string dir = Path.Combine(Home, "sessions", "2026", "10", "11"); Directory.CreateDirectory(dir);
                string path = Path.Combine(dir, "rollout-2026-10-11T17-00-00-" + id + ".jsonl");
                File.WriteAllText(path, "{\"type\":\"session_meta\",\"payload\":{\"id\":\"" + id + "\",\"cwd\":\"fixture\"}}\n" + Usage(count), new UTF8Encoding(false));
                Sql("UPDATE threads SET rollout_path='" + path.Replace("'", "''") + "' WHERE id='" + id + "'"); return path;
            }
            static string Usage(int count) { return "{\"timestamp\":\"2026-10-11T09:00:00Z\",\"type\":\"token_usage_record\",\"payload\":{\"turn_id\":\"turn\",\"usage\":{\"input_tokens\":100,\"output_tokens\":" + count + "}}}\n"; }
            public void RolloutAppend(string id, int count) { string dir = Path.Combine(Home, "sessions"); File.AppendAllText(Directory.GetFiles(dir, "*" + id + ".jsonl", SearchOption.AllDirectories)[0], Usage(count)); }
            public string EventLine(string id, int window, bool focus) { return "2026-10-11T09:20:00.000Z info [electron-message-handler] thread_stream_view_activity_changed active=true conversationId=" + id + " rendererWindowFocused=" + (focus ? "true" : "false") + " rendererWindowId=" + window + " streamRole=owner\n"; }
            public void Event(string id, int window, bool focus) { File.AppendAllText(LogFile, EventLine(id, window, focus), new UTF8Encoding(false)); }
            public string NewLog() { return NewLog(DateTime.Now); }
            public string NewLog(DateTime date)
            {
                string dir = Path.Combine(LogRoot, date.ToString("yyyy"), date.ToString("MM"), date.ToString("dd"));
                Directory.CreateDirectory(dir);
                string path = Path.Combine(dir, "codex-desktop-rotated-" + Process.GetCurrentProcess().Id + "-t0-" + Guid.NewGuid().ToString("N") + ".log");
                File.WriteAllText(path, "", new UTF8Encoding(false));
                return path;
            }
            public void Route(string route, int window) { File.AppendAllText(LogFile, "2026-10-11T09:20:00.000Z info [electron-message-handler] IAB_LIFECYCLE received browser sidebar owner sync conversationId=client-new-thread:fake ownerRoutePath=" + route + " windowId=" + window + "\n"); }
            public void Dispose() { Environment.SetEnvironmentVariable("CODEX_HOME", _previous); Directory.Delete(_root, true); }
        }
    }
}