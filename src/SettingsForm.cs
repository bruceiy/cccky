// Settings dialog.
//
// The controls stay wired to the same persisted settings. This only reorganizes
// the presentation; saving and restart semantics remain unchanged.
using System;
using System.Drawing;
using System.Windows.Forms;

namespace CcckyHud
{
    public class SettingsForm : Form
    {
        readonly AppSettings _settings;
        readonly NumericUpDown _port;
        readonly ComboBox _anchor;
        readonly NumericUpDown _width;
        readonly NumericUpDown _hold;
        readonly CheckBox _showBar;
        readonly CheckBox _autoStart;
        readonly Label _lockInfo;
        bool _clearLock;
        readonly string _exePath;

        static readonly string[] AnchorKeys = { "TopRight", "BottomRight", "TopLeft", "BottomLeft" };
        static readonly string[] AnchorNames = { "右上角", "右下角", "左上角", "左下角" };

        static readonly Color Canvas = Color.FromArgb(15, 22, 38);
        static readonly Color Panel = Color.FromArgb(24, 34, 56);
        static readonly Color Raised = Color.FromArgb(37, 51, 79);
        static readonly Color Line = Color.FromArgb(53, 69, 100);
        static readonly Color Foreground = Color.FromArgb(231, 236, 233);
        static readonly Color Muted = Color.FromArgb(174, 189, 214);
        static readonly Color Active = Color.FromArgb(121, 234, 217);

        public SettingsForm(AppSettings settings, string exePath)
        {
            _settings = settings;
            _exePath = exePath;

            Text = "cccky codex悬浮窗 · 设置";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            StartPosition = FormStartPosition.CenterScreen;
            MaximizeBox = false;
            MinimizeBox = false;
            ClientSize = new Size(520, 510);
            AutoScaleMode = AutoScaleMode.None;
            Font = new Font("Microsoft YaHei UI", 13f, GraphicsUnit.Pixel);
            BackColor = Canvas;
            ForeColor = Foreground;

            Label title = new Label
            {
                Text = "悬浮窗设置",
                Left = 72,
                Top = 13,
                Width = 427,
                Height = 27,
                Font = new Font("Microsoft YaHei UI", 19f, FontStyle.Bold, GraphicsUnit.Pixel),
                ForeColor = Foreground
            };
            Controls.Add(title);
            Controls.Add(new PictureBox {Left=17,Top=15,Width=43,Height=43,Image=BarForm.Mark,SizeMode=PictureBoxSizeMode.Zoom});
            Controls.Add(new Label
            {
                Text = "Ctrl + Alt + U  快速显示或隐藏悬浮窗",
                Left = 72,
                Top = 43,
                Width = 427,
                Height = 18,
                ForeColor = Muted
            });

            GroupBox display = Section("显示", 68, 142);
            AddLabel(display, "悬浮条位置", 15, 27, 92);
            _anchor = new ComboBox
            {
                Left = 111, Top = 22, Width = 119,
                DropDownStyle = ComboBoxStyle.DropDownList,
                FlatStyle = FlatStyle.Flat,
                BackColor = Raised, ForeColor = Foreground
            };
            _anchor.Items.AddRange(AnchorNames);
            _anchor.SelectedIndex = Math.Max(0, Array.IndexOf(AnchorKeys, settings.Anchor));
            display.Controls.Add(_anchor);

            AddLabel(display, "宽度", 249, 27, 52);
            _width = NumberControl(display, 305, 22, 112, 420, 1600, 20, settings.Width);

            AddLabel(display, "长按拖动", 15, 66, 92);
            _hold = NumberControl(display, 111, 61, 119, 80, 2000, 50, settings.HoldMs);
            AddLabel(display, "毫秒", 237, 66, 48);

            _showBar = new CheckBox
            {
                Text = "启动时显示悬浮条",
                Left = 15, Top = 99, Width = 430, Height = 25,
                Checked = settings.ShowBar,
                ForeColor = Foreground,
                BackColor = Panel
            };
            display.Controls.Add(_showBar);

            GroupBox session = Section("会话", 218, 76);
            _lockInfo = new Label
            {
                Left = 15, Top = 25, Width = 352, Height = 38,
                ForeColor = Muted,
                Text = string.IsNullOrEmpty(settings.LockedSession)
                    ? "默认跟随 Codex 当前窗口。可在右键菜单中切换跟随方式。"
                    : "当前锁定会话：" + settings.LockedSession
            };
            session.Controls.Add(_lockInfo);
            if (!string.IsNullOrEmpty(settings.LockedSession))
            {
                Button clear = SmallButton("取消锁定", 379, 23, 88, 27);
                clear.Click += delegate
                {
                    _clearLock = true;
                    _lockInfo.Text = "保存后将取消会话锁定。";
                    clear.Enabled = false;
                };
                session.Controls.Add(clear);
            }

            GroupBox dashboard = Section("看板", 302, 78);
            AddLabel(dashboard, "本机看板端口", 15, 27, 112);
            _port = NumberControl(dashboard, 133, 22, 112, 1024, 65535, 1, settings.Port);
            AddLabel(dashboard, "修改端口后需重启应用", 260, 27, 205);

            GroupBox startup = Section("启动", 388, 61);
            _autoStart = new CheckBox
            {
                Text = "登录 Windows 时自动启动",
                Left = 15, Top = 21, Width = 430, Height = 25,
                Checked = settings.AutoStart,
                ForeColor = Foreground,
                BackColor = Panel
            };
            startup.Controls.Add(_autoStart);

            Button save = PrimaryButton("保存", 414, 462, 90, 34);
            Button cancel = SecondaryButton("取消", 316, 462, 86, 34);
            save.DialogResult = DialogResult.OK;
            cancel.DialogResult = DialogResult.Cancel;
            save.Click += OnSave;
            Controls.Add(save);
            Controls.Add(cancel);
            AcceptButton = save;
            CancelButton = cancel;
        }

