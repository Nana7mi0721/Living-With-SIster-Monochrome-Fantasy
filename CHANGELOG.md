# 更新日志（Changelog）

本项目遵循语义化版本控制（Semantic Versioning）。

---

## [Unreleased]

### 移动端高刷适配、启动与读档性能优化、跨源存档兼容修复
- **Android 15 / iOS ProMotion 高刷支持**：Android Gradle v2 插件新增原生显示模式探测（`getSupportedRefreshRates`）与 `Surface.setFrameRate` / `preferredDisplayModeId` 真实回执锁帧（`setTargetFrameRate`），iOS 启用 `CADisableMinimumFrameDurationOnPhone` 与主线程安全的 `lwsmf_ios_get_max_refresh_rate_hz`；`DisplayAndHotkeyPrefs` 按平台暴露可用档位（含 iOS `80 fps`、Android 按同分辨率模式列表），切后台/恢复强制重同步并防范 LTPO 动态降频回落。
- **冷启动 `programs.json` 流式解析与读档链路优化**：`ProgramLoader` 切换为基于 `ArrayPool<byte>` 与 `Utf8JsonReader` 的流式解析，显著降低冷启动解析耗时与托管内存峰值；读档确认弹窗期间异步预热槽位可见贴图与地图瓦片，`PictureTextLabel` 避免重复排版，`MapLayer` 延迟初始化调试图层。
- **跨源存档兼容加固**：修复 HBOX 1.2.8 导出音频目录归属（`se_akimusi2` 归入 `_bgsOnSave`、`Clock-Second_Hand03-1(Loop-1)` 归入 `_bgmOnSave`、`RAIN_&_Co` 规范化为 `RAIN___Co`，剥离 HBOX 不支持的音频避免 `AudioStreaming.js` 404 崩溃）；补齐 WOLF `.sav` 图片文本解码对 `<L>/<C>/<R>` 与 `\space[0]` 的对称还原；隔离读档缓存副本避免后处理原地污染。

### 实机体验修复、三端操作对齐与 Mod 传输/导入升级
- **音频设置接入 7 级总音量联动**：`AudioSettingsModal` 顶部升级为可交互「总音量（主音量 0–6 级）」滑块与 `-/+` 控件，调节时同步写入原版 `Sys[100..102]` / `Var[357]`、系统档与左上角喇叭方块（slot 119），下方三轨 `0–10` 独立混音仍不改动原版变量。
- **Auto 模式行为修正与显性调速入口**：手动推进对话不再退出 Auto 模式（仅重置当前句计时），遇选项/弹窗/切后台/隐藏 UI 自动暂停并恢复；右上角 `AUTO` 胶囊角标支持左键/轻点切换流速（慢/中/快）及 PC 右键关闭 Auto，新增 `Shift+S` 全局流速快捷键。
- **三端快捷键对齐与手柄试验性标注**：PC 新增 `Shift+H` 与鼠标中键纯净隐藏 UI 赏 CG、新增 `Ctrl+M` 一键静音，快捷抽屉补齐「隐藏 UI 赏 CG」入口；各文档与抽屉菜单统一将原生手柄支持标注为「试验性（Experimental）」。
- **移动端免扫码配对码输入框触控修复**：为 `_lan_peer_code_input` 显式启用数字软键盘与数字输入清洗，并在模态触控层补充 `LineEdit` 聚焦、虚拟键盘拉起/收起与回车提交。
- **Mod 专属局域网传输与免扫码直连拉取**：局域网弹窗拆分 `save` / `mod` 模式，新增受 6 位配对码保护的 `/api/peer/mods` 与 `/api/peer/mods/download` 端点及 `LanPeerClient` Mod 列表与流式拉取，支持局域网一键拉取并安装对方 Mod。
- **Android / iOS 大体积多条目 Mod `.zip` 导入修复**：解耦存档与 Mod 的原生暂存校验，Mod 通道支持最高 `512 MiB`、Central Directory 快检（上限 `32768` 条目，取消全包解压误杀）与 `1.25×` 磁盘空间检查，并将真实失败原因透传至 Mod 界面。

---

## [0.1.2] - 2026-12-18

