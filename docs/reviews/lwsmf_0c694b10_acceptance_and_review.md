# LWSMF（提交 `0c694b10` / `D-112`）全面验收与增量深度审查报告

- **验收对象**：`0c694b10cdfd73a72126279ccddd6a8d409faa7e`（相对上一基线 `4eeca0f7` 共变更 61 个文件，含 `D-112` 与 `ios_custom_template_slot_fix_2026_11_30.md`）
- **本地静态门禁实测结果**：
  - `for f in tools/*.sh; do bash -n "$f"; done`：**8/8 通过**
  - `python3 -m compileall -q tools`：**通过**
  - `python3 tools/lint_decisions.py`：**`DECISIONS_LINT_OK`**
  - `python3 tools/release_audit.py --repo-scan`（非 `.git` 压缩包回退实测）：**`REPO_PRIVACY_AUDIT_OK leaks=0`**
  - `python3 tools/mobile/test_mobile_tools.py`：**43/43 通过**
  - `python3 tools/test_hd_tools.py`：**10/10 通过**
  - `python3 tools/test_release_tui.py`（Linux 环境）：**20 通过 / 1 跳过 / 1 报错**（`WindowsPath` 跨平台构造异常，见 `[NEW-P1-10]`）
- **总体验收结论**：上一轮冲突校验版报告中的 **11 P0 / 22 P1 / 28 P2** 及 `release_packager` 升级蓝图已基本全量落地，**全部历史红线均严格守住（零冲突）**；本次增量深审在新代码与未彻底闭环边界中共检出 **1 项新 P0、15 项 P1、11 项 P2** 需收口（静态不可覆盖项均标注 `needs-runtime`）。

---

## 一、历史红线核验总表（全部通过）

| 历史红线 | 核验位置（`0c694b10`） | 结论 |
| --- | --- | --- |
| 定制模板不禁 3D (`custom_2d_mono.py`) | `tools/templates/custom_2d_mono.py`（零改动）；`build_custom_template.py:122-138` 排除 `camera`/`visionos`/`xros` 槽位 | **通过** |
| `emulate_mouse_from_touch=false` (`MOB-02`) | `godot/project.godot:45` | **通过** |
| 12 帧 `POINTER_HOLD` + 18 ms 震动 (`MOB-01`/`D-110`) | `godot/presentation_gd/InputRouter.gd:31, 387-392` | **通过** |
| `ChoiceWindow center.y = 288.0` | `godot/presentation_gd/ChoiceWindow.gd:100-103` | **通过** |
| 仅选项页触控滑动反转、存档翻页不反转 (`D-109`) | `GameRoot.gd:872-873`；`InputRouter.gd:740-749` | **通过** |
| 低功耗模式不加笼统 `IsForegroundBusy` (`D-86`/`D-110`) | `GameRoot.gd:478-499`；`GameRootTest.gd:2606-2641` | **通过** |
| `AudioManager` 保留 `stream_paused` 后台恢复 (`D-109`/`D-110`) | `AudioManager.gd:258-264, 304-321` | **通过** |
| `SaveCodec.Validate` 保留缺失 `WaitChild` 放行 (`89fc8f5` P2-11) | `godot/core_cs/SaveCodec.cs:602-603` | **通过** |
| `SaveMigrator` 仅归一 `Tempo == 0` (`D-82`) | `godot/core_cs/SaveMigrator.cs:192` | **通过** |
| `ResumeOnChildReturn` 默认 `false` & `CE240` 不进 `ResumeOnLoad` | `EventVm.cs:41`；`AutoEvents.cs:43-48` | **通过** |
| `WindowIcons` 保留 `D-97`/`D-101` 双路径 & `IosFilePickerBridge` 零分配 `_emptyResult` | `WindowIcons.cs`；`IosFilePickerBridge.cs:18, 58, 63` | **通过** |
| `TerrainBridge` 兼容 `MapRuntimeTest.cs:395` | `TerrainBridge.cs:14` 保持 `: Godot.Node` | **通过** |
| iOS AOT 零反射 & `Inusuku` 版权元数据 | `LwsmfJsonContext.cs` 全注册；`export_presets.cfg` / `lwsmf.iss.tmpl` | **通过** (`needs-runtime`) |

---

