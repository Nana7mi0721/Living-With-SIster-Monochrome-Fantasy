# LWSMF（基线 `d7158c40`）随机数与随机事件整改方案报告（面向本地开发 Agent）

- **基线提交**：`d7158c40`（`D-113`）
- **实证依据**：`GamePro.exe`（WOLF Pro 3.738）反汇编 + 零售 `programs.json` 全量 1,101 条随机指令与 15 处 `SysVar[82]` 扫描 + `d7158c40` 源码核查
- **目标口径（用户确认）**：
  1. 随机事件的**门槛、触发条件与产生结果**与原版 100% 一致；
  2. **蒙特卡洛概率分布**与原版一致；
  3. 实机游玩时**保留 SL（存读档）刷新出不同随机结果**（不再解析或强行复现原版 `.sav` 二进制 RNG 冻结序列）。
- **红线守卫**：严禁破坏 `headless` / `ScriptedInput` / `WOLF_LIVE_RNG=0` 确定性测试、38 项无头门禁、`SaveLoadTest`、149,655 / 989,439 步 Rust Oracle 对拍、`CE240` 不进 `ResumeOnLoad` 及 iOS AOT 零反射。静态不可覆盖项均标注 `needs-runtime`。

---

## 一、现状与偏差总览

| 目标维度 | `d7158c40` 现状 | 结论 |
| --- | --- | --- |
| **门槛 / 触发条件与结果** | 直接解释执行零售 `programs.json`；`op121` 双闭区间公式 `lo + draw % (\|b-a\| + 1)` 与 `GamePro.exe` (`0x004af7c0`) 逐指令等价；114/115 条随机事件可达（`#78` 为原版数据本身不含文本） | **已满足，保持不变** |
| **蒙特卡洛概率分布** | `WolfRng` Park-Miller (`16807 % 0x7FFFFFFF`, 拒绝 `> 2_000_000_000`) 与原版 `0x00435810` 100% 一致；唯一联合分布差异为 `CE74@111` 批量 `op121`（`bits & 0x10000`）循环外只抽 1 次 | **需修 `[RNG-P2-1]`** |
| **SL 刷出不同随机结果** | 仅 15 处带 `SysVar[82]` 秒数洗牌的事件跨秒 SL 会变；其余 140+ 处事件（`CE301` 日中池、`CE277`/`CE279`、战斗 `CE242`/`CE243`、锻练 `CE252`、打工 `CE312`、早朝 `CE317` 等）读档倒回旧 `RngEventState`，且导入原版 `.sav`/HBOX 档因 `RngEventState=0` 读档覆写时钟种子并锁死为固定种子 `1` | **需修 `[RNG-P1-1]`** |

---

## 二、整改项明细（按优先级）

### [RNG-P1-1] 实机读档自动重播高精度时钟种子（全事件可 SL + 根治导入档锁死 `seed=1`）

- **涉及文件与符号**：
  - `godot/core_cs/WolfRng.cs:55-70`（`SetEventSeed`、`RestoreState`、`NormaliseEventSeed`）
  - `godot/core_cs/GameSession.cs:100, 998-1050, 1133-1200`（`ReseedRngOnLoad`、`ApplyLoadedState`、`RestoreAfterFailedLoad`、`LoadRetailSave`）
  - `godot/presentation/GameSessionController.cs`（暴露 `ReseedRngOnLoad` 属性或 `SetReseedRngOnLoad(bool)`）
  - `godot/presentation_gd/GameRoot.gd:419, 1981-1988`（`_seed_live_rng_if_windowed` 与窗口模式初始化）
- **根因**：
  1. `GameSession.ApplyLoadedState:1013` 无条件调用 `_vm.Vm.Rng.RestoreState(state.RngState, state.RngEventState, state.RngEventSeed, state.RngDraws)`，使所有非 `SysVar[82]` 事件原地 SL 反复产生相同随机结果。
  2. 导入原版 `.sav` 与 HBOX `.rpgsave` 生成的 `SaveState` 中 `RngEventState == 0 && RngEventSeed == 0`，读档后把启动时播好的时钟种子清零，下次 `NextEventDraw()` 触发 `0 -> EventReseed (1)`，永久退化为固定种子 `1`。
  3. `GameRoot.gd` 仅在启动、回标题与故障恢复时调用 `_seed_live_rng_if_windowed()`，未覆盖 `F7` 快读、标题读档、`CE131` 局内读档与原版 `.sav` 读档。
