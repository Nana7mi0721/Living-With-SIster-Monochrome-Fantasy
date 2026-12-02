# 《妹相随》Godot 重制版 `3ac33312` 构建报错与 4 项体验问题根因分析及无冲突修复方案

- **基线提交**：`3ac333121441b4c58413df36f465a0da3161c9cd`
- **日期**：2026-11-28
- **适用对象**：本地开发 Agent / 维护者
- **范围**：1 项 Android 自定义模板 CI 构建报错 + 4 项游戏内视觉/移动端交互优化；所有方案均已与历史决策（`docs/godot/DECISIONS.md` 中的 `D-01`–`D-104` 及 `MOB-01`–`MOB-04`）及 Oracle 确定性红线逐项核对，确保零冲突、零回退。

---

## 一、问题总览与修复速查表

| 编号 | 问题现象 | 优先级 | 核心根因 | 涉及文件与行号 | 关键防回归红线 |
| --- | --- | --- | --- | --- | --- |
| **ISSUE-1** | Android 自定义模板 CI 报错 `Failed to find package 'tools'`（exit code 1） | **P0（阻断构建）** | `android-actions/setup-android@v3` 默认无 `packages` 时自动执行已废弃的 `sdkmanager tools` | `.github/workflows/custom-templates.yml:149-158` | 不影响 Windows / iOS 模板 Job 与缓存 key |
| **ISSUE-2** | 同背景切换立绘（如早起下床）出现极短黑屏转场 | **P1（视觉突兀）** | `op160`（`SetTransition`, `TransitionPhase=0`）仅配置参数不播放转场，但 `GameRoot.gd` 误将其当作黑屏三角波 `0→1→0` 播放 | `godot/presentation_gd/GameRoot.gd:879-945`<br>`godot/core_cs/EventVm.cs:1141-1174`（只读对照，不改） | 不改 `EventVm.cs` 等待帧与 Oracle 行为；保留 `op161`/`op162` 冻结交叉淡化 |
| **ISSUE-3** | 晚上与妹妹交互时，“读书”图标遮挡妹妹立绘 | **P1（图层错乱）** | `PictureStage.gd` 将所有 `number >= 6000` 一刀切抬升至 `z_index = +3`（高于 `LAYER_SCREEN_TINT=12`），而立绘（`< 6000`）停留在 `z_index = 0` | `godot/presentation_gd/PictureStage.gd:30-31, 1580, 1631-1632`<br>`godot/tests_gd/LayerOrderTest.gd:96-112` | 保持 `D-78`（`10003` 教学 SD 在 `6000` 顶栏之上）与 `LayerOrderTest.gd` 全绿；排查 `D-102` `DelayReset` 残留 |
| **ISSUE-4** | 左上角妹妹数值/哥哥战斗属性面板在数值变动时闪烁 | **P1（伤眼/体验差）** | 1. `D-102` 副作用：`_begin_draw()` 在 `duration > 0` 时无条件把**已占用槽位**的 `show_from["opacity"]` 置 `0`，导致已显示 HUD 瞬间透明再淡入<br>2. 文本变化未命中 `redraws`，触发销毁重建与重排 | `godot/presentation_gd/PictureStage.gd:353-386, 1256-1273` | 保持 `D-102` 新图片淡入行为与 `PictureStateTest.gd`（236 项）全绿 |
| **ISSUE-5** | 移动端战斗点击角色时，显示技能与确认释放同帧触发 | **P1（移动端核心交互）** | 移动端单击同时更新 `hover_position` 并立即触发 `_click_latch = true` + `_touch_ok_ttl = 4` + `action_pressed`，原版依赖 Hover 与 Click 分离 | `godot/presentation_gd/InputRouter.gd:25, 603-618`<br>`godot/presentation_gd/GameRoot.gd`（战斗态门控） | 零改动 C# VM / `BattleWiring.cs` / `CE240`（`D-62`）；不影响桌面鼠标与 `D-87`/`D-89`/`D-99` |

---

## 二、逐项根因分析与无冲突修复方案

### ISSUE-1：Android 自定义模板 CI 构建报错（`Failed to find package 'tools'`）