## 二、上一轮整改清单（11 P0 / 22 P1 / 28 P2）分模块验收汇总

| 模块 | 通过 | 部分通过 / 有新引入缺陷 | 说明 |
| --- | --- | --- | --- |
| **C# 核心层** (`godot/core_cs/`) | `CORE-P0-1..3`, `CORE-P1-2..3`, 全部 `CORE-P2`, 优化 1/2/4/5 | `CORE-P1-1` (`SaveBatchTransaction`), `CORE-P1-4` (`HasEvent(131)`), 优化 3 (`ValidateSaveState`) | 见 `[NEW-P1-1..4]` |
| **C# 桥接与 iOS 原生层** (`godot/presentation/`, `godot/platform/ios/`) | `IOS-P0-1`, `BRIDGE-P1-1`, `BRIDGE-P1-4`, 全部 `BRIDGE-P2` | `BRIDGE-P0-1` (`WindowIcons`), `BRIDGE-P1-2` (`LwsmfIosFilePicker.mm`), `BRIDGE-P1-3` (`MediaPakReader`), `BRIDGE-P1-5` (`_pictureQueue`) | 见 `[NEW-P0-1]`、`[NEW-P1-5..7]` |
| **GDScript 表现层** (`godot/presentation_gd/`) | `GD-P0-1`, `GD-P1-1`, `GD-P1-4`, `GD-P1-5`, 全部 10 项 `GD-P2` | `GD-P0-2` (ZIP64 解析), `GD-P1-2` (`_commit_part_file`), `GD-P1-3` (`abandoned` 态) | 见 `[NEW-P1-8..10]` |
| **工具链与 CI** (`tools/`, `.github/workflows/`) | `TOOL-P0-1..4`, `TOOL-P1-1..5`, `TOOL-P1-7..8`, `ios_custom_template_slot_fix` 红线 | `TOOL-P1-6` (CI 子进程), `TOOL-P2` (`apksigner` 密码 / `--media-pak` 字体 / `validate_config`), `test_release_tui.py`, `ios-unsigned.yml` 缓存回退 | 见 `[NEW-P1-11..15]` |

---

## 三、新发现与未闭环缺陷整改清单（面向本地开发 Agent）

### 3.1 P0 级（1 项，必须立即修复）

#### [NEW-P0-1] iOS 导入后台拷贝期间未屏蔽 `detached` 轮询，选择文件后 ~33 ms 被误判取消并丢弃拷贝结果 `[needs-runtime]`
- **位置与符号**：`godot/platform/ios/LwsmfIosFilePicker.mm:286-337, 577-611`（`documentPicker:didPickDocumentsAtURLs:`、`lwsmf_ios_poll_picker_result`）
- **根因**：`didPickDocumentsAtURLs:` 派发 `QOS_CLASS_USER_INITIATED` 后台拷贝后立即返回，但未清零 `sActivePicker` 或标记拷贝进行中。弹窗收起后 60 Hz 轮询在 2 帧（~33 ms）内检测到 `picker.presentingViewController == nil && !picker.isBeingDismissed`，触发 `sConsecutiveDetachedTicks >= 2` 并调用 `LwsmfFinishGeneration(gen, 1, @"")` 误判取消；随后后台拷贝完成时 `LwsmfFinishGenerationWithImportDir` 返回 `NO` 并删掉刚拷贝的 `tempDir`。
- **根治方案**：在 `didPickDocumentsAtURLs:` 派发后台拷贝前，于 `@synchronized(LwsmfPickerLock())` 内立即清零 `sActivePicker = nil`、`sActiveDelegate = nil`、`sPresentingRoot = nil`、`sDismissCheckPending = NO`、`sConsecutiveDetachedTicks = 0` 并置 `sImportCopyInFlight = YES`（同时在 `presentationControllerDidDismiss:` 中若 `sImportCopyInFlight` 为真直接返回），彻底阻断拷贝期间误判取消。

---

### 3.2 P1 级（15 项，建议本轮一并闭环）

