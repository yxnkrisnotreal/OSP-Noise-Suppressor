using System;
using System.Diagnostics;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Text;

// Connects the app to the Stillvoice VST3 plugin that runs inside Equalizer APO: switches its config line on/off (needs administrator rights, so the
// app starts a copy of itself with "--plugin on|off" through a UAC prompt) and reads the plugin's two level numbers (no audio).
static class PluginLink
{
    const string Cfg = @"C:\Program Files\EqualizerAPO\config\config.txt";
    const string Marker = "Stillvoice.vst3", OldMarker = "OSP Noise Suppressor.vst3";   // OldMarker: the plugin file name before the rename
    const string Rel = @"Stillvoice.vst3\Contents\x86_64-win\Stillvoice.vst3";

    // the installer puts the plugin in the app folder (vst3\); a hand-built one may sit in the shared VST3 folder
    static string Plugin
    {
        get
        {
            string own = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "vst3", Rel);
            return File.Exists(own) ? own : Path.Combine(@"C:\Program Files\Common Files\VST3", Rel);
        }
    }

    public static bool Installed { get { return File.Exists(Cfg) && File.Exists(Plugin); } }

    public static bool IsOn()
    {
        try
        {
            foreach (string l in File.ReadAllLines(Cfg))
            {
                string t = l.TrimStart();
                if (t.StartsWith("VSTPlugin:", StringComparison.OrdinalIgnoreCase) && (t.IndexOf(Marker, StringComparison.OrdinalIgnoreCase) >= 0 || t.IndexOf(OldMarker, StringComparison.OrdinalIgnoreCase) >= 0)) return true;
            }
        }
        catch { }
        return false;
    }

    // Runs elevated (called as "--plugin on|off"): rewrites config.txt without our line, then appends it again when switching on.
    public static int Edit(bool on)
    {
        try
        {
            var keep = new StringBuilder();
            foreach (string raw in File.ReadAllText(Cfg).Replace("\r\n", "\n").Split('\n'))
            {
                if (raw.IndexOf(Marker, StringComparison.OrdinalIgnoreCase) >= 0 || raw.IndexOf(OldMarker, StringComparison.OrdinalIgnoreCase) >= 0 || raw.Trim() == "# Stillvoice" || raw.Trim() == "# OSP Noise Suppressor" || raw.Trim() == "# OSP test") continue;
                keep.Append(raw).Append("\r\n");
            }
            string text = keep.ToString().TrimEnd('\r', '\n') + "\r\n";
            if (on) text += "# Stillvoice\r\nVSTPlugin: Library \"" + Plugin + "\"\r\n";
            // write a temp file and swap it in: Equalizer APO reloads on every change, and a failed write must never leave the config cut short
            string tmp = Cfg + ".osp-tmp";
            try { File.WriteAllText(tmp, text, new UTF8Encoding(false)); File.Replace(tmp, Cfg, null); }
            finally { try { if (File.Exists(tmp)) File.Delete(tmp); } catch { } }
            return 0;
        }
        catch { return 1; }
    }

    // Asks Windows for administrator rights (UAC) and waits for the helper copy to finish. False if refused or failed.
    public static bool Apply(bool on)
    {
        try
        {
            var psi = new ProcessStartInfo(Process.GetCurrentProcess().MainModule.FileName, "--plugin " + (on ? "on" : "off")) { Verb = "runas", UseShellExecute = true, WindowStyle = ProcessWindowStyle.Hidden };
            using (var p = Process.Start(psi)) { p.WaitForExit(); if (p.ExitCode != 0) return false; }
            return IsOn() == on;
        }
        catch { return false; }   // includes the user clicking No on the UAC prompt
    }

    // ---- levels written by the plugin: float in, float out, uint tick (GetTickCount of the last audio block) ----
    static MemoryMappedFile map; static MemoryMappedViewAccessor view;
    public static uint LearnPhase, LearnResult;   // the plugin's own learning step (0 idle, 1 quiet, 2 voice, 3 keyboard) and what worked (bit 1 room, 2 voice, 4 keyboard)

    // false when the plugin is not currently processing audio (no app is using the microphone, or it is switched off)
    public static bool ReadLevels(out float inPeak, out float outPeak)
    {
        inPeak = outPeak = 0;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                if (view == null) { map = MemoryMappedFile.OpenExisting("Local\\StillvoiceLevels", MemoryMappedFileRights.Read); view = map.CreateViewAccessor(0, 20, MemoryMappedFileAccess.Read); }
                uint tick = view.ReadUInt32(8);
                if (unchecked((uint)Environment.TickCount - tick) < 1000) { inPeak = view.ReadSingle(0); outPeak = view.ReadSingle(4); LearnPhase = view.ReadUInt32(12); LearnResult = view.ReadUInt32(16); return true; }
            }
            catch { }
            Close();   // stale: the plugin may have restarted with a new block, so look it up again once
        }
        LearnPhase = LearnResult = 0;   // not live: a step read earlier must not look current (a restarted plugin starts idle)
        return false;
    }

    // ---- settings the app sends to the plugin (same layout as AppControl in plugin.cpp): reduceDb 0, flags 4 (1 mouse, 2 keys, 4 room, 8 one-step learning),
    // keySens 8, keyHold 12, learnSeq 16, profileSeq 20, magic 24, profile[513] 28 ----
    const int CtlSize = 2084 + 513 * 4; const uint CtlMagic = 0x4F535031;
    static MemoryMappedFile cmap; static MemoryMappedViewAccessor cview;

    // Creates (or re-opens, if the plugin still holds the last one) the block the plugin watches.
    public static void ControlOpen()
    {
        if (cview != null) return;
        cmap = MemoryMappedFile.CreateOrOpen("Local\\StillvoiceControl", CtlSize);
        cview = cmap.CreateViewAccessor(0, CtlSize);
        if (cview.ReadUInt32(24) != CtlMagic) cview.Write(24, CtlMagic);
    }

    public static void ControlClose()
    {
        if (cview != null) { cview.Dispose(); cview = null; }
        if (cmap != null) { cmap.Dispose(); cmap = null; }
    }

    public static void Push(float reduceDb, bool mouse, bool keys, bool room, bool freeLearn, float keySens, int keyHold)
    {
        if (cview == null) return;
        cview.Write(0, reduceDb); cview.Write(4, (uint)((mouse ? 1 : 0) | (keys ? 2 : 0) | (room ? 4 : 0) | (freeLearn ? 8 : 0))); cview.Write(8, keySens); cview.Write(12, keyHold);
    }

    public static void PushProfile(float[] p)
    {
        if (cview == null || p == null || p.Length != 513) return;
        for (int i = 0; i < 513; i++) cview.Write(28 + i * 4, p[i]);
        cview.Write(20, cview.ReadUInt32(20) + 1);   // last, so the plugin never reads a half-written profile
    }

    public static void PushVoice(float[] p)
    {
        if (cview == null || p == null || p.Length != 513) return;
        for (int i = 0; i < 513; i++) cview.Write(2084 + i * 4, p[i]);
        cview.Write(2080, cview.ReadUInt32(2080) + 1);
    }

    public static void RequestLearn() { if (cview != null) cview.Write(16, cview.ReadUInt32(16) + 1); }

    static void Close()
    {
        if (view != null) { view.Dispose(); view = null; }
        if (map != null) { map.Dispose(); map = null; }
    }
}
