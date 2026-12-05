# 文档总索引导航中心（docs/README.md）

本文件是《妹相随～黑白世界的缤纷冒险～》重制版工程的**唯一全局文档导航中心**。所有设计规范、技术决策、Opcode 契约与审查报告按模块结构化归档：

```mermaid
graph LR
    Root["docs/"] --> Core["核心指引与基线"]
    Root --> Plans["plans/ (顶层架构与路线)"]
    Root --> Godot["godot/ (Godot 客户端与呈现层)"]
    Root --> Engine["engine/ (核心引擎与Opcode)"]
    Root --> Reviews["reviews/ (缺陷审查与台账)"]
    Root --> Milestones["milestones/ (M1-M13交付记录)"]
    Root --> Release["release/ (资产审计与打包)"]
    Root --> Guide["guide/ (游戏攻略与百科)"]
    Root --> Research["research/ (研究底稿与实验)"]
    Root --> Archive["archive/ (历史归档区)"]
```

---

## 0. 状态约定

| 状态标签 | 含义说明 |
| :--- | :--- |
| **现行 · 先读** | 现行且必须优先阅读的核心规范或入口文档 |
| **现行 · 权威** | 核心架构与逻辑事实来源，结论与数据可直接引用 |
| **现行 · 记录** | 现行的任务进度台账、缺陷排查或执行日志 |
| **历史证据** | 研发攻坚阶段的历史备忘与推导过程（以现行规范为准） |
| **已归档** | 已被新设计或总报告取代，保留作为历史证据链 |

---

## 1. 核心交接与现行规范（先读）

| 文档 | 状态 | 内容与定位 |
| :--- | :---: | :--- |
| [godot/README.md](godot/README.md) | **现行 · 先读** | **Godot 重制阶段唯一规范入口**：环境基线、当前完成状态与维护约定 |
| [godot/DECISIONS.md](godot/DECISIONS.md) | **现行 · 权威** | **定稿架构决策（D-01..D-126）**：确定采用纯 C# 确定性事件内核 + GDScript 呈现层 |
| [godot/PLAN.md](godot/PLAN.md) | **现行 · 权威** | Godot 阶段总体演进路线与 M0–M5 各阶段退出标准 |
| [BASELINE.json](BASELINE.json) | **现行 · 权威** | 自动化测试与一致性校验基线（包含 Game.dat 字段、公共事件、地图事件统计） |
| [ARCHITECTURE.md](ARCHITECTURE.md) | **历史证据** | Rust 重写期架构设计与格式结论（Rust workspace 已归档至 `rust-oracle` 分支；现行规范见 [godot/README.md](godot/README.md)） |
| [../AGENTS.md](../AGENTS.md) | **现行 · 必读** | 自动化开发与协作约定（写作用域隔离、测试门限要求、内容安全） |
| [../CONTRIBUTING.md](../CONTRIBUTING.md) | 现行 · 指南 | 开发者贡献指南（环境准备、源码构建、测试流程与规范约定） |
| [../CHANGELOG.md](../CHANGELOG.md) | 现行 · 历史 | 版本发布与变更日志（语义化版本控制） |
| [../DISCLAIMER.md](../DISCLAIMER.md) | 现行 · 法律 | 原作知识产权与非商业研究免责声明、纯代码与商业资产隔离原则 |

---

## 2. 顶层规划与演进方案（[plans/](plans/README.md)）

存放顶层演进路线图与重大架构重构方案：

- [plans/README.md](plans/README.md) — 方案目录索引（旧 `PLAN.md` 已归档至 [archive/PLAN.md](archive/PLAN.md)，现行 Godot 路线见 [godot/PLAN.md](godot/PLAN.md)）

---

## 3. Godot 运行时与呈现层架构（[godot/](godot/README.md)）

Godot 4.7.2 Mono 架构、视口呈现与运行时交互规范：

