using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.IO;
using System.Windows.Forms;

// "Virtual camera" window: on/off, mode (replace or remove the background), the picture or key colour, and the one-time install.
class CameraDialog : Form
{
    public static readonly VirtualCam Cam = new VirtualCam();   // one for the whole run of the app; MainForm stops it on exit
    Toggle on = new Toggle(); GhostButton bRep = new GhostButton(), bRem = new GhostButton(), bPic = new GhostButton(), bKey = new GhostButton(), bInst = new GhostButton();
    Label lPic, lKey, info, msg; readonly System.Windows.Forms.Timer tick = new System.Windows.Forms.Timer { Interval = 500 };
    CamMode mode; string pic; Color key; bool busy, painting;
    GhostButton b30 = new GhostButton(), b60 = new GhostButton(), bLearn = new GhostButton(), bAdd = new GhostButton(), bForget = new GhostButton(), bLook = new GhostButton(); Label lLearn; int fps;
    Dropdown cams = new Dropdown { Empty = "No camera found" }; System.Collections.Generic.List<System.Collections.Generic.KeyValuePair<string, string>> camList; Toggle auto = new Toggle();
    Toggle prev = new Toggle(); PictureBox pb = new PictureBox(); Bitmap shown = new Bitmap(CamOpt.W, CamOpt.H, PixelFormat.Format32bppArgb);

    public CameraDialog(Form main)
    {
        Text = "Virtual camera"; ClientSize = new Size(800, 596); FormBorderStyle = FormBorderStyle.FixedDialog; MaximizeBox = false; MinimizeBox = false;
        ShowInTaskbar = false; StartPosition = FormStartPosition.CenterParent; Icon = main.Icon; BackColor = Theme.Bg; ForeColor = Theme.Text; Font = main.Font;
        mode = CamOpt.ParseMode(Settings.Get("camMode", "replace")); pic = Settings.Get("camBg", ""); if (!CamOpt.TryHex(Settings.Get("camKey", CamOpt.DefaultKey), out key)) CamOpt.TryHex(CamOpt.DefaultKey, out key);

        var c1 = new Card { Title = "Camera" }; c1.SetBounds(20, 20, 380, 348); Controls.Add(c1);
        on.Text = "Stillvoice Camera (for OBS and other apps)"; on.BackColor = c1.BackColor; on.SetBounds(20, 46, 344, 28); c1.Controls.Add(on);
        Cap(c1, "Camera input", 20, 84); cams.SetBounds(20, 104, 340, 30); c1.Controls.Add(cams);
        cams.Opening += delegate { LoadCams(); }; cams.Changed += delegate { PickCam(); };
        Cap(c1, "Mode", 20, 148); bRep.Text = "Replace background"; bRep.SetBounds(20, 170, 166, 30); bRem.Text = "Remove background"; bRem.SetBounds(194, 170, 166, 30);
        bRep.Click += delegate { SetMode(CamMode.Replace); }; bRem.Click += delegate { SetMode(CamMode.Remove); }; c1.Controls.Add(bRep); c1.Controls.Add(bRem);
        Cap(c1, "Background picture (replace)", 20, 216); bPic.Text = "Choose picture..."; bPic.SetBounds(20, 238, 140, 30); bPic.Click += delegate { Pick(); }; c1.Controls.Add(bPic);
        lPic = Cap(c1, "", 170, 244); lPic.Width = 192;
        Cap(c1, "Key colour (remove)", 20, 282); bKey.Text = "Choose colour..."; bKey.SetBounds(20, 304, 140, 30); bKey.Click += delegate { PickKey(); }; c1.Controls.Add(bKey);
        lKey = Cap(c1, "", 170, 310); lKey.Width = 192;

        var c2 = new Card { Title = "Status" }; c2.SetBounds(20, 384, 380, 192); Controls.Add(c2);
        info = Cap(c2, "", 20, 46); info.Height = 36; info.Width = 340; info.ForeColor = Theme.Text;
        bInst.SetBounds(20, 90, 160, 30); bInst.Click += delegate { Install(); }; c2.Controls.Add(bInst);
        msg = Cap(c2, "", 20, 130); msg.Height = 52; msg.Width = 340;
        Say("In OBS: Sources, +, Video Capture Device, pick Stillvoice Camera. In remove mode add the Chroma Key filter and pick the key colour.");
        LoadCams();   // after the Say above: a saved camera that is gone is worth telling

        // live preview: the same pipeline as the camera (real camera -> GPU cut-out -> background), shown here. Works before the camera is installed.
        var c3 = new Card { Title = "Preview" }; c3.SetBounds(420, 20, 360, 292); Controls.Add(c3);
        prev.Text = "Live preview (uses your camera)"; prev.BackColor = c3.BackColor; prev.SetBounds(20, 46, 324, 28); c3.Controls.Add(prev);
        pb.SetBounds(20, 86, 320, 180); pb.SizeMode = PictureBoxSizeMode.Zoom; pb.BackColor = Theme.Panel; c3.Controls.Add(pb);
        prev.Checked = Cam.Previewing; Cam.Preview += OnPreview; prev.CheckedChanged += delegate { Previewed(); };

        // picture quality: how many pictures a second, and the profile (what the camera learned about the empty room and about you)
        var c4 = new Card { Title = "Quality" }; c4.SetBounds(420, 328, 360, 248); Controls.Add(c4);
        Cap(c4, "Frame rate", 20, 42); b30.Text = "30 FPS"; b30.SetBounds(20, 62, 156, 28); b60.Text = "60 FPS"; b60.SetBounds(184, 62, 156, 28);
        b30.Click += delegate { SetFps(30); }; b60.Click += delegate { SetFps(60); }; c4.Controls.Add(b30); c4.Controls.Add(b60);
        Cap(c4, "Profile: a picture of your empty room, saved on this PC", 20, 100);
        bLearn.Text = "Learn room"; bLearn.SetBounds(20, 120, 102, 28); bAdd.Text = "Add sample"; bAdd.SetBounds(129, 120, 102, 28); bForget.Text = "Forget"; bForget.SetBounds(238, 120, 102, 28);
        bLook.Text = "Learn my look"; bLook.SetBounds(20, 154, 102, 28); auto.Text = "Auto-update the room"; auto.BackColor = c4.BackColor; auto.SetBounds(134, 154, 206, 28);
        bLearn.Click += delegate { Learn(VirtualCam.LearnKind.Room); }; bAdd.Click += delegate { Learn(VirtualCam.LearnKind.Add); }; bLook.Click += delegate { Learn(VirtualCam.LearnKind.Look); };
        bForget.Click += delegate { Cam.Forget(); Say("Forgot this camera's profile. The saved file is deleted."); };
        auto.Checked = Cam.AutoUpdate = Settings.Get("camAuto", "0") == "1";
        auto.CheckedChanged += delegate { Cam.AutoUpdate = auto.Checked; Settings.Set("camAuto", auto.Checked ? "1" : "0"); Say(auto.Checked ? "While nobody has been in view for a few seconds, the room sample slowly follows the light. Turn it off if you often sit very still at the edge of the picture." : "The room sample only changes when you press Learn room or Add sample."); };
        foreach (Control b in new Control[] { bLearn, bAdd, bForget, bLook, auto }) c4.Controls.Add(b);
        lLearn = Cap(c4, "", 20, 192); lLearn.Height = 48; lLearn.Width = 320;
        fps = CamOpt.ParseFps(Settings.Get("camFps", "30")); Cam.SetFps(fps);

        on.Checked = Cam.On; on.CheckedChanged += delegate { Toggled(); };
        Refresh2(); tick.Tick += delegate { info.Text = Cam.Info; lLearn.Text = Cam.LearnStatus; }; tick.Start();
        FormClosed += delegate { tick.Dispose(); Cam.Preview -= OnPreview; Cam.StopPreview(); shown.Dispose(); };
        Shown += delegate { ActiveControl = null; };
    }

