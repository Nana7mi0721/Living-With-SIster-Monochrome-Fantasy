# 《妹相随》Godot 重制版 `db8d6491` 验收复审与多端深度优化统一整改报告

- **基线提交**：`db8d6491c56d0792df84011b10157178528a9b5f`
- **日期**：2026-11-30
- **整合来源**：`db8d6491` 三路并行验收与全量静态复审结果 + 多端适配深度审查报告（`lwsmf_f3b691d5_multiplatform_deep_audit.md`）交叉核验去重后的统一行动方案
- **防回归基线**：全部措施均已核对 `D-01`–`D-109`、`MOB-01`–`MOB-04`、iOS AOT 零反射（`LwsmfJsonContext`）与 Rust Oracle 100% 逐帧对拍红线，确保**零冲突、零旧问题复发**。

---

## 一、现状验收结论与问题总览

### 1.1 `db8d6491` 既有改动验收结论
- **已闭环通过**：`FIX-1`（iOS 后台停绘 + `AssetDB` iOS 后台 `0.0` 裁剪 + `AudioManager` `stream_paused`）、`FIX-3`（仅选项页触控滑动反转，保留存档翻页与 PC 滚轮）、`REV-1`（Win/Android 冷导入 Debug 预建与错误拦截）、`REV-2`（HBOX 批量导入内存校验 + 事务落盘）、`REV-3`（`common.rpgsave` 与 `hbox_localstorage.json` 字节级一致）、`REV-4`（系统档全格式拦截、Base64 预检、`LzStringCodec` 边界与 macOS 配置隔离）、全仓 `.uid`（0 缺/0 孤/0 重）与 iOS AOT 零反射（14 处 `JsonSerializer` 全走 `LwsmfJsonContext`）。
- **本轮整合待整改清单**：合并验收新检出缺陷与多端深度优化项，共形成 **2 项 P0（iOS 真机阻断）、7 项 P1（高优缺陷/性能/平台/体验）、9 项 P2（稳健性/功耗/交互打磨）与 1 项 P3（中长期框架演进）**。

### 1.2 统一整改速查表

