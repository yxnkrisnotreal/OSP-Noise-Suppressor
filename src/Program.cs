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

    static void MoveMissing(string o, string n)
    {
        Directory.CreateDirectory(n);
        foreach (string f in Directory.GetFiles(o)) { string t = Path.Combine(n, Path.GetFileName(f)); if (!File.Exists(t)) try { File.Move(f, t); } catch { } }
        foreach (string d in Directory.GetDirectories(o)) { MoveMissing(d, Path.Combine(n, Path.GetFileName(d))); try { Directory.Delete(d, false); } catch { } }
    }
    static void MigrateOldName()
    {
        try
        {
            string root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), o = Path.Combine(root, "OSP Noise Suppressor");
            if (Directory.Exists(o)) { MoveMissing(o, Path.Combine(root, "Stillvoice")); try { Directory.Delete(o, false); } catch { } }
            using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true))
                if (k != null && k.GetValue("OSP Noise Suppressor") != null) { k.DeleteValue("OSP Noise Suppressor", false); k.SetValue("Stillvoice", "\"" + Application.ExecutablePath + "\" --tray"); }   // was "Start with Windows": keep it on, pointing at this exe
        }
        catch { }
    }

    [STAThread]
    static void Main(string[] args)
    {
        MigrateOldName();   // before the rename the app was "OSP Noise Suppressor": carry its saved data and startup entry over
        SetDefaultDllDirectories(0x800 | 0x200);   // native DLLs only from System32 and the app folder, never the current directory or PATH
        string dir = AppDomain.CurrentDomain.BaseDirectory, model = Path.Combine(dir, "nsnet2-20ms-48k-baseline.onnx");
        if (!File.Exists(model)) model = Path.Combine(dir, "nsnet2-20ms-baseline.onnx");   // 16 kHz fallback
        // --selftest [cpu|gpu] [model file name]: offline check, writes selftest.txt
        if (args.Length > 0 && args[0] == "--selftest")
        {
            if (args.Length > 2) model = Path.Combine(dir, args[2]);
            Environment.ExitCode = SelfTest(model, !(args.Length > 1 && args[1] == "cpu")); return;
        }
        if (args.Length > 0 && args[0] == "--themetest") { Environment.ExitCode = Theme.SelfCheck() ? 0 : 1; return; }
        if (args.Length > 0 && args[0] == "--updatetest") { string f = Updater.SelfCheck(); File.WriteAllText(Path.Combine(dir, "updatetest.txt"), f == null ? "OK" : "FAIL " + f); Environment.ExitCode = f == null ? 0 : 1; return; }
        if (args.Length > 0 && args[0] == "--camtest") { string f = CamTest.Run(dir, args.Length > 1 && args[1] == "cpu"); File.WriteAllText(Path.Combine(dir, "camtest.txt"), CamTest.Report + (f == null ? "OK " + CamTest.LastDevice : "FAIL " + f)); Environment.ExitCode = f == null ? 0 : 1; return; }
        if (args.Length == 2 && args[0] == "--camera" && (args[1] == "install" || args[1] == "remove")) { Environment.ExitCode = CamInstall.Run(args[1]); return; }   // elevated helper copy
        if (args.Length == 2 && args[0] == "--plugin" &&(args[1] == "on" || args[1] == "off")) { Environment.ExitCode = PluginLink.Edit(args[1] == "on"); return; }   // elevated helper copy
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

// settings.txt in the data folder: key=value lines (closeToTray=0/1, theme=<theme name>). Lines for other keys are kept as they are.
static class Settings
{
    public static string Dir { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Stillvoice"); } }
    static string FilePath { get { return Path.Combine(Dir, "settings.txt"); } }
    static bool Is(string line, string key) { int i = line.IndexOf('='); return i > 0 && line.Substring(0, i).Trim() == key; }
    public static string Get(string key, string def)
    {
        try { foreach (string l in File.ReadAllLines(FilePath)) if (Is(l, key)) return l.Substring(l.IndexOf('=') + 1).Trim(); } catch { }
        return def;
    }
    public static void Set(string key, string value)
    {
        try
        {
            Directory.CreateDirectory(Dir); var lines = new List<string>(); bool found = false;
            if (File.Exists(FilePath)) foreach (string l in File.ReadAllLines(FilePath))
                if (!Is(l, key)) { if (l.Trim().Length > 0) lines.Add(l); } else if (!found) { lines.Add(key + "=" + value); found = true; }
            if (!found) lines.Add(key + "=" + value);
            File.WriteAllLines(FilePath, lines.ToArray());
        }
        catch { }
    }
}

static class Theme
{   // dark surface, raised cards, one accent, small radii, uppercase section labels. The colours come from the active theme.
    [System.Runtime.InteropServices.DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int v, int size);
    public static readonly string[] Keys = { "bg", "card", "panel", "line", "text", "muted", "accent", "error" };   // theme file keys, in the order of Get()
    public static readonly string[] Labels = { "Background", "Card", "Field", "Line", "Text", "Muted text", "Accent", "Error text" };
    public static readonly string[] Builtins = { "Stillvoice", "Classic" };
    public static Color Bg, Card, Panel, Line, Text, Muted, Accent, Error;
    public static Color AccentDim, AccentDown, OnAccent, Off;   // derived: hover and pressed accent, text on the accent, disabled text
    public static string Name;
    public static string Dir { get { return Path.Combine(Settings.Dir, "themes"); } }

    static Theme()
    {
        Set(Builtins[0], Builtin(Builtins[0]));
        string n = Settings.Get("theme", Builtins[0]); Color[] c = Load(n);   // no saved choice, or its file is gone: Stillvoice
        if (c != null) Set(Clean(n), c);
    }

    static Color[] Rgb(params int[] v) { var c = new Color[v.Length]; for (int i = 0; i < v.Length; i++) c[i] = Color.FromArgb(255, Color.FromArgb(v[i])); return c; }
    public static bool IsBuiltin(string name) { foreach (string b in Builtins) if (string.Equals(b, name, StringComparison.OrdinalIgnoreCase)) return true; return false; }
    public static Color[] Builtin(string name)
    {
        if (string.Equals(name, "Stillvoice", StringComparison.OrdinalIgnoreCase)) return Rgb(0x0B1220, 0x111B2C, 0x1A2740, 0x2A3A56, 0xE6EDF5, 0x8FA3BA, 0x4FD1C5, 0xFF8A80);   // ink blue, soft teal, coral errors
        if (string.Equals(name, "Classic", StringComparison.OrdinalIgnoreCase)) return Rgb(0x0A0A0B, 0x151517, 0x1F1F22, 0x2E2E32, 0xF0F0F0, 0x96969C, 0xED1C24, 0xFFA07A);   // the original near-black and red
        return null;
    }
    // Error text for a theme file that has no "error" line (every file from before the key existed): soft coral on a dark background, deep red on a light one.
    public static Color ErrorFor(Color bg) { return Lum(bg) < 0.5 ? Color.FromArgb(0xFF, 0x8A, 0x80) : Color.FromArgb(0xB3, 0x26, 0x1E); }
    public static Color[] Get() { return new[] { Bg, Card, Panel, Line, Text, Muted, Accent, Error }; }
    public static Color Mix(Color a, Color b, double t) { return Color.FromArgb((int)(a.R + (b.R - a.R) * t), (int)(a.G + (b.G - a.G) * t), (int)(a.B + (b.B - a.B) * t)); }
    static double Lum(Color c) { return (0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B) / 255; }
    static void Set(string name, Color[] c)
    {
        Name = name; Bg = c[0]; Card = c[1]; Panel = c[2]; Line = c[3]; Text = c[4]; Muted = c[5]; Accent = c[6]; Error = c[7];
        AccentDim = Mix(Accent, Color.Black, 0.17); AccentDown = Mix(Accent, Color.Black, 0.33);
        OnAccent = Lum(Accent) > 0.5 ? Color.FromArgb(8, 12, 20) : Color.FromArgb(240, 240, 240); Off = Mix(Muted, Panel, 0.45);
    }

    // Switch theme and recolour the given open windows. Custom-drawn controls read Theme when they paint; labels and containers hold copies of the colours.
    public static void Apply(string name, Color[] c, params Form[] forms)
    {
        Color[] old = Get(); Set(name, c);
        foreach (Form f in forms) { Recolor(f, old, c); if (f.IsHandleCreated) Chrome(f); f.Invalidate(true); }
    }
    static void Recolor(Control c, Color[] old, Color[] now)
    {
        if (c is TextBox) { c.BackColor = Panel; c.ForeColor = Text; return; }
        c.BackColor = c is Form ? Bg : c is global::Card ? Card : c.Parent.BackColor;
        // shortcut: text colours are matched by value, so a theme with text == muted == accent blurs label roles until restart; tag the labels if that ever matters.
        for (int i = 4; i < old.Length; i++) if (c.ForeColor.ToArgb() == old[i].ToArgb()) { c.ForeColor = now[i]; break; }
        foreach (Control k in c.Controls) Recolor(k, old, now);
    }
    // Title bar in the theme's background colour (Win 10 20H1+/11); ignored where unsupported.
    public static void Chrome(Form f)
    {
        int on = Lum(Bg) < 0.5 ? 1 : 0, col = Bg.R | Bg.G << 8 | Bg.B << 16;
        DwmSetWindowAttribute(f.Handle, 20, ref on, 4); DwmSetWindowAttribute(f.Handle, 35, ref col, 4);
    }
    // Popup menus on Windows 11: small rounded corners and a border in the theme's line colour (ignored on older Windows).
    public static void RoundMenu(ToolStripDropDown m)
    {
        m.HandleCreated += delegate { int round = 3, line = Line.R | Line.G << 8 | Line.B << 16; DwmSetWindowAttribute(m.Handle, 33, ref round, 4); DwmSetWindowAttribute(m.Handle, 34, ref line, 4); };
    }

    // A theme name doubles as its file name: strip what a file name can't hold. null when nothing usable is left.
    public static string Clean(string name)
    {
        if (name == null) return null;
        var sb = new System.Text.StringBuilder();
        foreach (char ch in name) if (ch >= ' ' && ch != '=' && Array.IndexOf(Path.GetInvalidFileNameChars(), ch) < 0) sb.Append(ch);
        string n = sb.ToString().Trim().Trim('.').Trim(); if (n.Length > 40) n = n.Substring(0, 40).Trim();
        return n.Length == 0 ? null : n;
    }
    static bool TryHex(string v, out Color c)
    {
        c = Color.Empty; if (v.StartsWith("#")) v = v.Substring(1); int n;
        if (v.Length != 6 || !int.TryParse(v, System.Globalization.NumberStyles.AllowHexSpecifier, System.Globalization.CultureInfo.InvariantCulture, out n)) return false;
        c = Color.FromArgb(255, Color.FromArgb(n)); return true;
    }
    // Theme file: "name=My theme" plus key=#RRGGBB lines (keys in Keys). Unreadable lines are skipped and that colour keeps the Stillvoice value;
    // a file with no readable colour at all is not a theme (null).
    public static Color[] Parse(string text, out string name)
    {
        name = null; Color[] c = Builtin(Builtins[0]); int good = 0; bool err = false;
        foreach (string raw in text.Split('\n'))
        {
            int i = raw.IndexOf('='); if (i <= 0) continue;
            string k = raw.Substring(0, i).Trim().ToLowerInvariant(), v = raw.Substring(i + 1).Trim(); Color col;
            if (k == "name") { name = Clean(v); continue; }
            int idx = Array.IndexOf(Keys, k);
            if (idx >= 0 && TryHex(v, out col)) { c[idx] = col; good++; if (idx == 7) err = true; }
        }
        if (!err) c[7] = ErrorFor(c[0]);
        return good > 0 ? c : null;
    }
    public static string Format(string name, Color[] c)
    {
        var sb = new System.Text.StringBuilder("name=" + name + "\r\n");
        for (int i = 0; i < Keys.Length; i++) sb.Append(Keys[i] + "=#" + c[i].R.ToString("X2") + c[i].G.ToString("X2") + c[i].B.ToString("X2") + "\r\n");
        return sb.ToString();
    }
    public static Color[] ReadFile(string path, out string name)
    {
        name = null;
        try { if (new FileInfo(path).Length > 65536) return null; return Parse(File.ReadAllText(path), out name); } catch { return null; }   // a theme is a few lines: anything big is something else
    }
    // Built-in by name, otherwise themes\<name>.txt. null when there is no such theme.
    public static Color[] Load(string name)
    {
        name = Clean(name); if (name == null) return null;
        if (IsBuiltin(name)) return Builtin(name);
        string unused; return ReadFile(Path.Combine(Dir, name + ".txt"), out unused);
    }
    public static bool Save(string name, Color[] c)
    {
        try { Directory.CreateDirectory(Dir); File.WriteAllText(Path.Combine(Dir, name + ".txt"), Format(name, c)); return true; } catch { return false; }
    }
    public static List<string> Names()
    {
        var l = new List<string>(Builtins);
        try { foreach (string f in Directory.GetFiles(Dir, "*.txt")) { string n = Path.GetFileNameWithoutExtension(f); if (!IsBuiltin(n) && Clean(n) == n) l.Add(n); } } catch { }
        return l;
    }
    // --themetest: the theme file parser must survive junk.
    public static bool SelfCheck()
    {
        string n; Color[] c = Parse("name= My/Theme \r\nbg=#102030\nACCENT = ff8800\ntext=#12\nline=#GGGGGG\nnonsense\n=x\nmuted=", out n);
        return c != null && n == "MyTheme" && c[0] == Color.FromArgb(0x10, 0x20, 0x30) && c[6] == Color.FromArgb(0xFF, 0x88, 0) && c[4] == Builtin("Stillvoice")[4] && c[3] == Builtin("Stillvoice")[3]
            && c[7] == ErrorFor(Color.Black) && Parse("bg=#FFFFFF", out n)[7] == ErrorFor(Color.White) && Parse("error=#112233", out n)[7] == Color.FromArgb(0x11, 0x22, 0x33)
            &&Parse("hello\n\0\0bg=red", out n) == null && Parse("", out n) == null && Clean("..\\..\\x") == "x" && Clean(" . ") == null && Load("no such theme ?*") == null;
    }
    public const int R = 14;   // corner diameter of fields and buttons
    public static readonly Font Caps = new Font("Segoe UI Semibold", 7.5f), Head = new Font("Segoe UI Semibold", 10f);
    public static Color Hairline { get { return Mix(Card, Line, 0.55); } }   // quiet card borders and separators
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

// Raised section with a title; children are laid out inside it. Groups are small caps sub-headings, under a hairline unless they sit right below the title.
class Card : Panel
{
    public string Title = ""; public readonly List<KeyValuePair<int, string>> Groups = new List<KeyValuePair<int, string>>();   // y, text
    public Card() { SetStyle(ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.ResizeRedraw, true); BackColor = Theme.Card; }
    public void Group(int y, string text) { Groups.Add(new KeyValuePair<int, string>(y, text)); }
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics; g.Clear(Theme.Bg); g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        var r = new Rectangle(0, 0, Width - 1, Height - 1);
        using (var b = new SolidBrush(Theme.Card)) Theme.Fill(g, b, r, 24);
        using (var p = new Pen(Theme.Hairline))
        {
            Theme.Stroke(g, p, r, 24);
            for (int i = 0; i < Groups.Count; i++)
            {
                if (Groups[i].Key > 60) g.DrawLine(p, 20, Groups[i].Key - 10, Width - 21, Groups[i].Key - 10);
                Theme.Spaced(g, Groups[i].Value, Theme.Caps, 20, Groups[i].Key, Theme.Muted, 1);
            }
        }
        TextRenderer.DrawText(g, Title, Theme.Head, new Point(20, 15), Theme.Text, TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
    }
}

// Slim accent-filled slider with a glowing thumb (TrackBar can't be themed). Same Minimum/Maximum/Value/ValueChanged surface as TrackBar.
class Slider : Control
{
    const int Pad = 12;   // room for the thumb and its glow at both ends
    public int Minimum = 0, Maximum = 100; int val; bool hot; public event EventHandler ValueChanged;
    public int Value { get { return val; } set { value = Math.Max(Minimum, Math.Min(Maximum, value)); if (value == val) return; val = value; Invalidate(); if (ValueChanged != null) ValueChanged(this, EventArgs.Empty); } }
    public Slider() { SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.Selectable | ControlStyles.AllPaintingInWmPaint, true); TabStop = true; Cursor = Cursors.Hand; }
    void Set(int x) { Value = Minimum + (int)Math.Round((double)(x - Pad) / (Width - 2 * Pad) * (Maximum - Minimum)); }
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
        int x = Pad + (int)((double)(val - Minimum) / (Maximum - Minimum) * (Width - 2 * Pad)), cy = Height / 2;
        using (var b = new SolidBrush(Theme.Line)) Theme.Fill(g, b, new Rectangle(0, cy - 2, Width, 4), 4);
        using (var b = new SolidBrush(Theme.Accent)) Theme.Fill(g, b, new Rectangle(0, cy - 2, Math.Max(4, x), 4), 4);
        using (var b = new SolidBrush(Color.FromArgb(hot || Focused ? 80 : 40, Theme.Accent))) g.FillEllipse(b, x - 12, cy - 12, 24, 24);   // glow
        using (var b = new SolidBrush(Theme.Text)) g.FillEllipse(b, x - 8, cy - 8, 16, 16);
        using (var b = new SolidBrush(Theme.Accent)) g.FillEllipse(b, x - 3, cy - 3, 6, 6);
        if (Focused) using (var p = new Pen(Theme.Text, 1.5f)) g.DrawEllipse(p, x - 11, cy - 11, 22, 22);
    }
}

// Thin rounded level meter, 0..100. The last tenth fills in the error colour: close to clipping.
class Meter : Control
{
    int val; public int Value { get { return val; } set { if (value != val) { val = value; Invalidate(); } } }
    public Meter() { SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint, true); }
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics; g.Clear(Theme.Back(this)); g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        int h = Height, w = Width * val / 100, clip = Width * 9 / 10; var bar = new Rectangle(0, 0, Math.Max(h, w), h);
        using (var b = new SolidBrush(Theme.Panel)) Theme.Fill(g, b, new Rectangle(0, 0, Width, h), h);
        if (w <= 0) return;
        using (var b = new SolidBrush(Theme.Accent)) Theme.Fill(g, b, bar, h);
        if (w > clip) { g.SetClip(new Rectangle(clip, 0, w - clip, h)); using (var b = new SolidBrush(Theme.Error)) Theme.Fill(g, b, bar, h); g.ResetClip(); }
    }
}

