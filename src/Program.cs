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
        if (args.Length == 2 && args[0] == "--plugin" && (args[1] == "on" || args[1] == "off")) { Environment.ExitCode = PluginLink.Edit(args[1] == "on"); return; }   // elevated helper copy
        Application.EnableVisualStyles();
        Application.Run(new MainForm(model, args.Length > 0 && args[0] == "--tray"));   // --tray: start hidden in the tray (the "Start with Windows" entry)
    }

    // Offline end-to-end check: GPU model + DSP on synthetic "speech + white noise". Writes selftest.txt.
    static string Mem()
    {
        using (var p = Process.GetCurrentProcess())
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
            // soak: 72 s more audio through the same denoiser in three parts; memory must stay flat (catches a native leak per hop)
            long[] pm = new long[3];
            for (int r = 0; r < 3; r++)
            {
                for (int rep = 0; rep < 4; rep++) for (int p = 0; p + sr / 10 <= N; p += sr / 10) { Array.Copy(inp, p, buf, 0, sr / 10); d.Push(buf, sr / 10); d.Drain(tmp); }
                GC.Collect(); using (var pr = Process.GetCurrentProcess()) pm[r] = pr.PrivateMemorySize64 >> 20;
            }
            bool soakOk = pm[2] - pm[0] < 30;
            File.AppendAllText(log, string.Format("soak (72 s of audio): private {0} -> {1} -> {2} MB {3}\n", pm[0], pm[1], pm[2], soakOk ? "PASS" : "FAIL: memory keeps growing"));
            // click gate: speech-like tone + a click burst; the click must drop a lot, the speech must not
            var gate = new ClickGate(sr); var cs = new float[sr * 3]; int at = sr + sr / 2;
            for (int i = 0; i < cs.Length; i++) { double t = (double)i / sr, s2 = 0; for (int h = 1; h <= 12; h++) s2 += Math.Sin(2 * Math.PI * 140 * h * t) / h; cs[i] = (float)(0.15 * s2 + (rnd.NextDouble() - 0.5) * 0.004); }
            for (int i = 0; i < sr / 200; i++) cs[at + i] += (float)((rnd.NextDouble() * 2 - 1) * 0.8 * Math.Exp(-i * 8.0 / (sr / 200)));
            var co = (float[])cs.Clone(); gate.Process(co, co.Length);
            int la = sr * 2 / 1000; double pkIn = 0, pkOut = 0;
            for (int i = at; i < at + sr / 100; i++) { pkIn = Math.Max(pkIn, Math.Abs(cs[i])); pkOut = Math.Max(pkOut, Math.Abs(co[i + la])); }
            double clickDb = 20 * Math.Log10(pkOut / pkIn), voiceDb = 20 * Math.Log10(rms(co, sr / 2 + la, sr + la) / rms(cs, sr / 2, sr));
            // the same burst while the denoiser hears speech is a plosive, not a click: it must pass
            var sg = new ClickGate(sr) { Talking = true }; var so = (float[])cs.Clone(); sg.Process(so, so.Length); double pkTalk = 0; for (int i = at; i < at + sr / 100; i++) pkTalk = Math.Max(pkTalk, Math.Abs(so[i + la]));
            double talkDb = 20 * Math.Log10(pkTalk / pkIn);
            bool gateOk = clickDb < -20 && voiceDb > -1 && talkDb > -1;
            File.AppendAllText(log, string.Format("click gate: click {0:F1} dB, voice {1:F1} dB, same burst while talking {2:F1} dB {3}\n", clickDb, voiceDb, talkDb, gateOk ? "PASS" : "FAIL"));
            // learn mode: 8 key thuds of different strength over a quiet floor; learned settings must then catch the quietest one
            var lg = new ClickGate(sr); lg.Learning = true; lg.On = false; var ts = new float[sr * 6]; double lpf = 0; var amps = new double[] { 0.25, 0.08, 0.15, 0.06, 0.2, 0.1, 0.12, 0.07 };
            for (int i = 0; i < ts.Length; i++) ts[i] = (float)((rnd.NextDouble() - 0.5) * 0.004);
            for (int k = 0; k < amps.Length; k++) for (int i = 0; i < sr * 30 / 1000; i++) { lpf = 0.6 * lpf + (rnd.NextDouble() * 2 - 1); ts[sr / 2 + k * (sr * 6 / 10) + i] += (float)(amps[k] * lpf * Math.Exp(-i / (sr * 0.012))); }
            lg.Process((float[])ts.Clone(), ts.Length); bool learnOk; string learnMsg = lg.FinishLearning(out learnOk);
            lg.On = true; lg.Keyboard = true; var tout = (float[])ts.Clone(); lg.Process(tout, tout.Length);
            int quiet = sr / 2 + 3 * (sr * 6 / 10); double qIn = 0, qOut = 0;   // the 0.06 thud
            for (int i = quiet; i < quiet + sr / 100; i++) { qIn = Math.Max(qIn, Math.Abs(ts[i])); qOut = Math.Max(qOut, Math.Abs(tout[i + la])); }
            double learnDb = 20 * Math.Log10(qOut / qIn); bool learnPass = learnOk && learnDb < -12;
            File.AppendAllText(log, string.Format("learn keyboard: {0} -> quietest thud {1:F1} dB {2}\n", learnMsg, learnDb, learnPass ? "PASS" : "FAIL"));
            // learn must refuse a room with no typing (noise only)
            var ng = new ClickGate(sr); ng.Learning = true; ng.On = false; var nz = new float[sr * 8]; for (int i = 0; i < nz.Length; i++) nz[i] = (float)((rnd.NextDouble() - 0.5) * 0.02);
            ng.Process(nz, nz.Length); bool noiseOk; string noiseMsg = ng.FinishLearning(out noiseOk); learnPass = learnPass && !noiseOk;
            File.AppendAllText(log, "learn with no typing: " + noiseMsg + (noiseOk ? " FAIL" : " PASS") + "\n");
            // learn must ignore transients while the denoiser hears speech (plosives and word starts are not key presses)
            var tg = new ClickGate(sr); tg.Learning = true; tg.On = false; tg.Talking = true; tg.Process((float[])ts.Clone(), ts.Length); bool talkOk; string talkMsg = tg.FinishLearning(out talkOk); learnPass = learnPass && !talkOk;
            File.AppendAllText(log, "learn while talking: " + talkMsg + (talkOk ? " FAIL" : " PASS") + "\n");
            // room profile: steady hum + hiss. Profile learned from the hum alone, then judged on hum + a voice-like tone.
            var rd = new Denoiser(model, gpu); rd.MinGain = 0.03f;
            Func<int, bool, float[]> roomSig = (secs, withVoice) =>
            {
                var a = new float[sr * secs]; var r2 = new Random(7);
                for (int i = 0; i < a.Length; i++)
                {
                    double t = (double)i / sr, h2 = 0; for (int h = 1; h <= 8; h++) h2 += 0.03 / h * Math.Sin(2 * Math.PI * 120 * h * t);
                    double v2 = 0; if (withVoice && i >= 2 * sr && i < 4 * sr) { double env2 = Math.Max(0, Math.Sin(2 * Math.PI * 3 * t)); for (int h = 1; h <= 20; h++) v2 += Math.Sin(2 * Math.PI * 150 * h * t) / h; v2 *= 0.25 * env2; }
                    a[i] = (float)(h2 + (r2.NextDouble() - 0.5) * 0.04 + v2);
                }
                return a;
            };
            Func<float[], List<float>> run = sig =>
            {
                var o = new List<float>(); var b2 = new float[sr / 10]; var t2 = new float[sr];
                for (int q = 0; q < sig.Length; q += sr / 10) { int m = Math.Min(sr / 10, sig.Length - q); Array.Copy(sig, q, b2, 0, m); rd.Push(b2, m); int gg = rd.Drain(t2); for (int i = 0; i < gg; i++) o.Add(t2[i]); }
                return o;
            };
            var rsig = roomSig(6, true); int rdl = rd.Delay;
            var o1 = run(rsig); double nb = 20 * Math.Log10(rms(o1, sr / 2 + rdl, 2 * sr + rdl) / rms(rsig, sr / 2, 2 * sr)), vb = 20 * Math.Log10(rms(o1, 2 * sr + rdl, 4 * sr + rdl) / rms(rsig, 2 * sr, 4 * sr));
            rd.Reset(); rd.StartRoomLearning(); run(roomSig(3, false)); bool roomOk; string roomMsg = rd.FinishRoomLearning(out roomOk);
            rd.Reset(); var o2 = run(rsig);
            double na = 20 * Math.Log10(rms(o2, sr / 2 + rdl, 2 * sr + rdl) / rms(rsig, sr / 2, 2 * sr)), va = 20 * Math.Log10(rms(o2, 2 * sr + rdl, 4 * sr + rdl) / rms(rsig, 2 * sr, 4 * sr));
            bool roomPass = roomOk && na <= nb + 0.5 && va >= vb - 1.5;
            File.AppendAllText(log, string.Format("room profile: {0} hum {1:F1} -> {2:F1} dB, voice {3:F1} -> {4:F1} dB {5}", roomMsg, nb, na, vb, va, roomPass ? "PASS" : "FAIL") + Environment.NewLine);
            learnPass = learnPass && roomPass;
            // keyboard mode: a softer, longer, lower thud on top of a voice-like tone
            var kg = new ClickGate(sr) { Keyboard = true }; var ks = new float[sr * 3]; double lp = 0;
            for (int i = 0; i < ks.Length; i++) { double t = (double)i / sr, s3 = 0; for (int h = 1; h <= 12; h++) s3 += Math.Sin(2 * Math.PI * 140 * h * t) / h; ks[i] = (float)(0.15 * s3 + (rnd.NextDouble() - 0.5) * 0.004); }
            for (int i = 0; i < sr * 30 / 1000; i++) { lp = 0.6 * lp + (rnd.NextDouble() * 2 - 1); ks[at + i] += (float)(0.12 * lp * Math.Exp(-i / (sr * 0.012))); }
            var ko = (float[])ks.Clone(); kg.Process(ko, ko.Length);
            double kpIn = 0, kpOut = 0; for (int i = at; i < at + sr / 100; i++) { kpIn = Math.Max(kpIn, Math.Abs(ks[i])); kpOut = Math.Max(kpOut, Math.Abs(ko[i + la])); }
            double keyDb = 20 * Math.Log10(kpOut / kpIn), keyVoiceDb = 20 * Math.Log10(rms(ko, sr / 2 + la, sr + la) / rms(ks, sr / 2, sr));
            bool keysOk = keyDb < -12 && keyVoiceDb > -1;
            File.AppendAllText(log, string.Format("keyboard gate: thud {0:F1} dB, voice {1:F1} dB {2}\n", keyDb, keyVoiceDb, keysOk ? "PASS" : "FAIL"));
            return nRed < -10 && gateOk && keysOk && learnPass && soakOk ? 0 : 1;
        }
        catch (Exception e) { File.WriteAllText(log, "ERROR: " + e); return 2; }
    }
}