| 编号 | 级别 | 类别 | 核心位置（`file:line`） | 核心问题与无冲突措施 |
| :---: | :---: | :--- | :--- | :--- |
| **IOS-P0-1** | **P0** | iOS 跨语言必崩 | `godot/presentation/IosFilePickerBridge.cs:31`<br>`godot/presentation_gd/PlayOverlays.gd:1839` | GDScript 直接调 C# `static IsAvailable()` 必报错 → 改为实例方法，先 `.new()` 再调用 |
| **IOS-P0-2** | **P0** | iOS AOT 符号剥离 | `godot/platform/ios/LwsmfIosFilePicker.mm:204,272,374`<br>`godot/Lwsmf.csproj`<br>`tools/package_ios.sh:549-556` | `STRIP_INSTALLED_PRODUCT=YES` + 无 `DirectPInvoke` 易抹除 3 个 C 符号 → 加 `visibility("default") used` + iOS `DirectPInvoke` + `STRIP_STYLE=non-global` + 符号检查 |
| **IOS-P1-1** | **P1** | iOS 重入状态破坏 | `LwsmfIosFilePicker.mm:207,283`<br>`IosFilePickerBridge.cs:33-51`<br>`PlayOverlays.gd:1924,2029` | 原生重入静默返回 `void` 致上层覆写 `_ios_picker_mode` 与临时目录 → C 函数改返回 `int` + `PlayOverlays` 前置忙碌守卫 |
| **CI-P1-2** | **P1** | Windows CI 漏同步 | `.github/workflows/custom-templates.yml:103,110-115` | 烟雾测试传 MSYS `$(pwd)` 路径且漏 `-c Debug` / `run_godot_headless.py` → 改 `cygpath -m` 并统一经 `run_godot_headless.py` |
| **PERF-P1-3** | **P1** | 性能 / LOH | `godot/presentation/MediaPakReader.cs:406`<br>`godot/presentation_gd/AssetDB.gd:571` | `Read()` 读大 BGM 直接 `new byte[size]` 进 LOH 且二次拷贝 → 仿 `ReadImage()` 新增 `ReadAudioStream()` 走 `ArrayPool` 直接解码 |
| **PERF-P1-4** | **P1** | 显存 / 内存 | `godot/presentation_gd/AssetDB.gd:535,550,554-605` | 纹理固定按 `w*h*4` 粗算且 BGM 与纹理共用 LRU 挤占 iOS 64 MiB 额度 → 按真实像素格式记账 + BGM/BGS 独立 2 槽缓存 |
| **PLAT-P1-5** | **P1** | Android 存储权限 | `godot/presentation_gd/PlayOverlays.gd:1925-1948,2028-2046` | Android 11+ Scoped Storage 回退 `FileDialog(ACCESS_FILESYSTEM)` 撞权限墙 → 回退限定 `ACCESS_USERDATA` 并核实 `content://` 分块暂存清理 |
| **PLAT-P1-6** | **P1** | iOS 安全区 / 回调 | `godot/presentation_gd/GameRoot.gd:1340-1365`<br>`DisplayAndHotkeyPrefs.gd:96-111` | iPad/无黑边设备 Home 条遮挡底部对话栏；切回首帧可能漏收 picker 回调 → 仅 `insets.bottom > 0` 抬升底部交互区 + `RESUMED` 补调 `poll_ios_file_picker()` |
| **UX-P1-7** | **P1** | 移动端长按与悬停 | `godot/presentation_gd/InputRouter.gd:374-385`<br>`godot/presentation_gd/GameRoot.gd:652-655` | 12 帧 `POINTER_HOLD` 缺反馈；无悬停说明引导 → 移动端进 `POINTER_HOLD` 触发 `Input.vibrate_handheld(18)` + 商店/数值页首进 Toast 提示 |
| **P2-1 ~ P2-9** | **P2** | 性能/稳健/交互 | 见第三节详细清单 | 消除 iOS 60Hz 轮询 4 KiB GC、后台 GC 改按需单次、扩展 `low_processor_usage_mode`、`PlayOverlays:32` 256 MiB 对齐、`AudioManager:276` 防中断静默、iOS 15 `UTType` 与脚本细节、手势引导卡与 `ChoiceWindow` 延迟切行高、`WindowIcons` 仅限 Windows、启动节点暂停穿透 |
| **PLAT-P3-1** | **P3** | 中长期框架规划 | `godot/Lwsmf.csproj:3-4`、`.github/workflows/` | `.NET 8` 已达 2026-11 EOL，中期规划全端统一迁至 `.NET 9` / `.NET 10 LTS` |

---

## 二、P0 / P1 必修项详细根因与无冲突修复方案

### 2.1 IOS-P0-1：修复 `IosFilePickerBridge.IsAvailable` 跨语言静态调用必崩
- **位置**：`godot/presentation/IosFilePickerBridge.cs:31`、`godot/presentation_gd/PlayOverlays.gd:1834-1842`
- **根因**：`PlayOverlays.gd:1839` 直接在 `CSharpScript` 上调用 C# 静态方法 `_IosFilePickerBridge.IsAvailable()`，Godot 4 跨语言调用将抛出 `Nonexistent function 'IsAvailable' in base 'CSharpScript'`（桌面单测因跳过 `ios` 且注入 stub 绕过 `_ensure_ios_picker()` 未检出）。
- **无冲突修复**：
  1. `IosFilePickerBridge.cs:31` 改为实例方法：`public bool IsAvailable() => OperatingSystem.IsIOS();`。
  2. `PlayOverlays.gd:1834-1842` 改为先 `_IosFilePickerBridge.new()` 再调用实例方法：
     ```gdscript
     var bridge: Object = _IosFilePickerBridge.new()
     if bridge == null or not bridge.has_method("IsAvailable") or not bool(bridge.call("IsAvailable")):
         return null
     _ios_picker = bridge
     ```
  3. 补充一条非 iOS 平台直接实例化 `IosFilePickerBridge.new()` 并调用 `IsAvailable()` 返回 `false`、`PollResult()` 返回空字典的冒烟单测。

