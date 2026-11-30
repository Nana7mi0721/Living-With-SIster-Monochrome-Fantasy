# LWSMF（基线 `4eeca0f7`）全仓深度代码审查与 `release_packager.bat` 升级优化方案（历史冲突校验版）

- **审查基线**：`4eeca0f78f8e499dc7b19354fd31e9a61de80da5`（含 `D-111` 收口）
- **审查范围**：`godot/core_cs/`、`godot/presentation/`、`godot/platform/ios/`、`godot/presentation_gd/`、`tools/`（重点专项：`release_packager.bat` / `release_tui.py` 与三端发包链路）及 `.github/workflows/`
- **历史文档交叉核验范围**：`docs/godot/DECISIONS.md`（`D-01..D-111`）、`docs/reviews/*.md`（含 `59268ac`、`89fc8f5`、`8e0a98d1`、`dfc5e89c`、`c571da01`、`db8d6491`、`81d01390` 及 `MOB-01..04` / `G-01..G-08` 报告）、`docs/release/MOBILE_PACKAGING.md`、`docs/godot/RELEASE.md` 及核心回归单测（`SaveLoadTest.cs`、`GameRootTest.gd`、`MapRuntimeTest.cs`、`test_mobile_tools.py`）。
- **验证边界**：静态审查无法覆盖的真机/CI 运行时行为均标注 `needs-runtime`。

---

## 零、历史决策 / Review / 单测冲突核验与剔除清单

在定稿前已对初版全部条目逐一对照历史文档与既有回归测试，**主动剔除 2 项冲突条目、收窄 6 项边界护栏**，确保落地零回归：

| 处置 | 对应条目 | 冲突的历史决策 / Review / 单测依据 | 最终无冲突口径 |
| --- | --- | --- | --- |
| **已剔除** | 原 `CORE-P1-3`（`SaveCodec.Validate` 拦截缺失 `WaitChild`） | `acceptance_audit_89fc8f5_remediation` (`P2-11`)、`deep_audit_8e0a98d1` **红线 4**、`SaveLoadTest.cs:588-598` | 保留既有契约：仅拦截 `WaitChild <= 0 \|\| WaitChild == Id`，缺失目标由读档后 `ClearMissingChildWaits()` 释放 |
| **已剔除** | 原 `CORE-P2`（`SaveMigrator.cs:192` 将 `audio.Tempo <= 0` 归一） | `full_static_audit_59268ac` (`P2-11`)、`D-82` | 保留既有契约：仅将 `Tempo == 0` 归一为 `100`，负数必须由 `SaveCodec.Validate` 拒载以触发 `.bak` 回退 |
| **已剔除** | 初筛 `emulate_mouse_from_touch=true` | `MOB-02`（`lwsmf_mobile_4issues_remediation`）、`D-99` | 严格保持 `godot/project.godot:45` `pointing/emulate_mouse_from_touch=false` 不变 |
| **已收窄** | `GD-P1-4`（`_can_use_low_processor_mode` 与 `MessageWindow` 光标） | `D-86`（光标离散化省电）、`D-110`（静态菜单/选项省电）、`GameRootTest.gd:2606-2641` | **禁止**加入笼统的 `vm.IsForegroundBusy()`；仅补检活跃音频淡变/延迟 SE、Toast 与启动淡出；光标仅在多帧精灵表且对话框打开时对齐 8 Hz |
| **已收窄** | `BRIDGE-P0-1`（`WindowIcons.cs`） | `D-97`（任务栏/角标分离）、`D-101`（`GCLP_HICON` 类图标回退）、`review_dfc5e89c` (`P1-5`) | 保留 `D-97`/`D-101` 全部图标写入路径，**仅**修复 `root != hwnd` 同 `WNDCLASS` 重复捕获自覆写与加 `_gate` 锁 |
| **已收窄** | `BRIDGE-P1-5`（`TerrainBridge` 基类） | `MapRuntimeTest.cs:395`（依赖 `Godot.Node.Name` 属性） | 若迁 `RefCounted` 须同步改 `MapLayer.gd:73` 与 `MapRuntimeTest.cs:395`；或保留 `Node` 仅补 `ResetState()` 与异常兜底 |
| **已收窄** | `BRIDGE-P2-1`（`IosFilePickerBridge._emptyResult`） | `D-110` (`P2-1` 60Hz 轮询零分配) | 保留 `_emptyResult` 复用，不回退为 `new Dictionary()`，仅在返回前防御性检查 `if (_emptyResult.Count > 0) _emptyResult.Clear()` |
| **已收窄** | `GD-P1-1`（`POINTER_HOLD` 与战斗悬停） | `MOB-01`（12 帧 `POINTER_HOLD`）、`D-99`、`D-105`/`D-108`、`D-110` (`UX-P1-7` 18ms 震动) | 保留 12 帧 `POINTER_HOLD` 与 18ms 震动，仅在战斗态追加 `not is_battle_touch_hover_only(hover_position)` 门禁，拖动取消后转 `HOVER_DRAG` |
| **已对齐** | `TOOL-P1-1`（`sync_release_icons.py --platform`） | `D-92` / `D-100` / `D-101`、`test_mobile_tools.py`（默认 14 项输出断言） | `--platform` 默认值保持 `all` 100% 向后兼容，仅在移动端脚本显式传 `android`/`ios` |

