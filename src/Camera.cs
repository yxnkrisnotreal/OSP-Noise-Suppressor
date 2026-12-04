using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using Windows.AI.MachineLearning;
using Windows.Devices.Enumeration;
using Windows.Foundation;
using Windows.Media.Capture;
using Windows.Media.Capture.Frames;
using Windows.Media.MediaProperties;

// Virtual camera ("Stillvoice Camera", Windows 11): camera -> person cut-out on the GPU -> background replaced or keyed out -> shared memory
// -> StillvoiceCamera.dll (camera\vcam.cpp, loaded by Windows' Frame Server) -> OBS / Teams / browsers see it as a webcam.
// The GPU does the whole picture work through Windows ML / DirectML, like the noise model: U2-Net-P finds the person, then a small
// compositing graph (built below, run by the same engine) resizes the mask to full size and blends frame and background.
// The CPU only copies and scales the camera frame. Windows virtual cameras carry no transparency, so "remove" paints a solid key colour.
enum CamMode { Replace, Remove }

static class CamOpt
{
    public const int W = 1280, H = 720, Seg = 512;   // output picture (the DLL expects exactly this) and the model's input size
    public static readonly Color Fallback = Color.FromArgb(32, 32, 32);   // "replace" with no usable picture chosen
    public const string DefaultKey = "00FF00";

    public static CamMode ParseMode(string s) { return string.Equals((s ?? "").Trim(), "remove", StringComparison.OrdinalIgnoreCase) ? CamMode.Remove : CamMode.Replace; }
    public static string Name(CamMode m) { return m == CamMode.Remove ? "remove" : "replace"; }
    public static bool TryHex(string s, out Color c)
    {
        c = Color.Empty; int v;
        if (s == null) return false;
        s = s.Trim().TrimStart('#');
        if (s.Length != 6 || !int.TryParse(s, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out v)) return false;
        c = Color.FromArgb(255, (v >> 16) & 255, (v >> 8) & 255, v & 255); return true;
    }
    public static string Hex(Color c) { return c.R.ToString("X2") + c.G.ToString("X2") + c.B.ToString("X2"); }
    public static int ParseFps(string s) { return (s ?? "").Trim() == "60" ? 60 : 30; }   // 30 is the default, 60 the option

    // Camera choice. Our own virtual camera is never offered or opened (it would show itself). The saved camera is used when it is still
    // connected, else the first one Windows lists; fallback says the saved one is gone. -1: no camera at all.
    public static bool IsOurs(string name) { return (name ?? "").IndexOf("Stillvoice", StringComparison.OrdinalIgnoreCase) >= 0; }
    public static List<KeyValuePair<string, string>> Usable(IList<string> ids, IList<string> names)   // id, name
    {
        var l = new List<KeyValuePair<string, string>>();
        for (int i = 0; i < ids.Count; i++) if (!IsOurs(names[i])) l.Add(new KeyValuePair<string, string>(ids[i], names[i]));
        return l;
    }
    public static int PickDevice(List<KeyValuePair<string, string>> usable, string saved, out bool fallback)
    {
        saved = (saved ?? "").Trim(); fallback = false;
        for (int i = 0; i < usable.Count; i++) if (saved.Length > 0 && string.Equals(usable[i].Key, saved, StringComparison.OrdinalIgnoreCase)) return i;
        fallback = saved.Length > 0; return usable.Count > 0 ? 0 : -1;
    }

    // "Learn my outline": the model's person map is corrected with what the camera saw of the empty room. seg and learned are the model's input
    // layout (3 planes of Seg x Seg, ImageNet-normalised). Change() = how much each spot differs from the empty room, 0 (same) to 1 (different).
    public const float Smooth = 0.6f;   // the old fixed weight of the newest person map (kept for the before/after comparison in the tests)
    // Steadier edges without a trail: where the picture itself did not move since the last one, a change of the person map is flicker and only
    // Still of it is taken; where the picture moved (MoveLo..MoveHi, in 0..1 colour units) the new map is followed, fully from MoveHi on.
    public const float Still = 0.25f, MoveLo = 0.02f, MoveHi = 0.10f;
    public static void Temporal(float[] m, float[] prev, float[] seg, float[] prevSeg, bool motionAware)
    {
        int n = m.Length;
        for (int i = 0; i < n; i++)
        {
            float w = Smooth;
            if (motionAware)
            {
                float d = 0; for (int c = 0; c < 3; c++) d = Math.Max(d, Math.Abs(seg[c * n + i] - prevSeg[c * n + i]));
                w = Still + (1 - Still) * Math.Min(1f, Math.Max(0f, (d * 0.5f - MoveLo) / (MoveHi - MoveLo)));
            }
            m[i] = prev[i] + (m[i] - prev[i]) * w;
        }
    }
    // noise (optional): how much each spot of the empty room flickered while it was learned (standard deviation, 0..1 colour units). A steady
    // spot then counts as changed sooner and a restless one (a screen, a lamp) later, instead of the same 0.06 everywhere.
    public static float NoiseFloor(float sigma) { return Math.Min(0.15f, Math.Max(0.03f, 0.02f + 3f * sigma)); }
    public static float[] Change(float[] seg, float[] learned, float[] noise = null)
    {
        int n = Seg * Seg; var d = new float[n]; var s = new float[n];
        for (int i = 0; i < n; i++)
        {
            float m = 0; for (int c = 0; c < 3; c++) m = Math.Max(m, Math.Abs(seg[c * n + i] - learned[c * n + i]));
            d[i] = m * 0.5f;   // back to 0..1 colour units (the normalisation divides by 0.5)
        }
        for (int y = 0; y < Seg; y++)
            for (int x = 0; x < Seg; x++)
            {
                float t = 0; int k = 0;
                for (int dy = -1; dy <= 1; dy++) for (int dx = -1; dx <= 1; dx++) { int yy = y + dy, xx = x + dx; if (yy < 0 || xx < 0 || yy >= Seg || xx >= Seg) continue; t += d[yy * Seg + xx]; k++; }
                float lo = noise == null ? 0.06f : NoiseFloor(noise[y * Seg + x]);
                s[y * Seg + x] = Math.Min(1f, Math.Max(0f, (t / k - lo) / 0.12f));   // below lo (0.06 without a noise map) is camera noise, 0.12 above it is certainly something new
            }
        return s;
    }
    // The model (semantic: it knows what a person and hair look like) decides. The empty-room change only doubts it where the change is far from
    // anything clearly new: a chair the model wrongly calls person, alone. Hair that matches the chair behind it sits next to the face and
    // shoulders, so it is within Near of a clear change and keeps the model's answer. Near = 8 cells on the 128x128 grid = 32 cells of Seg.
    public const int Near = 8;
    // Only the closest person: the app has no face detector and no depth, so each separate blob of the person map is one person and the largest
    // (the nearest to the camera looks biggest) is kept. Ties: the first in reading order. Blobs under MinorShare of it are kept (a hand or a
    // hair wisp the threshold cut off the body). One person, or nobody: the map is returned unchanged.
    // look (optional, from "Learn my look"): where you usually sit and how big you are, { centre x, centre y, share of the picture }, all 0..1.
    // A blob then counts for less the further it is from that spot and the more its size differs, so somebody bigger at the side does not win.
    public const float MinorShare = 0.05f, BlobLevel = 0.15f, CoreLevel = 0.5f, LookReach = 0.2f;
    public static float[] Blob(float[] m)   // { centre x, centre y, share } of everything that is clearly person
    {
        double sx = 0, sy = 0; int a = 0;
        for (int i = 0; i < m.Length; i++) if (m[i] >= CoreLevel) { a++; sx += i % Seg; sy += i / Seg; }
        return a == 0 ? new float[3] : new[] { (float)(sx / a / Seg), (float)(sy / a / Seg), (float)a / m.Length };
    }
    public static bool Empty(float[] m) { return Blob(m)[2] < 0.002f; }   // nobody in view: under 0.2 % of the picture is clearly person
    public static void KeepClosest(float[] m, float[] look = null)
    {
        int n = m.Length, S = Seg; var lab = new int[n]; var stack = new int[n]; var core = new System.Collections.Generic.List<int>(); core.Add(0);
        var score = new List<double>(); score.Add(0);
        for (int st = 0; st < n; st++)
        {
            if (lab[st] != 0 || m[st] < BlobLevel) continue;
            int id = core.Count, sp = 0, area = 0; core.Add(0); lab[st] = id; stack[sp++] = st; double sx = 0, sy = 0;
            while (sp > 0)
            {
                int i = stack[--sp]; int x = i % S;
                if (m[i] >= CoreLevel) { area++; sx += x; sy += i / S; }
                if (x > 0 && lab[i - 1] == 0 && m[i - 1] >= BlobLevel) { lab[i - 1] = id; stack[sp++] = i - 1; }
                if (x < S - 1 && lab[i + 1] == 0 && m[i + 1] >= BlobLevel) { lab[i + 1] = id; stack[sp++] = i + 1; }
                if (i >= S && lab[i - S] == 0 && m[i - S] >= BlobLevel) { lab[i - S] = id; stack[sp++] = i - S; }
                if (i < n - S && lab[i + S] == 0 && m[i + S] >= BlobLevel) { lab[i + S] = id; stack[sp++] = i + S; }
            }
            core[id] = area; double sc = area;
            if (look != null && area > 0)
            {
                double dx = sx / area / S - look[0], dy = sy / area / S - look[1], a = (double)area / n;
                sc = area / (1 + (dx * dx + dy * dy) / (LookReach * LookReach)) * Math.Sqrt(Math.Min(a, look[2]) / Math.Max(a, look[2]));
            }
            score.Add(sc);
        }
        if (core.Count <= 2) return;
        int best = 1; for (int k = 2; k < core.Count; k++) if (score[k] > score[best]) best = k;   // strict >: the first blob wins a tie
        for (int i = 0; i < n; i++) { int l = lab[i]; if (l != 0 && l != best && core[l] >= MinorShare * core[best]) m[i] = 0; }
    }
    public static void Refine(float[] m, float[] change, float[] o)
    {
        int g = Seg / 4; var blk = new float[g * g]; var near = new float[g * g];
        for (int y = 0; y < Seg; y++) for (int x = 0; x < Seg; x++) { int k = (y / 4) * g + x / 4; if (change[y * Seg + x] > blk[k]) blk[k] = change[y * Seg + x]; }
        for (int y = 0; y < g; y++) for (int x = 0; x < g; x++)
        {
            float mx = 0; for (int dy = -Near; dy <= Near; dy++) for (int dx = -Near; dx <= Near; dx++) { int yy = y + dy, xx = x + dx; if (yy < 0 || xx < 0 || yy >= g || xx >= g) continue; if (blk[yy * g + xx] > mx) mx = blk[yy * g + xx]; }
            near[y * g + x] = mx;
        }
        for (int y = 0; y < Seg; y++) for (int x = 0; x < Seg; x++)
        {
            int i = y * Seg + x; float s = change[i], nr = near[(y / 4) * g + x / 4], mi = m[i];
            o[i] = Math.Max(mi * (0.04f + 0.96f * nr), s * s * Math.Min(1f, mi * 2.5f));
        }
    }

