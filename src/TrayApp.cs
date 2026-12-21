// Tray icon and application lifetime.
//
// A plain Application.Run(form) would force the bar visible at startup, so the
// app runs under a custom ApplicationContext instead: the bar can start hidden
// and live only in the tray.
using System;
using System.Drawing;
using System.Windows.Forms;

namespace CcckyHud
{
    public partial class HudContext : ApplicationContext
    {
        readonly BarForm _bar;
        readonly Dashboard _dash;
        readonly HudState _state;
        readonly AppSettings _settings;
        readonly string _exePath;
        readonly NotifyIcon _tray = new NotifyIcon();
        readonly Timer _tick = new Timer();
        readonly ToolStripMenuItem _toggleBar = new ToolStripMenuItem("隐藏悬浮条");
        readonly ToolStripMenuItem _lockItem = new ToolStripMenuItem("锁定当前会话");
        readonly ToolStripMenuItem _followItem = new ToolStripMenuItem("跟随当前窗口会话");
        readonly ToolStripMenuItem _autoItem = new ToolStripMenuItem("开机自动启动");
        bool _settingsOpen;

        public HudContext(BarForm bar, Dashboard dash, HudState state, AppSettings settings, string exePath)
        {
            _bar = bar;
            _dash = dash;
            _state = state;
            _settings = settings;
            _exePath = exePath;

            _bar.QuitRequested = Quit;
            _bar.UpdateRequested = delegate { CheckUpdates(true); };
            _bar.SettingsRequested = ShowSettings;
            _bar.HideRequested = delegate { SetBarVisible(false); };
            _bar.ToggleRequested = delegate { SetBarVisible(!_bar.Visible); };
            _bar.LockChanged = PersistLock;

            BuildTray();

            _tick.Interval = 2000;
            _tick.Tick += delegate { RefreshTrayText(); CheckAlert(); if (DateTime.UtcNow >= _nextCheck) CheckUpdates(false); };
            _tick.Start();

            if (_settings.ShowBar) _bar.Show(); else _bar.Hide();
            _toggleBar.Text = _settings.ShowBar ? "隐藏悬浮条" : "显示悬浮条";
            RefreshTrayText();

            // Windows hides brand-new notification icons in the overflow area, so
            // a fresh install otherwise looks like nothing happened. Write the
            // settings file here too, so the greeting really is once-only.
            if (!System.IO.File.Exists(AppSettings.File))
            {
                _settings.Save();
                _tray.BalloonTipTitle = "cccky codex悬浮窗 已在运行";
                _tray.BalloonTipText = "托盘图标在任务栏的 ^ 箭头里（Windows 默认折叠新图标）。"
                    + "右键它可打开看板、设置、锁定会话、开机自启。快捷键 Ctrl+Alt+U 显示/隐藏悬浮条。";
                _tray.ShowBalloonTip(6000);
                Log.Line("first run: balloon shown");
            }
        }

        void BuildTray()
        {
            Icon icon = null;
            try { icon = Icon.ExtractAssociatedIcon(_exePath); } catch { }
            if (icon == null) icon = SystemIcons.Application;

            _tray.Icon = icon;
            _tray.Text = "cccky codex悬浮窗";
            _tray.Visible = true;
            _tray.DoubleClick += delegate { OpenDashboard(); };

            ContextMenuStrip menu = new ContextMenuStrip();
            menu.Font = new Font("Microsoft YaHei UI", 9f);

            ToolStripMenuItem open = new ToolStripMenuItem("打开看板");
            open.Click += delegate { OpenDashboard(); };
            ToolStripMenuItem copy = new ToolStripMenuItem("复制统计行");
            copy.Click += delegate { CopyLine(); };
            _toggleBar.Click += delegate { SetBarVisible(!_bar.Visible); };
            _lockItem.Click += delegate
            {
                _state.LockToCurrent();
                PersistLock();
                UpdateLockState();
            };
            _followItem.Click += delegate
            {
                _bar.FollowWindow();
                PersistLock();
                UpdateLockState();
            };
            ToolStripMenuItem find = new ToolStripMenuItem("把悬浮条移回主屏");
            find.Click += delegate { SetBarVisible(true); _bar.MoveToVisible(); };
            ToolStripMenuItem set = new ToolStripMenuItem("设置…");
            set.Click += delegate { ShowSettings(); };
            _autoItem.CheckOnClick = false;
            _autoItem.Click += delegate
            {
                _settings.AutoStart = !_settings.AutoStart;
                _settings.ApplyAutoStart(_exePath);
                _settings.Save();
                _autoItem.Checked = _settings.AutoStart;
                Log.Line("autostart toggled: " + _settings.AutoStart);
            };
            _autoItem.Checked = _settings.AutoStart;
            ToolStripMenuItem quit = new ToolStripMenuItem("退出程序");
            quit.Click += delegate { Quit(); };

            menu.Opening+=delegate { UpdateLockState(); };
            menu.Items.Add(open);
            menu.Items.Add(copy);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(_toggleBar);
            menu.Items.Add(find);
            menu.Items.Add(_lockItem);
            menu.Items.Add(_followItem); _bar.AddOptions(menu);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(set);
            menu.Items.Add(_autoItem);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(quit);
            _tray.ContextMenuStrip = menu;
            UpdateLockState();
            Log.Line("tray icon created (menu items: " + menu.Items.Count + ")");
        }