---

## 一、全仓审查总览与风险分级（冲突校验后）

| 层级 | P0（阻断 / 坏档 / UAF / 锁死） | P1（高危 / 泄漏 / 事务 / 路径） | P2（边界 / 体验 / 维护） |
| --- | :---: | :---: | :---: |
| **C# 核心层** (`godot/core_cs/`) | 3 | 4 | 5 |
| **C# 桥接与 iOS 原生层** (`godot/presentation/`, `godot/platform/ios/`) | 2 | 5 | 6 |
| **GDScript 表现层** (`godot/presentation_gd/`) | 2 | 5 | 6 |
| **发包工具链与 CI** (`tools/`, `.github/workflows/`) | 4 | 8 | 11 |
| **合计** | **11** | **22** | **28** |

---

## 二、全仓深度代码审查缺陷与根治方案（面向本地开发 Agent）

### 2.1 P0 级缺陷（必须优先根治）

#### [CORE-P0-1] 保存未隔离公共事件与地图事件命名空间，Map Event #14 活跃时写出不可读坏档
- **位置**：`godot/core_cs/GameSession.cs:689-702, 784-812`；`godot/core_cs/SaveCodec.cs:445`
- **符号**：`GameSession.BuildSaveState`、`GameSession.IsSaveUiEvent`、`GameSession.HasSaveUiAncestor`、`SaveCodec.Validate`
- **根因**：`IsSaveUiEvent(int eventId)` 仅判断 `eventId is 14 or 94 or 131`，未校验 `inst.Program.SelfBase == Program.CommonSelfBase`（`SavedInstance` 重载也未校验 `Kind == "ce"`）。地图事件使用独立的 `0..72` ID 空间（如 `SampleMapA` 存在 Map Event `14`）。其活跃期间存盘会被误剔除出 `state.Instances`，但 `state.MapEvents` 仍指向该 `InstanceId`，读档时 `SaveCodec.Validate`（`:445`）直接判坏档拒载。
- **根治方案**：在 `Instance` 新增一等属性 `public bool IsCommonEvent => Program.SelfBase == Program.CommonSelfBase;`（同步覆盖 `CORE-P0-2`/`P1-2`/`P1-5` 共同根因）；`IsSaveUiEvent` 严格限定公共事件域（`Instance` 判 `IsCommonEvent`，`SavedInstance` 判 `Kind == "ce"`）；并在 `BuildSaveState` 构造完 `persistedIds` 后，将 `state.MapEvents` 中不在 `persistedIds` 内的 `InstanceId` 统一置 `null`，从数据结构层守住引用完整性。

#### [CORE-P0-2] `AutoEvents` 未隔离事件域，并行地图事件与同号 CE 发生阻塞与误杀
- **位置**：`godot/core_cs/AutoEvents.cs:145-157, 223-244, 252-283`
- **符号**：`AutoEvents.RebindRunning`、`AutoEvents.CollectInstanceIndex`、`AutoEvents.Sync`
- **根因**：`RebindRunning` 与 `CollectInstanceIndex` 仅按 `inst.IsParallel` 和 `inst.EventId` 索引，未过滤 `!inst.IsCommonEvent`。由于 `D-76` 为并行地图事件置 `IsParallel = true`，与 `AutoEvents` 中 CE 同号的并行地图事件会导致同号 CE 被误判 `alive`、条件为假时被 `vm.StopInstance` 误杀，或读档误绑 `_running[ev.Id]`。
- **根治方案**：在 `RebindRunning:152` 与 `CollectInstanceIndex:266` 入口统一跳过 `!inst.IsCommonEvent`（不触碰 `D-33` / `D-62` / `D-82` 红线）。修改后需复跑 149,655 / 989,439 步 Rust Oracle 对拍确认零漂移（`needs-runtime`）。

#### [CORE-P0-3] `LegacySaveExporter.WriteVarDb` 缺少矩阵乘积上限，异常稀疏 `DbOverlays` 可致 OOM 崩溃
- **位置**：`godot/core_cs/LegacySaveExporter.cs:624-680, 713-749`
- **符号**：`LegacySaveExporter.WriteVarDb`
- **根因**：仅逐维校验 `Row <= 100_000` 与 `Column <= 4096`，未校验稠密矩阵总单元数。单个高坐标覆盖即可触发约 `4.096 × 10^8` 次循环与 `> 1.6 GiB` 写入，在桌面与 iOS（Jetsam）上直接 OOM。
- **根治方案**：写表前用 `checked((long)rowCount * fieldCount)` 累计单表与全库单元数及预估字节数，超过安全上限（对齐 `SaveCodec.MaxSaveBytes`）时抛出 `InvalidDataException`，由上层优雅返回导出失败。