static class Theme
{   // near-black surface, raised cards, one red accent, small radii, uppercase section labels
    public static readonly Color Bg = Color.FromArgb(10, 10, 11), Card = Color.FromArgb(21, 21, 23), Panel = Color.FromArgb(31, 31, 34), Line = Color.FromArgb(46, 46, 50),
        Text = Color.FromArgb(240, 240, 240), Muted = Color.FromArgb(150, 150, 156), Red = Color.FromArgb(237, 28, 36), RedDim = Color.FromArgb(196, 18, 26);
    public const int R = 8;   // corner diameter of fields and buttons
    public static readonly Font Caps = new Font("Segoe UI Semibold", 7.5f);
    public static Color Back(Control c) { return c.Parent != null ? c.Parent.BackColor : Bg; }
    public static System.Drawing.Drawing2D.GraphicsPath Round(Rectangle r, int d)
    {
        var p = new System.Drawing.Drawing2D.GraphicsPath(); d = Math.Max(1, Math.Min(d, Math.Min(r.Width, r.Height)));
        p.AddArc(r.X, r.Y, d, d, 180, 90); p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90); p.AddArc(r.X, r.Bottom - d, d, d, 90, 90); p.CloseFigure(); return p;
    }
    // GraphicsPath is a native GDI+ object: build, draw and free it in one place instead of leaving it to the finalizer on every repaint.
    public static void Fill(Graphics g, Brush b, Rectangle r, int d) { using (var p = Round(r, d)) g.FillPath(b, p); }
    public static void Stroke(Graphics g, Pen pen, Rectangle r, int d) { using (var p = Round(r, d)) g.DrawPath(pen, p); }
    // Uppercase text with a little tracking (GDI has no letter-spacing), returns the width drawn.
    public static int Spaced(Graphics g, string s, Font f, int x, int y, Color c, int track)
    {
        int x0 = x;
        foreach (char ch in s.ToUpperInvariant())
        {
            string t = ch.ToString(); TextRenderer.DrawText(g, t, f, new Point(x, y), c, TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
            x += TextRenderer.MeasureText(g, t, f, new Size(100, 100), TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix).Width + track;
        }
        return x - x0;
    }
    public static int SpacedWidth(Graphics g, string s, Font f, int track)
    {
        int w = 0; foreach (char ch in s.ToUpperInvariant()) w += TextRenderer.MeasureText(g, ch.ToString(), f, new Size(100, 100), TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix).Width + track;
        return w;
    }
}

// Raised section with an uppercase title; children are laid out inside it.
class Card : Panel
{
    public string Title = "";
    public Card() { SetStyle(ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.ResizeRedraw, true); BackColor = Theme.Card; }
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics; g.Clear(Theme.Bg); g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        var r = new Rectangle(0, 0, Width - 1, Height - 1);
        using (var b = new SolidBrush(Theme.Card)) Theme.Fill(g, b, r, 12);
        using (var p = new Pen(Theme.Line)) Theme.Stroke(g, p, r, 12);
        using (var b = new SolidBrush(Theme.Red)) g.FillRectangle(b, 16, 15, 3, 9);   // small accent tick before the title
        Theme.Spaced(g, Title, Theme.Caps, 25, 12, Theme.Muted, 1);
    }
}

