<div align="center">

<img src="assets/logo.png" width="120" alt="OSP Noise Suppressor logo">

# OSP Noise Suppressor

**Real-time AI noise suppression for your microphone, running on your GPU.**
Fans, AC hum and mouse or keyboard clicks, gone before they reach Discord, OBS or your call.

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
| 🏠 **Learn my environment** | A 13-second setup. It listens to your room being quiet to learn its steady noise (fan, AC, PC hum), and to you typing to tune the keyboard setting. The learned room profile is then subtracted from whatever the AI leaves behind. This tailors the result to one person's room; it does not retrain the neural network. |
| ⌨️ **Keyboard-click muting** | A more sensitive mode of the same gate for key thuds. It mutes about 30 ms per hit, so it is off by default. |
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

On the test machine the model takes about 2 ms per 10.7 ms of audio, so it keeps up easily, and the app sits at roughly 135 to 140 MB of RAM while running (most of that is Windows ML and the model).

## ✅ Requirements

- **Windows 10 (1809 or newer) or Windows 11, 64-bit.** Windows ML is built in, so there is nothing to install for the AI itself.
- **A DirectX 12 GPU.** Made for AMD Radeon cards, but DirectML works on other vendors too. Windows picks the high-performance GPU.
- **A virtual audio cable.** [VB-Cable](https://vb-audio.com/Cable/) is free and works well. Windows can't create a virtual mic without a signed driver, so this app does not ship one.
- About 40 MB of disk space and an internet connection for the first build (see below).

## 🚀 Quick start

### Option A: installer (easiest)

1. Download `OSP-Noise-Suppressor-Setup-v1.6.8.exe` from the [Releases page](https://github.com/yxnkrisnotreal/OSP-Noise-Suppressor/releases) and run it.
2. Leave **Also install VB-Cable** ticked (it is shown only if VB-Cable is not already installed) and click **Install**. The app installs for your user only (no administrator prompt) into `%LOCALAPPDATA%\Programs\OSP Noise Suppressor`, the two Microsoft models are downloaded and verified, and a Start menu shortcut is added.
3. If you ticked VB-Cable, the installer downloads VB-Audio's official pack from vb-audio.com, checks its SHA-256 and publisher, then opens **VB-Audio's own setup**. It asks for administrator rights, and you click **Install Driver** there. Restart Windows afterwards so the virtual microphone appears.
4. Open **OSP Noise Suppressor** from the Start menu and follow "Run it" below.

If the VB-Cable step fails or you cancel it, the app is still installed, and you can install VB-Cable yourself from [vb-audio.com/Cable](https://vb-audio.com/Cable/). VB-Cable is made by VB-Audio and is not part of this project; see [its licence](https://vb-audio.com/Services/licensing.htm).

To remove the app, use Settings, Apps, Installed apps, **OSP Noise Suppressor**, Uninstall. It deletes the files it installed, the shortcut and the registry entry (and the folder only if nothing else is in it), and leaves VB-Cable alone because other programs may use it. For scripted installs, run `Setup.exe /S` (silent; add `/VBCABLE` to include VB-Cable, though VB-Audio's own window still appears and needs a click) with an optional `/D=C:\some folder` as the last argument.

### Option A2: portable zip

1. Install VB-Cable (step 1 below).
2. Get `OSP-Noise-Suppressor-v1.6.8.zip` from the Releases page and unzip it anywhere.
3. Run `get-models.bat` once. It downloads Microsoft's two model files into the same folder.
4. Run `OSP-Noise-Suppressor.exe` and follow "Run it" below.

The installer and the exe are not code-signed, so Windows SmartScreen may warn you the first time. Click "More info", then "Run anyway", or build it yourself from source (Option B) if you would rather not trust a download.

### Option B: build from source

**1. Install VB-Cable.** Download it from [vb-audio.com/Cable](https://vb-audio.com/Cable/), unzip, run `VBCABLE_Setup_x64.exe` as administrator, and reboot.

**2. Get the code and build it (Option B).** You do not need Visual Studio or the .NET SDK. The build uses the C# compiler that comes with Windows.

```bat
git clone https://github.com/yxnkrisnotreal/OSP-Noise-Suppressor.git
cd OSP-Noise-Suppressor
build.bat
```

The first run downloads [NAudio](https://github.com/naudio/NAudio) from NuGet and Microsoft's two NSNet2 models from GitHub (about 35 MB), then compiles. The result is `build\app\OSP-Noise-Suppressor.exe`. Keep the other files in that folder next to it. Copy the whole `app` folder if you want to move it.

To build the installer yourself, run `installer\build-installer.bat` afterwards. It produces `build\OSP-Noise-Suppressor-Setup.exe`.

**3. Run it.**

1. Open `build\app\OSP-Noise-Suppressor.exe`.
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
| **Mute keyboard clicks** | Off by default. Turn it on while you type. It is more sensitive and mutes longer than the mouse setting, so it can clip your voice if you talk while typing. |
| **Bypass** | Sends the raw mic through, clicks and all, so you can compare. |
| **Use CPU instead of GPU** | Runs the model on the processor. Only needed if the GPU path fails. Set it before you click Start. |
| **Learn my environment** | Press **Start** first. Step 1: stay quiet for 5 seconds. Step 2: type and click like you normally do for 8 seconds, without talking. It then turns on **Use my room profile** and, if it heard at least 4 clear key presses, typed while you are not talking, **Mute keyboard clicks**. If step 2 hears too few key presses, only the keyboard setting is left unchanged. |
| **Use my room profile** | Greyed out until you have learned your environment. Turn it off to hear the difference. The profile lives in memory only, so it is gone when you close the app. |
| **Resources** | Shows CPU %, GPU % and RAM for this app. |

## 🔒 Privacy

Your audio stays on your PC. Specifically:

- **No network code at run time.** No telemetry, accounts, update checks or cloud processing. With the app running and processing audio, Windows showed zero TCP connections and zero UDP endpoints owned by it.
- **What "learn my environment" keeps:** a list of about 500 numbers (the room's average noise per frequency) and two keyboard settings, in memory only. No audio is stored, and nothing is written to disk.
- **Audio is not saved.** It is processed in memory and handed to the virtual cable. Nothing is recorded or logged to disk, and the app writes no settings or registry keys. The only file it can write is `selftest.txt`, and only when you run `--selftest`.
- **The only link it can open** is the VB-Cable download page, and only if you click the "No virtual cable found" message.
- **Internet is used only to get the ingredients, never while the app runs:** `build.bat`, `get-models.bat` and the installer download Microsoft's models (GitHub), once. The installer can also download VB-Audio's VB-Cable pack from vb-audio.com if you tick that box, checking its SHA-256 and publisher first.
- **Models are checked.** The app and both scripts verify each model file against a pinned SHA-256 and refuse a file that doesn't match. The hashes are those of the files the app was tested with, so they catch swaps and corruption, not a problem at the source itself.
- **Native DLLs load only from System32 and the app folder**, so a stray DLL in your current folder or `PATH` can't be picked up.

Things outside the app's control: Windows shows its microphone-in-use indicator, the GPU driver may keep a shader cache, and Windows' own diagnostic-data setting applies to Windows ML.

To make "no network" a hard guarantee, block the exe in the Windows firewall (run once in an administrator PowerShell, with your own path):

```powershell
New-NetFirewallRule -DisplayName "Block OSP Noise Suppressor" -Program "C:\path\to\OSP-Noise-Suppressor.exe" -Direction Outbound -Action Block
```

## 🧪 Self-test

```bat
build\app\OSP-Noise-Suppressor.exe --selftest
```

Add `cpu` to test the CPU path, or a model file name to test the other model (`--selftest gpu nsnet2-20ms-baseline.onnx`). Runs the whole pipeline on a synthetic signal (speech-like tone plus noise plus a click) with no audio devices, and writes `selftest.txt` next to the exe. On the test machine it reports about 30 dB of noise reduction, the click down by more than 60 dB, the voice unchanged, the model time per frame, and memory use.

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

## 🧪 Experimental: VST3 plugin

The `plugin\` folder holds the same noise suppression as a **VST3 effect**, so a host that applies VST3 plugins to your microphone system-wide can clean it for every app without a virtual audio driver. It was tried in the VST3 community build of Equalizer APO on one PC and one mic: background noise dropped about 29 dB and speech level stayed about the same. The plugin ran on the GPU there (Equalizer APO runs plugins in its own helper process, not in the Windows audio service). The app has a switch to turn the plugin on or off (Windows asks for permission each time) shows the plugin's input and output levels, and drives it: Start turns the plugin on, Stop turns it off, and the slider, click switches, room profile and Learn all control the plugin. The installer puts the plugin in the app folder, but you still need Equalizer APO's VST3 build for it to run. See [plugin/README.md](plugin/README.md) for the details and limits.

## ⚠️ Known limits

- Built and tried by one person on one PC. Other hardware, drivers and microphones are untested.
- Windows picks which GPU DirectML uses. On a PC with two GPUs, confirm in Task Manager that it is the one you want.
- It adds a short delay: about 20 ms from the model, plus the cable's own buffering.
- The output is mono, and only one input at a time is supported.
- "Learn my environment" tailors the settings to one room and one keyboard, but it is not neural-network training: the model itself is Microsoft's and is not retrained. The room profile suits steady noise (fans, hum); it does nothing for changing noise like voices or traffic. The click gates are rule-based detectors, not trained models. They were tested on synthetic clicks and thuds, not on a wide range of real keyboards and mice.
- The installer and exe are unsigned, so Windows SmartScreen may warn about them.

## 🙏 Credits

- **[NSNet2](https://github.com/microsoft/DNS-Challenge)**, the noise-suppression model, by Microsoft Research. Microsoft's repository licenses its code under MIT and its other content under CC BY 4.0. Because the model files' own terms are not spelled out, they are downloaded from Microsoft at build time or by `get-models.bat` and are not stored or redistributed here.
- **[NAudio](https://github.com/naudio/NAudio)** by Mark Heath (MIT licence) for audio capture and playback.
- **[VB-Cable](https://vb-audio.com/Cable/)** by VB-Audio, the virtual cable. Not included, and installed separately under its own terms.

This is an independent project. It is not affiliated with or endorsed by AMD. "AMD" and "Radeon" are trademarks of Advanced Micro Devices, Inc. The logo is original artwork.

## 📄 Licence

[MIT](LICENSE). Use it, change it, build on it.