| 编号 | 模块 | 位置与符号 | 根因摘要 | 根治方案 |
| --- | --- | --- | --- | --- |
| **NEW-P1-1** | Core CS | `godot/core_cs/SaveBatchTransaction.cs:109-113, 123-136` (`Commit`, `Rollback`) | `Rollback` 吞掉恢复异常后，`finally` 仍无条件删除 `BackupPath`（`.txbak`），回滚失败会永久销毁原存档 | 在 `StagedEntry` 记录 `RollbackFailed`；`finally` 仅在提交成功或未发生回滚失败时删 `.txbak`，失败时保留备份并打日志 |
| **NEW-P1-2** | Core CS | `godot/core_cs/SaveBatchTransaction.cs:92-97` (`Commit`) | 提交阶段先 `Move(Target->Backup)` 再 `Move(Stage->Target)`，两步之间存在目标文件消失的非原子空窗 | 备份改在 stage 阶段 `File.Copy(Target, Backup, true)` 并刷盘，提交仅执行单次原子 `File.Move(Stage, Target, true)` |
| **NEW-P1-3** | Core CS | `godot/core_cs/SaveSlotStore.cs:579-603` (`ValidateSaveState`) | 跳过 JSON 序列化后丢失了总字节数 `<= SaveCodec.MaxSaveBytes`（8 MiB）与孤立 UTF-16 代理项校验，可能写出 `SaveCodec.Read` 拒载的超限档 | 复用 `SaveCodec.ToBytes(state)`（或计数 `Utf8JsonWriter`）校验 `<= MaxSaveBytes` 与严格 UTF-8，并在 `StageSave`/`Write` 直接写该 `byte[]` 避免二次序列化 |
| **NEW-P1-4** | Core CS | `EventVm.cs:94-102`; `GameSession.cs:205`; `GameSessionController.cs:84`; `GameRoot.gd:2445` | `EventVm.HasEvent(131)` 取消短路后，热路径 `GameSessionController:84` 仍调 `HasEvent(131)`，常规帧从 $O(1)$ 退化为 $O(N)$ 扫描且可被 Map Event #131 误命中 | `GameSession` 暴露 `HasCommonEvent(int)`，热路径与 `GameRoot.gd:1182, 1185, 2445, 2696` 公共事件查询统一切换为 `HasCommonEvent` |
| **NEW-P1-5** | iOS 原生 | `godot/platform/ios/LwsmfIosFilePicker.mm:201-243, 295-334` (`LwsmfValidateImportUrl`, `didPickDocumentsAtURLs`) | `asCopy:YES` 临时 URL 在 `didPickDocumentsAtURLs:` 返回后才在后台二次 `startAccessingSecurityScopedResource` + 拷贝，存在临时副本已被系统回收（`ENOENT`）或权限失效竞态 `[needs-runtime]` | 优先在主线程回调内对同卷临时文件直接 `moveItemAtURL`（微秒级原子改名）；若失败回退后台拷贝，则主线程单次持有安全作用域并移交后台 `@finally` 释放 |
| **NEW-P1-6** | Bridge | `godot/presentation/WindowIcons.cs:87-91, 239-244, 319-335` (`ApplyIconsAndCapture`, `RestoreWindowHandles`) | 共享 `WNDCLASS` 时 `HasClassCapture` 仅挂在 `Target` 上；若 `Target` 先于 `Root` 销毁，恢复跳过类图标并直接 `DestroyIcons()`，存活 `Root` 留悬空 `HICON` | 共享 `WNDCLASS` 时将类图标捕获挂到 `Root`（或独立 `SavedClassHandles`，恢复时从 `Target`/`Root` 中择一仍 `IsWindow` 的句柄执行 `SetClassLongPtrCompat`） |
| **NEW-P1-7** | Bridge | `godot/presentation/VmController.cs:526, 690-697` (`MaxPictureQueueSize`, `Picture`) | `_pictureQueue` 达 4096 时静默 `RemoveRange(0, 2048)`，会丢弃关键 `Erase`/`DelayReset`/`Draw` 建槽指令导致双侧状态永久分裂 | 溢出前按槽位 `Number` 合并无延迟覆盖命令；仍超限时 `GD.PushWarning` 并基于 C# 权威 `_pictures` 触发全量状态重建，禁止静默截断队头 |
| **NEW-P1-8** | GDScript | `godot/presentation_gd/SaveTransferArchive.gd:12-31` (`_commit_part_file`) | `rename_absolute` 失败回退分支复用 `target_abs + ".bak"` 并在成功后删除，会静默销毁 `SaveCodec` 正式容灾备份 `save_NN.json.bak` / `System.json.bak` | 交换路径改为独立临时后缀 `"%s.swap.%d.tmp" % [target_abs, Time.get_ticks_usec()]`，严禁触碰 `.bak` |
| **NEW-P1-9** | GDScript | `godot/presentation_gd/SaveTransferArchive.gd:558-564, 591-594, 608-613` (`_preflight_zip_central_directory`) | `z64_off + 56 > eocd_pos` 与 `cd_offset + cd_size > eocd_pos` 存在 int64 加法溢出回绕；未扣 20 B Locator 区域；未检 `tail.size() != search_len`；空 ZIP 误报超 256 项 | 全部边界改减法防溢出（`z64_off > eocd_pos - 76`、`cd_size > eocd_pos - cd_offset`），校验 `tail.size() == search_len`，拆分 `cd_total <= 0` 报错，补 ZIP64 溢出单测 |
| **NEW-P1-10** | GDScript | `godot/presentation_gd/PlayOverlays.gd:1958-1967, 1982-2025` (`_reject_if_ios_picker_busy`) | `abandoned` 态下用户重开弹窗并立即点击导入/导出时未先排空原生结果，可能直接被误拒 `[needs-runtime]` | `_reject_if_ios_picker_busy()` 开头若 `_ios_picker_mode == "abandoned"` 先调一次 `poll_ios_file_picker()` 排空，排空后置空即放行 |
| **NEW-P1-11** | Tools | `tools/test_release_tui.py:48-55`; `tools/toolchain_env.py:106-124` (`find_bash_bin`) | Linux 下 mock `os.name="nt"` 时 `Path(...)` 抛 `NotImplementedError: WindowsPath` 致单测失败；`LOCALAPPDATA`/`PROGRAMFILES` 为空时会拼出相对路径误检 CWD | `find_bash_bin` 先判环境变量非空并改用 `os.path.join` + `os.path.isfile`；单测同步兼容 POSIX 宿主 |
| **NEW-P1-12** | Tools | `tools/release_tui.py:820-840, 1134-1158, 1205-1229` (`_kill_process_tree`, `acquire_*_via_ci`) | 两处 CI 子进程 `Popen` 未设 POSIX `start_new_session=True` 且缺 `finally` 关 `stdout`；超时 `os.killpg` 可抛未捕获 `PermissionError` | 补 `start_new_session=True` 与 `try/finally` 关流；`_kill_process_tree` 捕获 `(ProcessLookupError, PermissionError)` 回退 `proc.kill()` |
| **NEW-P1-13** | Tools | `tools/mobile/postprocess_android_apk.py:185-210` (`postprocess`) | 调用 `apksigner.jar` 仍使用明文 `--ks-pass=pass:...` / `--key-pass=pass:...`，密码暴露于 `java` 进程命令行 | 改用局部子进程环境变量 + `apksigner` 原生 `--ks-pass=env:...` / `--key-pass=env:...`，单测断言命令行不含 `pass:` |
| **NEW-P1-14** | Tools | `tools/package_release.sh:219, 411-431` | 传入 `--media-pak` 时 `:411` 检查 `Lolita.ttf` 仍硬编码读取 `$ROOT/work/all/media.pak`，独立预构建包会误报缺字体退出 | `:411` 改为 `PAK_WIN="$(to_win_path "${MEDIA_PAK_OPT:-$ROOT/work/all/media.pak}")"` |
| **NEW-P1-15** | CI & TUI | `.github/workflows/ios-unsigned.yml:73-86`; `tools/release_tui.py:134-149, 2055-2059, 2090-2091` | ① `ios-unsigned.yml` 保留前缀 `restore-keys` 且缺 `IOS_TEMPLATE_VERIFY_OK` 校验，存在误吃修复前 234 MB 脏缓存风险 `[needs-runtime]`；② `release_tui.py` 入口无条件 `validate_config` 导致配置文件残留失效路径时连 TUI/`--check` 都打不开，且未对路径调 `msys_to_native_path`，`--ios-ci-fetch` 会把临时 CLI 覆盖写死回配置 | ① `ios-unsigned.yml` 移除前缀 `restore-keys`（或在恢复后跑 `IOS_TEMPLATE_VERIFY_OK`，失败即删 `ios.zip` 回退官方模板）；② `validate_config` 经 `msys_to_native_path` 归一化，仅 `--build`/`--plan` 硬阻断，`:2091` 仅回写 `ios_engine_ipa` |

