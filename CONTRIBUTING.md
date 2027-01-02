# 开发者贡献指南（Contributing Guide）

感谢对本项目（《妹相随～黑白世界的缤纷冒险～》现代游戏重构工程）的关注与支持！为了保持仓库的代码质量、工程结构规范与协作效率，请遵循以下流程与约定。

---

## 1. 架构总览

本仓库采用“离线转换 + 确定性 C# 内核 + Godot 呈现层”的现代化混合分工体系：

- `converter/`：Python 离线转换器（解析 WOLF 二进制数据，生成 `game_data/*.json`）
- `godot/core_cs/`：C# 12（.NET 8 / 9）确定性虚拟机调度器、存档、原生 Mod VFS 与游戏状态机（无帧率依赖，纯逻辑流转）
- `godot/core_cs.Tests/`：无商业数据依赖的纯 .NET xUnit 单元测试
- `godot/presentation/` 与 `godot/presentation_gd/`：C# 原生桥接与 Godot 4.7.2 GDScript 呈现层（视口管理、复合立绘层级、文本排版、音效混音、跨端传档与 Mod UI）
- `docs/`：引擎行为基线（`BASELINE.json`）
- `oracle/`：Oracle 运行轨迹夹具与双向差分核验工具
- `tools/`：自动化测试、发布打包、多端构建与质量门禁工具

---

## 2. 环境准备

1. **.NET SDK**：Windows / iOS 使用 .NET 8.0 SDK（推荐 x64）；Android 构建需要 .NET 9.0 SDK；macOS 构建 iOS 需安装 `dotnet workload install ios`。
2. **Godot 引擎**：Godot 4.7.2 stable Mono（.NET 支持版）。
3. **Python 环境**：Python 3.10+（运行打包/超分/定制模板另需 `pillow`、`numpy`、`scons`）。

---

## 3. 开发与测试流程

### 3.1 本地编译
```bash
# 编译 Godot C# 核心库（严格零警告，与 CI 对齐）
dotnet build godot/Lwsmf.csproj -c Debug -warnaserror
dotnet build godot/Lwsmf.csproj -c Release -warnaserror
dotnet build godot/Lwsmf.csproj -c ExportRelease -warnaserror
# Android 目标构建（需要 .NET 9.0 SDK）
dotnet build godot/Lwsmf.csproj -c ExportRelease -p:GodotTargetPlatform=android -warnaserror
```

### 3.2 运行自动化门禁测试
```bash
# 1. 仓库卫生、文档链接、隐私审计与脚本语法检查（无商业数据要求，与 CI 同步）
python tools/lint_decisions.py
python tools/lint_repo_hygiene.py
python tools/release_audit.py --repo-scan
python -m compileall -q tools converter oracle
python tools/mobile/windows_pe.py --help
find tools -name '*.sh' -exec bash -c 'status=0; for f do bash -n "$f" || status=1; done; exit "$status"' _ {} +

# 2. 纯离线单测（Python 转换器 / 工具链 + C# 核心单测）
python -m unittest discover -s tools/mobile -p "test_*.py"
python -m unittest discover -s tools -p "test_*.py"
python -m unittest discover -s converter/tests -p "test_*.py"
dotnet test godot/core_cs.Tests/CoreCs.Tests.csproj -c Release --nologo
# 若改动了 Android Kotlin 插件，同时验证 Gradle 插件单测（对齐 CI android-plugin-test）
python tools/release/android_packager.py --build-android-plugin

# 3. 执行本地全量 38 项 Godot 核心门禁测试（需 Godot 与合法原版数据）
bash tools/godot_check.sh
```

### 3.3 数据转换流水线（若更新了原始数据）
```bash
python -m converter all --root work/all --out game_data --reports reports
```

### 3.4 Rust Oracle 历史参考

Rust workspace 已归档至 `rust-oracle` 分支，仅作为历史行为对拍证据保留；主分支不再维护或同步 Rust 代码，日常开发与发布只使用 C#/.NET 运行时。

---

## 4. 协作约定与代码准则

1. **写作用域隔离**：在并行开发或多模块修复时，各任务涉及的文件范围需明确界定，避免修改冲突。
2. **资产安全与隔离原则**：
   - 绝对不要将未授权的商业游戏资产（`work/Data/`、`*.wolf` 文件）提交至版本库（已在 `.gitignore` 声明排除）。
   - 临时生成的分析探针、测试日志及截图请勿提交。
3. **提交规范**：
   - 提交信息应遵循工程化规范（`feat:`, `fix:`, `docs:`, `chore:`, `refactor:`），准确描述修改动机与涉及模块。
   - 保持中性、客观的技术描述。
4. **深入阅读**：
   - 协作指南请参阅 [AGENTS.md](AGENTS.md)。
   - 版权与无开源许可声明请参阅 [DISCLAIMER.md](DISCLAIMER.md)。
5. **无开源许可与知识产权约束**：
   - 本工程为同人重构与学术研究项目，**未授予开源许可协议**；
   - 所有贡献与交流需严格遵守非商业学习研究原则与商业资产隔离要求。