        sealed class SmoothGroup : GroupBox
        {
            protected override void OnPaint(PaintEventArgs e)
            {
                var g=e.Graphics;g.SmoothingMode=System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                g.Clear(Canvas);
                using(var path=new System.Drawing.Drawing2D.GraphicsPath())
                using(var b=new SolidBrush(Panel)){
                    int w=Width-1,h=Height-1;
                    path.AddArc(0,0,26,26,180,90);path.AddArc(w-26,0,26,26,270,90);
                    path.AddArc(w-26,h-26,26,26,0,90);path.AddArc(0,h-26,26,26,90,90);
                    path.CloseFigure();g.FillPath(b,path);
                }
                TextRenderer.DrawText(g,Text,Font,new Point(12,3),Active);
            }
        }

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
        GroupBox Section(string title, int top, int height)
        {
            GroupBox group = new SmoothGroup
            {
                Text = title,
                Left = 16,
                Top = top,
                Width = 488,
                Height = height,
                BackColor = Panel,
                ForeColor = Active,
                Font = new Font("Microsoft YaHei UI", 12f, FontStyle.Bold, GraphicsUnit.Pixel)
            };
            Controls.Add(group);
            return group;
        }

        static void AddLabel(Control parent, string text, int left, int top, int width)
        {
            parent.Controls.Add(new Label
            {
                Text = text,
                Left = left,
                Top = top,
                Width = width,
                Height = 22,
                ForeColor = Muted,
                Font = new Font("Microsoft YaHei UI", 13f, GraphicsUnit.Pixel)
            });
        }

        static NumericUpDown NumberControl(Control parent, int left, int top, int width,
            int minimum, int maximum, int increment, int value)
        {
            NumericUpDown number = new NumericUpDown
            {
                Left = left,
                Top = top,
                Width = width,
                Minimum = minimum,
                Maximum = maximum,
                Increment = increment,
                Value = Math.Max(minimum, Math.Min(maximum, value)),
                BorderStyle = BorderStyle.FixedSingle,
                BackColor = Raised,
                ForeColor = Foreground
            };
            parent.Controls.Add(number);
            return number;
        }

        static Button SmallButton(string text, int left, int top, int width, int height)
        {
            Button button = new Button
            {
                Text = text, Left = left, Top = top, Width = width, Height = height,
                FlatStyle = FlatStyle.Flat, BackColor = Raised, ForeColor = Foreground,
                UseVisualStyleBackColor = false, Font = new Font("Microsoft YaHei UI", 13f, GraphicsUnit.Pixel)
            };
            Round(button,22);button.FlatAppearance.BorderSize=0;
            button.FlatAppearance.MouseOverBackColor = Color.FromArgb(56,77,120);
            return button;
        }

        static Button PrimaryButton(string text, int left, int top, int width, int height)
        {
            Button button = SmallButton(text, left, top, width, height);
            button.BackColor = Active;
            button.ForeColor = Canvas;
            button.FlatAppearance.BorderColor = Active;
            button.FlatAppearance.MouseOverBackColor = Color.FromArgb(155, 225, 202);
            return button;
        }

        static Button SecondaryButton(string text, int left, int top, int width, int height)
        {
            return SmallButton(text, left, top, width, height);
        }

        void OnSave(object sender, EventArgs e)
        {
            _settings.Port = (int)_port.Value;
            _settings.Anchor = AnchorKeys[Math.Max(0, _anchor.SelectedIndex)];
            _settings.Width = (int)_width.Value;
            _settings.HoldMs = (int)_hold.Value;
            _settings.ShowBar = _showBar.Checked;
            _settings.AutoStart = _autoStart.Checked;
            if (_clearLock) _settings.LockedSession = "";
            _settings.ApplyAutoStart(_exePath);
            _settings.Save();
            Log.Line("settings saved: port=" + _settings.Port + " anchor=" + _settings.Anchor
                + " width=" + _settings.Width + " hold=" + _settings.HoldMs
                + " showBar=" + _settings.ShowBar + " autoStart=" + _settings.AutoStart
                + " locked='" + _settings.LockedSession + "'");
        }
    }
}