# 《妹相随～黑白世界的缤纷冒险～》(LWSMF) 整改验收审查报告（`08ebcba0` vs 预期 `105e261d`）

- **审查日期**：2026-12-03
- **比对基线**：`4faf3892` → 本次上传压缩包实际提交 `08ebcba0655d768ec93920e0bcae609a6cd16641`（注：附件标题标注为 `105e261d`，但解压目录实际为 `08ebcba0`）
- **总体验收结论**：**条件性不通过（BLOCKED — 存在 1 项 P0 交付范围/版本缺失 + 1 项 P1 逻辑遗漏 + 3 项 P2 优化项）**
  - **轨道 A（`D-119`，4 项游戏内 Bug）**：整体实现质量高、根因准确、测试覆盖充分，仅存在 **1 项 P1**（`ImportHboxBundleToSaveDir` 漏过滤 `>32` 槽位）与 2 项轻微 P2。
  - **轨道 B（T1 Android 局域网 / T2 Android 分享导出与导入降级 / T3 iOS 局域网）**：**本次上传的 `08ebcba0` 压缩包中为 0% 落地**，全部 3 项 P0 系统/网络改造均未包含在内，疑似上传了仅含轨道 A（`D-119`）的中间提交包，或轨道 B 提交 `105e261d` 尚未导出/推送。

---

## 一、本地自动化门禁实测结果（`08ebcba0`）

| 门禁项 | 命令 | 结果 | 备注 |
| :--- | :--- | :---: | :--- |
| Shell 语法检查 | `bash -n tools/*.sh` | **PASS** | 0 错误 |
| Python 字节码编译 | `python3 -m compileall -q tools converter` | **PASS** | 0 错误 |
| 决策台账校验 | `python3 tools/lint_decisions.py` | **PASS** | `DECISIONS_LINT_OK`（已含 `D-119`） |
| 隐私与违禁路径审计 | `python3 tools/release_audit.py --repo-scan` | **PASS** | `REPO_PRIVACY_AUDIT_OK leaks=0` |
| Python 工具单元测试 | `python3 -m unittest discover -s tools -p "test_*.py"` | **PASS** | 23 tests：22 OK / 1 Win skip |
| .NET / Godot / Android Gradle 运行态测试 | `dotnet build/test`、`tools/godot_check.sh`、`./gradlew test` | `needs-runtime` | 当前审查沙盒无 `dotnet`/`godot`/`gradle` 运行时 |

---

## 二、问题分级清单（P0 / P1 / P2）

### P0（阻断验收，必须立即处理）

#### P0-1：上传代码包为 `08ebcba0`（非 `105e261d`），轨道 B（T1 / T2 / T3）完全缺失

- **实证核对**：
  1. 解压后的目录名为 `Living-With-SIster-Monochrome-Fantasy-08ebcba0655d768ec93920e0bcae609a6cd16641`，全仓相对 `4faf3892` 仅变更了 12 个文件（均为轨道 A `D-119` 及文档索引）。
  2. **T1（Android 局域网）未改动**：`godot/presentation/LanSaveUploadServer.cs:1000` 仍直接调用 `props.GatewayAddresses`（Android 11+ 必抛 `PlatformNotSupportedException` 穿透误报为端口绑定失败）；未新增 `AndroidLanIpResolver.kt`；未做 `18080..18120` 双栈绑定与 `EACCES (13)` 精确诊断。
  3. **T2（Android 导入/导出重构）未改动**：`godot/addons/lwsmf_android_importer/` 零变更；`AntiSafImportDispatcher.kt:44, 53` 仍保留硬编码厂商包名直拉与 `pm.resolveActivity()` 预检；未新增 `LwsmfSaveFileProvider.kt` 与导出双轨（Sharesheet + SAF/MediaStore）；`PlayOverlays.gd:2436` 导出分支仍未接入插件。
  4. **T3（iOS 局域网）未改动**：`tools/package_ios.sh` 仍无 `NSLocalNetworkUsageDescription`；`LwsmfIosFilePicker.mm` 与 `IosFilePickerBridge.cs` 未新增 TN3179 Connected UDP 触发及 `nw_path_monitor` 网卡分级；`LanSaveUploadServer.cs` 未剔除 `awdl`/`llw`/`pdp_ip` 且无微信 UA 遮罩。
- **整改动作**：确认本地 `105e261d` 是否已推送/导出正确压缩包；若尚未实施轨道 B，按 `lwsmf_unified_remediation_plan_4faf3892.md` §二 落地 T1–T3 后重新打包送审。

---

