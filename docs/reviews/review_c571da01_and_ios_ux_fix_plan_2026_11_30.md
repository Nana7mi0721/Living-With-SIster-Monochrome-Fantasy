# 《妹相随》Godot 重制版 `c571da01` 审阅收口与三项移动端/iOS 新需求整改报告

- **基线提交**：`c571da011521b0b782cc6a67aff3f8bf4eafe2cf`
- **参考对照**：姊妹作 *Imouto Life*（`d82037ac1ba6d6ff225b6c681980c9ea08b400ea`）
- **日期**：2026-11-30
- **适用对象**：本地开发 Agent / 维护者
- **合规基线**：全部修改方案均已对照 `D-01`–`D-106`、`MOB-01`–`MOB-04`、iOS AOT 零反射（`LwsmfJsonContext`）与 Rust Oracle 100% 逐帧一致红线核验，零冲突、零旧问题复发。

---

## 一、任务总览速查表

| 编号 | 模块 / 需求 | 优先级 | 核心位置（`file:line`） | 核心措施 |
| :---: | :--- | :---: | :--- | :--- |
| **FIX-1** | iOS 切后台秒杀进程（GPU 违规 + Jetsam） | **P0** | `godot/presentation_gd/GameRoot.gd:1323-1373`<br>`godot/presentation/GameSessionController.cs`<br>`godot/presentation_gd/AssetDB.gd:20,23`<br>`godot/presentation_gd/AudioManager.gd:229-269`<br>`godot/export_presets.cfg:146` | 移动端 `PAUSED` 设 `RenderingServer.render_loop_enabled = false` + `get_tree().paused = true`；停绘前执行 `TrimManagedMemory()` + iOS 后台清 LRU；`FOCUS_OUT` 仅桌面端降帧；`RESUMED`/`FOCUS_IN` 第一时间恢复渲染与场景树 |
| **FIX-2** | iOS 导入/导出调用系统“文件”应用（Files App） | **P0** | 新增 `godot/platform/ios/LwsmfIosFilePicker.mm`<br>新增 `godot/presentation/IosFilePickerBridge.cs`<br>`tools/package_ios.sh`<br>`godot/presentation_gd/PlayOverlays.gd:1810-1848,1921-1927`<br>`godot/presentation_gd/GameRoot.gd:_process` | 移植姊妹作 `UIDocumentPickerViewController`（`Import` + `ExportToService`），改为 `@synchronized` 轮询 C ABI + C# `[DllImport("__Internal")]`；导入拷贝至独立 UUID 子目录保留原始文件名 |
| **FIX-3** | 移动端选项页单指竖直滑动方向反转 | **P1** | `godot/presentation_gd/GameRoot.gd:850-862,2213`<br>`godot/tests_gd/GameRootTest.gd` | 保持 `InputRouter.gd` 存档翻页方向不变，仅在 `GameRoot._on_wheel` 的 `choice.is_open` 分支对触控输入（`router.last_input_source == "touch"`）取反 `effective_dir = -direction`，并移除 `:2213` 冗余 `or backlog_open()`；不影响存档翻页、PC 鼠标滚轮、抽屉与回看 |
| **REV-1** | Win/Android 打包同步冷导入 Debug 预建与错误拦截 | **P1** | `tools/package_release.sh:262,324-332`<br>`tools/package_android.sh:402-413` | 同步 `package_ios.sh:247-266`：Release 构建后预建 `-c Debug` 并移除 `--mode import` 静默吞错 |
| **REV-2** | HBOX 批量导入补事务回滚 & 修复空 bundle 误报成功 | **P1** | `godot/core_cs/RetailSaveTransfer.cs:791-829`<br>`godot/presentation_gd/PlayOverlays.gd:2175-2186` | `ImportHboxBundleToSaveDir` 改为先全量内存解压校验再原子落盘；`PlayOverlays` 补目录快照回滚并将 `count >= 0` 改为 `count > 0` |
| **REV-3** | `ExportAllToHboxDir` 补齐 `commonOverrides` | **P1** | `godot/core_cs/RetailSaveTransfer.cs:1036-1041` | 写 `common.rpgsave` 时同步传入 `commonOverrides`，与 `hbox_localstorage.json["RPG Common"]` 保持一致 |
| **REV-4** | `c571da01` 其余 P2 审阅收口（5 项） | **P2** | `PlayOverlays.gd:31-34`、`SaveTransferArchive.gd:1130-1184`、`RetailSaveTransfer.cs:587-591`、`SaveCodec.cs:538-539`、`LzStringCodec.cs:40,201-219`、`tools/run_godot_headless.py:114-147` | 内联常量、去冗余双写、拦非 HBOX 系统档入普通槽、修 Base64 预检 `&&` 笔误、加固 `LzStringCodec` 边界、补 macOS 配置隔离 |

