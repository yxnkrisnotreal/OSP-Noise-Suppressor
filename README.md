<div align="center">

<img src="assets/banner.gif" alt="Stillvoice: real-time AI noise suppression for your microphone. A noisy wave settles into a still line at the Stillvoice logo.">

# Stillvoice

**Real-time AI noise suppression for your microphone, running on your GPU.**
Fans, AC hum and mouse or keyboard clicks, gone before they reach Discord, OBS or your call.

[![Release](https://img.shields.io/github/v/release/yxnkrisnotreal/Stillvoice?color=4FD1C5&label=release)](https://github.com/yxnkrisnotreal/Stillvoice/releases/latest)
[![Downloads](https://img.shields.io/github/downloads/yxnkrisnotreal/Stillvoice/total?color=8D9097)](https://github.com/yxnkrisnotreal/Stillvoice/releases)
![Windows](https://img.shields.io/badge/Windows-10%20%2F%2011%20x64-0078D4?logo=windows&logoColor=white)
![GPU](https://img.shields.io/badge/GPU-NVIDIA%20%C2%B7%20AMD%20%C2%B7%20Intel-76B900)
![Model](https://img.shields.io/badge/AI-NSNet2%2048%20kHz-8D9097)
[![License](https://img.shields.io/badge/license-MIT-brightgreen)](LICENSE)

[**Download**](https://github.com/yxnkrisnotreal/Stillvoice/releases/latest) · [Quick start](#quick-start) · [Features](#features) · [FAQ](#faq) · [Build from source](#build-from-source)

<img src="docs/screenshot.png" width="640" alt="Screenshot of the app">

</div>

> Stillvoice was previously called OSP Noise Suppressor. Upgrading keeps your saved profiles, settings and themes, and the installer replaces the old install and shortcut.

> This app is 100% vibe coded. I made it for personal use and figured I would share the source code for anyone who wants to build upon it.

## Contents

- [What it does](#what-it-does)
- [Features](#features)
- [Requirements](#requirements)
- [Quick start](#quick-start)
- [Using the app](#using-the-app)
- [Tray icon](#tray-icon)
- [Updates](#updates)
- [Virtual camera](#virtual-camera-windows-11-from-source-for-now)
- [Learn my environment](#learn-my-environment)
- [FAQ](#faq)
- [Privacy](#privacy)
- [Experimental: VST3 plugin](#experimental-vst3-plugin)
- [Build from source](#build-from-source)
- [Project layout](#project-layout)
- [Known limits](#known-limits)
- [Credits](#credits) · [Licence](#licence)

## What it does

It sits between your microphone and the apps that listen to it. Your voice goes through a small neural network on the graphics card, the background noise is taken out, and the cleaned audio comes out of a virtual microphone that Discord, OBS, Zoom, games and so on can pick like any other mic.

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

## Features

| | |
|---|---|
| 🧠 **AI noise removal** | Microsoft's NSNet2 model (48 kHz, full-band voice) runs on the GPU through Windows ML / DirectML. Steady noise like fans and air conditioning is its specialty. |
| 🟢 **Any DirectX 12 GPU** | NVIDIA, AMD and Intel all work through DirectML. Developed and tested on an AMD Radeon card. |
| 🖱️ **Click muting** | A small rule-based gate catches short, sharp mouse clicks and mutes them for about 10 ms before the AI sees the audio. A more sensitive keyboard mode handles key thuds. |
| 🏠 **Learn my environment** | One 90-second session learns your room's steady noise and your keyboard. Every press adds to the saved profile, so you can train it on more distractions over time. |
| 🎚️ **Noise reduction slider** | Choose how hard it cuts, from 6 dB (gentle) to 60 dB (aggressive). |
| 🔁 **Bypass switch** | Hear the raw mic instantly to compare. |
| 🔔 **Tray icon with quick controls** | Start, stop and tweak the main switches without opening the window. Optional close to tray and start with Windows. |
| ⬆️ **In-app updates** | Checks GitHub Releases and installs a newer version for you, after you click Update. Checksum verified, no account or token. |
| 🖥️ **CPU fallback** | No suitable GPU? Switch the model to run on the CPU. |
| 📊 **Resources button** | Shows this app's CPU, GPU and RAM use. |
| 🔌 **VST3 plugin (experimental)** | The same suppression as a system-wide effect for Equalizer APO. |
| 🎨 **Themes** | Ships with Stillvoice (calm blue-slate and teal) and Classic. Edit the colors, save your own, or import themes other people share. |
| 🌑 **Dark, modern UI** | Plain Windows Forms drawn by hand, no web view and no heavy runtime. |

## Requirements

- **Windows 10 (1809 or newer) or Windows 11, 64-bit.** Windows ML is built in, so there is nothing to install for the AI itself.
- **A DirectX 12 GPU from NVIDIA, AMD or Intel.** DirectML runs on all three. Windows picks the high-performance GPU. It was developed and tested on an AMD card only, so other vendors are untested.
- **A virtual audio cable.** [VB-Cable](https://vb-audio.com/Cable/) is free and works well. Windows can't create a virtual mic without a signed driver, so this app does not ship one.
- About 40 MB of disk space and an internet connection for the first install or build.

## Quick start

### Option A: installer (easiest)

1. Download the latest `Stillvoice-Setup-v*.exe` from the [Releases page](https://github.com/yxnkrisnotreal/Stillvoice/releases/latest) and run it.
2. Leave **Also install VB-Cable** ticked (it is shown only if VB-Cable is not already installed) and click **Install**. The app installs for your user only (no administrator prompt) into `%LOCALAPPDATA%\Programs\Stillvoice`, the two Microsoft models are downloaded and verified, and a Start menu shortcut is added.
3. If you ticked VB-Cable, the installer downloads VB-Audio's official pack from vb-audio.com, checks its SHA-256 and publisher, then opens **VB-Audio's own setup**. It asks for administrator rights, and you click **Install Driver** there. Restart Windows afterwards so the virtual microphone appears.
4. Open **Stillvoice** from the Start menu and follow [Using the app](#using-the-app).

If the VB-Cable step fails or you cancel it, the app is still installed, and you can install VB-Cable yourself from [vb-audio.com/Cable](https://vb-audio.com/Cable/). VB-Cable is made by VB-Audio and is not part of this project; see [its licence](https://vb-audio.com/Services/licensing.htm).

To remove the app, use Settings, Apps, Installed apps, **Stillvoice**, Uninstall. It deletes the files it installed, the shortcut and its registry entries (and the folder only if nothing else is in it), and leaves VB-Cable alone because other programs may use it. For scripted installs, run `Setup.exe /S` (silent; add `/VBCABLE` to include VB-Cable, though VB-Audio's own window still appears and needs a click) with an optional `/D=C:\some folder` as the last argument.

### Option B: portable zip

1. Install [VB-Cable](https://vb-audio.com/Cable/) (unzip, run `VBCABLE_Setup_x64.exe` as administrator, reboot).
2. Get the latest `Stillvoice-v*.zip` from the Releases page and unzip it anywhere.
3. Run `get-models.bat` once. It downloads Microsoft's two model files into the same folder.
4. Run `Stillvoice.exe` and follow [Using the app](#using-the-app).

The installer and the exe are not code-signed, so Windows SmartScreen may warn you the first time. Click "More info", then "Run anyway", or [build it yourself](#build-from-source) if you would rather not trust a download.

## Using the app

1. **Microphone:** pick your real mic.
2. **Send cleaned audio to:** pick **CABLE Input**.
3. Click **Start**.
4. In Discord, OBS, Zoom and so on, choose **CABLE Output** as your microphone.

Click **Stop** when you are done. Leave the app running while you use the virtual mic, because the app is the thing doing the work (it can sit in the tray, see below).

| Control | What it does |
|---|---|
| **Microphone** | The real mic to clean up. Pick a physical mic, not a virtual one, or the audio will loop back into itself. |
| **Send cleaned audio to** | The virtual cable input. Other apps read the matching "CABLE Output". |
| **Noise reduction** | Maximum amount of cut. 30 dB is a good start. For loud fans or AC, try 40 to 60 dB. Lower it if your voice sounds thin or watery. |
| **Mute mouse clicks** | On by default. Turn it off if your voice sounds chopped, since hard "p", "t" and "k" sounds can look like clicks. |
| **Mute keyboard clicks** | Off until you learn your environment or turn it on. It is more sensitive and mutes longer than the mouse setting, so it can clip your voice. |
| **Bypass** | Sends the raw mic through, clicks and all, so you can compare. |
| **Use CPU instead of GPU** | Runs the model on the processor. Only needed if the GPU path fails. Set it before you click Start. |
| **Use my room profile** | Greyed out until you have learned your environment. Turn it off to hear the difference. |
| **Learn my environment** | See [Learn my environment](#learn-my-environment). |
| **Reset profile** | Deletes the saved room and voice profiles so the next Learn starts from nothing. |
| **Use the system plugin** | Runs the suppression inside Equalizer APO instead of the virtual cable. See [VST3 plugin](#experimental-vst3-plugin). |
| **Close to tray** | The close button hides the window and keeps the app running. Use **Exit** in the tray menu to quit. |
| **Start with Windows (in tray)** | Launches the app hidden in the tray at sign-in. It does not press Start for you. |
| **Resources** | Shows CPU %, GPU % and RAM for this app. |
| **Themes** | Opens the theme editor. See [Themes](#themes). |

## Themes

Press **Themes** in the header to switch between the built-in themes (**Stillvoice** and **Classic**), change any of the colors with the Windows color picker, and save the result under your own name. **Import** and **Export** let you share a theme as a small text file, and **Open folder** shows where they live: `%LOCALAPPDATA%\Stillvoice\themes`. <p align="center"><img src="docs/themes.png" width="300" alt="The Themes dialog"> &nbsp; <img src="docs/tray.png" width="220" alt="The tray menu"></p>

A theme file is just a name and some colors, so you can also write one by hand:

```text
name=My theme
bg=#0B1220
card=#111B2C
panel=#1A2740
line=#2A3A56
text=#E6EDF5
muted=#8FA3BA
accent=#4FD1C5
error=#FF8A80
```

Keys are not case-sensitive and the `#` is optional. Lines that are wrong or unknown are skipped, and a colour you leave out falls back to the Stillvoice value (`error` is worked out from the background if you leave it out).

## Tray icon

While the app is open its icon sits in the notification area near the clock. Left-click or right-click it for a menu: **Open window**, **Start / Stop**, **Mute mouse clicks**, **Mute keyboard clicks**, **Bypass**, **Use my room profile**, noise reduction **More / Less (±5 dB)**, and **Exit**. Double-click the icon to open the window. Windows decides where tray icons sit, so you may need to drag it out of the overflow arrow once.

## Updates

On start the app asks GitHub once whether a newer release exists (one anonymous request, GitHub sees your IP address and the app version, as with any web request, and nothing else is sent). If there is one, the button at the bottom right changes to **Update to vX.Y.Z**. Click it, confirm, and the app downloads that release's installer, checks its SHA-256 against the checksum GitHub lists for it, installs it quietly, and opens again. **Check for updates** does the same check on demand and says if you are already current, offline, or rate limited.

- Only `Stillvoice-Setup-vX.Y.Z.exe` from this repository's own release downloads is accepted. A file that does not match its checksum is deleted, not run.
- The checksum comes from GitHub itself, so it catches corruption and a swapped file, not a compromised repository. The installer is not code-signed.
- To turn the start-up check off, add the line `checkUpdates=0` to `settings.txt` in `%LOCALAPPDATA%\Stillvoice`. The button still works when you click it.
- The first version with this feature must be installed by hand once. After that, updates install themselves.
- Updates always install to the default folder (`%LOCALAPPDATA%\Programs\Stillvoice`). If you run the portable zip or installed to a custom folder, clicking Update installs a second copy there and leaves yours at the old version: update those by downloading the new release instead.

## Virtual camera (Windows 11, from source for now)

A second feature, separate from the microphone: **Virtual camera** (button at the bottom of the window) makes a webcam called **Stillvoice Camera**. It takes your real camera, cuts the person out on the GPU, and either puts a picture of your choice behind you (**Replace background**) or paints the background a solid key colour (**Remove background**). OBS, Teams, browsers and anything else that lists cameras can then use it.

```mermaid
flowchart LR
    A[Real camera] --> B["MODNet on the GPU<br/>(DirectML): who is the person"]
    B --> C["Blend on the GPU<br/>person + background"]
    C --> D[Shared memory]
    D --> E["StillvoiceCamera.dll<br/>(Windows Frame Server)"]
    E --> F[OBS / Teams / browser]
```

- **Windows 11 only** (build 22000 or newer): it uses Windows' own virtual camera support, no driver.
- **One-time install, administrator rights:** the window's **Install camera** button copies `StillvoiceCamera.dll` to `C:\Program Files\Stillvoice\Camera` and registers it (Windows asks once). **Remove camera** undoes it.
- **Turn on:** switch on *Stillvoice Camera* in the Virtual camera window. The camera exists while Stillvoice is running. The real camera and the GPU are only used while an app actually has Stillvoice Camera open.
- **In OBS:** Sources, **+**, **Video Capture Device**, pick **Stillvoice Camera** (1280x720). For **Remove background**, right-click the source, Filters, **+**, **Chroma Key**, set Key Color Type to Custom Color and pick the same colour as in Stillvoice (default `#00FF00`).
- **Camera input:** the dropdown in the Camera card lists your real cameras (never Stillvoice Camera itself, so it cannot film itself). The list is read again each time you open it. Your choice is saved; with none saved it is the first camera Windows lists. If the saved camera is unplugged, Stillvoice uses the first one, says so in the window, and goes back to yours when it is there again. Changing it while the picture is running restarts the picture on the new camera.
- **Preview:** the **Live preview** switch in the same window shows the camera's cut-out before you install or turn the camera on.
- **Frame rate:** 30 FPS by default, **60 FPS** as an option (Quality card). Stillvoice processes every picture the camera gives it (about 14 ms each on a GPU), and Stillvoice Camera offers both 30 and 60 to apps (in OBS: Resolution/FPS Type, Custom). The real rate is the physical camera's: many webcams top out at 30 and slow down in dim light, so more light is the fix for a low rate.
- **Profile (Quality card):** what Stillvoice has measured about your room and about you, to make the cut-out steadier. It is not training: no network is changed, "profile" means stored measurements. Turn the preview on first, so the camera is running.
  - **Learn room** starts the profile over with one sample of the empty room: step out of view, it starts after 3 seconds and takes about a second. Spots that still look like the empty room are then doubted, clear differences are kept.
  - **Add sample** adds another sample instead of replacing (up to 5; a sixth replaces the oldest). Use it for other light: daylight, lamp on, evening. For each picture the closest sample is used.
  - Each sample also stores how much every spot flickered while it was learned, so a restless spot (a screen, a lamp) needs a bigger change to count than a steady wall, instead of one threshold for the whole picture.
  - **Auto-update the room** (off by default): once nobody has been in view for about 4 seconds, the sample in use slowly follows the picture, so drifting daylight does not wear the profile out. Leave it off if you often sit very still while the model fails to see you (far away, back turned): you would slowly become part of the room.
  - **Learn my look:** sit as you usually do; it stores where you are in the picture and how big (three numbers, no picture of you). With it, the person kept is the one closest to that spot and size rather than simply the biggest, so a bigger person passing at the side is not taken for you.
  - **Forget** deletes this camera's profile, the file included.
  - The profile is **saved and loaded automatically, one per camera**: `%LOCALAPPDATA%\Stillvoice\camera-<16 hex digits>.profile` (the digits are a hash of the camera's device id, the id itself is not stored). **It contains a small (512x512) picture of your empty room per sample**, the flicker per spot, the time each sample was learned and the three look numbers. Nothing else, and it never leaves the PC. A file that is damaged or from another version is ignored.
  - It works best with a fixed camera. Move the camera and the room samples are wrong: press **Learn room** again.
- **Edges:** the model's cut-out is 512x512. Stillvoice fits it to the real 1280x720 picture on the GPU (a guided filter: where brightness separates you from the wall, the edge follows the picture, so thin hair stays thin; where it does not, the cut-out is used as it is). Between pictures the cut-out is smoothed only where the picture stood still, which calms flickering edges without a trail behind movement. On made-up test pictures (`--camtest` prints them): error on 3-pixel hair strands 0.048 to 0.005, flicker per picture 0.092 to 0.035, trail behind a moving edge 0.128 to 0. Real hair on a real camera was not measured.
- **Why a key colour and not transparency:** Windows virtual cameras carry only opaque video, so "remove" gives a flat colour for OBS to key out. For a transparent result use OBS's own chroma key as above.
- **Where the GPU is used:** the person cut-out (the MODNet model) and the blend with the background both run through Windows ML / DirectML, about 14 ms per 1280x720 picture on the test machine's AMD card (12 ms before the edge fitting was added). The CPU copies and scales the camera frame, compares it with the profile and keeps the closest person. If the GPU cannot be used, the window says "CPU (the GPU could not be used)" and runs (slowly, about 110 ms per picture on the test machine).
- **Limits:** output is 1280x720; the model sees the picture at 512x512, so hair the same brightness as the wall behind it stays soft; "the closest person" is the biggest one (or the one matching **Learn my look**), there is no depth or face recognition; the camera picker, the profile and the learn buttons were only checked with made-up pictures, not on a live camera; the installer and portable zip do not include the camera yet, build from source (`build.bat` needs Visual Studio's C++ tools for the DLL, the app itself builds without them). Not tested here with OBS on a registered camera, see the testing notes.
- Model: [MODNet](https://github.com/ZHKKKe/MODNet) portrait matting (Apache-2.0), ONNX export by [Xenova](https://huggingface.co/Xenova/modnet), which keeps fine hair; `build.bat` downloads it and checks its SHA-256. The camera DLL's structure follows Simon Mourier's MIT-licensed [VCamSample](https://github.com/smourier/VCamSample).

## Learn my environment

Press **Start** first, then **Learn my environment**.

- **One 90-second step (default).** Stay in your normal position and use the PC as you usually do: let the room be quiet, talk, type and click. It learns the room's steady noise, your voice, and your keyboard together. Type during pauses in your talking, because only key presses with no speech around them count.
- **Three short steps (switch the 90 s option off).** 5 seconds quiet (room), 6 seconds talking (voice), 8 seconds typing and clicking (keyboard).

The profile is kept on disk and every press adds to it, so you can run Learn again in other situations (a different fan speed, a window open) and it builds on what it already knows. **Reset profile** starts over. It then turns on **Use my room profile** and, if it heard at least 4 clear key presses typed while you were not talking, **Mute keyboard clicks**. With fewer clean presses the keyboard setting is left unchanged.

This tailors the result to one person's room; it does not retrain the neural network.

## FAQ

**Does it work on NVIDIA GPUs?**
It should. The app asks Windows ML / DirectML for the high-performance GPU, and DirectML runs on any DirectX 12 card from NVIDIA, AMD or Intel. It has only been tested on an AMD Radeon card, so please open an issue if you hit a problem on other hardware.

**Do I need a virtual cable?**
Yes, unless you use the Equalizer APO plugin. Windows can't create a virtual microphone without a signed driver, so the app writes to VB-Cable and other apps read from it.

**My voice cuts in and out.**
Turn off **Mute mouse clicks** and **Mute keyboard clicks**. Hard consonants can look like clicks to the gate. If it still cuts, lower the **Noise reduction** slider.

**It sounds thin or watery.** Lower the **Noise reduction** slider.

**Noise is still audible.** Raise the slider to 50 to 60 dB, then run **Learn my environment**.

**How do I know the GPU is really used?** Click **Resources** while running, or open Task Manager, Performance, GPU.

**I have two GPUs.** Windows picks which GPU DirectML uses. Confirm in Task Manager that it is the one you want.

**Echo or feedback.** The microphone is set to a cable or other virtual device. Pick the real mic.

**Red "No virtual cable found" message.** Install VB-Cable, reboot, restart the app. Click the message to open the download page.

**"Start failed".** Check that the mic and output devices still exist, and that no other app has them open in exclusive mode.

## Privacy

Your audio stays on your PC. Specifically:

- **Audio never touches the network.** No telemetry, accounts or cloud processing. The only run-time request is the update check described in [Updates](#updates): one anonymous GET to `api.github.com` when the app starts (switch off with `checkUpdates=0`) or when you click **Check for updates**. Before update checks were added, Windows showed zero TCP connections and zero UDP endpoints owned by the app while it processed audio.
- **Audio is not saved.** It is processed in memory and handed to the virtual cable. Nothing is recorded or logged.
- **What the app writes to disk:** in `%LOCALAPPDATA%\Stillvoice`, `room.profile` and `voice.profile` (about 500 numbers each: the room's average noise and the shape of your voice per frequency, no audio) and `settings.txt` (the close-to-tray, theme and update-check choices, and the virtual camera's: mode, background picture path, key colour, frame rate, chosen camera's device id and name, auto-update). If you use the virtual camera's **Learn**, also `camera-<hash>.profile` per camera, which holds a small picture of your empty room (see Virtual camera; **Forget** deletes it). If you tick **Start with Windows**, it adds one `Run` registry entry, and unticking or uninstalling removes it. `selftest.txt` is written next to the exe only when you run `--selftest`.
- **The only link it can open** is the VB-Cable download page, and only if you click the "No virtual cable found" message. Updates are fetched by the app itself, only after you click Update.
- **Internet is otherwise used only to get the ingredients:** `build.bat`, `get-models.bat` and the installer download Microsoft's models (GitHub), once. The installer can also download VB-Audio's VB-Cable pack from vb-audio.com if you tick that box, checking its SHA-256 and publisher first.
- **Models are checked.** The app and both scripts verify each model file against a pinned SHA-256 and refuse a file that doesn't match. The hashes are those of the files the app was tested with, so they catch swaps and corruption, not a problem at the source itself.
- **Native DLLs load only from System32 and the app folder**, so a stray DLL in your current folder or `PATH` can't be picked up.

Things outside the app's control: Windows shows its microphone-in-use indicator, the GPU driver may keep a shader cache, and Windows' own diagnostic-data setting applies to Windows ML.

To make "no network" a hard guarantee, block the exe in the Windows firewall (run once in an administrator PowerShell, with your own path):

```powershell
New-NetFirewallRule -DisplayName "Block Stillvoice" -Program "C:\path\to\Stillvoice.exe" -Direction Outbound -Action Block
```

## Experimental: VST3 plugin

The `plugin\` folder holds the same noise suppression as a **VST3 effect**, so a host that applies VST3 plugins to your microphone system-wide can clean it for every app without a virtual audio driver. It was tried in the VST3 community build of Equalizer APO on one PC and one mic: background noise dropped about 29 dB and speech level stayed about the same. The plugin ran on the GPU there (Equalizer APO runs plugins in its own helper process, not in the Windows audio service).

The app has a switch to turn the plugin on or off (Windows asks for permission each time), shows the plugin's input and output levels, and drives it: Start turns the plugin on, Stop turns it off, and the slider, click switches, room profile and Learn all control the plugin. The installer puts the plugin in the app folder, but you still need Equalizer APO's VST3 build for it to run. See [plugin/README.md](plugin/README.md) for the details and limits.

## Build from source

You do not need Visual Studio or the .NET SDK for the app. The build uses the C# compiler that comes with Windows.

```bat
git clone https://github.com/yxnkrisnotreal/Stillvoice.git
cd Stillvoice
build.bat
```

The first run downloads [NAudio](https://github.com/naudio/NAudio) from NuGet and Microsoft's two NSNet2 models from GitHub (about 35 MB), then compiles. The result is `build\app\Stillvoice.exe`. Keep the other files in that folder next to it. Copy the whole `app` folder if you want to move it.

| Want to build | Run |
|---|---|
| The installer | `installer\build-installer.bat` (after `build.bat`), gives `build\Stillvoice-Setup.exe` |
| The VST3 plugin | `plugin\build-plugin.bat` (needs Visual Studio 2022 C++ and the Windows SDK, see [plugin/README.md](plugin/README.md)) |
| The tests | `tests\run-tests.bat` builds, then runs the update-logic checks (mocked GitHub replies), the theme-parser check, a version-sync check, the virtual camera checks (`--camtest`: modes, backgrounds, camera choice, the profile and its file (round trip, damaged files), each learn feature, the GPU blend and model compared with a CPU reference, and an old-versus-new comparison on made-up pictures written to `camtest.txt`; it fails if Windows ML would silently use the CPU) and `camera\test-camera.bat` (the camera DLL read through a Media Foundation source reader) |
| The camera DLL | `camera\build-camera.bat` (Visual Studio C++ tools and the Windows SDK), gives `build\app\StillvoiceCamera.dll`; `build.bat` runs it when Visual Studio is found |
| The self-test | `build\app\Stillvoice.exe --selftest` |

The self-test runs the whole pipeline on a synthetic signal (speech-like tone plus noise plus a click) with no audio devices, and writes `selftest.txt` next to the exe. Add `cpu` to test the CPU path, or a model file name to test the other model (`--selftest gpu nsnet2-20ms-baseline.onnx`). On the test machine it reports about 30 dB of noise reduction, the click down by more than 60 dB, the voice unchanged, the model time per frame, and memory use.

## Project layout

```text
src/         the app (C#, WinForms): denoiser, click gate, UI, updater, virtual camera (Camera.cs, CameraUi.cs, CamTest.cs)
camera/      the Windows 11 virtual camera media source (C++, vcam.cpp) and its test
tests/       run-tests.bat
plugin/      the VST3 plugin (C++) and its host test
installer/   the single-file installer (C#)
assets/      logo, icon and the README banner
tools/       make-banner.py, which builds assets/banner.gif from the logo
docs/        screenshot
build.bat    builds the app with the compiler that ships with Windows
```

## Known limits

- Built and tried by one person on one PC (AMD GPU). Other hardware, drivers and microphones are untested.
- The virtual camera has only been tested without Frame Server (see Virtual camera); install and use inside OBS were not exercised.
- It adds a short delay: about 20 ms from the model, plus the cable's own buffering.
- The output is mono, and only one input at a time is supported.
- "Learn my environment" tailors the settings to one room and one keyboard, but it is not neural-network training: the model itself is Microsoft's and is not retrained. The room profile suits steady noise (fans, hum); it does nothing for changing noise like voices or traffic. The click gates are rule-based detectors, not trained models, and were tested on synthetic clicks and thuds, not on a wide range of real keyboards and mice. They can clip hard consonants.
- The installer and exe are unsigned, so Windows SmartScreen may warn about them.

## Credits

- **[NSNet2](https://github.com/microsoft/DNS-Challenge)**, the noise-suppression model, by Microsoft Research. Microsoft's repository licenses its code under MIT and its other content under CC BY 4.0. Because the model files' own terms are not spelled out, they are downloaded from Microsoft at build time or by `get-models.bat` and are not stored or redistributed here.
- **[NAudio](https://github.com/naudio/NAudio)** by Mark Heath (MIT licence) for audio capture and playback.
- **[VB-Cable](https://vb-audio.com/Cable/)** by VB-Audio, the virtual cable. Not included, and installed separately under its own terms.

This is an independent project. It is not affiliated with or endorsed by AMD, NVIDIA, Intel or Microsoft. "AMD", "Radeon", "NVIDIA" and "Intel" are trademarks of their owners. The logo is original artwork.

## Licence

[MIT](LICENSE). Use it, change it, build on it.