        /// <summary>A lock chosen from a menu has to outlive the process.</summary>
        void PersistLock()
        {
            UpdateLockState();
            _settings.LockedSession = _state.PinnedSession ?? "";
            _settings.Save();
            Log.Line("lock persisted: '" + _settings.LockedSession + "'");
        }

        void UpdateLockState()
        {
            bool locked = !string.IsNullOrEmpty(_state.PinnedSession);
            _lockItem.Checked = locked;
            _followItem.Checked = !locked && !_state.FollowActivity;
            _lockItem.Enabled = !locked;
            _followItem.Enabled = locked || _state.FollowActivity;
        }

        void SetBarVisible(bool visible)
        {
            try
            {
                if (visible) _bar.Show(); else _bar.Hide();
            }
            catch (Exception ex) { Log.Line("toggle bar failed: " + ex.Message); }
            // Temporary visibility is separate from the startup checkbox.
            _toggleBar.Text = visible ? "隐藏悬浮条" : "显示悬浮条";
        }

        string watched="", phase="";
        bool open, high;
        void CheckAlert()
        {
            var v=_state.DisplaySnapshot();
            if (v.Stats==null) { watched=""; return; }
            string current=v.Stats.SessionId;
            bool near=v.Stats.ContextPercent>=90;
            string msg="";
            if (watched==current && _bar.Alerts)
            {
                if (open && !v.Live.TurnOpen && (v.Live.State=="已完成" || v.Live.State=="执行失败")) msg=v.Live.State;
                else if (v.Live.TurnOpen && phase!=v.Live.State && v.Live.State=="等待答复") msg="需要你答复";
                else if (v.Live.TurnOpen && phase!=v.Live.State && v.Live.State=="暂无新记录") msg="3 分钟没有新记录，任务可能仍在运行";
                else if (!high && near) msg="上下文占用已达到 90%";
            }
            watched=current; phase=v.Live.State; open=v.Live.TurnOpen; high=near;
            if (msg.Length>0) _tray.ShowBalloonTip(4500,"cccky · Codex",msg+"  ·  "+current.Substring(0,Math.Min(8,current.Length)),ToolTipIcon.Info);
        }

        void RefreshTrayText()
        {
            try
            {
                Stats s = _state.Stats;
                string text = "cccky codex悬浮窗";
                if (s != null)
                {
                    string rate = s.TokensPerSecond.HasValue ? Fmt.Rate(s.TokensPerSecond.Value) + " tok/s" : "— tok/s";
                    string cache = s.CacheHitPercent.HasValue
                        ? ((long)s.CacheHitPercent.Value).ToString(System.Globalization.CultureInfo.InvariantCulture) + "%" : "—";
                    string model = string.IsNullOrEmpty(s.Model) ? "" : " · " + s.Model;
                    text = rate + " · 缓存 " + cache + model;
                    if (!string.IsNullOrEmpty(_state.PinnedSession)) text = "锁定 · " + text;
                }
                // NotifyIcon.Text is capped at 63 characters and throws past it.
                if (text.Length > 62) text = text.Substring(0, 62);
                _tray.Text = text;
            }
            catch { }
        }

        public void OpenDashboard()
        {
            if (_dash == null)
            {
                MessageBox.Show("看板服务未启动（端口被占用或已用 --no-dashboard 启动）。",
                    "cccky codex悬浮窗", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            try { System.Diagnostics.Process.Start("http://127.0.0.1:" + _dash.Port + "/?v=" + HudState.NowMs()); }
            catch (Exception ex) { Log.Line("open dashboard failed: " + ex.Message); }
        }

        void CopyLine()
        {
            try
            {
                if (_state.Stats != null) Clipboard.SetText(Fmt.StatsLine(_state.Stats, true));
            }
            catch { }
        }

        public void ShowSettings()
        {
            if (_settingsOpen) return;
            _settingsOpen = true;
            try
            {
                bool showPreviously=_settings.ShowBar;
                using (SettingsForm f = new SettingsForm(_settings, _exePath))
                {
                    if (f.ShowDialog() == DialogResult.OK)
                    {
                        _state.PinnedSession = string.IsNullOrEmpty(_settings.LockedSession) ? null : _settings.LockedSession;
                        _bar.ApplySettings(_settings);
                        if(showPreviously!=_settings.ShowBar) SetBarVisible(_settings.ShowBar);
                        _autoItem.Checked = _settings.AutoStart;
                        UpdateLockState();
                        if (_dash != null && _dash.Port != _settings.Port)
                        {
                            MessageBox.Show("端口已保存为 " + _settings.Port + "，重启后生效。",
                                "cccky codex悬浮窗", MessageBoxButtons.OK, MessageBoxIcon.Information);
                        }
                    }
                }
            }
            catch (Exception ex) { Log.Line("settings dialog failed: " + ex); }
            finally { _settingsOpen = false; }
        }

        public void Quit()
        {
            if (_closing) return;
            _closing = true;
            Log.Line("quit requested");
            _tick.Stop();
            _tray.Visible = false;
            _tray.Dispose();
            if (_dash != null) _dash.Stop();
            _state.StopBackgroundRefresh();
            _bar.AllowClose = true;
            _bar.Close();
            ExitThread();
        }
    }
}
