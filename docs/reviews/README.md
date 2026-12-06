# 代码审查与缺陷台账索引（docs/reviews/）

本目录收归工程演进过程中各阶段的系统性代码审查（Code Review）、跨仓库审计（Cross-repo Audit）以及缺陷排查与修复报告。

---

## 1. 现行缺陷排查、性能与审查报告

| 文档 | 审查日期 | 范围与主题 | 关键结论与状态 |
| :--- | :---: | :--- | :--- |
| [unity_114_reverse_refresh_2026_12_06.md](unity_114_reverse_refresh_2026_12_06.md) | 2026-12-06 | **Unity 重制版 1.1.4 逆向参照基线刷新与内容探测式 IL2CPP 流水线** | **已交付**：参照代码基线由早期测试版 IL2CPP 刷新为 1.1.4 正式版（`Assembly-CSharp` 1,007→1,273 方法，新增 `WolfSaveImport`/`WolfFilePicker`/`WolfCrashTrace` 等 5 类），流水线去除全部硬编码偏移并修正 v39 嵌套类名错配，旧版二进制回归 1,007/1,007 逐条一致（见 `D-130`） |
| [lwsmf_p2_1_p2_3_delta_packaging_patch.md](lwsmf_p2_1_p2_3_delta_packaging_patch.md) | 2026-12-06 | **`P2-1` & `P2-3` `WOLFDLT2` 增量保护与三端 `--delta` 打包补丁** | **已落地（`D-129`）**：`pack_media.py` 在重编码前通过 `_collect_existing_delta_protection()` 保护已有 `WOLFDLT2` 引用基图防 `--from-pak` CRC 失配；三端打包脚本、`ios_inject_data.py` 与 `release_tui.py` 全链路接入 `--delta` 并按 `delta=0/1` 隔离共享缓存指纹 |
| [lwsmf_post_release_remediation_2026_12_05.md](lwsmf_post_release_remediation_2026_12_05.md) | 2026-12-05 | **发版后整改清单（基线 `8facbf1c`）闭环报告** | **Wave 1–2 + P2-1 已闭环，P2-2 基本完成**：媒体/版权口径统一、LAN 403 熔断与 `X-Upload-Token`、vendor 与审查编号清理、`ScriptedInput` 语义解耦、7 份零售 `.sav` 基线、游戏专用补丁清单、C# 无商业数据单测、Rust workspace 归档至 `rust-oracle`、`LanSaveUploadServer` 与 `PlayOverlays` 模块化拆分；仅剩历史 review 归档 |
| [playtime_seconds_and_save1_label_fix_2026_12_05.md](playtime_seconds_and_save1_label_fix_2026_12_05.md) | 2026-12-05 | **WOLF 游玩时长秒/帧换算与 CE94 `save1自动存档` 精确对齐** | **目标门禁通过**：`SaveData09..12` 原始秒值验证 60× 缩小时长根因；导入/导出按秒对称换算；`save1` 从 `(48,86)` 精确对齐 `(70,105)`，覆盖 `relative` 与 Move 分支；`SaveImportTest`、`PictureStateTest` 312/314 全绿；全量门禁两项失败已定位为本机 `SaveData01.sav` 被真实进度覆盖，远端 CI #92 为成功 |
| [lwsmf_prerelease_full_audit_e3c991e5.md](lwsmf_prerelease_full_audit_e3c991e5.md) | 2026-12-03 | **基线 `e3c991e5` 发版前全量审查与工具链/文档疏通报告** | **正在整改**：覆盖核心 VM/呈现/工具链/CI/283 份文档，检出 3 P0、12 P1（含 `save1自动存档`）、11 P2 与 72 处文档死链 |
| [lwsmf_final_acceptance_review_b089c073.md](lwsmf_final_acceptance_review_b089c073.md) | 2026-12-03 | **提交 `b089c073`（`D-119`–`D-121`）终审验收与整改报告** | **已闭环**：检出的 `0 P0 / 1 P1 + 3 P2`（Android Sharesheet UUID 子目录保名与递归清理、导出并发单飞守卫、Android LAN IP 预热/锁幂等与 iOS TN3179 全广播网卡探测）均已在本轮整改并通过全量静态与门禁验收；真机 `needs-runtime` 项待侧载实测 |
| [lwsmf_unified_remediation_plan_4faf3892.md](lwsmf_unified_remediation_plan_4faf3892.md) | 2026-12-03 | **基线 `4faf3892` 轨道 A + 轨道 B 统一无冲突整改执行清单** | **已闭环（`D-119`–`D-121`）**：结合跨端 Deep Research 调研落地轨道 A（4 项游戏内修复）与轨道 B（T1/T2/T3 局域网传档可靠连接、Android 独立 FileProvider 双轨导出/去包名降级、iOS TN3179 触发）全量整改并过门禁 |
| [lwsmf_acceptance_review_08ebcba0.md](lwsmf_acceptance_review_08ebcba0.md) | 2026-12-03 | **提交 `08ebcba0` 整改验收审查报告（轨道 A / 轨道 B）** | **已闭环（见 `D-120`/`D-121`）**：补齐轨道 A `ImportHboxBundleToSaveDir` `>32` 槽过滤（P1-1）、多跳过提示合并（P2-1）、拖拽按钮焦点释放（P2-2）、文档台账同步（P2-3）及轨道 B（T1–T3）全部交付物 |
| [lwsmf_ingame_bugs_and_sysnet_research_brief.md](lwsmf_ingame_bugs_and_sysnet_research_brief.md) | 2026-12-03 | **基线 `edb6e906` 实机 4 项游戏内 Bug 审查与系统/网络 Deep Research 调研清单** | **已全项转化闭环**：第一部分轨道 A 4 项游戏内修复已落盘 `D-119`；第二部分系统/网络专题经 Deep Research 转化为 `lwsmf_unified_remediation_plan_4faf3892.md` 轨道 B 方案并已落盘 `D-120` / `D-121` |
| [lwsmf_04cb0860_full_review.md](lwsmf_04cb0860_full_review.md) | 2026-12-02 | **提交 `04cb0860`（`D-116`–`D-118`）全量整改审查报告** | **已闭环（`19cba50` / `edb6e90`）**：全项完成 1 P0（跨端符号链接规范路径）、4 P1（Android API 24 纯 `File`、BAL 可见性守卫、Slow-Loris 超时、三端统一 4 字节 ZIP 魔数）、3 P2（`pbxproj` 幂等注册、引号感知分号文件名、`ImportPipelineSecurityTest` 回归）与 2 优化整改，通过全量静态与双模式门禁验收 |
| [lwsmf_unified_roadmap_decisions_and_import_plan.md](lwsmf_unified_roadmap_decisions_and_import_plan.md) | 2026-12-02 | **历史决策清算、iOS 原生修复与跨端导入 / 去 SAF 统一规划总报告** | **已落地（`D-116`–`D-118`）**：完成 `D-01`–`D-115` 12 项历史口径清算、iOS `NativeLibrary.GetMainProgramHandle()` 显式解析与禁 `FileDialog` 回退、跨端 Staging 沙盒与局域网扫码上传及 Android Godot v2 插件方案 |
| [lwsmf_38f2d3bf_acceptance_review.md](lwsmf_38f2d3bf_acceptance_review.md) | 2026-12-01 | **提交 `38f2d3bf`（`D-115`）全量验收二审报告** | **验收通过（PASS）**：14/14 P1、17/17 P2 与 6/6 优化建议全项落位，0 新引入缺陷，全部 `D-01..D-115` 红线完好；顺手补齐 `VmController._delayedPictures` 上限保护 |
| [lwsmf_8fd768c8_full_static_review.md](lwsmf_8fd768c8_full_static_review.md) | 2026-12-01 | **基线 `8fd768c8`（`D-114`）全量静态代码审查与根治方案** | 全部历史红线零回归；全量收口 14 项 P1、17 项 P2 与 6 项优化（覆盖 Core CS、Bridge/iOS、GDScript 与 Rust 引擎解析器），4 组 C# 构建、Rust `fmt`/`clippy`/单测、Oracle 100% 一致与 OpenGL3 严格性能门禁全绿（见 D-115） |
| [lwsmf_d7158c40_rng_and_random_events_audit.md](lwsmf_d7158c40_rng_and_random_events_audit.md) | 2026-12-01 | **基线 `d7158c40` 随机数与随机事件审计与整改方案** | 落地实机读档高精度时钟 RNG 重播（覆盖全事件 SL 与零值导入档不锁死 `seed=1`、回滚/无头保持确定性）及 `op121` 批量范围每格独立掷骰，4 组构建、Oracle 100% 一致与单测全绿（见 D-114） |
| [lwsmf_0c694b10_acceptance_and_review.md](lwsmf_0c694b10_acceptance_and_review.md) | 2026-12-01 | **提交 `0c694b10`（`D-112`）全面验收与增量深度审查** | 全部历史红线零冲突通过；全量收口 1 项新 P0（iOS 后台拷贝 `detached` 误杀）、15 项 P1 与 11 项 P2，通过 4 组 C# 编译、Oracle 100% 一致、OpenGL3 严格性能门禁与 66 项工具链单测（见 D-113） |
| [ios_custom_template_slot_fix_2026_11_30.md](ios_custom_template_slot_fix_2026_11_30.md) | 2026-11-30 | **iOS 定制模板相机槽位误注入修复与模板生成** | 收窄 `ios.zip` 主引擎注入条件并强制恰好命中一个条目；新增 CI 结构门禁与回归测试，生成 `198,141,201 B` 模板，并将 iOS 引擎壳缩至 `22,891,997 B` |
| [lwsmf_4eeca0f7_deep_review_and_packager_upgrade.md](lwsmf_4eeca0f7_deep_review_and_packager_upgrade.md) | 2026-11-30 | **基线 `4eeca0f7` 全仓深度代码审查与 `release_packager` 升级方案** | 完成历史冲突核验与全量收口（11 P0 / 22 P1 / 28 P2 及 `toolchain_env.py`/`release_tui.py`/`release_packager.bat` 升级），通过三端编译、Oracle 100% 一致、核心与 GDScript 回归及 65 项工具单测（见 D-112） |
| [ios_build_fix_and_custom_template_review_81d01390_2026_11_30.md](ios_build_fix_and_custom_template_review_81d01390_2026_11_30.md) | 2026-11-30 | **iOS 构建报错根因定位与 Mono iOS 定制模板方案审查** | 移除 `Lwsmf.csproj` iOS `<DirectPInvoke>` 恢复动态 `dlsym` 解析；失败时转储 `msbuild_log.txt` 并软链 `~/.dotnet`；Windows 定制模板烟测补齐临时 `Lwsmf.sln`；`ios-unsigned.yml` 按需复用定制模板缓存（见 D-111） |
| [consolidated_audit_and_fix_plan_db8d6491_2026_11_30.md](consolidated_audit_and_fix_plan_db8d6491_2026_11_30.md) | 2026-11-30 | **`db8d6491` 验收复审与多端深度优化统一整改** | 收口 2 P0 / 7 P1 / 9 P2（iOS 桥接实例调用与 AOT 符号保护、防重入、零分配轮询、分级 GC、`ReadAudioStream`、`AssetDB` 真实像素记账与 BGM 2 槽缓存、iOS 15 `UTType`/安全区、Android `ACCESS_USERDATA`、长按震动与提示卡、Windows CI 同步等，见 D-110） |
| [review_c571da01_and_ios_ux_fix_plan_2026_11_30.md](review_c571da01_and_ios_ux_fix_plan_2026_11_30.md) | 2026-11-30 | **`c571da01` 审阅收口与三项移动端/iOS 新需求整改** | 收口 FIX-1..3 与 REV-1..4（iOS 后台停绘/`TrimManagedMemory`、原生 `UIDocumentPickerViewController` 静态库桥接、选项页触控滑动取反、Win/Android 冷导入与 HBOX 事务/编解码加固，见 D-109） |
| [ios_ci_cold_import_and_github_retry_fix_2026_11_29.md](ios_ci_cold_import_and_github_retry_fix_2026_11_29.md) | 2026-11-29 | **iOS CI 冷导入与 GitHub 拉取重试修复** | 定位 `VmController` 冷导入失败源于干净 CI 缺少 Debug 程序集，补齐 Release+Debug 双构建；GitHub `IncompleteRead`/超时/5xx 增加有限重试与下载长度校验 |
| [ios_gray_screen_ux_and_multiversion_save_plan_2026_11_29.md](ios_gray_screen_ux_and_multiversion_save_plan_2026_11_29.md) | 2026-11-29 | **基线 `a724ec00` iOS 灰屏调查、视觉/触控优化与多版本存档兼容规划** | 收口文字描边/行距基线、移动端战斗两段与长按增强、Steam/DLsite/HBOX 多版本存档架构与两按钮导入导出向导（见 D-108） |
| [full_static_audit_and_remediation_1588a2b2_2026_11_28.md](full_static_audit_and_remediation_1588a2b2_2026_11_28.md) | 2026-11-28 | **基线 `1588a2b2` 全量代码静态审查与架构/性能/三端体验整改** | 完成核心层与表现层模块化拆分、跨语言打包查询优化、Android CI Swappy 修复及三端稳定性收口（见 D-106） |
| [review_3ac33312_ci_and_ux_fix_plan_2026_11_28.md](review_3ac33312_ci_and_ux_fix_plan_2026_11_28.md) | 2026-11-28 | **基线 `3ac33312` 构建报错与 4 项体验问题根因分析及修复方案** | 修复 Android 模板 CI `sdkmanager`、op160 转场黑屏、UI 染色区间白名单、可见槽位不归零重绘与移动端战斗两段触控（见 D-105） |
| [review_dfc5e89c_conflict_free_fix_plan_2026_11_28.md](review_dfc5e89c_conflict_free_fix_plan_2026_11_28.md) | 2026-11-28 | **Commit `dfc5e89c` 增量 Review 与无冲突修复方案** | 逐条核实并无冲突收口 7 P1 / 10 P2 / 5 P3（启动遮罩输入/帧阻塞、存档 ZIP 大小写规范化、旧档 `mds1Count` OOM 守卫、`Sys24` 损坏档回退、`WindowIcons` 句柄安全、CI Pillow/venv、密钥脱敏、`ChoiceWindow` 底部防撞与描边、`_slots_in_span`、热键迁移、`MapEventSelfVars` 回写等），补齐三端单测并通过门禁校验 |
| [asset_animation_audit_2026_11_27.md](asset_animation_audit_2026_11_27.md) | 2026-11-27 | **原版素材出现／消失动画审计与 `150 Picture` 语义修复** | 从零售字节码、官方手册、`Game.exe` 反汇编与解析器确认 `Show/Move/Erase/Delay Reset`、`Process Time`、`Delay`、`Angle` 语义；修复按 picture ID 的延迟队列、范围取消、占用槽 Show 与旋转，`PICTURE_STATE_TEST_OK checks=236`，并记录 CE270 消息路径等残余（见 D-102/D-104） |
| [godot_8_issues_conflict_free_fix_report.md](godot_8_issues_conflict_free_fix_report.md) | 2026-11-27 | **8 项边缘问题根因重构方案（G-01..G-08）** | 收敛为 `TextStyleEngine`、`TouchSession` 状态机、`AssetDB` 内存策略、`Instance.SelfBankPolicy`/`CoreRuntimeConfig` 与只读 `SaveAuditReport` 五项架构重构，已分批落地并通过全量双模式与 Oracle 校验（见 D-99） |
| [lwsmf_mobile_4issues_remediation_2026_11_26.md](lwsmf_mobile_4issues_remediation_2026_11_26.md) | 2026-11-26 | **移动端四项交互问题核查与修复闭环报告** | 实证核查并闭环修复 MOB-01..04（长按学技能、`emulate_mouse_from_touch` 守卫卡死、重复 `CE325` 立绘闪烁、一般选项框垂直居中），双模式 38 项门禁全绿 |
| [lwsmf_mobile_4issues_diagnosis_and_fix_plan.md](lwsmf_mobile_4issues_diagnosis_and_fix_plan.md) | 2026-11-26 | **LWSMF 移动端四项交互问题定位与修复方案** | 定位移动端长按学技能失效、睡觉取消偶发无反应、取消互动立绘位置跳变与一般选项框偏高 4 项问题 |
| [full_project_audit_2026_11_25.md](full_project_audit_2026_11_25.md) | 2026-11-25 | **Godot Debug 启动修复、存档可点击翻页箭头与全项目审计闭环报告** | 修复 `_window_icons`/NUL/`MediaPakReader.Read` 阻塞；落地 `12004`/`12005` 翻页箭头点击/触控/悬停交互；完成 C#/GDScript/打包/CI/Rust 隐私与合规审计，双模式 38 项门禁全绿（见 D-93） |
| [deep_audit_8e0a98d1_remediation_2026_11_24.md](deep_audit_8e0a98d1_remediation_2026_11_24.md) | 2026-11-24 | **`8e0a98d1` 三端深度审查与架构级修复闭环报告** | 全部 5 P0、12 P1–P3 与专项 1–3 收口落地；AOT 零反射构建、双模式 38 项门禁、Rust `wolf-save` 字节校验与工具链单测全绿（见 D-88..D-90） |
| [deep_audit_8e0a98d1_and_arch_fix_plan_2026_11_24.md](deep_audit_8e0a98d1_and_arch_fix_plan_2026_11_24.md) | 2026-11-24 | **LWSMF Remake（`8e0a98d1`）三端全面静态代码审查与架构级修复方案** | 定位 5 P0、12 P1–P3 及菜单定位、原版 `.sav` 双向导出、三端 Boot Splash 替换 3 项专项方案与 6 条防回归红线 |
| [review_614c6cb_and_perf_size_plan_2026_11_23.md](review_614c6cb_and_perf_size_plan_2026_11_23.md) | 2026-11-23 | **Commit `614c6cb` 审阅与发包体积/性能优化规划** | 制定 Android/iOS 裁剪、Brotli 压缩与 Mono 静态库剥离方案，推进移动端包体精简（见 D-85） |
| [lwsmf_perf_and_multiplatform_size_guide.md](lwsmf_perf_and_multiplatform_size_guide.md) | 2026-11-23 | **全平台运行时性能与素材包体压缩指南** | 统一桌面与移动端内存驻留预算、纹理压缩格式与无损音频存储规范 |
| [lwsmf_bgm_source_audit_2026_11_23.md](lwsmf_bgm_source_audit_2026_11_23.md) | 2026-11-23 | **已解包媒体库 183 个音频文件的音源事实核查与替换可行性审查** | 源站上限 320 kbps MP3 低于零售版多数曲目的 380–465 kbps Vorbis，**盲目替换反而降级**；仅 `BGM/yuuyake.mp3` 一例确认可升级；原检索指南勘误 |
| [review_030ee81f_remediation_2026_11_23.md](review_030ee81f_remediation_2026_11_23.md) | 2026-11-23 | **`030ee81f` 审阅缺陷与全端 UX/资产一致性修复闭环报告** | 完成 UX-1~UX-5 与 REV-1~REV-6 闭环，锁定并修复 `SystemFile/charicon.png` 剪枝导致的存档 SD 变形，双模式门禁与单测全绿（见 D-86） |
| [review_030ee81f_and_ux_fix_plan_2026_11_23.md](review_030ee81f_and_ux_fix_plan_2026_11_23.md) | 2026-11-23 | **LWSMF Remake（`030ee81f`）审阅缺陷与全端 / 移动端 UI·UX 修复方案** | 汇总选项框居中、菜单按钮、双击空白取消、移动端 SD 变形排查、跨端资产一致性及 REV-1~REV-6 修复方案 |
| [save_ui_font_and_gauge_remediation_2026_11_23.md](save_ui_font_and_gauge_remediation_2026_11_23.md) | 2026-11-23 | **存档界面 `CSelf600`、弹窗重构、自动存档、字体与进度条对齐修复报告** | 闭环修复 S-01..S-08 全部 8 项问题，新增 C#/GDScript 回归单测并通过双模式门禁（见 D-84） |
| [save_ui_font_and_gauge_diagnosis_2026_11_23.md](save_ui_font_and_gauge_diagnosis_2026_11_23.md) | 2026-11-23 | **Commit `78c4e49a` 存档界面异常、自动存档、字体清晰度与格子进度条错位根因报告** | 定位 `CSelf600` 偏移、1 帧脉冲打空、`Esc` 穿透、`Phase` 守卫、HiDPI 字体与 `■`/`□` 左漂 8 项根因 |
| [acceptance_audit_89fc8f5_remediation_2026_11_23.md](acceptance_audit_89fc8f5_remediation_2026_11_23.md) | 2026-11-23 | **`89fc8f5` 验收审查问题收口与回归验证报告** | 完成 6 项新增 P1、14 项 P2、12 项 P3 与残余项修复，记录 P1-6/P2-11 保留原设计依据，双模式门禁全绿 |
| [acceptance_audit_89fc8f5_2026_11_23.md](acceptance_audit_89fc8f5_2026_11_23.md) | 2026-11-23 | **Commit `89fc8f5` 整改验收与增量回归审查报告** | 复核 67 项基线（59 全通过 / 7 部分 / 1 未通过）并提出 32 项增量改进清单 |
| [input_consumption_and_full_audit_3a89a8a.md](input_consumption_and_full_audit_3a89a8a.md) | 2026-11-22 | **Commit `3a89a8a` 输入判定、触控取消与全量审查** | 修复非选项区域触控双击取消判定，消除误消费与无操作吞噬 |
| [deadlock_and_stall_audit_2026_11_22.md](deadlock_and_stall_audit_2026_11_22.md) | 2026-11-22 | **死锁与执行挂起深度排查报告** | 审查事件并行队列死锁与信号锁死风险，完善看门狗与超时自愈机制 |
| [hd_upscale_pilot_2026_11_22.md](hd_upscale_pilot_2026_11_22.md) | 2026-11-22 | **HD 高清素材放大重采样实验报告** | 评估 2x/4x 神经超分与双三次滤波对像素立绘的呈现保真度 |
| [sister_ux_multiplatform_adaptation_2026_11_22.md](sister_ux_multiplatform_adaptation_2026_11_22.md) | 2026-11-22 | **姊妹作交互优化与多平台适配落地报告** | 落地移动端零拷贝与分级缓存、iOS 路径/退出合规、触控手势与 7 级返回、跨端互导与 PE 本地化（见 D-83） |
| [full_static_audit_59268ac_remediation_2026_11_22.md](full_static_audit_59268ac_remediation_2026_11_22.md) | 2026-11-22 | **`59268ac` 全量静态审查 67 项缺陷修复闭环报告** | 4 P0 / 24 P1 / 26 P2 / 13 P3 收口，无头 38 项与 OpenGL3 双门禁全绿（见 D-82） |
| [full_static_audit_59268ac_2026_11_22.md](full_static_audit_59268ac_2026_11_22.md) | 2026-11-22 | **Commit `59268ac` 全仓库静态代码审查报告** | 识别 4 P0 / 24 P1 / 26 P2 / 13 P3 缺陷与 D-01～D-08 残余缺口 |
| [pipeline_completion_and_next_processes_2026_11_22.md](pipeline_completion_and_next_processes_2026_11_22.md) | 2026-11-22 | **8 条底层管线验收总评与防回归工程流程落地** | 闭环验收 RES-01..03，建立跨平台测试与持续集成防退化规范（见 D-74） |
| [pipeline_overhaul_work_order_2026_11_22.md](pipeline_overhaul_work_order_2026_11_22.md) | 2026-11-22 | **8 条底层管线分阶段排雷施工单** | 规划音频、输入、图层与存档等 8 条核心管道的系统性重构步骤（见 D-73） |
| [live_play_root_cause_diagnosis_2026_11_22.md](live_play_root_cause_diagnosis_2026_11_22.md) | 2026-11-22 | **实机体验 7 项核心缺陷根因定位与修复** | 修复转场穿透、文本延迟、图层撕裂与按键冲突，通过 OpenGL3 实测（见 D-72 / D-73） |
| [consolidated_audit_report_2026_11_21.md](consolidated_audit_report_2026_11_21.md) | 2026-11-21 | **`c61d762` 统一核验、深度摸排与 CI 诊断** | 核验 `c61d762` 落地情况，定位并收口 1 项 P1 串态 + 7 项 P2 缺陷以及 Rust `fmt`/CI 问题（详见 D-71） |
| [lwsmf_8fa1189_audit_remediation_2026_11_21.md](lwsmf_8fa1189_audit_remediation_2026_11_21.md) | 2026-11-21 | **两份 `8fa1189` 游玩/UI 审计的逐项修复闭环** | P0/P1/P2 均已落到代码、数据语义或测试；`101+102` 同屏、`124` 缩放字段、Tips 点击穿透核对完成 |
| [release_gate_verification_2026_11_21.md](release_gate_verification_2026_11_21.md) | 2026-11-21 | **基线 `8fa1189` 的修复与无头 38 项门禁验证** | Release 构建 0 警告/0 错误；无头门禁 38/38；418 夹具 2461/2461；主路线 149655/149655 |
| [m4_oracle_refresh_2026_11_21.md](m4_oracle_refresh_2026_11_21.md) | 2026-11-21 | **M4 Oracle 夹具刷新（历史快照）** | 记录 990,102 步 Oracle trace 刷新全量匹配 |
| [deepseek_retail_mechanism_audit_2026_11_20.md](deepseek_retail_mechanism_audit_2026_11_20.md) | 2026-11-20 | **标题机制、全新封面、字体回退综合核查** | “开始咯”不调用 CE14；全新三段封面分别为 `title01` / `TitleGraphic`；Lolita 覆盖出货文本 |
| [deepseek_title_newgame_interaction_2026_11_20.md](deepseek_title_newgame_interaction_2026_11_20.md) | 2026-11-20 | **CE42/CE43 点击链路与 Map003 时序** | CE42 新游戏分支无存档钩子；CE43 仅绘制/高亮；Map003 两段 `180[50]` 是数据脚本节奏 |
| [deepseek_title_graphics_fresh_state_2026_11_20.md](deepseek_title_graphics_fresh_state_2026_11_20.md) | 2026-11-20 | **全新 V300/V499/V503/V550 分支与封面** | TitleMap 显示 `title01`，CE42 菜单显示 `TitleGraphic.jpg`，Map003 过渡显示 `TitleGraphic.png` |
| [deepseek_font_fallback_chain_2026_11_20.md](deepseek_font_fallback_chain_2026_11_20.md) | 2026-11-20 | **Lolita/DxLib/GDI 字体回退链** | 四个字体槽均为 `LOLITA`；出货文本与 GB2312 均无缺字；人为缺字为 tofu，无配置中文替代字体 |
| [bug_inspection_report_2026_11_20.md](bug_inspection_report_2026_11_20.md) | 2026-11-20 | **右键点击失效、游戏素材缺失、文本解析内部代号泄露** | 定位 InputRouter 掩码与锁存缺陷、media.pak 前作素材引用问题、ChoiceWindow 裸绘等 8 项缺陷 |
| [bug_fix_and_gate_opt_2026_11_20.md](bug_fix_and_gate_opt_2026_11_20.md) | 2026-11-20 | **输入/文本/VM 修复、Oracle 同步与门禁并行加速** | 修复 GameRoot 鼠标拦截、Opcode 122/140 与会话残留状态，重生成 3 份 Oracle 夹具并加速门禁 |
| [lwsmf_title_input_and_deep_audit_report.md](lwsmf_title_input_and_deep_audit_report.md) | 2026-11-20 | **标题交互、输入路由与全量字节码审计** | 梳理标题界面多模态输入（鼠标、触控、按键）与底层字节码的映射逻辑 |
| [imoto_life_5dd6956_review_and_ux_report.md](imoto_life_5dd6956_review_and_ux_report.md) | 2026-11-19 | **Commit `5dd6956` 表现层与交互审查** | 审查立绘图层层级（z=60 转场叠加）、色调/Alpha 与负缩放镜像表现 |
| [imoto_life_deep_audit_report_a5b356d9.md](imoto_life_deep_audit_report_a5b356d9.md) | 2026-11-19 | **Commit `a5b356d9` 核心字节码深层审计** | 静态排查 RunCondition=2 循环等待、Opcode 176/211/125/151 高危调用 |
| [imoto_life_phase2_3_fix_plan.md](imoto_life_phase2_3_fix_plan.md) | 2026-11-19 | **Phase 2 & Phase 3 缺陷整改实施方案** | 确定 AutoEvents 边沿触发、176 循环头与 211 预约队列的规范实现方案 |

