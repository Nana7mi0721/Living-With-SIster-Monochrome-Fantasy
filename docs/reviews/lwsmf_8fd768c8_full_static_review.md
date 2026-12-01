# 《妹相随～黑白世界的缤纷冒险～》（LWSMF）`8fd768c8`（D-114）全量静态代码审查与根治方案报告

- **审查基线**：commit `8fd768c80f847d6b652d71d1b0e4ed37fe72a9f3`（`D-114`）
- **审查范围**：全仓静态扫雷，覆盖 `godot/core_cs/`（40 个文件，16,424 行）、`godot/presentation_gd/`（24 个文件，16,422 行）、`godot/presentation/` + `godot/platform/ios/`、`crates/` Rust 引擎与解析器、`tools/` + `converter/`（55 个 Python 文件 + Shell / PowerShell / Batch / Inno Setup 模板）及 `.github/workflows/`
- **本地门禁核验**：`bash -n tools/*.sh`（8/8 通过）、`python3 -m compileall`（通过）、`lint_decisions`（`DECISIONS_LINT_OK`）、`release_audit --repo-scan`（`REPO_PRIVACY_AUDIT_OK leaks=0`）、`test_mobile_tools.py`（43/43）、`test_release_tui.py`（13 通过 / 1 Windows 专属跳过）、`test_hd_tools.py`（10/10）、全仓 Python AST 安全扫描（`shell=True` / `extractall` / 裸 `except` 均 0 命中）
- **总评与分级统计**：**0 项 P0（阻断级）｜14 项 P1（高优先级）｜17 项 P2（中优先级）｜6 项优化建议**。所有历史架构红线（`D-01`..`D-114`、`MOB-01`..`04`）均完整保持，未发现回归。涉及真机/Godot 运行时/CI 编译的条目均已标注 `needs-runtime`。

---

## 一、历史红线完整性核验（D-01..D-114 / MOB-01..04）

| 红线项 | 关键文件与锚点 | 状态 | 说明 |
| --- | --- | --- | --- |
| 3D 模块与 .NET 裁剪禁令 | `tools/templates/custom_2d_mono.py`、`godot/Lwsmf.csproj` | 通过 | 未启用 `disable_3d=yes`/`physics_3d=no`/`navigation_3d=no`；无 `<TrimMode>partial</TrimMode>` 或 `<DirectPInvoke Include="__Internal" />` |
| 移动端触控与长按契约 | `InputRouter.gd`、`GameRoot.gd`、`ChoiceWindow.gd` | 通过 | 保留 12 帧 `POINTER_HOLD` + 18 ms 震动（`MOB-01`/`D-110`）、`emulate_mouse_from_touch=false`（`MOB-02`）、`ChoiceWindow center.y = 288.0`、战斗二段触控 + `3200`/`3202` 悬停微调（`D-105`/`D-108`）、仅 `ChoiceWindow` 反转滚轮且未反转存档页滑动（`D-109`） |
| 核心 VM / 存档 / Oracle 契约 | `EventVm`、`SaveCodec`、`SaveMigrator`、`SaveLoadTest.cs` | 通过 | `ResumeOnChildReturn` 默认 `false`（`D-103`）；`op150` `DelayReset` 语义完好（`D-102`/`D-104`）；`CE240` 排除 `ResumeOnLoad`（`D-62`）；`SaveCodec.Validate` 允许缺失 `WaitChild`（`SaveLoadTest.cs:588-598`）；`SaveMigrator` 仅归一化 `audio.Tempo == 0`（`D-82`） |
| 平台与基础设施契约 | `WindowIcons.cs`、`IosFilePickerBridge.cs`、`TerrainBridge.cs`、`AudioManager.gd`、`lwsmf.iss.tmpl` | 通过 | iOS AOT 零反射（`LwsmfJsonContext`）；Windows 发行商/版权均为 `Inusuku`（`D-92`）；`WindowIcons` 双路径（`D-97`/`D-101`）；`IosFilePickerBridge` 零分配 `_emptyResult`（`D-110`）；`TerrainBridge : Godot.Node`；`_can_use_low_processor_mode` 边界完好（`D-86`/`D-110`）；`AudioManager` 保留 `stream_paused`（`D-109`/`D-110`） |
| 契约保护提醒（防误改） | `GameSession.cs:1020-1025` vs `SaveLoadTest.cs:1585-1590` | 已过滤 | `SaveLoadTest.cs:1589` 明确断言 `ReseedRngOnLoad=false` 加载零 RNG 导入存档时必须保留当前 `EventState == 919191u`，因此**禁止**将 `1023-1024` 改为无条件重播种子，已降级为 P2 死代码清理（见 `P2-CS-01`） |

