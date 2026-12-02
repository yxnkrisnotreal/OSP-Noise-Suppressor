using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

// Stillvoice installer. Per-user (no admin) for the app itself: copies it to %LOCALAPPDATA%\Programs, downloads and
// verifies Microsoft's NSNet2 models, adds a Start Menu shortcut and an "Apps & features" uninstall entry.
// Optionally (checkbox, off in silent mode unless /VBCABLE) it also fetches VB-Audio's official VB-Cable pack from vb-audio.com,
// checks its SHA-256 and publisher, and opens VB-Audio's own setup (which asks for administrator rights itself).
// Usage: Setup.exe [/S] [/RUN] [/VBCABLE] [/D=dir]   install (/S = silent, /RUN = start the app afterwards, /D = install folder, must be last)
//        Setup.exe /VBCHECK                   test only: download + verify + unpack the VB-Cable pack, write vbcheck.txt, install nothing
//        Uninstall.exe /uninstall [/S]        remove the app (VB-Cable is shared with other programs, so it is left alone)
static class Setup
{
    public const string Version = "1.8.0", AppName = "Stillvoice", Brand = "Stillvoice", OldName = "OSP Noise Suppressor", OldExe = "OSP-Noise-Suppressor.exe", Exe = "Stillvoice.exe", UnKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\Stillvoice";
    const string VbUrl = "https://download.vb-audio.com/Download_CABLE/VBCABLE_Driver_Pack46.zip", VbSha = "BC44E8974191A5A2427D6C979E2DAB08DBB09925F3F435DFA2F0BA3E45B6EB90", VbSetup = "VBCABLE_Setup_x64.exe", VbSetupSha = "734C35DFA6D98F48782A451633CEB471166EC70D60482FD89A1123D0EE3C4F41";
    static readonly string[][] Models =
    {   // file, url, pinned SHA-256 (same pins as the app itself)
        new[] { "nsnet2-20ms-48k-baseline.onnx", "https://raw.githubusercontent.com/microsoft/DNS-Challenge/v4dnschallenge_ICASSP2022/NSNet2-baseline/nsnet2-20ms-48k-baseline.onnx", "E7386855E8CB99B8B502EEDB891A243E8746C019B6D29327633E2344CA520453" },
        new[] { "nsnet2-20ms-baseline.onnx", "https://raw.githubusercontent.com/microsoft/DNS-Challenge/icassp2021-final/NSNet2-baseline/nsnet2-20ms-baseline.onnx", "88429B6253600BE840AB816F46F466811D20078142FB12BFF8CAFE2B27BD4CA9" },
    };
    const string PluginDir = @"vst3\Stillvoice.vst3\Contents\x86_64-win", PluginFile = "Stillvoice.vst3", EqCfg = @"C:\Program Files\EqualizerAPO\config\config.txt";
    public static string PluginNote;
    static readonly string[] Payload = { Exe, "NAudio.Core.dll", "NAudio.Wasapi.dll" };
    static string OldStartMenuLink { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), OldName + ".lnk"); } }   // the shortcut from before the Stillvoice rename
    static string StartMenuLink { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), Brand + ".lnk"); } }
    public static string VbNote;            // set when the optional VB-Cable step ran (success or why it didn't finish)
    public static bool NeedsRestart;

    // Authenticode check done by Windows itself (timestamp-aware, offline): does the signature match this exact file?
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] struct WtFile { public int cb; public string path; public IntPtr hFile, pSubject; }
    [StructLayout(LayoutKind.Sequential)] struct WtData { public int cb; public IntPtr pPolicy, pSip; public int ui, revoke, choice; public IntPtr pFile; public int state; public IntPtr hState, pUrl; public int flags, uiCtx; public IntPtr pSigSettings; }
    [DllImport("wintrust.dll", ExactSpelling = true)] static extern uint WinVerifyTrust(IntPtr hwnd, [MarshalAs(UnmanagedType.LPStruct)] Guid action, ref WtData data);
    static bool SignatureValid(string file)
    {
        var f = new WtFile { cb = Marshal.SizeOf(typeof(WtFile)), path = file }; IntPtr pf = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(WtFile)));
        try
        {
            Marshal.StructureToPtr(f, pf, false);
            var d = new WtData { cb = Marshal.SizeOf(typeof(WtData)), ui = 2 /* none */, revoke = 0, choice = 1 /* file */, pFile = pf, flags = 0x10 /* cache-only URL retrieval: no network */ };
            return WinVerifyTrust(IntPtr.Zero, new Guid("00AAC56B-CD44-11d0-8CC2-00C04FC295EE"), ref d) == 0;
        }
        finally { Marshal.FreeHGlobal(pf); }
    }

    // VB-Cable registers this driver service (the .sys itself lives in the driver store, so its file can't be checked)
    public static bool VbCableInstalled { get { using (var k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\VBAudioVACMME")) return k != null; } }

    [STAThread]
    static int Main(string[] args)
    {
        bool silent = false, uninstall = false, vb = false, vbCheck = false, run = false; string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Programs\" + AppName);
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            if (a.Equals("/S", StringComparison.OrdinalIgnoreCase)) silent = true;
            else if (a.Equals("/uninstall", StringComparison.OrdinalIgnoreCase)) uninstall = true;
            else if (a.Equals("/VBCABLE", StringComparison.OrdinalIgnoreCase)) vb = true;
            else if (a.Equals("/VBCHECK", StringComparison.OrdinalIgnoreCase)) vbCheck = true;
            else if (a.Equals("/RUN", StringComparison.OrdinalIgnoreCase)) run = true;   // used by the in-app updater: start the app when done
            else if (a.StartsWith("/D=", StringComparison.OrdinalIgnoreCase))   // like NSIS: /D= takes the rest of the line, so folders with spaces work unquoted
            {
                dir = string.Join(" ", args, i, args.Length - i).Substring(3).Trim('"'); break;
            }
        }
        ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072;   // TLS 1.2 (the .NET Framework default can be older)
        if (uninstall) return Uninstall(silent, Path.GetDirectoryName(Application.ExecutablePath));
        if (vbCheck)
        {
            string root, setup; List<FileStream> holds; string err = FetchVb(delegate(string s, int p) { }, out root, out setup, out holds);
            foreach (var h in holds) h.Dispose();
            File.WriteAllText(Path.Combine(Path.GetDirectoryName(Application.ExecutablePath), "vbcheck.txt"), err == null ? "OK " + setup : "FAIL " + err);
            if (root != null) try { Directory.Delete(root, true); } catch { }
            return err == null ? 0 : 1;
        }
        if (silent) { string err = Install(dir, vb, delegate(string s, int p) { }); if (err != null) { Console.Error.WriteLine(err); return 1; } if (run) try { Process.Start(Path.Combine(dir, Exe)); } catch { } return 0; }
        Application.EnableVisualStyles();
        Application.Run(new SetupForm(dir));
        return 0;
    }

    // returns null on success, else a message. Re-running is safe: finished downloads are skipped.
    public static string Install(string dir, bool vb, Action<string, int> progress)
    {
        try
        {
            // Keep the running OSP install and all its launch paths intact until the new models are ready.
            PrepareModels(dir, LegacyDirectory, Models, delegate(int i, string tmp)
            {
                int baseP = 4 + i * 30;
                string message = "Downloading " + Models[i][0] + "...";
                progress(message, baseP);
                using (var wc = new WebClient())
                {
                    wc.DownloadProgressChanged += delegate(object sender, DownloadProgressChangedEventArgs e)
                    {
                        progress(message + " " + e.ProgressPercentage + "%", baseP + e.ProgressPercentage * 28 / 100);
                    };
                    wc.DownloadFileTaskAsync(Models[i][1], tmp).Wait();
                }
            });
            progress("Closing the app if it is running...", 65);
            foreach (var p in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(Exe))) { try { p.Kill(); p.WaitForExit(3000); } catch { } }
            foreach (var p in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(OldExe))) { try { p.Kill(); p.WaitForExit(3000); } catch { } }
            progress("Copying files...", 68);
            var asm = Assembly.GetExecutingAssembly();
            foreach (string f in Payload)
                using (var rs = asm.GetManifestResourceStream(f)) using (var fs = File.Create(Path.Combine(dir, f))) rs.CopyTo(fs);
            string target = Path.Combine(dir, Exe);
            progress("Adding the plugin...", 76);
            try
            {   // the VST3 plugin for Equalizer APO sits in the app folder with its own copy of the model; the app's switch turns it on
                string pdir = Path.Combine(dir, PluginDir); Directory.CreateDirectory(pdir);
                using (var rs = asm.GetManifestResourceStream("Stillvoice-plugin.vst3"))
                {
                    if (rs == null) goto noPlugin;   // this installer was built without the plugin
                    using (var fs = File.Create(Path.Combine(pdir, PluginFile))) rs.CopyTo(fs);
                }
                File.Copy(Path.Combine(dir, Models[0][0]), Path.Combine(pdir, Models[0][0]), true);
            }
            catch (IOException) { PluginNote = "The plugin was in use, so it was not updated: switch it off in the app and run the installer again."; }
            noPlugin:
            progress("Adding shortcut...", 78);
            Type sh = Type.GetTypeFromProgID("WScript.Shell"); object shell = Activator.CreateInstance(sh);
            object lnk = sh.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { StartMenuLink });
            Type lt = lnk.GetType();
            lt.InvokeMember("TargetPath", BindingFlags.SetProperty, null, lnk, new object[] { target });
            lt.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, lnk, new object[] { dir });
            lt.InvokeMember("IconLocation", BindingFlags.SetProperty, null, lnk, new object[] { target + ",0" });
            lt.InvokeMember("Save", BindingFlags.InvokeMethod, null, lnk, null);
            progress("Registering...", 79);
            string un = Path.Combine(dir, "Uninstall.exe"); File.Copy(Application.ExecutablePath, un, true);
            using (var k = Registry.CurrentUser.CreateSubKey(UnKey))
            {
                k.SetValue("DisplayName", Brand); k.SetValue("DisplayVersion", Version); k.SetValue("Publisher", "yxnkrisnotreal");
                k.SetValue("InstallLocation", dir); k.SetValue("DisplayIcon", target); k.SetValue("UninstallString", "\"" + un + "\" /uninstall");
                k.SetValue("URLInfoAbout", "https://github.com/yxnkrisnotreal/Stillvoice"); k.SetValue("NoModify", 1, RegistryValueKind.DWord); k.SetValue("NoRepair", 1, RegistryValueKind.DWord);
            }
            MigrateOld(dir);
            try { if (File.Exists(OldStartMenuLink)) File.Delete(OldStartMenuLink); } catch { }
            // the app is fully installed at this point; the virtual microphone is a bonus, so its problems are a note, not a failure
            if (vb) VbNote = InstallVb(progress);
            progress("Done.", 100); return null;
        }
        catch (Exception e) { return e.InnerException != null ? e.InnerException.Message : e.Message; }
    }

    // Download VB-Audio's pack, check it, unpack it. Returns null on success (setup = path of its setup program), else a message. The caller deletes root.
    static string FetchVb(Action<string, int> progress, out string root, out string setup, out List<FileStream> holds)
    {
        setup = null; holds = new List<FileStream>(); string folder = root = Path.Combine(Path.GetTempPath(), "OSP-VBCable-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(folder); string zip = Path.Combine(folder, "pack.zip");
            using (var wc = new WebClient()) { wc.DownloadProgressChanged += delegate(object s, DownloadProgressChangedEventArgs e) { progress("Downloading VB-Cable... " + e.ProgressPercentage + "%", 80 + e.ProgressPercentage * 8 / 100); }; wc.DownloadFileTaskAsync(VbUrl, zip).Wait(); }
            if (Sha(zip) != VbSha) return "The VB-Cable download did not match the version this installer knows (VB-Audio may have updated it). Install it yourself from https://vb-audio.com/Cable/.";
            string x = Path.Combine(folder, "x"); ZipFile.ExtractToDirectory(zip, x);
            setup = Path.Combine(x, VbSetup);
            if (!File.Exists(setup)) return "The VB-Cable pack did not contain its setup program.";
            // Lock every unpacked file against writes and deletes until VB-Audio's setup has finished, then check the setup program:
            // its own pinned hash, and a real Authenticode check by Windows. (Same-user programs can still drop a new file next to it;
            // that cannot be fully closed without an elevated helper. The UAC prompt shows the publisher.)
            foreach (string f in Directory.GetFiles(x, "*", SearchOption.AllDirectories)) holds.Add(new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.Read));
            if (Sha(setup) != VbSetupSha) return "The VB-Cable setup program did not match the known file, so it was not run.";
            if (!SignatureValid(setup)) return "The VB-Cable setup program's signature did not verify, so it was not run.";
            return null;
        }
        catch (Exception e) { return e.InnerException != null ? e.InnerException.Message : e.Message; }
    }

    static string InstallVb(Action<string, int> progress)
    {
        if (VbCableInstalled) return "VB-Cable was already installed.";
        progress("Getting VB-Cable from vb-audio.com...", 80);
        string root, setup; List<FileStream> holds; string err = FetchVb(progress, out root, out setup, out holds);
        bool exited = true;
        try
        {
            if (err != null) return "VB-Cable was not installed: " + err;
            progress("Waiting for VB-Cable's own setup (click Install Driver there)...", 90);
            try
            {
                var p = Process.Start(new ProcessStartInfo(setup) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(setup) });   // its manifest asks for administrator rights
                exited = p.WaitForExit(10 * 60 * 1000);   // VB-Audio's setup needs a click, so never wait forever
                if (!exited) return "VB-Cable setup is still open. Finish it there, then restart Windows.";
            }
            catch (System.ComponentModel.Win32Exception e) { return e.NativeErrorCode == 1223 ? "VB-Cable setup was cancelled. You can install it later from https://vb-audio.com/Cable/." : "Could not start VB-Cable setup: " + e.Message; }
            if (!VbCableInstalled) return "VB-Cable setup did not finish. You can install it later from https://vb-audio.com/Cable/.";
            NeedsRestart = true; return "VB-Cable installed.";
        }
        finally { if (exited) { foreach (var h in holds) h.Dispose(); if (root != null) try { Directory.Delete(root, true); } catch { } } }
    }

    static int Uninstall(bool silent, string exeDir)
    {
        // Only ever touch the folder this program installed into: it must be the registered install location and hold the app.
        string loc = null; using (var k = Registry.CurrentUser.OpenSubKey(UnKey)) { if (k != null) loc = k.GetValue("InstallLocation") as string; }
        string dir = Path.GetFullPath(exeDir).TrimEnd('\\');
        if (loc == null || !string.Equals(Path.GetFullPath(loc).TrimEnd('\\'), dir, StringComparison.OrdinalIgnoreCase) || !File.Exists(Path.Combine(dir, Exe)))
        {
            if (!silent) MessageBox.Show("Nothing was removed. Run Uninstall from Settings, Apps, Installed apps (it must run from the install folder).", Brand, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return 1;
        }
        if (!silent && MessageBox.Show("Remove " + Brand + " from this PC?\n\n(VB-Cable, if you installed it, is left in place because other programs may use it.)", Brand, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return 1;
        foreach (var p in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(Exe))) { try { p.Kill(); p.WaitForExit(3000); } catch { } }
        // the plugin: if our line is still in Equalizer APO's config (app killed or closed while on), take it out first, while the app is still
        // here: its own "--plugin off" helper does that edit with administrator rights (Windows asks). Without that, Equalizer APO would point at deleted files.
        string note = "";
        if (PluginLineOn())
        {
            try { using (var p = Process.Start(new ProcessStartInfo(Path.Combine(dir, Exe), "--plugin off") { Verb = "runas", UseShellExecute = true })) p.WaitForExit(); } catch { }   // No on the UAC prompt lands here
            if (PluginLineOn()) note = "\n\nThe plugin line is still in Equalizer APO's config (" + EqCfg + "), so the plugin files were left in place. Remove the line with \"" + PluginFile + "\" from that file (as administrator), then delete " + Path.Combine(dir, "vst3") + ".";
        }
        try { if (File.Exists(StartMenuLink)) File.Delete(StartMenuLink); if (File.Exists(OldStartMenuLink)) File.Delete(OldStartMenuLink); } catch { }
        Registry.CurrentUser.DeleteSubKeyTree(UnKey, false);
        using (var rk = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true)) { if (rk != null) rk.DeleteValue(AppName, false); rk.DeleteValue(OldName, false); }   // the app's "Start with Windows" entry
        // delete only the files this installer wrote (plus the test log), never the whole folder
        var ours = new List<string>(Payload); foreach (var m in Models) { ours.Add(m[0]); ours.Add(m[0] + ".part"); } ours.Add("selftest.txt");
        foreach (string f in ours) try { File.Delete(Path.Combine(dir, f)); } catch { }
        string pd = Path.Combine(dir, PluginDir);
        if (note == "")
        {
            foreach (string f in new[] { PluginFile, Models[0][0] }) try { File.Delete(Path.Combine(pd, f)); } catch { }
            for (string d = pd; d.Length > dir.Length; d = Path.GetDirectoryName(d)) try { Directory.Delete(d); } catch { break; }
        }
        // this exe is the running Uninstall.exe, so a helper removes it afterwards, then the folder only if nothing else is in it
        Process.Start(new ProcessStartInfo("cmd.exe", "/c ping 127.0.0.1 -n 3 >nul & del /f /q \"" + Path.Combine(dir, "Uninstall.exe") + "\" & rd \"" + dir + "\"") { CreateNoWindow = true, UseShellExecute = false });
        if (!silent) MessageBox.Show(Brand + " was removed." + note, Brand, MessageBoxButtons.OK, MessageBoxIcon.Information);
        return 0;
    }

    static string LegacyDirectory
    {
        get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Programs\" + OldName); }
    }

    // Keep partial files local to the destination volume and promote only a verified model.
    static void PrepareModels(string dir, string legacyDir, string[][] models, Action<int, string> download)
    {
        Directory.CreateDirectory(dir);
        for (int i = 0; i < models.Length; i++)
        {
            string filename = models[i][0], digest = models[i][2];
            string path = Path.Combine(dir, filename);
            if (ModelMatches(path, digest)) continue;

            string tmp = path + "." + Guid.NewGuid().ToString("N") + ".part";
            try
            {
                if (!TryStageLegacyModel(Path.Combine(legacyDir, filename), tmp, digest))
                {
                    // The failed legacy copy may have left partial data. Never pass that to the downloader.
                    File.Delete(tmp);
                    download(i, tmp);
                    if (!ModelMatches(tmp, digest))
                        throw new InvalidDataException("The downloaded model failed its integrity check, so it was discarded. Run the installer again.");
                }

                if (File.Exists(path)) File.Replace(tmp, path, null);
                else File.Move(tmp, path);
            }
            finally
            {
                try { File.Delete(tmp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }
    }

    static bool ModelMatches(string path, string digest)
    {
        return File.Exists(path) && string.Equals(Sha(path), digest, StringComparison.OrdinalIgnoreCase);
    }

    static bool TryStageLegacyModel(string source, string tmp, string digest)
    {
        try
        {
            if (!File.Exists(source)) return false;
            File.Copy(source, tmp);
            return ModelMatches(tmp, digest);
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    // Upgrading from "OSP Noise Suppressor": remove the old install, uninstall entry and startup entry, keep the old plugin folder only while Equalizer APO still points at it.
    static void MigrateOld(string dir)
    {
        try
        {
            string old = LegacyDirectory;
            Registry.CurrentUser.DeleteSubKeyTree(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\OSPNoiseSuppressor", false);
            using (var rk = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true))
                if (rk != null && rk.GetValue(OldName) != null) { rk.SetValue(AppName, "\"" + Path.Combine(dir, Exe) + "\" --tray"); rk.DeleteValue(OldName, false); }
            if (!Directory.Exists(old) || string.Equals(Path.GetFullPath(old).TrimEnd('\\'), Path.GetFullPath(dir).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) return;
            if (PluginLineOn())
            {   // Equalizer APO may still load the old plugin file: leave only that folder, the app's plugin switch re-points the line
                foreach (string f in Directory.GetFiles(old)) try { File.Delete(f); } catch { }
                foreach (string d in Directory.GetDirectories(old)) if (!d.EndsWith("vst3", StringComparison.OrdinalIgnoreCase)) try { Directory.Delete(d, true); } catch { }
                PluginNote = "Equalizer APO still has the old plugin line. Open Stillvoice and switch the system plugin off and on to update it.";
            }
            else try { Directory.Delete(old, true); } catch { }
        }
        catch { }
    }

    // same test as the app's PluginLink.IsOn
    static bool PluginLineOn()
    {
        try
        {
            if (File.Exists(EqCfg))
                foreach (string l in File.ReadAllLines(EqCfg)) { string t = l.TrimStart(); if (t.StartsWith("VSTPlugin:", StringComparison.OrdinalIgnoreCase) && (t.IndexOf(PluginFile, StringComparison.OrdinalIgnoreCase) >= 0 || t.IndexOf("OSP Noise Suppressor.vst3", StringComparison.OrdinalIgnoreCase) >= 0)) return true; }
        }
        catch { }
        return false;
    }

    static string Sha(string path)
    {
        using (var sha = SHA256.Create()) using (var fs = File.OpenRead(path)) return BitConverter.ToString(sha.ComputeHash(fs)).Replace("-", "");
    }
}

// Primary button and pill switch in the app's look (the installer is a separate program, so it carries its own small copies).
class PrimaryButton : Button
{
    bool hot, down;
    public PrimaryButton() { SetStyle(ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true); FlatStyle = FlatStyle.Flat; Cursor = Cursors.Hand; }
    protected override void OnMouseEnter(EventArgs e) { hot = true; Invalidate(); }
    protected override void OnMouseLeave(EventArgs e) { hot = down = false; Invalidate(); }
    protected override void OnMouseDown(MouseEventArgs e) { down = true; Invalidate(); base.OnMouseDown(e); }
    protected override void OnMouseUp(MouseEventArgs e) { down = false; Invalidate(); base.OnMouseUp(e); }
    protected override void OnTextChanged(EventArgs e) { Invalidate(); }
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics; g.Clear(SetupForm.Bg); g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        Color fill = !Enabled ? SetupForm.Panel : SetupForm.Shade(SetupForm.Accent, down ? 0.3 : hot ? 0.15 : 0);
        SetupForm.Fill(g, fill, new Rectangle(0, 0, Width - 1, Height - 1), 24);
        if (Focused) using (var p = new Pen(SetupForm.Bg, 1.5f)) using (var path = SetupForm.Round(new Rectangle(4, 4, Width - 9, Height - 9), 16)) g.DrawPath(p, path);
        TextRenderer.DrawText(g, Text, Font, ClientRectangle, Enabled ? SetupForm.Bg : SetupForm.Muted, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
    }
}

class Pill : CheckBox
{   // label on the left, switch on the right
    public Pill() { SetStyle(ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint, true); Cursor = Cursors.Hand; }
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics; g.Clear(SetupForm.Bg); g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        int cy = Height / 2; var track = new Rectangle(Width - 40, cy - 10, 36, 20);
        SetupForm.Fill(g, !Enabled ? SetupForm.Panel : Checked ? SetupForm.Accent : SetupForm.Line, track, 20);
        using (var b = new SolidBrush(!Enabled ? SetupForm.Muted : Checked ? SetupForm.Bg : SetupForm.Text_)) g.FillEllipse(b, track.X + (Checked ? 19 : 3), cy - 7, 14, 14);
        TextRenderer.DrawText(g, Text, Font, new Rectangle(0, 0, Width - 48, Height), Enabled ? SetupForm.Text_ : SetupForm.Muted, TextFormatFlags.NoPadding | TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
        if (Focused) using (var p = new Pen(SetupForm.Text_, 1.5f)) using (var path = SetupForm.Round(new Rectangle(track.X - 3, cy - 13, 42, 26), 26)) g.DrawPath(p, path);
    }
}

class SetupForm : Form
{
    // the app's default Stillvoice theme: ink blue with a teal accent, coral for errors
    public static readonly Color Bg = Color.FromArgb(11, 18, 32), Card = Color.FromArgb(17, 27, 44), Panel = Color.FromArgb(26, 39, 64), Line = Color.FromArgb(42, 58, 86), Text_ = Color.FromArgb(230, 237, 245), Muted = Color.FromArgb(143, 163, 186), Accent = Color.FromArgb(79, 209, 197), Error = Color.FromArgb(255, 138, 128);
    [System.Runtime.InteropServices.DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int v, int size);
    readonly string dir; int pct; Label status; Button go = new PrimaryButton(); CheckBox vb = new Pill(); bool done, installing;
    static readonly Rectangle Info = new Rectangle(24, 92, 432, 100), Bar = new Rectangle(24, 322, 432, 6);

    public static Color Shade(Color c, double t) { return Color.FromArgb((int)(c.R * (1 - t)), (int)(c.G * (1 - t)), (int)(c.B * (1 - t))); }
    public static System.Drawing.Drawing2D.GraphicsPath Round(Rectangle r, int d)
    {
        var p = new System.Drawing.Drawing2D.GraphicsPath(); d = Math.Max(1, Math.Min(d, Math.Min(r.Width, r.Height)));
        p.AddArc(r.X, r.Y, d, d, 180, 90); p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90); p.AddArc(r.X, r.Bottom - d, d, d, 90, 90); p.CloseFigure(); return p;
    }
    public static void Fill(Graphics g, Color c, Rectangle r, int d) { using (var b = new SolidBrush(c)) using (var p = Round(r, d)) g.FillPath(b, p); }

    // Labels pad their text by 2 px, so they sit 2 px left of where their text should start.
    Label Lbl(string text, Color fore, Color back, int x, int y, int w, int h)
    {
        var l = new Label { Text = text, ForeColor = fore, BackColor = back, AutoSize = false, UseMnemonic = false }; l.SetBounds(x - 2, y, w + 2, h); Controls.Add(l); return l;
    }

    public SetupForm(string dir)
    {
        this.dir = dir; Text = Setup.Brand + " Setup"; ClientSize = new Size(480, 400); FormBorderStyle = FormBorderStyle.FixedSingle; MaximizeBox = false; StartPosition = FormStartPosition.CenterScreen;
        BackColor = Bg; ForeColor = Text_; Font = new Font("Segoe UI", 9f); DoubleBuffered = true;
        try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
        // header: logo (painted), name, one line about it
        Lbl(Setup.Brand, Text_, Bg, 68, 20, 388, 30).Font = new Font("Segoe UI Semibold", 15f);
        Lbl("Version 1.8.0. AI noise suppression for your microphone, on your GPU.", Muted, Bg, 68, 52, 388, 20);
        // info card (painted): where it goes and what it downloads
        Lbl("Installs for your user only, to:\n" + dir, Muted, Card, 40, 104, 400, 36);
        Lbl("It downloads Microsoft's two noise-suppression models (about 35 MB) and checks them against known hashes.", Muted, Card, 40, 146, 400, 34);
        if (Setup.VbCableInstalled) Lbl("VB-Cable (the virtual microphone) is already installed.", Muted, Bg, 24, 212, 432, 20);
        else
        {
            vb.Text = "Also install VB-Cable, the virtual microphone"; vb.Checked = true; vb.SetBounds(24, 206, 432, 28); Controls.Add(vb);
            Lbl("Discord, OBS and other apps need it to use the cleaned audio. It comes from vb-audio.com (free for personal use) and asks for administrator rights.", Muted, Bg, 24, 236, 432, 34);
        }
        status = Lbl("", Text_, Bg, 24, 280, 432, 34);
        go.Text = "Install"; go.SetBounds(24, 340, 432, 44); go.Font = new Font("Segoe UI Semibold", 11f);
        go.Click += delegate { if (done) { Process.Start(Path.Combine(dir, "Stillvoice.exe")); Close(); } else Run(); }; Controls.Add(go);
        AcceptButton = go; Shown += delegate { ActiveControl = null; };   // Enter installs; no focus ring until the keyboard is used
    }

    protected override void OnFormClosing(FormClosingEventArgs e) { if (installing) { e.Cancel = true; return; } base.OnFormClosing(e); }   // closing mid-install would leave a half-installed app

    void Post(Action a) { try { if (IsHandleCreated) BeginInvoke(a); } catch { } }

    protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); int on = 1, col = 0x20120B; DwmSetWindowAttribute(Handle, 20, ref on, 4); DwmSetWindowAttribute(Handle, 35, ref col, 4); }

    protected override void OnPaint(PaintEventArgs e)
    {   // logo, info card, progress bar
        base.OnPaint(e); var g = e.Graphics; g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        if (Icon != null) g.DrawIcon(Icon, new Rectangle(24, 26, 32, 32));
        Fill(g, Card, Info, 24);
        using (var p = new Pen(Shade(Line, 0.3))) using (var edge = Round(new Rectangle(Info.X, Info.Y, Info.Width - 1, Info.Height - 1), 24)) g.DrawPath(p, edge);
        Fill(g, Panel, Bar, Bar.Height);
        if (pct > 0) Fill(g, Accent, new Rectangle(Bar.X, Bar.Y, Math.Max(Bar.Height, Bar.Width * pct / 100), Bar.Height), Bar.Height);
    }

    void Run()
    {
        installing = true; go.Enabled = false; vb.Enabled = false; go.Text = "Installing..."; bool wantVb = vb.Visible && vb.Checked;
        var t = new Thread(delegate()
        {
            string err = Setup.Install(dir, wantVb, delegate(string s, int p) { Post(delegate { status.Text = s; pct = p; Invalidate(new Rectangle(0, Bar.Y - 2, Width, Bar.Height + 4)); }); });
            Post(delegate
            {
                installing = false; go.Enabled = true;
                if (err == null)
                {
                    done = true; go.Text = "Launch " + Setup.Brand;
                    status.Text = "Installed. It is in your Start menu." + (Setup.VbNote != null ? " " + Setup.VbNote : "") + (Setup.PluginNote != null ? " " + Setup.PluginNote : "") + (Setup.NeedsRestart ? " Restart Windows to finish VB-Cable." : "");
                }
                else { go.Text = "Try again"; vb.Enabled = true; status.ForeColor = Error; status.Text = err; }
            });
        }); t.IsBackground = true; t.Start();
    }
}