#### [BRIDGE-P0-1] Windows `WindowIcons` 共享 `WNDCLASS` 类图标自覆盖引发 HICON 悬空（UAF）
- **位置**：`godot/presentation/WindowIcons.cs:196-221, 236-245`
- **符号**：`WindowIcons.ApplyIconsAndCapture`、`WindowIcons.ApplyOneAndCapture`、`WindowIcons.RestoreWindowHandles`
- **根因**：当 `root != hwnd` 且两者属于同一 `WNDCLASS` 时，`ApplyOneAndCapture(hwnd)` 先将类图标改为新 `HICON`，紧接着 `ApplyOneAndCapture(root)` 捕获到的 `OrigClassBig`/`OrigClassSmall` 正是刚写入的新句柄。`Release()` 恢复后随即 `DestroyIcon`，在进程级 `WNDCLASS` 留下悬空句柄。同时 `WM_SETICON` 传入 `IconSmall2 (2)`（仅对 `WM_GETICON` 合法）存在自捕获 `small` 风险（`needs-runtime`）。
- **根治方案（严守 `D-97` / `D-101` / `review_dfc5e89c` P1-5）**：**保留 `D-101` 的 `GCLP_HICON`/`GCLP_HICONSM` 类图标写入与 `D-97` 任务栏大/小图标分离**，按窗口类（`GetClassNameW` / Class Atom）去重，确保每个 `WNDCLASS` 仅捕获与恢复一次原始句柄；并确保 `IconSmall2` 不会覆写或自捕获已设置的 `small` 句柄。

#### [IOS-P0-1] iOS `presentViewController` 静默失败与退场中 VC 误选导致 `sActive` 永久锁死
- **位置**：`godot/platform/ios/LwsmfIosFilePicker.mm:107-113, 230-269, 331-373, 401-422`
- **符号**：`LwsmfTopViewController`、`lwsmf_ios_present_import_picker`、`lwsmf_ios_present_export_picker`、`lwsmf_ios_poll_picker_result`
- **根因**：`LwsmfTopViewController()` 在 `presentedViewController.isBeingDismissed == YES` 时返回 `top`，此时 `top.presentedViewController` 仍非 `nil`；或切后台瞬间 `topVC.view.window == nil`。UIKit 静默放弃 `presentViewController` 且永不回调 `completion`，导致 `sActive = YES`、`sPresentationFinished = NO`，detached 兜底巡检永不触发，进程内导入/导出永久锁死并泄漏临时目录。
- **根治方案**：调用 `presentViewController` 前严格校验 `topVC.viewIfLoaded.window != nil && topVC.presentedViewController == nil && !topVC.isBeingDismissed`，不满足即 `LwsmfFinishGeneration(gen, 2, @"")` 并清 staging；调用后挂主队列 `1.2s` `dispatch_after` 守卫，若仍未置 `sPresentationFinished` 且 `!picker.isBeingPresented && picker.presentingViewController == nil`，直接结束该 generation 解除锁死（`needs-runtime` 实机验证）。

#### [GD-P0-1] Android Scoped Storage `content://` URI 导出路径直接传入 `DirAccess`/`ZIPPacker`/C# `System.IO`，必然失败 `[needs-runtime]`
- **位置**：`godot/presentation_gd/PlayOverlays.gd:2037-2048, 2197, 2200-2249, 2384-2389`；`godot/presentation_gd/SaveTransferArchive.gd:12-33, 432-464`
- **符号**：`PlayOverlays._execute_single_export`、`PlayOverlays._execute_all_export`、`SaveTransferArchive.export_saves_zip`、`SaveTransferArchive.write_bytes_atomic`
- **根因**：导入路径已对 `content://` 做 `stage_uri_to_temp_file` 暂存，但导出路径缺少对称中转。Android 11+ SAF `ACTION_CREATE_DOCUMENT` 返回 `content://...` URI，直接交给 C# `System.IO` 或 `DirAccess.rename_absolute` / `ZIPPacker.open(dest + ".tmp")` 必然失败。
- **根治方案**：在 `SaveTransferArchive` 新增 `commit_staged_file_to_uri(staged_abs: String, dest_uri: String) -> bool`。导出目标以 `content://` 开头时，统一先导出至 `user://cache/transfer/` 临时文件，再用 `FileAccess.open(dest_uri, FileAccess.WRITE)` 分块流式写入并清理临时文件。

#### [GD-P0-2] `inspect_save_zip` 全量解压后再校验体积（Zip Bomb OOM），且非 ZIP 单文件无大小限制
- **位置**：`godot/presentation_gd/SaveTransferArchive.gd:515-522, 769-773, 918, 1298, 1337`
- **符号**：`SaveTransferArchive.inspect_save_zip`、`inspect_import_file`、`apply_single_import_to_slot`、`apply_system_import`
- **根因**：`inspect_save_zip:515` 先执行 `reader.read_file(entry_name)` 将整条解压进内存，随后才校验 `32 MiB`/`256 MiB` 上限；桌面单文件导入直接 `get_file_as_string`/`get_file_as_bytes` 亦无长度上限。
- **根治方案**：在 `read_file()` 前解析 ZIP Central Directory（或调用引擎未压缩体积接口，`needs-runtime` 核实 Godot 4.7 API）预检单条目与总未压缩字节；`inspect_import_file` 入口对非 ZIP 单文件统一校验 `0 < length <= SAVE_ARCHIVE_MAX_ENTRY_BYTES`。