### 跨平台原生手柄深度适配（试验性）
- **引擎与跨平台导出合规加固**：`project.godot` 显式配置 `config/quit_on_go_back=false` 与 `joypads/ignore_joypad_on_unfocused_application=true`；`export_presets.cfg` iOS plist 追加 `GCSupportsControllerUserInteraction` 与 `ExtendedGamepad` 声明；移动端手柄活跃期自动启用 `DisplayServer.screen_set_keep_on(true)` 并在切后台/断连/退出时恢复。
- **单主控隔离、断连心跳与轴向迟滞/时间连发**：`InputRouter` 引入 `active_joypad_id` 最近有效输入接管（模拟轴偏转 `> 0.35` 防微漂抢权）、`Input.joy_connection_changed` 订阅与 `GameRoot` `1.0 s` 心跳兜底、断连/失焦原子清零全键与震动；左摇杆升级为主轴迟滞死区（`0.50 / 0.30`，地图走格 `0.30 / 0.20`，`1.25×` 主副轴防斜推误偏）、D-Pad 优先 / SOCD 归零清洗及帧率无关的 `step_joypad_repeat(delta)`（`0.40 s` / `0.10 s` / 满 `1.50 s` 后 `0.055 s`，仅限方向键与 `LB`/`RB`）。
- **模拟扳机容错与右摇杆虚拟光标双轨逃生舱**：`LT`/`RT` 引入施密特迟滞（`0.50 / 0.25`）与 Android `#108982` 释放卡 `0.5` 动态基线抬升（`0.78 / 0.62` 并 `< 0.15` 自动恢复），新增 `L3` 一键静音切换与 `RT`/`R3`/`LT` 光标点击；新增独立 `CanvasLayer` 虚拟光标 `GamepadCursorOverlay`（缩放径向死区 `0.18–0.95`、`1024×576` 标定速度曲线、`2.5 s` 空闲淡出、`> 6 px` 真实鼠标无缝交接；游戏态应用内直接注入，模态窗态通过 `DEVICE_ID_EMULATION` 合成事件投递且零自激回环）。
- **日系确认/取消互换、Android Back 防双退与触控平滑切换**：`DisplayAndHotkeyPrefs` 在 `[gamepad]` 节持久化 `swap_confirm_cancel` 与 `cursor_sensitivity`（`0.5–2.0`），快捷抽屉提供即时切换并同步 Godot `ui_accept`/`ui_cancel`；`GameRoot` 对物理取消键后 `100 ms` 内的 `NOTIFICATION_WM_GO_BACK_REQUEST` 自动去重防双退；移动端手柄全部断连启动 `1.5 s` 触控 HUD 恢复宽限，并新增顶部安全区下方 `2.2 s` 非侵入连接/断开 Toast（`1.5 s` 同设备抖动合并覆盖）。

### 稳定性收尾、三轨音频设置、剪贴板存档码、自动播放与原生手柄
- **并发竞态与安全启动补齐**：`AssetDB` 在 `set_mod_vfs()`、`set_hd_enabled()` 与 `NOTIFICATION_PREDELETE` 析构前排空后台贴图预取任务；`LanPeerClient` 引入单调代际门（`LanPullGenerationGate`）彻底隔离取消后立刻重连的代际状态与 `CancellationTokenSource` 生命周期；`ModVfsBridge.GetModList()` 为安全启动态下的目录型 Mod 补齐 `InspectDirectoryHeuristics` 探测。
- **按需前台贴图恢复与异步预取**：移除前后台恢复时的整页急切贴图恢复，仅在槽位实际绘制可见时按需重载；延迟图片队列、相邻 CG/立绘帧与切图场景接入 `AssetDB.prefetch_texture_async`（只读候选探针不污染缺失统计）。
- **崩溃黑匣子（Crash Flight Recorder）与音频路由自愈**：新增 `CrashFlightRecorder`（`user://flight_recorder.log` 32 条环形缓冲、`<= 8 KB` 原子写入、自动路径脱敏与异常退出识别），将 `[FlightRecorder]` / `[LastUncleanExit]` 自动并入 `Shift+F12` 诊断报告；`AudioManager` 新增 `reconcile_audio_output()`，在前台恢复、切回焦点、取消静音及低频轮询下自愈耳机/蓝牙切设备导致的 BGM/BGS 断播并保留位置、变速与淡入淡出 Tween。
- **游戏内喇叭图标与三轨 11 级音频设置**：点击左上角原版喇叭图标（slot 118）零穿透拦截弹出 `AudioSettingsModal`（亦支持 `Shift+V`、快捷抽屉与手柄 `Back`），只读展示原版 7 级主音量（`0/6`–`6/6`），提供 `BGM` / `BGS` / `SE` 三轨 `0–10` 独立调节、一键静音与恢复默认并持久化到 `user://display_settings.cfg`（绝不改动原版 `Sys[100..102]` / `Var[357]`）。
- **剪贴板单槽「存档码」（`LWSMF1:`）**：新增零反射纯 C# `SaveCodeCodec`（`LWSMF1:<Base64Url(4B_CRC32_LE + Brotli(canonical_slot_json))>`，不含缩略图、强制 `2 MB` 解压上限与 `SaveCodec.Validate()` 门禁），接入「导出单槽 → 复制存档码」与「从剪贴板导入存档码 → 单槽选位覆盖确认 + `.bak` 原子写入」。
- **玩家向自动播放（Auto-Read）与原生手柄支持**：新增与测试 `auto_advance` 彻底隔离的自动播放（`Shift+A` / 快捷抽屉、慢/中/快三档按字数动态停顿、持久化调速、右上角轻量 `AUTO` 胶囊角标，遇选项/点击/取消/切后台自动停止）；`InputRouter` / `GameRoot` / `PlayOverlaysTransfer` 全面接入原生手柄（左摇杆 `0.45` 死区、D-pad、A 确认+长按快进、B 取消/关弹窗、LB/RB 翻页、Y 回顾、X 隐藏 UI 赏 CG、Start 快捷抽屉、Back 音频设置及模态弹窗隔离）。

