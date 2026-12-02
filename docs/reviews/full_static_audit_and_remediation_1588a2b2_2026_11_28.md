# 《妹相随》Godot 重制版 `1588a2b2` 全量代码静态审查与架构/性能/三端体验整改报告

- **基线提交**：`1588a2b2f2e30bd58c7928c789404d34c36b03ea`
- **日期**：2026-11-28
- **审查范围**：全仓约 **59,917 行**源码（`godot/core_cs/` 32 个 `.cs` 11,946 行、`godot/presentation_gd/` 20 个 `.gd` 13,171 行、`godot/presentation/` 桥接层、`godot/project.godot` / `Lwsmf.csproj` / `export_presets.cfg`、`.github/workflows/`、`tools/` 及 `docs/godot/DECISIONS.md`）
- **合规基线**：全量整改措施均与历史决策（`D-01`–`D-105`）、移动端四项专项优化（`MOB-01`–`MOB-04`）、iOS AOT 零反射序列化及 Rust Oracle 100% 逐帧对拍红线逐项核对，确保**零冲突、零旧问题复发**。

---

## 零、执行摘要与仓库体量测绘

当前仓库整体工程质量较高（iOS AOT 零反射 `LwsmfJsonContext`、`D-102`–`D-105` 核心修复均已稳固落地），但在经历百余次迭代后，暴露出四类集中问题：

1. **P0/P1 立即止血项**：Android 自定义模板因 Godot 4.7.2 默认要求 Swappy 导致 CI 失败；`1588a2b2` 新引入的 `InputRouter.gd:609-611` 提前 `return true` 跳过 `clear_touch_state()`；`PictureStage.gd:1270` 的 `was_visible` 读取了不存在的 `scale_mode` 键；`ci.yml:61` `bash -n` 参数误用导致多个打包脚本长期未经语法检查。
2. **三端体验与隐蔽缺陷**：`GameSession.cs:454,493` 每帧同步执行 2 次 `File.Exists` 并 60Hz `print()` 刷屏；15 FPS 节能档位因 `delta` 截断导致逻辑 0.5× 慢速；Android/iOS 切后台未冻结 VM 时钟且未清理音频 Tween/SE；Windows `HOTKEYS_CONFIG_VERSION := 2` 加载时被忽略导致旧配置破坏 `D-91`；iOS `export_presets.cfg:141` 追加重复 `Info.plist` 键；Android/iOS 大小写敏感文件系统与损坏 `.sav`/`.json` 边界存在未捕获异常或 OOM 隐患。
3. **架构膨胀与注释漂移**：前 6 大业务文件（`GameRoot.gd` 2,682 行、`GameSession.cs` 2,347 行、`PlayOverlays.gd` 2,174 行、`EventVm.cs` 1,992 行、`PictureStage.gd` 1,917 行、`VmController.cs` 1,309 行）集中了承载过多职责，不利于后续 Agent 快速定位；存在 13 处与 `D-102`–`D-105`/`MOB-04` 直接矛盾的过时注释及 2 处高危过时文档。
4. **性能管线可观红利**：消除每帧磁盘 I/O 与 60Hz 日志、合并每帧 22+ 次跨语言调用、`PersistCommonSelf` 12 KB 克隆、`PictureStage` 全量子节点排序与静止遍历、`MessageWindow`/`ChoiceWindow` 重复解析重绘、`PictureShapes` 58.9 万像素循环、以及冷启动 3 次重复打开 `media.pak`，均可零风险大幅降低三端 CPU/GC/功耗峰值。

---

## 一、P0/P1 阻断问题与三端潜在漏洞清单

### 1.1 CI 与构建工具链问题