---

## 二、P0 阻断级缺陷（0 项）

本轮静态审查未检出 P0 阻断级缺陷。

---

## 三、P1 高优先级缺陷与根治方案（共 14 项）

### A. `godot/core_cs/`（2 项）

#### `P1-CS-01` `\cself_s[n]` 与 `\self_s[n]` 文本转义因扫描未放行 `'_'` 永不可达（`needs-runtime`）
- **位置**：`godot/core_cs/TextExpander.cs:59-67, 96-99`（`TryParseEscape`）
- **根因**：转义关键字扫描循环为 `while (j < text.Length && char.IsAsciiLetter(text[j]))`，遇到下划线 `'_'` 立即截断，导致 `j` 停在 `'_'` 而非 `'['`，后续 `switch` 中第 98–99 行的 `"cself_s"` 与 `"self_s"` 分支（对应 `docs/engine/TEXT_SPEC.md:286`）永远无法命中，凡含 `\cself_s[n]` / `\self_s[n]` 的文本均会按字面原样输出。
- **根治方案**：将扫描条件放宽为 `while (j < text.Length && (char.IsAsciiLetter(text[j]) || text[j] == '_'))`，确保仅在命中已知关键字且紧跟 `'['` 时解析成功；若无法匹配则按原逻辑回退，避免影响普通文本中的下划线。
- **冲突检查与验证**：补充单元测试覆盖 `\cself_s[n]` / `\self_s[n]`，并跑一轮 C# / Rust Oracle 回归确认 149,655 / 989,439 步零分叉（`needs-runtime`）。

#### `P1-CS-02` 静音零售 `.sav` 读档时残留此前 BGM/BGS 播放状态
- **位置**：`godot/core_cs/GameSession.cs:1220-1222`（`LoadRetailSave`）
- **根因**：`LoadRetailSave` 使用 `if (retailAudio.Count > 0) _view.RestoreAudio(retailAudio);` 守卫音频恢复，而 `LoadGameFrom`（`GameSession.cs:956`）是无条件调用。若玩家从标题界面或有音乐的场景读取一个“当前无 BGM/BGS”的零售 `.sav`，`retailAudio` 为空列表，旧音轨不会被停止。
- **根治方案**：移除 `if (retailAudio.Count > 0)` 外层判断，无条件调用 `_view.RestoreAudio(retailAudio)`，与 `LoadGameFrom:956` 保持语义一致。
- **冲突检查与验证**：不影响 `SaveMigrator` 仅归一化 `Tempo == 0`（`D-82`）与 `AudioManager` `stream_paused` 语义（`D-109`/`D-110`）；可在 `SaveLoadTest` 中补一条空音轨零售读档回归用例。

---

### B. `godot/presentation_gd/`（4 项）

#### `P1-GD-01` 对话框开启期间触发布局重排会重置 `_event_cursor = 0`，重复触发已通过的停顿/等待
- **位置**：`godot/presentation_gd/MessageWindow.gd:321-339, 365-369`（`set_position_mode`、`set_bottom_safe_inset`、`_layout`）
- **根因**：窗口可见时调用 `set_position_mode()` 或 `set_bottom_safe_inset()` 会重新执行 `_layout()`；`_layout()` 无条件将 `_event_cursor` 重置为 `0` 且未按当前已揭示字符数 `int(revealed)` 前进。在移动端安全区每 0.5 秒轮询变更或窗口缩放时，已播放过的 `\.`（1/4 秒停顿）、`\|`（1 秒停顿）、`\!`（按键等待）会被反复重触发，造成对话卡顿或假死。
- **根治方案**：在 `_layout()` 重建排版与事件表后，将 `_event_cursor` 推进到第一个 `event["index"] > int(revealed)` 的位置（同时保留未完成的等待态），确保重排仅影响视觉换行而不回放历史控制事件。
- **冲突检查与验证**：不触碰 `ChoiceWindow` 几何与移动端触控参数；建议在桌面缩窗与移动端安全区变动场景下验证（`needs-runtime`）。

