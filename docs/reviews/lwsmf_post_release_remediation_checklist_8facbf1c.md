# LWSMF 发版后整改清单（基于 `8facbf1c`）

本清单基于已发布版本后的仓库快照（`8facbf1c`）实测核对整理，结合外部深度代码审查意见与项目既有工程红线（`D-01..D-124` / `MOB-01..04`），按**风险紧迫度与投入产出比**拆分为 3 个执行波次（Wave 1–3），可直接逐项建 Issue 或分批交给编码代理执行。

## 总览优先级矩阵

| 编号 | 级别 | 波次 | 整改项 | 涉及核心位置 | 验证方式 |
| :--- | :--- | :--- | :--- | :--- | :--- |
| P0-1 | P0 | Wave 1 | 消除 README 版权声明与 Release 打包策略矛盾 | `README.md:152`、`README_EN.md:21,148,150`、GitHub Release | 人工核查 |
| P0-2 | P0 | Wave 1 | 校准 README 措辞与替换静态 `38/38` 徽章 | `README.md:12,19,44,54,57,60`、`README_EN.md:12,19,59,60` | 人工核查 + CI |
| P0-3 | P0 | Wave 1 | 局域网传档服务鉴权熔断与 Token 传输加固 | `godot/presentation/LanSaveUploadServer.cs:51,173,191,577-625,1794` | `dotnet test` |
| P0-4 | P0 | Wave 1 | 清理冗余 vendor 压缩包、补齐许可、清除审查编号注释 | `docs/vendor/`、`oracle/diff_*.py`、`godot/tests_gd/*.gd` | `lint_decisions.py` |
| P1-1 | P1 | Wave 2 | 解耦 `ScriptedInput` 与 VM 核心语义开关 | `godot/core_cs/GameSession.cs:245-254,360-374`、`M4FullRouteTraceTest.cs:87` | `godot_check.sh` |
| P1-2 | P1 | Wave 2 | 建立原版实机 `.sav` 检查点变量对拍基线 | `godot/tests/`、`LegacySaveImporter.cs` | 实机 `.sav` + `dotnet test` |
| P1-3 | P1 | Wave 2 | 游戏专用补丁集中注册与偏离原版清单化 | `GameSession.cs:163,372-374,881,1270-1300`、`EventVm.cs:45,174,607,750`、`PictureStage.gd` | `dotnet test` + 文档审计 |
| P1-4 | P1 | Wave 2 | CI 接入无商业数据依赖的 C# 合成字节码 VM 单测 | `.github/workflows/ci.yml`、`godot/tests/` | GitHub Actions |
| P2-1 | P2 | Wave 3 | 裁剪或归档 Rust Workspace，消除双端维护税 | `Cargo.toml`、`crates/*`、`.github/workflows/ci.yml` | `cargo test` + CI |
| P2-2 | P2 | Wave 3 | 拆分超大单文件与收口文档/提交粒度 | `PlayOverlays.gd`、`LanSaveUploadServer.cs`、`docs/reviews/` | `godot_check.sh` |

## Wave 1（P0｜发版后优先处理：合规、口径与低成本安全卫生）

### [ ] P0-1 解决 Release 发行包与 README 版权声明的正面冲突
- **现状问题**：`README_EN.md:21`、`README_EN.md:148` 明确声明不分发商业资源，但 `README.md:152` 与 `README_EN.md:150` 同时写明官方 `0.1.0` 发行包「已内含离线转换好的 `game_data/` 与真无损 `media.pak`，解压或安装后直接可玩」。公开 Release 直接携带原作图音资产属于高风险 DMCA 下架点。
- **整改动作（二选一明确收口）**：
  1. **长期合规路径（推荐）**：GitHub 公开 Release 仅分发不含商业资产的引擎本体（Windows/Android/iOS 空壳包），首次启动或通过导入向导读取玩家本机合法购买的 Steam/DLsite 原版目录（或离线转换产物 `game_data/` + `media.pak`），并在 `README.md:152` / `README_EN.md:150` 同步更新为「自带引擎，需导入正版原版数据」。
  2. **短期止损路径**：若当前仅面向小范围自测，立即将公开 Release 中含 `media.pak` 的整合包撤下或移出公开仓库附件，同步删除 `README.md:152` 与 `README_EN.md:150` 中「官方发行包内含商业素材」的描述，保持文档与分发边界一致。
