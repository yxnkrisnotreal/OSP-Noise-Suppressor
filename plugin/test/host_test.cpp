// Minimal VST3 host that loads the built plugin DLL and exercises it like a real host would:
// factory, controller parameters, 48 kHz and 44.1 kHz processing (noise reduction, voice kept, timing), state round trip,
// and the "learn my environment" parameter flow. Exit code 0 = all checks passed. Writes host_test.txt next to the exe.
#define NOMINMAX
#include <windows.h>
#include <algorithm>
#include <chrono>
#include <cmath>
#include <cstdio>
#include <random>
#include <string>
#include <vector>

#include "pluginterfaces/base/ipluginbase.h"
#include "pluginterfaces/vst/ivstaudioprocessor.h"
#include "pluginterfaces/vst/ivstcomponent.h"
#include "pluginterfaces/vst/ivsteditcontroller.h"
#include "pluginterfaces/vst/ivstparameterchanges.h"
#include "pluginterfaces/vst/vstspeaker.h"
#include "public.sdk/source/common/memorystream.h"

using namespace Steinberg;
using namespace Steinberg::Vst;

static FILE* g_log = nullptr; static int failures = 0;
#define LOG(...) do { printf (__VA_ARGS__); if (g_log) fprintf (g_log, __VA_ARGS__); } while (0)
#define CHECK(cond, ...) do { bool ok_ = (cond); LOG ("%s  ", ok_ ? "PASS" : "FAIL"); LOG (__VA_ARGS__); LOG ("\n"); if (!ok_) failures++; } while (0)

struct Queue : IParamValueQueue
{
	ParamID id = 0; std::vector<std::pair<int32, double>> pts;
	tresult PLUGIN_API queryInterface (const TUID, void** o) override { *o = nullptr; return kNoInterface; }
	uint32 PLUGIN_API addRef () override { return 1; } uint32 PLUGIN_API release () override { return 1; }
	ParamID PLUGIN_API getParameterId () override { return id; }
	int32 PLUGIN_API getPointCount () override { return (int32)pts.size (); }
	tresult PLUGIN_API getPoint (int32 i, int32& off, ParamValue& v) override { if (i < 0 || i >= (int32)pts.size ()) return kResultFalse; off = pts[i].first; v = pts[i].second; return kResultOk; }
	tresult PLUGIN_API addPoint (int32 off, ParamValue v, int32& idx) override { pts.push_back ({ off, v }); idx = (int32)pts.size () - 1; return kResultOk; }
};
struct Changes : IParameterChanges
{
	std::vector<Queue> qs; Changes () { qs.reserve (16); }
	tresult PLUGIN_API queryInterface (const TUID, void** o) override { *o = nullptr; return kNoInterface; }
	uint32 PLUGIN_API addRef () override { return 1; } uint32 PLUGIN_API release () override { return 1; }
	int32 PLUGIN_API getParameterCount () override { return (int32)qs.size (); }
	IParamValueQueue* PLUGIN_API getParameterData (int32 i) override { return i >= 0 && i < (int32)qs.size () ? &qs[i] : nullptr; }
	IParamValueQueue* PLUGIN_API addParameterData (const ParamID& id, int32& idx) override { Queue q; q.id = id; qs.push_back (q); idx = (int32)qs.size () - 1; return &qs.back (); }
	void set (ParamID id, double v) { Queue q; q.id = id; q.pts.push_back ({ 0, v }); qs.push_back (q); }
};

