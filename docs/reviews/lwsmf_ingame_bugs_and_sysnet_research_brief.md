# 《妹相随～黑白世界的缤纷冒险～》(LWSMF) 实机 Bug 审核（纯游戏内）与系统/网络深度调研清单

* **对应代码基线**：`edb6e906`

* **分工边界**（严格按要求拆分）：

  * **第一部分（纯游戏内改造，可直接立项修复）**：逐项定位 4 个纯游戏内 Bug 的代码根因与零冲突修复方案（不触动历史红线 `D-01..D-118` / `MOB-01..04`）。

  * **第二部分（系统与网络交互，拒绝闭门造车）**：仅做当前代码客观现状摸底，并输出可直接投喂给 **Gemini 网页端 Deep Research** 的系统级技术调研清单与提示词模板。

## 第一部分：纯游戏内改造的 4 项 Bug 深度审查与修复方案

### Bug 1：PC 端自动存档栏（`save1自动存档`）SD 人物大小显示异常（溢出顶框）

#### 1. 截图与现象核对

* 截图 `{1963C6D3-B00D-4292-9EFA-3CDD2A13B5AB}.jpg` 中，`save2`、`save4` 的 SD 人物（妹妹小人）高度约 100 px、完整落在槽位框内；

* **唯独 `save1自动存档`** 的同一动作 SD 人物被放大了约 **2.0×–2.3×**（头部直接顶穿顶部标题栏，下半身被 z-order 更高的 `save2` 卡片遮挡）。

#### 2. 代码根因定位（2 条精确候选链路）

结合 `CE94`（存档界面绘制事件，先绘制/预载再通过 `op124 field 2/3` 测宽反算 `scale = 11500 / PicW`）与当前 `edb6e906` 代码，同一 PC 画面下仅 `save1` 异常放大约 2 倍，只可能落在这两条路径之一：

1. **链路 A（高概率 — `AssetDB.hd_scale` 对特定槽位/导入态所选 SD 贴图的 2× 倍率失配）**

   * 位置：`godot/presentation_gd/PictureStage.gd:644, 807, 849-850` 与 `godot/presentation_gd/AssetDB.gd:898-907`。

   * 机理：Windows 默认开启 `hd_enabled = true`。若 `save1`（图中带 `勇者先生` 标记，变量状态与 `save2`/`save4` 不同）选用的 SD 贴图在 `media_hd.pak` 或散文件目录中实际像素为 **2×**，但 `hd_manifest.json` 缺失或登记为 `scale = 1.0`，`_texture_cell_size()` 未除以 2，就会直接以 **2.0× 逻辑尺寸** 渲染并溢出。

2. **链路 B（高概率 — `PictureStage` 对 `save1` 同槽重绘/刷新时保留了未缩放的 `100%` scale）**

   * 位置：`godot/presentation_gd/PictureStage.gd:500-506, 921-934, 1094-1103` 与 `godot/core_cs/GameSession.cs:874`（`RefreshSaveUiForSlot`）。

   * 机理：正常 `save2`/`save4` 经 `CE94` 计算后的缩放约 `43%–45%`；若 `save1` 在 `op124(field=2/3)` 测宽阶段读到异常基准或经 `RefreshSaveUiForSlot(1)` 局部重绘时触发 `UNCHANGED` 继承了 `scale = 100`（`100% / 44% ≈ 2.27×`，与截图放大倍数高度吻合），就会把 SD 人物按原图 100% 画出。

#### 3. 1 分钟精确锁因与无冲突修复步骤

* 由于离线审查环境不含原版素材包（`media_hd.pak` / `programs.json`），请先在 PC 端复现截图界面后触发 `PictureStage.dump_pictures()`（已含 `D-86` 扩展列 `resolved_path | tex_size | hd_scale | split(c,r) | base_size | scale(sx,sy)`），对比 **`save1` SD 槽位与 `save2` SD 槽位** 的这 6 列：

  * **若 `tex_size` 为 2 倍但 `hd_scale == 1.0`**：补正对应贴图在 `hd_manifest.json` 的 `scale: 2.0`，并在 `tools/audit_cross_platform_assets.py` 增加 `save_SD_*` / `charicon*` 倍率校验。

  * **若 `resolved_path`、`tex_size`、`hd_scale` 一致，但 `save1` 的 `scale(sx,sy)` 为 `(100,100)` 而 `save2` 为 `(~45,~45)`**：定点修正 `PictureStage.gd:1094-1103` 的同槽重绘缩放继承或 `RefreshSaveUiForSlot(1)` 对 `CE94` 参数槽的重置，并在 `PictureStateTest.gd` 补一条回归测试（不破坏 `D-86`/`D-105`）。