### P1（必须修复后再收口轨道 A）

#### P1-1：`RetailSaveTransfer.ImportHboxBundleToSaveDir` 漏掉 `> 32` 槽位过滤，仍会写入不可见黑洞槽位

- **精确位置**：`godot/core_cs/RetailSaveTransfer.cs:809-844`（及 `857-861`）
- **问题分析**：
  - `SaveTransferArchive.gd:808-817`（ZIP 预览）与 `PlayOverlays.gd:3075`（`multi_batch` 预览）已跳过 `slot > 32` 的槽位，并在 UI 提示“已跳过超出 32 槽显示上限的存档”。
  - 但 `RetailSaveTransfer.cs:809` 的 `foreach (int slot in sortedSlots)` **没有检查 `slot < 1 || slot > MaxVisibleSaveSlots`**！若玩家导入包含 `"RPG File35"` 的 `hbox_localstorage.json`，实际执行 `ImportHboxBundleToSaveDir` 仍会：
    1. 将 `save_35.json` 写入磁盘（游戏中不可见）；
    2. 在 `859-860` 行调用 `SyncSystemMarkers(finalSystemState, state, 35)`，把 `System.json` 最后存档槽位标记污染为不可见的 35 号槽。
- **修复建议**：
  1. 在 `RetailSaveTransfer.cs:809` 循环首部增加 `if (slot < 1 || slot > MaxVisibleSaveSlots) continue;`（可同步记录跳过槽位号到 `LastImportNotice`）。
  2. 在 `godot/tests/SaveImportTest.cs` 的 `TryPlaytimeAndSlotLimitTests` 中给 `hbox_localstorage.json` 补充 `"RPG File35"` 条目，断言导入后 `save_35.json` **不存在**且不破坏有效槽位 `save_02.json` 写入。

---

### P2（体验与收口优化项）

#### P2-1：多跳过槽位时状态栏仅展示第一条跳过提示

- **精确位置**：`godot/presentation_gd/PlayOverlays.gd:3319-3325`
- **问题分析**：`for bi in batch_issues: if bi.begins_with("已跳过超出"): skip_note = "；" + bi; break` 遇到第一条即 `break`，当批量 ZIP 同时包含 `save_35.json` 与 `save_50.json` 时，最终状态栏仅提示 `save_35`。
- **修复建议**：收集所有以 `"已跳过超出"` 开头的提示合并展示（如 `"；".join(skip_notes)` 或汇总跳过总数）。

#### P2-2：移动端弹窗触控拖拽取消点击的按钮视觉态需真机复核（`needs-runtime`）

- **精确位置**：`godot/presentation_gd/PlayOverlays.gd:380-424`
- **问题分析**：`_handle_modal_touch_scroll` 严格守住了 `MOB-02`（`emulate_mouse_from_touch=false`），并在拖拽抬手时消费事件防止误触 `Button.pressed`。但在真机上需验证：若手指按下落在按钮区域再拖出 12 px 触发滚动，抬手事件被消费后按钮是否残留按压态高亮；若出现残留，可在进入 `_touch_scroll_dragging = true` 瞬间对当前焦点控件调用 `release_focus()` 或遍历重置视觉态。

#### P2-3：文档索引中轨道 B 调研状态文案滞后

- **精确位置**：`docs/reviews/README.md:11`、`docs/README.md:101`
- **问题分析**：两处仍写“第二部分待调研：系统/网络专题待外部 Deep Research 调研”，后续随轨道 B（`D-120`）落地时一并更新为已完成状态并登记 `lwsmf_unified_remediation_plan_4faf3892.md`。

---

## 三、轨道 A（`D-119`）逐项代码精审结论