#### 1. 现象与日志证据
- 在 GitHub Actions `Build Android arm64 2D/GLES3+Mono Template` Job 中（Windows 与 iOS Job 均已通过），`Setup Android SDK & NDK r28b` 步骤执行：
  ```text
  /usr/local/lib/android/sdk/cmdline-tools/16.0/bin/sdkmanager tools
  Warning: Failed to find package 'tools'
  Error: The process '/usr/local/lib/android/sdk/cmdline-tools/16.0/bin/sdkmanager' failed with exit code 1
  ```

#### 2. 源码定位与根因
- `.github/workflows/custom-templates.yml:149-158`：
  ```yaml
      - name: Setup Android SDK & NDK r28b
        uses: android-actions/setup-android@v3

      - name: Install Android NDK 28.1.13356709
        shell: bash
        run: |
          set -euo pipefail
          yes | sdkmanager --licenses >/dev/null || true
          sdkmanager "ndk;28.1.13356709" "platforms;android-35" "build-tools;35.0.0"
          echo "ANDROID_NDK_ROOT=$ANDROID_HOME/ndk/28.1.13356709" >> "$GITHUB_ENV"
  ```
- `android-actions/setup-android@v3` 未传入 `packages` 时，其内部会默认调用 `sdkmanager tools` 安装早已从 Google Android SDK 仓库下线的旧版 `tools` 包，在 `ubuntu-latest` 预装的 `cmdline-tools/16.0` 下直接返回非零退出码。

#### 3. 无冲突修改方案
- 移除 `uses: android-actions/setup-android@v3`，直接利用 `ubuntu-latest` 预装的 `$ANDROID_HOME`（或 `$ANDROID_SDK_ROOT`）下的 `cmdline-tools/*/bin/sdkmanager` 安装所需组件并写入环境变量：
  ```yaml
      - name: Setup Android SDK & NDK r28b (28.1.13356709)
        shell: bash
        run: |
          set -euo pipefail
          SDK_ROOT="${ANDROID_HOME:-${ANDROID_SDK_ROOT:-/usr/local/lib/android/sdk}}"
          SDKMANAGER="$(find "$SDK_ROOT/cmdline-tools" -maxdepth 3 -name sdkmanager -type f | sort -V | tail -n 1)"
          if [[ -z "$SDKMANAGER" ]]; then
            echo "ERROR: sdkmanager not found under $SDK_ROOT/cmdline-tools" >&2
            exit 1
          fi
          yes | "$SDKMANAGER" --sdk_root="$SDK_ROOT" --licenses >/dev/null || true
          "$SDKMANAGER" --sdk_root="$SDK_ROOT" \
            "ndk;28.1.13356709" \
            "platforms;android-35" \
            "build-tools;35.0.0"
          echo "ANDROID_HOME=$SDK_ROOT" >> "$GITHUB_ENV"
          echo "ANDROID_SDK_ROOT=$SDK_ROOT" >> "$GITHUB_ENV"
          echo "ANDROID_NDK_ROOT=$SDK_ROOT/ndk/28.1.13356709" >> "$GITHUB_ENV"
          echo "$(dirname "$SDKMANAGER")" >> "$GITHUB_PATH"
  ```

#### 4. 验收与回归检查
- YAML 语法校验通过；触发 `custom-templates.yml` 验证 Android arm64 Job 顺利通过 SDK/NDK 准备并完成 SCons 构建（`needs-runtime`）。
- 确认 Windows / iOS Job 配置与 `actions/cache@v5` 缓存键完全未受影响。

---

### ISSUE-2：同背景切换立绘时出现极短黑屏转场

#### 1. 现象描述
- 部分场景在保持同一背景的情况下切换画面元素（例如早上起床时，妹妹从床上状态切换为画面右侧立绘），会闪过一次时间很短的黑屏转场。

#### 2. 源码定位与根因
- 在 WOLF RPG 引擎语义中（`godot/core_cs/EventVm.cs:1141-1174`）：
  - `op160`（`SetTransition`，`TransitionPhase = 0`）：**仅配置**后续转场的类型（`_transitionKind`）与帧数（`_transitionFlags`），**不播放**任何视觉转场，也不阻塞。
  - `op161`（`PrepareTransition`，`TransitionPhase = 1`）：冻结当前画面快照。
  - `op162`（`ExecuteTransition`，`TransitionPhase = 2`）：执行交叉淡化/转场并阻塞 `Math.Max(1, _transitionFlags & 0xFF)` 帧。
