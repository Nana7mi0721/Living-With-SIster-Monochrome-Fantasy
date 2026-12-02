# 《妹相随～黑白世界的缤纷冒险～》(LWSMF) 提交 `04cb0860` 全量整改审查报告

- **审查对象**：提交 `04cb0860ff553193122f9c2c41ff2c32f3342888`（`D-116` + `D-117` + `D-118` + `DECISIONS.md` 历史对账）
- **基线对比**：`38f2d3bf`（`D-115` 验收二审通过基线） → `04cb0860`
- **总体结论**：**架构与三大阶段落地完整、历史红线 100% 零违背、本地 5 项自动化门禁全绿**；但静态深度审查发现 **1 个 P0 真机阻断缺陷**（iOS/Android 符号链接规范路径不匹配会导致 Open-In / Share-In 批次在真机上被 C# 队列全部拒收）、**4 个 P1 兼容性/可靠性/安全问题**及 **3 个 P2 边缘项**。建议先按本报告完成 P0 + P1 修复，再进入真机与 CI 验收。

---

## 一、本地门禁与历史红线核验总表

### 1.1 本地自动化门禁结果（全部通过）

| 门禁项 | 命令 / 工具 | 结果 | 说明 |
| :--- | :--- | :--- | :--- |
| Shell 语法检查 | `bash -n tools/*.sh` | **PASS (8/8)** | `package_ios.sh`、`package_android.sh`、`godot_check.sh` 等全部通过 |
| Python 编译检查 | `python3 -m compileall -q tools converter` | **PASS** | 无语法或字节码编译错误 |
| 决策日志 Lint | `python3 tools/lint_decisions.py` | **PASS** | 输出 `DECISIONS_LINT_OK`，`D-01..D-118` 格式与对账完整 |
| 仓库隐私与禁包审计 | `python3 tools/release_audit.py --repo-scan` | **PASS** | 输出 `REPO_PRIVACY_AUDIT_OK leaks=0`，无隐私路径泄漏与 `addons/godot_ai` |
| Python 单元测试 | `python3 -m unittest discover -s tools -p "test_*.py"` | **PASS (22 OK / 1 Win skip)** | 含 `release_audit` / `lint_decisions` 等全部测试 |

### 1.2 历史红线核验（零冲突）