- **验收标准**：`README.md`、`README_EN.md`、`DISCLAIMER.md` 与 GitHub Release 实际附件三者口径 100% 一致，无自相矛盾表述。

### [ ] P0-2 校准 README 措辞与替换写死的静态徽章
- **现状问题**：
  - `README.md:12` 与 `README_EN.md:12` 的 `Quality Gates - 38/38 Passed` 是写死的 `img.shields.io` 静态图，无法反映真实 CI 状态。
  - `README_EN.md:59` 称「38 strict automated CI gates」，但 `.github/workflows/ci.yml` 实际只跑 C# 编译、Python 单测与 Rust offline lib 单测，38 项门禁依赖本地 Godot 与商业数据。
  - `README.md:60` / `README_EN.md:60` 称「与原版 100% 字节级一致 / parity with original game binaries」，实际对拍双方为自研 Rust 实现与 C# 实现。
  - `README.md:19,44,54,57` 存在无公开基准数据支撑的绝对化表述（「100% 像素级对齐」「100% 复刻」「彻底杜绝坏档」「秒级冷启动」）。
- **整改动作**：
  1. 将 `README.md:12` 与 `README_EN.md:12` 的静态徽章替换为 GitHub Actions 真实动态徽章（`https://github.com/Nana7mi0721/Living-With-SIster-Monochrome-Fantasy/actions/workflows/ci.yml/badge.svg`）。
  2. 在正文明确区分两类验证：**公开 CI 门禁**（每次提交自动执行编译、静态检查与离线单测）与 **本地全量门禁**（需 Godot 与正版数据，含 38 项端到端检查）。
  3. 将 Oracle 对拍描述改实为：「Rust 参考实现与 C# 运行时双端 990k+ 步（8,056 逻辑帧）确定性轨迹 SHA-256 一致；关键指令与存档结构对照原版反汇编与实机存档验证」。
  4. 将绝对化营销措辞降级为可验证的工程描述（如「原子写入 + `.bak` 回退显著降低异常断电坏档风险」「裁剪 2D/GLES3 导出模板以缩减包体与启动开销」）。
- **验收标准**：README 中不再出现任何静态伪状态徽章或无法由仓库内证据支撑的「100% / 彻底」宣称。

### [ ] P0-3 局域网传档服务安全加固
- **现状问题**：`godot/presentation/LanSaveUploadServer.cs`（2,332 行）使用裸 `TcpListener` 监听 `IPAddress.Any`（`:296,324`），`MaxHttpRequestBytes` 上限为 516 MiB（`:51`），鉴权仅依赖 6 位数字随机口令（`:173`）且放在 URL query 中（`/?token=`、`/upload?token=`，`:191,1794`）。`HandleHttpRequestAsync`（`:577-625`）在返回 `403` 时**没有任何失败计数、退避延迟或自动熔断**，在同一局域网下易被高速穷举。
- **整改动作**：
  1. **增加 403 失败熔断**：在 `LanSaveUploadServer` 中增加全局及按远端 IP 的连续鉴权失败计数器（例如连续 10 次 403 后立即锁定 60 秒返回 `429 Too Many Requests`，或达到阈值直接自动轮换新 token 并刷新二维码）。
  2. **收敛 Token 暴露面**：将 `POST /upload` 改为仅接受 `X-Upload-Token` 请求头（`BuildUploadPageHtml` 的 `xhr.setRequestHeader("X-Upload-Token", token)`，去掉 `:1794` 的 URL query token），并可考虑将口令从 6 位数字升级为 8 位易读字母数字或保持 6 位数字但严格限速（如每次 403 延迟 500ms + 10 次熔断）。
  3. **收紧默认体量与会话窗口**：复核 `MaxHttpRequestBytes`（`:51`）是否真的需要 516 MiB（原版/重构版存档包通常仅数 MB，可降至 64–128 MiB），并确认空闲自动停服 watchdog 在成功导入或关闭弹窗后立即释放监听端口。
