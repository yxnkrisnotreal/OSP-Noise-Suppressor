using System;
using System.Drawing;
using System.IO;

// --camtest [cpu]: offline checks of the virtual camera logic. Returns null when everything passes, else the first failure.
// Without "cpu" the GPU path is required: if Windows ML falls back to the CPU, the test fails (a CPU fallback must be explicit, never silent).
static class CamTest
{
    static string Diff(string what, byte[] got, byte[] want, int tol, double maxFraction)
    {
        if (got.Length != want.Length) return what + ": wrong size " + got.Length;
        int bad = 0, max = 0;
        for (int i = 0; i < got.Length; i++) { int d = Math.Abs(got[i] - want[i]); if (d > max) max = d; if (d > tol) bad++; }
        double frac = (double)bad / got.Length;
        return frac > maxFraction ? what + ": " + bad + " of " + got.Length + " bytes differ by more than " + tol + " (largest " + max + ")" : null;
    }

    // ---- before/after comparison on made-up cases. "old" is the pipeline as it was (plain stretch of the mask, fixed 0.6 smoothing, biggest blob wins),
    // reproduced by the same code with guided / motionAware = false and no look. The numbers go into camtest.txt in front of the OK line.
    public static string Report = "";
    static void Say(string what, double before, double after, string unit) { Report += "EVAL " + what + ": old " + before.ToString("0.000") + " -> new " + after.ToString("0.000") + " " + unit + "\r\n"; }
    static double Err(float[] a, float[] ideal, int x0, int y0, int x1, int y1) { double e = 0; for (int y = y0; y < y1; y++) for (int x = x0; x < x1; x++) e += Math.Abs(a[y * CamOpt.W + x] - ideal[y * CamOpt.W + x]); return e / ((x1 - x0) * (y1 - y0)); }