### Bug 2：导出存档与导入存档选择槽位时，在移动端栏位无法滑动

#### 1. 100% 实锤代码根因

* **红线约束**：`godot/project.godot:45` 严格设置了 `pointing/emulate_mouse_from_touch=false`（`MOB-02` 红线，**严禁改回 `true`**，否则会引发移动端单指点选生成幽灵鼠标事件与误双击）。

* **缺失实现**：

  * `godot/presentation_gd/PlayOverlays.gd:1794-1798`（导入目标槽位 `slot_scroll`）与 `1846-1850`（导出单档槽位 `exp_slot_scroll`）是普通 `ScrollContainer`，内部铺满 `Button`。

  * 在 `emulate_mouse_from_touch=false` 下，Godot 4 的 `ScrollContainer` **不会自动响应 `InputEventScreenDrag`**（其内置拖拽滚动依赖鼠标模拟事件）。

  * `InputRouter.gd:684` 在弹窗打开时（`ui_touch_consumer` 为 `true`）直接放行触控事件给 UI 树；而 `PlayOverlays.gd:342-378` 的 `_input()` 只处理了右键和键盘，**完全没有对弹窗内的 `ScrollContainer` 做 `InputEventScreenTouch` / `InputEventScreenDrag` 滚动转发**，导致手指在槽位列表上滑动完全无反应。

#### 2. 无冲突根因修复方案（100% 守住 `MOB-02`）

1. 在 `godot/presentation_gd/PlayOverlays.gd` 将 `_transfer_slot_scroll: ScrollContainer` 与 `_transfer_export_slot_scroll: ScrollContainer` 存为成员变量（建议顺手纳入 `_backlog_scroll` 与快捷抽屉的 `ScrollContainer`，一并解决所有移动端弹窗滚动问题）。

2. 在 `PlayOverlays.gd._input(event)` 的 `is_modal_open()` 分支内新增轻量化原生触控拖拽滚动逻辑：

   * **`InputEventScreenTouch(pressed == true)`**：遍历当前可见的弹窗 `ScrollContainer`，若 `scroll.get_global_rect().has_point(event.position)`，记录 `_touch_scroll_target = scroll`、`_touch_scroll_finger = event.index`、`_touch_scroll_start_y = event.position.y`、`_touch_scroll_last_y = event.position.y`、`_touch_scroll_dragging = false`。

   * **`InputEventScreenDrag`**：当 `event.index == _touch_scroll_finger` 且 `_touch_scroll_target != null` 时：

     * 累计位移 `absf(event.position.y - _touch_scroll_start_y) >= 12.0` 时将 `_touch_scroll_dragging = true`（12 px 防抖阈值，避免轻点选槽被误判为滑动）；

     * 进入拖拽态后按 `delta_y = event.position.y - _touch_scroll_last_y` 更新 `scroll.scroll_vertical = clampi(scroll.scroll_vertical - int(round(delta_y)), 0, max_v)`，更新 `_touch_scroll_last_y = event.position.y`，并调用 `get_viewport().set_input_as_handled()` 消费事件。

   * **`InputEventScreenTouch(pressed == false)`**：若 `_touch_scroll_dragging == true`，消费该次抬手事件并重置状态（防止松手瞬间误触发下方 `Button.pressed` 错选槽位）；若未触发拖拽，则不消费，由 `Button` 正常响应点击。

3. 在 `godot/tests_gd/ImportPipelineSecurityTest.gd` 增加一条合成 `InputEventScreenTouch` + `InputEventScreenDrag` 验证 `scroll_vertical` 发生位移且不误触按钮的回归测试。

### Bug 3：导入存档后游玩时间丢失、变为 `0：00`

#### 1. 代码与截图联合证据

