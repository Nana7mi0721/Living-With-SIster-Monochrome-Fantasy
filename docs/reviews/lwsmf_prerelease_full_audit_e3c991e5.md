# 《妹相随～黑白世界的缤纷冒险～》(LWSMF) 发版前全量审查与工具链/文档疏通报告（`e3c991e5`）

- **审查基线**：`e3c991e5a8af8a6dfa886c719b317fea5d32631b`（`D-01..D-122` / `MOB-01..04`）
- **审查日期**：2026-12-03
- **覆盖范围**：核心 VM 与玩法推进（`godot/core_cs/` 39 文件）、呈现与输入 UI（`godot/presentation/` + `godot/presentation_gd/`，含 `save1自动存档` 贴边偏移实测）、三端工具链与 CI（`tools/`、`.github/workflows/`、`converter/`、`export_presets.cfg`、`Lwsmf.csproj`、`addons/`、`platform/ios/`）、全仓 283 份 Markdown 文档与配置说明
- **发版总评**：核心 VM 执行循环、日程/战斗/H 场景主干、存档原子编解码与 `D-01..D-122` 全部历史红线均保持健康；但本轮全量排查检出 **3 项发版前必解 P0**（1 项全屏冻结卡死 + 1 项公开仓 PII 隐私泄漏 + 1 项 Android Gradle 构建/签名阻断）、**12 项高优 P1**（含 `save1自动存档` 文字微调、5 项玩法/恢复/音频缺陷、6 项跨端打包与 CI 缺陷）、**11 项 P2**，以及 **72 处文档真实死链与工具链/文档疏通清单**。

---

## 一、`save1自动存档` 文字贴左上边框精确定位与微调方案

### 1. 现象与根因（100% 实证）

- **实机像素比对**：`save2` 文字相对卡片白色边框左上角内边距约为 `(+22, +21)` px；而 `save1自动存档` 紧贴卡片最左上角 `(+1, +1)` px（几乎压线）。
- **根因定位**：
  1. `godot/core_cs/SaveSlotStore.cs`、`PictureStage.gd`、`PictureTextLayout.gd` 与 `UiSkin.gd` 中均**不存在**针对 `save1` 或 CJK 的特殊缩放逻辑；
  2. 偏移来自原版零售脚本 **`CE 94 pc235..237`** 对 `save1` 特判了独立分支（见 `docs/engine/OPCODE_112.md:37`、`docs/engine/OPCODE_220_SAVE.md:184`），硬编码 `"\f[\cself[18]]\cself[6]自动存档"`，一方面使用更大字号 `\f[\cself[18]]` 且在卡片左上角几乎无内边距，另一方面以居中/共用坐标承载比 `save2` 更长的中文串，叠加 `D-108` 的 `BASELINE_ASCENT_RATIO = 0.85`（`godot/presentation_gd/PictureTextLayout.gd:11, 23-24`）将基线上提 `3.4–5.6 px`，最终呈现紧贴顶/左边框的压线观感。

### 2. 零副作用微调方案

- **严禁修改全局 `PictureTextLayout.gd` 基线或通用锚点**（会波及全游戏几百处文本框与 `PictureStateTest`）。
- 仿照 `D-119` 对 `save_SD_*` 的隔离做法，在 `godot/presentation_gd/PictureStage.gd` 的图片文本绘制入口（`draw_picture` / `track_picture`）增加**仅限存档界面槽位区间（`number in 12000..12599`）且文本包含 `save1自动存档`（去除 `\f[...]` 控制码后匹配）**的局部坐标微调：将 `args[5]`（X）与 `args[6]`（Y）向右下偏移 `+(10, 8)` px（具体像素建议在本地存档页按 `F10` 核对 `pc237` 原始 `anchor / x / y` 后微调 1–2 px，`needs-runtime`），并在 `PictureStateTest.gd` 补 1 条回归断言，确保其他槽位（`save2..32`）与其他 UI 文本零变化。

---

## 二、发版前阻断级问题（P0 × 3，发版前必须清零）