#### `P1-GD-02` `_process` 忽略逐字 `instant` 标记且遇到 `_instant_index` 直接跳尾，破坏 `\<` 与后续停顿事件
- **位置**：`godot/presentation_gd/MessageWindow.gd:260-275, 393, 431-432`（`_process`）
- **根因**：分词器已为每个字符记录 `instant` 布尔字段以支持 `\>`（瞬显开）与 `\<`（瞬显关），但 `_process` 未按逐字 `instant` 步进，而是在抵达 `_instant_index` 时直接令 `revealed = _chars.size()`。这导致两类错误：① `\<` 无法关闭瞬显；② 瞬显区间之后的 `\.`/`\|`/`\!` 事件被整体跳过。
- **根治方案**：在 `_process` 的推进循环中按逐字 `_chars[idx]["instant"]` 推进：连续 `instant == true` 的字符在同一帧内推进，但每推进一步仍检查 `_event_cursor`；一旦遇到 `instant == false` 字符或触发 `\.`/`\|`/`\!` 等待事件即停下，移除粗暴的 `revealed = _chars.size()` 跳转。
- **冲突检查与验证**：兼容既有按确认键快进（fast-forward）逻辑；需在含 `\>`/`\<`/`\!` 组合的剧情文本中实测验证（`needs-runtime`）。

#### `P1-GD-03` `COLOR_CORRECT(0,0,0)` 在闪烁/闪光特效期间误隐藏图片，且读档后未解除隐藏态
- **位置**：`godot/presentation_gd/PictureStage.gd:1744-1759`（`restore_pictures`）、`godot/presentation_gd/PictureEffects.gd:106-111`（`apply_effect`）
- **根因**：
  1. `PictureEffects.gd:106-111` 在判断 `zero_tone_hidden` 时未检查 `effects.is_empty()`，当槽位存在 `BLINK`/`FLASH` 特效且色调恰好为 `(0,0,0)` 时被误隐藏。
  2. `PictureStage.gd:1744-1759` 的 `restore_pictures` 恢复 `effects_290["effects"]`（如 `BLINK`）时，未同步清除先前因零色调设置的 `hidden = true`，导致读档后原本应闪烁可见的图片永久不可见。
- **根治方案**：在 `PictureEffects.apply_effect` 中仅当色调全零且当前无活跃 `BLINK`/`FLASH` 特效时置位 `zero_tone_hidden`；在 `PictureStage.restore_pictures` 恢复 `effects_290` 后重算一次可见性/特效状态，若存在活跃可见特效则解除 `hidden`。
- **冲突检查与验证**：不改变正常 `COLOR_CORRECT(0,0,0)` 的隐藏行为；建议在战斗闪白/闪烁期间存读档验证（`needs-runtime`）。

#### `P1-GD-04` 启动阶段 `Integer` 缩放模式因窗口信号与尺寸应用顺序颠倒而回退 `FRACTIONAL + LINEAR`（`needs-runtime`）
- **位置**：`godot/presentation_gd/GameRoot.gd:370-379`（`_start_game`）、`godot/presentation_gd/DisplayAndHotkeyPrefs.gd:290-313`（`load_display_settings`）
- **根因**：`_start_game` 先调用 `_load_display_settings()`，后连接 `win.size_changed`；同时 `load_display_settings` 先调用 `apply_scaling_mode()`，后调用 `window_set_size()` / `window_set_mode()`。于是 `apply_scaling_mode()` 执行时拿到的是未放大前的默认窗口尺寸，判定不满足整数倍缩放而静默回退到 `FRACTIONAL + LINEAR`，且因 `size_changed` 尚未连接，后续窗口真正切到 2× 或全屏时也不会重新应用 `Integer` 模式。
- **根治方案**：在 `GameRoot._start_game` 中将 `win.size_changed` 的连接前移至 `_load_display_settings()` 之前；在 `DisplayAndHotkeyPrefs.load_display_settings` 中先执行 `window_set_mode` / `window_set_size`，再调用 `apply_scaling_mode()`（并在全屏切换后通过 `call_deferred` 复核一次缩放模式）。
- **冲突检查与验证**：仅影响桌面启动初始化顺序，不影响移动端视口；需在 Windows 2× 窗口与全屏下保存 `Integer` 设置后重启验证（`needs-runtime`）。