- **验收标准**：新增单元测试验证「连续错误 token 触发 429/熔断」「`POST /upload` 仅走 Header 鉴权通过」「超限请求体被快速拒绝」。

### [ ] P0-4 仓库卫生与残留审查编号清理
- **现状问题**：
  - `docs/vendor/` 下同时存放解压目录与重复压缩包：`wolfdec.zip`（354 KB）和 `wolftl.zip`（474 KB）。
  - `docs/vendor/WolfDec-master/` 目录下无 `LICENSE` 文件，且包含 DxLib 派生代码，存在第三方源码合规隐患。
  - 代码注释中残留 5 处违反项目自定规范的审查编号：
    - `oracle/diff_trace.py:42`（`R5-P2-02`）
    - `oracle/diff_route.py:27`（`R5-P2-02`）
    - `godot/tests_gd/GameRootTest.gd:189`（`R5-P1-01`）
    - `godot/tests_gd/PictureRoundtripTest.gd:80`（`R9-P1-02`）
    - `godot/tests_gd/PictureRoundtripTest.gd:88`（`R9-P2-01`）
- **整改动作**：
  1. 删除 `docs/vendor/wolfdec.zip` 与 `docs/vendor/wolftl.zip`。
  2. 核查 `docs/vendor/WolfDec-master/` 的上游仓库许可证；若无明确可再分发许可，改为仅在 `docs/vendor/README.md` 记录上游 commit URL 与参考说明，从 Git 树中移除该源码目录。
  3. 清除上述 5 处审查编号，改为直述工程不变量的干净注释，并在 `tools/lint_decisions.py` 中补充一条校验规则防止 `R\d+-P\d+-\d+` 再次混入源码。
- **验收标准**：全仓非 `docs/reviews/` 目录 grep `R[0-9]+-P[0-9]+-[0-9]+` 返回 0 匹配；`python3 tools/lint_decisions.py` 与 `python3 tools/release_audit.py --repo-scan` 通过。

## Wave 2（P1｜v0.1.x 核心工程可信度补课）

### [ ] P1-1 解耦 `ScriptedInput` 与 VM 核心语义开关
- **现状问题**：`godot/core_cs/GameSession.cs:245-254` 与 `:360-374` 中，只要 `ScriptedInput = true`，就会强制关闭 `BlockOnKeyWait`、`RelativeCommonCalls`、`ResumeOnChildReturn`、`CanStepParallelInstance` 与 `LoopVisualPainters`，并跳过读档重设 RNG（`:1017,1203`）与卧室防闪补丁（`:1274,1298`）。而全路线回归 `godot/tests/M4FullRouteTraceTest.cs:87` 正是开启了 `ScriptedInput = true`，导致分量最重的回归测试跑在一条**玩家永远不会命中的 VM 语义路径**上。
- **整改动作**：
  1. 将 `ScriptedInput` 拆分为互不干扰的显式配置项：
     - `InputDriverMode`（人工输入 vs 脚本注入输入）
     - `DeterministicRng`（仅控制是否屏蔽读档重设 RNG 种子）
     - `AutoBattleCommands`（仅控制战斗自动出招，不影响 VM 语义）
     - `LegacyOracleCompatMode`（仅在旧版 Rust Oracle 历史脚本对拍时显式开启，默认 `false`）
  2. 在玩家真实语义配置下（`RelativeCommonCalls = true`、`ResumeOnChildReturn = true`、`BlockOnKeyWait = true`、`CanStepParallelInstance != null`）编写并跑通新的端到端长程路线测试（通过真实输入队列驱动按键等待与选项，而非关闭语义开关）。
  3. 在 `docs/godot/DECISIONS.md` 补充一条新决策（`D-125`），记录新旧模式边界，防止后续测试再次借 `ScriptedInput` 旁路核心语义。
- **验收标准**：玩家真实配置下的长程回归测试纳入 `tools/godot_check.sh` 并稳定通过（`needs-runtime`：需本地 Godot + `work/all` 验证）。

