<div align="center">

# Living With Sister: Monochrome Fantasy — Modern Remake Runtime

[English](README_EN.md) | [简体中文](README.md)

<p align="center">
  <a href="https://dotnet.microsoft.com/"><img src="https://img.shields.io/badge/Language-.NET%208.0%20C%23%20%7C%20GDScript-purple.svg" alt="Language"></a>
  <a href="https://godotengine.org/"><img src="https://img.shields.io/badge/Engine-Godot%204.7.2%20Mono-blue.svg" alt="Engine"></a>
  <a href="#"><img src="https://img.shields.io/badge/Platform-Windows%20%7C%20Android%20%7C%20iOS-brightgreen.svg" alt="Platform"></a>
  <a href="CHANGELOG.md"><img src="https://img.shields.io/badge/Release-v0.1.2-blueviolet.svg" alt="Version"></a>
  <a href="https://github.com/Nana7mi0721/Living-With-SIster-Monochrome-Fantasy/actions/workflows/ci.yml"><img src="https://github.com/Nana7mi0721/Living-With-SIster-Monochrome-Fantasy/actions/workflows/ci.yml/badge.svg" alt="CI"></a>
  <a href="DISCLAIMER.md"><img src="https://img.shields.io/badge/License-Proprietary%20%2F%20Non--Commercial-red.svg" alt="License"></a>
  <a href="AGENTS.md"><img src="https://img.shields.io/badge/Docs-Comprehensive-orange.svg" alt="Docs"></a>
</p>

A high-performance, modern reimplementation and cross-platform runtime for *Living With Sister: Monochrome Fantasy* (妹相随～黑白世界的缤纷冒险～, inusuku 2023).

Powered by **Godot 4.7.2 Mono** with a **.NET 8 C# deterministic Event VM** and a **GDScript presentation layer**, targeting high-fidelity alignment with original WOLF RPG behavior (known deviations are recorded in [`godot/core_cs/GameSpecificPatches.cs`](godot/core_cs/GameSpecificPatches.cs)), while delivering arbitrary window scaling, smooth frame rates, mobile touch support, and modernized controls.