| 严重度 | 位置（`file:line`） | 问题说明 | 无冲突修复方案 |
| :---: | :--- | :--- | :--- |
| **P0** | `tools/templates/build_custom_template.py:30-35`<br>`.github/workflows/custom-templates.yml:187-202` | **Android 自定义模板 Swappy 构建失败**：Godot 4.7.2 默认 `swappy=yes`，缺少 `thirdparty/swappy-frame-pacing` 直接 exit 255 | **方案 A（推荐，与 `docs/release/MOBILE_PACKAGING.md:86` 一致）**：在 `PLATFORM_FLAGS["android"]` 追加 `"swappy=no"`，同步更新 `tools/mobile/test_mobile_tools.py:722-727` 断言（零外网依赖、包体更小，2D 60fps `gl_compatibility` 足够）。*注意*：改 `tools/templates/` 会使三端共享的 `hashFiles('tools/templates/**')` 缓存刷新一次，建议顺手将缓存 key 细化为按平台隔离。<br>**方案 B（如需保留 Swappy 帧节奏）**：在 `custom-templates.yml:195-196` 间新增步骤在 `godot-src` 执行 `python3 misc/scripts/install_swappy_android.py`（仅 `cache-hit != 'true'` 时运行），并在 Android 缓存 key 加版本后缀 |
| **P0** | `.github/workflows/ci.yml:61` | `bash -n tools/package_release.sh ... tools/godot_smoke.sh tools/check_oracle.sh` 双重缺陷：① `bash -n` 只校验第一个参数；② 后两个脚本不存在，导致多份打包脚本长期未经 CI 语法检查 | 改为 `for f in tools/*.sh; do bash -n "$f"; done` |
| **P1** | `tools/mobile/export_preset_template.py:58-59`<br>`tools/package_android.sh:362` | `--set KEY=VALUE` 强制加双引号，把 `version/code=1` 写成字符串 `"100"`，Godot 导出器可能忽略或回退 Android versionCode | 按字面类型（整型/布尔不加引号）输出，或新增 `--set-raw` 供整型字段使用 |
| **P1** | `tools/package_android.sh:193-205, 364` | `--debug` 模式会自动拾取 `android_release.apk` 写入 `custom_template/debug`，将 Release 模板混入 Debug 导出 | 仅 `BUILD_MODE == "release"` 或显式 `--template` 时挂载 `android_release.apk` |
| **P1** | `.github/workflows/custom-templates.yml:54-68` | `build-windows` 缓存了 `godot-src/bin`，当 `restore-keys` 前缀命中时紧接着 `actions/checkout@v5` 签出到 `godot-src` 易清空/冲突 | 仅缓存 `dist/templates/windows`，移除 `godot-src/bin` |
| **P1** | `.github/workflows/custom-templates.yml:126-210`<br>`tools/templates/build_custom_template.py:34,65` | `build-android` 缺少产物结构校验，且 `generate_apk=yes`（`android_release.apk`）与 `MOBILE_PACKAGING.md:90-97`（`android_monoRelease.apk`）口径未统一 | 统一口径并在 `build-android` 补充校验 `android_release.apk` 内含 `lib/arm64-v8a/libgodot_android.so`（`needs-runtime`） |
| **P1** | `.github/workflows/ci.yml:21-36`<br>`godot/Lwsmf.csproj:3-4,13` | Android 目标为 `net9.0` 但 CI 仅装 `.NET 8`；且未开 `-warnaserror` 守住 `0 warnings` | 在 `ci.yml` 增加 `-warnaserror`，并按需补充 `9.0.x` 验证 `-p:GodotTargetPlatform=android` |
| **P1** | `godot/export_presets.cfg:141` | iOS `additional_plist_content` 追加了 `CFBundleDisplayName` / `CFBundleName`，与模板自带键重复（`plutil -lint` 告警，正式签名/TestFlight 拒审风险） | 改由 `tools/package_ios.sh` 用 `plistlib`/`PlistBuddy` 就地覆盖而非追加重复键 |
| **P2** | `tools/mobile/postprocess_android_apk.py:139-142` | 先 `apk.resolve()` 再 `if apk.is_symlink():`，符号链接防护永远为 `False` | 将 `is_symlink()` 检查移到 `resolve()` 之前 |
| **P2** | `tools/package_android.sh:331`<br>`tools/package_ios.sh:46,145,321`<br>`tools/package_release.sh:555,702`<br>`tools/refresh_m4_oracle.sh:57,72-73`<br>`.github/workflows/ci.yml:45` | ① `--slim` 漏传 `SystemFile` `--extra-root`；② `package_ios.sh:145` `rm -rf "$OUT_DIR"` 缺少安全路径守卫；③ `SHA256SUMS.txt` 多变体构建互相覆盖；④ `refresh_m4_oracle.sh` 仍用可能挂死的 `--build-solutions` 与硬编码 `python`；⑤ `ci.yml:45` `py_compile` 漏检 8 个脚本 | 逐项对齐：`--slim` 补 `--extra-root`；复用 `ensure_safe_dest`；按包名写 `.sha256`；改用 `dotnet build` + `$PYTHON_BIN`；`ci.yml` 改用 `python -m compileall -q tools` |

### 1.2 GDScript 表现层与三端游玩体验漏洞

| 严重度 | 位置（`file:line`） | 符号 | 问题说明 | 无冲突修复方案 |
| :---: | :--- | :--- | :--- | :--- |
| **P1** | `godot/presentation_gd/InputRouter.gd:609-611` | `_handle_screen_touch` | **（`1588a2b2` 新缺陷）** 战斗两段触控分支提前 `return true`，跳过第 `632` 行 `clear_touch_state()`，导致触点已空但 `_touch_session.phase` 停留在 `TRACKING`、`max_fingers`/`peak_dist`/`pointer_hold_frames` 残留 | 移除内部 `return true`（改为 `if not (...):` 包裹确认脉冲或抽 `_dispatch_single_finger_tap()`），确保所有分支汇合至 `:632` 唯一 `clear_touch_state()` 出口；在 `InputRouterTest.gd` 补断言验证抬手后 `touch_phase() == IDLE` |
| **P1** | `godot/presentation_gd/PictureStage.gd:1270` | `_begin_draw` | **（`1588a2b2` 隐藏缺陷）** `was_visible` 校验 `prev_cur.get("scale_mode", 0)`，但 `_pose_from_args` 从未写入 `"scale_mode"` 键，导致该项恒为 `true`；原以 `scale_mode=3, scale_y=0` 隐藏的槽位展开时失去淡入 | 改为 `and prev_scale_x != 0 and prev_scale_y != 0`（与 `_render_picture:1599` 不可见判定严格一致） |
| **P1** | `godot/presentation_gd/GameRoot.gd:2123-2124` | `parse_hotkeys_text` | `HOTKEYS_CONFIG_VERSION := 2` 写入了 `version=2`，但加载时直接 `continue` 忽略；Windows 旧版 `user://hotkeys.cfg` 会覆盖 `D-91` 新键位并将新动作静默清零为 `KEY_NONE` | 解析 `version` 字段；若 `user://hotkeys.cfg` 缺失或 `< 2`，回落 `DEFAULT_HOTKEYS` 并覆写升级（显式 `--hotkeys=` 保留兼容） |
| **P1** | `godot/presentation_gd/AudioManager.gd:208-237, 242-261` | `pause_for_background` / `resume_from_background` / `snapshot` | 移动端切后台仅停 BGM/BGS 并静音 Bus 0，未停活跃淡入/淡出 Tween 及 SE/延迟 SE 定时器；回前台未重校准 `volume_db`；后台态 `snapshot()` 读位置得 `0.0` | 切后台时结算/停止 BGM/BGS Tween 并调用 `_stop_all_se(0)`；回前台 `play()` 前重设 `_channel_volume_db`；`_app_paused` 时 `snapshot()` 优先用 `_paused_positions` |
| **P1** | `godot/presentation_gd/GameRoot.gd:367-395, 1095-1138` | `_notification` / `_process` | 移动端切后台仅降 `Engine.max_fps = 5`，未冻结 VM 逻辑步进（分屏/多任务卡片下计时器与过场仍偷跑）；`APPLICATION_RESUMED` 未重挂防误触守卫 | 新增 `_app_paused` 标志在后台态暂停 `_process` 步进与 `_accumulator` 累加；`RESUMED` 同步执行 `_clear_held_input()` 与 `_arm_modal_release_guard()` |
| **P1** | `godot/presentation_gd/GameRoot.gd:2645-2682` | `handle_back_request` | Android 返回键 3 处遗漏：① `phase == "setup"` 未拦截会误弹回标题确认；② Save UI 与 ③ ChoiceWindow 分支触发取消脉冲前未校验 `(BasicAllDeny & 2) == 0` | 补齐 `phase == "setup"` 拦截，并在 Save UI 与 ChoiceWindow 分支前置 `BasicAllDeny` 守卫 |
| **P1** | `godot/presentation_gd/PictureStage.gd:668-680` | `foreground_slot_signature` | 仍过滤整个 `6000..11999`，未与 `D-105` ③ 白名单同步；移动端点击仅更新 `6800..9999` 场景/CG 槽的互动区可能被误判为空白区触发 320ms 双击误取消 | 收窄排除区间为与 `_is_screen_tint_ui()` 一致的 HUD 区间（`6000`、`6100..6299`、`10000..10199`） |
| **P2** | `godot/presentation_gd/GameRoot.gd:1328..1400, 1738, 1763, 2054, 2245` | `_unhandled_input` / `request_return_to_title` / `restart_title` / `recover_to_last_save` | ① 16 处 `get_viewport().set_input_as_handled()` 未判空；② `request_return_to_title` 未判 `overlays != null`；③ `recover_to_last_save` 硬编码 `phase = "bedroom"`；④ `restart_title` 未清 `_clear_empirical_tap()`；⑤ 标题栏 FPS 缺少 `is_desktop_platform()` 守卫 | 统一封装 `_mark_input_handled()`；补齐空守卫；`phase = session.Phase`；重置流统一清双击状态；补桌面端守卫 |
| **P2** | `godot/presentation_gd/PlayOverlays.gd:525-535, 1926-1931`<br>`godot/presentation_gd/AssetDB.gd:151-155` | `apply_safe_area` / `_on_transfer_file_selected` / `set_memory_policy` | ① 刘海安全区未覆盖 `_backlog_root` 与 F2/F3 HUD；② 文件选择器异步回调在关窗后仍执行；③ `set_memory_policy` 未同步 `hd_enabled` 与立即 `_evict()`，且 `AssetDB` 缺少 `NOTIFICATION_PREDELETE` 主动关 Pak 句柄 | 补齐安全区偏移；回调入口加 `if not _transfer_open: return`；补齐 `hd_enabled`、`_evict()` 与 `PREDELETE` 释放 |