* 存档界面 `CE94` 显示游玩时间依赖 `SaveSlotStore.cs:470`：

  ```
  if (index == 29) return (int)(state.PlayFrames / 60);
  
  ```

  即 `SysVar[29]`（秒数）完全来自 `state.PlayFrames / 60`，再由界面格式化为 `H:MM`（向下取整到分钟）。

* 对照两张实机截图：

  * 截图 2 中 `栏位 01` 为 `Day 2 19:30 2739G (00:00:22)`（仅 22 秒 → 截图 1 显示 `0：00`）；`栏位 09` 已到 `Day 101` 却仅 `(00:05:09)`。

  * 这证明**源存档在导入落盘瞬间 `state.PlayFrames` 就已经是 `0`**（后面的 `00:00:22` 和 `00:05:09` 只是导入后新游玩累加的帧数）。

#### 2. 跨格式代码审计定位的 2 处真实缺口

1. **缺口 A（HBOX `.rpgsave` 导入链路 — 确认存在，`godot/core_cs/SaveFormatAdapters.cs:1063, 1864-1876`）**：

   * `ReadFramesOnSave(root)` **只**读取 `root["system"]["_framesOnSave"]`，读不到或为 `0` 就直接返回 `0`。

   * 但在实际 RPG Maker MV / HBOX 存档生态中：

     * 部分 HBOX 导出档/网页档/自动存档的 `system._framesOnSave` 缺失或为 `0`，真实游玩时长记录在同目录/同 ZIP 包的 **`global.rpgsave`** 对应槽位对象的 `playtime` 字符串（`"HH:MM:SS"`，参见本仓库导出代码 `SaveFormatAdapters.cs:1229, 1248` 自己就在写这个字段！）；

     * 然而在批量导入（`hbox_bundle` / `hbox_localstorage`）时，`SaveFormatAdapters.cs` 与 `SaveTransferArchive.gd` **完全没有解析 `global.rpgsave` 中的 `playtime` 回填缺失的 `PlayFrames`**；单文件导入也未尝试 `system._playtime` / `playtime` 等备选字段。

2. **缺口 B（WOLF `.sav` 导入链路需核验源档结构 — `godot/core_cs/LegacySaveImporter.cs:353`）**：

   * 当前代码从 `SavePart2.vars3_21[0]` 读取 `playTimeFrames`（60fps 帧数），这与 Rust Oracle (`crates/wolf-game/src/game.rs:373`) 一致。

   * **需用你实际导入的那份原版 `.sav` 或 `.rpgsave` 核实**：若你导入的是 HBOX `.rpgsave`，则 100% 命中缺口 A；若导入的是 WOLF `.sav`（尤其是 Steam/DLsite 特定版本或某些自动存档），需检查该 `.sav` 中 `vars3_21[0]` 是否本身为 `0` 而实际游玩时间落在 `SysVars[29]`（或 `SavePart2` 其它偏移）——若 `vars3_21[0] == 0` 但 `SysVars` 或其它槽位有非零时长，可在 `LegacySaveImporter.cs` 做安全回退，绝不破坏 Oracle 对齐。

#### 3. 无冲突根因修复方案

1. **完善 `SaveFormatAdapters.cs` HBOX 游玩时间提取**：

   * 扩展 `ReadFramesOnSave(JsonElement root)`：优先读 `system._framesOnSave`（>0）；若缺失或为 0，回退尝试解析 `system._playtime` / 根级 `playtime`（支持数值秒或 `"HH:MM:SS"` 字符串转 `seconds * 60L`）。

   * 在 `hbox_bundle`（ZIP / 目录）与 `hbox_localstorage` 批量导入时，若同包内存在 `global.rpgsave`（或 `RPG Global` 键），先解析出 `slot -> playtimeSeconds` 映射表；当某槽位 `.rpgsave` 自身 `PlayFrames == 0` 且 `global` 中该槽位 `playtime > 0` 时，自动回补 `state.PlayFrames = playtimeSeconds * 60L`。

2. **补充导入后 `Frames` / `SysVar[29]` 一致性保护**：

   * 确保 `ImportSaveFileToSlot` 落盘后 `state.PlayFrames` 正确写入 `save_NN.json` 的 `play_frames` 字段，且 `GameSession.ApplyLoadedState` 加载时（`GameSession.cs:1008`）`Frames` 同步恢复并立即体现在自动存档 `BuildSaveState()`（`GameSession.cs:658`）中。

