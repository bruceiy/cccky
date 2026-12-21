// The always-on-top bar.
//
// Long-press to drag: a plain click must never shift the bar, so dragging only
// arms after the left button has been held for DragHoldMs without the pointer
// wandering. Releasing disarms immediately. There is deliberately no
// double-click-to-close -- a stray click pair would kill the bar, and it also
// collides with arming a long press.
using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;

[assembly: System.Reflection.AssemblyVersion("3.1.7.0")]
namespace CcckyHud
{
    public class BarForm : Form
    {
        [DllImport("user32.dll")]
        static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int X, int Y, int cx, int cy, uint flags);
        [DllImport("user32.dll")]
        static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        static readonly IntPtr HwndTopmost = new IntPtr(-1);
        const uint SwpShowWindow = 0x0040;
        const uint SwpNoActivate = 0x0010;
        const int SwShow = 4;

        readonly HudState _state;
        readonly int _port;
        readonly int _holdMs;
        /// <summary>Pointer travel while held that counts as a deliberate drag.</summary>
        const int DragSlopPx = 12;

        readonly Font _fontSmall;
        readonly Font _fontModel;
        readonly Font _fontBig;
        readonly Color _colFg = Color.FromArgb(241, 245, 255);
        readonly Color _colDim = Color.FromArgb(166, 181, 210);
        readonly Color _colRate = Color.FromArgb(101, 231, 210);
        readonly Color _colWarn = Color.FromArgb(228, 179, 109);
        
        readonly Color _colModel = Color.FromArgb(241, 245, 255);
        readonly Color _colIdle = Color.FromArgb(166, 181, 210);
        readonly Color _colTrack = Color.FromArgb(48, 62, 91);

        readonly Timer _poll = new Timer();
        readonly Timer _press;
        bool _armed;
        Point _pressOrigin;
        Point _dragFromCursor;
        Point _dragFromForm;

        /// <summary>Raised by the bar's own menu; the tray context owns the app.</summary>
        int wide;
        const int FoldWidth=352, FoldHeight=38, OpenHeight=94;
        int Corner { get { return mini ? 7 : 10; } }
        string anchorSetting;
        readonly Timer dwell=new Timer(), motion=new Timer();
        readonly System.Diagnostics.Stopwatch elapsed=new System.Diagnostics.Stopwatch();
        Rectangle first,last;
        Bitmap fromFrame,toFrame;
        double progress;
        bool moving, pendingSmall;
        bool mini, snap, latest;
        Point? restoreMini;
        void DockEdges()
        {
            var a=Screen.FromRectangle(Bounds).WorkingArea;
            int x=Left,y=Top;
            if(snap)
            {
                if(Math.Abs(Left-a.Left)<22)x=a.Left+6;
                if(Math.Abs(Right-a.Right)<22)x=a.Right-Width-6;
                if(Math.Abs(Top-a.Top)<22)y=a.Top+6;
                if(Math.Abs(Bottom-a.Bottom)<22)y=a.Bottom-Height-6;
            }
            Location=new Point(Math.Max(a.Left,Math.Min(a.Right-Width,x)),Math.Max(a.Top,Math.Min(a.Bottom-Height,y)));
        }

