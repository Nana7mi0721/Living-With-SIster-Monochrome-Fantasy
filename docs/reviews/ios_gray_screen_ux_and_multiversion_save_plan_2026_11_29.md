# 《妹相随》Godot 重制版 iOS 灰屏调查、视觉/触控优化与多版本存档兼容规划报告

- **基线提交**：`a724ec00b1e25678a9e4e0d4771cfde5b483e6fb`
- **日期**：2026-11-29
- **涵盖范围**：
  1. iOS 真机一打开即永久灰屏的根因定位与修复方案
  2. 文字描边过细与垂直位置偏下（对照 6 张原版 vs 重构版截图）
  3. 移动端（Android 实测）战斗点击角色仍误触发技能 + 哥哥/加奈 1 技能条未运行
  4. 移动端长按视为连点/快进的场景扩展（事件/对话过渡与战斗进程）
  5. 多版本存档兼容（Steam / DLsite 日文 WOLF / HBOX 安卓 RPG Maker MV）调研方案
  6. 导入/导出弹窗全新两按钮向导交互设计
- **防回归基线**：全部方案均已核对 `D-01`–`D-106`、`MOB-01`–`MOB-04`、iOS AOT 零反射与 Rust Oracle 100% 逐帧一致红线。

---

## 一、iOS 打开即永久灰屏：根因定位与修复方案（P0 阻断）

### 1.1 现象定性
- 实机照片显示 16:9 居中 Godot 默认清屏灰（`Color(0.3, 0.3, 0.3, 1)`，暗处拍摄发白）+ 左右对称黑边，且**一打开就一直是灰屏**，连黑底 `BootSplashOverlay`（`GameRoot._ready()` 第 205 行创建）都从未出现。
- 这表明 iOS LaunchScreen 与 Godot 引擎视口已启动，但 **`GameRoot.tscn` 挂载的主脚本 `GameRoot.gd` 在编译或加载阶段失败**，导致 `_ready()` 从未执行。

### 1.2 实锤缺陷定位（均位于 `9b8c25e4`/`a724ec00` 新改动链路）

| 编号 | 精确位置（`file:line`） | 缺陷说明 | 修复方案 |
| :---: | :--- | :--- | :--- |
| **IOS-1** | `godot/presentation_gd/PlayOverlays.gd:26, 31-34` | 第 `:26` 行已 `preload` 了 `_SaveTransferArchive`，但 `:31-34` 漏写下划线，直接引用全局 `class_name` `SaveTransferArchive.SAVE_ARCHIVE_*`。在 CI 干净环境（`package_ios.sh:240` `--import --quit \|\| true`）+ `script_export_mode=2` 二进制导出下，`global_script_class_cache.cfg` 未就绪会直接导致 `PlayOverlays.gd` 编译失败，连带炸毁 `GameRoot.gd:14` | `:31-34` 全部改为 `_SaveTransferArchive.*`（或直接写字面量常量） |
| **IOS-2** | `godot/presentation_gd/DisplayAndHotkeyPrefs.gd:259, 278, 335, 348, 356, 378` | `GameRoot.gd:14-15` 同时 `preload` 了 `PlayOverlays.gd` 和 `DisplayAndHotkeyPrefs.gd`，而后者函数形参强类型引用了全局类名 `overlays: PlayOverlays` 与 `assets: AssetDB`，在 `script_export_mode=2` 二进制加载顺序下易触发解析/加载失败 | 将形参类型放宽为 `overlays: Control`、`assets: Object`，解除全局 `class_name` 耦合 |
| **IOS-3** | `godot/presentation_gd/GameRoot.gd:17-29`<br>`godot/presentation_gd/PictureStage.gd:49-50, 873, 1480-1482` | `GameRoot.gd` 用外部 `preload` 脚本的 typed Array/Dictionary 常量重导出强类型 `const`（如 `const SCALE_MODES: Array[String] = _DisplayAndHotkeyPrefs.SCALE_MODES`）；`PictureStage.gd:50` 对外部内部类做 `const PictureTextLabel := _PictureTextLayout.PictureTextLabel` 别名。Godot 4 `script_export_mode=2` 下易触发常量求值/类型校验失败 | `GameRoot.gd` 改为字面量常量或运行时引用 `_DisplayAndHotkeyPrefs.*`；`PictureStage.gd` 直接使用 `_PictureTextLayout.PictureTextLabel` 与 `_PictureTextLayout.GAUGE_GLYPHS` |
| **IOS-4** | `godot/presentation_gd/DisplayAndHotkeyPrefs.gd.uid`<br>`godot/presentation_gd/SaveTransferArchive.gd.uid` | 两份手写 `.uid` 均为 19 位超长串（`uid://cdisplayprefs0lwsmf` / `uid://csavetransfer0lwsmf`），超出 Godot 64-bit `ResourceUID` 上限（正常 12–13 位），解析返回 `INVALID_ID` | 删除两份手写 `.uid`，由 Godot `--import` 重新生成标准合法 `.uid` |
| **IOS-5** | `tools/package_ios.sh:240`<br>`godot/presentation_gd/GameRoot.gd:1268-1274` | ① `package_ios.sh:240` 用 `--import --quit \|\| true` 吞掉导入异常且未先 `dotnet build`；② `GameRoot.gd:1268` 的 `FOCUS_IN` 分支漏了 `_app_paused = false`，iOS 焦点恢复时若未伴随 `RESUMED` 会导致主循环冻结 | ① 导出前先构建 C#，检查导出日志无 `SCRIPT ERROR` / `Parse Error`；② `FOCUS_IN` 分支同步复位 `_app_paused = false` 并在暂停恢复时调 `audio.resume_from_background()` |

