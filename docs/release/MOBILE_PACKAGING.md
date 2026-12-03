# Android / iOS 发包工具链与环境准备说明

> **适用范围**：`Living With Sister: Monochrome Fantasy`（Godot 4.7.2 .NET C# + GDScript）
> **当前定位**：Android arm64 可安装测试包已完成构建与签名校验；触控手势、移动端内存上限与数据路径已实现，仍待真机安装/启动验收。iOS 仍采用 macOS CI 构建引擎壳、Windows/macOS 本地注入数据的方式。

---

## 1. 已配套产物清单

| 组件 | 路径 | 职责说明 |
| :--- | :--- | :--- |
| **导出预设** | [godot/export_presets.cfg](../../godot/export_presets.cfg) | `[preset.1] Android` 使用 arm64-v8a、`use_gradle_build=false`、`mobile_data/*`；桌面预设自动排除 `mobile_data/*` |
| **忽略规则** | [.gitignore](../../.gitignore) | 排除 `/godot/mobile_data/`、`/dist/`、`/work/`、`*.apk`、`*.ipa`、`*.keystore`、`*.jks` |
| **环境体检** | [tools/check_mobile_env.sh](../../tools/check_mobile_env.sh)<br>[tools/mobile/env_check.py](../../tools/mobile/env_check.py) | 探测 Godot 4.7.2 Mono 模板、.NET SDK、JDK、Android SDK、本地媒体与调试签名 |
| **Android Staging & 校验** | [tools/mobile/android_data.py](../../tools/mobile/android_data.py) | `plan` / `stage` / `verify-apk`：紧凑 JSON、项目 schema 与 `media.pak` 转专用 blob；媒体条目在 APK 内强制 `ZIP_STORED` |
| **交互式发包 TUI** | [tools/release_tui.py](../../tools/release_tui.py)<br>[tools/release_packager.bat](../../tools/release_packager.bat) | Windows/Android/iOS 三端统一交互式控制台，以真无损媒体包作为标准版，自动探测工具链与定制模板；Android 默认开启 `Gradle + LwsmfAndroidImporter v2` 完整打包并按需自动继承系统代理（支持 `--no-android-gradle-build` / 菜单 `[10]` / `LWSMF_ANDROID_GRADLE_BUILD=0` 回退零 Gradle 快轨） |
| **Android 打包** | [tools/package_android.sh](../../tools/package_android.sh) | 默认零 Gradle 快轨，支持 `--gradle-build`（Gradle + v2 原生插件）、`--build-android-plugin`、`--skip-plugin-build`、`--dry-run`、`--lossless`、`--slim`、`--media-pak`、`--brotli`、`--template`、`--debug`/`--release`、`--keystore`、`--allow-placeholder`、`--out-dir`、`--force` |
| **APK 后处理** | [tools/mobile/postprocess_android_apk.py](../../tools/mobile/postprocess_android_apk.py) | 导出后剔除编译期静态库、执行 16 KB 页对齐、以 v2/v3 重签并做布局校验；由打包脚本默认调用 |
| **静态库剔除** | [tools/mobile/strip_android_static_libs.py](../../tools/mobile/strip_android_static_libs.py) | 删除 `lib/**/*.a`，保留运行时 `.so` 与媒体条目的存储方式 |
| **iOS IPA 与数据注入** | [tools/package_ios.sh](../../tools/package_ios.sh)<br>[tools/inject_ios_data.sh](../../tools/inject_ios_data.sh)<br>[tools/mobile/ios_inject_data.py](../../tools/mobile/ios_inject_data.py) | macOS + Xcode 构建无签名引擎 IPA；Windows/macOS 通用 Python 注入 `game_data/` 与 `work/all/media.pak` |
| **CI** | [.github/workflows/ci.yml](../../.github/workflows/ci.yml) | 编译检查、决策表/文档链接检查、隐私审计、移动工具单测与打包脚本语法检查 |
| **单元测试** | [tools/mobile/test_mobile_tools.py](../../tools/mobile/test_mobile_tools.py) | 覆盖数据 staging、APK 校验、静态库剔除、后处理命令编排、iOS 注入、预设改写与 PE 资源处理 |

---

## 2. 当前 Android 0.1.0 交付包

| 项目 | 当前值 |
| :--- | :--- |
| APK | `dist/android/0.1.0/LWSMF-0.1.0-android-arm64.apk` |
| 体积 | `573,075,046 B`（约 `546.5 MiB`） |
| SHA-256 | `36C917EC102C37213EFD7DF3F595E0267EE61731D81E816D6CFC545CB42FD15C` |
| 包名 / 显示名 / 版本 | `com.lwsmf.remake` / `妹相随` / `0.1.0` |
| SDK / ABI | minSdk `24`、targetSdk `36`、arm64-v8a |
| 签名 | Debug Keystore，APK Signature Scheme v2 + v3 |
| 校验 | `ANDROID_APK_VERIFY_OK entries=384`；`zipalign -c -P 16 4` 通过；媒体条目为 `ZIP_STORED` |

