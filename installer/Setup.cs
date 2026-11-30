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

// OSP Noise Suppressor installer. Per-user (no admin) for the app itself: copies it to %LOCALAPPDATA%\Programs, downloads and
// verifies Microsoft's NSNet2 models, adds a Start Menu shortcut and an "Apps & features" uninstall entry.
// Optionally (checkbox, off in silent mode unless /VBCABLE) it also fetches VB-Audio's official VB-Cable pack from vb-audio.com,
// checks its SHA-256 and publisher, and opens VB-Audio's own setup (which asks for administrator rights itself).
// Usage: Setup.exe [/S] [/VBCABLE] [/D=dir]   install (/S = silent, /D = install folder, must be last)
//        Setup.exe /VBCHECK                   test only: download + verify + unpack the VB-Cable pack, write vbcheck.txt, install nothing
//        Uninstall.exe /uninstall [/S]        remove the app (VB-Cable is shared with other programs, so it is left alone)
static class Setup
{
    const string Version = "1.6.9", AppName = "OSP Noise Suppressor", Exe = "OSP-Noise-Suppressor.exe", UnKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\OSPNoiseSuppressor";
    const string VbUrl = "https://download.vb-audio.com/Download_CABLE/VBCABLE_Driver_Pack46.zip", VbSha = "BC44E8974191A5A2427D6C979E2DAB08DBB09925F3F435DFA2F0BA3E45B6EB90", VbSetup = "VBCABLE_Setup_x64.exe", VbSetupSha = "734C35DFA6D98F48782A451633CEB471166EC70D60482FD89A1123D0EE3C4F41";
    static readonly string[][] Models =
    {   // file, url, pinned SHA-256 (same pins as the app itself)
        new[] { "nsnet2-20ms-48k-baseline.onnx", "https://raw.githubusercontent.com/microsoft/DNS-Challenge/v4dnschallenge_ICASSP2022/NSNet2-baseline/nsnet2-20ms-48k-baseline.onnx", "E7386855E8CB99B8B502EEDB891A243E8746C019B6D29327633E2344CA520453" },
        new[] { "nsnet2-20ms-baseline.onnx", "https://raw.githubusercontent.com/microsoft/DNS-Challenge/icassp2021-final/NSNet2-baseline/nsnet2-20ms-baseline.onnx", "88429B6253600BE840AB816F46F466811D20078142FB12BFF8CAFE2B27BD4CA9" },
    };
    const string PluginDir = @"vst3\OSP Noise Suppressor.vst3\Contents\x86_64-win", PluginFile = "OSP Noise Suppressor.vst3", EqCfg = @"C:\Program Files\EqualizerAPO\config\config.txt";
    public static string PluginNote;
    static readonly string[] Payload = { Exe, "NAudio.Core.dll", "NAudio.Wasapi.dll" };
    static string StartMenuLink { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), AppName + ".lnk"); } }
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
        bool silent = false, uninstall = false, vb = false, vbCheck = false; string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Programs\" + AppName);
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            if (a.Equals("/S", StringComparison.OrdinalIgnoreCase)) silent = true;
            else if (a.Equals("/uninstall", StringComparison.OrdinalIgnoreCase)) uninstall = true;
            else if (a.Equals("/VBCABLE", StringComparison.OrdinalIgnoreCase)) vb = true;
            else if (a.Equals("/VBCHECK", StringComparison.OrdinalIgnoreCase)) vbCheck = true;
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
        if (silent) { string err = Install(dir, vb, delegate(string s, int p) { }); if (err != null) { Console.Error.WriteLine(err); return 1; } return 0; }
        Application.EnableVisualStyles();
        Application.Run(new SetupForm(dir));
        return 0;
    }

    // returns null on success, else a message. Re-running is safe: finished downloads are skipped.
    public static string Install(string dir, bool vb, Action<string, int> progress)
    {
        try
        {
            progress("Closing the app if it is running...", 2);
            foreach (var p in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(Exe))) { try { p.Kill(); p.WaitForExit(3000); } catch { } }
            Directory.CreateDirectory(dir);
            progress("Copying files...", 8);
            var asm = Assembly.GetExecutingAssembly();
            foreach (string f in Payload)
                using (var rs = asm.GetManifestResourceStream(f)) using (var fs = File.Create(Path.Combine(dir, f))) rs.CopyTo(fs);
            progress("Registering...", 12);
            string un = Path.Combine(dir, "Uninstall.exe"); File.Copy(Application.ExecutablePath, un, true); string target = Path.Combine(dir, Exe);   // written first, so a failed download still leaves a working uninstall entry
            using (var k = Registry.CurrentUser.CreateSubKey(UnKey))
            {
                k.SetValue("DisplayName", AppName); k.SetValue("DisplayVersion", Version); k.SetValue("Publisher", "yxnkrisnotreal");
                k.SetValue("InstallLocation", dir); k.SetValue("DisplayIcon", target); k.SetValue("UninstallString", "\"" + un + "\" /uninstall");
                k.SetValue("URLInfoAbout", "https://github.com/yxnkrisnotreal/OSP-Noise-Suppressor"); k.SetValue("NoModify", 1, RegistryValueKind.DWord); k.SetValue("NoRepair", 1, RegistryValueKind.DWord);
            }
            for (int i = 0; i < Models.Length; i++)
            {
                string path = Path.Combine(dir, Models[i][0]); int baseP = 15 + i * 30;
                if (File.Exists(path) && Sha(path) == Models[i][2]) continue;
                progress("Downloading " + Models[i][0] + "...", baseP);
                string tmp = path + ".part";
                using (var wc = new WebClient()) { wc.DownloadProgressChanged += delegate(object s, DownloadProgressChangedEventArgs e) { progress("Downloading " + Models[i][0] + "... " + e.ProgressPercentage + "%", baseP + e.ProgressPercentage * 28 / 100); }; wc.DownloadFileTaskAsync(Models[i][1], tmp).Wait(); }
                if (Sha(tmp) != Models[i][2]) { File.Delete(tmp); return "The downloaded model failed its integrity check, so it was discarded. Run the installer again."; }
                if (File.Exists(path)) File.Delete(path);
                File.Move(tmp, path);
            }
            progress("Adding the plugin...", 76);
            try
            {   // the VST3 plugin for Equalizer APO sits in the app folder with its own copy of the model; the app's switch turns it on
                string pdir = Path.Combine(dir, PluginDir); Directory.CreateDirectory(pdir);
                using (var rs = asm.GetManifestResourceStream("OSP-plugin.vst3"))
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
            if (!silent) MessageBox.Show("Nothing was removed. Run Uninstall from Settings, Apps, Installed apps (it must run from the install folder).", AppName, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return 1;
        }
        if (!silent && MessageBox.Show("Remove " + AppName + " from this PC?\n\n(VB-Cable, if you installed it, is left in place because other programs may use it.)", AppName, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return 1;
        foreach (var p in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(Exe))) { try { p.Kill(); p.WaitForExit(3000); } catch { } }
        // the plugin: if our line is still in Equalizer APO's config (app killed or closed while on), take it out first, while the app is still
        // here: its own "--plugin off" helper does that edit with administrator rights (Windows asks). Without that, Equalizer APO would point at deleted files.
        string note = "";
        if (PluginLineOn())
        {
            try { using (var p = Process.Start(new ProcessStartInfo(Path.Combine(dir, Exe), "--plugin off") { Verb = "runas", UseShellExecute = true })) p.WaitForExit(); } catch { }   // No on the UAC prompt lands here
            if (PluginLineOn()) note = "\n\nThe plugin line is still in Equalizer APO's config (" + EqCfg + "), so the plugin files were left in place. Remove the line with \"" + PluginFile + "\" from that file (as administrator), then delete " + Path.Combine(dir, "vst3") + ".";
        }
        try { if (File.Exists(StartMenuLink)) File.Delete(StartMenuLink); } catch { }
        Registry.CurrentUser.DeleteSubKeyTree(UnKey, false);
        using (var rk = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true)) { if (rk != null) rk.DeleteValue(AppName, false); }   // the app's "Start with Windows" entry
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
        if (!silent) MessageBox.Show(AppName + " was removed." + note, AppName, MessageBoxButtons.OK, MessageBoxIcon.Information);
        return 0;
    }

    // same test as the app's PluginLink.IsOn
    static bool PluginLineOn()
    {
        try
        {
            if (File.Exists(EqCfg))
                foreach (string l in File.ReadAllLines(EqCfg)) { string t = l.TrimStart(); if (t.StartsWith("VSTPlugin:", StringComparison.OrdinalIgnoreCase) && t.IndexOf(PluginFile, StringComparison.OrdinalIgnoreCase) >= 0) return true; }
        }
        catch { }
        return false;
    }

    static string Sha(string path)
    {
        using (var sha = SHA256.Create()) using (var fs = File.OpenRead(path)) return BitConverter.ToString(sha.ComputeHash(fs)).Replace("-", "");
    }
}

