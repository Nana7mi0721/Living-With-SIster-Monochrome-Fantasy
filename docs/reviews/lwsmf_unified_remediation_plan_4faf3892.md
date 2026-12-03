# 《妹相随～黑白世界的缤纷冒险～》(LWSMF) 轨道 A + 轨道 B 统一无冲突整改执行清单

* **基线核验**：代码仓实测快照 `4faf3892`（承接交接文档 `edb6e906` / `D-116`–`D-118` 基线；注：`LanSaveUploadServer.cs:1244-1273` 的无后缀 32–256 MiB ZIP 前端 4 字节魔数预检在 `4faf3892` 已落地关闭）

* **编制日期**：2026-12-03

* **技术依据**：《Godot 4.7 (.NET 8/9 + GDScript) 跨平台单机游戏 Android 与 iOS 存档流转、本地网络与内嵌 HTTP 服务端深度排障指南》（Deep Research 调研报告）与 `docs/godot/DECISIONS.md`（`D-01..D-118` / `MOB-01..04`）

* **设计原则**：彻底根治架构缺陷（不做表层补丁），100% 遵守历史红线与 Oracle 等价契约，所有未在真机/CI 实测的运行态项均显式标注 `needs-runtime`。

## 一、历史红线零冲突核查矩阵

| 红线约束 | 对应决策 | 本次改造影响评估 | 强制防回归守卫 | 
| ----- | ----- | ----- | ----- | 
| 严禁开启 `disable_3d=yes` / `physics_3d=no` / `navigation_3d=no` | `D-106` | 无触碰（不改 `tools/templates/custom_2d_mono.py`） | 保持原模板脚本不动 | 
| 严禁 `<TrimMode>partial</TrimMode>` 或 `<DirectPInvoke Include="__Internal" />` | `D-111` / `D-116` | iOS 新增 2 个原生 C 导出符号（触发本地网络弹窗 + 网卡分级查询），严格沿用 `IosFilePickerBridge.cs:43-57` 的 `NativeLibrary.GetMainProgramHandle()` + `SetDllImportResolver` + `TryGetExport` | 严禁新增 `DirectPInvoke`；未找到符号时优雅降级至 C# 过滤 | 
| `JsonSerializerIsReflectionEnabledByDefault=false` + `IsAotCompatible=true` | `D-88` | 不新增未注册的反射 JSON DTO；Android 插件传回 IP 列表采用 GDScript `JSON.parse_string()`，C# 侧不引入反射序列化 | 保持 `LwsmfJsonContext` 零反射编译通过 | 
| 核心 VM / RNG / AutoEvents 与 Rust Oracle 100% 等价 | `D-62` / `D-103` / `D-114` | 仅扩展导入适配器 `SaveFormatAdapters.cs` 的 `PlayFrames` 兜底解析，不触碰 `godot/core_cs/` VM 指令、RNG 与 AutoEvents 逻辑 | 跑全量 `dotnet test` 与 `bash tools/godot_check.sh` | 
| `pointing/emulate_mouse_from_touch=false`、`POINTER_HOLD` 12 帧 + 18ms、`ChoiceWindow center.y=288.0`、仅在 `ChoiceWindow` 反转滚动 | `MOB-01..04` / `D-105` / `D-108`–`D-110` | 移动端槽位列表滚动在 `PlayOverlays.gd._input()` 的 `is_modal_open()` 分支内原生处理 `InputEventScreenTouch`/`InputEventScreenDrag` | 严禁改 `project.godot:45`；不改 `GameRoot._on_wheel` 与 `InputRouter.gd` 既有手势 | 
| 默认 `gradle_build/use_gradle_build=false` 快轨保留、`entitlements/increased_memory_limit=false`、严禁 `MANAGE_EXTERNAL_STORAGE` / `QUERY_ALL_PACKAGES` / `addons/godot_ai` | `D-65` / `D-109` / `D-118` | 保留 `export_presets.cfg:73` 默认 `false` 与 `--gradle-build` 双轨；Android 插件用独立 `LwsmfSaveFileProvider` 子类隔绝 Godot 内置 `FileProvider` 冲突；iOS 不加 `NSAllowsArbitraryLoads` 与 `multicast` 权限 | `package_android.sh` 新增 `aapt2 dump permissions/xmltree` 门禁；`release_audit.py --repo-scan` 保持全绿 | 

## 二、轨道 B：系统与网络交互零冲突改造方案（结合 Deep Research 与 `4faf3892` 代码实证）

### B1（P0）：Android 局域网传档「端口绑定失败」与 IPv4 识别根治

#### 1. 实锤代码根因（已通过 `4faf3892` 源码交叉确认）

