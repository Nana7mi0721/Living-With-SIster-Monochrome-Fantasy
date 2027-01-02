# godot/ — LWSMF Remake（v0.1.2）

本目录是《妹相随～黑白世界的缤纷冒险～》Godot 4.7.2 .NET 重制版工程根目录，采用 **C# 确定性事件核心（`core_cs/`）+ GDScript 表现层（`presentation_gd/`）+ 跨端原生桥接（`presentation/`、`platform/`、`addons/`）** 架构，渲染后端统一为 `gl_compatibility`（GLES3）。

> 现行架构以本目录源码为准：已知引擎偏离集中登记于 [`core_cs/GameSpecificPatches.cs`](core_cs/GameSpecificPatches.cs)；历史决策与发布记录见 [`../CHANGELOG.md`](../CHANGELOG.md) 与 [`../AGENTS.md`](../AGENTS.md)。

---

## 1. 目录结构

| 目录 | 职责 |
| :--- | :--- |
| `core_cs/` | C# 12 确定性核心：`EventVm`、`WolfRng`、`ProgramLoader`、`MapRuntime`、`Terrain`、`SaveCodec`、`SaveSlotStore`、`SaveBatchTransaction`、`SaveMigrator`、`SaveFormatContracts`、`SaveFormatRegistry`、`NativeJsonSaveAdapter`、`WolfSaveAdapters`、`HboxRmmvSaveAdapter`、`R24WsvSaveAdapter`、`RetailSaveTransfer`、`GameSession`、`GameClock`、`AutoEvents`、`BattleWiring`、`GameSpecificPatches`、`ModVfs`、`ModConfigStore`、`WolfArchiveReader`、`WolfDataLoader`、`LanPeerDiscoveryProtocol`（含 `LanPullGenerationGate`）、`AuthFailureTracker`、`LwsmfJsonContext`（零反射 AOT 源生成） |
| `core_cs.Tests/` | 纯 .NET xUnit 单元测试（无商业数据依赖，覆盖存档原子/回退、差分媒体头、`ModVfs` 分层与补丁提取、虚拟 `game_data` 映射与局域网发现/代际隔离） |
| `presentation/` | C# ↔ GDScript / 原生桥接：`VmController`、`GameSessionController`、`TerrainBridge`、`MediaPakReader`、`ModVfsBridge`、`AppPaths`、`WindowIcons`、`IosFilePickerBridge`、`ImportStagingQueue`、`LanSaveUploadServer`、`LanHttpProtocol`、`LanMultipartReader`、`LanUploadPageTemplate`、`LanNetworkInterfaceResolver`、`LanPeerDiscovery`、`LanPeerClient` |
| `presentation_gd/` | GDScript 表现层：`GameRoot`、`PictureStage`、`PictureTextLayout`、`MessageWindow`、`ChoiceWindow`、`InputRouter`（键鼠/触控/跨平台原生手柄与双轨虚拟光标）、`GamepadCursorOverlay`（`1024×576` 高优先级虚拟光标层）、`AudioManager`（三轨 0–10 独立混音与音频路由自愈）、`AssetDB`（异步预取与析构排空）、`CrashFlightRecorder`（32 条 / 8 KB 崩溃黑匣子）、`UiSkin`、`MapLayer`、`PlayOverlays`（入口转发 + `PlayOverlaysBase` / `PlayOverlaysTransfer` / `PlayOverlaysImportExport` / `PlayOverlaysMods`）、`BootSplashOverlay`、`MobileDataBootstrap`、`SaveTransferArchive`、`QrCodeGenerator`、`SetupWizard`、`DisplayAndHotkeyPrefs` |
| `platform/ios/` | iOS 原生静态库 `LwsmfIosFilePicker.mm`（`UIDocumentPickerViewController`、Open-In URL Staging、TN3179 本地网络弹窗与网卡分级） |
| `addons/lwsmf_android_importer/` | Android Godot v2 插件（Kotlin + Gradle：`ShareTrampolineActivity`、`LwsmfSaveFileProvider`、`AntiSafImportDispatcher` 4 级导入、`AndroidLanIpResolver`） |
| `tests/` | C# 核心与序列化无头测试集（`SaveLoadTest`、`SaveImportTest`、`Smoke`、`RouteTraceTest`、`M4FullRouteTraceTest`、`OracleStepTraceTest` 等） |
| `tests_gd/` | GDScript 表现层、交互与安全回归测试集（`GameRootTest`、`InputRouterTest`、`PictureStateTest`、`ImportPipelineSecurityTest`、`HSceneTest` 等） |

