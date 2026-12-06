# 妹相随 Unity 重制版 1.1.4 逆向刷新与新版参照代码生成

审查日期：2026-12-06　｜　范围：外部逆向工作区 `reverse/`（本仓同级目录）　｜　结论：**已交付**

---

## 1. 背景与问题

`reverse/` 工作区中既有的反编译产物来自**更早的 Unity 测试版** IL2CPP 库，
与 1.1.4 正式版之间已经产生实质性的功能差异，旧产物无法作为当前行为的参照基准。

更关键的是，既有流水线把版本相关偏移**全部硬编码**，换版本即失效：

| 既有脚本 | 硬编码内容 |
| :--- | :--- |
| `work/dump_v39.py` | `.rela.dyn` 区间、4 段 VA→offset 映射、`cgm_base=0x2B47800`、类型区间 `6218..6328` |
| `work/build_ghidra_symbols.py` | `s_Il2CppMetadataRegistration` 地址、类型数组地址与计数、元数据用法槽扫描区间 |
| `work/ghidra_scripts/DecompileWolf.java` | 托管代码段范围 `0x01334ab4..0x013e2500`、13 个 il2cpp 辅助函数地址、输出目录 |
| `work/export_tsv.py` | 硬编码本机绝对路径 |

因此本轮任务不是「重跑一次」，而是**把逆向流水线从「绑定某一版二进制」改写为「内容探测驱动」**，
再用 1.1.4 正式版重新生成参照代码。

---

## 2. 本轮交付物

| 交付物 | 位置（相对工作区） | 说明 |
| :--- | :--- | :--- |
| APK 解包与哈希基线 | `reverse/work/extracted_114/` | 1.1.4 的 `libil2cpp.so` / `global-metadata.dat` / `libgame.so` |
| metadata v39 解析器 | `reverse/tools/il2cpp_v39.py` | ELF 段/重定位/导出符号 + metadata 表读取，偏移全部内容探测 |
| 符号抽取器 | `reverse/tools/il2cpp_symbols.py` | method→VA、类型/方法/字段索引、字符串字面量 |
| Ghidra 导出器 | `reverse/tools/export_ghidra_tsv.py` | `ghidra_symbols.tsv` / `wolf_targets.tsv` / `il2cpp_helpers.tsv` |
| Ghidra 反编译脚本 | `reverse/tools/ghidra_scripts/DecompileAssembly.java` | 泛化版：不再硬编码代码段与辅助函数地址 |
| 端到端流水线 | `reverse/tools/reverse_pipeline.ps1` | 解包 → 符号 → TSV → Ghidra 反编译，一条命令复现 |
| 新版参照代码 | `reverse/work/decompiled_114/` | 1.1.4 的 `Wolf.*` 类伪 C 源码（104 个类文件，约 5.8 MB） |
| 符号与结构索引 | `reverse/work/dump_114/` | `symbols.json` / `symbols_all.json` / `assembly_csharp_map.txt` / `string_literals.txt` |

---

## 3. 关键技术结论

### 3.1 metadata v39 记录布局（内容探测结论）

以下下标均由「同类型方法在方法表中连续」等不变式在真实二进制上探测得到，
而非抄录既有脚本的猜测值：

| 记录 | 字节 | 关键字段下标 |
| :--- | ---: | :--- |
| `TypeDefinition` | 76 | `nameIndex=0`、`namespaceIndex=1`、`fieldStart=5`、`methodStart=6`、`methodCount/propertyCount=13`、`fieldCount/eventCount=14`、`token=18` |
| `MethodDefinition` | 28 | `nameIndex=0`、`declaringType=1`、`returnType=2`、`parameterStart=3`、`token=4`、`flags=5`、`slot/parameterCount=6` |
| `ParameterDefinition` / `FieldDefinition` | 10 | `nameIndex=0` |

**重要修正**：v39 的类型记录中「声明类型」字段指向**运行时类型索引**（`Il2CppType*` 数组下标），
而非 metadata 类型下标；既有脚本把该字段当作 metadata 下标使用，
导致嵌套类型的外层类名被错配到无关类型上。本轮改为：嵌套类型沿用「仅自身名」命名，
与既有产物保持一致，不再输出不可靠的外层前缀。