1. **首要致命根因（`PlatformNotSupportedException` 穿透误报为端口绑定失败）**：

   * `godot/presentation/LanSaveUploadServer.cs:1000` 在 `GetPreferredLanIpv4Addresses()` 中直接遍历 `props.GatewayAddresses`。

   * 据 Deep Research §2.2（`dotnet/runtime#99979`），Android 11+ (API 30+) SELinux 封锁 `/proc/net/route`，.NET `IPInterfaceProperties.GatewayAddresses` 已被标记为 `[UnsupportedOSPlatform("android")]`，**调用即抛 `PlatformNotSupportedException`**。

   * `LanSaveUploadServer.cs:1039` 仅捕获 `NetworkInformationException`，且 `StartServer()`（`LanSaveUploadServer.cs:172`）仅捕获 `SocketException or InvalidOperationException`，导致异常直接穿透至 GDScript 边界，不仅使 `PlayOverlays.gd:2074-2094` 收到空返回并误报 `"无法启动局域网传档服务：端口绑定失败"`，还会泄漏已启动但未回收的 `TcpListener`。

2. **次级结构缺陷（.NET 9 Android 网卡类型退化 + 端口绑定未区分 EACCES）**：

   * .NET 9 在 Android 11+ 上 `NetworkInterfaceType` 恒返 `Unknown (0)`（`dotnet/runtime#51984` / `#99979`），`OperationalStatus` 在 IPv6 路由器下存在状态失真（`dotnet/android#6973`），导致 `LanSaveUploadServer.cs:1011-1012` 的 Wi-Fi 加权失效，且 `VirtualAdapterKeywords`（`LanSaveUploadServer.cs:54-59`）未剔除蜂窝 `rmnet*`/`ccmni*` 与热点 `ap*`。

   * `LanSaveUploadServer.cs:137` 单一绑定 `new TcpListener(IPAddress.Any, 0)`，未优先尝试固定高位端口段（便于排查）与双栈 `DualMode`，也未对 `SocketError.AccessDenied` / `ErrorCode == 13`（`EACCES`，通常因 Release 包遗漏 `android.permission.INTERNET` 缺失内核 `AID_INET` GID 3003）给出精确诊断文案。

#### 2. 彻底改造方案

| 改造层次 | 目标文件与点位 | 具体实现要点 | 
| ----- | ----- | ----- | 
| **C# 端口绑定与异常隔离** | `godot/presentation/LanSaveUploadServer.cs:123-188` | 1\. 引入高位端口扫描 `18080..18120` + 端口 `0` 兜底；每端口优先 `TcpListener.Create(port)`（`IPv6Any + DualMode=true + ReuseAddress=true`），IPv6 不可用时降级 `new TcpListener(IPAddress.Any, port)`。  2\. 捕获 `SocketException` 中 \`SocketError.AccessDenied | 
| **C# 跨平台网卡过滤兜底** | `godot/presentation/LanSaveUploadServer.cs:54-59, 978-1067` | 1\. 仅在 `!OperatingSystem.IsAndroid()` 时读取 `props.GatewayAddresses` 且外包 `try/catch (PlatformNotSupportedException)`。  2\. `VirtualAdapterKeywords` 补齐剔除：`"rmnet"`, `"ccmni"`, `"pdp_ip"`, `"awdl"`, `"llw"`, `"anpi"`, `"ap1"`, `"ipsec"`, `"ppp"`。  3\. Android 零 Gradle 快轨（无插件）兜底：按接口名显式加权（`wlan*`/`eth*` +50 > `ap*`/`softap*`/`swlan*` +25），确保 `use_gradle_build=false` 快轨同样稳定产出可用局域网 IP。 | 
| **Android Kotlin 原生 IP 解析器（插件轨首选）** | 新增 `godot/addons/lwsmf_android_importer/android_plugin/src/main/java/com/lwsmf/remake/importer/AndroidLanIpResolver.kt`  更新 `LwsmfAndroidImporter.kt`  更新 `AndroidManifest.xml` | 1\. 基于 `ConnectivityManager` + `registerNetworkCallback(NetworkRequest.Builder().addTransportType(TRANSPORT_WIFI).removeCapability(NET_CAPABILITY_INTERNET).build())`（仅需普通权限 `ACCESS_NETWORK_STATE`，严禁误用需 `CHANGE_NETWORK_STATE` 的 `requestNetwork`），自动穿透全局 VPN 且兼容无外网纯局域网。  2\. 四级优先级提取：`1. 非 VPN 活跃 Wi-Fi/以太网` → `2. NetworkCallback 缓存物理 Wi-Fi` → `3. API<31 allNetworks 物理 Wi-Fi` → `4. 个人热点 ap*/softap*/swlan*/wlan* RFC1918 私网 IPv4`。  3\. 在 `LwsmfAndroidImporter.kt` 暴露 `@UsedByGodot fun start_lan_ip_monitor()`、`stop_lan_ip_monitor()`、`get_lan_ipv4_list(): String`（JSON 数组），在 `onMainDestroy()` 自动反注册回调。  4\. 插件 `AndroidManifest.xml` 补充声明 `<uses-permission android:name="android.permission.INTERNET" />` 与 `<uses-permission android:name="android.permission.ACCESS_NETWORK_STATE" />`。 | 
| **GDScript 编排与打包门禁** | `godot/presentation_gd/PlayOverlays.gd:2068-2105`  `tools/package_android.sh` | 1\. 打开局域网传档页时若存在 `LwsmfAndroidImporter`，先调 `start_lan_ip_monitor()` 并取 `get_lan_ipv4_list()` 传给 `LanSaveUploadServer`；关闭弹窗时调 `stop_lan_ip_monitor()`。  2\. `package_android.sh` 在 APK/AAB 产出后追加 `aapt2 dump permissions` 静态断言：必须包含 `INTERNET` 与 `ACCESS_NETWORK_STATE`，严禁包含 `MANAGE_EXTERNAL_STORAGE` 与 `QUERY_ALL_PACKAGES`。 | 