// Thin red-filled slider (TrackBar can't be themed). Same Minimum/Maximum/Value/ValueChanged surface as TrackBar.
class Slider : Control
{
    public int Minimum = 0, Maximum = 100; int val; bool hot; public event EventHandler ValueChanged;
    public int Value { get { return val; } set { value = Math.Max(Minimum, Math.Min(Maximum, value)); if (value == val) return; val = value; Invalidate(); if (ValueChanged != null) ValueChanged(this, EventArgs.Empty); } }
    public Slider() { SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.Selectable | ControlStyles.AllPaintingInWmPaint, true); TabStop = true; Cursor = Cursors.Hand; }
    void Set(int x) { Value = Minimum + (int)Math.Round((double)(x - 8) / (Width - 16) * (Maximum - Minimum)); }
    protected override void OnMouseDown(MouseEventArgs e) { Focus(); Set(e.X); }
    protected override void OnMouseMove(MouseEventArgs e) { if (e.Button == MouseButtons.Left) Set(e.X); }
    protected override void OnMouseEnter(EventArgs e) { hot = true; Invalidate(); }
    protected override void OnMouseLeave(EventArgs e) { hot = false; Invalidate(); }
    protected override bool IsInputKey(Keys k) { return k == Keys.Left || k == Keys.Right || base.IsInputKey(k); }
    protected override void OnKeyDown(KeyEventArgs e) { if (e.KeyCode == Keys.Left) Value--; else if (e.KeyCode == Keys.Right) Value++; }
    protected override void OnGotFocus(EventArgs e) { Invalidate(); }
    protected override void OnLostFocus(EventArgs e) { Invalidate(); }
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics; g.Clear(Theme.Back(this)); g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        int x = 8 + (int)((double)(val - Minimum) / (Maximum - Minimum) * (Width - 16)), cy = Height / 2;
        using (var b = new SolidBrush(Theme.Line)) Theme.Fill(g, b, new Rectangle(0, cy - 2, Width, 4), 4);
        using (var b = new SolidBrush(Theme.Red)) Theme.Fill(g, b, new Rectangle(0, cy - 2, Math.Max(4, x), 4), 4);
        if (hot || Focused) using (var b = new SolidBrush(Color.FromArgb(60, Theme.Red))) g.FillEllipse(b, x - 12, cy - 12, 24, 24);   // soft halo
        using (var b = new SolidBrush(Theme.Text)) g.FillEllipse(b, x - 7, cy - 7, 14, 14);
        if (Focused) using (var p = new Pen(Theme.Red, 2)) g.DrawEllipse(p, x - 9, cy - 9, 18, 18);
    }
}

// Segmented level meter, 0..100.
class Meter : Control
{
    int val; public int Value { get { return val; } set { if (value != val) { val = value; Invalidate(); } } }
    public Meter() { SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint, true); }
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics; g.Clear(Theme.Back(this));
        const int seg = 6, gap = 2; int n = (Width + gap) / (seg + gap), lit = (int)Math.Round(n * val / 100.0);
        using (var off = new SolidBrush(Theme.Panel)) using (var on = new SolidBrush(Theme.Red)) using (var top = new SolidBrush(Theme.Text))
            for (int i = 0; i < n; i++) g.FillRectangle(i < lit ? (i >= n * 9 / 10 ? top : on) : off, i * (seg + gap), 0, seg, Height);   // the last tenth lights white: close to clipping
    }
}

// Primary action. Filled red for Start, outlined while running ("Stop"). A "(…)" suffix in Text is drawn as a small second line.
class CutButton : Button
{
    bool hot, down;
    static readonly Font Main = new Font("Segoe UI Semibold", 10.5f), Sub = new Font("Segoe UI", 8f);
    public CutButton() { SetStyle(ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true); FlatStyle = FlatStyle.Flat; Cursor = Cursors.Hand; }
    protected override void OnMouseEnter(EventArgs e) { hot = true; Invalidate(); }
    protected override void OnMouseLeave(EventArgs e) { hot = down = false; Invalidate(); }
    protected override void OnMouseDown(MouseEventArgs e) { down = true; Invalidate(); base.OnMouseDown(e); }
    protected override void OnMouseUp(MouseEventArgs e) { down = false; Invalidate(); base.OnMouseUp(e); }
    protected override void OnTextChanged(EventArgs e) { Invalidate(); }
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics; g.Clear(Theme.Back(this)); g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        bool outline = Text == "Stop";
        var path = Theme.Round(new Rectangle(1, 1, Width - 3, Height - 3), Theme.R + 2);
        Color fill = outline ? (hot ? Theme.Panel : Theme.Card) : (down ? Color.FromArgb(160, 14, 20) : hot ? Theme.RedDim : Theme.Red);
        using (var b = new SolidBrush(fill)) g.FillPath(b, path);
        if (outline) using (var p = new Pen(Theme.Red, 1.5f)) g.DrawPath(p, path);
        if (Focused) using (var p = new Pen(Theme.Text) { DashStyle = System.Drawing.Drawing2D.DashStyle.Dot }) g.DrawRectangle(p, 4, 4, Width - 9, Height - 9);
        string main = Text, sub = null; int cut = Text.IndexOf(" (");
        if (cut > 0) { main = Text.Substring(0, cut); sub = Text.Substring(cut + 2).TrimEnd(')'); }
        int mw = Theme.SpacedWidth(g, main, Main, 2), mh = Main.Height, total = mh + (sub != null ? Sub.Height - 2 : 0), y = (Height - total) / 2;
        Theme.Spaced(g, main, Main, (Width - mw) / 2 + 1, y, outline ? Theme.Red : Theme.Text, 2);
        if (sub != null) TextRenderer.DrawText(g, sub, Sub, new Rectangle(0, y + mh - 2, Width, Sub.Height), Color.FromArgb(255, 214, 216), TextFormatFlags.HorizontalCenter | TextFormatFlags.NoPrefix);
        path.Dispose();
    }
}

// Themed dropdown (the stock ComboBox can't be themed). Items/SelectedIndex mirror ComboBox.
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
        m.Closed += delegate { BeginInvoke((MethodInvoker)delegate { m.Dispose(); }); };   // a new menu is built per open: free it once its click has been handled
        m.Show(this, new Point(0, Height + 4));
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics; g.Clear(Theme.Back(this)); g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        var r = new Rectangle(0, 0, Width - 1, Height - 1);
        using (var b = new SolidBrush(!Enabled ? Theme.Card : hot ? Color.FromArgb(38, 38, 42) : Theme.Panel)) Theme.Fill(g, b, r, Theme.R);
        using (var p = new Pen(Focused ? Theme.Red : Theme.Line, Focused ? 2 : 1) { DashStyle = Enabled ? System.Drawing.Drawing2D.DashStyle.Solid : System.Drawing.Drawing2D.DashStyle.Dash }) Theme.Stroke(g, p, r, Theme.R);
        Color fg = Enabled ? Theme.Text : Color.FromArgb(96, 96, 102);
        TextRenderer.DrawText(g, sel >= 0 && sel < Items.Count ? Items[sel] : "No device found", Font, new Rectangle(12, 0, Width - 42, Height), fg, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        using (var p = new Pen(Enabled ? Theme.Muted : Theme.Line, 1.6f)) { int cx = Width - 20, cy = Height / 2; g.DrawLines(p, new[] { new Point(cx - 4, cy - 2), new Point(cx, cy + 2), new Point(cx + 4, cy - 2) }); }
    }
}