    // The picture that ends up behind the person, as BGRA W x H. remove: the key colour. replace: the chosen picture scaled to fill (cropped), or dark grey if it cannot be read.
    public static byte[] Background(CamMode m, Color key, string imagePath)
    {
        var px = new byte[W * H * 4];
        if (m == CamMode.Replace && !string.IsNullOrEmpty(imagePath))
        {
            try
            {
                using (var src = new Bitmap(imagePath)) using (var bmp = new Bitmap(W, H, PixelFormat.Format32bppArgb)) using (var g = Graphics.FromImage(bmp))
                {
                    float s = Math.Max((float)W / src.Width, (float)H / src.Height), dw = src.Width * s, dh = src.Height * s;
                    g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic; g.DrawImage(src, (W - dw) / 2, (H - dh) / 2, dw, dh);
                    var d = bmp.LockBits(new Rectangle(0, 0, W, H), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                    Marshal.Copy(d.Scan0, px, 0, px.Length); bmp.UnlockBits(d);
                    for (int i = 3; i < px.Length; i += 4) px[i] = 255;
                    return px;
                }
            }
            catch { }   // missing or not a picture: fall through to the plain colour
        }
        Color c = m == CamMode.Remove ? key : Fallback;
        for (int i = 0; i < px.Length; i += 4) { px[i] = c.B; px[i + 1] = c.G; px[i + 2] = c.R; px[i + 3] = 255; }
        return px;
    }

    // Camera frame (BGRA, any size, rows 'stride' bytes apart) -> W x H, scaled to fill and centre-cropped, nearest neighbour.
    public static void Cover(byte[] src, int sw, int sh, int stride, byte[] dst)
    {
        if (sw == W && sh == H && stride == W * 4) { Buffer.BlockCopy(src, 0, dst, 0, W * H * 4); return; }
        var s = new int[(stride / 4) * sh]; Buffer.BlockCopy(src, 0, s, 0, Math.Min(src.Length, s.Length * 4));
        var o = new int[W * H];
        float sc = Math.Max((float)W / sw, (float)H / sh), offX = (sw - W / sc) / 2, offY = (sh - H / sc) / 2;
        var xm = new int[W]; for (int x = 0; x < W; x++) xm[x] = Math.Min(sw - 1, Math.Max(0, (int)((x + 0.5f) / sc + offX)));
        for (int y = 0; y < H; y++)
        {
            int row = Math.Min(sh - 1, Math.Max(0, (int)((y + 0.5f) / sc + offY))) * (stride / 4);
            for (int x = 0; x < W; x++) o[y * W + x] = s[row + xm[x]];
        }
        Buffer.BlockCopy(o, 0, dst, 0, W * H * 4);
    }

    // CPU reference of what the GPU graph computes (used by the tests): mask -> contrast -> full-size alpha -> blend. sal is Seg x Seg.
    // guided = false is the old way: the mask is simply stretched to full size (bilinear), so its edge is as coarse as the model's 512 grid.
    // guided = true (what the app does): a fast guided filter. On the mask's own 512 grid (the picture shrunk to it) it finds, per neighbourhood,
    // the straight line alpha = a * brightness + b that fits the mask best; a and b are stretched to full size and applied to the full-size
    // picture, so the edge follows the real picture (hair against a wall) instead of the grid. How much to trust that is the share of the
    // neighbourhood's brightness spread that is not noise (0 on a flat spot, where the plain stretched mask is used as before).
    public const int GuideR = 2; public const float GuideEps = 5e-4f;
    static float[] Resize(float[] s, int sw, int sh, int dw, int dh)   // bilinear, pixel centres aligned (ONNX Resize "linear", half_pixel)
    {
        var o = new float[dw * dh]; float kx = (float)sw / dw, ky = (float)sh / dh;
        for (int y = 0; y < dh; y++)
        {
            float fy = Math.Min(sh - 1f, Math.Max(0f, (y + 0.5f) * ky - 0.5f)); int y0 = (int)fy, y1 = Math.Min(sh - 1, y0 + 1); float wy = fy - y0;
            for (int x = 0; x < dw; x++)
            {
                float fx = Math.Min(sw - 1f, Math.Max(0f, (x + 0.5f) * kx - 0.5f)); int x0 = (int)fx, x1 = Math.Min(sw - 1, x0 + 1); float wx = fx - x0;
                o[y * dw + x] = (s[y0 * sw + x0] * (1 - wx) + s[y0 * sw + x1] * wx) * (1 - wy) + (s[y1 * sw + x0] * (1 - wx) + s[y1 * sw + x1] * wx) * wy;
            }
        }
        return o;
    }
    static float[] Box(float[] s, int w, int h)   // average of the (2 GuideR + 1) square around each spot, counting only what is inside the picture
    {
        var t = new float[w * h]; var o = new float[w * h];
        for (int y = 0; y < h; y++) for (int x = 0; x < w; x++) { float a = 0; for (int k = Math.Max(0, x - GuideR); k <= Math.Min(w - 1, x + GuideR); k++) a += s[y * w + k]; t[y * w + x] = a; }
        for (int y = 0; y < h; y++) for (int x = 0; x < w; x++)
        {
            float a = 0; int y0 = Math.Max(0, y - GuideR), y1 = Math.Min(h - 1, y + GuideR); for (int k = y0; k <= y1; k++) a += t[k * w + x];
            o[y * w + x] = a / ((y1 - y0 + 1) * (Math.Min(w - 1, x + GuideR) - Math.Max(0, x - GuideR) + 1));
        }
        return o;
    }
    public static float[] Alpha(byte[] frame, float[] sal, bool guided)   // W x H, 0 (background) .. 1 (person)
    {
        var a = new float[Seg * Seg]; for (int i = 0; i < a.Length; i++) a[i] = Math.Min(1f, Math.Max(0f, (sal[i] - Lo) * K));
        if (!guided) return Resize(a, Seg, Seg, W, H);
        int lw = W / 2, lh = H / 2, ln = lw * lh; var I = new float[W * H]; var Il = new float[ln];
        for (int i = 0; i < I.Length; i++) I[i] = frame[i * 4] * (0.114f / 255) + frame[i * 4 + 1] * (0.587f / 255) + frame[i * 4 + 2] * (0.299f / 255);
        for (int y = 0; y < lh; y++) for (int x = 0; x < lw; x++) { int p = 2 * y * W + 2 * x; Il[y * lw + x] = (I[p] + I[p + 1] + I[p + W] + I[p + W + 1]) / 4; }
        int n = Seg * Seg; var Is = Resize(Il, lw, lh, Seg, Seg); var II = new float[n]; var Ip = new float[n];
        for (int i = 0; i < n; i++) { II[i] = Is[i] * Is[i]; Ip[i] = Is[i] * a[i]; }
        float[] mI = Box(Is, Seg, Seg), mp = Box(a, Seg, Seg), cII = Box(II, Seg, Seg), cIp = Box(Ip, Seg, Seg); var ca = new float[n]; var cb = new float[n]; var cf = new float[n];
        for (int i = 0; i < n; i++) { float var = cII[i] - mI[i] * mI[i], ve = var + GuideEps; ca[i] = (cIp[i] - mI[i] * mp[i]) / ve; cb[i] = mp[i] - ca[i] * mI[i]; cf[i] = var / ve; }
        float[] A = Resize(Box(ca, Seg, Seg), Seg, Seg, W, H), B = Resize(Box(cb, Seg, Seg), Seg, Seg, W, H), C = Resize(Box(cf, Seg, Seg), Seg, Seg, W, H), P = Resize(a, Seg, Seg, W, H);
        for (int i = 0; i < P.Length; i++) P[i] += (Math.Min(1f, Math.Max(0f, A[i] * I[i] + B[i])) - P[i]) * C[i];
        return P;
    }
    public static byte[] ReferenceBlend(byte[] frame, byte[] bg, float[] sal, bool guided = true)
    {
        var al = Alpha(frame, sal, guided); var o = new byte[W * H * 4];
        for (int i = 0; i < o.Length; i++) o[i] = (byte)(bg[i] + (frame[i] - bg[i]) * al[i / 4] + 0.5f);
        return o;
    }
    public const float Lo = 0.05f, K = 1.15f;   // matte below 0.05 = background, above ~0.92 = person, linear in between (the model already gives a soft matte, so only a gentle stretch)
}

// Just enough protobuf to write an ONNX model by hand (no ONNX library needed).
class Pb
{
    readonly List<byte> b = new List<byte>();
    public byte[] Bytes() { return b.ToArray(); }
    void Var(ulong v) { while (v >= 0x80) { b.Add((byte)(v | 0x80)); v >>= 7; } b.Add((byte)v); }
    public Pb I(int f, long v) { Var((ulong)f << 3); Var((ulong)v); return this; }
    public Pb Raw(int f, byte[] d) { Var(((ulong)f << 3) | 2); Var((ulong)d.Length); b.AddRange(d); return this; }
    public Pb S(int f, string s) { return Raw(f, Encoding.UTF8.GetBytes(s)); }
    public Pb M(int f, Pb m) { return Raw(f, m.Bytes()); }
}

static class Onnx
{
    static Pb Node(string op, string[] ins, string outp, params Pb[] attrs) { var n = new Pb(); foreach (string i in ins) n.S(1, i); n.S(2, outp); n.S(3, outp); n.S(4, op); foreach (Pb a in attrs) n.M(5, a); return n; }
    static Pb AttrInt(string name, long v) { return new Pb().S(1, name).I(3, v).I(20, 2); }
    static Pb AttrStr(string name, string v) { return new Pb().S(1, name).Raw(4, Encoding.UTF8.GetBytes(v)).I(20, 3); }
    static Pb AttrInts(string name, params long[] v) { var a = new Pb().S(1, name); foreach (long x in v) a.I(8, x); return a.I(20, 7); }
    static Pb Floats(string name, params float[] v) { var raw = new byte[4 * v.Length]; Buffer.BlockCopy(v, 0, raw, 0, raw.Length); return new Pb().I(1, v.Length).I(2, 1).S(8, name).Raw(9, raw); }
    static Pb Scalar(string name, float v) { return new Pb().I(2, 1).S(8, name).Raw(9, BitConverter.GetBytes(v)); }   // rank-0 float tensor
    static Pb Ints(string name, params long[] v) { var raw = new byte[8 * v.Length]; for (int i = 0; i < v.Length; i++) BitConverter.GetBytes(v[i]).CopyTo(raw, 8 * i); return new Pb().I(1, v.Length).I(2, 7).S(8, name).Raw(9, raw); }
    static Pb Info(string name, int elem, params long[] dims) { var sh = new Pb(); foreach (long d in dims) sh.M(1, new Pb().I(1, d)); return new Pb().S(1, name).M(2, new Pb().M(1, new Pb().I(1, elem).M(2, sh))); }   // elem: 1 float, 2 uint8