该包是**可安装的 Debug 签名测试包**，不是商店发布包，也不包含正式发布签名材料。

Android 与 iOS 应用图标均由 `work/all/_publish/icon_mobile.jpg` 在打包期通过 `tools/sync_release_icons.py` 派生（Android 自适应前景图使用 72% 居中布局以覆盖系统可见区，背景取源图四角均色并限制在浅色范围，见 D-98；无发布源图时在 `--debug`/`--allow-placeholder` 下可生成占位图标）；移动端显示名统一为 `妹相随`，不沿用 Windows 完整标题。

旧 APK 的 `mipmap-xxxhdpi-v4/icon_foreground.webp` 不透明区仅 `268/432`（`62%`），且 `icon_background.webp` 为纯黑，系统可见区会露出黑色环带。2026-11-27 重建后前景不透明区为 `60..371`（`311/432`，`72%`），背景为 `#E8E8E6`；中央 `288×288` 可见区被前景完全覆盖，APK 内资源与模拟启动器圆角遮罩均已核验。

### 2.1 体积来源与裁剪口径

- 从 `work/retail_dat` 剔除 `1,215` 个未被活体清单引用的素材，共 `155,820,460 B`；剩余 `2,847` 个文件、`615,764,547 B`。
- 按 `2,689` 条活体清单以 v1 `WOLFMPK1` 重打 `media.pak`，最终 `608,297,917 B`；未使用 `--slim`、有损重编码、FLAC 替换或 `media_hd.pak`。
- 使用 Godot 4.7.2 源码构建 `module_mono_enabled=yes` 的 arm64、2D/GLES3 定制模板，模板 APK 为 `21,881,762 B`；关闭 Vulkan/D3D12/Metal/3D/3D 物理/3D 导航等未使用模块。
- Android 构建启用 `InvariantGlobalization=true` 与 `SatelliteResourceLanguages=zh-Hans;en`。
- 导出后移除 `13` 个仅用于编译的 Mono 静态归档，共 `59,922,152 B`，再执行 16 KB 页对齐与 v2/v3 重签。
- 图像继续使用裁剪后的原始 1× 零售素材，没有使用 `work/hd` 中的 2× 超分图片。

### 2.2 已验证与未验证

- 已通过：剪枝媒体重建后的 `bash tools/godot_check.sh` 38/38 门禁；`dotnet build godot/Lwsmf.csproj -c Release` 为 0 errors / 0 warnings；最终 APK 的内容、签名与 16 KB 对齐校验。
- 未验证：当前没有连接 Android 设备，因此尚未执行 `adb install`、冷启动、首启数据准备、触控与长时间游玩测试。

---

## 3. 构建与打包步骤

### 3.1 前置条件

1. 安装 .NET 9+ SDK、JDK、Android SDK（platform-tools、build-tools、NDK）与 Godot 4.7.2 Mono 导出模板。
2. 在 Godot 编辑器设置 Android SDK/JDK 路径，或设置 `ANDROID_HOME`、`ANDROID_SDK_ROOT`、`JAVA_HOME`。
3. 首次生成调试签名：

```bash
bash tools/check_mobile_env.sh --target android --setup-debug-keystore
```

4. 体检预览：

```bash
bash tools/check_mobile_env.sh --target android
bash tools/package_android.sh --dry-run
```

### 3.2 构建定制 Mono 模板（可选但用于当前交付包）

在 **Godot 4.7.2 源码树**中通过统一构建脚本 [tools/templates/build_custom_template.py](../../tools/templates/build_custom_template.py)（使用共享配置 [tools/templates/custom_2d_mono.py](../../tools/templates/custom_2d_mono.py)，或由 [.github/workflows/custom-templates.yml](../../.github/workflows/custom-templates.yml) 云端生成）。`scons`、Android NDK 与 JDK 需在 `PATH` 或环境中可用：

```bash
python tools/templates/build_custom_template.py \
  --platform android \
  --godot-src /path/to/godot-src \
  --out work/out/templates/android
```

该流水线保持 3D/Viewport 的 ClassDB 绑定完整（严禁传入 `disable_3d=yes`、`disable_physics_3d=yes` 或 `disable_navigation_3d=yes`，否则 `GodotSharp.dll` 初始化会触发 `NativeMethodBindNotFoundException`），默认启用 `swappy=no`、`lto=thin`、`generate_apk=yes` 与 `module_mono_enabled=yes`，并输出 `work/out/templates/android/android_release.apk`（`package_android.sh` 在 `--release` 模式下自动探测该路径，也可通过 `--template` 显式传入）。