### 3.2 托管程序集与类型窗口定位

1. **codegen module**：程序集名字符串指针必然带 `R_AARCH64_RELATIVE` 相对重定位 →
   该重定位落点即 `Il2CppCodeGenModule` 首字段 → 读取 `methodPointerCount` 与 `methodPointers`；
   全部 52 个托管程序集均可由此枚举。
2. **类型窗口**：同一程序集的类型在类型表中连续，且方法 token 的 rid 在程序集内自 1 递增 →
   以「窗口内方法 rid 恰好覆盖 `1..N`」为判据唯一定位类型区间。
3. **符号命名**：按各自程序集的类型窗口解析命名空间与类型名，
   避免跨程序集类型索引空间错位（该问题使既有 `symbols_all.json` 中约 1.07 万条命名失真）。

### 3.3 1.1.4 与旧版的功能差异

基础产物哈希（1.1.4）：

| 产物 | 大小 | SHA-256 |
| :--- | ---: | :--- |
| `libil2cpp.so` | 48,955,632 B | `ab603e994accdf8af19bde3deb059c5b047482047ab25493b5b22bde4ced1475` |
| `global-metadata.dat` | 6,622,672 B | `2b24376002779775e9f47bd830fbb5e314f5c4504431a941ed43092e94932ad7` |
| `libgame.so` | 152,448 B | `88c41a7bd8b324cd3c0d0cb7ff2c841869c1bb4461313650c86a61d1a6de415a` |

`libgame.so`（原版 WOLF 引擎原生层）与旧版**逐字节一致**，
因此既有引擎层逆向结论全部继续有效，本轮只需刷新 Unity 侧的 C# 逻辑层。

托管逻辑规模变化：

| 指标 | 旧版 | 1.1.4 | 变化 |
| :--- | ---: | ---: | ---: |
| `Assembly-CSharp` 方法数 | 1,007 | **1,273** | **+266** |
| `Assembly-CSharp` 类型数 | 88 | **104** | **+16** |
| 全程序集可命名方法 | 52,556 | **52,863** | +307 |

1.1.4 新增类（对移植最有价值的一组）：

| 新类 | 关键方法 | 对应移植关注点 |
| :--- | :--- | :--- |
| `Wolf.WolfSaveImport` | `ApplyMvVarMap`、`BackupOverwrite`、`AsArray`、`B64Val` | 跨版本存档导入的变量映射与压缩格式 |
| `Wolf.WolfSaveImportDb` | `Parse`、`Diff`、`DiffType`、`FindDefaultDbPath`、`LoadDefault` | 数据库差异导入路径 |
| `Wolf.WolfFilePicker` | `StartAndroid`、`PollAndroid`、`PickSync`、`CancelPending` | 安卓侧文件选择（对应 `D-109`/`D-116`） |
| `Wolf.WolfCrashTrace` | `Install`、`Feed`、`Write`、`MarkClean` | 崩溃现场留痕与导出 |
| `Wolf.WolfLogExport` | `Apply`、`AutoSave`、`CapturedText`、`AndroidMemoryLine` | 日志/内存快照导出 |

主要既有类的增量（方法数变化）：

| 类 | 变化 | 新增要点 |
| :--- | ---: | :--- |
| `Wolf.WolfEventPlayer` | +89 / −22 | 引导流程、事件播放与 HUD 相关分支大幅重写 |
| `Wolf.WolfPictureLayer` | +38 / −9 | `FormatInline`、`ClearCutinTweens`、`ClearStaleBlackLayers` 等图片层重构 |
| `Wolf.WolfAudio` | +10 / −1 | `ClipBudgetFromEnv`、`ClipBytes`、`ClipInUse`、`Reapply`（音频预算与重放） |
| `Wolf.WolfTextureBank` | +7 | `BuildHeldSet`、`DiagEvicted`、`DiagShort`、`DiagSummary`（纹理持有集与诊断） |
| `Wolf.WolfSavePanel` | +6 | `BuildImportsLine`、`RefreshImportsHint`（导入入口 UI） |
| `Wolf.WolfInterpreter` | +5 / −4 | `PantuFoundCount`、`PantuPercent`、`ResetBand8105Origin`（判定与起源重置） |
| `Wolf.WolfChoicePanel` | +3 | `AlignPriceColumn`、`AlignStockColumn`、`RefitWidth` |
| `Wolf.WolfSave` | +2 | `Delete`、`DetailText` |
| `Wolf.WolfTestBuild` | +2 | `ApplyLogPolicy`、`get_LogsEnabled` |