- 但在 `godot/presentation_gd/GameRoot.gd:879-945` 中：
  - 当收到 `op160`（`phase_mode == 0`）时，代码落入 `else` 分支（第 `910-919` 行）：
    ```gdscript
    _transition_frames = maxi(1, flags & 0xFF)
    _transition_elapsed = 0
    ...
    else:
        ...
        _transition_mode = 0
        if _transition_rect != null:
            _transition_rect.visible = true
            _transition_rect.color.a = 0.0
    ```
  - 随后 `_tick_transition()`（第 `943-944` 行）按 `_transition_mode == 0` 执行黑屏三角波 `alpha = 1.0 - absf(2.0 * t - 1.0)`（`0 → 1 → 0`），硬生生在仅设置转场参数（未调用 `op161`/`op162`）的脚本节点上播了一段极短黑屏。

#### 3. 无冲突修改方案
- 修改 `godot/presentation_gd/GameRoot.gd:879-920`：在 `_on_transition(kind, flags)` 中显式将 `phase_mode == 0`（`op160`）设为**仅记录状态、不启动视觉遮罩/动画的 no-op**：
  ```gdscript
  func _on_transition(kind: int, flags: int) -> void:
      _mark_empirical_tap_dirty()
      _flush_pending_pictures()
      var phase_mode: int = vm.TransitionPhase if vm != null else 0
      if phase_mode == 0:
          # 160 SetTransition only configures subsequent 161/162 transitions; never dip to black here.
          status("transition config kind=%d flags=%d" % [kind, flags])
          return
      if phase_mode == 1:
          # 161 PrepareTransition: freeze current scene so 162 can crossfade without dipping to black.
          ...
  ```
- **严格保持不动的部分**：
  - 不修改 `godot/core_cs/EventVm.cs:1141-1174`（确保 `op162` 的 `WaitForFrames` 与 Oracle 帧级对齐完全一致）。
  - 保留 `phase_mode == 1` 的视口冻结截图与 `phase_mode == 2` 的交叉淡化（`_transition_mode = 1`）。仅当 `phase_mode == 2` 且未提前冻结（`_transition_freeze_active == false`）时，才使用 `_transition_rect` 从 `1.0 → 0.0` 淡出。

#### 4. 验收与回归检查
- 离线验证：运行 `GameRoot` 相关 headless 测试与 `SessionParityTest` 确认零回归。
- 实机验证（`needs-runtime`）：早上起床妹妹下床切右侧立绘时不再黑闪；真正的场景切换（如出门/进房、黑屏转场事件）仍正常平滑过渡。

---

### ISSUE-3：晚上与妹妹交互时，“读书”图标图层盖住妹妹立绘

#### 1. 现象描述
- 晚上在房间内与妹妹交互时，场景中的“读书”图标渲染在妹妹立绘之上，遮挡了妹妹身体的一部分。

#### 2. 源码定位与根因
- `godot/presentation_gd/PictureStage.gd:30-31, 1580, 1631-1632`：
  ```gdscript
  const SCREEN_TINT_UI_PICTURE_Z := 3
  const HUD_TOP_SLOT_MIN := 6000
  ...
  node.z_index = SCREEN_TINT_UI_PICTURE_Z if _is_screen_tint_ui(number) else 0
  ...
  static func _is_screen_tint_ui(number: int) -> bool:
      return number >= HUD_TOP_SLOT_MIN
  ```