// Tray menu drawn in the app's look: dark panel, hairline border and separators, soft rounded hover, red check mark.
class MenuSkin : ToolStripProfessionalRenderer
{
    public MenuSkin() { RoundedEdges = false; }
    protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e) { e.Graphics.Clear(Theme.Panel); }
    protected override void OnRenderImageMargin(ToolStripRenderEventArgs e) { }
    protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e) { using (var p = new Pen(Theme.Line)) e.Graphics.DrawRectangle(p, 0, 0, e.ToolStrip.Width - 1, e.ToolStrip.Height - 1); }
    protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
    {
        if (!e.Item.Selected || !e.Item.Enabled) return;
        var g = e.Graphics; g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        using (var b = new SolidBrush(Theme.Line)) Theme.Fill(g, b, new Rectangle(4, 1, e.Item.Width - 9, e.Item.Height - 3), Theme.R);
    }
    protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
    {
        TextRenderer.DrawText(e.Graphics, e.Text, e.TextFont, e.TextRectangle, e.Item.Enabled ? Theme.Text : Theme.Muted, e.TextFormat);
    }
    protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
    {
        var g = e.Graphics; g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        int cx = e.ImageRectangle.X + e.ImageRectangle.Width / 2, cy = e.Item.Height / 2;
        using (var p = new Pen(e.Item.Enabled ? Theme.Red : Theme.Muted, 1.8f)) g.DrawLines(p, new[] { new Point(cx - 4, cy), new Point(cx - 1, cy + 3), new Point(cx + 5, cy - 4) });
    }
    protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
    {
        using (var p = new Pen(Theme.Line)) e.Graphics.DrawLine(p, 10, e.Item.Height / 2, e.Item.Width - 11, e.Item.Height / 2);
    }
}

// Small outlined button; filled while On.
class GhostButton : Button
{
    public bool On; bool hot;
    public GhostButton() { SetStyle(ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true); FlatStyle = FlatStyle.Flat; Cursor = Cursors.Hand; }
    protected override void OnMouseEnter(EventArgs e) { hot = true; Invalidate(); }
    protected override void OnMouseLeave(EventArgs e) { hot = false; Invalidate(); }
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics; g.Clear(Theme.Back(this)); g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        var path = Theme.Round(new Rectangle(0, 0, Width - 1, Height - 1), Theme.R);
        if (On || hot) using (var b = new SolidBrush(On ? Theme.Line : Theme.Panel)) g.FillPath(b, path);
        using (var p = new Pen(Focused || On ? Theme.Red : Theme.Line, Focused ? 2 : 1)) g.DrawPath(p, path);
        TextRenderer.DrawText(g, Text, Font, ClientRectangle, On || hot ? Theme.Text : Theme.Muted, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
        path.Dispose();
    }
}

// Pill switch with a label, drop-in for CheckBox (same Checked/Text/Enabled).
class Toggle : CheckBox
{
    public Toggle() { SetStyle(ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint, true); Cursor = Cursors.Hand; }
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics; g.Clear(Theme.Back(this)); g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        int cy = Height / 2; var track = new Rectangle(0, cy - 9, 34, 18);
        using (var b = new SolidBrush(!Enabled ? Theme.Panel : Checked ? Theme.Red : Theme.Line)) Theme.Fill(g, b, track, 18);
        using (var b = new SolidBrush(Enabled ? Theme.Text : Color.FromArgb(96, 96, 102))) g.FillEllipse(b, Checked ? 19 : 3, cy - 6, 12, 12);
        TextRenderer.DrawText(g, Text, Font, new Rectangle(44, 0, Width - 44, Height), Enabled ? Theme.Text : Color.FromArgb(110, 110, 116), TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
        if (Focused) using (var p = new Pen(Theme.Text)) Theme.Stroke(g, p, new Rectangle(-1, cy - 10, 36, 20), 20);
    }
}

