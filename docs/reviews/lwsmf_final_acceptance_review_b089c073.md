# 《妹相随～黑白世界的缤纷冒险～》(LWSMF) 全量整改严格核查与验收报告（`b089c073` / `D-119`–`D-121`）

- **审查日期**：2026-12-03
- **比对基线**：`08ebcba0` → 本次上传代码包实际解压提交 `b089c07383d0a620e94715acad374f5a30ac478c`（附件标签 `81f4106d`）
- **总体验收结论**：**有条件通过（0 P0 / 1 P1 / 3 P2，6/6 本地自动化门禁全绿）**
  - 上一轮 `08ebcba0` 审查指出的 **1 P0（轨道 B 缺失）+ 1 P1（`ImportHboxBundleToSaveDir` 漏过滤 `>32` 槽位）+ 3 P2（多跳过槽位拼接、按钮按压态清理、文档索引同步）已 100% 闭环**。
  - 轨道 A（`D-119`）与轨道 B（`D-120` Android 导出双轨/独立 `FileProvider`/导入三级降级 + `D-121` 双端局域网传档与 iOS TN3179 触发）均已按统一整改方案完整落地，且全部历史红线（`D-01..D-121` / `MOB-01..04`）零违背。
  - 逐行精审新检出 **1 项功能往返 P1**（Android Sharesheet 分享文件被加了 37 字符 UUID 前缀，会破坏微信/QQ 转发再导入时的槽位名识别）与 **3 项轻量 P2**，建议先修完 P1 再打真机验证包。

---

## 一、本地自动化门禁全量实测结果（`b089c073`）

| 门禁项 | 执行命令 | 结果 | 详情 |
| :--- | :--- | :---: | :--- |
| Shell 语法门禁 | `bash -n tools/*.sh` | **PASS** | 0 错误 |
| Python 编译门禁 | `python3 -m compileall -q tools converter` | **PASS** | 0 错误 |
| 决策台账校验 | `python3 tools/lint_decisions.py` | **PASS** | `DECISIONS_LINT_OK`（`D-01..D-121`） |
| 隐私与违禁路径审计 | `python3 tools/release_audit.py --repo-scan` | **PASS** | `REPO_PRIVACY_AUDIT_OK leaks=0` |
| 发布 TUI / 工具链单测 | `python3 -m unittest discover -s tools -p "test_*.py"` | **PASS** | 23 tests：22 OK / 1 Win skip |
| 移动端打包与 Plist 门禁单测 | `python3 -m unittest discover -s tools/mobile -p "test_*.py"` | **PASS** | 44/44 OK（含 `test_package_ios_local_network_plist_and_entitlement_guards`） |
| .NET / Godot / Gradle / 真机实测 | `dotnet build/test`、`tools/godot_check.sh`、`./gradlew test`、真机 | `needs-runtime` | 当前审查沙盒无 `dotnet`/`godot`/`gradle` 与真机硬件 |

---

## 二、上轮审查问题（`08ebcba0`）闭环核验

| 上轮编号 | 问题描述 | 本次核验结果 | 实证代码点位 |
| :--- | :--- | :---: | :--- |
| **P0-1** | 轨道 B（T1/T2/T3）缺失 | **已闭环** | 25 个文件更新/新增，完整落地 `D-120` 与 `D-121` |
| **P1-1** | `ImportHboxBundleToSaveDir` 漏过滤 `slot > 32` | **已闭环** | `godot/core_cs/RetailSaveTransfer.cs:809-816, 855-857, 902-904` 已跳过并写入 `LastImportNotice`；`SaveImportTest.cs` 已补 `"RPG File35"` 断言不写盘、不污染 `System.json` |
| **P2-1** | 多跳过槽位状态栏仅展示第一条 | **已闭环** | `godot/presentation_gd/PlayOverlays.gd:3654-3658` 改为收集并去重拼接全部 `"已跳过超出"` 提示 |
| **P2-2** | 触控拖拽取消时按钮视觉按压态残留 | **已闭环** | `godot/presentation_gd/PlayOverlays.gd:394-413, 447` 新增 `_clear_touch_scroll_child_press_state()` 释放焦点与按压/悬停状态（真机手感仍标 `needs-runtime`） |
| **P2-3** | `docs/reviews/README.md` 与 `docs/README.md` 索引滞后 | **已闭环** | 已登记 `lwsmf_unified_remediation_plan_4faf3892.md`、`lwsmf_acceptance_review_08ebcba0.md` 与 `D-119..D-121` |