### 1.3 验证方法（`needs-runtime`）
- 修复后先在本地用 `--export-release`（同样走 `script_export_mode=2`）导出桌面包验证能顺利过黑底 Logo 进入标题；再重出 iOS IPA 真机验证。若仍有异常，通过 Xcode Devices Console 抓取启动前 30 行日志即可定位具体报错行。

---

## 二、文字可见度（白字黑边）与垂直位置偏移修复

### 2.1 对比截图实证
- **浅底白字黑边过细**（图 1 vs 图 2、图 3 vs 图 4、图 5 vs 图 6）：方针（`健康的每日`）、公会评价（`地区代表`）、状态（`状态完美`）、属性评级（`S+`）、`*道具列表*`、`迄今为止的哥哥`、`公会战力 1988` 等浅色底白字的黑色描边明显比原版细且发虚，辨识度差。
- **部分文字明显偏下 & 多行压线**：
  - 顶部栏 `行动力` 数值 `100/120` 相对进度条明显下沉；
  - “内裤/至今为止的哥哥”页面：上半部分第 5 行描述直接压在虚线上，各统计数字（`17`/`33`/`5`/`10`/`11`/`8`/`4`/`48`/`548`）均比右侧“次”/“ml”下沉约 3–5px；
  - 公会战力页面：`实力 ... 142/82/129` 与 `好感度 ★★★☆☆☆` 整体偏下，星星贴近下方 `额外技能`。

### 2.2 源码根因定位
1. **描边过细**：`godot/presentation_gd/PictureTextLayout.gd:72`
   ```gdscript
   draw_string_outline(draw_font, pos, text, HORIZONTAL_ALIGNMENT_LEFT, -1, px, 2, outline_color)
   ```
   `outline_size = 2` 在 `1024×576` 逻辑分辨率下视觉黑边仅约 1px，远薄于原版 WOLF RPG 的 `\E` 粗黑边。