| 红线 / 历史决议 | 核查文件与位置 | 核查结果 |
| :--- | :--- | :--- |
| **禁用 3D 编译开关红线**（严禁 `disable_3d=yes` / `physics_3d=no` / `navigation_3d=no`） | `tools/templates/custom_2d_mono.py` | **通过（未修改）** |
| **NativeAOT 禁止项**（严禁 `<TrimMode>partial</TrimMode>` 与 `<DirectPInvoke Include="__Internal" />`，`D-111`） | `godot/Lwsmf.csproj` | **通过（未修改）** |
| **零反射 JSON 源生成**（`JsonSerializerIsReflectionEnabledByDefault=false` + `IsAotCompatible=true`，`D-88`） | `godot/core_cs/LwsmfJsonContext.cs` | **通过**：新增 `ImportBatchFilePayload`、`ImportBatchPayload`、`List<ImportBatchPayload>`、`PendingImportsIndex`、`LanUploadResponseDto` 全部显式注册 |
| **VM / RNG / AutoEvents 零改动**（149,655 / 989,439 步 Oracle 等价性，`D-62`/`D-103`/`D-114`） | `godot/core_cs/` | **通过**：除 `LwsmfJsonContext.cs` 外零改动 |
| **iOS 禁止回退桌面 `FileDialog`**（`D-116`） | `godot/presentation_gd/PlayOverlays.gd`、`godot/presentation/IosFilePickerBridge.cs` | **通过**：导入与导出失败均严禁 `FileDialog.new()`，直接向玩家展示 `LastError` 与局域网传档/反向导入指引；已改用 `NativeLibrary.GetMainProgramHandle()` + `SetDllImportResolver` + `TryGetExport`（参见 [Microsoft Learn - Native AOT Interop](https://learn.microsoft.com/en-us/dotnet/core/deploying/native-aot/interop)） |
| **移动端触控与 UI 红线**（`MOB-01..04`、`D-105`/`D-108`/`D-109`/`D-110`） | `GameRoot.gd`、`PlayOverlays.gd`、`export_presets.cfg` | **通过**：`POINTER_HOLD` 12 帧 + 18ms 震动、`emulate_mouse_from_touch=false`、`ChoiceWindow center.y = 288.0`、两段式战斗触控与 `3200`/`3202` 悬浮逻辑、仅 `ChoiceWindow` 反转滚动、iOS `entitlements/increased_memory_limit=false` 全部保持完整 |
| **DECISIONS.md 10 项历史漂移对账** | `docs/godot/DECISIONS.md` | **通过**：`D-01`、`D-07`/§3、`D-12`/§5、`D-54`、`D-81`、`D-90`、`D-95`、`D-100`、`D-102`、`D-110`/`D-111` 全部对账清晰，并新增 `D-116`、`D-117`、`D-118` |
| **纯 GDScript QR 码编码器规范性** | `godot/presentation_gd/QrCodeGenerator.gd` | **通过**：ISO/IEC 18004 V1–V10（EC Level M）数据/纠错分块表、GF(256) RS 编码、BCH 格式位/版本位放置方向（含镜像区）与 8 掩码惩罚分均符合标准 |

---

## 二、发现缺陷清单与无冲突根因修复方案

### P0（真机阻断，发版前必改）

#### P0-1：iOS / Android 符号链接规范路径不匹配导致所有外部 Open-In / Share-In 批次被 C# Staging 队列拒收

- **影响位置**：
  - `godot/presentation/ImportStagingQueue.cs:995, 1006, 1077-1094`（`ValidateExternalBatch` / `GetAllowedStagingRoots`）
  - 关联上游写入端：`godot/ios/plugins/LwsmfIosFilePicker.mm:398`（`LwsmfCanonicalizePath` 调用 POSIX `realpath()`）
  - 关联上游写入端：`godot/addons/lwsmf_android_importer/android_plugin/src/main/java/com/lwsmf/remake/importer/UriStagingImporter.kt:412`（`destFile.canonicalPath`）
- **根因分析**：
  1. **iOS 真机必现**：`LwsmfIosFilePicker.mm:398` 写入 JSON 的 `staging_path` 经过了 `realpath()`，在 iOS 真机上 `/var` 是 `/private/var` 的符号链接，因此 `staging_path` 为 `/private/var/mobile/Containers/Data/Application/<UUID>/Library/Caches/ImportStaging/<batch>/<file>`。
  2. 但 C# 侧 `ImportStagingQueue.cs:1084-1086` 构造允许目录白名单时使用的是 `Path.GetFullPath(Path.Combine(userDir, "..", "Library", "Caches", "ImportStaging"))`。**.NET 的 `Path.GetFullPath()` 仅做词法规范化，不解析 OS 符号链接**。当 `OS.GetUserDataDir()` 返回 `/var/mobile/.../Documents` 时，`allowedRoots` 为 `/var/mobile/.../Library/Caches/ImportStaging`，而 `canonicalFilePath` 为 `/private/var/mobile/...`。随后的 `IsPathInsideDirectory(canonicalFilePath, root)`（基于前缀 `StartsWith`）必然返回 **`false`**，导致 **iOS 真机上 100% 的 Open-In / 隔空投送导入批次被报错 `"staging_path 越界，不在允许的 Staging 目录内"` 拒收**。
  3. **Android 同样存在同源风险**：`UriStagingImporter.kt:412` 使用 `destFile.canonicalPath`（解析为 `/data/user/0/<pkg>/cache/import_staging/...`），而部分机型上 `OS.GetUserDataDir()` 返回 `/data/data/<pkg>/files`（`/data/data` 是 `/data/user/0` 的符号链接），会导致同样的前缀校验失败。
- **根因修复方案（与 `D-116`/`D-117`/`D-118` 零冲突）**：
  - 在 `ImportStagingQueue.cs` 中新增辅助函数 `ResolveCanonicalPath(string path)`，对 `allowedRoots` 中的每个根目录以及 `file.StagingPath` 的父目录做符号链接规范化后再执行 `IsPathInsideDirectory`：
    1. 对已存在的目录/路径优先调用 `Directory.ResolveLinkTarget(dir, returnFinalTarget: true)` / 逐级解析父目录符号链接（注意保留 `info.Attributes & FileAttributes.ReparsePoint` 对**最终目标文件本身**的拒绝，仅解析合法系统父目录如 `/var` → `/private/var`、`/data/data` → `/data/user/0`）。
    2. 同时在 `GetAllowedStagingRoots` 中，若 iOS 路径以 `/var/` 开头额外加入 `/private/var/...` 规范路径（或反之），若 Android 路径以 `/data/data/` 开头额外加入 `/data/user/0/...` 规范路径作为双保险，确保无论 `staging` 目录尚未创建还是已创建都能准确匹配。
  - 在 `godot/tests_gd/ImportPipelineSecurityTest.gd` 补充符号链接父目录用例，验证通过规范化后可放行合法子文件、但仍严格拦截指向目录外的符号链接文件。

---

### P1（高优先级：兼容性 / 安全 / 稳定性必改）

#### P1-1：Android 插件 `StagingSecurityPolicy.kt` 使用 API 26+ `java.nio.file.*`，与 `minSdk = 24` 冲突

- **影响位置**：
  - `godot/addons/lwsmf_android_importer/android_plugin/src/main/java/com/lwsmf/remake/importer/StagingSecurityPolicy.kt:6-7, 105-106, 145-147, 378-389`
  - `godot/addons/lwsmf_android_importer/android_plugin/build.gradle.kts:16`（`minSdk = 24`，未启用 `coreLibraryDesugaring`）
  - `godot/export_presets.cfg:76`（`gradle_build/min_sdk=24`）
- **根因分析**：
  - `java.nio.file.Files`、`java.nio.file.StandardCopyOption` 与 `File.toPath()` 均在 **Android API 26（Android 8.0）** 才引入。
  - 项目明确将 `minSdk` 设为 **24（Android 7.0）** 且未开启脱糖。在 Android 7.0/7.1 设备上触发导入或写 `pending_imports.json` 时，会直接抛出 `NoClassDefFoundError` / `NoSuchMethodError` 崩溃。
- **根因修复方案**：
  - 彻底移除 `StagingSecurityPolicy.kt` 中对 `java.nio.file.*` 与 `.toPath()` 的依赖，全部改用纯 `java.io.File`（API 1+ 通用）：
    - `isWithinDirectory` 与 `isUriBlocked`：使用 `val rootPath = rootDir.canonicalPath.trimEnd(File.separatorChar)` 与 `val candPath = candidateFile.canonicalPath`，判断 `candPath.startsWith(rootPath + File.separator)`（`isUriBlocked` 增加 `candPath == rootPath || candPath.startsWith(rootPath + File.separator)`）。
    - `atomicWriteText`：同目录写临时文件后调用 `tmpFile.renameTo(targetFile)`（POSIX 同分区 `rename(2)` 本身为原子替换）；若在个别文件系统上失败，再降级为先删除目标后重试 `renameTo` 或流拷贝覆写，并在 `finally` 清理残留临时文件。

#### P1-2：Android `ShareTrampolineActivity` 缺少前台可见性守卫，存在 Android 15/16 BAL 违规与后台抢占焦点风险

- **影响位置**：
  - `godot/addons/lwsmf_android_importer/android_plugin/src/main/java/com/lwsmf/remake/importer/ShareTrampolineActivity.kt:62-67`
- **根因分析**：
  - 当玩家分享较大的 ZIP 存档（如 100–256 MiB）并在拷贝完成前按 Home 键或切换到其他应用时，后台线程执行完毕后仍会通过 `runOnUiThread { launchMainGameActivity() }` 拉起主游戏 Activity。
  - 在 Android 15/16 上从不可见/后台上下文调用 `startActivity` 会触发 Background Activity Launch (BAL) 限制（静默拦截或抛异常），在旧版本 Android 上则会突兀抢占玩家当前前台应用。
- **根因修复方案**：
  - 在 `ShareTrampolineActivity` 中增加 `@Volatile private var isActivityVisible: Boolean = false`，在 `onStart()` 置 `true`、在 `onStop()` 置 `false`。
  - 仅在 `!isFinishing && !isDestroyed && isActivityVisible` 时调用 `launchMainGameActivity()`；若用户已切后台，则仅静默 `finish()`（批次已原子落盘至 `pending_imports.json`，玩家下次切回游戏时 `GameRoot.gd` 会自动在 `NOTIFICATION_APPLICATION_RESUMED` 检出并弹出确认向导）。

#### P1-3：`LanSaveUploadServer` 请求头异步读取不受 `Socket.ReceiveTimeout` 约束，存在 Slow-Loris 连接槽耗尽风险

- **影响位置**：
  - `godot/presentation/LanSaveUploadServer.cs:353, 416-429`（`HandleClientAsync` / `ReadHttpHeadersAsync`）
- **根因分析**：
  - `HandleClientAsync` 设置了 `client.ReceiveTimeout = SocketIoTimeoutMs`（15 秒）。该属性仅对**同步** `NetworkStream.Read()`（正文流 `BoundedHttpBodyStream`/`ChunkedHttpBodyStream` 中使用）生效；而 `ReadHttpHeadersAsync` 使用的是**异步** `await stream.ReadAsync(...)`，.NET 中 `NetworkStream.ReadAsync` **忽略 `Socket.ReceiveTimeout`**（参见 [dotnet/runtime #56331](https://github.com/dotnet/runtime/issues/56331)）。
  - 局域网内若有 8 个异常连接（或浏览器预连接池/半开连接）只发半截 HTTP Header 而不发 `\r\n\r\n`，就会长期占满 `MaxConcurrentClients = 8` 的 `_clientSlots` 信号量，导致正常上传被全部阻塞（且正常请求会不断刷新 `_lastActivityTicks`，空闲超时也不会触发）。
- **根因修复方案**：
  - 在 `ReadHttpHeadersAsync` 中为每次读取（或整个 Header 读取阶段）创建 `using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct); timeoutCts.CancelAfter(SocketIoTimeoutMs);`，将 `timeoutCts.Token` 传入 `stream.ReadAsync(buf, total, buf.Length - total, timeoutCts.Token)`，捕获 `OperationCanceledException`（当 `!ct.IsCancellationRequested` 时视为读取超时并直接关闭连接释放槽位）。

#### P1-4：跨三端（iOS / Android / C#）对 ZIP 256 MiB 上限的判定条件不一致

- **影响位置**：
  - `godot/presentation/ImportStagingQueue.cs:532, 1038`：`hasZipExt && IsZipMagic(head)`（**AND**：必须 `.zip` 后缀 **且** 4 字节 ZIP 魔数 `PK\x03\x04` / `PK\x05\x06` / `PK\x07\x08`）
  - `godot/ios/plugins/LwsmfIosFilePicker.mm:354`：`isZipMagic || extIsZip`（**OR**：满足其一即放行 256 MiB）
  - `godot/addons/lwsmf_android_importer/android_plugin/src/main/java/com/lwsmf/remake/importer/UriStagingImporter.kt:385-391` + `StagingSecurityPolicy.kt:158-166, 183`：仅校验 2 字节 `PK` 魔数或 `application/zip` MIME，不要求 `.zip` 后缀
- **根因分析**：
  - 典型触发场景：通过微信/QQ 转发存档 ZIP 时，部分版本会去掉 `.zip` 扩展名或改为 `.dat`/无后缀。此时 Android / iOS 原生层均按 256 MiB 上限完成拷贝写入 Staging，但交到 C# `ImportStagingQueue.ValidateExternalBatch` 时，若该 ZIP 大于 32 MiB 且文件名不含 `.zip` 后缀，就会被 C# 端按 32 MiB 规则直接拒收。反之，一个伪装为 `.zip` 的非 ZIP 文件（>32 MiB）会在 iOS 原生层被白白拷贝完成后再被 C# 拒收。
- **根因修复方案**：
  - **三端统一对齐为“4 字节 ZIP 魔数判定（`PK\x03\x04` / `PK\x05\x06` / `PK\x07\x08`）决定 256 MiB 上限，不强依赖 `.zip` 扩展名”**：
    1. `ImportStagingQueue.cs:532, 1038`：将 `hasZipExt && IsZipMagic(head)` 调整为 `IsZipMagic(head)`（已有 `ImportPipelineSecurityTest.gd:130` 的“伪装 `.zip` 非 PK 负载超过 32 MiB 被拒”测试依然 100% 通过！）。
    2. `LwsmfIosFilePicker.mm:354`：改为仅以 4 字节 ZIP 魔数决定 256 MiB 上限（不再仅凭 `extIsZip` 放行非 PK 大文件）。
    3. `StagingSecurityPolicy.kt:183` 与 `UriStagingImporter.kt:385-391`：将 2 字节 `PK` 升级为 4 字节 ZIP 魔数校验，且仅在首块读出 ZIP 魔数时将单文件上限提升至 256 MiB（避免伪造 `application/zip` MIME 绕过 32 MiB 限制）。

---

### P2（低风险边界项与测试完善）

#### P2-1：iOS `PrivacyInfo.xcprivacy` 在脱离 `package_ios.sh` 直接使用 Xcode Archive 时未注册到 `project.pbxproj`

- **影响位置**：`tools/package_ios.sh:720-727`
- **说明**：`package_ios.sh` 在 `xcodebuild` 构建后有兜底 `cp -f "$PRIVACY_STAGE_FILE" "$APP_SRC/PrivacyInfo.xcprivacy"`，因此通过 `package_ios.sh` 打出的 `.ipa` 必然包含隐私清单；但如果开发者直接在 Xcode GUI 中打开导出工程执行 Archive，因 `project.pbxproj` 的 `PBXResourcesBuildPhase` 未引用该文件，产物可能缺失 `PrivacyInfo.xcprivacy`。
- **建议**：在 `package_ios.sh` 注释与 `DECISIONS.md` (`D-117`) 中明确说明需通过 `package_ios.sh` 或在 Xcode 中手动加入 Copy Bundle Resources，或在 `package_ios.sh` 的工程注入阶段校验/写入资源引用。

#### P2-2：`LanSaveUploadServer.TryParseContentDisposition` 未处理引号内分号

- **影响位置**：`godot/presentation/LanSaveUploadServer.cs:852-898`
- **说明**：当前通过 `headerValue.Split(';')` 拆分参数，若玩家本地存档名恰好包含分号（如 `save;bak.sav`），会被错误截断。虽然实际存档名极少包含分号且 `SanitizeFileName` 会兜底，但改为简单的引号感知拆分（仅在双引号外按 `;` 分割）即可彻底消除边界问题。

#### P2-3：补充两项针对性自动化回归用例

- **影响位置**：`godot/tests_gd/ImportPipelineSecurityTest.gd`
- **建议**：在修复 P0-1 与 P1-3 后，补充：
  1. **符号链接父目录 Staging 校验测试**：创建指向临时目录的符号链接作为 `staging_root`，验证 `IngestExternalBatchJson` 能正常放行合法文件，同时仍拒绝指向外部文件的符号链接文件。
  2. **Slow-Loris 请求头超时测试**：建立 TCP 连接仅发送 `"GET / HTTP/1.1\r\n"`（不发结束空行），验证服务端在超时后主动断开并释放连接槽（可将测试用超时设为可注入短值，避免拖慢测试耗时）。

---

### 优化建议（非阻塞）

1. **OPT-1（QR 码参考向量锁定）**：`QrCodeGenerator.gd` 的实现已静态核验符合 ISO/IEC 18004，建议在 `ImportPipelineSecurityTest.gd:_test_qr_code_generator` 中增加对固定字符串（如 `"http://192.168.1.42:54321/?token=123456"`）的版本号、掩码 ID 与模块矩阵 SHA-256 断言，防止后续改动误伤位序。
2. **OPT-2（局域网上传页前端大小预检）**：`LanSaveUploadServer.cs:1107-1127` 的 `renderFiles()` 已做 20 文件数量预检，可顺手增加客户端单文件大小提示（普通文件 >32 MiB、`.zip` >256 MiB 时在前端提前提示），避免玩家通过 Wi-Fi 上传几十 MB 后才收到 HTTP 413。

---

## 三、`needs-runtime` 实机与 CI 验收清单

以下验证项依赖 Godot 运行时、Xcode/macOS 环境、Gradle/Android SDK 或真机，标记为 **`needs-runtime`**，建议在完成 P0-1 + P1-1..P1-4 修复后依次执行：

1. **[needs-runtime / 本地 Godot + .NET]** 运行 `bash tools/godot_check.sh`（覆盖 `dotnet build`、Headless 加载、全部 GDScript 测试含新增 `ImportPipelineSecurityTest.tscn` 及 149,655 步 Oracle 回归）。
2. **[needs-runtime / macOS + iOS 真机]** 执行 `package_ios.sh` 并安装至 iOS 真机：
   - 点击游戏内“导入 / 导出存档” → 确认弹出原生“文件 (Files)”界面（不再出现桌面 `FileDialog`），完整跑通一次导入与导出。
   - 从微信 / QQ / “文件”应用选择 `.sav` / `.rpgsave` / `.zip` → 点击“共享 / 用其他应用打开” → 选择本游戏 → **重点验证 P0-1 修复后**游戏能正常弹出确认向导并完成落盘，不再触发 `staging_path 越界`。
   - 核查打包产物 `.ipa` 内 `Payload/*.app/Info.plist` 包含 `CFBundleDocumentTypes` + `UTImportedTypeDeclarations`，且包含 `PrivacyInfo.xcprivacy`。
3. **[needs-runtime / Android Gradle + 真机]** 执行 `package_android.sh --gradle-build`（以及默认不带参数的兼容构建双轨）：
   - 在真机（建议覆盖国产 ROM 如小米/华为/OPPO/vivo 与原生 Android，以及 Android 15/16）测试“去 SAF”文件管理器调起、从微信/QQ“用其他应用打开 / 分享”冷启动与热启动导入。
   - 验证拷贝大 ZIP 期间切后台不再触发 BAL 崩溃或抢占前台（P1-2）。
4. **[needs-runtime / 跨端局域网扫码传档]** 手机开启局域网传档显示二维码，电脑同 Wi-Fi 扫码打开上传页：
   - 正常上传单文件与多文件 ZIP，确认游戏内弹出批量确认向导，且无任何自动覆写。
   - 切后台后确认服务器立即关闭端口释放；错误 Token 返回 403。