| 编号 | 领域 | 精确位置 | 问题描述与触发路径 | 根因与零冲突修复方案 |
| :--- | :--- | :--- | :--- | :--- |
| **P0-1** | 呈现 / 流程推进 | `godot/presentation_gd/GameRoot.gd:1258-1266`<br>`godot/presentation/VmController.cs` | **转场冻结层永久盖死全屏**：`_tick_transition()` 检查 `vm.has_method("IsForegroundBusy")`，但 `VmController.cs` **根本没有定义 `IsForegroundBusy`**。当常驻并行事件令 `vm.IsRunning()` 恒为 `true` 时，若任意事件触发 `op161`（冻结画面，`z_index = 60`）后未配对 `op162`，全屏静态截图层将永远无法清除，直接盖死画面、对话与选项并阻断低功耗与外部导档。 | 在 `VmController.cs` 暴露 `public bool IsForegroundBusy()`（检查是否存在非并行前台协程在运行或等待输入），并在 `GameRoot._tick_transition()` 增加最大冻结保护帧数（如 180 帧超时兜底清层），同时补一条回归测试验证常驻并行事件下 `op161` 不会永久锁死画面。 |
| **P0-2** | 安全 / 隐私合规 | `tools/release_audit.py:54-62, 320-324` | **受跟踪脚本中明文硬编码个人隐私信息（PII）**：`PRIVACY_PATTERNS` 以明文正则写入了作者个人邮箱、本机用户名与本地盘符路径，且第 321 行将 `tools/release_audit.py` 加入 `skip_exact` 跳过自身扫描，公开仓发版会直接暴露个人 PII。 | 移除受跟踪源码中的明文个人词条，改为通用路径/PII 规则（如 `(?:[A-Z]:[/\\]Users[/\\]|/c/Users/)`、非白名单邮箱匹配），个人专属敏感词移入 `.gitignore` 忽略的本地外部词表文件（如 `tools/local_privacy_patterns.txt`）；同时取消对 `release_audit.py` 自身的豁免。 |
| **P0-3** | Android 构建 / 签名 | `tools/package_android.sh:282-284, 749, 784-804, 818-821` | **双隐患**：① 若上次中断或编辑器安装过模板导致 `godot/android/.build_version` 已存在，`--gradle-build` 会直接跳过解压新合成模板，引发版本不匹配报错或静默复用旧 `.so`；② Release 模式下 `--key-pass` 与 `--ks-pass` 分离时，第 820 行只写了 `keystore/release_password` 导致 Godot 导出必失败，且密码经命令行明文写入受跟踪 `export_presets.cfg`。 | ① `--gradle-build` 遇到已有 `godot/android/` 时先备份或校验 `.build_version` MD5 不一致即刷新，并在 `cleanup()` 还原，同时将 `/godot/android/`、`/godot/Lwsmf.sln`、`/godot/Lwsmf.slnx` 加入 `.gitignore`；② 当 `--key-pass != --ks-pass` 时导出阶段临时置 `package/signed=false`，统一交由后续 `postprocess_android_apk.py` 完成 16 KB 对齐与 v2/v3 签名；③ 为 `export_preset_template.py` 新增 `--set-from-env` 避免密码进命令行。 |

---

## 三、高优功能与工具链缺陷（P1 × 11，不含已单列的 `save1自动存档`）

### 3.1 游戏核心、存档恢复与呈现/音频（5 项）