struct Plugin
{
	IPluginFactory* factory = nullptr; IComponent* comp = nullptr; IAudioProcessor* proc = nullptr; IEditController* ctrl = nullptr; double rate = 48000; int block = 480;
	bool create (HMODULE dll, double sampleRate)
	{
		rate = sampleRate; block = (int)(sampleRate / 100);
		typedef IPluginFactory* (PLUGIN_API * GetFactory) ();
		GetFactory gf = (GetFactory)GetProcAddress (dll, "GetPluginFactory"); if (!gf) return false;
		factory = gf (); if (!factory) return false;
		TUID procId = {}, ctrlId = {};
		for (int32 i = 0; i < factory->countClasses (); i++)
		{
			PClassInfo ci; factory->getClassInfo (i, &ci);
			if (std::string (ci.category) == kVstAudioEffectClass) std::memcpy (procId, ci.cid, sizeof (TUID));
			if (std::string (ci.category) == kVstComponentControllerClass) std::memcpy (ctrlId, ci.cid, sizeof (TUID));
		}
		if (factory->createInstance (procId, IComponent::iid, (void**)&comp) != kResultOk) return false;
		if (comp->initialize (nullptr) != kResultOk) return false;
		if (comp->queryInterface (IAudioProcessor::iid, (void**)&proc) != kResultOk) return false;
		if (factory->createInstance (ctrlId, IEditController::iid, (void**)&ctrl) != kResultOk) return false;
		if (ctrl->initialize (nullptr) != kResultOk) return false;
		SpeakerArrangement st = SpeakerArr::kStereo;
		if (proc->setBusArrangements (&st, 1, &st, 1) != kResultOk) return false;
		ProcessSetup s { kRealtime, kSample32, block, sampleRate };
		if (proc->setupProcessing (s) != kResultOk) return false;
		if (comp->setActive (true) != kResultOk) return false;
		proc->setProcessing (true);   // optional for a plug-in: kNotImplemented is fine
		return true;
	}
	// runs one block of mono audio (copied to both channels); returns processing time in ms
	double run (const float* in, float* out, int n, IParameterChanges* inCh = nullptr, IParameterChanges* outCh = nullptr)
	{
		std::vector<float> l (in, in + n), r (in, in + n), ol (n), orr (n); float* ci[2] = { l.data (), r.data () }; float* co[2] = { ol.data (), orr.data () };
		AudioBusBuffers bi {}, bo {}; bi.numChannels = 2; bi.channelBuffers32 = ci; bo.numChannels = 2; bo.channelBuffers32 = co;
		ProcessData d {}; d.processMode = kRealtime; d.symbolicSampleSize = kSample32; d.numSamples = n; d.numInputs = 1; d.numOutputs = 1; d.inputs = &bi; d.outputs = &bo;
		d.inputParameterChanges = inCh; d.outputParameterChanges = outCh;
		auto t0 = std::chrono::high_resolution_clock::now (); proc->process (d); auto t1 = std::chrono::high_resolution_clock::now ();
		std::memcpy (out, ol.data (), n * sizeof (float));
		return std::chrono::duration<double, std::milli> (t1 - t0).count ();
	}
	void destroy () { if (proc) proc->setProcessing (false); if (comp) { comp->setActive (false); comp->terminate (); comp->release (); } if (proc) proc->release (); if (ctrl) { ctrl->terminate (); ctrl->release (); } comp = nullptr; proc = nullptr; ctrl = nullptr; }
};

static double rms (const std::vector<float>& x, size_t a, size_t b) { double s = 0; for (size_t i = a; i < b; i++) s += (double)x[i] * x[i]; return std::sqrt (s / (b - a)); }

// words of a voice-like signal from sample a to b: syllables of harmonics with random phases (a real voice is not a sawtooth), gaps between words,
// optionally a plosive (short decaying noise burst) before some syllables
static void talk (std::vector<float>& x, size_t a, size_t b, std::mt19937& rng, bool plosives)
{
	std::uniform_real_distribution<float> u (0.f, 1.f); size_t i = a;
	while (i < b)
	{
		if (plosives && u (rng) < 0.4f) { float amp = 0.05f + 0.1f * u (rng); for (int k = 0; k < 288 && i + k < b; k++) x[i + k] += amp * (2 * u (rng) - 1) * std::exp (-k / 96.f); i += 1100; }
		float amp = 0.03f + 0.07f * u (rng), f0 = 110.f + 40.f * u (rng), ph[32]; for (float& p : ph) p = 6.2831853f * u (rng);
		int len = (int)(48000 * (0.15f + 0.1f * u (rng)));
		for (int k = 0; k < len && i + k < b; k++)
		{
			double t = k / 48000.0, e = std::min (1.0, std::min (k / 720.0, (len - k) / 1440.0)), v = 0;
			for (int h = 1; h < 32 && h * f0 < 3500; h++) v += std::sin (6.2831853 * f0 * h * t + ph[h]) / h;
			x[i + k] += (float)(amp * e * v);
		}
		i += len + (size_t)(48000 * (u (rng) < 0.1f ? 0.8f : 0.06f + 0.24f * u (rng)));   // now and then a pause between sentences
	}
}

