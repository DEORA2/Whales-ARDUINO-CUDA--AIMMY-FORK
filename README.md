<p align="center">
  <img src="readme_assets/whales_logo.svg" width="96" alt="Whales logo">
</p>

<h1 align="center">Whales</h1>

<p align="center">
  AI aim assist for Windows, with <b>NVIDIA CUDA</b> detection and <b>Arduino / RP2350</b> hardware mouse output.<br>
  A fork of <a href="https://github.com/Babyhamsta/Aimmy">Aimmy 2.5.0</a>.
</p>

<p align="center">
  <a href="https://github.com/DEORA2/Whales-ARDUINO-CUDA--AIMMY-FORK/releases/latest"><b>Download the latest release</b></a>
</p>

![Whales home page](readme_assets/whales_home.png)

> [!NOTE]
> **Whales is a fork of [Aimmy](https://github.com/Babyhamsta/Aimmy)**, made by Babyhamsta, MarsQQ and Taylor. All the original work, ideas and credit belong to them and the Aimmy contributors (see [Credits](#credits)). This fork adds CUDA, hardware mouse devices, a new interface and reworked aiming. It is not made or supported by the Aimmy team, so please don't ask them for help with it.

## Current release: v2.10.1

**[v2.10.1: Audio radar, CUDA 13, every layer on the graphics card](https://github.com/DEORA2/Whales-ARDUINO-CUDA--AIMMY-FORK/releases/tag/v2.10.1)**, released 21 December 2026.

| Download | What it's for |
|---|---|
| `Whales-v2.10.1-Debug-x64.zip` (about 154 MB) | **New installs, CUDA build** (NVIDIA GTX 16 / RTX 20 series or newer, driver 580 or newer). The whole app, including ONNX Runtime and its CUDA provider. CUDA 13 and cuDNN 9 aren't in the zip, but Whales finds them or sets them up for you when it opens (see **Set up CUDA on start** under [Performance](#performance)). Extract all of it to a normal folder and run `WhaleCumOrganizer.exe`. |
| `Whales-v2.10.1-DirectML-Debug-x64.zip` (about 22 MB) | **New installs, DirectML build** (any DirectX 12 card: NVIDIA, AMD or Intel). The whole app with ONNX Runtime for DirectML; no CUDA or cuDNN to install (you still need the .NET 8 Desktop Runtime and the Visual C++ Redistributable from [Requirements](#requirements)). Extract all of it to a normal folder and run `WhaleCumOrganizer.exe`. |
| `Whales-v2.10.1-app-only-ort1.32.0.20261112.zip` (about 7 MB) | **Updates of the CUDA build.** Only Whales' own files. The built-in updater picks it, so you normally never download it by hand. |
| `Whales-v2.10.1-DirectML-app-only-ort1.23.20250926.7.zip` (about 7 MB) | **Updates of the DirectML build**, the same way. |

On v2.5.6 or later, Whales offers the update itself when it starts, or click **Check for Updates** in Settings → About. Your models and settings are kept. From v2.6.3 the update window asks which build to install; updaters before v2.6.3 install the CUDA build. **Performance → Switch build** changes the build any time.

> [!IMPORTANT]
> **CUDA build: set CUDA up once more.** v2.10.1 runs on CUDA 13, so the CUDA 12 files earlier versions used aren't used any more. When it starts, Whales offers to set CUDA 13 up (about 0.8 GB to download from NVIDIA, only what's missing; your NVIDIA driver must be 580 or newer). If you use TensorRT, set it up again too (**Performance → Set up TensorRT**), and the first load of each model builds its TensorRT engine again. Updating from v2.10.0 downloads the full zip once, because ONNX Runtime changed.

> [!NOTE]
> **Coming from v2.8.1 or older?** Sensitivity got a new scale in v2.9.0, so re-adjust yours: the [v2.9.0 release notes](https://github.com/DEORA2/Whales-ARDUINO-CUDA--AIMMY-FORK/releases/tag/v2.9.0) have a table that converts your old value.

**New in v2.10.1**

- **Audio radar** (the new [Radar](#radar) page). Whales listens to the sound your game plays (or an input device) and shows where sudden sounds come from, how far away they are and whether they're gunfire, footsteps or something else. Distance is measured against how loud nearby sounds are in your game, learned from the loudest ones, so quiet mixes work too. 5.1 and 7.1 outputs place sounds all around you; stereo gives left or right. Presets, six themes, an in-game radar over the game and a pop-out window, both left out of screen capture. It only hears the PC's sound: it reads nothing from the game.
- **CUDA 13 and ONNX Runtime 1.32** (CUDA build). Models exported with newer ONNX versions run fully on the graphics card: an opset 20 Apex model went from 7.52 ms per run (part CPU, no CUDA graphs) to 2.20 ms on an RTX 4080 Laptop GPU. **Set up CUDA** downloads about 0.8 GB instead of 1.4 GB, and TensorRT moves to 10.16.1 for CUDA 13. Cards: GTX 16, RTX 20, 30, 40 and 50 series; older cards are pointed to the DirectML build.
- **Models exported at ONNX opset 22 to 24 run on the graphics card** in both builds. Whales checks every layer and runs a copy stamped opset 21 when the model is the same there (see [Supported models](#supported-models)): MW4-WZ at opset 22 went from 175 ms to 2.8 ms per run on DirectML, and from 6.8 ms to 2.6 ms on CUDA, with CUDA graphs back on. DirectML can now load opset 24 models.
- **Capture on the GPU** (Performance, CUDA build, on by default). The screen picture stays in graphics memory: it's resized and converted on your NVIDIA card and handed straight to CUDA graphs or TensorRT, which now also runs from graphics memory. Whales' CPU use with TensorRT dropped from about 17% to 11–15%.
- **No more silent CPU fallback.** When CUDA or cuDNN is missing or can't start, the **Engine** chip turns amber with the reason and Whales opens the fix (set up CUDA, update the driver, or switch to the DirectML build). Models partly on the CPU show **CUDA · part CPU**, and the FPS chip no longer counts the live view.

**Recent releases**

| Version | Highlights |
|---|---|
| [v2.10.1](https://github.com/DEORA2/Whales-ARDUINO-CUDA--AIMMY-FORK/releases/tag/v2.10.1) | An **audio radar** that shows where gunfire and footsteps come from, **CUDA 13** with every common layer on the graphics card, **opset 22 to 24 models on the GPU**, and **capture on the GPU** |
| [v2.10.0](https://github.com/DEORA2/Whales-ARDUINO-CUDA--AIMMY-FORK/releases/tag/v2.10.0) | **Three columns** with every feature on the tab it belongs to, a **custom crosshair** the model never sees, and **game profiles** that load a config and model when you switch games |
| [v2.9.0](https://github.com/DEORA2/Whales-ARDUINO-CUDA--AIMMY-FORK/releases/tag/v2.9.0) | A **new Sensitivity scale** (0.70 locks on, 0.90 trails like a person; re-adjust yours), smoother on target, and **steadier tracking in long sessions** |
| [v2.8.1](https://github.com/DEORA2/Whales-ARDUINO-CUDA--AIMMY-FORK/releases/tag/v2.8.1) | **Pose and OBB models without metadata** load correctly: their keypoints and rotation angle are no longer read as classes |
| [v2.8.0](https://github.com/DEORA2/Whales-ARDUINO-CUDA--AIMMY-FORK/releases/tag/v2.8.0) | A **phone remote** with live status, aim assist, model and config pickers and Quick tune; **YOLO26** in every export mode; OBB models aim at the box around the rotated one |

Every release, with its full notes: [Releases](https://github.com/DEORA2/Whales-ARDUINO-CUDA--AIMMY-FORK/releases).

## Contents

- [Current release: v2.10.0](#current-release-v2100)
- [About Aimmy](#about-aimmy)
- [What this fork adds](#what-this-fork-adds)
- [How it works](#how-it-works)
- [Requirements](#requirements)
- [Install and first run](#install-and-first-run)
- [Every option explained](#every-option-explained)
  - [Header and sidebar](#header-and-sidebar)
  - [Home](#home)
  - [Aim](#aim)
  - [Movement paths](#movement-paths)
  - [Visuals](#visuals)
  - [Radar](#radar)
  - [Models](#models)
  - [Device](#device)
  - [Performance](#performance)
  - [Settings](#settings)
- [Supported models](#supported-models)
- [Phone remote](#phone-remote)
- [Files and folders](#files-and-folders)
- [Troubleshooting](#troubleshooting)
- [Building from source](#building-from-source)
- [Credits](#credits)
- [License](#license)

## About Aimmy

[Aimmy](https://github.com/Babyhamsta/Aimmy) is a free, AI-based aim alignment tool developed by **Babyhamsta, MarsQQ and Taylor**, made to help gamers who have difficulty aiming. It runs a YOLO object-detection model on your screen and moves the mouse toward detected players. It has no ads, no keys and no paid features.

Aimmy is **source-available, not open source**: it is licensed under PolyForm Noncommercial, which means it (and forks like this one) may never be sold or used commercially. See [SourceAvailable.md](SourceAvailable.md).

Aimmy's website is [aimmy.dev](https://aimmy.dev/) and its Discord is [discord.gg/aimmy](https://discord.gg/aimmy).

## What this fork adds

| Area | What's different from Aimmy 2.5.0 |
|---|---|
| **Detection engine** | Runs on **NVIDIA CUDA** through ONNX Runtime GPU, with **CUDA graphs** when the model supports them (about 40% faster per frame in testing). From v2.10.1 the CUDA build runs on ONNX Runtime 1.32 and CUDA 13, and with DirectX capture and CUDA graphs or TensorRT the screen picture can go to the model without leaving the graphics card (**Capture on the GPU**). From v2.6.3 every release also has a separate **DirectML build** for any DirectX 12 graphics card (NVIDIA, AMD or Intel), and the updater asks which build you want. Both fall back to the CPU if the GPU can't be used. |
| **Mouse output** | Moves the mouse through an **Arduino** (with a USB Host Shield) over a COM port, or an **RP2350** board as a USB HID device. Movement comes from real hardware, not Windows' software input. |
| **Interface** | A new sidebar layout: Home, Aim, Visuals, Radar, Models, Device, Performance and Settings pages with their cards in three columns, live status chips, a quick-tune panel and a **Show advanced** switch that hides settings most people never touch. |
| **Movement paths** | 18 paths for how the crosshair travels to a new target, each with a live preview on the Aim page. |
| **Aiming** | Reworked tracking: frame-rate independent speed, sub-pixel accuracy, a Sensitivity scale from a full lock-on to human-like trailing, and an ease on target that keeps the crosshair steady. |
| **Sticky aim** | Rewritten. It follows the same target between frames, holds on through brief detection drop-outs, and only switches when you move your crosshair onto another target. |
| **Models** | Image sizes from 160 to 1024 px, and support for every YOLO output format from YOLOv5 to YOLO26 (see [Supported models](#supported-models)). |
| **Phone remote** | Your phone's browser shows live status and switches aim assist, the model and configs, and moves the Quick tune sliders, over your home Wi-Fi (see [Phone remote](#phone-remote)). |
| **Audio radar** | From v2.10.1, the **Radar** page shows where sudden sounds in the game's audio come from, how far away they are and what they are (gunfire, footsteps or other sounds), on the page, in a pop-out window and over the game (see [Radar](#radar)). It only listens to the sound your PC plays, or a recording device: it reads nothing from the game. |
| **Memory** | Lower RAM use: memory-hungry options are turned off, and the libraries ship as normal DLLs instead of being packed into the exe. |

## How it works

```mermaid
flowchart LR
    A["Screen capture<br/>(DirectX or GDI+)"] --> B["YOLO model<br/>(ONNX Runtime, CUDA)"]
    B --> C["Pick a target<br/>(FOV, confidence, sticky aim)"]
    C --> D["Aim point<br/>(offsets, prediction)"]
    D --> E["Movement path<br/>and smoothing"]
    E --> F["Arduino or RP2350<br/>moves the mouse"]
```

While you hold your aim key, Whales captures a square around your crosshair, runs it through the model, picks a target inside your FOV, works out where on the target to aim, and sends a small mouse movement to your device. This repeats every frame, usually hundreds of times a second.

The **Radar** page works apart from this, and from the model. It listens to the sound Windows plays on your output device (WASAPI loopback), or to a recording device, on a background thread, picks out sudden sounds, and places each one by how loud it was in each channel: the direction from the stereo, 5.1 or 7.1 channels, the distance from how much quieter it was than the loudest recent sounds. The audio is never recorded or saved, and the radar reads nothing from the game.

## Requirements

- **Windows 10 or 11, 64-bit.**
- **[.NET 8 Desktop Runtime (x64)](https://dotnet.microsoft.com/en-us/download/dotnet/8.0)** and the **[Visual C++ Redistributable (x64)](https://aka.ms/vs/17/release/vc_redist.x64.exe)**.
- **A graphics card**, for the build you download (every release from v2.6.3 has both):
  - **CUDA build** (`Whales-vX-Debug-x64.zip`): an **NVIDIA GTX 16, RTX 20, 30, 40 or 50 series card** (compute capability 7.5, 8.x or 12.x), an **NVIDIA driver 580 or newer**, and the **CUDA 13** runtime and **cuDNN 9 for CUDA 13** on your `PATH`. From v2.10.1 the CUDA build runs on ONNX Runtime 1.32 and CUDA 13: CUDA 12 files, including the copy earlier versions set up in `%LOCALAPPDATA%\Whales\cuda12`, aren't used any more, so Whales sets up CUDA 13 once (about 0.8 GB to download). Whales checks for them when it opens: if they're installed but Windows can't find them, it adds them to your `PATH`; if they're missing, it offers to set them up for you (see **Set up CUDA on start** under [Performance](#performance)). Without them Whales still runs, but on the CPU, usually 10 to 40 times slower: the **Engine** chip turns amber and Whales offers the fix. Older NVIDIA cards (GTX 10 series, MX 150-350 and older) and the compute 9-11 data-centre cards (H100, B200) can't run the CUDA build at all, because ONNX Runtime's CUDA code doesn't include them: use the DirectML build, which Whales offers to switch to. In a PC with two NVIDIA cards, Whales uses the supported one unless you picked the other on the Performance page.
  - **DirectML build** (`Whales-vX-DirectML-Debug-x64.zip`): any **DirectX 12** graphics card, NVIDIA, AMD or Intel. No CUDA or cuDNN needed.
- **A mouse device** for aim assist to move your mouse:
  - **Arduino** (e.g. a Leonardo) with a **USB Host Shield**, controlled over its **COM port**. Make and upload the sketch with the built-in **sketch builder** (Device → **Make a sketch for your board**). No Arduino software yet? Whales sets up the Arduino IDE for you.
  - Or the same **Arduino Leonardo** with a **Raw HID** sketch from the sketch builder (what **Set it all up** ends with), which Whales controls without a COM port (pick **Arduino (Raw HID)** on the Device page).
  - Or an **RP2350** board with a USB-A port (such as the Waveshare RP2350-USB-A), with your mouse plugged into it. Whales can build and flash its firmware for you: pick **RP2350 (Raw HID)** as the Device type, then **Set up an RP2350 board**. Tested on the Waveshare RP2350-USB-A with a Razer Basilisk V4.

  Without a device, the detection and overlays still work, but the mouse won't move.

## Install and first run

1. Download one build from [Releases](https://github.com/DEORA2/Whales-ARDUINO-CUDA--AIMMY-FORK/releases/latest) (not the "Source code" zip): `Whales-vX.X.X-Debug-x64.zip` is the **CUDA build** for NVIDIA cards, `Whales-vX.X.X-DirectML-Debug-x64.zip` the **DirectML build** for any DirectX 12 card (NVIDIA, AMD or Intel).
2. Extract the **whole** zip to a normal folder. The DLLs and the `runtimes` folder must stay next to the exe.
3. Run `WhaleCumOrganizer.exe`.
4. Get going:
   1. **Load a model:** on the Models page, drag an `.onnx` file onto the library or download one, then click it.
   2. **Connect your mouse device:** on the Device page, or by clicking the port chip at the top right.
   3. **Turn on aim assist** with the switch, then hold your aim key (right mouse button by default).

**Delete** toggles aim assist: press it to turn aim assist off, and again to turn it back on.

From v2.5.6 on, Whales updates itself: it offers new releases when it starts, or when you click **Check for Updates** in Settings, and keeps your models and settings. Once you have v2.6.3 or later, the update window asks which build to install, **CUDA or DirectML**, with the one you have already picked, so you can switch builds when you update. From v2.6.4, **Performance → Switch build** changes the build any time. Updating from a version before v2.6.3 installs the CUDA build; switch afterwards, or extract the DirectML zip to a new folder and copy your `bin` folder (models and settings) into it. When updating by hand, copy your old `bin` folder next to the new exe to keep them.

## Every option explained

Each page shows its cards in three columns (two on a narrow window, one in the Simple layout). Options marked **(advanced)** only appear when **Show advanced** is switched on in the header.

### Header and sidebar

| Item | What it does |
|---|---|
| **Sidebar pages** | Switch between pages. **Ctrl+Tab** and **Ctrl+Shift+Tab** cycle through them. |
| **Whale logo** (top of the sidebar) | Shows what's going on at a glance: whether a model is loaded, whether your mouse board is connected, and when aim assist is on. |
| **Aim assist switch** (bottom of the sidebar) | The master switch, also shown on Home and Aim. Below it you see the model status, your aim key and your aim assist toggle key. |
| **Show advanced** | Shows or hides the advanced settings on every page. |
| **FPS** | How many new screen frames the model checked in the last second. The model only runs when the screen has changed, so this can't go above your monitor's refresh rate (or your game's frame rate, if that's lower). It reads 0 while you aren't aiming, and **–** while only Home's live view runs (the live view checks about 15 frames a second on purpose, so that isn't your detection speed). |
| **Engine** | What is running the model: **CUDA** (CUDA build), **DirectML** (DirectML build) or **CPU**. It turns amber when the model runs on the CPU (hover for why; the first time in a session Whales opens the fix: set up CUDA, update the driver, or switch to the DirectML build) or shows **CUDA · part CPU** when some of the model's layers can't run on CUDA and run on the CPU every frame (slower than the model's size suggests; hover for why and what helps). When a model loads, a notice also says whether CUDA graphs (the fastest mode) are in use. Click it to check the CUDA setup; while a CUDA setup runs in the background it shows how far it is. In the DirectML build, a click shows which build you have and which graphics card the model runs on, with a **Switch to CUDA** button. |
| **Update ready** | Shown when an update was downloaded with **Update later**. It installs when you close Whales; click it to restart and install it now, or to remove it. |
| **Port chip** | Shows whether your mouse device is connected. With **Arduino** (COM port), click it to pick a port and connect or disconnect. With **Arduino (Raw HID)**, **RP2350** or **RP2350 (Raw HID)**, it shows that board's status (**Raw HID**, **RP2350** or **RP2350 Raw HID**) and clicking it opens the Device page. |

### Home

| Item | What it does |
|---|---|
| **Aim assist** | Big on/off switch, with a line telling you what is still missing (e.g. no model loaded). |
| **Detection speed / Engine / Mouse device** | Live status: frames per second, what's running the model, and whether your device is connected. |
| **Live view** | What the model sees: the square around your crosshair, live, with a box and confidence label on everything it detects. The target it would aim at is highlighted in your theme colour, overlapping boxes are merged, and the FOV is outlined when it is smaller than the view. While Home is open and Whales is the focused window, the model keeps running about 15 times a second so the view stays live, but only to show what it sees: it never aims, clicks or saves training images unless you are actually aiming. **Pause** stops it, and it stops by itself when you leave Home, switch to another window (e.g. your game) or minimise Whales. If the Whales window covers the middle of your screen, the model sees the preview too. |
| **Current setup** | The config and model that are loaded. **Save config** saves your settings, **Config codes** makes or uses a config share code (see [Models](#models)), **Change model or config** opens the Models page. |
| **Quick tune** | Sensitivity, FOV size and minimum confidence. These are the same settings as on the other pages, placed here because they're changed the most. |

### Aim

![Aim page](readme_assets/whales_aim.png)

**Activation**

| Option | What it does |
|---|---|
| **Aim assist** | Master switch. Needs a model loaded first. |
| **Always track** | Aims all the time, without holding the aim key. |
| **Aim key** | Hold this to aim. Click it, then press any key or mouse button to change it. Default: right mouse button. |
| **Second aim key** | A second key that also aims. |
| **Aim assist toggle** | Turns aim assist on or off each time you press it. Default: Delete. With **Show on screen** on (Settings → Hotkey notices), a small label at the top of the screen says ON or OFF. |

**Search area**

| Option | What it does |
|---|---|
| **FOV size** | The size of the area searched for targets, in pixels (up to the model's image size). Smaller is more precise and ignores targets far from your crosshair; larger covers more of the screen. |
| **Dynamic FOV** | Uses a different FOV size while you hold a key, e.g. when scoped in. |
| **Dynamic FOV key** | Shown when Dynamic FOV is on. Hold it to switch to the dynamic size. |
| **Dynamic FOV size** | The FOV size used while the dynamic FOV key is held. |

**Movement**

| Option | What it does |
|---|---|
| **Sensitivity** | How quickly the crosshair moves onto the target. **Lower is faster.** Around **0.70** it locks on and stays on the target; from about **0.90** it trails behind a moving target like a person; above 0.95 it gets very slow. Where it locks on also depends on your in-game sensitivity. Values of 0.5 or lower usually swing past targets; 0.98 or higher barely move. The scale changed in v2.9.0, so a value from an older version needs re-adjusting. |
| **Smoothing** | Averages each movement with the previous one, so tracking looks steadier. |
| **Smoothing amount** | Shown when Smoothing is on. Lower is smoother but slower to react. |
| **Jitter** (advanced) | Adds random movement of up to this many pixels each frame, so aim looks less robotic. 0 turns it off. |
| **Movement path** | The route the crosshair takes to a new target. Once it reaches the target, every path tracks it the same way. The preview underneath plays the chosen path. See [Movement paths](#movement-paths). |

**Targeting**

| Option | What it does |
|---|---|
| **Pick target** | Which target gets aimed at when several are detected: **Closest to Center Screen** or **Closest to Mouse**. |
| **Aim at** | The point on the target's box to aim at: **Center**, **Top** (head area) or **Bottom**. |
| **Stick to target** | Stays locked on one target until it's gone, even if another one is closer. It keeps hold of the target through short detection drop-outs (blur, partly hidden), and briefly pauses the aim instead of guessing. |
| **Switch radius** | Shown when Stick to target is on. Switches to another target only when you put your crosshair within this many pixels of it. **0 means never switch** while your current target is visible. |
| **Third-person games** (advanced) | Adjusts the detection area for third-person cameras, so your own character isn't targeted. |
| **Vertical offset in %** (advanced) | Uses a percentage of the box height for the vertical offset, instead of pixels. |
| **Vertical offset** (advanced) | Moves the aim point up (negative) or down (positive), in pixels (-150 to 150) or as a % of the box height. |
| **Horizontal offset in %** (advanced) | Uses a percentage of the box width for the horizontal offset, instead of pixels. |
| **Horizontal offset** (advanced) | Moves the aim point left (negative) or right (positive), in pixels or as a % of the box width. |
| **Exclusion zones** | Ignores targets in parts of the screen, like the minimap, kill feed or your own weapon. **Edit exclusion zones** lets you draw them right on your screen; Whales hides while you do. |

**Prediction**

| Option | What it does |
|---|---|
| **Prediction** | Aims where a moving target is going instead of where it is now. |
| **Method** | **Kalman Filter**, **Shall0e's Prediction** or **wisethef0x's EMA Prediction**. Try each to see which tracks best in your game. |
| **Lead time** (Kalman / wisethef0x) | How far ahead to aim, in seconds (0.02 to 0.30). Too high overshoots. |
| **Lead** (Shall0e) | How many frames ahead to aim (1 to 10). Too high overshoots. |

**Auto trigger**

| Option | What it does |
|---|---|
| **Auto trigger** | Clicks for you while you hold the aim key and a target is detected. |
| **Only when on target** | Only fires when your crosshair is inside the target's box. |
| **Spray mode** | Holds the mouse button down instead of clicking, for automatic weapons. |
| **Delay** | How long to wait after a target appears before firing, in seconds. |

### Movement paths

How the crosshair travels to a newly picked target. After it arrives, all paths track the target the same way.

| Path | Movement |
|---|---|
| **Classic** | The original behaviour: each frame covers the same share of the remaining distance. Fast start, slow finish, straight line. |
| **Linear** | Straight line at a constant speed. |
| **Cubic Bezier** | One smooth arc that bows out to the side and curves in. |
| **Catmull-Rom** | A smooth S-curve that bends one way, then the other. |
| **Sine Wave** | Waves side to side twice on the way in. |
| **Zigzag** | Sharp side-to-side zigzags on the way in. |
| **Perlin Noise** | A natural, slightly wandering line, like an unsteady hand. |
| **Spiral** | Swings past and spirals in around the target. |
| **Ease In-Out** | Straight line that starts gently, speeds up, then slows into the target. |
| **Smooth Step** | Three smooth steps with small pauses: a big jump, a correction, then a final nudge. |
| **Exponential** | Straight line that starts very slowly and accelerates into the target. |
| **Overshoot** | Flies a little past the target, then pulls back onto it. |
| **Elastic** | Springs past the target and wobbles back and forth before settling. |
| **Bounce** | Hits the target, bounces back off it a few times, then settles. |
| **Reaction Delay** | Waits a moment like a human reacting, then moves quickly. |
| **Horizontal First** | Moves sideways first, then up or down (an L-shape). |
| **Adaptive** | Quick and straight for short moves, slower with a gentle curve for long ones. |
| **Human** | A fast, slightly curved flick that lands just short, then a slow correction. The curve changes each time. |
| **Custom** | Your own curve: drag the two handles in the curve editor that appears to shape the route. **Bow** curves it to the side (below 0 the other way), and **Random side** bows left or right at random on each new target, so the route doesn't repeat. |

Every path's speed follows your **Sensitivity** alone: Whales never speeds up or slows down by itself. If the aim swings past targets, raise Sensitivity.

### Visuals

![Visuals page](readme_assets/whales_visuals.png)

**FOV ring**

The search area drawn on your screen. Its size is set on the Aim page (**Search area**).

| Option | What it does |
|---|---|
| **Show FOV** | Draws the search area around your crosshair on screen. |
| **Reactive FOV ring** | Changes the FOV ring's colour while tracking and on target, with a short pulse when it locks on. |
| **Shape** | **Circle** or **Rectangle**. |
| **Colour** | Colour of the FOV outline. |

**Crosshair**

Your own crosshair, drawn over the game in the exact middle of the display the model watches. It's a small window that never takes focus and lets clicks through, and it's always left out of screen capture: the model never sees it in the middle of its picture, and recordings and streams don't show it either. Like every overlay it shows over borderless and windowed games, not exclusive fullscreen.

| Option | What it does |
|---|---|
| **Show crosshair** | Turns it on or off. Off by default. |
| **Style** | **Cross**, **Cross and dot**, **Dot**, **Circle** or **Circle and dot**. |
| **Colour** | The crosshair's colour. |
| **Size** | How long each arm is, the dot's width, or the circle's radius (1 to 40 px). |
| **Thickness** | Line thickness (1 to 10 px). Not used by the **Dot** style. |
| **Gap** | Cross styles only: the space between the centre and each arm (0 to 30 px). |
| **Outline** | A dark edge that keeps it visible on bright scenes (0 to 3 px). |
| **Opacity** | 10 to 100%. |
| **Hide while aiming** | On by default. Hides it while you hold the aim key or the second aim key, so it doesn't cover your sights. |

The style, size, thickness, gap, outline and opacity are part of configs, so a config (or a game profile) can bring its own crosshair. The preview on this page shows it while it's on.

**Target overlay**

| Option | What it does |
|---|---|
| **Box around targets** | Draws a box on every detected target. |
| **Confidence label** | Shows how sure the model is about each target (0 to 100%). |
| **Tracer lines** | Draws a line from the edge of the screen to each target. |
| **Tracer start** | Where tracer lines start: **Top**, **Middle** or **Bottom** of the screen. |
| **Box colour** | Colour of the boxes and labels. |
| **Label size** | Font size of the confidence label. |
| **Corner radius / Border thickness / Opacity** | How the boxes look. |

**Recordings and streams**

| Option | What it does |
|---|---|
| **Hide from recordings** | Hides this window and the overlays from screen recordings and streams. |

The **Preview** card shows your FOV, crosshair, boxes and tracers at real proportions and updates as you change them.

### Radar

From v2.10.1. The Radar page shows where sudden sounds in the game's audio come from, how far away they are, and what they most likely were: **gunfire**, **footsteps** or **other sounds** (doors, reloads, impacts). Steady sound and music are ignored. It only hears the sound your PC plays, or a recording device you pick: it reads nothing from the game, and the audio is never recorded or saved. The radar card spans two columns, with **Radar settings** beside it.

**Radar**

You're in the middle, facing up (**FRONT**). Each sound shows as a blip in the direction it came from, and the closer it is to the middle, the louder it was compared with the loudest recent sounds. Gunfire, footsteps and other sounds each have their own colour, shown under the radar. A new blip pings once and then fades; more sounds of the same kind from about the same place soon after move that blip instead of adding new ones. With a stereo source the back half is shaded (**BEHIND UNKNOWN (STEREO)**), because only left and right can be told.

| Item | What it does |
|---|---|
| **Status** | The pill and line above the radar: **OFF** (not listening), **STARTING** (looking for or opening the device), **LIVE**, **QUIET** (nothing above the noise floor for 4 seconds), **NO DEVICE** (the chosen device isn't connected, or there's no device of that kind), **NO DIRECTION** (the device gives one channel, or channels without a known speaker layout, so no direction can be told) or **ERROR** (the device stopped or couldn't start; the line says why). While it listens, the line names the device and its format, such as `Speakers · 48 kHz · 7.1`, and says so when only left and right can be told. |
| **Start** / **Stop** | Starts or stops listening, the same as **Listen** under Radar settings. |
| **Pop-out** | Opens or closes the radar in its own window (see **Overlay** below). It starts listening if it's off. |
| **In-game** | Turns the in-game radar on or off, the same as **In-game radar** under Overlay. Switching it on starts listening if it's off. |
| **Recent sounds** | The last 6 sounds: what it was (**Gunfire**, **Footstep** or **Sound**), where it came from (such as `front-right (+40°)`, or `left (30°)` in stereo), how far (**close**, **mid** or **far**) and how long ago, with how many of each kind it has shown since Whales opened. |

**Radar settings: Audio**

The **Radar settings** card has three tabs: **Audio**, **Style** and **Overlay**. The Audio tab picks what the radar listens to and what counts as a sound.

| Option | What it does |
|---|---|
| **Listen** | Turns the radar on. Off by default. If it was on when you closed Whales, it listens again when Whales opens. |
| **Listen to** | **Game sound** (default): what you hear, from an output device. **Input device**: a recording device, such as a capture card's audio, line-in or a virtual cable. |
| **Device** | Where that sound plays or comes in: use the output your game plays to. With **Game sound**, **Windows default** (with the current default's name in brackets) follows Windows' default output and switches when it changes, for example when you plug in a headset. A device you picked that's unplugged stays in the list as "(not found)" and is used again once it's back. |
| **Channels** | **Auto detect** (default) uses the device's own layout. **Stereo** gives left or right only: front and back can't be told apart. **5.1 surround** and **7.1 surround** (Windows' speaker setup, or a virtual surround output like Sonar's) place sounds all around you. Pick a layout when a driver doesn't report its own; it only applies when the device has that many channels. |
| **Refresh devices** | Looks for audio devices again, after you plug one in or change Windows' sound settings. |
| **Input level** | A meter from -90 to 0 dB of the sound the radar judges (only the **Low cut** to **High cut** range, added up over the speakers): the bar is the level, the white tick the loudest moment, the amber mark the **Noise floor** and the green mark the **Close** level, with a green band below it, as wide as **Distance range**, where sounds go from close to far. The readout gives **Level**, **Peak**, **Close** and **Floor** in dB. The close level is the loudness of the loudest recent sounds (your own gunfire, a fight next to you): each louder sound pulls it halfway up, it sinks back slowly while things are quieter, and it never goes below **Noise floor** plus **Distance range**. Whales remembers it for the device it last listened to, so distances are right from the next start. |
| **Presets** | Ready-made Audio settings for common situations (see the table below). A preset sets **Noise floor**, **Sensitivity**, **Gunfire threshold**, **Repeat suppression**, **Low cut** and **High cut**; **Distance range** stays as it is. The preset your settings match is highlighted, and none is once you move one of those sliders. |
| **Noise floor** | -90 to -20 dB, default -75. Sounds whose peak stays below this are ignored. It's the amber mark on the meter, on the same scale: put it just above the level while the game is quiet. Games mix quietly: Apex's own gunfire measures about -50 here. |
| **Distance range** | 10 to 50 dB, default 28. How much quieter than the loudest recent sounds a sound is when it shows as far. The loudest level (the green mark) follows the game's volume by itself. Raise this if too much shows as far. |
| **Gunfire threshold** | 0.30 to 1.00, default 0.50. How sure the radar must be that a sound is a shot (loud, bright, ringing on, with a hard start) to show it as gunfire. Lower marks more sounds as gunfire. A sound that isn't gunfire is a footstep when it's short and not among the loudest, otherwise an other sound. |
| **Repeat suppression** | 0 to 1000 ms, default 300. After a sound, others from the same direction are skipped this long: echoes, and one blip per burst of fire. |
| **Sensitivity** (advanced) | 3 to 15 dB, default 6. How much louder than the moment before a sound must be to count. Lower finds quieter steps, and more noise. |
| **Low cut** (advanced) | 20 to 1000 Hz, default 150. Ignores everything below this: rumble, explosions' boom and music bass. |
| **High cut** (advanced) | 2000 to 16000 Hz, default 6000. Ignores everything above this: hiss and very bright effects. |
| **Ignore centred sounds** | On by default. Stereo only: sounds equally loud on both sides (your own steps and shots, voice chat) aren't placed. With 5.1 or 7.1, sounds spread evenly over every speaker are left out anyway, so a sound straight ahead still shows. |
| **Show gunfire / Show footsteps / Show other sounds** | All on by default. Which kinds of sound go on the radar and in **Recent sounds**. |

| Preset | For | Noise floor | Sensitivity | Gunfire threshold | Repeat suppression | Low cut | High cut |
|---|---|---|---|---|---|---|---|
| **Balanced** | Steps and gunfire, the defaults | -75 dB | 6 dB | 0.50 | 300 ms | 150 Hz | 6000 Hz |
| **Footsteps** | Quiet, short sounds in the step range; gunfire still shows | -80 dB | 5 dB | 0.60 | 250 ms | 120 Hz | 4000 Hz |
| **Gunfire** | Clear shots only, ignores most movement | -70 dB | 8 dB | 0.45 | 400 ms | 300 Hz | 9000 Hz |
| **Everything** | Every sudden sound, wide frequency range | -85 dB | 4 dB | 0.55 | 180 ms | 60 Hz | 12000 Hz |
| **Loud game** | Games (or volume settings) with loud, busy mixes | -60 dB | 9 dB | 0.55 | 350 ms | 200 Hz | 7000 Hz |

**Radar settings: Style**

| Option | What it does |
|---|---|
| **Theme** | The radar's colours. **Whales** (default) follows your theme colour; **Sonar**, **Amber**, **Ice**, **Crimson** and **Mono** are fixed looks. Each has its own colours for gunfire, footsteps and other sounds. |
| **Sweep** | On by default. A turning scan line, one turn every 3 seconds. Sounds show the moment they're heard either way. |
| **Labels** | On by default. **SHOT**, **STEP** or **SOUND** over each blip, with ×N for repeats from the same place. The in-game radar never shows them. |
| **Trails** | On by default. Small fading dots where a moving sound was a moment ago. |
| **Rings** | 2 to 6, default 4. The distance rings on the disc. |
| **Blip size** | 50 to 200%, default 100%. |
| **Fade time** | 0.5 to 8 s, default 2.5. How long a sound stays on the radar. |
| **Background** | 0 to 100%, default 85%. How solid the radar's disc is. Lower lets the game show through the in-game radar. |

**Radar settings: Overlay**

The in-game radar and the pop-out window are always left out of screen capture, like the crosshair: the model never sees them, and recordings and streams don't show them either.

| Option | What it does |
|---|---|
| **In-game radar** | Off by default. The radar drawn over the game, on the display the model watches. Like every overlay it shows over borderless and windowed games, not exclusive fullscreen. Clicks go through it and it never takes focus; if a game pushes itself on top, Whales puts the radar back within 2 seconds. It's drawn plainer than the page's radar: no blip labels, no tick marks and no status text, only **FRONT**. Switching it on starts listening too. |
| **Position** | **Top left**, **Top right** (default), **Bottom left**, **Bottom right**, **Top middle** or **Bottom middle** of that display. |
| **Size** | 120 to 700 px, default 260, in screen pixels. It's never bigger than the display. |
| **Distance from the side** | 0 to 800 px, default 24. From the left or right edge; the middle positions don't use it. |
| **Distance from the top or bottom** | 0 to 800 px, default 24. |
| **Opacity** | 10 to 100%, default 90%. |
| **Pop-out window** | Opens or closes the radar in its own window, for a second monitor (the same as **Pop-out** above the radar). Drag it by its top and resize it from its corner; its title bar shows the status. It has no taskbar button, and while Whales runs it opens where you left it. |
| **Pop-out stays on top** | On by default. Keeps the pop-out window above other windows. |

The Audio and Style sliders, **Theme**, and the in-game radar's position, size, distances and opacity are part of configs (on/off switches aren't, as with every config). **Listen to**, **Device** and **Channels** stay on this PC in `%LOCALAPPDATA%\Whales\radar.json`, with the close level learnt on the device it last listened to, so loading a config or a game profile never changes your audio device.

**Setting it up for a game**

1. Under **Listen to**, keep **Game sound**, and pick the **Device** your game plays to (or **Windows default**, if the game plays to that).
2. For front and back, that output must give 5.1 or 7.1: set it to surround in Windows' speaker setup, or use a virtual surround output (such as Sonar's). With a stereo output the radar only tells left from right, and shades the back half. The line above the radar shows what it gets, such as `Speakers · 48 kHz · 7.1`.
3. Press **Start**, then press the preset that suits the game (**Balanced** to begin with).
4. Fire a few shots, or stand next to a fight, so the **Close** level (the green mark on the meter) settles at the loudest sounds. Until it has heard a few loud sounds, sounds can show closer than they are. Whales remembers it for that device, so next time distances are right from the start.
5. While the game is quiet, the bar should stay left of the amber **Noise floor** mark: if quiet background sounds still show, raise **Noise floor** to just above the bar. If too much shows as far, raise **Distance range**.
6. Switch on **In-game** to see it over the game, or open **Pop-out** for a second monitor.

### Models

![Models page](readme_assets/whales_models.png)

**Library**

| Tab | What it does |
|---|---|
| **Models** | Your `.onnx` models. Click one to load it. Drag `.onnx` files onto the list to add them. |
| **Configs** | Your saved `.cfg` setting files. Click one to load it. |
| **Get models / Get configs** | Models and configs from the Aimmy repository, ready to download (called Downloadable Models / Configs up to v2.6.6, and Aimmy Models / Configs up to v2.9.0). Downloads come only from GitHub and are checked against GitHub's size, and a downloaded config can't change your mouse device, board, port, capture method or display. |

**Detection**

| Option | What it does |
|---|---|
| **Minimum confidence** | How sure the model must be (in %) before something counts as a target. Higher gives fewer false hits but may miss targets. Above 95% it may detect nothing; below 35% it may aim at things that aren't players. |
| **Target class** | For models with several classes (e.g. head and body): which class to aim at, or **Best Confidence** to take whichever is most certain. |
| **Image size** | The resolution the model sees, from 160 to 1024 px. **Smaller is faster, larger is more accurate.** Use the size your model was trained at. Only shown for models with a dynamic input size: a fixed-size model always runs at its own size. |
| **Scan size** | From v2.7.0, for **any model**, fixed-size ones included. The square around your crosshair the model looks at, from 160 to 1024 px: Whales captures that square and resizes it to the model's own size. **Smaller zooms in** (far targets look bigger, less of the screen is searched), **larger covers more of the screen** (targets look smaller). The model's speed doesn't change, and resizing costs about 1 ms per frame on an i7-14650HX. **Same as the model** (the default) captures exactly the model's size, as before. It applies at once, without reloading the model, and doesn't change how strongly it aims. It's never bigger than your display, and it sets the largest FOV size: lowering it caps the FOV slider, and your FOV comes back when you raise it again. |

**Model switching**

| Option | What it does |
|---|---|
| **Model switch key** | Turns the hotkey below on or off. |
| **Next model key** | Loads the next model in your library each time you press it. Default: Backslash. |

**Training data**

| Option | What it does |
|---|---|
| **Save training images** | Saves screenshots of detections while you play, to `bin\images`, for training your own models. |
| **Auto-label images** | Also writes the detection boxes as YOLO label files to `bin\labels`. |

**Configs**

| Option | What it does |
|---|---|
| **Save config** | Saves all your current settings as a `.cfg` file you can load later from the Models page. |
| **Create config share code** | From v2.7.0. Pick one of your configs (or your current settings); Whales uploads it to its config storage at `whales.raggy.cc` and shows a short code such as `GWN3-D7FE` to copy and share. Your mouse device, board, COM port, capture method and display are never uploaded. Codes don't expire. Like config files, codes don't hold on/off switches such as sticky aim or predictions. |
| **Use a config code** | Enter a code someone shared (a pasted link works too). Whales gets that config, cleans it like a downloaded config, saves it as a new file in `bin\configs` (it never replaces one you have) and loads it. Your mouse device, board, COM port, capture method and display don't change. |

**Game profiles**

Off by default. Link a game to a config, a model or both: **Add a game** lists the programs that have a window open (or browse for the game's `.exe`), then pick its config and model. With **Switch by game** on, Whales loads them when the game starts or comes to the front after another game in your list, and a small label at the top of the screen says what it loaded. Alt-tabbing out and back to the same running game doesn't load them again, so changes you make in between stay, and a model that's already loaded isn't loaded again. If another model is still loading, the game's model loads right after it. Whales only asks Windows which window is in front and reads the program's name from Windows' list of running programs: it never opens the game's process. A config or model that was renamed or deleted shows as "(not found)". Loading a config replaces settings you haven't saved in a config. The list is saved in `bin\gameprofiles.json`.

### Device

**Mouse output**

| Option | What it does |
|---|---|
| **Device type** | What sends the mouse movement: **Arduino** (COM port: an Arduino Leonardo with a COM-port sketch, or an RP2350 with the COM-port firmware), **Arduino (Raw HID)** (an Arduino Leonardo with a Raw HID sketch), **RP2350** (the older Logitech-ID RP2350 firmware) or **RP2350 (Raw HID)** (from v2.6.8: an RP2350 with the Raw HID firmware from **Set up an RP2350 board**). Picking a HID board connects to it straight away, and moves only go to the kind of board the device type means. |
| **COM ports** (Arduino) | Lists your COM ports with a **Connect** / **Disconnect** button for each. |
| **Raw HID status** (Arduino (Raw HID), RP2350 (Raw HID)) | Shows whether the board is connected, with its firmware version and a **Reconnect** button: a Leonardo running a Raw HID sketch from the sketch builder, or an RP2350 running the Raw HID firmware from **Set up an RP2350 board**. Whales only connects after the board answers a handshake, so a board with the normal COM-port sketch is never sent Raw HID commands. |
| **RP2350 status** (RP2350) | Shows whether the RP2350 is found, with a **Reconnect** button. This device type is for the older Logitech-ID RP2350 firmware; with the firmware from **Set up an RP2350 board**, pick **RP2350 (Raw HID)**, or **Arduino** for its COM-port build. |
| **Send test move** | Nudges your cursor right and back twice, to check the device works. |

**Board setup**

Both are always shown, whichever device type is picked.

| Option | What it does |
|---|---|
| **Make a sketch for your board** | Opens the **Sketch builder** for an Arduino Leonardo + USB Host Shield. **Set it all up** (or **F9**) does the whole thing in one go. Start with your mouse plugged into the PC: Whales installs anything that's missing and uploads the report logger, then a chime and a prompt tell you to move your mouse to the USB Host Shield and move it or click once (it doesn't move the cursor while the report logger runs). It finds the board's COM port by itself, whatever its number, and follows it when the number changes after an upload. It never offers an RP2350's COM port as a Leonardo. After that you don't click anything in Whales: you do each action the countdowns ask for with the mouse in the shield, and Whales records it, uploads your pass-through sketch controlled over **Raw HID** and connects as **Arduino (Raw HID)**. The mouse stays in the shield. **Esc** while Whales gets the Arduino tools ready (before the report logger goes on) stops without changing the board. Esc during the recording, or a recording that doesn't work out, puts the **Basic sketch** on so your mouse works again; an upload that has started always finishes. If the USB Host Shield itself doesn't start, Whales tells you what to check instead. The basic sketch works with any mouse without recording (3 buttons, wheel, 8-bit movement) and has its own button too. Step by step, it is: upload a report logger, read your mouse through the COM port, then press **Record everything**: it waits until it sees your mouse through the shield, then walks through each action (mouse at rest, left and right button, scroll up and down, move right, left, up and down) with a 5-second countdown before each, so one mouse is enough (Esc stops; each action also has its own **Record** button to redo it). It then works out your mouse's report layout (8-bit, 16-bit or packed 12-bit movement, report IDs, button bits, wheel) and generates a pass-through sketch controlled over the **COM port** or **Raw HID**. An animated picture of the mouse, board and PC shows what's happening. Whales compiles and uploads the sketches with your Arduino tools (the Arduino IDE, or the arduino-cli that v2.6.5 set up). With no Arduino software at all, it sets up the latest Arduino IDE for you: from Arduino's GitHub (about 200 MB to download, about 530 MB unpacked, checked against GitHub's SHA-256), into `%LOCALAPPDATA%\Programs\Arduino IDE` with a Start menu shortcut, no installer or admin rights, then the AVR boards and libraries (about 75 MB more to download, about 330 MB on disk). The board must run Leonardo sketches (16 MHz). A failed upload says why and keeps the full output in `last_upload.log` in the sketch's folder. It installs the HID-Project and USB Host Shield Library 2.0 libraries itself the first time (needs the internet). You can also save or copy the sketches. **Use it in Whales** then switches the device type to match and connects. |
| **Set up an RP2350 board** (in testing) | Tested on the Waveshare RP2350-USB-A with a Razer Basilisk V4. Leave **Back up the current firmware first** on so you can put the board's old firmware back. Opens **RP2350 setup**, for an RP2350 board with a USB-A port. Your mouse plugs into the USB-A port and passes through to the PC. The firmware reads your mouse's HID report descriptor by itself, so there is nothing to record. Firmware 1.1 passes through buttons 1 to 5, the wheel and horizontal scroll, works with report descriptors over 256 bytes and with mice that have several mouse interfaces, and ignores absolute pointers (tablets, touch panels). Choose **COM port** control (Whales' **Arduino** device type) or **Raw HID** (**RP2350 (Raw HID)**, no COM port needed). Pick your **Board** (from v2.6.8): **Waveshare RP2350-USB-A** (tested), **Cytron Motion 2350 Pro**, **Adafruit Metro RP2350** or **Adafruit Fruit Jam** (these three untested; the Metro and the Fruit Jam use the bigger RP2350B chip, and Whales switches their USB-A port's 5 V on). Not in the list? Pick **Other board** and choose its **USB-A D+ pin** (GPIO 0 to 46; D- is the next pin). GPIO 30 and up only exist on the RP2350B, so Whales builds for the RP2350B when it needs them. Builds use a 2 MB flash layout, so they fit every RP2350 board. Whales finds every RP2350 that's plugged in: one in BOOT mode, one running Whales firmware (it checks with the board, then reboots it into BOOT mode by itself) and other boards that may be an RP2350 (it asks before rebooting them). It recognises an RP2040 and doesn't flash it. A board with no COM port still needs its BOOT button held while you plug it in. **Build and flash** builds the firmware with the Arduino IDE (it offers to install the RP2350 boards package and the Pico PIO USB library if they're missing; **Install missing parts** does that too), asks "Flash …?" before it touches the board, puts the board in BOOT mode, backs up the current firmware to a .uf2 in `%LOCALAPPDATA%\Whales\sketches\rp2350_backups` if **Back up the current firmware first** is on, and flashes the new firmware. Backup and flashing use picotool and pick the board by its serial number, so no drive letter is needed; copying to the BOOT drive is the fallback. If the backup fails and you choose not to flash, the board restarts into its old firmware. **Reboot to BOOT mode** does only that step. **Check board** shows the firmware version and which mouse it sees, or why a plugged-in USB device can't be used as a mouse, and **Use it in Whales** switches the device type and connects. **Save .uf2…** and **Save .ino…** let you flash it yourself. An animated picture of the board shows each stage (building, BOOT mode, backing up, flashing, done). |

**Screen capture**

| Option | What it does |
|---|---|
| **Display** | Which monitor the model watches, if you have more than one. |
| **Refresh displays** | Updates the list after you plug in or unplug a monitor. |
| **Capture method** | **DirectX** is faster; **GDI+** works on more systems. Try GDI+ if you get a black screen or no detections. In the CUDA build, DirectX capture can also stay on the graphics card (**Capture on the GPU** under [Performance](#performance)). |

### Performance

| Item | What it does |
|---|---|
| **Graphics card tiles** | Your graphics card and what runs the model, its load, graphics memory (and Whales' own use), temperature and power, where the card reports them. |
| **Detection speed** | Two graphs over the last **1**, **5** or **15 minutes**: frames per second and model time per frame, with min, average and p95. Only frames the model checked while aiming count (not Home's live view), and pauses leave a gap. The lines are smoothed and scroll steadily; model time shows the typical value with a band where the middle half of the frames fall. Dashed lines mark model loads and engine changes. Point at a graph for exact values. |
| **Export CSV** | Saves every frame of the chosen range as a CSV file. |

**Engine**

What runs the model on this PC. These settings stay on this PC; they aren't part of configs.

| Option | What it does |
|---|---|
| **Graphics card** | Which graphics card runs the model, or automatic (the fastest card). The choice stays on this PC (`%LOCALAPPDATA%\Whales\engine.json`), not in configs you share. |
| **Engine** (CUDA build) | **CUDA** or **TensorRT (FP16)**. TensorRT is often faster on NVIDIA cards: on an RTX 4080, **Benchmark models** measured `6403.onnx` at 2.11 ms per frame with TensorRT against 3.69 ms with CUDA. Until TensorRT is set up, its item reads **TensorRT (FP16), set it up first**, and picking it opens **Set up TensorRT**; once it's set up, the item shows its version (such as **TensorRT 10.16 (FP16)**). The first time a model loads with TensorRT, TensorRT optimizes it for your card, which takes a few minutes (about 3 minutes for `6403.onnx` on an RTX 4080). From v2.7.0 that happens in the background: the model starts on CUDA straight away, the Engine chip's tooltip shows how long the optimizing has taken, and Whales switches to TensorRT by itself when it's ready. After that it's cached in `%LOCALAPPDATA%\Whales\trt-cache` and loads quickly. If a model doesn't load with TensorRT, set this back to CUDA. |
| **Set up TensorRT** (CUDA build) | Downloads and installs TensorRT for you (from v2.6.8). It downloads NVIDIA's TensorRT 10.16.1 runtime DLLs for CUDA 13 from this repository's GitHub (the `tensorrt-10.16.1.11-cuda13` pre-release), checks every file against a size and SHA-256 built into Whales, and installs them in `%LOCALAPPDATA%\Whales\tensorrt`. It only downloads the core DLLs and the builder file for your card's generation (its compute capability): 371 MB for an RTX 4080 instead of 1.9 GB for every generation. Then it loads TensorRT once to check it works. The setup links NVIDIA's licence for TensorRT. **Use a folder I downloaded** sets it up from NVIDIA's own zip instead (TensorRT 10 for Windows and CUDA 13.x): unzip it anywhere and pick the folder, and Whales checks the files and copies the ones it needs. TensorRT needs CUDA 13 and cuDNN 9 set up first, and a card with compute capability 7.5 or newer (the GTX 16 and RTX 20 series and newer); on an older card the setup says so. From v2.6.9, once TensorRT is set up the row reads **TensorRT** and says which version is installed, so there is nothing to download again. From v2.10.1 TensorRT must be its CUDA 13 build: a TensorRT set up by an earlier version (the CUDA 12 build) asks to be set up again once. |
| **Set up CUDA on start** | CUDA build only. On by default. When Whales opens it looks for the NVIDIA CUDA 13 and cuDNN 9 files the model needs (cuDNN must be its CUDA 13 build: Whales checks inside the files, so a CUDA 12 cuDNN, for example in a CUDA 12 Toolkit folder, is skipped). If they're installed but not on your `PATH` (so Windows can't find them), it adds their folders to your user `PATH`. If they're missing, it offers to set them up: it downloads NVIDIA's own files (about 0.8 GB: the CUDA 13.0 runtime, cuBLAS 13 and cuDNN 9.21 for CUDA 13; only the ones missing), checks them against NVIDIA's checksums, unpacks only the DLLs Whales needs into `%LOCALAPPDATA%\Whales\cuda13` and adds that to your user `PATH`. No installer windows and no admin rights; an interrupted download carries on where it stopped. Then it checks your GPU and moves the model onto CUDA. If your NVIDIA driver is too old for CUDA 13 (older than 580), it tells you to update it. The CUDA 12 copy versions up to v2.10.0 set up in `%LOCALAPPDATA%\Whales\cuda12` (about 2 GB) isn't used any more: while it's there, the CUDA setup screens show **Remove the old CUDA 12 copy**, which deletes it and takes it off your `PATH`. |
| **Capture on the GPU** | CUDA build only, from v2.10.1. On by default. With DirectX capture, the screen picture never leaves your NVIDIA card: a small Direct3D compute shader crops, resizes and converts it, and CUDA hands it straight to the model's input in graphics memory, instead of copying it to the CPU, converting it there and uploading it again. The model's input is exactly the same as with the CPU path. It works when the model runs with CUDA graphs or with TensorRT (which now also runs from buffers in graphics memory); a model on plain CUDA, without CUDA graphs, uses the CPU path. Measured on an RTX 4080 Laptop GPU, the average time from capture to the model's input stayed about the same (about 1.4 ms at 640), the fastest frame took 0.43 ms instead of 0.90 ms, and Whales' CPU use with TensorRT went down from about 17% to 11 to 15%. It's only used when the display runs on the same NVIDIA card as the model (on a laptop where the Intel or AMD graphics drive the screen, Whales uses the CPU path), and Home's live view and **Save training images** still use the CPU path while they're on. Turn it off to use the CPU path always. |
| **Check CUDA and cuDNN** | CUDA build only. Shows where CUDA and cuDNN were found, sets them up if they're missing, switches a model that's still on the CPU to CUDA, or installs Whales' own copy. |
| **Switch build** | Installs the other build of the latest release in place of yours: the **DirectML** build if you have CUDA, the **CUDA** build if you have DirectML. It opens the update window with the other build picked; **Switch to DirectML** / **Switch to CUDA** downloads its whole zip, checks it, installs it and restarts Whales. Your models and settings are kept. |

**Benchmark**

| Option | What it does |
|---|---|
| **Benchmark models** | Times every model on every engine this build has (CUDA, CUDA graphs and TensorRT, or DirectML, and the CPU) on your graphics card, and shows the fastest. When a model can't run on an engine, it says why in plain words. Results are kept in `bin\benchmarks.json`. |

### Settings

| Option | What it does |
|---|---|
| **Simple layout** | Shows only the main options on each page, in one centred column (the full layout has three), with a quieter header and plainer page descriptions. Hidden in this layout: smoothing, the movement preview, prediction method and lead, Dynamic FOV, tracer start, overlay styling, capture method, Hide from recordings, the extra hotkeys, model switching and training data. Your values for hidden options still apply. Home has a one-click button to switch either way. |
| **Hotkey notices** | The hotkeys themselves are on the pages they belong to: the aim keys and the aim assist toggle on Aim, the Dynamic FOV key on Aim, the next model key on Models. From v2.7.0, **Show on screen** puts a small label at the top of the screen when you press the aim assist toggle or next model key, or when a game profile loads ("Aim assist ON", "Model 6403"): it never takes focus from your game and is left out of screen capture, so the model never sees it (like every overlay it shows over borderless and windowed games, not exclusive fullscreen). **Play a sound** plays a rising tone for on, a falling one for off and two blips for the next model; it works in exclusive fullscreen too. **Show on screen** is on by default; **Play a sound** is off until you turn it on. |
| **Appearance** | The accent colour used across the app, including the logo. The **>** at the top right of the card switches to a background picture. |
| **Keep window on top** | Keeps the Whales window above other windows. |
| **Check for updates on start** | On by default. A few seconds after Whales opens, it checks this repository for a newer release. If there is one, it opens the update window: pick the **CUDA** or **DirectML** build (yours is picked already), then **Update** downloads it, checks it against GitHub's SHA-256 checksum, installs it and restarts Whales. Your models and settings are kept. If there's no update it stays silent. |
| **Changelog** | Every release of Whales and what changed in it. |
| **Report a bug** | Opens a new GitHub issue with your Whales version and PC details filled in, without your name, PC name or folder paths. |
| **Phone remote** | From v2.8.0, off by default. Control Whales from your phone's browser on the same Wi-Fi: see [Phone remote](#phone-remote). **Pair a phone** shows the pairing code; **New PIN** makes a new PIN and code, and every paired phone has to pair again. |
| **Debug mode** (advanced) | Logs extra details, for troubleshooting. |
| **About** | Version (click it to open its release page), **Check for Updates** (the same update window, or "You're up to date"), a link to this repository, and the credits. |

## Supported models

Whales loads **YOLO ONNX exports** from YOLOv5, v7, v8, v9, v10, v11, v12, v13 and **YOLO26**, including detect, segment, pose and OBB models, and forks that export the same way (YOLOE, YOLO-Master). The output format and number of classes are detected automatically when you load the model. Set **Image size** to the size the model was exported at (640 for most models).

All three ways Ultralytics exports a model to ONNX work:

| Export | Output | Notes |
|---|---|---|
| `format="onnx"` (Ultralytics 8.4.142 and later) | One row per grid cell, like YOLOv8 | YOLO26's default export since 8.4.142. |
| `format="onnx", nms=False` (or the default on 8.4.0 to 8.4.141) | YOLO26's NMS-free head: up to 1000 finished boxes | Also YOLOv10. Segment, pose and OBB models carry their extra values after each box, which Whales skips. |
| `format="onnx", nms=True` | Boxes after NMS built into the model | Works for YOLOv8 to YOLO26. |

Models exported at ONNX opset 22 to 24 (newer Ultralytics and PyTorch versions) run fully on the graphics card too. ONNX Runtime has no GPU code yet for some layer versions those opsets added, so it would run them on the CPU: in the CUDA build MaxPool, which also turns CUDA graphs off, and in the DirectML build every Conv layer (60 to 100 times slower in tests), with opset 24 not loading at all. Those opsets only gave the layers YOLO models use new number types (bfloat16, float8, float4), so the model is the same at opset 21: Whales checks every layer and runs a copy stamped opset 21, kept in `%LOCALAPPDATA%\Whales\opset-copies`. A model with a layer that really changed (MaxPool, AveragePool or LpPool with `ceil_mode`, opset 23 quantize layers, layers new in 23 or 24, bfloat16 and newer types, or a file format newer than ONNX IR 12) runs as exported, and the log says why.

OBB (rotated box) models aim at the upright box around each rotated box. Models whose metadata was stripped (no task or class names) work too: Whales tells class scores from pose keypoints and OBB angles on the first frames. Classification, semantic segmentation and depth models aren't detectors: Whales says so when you load one.

To train your own model, collect images with **Save training images** and **Auto-label images**, then follow Aimmy's [training video](https://youtu.be/i98wF4218-Q).

## Phone remote

Settings → **Phone remote** turns Whales into a small web page on your home network. On your phone you see the live status (aim assist, FPS, model time, engine, GPU temperature and load, and whether your board is connected) and you can turn aim assist on or off, pick and load a model or a config, and move the Quick tune sliders (sensitivity, FOV size and minimum confidence). It's handy for tuning while a game is fullscreen, without alt-tabbing.

1. Switch on **Phone remote**. Windows Firewall may ask whether Whales may use the network: allow it on **Private networks**.
2. Press **Pair a phone** and scan the code with your phone's camera, or open the address it shows and type the PIN (typing the PIN works for 10 minutes after the card opens).
3. The phone stays paired. Next time, just open the page again (add it to your home screen to keep it one tap away; on an iPhone the home-screen icon asks for the PIN once).

Your phone has to be on the same Wi-Fi or network as the PC. Only devices on private networks (home Wi-Fi, Ethernet, or a VPN such as Tailscale) can connect, and every request needs the pairing secret from the code or PIN. After 10 wrong PINs, pairing by PIN stops until you press **New PIN**. Web pages can't use the remote: it only answers its own page, opened with this PC's address. Nothing is sent over the internet, and with the switch off nothing listens on your network. The page uses plain HTTP, so use it on a network you trust (your home Wi-Fi, not a café or LAN party); **New PIN** cuts off every paired phone. Anyone who sees the pairing code can control Whales, so don't show it on stream (StreamGuard hides it).

## Files and folders

Your models, settings files and training data are stored in a `bin` folder next to the exe. Your graphics card and engine choice, and the files Whales sets up or saves for this PC, are in `%LOCALAPPDATA%\Whales`:

| Folder | Contents |
|---|---|
| `bin\models` | Your `.onnx` models. |
| `bin\configs` | Saved `.cfg` setting files. |
| `bin\gameprofiles.json` | Your **Game profiles**: which config and model each game loads. |
| `bin\images`, `bin\labels` | Training images and labels, if you collect them. |
| `bin\benchmarks.json` | The results of **Benchmark models**. |
| `%LOCALAPPDATA%\Whales\engine.json` | Your **Graphics card** and **Engine** choice (kept on this PC, not in configs). |
| `%LOCALAPPDATA%\Whales\radar.json` | The radar's **Listen to**, **Device** and **Channels** choice, and the close level it learnt on the device it last listened to (kept on this PC, not in configs). |
| `%LOCALAPPDATA%\Whales\cuda13` | The CUDA 13 and cuDNN files Whales sets up for you (CUDA build: about 0.8 GB to download, about 1.1 GB once unpacked; see **Set up CUDA on start** under [Performance](#performance)). The `cuda12` folder earlier versions set up isn't used any more: **Remove the old CUDA 12 copy** on the CUDA setup screens deletes it. |
| `%LOCALAPPDATA%\Whales\tensorrt` | The TensorRT files **Set up TensorRT** installs (CUDA build). |
| `%LOCALAPPDATA%\Whales\trt-cache` | Models TensorRT has already optimized for your card, so they load quickly. |
| `%LOCALAPPDATA%\Whales\opset-copies` | Opset 21 copies of models exported at opset 22 to 24 (see [Supported models](#supported-models)); the 12 most recently used are kept. |
| `%LOCALAPPDATA%\Whales\sketches\rp2350_backups` | The firmware backups **Set up an RP2350 board** makes before flashing. |

## Troubleshooting

| Problem | Fix |
|---|---|
| **Engine shows CPU, or FPS around 10** | The model runs on the CPU, usually 10 to 40 times slower; hover the **Engine** chip for why. CUDA build: CUDA 13 or cuDNN 9 is missing or not on your `PATH`: click the **Engine** chip (or Performance → **Check CUDA and cuDNN**) and Whales sets them up for you. If it says your NVIDIA driver is too old, update the driver first (CUDA 13 needs 580 or newer). With no NVIDIA card, or one the CUDA build has no code for (older than the GTX 16 / RTX 20 series), the CUDA build can't use it: **Switch to DirectML**. DirectML build: DirectML couldn't start on your graphics card; update its driver. |
| **Engine shows CUDA · part CPU** | Some of the model's layers can't run on CUDA, so they run on the CPU every frame and CUDA graphs are off. The usual cause was a model exported at a newer ONNX opset than ONNX Runtime has CUDA code for. From v2.10.1 every common detection layer up to opset 21 runs on CUDA, and Whales runs models exported at opset 22 to 24 as opset 21 when their layers are the same there (see [Supported models](#supported-models)), so this is now mostly a model with a layer that really changed: the tooltip names it. Export the model again at opset 21 or lower (for example `opset=21` in Ultralytics' export), try another model, or try the DirectML build. |
| **The mouse doesn't move** | Check the Device page: is the device connected? Use **Send test move**. For Arduino, make sure no other program has the COM port open. |
| **"fatal error: Usb.h: No such file or directory"** (sketch builder) | The USB Host Shield library isn't installed. From v2.6.5 Whales installs it (and HID-Project) by itself: update and try again. On an older version, install **USB Host Shield Library 2.0** and **HID-Project** in the Arduino IDE (Sketch → Include Library → Manage Libraries). |
| **"Didn't answer the Raw HID handshake"** | The Leonardo is running the normal COM-port sketch. Pick **Arduino** (COM port), or upload a Raw HID sketch from the sketch builder (step 5, **Control over: Raw HID**) to use Raw HID. |
| **FPS stays at 0** | No model is loaded, aim assist is off, or you aren't holding the aim key. |
| **No detections, or a black capture** | Switch **Capture method** to GDI+, check the right **Display** is selected, and lower **Minimum confidence**. |
| **Aim is too fast or swings past targets** | Raise **Sensitivity**, or try the Classic or Ease In-Out path. |
| **Aim is too slow or lags behind** | Lower **Sensitivity** (around 0.70 locks on), or turn on **Prediction**. |
| **Aim swings or feels wrong after updating to v2.9.0** | Sensitivity has a new scale: convert your old value with the table in the [v2.9.0 release notes](https://github.com/DEORA2/Whales-ARDUINO-CUDA--AIMMY-FORK/releases/tag/v2.9.0), then fine-tune it. |
| **Aims at the wrong target** | Turn on **Stick to target**, reduce **FOV size**, or raise **Minimum confidence**. |
| **The radar shows nothing, or says QUIET** | Check that **Device** is the output your game plays to (or that **Windows default** is), and press **Refresh devices** after plugging one in. Watch the **Input level** meter while sounds play: if the bar stays left of the amber mark, lower **Noise floor**, or try the **Everything** preset. |
| **The radar only shows left and right** | The device gives stereo, so front and back can't be told apart. Use an output that gives 5.1 or 7.1 (Windows' speaker setup, or a virtual surround output like Sonar's); the line above the radar shows the format it gets. |
| **The phone remote page doesn't open** | The phone must be on the same Wi-Fi as the PC (not mobile data or a guest network). Windows Firewall may be blocking Whales: in Windows Security → Firewall & network protection → Allow an app through firewall, allow WhaleCumOrganizer on Private networks. Some routers keep Wi-Fi devices apart ("AP isolation"); a cable or another network fixes that. |

## Building from source

1. Install the [.NET 8 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/8.0).
2. Clone this repository and build the x64 configuration:

```powershell
dotnet build Aimmy2\Aimmy2.csproj -c Debug -p:Platform=x64
```

The app is built to `Aimmy2\bin\x64\Debug\net8.0-windows\WhaleCumOrganizer.exe`. That's the CUDA build. For the DirectML build (any DirectX 12 GPU, no CUDA needed), add `-p:WhalesBuild=DirectML`:

```powershell
dotnet build Aimmy2\Aimmy2.csproj -c Debug -p:Platform=x64 -p:WhalesBuild=DirectML -o C:\temp\whales-directml
```

To make release zips, set `<Version>` in `Aimmy2\Aimmy2.csproj`, then run:

```powershell
powershell -ExecutionPolicy Bypass -File tools\Make-Release.ps1 -OutDir C:\temp\release
```

It builds both builds, each as a full zip and a small app-only zip (without the ONNX Runtime files): `Whales-vX-Debug-x64.zip` and `Whales-vX-app-only-ort….zip` for CUDA, `Whales-vX-DirectML-Debug-x64.zip` and `Whales-vX-DirectML-app-only-ort….zip` for DirectML. Attach all four to the GitHub release. The in-app updater asks which build to install, and downloads that build's app-only zip when it's the installed build with the same ONNX Runtime, otherwise its full zip. The notes at the top of the script explain how updaters from before v2.6.3 pick their zip.

## Credits

**Whales is built entirely on Aimmy. All credit for the original project goes to:**

**Aimmy core team**

- **[Babyhamsta](https://github.com/Babyhamsta)**: AI logic
- **[MarsQQ](https://github.com/MarsInsanity)**: design
- **[Taylor](https://github.com/TaylorIsBlue)**: optimisation

**Aimmy contributors**

- **[Whoswhip](https://github.com/whoswhip)** and **[Camilia2o7](https://github.com/Camilia2o7)** (key contributors)
- **Shall0e** and **Wisethef0x**, whose prediction methods are included
- **HakaCat**, **Themida**, **Ninja**
- **cobble (@castme)**, for the click-through overlay
- Everyone else in the Aimmy commit history, and the community members who made and shared models and configs

**This fork**

- Arduino, CUDA, new interface and aiming changes by **[DEORA2](https://github.com/DEORA2)**
- RP2350 firmware built on [arduino-pico](https://github.com/earlephilhower/arduino-pico) (Earle Philhower), [Adafruit TinyUSB](https://github.com/adafruit/Adafruit_TinyUSB_Arduino) and [Pico-PIO-USB](https://github.com/sekigon-gonnoc/Pico-PIO-USB) (sekigon-gonnoc)

If you like the project, please give the [original Aimmy repository](https://github.com/Babyhamsta/Aimmy) a ⭐.

## License

Licensed under the **PolyForm Noncommercial License**, the same as Aimmy. See [LICENSE](LICENSE) and [SourceAvailable.md](SourceAvailable.md). You may use and modify it, but you may not sell it or use it commercially.
