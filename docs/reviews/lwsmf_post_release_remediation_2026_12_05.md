# LWSMF 发版后整改闭环报告（基线 `8facbf1c`，2026-12-05）

本报告对应 [lwsmf_post_release_remediation_checklist_8facbf1c.md](lwsmf_post_release_remediation_checklist_8facbf1c.md)，
记录 Wave 1–2 与 P2-1 的落地证据、验证结果与 P2-2 的剩余范围。

## 1. 结论总览

| 编号 | 级别 | 整改项 | 状态 | 主要证据 |
| :--- | :---: | :--- | :---: | :--- |
| P0-1 | P0 | 消除 README 版权声明与 Release 打包策略矛盾 | **已闭环** | `README.md` / `README_EN.md` / `DISCLAIMER.md` 统一为“仓库源码与 Git 包体无明文商业媒体；官方安装包体在打包阶段携带 `game_data/` 与 `media.pak`” |
| P0-2 | P0 | 校准 README 措辞与替换静态徽章 | **已闭环** | 动态 GitHub Actions 徽章；区分公开 CI 与本地 38 项门禁；移除 `100%` / `彻底` 等不可验证表述 |
| P0-3 | P0 | 局域网传档服务鉴权熔断与 Token 传输加固 | **已闭环** | `AuthFailureTracker.cs`；按 IP 10 次 / 全局 30 次熔断 60 秒（`429` + `Retry-After`）；`POST /upload` 仅接受 `X-Upload-Token`；请求体上限 128 MiB + 4 MiB |
| P0-4 | P0 | 清理 vendor 压缩包、补齐许可、清除审查编号 | **已闭环** | 删除 `docs/vendor/wolfdec.zip`、`wolftl.zip` 与无明确许可的 `WolfDec-master`；新增 `docs/vendor/README.md`；`tools/lint_decisions.py` 新增 `R\d+-P\d+-\d+` 校验 |
| P1-1 | P1 | 解耦 `ScriptedInput` 与 VM 核心语义开关 | **已闭环** | `D-125`；`DeterministicRng` / `AutoBattleCommands` / `LegacyOracleCompatMode`；`LWsmf_M4_LIVE_SEMANTICS=1` 长路线通过（755,488 步到 day5 08:30） |
| P1-2 | P1 | 建立原版实机 `.sav` 检查点变量对拍基线 | **已闭环** | `godot/tests/fixtures/retail_save_baseline.json` 7 份脱敏检查点；`RETAIL_SAVE_BASELINE_OK checkpoints=7` |
| P1-3 | P1 | 游戏专用补丁集中注册与偏离原版清单化 | **已闭环** | `godot/core_cs/GameSpecificPatches.cs`；`docs/godot/DEVIATIONS.md`（`PATCH-01..04`） |
| P1-4 | P1 | CI 接入无商业数据依赖的 C# 单测 | **已闭环** | `godot/core_cs.Tests/CoreCs.Tests.csproj`（7 项通过）；`.github/workflows/ci.yml` 新增 `dotnet test` |
| P2-1 | P2 | 归档 Rust Workspace，消除双端维护税 | **已闭环** | `D-126`；`rust-oracle` 分支与 `archive/rust-oracle-v0.1` 标签；主分支删除 `Cargo.toml` / `Cargo.lock` / `rust-toolchain.toml` / `crates/` / Rust CI job / `tools/refresh_m4_oracle.sh` |
| P2-2 | P2 | 拆分超大单文件与收口文档/提交粒度 | **基本完成** | `LanSaveUploadServer.cs` 2406 → 887 行，拆出 `LanHttpProtocol` / `LanMultipartReader` / `LanUploadPageTemplate` / `LanNetworkInterfaceResolver`；`PlayOverlays.gd` 3795 → 129 行，拆为 `PlayOverlaysBase` / `PlayOverlaysTransfer` / `PlayOverlaysImportExport` 单继承链；仅剩 `docs/reviews/` 历史归档未迁移 |