    // out = bg + (frame - bg) * alpha, all bytes, on the GPU. frame, bg, out: uint8 [1,h,w,4] (BGRA). sal: float [1,1,s,s], the model's person map.
    // alpha: the person map at full size. guided = the fast guided filter of CamOpt.Alpha (same steps, same names), else a plain bilinear stretch.
    public static byte[] Composite(int w, int h, int s, bool guided)
    {
        var g = new Pb(); Action<string, string, string, string> op = delegate(string o, string a, string b, string r) { g.M(1, Node(o, new[] { a, b }, r)); };
        Action<string, string, string> size = delegate(string a, string sz, string r) { g.M(1, Node("Resize", new[] { a, "", "", sz }, r, AttrStr("mode", "linear"))); };
        Action<string, string> box = delegate(string a, string r) { int k = 2 * CamOpt.GuideR + 1; g.M(1, Node("AveragePool", new[] { a }, r, AttrInts("kernel_shape", k, k), AttrInts("pads", CamOpt.GuideR, CamOpt.GuideR, CamOpt.GuideR, CamOpt.GuideR))); };
        op("Sub", "sal", "c_lo", "t1"); op("Mul", "t1", "c_k", "t2");
        g.M(1, Node("Clip", new[] { "t2", "c_0", "c_1" }, "t3"));
        g.M(1, Node("Cast", new[] { "frame" }, "f", AttrInt("to", 1)));
        if (!guided) size("t3", "sizes", "alpha");
        else
        {
            size("t3", "sizes", "P");
            op("Mul", "f", "c_gray", "gw"); op("ReduceSum", "gw", "ax3", "g1"); op("Reshape", "g1", "shape_i", "I");   // brightness, [1,1,h,w]
            g.M(1, Node("AveragePool", new[] { "I" }, "Il", AttrInts("kernel_shape", 2, 2), AttrInts("strides", 2, 2)));
            size("Il", "sizes_s", "Is");   // the picture's brightness on the mask's grid
            op("Mul", "Is", "Is", "II"); op("Mul", "Is", "t3", "Ip");
            box("Is", "mI"); box("t3", "mp"); box("II", "cII"); box("Ip", "cIp");
            op("Mul", "mI", "mp", "mImp"); op("Sub", "cIp", "mImp", "cov"); op("Mul", "mI", "mI", "mI2"); op("Sub", "cII", "mI2", "var"); op("Add", "var", "c_eps", "ve");
            op("Div", "cov", "ve", "ca"); op("Mul", "ca", "mI", "camI"); op("Sub", "mp", "camI", "cb"); op("Div", "var", "ve", "cf");
            box("ca", "ma"); box("cb", "mb"); box("cf", "mc"); size("ma", "sizes", "A"); size("mb", "sizes", "B"); size("mc", "sizes", "C");
            op("Mul", "A", "I", "AI"); op("Add", "AI", "B", "q");
            g.M(1, Node("Clip", new[] { "q", "c_0", "c_1" }, "qc"));
            op("Sub", "qc", "P", "dq"); op("Mul", "dq", "C", "dqc"); op("Add", "P", "dqc", "alpha");
        }
        op("Reshape", "alpha", "shape", "alpha4");
        g.M(1, Node("Cast", new[] { "bg" }, "b", AttrInt("to", 1)));
        op("Sub", "f", "b", "d"); op("Mul", "d", "alpha4", "m"); op("Add", "b", "m", "o1"); op("Add", "o1", "c_half", "o2");
        g.M(1, Node("Cast", new[] { "o2" }, "out", AttrInt("to", 2)));
        g.S(2, "composite");
        g.M(5, Scalar("c_lo", CamOpt.Lo)); g.M(5, Scalar("c_k", CamOpt.K)); g.M(5, Scalar("c_0", 0f)); g.M(5, Scalar("c_1", 1f)); g.M(5, Scalar("c_half", 0.5f));
        g.M(5, Ints("sizes", 1, 1, h, w)); g.M(5, Ints("shape", 1, h, w, 1));
        if (guided)
        {
            g.M(5, Scalar("c_eps", CamOpt.GuideEps)); g.M(5, Floats("c_gray", 0.114f / 255, 0.587f / 255, 0.299f / 255, 0f));
            g.M(5, Ints("sizes_s", 1, 1, s, s)); g.M(5, Ints("shape_i", 1, 1, h, w)); g.M(5, Ints("ax3", 3));
        }
        g.M(11, Info("frame", 2, 1, h, w, 4)); g.M(11, Info("sal", 1, 1, 1, s, s)); g.M(11, Info("bg", 2, 1, h, w, 4));
        g.M(12, Info("out", 2, 1, h, w, 4));
        return new Pb().I(1, 7).S(2, "stillvoice").M(8, new Pb().I(2, 13)).M(7, g).Bytes();
    }
}

[ComImport, Guid("5B0D3235-4DBA-4D44-865E-8F1D0E4FD04D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IMemoryBufferByteAccess { void GetBuffer(out IntPtr buffer, out uint capacity); }

// The GPU part: person map + blend. Frames in and out are BGRA, CamOpt.W x CamOpt.H.
class CamGpu : IDisposable
{
    // Pinned SHA-256 of the person-matting model (MODNet portrait matting, Apache-2.0, ONNX export). It gives a soft matte that keeps hair. A swapped or damaged file is refused.
    public const string ModelFile = "modnet.onnx", ModelSha = "07C308CF0FC7E6E8B2065A12ED7FC07E1DE8FEBB7DC7839D7B7F15DD66584DF9";
    public readonly bool Gpu; public readonly string DeviceInfo;
    public double LastMs;
    readonly LearningModelSession seg, comp; readonly LearningModelBinding sb, cb; readonly string segIn, segOut;
    readonly TensorFloat sal; readonly TensorUInt8Bit outT; float[] segBuf = new float[3 * CamOpt.Seg * CamOpt.Seg], prevSeg = new float[3 * CamOpt.Seg * CamOpt.Seg];
    byte[] bgSeen; TensorUInt8Bit bgT;
    static readonly long[] Pic = { 1, CamOpt.H, CamOpt.W, 4 };
    CamProfile profile; float[] prevMask; int pick, frameNo; DateTime emptyFrom = DateTime.MaxValue;   // the saved profile (or null), the last person map (for steadier edges)
    readonly bool classic;   // true: the pipeline as it was before (plain stretch of the mask, fixed 0.6 smoothing, biggest blob). Only the tests use it, to compare.
    public CamProfile Profile { get { return profile; } set { profile = value; prevMask = null; pick = 0; emptyFrom = DateTime.MaxValue; } }
    public float[] Mask { get { return prevMask; } }   // the person map of the last picture
    public bool AutoUpdate; public double EmptyHold = 4;   // keep the room sample up to date once nobody has been in view for EmptyHold seconds
    public float[] Sample(byte[] frame) { var a = new float[3 * CamOpt.Seg * CamOpt.Seg]; Prep(frame, a); return a; }   // a frame as the model sees it, for learning

    public CamGpu(string modelPath, bool gpu, bool classic = false)
    {
        this.classic = classic;
        string got; using (var sha = SHA256.Create()) using (var fs = File.OpenRead(modelPath)) got = BitConverter.ToString(sha.ComputeHash(fs)).Replace("-", "");
        if (!got.Equals(ModelSha, StringComparison.OrdinalIgnoreCase)) throw new Exception("The camera model " + ModelFile + " is not the expected file (wrong or damaged). Delete it and run get-models.bat again.");
        var dev = new LearningModelDevice(gpu ? LearningModelDeviceKind.DirectXHighPerformance : LearningModelDeviceKind.Cpu);
        var m = LearningModel.LoadFromFilePath(modelPath); segIn = m.InputFeatures[0].Name; segOut = m.OutputFeatures[0].Name;
        seg = new LearningModelSession(m, dev);
        string tmp = Path.Combine(Path.GetTempPath(), "stillvoice-" + Guid.NewGuid().ToString("N") + ".onnx");
        File.WriteAllBytes(tmp, Onnx.Composite(CamOpt.W, CamOpt.H, CamOpt.Seg, !classic));
        try { comp = new LearningModelSession(LearningModel.LoadFromFilePath(tmp), dev); } finally { try { File.Delete(tmp); } catch { } }
        sb = new LearningModelBinding(seg); cb = new LearningModelBinding(comp);
        sal = TensorFloat.Create(new long[] { 1, 1, CamOpt.Seg, CamOpt.Seg }); outT = TensorUInt8Bit.Create(Pic);
        sb.Bind(segOut, sal); cb.Bind("out", outT);
        Gpu = gpu && seg.Device.Direct3D11Device != null && comp.Device.Direct3D11Device != null;   // the device really is a Direct3D one
        DeviceInfo = Gpu ? "DirectML GPU" : gpu ? "CPU (the GPU could not be used)" : "CPU";
    }

    static void Prep(byte[] f, float[] dst)   // BGRA frame -> RGB planes, in -1..1, down to Seg x Seg (average of 4 spots, so thin hair is not skipped)
    {
        int S = CamOpt.Seg, W = CamOpt.W, H = CamOpt.H;
        for (int y = 0; y < S; y++)
            for (int x = 0; x < S; x++)
            {
                int x0 = x * W / S, x1 = Math.Min(W - 1, x0 + 1 + W / S / 2), y0 = y * H / S, y1 = Math.Min(H - 1, y0 + 1 + H / S / 2), o = y * S + x;
                int a = (y0 * W + x0) * 4, b = (y0 * W + x1) * 4, c = (y1 * W + x0) * 4, d = (y1 * W + x1) * 4;
                dst[o] = ((f[a + 2] + f[b + 2] + f[c + 2] + f[d + 2]) / 510f - 1f); dst[S * S + o] = ((f[a + 1] + f[b + 1] + f[c + 1] + f[d + 1]) / 510f - 1f); dst[2 * S * S + o] = ((f[a] + f[b] + f[c] + f[d]) / 510f - 1f);
            }
    }

    public byte[] Process(byte[] frame, byte[] bg)
    {
        var sw = Stopwatch.StartNew();
        Prep(frame, segBuf);
        sb.Bind(segIn, TensorFloat.CreateFromArray(new long[] { 1, 3, CamOpt.Seg, CamOpt.Seg }, segBuf));
        seg.Evaluate(sb, "seg");
        var m = new float[CamOpt.Seg * CamOpt.Seg];
        using (var r = sal.CreateReference()) { IntPtr p; uint cap; ((IMemoryBufferByteAccess)(object)r).GetBuffer(out p, out cap); Marshal.Copy(p, m, 0, m.Length); }
        var pf = profile; int k = -1;
        if (pf != null && pf.Rooms.Count > 0)
        {
            if (pick >= pf.Rooms.Count || frameNo % 15 == 0) pick = pf.Pick(segBuf);   // the room sample closest to what the camera sees now (light on, light off...)
            k = pick; var o2 = new float[m.Length]; CamOpt.Refine(m, CamOpt.Change(segBuf, pf.Rooms[k], pf.Noise[k]), o2); m = o2;
        }
        CamOpt.KeepClosest(m, pf == null || classic ? null : pf.Look);
        if (k >= 0 && AutoUpdate && CamOpt.Empty(m))
        {   // nobody in view for a while: let the sample follow slow changes of the light
            DateTime now = DateTime.UtcNow;
            if (emptyFrom == DateTime.MaxValue) emptyFrom = now; else if ((now - emptyFrom).TotalSeconds >= EmptyHold && frameNo % 5 == 0) pf.Update(k, segBuf, 0.1f);
        }
        else emptyFrom = DateTime.MaxValue;
        if (prevMask != null) CamOpt.Temporal(m, prevMask, segBuf, prevSeg, !classic);
        prevMask = m; var sw2 = segBuf; segBuf = prevSeg; prevSeg = sw2; frameNo++;
        var o = Compose(frame, bg, TensorFloat.CreateFromArray(new long[] { 1, 1, CamOpt.Seg, CamOpt.Seg }, m)); LastMs = sw.Elapsed.TotalMilliseconds; return o;
    }

    public byte[] Compose(byte[] frame, byte[] bg, TensorFloat mask)
    {
        if (!ReferenceEquals(bg, bgSeen)) { bgT = TensorUInt8Bit.CreateFromArray(Pic, bg); bgSeen = bg; }   // the background rarely changes: uploaded once
        cb.Bind("frame", TensorUInt8Bit.CreateFromArray(Pic, frame)); cb.Bind("bg", bgT); cb.Bind("sal", mask);
        comp.Evaluate(cb, "comp");
        var res = new byte[CamOpt.W * CamOpt.H * 4];
        using (var r = outT.CreateReference()) { IntPtr p; uint cap; ((IMemoryBufferByteAccess)(object)r).GetBuffer(out p, out cap); Marshal.Copy(p, res, 0, res.Length); }
        return res;
    }
    public byte[] ComposeWith(byte[] frame, byte[] bg, float[] mask) { return Compose(frame, bg, TensorFloat.CreateFromArray(new long[] { 1, 1, CamOpt.Seg, CamOpt.Seg }, mask)); }   // tests: a made-up person map
    public float[] Segment(byte[] frame)   // tests: the model's raw person map
    {
        Prep(frame, segBuf); sb.Bind(segIn, TensorFloat.CreateFromArray(new long[] { 1, 3, CamOpt.Seg, CamOpt.Seg }, segBuf)); seg.Evaluate(sb, "seg");
        var v = sal.GetAsVectorView(); var a = new float[v.Count]; for (int i = 0; i < a.Length; i++) a[i] = v[i]; return a;
    }
    public void Dispose() { if (seg != null) seg.Dispose(); if (comp != null) comp.Dispose(); }
}

// The camera profile: what "Learn" keeps, one file per physical camera, %LOCALAPPDATA%\Stillvoice\camera-<hash of the device id>.profile.
// It holds up to Max samples of the EMPTY ROOM (each a 512x512 picture of it as the model sees it, plus how much every spot flickered while it
// was learned) and, optionally, where the person usually sits and how big they are. Nothing else: no device id, no name, no picture of the person.
// It is measured, not trained: no network is changed by it. A file that is damaged or from another version is ignored (Load gives null).
class CamProfile
{
    public const int Max = 5, Version = 1;
    const int N = CamOpt.Seg * CamOpt.Seg, Head = 4 + 4 + 4 + 4 + 1 + 12, Each = 8 + 4 * N;
    public readonly List<float[]> Rooms = new List<float[]>(), Noise = new List<float[]>(); public readonly List<long> When = new List<long>();   // per sample: 3 planes in -1..1, sigma per spot in 0..1, time learned (UTC ticks)
    public float[] Look;   // null, or { centre x, centre y, share of the picture } of the person (CamOpt.KeepClosest)
    public bool Dirty;     // changed since it was last saved

    public static string PathFor(string deviceId)
    {
        using (var sha = SHA256.Create())
            return Path.Combine(Settings.Dir, "camera-" + BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes((deviceId ?? "").ToLowerInvariant())), 0, 8).Replace("-", "") + ".profile");
    }
    // one more look at the empty room. reset: start over with only this one. A sixth sample replaces the oldest.
    public void Add(float[] mean, float[] noise, bool reset)
    {
        if (reset) { Rooms.Clear(); Noise.Clear(); When.Clear(); }
        if (Rooms.Count == Max) { Rooms.RemoveAt(0); Noise.RemoveAt(0); When.RemoveAt(0); }
        Rooms.Add(mean); Noise.Add(noise); When.Add(DateTime.UtcNow.Ticks); Dirty = true;
    }
    // what a run of pictures of the empty room gives: their average, and per spot how much it flickered (the largest of the 3 colours' standard deviation, 0..1 colour units)
    public static void Stats(float[] sum, float[] sumSq, int count, out float[] mean, out float[] noise)
    {
        mean = new float[3 * N]; noise = new float[N];
        for (int i = 0; i < 3 * N; i++)
        {
            float m = sum[i] / count, sd = (float)Math.Sqrt(Math.Max(0f, sumSq[i] / count - m * m)) * 0.5f;
            mean[i] = m; if (sd > noise[i % N]) noise[i % N] = sd;
        }
    }
    // the sample closest to the picture now. Each spot counts for at most 0.1, so a person in view (far from every sample) does not decide it.
    public int Pick(float[] seg)
    {
        int best = 0; double bestD = double.MaxValue;
        for (int k = 0; k < Rooms.Count; k++)
        {
            double d = 0; var r = Rooms[k];
            for (int y = 0; y < CamOpt.Seg; y += 8) for (int x = 0; x < CamOpt.Seg; x += 8) for (int c = 0; c < 3; c++) { int i = c * N + y * CamOpt.Seg + x; d += Math.Min(0.2f, Math.Abs(seg[i] - r[i])); }
            if (d < bestD) { bestD = d; best = k; }
        }
        return best;
    }
    public void Update(int k, float[] seg, float rate) { var r = Rooms[k]; for (int i = 0; i < r.Length; i++) r[i] += (seg[i] - r[i]) * rate; Dirty = true; }   // the room is empty: move the sample a little towards it

    public byte[] Bytes()
    {
        using (var ms = new MemoryStream()) using (var w = new BinaryWriter(ms))
        {
            w.Write(Encoding.ASCII.GetBytes("SVCP")); w.Write(Version); w.Write(CamOpt.Seg); w.Write(Rooms.Count);
            w.Write(Look != null); for (int i = 0; i < 3; i++) w.Write(Look != null ? Look[i] : 0f);
            for (int k = 0; k < Rooms.Count; k++)
            {
                w.Write(When[k]); var b = new byte[4 * N];
                for (int i = 0; i < 3 * N; i++) b[i] = (byte)Math.Min(255f, Math.Max(0f, (Rooms[k][i] + 1f) * 127.5f + 0.5f));
                for (int i = 0; i < N; i++) b[3 * N + i] = (byte)Math.Min(255f, Math.Max(0f, Noise[k][i] * 1000f + 0.5f));
                w.Write(b);
            }
            w.Flush(); return ms.ToArray();
        }
    }
    public static CamProfile Parse(byte[] d)   // null: not a profile of this version
    {
        try
        {
            if (d == null || d.Length < Head || d[0] != 'S' || d[1] != 'V' || d[2] != 'C' || d[3] != 'P') return null;
            using (var r = new BinaryReader(new MemoryStream(d)))
            {
                r.ReadInt32(); if (r.ReadInt32() != Version || r.ReadInt32() != CamOpt.Seg) return null;
                int count = r.ReadInt32(); if (count < 0 || count > Max || d.Length != Head + (long)count * Each) return null;
                var p = new CamProfile(); bool has = r.ReadBoolean(); var look = new[] { r.ReadSingle(), r.ReadSingle(), r.ReadSingle() };
                if (has) { foreach (float v in look) if (!(v >= 0f && v <= 1f)) return null; p.Look = look; }   // also refuses NaN
                for (int k = 0; k < count; k++)
                {
                    p.When.Add(r.ReadInt64()); var b = r.ReadBytes(4 * N); var m = new float[3 * N]; var n = new float[N];
                    for (int i = 0; i < 3 * N; i++) m[i] = b[i] / 127.5f - 1f;
                    for (int i = 0; i < N; i++) n[i] = b[3 * N + i] / 1000f;
                    p.Rooms.Add(m); p.Noise.Add(n);
                }
                return p;
            }
        }
        catch { return null; }
    }
    public static CamProfile Load(string path) { try { return File.Exists(path) ? Parse(File.ReadAllBytes(path)) : null; } catch { return null; } }
    public bool Save(string path)
    {
        try { Directory.CreateDirectory(Path.GetDirectoryName(path)); string tmp = path + ".tmp"; File.WriteAllBytes(tmp, Bytes()); File.Copy(tmp, path, true); File.Delete(tmp); Dirty = false; return true; }
        catch { return false; }   // a full or read-only disk: the profile stays in memory for this run
    }
    public string Status
    {
        get
        {
            if (Rooms.Count == 0 && Look == null) return "No profile yet: the cut-out uses the model alone.";
            string t = Rooms.Count == 0 ? "Profile: no room sample" : "Profile: " + Rooms.Count + " of " + Max + " room samples, newest " + Age(When[When.Count - 1]);
            return t + (Look != null ? ", your look learned." : ".");
        }
    }
    static string Age(long ticks)
    {
        double m = (DateTime.UtcNow - new DateTime(ticks, DateTimeKind.Utc)).TotalMinutes;
        return m < 1 ? "just now" : m < 90 ? (int)m + " min old" : m < 36 * 60 ? (int)(m / 60) + " h old" : (int)(m / 1440) + " days old";
    }
}

// The real cameras Windows lists (id, name), without our own. Never throws: an empty list means none (or Windows did not answer in time).
static class CamDevices
{
    public static List<KeyValuePair<string, string>> List()
    {
        var ids = new List<string>(); var names = new List<string>();
        try
        {
            var t = CamCapture.Aw(DeviceInformation.FindAllAsync(DeviceClass.VideoCapture));
            if (t.Wait(3000)) foreach (var d in t.Result) { ids.Add(d.Id); names.Add(d.Name); }
        }
        catch { }
        return CamOpt.Usable(ids, names);
    }
}

// The shared memory the DLL (inside Frame Server) created; we write the frames into it. Layout: see camera\vcam.cpp.
class CamLink : IDisposable
{
    MemoryMappedFile map; MemoryMappedViewAccessor v;
    public bool Open()
    {
        if (v != null) return true;
        foreach (string n in new[] { @"Global\StillvoiceCameraFrames", @"Local\StillvoiceCameraFrames" })   // Local\ only exists when a test host runs the DLL
        {
            try { map = MemoryMappedFile.OpenExisting(n, MemoryMappedFileRights.ReadWrite); v = map.CreateViewAccessor(0, 64 + CamOpt.W * CamOpt.H * 4, MemoryMappedFileAccess.ReadWrite); return true; }
            catch { if (map != null) { map.Dispose(); map = null; } }
        }
        return false;
    }
    // somebody (OBS, a browser...) is pulling frames: the DLL stamps the header every time it is asked for one
    public bool Attached { get { if (!Open()) return false; try { return unchecked((uint)Environment.TickCount - v.ReadUInt32(16)) < 1500; } catch { return false; } } }
    public void Write(byte[] bgra)
    {
        if (!Open()) return;
        uint s = v.ReadUInt32(12); if ((s & 1) != 0) s++;
        v.Write(12, s + 1); Thread.MemoryBarrier();   // odd: being written
        v.WriteArray(64, bgra, 0, bgra.Length); Thread.MemoryBarrier();
        v.Write(12, s + 2);
    }
    public void Dispose() { if (v != null) v.Dispose(); if (map != null) map.Dispose(); v = null; map = null; }
}

// The physical camera, through Windows' MediaCapture frame reader (BGRA frames). Skips any camera named Stillvoice so it can never read itself.
class CamCapture : IDisposable
{
    MediaCapture mc; MediaFrameReader reader; readonly Action<byte[], int, int, int> onFrame; byte[] buf = new byte[0];
    public volatile string Error, Source; public int Arrivals;   // last frame problem, and how many frame events came in
    public string DeviceId = "", Name = ""; public bool Fallback;   // the camera really opened; Fallback: the chosen one was not there, so this is the default
    CamCapture(Action<byte[], int, int, int> onFrame) { this.onFrame = onFrame; }