### B2（P0）：Android 端存档导入/导出重构（零冲突 FileProvider + 导出双轨 + 导入三级降级）

#### 1. 实锤代码根因（对照 `4faf3892` 与 Deep Research §1.1–1.4）

1. **导入报“未找到文件管理器”**：

   * `AntiSafImportDispatcher.kt:44, 53` 使用了 `pm.resolveActivity(intent, PackageManager.MATCH_DEFAULT_ONLY) != null` 前置校验。Android 11+ 包可见性过滤下 `resolveActivity()` 极易返回假阴性 `null`，直接跳过有效选择器；且 Step 1（`41-49` 行）硬编码厂商包名 `setPackage(pkg)` 直拉，一旦厂商调整导出 Activity 或地区包名即失败。

   * 若测试包是通过默认零 Gradle 快轨（`use_gradle_build=false`）构建，APK 内不含 `LwsmfAndroidImporter` 插件，需在打包脚本说明与运行态提示中明确区分。

2. **导出未接入系统分享面板**：

   * `PlayOverlays.gd:2436` 仅对 `not is_save` 分支接入 Android 插件，导出直接走 `DisplayServer.file_dialog_show`（SAF）。

   * 插件尚未创建独立 `FileProvider` 子类；若直接声明 `androidx.core.content.FileProvider` 将与 Godot 引擎内置 `${applicationId}.fileprovider` + `@xml/godot_provider_paths` 触发 AGP Manifest Merger 冲突。

#### 2. 彻底改造方案