- **无冲突实施步骤**：
  1. **`godot/core_cs/WolfRng.cs`**：
     - 在 `RestoreState(uint state, uint eventState, uint eventSeed, ulong draws)`（`:62-68`）补上零值防御归一化：`_eventState = NormaliseEventSeed(eventState);`（避免 `0` 状态导致首抽退化）。
     - 新增辅助方法 `public void ReseedEventFromClock()`：
       ```csharp
       public void ReseedEventFromClock()
       {
           long mixed = Stopwatch.GetTimestamp() ^ (Environment.TickCount64 << 17) ^ ((long)_draws * 0x9E3779B9L);
           uint seed = unchecked((uint)(mixed ^ (mixed >> 32)));
           SetEventSeed(seed);
       }
       ```
       （利用高分辨率 `Stopwatch.GetTimestamp()` 混入 `TickCount64` 与 `_draws`，确保同一毫秒内连续快速 F7 SL 也能获得不同种子，且不依赖外部反射或额外状态）。
  2. **`godot/core_cs/GameSession.cs`**：
     - 新增属性 `public bool ReseedRngOnLoad { get; set; }`（**默认 `false`**，确保全部既有单测、无头门禁与 Rust Oracle 默认行为零变化）。
     - 为 `ApplyLoadedState(SaveState state, SaveAuditReport? audit = null, bool isRollback = false)` 增加 `isRollback` 参数（`RestoreAfterFailedLoad:1048` 传 `isRollback: true`）。
     - 在 `:1013` 处分流：
       - 若 `!isRollback && ReseedRngOnLoad && !ScriptedInput`：先恢复 `_state = state.RngState`，再调用 `_vm.Vm.Rng.ReseedEventFromClock()`（跳过倒回旧 `RngEventState`）。
       - 否则若 `!isRollback && !ScriptedInput && state.RngEventState == 0 && state.RngEventSeed == 0`：保留当前实机已播好的 RNG（若未初始化则 `ReseedEventFromClock()`），防止导入档退化为固定种子 `1`。
       - 其余情况（回滚、`ScriptedInput == true` 或 `ReseedRngOnLoad == false` 的确定性模式）：保持原逻辑 `_vm.Vm.Rng.RestoreState(state.RngState, state.RngEventState, state.RngEventSeed, state.RngDraws)`。
     - 核查 `LoadRetailSave(...)`（若未走 `ApplyLoadedState`）：同样在 `ReseedRngOnLoad && !ScriptedInput` 时调用 `_vm.Vm.Rng.ReseedEventFromClock()`。
  3. **`godot/presentation/GameSessionController.cs` & `godot/presentation_gd/GameRoot.gd`**：
     - `GameSessionController` 暴露 `public void SetReseedRngOnLoad(bool enabled)`（同步写入 `_session.ReseedRngOnLoad`，并缓存至字段以便 `Rebuild()` 后自动恢复）。
     - `GameRoot.gd` 在 `_is_live_rng_enabled()`（`DisplayServer.get_name() != "headless" and OS.get_environment("WOLF_LIVE_RNG") != "0"`）为真时，于初始化及 `_reset_session_for_rebuild()` 统一调用 `session.SetReseedRngOnLoad(true)`；`headless` 或 `WOLF_LIVE_RNG=0` 下保持 `false`。
- **边界核对**：
  - 覆盖全部读档入口（标题读档、`F7` 快读、`CE131` 局内读档、导入 `.sav`/HBOX 读档），无需在每个 UI 按钮重复埋点。
  - `RestoreAfterFailedLoad` 失败回滚传 `isRollback: true`，完整还原失败前快照状态。
  - `SysVar[82]` 每帧同步逻辑（`GameRoot.gd:685, 1991-2001`）保持不变，15 处原版防 SL 洗牌循环继续正常生效。