    static string Eval()
    {
        int W = CamOpt.W, H = CamOpt.H, S = CamOpt.Seg, n = S * S;
        // 1. hair: a head with eight 3-pixel strands standing up from it. The mask is what a perfect 512x512 model would give (the true shape averaged per cell).
        var ideal = new float[W * H]; var frame = new byte[W * H * 4]; var flat = new byte[W * H * 4];
        for (int y = 0; y < H; y++) for (int x = 0; x < W; x++)
        {
            bool on = (x - 640) * (x - 640) + (y - 440) * (y - 440) < 180 * 180;
            if (y >= 150 && y < 300 && x >= 539 && x <= 737 && (x - 539) % 28 < 3) on = true;
            int p = (y * W + x) * 4; ideal[y * W + x] = on ? 1 : 0;
            frame[p] = (byte)(on ? 150 : 90); frame[p + 1] = (byte)(on ? 170 : 60); frame[p + 2] = (byte)(on ? 200 : 40); frame[p + 3] = 255;
            flat[p] = flat[p + 1] = flat[p + 2] = 128; flat[p + 3] = 255;
        }
        var sal = new float[n];
        for (int cy = 0; cy < S; cy++) for (int cx = 0; cx < S; cx++)
        {
            float a = 0; for (int j = 0; j < 3; j++) for (int i = 0; i < 5; i++) a += ideal[Math.Min(H - 1, (int)((cy + (j + 0.5f) / 3) * H / S)) * W + Math.Min(W - 1, (int)((cx + (i + 0.5f) / 5) * W / S))];
            sal[cy * S + cx] = a / 15;
        }
        double h0 = Err(CamOpt.Alpha(frame, sal, false), ideal, 520, 140, 760, 310), h1 = Err(CamOpt.Alpha(frame, sal, true), ideal, 520, 140, 760, 310);
        Say("hair strands 3 px wide against a darker wall, error of the cut-out (0 = exact)", h0, h1, "");
        if (!(h1 < h0 * 0.7)) return "eval: the guided edge is not clearly better on hair strands (" + h0 + " -> " + h1 + ")";
        // the honest counter-case: person and wall equally bright, so the picture tells the filter nothing. It may not get much worse.
        double f0 = Err(CamOpt.Alpha(flat, sal, false), ideal, 520, 140, 760, 310), f1 = Err(CamOpt.Alpha(flat, sal, true), ideal, 520, 140, 760, 310);
        Say("the same strands with no contrast at all (worst case for the new edge)", f0, f1, "");
        if (!(f1 < f0 + 0.03)) return "eval: the guided edge is much worse without contrast (" + f0 + " -> " + f1 + ")";

        // 2. flicker: a still picture, the mask's edge band jumps by up to +-0.3 from picture to picture. How much the smoothed mask still jumps.
        var still = new float[3 * n]; double[] jump = new double[2], trail = new double[2];
        for (int mode = 0; mode < 2; mode++)
        {
            uint rnd = 12345; float[] prev = null; double sum = 0; int cnt = 0;
            for (int t = 0; t < 30; t++)
            {
                var m = new float[n];
                for (int y = 0; y < S; y++) for (int x = 0; x < S; x++)
                {
                    float v = (x - 240) / 32f;
                    if (x >= 240 && x < 272) { rnd = rnd * 1664525 + 1013904223; v += ((rnd >> 8) / 8388608f - 1f) * 0.3f; }
                    m[y * S + x] = Math.Min(1f, Math.Max(0f, v));
                }
                if (prev != null) { var before = (float[])prev.Clone(); CamOpt.Temporal(m, prev, still, still, mode == 1); if (t >= 5) for (int y = 0; y < S; y++) for (int x = 240; x < 272; x++) { sum += Math.Abs(m[y * S + x] - before[y * S + x]); cnt++; } }
                prev = m;
            }
            jump[mode] = sum / cnt;
            // and movement: an edge that walks 8 cells per picture (the picture changes where it passed). How far the smoothed mask is from the true one there.
            prev = null; sum = 0; cnt = 0; float[] ps = null;
            for (int t = 0; t < 20; t++)
            {
                int edge = 100 + 8 * t; var m = new float[n]; var sg = new float[3 * n];
                for (int y = 0; y < S; y++) for (int x = 0; x < edge; x++) { m[y * S + x] = 1f; sg[y * S + x] = sg[n + y * S + x] = sg[2 * n + y * S + x] = 1f; }
                if (prev != null) { CamOpt.Temporal(m, prev, sg, ps, mode == 1); for (int y = 0; y < S; y++) for (int x = edge - 40; x < edge; x++) { sum += 1f - m[y * S + x]; cnt++; } }
                prev = m; ps = sg;
            }
            trail[mode] = sum / cnt;
        }
        Say("edge flicker on a still picture, jump of the mask per picture", jump[0], jump[1], "");
        Say("ghost trail behind a moving edge (5 pictures back), missing share of the person", trail[0], trail[1], "");
        if (!(jump[1] < jump[0] * 0.6) || !(trail[1] < trail[0] * 0.2)) return "eval: the motion-aware smoothing is not clearly better (flicker " + jump[0] + " -> " + jump[1] + ", trail " + trail[0] + " -> " + trail[1] + ")";

        // 3. second person: you in the middle, somebody bigger (closer to the camera) at the left edge. How much of you is kept.
        double[] kept = new double[2];
        for (int mode = 0; mode < 2; mode++)
        {
            var m = new float[n]; for (int y = 180; y < 400; y++) for (int x = 196; x < 316; x++) m[y * S + x] = 1f;
            var look = CamOpt.Blob(m);   // "Learn my look" with you alone in the picture
            for (int y = 100; y < 500; y++) for (int x = 10; x < 150; x++) m[y * S + x] = 1f;
            CamOpt.KeepClosest(m, mode == 1 ? look : null);
            double a = 0; for (int y = 180; y < 400; y++) for (int x = 196; x < 316; x++) a += m[y * S + x]; kept[mode] = a / (220 * 120);
            if (mode == 1 && m[300 * S + 80] != 0) return "eval: with the look learned the bystander was kept";
        }
        Say("a bigger second person at the side, share of you that is kept (new needs Learn my look)", kept[0], kept[1], "");
        if (kept[1] != 1 || kept[0] != 0) return "eval: second person (" + kept[0] + " -> " + kept[1] + ")";
        return null;
    }