---

### C. `crates/` Rust 引擎与解析器（8 项）

#### `P1-RS-01` `SavePart2` 未实现 `0x8D`/`0x8E` 尾部结构，导致 Rust 侧与 DLsite 零售 `.sav` 失配
- **位置**：`crates/wolf-save/src/part2.rs:357-373, 624-644`、`crates/wolf-save/src/lib.rs:69, 245`（`SavePart2::parse`、`to_bytes`）
- **根因**：`HIGHEST_SUPPORTED_VERSION` 已声明为 `0x8E`（142），允许 `0x8D`/`0x8E` 存档通过版本校验，但 `SavePart2` 解析与序列化代码仅处理到 `>= 0x8A`，遗漏了 `0x8D`（272 字节）与 `0x8E`（276 字节）的新增尾部字段（C# 侧 `LegacySaveImporter.cs:412-417` 与 `LegacySaveExporter.cs:306-325` 已完整支持），导致 Rust 解析/回写 DLsite 版 `.sav` 时尾部错位或截断。
- **根治方案**：对照 `LegacySaveImporter.cs:412-417` 与 `LegacySaveExporter.cs:306-325`，在 `SavePart2::parse` 和 `SavePart2::to_bytes` 中补齐 `>= 0x8D`（272 B）与 `>= 0x8E`（+4 B 共 276 B）字段的读写，并补充 `0x8D`/`0x8E` 往返单测（`needs-runtime`）。

#### `P1-RS-02` `Map::parse` 维度乘法无检查溢出可绕过边界校验导致 OOM Panic，且零维分支图层长度失配
- **位置**：`crates/wolf-format/src/mps.rs:142-151`（`Map::parse`）
- **根因**：`width * height * 3 * 4` 使用普通乘法，恶意或损坏 `.mps` 文件传入超大 `width`/`height` 时 `u64` 溢出回绕，绕过 `needed > remaining` 校验并引发后续分配 OOM panic；此外当 `first_pixel != EMPTY_TILE` 且 `width == 0 || height == 0` 时，会构造出长度不一致的图层数组。
- **根治方案**：改用 `checked_mul` 链路计算 `total_cells` 与 `needed_bytes`（溢出即返回格式错误），并显式校验 `width == 0 || height == 0` 场景保证 3 层数组长度恒等。

#### `P1-RS-03` `VariableType::parse` 全字符串/空配置表下 `ensure_fits` 估算为 0，可触发 OOM Panic
- **位置**：`crates/wolf-save/src/vardb.rs:180-187`（`VariableType::parse`）
- **根因**：`ensure_fits` 按 `numeric * 4` 计算每行最小字节数；若某数据表仅含字符串列或配置为空，`numeric == 0`，则最小字节数为 `0`，畸形文件中的 `row_count = u32::MAX` 会直接传入 `Vec::with_capacity` 导致 OOM panic。
- **根治方案**：将每行最小字节下界修正为 `numeric * 4 + string_cols * 4`（至少为 1 字节或采用 `max(1, min_row_bytes)` 并限制 `row_count <= remaining`），同时使用 `try_reserve` 或分批增长避免单次巨额预分配。

#### `P1-RS-04` `DxArchive::read` 在边界校验前预分配 `dest_size` 且偏移加法未检溢出
- **位置**：`crates/wolf-format/src/dxarchive/mod.rs:401, 404, 421`（`DxArchive::read`）
- **根因**：直接执行 `Vec::with_capacity(dest_size)` / `vec![0u8; dest_size]` 而未先校验 `dest_size` 与输入剩余字节上限，且 `entry.data_offset + huff` 未做 `checked_add`，畸形归档可触发 OOM panic 或整数溢出。
- **根治方案**：对所有偏移计算使用 `checked_add` 与切片 `.get(..)` 边界检查；对未压缩条目要求 `dest_size <= remaining`，对压缩条目设置合理的上限校验并使用 `try_reserve_exact`（或按解码流增量分配）。