### 1.3 C# 核心层、存档与三端 AOT/文件系统漏洞

> **iOS AOT 零反射校验结论**：`godot/Lwsmf.csproj:14-15` 已启 `JsonSerializerIsReflectionEnabledByDefault=false` + `IsAotCompatible=true`，`core_cs/` 内全部 5 处 `JsonSerializer` 均走 `LwsmfJsonContext`，**零反射回归**。

| 严重度 | 位置（`file:line`） | 符号 | 问题说明 | 无冲突修复方案 |
| :---: | :--- | :--- | :--- | :--- |
| **P1** | `godot/core_cs/MapTileData.cs:79,88,92,96,108-112,129` | `MapTileData.Load` | 8 处 `GetProperty` 缺失字段抛 `KeyNotFoundException`，但第 129 行 `catch` 漏抓，损坏 JSON 直接崩溃 | `catch` 补齐 `KeyNotFoundException` 或改用 `TryGetProperty` |
| **P1** | `godot/core_cs/LegacySaveImporter.cs:302,381,385,437,446,838`<br>`godot/core_cs/GameDatabase.cs:1087-1128` | `ImportFile` / `SkipObject` / `ParseProjectType` | 损坏/恶意 `.sav` 或 `.project` 中 `listCount` 等计数字段缺少 `r.Remaining` / `data.Length - at` 上限守卫，在移动端可诱发 OOM 或长耗时卡死 | 对所有计数字段统一补齐基于剩余字节与合理硬上限的边界守卫 |
| **P1** | `godot/core_cs/GameSession.cs:135-138` | `ReadCachedSave` | `mainInfo.Exists` 后读取 `Length`/`LastWriteTimeUtc` 存在 TOCTOU 竞态且无 `try/catch (IOException)` | 包裹 `IOException`/`UnauthorizedAccessException` 安全回退未命中 |
| **P1** | `godot/core_cs/LegacySaveImporter.cs:352,358,817-827` | `ImportFile` / `IsSafeAssetPath` | `bgmPath1`/`bgmPath2` 未做路径安全校验；且本地复制的 `IsSafeAssetPath` 遗漏了 `\0` 空字节检查 | 复用 `SaveCodec.IsSafeAssetPath`，对 `bgmPath1`/`bgmPath2` 做同等校验 |
| **P2** | `godot/core_cs/ProgramLoader.cs:31,356-358`<br>`godot/core_cs/GameDatabase.cs:160-162,482-571`<br>`godot/core_cs/LegacySaveImporter.cs:869-871`<br>`godot/core_cs/GameSession.cs:116,1700-1702` | `FindMap` / `Load` / `ImportAll` / `ReadWithOverlay` | ① Android/iOS 大小写敏感文件系统下地图名、`.project`、`SaveDataNN.sav`、`save{slot}.jpg` 大小写匹配易静默失效；② 静态缓存字典比较器跨平台不统一；③ `ReadWithOverlay` 忽略 `wantsText` 与 `ReadWithOverlayIndex` 分叉 | `FindMap` 用 `OrdinalIgnoreCase`，文件查找加大小写不敏感回退；缓存比较器统一按 `OperatingSystem.IsWindows()` 选择；对齐 `ReadWithOverlay` 与 `ReadWithOverlayIndex` |
| **P2** | `godot/core_cs/GameSession.cs:922,962,1558,1718,1804`<br>`godot/core_cs/SaveCodec.cs:328-331,591-594`<br>`godot/core_cs/SaveMigrator.cs:156-160`<br>`godot/core_cs/Terrain.cs:25`<br>`godot/core_cs/JsonArtifactIo.cs:36-41`<br>`godot/core_cs/LegacySaveExporter.cs:582-626`<br>`godot/Lwsmf.csproj:20` | 杂项边界与裁剪 | ① `PlayTime.Frames` `uint→int` 未钳制；② 负数 `schema_version` 被静默升格 v2；③ `BrotliStream` 构造失败漏释放 `raw` 流；④ `Terrain` `Width*Height` 未防溢出；⑤ `WriteVarDb` 未判空集合；⑥ `LoadGameFrom` 状态栏硬编码 `"slot 01"`；⑦ `System.Text.Encoding.CodePages` 锁定 `7.0.0` | 逐项补齐钳制、负数拒绝、`raw.Dispose()`、`checked`、判空、动态槽位文案，并将 `Encoding.CodePages` 对齐至 `8.0.0` |

