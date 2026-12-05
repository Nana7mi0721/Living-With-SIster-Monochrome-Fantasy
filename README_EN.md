<div align="center">

# Living With Sister: Monochrome Fantasy — Modern Remake Runtime

[English](README_EN.md) | [简体中文](README.md)

<p align="center">
  <a href="https://dotnet.microsoft.com/"><img src="https://img.shields.io/badge/Language-.NET%208.0%20C%23%20%7C%20GDScript-purple.svg" alt="Language"></a>
  <a href="https://godotengine.org/"><img src="https://img.shields.io/badge/Engine-Godot%204.7.2%20Mono-blue.svg" alt="Engine"></a>
  <a href="#"><img src="https://img.shields.io/badge/Platform-Windows%20%7C%20Android%20%7C%20iOS-brightgreen.svg" alt="Platform"></a>
  <a href="CHANGELOG.md"><img src="https://img.shields.io/badge/Release-v0.1.0-blueviolet.svg" alt="Version"></a>
  <a href="https://github.com/Nana7mi0721/Living-With-SIster-Monochrome-Fantasy/actions/workflows/ci.yml"><img src="https://github.com/Nana7mi0721/Living-With-SIster-Monochrome-Fantasy/actions/workflows/ci.yml/badge.svg" alt="CI"></a>
  <a href="DISCLAIMER.md"><img src="https://img.shields.io/badge/License-Proprietary%20%2F%20Non--Commercial-red.svg" alt="License"></a>
  <a href="docs/README.md"><img src="https://img.shields.io/badge/Docs-Comprehensive-orange.svg" alt="Docs"></a>
</p>

A high-performance, modern reimplementation and cross-platform runtime for *Living With Sister: Monochrome Fantasy* (妹相随～黑白世界的缤纷冒险～, inusuku 2023).

Powered by **Godot 4.7.2 Mono** with a **.NET 8 C# deterministic Event VM** and a **GDScript presentation layer**, targeting high-fidelity alignment with original WOLF RPG behavior (known deviations are recorded in [docs/godot/DEVIATIONS.md](docs/godot/DEVIATIONS.md)), while delivering arbitrary window scaling, smooth frame rates, mobile touch support, and modernized controls.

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
- **📱 Cross-Platform Modernization & Touch Controls**
  - Native builds for **Windows Desktop**, **Android**, and **iOS**.
  - Mobile touch UX: Double-tap cancel, 7-level back navigation, long-press fast forward, and save-page arrow hitboxes.
  - Desktop controls: Unified **Enter / Z / Space** confirm and **Right-Click / Esc / X / Backspace** back/cancel action, **Mouse Wheel / Clickable Page Arrows** for option preview and save slot paging.
- **💾 Seamless Bi-directional Save Migration**
  - Full bidirectional compatibility with original `.sav` binary files and variable databases.
  - Atomic persistence snapshot architecture (VM state, dialogue history, 3-track audio) with `.bak` fallback, significantly reducing corruption risk after unexpected power loss.
- **🗜️ Ultra-compact Packaging & Fast Cold Start**
  - Integrated lossless Brotli compression pipeline reducing bytecode/database footprint by **over 80%**.
  - Custom stripped 2D/GLES3 + Mono export templates to reduce package size and launch overhead.
- **🛡️ Public CI Gates & 38 Local Full Gates**
  - Public CI gates run on every push/PR: C# builds, static checks, toolchain unit tests, and commercial-data-free C# core unit tests.
  - The local full gate suite requires Godot and legitimately owned retail data and covers **38** headless and windowed end-to-end checks.
  - During development, the Rust reference implementation and the C# runtime matched **990,000+ steps (8,056 logical frames)** of deterministic trace SHA-256 comparisons; key opcodes and save structures were additionally verified against original disassembly and retail saves. The Rust reference implementation is archived on the `rust-oracle` branch; the main branch no longer maintains or synchronizes Rust code.

---

## 🏛️ System Architecture

The project features a decoupled three-tier architecture:

```mermaid
flowchart TD
    subgraph DataPipeline["Offline Data Pipeline"]
        RawData["Original Commercial Assets<br>(Data/*.wolf, Game.dat)"] --> Converter["Python Offline Converter<br>(converter/)"]
        Converter --> JSONData["JSON / Brotli Bytecode<br>(game_data/*.json)"]
    end

    subgraph CoreEngine["Deterministic C# Core"]
        JSONData --> EventVM["Event Virtual Machine<br>(godot/core_cs/EventVm.cs)"]
        EventVM --> StateMachine["State Machine & VarDb<br>(GameSession.cs)"]
        EventVM --> InputRouter["Input Router<br>(InputRouter.gd)"]
    end

    subgraph Presentation["Godot 4 Presentation Layer"]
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
Living-With-Sister-Monochrome-Fantasy/
├── .github/                 # GitHub Actions CI workflow & Issue/PR templates
├── converter/               # Python tool compiling WOLF binary data into JSON bytecode
├── docs/                    # Complete technical specifications & audit reports
│   ├── engine/              # WOLF opcode specifications & low-level contracts
│   ├── godot/               # Authoritative Godot documentation & D-01..D-126 decisions (incl. handoffs/)
│   ├── milestones/          # M1 to M13 milestone progress and delivery logs
│   ├── archive/             # Archived legacy roadmaps, Rust strategy, and superseded audits
│   ├── release/             # Asset audits, release notes, save transfer guide, and packaging docs
│   ├── research/            # Reverse engineering experimental notes
│   └── reviews/             # Systematic code review reports and bug audit records
├── game_data/               # Offline-converted JSON bytecode & databases (no plaintext media assets)
├── godot/                   # Godot 4.7.2 Mono project root
│   ├── core_cs/             # .NET 8 C# deterministic Event VM and state machines
│   ├── presentation_gd/     # GDScript UI, rendering, and input handling
│   ├── scenes/              # Scene tree nodes and presets
│   └── Lwsmf.csproj         # C# project definition
├── oracle/                  # Oracle trace fixtures and differential validation scripts
├── tools/                   # Automated check scripts (godot_check.sh), packaging, and tooling
│   ├── cheat_engine/        # CE tables and 618 variable offset mappings for research
│   ├── installer/           # Windows Inno Setup packaging scripts
│   ├── mobile/              # Android / iOS packaging and environment verification
│   ├── templates/           # Custom 2D / GLES3 export template pipelines
│   └── translation/         # Localization and text extraction pipeline
├── .editorconfig            # Code style and indentation guidelines
├── .gitattributes           # Git line ending normalization (LF)
├── .gitignore               # Strict commercial asset & build artifact isolation
├── AGENTS.md                # Collaboration guidelines for AI coding agents
├── CHANGELOG.md             # Semantic versioning changelog
├── CONTRIBUTING.md          # Developer contribution guide
└── DISCLAIMER.md            # Copyright disclaimer and non-commercial research terms
```

---

## 🎮 Player Quick Start & Asset Setup

### 1. Download Release
Download the latest release (`0.1.0`) for your platform from the [Releases Page](https://github.com/Nana7mi0721/Living-With-Sister-Monochrome-Fantasy/releases):

- **Windows Portable / Installer**: Extract `LWSMF-0.1.0-windows-x64.zip` to an **ASCII-only path** and run `game\Lwsmf.exe`, or run `LWSMF-0.1.0-windows-x64-setup.exe`.
- **Android APK**: Install `LWSMF-0.1.0-android-arm64.apk` on your Android 7.0+ (arm64-v8a) device.
- **iOS IPA**: Sideload `LWSMF-0.1.0-ios-arm64-full.ipa` on iOS 15.0+ using your preferred signing/sideloading tool.

See [Release Notes (v0.1.0)](docs/release/RELEASE_NOTES_0.1.0.md) and [Cross-Platform Save Transfer Guide](docs/release/SAVE_TRANSFER_GUIDE.md).

### 2. Prepare Game Assets
> **Notice**: This **source repository** contains only engine source code, converters, tests, and technical documentation. **Neither the repository source tree nor Git packages contain any plaintext commercial media assets** (no original graphics, audio, fonts, or other assets). Official distributed **installers** are built from legitimately owned original game data at packaging time and carry converted runtime resources (`game_data/` and `media.pak`); these resources are not distributed through the Git source repository.

- **Pre-built Release Packages (`0.1.0`)**: Official release packages bundle offline-converted `game_data/` and lossless `media.pak` and run out of the box **without Python**.
- **Building from Source**: Ensure you have legitimately purchased and installed the original game via Steam (`SteamLibrary/steamapps/common/Living With SIster Monochrome Fantasy`), run `python -m converter all` to generate `game_data/`, and then launch the project.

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
git clone https://github.com/Nana7mi0721/Living-With-Sister-Monochrome-Fantasy.git
cd Living-With-Sister-Monochrome-Fantasy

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

For exhaustive technical references, see the **[Global Documentation Map (docs/README.md)](docs/README.md)**:

| Category | Document | Description |
| :--- | :--- | :--- |
| **Decisions** | [docs/godot/DECISIONS.md](docs/godot/DECISIONS.md) | Authoritative architectural decisions D-01 through D-126 |
| **Execution Plan** | [docs/godot/PLAN.md](docs/godot/PLAN.md) | M0 to M5 roadmap and release criteria |
| **Engine Specs** | [docs/engine/README.md](docs/engine/README.md) | WOLF opcode semantics, binary formats, and subsystems |
| **Review Ledger** | [docs/reviews/README.md](docs/reviews/README.md) | Code reviews, full-project audits, and platform remediation reports |
| **Asset Audit** | [docs/release/ASSET_AUDIT.md](docs/release/ASSET_AUDIT.md) | Inventory of 2,215 graphics, 316 audio files, and 23 `.wolf` archives |
| **Agent Standards** | [AGENTS.md](AGENTS.md) | AI workflow, write scope isolation, and delivery gates |

---

## 🤝 Contributing

Contributions and technical discussions are welcome! Please read **[CONTRIBUTING.md](CONTRIBUTING.md)** for our development workflow, coding standards, and commit conventions.

---

## 📄 Disclaimer & Legal Notice

This project is an **independent, non-commercial research and educational recreation**:
- All characters, narrative, music, and art assets of *Living With Sister: Monochrome Fantasy* are the intellectual property of the original creator, **inusuku (いぬすく)**.
- **No open-source license is granted** (all rights reserved). This repository contains only proprietary/research code and technical documentation; neither the source tree nor Git packages contain plaintext commercial media assets. Runtime resources inside official installers are generated from the user's legitimately owned original data at packaging time and are not distributed through Git. Users must legally own the original game to run the project.
- For complete terms, please read **[DISCLAIMER.md](DISCLAIMER.md)**.