    Label Cap(Control parent, string text, int x, int y)
    {
        var l = new Label { Text = text, ForeColor = Theme.Muted, BackColor = parent.BackColor, AutoSize = false, TextAlign = ContentAlignment.TopLeft, UseMnemonic = false, AutoEllipsis = true };
        l.SetBounds(x - 2, y, 340, 18); parent.Controls.Add(l); return l;
    }
    void Say(string t) { msg.Text = t; }

    void Refresh2()
    {
        bRep.On = mode == CamMode.Replace; bRem.On = mode == CamMode.Remove; bRep.Invalidate(); bRem.Invalidate();
        bPic.Enabled = mode == CamMode.Replace; bKey.Enabled = mode == CamMode.Remove;
        lPic.Text = string.IsNullOrEmpty(pic) ? "none: dark grey" : Path.GetFileName(pic);
        lKey.Text = "#" + CamOpt.Hex(key); lKey.ForeColor = Theme.Muted;
        bInst.Text = VirtualCam.Registered ? "Remove camera" : "Install camera"; info.Text = Cam.Info;
        b30.On = fps == 30; b60.On = fps == 60; b30.Invalidate(); b60.Invalidate(); lLearn.Text = Cam.LearnStatus;
    }
    void SetFps(int f)
    {
        fps = f; Settings.Set("camFps", f.ToString()); Cam.SetFps(f); Refresh2();
        Say(f == 60 ? "60 FPS: asks the camera for 60 pictures a second. Cameras that top out at 30 stay at 30. OBS can pick 60 for Stillvoice Camera (Resolution/FPS Type, Custom)." : "30 FPS.");
    }
    void Learn(VirtualCam.LearnKind k)
    {
        string e = Cam.Learn(k);
        Say(e ?? (k == VirtualCam.LearnKind.Look ? "Sit as you usually do. It starts in 3 seconds and takes about a second. Someone else in the picture is then less likely to be taken for you."
            : k == VirtualCam.LearnKind.Add ? "Step out of view now. This adds a sample to the profile (up to " + CamProfile.Max + ", for other light: lamp on, daylight, evening). The closest one is used."
            : "Step out of view now. It starts in 3 seconds and takes about a second. This starts the room profile over with one sample."));
    }
    // the real cameras (never Stillvoice Camera itself). The saved one is used while it is connected, else the first; the saved choice is kept for when it comes back.
    void LoadCams()
    {
        string saved = Settings.Get("camDevice", ""); bool fallback; camList = CamDevices.List(); int i = CamOpt.PickDevice(camList, saved, out fallback);
        cams.Items.Clear(); foreach (var c in camList) cams.Items.Add(c.Value); cams.SelectedIndex = i;
        Cam.SetDevice(saved); if (i >= 0) Cam.ShowProfile(camList[i].Key);
        if (fallback && i >= 0) Say("The chosen camera (" + Settings.Get("camDeviceName", "?") + ") is not connected: using " + camList[i].Value + ".");
    }
    void PickCam()
    {
        int i = cams.SelectedIndex; if (camList == null || i < 0 || i >= camList.Count) return;
        Settings.Set("camDevice", camList[i].Key); Settings.Set("camDeviceName", camList[i].Value);
        Cam.SetDevice(camList[i].Key); Cam.ShowProfile(camList[i].Key); Say("Camera: " + camList[i].Value + "." + (Cam.Active ? " Restarting the picture..." : ""));
    }
    void Apply()
    {
        Settings.Set("camMode", CamOpt.Name(mode)); Settings.Set("camBg", pic ?? ""); Settings.Set("camKey", CamOpt.Hex(key));
        if (Cam.Active) Cam.SetBackground(mode, key, pic);
        Refresh2();
    }
    void SetMode(CamMode m) { mode = m; Apply(); }
    void Pick()
    {
        using (var d = new OpenFileDialog { Title = "Background picture", Filter = "Pictures|*.png;*.jpg;*.jpeg;*.bmp|All files|*.*" })
            if (d.ShowDialog(this) == DialogResult.OK) { pic = d.FileName; Apply(); }
    }
    void PickKey()
    {
        using (var d = new ColorDialog { Color = key, FullOpen = true })
            if (d.ShowDialog(this) == DialogResult.OK) { key = Color.FromArgb(255, d.Color.R, d.Color.G, d.Color.B); Apply(); }
    }
    void Toggled()
    {
        if (busy) return;
        if (on.Checked)
        {
            Cursor = Cursors.WaitCursor; Say("Starting...");
            string err = Cam.Start(mode, key, pic, false); Cursor = Cursors.Default;
            if (err != null) { busy = true; on.Checked = false; busy = false; Say(err); }
            else Say("On. Open Stillvoice Camera in your app. The real camera is only used while an app is watching it.");
        }
        else { Cam.Stop(); Say("Off."); }
        Refresh2();
    }
    void Previewed()
    {
        if (busy) return;
        if (!prev.Checked) { Cam.StopPreview(); pb.Image = null; Say("Preview off."); return; }
        Cursor = Cursors.WaitCursor; string err = Cam.StartPreview(mode, key, pic); Cursor = Cursors.Default;
        if (err != null) { busy = true; prev.Checked = false; busy = false; Say(err); }
    }
    void OnPreview(byte[] px)   // capture thread: hand the newest picture to the window, drop it if the window is still painting the last one
    {
        if (painting) return; painting = true;
        try { BeginInvoke((Action)delegate { try { ShowPicture(px); } finally { painting = false; } }); } catch { painting = false; }
    }
    void ShowPicture(byte[] px)
    {
        if (IsDisposed || !prev.Checked) return;
        var d = shown.LockBits(new Rectangle(0, 0, CamOpt.W, CamOpt.H), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        Marshal.Copy(px, 0, d.Scan0, px.Length); shown.UnlockBits(d); pb.Image = shown; pb.Invalidate();
    }
    void Install()
    {
        bool add = !VirtualCam.Registered;
        if (!add && Cam.On) { busy = true; on.Checked = false; busy = false; Cam.Stop(); }
        Say(add ? "Windows will ask for administrator rights once..." : "Removing...");
        bool ok = CamInstall.Elevated(add ? "install" : "remove");
        Say(ok ? (add ? "Installed. Turn the camera on above." : "Removed.") : "That did not work (administrator rights refused, or the camera DLL is missing next to the app).");
        Refresh2();
    }
}