### Mod 字体隔离、防锁死逃生口与补丁提取（`c16d2cc`）
- **系统 UI 字体通道隔离与空轮廓检测**：`UiSkin` 新增与剧情/Mod 完全隔离的 `system_ui_font()` / `system_ui_bold_font()` 通道及 `FontVariation` 粗体回退修复，全部覆盖浮层统一切换至系统 UI 字体；新增纯 GDScript TTF `cmap`/`loca` 空轮廓 CJK 字形检测（识别映射为 0 字节轮廓的缺字并输出明确提示）。
- **Mod 管理双行卡片与防锁死逃生口**：`PlayOverlaysMods` 改为双行卡片布局，消除长文件名裁切「删除」按钮的问题；挂载任意 Mod 时移动端标题左上角「菜单」按钮保持可见可点，PC 端挂载脚本 Mod 启动弹出 `Shift+F8` 管理提示，Windows 冷启动按住 `Shift`（或 `LWSMF_SAFE_BOOT=1`）可强制进入安全模式跳过全部 Mod。
- **多 `Data/` 补丁层探测与一键提取**：`ModVfs` / `ModVfsBridge` 自动识别压缩包内主 `Data/` 之外的可选补丁子目录（`nested_patch_dirs`），并在 Mod 卡片提供一键「提取补丁层」生成并置于主 Mod 之上的独立叠加层。
- **动态原版路径存在性映射**：`ProgramLoader` 新增 `VirtualGameDataIndex`，在 `VmController.FileExists` 中动态映射已加载 `game_data/*.json` 对应的原版 `BasicData/*.dat` 与 `MapData/*.mps` 路径。

### 性能优化、脱敏诊断、互动体验与局域网直连（`44480b0`–`942aaf8`）
- **移动端后台保活与渲染/加载性能**：新增 iOS `bg_resume` 存活快照与激进后台内存裁剪（清理音频缓存与贴图缓冲池）、空闲自动降帧（Idle FPS Throttle）、异步贴图预取及帧内脏矩形合批（Frame Dirty Batching）。
- **交互体验、Mod 冲突预览与零二维码局域网直连**：新增双指捏合 / 双指上滑纯净隐藏对话框与叠加 UI 赏析 CG（再次轻点仅恢复不误触推进）；Mod 管理新增冲突预览与覆盖文件列表；局域网传档新增 UDP 自动发现与 6 位配对码直连拉取（覆盖前预览确认）。
- **稳定性、CI 与发版自动化**：完善 `.bak` 自动回退提醒；新增 `Shift+F12`（及移动端快捷菜单）一键复制并导出脱敏诊断报告至 `user://diagnostics/`；新增 `UnifiedGdTestRunner` 加速 `godot_check.sh` 并发测试通道；CI 拆分为 `python-and-lint` / `dotnet-check`，并新增 `release-tag.yml` 及 `extract_release_notes.py`、`generate_release_checksums.py`。

---

## [0.1.1] - 2026-12-06