---

## 4. 校验

1. **旧版二进制回归**：以旧版 `libil2cpp.so` 跑新解析器，
   `Assembly-CSharp` 的 **1,007/1,007 个方法 VA 与命名与既有流水线逐条一致**（0 处差异），
   证明解析器改造未引入偏移回归。
2. **全程序集覆盖**：新解析器给出 52,556 条可命名方法（旧脚本 52,558 条，差 2 条为 `.plt` 邻近符号），
   并修正了旧脚本在非 `Assembly-CSharp` 程序集上的类型错位命名。
3. **1.1.4 自洽性**：1,273 个方法全部取得非零 VA；codegen module 方法数与类型窗口方法数严格相等。
4. **引擎层不变性**：`libgame.so` 哈希与旧版一致。
5. **反编译完备性**：Ghidra 12.2 对 1,273 个方法 **全部反编译成功（ok=1,273 / failed=0）**，
   产出 104 个类文件（约 5.8 MB 伪 C），较旧版产物（46 个文件）多出全部新增类。
6. **运行时语义可读性**：按托管代码中的调用频次自动命名三处高频运行时辅助函数
   （8,697 / 4,355 / 2,576 次调用），伪 C 中呈现为
   `il2cpp_codegen_initialize_runtime_metadata(&DAT_xxx)`、`il2cpp_gc_write_barrier()`、
   `il2cpp_runtime_class_init()`，与旧产物的 `il2cpp_init_metadata(&TypeInfo_*)` 同层级可读。

---

## 5. 对 Godot 移植的影响与后续动作

1. **存档导入/导出**：`Wolf.WolfSaveImport` 与 `Wolf.WolfSaveImportDb` 是 1.1.4 新增的独立导入链路，
   与本仓 `D-109`/`D-116` 的导入管线形成对照，可用于核验 `LegacySaveImporter` / `SaveFormatAdapters`
   的变量映射与数据库差异处理口径。
2. **移动端文件选择**：`Wolf.WolfFilePicker` 的 `StartAndroid`/`PollAndroid` 轮询模型，
   可与 `IosFilePickerBridge` 的轮询式实现互相印证。
3. **行为复核清单**：`WolfEventPlayer` 与 `WolfPictureLayer` 在 1.1.4 中改动量最大，
   需要按新版参照代码复核本仓事件播放与图片层的边界行为（尤其 `WolfPictureLayer` 的
   `ClearStaleBlackLayers` / `FormatInline` 等新分支）。
4. **参照代码使用方式**：`reverse/work/decompiled_114/*.c` 为 Ghidra 伪 C，
   适合核对分支结构与常量，**不可直接编译**；判定语义仍以官方手册与零售字节码为准。
5. **已知局限**：v39 的「元数据用法槽」改用 64 位编码，
   伪 C 中 `il2cpp_codegen_initialize_runtime_metadata(&DAT_xxxxxxxx)` 的类型实参
   暂未还原为 `TypeInfo_*` 类型名（需进一步研究 Unity 6 的 metadata usage 编码），
   不影响控制流、分支与常量判读。

---

## 6. 复现方式

```bash
# 环境变量：GHIDRA_HOME 指向 Ghidra 12.x 安装目录，JAVA_HOME 指向 JDK 25+
cd <reverse 工作区>
powershell -File tools/reverse_pipeline.ps1 -Tag 114
```

流水线四段：

1. `tools/extract_apk.py`：从 APK 解包 IL2CPP 产物；
2. `tools/il2cpp_symbols.py`：抽取方法符号、类型索引与字符串字面量；
3. `tools/export_ghidra_tsv.py`：导出 Ghidra 侧 TSV；
4. `tools/ghidra_scripts/DecompileAssembly.java`：在 Ghidra 工程内标注符号并按类输出伪 C。

后续版本升级只需替换 APK 重跑同一条命令，无需改动任何偏移常量。

