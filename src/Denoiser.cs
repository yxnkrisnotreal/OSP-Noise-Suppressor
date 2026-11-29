using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using Windows.AI.MachineLearning;

// NSNet2 (Microsoft DNS Challenge baseline) run through Windows ML / DirectML on the GPU.
// Two models, picked by file name: 16 kHz (320-sample window, hop 160) and 48 kHz (960 window, 1024 FFT, hop 512).
// Both are log-power-spectrum -> per-bin gain, 20 ms windows. The ONNX models are stateless,
// so each hop re-runs the model on the last History frames and keeps the newest gain row.
class Denoiser : IDisposable
{
    const int History = 64;
    public readonly int Rate, Delay;                      // sample rate this model needs; output lags input by Delay samples
    readonly int win, hop, fft, bins;
    readonly float[] aw, sw;                              // analysis / synthesis windows
    readonly float[] cosT, sinT;
    readonly float[] feat;                                // History x bins, shifted each hop
    readonly float[] frame, ola;
    readonly List<float> outQ = new List<float>();
    LearningModelSession session;
    LearningModelBinding binding;
    TensorFloat outTensor;                                // bound once and reused: no per-hop output allocation
    string inName, outName;
    int pend;
    // Room profile ("learn my environment"): average input power per bin while the room is quiet. When on, the leftover steady
    // noise the model lets through is subtracted per bin, tailored to this room. Not a retrained network.
    readonly object roomLock = new object();
    double[] roomSum; int roomFrames; float[] roomProf;
    public volatile bool LearningRoom, LearningFree;   // LearningFree: 90 s "learn everything" mode, only quiet non-speech hops count for the room
    float freeEma;
    public volatile bool UseRoom = true;
    public bool HasRoom { get { return roomProf != null; } }
    public float[] RoomProfile { get { return roomProf; } set { if (value == null || value.Length == bins) roomProf = value; } }   // lets the UI keep it across Stop/Start
    // Voice profile ("learn my voice"): average speech spectrum while you talk. While the model says speech is present, those bins keep a
    // minimum gain so word starts and tails are not chopped. Together with the hold below it stops the cutting in and out. Not a retrained network.
    float[] voice; float voiceSum; double[] voiceAcc; double voiceW; public volatile bool LearningVoice;
    readonly float[] gs, gm, band;                              // per-bin smoothed gain (fast up, slow down) and this hop's model gain
    int hold;                                             // hops left in which speech still counts as present (about 150 ms)
    public bool HasVoice { get { return voice != null; } }
    public bool Speech { get { return hold > 0; } }       // the model heard speech in the last ~150 ms
    public float[] VoiceProfile { get { return voice; } set { if (value == null) { voice = null; voiceSum = 0; } else if (value.Length == bins) { float t = 0; foreach (float v in value) t += v; voice = value; voiceSum = t; } } }
    public volatile float MinGain = 0.03f;                // max suppression, linear
    public double LastMs;                                 // last model run time
    public string DeviceInfo = "";

    // Pinned SHA-256 of the two Microsoft NSNet2 files this app was built and tested with. A swapped or corrupted model is refused.
    static readonly Dictionary<string, string> Known = new Dictionary<string, string>
    {
        { "nsnet2-20ms-48k-baseline.onnx", "E7386855E8CB99B8B502EEDB891A243E8746C019B6D29327633E2344CA520453" },
        { "nsnet2-20ms-baseline.onnx", "88429B6253600BE840AB816F46F466811D20078142FB12BFF8CAFE2B27BD4CA9" },
    };

    static void VerifyModel(string path)
    {
        string want;
        if (!Known.TryGetValue(Path.GetFileName(path).ToLowerInvariant(), out want)) throw new Exception("Unrecognised model file: " + Path.GetFileName(path));
        string got;
        using (var sha = SHA256.Create()) using (var fs = File.OpenRead(path)) got = BitConverter.ToString(sha.ComputeHash(fs)).Replace("-", "");
        if (!got.Equals(want, StringComparison.OrdinalIgnoreCase)) throw new Exception("Model file does not match the expected NSNet2 file (wrong or damaged). Delete it and run get-models.bat again.");
    }

