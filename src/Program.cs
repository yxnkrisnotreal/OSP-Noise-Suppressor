using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Windows.Forms;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

static class Program
{
    [System.Runtime.InteropServices.DllImport("kernel32.dll")] static extern bool SetDefaultDllDirectories(uint flags);

    [STAThread]
    static void Main(string[] args)
    {
        SetDefaultDllDirectories(0x800 | 0x200);   // native DLLs only from System32 and the app folder, never the current directory or PATH
        string dir = AppDomain.CurrentDomain.BaseDirectory, model = Path.Combine(dir, "nsnet2-20ms-48k-baseline.onnx");
        if (!File.Exists(model)) model = Path.Combine(dir, "nsnet2-20ms-baseline.onnx");   // 16 kHz fallback
        // --selftest [cpu|gpu] [model file name]: offline check, writes selftest.txt
        if (args.Length > 0 && args[0] == "--selftest")
        {
            if (args.Length > 2) model = Path.Combine(dir, args[2]);
            Environment.ExitCode = SelfTest(model, !(args.Length > 1 && args[1] == "cpu")); return;
        }
        Application.EnableVisualStyles();
        Application.Run(new MainForm(model));
    }

    // Offline end-to-end check: GPU model + DSP on synthetic "speech + white noise". Writes selftest.txt.
    static string Mem()
    {
        var p = Process.GetCurrentProcess();
        return string.Format("working set {0} MB, private {1} MB, managed heap {2} MB", p.WorkingSet64 >> 20, p.PrivateMemorySize64 >> 20, GC.GetTotalMemory(true) >> 20);
    }