3. 在 `godot/tests/SaveImportTest.cs` 补两条回归测试：① HBOX 缺失 `_framesOnSave` 但带 `global.rpgsave` `playtime="01:23:45"` 时导入后 `PlayFrames == 5025 * 60`；② 导入后读档再触发自动存档 `save_01.json` 时 `play_frames` 严格单调递增不归零。

### Bug 4：导入存档时可选槽位达到 99，限制为与实际可显示槽位一致（32 个）

#### 1. 代码全量点位梳理

* `godot/presentation_gd/PlayOverlays.gd`：共 **13 处**硬编码了 `99` 槽 / `10` 页（行 `1755, 2231, 2243, 2530, 2729, 2753, 2757, 2762, 2775, 2777, 2781, 2966, 3199`）。

* `godot/presentation_gd/SaveTransferArchive.gd`：单档写入校验行 `1484-1485`（`if target_slot < 1 or target_slot > 99`），以及解析函数行 `141, 155, 161, 181, 328, 368`。

* `godot/core_cs/RetailSaveTransfer.cs`：槽位遍历与校验行 `32, 213, 290, 524, 888, 975, 1026, 1099`。

* **注意已有测试依赖**：`godot/tests_gd/GameRootTest.gd:1192-1213` 断言 `_retail_sav_slot_from_name("SaveData99.sav") == 99` 与 `thumbnail_slot_from_name` 支持 `1..99`。

#### 2. 零冲突修复方案（既限制目标槽位为 32，又不误杀老玩家 33..99 号源档）

1. **统一常量**：在 `PlayOverlays.gd` 与 `SaveTransferArchive.gd` 定义 `const MAX_VISIBLE_SAVE_SLOTS := 32`（C# 侧 `RetailSaveTransfer.MaxVisibleSaveSlots = 32`）。

2. **严格限制所有“目标槽位选择与写入”为 `1..32`**：

   * `PlayOverlays.gd`：导入目标槽位选择器改为 **4 页 × 每页 8 槽（`01-08`、`09-16`、`17-24`、`25-32`）**，页面上限 `page_idx` 钳制在 `0..3`，标题改为 `"第 %d / 4 页（栏位 %02d - %02d）"`，提示改为 `"请选择目标栏位（1..32），已有存档的栏位将被覆盖。"`；所有 `clampi(..., 1, 99)` 改为 `clampi(..., 1, MAX_VISIBLE_SAVE_SLOTS)`。

   * **源档槽位 > 32 的优雅重映射**：保留 `_retail_sav_slot_from_name` / `thumbnail_slot_from_name` 解析 `1..99`（零破坏 `GameRootTest.gd:1192-1213`），这样当玩家从原版 WOLF 导入 `SaveData50.sav` 单档时，系统能识别它并自动建议一个 `1..32` 内的空槽位（而非直接报错拒收）；对于批量 ZIP 中包含 `>32` 的槽位，在预览与导入阶段明确跳过并给出中文提示（“已跳过超出 32 槽显示上限的存档 `save_XX`”），绝不写入看不见的黑洞槽位。

   * `SaveTransferArchive.gd:1484-1485`：将单档写入目标校验同步收紧为 `1..32`（`"目标栏位必须在 1..32 之间"`）。

   * `RetailSaveTransfer.cs`：导出列表 `ListExistingSlotSummaries` 与全量导出默认遍历 `1..32`（保持与游戏内可见槽位一致）。

## 

## 第二部分：游戏与系统 / 网络交互现状摸底 + Gemini 网页端 Deep Research 调研清单

按你的要求，以下部分**不做任何主观拍脑袋方案设计**，只做两部分工作：

1. 客观汇报当前代码（`edb6e906`）在这 3 个系统/网络点上的实际写法（作为调研输入上下文）；

2. 给出需要用 **Gemini 网页端 Deep Research** 深度调研的精确技术问题清单与可直接复制的提示词。

### 2.1 当前代码客观现状（仅供调研对照）