// Primary action. Filled with the accent for Start, a quiet accent-tinted outline while running ("Stop"). A "(…)" suffix in Text is drawn as a small second line.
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
        var g = e.Graphics; Color back = Theme.Back(this); g.Clear(back); g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        bool stop = Text == "Stop"; var r = new Rectangle(0, 0, Width - 1, Height - 1);
        Color fill = stop ? Theme.Mix(back, Theme.Accent, down ? 0.3 : hot ? 0.22 : 0.14) : (down ? Theme.AccentDown : hot ? Theme.AccentDim : Theme.Accent);
        using (var b = new SolidBrush(fill)) Theme.Fill(g, b, r, 24);
        if (stop) using (var p = new Pen(Theme.Accent)) Theme.Stroke(g, p, r, 24);
        if (Focused) using (var p = new Pen(stop ? Theme.Text : Theme.OnAccent, 1.5f)) Theme.Stroke(g, p, new Rectangle(4, 4, Width - 9, Height - 9), 16);
        string main = Text, sub = null; int cut = Text.IndexOf(" (");
        if (cut > 0) { main = Text.Substring(0, cut); sub = Text.Substring(cut + 2).TrimEnd(')'); }
        int mw = Theme.SpacedWidth(g, main, Main, 2), mh = Main.Height, total = mh + (sub != null ? Sub.Height - 2 : 0), y = (Height - total) / 2;
        Theme.Spaced(g, main, Main, (Width - mw) / 2 + 1, y, stop ? Theme.Text : Theme.OnAccent, 2);
        if (sub != null) TextRenderer.DrawText(g, sub, Sub, new Rectangle(0, y + mh - 2, Width, Sub.Height), Theme.OnAccent, TextFormatFlags.HorizontalCenter | TextFormatFlags.NoPrefix);
    }
}