#### `P1-RS-05` `Reader::remaining` 存在减法下溢风险，数组读取存在 `n * 4` 溢出
- **位置**：`crates/wolf-format/src/bytes.rs:31-33, 47-49, 126, 138, 199`（`remaining`、`set_pos`、`u32_array`、`i32_array`、`t_str_array`）
- **根因**：`self.buf.len() - self.pos` 在 `set_pos` 越界后会直接下溢 panic；`u32_array`/`i32_array`/`t_str_array` 构造 `Error::eof` 或计算字节需求时使用未检查的 `n * 4`。
- **根治方案**：`remaining()` 改为 `self.buf.len().saturating_sub(self.pos)`，`set_pos` 校验 `pos <= self.buf.len()` 返回 `Result`；数组读取统一使用 `n.checked_mul(4)`。

#### `P1-RS-06` `GameDat::parse` 缺少 `u16_len` 与剩余字节的预校验
- **位置**：`crates/wolf-format/src/gamedat.rs:84-87`（`GameDat::parse`）
- **根因**：在校验 `u16_len <= r.remaining() / 2` 之前直接 `Vec::with_capacity(u16_len)`，畸形头部可诱发不必要的大额分配或 OOM。
- **根治方案**：在 `Vec::with_capacity(u16_len)` 前增加 `if u16_len > r.remaining() / 2 { return Err(...); }`。

#### `P1-RS-07` `crates/wolf-vm` 复合运算对 `i32::MIN` 触发算术 Panic，与 C# VM 行为分叉
- **位置**：`crates/wolf-vm/src/exec.rs:1824-1844`（`compound`）
- **根因**：`0x400`（除法）、`0x500`（取余）、`0x800`（`abs()`）在遇到 `i32::MIN / -1`、`i32::MIN % -1` 或 `i32::MIN.abs()` 时会直接 panic，而 C# 侧 `EventVm.Opcodes.Data.cs:163-169` 已做好溢出保护，双端语义不一致。
- **根治方案**：在 `compound` 中改为 `wrapping_div`、`wrapping_rem`、`saturating_abs`（并与 C# 侧逐分支核对 `i32::MIN` 边界值），补充单测（`needs-runtime`）。

#### `P1-RS-08` `WolfRng::range` 跨度超 `i32::MAX` 时发生 `wrapping_sub` 回绕，与 C# `WolfRng` 分叉
- **位置**：`crates/wolf-vm/src/rng.rs:264-271`（`WolfRng::range`）
- **根因**：使用 `max.wrapping_sub(min)` 计算区间跨度，当 `min < 0 < max` 且 `max - min > i32::MAX` 时结果回绕为负/错误值，而 C# 侧 `WolfRng.cs:119-123` 已提升到 `long`/`ulong` 计算。
- **根治方案**：将 `min`/`max` 提升为 `i64` 计算 `(max as i64 - min as i64) as u64 + 1`，取模后再加回 `min as i64` 并转回 `i32`，与 `WolfRng.cs:119-123` 严格对齐（`needs-runtime`）。

---

## 四、P2 中优先级缺陷与清理项（共 17 项）