1. **Android 导入/导出当前实现**：

   * **导入**：`PlayOverlays.gd:2436-2445` 仅在 `not is_save` 且 `Engine.has_singleton("LwsmfAndroidImporter")` 时调用 `launch_smart_file_picker()`（当前实现为 `AntiSafImportDispatcher.kt` 的厂商文件管理器包名直拉 + `ACTION_GET_CONTENT` + `ACTION_OPEN_DOCUMENT`）；实机提示“未找到文件管理器”，需先确认当时打包是否启用了 `--gradle-build`（默认零 Gradle 轨不含插件），以及真机上 `resolveActivity` 是否因 Android 11+ Package Visibility 或厂商 ROM 限制返回 `null`。

   * **导出**：`PlayOverlays.gd:2436` 用了 `if not is_save and _is_android_platform():` —— **导出分支从未接入 Android 插件**，而是直接落入 `PlayOverlays.gd:2448` `DisplayServer.file_dialog_show`（即 Godot 内置 SAF `ACTION_CREATE_DOCUMENT`）。

   * **你的目标方向**：Android 点击导入/导出时优先拉起**系统分享/选择器面板**（选择文件来源 / 保存或分享去向），若系统无对应机制再保底使用 SAF。

2. **Android 局域网传档“识别端口失败”当前实现**：

   * `PlayOverlays.gd:2094` 显示 `"无法启动局域网传档服务：端口绑定失败"`，对应 `LanSaveUploadServer.cs:137-140` 执行 `new TcpListener(IPAddress.Any, 0); listener.Start();` 抛出 `SocketException` / `InvalidOperationException`（或 `StartServer()` 返回的 `ok == false`）。

   * 另 `LanSaveUploadServer.cs:978` 使用 .NET `NetworkInterface.GetAllNetworkInterfaces()` 枚举局域网 IPv4（在 Android 11+ / .NET 9 上也存在已知的 SELinux / Netlink 权限差异）。

3. **iOS 局域网传档另一设备扫码无法加载传输网页当前实现**：

   * `tools/package_ios.sh` **目前未向 `Info.plist` 写入 `NSLocalNetworkUsageDescription`**，也未显式配置 `NSAppTransportSecurity` / `NSAllowsLocalNetworking`。

   * `LanSaveUploadServer.cs:137` 在 iOS 上使用 .NET 8 NativeAOT `new TcpListener(IPAddress.Any, 0)` 监听随机端口，并通过 `NetworkInterface.GetAllNetworkInterfaces()` 挑选主 IPv4。

### 2.2 建议投喂给 Gemini 网页端 Deep Research 的 3 个核心调研专题

你可以把下面 **3 个专题**（或直接复制 §2.3 的一体化提示词）发给 Gemini 网页端 Deep Research，等它基于官方文档与真实开发者踩坑案例查清后再带回来一起落地方案：

#### 专题 A：Android 11–16 存档导入/导出调用“系统分享面板 / 选择器”与 SAF 兜底的真实边界

需要查清的核心知识点：

1. **导出走系统分享面板（Android Sharesheet）**：

   * 使用 `FileProvider` 将应用私有缓存目录（`cacheDir/exports/`）下的 `.sav`/`.rpgsave`/`.json`/`.zip` 暴露为 `content://` URI，配合 `Intent.ACTION_SEND` + `Intent.FLAG_GRANT_READ_URI_PERMISSION` + `ClipData`（用于 Android 10+ 分享预览与权限传递）+ `Intent.createChooser(...)` 拉起系统分享面板，用户在国产 ROM（MIUI/HyperOS、ColorOS、OriginOS、HarmonyOS/MagicOS、OneUI）和原生 Android 上，**实际能否直接分享到微信、QQ、系统“文件管理”、保存到本地/网盘**？

   * `ACTION_SEND` + `createChooser` 在 `AndroidManifest.xml` 中配置 `<provider android:name="androidx.core.content.FileProvider">` 时，与 **Godot 4.x Android Gradle 模板自带的 `FileProvider`** 是否存在 authority 冲突或 manifest merger 冲突？正确避坑命名方式是什么？

   * 若用户明确想“直接保存到手机本地指定文件夹”而非发给微信/QQ，系统分享面板的 `EXTRA_CHOOSER_TARGETS` / `EXTRA_INITIAL_INTENTS` 能否并存，还是应该在 UI/逻辑上提供“系统分享（发给微信/QQ/其他应用）”与“保存到本地（SAF `ACTION_CREATE_DOCUMENT`）”双路径或自动降级？