主场景为 `res://scenes/GameRoot.tscn`；所有游戏确定性状态只存在 `core_cs/` 单一实现。

---

## 2. 编译与门禁测试（严禁裸跑 `godot --headless`）

按照 [`../AGENTS.md`](../AGENTS.md) 交付门禁规范：

```bash
# 1. 编译 Godot C# 核心库与纯 C# 单测（Windows/iOS: net8.0；Android 需加上 -p:GodotTargetPlatform=android）
dotnet build godot/Lwsmf.csproj -c Release -warnaserror
dotnet test godot/core_cs.Tests/CoreCs.Tests.csproj -c Release --nologo

# 2. 执行无头全量核心门禁测试
bash tools/godot_check.sh

# 3. 执行 OpenGL3 渲染回归门禁
LWsmf_RENDER=1 bash tools/godot_check.sh

# 4. 单独运行指定测试场景（带超限时限与进程树清理）
python tools/run_godot_test.py res://tests_gd/GameRootTest.tscn --timeout 60
python tools/run_godot_test.py res://tests_gd/ImportPipelineSecurityTest.tscn --timeout 60
python tools/run_godot_test.py res://tests/SaveImportTest.tscn --timeout 60
```

- 严禁 agent 或脚本直接裸跑 `godot --headless ...`；单场景必须经过 `tools/run_godot_test.py`（终局长回放给 `--timeout 180 --quit-after 0`），全量回归必须经过 `tools/godot_check.sh`。

---

## 3. 操作与热键

| 按键 | 作用 |
| :--- | :--- |
| 方向键 / WASD | 地图移动（地形通行 + 事件页碰撞；点击相邻格可步进） |
| Enter / Z / Space | 确认（标题菜单、对话推进、动作键） |
| 右键 / Esc / X / Backspace | 取消 |
| F2 / F3 | 游玩倾向统计浮层 / 运行时调试浮层 |
| F4 / Shift+F4 | 窗口整数倍增（1024×576 起） / 缩放与纹理过滤切换 |
| F5 / Shift+F5 | 动态帧率档位切换（按屏幕刷新率开放 120 / 90 / 80 / 60 / 30 / 15 fps） / 标题栏 FPS 显示 |
| F6 / F7 / F8 | 快速保存 / 读取（`user://quicksave.json`） / 存档导入导出向导 |
| Shift+F8 / 启动时按住 Shift | 随时打开「Mod 管理」 / 强制安全模式启动（跳过 Mod 挂载） |
| F9 / F10 | 消息回顾 / 导出诊断快照（`user://diagnostic_snapshot.txt`） |
| Shift+A / Shift+V / Shift+M | 开关自动播放（Auto-Read）/ 三轨音频设置面板（亦可点击游戏内喇叭图标）/ 快捷抽屉菜单 |
| F11 / F12 / Shift+F12 | 全屏 ↔ 最小窗口 / 返回标题确认 / 一键导出脱敏诊断日志（含黑匣子轨迹，剪贴板 + `user://diagnostics/`） |
| 手柄（Xbox / PS / Switch / Steam Deck） | 十字键/左摇杆移动（迟滞+连发）、右摇杆虚拟光标、`A/B` 确认/取消（支持日系互换）、`RT/R3` 点击或快进、`LT` 右键/翻页、`LB/RB` 翻页、`L3` 静音、`Y` 回顾、`X` 藏 UI 赏 CG、`Start` 快捷菜单、`Back` 音频设置 |

完整说明见 [`HOTKEYS.md`](HOTKEYS.md)。

---

## 4. 高清素材层与跨端打包

- **分辨率基准**：`project.godot` 逻辑分辨率固定 `1024×576`（`canvas_items`），桌面端可选挂载外部 `<root>/media_hd.pak` 兼容层（移动端默认关闭）。
- **三端打包入口**：推荐使用 `python tools/release_tui.py`（或 Windows 下 `tools/release_packager.bat`），详情见 [`../tools/release_tui.py`](../tools/release_tui.py)、[`../tools/package_release.sh`](../tools/package_release.sh) 与 [`../tools/package_android.sh`](../tools/package_android.sh)。