### 媒体瘦身、移动端热修与试验性 Mod 支持
- **347.78 MiB 真无损差分媒体包（`WOLFDLT2` Modes 1–3）**：`release_tui.py` / 打包流水线默认启用 `--lossless --delta`（Modes 1–3 稠密/稀疏掩码/ZigZag 残差 + 跨目录多级差分 + 音频原字节保留），全包体积由原 `--lossless` 基线 **493.99 MiB** 缩减至 **347.78 MiB**（净省 **146.21 MiB / -29.60%**）；同步清理历史有损 `--slim` 打包链路。
- **移动端战斗点击热修复**：修复战斗中点选技能/防御进入动作演绎后 `is_battle_touch_hover_only()` 误拦截导致的触控卡死，并在 `Var 340 == 1` 且行动按钮隐藏时禁用空白区双击误触发 `MASK_CANCEL`；`GameRootTest.gd` 新增回归用例覆盖。
- **三端原生 Mod 兼容（试验性功能）**：
  - 全平台运行时 `ModVfs` 支持本地目录与 `.zip` / `.wolf`（DXArchive v6–v8）只读挂载、UTF-8/CP932/GBK/EUC-KR 智能文本解码、多语言字体自适应与崩溃安全启动回退，并提供局域网扫码导入/管理界面；
  - 纯 C# 原生解析 `CommonEvent.dat`、`DataBase*.dat`、`SysDatabase.dat`、`TileSetData.dat`、`Game.dat` 与 `MapData/*.mps` 覆盖（含 `.cache/<script_hash>/` 增量缓存），支持 `op 122 mode=0x0500`、`op 402`、动态特征码定位 `PATCH-02`、`ignore_scripts` 语言包开关及按脚本指纹隔离的独立存档 Profile。

### 发版后整改（D-125 / D-126）
- **ScriptedInput 与 VM 语义解耦（D-125）**：新增 `DeterministicRng` / `AutoBattleCommands` / `LegacyOracleCompatMode` 显式开关，玩家路径恢复真实 WOLF 语义；`tools/godot_check.sh` 增加 live-semantics M4 长路线门禁；游戏专用补丁集中登记至 `godot/core_cs/GameSpecificPatches.cs`。
- **局域网传档服务加固**：按 IP / 全局连续 403 熔断（`429` + `Retry-After`）、`POST /upload` 仅接受 `X-Upload-Token` 请求头、请求体上限收紧至 128 MiB + 4 MiB，并新增回归测试。
- **Rust workspace 归档（D-126）**：完整 Rust workspace 归档至 `rust-oracle` 分支（标签 `archive/rust-oracle-v0.1`）；主分支移除 `Cargo.toml` / `Cargo.lock` / `rust-toolchain.toml` / `crates/` / Rust CI job 与 `tools/refresh_m4_oracle.sh`，此后不再与 Rust 代码同步。
- **测试与文档基线**：新增 7 份零售 `.sav` 脱敏检查点基线、纯 C# `core_cs.Tests` CI 单测与 `godot/core_cs/GameSpecificPatches.cs` 偏离登记清单；README / README_EN / DISCLAIMER 的媒体与版权口径统一为“仓库源码与 Git 包体无明文商业媒体，官方安装包在打包阶段携带 `game_data/` 与 `media.pak`”。
- **仓库卫生**：移除 `docs/vendor/wolfdec.zip`、`docs/vendor/wolftl.zip` 与无明确许可的 `WolfDec-master` 源码；清除活动源码审查编号并新增 lint 校验。
- **超大单文件拆分（P2-2）**：`LanSaveUploadServer.cs` 拆分为 `LanHttpProtocol` / `LanMultipartReader` / `LanUploadPageTemplate` / `LanNetworkInterfaceResolver` 四个 partial 文件；`PlayOverlays.gd` 拆分为 `PlayOverlaysBase` / `PlayOverlaysTransfer` / `PlayOverlaysImportExport` 单继承链，`PlayOverlays.gd` 仅保留入口与静态兼容转发。

---

## [0.1.0] - 2026-12-03

