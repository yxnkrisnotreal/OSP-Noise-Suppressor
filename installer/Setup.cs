using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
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
    const string Version = "1.2.1", AppName = "OSP Noise Suppressor", Exe = "OSP-Noise-Suppressor.exe", UnKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\OSPNoiseSuppressor";
    const string VbUrl = "https://download.vb-audio.com/Download_CABLE/VBCABLE_Driver_Pack46.zip", VbSha = "BC44E8974191A5A2427D6C979E2DAB08DBB09925F3F435DFA2F0BA3E45B6EB90", VbSetup = "VBCABLE_Setup_x64.exe";
    static readonly string[][] Models =
    {   // file, url, pinned SHA-256 (same pins as the app itself)
        new[] { "nsnet2-20ms-48k-baseline.onnx", "https://raw.githubusercontent.com/microsoft/DNS-Challenge/v4dnschallenge_ICASSP2022/NSNet2-baseline/nsnet2-20ms-48k-baseline.onnx", "E7386855E8CB99B8B502EEDB891A243E8746C019B6D29327633E2344CA520453" },
        new[] { "nsnet2-20ms-baseline.onnx", "https://raw.githubusercontent.com/microsoft/DNS-Challenge/icassp2021-final/NSNet2-baseline/nsnet2-20ms-baseline.onnx", "88429B6253600BE840AB816F46F466811D20078142FB12BFF8CAFE2B27BD4CA9" },
    };
    static readonly string[] Payload = { Exe, "NAudio.Core.dll", "NAudio.Wasapi.dll" };
    static string StartMenuLink { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), AppName + ".lnk"); } }
    public static string VbNote;            // set when the optional VB-Cable step ran (success or why it didn't finish)
    public static bool NeedsRestart;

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
            string root, setup; string err = FetchVb(delegate(string s, int p) { }, out root, out setup);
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
            progress("Adding shortcut...", 78);
            Type sh = Type.GetTypeFromProgID("WScript.Shell"); object shell = Activator.CreateInstance(sh);
            object lnk = sh.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { StartMenuLink });
            Type lt = lnk.GetType(); string target = Path.Combine(dir, Exe);
            lt.InvokeMember("TargetPath", BindingFlags.SetProperty, null, lnk, new object[] { target });
            lt.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, lnk, new object[] { dir });
            lt.InvokeMember("IconLocation", BindingFlags.SetProperty, null, lnk, new object[] { target + ",0" });
            lt.InvokeMember("Save", BindingFlags.InvokeMethod, null, lnk, null);
            string un = Path.Combine(dir, "Uninstall.exe"); File.Copy(Application.ExecutablePath, un, true);
            using (var k = Registry.CurrentUser.CreateSubKey(UnKey))
            {
                k.SetValue("DisplayName", AppName); k.SetValue("DisplayVersion", Version); k.SetValue("Publisher", "yxnkrisnotreal");
                k.SetValue("InstallLocation", dir); k.SetValue("DisplayIcon", target); k.SetValue("UninstallString", "\"" + un + "\" /uninstall");
                k.SetValue("URLInfoAbout", "https://github.com/yxnkrisnotreal/OSP-Noise-Suppressor"); k.SetValue("NoModify", 1, RegistryValueKind.DWord); k.SetValue("NoRepair", 1, RegistryValueKind.DWord);
            }
            // the app is fully installed at this point; the virtual microphone is a bonus, so its problems are a note, not a failure
            if (vb) VbNote = InstallVb(progress);
            progress("Done.", 100); return null;
        }
        catch (Exception e) { return e.InnerException != null ? e.InnerException.Message : e.Message; }
    }

    // Download VB-Audio's pack, check it, unpack it. Returns null on success (setup = path of its setup program), else a message. The caller deletes root.
    static string FetchVb(Action<string, int> progress, out string root, out string setup)
    {
        setup = null; string folder = root = Path.Combine(Path.GetTempPath(), "OSP-VBCable-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(folder); string zip = Path.Combine(folder, "pack.zip");
            using (var wc = new WebClient()) { wc.DownloadProgressChanged += delegate(object s, DownloadProgressChangedEventArgs e) { progress("Downloading VB-Cable... " + e.ProgressPercentage + "%", 80 + e.ProgressPercentage * 8 / 100); }; wc.DownloadFileTaskAsync(VbUrl, zip).Wait(); }
            if (Sha(zip) != VbSha) return "The VB-Cable download did not match the version this installer knows (VB-Audio may have updated it). Install it yourself from https://vb-audio.com/Cable/.";
            string x = Path.Combine(folder, "x"); ZipFile.ExtractToDirectory(zip, x);
            setup = Path.Combine(x, VbSetup);
            if (!File.Exists(setup)) return "The VB-Cable pack did not contain its setup program.";
            // the hash already pins the exact file; this also confirms who signed it (defence in depth)
            var cert = new X509Certificate2(X509Certificate.CreateFromSignedFile(setup));
            // IgnoreNotTimeValid: the certificate has since expired, but Windows accepts the signature because it was timestamped while valid
            var chain = new X509Chain(); chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck; chain.ChainPolicy.VerificationFlags = X509VerificationFlags.IgnoreNotTimeValid;
            if (!chain.Build(cert) || cert.Subject.IndexOf("BUREL VINCENT", StringComparison.OrdinalIgnoreCase) < 0) return "The VB-Cable setup program is not signed by VB-Audio, so it was not run.";
            return null;
        }
        catch (Exception e) { return e.InnerException != null ? e.InnerException.Message : e.Message; }
    }

    static string InstallVb(Action<string, int> progress)
    {
        if (VbCableInstalled) return "VB-Cable was already installed.";
        progress("Getting VB-Cable from vb-audio.com...", 80);
        string root, setup; string err = FetchVb(progress, out root, out setup);
        try
        {
            if (err != null) return "VB-Cable was not installed: " + err;
            progress("Waiting for VB-Cable's own setup (click Install Driver there)...", 90);
            try
            {
                var p = Process.Start(new ProcessStartInfo(setup) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(setup) });   // its manifest asks for administrator rights
                p.WaitForExit();
            }
            catch (System.ComponentModel.Win32Exception e) { return e.NativeErrorCode == 1223 ? "VB-Cable setup was cancelled. You can install it later from https://vb-audio.com/Cable/." : "Could not start VB-Cable setup: " + e.Message; }
            if (!VbCableInstalled) return "VB-Cable setup did not finish. You can install it later from https://vb-audio.com/Cable/.";
            NeedsRestart = true; return "VB-Cable installed.";
        }
        finally { if (root != null) try { Directory.Delete(root, true); } catch { } }
    }

    static int Uninstall(bool silent, string dir)
    {
        if (!silent && MessageBox.Show("Remove " + AppName + " from this PC?\n\n(VB-Cable, if you installed it, is left in place because other programs may use it.)", AppName, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return 1;
        foreach (var p in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(Exe))) { try { p.Kill(); p.WaitForExit(3000); } catch { } }
        try { if (File.Exists(StartMenuLink)) File.Delete(StartMenuLink); } catch { }
        Registry.CurrentUser.DeleteSubKeyTree(UnKey, false);
        // this exe is the running Uninstall.exe, so a helper deletes the folder after it exits
        Process.Start(new ProcessStartInfo("cmd.exe", "/c ping 127.0.0.1 -n 3 >nul & rd /s /q \"" + dir + "\"") { CreateNoWindow = true, UseShellExecute = false });
        if (!silent) MessageBox.Show(AppName + " was removed.", AppName, MessageBoxButtons.OK, MessageBoxIcon.Information);
        return 0;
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
    readonly string dir; int pct; Label status = new Label(), path = new Label(); Button go = new Button(); CheckBox vb = new CheckBox(); bool done;

    public SetupForm(string dir)
    {
        this.dir = dir; Text = "OSP Noise Suppressor Setup"; ClientSize = new Size(460, 350); FormBorderStyle = FormBorderStyle.FixedSingle; MaximizeBox = false; StartPosition = FormStartPosition.CenterScreen;
        BackColor = Bg; ForeColor = Text_; Font = new Font("Segoe UI", 9f); DoubleBuffered = true;
        try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
        var title = new Label { Text = "OSP Noise Suppressor", Font = new Font("Segoe UI Semibold", 17f), ForeColor = Text_, BackColor = Bg, AutoSize = false }; title.SetBounds(24, 24, 412, 34); Controls.Add(title);
        var sub = new Label { Text = "Version 1.2.1. AI noise suppression for your microphone, on your GPU.", ForeColor = Muted, BackColor = Bg, AutoSize = false }; sub.SetBounds(24, 60, 412, 20); Controls.Add(sub);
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

    protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); int on = 1, col = 0x110F0E; DwmSetWindowAttribute(Handle, 20, ref on, 4); DwmSetWindowAttribute(Handle, 35, ref col, 4); }

    protected override void OnPaint(PaintEventArgs e)
    {   // progress bar
        base.OnPaint(e); var g = e.Graphics; g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        using (var b = new SolidBrush(Panel)) g.FillRectangle(b, 24, 290, 412, 4);
        using (var b = new SolidBrush(Red)) g.FillRectangle(b, 24, 290, 412 * pct / 100, 4);
    }

    void Run()
    {
        go.Enabled = false; vb.Enabled = false; go.Text = "Installing..."; bool wantVb = vb.Visible && vb.Checked;
        var t = new Thread(delegate()
        {
            string err = Setup.Install(dir, wantVb, delegate(string s, int p) { BeginInvoke((Action)delegate { status.Text = s; pct = p; Invalidate(new Rectangle(0, 284, Width, 14)); }); });
            BeginInvoke((Action)delegate
            {
                go.Enabled = true;
                if (err == null)
                {
                    done = true; go.Text = "Launch OSP Noise Suppressor";
                    status.Text = "Installed. It is in your Start menu." + (Setup.VbNote != null ? " " + Setup.VbNote : "") + (Setup.NeedsRestart ? " Restart Windows to finish VB-Cable." : "");
                }
                else { go.Text = "Try again"; vb.Enabled = true; status.ForeColor = Red; status.Text = err; }
            });
        }); t.IsBackground = true; t.Start();
    }
}