#### [TOOL-P0-1] `release_packager.bat` 未启用延迟变量展开，退出码恒为 `0` 且 `py` 回退分支永久失效
- **位置**：`tools/release_packager.bat:2, 8-21, 24`
- **根因**：未启用 `EnableDelayedExpansion`，`if %errorlevel%==0 (...) else (...)` 复合块解析时 `%errorlevel%` 已被展开为 `where python` 的返回值：成功分支中 `set "RC=%errorlevel%"` 恒为 `0`（失败不 `pause` 直接闪退）；失败分支中 `if %errorlevel%==0` 恒为 `if 1==0`（`py -3` 永远无法命中）；且未过滤 WindowsApps Store 空壳 `python.exe`（`needs-runtime`）。
- **根治方案**：改为 `setlocal EnableExtensions EnableDelayedExpansion` + 扁平标签跳转，按 `PYTHON_BIN` → `python` → `py -3` → `python3` 顺序实测 `sys.version_info >= (3, 10)`，对 `pushd "%ROOT%"` 做错误检查并用 `!errorlevel!` 捕获真实退出码。

#### [TOOL-P0-2] `release_tui.py` 在 Android Debug 模式下误传 Release 定制模板，违背 D-106 契约
- **位置**：`tools/release_tui.py:580-586`（对照 `tools/package_android.sh:193, 379`）
- **根因**：`android_release.apk` 为 `target=template_release` 模板，`package_android.sh:193` 明确仅在 `BUILD_MODE=release` 自动拾取；但 `release_tui.py:580` 未判 `cfg.android_mode`（默认 `"debug"`），只要本地存在该文件就传 `--template` 写入 `custom_template/debug`（`needs-runtime`）。
- **根治方案**：`release_tui.py:580` 仅在 `cfg.android_mode == "release" and cfg.use_custom_templates` 时传 `--template`；`package_android.sh:189` 增加 Debug 模式传入 release 模板的防御拒止/强告警。

#### [TOOL-P0-3] `D-111` 新增的 `ios-unsigned.yml` `use_custom_template` 开关未在 `github_ios_ci.py` 与 `release_tui.py` 透传
- **位置**：`tools/mobile/github_ios_ci.py:371-376, 521-534, 580-593`；`tools/release_tui.py:937-955`
- **根因**：`dispatch_workflow()` 硬编码仅发 `{"version": version}`，忽略用户在 TUI 关闭定制模板或 CLI 传 `--official-templates` 的选择。
- **根治方案**：`github_ios_ci.py` 新增 `use_custom_template: bool = True` 与 `--official-template` CLI 参数并写入 `inputs.use_custom_template`；`release_tui.py` 的 `acquire_ios_ipa_via_ci()` 按 `cfg.use_custom_templates` 自动透传。

#### [TOOL-P0-4] 单选 iOS 打包缺 `icon_mobile.jpg` 时跳过交互确认直接硬阻塞
- **位置**：`tools/release_tui.py:670-671, 1072-1086`
- **根因**：`execute_targets():1072` 仅对 `windows`/`android` 提供缺 `_publish` 时的占位确认，漏掉 `"ios"`。
- **根治方案**：结合 `[TOOL-P1-1]` 按平台校验 `_publish`，统一三端缺母版时的交互确认策略。

---

### 2.2 P1 级缺陷（高优先级整改）