2. **垂直偏下与行距累积偏移**：`godot/presentation_gd/PictureTextLayout.gd:187, 213, 219, 224`
   - 第 `:219` 行行距系数写死 `ceilf(float(max_px) * 1.3)`，比原版 WOLF RPG 文本图片行距（约 `1.15`–`1.20`）偏大，5 行累积多出 ~15–20px，导致第 5 行压在虚线上；
   - 第 `:224` 行总高度直接取 `ceilf(maxf(1.0, y_cursor))`，把末行尾部多余的 `0.3 * max_px` 空白计入了 `holder.size.y`，叠加 `Lolita.ttf` 的 `get_ascent(max_px)`，使中心锚点/顶对齐单行数字和星级整体下沉 3–5px。

### 2.3 无冲突修改方案
1. **加粗文字描边（`PictureTextLayout.gd:70-74, 221-225`）**：
   - 将 `draw_string_outline` 的 `outline_size` 从 `2` 提升至 `4`（或按字号自适应 `clampi(roundi(float(px) * 0.2), 3, 5)`）；
   - 当文本包含 `outline == true` 时，适当留出描边绘制冗余（避免粗描边在节点边界被裁切），且同步核对 `MessageWindow.gd` 对话气泡描边是否需要保持 `TEXT_OUTLINE_SIZE = 2`（守住 `D-72`，仅先调 `PictureTextLayout` 的图片文字描边）。
2. **校准行距与垂直基线（`PictureTextLayout.gd:181-226`）**：
   - 将行距步进从 `1.3` 收紧至约 `1.15`–`1.18`（仅在非末行累加行距，末行高度按实际字高 `max_px` / `ascent + descent` 计算）；
   - 调整 `pos.y` 垂直基线微偏（对照原版 3 组截图做像素级实机对齐，`needs-runtime`），确保：
     - 行动力 `100/120` 与进度条垂直居中对齐；
     - 内裤页第 5 行与虚线留白一致，数字与“次”/“ml”基线平齐；
     - 公会战力页 `实力` 数值与 `好感度` 星星居中不贴底。
3. **防回归核对**：保留 `D-72`（`PictureStage.picture_state` field 2/3 返回像素尺寸）与 `PictureStateTest.gd` 全部断言。

---

## 三、移动端战斗操作优化（防误触 + 1 技能增益/减益条运行）

### 3.1 现象与实锤根因
1. **点队伍角色后（若点击位置与技能按钮重叠）仍直接触发技能**：
   - **根因**：`godot/presentation_gd/InputRouter.gd:567-569` 在手指**按下（`pressed == true`）**那一帧就立即更新了 `hover_position = clamped`！
   - 从按下到抬起通常间隔 4–10 帧（~70–160ms），期间 `Map1005 Ev8` 已响应 `hover_position` 把技能按钮（`3200..3206`）画了出来；等手指**抬起（`pressed == false`）**时，`InputRouter.gd:627` 才调用 `is_battle_touch_hover_only(clamped)` 查询 `has_visible_hit_in_slots(BATTLE_TOUCH_ACTION_SLOTS, point)`——此时刚弹出的技能按钮已经“可见”，于是抬手瞬间直接放行释放了技能！
2. **显示哥哥或加奈的技能按钮时，他们的 1 技能伤害增益/减益条未运行**：
   - 原版桌面鼠标下，技能 1 的增益/减益条依赖鼠标悬停在**技能 1 按钮对应热区（`3200`）**或特定悬停检测槽上才驱动运转；移动端点击角色卡片后，虚拟 `hover_position` 停留在角色卡片上而非技能 1 按钮热区内，导致条未启动（需通过 `F10` 在桌面端悬停角色 vs 悬停技能 1 对比 `PictureDump` + `DescribeInstances` 最终确认，`needs-runtime`）。