    // the camera profile: statistics of a learn, samples building up, the closest sample, slow update, and the file (round trip, damaged files)
    static string ProfileTest()
    {
        int n = CamOpt.Seg * CamOpt.Seg; var sum = new float[3 * n]; var sq = new float[3 * n];
        // spot 0 is steady at 0.2; spot 1 flickers between -0.2 and +0.2 in one colour (normalised units; that is a sigma of 0.1 colour units)
        for (int t = 0; t < 20; t++) { float a = 0.2f, b = t % 2 == 0 ? -0.2f : 0.2f; for (int c = 0; c < 3; c++) { sum[c * n] += a; sq[c * n] += a * a; } sum[1] += b; sq[1] += b * b; }
        float[] mean, noise; CamProfile.Stats(sum, sq, 20, out mean, out noise);
        if (Math.Abs(mean[0] - 0.2f) > 1e-5 || Math.Abs(mean[1]) > 1e-5 || noise[0] > 1e-3 || Math.Abs(noise[1] - 0.1f) > 1e-3) return "profile: mean / flicker of a learn (" + mean[0] + ", " + noise[0] + ", " + noise[1] + ")";
        // per-spot threshold: the same change of 0.1 is something new on a steady spot and nothing on a restless one; without a noise map both count the same
        if (CamOpt.NoiseFloor(0f) != 0.03f || CamOpt.NoiseFloor(1f) != 0.15f || Math.Abs(CamOpt.NoiseFloor(0.0133f) - 0.06f) > 1e-3) return "learn: threshold from the flicker";
        var room = new float[3 * n]; var seen = new float[3 * n]; for (int i = 0; i < seen.Length; i++) seen[i] = 0.2f;   // 0.1 colour units brighter everywhere
        var calm = new float[n]; var restless = new float[n]; for (int i = 0; i < n; i++) restless[i] = 0.04f;
        float c0 = CamOpt.Change(seen, room, calm)[n / 2], c1 = CamOpt.Change(seen, room, restless)[n / 2], c2 = CamOpt.Change(seen, room)[n / 2];
        if (Math.Abs(c0 - (0.1f - 0.03f) / 0.12f) > 1e-3 || c1 != 0 || Math.Abs(c2 - (0.1f - 0.06f) / 0.12f) > 1e-3) return "learn: per-spot threshold (" + c0 + ", " + c1 + ", " + c2 + ")";

        // samples build up to Max, then the oldest goes; reset starts over
        var p = new CamProfile(); if (p.Status.IndexOf("No profile") < 0) return "profile: empty status";
        for (int k = 0; k < CamProfile.Max + 1; k++) { var r = new float[3 * n]; for (int i = 0; i < r.Length; i++) r[i] = -0.8f + 0.3f * k; p.Add(r, new float[n], false); }
        if (p.Rooms.Count != CamProfile.Max || Math.Abs(p.Rooms[0][0] + 0.5f) > 1e-5 || !p.Dirty) return "profile: a sixth sample did not replace the oldest";
        // the closest sample wins, even with a person covering a third of the picture
        var now = new float[3 * n]; for (int i = 0; i < now.Length; i++) now[i] = 0.12f; for (int c = 0; c < 3; c++) for (int i = 0; i < n / 3; i++) now[c * n + i] = -1f;
        if (p.Pick(now) != 2) return "profile: closest sample is " + p.Pick(now) + ", not the one at 0.1";
        p.Update(2, now, 0.5f); if (Math.Abs(p.Rooms[2][n - 1] - 0.11f) > 1e-5) return "profile: slow update";
        p.Look = new[] { 0.5f, 0.6f, 0.2f }; p.Noise[1][7] = 0.05f;

        // the file: bytes -> profile -> the same bytes, values within one step; then through a real file
        var bytes = p.Bytes(); var q = CamProfile.Parse(bytes); if (q == null) return "profile: its own bytes are refused";
        var again = q.Bytes(); if (again.Length != bytes.Length) return "profile: round trip size"; for (int i = 0; i < bytes.Length; i++) if (again[i] != bytes[i]) return "profile: round trip differs at byte " + i;
        if (q.Rooms.Count != CamProfile.Max || q.Look == null || q.Look[1] != 0.6f || q.When[4] != p.When[4] || Math.Abs(q.Rooms[2][n - 1] - 0.11f) > 0.005f || Math.Abs(q.Noise[1][7] - 0.05f) > 0.001f) return "profile: round trip values";
        string f = Path.Combine(Path.GetTempPath(), "stillvoice-camtest-" + Guid.NewGuid().ToString("N") + ".profile");
        try
        {
            if (!p.Save(f) || p.Dirty) return "profile: save failed";
            var l = CamProfile.Load(f); if (l == null || l.Rooms.Count != CamProfile.Max || l.Look == null) return "profile: saved file not loaded";
            // damaged or foreign files are ignored, never an exception
            if (CamProfile.Load(f + ".missing") != null) return "profile: a missing file gave a profile";
            var cut = new byte[bytes.Length - 1000]; Array.Copy(bytes, cut, cut.Length); File.WriteAllBytes(f, cut); if (CamProfile.Load(f) != null) return "profile: a cut-off file was accepted";
            var bad = (byte[])bytes.Clone(); bad[4] = 99; if (CamProfile.Parse(bad) != null) return "profile: another version was accepted";
            bad = (byte[])bytes.Clone(); bad[0] = (byte)'X'; if (CamProfile.Parse(bad) != null) return "profile: a foreign file was accepted";
            bad = (byte[])bytes.Clone(); bad[12] = 200; if (CamProfile.Parse(bad) != null) return "profile: an impossible sample count was accepted";
            bad = (byte[])bytes.Clone(); BitConverter.GetBytes(float.NaN).CopyTo(bad, 17); if (CamProfile.Parse(bad) != null) return "profile: a broken look was accepted";
            var junk = new byte[5000]; new Random(1).NextBytes(junk); File.WriteAllBytes(f, junk); if (CamProfile.Load(f) != null) return "profile: random bytes were accepted";
            File.WriteAllBytes(f, new byte[0]); if (CamProfile.Load(f) != null || CamProfile.Parse(null) != null) return "profile: an empty file was accepted";
        }
        finally { try { File.Delete(f); } catch { } }
        p.Add(new float[3 * n], new float[n], true); if (p.Rooms.Count != 1) return "profile: Learn room did not start over";
        // one file per camera, and the name gives the device away to nobody
        string a1 = CamProfile.PathFor(@"\\?\USB#VID_1234&PID_5678#SERIAL42#{guid}\GLOBAL"), a2 = CamProfile.PathFor("other camera");
        if (a1 == a2 || a1.IndexOf("SERIAL42", StringComparison.OrdinalIgnoreCase) >= 0 || a1 != CamProfile.PathFor(@"\\?\usb#vid_1234&pid_5678#serial42#{GUID}\global") || !a1.EndsWith(".profile")) return "profile: file name per camera";
        return null;
    }