| 编号 | 位置与符号 | 根因摘要 | 无冲突根治方案 |
| --- | --- | --- | --- |
| **CORE-P1-1** | `godot/core_cs/RetailSaveTransfer.cs:844-870, 1168-1192` (`ImportHboxBundleToSaveDir`, `WriteImportedSlotAndSyncSystem`) | 批量写盘与 `save_NN.json`+`System.json` 联动写盘中途 I/O 失败无回滚，遗留半写入脏槽位 | 在 `core_cs` 抽象统一 `SaveBatchTransaction`（先快照/写 `.stage.<guid>` 再原子提交，失败逆序回滚并 `InvalidateSaveCache()`） |
| **CORE-P1-2** | `godot/core_cs/EventVm.Opcodes.Data.cs:454-466`; `SaveSlotStore.cs:399-421, 462-483` (`SaveOp`, `FindSelfBank`, `WriteSaveAddress`) | `op221`/`op222` 未携带 `OwnerIsCommon`，`0..72` 公共事件 `SelfVar` 串读/串写进 `SelfVars` | `SaveOp` 新增 `OwnerIsCommon`，`FindSelfBank`/`WriteSaveAddress` 严格按事件域分库读写 |
| **CORE-P1-3** | `godot/core_cs/SaveFormatAdapters.cs:867-879, 1024-1027, 1812-1840` (`ImportSlotJson`, `ExtractHboxAudio`) | `OpaquePayloadBase64` 按原始 8 MiB 判限，Base64 膨胀后超限导致整档拒载；BGS 写死 `BGM/` 且超 260 字符拒载整档 | 为模板设独立上限（如 5 MiB，超限置 `null` 记 `LossManifest`）；BGS 按 `channel==1` 映射实际目录（`needs-runtime` 核对）并跳过超长音轨记 Warning |
| **CORE-P1-4** | `godot/core_cs/GameSession.cs:891-897`; `EventVm.cs:96, 162, 193, 574, 717` (`RefreshSaveUiForSlot`, `_saveUi131Count`) | 反向循环调 `StopInstance` 缺索引钳制存在越界风险，且 `_saveUi131Count` 未判 `IsCommonEvent` | 在 `EventVm` 提供 `StopCommonEvents(int)` 与 `HasCommonEvent(int)`，`_saveUi131Count` 仅统计 `IsCommonEvent && EventId == 131` |
| **BRIDGE-P1-1** | `godot/presentation/WindowIcons.cs:69-92, 144-186, 293-298` (`Apply`, `Refresh`, `Dispose`) | `Refresh` 未校验 `hwnd`/`RootWindow` 变更、与 `Release` 存在无锁 TOCTOU 竞态、Finalizer 跳过 `IsWindow` 直接 `DestroyIcon` | 引入实例 `_gate` 锁串行化操作；`Refresh`/`Apply` 校验 `Target` 与 `Root` 一致性；Finalizer 仅在 `!IsWindow` 时安全销毁 `HICON` |
| **BRIDGE-P1-2** | `godot/platform/ios/LwsmfIosFilePicker.mm:156-193, 209-221, 377-422` (`didPickDocumentsAtURLs`, `lwsmf_ios_poll_picker_result`) | 主线程同步 `copyItemAtURL` 且 `UTTypeItem` 涵盖目录/大文件有 Watchdog 风险（`needs-runtime`）；缓冲溢出或面板关闭后泄漏 `Lwsmf-import-*`；`detached` 未排 `isBeingDismissed` | 校验 `isFileURL`/`!isDirectory`/`<=256 MiB` 后派发后台队列拷贝；独立追踪 `sPendingImportDir` 在溢出/覆写/关闭时清理；`detached` 增 `!isBeingDismissed` 与连续 2 次确认 |
| **BRIDGE-P1-3** | `godot/presentation/MediaPakReader.cs:443-571` (`ReadImage`, `ReadAudioStream`, `TryReadPooledEntryLocked`) | 非 I/O 异常泄漏 `ArrayPool` 缓冲；`_gate` 持锁覆盖 XOR/CRC 与编解码；WAV `span.ToArray()` 与 `>1 MiB` `ArrayPool.Shared` 仍落 LOH（`needs-runtime`） | `try/finally` 所有权转移归还缓冲；`_gate` 仅包文件定位与读取；对大 BGM 使用受限大块池或核实 Godot 4.7 Span 重载 |
| **BRIDGE-P1-4** | `godot/presentation/MediaPakReader.cs:90-177, 209-216` (`GodotFileAccessStream.ReadExactly`, `Dispose`) | Android `res://` 64KB 分块每块封送新 `byte[]` 致大音频高 GC 抖动（`needs-runtime`）；`Dispose(false)` 延迟关句柄 | 调大分块（256–512 KB）并删死方法 `ReadBytes`；收口句柄释放 |
| **BRIDGE-P1-5** | `godot/presentation/VmController.cs:148-151, 521-588, 665-668, 1161-1181`; `GameSessionController.cs:92-116, 180-356, 407-429`; `TerrainBridge.cs:14, 25-83` | `Vm.Host` 仅在 `_Ready` 绑定；`Rebuild()` 未清故障态/旧实例；`_pictureQueue` 无上限；`TerrainBridge` 未捕加载异常且 `LoadForMap` 残留元数据；`GameSessionController` 跨边界缺异常兜底与 `Variant.Type.Int` 校验 | 构造期绑定 `Vm.Host`；`ResetSessionState()` 全量清态；`_pictureQueue` 加容量保护；`TerrainBridge` 补 `ResetState()` 与异常兜底（若迁 `RefCounted` 须同步改 `MapLayer.gd:73` 与 `MapRuntimeTest.cs:395`）；`GameSessionController` 统一异常边界与 `Variant` 类型校验 |
| **GD-P1-1** | `godot/presentation_gd/GameRoot.gd:658-661`; `InputRouter.gd:688-690, 712-716` (`advance_frame`, `_handle_screen_drag`) | 战斗两段触控下 `pointer_hold_eligible` 未受 `is_battle_touch_hover_only` 约束可绕过悬停门禁；`POINTER_HOLD` 拖出后转 `CONSUMED` 冻结 `hover_position` | **严守 `MOB-01`（12 帧 `POINTER_HOLD`）与 `D-110`（18ms 震动）**，仅在战斗态追加 `not is_battle_touch_hover_only(hover_position)` 门禁，拖动取消后转入只更新悬停不发点击的 `HOVER_DRAG` 阶段 |
| **GD-P1-2** | `godot/presentation_gd/SaveTransferArchive.gd:12-57, 1014-1040, 1087, 1217, 1324-1347`; `PlayOverlays.gd:2457-2470` | `_snapshot_save_dir` 失败未中止导入、未检源文件打开；`apply_system_import` 无回滚；`write_*_atomic` 先删目标再重命名存在崩溃丢档窗口 | 强制检查 `snap["ok"]`、全部恢复成功才删快照、补齐 `apply_system_import` 回滚；原子写优先直接 `rename_absolute`，失败再走 `.bak` 交换 |
| **GD-P1-3** | `godot/presentation_gd/PlayOverlays.gd:483-487, 1852-1863, 1970-2014` (`close_save_transfer`, `poll_ios_file_picker`) | iOS 选择器打开期间关弹窗会提前删导出临时目录并置空 `_ios_picker_mode`，导致导出失败、目录泄漏与下次误读旧结果 | 选择器活跃时关闭弹窗改为置 `_ios_picker_mode = "abandoned"`，待原生返回结果后统一消费并清理临时目录 |
| **GD-P1-4** | `godot/presentation_gd/GameRoot.gd:469-486`; `MessageWindow.gd:241-246, 624` (`_can_use_low_processor_mode`, `cursor_layout`) | 低功耗判定漏检活跃音频淡变/延迟 SE、Toast 与启动淡出（`needs-runtime`）；多帧光标 4 Hz 重绘与 8 Hz 精灵表失步 | **严守 `D-86`/`D-110` 与 `GameRootTest.gd:2606-2641`**，不加笼统的 `vm.IsForegroundBusy()`，仅补检音频淡变/延迟 SE、Toast 与启动淡出；光标仅在多帧精灵表且对话框打开时对齐 8 Hz |
| **GD-P1-5** | `godot/presentation_gd/AudioManager.gd:34, 100-115, 207-214, 246-260, 493-506` (`_se_unloop_cache`, `pause_for_background`) | `_se_unloop_cache` 无界增长且停止播放后未清 `player.stream`，阻碍 iOS/Android 后台 `trim_to(0)` 释放音频内存 | `_se_unloop_cache` 设 LRU 上限（如 16）；新增 `trim_for_memory_pressure()` 仅清理非播放且非 `stream_paused` 的 `player.stream`（严守 `D-109`/`D-110` 后台恢复） |
| **TOOL-P1-1** | `tools/release_tui.py:644-648, 1072`; `tools/sync_release_icons.py:104-115`; `tools/package_android.sh:367` | Android 打包被 Windows 专属 `_publish`（5 项）过度阻塞，且与 `package_android.sh` Debug 自动占位回退冲突 | `sync_release_icons.py` 新增 `--platform all\|windows\|android\|ios`（**默认 `all` 保持向后兼容**），移动端脚本显式传目标平台 |
| **TOOL-P1-2** | `tools/package_release.sh:707`; `tools/package_android.sh:59` | 原生 Windows Python 在 Git Bash 下收到未 `to_win_path` 转换的 `/e/...` POSIX 路径，跨盘符必现 `FileNotFoundError`/`ModuleNotFoundError`（`needs-runtime`） | `package_release.sh:707` 补 `to_win_path`；将 `package_android.sh:142` 的 `to_win_path` 前移至 `:43` 并在 `:59` 调用 |
| **TOOL-P1-3** | `tools/release_tui.py:238-263, 744-754, 806-818` | 缺失 `custom-templates.yml` 触发/拉取入口，仪表盘漏展示 iOS 模板，CLI 缺 `--win-template`/`--android-template`/`--media-pak` | 扩展 GitHub CI 客户端支持拉取/触发三端定制模板；仪表盘与 CLI 补齐三端模板状态与路径覆盖 |
| **TOOL-P1-4** | `tools/release_tui.py:831-849, 1463-1492` | 深度体检漏接 `audit_cross_platform_assets.py`；执行命令不落盘日志且失败不自动提取 `D-111` `msbuild_log.txt` 诊断段 | 体检接入 `audit_cross_platform_assets.py`；`run_streaming_command` 改 `Popen` 实时 tee 落盘至 `work/out/release_tui_logs/` 并自动摘要失败与 `msbuild_log` |
| **TOOL-P1-5** | `tools/release_tui.py:340-349, 1068-1070` (`discover_ios_engine_ipas`) | 按路径字典序升序排序，多版本并存时静默绑定旧版 IPA | 按“匹配当前 `cfg.version` 优先 → `st_mtime` 降序”排序，交互模式展示候选列表 |
| **TOOL-P1-6** | `tools/release_tui.py:839, 966, 1494` | 未捕获 `KeyboardInterrupt`，`Ctrl+C` 可能打断子脚本 `trap cleanup` 残留脏 `export_presets.cfg`/`project.godot`（`needs-runtime`） | 捕获 `KeyboardInterrupt`，先等待子进程 5s 优雅清理，超时再 `_kill_process_tree()` 并提示检查 `git status` |
| **TOOL-P1-7** | `tools/package_ios.sh:82-85, 590-593` | `--lossless` 与 `--slim` 互斥校验滞后至 `xcodebuild` 完成后才报错 | 前移至 `:85` 参数解析结束处 |
| **TOOL-P1-8** | `.github/workflows/ios-unsigned.yml:74-86, 102-105`; `custom-templates.yml:25, 157, 265` | 混用 `github.event.inputs.*` 与 `inputs.*`（API 触发未传 `version` 时前者为空）；缓存前缀回退无日志提示 | 统一使用 `inputs.*`；构建前打印 `cache-hit` 与 `cache-matched-key` |