---

## 二、P0 新需求 1：修复 iOS 切后台极短时间即被杀后台

### 2.1 对照姊妹作定位的两大主因
1. **【主因 #1 · 后台 GPU 执行违规被 `SIGKILL`】**：
   - 姊妹作 `GameView.gd:2943-2946` 切后台仅停音频、存配置、清输入，不改帧率也不驱动后台渲染。
   - 《妹相随》`godot/presentation_gd/GameRoot.gd:1323-1335` 在 `NOTIFICATION_APPLICATION_PAUSED` 中不仅**未关闭渲染循环**，反而主动设 `OS.low_processor_usage_mode = false`（`:1333`）、`Engine.max_fps = 5`（`:1334`）并同步批量驱逐 `ImageTexture`（触发 `glDeleteTextures`）；且 `NOTIFICATION_APPLICATION_FOCUS_OUT`（`:1366-1372`）也在 iOS 上滑切后台第一步修改了 `max_fps`。iOS 严格禁止应用在后台提交 OpenGL ES 3 / GPU 指令，违者立刻触发 `gpus_ReturnNotPermittedKillClient` 被系统秒杀。
2. **【主因 #2 · .NET 托管堆未收缩触发后台 Jetsam】**：
   - 姊妹作是纯原生+Rust 无 GC 堆；《妹相随》携带 .NET 8 托管堆且全仓从未调用 `GC.Collect()`，后台挂起态 dirty memory 显著偏高（`godot/export_presets.cfg:146` 的 `increased_memory_limit=true` 只放宽前台上限、不保护后台，且侧载重签时可能被剥离）。

### 2.2 精确修改方案
1. **`godot/presentation_gd/GameRoot.gd:1323-1373`（真正停绘与挂起）**：
   - 在 `_ready()` 中设置 `process_mode = Node.PROCESS_MODE_ALWAYS`，确保场景树暂停后 `GameRoot` 仍能接收 `NOTIFICATION_APPLICATION_RESUMED` / `FOCUS_IN`。
   - `NOTIFICATION_APPLICATION_PAUSED` 顺序调整为：
     1) `_app_paused = true`、`_window_focused = false`、`_save_display_settings()`、`_clear_held_input()`、`audio.pause_for_background()`；
     2) `assets.on_app_paused()` + 调用 `session.TrimManagedMemory()`（在停绘前完成资源与托管堆收缩）；
     3) 区分平台停绘/降帧：
        ```gdscript
        if OS.has_feature("ios") or OS.has_feature("android"):
            if not _is_headless():
                RenderingServer.render_loop_enabled = false
            get_tree().paused = true
        elif not _is_headless():
            OS.low_processor_usage_mode = false
            Engine.max_fps = 5
        ```
   - `NOTIFICATION_APPLICATION_FOCUS_OUT`（`:1366-1372`）：仅当 `DisplayAndHotkeyPrefs.is_desktop_platform()` 时修改 `Engine.max_fps` 与 `OS.low_processor_usage_mode`，**禁止在 iOS/Android 失焦时改动帧率**。
   - `NOTIFICATION_APPLICATION_RESUMED`（`:1340-1349`）与 `NOTIFICATION_APPLICATION_FOCUS_IN`（`:1356-1365`）入口第一时间恢复：
     ```gdscript
     if not _is_headless() and not RenderingServer.render_loop_enabled:
         RenderingServer.render_loop_enabled = true
     if get_tree().paused:
         get_tree().paused = false
     ```