### 跨端架构与发版基线（2026-11-28 至 2026-12-03）
- **WOLF 游玩时长与 `save1` 标签收口（D-124）**：纠正 `SavePart2.vars3_21[0]` 为秒并保持内部 60 fps canonical 帧，修复 Steam/DLsite 导入/导出游玩时长 60× 缩放；`CE94` `save1自动存档` 改为仅对 `(48,86)` 精确对齐 `(70,105)`，覆盖 `relative` 与 Move 分支。
- **150 图片延迟与渲染精度收口（D-102–D-105）**：还原 `150` `Process Time`/`Delay`/`Delay Reset`/旋转角语义，仅对先前不可见槽位置 `0` 透明度消除闪屏；收窄 UI 染色白名单区间；落地 `op160` 空操作与移动端战斗两段触控；修复同帧子调用返回与 H 场景读档并行动画/色调恢复。
- **全仓解耦与三端无头隔离（D-106–D-107）**：拆分 `EventVm.Opcodes.*`、`SaveSlotStore`、`RetailSaveTransfer`、`PictureTextLayout`、`PictureDelayQueue`、`DisplayAndHotkeyPrefs`、`SaveTransferArchive`；新增 `tools/run_godot_headless.py` 统一隔离三端无头导出配置并自愈退出挂起。
- **多版本存档互通与两按钮向导（D-108）**：`SaveState` 升级至 `schema_version = 3`；支持 Steam（`0x8C`）/ DLsite（`0x8E`）`.sav`、Android HBOX `.rpgsave`（含 `LzStringCodec` 与 `HboxVariableMap`）与原生 `.json`/`.zip` 双向互导及事务回滚；收口 `PictureTextLayout` 自适应描边与行距基线。
- **iOS 原生修复、跨端 Staging 与局域网扫码传档（D-109–D-117）**：`IosFilePickerBridge` 改用 `NativeLibrary.GetMainProgramHandle()` + `SetDllImportResolver` 修复 iOS NativeAOT P/Invoke 断链并彻底禁止回退桌面 `FileDialog`；打通 iOS Open-In 反向导入（`UTExportedTypeDeclarations` + `PrivacyInfo.xcprivacy` 幂等注入 `pbxproj`）；落地统一跨端 `ImportStagingQueue` 与纯 .NET `LanSaveUploadServer` + 纯 GDScript `QrCodeGenerator`（含 `18080..18120` 双栈端口扫描、Slow-Loris 超时、微信 UA 遮罩与 4 字节 ZIP 魔数）。
- **Android 原生插件与三端可靠连接（D-118–D-123）**：新增 `LwsmfAndroidImporter` Godot v2 插件（`ShareTrampolineActivity` 透明中转、`LwsmfSaveFileProvider` 系统分享与本地保存双轨、4 级 DocumentsUI 直达导入调度、`AndroidLanIpResolver` 穿透 VPN 解析与 `JNISingleton` 假阴性绕过）；`release_tui.py` / `release_packager.bat` 默认开启完整 Android Gradle 构筑并继承系统代理；补齐实机 `CE 94` `save_SD_*` 同槽缩放重基准与 `save1自动存档` 局部偏移、弹窗原生触控拖拽滚动、HBOX `global.rpgsave` 游玩时长恢复、32 槽位可见上限、`op161` 转场超时兜底、iOS 故障弹窗防软锁、移动端缓冲池收窄与切后台统一裁剪、`release_audit.py` 去 PII 化及全仓活跃文档零死链收口。
- **随机数重播与全量静态收口（D-112–D-115）**：实机 SL 读档支持高精度时钟 RNG 重播（零值导入档不锁死 `seed=1`）并修复 `op121` 批量独立掷骰，保持 Oracle 100% 一致。