        public bool AutoFold = true, Alerts = true;
        static string Pref(string name) { return Path.Combine(PosDir,name+".flag"); }
        void SetFlag(string name,bool yes)
        {
            try { Directory.CreateDirectory(PosDir); File.WriteAllText(Pref(name),yes?"1":"0"); }
            catch { Log.Line("Preference write failed"); }
        }
        bool Flag(string name,bool fallback)
        {
            try { return File.ReadAllText(Pref(name))=="1"; } catch { return fallback; }
        }
        sealed class SoftMenu : ToolStripProfessionalRenderer
        {
            static readonly Color Surface=Color.FromArgb(24,34,55);
            public SoftMenu(){RoundedEdges=false;}
            protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
            { e.Graphics.Clear(Surface); }
            protected override void OnRenderImageMargin(ToolStripRenderEventArgs e){}
            protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e){}
            protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
            { using(var p=new Pen(Color.FromArgb(50,67,97)))e.Graphics.DrawLine(p,16,3,e.Item.Width-12,3); }
            protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
            { e.TextColor=e.Item.Enabled?Color.AliceBlue:Color.SlateGray;base.OnRenderItemText(e); }
            protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
            { e.ArrowColor=Color.LightSteelBlue;base.OnRenderArrow(e); }
            protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
            {
                if(e.Item.Selected && e.Item.Enabled)
                {
                    e.Graphics.SmoothingMode=SmoothingMode.AntiAlias;
                    using(var path=RoundedPath(e.Item.Width-2,e.Item.Height,8))
                    using(var b=new SolidBrush(Color.FromArgb(49,76,128)))e.Graphics.FillPath(b,path);
                }
            }
        }
        static void StyleMenu(ToolStripDropDown menu)
        {
            menu.BackColor=Color.FromArgb(24,34,55);menu.ForeColor=Color.AliceBlue;
            menu.Renderer=new SoftMenu();
            menu.Font=new Font("Microsoft YaHei UI",13f,GraphicsUnit.Pixel);
            menu.Opening+=delegate {
                foreach(ToolStripItem item in menu.Items)if(item is ToolStripMenuItem)item.Padding=new Padding(2,5,2,5);
            };
            menu.SizeChanged+=delegate { if(menu.Width>28 && menu.Height>28)SettingsForm.Round(menu,16); };
        }
        public Action UpdateRequested;
        readonly System.Collections.Generic.List<ToolStripMenuItem> updateItems = new System.Collections.Generic.List<ToolStripMenuItem>();
        public void UpdateLabel(string label)
        {
            foreach (var item in updateItems) item.Text = label;
        }

        public void AddOptions(ContextMenuStrip menu)
        {
            var update = new ToolStripMenuItem("检查更新…");
            update.Click += delegate { if (UpdateRequested != null) UpdateRequested(); };
            updateItems.Add(update);
            menu.Items.Add(update);
            var fold = new ToolStripMenuItem("极简模式 · 悬停展开");
            var alert = new ToolStripMenuItem("当前会话提醒");
            var active = new ToolStripMenuItem("跟随最近活跃会话");
            menu.Opening += delegate {
                fold.Checked=AutoFold; alert.Checked=Alerts;
                active.Checked=_state.FollowActivity && string.IsNullOrEmpty(_state.PinnedSession);
            };
            fold.Click += delegate { AutoFold=!AutoFold; SetFlag("fold",AutoFold); ResizeBar(AutoFold); SavePosition(); };
            alert.Click += delegate { Alerts=!Alerts; SetFlag("alerts",Alerts); };
            active.Click += delegate {
                _state.FollowActivity=true; _state.Unlock(); SetFlag("active",true);
                if (LockChanged!=null) LockChanged();
            };
            var recent = new ToolStripMenuItem("选择会话并锁定");
            recent.DropDownItems.Add("读取中…");
            recent.DropDownOpening += delegate {
                while(recent.DropDownItems.Count>0) { var old=recent.DropDownItems[0]; recent.DropDownItems.RemoveAt(0); old.Dispose(); }
                foreach(var row in Sessions.List())
                {
                    string file=Path.GetFileNameWithoutExtension(row.Path);
                    if(file.Length<36) continue;
                    string id=file.Substring(file.Length-36);
                    Guid key;
                    if(!Guid.TryParse(id,out key)) continue;
                    string title=SessionNames.Title(id);
                    if(title==id || string.IsNullOrWhiteSpace(title)) title="未命名会话";
                    string caption=FitText(title,_fontSmall,230).Replace("&","&&")+"   ·   "+id.Substring(0,8);
                    var entry=new ToolStripMenuItem(caption);
                    entry.Checked=_state.PinnedSession==id;
                    entry.Click+=delegate { _state.SelectSession(id); if(LockChanged!=null) LockChanged(); };
                    recent.DropDownItems.Add(entry);
                    if(recent.DropDownItems.Count>=8) break;
                }
                if(recent.DropDownItems.Count==0) recent.DropDownItems.Add("暂无会话").Enabled=false;
            };
            var options=new ToolStripMenuItem("悬浮窗显示");
            var edges=new ToolStripMenuItem("靠近屏幕边缘时吸附");
            var rateChoice=new ToolStripMenuItem("极简模式显示最近一步速度");
            edges.Click+=delegate { snap=!snap; SetFlag("snap",snap); };
            rateChoice.Click+=delegate { latest=!latest; SetFlag("latest",latest); Invalidate(); };
            options.DropDownItems.Add(edges);options.DropDownItems.Add(rateChoice);
            options.DropDownItems.Add(new ToolStripSeparator());
            foreach(int percent in new int[]{100,90,80,70})
            {
                var item=new ToolStripMenuItem("不透明度 "+percent+"%");
                item.Click+=delegate {
                    Opacity=percent/100.0;
                    try { Directory.CreateDirectory(PosDir); File.WriteAllText(Pref("opacity"),percent.ToString()); } catch {}
                };
                options.DropDownOpening+=delegate { item.Checked=(int)Math.Round(Opacity*100)==percent; };
                options.DropDownItems.Add(item);
            }
            options.DropDownOpening+=delegate { edges.Checked=snap; rateChoice.Checked=latest; };
            menu.Items.Add(options);
            var trends=new ToolStripMenuItem("用量趋势与费用…");
            trends.Click+=delegate { OpenDashboard("#usage"); };
            StyleMenu(menu);StyleMenu(recent.DropDown);StyleMenu(options.DropDown);
            menu.Items.Insert(1,trends);
            menu.Items.Add(active); menu.Items.Add(recent); menu.Items.Add(fold); menu.Items.Add(alert);
        }
        public void FollowWindow() { _state.FollowActivity=false; SetFlag("active",false); _state.Unlock(); }
        void ResizeBar(bool small) { ResizeBarCore(small,false); }
        void ResizeBarCore(bool small,bool animate)
        {
            dwell.Stop();
            FinishMotion();
            Rectangle a=Screen.FromRectangle(Bounds).WorkingArea;
            int w=Math.Min(a.Width,small?FoldWidth:wide), h=small?FoldHeight:OpenHeight;
            int x=Left+Width/2>a.Left+a.Width/2?Right-w:Left;
            int y=Top+Height/2>a.Top+a.Height/2?Bottom-h:Top;
            if(mini && !small && AutoFold) restoreMini=Location;
            if(small && restoreMini.HasValue){x=restoreMini.Value.X;y=restoreMini.Value.Y;restoreMini=null;}
            if(!AutoFold)restoreMini=null;
            first=Bounds;
            last=new Rectangle(Math.Max(a.Left,Math.Min(x,a.Right-w)), Math.Max(a.Top,Math.Min(y,a.Bottom-h)),w,h);
            if(animate && first!=last && SystemInformation.IsMenuAnimationEnabled && !SystemInformation.TerminalServerSession)
            {
                fromFrame=Frame(first,mini);
                toFrame=Frame(last,small);
                mini=small;moving=true;progress=0;
                elapsed.Restart();motion.Start();
                return;
            }
            mini=small;Bounds=last;UpdateRegion();Invalidate();
        }
        Bitmap Frame(Rectangle r,bool small)
        {
            var bitmap=new Bitmap(r.Width,r.Height);
            using(var g=Graphics.FromImage(bitmap)){
                g.Clear(BackColor);
                RenderBar(g,r.Width,r.Height,small);
            }
            return bitmap;
        }
        void FinishMotion()
        {
            if(!moving)return;
            motion.Stop();elapsed.Stop();moving=false;
            Bounds=last;UpdateRegion();
            fromFrame.Dispose();toFrame.Dispose();fromFrame=toFrame=null;
            Invalidate();
        }
        static int Blend(int a,int b,double t){return a+(int)Math.Round((b-a)*t);}
        void MotionTick()
        {
            double t=elapsed.Elapsed.TotalMilliseconds/(mini?155:195);
            if(t>=1){FinishMotion();QueueHover();return;}
            progress=t*t*(3-2*t);
            Bounds=Rectangle.FromLTRB(Blend(first.Left,last.Left,progress),Blend(first.Top,last.Top,progress),
                Blend(first.Right,last.Right,progress),Blend(first.Bottom,last.Bottom,progress));
            UpdateRegion();Invalidate();Update();
        }
        void QueueHover()
        {
            if(!Visible || moving || !AutoFold || _armed || !_pressOrigin.IsEmpty || ContextMenuStrip.Visible)
            {dwell.Stop();return;}
            bool small=!Bounds.Contains(Cursor.Position);
            if(small==mini){dwell.Stop();return;}
            if(dwell.Enabled && pendingSmall==small)return;
            pendingSmall=small;dwell.Stop();dwell.Interval=small?390:165;dwell.Start();
        }
        void HoverTick()
        {
            dwell.Stop();
            if(Visible && AutoFold && !moving && !_armed && _pressOrigin.IsEmpty && !ContextMenuStrip.Visible &&
                pendingSmall!=mini && pendingSmall==!Bounds.Contains(Cursor.Position))
                ResizeBarCore(pendingSmall,true);
        }
        public Action QuitRequested;
        public Action SettingsRequested;
        public Action HideRequested;
        /// <summary>Ctrl+Alt+U asked for the bar to be shown/hidden.</summary>
        public Action ToggleRequested;
        /// <summary>The lock state changed and should be written to settings.</summary>
        public Action LockChanged;
        /// <summary>Only the tray's Quit may actually close the form.</summary>
        public bool AllowClose;

        // Ctrl+Alt+U toggles the bar even when it is hidden, which is the point:
        // a hidden window still owns a message queue and can receive WM_HOTKEY.
        const int HotkeyId = 0xB1C;
        const int WmHotkey = 0x0312;
        const uint ModAlt = 0x0001;
        const uint ModControl = 0x0002;
        bool _hotkeyRegistered;

        [DllImport("user32.dll")]
        static extern bool RegisterHotKey(IntPtr hWnd, int id, uint modifiers, uint vk);
        [DllImport("user32.dll")]
        static extern bool UnregisterHotKey(IntPtr hWnd, int id);

        static readonly string PosDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "codex-usage-hud");
        static readonly string PosFile = Path.Combine(PosDir, "window.json");

        public BarForm(HudState state, int port, string anchor, int width, int holdMs)
        {
            _state = state;
            _port = port;
            _holdMs = holdMs;

            string family = "Consolas";
            foreach (string candidate in new string[] { "Cascadia Mono", "Consolas", "Courier New" })
            {
                try { using (FontFamily f = new FontFamily(candidate)) { family = candidate; break; } }
                catch { }
            }
            _fontSmall = new Font("Microsoft YaHei UI", 12f, FontStyle.Regular, GraphicsUnit.Pixel);
            _fontModel = new Font("Microsoft YaHei UI", 13f, FontStyle.Bold, GraphicsUnit.Pixel);
            _fontBig = new Font(family, 21f, FontStyle.Bold, GraphicsUnit.Pixel);

            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            wide = Width = width;
            Height = OpenHeight; anchorSetting=anchor;
            BackColor = Color.FromArgb(17, 25, 43);
            Text = "cccky codex悬浮窗";
            AutoScaleMode = AutoScaleMode.None;
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint
                | ControlStyles.UserPaint, true);

            using (GraphicsPath path = RoundedPath(Width, Height, Corner))
            {
                Region = new Region(path);
            }

            Point start = AnchorPoint(anchor);
            Point saved;
            bool validSaved=TryReadSavedPosition(out saved) && IsOnAnyScreen(saved);
            if (validSaved)
                start = saved;
            if (validSaved && Flag("fold",true))
            {
                try { if (File.ReadAllText(PosFile).Contains("mini")) { Width=FoldWidth; Height=FoldHeight; mini=true; } } catch { }
            }
            Location = start;
            snap=Flag("snap",true);latest=Flag("latest",false);
            try {
                int opacity;
                if(int.TryParse(File.ReadAllText(Pref("opacity")),out opacity) && opacity>=70 && opacity<=100) Opacity=opacity/100.0;
            } catch {}
            AutoFold=Flag("fold",true); Alerts=Flag("alerts",true);
            _state.FollowActivity=Flag("active",false);
            if (!validSaved && AutoFold)
            {
                Width=FoldWidth; Height=FoldHeight; mini=true;
                Location=AnchorPoint(anchor);
            }
            ResizeBar(AutoFold);

            BuildMenu();

            _press = new Timer();
            _press.Interval = Math.Max(1, holdMs);
            _press.Tick += PressTick;

            _poll.Interval = 250;
            // The UI thread only repaints from the already-published snapshot;
            // parsing happens on the background refresher so the bar never
            // freezes (which used to look exactly like a hung application).
            motion.Interval=15;
            motion.Tick+=delegate { MotionTick(); };
            dwell.Tick+=delegate { HoverTick(); };
            MouseEnter+=delegate { QueueHover(); };
            MouseLeave+=delegate { QueueHover(); };
            _poll.Tick += delegate { if(Visible && !moving){ QueueHover(); Invalidate(); } };
            _poll.Start();

            VisibleChanged += delegate {
                if(!Visible){ dwell.Stop();FinishMotion();EndPress(false);if(AutoFold&&!mini)ResizeBar(true); }
                QueueHover();
            };
            MouseCaptureChanged += delegate {
                if(!Capture && !_pressOrigin.IsEmpty && Control.MouseButtons==MouseButtons.None) EndPress(true);
            };
            MouseDown += OnDown;
            MouseMove += OnMove;
            MouseUp += OnUp;
            FormClosing += delegate(object s, FormClosingEventArgs e)
            {
                Log.Line("bar closing: reason=" + e.CloseReason);
                // With a tray icon the bar is a view, not the app: closing it
                // should hide it and leave the HUD running.
                if (!AllowClose && e.CloseReason == CloseReason.UserClosing)
                {
                    e.Cancel = true;
                    Hide();
                    if (HideRequested != null) HideRequested();
                }
            };
            FormClosed += delegate
            {
                Log.Line("bar closed");
                _poll.Stop();
                SavePosition();
            };
        }

        Point AnchorPoint(string anchor)
        {
            Rectangle wa = Screen.PrimaryScreen.WorkingArea;
            const int margin = 16;
            int x = wa.Right - Width - margin;
            int y = wa.Bottom - Height - margin;
            if (anchor == "TopRight") y = wa.Top + margin;
            else if (anchor == "TopLeft") x = wa.Left + margin;
            else if (anchor == "BottomLeft") { x = wa.Left + margin; y = wa.Bottom - Height - margin; }
            return new Point(x, y);
        }

        static bool IsOnAnyScreen(Point p)
        {
            Rectangle r = new Rectangle(p.X, p.Y, 10, 10);
            foreach (Screen s in Screen.AllScreens) if (s.WorkingArea.IntersectsWith(r)) return true;
            return false;
        }

        static bool TryReadSavedPosition(out Point p)
        {
            p = Point.Empty;
            try
            {
                if (!File.Exists(PosFile)) return false;
                string text = File.ReadAllText(PosFile);
                int li = text.IndexOf("\"left\":", StringComparison.Ordinal);
                int ti = text.IndexOf("\"top\":", StringComparison.Ordinal);
                if (li < 0 || ti < 0) return false;
                int left = int.Parse(ReadNumber(text, li + 7), CultureInfo.InvariantCulture);
                int top = int.Parse(ReadNumber(text, ti + 6), CultureInfo.InvariantCulture);
                p = new Point(left, top);
                return true;
            }
            catch { return false; }
        }

        static string ReadNumber(string text, int start)
        {
            int end = start;
            while (end < text.Length && (char.IsDigit(text[end]) || text[end] == '-')) end++;
            return text.Substring(start, end - start);
        }

        void SavePosition()
        {
            try
            {
                if (!Directory.Exists(PosDir)) Directory.CreateDirectory(PosDir);
                Point pos=moving?last.Location:Location;
                if(AutoFold && !mini)
                {
                    Rectangle a=Screen.FromRectangle(Bounds).WorkingArea;
                    pos=restoreMini ?? new Point(Left+Width/2>a.Left+a.Width/2?Right-FoldWidth:Left,
                                                Top+Height/2>a.Top+a.Height/2?Bottom-FoldHeight:Top);
                }
                File.WriteAllText(PosFile,
                    "{\"left\":" + pos.X + ",\"top\":" + pos.Y + (AutoFold ? ",\"mini\":true}" : "}"));
            }
            catch { }
        }

        void BuildMenu()
        {
            ContextMenuStrip menu = new ContextMenuStrip();
            ToolStripMenuItem refresh = new ToolStripMenuItem("刷新");
            refresh.Click += delegate { _state.RequestRefresh(); Invalidate(); };
            ToolStripMenuItem dash = new ToolStripMenuItem("打开看板");
            dash.Click += delegate { OpenDashboard(); };
            ToolStripMenuItem copy = new ToolStripMenuItem("复制统计行");
            copy.Click += delegate
            {
                if (_state.Stats != null)
                {
                    try { Clipboard.SetText(Fmt.StatsLine(_state.Stats, true)); } catch { }
                }
            };
            ToolStripMenuItem lockItem = new ToolStripMenuItem("锁定当前会话");
            lockItem.Click += delegate
            {
                if (_state.LockToCurrent() && LockChanged != null) LockChanged();
                Invalidate();
            };
            ToolStripMenuItem follow = new ToolStripMenuItem("跟随当前窗口会话");
            follow.Click += delegate
            {
                FollowWindow();
                if (LockChanged != null) LockChanged();
                Invalidate();
            };
            ToolStripMenuItem find = new ToolStripMenuItem("移回主屏右下");
            find.Click += delegate { MoveToVisible(); };
            ToolStripMenuItem set = new ToolStripMenuItem("设置…");
            set.Click += delegate { if (SettingsRequested != null) SettingsRequested(); };
            ToolStripMenuItem hide = new ToolStripMenuItem("隐藏悬浮条");
            hide.Click += delegate { Hide(); if (HideRequested != null) HideRequested(); };
            ToolStripMenuItem quit = new ToolStripMenuItem("退出程序");
            quit.Click += delegate { if (QuitRequested != null) QuitRequested(); };
            menu.Items.Add(refresh);
            menu.Items.Add(dash);
            menu.Items.Add(copy);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(lockItem);
            menu.Items.Add(follow); AddOptions(menu);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(set);
            menu.Items.Add(find);
            menu.Items.Add(hide);
            menu.Items.Add(quit);
            ContextMenuStrip = menu;
        }

        public void MoveToVisible()
        {
            dwell.Stop();FinishMotion();
            Rectangle wa = Screen.PrimaryScreen.WorkingArea;
            restoreMini=null; Location = new Point(wa.Right - Width - 16, wa.Bottom - Height - 16);
            SavePosition();
            if (!Visible) Show();
            TopMost = true;
            Invalidate();
        }

        /// <summary>Apply live-changeable settings without recreating the window.</summary>
        public void ApplySettings(AppSettings s)
        {
            dwell.Stop();FinishMotion();
            wide=s.Width;
            _press.Interval = Math.Max(1, s.HoldMs);
            if(anchorSetting!=s.Anchor)
            {
                anchorSetting=s.Anchor;restoreMini=null;
                Width=Math.Min(Screen.PrimaryScreen.WorkingArea.Width,AutoFold?FoldWidth:wide);
                Height=AutoFold?FoldHeight:OpenHeight;
                mini=AutoFold;
                Location=AnchorPoint(s.Anchor);
            }
            ResizeBar(AutoFold);
            SavePosition();
            Invalidate();
        }

        void UpdateRegion()
        {
            using (GraphicsPath path = RoundedPath(Width, Height, Corner))
            {
                Region = new Region(path);
            }
        }

        public void OpenDashboard(string page="")
        {
            // Cache-bust the URL: opening a bare http://127.0.0.1:port/ only
            // focuses an existing tab, which would keep serving a page loaded
            // from an older build (that is how a fixed dashboard kept looking
            // broken). A changing query forces a genuinely fresh load.
            long stamp = HudState.NowMs();
            try { System.Diagnostics.Process.Start("http://127.0.0.1:" + _port + "/?v=" + stamp + page); }
            catch { }
        }

        void PressTick(object sender, EventArgs e)
        {
            _press.Stop();
            if (_pressOrigin.IsEmpty) return;
            // MouseButtons.Left is 0x100000, not 1 -- mask against the flag itself.
            bool leftDown = (Control.MouseButtons & MouseButtons.Left) == MouseButtons.Left;
            if (!leftDown) { _pressOrigin = Point.Empty; return; }
            Arm(Cursor.Position);
        }

        /// <summary>
        /// Enter drag mode. Reached two ways, because a hold-only rule proved too
        /// fussy in practice: a real hand drifts more than a few pixels while
        /// holding, which used to cancel the press and make the bar undraggable.
        ///   * the button was held for DragHoldMs, or
        ///   * the pointer moved past DragSlopPx while held (clearly a drag)
        /// A plain click does neither, so it still never moves the bar.
        /// </summary>
        void Arm(Point cursorNow)
        {
            _press.Stop();
            _armed = true;
            _dragFromCursor = cursorNow;
            _dragFromForm = Location;
            try { Cursor = Cursors.SizeAll; } catch { }
            Invalidate();
        }

        void EndPress(bool save)
        {
            _press.Stop();
            if (_armed && save) { restoreMini=null; DockEdges(); SavePosition(); }
            _armed = false;
            _pressOrigin = Point.Empty;
            try { Cursor = Cursors.Default; } catch { }
            Invalidate();
        }

        void OnDown(object sender, MouseEventArgs e)
        {
            dwell.Stop();FinishMotion();
            if (e.Button != MouseButtons.Left) return;
            _pressOrigin = Cursor.Position;
            _armed = false;
            _press.Stop();
            _press.Start();
        }

        void OnMove(object sender, MouseEventArgs e)
        {
            Point now = Cursor.Position;
            if (_armed)
            {
                // Keep the bar fully inside the virtual desktop; dragging it past
                // an edge would otherwise strand it where it cannot be grabbed.
                Rectangle vs = SystemInformation.VirtualScreen;
                int nx = _dragFromForm.X + (now.X - _dragFromCursor.X);
                int ny = _dragFromForm.Y + (now.Y - _dragFromCursor.Y);
                nx = Math.Max(vs.Left, Math.Min(nx, vs.Right - Width));
                ny = Math.Max(vs.Top, Math.Min(ny, vs.Bottom - Height));
                Location = new Point(nx, ny);
                return;
            }
            if (_pressOrigin.IsEmpty) return;
            int dx = Math.Abs(now.X - _pressOrigin.X);
            int dy = Math.Abs(now.Y - _pressOrigin.Y);
            if (dx > DragSlopPx || dy > DragSlopPx) Arm(now);
        }

        void OnUp(object sender, MouseEventArgs e)
        {
            if(e.Button==MouseButtons.Left) EndPress(true);
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            try
            {
                _hotkeyRegistered = RegisterHotKey(Handle, HotkeyId, ModControl | ModAlt | 0x4000 /* MOD_NOREPEAT */, 0x55 /* U */);
                Log.Line("hotkey Ctrl+Alt+U registered: " + _hotkeyRegistered);
            }
            catch (Exception ex) { Log.Line("hotkey registration failed: " + ex.Message); }
        }

        protected override void OnHandleDestroyed(EventArgs e)
        {
            if (_hotkeyRegistered)
            {
                try { UnregisterHotKey(Handle, HotkeyId); } catch { }
                _hotkeyRegistered = false;
            }
            base.OnHandleDestroyed(e);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WmHotkey && m.WParam.ToInt32() == HotkeyId)
            {
                if (ToggleRequested != null) ToggleRequested();
                return;
            }
            base.WndProc(ref m);
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            Invalidate();
            // A launcher that started this process hidden can leak SW_HIDE onto
            // the first window; force the bar visible and topmost.
            ShowWindow(Handle, SwShow);
            SetWindowPos(Handle, HwndTopmost, Location.X, Location.Y, Width, Height,
                SwpShowWindow | SwpNoActivate);
        }

        static GraphicsPath RoundedPath(int w, int h, int r)
        {
            GraphicsPath path = new GraphicsPath();
            int d = r * 2;
            path.AddArc(0, 0, d, d, 180, 90);
            path.AddArc(w - d - 1, 0, d, d, 270, 90);
            path.AddArc(w - d - 1, h - d - 1, d, d, 0, 90);
            path.AddArc(0, h - d - 1, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }

        const TextFormatFlags Flags = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine
            | TextFormatFlags.NoPrefix;

        static int MeasureW(string text, Font font)
        {
            return TextRenderer.MeasureText(text, font, new Size(4000, 60), Flags).Width;
        }

        static string FitText(string text, Font font, int maxWidth)
        {
            if (string.IsNullOrEmpty(text) || maxWidth <= 0) return "";
            if (MeasureW(text, font) <= maxWidth) return text;
            const string ellipsis = "…";
            if (MeasureW(ellipsis, font) > maxWidth) return "";

            int low = 0;
            int high = text.Length;
            while (low < high)
            {
                int mid = low + (high - low + 1) / 2;
                if (MeasureW(text.Substring(0, mid) + ellipsis, font) <= maxWidth) low = mid;
                else high = mid - 1;
            }
            return text.Substring(0, low) + ellipsis;
        }

        static void DrawFit(Graphics g, string text, Font font, Color color, int x, int y, int maxWidth)
        {
            string fitted = FitText(text, font, maxWidth);
            if (fitted.Length > 0) Draw(g, fitted, font, color, x, y);
        }
        static void Draw(Graphics g, string text, Font font, Color color, int x, int y)
        {
            TextRenderer.DrawText(g, text, font, new Point(x, y), color, Flags);
        }

        internal static readonly Bitmap Mark=LoadMark();
        static Bitmap LoadMark()
        {
            using(var stream=typeof(BarForm).Assembly.GetManifestResourceStream("Mark"))
            using(var pic=Image.FromStream(stream))return new Bitmap(pic);
        }
        void Meter(Graphics g,int x,int y,int w,int? percent)
        {
            using(var b=new SolidBrush(_colTrack))
            {
                g.FillRectangle(b,x,y,w,5);
                b.Color=percent>=90?Color.Salmon:percent>=80?_colWarn:_colRate;
                if(percent>0)g.FillRectangle(b,x,y,Math.Max(1,w*percent.Value/100),5);
            }
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            if(!moving){RenderBar(e.Graphics,Width,Height,mini);return;}
            // Fade between fixed layouts without scaling glyphs or reflowing columns.
            Graphics g=e.Graphics;
            g.Clear(BackColor);
            var inner=mini?last:first;
            var outer=mini?first:last;
            var small=mini?toFrame:fromFrame;
            var large=mini?fromFrame:toFrame;
            double open=mini?1-progress:progress;
            double fade=Math.Max(0,Math.Min(1,(open-0.26)/0.48));
            if(fade<1)g.DrawImageUnscaled(small,inner.Left-Left,inner.Top-Top);
            if(fade>0)using(var attr=new System.Drawing.Imaging.ImageAttributes()){
                var colors=new System.Drawing.Imaging.ColorMatrix();
                colors.Matrix33=(float)fade;
                attr.SetColorMatrix(colors);
                g.DrawImage(large,new Rectangle(outer.Left-Left,outer.Top-Top,outer.Width,outer.Height),0,0,outer.Width,outer.Height,GraphicsUnit.Pixel,attr);
            }
        }
        protected override void Dispose(bool disposing)
        {
            if(disposing){
                _poll.Dispose();motion.Dispose();dwell.Dispose();
                if(_press!=null)_press.Dispose();
                if(fromFrame!=null)fromFrame.Dispose();
                if(toFrame!=null)toFrame.Dispose();
                _fontSmall.Dispose();_fontModel.Dispose();_fontBig.Dispose();
            }
            base.Dispose(disposing);
        }
        void RenderBar(Graphics g,int Width,int Height,bool mini)
        {
            g.SmoothingMode=SmoothingMode.AntiAlias;
            g.InterpolationMode=InterpolationMode.HighQualityBicubic;
            g.TextRenderingHint=TextRenderingHint.ClearTypeGridFit;
            using(var path=RoundedPath(Width,Height,mini?7:10))
            using(var bg=new LinearGradientBrush(new Rectangle(0,0,Width,Height),Color.FromArgb(24,35,56),BackColor,18f))
            using(var edge=new Pen(_armed?_colRate:Color.FromArgb(53,72,103),1.1f))
            {g.FillPath(bg,path);g.DrawPath(edge,path);}
            g.DrawImage(Mark,mini?8:12,mini?8:6,mini?22:20,mini?22:20);
            var view=_state.DisplaySnapshot();
            Stats s=view.Stats;
            if(s==null)
            {
                string msg=string.IsNullOrEmpty(view.EmptyMessage)?"等待读取 Codex 会话…":view.EmptyMessage;
                if(!string.IsNullOrEmpty(view.IndexSummary))
                {
                    if(mini)
                    {
                        DrawFit(g,view.IndexSummary,_fontSmall,_colFg,38,10,234);
                        DrawFit(g,"索引模式",_fontSmall,_colWarn,282,10,63);
                    }
                    else
                    {
                        DrawFit(g,view.Title,_fontModel,_colFg,40,6,Width-53);
                        DrawFit(g,view.IndexSummary,_fontModel,_colRate,14,35,Width-28);
                        DrawFit(g,msg+"，仅显示本机索引 · 正在自动重试",_fontSmall,_colWarn,14,65,Width-28);
                    }
                    return;
                }
                DrawFit(g,msg,_fontSmall,_colDim,39,10,Width-51);
                if(!mini)DrawFit(g,msg.Contains("日志")?"正在自动重试，可右键切换会话。":"打开 Codex 开始任务，或右键选择会话。",_fontModel,_colFg,14,49,Width-30);
                return;
            }
            var live=view.Live;
            Color status=live.State=="暂无新记录"||live.State=="等待答复"?_colWarn:live.State=="执行失败"?Color.Salmon:live.TurnOpen?_colRate:_colDim;
            string speed=s.TokensPerSecond.HasValue?Fmt.Rate(s.TokensPerSecond.Value):"—";
            string pct=s.ContextPercent.HasValue?s.ContextPercent.Value+"%":"—";
            if(mini)
            {
                if(latest)speed=s.Trend.Count>0?Fmt.Rate(s.Trend[s.Trend.Count-1]):"—";
                DrawFit(g,string.IsNullOrEmpty(s.Model)?"Codex":s.Model,_fontModel,_colFg,38,9,103);
                DrawFit(g,live.State,_fontSmall,status,146,10,66);
                DrawFit(g,speed+" t/s",_fontModel,_colFg,214,9,76);
                Meter(g,292,16,18,s.ContextPercent);
                DrawFit(g,pct,_fontSmall,_colFg,315,10,35);
                return;
            }
            int end=Width-13,sw=Math.Min(Width/3,MeasureW(live.StatusText,_fontSmall)+18);
            string model=HudState.ModelBadge(s);
            int mw=Math.Min(Width/3,MeasureW(model,_fontModel));
            DrawFit(g,model,_fontModel,_colModel,40,6,mw);
            string title=view.Title;
            Guid guid;
            if(string.IsNullOrEmpty(title)||title==s.SessionId||Guid.TryParse(title,out guid))title=string.IsNullOrEmpty(s.SessionId)?"当前会话":s.SessionId.Substring(0,Math.Min(8,s.SessionId.Length));
            DrawFit(g,title+"  ·  "+s.Turns+" 轮",_fontSmall,_colDim,52+mw,7,end-sw-62-mw);
            using(var b=new SolidBrush(status))g.FillEllipse(b,end-sw+3,12,7,7);
            DrawFit(g,live.StatusText,_fontSmall,status,end-sw+18,7,sw-17);
            using(var p=new Pen(_colTrack))g.DrawLine(p,13,32,end,32);
            DrawFit(g,speed,_fontBig,_colFg,13,36,94);
            int cx=18+Math.Min(94,MeasureW(speed,_fontBig));
            Draw(g,"tok/s",_fontSmall,_colDim,cx,43);
            cx+=48;
            if(Width>=600)
            {
                int w=Math.Min(186,Width-486);
                double peak=1;
                foreach(double n in s.Trend)peak=Math.Max(peak,n);
                using(var p=new Pen(_colRate,2.2f))
                {
                    p.LineJoin=LineJoin.Round;p.StartCap=p.EndCap=LineCap.Round;
                    var points=new PointF[s.Trend.Count];
                    for(int i=0;i<points.Length;i++)points[i]=new PointF(cx+w*i/(float)Math.Max(1,points.Length-1),59-(float)(20*s.Trend[i]/peak));
                    if(points.Length>1)
                    {
                        using(var area=new GraphicsPath())
                        using(var shade=new LinearGradientBrush(new Point(cx,38),new Point(cx,62),Color.FromArgb(80,_colRate),Color.FromArgb(0,_colRate)))
                        {
                            area.AddLines(points);area.AddLine(points[points.Length-1],new PointF(cx+w,62));
                            area.AddLine(cx+w,62,cx,62);area.CloseFigure();g.FillPath(shade,area);
                        }
                        g.DrawLines(p,points);
                        var tip=points[points.Length-1];
                        using(var b=new SolidBrush(_colRate))g.FillEllipse(b,tip.X-2.5f,tip.Y-2.5f,5,5);
                    }
                }
                cx+=w+26;
            }
            int remaining=end-cx;
            int step=Math.Min(150,Math.Max(64,(remaining-106)/2));
            string delay=s.TtftMedianMs.HasValue?Fmt.Duration(s.TtftMedianMs.Value):"—";
            DrawFit(g,"首字 "+delay,_fontSmall,_colFg,cx,42,step-4);
            DrawFit(g,"缓存 "+(s.CacheHitPercent.HasValue?s.CacheHitPercent+"%":"—"),_fontSmall,_colFg,cx+step,42,step-4);
            int start=cx+step*2;
            Draw(g,"上下文",_fontSmall,_colDim,start,42);
            int label=end-MeasureW(pct,_fontSmall);
            if(label-start>57)Meter(g,start+44,48,label-start-52,s.ContextPercent);
            DrawFit(g,pct,_fontSmall,_colFg,label,42,end-label+1);
            string effective=s.EffectiveTokensPerSecond.HasValue?Fmt.Rate(s.EffectiveTokensPerSecond.Value)+" t/s":"—";
            DrawFit(g,"含等待 "+effective+"     ·     "+s.Steps+" 步     ·     上下文 "+(s.ContextUsed<0?"—":s.ContextUsed.ToString("N0")+" / "+s.ContextWindow.ToString("N0")),_fontSmall,_colDim,14,68,Width-28);
        }
    }
}