// Themed dropdown (the stock ComboBox can't be themed). Items/SelectedIndex mirror ComboBox.
class Dropdown : Control
{
    public readonly List<string> Items = new List<string>();
    int sel = -1; bool hot; public string Empty = "No device found"; public event EventHandler Changed, Opening;   // Changed: the user picked an item. Opening: just before the list shows (refill Items here)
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
        if (Enabled && Opening != null) Opening(this, EventArgs.Empty);
        if (!Enabled || Items.Count == 0) return;
        var m = new ContextMenuStrip { Renderer = new MenuSkin(), BackColor = Theme.Panel, Font = Font, MinimumSize = new Size(Width, 0), Padding = new Padding(0, 4, 0, 4) };
        Theme.RoundMenu(m);
        for (int i = 0; i < Items.Count; i++)
        {
            int idx = i; var it = new ToolStripMenuItem(Items[i]) { Checked = i == sel, Padding = new Padding(0, 3, 0, 3) };   // the current item gets the accent check mark
            it.Click += delegate { SelectedIndex = idx; if (Changed != null) Changed(this, EventArgs.Empty); };
            m.Items.Add(it);
        }
        m.Closed += delegate { BeginInvoke((MethodInvoker)delegate { m.Dispose(); }); };   // a new menu is built per open: free it once its click has been handled
        m.Show(this, new Point(0, Height + 4));
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics; g.Clear(Theme.Back(this)); g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        var r = new Rectangle(0, 0, Width - 1, Height - 1);
        using (var b = new SolidBrush(!Enabled ? Theme.Card : hot ? Theme.Mix(Theme.Panel, Theme.Line, 0.5) : Theme.Panel)) Theme.Fill(g, b, r, Theme.R);
        using (var p = new Pen(Focused ? Theme.Accent : Theme.Line, Focused ? 2 : 1) { DashStyle = Enabled ? System.Drawing.Drawing2D.DashStyle.Solid : System.Drawing.Drawing2D.DashStyle.Dash }) Theme.Stroke(g, p, r, Theme.R);
        Color fg = Enabled ? Theme.Text : Theme.Off;
        TextRenderer.DrawText(g, sel >= 0 && sel < Items.Count ? Items[sel] : Empty, Font, new Rectangle(13, 0, Width - 46, Height), fg, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        using (var p = new Pen(Enabled ? Theme.Muted : Theme.Line, 1.6f)) { int cx = Width - 22, cy = Height / 2; g.DrawLines(p, new[] { new Point(cx - 4, cy - 2), new Point(cx, cy + 2), new Point(cx + 4, cy - 2) }); }
    }
}