- [godot/README.md](godot/README.md) — Godot 重制阶段权威入口与环境基线
- [godot/DECISIONS.md](godot/DECISIONS.md) — 拍板决策集合（D-01..D-126：确定采用纯 C# 确定性事件内核 + GDScript 呈现层）
- [godot/DEVIATIONS.md](godot/DEVIATIONS.md) — 游戏专用补丁与偏离原版清单（`PATCH-01..04`，含开关与回归用例）
- [godot/PLAN.md](godot/PLAN.md) — Godot 阶段总体演进路线与 M0–M5 各阶段退出标准
- [godot/DATA_CONTRACT.md](godot/DATA_CONTRACT.md) — 离线转换数据契约（`programs.json`、`database.json`、`manifest.json`）
- [godot/handoffs/M0_HANDOFF.md](godot/handoffs/M0_HANDOFF.md) — M0 验收交接：环境门限、数据对账与 Oracle 对拍机制
- [godot/handoffs/M1_HANDOFF.md](godot/handoffs/M1_HANDOFF.md) — M1 验收交接：切片运行链、存读档续跑与视口管理
- [godot/handoffs/M5_HANDOFF.md](godot/handoffs/M5_HANDOFF.md) — M5 收口交接：发布包结构、运行时性能与长程 Soak 验证
- [godot/RELEASE.md](godot/RELEASE.md) — 发布与导出说明：构建流程、导出预设与实测记录
- [godot/HOTKEYS.md](godot/HOTKEYS.md) — Windows 桌面版快捷键、窗口倍增、全屏与帧率切换说明
- [godot/LEGACY_RUST_AUDIT.md](godot/LEGACY_RUST_AUDIT.md) — 22 项旧 Rust 实现缺陷防范与 Godot 交互护栏
- [godot/UI_UX_GROUND_TRUTH_SPEC.md](godot/UI_UX_GROUND_TRUTH_SPEC.md) — UI/UX/动效真相规格书：系统字体/窗口/光标/图层/转场硬证据与表现层审计
- [archive/PRE_RELEASE_ORCHESTRATOR_AUDIT.md](archive/PRE_RELEASE_ORCHESTRATOR_AUDIT.md) — **已归档历史证据**：基线 `9f36abb` 的发版前审计；部分问题已被后续决策与门禁关闭，现状以最新审查报告与 `DECISIONS.md` 为准

---

## 4. 核心引擎规范与行为契约（[engine/](engine/README.md)）

收拢底层字节码指令集（Opcode）、二进制格式与游戏子系统权威契约：

- [engine/README.md](engine/README.md) — 核心引擎规范导航索引
- [engine/OPCODE_SPEC.md](engine/OPCODE_SPEC.md) — **WOLF RPG 完整指令集架构总览**
- [engine/FORMAT_SPEC.md](engine/FORMAT_SPEC.md) — `Game.dat`、数据表与 DXArchive 二进制打包格式全景
- [engine/SAVE_SPEC.md](engine/SAVE_SPEC.md) — `.sav` 文件字节结构、变量库哈希、双向无损往返契约
- [engine/TEXT_SPEC.md](engine/TEXT_SPEC.md) — 文本转义标记与展开器行为规范
- [engine/ENGINE_EVENTS.md](engine/ENGINE_EVENTS.md) — 事件调度状态机与并发队列规范
- [engine/TIME_SYSTEM.md](engine/TIME_SYSTEM.md) — 游戏内时间流转与日程作息系统
- [engine/BATTLE.md](engine/BATTLE.md) — 回合制战斗状态机与数值结算规范
- [engine/PARTY_DB.md](engine/PARTY_DB.md) — 角色属性、成长与队伍数据库规范
- [engine/AUDIO.md](engine/AUDIO.md) — BGM/BGS/SE 三轨独立混音与生命周期管理
- [engine/HSCENE.md](engine/HSCENE.md) — 特殊场景多层立绘差分叠加与状态流转契约
- [engine/KEY_INPUT_SPEC.md](engine/KEY_INPUT_SPEC.md) — 按键掩码与硬件输入映射核查

---

## 5. 代码审查与缺陷台账（[reviews/](reviews/README.md)）

系统性代码审查（Code Review）、跨仓库审计与缺陷追踪记录（全量历史报告清单见 **[reviews/README.md](reviews/README.md)**，下方仅保留近期 Top 5）：