- `LAYER_SCENE_PICTURE` 基础层级为 `10`，`LAYER_SCREEN_TINT`（夜间色调叠加层）为 `12`。当前实现为了防止顶部 HUD 和系统 UI 被夜晚色调压暗，将**所有 `number >= 6000` 的图片槽位**全部抬升到相对 `z_index = +3`（有效 `z = 13`）。
- 若妹妹立绘位于 `< 6000`（有效 `z = 10`），而房间交互图标（如“读书”）的槽位号 `>= 6000`（落在 `6300–9999` 等非顶栏/非系统 UI 区间），就会被一刀切抬升到 `z = 13`，从而无视原版正常槽位/遮挡关系，直接盖在立绘之上。
- **附加排查点**：同步检查 `D-102`（`op150 action == 3` 改为 `DelayReset` 而非 `Hide`）是否导致该“读书”图标在进入对话时未能按脚本预期清除。

#### 3. 无冲突修改方案
1. **先通过 F10 实机抓取准确槽位号（`needs-runtime`）**：
   - 在晚上与妹妹交互出现遮挡的瞬间按 `F10`（`D-91` 诊断快照）导出 `PictureDump`，确认：
     - 妹妹立绘的 slot 号；
     - “读书”图标的 slot 号与最近一次 `op150` 指令；
     - 左上角/顶部 HUD 栏、教学 SD、存档/系统菜单的精确 slot 范围。
2. **收窄 `_is_screen_tint_ui(number)` 为显式白名单区间**（`PictureStage.gd:1631-1632`）：
   - 将粗放的 `number >= 6000` 改为显式 UI 白名单（具体边界以 `F10` 快照核实为准）：
     - 顶部状态/HUD 栏：`6000..6299`（以实测顶栏最大槽位为准）
     - 教学 SD 角色浮层：`10000..10099`（覆盖 `10003`，严格满足 `D-78`）
     - 系统/存档/菜单 UI：`>= 12000`（覆盖 `12004/12005` 翻页箭头、`12100` 等）
   - 落在白名单之外的场景交互图标（如房间内“读书”图标）保持 `z_index = 0`，既自然接受夜晚色调，又严格按槽位号与立绘在 `LAYER_SCENE_PICTURE` 内正常前后排序。
3. **检查 `D-102` 残留可能性**：
   - 如果 `F10` 快照显示“读书”图标本应在交互前被隐藏，且其最后一次操作是 `op150 action == 3`（延迟归零）或 `op150` 擦除，则按原版脚本语义定位具体事件指令，**不得回滚 `D-102` 整体改动**。

#### 4. 验收与回归检查
- **必须保持 `godot/tests_gd/LayerOrderTest.gd:96-112` 全绿**：
  - `6000`（top bar）与 `10003`（tutorial SD）均具有 `SCREEN_TINT_UI_PICTURE_Z`（`+3`）；
  - `10003` 绘制顺序仍在 `6000` 之后（满足 `D-78`）；
  - `12100` 系统 UI 仍在 `LAYER_SCREEN_TINT` 之上。
- 在 `LayerOrderTest.gd` 中新增一条回归用例：验证非白名单房间图标槽位处于 `z_index == 0`，不会被错误抬升至 `SCREEN_TINT_UI_PICTURE_Z`。

---

### ISSUE-4：左上角数值面板在数值变动时闪烁

#### 1. 现象描述
- 看书提升哥哥全战斗数值、洗澡增加妹妹信赖/信誉等场景中，左上角展示妹妹状态与哥哥战斗属性的 HUD 牌子及数字在每次变动时都会闪一下，长时间游玩对眼睛不友好。

#### 2. 源码定位与根因
- **主因（`D-102` 带来的直接副作用）**：`godot/presentation_gd/PictureStage.gd:1256-1273` 的 `_begin_draw()`：
  ```gdscript
  var show_from: Dictionary = prev_cur.duplicate()
  if duration > 0:
      show_from["opacity"] = 0
  state["current"] = show_from
  if duration > 0 and _pose_differs(show_from, state["target"]):
      state["transition"] = {
          "from": show_from.duplicate(),
          "to": state["target"].duplicate(),
          "duration": duration,
          "age": 0,
      }
  ```
  当左上角 HUD 面板或数值文字已经可见（`prev` 非空且 `prev_cur["opacity"] == 255`），脚本再次对该槽位执行带 `duration > 0` 的 `op150` 重绘时，第 `1260-1261` 行无条件将 `show_from["opacity"]` 强制清零为 `0`，导致已显示的面板/数字瞬间变透明再淡入，肉眼表现为明显的“闪屏/闪烁”。