| 编号 | 精确位置 | 问题描述与复现路径 | 零冲突修复方案 |
| :--- | :--- | :--- | :--- |
| **P1-1** | `godot/core_cs/SaveSlotStore.cs:300-315`（尤其 `:307`）<br>`godot/core_cs/GameSession.cs:860-871` | **手动存档覆写 `System.json` `var[626]` 导致跨周目/通关标记降级**：已通关/高进度玩家读早期档或开新周目（`var[531]==0`）后手动存档，`SyncSystemSlotMarkers` 用覆盖式 `WriteSaveAddress` 将 `System.json` `var[626]` 覆写为 `0`，且未同步 `var[550, 503, 300, 80..87, 324..328]` 跨周目持久变量。 | 对齐 `RetailSaveTransfer.SyncSystemMarkers`，将 `SaveSlotStore.cs:307` 改为 `MergeMaxSaveVar(systemState, 626, _vm.Vm.Vars.Get(531))`，并对 `550, 503, 300, 80..87, 324..328` 执行单调递增合并（零值不覆写、高值保留），在 `SaveLoadTest.cs` 补防降级回归用例（零破坏 `D-84` 与 Oracle）。 |
| **P1-2** | `godot/core_cs/GameSession.cs:937-949, 1000-1057`（`:1002, :1048`） | **故障态直接读档必失败且滞留空地图**：VM 命中未实现 opcode 锁存 `FaultReason` 后，若未先 `Rebuild()` 直接调用 `LoadGame()` / `LoadGameFromSlot()`，`ApplyLoadedState` 清空了 `_map` 却未调用 `_vm.ResetDiagnostics()`，行 `1048` 仍命中旧故障并返回 `false`（且 `rollback == null`），导致会话卡死在空地图。 | 在 `GameSession.ApplyLoadedState`（`:1002`）`_vm.StopAll();` 之后立即补 `_vm.ResetDiagnostics();`，并在 `SaveLoadTest.cs` 补故障态直读恢复测试。 |
| **P1-3** | `godot/presentation_gd/PlayOverlays.gd:770-778`<br>`godot/presentation_gd/GameRoot.gd:2878-2884` | **iOS 故障弹窗点击「隐藏（返回键重开）」后永久软锁**：iOS 没有系统返回键也没有 `Esc`/`F12`，用户点隐藏后主循环处于故障冻结态且无任何界面入口可重新唤出恢复弹窗。 | 在 `OS.has_feature("ios")` 下隐藏 `_fault_close_button`（强制用户选择「恢复最近存档」或「返回标题」），或在隐藏后于屏幕顶部显示可点击的浮动恢复横幅按钮。 |
| **P1-4** | `godot/presentation_gd/PlayOverlays.gd:629-656` | **`close_non_fault_modals()` 导致后续外部导入批次永久死锁**：触发故障或强制关闭非故障模态时，`close_non_fault_modals()` 直接关闭传档弹窗却未发出关闭/ACK 回调清理 `GameRoot._active_import_batch_id`，也未重置 `_android_export_in_flight`，此后 `GameRoot._can_present_pending_import_batch()` 永久返回 `false`。 | 在 `close_non_fault_modals()` 重置 `_android_export_in_flight = false` 并触发暂存清理，若之前 `_transfer_open` 为真则发射 `save_transfer_closed`（或由 `GameRoot` 同步清空 `_active_import_batch_id`）。 |
| **P1-5** | `godot/presentation_gd/AudioManager.gd:295-324` | **移动端切后台前遇系统音频中断会导致回前台永久静音（`needs-runtime`）**：iOS/Android 来电、语音通知或切换音频设备时，系统音频中断可能先于 `APPLICATION_PAUSED` 暂停播放器；此时 `pause_for_background()` 见 `player.playing == false` 便将 `_paused_playing[channel] = false`，回前台后 BGM/BGS 永不恢复。 | 在 `pause_for_background()` 中改为只要 `not _tracks[channel].is_empty() and player.stream != null` 且并非主动停止（`player.playing or player.stream_paused` 或曲目状态为激活）就记录 `_paused_playing[channel] = true` 并保存位置，确保切回前台必恢复播放。 |

### 3.2 工具链、跨端打包与 CI 覆盖（6 项）