// Popup menus (tray menu, dropdown lists) drawn in the app's look: dark panel, hairline border and separators, soft rounded hover, accent check mark.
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
        using (var b = new SolidBrush(Theme.Line)) Theme.Fill(g, b, new Rectangle(5, 1, e.Item.Width - 11, e.Item.Height - 3), 10);
    }
    protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
    {
        TextRenderer.DrawText(e.Graphics, e.Text, e.TextFont, e.TextRectangle, e.Item.Enabled ? Theme.Text : Theme.Muted, e.TextFormat);
    }
    protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
    {
        var g = e.Graphics; g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        int cx = e.ImageRectangle.X + e.ImageRectangle.Width / 2, cy = e.Item.Height / 2;
        using (var p = new Pen(e.Item.Enabled ? Theme.Accent : Theme.Muted, 1.8f)) g.DrawLines(p, new[] { new Point(cx - 4, cy), new Point(cx - 1, cy + 3), new Point(cx + 5, cy - 4) });
    }
    protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
    {
        using (var p = new Pen(Theme.Line)) e.Graphics.DrawLine(p, 12, e.Item.Height / 2, e.Item.Width - 13, e.Item.Height / 2);
    }
}

// Secondary button: a quiet filled pill, no outline. Accent-tinted while On.
class GhostButton : Button
{
    public bool On; bool hot, down;
    public GhostButton() { SetStyle(ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true); FlatStyle = FlatStyle.Flat; Cursor = Cursors.Hand; }
    protected override void OnMouseEnter(EventArgs e) { hot = true; Invalidate(); }
    protected override void OnMouseLeave(EventArgs e) { hot = down = false; Invalidate(); }
    protected override void OnMouseDown(MouseEventArgs e) { down = true; Invalidate(); base.OnMouseDown(e); }
    protected override void OnMouseUp(MouseEventArgs e) { down = false; Invalidate(); base.OnMouseUp(e); }
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics; Color back = Theme.Back(this); g.Clear(back); g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        var r = new Rectangle(0, 0, Width - 1, Height - 1);
        Color fill = On ? Theme.Mix(back, Theme.Accent, 0.2) : Theme.Mix(back, Theme.Line, !Enabled ? 0.25 : down ? 1 : hot ? 0.8 : 0.5);
        using (var b = new SolidBrush(fill)) Theme.Fill(g, b, r, Theme.R);
        if (On) using (var p = new Pen(Theme.Accent)) Theme.Stroke(g, p, r, Theme.R);
        if (Focused) using (var p = new Pen(Theme.Text, 1.5f)) Theme.Stroke(g, p, r, Theme.R);
        TextRenderer.DrawText(g, Text, Font, ClientRectangle, Enabled ? Theme.Text : Theme.Off, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
    }
}

// Settings row: label on the left, pill switch on the right. Drop-in for CheckBox (same Checked/Text/Enabled). The knob slides.
class Toggle : CheckBox
{
    float pos; readonly System.Windows.Forms.Timer anim = new System.Windows.Forms.Timer { Interval = 15 };
    public Toggle()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint, true); Cursor = Cursors.Hand;
        anim.Tick += delegate { float t = Checked ? 1 : 0; pos += (t - pos) * 0.4f; if (Math.Abs(t - pos) < 0.03f) { pos = t; anim.Stop(); } Invalidate(); };
    }
    protected override void OnCheckedChanged(EventArgs e) { base.OnCheckedChanged(e); if (IsHandleCreated && Visible) anim.Start(); else pos = Checked ? 1 : 0; Invalidate(); }
    protected override void Dispose(bool disposing) { if (disposing) anim.Dispose(); base.Dispose(disposing); }
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics; Color back = Theme.Back(this); g.Clear(back); g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        int cy = Height / 2; var track = new Rectangle(Width - 40, cy - 10, 36, 20);
        using (var b = new SolidBrush(!Enabled ? Theme.Panel : Theme.Mix(Theme.Line, Theme.Accent, pos))) Theme.Fill(g, b, track, 20);
        if (Enabled && pos < 0.5f) using (var p = new Pen(Theme.Mix(Theme.Line, Theme.Muted, 0.4))) Theme.Stroke(g, p, track, 20);   // the off track is close to the card colour: give it an edge
        using (var b = new SolidBrush(!Enabled ? Theme.Off : Theme.Mix(Theme.Text, Theme.OnAccent, pos))) g.FillEllipse(b, track.X + 3 + pos * 16, cy - 7, 14, 14);
        TextRenderer.DrawText(g, Text, Font, new Rectangle(0, 0, Width - 48, Height), Enabled ? Theme.Text : Theme.Off, TextFormatFlags.NoPadding | TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
        if (Focused) using (var p = new Pen(Theme.Text, 1.5f)) Theme.Stroke(g, p, new Rectangle(track.X - 3, cy - 13, 42, 26), 26);
    }
}

