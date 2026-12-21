// Entry point.
//
// Built as a winexe so double-clicking never flashes a console; CLI modes
// re-attach to the parent console to print.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace CcckyHud
{
    static class Program
    {
        [DllImport("kernel32.dll")]
        static extern IntPtr GetConsoleWindow();
        [DllImport("user32.dll")]
        static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
        const int SwHide = 0;

        const string MutexName = "Local\\cccky-codex-hud";
        const string OpenEventName = "Local\\cccky-codex-hud-open";
        const string StopEventName = "Local\\cccky-codex-hud-stop";

        static readonly string DataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "codex-usage-hud");

        [STAThread]
        static int Main(string[] args)
        {
            AppDomain.CurrentDomain.UnhandledException += delegate(object s, UnhandledExceptionEventArgs e)
            {
                LogError(e.ExceptionObject as Exception);
            };

            int parentId;
            if (args.Length == 2 && args[0] == "--after-update" && int.TryParse(args[1], out parentId) && parentId > 0)
            {
                HideConsoleForGui();
                try
                {
                    using (var parent = System.Diagnostics.Process.GetProcessById(parentId))
                        parent.WaitForExit(15000);
                }
                catch (ArgumentException) { } // Previous process has exited.
                catch (System.ComponentModel.Win32Exception) { }
                try
                {
                    string installed = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                        "Programs", "cccky-codex-hud", "cccky codex悬浮窗.exe");
                    if (string.Equals(installed, Application.ExecutablePath, StringComparison.OrdinalIgnoreCase))
                        using (var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                            @"Software\Microsoft\Windows\CurrentVersion\Uninstall\cccky-codex-hud", true))
                            if (key != null) key.SetValue("DisplayVersion", HudUpdate.Current.ToString(3));
                }
                catch (Exception ex) { Log.Line("Update display version: " + ex.Message); }
                args = new string[0];
            }

            Options o;
            try { o = Options.Parse(args); }
            catch (Exception ex)
            {
                AttachConsoleOutput();
                Console.WriteLine(ex.Message);
                return 2;
            }

            if (o.Help) { AttachConsoleOutput(); PrintHelp(); return 0; }

            if (o.Mode == "stop") return StopRunningInstance();
            if (o.Mode == "report" || o.Mode == "json" || o.Mode == "list") return RunCli(o);

            return RunGui(o);
        }

        // ---------------------------------------------------------------- CLI

        static int RunCli(Options o)
        {
            AttachConsoleOutput();
            if (o.Mode == "list")
            {
                List<RolloutFile> all = Sessions.List();
                if (all.Count == 0) { Console.WriteLine("没有找到任何 Codex 会话记录。"); return 0; }
                long now = HudState.NowMs();
                int shown = Math.Min(25, all.Count);
                for (int i = 0; i < shown; i++)
                {
                    RolloutFile r = all[i];
                    string name = Path.GetFileName(r.Path);
                    // rollout-YYYY-MM-DDTHH-MM-SS-<id8>-....jsonl
                    string id = "????????";
                    int idx = name.IndexOf("rollout-", StringComparison.Ordinal);
                    if (idx >= 0 && name.Length >= idx + 8 + 20 + 8)
                        id = name.Substring(idx + 8 + 20, 8);
                    string cwd = Sessions.PeekCwd(r.Path) ?? "?";
                    long ageSec = (now - r.MtimeMs) / 1000;
                    Console.WriteLine(id + "  " + ageSec + "s ago  " + Fmt.Tokens(r.Size) + "B  " + cwd);
                }
                return 0;
            }

            HudState state = new HudState();
            state.PinnedSession = o.Session;
            state.PinnedCwd = o.Cwd;
            state.Refresh();
            if (state.Stats == null)
            {
                Console.WriteLine("没有找到任何 Codex 会话记录。");
                return 2;
            }
            if (o.Mode == "json") Console.WriteLine(state.SnapshotJson());
            else
            {
                Console.WriteLine(Fmt.StatsLine(state.Stats, !o.NoContext));
                if (state.Stats.Model.Length > 0)
                    Console.WriteLine("模型: " + state.ModelBadge()
                        + (state.Stats.ModelProvider.Length > 0 ? "  (" + state.Stats.ModelProvider + ")" : ""));
            }
            return 0;
        }

        static int StopRunningInstance()
        {
            AttachConsoleOutput();
            try
            {
                EventWaitHandle ev = EventWaitHandle.OpenExisting(StopEventName);
                ev.Set();
                Console.WriteLine("cccky codex悬浮窗 已请求退出。");
                return 0;
            }
            catch
            {
                Console.WriteLine("cccky codex悬浮窗 当前没有在运行。");
                return 1;
            }
        }

        /// <summary>
        /// The executable is built as a console application so that stdout,
        /// stderr and redirection behave normally in CLI modes. GUI mode hides
        /// the console immediately; a GUI-subsystem build would have had no
        /// usable stdout at all, which silently swallowed `> file`.
        /// </summary>
        static void HideConsoleForGui()
        {
            try
            {
                IntPtr h = GetConsoleWindow();
                if (h != IntPtr.Zero) ShowWindow(h, SwHide);
            }
            catch { }
        }

        static void AttachConsoleOutput()
        {
            try
            {
                StreamWriter w = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false));
                w.AutoFlush = true;
                Console.SetOut(w);
                // Only retune the console codepage when we own a console; a
                // redirected stream must stay plain UTF-8 with no BOM.
                if (!Console.IsOutputRedirected) Console.OutputEncoding = new UTF8Encoding(false);
            }
            catch { }
        }

        static void PrintHelp()
        {
            Console.WriteLine("cccky codex悬浮窗 - Codex 会话用量悬浮条");
            Console.WriteLine();
            Console.WriteLine("  cccky codex悬浮窗.exe                 启动悬浮条并打开看板（已在运行则只打开看板）");
            Console.WriteLine("  cccky codex悬浮窗.exe --report        在终端打印统计行");
            Console.WriteLine("  cccky codex悬浮窗.exe --json          打印完整 JSON");
            Console.WriteLine("  cccky codex悬浮窗.exe --list          列出最近的会话");
            Console.WriteLine("  cccky codex悬浮窗.exe --stop          关闭正在运行的悬浮条");
            Console.WriteLine();
            Console.WriteLine("  --port N        看板端口，默认 8724");
            Console.WriteLine("  --anchor WHERE  TopRight | BottomRight | TopLeft | BottomLeft（默认 BottomRight）");
            Console.WriteLine("  --width N       悬浮条宽度，默认 820");
            Console.WriteLine("  --hold N        长按拖动阈值毫秒，默认 350");
            Console.WriteLine("  --session ID    固定看某个会话（id 前缀）");
            Console.WriteLine("  --cwd PATH      只看某个工作目录的会话");
            Console.WriteLine("  --no-dashboard  不启动看板服务");
            Console.WriteLine("  --tray          开机自启用：显示悬浮条但不打开浏览器");
            Console.WriteLine("  --settings      启动后直接打开设置窗口");
            Console.WriteLine();
            Console.WriteLine("  托盘图标右键可打开看板 / 显示隐藏悬浮条 / 锁定或跟随会话 / 设置 / 退出。");
        }

        // ---------------------------------------------------------------- GUI

        static int RunGui(Options o)
        {
            HideConsoleForGui();
            bool createdNew;
            Mutex mutex = new Mutex(true, MutexName, out createdNew);
            if (!createdNew)
            {
                // Already running: ask that instance to bring up the dashboard.
                try
                {
                    EventWaitHandle ev = EventWaitHandle.OpenExisting(OpenEventName);
                    ev.Set();
                }
                catch { }
                return 0;
            }

            AppSettings settings = AppSettings.Load();
            if (o.PortSet) settings.Port = o.Port;
            if (o.AnchorSet) settings.Anchor = o.Anchor;
            if (o.WidthSet) settings.Width = o.Width;
            if (o.HoldSet) settings.HoldMs = o.Hold;
            if (!string.IsNullOrEmpty(o.Session)) settings.LockedSession = o.Session;
            // --tray suppresses the browser and respects the saved visibility preference.

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            // A UI-thread exception would otherwise raise an invisible dialog and
            // look like a hang; record it instead so the cause survives the process.
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += delegate(object s, System.Threading.ThreadExceptionEventArgs e)
            {
                Log.Line("UI thread exception: " + e.Exception);
            };
            Log.Line("=== start: port=" + settings.Port + " anchor=" + settings.Anchor
                + " width=" + settings.Width + " hold=" + settings.HoldMs
                + " showBar=" + settings.ShowBar + " dashboard=" + (!o.NoDashboard)
                + " tray=" + o.Tray + " locked='" + settings.LockedSession + "'");

            HudState state = new HudState();
            state.PinnedSession = string.IsNullOrEmpty(settings.LockedSession) ? null : settings.LockedSession;
            state.PinnedCwd = o.Cwd;
            state.StartBackgroundRefresh();

            Dashboard dash = null;
            if (!o.NoDashboard)
            {
                dash = new Dashboard(state, settings.Port);
                if (!dash.Start())
                {
                    MessageBox.Show("端口 " + settings.Port + " 无法监听，看板已禁用。悬浮条仍可使用。",
                        "cccky codex悬浮窗", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    dash = null;
                }
            }

            BarForm form = new BarForm(state, settings.Port, settings.Anchor, settings.Width, settings.HoldMs);
            // A hidden form also needs a handle for WM_HOTKEY and instance commands.
            IntPtr messageHandle=form.Handle;
            HudContext ctx = new HudContext(form, dash, state, settings, Application.ExecutablePath);

            EventWaitHandle openEvent = new EventWaitHandle(false, EventResetMode.AutoReset, OpenEventName);
            EventWaitHandle stopEvent = new EventWaitHandle(false, EventResetMode.AutoReset, StopEventName);
            Thread watcher = new Thread(delegate()
            {
                WaitHandle[] handles = new WaitHandle[] { openEvent, stopEvent };
                while (true)
                {
                    int which = WaitHandle.WaitAny(handles);
                    try
                    {
                        if (which == 0) form.BeginInvoke(new MethodInvoker(ctx.OpenDashboard));
                        else { form.BeginInvoke(new MethodInvoker(ctx.Quit)); return; }
                    }
                    catch { return; }
                }
            });
            watcher.IsBackground = true;
            watcher.Start();

            // A boot-time launch (--tray) must not pop a browser window.
            if (!o.Tray) ctx.OpenDashboard();
            if (o.OpenSettings) form.BeginInvoke(new MethodInvoker(ctx.ShowSettings));

            try { Application.Run(ctx); }
            finally
            {
                Log.Line("=== exit");
                state.StopBackgroundRefresh();
                if (dash != null) dash.Stop();
                openEvent.Close();
                stopEvent.Close();
                mutex.ReleaseMutex();
            }
            return 0;
        }

        static void LogError(Exception ex)
        {
            try
            {
                if (!Directory.Exists(DataDir)) Directory.CreateDirectory(DataDir);
                File.AppendAllText(Path.Combine(DataDir, "error.log"),
                    DateTime.Now.ToString("s", CultureInfo.InvariantCulture) + "  " + ex + Environment.NewLine);
            }
            catch { }
        }
    }

    class Options
    {
        public string Mode = "gui";
        public bool Help;
        public int Port = 8724;
        public string Anchor = "BottomRight";
        public int Width = 820;
        public int Hold = 350;
        public string Session;
        public string Cwd;
        public bool NoDashboard;
        public bool NoContext;
        public bool Tray;
        public bool OpenSettings;
        // which options were actually given, so settings are only overridden on purpose
        public bool PortSet, AnchorSet, WidthSet, HoldSet;

        public static Options Parse(string[] args)
        {
            Options o = new Options();
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                switch (a)
                {
                    case "--report": o.Mode = "report"; break;
                    case "--json": o.Mode = "json"; break;
                    case "--list": o.Mode = "list"; break;
                    case "--stop": o.Mode = "stop"; break;
                    case "--help": case "-h": case "/?": o.Help = true; break;
                    case "--no-dashboard": o.NoDashboard = true; break;
                    case "--no-context": o.NoContext = true; break;
                    case "--tray": o.Tray = true; break;
                    case "--settings": o.OpenSettings = true; break;
                    case "--port":
                        if (i + 1 >= args.Length) throw new ArgumentException("--port 需要一个端口号");
                        o.Port = int.Parse(args[++i], CultureInfo.InvariantCulture);
                        o.PortSet = true;
                        break;
                    case "--anchor":
                        if (i + 1 >= args.Length) throw new ArgumentException("--anchor 需要一个位置");
                        o.Anchor = args[++i];
                        o.AnchorSet = true;
                        break;
                    case "--width":
                        if (i + 1 >= args.Length) throw new ArgumentException("--width 需要一个宽度");
                        o.Width = int.Parse(args[++i], CultureInfo.InvariantCulture);
                        o.WidthSet = true;
                        break;
                    case "--hold":
                        if (i + 1 >= args.Length) throw new ArgumentException("--hold 需要毫秒数");
                        o.Hold = int.Parse(args[++i], CultureInfo.InvariantCulture);
                        o.HoldSet = true;
                        break;
                    case "--session":
                        if (i + 1 >= args.Length) throw new ArgumentException("--session 需要一个 id");
                        o.Session = args[++i];
                        break;
                    case "--cwd":
                        if (i + 1 >= args.Length) throw new ArgumentException("--cwd 需要一个路径");
                        o.Cwd = args[++i];
                        break;
                    default:
                        throw new ArgumentException("无法识别的参数: " + a + "（用 --help 查看用法）");
                }
            }
            return o;
        }
    }
}