- **次因（文本变动触发节点销毁重建）**：`godot/presentation_gd/PictureStage.gd:355-386`：
  ```gdscript
  var redraws := not prev_cmd.is_empty() \
      and int(prev_cmd.get("kind", -1)) == kind \
      and str(prev_cmd.get("file", "")) == file \
      and str(prev_cmd.get("text", "")) == text
  ```
  当数值文字发生变化（`prev_cmd["text"] != text`）时，`redraws` 为 `false`，会执行 `_free_picture(number)` 销毁旧节点、`_build_picture()` 新建节点并调用 `_sort_band_by_number(band)`。即便不淡出到 0，高频数值刷新也会带来不必要的节点抖动与布局重算。

#### 3. 无冲突修改方案
1. **修复 `_begin_draw()` 的透明归零条件（`PictureStage.gd:1259-1262`）**：
   - 仅在槽位**原先不存在**或**原本处于不可见/全透明状态**时，才从 `opacity = 0` 开始淡入；若槽位已经可见（`prev` 非空且 `not prev.get("hidden", false)` 且 `int(prev_cur.get("opacity", 0)) > 0`），则保留 `prev_cur["opacity"]` 作为起始透明度：
     ```gdscript
     var show_from: Dictionary = prev_cur.duplicate()
     var was_visible := not prev.is_empty() \
         and not bool(prev.get("hidden", false)) \
         and int(prev_cur.get("opacity", 0)) > 0
     if duration > 0 and not was_visible:
         show_from["opacity"] = 0
     state["current"] = show_from
     ```
   - 这样既完全保留了 `D-102` 针对**新出现图片**的平滑淡入效果，又彻底消除了**已显示 HUD 面板/数字重绘时先黑/透明再淡入**的闪烁。
2. **为文本图片（`kind == 2`）增加原地复用更新路径（`PictureStage.gd:355-386`）**：
   - 当 `prev_cmd["kind"] == 2 && kind == 2`、字体/尺寸参数未变、仅 `text` 内容变化且现有节点有效时，优先原地更新文本控件内容与 `base_size`，跳过 `_free_picture()` + `add_child()` + `_sort_band_by_number()`，同时沿用上述 `was_visible` 逻辑保持平滑过渡。
   - 若字体样式、描边、颜色控制符或窗口框参数有变，仍回退到完整的 `_build_picture()` 路径，保证渲染正确性。

#### 4. 验收与回归检查
- 离线验证：运行 `godot/tests_gd/PictureStateTest.gd`（全部 236 项检查必须全绿），并新增 2 条用例：
  1. 空槽位 `draw_picture(..., duration=10)` 仍从 `opacity = 0` 淡入；
  2. 已可见槽位（`opacity = 255`）再次 `draw_picture(..., duration=10)` 首帧 `opacity` 保持 `255` 不归零。
- 实机验证（`needs-runtime`）：看书提升全属性、洗澡提升信赖/信誉时，左上角面板与数值平稳刷新无闪烁。

---

### ISSUE-5：移动端战斗操作不便（点击角色时技能显示与释放同帧触发）

#### 1. 现象与期望交互
- **当前问题**：战斗画面中，移动端点击角色想查看技能时，显示技能与点击确认往往在同一次点击中同时触发，导致误放技能。
- **期望交互（仅限移动端触控模式）**：
  1. 点击某角色：仅显示该角色的技能按钮（同时哥哥和加奈的第一个技能的伤害增益/减益槽立即开始运作）；
  2. 再次点击具体的技能按钮：释放对应技能；
  3. 点击另一个角色：无缝切换为显示另一角色的技能按钮（同一时间只显示一个角色的技能按钮），不误触发释放。

#### 2. 源码定位与根因
- 原版战斗脚本（`Map1005 Ev8` + `CE240` 技能槽）基于桌面鼠标交互模型：
  - **悬停（Hover）**：脚本读取鼠标坐标（`hover_position`）落入某角色卡片区域后，展开该角色的技能按钮，并驱动哥哥/加奈 1 技能的增益/减益槽运作；移动到另一角色区域时自动切换显示。
  - **点击（Click）**：脚本检测到左键/确认脉冲（`_click_latch` / `_touch_ok_ttl` / `action_pressed`）且坐标位于技能按钮区域内时，立即释放该技能。