class MainForm : Form
{
    [System.Runtime.InteropServices.DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int v, int size);
    readonly string modelPath;
    Dropdown cmbIn = new Dropdown(), cmbOut = new Dropdown();
    Slider trkDb = new Slider();
    Toggle chkBypass = new Toggle(), chkCpu = new Toggle(), chkClick = new Toggle(), chkKeys = new Toggle();
    ClickGate gate; GhostButton btnLearn = new GhostButton();
    Toggle chkPlugin = new Toggle(); Label capOut; bool pluginOn; float plugIn, plugOut; float[] pushedProfile, pushedVoice, voiceSaved; DateTime learnAsked;
    Toggle chkRoom = new Toggle(); float[] roomSaved; GhostButton btnForget = new GhostButton(); Toggle chkFree = new Toggle(); DateTime learnBegan;   // room profile: kept on disk, every Learn adds to it
    static string RoomFile { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OSP Noise Suppressor", "room.profile"); } }   // the plugin writes the same file
    static string VoiceFile { get { return Path.Combine(Path.GetDirectoryName(RoomFile), "voice.profile"); } }
    static float[] LoadRoom() { return LoadProfile(RoomFile, float.MaxValue); }
    static float[] LoadVoice() { return LoadProfile(VoiceFile, 1f); }
    static float[] LoadProfile(string file, float max)
    {
        try
        {
            byte[] b = File.ReadAllBytes(file); if (b.Length != 513 * 4) return null;
            var p = new float[513]; Buffer.BlockCopy(b, 0, p, 0, b.Length);
            foreach (float f in p) if (float.IsNaN(f) || float.IsInfinity(f) || f < 0 || f > max) return null;
            return p;
        }
        catch { return null; }
    }
    static void SaveRoom(float[] p) { SaveProfile(RoomFile, p); }
    static void SaveVoice(float[] p) { SaveProfile(VoiceFile, p); }
    static void SaveProfile(string file, float[] p)
    {
        try { Directory.CreateDirectory(Path.GetDirectoryName(file)); var b = new byte[513 * 4]; Buffer.BlockCopy(p, 0, b, 0, b.Length); File.WriteAllBytes(file, b); } catch { }
    }
    void ForgetRoom()
    {
        if (phase != 0) { lblStatus.ForeColor = Theme.Red; lblStatus.Text = "Wait for learning to finish, then reset."; holdStatusUntil = DateTime.UtcNow.AddSeconds(5); return; }
        roomSaved = null; voiceSaved = null; try { File.Delete(RoomFile); File.Delete(VoiceFile); } catch { }
        if (den != null) den.VoiceProfile = null;
        if (den != null) den.RoomProfile = null;
        if (pluginOn) { PluginLink.PushProfile(new float[513]); pushedProfile = null; PluginLink.PushVoice(new float[513]); pushedVoice = null; }   // zeros: the plugin's next Learn starts from nothing
        chkRoom.Checked = false; chkRoom.Enabled = false; btnForget.Enabled = false;
        lblStatus.ForeColor = Theme.Text; lblStatus.Text = "Room profile cleared."; holdStatusUntil = DateTime.UtcNow.AddSeconds(6);
    }
    float learnSens = 6f; int learnMs = 30; int phase; string roomMsg = ""; DateTime learnUntil, holdStatusUntil;
    CutButton btn = new CutButton();
    Meter barIn = new Meter(), barOut = new Meter();
    Label lblStatus = new Label(), lblDb = new Label(), lblRes = new Label(); GhostButton lnkRes = new GhostButton();
    Dictionary<string, PerformanceCounter> gpuCounters = new Dictionary<string, PerformanceCounter>();
    TimeSpan cpuPrev; DateTime tPrev = DateTime.UtcNow; int resTick;
    List<MMDevice> ins = new List<MMDevice>(), outs = new List<MMDevice>();
    WasapiCapture cap; WasapiOut render; BufferedWaveProvider capBuf, renBuf;
    // Everything one run of the audio thread uses, so a worker that is slow to stop (GPU stall) can never touch the next run's objects.
    class RunCtx { public volatile bool Stop; public volatile bool DisposeOnExit; public Denoiser Den; public ClickGate Gate; public BufferedWaveProvider CapBuf, RenBuf; public int Channels; }
    RunCtx ctx;
    Denoiser den; Thread worker; volatile bool run;
    volatile float lvlIn, lvlOut; volatile string err;
    System.Windows.Forms.Timer ui = new System.Windows.Forms.Timer();

    Label Cap(Control parent, string text, int x, int y, int w, ContentAlignment a)
    {
        var l = new Label { Text = text, ForeColor = Theme.Muted, BackColor = parent.BackColor, AutoSize = false, TextAlign = a, UseMnemonic = false };
        l.SetBounds(x, y, w, 18); parent.Controls.Add(l); return l;
    }

    Card Section(string title, int y, int h)
    {
        var c = new Card { Title = title }; c.SetBounds(16, y, 448, h); Controls.Add(c); return c;
    }

    void Style(Control parent, Toggle c, string text, int x, int y, int w)
    {
        c.Text = text; c.BackColor = parent.BackColor; c.SetBounds(x, y, w, 26); parent.Controls.Add(c);
    }

    static readonly Rectangle ChipRect = new Rectangle(372, 20, 92, 26);

    bool startHidden, exiting; Toggle chkTray = new Toggle(), chkStartup = new Toggle(); NotifyIcon tray;
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run", RunName = "OSP Noise Suppressor";
    static string SettingsFile { get { return Path.Combine(Path.GetDirectoryName(RoomFile), "settings.txt"); } }
    static bool StartupOn() { try { using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey)) return k != null && k.GetValue(RunName) != null; } catch { return false; } }
    static void SetStartup(bool on)
    {
        try
        {
            using (var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(RunKey))
            { if (on) k.SetValue(RunName, "\"" + Application.ExecutablePath + "\" --tray"); else k.DeleteValue(RunName, false); }
        }
        catch { }
    }
    static bool LoadCloseToTray() { try { return File.ReadAllText(SettingsFile).Contains("closeToTray=1"); } catch { return false; } }
    static void SaveCloseToTray(bool on) { try { Directory.CreateDirectory(Path.GetDirectoryName(SettingsFile)); File.WriteAllText(SettingsFile, on ? "closeToTray=1\r\n" : "closeToTray=0\r\n"); } catch { } }
    protected override void SetVisibleCore(bool v)
    {   // started with --tray: stay hidden until the tray icon asks for the window
        if (startHidden) { v = false; if (!IsHandleCreated) CreateHandle(); }
        base.SetVisibleCore(v);
    }

    void ShowTrayMenu()
    {   // quick controls: same menu for left and right click
        var m = new ContextMenuStrip { Renderer = new MenuSkin(), BackColor = Theme.Panel, Font = Font, Padding = new Padding(0, 4, 0, 4) }; bool on = run || pluginOn;
        // Windows 11: small rounded corners and a border in the app's line colour (ignored on older Windows)
        m.HandleCreated += delegate { int round = 3, line = Theme.Line.R | Theme.Line.G << 8 | Theme.Line.B << 16; DwmSetWindowAttribute(m.Handle, 33, ref round, 4); DwmSetWindowAttribute(m.Handle, 34, ref line, 4); };
        m.Items.Add("Open window", null, delegate { ShowFromTray(); });
        m.Items.Add(on ? "Stop" : "Start", null, delegate { if (btn.Enabled) btn.PerformClick(); });
        m.Items.Add(new ToolStripSeparator());
        Action<string, Toggle> add = delegate(string t, Toggle c) { var it = new ToolStripMenuItem(t) { Checked = c.Checked, Enabled = c.Enabled }; it.Click += delegate { c.Checked = !c.Checked; }; m.Items.Add(it); };
        add("Mute mouse clicks", chkClick); add("Mute keyboard clicks", chkKeys); add("Bypass (hear the raw mic)", chkBypass); add("Use my room profile", chkRoom);
        m.Items.Add(new ToolStripSeparator());
        m.Items.Add("Noise reduction: " + trkDb.Value + " dB").Enabled = false;
        m.Items.Add("More (+5 dB)", null, delegate { trkDb.Value += 5; });
        m.Items.Add("Less (-5 dB)", null, delegate { trkDb.Value -= 5; });
        m.Items.Add(new ToolStripSeparator());
        m.Items.Add("Exit", null, delegate { exiting = true; Close(); });
        foreach (ToolStripItem it in m.Items) if (it is ToolStripMenuItem) it.Padding = new Padding(0, 3, 0, 3);
        m.Closed += delegate { BeginInvoke((Action)delegate { m.Dispose(); }); };
        tray.ContextMenuStrip = m;
        typeof(NotifyIcon).GetMethod("ShowContextMenu", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).Invoke(tray, null);   // the supported way to pop it up so it also dismisses on an outside click
    }

    public MainForm(string modelPath, bool startHidden)
    {
        this.modelPath = modelPath; this.startHidden = startHidden;
        Text = "OSP Noise Suppressor"; ClientSize = new Size(480, 752); FormBorderStyle = FormBorderStyle.FixedSingle; MaximizeBox = false;
        Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);   // the logo embedded in the exe
        BackColor = Theme.Bg; ForeColor = Theme.Text; Font = new Font("Segoe UI", 9f); DoubleBuffered = true;
        // header: red accent bar (painted), title, Resources button, status chip (painted)
        var title = new Label { Text = "OSP Noise Suppressor", Font = new Font("Segoe UI Semibold", 14f), ForeColor = Theme.Text, BackColor = Theme.Bg, AutoSize = false };
        title.SetBounds(28, 17, 236, 32); Controls.Add(title);
        lnkRes.Text = "Resources"; lnkRes.SetBounds(274, 20, 90, 26);
        lnkRes.Click += delegate { lblRes.Visible = !lblRes.Visible; lnkRes.On = lblRes.Visible; lnkRes.Invalidate(); if (lblRes.Visible) Resources(); };
        Controls.Add(lnkRes);
        lblStatus.SetBounds(16, 56, 448, 18); lblStatus.ForeColor = Theme.Muted; lblStatus.BackColor = Theme.Bg; lblStatus.UseMnemonic = false; Controls.Add(lblStatus);
        lblRes.SetBounds(16, 76, 448, 18); lblRes.ForeColor = Theme.Text; lblRes.BackColor = Theme.Bg; lblRes.Visible = false; Controls.Add(lblRes);

        var dev = Section("Devices", 102, 166);
        Cap(dev, "Microphone", 16, 34, 416, ContentAlignment.MiddleLeft); cmbIn.SetBounds(16, 54, 416, 34); dev.Controls.Add(cmbIn);
        capOut = Cap(dev, "Send cleaned audio to (the virtual cable input)", 16, 98, 416, ContentAlignment.MiddleLeft); cmbOut.SetBounds(16, 118, 416, 34); dev.Controls.Add(cmbOut);

        var sup = Section("Suppression", 280, 150);
        Cap(sup, "Noise reduction", 16, 34, 200, ContentAlignment.MiddleLeft);
        lblDb.SetBounds(316, 30, 116, 24); lblDb.TextAlign = ContentAlignment.MiddleRight; lblDb.ForeColor = Theme.Text; lblDb.BackColor = sup.BackColor; lblDb.Font = new Font("Segoe UI Semibold", 11f); sup.Controls.Add(lblDb);
        trkDb.SetBounds(16, 58, 416, 26); trkDb.Minimum = 6; trkDb.Maximum = 60; trkDb.Value = 30;
        trkDb.ValueChanged += delegate { ApplyDb(); }; sup.Controls.Add(trkDb);
        Cap(sup, "IN", 16, 94, 34, ContentAlignment.MiddleLeft).Font = Theme.Caps; barIn.SetBounds(56, 99, 376, 8); sup.Controls.Add(barIn);
        Cap(sup, "OUT", 16, 116, 34, ContentAlignment.MiddleLeft).Font = Theme.Caps; barOut.SetBounds(56, 121, 376, 8); sup.Controls.Add(barOut);

        var opt = Section("Options", 442, 236);
        Style(opt, chkClick, "Mute mouse clicks", 16, 36, 204); chkClick.Checked = true; Style(opt, chkBypass, "Bypass (hear the raw mic)", 228, 36, 204);
        Style(opt, chkCpu, "Use CPU instead of GPU", 16, 68, 204); Style(opt, chkKeys, "Mute keyboard clicks", 228, 68, 204);
        Style(opt, chkRoom, "Use my room profile", 16, 100, 204); chkRoom.Enabled = false; chkRoom.CheckedChanged += delegate { if (den != null) den.UseRoom = chkRoom.Checked; };
        btnLearn.Text = "Learn my environment"; btnLearn.SetBounds(228, 99, 204, 28); btnLearn.Click += delegate { StartLearning(); }; opt.Controls.Add(btnLearn);
        Style(opt, chkFree, "Learn in one 90 s step (off: 3 short steps)", 16, 168, 416); chkFree.Checked = true;
        voiceSaved = LoadVoice(); roomSaved = LoadRoom(); if (roomSaved != null) { chkRoom.Enabled = true; chkRoom.Checked = true; }
        btnForget.Text = "Reset profile"; btnForget.SetBounds(336, 134, 96, 28); btnForget.Enabled = roomSaved != null || voiceSaved != null; btnForget.Click += delegate { ForgetRoom(); }; opt.Controls.Add(btnForget);
        Style(opt, chkPlugin, PluginLink.Installed ? "Use the system plugin (Equalizer APO)" : "System plugin not installed", 16, 136, 316); chkPlugin.Enabled = PluginLink.Installed;
        chkPlugin.Checked = PluginLink.Installed; chkPlugin.CheckedChanged += delegate { ApplyMode(); };

        Style(opt, chkTray, "Close to tray", 16, 200, 204); chkTray.Checked = LoadCloseToTray(); chkTray.CheckedChanged += delegate { SaveCloseToTray(chkTray.Checked); };
        Style(opt, chkStartup, "Start with Windows (in tray)", 228, 200, 204); chkStartup.Checked = StartupOn(); chkStartup.CheckedChanged += delegate { SetStartup(chkStartup.Checked); };
        btn.Text = "Start"; btn.SetBounds(16, 690, 448, 46); btn.Click += delegate { if (run) Stop(); else if (pluginOn) StopPlugin(); else if (chkPlugin.Checked) StartPlugin(); else Start(); }; Controls.Add(btn);
        FillDevices(); ApplyDb();
        bool cable = false;
        foreach (var o in outs) if (o.FriendlyName.IndexOf("Cable Input", StringComparison.OrdinalIgnoreCase) >= 0 || o.FriendlyName.IndexOf("OSP Noise Suppressor Input", StringComparison.OrdinalIgnoreCase) >= 0) cable = true;
        if (!cable)
        {
            lblStatus.Text = "No virtual cable found. Click to get VB-Cable (free), install it, restart this app.";
            lblStatus.Cursor = Cursors.Hand; lblStatus.ForeColor = Theme.Red;
            lblStatus.Click += delegate { if (lblStatus.Text.StartsWith("No virtual cable")) Process.Start("https://vb-audio.com/Cable/"); };
        }
        if (chkPlugin.Checked && PluginLink.IsOn()) EnterPluginRun();   // the plugin line is already in the config (left on by an earlier run): pick it up, Stop turns it off
        ApplyMode();
        ui.Interval = 80; ui.Tick += delegate { Tick(); }; ui.Start();
        tray = new NotifyIcon { Icon = Icon, Text = "OSP Noise Suppressor", Visible = true };   // tray icon while the app is open
        tray.MouseUp += delegate(object s, MouseEventArgs a) { if (a.Button == MouseButtons.Left || a.Button == MouseButtons.Right) ShowTrayMenu(); };
        tray.DoubleClick += delegate { ShowFromTray(); };
        FormClosing += delegate(object s, FormClosingEventArgs e)
        {
            if (chkTray.Checked && !exiting && e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; Hide(); return; }   // close to tray: keep running
            tray.Visible = false; tray.Dispose(); Stop(); if (pluginOn) StopPlugin(); foreach (var c in gpuCounters.Values) c.Dispose(); gpuCounters.Clear(); };
        Shown += delegate { ActiveControl = null; };   // no focus ring until the keyboard is used
    }

    void ShowFromTray() { startHidden = false; if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal; Show(); Activate(); }

    protected override void OnHandleCreated(EventArgs e)
    {   // dark title bar (Win 10 20H1+/11); ignored where unsupported
        base.OnHandleCreated(e);
        int on = 1, col = 0x0B0A0A; DwmSetWindowAttribute(Handle, 20, ref on, 4); DwmSetWindowAttribute(Handle, 35, ref col, 4);
    }

    protected override void OnPaint(PaintEventArgs e)
    {   // header accent bar and the status chip (red "ACTIVE" while the app or the plugin is cleaning the mic)
        base.OnPaint(e); var g = e.Graphics; g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        using (var b = new SolidBrush(Theme.Red)) g.FillRectangle(b, 16, 22, 4, 22);
        bool active = run || pluginOn; string t = active ? "Active" : "Idle";
        using (var b = new SolidBrush(active ? Color.FromArgb(58, 14, 17) : Theme.Card)) Theme.Fill(g, b, ChipRect, 26);
        using (var p = new Pen(active ? Theme.Red : Theme.Line)) Theme.Stroke(g, p, new Rectangle(ChipRect.X, ChipRect.Y, ChipRect.Width - 1, ChipRect.Height - 1), 26);
        int tw = Theme.SpacedWidth(g, t, Theme.Caps, 1), x = ChipRect.X + (ChipRect.Width - tw - 13) / 2;
        using (var b = new SolidBrush(active ? Theme.Red : Theme.Muted)) g.FillEllipse(b, x, ChipRect.Y + 9, 8, 8);
        Theme.Spaced(g, t, Theme.Caps, x + 13, ChipRect.Y + 7, active ? Theme.Text : Theme.Muted, 1);
    }

    static bool IsVirtual(string n)
    {
        foreach (string k in new[] { "Cable", "Voicemeeter", "Virtual", "Steam", "OSP Noise Suppressor" }) if (n.IndexOf(k, StringComparison.OrdinalIgnoreCase) >= 0) return true;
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
        for (int i = 0; i < outs.Count; i++) if (outs[i].FriendlyName.IndexOf("OSP Noise Suppressor Input", StringComparison.OrdinalIgnoreCase) >= 0) so = i;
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

    // The switch only picks the mode; Start/Stop do the work. In plugin mode Start adds the plugin to Equalizer APO's config (Windows asks for
    // permission) and sends this window's settings to it; Stop removes it again, so the mic is only cleaned while you have pressed Start.
    void ApplyMode()
    {
        bool p = chkPlugin.Checked, active = run || pluginOn;
        cmbOut.Enabled = !p && !active; capOut.Text = p ? "Output: not used. Audio goes through your microphone instead." : "Send cleaned audio to (the virtual cable input)";
        chkBypass.Enabled = !p; chkCpu.Enabled = !p && !run;
        chkPlugin.Enabled = PluginLink.Installed && !active;
        cmbIn.Enabled = !active;
        btn.Text = active ? "Stop" : (p ? "Start (through your microphone)" : "Start (send to the virtual cable)");
    }

    void StartPlugin()
    {
        lblStatus.ForeColor = Theme.Muted; lblStatus.Text = "Waiting for Windows permission..."; lblStatus.Refresh();
        if (!PluginLink.Apply(true)) { lblStatus.ForeColor = Theme.Red; lblStatus.Text = "Cancelled or failed. Nothing changed."; holdStatusUntil = DateTime.UtcNow.AddSeconds(8); return; }
        EnterPluginRun(); lblStatus.ForeColor = Theme.Muted; lblStatus.Text = "Plugin on. Apps hear the cleaned mic after they reopen it."; holdStatusUntil = DateTime.UtcNow.AddSeconds(8);
    }

    void EnterPluginRun()
    {
        pluginOn = true; PluginLink.ControlOpen(); PluginLink.PushProfile(roomSaved ?? new float[513]); pushedProfile = roomSaved; PluginLink.PushVoice(voiceSaved ?? new float[513]); pushedVoice = voiceSaved; ApplyMode();   // no file = no profile: clear whatever the plugin restored, or its next Learn merges a reset profile back
    }

    bool StopPlugin()
    {
        lblStatus.ForeColor = Theme.Muted; lblStatus.Text = "Waiting for Windows permission..."; lblStatus.Refresh();
        if (!PluginLink.Apply(false)) { lblStatus.ForeColor = Theme.Red; lblStatus.Text = "Cancelled or failed. The plugin is still on."; holdStatusUntil = DateTime.UtcNow.AddSeconds(8); return false; }
        pluginOn = false; phase = 0; btnLearn.On = false; btnLearn.Text = "Learn my environment"; PluginLink.ControlClose(); lvlIn = lvlOut = plugIn = plugOut = 0; ApplyMode();
        lblStatus.Text = "Plugin off."; holdStatusUntil = DateTime.UtcNow.AddSeconds(4); return true;
    }
    void Start()
    {
        if (cmbIn.SelectedIndex < 0 || cmbOut.SelectedIndex < 0) { lblStatus.Text = "No audio devices found."; return; }
        try
        {
            den = new Denoiser(modelPath, !chkCpu.Checked); gate = new ClickGate(den.Rate); gate.SetKeyboard(learnSens, learnMs); den.RoomProfile = roomSaved; den.VoiceProfile = voiceSaved; den.UseRoom = chkRoom.Checked; ApplyDb();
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
            ctx = new RunCtx { Den = den, Gate = gate, CapBuf = capBuf, RenBuf = renBuf, Channels = cap.WaveFormat.Channels };
            worker = new Thread(Work) { IsBackground = true, Priority = ThreadPriority.AboveNormal };
            worker.Start(ctx); cap.StartRecording(); render.Play();
            ApplyMode();
        }
        catch (Exception e) { Stop(); lblStatus.ForeColor = Theme.Red; lblStatus.Text = "Start failed: " + e.Message; }
    }

    void Stop()
    {
        run = false; phase = 0; btnLearn.On = false; btnLearn.Text = "Learn my environment";
        bool stopped = true; var old = ctx; ctx = null;
        if (old != null) old.Stop = true;
        if (worker != null) { stopped = worker.Join(3000); worker = null; }
        if (!stopped && old != null) old.DisposeOnExit = true;   // a stalled worker frees its own model when it finally returns
        try { if (cap != null) cap.StopRecording(); } catch { }
        try { if (render != null) render.Stop(); } catch { }
        if (cap != null) cap.Dispose(); if (render != null) render.Dispose(); cap = null; render = null;
        if (stopped) { if (den != null) { den.Dispose(); den = null; } gate = null; GC.Collect(); }   // only free it once the worker is really done with it
        ApplyMode();
        lvlIn = lvlOut = 0;
    }

    void Work(object arg)
    {
        var c = (RunCtx)arg; var den = c.Den; var gate = c.Gate;   // locals shadow the form's fields on purpose
        try
        {
            ISampleProvider src = c.CapBuf.ToSampleProvider();
            if (c.Channels == 2) src = new StereoToMonoSampleProvider(src);
            else if (c.Channels > 2) throw new Exception("Microphone has more than 2 channels.");
            src = new WdlResamplingSampleProvider(src, den.Rate);
            float[] buf = new float[1600], gbuf = new float[1600], outb = new float[3200]; byte[] bytes = new byte[3200 * 4];
            while (!c.Stop)
            {
                int n = src.Read(buf, 0, buf.Length);
                if (n == 0) { Thread.Sleep(3); continue; }
                gate.On = chkClick.Checked || chkKeys.Checked; gate.Keyboard = chkKeys.Checked; gate.Talking = den.Speech; Array.Copy(buf, gbuf, n); gate.Process(gbuf, n);   // bypass still hears the raw mic
                den.Push(gbuf, n);
                int m = den.Drain(outb);
                float[] send = chkBypass.Checked ? buf : outb; int cnt = chkBypass.Checked ? n : m;
                if (chkBypass.Checked) { float[] tmp = new float[n]; Array.Copy(buf, tmp, n); send = tmp; }
                Buffer.BlockCopy(send, 0, bytes, 0, cnt * 4);
                c.RenBuf.AddSamples(bytes, 0, cnt * 4);
                lvlIn = Peak(buf, n); lvlOut = Peak(send, cnt);
            }
        }
        catch (Exception e) { if (c == ctx) { err = e.Message; run = false; } }
        finally { if (c.DisposeOnExit) c.Den.Dispose(); }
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
        p.Dispose();   // a process handle per refresh otherwise waits for the finalizer
    }

    // Three short steps: 5 s of quiet (learns the room's steady noise), 6 s of talking (learns your voice so words are not chopped), 8 s of
    // typing/clicking (learns the keyboard gate). In plugin mode the plugin does the steps itself and this window follows what it reports.
    void StartLearning()
    {
        if (phase != 0) return;
        holdStatusUntil = DateTime.UtcNow.AddSeconds(chkFree.Checked ? 100 : 24);
        if (pluginOn)
        {
            PluginLink.RequestLearn(); phase = 11; learnAsked = DateTime.UtcNow;
            btnLearn.On = true; btnLearn.Text = "Listening..."; lblStatus.ForeColor = Theme.Text; lblStatus.Text = "Asking the plugin to learn... (an app must be using the mic)"; return;
        }
        if (!run || gate == null) { lblStatus.ForeColor = Theme.Red; lblStatus.Text = "Press Start first, then learn."; return; }
        if (chkFree.Checked) { den.StartRoomLearning(true); den.StartVoiceLearning(); gate.Learning = true; phase = 4; learnUntil = DateTime.UtcNow.AddSeconds(90); btnLearn.On = true; btnLearn.Text = "Listening..."; return; }
        den.StartRoomLearning(); phase = 1; learnUntil = DateTime.UtcNow.AddSeconds(5);
        btnLearn.On = true; btnLearn.Text = "Listening..."; lblStatus.ForeColor = Theme.Text; lblStatus.Text = "Step 1 of 3: stay quiet for 5 seconds.";
    }

    static readonly string[] StepText = { "", "Step 1 of 3: stay quiet for 5 seconds.", "Step 2 of 3: talk normally for 6 seconds.", "Step 3 of 3: type and click for 8 seconds. Don't talk.", "Learning everything for 90 seconds: carry on as normal. Talk, type, click, let the room be noisy." };

    void LearnTick()
    {
        if (phase == 11 || phase == 12)
        {   // plugin mode: the plugin reports its own step; no step is assumed to have worked just because time passed
            uint pp = PluginLink.LearnPhase;
            if (phase == 11)
            {
                if (pp > 0) { phase = 12; learnBegan = DateTime.UtcNow; }
                else if (DateTime.UtcNow - learnAsked > TimeSpan.FromSeconds(4))
                {
                    phase = 0; btnLearn.On = false; btnLearn.Text = "Learn my environment"; lblStatus.ForeColor = Theme.Red;
                    lblStatus.Text = "The plugin did not start. Open an app that uses the mic (Sound settings, mic test) and try again."; holdStatusUntil = DateTime.UtcNow.AddSeconds(10); return;
                }
            }
            if (phase == 12)
            {
                if (pp > 0 && pp < 5) { lblStatus.ForeColor = Theme.Text; lblStatus.Text = StepText[pp] + (pp == 4 ? " About " + Math.Max(0, 90 - (int)(DateTime.UtcNow - learnBegan).TotalSeconds) + " s left." : ""); }
                else if (pp == 0)
                {
                    uint r = PluginLink.LearnResult; phase = 0; btnLearn.On = false; btnLearn.Text = "Learn my environment";
                    if ((r & 1) != 0) { float[] lp = LoadRoom(); if (lp != null) roomSaved = lp; btnForget.Enabled = true; chkRoom.Enabled = true; chkRoom.Checked = true; }   // the plugin wrote the extended profile
                    if ((r & 2) != 0) { float[] lv = LoadVoice(); if (lv != null) voiceSaved = lv; btnForget.Enabled = true; }
                    if ((r & 4) != 0) chkKeys.Checked = true;
                    lblStatus.ForeColor = (r & 7) == 7 ? Theme.Text : Theme.Red;
                    lblStatus.Text = "Learned in the plugin: room " + ((r & 1) != 0 ? "yes" : "no") + ", voice " + ((r & 2) != 0 ? "yes" : "no") + ", keyboard " + ((r & 4) != 0 ? "yes" : "no") + ".";
                    holdStatusUntil = DateTime.UtcNow.AddSeconds(10);
                }
            }
            return;
        }
        if (phase == 4)
        {   // one 90 s step: room (quiet, no-speech hops), voice (speech hops) and keyboard (key presses) are learned at the same time
            double secs = (learnUntil - DateTime.UtcNow).TotalSeconds;
            if (secs > 0) { lblStatus.ForeColor = Theme.Text; lblStatus.Text = StepText[4] + " " + (int)Math.Ceiling(secs) + " s left."; return; }
            phase = 0; bool ok1, ok2, ok3; string m1 = den.FinishRoomLearning(out ok1), m2 = den.FinishVoiceLearning(out ok2), m3 = gate.FinishLearning(out ok3);
            if (ok1) { roomSaved = den.RoomProfile; SaveRoom(roomSaved); btnForget.Enabled = true; chkRoom.Enabled = true; chkRoom.Checked = true; }
            if (ok2) { voiceSaved = den.VoiceProfile; SaveVoice(voiceSaved); btnForget.Enabled = true; }
            if (ok3) { learnSens = gate.KeySens; learnMs = gate.KeyHoldMs; chkKeys.Checked = true; }
            btnLearn.On = false; btnLearn.Text = "Learn my environment";
            lblStatus.ForeColor = (ok1 && ok2) ? Theme.Text : Theme.Red; lblStatus.Text = m1 + " " + m2 + " " + m3; holdStatusUntil = DateTime.UtcNow.AddSeconds(10);
            return;
        }
        if (phase == 1 && DateTime.UtcNow >= learnUntil)
        {
            bool ok; roomMsg = den.FinishRoomLearning(out ok);
            if (ok) { roomSaved = den.RoomProfile; SaveRoom(roomSaved); btnForget.Enabled = true; chkRoom.Enabled = true; chkRoom.Checked = true; }
            den.StartVoiceLearning(); phase = 2; learnUntil = DateTime.UtcNow.AddSeconds(6);
            lblStatus.ForeColor = Theme.Text; lblStatus.Text = StepText[2];
        }
        else if (phase == 2 && DateTime.UtcNow >= learnUntil)
        {
            bool ok; string vMsg = den.FinishVoiceLearning(out ok); roomMsg += " " + vMsg;
            if (ok) { voiceSaved = den.VoiceProfile; SaveVoice(voiceSaved); btnForget.Enabled = true; }
            gate.Learning = true; phase = 3; learnUntil = DateTime.UtcNow.AddSeconds(8);
            lblStatus.ForeColor = Theme.Text; lblStatus.Text = StepText[3];
        }
        else if (phase == 3 && DateTime.UtcNow >= learnUntil)
        {
            phase = 0; bool ok; string keyMsg = gate.FinishLearning(out ok);
            btnLearn.On = false; btnLearn.Text = "Learn my environment";
            if (ok) { learnSens = gate.KeySens; learnMs = gate.KeyHoldMs; chkKeys.Checked = true; }
            lblStatus.ForeColor = Theme.Text; lblStatus.Text = roomMsg + " " + keyMsg;
            holdStatusUntil = DateTime.UtcNow.AddSeconds(10);
        }
    }
    void Tick()
    {
        if (phase != 0) LearnTick();
        if (lblRes.Visible && ++resTick % 12 == 0) Resources();
        Invalidate(ChipRect);
        if (!run && pluginOn)
        {   // plugin mode: send this window's settings to the plugin, show its own before / after levels
            PluginLink.Push(trkDb.Value, chkClick.Checked, chkKeys.Checked, chkRoom.Checked, chkFree.Checked, learnSens, learnMs);
            if (!object.ReferenceEquals(roomSaved, pushedProfile)) { PluginLink.PushProfile(roomSaved); pushedProfile = roomSaved; }
            if (!object.ReferenceEquals(voiceSaved, pushedVoice)) { PluginLink.PushVoice(voiceSaved); pushedVoice = voiceSaved; }
            float pi, po; bool live = PluginLink.ReadLevels(out pi, out po);
            plugIn = Math.Max(live ? pi : 0, plugIn * 0.8f); plugOut = Math.Max(live ? po : 0, plugOut * 0.8f);
            barIn.Value = Meter(plugIn); barOut.Value = Meter(plugOut);
            if (DateTime.UtcNow > holdStatusUntil) { lblStatus.ForeColor = Theme.Muted; lblStatus.Text = live ? "Plugin working · in " + Db(plugIn) + " · out " + Db(plugOut) : "Plugin on · waiting for an app to use the mic"; }
            return;
        }
        barIn.Value = Meter(lvlIn); barOut.Value = Meter(lvlOut);
        if (err != null) { string e = err; err = null; Stop(); lblStatus.ForeColor = Theme.Red; lblStatus.Text = "Stopped: " + e; return; }
        if (run && den != null && DateTime.UtcNow > holdStatusUntil) { lblStatus.ForeColor = Theme.Muted; lblStatus.Text = den.DeviceInfo + " · " + den.LastMs.ToString("F1") + " ms / 10 ms audio"; }
        else if (lblStatus.Text == "") lblStatus.Text = "Idle";
    }

    static string Db(float peak) { return peak < 0.0005f ? "silent" : (20 * Math.Log10(peak)).ToString("F0") + " dB"; }

    static int Meter(float peak) { return peak < 0.0005f ? 0 : (int)Math.Max(0, Math.Min(100, 100 + 20 * Math.Log10(peak) * 100 / 60)); }
}