    // deviceId: the chosen camera (CamDevices.List), or "" for the first one Windows lists
    public static async Task<CamCapture> Open(Action<byte[], int, int, int> onFrame, int fps, string deviceId)
    {
        var c = new CamCapture(onFrame); bool ok = false;
        try { await c.Init(true, fps, deviceId); ok = true; } catch { }
        if (ok) return c;
        c.Dispose(); c = new CamCapture(onFrame); await c.Init(false, fps, deviceId);   // another app holds the camera exclusively: read it as it is
        return c;
    }
    static string IdOf(MediaFrameSourceInfo i, MediaFrameSourceGroup g) { var d = i.DeviceInformation; return d != null ? d.Id : g.Id; }
    static bool Find(List<MediaFrameSourceGroup> groups, out MediaFrameSourceGroup grp, out MediaFrameSourceInfo info)
    {
        grp = null; info = null;
        foreach (var want in new[] { MediaStreamType.VideoPreview, MediaStreamType.VideoRecord })   // the preview pin is the one cameras keep running
            foreach (var g in groups)
                foreach (var i in g.SourceInfos)
                    if (i.SourceKind == MediaFrameSourceKind.Color && i.MediaStreamType == want) { grp = g; info = i; return true; }
        return false;
    }
    // awaiting WinRT calls without System.Runtime.WindowsRuntime's AsTask (its types do not match the winmd references this build uses)
    internal static Task<T> Aw<T>(IAsyncOperation<T> op)
    {
        var t = new TaskCompletionSource<T>();
        op.Completed = delegate(IAsyncOperation<T> o, AsyncStatus st) { if (st == AsyncStatus.Completed) t.TrySetResult(o.GetResults()); else t.TrySetException(o.ErrorCode ?? new Exception("The camera call " + st)); };
        return t.Task;
    }
    static Task Aw(IAsyncAction a)
    {
        var t = new TaskCompletionSource<bool>();
        a.Completed = delegate(IAsyncAction o, AsyncStatus st) { if (st == AsyncStatus.Completed) t.TrySetResult(true); else t.TrySetException(o.ErrorCode ?? new Exception("The camera call " + st)); };
        return t.Task;
    }
    async Task Init(bool exclusive, int fps, string deviceId)
    {
        var groups = await Aw(MediaFrameSourceGroup.FindAllAsync());
        var all = new List<MediaFrameSourceGroup>(); var chosen = new List<MediaFrameSourceGroup>(); deviceId = (deviceId ?? "").Trim();
        foreach (var g in groups)
        {
            if (CamOpt.IsOurs(g.DisplayName)) continue;
            all.Add(g); bool hit = string.Equals(g.Id, deviceId, StringComparison.OrdinalIgnoreCase);
            foreach (var i in g.SourceInfos) if (string.Equals(IdOf(i, g), deviceId, StringComparison.OrdinalIgnoreCase)) hit = true;
            if (hit && deviceId.Length > 0) chosen.Add(g);
        }
        MediaFrameSourceGroup grp; MediaFrameSourceInfo info;
        if (!Find(chosen, out grp, out info)) { Fallback = deviceId.Length > 0; if (!Find(all, out grp, out info)) throw new Exception("No camera found."); }   // chosen camera unplugged (or it has no colour picture): the default one
        Source = grp.DisplayName + " / " + info.MediaStreamType; Name = grp.DisplayName; DeviceId = IdOf(info, grp);
        mc = new MediaCapture();
        await Aw(mc.InitializeAsync(new MediaCaptureInitializationSettings
        {
            SourceGroup = grp, StreamingCaptureMode = StreamingCaptureMode.Video, MemoryPreference = MediaCaptureMemoryPreference.Cpu,
            SharingMode = exclusive ? MediaCaptureSharingMode.ExclusiveControl : MediaCaptureSharingMode.SharedReadOnly
        }));
        var src = mc.FrameSources[info.Id];
        if (exclusive)
        {   // the format closest to 1280x720 that reaches the wanted rate (30, or 60 if chosen and the camera has it); a missing frame per second costs more than a size step
            MediaFrameFormat best = null; double bestScore = double.MaxValue;
            foreach (var f in src.SupportedFormats)
            {
                double r = f.FrameRate.Denominator == 0 ? 0 : (double)f.FrameRate.Numerator / f.FrameRate.Denominator;
                double score = Math.Abs(f.VideoFormat.Width - CamOpt.W) + Math.Abs(f.VideoFormat.Height - CamOpt.H) + 200 * Math.Max(0, fps - Math.Min(r, fps));
                if (score < bestScore) { bestScore = score; best = f; }
            }
            if (best != null) await Aw(src.SetFormatAsync(best));
            // webcams slow down in dim light to brighten the picture (that is what makes 30 fps turn into 10): ask for a steady rate instead
            try { var ep = mc.VideoDeviceController.ExposurePriorityVideoControl; if (ep.Supported) ep.Enabled = false; } catch { }
        }
        reader = await Aw(mc.CreateFrameReaderAsync(src, MediaEncodingSubtypes.Bgra8));
        reader.FrameArrived += Arrived;
        var st = await Aw(reader.StartAsync());
        if (st != MediaFrameReaderStartStatus.Success) throw new Exception("The camera could not be started (" + st + ").");
    }