### [ ] P1-2 建立原版实机 `.sav` 检查点变量对拍基线
- **现状问题**：当前 Oracle 验证本质上是自研 Rust VM 与 C# VM 互相对拍，若两者对某条 WOLF 指令语义理解同时有误，对拍无法暴露问题。
- **整改动作**：
  1. 在 Steam 原版 `Game.exe` 中手动游玩并留存 5–8 个典型检查点 `.sav`（建议覆盖：开局卧室第 1 天、首次白天外出、首次战斗结算后、周末事件分支、DLC 触发节点、高天数多事件存档）。
  2. 利用现有 `LegacySaveImporter` 提取每个检查点的脱敏变量摘要（`MapId`、核心 `Vars` 切片、`CommonSelf` 关键槽、`Strings`、`PlayTimeSeconds`），固化为 JSON 期望基线（不含商业图音素材，可安全入库）。
  3. 新增 C# 集成测试：验证 LWSMF 导入原版 `.sav` 后字段逐项对齐，且从前一个检查点按同等玩家操作推进到下一个检查点后，关键状态变量与原版检查点一致。
- **验收标准**：至少 5 个原版实机检查点通过自动化变量比对，且测试结果可作为 README 中「原版一致性验证」的真实证据引用。

### [ ] P1-3 集中管理游戏专用补丁并建立偏离原版清单
- **现状问题**：单游戏兼容补丁散落在 VM、会话层与表现层各处，缺乏统一注册与审计入口：
  - `godot/core_cs/GameSession.cs:163,1270-1300`：`ShouldSkipRedundantBedroomRefresh`（硬编码地图 `1005`、事件 `4`、`pc == 340` 跳过 `CE325` 防闪屏）
  - `godot/core_cs/GameSession.cs:372-374`：战斗退出时清理固定区间残留图片
  - `godot/core_cs/EventVm.cs:174,607,750` 与 `GameSession.cs:881`：硬编码追踪 `CE131` 存档界面实例
  - `godot/presentation_gd/PictureStage.gd`：`save1自动存档` 坐标 `(48, 86) -> (70, 105)` 对齐修正
- **整改动作**：
  1. 在 `godot/core_cs/` 新增 `GameSpecificPatches.cs`（统一配置表与开关枚举），把散落在 `EventVm.cs` / `GameSession.cs` 中的游戏专用规则收拢到单一模块，并尽量以语义条件（事件/结构特征）替代脆弱的硬编码 `pc == 340` 下标。
  2. 新增 `docs/godot/DEVIATIONS.md`，逐条登记 `PATCH-01..N`：偏离点、触发条件、原版表现、修复动机、可关闭开关与实机回归用例。
- **验收标准**：`EventVm.cs` 核心执行器不再直接散落硬编码单游戏事件 ID；所有偏离原版的行为均可在 `DEVIATIONS.md` 一页查全。

### [ ] P1-4 在 GitHub Actions CI 中接入无商业数据依赖的 C# VM 单测
- **现状问题**：`.github/workflows/ci.yml:14-44` 的 `dotnet-check` 仅执行 `dotnet build`（Debug/Release/ExportRelease/Android），没有执行任何 `dotnet test`，导致外人无法从 CI 看到 C# VM 核心逻辑的自动化测试状态。
- **整改动作**：
  1. 抽取或新建一个轻量纯 C# 测试工程（如 `godot/core_cs.Tests/CoreCs.Tests.csproj`，不依赖 Godot 运行时与 `work/all` 商业数据），用**合成字节码程序**覆盖：控制流、`RelativeCommonCalls`、`ResumeOnChildReturn`、`BlockOnKeyWait`、`WolfRng`、存档原子写入/迁移、`.sav` 秒数换算以及 `LanSaveUploadServer` 403 熔断逻辑。
  2. 在 `.github/workflows/ci.yml` 的 `dotnet-check` 中新增 `dotnet test godot/core_cs.Tests/CoreCs.Tests.csproj -c Release` 步骤。
- **验收标准**：每次 Push/PR 在 GitHub Actions 无商业数据环境下自动跑通 C# 核心 VM 与存档单测，README 的 CI 动态徽章真正代表核心逻辑绿灯。

## Wave 3（P2｜v0.2.0 架构瘦身与长期可维护性）