---

## 2. 里程碑阶段性代码审查报告

| 文档 | 对应里程碑/轮次 | 主题与核心审查内容 |
| :--- | :---: | :--- |
| [m5_round12_review_2026_11_19.md](m5_round12_review_2026_11_19.md) | M5 · Round 12 | 发布前夕全景审查、转换引导与运行时收口验证 |
| [m4_round11_review_2026_11_18.md](m4_round11_review_2026_11_18.md) | M4 · Round 11 | 对齐 Oracle、长程 Soak 稳定性与主循环回归 |
| [m2w4_round5_repo_review_2026_11_15.md](m2w4_round5_repo_review_2026_11_15.md) | M2W4 · Round 5 | 仓库级代码整洁度、跨模块依赖与资产清单审计 |
| [m2w4_round4_review_2026_11_15.md](m2w4_round4_review_2026_11_15.md) | M2W4 · Round 4 | 状态机流转、事件调度与变量库无损往返深度比对 |
| [m2w2_round3_review_2026_11_14.md](m2w2_round3_review_2026_11_14.md) | M2W2 · Round 3 | 日常日程闭环、NPC 移动交互与地图切换 |
| [m1_auditfix_round2_review_2026_11_14.md](m1_auditfix_round2_review_2026_11_14.md) | M1 · Round 2 | M1 启动切片缺陷修复专项回归 |
| [m1_audit_and_m2_plan_2026_11_14.md](m1_audit_and_m2_plan_2026_11_14.md) | M1 / M2 | M1 阶段收口审计与 M2 推进规划 |

