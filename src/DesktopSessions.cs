// Read-only desktop integration. Window-selection events are NOT token activity.
// Keep this separate so the HUD still works when Codex desktop logs are absent.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace CcckyHud
{
    public class DesktopSelection
    {
        public string Id = "";
        public string Title = "";
        public string Path = "";
        public string Model = "";
        public long Tokens = -1;
    }
    public interface IDesktopSessionSource { DesktopSelection Read(); }

    public sealed class DesktopSessionTracker : IDesktopSessionSource
    {
        sealed class Cursor
        {
            public long Offset;
            public string Carry = "";
        }
        static readonly Regex ProcessId = new Regex(@"-(\d+)-t0-", RegexOptions.Compiled);
        static readonly Regex GuidId = new Regex(@"^[0-9a-fA-F]{8}(-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12}$", RegexOptions.Compiled);
        static readonly Regex Field = new Regex(@"(?:^|\s)([A-Za-z]+)=([^\s]+)", RegexOptions.Compiled);
        readonly string _root, _home;
        readonly Dictionary<string, Cursor> _cursors = new Dictionary<string, Cursor>(StringComparer.OrdinalIgnoreCase);
        // Window identity belongs to the running desktop process, not to one
        // physical log file. Codex rotates those files while the process stays
        // alive, so keeping this map on Cursor loses the selected conversation.
        readonly Dictionary<string, string> _windows = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        readonly object _gate = new object();
        string _focusedWindow;
        string _selectedWindow;
        long _selectedAt;
        List<string> _files = new List<string>();
        int _scannedAt;
        bool _scanned;

        public DesktopSessionTracker() : this(System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Codex", "Logs"), Sessions.CodexHome()) { }
        public DesktopSessionTracker(string logRoot, string home) { _root = logRoot; _home = home; }

        public DesktopSelection Read()
        {
            lock (_gate)
            {
                if (!_scanned || unchecked(Environment.TickCount - _scannedAt) >= 1000)
                {
                    _files = Discover(); _scannedAt = Environment.TickCount; _scanned = true;
                }
                List<string> gone = new List<string>();
                foreach (string path in _cursors.Keys) if (!_files.Contains(path) || !File.Exists(path)) gone.Add(path);
                foreach (string path in gone) _cursors.Remove(path);
                bool hasPresentFile = false;
                foreach (string path in _files)
                {
                    if (!File.Exists(path)) continue;
                    hasPresentFile = true;
                    Cursor cursor;
                    if (!_cursors.TryGetValue(path, out cursor)) { cursor = new Cursor(); _cursors[path] = cursor; }
                    try
                    {
                        // FileInfo.Length/mtime can lag an open Electron logger on Windows.
                        using (FileStream stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                        {
                            if (stream.Length < cursor.Offset) { cursor = new Cursor(); _cursors[path] = cursor; }
                            stream.Position = cursor.Offset;
                            using (StreamReader reader = new StreamReader(stream, Encoding.UTF8))
                            {
                                string added = reader.ReadToEnd(); cursor.Offset = stream.Position;
                                string text = cursor.Carry + added;
                                int start = 0, end;
                                while ((end = text.IndexOf('\n', start)) >= 0)
                                {
                                    Observe(cursor, text.Substring(start, end - start)); start = end + 1;
                                }
                                cursor.Carry = text.Substring(start);
                                if (cursor.Carry.Length > 1024 * 1024) cursor.Carry = "";
                            }
                        }
                    }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
                if (!hasPresentFile || _selectedWindow == null || !_windows.ContainsKey(_selectedWindow))
                    return null; // explicit absence allows the CLI/activity fallback
                string id = _windows[_selectedWindow];
                DesktopSelection selection = SessionNames.Resolve(id, _home);
                if (selection == null) selection = new DesktopSelection { Id = id };
                return selection;
            }
        }

        List<string> Discover()
        {
            List<string> paths = new List<string>();
            if (!Directory.Exists(_root)) return paths;
            string[] files;
            try { files = Directory.GetFiles(_root, "codex-desktop-*-t0-*.log", SearchOption.AllDirectories); }
            catch { return paths; }
            foreach (string path in files)
            {
                Match match = ProcessId.Match(System.IO.Path.GetFileName(path));
                int pid;
                if (!match.Success || !int.TryParse(match.Groups[1].Value, out pid)) continue;
                try
                {
                    using (Process process = Process.GetProcessById(pid))
                    {
                        // A log path is trusted only when its process is still
                        // alive and the path was created during that process.
                        if (process.HasExited || File.GetCreationTimeUtc(path) < process.StartTime.ToUniversalTime().AddSeconds(-5)) continue;
                    }
                    paths.Add(path);
                }
                catch { }
            }
            paths.Sort(StringComparer.OrdinalIgnoreCase);
            return paths;
        }

        void Observe(Cursor cursor, string line)
        {
            // Only the desktop's own metadata fields; never parse IDs from message payloads.
            int tag = line.IndexOf("[electron-message-handler] ", StringComparison.Ordinal);
            if (tag < 0) return;
            string metadata = line.Substring(tag + "[electron-message-handler] ".Length);
            Dictionary<string, string> fields = new Dictionary<string, string>();
            foreach (Match m in Field.Matches(metadata)) fields[m.Groups[1].Value] = m.Groups[2].Value.Trim('"');
            string window, focused;
            fields.TryGetValue("rendererWindowId", out window);
            if (window == null) fields.TryGetValue("windowId", out window);
            if (window == null) return;
            bool focus = fields.TryGetValue("rendererWindowFocused", out focused) && focused == "true";
            if (focus) _focusedWindow = window;
            bool navigation = false;
            if (metadata.StartsWith("thread_stream_view_activity_changed ", StringComparison.Ordinal))
            {
                string active, id;
                if (fields.TryGetValue("active", out active) && active == "true" && fields.TryGetValue("conversationId", out id) && GuidId.IsMatch(id))
                { _windows[window] = id; navigation = true; }
            }
            else if (metadata.StartsWith("IAB_LIFECYCLE received browser sidebar owner sync ", StringComparison.Ordinal))
            {
                string route;
                if (fields.TryGetValue("ownerRoutePath", out route))
                {
                    string id = route.StartsWith("/local/", StringComparison.Ordinal) ? route.Substring(7).Split('?', '#', '/')[0] : "";
                    _windows[window] = GuidId.IsMatch(id) ? id : ""; navigation = true;
                }
            }
            if (!_windows.ContainsKey(window)) return;
            // Retain the last viewed task while Codex is in the background. Another
            // unfocused window and an active background rollout cannot take it over.
            if (focus || (navigation && (_focusedWindow == window || _selectedWindow == null)))
            {
                _selectedWindow = window;
                DateTime timestamp;
                string stamp = line.Length >= 24 ? line.Substring(0, 24) : "";
                _selectedAt = DateTime.TryParse(stamp, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out timestamp)
                    ? Sessions.ToMs(timestamp.ToUniversalTime()) : HudState.NowMs();
            }
        }
    }

    public static class SessionNames
    {
        static readonly object Gate = new object();
        static string _home;
        static int _readAt;
        static Dictionary<string, DesktopSelection> _rows = new Dictionary<string, DesktopSelection>(StringComparer.OrdinalIgnoreCase);
        public static DesktopSelection Resolve(string id) { return Resolve(id, Sessions.CodexHome()); }
        public static string Title(string id)
        {
            DesktopSelection row = Resolve(id);
            return row != null && !string.IsNullOrEmpty(row.Title) ? row.Title : (id ?? "");
        }
        public static DesktopSelection Resolve(string id, string home)
        {
            lock (Gate)
            {
                bool changedHome = !string.Equals(_home, home, StringComparison.OrdinalIgnoreCase);
                if (changedHome || unchecked(Environment.TickCount - _readAt) >= 1000)
                {
                    Dictionary<string, DesktopSelection> rows = new Dictionary<string, DesktopSelection>(StringComparer.OrdinalIgnoreCase);
                    if (!changedHome) foreach (var entry in _rows) rows[entry.Key] = entry.Value;
                    // The index is the formal-name fallback on older Codex versions.
                    try
                    {
                        string index = System.IO.Path.Combine(home, "session_index.jsonl");
                        if (File.Exists(index)) foreach (string line in File.ReadAllLines(index, Encoding.UTF8))
                        {
                            var record = Json.Parse(line); string key = Json.S(record, "id");
                            if (key.Length > 0) rows[key] = new DesktopSelection { Id = key, Title = Json.S(record, "thread_name") };
                        }
                    }
                    catch (IOException) { }
                    ReadDatabase(home, rows);
                    _rows = rows; _home = home; _readAt = Environment.TickCount;
                }
                DesktopSelection result;
                if (_rows.TryGetValue(id ?? "", out result)) return result;
                if (!string.IsNullOrEmpty(id))
                {
                    foreach (var entry in _rows)
                        if (entry.Key.StartsWith(id, StringComparison.OrdinalIgnoreCase)) return entry.Value;
                }
                return null;
            }
        }

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] static extern int sqlite3_open_v2(byte[] name, out IntPtr db, int flags, IntPtr vfs);
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] static extern int sqlite3_close(IntPtr db);
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] static extern int sqlite3_busy_timeout(IntPtr db, int ms);
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] static extern int sqlite3_prepare_v2(IntPtr db, byte[] sql, int n, out IntPtr statement, IntPtr tail);
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] static extern int sqlite3_step(IntPtr statement);
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] static extern int sqlite3_finalize(IntPtr statement);
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] static extern IntPtr sqlite3_column_text(IntPtr statement, int index);
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] static extern int sqlite3_column_bytes(IntPtr statement, int index);
        static byte[] Utf8(string text) { return Encoding.UTF8.GetBytes(text + "\0"); }
        static string Column(IntPtr statement, int index)
        {
            IntPtr ptr = sqlite3_column_text(statement, index); int length = sqlite3_column_bytes(statement, index);
            if (ptr == IntPtr.Zero || length == 0) return "";
            byte[] bytes = new byte[length]; Marshal.Copy(ptr, bytes, 0, length); return Encoding.UTF8.GetString(bytes);
        }
        static void ReadDatabase(string home, Dictionary<string, DesktopSelection> rows)
        {
            IntPtr db = IntPtr.Zero, statement = IntPtr.Zero;
            try
            {
                string path = System.IO.Path.Combine(home, "state_5.sqlite");
                if (!File.Exists(path) || sqlite3_open_v2(Utf8(path), out db, 1, IntPtr.Zero) != 0) return; // READONLY
                sqlite3_busy_timeout(db, 40);
                int rc = -1;
                foreach (string columns in new string[] {
                    "name, rollout_path, model, tokens_used", "NULL, rollout_path, model, tokens_used",
                    "name, rollout_path, NULL, NULL", "NULL, rollout_path, NULL, NULL" })
                {
                    rc = sqlite3_prepare_v2(db, Utf8("SELECT id, " + columns + " FROM threads"), -1, out statement, IntPtr.Zero);
                    if (rc == 0) break;
                    if (statement != IntPtr.Zero) { sqlite3_finalize(statement); statement = IntPtr.Zero; }
                }
                if (rc != 0) return;
                while (sqlite3_step(statement) == 100)
                {
                    string id = Column(statement, 0), name = Column(statement, 1), rollout = Column(statement, 2);
                    DesktopSelection existing; rows.TryGetValue(id, out existing);
                    if (name.Length == 0) name = existing == null ? "" : existing.Title;
                    if (rollout.StartsWith(@"\\?\", StringComparison.Ordinal)) rollout = rollout.Substring(4);
                    long tokens;
                    if (!long.TryParse(Column(statement,4),out tokens)) tokens=-1;
                    rows[id] = new DesktopSelection { Id = id, Title = name, Path = rollout, Model=Column(statement,3), Tokens=tokens };
                }
            }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { }
            finally
            {
                if (statement != IntPtr.Zero) sqlite3_finalize(statement);
                if (db != IntPtr.Zero) sqlite3_close(db);
            }
        }
    }
}