    static int SelfTest(string model, bool gpu)
    {
        string log = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "selftest.txt");
        try
        {
            string m0 = Mem();
            var d = new Denoiser(model, gpu); d.MinGain = 0.03f; string m1 = Mem();
            int sr = d.Rate, N = sr * 6; var rnd = new Random(1);
            float[] noise = new float[N], speech = new float[N], inp = new float[N];
            for (int i = 0; i < N; i++)
            {
                noise[i] = (float)((rnd.NextDouble() * 2 - 1) * 0.1);
                double t = (double)i / sr, env = Math.Max(0, Math.Sin(2 * Math.PI * 3 * t));
                double f0 = 130 + 20 * Math.Sin(2 * Math.PI * 0.7 * t), s = 0;
                for (int h = 1; h <= 25; h++) s += Math.Sin(2 * Math.PI * f0 * h * t) / h;
                speech[i] = (i >= 2 * sr && i < 4 * sr) ? (float)(0.25 * env * s) : 0f;
                inp[i] = noise[i] + speech[i];
            }
            var outp = new List<float>(); var buf = new float[sr / 10]; var tmp = new float[sr];
            double sum = 0, max = 0; int cnt = 0;
            for (int p = 0; p < N; p += sr / 10)
            {
                int n = Math.Min(sr / 10, N - p); Array.Copy(inp, p, buf, 0, n); d.Push(buf, n);
                int g = d.Drain(tmp); for (int i = 0; i < g; i++) outp.Add(tmp[i]);
                if (d.LastMs > 0) { sum += d.LastMs; cnt++; max = Math.Max(max, d.LastMs); }
            }
            string m2 = Mem();
            int delay = d.Delay; // out[i + delay] ~ in[i]
            Func<IList<float>, int, int, double> rms = (x, a, b) => { double s = 0; for (int i = a; i < b; i++) s += x[i] * x[i]; return Math.Sqrt(s / (b - a)); };
            // noise-only region 0.5..2 s vs. same region of output
            double nIn = rms(inp, sr / 2, 2 * sr), nOut = rms(outp, sr / 2 + delay, 2 * sr + delay);
            double sIn = rms(inp, 2 * sr, 4 * sr), sOut = rms(outp, 2 * sr + delay, 4 * sr + delay);
            double nRed = 20 * Math.Log10(nOut / nIn);
            File.WriteAllText(log, string.Format(
                "device: {0}\nnoise-only change: {1:F1} dB (more negative = better)\nspeech+noise change: {2:F1} dB\ninference avg {3:F2} ms, max {4:F2} ms per 10 ms hop ({5} hops)\n{6}\n",
                d.DeviceInfo, nRed, 20 * Math.Log10(sOut / sIn), sum / cnt, max, cnt, nRed < -10 ? "PASS" : "FAIL: noise not suppressed"));
            File.AppendAllText(log, "memory at start:      " + m0 + "\nmemory after model:   " + m1 + "\nmemory after 6 s run: " + m2 + "\n");
            // click gate: speech-like tone + a click burst; the click must drop a lot, the speech must not
            var gate = new ClickGate(sr); var cs = new float[sr * 3]; int at = sr + sr / 2;
            for (int i = 0; i < cs.Length; i++) { double t = (double)i / sr, s2 = 0; for (int h = 1; h <= 12; h++) s2 += Math.Sin(2 * Math.PI * 140 * h * t) / h; cs[i] = (float)(0.15 * s2 + (rnd.NextDouble() - 0.5) * 0.004); }
            for (int i = 0; i < sr / 200; i++) cs[at + i] += (float)((rnd.NextDouble() * 2 - 1) * 0.8 * Math.Exp(-i * 8.0 / (sr / 200)));
            var co = (float[])cs.Clone(); gate.Process(co, co.Length);
            int la = sr * 2 / 1000; double pkIn = 0, pkOut = 0;
            for (int i = at; i < at + sr / 100; i++) { pkIn = Math.Max(pkIn, Math.Abs(cs[i])); pkOut = Math.Max(pkOut, Math.Abs(co[i + la])); }
            double clickDb = 20 * Math.Log10(pkOut / pkIn), voiceDb = 20 * Math.Log10(rms(co, sr / 2 + la, sr + la) / rms(cs, sr / 2, sr));
            bool gateOk = clickDb < -20 && voiceDb > -1;
            File.AppendAllText(log, string.Format("click gate: click {0:F1} dB, voice {1:F1} dB {2}\n", clickDb, voiceDb, gateOk ? "PASS" : "FAIL"));
            // keyboard mode: a softer, longer, lower thud on top of a voice-like tone
            var kg = new ClickGate(sr) { Keyboard = true }; var ks = new float[sr * 3]; double lp = 0;
            for (int i = 0; i < ks.Length; i++) { double t = (double)i / sr, s3 = 0; for (int h = 1; h <= 12; h++) s3 += Math.Sin(2 * Math.PI * 140 * h * t) / h; ks[i] = (float)(0.15 * s3 + (rnd.NextDouble() - 0.5) * 0.004); }
            for (int i = 0; i < sr * 30 / 1000; i++) { lp = 0.6 * lp + (rnd.NextDouble() * 2 - 1); ks[at + i] += (float)(0.12 * lp * Math.Exp(-i / (sr * 0.012))); }
            var ko = (float[])ks.Clone(); kg.Process(ko, ko.Length);
            double kpIn = 0, kpOut = 0; for (int i = at; i < at + sr / 100; i++) { kpIn = Math.Max(kpIn, Math.Abs(ks[i])); kpOut = Math.Max(kpOut, Math.Abs(ko[i + la])); }
            double keyDb = 20 * Math.Log10(kpOut / kpIn), keyVoiceDb = 20 * Math.Log10(rms(ko, sr / 2 + la, sr + la) / rms(ks, sr / 2, sr));
            bool keysOk = keyDb < -12 && keyVoiceDb > -1;
            File.AppendAllText(log, string.Format("keyboard gate: thud {0:F1} dB, voice {1:F1} dB {2}\n", keyDb, keyVoiceDb, keysOk ? "PASS" : "FAIL"));
            return nRed < -10 && gateOk && keysOk ? 0 : 1;
        }
        catch (Exception e) { File.WriteAllText(log, "ERROR: " + e); return 2; }
    }
}

static class Theme
{   // carbon + one red accent
    public static readonly Color Bg = Color.FromArgb(14, 15, 17), Panel = Color.FromArgb(24, 25, 28), Line = Color.FromArgb(43, 45, 50),
        Text = Color.FromArgb(233, 234, 236), Muted = Color.FromArgb(141, 144, 151), Red = Color.FromArgb(237, 28, 36), RedDim = Color.FromArgb(190, 20, 28);
    public static System.Drawing.Drawing2D.GraphicsPath Round(Rectangle r, int d)
    {
        var p = new System.Drawing.Drawing2D.GraphicsPath(); d = Math.Min(d, Math.Min(r.Width, r.Height));
        p.AddArc(r.X, r.Y, d, d, 180, 90); p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90); p.AddArc(r.X, r.Bottom - d, d, d, 90, 90); p.CloseFigure(); return p;
    }
}