    void Arrived(MediaFrameReader r, MediaFrameArrivedEventArgs e)
    {
        Arrivals++;
        try
        {
            using (var fr = r.TryAcquireLatestFrame())
            {
                var sb = fr == null || fr.VideoMediaFrame == null ? null : fr.VideoMediaFrame.SoftwareBitmap;
                if (sb == null) return;
                var bmp = sb.BitmapPixelFormat == Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8 ? sb : Windows.Graphics.Imaging.SoftwareBitmap.Convert(sb, Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8);
                int w = bmp.PixelWidth, h = bmp.PixelHeight, stride;
                using (var lb = bmp.LockBuffer(Windows.Graphics.Imaging.BitmapBufferAccessMode.Read)) stride = lb.GetPlaneDescription(0).Stride;
                if (buf.Length != stride * h) buf = new byte[stride * h];
                var wb = new Windows.Storage.Streams.Buffer((uint)buf.Length); bmp.CopyToBuffer(wb);
                using (var dr = Windows.Storage.Streams.DataReader.FromBuffer(wb)) dr.ReadBytes(buf);
                onFrame(buf, w, h, stride);
            }
        }
        catch (Exception ex) { Error = ex.GetType().Name + ": " + ex.Message; }   // a bad frame is skipped, the reason is shown in the window
    }