| 改造层次 | 目标文件与点位 | 具体实现要点 | 
| ----- | ----- | ----- | 
| **Manifest 隔离层（零冲突 FileProvider）** | 新增 `.../importer/LwsmfSaveFileProvider.kt`  新增 `.../res/xml/lwsmf_save_export_paths.xml`  更新 `.../src/main/AndroidManifest.xml`  更新 `UriStagingImporter.kt:451-481` | 1\. 创建独立空子类 `class LwsmfSaveFileProvider : FileProvider()`，彻底隔离 `android:name`。  2\. `lwsmf_save_export_paths.xml` **仅开放** `<cache-path name="save_exports" path="save_exports/" />`（严禁 `<root-path>`）。  3\. `AndroidManifest.xml` 声明 `android:authorities="${applicationId}.saveshare.fileprovider"`、`android:exported="false"`、`android:grantUriPermissions="true"`；在 `<queries>` 新增 `ACTION_CREATE_DOCUMENT`（`OPENABLE` + `*/*`），**删除** `24-30` 行冗余硬编码厂商 `<package>` 查询，**保留** `MANAGE_EXTERNAL_STORAGE` 与 `QUERY_ALL_PACKAGES` 的 `tools:node="remove"`。  4\. `UriStagingImporter.kt:456` `collectSelfAuthorities()` 追加 `"$pkgName.saveshare.fileprovider"`，防止自导自循环。 | 
| **导入三级 `try-catch` 降级链** | `.../importer/AntiSafImportDispatcher.kt`（整体重构）  `.../importer/UriStagingImporter.kt` | 1\. **彻底移除** `OEM_FILE_MANAGER_PACKAGES` 硬编码直拉与 `pm.resolveActivity()` 前置校验。  2\. 改由 `try { activity.startActivityForResult(candidate, requestCode); return true } catch (_: ActivityNotFoundException) {}` 驱动 3 级降级：    - **L1（国产 ROM 首选）**：`Intent.createChooser(Intent(ACTION_GET_CONTENT).apply { addCategory(CATEGORY_OPENABLE); type = "*/*"; putExtra(EXTRA_ALLOW_MULTIPLE, true); putExtra(EXTRA_LOCAL_ONLY, true) }, "选择存档文件")`（严禁传窄 `EXTRA_MIME_TYPES` 防 `.sav`/`.rpgsave` 变灰）；    - **L2（标准 SAF 保底）**：`Intent(ACTION_OPEN_DOCUMENT).apply { addCategory(CATEGORY_OPENABLE); type = "*/*"; putExtra(EXTRA_ALLOW_MULTIPLE, true) }`（不包 `createChooser`）；    - **L3（末级兜底）**：`Intent.createChooser(Intent(ACTION_GET_CONTENT).apply { type = "*/*" }, "选择存档文件")`（兼容漏配 `CATEGORY_OPENABLE` 的魔改文件管理器）。  3\. 保留 `UriStagingImporter.kt` 现有 `openInputStream` → `openAssetFileDescriptor` 厂商流兜底、Dirty Stream 清洗、4 字节 ZIP 魔数 256 MiB 策略与 `ShareTrampolineActivity`（含 `isActivityVisible` Android 15/16 BAL 防护）；并在 `UriStagingImporter.kt` 对 ZIP 魔数文件追加 CERT IDS04-J 校验（条目数 `<= 1024`、规范路径防 Zip Slip、实测解压流上限防 Zip Bomb）。 | 
| **导出显式双轨（Sharesheet + SAF/MediaStore）** | `.../importer/LwsmfAndroidImporter.kt`  `godot/presentation_gd/PlayOverlays.gd:2436-2484, 2550-2605` | 1\. 遵循 Deep Research §1.2 唯一生产主架构：**将“系统分享”与“保存到手机目录”解耦为两个一级入口**，严禁使用已废弃的 `EXTRA_CHOOSER_TARGETS` 或语义/回调断裂的 `EXTRA_INITIAL_INTENTS`。  2\. 插件新增 `@UsedByGodot fun export_via_sharesheet(sourcePath: String, displayName: String, chooserTitle: String): Boolean`：后台线程复制至 `cacheDir/save_exports/`（清理 >1h 过期暂存），通过 `LwsmfSaveFileProvider` 生成 `content://` URI，精确映射 MIME（`.json`→`application/json`，`.zip`→`application/zip`，`.sav`/`.rpgsave`→`application/octet-stream`，**严禁传 `*/*`**），**双写 `EXTRA_STREAM` + `ClipData.newRawUri(safeName, contentUri)`**，且在 `sendIntent` 与 `chooserIntent` **双层添加 `FLAG_GRANT_READ_URI_PERMISSION`**。  3\. 插件新增 `@UsedByGodot fun export_to_local_storage(sourcePath: String, displayName: String): Boolean`：拉起 `ACTION_CREATE_DOCUMENT`（`REQUEST_CODE_EXPORT_SAF = 41073`），在 `onMainActivityResult` 流式写入；若极端精简 ROM 抛 `ActivityNotFoundException`，在 API 29+ 自动免权限降级写入 `MediaStore.Downloads`。  4\. 插件新增信号 `save_exported(detail)` 与 `save_export_failed(reason)`。  5\. `PlayOverlays.gd` 在 Android 导出 Step 2（选完格式后）提供纯文本双按钮（无 Emoji）：**「系统分享（微信 / QQ / 其他应用）」**与**「保存到手机目录」**；在零 Gradle 无插件快轨下，“系统分享”按钮自动隐藏或提示切换插件包，“保存到手机目录”直接保底走 `DisplayServer.file_dialog_show`（SAF）。 | 

### B3（P0）：iOS 端局域网传档修复（本地网络隐私触发 + 网卡精确分级 + 微信扫码拦截兜底）

#### 1. 实锤代码根因（对照 `4faf3892` 与 Deep Research §3.1–3.4）

1. **缺失 `NSLocalNetworkUsageDescription`**：`tools/package_ios.sh:522-554` 注入了 `UTExportedTypeDeclarations`（已正确遵循 `public.data`）与 `PrivacyInfo.xcprivacy`，但**完全未注入 `NSLocalNetworkUsageDescription`**，导致 iOS 16.6–18+ 静默丢弃局域网入站连接且不在系统设置生成「本地网络」开关。

2. **被动 TCP 监听不触发授权弹窗**：Apple TN3179 明确规定 `TcpListener` 被动监听不属于门控操作（`Required = no`），不会弹出本地网络权限框。

3. **iOS 网卡误判（`dotnet/runtime#106577` + SideStore LocalDevVPN）**：.NET 8 NativeAOT 在 iOS 上将 `awdl0`（AirDrop）、`llw0`、`ap1` 全标为 `Wireless80211`，而 `LanSaveUploadServer.cs:54-59` 未剔除 `awdl`/`llw`/`pdp_ip`/`anpi`/`ap1`/`ipsec`/`ppp`，且未对 `en*`（Wi-Fi/有线）与 `bridge*`（iPhone 个人热点 `172.20.10.1`）分层排序，导致二维码极易生成不可达虚拟 IP。

4. **微信「扫一扫」内置浏览器拦截**：`LanSaveUploadServer.cs:1112-1285` 缺少微信 UA（`MicroMessenger`）全屏引导遮罩与一键复制网址按钮。

#### 2. 彻底改造方案