// Thin red-filled slider (TrackBar can't be themed). Same Minimum/Maximum/Value/ValueChanged surface as TrackBar.
class Slider : Control
{
    public int Minimum = 0, Maximum = 100; int val; public event EventHandler ValueChanged;
    public int Value { get { return val; } set { value = Math.Max(Minimum, Math.Min(Maximum, value)); if (value == val) return; val = value; Invalidate(); if (ValueChanged != null) ValueChanged(this, EventArgs.Empty); } }
    public Slider() { SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.Selectable | ControlStyles.AllPaintingInWmPaint, true); TabStop = true; Cursor = Cursors.Hand; }
    void Set(int x) { Value = Minimum + (int)Math.Round((double)(x - 8) / (Width - 16) * (Maximum - Minimum)); }
    protected override void OnMouseDown(MouseEventArgs e) { Focus(); Set(e.X); }
    protected override void OnMouseMove(MouseEventArgs e) { if (e.Button == MouseButtons.Left) Set(e.X); }
    protected override bool IsInputKey(Keys k) { return k == Keys.Left || k == Keys.Right || base.IsInputKey(k); }
    protected override void OnKeyDown(KeyEventArgs e) { if (e.KeyCode == Keys.Left) Value--; else if (e.KeyCode == Keys.Right) Value++; }
    protected override void OnGotFocus(EventArgs e) { Invalidate(); }
    protected override void OnLostFocus(EventArgs e) { Invalidate(); }
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics; g.Clear(Theme.Bg); g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        int x = 8 + (int)((double)(val - Minimum) / (Maximum - Minimum) * (Width - 16)), cy = Height / 2;
        using (var b = new SolidBrush(Theme.Line)) g.FillPath(b, Theme.Round(new Rectangle(0, cy - 3, Width, 6), 6));
        using (var b = new SolidBrush(Theme.Red)) g.FillPath(b, Theme.Round(new Rectangle(0, cy - 3, x, 6), 6));
        using (var b = new SolidBrush(Theme.Text)) g.FillEllipse(b, x - 9, cy - 9, 18, 18);
        if (Focused) using (var p = new Pen(Theme.Red, 2)) g.DrawEllipse(p, x - 11, cy - 11, 22, 22);
    }
}

// Segmented level meter, 0..100.
class Meter : Control
{
    int val; public int Value { get { return val; } set { if (value != val) { val = value; Invalidate(); } } }
    public Meter() { SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint, true); }
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics; g.Clear(Theme.Bg); g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        using (var b = new SolidBrush(Theme.Panel)) g.FillPath(b, Theme.Round(new Rectangle(0, 0, Width, Height), Height));
        if (val > 0) using (var b = new SolidBrush(Theme.Red)) g.FillPath(b, Theme.Round(new Rectangle(0, 0, Math.Max(Height, Width * val / 100), Height), Height));
    }
}

// Rounded red button; outlined while running.
class CutButton : Button
{
    bool hot;
    public CutButton() { SetStyle(ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true); FlatStyle = FlatStyle.Flat; Cursor = Cursors.Hand; Font = new Font("Segoe UI Semibold", 11f); }
    protected override void OnMouseEnter(EventArgs e) { hot = true; Invalidate(); }
    protected override void OnMouseLeave(EventArgs e) { hot = false; Invalidate(); }
    protected override void OnTextChanged(EventArgs e) { Invalidate(); }
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics; g.Clear(Theme.Bg); g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        bool outline = Text == "Stop";
        var path = Theme.Round(new Rectangle(1, 1, Width - 3, Height - 3), 16);
        using (var b = new SolidBrush(outline ? Theme.Panel : (hot ? Theme.RedDim : Theme.Red))) g.FillPath(b, path);
        if (outline) using (var p = new Pen(Theme.Red, 2)) g.DrawPath(p, path);
        if (Focused) using (var p = new Pen(Theme.Text) { DashStyle = System.Drawing.Drawing2D.DashStyle.Dot }) g.DrawRectangle(p, 3, 3, Width - 7, Height - 7);
        TextRenderer.DrawText(g, Text, Font, ClientRectangle, Theme.Text, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
    }
}