### 2.2 IOS-P0-2：防止 iOS NativeAOT 导出符号被 `strip` 剥离
- **位置**：`godot/platform/ios/LwsmfIosFilePicker.mm:204,272,374`、`godot/Lwsmf.csproj`、`tools/package_ios.sh:539-556`
- **根因**：`package_ios.sh:549-551` 开启 `STRIP_INSTALLED_PRODUCT=YES` / `COPY_PHASE_STRIP=YES`，而 3 个 `extern "C"` 函数未标注导出可见性、`Lwsmf.csproj` 未配置 `DirectPInvoke`，NativeAOT 默认走 `dlsym` 时易被 `strip` 抹除符号，真机抛出 `EntryPointNotFoundException`。
- **无冲突修复**：
  1. 为 `LwsmfIosFilePicker.mm:204,272,374` 的 3 个 `extern "C"` 函数全部加上 `__attribute__((visibility("default"))) __attribute__((used))`；
  2. 在 `godot/Lwsmf.csproj` 针对 iOS AOT 增加 `<DirectPInvoke Include="__Internal" Condition="'$(PublishAot)' == 'true' And $(RuntimeIdentifier.StartsWith('ios'))" />`（或 `<DirectPInvokeList>` 精确列出这 3 个符号）；
  3. 在 `tools/package_ios.sh:539-556` 的 `xcodebuild` 参数补充 `STRIP_STYLE=non-global`，并在 `.app` 构建完成后通过 `nm -gU` / `xcrun dyld_info -exports` 门禁确认 3 个符号均已导出。

### 2.3 IOS-P1-1：修复 iOS 文件选择器重入覆写上层状态
- **位置**：`LwsmfIosFilePicker.mm:207-209,283-285`、`IosFilePickerBridge.cs:33-51`、`PlayOverlays.gd:1924,2029`
- **根因**：原生 `lwsmf_ios_present_*` 重入时静默返回 `void`，C# 仍无条件返回 `true`，连点会覆写 `_ios_picker_mode` 并提前删除 `_ios_export_temp_dir`。
- **无冲突修复**：将两个 `present_*` C 函数返回值改为 `int`（`1`=已受理，`0`=忙碌/参数无效），C# 按 `!= 0` 返回布尔值；`PlayOverlays.gd:1924,2029` 入口前置 `if not _ios_picker_mode.is_empty(): return`。

### 2.4 CI-P1-2：同步 Windows 自定义模板烟雾测试的 REV-1 修复与路径规范
- **位置**：`.github/workflows/custom-templates.yml:103,110-115`
- **无冲突修复**：
  1. `:103` 将 `$(pwd)` 改为 `$(cygpath -m "$(pwd)")`，避免 Git Bash POSIX 路径 `/d/a/...` 传给 Godot Windows 导出器；
  2. `:110-113` 补建 `dotnet build godot/Lwsmf.csproj -c Debug`，并将 `--import` 与 `--export-release` 统一改走 `python tools/run_godot_headless.py`（对齐 `package_release.sh:262-347`）。

### 2.5 PERF-P1-3：`MediaPakReader` 新增 `ReadAudioStream()` 消除大 BGM 的 LOH 抖动
- **位置**：`godot/presentation/MediaPakReader.cs:406`、`godot/presentation_gd/AssetDB.gd:571`
- **无冲突修复**：仿照已落地的 `ReadImage()`，在 `MediaPakReader.cs` 新增 `ReadAudioStream(string name)`，使用 `ArrayPool<byte>.Shared` 借缓冲完成 XOR 解密与 CRC 校验后，直接在 C# 侧按魔数调用 `AudioStreamOggVorbis.LoadFromBuffer` / `AudioStreamMP3` / `AudioStreamWAV` 构造 `AudioStream` 返回，消除 3–30 MB 音频进入 .NET LOH 与跨语言二次拷贝。