### 3.2 无冲突修改方案
1. **按下瞬间快照防误触（`InputRouter.gd:557-573, 626-628`）**：
   - 新增 `_touch_down_hover_only := false`；
   - 在 `_handle_screen_touch` `st.pressed == true` 且为首指按下时、**更新 `hover_position` 之前**，先评估：
     ```gdscript
     _touch_down_hover_only = touch_tap_hover_only_predicate.is_valid() \
         and bool(touch_tap_hover_only_predicate.call(clamped))
     ```
   - 抬手进入 `_dispatch_single_finger_tap` 时，只要 `_touch_down_hover_only` 为 `true`（按下时技能按钮尚不可见）**或**抬手瞬间仍判定为 hover-only，一律仅移动悬停、**绝不触发点击脉冲**！
   - 在 `clear_touch_state()` 中复位 `_touch_down_hover_only = false`。
   - 效果：首次点角色（即使点位与即将弹出的技能按钮重合）→ 100% 只展开技能；再次点已展开的技能按钮（按下时按钮已可见）→ 正常释放；点另一角色 → 切换显示另一角色技能，不误放。
2. **自动将虚拟悬停引导至哥哥/加奈 1 技能条热区（纯表现层，零改动 C# 与 `CE240`）**：
   - 当移动端在战斗中因 hover-only 点击展开了某角色的技能按钮（`3200` 从不可见变为可见）时，若当前展开的是需要驱动 1 技能增益/减益条的角色（哥哥/加奈，通过 `F10` 确认精确槽位与条件），在下一帧自动把 `router.hover_position` 轻移到技能 1 按钮（`3200`）中心（**不发任何点击脉冲**），从而自动唤醒增益/减益条运转；玩家随后点击任意技能按钮（1/2/3）或另一角色卡片均不受影响。
   - **红线校验**：零改动 `BattleWiring.cs`、`EventVm.cs`、`AutoEvents.cs` 及 `CE240`，完全守住 `D-62` 与桌面端鼠标原貌。

---

## 四、移动端长按视为连点/快进的范围扩展

### 4.1 现状与根因
- 查看 `godot/presentation_gd/GameRoot.gd:622-632` 与 `godot/presentation_gd/InputRouter.gd:360-416`：
  1. **事件/对话中长按有时只算一次点击**：
     - `dialogue_eligible` 严格要求 `message.is_open()`；当两句对话之间存在 1–N 帧立绘切换/等待，或某些事件使用 `op123` 按键等待而非 `MessageWindow` 时，`dialogue_eligible` 瞬间变 `false`。
     - 若尚未按满 21 帧，`InputRouter.gd:397` 直接把 `_confirm_hold_frames` 归零；若某帧落入 `stop_barrier`（`:386-394`），`_confirm_hold_blocked` 会**永久锁死直到松手**，导致后续对话长按完全失效。
  2. **战斗进程不能长按视作快速点击快进**：
     - `step_confirm_hold` 只驱动 `_advance_held_message()`（仅对 `MessageWindow` 有效）；
     - 战斗播报/回合演出期间走的是 `step_touch_pointer_hold`（`POINTER_HOLD`），仅输出**持续按住电平**，不输出**周期性边沿点击脉冲**（`_click_latch` / `action_pressed`），因此需要多次单点推进的战斗进程无法长按快进。

### 4.2 无冲突修改方案
1. **统一“事件/战斗进程连点快进”资格判定（`GameRoot.gd:621-633`）**：
   - 将长按连发分为两类安全场景：
     - **A. 对话框连发**：`message.is_open() and not message.choice_attached() and not choice.is_open` → 调用 `_advance_held_message()`；
     - **B. 事件/战斗播报边沿连点**：`not message.is_open() and not choice.is_open and not _modal_window_open() and not _save_load_ui_active() and phase != "title"` 且满足以下之一：
       1) 处于战斗播报进程（`vm.GetVar(340) == 1` 且当前**没有**显示技能选择按钮 `3200..3206` 与防御按钮 `3090`，防止长按误放技能）；
       2) 处于前台事件演出等待（`not session.GetForegroundStackSignature().is_empty()` 且当前不在卧室自由探索/房间点选状态，避免在房间长按误触互动）。
     - 场景 B 触发连发帧时，向 `InputRouter` 发出一次可控边沿点击脉冲（`_click_latch = true` + `_touch_ok_ttl = 2` + `action_pressed.emit()`，不干扰 `hover_position`）。