2. **`godot/presentation/GameSessionController.cs`（主动收缩 .NET 托管堆）**：
   - 新增公开方法 `TrimManagedMemory()`：
     ```csharp
     public void TrimManagedMemory()
     {
         System.Runtime.GCSettings.LargeObjectHeapCompactionMode =
             System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
         GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
         GC.WaitForPendingFinalizers();
         GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
     }
     ```
   - 在 `GameRoot.gd` 的 `NOTIFICATION_APPLICATION_PAUSED`（停绘前）与 `NOTIFICATION_OS_MEMORY_WARNING` 中调用。
3. **`AssetDB.gd` / `AudioManager.gd` / `export_presets.cfg` 协同优化**：
   - `godot/presentation_gd/AssetDB.gd:20,23`：将 iOS 的 `background_trim_ratio` 收紧为 `0.0`（切后台释放全部非活跃 LRU 纹理，回前台按需从 `media.pak` 快速重解）。
   - `godot/presentation_gd/AudioManager.gd:229-269`：参考姊妹作 `GameView.gd:3672-3691`，对 BGM/BGS 后台暂停优先使用 `stream_paused = true/false`（仍停清空 SE），减少回前台重解码尖峰，并在 `_app_paused == true` 时拒绝新 `play()`。
   - `godot/export_presets.cfg:146`：若面向无签名 IPA / 个人证书侧载，将 `entitlements/increased_memory_limit` 改为 `false`（对齐姊妹作 `:156`）。

---

## 三、P0 新需求 2：iOS 导入/导出调用系统“文件”应用（Files App）

### 3.1 根因与方案选型
- Godot 4.7.2 在 iOS 上未实现原生文件对话框（`FEATURE_NATIVE_DIALOG_FILE` 恒 `false`），导致 `PlayOverlays.gd:1815-1848` 导入回落至内置 `FileDialog.new()`，`:1921-1927` 导出静默落盘 `user://exports/`。
- 姊妹作通过 `crates/wolf-gdext/src/ios_file_picker.mm` 拉起 UIKit `UIDocumentPickerViewController`。由于《妹相随》为 Godot .NET（NativeAOT 静态链接），采用 **Objective-C++ 静态库（纯轮询 C ABI）+ C# `[DllImport("__Internal")]` + `package_ios.sh` 静态链接 + `PlayOverlays.gd` 接入**，无需引入 Rust GDExtension。

### 3.2 四步落地细节
1. **新增 `godot/platform/ios/LwsmfIosFilePicker.mm`**：
   - 复用姊妹作 `ios_file_picker.mm` 的 `WolfRootViewController()`、`UIDocumentPickerModeImport`、`UIDocumentPickerModeExportToService` 及完整防取消/下拉卡死回调（`documentPickerWasCancelled:`、`presentationControllerDidDismiss:`、`root.presentedViewController != picker`）；
   - 使用 `@synchronized` 维护单槽结果，导出 3 个 `extern "C"` 函数：
     - `void lwsmf_ios_present_import_picker(void)`
     - `void lwsmf_ios_present_export_picker(const char *source_path, const char *suggested_name)`
     - `int lwsmf_ios_poll_picker_result(char *out_buf, int buf_len, int *out_status)`（`out_status`: `0=成功, 1=取消, 2=失败`）
   - **关键改造（避免破坏文件名正则）**：`SaveTransferArchive.gd:103-146` 强依赖原始文件名（`SaveDataXX.sav`、`System.sav`、`save_XX.json`、`hbox_localstorage.json`），拷贝导入文件时必须放入**独立 UUID 子目录**保留原文件名：`NSTemporaryDirectory()/Lwsmf-import-<UUID>/<original_name>`。
2. **新增 `godot/presentation/IosFilePickerBridge.cs`**：
   - 用 `[DllImport("__Internal")]` 封装 `IsAvailable()`、`PickImportFile()`、`ExportFile(sourcePath, suggestedName)`、`PollResult()`（返回空字典或 `{"status": int, "path": string}`），iOS 平台判断兼容 `#if IOS` / `OperatingSystem.IsIOS()`。
