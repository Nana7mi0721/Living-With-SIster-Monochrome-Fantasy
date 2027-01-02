<div align="center">

# 《妹相随～黑白世界的缤纷冒险～》现代重构引擎

[English](README_EN.md) | [简体中文](README.md)

<p align="center">
  <a href="https://dotnet.microsoft.com/"><img src="https://img.shields.io/badge/Language-.NET%208.0%20C%23%20%7C%20GDScript-purple.svg" alt="Language"></a>
  <a href="https://godotengine.org/"><img src="https://img.shields.io/badge/Engine-Godot%204.7.2%20Mono-blue.svg" alt="Engine"></a>
  <a href="#"><img src="https://img.shields.io/badge/Platform-Windows%20%7C%20Android%20%7C%20iOS-brightgreen.svg" alt="Platform"></a>
  <a href="CHANGELOG.md"><img src="https://img.shields.io/badge/Release-v0.1.2-blueviolet.svg" alt="Version"></a>
  <a href="https://github.com/Nana7mi0721/Living-With-SIster-Monochrome-Fantasy/actions/workflows/ci.yml"><img src="https://github.com/Nana7mi0721/Living-With-SIster-Monochrome-Fantasy/actions/workflows/ci.yml/badge.svg" alt="CI"></a>
  <a href="DISCLAIMER.md"><img src="https://img.shields.io/badge/License-Proprietary%20%2F%20Non--Commercial-red.svg" alt="License"></a>
  <a href="AGENTS.md"><img src="https://img.shields.io/badge/Docs-Comprehensive-orange.svg" alt="Docs"></a>
</p>

《妹相随～黑白世界的缤纷冒险～》（Living With Sister: Monochrome Fantasy，いぬすく 2023）的高性能现代化重构运行时。

基于 **Godot 4.7.2 Mono** 架构（**.NET 8 C# 确定性事件内核** + **GDScript 呈现层**），以原版 WOLF RPG 行为为目标做高保真对齐（已知差异集中登记于 [`godot/core_cs/GameSpecificPatches.cs`](godot/core_cs/GameSpecificPatches.cs)），同时提供高分辨率无级缩放、平滑帧率、多端触控与现代化键鼠交互。

