# WOLF 游玩时长 60× 缩小与 CE94 save1 标签错位修复（2026-12-05）

## 1. 结论

两项实机残留问题已完成根因修复：

1. WOLF `.sav` 的 `SavePart2.vars3_21[0]` 单位是**秒**，不是 60 fps 帧。旧导入把它直接当 `PlayFrames`，UI 再除以 60，导致 Steam/DLsite 存档的游玩时间缩小 60 倍；导出方向也放大了 60 倍。
2. `CE94` 的 `save1自动存档` 文本使用 `(48,86)`，而 `save2..save4` 使用 `(70,105)`。旧修复只加 `(+10,+8)`，且被 `relative` 标志与 `action==1` Move 分支绕过，因此仍贴左上边框。

## 2. 实机证据

WOLF 存档经解密后，`vars3_21[0]` 与 UI 时长完全一致：

| 样本 | 原始值 | 按秒解释 | 旧导入显示 |
| :--- | ---: | :--- | :--- |
| `SaveData09.sav` | `18582` | `05:09:42` | `00:05:09` |
| `SaveData10.sav` | `21982` | `06:06:22` | `00:06:06` |
| `SaveData11.sav` | `22065` | `06:07:45` | `00:06:07` |
| `SaveData12.sav` | `22081` | `06:08:01` | `00:06:08` |

`CE94` 诊断坐标：

| 槽位 | 文本/框 | 坐标 |
| :--- | :--- | :--- |
| `12052` | `save1自动存档` | `(48,86)` |
| `12072/12092/12112` | `save2/3/4` 文本 | `(70,card_y+19)` |
| `12050/12070/12090/12110` | 槽位卡片框 | `x=48` |

## 3. 根因与修复

### 3.1 游玩时长

- `LegacySaveImporter` 将 `vars3_21[0]` 读为 `playTimeSeconds`；内部 canonical 值换算为 `frames = min(seconds * 60, uint.MaxValue)`，`PlayTimeSummary.Seconds` 保留原始秒。
- `LegacySaveExporter` 将 `state.PlayFrames / 60` 回写为秒。
- `SaveImportTest` 的往返样本改为 60 的整数倍，并新增 `18540 秒 -> 05:09:00 / 1112400 frames` 与真实 `SaveData09 -> 05:09:42` 回归断言。

### 3.2 `save1自动存档`

- 删除 `relative` 拦截和 `+(10,8)` 近似偏移。
- 仅在槽位 `12000..12599`、纯文本含 `save1自动存档`、`UiSkin.unit(raw_x)==48 && UiSkin.unit(raw_y)==86` 时改写为 `(70,105)`；其他坐标保持不变。
- `_dispatch_picture_command` 的 `action==1` Move 分支对 `_merged_move()` 结果执行同一归一化，避免移动/相对重放绕过。
- `draw_picture`、`track_picture`、快照恢复与同槽复用均保持幂等。

## 4. 验证

| 门禁 | 结果 |
| :--- | :--- |
| `dotnet build godot/Lwsmf.csproj -c Release` | 0 warnings / 0 errors |
| `dotnet build godot/Lwsmf.csproj -c Debug` | 0 warnings / 0 errors |
| `python tools/run_godot_test.py res://tests/SaveImportTest.tscn --timeout 60` | `SAVE_IMPORT_OK 8/8`；Slot 01 `06:06:25`、`PLAYTIME_AND_SLOT_LIMIT_OK` |
| `python tools/run_godot_test.py res://tests_gd/PictureStateTest.tscn --timeout 60` | `PICTURE_STATE_TEST_OK checks=312` |
| `LWsmf_RENDER=1 ... --rendering-driver opengl3` | `PICTURE_STATE_TEST_OK checks=314` |

全量 `bash tools/godot_check.sh` 仍有两项与本轮文件无关的基线失败，根因已定位为
本机 `work/retail_backup/Save/SaveData01.sav` 被真实游戏进度覆盖：

- 当前文件为 `387,265 B`、Day 118、`v366=2`、`v492=1`；测试基线要求 `366,146 B`、Day 90 21:40。
- `Smoke.tscn` 的零售存档战斗夹具因此只结算 3 回合，报
  `BATTLE_MENU_BRIDGE_TEST_FAILED: headless fixture must run four command rounds, got 3`。
- `M13MainlineEndingsTest` slot 1 载入后直接落在已完成剧情状态，`stage28`/`stage29`
  不会自然触发，产生 6 项断言失败；slot 8 使用未被覆盖的 `SaveData08.sav`，仍完整通过。
- 远端 GitHub Actions `CI` 不依赖本机零售存档，最近一次 `master` 运行（CI #92，
  `8e8f208`）为成功；本机需要恢复 Day 90 基线存档后才能重新执行这两项零售夹具。

本轮未修改战斗菜单与 M13 结局逻辑；该失败不是代码回归，也不应通过改写产品逻辑规避。

## 5. 迁移动作

- 之前从 Steam/DLsite `.sav` 导入并落盘的 `save_XX.json` 内含缩小 60 倍的旧 `play_frames`，**必须重新从原版 `.sav` 导入一次**。
- 导出到 WOLF `.sav` 会按秒回写；HBOX `.rpgsave` 仍使用 `system._framesOnSave` 的 60 fps 帧语义。