    public void Dispose()
    {
        try { if (reader != null) { reader.FrameArrived -= Arrived; Aw(reader.StopAsync()).Wait(2000); reader.Dispose(); } } catch { }
        try { if (mc != null) mc.Dispose(); } catch { }
        reader = null; mc = null;
    }
}

// Ties it together. One instance for the whole run of the app. Idle (camera off, GPU idle) until an app opens "Stillvoice Camera" or the preview is on.
class VirtualCam
{
    [DllImport("StillvoiceCamera.dll")] static extern int SvCamStart();
    [DllImport("StillvoiceCamera.dll")] static extern int SvCamStop();
    const string Clsid = "{7C1D5E2A-4B3F-4A8E-9D6C-2F5A1B8E3C41}";
    public static string ModelPath { get { return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, CamGpu.ModelFile); } }
    public static string InstalledDll { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"Stillvoice\Camera\StillvoiceCamera.dll"); } }

    // Frame Server must find the DLL in HKLM (set once by "--camera install", which needs administrator rights)
    public static bool Registered
    {
        get
        {
            try
            {
                using (var k = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64).OpenSubKey(@"SOFTWARE\Classes\CLSID\" + Clsid + @"\InprocServer32"))
                { string p = k == null ? null : k.GetValue("") as string; return p != null && File.Exists(p); }
            }
            catch { return false; }
        }
    }

    public volatile string Info = "Off";
    public bool On { get { return started; } }            // the virtual camera device exists
    public bool Previewing { get { return previewing; } }
    public bool Active { get { return started || previewing; } }
    public event Action<byte[]> Preview;                  // BGRA 1280x720, raised on the capture thread while the preview is on
    bool started, previewing, opening; CamGpu gpu; CamLink link = new CamLink(); CamCapture cap; Timer watch; volatile byte[] bg; DateTime lastWanted = DateTime.MinValue, opened = DateTime.MinValue;
    volatile string camNote = "";   // said in front of the status when the chosen camera was not there
    readonly object work = new object(); byte[] frame = new byte[CamOpt.W * CamOpt.H * 4]; int frames; DateTime fpsFrom = DateTime.UtcNow; string device = "";

    public void SetBackground(CamMode m, Color key, string path) { bg = CamOpt.Background(m, key, path); }

    public int Fps = 30;   // what the physical camera is asked for: 30, or 60 as the option (the picture goes out at the camera's rate)
    public void SetFps(int f) { if (f == Fps) return; Fps = f; gen++; Close(); }   // the camera reopens by itself at the new rate
    string wantedId = ""; int gen;   // the chosen camera's id ("" = the first one); gen: bumped when the choice or rate changes, so a camera still being opened for the old one is dropped
    public void SetDevice(string id) { id = id ?? ""; if (id == wantedId) return; wantedId = id; gen++; Close(); }   // the camera reopens by itself on the new device

    // The profile of the camera in use (CamProfile): loaded when a camera is chosen or opened, saved after every Learn and when the camera goes idle.
    CamProfile profile; string profileId; bool auto;
    public bool AutoUpdate { get { return auto; } set { lock (work) { auto = value; if (gpu != null) gpu.AutoUpdate = value; } } }
    void SaveProfile() { if (profile != null && profile.Dirty && profileId != null) profile.Save(CamProfile.PathFor(profileId)); }
    public void UseProfile(string deviceId)
    {
        lock (work)
        {
            if (string.IsNullOrEmpty(deviceId) || string.Equals(deviceId, profileId, StringComparison.OrdinalIgnoreCase)) return;
            SaveProfile(); learnLeft = 0; profileId = deviceId; profile = CamProfile.Load(CamProfile.PathFor(deviceId));
            if (gpu != null) gpu.Profile = profile;
        }
    }
    public void ShowProfile(string deviceId) { if (cap == null) UseProfile(deviceId); }   // the window: which profile the status line is about while the camera is not open
    // Learn: 20 pictures (under a second), 3 s after the click. Room (start over) / Add (one more room sample): step out of view. Look: sit as usual.
    public enum LearnKind { Room, Add, Look }
    float[] learnSum, learnSq; int learnLeft; LearnKind learnKind; DateTime learnFrom = DateTime.MaxValue, noteAt = DateTime.MinValue; string note;
    const int LearnFrames = 20;
    public string Learn(LearnKind kind)
    {
        if (gpu == null || cap == null) return "Turn the live preview on first, so the camera is running.";
        lock (work) { learnKind = kind; learnLeft = LearnFrames; learnFrom = DateTime.UtcNow.AddSeconds(3); learnSum = new float[kind == LearnKind.Look ? 3 : 3 * CamOpt.Seg * CamOpt.Seg]; learnSq = new float[learnSum.Length]; }
        return null;
    }
    public void Forget()   // drops the profile of this camera, the saved file included
    {
        lock (work)
        {
            learnLeft = 0; profile = null; if (gpu != null) gpu.Profile = null;
            if (profileId != null) try { File.Delete(CamProfile.PathFor(profileId)); } catch { }
        }
    }
    void Learned(string say) { profile.Dirty = true; gpu.Profile = profile; SaveProfile(); note = say; noteAt = DateTime.UtcNow; }
    void LearnStep(bool afterCutOut)   // called for every picture, before and after the cut-out; under the work lock
    {
        if (learnLeft <= 0 || DateTime.UtcNow < learnFrom || afterCutOut != (learnKind == LearnKind.Look)) return;
        if (learnKind == LearnKind.Look)
        {
            var b = CamOpt.Blob(gpu.Mask); learnSum[0] += b[0] * b[2]; learnSum[1] += b[1] * b[2]; learnSum[2] += b[2];
            if (--learnLeft > 0) return;
            if (learnSum[2] / LearnFrames < 0.01f) { note = "Nobody was in view, so your look was not learned."; noteAt = DateTime.UtcNow; return; }
            if (profile == null) profile = new CamProfile();
            profile.Look = new[] { learnSum[0] / learnSum[2], learnSum[1] / learnSum[2], learnSum[2] / LearnFrames }; Learned("Learned where you sit and how big you are in the picture.");
            return;
        }
        var smp = gpu.Sample(frame);
        for (int i = 0; i < smp.Length; i++) { learnSum[i] += smp[i]; learnSq[i] += smp[i] * smp[i]; }
        if (--learnLeft > 0) return;
        float[] mean, noise; CamProfile.Stats(learnSum, learnSq, LearnFrames, out mean, out noise);
        if (profile == null) profile = new CamProfile();
        profile.Add(mean, noise, learnKind == LearnKind.Room); Learned("Saved a sample of the empty room.");
    }
    public string LearnStatus
    {
        get
        {
            if (learnLeft > 0)
            {
                double s = (learnFrom - DateTime.UtcNow).TotalSeconds; bool look = learnKind == LearnKind.Look;
                return s > 0 ? (look ? "Sit as you usually do: learning starts in " : "Step out of view: learning starts in ") + Math.Ceiling(s) + " s" : look ? "Learning your look. Stay as you are." : "Learning the empty room. Keep out of view.";
            }
            if (note != null && (DateTime.UtcNow - noteAt).TotalSeconds < 5) return note;
            var p = profile; return p != null ? p.Status : new CamProfile().Status;
        }
    }

    // the person cut-out runs on the GPU; if that cannot start it falls back to the CPU and says so (device text)
    string EnsureGpu(bool cpu)
    {
        if (gpu != null) return null;
        if (!File.Exists(ModelPath)) return "The camera model " + CamGpu.ModelFile + " is missing. Run get-models.bat (or build.bat) to download it.";
        device = "";
        if (!cpu) try { gpu = new CamGpu(ModelPath, true); } catch { gpu = null; }
        if (gpu == null) try { gpu = new CamGpu(ModelPath, false); device = "CPU (the GPU could not be used)"; } catch (Exception e) { return "The camera model could not start: " + e.Message; }
        if (device.Length == 0) device = gpu.DeviceInfo;
        gpu.Profile = profile; gpu.AutoUpdate = auto;
        return null;
    }
    void Idle()   // nothing wants pictures any more: let go of the camera, the GPU model and the timer
    {
        if (started || previewing) return;
        if (watch != null) { watch.Dispose(); watch = null; }
        Close(); lock (work) { learnLeft = 0; SaveProfile(); if (gpu != null) { gpu.Dispose(); gpu = null; } }
        Info = "Off";
    }
    void EnsureWatch() { if (watch == null) watch = new Timer(delegate { Watch(); }, null, 100, 500); }

    // returns null when running, else what to tell the user
    public string Start(CamMode m, Color key, string path, bool cpu)
    {
        if (started) return null;
        if (!Registered) return "The camera is not installed yet. Click Install camera (it asks for administrator rights once).";
        string err = EnsureGpu(cpu); if (err != null) return err;
        SetBackground(m, key, path);
        int hr;
        try { hr = SvCamStart(); }
        catch (Exception) { Idle(); return "The virtual camera needs Windows 11 (build 22000 or newer)."; }
        if (hr < 0) { Idle(); return "Windows refused to create the camera (error 0x" + hr.ToString("X8") + ")."; }
        started = true; Info = "On, waiting for an app to open Stillvoice Camera. " + device;
        EnsureWatch();
        return null;
    }
    public void Stop()
    {
        if (!started) return; started = false;
        try { SvCamStop(); } catch { }
        link.Dispose(); link = new CamLink();
        Idle();
    }

    // the preview works without the install: it is the same camera -> GPU -> background pipeline, shown in the window instead of sent to the DLL
    public string StartPreview(CamMode m, Color key, string path)
    {
        if (previewing) return null;
        string err = EnsureGpu(false); if (err != null) return err;
        SetBackground(m, key, path); previewing = true; Info = "Opening the camera..."; EnsureWatch(); Watch();
        return null;
    }
    public void StopPreview() { previewing = false; if (!started) Idle(); }

    void Close() { var c = cap; cap = null; if (c != null) c.Dispose(); }

    // twice a second: open the physical camera only while somebody wants pictures, close it again 3 s after they leave
    void Watch()
    {
        try
        {
            bool wanted = previewing || (started && link.Attached);
            if (wanted)
            {
                lastWanted = DateTime.UtcNow;
                if (cap == null && !opening)
                {
                    opening = true; int g = gen; string id = wantedId;
                    Task.Run(async delegate
                    {
                        try
                        {
                            var c = await CamCapture.Open(OnFrame, Fps, id); opened = DateTime.UtcNow;
                            if ((started || previewing) && g == gen) { UseProfile(c.DeviceId); camNote = c.Fallback ? "The chosen camera is not connected: using " + c.Name + ". " : ""; cap = c; } else c.Dispose();
                        }
                        catch (Exception e) { Info = "Could not open the camera: " + e.Message; }
                        finally { opening = false; }
                    });
                }
                else if (cap != null && cap.Arrivals == 0 && (DateTime.UtcNow - opened).TotalSeconds > 4)
                    Info = "The camera opened but sends no pictures. Another app (a video call, Logitech software) may be holding it: close it and try again.";
            }
            else if (cap != null && (DateTime.UtcNow - lastWanted).TotalSeconds > 3) { Close(); Info = "On, waiting for an app to open Stillvoice Camera. " + device; }
        }
        catch { }
    }

    void OnFrame(byte[] src, int w, int h, int stride)
    {
        if (!Monitor.TryEnter(work)) return;   // still busy with the last picture: drop this one
        try
        {
            bool attached = started && link.Attached;
            if (gpu == null || (!attached && !previewing)) return;
            CamOpt.Cover(src, w, h, stride, frame);
            LearnStep(false);
            var res = gpu.Process(frame, bg);
            LearnStep(true);
            if (attached) link.Write(res);
            var p = Preview; if (previewing && p != null) p(res);
            frames++;
            double s = (DateTime.UtcNow - fpsFrom).TotalSeconds;
            if (s >= 2) { Info = camNote + "Streaming " + (frames / s).ToString("0") + " fps, " + gpu.LastMs.ToString("0") + " ms per picture. " + device; frames = 0; fpsFrom = DateTime.UtcNow; }
        }
        catch (Exception e) { Info = "Camera error: " + e.Message; }
        finally { Monitor.Exit(work); }
    }
}