| 编号 | 模块与位置 | 问题根因 | 无冲突根治方案 | 标签 |
| --- | --- | --- | --- | --- |
| `P2-CS-01` | `godot/core_cs/GameSession.cs:1020-1025`（`ApplyLoadedState`） | `WolfRng` 始终将 `0` 归一化为 `1`，`if (_vm.Vm.Rng.EventState == 0)` 为不可达死代码。**注意**：`SaveLoadTest.cs:1585-1590` 明确要求 `ReseedRngOnLoad=false` 加载零 RNG 导入存档时必须保留当前活种子 `919191u`，不可强行重播 | 删除死代码 `if (_vm.Vm.Rng.EventState == 0) _vm.Vm.Rng.ReseedEventFromClock();`，保留 `_vm.Vm.Rng.SetRawState(state.RngState);` 并补充契约注释 | 契约保护 |
| `P2-CS-02` | `godot/core_cs/MapTileData.cs:76, 130`（`Load`） | `JsonArtifactIo.OpenReadStream` 返回 `BrotliStream`，损坏的 `.br` 会抛出 `InvalidDataException`，穿透 `:130` 的 `catch` 过滤导致 `GameSession.EnterMap:1492` 崩溃 | 在 `:130` 的 `catch` 过滤中追加 `or InvalidDataException` | 容错 |
| `P2-CS-03` | `godot/core_cs/GameSession.cs:1174-1216`（`LoadRetailSave`） | 在检查 `CanEnterMap(1)` 之前就调用了 `_vm.StopAll()` / `ResetSessionState()`，失败时已破坏旧会话；且当 `!ReseedRngOnLoad \|\| ScriptedInput` 时未重置 `Vm.Rng`，泄漏旧会话随机状态 | 先校验 `CanEnterMap(1)` 再清场；在 `if (ReseedRngOnLoad && !ScriptedInput)` 之前先将 `Vm.Rng` 重置为确定性默认状态 | 事务一致性 |
| `P2-CS-04` | `godot/core_cs/Variables.cs:55-65`（`Restore`） | 直接 `AddRange` 缺少 `MaxSlots`（65536）上限截断与字符串 `?? ""` 空值清洗（与 `SelfVars.Restore:131-141` 不一致） | 参照 `SelfVars.Restore` 加上 `MaxSlots` 截断与字符串非空归一化 | 容错 |
| `P2-CS-05` | `godot/core_cs/LegacySaveImporter.cs:805-813`（`DecodePictureText`） | Shift-JIS 双字节判定仅检查 `bytes[i+1] != 0`，可能把 `0x01` 控制转义前缀吞为尾字节 | 将尾字节条件收紧为 `(b2 is >= 0x40 and <= 0x7E) \|\| (b2 is >= 0x80 and <= 0xFC)` | 编码准确 |
| `P2-PR-01` | `godot/presentation/VmController.cs:647-712, 972-1021`（`Picture`、`RebuildPictureQueueFromAuthoritativeState`） | 延迟执行的 `Erase`/`Draw` 会立刻改写 `_pictures`，且 `DelayReset` 不会回滚；队列溢出触发重建时可能丢槽，且跨槽 `Draw` 重建时会丢失非首槽 | 仅在指令实际提交或与权威状态对齐时更新 `_pictures`，在 `DelayReset` 路径保留权威快照，重建时完整展开跨槽区间 | 状态一致 |
| `P2-PR-02` | `godot/presentation/MediaPakReader.cs:185-195, 496, 592-598`（`GetEmptyWavOptions`、`Dispose`） | `Dispose(true)` 释放 `_emptyWavOptions` 时，另一线程可能已在 `_gate` 外将其传给 `AudioStreamWav.LoadFromBuffer` 引发竞态/对象已释放异常 | 在 `_gate` 保护下持有引用或在 `LoadFromBuffer` 调用处使用局部短生命周期只读配置/取消共享可变句柄释放竞态 | 线程安全 |
| `P2-IOS-01` | `godot/platform/ios/LwsmfIosFilePicker.mm:657-689`（`lwsmf_ios_poll_picker_result`） | 2-tick（60 Hz 下约 33 ms）脱离窗口防抖过短，在 iOS 远端 XPC 文档选择器回调较慢时可能误判取消 | 将防抖窗口改为基于 `CACurrentMediaTime()` 的 `0.4–0.5s` 计时判断 | `needs-runtime` |
| `P2-RS-01` | `crates/wolf-save/src/lib.rs:241, 1271-1276`（`SaveFile::parse`、`mem_string`） | 忽略存档头的 `is_utf8` 标志，导致 CP932/Shift-JIS 零售 `.sav` 字符串解码乱码 | 将 `is_utf8` 透传给 `mem_string`，`false` 时走 Shift-JIS/CP932 解码 | 编码准确 |
| `P2-RS-02` | `crates/wolf-format/src/dxarchive/lz.rs:138-141`（`lz::decode`） | 解码循环内缺少 `out.len().saturating_add(length) > dest_size` 检查，畸形流可超额写入 | 在循环写入前校验 `out.len().saturating_add(length) > dest_size`，超界立即报错返回 | 安全边界 |
| `P2-GD-01` | `godot/presentation_gd/GameRoot.gd:1278-1305` & `AssetDB.gd:493, 506-513` | `Save/` 缩略图写入保留原始大小写，但 `AssetDB.resolve` 使用 `_norm_key()` 小写化查找，在大小写敏感的 Android/Linux 文件系统下会找不到缩略图 | 统一在写入与查找路径规范化文件名大小写（或写入 `Save/` 时强制小写） | `needs-runtime` |
| `P2-GD-02` | `godot/presentation_gd/PictureTextLayout.gd:187-188`（`measure_text`） | 空行高度回退使用文末最终 `font_px`，而非该行起始字号 `line.get("start_font_px", font_px)` | 改为读取 `line.get("start_font_px", font_px)` | 排版还原 |
| `P2-GD-03` | `godot/presentation_gd/TextTokenizer.gd:127-139`（`tokenize`） | `\f+[n]` / `\f-[n]` 相对字号分支缺少 `name == "f"` 守卫，其他单字母转义后紧跟 `+`/`-` 时可能误入 | 显式加上 `name == "f"` 条件守卫 | 词法准确 |
| `P2-GD-04` | `godot/presentation_gd/PictureShapes.gd:78-82`（`sysgraphic_texture`） | 在将 `SQUARE`/`LINE`/`GRADX`/`GRADY` 折叠为实际缓存尺寸 `cache_w`/`cache_h` 之前就检查 `w * h > SYSGRAPHIC_MAX_PIXELS`，导致合法细长图形被误拒 | 先折叠得到 `cache_w`/`cache_h`，再对 `cache_w * cache_h` 执行上限检查 | 渲染还原 |
| `P2-GD-05` | `godot/presentation_gd/SetupWizard.gd:251, 270, 376, 380` | `_detail` 启用了 `bbcode_enabled = true`，但将原始文件路径/日志直接拼入 `[code]...[/code]` 未转义 `[` 为 `[lb]`，含 `[...]` 的目录名会破坏 BBCode 排版 | 写入 `[code]` 前对动态文本执行 `.replace("[", "[lb]")`（或独立抽一个 `_escape_bbcode()` 辅助函数） | UI 健壮性 |
| `P2-GD-06` | `godot/presentation_gd/PlayOverlays.gd:2484-2501` & `SaveTransferArchive.gd:770-809` | `_confirm_batch_import` 的 `hbox_bundle` 分支缺少 `_session_matches_save_dir` 守卫；`inspect_save_zip` 的 `hbox_localstorage.json` 分支未统计 `conflicts` | 为 `hbox_bundle` 补齐 `_session_matches_save_dir` 校验，并在 `inspect_save_zip` 中计入本地存储导入冲突数 | 存档导入安全 |
| `P2-GD-07` | `godot/presentation_gd/MapLayer.gd:120-125`（`is_blocked`） | 越界坐标返回 `false`（可通行），与同文件 `terrain_bits`（返回 `0b1111`）及 `is_solid_cell`（返回 `true`）语义矛盾 | 越界坐标统一返回 `true`（不可通行） | 碰撞一致 |