| 改造层次 | 目标文件与点位 | 具体实现要点 | 
| ----- | ----- | ----- | 
| **`Info.plist` 本地网络声明** | `tools/package_ios.sh:530-535` | 1\. 幂等写入 `data["NSLocalNetworkUsageDescription"] = "用于在局域网内启动临时存档传输服务，供您的电脑或其他设备扫码导入导出游戏存档。"`。  2\. **严禁**添加 `NSAllowsArbitraryLoads = YES`（ATS 不影响入站 HTTP 且引发审核质询），**严禁**添加 `com.apple.developer.networking.multicast`（免费个人证书 AltStore/SideStore 无法签发）。  3\. 保持 `export_presets.cfg:149-151` 零付费 Entitlement（`increased_memory_limit=false`、`game_center=false`、`push_notifications="Disabled"`），并在 `package_ios.sh` 产物验签步骤确认不含付费 Entitlement 残留。 | 
| **iOS 原生 TN3179 零发包触发 + 精确网卡分级** | `godot/platform/ios/LwsmfIosFilePicker.mm`  `godot/presentation/IosFilePickerBridge.cs`  `godot/presentation_gd/PlayOverlays.gd:2068-2105` | 1\. 在 `LwsmfIosFilePicker.mm`（link `Network.framework`）新增 2 个 `extern "C" LWSMF_IOS_EXPORT` 函数：    - `lwsmf_ios_trigger_local_network_privacy_alert()`：遵循 TN3179，在前台遍历活跃非回环广播网卡（`IFF_UP | IFF_RUNNING | IFF_BROADCAST`, `!IFF_LOOPBACK`），构造 `sockaddr_in6` 链路本地地址 `fe80::1%<ifIndex>`（端口 9），执行 `socket(AF_INET6, SOCK_DGRAM, 0)` + `connect()` + 立即 `close()`——**零网络发包、免 multicast 权限**，隐式触发本地网络授权弹窗；    - `lwsmf_ios_get_classified_lan_ips(char *outBuf, int bufLen)`：结合 `nw_path_monitor`（权威判定 `.wifi` / `.wiredEthernet` 接口名，规避硬编码 `en0`）与 `getifaddrs()` 提取 IPv4，返回 JSON `{"wifi":"...","hotspot":"..."}`，硬性剔除 `lo*`、`pdp_ip*`、`utun*`（含 SideStore LocalDevVPN）、`ipsec*`、`ppp*`、`awdl*`、`llw*`、`anpi*`、`ap*`。  2\. 在 `IosFilePickerBridge.cs` 沿用 `D-116` `NativeLibrary.GetMainProgramHandle()` + `TryGetExport` 独立探测上述两个符号（不影响已有文件选择器可用性），暴露 `TriggerLocalNetworkPrivacyAlert()` 与 `GetClassifiedLanIpsJson()`。  3\. 在 `PlayOverlays.gd._start_lan_qr_session()`：若为 iOS，先调用 `TriggerLocalNetworkPrivacyAlert()`，再读取原生分级 IP（P1 `wifi` 优先，P2 `hotspot` 次之，并在 UI 标注 `（Wi-Fi）` / `（个人热点）`），原生缺失时无缝回退已修复的 C# `LanSaveUploadServer` 过滤结果。 | 
| **传档网页端微信 UA 遮罩与兼容头** | `godot/presentation/LanSaveUploadServer.cs:1112-1285` | 1\. 在 `BuildUploadPageHtml()` 内注入 `/MicroMessenger/i.test(navigator.userAgent)` 全屏遮罩，提示点击右上角 `···` 选择「在默认浏览器中打开 / 在 Safari 中打开」，并提供「复制局域网网址」按钮（含 `navigator.clipboard` 与 `prompt` 降级）。  2\. 在局域网传档页游戏内提示文案补充说明：请使用**系统相机 / Safari / 系统浏览器**扫码（避免微信内置浏览器拦截），且若开启全局代理/VPN 需绕过局域网段。  3\. 预留下载响应头规范（如后续扩展局域网下载）：严格返回 `Content-Type: application/octet-stream` + `Content-Disposition: attachment; filename="..."; filename*=UTF-8''...` + `X-Content-Type-Options: nosniff`（防 iOS Safari 追加 `.txt`）。 | 

## 三、轨道 A + 轨道 B 统一无冲突整改执行清单（按优先级排序）

> 执行顺序建议：**先做 P0 底层与跨端阻断（T1–T3），再做 P1 游戏内确定性 Bug（T4–T6），同步锁因 PC Bug 1（T7），最后收口 P2 与全量自动化/真机门禁（T8）**。各任务涉及文件已做解耦，无交叉冲突。