### 3.3 构建可安装 APK

当前工作区已将 `work/all/media.pak` 替换为按活体清单剪枝后的 1× 真无损媒体包。推荐使用统一的交互式入口 `python tools/release_tui.py`（或双击 `tools/release_packager.bat`），也可直接运行底层脚本（两者共享同一套工具链与定制模板探测逻辑）：

```bash
# 方式一：统一 CLI/TUI（默认真无损 + Brotli + 自动探测定制 2D Mono 模板 + Gradle 完整插件包；加 --no-android-gradle-build 可回退零 Gradle 快轨）
python tools/release_tui.py --build android --verify --yes

# 方式二：直接调用底层脚本（单脚本默认零 Gradle 快轨；加 --gradle-build 可启用 Gradle + v2 插件）
bash tools/package_android.sh --debug --lossless --brotli --force --version 0.1.0
```

脚本顺序为：导出 APK → 原始载荷校验 → 剔除 `lib/**/*.a` → 16 KB 对齐 → v2/v3 重签 → 最终载荷校验 → 写入 `SHA256SUMS.txt`。

Android 目标固定为 `net9.0`，构建需使用 .NET 9+ SDK；`package_android.sh` 不继承桌面端 `local.env.sh` 的 .NET 8 `DOTNET`，自动探测同级目录或 `PATH` 中的 .NET 9+ SDK，也可用 `DOTNET_BIN` 或 `ANDROID_DOTNET` 显式指定。

若需强制使用官方 Mono 模板而非本地定制模板，传入 `--official-template`（或 `LWSMF_OFFICIAL_TEMPLATE=1`）；若需要显式指定模板文件，传入 `--template <path>`。

---

## 4. 移动端运行时适配

1. **首启数据准备**：`MobileDataBootstrap.gd` 只把约 `33.9 MB` 的紧凑 JSON、项目 schema 与字体复制到 `user://mobile_data/`；`media.pak` 标记为 `direct_res`，直接从 `res://` 读取，不再复制约 750 MB 的媒体包。
2. **媒体路径**：`AppPaths` 在 Android 将包根指向 `user://mobile_data`；`MediaPakReader` 通过 Godot 文件接口直接随机读取 APK 内媒体，避免安装后额外占用一整份 `media.pak`。
3. **显存与 HD**：`AssetDB` 使用桌面 512 MiB、Android 128 MiB、iOS 64 MiB 的分级纹理缓存；移动端默认关闭 HD 层。
4. **触控与生命周期**：已实现轻点、双指取消、侧栏滑动、滚动模拟、返回键路由、暂停自动保存与安全区避让；仍需在真机覆盖不同厂商的返回手势与横屏安全区。

---

## 5. iOS 构建简述

推荐直接通过 `tools/release_tui.py`（菜单 `[4]` 或 CLI 参数）一键完成 GitHub Actions 触发/拉取、真无损媒体与 Brotli 数据注入以及本地正式 `icon_mobile.jpg` 图标替换（不会将本地商业图标上传至仓库或 CI）：

```bash
# 一键触发 ios-unsigned.yml、等待完成并拉取引擎壳，随后注入真无损媒体 + Brotli + 正式 icon_mobile.jpg 并验真
python tools/release_tui.py --ios-ci-trigger --build ios --verify --yes

# 若云端已有成功的 ios-unsigned.yml 产物，直接拉取最新引擎壳并注入
python tools/release_tui.py --ios-ci-fetch --build ios --verify --yes
```

也可单独手动注入本地引擎壳：

```bash
bash tools/inject_ios_data.sh \
  "LWSMF-0.1.0-ios-arm64.ipa" \
  --game-data game_data \
  --work-all work/all \
  --icon work/all/_publish/icon_mobile.jpg \
  --lossless \
  --brotli \
  --out "dist/ios/0.1.0/LWSMF-0.1.0-ios-arm64-full.ipa" \
  --force
```

`--icon` 会在注入期从本地 `icon_mobile.jpg` 生成 14 种无 Alpha 通道的 `AppIcon*.png`（涵盖 iPhone `@2x/@3x`、iPad 与 `1024×1024`），并修补 `Info.plist`（移除 `CFBundleIconName`、写入 `CFBundleIconFiles`），使 iOS 加载本地正式图标同时保持 `Assets.car` 中的自定义启动页不变。使用 Sideloadly 或个人 Apple ID 签名安装。