// Rounded field behind a borderless TextBox (the stock TextBox border can't be themed or rounded).
class FieldBox : Control
{
    public FieldBox() { SetStyle(ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint, true); }
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics; g.Clear(Theme.Back(this)); g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        var r = new Rectangle(0, 0, Width - 1, Height - 1);
        using (var b = new SolidBrush(Theme.Panel)) Theme.Fill(g, b, r, Theme.R);
        using (var p = new Pen(ContainsFocus ? Theme.Accent : Theme.Line, ContainsFocus ? 2 : 1)) Theme.Stroke(g, p, r, Theme.R);
    }
}

// Colour field in the Themes window: a chip of the colour and its hex value. Click (or Enter/Space) to pick.
class Swatch : Control
{
    public Color Value; bool hot;
    public Swatch() { SetStyle(ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.Selectable | ControlStyles.AllPaintingInWmPaint, true); TabStop = true; Cursor = Cursors.Hand; }
    protected override void OnMouseEnter(EventArgs e) { hot = true; Invalidate(); }
    protected override void OnMouseLeave(EventArgs e) { hot = false; Invalidate(); }
    protected override void OnGotFocus(EventArgs e) { Invalidate(); }
    protected override void OnLostFocus(EventArgs e) { Invalidate(); }
    protected override void OnKeyDown(KeyEventArgs e) { if (e.KeyCode == Keys.Enter || e.KeyCode == Keys.Space) OnClick(EventArgs.Empty); }
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics; g.Clear(Theme.Back(this)); g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        var r = new Rectangle(0, 0, Width - 1, Height - 1); var chip = new Rectangle(8, (Height - 16) / 2, 16, 16);
        using (var b = new SolidBrush(hot ? Theme.Mix(Theme.Panel, Theme.Line, 0.5) : Theme.Panel)) Theme.Fill(g, b, r, Theme.R);
        using (var p = new Pen(Focused ? Theme.Accent : Theme.Line, Focused ? 2 : 1)) Theme.Stroke(g, p, r, Theme.R);
        using (var b = new SolidBrush(Value)) g.FillEllipse(b, chip);
        using (var p = new Pen(Theme.Muted)) g.DrawEllipse(p, chip);
        TextRenderer.DrawText(g, "#" + Value.R.ToString("X2") + Value.G.ToString("X2") + Value.B.ToString("X2"), Font, new Rectangle(32, 0, Width - 36, Height), Theme.Text, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
    }
}

// Themes window: pick a built-in or saved theme, edit its colours (the main window follows live), save it under a name, import/export theme files.
class ThemeDialog : Form
{
    readonly Form main; Dropdown list = new Dropdown { Empty = "Unsaved theme" }; Swatch[] sw = new Swatch[Theme.Keys.Length];
    TextBox txt = new TextBox(); Label msg; bool dirty;   // dirty: colours changed but not saved, dropped again when the window closes

    public ThemeDialog(Form main)
    {
        this.main = main; Text = "Themes"; ClientSize = new Size(420, 600); FormBorderStyle = FormBorderStyle.FixedDialog; MaximizeBox = false; MinimizeBox = false;
        ShowInTaskbar = false; StartPosition = FormStartPosition.CenterParent; Icon = main.Icon; BackColor = Theme.Bg; ForeColor = Theme.Text; Font = main.Font;
        // 20 px margins and card padding; rows on a 32 px pitch
        var pick = new Card { Title = "Theme" }; pick.SetBounds(20, 20, 380, 100); Controls.Add(pick);
        list.SetBounds(20, 46, 340, 36); list.Changed += delegate { Pick(list.Items[list.SelectedIndex]); }; pick.Controls.Add(list);
        var ed = new Card { Title = "Colors" }; ed.SetBounds(20, 132, 380, 386); Controls.Add(ed);
        for (int i = 0; i < sw.Length; i++)
        {
            int idx = i; Lbl(ed, Theme.Labels[i], 20, 46 + i * 32, 150, 28);
            sw[i] = new Swatch(); sw[i].SetBounds(236, 46 + i * 32, 124, 28); sw[i].Click += delegate { Edit(idx); }; ed.Controls.Add(sw[i]);
        }
        ed.Group(318, "Save as your own theme");
        var box = new FieldBox(); box.SetBounds(20, 338, 208, 30); ed.Controls.Add(box);
        txt.SetBounds(11, 7, 186, 16); txt.BorderStyle = BorderStyle.None; txt.BackColor = Theme.Panel; txt.ForeColor = Theme.Text; txt.MaxLength = 40; box.Controls.Add(txt);
        txt.GotFocus += delegate { box.Invalidate(); }; txt.LostFocus += delegate { box.Invalidate(); };
        Btn(ed, "Save theme", 236, 338, 124, delegate { SaveAs(); });
        Btn(this, "Import...", 20, 530, 120, delegate { Import(); }); Btn(this, "Export...", 150, 530, 120, delegate { Export(); });
        Btn(this, "Open folder", 280, 530, 120, delegate { try { Directory.CreateDirectory(Theme.Dir); Process.Start(Theme.Dir); } catch { Say("Could not open the themes folder."); } });
        msg = Lbl(this, "", 20, 570, 380, 18);
        Fill(); Say("Themes are small text files. Share them from the themes folder.");
        Shown += delegate { ActiveControl = null; };
        FormClosed += delegate
        {   // unsaved colour edits were only a preview: go back to the saved choice
            if (!dirty) return;
            string n = Settings.Get("theme", Theme.Builtins[0]); Color[] c = Theme.Load(n);
            if (c == null) { n = Theme.Builtins[0]; c = Theme.Builtin(n); }
            Theme.Apply(Theme.Clean(n), c, main);
        };
    }

