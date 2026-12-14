using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

[assembly: System.Reflection.AssemblyTitle("Codex 额度续跑")]
[assembly: System.Reflection.AssemblyDescription("在 Codex 用量重置后自动续跑原会话的 Windows 小工具")]
[assembly: System.Reflection.AssemblyVersion("1.0.0.0")]
[assembly: System.Reflection.AssemblyFileVersion("1.0.0.0")]

namespace CodexQuotaResume
{
    public sealed class AppConfig
    {
        public string resetAtLocal { get; set; }
        public int bufferMinutes { get; set; }
        public string threadId { get; set; }
        public string threadTitle { get; set; }
        public string prompt { get; set; }
        public string cwd { get; set; }
        public string codexPath { get; set; }
        public bool armed { get; set; }
        public bool preventSleep { get; set; }
        public bool bypassApprovals { get; set; }
        public bool closeCodexBeforeResume { get; set; }

        public AppConfig()
        {
            // Public defaults are intentionally generic: nothing is armed until the user
            // picks a task, a working directory and a future time, then clicks Save.
            resetAtLocal = DateTime.Now.AddHours(1).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + ":00";
            bufferMinutes = 1;
            threadId = "";
            threadTitle = "";
            prompt = "额度已重置。请先检查现有文件和进度，接着中断的地方继续完成原来的任务；不要重复已完成的工作。";
            cwd = "";
            codexPath = Program.FindDefaultCodexPath();
            armed = false;
            preventSleep = true;
            bypassApprovals = true;
            closeCodexBeforeResume = true;
        }
    }

    public sealed class AppState
    {
        public string scheduleKey { get; set; }
        public bool fired { get; set; }
        public string lastFiredLocal { get; set; }
        public string lastRunStartedLocal { get; set; }
        public string lastFinishedLocal { get; set; }
        public string lastRunSource { get; set; }
        public string lastRunLogFile { get; set; }
        public int lastExitCode { get; set; }
        public string lastResult { get; set; }
        public string lastMessage { get; set; }

        public AppState()
        {
            scheduleKey = "";
            fired = false;
            lastFiredLocal = "";
            lastRunStartedLocal = "";
            lastFinishedLocal = "";
            lastRunSource = "";
            lastRunLogFile = "";
            lastExitCode = int.MinValue;
            lastResult = "";
            lastMessage = "";
        }
    }

    public sealed class SessionItem
    {
        public string id;
        public string name;
        public DateTime updated;

        public override string ToString()
        {
            return updated.ToString("MM-dd HH:mm") + "  " + Shorten(name, 26);
        }

        private static string Shorten(string value, int max)
        {
            if (string.IsNullOrEmpty(value)) return "(未命名)";
            string oneLine = value.Replace("\r", " ").Replace("\n", " ").Trim();
            if (oneLine.Length <= max) return oneLine;
            return oneLine.Substring(0, max - 1) + "…";
        }
    }

    internal static class JsonStore
    {
        private static readonly JavaScriptSerializer Serializer = CreateSerializer();

        private static JavaScriptSerializer CreateSerializer()
        {
            JavaScriptSerializer serializer = new JavaScriptSerializer();
            serializer.MaxJsonLength = 2 * 1024 * 1024;
            return serializer;
        }

        public static T Load<T>(string path, T fallback) where T : class
        {
            try
            {
                if (!File.Exists(path)) return fallback;
                string text = File.ReadAllText(path, Encoding.UTF8);
                if (string.IsNullOrWhiteSpace(text)) return fallback;
                T value = Serializer.Deserialize<T>(text);
                return value ?? fallback;
            }
            catch
            {
                return fallback;
            }
        }

        public static void Save<T>(string path, T value)
        {
            string json = Serializer.Serialize(value);
            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, json, new UTF8Encoding(false));
            try
            {
                if (File.Exists(path)) File.Replace(tmp, path, null);
                else File.Move(tmp, path);
            }
            catch
            {
                File.Copy(tmp, path, true);
                try { File.Delete(tmp); } catch { }
            }
        }

