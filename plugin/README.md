# Stillvoice as a VST3 plugin (experimental)

> Stillvoice was called OSP Noise Suppressor before. The plugin file and folder names below keep the old name so existing Equalizer APO setups keep working.

The same noise suppression as the app (Microsoft's NSNet2 48 kHz model on the GPU through Windows ML, the mouse and keyboard
click gate, and the room profile), packaged as a **VST3 effect**. The idea: a host that applies VST3 effects to your microphone
system-wide (for example a VST3-capable build of Equalizer APO) can then clean the mic for every app, **without a virtual
audio driver of our own**.

**Status: works inside Equalizer APO (VST3 community build 3.0.5) on Windows 11, on one PC and one microphone.** With the plugin
on the microphone, a quiet-room reading dropped from about -57.7 dBFS to about -86.5 dBFS (roughly 29 dB), repeatably, and went
back when the plugin line was removed from Equalizer APO's config. Speech level stayed about the same (-37.9 dBFS overall with the
plugin off, -36.9 dBFS with it on, different utterances). No audio-service crash was logged. Also verified with `build-test.bat`
(`test\host_test.cpp`, a small VST3 host): loading, parameters, 48 kHz and 44.1 kHz processing (worst block about 3.7 ms against a
10 ms period), state save and load, the learn flow, and the pass-through fallback when the model is missing.

**It runs on the GPU.** The VST3 community build of Equalizer APO does not run plugins inside Windows' audio service
(`audiodg.exe`): it starts a separate helper, `EqApoOutProcHost.exe`, in your own session, and that is where this plugin lives. A
diagnostic log from the plugin showed all three adapters visible there and the GPU model loading successfully, and Windows' GPU
counters for that helper showed 3D-engine work and about 89 MB of GPU memory on an **AMD Radeon** graphics card (peak about 11%
utilization). (An earlier version of this file wrongly guessed CPU, because the GPU counters had been read for `audiodg.exe`.) The
plugin still falls back to the CPU by design if the GPU cannot be used, for example on another host that does run it in a restricted
service.

**Not verified:** only that one community build of Equalizer APO was tried, with one microphone and one PC, and there has been no
voice-quality listening test.

## Build

You need Visual Studio 2022 (C++ x64) and the Windows SDK. The VST3 SDK (MIT licence) is cloned into `deps\`:

```bat
git clone --depth 1 https://github.com/steinbergmedia/vst3sdk.git        deps\vst3sdk
git clone --depth 1 https://github.com/steinbergmedia/vst3_public_sdk.git deps\vst3_public_sdk
git clone --depth 1 https://github.com/steinbergmedia/vst3_pluginterfaces.git deps\vst3_pluginterfaces
git clone --depth 1 https://github.com/steinbergmedia/vst3_base.git       deps\vst3_base
build-plugin.bat
build-test.bat
```

`build-plugin.bat` writes `build\OSP Noise Suppressor.vst3\Contents\x86_64-win\OSP Noise Suppressor.vst3`. No CMake is needed.

## Install (for a host that loads VST3)

1. Copy the whole `OSP Noise Suppressor.vst3` folder from `build\` to `C:\Program Files\Common Files\VST3\` (administrator).
2. Put `nsnet2-20ms-48k-baseline.onnx` (from Microsoft's DNS-Challenge repository; the plugin checks its SHA-256) **next to
   the `.vst3` file** or in `%ProgramData%\OSP Noise Suppressor\`. Windows' audio service can read both of those places, but not
   your user folder.
3. Add the plugin to your microphone in the host. Check the **Status** parameter if the host shows it.

For Equalizer APO (the VST3 community build, <https://sourceforge.net/projects/eqapo64-with-vst3-support/>, which is unsigned): run its Device Selector and tick **only** the microphone you want, then add this line to `C:\Program Files\EqualizerAPO\config\config.txt` (on its own line, with a newline before it):

```
VSTPlugin: Library "C:\Program Files\Common Files\VST3\OSP Noise Suppressor.vst3\Contents\x86_64-win\OSP Noise Suppressor.vst3"
```

Equalizer APO reloads the config by itself. Remove the line to turn the plugin off.

## Parameters

| Parameter | What it does |
|---|---|
| Noise reduction | Maximum cut, 6 to 60 dB (default 30) |
| Mute mouse clicks | On by default |
| Mute keyboard clicks | Off by default (can clip speech) |
| Use room profile | Subtracts the learned steady room noise |
| Learn my environment | Set to on, stay quiet 5 s, then type 8 s without talking. It switches the two settings above on by itself and returns to off |
| Status | Read-only: GPU, CPU or model not loaded |

The room profile and keyboard tuning are saved in the plugin state, so a host that stores plugin state keeps them.

## Known limits

- Mono processing (stereo input is averaged, the same clean signal goes to both outputs).
- 48 kHz is native. Other rates use a plain linear resampler (fine for 44.1 and 32 kHz, aliases when downsampling from 96 kHz or more).
- Reports about 23 ms of latency (model, one hop of buffering, and the click gate's 2 ms lookahead).
- No editor window: the host shows the parameters.
- The model is evaluated on the audio thread, about 2 ms per 10.7 ms of audio on the test PC. The first evaluation is done when the plugin loads, not in the audio path.
- The room profile is double-buffered and published with an atomic index, so saving or loading plugin state while audio runs is safe. The only lock is a short mutex taken when learning finishes (on the audio thread) and when state is saved or loaded.
- Equalizer APO's official release loads VST2 only; community forks add VST3. Whether any of them applies a VST3 effect to a **microphone** the way this needs is untested here.