### 2.6 PERF-P1-4：`AssetDB` 真实像素格式记账 + BGM/BGS 独立 2 槽缓存
- **位置**：`godot/presentation_gd/AssetDB.gd:535,550,554-605`
- **无冲突修复**：
  1. 纹理缓存容量改为按实际像素格式字节数记账（如 `image.get_data().size()` 或按 `L8=1 / LA8=2 / RGB8=3 / RGBA8=4`），避免单色立绘被高估 4 倍在 iOS 64 MiB 预算下过早驱逐；同步核对 `AssetDBTest.gd` 预算断言。
  2. 将长音轨（BGM/BGS）从主纹理 LRU 拆出，独立维护最多 2 首（当前 + 上一首）缓存，切曲释放旧 BGM，防止挤占立绘/CG 显存预算。

### 2.7 PLAT-P1-5：Android 11+ Scoped Storage 回退 `FileDialog` 权限收口
- **位置**：`godot/presentation_gd/PlayOverlays.gd:1925-1948,2028-2046`、`godot/presentation_gd/SaveTransferArchive.gd`
- **无冲突修复**：
  1. 确认所有 `content://` URI 均先经 `SaveTransferArchive.stage_uri_to_temp_file()` 分块暂存到 `user://cache/transfer/` 再解包，且在完成/取消后立即删除；
  2. 在 Android 端无系统原生文件选择器而回退内置 `FileDialog` 时，将 `access` 设为 `FileDialog.ACCESS_USERDATA`（而非在 Android 11+ 撞权限墙的 `ACCESS_FILESYSTEM`），并提示玩家使用应用私有目录或分享导出。

### 2.8 PLAT-P1-6：iOS 底部安全区避让与切回首帧补轮询
- **位置**：`godot/presentation_gd/GameRoot.gd:1340-1365`、`DisplayAndHotkeyPrefs.gd:96-111`、`MessageWindow.gd`
- **无冲突修复**：
  1. `_apply_safe_area()` 将 `insets.bottom` 传递给底部 `MessageWindow` 与移动端底部快捷栏，**仅在 `insets.bottom > 0`（如 iPad / 底部无黑边机型）时做最小必要抬升**，完全不影响桌面 `1024×576` 基线与 `MOB-04`（`ChoiceWindow` 保持 `center.y = 288.0` 并通过 `bottom_limit_provider` 自动避让）；
  2. 在 `GameRoot.gd` 的 `NOTIFICATION_APPLICATION_RESUMED` 恢复场景树后立即补调一次 `overlays.poll_ios_file_picker()`，避免从“文件”App 切回瞬间首帧漏收回调。

### 2.9 UX-P1-7：移动端 `POINTER_HOLD` 轻震动反馈与无悬停说明引导
- **位置**：`godot/presentation_gd/InputRouter.gd:374-385`、`godot/presentation_gd/GameRoot.gd:652-655`
- **无冲突修复**：
  1. 在 `InputRouter.gd` 进入 `TouchSession.Phase.POINTER_HOLD` 时，仅在移动端（`OS.has_feature("mobile")`）触发轻量触觉反馈 `Input.vibrate_handheld(18)`，零成本提升长按学技能与长按操作手感，不干扰无头测试；
  2. 保留“按住拖动实时更新 `hover_position` 预览说明、拖离松手不误触”机制，并在移动端首次进入商店/数值页时弹 1 行 Toast 提示“长按拖动可查看说明，短按确认”。

---

## 三、P2 稳健性、功耗与交互打磨清单（共 9 项）

