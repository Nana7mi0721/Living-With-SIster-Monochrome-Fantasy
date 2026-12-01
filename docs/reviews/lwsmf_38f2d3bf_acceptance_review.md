# 《妹相随～黑白世界的缤纷冒险～》（LWSMF）`38f2d3bf`（D-115）全量验收二审报告

- **验收基线**：`8fd768c8`（`D-114`）→ `38f2d3bfee1db66d0e7c9d3a8a6d1b5876d78ad9`（`D-115`，共修改 47 个文件，新增审查归档 `docs/reviews/lwsmf_8fd768c8_full_static_review.md`）
- **本地门禁核验**：
  - `bash -n tools/*.sh`：8 / 8 通过
  - `python3 -m compileall -q tools converter`：通过
  - `python3 tools/lint_decisions.py`：`DECISIONS_LINT_OK`
  - `python3 tools/release_audit.py --repo-scan`：`REPO_PRIVACY_AUDIT_OK leaks=0`
  - `python3 -m unittest discover -s tools -p "test_*.py"`：23 项运行，22 通过 / 1 Windows 专属跳过（`tools/` 零改动）
- **二审结论**：**验收通过（PASS）**。`lwsmf_8fd768c8_full_static_review.md` 全部 **14 项 P1、17 项 P2 与 6 项优化建议**均已按根治方案落位，并同步补齐 Rust / C# / GDScript 回归单测；全仓 **0 项 P0、0 项 P1、0 项 P2 新引入回归**，全部历史红线（`D-01`..`D-115`、`MOB-01`..`04`）完好无损。

---

## 一、历史红线复核（D-01..D-115 / MOB-01..04）

| 红线域 | 核查对象 | 状态 | 说明 |
| --- | --- | --- | --- |
| 构建与 .NET 裁剪禁令 | `tools/templates/custom_2d_mono.py`、`godot/Lwsmf.csproj` | 通过 | 零改动，红线保持 |
| 移动端触控与长按 | `InputRouter.gd`、`ChoiceWindow.gd`、`GameRoot.gd` | 通过 | `InputRouter.gd`/`ChoiceWindow.gd` 未触碰；`GameRoot.gd` 仅调整启动信号顺序与 `Save/` 缩略图小写规范化 |
| 核心 VM / 存档 / RNG 契约 | `GameSession.cs`、`SaveLoadTest.cs`、`SaveCodec.cs`、`SaveMigrator.cs` | 通过 | `GameSession.cs:1020-1024` 仅删除不可达死分支并保留注释，严格守住 `SaveLoadTest.cs:1585-1590` 零 RNG 导入档活种子契约 |
| 平台桥接与性能门禁 | `WindowIcons.cs`、`IosFilePickerBridge.cs`、`TerrainBridge.cs`、`AudioManager.gd`、`lwsmf.iss.tmpl` | 通过 | 均未破坏既定红线；`MediaPakReader.cs` 消除 `Dispose` 竞态且保留大块池与 `TrimBufferPool()` |

---

## 二、14 项 P1 整改逐项验收