2. **导入侧的“选择文件来源”系统机制**：

   * Android 系统本身**没有**对称的“反向 Sharesheet（拉起微信/QQ让你选文件返回）”标准 API——`Intent.createChooser(Intent(ACTION_GET_CONTENT), ...)` 与 `ACTION_OPEN_DOCUMENT` 在 Android 11–16 及国产 ROM 上分别展示什么选择器？

   * 为什么 `Intent.resolveActivity()` 在 Android 11+ 上配合 `<queries>` 依然可能返回 `null` 或拉起失败（例如 MIME 类型 `*/*` vs `EXTRA_MIME_TYPES`、`CATEGORY_OPENABLE` 缺失、国产 ROM 精简/替换 `DocumentsUI`、以及 Godot 4 `onMainActivityResult` 回调拦截）？

   * 对比 `ACTION_GET_CONTENT` + `Intent.createChooser` vs `ACTION_OPEN_DOCUMENT`（SAF 保底）在主流国产 ROM（小米、OPPO/一加、vivo、华为/荣耀、三星）上的最新实测表现与最佳调用代码。

#### 专题 B：Godot 4.7 (.NET 9) Android 端内嵌 HTTP 服务器端口绑定失败与局域网 IP 获取

需要查清的核心知识点：

1. **为什么 `new TcpListener(IPAddress.Any, 0)` 在 Godot 4 Android (.NET 9) 上会报绑定失败或 `SocketException`**：

   * Godot 4 导出 Android 时（区分 `use_gradle_build=false` 预编译模板 vs `use_gradle_build=true` Gradle 构建），`permissions/internet=true` 是否一定写入最终 APK 的 `AndroidManifest.xml`？若未写入会报 `SocketException (13): Permission denied`（EACCES）还是其他错误？

   * 在 Android / Mono / .NET 9 上，`IPAddress.Any`（IPv4）与 `IPAddress.IPv6Any`（`DualMode = true`）、端口 `0` vs 显式高位端口段（如 `18080..18180`）是否存在绑定差异或 SELinux 限制？

2. **Android 11–16 + .NET 9 获取本机 Wi-Fi 局域网 IPv4 的可靠方案**：

   * .NET `NetworkInterface.GetAllNetworkInterfaces()` 在 Android 11+（API 30+）因 `netlink` / `/proc/net/route` 权限收紧是否存在返回空列表、漏掉 `GatewayAddresses` 或抛 `NetworkInformationException` 的已知 Bug？

   * 对比在 Godot Android 插件（Kotlin）侧通过 `ConnectivityManager.getLinkProperties(activeNetwork)` 获取当前 Wi-Fi `LinkAddress`（IPv4），再透传给 C# / GDScript 的官方推荐做法（需要 `ACCESS_NETWORK_STATE` 普通权限，无需定位权限）。

#### 专题 C：iOS 14–18+（含侧载 `.ipa`）运行内嵌 HTTP 服务供局域网其他设备扫码访问

需要查清的核心知识点：

1. **iOS 本地网络权限（Local Network Privacy）强制要求**：

   * iOS 14+ 若 `Info.plist` **未声明 `NSLocalNetworkUsageDescription`**，App 启动 TCP 监听（`TcpListener` / BSD socket）后，另一台设备访问 `http://<iPhone_IP>:<port>` 时系统的真实行为是什么？（静默丢包/连接超时，且永远不弹出「是否允许查找并连接到本地网络上的设备」弹窗？）

   * 仅监听入站 TCP Socket（passive listen）在 iOS 14–18 上**是否会触发**本地网络权限弹窗，还是必须额外主动发送一次本地网络探测（例如 UDP 广播/组播、Bonjour `NSNetService` / `NWListener` 或向局域网网关发探测包）才会触发首次授权弹窗？

