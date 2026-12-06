# 《妹相随～黑白世界的缤纷冒险～》(LWSMF) 新会话无缝交接文档

- **交接日期**：2026-12-03
- **当前代码基线**：`edb6e906804bc045bdae2a3306a939eef61bbdf3`（`Nana7mi0721/Living-With-SIster-Monochrome-Fantasy`）
- **技术栈**：Godot 4.7.2 (.NET / Mono) + `gl_compatibility` (GLES3)，目标平台 Windows (`net8.0`) / Android (`net9.0`, `minSdk=24`, `targetSdk=36`) / iOS (`net8.0` NativeAOT，无本地 macOS，走 GitHub Actions `macos-latest`)。

---

## 一、已完成基线状态（`edb6e906` 已通过静态验收）

1. **核心与三大跨端阶段（`D-116` / `D-117` / `D-118`）已落地并通过静态审查（0 P0 / 0 P1）**：
   - **`D-116`**：iOS NativeAOT `IosFilePickerBridge.cs` 改用 `NativeLibrary.GetMainProgramHandle()` + `SetDllImportResolver` + `TryGetExport` + `LastError`；`PlayOverlays.gd` 彻底禁止 iOS 回退桌面 `FileDialog`；`DECISIONS.md` 完成 10 项历史漂移对账。**真机实测确认：iOS 与 Windows 端唤起系统文件管理应用均已可用。**
   - **`D-117`**：统一跨端 Staging 沙盒队列 `ImportStagingQueue.cs`（含符号链接祖先规范化与 `/var/`↔`/private/var/`、`/data/data/`↔`/data/user/0/` 双向别名 + 4 字节 ZIP 魔数 256 MiB 统一策略）、iOS Open-In 反向导入与 `PrivacyInfo.xcprivacy` 幂等 `pbxproj` 注入、跨端局域网 HTTP 上传服务 `LanSaveUploadServer.cs`（含 15s 防 Slow-Loris 请求头超时与引号感知分号文件名解析）+ 纯 GDScript ISO/IEC 18004 `QrCodeGenerator.gd`。
   - **`D-118`**：Godot Android v2 Plugin (`godot/addons/lwsmf_android_importer/`)，纯 `java.io.File` 兼容 `minSdk=24`、`ShareTrampolineActivity` 具 `isActivityVisible` 防 Android 15/16 BAL 守卫、`package_android.sh` 双轨（默认 `use_gradle_build=false` 快轨 + `--gradle-build` 插件轨）。
2. **本地 5 项自动化门禁全绿**：`bash -n tools/*.sh`、`python3 -m compileall -q tools converter`、`lint_decisions.py`、`release_audit.py --repo-scan`、`unittest`（23 tests, 22 OK / 1 Win skip）。

---

## 二、绝对不可违背的历史红线（新会话所有改动必须 100% 遵守）

| 红线类别 | 关键文件 | 硬性约束 |
| :--- | :--- | :--- |
| **3D 编译开关** | `tools/templates/custom_2d_mono.py` | 严禁开启 `disable_3d=yes` / `physics_3d=no` / `navigation_3d=no` |
| **NativeAOT 禁止项** | `godot/Lwsmf.csproj` | 严禁添加 `<TrimMode>partial</TrimMode>` 或 `<DirectPInvoke Include="__Internal" />`（`D-111`） |
| **零反射 JSON** | `godot/Lwsmf.csproj`、`LwsmfJsonContext.cs` | 保持 `JsonSerializerIsReflectionEnabledByDefault=false` + `IsAotCompatible=true`（`D-88`），所有新增 JSON DTO 必须显式注册进 `LwsmfJsonContext` |
| **核心 Oracle 等价** | `godot/core_cs/` | 非必要不改动 VM / RNG / AutoEvents，保持与 Rust Oracle 149,655 / 989,439 / 2,461 步 100% 一致（`D-62`/`D-103`/`D-114`） |
| **移动端触控红线** | `project.godot`、`GameRoot.gd`、`InputRouter.gd` | 保持 `pointing/emulate_mouse_from_touch=false`（`MOB-02`）、12 帧 `POINTER_HOLD` + 18ms 震动（`MOB-01`/`D-110`）、`ChoiceWindow center.y=288.0`（`MOB-04`）、两段式战斗触控（`D-105`/`D-108`）、仅在 `ChoiceWindow` 反转滚动（`D-109`） |
| **双轨与隐私审计** | `export_presets.cfg`、`release_audit.py` | 保持 `entitlements/increased_memory_limit=false`（`D-109`）、默认 `gradle_build/use_gradle_build=false`、严禁打入 `addons/godot_ai`（`D-65`）及本机私有路径、Android Manifest 显式移除 `MANAGE_EXTERNAL_STORAGE` 与 `QUERY_ALL_PACKAGES` |

---

## 三、待推进工作流（两轨并行，新会话直接接续）

### 轨道 A：4 项纯游戏内 Bug（已完成代码审核，可直接进入修复）

1. **Bug 1 — PC 端自动存档栏（`save1自动存档`）SD 人物放大 ~2.0×–2.3× 溢出顶框**：
   - 候选链路：`AssetDB.hd_scale`（`AssetDB.gd:898-907` / `PictureStage.gd:644, 807, 849-850`）对特定贴图 2× 倍率失配，或 `PictureStage.gd:500-506, 1094-1103` / `RefreshSaveUiForSlot(1)` 同槽重绘继承了未缩放的 `scale=100`。
   - 动作：PC 端复现后跑 `PictureStage.dump_pictures()` 对比 `save1` 与 `save2` 的 `resolved_path | tex_size | hd_scale | split | base_size | scale(sx,sy)` 1 分钟锁因并定点修复。