### 桌面端与打包调整（2026-11-24 至 2026-11-27）
- **Windows 快捷键按功能重排**：`F4` 窗口倍增、`Shift+F4` 缩放过滤、`F5` 帧率切换、`Shift+F5` 标题栏 FPS、`F6/F7/F8` 存/读/导入导出、`F9/F10` 回顾/诊断、`F11` 全屏↔最小窗口；`W` 保持移动/回顾滚动，不绑定帧率。
- **发布包内置按键说明**：Windows 包新增 `按键说明.txt`，并由发布审计强制校验。
- **多端发行资源与发行信息**：Windows 主程序/安装器、任务栏、窗口角标与 Android/iOS 应用图标改由本地 `_publish` 素材派生；移动端显示名为 `妹相随`，Windows 产品名为 `妹相随～黑白世界的缤纷冒险～`，发布者与版权方为 `Inusuku`。
- **Windows 首次启动任务栏图标修复**：`ICON_SMALL` 使用窗口角标、`ICON_SMALL2` 使用任务栏图标、`ICON_BIG` 使用大图标；除 `WM_SETICON` 外同步写入 `GCLP_HICON/GCLP_HICONSM` 窗口类图标，并在窗口注册后补发图标消息，消除 Explorer 缓存或类图标回退显示 Godot 通用图标的问题。
- **Android 自适应图标铺满修复**：前景由 `62%` 提升到 `72%`，覆盖系统可见区；背景由纯黑改为从源图四角派生的浅色，消除启动器图标黑边。
- **统一发布包名**：三端输出统一为 `LWSMF-<版本>-<系统>-<指令集>[-slim]`；Windows 安装器使用完整中文产品名，向导素材不裁切、不启用整窗背景。
- **Windows 真无损安装包**：新增 `pack_media.py --lossless`（PNG/BMP 转像素级无损 WebP，JPG/MP3/OGG/WAV 原字节保留）与 `package_release.sh --lossless --brotli --installer`；使用原版 1× 媒体，不带 `-slim` 后缀。
- **发行素材重接与紧凑安装向导**：母版目录改为 `work/all/_publish`，使用 `icon_pc_dock.png`、`setup_welcome.png` 与 `setup_finish.png`；欢迎页和完成页原字节直通，完成页按 `1807×2348` 实际比例布局而非固定 1:2。流程固定为欢迎页→目标位置→安装进度→完成页，仅简体中文、始终显示自定义路径页，并补上 Godot 预导入超时保护。
- **完成页比例与任务栏类图标修复重建**：安装器 `LayoutFinishPage()` 改回完成页真实控件 `WizardBitmapImage2`，清空默认锚点后按 `setup_finish.png` 的 `1807×2348` 比例居中；静默安装/卸载烟测通过。

---

## [0.1.0-m5] - 2026-11-20 (M5 里程碑快照)

### 优化与缺陷审查（Audit & Inspection）
- **核心交互与输入系统审计**：深入排查并定位鼠标右键 Cancel 映射遗漏、空格键误映射 Action、以及 ChoiceWindow 鼠标悬停抢占滚轮选择等 3 层输入缺陷。
- **媒体素材供应链审计**：定位到 `work/all/media.pak` 错用前作素材导致 97.4% 图片缺失的致命问题，并完成原版 23 个 `.wolf` 数据包的全景审计。
- **文本展开器与排版对齐**：定位选项框裸绘控制码、自变量空值误填充 `"0"`、`\E` 描边指令误判等 8 项核心文本缺陷。
- **仓库工程结构全面规范化**：建立工程文档体系、CI 流水线、Issue/PR 模版与 `.editorconfig` 规范。

---

## [0.1.0-m4] - 2026-11-18 (M4 长程 Soak 与 Oracle 对齐)

### 新增与重构
- **长程 Soak 自动化浸泡**：完成 90 天游戏主流程自动化无头运行验证，验证内存无泄漏与状态机确定性。
- **全结局矩阵回归**：打通 9 个结局主线与 DLC 附加剧情分支。
- **Oracle 对拍系统**：落地 C# EventVm 与 Rust 底层运行时的字节级 trace 对拍比对流水线。

---

## [0.1.0-m3] - 2026-11-16 (M3 战斗系统与全事件接入)

### 新增与完善
- **战斗系统全状态机**：完成回合制战斗逻辑调度、指令菜单、队伍技能与动态数值结算。
- **H 场景多层渲染**：实现复合差分立绘多图层精准叠加、透明度过渡与音频同步。
- **全地图事件与公共事件接入**：支持全部 550 个公共事件与 73 个地图事件的高性能调度。

---

## [0.1.0-m2] - 2026-11-15 (M2 主循环与日常交互)

### 新增
- **日常日程系统**：支持室内外地图切换、昼夜交替、时间流动与角色作息循环。
- **NPC 移动与交互判定**：落实 4 方向步进、碰触触发与朝向自适应。
- **富文本对话与选项弹窗**：接入初版 `MessageWindow` 与 `ChoiceWindow`。

---

## [0.1.0-m1] - 2026-11-14 (M1 启动与数据切片)

### 新增
- **Godot 4.7.2 Mono 架构建立**：确立以 C# 确定性核心 + GDScript 呈现层的混合架构。
- **Python 离线转换流水线**：实现从 WOLF 二进制数据向 `game_data/*.json` 的全自动转换。
- **标题菜单与存档导入**：实现 100% 像素级对齐的标题界面渲染与原版 `.sav` 二进制存档导入。

---

## [0.0.1] - 2026-10-28 (M0 原型期)

- 建立 Rust 底层解析原型库（`crates/`），完成 WOLF 二进制数据格式解密与格式规范逆向分析。