| 编号 | 目标文件与关键实现 | 验收结果 | 复核要点与回归覆盖 |
| --- | --- | --- | --- |
| `P1-CS-01` | `godot/core_cs/TextExpander.cs:61` | **PASS** | 扫描条件放宽为 `char.IsAsciiLetter(text[j]) \|\| text[j] == '_'`，`\cself_s[n]`/`\self_s[n]` 可达；已补 `VmTest.TestTextExpanderUnderscoreEscapes`（`needs-runtime` Oracle 回归） |
| `P1-CS-02` | `godot/core_cs/GameSession.cs:1228` | **PASS** | `LoadRetailSave` 移除 `if (retailAudio.Count > 0)` 守卫，无条件调用 `_view.RestoreAudio(retailAudio)`；已补静音零售 `.sav` 读档测试 |
| `P1-GD-01` | `godot/presentation_gd/MessageWindow.gd:328, 339, 367, 394-400` | **PASS** | `_layout(preserve_progress: bool = false)` 在重排时按 `finished` 或 `int(revealed)` 推进 `_event_cursor`，与 `_dispatch_boundary_events` 批派发语义严格一致；已补 `DialogDrawTest.gd` 用例 |
| `P1-GD-02` | `godot/presentation_gd/MessageWindow.gd:261-273, 296, 299` | **PASS** | 移除 `_instant_index` 跳尾逻辑，改为逐字检查 `_chars[idx].get("instant", false)` 与 `speed <= 0.0` 步进，并在 `pause`/`wait` 触发及继续时清零 `_char_timer` |
| `P1-GD-03` | `godot/presentation_gd/PictureEffects.gd:83-125, 197-198` & `PictureStage.gd:1744-1758` | **PASS** | 抽取 `has_visible_tone_effect` 与 `sync_zero_tone_visibility` 统一管理零色调可见性，保护 `BLINK`/`FLASH` 并在 `restore_pictures` 恢复后同步重算；已补 `PictureStateTest.gd` 用例 |
| `P1-GD-04` | `godot/presentation_gd/GameRoot.gd:370-379` & `DisplayAndHotkeyPrefs.gd:232, 290-313` | **PASS** | `win.size_changed` 连接前移至 `_load_display_settings()` 之前；`load_display_settings` 先设窗口尺寸/全屏再调用 `apply_scaling_mode(host)` 并 `call_deferred` 复核（附 `is_instance_valid(host)` 保护，`needs-runtime` 桌面实测） |
| `P1-RS-01` | `crates/wolf-save/src/part2.rs:78-87, 389-407, 680-696` & `lib.rs:66, 532-533` | **PASS** | 补齐 `SavePart2Block8D`（272 B）与 `var123`（+4 B 共 276 B）解析与序列化，并补 `version_8d_and_8e_trailers_round_trip` 与全文件往返单测 |
| `P1-RS-02` | `crates/wolf-format/src/mps.rs:141-176` | **PASS** | `width * height * LAYER_COUNT * 4` 全链路改 `checked_mul` 拦截溢出，`width == 0 \|\| height == 0` 构造等长 3 层空数组；已补 2 项边界单测 |
| `P1-RS-03` | `crates/wolf-save/src/vardb.rs:184-209` | **PASS** | 按 `numeric * 4 + string_cols * 4`（`.max(1)`）校验 `ensure_fits` 并改 `try_reserve` 阻断 OOM；已补全字符串/空 schema 两项单测 |
| `P1-RS-04` | `crates/wolf-format/src/dxarchive/mod.rs:338-480, 776-777` | **PASS** | `data_offset.checked_add(huff)`、存储条目先 `self.body` 校验全切片边界再 `try_reserve_exact`、`slice` 改 `.get(start..end)`；已补 3 项畸形归档单测 |
| `P1-RS-05` | `crates/wolf-format/src/bytes.rs:30-66, 138-215` | **PASS** | `set_pos` clamp 至 `buf.len()` 并新增 `try_set_pos` 返回 `Result`，`remaining()` 改 `saturating_sub`，数组长度错报改 `n.saturating_mul(4)`；已补 2 项单测 |
| `P1-RS-06` | `crates/wolf-format/src/gamedat.rs:85-95` | **PASS** | `Vec::with_capacity(u16_len)` 前增加 `u16_len > r.remaining() / 2` 校验；已补单测 |
| `P1-RS-07` | `crates/wolf-vm/src/exec.rs:1828-1844` | **PASS** | `0x400`/`0x500`/`0x800` 改 `wrapping_div`/`wrapping_rem`/`saturating_abs`，与 C# `EventVm.Opcodes.Data.cs:163-169` 一致；已补 `i32::MIN` 边界单测 |
| `P1-RS-08` | `crates/wolf-vm/src/rng.rs:261-265` & `tests/rng_retail.rs:212-292` | **PASS** | `WolfRng::range` 提升至 `i64`/`u64` 计算完整跨度，与 C# `WolfRng.cs:119-123` 严格对齐，并同步更新 `rng_retail.rs` 与新增宽跨度单测 |

---

## 三、17 项 P2 与 6 项优化建议验收汇总

