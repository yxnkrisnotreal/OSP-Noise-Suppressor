// OSP Noise Suppressor DSP core for the VST3 plugin: a C++ port of the app's Denoiser (NSNet2 48 kHz on the GPU through
// Windows ML / DirectML), ClickGate and room profile. Fixed 48 kHz; the plugin resamples around it.
#pragma once
#define NOMINMAX
#include <windows.h>
#include <bcrypt.h>
#include <algorithm>
#include <cmath>
#include <cstdint>
#include <atomic>
#include <cstring>
#include <mutex>
#include <string>
#include <vector>
#include <winrt/base.h>
#include <winrt/Windows.Foundation.h>
#include <winrt/Windows.Foundation.Collections.h>
#include <winrt/Windows.AI.MachineLearning.h>

namespace osp
{
// ---- mouse / keyboard click gate -------------------------------------------------------------------------------------------
// Fast (0.5 ms) vs slow (150 ms) envelope of the first difference; a 2 ms lookahead lets the mute land before the peak.
struct ClickGate
{
	bool on = true, keyboard = false, learning = false, talking = false;   // talking: the denoiser hears speech now (set before each block): no new mute starts then or 0.3 s after, learning skips events near it
	float sensitivity = 8.f, keySens = 6.f; int keyHoldMs = 30;

	explicit ClickGate (int rate = 48000) : rate (rate)
	{
		delay.assign (std::max (1, rate * 2 / 1000), 0.f);
		af = 1.f / (rate * 0.0005f); asl = 1.f / (rate * 0.15f); down = 1.f / (rate * 0.0003f); up = 1.f / (rate * 0.002f);
		holdLen = rate * 10 / 1000; setKeyboard (keySens, keyHoldMs);
	}
	void setKeyboard (float sens, int ms) { keySens = sens; keyHoldMs = ms; holdKeys = rate * ms / 1000; }

	// needs >= 4 clear key presses, else leaves the settings alone
	bool finishLearning (std::string* msg = nullptr)
	{
		learning = false; inEv = false; vet (false);
		std::vector<float> p = peaks, d = durs; peaks.clear (); durs.clear (); vet (true);
		if (p.size () < 4) { if (msg) *msg = "heard only " + std::to_string (p.size ()) + " presses away from speech"; return false; }
		std::sort (p.begin (), p.end ()); std::sort (d.begin (), d.end ());
		setKeyboard (std::min (10.f, std::max (7.f, 0.7f * p[p.size () / 4])), (int)std::min (60.f, std::max (10.f, 1.2f * d[d.size () / 2])));   // below 7 vowel onsets trigger it
		return true;
	}

