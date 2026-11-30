// Stillvoice as a VST3 effect: runs the NSNet2 48 kHz model on the GPU (Windows ML) plus click gate and room profile.
// Meant to be hosted by something that applies VST3 effects to a microphone system-wide, e.g. a VST3-capable Equalizer APO build.
#include "core.h"
#include <sddl.h>

#include "public.sdk/source/main/pluginfactory.h"
#include "public.sdk/source/vst/vstaudioeffect.h"
#include "public.sdk/source/vst/vsteditcontroller.h"
#include "base/source/fstreamer.h"
#include "pluginterfaces/base/ibstream.h"
#include "pluginterfaces/vst/ivstparameterchanges.h"
#include "pluginterfaces/vst/vstspeaker.h"

using namespace Steinberg;
using namespace Steinberg::Vst;

namespace {
const FUID ProcessorUID (0x5F11C2A9, 0x82E74319, 0x97198C5D, 0x126B2B03);
const FUID ControllerUID (0xC941725D, 0xBBBB4CC2, 0xB3DF91EA, 0xCA212B2E);
enum : ParamID { kReduction = 100, kMouse, kKeys, kRoom, kLearn, kStatus };   // kStatus is read-only: 0 = no model (audio passes through), 0.5 = CPU, 1 = GPU
constexpr int32 kStateVersion = 1;

// models live next to the plugin DLL, or in %ProgramData%\Stillvoice (readable by Windows' audio service)
std::wstring findModel ()
{
	const wchar_t* name = L"nsnet2-20ms-48k-baseline.onnx";
	std::vector<std::wstring> dirs;
	HMODULE h = nullptr;
	if (GetModuleHandleExW (GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT, (LPCWSTR)&findModel, &h))
	{
		wchar_t p[MAX_PATH]; DWORD n = GetModuleFileNameW (h, p, MAX_PATH);
		if (n && n < MAX_PATH) { std::wstring s (p); dirs.push_back (s.substr (0, s.find_last_of (L'\\'))); }
	}
	wchar_t pd[MAX_PATH]; if (GetEnvironmentVariableW (L"ProgramData", pd, MAX_PATH)) dirs.push_back (std::wstring (pd) + L"\\Stillvoice"); if (GetEnvironmentVariableW (L"ProgramData", pd, MAX_PATH)) dirs.push_back (std::wstring (pd) + L"\\OSP Noise Suppressor");   // folder name before the Stillvoice rename
	for (auto& d : dirs) { std::wstring f = d + L"\\" + name; if (GetFileAttributesW (f.c_str ()) != INVALID_FILE_ATTRIBUTES) return f; }
	return L"";
}

// Level meter for the Stillvoice app: two peak values (before / after denoising) plus a timestamp, in a named shared-memory block. No audio is shared.
// Same-session read access for everyone; only this process writes. shortcut: several plugin instances share one block (last writer wins), fine for one mic.
struct SharedLevels { volatile float in, out; volatile DWORD tick; volatile uint32_t learnPhase, learnResult; };   // learnPhase: 0 idle, 1 quiet, 2 voice, 3 keyboard; result bits: 1 room, 2 voice, 4 keyboard
struct LevelBlock
{
	HANDLE map = nullptr; SharedLevels* v = nullptr;
	LevelBlock ()
	{
		SECURITY_ATTRIBUTES sa = { sizeof (sa), nullptr, FALSE };
		if (!ConvertStringSecurityDescriptorToSecurityDescriptorW (L"D:(A;;GA;;;OW)(A;;GA;;;SY)(A;;GR;;;WD)", SDDL_REVISION_1, &sa.lpSecurityDescriptor, nullptr)) return;
		map = CreateFileMappingW (INVALID_HANDLE_VALUE, &sa, PAGE_READWRITE, 0, sizeof (SharedLevels), L"Local\\StillvoiceLevels");
		LocalFree (sa.lpSecurityDescriptor);
		if (map) v = (SharedLevels*)MapViewOfFile (map, FILE_MAP_WRITE, 0, 0, sizeof (SharedLevels));
	}
	~LevelBlock () { if (v) UnmapViewOfFile ((void*)v); if (map) CloseHandle (map); }
	void put (float in, float out, uint32_t phase, uint32_t result) { if (v) { v->in = in; v->out = out; v->learnPhase = phase; v->learnResult = result; v->tick = GetTickCount (); } }
};

// Settings from the Stillvoice app (optional): the app creates this block while it runs the plugin, and the plugin follows it: reduction, mouse/keyboard
// gate, room profile and "learn" requests, so the app's controls drive the same engine. Layout must match PluginLink.cs. Values are clamped here.
struct AppControl { volatile float reduceDb; volatile uint32_t flags; volatile float keySens; volatile int32_t keyHold; volatile uint32_t learnSeq, profileSeq, magic; volatile float profile[513]; volatile uint32_t voiceSeq; volatile float voice[513]; };
constexpr uint32_t kCtlMagic = 0x4F535031;

// streaming linear resampler (host rate <-> 48 kHz). shortcut: no anti-alias filter, fine for 44.1/48/32 kHz, aliases when downsampling from 96 kHz+
struct Lin
{
	double step = 1.0, pos = 0.0; float prev = 0.f;
	void setup (double inRate, double outRate) { step = inRate / outRate; pos = 0.0; prev = 0.f; }
	void run (const float* in, int n, std::vector<float>& out)
	{
		for (int i = 0; i < n; i++)
		{
			float cur = in[i];
			while (pos < 1.0) { out.push_back (prev + (cur - prev) * (float)pos); pos += step; }
			pos -= 1.0; prev = cur;
		}
	}
};
} // namespace