---

## 五、低优先级优化建议（共 6 项）

1. **数值解析区域无关化**：`TextExpander.cs:87, 172, 175`、`EventVm.Opcodes.Media.cs:40, 309, 310`、`HboxVariableMap.cs:216`、`SaveSlotStore.cs:222`、`RetailSaveTransfer.cs:396, 403`、`SaveFormatAdapters.cs:1782` 中的 `int.TryParse` 建议统一显式传入 `NumberStyles.Integer, CultureInfo.InvariantCulture`，防止非英语系统区域设置引发细微解析差异。
2. **`GameClock.FormatTime` 负数分钟格式**：`godot/core_cs/GameClock.cs:71-76` 中 `< 10` 会匹配负分钟（产生 `12:0-5`），建议收紧为 `>= 1 and < 10`（或对分钟取 `Math.Max(0, minutes)`）。
3. **Rust `SavePart2` 最小项字节下界收紧**：`crates/wolf-save/src/part2.rs:226, 362` 的 `ensure_fits` 项最小字节数可由 `2` 收紧为 `4`，进一步收窄畸形存档预分配放大系数。
4. **触屏关闭按钮文案适配**：`godot/presentation_gd/PlayOverlays.gd:464-472, 1582-1584` 的 `"关闭（Esc）"` 在纯触屏设备上可按触控模式隐藏 `（Esc）` 后缀。
5. **移动端提示偏好原子写入**：`godot/presentation_gd/PlayOverlays.gd:1335-1339`（`_save_mobile_hints`）建议改为先写 `.tmp` 再 `DirAccess.rename_absolute` 原子替换，防止异常退出时写坏配置文件。
6. **清理死分支**：`godot/presentation_gd/PictureStage.gd:625-633` 存在不可达的 `kind == 4` 死分支，可在顺手重构时移除。