| 任务 ID | 优先级 | 轨道 | 问题摘要 | 精确文件与行号 | 核心改动与防回归约束 | 验收与测试标准 | 
| ----- | ----- | ----- | ----- | ----- | ----- | ----- | 
| **T1** | **P0** | 轨道 B | Android 局域网传档端口绑定异常（`GatewayAddresses` 抛 `PlatformNotSupportedException` 误报）+ IPv4 获取不可靠 | `godot/presentation/LanSaveUploadServer.cs:54-59, 123-188, 978-1067`  `godot/addons/lwsmf_android_importer/.../AndroidLanIpResolver.kt`（新增）  `.../LwsmfAndroidImporter.kt`  `.../AndroidManifest.xml`  `godot/presentation_gd/PlayOverlays.gd:2068-2105`  `tools/package_android.sh` | 1\. C# 端按 `18080..18120` → `0` 双栈绑定，显式拦截 `EACCES (13)`；隔离网卡枚举异常；Android 跳过 `GatewayAddresses` 并补齐虚拟/蜂窝网卡黑名单。  2\. Kotlin 插件用 `ConnectivityManager` + `registerNetworkCallback(TRANSPORT_WIFI)` 穿透 VPN 提取物理 Wi-Fi IPv4，兜底热点。  3\. 保持默认 `use_gradle_build=false` 快轨可用。 | 1\. 新增 C# 单测验证外部 IP 注入、异常隔离与 Android 网卡过滤。  2\. `package_android.sh` 增加 `aapt2 dump permissions` 门禁。  3\. `needs-runtime`：Android 真机双轨（快轨/插件轨）+ 开启 VPN/热点下均正常生成可扫二维码。 | 
| **T2** | **P0** | 轨道 B | Android 导入报「未找到文件管理器」+ 导出未接入系统分享面板 | `.../importer/LwsmfSaveFileProvider.kt`（新增）  `.../res/xml/lwsmf_save_export_paths.xml`（新增）  `.../src/main/AndroidManifest.xml:13-69`  `.../importer/AntiSafImportDispatcher.kt:1-92`  `.../importer/LwsmfAndroidImporter.kt:1-75`  `.../importer/UriStagingImporter.kt:451-481`  `godot/presentation_gd/PlayOverlays.gd:2436-2484, 2550-2605` | 1\. 独立 `LwsmfSaveFileProvider` 子类 + `${applicationId}.saveshare.fileprovider` + `save_exports/` 缓存路径隔离，零冲突 Godot 内置 `FileProvider`。  2\. 导入删掉 `resolveActivity()` 与厂商包名硬编码，改用 3 级 `try-catch` 降级链（`createChooser(GET_CONTENT)` → `OPEN_DOCUMENT` → 无 `OPENABLE` 兜底）+ ZIP IDS04-J 安全校验。  3\. 导出改为 UI 显式双入口（「系统分享」走 `ACTION_SEND` + `EXTRA_STREAM` + `ClipData` + 双层读权 + 精确 MIME；「保存到手机目录」走 `ACTION_CREATE_DOCUMENT` + API 29+ `MediaStore.Downloads` 兜底）。 | 1\. 更新 Kotlin JUnit 测试覆盖 MIME 映射、ZIP 防 Zip Slip/Zip Bomb 与 `selfAuthorities` 拦截。  2\. `aapt2 dump xmltree` 核验独立 `LwsmfSaveFileProvider` 合并成功且无高危权限。  3\. `needs-runtime`：国产 ROM 真机（小米/OPPO/vivo/华为/荣耀/三星）实测导入与分享到微信/QQ/本地保存。 | 
| **T3** | **P0** | 轨道 B | iOS 局域网传档另一设备扫码无法加载网页（含个人免费证书侧载） | `tools/package_ios.sh:522-554`  `godot/platform/ios/LwsmfIosFilePicker.mm`  `godot/presentation/IosFilePickerBridge.cs:77-136`  `godot/presentation/LanSaveUploadServer.cs:1112-1285`  `godot/presentation_gd/PlayOverlays.gd:2068-2160` | 1\. `package_ios.sh` 注入 `NSLocalNetworkUsageDescription`（不加 `NSAllowsArbitraryLoads` / `multicast`）。  2\. `LwsmfIosFilePicker.mm` + `IosFilePickerBridge.cs` 新增 TN3179 Connected UDP 零发包弹窗触发与 `nw_path_monitor + getifaddrs` 网卡分级（沿用 `D-116` 无 `DirectPInvoke`）。  3\. 网页端增加微信 UA（`MicroMessenger`）提示遮罩与复制地址按钮。 | 1\. `package_ios.sh` 静态断言 `Info.plist` 含 `NSLocalNetworkUsageDescription` 且 `plutil -lint` 通过。  2\. `unittest` / C# 测试验证 iOS 网卡过滤剔除 `awdl0`/`llw0`/`utun*`/`pdp_ip*` 与微信遮罩渲染。  3\. `needs-runtime`：iOS 真机（含 AltStore/SideStore 侧载、Wi-Fi + LocalDevVPN、纯热点）卸载重装后实测弹窗与 Safari 扫码上传。 | 
| **T4** | **P1** | 轨道 A（Bug 2） | 移动端导入/导出选槽列表无法滑动 | `godot/presentation_gd/PlayOverlays.gd:342-378, 1794-1804, 1846-1856`（含 `_backlog_scroll` 与抽屉 `ScrollContainer`）  `godot/tests_gd/ImportPipelineSecurityTest.gd` | 严守 `MOB-02`（`emulate_mouse_from_touch=false`）：将弹窗 `ScrollContainer` 存为成员，在 `PlayOverlays.gd._input()` 的 `is_modal_open()` 分支新增原生 `InputEventScreenTouch`/`InputEventScreenDrag` 滚动（12px 防抖阈值，拖拽态抬手消费事件防误点按钮）。 | 在 `ImportPipelineSecurityTest.gd` 新增合成 `InputEventScreenTouch` + `InputEventScreenDrag` 回归测试，验证 `scroll_vertical` 位移且不误触发下方 `Button.pressed`；`needs-runtime` 移动端实机手感确认。 | 
| **T5** | **P1** | 轨道 A（Bug 3） | 导入存档后游玩时间丢失变为 `0:00` | `godot/core_cs/SaveFormatAdapters.cs:793, 1063, 1864-1876`（及批量导入分支）  `godot/presentation_gd/SaveTransferArchive.gd`  `godot/core_cs/LegacySaveImporter.cs:353`（核验源档）  `godot/tests/SaveImportTest.cs` | 1\. 扩展 `ReadFramesOnSave(JsonElement root)`：`_framesOnSave == 0` 时回退解析 `system._playtime` / 根级 `playtime`（兼容数值秒与 `"HH:MM:SS"`）。  2\. `hbox_bundle` / `hbox_localstorage` 批量导入时解析 `global.rpgsave` 建立 `slot -> playtimeSeconds` 映射回补 `PlayFrames == 0` 槽位。  3\. 核验读档→自动存档 `save_01.json` 链路 `PlayFrames` 单调递增不归零；若用户源档为特定 WOLF `.sav`，按实际二进制结构补充安全回退而不破坏 Oracle。 | 在 `SaveImportTest.cs` 新增 2 条回归测试：① 缺失 `_framesOnSave` 但含 `global.rpgsave` `playtime="01:23:45"` 时导入后 `PlayFrames == 301500`；② 导入后加载再触发自动存档 `save_01.json` `play_frames` 严格递增。 | 
| **T6** | **P1** | 轨道 A（Bug 4） | 导入目标槽位上限为 99，需限制为实际可显示的 32 槽 | `godot/presentation_gd/PlayOverlays.gd`（13 处：`1755, 2231, 2243, 2530, 2729, 2753, 2757, 2762, 2775, 2777, 2781, 2966, 3199`）  `godot/presentation_gd/SaveTransferArchive.gd:1484-1485`  `godot/core_cs/RetailSaveTransfer.cs:32, 213, 290, 524, 888, 975, 1026, 1099` | 1\. 统一常量 `MAX_VISIBLE_SAVE_SLOTS := 32` / `MaxVisibleSaveSlots = 32`。  2\. 导入目标槽位选择器改为 **4 页 × 8 槽（`01-08`..`25-32`）**，所有写入与导出列表上限收紧至 `1..32`。  3\. **保留**文件名解析函数支持 `1..99`（零破坏 `GameRootTest.gd:1192-1213`），原版 `33..99` 单档自动建议映射到 `1..32` 空槽，批量包内 `>32` 槽位跳过并给出中文提示。 | `GameRootTest.gd:1192-1213` 全绿；新增单测验证单档写入 `slot=33` 被拒、原版 `SaveData50.sav` 重映射到 `1..32` 空槽、批量包 `>32` 槽位跳过并提示。 | 
| **T7** | **P1** | 轨道 A（Bug 1） | PC 端自动存档栏（`save1自动存档`）SD 人物放大 \~2.0×–2.3× 溢出顶框 | 候选链路 A：`godot/presentation_gd/AssetDB.gd:898-907` / `PictureStage.gd:644, 807, 849-850`（`hd_manifest.json` `scale` 失配）  候选链路 B：`godot/presentation_gd/PictureStage.gd:500-506, 921-934, 1094-1103` / `godot/core_cs/GameSession.cs:874`（`RefreshSaveUiForSlot` 继承 `scale=100`） | 先在 PC 端复现截图后运行 `PictureStage.dump_pictures()` 对比 `save1` 与 `save2` 的 `resolved_path | tex_size | hd_scale | split | base_size | scale(sx,sy)` 锁因：  \- 命中链路 A：补正 `hd_manifest.json` 并在 `tools/audit_cross_platform_assets.py` 增加 `save_SD_*` / `charicon*` 倍率审计；  \- 命中链路 B：定点修正 `PictureStage.gd:1094-1103` 同槽重绘缩放继承或 `RefreshSaveUiForSlot(1)` 参数重置。 | `needs-runtime`（需先取 PC 端 `dump_pictures()` 实测日志锁因）；修复后在 `PictureStateTest.gd` 补回归测试，确保不破坏 `D-86`/`D-105`。 | 
| **T8** | **P2** | 文档与门禁收口 | `DECISIONS.md` 新决策条目登记、`docs/reviews/README.md` 索引补齐与双端上线门禁固化 | `docs/godot/DECISIONS.md`  `docs/reviews/README.md`  `tools/release_audit.py` | 1\. 登记新决策条目（`D-119`：Android FileProvider 隔离 + 导出双轨 + 导入三级降级；`D-120`：双端局域网传档 Android `ConnectivityManager` / iOS TN3179 权限触发与网卡分级）。  2\. 补齐 `docs/reviews/README.md` 索引。  3\. 核验 `release_audit.py --repo-scan` 与全部自动化门禁。 | 本地全部门禁全绿：`dotnet build godot/Lwsmf.csproj -c Release`、`dotnet test`、`bash tools/godot_check.sh`、`LWSMF_RENDER=1 bash tools/godot_check.sh`、`lint_decisions.py`、`release_audit.py --repo-scan`、`unittest`。 | 

