using System;

// Mutes mouse clicks, keyboard clicks and other short, sharp transients before the noise model sees them.
// Detector: fast (0.5 ms) vs slow (150 ms) envelope of the first difference (a high-pass), so it keys on
// sudden broadband spikes, not on level. A 2 ms lookahead lets the mute land before the click's peak.
// Keyboard mode: key thuds ring longer and are softer than mouse clicks, so it triggers earlier (lower ratio) and mutes longer.
// shortcut: fixed sensitivities, one detector band, a rule not a trained model; add sliders if it clips plosives (p/t/k).
class ClickGate
{
    public volatile bool On = true;
    public float Sensitivity = 8f;                       // trigger when fast > Sensitivity x slow (mouse clicks)
    public bool Keyboard;                                // also catch keyboard clicks: more sensitive, longer mute
    readonly float[] delay; int di;
    readonly float af, asl, down, up; readonly int holdLen, holdKeys;
    float prev, fast, slow = 0.01f, g = 1f; int hold;

    public ClickGate(int rate)
    {
        delay = new float[Math.Max(1, rate * 2 / 1000)];
        af = 1f / (rate * 0.0005f); asl = 1f / (rate * 0.15f);
        down = 1f / (rate * 0.0003f); up = 1f / (rate * 0.002f);
        holdLen = rate * 10 / 1000; holdKeys = rate * 30 / 1000;
    }

    // In place. Output lags input by the lookahead (constant, also when Off).
    public void Process(float[] x, int n)
    {
        for (int i = 0; i < n; i++)
        {
            float v = x[i], d = Math.Abs(v - prev); prev = v;
            fast += af * (d - fast);
            float lim = (Keyboard ? 6f : Sensitivity) * Math.Max(slow, 0.0015f);
            slow += asl * (Math.Min(d, lim) - slow);     // clipped: a click can't drag the baseline up, yet a steady loud sound still can
            if (On && fast > lim) hold = Keyboard ? holdKeys : holdLen;
            float target = hold > 0 ? 0f : 1f; if (hold > 0) hold--;
            g += (target - g) * (target < g ? down : up);
            float o = delay[di]; delay[di] = v; di = (di + 1) % delay.Length;
            x[i] = o * g;
        }
    }
}