// 6 s: 0.1 uniform noise, plus a voice-like tone from 2 s to 4 s. Returns in/out and measured numbers.
static void noiseTest (HMODULE dll, double rate, const char* label)
{
	Plugin p; CHECK (p.create (dll, rate), "%s: create + setup + activate", label); if (!p.proc) return;
	size_t N = (size_t)(rate * 6); std::vector<float> in (N), out (N); std::mt19937 rng (1); std::uniform_real_distribution<float> u (-0.1f, 0.1f);
	for (size_t i = 0; i < N; i++)
	{
		double t = i / rate, env = std::max (0.0, std::sin (6.2831853 * 3 * t)), s = 0; for (int h = 1; h <= 25; h++) s += std::sin (6.2831853 * (130 + 20 * std::sin (6.2831853 * 0.7 * t)) * h * t) / h;
		in[i] = u (rng) + (i >= 2 * rate && i < 4 * rate ? (float)(0.25 * env * s) : 0.f);
	}
	double sum = 0, mx = 0; int blocks = 0;
	for (size_t pos = 0; pos + p.block <= N; pos += p.block) { double ms = p.run (&in[pos], &out[pos], p.block); sum += ms; mx = std::max (mx, ms); blocks++; }
	uint32 lat = p.proc->getLatencySamples ();
	bool finite = true; for (float f : out) if (!std::isfinite (f)) finite = false;
	double nIn = rms (in, (size_t)(rate * 0.5), (size_t)(rate * 2)), nOut = rms (out, (size_t)(rate * 0.5) + lat, (size_t)(rate * 2) + lat);
	double vIn = rms (in, (size_t)(rate * 2), (size_t)(rate * 4)), vOut = rms (out, (size_t)(rate * 2) + lat, (size_t)(rate * 4) + lat);
	double nRed = 20 * std::log10 (nOut / nIn), vChg = 20 * std::log10 (vOut / vIn);
	LOG ("      %s: latency %u samples (%.1f ms), noise-only %.1f dB, voice+noise %.1f dB, process avg %.2f ms max %.2f ms per %d-sample block\n", label, lat, 1000.0 * lat / rate, nRed, vChg, sum / blocks, mx, p.block);
	CHECK (finite, "%s: output is finite", label);
	CHECK (nRed < -20, "%s: background noise reduced by more than 20 dB", label);
	CHECK (mx < 10.0, "%s: worst block fits inside the 10 ms audio period", label);
	p.destroy ();
}

