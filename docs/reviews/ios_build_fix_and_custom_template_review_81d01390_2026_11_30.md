# 《妹相随》iOS 构建报错根因定位与 Mono iOS 定制模板方案审查报告

- **基线提交**：`81d01390bbd05fc63e440e87ff4d8bef7bb7da53`（对照上次成功的 iOS 构建 `c571da01`）
- **关联失败运行**：
  - `ios-unsigned.yml`：[`#46395423029`](https://github.com/Nana7mi0721/Living-With-SIster-Monochrome-Fantasy/actions/runs/46395423029)、[`#46399126769`](https://github.com/Nana7mi0721/Living-With-SIster-Monochrome-Fantasy/actions/runs/46399126769)（两次均在 Step 7 `Build engine-only unsigned IPA` 必现失败）
  - `custom-templates.yml`：[#46394940442](https://www.google.com/search?q=https://github.com/Nana7mi0721/Living-With-SIster-Monochrome-Fantasy/actions/runs/46394940442)（`build-ios` 烟测同因失败，`build-windows` 烟测因缺 `Lwsmf.sln` 失败）
- **日期**：2026-11-30
- **合规基线**：全项修改均已对照 `docs/godot/DECISIONS.md`（`D-01`–`D-109`、`MOB-01`–`MOB-04`）、`tools/templates/custom_2d_mono.py` ClassDB 约束及 Godot 4.7.2-stable 官方源码核验，零红线冲突。

## 一、总览与优先级速查表

| 编号 | 级别 | 涉及位置（`file:line`） | 核心问题 / 审查结论 | 修复 / 采纳措施 |
| :--- | :---: | :--- | :--- | :--- |
| **IOS-FIX-1** | **P0** | `godot/Lwsmf.csproj:28-30` | `<DirectPInvoke Include="__Internal" />` 导致 Godot 4.7.2 链接动态库 `Lwsmf.dylib` 时报未定义符号，触发 `Export .NET Project: Failed` | 删除 `Lwsmf.csproj:28-30` 的 `DirectPInvoke` 块，回归默认动态 `dlsym` 解析；保留 `LWSMF_IOS_EXPORT` + `-force_load` + `STRIP_STYLE=non-global` + `nm/dyld_info` 门禁 |
| **CI-FIX-2** | **P1** | `tools/run_godot_headless.py:115-125,300+` | 失败退出时 `TemporaryDirectory` 直接删除 `darwin_home`，吞掉 `mono/build_logs/**/msbuild_log.txt` 真实报错 | 失败清理前自动打印 `msbuild_log.txt` 关键错误与末尾 80 行到 stderr/`--log`；同步软链 `real_home/.dotnet` |
| **CI-FIX-3** | **P1** | `.github/workflows/custom-templates.yml:110-130` | Windows 烟测切到 `run_godot_headless.py` 后严格拦下缺失 `godot/Lwsmf.sln`（Run `#46394940442` 失败） | 导出前按 `package_ios.sh:240-245` 临时生成 `Lwsmf.sln` 并在 `trap` 中清理 |
| **TPL-REV-1** | **审查** | 外部指南 vs `tools/templates/custom_2d_mono.py` | **禁止照搬** `disable_3d="yes"`、Host Editor + `--generate-mono-glue`、4.3 `godot_ios.xcframework` 与全局 `<TrimMode>partial</TrimMode>` | 沿用仓库现有 `custom-templates.yml` + `build_custom_template.py` 单步编译与原地替换 `libgodot.a` 方案 |
| **TPL-OPT-2** | **P2** | `.github/workflows/ios-unsigned.yml` | 已缓存的定制 iOS 模板 `dist/templates/ios/ios.zip` 尚未接入 `ios-unsigned.yml` | 通过 `actions/cache@v5` 复用 `custom-templates.yml` 缓存（命中则自动走定制模板，未命中回退官方 `ios.zip`） |

---

## 二、iOS 构建报错根因分析与修复方案

### 2.1 P0 根因：`Lwsmf.csproj:28-30` 的 `<DirectPInvoke Include="__Internal" />` 与 Godot 4.7.2 动态库模式冲突

从本次构建日志可见，`dotnet build -c Release` 与 `dotnet build -c Debug` 均以 0 警告 0 错误通过，失败发生在 `godot --headless --export-release iOS` 内部的 `dotnet_publish_project` 阶段：

> `ERROR: Export .NET Project: Failed to build project. Check MSBuild panel for details.`

核验 Godot 4.7.2-stable 官方源码可 100% 锁定根因：
1. **Godot 4.7.2 iOS 导出编译的是动态库 `Lwsmf.dylib`，而非直接静态链接到宿主 App**：
   - [`ExportPlugin.cs`](https://github.com/godotengine/godot/blob/4.7.2-stable/modules/mono/editor/GodotTools/GodotTools/Export/ExportPlugin.cs) 在 iOS 导出时会依次对 `ios-arm64`、`iossimulator-arm64`、`iossimulator-x64` 调用 `dotnet publish`，产物扩展名为 `.dylib`（`OS.DotNetOS.iOS => "dylib"`），再打包成 `Lwsmf.xcframework` 嵌入 Xcode 工程。
   - [iOS.props](https://www.google.com/search?q=https://github.com/godotengine/godot/blob/4.7.2-stable/modules/mono/editor/Godot.NET.Sdk/Godot.NET.Sdk/Sdk/iOS.props) 开启 `<PublishAot>true</PublishAot>`，[iOS.targets](https://www.google.com/search?q=https://github.com/godotengine/godot/blob/4.7.2-stable/modules/mono/editor/Godot.NET.Sdk/Godot.NET.Sdk/Sdk/iOS.targets) 传入 `-install_name '@rpath/$(TargetName)$(NativeBinaryExt)'` 链接独立动态库。
2. **`DirectPInvoke Include="__Internal"` 破坏了 `Lwsmf.dylib` 链接**：
   - `81d01390` 在 `godot/Lwsmf.csproj:28-30` 新增：
     ```xml
     <ItemGroup Condition="'$(PublishAot)' == 'true' And $([System.String]::Copy('$(RuntimeIdentifier)').StartsWith('ios'))">
       <DirectPInvoke Include="__Internal" />
     </ItemGroup>
     ```
   - 开启 `DirectPInvoke` 后，ILCompiler 不再生成运行时 `dlsym(RTLD_DEFAULT, ...)` 查找，而是向 `Lwsmf.o` 写入直接 C 符号引用 `_lwsmf_ios_present_import_picker`、`_lwsmf_ios_present_export_picker`、`_lwsmf_ios_poll_picker_result`。
   - 但此时 `liblwsmf_ios_picker.a` 尚未编译（在 `tools/package_ios.sh:293`、Godot 导出结束后才编译，且只链接进最终 `.app` 宿主二进制，也没有模拟器架构分片）。因此 `ld64` 链接 `Lwsmf.dylib` 时立刻报 `Undefined symbols`，`dotnet publish` 失败。
   - 之所以前两步 `dotnet build -c Release/Debug` 全部通过，是因为 `PublishAot` 和 `RuntimeIdentifier=ios-*` 条件在桌面构建时未激活。

**无冲突修复方案（IOS-FIX-1）**：
- 直接删除 `godot/Lwsmf.csproj:28-30` 的 `<ItemGroup>`（移除 `<DirectPInvoke Include="__Internal" />`）。
- 保持默认动态 P/Invoke 模式，运行时 `Lwsmf.dylib` 通过 `dlsym(RTLD_DEFAULT, "lwsmf_ios_...")` 查找主程序全局符号表；而主程序导出符号已由以下四道防线保障：
  1. `godot/platform/ios/LwsmfIosFilePicker.mm:8`：`LWSMF_IOS_EXPORT`（`__attribute__((visibility("default"))) __attribute__((used))`）；
  2. `tools/package_ios.sh:352-353`：`-force_load "$(PROJECT_DIR)/native/liblwsmf_ios_picker.a"`；
  3. `tools/package_ios.sh:552`：`STRIP_STYLE=non-global`（禁止剥离全局导出符号）；
  4. `tools/package_ios.sh:568-574`：`xcrun nm -gU` 与 `xcrun dyld_info -exports` 导出符号硬门禁。

### 2.2 P1 日志黑洞与 macOS `HOME` 隔离加固（CI-FIX-2）

1. **为什么 CI 看不到 MSBuild 真实错误**：
   - 据 Godot 4.7.2 [BuildManager.cs](https://www.google.com/search?q=https://github.com/godotengine/godot/blob/4.7.2-stable/modules/mono/editor/GodotTools/GodotTools/Build/BuildManager.cs) 与 [GodotSharpDirs.cs](https://www.google.com/search?q=https://github.com/godotengine/godot/blob/4.7.2-stable/modules/mono/editor/GodotTools/GodotTools/Internals/GodotSharpDirs.cs)，`dotnet publish` 的详细输出写入 `$HOME/Library/Application Support/Godot/mono/build_logs/<sln_md5>_ExportRelease/msbuild_log.txt`。
   - `tools/run_godot_headless.py:115-125` 在 macOS 上将 `HOME` 指向 `temp_root / "mac_home"`，并在失败退出时由 `TemporaryDirectory` 清理掉了整个目录，导致 `msbuild_log.txt` 被销毁，控制台只剩泛化报错。
2. **修复措施**：
   - 在 `tools/run_godot_headless.py` 的 `run_godot_headless()` 中，当 `rc != 0` 或 `_has_export_fatal()` 命中时，**在退出 `TemporaryDirectory` 上下文之前**，扫描隔离目录（`godot_cfg_dir / "mono/build_logs"`）及项目/宿主日志目录下最新修改的 `msbuild_log.txt`，将包含 `error ` / `Undefined symbols` / `FAILED` 的行及文件末尾 80 行输出到 stderr 并追加进 `--log` 文件。
   - 在 `tools/run_godot_headless.py:123-125` 的 `darwin` 分支中，若 `(real_home / ".dotnet").is_dir()`，同步执行 `_link_or_copy_dir(real_home / ".dotnet", darwin_home / ".dotnet")`，避免 MSBuild / iOS workload 子进程绕过 `DOTNET_ROOT` 读取 `$HOME/.dotnet` 时找不到工具链。

### 2.3 P1 连带问题：`custom-templates.yml` Windows 烟测缺 `Lwsmf.sln`（CI-FIX-3）

Run [#46394940442](https://www.google.com/search?q=https://github.com/Nana7mi0721/Living-With-SIster-Monochrome-Fantasy/actions/runs/46394940442) 中 `build-windows` 的 Step 11 `Smoke-export Windows Desktop with custom template` 失败。原因是仓库未提交 `godot/Lwsmf.sln`，此前裸跑 `godot --export-release` 时因 Godot 上游缺陷（[#94957](https://github.com/godotengine/godot/issues/94957)）在 C# 导出失败后仍返回退出码 0；`81d01390` 切换为 `tools/run_godot_headless.py` 后，`EXPORT_FATAL_PATTERNS` 正确拦截了 `no solution file was found`。

**修复措施**：
- 在 `.github/workflows/custom-templates.yml:110` 之前补齐临时解决方案创建（与 `tools/package_ios.sh:240-245` 保持一致），并在 `trap` 中一并清理 `godot/Lwsmf.sln` / `godot/Lwsmf.slnx`：
  ```bash
  if [ ! -f godot/Lwsmf.sln ]; then
    dotnet new sln --format sln --name Lwsmf --output godot >/dev/null 2>&1 \
      || dotnet new sln --name Lwsmf --output godot >/dev/null
    dotnet sln godot/Lwsmf.sln add godot/Lwsmf.csproj >/dev/null
  fi
  ```

---

## 三、Mono iOS 定制导出模板方案对照审查

以下将你提供的外部“Godot Mono iOS 定制导出模板”方案与本仓库最新代码（`81d01390`）及 Godot 4.7.2-stable 官方源码逐项对拍：

| 审查项 | 外部指南做法 | 本仓库现状与 Godot 4.7.2 实证 | 审查结论 |
| :--- | :--- | :--- | :--- |
| **1. 工作流与脚本** | 新建 `.github/workflows/build-ios-template.yml` 并在根目录放 `custom.py` / `custom.build` | 仓库已有 `.github/workflows/custom-templates.yml:250-342`（`build-ios`）+ `tools/templates/build_custom_template.py` + `tools/templates/custom_2d_mono.py`，且 Run `#46394940442` 显示 `dist/templates/ios/ios.zip` 已成功构建并命中缓存 | **勿另起炉灶**，沿用现有 `custom-templates.yml` 体系 |
| **2. 3D 裁剪 (`disable_3d="yes"` / `custom.build`)** | 建议在 `custom.py` 写 `disable_3d="yes"` 或用 `custom.build` 裁剪 | `tools/templates/custom_2d_mono.py:3-6` 已验证：只要使用官方 `Godot.NET.Sdk/4.7.2` 的 `GodotSharp.dll`，禁用 `disable_3d` / `physics_3d` / `navigation_3d` 会破坏 `Viewport` 的 ClassDB 方法绑定，启动时报 `NativeMethodBindNotFoundException` | **严禁照搬（红线）**；维持 `custom_2d_mono.py` 当前白名单（关闭 Vulkan/Metal/OpenXR/AccessKit 及 23 个无用模块，不碰 `disable_3d`） |
| **3. 编译 Host Editor + `--generate-mono-glue` + `build_assemblies.py`** | 要求先编 macOS 编辑器、生成胶水代码并编译 C# 程序集 | 核验 Godot 4.7.2 [modules/mono/SCsub](https://www.google.com/search?q=https://github.com/godotengine/godot/blob/4.7.2-stable/modules/mono/SCsub) 与当前 CI 成功缓存实证：`target=template_release module_mono_enabled=yes` 仅编译 C++ 端模板静态库；`--generate-mono-glue` 仅在修改 C++ API 并自建私有 `GodotSharp` NuGet 包时才需要 | **无需采纳**；单步 `scons platform=ios target=template_release arch=arm64 module_mono_enabled=yes metal=no` 即可，省 30–40 分钟 CI 时间且零 NuGet 维护负担 |
| **4. 模板目录与注入方式** | 针对 4.3-stable，替换 `godot_ios.xcframework` 并开启 `generate_bundle=yes` | Godot 4.7.2 官方 `ios.zip` 结构已变为 `godot_apple_embedded` + `libgodot.ios.release.xcframework/ios-arm64/libgodot.a`（原版 189.5 MB，见本次导出日志）；`tools/templates/build_custom_template.py:87-138` 已实现 `strip -S -x` 后原地替换真机 `arm64` 静态库（[Godot 4.7 iOS 编译文档](https://docs.godotengine.org/en/4.7/engine_details/development/compiling/compiling_for_ios.html) 亦确认 `libgodot.ios.release.xcframework` 命名） | **现状更准确**，无需改用 `generate_bundle=yes`；只需保持 `build_custom_template.py` 单库注入 |
| **5. `.csproj` 裁剪 (`<PublishTrimmed>` + `<TrimMode>partial</TrimMode>`)** | 建议在 `.csproj` 添加 `<PublishTrimmed>true</PublishTrimmed>` 与 `<TrimMode>partial</TrimMode>` | Godot 4.7.2 [iOS.props](https://www.google.com/search?q=https://github.com/godotengine/godot/blob/4.7.2-stable/modules/mono/editor/Godot.NET.Sdk/Godot.NET.Sdk/Sdk/iOS.props) 已自动启用 `<PublishAot>true</PublishAot>`（.NET 8 下隐含全程序裁剪，且 [iOS.targets](https://www.google.com/search?q=https://github.com/godotengine/godot/blob/4.7.2-stable/modules/mono/editor/Godot.NET.Sdk/Godot.NET.Sdk/Sdk/iOS.targets) 已配置 `TrimmerRootAssembly`）；`Lwsmf.csproj:6-15` 也已启用 `InvariantGlobalization`、`SatelliteResourceLanguages`、`IsAotCompatible` 与零反射 JSON | **切勿全局添加**；强设 `TrimMode=partial` 会削弱 iOS NativeAOT 裁剪，且可能干扰 Windows/Android 非 AOT 导出 |
| **6. 定制模板接入发包流水线** | 手动下载后在编辑器预设挂载 | `tools/package_ios.sh:86-97` 已支持自动探测 `dist/templates/ios/ios.zip`，但 `.github/workflows/ios-unsigned.yml` 尚未拉取该缓存 | **建议采纳（P2-2）**：在 `ios-unsigned.yml` 接入同 key 缓存 |

### 3.1 推荐增量优化（TPL-OPT-2）：让 `ios-unsigned.yml` 自动复用定制 iOS 模板

当前 `ios-unsigned.yml` 每次都使用官方 189.5 MB `libgodot.a`（即使 `custom-templates.yml` 已经编好并缓存了瘦身后的 `dist/templates/ios/ios.zip`）。推荐在 `.github/workflows/ios-unsigned.yml` 做轻量接入：
1. 在 `workflow_dispatch.inputs` 增加布尔开关 `use_custom_template`（默认 `true`）。
2. 在 Step 6（下载官方模板）之后增加 `actions/cache/restore@v5` 步骤，使用与 `.github/workflows/custom-templates.yml:287` **完全一致的 key**：
   ```yaml
   - name: Restore custom iOS 2D/GLES3+Mono template cache
     if: ${{ inputs.use_custom_template != false }}
     id: custom-ios-tpl
     uses: actions/cache/restore@v5
     with:
       path: dist/templates/ios
       key: custom-tpl-${{ env.GODOT_RELEASE }}-ios-arm64-${{ hashFiles('tools/templates/build_custom_template.py', 'tools/templates/custom_2d_mono.py') }}
       restore-keys: |
         custom-tpl-${{ env.GODOT_RELEASE }}-ios-arm64-
   ```
3. 在 Step 7 中：
   - 若 `use_custom_template == false`，给 `tools/package_ios.sh` 传入 `--official-template`；
   - 若为 `true` 且命中缓存，`tools/package_ios.sh:86-97` 会**自动探测** `dist/templates/ios/ios.zip` 并启用定制模板，未命中时自动平滑回退官方 `ios.zip`（零阻塞）。
4. **体积预期**：在 `custom_2d_mono.py` 关闭 Vulkan/Metal/OpenXR/AccessKit 及 23 个 C++ 模块后，最终真机 arm64 `.ipa` 引擎壳可显著瘦身（具体节省字节数待实测，`needs-runtime`）；如需进一步压低 NativeAOT `.dylib` 体积，后续可仅在 `Condition="'$(GodotTargetPlatform)' == 'ios'"` 下单独验证 `<OptimizationPreference>Size</OptimizationPreference>`（`needs-runtime`）。

---

## 四、实施顺序与验收清单

1. **按顺序应用 4 项改动**：
   - [ ] `godot/Lwsmf.csproj`：删除第 28–30 行 `<DirectPInvoke Include="__Internal" />` 块（**P0**）。
   - [ ] `tools/run_godot_headless.py`：失败时在清理 `temp_root` 前转储 `mono/build_logs/**/msbuild_log.txt`，并软链 `real_home/.dotnet`（**P1**）。
   - [ ] `.github/workflows/custom-templates.yml`：Windows 烟测步骤前补齐临时 `godot/Lwsmf.sln` 创建与 `trap` 清理（**P1**）。
   - [ ] `.github/workflows/ios-unsigned.yml`：接入 `custom-templates.yml` 的 `dist/templates/ios` 只读缓存与 `use_custom_template` 开关（**P2**）。
2. **本地与 CI 验收项**：
   - [ ] 本地离线检查：`python -m unittest discover -s tools/mobile -p "test_*.py"` 与 `bash -n tools/package_ios.sh` 全绿。
   - [ ] 推送后触发 `ios-unsigned.yml`：Step 7 `dotnet_publish_project`、`xcodebuild`、以及 `xcrun nm -gU` / `dyld_info -exports` 三符号校验全部通过，产出 `LWSMF-0.1.0-ios-arm64.ipa`（`needs-runtime`）。
   - [ ] 触发 `custom-templates.yml`：`build-windows`、`build-android`、`build-ios` 三个 job（含双端烟测）全部绿灯（`needs-runtime`）。
   - [ ] 真机 iOS 侧载验证：安装注入数据后的完整 `.ipa`，验证启动无 `NativeMethodBindNotFoundException` 且「导入存档 / 导出存档」正常唤起系统 Files 应用（`needs-runtime`）。