## 四、统一回归与上线前硬性门禁清单

### 1. 本地 / CI 自动化门禁（必绿）

* `dotnet build godot/Lwsmf.csproj -c Release` 与 `dotnet test`（含 `SaveImportTest` 新增游玩时间回补用例与 `LanSaveUploadServer` 新增异常隔离/网卡过滤用例）

* `bash tools/godot_check.sh` 与 `LWSMF_RENDER=1 bash tools/godot_check.sh`（含 `GameRootTest.gd:1192-1213`、`ImportPipelineSecurityTest.gd` 触控滚动用例、`PictureStateTest.gd`）

* `bash -n tools/*.sh`、`python3 -m compileall -q tools converter`、`python3 tools/lint_decisions.py`、`python3 tools/release_audit.py --repo-scan`、`python3 -m unittest`

* Android 插件 Gradle 单测（`./gradlew testDebugUnitTest`）与产物校验：`aapt2 dump permissions`（含 `INTERNET` + `ACCESS_NETWORK_STATE`，禁 `MANAGE_EXTERNAL_STORAGE` / `QUERY_ALL_PACKAGES`）及 `aapt2 dump xmltree`（含独立 `LwsmfSaveFileProvider` 与最小 `<queries>`）

* iOS 产物校验（GitHub Actions `macos-latest`）：`plutil -lint Info.plist` 确认含 `NSLocalNetworkUsageDescription` 且 `UTTypeConformsTo` 为 `public.data`、`PrivacyInfo.xcprivacy` 在包内存在、`ldid -e` 确认侧载 IPA 不含付费专属 Entitlement