	void process (float* x, int n)
	{
		if (!pt.empty ()) vet (talking || !learning);
		for (int i = 0; i < n; i++)
		{
			now++; quiet = talking ? 0 : quiet + 1;
			float v = x[i], d = std::fabs (v - prev); prev = v;
			fast += af * (d - fast);
			if (learning) track (fast / std::max (slow, 0.0015f));
			float lim = (keyboard ? keySens : sensitivity) * std::max (slow, 0.0015f);
			slow += asl * (std::min (d, lim) - slow);
			if (on && quiet >= rate * 3 / 10 && fast > lim) hold = keyboard ? holdKeys : holdLen;   // no new mute while you talk or 0.3 s after (same rule as learning): plosives (p/t/k) cross the ratio and whole syllables got cut
			float target = hold > 0 ? 0.f : 1.f; if (hold > 0) hold--;
			g += (target - g) * (target < g ? down : up);
			float o = delay[di]; delay[di] = v; di = (di + 1) % (int)delay.size ();
			x[i] = o * g;
		}
	}

private:
	void track (float r)
	{
		if (!inEv) { if (r > 2.5f) { inEv = true; evPeak = r; evLen = 0; } return; }
		evPeak = std::max (evPeak, r); evLen++;
		if (r < 1.5f) { inEv = false; if (evPeak >= 5.f && quiet >= rate * 3 / 10) { pk.push_back (evPeak); pd.push_back (evLen * 1000.f / rate); pt.push_back (now); } }
	}
	// plosives and word starts look like key presses: an event only counts if nobody talked 0.3 s before and after it.
	// drop: speech came (or learning ended), forget the waiting events; else keep the ones that stayed clear of speech for 0.3 s
	void vet (bool drop)
	{
		if (drop) { pk.clear (); pd.clear (); pt.clear (); return; }
		size_t i = 0; while (i < pt.size () && now - pt[i] >= rate * 3 / 10) { peaks.push_back (pk[i]); durs.push_back (pd[i]); i++; }
		pk.erase (pk.begin (), pk.begin () + i); pd.erase (pd.begin (), pd.begin () + i); pt.erase (pt.begin (), pt.begin () + i);
	}
	int rate, di = 0, holdLen = 0, holdKeys = 0, hold = 0, evLen = 0; bool inEv = false;
	float af, asl, down, up, prev = 0.f, fast = 0.f, slow = 0.01f, g = 1.f, evPeak = 0.f;
	int64_t now = 0, quiet = 0;
	std::vector<float> delay, peaks, durs, pk, pd; std::vector<int64_t> pt;
};

// ---- SHA-256 of a file (CNG), to refuse a swapped or damaged model ---------------------------------------------------------
inline std::string sha256File (const std::wstring& path)
{
	HANDLE f = CreateFileW (path.c_str (), GENERIC_READ, FILE_SHARE_READ, nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
	if (f == INVALID_HANDLE_VALUE) return "";
	BCRYPT_ALG_HANDLE alg = nullptr; BCRYPT_HASH_HANDLE h = nullptr; std::string out;
	if (BCryptOpenAlgorithmProvider (&alg, BCRYPT_SHA256_ALGORITHM, nullptr, 0) == 0 && BCryptCreateHash (alg, &h, nullptr, 0, nullptr, 0, 0) == 0)
	{
		std::vector<UCHAR> buf (1 << 20); DWORD got = 0; bool ok = true;
		while (ReadFile (f, buf.data (), (DWORD)buf.size (), &got, nullptr) && got) if (BCryptHashData (h, buf.data (), got, 0) != 0) { ok = false; break; }
		UCHAR dig[32];
		if (ok && BCryptFinishHash (h, dig, 32, 0) == 0) { char hex[3]; for (int i = 0; i < 32; i++) { sprintf_s (hex, "%02X", dig[i]); out += hex; } }
	}
	if (h) BCryptDestroyHash (h);
	if (alg) BCryptCloseAlgorithmProvider (alg, 0);
	CloseHandle (f);
	return out;
}

// ---- the denoiser ----------------------------------------------------------------------------------------------------------
class Denoiser
{
public:
	static constexpr int Win = 960, Hop = 512, Fft = 1024, Bins = 513, History = 64, Delay = Win - Hop;
	static constexpr const char* ModelSha = "E7386855E8CB99B8B502EEDB891A243E8746C019B6D29327633E2344CA520453";   // nsnet2-20ms-48k-baseline.onnx

	float minGain = 0.03f; bool useRoom = true, learningRoom = false, learningFree = false, learningVoice = false, onGpu = false; double lastMs = 0;

	Denoiser () : frame (Win, 0.f), ola (Win, 0.f), feat ((size_t)History * Bins, -12.f), re (Bins), im (Bins), w (Win), gains (Bins), gs (Bins, 0.f), voice (Bins, 0.f), shape { 1, History, Bins } {}

	// Loads the model (hash-checked) onto the GPU (or CPU). Call from a non-realtime thread. Returns "" or an error message.
	std::string init (const std::wstring& modelPath, bool gpu)
	{
		try
		{
			if (sha256File (modelPath) != ModelSha) return "model file missing or does not match the expected NSNet2 file";
			using namespace winrt::Windows::AI::MachineLearning;
			LearningModel model = LearningModel::LoadFromFilePath (modelPath);
			inName = model.InputFeatures ().GetAt (0).Name (); outName = model.OutputFeatures ().GetAt (0).Name ();
			LearningModelDevice dev (gpu ? LearningModelDeviceKind::DirectXHighPerformance : LearningModelDeviceKind::Cpu);
			LearningModelSessionOptions opt; opt.CloseModelOnSessionCreation (true);
			session = LearningModelSession (model, dev, opt);
			binding = LearningModelBinding (session);
			outTensor = TensorFloat::Create (shape); binding.Bind (outName, outTensor);
			T ();   // build the shared DFT tables now, not inside the first audio block
			{   // one throw-away run so GPU pipeline / shader setup happens here, not on the audio thread (first run is ~200 ms)
				TensorFloat warm = TensorFloat::CreateFromArray (shape, winrt::array_view<const float> (feat.data (), (uint32_t)feat.size ()));
				binding.Bind (inName, warm); session.Evaluate (binding, L"s"); warm.Close ();
			}
			onGpu = gpu; ready = true; return "";
		}
		catch (winrt::hresult_error const& e) { return winrt::to_string (e.message ()); }
		catch (std::exception const& e) { return e.what (); }
	}
	bool isReady () const { return ready; }
	bool speech () const { return hold > 0; }   // the model heard speech in the last ~150 ms
	void close () noexcept { ready = false; try { binding = nullptr; outTensor = nullptr; if (session) { session.Close (); session = nullptr; } } catch (...) {} }

	void reset ()
	{
		std::fill (feat.begin (), feat.end (), -12.f); std::fill (frame.begin (), frame.end (), 0.f); std::fill (ola.begin (), ola.end (), 0.f); std::fill (gs.begin (), gs.end (), 0.f); hold = 0;
		outQ.clear (); outHead = 0; pend = 0;
	}

	void push (const float* x, int n)
	{
		for (int i = 0; i < n; i++)
		{
			std::memmove (frame.data (), frame.data () + 1, (Win - 1) * sizeof (float)); frame[Win - 1] = x[i];
			if (++pend == Hop) { pend = 0; step (); }
		}
	}
	int available () const { return (int)(outQ.size () - outHead); }
	int drain (float* dst, int max)
	{
		int n = std::min (max, available ());
		std::memcpy (dst, outQ.data () + outHead, n * sizeof (float)); outHead += n;
		if (outHead > 8192) { outQ.erase (outQ.begin (), outQ.begin () + outHead); outHead = 0; }
		return n;
	}

	// room profile: mean input power per bin while the room is quiet; subtracted from what the model leaves behind
	void startRoomLearning (bool free = false) { roomSum.assign (Bins, 0.0); roomFrames = 0; freeEma = 0.f; learningFree = free; learningRoom = true; }
	bool finishRoomLearning ()
	{
		learningRoom = false; learningFree = false;
		if (roomSum.empty () || roomFrames < 100) return false;
		// geometric mean x e^0.5772 (= the mean for steady noise): a few loud hops (key presses, word starts) barely move it
		std::vector<float> p (Bins); for (int k = 0; k < Bins; k++) p[k] = (float)(std::exp (roomSum[k] / roomFrames) * 1.781);
		std::vector<float> old = roomProfile ();   // same as the app: average with the earlier lessons (a max only grows and eats quiet speech)
		if ((int)old.size () == Bins) for (int k = 0; k < Bins; k++) p[k] = 0.5f * (p[k] + old[k]);
		roomSum.clear (); setRoomProfile (p); return true;
	}
	// voice profile ("learn my voice"): average speech spectrum while you talk. While the model hears speech, those bins keep a minimum gain,
	// so word starts and tails are not chopped. Audio-thread only (learning and the app's settings are both applied from process()).
	void startVoiceLearning () { voiceAcc.assign (Bins, 0.0); voiceW = 0.0; learningVoice = true; }
	bool finishVoiceLearning ()
	{
		learningVoice = false;
		if (voiceAcc.empty () || voiceW < 3.0) { voiceAcc.clear (); return false; }
		std::vector<float> v (Bins); float mx = 0;
		for (int k = 0; k < Bins; k++) { double a = 0; int n = 0; for (int j = std::max (0, k - 1); j <= std::min (Bins - 1, k + 1); j++) { a += voiceAcc[j]; n++; } v[k] = (float)(a / n / voiceW); mx = std::max (mx, v[k]); }
		if (!(mx > 0)) { voiceAcc.clear (); return false; }   // the mic sent silence: same as the app, nothing learned
		for (int k = 0; k < Bins; k++) v[k] = k < 2 ? 0.f : std::sqrt (v[k] / mx);
		if (hasVoice && (int)voice.size () == Bins) for (int k = 0; k < Bins; k++) v[k] = 0.5f * (v[k] + voice[k]);   // averaged with what was learned (a max flattens the shape)
		voiceAcc.clear (); setVoiceProfile (v); return true;
	}
	std::vector<float> voiceProfile () const { return voice; }   // audio thread only
	void setVoiceProfile (const std::vector<float>& p)
	{
		if ((int)p.size () != Bins) return;
		float t = 0; for (float x : p) t += x; voice = p; voiceSum = t; hasVoice = t > 0.f;
	}

	// Called from the host's thread (state load/save) and, once, from the audio thread when learning ends. Writers take a mutex and
	// fill the buffer that is NOT in use, then publish it with one atomic store; the audio thread reads the published buffer lock-free.
	std::vector<float> roomProfile ()
	{
		std::lock_guard<std::mutex> lk (profMx); int i = profIdx.load (std::memory_order_acquire);
		if (i < 0) return {};
		return std::vector<float> (prof[i], prof[i] + Bins);
	}
	void setRoomProfile (const std::vector<float>& p)
	{
		std::lock_guard<std::mutex> lk (profMx);
		if (p.empty ()) { profIdx.store (-1, std::memory_order_release); return; }
		if ((int)p.size () != Bins) return;
		int cur = profIdx.load (std::memory_order_relaxed), next = cur == 0 ? 1 : 0;
		std::memcpy (prof[next], p.data (), Bins * sizeof (float)); profIdx.store (next, std::memory_order_release);
	}

private:
	struct Tables
	{
		std::vector<float> aw, sw, cosT, sinT;
		Tables () : aw (Win), sw (Win), cosT ((size_t)Bins * Win), sinT ((size_t)Bins * Win)
		{
			const double pi = 3.14159265358979323846;
			for (int n = 0; n < Win; n++) { aw[n] = sw[n] = (float)std::sqrt (0.5 - 0.5 * std::cos (2 * pi * n / Win)); }
			for (int k = 0; k < Hop; k++)
			{   // synthesis window = pseudo-inverse of the overlapping analysis taps
				double e = 0; for (int i = k; i < Win; i += Hop) e += (double)aw[i] * aw[i];
				for (int i = k; i < Win; i += Hop) sw[i] = (float)(aw[i] / e);
			}
			for (int k = 0; k < Bins; k++) for (int n = 0; n < Win; n++) { double a = 2 * pi * k * n / Fft; cosT[(size_t)k * Win + n] = (float)std::cos (a); sinT[(size_t)k * Win + n] = (float)std::sin (a); }
		}
	};
	static const Tables& T () { static const Tables t; return t; }   // shared by every instance

	void step ()
	{
		const Tables& t = T ();
		for (int n = 0; n < Win; n++) w[n] = frame[n] * t.aw[n];
		std::memmove (feat.data (), feat.data () + Bins, (size_t)(History - 1) * Bins * sizeof (float));
		float* last = feat.data () + (size_t)(History - 1) * Bins;
		for (int k = 0; k < Bins; k++)
		{
			const float* c = &t.cosT[(size_t)k * Win]; const float* s = &t.sinT[(size_t)k * Win];
			float r = 0, m = 0; for (int n = 0; n < Win; n++) { r += w[n] * c[n]; m -= w[n] * s[n]; }
			re[k] = r; im[k] = m; last[k] = std::log10 (std::max (r * r + m * m, 1e-12f));
		}
		bool modelOk = false;
		if (ready)
		{
			LARGE_INTEGER a, b, f; QueryPerformanceCounter (&a);
			try
			{
				using namespace winrt::Windows::AI::MachineLearning;
				TensorFloat input = TensorFloat::CreateFromArray (shape, winrt::array_view<const float> (feat.data (), (uint32_t)feat.size ()));
				binding.Bind (inName, input);
				session.Evaluate (binding, L"s");
				auto view = outTensor.GetAsVectorView ();
				view.GetMany (view.Size () - Bins, winrt::array_view<float> (gains.data (), (uint32_t)Bins));
				input.Close (); modelOk = true;
			}
			catch (...) { ready = false; }   // the model failed at run time: fall back to pass-through from here on
			QueryPerformanceCounter (&b); QueryPerformanceFrequency (&f); lastMs = 1000.0 * (b.QuadPart - a.QuadPart) / f.QuadPart;
		}
		int pi = profIdx.load (std::memory_order_acquire); const float* roomProf = pi < 0 ? nullptr : prof[pi]; bool useProf = useRoom && roomProf != nullptr;
		// is there speech? the model keeps the harmonics of a voice and shuts everything else, so look at its strongest quarter of bins between
		// 190 Hz and 4.5 kHz: close to 1 when someone talks, low for steady noise
		float score = 0.f;
		if (modelOk)
		{
			float band[93]; for (int k = 4; k <= 96; k++) band[k - 4] = std::min (1.f, gains[k]);
			std::sort (band, band + 93); float sc = 0; for (int i = 93 - 23; i < 93; i++) sc += band[i]; score = sc / 23.f;
		}
		if (score > 0.50f) hold = 14; else if (hold > 0) hold--;
		bool speech = hold > 0; float rho = speech ? 0.92f : 0.70f;
		float wt = (learningVoice && !voiceAcc.empty () && score > 0.20f) ? score - 0.20f : 0.f; voiceW += wt;   // every hop counts in proportion to how sure the model is that it hears speech
		bool take = true;   // free (90 s) mode: room noise = hops with no speech and no sudden spike
		if (learningRoom && learningFree)
		{
			float tot = 0.f; for (int k = 0; k < Bins; k++) tot += re[k] * re[k] + im[k] * im[k];
			take = !speech && score <= 0.20f && (freeEma <= 0.f || tot <= 3.f * freeEma);   // score 0.2..0.5 is quiet speech (it counts for the voice), not room
			if (take) freeEma = freeEma <= 0.f ? tot : freeEma + 0.02f * (tot - freeEma);   // only room hops move the level: key presses or missed speech must not lift it
		}
		for (int k = 0; k < Bins; k++)
		{
			float g = modelOk ? std::min (1.f, gains[k]) : 1.f;
			float pin = re[k] * re[k] + im[k] * im[k];
			if (learningRoom && take && !roomSum.empty ()) { roomSum[k] += std::log (std::max (pin, 1e-12f)); if (k == 0) roomFrames++; }
			if (wt > 0.f) voiceAcc[k] += wt * pin;
			if (speech && hasVoice) g = std::max (g, 0.45f * voice[k]);   // keep your voice's bins open while you are talking
			if (useProf && !speech) g *= (float)std::sqrt (std::max (0.1, 1.0 - 1.2 * roomProf[k] / std::max (pin, 1e-12f)));   // not while you talk: it eats quiet speech
			if (modelOk) { if (g >= gs[k]) gs[k] = g; else gs[k] = gs[k] * rho + g * (1.f - rho); g = std::max (minGain, gs[k]); }   // opens at once, closes gradually
			re[k] *= g; im[k] *= g;
		}
		float nyq = re[Bins - 1];
		for (int n = 0; n < Win; n++)
		{
			float s = re[0] + ((n & 1) == 0 ? nyq : -nyq);
			for (int k = 1; k < Bins - 1; k++) s += 2 * (re[k] * t.cosT[(size_t)k * Win + n] - im[k] * t.sinT[(size_t)k * Win + n]);
			ola[n] += s / Fft * t.sw[n];
		}
		outQ.insert (outQ.end (), ola.begin (), ola.begin () + Hop);
		std::memmove (ola.data (), ola.data () + Hop, (Win - Hop) * sizeof (float)); std::fill (ola.begin () + (Win - Hop), ola.end (), 0.f);
	}

	std::vector<float> frame, ola, feat, re, im, w, gains, gs, voice, outQ; size_t outHead = 0;
	float prof[2][Bins] = {}; std::atomic<int> profIdx { -1 }; std::mutex profMx;   // room profile double buffer
	float freeEma = 0.f;   // free (90 s) learning: running level of the non-speech hops
	std::vector<double> roomSum, voiceAcc; int roomFrames = 0, pend = 0, hold = 0; double voiceW = 0.0; bool ready = false, hasVoice = false; float voiceSum = 0.f;
	std::vector<int64_t> shape;
	winrt::hstring inName, outName;
	winrt::Windows::AI::MachineLearning::LearningModelSession session { nullptr };
	winrt::Windows::AI::MachineLearning::LearningModelBinding binding { nullptr };
	winrt::Windows::AI::MachineLearning::TensorFloat outTensor { nullptr };
};
} // namespace osp