// ---- processor ---------------------------------------------------------------------------------------------------------------
class OspProcessor : public AudioEffect
{
public:
	OspProcessor () { setControllerClass (ControllerUID); }
	~OspProcessor () override { den.close (); if (ctl) UnmapViewOfFile ((void*)ctl); if (ctlMap) CloseHandle (ctlMap); }
	static FUnknown* createInstance (void*) { return (IAudioProcessor*)new OspProcessor; }

	tresult PLUGIN_API initialize (FUnknown* ctx) SMTG_OVERRIDE
	{
		tresult r = AudioEffect::initialize (ctx); if (r != kResultOk) return r;
		addAudioInput (STR16 ("Input"), SpeakerArr::kStereo);
		addAudioOutput (STR16 ("Output"), SpeakerArr::kStereo);
		return kResultOk;
	}
	tresult PLUGIN_API setBusArrangements (SpeakerArrangement* in, int32 nIn, SpeakerArrangement* out, int32 nOut) SMTG_OVERRIDE
	{
		if (nIn == 1 && nOut == 1 && in[0] == out[0] && (in[0] == SpeakerArr::kMono || in[0] == SpeakerArr::kStereo)) return AudioEffect::setBusArrangements (in, nIn, out, nOut);
		return kResultFalse;
	}
	tresult PLUGIN_API canProcessSampleSize (int32 s) SMTG_OVERRIDE { return s == kSample32 ? kResultOk : kResultFalse; }

	tresult PLUGIN_API setupProcessing (ProcessSetup& s) SMTG_OVERRIDE
	{
		rate = s.sampleRate; if (rate < 8000) rate = 48000;
		toModel.setup (rate, 48000.0); fromModel.setup (48000.0, rate);
		gate = osp::ClickGate (48000); applyKeys ();
		if (!tried)
		{   // model load is slow, so it happens here (not on the audio thread). GPU first, CPU if that fails.
			tried = true; std::wstring path = findModel ();
			if (path.empty ()) loadError = "model file not found";
			else { loadError = den.init (path, true); if (!loadError.empty ()) { std::string e2 = den.init (path, false); if (e2.empty ()) loadError.clear (); } }
			if (!loadError.empty ()) den.close ();
		}
		statusSent = false;
		return AudioEffect::setupProcessing (s);
	}
	tresult PLUGIN_API setActive (TBool state) SMTG_OVERRIDE
	{
		if (state)
		{
			den.reset (); gate = osp::ClickGate (48000); applyKeys (); toModel.setup (rate, 48000.0); fromModel.setup (48000.0, rate);
			host.assign (primeSamples (), 0.f); head = 0; phase = 0; den.learningRoom = false;
		}
		return AudioEffect::setActive (state);
	}
	uint32 PLUGIN_API getLatencySamples () SMTG_OVERRIDE { return den.isReady () ? primeSamples () + (uint32)std::ceil ((osp::Denoiser::Delay + 96) * rate / 48000.0) : 0; }   // + the click gate's 2 ms lookahead