| 编号 | 精确位置 | 问题描述 | 修复方案 |
| :--- | :--- | :--- | :--- |
| **P1-6** | `tools/package_release.sh:434-463`<br>`tools/package_android.sh:684-710`<br>`tools/mobile/ios_inject_data.py:307-322` | **三端 `copy` 模式下 `work/all/SystemFile/` 合并行为不一致**：Windows 无论是否开启 `--lossless`/`--slim` 都会合入 `SystemFile/`，但 Android/iOS 在 `copy` 模式下跳过，可能导致移动端产物缺最新系统素材。 | 三端在 `copy` 模式统一合入 `SystemFile/` 覆盖层，或发包前校验 `media.pak` 已覆盖全部 `SystemFile/` 文件。 |
| **P1-7** | `.github/workflows/ci.yml:58-66`<br>`converter/tests/test_oracle_trace.py:5` | **CI 漏跑 `test_release_tui.py` 与 `converter/tests/`**：且 `test_oracle_trace.py` 隐式 `import pytest` 导致标准 `unittest discover` 报 `ModuleNotFoundError`。 | 将 `test_oracle_trace.py` 改为标准 `unittest`（与同目录其余 4 个测试一致），并在 `ci.yml` 补充执行 `test_release_tui.py` 与 `converter/tests`。 |
| **P1-8** | `tools/mobile/github_ios_ci.py:742, 782, 816`<br>`.github/workflows/custom-templates.yml:27, 164, 277` | **iOS 定制模板触发超时被 CLI 截断为 60 分钟**：Workflow 上限为 90 分钟，但 CLI `--timeout` 默认 3600s 覆盖了函数默认 5400s，冷缓存编译超 60 分钟会误判超时。 | `--timeout` 默认改 `None`，`--trigger-templates` 回落 `5400`，`--trigger` 回落 `3600`。 |
| **P1-9** | `tools/release_audit.py:292-329` | **`--repo-scan` 漏扫 `godot/platform/`**：未包含 `"godot/platform/"` 前缀及 `.mm`/`.m`/`.h` 后缀，2016 行 iOS 原生代码未纳入隐私扫描。 | 将 `"godot/platform/"` 加入 `include_prefixes`，将 `.mm`/`.m`/`.h` 加入 `text_exts`。 |
| **P1-10** | `tools/package_release.sh:354`<br>`tools/package_ios.sh:283`<br>`tools/package_android.sh:863` | **Windows / iOS 导出日志错误检测正则落后于 Android**：缺少 `ERROR: Project export for preset\|ERROR: 导出:\|BUILD FAILED` 拦截。 | 统一收拢至 `tools/run_godot_headless.py:29-37` 的 `EXPORT_FATAL_PATTERNS` 并同步三端脚本。 |
| **P1-11** | `tools/mobile/env_check.py:53-54, 119-163, 298-317`<br>`tools/toolchain_env.py:198-199` | **Git Bash 路径与多 .NET SDK 探测漂移**：`ANDROID_HOME`/`JAVA_HOME` 未经 `msys_to_native_path`；外部已设 `.NET 8` `DOTNET_ROOT` 时探测 `.NET 9` 会继承错根目录；`--target android` 误用通用 `find_dotnet_bin()` 而非 `min_major=9`；未预检 Android Plugin 所需 `platforms/android-36` 与 `build-tools/36.1.0`（`needs-runtime`）。 | 统一 `msys_to_native_path` 规范路径、按实际 `dotnet_bin` 父目录强制设置子进程 `DOTNET_ROOT`、Android 体检改用 `find_dotnet_by_major(min_major=9)` 并补充 SDK 36 / Build-Tools 36.1.0 检查。 |

---

## 四、可顺手收口的 P2 清单（共 11 项）

