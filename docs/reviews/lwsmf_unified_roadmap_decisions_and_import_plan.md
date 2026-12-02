# 《妹相随～黑白世界的缤纷冒险～》（LWSMF）历史决策清算、iOS 原生修复与跨端分享导入 / 安卓去 SAF 统一规划总报告

- **当前代码基线**：`38f2d3bfee1db66d0e7c9d3a8a6d1b5876d78ad9`（`D-115`，Godot 4.7.2 .NET + `gl_compatibility` / GLES3，Windows / Android / iOS 三端）
- **报告定位**：整合前两轮对话的 **iOS 原生“文件”应用失灵根因**、**`D-01`..`D-115` 历史决策清算与全仓逐条核对**，并结合《跨端分享导入与安卓去SAF方案.docx》与 LWSMF 实际构建管线，输出一份**零红线冲突、分阶段可落地**的统一架构规划与整改蓝图（规划演进编号：`D-116` → `D-117` → `D-118`）。

---

## 一、历史决策全景清算与全仓逐条核对摘要（整合前两轮核查结果）

### 1.1 历史决议覆写与废弃清算表（12 条，扫清旧口径）

以下历史条目已被后续正式决策取代或修订，开发与评审必须以「当前唯一生效口径」为准：

| 旧条目 | 已失效旧口径 | 取代/修订条目 | 当前唯一生效口径 | `DECISIONS.md` 状态 |
| --- | --- | --- | --- | --- |
| `D-01` | 仅面向 Windows x64，不为移动端牺牲架构 | `D-66`/`D-79`/`D-80`/`D-83`/`D-92`/`D-109` | **Windows x64 / Android arm64 / iOS arm64 三端并行交付**（仍以 C# 确定性核心为本） | 待补标注 |
| `D-07` & §3 | 原版 `.sav` 不要求回写，“留到 M3 之后决定” | `D-90`/`D-108`/§5 | **已支持 Steam `0x8C` / DLsite `0x8E` `.sav` 与 HBOX `.rpgsave` 双向导出与智能导入**（不承诺恢复原版无协程 `pc`/栈） | §5 已标，**`D-07`/§3 冲突待清** |
| `D-11` | 发布包不含原版素材 | `D-53`/`D-64`/`D-94` | Git 严禁提交零售素材；发布包允许携带离线转换数据与真无损 `media.pak` | 已标注 |
| `D-12` & §5 | Compatibility 渲染器“尚未定稿（M0 结束）” | `D-79`/`D-85`/`project.godot` | **`gl_compatibility`（GLES3）已定稿**为三端唯一渲染器 | 待补标注 |
| `D-16` / `D-17` | `KeyCodeForPoll` 不过滤 mask；传送按 `_map_id` | `D-20`/`D-39` | `123`/`126` 走三态权限状态机；`op130` map id 为 `SysDatabase` type0 行号 | 已标注 |
| `D-54`（音量） | 系统 BGM/SE 主音量联动“无数据源” | `D-78` | `AudioManager` 已接入 `Sys[100..102]` 七级主音量（`<= 1` 静音 `-60 dB`） | 待补标注 |
| `D-70`（`124`） | `124` field 2/3 返回缩放百分比 | `D-72` | `124` field 2/3 按 WOLF 语义返回像素宽高（`scale==0` 返回基准尺寸） | 已标注 |
| `D-81`（窗口） | `project.godot` 设 `window_width_override=2048`/`1152` | `D-91`/`DisplayAndHotkeyPrefs.gd` | `project.godot` 保持 `1024×576` 防高 DPI 笔记本首帧溢出，启动由 `fit_window_to_usable_area()` 适配 | 待补标注 |
| `D-90`（iOS 权限） | `entitlements/increased_memory_limit=true` | `D-109` | 无签名侧载预设固定 `entitlements/increased_memory_limit=false`（防侧载拒装） | 待补标注 |
| `D-95`（安装器） | `WizardStyle=classic` 经典左栏 | `D-96`/`D-100`/`D-101` | `WizardStyle=modern` 四页紧凑向导 + 双原字节海报（完成页 `WizardBitmapImage2` 按真实源图比例） | 待补标注 |
| `D-102`（透明度） | 占用槽 `Process Time >= 1` 强制 `opacity=0` | `D-105` | 仅对先前不可见槽位置 `0`，已可见槽位重绘保留原透明度防闪屏 | 建议反向标注 |
| `D-110` → `D-111` | `D-110` 加 `DirectPInvoke("__Internal")`；`D-111` 撤除并假设自动走 `dlsym(RTLD_DEFAULT)` | **本报告 Phase 1（`D-116`）** | **实机证伪**：不加 `DirectPInvoke`，改由 `IosFilePickerBridge.cs` 使用 `NativeLibrary.GetMainProgramHandle()` 显式解析导出符号 | **P0 实机冲突（待修）** |

