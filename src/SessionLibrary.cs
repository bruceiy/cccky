// Historical session access for the dashboard.
//
// Rollout files are append-only in normal operation. Keep one incremental
// follower per cached path so history stays current even when LastWriteTime lags.
using System;
using System.Collections.Generic;

namespace CcckyHud
{
    public class SessionRow
    {
        public string Path = "";
        public string Id = "";
        public string ShortId = "";
        public string Title = "";
        public string Cwd = "";
        public string Model = "";
        public string Effort = "";
        public long MtimeMs;
        public long ActivityMs;
        public long SizeBytes;
        public bool MetricsReady;
        public Stats Metrics;
    }

    public static class SessionLibrary
    {
        class Entry
        {
            public RolloutFollower Follower;
            public Stats Metrics;
            public bool Initialized;
        }

        static readonly Dictionary<string, Entry> Cache = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
        static readonly object Gate = new object();

        /// <summary>Rollout id parsed out of the file name (the 8 chars after the timestamp).</summary>
        public static string IdOf(string path)
        {
            string name = System.IO.Path.GetFileName(path);
            int i = name.IndexOf("rollout-", StringComparison.Ordinal);
            if (i < 0 || name.Length < i + 8 + 20 + 8) return "????????";
            return name.Substring(i + 8 + 20, 8);
        }

        static string FullId(string path)
        {
            string name=System.IO.Path.GetFileNameWithoutExtension(path);
            if (!name.StartsWith("rollout-",StringComparison.Ordinal) || name.Length <= 28) return "";
            string id = name.Substring(28);
            // Some desktop rollouts append a second UUID. ReadRow still verifies the session_meta ID.
            Guid session, suffix;
            if (id.Length == 73 && id[36] == '_' && Guid.TryParseExact(id.Substring(0,36), "D", out session)
                && Guid.TryParseExact(id.Substring(37), "D", out suffix))
                return id.Substring(0,36);
            return id;
        }
        static SessionRow ReadRow(RolloutFile file)
        {
            var row=new SessionRow {Path=file.Path,Id=FullId(file.Path),ShortId=IdOf(file.Path),
                MtimeMs=file.MtimeMs,ActivityMs=file.ActivityMs,SizeBytes=file.Size};
            row.Title=SessionNames.Title(row.Id);
            var stats=Get(file.Path,file.MtimeMs);
            if(stats!=null && string.Equals(stats.SessionId,row.Id,StringComparison.OrdinalIgnoreCase))
            {
                row.Metrics=stats;row.MetricsReady=true;
                row.Model=stats.Model;row.Effort=stats.Effort;row.Cwd=stats.Cwd;
            }
            return row;
        }

        public static List<SessionRow> Recent(int limit, string currentPath)
        {
            int page = 1, pages;
            return Page(limit, ref page, out pages);
        }

        public static List<SessionRow> Page(int limit, ref int page, out int pages)
        {
            var files = Sessions.List();
            var rows = new List<SessionRow>();
            pages = Math.Max(1, (files.Count + limit - 1) / limit);
            page = Math.Max(1, Math.Min(page, pages));
            for (int i = (page - 1) * limit; i < files.Count && rows.Count < limit; i++)
                rows.Add(ReadRow(files[i]));
            return rows;
        }

        // Only accept IDs from the local session list, never client-provided paths.
        public static SessionRow Find(string id)
        {
            if(string.IsNullOrWhiteSpace(id))return null;
            RolloutFile candidate=null;
            foreach(var file in Sessions.List())
            {
                string full=FullId(file.Path);
                if(string.Equals(full,id,StringComparison.OrdinalIgnoreCase))return ReadRow(file);
                if(id.Length==8 && full.StartsWith(id,StringComparison.OrdinalIgnoreCase))
                {
                    if(candidate!=null)return null;
                    candidate=file;
                }
            }
            return candidate==null?null:ReadRow(candidate);
        }

        /// <summary>Incremental metrics for a rollout; mtime is retained for callers but not used as a cache key.</summary>
        public static Stats Get(string path, long mtimeMs)
        {
            lock (Gate)
            {
                Entry entry;
                if (!Cache.TryGetValue(path, out entry))
                {
                    entry = new Entry();
                    entry.Follower = new RolloutFollower();
                    entry.Follower.SwitchTo(path, mtimeMs);
                    Cache[path] = entry;
                }

                bool changed = entry.Follower.Poll();
                if(!string.IsNullOrEmpty(entry.Follower.ReadError))
                {
                    entry.Metrics=null; entry.Initialized=false;
                }
                else if (!entry.Initialized || changed)
                {
                    entry.Metrics = Metrics.Compute(entry.Follower.Events);
                    if(string.IsNullOrEmpty(entry.Metrics.SessionId))entry.Metrics=null;
                    entry.Initialized = true;
                }

                // Keep the cache bounded; the dashboard only ever shows a page of rows.
                if (Cache.Count > 64)
                {
                    Cache.Clear();
                    Cache[path] = entry;
                }
                return entry.Metrics;
            }
        }
    }
}