---

### 3.3 P2 级（11 项防御性加固）

- **Core CS**：
  1. `SaveFormatAdapters.cs:1144`：`ImportSlotJson` 省略超限模板时同步设 `OpaquePayload = templateOmitted ? null : templateBytes`（对齐 `ImportCommonJson:943`）。
  2. `LegacySaveExporter.cs:779`：`WriteVarDb` 字节估算计入 `tTexts` 实际 UTF-8 字节上界。
  3. `GameSession.cs:328-339`：`StopTitleMenuInstances()` 复用 `_vm.Vm.StopCommonEvents(WolfIds.TitleMenu)`。
- **Bridge & iOS**：
  4. `MediaPakReader.cs:485`：用惰性缓存空 `Dictionary` 替代 `AudioStreamWav.LoadFromBuffer(span, null!)` 消除每次 WAV 解码临时分配 `[needs-runtime]`。
  5. `MediaPakReader.cs:38-39, 328-333, 654-660`：`LargePoolSlots` 改为实例字段并暴露 `TrimBufferPool()` 接入低内存清理。
  6. `GameSessionController.cs:281`：`ProbeSaveFile` 异常分支改用 `JsonEncodedText.Encode(ex.Message)` 避免换行破坏 JSON。
  7. `LwsmfIosFilePicker.mm:245-277, 465-494`：导出 staging 拷贝移至后台队列，冷启动清理改为首次进入 picker 时 `dispatch_once` 异步触发 `[needs-runtime]`。