- 在 `godot/presentation_gd/InputRouter.gd:603-618` 中，移动端单指轻触释放时，会在**同一帧**同时更新 `hover_position = clamped` 并发出 `_click_latch = true` + `_touch_ok_ttl = TOUCH_PULSE_TTL_FRAMES`（4 帧）+ `action_pressed.emit()`。结果导致第 1 帧刚悬停展开角色技能，紧接着第 2–4 帧的点击脉冲就被刚展开的技能按钮吃掉，直接误释放。

#### 3. 无冲突修改方案（纯表现层输入门控，零改动 C# VM 与战斗脚本）
- **生效条件（严格限定移动端战斗态）**：
  - 仅在 `router.touch_mode == true`（触控模式）
  - 且处于战斗界面（`vm.GetVar(340) == 1`，与 `BattleWiring.cs` 一致）
  - 且当前未打开对话窗与选项窗（`not message.is_open() and not choice.is_open()`）时启用。
- **两段式触控判定逻辑**（在 `GameRoot.gd` 注册战斗触控判定回调，或在 `InputRouter.gd` 消费单指轻触分支 `603-618` 前调用该回调）：
  1. 维护轻量级前端状态 `_battle_focused_char_id`（或通过当前 `PictureStage` 实时查询已显示的技能按钮热区矩形列表）；
  2. 当玩家在移动端战斗界面轻触坐标 `clamped` 时：
     - **情况 A（命中“当前已可见的技能按钮”热区）**：说明玩家正在点击已展开的具体技能按钮 → 正常放行（更新 `hover_position = clamped`，触发 `_click_latch = true`、`_touch_ok_ttl = TOUCH_PULSE_TTL_FRAMES`、`action_pressed.emit()`），立刻释放技能。
     - **情况 B（命中某角色卡片/立绘，或未命中任何已展开的技能按钮）**：**仅更新 `hover_position = clamped`**（`mouse_seen = true`, `last_input_source = "touch"`），**不触发** `_click_latch`、`_touch_ok_ttl` 和 `action_pressed`。
       - 原版 `Map1005 Ev8` 与 `CE240` 在下一帧读取新的 `hover_position` 后，会自动展开该角色的技能按钮并启动哥哥/加奈 1 技能的增益/减益槽；
       - 如果玩家随后点击另一角色，同样落入情况 B，仅移动 `hover_position`，原版脚本会自动收起前一个角色的技能并展开新角色的技能（天然保证“同时只显示一个角色的技能按钮”）。
  3. **退出/中断清理**：当 `vm.GetVar(340) != 1`、打开消息/选项窗、或切回桌面鼠标时，该门控自动失效，无残留状态。
- **热区来源建议**：
  - 优先复用 `PictureStage` 已有的可见图片槽位几何查询（通过 `F10` 在战斗界面确认角色卡片与技能按钮对应的 Picture 槽位号区间，利用 `PictureStage.picture_state` 的精确屏幕矩形做命中检测），避免写死可能因分辨率/缩放漂移的像素坐标。
  - 注意检查技能按钮与角色卡片在坐标上是否有重叠：因为判定优先检查“是否命中**当前已可见**的技能按钮”，所以首次点击角色时技能按钮尚未可见 → 必走情况 B（仅 Hover 展开）；展开后再次点击技能按钮位置 → 技能按钮已可见 → 走情况 A（确认释放）；点击另一角色 → 该处无已可见技能按钮 → 走情况 B（切换角色）。逻辑完全闭环。

#### 4. 验收与回归检查
- **严格零冲突**：
  - 不修改 `BattleWiring.cs`、`EventVm.cs`、`AutoEvents.cs` 及任何 `CE240` 调度逻辑，完全遵守 `D-62`（不碰战斗 PRNG/Oracle）。
  - 桌面端鼠标悬停与点击行为 100% 保持原样。
  - 对话框、选项窗、存档菜单、房间探索等非战斗界面完全不受影响，不破坏 `D-87`/`D-89`/`D-99` 的移动端触控与空白双击取消逻辑。