---

## 三、本轮严审新检出问题（0 P0 / 1 P1 / 3 P2）

### P1（建议在真机打包前修复）

#### P1-1：Android 系统分享面板暂存文件名附加 UUID 前缀，导致微信/QQ 收到乱码前缀并破坏跨端再导入槽位识别

- **精确位置**：`godot/addons/lwsmf_android_importer/android_plugin/src/main/java/com/lwsmf/remake/importer/LwsmfAndroidImporter.kt:128, 136, 347-355`
- **代码现状**：
  ```kotlin
  val stagedFile = File(exportsDir, "${UUID.randomUUID()}_$safeName")
  ...
  val contentUri = FileProvider.getUriForFile(appCtx, authority, stagedFile)
  ```
- **根因与影响**：
  - `androidx.core.content.FileProvider` 返回的 `OpenableColumns.DISPLAY_NAME` 直接取自 `stagedFile.name`。
  - 导出 `SaveData01.sav` 或 `file3.rpgsave` 分享到微信/QQ 时，对方收到的文件名会变成 `550e8400-e29b-41d4-a716-446655440000_SaveData01.sav`。
  - 当玩家把该文件发到另一台设备再导回 LWSMF（或导回原版 WOLF / RPG Maker MV）时，`slot_from_entry_name` 与 `TryParseHboxSlotNumberFromFileName`（要求 `file<N>.rpgsave` 前缀匹配）均会因前置 UUID 失效而无法自动识别槽位号。
- **零冲突修复方案**：
  1. 改为在 `save_exports/` 下创建 UUID **子目录**存放原始文件名（`res/xml/lwsmf_save_export_paths.xml` 的 `<cache-path name="save_exports" path="save_exports/" />` 原生支持子目录）：
     ```kotlin
     val exportBatchDir = File(exportsDir, UUID.randomUUID().toString())
     if (!exportBatchDir.mkdirs() && !exportBatchDir.isDirectory) {
         emitSignal(SAVE_EXPORT_FAILED_SIGNAL, "无法创建分享暂存目录")
         return@execute
     }
     val stagedFile = File(exportBatchDir, safeName)
     ```
  2. 同步将 `cleanupExpiredSaveExports(exportsDir)`（`347-355` 行）改为同时对过期子目录调用 `child.deleteRecursively()`，并补 1 条单测断言导出暂存 `stagedFile.name == safeName`。

---

### P2（体验与边界加固，可随 P1-1 一并顺手收口）

#### P2-1：iOS TN3179 本地网络弹窗触发在首个 `connect() == 0` 即 `break`

- **精确位置**：`godot/platform/ios/LwsmfIosFilePicker.mm:1909-1912`
- **问题分析**：当前遍历 `getifaddrs()` 时，遇到第一个 `connect() == 0` 的非排除广播接口就立即 `break`。若设备同时存在 `bridge100`（热点）或次级接口排在主 Wi-Fi `en0` 之前，可能未对 `en0` 执行探测。
- **修复建议**：移除 `break;`，对所有通过过滤的活跃广播网卡各执行一次零发包 `connect()` + `close()`（全程耗时 <0.1ms），只要任意一次成功即返回 `1`。

#### P2-2：Android 导出缺少并发防重入保护，快速连点可能删掉后台线程正在读取的临时文件

- **精确位置**：`godot/presentation_gd/PlayOverlays.gd:2879-2923, 2943-2957`
- **问题分析**：`_execute_android_sharesheet_export()` 与 `_execute_android_local_export()` 调用 `_prepare_android_export_temp_file()` 时会立刻 `_cleanup_android_export_temp()` 删除上一次的 `user://cache/transfer/android_export_*` 目录。若玩家在 Kotlin `ioExecutor` 异步拷贝大 ZIP（最高 256 MiB）期间连点两次按钮，前一次后台读取可能因源文件被删而报错。
- **修复建议**：参考 iOS `_reject_if_ios_picker_busy()` 增加 `_android_export_in_flight: bool`，发起导出前置 `true`，收到 `save_exported` / `save_export_failed` 或关闭弹窗时复原为 `false`。