	tresult PLUGIN_API process (ProcessData& d) SMTG_OVERRIDE
	{
		if (d.inputParameterChanges) applyParams (*d.inputParameterChanges);
		pollApp (d.outputParameterChanges);
		if (!statusSent && d.outputParameterChanges) { send (d.outputParameterChanges, kStatus, den.isReady () ? (den.onGpu ? 1.0 : 0.5) : 0.0); statusSent = true; }   // lets the user see whether the GPU is really in use
		int n = d.numSamples; if (n <= 0 || d.numInputs < 1 || d.numOutputs < 1) return kResultOk;
		AudioBusBuffers& in = d.inputs[0]; AudioBusBuffers& out = d.outputs[0];
		int chIn = in.numChannels, chOut = out.numChannels; if (chIn < 1 || chOut < 1) return kResultOk;
		if (!den.isReady ())
		{   // no model (missing file, GPU and CPU both failed): hand the audio through untouched
			for (int c = 0; c < chOut; c++) { const float* src = in.channelBuffers32[std::min (c, chIn - 1)]; if (out.channelBuffers32[c] != src) std::memcpy (out.channelBuffers32[c], src, n * sizeof (float)); }
			out.silenceFlags = in.silenceFlags; return kResultOk;
		}
		mono.resize (n);
		for (int i = 0; i < n; i++) { float s = 0; for (int c = 0; c < chIn; c++) s += in.channelBuffers32[c][i]; mono[i] = s / chIn; }
		x48.clear (); if (rate == 48000.0) x48.assign (mono.begin (), mono.end ()); else toModel.run (mono.data (), n, x48);
		gate.on = mouse || keys; gate.keyboard = keys; gate.talking = den.speech ();
		if (!x48.empty ()) { gate.process (x48.data (), (int)x48.size ()); den.push (x48.data (), (int)x48.size ()); }
		int avail = den.available (); y48.resize (avail); den.drain (y48.data (), avail);
		if (rate == 48000.0) host.insert (host.end (), y48.begin (), y48.end ()); else fromModel.run (y48.data (), avail, host);
		int have = (int)(host.size () - head);
		for (int c = 0; c < chOut; c++)
		{
			float* o = out.channelBuffers32[c];
			for (int i = 0; i < n; i++) o[i] = i < have ? host[head + i] : 0.f;   // underrun -> silence, never garbage
		}
		float pin = 0.f, pout = 0.f; for (int i = 0; i < n; i++) { pin = std::max (pin, std::fabs (mono[i])); pout = std::max (pout, std::fabs (out.channelBuffers32[0][i])); }
		levels.put (pin, pout, (uint32_t)phase, learnResult);
		head += std::min (n, have); if (head > 16384) { host.erase (host.begin (), host.begin () + head); head = 0; }
		out.silenceFlags = 0;
		learnTick (n, d.outputParameterChanges);
		return kResultOk;
	}

