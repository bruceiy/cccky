using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

namespace CcckyHud
{
    public static class SyncTests
    {
        static int Main(string[] args)
        {
            if (args == null || args.Length != 1)
            {
                Console.Error.WriteLine("Expected one scenario: selection, history, switch, or truncate.");
                return 2;
            }

            try
            {
                if (args[0] == "selection") SelectionUsesObservedGrowth();
                else if (args[0] == "history") HistoryCacheReadsAppends();
                else if (args[0] == "switch") SwitchingNeverPublishesOldStats();
                else if (args[0] == "truncate") FollowerResetsAfterTruncate();
                else throw new InvalidOperationException("Unknown scenario: " + args[0]);
                Console.WriteLine("PASS " + args[0]);
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("FAIL " + args[0] + ": " + ex.Message);
                return 1;
            }
        }

        static void SelectionUsesObservedGrowth()
        {
            using (Fixture f = new Fixture())
            {
                string a = f.CreateRollout("session-a", Meta("session-a") + Usage(10));
                string b = f.CreateRollout("session-b", Meta("session-b") + Usage(20));
                DateTime now = DateTime.UtcNow;
                DateTime aTime = now.AddMinutes(-2);
                DateTime bTime = now.AddMinutes(-3);
                File.SetLastWriteTimeUtc(a, aTime);
                File.SetLastWriteTimeUtc(b, bTime);

                HudState state = new HudState(null);
                Assert(state.Refresh(), "initial refresh should load a session");
                AssertEqual(Path.GetFullPath(a), Path.GetFullPath(state.Follower.Path), "initial session should be A");

                long originalLength = new FileInfo(b).Length;
                Append(b, Usage(30));
                File.SetLastWriteTimeUtc(b, bTime);
                Assert(new FileInfo(b).Length > originalLength, "fixture append should grow B");

                Thread.Sleep(1150);
                state.Refresh();
                AssertEqual(Path.GetFullPath(b), Path.GetFullPath(state.Follower.Path),
                    "follow mode should switch to the rollout whose bytes grew even when its mtime is unchanged");
                Assert(state.Stats != null, "new session metrics should be available after the switch");
                AssertEqual("session-b", state.Stats.SessionId, "published metrics should belong to B");
            }
        }

        static void HistoryCacheReadsAppends()
        {
            using (Fixture f = new Fixture())
            {
                string path = f.CreateRollout("history-session", Meta("history-session") + Usage(10));
                DateTime frozenTime = DateTime.UtcNow.AddMinutes(-1);
                File.SetLastWriteTimeUtc(path, frozenTime);
                long frozenMs = Sessions.ToMs(File.GetLastWriteTimeUtc(path));

                Stats first = SessionLibrary.Get(path, frozenMs);
                Assert(first != null, "first history read should produce metrics");
                AssertEqual(1, first.Steps, "first history read should contain one step");

                Append(path, Usage(20));
                File.SetLastWriteTimeUtc(path, frozenTime);
                Stats second = SessionLibrary.Get(path, frozenMs);
                Assert(second != null, "second history read should produce metrics");
                AssertEqual(2, second.Steps,
                    "history cache should consume appended usage records despite unchanged mtime");

                Stats third = SessionLibrary.Get(path, frozenMs);
                AssertEqual(2, third.Steps, "repeated history reads must not double-count events");
            }
        }

        static void SwitchingNeverPublishesOldStats()
        {
            using (Fixture f = new Fixture())
            {
                string a = f.CreateRollout("session-a", Meta("session-a") + Usage(10));
                string b = f.CreateRollout("session-b", Noise(8));
                DateTime now = DateTime.UtcNow;
                DateTime aTime = now.AddMinutes(-2);
                DateTime bTime = now.AddMinutes(-3);
                File.SetLastWriteTimeUtc(a, aTime);
                File.SetLastWriteTimeUtc(b, bTime);

                HudState state = new HudState(null);
                Assert(state.Refresh(), "initial refresh should load A");
                AssertEqual("session-a", state.Stats.SessionId, "initial metrics should belong to A");

                Append(b, Noise(1));
                File.SetLastWriteTimeUtc(b, bTime);
                Thread.Sleep(1150);
                state.Refresh();

                AssertEqual(Path.GetFullPath(b), Path.GetFullPath(state.Follower.Path), "state should have switched to B");
                Assert(state.Stats == null, "old A metrics must be cleared while B has no session metadata");
                string switching = state.SnapshotJson();
                Assert(switching.IndexOf("\"reason\":\"switching\"", StringComparison.Ordinal) >= 0,
                    "snapshot should identify the session switch as pending");
                Assert(switching.IndexOf("session-a", StringComparison.Ordinal) < 0,
                    "switching snapshot must not leak A's identity");

                Append(b, Meta("session-b"));
                state.Refresh();
                Assert(state.Stats != null, "new metrics should be published when B metadata arrives");
                AssertEqual("session-b", state.Stats.SessionId, "new metrics should belong to B");
            }
        }