---

## 二、代码结构重构方案（高内聚、低耦合、易读性）

> **原则**：所有拆分均为**纯内部职责收口**，保持现有公开方法签名、信号、测试夹具接口与 `AdvanceFrame` 执行顺序 100% 不变，方便后续 Agent 通过文件名直接定位领域逻辑。

### 2.1 超大文件安全拆分蓝图

| 当前超大文件（行数） | 职责过载问题 | 目标模块划分（高内聚、低耦合） |
| :--- | :--- | :--- |
| **`GameRoot.gd`** (2,682 行) | 混杂启动、时钟桥接、桌面偏好/热键、3 份重复重置流、存读档代理、经验式双击、返回键路由 | ① 抽 `DisplayAndHotkeyPrefs.gd`（窗口/缩放/帧率/安全区/`hotkeys.cfg`）；<br>② 合并 `restart_title`/`restart_after_fault`/`recover_to_last_save` 公共清理为 `_reset_session_for_rebuild()`；<br>③ 经验式双击状态收口为 `EmpiricalBlankTracker` 内部类 |
| **`GameSession.cs`** (2,347 行) | 混杂帧调度、原生存档缓存、原版 `.sav` 双向转换、Save UI 协调、卧室防闪屏特判、遥测 | ① 抽 `SaveSlotStore`（原生 JSON 存档读写缓存与 `op220`–`222` 地址路由）；<br>② 抽 `RetailSaveTransfer`（原版 `.sav` 导入/导出）；`GameSession` 仅保留会话与帧边界编排 |
| **`PlayOverlays.gd`** (2,174 行) | 混装 9 个 UI 浮层 + ~860 行纯静态存档压缩/校验/原子写引擎 | ① 将 `:1315-1703` 拆至无节点类 `SaveTransferArchive.gd`（`PlayOverlays` 保留静态转发兼容单测）；<br>② 提取 `_create_modal_shell()` 消除 5 处弹窗骨架重复代码 |
| **`EventVm.cs`** (1,992 行) | `StepInstance` 单方法 1,022 行，控制流与 20+ 指令解码全堆在单个 `switch` | 利用 `sealed partial class EventVm` 按域拆为 `EventVm.Opcodes.Media.cs`、`EventVm.Opcodes.Control.cs`、`EventVm.Opcodes.Data.cs`；并抽出 `BeginChoiceWait`、`BindCallArgs`、`ClearInstancesState` 消除重复 |
| **`PictureStage.gd`** (1,917 行) | 混装 9 层渲染、`PictureTextLabel` 排版、150 延迟队列、124 命中查询、诊断快照 | ① 抽 `PictureTextLayout.gd`（含 `PictureTextLabel`、等宽仪表字形与 `_measure_text`）；<br>② 抽 `PictureDelayQueue.gd`（150 按 ID 队列）；<br>③ 合并 `draw_picture`/`track_picture` 前导分派 |
| **`GameDatabase.cs`** (1,149 行) | 混入 `.project` 二进制解析器 | 抽 `internal static class WolfProjectParser` 隔离二进制解析与边界校验 |
| **`AssetDB.gd`** (880 行)<br>**`InputRouter.gd`** (884 行) | `AssetDB` 重复 3 套索引字典；`InputRouter._handle_screen_touch` 4 层嵌套导致提前 `return` 漏复位 | `AssetDB` 抽 `AssetIndex` 内部类与共享 `MediaSniffer`；`InputRouter` 拆 `_dispatch_single_finger_tap()` 保证单一 `clear_touch_state()` 出口 |

### 2.2 重复逻辑统一与零引用死代码/废弃工具清理

- **重复逻辑收口**：
  1. **C# 原子写文件**：合并 `SaveCodec.cs:602-624`、`LegacySaveExporter.cs:48-71`、`LegacySaveImporter.cs:905-927` 为统一 `internal static class AtomicFileIo`（统一 UTF-8 无 BOM）。
  2. **GDScript 图像魔数解码**：`BootSplashOverlay.gd:286-318` 复用 `AssetDB.gd:690-735` 静态解码函数（不实例化 `AssetDB`）；`MobileDataBootstrap.gd:211-243` 与 `BootSplashOverlay.gd:38-60` 共享双层 Logo 揭幕组件；`PlayOverlays.gd:1453` 与 `MobileDataBootstrap.gd:639` 统一原子写文件。
  3. **跨对象私有访问清理**：`MessageWindow.gd:113`（`_draw_face_on`）与 `PictureStage.gd:150,163`（`_contains_gauge_glyph`/`_gauge_cell_step`）改为公开/同模块方法。
  4. **重复规范化合并**：`SaveCodec.Normalize` 与 `SaveMigrator.Normalize` 不再对 13 个集合字段连续执行两遍 `??= new List<...>()`。