    public Denoiser(string modelPath, bool gpu)
    {
        VerifyModel(modelPath);
        bool hi = modelPath.IndexOf("48k", StringComparison.OrdinalIgnoreCase) >= 0;
        Rate = hi ? 48000 : 16000; win = hi ? 960 : 320; hop = hi ? 512 : 160; fft = hi ? 1024 : 320; bins = fft / 2 + 1; Delay = win - hop;
        aw = new float[win]; sw = new float[win]; frame = new float[win]; ola = new float[win]; feat = new float[History * bins]; gs = new float[bins]; gm = new float[bins]; band = new float[bins];
        for (int n = 0; n < win; n++)
        {   // 16k reference: symmetric Hann; 48k reference: periodic Hann
            double h = hi ? 0.5 - 0.5 * Math.Cos(2 * Math.PI * n / win) : 0.5 - 0.5 * Math.Cos(2 * Math.PI * n / (win - 1));
            aw[n] = sw[n] = (float)Math.Sqrt(h);
        }
        if (hi)
        {   // synthesis window = pseudo-inverse of the overlapping analysis taps (reference: awin), so the OLA reconstructs exactly
            for (int k = 0; k < hop; k++)
            {
                double e = 0; for (int i = k; i < win; i += hop) e += aw[i] * aw[i];
                for (int i = k; i < win; i += hop) sw[i] = (float)(aw[i] / e);
            }
        }
        cosT = new float[bins * win]; sinT = new float[bins * win];
        for (int k = 0; k < bins; k++)
            for (int n = 0; n < win; n++) { double a = 2 * Math.PI * k * n / fft; cosT[k * win + n] = (float)Math.Cos(a); sinT[k * win + n] = (float)Math.Sin(a); }
        var model = LearningModel.LoadFromFilePath(modelPath);
        inName = model.InputFeatures[0].Name; outName = model.OutputFeatures[0].Name;
        var dev = new LearningModelDevice(gpu ? LearningModelDeviceKind.DirectXHighPerformance : LearningModelDeviceKind.Cpu);
        // CloseModelOnSessionCreation: let WinML drop its own copy of the model once the session owns it
        session = new LearningModelSession(model, dev, new LearningModelSessionOptions { CloseModelOnSessionCreation = true });
        binding = new LearningModelBinding(session);
        outTensor = TensorFloat.Create(new long[] { 1, History, bins });
        binding.Bind(outName, outTensor);
        DeviceInfo = (gpu ? "DirectML GPU" : "CPU") + ", " + (Rate / 1000) + " kHz model";
        Reset();
    }

    public void StartRoomLearning(bool free = false) { lock (roomLock) { roomSum = new double[bins]; roomFrames = 0; freeEma = 0; } LearningFree = free; LearningRoom = true; }

    // At least 1 s of frames needed. The profile is the mean input power per bin.
    public string FinishRoomLearning(out bool ok)
    {
        LearningRoom = false; LearningFree = false;
        lock (roomLock)
        {
            if (roomSum == null || roomFrames < 100) { ok = false; return "Could not learn the room."; }
            // geometric mean x e^0.5772 (= the mean for steady noise): a few loud hops (key presses, word starts) barely move it
            var prof = new float[bins]; for (int k = 0; k < bins; k++) prof[k] = (float)(Math.Exp(roomSum[k] / roomFrames) * 1.781);
            bool grew = roomProf != null && roomProf.Length == bins;
            // average with the earlier lessons, not max: a max only ever grows, and an inflated profile eats quiet speech at word starts and tails
            if (grew) for (int k = 0; k < bins; k++) prof[k] = 0.5f * (prof[k] + roomProf[k]);
            roomProf = prof; roomSum = null; ok = true; return grew ? "Room profile extended." : "Room learned.";
        }
    }

