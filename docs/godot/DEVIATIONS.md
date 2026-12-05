# 游戏专用补丁与偏离原版清单（DEVIATIONS）

本文件登记所有**有意偏离原版 WOLF 行为**的兼容补丁。统一配置入口为
[`godot/core_cs/GameSpecificPatches.cs`](../../godot/core_cs/GameSpecificPatches.cs)。
未列入本表的差异不得进入生产路径；新增补丁必须同时补充自动化回归用例。

| 编号 | 偏离点 | 触发条件 | 原版表现 | 修复动机 | 可关闭开关 | 回归用例 |
| :--- | :--- | :--- | :--- | :--- | :--- | :--- |
| `PATCH-01` | 存档界面公共事件追踪（`CE131`） | `CE131` 实例创建、恢复、结束或停止 | 原版以事件实例计数维护存档界面状态 | C# 侧需要 O(1) 判断存档 UI 是否活跃，供读档过滤和 UI 刷新使用；若散落硬编码会在事件停止/恢复时漏减计数 | 无（基础设施）；事件 ID 集中在 `GameSpecificPatches.SaveUiCommonEventId` | `SaveLoadTest`、`SaveImportTest`、`M13MainlineEndingsTest` |
| `PATCH-02` | 卧室刷新去重（`SampleMapA` 事件 4 → `CE245`/`CE325`） | 地图 `1005`、事件 `4` 在 `pc=335` 调 `CE245`，或在 `pc=340` 且已发生一次 `CE325` 后再次调用 | `CE325` 连续执行两次会重新闪屏并重复刷新卧室 | 消除夜晚菜单返回卧室时的白闪与重复绘制；仅在实际玩家语义下启用，Rust Oracle 兼容模式保持原样 | `GameSession.LegacyOracleCompatMode`（启用时关闭本补丁） | `GameRootTest`、`Ce253DayRouteTest`、`ColdStartDayTest` |
| `PATCH-03` | 战斗退出图片区间清理 | 战斗变量 `340` 从非 0 变为 0 的战斗结束帧 | 原版依赖事件自行擦除战斗 HUD，但部分分支会遗留 `2799..4010` / `5000..5020` 图片 | 清除战后残留的星级、血条与特效贴图；不影响战斗内状态 | 无；区间集中在 `GameSpecificPatches.BattleExitPictureSpans` | `BattleWiringTest`、`BattleNaturalLoopTest`、`M4FullRouteTraceTest` |
| `PATCH-04` | `CE94` 自动存档标签坐标归一化 | `12000..12599` 槽位、纯文本含 `save1自动存档`、原始坐标 `(48,86)` | 原版 `save1` 标签使用 `(48,86)`，`save2..4` 使用 `(70,105)`，在重制版字体/边距下会贴左上边框 | 仅对 `save1` 标签做局部幂等偏移到 `(70,105)`，其他槽位与相对移动保持不变 | 无运行时开关；逻辑位于 `PictureStage._normalize_save1_autosave_label_args` | `PictureStateTest`（headless `312` / OpenGL3 `314`） |

## 边界

- 本表只登记**呈现层/会话层**为兼容零售数据或修复原版缺陷而做的偏离，不改变剧情、数值或事件控制流。
- `GameSession.LegacyOracleCompatMode` 仅供历史 Rust Oracle 轨迹对拍使用，默认 `false`；玩家路径始终使用真实 WOLF 语义。
- 新增补丁编号按 `PATCH-05`、`PATCH-06` 顺序递增，并在 `GameSpecificPatches.cs` 中提供唯一常量或方法。