2. **iOS 侧载（AltStore / SideStore / 个人签名）与 .NET 8 NativeAOT `TcpListener` 注意事项**：

   * iOS 个人免费账号/侧载签名对 `NSLocalNetworkUsageDescription` 与入站本地 HTTP 服务有没有额外 entitlement 限制？

   * 在 iOS 上使用 `NetworkInterface.GetAllNetworkInterfaces()` 时，如何准确过滤出真实 Wi-Fi 接口 **`en0`**（排除 `pdp_ip0` 蜂窝、`utun*` VPN、`awdl0` 隔空投送、`llw0`、`bridge100` 个人热点等），以及当 iPhone 开启个人热点给电脑连时（`bridge100`）应如何处理？

   * iOS 另一台设备（如另一部手机或 PC 浏览器）访问 `http://192.168.x.x:<port>` 时，`NSAppTransportSecurity`（ATS）是否只限制 App **出站**请求而不影响 App **入站**提供 HTTP 服务？以及常见“扫码打不开网页”的 3 大排查点（系统本地网络开关未授权、路由器 AP 隔离、微信内置浏览器拦截纯 IP HTTP 链接）。

### 2.3 可直接复制发给 Gemini 网页端 Deep Research 的一体化提示词

```
我正在开发一个基于 Godot 4.7 (.NET 8/9 + GDScript) 的跨平台单机游戏（Windows / Android / iOS），目前在 Android（API 24–36，含国产 ROM 如小米/OPPO/vivo/华为/荣耀/三星）和 iOS（iOS 14–18+，含个人证书侧载 IPA）上实现了存档导入/导出与局域网 HTTP 扫码传档，但实机遇到以下三个系统/网络层问题。请基于 Android/iOS 官方文档、Godot 4.x 与 .NET 8/9 已知 issue 及国产 ROM 实测资料，给出权威、可落地的技术调研报告（附官方文档或权威 issue 依据）：

1. 【Android 存档导入/导出：系统分享面板 + 选择器 + SAF 保底】
   - 导出：在 Godot 4 Android v2 Kotlin 插件中，使用 FileProvider + Intent.ACTION_SEND + ClipData + Intent.createChooser 拉起系统分享面板（Android Sharesheet）将 .sav/.rpgsave/.json/.zip 分享给微信/QQ/文件管理器的最佳实践是什么？如何避免与 Godot 4 自带 FileProvider 的 authority 冲突？若用户只想“保存到本地目录”，分享面板与 SAF ACTION_CREATE_DOCUMENT 应如何协同？
   - 导入：为什么直接查厂商文件管理器包名 + ACTION_GET_CONTENT 在 Android 11–16 与国产 ROM 上容易出现“未找到文件管理器”？用 Intent.createChooser(Intent(ACTION_GET_CONTENT)) 对比 ACTION_OPEN_DOCUMENT（SAF 保底）在国产 ROM 上的真实体验与正确 Intent/MIME/<queries> 写法是什么？

2. 【Android Godot 4 (.NET 9) 局域网 HTTP 服务器端口绑定失败 & 获取本机 Wi-Fi IP】
   - 在 Godot 4 Android（分别考虑 use_gradle_build=false 与 true 两种导出方式）中，C# 调用 new TcpListener(IPAddress.Any, 0).Start() 失败的常见系统/权限/Manifest 合并根因有哪些？
   - .NET 9 的 NetworkInterface.GetAllNetworkInterfaces() 在 Android 11+ (API 30+) 上是否存在 SELinux/Netlink 限制导致拿不到 IPv4 或抛异常？在 Android Kotlin 插件侧用 ConnectivityManager.getLinkProperties(activeNetwork) 获取当前 Wi-Fi IPv4 再传给 Godot 是否是更可靠的官方方案？

3. 【iOS 14–18+（含侧载 IPA）内嵌 HTTP 服务器被局域网另一设备扫码访问失败】
   - 缺少 Info.plist 中的 NSLocalNetworkUsageDescription 是否会导致另一设备访问 http://<iPhone_IP>:<port> 时静默超时？
   - 在 iOS 14–18+ 上，仅做被动 TCP 监听（.NET 8 NativeAOT TcpListener）是否足以弹出「本地网络权限」授权窗，还是需要配合 NWListener / Bonjour 或主动本地探测才能触发系统授权弹窗？
   - 在 iOS 上如何可靠区分 en0（Wi-Fi）、bridge100（个人热点）与 pdp_ip0 / utun / awdl0 等虚拟或蜂窝接口，避免二维码生成不可达的 IP？另外，另一台设备用微信扫码 vs 系统相机/Safari 扫码访问纯局域网 HTTP IP:Port 有哪些常见拦截坑？

```