    public void StartVoiceLearning() { lock (roomLock) { voiceAcc = new double[bins]; voiceW = 0; } LearningVoice = true; }

    // Needs about half a second of frames where the model was sure it heard speech.
    public string FinishVoiceLearning(out bool ok)
    {
        LearningVoice = false;
        lock (roomLock)
        {
            if (voiceAcc == null || voiceW < 3) { ok = false; voiceAcc = null; return "Could not learn your voice (speak louder or closer to the mic)."; }
            var v = new float[bins]; float mx = 0;
            for (int k = 0; k < bins; k++) { double a = 0; int n = 0; for (int j = Math.Max(0, k - 1); j <= Math.Min(bins - 1, k + 1); j++) { a += voiceAcc[j]; n++; } v[k] = (float)(a / n / voiceW); mx = Math.Max(mx, v[k]); }
            if (!(mx > 0)) { ok = false; voiceAcc = null; return "Could not learn your voice (the mic sent silence)."; }   // else v / mx = NaN gains
            for (int k = 0; k < bins; k++) v[k] = k < 2 ? 0f : (float)Math.Sqrt(v[k] / mx);   // relative shape, compressed so quiet consonants count too
            bool grew = voice != null && voice.Length == bins;
            if (grew) for (int k = 0; k < bins; k++) v[k] = 0.5f * (v[k] + voice[k]);   // like the room: averaged with what was learned (a max flattens the shape and lets noise through while you talk)
            VoiceProfile = v; voiceAcc = null; ok = true; return grew ? "Voice extended." : "Voice learned.";
        }
    }

    // Frees the WinML session, its GPU/native memory and the output tensor now, instead of whenever the GC gets to them.
    public void Dispose()
    {
        if (outTensor != null) { outTensor.Dispose(); outTensor = null; }
        if (session != null) { session.Dispose(); session = null; }
        binding = null;
    }

    public void Reset()
    {
        for (int i = 0; i < feat.Length; i++) feat[i] = -12f;   // log10(1e-12): silence
        Array.Clear(frame, 0, win); Array.Clear(ola, 0, win); outQ.Clear(); pend = 0; Array.Clear(gs, 0, bins); hold = 0;
    }

    // Feed samples at Rate; cleaned samples (same count, lagging by Delay) come out of Drain.
    public void Push(float[] x, int count)
    {
        for (int i = 0; i < count; i++)
        {
            Array.Copy(frame, 1, frame, 0, win - 1); frame[win - 1] = x[i];
            if (++pend == hop) { pend = 0; Step(); }
        }
    }

    public int Drain(float[] dst)
    {
        int n = Math.Min(dst.Length, outQ.Count);
        outQ.CopyTo(0, dst, 0, n); outQ.RemoveRange(0, n); return n;
    }