        public static Dictionary<string, object> ParseObject(string json)
        {
            try
            {
                return Serializer.Deserialize<Dictionary<string, object>>(json);
            }
            catch
            {
                return null;
            }
        }
    }

    internal static class NativeMethods
    {
        public const uint ES_CONTINUOUS = 0x80000000;
        public const uint ES_SYSTEM_REQUIRED = 0x00000001;

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern uint SetThreadExecutionState(uint esFlags);

        [DllImport("user32.dll")]
        public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        public static extern bool SetForegroundWindow(IntPtr hWnd);

        public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")]
        public static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);

        [DllImport("user32.dll")]
        public static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern int GetWindowTextW(IntPtr hWnd, StringBuilder text, int count);

        [DllImport("user32.dll")]
        public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

        [DllImport("user32.dll")]
        public static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern IntPtr OpenProcess(uint desiredAccess, bool inheritHandle, uint processId);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool TerminateProcess(IntPtr processHandle, uint exitCode);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool CloseHandle(IntPtr handle);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool QueryFullProcessImageNameW(IntPtr processHandle, uint flags, StringBuilder exeName, ref uint size);
    }

    internal static class UiDrawing
    {
        public static GraphicsPath Rounded(RectangleF rect, float radius)
        {
            GraphicsPath path = new GraphicsPath();
            float diameter = Math.Min(radius * 2f, Math.Min(rect.Width, rect.Height));
            if (diameter <= 0.1f)
            {
                path.AddRectangle(rect);
                return path;
            }
            float r = diameter / 2f;
            path.AddArc(rect.X, rect.Y, diameter, diameter, 180, 90);
            path.AddArc(rect.Right - diameter, rect.Y, diameter, diameter, 270, 90);
            path.AddArc(rect.Right - diameter, rect.Bottom - diameter, diameter, diameter, 0, 90);
            path.AddArc(rect.X, rect.Bottom - diameter, diameter, diameter, 90, 90);
            path.CloseFigure();
            return path;
        }
    }

    public sealed class CardPanel : Panel
    {
        public Color BorderColor = Color.FromArgb(228, 232, 242);
        public int CornerRadius = 16;

        public CardPanel()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = Color.White;
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (Width > 1 && Height > 1)
            {
                using (GraphicsPath path = UiDrawing.Rounded(new RectangleF(0, 0, Width, Height), CornerRadius))
                {
                    Region old = Region;
                    Region = new Region(path);
                    if (old != null) old.Dispose();
                }
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            if (Width < 3 || Height < 3) return;
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (GraphicsPath path = UiDrawing.Rounded(new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f), CornerRadius))
            using (Pen pen = new Pen(BorderColor, 1f))
            {
                e.Graphics.DrawPath(pen, path);
            }
        }
    }

    public sealed class RoundButton : Button
    {
        public Color FillColor = Color.White;
        public Color HoverColor = Color.FromArgb(243, 244, 251);
        public Color PressedColor = Color.FromArgb(229, 231, 246);
        public Color BorderColor = Color.FromArgb(220, 224, 238);
        public Color TextColor = Color.FromArgb(36, 39, 64);
        private bool hovered;
        private bool pressed;

        public RoundButton()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                     ControlStyles.SupportsTransparentBackColor, true);
            FlatStyle = FlatStyle.Flat;
            FlatAppearance.BorderSize = 0;
            BackColor = Color.Transparent;
            Cursor = Cursors.Hand;
            UseVisualStyleBackColor = false;
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (Width > 1 && Height > 1)
            {
                using (GraphicsPath path = UiDrawing.Rounded(new RectangleF(0, 0, Width, Height), Math.Min(10, Height / 2f)))
                {
                    Region old = Region;
                    Region = new Region(path);
                    if (old != null) old.Dispose();
                }
            }
        }

        protected override void OnPaint(PaintEventArgs pevent)
        {
            Graphics g = pevent.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Color fill = Enabled ? (pressed ? PressedColor : (hovered ? HoverColor : FillColor)) : Color.FromArgb(232, 234, 240);
            Color fg = Enabled ? TextColor : Color.FromArgb(154, 160, 176);
            Color border = Enabled ? BorderColor : Color.FromArgb(232, 234, 240);
            RectangleF rect = new RectangleF(0.5f, 0.5f, Width - 1f, Height - 1f);
            using (GraphicsPath path = UiDrawing.Rounded(rect, Math.Min(10, Height / 2f)))
            using (SolidBrush brush = new SolidBrush(fill))
            {
                g.FillPath(brush, path);
                if (border.A > 0)
                {
                    using (Pen pen = new Pen(border, 1f)) g.DrawPath(pen, path);
                }
            }
            TextRenderer.DrawText(g, Text, Font, ClientRectangle, fg,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
                TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
            if (Focused && ShowFocusCues)
            {
                Rectangle focusRect = new Rectangle(5, 5, Width - 11, Height - 11);
                ControlPaint.DrawFocusRectangle(g, focusRect, fg, fill);
            }
        }

        protected override void OnMouseEnter(EventArgs e) { hovered = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hovered = false; pressed = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnMouseDown(MouseEventArgs mevent) { pressed = true; Invalidate(); base.OnMouseDown(mevent); }
        protected override void OnMouseUp(MouseEventArgs mevent) { pressed = false; Invalidate(); base.OnMouseUp(mevent); }
        protected override void OnEnabledChanged(EventArgs e) { Invalidate(); base.OnEnabledChanged(e); }
    }

    public sealed class PillLabel : Label
    {
        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (Width > 1 && Height > 1)
            {
                using (GraphicsPath path = UiDrawing.Rounded(new RectangleF(0, 0, Width, Height), Height / 2f))
                {
                    Region old = Region;
                    Region = new Region(path);
                    if (old != null) old.Dispose();
                }
            }
        }
    }

    public sealed class GradientHeader : Panel
    {
        public GradientHeader()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            if (Width <= 0 || Height <= 0) return;
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (LinearGradientBrush brush = new LinearGradientBrush(ClientRectangle,
                Color.FromArgb(24, 27, 62), Color.FromArgb(70, 52, 135), 0f))
            {
                e.Graphics.FillRectangle(brush, ClientRectangle);
            }
            using (SolidBrush glow = new SolidBrush(Color.FromArgb(15, 255, 255, 255)))
            {
                e.Graphics.FillEllipse(glow, Width - 430, -190, 520, 520);
                e.Graphics.FillEllipse(glow, Width - 640, 24, 250, 250);
                e.Graphics.FillEllipse(glow, 370, 66, 140, 140);
            }
        }
    }

    public sealed class LogoControl : Control
    {
        public LogoControl()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                     ControlStyles.SupportsTransparentBackColor, true);
            BackColor = Color.Transparent;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            RectangleF box = new RectangleF(2, 2, Width - 4, Height - 4);
            using (GraphicsPath path = UiDrawing.Rounded(box, 14))
            using (LinearGradientBrush brush = new LinearGradientBrush(box,
                Color.FromArgb(139, 126, 255), Color.FromArgb(84, 88, 247), 45f))
            using (Pen edge = new Pen(Color.FromArgb(90, 255, 255, 255), 1.2f))
            {
                g.FillPath(brush, path);
                g.DrawPath(edge, path);
            }
            float cx = Width / 2f;
            float cy = Height / 2f;
            Color ink = Color.White;
            using (Pen ring = new Pen(ink, 3.2f))
            {
                ring.StartCap = LineCap.Round;
                ring.EndCap = LineCap.Round;
                g.DrawArc(ring, cx - 13f, cy - 13f, 26f, 26f, -75f, 315f);
                g.DrawLine(ring, cx + 0.5f, cy - 8.5f, cx + 0.5f, cy);
                g.DrawLine(ring, cx + 0.5f, cy, cx + 7f, cy + 4f);
            }
            using (SolidBrush dot = new SolidBrush(Color.FromArgb(92, 246, 179)))
            {
                g.FillEllipse(dot, cx + 10f, cy - 16f, 6f, 6f);
            }
        }
    }

    public sealed class MainForm : Form
    {
        private const string FontName = "Microsoft YaHei UI";
        private static readonly Color BgColor = Color.FromArgb(243, 245, 251);
        private static readonly Color InkColor = Color.FromArgb(31, 35, 58);
        private static readonly Color MutedColor = Color.FromArgb(108, 114, 139);
        private static readonly Color AccentColor = Color.FromArgb(84, 88, 247);
        private static readonly Color AccentDark = Color.FromArgb(60, 64, 212);
        private static readonly Color AccentSoft = Color.FromArgb(238, 240, 255);
        private static readonly Color BorderColor = Color.FromArgb(226, 230, 242);
        private static readonly Color SuccessColor = Color.FromArgb(20, 128, 92);
        private static readonly Color WarningColor = Color.FromArgb(180, 83, 9);
        private static readonly Color DangerColor = Color.FromArgb(185, 28, 28);
        private static readonly Encoding Utf8NoBom = new UTF8Encoding(false);
        private static readonly object FileLogLock = new object();

        private readonly string _dataDir;
        private readonly string _configPath;
        private readonly string _statePath;
        private readonly string _logDir;
        private readonly EventWaitHandle _showEvent;
        private AppConfig _config;
        private AppState _state;
        private RegisteredWaitHandle _showWait;
        private bool _loading;
        private bool _running;
        private bool _starting;
        private bool _exiting;
        private bool _wakeHeld;
        private bool _trayHintShown;
        private bool _loadFallback;
        private Process _process;
        private DateTime _runStarted;
        private string _runStartedLocal = "";
        private string _activeLogPath = "";
        private string _selectedTaskTitle = "";
        private System.Windows.Forms.Timer _timer;
        private NotifyIcon _tray;
        private ToolStripMenuItem _trayPauseItem;
        private ContextMenuStrip _trayMenu;
        private readonly List<Control> _editable = new List<Control>();

        private GradientHeader _header;
        private Label _subtitle;
        private PillLabel _statusPill;
        private DateTimePicker _datePicker;
        private NumericUpDown _numericBuffer;
        private CheckBox _chkPreventSleep;
        private Label _lblTargetBig;
        private Label _lblCountdownCaption;
        private Label _lblCountdown;
        private Label _lblCountdownSub;
        private Label _lblTaskTitle;
        private ComboBox _comboTasks;
        private RoundButton _btnRefreshTasks;
        private TextBox _txtThreadId;
        private TextBox _txtPrompt;
        private TextBox _txtCwd;
        private RoundButton _btnBrowseCwd;
        private TextBox _txtCodex;
        private RoundButton _btnBrowseCodex;
        private CheckBox _chkBypass;
        private CheckBox _chkAutoClose;
        private Label _lblBypassHint;
        private LinkLabel _linkOpenLogs;
        private Label _lblRunSummary;
        private TextBox _logBox;
        private Label _lblDirty;
        private RoundButton _btnRunNow;
        private RoundButton _btnPause;
        private RoundButton _btnSave;

        public MainForm(string dataDir, EventWaitHandle showEvent)
        {
            _dataDir = dataDir;
            _configPath = Path.Combine(_dataDir, "config.json");
            _statePath = Path.Combine(_dataDir, "state.json");
            _logDir = Path.Combine(_dataDir, "logs");
            _showEvent = showEvent;
            Directory.CreateDirectory(_dataDir);
            Directory.CreateDirectory(_logDir);

            LoadPersisted();
            ConfigureForm();
            BuildUi();
            BindConfigToUi();
            RefreshRecentTasks();
            _activeLogPath = ChooseActiveLogPath();
            LoadLogTail();
            InitTray();
            RefreshTaskHeading();
            RefreshPreview();
            RefreshDynamicUi(DateTime.Now);

            _timer = new System.Windows.Forms.Timer();
            _timer.Interval = 500;
            _timer.Tick += delegate { OnTimerTick(); };
            _timer.Start();

            AppendLog("[app] 程序已启动。" + DescribeSchedule(), true);
            if (_loadFallback) AppendLog("[app] 配置文件无法读取，本次使用了默认设置。", true);
            if (_config.armed && !_state.fired && GetTarget(_config) != DateTime.MinValue && DateTime.Now >= GetTarget(_config))
            {
                AppendLog("[app] 计划时间已过且本次尚未执行，将立即补跑一次。", true);
            }
        }

        private void LoadPersisted()
        {
            bool configExists = File.Exists(_configPath);
            _config = JsonStore.Load<AppConfig>(_configPath, null);
            _loadFallback = configExists && (_config == null);
            if (_config == null) _config = new AppConfig();

            string key = ScheduleKey(_config);
            AppState stored = JsonStore.Load<AppState>(_statePath, null);
            if (stored == null || !string.Equals(stored.scheduleKey, key, StringComparison.Ordinal))
            {
                _state = new AppState();
                _state.scheduleKey = key;
            }
            else
            {
                _state = stored;
            }
            if (string.IsNullOrEmpty(_state.lastResult)) _state.lastResult = "";
            if (_state.lastResult == "running")
            {
                _state.lastResult = "unknown";
                _state.lastMessage = "上次运行时程序被关闭，无法确认结束状态；需要用“立即续跑”重试。";
                _state.lastFinishedLocal = FormatLocal(DateTime.Now);
            }
            if (!configExists)
            {
                try { JsonStore.Save(_configPath, _config); } catch { }
            }
            try { JsonStore.Save(_statePath, _state); } catch { }
        }

        private void ConfigureForm()
        {
            Text = "Codex 额度续跑";
            ClientSize = new Size(1040, 760);
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = BgColor;
            Font = new Font(FontName, 9f, FontStyle.Regular);
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            MinimizeBox = true;
            // The manifest intentionally leaves the process DPI-unaware so Windows scales
            // the complete 1040x760 layout as one unit. This avoids mixed scaling of
            // runtime-created containers at 125%-200% display scaling.
            AutoScaleMode = AutoScaleMode.None;
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
            KeyPreview = true;
        }

        private static Label AddLabel(Control parent, string text, float size, FontStyle style, Color color,
            int x, int y, int width, int height, ContentAlignment align)
        {
            Label label = new Label();
            label.Text = text;
            label.Font = new Font(FontName, size, style);
            label.ForeColor = color;
            label.BackColor = parent.BackColor;
            label.AutoSize = false;
            label.UseMnemonic = false;
            label.TextAlign = align;
            label.Location = new Point(x, y);
            label.Size = new Size(width, height);
            parent.Controls.Add(label);
            return label;
        }

        private static Label AddLabel(Control parent, string text, float size, FontStyle style, Color color,
            int x, int y, int width, int height)
        {
            return AddLabel(parent, text, size, style, color, x, y, width, height, ContentAlignment.MiddleLeft);
        }

        private static Panel AddDivider(Control parent, int x, int y, int width)
        {
            Panel line = new Panel();
            line.BackColor = BorderColor;
            line.Location = new Point(x, y);
            line.Size = new Size(width, 1);
            line.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            parent.Controls.Add(line);
            return line;
        }

        private RoundButton MakeButton(string text, Color fill, Color hover, Color pressed, Color textColor,
            Color borderColor, int width, int height)
        {
            RoundButton button = new RoundButton();
            button.Text = text;
            button.Font = new Font(FontName, 9.25f, FontStyle.Bold);
            button.FillColor = fill;
            button.HoverColor = hover;
            button.PressedColor = pressed;
            button.BorderColor = borderColor;
            button.TextColor = textColor;
            button.Size = new Size(width, height);
            button.UseMnemonic = false;
            return button;
        }

        private void BuildUi()
        {
            Panel root = new Panel();
            root.Dock = DockStyle.Fill;
            root.BackColor = BgColor;
            Controls.Add(root);

            // Add Fill first, then Top/Bottom; WinForms docks the later-added controls first
            // and gives the Fill panel the remaining middle space.
            Panel body = new Panel();
            body.Dock = DockStyle.Fill;
            body.BackColor = BgColor;
            root.Controls.Add(body);

            _header = new GradientHeader();
            _header.Dock = DockStyle.Top;
            _header.Height = 104;
            root.Controls.Add(_header);

            LogoControl logo = new LogoControl();
            logo.Location = new Point(24, 25);
            logo.Size = new Size(54, 54);
            _header.Controls.Add(logo);

            Label titleLabel = AddLabel(_header, "Codex 额度续跑", 20f, FontStyle.Bold, Color.White, 93, 15, 640, 39);
            titleLabel.BackColor = Color.Transparent;

            _subtitle = AddLabel(_header, "重置后自动续跑 · 本机后台执行，不绕过额度", 9.5f, FontStyle.Regular,
                Color.FromArgb(213, 218, 248), 94, 57, 700, 24);
            _subtitle.BackColor = Color.Transparent;

            _statusPill = new PillLabel();
            _statusPill.AutoSize = false;
            _statusPill.TextAlign = ContentAlignment.MiddleCenter;
            _statusPill.Font = new Font(FontName, 9f, FontStyle.Bold);
            _statusPill.UseMnemonic = false;
            _statusPill.Location = new Point(1040 - 24 - 194, 34);
            _statusPill.Size = new Size(194, 36);
            _statusPill.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            _statusPill.BackColor = Color.FromArgb(38, 190, 132);
            _statusPill.ForeColor = Color.White;
            _header.Controls.Add(_statusPill);

            Panel footer = new Panel();
            footer.Dock = DockStyle.Bottom;
            footer.Height = 66;
            footer.BackColor = Color.White;
            root.Controls.Add(footer);

            Panel leftStack = new Panel();
            leftStack.Location = new Point(20, 16);
            leftStack.Size = new Size(396, 562);
            leftStack.BackColor = BgColor;
            leftStack.Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left;
            body.Controls.Add(leftStack);

            Panel rightStack = new Panel();
            rightStack.Location = new Point(432, 16);
            rightStack.Size = new Size(588, 562);
            rightStack.BackColor = BgColor;
            rightStack.Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
            body.Controls.Add(rightStack);

            BuildTimeCard(leftStack, 0, 0, 396, 342, AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right);
            BuildCountdownCard(leftStack, 0, 352, 396, 210, AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right);
            BuildTaskCard(rightStack, 0, 0, 588, 358, AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right);
            BuildLogCard(rightStack, 0, 368, 588, 194, AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right);
            BuildFooter(footer);

            Resize += delegate { UpdateHeaderPillRegion(); };
        }

        private void BuildTimeCard(Panel parent, int x, int y, int width, int height, AnchorStyles anchor)
        {
            CardPanel card = new CardPanel();
            card.Location = new Point(x, y);
            card.Size = new Size(width, height);
            card.Anchor = anchor;
            parent.Controls.Add(card);

            AddLabel(card, "01  续跑时间", 11.5f, FontStyle.Bold, InkColor, 20, 15, 320, 27);
            AddLabel(card, "额度重置时间（本机时间）", 9f, FontStyle.Regular, MutedColor, 20, 47, 330, 22);

            _datePicker = new DateTimePicker();
            _datePicker.Format = DateTimePickerFormat.Custom;
            _datePicker.CustomFormat = "yyyy-MM-dd  HH:mm";
            _datePicker.Font = new Font(FontName, 12.25f, FontStyle.Regular);
            _datePicker.Location = new Point(20, 70);
            _datePicker.Size = new Size(352, 32);
            _datePicker.CalendarForeColor = InkColor;
            _datePicker.CalendarTitleBackColor = AccentColor;
            _datePicker.CalendarTitleForeColor = Color.White;
            _datePicker.ValueChanged += delegate { OnFieldChanged(); };
            card.Controls.Add(_datePicker);

            AddLabel(card, "时区 Asia/Shanghai · 使用这台电脑的本地时间", 8.25f, FontStyle.Regular, MutedColor, 20, 110, 352, 20);
            AddDivider(card, 20, 138, 352);

            AddLabel(card, "重置后延迟", 9f, FontStyle.Regular, InkColor, 20, 150, 90, 22);
            _numericBuffer = new NumericUpDown();
            _numericBuffer.Minimum = 0;
            _numericBuffer.Maximum = 1440;
            _numericBuffer.Font = new Font(FontName, 11f, FontStyle.Regular);
            _numericBuffer.Location = new Point(20, 174);
            _numericBuffer.Size = new Size(76, 30);
            _numericBuffer.TextAlign = HorizontalAlignment.Center;
            _numericBuffer.BorderStyle = BorderStyle.FixedSingle;
            _numericBuffer.ValueChanged += delegate { OnFieldChanged(); };
            card.Controls.Add(_numericBuffer);
            AddLabel(card, "分钟  ·  1 = 重置后 1 分钟续跑", 9f, FontStyle.Regular, MutedColor, 106, 178, 266, 24);

            _chkPreventSleep = new CheckBox();
            _chkPreventSleep.Text = "等待时阻止电脑自动睡眠";
            _chkPreventSleep.Font = new Font(FontName, 9f, FontStyle.Regular);
            _chkPreventSleep.ForeColor = InkColor;
            _chkPreventSleep.BackColor = Color.White;
            _chkPreventSleep.AutoSize = false;
            _chkPreventSleep.Location = new Point(20, 215);
            _chkPreventSleep.Size = new Size(352, 25);
            _chkPreventSleep.CheckedChanged += delegate { OnFieldChanged(); };
            card.Controls.Add(_chkPreventSleep);

            AddDivider(card, 20, 249, 352);
            AddLabel(card, "预计自动续跑", 9f, FontStyle.Regular, MutedColor, 20, 258, 200, 21);
            _lblTargetBig = AddLabel(card, "2026-12-15 02:51:00", 14.25f, FontStyle.Bold, AccentColor, 20, 279, 352, 32);
            AddLabel(card, "修改后点“保存并启用”生效", 8.25f, FontStyle.Regular, MutedColor, 20, 314, 352, 18);

            _editable.Add(_datePicker);
            _editable.Add(_numericBuffer);
            _editable.Add(_chkPreventSleep);
        }

        private void BuildCountdownCard(Panel parent, int x, int y, int width, int height, AnchorStyles anchor)
        {
            CardPanel card = new CardPanel();
            card.Location = new Point(x, y);
            card.Size = new Size(width, height);
            card.Anchor = anchor;
            parent.Controls.Add(card);

            _lblCountdownCaption = AddLabel(card, "距离自动续跑", 9.25f, FontStyle.Regular, MutedColor, 20, 14, 352, 22);
            _lblCountdownCaption.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

            _lblCountdown = AddLabel(card, "00:00:00", 31f, FontStyle.Bold, InkColor, 20, 32, 352, 58);
            _lblCountdown.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

            _lblCountdownSub = AddLabel(card, "", 9f, FontStyle.Regular, MutedColor, 20, 94, 352, 42);
            _lblCountdownSub.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

            Panel note = new Panel();
            note.BackColor = AccentSoft;
            note.Location = new Point(20, 148);
            note.Size = new Size(352, 44);
            note.Anchor = AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
            card.Controls.Add(note);
            Label noteLabel = AddLabel(note, "关闭窗口后仍在系统托盘计时，到点自动续跑", 9f, FontStyle.Bold,
                AccentDark, 12, 4, 328, 36, ContentAlignment.MiddleLeft);
            noteLabel.Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
        }

        private void BuildTaskCard(Panel parent, int x, int y, int width, int height, AnchorStyles anchor)
        {
            CardPanel card = new CardPanel();
            card.Location = new Point(x, y);
            card.Size = new Size(width, height);
            card.Anchor = anchor;
            parent.Controls.Add(card);

            AddLabel(card, "02  要续跑的 Codex 任务", 11.5f, FontStyle.Bold, InkColor, 20, 15, 380, 27);

            AddLabel(card, "最近任务", 9f, FontStyle.Regular, MutedColor, 20, 54, 86, 26);
            _comboTasks = new ComboBox();
            _comboTasks.DropDownStyle = ComboBoxStyle.DropDownList;
            _comboTasks.FlatStyle = FlatStyle.Flat;
            _comboTasks.Font = new Font(FontName, 9.25f, FontStyle.Regular);
            _comboTasks.Location = new Point(110, 52);
            _comboTasks.Size = new Size(388, 30);
            _comboTasks.IntegralHeight = false;
            _comboTasks.MaxDropDownItems = 10;
            _comboTasks.SelectedIndexChanged += delegate { OnRecentTaskSelected(); };
            card.Controls.Add(_comboTasks);

            _btnRefreshTasks = MakeButton("刷新", Color.White, Color.FromArgb(244, 245, 252), Color.FromArgb(232, 234, 248),
                InkColor, BorderColor, 68, 30);
            _btnRefreshTasks.Font = new Font(FontName, 8.75f, FontStyle.Regular);
            _btnRefreshTasks.Location = new Point(504, 52);
            _btnRefreshTasks.Click += delegate { RefreshRecentTasks(); };
            card.Controls.Add(_btnRefreshTasks);

            AddLabel(card, "会话 ID", 9f, FontStyle.Regular, MutedColor, 20, 91, 86, 26);
            _txtThreadId = new TextBox();
            _txtThreadId.Font = new Font("Consolas", 9.5f, FontStyle.Regular);
            _txtThreadId.Location = new Point(110, 90);
            _txtThreadId.Size = new Size(462, 27);
            _txtThreadId.BorderStyle = BorderStyle.FixedSingle;
            _txtThreadId.TextChanged += delegate { OnThreadIdEdited(); };
            card.Controls.Add(_txtThreadId);

            AddLabel(card, "续跑提示词", 9f, FontStyle.Regular, MutedColor, 20, 131, 86, 26);
            _txtPrompt = new TextBox();
            _txtPrompt.Font = new Font(FontName, 9.25f, FontStyle.Regular);
            _txtPrompt.Location = new Point(110, 126);
            _txtPrompt.Size = new Size(462, 54);
            _txtPrompt.Multiline = true;
            _txtPrompt.AcceptsReturn = true;
            _txtPrompt.ScrollBars = ScrollBars.Vertical;
            _txtPrompt.BorderStyle = BorderStyle.FixedSingle;
            _txtPrompt.TextChanged += delegate { OnFieldChanged(); };
            card.Controls.Add(_txtPrompt);

            AddLabel(card, "工作目录", 9f, FontStyle.Regular, MutedColor, 20, 192, 86, 26);
            _txtCwd = new TextBox();
            _txtCwd.Font = new Font(FontName, 9f, FontStyle.Regular);
            _txtCwd.Location = new Point(110, 187);
            _txtCwd.Size = new Size(390, 27);
            _txtCwd.BorderStyle = BorderStyle.FixedSingle;
            _txtCwd.TextChanged += delegate { OnFieldChanged(); };
            card.Controls.Add(_txtCwd);

            _btnBrowseCwd = MakeButton("选择…", Color.White, Color.FromArgb(244, 245, 252), Color.FromArgb(232, 234, 248),
                InkColor, BorderColor, 68, 30);
            _btnBrowseCwd.Font = new Font(FontName, 8.75f, FontStyle.Regular);
            _btnBrowseCwd.Location = new Point(504, 186);
            _btnBrowseCwd.Click += delegate { BrowseCwd(); };
            card.Controls.Add(_btnBrowseCwd);

            AddLabel(card, "Codex 程序", 9f, FontStyle.Regular, MutedColor, 20, 228, 86, 26);
            _txtCodex = new TextBox();
            _txtCodex.Font = new Font(FontName, 8.75f, FontStyle.Regular);
            _txtCodex.Location = new Point(110, 223);
            _txtCodex.Size = new Size(390, 27);
            _txtCodex.BorderStyle = BorderStyle.FixedSingle;
            _txtCodex.TextChanged += delegate { OnFieldChanged(); };
            card.Controls.Add(_txtCodex);

            _btnBrowseCodex = MakeButton("选择…", Color.White, Color.FromArgb(244, 245, 252), Color.FromArgb(232, 234, 248),
                InkColor, BorderColor, 68, 30);
            _btnBrowseCodex.Font = new Font(FontName, 8.75f, FontStyle.Regular);
            _btnBrowseCodex.Location = new Point(504, 222);
            _btnBrowseCodex.Click += delegate { BrowseCodex(); };
            card.Controls.Add(_btnBrowseCodex);

            _chkBypass = new CheckBox();
            _chkBypass.Text = "以原任务的完全访问权限续跑（免审批 / 无沙盒）";
            _chkBypass.Font = new Font(FontName, 9f, FontStyle.Regular);
            _chkBypass.ForeColor = InkColor;
            _chkBypass.BackColor = Color.White;
            _chkBypass.AutoSize = false;
            _chkBypass.Location = new Point(110, 251);
            _chkBypass.Size = new Size(470, 24);
            _chkBypass.CheckedChanged += delegate { OnFieldChanged(); };
            card.Controls.Add(_chkBypass);

            _chkAutoClose = new CheckBox();
            _chkAutoClose.Text = "到点时自动关闭正在占用会话的 Codex 桌面应用";
            _chkAutoClose.Font = new Font(FontName, 9f, FontStyle.Regular);
            _chkAutoClose.ForeColor = InkColor;
            _chkAutoClose.BackColor = Color.White;
            _chkAutoClose.AutoSize = false;
            _chkAutoClose.Location = new Point(110, 277);
            _chkAutoClose.Size = new Size(470, 24);
            _chkAutoClose.CheckedChanged += delegate { OnFieldChanged(); };
            card.Controls.Add(_chkAutoClose);

            _lblBypassHint = AddLabel(card,
                "“完全访问”沿用原任务设置（免审批、无沙盒），取消后使用 Codex 默认权限。自动关闭只关闭 Codex，不保留未发送的草稿；不想关闭就取消勾选并提前退出 Codex。",
                8.25f, FontStyle.Regular, MutedColor, 20, 303, 552, 48);
            _lblBypassHint.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

            _editable.Add(_comboTasks);
            _editable.Add(_btnRefreshTasks);
            _editable.Add(_txtThreadId);
            _editable.Add(_txtPrompt);
            _editable.Add(_txtCwd);
            _editable.Add(_btnBrowseCwd);
            _editable.Add(_txtCodex);
            _editable.Add(_btnBrowseCodex);
            _editable.Add(_chkBypass);
            _editable.Add(_chkAutoClose);
        }

        private void BuildLogCard(Panel parent, int x, int y, int width, int height, AnchorStyles anchor)
        {
            CardPanel card = new CardPanel();
            card.Location = new Point(x, y);
            card.Size = new Size(width, height);
            card.Anchor = anchor;
            parent.Controls.Add(card);

            _lblTaskTitle = AddLabel(card, "运行记录", 11.5f, FontStyle.Bold, InkColor, 20, 15, 300, 27);
            _linkOpenLogs = new LinkLabel();
            _linkOpenLogs.Text = "打开日志文件夹";
            _linkOpenLogs.Font = new Font(FontName, 8.75f, FontStyle.Regular);
            _linkOpenLogs.LinkColor = AccentDark;
            _linkOpenLogs.ActiveLinkColor = AccentColor;
            _linkOpenLogs.LinkBehavior = LinkBehavior.HoverUnderline;
            _linkOpenLogs.TextAlign = ContentAlignment.MiddleRight;
            _linkOpenLogs.AutoSize = false;
            _linkOpenLogs.UseMnemonic = false;
            _linkOpenLogs.Location = new Point(432, 17);
            _linkOpenLogs.Size = new Size(130, 22);
            _linkOpenLogs.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            _linkOpenLogs.LinkClicked += delegate { OpenLogFolder(); };
            card.Controls.Add(_linkOpenLogs);

            _lblRunSummary = AddLabel(card, "尚无执行记录", 9f, FontStyle.Regular, MutedColor, 20, 46, 542, 23);
            _lblRunSummary.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

            _logBox = new TextBox();
            _logBox.Multiline = true;
            _logBox.ReadOnly = true;
            _logBox.BorderStyle = BorderStyle.None;
            _logBox.BackColor = Color.FromArgb(247, 248, 253);
            _logBox.ForeColor = Color.FromArgb(63, 69, 92);
            _logBox.Font = new Font(FontName, 8.75f, FontStyle.Regular);
            _logBox.Location = new Point(20, 75);
            _logBox.Size = new Size(542, 110);
            _logBox.ScrollBars = ScrollBars.Vertical;
            _logBox.WordWrap = true;
            _logBox.MaxLength = 220000;
            _logBox.Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
            card.Controls.Add(_logBox);
        }

        private void BuildFooter(Panel footer)
        {
            Panel line = new Panel();
            line.BackColor = BorderColor;
            line.Dock = DockStyle.Top;
            line.Height = 1;
            footer.Controls.Add(line);

            AddLabel(footer, "关闭窗口 = 留在系统托盘，到点仍会续跑", 8.75f, FontStyle.Regular, MutedColor, 24, 12, 390, 22);

            LinkLabel exitLink = new LinkLabel();
            exitLink.Text = "退出程序";
            exitLink.Font = new Font(FontName, 8.5f, FontStyle.Regular);
            exitLink.LinkColor = MutedColor;
            exitLink.ActiveLinkColor = InkColor;
            exitLink.LinkBehavior = LinkBehavior.HoverUnderline;
            exitLink.AutoSize = true;
            exitLink.Location = new Point(24, 38);
            exitLink.LinkClicked += delegate { TryExitApplication(); };
            footer.Controls.Add(exitLink);

            _lblDirty = AddLabel(footer, "● 有未保存的修改", 8.5f, FontStyle.Bold, WarningColor, 104, 37, 240, 22);
            _lblDirty.Visible = false;

            _btnRunNow = MakeButton("立即续跑", Color.White, Color.FromArgb(244, 245, 253), Color.FromArgb(232, 234, 248),
                AccentDark, Color.FromArgb(196, 199, 235), 104, 38);
            _btnRunNow.Location = new Point(672, 14);
            _btnRunNow.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            _btnRunNow.Click += delegate { RunNow(); };
            footer.Controls.Add(_btnRunNow);

            _btnPause = MakeButton("暂停", Color.White, Color.FromArgb(244, 245, 252), Color.FromArgb(232, 234, 248),
                InkColor, BorderColor, 82, 38);
            _btnPause.Location = new Point(786, 14);
            _btnPause.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            _btnPause.Click += delegate { TogglePause(); };
            footer.Controls.Add(_btnPause);

            _btnSave = MakeButton("保存并启用", AccentColor, Color.FromArgb(73, 77, 232), AccentDark,
                Color.White, Color.Transparent, 132, 38);
            _btnSave.Location = new Point(884, 14);
            _btnSave.Click += delegate { SaveAndEnable(); };
            footer.Controls.Add(_btnSave);

            _editable.Add(_btnRunNow);
            _editable.Add(_btnPause);
            _editable.Add(_btnSave);
        }

        private void InitTray()
        {
            _trayMenu = new ContextMenuStrip();
            _trayMenu.Font = new Font(FontName, 9f, FontStyle.Regular);
            ToolStripMenuItem openItem = new ToolStripMenuItem("打开主窗口");
            openItem.Font = new Font(FontName, 9f, FontStyle.Bold);
            openItem.Click += delegate { ShowFromTray(); };
            _trayMenu.Items.Add(openItem);
            ToolStripMenuItem runItem = new ToolStripMenuItem("立即续跑…");
            runItem.Click += delegate { ShowFromTray(); BeginInvoke(new MethodInvoker(RunNow)); };
            _trayMenu.Items.Add(runItem);
            _trayPauseItem = new ToolStripMenuItem("暂停计划");
            _trayPauseItem.Click += delegate { BeginInvoke(new MethodInvoker(TogglePause)); };
            _trayMenu.Items.Add(_trayPauseItem);
            ToolStripMenuItem logsItem = new ToolStripMenuItem("打开日志文件夹");
            logsItem.Click += delegate { OpenLogFolder(); };
            _trayMenu.Items.Add(logsItem);
            _trayMenu.Items.Add(new ToolStripSeparator());
            ToolStripMenuItem exitItem = new ToolStripMenuItem("退出程序");
            exitItem.Click += delegate { BeginInvoke(new MethodInvoker(TryExitApplication)); };
            _trayMenu.Items.Add(exitItem);

            _tray = new NotifyIcon();
            _tray.Icon = Icon ?? SystemIcons.Application;
            _tray.Text = "Codex 额度续跑";
            _tray.ContextMenuStrip = _trayMenu;
            _tray.Visible = true;
            _tray.DoubleClick += delegate { ShowFromTray(); };
        }

        private void BindConfigToUi()
        {
            _loading = true;
            try
            {
                DateTime reset;
                if (TryParseReset(_config.resetAtLocal, out reset))
                    _datePicker.Value = reset;
                else
                    _datePicker.Value = DateTime.Now.AddMinutes(5);
                int buffer = Math.Max(0, Math.Min(1440, _config.bufferMinutes));
                _numericBuffer.Value = buffer;
                _chkPreventSleep.Checked = _config.preventSleep;
                _txtThreadId.Text = _config.threadId ?? "";
                _txtPrompt.Text = _config.prompt ?? "";
                _txtCwd.Text = _config.cwd ?? "";
                _txtCodex.Text = _config.codexPath ?? "";
                _chkBypass.Checked = _config.bypassApprovals;
                _chkAutoClose.Checked = _config.closeCodexBeforeResume;
                _selectedTaskTitle = _config.threadTitle ?? "";
                RefreshTaskHeading();
            }
            finally
            {
                _loading = false;
            }
        }

        private void RefreshTaskHeading()
        {
            string title = string.IsNullOrWhiteSpace(_config.threadTitle) ? "Codex 任务" : _config.threadTitle;
            if (title.Length > 30) title = title.Substring(0, 29) + "…";
            _subtitle.Text = "重置后自动续跑  ·  " + title.Replace("\r", " ").Replace("\n", " ");
        }

        private void OnFieldChanged()
        {
            if (_loading) return;
            RefreshPreview();
            UpdateDirtyIndicator();
        }

        private void OnThreadIdEdited()
        {
            if (_loading) return;
            string id = _txtThreadId.Text.Trim();
            string found = "";
            foreach (object obj in _comboTasks.Items)
            {
                SessionItem item = obj as SessionItem;
                if (item != null && string.Equals(item.id, id, StringComparison.OrdinalIgnoreCase))
                {
                    found = item.name;
                    break;
                }
            }
            _selectedTaskTitle = found;
            OnFieldChanged();
        }

        private DateTime PickerResetValue()
        {
            DateTime value = _datePicker.Value;
            return new DateTime(value.Year, value.Month, value.Day, value.Hour, value.Minute, value.Second, DateTimeKind.Unspecified);
        }

        private void RefreshPreview()
        {
            DateTime reset = PickerResetValue();
            DateTime target = reset.AddMinutes((double)_numericBuffer.Value);
            _lblTargetBig.Text = target.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
            UpdateDirtyIndicator();
        }

        private bool IsDirty()
        {
            DateTime picker = PickerResetValue();
            string pickerText = picker.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
            string savedReset = _config.resetAtLocal ?? "";
            if (!string.Equals(pickerText, savedReset, StringComparison.Ordinal)) return true;
            if ((int)_numericBuffer.Value != _config.bufferMinutes) return true;
            if (_chkPreventSleep.Checked != _config.preventSleep) return true;
            if ((_txtThreadId.Text ?? "").Trim() != (_config.threadId ?? "").Trim()) return true;
            if ((_txtPrompt.Text ?? "").Trim() != (_config.prompt ?? "").Trim()) return true;
            if ((_txtCwd.Text ?? "").Trim() != (_config.cwd ?? "").Trim()) return true;
            if ((_txtCodex.Text ?? "").Trim() != (_config.codexPath ?? "").Trim()) return true;
            if (_chkBypass.Checked != _config.bypassApprovals) return true;
            if (_chkAutoClose.Checked != _config.closeCodexBeforeResume) return true;
            return false;
        }

        private void UpdateDirtyIndicator()
        {
            if (_lblDirty == null || _running || _starting) return;
            _lblDirty.Visible = IsDirty();
        }

        private AppConfig ReadConfigFromForm()
        {
            AppConfig c = new AppConfig();
            DateTime v = PickerResetValue();
            v = new DateTime(v.Year, v.Month, v.Day, v.Hour, v.Minute, 0, DateTimeKind.Unspecified);
            c.resetAtLocal = v.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
            c.bufferMinutes = (int)_numericBuffer.Value;
            c.preventSleep = _chkPreventSleep.Checked;
            c.threadId = (_txtThreadId.Text ?? "").Trim();
            c.prompt = (_txtPrompt.Text ?? "").Trim();
            c.cwd = (_txtCwd.Text ?? "").Trim();
            c.codexPath = (_txtCodex.Text ?? "").Trim();
            c.bypassApprovals = _chkBypass.Checked;
            c.closeCodexBeforeResume = _chkAutoClose.Checked;
            c.armed = true;
            string title = _selectedTaskTitle;
            if (string.IsNullOrWhiteSpace(title))
            {
                foreach (object obj in _comboTasks.Items)
                {
                    SessionItem item = obj as SessionItem;
                    if (item != null && string.Equals(item.id, c.threadId, StringComparison.OrdinalIgnoreCase))
                    {
                        title = item.name;
                        break;
                    }
                }
            }
            c.threadTitle = string.IsNullOrWhiteSpace(title) ? "Codex 会话 " + ShortenId(c.threadId) : title.Trim();
            return c;
        }

        private void SaveAndEnable()
        {
            if (_running || _starting) return;
            AppConfig candidate = ReadConfigFromForm();
            string error;
            if (!ValidateConfig(candidate, out error))
            {
                MessageBox.Show(this, error, "无法保存", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            DateTime target = GetTarget(candidate);
            string newKey = ScheduleKey(candidate);
            bool sameSchedule = string.Equals(newKey, _state.scheduleKey, StringComparison.Ordinal);
            DateTime now = DateTime.Now;
            if (target <= now && !(sameSchedule && _state.fired))
            {
                MessageBox.Show(this,
                    "预计续跑时间已经过去：\r\n" + FormatLocal(target) +
                    "\r\n\r\n请把“额度重置时间”改到未来；如果要马上续跑，请点“立即续跑”。",
                    "时间已过去", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            candidate.armed = true;
            if (!sameSchedule)
            {
                AppState fresh = new AppState();
                fresh.scheduleKey = newKey;
                _state = fresh;
            }
            _config = candidate;
            try
            {
                JsonStore.Save(_configPath, _config);
                JsonStore.Save(_statePath, _state);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "保存配置失败：\r\n" + ex.Message, "保存失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }
            _loading = true;
            BindFieldsOnly();
            _loading = false;
            RefreshRecentTasks();
            RefreshTaskHeading();
            RefreshPreview();
            RefreshDynamicUi(DateTime.Now);
            AppendLog("[app] 已保存并启用计划。" + DescribeSchedule(), true);
            if (sameSchedule && _state.fired)
            {
                MessageBox.Show(this,
                    "这个时间点的自动续跑已经执行过，本次保存不会再次发送。\r\n如需重新安排，请修改时间后保存；如需重试，请点“立即续跑”。",
                    "本次计划已执行", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
        }

        private void BindFieldsOnly()
        {
            DateTime reset;
            if (TryParseReset(_config.resetAtLocal, out reset)) _datePicker.Value = reset;
            _numericBuffer.Value = Math.Max(0, Math.Min(1440, _config.bufferMinutes));
            _chkPreventSleep.Checked = _config.preventSleep;
            _txtThreadId.Text = _config.threadId ?? "";
            _txtPrompt.Text = _config.prompt ?? "";
            _txtCwd.Text = _config.cwd ?? "";
            _txtCodex.Text = _config.codexPath ?? "";
            _chkBypass.Checked = _config.bypassApprovals;
            _chkAutoClose.Checked = _config.closeCodexBeforeResume;
            _selectedTaskTitle = _config.threadTitle ?? "";
        }

        private void TogglePause()
        {
            if (_running || _starting) return;
            if (_config.armed)
            {
                _config.armed = false;
                try { JsonStore.Save(_configPath, _config); }
                catch (Exception ex) { MessageBox.Show(this, "保存失败：" + ex.Message, "暂停失败", MessageBoxButtons.OK, MessageBoxIcon.Error); return; }
                AppendLog("[app] 自动续跑计划已暂停（修改已保存的时间仍会在下一步保存）。", true);
                RefreshDynamicUi(DateTime.Now);
            }
            else
            {
                string error;
                if (!ValidateConfig(_config, out error))
                {
                    MessageBox.Show(this, error, "无法启用", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                DateTime target = GetTarget(_config);
                if (!_state.fired && target <= DateTime.Now)
                {
                    DialogResult answer = MessageBox.Show(this,
                        "当前时间已超过计划续跑时间，启用后会立即续跑一次。\r\n继续吗？",
                        "启用并立即补跑", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2);
                    if (answer != DialogResult.Yes) return;
                }
                _config.armed = true;
                try { JsonStore.Save(_configPath, _config); }
                catch (Exception ex) { MessageBox.Show(this, "保存失败：" + ex.Message, "启用失败", MessageBoxButtons.OK, MessageBoxIcon.Error); return; }
                AppendLog("[app] 自动续跑计划已启用。" + DescribeSchedule(), true);
                RefreshDynamicUi(DateTime.Now);
                OnTimerTick();
            }
        }

        private void RunNow()
        {
            if (_running || _starting) return;
            string error;
            if (!ValidateConfig(_config, out error))
            {
                MessageBox.Show(this, error, "无法续跑", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            string notice = IsDirty() ? "\r\n\r\n提示：表单中还有未保存的修改，本次会使用已保存的设置。" : "";
            string lockNotice = _config.closeCodexBeforeResume
                ? "\r\n如 Codex 桌面应用正在占用该会话，会先自动关闭 Codex 以释放会话锁。"
                : "\r\n未启用自动关闭 Codex；如 Codex 正占用该会话，续跑会失败。";
            string text = "将立即续跑已保存的 Codex 任务：\r\n\r\n" +
                          "任务：" + (_config.threadTitle ?? "") + "\r\n" +
                          "会话：" + _config.threadId + "\r\n" +
                          "目录：" + _config.cwd + "\r\n\r\n" +
                          "这会马上向该会话发送续跑提示词，但不会取消原定时的续跑。" + lockNotice + notice +
                          "\r\n\r\n继续吗？";
            DialogResult answer = MessageBox.Show(this, text, "立即续跑", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2);
            if (answer != DialogResult.Yes) return;
            DateTime now = DateTime.Now;
            DateTime target = GetTarget(_config);
            bool dueNow = _config.armed && !_state.fired && target != DateTime.MinValue && now >= target;
            StartRun(dueNow);
        }

        private void BrowseCwd()
        {
            using (FolderBrowserDialog dialog = new FolderBrowserDialog())
            {
                dialog.Description = "选择 Codex 任务的工作目录";
                dialog.ShowNewFolderButton = false;
                string current = (_txtCwd.Text ?? "").Trim();
                if (Directory.Exists(current)) dialog.SelectedPath = current;
                if (dialog.ShowDialog(this) == DialogResult.OK) _txtCwd.Text = dialog.SelectedPath;
            }
        }

        private void BrowseCodex()
        {
            using (OpenFileDialog dialog = new OpenFileDialog())
            {
                dialog.Title = "选择 codex.exe";
                dialog.Filter = "Codex 可执行文件 (codex.exe)|codex.exe|可执行文件 (*.exe)|*.exe";
                dialog.CheckFileExists = true;
                string current = (_txtCodex.Text ?? "").Trim();
                if (File.Exists(current)) dialog.InitialDirectory = Path.GetDirectoryName(current);
                if (dialog.ShowDialog(this) == DialogResult.OK) _txtCodex.Text = dialog.FileName;
            }
        }

        private void OpenLogFolder()
        {
            try
            {
                Directory.CreateDirectory(_logDir);
                Process.Start(new ProcessStartInfo("explorer.exe", "\"" + _logDir + "\"") { UseShellExecute = false });
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "无法打开日志文件夹：\r\n" + ex.Message, "打开失败", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private void TryExitApplication()
        {
            if (_running || _starting)
            {
                ShowFromTray();
                MessageBox.Show(this,
                    "Codex 正在续跑中，请等待当前进程结束再退出本工具。\r\n\r\n关闭窗口本身不会中断续跑；退出程序会停止日志接收。",
                    "正在续跑", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            _exiting = true;
            Close();
        }

        private void RefreshRecentTasks()
        {
            string wantedId = _loading ? (_config.threadId ?? "") : (_txtThreadId.Text ?? "").Trim();
            List<SessionItem> recent = ReadRecentSessions();
            _loading = true;
            try
            {
                _comboTasks.Items.Clear();
                foreach (SessionItem item in recent) _comboTasks.Items.Add(item);
                for (int i = 0; i < _comboTasks.Items.Count; i++)
                {
                    SessionItem item = (SessionItem)_comboTasks.Items[i];
                    if (string.Equals(item.id, wantedId, StringComparison.OrdinalIgnoreCase))
                    {
                        _comboTasks.SelectedIndex = i;
                        if (!_running)
                        {
                            if (_selectedTaskTitle.Length == 0) _selectedTaskTitle = item.name;
                        }
                        break;
                    }
                }
            }
            finally
            {
                _loading = false;
            }
            // First run: offer the newest Codex session as a convenience. The user still
            // has to choose a working directory and click "Save and enable".
            if (string.IsNullOrWhiteSpace(wantedId) && string.IsNullOrWhiteSpace(_txtThreadId.Text) &&
                _comboTasks.Items.Count > 0)
            {
                _comboTasks.SelectedIndex = 0;
                OnRecentTaskSelected();
            }
        }

        private static List<SessionItem> ReadRecentSessions()
        {
            List<SessionItem> result = new List<SessionItem>();
            try
            {
                string idx = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex", "session_index.jsonl");
                if (!File.Exists(idx)) return result;
                string[] lines = File.ReadAllLines(idx, Encoding.UTF8);
                HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (int i = lines.Length - 1; i >= 0 && result.Count < 12; i--)
                {
                    if (string.IsNullOrWhiteSpace(lines[i])) continue;
                    Dictionary<string, object> obj = JsonStore.ParseObject(lines[i]);
                    if (obj == null) continue;
                    string id = GetString(obj, "id");
                    string name = GetString(obj, "thread_name");
                    string updated = GetString(obj, "updated_at");
                    if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(name)) continue;
                    if (string.Equals(name, "Guardian review", StringComparison.OrdinalIgnoreCase)) continue;
                    if (!seen.Add(id)) continue;
                    DateTime when;
                    if (!DateTime.TryParse(updated, CultureInfo.InvariantCulture,
                        DateTimeStyles.RoundtripKind, out when)) when = DateTime.MinValue;
                    if (when.Kind == DateTimeKind.Utc) when = when.ToLocalTime();
                    SessionItem item = new SessionItem();
                    item.id = id;
                    item.name = name;
                    item.updated = when;
                    result.Add(item);
                }
            }
            catch { }
            return result;
        }

        private static string GetString(Dictionary<string, object> obj, string key)
        {
            object value;
            if (obj.TryGetValue(key, out value) && value != null) return Convert.ToString(value, CultureInfo.InvariantCulture);
            return "";
        }

        private void OnRecentTaskSelected()
        {
            if (_loading) return;
            SessionItem item = _comboTasks.SelectedItem as SessionItem;
            if (item == null) return;
            _loading = true;
            _txtThreadId.Text = item.id;
            _selectedTaskTitle = item.name;
            _loading = false;
            OnFieldChanged();
        }

        private void OnTimerTick()
        {
            if (_loading || _exiting || _starting) return;
            DateTime now = DateTime.Now;
            if (_running)
            {
                UpdateWakeGuard();
                RefreshDynamicUi(now);
                return;
            }
            if (_config.armed && !_state.fired)
            {
                DateTime target = GetTarget(_config);
                if (target != DateTime.MinValue && now >= target)
                {
                    StartRun(true);
                    return;
                }
            }
            UpdateWakeGuard();
            RefreshDynamicUi(now);
        }

        private void UpdateWakeGuard()
        {
            bool need = _config.preventSleep && ((_config.armed && !_state.fired) || _running);
            if (need == _wakeHeld) return;
            try
            {
                NativeMethods.SetThreadExecutionState(NativeMethods.ES_CONTINUOUS |
                    (need ? NativeMethods.ES_SYSTEM_REQUIRED : 0));
                _wakeHeld = need;
            }
            catch { }
        }

        private void RefreshDynamicUi(DateTime now)
        {
            if (_lblCountdown == null) return;
            DateTime target = GetTarget(_config);
            string pillText;
            Color pillBack;
            Color pillFore;

            if (_running)
            {
                pillText = "正在续跑";
                pillBack = Color.FromArgb(245, 180, 70);
                pillFore = Color.FromArgb(48, 32, 5);
                _lblCountdownCaption.Text = "Codex 正在续跑 · 已运行";
                _lblCountdown.Text = FormatElapsed(now - _runStarted);
                _lblCountdownSub.Text = "已在 " + _runStartedLocal + " 发送续跑提示词；请保持本软件运行，等待记录输出。";
                _lblRunSummary.Text = "正在续跑 · " + (_state.lastRunSource == "manual" ? "手动" : "定时") + " · 已运行 " + FormatElapsed(now - _runStarted);
            }
            else
            {
                bool scheduledFailed = _state.fired && _state.lastResult == "failed" && _state.lastRunSource == "scheduled";
                if (!_config.armed)
                {
                    pillText = "已暂停";
                    pillBack = Color.FromArgb(228, 231, 238);
                    pillFore = Color.FromArgb(62, 70, 88);
                    if (_state.fired) SetExecutedCountdown();
                    else
                    {
                        _lblCountdownCaption.Text = "自动续跑计划";
                        _lblCountdown.Text = "已暂停";
                        _lblCountdownSub.Text = "当前不会自动执行。点击“启用”可恢复已保存的计划。";
                    }
                }
                else if (_state.fired)
                {
                    if (scheduledFailed)
                    {
                        pillText = "续跑失败 · 可重试";
                        pillBack = Color.FromArgb(254, 215, 215);
                        pillFore = Color.FromArgb(127, 29, 29);
                    }
                    else
                    {
                        pillText = "本次已执行";
                        pillBack = Color.FromArgb(59, 130, 246);
                        pillFore = Color.White;
                    }
                    SetExecutedCountdown();
                }
                else if (target == DateTime.MinValue)
                {
                    pillText = "时间无效";
                    pillBack = Color.FromArgb(254, 215, 215);
                    pillFore = Color.FromArgb(127, 29, 29);
                    _lblCountdownCaption.Text = "自动续跑计划";
                    _lblCountdown.Text = "时间无效";
                    _lblCountdownSub.Text = "请修正“额度重置时间”并点“保存并启用”。";
                }
                else if (now >= target)
                {
                    pillText = "即将执行";
                    pillBack = Color.FromArgb(254, 240, 180);
                    pillFore = Color.FromArgb(92, 60, 8);
                    _lblCountdownCaption.Text = "距离自动续跑";
                    _lblCountdown.Text = "马上开始";
                    _lblCountdownSub.Text = "计划时间已到，正在准备启动 Codex 续跑。";
                }
                else
                {
                    pillText = "已排程 · 等待中";
                    pillBack = Color.FromArgb(34, 180, 128);
                    pillFore = Color.White;
                    TimeSpan remain = target - now;
                    _lblCountdownCaption.Text = "距离自动续跑";
                    _lblCountdown.Text = FormatRemaining(remain);
                    _lblCountdownSub.Text = "额度重置 " + ShortReset(_config.resetAtLocal) + " → 缓冲 " +
                        _config.bufferMinutes + " 分钟 → " + target.ToString("HH:mm:ss", CultureInfo.InvariantCulture) + " 自动续跑";
                }
                _lblRunSummary.Text = DescribeLastRun();
            }

            _statusPill.Text = pillText;
            _statusPill.BackColor = pillBack;
            _statusPill.ForeColor = pillFore;
            _tray.Text = "Codex 额度续跑 · " + pillText;
            _btnPause.Text = _config.armed ? "暂停" : "启用";
            _trayPauseItem.Text = _config.armed ? "暂停计划" : "启用计划";
            bool busy = _running || _starting;
            _lblDirty.Visible = !busy && IsDirty();
            foreach (Control control in _editable) control.Enabled = !busy;
            if (!busy)
            {
                _btnPause.Enabled = true;
                _btnRunNow.Enabled = true;
                _btnSave.Enabled = true;
            }
            _linkOpenLogs.Enabled = true;
        }

        private void SetExecutedCountdown()
        {
            _lblCountdownCaption.Text = "本次计划";
            if (_state.lastResult == "failed")
            {
                _lblCountdown.Text = "续跑失败";
                _lblCountdownSub.Text = "已有一次续跑启动但未成功结束。请先看右侧记录，再修正后点“立即续跑”。";
            }
            else if (_state.lastResult == "unknown")
            {
                _lblCountdown.Text = "状态未知";
                _lblCountdownSub.Text = "软件曾在上次续跑中途退出，无法确认结果；如需重试请点“立即续跑”。";
            }
            else
            {
                _lblCountdown.Text = "已执行";
                _lblCountdownSub.Text = "计划时间 " + FormatTargetOrFallback() + " 已触发。要再次自动续跑，请修改重置时间后保存。";
            }
        }

        private string FormatTargetOrFallback()
        {
            DateTime target = GetTarget(_config);
            return target == DateTime.MinValue ? "(无效时间)" : target.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        }

        private string DescribeLastRun()
        {
            if (string.IsNullOrEmpty(_state.lastRunStartedLocal)) return "尚无执行记录";
            string source = _state.lastRunSource == "manual" ? "手动" : "定时";
            string tail = "";
            if (_state.lastResult == "success") tail = "成功";
            else if (_state.lastResult == "failed") tail = "失败" + (_state.lastExitCode != int.MinValue ? "（退出码 " + _state.lastExitCode + "）" : "");
            else if (_state.lastResult == "unknown") tail = "状态未知";
            else tail = _state.lastResult;
            string duration = "";
            DateTime start, finish;
            if (TryParseLocal(_state.lastRunStartedLocal, out start) && TryParseLocal(_state.lastFinishedLocal, out finish) && finish >= start)
                duration = " · 耗时 " + FormatElapsed(finish - start);
            string message = "";
            if (!string.IsNullOrWhiteSpace(_state.lastMessage) && _state.lastResult == "failed")
            {
                string m = _state.lastMessage.Replace("\r", " ").Replace("\n", " ");
                if (m.Length > 70) m = m.Substring(0, 69) + "…";
                message = " · " + m;
            }
            return source + " " + _state.lastRunStartedLocal + " · " + tail + duration + message;
        }

        private void StartRun(bool scheduled)
        {
            if (_running || _starting) return;
            string error;
            if (!ValidateConfig(_config, out error))
            {
                AppendLog("[app] 无法续跑：" + error, true);
                if (scheduled)
                {
                    DateTime failedAt = DateTime.Now;
                    _state.scheduleKey = ScheduleKey(_config);
                    _state.fired = true;
                    _state.lastFiredLocal = FormatLocal(failedAt);
                    _state.lastRunStartedLocal = FormatLocal(failedAt);
                    _state.lastFinishedLocal = FormatLocal(failedAt);
                    _state.lastRunSource = "scheduled";
                    _state.lastResult = "failed";
                    _state.lastExitCode = -1;
                    _state.lastMessage = error;
                    try { JsonStore.Save(_statePath, _state); } catch { }
                    try { _tray.ShowBalloonTip(5000, "Codex 续跑未启动", error, ToolTipIcon.Error); } catch { }
                    RefreshDynamicUi(DateTime.Now);
                }
                else MessageBox.Show(this, error, "无法续跑", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            _starting = true;
            DateTime now = DateTime.Now;
            string resolvedExe = ResolveExecutable(_config.codexPath);
            _activeLogPath = Path.Combine(_logDir, "resume-" + now.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + ".log");
            Directory.CreateDirectory(_logDir);

            _state.lastRunStartedLocal = FormatLocal(now);
            _state.lastFinishedLocal = "";
            _state.lastRunSource = scheduled ? "scheduled" : "manual";
            _state.lastRunLogFile = _activeLogPath;
            _state.lastResult = "running";
            _state.lastExitCode = int.MinValue;
            _state.lastMessage = "";
            if (scheduled)
            {
                _state.scheduleKey = ScheduleKey(_config);
                _state.fired = true;
                _state.lastFiredLocal = FormatLocal(now);
            }
            try { JsonStore.Save(_statePath, _state); }
            catch (Exception ex) { AppendLog("[app] 写入执行标记失败：" + ex.Message, true); }

            AppendLog(string.Format("[app] {0}：准备续跑（会话 {1}）", scheduled ? "到点自动续跑" : "手动立即续跑", _config.threadId), true);
            string failureMessage = null;
            bool started = false;
            try
            {
                string lockError;
                if (!PrepareTargetThread(out lockError))
                {
                    failureMessage = lockError;
                }
                else
                {
                    string args = BuildCodexArguments(_config);
                    AppendLog("[app] 命令：" + resolvedExe + " " + OneLine(args), true);

                    ProcessStartInfo psi = new ProcessStartInfo();
                    psi.FileName = resolvedExe;
                    psi.Arguments = args;
                    psi.WorkingDirectory = _config.cwd;
                    psi.UseShellExecute = false;
                    psi.CreateNoWindow = true;
                    psi.RedirectStandardOutput = true;
                    psi.RedirectStandardError = true;
                    try
                    {
                        psi.StandardOutputEncoding = Utf8NoBom;
                        psi.StandardErrorEncoding = Utf8NoBom;
                    }
                    catch { }

                    Process p = new Process();
                    p.StartInfo = psi;
                    p.EnableRaisingEvents = true;
                    p.OutputDataReceived += delegate(object sender, DataReceivedEventArgs e)
                    {
                        if (e.Data != null) WorkerLog("[codex] " + e.Data);
                    };
                    p.ErrorDataReceived += delegate(object sender, DataReceivedEventArgs e)
                    {
                        if (e.Data != null) WorkerLog("[codex:err] " + e.Data);
                    };
                    p.Exited += delegate(object sender, EventArgs e)
                    {
                        Process exited = (Process)sender;
                        int code = -1;
                        try { exited.WaitForExit(); code = exited.ExitCode; } catch { }
                        try
                        {
                            if (IsHandleCreated && !IsDisposed)
                                BeginInvoke(new MethodInvoker(delegate { OnCodexExited(code); }));
                        }
                        catch { }
                    };

                    p.Start();
                    _process = p;
                    _running = true;
                    _runStarted = now;
                    _runStartedLocal = FormatLocal(now);
                    started = true;
                    p.BeginOutputReadLine();
                    p.BeginErrorReadLine();
                    AppendLog("[app] 续跑进程已启动，PID " + p.Id + "。等待 Codex 输出。", true);
                    try { _tray.ShowBalloonTip(4500, "Codex 已开始续跑", "正在继续会话 " + ShortenId(_config.threadId) + "，详情可打开主窗口查看。", ToolTipIcon.Info); } catch { }
                }
            }
            catch (Exception ex)
            {
                failureMessage = ex.Message;
                started = false;
                _running = false;
                _process = null;
            }
            finally
            {
                _starting = false;
            }

            if (!started)
            {
                _running = false;
                _process = null;
                _state.lastFinishedLocal = FormatLocal(DateTime.Now);
                _state.lastResult = "failed";
                _state.lastExitCode = -1;
                _state.lastMessage = failureMessage ?? "启动续跑失败。";
                try { JsonStore.Save(_statePath, _state); } catch { }
                AppendLog("[app] 启动续跑失败：" + _state.lastMessage, true);
                try { _tray.ShowBalloonTip(5000, "Codex 续跑启动失败", _state.lastMessage, ToolTipIcon.Error); } catch { }
                if (!scheduled) MessageBox.Show(this, _state.lastMessage, "无法启动续跑", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            RefreshDynamicUi(DateTime.Now);
        }

        private static bool IsThreadLockHeld(string threadId)
        {
            try
            {
                string safeId = (threadId ?? "").Trim().ToLowerInvariant();
                if (safeId.Length == 0) return false;
                string lockPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    ".codex", "thread-writer-locks", safeId + ".lock");
                if (!File.Exists(lockPath)) return false;
                using (FileStream stream = new FileStream(lockPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    stream.ReadByte();
                    return false;
                }
            }
            catch (IOException)
            {
                return true;
            }
            catch (UnauthorizedAccessException)
            {
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool WaitLockReleased(string threadId, int timeoutMs)
        {
            Stopwatch sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                if (!IsThreadLockHeld(threadId)) return true;
                Thread.Sleep(150);
            }
            return !IsThreadLockHeld(threadId);
        }

        private static List<Process> FindCodexDesktopProcesses()
        {
            List<Process> found = new List<Process>();
            string[] names = new string[] { "ChatGPT", "codex", "codex-code-mode-host", "codex-computer-use-swift" };
            for (int n = 0; n < names.Length; n++)
            {
                Process[] processes;
                try { processes = Process.GetProcessesByName(names[n]); }
                catch { continue; }
                for (int i = 0; i < processes.Length; i++)
                {
                    Process p = processes[i];
                    try
                    {
                        // The Electron main process may not expose MainModule to every caller.
                        // ChatGPT is this package's GUI process name, so always include it.
                        if (names[n] == "ChatGPT")
                        {
                            found.Add(p);
                            continue;
                        }
                        string path = p.MainModule.FileName;
                        if (!string.IsNullOrEmpty(path) &&
                            path.IndexOf("\\WindowsApps\\OpenAI.Codex_", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            found.Add(p);
                            continue;
                        }
                    }
                    catch { }
                    try { p.Dispose(); } catch { }
                }
            }
            return found;
        }

        private static string DescribeProcessList(List<Process> procs)
        {
            StringBuilder sb = new StringBuilder();
            int limit = Math.Min(procs.Count, 5);
            for (int i = 0; i < limit; i++)
            {
                try
                {
                    if (i > 0) sb.Append(", ");
                    sb.Append(procs[i].ProcessName).Append(":").Append(procs[i].Id);
                }
                catch { }
            }
            if (procs.Count > limit) sb.Append(", …");
            return sb.ToString();
        }

        private sealed class CodexWindowInfo
        {
            public IntPtr Handle;
            public uint ProcessId;
            public string Title;
        }

        private static List<CodexWindowInfo> FindCodexMainWindows()
        {
            List<CodexWindowInfo> found = new List<CodexWindowInfo>();
            try
            {
                NativeMethods.EnumWindows(delegate(IntPtr hWnd, IntPtr lParam)
                {
                    if (!NativeMethods.IsWindowVisible(hWnd)) return true;
                    StringBuilder title = new StringBuilder(512);
                    NativeMethods.GetWindowTextW(hWnd, title, title.Capacity);
                    if (title.Length == 0) return true;
                    uint pid;
                    NativeMethods.GetWindowThreadProcessId(hWnd, out pid);
                    if (pid == 0) return true;
                    IntPtr processHandle = NativeMethods.OpenProcess(0x1000, false, pid);
                    if (processHandle == IntPtr.Zero) return true;
                    try
                    {
                        StringBuilder image = new StringBuilder(1024);
                        uint length = (uint)image.Capacity;
                        if (NativeMethods.QueryFullProcessImageNameW(processHandle, 0, image, ref length) &&
                            image.ToString().IndexOf("\\WindowsApps\\OpenAI.Codex_", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            CodexWindowInfo info = new CodexWindowInfo();
                            info.Handle = hWnd;
                            info.ProcessId = pid;
                            info.Title = title.ToString();
                            found.Add(info);
                        }
                    }
                    finally
                    {
                        NativeMethods.CloseHandle(processHandle);
                    }
                    return true;
                }, IntPtr.Zero);
            }
            catch { }
            return found;
        }

        private static bool TerminateProcessByPid(uint pid)
        {
            IntPtr handle = IntPtr.Zero;
            try
            {
                handle = NativeMethods.OpenProcess(0x0001, false, pid);
                if (handle == IntPtr.Zero) return false;
                return NativeMethods.TerminateProcess(handle, 1);
            }
            catch { return false; }
            finally
            {
                if (handle != IntPtr.Zero) { try { NativeMethods.CloseHandle(handle); } catch { } }
            }
        }

        private static bool CloseCodexDesktopForThread(string threadId, out string message)
        {
            message = "";
            StringBuilder notes = new StringBuilder();
            List<CodexWindowInfo> windows = FindCodexMainWindows();
            List<Process> procs = FindCodexDesktopProcesses();
            if (windows.Count == 0 && procs.Count == 0)
            {
                message = "未发现正在运行的 Codex 桌面应用。";
                return !IsThreadLockHeld(threadId);
            }

            int askedToClose = 0;
            for (int i = 0; i < windows.Count; i++)
            {
                try
                {
                    // Posting to visible top-level windows also works when process enumeration is restricted.
                    if (NativeMethods.PostMessageW(windows[i].Handle, 0x0010, IntPtr.Zero, IntPtr.Zero)) askedToClose++;
                }
                catch { }
            }
            if (windows.Count == 0)
            {
                for (int i = 0; i < procs.Count; i++)
                {
                    try
                    {
                        if (procs[i].MainWindowHandle != IntPtr.Zero && procs[i].CloseMainWindow()) askedToClose++;
                    }
                    catch { }
                }
            }
            notes.Append("发现 ").Append(windows.Count).Append(" 个 Codex 窗口、").Append(procs.Count)
                 .Append(" 个 Codex 相关进程；发送关闭请求 ").Append(askedToClose).Append(" 个");
            foreach (Process p in procs) { try { p.Dispose(); } catch { } }

            if (askedToClose > 0 && WaitLockReleased(threadId, 4500))
            {
                message = "已关闭 Codex 桌面应用并释放会话写锁。" + notes;
                return true;
            }

            // Electron often only hides its window to the tray and keeps the thread writer alive.
            // Force-release only Codex package processes/windows discovered above.
            int killed = 0;
            HashSet<uint> handledPids = new HashSet<uint>();
            for (int i = 0; i < windows.Count; i++)
            {
                if (handledPids.Contains(windows[i].ProcessId)) continue;
                if (TerminateProcessByPid(windows[i].ProcessId))
                {
                    killed++;
                    handledPids.Add(windows[i].ProcessId);
                }
            }
            procs = FindCodexDesktopProcesses();
            for (int i = 0; i < procs.Count; i++)
            {
                try
                {
                    uint pid = (uint)procs[i].Id;
                    if (handledPids.Contains(pid)) continue;
                    if (!procs[i].HasExited)
                    {
                        procs[i].Kill();
                        killed++;
                        handledPids.Add(pid);
                    }
                }
                catch { }
            }
            foreach (Process p in procs) { try { p.Dispose(); } catch { } }
            if (WaitLockReleased(threadId, 5000))
            {
                message = "Codex 窗口关闭后仍占用会话，已结束 Codex 相关进程并释放会话写锁（结束 " + killed + " 个）。" + notes;
                return true;
            }
            message = "尝试关闭 Codex 桌面应用后，目标会话的写锁仍未释放。请等待几秒后重试，或重启电脑。" + notes;
            return false;
        }

        private bool PrepareTargetThread(out string error)
        {
            error = "";
            string threadId = (_config.threadId ?? "").Trim();
            if (!IsThreadLockHeld(threadId)) return true;
            if (!_config.closeCodexBeforeResume)
            {
                error = "目标会话正被 Codex 桌面应用占用。请先完全退出 Codex（包括托盘进程），或在界面勾选“到点时自动关闭正在占用会话的 Codex 桌面应用”后再试。";
                return false;
            }
            AppendLog("[app] 检测到 Codex 桌面应用正占用目标会话（会话写锁）。先关闭 Codex 以释放会话锁，再用 CLI 续跑。", true);
            string closeMessage;
            bool closed = CloseCodexDesktopForThread(threadId, out closeMessage);
            AppendLog("[app] " + closeMessage, true);
            if (!closed) { error = closeMessage; return false; }
            if (!WaitLockReleased(threadId, 2500))
            {
                error = "Codex 已关闭，但目标会话的写锁仍未释放。请稍后重试。";
                return false;
            }
            return true;
        }

        private void OnCodexExited(int exitCode)
        {
            if (!_running) return;
            _running = false;
            _process = null;
            DateTime now = DateTime.Now;
            TimeSpan elapsed = now - _runStarted;
            _state.lastFinishedLocal = FormatLocal(now);
            _state.lastExitCode = exitCode;
            _state.lastResult = exitCode == 0 ? "success" : "failed";
            if (exitCode != 0)
                _state.lastMessage = "Codex 以退出码 " + exitCode + " 结束；若为额度限制，请确认重置时间已到后用“立即续跑”重试。";
            try { JsonStore.Save(_statePath, _state); } catch { }
            AppendLog(string.Format("[app] 续跑进程已结束：退出码 {0}（{1}），耗时 {2}。", exitCode,
                exitCode == 0 ? "成功" : "失败", FormatElapsed(elapsed)), true);
            try
            {
                _tray.ShowBalloonTip(4000, exitCode == 0 ? "Codex 续跑已结束" : "Codex 续跑已结束（非零退出）",
                    "用时 " + FormatElapsed(elapsed) + "，退出码 " + exitCode + "。", exitCode == 0 ? ToolTipIcon.Info : ToolTipIcon.Warning);
            }
            catch { }
            RefreshDynamicUi(DateTime.Now);
        }

        private void WorkerLog(string line)
        {
            lock (FileLogLock)
            {
                try { AppendFileLine(_activeLogPath, line); } catch { }
            }
            try
            {
                if (IsHandleCreated && !IsDisposed)
                    BeginInvoke(new MethodInvoker(delegate { AppendLogLineToUi(line); }));
            }
            catch { }
        }

        private void AppendLog(string line, bool persist)
        {
            if (persist)
            {
                lock (FileLogLock)
                {
                    try { AppendFileLine(_activeLogPath, line); } catch { }
                }
            }
            AppendLogLineToUi(line);
        }

        private static void AppendFileLine(string path, string line)
        {
            if (string.IsNullOrEmpty(path)) return;
            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
            string entry = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + "  " +
                           (line ?? "") + Environment.NewLine;
            File.AppendAllText(path, entry, Utf8NoBom);
        }

        private void AppendLogLineToUi(string line)
        {
            if (_logBox == null || _logBox.IsDisposed) return;
            if (line == null) return;
            if (line.Length > 4000) line = line.Substring(0, 3990) + "…";
            string entry = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture) + "  " + line + "\r\n";
            _logBox.AppendText(entry);
            if (_logBox.TextLength > 180000)
            {
                _logBox.Text = _logBox.Text.Substring(_logBox.TextLength - 120000);
            }
            _logBox.SelectionStart = _logBox.TextLength;
            _logBox.ScrollToCaret();
        }

        private string ChooseActiveLogPath()
        {
            try
            {
                if (!string.IsNullOrEmpty(_state.lastRunLogFile) && File.Exists(_state.lastRunLogFile)) return _state.lastRunLogFile;
                if (Directory.Exists(_logDir))
                {
                    string[] files = Directory.GetFiles(_logDir, "resume-*.log");
                    if (files.Length > 0)
                    {
                        Array.Sort(files, delegate(string a, string b) { return File.GetLastWriteTime(b).CompareTo(File.GetLastWriteTime(a)); });
                        return files[0];
                    }
                }
            }
            catch { }
            return Path.Combine(_logDir, "resume-" + DateTime.Now.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + ".log");
        }

        private void LoadLogTail()
        {
            try
            {
                if (string.IsNullOrEmpty(_activeLogPath) || !File.Exists(_activeLogPath)) return;
                using (FileStream stream = new FileStream(_activeLogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    long length = stream.Length;
                    int take = (int)Math.Min(length, 14000L);
                    stream.Seek(length - take, SeekOrigin.Begin);
                    byte[] buffer = new byte[take];
                    int read = stream.Read(buffer, 0, take);
                    string text = Encoding.UTF8.GetString(buffer, 0, read);
                    int firstBreak = text.IndexOf('\n');
                    if (take < length && firstBreak >= 0) text = text.Substring(firstBreak + 1);
                    _logBox.Text = text.Replace("\r\n", "\n").Replace("\n", "\r\n");
                    _logBox.SelectionStart = _logBox.TextLength;
                    _logBox.ScrollToCaret();
                }
            }
            catch { }
        }

        private string DescribeSchedule()
        {
            DateTime target = GetTarget(_config);
            string stateText = !_config.armed ? "已暂停" : (_state.fired ? "本次已执行" : "等待中");
            return " 计划=" + (target == DateTime.MinValue ? "(无效)" : FormatLocal(target)) +
                   " 计划状态=" + stateText + " 会话=" + _config.threadId;
        }

        private static string ShortReset(string resetText)
        {
            DateTime d;
            if (!TryParseReset(resetText, out d)) return resetText ?? "";
            return d.ToString("M月d日 HH:mm", CultureInfo.InvariantCulture);
        }

        private static string ShortenId(string id)
        {
            if (string.IsNullOrEmpty(id)) return "(空)";
            if (id.Length <= 16) return id;
            return id.Substring(0, 8) + "…" + id.Substring(id.Length - 4);
        }

        private static string FormatLocal(DateTime value)
        {
            return value.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        }

        private static string FormatElapsed(TimeSpan span)
        {
            if (span < TimeSpan.Zero) span = TimeSpan.Zero;
            if (span.TotalDays >= 1) return ((int)span.TotalDays) + "d " + span.ToString("hh\\:mm\\:ss", CultureInfo.InvariantCulture);
            return span.ToString("hh\\:mm\\:ss", CultureInfo.InvariantCulture);
        }

        private static string FormatRemaining(TimeSpan span)
        {
            if (span < TimeSpan.Zero) span = TimeSpan.Zero;
            if (span.TotalDays >= 1) return ((int)span.TotalDays) + "d " + span.ToString("hh\\:mm\\:ss", CultureInfo.InvariantCulture);
            return span.ToString("hh\\:mm\\:ss", CultureInfo.InvariantCulture);
        }

        private static string OneLine(string value)
        {
            return (value ?? "").Replace("\r", " ").Replace("\n", " ");
        }

        private static string Shorten(string value, int max)
        {
            if (string.IsNullOrEmpty(value)) return "";
            if (value.Length <= max) return value;
            return value.Substring(0, max - 1) + "…";
        }

        private static bool TryParseReset(string text, out DateTime value)
        {
            value = DateTime.MinValue;
            if (string.IsNullOrWhiteSpace(text)) return false;
            string[] formats = { "yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd HH:mm", "yyyy-MM-ddTHH:mm:ss" };
            return DateTime.TryParseExact(text.Trim(), formats, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeLocal | DateTimeStyles.AllowWhiteSpaces, out value);
        }

        private static bool TryParseLocal(string text, out DateTime value)
        {
            value = DateTime.MinValue;
            if (string.IsNullOrWhiteSpace(text)) return false;
            return DateTime.TryParseExact(text.Trim(), "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeLocal | DateTimeStyles.AllowWhiteSpaces, out value);
        }

        private static DateTime GetTarget(AppConfig config)
        {
            DateTime reset;
            if (config == null || !TryParseReset(config.resetAtLocal, out reset)) return DateTime.MinValue;
            return reset.AddMinutes(config.bufferMinutes);
        }

        private static string ScheduleKey(AppConfig config)
        {
            if (config == null) return "";
            return (config.resetAtLocal ?? "") + "|" + config.bufferMinutes.ToString(CultureInfo.InvariantCulture) + "|" +
                   (config.threadId ?? "").Trim().ToLowerInvariant();
        }

        private static bool ValidateConfig(AppConfig config, out string error)
        {
            error = "";
            if (config == null) { error = "配置为空。"; return false; }
            Guid parsedGuid;
            if (string.IsNullOrWhiteSpace(config.threadId) || !Guid.TryParse(config.threadId.Trim(), out parsedGuid))
            {
                error = "会话 ID 不是有效的 UUID。可从“最近任务”选择，或粘贴完整会话 ID。";
                return false;
            }
            if (string.IsNullOrWhiteSpace(config.prompt))
            {
                error = "续跑提示词不能为空。";
                return false;
            }
            DateTime reset;
            if (!TryParseReset(config.resetAtLocal, out reset))
            {
                error = "额度重置时间格式无效，应为 yyyy-MM-dd HH:mm:ss。";
                return false;
            }
            if (config.bufferMinutes < 0 || config.bufferMinutes > 1440)
            {
                error = "延迟分钟数必须在 0 到 1440 之间。";
                return false;
            }
            if (string.IsNullOrWhiteSpace(config.cwd) || !Directory.Exists(config.cwd))
            {
                error = "工作目录不存在：" + (config.cwd ?? "(空)");
                return false;
            }
            if (ResolveExecutable(config.codexPath) == null)
            {
                error = "找不到 Codex 程序：" + (config.codexPath ?? "(空)") +
                        "\r\n请点“选择…”指向 codex.exe。";
                return false;
            }
            return true;
        }

        private static string BuildCodexArguments(AppConfig config)
        {
            List<string> args = new List<string>();
            args.Add("exec");
            args.Add("resume");
            args.Add("--skip-git-repo-check");
            if (config.bypassApprovals) args.Add("--dangerously-bypass-approvals-and-sandbox");
            args.Add(config.threadId.Trim());
            args.Add(config.prompt);
            StringBuilder builder = new StringBuilder();
            for (int i = 0; i < args.Count; i++)
            {
                if (i > 0) builder.Append(' ');
                builder.Append(QuoteArgument(args[i]));
            }
            return builder.ToString();
        }

        private static string QuoteArgument(string value)
        {
            if (value == null) value = "";
            if (value.Length == 0) return "\"\"";
            bool needsQuote = false;
            foreach (char ch in value)
            {
                if (char.IsWhiteSpace(ch) || ch == '"') { needsQuote = true; break; }
            }
            if (!needsQuote) return value;
            StringBuilder sb = new StringBuilder();
            sb.Append('"');
            int backslashes = 0;
            foreach (char ch in value)
            {
                if (ch == '\\') backslashes++;
                else if (ch == '"')
                {
                    sb.Append('\\', backslashes * 2 + 1);
                    sb.Append('"');
                    backslashes = 0;
                }
                else
                {
                    if (backslashes > 0) { sb.Append('\\', backslashes); backslashes = 0; }
                    sb.Append(ch);
                }
            }
            if (backslashes > 0) sb.Append('\\', backslashes * 2);
            sb.Append('"');
            return sb.ToString();
        }

        private static string ResolveExecutable(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return null;
            string expanded = Environment.ExpandEnvironmentVariables(value.Trim().Trim('"'));
            try { if (File.Exists(expanded)) return Path.GetFullPath(expanded); } catch { }
            if (expanded.IndexOf('\\') >= 0 || expanded.IndexOf('/') >= 0) return null;
            string[] dirs = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';');
            for (int i = 0; i < dirs.Length; i++)
            {
                string dir = dirs[i].Trim().Trim('"');
                if (dir.Length == 0) continue;
                try
                {
                    string candidate = Path.Combine(dir, expanded);
                    if (File.Exists(candidate)) return candidate;
                    if (!Path.HasExtension(candidate) && File.Exists(candidate + ".exe")) return candidate + ".exe";
                }
                catch { }
            }
            return null;
        }

        private void UpdateHeaderPillRegion()
        {
            if (_statusPill == null) return;
            _statusPill.Invalidate();
        }

        private void ShowFromTray()
        {
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            Show();
            ShowInTaskbar = true;
            Activate();
            try { NativeMethods.SetForegroundWindow(Handle); } catch { }
            RefreshDynamicUi(DateTime.Now);
        }

        private void OnShowSignal(object state, bool timedOut)
        {
            try
            {
                if (IsHandleCreated && !IsDisposed)
                    BeginInvoke(new MethodInvoker(ShowFromTray));
            }
            catch { }
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            if (_showWait == null)
                _showWait = ThreadPool.RegisterWaitForSingleObject(_showEvent, OnShowSignal, null, Timeout.Infinite, false);
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!_exiting && e.CloseReason == CloseReason.UserClosing)
            {
                if (_running || _starting)
                {
                    e.Cancel = true;
                    MessageBox.Show(this, "Codex 正在续跑中，请等待当前进程结束再退出本工具。\r\n\r\n关闭窗口只会隐藏到托盘，不会中断续跑。",
                        "正在续跑", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }
                e.Cancel = true;
                Hide();
                if (!_trayHintShown)
                {
                    _trayHintShown = true;
                    try { _tray.ShowBalloonTip(3500, "仍在后台计时", "窗口已收进系统托盘，到点会自动续跑 Codex 任务。双击托盘图标可再次打开。", ToolTipIcon.Info); } catch { }
                }
                return;
            }
            if (!_exiting && e.CloseReason == CloseReason.UserClosing) e.Cancel = true;
            else _exiting = true;
            base.OnFormClosing(e);
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            try { if (_timer != null) _timer.Stop(); } catch { }
            try { if (_showWait != null) { _showWait.Unregister(null); _showWait = null; } } catch { }
            if (_wakeHeld)
            {
                try { NativeMethods.SetThreadExecutionState(NativeMethods.ES_CONTINUOUS); } catch { }
                _wakeHeld = false;
            }
            try { if (_tray != null) { _tray.Visible = false; _tray.Dispose(); _tray = null; } } catch { }
            base.OnFormClosed(e);
        }
    }

    internal static class Program
    {
        [STAThread]
        private static void Main(string[] args)
        {
            string dataDir = GetDataDir(args);
            try { Directory.CreateDirectory(dataDir); } catch { }
            try { Directory.CreateDirectory(Path.Combine(dataDir, "logs")); } catch { }
            string suffix = HashPath(dataDir);
            bool createdMutex;
            Mutex mutex = new Mutex(true, "Local\\CodexQuotaResume.Instance." + suffix, out createdMutex);
            bool createdEvent;
            EventWaitHandle showEvent = new EventWaitHandle(false, EventResetMode.AutoReset,
                "Local\\CodexQuotaResume.Show." + suffix, out createdEvent);

            if (!createdMutex)
            {
                try { showEvent.Set(); } catch { }
                try { showEvent.Dispose(); } catch { }
                return;
            }

            try
            {
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
                Application.ThreadException += delegate(object sender, ThreadExceptionEventArgs e)
                {
                    TryWriteCrashLog(dataDir, e.Exception);
                    MessageBox.Show("程序发生未处理错误：\r\n" + e.Exception.Message, "Codex 额度续跑",
                        MessageBoxButtons.OK, MessageBoxIcon.Error);
                };
                AppDomain.CurrentDomain.UnhandledException += delegate(object sender, UnhandledExceptionEventArgs e)
                {
                    TryWriteCrashLog(dataDir, e.ExceptionObject as Exception);
                };
                Application.Run(new MainForm(dataDir, showEvent));
            }
            finally
            {
                try { mutex.ReleaseMutex(); } catch { }
                try { mutex.Dispose(); } catch { }
                try { showEvent.Dispose(); } catch { }
            }
        }

        private static string GetDataDir(string[] args)
        {
            string explicitDir = null;
            for (int i = 0; i < args.Length; i++)
            {
                if (string.Equals(args[i], "--data-dir", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    explicitDir = args[i + 1];
                    break;
                }
                if (args[i].StartsWith("--data-dir=", StringComparison.OrdinalIgnoreCase))
                {
                    explicitDir = args[i].Substring("--data-dir=".Length);
                    break;
                }
            }
            if (!string.IsNullOrWhiteSpace(explicitDir))
            {
                try { return Path.GetFullPath(explicitDir); } catch { return explicitDir; }
            }

            // Portable default: a "data" folder next to the EXE. It is easy to find and lets a
            // portable copy keep its own settings. If the EXE folder is read-only, use LocalAppData.
            try
            {
                string exeDir = Path.GetDirectoryName(Application.ExecutablePath);
                if (!string.IsNullOrEmpty(exeDir))
                {
                    string local = Path.Combine(exeDir, "data");
                    Directory.CreateDirectory(local);
                    string probe = Path.Combine(local, ".write-probe");
                    File.WriteAllText(probe, "");
                    File.Delete(probe);
                    return Path.GetFullPath(local);
                }
            }
            catch { }
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CodexQuotaResume");
        }

        private static string HashPath(string dataDir)
        {
            try
            {
                using (SHA256 sha = SHA256.Create())
                {
                    byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(dataDir.ToLowerInvariant()));
                    StringBuilder sb = new StringBuilder();
                    for (int i = 0; i < 8; i++) sb.Append(hash[i].ToString("x2", CultureInfo.InvariantCulture));
                    return sb.ToString();
                }
            }
            catch { return "default"; }
        }

        private static void TryWriteCrashLog(string dataDir, Exception ex)
        {
            if (ex == null) return;
            try
            {
                string dir = Path.Combine(dataDir, "logs");
                Directory.CreateDirectory(dir);
                AppendFileLine(Path.Combine(dir, "crash.log"), ex.ToString());
            }
            catch { }
        }

        private static void AppendFileLine(string path, string line)
        {
            string entry = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + "  " + line + Environment.NewLine;
            File.AppendAllText(path, entry, new UTF8Encoding(false));
        }

        public static string FindDefaultCodexPath()
        {
            try
            {
                string fromEnv = Environment.GetEnvironmentVariable("CODEX_EXE");
                if (!string.IsNullOrWhiteSpace(fromEnv) && File.Exists(fromEnv)) return fromEnv;
                string candidate = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "Microsoft", "WindowsApps", "codex.exe");
                try { if (File.Exists(candidate)) return candidate; } catch { }
                Process[] procs = Process.GetProcessesByName("codex");
                for (int i = 0; i < procs.Length; i++)
                {
                    try
                    {
                        string file = procs[i].MainModule.FileName;
                        if (!string.IsNullOrEmpty(file) && File.Exists(file)) return file;
                    }
                    catch { }
                    finally { try { procs[i].Dispose(); } catch { } }
                }
            }
            catch { }
            // Validation resolves a bare name against PATH; the user can also pick the
            // executable manually with the "选择…" button.
            return "codex.exe";
        }
    }
}