    Label Lbl(Control parent, string text, int x, int y, int w, int h)
    {
        var l = new Label { Text = text, ForeColor = Theme.Muted, BackColor = parent.BackColor, AutoSize = false, TextAlign = ContentAlignment.MiddleLeft, UseMnemonic = false };
        l.SetBounds(x - 2, y, w + 2, h); parent.Controls.Add(l); return l;   // 2 px of Label padding, as in the main window
    }
    void Btn(Control parent, string text, int x, int y, int w, EventHandler click)
    {
        var b = new GhostButton { Text = text }; b.SetBounds(x, y, w, 30); b.Click += click; parent.Controls.Add(b);
    }
    void Say(string s) { msg.Text = s; }
    protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); Theme.Chrome(this); }

    void Fill()
    {
        list.Items.Clear(); list.Items.AddRange(Theme.Names());
        list.SelectedIndex = list.Items.FindIndex(delegate(string n) { return string.Equals(n, Theme.Name, StringComparison.OrdinalIgnoreCase); });
        Color[] c = Theme.Get(); for (int i = 0; i < sw.Length; i++) { sw[i].Value = c[i]; sw[i].Invalidate(); }
        txt.Text = Theme.IsBuiltin(Theme.Name) ? "My theme" : Theme.Name;
    }
    // Make a theme the active, remembered one.
    void Use(string name, Color[] c) { Theme.Apply(name, c, main, this); Settings.Set("theme", name); dirty = false; Fill(); }
    void Pick(string name)
    {
        Color[] c = Theme.Load(name);
        if (c == null) { Fill(); Say("That theme file is missing or not readable."); return; }
        Use(name, c); Say(Theme.IsBuiltin(name) ? "Built-in theme. Change a color and save it under your own name." : "Loaded " + name + ".");
    }
    void Edit(int i)
    {
        using (var d = new ColorDialog { Color = sw[i].Value, FullOpen = true })
        {
            if (d.ShowDialog(this) != DialogResult.OK) return;
            Color[] c = Theme.Get(); c[i] = Color.FromArgb(255, d.Color); sw[i].Value = c[i];
            Theme.Apply(Theme.Name, c, main, this); dirty = true; Say("Preview only. Type a name and press Save theme to keep it.");
        }
    }
    void SaveAs()
    {
        string n = Theme.Clean(txt.Text);
        if (n == null) { Say("Type a name for the theme first."); return; }
        if (Theme.IsBuiltin(n)) { Say("That name belongs to a built-in theme. Pick another name."); return; }
        if (!Theme.Save(n, Theme.Get())) { Say("Could not write the theme file."); return; }
        Use(n, Theme.Get()); Say("Saved as " + n + ".txt in the themes folder.");
    }
    void Import()
    {
        using (var d = new OpenFileDialog { Title = "Import a theme", Filter = "Theme files (*.txt)|*.txt|All files (*.*)|*.*" })
        {
            if (d.ShowDialog(this) != DialogResult.OK) return;
            string n; Color[] c = Theme.ReadFile(d.FileName, out n);
            if (c == null) { Say("That is not a theme file (no key=#RRGGBB lines)."); return; }
            if (n == null) n = Theme.Clean(Path.GetFileNameWithoutExtension(d.FileName)); if (n == null) n = "Imported";
            if (Theme.IsBuiltin(n)) n += " (imported)";
            if (!Theme.Save(n, c)) { Say("Could not write the theme file."); return; }
            Use(n, c); Say("Imported " + n + ".");
        }
    }
    void Export()
    {
        using (var d = new SaveFileDialog { Title = "Export this theme", Filter = "Theme files (*.txt)|*.txt", FileName = Theme.Name + ".txt" })
        {
            if (d.ShowDialog(this) != DialogResult.OK) return;
            try { File.WriteAllText(d.FileName, Theme.Format(Theme.Name, Theme.Get())); Say("Exported to " + d.FileName); } catch { Say("Could not write that file."); }
        }
    }
}

class MainForm : Form
{
    readonly string modelPath;
    Dropdown cmbIn = new Dropdown(), cmbOut = new Dropdown();
    Slider trkDb = new Slider();
    Toggle chkBypass = new Toggle(), chkCpu = new Toggle(), chkClick = new Toggle(), chkKeys = new Toggle();
    ClickGate gate; GhostButton btnLearn = new GhostButton();
    Toggle chkPlugin = new Toggle(); Label capOut; bool pluginOn; float plugIn, plugOut; float[] pushedProfile, pushedVoice, voiceSaved; DateTime learnAsked;
    Toggle chkRoom = new Toggle(); float[] roomSaved; GhostButton btnForget = new GhostButton(); Toggle chkFree = new Toggle(); DateTime learnBegan;   // room profile: kept on disk, every Learn adds to it
    static string RoomFile { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Stillvoice", "room.profile"); } }   // the plugin writes the same file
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
        if (phase != 0) { lblStatus.ForeColor = Theme.Error; lblStatus.Text = "Wait for learning to finish, then reset."; holdStatusUntil = DateTime.UtcNow.AddSeconds(5); return; }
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
        l.SetBounds(x - 2, y, w + 2, 18); parent.Controls.Add(l); return l;   // a Label pads its text by 2 px: pull it left so it lines up with the card title
    }

    Card Section(string title, int x, int y, int w, int h)
    {
        var c = new Card { Title = title }; c.SetBounds(x, y, w, h); Controls.Add(c); return c;
    }

    // one settings row: the label fills the card's width, the switch sits at the right edge
    void Style(Control parent, Toggle c, string text, int y)
    {
        c.Text = text; c.BackColor = parent.BackColor; c.SetBounds(20, y, parent.Width - 36, 28); parent.Controls.Add(c);
    }

    static readonly Rectangle ChipRect = new Rectangle(684, 24, 96, 28);

    bool startHidden, exiting; Toggle chkTray = new Toggle(), chkStartup = new Toggle(); NotifyIcon tray;
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run", RunName = "Stillvoice";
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
    static bool LoadCloseToTray() { return Settings.Get("closeToTray", "0") == "1"; }
    static void SaveCloseToTray(bool on) { Settings.Set("closeToTray", on ? "1" : "0"); }
    protected override void SetVisibleCore(bool v)
    {   // started with --tray: stay hidden until the tray icon asks for the window
        if (startHidden) { v = false; if (!IsHandleCreated) CreateHandle(); }
        base.SetVisibleCore(v);
    }

    void ShowTrayMenu()
    {   // quick controls: same menu for left and right click
        var m = new ContextMenuStrip { Renderer = new MenuSkin(), BackColor = Theme.Panel, Font = Font, Padding = new Padding(0, 4, 0, 4) }; bool on = run || pluginOn;
        Theme.RoundMenu(m);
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
        Text = "Stillvoice"; ClientSize = new Size(800, 570); FormBorderStyle = FormBorderStyle.FixedSingle; MaximizeBox = false;
        Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);   // the logo embedded in the exe
        BackColor = Theme.Bg; ForeColor = Theme.Text; Font = new Font("Segoe UI", 9f); DoubleBuffered = true;
        // Layout: 20 px margins and card padding, 16 px between cards. Left column (400): devices, suppression, the main button. Right column (344): options.
        // Controls are added in reading order, which is also the tab order.
        // header: logo (painted), title, this app's resource use, Themes and Resources buttons, status chip (painted)
        var title = new Label { Text = "Stillvoice", Font = new Font("Segoe UI Semibold", 14f), ForeColor = Theme.Text, BackColor = Theme.Bg, AutoSize = false, TextAlign = ContentAlignment.MiddleLeft };
        title.SetBounds(60, 20, 120, 36); Controls.Add(title);
        lblRes.SetBounds(186, 29, 298, 18); lblRes.TextAlign = ContentAlignment.MiddleRight; lblRes.ForeColor = Theme.Muted; lblRes.BackColor = Theme.Bg; lblRes.Visible = false; Controls.Add(lblRes);
        var btnThemes = new GhostButton { Text = "Themes" }; btnThemes.SetBounds(492, 24, 88, 28);
        btnThemes.Click += delegate { using (var d = new ThemeDialog(this)) d.ShowDialog(this); };
        Controls.Add(btnThemes);
        lnkRes.Text = "Resources"; lnkRes.SetBounds(588, 24, 88, 28);
        lnkRes.Click += delegate { lblRes.Visible = !lblRes.Visible; lnkRes.On = lblRes.Visible; lnkRes.Invalidate(); if (lblRes.Visible) Resources(); };
        Controls.Add(lnkRes);