| 编号 | 精确位置 | 简述与建议 |
| :--- | :--- | :--- |
| **P2-1** | `godot/core_cs/GameSession.cs:286-315` | `StartTitle()` 未重置 `_autoEvents`（仅在 `StartTitle()` 补 `_autoEvents = null;`，严禁改 `StartNewGameNow()` 以守住 `CE 38` Oracle 契约）。 |
| **P2-2** | `godot/presentation_gd/DisplayAndHotkeyPrefs.gd:381-388` | `poll_safe_area_and_title_fps()` 绕过 `GameRoot._apply_safe_area()`，刘海/挖孔旋转时底部安全区可能陈旧；改为统一走 `_apply_safe_area()`。 |
| **P2-3** | `godot/presentation/MediaPakReader.cs:31-33, 624-664` | 主线程单并发却常驻 `2×16 MiB` LOH 池且 Android 切后台未清池（逼近 iOS 120 MB 红线）；将移动端池上限收敛为 1 槽并在后台 `TrimManagedMemory` 清池。 |
| **P2-4** | `godot/presentation_gd/PlayOverlays.gd:419-440` | `_handle_modal_touch_scroll()` 缺同 `finger index` 重入自愈（若系统丢失上次抬手事件会导致后续单指拖拽失效）；按下时若 `touch.index == _touch_scroll_finger` 先复位再重捕。 |
| **P2-5** | `godot/presentation_gd/PlayOverlays.gd:2747-2754, 2979-2984` | `DisplayServer.file_dialog_show` 异步回调未校验 `_transfer_open`，弹窗已关闭后回传路径可能误触发导入/导出；在回调首行校验 `if not _transfer_open: return`。 |
| **P2-6** | `tools/package_android.sh:946-978` | `aapt2 dump xmltree` 门禁补齐 `D-120` 记载的 `ShareTrampolineActivity` 禁止声明 `android:screenOrientation` 校验。 |
| **P2-7** | `tools/package_ios.sh:59-80, 186` | `PRESET_BAK` 迁至 `work/out/`（避免中断污染 `dist/ios/`），并补齐 `--media-pak` 参数对齐另外两端。 |
| **P2-8** | `tools/package_android.sh:728` vs `tools/release_tui.py:728-731` | 统一 `--debug` 缺失图标时的警告/拦截口径。 |
| **P2-9** | `tools/package_release.sh:262`, `package_ios.sh:253` vs `package_android.sh:840` | 统一预编译配置参数为 `-c ExportRelease`。 |
| **P2-10** | `tools/release_tui.py:1606-1607` | Android APK 图标校验同时兼容 `.webp` 与 `.png`。 |
| **P2-11** | `converter/convert.bat:23-30` | 复用 `tools/release_packager.bat:15-56` 的 Python 3.10+ 探测与 Windows Store 空壳过滤逻辑。 |

---

## 五、工具链与全仓文档疏通整理方案

### 5.1 工具链疏通（`tools/`）

1. **清理废弃项**：删除已标废弃且零调用的 `tools/copyright_audit.py`（`tools/README.md:17`）；清理 `.gitignore:52-53` 已移除的 `/tools/smoke/target/` 与 `/tools/wgpusmoke/target/`；将脱离现行打包链的 `tools/env.sh`、`env.ps1`、`setpath.ps1` 归档至 `tools/dev/` 或注明仅用于离线工具。
2. **消除脚本重复**：将三端重复 3–4 份的 `to_posix_path()`、`to_win_path()` 与临时 `Lwsmf.sln` 启停逻辑抽取为 `tools/lib_release_common.sh`；让 `tools/run_godot_test.py:36-60` 直接复用 `tools/toolchain_env.py`。
3. **补全 `tools/README.md` 索引**：补录 8 个漏登顶层文件（`toolchain_env.py`、`run_godot_headless.py`、`run_godot_test.py`、`check_mobile_env.sh`、`inject_ios_data.sh`、`sync_boot_assets.py`、`test_release_tui.py`、`test_hd_tools.py`）以及 `tools/mobile/`、`tools/templates/`、`tools/installer/` 子模块说明，并写明 `sync_boot_assets.py` 与 `sync_release_icons.py` 的职责边界。

### 5.2 全仓文档修复与整理（扫描 283 份 `.md`，检出 72 处真实死链）

1. **优先修复 23 处现行文档死链 + 12 处里程碑死链**（并加固 `tools/lint_decisions.py:75` 扩展至全仓现行 Markdown，排除 `docs/archive/`）：
   - `docs/plans/PLAN.md:6-10, 38`（6 处 `docs/godot/...` → `../godot/...`，或整体迁入 `docs/archive/`）；
   - `docs/release/TOOLING.md:197-203`（8 处补 `../plans/` / `../engine/` / `../` 前缀）；
   - `docs/guide/README.md:11-15`（5 处被 `.gitignore` 隔离的本地路径改纯文本）与 `docs/research/TRANSLATION_DUAL_TRACK.md:3`（1 处）；
   - `docs/ARCHITECTURE.md:584`（→ `release/TOOLING.md`）、`docs/engine/TEXT_SPEC.md:3`（→ `../../crates/...`）、`docs/research/README.md:13`（→ `../milestones/HANDOFF_M13.md`）；
   - `docs/milestones/HANDOFF_M3..M13.md:3` 等 12 处 `godot/README.md` → `../../godot/README.md`。
