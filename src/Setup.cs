// Installer / uninstaller.
//
// Built as a single self-contained exe: the application exe is embedded as a
// resource, so this one file is everything the user needs. It installs per-user
// (no elevation), registers a proper Add/Remove Programs entry, and uninstalls
// cleanly.
using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Windows.Forms;
using Microsoft.Win32;

namespace CcckyHud.Setup
{
    static class Setup
    {
        const string AppId = "cccky-codex-hud";
        const string AppExeName = "cccky codex悬浮窗.exe";
        const string DisplayName = "cccky codex悬浮窗";
        const string Version = "3.1.7";
        const string ResourceName = "AppExe";

        static readonly string InstallDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Programs", AppId);
        static readonly string InstalledExe = Path.Combine(InstallDir, AppExeName);
        static readonly string StartMenuDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Microsoft", "Windows", "Start Menu", "Programs");
        static readonly string DesktopDir = Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
        static readonly string DataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), AppId);
        static readonly string SettingsPath = Path.Combine(DataDir, "settings.json");
        static readonly string SetupLog = Path.Combine(DataDir, "setup.log");
        const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\" + AppId;
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string RunValue = AppId;

        [STAThread]
        static int Main(string[] args)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            if (args.Length > 0 && args[0] == "--uninstall")
                return Uninstall(args.Length > 1 && args[1] == "--keep-settings");
            // Second pass, run from %TEMP% so the install directory is not locked
            // by the very process trying to delete it.
            if (args.Length > 0 && args[0] == "--cleanup")
            {
                int waitFor = args.Length > 2 ? int.Parse(args[2], System.Globalization.CultureInfo.InvariantCulture) : 0;
                return CleanupDirectory(args[1], waitFor);
            }

            return RunWizard();
        }

        // ------------------------------------------------------------------ UI

        internal static void Round(Control c,int r)
        {
            using(var path=new System.Drawing.Drawing2D.GraphicsPath())
            {
                int w=c.Width,h=c.Height;
                path.AddArc(0,0,r,r,180,90);path.AddArc(w-r,0,r,r,270,90);
                path.AddArc(w-r,h-r,r,r,0,90);path.AddArc(0,h-r,r,r,90,90);
                path.CloseFigure();c.Region=new Region(path);
            }
        }
        static int RunWizard()
        {
            bool already = File.Exists(InstalledExe);

            using (Form f = new Form())
            {
                f.Text = DisplayName + (already ? " · 重新安装" : " · 安装");
                f.FormBorderStyle = FormBorderStyle.FixedDialog;
                f.StartPosition = FormStartPosition.CenterScreen;
                f.MaximizeBox = false;
                f.MinimizeBox = false;
                f.AutoScaleMode=AutoScaleMode.None;
                f.ClientSize = new Size(508, 308);
                f.Font = new Font("Microsoft YaHei UI", 13f, GraphicsUnit.Pixel);

                Label title = new Label();
                title.Text = "cccky Codex 悬浮窗   3.1.7";
                f.BackColor=Color.FromArgb(15,22,38);f.ForeColor=Color.White;
                using(var stream=Assembly.GetExecutingAssembly().GetManifestResourceStream("Mark"))
                using(var pic=Image.FromStream(stream))
                    f.Controls.Add(new PictureBox {Left=24,Top=22,Width=54,Height=54,Image=new Bitmap(pic),SizeMode=PictureBoxSizeMode.Zoom});
                title.Font = new Font("Microsoft YaHei UI", 19f, FontStyle.Bold, GraphicsUnit.Pixel);
                title.SetBounds(92, 31, 390, 36);
                f.Controls.Add(title);

                Label blurb = new Label();
                blurb.Text = "悬停查看任务进度，右键打开用量看板。\n会话统计在本机完成，无需配置 API Key。";
                blurb.SetBounds(24,91,455,47);
                blurb.ForeColor=Color.FromArgb(191,207,232);
                f.Controls.Add(blurb);

                Label where = new Label();
                where.Text = "安装到：" + InstallDir;
                where.SetBounds(24, 142, 463, 22);
                where.ForeColor = Color.FromArgb(159,176,205);
                f.Controls.Add(where);

                CheckBox desktop = new CheckBox();
                desktop.Text = "创建桌面快捷方式";
                desktop.Checked = true;
                desktop.SetBounds(25, 182, 260, 22);
                f.Controls.Add(desktop);

                CheckBox auto = new CheckBox();
                auto.Text = "开机自动启动（在托盘运行）";
                auto.Checked = false;
                try { using(var key=Registry.CurrentUser.OpenSubKey(RunKey)) auto.Checked=key!=null && key.GetValue(RunValue)!=null; } catch {}
                auto.SetBounds(25, 211, 310, 22);
                f.Controls.Add(auto);

                Button go = new Button();
                go.Text = already ? "重新安装" : "安装";
                go.SetBounds(380, 254, 104, 34);
                go.DialogResult = DialogResult.OK;
                f.Controls.Add(go);

                Button cancel = new Button();
                cancel.Text = "取消";
                cancel.SetBounds(270, 254, 96, 34);
                cancel.DialogResult = DialogResult.Cancel;
                f.Controls.Add(cancel);

                if (already)
                {
                    Button remove = new Button();
                    remove.Text = "卸载";
                    remove.SetBounds(24, 254, 88, 34);
                    remove.Click += delegate
                    {
                        f.DialogResult = DialogResult.Abort;
                        f.Close();
                    };
                    f.Controls.Add(remove);
                }

                foreach(Control ctrl in f.Controls)if(ctrl is Button)
                {
                    Button btn=(Button)ctrl;Round(btn,24);btn.FlatStyle=FlatStyle.Flat;btn.FlatAppearance.BorderSize=0;
                    btn.BackColor=btn==go?Color.FromArgb(121,234,217):Color.FromArgb(37,51,79);
                    btn.ForeColor=btn==go?f.BackColor:Color.White;
                }
                f.AcceptButton = go;
                f.CancelButton = cancel;

                DialogResult r = f.ShowDialog();
                if (r == DialogResult.Abort)
                {
                    Uninstall(false);
                    return 0;
                }
                if (r != DialogResult.OK) return 0;

                // Log the choices: the autostart checkbox once came back false in
                // a run where it should have been ticked, and without this there
                // was no way to tell whether the UI or the write was at fault.
                Log("install clicked: desktopShortcut=" + desktop.Checked
                    + " autoStart=" + auto.Checked);
                return Install(desktop.Checked, auto.Checked);
            }
        }

        // ------------------------------------------------------------- install

        static int Install(bool desktopShortcut, bool autoStart)
        {
            try
            {
                if (!Directory.Exists(InstallDir)) Directory.CreateDirectory(InstallDir);

                // Stop a running copy first, otherwise the file is locked.
                StopRunning();

                ExtractApp(InstalledExe, false);
                ExtractApp(Path.Combine(InstallDir, DisplayName + " 安装程序.exe"), true);

                CreateShortcut(Path.Combine(StartMenuDir, DisplayName + ".lnk"), InstalledExe, "");
                string desktopLnk = Path.Combine(DesktopDir, DisplayName + ".lnk");
                if (desktopShortcut) CreateShortcut(desktopLnk, InstalledExe, "");
                else if (File.Exists(desktopLnk)) File.Delete(desktopLnk);

                using (RegistryKey k = Registry.CurrentUser.CreateSubKey(RunKey))
                {
                    if (k != null)
                    {
                        if (autoStart)
                        {
                            k.SetValue(RunValue, "\"" + InstalledExe + "\" --tray");
                            Log("run key written");
                        }
                        else if (k.GetValue(RunValue) != null)
                        {
                            k.DeleteValue(RunValue, false);
                            Log("run key removed");
                        }
                    }
                    else Log("run key could not be opened");
                }

                // The app owns this registry value too, but it derives it from
                // settings.json -- so the file has to agree, or the app's next
                // save silently reports autostart as off and clears the key.
                SyncSettingsAutoStart(autoStart);

                WriteUninstallEntry();

                DialogResult launch = MessageBox.Show(
                    "安装完成。\n\n"
                    + "· 悬浮条会出现在主屏右下角，可长按拖动\n"
                    + "· 托盘图标在任务栏的 ^ 箭头里（Windows 默认折叠新图标）\n"
                    + "· 快捷键 Ctrl+Alt+U 显示 / 隐藏悬浮条\n\n现在启动吗？",
                    DisplayName, MessageBoxButtons.YesNo, MessageBoxIcon.Information);

                if (launch == DialogResult.Yes)
                {
                    Process.Start(new ProcessStartInfo(InstalledExe) { UseShellExecute = true });
                }
                return 0;
            }
            catch (Exception ex)
            {
                MessageBox.Show("安装失败：" + ex.Message, DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 1;
            }
        }

        /// <summary>Write the embedded application (or the installer itself) to disk.</summary>
        static void ExtractApp(string target, bool self)
        {
            Assembly asm = Assembly.GetExecutingAssembly();
            Stream src = self
                ? File.OpenRead(Assembly.GetExecutingAssembly().Location)
                : asm.GetManifestResourceStream(ResourceName);

            if (src == null)
            {
                // Fall back to a sibling file, for a build without the resource.
                string sibling = Path.Combine(Path.GetDirectoryName(asm.Location), AppExeName);
                if (self) throw new FileNotFoundException("缺少内置的程序文件");
                if (!File.Exists(sibling)) throw new FileNotFoundException("找不到 " + AppExeName);
                src = File.OpenRead(sibling);
            }

            using (src)
            using (FileStream dst = new FileStream(target, FileMode.Create, FileAccess.Write))
            {
                src.CopyTo(dst);
            }
        }

        /// <summary>
        /// Runs from a %TEMP% copy: waits for the original uninstaller to exit,
        /// then removes the install directory it was holding open.
        /// </summary>
        static int CleanupDirectory(string dir, int waitForPid)
        {
            try
            {
                if (waitForPid > 0)
                {
                    try
                    {
                        using (Process p = Process.GetProcessById(waitForPid)) p.WaitForExit(15000);
                    }
                    catch { }
                }
                for (int attempt = 0; attempt < 10; attempt++)
                {
                    try
                    {
                        if (!Directory.Exists(dir)) break;
                        Directory.Delete(dir, true);
                        break;
                    }
                    catch { System.Threading.Thread.Sleep(500); }
                }
                // Deliberately not Log(): that writes into the data directory,
                // which the uninstall just deleted -- logging there would
                // recreate it and leave the user a stray folder.
                try
                {
                    File.AppendAllText(Path.Combine(Path.GetTempPath(), AppId + "-cleanup.log"),
                        DateTime.Now.ToString("MM-dd HH:mm:ss") + "  install dir exists after delete = "
                        + Directory.Exists(dir) + Environment.NewLine);
                }
                catch { }
            }
            catch (Exception ex) { Log("cleanup failed: " + ex.Message); }

            // The temp copy cannot delete itself either; the OS clears %TEMP%.
            return 0;
        }

        static void Log(string message)
        {
            try
            {
                if (!Directory.Exists(DataDir)) Directory.CreateDirectory(DataDir);
                File.AppendAllText(SetupLog,
                    DateTime.Now.ToString("MM-dd HH:mm:ss") + "  " + message + Environment.NewLine);
            }
            catch { }
        }

        /// <summary>
        /// Keep settings.json's autoStart flag in step with the registry. The
        /// running app reads that file, so a mismatch makes the tray toggle and
        /// the actual Run entry disagree.
        /// </summary>
        static void SyncSettingsAutoStart(bool autoStart)
        {
            try
            {
                if (!Directory.Exists(DataDir)) Directory.CreateDirectory(DataDir);
                string flag = autoStart ? "true" : "false";
                string text = File.Exists(SettingsPath) ? File.ReadAllText(SettingsPath) : "";
                if (text.Trim().Length == 0)
                {
                    text = "{\n  \"port\": 8724,\n  \"anchor\": \"BottomRight\",\n  \"width\": 820,\n"
                        + "  \"holdMs\": 350,\n  \"showBar\": true,\n  \"autoStart\": " + flag
                        + ",\n  \"lockedSession\": \"\"\n}\n";
                }
                else if (System.Text.RegularExpressions.Regex.IsMatch(text, "\"autoStart\"\\s*:"))
                {
                    text = System.Text.RegularExpressions.Regex.Replace(text,
                        "\"autoStart\"\\s*:\\s*(true|false)", "\"autoStart\": " + flag);
                }
                else
                {
                    text = text.TrimEnd();
                    if (text.EndsWith("}")) text = text.Substring(0, text.Length - 1).TrimEnd().TrimEnd(',');
                    text += ",\n  \"autoStart\": " + flag + "\n}\n";
                }
                File.WriteAllText(SettingsPath, text);
                Log("settings.json autoStart -> " + flag);
            }
            catch (Exception ex) { Log("settings sync failed: " + ex.Message); }
        }

        static void CreateShortcut(string path, string target, string arguments)
        {
            Type shellType = Type.GetTypeFromProgID("WScript.Shell");
            object shell = Activator.CreateInstance(shellType);
            try
            {
                object lnk = shellType.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell,
                    new object[] { path });
                Type linkType = lnk.GetType();
                linkType.InvokeMember("TargetPath", BindingFlags.SetProperty, null, lnk, new object[] { target });
                linkType.InvokeMember("Arguments", BindingFlags.SetProperty, null, lnk, new object[] { arguments });
                linkType.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, lnk,
                    new object[] { Path.GetDirectoryName(target) });
                linkType.InvokeMember("IconLocation", BindingFlags.SetProperty, null, lnk, new object[] { target + ",0" });
                linkType.InvokeMember("Description", BindingFlags.SetProperty, null, lnk,
                    new object[] { "Codex 会话用量悬浮条与看板" });
                linkType.InvokeMember("Save", BindingFlags.InvokeMethod, null, lnk, null);
            }
            finally
            {
                if (shell != null && System.Runtime.InteropServices.Marshal.IsComObject(shell))
                    System.Runtime.InteropServices.Marshal.ReleaseComObject(shell);
            }
        }

        static void WriteUninstallEntry()
        {
            long size = 0;
            try
            {
                foreach (string file in Directory.GetFiles(InstallDir))
                    size += new FileInfo(file).Length;
            }
            catch { }

            using (RegistryKey k = Registry.CurrentUser.CreateSubKey(UninstallKey))
            {
                if (k == null) return;
                k.SetValue("DisplayName", DisplayName);
                k.SetValue("DisplayVersion", Version);
                k.SetValue("Publisher", "cccky");
                k.SetValue("InstallLocation", InstallDir);
                k.SetValue("DisplayIcon", InstalledExe);
                k.SetValue("UninstallString", "\"" + Path.Combine(InstallDir, DisplayName + " 安装程序.exe") + "\" --uninstall");
                k.SetValue("QuietUninstallString", "\"" + Path.Combine(InstallDir, DisplayName + " 安装程序.exe") + "\" --uninstall");
                k.SetValue("EstimatedSize", (int)(size / 1024), RegistryValueKind.DWord);
                k.SetValue("NoModify", 1, RegistryValueKind.DWord);
                k.SetValue("NoRepair", 1, RegistryValueKind.DWord);
            }
        }

        // ----------------------------------------------------------- uninstall

        static int Uninstall(bool keepSettings)
        {
            try
            {
                StopRunning();

                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunKey, true))
                {
                    if (k != null && k.GetValue(RunValue) != null) k.DeleteValue(RunValue, false);
                }
                Registry.CurrentUser.DeleteSubKeyTree(UninstallKey, false);

                string[] shortcuts = new string[]
                {
                    Path.Combine(StartMenuDir, DisplayName + ".lnk"),
                    Path.Combine(DesktopDir, DisplayName + ".lnk"),
                };
                foreach (string s in shortcuts)
                {
                    try { if (File.Exists(s)) File.Delete(s); } catch { }
                }

                if (!keepSettings)
                {
                    try { if (Directory.Exists(DataDir)) Directory.Delete(DataDir, true); } catch { }
                }

                MessageBox.Show("已卸载。", DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Information);

                // This exe lives inside InstallDir, so it cannot delete it while
                // running. Hand the job to a copy in %TEMP% and exit.
                try
                {
                    string temp = Path.Combine(Path.GetTempPath(),
                        AppId + "-cleanup-" + Process.GetCurrentProcess().Id + ".exe");
                    File.Copy(Assembly.GetExecutingAssembly().Location, temp, true);
                    ProcessStartInfo psi = new ProcessStartInfo(temp);
                    psi.Arguments = "--cleanup \"" + InstallDir + "\" " + Process.GetCurrentProcess().Id;
                    psi.UseShellExecute = false;
                    psi.CreateNoWindow = true;
                    Process.Start(psi);
                }
                catch (Exception ex) { Log("could not schedule directory cleanup: " + ex.Message); }

                return 0;
            }
            catch (Exception ex)
            {
                MessageBox.Show("卸载时出错：" + ex.Message, DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 1;
            }
        }

        /// <summary>Ask a running instance to exit, then wait briefly for it.</summary>
        static void StopRunning()
        {
            try
            {
                if (!File.Exists(InstalledExe)) return;
                ProcessStartInfo psi = new ProcessStartInfo(InstalledExe);
                psi.Arguments = "--stop";
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                using (Process p = Process.Start(psi)) p.WaitForExit(8000);
            }
            catch { }

            foreach (Process p in Process.GetProcesses())
            {
                try
                {
                    if (p.ProcessName.IndexOf("cccky", StringComparison.OrdinalIgnoreCase) < 0) continue;
                    if (p.Id == Process.GetCurrentProcess().Id) continue;
                    if (!p.WaitForExit(3000)) p.Kill();
                }
                catch { }
            }
            System.Threading.Thread.Sleep(500);
        }
    }
}