- 实机验证（`needs-runtime`）：
  1. 移动端进战斗，点哥哥 → 仅展开哥哥技能，1 技能增益/减益条开始走动，不误放；
  2. 再点哥哥的技能 1/2/3 → 正常释放；
  3. 展开哥哥技能后直接点加奈 → 切换为仅显示加奈技能且加奈 1 技能条开始走动，不误放；
  4. 战斗中出现对话/胜利结算弹窗时，单击推进对话正常。

---

## 三、历史决策与红线防冲突矩阵

| 历史决策 ID | 约束内容 | 本次 5 项修复的合规确认 |
| --- | --- | --- |
| **`D-33`** | `StartNewGameNow()` 禁止清空 `AutoEvents` 的 `_latched`/`_running` | 未触碰新游戏/会话重置流程 |
| **`D-62`** | `CE240`（战斗槽）禁止加入 `AutoEvents.ResumeOnLoad`（防战斗 RNG/Oracle 偏移） | ISSUE-5 为纯 GDScript 输入层两段式门控，零改动 C# `AutoEvents` 与 `CE240` |
| **`D-70`** | 相邻 `101→102` 保持对话框与选项框同屏 | 未触碰 `MessageWindow` / `ChoiceWindow` |
| **`D-72`** | `PictureStage.picture_state` 字段 2/3 返回像素尺寸（`scale==0` 返回原始尺寸） | ISSUE-4 文本原地更新需同步维护 `_base_sizes[number]`，保证 `picture_state` 返回值一致 |
| **`D-78`** | `PictureStage._is_screen_tint_ui` 必须保持教学 SD `10003` 在顶栏 `6000` 之上；实时战斗保持手动控制 | ISSUE-3 白名单显式包含 `6000..6299` 与 `10000..10099`；`LayerOrderTest.gd` 强制守护 |
| **`D-82`** | `AutoEvents.Sync` 在 `LoopVisualPainters == false` 下禁止加 `!alive` 守卫 | 未触碰 `AutoEvents.Sync` |
| **`D-87` / `D-89` / `D-99`** | 移动端双击空白取消不得吞掉未知菜单首次点击；`TOUCH_PULSE_TTL_FRAMES = 4`；6 状态 `TouchSession` | ISSUE-5 仅在 `GetVar(340) == 1 && !message && !choice` 的战斗态生效，不改变全局 `TouchSession` 或菜单点击行为 |
| **`D-102` / `D-103` / `D-104`** | `op150` 过程时间与延迟参数、`action == 3` 为 `DelayReset` | ISSUE-4 保留新图片从 `opacity=0` 淡入，仅修复已可见槽位重绘归零闪烁；ISSUE-3 排查残留时不回滚 `D-102` |
| **`MOB-04`** | 标准 `ChoiceWindow` 保持 `center.y = 288.0` | 未触碰选项框定位 |

---

## 四、推荐实施顺序与整体验收清单

1. **优先止血 CI（ISSUE-1）**：修改 `.github/workflows/custom-templates.yml` 并触发验证，确保 Android 自定义模板构建恢复绿灯。
2. **快速落地纯逻辑修复（ISSUE-2 + ISSUE-4）**：
   - 修改 `GameRoot.gd` `_on_transition`（`phase_mode == 0` no-op）；
   - 修改 `PictureStage.gd` `_begin_draw` 的 `was_visible` 判定及 `kind == 2` 文本原地更新；
   - 运行 `PictureStateTest.gd`、C# 单元测试及 `SessionParityTest` 确认全绿。
3. **基于 F10 快照精准落地图层与战斗热区（ISSUE-3 + ISSUE-5）**：
   - 实机分别在“晚上与妹妹交互（含读书图标）”和“进入战斗画面”按 `F10` 导出 `PictureDump`；
   - 按实测槽位号配置 `PictureStage._is_screen_tint_ui` 白名单并跑通 `LayerOrderTest.gd`；
   - 按实测战斗技能按钮槽位号实现移动端两段式点击门控并实机验证（`needs-runtime`）。