---

### [RNG-P2-1] 修复 `op121` 批量范围随机（`bits & 0x10000`）每格独立掷骰语义

- **涉及文件与符号**：`godot/core_cs/EventVm.Opcodes.Data.cs:204-219`（`EventVm.ExecuteSetVariable`）
- **根因**：`GamePro.exe`（`0x004af1b0..0x004afd6b`）的批量范围循环包住了 `0x004af7c4 call 0x435810`，因此 `CE74(X[移]レベルアップ処理)@111`（`params=[1600033, 0, 9, 90368, 9]`）对 10 个成长槽位加 `0..9` 随机数时每槽独立掷骰；重制版将 `Rng.Range(a, b)` 置于 `for` 循环外，导致 10 槽完全正相关共用同一随机数。
- **无冲突实施步骤**：
  1. 在 `EventVm.Opcodes.Data.cs:204-219` 修改为：
     - 当 `bin != 6` 时，保持循环外单次计算 `int fixedResult = BinaryOp(bin, a, b);`（零额外开销）。
     - 当 `bin == 6` 时，在 `for (int offset = 0; offset <= lastOffset; offset++)` 循环体内每轮计算 `int result = Rng.Range(a, b);`。
  2. **Oracle 回归核验（`needs-runtime`）**：修改后必须复跑 149,655 / 989,439 步 Rust Oracle 对拍；若历史 Oracle 录制路线意外触及 `CE74@111` 导致分叉，同步对齐 `crates/wolf-vm/src/exec.rs` 中 `op121` 批量随机逻辑或按 `ResumeOnChildReturn` 实机/脚本口径隔离后再验证全绿。

---

## 三、回归单测与验收门禁清单

### 3.1 新增单元测试
1. **`godot/tests/SaveLoadTest.cs`**：
   - `ReseedRngOnLoad == false`（默认）：读档精确还原 `RngEventState`/`RngEventSeed`/`RngDraws`（防回归）。
   - `ReseedRngOnLoad == true && !ScriptedInput`：连续两次 `LoadGameFrom` 同一槽位，断言 `RngEventState` 发生变化且不为 `0`；导入 `.sav`（`RngEventState == 0`）读档后同样不再退化为固定 `seed=1`。
   - 读档失败回滚路径（`RestoreAfterFailedLoad`）：保持原 RNG 状态不变。
2. **`godot/tests/VmTest.cs`**：
   - 新增 `op121` 带 `0x10000` 批量范围（`lastOffset = 9`）+ `bin == 6`（`[0, 9]`）单测：断言 `Rng.Draws` 增加 `10` 次且 10 个目标槽位不全相同。
3. **`godot/tests_gd/GameRootTest.gd`**：
   - 验证无头模式下 `ReseedRngOnLoad` 保持 `false`（不污染确定性门禁），窗口化/实机条件下 `SetReseedRngOnLoad(true)` 生效且 `Rebuild()` 后保持。

### 3.2 文档与门禁要求（`needs-runtime`）
1. 在 `docs/godot/DECISIONS.md` 追加 `D-114` 记录上述实机读档重播 RNG 与批量 `op121` 逐格掷骰契约，并跑通 `python3 tools/lint_decisions.py`。
2. 构建与测试：`dotnet build godot/Lwsmf.csproj -c Debug/Release/ExportRelease -warnaserror` + Android `net9.0` `-warnaserror`、`bash tools/godot_check.sh`（38 项无头门禁 + OpenGL3 回归）、149,655 / 989,439 步 Rust Oracle 对拍。
3. **实机抽测（`needs-runtime`）**：
   - 在任意非 `SysVar[82]` 随机事件前（如 `CE301` 日中事件前或战斗指令前）按 `F6` 快存，连续按 `F7` 快读 SL 5–10 次，确认随机结果随每次 SL 正常变化。
   - 导入原版 `.sav` 与 HBOX `.rpgsave` 后重复读档触发随机事件，确认不再锁死同一固定序列。