- **可安全清理的死代码与分层越界**：
  - **删除 `godot/core_cs/GDScriptHost.cs`**（全仓零引用，且是 `core_cs/` 唯一 `using Godot;` 的污染文件）。
  - **迁移 `RecordingHost.cs` 与 `TraceRecorderHost.cs`** 从 `godot/core_cs/` 移至 `godot/tests/`（仅测试引用，移出后避免将 `System.Text.Json.Nodes` 与 `System.Linq` 打入三端 Release 产物）。
  - **清理 GDScript 死符号**：`BootSplashOverlay.gd:11-12`（`BASE_LOGO_REL`/`PROGRESS_LOGO_REL`）、`MapLayer.gd:95-104`（`_decode_u32`）、`PictureStage.gd:1484-1485`（`_pose_position`）、`PlayOverlays.gd:2000-2005`（旧 ZIP/SAV 按钮回调）。
  - **清理 C# 死符号**：`GameSession.cs:101-102`（`SaveUiPictureFirst/Last`）、`:346,361,376,532,537`（`_titleMenuInstance`/`_lastChoices`）、`:1129` 未使用形参 `path`。
  - **清理废弃工具与构建脏文件**：归档/删除早期 Rust 原型目录 `tools/smoke/`、`tools/wgpusmoke/`；清理快照中残留的 `tools/**/__pycache__/*.pyc`；在 `tools/README.md` 标注 `copyright_audit.py` 已废弃并修正 `env.sh` 描述；同步 `tools/sync_boot_assets.py:30-31` 旧图标比例 `0.62 → 0.72` 或标明仅作纯黑占位。

---

## 三、注释与文档治理清单

严格遵循 `AGENTS.md:27-32` **“三不写、两保留”**（不写过去式叙事/临时编号/废话，保留 WOLF 引擎与零售数据非显然硬约束及安全不变量）。

### 3.1 必须立即修正的过时/事实错误注释与文档（15 处）

| 位置（`file:line`） | 现状问题 | 修正方向 |
| :--- | :--- | :--- |
| `PictureStage.gd:1207-1209` | 仍写“占用槽位过渡从透明开始”，与 `D-105` ④ 直接矛盾 | 改为说明“仅先前不可见槽位从透明开始，已可见槽位沿用 `prev_cur["opacity"]`” |
| `GameRoot.gd:56` | 仍写 `Whole-screen fade for 160/161/162`，与 `D-105` ② 矛盾 | 改为 `161/162 (op160 is a no-op)` |
| `ChoiceWindow.gd:5-6` & `GameRoot.gd:1030` | 仍写 `Center comes from Sys3/Sys4` 与固定 `LINE_HEIGHT`，与 `MOB-04` + `D-89` 矛盾 | 注明标准选项框锁定 `center.y = 288.0`（`MOB-04`），触控模式使用 `TOUCH_LINE_HEIGHT (36.0)` |
| `MessageWindow.gd:5-6` | 仍写固定 `960x168`，实际已是自适应气泡（712px 宽，最高 480px） | 更新为自适应气泡与 600px 居中旁白框描述 |
| `GameRoot.gd:189-190` | 写 `z_index 10..50`，实际 `LAYER_MAP = 0`（`0..50`） | 修正为 `0..50` |
| `AutoEvents.cs:29-30` | 仍写 `240/339 are allow-listed in ResumeOnLoad`，与 `D-62` 直接矛盾 | 明确 `ResumeOnLoad` 仅含 `216/217/339`，注明 `240` 因消耗 PRNG 严禁入表 |
| `EventVm.cs:1772-1773` | 写 `LoopCtx is a struct`，实际 `Instance.cs:69` 是 `sealed class` | 若顺手改为 `struct` 则保留，否则修正注释 |
| `GameSession.cs:589` | 写 `Opcode 116`，实际是 `Opcode 130` | 修正为 `Opcode 130` |
| `TextExpander.cs:11` & `EventVm.cs:365` | 写 `0 = \cdb/\sdb, 2 = \udb`，实际是 `0 = \cdb, 1 = \sdb, 2 = \udb` | 统一修正三库编号 |
| `KeyCodes.cs:84-86` | 遗漏 `D-88` 新增的 `0x08 -> Pause` | 补齐 `pause 0x08` |
| `GameClock.cs:67` | 写 `minute 0 has no leading zero`，与 `:73` `0 => :00` 相反 | 修正为 `0 -> :00, 1..9 -> :0x` |
| `SaveCodec.cs:593, 652` | 沿用早期单槽位 `slot 01` 口径 | 改为通用 1..99 槽位与 `System.json` 描述 |
| `docs/release/MOBILE_PACKAGING.md:84-88` | **高危过时**：仍写 `disable_3d=yes` 等 3 个会导致 GodotSharp 启动崩溃的参数 | 立即删除这三个参数并指向 `tools/templates/build_custom_template.py` |
| `docs/godot/RELEASE.md:38` | Windows `exclude_filter` 摘录未同步 `D-97` 的 `icon_pc_taskbar.png` | 同步 `godot/export_presets.cfg:10-11` |

### 3.2 错位与流水账注释清理 + 必须保留的高价值红线注释

- **修正错位 XML 注释**：`EventVm.cs:185` 移回 `CreateInstance`（`:193`）；`MapRuntime.cs:412-416` 移回 `TriggerCandidates`（`:470`）；`SaveCodec.cs:524-525` 补全 `<summary>` 或改为 `//`。精简 `EventVm.cs`（`:547,715,762,776,1258,1885,1904`）与 `LegacySaveExporter.cs`（`:279,352`）等自解释流水账注释。
- **严禁删除的核心约束注释**：`GameSession.cs:2126-2128`（`D-33`）、`AutoEvents.cs:59-64,163-165,178-179`（`D-62`/`D-82`/`D-103`）、`PictureStage.gd:5-13,66-67,325-328,1098,1176-1177,1372-1412`（`D-102`/`D-104`）、`InputRouter.gd:97-98,286,571-572,653`（`D-89`/`D-99`）、`ChoiceWindow.gd:87`（`MOB-04`）、`UiSkin.gd:26,383-384`、`AudioManager.gd:93-94,135-136,368`、`PlayOverlays.gd:1648-1649`、`SaveMigrator.cs:76-126`。
- **建议补齐 1 处红线盲区**：在 `EventVm.cs:1448-1455`（`case 174`）补充注释，明确说明为何不直接调用 `Host.ReturnToTitle()` 而是延迟到 `GameSession.AdvanceFrame` 帧尾执行（`D-62`），避免与相邻 `case 175` 混淆被误改。

