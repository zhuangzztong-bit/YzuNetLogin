using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace YzuNetLogin
{
    class Worker
    {
        public readonly AppConfig Cfg;
        readonly AuthFlow flow;
        ManualResetEvent wake = new ManualResetEvent(false);

        public event Action Changed;
        public event Action<string, string, bool> Notify;

        public bool Auto = true;
        public bool Paused;
        public DateTime PauseUntil = DateTime.MinValue;
        public bool Busy;
        public NetState LastState = NetState.Unknown;
        public string LastDetail = "";
        public DateTime LastCheck = DateTime.MinValue;
        public DateTime LastOk = DateTime.MinValue;
        public int TodayOk;
        public int TodayFail;
        public int FailStreak;
        public bool NeedHuman;
        public string NeedHumanReason = "";
        public DateTime NextCheck = DateTime.MinValue;
        public DateTime StartTime = DateTime.Now;
        DateTime counterDay = DateTime.Now.Date;
        volatile bool stop;

        public Worker(AppConfig cfg)
        {
            Cfg = cfg;
            flow = new AuthFlow(cfg);
            LoadPause();
        }

        public void Start()
        {
            Thread t = new Thread(Loop);
            t.IsBackground = true;
            t.Name = "auth-loop";
            t.Start();
            try { NetworkChange.NetworkAvailabilityChanged += OnNetChanged; } catch { }
            try
            {
                Microsoft.Win32.SystemEvents.PowerModeChanged += OnPowerChanged;
                Logger.Info("已启用系统唤醒/电源事件监听（合盖唤醒后立即重探）");
            }
            catch { Logger.Warn("唤醒事件监听注册失败，将继续依赖网络变化事件与定时重探"); }
        }

        void OnPowerChanged(object s, Microsoft.Win32.PowerModeChangedEventArgs e)
        {
            if (e.Mode == Microsoft.Win32.PowerModes.Resume || e.Mode == Microsoft.Win32.PowerModes.StatusChange)
            {
                HttpLite.ClearPinned();
                if (!NeedHuman) FailStreak = 0;
                Logger.Info("检测到系统唤醒/电源状态变化，已刷新地址缓存并立即重新探测");
                Wake();
            }
        }

        void OnNetChanged(object s, NetworkAvailabilityEventArgs e)
        {
            HttpLite.ClearPinned();
            if (!NeedHuman) FailStreak = 0;
            Logger.Info("检测到网络状态变化，已刷新地址缓存并立即重新探测");
            Wake();
        }

        public void Stop() { stop = true; Wake(); }
        public void Wake() { try { wake.Set(); } catch { } }

        void Raise() { Action h = Changed; if (h != null) { try { h(); } catch { } } }

        public bool IsPaused()
        {
            if (!Paused) return false;
            if (PauseUntil != DateTime.MinValue && DateTime.Now >= PauseUntil)
            {
                Paused = false; PauseUntil = DateTime.MinValue; SavePause();
                Logger.Info("暂停已到期，自动恢复自动认证");
                return false;
            }
            return true;
        }

        public void PauseFor(TimeSpan span, string reason)
        {
            Paused = true;
            PauseUntil = span <= TimeSpan.Zero ? DateTime.MaxValue : DateTime.Now.Add(span);
            SavePause();
            Logger.Info("已暂停自动认证：" + reason);
            Raise();
            Wake();
        }

        public void Resume()
        {
            Paused = false; PauseUntil = DateTime.MinValue; SavePause();
            NeedHuman = false; NeedHumanReason = ""; FailStreak = 0;
            Logger.Info("已恢复自动认证");
            Raise();
            Wake();
        }

        void LoadPause()
        {
            try
            {
                if (!File.Exists(AppPaths.PauseFile)) return;
                string s = File.ReadAllText(AppPaths.PauseFile).Trim();
                long ticks;
                if (!long.TryParse(s, out ticks)) return;
                PauseUntil = new DateTime(ticks, DateTimeKind.Local);
                Paused = PauseUntil > DateTime.Now || PauseUntil == DateTime.MaxValue;
            }
            catch { }
        }

        void SavePause()
        {
            try
            {
                AppPaths.EnsureDir();
                File.WriteAllText(AppPaths.PauseFile,
                    (Paused ? PauseUntil.Ticks.ToString(CultureInfo.InvariantCulture) : "0"), Encoding.ASCII);
            }
            catch { }
        }

        void RollDay()
        {
            if (DateTime.Now.Date != counterDay)
            {
                counterDay = DateTime.Now.Date;
                TodayOk = 0; TodayFail = 0;
            }
        }

        static readonly object workLock = new object();   // 串行化自动巡检与手动登录，防止同时发起两次认证

        void Loop()
        {
            Logger.Info("自动认证已启动，正在立即探测网络状态");
            while (!stop)
            {
                wake.Reset();
                int wait = 1000;
                try
                {
                    RollDay();
                    if (!Auto)
                    {
                        LastDetail = "总开关已关闭";
                        Raise();
                        wait = 1000;
                    }
                    else if (IsPaused())
                    {
                        LastState = NetState.Unknown;
                        LastDetail = "已暂停自动认证" + RemainingText();
                        Raise();
                        wait = 1000;
                    }
                    else if (NeedHuman)
                    {
                        wait = 3000;
                    }
                    else
                    {
                        wait = OneCycle();
                    }
                }
                catch (Exception ex)
                {
                    Logger.Error("运行异常：" + ex.Message);
                    wait = 5000;
                }
                NextCheck = DateTime.Now.AddMilliseconds(wait);
                Raise();
                wake.WaitOne(wait, false);
            }
        }

        public string RemainingText()
        {
            if (!Paused) return "";
            if (PauseUntil == DateTime.MaxValue) return "（无限期）";
            TimeSpan left = PauseUntil - DateTime.Now;
            if (left.TotalSeconds < 0) left = TimeSpan.Zero;
            if (left.TotalHours >= 1) return "（还剩 " + (int)left.TotalHours + " 小时 " + left.Minutes + " 分）";
            return "（还剩 " + (int)left.TotalMinutes + " 分 " + left.Seconds + " 秒）";
        }

        int OneCycle()
        {
            Busy = true;
            ProbeResult pr;
            lock (workLock) { pr = flow.Probe(); }
            LastState = pr.State;
            LastDetail = pr.Detail;
            LastCheck = DateTime.Now;
            Busy = false;

            if (pr.State == NetState.Online)
            {
                if (FailStreak > 0) FailStreak = 0;
                return Math.Max(3000, Cfg.GetI("interval_online_ms", 15000));
            }

            if (pr.State == NetState.Unknown)
            {
                Logger.Warn("网络状态无法判断：" + pr.Detail);
                return Math.Max(5000, Cfg.GetI("interval_unknown_ms", 10000));
            }

            Logger.Info("检测到未认证，开始自动登录");
            Busy = true;
            AuthResult ar;
            try { lock (workLock) { ar = flow.Authenticate(pr.PortalUrl); } }
            finally { Busy = false; }
            LastCheck = DateTime.Now;

            if (ar.Ok)
            {
                TodayOk++;
                FailStreak = 0;
                LastOk = DateTime.Now;
                LastState = NetState.Online;
                LastDetail = ar.Message;
                Logger.Ok("自动登录成功：" + ar.Message);
                if (TodayOk == 1) Fire("已自动登录校园网", "网络已恢复：" + ar.Message, false);
                return Math.Max(3000, Cfg.GetI("interval_online_ms", 15000));
            }

            TodayFail++;
            FailStreak++;
            LastDetail = ar.Message;
            Logger.Error("自动登录失败（连续第 " + FailStreak + " 次）：" + ar.Message);

            int max = Math.Max(1, Cfg.GetI("max_failures", 3));
            if (ar.NeedHuman)
            {
                NeedHuman = true;
                NeedHumanReason = ar.Message;
                Fire("需要你手动登录一次", ar.Message, true);
                return 3000;
            }
            if (FailStreak >= max)
            {
                HttpLite.ClearPinned();
                LastDetail = "连续失败 " + FailStreak + " 次，60 秒后自动重试（" + ar.Message + "）";
                if (FailStreak == max)
                    Fire("自动登录暂时受阻", "已连续失败 " + FailStreak + " 次，将在 60 秒后或网络恢复时自动重试。" + ar.Message, true);
                return 60000;
            }
            return Math.Max(2000, Cfg.GetI("interval_offline_ms", 3000));
        }

        void Fire(string title, string body, bool warn)
        {
            if (!Cfg.GetB("notify", true)) return;
            Action<string, string, bool> h = Notify;
            if (h != null) { try { h(title, body, warn); } catch { } }
        }

        public void CheckNow() { NeedHuman = false; FailStreak = 0; HttpLite.ClearPinned(); Wake(); }

        public void AuthNow()
        {
            Thread t = new Thread(delegate()
            {
                try
                {
                    NeedHuman = false;   // 用户手动点了登录，重新武装自动循环；若仍失败会自动再次停止
                    FailStreak = 0;
                    HttpLite.ClearPinned();
                    Busy = true;
                    lock (workLock)
                    {
                    ProbeResult pr = flow.Probe();
                    if (pr.State == NetState.Online)
                    {
                        LastState = NetState.Online;
                        LastDetail = "当前已认证，无需登录";
                        Logger.Info("手动检查：当前已认证");
                    }
                    else
                    {
                        AuthResult ar = flow.Authenticate(pr.PortalUrl);
                        LastCheck = DateTime.Now;
                        if (ar.Ok) { TodayOk++; LastOk = DateTime.Now; LastState = NetState.Online; LastDetail = ar.Message; Logger.Ok("手动登录成功"); }
                        else { TodayFail++; LastDetail = ar.Message; Logger.Error("手动登录失败：" + ar.Message); }
                    }
                }
                    }
                catch (Exception ex) { Logger.Error("手动登录异常：" + ex.Message); }
                finally { Busy = false; Raise(); }
            });
            t.IsBackground = true;
            t.Start();
            Raise();
        }
    }
}


namespace YzuNetLogin
{
    using System.Drawing.Drawing2D;
    using System.Drawing.Text;

    // ===== 主题（跟随系统浅色/深色） =====
    static class Theme
    {
        public static bool Dark;
        public static Color WindowBg, CardBg, Border, TextMain, TextSub,
            NavActiveBg, NavActiveText, NavText, Accent, Green, Red, Orange, Blue,
            InputBg, Track, Divider;

        static Theme() { Apply(false); }

        public static void Apply(bool dark)
        {
            int[,] p = dark ? DarkPal : LightPal;
            WindowBg = C(p, 0); CardBg = C(p, 1); Border = C(p, 2); TextMain = C(p, 3); TextSub = C(p, 4);
            NavActiveBg = C(p, 5); NavActiveText = C(p, 6); NavText = C(p, 7); Accent = C(p, 8); Green = C(p, 9);
            Red = C(p, 10); Orange = C(p, 11); Blue = C(p, 12); InputBg = C(p, 13); Track = C(p, 14); Divider = C(p, 15);
            Dark = dark;
        }

        static Color C(int[,] p, int i) { return Color.FromArgb(p[i, 0], p[i, 1], p[i, 2]); }

        static readonly int[,] LightPal = new int[,] {
            {243,244,246},{255,255,255},{228,231,236},{31,35,41},{112,119,133},
            {224,231,255},{37,78,197},{69,78,92},{37,99,235},{22,163,74},
            {220,38,38},{217,119,6},{37,99,235},{243,244,246},{226,230,235},{238,240,244} };
        static readonly int[,] DarkPal = new int[,] {
            {23,25,29},{35,38,43},{52,56,63},{226,230,236},{148,156,168},
            {47,54,79},{147,183,255},{190,196,206},{59,130,246},{34,197,94},
            {248,113,113},{245,158,11},{96,165,250},{45,48,54},{55,59,66},{48,52,58} };