> ⚠️ **注意**：本项目为**非商业性同人重构与逆向工程研究项目**，**不采用任何开源许可证**（保留所有权利）。仓库源码与 Git 包体中不包含任何明文商业媒体资源；官方分发安装包体在打包阶段从合法持有的原版数据生成并携带转换后的运行资源（`game_data/` 与 `media.pak`），不通过 Git 源码仓库分发。详见 [版权与免责声明](#-版权与免责声明)。

</div>

---

## 📑 目录

- [✨ 核心亮点](#-核心亮点)
- [🏛️ 系统架构](#️-系统架构)
- [📁 仓库目录结构](#-仓库目录结构)
- [🎮 玩家下载与运行指南](#-玩家下载与运行指南)
- [🛠️ 开发者源码构建与测试](#️-开发者源码构建与测试)
- [📚 文档导航中心](#-文档导航中心)
- [🤝 参与贡献](#-参与贡献)
- [📄 版权与免责声明](#-版权与免责声明)

---

## ✨ 核心亮点

- **⚡ 确定性 C# 事件虚拟机（Event VM）**
  - 自研高性能字节码虚拟机，保障无帧率依赖的确定性执行。
  - 覆盖原版全部 **550 个公共事件**、**73 个地图事件** 与 **169,831 条底层逻辑指令**。
- **🎨 复合差分立绘高保真还原**
  - 按 WOLF 图层语义还原数十层复合差分立绘叠加、图层变换、色调滤镜与 Alpha 混合公式。
  - 完备支持富文本排版、动态换行、字体缩放与黑边描边样式。
- **📱 全平台现代化体验、自动播放与原生手柄支持（试验性）**
  - 支持 **Windows 桌面**、**Android** 与 **iOS** 移动端原生运行，内置空闲自动降帧、切后台内存裁剪、按需贴图恢复、异步预取、音频路由断播自愈与 iOS `bg_resume` 存活快照。
  - **7 级总音量与独立三轨混音**：点击游戏内左上角原版喇叭图标（或 `Shift+V` / 快捷抽屉 / 手柄 `Back`）可弹出音频设置面板，顶部提供可交互 7 级总音量（`0–6`，联动原版 `Sys[100..102]` / `Var[357]` 与左上角喇叭方块），下方提供 `BGM` / `BGS` / `SE` 三轨 `0–10`（11 级）独立混音与一键静音（PC 支持 `Ctrl+M`，手柄支持 `L3`）。
  - **玩家向自动播放（Auto-Read）与纯净隐藏 UI**：`Shift+A` 或快捷抽屉开关自动播放，支持慢 / 中 / 快三档按字数动态停顿；手动点击或按键推进对话时保持开启并重置当前句计时，遇选项 / 弹窗 / 切后台 / 隐藏 UI 时自动暂停并随后恢复；可通过 `Shift+S`、左键/轻点右上角 `AUTO` 胶囊角标或快捷抽屉调速（PC 右键点击角标直接关闭）。纯净隐藏 UI 赏 CG 支持 `Shift+H` / 鼠标中键 / 双指捏合或上滑 / 快捷抽屉「隐藏 UI 赏 CG」 / 手柄 `X`。
  - **原生手柄支持（试验性，尚未经真机手柄全面验证）**：支持 Xbox / PlayStation / Switch / Steam Deck / 蓝牙手柄即插即用，具备多设备单主控隔离、断连防卡死、左摇杆主轴迟滞与 D-Pad 优先 / SOCD、时间连发、LT/RT 施密特迟滞与 Android 卡死容错、**右摇杆 `1024×576` 双轨虚拟光标**（含 `L3` 静音与 `RT`/`R3`/`LT` 点击）、日系确认/取消互换、Android Back `100 ms` 防双退、iOS GameController plist 合规与移动端 `1.5 s` 断连触控宽限；移动端支持双击空白取消、7 级层级返回与长按快进；桌面端支持 `Shift+F12` 一键导出含**崩溃黑匣子（Crash Flight Recorder）**轨迹（`[FlightRecorder]` / `[LastUncleanExit]`）的脱敏诊断报告。
- **💾 原版存档无缝双向互导与跨端传档**
  - 完备兼容原版 `.sav` 二进制存档文件结构与 HBOX `.rpgsave`，支持老存档直接载入与跨平台互导。
  - 支持本地文件导入导出、移动端系统分享，以及局域网**免扫码自动发现 + 6 位配对码直连拉取**与浏览器扫码上传。
  - 现代化原子写入快照机制（VM 状态 / 对话日志 / 三轨音频），配合 `.bak` 回退与损坏回退提示显著降低异常断电坏档风险。
- **🗜️ 极致包体压缩与零开销分发**
  - 引入无损 Brotli 高压缩数据流水线与 `WOLFDLT2` Modes 1–3 真无损差分媒体包（`media.pak` 默认降至 **347.78 MiB**），字节码与数据库体积缩减 **80%+**。
  - 配合定制裁剪的 2D / GLES3 + Mono 导出模板，缩减包体与启动开销。
- **🧩 三端原生 Mod 兼容（试验性功能）**
  - 支持本地与局域网导入 `.zip` / `.wolf` 资源包、独立系统 UI 字体通道隔离（防止残缺 Mod 字体污染系统界面）、脚本/地图覆盖（独立 Profile 存档隔离）与动态 `game_data` 原版路径存在性映射。
  - 内置多 `Data/` 补丁层一键提取、崩溃自动安全回退、`Shift+F8` / 移动端标题菜单与冷启动按住 `Shift` 强制安全模式防锁死逃生口。
- **🛡️ 公开 CI 门禁与 38 道本地全量门禁**
  - 公开 CI 门禁在每次 Push/PR 自动执行 C# 编译、静态检查、工具链单测与无商业数据 C# 核心单测。
  - 本地全量门禁需 Godot 与合法原版数据，覆盖 **38 项**无头模式（Headless）与窗口全链路冒烟测试。
  - 开发期 Rust 参考实现与 C# 运行时完成 **990,000+ 步（8,056 逻辑帧）** 确定性轨迹 SHA-256 对拍；关键指令与存档结构另对照原版反汇编与实机存档验证。Rust 参考实现已归档至 `rust-oracle` 分支，主分支不再维护或同步 Rust 代码。

---

## 🏛️ 系统架构

本项目采用**离线编译预处理 + 确定性 C# 逻辑内核 + Godot 表现层 + Oracle 对账基线**的清晰解耦架构：

```mermaid
flowchart TD
    subgraph DataPipeline["数据处理流水线 (Offline Data Pipeline)"]
        RawData["原版 WOLF 商业数据<br>(Data/*.wolf, Game.dat)"] --> Converter["Python 离线转换器<br>(converter/)"]
        Converter --> JSONData["JSON / Brotli 确定性字节码<br>(game_data/*.json)"]
    end

    subgraph CoreEngine["确定性逻辑内核 (C# Core VM)"]
        JSONData --> EventVM["事件调度虚拟机<br>(godot/core_cs/EventVm.cs)"]
        EventVM --> StateMachine["游戏状态机与变量存储<br>(GameSession.cs, Variables.cs)"]
    end

    subgraph Presentation["前端呈现层 (Godot 4 Presentation)"]
        InputRouter["输入路由器 (InputRouter.gd)"] --> StateMachine
        StateMachine --> PictureStage["复合立绘舞台 (PictureStage.gd)"]
        StateMachine --> MessageWindow["对话消息窗口 (MessageWindow.gd)"]
        StateMachine --> ChoiceWindow["多项分支窗口 (ChoiceWindow.gd)"]
        StateMachine --> MapLayer["地图瓦片渲染 (MapLayer.gd)"]
        StateMachine --> AudioManager["三轨混音系统 (AudioManager.gd)"]
    end

    subgraph Oracle["历史验证基线 (Archived Oracle)"]
        RustOracle["Rust 参考实现<br>(rust-oracle 分支，只读归档)"]
        RustOracle -. 990k+ 步历史轨迹比对 .-> EventVM
    end
```

---

## 📁 仓库目录结构

```text
Living-With-SIster-Monochrome-Fantasy/
├── .github/                 # GitHub Actions 自动化 CI 流水线与 Issue/PR 模版
├── converter/               # Python 离线数据工具：将 WOLF 原始二进制转换为 JSON 字节码
├── docs/                    # 引擎行为基线（BASELINE.json）
├── game_data/               # （gitignored，仓库默认不含）由 converter/ 在本地或打包阶段生成的 JSON 字节码与数据库
├── godot/                   # Godot 4.7.2 Mono 主工程
│   ├── core_cs/             # .NET 8 C# 确定性事件虚拟机、存档、ModVfs 与核心状态机
│   ├── core_cs.Tests/       # 纯 .NET xUnit 核心单元测试（无商业数据依赖）
│   ├── presentation/        # C# ↔ GDScript 与跨端原生桥接层（局域网发现/传档、iOS Picker、Mod 桥接）
│   ├── presentation_gd/     # GDScript 表现层（立绘、选项、消息、地图、音频、UI 浮层）
│   ├── scenes/              # 场景树节点与预设
│   ├── platform/ & addons/  # iOS 原生静态库源码与 Android Godot v2 导入插件
│   └── Lwsmf.csproj         # C# 工程项目定义文件
├── oracle/                  # Oracle 运行轨迹夹具与双向差分核验工具
├── tools/                   # 自动化门禁测试（godot_check.sh）、打包、多端构建与分析工具
│   ├── installer/           # Windows Inno Setup 安装包模板
│   ├── mobile/              # Android / iOS 移动端打包与环境体检工具
│   └── templates/           # 自定义 2D / GLES3 导出模板构建脚本
├── .editorconfig            # 统一代码风格与缩进规范
├── .gitattributes           # 统一 LF 换行规则与二进制文件声明
├── .gitignore               # 严格的受保护商业资产与构建生成物隔离规则
├── AGENTS.md                # 自动化开发智能体（AI Agents）协作约定
├── CHANGELOG.md             # 遵循语义化版本控制的工程更新日志
├── CONTRIBUTING.md          # 开发者贡献与代码规范指南
├── DISCLAIMER.md            # 知识产权免责声明与商业资产隔离原则
└── PLAYER_GUIDE.md          # 玩家操作说明（三端安装 / 键鼠触控 / 传档 / Mod）
```

---

## 🎮 玩家下载与运行指南

> 📖 **完整三端安装、键鼠快捷键、移动端触控手势、跨端传档与 Mod（试验性）使用指南，请直接查阅：[玩家操作说明（PLAYER_GUIDE.md）](PLAYER_GUIDE.md)**

### 1. 获取发行包

请前往 [Releases 页面](https://github.com/Nana7mi0721/Living-With-SIster-Monochrome-Fantasy/releases) 下载适合您平台的最新版本（当前版本：`0.1.2`）。

- **Windows 独立便携版 / 安装包**：解压 `LWSMF-0.1.2-windows-x64.zip` 至任意本地**纯英文路径**运行 `game\Lwsmf.exe`，或直接运行 `LWSMF-0.1.2-windows-x64-setup.exe`。
- **Android 安装包**：下载 `LWSMF-0.1.2-android-arm64.apk` 安装至设备。
- **iOS 包**：下载 `LWSMF-0.1.2-ios-arm64-full.ipa`，按无签名侧载流程安装。

Windows 版产品名为“妹相随～黑白世界的缤纷冒险～”，Android/iOS 显示名为“妹相随”。发版说明与跨端存档传档见 [`CHANGELOG.md`](CHANGELOG.md) 与 `godot/presentation_gd/SaveTransferArchive.gd`。

### 2. 准备游戏数据

> **重要说明**：本**源码仓库**仅包含引擎源码、转换器、测试与技术文档，**仓库源码与 Git 包体中均不包含任何明文商业媒体资源**（无原版图片、音频、字体等素材）。官方分发的**安装包体**在打包阶段从合法持有的原版数据生成，并携带转换后的运行资源（`game_data/` 与 `media.pak`），这些资源不通过 Git 源码仓库分发。详见 [版权与免责声明](#-版权与免责声明)。

- **使用成品发行包（Windows / Android / iOS）**：正式包只携带运行时、离线转换好的 `game_data/` 与真无损差分 `media.pak`，不包含 `converter/`、`docs/`、`tools/`、`oracle/`、测试或 NuGet 缓存；解压或安装后**直接可玩，无需安装 Python**。三端正式包均使用定制 2D Mono 导出模板，不会回退官方完整模板。
- **从源码仓库纯净构建运行**：请确保已合法购买并安装正版原作（如 Steam 安装目录 `Living With SIster Monochrome Fantasy`），先将原作 `Data` 目录解包到仓库的 `work/all/`（详见 [converter/README.md](converter/README.md)），再运行 `python -m converter all` 提取并转换数据至 `game_data/` 后启动工程。

---

## 🛠️ 开发者源码构建与测试

### 环境依赖

- **操作系统**：Windows 10/11 x64、macOS 或 Linux
- **.NET SDK**：Windows / iOS 使用 [.NET 8.0 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)；Android 构建需要 **.NET 9.0 SDK**；macOS 构建 iOS 需安装 **`dotnet workload install ios`**
- **Godot 引擎**：[Godot 4.7.2 stable Mono](https://godotengine.org/download)（请确保环境变量包含 `GODOT` 或配置 `GODOT_BIN`）
- **Python 环境**：Python 3.10+；执行打包/超分/自定义模板时需安装 `pillow`、`numpy`、`scons`

### 本地编译

```bash
# 1. 克隆代码仓库
git clone https://github.com/Nana7mi0721/Living-With-SIster-Monochrome-Fantasy.git
cd Living-With-SIster-Monochrome-Fantasy

# 2. 编译 Godot C# 核心库（0 errors, 0 warnings）
dotnet build godot/Lwsmf.csproj -c Release
```

### 运行自动化质量门禁

```bash
# 执行本地全量 38 项自动化测试（需 Godot 与合法原版数据；无头模式 + 渲染模式）
bash tools/godot_check.sh
```

---

## 📚 文档导航中心

| 专题领域 | 入口文档 | 核心内容 |
| :--- | :--- | :--- |
| **玩家指南** | [PLAYER_GUIDE.md](PLAYER_GUIDE.md) | Windows / Android / iOS 安装、键鼠/手柄/触控、音频混音、自动播放、文件与局域网传档、Mod 与黑匣子诊断 |
| **交付门禁** | [AGENTS.md](AGENTS.md) | 提交前必跑的仓库卫生、隐私审计、Python 单测与 Godot 门禁命令清单 |
| **开发贡献** | [CONTRIBUTING.md](CONTRIBUTING.md) | 架构分工、构建测试流程与资产隔离规范 |
| **工程与热键** | [godot/README.md](godot/README.md) · [godot/HOTKEYS.md](godot/HOTKEYS.md) | Godot 子工程结构、门禁测试入口与完整桌面快捷键配置 |
| **数据与工具链** | [converter/README.md](converter/README.md) · [tools/README.md](tools/README.md) | 离线转换契约与打包/测试/审计脚本索引 |
| **更新日志** | [CHANGELOG.md](CHANGELOG.md) | 版本演进与未发布改动记录 |

---

## 🤝 参与贡献

欢迎对经典游戏现代化重构与虚拟机技术感兴趣的开发者参与交流！
详细开发流程、代码风格规范与提交约定，请参阅 **[CONTRIBUTING.md](CONTRIBUTING.md)**。

---

## 📄 版权与免责声明

本项目为面向游戏引擎技术交流与跨平台虚拟机重构的**非商业性同人学习项目**，**不采用任何开源许可协议**（保留所有权利）：
- 原作游戏《妹相随～黑白世界的缤纷冒险～》及其所包含的全部角色、剧情、美术、音乐著作权均归原作者 **いぬすく (inusuku)** 所有；
- 本仓库源码与 Git 包体不含任何明文商业媒体资源；官方安装包体中的运行资源由玩家合法持有的原版数据在打包阶段生成，不通过 Git 仓库分发；用户必须合法持有正版游戏方可运行；
- 详细法律声明请阅读 **[DISCLAIMER.md](DISCLAIMER.md)**。
