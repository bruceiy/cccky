using System;
using System.Drawing;
using System.Reflection;
using System.IO;
using System.Text;
using System.Windows.Forms;

namespace CcckyHud
{
    public static class UiTests
    {
        static int Main(string[] args)
        {
            if (args != null && args.Length == 2 && args[0] == "export")
            {
                Directory.CreateDirectory(args[1]);
                File.WriteAllText(Path.Combine(args[1], "dashboard.html"), Pages.Dashboard(), new UTF8Encoding(false));
                File.WriteAllText(Path.Combine(args[1], "compact.html"), Pages.Compact(), new UTF8Encoding(false));
                Console.WriteLine("PASS export " + args[1]);
                return 0;
            }            if (args == null || args.Length != 1)
            {
                Console.Error.WriteLine("Expected one scenario: dashboard, compact, settings, or bar.");
                return 2;
            }

            try
            {
                if (args[0] == "dashboard") DashboardContract();
                else if (args[0] == "compact") CompactContract();
                else if (args[0] == "settings") SettingsContract();
                else if (args[0] == "bar") BarTextContract();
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

        static void DashboardContract()
        {
            string html = Pages.Dashboard();
            Contains(html, "name=\"viewport\"", "dashboard viewport must be responsive");
            Contains(html, "--bg:#0C1322", "dashboard must use the midnight canvas token");
            Contains(html, "--panel:#17243B", "dashboard must use the shared panel token");
            Contains(html, "--active:#75E5D5", "dashboard must use the shared active token");
            Contains(html, "activity-rail", "dashboard must lead with the telemetry activity rail");
            Contains(html, "aria-live=\"polite\"", "live state must be announced semantically");
            Contains(html, "prefers-reduced-motion", "dashboard must respect reduced motion");
            Contains(html, ":focus-visible", "dashboard must provide visible keyboard focus");
            Contains(html, "reconnecting", "dashboard must distinguish a stale connection");
            Contains(html, "id=\"rate\"", "rate hook must remain available");
            Contains(html, "id=\"ctx\"", "context hook must remain available");
            Contains(html, "id=\"ttft\"", "TTFT hook must remain available");
            Contains(html, "id=\"cache\"", "cache hook must remain available");
            Contains(html, "id=\"tok\"", "token totals hook must remain available");
            Contains(html, "id=\"turns\"", "round detail must remain available");
            Contains(html, "id=\"sessions\"", "recent-session history must remain available");
            Contains(html, "r.totalTokens", "history has token totals");
            Contains(html, "总 Token", "total column");
            Contains(html, "table-layout:fixed", "history fits the screen");
            Contains(html, "session.title", "dashboard must display the formal task name");
            Contains(html, "r.title", "history list must display formal task names");
            DoesNotContain(html, "fonts.googleapis.com", "dashboard must not load remote fonts");
            DoesNotContain(html, "https://", "dashboard must not require external network assets");
        }

        static void CompactContract()
        {
            string html = Pages.Compact();
            Contains(html, "name=\"viewport\"", "compact view must declare a viewport");
            Contains(html, "--bg:#0C1322", "compact view must use the shared midnight canvas token");
            Contains(html, "--active:#75E5D5", "compact view must use the shared active token");
            Contains(html, "@media", "compact view must adapt to narrow widths");
            Contains(html, "status-label", "compact view must keep state readable as text");
            Contains(html, "id=\"model\"", "model must remain a priority field");
            Contains(html, "session.title", "compact view must display the formal task name");
            Contains(html, "id=\"rate\"", "rate must remain a priority field");
            Contains(html, "id=\"ttft\"", "TTFT must remain visible when space allows");
            Contains(html, "id=\"cache\"", "cache must remain visible when space allows");
            Contains(html, "id=\"ctxtext\"", "context must remain visible when space allows");
            Contains(html, "EventSource('/api/stream')", "compact view must retain live updates");
        }

        static void SettingsContract()
        {
            AppSettings settings = new AppSettings();
            settings.LockedSession = "test-session";
            using (SettingsForm form = new SettingsForm(settings, "ui-test.exe"))
            {
                StringBuilder labels = new StringBuilder();
                StringBuilder groups = new StringBuilder();
                CollectText(form, labels);
                CollectGroups(form, groups);
                string text = labels.ToString();
                string headings = groups.ToString();
                Contains(headings, "显示", "settings must group display controls");
                Contains(headings, "会话", "settings must group session controls");
                Contains(headings, "看板", "settings must group dashboard controls");
                Contains(headings, "启动", "settings must group startup controls");
                Contains(text, "保存", "settings must preserve Save");
                Contains(text, "取消", "settings must preserve Cancel");
                Contains(text, "端口", "settings must preserve the port control");
                Contains(text, "锁定", "settings must preserve pinned-session state");
                Assert(form.ClientSize.Width >= 480, "grouped settings need a wider readable layout");
            }
        }

        static void BarTextContract()
        {
            MethodInfo fit = typeof(BarForm).GetMethod("FitText",
                BindingFlags.NonPublic | BindingFlags.Static);
            Assert(fit != null, "native bar must expose a testable measured text-fitting helper");
            using (Font font = new Font("Consolas", 9f))
            {
                string sample = "model-session-status-details";
                int width = TextRenderer.MeasureText("model", font).Width;
                string result = (string)fit.Invoke(null, new object[] { sample, font, width });
                Assert(result.Length < sample.Length, "fitting must shorten text when it does not fit");
                Assert(result.EndsWith("…", StringComparison.Ordinal), "fitting must signal omitted text");
                Assert(TextRenderer.MeasureText(result, font).Width <= width,
                    "fitted text must stay within the available width");
            }
        }

        static void CollectGroups(Control root, StringBuilder output)
        {
            GroupBox group = root as GroupBox;
            if (group != null) output.Append(group.Text).Append('\n');
            foreach (Control child in root.Controls) CollectGroups(child, output);
        }
        static void CollectText(Control root, StringBuilder output)
        {
            if (!string.IsNullOrEmpty(root.Text)) output.Append(root.Text).Append('\n');
            foreach (Control child in root.Controls) CollectText(child, output);
        }

        static void Contains(string value, string part, string message)
        {
            if (value.IndexOf(part, StringComparison.Ordinal) < 0)
                throw new InvalidOperationException(message + " (missing " + part + ")");
        }

        static void DoesNotContain(string value, string part, string message)
        {
            if (value.IndexOf(part, StringComparison.Ordinal) >= 0)
                throw new InvalidOperationException(message + " (found " + part + ")");
        }

        static void Assert(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
        }
    }
}