---

## 四、全链路游戏性能管线梳理与优化方案

### 4.1 五条管线核心瓶颈与优化措施

1. **渲染与场景图管线**：
   - `PictureStage.gd:384,709-725,1875`：`_sort_band_by_number` 每次建图全量解析 `"Pic%d"` 并对每个节点 `move_child`（$O(M \cdot N \log N)$）→ 改在 `meta` 存整型 `slot_id`，单节点插入仅 1 次 `move_child`，读档末尾统一排 1 次。
   - `PictureStage.gd:265,299,1489,1587`：`tick()` 每帧遍历全部槽位、`tick_screen_tint()` 静止期仍重写颜色 → 维护 `_animating_slots` 活跃集合使静止帧 $O(1)$ 返回，对属性变化做脏比较。
   - `MessageWindow.gd:243-265,504-522`：`\.` 停顿期每帧空重绘，且逐字调 `draw_string_outline`+`draw_string`（60 字 = 120 次调用/帧）→ 停顿期跳过 `queue_redraw()`，合并同行同样式连续字符批量绘制（调用降 10–20×）。
   - `ChoiceWindow.gd:101,215,250-322`：单次重绘重复解析 5–6 遍富文本，`hover_at()` 无条件重绘 → `open()`/`set_touch_mode()` 时缓存解析结果，仅选中变化时重绘。
   - `MapLayer.gd:114,177-206` & `PlayOverlays.gd:1129,1265`：非调试态切图仍全格 `set_cell()` 且逐格跨语言调 `Mask(x,y)`（2,500 次）；抽屉/存档栏每帧重写 `Button.text` → 非调试态 `visible = false` 跳过建格 + `TerrainBridge.GetAllMasks()` 一次回传；UI 更新加状态签名脏检查。
   - `GameRoot.gd:993-1027`：移除 `_thumbnail_source_image()` 冗余 `.duplicate()`（省高 DPI ~10 MB 拷贝）；`op161` 离屏冻结纹理与 BlendMode 批处理打断待实机 profiling（`needs-runtime`）。

2. **资源加载、纹理与内存管线**：
   - `AssetDB.gd:118,818-835`：LRU 用数组线性 `erase`/`pop_front` → 改用 Godot 4 保序 `Dictionary` 实现 $O(1)$ LRU。
   - `PictureStage.gd:511-591`：`_measure_text()` 无缓存 → 增加有界（256 条）只读布局 LRU 缓存。
   - `PictureShapes.gd:109-115`：`SQUARE_FRAME` 在 GDScript 逐像素填充（全屏达 58.9 万次循环）→ 改为矢量 `Control` 4 条 `draw_rect` 绘制 1px 边框。
   - `BootSplashOverlay.gd:275` / `AssetDB.gd:486` / `UiSkin.gd:190`：冷启动将 `media.pak` 独立打开并解析全量索引 **3 次** → 共享单一 `MediaPakReader` 实例，`UiSkin` 优先直读 `user://cache/Lolita.ttf`。
   - `MediaPakReader.cs:132,441,621,646`：逐字节 XOR/CRC32；Android 走 `GodotFileAccessStream` 时 `_file.GetBuffer(len)` 破坏 `ArrayPool` 导致大图进 LOH → 改为 8 字节 `ulong` XOR + Slicing-by-8 CRC32（提速 4–8×），Android 按 64 KB 分块读入 `rented` 缓冲（`needs-runtime`）。

3. **跨语言桥接与 C#/GDScript 主循环管线**：
   - **【最重 P0】`GameSession.cs:454,493-503` & `GameRoot.gd:1202`**：地图态每逻辑帧执行 2 次同步 `File.Exists`（120 次/秒）+ C#→GD 反射回调 + 60 次/秒 `print()` 刷屏 → 缓存 `_hasSaveCache`（仅写/删/导档失效），`UpdateMapHud` 仅状态变更时回调且默认静默。
   - **【高优缺陷】`GameRoot.gd:389-395, 2080-2085`**：15 FPS 节能档位因 `delta` 截断上限写死 `STEP * 2.0`，导致逻辑仅以 30Hz（**0.5× 慢速**）运行 → 按 `target_fps()` 动态设置追赶步数上限保持 60Hz 逻辑与 Oracle 一致，并在多步循环末尾合并提交 1 次 `_render_picture`。
   - **【每帧跨边界与 C# 热路径 GC】**：
     - 合并每帧 22+ 次 GDScript↔C# 调用为单次 `BeginFrameInputPacked` + 单次帧尾状态打包查询；`HasEvent(131)` 去 LINQ `.Any` 并在 `GameRoot` 复用；`_system_ui_visible()` 由 `PictureStage` 维护计数器 $O(1)$ 返回（替代 600 次循环）。
     - `EventVm.cs:326` `PersistCommonSelf` 每次结束调用 12 KB `SelfVars.Clone()` → 改为已有槽位原地 `CopyFrom` 复用。
     - `GameSession.cs:406-414` 与 `EventVm.cs:362,1888,1907` 消除每帧 lambda 闭包、`ReapFinished` 双重 `Instances.Find` 改为复用零分配 `FindInstance(id)`；`CallDepth`（`EventVm.cs:169`）改用 `stackalloc`；空参返回 `Array.Empty<T>()`。
     - `AutoEvents.cs:150-245` `Sync` 每帧单次遍历 `vm.Instances` 填充复用 `HashSet<int>`，将 $O(E \times I)$ 降至 $O(E + I)$（严守 `D-33`/`D-62`/`D-82` 分支语义）。
     - `BattleWiring.cs:131,174,232` 复用静态 `DbOp` 与 `GameDatabase` `EmptyNum`/`EmptyStr` 单例或 `TryReadInt` 快速路径；`TextExpander.TryParseEscape` 改 `ReadOnlySpan<char>` 切片。

