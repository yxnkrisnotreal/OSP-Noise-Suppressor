using System;
using System.Diagnostics;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Text;

// Connects the app to the OSP VST3 plugin that runs inside Equalizer APO: switches its config line on/off (needs administrator rights, so the
// app starts a copy of itself with "--plugin on|off" through a UAC prompt) and reads the plugin's two level numbers (no audio).
static class PluginLink
{
    const string Cfg = @"C:\Program Files\EqualizerAPO\config\config.txt";
    const string Marker = "OSP Noise Suppressor.vst3";
    const string Rel = @"OSP Noise Suppressor.vst3\Contents\x86_64-win\OSP Noise Suppressor.vst3";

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
                if (t.StartsWith("VSTPlugin:", StringComparison.OrdinalIgnoreCase) && t.IndexOf(Marker, StringComparison.OrdinalIgnoreCase) >= 0) return true;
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
                if (raw.IndexOf(Marker, StringComparison.OrdinalIgnoreCase) >= 0 || raw.Trim() == "# OSP Noise Suppressor" || raw.Trim() == "# OSP test") continue;
                keep.Append(raw).Append("\r\n");
            }
            string text = keep.ToString().TrimEnd('\r', '\n') + "\r\n";
            if (on) text += "# OSP Noise Suppressor\r\nVSTPlugin: Library \"" + Plugin + "\"\r\n";
            File.WriteAllText(Cfg, text, new UTF8Encoding(false));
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

    // false when the plugin is not currently processing audio (no app is using the microphone, or it is switched off)
    public static bool ReadLevels(out float inPeak, out float outPeak)
    {
        inPeak = outPeak = 0;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                if (view == null) { map = MemoryMappedFile.OpenExisting("Local\\OSPNoiseSuppressorLevels", MemoryMappedFileRights.Read); view = map.CreateViewAccessor(0, 12, MemoryMappedFileAccess.Read); }
                uint tick = view.ReadUInt32(8);
                if (unchecked((uint)Environment.TickCount - tick) < 1000) { inPeak = view.ReadSingle(0); outPeak = view.ReadSingle(4); return true; }
            }
            catch { }
            Close();   // stale: the plugin may have restarted with a new block, so look it up again once
        }
        return false;
    }

    static void Close()
    {
        if (view != null) { view.Dispose(); view = null; }
        if (map != null) { map.Dispose(); map = null; }
    }
}
