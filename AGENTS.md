# AGENTS.md

## Mandatory checks

Before finishing, run the CI-aligned gates from `.github/workflows/ci.yml`:
- `python3 tools/lint_repo_hygiene.py`
- `python3 tools/lint_decisions.py`
- `python3 tools/release_audit.py --repo-scan`
- `python3 -m compileall -q tools converter oracle`
- `find tools -name '*.sh' -exec bash -c 'status=0; for f do bash -n "$f" || status=1; done; exit "$status"' _ {} +`
- `python3 -m unittest discover -s converter/tests -p "test_*.py"`
- `python3 -m unittest discover -s tools -p "test_*.py"`
- `python3 -m unittest discover -s tools/mobile -p "test_*.py"`
- `dotnet build godot/Lwsmf.csproj -c Release -warnaserror`
- `dotnet test godot/core_cs.Tests/CoreCs.Tests.csproj -c Release --nologo`
- `python3 tools/release/android_packager.py --build-android-plugin` (or CI `android-plugin-test` Gradle `:test` on `godot/addons/lwsmf_android_importer/android_plugin`)
- `bash tools/godot_check.sh`
- Run one Godot scene only through `python3 tools/run_godot_test.py <scene> --timeout 60`; never invoke raw `godot --headless`.

## Architecture and frozen boundaries

- Keep `godot/core_cs/` free of `using Godot`, `Godot.*`, and `Lwsmf.Presentation` references.
- Route System.Text.Json through `LwsmfJsonContext` or `PresentationJsonContext`; reflection serialization is forbidden by AOT.
- Keep `godot/core_cs/EventVm.Opcodes.Control.cs` opcode 111 operations `17/18/19` unchanged.
- Keep `godot/core_cs/EventVm.Opcodes.Data.cs` `0x600` and `0x700` behavior unchanged.
- Keep `converter/convert.bat:52` and `tools/release_packager.bat:33` free of `call`.
- Keep `godot/presentation_gd/MobileDataBootstrap.gd` (`_apply_bootstrap_theme()`, lines 191–211) pre-unpacked `SystemFont` exception unchanged.
- Preserve `tools/release_tui.py` and `tools/release_packager.bat`; keep the interactive TUI functional.
- Preserve `docs/BASELINE.json`; scripts and tests depend on its schema.
- Do not change game logic, protocol formats, UI interaction, or packaging while doing documentation or test hygiene.

## Cross-language bridge map

- GDScript -> C# presentation bridges (`godot/presentation_gd/` -> `godot/presentation/`): `GameRoot.gd`, `PlayOverlays*.gd`, `LanTransferPanelHelper.gd`, and `DisplayAndHotkeyPrefs.gd` invoke `VmController.cs` (partial files: `VmController.HostCallbacks.cs`, `VmController.PackedBridge.cs`, `VmController.Pictures.cs`), `GameSessionController.cs`, `ModVfsBridge.cs`, `ImportStagingQueue.cs` (partial files: `ImportStagingQueue.Ingest.cs`, `ImportStagingQueue.Lease.cs`, `ImportStagingQueue.Models.cs`, `ImportStagingQueue.Recovery.cs`), `LanSaveUploadServer.cs` (partial files: `LanSaveUploadServer.Routes.cs`, `LanSaveUploadServer.Upload.cs`), `LanPeerDiscovery.cs`, `LanPeerClient.cs`, `MediaPakReader.cs`, `TerrainBridge.cs`, `AppPaths.cs`, `WindowIcons.cs`, `WindowsFramePacing.cs`, and `IosFilePickerBridge.cs`.
- GDScript composition helpers (`godot/presentation_gd/`):
  - `GameRoot.gd` delegates to `GameDiagnosticsHelper.gd`, `GameImportAndSaveFlowHelper.gd`, `GameSafeBootAndModHelper.gd`, `GameSaveUiHitHelper.gd`, `GameSettingsAndUxHelper.gd`, and `GameTransitionHelper.gd`.
  - `PlayOverlays*.gd` delegates to `LanTransferPanelHelper.gd`, `MobileQuickDrawerView.gd`, `NativeFilePickerHelper.gd`, `OverlayHudAndFaultView.gd`, `SaveDeleteConfirmModal.gd`, and `SystemSettingsModalView.gd`.
  - `SaveTransferArchive.gd` delegates to `SaveTransferZipCodec.gd` and `SaveTransferRetailBridge.gd`.
  - `InputRouter.gd` delegates to `TouchSessionTracker.gd` and `GamepadCursorHelper.gd`.
  - `PictureStage.gd` delegates to `PictureSlotTrimHelper.gd`.