        public static System.Collections.Generic.Dictionary<Color, Color> Map(bool fromDark)
        {
            int[,] src = fromDark ? DarkPal : LightPal;
            int[,] dst = fromDark ? LightPal : DarkPal;
            System.Collections.Generic.Dictionary<Color, Color> m = new System.Collections.Generic.Dictionary<Color, Color>();
            for (int i = 0; i < 16; i++) m[C(src, i)] = C(dst, i);
            return m;
        }
        public static Color LevelColor(string tag)
        {
            if (tag == "成功") return Green;
            if (tag == "错误") return Red;
            if (tag == "提示") return Orange;
            if (tag == "信息") return Blue;
            return TextSub;
        }
    }

    // ===== 圆角卡片 =====
    class CardPanel : Panel
    {
        public int Radius = 12;
        public CardPanel()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.UserPaint, true);
            BackColor = Color.Transparent;
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            int w = Width - 1, h = Height - 1;
            int r = Math.Min(Radius, Math.Min(w, h) / 2);
            if (r < 1) r = 1;
            using (GraphicsPath p = RoundPath(0, 0, w, h, r))
            {
                using (SolidBrush b = new SolidBrush(Theme.CardBg)) e.Graphics.FillPath(b, p);
                using (Pen pn = new Pen(Theme.Border)) e.Graphics.DrawPath(pn, p);
            }
        }
        public static GraphicsPath RoundPath(int x, int y, int w, int h, int r)
        {
            GraphicsPath p = new GraphicsPath();
            if (r * 2 > w) r = w / 2;
            if (r * 2 > h) r = h / 2;
            if (r < 1) r = 1;
            p.AddArc(x, y, r * 2, r * 2, 180, 90);
            p.AddArc(x + w - r * 2, y, r * 2, r * 2, 270, 90);
            p.AddArc(x + w - r * 2, y + h - r * 2, r * 2, r * 2, 0, 90);
            p.AddArc(x, y + h - r * 2, r * 2, r * 2, 90, 90);
            p.CloseFigure();
            return p;
        }
    }

    // ===== 小圆点 =====
    class DotCtl : Control
    {
        public Color C = Theme.Green;
        public DotCtl()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.UserPaint, true);
            Size = new Size(10, 10);
        }
        protected override void OnPaintBackground(PaintEventArgs e)
        {
            Color bg = Parent == null ? Theme.WindowBg : (Parent.BackColor == Color.Transparent ? Theme.CardBg : Parent.BackColor);
            e.Graphics.Clear(bg);
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (SolidBrush b = new SolidBrush(C)) e.Graphics.FillEllipse(b, 0, 0, Width - 1, Height - 1);
        }
    }

    // ===== 胶囊按钮 / 徽章 / 页签 =====
    class ChipCtl : Control
    {
        public string CText = "";
        public bool Filled = false;
        public bool Active = false;
        public Color Bg = Color.Empty;
        public Color Fg = Color.Empty;
        public int Radius = 8;
        public Font CFont = null;
        public bool Quiet = false;   // 纯展示，不响应鼠标
        public event EventHandler ChipClick;
        bool hover;

        public ChipCtl()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.UserPaint, true);
            Cursor = Cursors.Hand;
            Click += delegate { if (ChipClick != null) ChipClick(this, EventArgs.Empty); };
            if (!Quiet)
            {
                MouseEnter += delegate { hover = true; Invalidate(); };
                MouseLeave += delegate { hover = false; Invalidate(); };
            }
        }
        protected override void OnPaintBackground(PaintEventArgs e)
        {
            Color bg = Parent == null ? Theme.WindowBg : (Parent.BackColor == Color.Transparent ? Theme.CardBg : Parent.BackColor);
            e.Graphics.Clear(bg);
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            int w = Width - 1, h = Height - 1;
            Color bg;
            Color fg = !Fg.IsEmpty ? Fg : (Filled ? Color.White : Theme.TextMain);
            if (Filled) bg = hover ? ControlPaint.Dark(AccentLocal(), 4) : AccentLocal();
            else if (!Bg.IsEmpty) bg = Bg;
            else if (Active) bg = Theme.Dark ? Color.FromArgb(52, 56, 62) : Color.FromArgb(226, 230, 237);
            else bg = hover ? (Theme.Dark ? Color.FromArgb(45, 48, 54) : Color.FromArgb(247, 249, 251)) : Theme.CardBg;
            int r = Math.Min(Radius, Math.Min(w, h) / 2);
            using (GraphicsPath p = CardPanel.RoundPath(0, 0, w, h, r))
            {
                using (SolidBrush b = new SolidBrush(bg)) g.FillPath(b, p);
                if (!Filled) { using (Pen pn = new Pen(Theme.Border)) g.DrawPath(pn, p); }
            }
            Font f = CFont ?? Font;
            using (SolidBrush b = new SolidBrush(fg))
            {
                SizeF sz = g.MeasureString(CText, f);
                g.DrawString(CText, f, b, new PointF((Width - sz.Width) / 2f, (Height - sz.Height) / 2f));
            }
        }
        static Color AccentLocal() { return Theme.Accent; }
    }

    // ===== 侧栏导航项 =====
    class NavCtl : Control
    {
        public string CText = "";
        public bool Active = false;
        public event EventHandler NavClick;
        bool hover;
        public NavCtl()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.UserPaint, true);
            Cursor = Cursors.Hand;
            Click += delegate { if (NavClick != null) NavClick(this, EventArgs.Empty); };
            MouseEnter += delegate { hover = true; Invalidate(); };
            MouseLeave += delegate { hover = false; Invalidate(); };
        }
        protected override void OnPaintBackground(PaintEventArgs e)
        {
            Color bg = Parent == null ? Theme.WindowBg : (Parent.BackColor == Color.Transparent ? Theme.CardBg : Parent.BackColor);
            e.Graphics.Clear(bg);
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            if (Active)
            {
                using (GraphicsPath p = CardPanel.RoundPath(2, 2, Width - 5, Height - 5, 10))
                using (SolidBrush b = new SolidBrush(Theme.NavActiveBg)) g.FillPath(b, p);
            }
            else if (hover)
            {
                using (GraphicsPath p = CardPanel.RoundPath(2, 2, Width - 5, Height - 5, 10))
                using (SolidBrush b = new SolidBrush(Theme.Dark ? Color.FromArgb(40, 43, 49) : Color.FromArgb(233, 236, 240))) g.FillPath(b, p);
            }
            Font f = new Font("Microsoft YaHei UI", 10.5f, Active ? FontStyle.Bold : FontStyle.Regular);
            using (SolidBrush b = new SolidBrush(Active ? Theme.NavActiveText : Theme.NavText))
            {
                SizeF sz = g.MeasureString(CText, f);
                g.DrawString(CText, f, b, new PointF(14, (Height - sz.Height) / 2f));
            }
        }
    }

    // ===== iOS 式拨钮开关 =====
    class ToggleCtl : Control
    {
        bool onv;
        public bool On { get { return onv; } set { onv = value; Invalidate(); } }
        public event EventHandler Toggled;
        public ToggleCtl()
        {
            Size = new Size(44, 24);
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.UserPaint, true);
            Cursor = Cursors.Hand;
            Click += delegate { onv = !onv; Invalidate(); if (Toggled != null) Toggled(this, EventArgs.Empty); };
        }
        protected override void OnPaintBackground(PaintEventArgs e)
        {
            Color bg = Parent == null ? Theme.WindowBg : (Parent.BackColor == Color.Transparent ? Theme.CardBg : Parent.BackColor);
            e.Graphics.Clear(bg);
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            int w = Width - 1, h = Height - 1;
            Color track = onv ? Theme.Green : (Theme.Dark ? Color.FromArgb(73, 78, 87) : Color.FromArgb(201, 207, 216));
            using (GraphicsPath p = CardPanel.RoundPath(0, 0, w, h, h / 2))
            using (SolidBrush b = new SolidBrush(track)) e.Graphics.FillPath(b, p);
            int d = h - 6;
            int kx = onv ? w - d - 3 : 3;
            using (SolidBrush b = new SolidBrush(Color.White)) e.Graphics.FillEllipse(b, kx, (h - d) / 2, d, d);
        }
    }
    class RingCtl : Control
    {
        public double Frac = 0;
        public RingCtl()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.UserPaint, true);
            Size = new Size(22, 22);
        }
        protected override void OnPaintBackground(PaintEventArgs e)
        {
            Color bg = Parent == null ? Theme.WindowBg : (Parent.BackColor == Color.Transparent ? Theme.CardBg : Parent.BackColor);
            e.Graphics.Clear(bg);
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            int w = Width - 1, h = Height - 1;
            Rectangle box = new Rectangle(3, 3, w - 6, h - 6);
            using (Pen pt = new Pen(Theme.Track, 2.6f)) e.Graphics.DrawArc(pt, box, 0, 360);
            double f = Frac; if (f < 0) f = 0; if (f > 1) f = 1;
            using (Pen pg = new Pen(Theme.Green, 2.6f)) e.Graphics.DrawArc(pg, box, -90, (float)(360 * f));
        }
    }
    // ===== 主界面（第一版设计方案：侧栏 + 三页 + 激活页） =====
    class MainForm : Form
    {
        readonly AppConfig cfg;
        readonly Worker worker;
        readonly NotifyIcon tray;
        readonly System.Windows.Forms.Timer uiTimer;
        bool reallyExit;
        string ver = "1.0.0.0";
        DateTime lastSaveTime = DateTime.MinValue;
        int activePage = 0;
        int activeDayTab = 0;
        bool scrollLocked = false;
        readonly List<string> recentLines = new List<string>();

        // 侧栏
        Panel sideBar;
        NavCtl navHome, navSet, navLog;
        DotCtl dotSideStatus; Label lblSideStatus;
        DotCtl dotSideLic; Label lblSideLic; Label lblSideVer;

        // 首页
        Panel pageHome, mainArea;
        ChipCtl badgeLastCheck;
        ToggleCtl tglAuto;
        CardPanel cardStatus;
        DotCtl dotState; Label lblState, lblStateDetail;
        RingCtl ringCount;
        Label lblStat1v, lblStat2v, lblStat3v;
        CardPanel cardRecent;
        readonly Label[] recentTime = new Label[3];
        readonly Label[] recentTag = new Label[3];
        readonly Label[] recentMsg = new Label[3];

        // 账号与设置
        Panel pageSet;
        ChipCtl badgeLastSave;
        TextBox txtUser, txtPass;
        ToggleCtl tglAutoStart, tglAutoRun, tglNotify;
        NumericUpDown numOnline, numOffline, numUnknown;
        LinkLabel lnkClearPass, lnkClearPause;

        // 服务商选择
        ChipCtl[] svcChips;
        Label lblSvcNow, lblSvcHint;

        // 日志与诊断
        Panel pageLog;
        ChipCtl badgeKeep;
        ChipCtl tabDay0, tabDay1, tabDay2, btnScroll, btnClearLog, btnOpenLogDir;
        ListBox lstLog; Label lblAuthor;
        CardPanel cardDiag;
        DotCtl dotLic; Label lblLicState, lblApplyCode, lblDiagVer, lblDiagDir, lblDiagStat;
        ChipCtl btnCopyCode, btnReactivate, btnSelfDiag, btnExportZip;

        // 激活页（未激活时唯一界面）
        Panel actOverlay; CardPanel actCard;
        TextBox txtActApply, txtActCode;
        ChipCtl btnActCopy, btnActGo;
        Label lblActErr, lblActHint;
        LinkLabel lnkActExit;
        ChipCtl btnTheme;

        public MainForm(AppConfig c)
        {
            cfg = c;
            worker = new Worker(c);

            Text = "扬大校园网自动认证";
            ClientSize = new Size(920, 632);
            StartPosition = FormStartPosition.CenterScreen;
            MinimumSize = new Size(800, 580);
            Font = new Font("Microsoft YaHei UI", 9f);
            BackColor = Theme.WindowBg;
            DoubleBuffered = true;
            AutoScaleMode = AutoScaleMode.Dpi;
            try { Icon = MakeIcon(); } catch { }
            try { ver = System.Diagnostics.FileVersionInfo.GetVersionInfo(System.Windows.Forms.Application.ExecutablePath).FileVersion; } catch { }

            BuildSidebar();
            BuildHome();
            BuildSettings();
            BuildLogPage();
            BuildActivation();
            ShowPage(0);

            tray = new NotifyIcon();
            tray.Text = "扬大校园网自动认证（关窗=最小化到托盘，退出用右键菜单）";
            try { tray.Icon = MakeIcon(); } catch { tray.Icon = SystemIcons.Application; }
            tray.Visible = true;
            ContextMenuStrip menu = new ContextMenuStrip();
            menu.Items.Add("显示主界面", null, delegate { ShowFromTray(); });
            menu.Items.Add("立即检测", null, delegate { worker.CheckNow(); });
            menu.Items.Add("暂停 30 分钟", null, delegate { worker.PauseFor(TimeSpan.FromMinutes(30), "托盘暂停 30 分钟"); });
            menu.Items.Add("暂停到今天结束", null, delegate { worker.PauseFor(DateTime.Today.AddDays(1) - DateTime.Now, "托盘暂停到今天结束"); });
            menu.Items.Add("恢复自动认证", null, delegate { if (License.Expired()) { Logger.Warn("未激活：恢复操作已拦截"); } else { worker.Resume(); } });
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("退出", null, delegate { ReallyExit(); });
            tray.ContextMenuStrip = menu;
            tray.DoubleClick += delegate { ShowFromTray(); };
            tray.BalloonTipClicked += delegate { ShowFromTray(); };

            worker.Notify += OnNotify;
            Logger.LineAdded += OnLogLine;

            string u, p;
            if (Secrets.Load(out u, out p)) { txtUser.Text = u; txtPass.Text = p; }
            else
            {
                txtUser.Text = cfg.GetS("username", "");
                Logger.Warn("尚未保存账号密码，请到“账号与设置”填写后点“保存”，否则无法自动登录");
            }

            uiTimer = new System.Windows.Forms.Timer();
            uiTimer.Interval = 500;
            uiTimer.Tick += delegate { Refresh1(); };
            uiTimer.Start();

            Load += delegate
            {
                Refresh1();
                LoadDayTab(0);
                string[] snap = Logger.Snapshot();
                for (int i = 0; i < snap.Length; i++) PushRecent(snap[i], false);
                UpdateRecent();
                Logger.Info("界面已就绪。开机自启：" + (AutoStart.IsOn() ? "已开启" : "未开启"));
                worker.Start();
                try
                {
                    tray.BalloonTipTitle = "已在后台常驻运行";
                    tray.BalloonTipText = "关闭窗口只会最小化到托盘，只有托盘右键菜单“退出”才会结束。若托盘图标被折叠：设置→个性化→任务栏→其他系统托盘图标，把本程序开关打开。";
                    tray.ShowBalloonTip(10000);
                }
                catch { }
                if (License.Expired())
                {
                    try { worker.PauseFor(TimeSpan.FromDays(3650), "未激活，激活后才能使用"); } catch { }
                    ShowActivation();
                    Logger.Warn("程序未激活：把本机申请码发给作者换取激活码，输入后即可开始使用");
                }
                if (!Secrets.Exists()) Logger.Warn("提示：请先到“账号与设置”填写账号和密码并保存");
            };
        }

        // ---------- 布局 ----------
                void PaintLogo(object s, PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            int w = ((Control)s).Width - 1, h = ((Control)s).Height - 1;
            int r = Math.Min(16, Math.Min(w, h) / 2);
            try
            {
                using (Bitmap bm = MakeIcon().ToBitmap())
                using (GraphicsPath clip = CardPanel.RoundPath(0, 0, w, h, r))
                {
                    g.SetClip(clip);
                    g.DrawImage(bm, 0, 0, w + 1, h + 1);
                    return;
                }
            }
            catch { }
            using (GraphicsPath path = CardPanel.RoundPath(0, 0, w, h, r))
            using (LinearGradientBrush lb = new LinearGradientBrush(new Rectangle(0, 0, w + 2, h + 2), Color.FromArgb(59, 130, 246), Color.FromArgb(20, 184, 166), 45f))
                g.FillPath(lb, path);
            using (SolidBrush b = new SolidBrush(Color.FromArgb(210, 255, 255, 255)))
                g.FillEllipse(b, w - 18, h - 18, 9, 9);
        }

        Label MkLabel(Control parent, string text, int x, int y, int w, int h, float size, Color c, bool bold)
        {
            Label l = new Label();
            l.Text = text; l.Location = new Point(x, y); l.Size = new Size(w, h);
            l.Font = new Font("Microsoft YaHei UI", size, bold ? FontStyle.Bold : FontStyle.Regular);
            l.ForeColor = c; l.BackColor = Color.Transparent;
            parent.Controls.Add(l);
            return l;
        }

        public void ApplyThemeWalk()
        {
            System.Collections.Generic.Dictionary<Color, Color> m = Theme.Map(!Theme.Dark);
            WalkColor(this, m);
            Invalidate(true);
            try { Refresh(); } catch { }
        }
        void WalkColor(Control c, System.Collections.Generic.Dictionary<Color, Color> m)
        {
            if (c.BackColor != Color.Transparent && m.ContainsKey(c.BackColor)) c.BackColor = m[c.BackColor];
            if (m.ContainsKey(c.ForeColor)) c.ForeColor = m[c.ForeColor];
            foreach (Control k in c.Controls) WalkColor(k, m);
        }
        void MkUnderline(Control t)
        {
            EventHandler hook = null;
            hook = delegate
            {
                if (t.Parent == null) return;
                Panel u = new Panel(); u.Location = new Point(t.Left, t.Bottom); u.Size = new Size(t.Width, 2);
                u.BackColor = Theme.Border; u.Anchor = t.Anchor;
                t.Parent.Controls.Add(u);
                t.GotFocus += delegate { u.BackColor = Theme.Accent; };
                t.LostFocus += delegate { u.BackColor = Theme.Border; };
                t.ParentChanged -= hook;
            };
            if (t.Parent != null) hook(null, EventArgs.Empty); else t.ParentChanged += hook;
        }
        void BuildSidebar()
        {
            sideBar = new Panel();
            sideBar.Dock = DockStyle.Left;
            sideBar.Width = 212;
            sideBar.BackColor = Theme.WindowBg;
            sideBar.Padding = new Padding(0);
            sideBar.Paint += delegate(object s, PaintEventArgs e)
            {
                using (Pen pn = new Pen(Theme.Border)) e.Graphics.DrawLine(pn, sideBar.Width - 1, 0, sideBar.Width - 1, sideBar.Height);
            };
            Controls.Add(sideBar);

            Panel logo = new Panel();
            logo.Size = new Size(44, 44); logo.Location = new Point(20, 26);
            logo.Paint += PaintLogo;
            sideBar.Controls.Add(logo);

            MkLabel(sideBar, "校园网助手", 76, 28, 130, 24, 11.5f, Theme.TextMain, true);
            dotSideStatus = new DotCtl(); dotSideStatus.Location = new Point(77, 56); dotSideStatus.Size = new Size(8, 8); sideBar.Controls.Add(dotSideStatus);
            lblSideStatus = MkLabel(sideBar, "正在启动…", 91, 51, 120, 18, 8.5f, Theme.TextSub, false);

            navHome = new NavCtl(); navHome.CText = "首页"; navHome.Location = new Point(12, 100); navHome.Size = new Size(188, 38);
            navHome.NavClick += delegate { ShowPage(0); };
            sideBar.Controls.Add(navHome);
            navSet = new NavCtl(); navSet.CText = "账号与设置"; navSet.Location = new Point(12, 144); navSet.Size = new Size(188, 38);
            navSet.NavClick += delegate { ShowPage(1); };
            sideBar.Controls.Add(navSet);
            navLog = new NavCtl(); navLog.CText = "日志与诊断"; navLog.Location = new Point(12, 188); navLog.Size = new Size(188, 38);
            navLog.NavClick += delegate { ShowPage(2); };
            sideBar.Controls.Add(navLog);

            btnTheme = new ChipCtl();
            btnTheme.CText = Theme.Dark ? "切换浅色模式" : "切换深色模式";
            btnTheme.CFont = new Font("Microsoft YaHei UI", 9f);
            btnTheme.Location = new Point(22, ClientSize.Height - 100); btnTheme.Size = new Size(140, 28);
            btnTheme.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
            btnTheme.ChipClick += delegate
            {
                Theme.Apply(!Theme.Dark);
                try { cfg.Set("theme", Theme.Dark ? "dark" : "light"); cfg.Save(); } catch { }
                ApplyThemeWalk();
                btnTheme.CText = Theme.Dark ? "切换浅色模式" : "切换深色模式";
            };
            sideBar.Controls.Add(btnTheme);
            dotSideLic = new DotCtl(); dotSideLic.Location = new Point(22, ClientSize.Height - 62); dotSideLic.Size = new Size(8, 8);
            dotSideLic.Anchor = AnchorStyles.Bottom | AnchorStyles.Left; sideBar.Controls.Add(dotSideLic);
            lblSideLic = MkLabel(sideBar, "授权状态读取中…", 36, ClientSize.Height - 67, 170, 18, 9f, Theme.TextMain, true);
            lblSideLic.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
            lblSideVer = MkLabel(sideBar, "版本 " + ver, 22, ClientSize.Height - 42, 170, 18, 8.5f, Theme.TextSub, false);
            lblSideVer.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
        }

        Panel MkPage()
        {
            Panel pg = new Panel();
            pg.Dock = DockStyle.Fill;
            pg.BackColor = Theme.WindowBg;
            pg.Visible = false;
            mainArea.Controls.Add(pg);
            return pg;
        }

        void MkHeader(Panel pg, string title, string sub, ref ChipCtl badge)
        {
            MkLabel(pg, title, 0, 0, 240, 34, 17f, Theme.TextMain, true);
            MkLabel(pg, sub, 0, 36, 360, 20, 9.5f, Theme.TextSub, false);
            badge = new ChipCtl();
            badge.Quiet = true;
            badge.Location = new Point(pg.Width - 176, 3);
            badge.Size = new Size(176, 26);
            badge.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            pg.Controls.Add(badge);
        }

        void BuildHome()
        {
            mainArea = new Panel();
            mainArea.Dock = DockStyle.Fill;
            mainArea.BackColor = Theme.WindowBg;
            mainArea.Padding = new Padding(28, 26, 28, 18);
            Controls.Add(mainArea);
            mainArea.BringToFront();

            pageHome = MkPage();
            int W = pageHome.Width;
            if (W < 100) W = 920 - 212 - 56;

            MkHeader(pageHome, "首页", "正在为你守护校园网连接", ref badgeLastCheck);
            badgeLastCheck.CText = "上次检测 —";

            // 卡片：自动认证
            CardPanel cardAuto = new CardPanel();
            cardAuto.Location = new Point(0, 68); cardAuto.Size = new Size(W, 74);
            cardAuto.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            pageHome.Controls.Add(cardAuto);
            MkLabel(cardAuto, "自动认证", 18, 12, 160, 22, 11f, Theme.TextMain, true);
            MkLabel(cardAuto, "开启后掉线会自动重连，无需手动干预", 18, 42, 320, 18, 8.5f, Theme.TextSub, false);
            tglAuto = new ToggleCtl();
            tglAuto.Location = new Point(cardAuto.Width - 62, 25);
            tglAuto.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            cardAuto.Controls.Add(tglAuto);
            bool autoOn = cfg.GetB("auto_start", true);
            worker.Auto = autoOn;
            tglAuto.On = autoOn;
            Logger.Info("自动认证总开关：" + (autoOn ? "开" : "关") + "（config.ini auto_start）");
            tglAuto.Toggled += delegate
            {
                SetAutoRun(tglAuto.On, "总开关");
                worker.Wake();
            };

            // 卡片：状态
            cardStatus = new CardPanel();
            cardStatus.Location = new Point(0, 154); cardStatus.Size = new Size(W, 172);
            cardStatus.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            pageHome.Controls.Add(cardStatus);
            dotState = new DotCtl(); dotState.Location = new Point(20, 20); dotState.Size = new Size(12, 12); cardStatus.Controls.Add(dotState);
            lblState = MkLabel(cardStatus, "正在启动…", 42, 8, 380, 30, 14.5f, Theme.TextMain, true);
            lblStateDetail = MkLabel(cardStatus, "", 20, 48, cardStatus.Width - 40, 20, 9f, Theme.TextSub, false);
            lblStateDetail.AutoEllipsis = true;
            lblStateDetail.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            ringCount = new RingCtl(); ringCount.Location = new Point(cardStatus.Width - 48, 12); ringCount.Size = new Size(22, 22);
            ringCount.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            cardStatus.Controls.Add(ringCount);
            string[] statLabels = new string[] { "今日自动登录成功", "连续失败", "已守护时长" };
            for (int i = 0; i < 3; i++)
            {
                int x = 20 + i * 200;
                MkLabel(cardStatus, statLabels[i], x, 102, 180, 18, 8.5f, Theme.TextSub, false);
            }
            lblStat1v = MkLabel(cardStatus, "0 次", 20, 122, 180, 26, 13f, Theme.TextMain, true);
            lblStat2v = MkLabel(cardStatus, "0 次", 220, 122, 180, 26, 13f, Theme.TextMain, true);
            lblStat3v = MkLabel(cardStatus, "—", 420, 122, 180, 26, 13f, Theme.TextMain, true);

            // 操作按钮
            string[] names = new string[] { "立即检测", "立即登录一次", "暂停 30 分钟", "暂停到今天结束", "恢复" };
            int[] widths = new int[] { 90, 108, 108, 122, 70 };
            ChipCtl[] acts = new ChipCtl[5];
            int ax = 0;
            for (int i = 0; i < 5; i++)
            {
                ChipCtl ch = new ChipCtl();
                ch.CText = names[i];
                ch.Location = new Point(ax, 338);
                ch.Size = new Size(widths[i], 32);
                ch.CFont = new Font("Microsoft YaHei UI", 9f);
                pageHome.Controls.Add(ch);
                acts[i] = ch;
                ax += widths[i] + 10;
            }
            acts[0].ChipClick += delegate { worker.CheckNow(); };
            acts[1].ChipClick += delegate { if (License.AllowNow(true)) worker.AuthNow(); };
            acts[2].ChipClick += delegate { worker.PauseFor(TimeSpan.FromMinutes(30), "手动暂停 30 分钟"); };
            acts[3].ChipClick += delegate { worker.PauseFor(DateTime.Today.AddDays(1) - DateTime.Now, "手动暂停到今天结束"); };
            acts[4].ChipClick += delegate { if (License.Expired()) { Logger.Warn("未激活：恢复操作已拦截"); } else { worker.Resume(); } };

            // 卡片：最近事件
            cardRecent = new CardPanel();
            cardRecent.Location = new Point(0, 384); cardRecent.Size = new Size(W, 122);
            cardRecent.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            pageHome.Controls.Add(cardRecent);
            MkLabel(cardRecent, "最近事件", 18, 10, 160, 22, 11f, Theme.TextMain, true);
            for (int i = 0; i < 3; i++)
            {
                int y = 44 + i * 24;
                recentTime[i] = MkLabel(cardRecent, "", 18, y, 80, 18, 8.5f, Theme.TextSub, false);
                recentTime[i].Font = new Font("Consolas", 8.5f);
                recentTag[i] = MkLabel(cardRecent, "", 104, y, 40, 18, 8.5f, Theme.TextSub, true);
                recentMsg[i] = MkLabel(cardRecent, "", 148, y, cardRecent.Width - 168, 18, 8.5f, Theme.TextMain, false);
                recentMsg[i].AutoEllipsis = true;
                recentMsg[i].Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            }
        }

        void BuildSettings()
        {
            pageSet = MkPage();
            int W = pageSet.Width;
            if (W < 100) W = 920 - 212 - 56;

            MkHeader(pageSet, "账号与设置", "修改后点保存即可生效，不需要重启程序", ref badgeLastSave);
            badgeLastSave.CText = "尚未保存";

            // 卡片：校园网账号
            CardPanel cardAcc = new CardPanel();
            cardAcc.Location = new Point(0, 68); cardAcc.Size = new Size(W, 176);
            cardAcc.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            pageSet.Controls.Add(cardAcc);
            MkLabel(cardAcc, "校园网账号", 18, 12, 160, 22, 11f, Theme.TextMain, true);
            MkLabel(cardAcc, "账号", 18, 50, 40, 18, 9f, Theme.TextSub, false);
            txtUser = new TextBox();
            txtUser.Location = new Point(62, 46); txtUser.Size = new Size(210, 28);
            txtUser.BorderStyle = BorderStyle.None; txtUser.BackColor = Theme.InputBg; txtUser.ForeColor = Theme.TextMain;
            MkUnderline(txtUser);
            cardAcc.Controls.Add(txtUser);
            MkLabel(cardAcc, "密码", 292, 50, 40, 18, 9f, Theme.TextSub, false);
            txtPass = new TextBox();
            txtPass.Location = new Point(336, 46); txtPass.Size = new Size(210, 28);
            txtPass.BorderStyle = BorderStyle.None; txtPass.BackColor = Theme.InputBg; txtPass.ForeColor = Theme.TextMain;
            MkUnderline(txtPass);
            txtPass.UseSystemPasswordChar = true;
            cardAcc.Controls.Add(txtPass);
            ChipCtl btnSave = new ChipCtl();
            btnSave.CText = "保存"; btnSave.Filled = true;
            btnSave.Location = new Point(cardAcc.Width - 106, 46); btnSave.Size = new Size(88, 28);
            btnSave.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnSave.CFont = new Font("Microsoft YaHei UI", 9f);
            btnSave.ChipClick += delegate { SaveCred(); };
            cardAcc.Controls.Add(btnSave);
            MkLabel(cardAcc, "密码用 Windows 系统加密后存放在本机 secret.dat，不会上传到任何地方", 18, 96, cardAcc.Width - 36, 18, 8.5f, Theme.TextSub, false).Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

            // 卡片：开关三行
            CardPanel cardSw = new CardPanel();
                        // 服务商（认证通道）：自动 / 学校 / 移动 / 电信 / 联通
            MkLabel(cardAcc, "服务商", 18, 126, 52, 18, 9f, Theme.TextSub, false);
            string[] svcShort = new string[] { "自动", "学校", "移动", "电信", "联通" };
            string[] svcFull = new string[] { "", "学校互联网服务", "移动互联网服务", "电信互联网服务", "联通互联网服务" };
            svcChips = new ChipCtl[svcShort.Length];
            for (int i = 0; i < svcShort.Length; i++)
            {
                ChipCtl c = new ChipCtl();
                c.CText = svcShort[i];
                c.CFont = new Font("Microsoft YaHei UI", 9f);
                c.Location = new Point(70 + i * 66, 122);
                c.Size = new Size(58, 26);
                int idx = i;
                c.ChipClick += delegate
                {
                    cfg.Set("service", svcFull[idx]);
                    cfg.Save();
                    SyncSvcChips();
                    worker.Wake();
                    Logger.Info("服务商已设为：" + (svcFull[idx].Length == 0 ? "自动（逐个尝试）" : svcFull[idx]));
                };
                cardAcc.Controls.Add(c);
                svcChips[i] = c;
            }
            lblSvcNow = MkLabel(cardAcc, "", 406, 126, cardAcc.Width - 424, 18, 9f, Theme.Accent, false);
            lblSvcNow.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            lblSvcHint = MkLabel(cardAcc, "不确定就选“自动”：会优先用上次成功的服务商，再逐个尝试；登录成功后自动记住", 18, 154, cardAcc.Width - 36, 18, 8.5f, Theme.TextSub, false);
            lblSvcHint.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            SyncSvcChips();
            cardSw.Location = new Point(0, 256); cardSw.Size = new Size(W, 176);
            cardSw.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            pageSet.Controls.Add(cardSw);
            string[] swTitles = new string[] { "开机自动启动", "启动后自动开始认证", "托盘通知" };
            string[] swSubs = new string[] { "跟随 Windows 登录自动运行", "关闭后需要手动点“立即检测”", "认证成功或失败时弹出轻提示" };
            tglAutoStart = new ToggleCtl();
            tglAutoRun = new ToggleCtl();
            tglNotify = new ToggleCtl();
            ToggleCtl[] sws = new ToggleCtl[] { tglAutoStart, tglAutoRun, tglNotify };
            for (int i = 0; i < 3; i++)
            {
                int y = 12 + i * 56;
                MkLabel(cardSw, swTitles[i], 18, y + 2, 220, 20, 10.5f, Theme.TextMain, true);
                MkLabel(cardSw, swSubs[i], 18, y + 26, 320, 18, 8.5f, Theme.TextSub, false);
                sws[i].Location = new Point(cardSw.Width - 62, y + 14);
                sws[i].Anchor = AnchorStyles.Top | AnchorStyles.Right;
                cardSw.Controls.Add(sws[i]);
                if (i < 2)
                {
                    Panel dv = new Panel();
                    dv.Location = new Point(18, y + 50); dv.Size = new Size(cardSw.Width - 36, 1);
                    dv.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
                    dv.BackColor = Theme.Divider;
                    dv.Paint += delegate(object s, PaintEventArgs e) { using (SolidBrush b = new SolidBrush(Theme.Divider)) e.Graphics.FillRectangle(b, 0, 0, dv.Width, 1); };
                    cardSw.Controls.Add(dv);
                }
            }
            tglAutoStart.On = AutoStart.IsOn();
            tglAutoStart.Toggled += delegate
            {
                AutoStart.Set(tglAutoStart.On);
                Logger.Info(tglAutoStart.On ? "已设置开机自动启动" : "已取消开机自动启动");
            };
            tglAutoRun.On = cfg.GetB("auto_start", true);
            tglAutoRun.Toggled += delegate { SetAutoRun(tglAutoRun.On, "设置页开关"); worker.Wake(); };
            tglNotify.On = cfg.GetB("notify", true);
            tglNotify.Toggled += delegate
            {
                cfg.Set("notify", tglNotify.On ? "1" : "0");
                cfg.Save();
                Logger.Info("托盘通知：" + (tglNotify.On ? "开" : "关"));
            };

            // 卡片：检测间隔
            CardPanel cardIv = new CardPanel();
            cardIv.Location = new Point(0, 444); cardIv.Size = new Size(W, 120);
            cardIv.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            pageSet.Controls.Add(cardIv);
            MkLabel(cardIv, "检测间隔", 18, 12, 160, 22, 11f, Theme.TextMain, true);
            string[] ivLabels = new string[] { "已认证时", "掉线重连时", "非校园网时" };
            numOnline = new NumericUpDown();
            numOffline = new NumericUpDown();
            numUnknown = new NumericUpDown();
            NumericUpDown[] nums = new NumericUpDown[] { numOnline, numOffline, numUnknown };
            string[] keys = new string[] { "interval_online_ms", "interval_offline_ms", "interval_unknown_ms" };
            for (int i = 0; i < 3; i++)
            {
                int x = 18 + i * 200;
                MkLabel(cardIv, ivLabels[i], x, 44, 100, 18, 8.5f, Theme.TextSub, false);
                nums[i].Location = new Point(x, 64); nums[i].Size = new Size(90, 26);
                nums[i].BackColor = Theme.InputBg; nums[i].ForeColor = Theme.TextMain; nums[i].BorderStyle = BorderStyle.None;
                MkUnderline(nums[i]);
                nums[i].Minimum = 3; nums[i].Maximum = 600;
                int cfgVal = cfg.GetI(keys[i], i == 2 ? 10000 : 3000);
                nums[i].Value = Math.Min(600, Math.Max(3, cfgVal / 1000));
                NumericUpDown n = nums[i]; string key = keys[i];
                n.ValueChanged += delegate
                {
                    cfg.Set(key, ((int)n.Value * 1000).ToString(CultureInfo.InvariantCulture));
                    cfg.Save();
                    worker.Wake();
                };
                if ((int)nums[i].Value * 1000 != cfgVal)
                {
                    cfg.Set(key, ((int)nums[i].Value * 1000).ToString(CultureInfo.InvariantCulture));
                    cfg.Save();
                }
                cardIv.Controls.Add(nums[i]);
            }
            MkLabel(cardIv, "推荐值 3 / 3 / 10 秒；间隔越短越灵敏，流量略增", 18, 96, cardIv.Width - 36, 18, 8.5f, Theme.TextSub, false).Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

            // 红色链接
            lnkClearPass = new LinkLabel();
            lnkClearPass.Text = "清除已保存密码";
            lnkClearPass.Location = new Point(2, 566); lnkClearPass.Size = new Size(140, 20);
            lnkClearPass.Font = new Font("Microsoft YaHei UI", 9f);
            lnkClearPass.LinkColor = Theme.Red; lnkClearPass.ActiveLinkColor = Theme.Red;
            lnkClearPass.LinkClicked += delegate
            {
                if (MessageBox.Show("确定清除已保存的账号密码吗？\r\n清除后自动认证将无法登录，直到重新填写。", Text, MessageBoxButtons.YesNo) == DialogResult.Yes)
                {
                    try { Secrets.Delete(); } catch (Exception ex) { Logger.Error("清除密码失败：" + ex.Message); return; }
                    txtUser.Text = ""; txtPass.Text = "";
                    Logger.Warn("已清除保存的密码");
                }
            };
            pageSet.Controls.Add(lnkClearPass);
            Label dotSep = MkLabel(pageSet, "·", 146, 566, 14, 20, 9f, Theme.TextSub, false);
            lnkClearPause = new LinkLabel();
            lnkClearPause.Text = "清除暂停记录";
            lnkClearPause.Location = new Point(164, 566); lnkClearPause.Size = new Size(110, 20);
            lnkClearPause.Font = new Font("Microsoft YaHei UI", 9f);
            lnkClearPause.LinkColor = Theme.Red; lnkClearPause.ActiveLinkColor = Theme.Red;
            lnkClearPause.LinkClicked += delegate
            {
                if (MessageBox.Show("确定清除暂停记录并立即恢复自动认证吗？", Text, MessageBoxButtons.YesNo) == DialogResult.Yes)
                {
                    if (License.Expired()) { Logger.Warn("未激活：恢复操作已拦截"); } else { worker.Resume(); }
                    Logger.Ok("已清除暂停记录，恢复自动认证");
                }
            };
            pageSet.Controls.Add(lnkClearPause);
        }

        void BuildLogPage()
        {
            pageLog = MkPage();
            int W = pageLog.Width;
            if (W < 100) W = 920 - 212 - 56;

            MkHeader(pageLog, "日志与诊断", "出问题时先看这一页", ref badgeKeep);
            badgeKeep.CText = "保留最近 14 天";

            // 日志卡片
            CardPanel cardLog = new CardPanel();
            cardLog.Location = new Point(0, 68); cardLog.Size = new Size(W, 276);
            cardLog.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            pageLog.Controls.Add(cardLog);
            tabDay0 = new ChipCtl(); tabDay1 = new ChipCtl(); tabDay2 = new ChipCtl();
            ChipCtl[] tabs = new ChipCtl[] { tabDay0, tabDay1, tabDay2 };
            string d0 = DateTime.Now.ToString("MM-dd");
            string d1 = DateTime.Now.AddDays(-1).ToString("MM-dd");
            string d2 = DateTime.Now.AddDays(-2).ToString("MM-dd");
            string[] tabTexts = new string[] { "今天 " + d0, d1, d2 };
            int[] tabW = new int[] { 108, 62, 62 };
            int tx = 16;
            for (int i = 0; i < 3; i++)
            {
                tabs[i].CText = tabTexts[i];
                tabs[i].Location = new Point(tx, 14);
                tabs[i].Size = new Size(tabW[i], 26);
                tabs[i].CFont = new Font("Microsoft YaHei UI", 8.5f);
                int idx = i;
                tabs[i].ChipClick += delegate { LoadDayTab(idx); };
                cardLog.Controls.Add(tabs[i]);
                tx += tabW[i] + 8;
            }
            btnScroll = new ChipCtl(); btnScroll.CText = "暂停滚动";
            btnScroll.Location = new Point(cardLog.Width - 260, 14); btnScroll.Size = new Size(78, 26);
            btnScroll.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnScroll.CFont = new Font("Microsoft YaHei UI", 8.5f);
            btnScroll.ChipClick += delegate { scrollLocked = !scrollLocked; btnScroll.CText = scrollLocked ? "继续滚动" : "暂停滚动"; };
            cardLog.Controls.Add(btnScroll);
            btnClearLog = new ChipCtl(); btnClearLog.CText = "清屏";
            btnClearLog.Location = new Point(cardLog.Width - 176, 14); btnClearLog.Size = new Size(58, 26);
            btnClearLog.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnClearLog.CFont = new Font("Microsoft YaHei UI", 8.5f);
            btnClearLog.ChipClick += delegate { lstLog.Items.Clear(); };
            cardLog.Controls.Add(btnClearLog);
            btnOpenLogDir = new ChipCtl(); btnOpenLogDir.CText = "打开日志目录";
            btnOpenLogDir.Location = new Point(cardLog.Width - 112, 14); btnOpenLogDir.Size = new Size(96, 26);
            btnOpenLogDir.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnOpenLogDir.CFont = new Font("Microsoft YaHei UI", 8.5f);
            btnOpenLogDir.ChipClick += delegate { OpenLog(); };
            cardLog.Controls.Add(btnOpenLogDir);

            lstLog = new ListBox();
            lstLog.Location = new Point(16, 50); lstLog.Size = new Size(cardLog.Width - 32, cardLog.Height - 92);
            lstLog.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            lstLog.BorderStyle = BorderStyle.None;
            lstLog.BackColor = Theme.CardBg;
            lstLog.DrawMode = DrawMode.OwnerDrawFixed;
            lstLog.ItemHeight = 22;
            lstLog.Font = new Font("Consolas", 9f);
                                    pageLog.Resize += delegate
            {
                cardLog.Location = new Point(0, 68);
                int diagY = pageLog.Height - 270;
                cardLog.Size = new Size(pageLog.Width, diagY - 80);
                if (cardDiag != null)
                {
                    cardDiag.Location = new Point(0, diagY);
                    cardDiag.Size = new Size(pageLog.Width, 240);
                }
                lstLog.Size = new Size(cardLog.Width - 32, cardLog.Height - 66);
                if (lblAuthor != null && cardDiag != null)
                {
                    lblAuthor.Location = new Point(pageLog.Width - 16 - lblAuthor.Width, pageLog.Height - 27);
                }
            };;
            lstLog.DrawItem += delegate(object s, DrawItemEventArgs e)
            {
                if (e.Index < 0) return;
                string line = (string)lstLog.Items[e.Index];
                using (SolidBrush bg = new SolidBrush(Theme.CardBg)) e.Graphics.FillRectangle(bg, e.Bounds);
                string time = "", tag = "", msg = line;
                try
                {
                    if (line.Length > 20)
                    {
                        time = line.Substring(11, 8);
                        int b1 = line.IndexOf('[');
                        int b2 = line.IndexOf(']');
                        if (b1 >= 0 && b2 > b1)
                        {
                            tag = line.Substring(b1 + 1, b2 - b1 - 1);
                            msg = line.Substring(b2 + 2);
                        }
                    }
                }
                catch { }
                using (SolidBrush b1 = new SolidBrush(Theme.TextSub)) e.Graphics.DrawString(time, lstLog.Font, b1, e.Bounds.Left + 2, e.Bounds.Top + 3);
                using (SolidBrush b2 = new SolidBrush(Theme.LevelColor(tag)))
                {
                    Font tf = new Font("Microsoft YaHei UI", 8.5f, FontStyle.Bold);
                    e.Graphics.DrawString(tag, tf, b2, e.Bounds.Left + 86, e.Bounds.Top + 3);
                }
                using (SolidBrush b3 = new SolidBrush(Theme.TextMain)) e.Graphics.DrawString(msg, lstLog.Font, b3, e.Bounds.Left + 132, e.Bounds.Top + 3);
                if ((e.State & DrawItemState.Selected) != 0)
                {
                    using (Pen pn = new Pen(Theme.Border)) e.Graphics.DrawRectangle(pn, e.Bounds.Left, e.Bounds.Top, e.Bounds.Width - 1, e.Bounds.Height - 1);
                }
            };
            cardLog.Controls.Add(lstLog);

            // 诊断与授权卡片
            cardDiag = new CardPanel();
            cardDiag.Location = new Point(0, 356); cardDiag.Size = new Size(W, 196);
            cardDiag.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            pageLog.Controls.Add(cardDiag);
            MkLabel(cardDiag, "诊断与授权", 18, 12, 160, 22, 11f, Theme.TextMain, true);
            MkLabel(cardDiag, "授权状态", 18, 48, 70, 18, 9f, Theme.TextSub, false);
            dotLic = new DotCtl(); dotLic.Location = new Point(100, 52); dotLic.Size = new Size(9, 9); cardDiag.Controls.Add(dotLic);
            lblLicState = MkLabel(cardDiag, "授权状态读取中…", 116, 46, 300, 20, 9.5f, Theme.TextMain, true);
            MkLabel(cardDiag, "本机申请码", 18, 84, 80, 18, 9f, Theme.TextSub, false);
            lblApplyCode = MkLabel(cardDiag, "", 104, 82, 210, 20, 9.5f, Theme.TextMain, true);
            lblApplyCode.Font = new Font("Consolas", 9.5f, FontStyle.Bold);
            try { lblApplyCode.Text = MachineInfo.ApplyCode(); } catch { }
            btnCopyCode = new ChipCtl(); btnCopyCode.CText = "复制";
            btnCopyCode.Location = new Point(320, 80); btnCopyCode.Size = new Size(58, 26);
            btnCopyCode.CFont = new Font("Microsoft YaHei UI", 8.5f);
            btnCopyCode.ChipClick += delegate { CopyApplyCode(); };
            cardDiag.Controls.Add(btnCopyCode);
            btnReactivate = new ChipCtl(); btnReactivate.CText = "重新激活";
            btnReactivate.Location = new Point(384, 80); btnReactivate.Size = new Size(84, 26);
            btnReactivate.CFont = new Font("Microsoft YaHei UI", 8.5f);
            btnReactivate.ChipClick += delegate { ShowActivation(); };
            cardDiag.Controls.Add(btnReactivate);
            btnSelfDiag = new ChipCtl(); btnSelfDiag.CText = "运行自检";
            btnSelfDiag.Location = new Point(18, 120); btnSelfDiag.Size = new Size(96, 28);
            btnSelfDiag.CFont = new Font("Microsoft YaHei UI", 9f);
            btnSelfDiag.ChipClick += delegate { RunDiag(true); };
            cardDiag.Controls.Add(btnSelfDiag);
            btnExportZip = new ChipCtl(); btnExportZip.CText = "导出诊断包（到桌面）";
            btnExportZip.Location = new Point(122, 120); btnExportZip.Size = new Size(150, 28);
            btnExportZip.CFont = new Font("Microsoft YaHei UI", 9f);
            btnExportZip.ChipClick += delegate { ExportDiag(); };
            cardDiag.Controls.Add(btnExportZip);
            MkLabel(cardDiag, "版本", 18, 162, 100, 16, 8.5f, Theme.TextSub, false);
            MkLabel(cardDiag, "数据目录", 218, 162, 100, 16, 8.5f, Theme.TextSub, false);
            MkLabel(cardDiag, "今日成功 / 失败", 418, 162, 120, 16, 8.5f, Theme.TextSub, false);
            lblDiagVer = MkLabel(cardDiag, ver, 18, 178, 100, 18, 9.5f, Theme.TextMain, true);
            lblDiagDir = MkLabel(cardDiag, "", 218, 178, 200, 18, 9f, Theme.TextMain, true);
            lblDiagDir.AutoEllipsis = true;
            try { lblDiagDir.Text = AppPaths.Dir; } catch { }
            lblDiagStat = MkLabel(cardDiag, "0 / 0", 418, 178, 120, 18, 9.5f, Theme.TextMain, true);
            lblAuthor = MkLabel(pageLog, "作者：Georgia", 546, 178, 90, 18, 8.5f, Theme.TextSub, false);
            lblAuthor.AutoSize = true;
        }

        void BuildActivation()
        {
            actOverlay = new Panel();
            actOverlay.Dock = DockStyle.Fill;
            actOverlay.BackColor = Theme.WindowBg;
            actOverlay.Visible = false;
            Controls.Add(actOverlay);
            actOverlay.BringToFront();

            actCard = new CardPanel();
            actCard.Size = new Size(440, 506);
            actCard.Location = new Point((actOverlay.Width - 440) / 2, Math.Max(10, (actOverlay.Height - 506) / 2));
            actOverlay.Controls.Add(actCard);
            actOverlay.Resize += delegate
            {
                actCard.Location = new Point(Math.Max(10, (actOverlay.Width - actCard.Width) / 2), Math.Max(10, (actOverlay.Height - actCard.Height) / 2));
            };

            Panel logo = new Panel();
            logo.Size = new Size(64, 64); logo.Location = new Point((440 - 64) / 2, 34);
            logo.Paint += PaintLogo;
            actCard.Controls.Add(logo);
            MkLabel(actCard, "扬大校园网自动认证", 0, 106, 440, 30, 14f, Theme.TextMain, true).TextAlign = ContentAlignment.MiddleCenter;
            MkLabel(actCard, "输入激活码后即可开始自动守护你的校园网", 0, 138, 440, 20, 9.5f, Theme.TextSub, false).TextAlign = ContentAlignment.MiddleCenter;
            MkLabel(actCard, "本机申请码", 44, 176, 120, 18, 8.5f, Theme.TextSub, false);
            txtActApply = new TextBox();
            txtActApply.Location = new Point(44, 198); txtActApply.Size = new Size(280, 30);
            txtActApply.BorderStyle = BorderStyle.None; txtActApply.BackColor = Theme.InputBg; txtActApply.ForeColor = Theme.TextMain;
            MkUnderline(txtActApply);
            txtActApply.ReadOnly = true; txtActApply.Font = new Font("Consolas", 10f);
            try { txtActApply.Text = MachineInfo.ApplyCode(); } catch { }
            actCard.Controls.Add(txtActApply);
            btnActCopy = new ChipCtl(); btnActCopy.CText = "复制";
            btnActCopy.Location = new Point(332, 200); btnActCopy.Size = new Size(64, 26);
            btnActCopy.CFont = new Font("Microsoft YaHei UI", 8.5f);
            btnActCopy.ChipClick += delegate { CopyApplyCode(); };
            actCard.Controls.Add(btnActCopy);
            MkLabel(actCard, "激活码", 44, 240, 120, 18, 8.5f, Theme.TextSub, false);
            txtActCode = new TextBox();
            txtActCode.Location = new Point(44, 262); txtActCode.Size = new Size(352, 30);
            txtActCode.BorderStyle = BorderStyle.None; txtActCode.BackColor = Theme.InputBg; txtActCode.ForeColor = Theme.TextMain;
            MkUnderline(txtActCode);
            txtActCode.Font = new Font("Consolas", 10f);
            actCard.Controls.Add(txtActCode);
            lblActHint = MkLabel(actCard, "激活码较长，复制后整段粘贴即可", 50, 266, 340, 22, 10f, Theme.TextSub, false);
            lblActHint.Font = new Font("Consolas", 10f);
            lblActHint.BackColor = Theme.InputBg;
            lblActHint.Cursor = Cursors.IBeam;
            lblActHint.Click += delegate { txtActCode.Focus(); };
            txtActCode.GotFocus += delegate { lblActHint.Visible = false; };
            txtActCode.LostFocus += delegate { lblActHint.Visible = txtActCode.Text.Length == 0; };
            lblActHint.BringToFront();
            MkLabel(actCard, "粘贴时会自动忽略空格与横线", 44, 296, 300, 18, 8.5f, Theme.TextSub, false);
            lblActErr = MkLabel(actCard, "", 44, 314, 352, 18, 8.5f, Theme.Red, false);
            lblActErr.TextAlign = ContentAlignment.MiddleCenter;
            lblActErr.Visible = false;
            btnActGo = new ChipCtl(); btnActGo.CText = "激活"; btnActGo.Filled = true;
            btnActGo.Location = new Point(44, 338); btnActGo.Size = new Size(352, 40);
            btnActGo.CFont = new Font("Microsoft YaHei UI", 11f, FontStyle.Bold);
            btnActGo.ChipClick += delegate
            {
                string msg;
                bool ok = License.Activate(txtActCode.Text, out msg);
                if (!ok) { lblActErr.Text = msg; lblActErr.Visible = true; } else lblActErr.Visible = false;
                if (ok)
                {
                    actOverlay.Visible = false;
                    txtActCode.Text = "";
                    RefreshLicense();
                    License.ResumeIfActivated(worker);
                    Refresh1();
                    Logger.Ok("激活成功，本机已授权，自动认证已恢复");
                    try
                    {
                        tray.BalloonTipTitle = "激活成功";
                        tray.BalloonTipText = "已开始自动守护你的校园网。";
                        tray.BalloonTipIcon = ToolTipIcon.Info;
                        tray.ShowBalloonTip(4000);
                    }
                    catch { }
                }
            };
            actCard.Controls.Add(btnActGo);
            MkLabel(actCard, "版本 " + ver + " · 激活码仅对本机有效，永久使用", 0, 412, 440, 18, 8.5f, Theme.TextSub, false).TextAlign = ContentAlignment.MiddleCenter;
            lnkActExit = new LinkLabel();
            lnkActExit.Text = "退出程序";
            lnkActExit.Location = new Point(370, 470); lnkActExit.Size = new Size(60, 20);
            lnkActExit.Font = new Font("Microsoft YaHei UI", 8.5f);
            lnkActExit.LinkColor = Theme.TextSub; lnkActExit.ActiveLinkColor = Theme.TextSub;
            lnkActExit.LinkClicked += delegate { ReallyExit(); };
            actCard.Controls.Add(lnkActExit);
        }

        void ShowActivation()
        {
            actOverlay.Visible = true;
            actOverlay.BringToFront();
            RefreshLicense();
        }

        void ShowPage(int i)
        {
            activePage = i;
            pageHome.Visible = i == 0;
            pageSet.Visible = i == 1;
            pageLog.Visible = i == 2;
            navHome.Active = i == 0; navHome.Invalidate();
            navSet.Active = i == 1; navSet.Invalidate();
            navLog.Active = i == 2; navLog.Invalidate();
            if (i == 1) SyncSvcChips();
            if (i == 2) LoadDayTab(activeDayTab);
        }

        void SyncSvcChips()
        {
            if (svcChips == null) return;
            string[] full = new string[] { "", "学校互联网服务", "移动互联网服务", "电信互联网服务", "联通互联网服务" };
            string cur = cfg.GetS("service", "").Trim();
            string learned = cfg.GetS("service_learned", "").Trim();
            for (int i = 0; i < svcChips.Length && i < full.Length; i++)
            {
                bool on = cur.Length > 0
                    ? string.Equals(cur, full[i], StringComparison.OrdinalIgnoreCase)
                    : (i == 0 || string.Equals(learned, full[i], StringComparison.OrdinalIgnoreCase));
                svcChips[i].Filled = on;
                svcChips[i].Invalidate();
            }
            string now = cur.Length == 0 ? "自动" : cur;
            if (learned.Length > 0) now += "（上次成功：" + learned + "）";
            if (lblSvcNow != null) lblSvcNow.Text = "当前：" + now;
        }

        void SetAutoRun(bool on, string from)
        {
            worker.Auto = on;
            cfg.Set("auto_start", on ? "1" : "0");
            cfg.Save();
            tglAuto.On = on;
            tglAutoRun.On = on;
            Logger.Info((on ? "自动认证开关：开" : "自动认证开关：关") + "（" + from + "）");
        }
        // ---------- 业务与刷新 ----------
        void SaveCred()
        {
            string u = txtUser.Text.Trim();
            string p = txtPass.Text;
            if (u.Length == 0) { ShowPage(1); MessageBox.Show("请填写账号。", Text); return; }
            if (p.Length == 0) { ShowPage(1); MessageBox.Show("请填写密码。", Text); return; }
            try
            {
                Secrets.Save(u, p);
                cfg.Set("username", u);
                cfg.Save();
                lastSaveTime = DateTime.Now;
                Logger.Ok("账号密码已保存（密码已用系统 DPAPI 加密，只有当前 Windows 账户能解开）");
                if (License.Expired()) { Logger.Warn("未激活：恢复操作已拦截"); } else { worker.Resume(); }
                MessageBox.Show("已保存。程序会开始自动认证。", Text);
            }
            catch (Exception ex)
            {
                Logger.Error("保存凭据失败：" + ex.Message);
                MessageBox.Show("保存失败：" + ex.Message, Text);
            }
        }

        void OnLogLine(string line)
        {
            try
            {
                if (IsDisposed) return;
                if (InvokeRequired) { BeginInvoke(new Action<string>(OnLogLine), line); return; }
                if (activeDayTab == 0)
                {
                    lstLog.Items.Add(line);
                    while (lstLog.Items.Count > 400) lstLog.Items.RemoveAt(0);
                    if (!scrollLocked) lstLog.TopIndex = lstLog.Items.Count - 1;
                }
                PushRecent(line, true);
            }
            catch { }
        }

        void PushRecent(string line, bool redraw)
        {
            recentLines.Add(line);
            while (recentLines.Count > 3) recentLines.RemoveAt(0);
            if (redraw) UpdateRecent();
        }

        void UpdateRecent()
        {
            for (int i = 0; i < 3; i++)
            {
                int row = recentLines.Count - 1 - i;   // 最新在最上
                if (row < 0)
                {
                    recentTime[i].Text = ""; recentTag[i].Text = ""; recentMsg[i].Text = "";
                    continue;
                }
                string line = recentLines[row];
                string time = "", tag = "", msg = line;
                try
                {
                    if (line.Length > 20)
                    {
                        time = line.Substring(11, 8);
                        int b1 = line.IndexOf('[');
                        int b2 = line.IndexOf(']');
                        if (b1 >= 0 && b2 > b1) { tag = line.Substring(b1 + 1, b2 - b1 - 1); msg = line.Substring(b2 + 2); }
                    }
                }
                catch { }
                if (recentTime[i].Text != time) recentTime[i].Text = time;
                if (recentTag[i].Text != tag) recentTag[i].Text = tag;
                recentTag[i].ForeColor = Theme.LevelColor(tag);
                if (recentMsg[i].Text != msg) recentMsg[i].Text = msg;
            }
        }

        void LoadDayTab(int i)
        {
            activeDayTab = i;
            tabDay0.Active = i == 0; tabDay0.Invalidate();
            tabDay1.Active = i == 1; tabDay1.Invalidate();
            tabDay2.Active = i == 2; tabDay2.Invalidate();
            lstLog.Items.Clear();
            try
            {
                if (i == 0)
                {
                    string[] snap = Logger.Snapshot();
                    for (int k = 0; k < snap.Length; k++) lstLog.Items.Add(snap[k]);
                }
                else
                {
                    string f = System.IO.Path.Combine(AppPaths.LogDir, DateTime.Now.AddDays(-i).ToString("yyyy-MM-dd") + ".log");
                    if (System.IO.File.Exists(f))
                    {
                        string[] lines = System.IO.File.ReadAllLines(f);
                        int start = lines.Length > 400 ? lines.Length - 400 : 0;
                        for (int k = start; k < lines.Length; k++) lstLog.Items.Add(lines[k]);
                    }
                    else
                    {
                        lstLog.Items.Add("（这一天没有日志）");
                    }
                }
            }
            catch (Exception ex) { lstLog.Items.Add("读取日志失败：" + ex.Message); }
            if (lstLog.Items.Count > 0) lstLog.TopIndex = lstLog.Items.Count - 1;
        }

        void Refresh1()
        {
            // 状态卡
            string stateText;
            Color c;
            if (!License.Activated && actOverlay.Visible) { stateText = "未激活"; c = Theme.Orange; }
            else if (!worker.Auto) { stateText = "已关闭自动认证"; c = Theme.TextSub; }
            else if (worker.IsPaused()) { stateText = "已暂停"; c = Theme.Orange; }
            else if (worker.NeedHuman) { stateText = "需要你手动登录一次"; c = Theme.Red; }
            else
            {
                switch (worker.LastState)
                {
                    case NetState.Online: stateText = "已认证"; c = Theme.Green; break;
                    case NetState.Offline: stateText = "未认证（正在自动登录）"; c = Theme.Red; break;
                    default: stateText = "网络不可达 / 未在校园网"; c = Theme.TextSub; break;
                }
            }
            if (lblState.Text != stateText) lblState.Text = stateText;
            if (lblState.ForeColor != c) lblState.ForeColor = c;
            if (dotState.C != c) { dotState.C = c; dotState.Invalidate(); }

            string d = worker.LastDetail;
            if (worker.NeedHuman && worker.NeedHumanReason.Length > 0) d = worker.NeedHumanReason;
            string tail;
            if (!worker.Auto || worker.IsPaused() || worker.NeedHuman) tail = worker.IsPaused() ? "暂停中" + worker.RemainingText() : "";
            else
            {
                double s = (worker.NextCheck - DateTime.Now).TotalSeconds;
                if (s < 0) s = 0;
                tail = "· 下一次检测还有 " + ((int)Math.Ceiling(s)) + " 秒";
            }
            string detail = (d.Length > 0 ? d + " " : "") + tail;
            if (lblStateDetail.Text != detail) lblStateDetail.Text = detail;

            // 进度条：本次探测周期已过比例
            double rf = 0;
            if (worker.Auto && !worker.IsPaused() && !worker.NeedHuman && worker.NextCheck > worker.LastCheck)
            {
                double total = (worker.NextCheck - worker.LastCheck).TotalSeconds;
                if (total > 0.5)
                {
                    rf = 1 - (worker.NextCheck - DateTime.Now).TotalSeconds / total;
                    if (rf < 0) rf = 0; if (rf > 1) rf = 1;
                }
            }
            if (ringCount.Frac != rf) { ringCount.Frac = rf; ringCount.Invalidate(); }

            // 徽章与统计
            string lc = "上次检测 " + (worker.LastCheck == DateTime.MinValue ? "—" : worker.LastCheck.ToString("HH:mm:ss"));
            if (badgeLastCheck.CText != lc) badgeLastCheck.CText = lc;
            string s1 = worker.TodayOk + " 次"; if (lblStat1v.Text != s1) lblStat1v.Text = s1;
            string s2 = worker.FailStreak + " 次"; if (lblStat2v.Text != s2) lblStat2v.Text = s2;
            string s3 = Elapsed(); if (lblStat3v.Text != s3) lblStat3v.Text = s3;
            string ls = lastSaveTime == DateTime.MinValue ? "尚未保存" : "上次保存 " + lastSaveTime.ToString("HH:mm");
            if (badgeLastSave.CText != ls) badgeLastSave.CText = ls;
            string ds = worker.TodayOk + " / " + worker.TodayFail; if (lblDiagStat.Text != ds) lblDiagStat.Text = ds;

            // 侧栏状态
            string side;
            Color sc;
            if (worker.IsPaused()) { side = "已暂停 · " + worker.RemainingText(); sc = Theme.Orange; }
            else if (!worker.Auto) { side = "自动认证已关闭"; sc = Theme.TextSub; }
            else if (worker.NeedHuman) { side = "需要手动登录"; sc = Theme.Red; }
            else if (worker.LastState == NetState.Online) { side = "在线守护中"; sc = Theme.Green; }
            else { side = "守护运行中"; sc = Theme.Green; }
            if (lblSideStatus.Text != side) lblSideStatus.Text = side;
            if (dotSideStatus.C != sc) { dotSideStatus.C = sc; dotSideStatus.Invalidate(); }

            RefreshLicense();
        }

        void RefreshLicense()
        {
            try
            {
                bool act = License.Activated;
                string lic = act ? "已激活 · 永久有效" : "未激活";
                if (lblSideLic.Text != lic) lblSideLic.Text = lic;
                Color lc = act ? Theme.Green : Theme.Orange;
                if (dotSideLic.C != lc) { dotSideLic.C = lc; dotSideLic.Invalidate(); }
                string st = act ? "已激活（本机，永久有效）" : "未激活，激活后才能使用";
                if (lblLicState.Text != st) lblLicState.Text = st;
                lblLicState.ForeColor = act ? Theme.Green : Theme.Red;
                if (dotLic.C != (act ? Theme.Green : Theme.Red)) { dotLic.C = act ? Theme.Green : Theme.Red; dotLic.Invalidate(); }
            }
            catch { }
        }

        void OnNotify(string title, string body, bool warn)
        {
            try
            {
                if (IsDisposed) return;
                if (InvokeRequired) { BeginInvoke(new Action<string, string, bool>(OnNotify), title, body, warn); return; }
                if (!cfg.GetB("notify", true)) return;
                tray.BalloonTipTitle = title;
                tray.BalloonTipText = body;
                tray.BalloonTipIcon = warn ? ToolTipIcon.Warning : ToolTipIcon.Info;
                tray.ShowBalloonTip(5000);
            }
            catch { }
        }

        void CopyApplyCode()
        {
            try
            {
                Clipboard.SetText(MachineInfo.ApplyCode());
                Logger.Info("申请码已复制到剪贴板");
                MessageBox.Show(this, "申请码已复制到剪贴板：\r\n" + MachineInfo.ApplyCode(), Text);
            }
            catch (Exception ex) { MessageBox.Show("复制失败：" + ex.Message, Text); }
        }

        void ExportDiag()
        {
            try
            {
                Cursor = Cursors.WaitCursor;
                string p = DiagPack.Export(cfg);
                MessageBox.Show(this, "诊断包已生成：\r\n" + p + "\r\n\r\n把这个文件发给作者即可，包里不含密码。", Text);
                try { System.Diagnostics.Process.Start("explorer.exe", "/select,\"" + p + "\""); } catch { }
            }
            catch (Exception ex) { MessageBox.Show("导出诊断包失败：" + ex.Message, Text); }
            finally { Cursor = Cursors.Default; }
        }

        void OpenLog()
        {
            try
            {
                AppPaths.EnsureDir();
                System.Diagnostics.Process.Start("explorer.exe", "\"" + AppPaths.LogDir + "\"");
            }
            catch (Exception ex) { Logger.Warn("打开日志目录失败：" + ex.Message); }
        }

        void RunDiag(bool show)
        {
            Thread t = new Thread(delegate()
            {
                string path = Diagnostics.Run(cfg);
                if (show)
                {
                    try
                    {
                        if (IsDisposed) return;
                        BeginInvoke(new Action(delegate
                        {
                            MessageBox.Show(this, "自检完成，报告已保存：\r\n" + path, Text);
                            try { System.Diagnostics.Process.Start("notepad.exe", "\"" + path + "\""); } catch { }
                        }));
                    }
                    catch { }
                }
            });
            t.IsBackground = true;
            t.Start();
        }

        void HideToTray()
        {
            try { ShowInTaskbar = false; } catch { }
            Hide();
        }

        void ShowFromTray()
        {
            try { ShowInTaskbar = true; } catch { }
            Show();
            WindowState = FormWindowState.Normal;
            Activate();
        }

        void ReallyExit()
        {
            reallyExit = true;
            Close();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            try { Logger.Info("关闭请求：" + e.CloseReason + "，reallyExit=" + reallyExit); } catch { }
            if (!reallyExit && e.CloseReason != CloseReason.WindowsShutDown)
            {
                e.Cancel = true;
                try { BeginInvoke(new MethodInvoker(delegate { HideToTray(); })); } catch { HideToTray(); }
                try
                {
                    tray.BalloonTipTitle = "程序仍在后台运行";
                    tray.BalloonTipText = "双击托盘图标可以重新打开界面。";
                    tray.BalloonTipIcon = ToolTipIcon.Info;
                    tray.ShowBalloonTip(3000);
                }
                catch { }
                return;
            }
            try { worker.Stop(); } catch { }
            try { uiTimer.Stop(); } catch { }
            try { tray.Visible = false; tray.Dispose(); } catch { }
            try { Logger.Info("允许关闭并退出：" + reallyExit + "，" + e.CloseReason); } catch { }
            base.OnFormClosing(e);
        }

        string Elapsed()
        {
            TimeSpan t = DateTime.Now - worker.StartTime;
            if (t.TotalHours >= 1) return (int)t.TotalHours + " 小时 " + t.Minutes + " 分";
            if (t.TotalMinutes >= 1) return (int)t.TotalMinutes + " 分 " + t.Seconds + " 秒";
            return t.Seconds + " 秒";
        }

        static string Fmt(DateTime d)
        {
            return d == DateTime.MinValue ? "—" : d.ToString("MM-dd HH:mm:ss");
        }

        static Icon cachedIcon;

        // 图标统一从 .ico 文件读取：先看数据目录、再看 exe 所在目录，便携版换位置也能找到；
        // 都找不到才退回系统默认图标。
        static Icon MakeIcon()
        {
            if (cachedIcon != null) return cachedIcon;
            string ed = "";
            try { ed = System.IO.Path.GetDirectoryName(System.Windows.Forms.Application.ExecutablePath); } catch { }
            string[] names = new string[] { "YzuNetLogin.ico", "yzu_app_icon.ico", "app.ico" };
            string[] dirs = new string[] { AppPaths.Dir, ed };
            for (int i = 0; i < names.Length; i++)
            {
                for (int j = 0; j < dirs.Length; j++)
                {
                    try
                    {
                        if (string.IsNullOrEmpty(dirs[j])) continue;
                        string p = System.IO.Path.Combine(dirs[j], names[i]);
                        if (System.IO.File.Exists(p)) { cachedIcon = new System.Drawing.Icon(p); return cachedIcon; }
                    }
                    catch { }
                }
            }
            cachedIcon = SystemIcons.Application;
            return cachedIcon;
        }
    }

    static class AutoStart
    {
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string RunName = "YzuNetLogin";

        public static bool IsOn()
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunKey, false))
                {
                    if (k == null) return false;
                    object v = k.GetValue(RunName);
                    return v != null && v.ToString().IndexOf("YzuNetLogin", StringComparison.OrdinalIgnoreCase) >= 0;
                }
            }
            catch { return false; }
        }

        public static void Set(bool on)
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunKey, true))
                {
                    if (k == null) return;
                    if (on) k.SetValue(RunName, "\"" + Application.ExecutablePath + "\"");
                    else k.DeleteValue(RunName, false);
                }
            }
            catch (Exception ex) { Logger.Warn("设置开机自启失败：" + ex.Message); }
        }
    }
}