---

### 2.3 P2 级缺陷与结构性优化摘要

- **C# 核心层（`godot/core_cs/`）**：
  - `AtomicFileIo.cs:18, 40` 改用唯一临时名 `$"{path}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp"` 消除并发写竞态。
  - `SaveSlotStore.cs:59-73` 统一 `Path.GetFullPath` 规范化缓存键；`SaveCodec.cs:538` 放宽折行 Base64 空白估算；`SaveFormatAdapters.cs:791` 明确标记 `RPG Global` 不可导入；`GameDatabase.cs:323-348` 覆写剪枝增加 `!_engineCells`/`!_engineTexts` 守卫。
  - **性能优化**：合并 `SaveFormatRegistry.Probe` 中 Steam/DLsite 重复解密与 `ExportAllToHboxDir` 重复压缩；公开 `SaveCodec.Validate(SaveState)` 消除内存对象无意义 JSON 往返；`GameDatabase.LoadProject` 预建归一化标签字典使 `op250` 标签查询降为 $O(1)$；`LegacySaveExporter.EncodePictureText` 改用 `stackalloc`。
- **桥接与 iOS 原生层（`godot/presentation/`, `godot/platform/ios/`）**：
  - `IosFilePickerBridge.cs:18, 58, 63` 保留 `D-110` 零分配 `_emptyResult`，仅在返回前防御性检查 `if (_emptyResult.Count > 0) _emptyResult.Clear()`；`LwsmfIosFilePicker.mm:207, 273, 377` 包裹 `@autoreleasepool`、校验 `out_buf/buf_len` 并在冷启动异步清理过期临时目录（`needs-runtime`）。
  - `AppPaths.cs:22, 36` 防空基准拼接 `".."`；`MediaPakReader.cs:409, 535` 补 `Offset + Size` 越界校验；`GameSessionController.cs:360` 为 `crash.log` 加 512 KB 轮转；`VmController.cs:590` 过滤孤立 UTF-16 代理项。
  - **优化**：`WindowIcons.cs` 补 `namespace Lwsmf.Presentation` 并优先 32bpp RGBA；`VmController.FileExists` 缓存 `PackageRoot()` 且先直查 `File.Exists` 再枚举。
