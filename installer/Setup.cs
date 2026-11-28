using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

// OSP Noise Suppressor installer. Per-user (no admin): copies the app to %LOCALAPPDATA%\Programs, downloads and verifies
// Microsoft's NSNet2 models, adds a Start Menu shortcut and an "Apps & features" uninstall entry.
// Usage: Setup.exe [/S] [/D=dir]        install (/S = silent, /D = install folder)
//        Uninstall.exe /uninstall [/S]  remove (this same exe is copied into the install folder as Uninstall.exe)
static class Setup
{
    const string Version = "1.2.0", AppName = "OSP Noise Suppressor", Exe = "OSP-Noise-Suppressor.exe", UnKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\OSPNoiseSuppressor";
    static readonly string[][] Models =
    {   // file, url, pinned SHA-256 (same pins as the app itself)
        new[] { "nsnet2-20ms-48k-baseline.onnx", "https://raw.githubusercontent.com/microsoft/DNS-Challenge/v4dnschallenge_ICASSP2022/NSNet2-baseline/nsnet2-20ms-48k-baseline.onnx", "E7386855E8CB99B8B502EEDB891A243E8746C019B6D29327633E2344CA520453" },
        new[] { "nsnet2-20ms-baseline.onnx", "https://raw.githubusercontent.com/microsoft/DNS-Challenge/icassp2021-final/NSNet2-baseline/nsnet2-20ms-baseline.onnx", "88429B6253600BE840AB816F46F466811D20078142FB12BFF8CAFE2B27BD4CA9" },
    };
    static readonly string[] Payload = { Exe, "NAudio.Core.dll", "NAudio.Wasapi.dll" };
    static string StartMenuLink { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), AppName + ".lnk"); } }

    [STAThread]
    static int Main(string[] args)
    {
        bool silent = false, uninstall = false; string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Programs\" + AppName);
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            if (a.Equals("/S", StringComparison.OrdinalIgnoreCase)) silent = true;
            else if (a.Equals("/uninstall", StringComparison.OrdinalIgnoreCase)) uninstall = true;
            else if (a.StartsWith("/D=", StringComparison.OrdinalIgnoreCase))   // like NSIS: /D= takes the rest of the line, so folders with spaces work unquoted
            {
                dir = string.Join(" ", args, i, args.Length - i).Substring(3).Trim('"'); break;
            }
        }
        ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072;   // TLS 1.2 (the .NET Framework default can be older)
        if (uninstall) return Uninstall(silent, Path.GetDirectoryName(Application.ExecutablePath));
        if (silent) { string err = Install(dir, delegate(string s, int p) { }); if (err != null) { Console.Error.WriteLine(err); return 1; } return 0; }
        Application.EnableVisualStyles();
        Application.Run(new SetupForm(dir));
        return 0;
    }

    // returns null on success, else a message. Re-running is safe: finished downloads are skipped.
    public static string Install(string dir, Action<string, int> progress)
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
                string path = Path.Combine(dir, Models[i][0]); int baseP = 15 + i * 38;
                if (File.Exists(path) && Sha(path) == Models[i][2]) continue;
                progress("Downloading " + Models[i][0] + "...", baseP);
                string tmp = path + ".part";
                using (var wc = new WebClient()) { wc.DownloadProgressChanged += delegate(object s, DownloadProgressChangedEventArgs e) { progress("Downloading " + Models[i][0] + "... " + e.ProgressPercentage + "%", baseP + e.ProgressPercentage * 36 / 100); }; wc.DownloadFileTaskAsync(Models[i][1], tmp).Wait(); }
                if (Sha(tmp) != Models[i][2]) { File.Delete(tmp); return "The downloaded model failed its integrity check, so it was discarded. Run the installer again."; }
                if (File.Exists(path)) File.Delete(path);
                File.Move(tmp, path);
            }
            progress("Adding shortcut...", 92);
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
            progress("Done.", 100); return null;
        }
        catch (Exception e) { return e.InnerException != null ? e.InnerException.Message : e.Message; }
    }

    static int Uninstall(bool silent, string dir)
    {
        if (!silent && MessageBox.Show("Remove " + AppName + " from this PC?", AppName, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return 1;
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
    readonly string dir; int pct; Label status = new Label(), path = new Label(); Button go = new Button(); bool done;

    public SetupForm(string dir)
    {
        this.dir = dir; Text = "OSP Noise Suppressor Setup"; ClientSize = new Size(460, 300); FormBorderStyle = FormBorderStyle.FixedSingle; MaximizeBox = false; StartPosition = FormStartPosition.CenterScreen;
        BackColor = Bg; ForeColor = Text_; Font = new Font("Segoe UI", 9f); DoubleBuffered = true;
        try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
        var title = new Label { Text = "OSP Noise Suppressor", Font = new Font("Segoe UI Semibold", 17f), ForeColor = Text_, BackColor = Bg, AutoSize = false }; title.SetBounds(24, 24, 412, 34); Controls.Add(title);
        var sub = new Label { Text = "Version 1.2.0. AI noise suppression for your microphone, on your GPU.", ForeColor = Muted, BackColor = Bg, AutoSize = false }; sub.SetBounds(24, 60, 412, 20); Controls.Add(sub);
        path.Text = "Installs for your user only, to:\n" + dir; path.ForeColor = Muted; path.BackColor = Bg; path.SetBounds(24, 104, 412, 40); Controls.Add(path);
        var note = new Label { Text = "It downloads Microsoft's two noise-suppression models (about 35 MB) and checks them against known hashes. Nothing else goes online.", ForeColor = Muted, BackColor = Bg, AutoSize = false }; note.SetBounds(24, 150, 412, 40); Controls.Add(note);
        status.SetBounds(24, 204, 412, 20); status.ForeColor = Text_; status.BackColor = Bg; Controls.Add(status);
        go.Text = "Install"; go.SetBounds(24, 244, 412, 40); go.FlatStyle = FlatStyle.Flat; go.FlatAppearance.BorderSize = 0; go.BackColor = Red; go.ForeColor = Text_; go.Font = new Font("Segoe UI Semibold", 11f); go.Cursor = Cursors.Hand;
        go.Click += delegate { if (done) { Process.Start(Path.Combine(dir, "OSP-Noise-Suppressor.exe")); Close(); } else Run(); }; Controls.Add(go);
    }

    protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); int on = 1, col = 0x110F0E; DwmSetWindowAttribute(Handle, 20, ref on, 4); DwmSetWindowAttribute(Handle, 35, ref col, 4); }

    protected override void OnPaint(PaintEventArgs e)
    {   // progress bar
        base.OnPaint(e); var g = e.Graphics; g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        using (var b = new SolidBrush(Panel)) g.FillRectangle(b, 24, 228, 412, 6);
        using (var b = new SolidBrush(Red)) g.FillRectangle(b, 24, 228, 412 * pct / 100, 6);
    }

    void Run()
    {
        go.Enabled = false; go.Text = "Installing...";
        var t = new Thread(delegate()
        {
            string err = Setup.Install(dir, delegate(string s, int p) { BeginInvoke((Action)delegate { status.Text = s; pct = p; Invalidate(new Rectangle(0, 220, Width, 20)); }); });
            BeginInvoke((Action)delegate
            {
                go.Enabled = true;
                if (err == null) { done = true; go.Text = "Launch OSP Noise Suppressor"; status.Text = "Installed. It is in your Start menu. Install VB-Cable too if you have not (see the README)."; }
                else { go.Text = "Try again"; status.ForeColor = Red; status.Text = err; }
            });
        }); t.IsBackground = true; t.Start();
    }
}