	tresult PLUGIN_API setState (IBStream* s) SMTG_OVERRIDE
	{
		IBStreamer r (s, kLittleEndian); int32 v = 0; if (!r.readInt32 (v) || v != kStateVersion) return kResultFalse;
		double d[4]; for (double& x : d) if (!r.readDouble (x)) return kResultFalse;
		setReduction (d[0]); mouse = d[1] > 0.5; keys = d[2] > 0.5; den.useRoom = d[3] > 0.5;
		int32 len = 0; if (r.readInt32 (len) && (len == 0 || len == osp::Denoiser::Bins))
		{
			std::vector<float> p (len); bool whole = true; for (float& f : p) if (!r.readFloat (f) || !std::isfinite (f) || f < 0.f) whole = false;
			if (whole) den.setRoomProfile (p);
			float ks = 6.f; int32 kh = 30;
			if (r.readFloat (ks) && r.readInt32 (kh) && std::isfinite (ks)) { keySens = std::min (10.f, std::max (5.f, ks)); keyHold = std::min (60, std::max (10, (int)kh)); applyKeys (); }   // same limits as learning
		}
		return kResultOk;
	}
	tresult PLUGIN_API getState (IBStream* s) SMTG_OVERRIDE
	{
		IBStreamer w (s, kLittleEndian); w.writeInt32 (kStateVersion);
		w.writeDouble ((reductionDb - 6.0) / 54.0); w.writeDouble (mouse ? 1 : 0); w.writeDouble (keys ? 1 : 0); w.writeDouble (den.useRoom ? 1 : 0);
		std::vector<float> p = den.roomProfile (); w.writeInt32 ((int32)p.size ()); for (float f : p) w.writeFloat (f);
		w.writeFloat (keySens); w.writeInt32 (keyHold);
		return kResultOk;
	}

private:
	LevelBlock levels;
	HANDLE ctlMap = nullptr; const AppControl* ctl = nullptr; DWORD ctlTry = 0; uint32_t learnResult = 0, seenVoice = 0, seenLearn = 0, seenProfile = 0, seenFlags = 0xFFFFFFFF; float seenReduce = -1.f, seenSens = -1.f; int32_t seenHold = -1;

	void pollApp (IParameterChanges* out)
	{
		if (!ctl)
		{   // look for the app's block once a second; once opened it stays valid even if the app restarts (the app re-uses the same block)
			DWORD now = GetTickCount (); if (now - ctlTry < 1000) return; ctlTry = now;
			ctlMap = OpenFileMappingW (FILE_MAP_READ, FALSE, L"Local\\StillvoiceControl"); if (!ctlMap) return;
			ctl = (const AppControl*)MapViewOfFile (ctlMap, FILE_MAP_READ, 0, 0, sizeof (AppControl));
			if (!ctl) { CloseHandle (ctlMap); ctlMap = nullptr; return; }
			seenLearn = ctl->learnSeq;   // a learn request from before we looked is not ours to run
		}
		if (ctl->magic != kCtlMagic) return;
		float red = ctl->reduceDb; if (std::isfinite (red) && red != seenReduce) { seenReduce = red; setReduction ((std::min (60.f, std::max (6.f, red)) - 6.0) / 54.0); }
		uint32_t fl = ctl->flags; if (fl != seenFlags) { seenFlags = fl; mouse = fl & 1; keys = fl & 2; den.useRoom = fl & 4; freeLearn = fl & 8; }
		float ks = ctl->keySens; int32_t kh = ctl->keyHold;
		if (std::isfinite (ks) && (ks != seenSens || kh != seenHold)) { seenSens = ks; seenHold = kh; keySens = std::min (10.f, std::max (5.f, ks)); keyHold = std::min (60, std::max (10, (int)kh)); applyKeys (); }
		uint32_t ps = ctl->profileSeq;
		if (ps != seenProfile)
		{
			seenProfile = ps; std::vector<float> p (osp::Denoiser::Bins); bool ok = true;
			for (int i = 0; i < osp::Denoiser::Bins; i++) { p[i] = ctl->profile[i]; if (!std::isfinite (p[i]) || p[i] < 0.f) ok = false; }
			if (ok && den.isReady ()) den.setRoomProfile (p);
		}
		uint32_t vs = ctl->voiceSeq;
		if (vs != seenVoice)
		{
			seenVoice = vs; std::vector<float> v (osp::Denoiser::Bins); bool ok = true;
			for (int i = 0; i < osp::Denoiser::Bins; i++) { v[i] = ctl->voice[i]; if (!std::isfinite (v[i]) || v[i] < 0.f || v[i] > 1.f) ok = false; }
			if (ok && den.isReady ()) den.setVoiceProfile (v);
		}
		uint32_t ls = ctl->learnSeq;
		if (ls != seenLearn) { seenLearn = ls; if (phase == 0 && den.isReady ()) beginLearn (); }
	}
	uint32 primeSamples () const { return (uint32)std::ceil ((osp::Denoiser::Hop + 64) * rate / 48000.0); }   // output FIFO head start: one hop plus margin
	void setReduction (double norm) { reductionDb = 6.0 + 54.0 * std::min (1.0, std::max (0.0, norm)); den.minGain = (float)std::pow (10.0, -reductionDb / 20.0); }
	void applyKeys () { gate.setKeyboard (keySens, keyHold); }