### [ ] P2-1 决策 Rust Workspace 去留，消除双端维护税
- **现状问题**：`Cargo.toml` 当前包含 7 个 crate（`wolf-format`、`wolf-save`、`wolf-vm`、`wolf-render`、`wolf-audio`、`wolf-game`、`wolf-cli`），虽然定位为 Oracle，但仍保留完整渲染器、音频混音器与 CLI，拖带 335 个依赖 crate，每次语义修正都需要 Rust/C# 双端同步。
- **整改动作（二选一）**：
  1. **方案 A（推荐｜轻量 Oracle 瘦身）**：移除 `wolf-render`、`wolf-audio`、`wolf-game`、`wolf-cli`，仅保留 `wolf-format` + `wolf-save` + `wolf-vm` 三个纯无头参考库，大幅压缩 `Cargo.lock` 与 CI 编译时间。
  2. **方案 B（彻底归档）**：在 P1-2 原版实机 `.sav` 检查点基线与 P1-4 C# 合成字节码 CI 单测稳定后，为当前 Rust 代码打归档 tag（如 `archive/rust-oracle-v0.1`），随后从主分支移除 Rust workspace，全面聚焦单一 C#/.NET 运行时。
- **验收标准**：`Cargo.toml` 成员与 `docs/godot/DECISIONS.md`、`README.md` 架构图一致，CI 构建耗时显著下降。

### [ ] P2-2 拆分超大单文件与整理文档/提交规范
- **现状问题**：`godot/presentation_gd/PlayOverlays.gd`（约 3.8k 行）与 `godot/presentation/LanSaveUploadServer.cs`（2,332 行）职责过重；历史审查报告（`docs/reviews/`）数量多导致新贡献者信噪比低；单次提交常打包多个无关改动不利于 `git bisect`。
- **整改动作**：
  1. 按子模块拆分 `LanSaveUploadServer.cs`（拆出 `LanHttpProtocol.cs`、`LanMultipartReader.cs`、`LanUploadPageTemplate.cs`、`LanNetworkInterfaceResolver.cs`），注意同步将新增 JSON DTO 注册进 `LwsmfJsonContext`（保持零反射 AOT 合规）。
  2. 按界面职责拆分 `PlayOverlays.gd`（设置面板、存档导入导出面板、局域网传档与二维码面板、移动端触控辅助），拆分后务必保留 Android `JNISingleton` 兼容封装（`_is_jni_singleton` / `_android_plugin_can_call` / `_android_plugin_can_connect`）。
  3. 将 `v0.1.0` 之前的过程性审查报告统一移入 `docs/reviews/archive_v0.1/` 并在 `docs/reviews/README.md` 更新索引，保持主目录清爽。
  4. 后续提交按「1 个整改项 = 1 个独立 Commit / PR」粒度推进。
- **验收标准**：单文件控制在可维护体量内，`tools/lint_decisions.py` 无死链，三端构建与测试门禁全绿（`needs-runtime`）。

## 整改执行红线（严禁破坏）

1. **三端构建与 AOT 零反射（`D-88` / `D-111` / `D-116`）**：`godot/Lwsmf.csproj` 严禁引入 `<TrimMode>partial</TrimMode>` 或 `<DirectPInvoke Include="__Internal" />`；保持 `JsonSerializerIsReflectionEnabledByDefault=false` 与 `IsAotCompatible=true`，所有新增序列化 DTO 必须注册到 `LwsmfJsonContext`。
2. **自定义导出模板（`D-79`）**：`tools/templates/custom_2d_mono.py` 严禁开启 `disable_3d=yes`、`physics_3d=no`、`navigation_3d=no`。
3. **Android 插件与移动端触控（`D-105` / `D-108..110` / `D-122` / `MOB-01..04`）**：保留 `pointing/emulate_mouse_from_touch=false`、12 帧 `POINTER_HOLD` + 18ms 震动、`ChoiceWindow center.y=288.0`、两段式战斗触控，以及 `JNISingleton` 的 `_android_plugin_can_call` / `_android_plugin_can_connect` 包装。
4. **隐私与合规边界（`D-65` / `D-109` / `D-118`）**：保持 `entitlements/increased_memory_limit=false`、`gradle_build/use_gradle_build=false` 快速通道、`tools:node="remove"` 移除敏感权限声明，每次改动前跑 `python3 tools/release_audit.py --repo-scan`。