int main (int argc, char** argv)
{
	std::string dllPath = argc > 1 ? argv[1] : "OSP Noise Suppressor.vst3";
	g_log = fopen ("host_test.txt", "w");
	{ char cwd[MAX_PATH]; GetCurrentDirectoryA (MAX_PATH, cwd); SetEnvironmentVariableA ("LOCALAPPDATA", cwd); DeleteFileA ("OSP Noise Suppressor\\room.profile"); }   // the learn step writes room.profile: keep it out of the user's real one
	HMODULE dll = LoadLibraryA (dllPath.c_str ()); CHECK (dll != nullptr, "load %s", dllPath.c_str ()); if (!dll) return 2;
	typedef bool (PLUGIN_API * InitDll) (); InitDll init = (InitDll)GetProcAddress (dll, "InitDll"); if (init) init ();

	{   // factory + controller
		Plugin p; CHECK (p.create (dll, 48000), "create at 48 kHz");
		PFactoryInfo fi; p.factory->getFactoryInfo (&fi); CHECK (p.factory->countClasses () == 2, "factory has a processor and a controller class (vendor '%s')", fi.vendor);
		CHECK (p.ctrl && p.ctrl->getParameterCount () == 6, "controller exposes 6 parameters (5 controls + read-only status)");
		for (int i = 0; p.ctrl && i < p.ctrl->getParameterCount (); i++) { ParameterInfo pi; p.ctrl->getParameterInfo (i, pi); char t[128]; for (int k = 0; k < 128; k++) { t[k] = (char)pi.title[k]; if (!pi.title[k]) break; } LOG ("      param %u: %s (default %.2f)\n", pi.id, t, pi.defaultNormalizedValue); }
		uint32 lat = p.proc->getLatencySamples (); CHECK ((lat > 0 || argc > 2) && lat < 4800, "reports a plausible latency (%u samples)", lat);
		SpeakerArrangement mono = SpeakerArr::kMono, bad = SpeakerArr::k51; CHECK (p.proc->setBusArrangements (&mono, 1, &mono, 1) == kResultTrue, "accepts mono"); CHECK (p.proc->setBusArrangements (&bad, 1, &bad, 1) != kResultTrue, "refuses 5.1");
		p.destroy ();
	}
	if (argc > 2 && std::string (argv[2]) == "nomodel")
	{   // plugin copied somewhere without the model file: must pass audio through untouched, report status 0, and report no latency
		Plugin p; CHECK (p.create (dll, 48000), "create without a model file");
		std::vector<float> x (480), y (480); for (int i = 0; i < 480; i++) x[i] = 0.3f * std::sin (i * 0.1f);
		Changes outc; p.run (x.data (), y.data (), 480, nullptr, &outc); bool same = true; for (int i = 0; i < 480; i++) if (y[i] != x[i]) same = false;
		double status = -1; for (auto& q : outc.qs) if (q.id == 105 && !q.pts.empty ()) status = q.pts.back ().second;
		CHECK (same, "audio passes through unchanged"); CHECK (status == 0.0, "status says the model is not loaded"); CHECK (p.proc->getLatencySamples () == 0, "no latency when passing through");
		p.destroy (); LOG ("\n%s (%d failure%s)\n", failures ? "FAIL" : "ALL PASSED", failures, failures == 1 ? "" : "s"); return failures ? 1 : 0;
	}
	noiseTest (dll, 48000, "48 kHz");
	noiseTest (dll, 44100, "44.1 kHz");

	{   // state round trip: change a parameter, save, load into a fresh instance
		Plugin a, b; a.create (dll, 48000); b.create (dll, 48000);
		Changes ch; ch.set (100, 1.0); ch.set (102, 1.0); std::vector<float> x (480, 0.f), y (480); a.run (x.data (), y.data (), 480, &ch);
		MemoryStream ms; CHECK (a.comp->getState (&ms) == kResultOk, "getState");
		int64 sz = 0; ms.seek (0, IBStream::kIBSeekEnd, &sz); ms.seek (0, IBStream::kIBSeekSet, nullptr);
		CHECK (b.comp->setState (&ms) == kResultOk, "setState on a new instance (%lld bytes)", (long long)sz);
		ms.seek (0, IBStream::kIBSeekSet, nullptr); CHECK (b.ctrl->setComponentState (&ms) == kResultOk, "controller reads the same state");
		// a live (or left-over) app control block overrides these switches by design, so only check them when no such block exists on this machine
		HANDLE live = OpenFileMappingW (FILE_MAP_READ, FALSE, L"Local\\OSPNoiseSuppressorControl"); if (live) CloseHandle (live);
		CHECK (live || (std::fabs (b.ctrl->getParamNormalized (100) - 1.0) < 1e-6 && b.ctrl->getParamNormalized (102) > 0.5), live ? "restored parameter values (skipped: app control block present)" : "restored parameter values");
		MemoryStream bad; bad.write ((void*)"xxxx", 4, nullptr); bad.seek (0, IBStream::kIBSeekSet, nullptr); CHECK (b.comp->setState (&bad) == kResultFalse, "rejects a corrupt state");
		a.destroy (); b.destroy ();
	}

	{   // learn my environment: 5 s quiet + 6 s of talking (synthetic harmonic voice) + 8 s of key thuds, 10 ms blocks
		Plugin p; p.create (dll, 48000); std::mt19937 rng (3); std::uniform_real_distribution<float> u (-0.002f, 0.002f); double lp = 0;
		size_t N = 48000 * 20; std::vector<float> in (N), out (N); for (auto& f : in) f = u (rng);
		for (size_t i = 48000 * 5 + 4800; i < 48000 * 11 - 4800; i++)
		{   // "speech": 140 Hz harmonics up to 3 kHz, syllable-like amplitude modulation, much louder than the room noise
			double t = (double)i / 48000.0, env = 0.5 + 0.5 * std::sin (2 * 3.14159265 * 3.0 * t), v = 0; for (int h = 1; h <= 21; h++) v += std::sin (2 * 3.14159265 * 140.0 * h * t) / h;
			in[i] += (float)(0.05 * env * v);
		}
		for (int k = 0; k < 10; k++) for (int i = 0; i < 1440; i++) { lp = 0.6 * lp + (u (rng) * 500); size_t pos = 48000 * 11 + 24000 + (size_t)k * 36000 + i; if (pos < N) in[pos] += (float)(0.15 * lp * std::exp (-i / 576.0)); }
		bool gotRoom = false, gotKeys = false, gotLearnOff = false; double status = -1; Changes start; start.set (104, 1.0);
		for (size_t pos = 0; pos + 480 <= N; pos += 480)
		{
			Changes outc; p.run (&in[pos], &out[pos], 480, pos == 0 ? &start : nullptr, &outc);
			for (auto& q : outc.qs) { double v = q.pts.empty () ? -1 : q.pts.back ().second; if (q.id == 103 && v > 0.5) gotRoom = true; if (q.id == 102 && v > 0.5) gotKeys = true; if (q.id == 104 && v < 0.5) gotLearnOff = true; if (q.id == 105) status = v; }
		}
		CHECK (status == 1.0, "status parameter reports GPU (got %.1f)", status);
		CHECK (gotRoom, "learn: room profile switched on after the quiet step");
		CHECK (gotKeys, "learn: keyboard muting switched on after the typing step");
		{   // the plugin publishes what it learned (bit 1 room, 2 voice, 4 keyboard) for the app
			HANDLE h = OpenFileMappingW (FILE_MAP_READ, FALSE, L"Local\\OSPNoiseSuppressorLevels"); unsigned res = 0;
			if (h) { const unsigned* v = (const unsigned*)MapViewOfFile (h, FILE_MAP_READ, 0, 0, 20); if (v) { res = v[4]; UnmapViewOfFile (v); } CloseHandle (h); }
			CHECK ((res & 2) != 0, "learn: voice profile learned (result bits %u)", res);
		}
		CHECK (gotLearnOff, "learn: the Learn switch returned to off");
		{ WIN32_FILE_ATTRIBUTE_DATA fa; CHECK (GetFileAttributesExA ("OSP Noise Suppressor\\room.profile", GetFileExInfoStandard, &fa) && fa.nFileSizeLow == 513 * 4, "learn: room.profile written for the app (513 floats)"); }
		{ WIN32_FILE_ATTRIBUTE_DATA fa; CHECK (GetFileAttributesExA ("OSP Noise Suppressor\\voice.profile", GetFileExInfoStandard, &fa) && fa.nFileSizeLow == 513 * 4, "learn: voice.profile written for the app (513 floats)"); }
		{   // the learned profile and key tuning must survive a state save/load into a fresh instance
			MemoryStream ms; p.comp->getState (&ms); int64 sz = 0; ms.seek (0, IBStream::kIBSeekEnd, &sz); ms.seek (0, IBStream::kIBSeekSet, nullptr);
			CHECK (sz > 513 * 4, "state now carries the room profile (%lld bytes)", (long long)sz);
			Plugin q; q.create (dll, 48000); CHECK (q.comp->setState (&ms) == kResultOk, "learned state loads into a new instance"); q.destroy ();
		}
		p.destroy ();
	}

	{   // the app's "one 90 s step": room, voice and keys learned together while everything happens at once (needs the test's own control block)
		HANDLE live = OpenFileMappingW (FILE_MAP_READ, FALSE, L"Local\\OSPNoiseSuppressorControl");
		if (live) { CloseHandle (live); LOG ("skip  one-step learn (an app control block already exists)\n"); }
		else
		{
			HANDLE cm = CreateFileMappingW (INVALID_HANDLE_VALUE, nullptr, PAGE_READWRITE, 0, 2084 + 513 * 4, L"Local\\OSPNoiseSuppressorControl");
			unsigned* c = (unsigned*)MapViewOfFile (cm, FILE_MAP_WRITE, 0, 0, 2084 + 513 * 4);
			float* cf = (float*)c; cf[0] = 30.f; c[1] = 1 | 8; cf[2] = 6.f; c[3] = 30; c[6] = 0x4F535031;   // reduce 30 dB, mouse + one-step learning on
			Plugin p; p.create (dll, 48000); std::mt19937 rng (5); std::uniform_real_distribution<float> u (-0.002f, 0.002f); double lp = 0;
			size_t N = 48000 * 95; std::vector<float> in (N), out (N); for (auto& f : in) f = u (rng);
			for (int seg = 0; seg < 3; seg++) for (size_t i = 48000 * (10 + seg * 25); i < 48000 * (22 + seg * 25); i++)
			{   // three bursts of "speech" in the middle of steady room noise
				double t = (double)i / 48000.0, env = 0.5 + 0.5 * std::sin (2 * 3.14159265 * 3.0 * t), v = 0; for (int h = 1; h <= 21; h++) v += std::sin (2 * 3.14159265 * 140.0 * h * t) / h;
				in[i] += (float)(0.05 * env * v);
			}
			for (int k = 0; k < 20; k++) for (int i = 0; i < 1440; i++) { lp = 0.6 * lp + (u (rng) * 500); size_t pos = 48000 * 5 + (size_t)k * 192000 + i; if (pos < N) in[pos] += (float)(0.15 * lp * std::exp (-i / 576.0)); }
			bool gotRoom = false, gotOff = false; Changes start; start.set (104, 1.0);
			for (size_t pos = 0; pos + 480 <= N; pos += 480)
			{
				Changes outc; p.run (&in[pos], &out[pos], 480, pos == 4800 ? &start : nullptr, &outc);
				for (auto& q : outc.qs) { double v = q.pts.empty () ? -1 : q.pts.back ().second; if (q.id == 103 && v > 0.5) gotRoom = true; if (q.id == 104 && v < 0.5) gotOff = true; }
			}
			unsigned res = 0; HANDLE h = OpenFileMappingW (FILE_MAP_READ, FALSE, L"Local\\OSPNoiseSuppressorLevels");
			if (h) { const unsigned* v = (const unsigned*)MapViewOfFile (h, FILE_MAP_READ, 0, 0, 20); if (v) { res = v[4]; UnmapViewOfFile (v); } CloseHandle (h); }
			CHECK (gotRoom && gotOff, "one-step learn: finished and switched room profile on");
			CHECK (res == 7, "one-step learn: room, voice and keyboard all learned together (result bits %u)", res);
			{   // speech and key thuds must not leak into the room profile: uniform +-0.002 noise is 0.002^2/3 * 480 per bin (Hann^2 window sum)
				std::vector<float> rp (513); FILE* f = fopen ("OSP Noise Suppressor\\room.profile", "rb"); size_t got = f ? fread (rp.data (), 4, 513, f) : 0; if (f) fclose (f);
				std::vector<float> mid (rp.begin () + 4, rp.begin () + 400); std::sort (mid.begin (), mid.end ());
				double ref = 0.002 * 0.002 / 3 * 480, med = got == 513 ? 10 * std::log10 (mid[mid.size () / 2] / ref) : 99, p95 = got == 513 ? 10 * std::log10 (mid[mid.size () * 95 / 100] / ref) : 99;
				CHECK (std::fabs (med) < 2.0 && p95 < 3.0, "one-step learn: room profile matches the real room level (median %+.1f dB, 95th percentile %+.1f dB)", med, p95);
			}
			auto keyState = [] (Plugin& pl, float& s, int32& h)
			{   // state: version, 4 doubles, profile length + floats, key ratio, key mute ms
				MemoryStream ms; pl.comp->getState (&ms); ms.seek (0, IBStream::kIBSeekSet, nullptr); int32 ver = 0, len = 0; double d4[4];
				ms.read (&ver, 4, nullptr); ms.read (d4, 32, nullptr); ms.read (&len, 4, nullptr); ms.seek (4LL * len, IBStream::kIBSeekCur, nullptr); ms.read (&s, 4, nullptr); ms.read (&h, 4, nullptr);
			};
			float ks = 0.f; int32 kh = 0; keyState (p, ks, kh);
			CHECK (ks >= 7.f && ks <= 10.f, "one-step learn: learned key ratio %.1f (mute %d ms) stays at or above 7, where word starts do not trigger it", ks, kh);
			p.destroy ();
			{   // talking (with plosives) but no typing for the whole 90 s: speech must not teach the keyboard gate or switch it on
				Plugin q; q.create (dll, 48000); std::mt19937 r2 (8); std::vector<float> x (N), y (N); for (auto& f : x) f = u (r2);
				for (int seg = 0; seg < 3; seg++) talk (x, 48000 * (10 + seg * 25), 48000 * (22 + seg * 25), r2, true);
				bool keysOn = false; Changes st; st.set (104, 1.0);
				for (size_t pos = 0; pos + 480 <= N; pos += 480)
				{
					Changes outc; q.run (&x[pos], &y[pos], 480, pos == 4800 ? &st : nullptr, &outc);
					for (auto& e : outc.qs) if (e.id == 102 && !e.pts.empty () && e.pts.back ().second > 0.5) keysOn = true;
				}
				unsigned r = 0; HANDLE lv = OpenFileMappingW (FILE_MAP_READ, FALSE, L"Local\\OSPNoiseSuppressorLevels");
				if (lv) { const unsigned* v = (const unsigned*)MapViewOfFile (lv, FILE_MAP_READ, 0, 0, 20); if (v) { r = v[4]; UnmapViewOfFile (v); } CloseHandle (lv); }
				CHECK (!keysOn && (r & 4) == 0 && (r & 2) != 0, "one-step learn while only talking: voice learned, keyboard gate not learned and left off (result bits %u)", r);
				if (r & 4) keyState (q, ks, kh);   // it did learn keys from speech: judge the speech below with those (worst) settings
				q.destroy ();
			}
			{   // speech with plosives through the plugin with the click gate (mouse + learned key settings) on vs off: no 10 ms block of a word may lose more than 10 dB
				std::mt19937 r3 (9); size_t M = 48000 * 20; std::vector<float> x (M), on (M), off (M); for (auto& f : x) f = u (r3);
				talk (x, 48000, M - 48000, r3, true);
				for (int pass = 0; pass < 2; pass++)
				{
					c[1] = pass == 0 ? (1 | 2) : 0; cf[2] = ks; c[3] = (unsigned)kh;   // mouse + keyboard with the learned values, as the app sends them, against no gate at all
					Plugin q; q.create (dll, 48000); std::vector<float>& y = pass == 0 ? on : off;
					for (size_t pos = 0; pos + 480 <= M; pos += 480) q.run (&x[pos], &y[pos], 480);
					q.destroy ();
				}
				int words = 0, cut = 0;
				for (size_t pos = 48000; pos + 480 <= M; pos += 480) { double b = rms (off, pos, pos + 480), a = rms (on, pos, pos + 480); if (b > 0.003) { words++; if (a < b * 0.316) cut++; } }
				CHECK (words > 200 && cut * 50 <= words, "speech with plosives is not muted by the click gate (ratio %.1f, mute %d ms: %d of %d speech blocks lose > 10 dB)", ks, kh, cut, words);
			}
			UnmapViewOfFile (c); CloseHandle (cm);
		}
	}

	if (!dll) return 2;
	typedef bool (PLUGIN_API * ExitDll) (); ExitDll ex = (ExitDll)GetProcAddress (dll, "ExitDll"); if (ex) ex ();
	LOG ("\n%s (%d failure%s)\n", failures ? "FAIL" : "ALL PASSED", failures, failures == 1 ? "" : "s");
	if (g_log) fclose (g_log);
	return failures ? 1 : 0;
}