namespace YzuNetLogin
{
    static class Diagnostics
    {
        public static string Run(AppConfig cfg)
        {
            StringBuilder sb = new StringBuilder();
            DateTime t0 = DateTime.Now;
            sb.AppendLine("扬大校园网自动认证 自检报告");
            sb.AppendLine("时间：" + t0.ToString("yyyy-MM-dd HH:mm:ss"));
            sb.AppendLine("程序：" + Application.ExecutablePath);
            sb.AppendLine();

            AuthFlow flow = new AuthFlow(cfg);
            AuthFlow flow2 = new AuthFlow(cfg);

            sb.AppendLine("【1】网络状态探测");
            ProbeResult pr = flow.Probe();
            sb.AppendLine("  结果：" + pr.State);
            sb.AppendLine("  说明：" + pr.Detail);
            if (pr.PortalUrl.Length > 0) sb.AppendLine("  门户地址已获取（长度 " + pr.PortalUrl.Length + "）");
            sb.AppendLine("  判定：" + (pr.State == NetState.Online ? "当前已认证（正常）"
                : pr.State == NetState.Offline ? "当前未认证，程序会自动登录（正常）"
                : "网络不可达（如果此时不在校园网则属正常）"));
            sb.AppendLine();

            sb.AppendLine("【2】认证页解析");
            string casUrl = "https://" + cfg.GetS("auth_host", "sso.yzu.edu.cn") + "/login";
            HttpResult r = flow2.Http.Request("GET", casUrl, null, null);
            sb.AppendLine("  请求：" + casUrl + " → HTTP " + r.Status + (r.Error.Length > 0 ? " 错误：" + r.Error : ""));
            string html = r.Body;
            string flowKey = AuthFlow.ElementText(html, "login-page-flowkey");
            string croy = AuthFlow.ElementText(html, "login-croypto");
            string ltype = AuthFlow.ElementText(html, "current-login-type");
            string capUrl = AuthFlow.ElementText(html, "captcha-url");
            sb.AppendLine("  flowkey：" + (flowKey == null ? "未取到" : flowKey.Length + " 字符（不带 service 参数时的正常值；带 service 时约 7457 字符，属正常差异）"));
            sb.AppendLine("  croypto：" + (croy == null ? "未取到" : croy.Length + " 字符（实测应为 24）"));
            sb.AppendLine("  登录类型：" + (ltype == null ? "未取到" : ltype));
            sb.AppendLine("  验证码地址：" + (string.IsNullOrEmpty(capUrl) ? "无（正常）" : "有 → 需要人工登录"));
            bool parseOk = flowKey != null && croy != null;
            sb.AppendLine("  判定：" + (parseOk ? "通过" : "不通过（页面结构可能已变化）"));
            sb.AppendLine();

            sb.AppendLine("【3】密码加密自检（使用假密码，不涉及真实凭据）");
            if (parseOk)
            {
                try
                {
                    string test = CryptoHelper.EncryptPassword("0000000000", croy);
                    byte[] raw = Convert.FromBase64String(test);
                    sb.AppendLine("  假密码 10 位 → 密文 Base64 " + test.Length + " 字符，解码后 " + raw.Length + " 字节");
                    sb.AppendLine("  判定：" + (raw.Length == 16 && test.Length == 24
                        ? "通过（与实测的 24 字符密文一致）" : "不通过，需检查算法"));
                }
                catch (Exception ex) { sb.AppendLine("  加密失败：" + ex.Message); }
            }
            else sb.AppendLine("  已跳过（上一步未取到密钥）");
            sb.AppendLine();

            sb.AppendLine("【4】提交报文体自检（密码字段用假密文占位，不会真的提交）");
            if (parseOk)
            {
                StringBuilder body = new StringBuilder();
                string u = cfg.GetS("username", "");
                if (u.Length == 0) { string su, sp; if (Secrets.Load(out su, out sp)) u = su; }
                body.Append("username=").Append(Uri.EscapeDataString(u));
                body.Append("&type=").Append(Uri.EscapeDataString(string.IsNullOrEmpty(ltype) ? "UsernamePassword" : ltype));
                body.Append("&_eventId=submit&geolocation=&execution=").Append(Uri.EscapeDataString(flowKey));
                body.Append("&captcha_code=&croypto=").Append(Uri.EscapeDataString(croy));
                body.Append("&password=").Append(Uri.EscapeDataString(CryptoHelper.EncryptPassword("0000000000", croy)));
                body.Append("&captcha_payload=").Append(Uri.EscapeDataString(CryptoHelper.EncryptPassword("", croy)));
                string[] parts = body.ToString().Split('&');
                sb.AppendLine("  字段数：" + parts.Length + "（实测为 9）");
                for (int i = 0; i < parts.Length; i++)
                {
                    string p = parts[i];
                    int eq = p.IndexOf('=');
                    string name = eq < 0 ? p : p.Substring(0, eq);
                    string val = eq < 0 ? "" : p.Substring(eq + 1);
                    if (name == "password") val = "<" + val.Length + " 字符的假密文>";
                    else if (name == "execution") val = "<" + val.Length + " 字符>";
                    else if (val.Length > 40) val = "<" + val.Length + " 字符>";
                    sb.AppendLine("    " + name + " = " + val);
                }
                sb.AppendLine("  判定：" + (parts.Length == 9 ? "通过" : "字段数量与实测不一致，需检查"));
            }
            sb.AppendLine();

            sb.AppendLine("【5】凭据存储");
            string user, pass;
            bool has = Secrets.Load(out user, out pass);
            sb.AppendLine("  凭据文件存在：" + (Secrets.Exists() ? "是" : "否"));
            sb.AppendLine("  可解密：" + (has ? "是，账号 " + user : "否"));
            sb.AppendLine("  密码长度：" + (pass.Length > 0 ? pass.Length + " 位（仅显示长度，不显示内容）" : "未设置"));
            sb.AppendLine("  文件位置：" + AppPaths.SecretFile);
            sb.AppendLine();

            sb.AppendLine("【6】配置");
            sb.AppendLine("  探测地址：" + cfg.GetS("probe_url", ""));
            sb.AppendLine("  已认证时探测间隔：" + (cfg.GetI("interval_online_ms", 15000) / 1000) + " 秒");
            sb.AppendLine("  掉线重连间隔：" + (cfg.GetI("interval_offline_ms", 3000) / 1000) + " 秒");
            sb.AppendLine("  非校园网时间隔：" + (cfg.GetI("interval_unknown_ms", 300000) / 1000) + " 秒");
            sb.AppendLine("  开机自启：" + (AutoStart.IsOn() ? "已开启" : "未开启"));
            sb.AppendLine();

            sb.AppendLine("【7】结论");
            sb.AppendLine(parseOk ? "  认证页解析通过；本自检未实际提交登录，不能证明掉线后可自动重连。" : "  认证页解析未通过，请把本文件发给助手排查。");
            sb.AppendLine("  耗时：" + ((int)(DateTime.Now - t0).TotalMilliseconds) + " 毫秒");

            AppPaths.EnsureDir();
            string path = Path.Combine(AppPaths.LogDir, "自检报告.txt");
            try { File.WriteAllText(path, sb.ToString(), new UTF8Encoding(true)); } catch { }
            Logger.Diag("自检完成，报告：" + path);
            return path;
        }
    }