> ⚠️ **Notice**: This project is a **non-commercial fan recreation and reverse-engineering research project**, and is **NOT licensed under any open-source license** (all rights reserved). Neither the repository source tree nor Git packages contain any plaintext commercial media assets. Official distributed installers are built from legitimately owned original game data at packaging time and carry converted runtime resources (`game_data/` and `media.pak`); these resources are not distributed through the Git source repository. See [Disclaimer & Legal Notice](#-disclaimer--legal-notice).

</div>

---

## 📑 Table of Contents

- [✨ Key Features](#-key-features)
- [🏛️ System Architecture](#️-system-architecture)
- [📁 Repository Structure](#-repository-structure)
- [🎮 Player Quick Start & Asset Setup](#-player-quick-start--asset-setup)
- [🛠️ Developer Build & Test Guide](#️-developer-build--test-guide)
- [📚 Documentation Index](#-documentation-index)
- [🤝 Contributing](#-contributing)
- [📄 Disclaimer & Legal Notice](#-disclaimer--legal-notice)

---

## ✨ Key Features

- **⚡ Deterministic C# Event Virtual Machine**
  - Custom bytecode interpreter running completely independent of frame rates.
  - Faithfully executes all **550 common events**, **73 map events**, and **169,831 low-level opcodes**.
- **🎨 High-Fidelity Composite Sprite Rendering**
  - Reproduction of WOLF RPG multi-layered character sprites, transform matrices, color filters, and alpha blending according to the engine's layer semantics.
  - Complete support for rich text tokenization, dynamic wrapping, font scaling, and border outline rendering.
- **📱 Cross-Platform Modernization, Auto-Read & Experimental Native Joypad Support**
  - Native builds for **Windows Desktop**, **Android**, and **iOS**, featuring idle FPS throttling, lazy foreground texture restore, async scene/CG texture prefetch, audio route self-heal on Bluetooth/headphone switch, and iOS `bg_resume` survival snapshots.
  - **7-Level Master Volume & 3-Track Audio Mixer**: Clicking the top-left speaker icon (or `Shift+V` / Quick Drawer / Joypad `Back`) opens Audio Settings with an interactive 7-level master volume slider (`0–6`, synced with retail `Sys[100..102]` / `Var[357]` and the speaker meter) plus an 11-level (0–10) independent `BGM`/`BGS`/`SE` mixer and one-click mute (`Ctrl+M` on PC, `L3` on joypad).
  - **Auto-Read & Clean Hide-UI**: Toggle Auto-Read via `Shift+A` or Quick Drawer with Slow/Medium/Fast character-count pacing; manual dialogue advance keeps Auto-Read active and resets the current line timer, while choices, modals, backgrounding, or Hide-UI naturally pause and resume it. Adjust speed anytime via `Shift+S`, clicking/tapping the top-right `AUTO` pill badge (right-click disables on PC), or the Quick Drawer. Clean Hide-UI for CG viewing works via `Shift+H`, middle-click, two-finger pinch/swipe-up, Quick Drawer ("隐藏 UI 赏 CG"), or Joypad `X`.
  - **Native Joypad Support (Experimental — not yet exhaustively verified on physical controllers)**: Supports Xbox / PlayStation / Switch / Steam Deck / Bluetooth controllers with single-active device isolation, disconnect heartbeat & state zeroing, axial stick hysteresis with D-Pad priority / SOCD, framerate-independent repeat, Schmitt triggers with Android stuck-`0.5` tolerance, a **right-stick `1024×576` dual-track virtual cursor** (`RT`/`R3`/`LT` clicks, `L3` mute), JP confirm/cancel swap, Android `100 ms` Go-Back dedup, iOS GameController plist compliance, and mobile `1.5 s` disconnect touch-HUD grace; `Shift+F12` exports redacted diagnostics with **Crash Flight Recorder** (`[FlightRecorder]` / `[LastUncleanExit]`).
- **💾 Seamless Bi-directional Save Migration & Cross-Device Transfers**
  - Full bidirectional compatibility with original `.sav` binary files, HBOX `.rpgsave` saves, and variable databases.
  - Local file import/export, mobile system sharing, and LAN **zero-QR peer discovery & 6-digit pairing-code direct pull** with browser QR upload.
  - Atomic persistence snapshot architecture (VM state, dialogue history, 3-track audio) with `.bak` fallback notifications, significantly reducing corruption risk after unexpected power loss.
- **🗜️ Ultra-compact Packaging & Fast Cold Start**
  - Integrated lossless Brotli compression and `WOLFDLT2` Modes 1–3 lossless delta media packing (**347.78 MiB** default `media.pak`), cutting bytecode/database footprint by **over 80%**.
  - Custom stripped 2D/GLES3 + Mono export templates to reduce package size and launch overhead.
- **🧩 Cross-Platform Mod Support (Experimental)**
  - Local and LAN `.zip` / `.wolf` mod mounting, isolated system UI font channel (preventing incomplete Mod fonts from breaking system overlays), runtime `.dat`/`.mps` overrides with isolated save profiles, and dynamic `VirtualGameDataIndex` path mapping.
  - One-click multi-`Data/` patch layer extraction, crash-triggered Safe Boot fallback, and anti-lockout escapes (`Shift+F8`, title mobile menu, and cold-start hold-`Shift` forced Safe Mode).
- **🛡️ Public CI Gates & 38 Local Full Gates**
  - Public CI gates run on every push/PR: C# builds, static checks, toolchain unit tests, and commercial-data-free C# core unit tests.
  - The local full gate suite requires Godot and legitimately owned retail data and covers **38** headless and windowed end-to-end checks.
  - During development, the Rust reference implementation and the C# runtime matched **990,000+ steps (8,056 logical frames)** of deterministic trace SHA-256 comparisons; key opcodes and save structures were additionally verified against original disassembly and retail saves. The Rust reference implementation is archived on the `rust-oracle` branch; the main branch no longer maintains or synchronizes Rust code.

---

## 🏛️ System Architecture

The project adopts a decoupled architecture with an **offline preprocessing pipeline**, a **deterministic C# core**, a **Godot presentation layer**, and an **archived Oracle verification baseline**:

```mermaid
flowchart TD
    subgraph DataPipeline["Offline Data Pipeline"]
        RawData["Original Commercial Assets<br>(Data/*.wolf, Game.dat)"] --> Converter["Python Offline Converter<br>(converter/)"]
        Converter --> JSONData["JSON / Brotli Bytecode<br>(game_data/*.json)"]
    end

    subgraph CoreEngine["Deterministic C# Core"]
        JSONData --> EventVM["Event Virtual Machine<br>(godot/core_cs/EventVm.cs)"]
        EventVM --> StateMachine["State Machine & Variables<br>(GameSession.cs, Variables.cs)"]
    end

    subgraph Presentation["Godot 4 Presentation Layer"]
        InputRouter["Input Router (InputRouter.gd)"] --> StateMachine
        StateMachine --> PictureStage["Composite Picture Stage (PictureStage.gd)"]
        StateMachine --> MessageWindow["Dialogue Window (MessageWindow.gd)"]
        StateMachine --> ChoiceWindow["Branch Choice Window (ChoiceWindow.gd)"]
        StateMachine --> MapLayer["Map Tile Rendering (MapLayer.gd)"]
        StateMachine --> AudioManager["3-Track Audio Manager (AudioManager.gd)"]
    end

    subgraph Oracle["Archived Verification Baseline"]
        RustOracle["Rust Reference<br>(rust-oracle branch, read-only archive)"]
        RustOracle -. 990k+ historical step trace comparison .-> EventVM
    end
```

---

## 📁 Repository Structure

```text
Living-With-SIster-Monochrome-Fantasy/
├── .github/                 # GitHub Actions CI workflow & Issue/PR templates
├── converter/               # Python tool compiling WOLF binary data into JSON bytecode
├── docs/                    # Engine behaviour baseline data (BASELINE.json)
├── game_data/               # (gitignored; not in clean repo) JSON bytecode & databases generated by converter/
├── godot/                   # Godot 4.7.2 Mono project root
│   ├── core_cs/             # .NET 8 C# deterministic Event VM, saves, ModVfs, and state machines
│   ├── core_cs.Tests/       # Commercial-data-free .NET xUnit core tests
│   ├── presentation/        # C# <-> GDScript & native bridges (LAN discovery/upload, iOS picker, Mod bridge)
│   ├── presentation_gd/     # GDScript UI, rendering, overlays, and input handling
│   ├── scenes/              # Scene tree nodes and presets
│   ├── platform/ & addons/  # iOS native static library & Android Godot v2 importer plugin
│   └── Lwsmf.csproj         # C# project definition
├── oracle/                  # Oracle trace fixtures and differential validation scripts
├── tools/                   # Automated check scripts (godot_check.sh), packaging, and tooling
│   ├── installer/           # Windows Inno Setup packaging scripts
│   ├── mobile/              # Android / iOS packaging and environment verification
│   └── templates/           # Custom 2D / GLES3 export template pipelines
├── .editorconfig            # Code style and indentation guidelines
├── .gitattributes           # Git line ending normalization (LF)
├── .gitignore               # Strict commercial asset & build artifact isolation
├── AGENTS.md                # Collaboration guidelines for AI coding agents
├── CHANGELOG.md             # Semantic versioning changelog
├── CONTRIBUTING.md          # Developer contribution guide
├── DISCLAIMER.md            # Copyright disclaimer and non-commercial research terms
└── PLAYER_GUIDE.md          # Player manual (installation, controls, saves, mods)
```

---

## 🎮 Player Quick Start & Asset Setup

> 📖 **For complete installation instructions, keyboard/mouse & mobile touch controls, save transfers, and experimental mod usage across Windows / Android / iOS, see the [Player Guide (`PLAYER_GUIDE.md`)](PLAYER_GUIDE.md).**

### 1. Download Release
Download the latest release (`0.1.2`) for your platform from the [Releases Page](https://github.com/Nana7mi0721/Living-With-SIster-Monochrome-Fantasy/releases):

- **Windows Portable / Installer**: Extract `LWSMF-0.1.2-windows-x64.zip` to an **ASCII-only path** and run `game\Lwsmf.exe`, or run `LWSMF-0.1.2-windows-x64-setup.exe`.
- **Android APK**: Install `LWSMF-0.1.2-android-arm64.apk` on your Android 7.0+ (arm64-v8a) device.
- **iOS IPA**: Sideload `LWSMF-0.1.2-ios-arm64-full.ipa` on iOS 15.0+ using your preferred signing/sideloading tool.

Windows uses the product name “妹相随～黑白世界的缤纷冒险～” and Android/iOS use the display name “妹相随”. See [`CHANGELOG.md`](CHANGELOG.md) and `godot/presentation_gd/SaveTransferArchive.gd` for release notes and cross-device save transfer details.

### 2. Prepare Game Assets
> **Notice**: This **source repository** contains only engine source code, converters, tests, and technical documentation. **Neither the repository source tree nor Git packages contain any plaintext commercial media assets** (no original graphics, audio, fonts, or other assets). Official distributed **installers** are built from legitimately owned original game data at packaging time and carry converted runtime resources (`game_data/` and `media.pak`); these resources are not distributed through the Git source repository.

- **Pre-built Release Packages (`0.1.2`)**: Official release packages ship only the runtime, offline-converted `game_data/`, and lossless delta `media.pak`—no `converter/`, `docs/`, `tools/`, `oracle/`, tests, or NuGet cache—and run out of the box **without Python**. All three platforms use custom stripped 2D Mono export templates and do not fall back to official full templates.
- **Building from Source**: Ensure you have legitimately purchased and installed the original game via Steam (`SteamLibrary/steamapps/common/Living With SIster Monochrome Fantasy`), unpack its `Data` directory into `work/all/` first (see [converter/README.md](converter/README.md)), then run `python -m converter all` to generate `game_data/` before launching the project.

---

## 🛠️ Developer Build & Test Guide

### Prerequisites
- **OS**: Windows 10/11 x64, macOS, or Linux
- **.NET SDK**: [.NET 8.0 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) for Windows / iOS; **.NET 9.0 SDK** for Android builds; **`dotnet workload install ios`** on macOS for iOS builds
- **Godot Engine**: [Godot 4.7.2 stable Mono](https://godotengine.org/download)
- **Python**: Python 3.10+ (install `pillow`, `numpy`, and `scons` for packaging, upscaling, and custom export templates)

### Build from Source
```bash
# Clone the repository
git clone https://github.com/Nana7mi0721/Living-With-SIster-Monochrome-Fantasy.git
cd Living-With-SIster-Monochrome-Fantasy

# Build the C# core library (0 errors, 0 warnings)
dotnet build godot/Lwsmf.csproj -c Release
```

### Run Automated Quality Gates
```bash
# Run the local full 38-gate suite (requires Godot and legitimately owned retail data; headless + render modes)
bash tools/godot_check.sh
```

---

## 📚 Documentation Index

| Category | Document | Description |
| :--- | :--- | :--- |
| **Player Guide** | [PLAYER_GUIDE.md](PLAYER_GUIDE.md) | Cross-platform installation, hotkeys/joypad/gestures, audio mixer, Auto-Read, file and LAN transfers, mods, and Flight Recorder diagnostics |
| **Delivery Gates** | [AGENTS.md](AGENTS.md) | Pre-finish check commands (repo hygiene, privacy audit, converter tests, `godot_check.sh`) |
| **Contributing** | [CONTRIBUTING.md](CONTRIBUTING.md) | Architecture breakdown, build/test workflow, and asset isolation rules |
| **Godot & Hotkeys** | [godot/README.md](godot/README.md) · [godot/HOTKEYS.md](godot/HOTKEYS.md) | Godot project structure, gate commands, and complete desktop hotkey reference |
| **Data & Tooling** | [converter/README.md](converter/README.md) · [tools/README.md](tools/README.md) | Offline converter contract and packaging/testing/audit script index |
| **Changelog** | [CHANGELOG.md](CHANGELOG.md) | Release history and unreleased changes |

---

## 🤝 Contributing

Contributions and technical discussions are welcome! Please read **[CONTRIBUTING.md](CONTRIBUTING.md)** for our development workflow, coding standards, and commit conventions.

---

## 📄 Disclaimer & Legal Notice

This project is an **independent, non-commercial research and educational recreation**:
- All characters, narrative, music, and art assets of *Living With Sister: Monochrome Fantasy* are the intellectual property of the original creator, **inusuku (いぬすく)**.
- **No open-source license is granted** (all rights reserved). This repository contains only proprietary/research code and technical documentation; neither the source tree nor Git packages contain plaintext commercial media assets. Runtime resources inside official installers are generated from the user's legitimately owned original data at packaging time and are not distributed through Git. Users must legally own the original game to run the project.
- For complete terms, please read **[DISCLAIMER.md](DISCLAIMER.md)**.