4. **音频管线**：
   - `AudioManager.gd:95-99`：切曲无条件 `cached.duplicate()` 致大音轨瞬时双倍内存 → 仅在同一缓存流被另一长音轨同时占用且循环点不同时才克隆。
   - `AudioManager.gd:208-237`：退后台清理活跃 Tween 与 SE（详见 §1.2）。

5. **启动耗时与移动端包体/构建管线**：
   - `GameRoot.gd:127,179-301`：`_start_game()` 单帧同步加载 `AssetDB` + 解压解析 `programs.json.br`/`database.json.br` 导致启动进度条假死 → 拆分为分帧（`await process_frame`）或后台线程解析并结合共享 `MediaPakReader`（`needs-runtime`）。
   - 可选包体探索（均须 `needs-runtime` 回归确认不触发 `NativeMethodBindNotFoundException`）：评估 iOS/Windows 开启 `lto=thin`、对比 `optimize="size"` vs `"speed"`、评估关闭 `module_svg`/`module_tga`/`module_jolt_physics` 及 `.NET PublishTrimmed`。

### 4.2 性能优化优先级速查表

| 优先级 | 优化项 | 核心位置 | 预期收益 | 实机验证 |
| :---: | :--- | :--- | :--- | :---: |
| **必做 P0** | 消除 `UpdateMapHud` 每帧 `File.Exists` 与 60Hz `print()` 刷屏 | `GameSession.cs:454,493`、`GameRoot.gd:1202` | 消除主线程磁盘 I/O 与 logcat 阻塞 | 否 |
| **必做 P0** | 修复 15 FPS 档位 0.5× 慢速 + 多步合并渲染提交 | `GameRoot.gd:390,2080`、`PictureStage.gd:1574` | 恢复低帧率正确节奏并省 GPU/CPU | 否 |
| **必做 P1** | `PersistCommonSelf` 原地复用 + 消除每帧闭包 + `AutoEvents.Sync` $O(E+I)$ | `EventVm.cs:326,1888`、`GameSession.cs:406`、`AutoEvents.cs:150` | 大幅削减 60Hz Gen0/Gen1 GC 抖动 | 否 |
| **必做 P1** | 合并每帧 22+ 次跨语言调用 + `_system_ui_visible` $O(1)$ | `GameRoot.gd:476-571,1806`、`VmController.cs` | 每帧跨边界调用降至 3–4 次 | 否 |
| **必做 P1** | `_sort_band_by_number` 单插 + `tick()` 活跃槽位 + `Message/Choice` 批绘缓存 | `PictureStage.gd:265,709`、`MessageWindow.gd:511`、`ChoiceWindow.gd:215` | 消除场景树重排，对话/选项绘制降 5–20× | 否 |
| **必做 P1** | `PictureShapes` 矢量边框 + `_measure_text` LRU + `AssetDB` $O(1)$ LRU | `PictureShapes.gd:109`、`PictureStage.gd:511`、`AssetDB.gd:818` | 消除 58.9 万像素循环与高频测宽 | 否 |
| **必做 P1** | 启动复用 `MediaPakReader` + 分帧 `_start_game` + `MediaPakReader` 8B XOR/分块读 | `BootSplashOverlay.gd:275`、`UiSkin.gd:190`、`MediaPakReader.cs:132,646` | 消 3 次开包、提速 4–8×、消 Android LOH 抖动 | `needs-runtime` |
| **必做 P1** | `MapLayer` 非调试跳过建格 + `PlayOverlays` 脏检查 + `AudioManager` 按需克隆 | `MapLayer.gd:114,192`、`PlayOverlays.gd:1129`、`AudioManager.gd:95` | 消切图千次桥接调用与切曲双倍内存 | `needs-runtime` |
| **可选 P2** | 扩大 `low_processor_usage_mode` 静止待机覆盖、`op161` 纹理复用、`TakePicturesJson` 扁平化、模板深度裁剪 | `GameRoot.gd:347,909`、`VmController.cs:545`、`custom_2d_mono.py` | 降待机功耗、TBDR 停顿与包体 | `needs-runtime` |

---

## 五、历史决策与额外优化防冲突红线矩阵（`D-01`–`D-105` & `MOB-01`–`MOB-04`）

后续 Agent 在执行本报告任意重构、清理或优化时，**绝对不可触碰**以下硬约束：

