// Persisted application settings.
//
// Stored as a small hand-written JSON document (no serializer dependency on the
// write path) in %LOCALAPPDATA%\codex-usage-hud\settings.json, next to the
// window position and the lifecycle log.
using System;
using System.Globalization;
using System.IO;
using Microsoft.Win32;

namespace CcckyHud
{
    public class AppSettings
    {
        public int Port = 8724;
        public string Anchor = "BottomRight";
        public int Width = 820;
        public int HoldMs = 350;
        public bool ShowBar = true;
        public bool AutoStart;
        /// <summary>Session id prefix to stay pinned to; empty means follow the newest.</summary>
        public string LockedSession = "";

        public static readonly string Dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "codex-usage-hud");
        public static readonly string File = Path.Combine(Dir, "settings.json");

        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string RunValue = "cccky-codex-hud";

        public static AppSettings Load()
        {
            AppSettings s = new AppSettings();
            try
            {
                if (!System.IO.File.Exists(File)) return s;
                string text = System.IO.File.ReadAllText(File);
                s.Port = ReadInt(text, "port", s.Port);
                s.Width = ReadInt(text, "width", s.Width);
                s.HoldMs = ReadInt(text, "holdMs", s.HoldMs);
                string anchor = ReadString(text, "anchor");
                if (anchor.Length > 0) s.Anchor = anchor;
                s.ShowBar = ReadBool(text, "showBar", s.ShowBar);
                s.AutoStart = ReadBool(text, "autoStart", s.AutoStart);
                s.LockedSession = ReadString(text, "lockedSession");
            }
            catch (Exception ex) { Log.Line("settings load failed: " + ex.Message); }
            return s;
        }

        public void Save()
        {
            try
            {
                if (!Directory.Exists(Dir)) Directory.CreateDirectory(Dir);
                System.Text.StringBuilder b = new System.Text.StringBuilder();
                b.Append("{\n");
                b.Append("  \"port\": ").Append(Port).Append(",\n");
                b.Append("  \"anchor\": \"").Append(Anchor).Append("\",\n");
                b.Append("  \"width\": ").Append(Width).Append(",\n");
                b.Append("  \"holdMs\": ").Append(HoldMs).Append(",\n");
                b.Append("  \"showBar\": ").Append(ShowBar ? "true" : "false").Append(",\n");
                b.Append("  \"autoStart\": ").Append(AutoStart ? "true" : "false").Append(",\n");
                b.Append("  \"lockedSession\": \"").Append(Json.Escape(LockedSession ?? "")).Append("\"\n");
                b.Append("}\n");
                System.IO.File.WriteAllText(File, b.ToString());
            }
            catch (Exception ex) { Log.Line("settings save failed: " + ex.Message); }
        }

        /// <summary>Register or remove the per-user Run entry for this executable.</summary>
        public bool ApplyAutoStart(string exePath)
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKey, true))
                {
                    if (key == null) return false;
                    if (AutoStart)
                        key.SetValue(RunValue, "\"" + exePath + "\" --tray");
                    else if (key.GetValue(RunValue) != null)
                        key.DeleteValue(RunValue, false);
                }
                return true;
            }
            catch (Exception ex)
            {
                Log.Line("autostart failed: " + ex.Message);
                return false;
            }
        }

        // --- tiny readers; tolerant of a hand-edited file -------------------

        static int ReadInt(string text, string key, int fallback)
        {
            string raw = ReadRaw(text, key);
            int v;
            return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out v) ? v : fallback;
        }

        static bool ReadBool(string text, string key, bool fallback)
        {
            string raw = ReadRaw(text, key).ToLowerInvariant();
            if (raw == "true") return true;
            if (raw == "false") return false;
            return fallback;
        }

        static string ReadString(string text, string key)
        {
            int i = text.IndexOf("\"" + key + "\"", StringComparison.Ordinal);
            if (i < 0) return "";
            int colon = text.IndexOf(':', i);
            if (colon < 0) return "";
            int start = text.IndexOf('"', colon + 1);
            if (start < 0) return "";
            int end = text.IndexOf('"', start + 1);
            if (end < 0) return "";
            return text.Substring(start + 1, end - start - 1);
        }

        static string ReadRaw(string text, string key)
        {
            int i = text.IndexOf("\"" + key + "\"", StringComparison.Ordinal);
            if (i < 0) return "";
            int colon = text.IndexOf(':', i);
            if (colon < 0) return "";
            int start = colon + 1;
            int end = start;
            while (end < text.Length && text[end] != ',' && text[end] != '\n' && text[end] != '}') end++;
            return text.Substring(start, end - start).Trim().Trim('"');
        }
    }
}