// Rounded dropdown (the stock ComboBox can't be themed). Items/SelectedIndex mirror ComboBox.
class Dropdown : Control
{
    class Dark : ProfessionalColorTable
    {
        public override Color ToolStripDropDownBackground { get { return Theme.Panel; } }
        public override Color ImageMarginGradientBegin { get { return Theme.Panel; } }
        public override Color ImageMarginGradientMiddle { get { return Theme.Panel; } }
        public override Color ImageMarginGradientEnd { get { return Theme.Panel; } }
        public override Color MenuBorder { get { return Theme.Line; } }
        public override Color MenuItemBorder { get { return Theme.Line; } }
        public override Color MenuItemSelected { get { return Theme.Line; } }
        public override Color MenuItemSelectedGradientBegin { get { return Theme.Line; } }
        public override Color MenuItemSelectedGradientEnd { get { return Theme.Line; } }
    }
    public readonly List<string> Items = new List<string>();
    int sel = -1; bool hot;
    public int SelectedIndex { get { return sel; } set { sel = value; Invalidate(); } }
    public Dropdown() { SetStyle(ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.Selectable | ControlStyles.AllPaintingInWmPaint, true); TabStop = true; Cursor = Cursors.Hand; }
    protected override void OnMouseEnter(EventArgs e) { hot = true; Invalidate(); }
    protected override void OnMouseLeave(EventArgs e) { hot = false; Invalidate(); }
    protected override void OnEnabledChanged(EventArgs e) { Invalidate(); }
    protected override void OnGotFocus(EventArgs e) { Invalidate(); }
    protected override void OnLostFocus(EventArgs e) { Invalidate(); }
    protected override void OnMouseDown(MouseEventArgs e) { Focus(); Open(); }
    protected override bool IsInputKey(Keys k) { return k == Keys.Down || k == Keys.Up || base.IsInputKey(k); }
    protected override void OnKeyDown(KeyEventArgs e) { if (e.KeyCode == Keys.Enter || e.KeyCode == Keys.Space || e.KeyCode == Keys.Down) Open(); }