class SetupForm : Form
{
    static readonly Color Bg = Color.FromArgb(14, 15, 17), Panel = Color.FromArgb(24, 25, 28), Text_ = Color.FromArgb(233, 234, 236), Muted = Color.FromArgb(141, 144, 151), Red = Color.FromArgb(237, 28, 36);
    [System.Runtime.InteropServices.DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int v, int size);
    readonly string dir; int pct; Label status = new Label(), path = new Label(); Button go = new Button(); CheckBox vb = new CheckBox(); bool done, installing;

    public SetupForm(string dir)
    {
        this.dir = dir; Text = "OSP Noise Suppressor Setup"; ClientSize = new Size(460, 350); FormBorderStyle = FormBorderStyle.FixedSingle; MaximizeBox = false; StartPosition = FormStartPosition.CenterScreen;
        BackColor = Bg; ForeColor = Text_; Font = new Font("Segoe UI", 9f); DoubleBuffered = true;
        try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
        var title = new Label { Text = "OSP Noise Suppressor", Font = new Font("Segoe UI Semibold", 17f), ForeColor = Text_, BackColor = Bg, AutoSize = false }; title.SetBounds(24, 24, 412, 34); Controls.Add(title);
        var sub = new Label { Text = "Version 1.6.9. AI noise suppression for your microphone, on your GPU.", ForeColor = Muted, BackColor = Bg, AutoSize = false }; sub.SetBounds(24, 60, 412, 20); Controls.Add(sub);
        path.Text = "Installs for your user only, to:\n" + dir; path.ForeColor = Muted; path.BackColor = Bg; path.SetBounds(24, 100, 412, 36); Controls.Add(path);
        var note = new Label { Text = "It downloads Microsoft's two noise-suppression models (about 35 MB) and checks them against known hashes.", ForeColor = Muted, BackColor = Bg, AutoSize = false }; note.SetBounds(24, 142, 412, 34); Controls.Add(note);
        var vbNote = new Label { ForeColor = Muted, BackColor = Bg, AutoSize = false }; vbNote.SetBounds(46, 214, 390, 34); Controls.Add(vbNote);
        if (Setup.VbCableInstalled) { vbNote.SetBounds(24, 190, 412, 20); vbNote.Text = "VB-Cable (the virtual microphone) is already installed."; }
        else
        {
            vb.Text = "Also install VB-Cable, the virtual microphone"; vb.Checked = true; vb.SetBounds(24, 188, 412, 24); vb.ForeColor = Text_; vb.BackColor = Bg; Controls.Add(vb);
            vbNote.Text = "Discord, OBS and other apps need it to use the cleaned audio. It comes from vb-audio.com (free for personal use) and asks for administrator rights.";
        }
        status.SetBounds(24, 254, 412, 34); status.ForeColor = Text_; status.BackColor = Bg; Controls.Add(status);
        go.Text = "Install"; go.SetBounds(24, 300, 412, 40); go.FlatStyle = FlatStyle.Flat; go.FlatAppearance.BorderSize = 0; go.BackColor = Red; go.ForeColor = Text_; go.Font = new Font("Segoe UI Semibold", 11f); go.Cursor = Cursors.Hand;
        go.Click += delegate { if (done) { Process.Start(Path.Combine(dir, "OSP-Noise-Suppressor.exe")); Close(); } else Run(); }; Controls.Add(go);
    }

