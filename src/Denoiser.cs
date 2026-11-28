using System;
using System.Collections.Generic;
using System.Diagnostics;
using Windows.AI.MachineLearning;

// NSNet2 (Microsoft DNS Challenge baseline) run through Windows ML / DirectML on the GPU.
// Two models, picked by file name: 16 kHz (320-sample window, hop 160) and 48 kHz (960 window, 1024 FFT, hop 512).
// Both are log-power-spectrum -> per-bin gain, 20 ms windows. The ONNX models are stateless,
// so each hop re-runs the model on the last History frames and keeps the newest gain row.
class Denoiser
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
    string inName, outName;
    int pend;
    public volatile float MinGain = 0.03f;                // max suppression, linear
    public double LastMs;                                 // last model run time
    public string DeviceInfo = "";

    public Denoiser(string modelPath, bool gpu)
    {
        bool hi = modelPath.IndexOf("48k", StringComparison.OrdinalIgnoreCase) >= 0;
        Rate = hi ? 48000 : 16000; win = hi ? 960 : 320; hop = hi ? 512 : 160; fft = hi ? 1024 : 320; bins = fft / 2 + 1; Delay = win - hop;
        aw = new float[win]; sw = new float[win]; frame = new float[win]; ola = new float[win]; feat = new float[History * bins];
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
        session = new LearningModelSession(model, dev);
        binding = new LearningModelBinding(session);
        DeviceInfo = (gpu ? "DirectML GPU" : "CPU") + ", " + (Rate / 1000) + " kHz model";
        Reset();
    }

    public void Reset()
    {
        for (int i = 0; i < feat.Length; i++) feat[i] = -12f;   // log10(1e-12): silence
        Array.Clear(frame, 0, win); Array.Clear(ola, 0, win); outQ.Clear(); pend = 0;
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
        binding.Bind(inName, TensorFloat.CreateFromArray(new long[] { 1, History, bins }, feat));
        var res = session.Evaluate(binding, "s");
        var view = ((TensorFloat)res.Outputs[outName]).GetAsVectorView();
        int baseIdx = view.Count - bins;                      // newest frame = last `bins` values
        LastMs = sw0.Elapsed.TotalMilliseconds;
        for (int k = 0; k < bins; k++)
        {
            float g = Math.Min(1f, Math.Max(MinGain, view[baseIdx + k]));
            re[k] *= g; im[k] *= g;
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