// "--camera install|remove": runs elevated (UAC). Puts the DLL where Frame Server (LocalService) can read it and registers / unregisters it.
static class CamInstall
{
    public static int Run(string what)
    {
        try
        {
            string dst = VirtualCam.InstalledDll, dir = Path.GetDirectoryName(dst), src = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "StillvoiceCamera.dll");
            if (what == "install")
            {
                if (!File.Exists(src)) return 2;
                StopFrameServer();   // it keeps the old DLL loaded, which blocks the copy
                Directory.CreateDirectory(dir); File.Copy(src, dst, true);
                return Regsvr(dst, false);
            }
            if (what == "remove")
            {
                StopFrameServer();
                int r = File.Exists(dst) ? Regsvr(dst, true) : 0;
                try { File.Delete(dst); Directory.Delete(dir); } catch { }
                return r;
            }
            return 1;
        }
        catch { return 3; }
    }
    static void StopFrameServer()
    {
        try { using (var p = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "sc.exe"), "stop FrameServer") { UseShellExecute = false, CreateNoWindow = true })) p.WaitForExit(); Thread.Sleep(1500); } catch { }   // it starts again by itself when a camera app asks
    }
    static int Regsvr(string dll, bool undo)
    {
        var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "regsvr32.exe"), "/s " + (undo ? "/u " : "") + "\"" + dll + "\"") { UseShellExecute = false, CreateNoWindow = true };
        using (var p = Process.Start(psi)) { p.WaitForExit(); return p.ExitCode; }
    }
    // asks for administrator rights; true when it worked
    public static bool Elevated(string what)
    {
        try
        {
            var psi = new ProcessStartInfo(Process.GetCurrentProcess().MainModule.FileName, "--camera " + what) { Verb = "runas", UseShellExecute = true, WindowStyle = ProcessWindowStyle.Hidden };
            using (var p = Process.Start(psi)) { p.WaitForExit(); return p.ExitCode == 0 && VirtualCam.Registered == (what == "install"); }
        }
        catch { return false; }   // includes the user clicking No on the UAC prompt
    }
}