---

## 六、工具链、安装器与 CI 审查结论

- **`tools/` 与 `converter/`（55 个 Python 文件 + 8 个 Shell 脚本 + Windows 辅助脚本）**：
  - 全量 Python AST 安全扫描（检查 `subprocess(..., shell=True)`、未校验路径的 `tarfile`/`zipfile.extractall`、裸 `except:`）**0 命中**。
  - `tools/installer/lwsmf.iss.tmpl` 保持 `PrivilegesRequired=lowest`、`AppPublisher=Inusuku`、`VersionInfoCopyright=Copyright (C) 2026 Inusuku. All rights reserved.`（`D-92`）、`media.pak`/`media_hd.pak` 禁用二次压缩且后者带 `skipifsourcedoesntexist`。
  - `tools/fix_integrity_level.ps1` 与 `converter/convert.bat` 退出码传递与 UTF-8 环境设置规范，未检出注入或路径穿越风险。
- **`.github/workflows/`（`ci.yml`、`custom-templates.yml`、`ios-unsigned.yml`）**：
  - 未发现 `pull_request_target` 提权、`permissions: write-all` 或不可信 `github.event.*` 直接拼接进 `run:` 的命令注入模式；`GITHUB_ENV` 仅写入受控本地工具路径变量。

---

## 七、推荐整改顺序与 `needs-runtime` 验收清单

### 建议分 3 批落地
1. **第一批（玩家可见体验高收益）**：修复 `P1-GD-01`、`P1-GD-02`、`P1-GD-03`、`P1-GD-04`（对话框重排/瞬显、闪烁读档隐藏、启动整数缩放）与 `P1-CS-01`、`P1-CS-02`（文本转义与静音零售读档音频）。
2. **第二批（Rust 引擎与双端对齐）**：修复 `P1-RS-01`..`P1-RS-08` 与 `P2-RS-01`、`P2-RS-02`（`0x8D`/`0x8E` 存档尾部、整数溢出/OOM 防护、`i32::MIN` 与 `WolfRng::range` 对齐 C#）。
3. **第三批（健壮性与细节收口）**：落地 `P2-CS-01`..`P2-CS-05`、`P2-PR-01`、`P2-PR-02`、`P2-IOS-01`、`P2-GD-01`..`P2-GD-07` 及 6 项优化建议。

### `needs-runtime` 本地 / CI 验收清单
- **C# 单元测试与 Oracle 回归**：运行 `dotnet test`（重点确认 `SaveLoadTest.cs:1589` 仍通过，以及新增的 `\cself_s`/`\self_s` 与静音零售 `.sav` 读档用例），并跑 149,655 / 989,439 步 C#–Rust Oracle 帧对齐回归（覆盖 `P1-CS-01`、`P1-RS-07`、`P1-RS-08`）。
- **Rust 测试套件**：运行 `cargo test --workspace`，覆盖 `0x8D`/`0x8E` 零售 `.sav` 解析与畸形 `.mps`/`vardb`/`dxarchive`/`gamedat` 边界用例（覆盖 `P1-RS-01`..`P1-RS-08`、`P2-RS-01`、`P2-RS-02`）。
- **桌面 Godot 运行时手测**：
  1. 在含 `\.`/`\|`/`\!`/`\>`/`\<` 的剧情对话框中拖动缩放窗口，验证无重复停顿且 `\<` 生效（`P1-GD-01`、`P1-GD-02`）。
  2. 在战斗闪烁/闪白特效期间存档并读档，验证立绘/特效槽不永久消失（`P1-GD-03`）。
  3. 设置 `Integer` 缩放 + 2× 窗口或全屏后重启游戏，验证未回退 `FRACTIONAL + LINEAR`（`P1-GD-04`）。
- **移动端真机手测**：
  1. Android（大小写敏感文件系统）验证 `Save/` 缩略图写入与读档界面显示一致（`P2-GD-01`）。
  2. iOS 真机慢速选择/取消文档导入，验证 `LwsmfIosFilePicker` 无误判取消（`P2-IOS-01`）。