- **GDScript**：
  8. `SaveTransferArchive.gd:457-483` & `PlayOverlays.gd:2248`：`commit_staged_file_to_uri` 补 `dst.flush()` + `get_error()` 检查与非 `content://` 失败清理；单槽导出写 URI 失败时无条件覆盖 `err` 防残留旧 `LastError` `[needs-runtime]`。
  9. `GameRoot.gd:487` & `AudioManager.gd:226-238`：`_boot_splash_fading` 失效时置 `null`；`AudioManager.reset()` 停止后同步清空 `player.stream = null`。
- **Tools**：
  10. `release_packager.bat:2, 7-8, 20, 22`：`pushd "%ROOT%"` 置于 `EnableDelayedExpansion` 前防路径含 `!` 吞字符；`.exe` 直接调用避免 `call` 对含 `%` 参数二次展开 `[needs-runtime]`。
  11. `toolchain_env.py:394, 406`（`LWSMF_PUBLISH_DIR` 空串与 `msys_to_native_path`）、`github_ios_ci.py:637, 703`（`*.tmp` `try/finally` 与去重 `list_run_artifacts`）、`release_tui.py:349`（共享无损包指纹纳入 `pack_media.py` 哈希）。

---

## 四、验收闭环与 `needs-runtime` 验证清单

1. **优先修复**：`[NEW-P0-1]`（iOS 后台拷贝被 2 帧 `detached` 误杀）+ `[NEW-P1-1..15]`，补齐单测后确保 Linux 与 Windows 下 `test_mobile_tools.py`、`test_release_tui.py`、`test_hd_tools.py`、`lint_decisions.py`、`release_audit.py --repo-scan`、`dotnet build -warnaserror`、38 项无头门禁与 149,655/989,439 步 Rust Oracle 全绿。
2. **CI 实测（`needs-runtime`）**：先跑 `custom-templates.yml` 刷新带 `IOS_TEMPLATE_VERIFY_OK` 的干净 `ios.zip` 缓存，再分别以 `use_custom_template=true` 与 `false` 跑 `ios-unsigned.yml`。
3. **三端真机实测（`needs-runtime`）**：Windows 10/11（双击 `release_packager.bat`、Git Bash 跨盘符三端共享无损打包、`Ctrl+C` 清理、Setup 静默装卸）、Android 11+（SAF `content://` 单槽与批量 ZIP 导出、未知长度云端导入）、iOS 真机（Files App 导入大文件验证不被 `detached` 误取消、`abandoned` 重开重试、切后台恢复）。