        var dev = Section("Devices", 20, 72, 400, 186);
        Cap(dev, "Microphone", 20, 44, 360, ContentAlignment.MiddleLeft); cmbIn.SetBounds(20, 64, 360, 36); dev.Controls.Add(cmbIn);
        capOut = Cap(dev, "Send cleaned audio to (the virtual cable input)", 20, 110, 360, ContentAlignment.MiddleLeft); cmbOut.SetBounds(20, 130, 360, 36); dev.Controls.Add(cmbOut);

        var sup = Section("Suppression", 20, 274, 400, 186);
        Cap(sup, "Noise reduction", 20, 50, 200, ContentAlignment.MiddleLeft);
        lblDb.SetBounds(220, 36, 162, 36); lblDb.TextAlign = ContentAlignment.MiddleRight; lblDb.ForeColor = Theme.Text; lblDb.BackColor = sup.BackColor; lblDb.Font = new Font("Segoe UI Semibold", 16f); sup.Controls.Add(lblDb);
        trkDb.SetBounds(20, 80, 360, 28); trkDb.Minimum = 6; trkDb.Maximum = 60; trkDb.Value = 30;
        trkDb.ValueChanged += delegate { ApplyDb(); }; sup.Controls.Add(trkDb);
        Cap(sup, "IN", 20, 124, 34, ContentAlignment.MiddleLeft).Font = Theme.Caps; barIn.SetBounds(60, 130, 320, 6); sup.Controls.Add(barIn);
        Cap(sup, "OUT", 20, 148, 34, ContentAlignment.MiddleLeft).Font = Theme.Caps; barOut.SetBounds(60, 154, 320, 6); sup.Controls.Add(barOut);

        btn.Text = "Start"; btn.SetBounds(20, 476, 400, 52); btn.Click += delegate { if (run) Stop(); else if (pluginOn) StopPlugin(); else if (chkPlugin.Checked) StartPlugin(); else Start(); }; Controls.Add(btn);

        var opt = Section("Options", 436, 72, 344, 456);
        opt.Group(46, "Clean-up");
        Style(opt, chkClick, "Mute mouse clicks", 64); chkClick.Checked = true; Style(opt, chkKeys, "Mute keyboard clicks", 94);
        Style(opt, chkBypass, "Bypass (hear the raw mic)", 124); Style(opt, chkCpu, "Use CPU instead of GPU", 154);
        opt.Group(202, "Room profile");
        Style(opt, chkRoom, "Use my room profile", 220); chkRoom.Enabled = false; chkRoom.CheckedChanged += delegate { if (den != null) den.UseRoom = chkRoom.Checked; };
        Style(opt, chkFree, "Learn in one 90 s step (off: 3 short steps)", 250); chkFree.Checked = true;
        btnLearn.Text = "Learn my environment"; btnLearn.SetBounds(20, 284, 180, 30); btnLearn.Click += delegate { StartLearning(); }; opt.Controls.Add(btnLearn);
        voiceSaved = LoadVoice(); roomSaved = LoadRoom(); if (roomSaved != null) { chkRoom.Enabled = true; chkRoom.Checked = true; }
        btnForget.Text = "Reset profile"; btnForget.SetBounds(208, 284, 116, 30); btnForget.Enabled = roomSaved != null || voiceSaved != null; btnForget.Click += delegate { ForgetRoom(); }; opt.Controls.Add(btnForget);
        opt.Group(334, "System");
        Style(opt, chkPlugin, PluginLink.Installed ? "Use the system plugin (Equalizer APO)" : "System plugin not installed", 352); chkPlugin.Enabled = PluginLink.Installed;
        chkPlugin.Checked = PluginLink.Installed; chkPlugin.CheckedChanged += delegate { ApplyMode(); };
        Style(opt, chkTray, "Close to tray", 382); chkTray.Checked = LoadCloseToTray(); chkTray.CheckedChanged += delegate { SaveCloseToTray(chkTray.Checked); };
        Style(opt, chkStartup, "Start with Windows (in tray)", 412); chkStartup.Checked = StartupOn(); chkStartup.CheckedChanged += delegate { SetStartup(chkStartup.Checked); };