2. **修正 6 处事实错误与版本号/决策口径漂移**：
   - **版本号与变更日志**：统一全仓版本号为 `0.1.0`（消除 `CHANGELOG.md:22` `[0.5.0]` 与 `README.md:11` `M5 Preview` 分裂），在 `CHANGELOG.md` 补齐 11-28 至 12-03 的 `D-105..D-122` 变更；
   - **按键错误**：修正 `README.md:51` 与 `README_EN.md:51` 将 `空格 / Space` 误写为取消键的错误（代码 `InputRouter.gd:181-182` 中 `Space` 是确认键，取消键为 `右键 / Esc / X / Backspace`）；
   - **不存在脚本与英文误译**：修正 `CONTRIBUTING.md:45` 不存在的 `converter/main.py` → `python -m converter all`（并修正 `:12` `C# 8.0` → `C# 12`）；修正 `README_EN.md:141-150` 旧包名与 `non-ASCII folder` 反向误译（应为 `ASCII-only path`）；
   - **决策范围与构建依赖**：同步 `README.md:106, 196`、`README_EN.md:106, 187`、`docs/godot/README.md:14`、`docs/godot/RELEASE.md:9` 至 `D-01..D-122`；在构建前置条件补齐 Android `.NET 9 SDK`、Python `pillow`/`numpy`/`scons` 与 iOS `dotnet workload install ios`；
   - **统一对外素材口径**：对齐 `README.md:148-155` 与 `docs/godot/RELEASE.md:13`（明确区分“源码仓纯净构建”与“成品发行包解压即玩”）；重写过时的 `godot/README.md`（去除裸跑 `--headless` 示范，改用 `run_godot_test.py` / `godot_check.sh`）。
3. **归档精简与发版必备补齐**：
   - 将 `docs/plans/PLAN.md`、`docs/godot/PRE_RELEASE_ORCHESTRATOR_AUDIT.md`、`docs/godot/audit/GEMINI_AUDIT_AND_PLAN_2026-11-14.md`、`docs/reviews/lwsmf_orchestrator_pre_release_tasklist.md` 移入 `docs/archive/`；将 `M0/M1/M5_HANDOFF.md` 迁入 `docs/godot/handoffs/`；精简 `docs/README.md:101-171` 仅留近期 Top 5 并指向 `docs/reviews/README.md`；
   - 补齐 3 份发版文档：① 玩家侧 `docs/release/RELEASE_NOTES_0.1.0.md`；② 跨端存档导入导出与局域网传档指南 `docs/release/SAVE_TRANSFER_GUIDE.md`；③ `converter/README.md`。

---

## 六、建议发版前执行顺序

1. **第一批（必做，解除发版阻断）**：修复 **P0-1**（`VmController.IsForegroundBusy` + 冻结超时保护）、**P0-2**（`release_audit.py` 去明文 PII）、**P0-3**（`package_android.sh` 残留模板刷新 + 分离密码签名 + `.gitignore`）以及 **`save1自动存档` 局部内边距微调**。
2. **第二批（强烈建议，防线上卡死/丢进度）**：修复 **P1-1..P1-5**（`System.json` 单调合并、故障直读清错、iOS 故障弹窗防软锁、`close_non_fault_modals` 清导入锁、移动端切后台音频恢复）与 **P1-6..P1-11**（三端 `SystemFile/` 对齐、CI 补测、iOS 超时、`release_audit` 扫 `platform/`）。
3. **第三批（发版收口）**：按 §5 完成文档死链修复、版本号/`CHANGELOG`/按键说明修正、工具链清理与玩家侧发版说明补齐，最后跑通全套自动化门禁（`dotnet build -c Release`、双模式 `tools/godot_check.sh`、`lint_decisions.py`、`release_audit.py --repo-scan`、全部 Python `unittest`）即可正式发版。