    void Open()
    {
        if (!Enabled || Items.Count == 0) return;
        var m = new ContextMenuStrip { Renderer = new ToolStripProfessionalRenderer(new Dark()) { RoundedEdges = false }, BackColor = Theme.Panel, ShowImageMargin = false, Font = Font, MinimumSize = new Size(Width, 0) };
        for (int i = 0; i < Items.Count; i++)
        {
            int idx = i; var it = new ToolStripMenuItem(Items[i]) { ForeColor = i == sel ? Theme.Red : Theme.Text, BackColor = Theme.Panel, Padding = new Padding(4, 5, 4, 5) };
            it.Click += delegate { SelectedIndex = idx; };
            m.Items.Add(it);
        }
        m.Show(this, new Point(0, Height + 4));
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics; g.Clear(Theme.Bg); g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        var r = new Rectangle(0, 0, Width - 1, Height - 1);
        using (var b = new SolidBrush(hot && Enabled ? Color.FromArgb(31, 32, 36) : Theme.Panel)) g.FillPath(b, Theme.Round(r, 14));
        using (var p = new Pen(Focused ? Theme.Red : Theme.Line, Focused ? 2 : 1)) g.DrawPath(p, Theme.Round(r, 14));
        Color fg = Enabled ? Theme.Text : Theme.Muted;
        TextRenderer.DrawText(g, sel >= 0 && sel < Items.Count ? Items[sel] : "No device found", Font, new Rectangle(14, 0, Width - 44, Height), fg, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        using (var p = new Pen(Enabled ? Theme.Muted : Theme.Line, 2)) { int cx = Width - 22, cy = Height / 2; g.DrawLines(p, new[] { new Point(cx - 4, cy - 2), new Point(cx, cy + 2), new Point(cx + 4, cy - 2) }); }
    }
}

// Small outlined pill button; filled while On.
class GhostButton : Button
{
    public bool On; bool hot;
    public GhostButton() { SetStyle(ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true); FlatStyle = FlatStyle.Flat; Cursor = Cursors.Hand; }
    protected override void OnMouseEnter(EventArgs e) { hot = true; Invalidate(); }
    protected override void OnMouseLeave(EventArgs e) { hot = false; Invalidate(); }
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics; g.Clear(Theme.Bg); g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        var path = Theme.Round(new Rectangle(0, 0, Width - 1, Height - 1), Height);
        if (On || hot) using (var b = new SolidBrush(On ? Theme.Line : Color.FromArgb(31, 32, 36))) g.FillPath(b, path);
        using (var p = new Pen(Focused ? Theme.Red : Theme.Line, Focused ? 2 : 1)) g.DrawPath(p, path);
        TextRenderer.DrawText(g, Text, Font, ClientRectangle, On ? Theme.Text : Theme.Muted, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
    }
}

// Pill switch with a label, drop-in for CheckBox (same Checked/Text/Enabled).
class Toggle : CheckBox
{
    public Toggle() { SetStyle(ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint, true); Cursor = Cursors.Hand; }
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics; g.Clear(Theme.Bg); g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        int cy = Height / 2; Color on = Enabled ? Theme.Red : Theme.Line;
        using (var b = new SolidBrush(Checked ? on : Theme.Line)) g.FillPath(b, Theme.Round(new Rectangle(0, cy - 10, 38, 20), 20));
        using (var b = new SolidBrush(Enabled ? Theme.Text : Theme.Muted)) g.FillEllipse(b, Checked ? 20 : 3, cy - 7, 14, 14);
        TextRenderer.DrawText(g, Text, Font, new Rectangle(48, 0, Width - 48, Height), Enabled ? Theme.Text : Theme.Muted, TextFormatFlags.Left | TextFormatFlags.VerticalCenter);
        if (Focused) using (var p = new Pen(Theme.Red)) g.DrawPath(p, Theme.Round(new Rectangle(0, cy - 10, 38, 20), 20));
    }
}

class MainForm : Form
{
    [System.Runtime.InteropServices.DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int v, int size);
    readonly string modelPath;
    Dropdown cmbIn = new Dropdown(), cmbOut = new Dropdown();
    Slider trkDb = new Slider();
    Toggle chkBypass = new Toggle(), chkCpu = new Toggle(), chkClick = new Toggle(), chkKeys = new Toggle();
    ClickGate gate;
    CutButton btn = new CutButton();
    Meter barIn = new Meter(), barOut = new Meter();
    Label lblStatus = new Label(), lblDb = new Label(), lblRes = new Label(); GhostButton lnkRes = new GhostButton();
    Dictionary<string, PerformanceCounter> gpuCounters = new Dictionary<string, PerformanceCounter>();
    TimeSpan cpuPrev; DateTime tPrev = DateTime.UtcNow; int resTick;
    List<MMDevice> ins = new List<MMDevice>(), outs = new List<MMDevice>();
    WasapiCapture cap; WasapiOut render; BufferedWaveProvider capBuf, renBuf;
    Denoiser den; Thread worker; volatile bool run;
    volatile float lvlIn, lvlOut; volatile string err;
    System.Windows.Forms.Timer ui = new System.Windows.Forms.Timer();

    Label Cap(string text, int x, int y, int w, ContentAlignment a)
    {
        var l = new Label { Text = text, ForeColor = Theme.Muted, BackColor = Theme.Bg, AutoSize = false, TextAlign = a };
        l.SetBounds(x, y, w, 18); Controls.Add(l); return l;
    }

    void Style(Dropdown c, int y) { c.SetBounds(24, y, 412, 36); Controls.Add(c); }

    void Style(Toggle c, string text, int x, int y)
    {
        c.Text = text; c.SetBounds(x, y, 206, 26); Controls.Add(c);
    }