        lblStatus.SetBounds(18, 538, 490, 18); lblStatus.AutoEllipsis = true; lblStatus.ForeColor = Theme.Muted; lblStatus.BackColor = Theme.Bg; lblStatus.UseMnemonic = false; Controls.Add(lblStatus);
        var btnCam = new GhostButton { Text = "Virtual camera" }; btnCam.SetBounds(516, 533, 116, 28);
        btnCam.Click += delegate { using (var d = new CameraDialog(this)) d.ShowDialog(this); };
        Controls.Add(btnCam);
        btnUpd.Text = "Check for updates"; btnUpd.SetBounds(640, 533, 140, 28); btnUpd.Click += delegate { if (upd != null && upd.Newer) InstallUpdate(); else CheckUpdate(true); }; Controls.Add(btnUpd);
        Updater.Cleanup();
        FillDevices(); ApplyDb();
        bool cable = false;
        foreach (var o in outs) if (o.FriendlyName.IndexOf("Cable Input", StringComparison.OrdinalIgnoreCase) >= 0 || o.FriendlyName.IndexOf("OSP Noise Suppressor Input", StringComparison.OrdinalIgnoreCase) >= 0) cable = true;
        if (!cable)
        {
            lblStatus.Text = "No virtual cable found. Click to get VB-Cable (free), install it, restart this app.";
            lblStatus.Cursor = Cursors.Hand; lblStatus.ForeColor = Theme.Accent;
            lblStatus.Click += delegate { if (lblStatus.Text.StartsWith("No virtual cable")) Process.Start("https://vb-audio.com/Cable/"); };
        }
        if (chkPlugin.Checked && PluginLink.IsOn()) EnterPluginRun();   // the plugin line is already in the config (left on by an earlier run): pick it up, Stop turns it off
        ApplyMode();
        ui.Interval = 80; ui.Tick += delegate { Tick(); }; ui.Start();
        tray = new NotifyIcon { Icon = Icon, Text = "Stillvoice", Visible = true };   // tray icon while the app is open
        tray.MouseUp += delegate(object s, MouseEventArgs a) { if (a.Button == MouseButtons.Left || a.Button == MouseButtons.Right) ShowTrayMenu(); };
        tray.DoubleClick += delegate { ShowFromTray(); };
        FormClosing += delegate(object s, FormClosingEventArgs e)
        {
            if (chkTray.Checked && !exiting && e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; Hide(); return; }   // close to tray: keep running
            tray.Visible = false; tray.Dispose(); Stop(); CameraDialog.Cam.Stop(); if (pluginOn) StopPlugin(); foreach (var c in gpuCounters.Values) c.Dispose(); gpuCounters.Clear(); };
        Shown += delegate { ActiveControl = null; };   // no focus ring until the keyboard is used
    }

    // ---- updates: see Updater.cs. The startup check is silent unless a newer release exists; installing always asks first.
    GhostButton btnUpd = new GhostButton(); UpdateInfo upd; bool updBusy, updAsked;
    void UI(Action a) { try { BeginInvoke(a); } catch (InvalidOperationException) { } }   // the window may be closing
    void Say(string t, Color c) { lblStatus.ForeColor = c; lblStatus.Text = t; holdStatusUntil = DateTime.UtcNow.AddSeconds(10); }

    void CheckUpdate(bool manual)
    {
        if (updBusy) return; updBusy = true; btnUpd.Enabled = false;
        if (manual) Say("Checking for updates...", Theme.Muted);
        ThreadPool.QueueUserWorkItem(delegate
        {
            var u = Updater.Check(Updater.Http, Updater.Current);
            UI(delegate
            {
                updBusy = false; btnUpd.Enabled = true; upd = u;
                if (u.Newer) { btnUpd.Text = "Update to " + u.Tag; btnUpd.On = true; Say("Stillvoice " + u.Tag + " is available. Click Update to install it.", Theme.Text); }
                else if (u.Error != null) { if (manual) Say(u.Error, Theme.Error); }
                else if (manual) Say("You have the latest version (" + Updater.Current + ").", Theme.Text);
            });
        });
    }

    void InstallUpdate()
    {
        if (updBusy || MessageBox.Show(this, "Install Stillvoice " + upd.Tag + " now? The app closes and opens again when it is done.", "Update", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
        updBusy = true; btnUpd.Enabled = false; var u = upd; Say("Downloading " + u.Tag + "...", Theme.Muted);
        ThreadPool.QueueUserWorkItem(delegate
        {
            string path, err = Updater.Download(u, delegate(string url, string p)
            {
                int last = -1;
                Updater.Fetch(url, p, delegate(int pct) { if (pct != last) { last = pct; UI(delegate { Say("Downloading " + u.Tag + "... " + pct + "%", Theme.Muted); }); } });
            }, Updater.UpdateDir, out path);
            if (err == null)
            {
                try
                {
                    UI(delegate { Say("Installing " + u.Tag + "...", Theme.Muted); });
                    using (var pr = Updater.Launch(path)) { pr.WaitForExit(); err = pr.ExitCode == 0 ? "Updated. If this window is still the old version, close and reopen the app." : "The installer stopped (code " + pr.ExitCode + "). Nothing was changed."; }   // on success the installer has closed this app already
                }
                catch (Exception e) { err = "Could not start the installer: " + e.Message; }
            }
            UI(delegate { updBusy = false; btnUpd.Enabled = true; Say(err, err.StartsWith("Updated") ? Theme.Text : Theme.Error); });
        });
    }

    void ShowFromTray() { startHidden = false; if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal; Show(); Activate(); }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Theme.Chrome(this);
        if (!updAsked) { updAsked = true; if (Settings.Get("checkUpdates", "1") != "0") CheckUpdate(false); }   // also runs when started hidden in the tray
    }

    protected override void OnPaint(PaintEventArgs e)
    {   // the logo and the status chip (accent "ACTIVE" with a glowing dot while the app or the plugin is cleaning the mic)
        base.OnPaint(e); var g = e.Graphics; g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        g.DrawIcon(Icon, new Rectangle(20, 22, 32, 32));
        bool active = run || pluginOn; string t = active ? "Active" : "Idle"; var chip = new Rectangle(ChipRect.X, ChipRect.Y, ChipRect.Width - 1, ChipRect.Height - 1);
        using (var b = new SolidBrush(active ? Theme.Mix(Theme.Bg, Theme.Accent, 0.2) : Theme.Card)) Theme.Fill(g, b, chip, 28);
        if (!active) using (var p = new Pen(Theme.Hairline)) Theme.Stroke(g, p, chip, 28);
        int tw = Theme.SpacedWidth(g, t, Theme.Caps, 1), x = ChipRect.X + (ChipRect.Width - tw - 13) / 2;
        if (active) using (var b = new SolidBrush(Color.FromArgb(70, Theme.Accent))) g.FillEllipse(b, x - 3, ChipRect.Y + 7, 14, 14);
        using (var b = new SolidBrush(active ? Theme.Accent : Theme.Muted)) g.FillEllipse(b, x, ChipRect.Y + 10, 8, 8);
        Theme.Spaced(g, t, Theme.Caps, x + 13, ChipRect.Y + 8, active ? Theme.Text : Theme.Muted, 1);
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
        if (!PluginLink.Apply(true)) { lblStatus.ForeColor = Theme.Error; lblStatus.Text = "Cancelled or failed. Nothing changed."; holdStatusUntil = DateTime.UtcNow.AddSeconds(8); return; }
        EnterPluginRun(); lblStatus.ForeColor = Theme.Muted; lblStatus.Text = "Plugin on. Apps hear the cleaned mic after they reopen it."; holdStatusUntil = DateTime.UtcNow.AddSeconds(8);
    }

    void EnterPluginRun()
    {
        pluginOn = true; PluginLink.ControlOpen(); PluginLink.PushProfile(roomSaved ?? new float[513]); pushedProfile = roomSaved; PluginLink.PushVoice(voiceSaved ?? new float[513]); pushedVoice = voiceSaved; ApplyMode();   // no file = no profile: clear whatever the plugin restored, or its next Learn merges a reset profile back
    }

    bool StopPlugin()
    {
        lblStatus.ForeColor = Theme.Muted; lblStatus.Text = "Waiting for Windows permission..."; lblStatus.Refresh();
        if (!PluginLink.Apply(false)) { lblStatus.ForeColor = Theme.Error; lblStatus.Text = "Cancelled or failed. The plugin is still on."; holdStatusUntil = DateTime.UtcNow.AddSeconds(8); return false; }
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
        catch (Exception e) { Stop(); lblStatus.ForeColor = Theme.Error; lblStatus.Text = "Start failed: " + e.Message; }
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
        if (!run || gate == null) { lblStatus.ForeColor = Theme.Error; lblStatus.Text = "Press Start first, then learn."; return; }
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
                    phase = 0; btnLearn.On = false; btnLearn.Text = "Learn my environment"; lblStatus.ForeColor = Theme.Error;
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
                    lblStatus.ForeColor = (r & 7) == 7 ? Theme.Text : Theme.Error;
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
            lblStatus.ForeColor = (ok1 && ok2) ? Theme.Text : Theme.Error; lblStatus.Text = m1 + " " + m2 + " " + m3; holdStatusUntil = DateTime.UtcNow.AddSeconds(10);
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
        if (err != null) { string e = err; err = null; Stop(); lblStatus.ForeColor = Theme.Error; lblStatus.Text = "Stopped: " + e; return; }
        if (run && den != null && DateTime.UtcNow > holdStatusUntil) { lblStatus.ForeColor = Theme.Muted; lblStatus.Text = den.DeviceInfo + " · " + den.LastMs.ToString("F1") + " ms / 10 ms audio"; }
        else if (lblStatus.Text == "") lblStatus.Text = "Idle";
    }

    static string Db(float peak) { return peak < 0.0005f ? "silent" : (20 * Math.Log10(peak)).ToString("F0") + " dB"; }

    static int Meter(float peak) { return peak < 0.0005f ? 0 : (int)Math.Max(0, Math.Min(100, 100 + 20 * Math.Log10(peak) * 100 / 60)); }
}