	void applyParams (IParameterChanges& ch)
	{
		for (int32 i = 0; i < ch.getParameterCount (); i++)
		{
			IParamValueQueue* q = ch.getParameterData (i); if (!q || q->getPointCount () < 1) continue;
			int32 off; ParamValue v; if (q->getPoint (q->getPointCount () - 1, off, v) != kResultOk) continue;
			switch (q->getParameterId ())
			{
				case kReduction: setReduction (v); break;
				case kMouse: mouse = v > 0.5; break;
				case kKeys: keys = v > 0.5; break;
				case kRoom: den.useRoom = v > 0.5; break;
				case kLearn: if (v > 0.5 && phase == 0 && den.isReady ()) beginLearn (); break;
			}
		}
	}

	// 5 s quiet (room profile) then 8 s typing (keyboard gate), like the app's "Learn my environment"
	// the app's "one 90 s step" switch (flag bit 8) learns room, voice and keyboard all at once; otherwise the three short steps
	void beginLearn ()
	{
		learnResult = 0;
		if (freeLearn) { den.startRoomLearning (true); den.startVoiceLearning (); gate.learning = true; phase = 4; left = (int64)(90 * rate); }
		else { den.startRoomLearning (); phase = 1; left = (int64)(5 * rate); }
	}
	void learnTick (int n, IParameterChanges* out)
	{
		if (phase == 0) return;
		left -= n; if (left > 0) return;
		if (phase == 4)
		{
			if (den.finishRoomLearning ()) { den.useRoom = true; learnResult |= 1; send (out, kRoom, 1.0); saveRoomFile (den.roomProfile ()); }
			if (den.finishVoiceLearning ()) { learnResult |= 2; saveProfileFile (L"voice.profile", den.voiceProfile ()); }
			if (gate.finishLearning ()) { keySens = gate.keySens; keyHold = gate.keyHoldMs; keys = true; learnResult |= 4; send (out, kKeys, 1.0); }
			phase = 0; send (out, kLearn, 0.0);
		}
		else if (phase == 1)
		{   // quiet -> room profile, then 6 s of talking for the voice profile
			if (den.finishRoomLearning ()) { den.useRoom = true; learnResult |= 1; send (out, kRoom, 1.0); saveRoomFile (den.roomProfile ()); }
			den.startVoiceLearning (); phase = 2; left = (int64)(6 * rate);
		}
		else if (phase == 2)
		{   // then 8 s of typing for the keyboard gate
			if (den.finishVoiceLearning ()) { learnResult |= 2; saveProfileFile (L"voice.profile", den.voiceProfile ()); }
			gate.learning = true; phase = 3; left = (int64)(8 * rate);
		}
		else
		{
			if (gate.finishLearning ()) { keySens = gate.keySens; keyHold = gate.keyHoldMs; keys = true; learnResult |= 4; send (out, kKeys, 1.0); }
			phase = 0; send (out, kLearn, 0.0);
		}
	}
	// the app keeps the room profile in %LOCALAPPDATA%\Stillvoice\room.profile (513 floats); write the extended one back so the app loads it
	static void saveRoomFile (const std::vector<float>& p) { saveProfileFile (L"room.profile", p); }
	static void saveProfileFile (const wchar_t* name, const std::vector<float>& p)
	{
		wchar_t dir[MAX_PATH]; if (p.size () != osp::Denoiser::Bins || !GetEnvironmentVariableW (L"LOCALAPPDATA", dir, MAX_PATH)) return;
		std::wstring d = std::wstring (dir) + L"\\Stillvoice"; CreateDirectoryW (d.c_str (), nullptr);
		HANDLE h = CreateFileW ((d + L"\\" + name).c_str (), GENERIC_WRITE, 0, nullptr, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr); if (h == INVALID_HANDLE_VALUE) return;
		DWORD w; WriteFile (h, p.data (), (DWORD)(p.size () * sizeof (float)), &w, nullptr); CloseHandle (h);
	}
	static void send (IParameterChanges* out, ParamID id, ParamValue v)
	{
		if (!out) return; int32 idx = 0; IParamValueQueue* q = out->addParameterData (id, idx); int32 pi = 0; if (q) q->addPoint (0, v, pi);
	}