- **GDScript 表现层（`godot/presentation_gd/`）**：
  - `GameRoot.gd:1127-1140` 用 `nudged` 标志替代互斥 `if/elif`，防止同帧 `3200` 条件不满足时吞掉 `3202` 悬停引导；`GameRoot.gd:860-870` 消费选项页触控滑动后清当帧滚轮位。
  - `SaveTransferArchive.gd:1182-1187` 落盘原生槽位 JSON 统一小写规范化；`apply_single_import_to_slot` / `apply_system_import` 补 `_session_matches_save_dir` 守卫；`stage_uri_to_temp_file` 改按 `eof_reached()` 支持未知长度云端 `content://`（`needs-runtime`）。
  - `MessageWindow.gd:345-353` 修复底部安全区下 `clampf` 上下界倒置；`GameRoot.gd:455` 延后后台期间的 `MobileDataBootstrap` 重载至 `RESUMED`；`DisplayAndHotkeyPrefs.gd:259` 改原子写；`PictureShapes._sysgraphic_cache` 接入后台/低内存清理；清理 `PlayOverlays.gd:2390-2399` 废弃旧导出分支。
- **工具链与发包（`tools/`）**：
  - `release_tui.py:170-184` 严格排除 WSL `System32\bash.exe` 并兼容 `BASH_BIN`/MSYS2；`package_android.sh`/`postprocess_android_apk.py` 改用环境变量 `LWSMF_ANDROID_KS_PASS`/`KEY_PASS` 避免命令行密码泄露；`package_release.sh:219` 传 `--media-pak` 时跳过默认包强校验；`release_tui.py` 校验 `cfg.version` 合法字符、`save_config()` 改原子写、iOS 本地注入同步写 `SHA256SUMS.txt`、`verify_dist_artifacts()` 补 ZIP CRC 与三端哈希核验；`env_check.py:439` 更新 Pillow 必需依赖文案；菜单修复完整性兼容 `pwsh` 与 `-GrantCurrentUser` 重试；`release_audit.py:273` 兼容非 `.git` 目录。

---

## 三、`release_packager.bat` 与 `release_tui.py` 面向新代码库的系统性升级蓝图

### 3.1 目标模块分层（单一事实源）

```text
tools/
├── release_packager.bat            # UTF-8 + EnableDelayedExpansion + 真实 Python 3.10+ 探测（过滤 Store 空壳）
├── toolchain_env.py                # [新增] 共享探测层：local.env.sh / 路径互转 / Bash / Godot / .NET 8&9 / Inno / 三端模板 / 按平台 _publish
├── release_tui.py                  # TUI + CLI 编排：三端共享无损包 / 模板拉取触发 / 日志 tee + msbuild 摘要 / 优雅中断 / 全量验真
├── sync_release_icons.py           # 新增 --platform all|windows|android|ios（默认 all 保持向后兼容）
└── mobile/
    ├── github_ios_ci.py            # 透传 use_custom_template；新增 custom-templates.yml 触发与拉取能力
    ├── env_check.py                # 复用 toolchain_env；Pillow 升级为正式打包必需项
    └── postprocess_android_apk.py  # 支持 env:LWSMF_ANDROID_KS_PASS / KEY_PASS
```