#### P2-3：Android 12+ 开启全局 VPN 时首次进入局域网页的 `NetworkCallback` 异步窗口

- **精确位置**：`godot/presentation_gd/PlayOverlays.gd:2291-2299`、`AndroidLanIpResolver.kt:56, 85-137`
- **问题分析**：`_start_lan_qr_session()` 在刚调用 `start_lan_ip_monitor()` 的下一行立刻同步读取 `get_lan_ipv4_list()`，此时 `registerNetworkCallback` 的 `onLinkPropertiesChanged` 尚未回写 `cachedWifiAddresses`（通常需 10–50ms）。虽然在无 VPN 时 Tier 1（`activeNetwork`）立即可用、开启 VPN 时 Tier 4（`wlan*` 兜底）仍能取到 IP，但提前在 `open_save_transfer()` 启动监控（并在 `close_save_transfer()` / `on_app_paused()` 停止）可让 Tier 2 穿透 VPN 缓存提前就绪。

---

## 四、轨道 B（`D-120` / `D-121`）逐项精审与红线核查矩阵

| 模块 | 精确文件与关键点位 | 审查结果 | 关键核查结论 |
| :--- | :--- | :---: | :--- |
| **T1：C# 双栈端口绑定与 EACCES / 网卡过滤** | `godot/presentation/LanSaveUploadServer.cs:53-77, 118-349, 1138-1488` | **PASS** | `18080..18120` + 端口 `0` 兜底，IPv6 `DualMode` 降级 IPv4，`EACCES (13)` 立即中止并返回清晰错误码；`!isAndroid` + `try/catch (PlatformNotSupportedException)` 彻底根治 Android 11+ `GatewayAddresses` 崩溃；词界匹配 `tun`/`tap`/`ppp`/`ap1` 避免误杀 `softap0`；`SetExternalLanCandidatesJson` 零反射接入原生 IP 且每次打开前先清空防脏缓存。 |
| **T1：Android 原生 IP 解析器** | `AndroidLanIpResolver.kt:1-251`<br>`LwsmfAndroidImporter.kt:59-75, 248-255` | **PASS**（附 P2-3） | `registerNetworkCallback(TRANSPORT_WIFI without NET_CAPABILITY_INTERNET)` 仅需 `ACCESS_NETWORK_STATE` 普通权限，不误用 `requestNetwork`；4 级优先级合并去重、剔除 CGNAT `100.64.0.0/10` 与链路本地 `169.254.0.0/16`，`onMainDestroy` 自动反注册无泄漏。 |
| **T2：独立 `FileProvider` + Manifest 隔离** | `LwsmfSaveFileProvider.kt:1-6`<br>`res/xml/lwsmf_save_export_paths.xml`<br>`AndroidManifest.xml:1-81`<br>`consumer-rules.pro:1-7`<br>`UriStagingImporter.kt:465` | **PASS** | 独立空子类 + `${applicationId}.saveshare.fileprovider` + 仅限 `cache/save_exports/`，与 Godot 内置 `FileProvider` 零冲突；`consumer-rules.pro` 保护防 R8 混淆裁剪；`UriStagingImporter` 纳入自应用 authority 防 Confused Deputy；保留 `MANAGE_EXTERNAL_STORAGE` 与 `QUERY_ALL_PACKAGES` `tools:node="remove"`。 |
| **T2：Android 导入三级降级 + CERT IDS04-J** | `AntiSafImportDispatcher.kt:1-55`<br>`StagingSecurityPolicy.kt:184-255`<br>`UriStagingImporter.kt:411-418` | **PASS** | 彻底移除 `resolveActivity()` 与硬编码 OEM 包名（同步清理 Manifest 中 7 个 `<package>` 查询），纯 3 级 `try-catch ActivityNotFoundException` 驱动；ZIP 校验覆盖条目数（1024）、真实流式解压体积（256 MiB）、空字节/盘符/绝对路径/`..`/规范路径防 Zip Slip，纯 `java.io.File` 100% 兼容 `minSdk=24`。 |
| **T2：Android 显式双轨导出** | `LwsmfAndroidImporter.kt:102-208, 227-345`<br>`PlayOverlays.gd:2043-2080, 2795-2958` | **需修 P1-1**（附 P2-2） | UI 显式双按钮（纯文本零 Emoji），严禁使用废弃 `EXTRA_CHOOSER_TARGETS` / `EXTRA_INITIAL_INTENTS`；Sharesheet 精确 MIME + `EXTRA_STREAM` + `ClipData.newRawUri` + 双层 `FLAG_GRANT_READ_URI_PERMISSION` 全部达标；本地保存走 `ACTION_CREATE_DOCUMENT` + API 29+ `MediaStore.Downloads` 兜底；零 Gradle 快轨优雅隐藏分享并保底 SAF。仅需按 P1-1 修复暂存文件 UUID 目录隔离。 |
| **T3：iOS 本地网络 Plist + TN3179 + 网卡分级** | `tools/package_ios.sh:365-366, 536-543, 904-956`<br>`LwsmfIosFilePicker.mm:1739-2015`<br>`IosFilePickerBridge.cs:19-36, 78-165, 358-431` | **PASS**（附 P2-1） | 链接 `Network.framework`、注入 `NSLocalNetworkUsageDescription`、后置门禁阻断 `NSAllowsArbitraryLoads=True` 与 `multicast`/`increased-memory-limit` 付费 Entitlement，并校验 7 个导出符号全部可见；`IosFilePickerBridge.cs` 严格沿用 `D-116` `NativeLibrary.GetMainProgramHandle()` + `TryGetExport` 零 `DirectPInvoke`；`nw_path_monitor` 150ms 有界等待不阻塞主线程 Watchdog，准确区分 `wifi`/`hotspot` 并剔除 `awdl`/`llw`/`utun`/`pdp_ip`。 |
| **T3：微信 UA 遮罩 + 打包双门禁** | `LanSaveUploadServer.cs:1509-1558, 1625-1874`<br>`tools/package_android.sh:879-975` | **PASS** | `/MicroMessenger/i` 全屏引导遮罩 + `clipboard` / `execCommand` / `prompt` 三级复制降级；预留二进制下载头符合 `application/octet-stream` + `filename*=UTF-8''` + `nosniff`；`package_android.sh` 新增 `aapt2 dump permissions` 与 `xmltree` 双门禁。 |
| **全量历史红线（`D-01..D-121` / `MOB-01..04`）** | `project.godot` / `export_presets.cfg` / `Lwsmf.csproj` / `custom_2d_mono.py` / `core_cs/` | **100% 守住** | 无 3D 禁用开关、无 `TrimMode=partial`/`DirectPInvoke`、零反射 JSON、Oracle 核心无改动、`emulate_mouse_from_touch=false` 完好、默认零 Gradle 快轨与隐私门禁完好。 |

---

## 五、进入真机验收前的收口动作（`needs-runtime`）

1. **优先修复 P1-1**（顺带收口 P2-1 / P2-2 / P2-3），重跑一次 `package_android.sh --build-android-plugin`（确认 Kotlin 单测全绿）与 `bash tools/godot_check.sh`。
2. **双端真机必测闭环（`needs-runtime`）**：
   - **Android（含 `--gradle-build` 插件包 + 默认零 Gradle 快轨包）**：验证系统分享到微信/QQ 后收到的文件名纯净无 UUID 前缀且可再导回；验证导入选择器可拉起国产文件管理器；验证纯 Wi-Fi / 开启 VPN / 个人热点下局域网扫码均正常出码且可上传；验证选槽列表滑动流畅且无按钮按压态残留。
   - **iOS（真机 + AltStore / SideStore 侧载）**：卸载重装重置权限后进入局域网传档页验证系统「本地网络」弹窗触发；验证纯 Wi-Fi、Wi-Fi + LocalDevVPN、仅开个人热点三种场景下 Safari 扫码直连上传与微信扫码遮罩引导。