    void Step()
    {
        float[] re = new float[bins], im = new float[bins], w = new float[win];
        for (int n = 0; n < win; n++) w[n] = frame[n] * aw[n];
        Array.Copy(feat, bins, feat, 0, (History - 1) * bins);
        int last = (History - 1) * bins;
        for (int k = 0; k < bins; k++)
        {
            float r = 0, m = 0; int o = k * win;
            for (int n = 0; n < win; n++) { r += w[n] * cosT[o + n]; m -= w[n] * sinT[o + n]; }
            re[k] = r; im[k] = m;
            feat[last + k] = (float)Math.Log10(Math.Max(r * r + m * m, 1e-12f));
        }
        var sw0 = Stopwatch.StartNew();
        // Dispose every WinRT tensor/result each hop: they hold native (not GC-visible) memory, so waiting for the GC lets it pile up.
        using (var input = TensorFloat.CreateFromArray(new long[] { 1, History, bins }, feat))
        {
            binding.Bind(inName, input);
            session.Evaluate(binding, "s");
            var view = outTensor.GetAsVectorView();
            int baseIdx = view.Count - bins;                  // newest frame = last `bins` values
            LastMs = sw0.Elapsed.TotalMilliseconds;
            float[] prof = roomProf; bool useRoom = prof != null && UseRoom; float[] vn = voice;
            for (int k = 0; k < bins; k++) gm[k] = Math.Min(1f, view[baseIdx + k]);
            // is there speech? the model keeps the harmonics of a voice and shuts everything else, so look at its strongest quarter of bins between
            // 190 Hz and 4.5 kHz (48 kHz model): close to 1 when someone talks, low for steady noise
            int a = bins * 4 / 513, b = bins * 96 / 513, n = b - a + 1; Array.Copy(gm, a, band, 0, n); Array.Sort(band, 0, n);
            float sc = 0; int q = Math.Max(1, n / 4); for (int i = n - q; i < n; i++) sc += band[i];
            float score = sc / q;
            if (score > 0.50f) hold = 14; else if (hold > 0) hold--;
            bool speech = hold > 0; float rho = speech ? 0.92f : 0.70f;
            // while learning, every hop counts in proportion to how sure the model is that it hears speech (nothing below 0.2)
            if (LearningVoice && score > 0.20f) lock (roomLock) { if (voiceAcc != null) { float wt = score - 0.20f; for (int k = 0; k < bins; k++) voiceAcc[k] += wt * (re[k] * re[k] + im[k] * im[k]); voiceW += wt; } }
            bool take = true;   // free mode: room noise = hops with no speech and no sudden spike (a key press is far louder than the running level)
            if (LearningRoom && LearningFree)
            {
                float tot = 0; for (int k = 0; k < bins; k++) tot += re[k] * re[k] + im[k] * im[k];
                take = !speech && score <= 0.20f && (freeEma <= 0 || tot <= 3f * freeEma);   // score 0.2..0.5 is quiet speech (it counts for the voice), not room
                if (take) freeEma = freeEma <= 0 ? tot : freeEma + 0.02f * (tot - freeEma);   // only room hops move the level: key presses or missed speech must not lift it and let more in
            }
            for (int k = 0; k < bins; k++)
            {
                float g = gm[k];
                float pin = re[k] * re[k] + im[k] * im[k];
                if (LearningRoom && take) lock (roomLock) { if (roomSum != null) { roomSum[k] += Math.Log(Math.Max(pin, 1e-12f)); if (k == 0) roomFrames++; } }
                if (speech && vn != null) g = Math.Max(g, 0.45f * vn[k]);   // keep your voice's bins open while you are talking
                // personal pass: subtract this room's steady noise from what the model left (over-subtraction 1.2, floor -10 dB); not while you talk, it eats quiet speech
                if (useRoom && !speech) g *= (float)Math.Sqrt(Math.Max(0.1, 1.0 - 1.2 * prof[k] / Math.Max(pin, 1e-12f)));
                if (g >= gs[k]) gs[k] = g; else gs[k] = gs[k] * rho + g * (1 - rho);   // opens at once, closes gradually
                g = Math.Max(MinGain, gs[k]);
                re[k] *= g; im[k] *= g;
            }
        }
        // inverse real DFT, first `win` samples (bins 0 and fft/2 count once, the rest twice), then synthesis window + overlap-add
        float nyq = re[bins - 1];
        for (int n = 0; n < win; n++)
        {
            float s = re[0] + (n % 2 == 0 ? nyq : -nyq);
            for (int k = 1; k < bins - 1; k++) s += 2 * (re[k] * cosT[k * win + n] - im[k] * sinT[k * win + n]);
            ola[n] += s / fft * sw[n];
        }
        for (int i = 0; i < hop; i++) outQ.Add(ola[i]);
        Array.Copy(ola, hop, ola, 0, win - hop); Array.Clear(ola, win - hop, hop);
    }
}