- [reviews/README.md](reviews/README.md) — **代码审查台账全量索引**（收录历次完整审查、整改闭环与跨仓库对照报告）
- [reviews/lwsmf_prerelease_full_audit_e3c991e5.md](reviews/lwsmf_prerelease_full_audit_e3c991e5.md) — **现行·整改中**：基线 `e3c991e5` 发版前全量审查与工具链/文档疏通报告（3 P0 / 12 P1 / 11 P2 与全仓死链清单）
- [reviews/lwsmf_final_acceptance_review_b089c073.md](reviews/lwsmf_final_acceptance_review_b089c073.md) — **现行·闭环**：提交 `b089c073`（`D-119`–`D-121`）终审验收（`0 P0 / 1 P1 + 3 P2` 均已在本轮整改闭环，真机 `needs-runtime` 项待侧载/真机实测）
- [reviews/lwsmf_unified_remediation_plan_4faf3892.md](reviews/lwsmf_unified_remediation_plan_4faf3892.md) — **现行·闭环**：基线 `4faf3892` 轨道 A + 轨道 B（T1/T2/T3）统一无冲突整改执行清单（已全部落地，见 `D-119`–`D-121`）
- [reviews/lwsmf_acceptance_review_08ebcba0.md](reviews/lwsmf_acceptance_review_08ebcba0.md) — **现行·闭环**：提交 `08ebcba0` 验收审查与轨道 A（P1-1/P2-1..3）+ 轨道 B（T1–T3）补齐闭环报告（见 `D-120`–`D-121`）
- [reviews/lwsmf_04cb0860_full_review.md](reviews/lwsmf_04cb0860_full_review.md) — **现行·闭环**：提交 `04cb0860`（`D-116`–`D-118`）全量整改审查（`19cba50` / `edb6e90` 已闭环 1 P0 / 4 P1 / 3 P2 / 2 OPT 并通过全量静态与门禁验收）

---

## 6. 里程碑研发交付记录（[milestones/](milestones/README.md)）

攻坚期各里程碑阶段的交付记录与验收证据：

- [milestones/README.md](milestones/README.md) — 里程碑记录总览
- [milestones/M1_CLOSURE.md](milestones/M1_CLOSURE.md) — M1 启动切片收口
- [milestones/M2_SLICE.md](milestones/M2_SLICE.md) — M2 日常循环切片
- [milestones/HANDOFF_M3.md](milestones/HANDOFF_M3.md) 至 [milestones/HANDOFF_M13.md](milestones/HANDOFF_M13.md) — M3 到 M13 各阶段完整运行时交付记录

---

## 7. 资产审计与发布工具链（[release/](release/README.md)）

- [release/README.md](release/README.md) — 资产与工具链导航
- [release/RELEASE_NOTES_0.1.0.md](release/RELEASE_NOTES_0.1.0.md) — **`v0.1.0` 正式发版说明**（玩家侧特性、三端包说明与已知边界）
- [release/SAVE_TRANSFER_GUIDE.md](release/SAVE_TRANSFER_GUIDE.md) — **跨端存档导入导出与局域网扫码传档指南**
- [release/MOBILE_PACKAGING.md](release/MOBILE_PACKAGING.md) — Android / iOS 发包工具链、导出预设、环境体检与 CI 注入指南
- [release/ASSET_AUDIT.md](release/ASSET_AUDIT.md) — 游戏原始素材全景审计与解包规则
- [release/MAP_AUDIT.md](release/MAP_AUDIT.md) — 地图图块与事件热区审计
- [release/TOOLING.md](release/TOOLING.md) — 编译构建、离线转换与自动化脚本设计
- [../converter/README.md](../converter/README.md) — Python 离线数据转换器模块说明与命令行入口
- [../tools/README.md](../tools/README.md) — 构建、测试门禁与多端发包工具链总览

---

## 8. 攻略与逆向研究区（[guide/](guide/README.md) & [research/](research/README.md)）

- [guide/README.md](guide/README.md) — 游戏攻略与百科全书索引
- [research/README.md](research/README.md) — 逆向实验、前置调研与技术底稿（含 50 余份 M6–M13 研究记录）
- [archive/README.md](archive/README.md) — 历史归档区（旧 Rust 规划与早期设计）
- [vendor/](vendor/) — 第三方分析与逆向工具包（WolfDec, WolfSave, WolfTL）