## 2. 分项说明

### P0-1 / P0-2 文档口径与徽章

- `README.md`、`README_EN.md`、`DISCLAIMER.md` 统一媒体与版权边界：仓库源码与 Git 包体不包含明文商业媒体资源；官方分发安装包体在打包阶段从合法持有的原版数据生成并携带 `game_data/` 与 `media.pak`，资源不通过 Git 分发。
- 静态 `Quality Gates 38/38` 徽章替换为 GitHub Actions 动态 CI 徽章。
- Oracle 描述改为可验证的工程事实：历史 Rust 参考实现与 C# 运行时完成 990,000+ 步（8,056 逻辑帧）确定性轨迹对照；Rust 参考实现已归档至 `rust-oracle` 分支。

### P0-3 局域网传档安全

- `godot/core_cs/AuthFailureTracker.cs` 提供可注入时钟的按 IP / 全局连续失败计数。
- `LanSaveUploadServer` 在连续鉴权失败时返回 `429 Too Many Requests` 与 `Retry-After`，非回环地址的 `403` 响应附加 500ms 延迟。
- `POST /upload` 仅接受 `X-Upload-Token` 请求头；上传页不再把 token 放入 URL query。
- 请求体上限收紧至 128 MiB + 4 MiB；所有响应附带 `Referrer-Policy: no-referrer`。
- `SaveImportTest` 覆盖错误 token 熔断、锁定期间正确 token 仍被拒绝、超限 `413`、重启恢复。

### P0-4 仓库卫生

- 删除重复 vendor 压缩包与无明确许可的 `WolfDec-master` 源码树，仅保留 `docs/vendor/README.md` 的上游来源与许可状态记录。
- 清除活动源码中的 `R\d+-P\d+-\d+` 审查编号；`tools/lint_decisions.py` 对 Git 跟踪/未忽略源码持续校验。

### P1-1 ScriptedInput 解耦

- `GameSession.ScriptedInput` 只控制消息自动关闭与自动选项，不再改变 VM 语义。
- 玩家路径默认 `BlockOnKeyWait` / `RelativeCommonCalls` / `ResumeOnChildReturn` 全开、`CanStepParallelInstance` 生效、`LoopVisualPainters` 开启；仅 `LegacyOracleCompatMode=true` 复现历史 Oracle 旁路。
- `M4FullRouteTraceTest` 新增 live-semantics 模式，`tools/godot_check.sh` 增加 `35b/38` 门禁；live 模式以合成按键的按下/释放周期驱动真实 `123` 等待语义。

### P1-2 零售存档基线

- `godot/tests/fixtures/retail_save_baseline.json` 固化 7 份零售 `.sav` 的脱敏变量摘要（地图、核心变量、CommonSelf、字符串、游玩秒数），由 `SaveImportTest` 自动比对。

### P1-3 游戏专用补丁

- `godot/core_cs/GameSpecificPatches.cs` 集中存档 UI 公共事件 ID、卧室刷新去重条件、战斗退出图片区间与 `save1` 标签坐标。
- `docs/godot/DEVIATIONS.md` 登记 `PATCH-01..04` 的触发条件、原版表现、修复动机、开关与回归用例。

### P1-4 C# 核心单测

- `godot/core_cs.Tests/CoreCs.Tests.csproj` 不依赖 Godot 运行时与零售数据，覆盖 `RelativeCommonCalls`、`ResumeOnChildReturn`、`BlockOnKeyWait`、`WolfRng`、游玩时间换算、原子写档与 `AuthFailureTracker`。

### P2-1 Rust 归档

- 完整 Rust workspace 保存在 `rust-oracle` 分支，并打 `archive/rust-oracle-v0.1` 标签。
- 主分支移除 Rust workspace、Rust CI job 与 `tools/refresh_m4_oracle.sh`；`oracle/fixtures/*` 的轨迹夹具保留为只读历史证据。
- 此后 VM、格式与运行时修改只维护 C# 实现，不再与 Rust 代码同步。