### 3.2 `tools/release_packager.bat` 升级要点
1. 顶部固定 `setlocal EnableExtensions EnableDelayedExpansion`、`chcp 65001 >nul`、`set "PYTHONUTF8=1"`、`set "PYTHONIOENCODING=utf-8"`。
2. `set "ROOT=%~dp0.."` 后用 `pushd "%ROOT%" || (echo [ERROR] ... & pause & exit /b 2)` 兼容空格与中文路径。
3. 扁平标签依次探测 `%PYTHON_BIN%` → `python` → `py -3` → `python3`，每次均执行 `-c "import sys; raise SystemExit(0 if sys.version_info >= (3, 10) else 1)"` 过滤 Microsoft Store 空壳与低版本。
4. 立即以 `set "RC=!errorlevel!"` 捕获退出码，`popd` 后仅在 `!RC!` 非 `0` 时 `pause` 并 `exit /b !RC!`。

### 3.3 `tools/release_tui.py` 核心能力升级（对齐 `D-92..D-111`）
1. **一键三端共享无损 `media.pak`（提速 ~3×）**：当 `len(targets) >= 2` 且 `media_mode == "lossless"` 且未指定 `--media-pak` 时，按 `work/all/media.pak` + `work/all/SystemFile/*` 指纹缓存一次生成 `work/out/release_shared/media-lossless.pak`，Windows / Android / iOS 三端均通过 `--media-pak` 直接复用，消除 3 遍无损 WebP 重复编码并确保三端媒体逐字节一致（继续以真无损作为标准版，对齐 `docs/godot/RELEASE.md` 与 `docs/release/MOBILE_PACKAGING.md`）。
2. **三端定制模板闭环**：仪表盘补齐 `Win / Android / iOS` 三端定制模板状态与大小（显式注明 Android Debug 固定用官方模板）；新增菜单入口一键触发或拉取 `custom-templates.yml` 产物到 `work/out/templates/<plat>/`；iOS CI 触发严格透传 `use_custom_template`。
3. **CLI 参数与安全护栏补齐**：新增 `--win-template`、`--android-template`、`--media-pak`、`--android-keystore`、`--android-ks-user`、`--keep-going`、`--fetch-templates`、`--trigger-templates`；严格校验 `version` 正则及互斥选项；Keystore 密码仅走 `extra_env`（延续 `review_dfc5e89c` P1-7 零明文落盘护栏）。
4. **日志留存、D-111 诊断摘要与中断保护**：`run_streaming_command()` 改用 `Popen` 实时输出并脱敏 tee 至 `work/out/release_tui_logs/<ts>_<step>.log`；失败时自动抽取 `RUN_GODOT_HEADLESS_FAIL` 与 `=== msbuild_log diagnostics ===` 关键报错行；`Ctrl+C` 优雅等待 5s 释放子进程 `trap cleanup` 再回收进程树。
5. **深度体检与产物全量验真**：体检接入 `audit_cross_platform_assets.py`；验真补齐 Windows ZIP CRC、三端 `.sha256`/`SHA256SUMS.txt` 校验并生成 `dist/RELEASE_SUMMARY_<ver>.txt`；完整性修复兼容 `powershell.exe`/`pwsh.exe`、目标目录选择及 `-GrantCurrentUser` 重试。

---

## 四、本地开发 Agent 分阶段实施与验收门禁

1. **阶段 1（P0 止血 + 工具链跨盘符修复）**：
   - 修复 `CORE-P0-1..3`（抽 `Instance.IsCommonEvent`）、`BRIDGE-P0-1`（保 `D-97`/`D-101` 类图标并按 `WNDCLASS` 去重）、`IOS-P0-1`、`GD-P0-1..2`、`TOOL-P0-1..4`、`TOOL-P1-2`、`TOOL-P1-7`、`TOOL-P1-8`。
   - **门禁**：`dotnet build`（Debug/Release/ExportRelease + Android net9.0 `-warnaserror`）、`test_mobile_tools.py`、`test_hd_tools.py`、`lint_decisions.py`、`release_audit.py --repo-scan`、`bash -n tools/*.sh`、38 项无头门禁与 149,655/989,439 步 Rust Oracle 回归（`needs-runtime`）。
2. **阶段 2（P1 事务/内存/触控加固 + `release_packager` 升级）**：
   - 落地 `CORE-P1-1..4`、`BRIDGE-P1-1..5`、`GD-P1-1..5` 与第三章 `toolchain_env.py` / `release_tui.py` / `sync_release_icons.py --platform` / `github_ios_ci.py` 升级。
   - **门禁**：在 `test_mobile_tools.py`、`SaveImportTest`、`SaveLoadTest`、`GameRootTest`、`InputRouterTest` 补齐全部新增单测，并在 `docs/godot/DECISIONS.md` 追加新决策条目记录关键契约变更。
3. **阶段 3（P2 收口与三端实机/CI 验收 `needs-runtime`）**：
   - 完成 P2 收口；在 GitHub Actions 跑通 `ci.yml`、`custom-templates.yml` 与 `ios-unsigned.yml`（验证 `use_custom_template=true/false` 透传与缓存命中）；在 Windows 10/11（Git Bash 跨盘符 + 双击 `release_packager.bat`）、Android 11+（SAF `content://` 导出 + 战斗两段触控）与 iOS 真机（Files App 选大文件/切后台/中途关弹窗）完成最终闭环。
