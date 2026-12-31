// AgentTerminal - a desktop board for your orchestrator agent.
// A native desktop board that shows what your orchestrator agent (and
// any helper agents) are working on, driven entirely by local JSON
// files. Single-file WinForms app, .NET Framework 4.8, no external
// dependencies beyond the framework itself.
//
// The app is ZERO-AI: it only reads and writes local files. Your
// orchestrator (or a small publisher script it runs) writes data.json;
// the app renders it. Everything machine-specific lives in config.json
// next to the exe (see config.sample.json): data file locations, the
// agent list, the project order, the refresh interval, and the
// remote-access service settings. Window position/size and the
// always-on-top flag live in agentterminal-settings.txt next to the exe.
//
// Features:
//   - Agent strip: one large card per configured agent, each with a
//     circular progress ring. Ring value = share of that agent's board
//     tasks marked done. An agent with no board tasks shows an empty
//     ring and an idle state.
//   - Optional inner ring (teal): the agent's usage REMAINING percent,
//     read from data.json's "usage" object under the agent's configured
//     usage_key. A missing/null entry means "no verified usage source":
//     the inner ring stays empty grey and the card says "Usage
//     unknown". A null usage entry is NEVER rendered as a number.
//   - Storage strip under the agent cards: per fixed drive, total /
//     free with a percent-used bar, from data.json's "storage" list.
//   - Board grouped BY PROJECT (order from config's project_order).
//     Each project header carries the project's aggregate status and
//     its conversation chip; a task row shows its own chat chip only
//     when it differs from the project's main chat. Chat names are
//     plain labels, not links.
//   - Task note box: clicking a task row (or its Note button) opens a
//     small editor; saving writes one JSON file per note into the
//     configured notes folder (fields: id, created_at, task_id,
//     task_title, project, chat_id, chat_title, note). Your
//     orchestrator picks new files up and acts on them; delivered
//     files are moved to a processed\ subfolder by the picker-upper so
//     nothing delivers twice. The app does no networking for notes.
//   - Orchestrator access panel: shows and controls the SSH and VNC
//     Windows services so you can grant your orchestrator remote
//     access to this machine. See the security warning in the panel
//     and in README.md before enabling either service.
//   - Custom panels: data.json may carry "custom_panels", a list of
//     generic title + label/value-row panels the orchestrator defines
//     for anything domain-specific (a schedule, an inventory table, a
//     business summary). The app renders them under the project board
//     exactly as published; see README.md for the schema.
//   - Fallback: if data.json is absent but the configured tasks file
//     exists, the board renders straight from tasks.json (handy for a
//     first run before you have a publisher pipeline).
//
// Refresh is flicker-free: the form and every container are
// double-buffered; controls are created once and mutated in place
// (text/colors guarded by change checks; rings invalidate only when
// their value changes). The board's control tree is rebuilt ONLY when
// the project/task structure signature changes (a task or project
// added, removed, or reordered) - never on a plain data refresh.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Principal;
using System.ServiceProcess;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace WorkDashboard
{
    // Double-buffered containers: without this, every layout pass repaints
    // the background and then the children in separate passes, which the
    // eye reads as a flash.
    class BufferedPanel : Panel
    {
        public BufferedPanel() { DoubleBuffered = true; }
    }

    static class Program
    {
        [STAThread]
        static void Main()
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new DashboardForm());
        }
    }

    // ---------- configuration ----------
    // Everything machine-specific is read from config.json next to the
    // exe at startup. Any missing file or missing key falls back to the
    // defaults below, so the app runs on a fresh machine with no config
    // at all (empty board, sample agents). See config.sample.json and
    // README.md for the full key list. No passwords are ever read from
    // or written to the config.

    class AgentCfg
    {
        public string Name = "";
        public string Role = "";
        public List<string> Match = new List<string>(); // substrings matched against a task's "worker"
        public string UsageKey = null; // key into data.json "usage"; null = no usage source
    }

    class ServiceCfg
    {
        public string Label = "";
        public string ServiceName = "";
        public int Port = 0;
    }

    static class Cfg
    {
        public static string AppTitle = "AgentTerminal";
        public static string BoardTitle = "WORK IN PROGRESS";
        public static string OrchestratorName = "Orchestrator";
        public static string DataFile = "data.json";
        public static string TasksFile = "tasks.json";
        public static string CustomFile = "custom.json";
        public static string NotesFolder = "notes";
        public static int RefreshSeconds = 15;
        public static List<AgentCfg> Agents = DefaultAgents();
        public static List<string> ProjectOrder = new List<string>();
        public static ServiceCfg Ssh = new ServiceCfg { Label = "SSH (OpenSSH Server)", ServiceName = "sshd", Port = 22 };
        public static ServiceCfg Vnc = new ServiceCfg { Label = "VNC (TightVNC Server)", ServiceName = "tvnserver", Port = 5900 };

        static List<AgentCfg> DefaultAgents()
        {
            return new List<AgentCfg>
            {
                new AgentCfg { Name = "Orchestrator", Role = "ORCHESTRATOR - RUNS THIS BOARD",
                               Match = new List<string> { "orchestrator" } },
                new AgentCfg { Name = "Coder", Role = "CODING AGENT",
                               Match = new List<string> { "coder" } },
                new AgentCfg { Name = "Reviewer", Role = "REVIEW AGENT",
                               Match = new List<string> { "reviewer" } },
            };
        }

        static string S(Dictionary<string, object> d, string key, string fallback)
        {
            object v;
            if (d != null && d.TryGetValue(key, out v) && v != null)
            {
                string s = v.ToString();
                if (s.Length > 0) return s;
            }
            return fallback;
        }

        static int I(Dictionary<string, object> d, string key, int fallback)
        {
            object v;
            if (d != null && d.TryGetValue(key, out v) && v != null)
            {
                try { return Convert.ToInt32(v); } catch { return fallback; }
            }
            return fallback;
        }

        static Dictionary<string, object> D(Dictionary<string, object> d, string key)
        {
            object v;
            if (d != null && d.TryGetValue(key, out v)) return v as Dictionary<string, object>;
            return null;
        }

        static ArrayList L(Dictionary<string, object> d, string key)
        {
            object v;
            if (d != null && d.TryGetValue(key, out v)) return v as ArrayList;
            return null;
        }

        public static void Load(string baseDir)
        {
            string path = Path.Combine(baseDir, "config.json");
            if (!File.Exists(path)) return;
            try
            {
                var root = new JavaScriptSerializer()
                    .Deserialize<Dictionary<string, object>>(File.ReadAllText(path));
                if (root == null) return;

                AppTitle = S(root, "app_title", AppTitle);
                BoardTitle = S(root, "board_title", BoardTitle);
                OrchestratorName = S(root, "orchestrator_name", OrchestratorName);
                DataFile = S(root, "data_file", DataFile);
                TasksFile = S(root, "tasks_file", TasksFile);
                CustomFile = S(root, "custom_data_file", CustomFile);
                NotesFolder = S(root, "notes_folder", NotesFolder);
                int rs = I(root, "refresh_seconds", RefreshSeconds);
                if (rs >= 2 && rs <= 3600) RefreshSeconds = rs;

                var agents = L(root, "agents");
                if (agents != null && agents.Count > 0)
                {
                    var parsed = new List<AgentCfg>();
                    foreach (var item in agents)
                    {
                        var a = item as Dictionary<string, object>;
                        if (a == null) continue;
                        var cfg = new AgentCfg();
                        cfg.Name = S(a, "name", "");
                        cfg.Role = S(a, "role", "");
                        if (cfg.Name.Length == 0) continue;
                        var toks = L(a, "match");
                        if (toks != null)
                            foreach (var t in toks)
                                if (t != null) cfg.Match.Add(t.ToString());
                        object uk;
                        cfg.UsageKey = (a.TryGetValue("usage_key", out uk) && uk != null)
                            ? uk.ToString() : null;
                        parsed.Add(cfg);
                    }
                    if (parsed.Count > 0) Agents = parsed;
                }

                var po = L(root, "project_order");
                if (po != null)
                {
                    var order = new List<string>();
                    foreach (var p in po) if (p != null) order.Add(p.ToString());
                    ProjectOrder = order;
                }

                var ra = D(root, "remote_access");
                if (ra != null)
                {
                    var ssh = D(ra, "ssh");
                    if (ssh != null)
                    {
                        Ssh.Label = S(ssh, "label", Ssh.Label);
                        Ssh.ServiceName = S(ssh, "service_name", Ssh.ServiceName);
                        Ssh.Port = I(ssh, "port", Ssh.Port);
                    }
                    var vnc = D(ra, "vnc");
                    if (vnc != null)
                    {
                        Vnc.Label = S(vnc, "label", Vnc.Label);
                        Vnc.ServiceName = S(vnc, "service_name", Vnc.ServiceName);
                        Vnc.Port = I(vnc, "port", Vnc.Port);
                    }
                }
            }
            catch { /* a bad config must never stop the board: defaults apply */ }
        }

        // Config paths may be absolute or relative to the exe folder.
        public static string Resolve(string baseDir, string path)
        {
            if (string.IsNullOrEmpty(path)) return baseDir;
            return Path.IsPathRooted(path) ? path : Path.Combine(baseDir, path);
        }
    }

    // ---------- shared palette / helpers ----------

    static class Pal
    {
        public static readonly Color Bg       = Color.FromArgb(10, 10, 11);
        public static readonly Color CardBg   = Color.FromArgb(17, 17, 19);
        public static readonly Color ProjBg   = Color.FromArgb(19, 18, 17);
        public static readonly Color Border   = Color.FromArgb(38, 38, 42);
        public static readonly Color Gold     = Color.FromArgb(217, 179, 108);
        public static readonly Color TextMain = Color.FromArgb(232, 230, 225);
        public static readonly Color TextDim  = Color.FromArgb(207, 202, 191);
        public static readonly Color TextMute = Color.FromArgb(143, 138, 125);
        public static readonly Color ChipText = Color.FromArgb(230, 217, 190);
        public static readonly Color ChipEdge = Color.FromArgb(74, 66, 50);
        public static readonly Color ColWorking = Color.FromArgb(217, 179, 108); // gold
        public static readonly Color ColDone    = Color.FromArgb(74, 222, 128);  // green
        public static readonly Color ColQueued  = Color.FromArgb(156, 163, 175); // gray
        public static readonly Color ColBlocked = Color.FromArgb(248, 113, 113); // red
        public static readonly Color ColStale   = Color.FromArgb(251, 191, 36);  // amber
        public static readonly Color ColWaiting = Color.FromArgb(96, 165, 250);  // blue
        public static readonly Color UsageTeal  = Color.FromArgb(45, 212, 191);  // inner ring: usage remaining
        public static readonly Color UsageTrack = Color.FromArgb(40, 40, 43);    // inner ring track / unknown

        public static Color StatusColor(string status)
        {
            switch (status)
            {
                case "working": return ColWorking;
                case "done":    return ColDone;
                case "queued":  return ColQueued;
                case "blocked": return ColBlocked;
                case "waiting": return ColWaiting;
                default:        return TextDim;
            }
        }

        // Setting a Label's Text/ForeColor invalidates it even when the
        // value is unchanged, so only touch the control when data moved.
        public static void SetText(Label lbl, string text)
        {
            if (lbl.Text != text) lbl.Text = text;
        }

        public static void SetColor(Label lbl, Color color)
        {
            if (lbl.ForeColor != color) lbl.ForeColor = color;
        }

        public static GraphicsPath RoundedRect(Rectangle r, int radius)
        {
            var path = new GraphicsPath();
            int d = radius * 2;
            path.AddArc(r.X, r.Y, d, d, 180, 90);
            path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }

        public static int MeasureHeight(string text, Font font, int width)
        {
            if (string.IsNullOrEmpty(text)) return 0;
            var size = TextRenderer.MeasureText(text, font,
                new Size(Math.Max(20, width), 10000),
                TextFormatFlags.WordBreak);
            return size.Height + 2;
        }

        // Trim text (with an ellipsis) until it fits the given box/line,
        // so long titles truncate cleanly instead of clipping mid-word.
        public static string FitToBox(string text, Font font, int width, int maxHeight)
        {
            if (string.IsNullOrEmpty(text)) return "";
            if (MeasureHeight(text, font, width) <= maxHeight) return text;
            string t = text;
            while (t.Length > 8)
            {
                t = t.Substring(0, t.Length - 8).TrimEnd();
                string cand = t + "…";
                if (MeasureHeight(cand, font, width) <= maxHeight) return cand;
            }
            return "…";
        }

        public static string FitToLine(string text, Font font, int width)
        {
            if (string.IsNullOrEmpty(text)) return "";
            if (TextRenderer.MeasureText(text, font).Width <= width) return text;
            string t = text;
            while (t.Length > 8)
            {
                t = t.Substring(0, t.Length - 8).TrimEnd();
                string cand = t + "…";
                if (TextRenderer.MeasureText(cand, font).Width <= width) return cand;
            }
            return "…";
        }
    }

    // ---------- circular progress ring (concentric) ----------
    // Outer ring (gold): share of the agent's board tasks done.
    // Inner ring (teal): the agent's usage REMAINING percent, from the
    // feed's per-agent usage entry. usageFraction < 0 means the feed has
    // no verified usage source for that agent: the inner ring renders as
    // an empty grey track only - never a fabricated arc.

    class RingControl : Control
    {
        double fraction = -1; // -1 = idle (no tasks)
        double usageFraction = -1; // -1 = usage unknown
        string centerText = "";
        string subText = "";

        static readonly Font PctFont = new Font("Segoe UI", 16f, FontStyle.Bold);
        static readonly Font SubFont = new Font("Segoe UI", 6.5f, FontStyle.Bold);

        public RingControl()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.UserPaint |
                     ControlStyles.ResizeRedraw, true);
            BackColor = Pal.CardBg;
        }

        public void SetValue(double newFraction, string newCenter, string newSub)
        {
            SetValue(newFraction, newCenter, newSub, -1);
        }

        public void SetValue(double newFraction, string newCenter, string newSub,
                             double newUsageFraction)
        {
            if (Math.Abs(newFraction - fraction) < 0.0001 &&
                Math.Abs(newUsageFraction - usageFraction) < 0.0001 &&
                newCenter == centerText && newSub == subText) return;
            fraction = newFraction;
            usageFraction = newUsageFraction;
            centerText = newCenter;
            subText = newSub;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var rect = new Rectangle(7, 7, Width - 14, Height - 14);
            using (var track = new Pen(Color.FromArgb(42, 42, 44), 9))
                g.DrawEllipse(track, rect);
            if (fraction > 0)
            {
                using (var arc = new Pen(Pal.Gold, 9))
                    g.DrawArc(arc, rect, -90f, (float)(fraction * 360.0));
            }
            // inner ring: inset far enough to clear the outer band
            int inset = (int)Math.Round(Width * 0.165);
            var inner = new Rectangle(inset, inset, Width - inset * 2, Height - inset * 2);
            using (var track = new Pen(Pal.UsageTrack, 7))
                g.DrawEllipse(track, inner);
            if (usageFraction > 0)
            {
                using (var arc = new Pen(Pal.UsageTeal, 7))
                    g.DrawArc(arc, inner, -90f, (float)(Math.Min(1.0, usageFraction) * 360.0));
            }
            bool idle = fraction < 0;
            TextRenderer.DrawText(g, centerText, PctFont,
                new Rectangle(0, Height / 2 - 26, Width, 30),
                idle ? Pal.TextMute : Pal.TextMain,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            TextRenderer.DrawText(g, subText, SubFont,
                new Rectangle(Width / 2 - 42, Height / 2 + 6, 84, 24),
                Pal.TextMute,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.WordBreak);
        }
    }

    // ---------- status pill ----------

    class PillControl : Control
    {
        string pillText = "";
        Color pillColor = Pal.TextDim;
        static readonly Font PillFont = new Font("Segoe UI", 8f, FontStyle.Bold);

        public PillControl()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.UserPaint |
                     ControlStyles.ResizeRedraw, true);
            BackColor = Pal.ProjBg;
            Size = new Size(116, 22);
        }

        // The pill shows HEALTH, not raw status. ok/working keeps the
        // status word; stale/stuck/waiting override it so the user can
        // see at a glance whether "working" is actually moving.
        public void SetStatus(string newStatus) { SetPillFor(newStatus, ""); }

        public void SetPillFor(string status, string health)
        {
            string text; Color color;
            switch (health)
            {
                case "stale":   text = "STALE?";       color = Pal.ColStale;   break;
                case "stuck":   text = "LIKELY STUCK"; color = Pal.ColBlocked; break;
                case "waiting": text = "WAITING";      color = Pal.ColWaiting; break;
                default:
                    text = (status ?? "").ToUpperInvariant();
                    color = Pal.StatusColor(status ?? "");
                    break;
            }
            if (text == pillText && color == pillColor) return;
            pillText = text; pillColor = color;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var rect = new Rectangle(1, 1, Width - 3, Height - 3);
            using (var path = Pal.RoundedRect(rect, 10))
            using (var pen = new Pen(pillColor, 1.4f))
                g.DrawPath(pen, path);
            TextRenderer.DrawText(g, pillText, PillFont,
                new Rectangle(0, 0, Width, Height), pillColor,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        }
    }

    // ---------- conversation chip ----------

    class ChipControl : Control
    {
        string text = "";
        static readonly Font ChipFont = new Font("Segoe UI", 8.5f);

        public ChipControl()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.UserPaint |
                     ControlStyles.ResizeRedraw, true);
            BackColor = Pal.ProjBg;
            Height = 20;
        }

        public string ChipText
        {
            get { return text; }
            set
            {
                if (value == text) return;
                text = value ?? "";
                Width = PreferredWidth();
                Invalidate();
            }
        }

        public int PreferredWidth()
        {
            var size = TextRenderer.MeasureText(text ?? "", ChipFont);
            return size.Width + 40;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var rect = new Rectangle(1, 1, Width - 3, Height - 3);
            using (var path = Pal.RoundedRect(rect, 9))
            using (var pen = new Pen(Pal.ChipEdge, 1.2f))
                g.DrawPath(pen, path);
            // little speech bubble: rounded rect + tail, in gold
            using (var pen = new Pen(Pal.Gold, 1.2f))
            {
                var bubble = new Rectangle(8, 5, 11, 9);
                using (var bp = Pal.RoundedRect(bubble, 3))
                    g.DrawPath(pen, bp);
                g.DrawLine(pen, 10, 14, 9, 17);
                g.DrawLine(pen, 9, 17, 13, 14);
            }
            TextRenderer.DrawText(g, text, ChipFont,
                new Rectangle(25, 0, Width - 28, Height), Pal.ChipText,
                TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        }
    }

    // ---------- data shapes ----------

    class TaskInfo
    {
        public string Id, Title, Worker, Status, Progress, Updated, Project, ChatTitle, ChatId;
        public string Health, HealthReason, EtaText, ElapsedText, HeartbeatAgeText;
        public double ProgressPct = -1; // -1 = unknown, never invented
    }

    class AgentInfo
    {
        public string Name, Role;
        public double Fraction;      // -1 = no board tasks (idle)
        public string CenterText, SubText, NowText, CountsText;
        public double UsageFraction = -1; // -1 = usage unknown (no verified source)
        public string UsageText = "";
    }

    // ---------- agent card (Concept 1, large) ----------

    class AgentCard : BufferedPanel
    {
        readonly RingControl ring = new RingControl();
        readonly Label nameLbl = new Label();
        readonly Label roleLbl = new Label();
        readonly Label nowLbl = new Label();
        readonly Label countsLbl = new Label();
        readonly Label usageLbl = new Label();

        static readonly Font NameFont   = new Font("Segoe UI", 16f, FontStyle.Bold);
        static readonly Font RoleFont   = new Font("Segoe UI", 8.5f);
        static readonly Font NowFont    = new Font("Segoe UI", 10.5f);
        static readonly Font CountsFont = new Font("Segoe UI", 9.5f);
        static readonly Font UsageFont  = new Font("Segoe UI", 9f);

        public AgentCard()
        {
            BackColor = Pal.CardBg;

            ring.Size = new Size(124, 124);
            ring.Location = new Point(12, 13);
            Controls.Add(ring);

            nameLbl.Font = NameFont; nameLbl.ForeColor = Pal.TextMain;
            nameLbl.BackColor = Pal.CardBg; nameLbl.AutoSize = true;
            Controls.Add(nameLbl);

            roleLbl.Font = RoleFont; roleLbl.ForeColor = Pal.TextMute;
            roleLbl.BackColor = Pal.CardBg; roleLbl.AutoSize = true;
            Controls.Add(roleLbl);

            nowLbl.Font = NowFont; nowLbl.ForeColor = Pal.TextDim;
            nowLbl.BackColor = Pal.CardBg; nowLbl.AutoSize = false;
            Controls.Add(nowLbl);

            countsLbl.Font = CountsFont; countsLbl.ForeColor = Pal.TextMute;
            countsLbl.BackColor = Pal.CardBg; countsLbl.AutoSize = true;
            Controls.Add(countsLbl);

            usageLbl.Font = UsageFont; usageLbl.ForeColor = Pal.TextMute;
            usageLbl.BackColor = Pal.CardBg; usageLbl.AutoSize = true;
            Controls.Add(usageLbl);
        }

        protected override void OnSizeChanged(EventArgs e)
        {
            base.OnSizeChanged(e);
            if (Width > 20 && Height > 20)
            {
                using (var path = Pal.RoundedRect(new Rectangle(0, 0, Width - 1, Height - 1), 10))
                    Region = new Region(path);
            }
            LayoutCard();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            using (var path = Pal.RoundedRect(new Rectangle(0, 0, Width - 1, Height - 1), 10))
            using (var pen = new Pen(Pal.Border, 1f))
                e.Graphics.DrawPath(pen, path);
        }

        AgentInfo lastInfo;

        void LayoutCard()
        {
            int textX = 146;
            int textW = Math.Max(60, Width - textX - 14);
            nameLbl.Location = new Point(textX, 13);
            roleLbl.Location = new Point(textX, 47);
            nowLbl.Bounds = new Rectangle(textX, 66, textW, 44);
            countsLbl.Location = new Point(textX, 114);
            usageLbl.Location = new Point(textX, 131);
            ApplyText();
        }

        void ApplyText()
        {
            if (lastInfo == null) return;
            int textW = Math.Max(60, Width - 146 - 14);
            Pal.SetText(nameLbl, lastInfo.Name);
            Pal.SetText(roleLbl, lastInfo.Role);
            Pal.SetText(nowLbl, Pal.FitToBox(lastInfo.NowText, NowFont, textW, 44));
            Pal.SetText(countsLbl, Pal.FitToLine(lastInfo.CountsText, CountsFont, textW));
            Pal.SetText(usageLbl, Pal.FitToLine(lastInfo.UsageText, UsageFont, textW));
            Pal.SetColor(usageLbl, lastInfo.UsageFraction >= 0 ? Pal.UsageTeal : Pal.TextMute);
        }

        public void Update(AgentInfo info)
        {
            lastInfo = info;
            ApplyText();
            ring.SetValue(info.Fraction, info.CenterText, info.SubText, info.UsageFraction);
        }
    }

    // ---------- storage strip ----------

    class DriveInfo
    {
        public string Letter, Name;
        public long TotalBytes, FreeBytes;
        public double UsedPct; // 0..100
        public string Signature()
        {
            return Letter + "|" + TotalBytes + "|" + FreeBytes;
        }
    }

    // One horizontal strip under the agent cards: per fixed drive, a
    // label, a percent-used bar and a "free of total" line. Paints itself
    // and only invalidates when the drive data actually changes (same
    // anti-flash discipline as the rings).
    class StorageControl : Control
    {
        readonly List<DriveInfo> drives = new List<DriveInfo>();
        string signature = null;

        static readonly Font DriveFont = new Font("Segoe UI", 10.5f, FontStyle.Bold);
        static readonly Font NameFont  = new Font("Segoe UI", 9.5f);
        static readonly Font InfoFont  = new Font("Segoe UI", 9f);

        public StorageControl()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.UserPaint |
                     ControlStyles.ResizeRedraw, true);
            BackColor = Pal.Bg;
        }

        public void SetData(List<DriveInfo> list)
        {
            var sig = new System.Text.StringBuilder();
            foreach (var d in list) sig.Append(d.Signature()).Append(";");
            if (sig.ToString() == signature) return;
            signature = sig.ToString();
            drives.Clear();
            drives.AddRange(list);
            Invalidate();
        }

        public static string FormatBytes(long b)
        {
            double tb = b / 1099511627776.0;
            if (tb >= 1.0) return tb.ToString("0.0") + " TB";
            double gb = b / 1073741824.0;
            if (gb >= 1.0) return gb.ToString("0") + " GB";
            return (b / 1048576.0).ToString("0") + " MB";
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            if (drives.Count == 0)
            {
                TextRenderer.DrawText(g, "STORAGE  n/a", NameFont,
                    new Rectangle(2, 4, Width - 4, 18), Pal.TextMute,
                    TextFormatFlags.VerticalCenter);
                return;
            }
            int segW = Width / drives.Count;
            for (int i = 0; i < drives.Count; i++)
            {
                var d = drives[i];
                int x = i * segW;
                int w = segW - 28;
                if (w < 80) w = Math.Max(40, segW - 8);
                string label = d.Letter + (string.IsNullOrEmpty(d.Name) ? "" : "  " + d.Name);
                TextRenderer.DrawText(g, label, DriveFont,
                    new Rectangle(x + 2, 0, w, 18), Pal.TextMain,
                    TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
                var bar = new Rectangle(x + 2, 22, w, 8);
                using (var path = Pal.RoundedRect(bar, 4))
                using (var brush = new SolidBrush(Color.FromArgb(42, 42, 44)))
                    g.FillPath(brush, path);
                int fillW = (int)Math.Round(w * Math.Min(100.0, Math.Max(0.0, d.UsedPct)) / 100.0);
                if (fillW > 0)
                {
                    Color fill = d.UsedPct >= 93 ? Pal.ColBlocked
                               : d.UsedPct >= 85 ? Pal.ColStale : Pal.Gold;
                    var fr = new Rectangle(x + 2, 22, Math.Max(8, fillW), 8);
                    using (var path = Pal.RoundedRect(fr, 4))
                    using (var brush = new SolidBrush(fill))
                        g.FillPath(brush, path);
                }
                string info = FormatBytes(d.FreeBytes) + " free of " +
                              FormatBytes(d.TotalBytes) + "  ·  " +
                              ((int)Math.Round(d.UsedPct)) + "% used";
                TextRenderer.DrawText(g, info, InfoFont,
                    new Rectangle(x + 2, 34, w + 20, 16), Pal.TextMute,
                    TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            }
        }
    }

    // ---------- one task row inside a project ----------

    class TaskRow : BufferedPanel
    {
        readonly Label titleLbl = new Label();
        readonly Label subLbl = new Label();
        readonly Label progLbl = new Label();
        readonly Label metaLbl = new Label();
        readonly Label updLbl = new Label();
        readonly PillControl pill = new PillControl();
        readonly ChipControl chip = new ChipControl();
        readonly Button noteBtn = new Button();
        bool firstRow;

        // The task this row currently shows, and where note requests
        // go (set by the project panel, which forwards to the form).
        TaskInfo current;
        public Action<TaskInfo> NoteRequested;

        static readonly Font TaskFont    = new Font("Segoe UI", 11.5f, FontStyle.Bold);
        static readonly Font SubFont     = new Font("Segoe UI", 9f);
        static readonly Font ProgFont    = new Font("Segoe UI", 10.5f);
        static readonly Font MetaFont    = new Font("Segoe UI", 9f);
        static readonly Font UpdatedFont = new Font("Segoe UI", 9.5f);

        string curTitle = "", curSub = "", curProg = "", curUpd = "", curChip = "", curMeta = "";

        public TaskRow()
        {
            BackColor = Pal.ProjBg;

            titleLbl.Font = TaskFont; titleLbl.ForeColor = Pal.TextMain;
            titleLbl.BackColor = Pal.ProjBg; titleLbl.AutoSize = false;
            Controls.Add(titleLbl);

            subLbl.Font = SubFont; subLbl.ForeColor = Pal.TextMute;
            subLbl.BackColor = Pal.ProjBg; subLbl.AutoSize = false;
            Controls.Add(subLbl);

            progLbl.Font = ProgFont; progLbl.ForeColor = Pal.TextDim;
            progLbl.BackColor = Pal.ProjBg; progLbl.AutoSize = false;
            Controls.Add(progLbl);

            metaLbl.Font = MetaFont; metaLbl.ForeColor = Pal.TextMute;
            metaLbl.BackColor = Pal.ProjBg; metaLbl.AutoSize = false;
            Controls.Add(metaLbl);

            updLbl.Font = UpdatedFont; updLbl.ForeColor = Pal.TextMute;
            updLbl.BackColor = Pal.ProjBg; updLbl.AutoSize = false;
            updLbl.TextAlign = ContentAlignment.TopRight;
            Controls.Add(updLbl);

            Controls.Add(pill);
            Controls.Add(chip);

            // Note affordance: a small Note button at the row's right
            // edge; clicking the row itself (any label, the pill, the
            // chip) opens the same editor.
            noteBtn.Text = "Note";
            noteBtn.Font = SubFont;
            noteBtn.FlatStyle = FlatStyle.Flat;
            noteBtn.BackColor = Pal.ProjBg;
            noteBtn.ForeColor = Pal.TextDim;
            noteBtn.FlatAppearance.BorderColor = Pal.Border;
            noteBtn.FlatAppearance.MouseOverBackColor = Pal.CardBg;
            noteBtn.Cursor = Cursors.Hand;
            noteBtn.TabStop = false;
            noteBtn.Click += (s, e) => RaiseNote();
            Controls.Add(noteBtn);

            Cursor = Cursors.Hand;
            Click += (s, e) => RaiseNote();
            titleLbl.Click += (s, e) => RaiseNote();
            subLbl.Click += (s, e) => RaiseNote();
            progLbl.Click += (s, e) => RaiseNote();
            metaLbl.Click += (s, e) => RaiseNote();
            updLbl.Click += (s, e) => RaiseNote();
            pill.Click += (s, e) => RaiseNote();
            chip.Click += (s, e) => RaiseNote();
        }

        void RaiseNote()
        {
            if (current != null && NoteRequested != null) NoteRequested(current);
        }

        public void Update(TaskInfo t, string chipText, bool isFirst)
        {
            current = t;
            firstRow = isFirst;
            if (curTitle != t.Title) { curTitle = t.Title; Pal.SetText(titleLbl, t.Title); }
            if (curSub != t.Worker) { curSub = t.Worker; Pal.SetText(subLbl, t.Worker); }
            if (curProg != t.Progress) { curProg = t.Progress; Pal.SetText(progLbl, t.Progress); }
            string meta = BuildMeta(t);
            if (curMeta != meta) { curMeta = meta; Pal.SetText(metaLbl, meta); }
            if (curUpd != t.Updated) { curUpd = t.Updated; Pal.SetText(updLbl, t.Updated); }
            pill.SetPillFor(t.Status ?? "", t.Health ?? "");
            string wantChip = chipText ?? "";
            if (curChip != wantChip)
            {
                curChip = wantChip;
                chip.ChipText = wantChip;
                chip.Visible = wantChip.Length > 0;
            }
            Invalidate(); // divider line depends on firstRow; cheap, guarded by data changes upstream
        }

        static string BuildMeta(TaskInfo t)
        {
            var parts = new System.Collections.Generic.List<string>();
            if (t.ProgressPct >= 0) parts.Add(((int)Math.Round(t.ProgressPct)) + "%");
            if (!string.IsNullOrEmpty(t.EtaText)) parts.Add(t.EtaText);
            if (!string.IsNullOrEmpty(t.ElapsedText)) parts.Add(t.ElapsedText);
            if (!string.IsNullOrEmpty(t.HeartbeatAgeText)) parts.Add(t.HeartbeatAgeText);
            if ((t.Health == "stale" || t.Health == "stuck" || t.Health == "waiting")
                && !string.IsNullOrEmpty(t.HealthReason)) parts.Add(t.HealthReason);
            return string.Join(" \u00b7 ", parts.ToArray());
        }

        // Column geometry shared by measure + layout so they never disagree.
        // The right reserve is 140 wide to fit the Note
        // button next to the updated stamp.
        void Columns(int w, out int titleW, out int pillX, out int progX, out int progW)
        {
            titleW = Math.Max(120, (int)(w * 0.33));
            pillX = titleW + 14;
            progX = pillX + 128;
            progW = Math.Max(60, w - progX - 140);
        }

        int TitleBlockHeight(int titleW)
        {
            int h = Pal.MeasureHeight(curTitle, TaskFont, titleW);
            if (curSub.Length > 0) h += 2 + 15;
            if (curChip.Length > 0) h += 4 + 20;
            return h;
        }

        public int ComputeHeight(int w)
        {
            int titleW, pillX, progX, progW;
            Columns(w, out titleW, out pillX, out progX, out progW);
            int content = TitleBlockHeight(titleW);
            int progH = Pal.MeasureHeight(curProg, ProgFont, progW);
            if (curMeta.Length > 0) progH += 3 + Pal.MeasureHeight(curMeta, MetaFont, progW);
            if (progH > content) content = progH;
            if (content < 22) content = 22;
            return content + 18;
        }

        public void LayoutRow()
        {
            int w = Width;
            if (w <= 0) return;
            int titleW, pillX, progX, progW;
            Columns(w, out titleW, out pillX, out progX, out progW);
            int titleH = Pal.MeasureHeight(curTitle, TaskFont, titleW);
            titleLbl.Bounds = new Rectangle(4, 8, titleW, titleH);
            int y = 8 + titleH;
            if (curSub.Length > 0)
            {
                y += 2;
                subLbl.Bounds = new Rectangle(4, y, titleW, 15);
                subLbl.Visible = true;
                y += 15;
            }
            else subLbl.Visible = false;
            if (curChip.Length > 0)
            {
                y += 4;
                chip.Bounds = new Rectangle(4, y, chip.PreferredWidth(), 20);
                chip.Visible = true;
            }
            pill.Location = new Point(pillX, 9);
            int progH = Pal.MeasureHeight(curProg, ProgFont, progW);
            progLbl.Bounds = new Rectangle(progX, 8, progW, progH);
            if (curMeta.Length > 0)
            {
                metaLbl.Bounds = new Rectangle(progX, 8 + progH + 3, progW,
                    Pal.MeasureHeight(curMeta, MetaFont, progW));
                metaLbl.Visible = true;
            }
            else metaLbl.Visible = false;
            updLbl.Bounds = new Rectangle(w - 140, 9, 68, 18);
            noteBtn.Bounds = new Rectangle(w - 66, 7, 62, 22);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            if (!firstRow)
            {
                using (var pen = new Pen(Color.FromArgb(30, 28, 25), 1))
                    e.Graphics.DrawLine(pen, 4, 0, Width - 4, 0);
            }
        }
    }

    // ---------- one project block ----------

    class ProjectPanel : BufferedPanel
    {
        readonly Label nameLbl = new Label();
        readonly Label aggLbl = new Label();
        readonly ChipControl chip = new ChipControl();
        readonly List<TaskRow> rows = new List<TaskRow>();

        static readonly Font NameFont = new Font("Segoe UI", 12.5f, FontStyle.Bold);
        static readonly Font AggFont  = new Font("Segoe UI", 9.5f);

        const int PadX = 16;
        const int HeaderH = 58;

        string curName = "", curAgg = "", curChip = "";

        // Rows forward note requests here; the form sets this once
        // per panel and rows read it at click time.
        public Action<TaskInfo> NoteRequested;

        public ProjectPanel()
        {
            BackColor = Pal.ProjBg;

            nameLbl.Font = NameFont; nameLbl.ForeColor = Pal.Gold;
            nameLbl.BackColor = Pal.ProjBg; nameLbl.AutoSize = true;
            nameLbl.Location = new Point(PadX, 8);
            Controls.Add(nameLbl);

            aggLbl.Font = AggFont; aggLbl.ForeColor = Pal.TextMute;
            aggLbl.BackColor = Pal.ProjBg; aggLbl.AutoSize = false;
            aggLbl.TextAlign = ContentAlignment.TopRight;
            Controls.Add(aggLbl);

            chip.BackColor = Pal.ProjBg;
            chip.Location = new Point(PadX, 31);
            Controls.Add(chip);
        }

        protected override void OnSizeChanged(EventArgs e)
        {
            base.OnSizeChanged(e);
            if (Width > 20 && Height > 20)
            {
                using (var path = Pal.RoundedRect(new Rectangle(0, 0, Width - 1, Height - 1), 10))
                    Region = new Region(path);
            }
            aggLbl.Bounds = new Rectangle(220, 11, Math.Max(60, Width - 220 - PadX), 20);
            LayoutRows();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            using (var path = Pal.RoundedRect(new Rectangle(0, 0, Width - 1, Height - 1), 10))
            using (var pen = new Pen(Color.FromArgb(42, 39, 33), 1f))
                e.Graphics.DrawPath(pen, path);
        }

        // Caller guarantees the row count matches the task list (structure
        // is rebuilt by the form when the signature changes).
        public void Update(string projectName, string aggregate, string mainChat,
                           List<TaskInfo> tasks)
        {
            string display = (projectName ?? "").ToUpperInvariant();
            if (curName != display) { curName = display; Pal.SetText(nameLbl, display); }
            if (curAgg != aggregate) { curAgg = aggregate; Pal.SetText(aggLbl, aggregate); }
            string wantChip = mainChat ?? "";
            if (curChip != wantChip)
            {
                curChip = wantChip;
                chip.ChipText = wantChip;
                chip.Visible = wantChip.Length > 0;
                if (chip.Visible) chip.Width = chip.PreferredWidth();
            }
            for (int i = 0; i < tasks.Count; i++)
            {
                string taskChip = "";
                if (!string.IsNullOrEmpty(tasks[i].ChatTitle) &&
                    tasks[i].ChatTitle != mainChat)
                    taskChip = tasks[i].ChatTitle;
                rows[i].Update(tasks[i], taskChip, i == 0);
            }
        }

        public void BuildRows(int count)
        {
            while (rows.Count < count)
            {
                var row = new TaskRow();
                row.NoteRequested = t => { if (NoteRequested != null) NoteRequested(t); };
                rows.Add(row);
                Controls.Add(row);
            }
            while (rows.Count > count)
            {
                var row = rows[rows.Count - 1];
                rows.RemoveAt(rows.Count - 1);
                Controls.Remove(row);
                row.Dispose();
            }
        }

        public int ComputeHeight(int w)
        {
            int innerW = Math.Max(100, w - PadX * 2);
            int h = HeaderH;
            foreach (var row in rows) h += row.ComputeHeight(innerW);
            return h + 8;
        }

        public void LayoutRows()
        {
            int w = Width;
            if (w <= 0) return;
            int innerW = Math.Max(100, w - PadX * 2);
            int y = HeaderH;
            foreach (var row in rows)
            {
                int h = row.ComputeHeight(innerW);
                row.Bounds = new Rectangle(PadX, y, innerW, h);
                row.LayoutRow();
                y += h;
            }
        }
    }

    // ---------- custom panels ----------
    // Generic title + label/value panels from data.json's
    // "custom_panels". The orchestrator defines them for anything
    // domain-specific; the app renders them verbatim under the project
    // board. Same anti-flash discipline: rows are created once per
    // structure and mutated in place.

    class CustomPanelData
    {
        public string Title = "";
        public List<string[]> Rows = new List<string[]>();
    }

    class CustomPanel : BufferedPanel
    {
        readonly Label titleLbl = new Label();
        readonly List<Label> labelLbls = new List<Label>();
        readonly List<Label> valueLbls = new List<Label>();

        static readonly Font TitleFont = new Font("Segoe UI", 12.5f, FontStyle.Bold);
        static readonly Font LabelFont = new Font("Segoe UI", 10f);
        static readonly Font ValueFont = new Font("Segoe UI", 10f, FontStyle.Bold);

        const int PadX = 16;
        const int HeaderH = 40;
        const int RowH = 24;

        string curTitle = null;
        int rowCount = 0;

        public CustomPanel()
        {
            BackColor = Pal.ProjBg;
            titleLbl.Font = TitleFont;
            titleLbl.ForeColor = Pal.Gold;
            titleLbl.BackColor = Pal.ProjBg;
            titleLbl.AutoSize = true;
            titleLbl.Location = new Point(PadX, 8);
            Controls.Add(titleLbl);
        }

        protected override void OnSizeChanged(EventArgs e)
        {
            base.OnSizeChanged(e);
            if (Width > 20 && Height > 20)
            {
                using (var path = Pal.RoundedRect(new Rectangle(0, 0, Width - 1, Height - 1), 10))
                    Region = new Region(path);
            }
            LayoutRows();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            using (var path = Pal.RoundedRect(new Rectangle(0, 0, Width - 1, Height - 1), 10))
            using (var pen = new Pen(Color.FromArgb(42, 39, 33), 1f))
                e.Graphics.DrawPath(pen, path);
        }

        public void BuildRows(int count)
        {
            rowCount = count;
            while (labelLbls.Count < count)
            {
                var l = new Label();
                l.Font = LabelFont; l.ForeColor = Pal.TextMute;
                l.BackColor = Pal.ProjBg; l.AutoSize = false; l.AutoEllipsis = true;
                Controls.Add(l);
                labelLbls.Add(l);
                var v = new Label();
                v.Font = ValueFont; v.ForeColor = Pal.TextMain;
                v.BackColor = Pal.ProjBg; v.AutoSize = false; v.AutoEllipsis = true;
                Controls.Add(v);
                valueLbls.Add(v);
            }
            while (labelLbls.Count > count)
            {
                int i = labelLbls.Count - 1;
                Controls.Remove(labelLbls[i]); labelLbls[i].Dispose(); labelLbls.RemoveAt(i);
                Controls.Remove(valueLbls[i]); valueLbls[i].Dispose(); valueLbls.RemoveAt(i);
            }
        }

        public void Update(string title, List<string[]> rows)
        {
            string display = (title ?? "").ToUpperInvariant();
            if (curTitle != display) { curTitle = display; Pal.SetText(titleLbl, display); }
            for (int i = 0; i < rows.Count && i < labelLbls.Count; i++)
            {
                Pal.SetText(labelLbls[i], rows[i][0]);
                Pal.SetText(valueLbls[i], rows[i][1]);
            }
        }

        public int ComputeHeight(int w)
        {
            return HeaderH + rowCount * RowH + 8;
        }

        public void LayoutRows()
        {
            int w = Width;
            if (w <= 0) return;
            int innerW = Math.Max(100, w - PadX * 2);
            int labelW = (int)(innerW * 0.45);
            int y = HeaderH;
            for (int i = 0; i < labelLbls.Count; i++)
            {
                labelLbls[i].Bounds = new Rectangle(PadX, y, labelW, RowH);
                valueLbls[i].Bounds = new Rectangle(PadX + labelW + 8, y,
                    Math.Max(40, innerW - labelW - 8), RowH);
                y += RowH;
            }
        }
    }

    // ---------- note editor ----------
    // A small modal editor for one task. Saving writes one JSON file
    // into the configured notes folder; that file is the entire
    // interface between this app and the orchestrator (the app does no
    // networking and no AI).

    class NoteForm : Form
    {
        readonly TaskInfo task;
        readonly string notesDir;
        readonly TextBox noteBox = new TextBox();
        readonly Button saveBtn = new Button();

        static readonly Font HeadFont  = new Font("Segoe UI", 12f, FontStyle.Bold);
        static readonly Font TitleFont = new Font("Segoe UI", 11f, FontStyle.Bold);
        static readonly Font SubFont   = new Font("Segoe UI", 9.5f);
        static readonly Font NoteFont  = new Font("Segoe UI", 10.5f);

        public NoteForm(TaskInfo task, string notesDir, string orchestratorName)
        {
            this.task = task;
            this.notesDir = notesDir;

            Text = "Note for " + orchestratorName;
            BackColor = Pal.Bg;
            ForeColor = Pal.TextMain;
            Font = SubFont;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(540, 356);

            var head = new Label();
            head.Text = "Leave a note on this task";
            head.Font = HeadFont;
            head.ForeColor = Pal.Gold;
            head.Location = new Point(18, 14);
            head.AutoSize = true;
            Controls.Add(head);

            var title = new Label();
            title.Text = task.Title ?? "";
            title.Font = TitleFont;
            title.ForeColor = Pal.TextMain;
            title.Location = new Point(18, 48);
            title.Size = new Size(504, 40);
            Controls.Add(title);

            var sub = new Label();
            string chatName = string.IsNullOrEmpty(task.ChatTitle) ? "Main chat" : task.ChatTitle;
            sub.Text = "Project: " + (task.Project ?? "") + "   ·   Chat: " + chatName;
            sub.Font = SubFont;
            sub.ForeColor = Pal.TextMute;
            sub.Location = new Point(18, 88);
            sub.AutoSize = true;
            Controls.Add(sub);

            noteBox.Multiline = true;
            noteBox.AcceptsReturn = true;
            noteBox.Font = NoteFont;
            noteBox.BackColor = Pal.CardBg;
            noteBox.ForeColor = Pal.TextMain;
            noteBox.BorderStyle = BorderStyle.FixedSingle;
            noteBox.Location = new Point(18, 118);
            noteBox.Size = new Size(504, 176);
            noteBox.TextChanged += (s, e) => { saveBtn.Enabled = noteBox.Text.Trim().Length > 0; };
            Controls.Add(noteBox);

            saveBtn.Text = "Save note";
            saveBtn.Font = SubFont;
            saveBtn.FlatStyle = FlatStyle.Flat;
            saveBtn.BackColor = Pal.CardBg;
            saveBtn.ForeColor = Pal.TextMain;
            saveBtn.FlatAppearance.BorderColor = Pal.Gold;
            saveBtn.Size = new Size(110, 30);
            saveBtn.Location = new Point(412, 308);
            saveBtn.Enabled = false;
            saveBtn.Click += (s, e) => Save();
            Controls.Add(saveBtn);

            var cancelBtn = new Button();
            cancelBtn.Text = "Cancel";
            cancelBtn.Font = SubFont;
            cancelBtn.FlatStyle = FlatStyle.Flat;
            cancelBtn.BackColor = Pal.CardBg;
            cancelBtn.ForeColor = Pal.TextDim;
            cancelBtn.FlatAppearance.BorderColor = Pal.Border;
            cancelBtn.Size = new Size(90, 30);
            cancelBtn.Location = new Point(312, 308);
            cancelBtn.DialogResult = DialogResult.Cancel;
            Controls.Add(cancelBtn);

            AcceptButton = saveBtn;
            CancelButton = cancelBtn;
            Shown += (s, e) => noteBox.Focus();
        }

        void Save()
        {
            string text = noteBox.Text.Trim();
            if (text.Length == 0) return;
            try
            {
                Directory.CreateDirectory(notesDir);
                string id = Guid.NewGuid().ToString();
                var d = new Dictionary<string, object>();
                d["id"] = id;
                d["created_at"] = DateTimeOffset.Now.ToString("o");
                d["task_id"] = task.Id ?? "";
                d["task_title"] = task.Title ?? "";
                d["project"] = task.Project ?? "";
                d["chat_id"] = string.IsNullOrEmpty(task.ChatId) ? null : task.ChatId;
                d["chat_title"] = task.ChatTitle ?? "";
                d["note"] = text;
                string json = new JavaScriptSerializer().Serialize(d);
                string name = "note-" + DateTime.Now.ToString("yyyyMMdd-HHmmss")
                              + "-" + id.Substring(0, 8) + ".json";
                File.WriteAllText(Path.Combine(notesDir, name), json);
                DialogResult = DialogResult.OK;
                Close();
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "Could not save the note: " + ex.Message,
                    "Work Dashboard", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }
    }

    // ---------- the form ----------

    public class DashboardForm : Form
    {
        const int StripY = 54;
        const int CardH = 150;
        const int StorageY = 212;
        const int StorageH = 54;
        const int GoldY = 274;
        const int ListY = 284;
        const int FooterH = 30;

        readonly string baseDir;
        readonly string dataPath;
        readonly string tasksPath;
        readonly string settingsPath;
        readonly string notesDir;

        Label titleLabel;
        Label headerLabel;
        Panel goldLine;
        StorageControl storageControl;
        CheckBox topmostBox;
        Button accessBtn;
        Panel rowsHost;
        Panel contentPanel;
        Label footerLabel;
        Timer timer;

        readonly AgentCard[] agentCards;
        readonly List<ProjectPanel> projectPanels = new List<ProjectPanel>();
        readonly List<CustomPanel> customPanels = new List<CustomPanel>();
        List<CustomPanelData> currentCustom = new List<CustomPanelData>();
        string boardSignature = null;

        public DashboardForm()
        {
            baseDir = AppDomain.CurrentDomain.BaseDirectory;
            Cfg.Load(baseDir);
            dataPath = Cfg.Resolve(baseDir, Cfg.DataFile);
            tasksPath = Cfg.Resolve(baseDir, Cfg.TasksFile);
            settingsPath = Path.Combine(baseDir, "agentterminal-settings.txt");
            notesDir = Cfg.Resolve(baseDir, Cfg.NotesFolder);

            Text = Cfg.AppTitle;
            BackColor = Pal.Bg;
            ForeColor = Pal.TextMain;
            Font = new Font("Segoe UI", 10.5f);
            DoubleBuffered = true;
            MinimumSize = new Size(760, 540);

            titleLabel = new Label();
            titleLabel.Text = Cfg.BoardTitle;
            titleLabel.ForeColor = Pal.Gold;
            titleLabel.Font = new Font("Segoe UI", 17f, FontStyle.Bold);
            titleLabel.AutoSize = true;
            titleLabel.Location = new Point(22, 10);
            Controls.Add(titleLabel);

            headerLabel = new Label();
            headerLabel.ForeColor = Pal.TextDim;
            headerLabel.Font = new Font("Segoe UI", 10.5f);
            headerLabel.AutoSize = false;
            headerLabel.TextAlign = ContentAlignment.MiddleRight;
            Controls.Add(headerLabel);

            agentCards = new AgentCard[Math.Max(1, Cfg.Agents.Count)];
            for (int i = 0; i < agentCards.Length; i++)
            {
                agentCards[i] = new AgentCard();
                Controls.Add(agentCards[i]);
            }

            storageControl = new StorageControl();
            Controls.Add(storageControl);

            goldLine = new Panel();
            goldLine.BackColor = Pal.Gold;
            goldLine.Height = 2;
            Controls.Add(goldLine);

            footerLabel = new Label();
            footerLabel.ForeColor = Pal.TextMute;
            footerLabel.Font = new Font("Segoe UI", 9.5f);
            footerLabel.TextAlign = ContentAlignment.MiddleLeft;
            footerLabel.Padding = new Padding(24, 0, 0, 0);
            footerLabel.Text = "loading...";
            Controls.Add(footerLabel);

            topmostBox = new CheckBox();
            topmostBox.Text = "Always on top";
            topmostBox.ForeColor = Pal.TextDim;
            topmostBox.Font = new Font("Segoe UI", 9.5f);
            topmostBox.AutoSize = true;
            Controls.Add(topmostBox);
            topmostBox.CheckedChanged += (s, e) =>
            {
                TopMost = topmostBox.Checked;
                SaveSettings();
            };

            accessBtn = new Button();
            accessBtn.Text = "Orchestrator access";
            accessBtn.ForeColor = Pal.TextDim;
            accessBtn.BackColor = Pal.CardBg;
            accessBtn.Font = new Font("Segoe UI", 9.5f);
            accessBtn.FlatStyle = FlatStyle.Flat;
            accessBtn.FlatAppearance.BorderColor = Pal.Border;
            accessBtn.FlatAppearance.MouseOverBackColor = Pal.ProjBg;
            accessBtn.Cursor = Cursors.Hand;
            accessBtn.TabStop = false;
            accessBtn.Size = new Size(168, 22);
            accessBtn.Click += (s, e) =>
            {
                using (var dlg = new AccessForm())
                    dlg.ShowDialog(this);
            };
            Controls.Add(accessBtn);

            rowsHost = new BufferedPanel();
            rowsHost.AutoScroll = true;
            rowsHost.BackColor = Pal.Bg;
            Controls.Add(rowsHost);

            contentPanel = new BufferedPanel();
            contentPanel.BackColor = Pal.Bg;
            contentPanel.Location = new Point(0, 0);
            rowsHost.Controls.Add(contentPanel);

            LoadSettings();
            LayoutChrome();

            timer = new Timer();
            timer.Interval = Math.Max(2, Cfg.RefreshSeconds) * 1000;
            timer.Tick += (s, e) => RefreshData();
            timer.Start();

            FormClosing += (s, e) => SaveSettings();
            Resize += (s, e) => { LayoutChrome(); LayoutBoard(); };
            RefreshData();
        }

        void LayoutChrome()
        {
            int w = ClientSize.Width;
            int h = ClientSize.Height;
            if (w <= 0 || h <= 0) return;
            headerLabel.Bounds = new Rectangle(w / 2, 14, w / 2 - 22, 24);
            int n = agentCards.Length;
            int cardW = Math.Max(180, (w - 44 - 14 * (n - 1)) / n);
            for (int i = 0; i < n; i++)
                agentCards[i].Bounds = new Rectangle(22 + i * (cardW + 14), StripY, cardW, CardH);
            storageControl.Bounds = new Rectangle(22, StorageY, Math.Max(100, w - 44), StorageH);
            goldLine.Location = new Point(0, GoldY);
            goldLine.Width = w;
            rowsHost.Bounds = new Rectangle(0, ListY, w, Math.Max(50, h - ListY - FooterH));
            footerLabel.Bounds = new Rectangle(0, h - FooterH,
                Math.Max(100, w - 190 - accessBtn.Width - 12), FooterH);
            topmostBox.Location = new Point(w - topmostBox.Width - 22, h - FooterH + 5);
            accessBtn.Location = new Point(w - topmostBox.Width - 22 - 10 - accessBtn.Width,
                                           h - FooterH + 4);
        }

        // ---------- data ----------

        void SetFooter(string text, Color color)
        {
            Pal.SetText(footerLabel, text);
            Pal.SetColor(footerLabel, color);
        }

        static string Get(Dictionary<string, object> d, string key)
        {
            object v;
            if (d != null && d.TryGetValue(key, out v) && v != null) return v.ToString();
            return "";
        }

        static double GetDouble(Dictionary<string, object> d, string key)
        {
            object v;
            if (d != null && d.TryGetValue(key, out v) && v != null)
            {
                try { return Convert.ToDouble(v); } catch { return -1; }
            }
            return -1;
        }

        static bool GetBool(Dictionary<string, object> d, string key)
        {
            object v;
            if (d != null && d.TryGetValue(key, out v) && v is bool) return (bool)v;
            return false;
        }

        static long GetLong(Dictionary<string, object> d, string key)
        {
            object v;
            if (d != null && d.TryGetValue(key, out v) && v != null)
            {
                try { return Convert.ToInt64(v); } catch { return 0; }
            }
            return 0;
        }

        void RefreshData()
        {
            try
            {
                if (!File.Exists(dataPath))
                {
                    currentCustom = new List<CustomPanelData>();
                    var fallback = LoadTasksFallback();
                    if (fallback.Count > 0)
                    {
                        Pal.SetText(headerLabel, "");
                        UpdateAgents(fallback, null, null);
                        storageControl.SetData(new List<DriveInfo>());
                        BuildBoard(fallback);
                        SetFooter("showing " + Path.GetFileName(tasksPath) +
                            " directly - no " + Path.GetFileName(dataPath) +
                            " published yet", Pal.ColWaiting);
                        return;
                    }
                    Pal.SetText(headerLabel, "");
                    UpdateAgents(new List<TaskInfo>(), null, null);
                    storageControl.SetData(new List<DriveInfo>());
                    BuildBoard(new List<TaskInfo>());
                    SetFooter(Path.GetFileName(dataPath) +
                        " not found next to the app - waiting for a publisher to write it", Pal.ColBlocked);
                    return;
                }
                var info = new FileInfo(dataPath);
                string json = File.ReadAllText(dataPath);
                var ser = new JavaScriptSerializer();
                var root = ser.Deserialize<Dictionary<string, object>>(json);

                var header = root.ContainsKey("header")
                    ? root["header"] as Dictionary<string, object> : null;
                Pal.SetText(headerLabel, Get(header, "line"));

                var tasks = new List<TaskInfo>();
                object tasksObj;
                if (root.TryGetValue("tasks", out tasksObj))
                {
                    var list = tasksObj as ArrayList;
                    if (list != null)
                    {
                        foreach (var item in list)
                        {
                            var t = item as Dictionary<string, object>;
                            if (t == null) continue;
                            tasks.Add(new TaskInfo
                            {
                                Id = Get(t, "id"),
                                Title = Get(t, "title"),
                                Worker = Get(t, "worker"),
                                Status = Get(t, "status"),
                                Progress = Get(t, "progress"),
                                Updated = Get(t, "updated"),
                                Project = Get(t, "project"),
                                ChatTitle = Get(t, "chat_title"),
                                ChatId = Get(t, "chat_id"),
                                Health = Get(t, "health"),
                                HealthReason = Get(t, "health_reason"),
                                EtaText = Get(t, "eta_text"),
                                ElapsedText = Get(t, "elapsed_text"),
                                HeartbeatAgeText = Get(t, "heartbeat_age_text"),
                                ProgressPct = GetDouble(t, "progress_pct"),
                            });
                        }
                    }
                }

                // Storage drives + per-agent usage, both published into
                // the data file by the orchestrator's pipeline. A missing/null usage entry
                // means "no verified source" and renders as unknown.
                var drives = new List<DriveInfo>();
                object storageObj;
                if (root.TryGetValue("storage", out storageObj))
                {
                    var slist = storageObj as ArrayList;
                    if (slist != null)
                    {
                        foreach (var item in slist)
                        {
                            var d = item as Dictionary<string, object>;
                            if (d == null) continue;
                            drives.Add(new DriveInfo
                            {
                                Letter = Get(d, "drive"),
                                Name = Get(d, "name"),
                                TotalBytes = GetLong(d, "total_bytes"),
                                FreeBytes = GetLong(d, "free_bytes"),
                                UsedPct = GetDouble(d, "used_pct"),
                            });
                        }
                    }
                }
                storageControl.SetData(drives);

                Dictionary<string, object> usage = null;
                object usageObj;
                if (root.TryGetValue("usage", out usageObj))
                    usage = usageObj as Dictionary<string, object>;

                // Custom panels: generic title + label/value rows,
                // rendered verbatim under the project board.
                var custom = new List<CustomPanelData>();
                object cpObj;
                if (root.TryGetValue("custom_panels", out cpObj))
                {
                    var clist = cpObj as ArrayList;
                    if (clist != null)
                    {
                        foreach (var item in clist)
                        {
                            var cd = item as Dictionary<string, object>;
                            if (cd == null) continue;
                            var panel = new CustomPanelData { Title = Get(cd, "title") };
                            object rowsObj;
                            if (cd.TryGetValue("rows", out rowsObj))
                            {
                                var rlist = rowsObj as ArrayList;
                                if (rlist != null)
                                {
                                    foreach (var r in rlist)
                                    {
                                        var pair = r as ArrayList;
                                        if (pair != null && pair.Count >= 2)
                                        {
                                            panel.Rows.Add(new[]
                                            {
                                                pair[0] == null ? "" : pair[0].ToString(),
                                                pair[1] == null ? "" : pair[1].ToString(),
                                            });
                                        }
                                        else
                                        {
                                            var rd = r as Dictionary<string, object>;
                                            if (rd != null)
                                                panel.Rows.Add(new[] { Get(rd, "label"), Get(rd, "value") });
                                        }
                                    }
                                }
                            }
                            custom.Add(panel);
                        }
                    }
                }
                currentCustom = custom;

                UpdateAgents(tasks, header, usage);
                BuildBoard(tasks);

                string asOf = "";
                object ao;
                if (root.TryGetValue("as_of", out ao) && ao != null) asOf = ao.ToString();

                var age = DateTime.Now - info.LastWriteTime;
                if (age.TotalSeconds > 180)
                {
                    SetFooter("DATA STALE - as of " + asOf +
                        " (file last written " + info.LastWriteTime.ToString("h:mm:ss tt") +
                        ", " + (int)age.TotalMinutes + " min ago)", Pal.ColBlocked);
                }
                else
                {
                    SetFooter("as of " + asOf + " - refreshes every " +
                        Cfg.RefreshSeconds + " seconds", Pal.TextMute);
                }
            }
            catch (Exception ex)
            {
                SetFooter("could not read " + Path.GetFileName(dataPath) + ": " + ex.Message, Pal.ColBlocked);
            }
        }

        // First-run fallback: no data file yet, but a tasks file exists.
        // Render the board straight from the task registry so a fresh
        // install shows something real before a publisher pipeline is
        // wired up. Health/ETA/usage/storage stay empty (unknown), the
        // same honesty rule as everywhere else in the app.
        List<TaskInfo> LoadTasksFallback()
        {
            var tasks = new List<TaskInfo>();
            try
            {
                if (!File.Exists(tasksPath)) return tasks;
                var ser = new JavaScriptSerializer();
                var list = ser.Deserialize<ArrayList>(File.ReadAllText(tasksPath));
                if (list == null) return tasks;
                foreach (var item in list)
                {
                    var t = item as Dictionary<string, object>;
                    if (t == null) continue;
                    string chatTitle = "", chatId = "";
                    object chatObj;
                    if (t.TryGetValue("chat", out chatObj))
                    {
                        var chat = chatObj as Dictionary<string, object>;
                        if (chat != null)
                        {
                            chatTitle = Get(chat, "title");
                            chatId = Get(chat, "id");
                        }
                    }
                    string progress = Get(t, "progress");
                    if (progress.Length == 0) progress = Get(t, "progress_note");
                    string updated = Get(t, "updated");
                    if (updated.Length == 0)
                    {
                        updated = Get(t, "updated_at");
                        if (updated.Length > 16)
                            updated = updated.Substring(0, 16).Replace('T', ' ');
                    }
                    tasks.Add(new TaskInfo
                    {
                        Id = Get(t, "id"),
                        Title = Get(t, "title"),
                        Worker = Get(t, "worker"),
                        Status = Get(t, "status"),
                        Progress = progress,
                        Updated = updated,
                        Project = Get(t, "project"),
                        ChatTitle = chatTitle,
                        ChatId = chatId,
                        ProgressPct = GetDouble(t, "progress_pct"),
                    });
                }
            }
            catch { /* a broken tasks file renders as an empty board */ }
            return tasks;
        }

        // ---------- agents ----------

        // A task belongs to the first configured agent whose match
        // tokens appear in the task's "worker" string (case-insensitive).
        static int AgentIndex(string worker)
        {
            if (string.IsNullOrEmpty(worker)) return -1;
            for (int a = 0; a < Cfg.Agents.Count; a++)
            {
                foreach (var tok in Cfg.Agents[a].Match)
                {
                    if (!string.IsNullOrEmpty(tok) &&
                        worker.IndexOf(tok, StringComparison.OrdinalIgnoreCase) >= 0)
                        return a;
                }
            }
            return -1;
        }

        // Idle-card "is it running anyway" hint from the feed header.
        // Two shapes are understood: a "running" object keyed by agent
        // name (lowercase) or usage key, and flat "<name>_running"
        // booleans. Absent either way = not known to be running.
        static bool AgentRunning(Dictionary<string, object> header, AgentCfg cfg)
        {
            if (header == null || cfg == null) return false;
            object runObj;
            if (header.TryGetValue("running", out runObj))
            {
                var map = runObj as Dictionary<string, object>;
                if (map != null)
                {
                    if (GetBool(map, cfg.Name.ToLowerInvariant())) return true;
                    if (!string.IsNullOrEmpty(cfg.UsageKey) && GetBool(map, cfg.UsageKey)) return true;
                }
            }
            if (GetBool(header, cfg.Name.ToLowerInvariant().Replace(' ', '_') + "_running")) return true;
            if (!string.IsNullOrEmpty(cfg.UsageKey) && GetBool(header, cfg.UsageKey + "_running")) return true;
            return false;
        }

        static string CountsText(Dictionary<string, int> counts)
        {
            var parts = new List<string>();
            string[] order = { "working", "waiting", "queued", "blocked", "done" };
            foreach (var s in order)
            {
                int n;
                if (counts.TryGetValue(s, out n) && n > 0) parts.Add(n + " " + s);
            }
            return string.Join(" · ", parts.ToArray());
        }

        // Fill an agent card's usage fields from the feed's usage entry
        // under the agent's configured usage_key. A null key or a null
        // entry is a source the pipeline could not verify: fraction
        // stays -1, the inner ring renders empty grey, and the card
        // literally says unknown.
        static void ApplyUsage(AgentInfo info, Dictionary<string, object> usage, string key)
        {
            info.UsageFraction = -1;
            info.UsageText = "Usage unknown";
            if (usage == null || string.IsNullOrEmpty(key)) return;
            object entryObj;
            if (!usage.TryGetValue(key, out entryObj)) return;
            var entry = entryObj as Dictionary<string, object>;
            if (entry == null) return;
            double remaining = GetDouble(entry, "remaining_pct");
            if (remaining < 0) return;
            info.UsageFraction = Math.Min(1.0, remaining / 100.0);
            string pct = remaining == Math.Floor(remaining)
                ? ((int)remaining).ToString() : remaining.ToString("0.0");
            string detail = Get(entry, "detail");
            string resets = Get(entry, "resets_text");
            // Card text space is tight: abbreviate the long window word
            // so the percent AND the reset time both survive FitToLine.
            if (detail == "week") detail = "wk";
            if (detail == "session (5h)") detail = "session";
            string text = "Usage " + pct + "% left";
            if (!string.IsNullOrEmpty(detail) && !string.IsNullOrEmpty(resets))
                text += " · " + detail + " resets " + resets;
            else if (!string.IsNullOrEmpty(resets))
                text += " · resets " + resets;
            info.UsageText = text;
        }

        void UpdateAgents(List<TaskInfo> tasks, Dictionary<string, object> header,
                          Dictionary<string, object> usage)
        {
            for (int a = 0; a < agentCards.Length; a++)
            {
                var cfg = Cfg.Agents[a];
                var mine = new List<TaskInfo>();
                foreach (var t in tasks)
                    if (AgentIndex(t.Worker) == a) mine.Add(t);

                var info = new AgentInfo { Name = cfg.Name, Role = cfg.Role };
                if (mine.Count == 0)
                {
                    info.Fraction = -1;
                    info.CenterText = "—";
                    info.SubText = "IDLE";
                    info.CountsText = "no board tasks";
                    info.NowText = AgentRunning(header, cfg)
                        ? "Now: Running - no task on the board"
                        : "Now: Idle - no task on the board";
                }
                else
                {
                    var counts = new Dictionary<string, int>();
                    int done = 0;
                    TaskInfo current = null;
                    foreach (var t in mine)
                    {
                        int n;
                        counts.TryGetValue(t.Status, out n);
                        counts[t.Status] = n + 1;
                        if (t.Status == "done") done++;
                        else if (current == null) current = t;
                    }
                    info.Fraction = (double)done / mine.Count;
                    info.CenterText = (int)Math.Round(info.Fraction * 100.0) + "%";
                    info.SubText = "OF TASKS DONE";
                    info.CountsText = CountsText(counts);
                    info.NowText = current != null
                        ? "Now: " + current.Title
                        : "Now: All board tasks done";
                }
                ApplyUsage(info, usage, cfg.UsageKey);
                agentCards[a].Update(info);
            }
        }

        // ---------- board ----------

        class ProjectGroup
        {
            public string Name;
            public List<TaskInfo> Tasks = new List<TaskInfo>();
        }

        static List<ProjectGroup> GroupTasks(List<TaskInfo> tasks)
        {
            var byName = new Dictionary<string, ProjectGroup>();
            var groups = new List<ProjectGroup>();
            foreach (var t in tasks)
            {
                string name = string.IsNullOrEmpty(t.Project) ? "Other" : t.Project;
                ProjectGroup g;
                if (!byName.TryGetValue(name, out g))
                {
                    g = new ProjectGroup { Name = name };
                    byName[name] = g;
                    groups.Add(g);
                }
                g.Tasks.Add(t);
            }
            groups.Sort((x, y) =>
            {
                int ix = Cfg.ProjectOrder.IndexOf(x.Name);
                int iy = Cfg.ProjectOrder.IndexOf(y.Name);
                if (ix < 0 && x.Name != "Other") ix = Cfg.ProjectOrder.Count;
                if (iy < 0 && y.Name != "Other") iy = Cfg.ProjectOrder.Count;
                if (x.Name == "Other") ix = Cfg.ProjectOrder.Count + 1;
                if (y.Name == "Other") iy = Cfg.ProjectOrder.Count + 1;
                if (ix != iy) return ix.CompareTo(iy);
                return string.Compare(x.Name, y.Name, StringComparison.OrdinalIgnoreCase);
            });
            return groups;
        }

        static string MainChat(List<TaskInfo> tasks)
        {
            var counts = new Dictionary<string, int>();
            string best = "";
            int bestN = 0;
            foreach (var t in tasks)
            {
                if (string.IsNullOrEmpty(t.ChatTitle)) continue;
                int n;
                counts.TryGetValue(t.ChatTitle, out n);
                n++;
                counts[t.ChatTitle] = n;
                if (n > bestN) { bestN = n; best = t.ChatTitle; }
            }
            return best;
        }

        void BuildBoard(List<TaskInfo> tasks)
        {
            var groups = GroupTasks(tasks);

            // Structure signature: project names + per-project task ids in
            // order. Data-only changes (status, notes, counts) never touch
            // it, so a plain refresh mutates existing controls in place.
            var sig = new System.Text.StringBuilder();
            foreach (var g in groups)
            {
                sig.Append("P:").Append(g.Name).Append("[");
                foreach (var t in g.Tasks) sig.Append(t.Id).Append(",");
                sig.Append("];");
            }
            foreach (var cp in currentCustom)
            {
                sig.Append("K:").Append(cp.Title).Append("[");
                foreach (var row in cp.Rows) sig.Append(row[0]).Append(",");
                sig.Append("];");
            }
            string signature = sig.ToString();

            SuspendLayout();
            contentPanel.SuspendLayout();
            try
            {
                if (signature != boardSignature)
                {
                    boardSignature = signature;
                    foreach (var p in projectPanels)
                    {
                        contentPanel.Controls.Remove(p);
                        p.Dispose();
                    }
                    projectPanels.Clear();
                    foreach (var g in groups)
                    {
                        var panel = new ProjectPanel();
                        panel.NoteRequested = OpenNoteEditor;
                        panel.BuildRows(g.Tasks.Count);
                        projectPanels.Add(panel);
                        contentPanel.Controls.Add(panel);
                    }
                    foreach (var p in customPanels)
                    {
                        contentPanel.Controls.Remove(p);
                        p.Dispose();
                    }
                    customPanels.Clear();
                    foreach (var cp in currentCustom)
                    {
                        var panel = new CustomPanel();
                        panel.BuildRows(cp.Rows.Count);
                        customPanels.Add(panel);
                        contentPanel.Controls.Add(panel);
                    }
                }
                for (int i = 0; i < groups.Count; i++)
                {
                    var g = groups[i];
                    var counts = new Dictionary<string, int>();
                    foreach (var t in g.Tasks)
                    {
                        int n;
                        counts.TryGetValue(t.Status, out n);
                        counts[t.Status] = n + 1;
                    }
                    projectPanels[i].Update(g.Name, CountsText(counts),
                        MainChat(g.Tasks), g.Tasks);
                }
                for (int i = 0; i < currentCustom.Count && i < customPanels.Count; i++)
                    customPanels[i].Update(currentCustom[i].Title, currentCustom[i].Rows);
            }
            finally
            {
                contentPanel.ResumeLayout();
                ResumeLayout();
            }
            LayoutBoard();
        }

        void LayoutBoard()
        {
            int hostW = rowsHost.ClientSize.Width;
            int hostH = rowsHost.ClientSize.Height;
            if (hostW <= 0 || hostH <= 0) return;

            // First pass at full width; if the content overflows, the
            // vertical scrollbar takes width, so lay out again narrower.
            // Bounds are only assigned when they actually change.
            int contentH = LayoutPanels(hostW);
            if (contentH > hostH)
                contentH = LayoutPanels(hostW - SystemInformation.VerticalScrollBarWidth);

            var size = new Size(hostW, contentH);
            if (contentPanel.Size != size) contentPanel.Size = size;
            var min = new Size(0, contentH);
            if (rowsHost.AutoScrollMinSize != min) rowsHost.AutoScrollMinSize = min;
        }

        int LayoutPanels(int width)
        {
            int panelW = Math.Max(200, width - 28);
            int y = 6;
            foreach (var panel in projectPanels)
            {
                int h = panel.ComputeHeight(panelW);
                var bounds = new Rectangle(14, y, panelW, h);
                if (panel.Bounds != bounds) panel.Bounds = bounds;
                panel.LayoutRows();
                y += h + 12;
            }
            foreach (var panel in customPanels)
            {
                int h = panel.ComputeHeight(panelW);
                var bounds = new Rectangle(14, y, panelW, h);
                if (panel.Bounds != bounds) panel.Bounds = bounds;
                panel.LayoutRows();
                y += h + 12;
            }
            return y + 2;
        }

        // ---------- notes ----------

        void OpenNoteEditor(TaskInfo t)
        {
            if (t == null) return;
            using (var dlg = new NoteForm(t, notesDir, Cfg.OrchestratorName))
            {
                if (dlg.ShowDialog(this) == DialogResult.OK)
                    SetFooter("Note saved for \"" + t.Title + "\" - " +
                              Cfg.OrchestratorName + " will pick it up from here",
                              Pal.ColDone);
            }
        }

        // ---------- settings ----------

        void LoadSettings()
        {
            // default spot: secondary screen if there is one, else primary
            var scr = Screen.PrimaryScreen;
            foreach (var s in Screen.AllScreens)
                if (!s.Primary) { scr = s; break; }
            var wa = scr.WorkingArea;
            int width = Math.Min(1240, wa.Width - 80);
            int height = Math.Min(820, wa.Height - 80);
            int left = wa.Left + 40;
            int top = wa.Top + 40;
            bool onTop = false;
            bool haveSaved = false;
            try
            {
                if (File.Exists(settingsPath))
                {
                    foreach (var rawLine in File.ReadAllLines(settingsPath))
                    {
                        var parts = rawLine.Split(new[] { '=' }, 2);
                        if (parts.Length != 2) continue;
                        int n;
                        switch (parts[0].Trim())
                        {
                            case "Left":   if (int.TryParse(parts[1], out n)) { left = n; haveSaved = true; } break;
                            case "Top":    if (int.TryParse(parts[1], out n)) top = n; break;
                            case "Width":  if (int.TryParse(parts[1], out n)) width = n; break;
                            case "Height": if (int.TryParse(parts[1], out n)) height = n; break;
                            case "AlwaysOnTop": onTop = parts[1].Trim() == "1"; break;
                        }
                    }
                }
            }
            catch { /* defaults are fine */ }

            if (haveSaved)
            {
                // keep the window on a visible screen
                bool visible = false;
                foreach (var s in Screen.AllScreens)
                    if (s.WorkingArea.IntersectsWith(new Rectangle(left, top, 200, 120)))
                        visible = true;
                if (!visible)
                {
                    left = wa.Left + 40;
                    top = wa.Top + 40;
                }
            }
            StartPosition = FormStartPosition.Manual;
            Location = new Point(left, top);
            Size = new Size(Math.Max(760, width), Math.Max(540, height));
            topmostBox.Checked = onTop;
            TopMost = onTop;
        }

        void SaveSettings()
        {
            try
            {
                var lines = new[]
                {
                    "Left=" + Left,
                    "Top=" + Top,
                    "Width=" + Width,
                    "Height=" + Height,
                    "AlwaysOnTop=" + (topmostBox.Checked ? "1" : "0"),
                };
                File.WriteAllLines(settingsPath, lines);
            }
            catch { /* non-fatal */ }
        }
    }

    // ---------- remote access (Orchestrator access panel) ----------
    // Shows and controls the two Windows services an orchestrator
    // typically uses to reach this machine: SSH and VNC. Detection is
    // read-only; starting/stopping a service needs administrator
    // rights, so when the app is not elevated the toggles are disabled
    // and the panel offers to relaunch elevated instead of failing
    // silently. No passwords are read, stored, or displayed anywhere:
    // authentication belongs to the services themselves (use key-only
    // SSH and a strong VNC password, set up outside this app).

    static class ServiceOps
    {
        public static ServiceController Find(string serviceName)
        {
            if (string.IsNullOrEmpty(serviceName)) return null;
            try
            {
                foreach (var s in ServiceController.GetServices())
                {
                    if (string.Equals(s.ServiceName, serviceName,
                                       StringComparison.OrdinalIgnoreCase))
                        return s;
                }
            }
            catch { }
            return null;
        }

        public static bool IsAdmin()
        {
            try
            {
                using (var id = WindowsIdentity.GetCurrent())
                    return new WindowsPrincipal(id)
                        .IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch { return false; }
        }

        public static List<string> LocalAddresses()
        {
            var list = new List<string>();
            try
            {
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;
                    foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                    {
                        if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                        string ip = ua.Address.ToString();
                        if (!list.Contains(ip)) list.Add(ip);
                    }
                }
            }
            catch { }
            return list;
        }
    }

    class AccessForm : Form
    {
        readonly Label sshState = new Label();
        readonly Label vncState = new Label();
        readonly Button sshToggle = new Button();
        readonly Button vncToggle = new Button();
        readonly Label adminNote = new Label();
        readonly Button relaunchBtn = new Button();
        readonly TextBox summaryBox = new TextBox();
        readonly Timer refreshTimer = new Timer();

        static readonly Font HeadFont = new Font("Segoe UI", 13f, FontStyle.Bold);
        static readonly Font SecFont  = new Font("Segoe UI", 11f, FontStyle.Bold);
        static readonly Font BodyFont = new Font("Segoe UI", 9.5f);
        static readonly Font WarnFont = new Font("Segoe UI", 9.5f, FontStyle.Bold);

        bool busy = false;

        public AccessForm()
        {
            Text = "Orchestrator access";
            BackColor = Pal.Bg;
            ForeColor = Pal.TextMain;
            Font = BodyFont;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(640, 600);

            var head = new Label();
            head.Text = "Let your orchestrator reach this machine";
            head.Font = HeadFont;
            head.ForeColor = Pal.Gold;
            head.Location = new Point(20, 14);
            head.AutoSize = true;
            Controls.Add(head);

            var warn = new Label();
            warn.Text = "WARNING: enabling SSH or VNC exposes this machine to the network. " +
                "Only run them on a private network or behind a VPN (for example Tailscale), " +
                "use key-only SSH authentication, and turn them off when you are not using them.";
            warn.Font = WarnFont;
            warn.ForeColor = Pal.ColStale;
            warn.Location = new Point(20, 46);
            warn.Size = new Size(600, 54);
            Controls.Add(warn);

            BuildServiceRow(Cfg.Ssh, 106, sshState, sshToggle);
            BuildServiceRow(Cfg.Vnc, 196, vncState, vncToggle);

            adminNote.Font = BodyFont;
            adminNote.ForeColor = Pal.ColStale;
            adminNote.Location = new Point(20, 288);
            adminNote.Size = new Size(380, 34);
            Controls.Add(adminNote);

            relaunchBtn.Text = "Relaunch as administrator";
            relaunchBtn.Font = BodyFont;
            relaunchBtn.FlatStyle = FlatStyle.Flat;
            relaunchBtn.BackColor = Pal.CardBg;
            relaunchBtn.ForeColor = Pal.TextMain;
            relaunchBtn.FlatAppearance.BorderColor = Pal.Gold;
            relaunchBtn.FlatAppearance.MouseOverBackColor = Pal.ProjBg;
            relaunchBtn.Size = new Size(190, 30);
            relaunchBtn.Location = new Point(430, 286);
            relaunchBtn.Click += (s, e) => RelaunchElevated();
            Controls.Add(relaunchBtn);

            var sumHead = new Label();
            sumHead.Text = "Connection summary (give this to your orchestrator)";
            sumHead.Font = SecFont;
            sumHead.ForeColor = Pal.TextMain;
            sumHead.Location = new Point(20, 330);
            sumHead.AutoSize = true;
            Controls.Add(sumHead);

            summaryBox.Multiline = true;
            summaryBox.ReadOnly = true;
            summaryBox.Font = new Font("Consolas", 9.5f);
            summaryBox.BackColor = Pal.CardBg;
            summaryBox.ForeColor = Pal.TextDim;
            summaryBox.BorderStyle = BorderStyle.FixedSingle;
            summaryBox.Location = new Point(20, 360);
            summaryBox.Size = new Size(600, 150);
            Controls.Add(summaryBox);

            var copyBtn = new Button();
            copyBtn.Text = "Copy summary";
            copyBtn.Font = BodyFont;
            copyBtn.FlatStyle = FlatStyle.Flat;
            copyBtn.BackColor = Pal.CardBg;
            copyBtn.ForeColor = Pal.TextMain;
            copyBtn.FlatAppearance.BorderColor = Pal.Border;
            copyBtn.FlatAppearance.MouseOverBackColor = Pal.ProjBg;
            copyBtn.Size = new Size(120, 30);
            copyBtn.Location = new Point(20, 526);
            copyBtn.Click += (s, e) =>
            {
                try { Clipboard.SetText(summaryBox.Text); } catch { }
            };
            Controls.Add(copyBtn);

            var refreshBtn = new Button();
            refreshBtn.Text = "Refresh";
            refreshBtn.Font = BodyFont;
            refreshBtn.FlatStyle = FlatStyle.Flat;
            refreshBtn.BackColor = Pal.CardBg;
            refreshBtn.ForeColor = Pal.TextDim;
            refreshBtn.FlatAppearance.BorderColor = Pal.Border;
            refreshBtn.FlatAppearance.MouseOverBackColor = Pal.ProjBg;
            refreshBtn.Size = new Size(100, 30);
            refreshBtn.Location = new Point(152, 526);
            refreshBtn.Click += (s, e) => RefreshStates();
            Controls.Add(refreshBtn);

            var closeBtn = new Button();
            closeBtn.Text = "Close";
            closeBtn.Font = BodyFont;
            closeBtn.FlatStyle = FlatStyle.Flat;
            closeBtn.BackColor = Pal.CardBg;
            closeBtn.ForeColor = Pal.TextDim;
            closeBtn.FlatAppearance.BorderColor = Pal.Border;
            closeBtn.FlatAppearance.MouseOverBackColor = Pal.ProjBg;
            closeBtn.Size = new Size(100, 30);
            closeBtn.Location = new Point(520, 526);
            closeBtn.DialogResult = DialogResult.Cancel;
            Controls.Add(closeBtn);
            CancelButton = closeBtn;

            refreshTimer.Interval = 3000;
            refreshTimer.Tick += (s, e) => RefreshStates();
            refreshTimer.Start();
            FormClosed += (s, e) => refreshTimer.Stop();

            RefreshStates();
        }

        void BuildServiceRow(ServiceCfg cfg, int y, Label state, Button toggle)
        {
            var title = new Label();
            title.Text = cfg.Label;
            title.Font = SecFont;
            title.ForeColor = Pal.TextMain;
            title.Location = new Point(20, y);
            title.AutoSize = true;
            Controls.Add(title);

            var sub = new Label();
            sub.Text = "Service: " + cfg.ServiceName + "   ·   Port: " + cfg.Port;
            sub.Font = BodyFont;
            sub.ForeColor = Pal.TextMute;
            sub.Location = new Point(20, y + 28);
            sub.AutoSize = true;
            Controls.Add(sub);

            state.Font = BodyFont;
            state.Location = new Point(20, y + 52);
            state.Size = new Size(380, 20);
            Controls.Add(state);

            toggle.Font = BodyFont;
            toggle.FlatStyle = FlatStyle.Flat;
            toggle.BackColor = Pal.CardBg;
            toggle.ForeColor = Pal.TextMain;
            toggle.FlatAppearance.BorderColor = Pal.Border;
            toggle.FlatAppearance.MouseOverBackColor = Pal.ProjBg;
            toggle.Size = new Size(140, 30);
            toggle.Location = new Point(480, y + 22);
            var captured = cfg;
            var capturedState = state;
            var capturedToggle = toggle;
            toggle.Click += (s, e) => ToggleService(captured, capturedState, capturedToggle);
            Controls.Add(toggle);
        }

        static string StateText(ServiceController sc)
        {
            if (sc == null) return null;
            switch (sc.Status)
            {
                case ServiceControllerStatus.Running: return "Running";
                case ServiceControllerStatus.Stopped: return "Stopped";
                case ServiceControllerStatus.StartPending: return "Starting...";
                case ServiceControllerStatus.StopPending: return "Stopping...";
                case ServiceControllerStatus.Paused: return "Paused";
                case ServiceControllerStatus.PausePending: return "Pausing...";
                case ServiceControllerStatus.ContinuePending: return "Resuming...";
                default: return sc.Status.ToString();
            }
        }

        void RefreshStates()
        {
            if (busy) return;
            bool admin = ServiceOps.IsAdmin();
            ApplyRow(Cfg.Ssh, sshState, sshToggle, admin);
            ApplyRow(Cfg.Vnc, vncState, vncToggle, admin);
            adminNote.Text = admin
                ? ""
                : "Service controls need administrator rights. Relaunch the app as administrator to use the toggles.";
            relaunchBtn.Visible = !admin;
            summaryBox.Text = BuildSummary();
        }

        void ApplyRow(ServiceCfg cfg, Label state, Button toggle, bool admin)
        {
            using (var sc = ServiceOps.Find(cfg.ServiceName))
            {
                if (sc == null)
                {
                    Pal.SetText(state, "Not installed on this machine");
                    Pal.SetColor(state, Pal.TextMute);
                    toggle.Text = "Unavailable";
                    toggle.Enabled = false;
                    return;
                }
                string st = StateText(sc);
                Pal.SetText(state, "Status: " + st);
                Pal.SetColor(state, sc.Status == ServiceControllerStatus.Running
                    ? Pal.ColDone : Pal.TextDim);
                bool running = sc.Status == ServiceControllerStatus.Running;
                bool stopped = sc.Status == ServiceControllerStatus.Stopped;
                toggle.Text = running ? "Stop service" : "Start service";
                toggle.Enabled = admin && (running || stopped);
            }
        }

        void ToggleService(ServiceCfg cfg, Label state, Button toggle)
        {
            if (busy) return;
            if (!ServiceOps.IsAdmin())
            {
                MessageBox.Show(this,
                    "Starting or stopping a service needs administrator rights. " +
                    "Use \"Relaunch as administrator\" first.",
                    "Orchestrator access", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            busy = true;
            Cursor = Cursors.WaitCursor;
            try
            {
                using (var sc = ServiceOps.Find(cfg.ServiceName))
                {
                    if (sc == null) return;
                    if (sc.Status == ServiceControllerStatus.Running)
                    {
                        sc.Stop();
                        sc.WaitForStatus(ServiceControllerStatus.Stopped,
                                         TimeSpan.FromSeconds(20));
                    }
                    else if (sc.Status == ServiceControllerStatus.Stopped)
                    {
                        sc.Start();
                        sc.WaitForStatus(ServiceControllerStatus.Running,
                                         TimeSpan.FromSeconds(20));
                    }
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "Could not change the " + cfg.ServiceName +
                    " service: " + ex.Message, "Orchestrator access",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                busy = false;
                Cursor = Cursors.Default;
                RefreshStates();
            }
        }

        void RelaunchElevated()
        {
            try
            {
                var psi = new ProcessStartInfo(Application.ExecutablePath);
                psi.Verb = "runas";
                psi.UseShellExecute = true;
                Process.Start(psi);
                Application.Exit();
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "Could not relaunch as administrator: " + ex.Message,
                    "Orchestrator access", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        string BuildSummary()
        {
            var addrs = ServiceOps.LocalAddresses();
            string first = addrs.Count > 0 ? addrs[0] : "<this machine's address>";
            var sb = new System.Text.StringBuilder();
            sb.AppendLine("Computer: " + Environment.MachineName +
                          "   User: " + Environment.UserName);
            sb.AppendLine("Addresses: " + (addrs.Count > 0
                ? string.Join(", ", addrs.ToArray()) : "(none found)"));
            AppendServiceLine(sb, Cfg.Ssh, "ssh " + Environment.UserName + "@" + first +
                (Cfg.Ssh.Port == 22 ? "" : " -p " + Cfg.Ssh.Port));
            AppendServiceLine(sb, Cfg.Vnc, "VNC viewer to " + first + ":" + Cfg.Vnc.Port);
            return sb.ToString();
        }

        void AppendServiceLine(System.Text.StringBuilder sb, ServiceCfg cfg, string connect)
        {
            using (var sc = ServiceOps.Find(cfg.ServiceName))
            {
                if (sc == null)
                {
                    sb.AppendLine(cfg.Label + " (" + cfg.ServiceName + "): not installed");
                    return;
                }
                sb.AppendLine(cfg.Label + " (" + cfg.ServiceName + "): " +
                    StateText(sc) + ", port " + cfg.Port);
                if (sc.Status == ServiceControllerStatus.Running)
                    sb.AppendLine("  Connect: " + connect);
            }
        }
    }
}