2. **修复对话过渡帧误重置/误锁死（`InputRouter.gd:375-416`）**：
   - `stop_barrier` 仅在真正遇到交互阻断（`faulted`、`modal`、`choice.is_open`、`_save_load_ui_active()`、`phase == "title"`、战斗展开技能选单）时触发 `_confirm_hold_blocked = true`；
   - 对话句间短暂非开放帧（如 1–15 帧过渡）**暂停计数但不清零也不锁死**，下一句对话/事件等待到来时无缝继续快进。
3. **红线校验**：严格保留 `MOB-01`（非对话 12 帧 `POINTER_HOLD`）与 `D-99`（`POINTER_HOLD`/`CONFIRM_HOLD` 禁止孤儿清扫驱逐），不触发选项框误选、不触发战斗技能误释放。

---

## 五、多版本存档兼容（Steam / DLsite / HBOX）调研与推进路线

> **原则**：先完成实机样本逆向与字段对拍，确认差异后再写适配器，绝不盲猜格式。

### 5.1 三个版本的技术架构差异预判

| 版本 | 底层引擎 | 已知/预期存档载体 | 关键调研核查点 |
| :--- | :--- | :--- | :--- |
| **Steam 版（现有基线）** | WOLF RPG Editor 3.x | `SaveData01..99.sav` + `System.sav` + `Save*.jpg` | 已通过 `LegacySaveImporter.cs` / `LegacySaveExporter.cs` 实现字节级双向兼容（`D-88`/`D-90`/`D-103`） |
| **DLsite 日文 PC 版** | WOLF RPG Editor | `SaveData01..99.sav` + `System.sav`（预期同属 WOLF 二进制） | ① 文件头 `file_version` 与校验和是否与 Steam 一致；<br>② 字符串编码（日文版多为 **Shift-JIS / CP932**，需核对 `Encoding.GetEncoding(932)` 读写与中文重制版文本兼容）；<br>③ `Vars`/`StrVars`/数据库行数列数是否存在版本增删偏移（如 Steam 专属变量）；<br>④ 地图名/图片/BGM 路径是否为日文原名，是否需与 Steam 资源名建映射表 |
| **HBOX 官方安卓版** | **RPG Maker MV** | `file1.rpgsave`..`fileN.rpgsave` + `global.rpgsave` / `config.rpgsave`（通常为 LZ-String Base64 压缩 JSON） | ① 确认是否为标准 LZ-String 压缩 JSON 或有无 HBOX 二次加密壳；<br>② 核对 `$gameVariables._data` / `$gameSwitches._data` 的变量 ID 是否与 WOLF `var[0..]` 1:1 对应或经过重映射；<br>③ 区分**可无损转换核心状态**（天数/时段/金钱/妹妹数值/哥哥战斗属性/道具与服装/CG 与回想解锁/好感度/H 次数统计）与**不可直译的瞬时协程/图片栈**（导入时统一走安全卧室着陆点，复用既有 `LegacySaveImporter` 着陆与 `db_overlays` 机制） |

### 5.2 第一阶段实操样本收集清单（需用户提供样本后启动解析）
请分别从电脑（DLsite 版）和手机（HBOX 版）各取以下最小样本（**切勿提交入 Git**）：
1. **DLsite 版**：1 份初期卧室存档 + 1 份中后期（含道具/服装/战斗属性/H 统计）存档 + `System.sav`；
2. **HBOX 安卓版**：同上 1 份初期 + 1 份中后期 `.rpgsave` + `global.rpgsave`（如有）。
3. 拿到样本后，先用离线 Python 解析脚本生成**三版字段对照表**，再在 `godot/core_cs/` 落地统一接口 `ISaveFormatAdapter`（`SteamWolfAdapter` / `DlsiteWolfAdapter` / `HboxRmmvAdapter`），并补齐双向单测与 AOT 零反射注册（`LwsmfJsonContext`）。

---