        static void FollowerResetsAfterTruncate()
        {
            using (Fixture f = new Fixture())
            {
                string path = f.CreateRollout("session-before", Meta("session-before") + Usage(10) + Noise(20));
                RolloutFollower follower = new RolloutFollower();
                follower.SwitchTo(path);
                Assert(follower.Poll(), "initial read should report relevant events");
                AssertEqual("session-before", Metrics.Compute(follower.Events).SessionId, "initial identity should be present");
                long originalLength = new FileInfo(path).Length;

                File.WriteAllText(path, Meta("session-after"), new UTF8Encoding(false));
                Assert(new FileInfo(path).Length < originalLength, "replacement fixture should be shorter");
                File.SetLastWriteTimeUtc(path, DateTime.UtcNow);

                Assert(follower.Poll(), "truncation and replacement should report a change");
                Stats replaced = Metrics.Compute(follower.Events);
                AssertEqual(1, follower.Events.Count, "follower should discard all pre-truncation events");
                AssertEqual("session-after", replaced.SessionId, "follower should parse replacement identity");
            }
        }

        static string Meta(string id)
        {
            return "{\"timestamp\":\"2026-01-01T00:00:00.000Z\",\"type\":\"session_meta\",\"payload\":{\"id\":\""
                + id + "\",\"cwd\":\"C:\\\\fixture\",\"model\":\"test-model\"}}\n";
        }

        static string Usage(long outputTokens)
        {
            return "{\"timestamp\":\"2026-01-01T00:00:01.000Z\",\"type\":\"token_usage_record\",\"payload\":{\"turn_id\":\"turn-1\",\"usage\":{\"input_tokens\":100,\"cached_input_tokens\":50,\"cache_write_input_tokens\":0,\"output_tokens\":"
                + outputTokens.ToString(CultureInfo.InvariantCulture)
                + ",\"total_tokens\":100}}}\n";
        }

        static string Noise(int count)
        {
            StringBuilder b = new StringBuilder();
            for (int i = 0; i < count; i++)
                b.Append("{\"type\":\"response_item\",\"payload\":{\"text\":\"")
                    .Append(new string('x', 80)).Append("\"}}\n");
            return b.ToString();
        }

        static void Append(string path, string text)
        {
            File.AppendAllText(path, text, new UTF8Encoding(false));
        }

        static void Assert(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
        }

        static void AssertEqual<T>(T expected, T actual, string message)
        {
            if (!EqualityComparer<T>.Default.Equals(expected, actual))
                throw new InvalidOperationException(message + " (expected " + expected + ", got " + actual + ")");
        }

        sealed class Fixture : IDisposable
        {
            readonly string _oldCodexHome;
            public readonly string Root;

            public Fixture()
            {
                _oldCodexHome = Environment.GetEnvironmentVariable("CODEX_HOME");
                Root = Path.Combine(Path.GetTempPath(), "codex-usage-hud-sync-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(Root);
                Environment.SetEnvironmentVariable("CODEX_HOME", Root);
            }

            public string CreateRollout(string id, string contents)
            {
                string dir = Path.Combine(Root, "sessions", "2026", "01", "01");
                Directory.CreateDirectory(dir);
                string path = Path.Combine(dir, "rollout-2026-01-01T00-00-00-" + id + ".jsonl");
                File.WriteAllText(path, contents, new UTF8Encoding(false));
                return path;
            }

            public void Dispose()
            {
                Environment.SetEnvironmentVariable("CODEX_HOME", _oldCodexHome);
                try { if (Directory.Exists(Root)) Directory.Delete(Root, true); } catch { }
            }
        }
    }
}
