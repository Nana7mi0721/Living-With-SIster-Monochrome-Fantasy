# 构建、测试与工具链索引（tools/）

本目录包含工程的自动化测试门禁、构建发布流水线、多平台打包脚本、逆向对账与分析工具。

---

## 1. 核心测试与质量门禁

| 脚本文件 | 运行环境 | 说明 |
| :--- | :--- | :--- |
| `godot_check.sh` | Bash / Git-Bash | **核心交付门禁脚本**：运行 `converter validate`、`core_cs.Tests` 纯 C# 单测与全部 38 项 Godot 自动化测试；默认开启 `UnifiedGdTestRunner` 并行加速模式（可用 `LWsmf_SERIAL=1` 拆分为单场景串行、`LWsmf_GODOT_JOBS=1` 限制并发、`LWsmf_GATE_FAST=1` 跳过 M13 长回放、`LWsmf_RENDER=1` 启用真实渲染像素校验），任一项失败即阻塞交付 |
| `run_godot_test.py` | Python 3 | 统一 Godot 测试场景启动器（带超限时限、快速失败退出码与进程树清理），单场景调试禁止裸跑 `godot --headless` |
| `run_godot_headless.py` | Python 3 | 共享无头导入/导出执行器（隔离编辑器配置、`DOTNET_ROOT` 强制注入、MSBuild 错误转储与退出挂起自愈） |
| `toolchain_env.py` | Python 3 | 共享工具链探测层（统一探测 `bash`、`.NET 8/9+ SDK`、`Godot`、`MSYS2` 路径转换与本地定制模板） |
| `release_audit.py` | Python 3 | 发行包资产完整性、结构与仓库隐私/禁运目录审计脚本（支持 `--dist` 与 `--repo-scan`） |
| `audit_programs_static.py` | Python 3 | 离线静态扫描 `game_data/programs.json`，检测高危 Opcode、循环条件与事件安全 |
| `audit_cross_platform_assets.py` | Python 3 | 跨平台（Windows / Android / iOS）素材与字体兼容性静态审查（支持 `--pruned` 适配已剪枝的无损/差分 `media.pak`） |
| `lint_decisions.py` | Python 3 | 校验全仓现行 Markdown 相对文件链接有效性；决策台账存在时额外校验 `D-NN` 编号规范 |
| `lint_repo_hygiene.py` | Python 3 | 仓库卫生机械门禁：无开源许可声明与许可文件、无未授权商业资产、UTF-8/LF 编码、注释无审查编号与过去式重构叙事、`PATCH-NN` 补丁编号同步、禁止裸跑 `godot --headless` |
| `make_asset_stub.py` | Python 3 | 自动化生成离线测试用的占位桩（Asset Stub）数据 |
| `visual_regression.py` | Python 3 | 基于 SSIM 算法的图层渲染与立绘像素级视觉回归测试 |
| `test_lint_repo_hygiene.py` | Python 3 | `lint_repo_hygiene.py` 仓库卫生规则、编码/换行、禁止资产、评论与 `PATCH-NN` 同步单元测试 |
| `test_release_tools.py` | Python 3 | `extract_release_notes.py`、`generate_release_checksums.py` 与 `.github/workflows/` 契约单元测试 |
| `test_release_tui.py` | Python 3 | `release_tui.py` 交互配置、平台计划与产物验真单元测试 |
| `test_hd_tools.py` | Python 3 | 2× 超分与 HD 资产打包脚本单元测试 |

---

## 2. 打包与发布流水线