- C# presentation -> pure C# core (`godot/presentation/` -> `godot/core_cs/`): presentation bridges call deterministic VM, save (`SaveFormatContracts.cs`, `SaveFormatRegistry.cs`, `WolfSaveAdapters.cs`, `NativeJsonSaveAdapter.cs`, `HboxRmmvSaveAdapter.cs`, `HboxRmmvSaveAdapter.Mapping.cs`), loader (`ProgramLoader.cs`, `ProgramLoader.Boot.cs`, `ProgramLoader.Streaming.cs`), ModVFS (`ModVfs.cs`, `ModVfs.Models.cs`, `ModVfs.Security.cs`, `ModVfs.MediaAndHash.cs`), and LAN protocol logic without leaking Godot or `Lwsmf.Presentation` references into `core_cs/`.
- Android JNI plugin (`godot/presentation_gd/` -> Kotlin): `DisplayAndHotkeyPrefs.gd`, `GameImportAndSaveFlowHelper.gd`, `NativeFilePickerHelper.gd`, and `LanTransferPanelHelper.gd` (plus `PlayOverlaysMods.gd` via `_get_android_importer()`) call the `LwsmfAndroidImporter` Godot v2 singleton backed by `godot/addons/lwsmf_android_importer/android_plugin/src/main/java/com/lwsmf/remake/importer/` (`LwsmfAndroidImporter.kt`, `AndroidLanIpResolver.kt`, `ShareTrampolineActivity.kt`, `LwsmfSaveFileProvider.kt`).
- iOS static library (`godot/presentation/` -> ObjC++): `IosFilePickerBridge.cs` (`[DllImport("__Internal")]`) binds to `godot/platform/ios/LwsmfIosFilePicker.mm`.
- Windows native interop (`godot/presentation/` -> Win32): `WindowIcons.cs` binds `user32.dll`; `WindowsFramePacing.cs` binds `winmm.dll` and `kernel32.dll`.

## Mobile, media, and privacy

- Keep `pointing/emulate_mouse_from_touch=false`.
- Keep `entitlements/increased_memory_limit=false`.
- Keep `gradle_build/use_gradle_build=false`.
- Never call `Input.warp_mouse()`.
- Keep `DELTA_DEFAULT_JPG_TOLERANCE = 0`.
- Redact paths and credentials across logs, diagnostics, reports, and release artifacts.
- Treat saves, archives, Mods, and network input as untrusted; preserve fail-closed bounds, validation, and atomicity checks.

## Comments and tests

- Write self-explanatory code; comments state only invariants, constraints, binary offsets, security boundaries, and non-obvious ownership or platform rules.
- Do not add review, work-order, bug, round, or milestone IDs (`R1-`–`R9-`, `S1-`–`S9-`, `WO-`, `BUG-`, `M0`/`M13`/`W2`) or past refactor narratives to comments.
- Do not add decorative ASCII divider banners in code or tests.
- Preserve every `PATCH-NN` comment; repository lint validates their sequential numbering.
- Never delete test assertions or reduce the passing test count when reorganizing tests.
- Group tests by domain and name methods for the behavior or invariant under test, not the execution round.
- Keep tracked text files UTF-8 without BOM and LF unless `.gitattributes` permits CRLF.

## Git workflow

- Stage only relevant tracked or target files; never commit private documents or commercial assets.
- Commit each verified milestone autonomously when requested by the active task or work order.
- Push to the remote branch after the task round and all required checks pass.

## Pirten Codex CLI 运行与交接硬规则（2027 最新阈值）

1. **端到端闭环**：同一会话内完成读码 → 改文件 → 跑测试/clippy → 修复；保持工具调用与结果完整配对，不输出纯猜测结论。
2. **绝不触碰凭据与隐私**：严禁读取 `.env`、`*.keystore`、`*.jks`、`*.p12`、`*.pem`、`~/.ssh` 等敏感路径；严禁在命令输出、日志或测试夹具中出现真实或高仿真 API Key / Token / PEM 私钥。
3. **不压缩、不换模、停用自动审批**：禁止 `/compact`；保持 `gpt-6.3-astra` 与 `~/.codex/config.toml` 顶层 `approvals_reviewer = "user"` + `supports_websockets = true`。
4. **100–110 轮安全交接（避开 130 轮 / 140 调用 / 400K tokens 上限）**：
   - 累计助手/工具轮次达 **100–110 轮**（低于 111 轮提醒线）或自估上下文达 **300K–320K tokens** 时，立刻将当前改动收尾到可编译状态，写入 `HANDOFF.md`（总目标与验收 / 已完成改动 / 已运行验证与真实结果 / 下一步第一条指令 / 关键约束与排雷结论），停止开启新大改动并提示主代理开新会话接续。

## Rust build speed and anti-bloat rules

- Keep root `Cargo.toml` profiles (`dev` with `opt-level = 1` + `debug = "line-tables-only"`, `dev.package."*"` with `opt-level = 2` + `debug = false`, `dbg`, `release`, `release-dist`) and `.cargo/config.toml` (`rust-lld.exe` on `x86_64-pc-windows-msvc`); never set global `split-debuginfo = "unpacked"`.
- Single-entry integration tests (matklad pattern): each crate under `crates/` has at most ONE integration test entry (e.g. `tests/integration/main.rs` organizing submodules via `mod`); never scatter multiple top-level `tests/*.rs` binaries.
- Disable doctests on internal library crates: set `[lib]\ndoctest = false` in each internal library crate's `Cargo.toml`.
- Trim dependency features and monomorphization bloat: set `default-features = false` with minimal required features on heavy crates (`image`, `serde`, `serde_json`, `clap`, `log`, `wgpu`, etc.); keep public generic wrappers thin by delegating immediately to non-generic inner functions (e.g. `&Path` or concrete handles); isolate graphics and audio dependencies strictly to their dedicated crates.