2. **Bug 2 — 移动端导入/导出选槽列表无法滑动**：
   - 实锤根因：`MOB-02` 设置 `emulate_mouse_from_touch=false`，Godot `ScrollContainer` 不响应原生 `InputEventScreenDrag`，而 `PlayOverlays.gd:342-378` `_input()` 未转发触控拖拽。
   - 修复：在 `PlayOverlays.gd` 保存 `_transfer_slot_scroll`、`_transfer_export_slot_scroll`（及 `_backlog_scroll`/抽屉 `ScrollContainer`），在 `_input()` 的 `is_modal_open()` 分支内新增原生 `InputEventScreenTouch`/`InputEventScreenDrag` 滚动（12px 防抖阈值，拖拽态抬手消费事件防误点按钮），零违背 `MOB-02`。
3. **Bug 3 — 导入存档后游玩时间丢失变为 `0:00`**：
   - 实锤证据：`SaveSlotStore.cs:470` 由 `PlayFrames / 60` 算 `SysVar[29]`；实机截图 `save1` 仅 `00:00:22`、`save9` Day 101 仅 `00:05:09`，说明导入落盘瞬间 `PlayFrames` 即为 `0`。
   - 修复：扩展 `SaveFormatAdapters.cs:1063, 1864-1876` `ReadFramesOnSave` 兼容 `system._playtime`/根级 `playtime`，并在 `hbox_bundle`/`hbox_localstorage` 批量导入时解析 `global.rpgsave` 的 `playtime` 回补缺失 `PlayFrames`；若用户导入的是特定 WOLF `.sav` 也同步核查 `LegacySaveImporter.cs:353` `vars3_21[0]`。
4. **Bug 4 — 导入目标槽位上限从 99 限制为实际可显示的 32 槽**：
   - 点位：`PlayOverlays.gd` 13 处（`1755..3199`）、`SaveTransferArchive.gd:1484-1485`、`RetailSaveTransfer.cs` 槽位列表。
   - 修复：统一 `MAX_VISIBLE_SAVE_SLOTS := 32`，导入选槽改为 **4 页 × 8 槽（`01-08`..`25-32`）**；保留文件名解析支持 `1..99`（避免破坏 `GameRootTest.gd:1192-1213`，且允许将原版 33..99 号单档重映射到 1..32 空槽，批量包内 >32 槽位则跳过并提示）。
   - *(顺带可清理 `edb6e906` 遗留的 2 处微小 P2：`LanSaveUploadServer.cs:1194-1216` JS 前端预检放宽对无后缀 32–256 MiB ZIP 的硬禁用、补齐 `docs/reviews/README.md` 索引。)*

### 轨道 B：3 项系统 / 网络交互改造（结合用户刚完成的 Deep Research 结果统一设计落地）

1. **Android 端导入/导出重构**：
   - 现状：点击导入提示未找到文件管理器，点击导出仍直接走 SAF（`PlayOverlays.gd:2436` 未接入导出）。
   - 目标：导入/导出优先拉起**系统分享面板 / 系统选择器**（选择文件来源 / 分享或保存去向），若系统不支持则保底使用 SAF。
2. **Android 端局域网传档修复**：
   - 现状：启动服务报端口绑定/识别失败（`PlayOverlays.gd:2094` / `LanSaveUploadServer.cs:137-140, 978`），无二维码与链接输出。
   - 目标：结合 Deep Research 结果，根治 Android `TcpListener` 端口绑定与局域网 Wi-Fi IPv4 识别问题。
3. **iOS 端局域网传档修复**：
   - 现状：另一设备扫码无法加载传输网页（`tools/package_ios.sh` 尚未注入 `NSLocalNetworkUsageDescription`，且需核查被动监听触发本地网络弹窗机制与 `en0`/`bridge100` 网卡选择）。
   - 目标：结合 Deep Research 结果，补齐 iOS 本地网络权限声明、触发逻辑与网卡过滤，使另一设备扫码稳定打开上传页。

---

## 四、新会话开场直接复制粘贴模板

> 开新会话时，建议直接附上 **① 本交接文档** + **② 你刚完成的 Deep Research 调研报告** +（如有最新改动）**③ 当前代码仓 zip**，然后粘贴下面这段话即可无缝继续：

```text
接续 LWSMF（基线 edb6e906，详见附带的交接文档）的开发与修复任务：
1. 我已完成关于 Android 系统分享面板/选择器 + SAF 保底、Android 局域网传档端口与 IP 识别、以及 iOS 局域网传档本地网络访问的 Deep Research（见附件调研报告）。
2. 请你先通读这份 Deep Research 报告，结合交接文档里的历史红线（D-01..D-118 / MOB-01..04）与当前 edb6e906 代码结构：
   - 对轨道 B（Android 导入导出系统分享面板+SAF兜底、Android/iOS 局域网传档）给出零冲突、可直接落地的详细改造方案；
   - 与轨道 A（PC 自动存档 SD 大小异常、移动端选槽无法滑动、导入存档丢游玩时间、导入可选槽位限制为 32）合并成一份统一的无冲突整改执行清单（含精确文件/行号与回归测试验收标准）。
```