    public static string Run(string dir, bool cpu)
    {
        Report = "";
        // camera choice: our own camera is never offered; the saved one while it is there, else the first (and that is said)
        var all = CamOpt.Usable(new[] { "id-a", "id-sv", "id-b" }, new[] { "Webcam A", "Stillvoice Camera", "Webcam B" }); bool fell;
        if (all.Count != 2 || all[0].Key != "id-a" || all[1].Value != "Webcam B" || !CamOpt.IsOurs("stillvoice camera") || CamOpt.IsOurs(null)) return "cameras: Stillvoice Camera was not left out of the list";
        if (CamOpt.PickDevice(all, "ID-B", out fell) != 1 || fell) return "cameras: the saved camera was not picked";
        if (CamOpt.PickDevice(all, "id-gone", out fell) != 0 || !fell) return "cameras: a missing saved camera did not fall back to the first";
        if (CamOpt.PickDevice(all, "id-sv", out fell) != 0 || !fell) return "cameras: Stillvoice Camera could be picked";
        if (CamOpt.PickDevice(all, "", out fell) != 0 || fell || CamOpt.PickDevice(all, null, out fell) != 0 || fell) return "cameras: no saved camera is not the first one";
        if (CamOpt.PickDevice(CamOpt.Usable(new[] { "x" }, new[] { "Stillvoice Camera" }), "x", out fell) != -1) return "cameras: an empty list did not give -1";
        var lt = System.Diagnostics.Stopwatch.StartNew(); int found = CamDevices.List().Count;   // only lists them: no camera is opened
        Report += "INFO real cameras Windows lists (without Stillvoice Camera): " + found + ", asked in " + lt.ElapsedMilliseconds + " ms\r\n";
        if (lt.ElapsedMilliseconds >= 3000) return "cameras: Windows did not answer the list in time";
        string pe = ProfileTest(); if (pe != null) return pe;

        // mode and settings parsing
        if (CamOpt.ParseMode("remove") != CamMode.Remove || CamOpt.ParseMode(" REMOVE ") != CamMode.Remove) return "mode: remove not parsed";
        if (CamOpt.ParseMode("replace") != CamMode.Replace || CamOpt.ParseMode(null) != CamMode.Replace || CamOpt.ParseMode("junk") != CamMode.Replace) return "mode: default is not replace";
        Color c;
        if (!CamOpt.TryHex("#00FF00", out c) || c.R != 0 || c.G != 255 || c.B != 0) return "hex: good value rejected";
        if (CamOpt.TryHex("00FF0", out c) || CamOpt.TryHex("GG0000", out c) || CamOpt.TryHex(null, out c)) return "hex: bad value accepted";
        if (CamOpt.Hex(Color.FromArgb(1, 2, 255)) != "0102FF") return "hex: format";

        // background: remove = key colour, replace = the picture (cropped to fill), replace with nothing usable = dark grey
        int n = CamOpt.W * CamOpt.H * 4;
        var key = Color.FromArgb(255, 10, 200, 30); var rm = CamOpt.Background(CamMode.Remove, key, "ignored.png");
        for (int i = 0; i < n; i += 4) if (rm[i] != 30 || rm[i + 1] != 200 || rm[i + 2] != 10 || rm[i + 3] != 255) return "background: remove is not the key colour";
        var fb = CamOpt.Background(CamMode.Replace, key, Path.Combine(dir, "does-not-exist.png"));
        if (fb[0] != CamOpt.Fallback.B || fb[n - 2] != CamOpt.Fallback.R || fb[3] != 255) return "background: missing picture is not the plain fallback";
        string png = Path.Combine(Path.GetTempPath(), "stillvoice-camtest-" + Guid.NewGuid().ToString("N") + ".png");
        try
        {
            using (var b = new Bitmap(200, 100)) using (var g = Graphics.FromImage(b))
            {   // 2:1 picture, left half red, right half blue: must fill 16:9 by cropping the top and bottom, keeping the left/right split
                g.Clear(Color.Blue); g.FillRectangle(Brushes.Red, 0, 0, 100, 100); b.Save(png, System.Drawing.Imaging.ImageFormat.Png);
            }
            var rp = CamOpt.Background(CamMode.Replace, key, png); int mid = (CamOpt.H / 2) * CamOpt.W * 4;
            if (rp[mid + 100 * 4 + 2] != 255 || rp[mid + 100 * 4] != 0 || rp[mid + (CamOpt.W - 100) * 4] != 255 || rp[mid + (CamOpt.W - 100) * 4 + 2] != 0) return "background: replace picture not drawn left red / right blue";
        }
        finally { try { File.Delete(png); } catch { } }

        // camera frame -> 1280x720 (fill and crop)
        var small = new byte[640 * 480 * 4]; for (int y = 0; y < 480; y++) for (int x = 0; x < 640; x++) { int p = (y * 640 + x) * 4; small[p] = (byte)(x < 320 ? 10 : 20); small[p + 3] = 255; }
        var big = new byte[n]; CamOpt.Cover(small, 640, 480, 640 * 4, big);
        if (big[(360 * CamOpt.W + 100) * 4] != 10 || big[(360 * CamOpt.W + 1200) * 4] != 20) return "cover: left/right halves not kept";

        // frame rate choice, and "learn my outline" (change from the empty room, refinement of the person map)
        if (CamOpt.ParseFps("60") != 60 || CamOpt.ParseFps(" 30 ") != 30 || CamOpt.ParseFps(null) != 30 || CamOpt.ParseFps("45") != 30) return "fps: 30 is the default, only 60 is the option";
        int sn = CamOpt.Seg * CamOpt.Seg; var same = new float[3 * sn]; var other = new float[3 * sn]; for (int i = 0; i < other.Length; i++) other[i] = 1f / 0.5f;   // +1.0 in colour units everywhere
        foreach (float v in CamOpt.Change(same, same)) if (v != 0) return "learn: unchanged room reads as changed";
        foreach (float v in CamOpt.Change(other, same)) if (v != 1) return "learn: a different room reads as unchanged";
        var one = new float[sn]; var half = new float[sn]; var zero = new float[sn]; var o3 = new float[sn];
        for (int i = 0; i < sn; i++) { one[i] = 1f; half[i] = 0.4f; }
        CamOpt.Refine(one, zero, o3); if (Math.Abs(o3[0] - 0.04f) > 1e-5) return "refine: where nothing changed the model is not doubted (" + o3[0] + ")";
        CamOpt.Refine(one, one, o3); if (Math.Abs(o3[0] - 1f) > 1e-5) return "refine: a clear change with the model agreeing is not kept";
        CamOpt.Refine(half, one, o3); if (Math.Abs(o3[0] - 1f) > 1e-5) return "refine: a clear change under a weak model value is not lifted";
        // hair against a chair of the same colour: the model says person everywhere; the room changed only on the face/body (left). Hair just beside it is kept, a chair far away is dropped.
        var faceChg = new float[sn]; for (int y = 0; y < CamOpt.Seg; y++) for (int x = 0; x < 100; x++) faceChg[y * CamOpt.Seg + x] = 1f;
        CamOpt.Refine(one, faceChg, o3); int row0 = 200 * CamOpt.Seg; if (o3[row0 + 100 + 20] < 0.99f) return "refine: hair next to a clear change was dropped (" + o3[row0 + 120] + ")"; if (o3[row0 + 400] > 0.05f) return "refine: a far-away object the model calls person was kept (" + o3[row0 + 400] + ")";
        CamOpt.Refine(zero, one, o3); if (o3[0] != 0) return "refine: something new that the model does not see as a person was added";

        // closest person only: two blobs -> the bigger stays, the smaller goes; equal size -> the first stays; one blob or none -> untouched; a tiny part of the body stays
        int Sg = CamOpt.Seg; Func<int, int, int, int, float[]> blobs = delegate(int x0, int y0, int w, int h) { var a = new float[Sg * Sg]; for (int y = y0; y < y0 + h; y++) for (int x = x0; x < x0 + w; x++) a[y * Sg + x] = 1f; return a; };
        var two = blobs(20, 20, 200, 200); var far = blobs(300, 20, 100, 100); for (int i = 0; i < two.Length; i++) if (far[i] > 0) two[i] = 1f;
        CamOpt.KeepClosest(two); if (two[100 * Sg + 100] != 1f || two[50 * Sg + 350] != 0f) return "closest: of two people the bigger was not kept alone";
        var tie = blobs(20, 20, 100, 100); var tie2 = blobs(300, 20, 100, 100); for (int i = 0; i < tie.Length; i++) if (tie2[i] > 0) tie[i] = 1f;
        CamOpt.KeepClosest(tie); if (tie[50 * Sg + 50] != 1f || tie[50 * Sg + 350] != 0f) return "closest: a tie did not keep the first";
        var solo = blobs(20, 20, 200, 200); var soloCopy = (float[])solo.Clone(); CamOpt.KeepClosest(solo); for (int i = 0; i < solo.Length; i++) if (solo[i] != soloCopy[i]) return "closest: one person changed";
        var none = new float[Sg * Sg]; CamOpt.KeepClosest(none); foreach (float v in none) if (v != 0) return "closest: nobody changed";
        var hand = blobs(20, 20, 200, 200); var hnd = blobs(300, 20, 10, 10); for (int i = 0; i < hand.Length; i++) if (hnd[i] > 0) hand[i] = 1f;
        CamOpt.KeepClosest(hand); if (hand[25 * Sg + 305] != 1f) return "closest: a small part of the body was dropped";

        // smoothing between pictures: the old fixed blend, and the motion-aware one (still spot: a quarter of the change; moved spot: all of it)
        var tm = new float[sn]; var tp = new float[sn]; var sA = new float[3 * sn]; var sB = new float[3 * sn]; tm[0] = tm[1] = 1f; sB[1] = 0.4f;   // spot 1 moved by 0.2 colour units
        CamOpt.Temporal(tm, tp, sB, sA, true); if (Math.Abs(tm[0] - CamOpt.Still) > 1e-6 || tm[1] != 1f) return "smoothing: still " + tm[0] + ", moved " + tm[1];
        tm[0] = tm[1] = 1f; CamOpt.Temporal(tm, tp, sB, sA, false); if (Math.Abs(tm[0] - CamOpt.Smooth) > 1e-6 || Math.Abs(tm[1] - CamOpt.Smooth) > 1e-6) return "smoothing: the old fixed blend changed";
        // "learn my look": where the person is and how big; nobody in view; and the preference for that spot (the comparison with the old behaviour is in Eval)
        var me = blobs(206, 256, 100, 200); var lk = CamOpt.Blob(me);
        if (Math.Abs(lk[0] - 255.5f / Sg) > 1e-4 || Math.Abs(lk[1] - 355.5f / Sg) > 1e-4 || Math.Abs(lk[2] - 20000f / (Sg * Sg)) > 1e-6) return "look: centre and size (" + lk[0] + ", " + lk[1] + ", " + lk[2] + ")";
        if (!CamOpt.Empty(none) || CamOpt.Empty(me) || CamOpt.Blob(none)[2] != 0) return "look: nobody in view";
        var solo2 = (float[])me.Clone(); CamOpt.KeepClosest(solo2, lk); for (int i = 0; i < me.Length; i++) if (solo2[i] != me[i]) return "look: one person changed";
        string ev = Eval(); if (ev != null) return ev;

        // the GPU graph
        string model = Path.Combine(dir, CamGpu.ModelFile);
        if (!File.Exists(model)) return "model " + CamGpu.ModelFile + " not found next to the exe";
        CamGpu gpu;
        try { gpu = new CamGpu(model, !cpu); } catch (Exception e) { return "model could not start: " + e.Message; }
        using (gpu)
        {
            if (!cpu && !gpu.Gpu) return "gpu: asked for the GPU but " + gpu.DeviceInfo;
            if (cpu && gpu.Gpu) return "gpu: asked for the CPU but got " + gpu.DeviceInfo;
            var frame = new byte[n]; var bg = new byte[n];
            for (int i = 0; i < n; i++) { frame[i] = (byte)(i * 7 + (i >> 9)); bg[i] = (byte)(i * 13 + 91); }
            for (int i = 3; i < n; i += 4) { frame[i] = 255; bg[i] = 255; }
            var sal = new float[CamOpt.Seg * CamOpt.Seg]; for (int y = 0; y < CamOpt.Seg; y++) for (int x = 0; x < CamOpt.Seg; x++) sal[y * CamOpt.Seg + x] = x / (CamOpt.Seg - 1f);   // left = background, right = person, ramp between
            string d = Diff("blend vs CPU reference", gpu.ComposeWith(frame, bg, sal), CamOpt.ReferenceBlend(frame, bg, sal), 2, 0.001);
            if (d != null) return d;
            var left = gpu.ComposeWith(frame, bg, sal); int row = (CamOpt.H / 2) * CamOpt.W * 4;
            if (left[row] != bg[row] || left[row + (CamOpt.W - 1) * 4] != frame[row + (CamOpt.W - 1) * 4]) return "blend: left edge is not the background or right edge not the person";

            // the real segmentation model, chained into the blend on the GPU: must agree with blending its own mask
            for (int y = 0; y < CamOpt.H; y++) for (int x = 0; x < CamOpt.W; x++) { int p = (y * CamOpt.W + x) * 4; bool inside = (x - 640) * (x - 640) / 90000.0 + (y - 400) * (y - 400) / 90000.0 < 1; frame[p] = (byte)(inside ? 200 : 40); frame[p + 1] = (byte)(inside ? 170 : 60); frame[p + 2] = (byte)(inside ? 150 : 90); }
            var map = gpu.Segment(frame); float lo = float.MaxValue, hi = float.MinValue; foreach (float v in map) { if (float.IsNaN(v)) return "model: NaN in the person map"; lo = Math.Min(lo, v); hi = Math.Max(hi, v); }
            if (map.Length != CamOpt.Seg * CamOpt.Seg || lo < -0.01f || hi > 1.01f) return "model: person map is not 512x512 in 0..1 (" + lo + ".." + hi + ")";
            d = Diff("model + blend on the GPU vs CPU reference", gpu.Process(frame, bg), CamOpt.ReferenceBlend(frame, bg, map), 2, 0.001);
            if (d != null) return d;
            // learned room = this very picture: nothing is new, so the person is dropped and the background shows. And the person map is smoothed between pictures.
            var prof = new CamProfile(); prof.Add(gpu.Sample(frame), new float[sn], true);
            gpu.Profile = prof; d = Diff("learned room: person removed", gpu.Process(frame, bg), bg, 2, 0.001);
            if (d != null) return d;
            // auto-update: the room got a little brighter and nobody is in view. Off: the sample stays. On: it follows.
            var brighter = (byte[])frame.Clone(); for (int i = 0; i < n; i++) if (i % 4 != 3) brighter[i] = (byte)(brighter[i] + 6);
            var target = gpu.Sample(brighter); Func<double> gap = delegate { double t = 0; for (int i = 0; i < target.Length; i++) t += Math.Abs(target[i] - prof.Rooms[0][i]); return t / target.Length; };
            double g0 = gap(); gpu.EmptyHold = 0; for (int i = 0; i < 12; i++) gpu.Process(brighter, bg); if (gap() != g0) return "auto-update: the room sample moved while switched off";
            gpu.AutoUpdate = true; for (int i = 0; i < 12; i++) gpu.Process(brighter, bg); if (!(gap() < g0 * 0.95)) return "auto-update: the room sample did not follow the light (" + g0 + " -> " + gap() + ")";
            // ...but not while a person is in view: against a different room the model's person stays, so nothing is "empty"
            var prof2 = new CamProfile(); prof2.Add(gpu.Sample(bg), new float[sn], true); var keep = (float[])prof2.Rooms[0].Clone(); gpu.Profile = prof2;
            for (int i = 0; i < 12; i++) gpu.Process(frame, bg);
            if (!CamOpt.Empty(gpu.Mask)) for (int i = 0; i < keep.Length; i++) if (keep[i] != prof2.Rooms[0][i]) return "auto-update: the room sample changed with a person in view";
            gpu.Profile = null; gpu.AutoUpdate = false;
            gpu.Process(frame, bg); var sw = System.Diagnostics.Stopwatch.StartNew(); for (int i = 0; i < 20; i++) gpu.Process(frame, bg);   // warm-up done above
            newMs = sw.Elapsed.TotalMilliseconds / 20;
            LastDevice = gpu.DeviceInfo + ", " + newMs.ToString("0.0") + " ms per picture (1280x720)";
        }
        // the old pipeline on the same device: its graph must still match its own CPU reference, and its time is the "before" of the comparison
        using (var old = new CamGpu(model, !cpu, true))
        {
            var frame = new byte[n]; var bg = new byte[n];
            for (int i = 0; i < n; i++) { frame[i] = (byte)(i * 7 + (i >> 9)); bg[i] = (byte)(i * 13 + 91); }
            var sal = new float[sn]; for (int y = 0; y < Sg; y++) for (int x = 0; x < Sg; x++) sal[y * Sg + x] = x / (Sg - 1f);
            string d = Diff("old blend vs its CPU reference", old.ComposeWith(frame, bg, sal), CamOpt.ReferenceBlend(frame, bg, sal, false), 2, 0.001);
            if (d != null) return d;
            old.Process(frame, bg); old.Process(frame, bg); var sw = System.Diagnostics.Stopwatch.StartNew(); for (int i = 0; i < 20; i++) old.Process(frame, bg);
            Say("time per 1280x720 picture on " + old.DeviceInfo, sw.Elapsed.TotalMilliseconds / 20, newMs, "ms");
        }
        return null;
    }
    public static string LastDevice = ""; static double newMs;
}