3. **在 `tools/package_ios.sh` 编译并链接静态库**：
   - 使用 `xcrun -sdk iphoneos clang++ -arch arm64 -mios-version-min=15.0 -fobjc-arc -std=c++17` 编译 `.mm` 并 `ar rcs` 打成 `liblwsmf_ios_picker.a`；
   - 通过 Godot `.gdip` 插件（`godot/ios/plugins/lwsmf_ios_picker.gdip`）或在导出 `.xcodeproj` 后于 `project.pbxproj` 追加 `-force_load` 与 `UIKit`/`Foundation` 链接，确保 NativeAOT 链接期不裁剪 C 导出符号。
4. **改造 `PlayOverlays.gd` & `GameRoot.gd`**：
   - **导入（`PlayOverlays.gd:1810-1848`）**：`_open_file_dialog()` 在 iOS 且原生桥接可用时调用 `PickImportFile()` 并记录 `_ios_picker_mode = "import"`；
   - **导出（`PlayOverlays.gd:1921-1927`）**：iOS 先将单档或全部 `.zip` 导出到临时路径 `user://cache/transfer/ios_export_<stamp>/<default_name>`，再调用 `ExportFile(globalize_path(temp), default_name)` 拉起系统 Files App；
   - **轮询与清理**：`GameRoot.gd:_process()` 调用 `overlays.poll_ios_file_picker()`；导入成功转入 `_on_transfer_file_selected(path)` 并标 `_pending_import_is_temp = true`（清理时连带删除父级 `Lwsmf-import-*` 目录）；导出完成或取消后删除临时导出目录；兜底内置 `FileDialog` 补设 `current_dir = OS.get_user_data_dir()`。

---

## 四、P1 新需求 3：移动端选项页单指竖直滑动方向反转

- **现状核实**：`InputRouter.gd:722-738` 的单指竖直滑动为手指上滑（`dy < 0`）→ `MASK_DOWN` / `wheel_pressed.emit(1)`，手指下滑（`dy > 0`）→ `MASK_UP` / `wheel_pressed.emit(-1)`，该映射契合存档页上滑下一页、下滑上一页，需保持不动；但 `ChoiceWindow`（`GameRoot.gd:853-862`）直接将 `wheel_pressed` 传入 `choice.move(direction)`，导致选项页触控上滑下移、下滑上移。
- **精确修改（保持 `InputRouter.gd` 存档翻页方向完全不变，仅在 `GameRoot.gd` 选项分支对触控取反）**：
  1. `godot/presentation_gd/GameRoot.gd:850-862`：在 `_on_wheel(direction)` 的 `choice.is_open` 分支中，对触控输入（`router != null and router.last_input_source == "touch"`）取反 `var effective_dir := -direction if ... else direction`，再执行 `BasicAllDeny` 方向门控与 `choice.move(effective_dir)`（手指上滑向上选、下滑向下选）。
  2. `godot/tests_gd/GameRootTest.gd`：新增 `_on_wheel` 在 `choice.is_open` 下区分 `touch`（取反）与 `mouse`（不变）的回归断言；`InputRouter.gd` 与 `InputRouterTest.gd` 第 22 项单测保持原有存档翻页契约不变。
  3. 顺手移除 `godot/presentation_gd/GameRoot.gd:2213` 冗余的 `or backlog_open()`（回看弹窗已被 `PlayOverlays.consumes_touch_point()` 提前拦截给原生 `ScrollContainer`）。
- **防回归保证**：存档翻页方向、PC 鼠标滚轮选择方向、双指上下滑开/关抽屉（`:691-708`）、单指左滑关抽屉（`:717-721`）、双指轻点取消（`:614-619`）、存档箭头脉冲（`:293-300`）与回看原生滚动均完全不受影响。

---

## 五、`c571da01` 审阅待收口缺陷清单

### 5.1 P1 必改项（3 项）
1. **Windows / Android 打包脚本同步冷导入修复**（`tools/package_release.sh:262,324-332`、`tools/package_android.sh:402-413`）：
   - 对齐 `tools/package_ios.sh:247-266`，在 Release 构建后补建 `-c Debug` 以确保 Godot headless import 能加载 `VmController` 等 C# 全局类，并移除 `--mode import` 的 `|| echo WARN` / `|| true` 错误吞并。