1. **P2-1 · 消除 iOS 轮询 60Hz 托管堆垃圾**（`IosFilePickerBridge.cs:53-65`、`PlayOverlays.gd:1845-1850`）：
   - `PlayOverlays.gd:1846` 的 `if _ios_picker_mode.is_empty() and _ios_picker == null: return`（`and`）导致首次用过选择器后整局以 60Hz 持续 `PollResult()` 并每帧 `new byte[4096]` + `new Dictionary()`（~240 KB/s GC）。
   - 修复：C# 侧复用 `private readonly byte[] _pollBuf = new byte[PathBufferBytes];`，GDScript 侧仅在选择器活跃/待收尾期间轮询，空转期做到零分配、零 P/Invoke。
2. **P2-2 · 切后台 GC 改为按需单次回收，防 iOS 后台 Watchdog 超时**（`GameSessionController.cs:118-125`、`GameRoot.gd:1337,1351`）：
   - 将 `TrimManagedMemory(bool aggressive)` 拆分为两档：常规 `NOTIFICATION_APPLICATION_PAUSED` 仅在 `GC.GetTotalMemory(false)` 超平台阈值（移动 64 MB / 桌面 256 MB）时执行**单次** `GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, blocking: false)`；仅在收到 `NOTIFICATION_OS_MEMORY_WARNING` 时执行单次 `CompactOnce` 阻塞压实，避免无条件双次阻塞回收触发 iOS 后台超时或桌面 Alt+Tab 卡顿。
3. **P2-3 · 扩展 `low_processor_usage_mode` 覆盖静态菜单页**（`GameRoot.gd:463-478`）：
   - 当无活跃动画（`not stage.has_active_animations()`）、无转场、无打字机、无长按且**iOS 文件选择器未激活（`_ios_picker_mode.is_empty()`）**时，允许标题静止、卧室静态待机、选项框等待、存档页浏览进入 `OS.low_processor_usage_mode = true`，显著降低手机与笔记本空刷功耗（需实机核验触控唤醒延迟，`needs-runtime`）。
4. **P2-4 · 修正常量漂移与空包口径**（`PlayOverlays.gd:32`、`SaveTransferArchive.gd:1149`）：
   - `PlayOverlays.gd:32` 内联 `SAVE_ARCHIVE_MAX_BYTES` 从 `64 * 1024 * 1024` 修正为与 `SaveTransferArchive.gd:6` 一致的 `256 * 1024 * 1024`；
   - `SaveTransferArchive.gd:1149` 将 `if b_cnt < 0:` 统一改为 `if b_cnt <= 0:`。
5. **P2-5 · 防止 iOS 后台音频会话中断回前台静默**（`AudioManager.gd:276-279`）：
   - 将 `elif not player.playing:` 改为独立 `if not player.playing:`，保证 `stream_paused = false` 后若底层播放已失效仍能兜底 `play(_paused_positions[channel])`。
6. **P2-6 · 启动期节点显式设 `PROCESS_MODE_PAUSABLE`**（`GameRoot.gd:215,221`）：
   - `GameRoot` 为 `PROCESS_MODE_ALWAYS` 会被默认 `PROCESS_MODE_INHERIT` 子节点继承；为 `MobileDataBootstrap`、`BootSplashOverlay`、`SetupWizard` 显式设 `PROCESS_MODE_PAUSABLE`，避免启动/引导期切后台仍推进动画或 Tween（保持 `GameRoot` 与 `PlayOverlays` 为 `PROCESS_MODE_ALWAYS`）。
7. **P2-7 · iOS 15 `UTType` API 与构建脚本细节收口**：
   - `LwsmfIosFilePicker.mm:233,333` 升级为 `initForOpeningContentTypes` / `initForExportingURLs` 并链接 `UniformTypeIdentifiers`；
   - `tools/package_ios.sh:567` 保留 `liblwsmf_ios_picker.a`（或改相对 `$(PROJECT_DIR)/native/...`）防 `.xcodeproj` 断链，`:578-582` `--slim` 补 `SystemFile` overlay；
   - `tools/package_android.sh:416` `--timeout 30 → 60`；`tools/run_godot_headless.py` macOS 分支软链 `~/.nuget/NuGet`；`tools/godot_check.sh:89-96` 复用 `run_godot_headless.py`。