| 脚本/目录 | 目标平台 | 说明 |
| :--- | :--- | :--- |
| `release_tui.py`<br>`release_packager.bat` | 全平台 | **交互式三端无损发包控制台（TUI/CLI）**：与底层脚本共用同一套工具链/定制模板探测规则，默认使用新版 `WOLFDLT2` Modes 1–3 差分真无损媒体（`--lossless --delta`，可用 `--no-delta` 回退）与 `--brotli`；Android 默认开启 `Gradle + LwsmfAndroidImporter v2` 完整插件打包并按需继承系统代理（支持 `--no-android-gradle-build` / 菜单 `[10]` 回退零 Gradle 快轨）；支持一键三端导出、按平台导出、一键触发/拉取 GitHub Actions `ios-unsigned.yml` 引擎壳并注入正式 `icon_mobile.jpg` 图标、活体清单重建 `media.pak` 以及统一产物验真（`--verify` / `--smoke-setup`） |
| `extract_release_notes.py` | Python 3 | 从 `CHANGELOG.md` 按 semver tag 提取发版说明（支持预发布回退到基础版本号）并生成 GitHub Release 正文，供 `.github/workflows/release-tag.yml` 调用 |
| `generate_release_checksums.py` | Python 3 | 为本地构建的发行包产物（`.zip`/`.exe`/`.apk`/`.ipa` 等）生成或校验 `SHA256SUMS.txt` |
| `lib_release_common.sh` | Bash | 三端打包共享 Shell 函数库（路径转换 `to_posix_path`/`to_win_path`、临时 `Lwsmf.sln` 启停与导出日志致命错误正则匹配） |
| `package_release.sh` | Windows | 执行 Release 编译、嵌入 PCK、清洗临时文件并打包独立分发包（自动探测 `local.env.sh` 与定制 2D 模板；支持 `--lossless`、`--delta`、`--media-pak`、`--brotli`、`--installer`、`--template`/`--official-template`） |
| `pack_media.py` | 全平台 | 从解包目录或现有 `media.pak` 打包媒体归档；`--prune-game-data` 按活体清单剔除死资产，`--lossless` 对 PNG/BMP 做像素级无损 WebP 压缩，`--delta`（配合 `--lossless`，可选 `--delta-mode exact|png-only`、`--delta-jpg-tolerance 0..2`、`--delta-webp-method 4..6`）启用 `WOLFDLT2` Modes 1–3（稠密/稀疏掩码/ZigZag 残差）跨目录多级（`depth<=3`）帧间差分与 `exact` 档 JPG→无损 WebP 优化，`--extra-root` 仅补缺失路径 |
| `benchmark_media_delta.py` | 全平台 | 只读测算脚本：对比 `exact` 与 `png-only` 两档 `WOLFDLT2`（Modes 1–3、`depth<=3`）差分压缩在活体资产上的净省字节、目录/模式/深度分布与像素差异 |
| `fix_integrity_level.ps1` | Windows | 将工作区或指定路径的 NTFS 完整性级别从 Low 重置为 Medium；`-GrantCurrentUser` 用于普通权限修复 |
| `check_mobile_env.sh` | Android / iOS | 移动端环境体检与调试 Keystore 生成入口（调用 `mobile/env_check.py`） |
| `package_android.sh` | Android | Android APK 导出构建与素材包嵌入（单脚本默认零 Gradle 快轨，支持 `--gradle-build` 启用 Gradle + v2 插件、`--build-android-plugin`、`--skip-plugin-build`；自动探测 `Godot`/`.NET 9+`/定制 2D 模板；支持 `--lossless`、`--delta`、`--media-pak`、`--brotli`、`--template`/`--official-template`） |
| `package_ios.sh` | iOS | iOS Xcode 工程导出与无签名包归档流水线（编译注入 `liblwsmf_ios_picker.a`、`Info.plist` UTI/本地网络声明与 `PrivacyInfo.xcprivacy`；支持 `--lossless`、`--delta`、`--media-pak`、`--brotli`、`--template`/`--official-template`） |
| `inject_ios_data.sh` | iOS | 面向已生成引擎壳 IPA 的本地数据注入包装脚本（调用 `mobile/ios_inject_data.py`） |
| `sync_boot_assets.py` | 全平台 | 负责**冷启动闪屏与仓库黑底占位图**（`godot/assets/boot/` 静态占位与 `--from-retail` 本地启动图/基础图标派生），不含发版正式角标/安装器海报 |
| `sync_release_icons.py` | 全平台 | 负责**正式发布应用图标与安装器海报**（从本地 `_publish` 派生 Windows 多尺寸 `.ico`/`.bin`、Android 自适应 72% 前景与浅色背景、iOS 1024 图标组及原字节直通的 `setup_welcome.png` / `setup_finish.png`） |
| `brotli_json.py` | 全平台 | 对 `game_data/*.json` 进行无损 Brotli 高压缩预处理（体积缩减 ~80%） |
| `installer/` | Windows | Inno Setup 安装包脚本模板与构建定义（`lwsmf.iss.tmpl`） |
| `mobile/` | Android / iOS | 移动端核心 Python 工具链：`env_check.py`（环境体检）、`android_data.py`（Staging 与 APK 校验）、`export_preset_template.py`（导出预设补丁）、`postprocess_android_apk.py`（16 KB 对齐与重签）、`strip_android_static_libs.py`（静态库剔除）、`ios_inject_data.py`（iOS 数据/图标注入）、`github_ios_ci.py`（Actions 引擎壳触发与拉取）、`windows_pe.py`（Win32 资源语言与校验和修正）、`test_mobile_tools.py` 与 `test_toolchain_and_ci.py`（单元测试） |
| `templates/` | 全平台 | 自定义 2D / GLES3 + Mono 极简导出模板流水线（`build_custom_template.py`、`custom_2d_mono.py`） |

---

## 3. 逆向分析、音画与本地化工具

| 脚本/目录 | 说明 |
| :--- | :--- |
| `cheat_engine/` | Cheat Engine 内存分析表、618 个具名通常变量十六进制偏移对照表与使用指南 |
| `translation/` | 多语言文本提取、差异对比与翻译覆盖流水线 |
| `upscale_assets.py` | HD 2× 高清素材放大重采样实验工具 |
| `verify_hd_manifest.py` | HD 资产清单完整性与哈希一致性核验工具 |

---

## 4. 环境与辅助脚本

| 脚本/目录 | 平台 | 说明 |
| :--- | :--- | :--- |
| `dev/` | Bash / PowerShell | 离线开发期环境辅助脚本归档目录（`env.sh`、`env.ps1`、`setpath.ps1`，用于配置历史 Rust/CMake/FFmpeg 等辅助工具链 PATH，不参与 Godot 发包） |
| `local.env.sh` | Bash | 本机私有（已 `.gitignore`）：供本地覆盖 `GODOT`、`DOTNET` 等工具路径 |
| `wolfcap.ps1` | PowerShell | 窗口捕获与运行时调试分析辅助脚本 |