## 六、导入/导出弹窗全新交互设计（`PlayOverlays.gd` + `SaveTransferArchive.gd`）

### 6.1 界面精简与完整状态机

将现有存档传输弹窗的 4 个分散按钮精简为 **2 个主按钮**：`导入存档`、`导出存档`（保留关闭按钮与当前存档概览）。

#### A. 导入流程（智能识别单档 vs 多档）
1. 点击 **`导入存档`** → 呼起系统文件选择器（支持 `.sav` / `.rpgsave` / `.json` / `.zip`）。
2. `SaveTransferArchive.inspect_import_file(path)` 自动嗅探内容类型与来源版本（原生 JSON / Steam `.sav` / DLsite `.sav` / HBOX `.rpgsave`）：
   - **情况 1：多存档压缩包**（含多个槽位存档或完整存档包）
     - 弹出 **「批量覆盖确认弹窗」**：明确展示识别到的来源版本、槽位数量、是否含系统档与缩略图，并以醒目警示提醒“确认后将覆盖当前已有存档（将自动保留旧档备份）”；
     - 玩家点 **确认覆盖** → 执行全量覆盖导入并刷新状态；点 **取消** → 清理临时文件返回。
   - **情况 2：单个存档文件，或“单存档 + 对应图片”的压缩包**
     - 弹出 **「选择目标存档栏位弹窗」**：展示可导入的存档槽位列表（如 `1..99` 或分页栏位，标注哪些槽位已有存档将被覆盖）；
     - 玩家选定栏位号并确认 → 将该存档（及包内对应缩略图）导入指定栏位，调用 `session.InvalidateSaveCache()` 立即生效。

#### B. 导出流程（两步向导弹窗）
1. 点击 **`导出存档`** → 弹出 **「步骤 1：选择导出范围」**：
   - **`导出单个存档`**：展示已有存档槽位列表供玩家选择 1 个槽位 → 进入步骤 2（最终导出单个存档文件）；
   - **`导出全部存档`**：选中全部已有存档 + 对应缩略图 + 系统档 → 进入步骤 2（最终导出带图片的 `.zip` 压缩包）。
2. 选定导出数目后 → 弹出 **「步骤 2：选择导出存档格式」**：
   - **`Steam 版`（WOLF `.sav`）**
   - **`DLsite 版`（日文 WOLF `.sav`）**
   - **`HBOX 版`（RPG Maker MV `.rpgsave`）**
   - *(实施策略：UI 与适配器路由一次成型；在 DLsite/HBOX 样本格式尚未最终定稿前，对应选项可先置为“格式适配中”禁用态或受特性开关控制，待样本逆向完成后无缝点亮，零返工。)*
3. 选定格式后 → 呼起保存路径/分享面板执行导出并弹 Toast 提示结果。

---

## 七、推荐实施顺序

1. **批次 A（P0 立即止血 · iOS 恢复可玩）**：落地 §1.2 全部 5 项修复（`PlayOverlays.gd:31-34`、`DisplayAndHotkeyPrefs.gd` 形参、`GameRoot.gd`/`PictureStage.gd` 跨脚本 `const`、删除重建 2 个非法 `.uid`、`package_ios.sh` + `FOCUS_IN` `_app_paused`），本地 `--export-release` 与 iOS 真机验证进入标题界面（`needs-runtime`）。
2. **批次 B（体验打磨 · 文字 + Android 战斗 + 长按快进）**：落地 §2 文字描边加粗与行距/基线校准、§3 按下瞬间快照防战斗误触 + 哥哥/加奈 1 技能条悬停引导（先按 `F10` 核实精确槽位）、§4 事件/战斗长按连点范围扩展，并补齐 `PictureStateTest` / `InputRouterTest` / `GameRootTest` 回归测试。
3. **批次 C（弹窗重构 + 多版本存档调研）**：先解析用户提供的 DLsite 与 HBOX 样本锁定格式映射表，再同步落地 §6 新两按钮导入/导出向导弹窗与 §5 三版本适配器。