8. **P2-8 · 移动端手势引导卡 + 平板切键防跳动**（`PlayOverlays.gd`、`ChoiceWindow.gd`）：
   - 在移动端首启或抽屉顶部提供可关闭的 4 条手势速查卡（单点确认 / 双指轻点或空白双击取消 / 长按快进或学技能 / 双指下滑开菜单）；
   - `ChoiceWindow.set_touch_mode()` 在 `is_open == true` 时暂存 `_pending_touch_mode` 延后至下次 `open()` 切换行高，避免平板外接键盘/触控混用时当前弹窗高度跳变（守住 `MOB-04`）。
9. **P2-9 · 平台隔离与整数溢出细节对齐**：
   - `GameRoot.gd:1770` 仅在 `OS.has_feature("windows")` 分支内实例化 `WindowIcons.new()`（方便未来扩展 Linux）；
   - `SaveCodec.cs:538` 改为 `(((long)maxDecodedBytes + 2L) / 3L) * 4L + 64L`；`TerrainBridge.cs:115` 改为 `new byte[checked(w * h)]`。

---

## 四、中长期架构规划（P3）

- **PLAT-P3-1 · 统一 `.NET` 目标框架**：`.NET 8` 已于 2026-11 进入 EOL，当前 Android 为 `net9.0`、Windows/iOS 为 `net8.0`。短期保持 CI 双框架验证，中期结合 Godot 4.7.x / 4.8 SDK 节奏统一迁移至 `.NET 9` 或 `.NET 10 LTS`。
- **Linux 可选打包扩展**：源码已具备大小写兼容基础，若后续计划发布 Linux 版，在 `godot/export_presets.cfg` 新增 `[preset.3] Linux` 并配 `tools/package_linux.sh` 即可。

---

## 五、推荐实施顺序与统一验收门禁

1. **批次 1（P0 + P1-1/2 · iOS 真机发包止血，约 0.5 天）**：优先落地 `IOS-P0-1`、`IOS-P0-2`、`IOS-P1-1`、`CI-P1-2` 与 `P2-1`（轮询零分配）、`P2-2`（按需单次后台 GC）、`P2-4`、`P2-5`，确保 iOS Files App 与后台保活可安全进入真机实测。
2. **批次 2（其余 P1 · 内存/多端/触控，约 1 天）**：落地 `PERF-P1-3`（`ReadAudioStream`）、`PERF-P1-4`（真实像素记账 + BGM 独立 2 槽）、`PLAT-P1-5`（Android `ACCESS_USERDATA`）、`PLAT-P1-6`（iOS 底部安全区 + 恢复补轮询）、`UX-P1-7`（长按轻震动 + 首进 Toast）。
3. **批次 3（其余 P2 · 续航/手势/工具链，约 0.5–1 天）**：落地 `P2-3`、`P2-6`、`P2-7`、`P2-8`、`P2-9`。

### 统一验收门禁（`needs-runtime`）
- **C# 与 Godot 双模式回归**：
  - `dotnet build godot/Lwsmf.csproj -c Release -warnaserror` 与 `-p:GodotTargetPlatform=android -warnaserror`
  - `bash tools/godot_check.sh` 与 `LWsmf_RENDER=1 bash tools/godot_check.sh`
  - `python3 -m unittest discover -s tools -p "test_*.py"`
- **真机实测项**：
  1. iOS 真机验证 Files App 导入/导出（含取消、下拉关闭与快速连点防重入），并用 `nm -gU` 确认 3 个原生符号存在；
  2. iOS 真机验证切后台 10s / 30s / 2min 恢复无冷重载、无音频静默，且 `insets.bottom > 0` 设备底部对话栏不被 Home 条遮挡；
  3. Android 真机验证长按震动反馈、Scoped Storage 存档导入导出与静态页低功耗唤醒响应。