---

## 3. 跨仓库对照、前置架构与专题研究

| 文档 | 对照标的 | 核心内容 |
| :--- | :---: | :--- |
| [imoto_life_title_and_layout_audit_report.md](imoto_life_title_and_layout_audit_report.md) | 姊妹作《妹！生活》 | 标题界面、窗口布局、字体排版像素对齐审计 |
| [imoto_life_cross_repo_audit_checklist.md](imoto_life_cross_repo_audit_checklist.md) | 跨工程协同 | 核心架构、字节码解析器、输入层设计清单对比 |
| [imoto_life_c553d04_review_and_roadmap.md](imoto_life_c553d04_review_and_roadmap.md) | 提交 c553d04 对齐 | 跨项目路线图对齐与设计借鉴 |
| [lwsmf_multiplatform_packaging_checklist.md](lwsmf_multiplatform_packaging_checklist.md) | 多端打包发布 | Windows/Android/iOS 多平台资产导出核验清单 |

---

## 4. 历史保留与闭环对照

| 文档 | 状态 | 说明 |
| :--- | :---: | :--- |
| [../archive/lwsmf_orchestrator_pre_release_tasklist.md](../archive/lwsmf_orchestrator_pre_release_tasklist.md) | 已归档 | 仅保留为 [PRE_RELEASE_ORCHESTRATOR_AUDIT.md](../archive/PRE_RELEASE_ORCHESTRATOR_AUDIT.md) 的任务清单出处；不再作为执行依据 |