| 领域 | 红线来源 | 不可妥协的硬约束 |
| :--- | :--- | :--- |
| **核心与 Oracle** | `D-02, D-17, D-33, D-62, D-82, D-103` | ① 禁止 GDScript 复制 VM/RNG 逻辑；② 所有实机增强必须受 `!ScriptedInput` 或独立开关隔离，守住 149,655 / 989,439 步 Oracle 100% 逐帧一致；③ `StartNewGameNow` 严禁清空 `AutoEvents` `_latched`/`_running`；④ **`CE240` 严禁加入 `ResumeOnLoad`**；⑤ `LoopVisualPainters == false` 严禁加 `!alive` 守卫；⑥ `174 ReturnToTitle` 必须延迟到 `AdvanceFrame` 帧尾 |
| **数据库与地图** | `D-21, D-26, D-35, D-39, D-88` | ① `Data type0` 保持 18 列原貌；② `\cdb`/`\udb` 走 `IHost.DbText`；③ `MapChip/` 严禁进生产/发布包；④ `Lwsmf.csproj` 保持 `JsonSerializerIsReflectionEnabledByDefault=false` + `IsAotCompatible=true`，新增序列化类型必须注册 `LwsmfJsonContext` |
| **存档与故障** | `D-13, D-23, D-55, D-61, D-84, D-88, D-90` | ① 发布恒 `StrictMode=true`，故障态禁写档；② `CSelf5..9`（`System.sav`）路由 `system.json`，快存独占 `quicksave.json` 不冲突 `save_01.json`；③ `SaveState` v2 持久化 `db_overlays`，原版 `.sav` 生产导入 `rejectBadChecksum=true`；④ `LWsmf_SAVE_DIR` 保持运行时动态读取 |
| **图片、转场与 UI** | `D-42, D-54, D-70, D-72, D-78, D-102, D-104, D-105`, `MOB-04` | ① 保持 `QueuePictureSignals=true` + `TakePicturesJson()`（严禁恢复跨语言 `PictureRequested` 防崩溃）；② `op150` `action==3` 为 `DelayReset` 不删槽位，已可见槽位重绘不归零透明，`124` field 2/3 返回像素尺寸；③ `op160` 保持 no-op，`_is_screen_tint_ui` 仅白名单区间（守住 `10003` 在 `6000` 之上）；④ 相邻 `101→102` 同屏，标准 `ChoiceWindow` 保持 `center.y == 288.0`（`MOB-04`） |
| **输入、触控与音频** | `D-69, D-78, D-87, D-89, D-91, D-99, D-105`, `MOB-01`–`MOB-03` | ① `emulate_mouse_from_touch=false`（`MOB-02`）；② 保留 `TouchSession` 6 态机与 12 帧非对话长按（`MOB-01`），禁超时驱逐 `POINTER_HOLD`/`CONFIRM_HOLD`；③ 保留 `MOB-03` 跳过重复 `CE325`、首次轻点不吞未知菜单与战斗两段触控；④ `SoundChannel` 序恒为 `Bgm=0, Bgs=1, Se=2`，`tempo<=0` 归一 100；⑤ 保持 `D-91` `F2..F12` 热键布局 |
| **品牌、构建与合规** | `D-65, D-92, D-93, D-97, D-100, D-101` | ① Windows 公司/版权固定 `Inusuku`，产品名 `妹相随～黑白世界的缤纷冒险～`，移动显示名 `妹相随`；② SCons **严禁** `disable_3d`；③ 严禁提交商业资产/个人路径/开源许可声明 |

---

## 六、分阶段实施路线图与统一验收门禁

建议本地 Agent 按以下 4 个独立提交批次推进，每批均可独立回归验收，避免大爆炸改动：

1. **批次 1（P0 立即止血 · 约 0.5 天）**：
   - 修复 Android 自定义模板 Swappy 报错（`build_custom_template.py` + `test_mobile_tools.py` 或 `custom-templates.yml`）；
   - 修复 `ci.yml:61` `bash -n` 循环与 `py_compile` 全量覆盖；
   - 修复 `InputRouter.gd:609-611` 漏 `clear_touch_state()`、`PictureStage.gd:1270` `scale_mode` 判定、`PictureStage.gd:674` 前景槽过滤区间。
2. **批次 2（三端稳定性与高收益性能必做 · 约 1–1.5 天）**：
   - 消除 `UpdateMapHud` 每帧 `File.Exists` + 60Hz `print()` 刷屏、修复 15 FPS 慢速与多步合并渲染；
   - 落地 C# 热路径优化（`PersistCommonSelf` 原地复用、消除每帧闭包、`AutoEvents.Sync` $O(E+I)$、跨语言调用合批）；
   - 修复 `GameRoot.gd` 切后台冻结 VM、热键版本迁移、Android 返回键 3 处遗漏、`AudioManager.gd` 后台 Tween/SE 清理、C# 损坏文件边界守卫与大小写回退、iOS `Info.plist` 重复键。
3. **批次 3（渲染/内存/启动性能进阶 · 约 1 天）**：
   - 落地 `PictureStage` 单节点插入排序 + 活跃槽位集合 + `_measure_text` LRU、`MessageWindow` 批量绘制、`ChoiceWindow` 缓存、`PictureShapes` 矢量边框、`AssetDB` $O(1)$ LRU、`MapLayer` 非调试跳过建格、共享 `MediaPakReader` + 分帧启动 + `MediaPakReader` 8 字节 XOR / Android 分块读。
4. **批次 4（架构解耦、死代码清理与注释/文档治理 · 约 1 天）**：
   - 按 §2.1 拆分超大文件（`GameRoot.gd`、`PlayOverlays.gd`、`PictureStage.gd`、`GameSession.cs`、`EventVm.cs` `partial`、`GameDatabase.cs`）；
   - 清理 `GDScriptHost.cs`、迁移 `RecordingHost`/`TraceRecorderHost` 至 `tests/`、统一 `AtomicFileIo` 与 `IsSafeAssetPath`、清理废弃工具；
   - 按 §3.1 修正全部 15 处过时注释与高危文档，补齐 `EventVm.cs:1448` `D-62` 红线说明。

### 统一验收门禁（每批次完成后执行，`needs-runtime`）
- **C# 构建与单元测试**：`dotnet build godot/Lwsmf.csproj -c Release -warnaserror`（0 警告 0 错误）+ `dotnet test`（含 `VmTest`、`AutoEventsTest`、`SaveLoadTest`、`SaveImportTest`、`M4FullRouteTraceTest`）。
- **Godot 双模式全量回归**：`bash tools/godot_check.sh` 与 `LWsmf_RENDER=1 bash tools/godot_check.sh`（确认 `GameRootTest`、`InputRouterTest`、`LayerOrderTest`、`PictureStateTest` 等全绿）。
- **工具链离线检查**：`python3 -m compileall -q tools`、`python3 -m unittest discover -s tools -p "test_*.py"`、`for f in tools/*.sh; do bash -n "$f"; done`。
- **实机与 CI 验证（`needs-runtime`）**：触发 `.github/workflows/custom-templates.yml` 验证 Android arm64 模板绿灯；在 Android/iOS 真机核验冷启动进度、15/30/60 FPS 节奏、切后台音频/时钟恢复、战斗两段触控与 `LWsmf_PROFILE=1` 帧耗基线。
