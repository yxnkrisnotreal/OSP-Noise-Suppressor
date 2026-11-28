using System;
using System.Collections.Generic;

// Mutes mouse clicks, keyboard clicks and other short, sharp transients before the noise model sees them.
// Detector: fast (0.5 ms) vs slow (150 ms) envelope of the first difference (a high-pass), so it keys on
// sudden broadband spikes, not on level. A 2 ms lookahead lets the mute land before the click's peak.
// Keyboard mode: key thuds ring longer and are softer than mouse clicks, so it triggers earlier (lower ratio) and mutes longer.
// Learn mode: measures real key presses (peak ratio and ring time) and sets the keyboard ratio and mute length from them.
// shortcut: one detector band, rule-based not a trained model; add sliders if it clips plosives (p/t/k).
class ClickGate
{
    public volatile bool On = true;
    public float Sensitivity = 8f;                       // mouse clicks: trigger when fast > Sensitivity x slow
    public bool Keyboard;                                // also catch keyboard clicks
    public float KeySens = 6f;                           // keyboard mode trigger ratio (Learn changes it)
    public int KeyHoldMs = 30;                           // keyboard mode mute length (Learn changes it)
    public volatile bool Learning;
    readonly int rate;
    readonly float[] delay; int di;
    readonly float af, asl, down, up; readonly int holdLen;
    int holdKeys;
    float prev, fast, slow = 0.01f, g = 1f; int hold;
    readonly List<float> peaks = new List<float>(), durs = new List<float>();
    bool inEv; float evPeak; int evLen;

    public ClickGate(int rate)
    {
        this.rate = rate;
        delay = new float[Math.Max(1, rate * 2 / 1000)];
        af = 1f / (rate * 0.0005f); asl = 1f / (rate * 0.15f);
        down = 1f / (rate * 0.0003f); up = 1f / (rate * 0.002f);
        holdLen = rate * 10 / 1000;
        SetKeyboard(KeySens, KeyHoldMs);
    }

    public void SetKeyboard(float sens, int holdMs) { KeySens = sens; KeyHoldMs = holdMs; holdKeys = rate * holdMs / 1000; }

    // Call after Learning ran for a while. Needs at least 4 clear key presses; otherwise leaves the settings alone.
    public string FinishLearning(out bool ok)
    {
        Learning = false;
        float[] p, d;
        lock (peaks) { p = peaks.ToArray(); d = durs.ToArray(); peaks.Clear(); durs.Clear(); inEv = false; }
        if (p.Length < 4) { ok = false; return "Keyboard: heard only " + p.Length + " presses, unchanged."; }
        Array.Sort(p); Array.Sort(d);
        float sens = Math.Min(10f, Math.Max(5f, 0.7f * p[p.Length / 4]));      // a bit under the quieter presses
        int ms = (int)Math.Min(60f, Math.Max(10f, 1.2f * d[d.Length / 2]));      // a bit over the typical ring time
        SetKeyboard(sens, ms); ok = true;
        return string.Format("Keyboard learned from {0} presses (ratio {1:F1}, mute {2} ms).", p.Length, sens, ms);
    }

    // In place. Output lags input by the lookahead (constant, also when Off).
    public void Process(float[] x, int n)
    {
        for (int i = 0; i < n; i++)
        {
            float v = x[i], d = Math.Abs(v - prev); prev = v;
            fast += af * (d - fast);
            if (Learning) Track(fast / Math.Max(slow, 0.0015f));
            float lim = (Keyboard ? KeySens : Sensitivity) * Math.Max(slow, 0.0015f);
            slow += asl * (Math.Min(d, lim) - slow);     // clipped: a click can't drag the baseline up, yet a steady loud sound still can
            if (On && fast > lim) hold = Keyboard ? holdKeys : holdLen;
            float target = hold > 0 ? 0f : 1f; if (hold > 0) hold--;
            g += (target - g) * (target < g ? down : up);
            float o = delay[di]; delay[di] = v; di = (di + 1) % delay.Length;
            x[i] = o * g;
        }
    }

    // one event = ratio rises past 2.5 and falls back under 1.5; record its peak and length
    void Track(float r)
    {
        if (!inEv) { if (r > 2.5f) { inEv = true; evPeak = r; evLen = 0; } return; }
        evPeak = Math.Max(evPeak, r); evLen++;
        if (r < 1.5f)
        {
            inEv = false;
            if (evPeak >= 5f) lock (peaks) { peaks.Add(evPeak); durs.Add(evLen * 1000f / rate); }   // room noise and voice wobble stay below ~4-5
        }
    }
}