	osp::Denoiser den; osp::ClickGate gate { 48000 }; Lin toModel, fromModel;
	std::vector<float> mono, x48, y48, host; size_t head = 0;
	double rate = 48000.0, reductionDb = 30.0; bool mouse = true, keys = false, freeLearn = false, tried = false, statusSent = false; std::string loadError;
	float keySens = 6.f; int32 keyHold = 30; int phase = 0; int64 left = 0;
};

// ---- controller (parameters only: no editor window) ----------------------------------------------------------------------
class OspController : public EditController
{
public:
	static FUnknown* createInstance (void*) { return (IEditController*)new OspController; }
	tresult PLUGIN_API initialize (FUnknown* ctx) SMTG_OVERRIDE
	{
		tresult r = EditController::initialize (ctx); if (r != kResultOk) return r;
		parameters.addParameter (new RangeParameter (STR16 ("Noise reduction"), kReduction, STR16 ("dB"), 6, 60, 30, 0, ParameterInfo::kCanAutomate));
		parameters.addParameter (STR16 ("Mute mouse clicks"), nullptr, 1, 1.0, ParameterInfo::kCanAutomate, kMouse);
		parameters.addParameter (STR16 ("Mute keyboard clicks"), nullptr, 1, 0.0, ParameterInfo::kCanAutomate, kKeys);
		parameters.addParameter (STR16 ("Use room profile"), nullptr, 1, 1.0, ParameterInfo::kCanAutomate, kRoom);
		parameters.addParameter (STR16 ("Learn my environment"), nullptr, 1, 0.0, 0, kLearn);
		auto* status = new StringListParameter (STR16 ("Status"), kStatus, nullptr, ParameterInfo::kIsReadOnly);
		status->appendString (STR16 ("Model not loaded (audio passes through)")); status->appendString (STR16 ("Running on CPU")); status->appendString (STR16 ("Running on GPU"));
		parameters.addParameter (status);
		return kResultOk;
	}
	tresult PLUGIN_API setComponentState (IBStream* s) SMTG_OVERRIDE
	{
		IBStreamer r (s, kLittleEndian); int32 v = 0; if (!r.readInt32 (v) || v != kStateVersion) return kResultFalse;
		double d[4]; for (double& x : d) if (!r.readDouble (x)) return kResultFalse;
		setParamNormalized (kReduction, d[0]); setParamNormalized (kMouse, d[1]); setParamNormalized (kKeys, d[2]); setParamNormalized (kRoom, d[3]);
		return kResultOk;
	}
};

BEGIN_FACTORY_DEF ("Stillvoice", "https://github.com/yxnkrisnotreal/Stillvoice", "")
	DEF_CLASS2 (INLINE_UID_FROM_FUID (ProcessorUID), PClassInfo::kManyInstances, kVstAudioEffectClass, "Stillvoice", Vst::kDistributable,
				PlugType::kFxRestoration, "0.1.0", kVstVersionString, OspProcessor::createInstance)
	DEF_CLASS2 (INLINE_UID_FROM_FUID (ControllerUID), PClassInfo::kManyInstances, kVstComponentControllerClass, "Stillvoice Controller", 0, "",
				"0.1.0", kVstVersionString, OspController::createInstance)
END_FACTORY