    static class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
            if (args != null && args.Length > 0 && args[0].Equals("/diag", StringComparison.OrdinalIgnoreCase))
            {
                AppPaths.EnsureDir();
                AppConfig c0 = new AppConfig();
                c0.Load();
                Diagnostics.Run(c0);
                return;
            }

            bool created;
            string mtxName = "YzuNetLogin_SI_" + string.Concat(AppPaths.Dir.Split(Path.GetInvalidFileNameChars()));
            Mutex mtx = new Mutex(true, mtxName, out created);
            if (!created)
            {
                MessageBox.Show("程序已经在运行了。\r\n请在任务栏右下角（时钟旁边）双击图标打开界面。",
                    "扬大校园网自动认证", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            ServicePointManager.SecurityProtocol =
                (SecurityProtocolType)3072 | (SecurityProtocolType)768 | (SecurityProtocolType)192;
            ServicePointManager.DefaultConnectionLimit = 8;

            AppPaths.EnsureDir();
            AppConfig cfg = new AppConfig();
            cfg.Load();
            Theme.Apply(string.Equals(cfg.GetS("theme", "light"), "dark", StringComparison.OrdinalIgnoreCase));
            cfg.Save();
            Logger.Cleanup(cfg.GetI("log_keep_days", 14));

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new MainForm(cfg));
            try { Logger.Info("主循环已结束（Application.Run 返回），进程退出"); } catch { }
            GC.KeepAlive(mtx);
        }
    }
}