    public MainForm(string modelPath)
    {
        this.modelPath = modelPath;
        Text = "OSP Noise Suppressor"; ClientSize = new Size(460, 524); FormBorderStyle = FormBorderStyle.FixedSingle; MaximizeBox = false;
        Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);   // the logo embedded in the exe
        BackColor = Theme.Bg; ForeColor = Theme.Text; Font = new Font("Segoe UI", 9f); DoubleBuffered = true;
        var title = new Label { Text = "OSP Noise Suppressor", Font = new Font("Segoe UI Semibold", 17f), ForeColor = Theme.Text, BackColor = Theme.Bg, AutoSize = false };
        title.SetBounds(24, 22, 280, 34); Controls.Add(title);
        lblStatus.SetBounds(24, 58, 412, 18); lblStatus.ForeColor = Theme.Muted; lblStatus.BackColor = Theme.Bg; Controls.Add(lblStatus);
        lnkRes.Text = "Resources"; lnkRes.SetBounds(316, 28, 96, 28);
        lnkRes.Click += delegate { lblRes.Visible = !lblRes.Visible; lnkRes.On = lblRes.Visible; lnkRes.Invalidate(); if (lblRes.Visible) Resources(); };
        Controls.Add(lnkRes);
        lblRes.SetBounds(24, 76, 412, 18); lblRes.ForeColor = Theme.Text; lblRes.BackColor = Theme.Bg; lblRes.Visible = false; Controls.Add(lblRes);
        Cap("Microphone", 24, 98, 412, ContentAlignment.MiddleLeft); Style(cmbIn, 118);
        Cap("Send cleaned audio to (the virtual cable input)", 24, 168, 412, ContentAlignment.MiddleLeft); Style(cmbOut, 188);
        Cap("Noise reduction", 24, 244, 200, ContentAlignment.MiddleLeft);
        lblDb.SetBounds(336, 244, 100, 18); lblDb.TextAlign = ContentAlignment.MiddleRight; lblDb.ForeColor = Theme.Red; lblDb.BackColor = Theme.Bg; lblDb.Font = new Font("Segoe UI Semibold", 9f); Controls.Add(lblDb);
        trkDb.SetBounds(24, 266, 412, 28); trkDb.Minimum = 6; trkDb.Maximum = 60; trkDb.Value = 30;
        trkDb.ValueChanged += delegate { ApplyDb(); }; Controls.Add(trkDb);
        Cap("In", 24, 308, 34, ContentAlignment.MiddleLeft); barIn.SetBounds(64, 315, 372, 6); Controls.Add(barIn);
        Cap("Out", 24, 334, 34, ContentAlignment.MiddleLeft); barOut.SetBounds(64, 341, 372, 6); Controls.Add(barOut);
        Style(chkClick, "Mute mouse clicks", 24, 378); chkClick.Checked = true; Style(chkBypass, "Bypass (hear the raw mic)", 236, 378); Style(chkCpu, "Use CPU instead of GPU", 24, 410); Style(chkKeys, "Mute keyboard clicks", 236, 410);
        btn.Text = "Start"; btn.SetBounds(24, 452, 412, 48); btn.Click += delegate { if (run) Stop(); else Start(); }; Controls.Add(btn);
        FillDevices(); ApplyDb();
        bool cable = false;
        foreach (var o in outs) if (o.FriendlyName.IndexOf("Cable Input", StringComparison.OrdinalIgnoreCase) >= 0) cable = true;
        if (!cable)
        {
            lblStatus.Text = "No virtual cable found. Click to get VB-Cable (free), install it, restart this app.";
            lblStatus.Cursor = Cursors.Hand; lblStatus.ForeColor = Theme.Red;
            lblStatus.Click += delegate { if (lblStatus.Text.StartsWith("No virtual cable")) Process.Start("https://vb-audio.com/Cable/"); };
        }
        ui.Interval = 80; ui.Tick += delegate { Tick(); }; ui.Start();
        FormClosing += delegate { Stop(); };
        Shown += delegate { ActiveControl = null; };   // no focus ring until the keyboard is used
    }

    protected override void OnHandleCreated(EventArgs e)
    {   // dark title bar (Win 10 20H1+/11); ignored where unsupported
        base.OnHandleCreated(e);
        int on = 1, col = 0x110F0E; DwmSetWindowAttribute(Handle, 20, ref on, 4); DwmSetWindowAttribute(Handle, 35, ref col, 4);
    }

    protected override void OnPaint(PaintEventArgs e)
    {   // status dot: red while running
        base.OnPaint(e); e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        using (var b = new SolidBrush(run ? Theme.Red : Theme.Line)) e.Graphics.FillEllipse(b, 424, 36, 12, 12);
    }

    static bool IsVirtual(string n)
    {
        foreach (string k in new[] { "Cable", "Voicemeeter", "Virtual", "Steam" }) if (n.IndexOf(k, StringComparison.OrdinalIgnoreCase) >= 0) return true;
        return false;
    }

    void FillDevices()
    {
        var en = new MMDeviceEnumerator();
        foreach (var d in en.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active)) { ins.Add(d); cmbIn.Items.Add(d.FriendlyName); }
        foreach (var d in en.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active)) { outs.Add(d); cmbOut.Items.Add(d.FriendlyName); }
        int si = 0, so = 0;
        try { string n = en.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications).FriendlyName; si = Math.Max(0, cmbIn.Items.IndexOf(n)); } catch { }
        try { string n = en.GetDefaultAudioEndpoint(DataFlow.Render, Role.Console).FriendlyName; so = Math.Max(0, cmbOut.Items.IndexOf(n)); } catch { }
        // our own driver first, VB-Cable as a fallback
        for (int i = 0; i < outs.Count; i++) if (outs[i].FriendlyName.IndexOf("CABLE Input", StringComparison.OrdinalIgnoreCase) >= 0) so = i;
        for (int i = 0; i < outs.Count; i++) if (outs[i].FriendlyName.IndexOf("Noise Suppressor Cable Input", StringComparison.OrdinalIgnoreCase) >= 0) so = i;
        // default to a real mic: virtual devices (cables, Voicemeeter...) would loop the output back into itself
        if (ins.Count > si && IsVirtual(ins[si].FriendlyName))
            for (int i = 0; i < ins.Count; i++) if (!IsVirtual(ins[i].FriendlyName)) { si = i; break; }
        if (cmbIn.Items.Count > 0) cmbIn.SelectedIndex = si;
        if (cmbOut.Items.Count > 0) cmbOut.SelectedIndex = so;
    }

    void ApplyDb()
    {
        lblDb.Text = trkDb.Value + " dB";
        if (den != null) den.MinGain = (float)Math.Pow(10, -trkDb.Value / 20.0);
    }

    void Start()
    {
        if (cmbIn.SelectedIndex < 0 || cmbOut.SelectedIndex < 0) { lblStatus.Text = "No audio devices found."; return; }
        try
        {
            den = new Denoiser(modelPath, !chkCpu.Checked); gate = new ClickGate(den.Rate); ApplyDb();
            cap = new WasapiCapture(ins[cmbIn.SelectedIndex], true, 20);
            capBuf = new BufferedWaveProvider(cap.WaveFormat) { DiscardOnBufferOverflow = true, ReadFully = false, BufferDuration = TimeSpan.FromSeconds(1) };
            cap.DataAvailable += delegate(object s, WaveInEventArgs e) { capBuf.AddSamples(e.Buffer, 0, e.BytesRecorded); };
            renBuf = new BufferedWaveProvider(WaveFormat.CreateIeeeFloatWaveFormat(den.Rate, 1)) { DiscardOnBufferOverflow = true, BufferDuration = TimeSpan.FromMilliseconds(300) };
            var dev = outs[cmbOut.SelectedIndex];
            int rate = dev.AudioClient.MixFormat.SampleRate, ch = dev.AudioClient.MixFormat.Channels;
            ISampleProvider o = new WdlResamplingSampleProvider(renBuf.ToSampleProvider(), rate);
            if (ch == 2) o = new MonoToStereoSampleProvider(o);
            render = new WasapiOut(dev, AudioClientShareMode.Shared, true, 30);
            render.Init(new SampleToWaveProvider(o));
            err = null; run = true;
            worker = new Thread(Work) { IsBackground = true, Priority = ThreadPriority.AboveNormal };
            worker.Start(); cap.StartRecording(); render.Play();
            btn.Text = "Stop"; cmbIn.Enabled = cmbOut.Enabled = chkCpu.Enabled = false;
        }
        catch (Exception e) { Stop(); lblStatus.ForeColor = Theme.Red; lblStatus.Text = "Start failed: " + e.Message; }
    }

    void Stop()
    {
        run = false;
        if (worker != null) { worker.Join(1000); worker = null; }
        try { if (cap != null) cap.StopRecording(); } catch { }
        try { if (render != null) render.Stop(); } catch { }
        if (cap != null) cap.Dispose(); if (render != null) render.Dispose(); cap = null; render = null;
        btn.Text = "Start"; cmbIn.Enabled = cmbOut.Enabled = chkCpu.Enabled = true;
        lvlIn = lvlOut = 0;
    }

    void Work()
    {
        try
        {
            ISampleProvider src = capBuf.ToSampleProvider();
            if (cap.WaveFormat.Channels == 2) src = new StereoToMonoSampleProvider(src);
            else if (cap.WaveFormat.Channels > 2) throw new Exception("Microphone has more than 2 channels.");
            src = new WdlResamplingSampleProvider(src, den.Rate);
            float[] buf = new float[1600], gbuf = new float[1600], outb = new float[3200]; byte[] bytes = new byte[3200 * 4];
            while (run)
            {
                int n = src.Read(buf, 0, buf.Length);
                if (n == 0) { Thread.Sleep(3); continue; }
                gate.On = chkClick.Checked || chkKeys.Checked; gate.Keyboard = chkKeys.Checked; Array.Copy(buf, gbuf, n); gate.Process(gbuf, n);   // bypass still hears the raw mic
                den.Push(gbuf, n);
                int m = den.Drain(outb);
                float[] send = chkBypass.Checked ? buf : outb; int cnt = chkBypass.Checked ? n : m;
                if (chkBypass.Checked) { float[] tmp = new float[n]; Array.Copy(buf, tmp, n); send = tmp; }
                Buffer.BlockCopy(send, 0, bytes, 0, cnt * 4);
                renBuf.AddSamples(bytes, 0, cnt * 4);
                lvlIn = Peak(buf, n); lvlOut = Peak(send, cnt);
            }
        }
        catch (Exception e) { err = e.Message; run = false; }
    }

    static float Peak(float[] x, int n) { float p = 0; for (int i = 0; i < n; i++) p = Math.Max(p, Math.Abs(x[i])); return p; }

    // This app's own CPU / GPU / RAM use. GPU = sum of its engines in Windows' "GPU Engine" counters (any adapter).
    void Resources()
    {
        var p = Process.GetCurrentProcess(); var now = DateTime.UtcNow;
        double cpu = (p.TotalProcessorTime - cpuPrev).TotalMilliseconds / Math.Max(1, (now - tPrev).TotalMilliseconds * Environment.ProcessorCount) * 100;
        cpuPrev = p.TotalProcessorTime; tPrev = now;
        float gpu = 0;
        try
        {
            foreach (string n in new PerformanceCounterCategory("GPU Engine").GetInstanceNames())
                if (n.StartsWith("pid_" + p.Id + "_") && !gpuCounters.ContainsKey(n)) gpuCounters[n] = new PerformanceCounter("GPU Engine", "Utilization Percentage", n);
            foreach (string n in new List<string>(gpuCounters.Keys))
                try { gpu += gpuCounters[n].NextValue(); } catch { gpuCounters[n].Dispose(); gpuCounters.Remove(n); }   // engine went away
        }
        catch { }
        lblRes.Text = "This app   CPU " + cpu.ToString("F0") + "%   GPU " + Math.Min(100, gpu).ToString("F0") + "%   RAM " + (p.WorkingSet64 >> 20) + " MB";
    }

    void Tick()
    {
        if (lblRes.Visible && ++resTick % 12 == 0) Resources();
        Invalidate(new Rectangle(420, 30, 20, 20));
        barIn.Value = Meter(lvlIn); barOut.Value = Meter(lvlOut);
        if (err != null) { string e = err; err = null; Stop(); lblStatus.ForeColor = Theme.Red; lblStatus.Text = "Stopped: " + e; return; }
        if (run && den != null) { lblStatus.ForeColor = Theme.Muted; lblStatus.Text = den.DeviceInfo + " · " + den.LastMs.ToString("F1") + " ms / 10 ms audio"; }
        else if (lblStatus.Text == "") lblStatus.Text = "Idle";
    }

    static int Meter(float peak) { return peak < 0.0005f ? 0 : (int)Math.Max(0, Math.Min(100, 100 + 20 * Math.Log10(peak) * 100 / 60)); }
}