### 1. P2 项（17 / 17 全部 PASS）
- **C# 核心层（5/5）**：`P2-CS-01`（`GameSession.cs:1022` 清理死分支并守住 `SaveLoadTest.cs:1589`）、`P2-CS-02`（`MapTileData.cs:130` 捕获 `InvalidDataException`）、`P2-CS-03`（`GameSession.cs:1172, 1199` 前置 `CanEnterMap(1)` 与重置 `Vm.Rng` 默认态）、`P2-CS-04`（`Variables.cs:57-79` `MaxSlots` 截断与 `?? ""`）、`P2-CS-05`（`LegacySaveImporter.cs:809-817` 收紧 SJIS 尾字节范围）。
- **桥接与 iOS 原生层（3/3）**：`P2-PR-01`（`VmController.cs` 落地 `_delayedPictures`、`TickDelayedPictures`、`DelayReset`/零延迟 `Erase` 精准取消、跨槽展开、`StopAll`/`ResetSessionState` 同步清理与溢出重建）、`P2-PR-02`（`MediaPakReader.cs:586-591` 局部 `using var options` 消除 `Dispose` 竞态）、`P2-IOS-01`（`LwsmfIosFilePicker.mm:16, 675-686` `0.45s` `systemUptime` 单调防抖，`needs-runtime` iOS 真机）。
- **Rust 解析层（2/2）**：`P2-RS-01`（`dxarchive/mod.rs:30` 导出 `decode_cp932`，`wolf-save/src/lib.rs:238, 1269` 与 `vardb.rs:441` 透传 `is_utf8` 支持 CP932）、`P2-RS-02`（`dxarchive/lz.rs:65, 79, 151` 字面量、转义字面量与回溯拷贝三处均加 `dest_size` 上界保护）。
- **GDScript 表现层（7/7）**：`P2-GD-01`（`GameRoot.gd:1278-1320` 与 `AssetDB.gd:489-540` 小写写入、删旧清理与 `_find_save_dir_file_ci` 兜底，`needs-runtime` Android）、`P2-GD-02`（`PictureTextLayout.gd:188`）、`P2-GD-03`（`TextTokenizer.gd:127` `name == "f"` 守卫）、`P2-GD-04`（`PictureShapes.gd:78-84` 先折叠再检上限）、`P2-GD-05`（`SetupWizard.gd:260` `_escape_bbcode`）、`P2-GD-06`（`PlayOverlays.gd:2493` 目录守卫与 `SaveTransferArchive.gd:804-816` 冲突/重槽统计）、`P2-GD-07`（`MapLayer.gd:124` 越界返回 `true`）。

### 2. 优化建议（6 / 6 全部 PASS）
- 6 处 C# `int.TryParse` 均已统一 `NumberStyles.Integer, CultureInfo.InvariantCulture`；`GameClock.FormatTime` 已做 `Math.Max(0, clock.Minute)`；`crates/wolf-save/src/part2.rs:241, 377` 已收紧项最小字节为 `4`；`PlayOverlays.gd` 已适配触屏关闭文案去 `（Esc）` 并将 `_save_mobile_hints` 改为 `write_text_atomic`；`PictureStage.gd:632` 已清理不可达 `kind == 4` 死分支。

---

## 四、二审新增观察与后续建议

- **新发现缺陷**：**0 项 P0 / 0 项 P1 / 0 项 P2**。
- **1 项可选防御性微调（非阻断）**：`godot/presentation/VmController.cs` 新引入的 `_delayedPictures` 列表逻辑正确且已在 `StopAll()`/`ResetSessionState()` 完整清理；若未来希望防范极端异常脚本在单会话内无限堆积超长延迟图片指令，可顺手为 `_delayedPictures` 增加软上限告警或上限保护（如对齐 `MaxPictureQueueSize`），当前不影响发布。
- **运行时收尾提醒（`needs-runtime`）**：根据 `docs/godot/DECISIONS.md` `D-115` 记录，C# 4 组 `-warnaserror`、Rust `fmt`/`clippy`/单测、Oracle 989,439/149,655/2,461 步与 OpenGL3 性能门禁已在本地跑绿；发版前只需抽检两项真机体验——**桌面 `Integer` 2×/全屏重启恢复**（`P1-GD-04`）及 **Android 缩略图 / iOS 慢速文件选择器**（`P2-GD-01`、`P2-IOS-01`）。