### 1.2 全仓代码逐条核对结论（`38f2d3bf` 实证）

- **1 项 P0 跨决策实机冲突**：`godot/presentation/IosFilePickerBridge.cs:20-32` 使用 `[DllImport("__Internal")]`，但 `D-111` 撤除了 `<DirectPInvoke Include="__Internal" />`。在 .NET 8 NativeAOT 默认动态绑定模式下（[Microsoft Learn - Native AOT Interop](https://learn.microsoft.com/en-us/dotnet/core/deploying/native-aot/interop)），`"__Internal"` 并非特殊关键字，运行时直接尝试 `dlopen("__Internal")` 抛出 `DllNotFoundException`，导致跨语言 `call("PickImportFile")` 返回 `null` 并静默失败。
- **1 项 P1 次生防线遗漏**：`godot/presentation_gd/PlayOverlays.gd:2067-2099` 在 `PickImportFile()` 失败后未拦截 iOS，直接落入 `FileDialog.new()`（因 `is_android == false` 赋予 `ACCESS_FILESYSTEM`，弹出指向 `/` 的桌面文件浏览器）。
- **10 处 `DECISIONS.md` 覆写与 §3/§5 过时漂移**（见 1.1 表）。
- **其余 6 大域核心决议全部通过源码实证**：C# VM/Oracle（`EventVm`/`AutoEvents`/`WolfRng`/`SaveCodec`/`SaveMigrator`）、音频三轨与主音量（`SoundChannel`/`AudioManager`）、移动端触控与生命周期（`MOB-01..04`、`InputRouter`、`ChoiceWindow`、`GameRoot` 3 处 `quit()` 均受 `is_ios_platform()` 守卫）、桌面快捷键与 `Integer` 启动缩放、`crates/` Rust 引擎及工具链均与现行口径 100% 一致。

---

## 二、LWSMF 项目现状侦察与《跨端分享导入与安卓去SAF方案》裁剪决策

按照参考文档 §3.1「Agent 接入前项目侦察协议」，对 LWSMF（`38f2d3bf`）实仓核查结果如下：

| 侦察维度 | LWSMF 实仓现状（`38f2d3bf`） | 对新功能落地的架构约束 |
| --- | --- | --- |
| **引擎与语言** | Godot 4.7.2 .NET（C# 核心 + GDScript 表现层），`godot/Lwsmf.csproj` 启用 `JsonSerializerIsReflectionEnabledByDefault=false`、`IsAotCompatible=true` | 所有新增 C# DTO 必须注册到 `LwsmfJsonContext`（零反射）；Android 面向 `net9.0`，Windows/iOS 面向 `net8.0` |
| **Android 导出管线** | `export_presets.cfg:73` 当前为 **`gradle_build/use_gradle_build=false`**，仓库**无 `godot/android/` 与 `godot/addons/`**；`permissions/internet=false`、`access_network_state=false`；包名 `com.lwsmf.remake` | 不改动 `use_gradle_build` 无法向 `AndroidManifest.xml` 注入 `ShareTrampolineActivity` 或 `<queries>`；因此必须把 **零 Gradle 可落地能力（Phase 2 局域网扫码上传）** 与 **需 Gradle v2 插件能力（Phase 3 反向导入 + 去 SAF 路由）** 解耦分期 |
| **iOS 导出管线** | `export_presets.cfg:143` 已启用 `export_project_only=true`、`user_data/accessible_from_files_app=true`、`accessible_from_itunes_sharing=true`、`entitlements/increased_memory_limit=false`（侧载）；`tools/package_ios.sh` 已有 `clang++` 编译 `liblwsmf_ios_picker.a` + `-force_load` + `plistlib` 修改 `Info.plist` 管线 | **极低改造成本**：可直接在现有 `LwsmfIosFilePicker.mm` 与 `package_ios.sh` 上增量扩展 iOS `CFBundleDocumentTypes` + 自定义 UTI + 外部 URL Staging，无需引入 Xcode 多 Target |
| **业务文件契约** | 支持 4 类存档：`.sav`（Steam `0x8C` / DLsite `0x8E`）、`.rpgsave`（HBOX）、`.json`（原生 `save_NN.json` / `System.json` / `hbox_localstorage.json`）、`.zip`（批量包）；现有上限 `256 MiB / 256 项 / 32 MiB`，`SaveTransferArchive.gd` 已有 ZIP64 预检与 Zip Slip/Bomb 拦截，`SaveFormatRegistry` 已有内容优先魔数探测 | 新规划的原生 Staging 层只负责**安全接管外部流并落盘**，上游通过统一 `PendingImportQueue` 交给现有 `PlayOverlays` 两按钮向导与 `SaveTransferArchive`，**零改动 `core_cs/` VM/RNG/Oracle** |

### 模块裁剪清单（因地制宜，拒绝盲目照搬）

| 参考文档模块 | 决策 | 理由（结合 LWSMF 实际） |
| --- | --- | --- |
| **统一跨端 Staging 沙盒 + `PendingImportQueue`（冷/热启动 Poll + Ack）** | **必选（核心底座）** | 一次建设同时服务 iOS 反向导入、局域网扫码上传与 Android 反向导入，彻底解耦原生层与 Godot 渲染/弹窗初始化时序 |
| **iOS 游戏内 `UIDocumentPickerViewController` 修复** | **必选（Phase 1 / P0）** | 立即修复当前手机截图中的 P0 阻断（`NativeLibrary.GetMainProgramHandle()` + 禁 `FileDialog` 回退） |
| **iOS 反向导入（路径 A：`CFBundleDocumentTypes` + 自定义 UTI + `UIScene`/URL 兼容）+ `PrivacyInfo.xcprivacy`** | **必选（Phase 2）** | 打通微信/QQ/AirDrop/“文件”App“用其他应用打开”，复用 `package_ios.sh` 现有管线，零额外签名复杂度 |
| **跨端局域网 HTTP 扫码上传（方案二，基于 .NET `TcpListener`）** | **必选（Phase 2）** | **零 Gradle、零三方依赖、Android + iOS + Windows 三端通用**；跨设备传档时游戏常驻前台，100% 免疫 Android 14+ Cached Apps Freezer 且免 Foreground Service；彻底解决手机端找文件难 |
| **Android 反向导入（`ShareTrampolineActivity`）+ 去 SAF 厂商文件管理器路由（方案一 `AntiSafImportDispatcher`）** | **必选（Phase 3）** | 通过独立 Godot Android v2 Plugin（`.aar`）实现，彻底解决 Android 微信/QQ 聊天存档直导与跳过简陋原生 `DocumentsUI` |
| **iOS Share Extension（路径 B）** | **暂不纳入** | 需独立 Extension Target、双 Bundle ID、App Group 权限与双签名 Profile，与 LWSMF 无签名侧载 IPA 形态冲突，且受 120 MB 内存墙限制；路径 A 已覆盖微信/QQ/AirDrop/“文件”App |
| **Android Photo Picker（方案三）** | **不纳入** | 仅支持图片/视频，不支持 `.sav`/`.rpgsave`/`.json`/`.zip` 存档 |
| **Android `MANAGE_EXTERNAL_STORAGE` 自绘浏览器（方案五）** | **不纳入** | 华为/小米/OV 侧载弹高风险警告，且 Android 11+ 仍无法读取微信/QQ `/Android/data/` 私有目录；收益远低于「反向导入 + 厂商路由 + 扫码上传」 |
| **纯血鸿蒙 HarmonyOS NEXT（§1.2 / §3.5）** | **不纳入** | Godot 4.7.2 .NET 当前仅支持 Windows / Android / iOS |

---

## 三、统一跨端 Staging 沙盒契约（所有新旧导入通道的唯一汇流点）

遵循参考文档 §3.2，任何新增外部入口（iOS 反向导入、局域网扫码上传、Android 反向导入/去 SAF）均不得将原始 `content://` URI 或外部安全作用域 URL 暴露给游戏逻辑层，必须统一落盘至 Staging 目录并写入持久化队列 `pending_imports.json`：

1. **Staging 目录位置**：
   - Android / iOS / 桌面统一映射至 Godot `user://cache/import_staging/<batch_id>/`（原生层对应应用私有 `cacheDir/import_staging/<batch_id>/` 或 `Caches/ImportStaging/<batch_id>/`），队列索引文件 `pending_imports.json` 位于同级根目录。
2. **统一载荷格式（`ImportBatchPayload` JSON，注册进 `LwsmfJsonContext`）**：
   ```json
   {
     "schema_version": 1,
     "batch_id": "uuid-v4",
     "source": "ios_open_in_cold | ios_open_in_warm | lan_http_upload | android_share_trampoline | android_oem_picker",
     "timestamp_utc_ms": 1796184720000,
     "files": [
       {
         "staging_path": "<abs_path_in_import_staging>",
         "display_name": "SaveData01.sav",
         "declared_mime": "application/octet-stream",
         "detected_magic": "wolf_sav | hbox_rpgsave | json_text | zip | unknown",
         "size_bytes": 387265,
         "sha256": "..."
       }
     ],
     "warnings": []
   }
   ```
3. **6 条强制安全与状态机契约**：
   - **冷/热启动双模式消费**：原生层先原子写入 `pending_imports.json` 再触发热启动唤醒；`GameRoot.gd` 在主场景初始化完成后及每次 `NOTIFICATION_APPLICATION_RESUMED` / `FOCUS_IN` 主动调用 `poll_pending_import_batches()`，避免冷启动早于引擎就绪丢事件。
   - **显式 ACK 与 24 小时孤儿回收**：用户在 `PlayOverlays` 完成导入或点击取消后调用 `ack_import_batch(batch_id)` 立即删除对应 Staging 目录与队列项；冷启动异步清扫超过 24 小时的孤儿目录。
   - **流式配额硬上限**：对齐现有红线 `256 MiB` 单文件上限（或按单槽存档 32 MiB / 批量 ZIP 256 MiB 分级）、单批次最多 `20` 个文件，流式拷贝前预检磁盘剩余空间（`>= 2.5×` 文件大小），超限即中断并删除半成品。
   - **Dirty Stream 与 Confused Deputy 防护**：严禁直接拼接外部 `DISPLAY_NAME` / `lastPathComponent`；必须提取基名、过滤路径分隔符与 `..` 并执行 `canonicalPath.startsWith(stagingDir + sep)` 断言；Android 端拒绝指向自身 `ContentProvider` authority 或应用私有 `dataDir` 的外部 URI。
   - **Zip Slip / Zip Bomb 复用既有防线**：所有 `.zip` 落盘后直接进入现有 `SaveTransferArchive.gd` 的 ZIP64 感知 EOCD/CD 预检（同时在 Android Java/Kotlin 侧遵守 `ZipPathValidator` 异常捕获，严禁禁用系统校验）。
   - **与游戏状态安全衔接（零冲突游戏核心）**：收到外部导入批次时，若当前处于 `boot` / `bootstrap` / `faulted` 状态，先暂存在队列不弹弹窗；待进入标题页或局内安全态后弹出确认条/打开现有 `PlayOverlays` 存档导入向导（单文件自动走选栏位页，ZIP/多文件走批量覆盖确认页），**绝不绕过玩家确认直接覆写存档**。

---

## 四、分阶段实施规划（可直接交付本地开发 Agent）

### Phase 1（P0/P1 立即止血 + 文档清算 → 记入 `D-116`）

**目标**：彻底修通 iOS 原生“文件”应用导入/导出、封死 iOS `FileDialog` 回退，并清算 `DECISIONS.md` 历史漂移。

1. **修复 `godot/presentation/IosFilePickerBridge.cs`（P0）**：
   - **严禁**在 `godot/Lwsmf.csproj` 重新添加 `<DirectPInvoke Include="__Internal" />`（守住 `D-111`）。
   - 在 `IosFilePickerBridge` 静态初始化中通过 .NET 8 官方 [`NativeLibrary.GetMainProgramHandle()`](https://github.com/dotnet/runtime/issues/56331) 获取主可执行文件（`Lwsmf.app/Lwsmf`）句柄，并用 `NativeLibrary.SetDllImportResolver(typeof(IosFilePickerBridge).Assembly, ...)` 将 `"__Internal"` 映射到该句柄（外层加 `try/catch (InvalidOperationException)` 防重复注册）。
   - 在 `IsAvailable()` 中不仅判断 `OperatingSystem.IsIOS()`，还通过 `NativeLibrary.TryGetExport` 一次性探测并缓存 `lwsmf_ios_present_import_picker`、`lwsmf_ios_present_export_picker`、`lwsmf_ios_poll_picker_result` 三个符号是否存在；新增 `public string LastError { get; private set; } = "";`，在 `PickImportFile`/`ExportFile`/`PollResult` 中捕获 `DllNotFoundException` / `EntryPointNotFoundException` 写入 `LastError` 并返回 `false`/空字典。
   - 保持 `D-110`/`D-112` 契约：`IsAvailable()` 为实例方法，复用 `_pollBuf` 与 `_emptyResult`（60Hz 空转零分配）。
2. **修复 `godot/presentation_gd/PlayOverlays.gd:2067-2099`（P1）**：
   - 在 `_open_file_dialog()` 中，只要 `OS.has_feature("ios")` 为 `true`，无论导入/导出都只走 `ios_picker` 分支并在结尾 `return`，**彻底禁止落入 `FileDialog.new()`**；若打开失败，在 `_transfer_status` 显示 `"无法打开系统“文件”应用进行导入（%s）"`（附 `LastError`）。
3. **清算 `docs/godot/DECISIONS.md`（P2）**：
   - 新增 `D-116` 记录上述修复与全量历史决议清算；按本报告 1.1 表补齐 `D-01`、`D-07`/§3、`D-12`/§5、`D-54`、`D-81`、`D-90`、`D-95`、`D-100`、`D-102`、`D-110`/`D-111` 的修订标注与过期里程碑收口；跑通 `python3 tools/lint_decisions.py`。
4. **交付动作**：重新触发 GitHub Actions `ios-unsigned.yml` 产出新版引擎层 IPA（含新版 `Lwsmf.dylib`）→ 注入游戏数据 → 真机验证导入/导出均弹出原生“文件”应用。

---

### Phase 2（零 Gradle 跨三端高性价比升级 → 记入 `D-117`）

**目标**：在不触动 Android 无 Gradle 快速出包管线的前提下，一步到位补齐 **iOS 系统反向导入** 与 **Android + iOS 通用局域网 HTTP 扫码上传**。

#### 2.1 iOS 系统反向导入（微信/QQ/AirDrop/“文件”App“用其他应用打开”）
1. **`tools/package_ios.sh`（`Info.plist` 与 `PrivacyInfo.xcprivacy` 注入）**：
   - 复用现有 `plistlib` 补丁，向宿主 `Info.plist` 写入：
     - `UTExportedTypeDeclarations`：声明自定义 UTI `com.lwsmf.remake.wolf-save`（`.sav`）与 `com.lwsmf.remake.hbox-save`（`.rpgsave`），**`UTTypeConformsTo` 严格设为 `["public.data"]`**（避免 AirDrop 被 QuickLook 截胡成纯文本预览）；
     - `CFBundleDocumentTypes`：注册自定义 UTI（`LSHandlerRank = Owner`）以及 `public.zip-archive` / `public.json`（`LSHandlerRank = Alternate`，绝不把 `public.json` 放首位）；
     - 保持已有 `LSSupportsOpeningDocumentsInPlace = true` 与 `UIFileSharingEnabled = true`。
   - 检查 Xcode 导出产物是否已含 `PrivacyInfo.xcprivacy`：若存在则合并、不存在则创建唯一一份，声明 `NSPrivacyAccessedAPICategoryFileTimestamp` 原因码 `C617.1` 与 `3B52.1`（绝不创建第二份重名清单）。
2. **`godot/platform/ios/LwsmfIosFilePicker.mm`（扩展为统一 iOS 导入桥接）**：
   - 保留现有 `UIDocumentPickerViewController` 全部逻辑与 `0.45s` `systemUptime` 单调防抖（`D-115`）。
   - 新增外部 URL 接收入口 `lwsmf_ios_handle_open_url(NSURL *url, BOOL isColdStart)` 与 `lwsmf_ios_poll_pending_batch(char *out_buf, int buf_len)`、`lwsmf_ios_ack_pending_batch(const char *batch_id)`：
     - 挂接方式：通过 Objective-C Runtime 在 `+load` 或启动钩子安全 swizzle / 挂接 Godot iOS 的 `UIApplicationDelegate`（`application:openURL:options:`）与 `UISceneDelegate`（`scene:willConnectToSession:options:` 冷启动 + `scene:openURLContexts:` 热启动），兼容当前 Godot 4.7.2 与未来 Xcode 27 / iOS 27 `UIScene` 强制基线；
     - 读取流程：成对调用 `startAccessingSecurityScopedResource` / `stopAccessingSecurityScopedResource`，经 `NSFileCoordinator` 协调流式拷贝（兼容 iCloud Drive 按需下载）至 `Caches/ImportStaging/<batch_id>/`，执行文件名净化与 `256 MiB` 上限校验，若源文件位于 `/Documents/Inbox/` 则拷贝成功后删除冗余副本，并原子更新 `pending_imports.json`。
3. **C# 桥接与 GDScript 消费**：
   - `IosFilePickerBridge.cs` 同步通过 `NativeLibrary.GetMainProgramHandle()` 绑定 `lwsmf_ios_poll_pending_batch` / `lwsmf_ios_ack_pending_batch`；
   - `GameRoot.gd` 在启动就绪与 `RESUMED`/`FOCUS_IN` 时轮询待消费批次，交给 `PlayOverlays` 现有导入向导弹窗处理并 ACK。

#### 2.2 跨端局域网 HTTP 扫码上传（Android + iOS 零权限、免 SAF、免 FGS）
1. **新增 `godot/presentation/LanSaveUploadServer.cs`（纯 .NET 8/9 `TcpListener`，零三方库）**：
   - **严格按需启停**：仅当玩家在 `PlayOverlays` 存档导入导出弹窗点击「局域网扫码传档」时启动监听（`TcpListener(IPAddress.Any, 0)` 随机高位端口），关闭弹窗或无活动超时 5 分钟立即关闭并释放端口；切后台（`APPLICATION_PAUSED`）立即关闭服务。
   - **安全防护**：每次启动生成 6 位随机一次性 Token 拼入 URL（`http://<lan_ip>:<port>/?token=<6位>`）；内嵌极简中文单页 HTML（支持拖拽/选择 `.sav`/`.rpgsave`/`.json`/`.zip` 上传与实时进度反馈）；流式解析 `multipart/form-data` 直写 `user://cache/import_staging/<batch_id>/`（绝不整包读入内存），复用文件名净化、`256 MiB` 上限与魔数校验。
   - **界面引导**：在 `PlayOverlays` 弹窗内用纯 GDScript/纹理生成二维码（或大号清晰局域网地址 + 一键复制）并明确引导**“用电脑或另一台手机浏览器扫码上传（保持当前页面前台常驻）”**——游戏始终前台运行，**完全不需要 Android Foreground Service，100% 免疫 Android 14+ Cached Apps Freezer**。
2. **Android 权限增量**：仅在 `godot/export_presets.cfg` 的 `[preset.1.options]` 将 `permissions/internet=true`、`permissions/access_network_state=true`（属于普通权限，零敏感弹窗、零商店审核障碍，且不开启 `use_gradle_build` 即可直接生效）。

---

### Phase 3（Android 深度原生升级：反向导入 + 去 SAF 厂商路由 → 记入 `D-118`）

**目标**：打通 Android 微信/QQ 聊天文件「用其他应用打开」与系统分享面板直导，并让游戏内「导入存档」按钮在小米/华为/荣耀/OPPO/一加/真我/vivo/三星上优先唤起厂商自带文件管理器而非简陋原生 `DocumentsUI`。

1. **前置工程门禁（必须先验证，零破坏现有流水线）**：
   - 评估并验证 Godot 4.7.2 .NET 下 `gradle_build/use_gradle_build=true` 与 `D-85` 定制模板（`custom_2d_mono.py`）的兼容性，确保 `tools/package_android.sh` 支持双轨构建或平滑切至 Gradle 构建且仍通过 `postprocess_android_apk.py` 16 KB 页对齐与 v2/v3 签名门禁。
   - 保持 `export_presets.cfg` 排除 `addons/godot_ai/*`，仅白名单放行自研插件 `godot/addons/lwsmf_android_importer/`（守住 `D-65` `release_audit.py` 禁运检查）。
2. **新建 Godot Android v2 Plugin（`godot/addons/lwsmf_android_importer/` + Kotlin 源码）**：
   - **`AndroidManifest.xml` 合并片段**：
     - 显式声明 `<uses-permission android:name="android.permission.MANAGE_EXTERNAL_STORAGE" tools:node="remove" />` 与 `QUERY_ALL_PACKAGES` 移除护栏；
     - 声明合规 `<queries>`：包含 `ACTION_GET_CONTENT` / `ACTION_OPEN_DOCUMENT` 与已核验的 7 大厂商自带文件管理器包名（`com.android.fileexplorer`、`com.mi.android.globalFileexplorer`、`com.huawei.filemanager`、`com.hihonor.filemanager`、`com.coloros.filemanager`、`com.android.filemanager`、`com.sec.android.app.myfiles`）；
     - 注册独立透明中转 **`ShareTrampolineActivity`**（`android:exported="true"`、`excludeFromRecents="true"`、`noHistory="true"`、`taskAffinity=""`、`theme="@android:style/Theme.Translucent.NoTitleBar"`，**严禁声明 `android:screenOrientation`** 防 Android 8.0 透明主题闪退），声明 `ACTION_VIEW`（`content`+`file`+`*/*`）、`ACTION_SEND`（不带 `scheme`/`pathPattern`）与 `ACTION_SEND_MULTIPLE` 三组 `<intent-filter>`。
   - **`UriStagingImporter.kt`**：
     - 优先 `ClipData`、回退 `IntentCompat.getParcelableExtra` / `intent.data` 提取 URI；
     - 拒绝指向本应用自身 `ContentProvider` authority 或 `dataDir` 的 URI；
     - 优先 `openInputStream`，失败自动降级 `openAssetFileDescriptor(uri, "r")`（适配 vivo/Funtouch）；
     - 兼容 MIUI 14+ 空 `Cursor` 的 `DISPLAY_NAME` 净化与 64 KB 流式拷贝至 `cacheDir/import_staging/<batch_id>/`，校验 `256 MiB` 上限与魔数。
   - **`ShareTrampolineActivity.kt`**：
     - 过滤 `FLAG_ACTIVITY_LAUNCHED_FROM_HISTORY != 0` 防止从最近任务切回重复弹窗；
     - 在保持窗口前台可见（极简居中 `ProgressBar`）的窗口期内完成后台单线程流式拷贝并写入 `pending_imports.json`（保住临时 URI 权限与 Android 15/16 BAL 前台窗口）；
     - 使用与 Godot 主 `Activity` 过滤器精确匹配的 `ACTION_MAIN + CATEGORY_LAUNCHER`（满足 Android 15+ Safer Intents）拉起游戏主界面后再 `finish()`。
   - **`AntiSafImportDispatcher.kt`（去 SAF 三级漏斗）**：
     - Step 1：按 `Build.MANUFACTURER` 匹配厂商自带文件管理器包名，经 `resolveActivity()` 探测后用 `ACTION_GET_CONTENT` 直拉；
     - Step 2：降级通用 `ACTION_GET_CONTENT` 选择器（允许玩家选 ZArchiver / MT 管理器等）；
     - Step 3：最终兜底原生 `ACTION_OPEN_DOCUMENT`（捕获 `ActivityNotFoundException`）；
     - Step 4：全失败时返回 `false`，由 `PlayOverlays` 优雅引导玩家使用「局域网扫码上传」或「微信/QQ 反向分享导入」，不再落入无用弹窗。
   - **Godot 桥接单例（`LwsmfAndroidImporter` `GodotPlugin`）**：向 GDScript 暴露 `launch_smart_file_picker()`、`poll_pending_batches()`、`ack_batch(batch_id)`，在 `PlayOverlays.gd` 与 `GameRoot.gd` 接入与 Phase 2 完全同一套 `PendingImportQueue` 消费管线。

---

## 五、零冲突红线防火墙（与历史决策逐条交叉校验）

| 历史红线 / 决策 | 潜在冲突风险点 | 本规划的零冲突保障措施 |
| --- | --- | --- |
| **`D-111`（禁 `DirectPInvoke("__Internal")`）** | 修复 iOS 选择器时若误加回 `DirectPInvoke`，会再次打崩 `Lwsmf.dylib` 链接 | Phase 1 明确**严禁**改 `Lwsmf.csproj`，全部走 `NativeLibrary.GetMainProgramHandle()` + `SetDllImportResolver` |
| **`D-88`（iOS AOT 零反射）** | 新增 `ImportBatchPayload` / `LanSaveUploadServer` 若用反射版 `JsonSerializer` 会在 iOS 崩溃 | 所有新增 C# JSON DTO 统一注册到 `LwsmfJsonContext`，保持 `JsonSerializerIsReflectionEnabledByDefault=false` |
| **`D-109`（iOS 无签名侧载 `increased_memory_limit=false` 与切后台停渲染）** | Share Extension 或后台常驻 HTTP 服务会破坏侧载签名或触发 iOS 后台被杀 | 裁撤 Share Extension；`LanSaveUploadServer` 在 `APPLICATION_PAUSED` 立即关闭，仅前台弹窗期间存活 |
| **`D-85` / `D-111`（`custom_2d_mono.py` ClassDB 红线）** | Phase 3 接入 Gradle 插件时误改模板参数 | 不触碰 `custom_2d_mono.py` 的 3D/Physics/Nav 开关，且保留 `postprocess_android_apk.py` 16 KB 页对齐校验 |
| **`D-65`（`release_audit.py` 排除 `addons/godot_ai`）** | 新增 `godot/addons/lwsmf_android_importer/` 可能触发审计误报 | `export_presets.cfg` 仅对 Android 预设白名单放行自研插件，桌面/iOS 预设仍排除 `addons/*`，`release_audit.py` 保持封禁 `addons/godot_ai` |
| **`MOB-01..04` / `D-105` / `D-108` / `D-109`（触控与 UI 红线）** | 新增扫码弹窗或待导入提示条可能干扰 `InputRouter` 触控状态机 | 全部新增 UI 均托管在 `PlayOverlays` 模态体系内，自动受 `PlayOverlays.consumes_touch_point()` 与 `D-84` 模态拦截保护，不触碰 `InputRouter` / `ChoiceWindow` / `GameRoot._on_wheel` |
| **`D-62` / `D-103` / `D-114`（核心 VM / RNG / Oracle 100% 一致）** | 导入逻辑渗入核心层会破坏 149,655 / 989,439 步对拍 | 本规划 100% 停留在表现层与平台原生层，**零改动 `godot/core_cs/` VM/RNG/AutoEvents** |

---

## 六、分阶段验收与真机必过矩阵（`needs-runtime`）

| 阶段 | 编号 | 验收场景 | 通过标准 |
| --- | --- | --- | --- |
| **Phase 1** | `V-01` | iOS 游戏内“文件”应用导入/导出 | 重跑 `ios-unsigned.yml` 出新引擎层 IPA 并注入后，点击导入/导出均直接唤起原生 `UIDocumentPickerViewController`；异常时仅显示带 `LastError` 中文提示，**绝不弹出 Godot `FileDialog`** |
| **Phase 1** | `V-02` | 文档与本地门禁 | `lint_decisions`、`dotnet build -warnaserror`（4 组）、`SaveLoadTest`、`GameRootTest` 全绿 |
| **Phase 2** | `V-03` | iOS 反向导入与 QuickLook 防截胡（对应原文档 `T-05`） | 从微信、QQ、AirDrop、“文件”App 发送 `.sav`/`.rpgsave`/`.zip`，冷/热启动均落盘 Staging 并弹出导入向导；AirDrop 显示文档打开卡片而非纯文本预览；`/Documents/Inbox/` 无残留副本 |
| **Phase 2** | `V-04` | 跨端局域网 HTTP 扫码上传 | Android / iOS 打开扫码传档弹窗，PC 浏览器拖拽 `.sav`/`.zip` 上传成功后自动进入导入向导；错误 Token 返回 `403`；关闭弹窗或切后台后端口立即释放 |
| **Phase 3** | `V-05` | Android 透明中转与国产 ROM 实战（对应 `T-01`–`T-03`） | 微信/QQ（含小米双开）点击“用其他应用打开”与系统分享面板均正常落盘并拉起游戏；从最近任务切回不重复弹窗；Android 8.0 无透明方向闪退；Debug 包 `StrictMode.detectUnsafeIntentLaunch()` 零违规 |
| **Phase 3** | `V-06` | Android 去 SAF 厂商文件管理器路由（对应 `T-04`） | 小米/华为/荣耀/OPPO/一加/vivo/三星点击游戏内「导入存档」优先唤起厂商自带文件管理器；模拟无 `DocumentsUI` 异常时平滑引导至扫码上传或反向导入 |
| **全阶段** | `V-07` | 纵深安全攻防回归（对应 `T-07`） | 构造 `../evil.sav` 恶意文件名、指向自身 Provider 的 `content://` URI、超 `256 MiB` 文件及 Zip Slip / Zip Bomb 压缩包，全链路拦截并清理半成品，零越界写入 |