| 整改项 | 涉及文件与行号 | 静态审查结论 | 核心核验细节 |
| :--- | :--- | :---: | :--- |
| **Bug 1（PC 自动存档 SD 人物溢出）** | `godot/presentation_gd/PictureStage.gd:305, 326, 679-735, 858-874`<br>`godot/tests_gd/PictureStateTest.gd:1112-1182` | **PASS** | 精准命中 `CE 94` 同槽切图根因（前序 `84×76` 角色图测宽算出 `scale=(136,151)` 后直接切 `200×200` `DLC_data/save_SD_*`）；`_normalize_save_sd_swap_args` 覆盖 `draw_picture` 与 `track_picture` 双路径，保留负号镜像、`UNCHANGED`/0 哨兵、`hd_scale` 逻辑尺寸对齐、空槽直绘、`save_SD -> save_SD` 自重绘与 `200×200` 同尺寸保护，`D-86`/`D-105` 零回归。 |
| **Bug 2（移动端选槽列表无法滑动）** | `godot/presentation_gd/PlayOverlays.gd:38-41, 113-167, 357-430, 1309, 1648, 1890, 1943, 2043, 2108, 2122, 2130`<br>`godot/tests_gd/ImportPipelineSecurityTest.gd:734-790` | **PASS**（附 P2-2 `needs-runtime`） | `godot/project.godot:45` 保持 `emulate_mouse_from_touch=false`（`MOB-02` 完好）；统一接管 6 个弹窗可见 `ScrollContainer`，`12.0 px` 防抖阈值 + 单指锁定 + 拖拽抬手消费防误点 + 全生命周期 `_reset_touch_scroll()`，测试覆盖拖拽位移、抬手消费与轻点选槽。 |
| **Bug 3（导入存档丢游玩时间）** | `godot/core_cs/SaveFormatAdapters.cs:1163-1260, 1923-2004`<br>`godot/core_cs/RetailSaveTransfer.cs:603-606, 759-764, 832-837, 1181-1230`<br>`godot/presentation_gd/SaveTransferArchive.gd:1405-1428, 1476-1479, 1573-1621`<br>`godot/tests/SaveImportTest.cs:2129-2285` | **PASS** | `ReadFramesOnSave` 实现 `_framesOnSave > 0` → `system._playtime` → 根级 `playtime` 三级回退（兼容数值秒与 `"HH:MM:SS"` 及防溢出钳制）；`ParseGlobalPlaytimeSeconds` 兼容 LZString/明文 JSON 及 JsonEx `@a` 包装；单档 ZIP、批量 ZIP、`hbox_localstorage` 与多文件批导均已打通 `global.rpgsave` 回补，且不改动 `LegacySaveImporter` 与 Rust Oracle 契约。 |
| **Bug 4（导入可选槽位限制为 32）** | `godot/core_cs/RetailSaveTransfer.cs`（多处）<br>`godot/presentation_gd/PlayOverlays.gd`（13 处 + `_resolve_suggested_import_slot`）<br>`godot/presentation_gd/SaveTransferArchive.gd`（多处）<br>`godot/tests/SaveImportTest.cs` & `ImportPipelineSecurityTest.gd` | **有条件 PASS（需修 P1-1）** | 统一 `32` 槽上限、4 页 × 8 槽分页、`1..99` 文件名解析保留（不破坏 `GameRootTest.gd:1192-1213`）、`>32` 单档自动建议空槽重映射、ZIP/多文件批导跳过 `>32` 槽位均正确实现；仅 `ImportHboxBundleToSaveDir` 漏过滤 `slot > 32`（见 P1-1）。 |

---

## 四、历史红线零回归核查（`08ebcba0`）

| 红线项 | 核查结果 |
| :--- | :---: |
| `tools/templates/custom_2d_mono.py` 未开启 `disable_3d` / `physics_3d=no` / `navigation_3d=no` | **通过（未修改）** |
| `godot/Lwsmf.csproj` 无 `<TrimMode>partial</TrimMode>` / `<DirectPInvoke Include="__Internal" />`（`D-111`） | **通过（未修改）** |
| `LwsmfJsonContext` 零反射 JSON（`D-88`） | **通过（未引入反射序列化）** |
| `godot/core_cs/` VM / RNG / AutoEvents Oracle 等价（`D-62`/`D-103`/`D-114`） | **通过（仅改导入适配器与槽位上限）** |
| `project.godot` `emulate_mouse_from_touch=false` 与 `MOB-01..04` / `D-105..110` 触控红线 | **通过（未触碰 `project.godot`/`InputRouter`/`GameRoot`）** |
| `export_presets.cfg` 默认 `use_gradle_build=false`、`increased_memory_limit=false`、无 `addons/godot_ai` 与敏感权限 | **通过（`release_audit.py --repo-scan` 0 泄漏）** |

---

## 五、下一步行动建议

1. **优先核查提交包版本（解除 P0-1）**：确认你本地的 `105e261d` 是否包含轨道 B（T1/T2/T3）改动；如果刚才误传了上一个提交 `08ebcba0` 的压缩包，请直接重新上传 `105e261d` 压缩包，我立即对轨道 B 做同等级逐行验收。
2. **顺手修复轨道 A 唯一 P1（P1-1）**：在 `RetailSaveTransfer.cs:809` 补上 `if (slot < 1 || slot > MaxVisibleSaveSlots) continue;` 并补 1 条 `"RPG File35"` 回归断言，连同 P2-1/P2-3 一并收口。