    protected override void OnFormClosing(FormClosingEventArgs e) { if (installing) { e.Cancel = true; return; } base.OnFormClosing(e); }   // closing mid-install would leave a half-installed app

    void Post(Action a) { try { if (IsHandleCreated) BeginInvoke(a); } catch { } }

    protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); int on = 1, col = 0x110F0E; DwmSetWindowAttribute(Handle, 20, ref on, 4); DwmSetWindowAttribute(Handle, 35, ref col, 4); }

    protected override void OnPaint(PaintEventArgs e)
    {   // progress bar
        base.OnPaint(e); var g = e.Graphics; g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        using (var b = new SolidBrush(Panel)) g.FillRectangle(b, 24, 290, 412, 4);
        using (var b = new SolidBrush(Red)) g.FillRectangle(b, 24, 290, 412 * pct / 100, 4);
    }

    void Run()
    {
        installing = true; go.Enabled = false; vb.Enabled = false; go.Text = "Installing..."; bool wantVb = vb.Visible && vb.Checked;
        var t = new Thread(delegate()
        {
            string err = Setup.Install(dir, wantVb, delegate(string s, int p) { Post(delegate { status.Text = s; pct = p; Invalidate(new Rectangle(0, 284, Width, 14)); }); });
            Post(delegate
            {
                installing = false; go.Enabled = true;
                if (err == null)
                {
                    done = true; go.Text = "Launch OSP Noise Suppressor";
                    status.Text = "Installed. It is in your Start menu." + (Setup.VbNote != null ? " " + Setup.VbNote : "") + (Setup.PluginNote != null ? " " + Setup.PluginNote : "") + (Setup.NeedsRestart ? " Restart Windows to finish VB-Cable." : "");
                }
                else { go.Text = "Try again"; vb.Enabled = true; status.ForeColor = Red; status.Text = err; }
            });
        }); t.IsBackground = true; t.Start();
    }
}