### 2. 真机必测矩阵（`needs-runtime`）

* **Android（建议至少 1 台国产 ROM + 1 台近原生）**：

  * 导出双轨：「系统分享」分享 `.sav`/`.rpgsave`/`.json`/`.zip` 到微信/QQ 正常可读不损坏；「保存到手机目录」走 SAF 写入正常（及无插件快轨兜底正常）；

  * 导入：不再提示「未找到文件管理器」，系统选择器可见国产文件管理器/微信下载文件，选定后成功入队；

  * 局域网传档：纯 Wi-Fi、开启全局 VPN、手机开个人热点三种拓扑下均成功启动并生成可访问二维码；

  * 触控交互：导入/导出选槽列表手指上下流畅滑动，轻点选槽不误触、滑动抬手不误点。

* **iOS（真机，含 AltStore / SideStore 个人免费证书侧载）**：

  * 卸载重装重置未确定状态后进入局域网传档页，前台正常触发系统「本地网络」授权弹窗；

  * 纯 Wi-Fi、Wi-Fi + SideStore LocalDevVPN、仅开个人热点（`bridge100`）三种拓扑下二维码 IP 均准确且可由另一设备 Safari / 桌面浏览器直连上传；

  * 微信「扫一扫」打开页面时正确显示切换浏览器遮罩与一键复制地址按钮。

* **PC（Windows）**：

  * 复现 `save1自动存档` 界面导出 `PictureStage.dump_pictures()` 日志锁定 Bug 1 根因，修复后 `save1` / `save2` / `save4` SD 人物尺寸完全一致；

  * 导入 `SaveData50.sav` 单档可自动重映射到 `1..32` 空槽，导入 HBOX 存档后游玩时间与自动存档累加时间均正常显示不为 `0:00`。

* **2026–2027 商店合规前瞻备忘**：Google Play 已强制 `targetSdk=36`（本仓已对齐），2027-02-01 起强制 64 位 `.so` 16 KB 内存页对齐；Apple 将于 2027-04 起强制 Xcode 27 / iOS 27 SDK 与 `UIScene` 生命周期（届时需同步核查 `LwsmfIosFilePicker.mm` Open-In 回调对 `SceneDelegate` 冷/热启动双路径覆盖）。