2. **HBOX 批量导入补齐事务回滚与空包判定**（`godot/core_cs/RetailSaveTransfer.cs:791-829`、`godot/presentation_gd/PlayOverlays.gd:2175-2186`）：
   - `ImportHboxBundleToSaveDir` 改为先在内存中完成 `RPG Common` 与全部 `RPG FileN` 的解压、转换与 `ValidateSaveJson`，全量通过后再原子落盘并单次更新 `System.json`；
   - `PlayOverlays.gd:2175-2186` 补齐 `_snapshot_save_dir` / `_rollback_save_dir`，并将 `:2182` 的 `ok = count >= 0` 改为 `ok = count > 0`。
3. **`ExportAllToHboxDir` 同步 `commonOverrides`**（`godot/core_cs/RetailSaveTransfer.cs:1036-1041`）：
   - 写 `common.rpgsave` 时传入与 `:1040` `BuildLocalStorageBundleJson` 相同的 `commonOverrides`（合并槽位共享变量 `1425..1441, 1450..1463`），消除同一次导出中 `common.rpgsave` 与 `hbox_localstorage.json` 的数据分歧。

### 5.2 P2 收口项（5 项）
1. **`PlayOverlays.gd:31-34`**：移除顶层 `const := _SaveTransferArchive.XXX` 跨 `preload` 常量赋值，改为字面量常量或调用点直接引用（与 `GameRoot.gd:17-41` 对齐，杜绝 `script_export_mode=2` 隐患）。
2. **`SaveTransferArchive.gd:1130-1131,1148-1184`**：删除 `apply_save_zip` 中写入 `stage_dir` 后从未读取的 `staged_thumb`/`staged_json` 冗余双写，并补齐 `_session_matches_save_dir` 校验。
3. **`RetailSaveTransfer.cs:587-591`**：`ImportSaveFileToSlot` 将系统档拦截条件从仅限 HBOX 放宽为全部格式的 `probe.IsSystem`，防止 `System.json`/`System.sav` 写入普通存档槽。
4. **`SaveCodec.cs:538-539` & `LzStringCodec.cs:40,201-219,262-265`**：
   - 将 `TryDecodeBase64Bounded` 预检的 `&&` 修正为 `||`（或按各自上限校验）；
   - `LzStringCodec` 在分配 `new char[base64.Length]` 前先校验 `base64.Length <= SaveCodec.MaxSaveBytes * 2` 并限制字典增长上限；`ReadBits` 记录越界读取标志，防止截断流末尾补零被误判为正常 EOF（`code == 2`）。
5. **`tools/run_godot_headless.py:114-147`**：补充 `sys.platform == "darwin"` 分支处理 macOS 配置目录（`~/Library/Application Support/Godot`）。

---

## 六、推荐实施顺序与验收门禁

1. **批次 1（P0 · iOS 真机体验止血）**：落地 **FIX-1**（后台停绘 + `TrimManagedMemory` + `FOCUS_OUT` 隔离）与 **FIX-2**（iOS 原生 Files App 桥接与 `package_ios.sh` 静态链接）。
2. **批次 2（P1 · 滑动方向 + 审阅 P1 收口）**：落地 **FIX-3**（`GameRoot._on_wheel` 选项触控滑动取反 + `GameRootTest.gd`）、**REV-1**（Win/Android 冷导入）、**REV-2**（HBOX 事务回滚）与 **REV-3**（`common.rpgsave` 同步）。
3. **批次 3（P2 · 健壮性收口）**：落地 **REV-4** 全部 5 项 P2 优化。

### 统一验收门禁（`needs-runtime`）
- **离线与 C# 门禁**：`dotnet build godot/Lwsmf.csproj -c Release -warnaserror`、`bash tools/godot_check.sh`、`LWsmf_RENDER=1 bash tools/godot_check.sh`、`python3 -m unittest discover -s tools -p "test_*.py"`。
- **iOS 真机验收**：
  1. 导入/导出分别测试单存档与全部 `.zip`，确认弹出系统“文件”App 且取消/下拉关闭后可反复打开；
  2. 切后台 10 秒 / 30 秒 / 2 分钟再切回，确认画面无缝恢复、音频正常续播、无冷重载，Xcode Console 无 `gpus_ReturnNotPermittedKillClient` 或 `JetsamEvent`；
  3. 移动端存档翻页/选项列表单指上下滑方向符合预期，双指抽屉与双指轻点取消正常。
