<div align="center">

<img src="assets/logo.png" width="120" alt="AMD Noise Suppression App logo">

# AMD Noise Suppression App

**Real-time AI noise suppression for your microphone, running on your GPU.**
Fans, AC hum, keyboard clatter and mouse clicks, gone before they reach Discord, OBS or your call.

![Windows](https://img.shields.io/badge/Windows-10%20%2F%2011%20x64-0078D4?logo=windows&logoColor=white)
![DirectML](https://img.shields.io/badge/GPU-DirectML%20%2F%20Windows%20ML-ED1C24)
![Model](https://img.shields.io/badge/AI-NSNet2%2048%20kHz-8D9097)
![License](https://img.shields.io/badge/license-MIT-brightgreen)
![Build](https://img.shields.io/badge/build-no%20SDK%20needed-blue)

<img src="docs/screenshot.png" width="360" alt="Screenshot of the app">

</div>

> This app is 100% vibe coded. I made it for personal use and figured I would share the source code for anyone who wants to build upon it.

---

## ✨ What it does

It sits between your microphone and the apps that listen to it. Your voice goes through a small neural network on the graphics card, the background noise is taken out, and the cleaned audio comes out of a virtual microphone that Discord, OBS, Zoom, games and so on can pick like any other mic.

| | |
|---|---|
| 🧠 **AI noise removal** | Microsoft's NSNet2 model (48 kHz, full-band voice) runs on the GPU through Windows ML / DirectML. Steady noise like fans and air conditioning is its specialty. |
| 🖱️ **Mouse-click muting** | A small rule-based gate catches short, sharp clicks and mutes them for about 10 ms before the AI sees the audio. |
| 🎚️ **Noise reduction slider** | Choose how hard it cuts, from 6 dB (gentle) to 60 dB (aggressive). |
| 🔁 **Bypass switch** | Hear the raw mic instantly to compare. |
| 🖥️ **CPU fallback** | No suitable GPU? Switch the model to run on the CPU. |
| 📊 **Resources button** | Shows this app's CPU, GPU and RAM use. |
| 🌑 **Dark, modern UI** | Plain Windows Forms drawn by hand, no web view and no heavy runtime. |

## 🔌 How it works

```mermaid
flowchart LR
    A[🎤 Your microphone] --> B[Click gate]
    B --> C["NSNet2 on the GPU<br/>(DirectML)"]
    C --> D["CABLE Input<br/>(virtual cable)"]
    D --> E["CABLE Output<br/>= clean virtual mic"]
    E --> F[Discord / OBS / Zoom / games]
```

1. The mic is captured with WASAPI (NAudio) and converted to 48 kHz mono.
2. The click gate looks for sudden broadband spikes and ducks them.
3. Every 10.7 ms the model sees the last ~0.7 s of audio as a log-power spectrogram and predicts a gain for each frequency bin. Bins that are noise are turned down.
4. The cleaned audio is written to a virtual audio cable. Other apps record from the other end of the cable.

On the test machine the model takes about 2 ms per 10.7 ms of audio, so it keeps up easily.

## ✅ Requirements

- **Windows 10 (1809 or newer) or Windows 11, 64-bit.** Windows ML is built in, so there is nothing to install for the AI itself.
- **A DirectX 12 GPU.** Made for AMD Radeon cards, but DirectML works on other vendors too. Windows picks the high-performance GPU.
- **A virtual audio cable.** [VB-Cable](https://vb-audio.com/Cable/) is free and works well. Windows can't create a virtual mic without a signed driver, so this app does not ship one.
- About 40 MB of disk space and an internet connection for the first build (see below).

## 🚀 Quick start

### Option A: download the app (no building)

1. Install VB-Cable (step 1 below).
2. Get `NoiseSuppressor-v1.0.0.zip` from the [Releases page](https://github.com/yxnkrisnotreal/AMD-Noise-Suppression-App/releases) and unzip it anywhere.
3. Run `get-models.bat` once. It downloads Microsoft's two model files into the same folder.
4. Run `NoiseSuppressor.exe` and follow "Run it" below.

The exe is not code-signed, so Windows SmartScreen may warn you the first time. Click "More info", then "Run anyway", or build it yourself from source (Option B) if you would rather not trust a download.

### Option B: build from source

**1. Install VB-Cable.** Download it from [vb-audio.com/Cable](https://vb-audio.com/Cable/), unzip, run `VBCABLE_Setup_x64.exe` as administrator, and reboot.

**2. Get the code and build it (Option B).** You do not need Visual Studio or the .NET SDK. The build uses the C# compiler that comes with Windows.

```bat
git clone https://github.com/yxnkrisnotreal/AMD-Noise-Suppression-App.git
cd AMD-Noise-Suppression-App
build.bat
```

The first run downloads [NAudio](https://github.com/naudio/NAudio) from NuGet and Microsoft's two NSNet2 models from GitHub (about 35 MB), then compiles. The result is `build\app\NoiseSuppressor.exe`. Keep the other files in that folder next to it. Copy the whole `app` folder if you want to move it.

**3. Run it.**

1. Open `build\app\NoiseSuppressor.exe`.
2. **Microphone:** pick your real mic.
3. **Send cleaned audio to:** pick **CABLE Input**.
4. Click **Start**.
5. In Discord, OBS, Zoom and so on, choose **CABLE Output** as your microphone.

Click **Stop** when you are done. Leave the window open while you use the virtual mic, because the app is the thing doing the work.

## 🎛️ Controls

| Control | What it does |
|---|---|
| **Microphone** | The real mic to clean up. Pick a physical mic, not a virtual one, or the audio will loop back into itself. |
| **Send cleaned audio to** | The virtual cable input. Other apps read the matching "CABLE Output". |
| **Noise reduction** | Maximum amount of cut. 30 dB is a good start. For loud fans or AC, try 40 to 60 dB. Lower it if your voice sounds thin or watery. |
| **Mute mouse clicks** | On by default. Turn it off if your voice sounds chopped, since hard "p", "t" and "k" sounds can look like clicks. |
| **Bypass** | Sends the raw mic through, clicks and all, so you can compare. |
| **Use CPU instead of GPU** | Runs the model on the processor. Only needed if the GPU path fails. Set it before you click Start. |
| **Resources** | Shows CPU %, GPU % and RAM for this app. |

## 🧪 Self-test

```bat
build\app\NoiseSuppressor.exe --selftest
```

Runs the whole pipeline on a synthetic signal (speech-like tone plus noise plus a click) with no audio devices, and writes `selftest.txt` next to the exe. On the test machine it reports about 30 dB of noise reduction, the click down by more than 60 dB, the voice unchanged, and the model time per frame.

## 🛠️ Troubleshooting

| Problem | Fix |
|---|---|
| Red "No virtual cable found" message | Install VB-Cable, reboot, restart the app. Click the message to open the download page. |
| "Start failed" | Check that the mic and output devices still exist, and that no other app has them open in exclusive mode. |
| Echo or feedback | The microphone is set to a cable or other virtual device. Pick the real mic. |
| Voice sounds thin or watery | Lower the Noise reduction slider. |
| Noise is still audible | Raise the slider to 50 to 60 dB. |
| Want to know if the GPU is really used | Click **Resources** while running, or open Task Manager, Performance, GPU. |
| `build.bat` fails while downloading | Check your internet connection, delete the `build` folder and run it again. |

## ⚠️ Known limits

- Built and tried by one person on one PC. Other hardware, drivers and microphones are untested.
- Windows picks which GPU DirectML uses. On a PC with two GPUs, confirm in Task Manager that it is the one you want.
- It adds a short delay: about 20 ms from the model, plus the cable's own buffering.
- The output is mono, and only one input at a time is supported.
- The click gate is a rule-based detector with a fixed sensitivity, not a trained model.
- The release exe is unsigned, so Windows SmartScreen may warn about it. There is no installer.

## 🙏 Credits

- **[NSNet2](https://github.com/microsoft/DNS-Challenge)**, the noise-suppression model, by Microsoft Research. Microsoft's repository licenses its code under MIT and its other content under CC BY 4.0. Because the model files' own terms are not spelled out, they are downloaded from Microsoft at build time or by `get-models.bat` and are not stored or redistributed here.
- **[NAudio](https://github.com/naudio/NAudio)** by Mark Heath (MIT licence) for audio capture and playback.
- **[VB-Cable](https://vb-audio.com/Cable/)** by VB-Audio, the virtual cable. Not included, and installed separately under its own terms.

This is an independent project. It is not affiliated with or endorsed by AMD. "AMD" and "Radeon" are trademarks of Advanced Micro Devices, Inc. The logo is original artwork.

## 📄 Licence

[MIT](LICENSE). Use it, change it, build on it.