### P2-2 拆分结果与剩余范围

- `godot/presentation/LanSaveUploadServer.cs` 从 2406 行降至 887 行，按职责拆出 `LanHttpProtocol.cs`（603 行）、`LanMultipartReader.cs`（268 行）、`LanUploadPageTemplate.cs`（304 行）、`LanNetworkInterfaceResolver.cs`（387 行）；全部为同一 `partial class`，公共 API 与行为不变，`SaveImportTest` 通过。
- `godot/presentation_gd/PlayOverlays.gd` 从 3795 行降至 129 行，拆为 `PlayOverlaysBase.gd`（1519 行，Toast / 模态框 / 抽屉 / 触控辅助）、`PlayOverlaysTransfer.gd`（1414 行，传档 / LAN / 二维码 / 原生桥接）、`PlayOverlaysImportExport.gd`（871 行，ZIP 与导入导出流程）；`PlayOverlays.gd` 仅保留单继承入口与静态兼容转发，Android `JNISingleton` 兼容封装保留。
- 剩余：`docs/reviews/` 中 `v0.1.0` 之前的过程性报告尚未迁移至 `docs/reviews/archive_v0.1/`，建议后续独立 PR 处理并在迁移时统一修正历史链接。

## 3. 验证记录

| 检查 | 结果 |
| :--- | :--- |
| `dotnet build godot/Lwsmf.csproj -c Release` | 0 警告 / 0 错误 |
| `dotnet build godot/Lwsmf.csproj -c Debug` | 0 警告 / 0 错误 |
| `dotnet test godot/core_cs.Tests/CoreCs.Tests.csproj -c Release` | 7/7 通过 |
| `SaveImportTest` | `SAVE_IMPORT_OK 8/8`、`RETAIL_SAVE_BASELINE_OK checkpoints=7`、`LAN_UPLOAD_SERVER_TESTS_OK` |
| `ImportPipelineSecurityTest` | `IMPORT_PIPELINE_SECURITY_TEST_OK`（含 `POST /upload` 仅 Header token 校验） |
| `GameRootTest` / `SaveLoadTest` / `DialogDrawTest` / `SetupWizardTest` / `MapMessageTest` | 全部通过（`GAME_ROOT_TEST_OK`、`SAVE_LOAD_TEST_OK 349/349`、`DIALOG_DRAW_TEST_OK`、`SETUP_WIZARD_TEST_OK`、`MAP_MESSAGE_TEST_OK 18/18`） |
| `M4FullRouteTraceTest`（旧 Oracle 模式） | `M4_FULL_ROUTE_TRACE_TEST_OK steps=989439` |
| `M4FullRouteTraceTest`（live-semantics 模式） | `M4_LIVE_SEMANTICS_TEST_OK steps=755488 day=5 hour=8` |
| `python tools/lint_decisions.py` | `DECISIONS_LINT_OK` |
| `python tools/release_audit.py --repo-scan` | `REPO_PRIVACY_AUDIT_OK leaks=0` |

全量 `bash tools/godot_check.sh` 复跑结果：36/38 通过；仅 `Smoke`（`BattleMenuBridgeTest` 命令轮次 3≠4）与 `M13MainlineEndingsTest` slot 1
因本机 `work/retail_backup/Save/SaveData01.sav` 已被真实进度覆盖为 day 118 而失败（预期基线为 day 90）。
将同目录 day 90 的 `SaveData08.sav` 临时替换为 `SaveData01.sav` 后 `Smoke` 通过，确认失败仅由本地存档夹具状态导致，与本轮代码改动无关；
证据与历史记录见 `D-124`。`LWsmf_RENDER=1 bash tools/godot_check.sh` 同样为 36/38，仅上述两项失败；
`DialogDrawTest`、`PictureRoundtripTest`、`GameRootTest` 等渲染相关项均通过。
