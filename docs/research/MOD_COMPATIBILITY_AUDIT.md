# LWSMF 原版 Mod 运行机制与三端原生兼容调研报告

- **调研基线**：本地仓库 `godot/`（Godot 4.7.2 Mono 纯 C# 内核 + GDScript 呈现层）、`converter/`、`work/all/`（Steam + DLC v2.03 解包基线）
- **调研对象**：
  1. `FFFox Mod 1.7.1 (With Hotfix)`（大型玩法/剧情/多语言/立绘扩展 Mod）
  2. `FFFox Modular Languageset`（模块化多语言扩展模板与 ZH/KO/TH-VI 翻译包）
  3. `妹幻想Daseson上色轻量版MOD v0.90C For DLC`（全彩上色与多发色资产包）
- **调研约束**：全流程只读静态分析与离线解码校验，未执行未知 `.exe`，未修改 `godot/`、`tools/`、`converter/` 源码，报告已脱敏（无本机绝对路径与用户名）。

---

## 一、三款 Mod 画像总表

| 维度 | `FFFox Mod 1.7.1 (With Hotfix)` | `FFFox Modular Languageset` | `妹幻想Daseson上色轻量版MOD v0.90C For DLC` |
| :--- | :--- | :--- | :--- |
| **交付载体** | 散文件目录（`Data/` + `Kagura Compatible Patch Inside/Data/`） | 散文件模板目录 + 根 `BasicData.wolf` + 3 个 `.zip` 语言包 + `.ttf` + 说明文件 | 7z SFX 自解压 `.exe`（589,966 B PE 壳 + `;!@Install@!UTF-8!` + 342,055,236 B `.7z` 载荷） |
| **总规模** | 22,458 文件 / 338,535,120 B（含 Kagura 补丁与说明文档） | 10,114 文件 + 3 个 `.zip` / 27,253,764 B（压缩态） | 内部 `data/` 解压后 6,871 文件 / 480,379,142 B |
| **二进制补丁（`.exe`/`.dll`）** | **无**（纯数据与媒体层） | **无**（纯数据与字体/文本层） | **无**（SFX 解压壳外无任何可执行体/DLL） |
| **是否触及 `.wolf`** | **是**：`Data/BasicData.wolf`、`Data/MapData.wolf`、`Kagura.../BasicData.wolf` | **是**：根 `BasicData.wolf` 及 3 个 `.zip` 内各含完整 `BasicData.wolf` | **否** |
| **是否触及 `.dat`/`.mps`** | **是**（打包于上述 `.wolf` 内：600 个 CE、9 张 `.mps`、3 个 DB、`TileSetData.dat`、`Game.dat`） | **是**（打包于 `BasicData.wolf` 内：主要改 `Game.dat` 字体声明，部分包内含 `CommonEvent.dat`） | **否**（仅有 1 个 `desktop.ini` 与 3,001 个 `Hair/Japanese/` 残留 `.txt`） |
| **美术/音频/字体改动** | 2,408 PNG + 462 JPG + 19,571 `.txt` + 12 音频 + `07やさしさゴシックボールド.ttf` | 312 PNG + 8 JPG + 9,787 `.txt` + `Lolita.ttf`/`Maplestory Light.ttf`/`NotoSansThai...ttf` | 2,766 PNG + 1,103 JPG（1,638 常规 + 2,231 `Hair/`） |
| **三端跨端可行性评级** | **A 级（纯数据可跨端，需补 VM 文件读取/目录判定/Opcode 402）** | **A 级（纯数据可跨端，需解耦 `UiSkin` 字体名硬编码与 `0x4E2D` 校验）** | **A 级（1:1 纯媒体覆盖可跨端，需留意 iOS 64 MiB 缓存及桌面 HD 优先级）** |

---

## 二、Mod 交付形态与 `.wolf` 归档核对

### 2.1 文件类型与目录分布

1. **`FFFox Mod 1.7.1 (With Hotfix)`**
   - 顶层：`Data/`（22,080 文件，304,429,669 B）、`Kagura Compatible Patch Inside/Data/`（374 文件，33,378,246 B）、说明文档（`FFFox Mod.txt`、`Installation Instructions.pdf`、`DLC Guide.png`）。
   - 核心扩展名分布：`.png` 2,408 个（243.15 MB）、`.jpg` 462 个（82.28 MB）、`.txt` 19,571 个（1.09 MB，主要是 `English/` 10,151 与 `Japanese/` 10,058 的台词文本片段）、`.wolf` 3 个（4.39 MB）、`.ttf` 1 个（`07やさしさゴシックボールド.ttf`，2.36 MB）、`.ogg`/`.wav`/`.mp3` 12 个（4.77 MB）。
   - `Kagura Compatible Patch Inside/Data/`：含 `BasicData.wolf`、`Kitsune/FFFox 1.7.1.png`、`BGM/`（2）、`SE/`（9）、`Picture/`（30）、`cg/`（14）、`hscene/`（317）。其中 **372 个媒体文件已存在于本仓库 Steam + DLC v2.03 基线 `work/all/`**，仅 `BasicData.wolf` 与 `Kitsune/FFFox 1.7.1.png` 为 Mod 新增。

2. **`FFFox Modular Languageset`**
   - 顶层：`-Your Language Pack's Name Here-/`（10,106 文件 / 10.20 MB，内含 `story.ini`、约 9,787 个待翻译 `.txt` 及 `cg/`、`hscene/`、`hword/` 本地化图片）、`BasicData.wolf`、`NotoSansThai-VariableFont_wdth,wght.ttf`、`Alingual Instructions.pdf`、两个 0 字节命名指引文件（`Languageset 1, 2, or 3.txt`、`Spanish, Chinese, Korean, Thai, French, Russian, or German.txt`）。
   - 3 个语言压缩包（每包均包含 1 个 `BasicData.wolf` + 1 个 `.ttf`）：
     - `Data (Chinese Translations).zip`：`BasicData.wolf` + `Lolita.ttf`（11,949,844 B，与 `work/all/Lolita.ttf` 同大小）
     - `Data (Korean Translations).zip`：`BasicData.wolf` + `Maplestory Light.ttf`（1,357,656 B）
     - `Data (Thai and Vietnamese Translations).zip`：`BasicData.wolf` + `NotoSansThai-VariableFont_wdth,wght.ttf`（217,004 B）

3. **`妹幻想Daseson上色轻量版MOD v0.90C For DLC.exe`**
   - 7z SFX 结构：`[0..588803)` PE 自解压器 stub，`[588803..589966)` `;!@Install@!UTF-8!` 配置（`InstallPath="%%S"`），`[589966..EOF)` 标准 `.7z` 流（342,055,236 B）。
   - 内部 `data/`：`.png` 2,766 个（288.66 MB）、`.jpg` 1,103 个（191.53 MB）、`.txt` 3,001 个（195,961 B，位于 `data/Hair/Japanese/` 下）、`data/Picture/desktop.ini`（70 B）。无任何 `.exe`/`.dll`/`.wolf`/`.dat`/`.mps`。

### 2.2 `.wolf` 归档格式核对（7 份归档全量校验）

对上述 2 个 Mod 内含的全部 7 份 `.wolf`（主包 `BasicData.wolf` / `MapData.wolf`、Kagura `BasicData.wolf`、Languageset 根 / ZH / KO / TH-VI `BasicData.wolf`）执行 DXArchive v8 头部解析与全量解包校验：

- **头部格式**：100% 与原版 Steam/DLsite 一致——`Head=0x5844 ("DX")`、`Version=8`、`DataStartAddress=64`、`CharCodeFormat=932`、`Flags=0x013A0000`（`cryptVersion=0x13A` 即 WOLF v3.14 密钥表，低位标志 0 代表头/体加密且压缩）、`HuffmanEncodeKB=12`。
- **校验结果**：7 份归档的全部条目（每个 `BasicData.wolf` 152 条目，`MapData.wolf` 9 条目）`parity` 校验 100% 通过，Huffman + DXArchive LZ 解压字节数与 `DataSize` 100% 一致。
- **6 份 `BasicData.wolf` 内部差分**：`DataBase.dat`、`CDataBase.dat`、`SysDatabase.dat`、`TileSetData.dat`、图标与 `.project` 在 6 份归档间 **SHA-256 完全一致**；仅 `CommonEvent.dat`（分 JP 版 6,787,022 B 与 Kagura 版 6,787,077 B 两套）和 `Game.dat` 存在差异：

| `BasicData.wolf` 来源 | `CommonEvent.dat` 字节 | `Game.dat` 内部标题 (`strings[0]`) | `Game.dat` 主字体 (`strings[3]`) | `u8[17]` 语言码 |
| :--- | ---: | :--- | :--- | ---: |
| `work/all`（Steam+DLC 基线） | 5,532,175 | `妹相随～黑白世界的缤纷冒险～` | `LOLITA` | 4 |
| `FFFox Main` | 6,787,022（JP） | `妹！せいかつ　～ファンタジー～` | `07やさしさゴシックボールド` | 1 |
| `FFFox Kagura Patch` | 6,787,077（Kagura） | `Living with Sister: Monochrome Fantasy` | `07やさしさゴシックボールド` | 5 |
| `Languageset`（根） | 6,787,022（JP） | `Living with Sister: Monochrome Fantasy` | `NotoSansThai-VariableFont_wdth,wght` | 5 |
| `Languageset (Chinese)` | 6,787,077（Kagura） | `Living with Sister: Monochrome Fantasy` | `Lolita` | 5 |
| `Languageset (Korean)` | 6,787,077（Kagura） | `Living with Sister: Monochrome Fantasy` | `Maplestory Light` | 5 |
| `Languageset (Thai & Vi)` | 6,787,022（JP） | `Living with Sister: Monochrome Fantasy` | `Noto Sans Thai Thin` | 5 |

> **关键发现**：`Languageset` 的中文/韩文 zip 内打包了 Kagura 版 `CommonEvent.dat`，而泰/越文 zip 打包了 JP 版 `CommonEvent.dat`。若在 Mod 管理器中直接让语言包整包覆盖 `BasicData.wolf`，会导致 JP/Kagura 脚本版本错位；因此语言包层应仅提取其 `Game.dat` 字体配置（或独立字体覆盖）+ 语言文件夹，而不应无条件覆盖 `FFFox Mod` 的 `CommonEvent.dat`。

---

## 三、原版加载接口与多层覆盖兼容性核对

### 3.1 路径、大小写与跨扩展名解析（对照 `AssetDB.gd:509-592`）

- **大小写一致性**：`FFFox Mod` 与 `Daseson` 相对于 `work/all/` 的全部同名文件 **0 例大小写不一致**。
- **跨扩展名替换**：
  - `Daseson` 存在 **2 例** `.png` 替换原版 `.jpg`：`1.4.0/v144_cg20_a2.png`（原版 `.jpg`）、`Picture/title01.png`（原版 `.jpg`）。
  - `AssetDB.gd:56, 563-575` 在 `TEXTURE_EXTENSIONS = [".png", ".jpg", ".jpeg", ".bmp", ".webp"]` 中按扩展名顺序优先检查 `_loose_index` 再检查 `_media_index`，**已开箱兼容**跨扩展名替换。
- **跨目录同名文件与 `hd_scale` 冲突隐患**：
  - `FFFox Mod` 引入了 `English/`、`Japanese/`、`Kitsune/`、`akapp/`、`ISUKAxABA/`、`FFFox Pics/`、`Hair/` 等子目录（共 1,655 个与原版同 stem 的变体图）；`Daseson` 非 `Hair/` 下也有 44 个同 stem 文件（`English/cg/battle_bg1.png`、`Kitsune/TitleGraphic.png` 等）。
  - 在 `AssetDB.gd:542-587` 中，**精确相对路径优先于裸 basename 回退**（`DIR_PRIORITY`），因此显式传入 `Kitsune/TitleGraphic.png` 或 `Hair/cg/...` 时不会串图；但若脚本仅传入裸文件名，未在 `DIR_PRIORITY`（`AssetDB.gd:60-76`）列出的 Mod 目录会排到 `rank=999` 之后。
  - **桌面端 `media_hd.pak` 抢占风险**：`AssetDB.gd:595-621` 中 `texture()` 先查 `_image_from_hd(hd_path(logical))` 再查 `resolve(logical)`。若桌面端同时开启了 2× `media_hd.pak`（`hd_enabled = true`）与 1× 上色 Mod，**未做 Mod 屏蔽的 HD 包会抢先返回未上色的 2× 原版图**。

### 3.2 多层覆盖与三 Mod 叠加优先级

原版 WOLF 引擎采用「散文件 > 后加载 `.wolf` > 先加载 `.wolf`」整文件覆盖。三款 Mod 同时启用时，**必须按以下优先级从低到高叠加（整文件覆盖即可，无需二进制合并）**：

`原版底座 (work/all / media.pak)` < `FFFox Mod 主体` < `[可选: Kagura 兼容补丁]` < `FFFox Languageset (翻译文本+字体)` < `Daseson 上色 MOD`

- **重叠核对**：
  - `FFFox Mod` 与 `Daseson` 之间共有 **252 个完全同路径文件**（`akapp/` 108、`FFFox Pics/` 88、`English/` 35、`ISUKAxABA/` 16、`Kitsune/` 5），此外 `Daseson` 独占提供 `Hair/`（5,232 文件，专供 `FFFox Mod` 的发色切换系统使用）。由 `Daseson` 覆盖 `FFFox` 可让所有 Mod 新增立绘/UI 一并上色。
  - `FFFox Languageset` 新增独立语言文件夹（如 `Chinese/`、`Korean/` 等），不覆盖 `English/` / `Japanese/`，与其余 Mod 零媒体路径冲突。

### 3.3 字体与 `Game.dat` 接口（对照 `UiSkin.gd` / `AppPaths.gd` / `MobileDataBootstrap.gd`）

实测确认当前 Godot 引擎与原版 WOLF 字体接口存在**硬性断层**：

1. **未读取 `Game.dat` 字体声明**：`godot/` 与 `converter/` 均未将 `Game.dat` 的 `MainFont` / `SubFonts`（`strings[3..6]`）接入渲染；`story.ini`（Mod 模板内自带的无关配置残留）亦不被读取。
2. **`UiSkin.gd` 硬编码 `Lolita.ttf` 与中文字符探针**：
   - `UiSkin.gd:117-162, 302-353` 固定按 13 个候选目录及 `media.pak` 查找 `Lolita.ttf`（仅支持环境变量 `LWSMF_FONT_PATH` 覆盖）。
   - `UiSkin.gd:309` 强制要求字体必须包含 `0x4E2D`（`'中'`）字形。实测 Mod 自带字体覆盖面如下：
     - `Lolita.ttf`（中文包）：`0x4E2D=True`（通过）
     - `07やさしさゴシックボールド.ttf`（FFFox 日/英）：`0x4E2D=True`（通过，但文件名不是 `Lolita.ttf`，会被引擎忽略）
     - `Maplestory Light.ttf`（韩文包）：**`0x4E2D=False`**（即使改名为 `Lolita.ttf` 也会被 `UiSkin.gd` 拒绝并退回系统字体）
     - `NotoSansThai-VariableFont_wdth,wght.ttf`（泰/越文包）：**`0x4E2D=False`**（同上，会被拒绝）
3. **Android 启动清理门禁**：`MobileDataBootstrap.gd:600-655` 会在启动校验时清理 `user://mobile_data/work/all` 与 `game_data` 下未登记在 `mobile_data_manifest.json` 的散文件（仅保留 `save` 目录）。因此安卓端 Mod 文件（含字体与 `.wolf`/散文件）不能直接塞入 `work/all` 冒充底座，必须放到独立 `mods/` 目录（如 `user://mods/` 或 `PackageRoot/mods/`）挂载。

---

## 四、脚本、数据库与 VM 指令深度差分（`converter/` 实测）

### 4.1 `converter/` 离线解析与编码实测

使用现有 `converter/` 对解包后的 `FFFox Mod`（JP 版与 Kagura 版）执行 `programs`、`database`、`map-tiles` 全流程离线转换：

- **解析稳定性**：两版本均以 **0 异常、0 警告（`warnings: 0`）** 完整通过。
- **编码与 `TileSetData` 改善**：全部 `.dat`/`.mps` 均以 `version_header = 0x55`（UTF-8）编码；原版 `TileSetData.dat` tileset 5 中含 9 个损坏字节的 autotile 名（`b_02?b...`），而 `FFFox Mod` 的 `TileSetData.dat` 已是合法干净的 UTF-8（如 `MapChip/b_02高山_at水02.png`）。

| 结构统计项 | 原版基线 (`work/all`) | `FFFox Mod (JP)` | `FFFox Mod (Kagura)` | 变化量 |
| :--- | ---: | ---: | ---: | :--- |
| 公共事件 (`CommonEvent.dat`) | 550 | 600 | 600 | **+50 个 CE**（`CE 550..599`） |
| 地图事件页 (`MapData/*.mps`) | 134 页 / 9 图 | 138 页 / 9 图 | 138 页 / 9 图 | **+4 页**（`Map003` ev2、`SampleMapA` ev40） |
| 真实指令总数 | 169,831 | 224,362 | 224,363 | **+54,531 / +54,532 条** |
| 不同 Opcode 数 | 50 | **51** | **51** | **+1 个新 Opcode (`402`)** |

### 4.2 新增/未实现 Opcode、文件 I/O 与 `StrictMode` 风险（极高优先级）

对照 `godot/core_cs/EventVm.Opcodes.*.cs` 与 `Program.cs`、`VmController.cs`，发现 **3 项会直接导致游戏崩溃或文本全空的关键缺口**：

1. **缺口 #1（致命）：Opcode `122 SetString` (`mode = 0x0500`, `sourceKind = 0`) 外部 `.txt` 读取未实现**
   - `FFFox Mod` 的整套多语言引擎及 `Languageset` 模块化架构依靠 `op 122 mode=0x0500 (1280)` 动态读盘加载台词。全脚本共出现 **16,297 次**（`Data/\s[36]/...txt` 16,288 次、`Data/Languageset 1..3.txt` 3 次、`Data/Imageset 1..3.txt` 6 次；另 `CE42@38` 有 1 条误选了 `0x0500` 的多行纯文本提示）。
   - 当前 `EventVm.Opcodes.Data.cs:291-305` 仅拦截了 `<<GET_FILE_EXIST>>` 前缀，其余 `0x0500` 全部执行 `LastUnitStart`（即把路径字符串裁剪成最后一个字符 `"t"`），导致**全部 Mod 台词与多语言 UI 文本无法加载**！
   - 需实现：当 `0x0500`（`sourceKind == 0`）不以 `<<GET_FILE_EXIST>>` 开头时，经虚拟文件系统解析 `Data/...` 路径并读取 UTF-8（回退 CP932）文本内容（去除 BOM、统一换行）；若路径包含换行或文件不存在（如 `CE42@38`），安全置空或保持默认而不崩溃。

2. **缺口 #2（致命）：`<<GET_FILE_EXIST>>` 路径前缀、目录存在性与大小写缺失（`VmController.FileExists`）**
   - `FFFox Mod` 在 `CE42`、`CE131`、`CE402`、`CE510`、`CE513`、`CE530`、`CE531`、`CE539` 共 69 处调用 `<<GET_FILE_EXIST>>`，涵盖：
     - `Data/DLC_data/dlc_end_02.jpg`、`Data/Kagura/Kagura.png`、`Data/Kitsune/FFFox 1.7.1.png`（安装校验）
     - `Data/Chinese`、`Data/English`、`Data/Japanese`、`Data/Hair`、`Data/Succubus`、`Data/Korean` 等**目录探测**
     - `Hair/cg/bg_07_guild_c_night.png`（**不带 `Data/` 前缀**的相对路径）
     - `Save/SaveData0\cself[20].sav.anotherGame`、`./save/save\cself[30].jpg`
   - 当前 `VmController.cs:1829-1935` 存在三处不兼容：
     1. 拼接 `AppPaths.PackageRoot()` 时不剥离 `Data/` 前缀，而 LWSMF 的 `Data/` 对应 `work/all/` 与 `media.pak` 根目录，导致所有 `Data/...` 探针全返回 `"0"`（触发 `CE42` 安装错误死循环 / 语言菜单全屏蔽）；
     2. `ExistsWithinRoot` 仅调用 `File.Exists`，**不支持目录探测**（`Directory.Exists` 及虚拟路径前缀匹配），导致语言包与 `Hair/`/`Succubus` 检测恒为 `"0"`；
     3. 非 Windows 平台（Android/iOS）使用 `StringComparison.Ordinal` 区分大小写。

3. **缺口 #3（阻断）：新增 Opcode `402`（`SpecialChoiceCase`）触发 `StrictMode` 崩溃**
   - `FFFox Mod` 在 `CE531@5601` 与 `CE597@81` 使用了原版 0 次出现的 `op 402`（`params = [101]`，位于 `102 Choices` 块内部、`421 CancelCase` 之前）。
   - `Program.FromSlots`（`godot/core_cs/Program.cs:94-173`）未识别 `402` 作为块分支节点，且 `EventVm.Opcodes.Control.cs` 未处理 `402`。因生产模式 `GameRoot.gd:362` 开启了 `vm.StrictMode = true`，执行到该处将直接抛出 `InvalidOperationException("unhandled opcode 402")`。
   - **另注 `<...>` 图元**：Mod 未新增任何 `<SQUARE>`/`<CIRCLE>` 类程序化图元（0 处新增）。
   - **另注自定义存档槽**：`CE531@6538-6539` 使用 `op 220` 读写 `'save/language.sav'`；经核实 `SaveSlotStore.cs:186-216` 已将其安全映射为 `user://.../language.json`，开箱支持。

### 4.3 与单游戏补丁冲突核对（`GameSpecificPatches.cs`）

| 补丁编号 | 敏感目标与硬编码锚点 | Mod 实际改动情况 | 兼容性评估与改造建议 |
| :--- | :--- | :--- | :--- |
| **`PATCH-01`** | `SaveUiCommonEventIds = [14, 94, 131]` | `CE14`(40槽)、`CE94`(698->732槽)、`CE131`(338->337槽) 仍承担存读档 UI | **兼容**，按 CE ID 排除瞬态协程仍有效 |
| **`PATCH-02`** | `SampleMapA.mps` (`1005`) `ev4` `pc=335` (`CE245`)、`pc=336`、`pc=340` (`CE325`) | **已被破坏**：`ev4` page 0 从 342 槽扩至 398 槽；`CE245` 调用移至 **`pc=390`**，`CE325` 调用移至 **`pc=396`** | **严重冲突**：硬编码 PC `335/336/340` 在 Mod 下彻底失效。须改为**特征化识别**（在 `ev4` 运行期动态匹配“前序刚完成 `CE245` 且紧接同一轮内连续调用 `CE325`”或按指令模式扫描锚点） |
| **`PATCH-03`** | 战斗退出清理 Picture `2799..4010`、`5000..5020` | `SampleMapA ev8` page 0 从 683 扩至 788 槽，新增 CE 未使用该区间 | **兼容**，Var `340` 战斗状态机及图片区间未冲突 |
| **`PATCH-04`** | `CE94` Pic `12000..12599` 包含 `"save1自动存档"` 且坐标 `(48, 86)` | `CE94@261` 改为 `pic 12501` 渲染 `\s[37]`（来自 `Save&Load01.txt`），坐标 `(715, 115)` | **安全降级（无害跳过）**：因无 `"save1自动存档"` 文本及 `(48, 86)` 坐标，不会误改 Mod 布局 |

### 4.4 数据库结构、变量槽位与存档互通性

- **数据库结构**：
  - `DataBase`（40 类）与 `CDataBase`（30 类）的**类型数、行数、列数与原版完全一致**（其中 4 个 `CDataBase` 类型、14 个 `DataBase` 类型修改了单元格数值/文本；`cdata[18]` 97/98 行仅注释文本转为半角片假名，不影响 `GameDatabase.cs` 的引擎覆写）。
  - `SysDatabase`（28 类）维持 28 类，但 0 字段类型 `Type 4` 行数由 `30 -> 101`、`Type 5` 由 `80 -> 70`，且 `Type 12` / `Type 24` 值有变更。
- **变量槽位**：
  - `Vars` 最大索引从 `567` 增至 `785`（仍在 `NormalVarCount = 800` 边界内）；
  - **`StrVars` 最大索引从 `7` 激增至 `98`**（占用 `30..98` 存语言目录、角色译名、动态文本路径等）。
- **存档互通结论**：**不可与原版互通**。`CommonEvent` 增加 50 个、`SampleMapA`/`Map003` 事件长度和 PC 全变、`StrVars[30..98]` 与 `DataBase`/`SysDatabase` 语义改变，跨环境加载原版存档会立即发生 PC 错位或状态错乱。**必须按启用 Mod 组合哈希/Profile 隔离存档与全局状态目录**（如 `user://saves/profiles/<profile_id>/`）。

---

## 五、美术资产规格与移动端内存边界（重点：`Daseson`）

### 5.1 分辨率与比例（全量实测）

- **`Daseson v0.90C` 全量 3,869 张图像**：
  - 非 `Hair/` 目录：1,638 张，像素总量 `754,786,245 px`（全解码 RGBA 约 **2,879.3 MiB**），单边 `> 2048px` 共 **84 张**；其中 `1,362` 张与 `work/all` 路径精确匹配，**100% 为 `1.0 × 1.0` 原分辨率**（无任何 2× 超分图，与 `AssetDB` 的 `hd_scale` 保持 `1.0`）。
  - `Hair/` 目录：2,231 张，像素总量 `837,057,788 px`（全解码 RGBA 约 **3,193.1 MiB**），单边 `> 2048px` 共 **74 张**；其中 `1,121` 张对应原版路径，同样 **100% 为 `1.0 × 1.0`**。
  - 合计：`3,869` 张图像，总解码像素 `1.59 Gpx`（约 **6,072.4 MiB**，对比原版 `work/all` 3,686 张 / 5,848.8 MiB）。

### 5.2 超 2048px 大图与移动端内存风险

- `Daseson` 含 **158 张**单边 `> 2048px` 图像，绝大多数对应原版既有的动画/表情精灵条（原版 `work/all` 已有 159 张 `> 2048px`），如 `cg/event_08_ef01.png`（4608×576）、`akapp_touch_eye_01..04.png`（2100×576）。
- **额外高像素非条状立绘**：`FFFox Mod` + `Daseson` 引入了若干超高/宽立绘散图，如 `FFFox_imouto_panty_53.png` / `54.png`（**2000×2600**，单张解码 RGBA 占 **19.84 MiB**）、`stand_imouto2/3/paja1/2.png`（**2400×1300**，约 **11.90 MiB**）、`paja01..04.png`（**4400×650**，约 **10.91 MiB**）。
- **对移动端影响**：
  - iOS `AssetDB` 纹理 LRU 预算仅 **64 MiB**（`AssetDB.gd:21`，切后台 `trim_ratio = 0.0`），Android 预算 **128 MiB**（`AssetDB.gd:20`，切后台 `0.25`）。
  - 单张 19.84 MiB 尚在 64 MiB 单条上限内，但换装/内裤展示等场景若连续叠加 3–4 张 2000×2600 / 2400×1300 大图，纹理池会频繁触发 LRU 逐出甚至贴近 Jetsam 警戒线；此外超过 `4096px` 的纹理（`4400×650`、`4608×576`、`6144×...`）在部分低端移动 GPU 上仍需注意单边纹理上限（OpenGL ES 3.0 保证 `>= 2048`，多数现代设备 `>= 4096/8192`，但 `6144px` 存在极少数老旧安卓机兼容风险）。

### 5.3 与 `WOLFDLT2` 差分包共存验证

- **结论**：**100% 安全共存**。
  - `AssetDB.gd:542-587` 在每一层级均先查散文件索引 `_loose_index` 后查 `_media_index`（`media.pak`），Mod 覆盖的任何基图或差分图直接走散文件解码，绝不进 `MediaPakReader`。
  - 未被 Mod 覆盖的 `media.pak` 内部 `WOLFDLT2` 差分图，在 `MediaPakReader.cs:700-723` 中**严格在同一个 `media.pak` 实例内部**按 `BasePath` + `BaseCrc32` 查找并校验底图，完全免疫外部 Mod 对同名底图的替换污染。
- **唯一例外（桌面端）**：若玩家在桌面端同时启用 `media_hd.pak` 与 1× 上色 Mod，需在 `AssetDB.gd:595` 为已覆写的 `logical` key 增加「Mod 覆盖层优先于 `media_hd.pak`」的屏蔽逻辑，避免未上色的 2× HD 原图盖住 1× 上色 Mod 图。

---

## 六、Steam / Kagura 与 DLsite / JP 双版本差异核对

1. **Mod 对双版本的区分机制**：
   - **JP / DLsite 版**：`Game.dat` 标题为 `妹！せいかつ　～ファンタジー～`，无 `Data/Kagura/Kagura.png`；`FFFox` 主包自带适配版本。
   - **Steam / Kagura 版**：`Game.dat` 标题为 `Living with Sister: Monochrome Fantasy`；`FFFox` 专门提供 `Kagura Compatible Patch Inside/Data/`，替换 Kagura 版专用 `BasicData.wolf`（`CE551` 多 1 条 `┣Walk Image Call`、整体重排 190 槽）并补齐 372 个被 Kagura 原版和谐/删改的媒体文件。
   - **DLC 兼容**：`FFFox Mod` 运行时通过 `<<GET_FILE_EXIST>>Data/DLC_data/dlc_end_02.jpg` 与 `dlc_ending03.jpg` 自动开关 DLC 剧情；`Daseson v0.90C For DLC` 面向已含 DLC v2.0+ 的完整资源树。
   - **存档版本与标题校验**：PC 端 Steam `.sav` 为 `0x8C (140)`、DLsite `.sav` 为 `0x8E (142)`。本项目的 `LegacySaveImporter.cs` 与 `SaveFormatAdapters.cs` 已原生兼容 `0x8C`/`0x8D`/`0x8E` 且**不校验 `.sav` 内游戏标题**，天然免疫双版本标题切换带来的读档拦截；但 Mod 自带的 `SaveData0x.sav.anotherGame` 迁移逻辑仅针对 PC 原版目录结构。

2. **与本项目本地底座 `work/all` 的对应关系**：
   - 本地 `work/all/` 为 Steam + DLC v2.03 底座（含完整 `DLC_data/` 与 372/374 个 Kagura 补丁媒体）。若用户以本地底座加载 `FFFox Mod`，建议默认对应 JP/完整数据分支或允许用户在 Mod 管理器中选择是否合并 `Kagura Compatible Patch Inside/`（实际仅需其 `Kitsune/FFFox 1.7.1.png` 与对应 `CommonEvent.dat`）。

---

## 七、能力缺口清单与分阶段落地建议

### 7.1 引擎能力缺口清单（按优先级排序）

#### A. 现有引擎已开箱支持的能力
- DXArchive v8 算法规格已在 `docs/engine/FORMAT_SPEC.md` §8 完整验证（v3.14 密钥表、Huffman + LZ、parity 校验）。
- 跨扩展名替换（`.png` 覆写 `.jpg`）、精确相对路径优先于 `DIR_PRIORITY`、`WOLFDLT2` 内聚底图还原。
- `550..600` 动态数量 CommonEvent、扩展至 `785` 的 `Vars` 与 `98` 的 `StrVars`（VM 容量 `MaxSlots = 65536`）。
- 600+ 槽以上扩展地图事件、`op 220` 自定义命名的 `.sav` 持久化（如 `save/language.sav` -> `language.json`）。
- Steam (`0x8C`) / DLsite (`0x8E`) 存档无标题强校验兼容。

#### B. 必须新增的运行时模块（按优先级从高到低）
1. **【P0】虚拟文件系统（Mod VFS）与 `op 122 mode=0x0500` 读文件 + `<<GET_FILE_EXIST>>` 修复**
   - `EventVm.Opcodes.Data.cs` 实现 `0x0500` 外部文本文件读取（UTF-8/CP932 自动探测，非路径回退空串而不走 `LastUnitStart`）。
   - `VmController.FileExists` 统一剥离可选 `Data/` 前缀、支持目录存在性判断（物理目录 + `.wolf` / `media.pak` 虚拟目录前缀）、三端统一大小写不敏感匹配。
2. **【P0】补齐 Opcode `402`（`SpecialChoiceCase`）**
   - 在 `Program.FromSlots` 与 `EventVm.Opcodes.Control.cs` 中注册 `402` 作为 `BlockKind.Choices` 的分支入口（兼容跳过或按条件处理），解除 `StrictMode=true` 崩溃。
3. **【P0】C# 只读 `WolfArchiveReader.cs`（DXArchive v8 运行时直读）**
   - 将已验证的 DXArchive v8 解码器（v3.00/v3.14/v3.31/v3.50 密钥表 + Huffman + 逐字节重叠 LZ）落地至 C# 运行时，实现三端免提前解包直接挂载 Mod 内的 `.wolf` 归档与散文件。
4. **【P0】字体加载解耦与多语言字符集兼容（`UiSkin.gd`）**
   - 支持读取 Mod 层 `Game.dat` 的 `MainFont` 名称或在 Mod 清单/VFS 优先加载 Mod 自带 `.ttf`；移除对 Mod 显式指定字体（韩文/泰文等非 CJK 字体）的 `has_char(0x4E2D)` 一票否决限制，保留系统后备字体链以防缺字。
5. **【P1】C# 运行时二进制直读加载器 `WolfDataLoader.cs`**
   - 替代桌面离线 Python `converter/`，在运行时直接将底座与最高优先级 Mod 的 `BasicData/*.dat`、`MapData/*.mps` 解析为 `Program` / `GameDatabase` / `MapTileData`（可复用 `docs/engine/FORMAT_SPEC.md` 规范，零反射兼容 iOS NativeAOT）。
6. **【P1】Mod Profile 与存档目录隔离**
   - 按启用 Mod 列表及其顺序生成稳定的 `profile_id` 哈希，将 `SaveSlotStore`、`language.json` 与截图缓存隔离至 `user://saves/profiles/<profile_id>/`，防止与原版存档互串崩溃。
7. **【P2】桌面 `media_hd.pak` 避让与 `.zip`/`.7z`（可选）导入解包**
   - 当 Mod 层覆盖某逻辑路径时，`AssetDB.gd` 跳过该 key 的 2× `media_hd.pak` 查找；移动端/桌面端提供向导将 `.zip` / 散文件 Mod 目录安全解压导入至受控 `user://mods/<mod_id>/`（避开 `MobileDataBootstrap` 的 `work/all` 清理区）。

#### C. 需特征化改造的 `GameSpecificPatches.cs` 条目
- **`PATCH-02`（`SampleMapA` Ev4 卧室刷新去重）**：**必须去硬编码化**。不可再写死 `BedroomMenuCallerPc = 335`、`BedroomRefreshFinishedCallerPc = 336`、`BedroomRefreshCallerPc = 340`（`FFFox Mod` 已移至 `390/396`）。应改为在加载地图 `1005` `ev4` 时动态扫描 `op 210 (CE245)` 与紧邻其后的 `op 210 (CE325)` 锚点，或当未命中原版模式时自动降级关闭该去重补丁。
- **`PATCH-01` / `PATCH-03` / `PATCH-04`**：保持现有开关与条件判定即可（`PATCH-04` 因坐标和文本模式不匹配已自动安全退避）。

---

### 7.2 分阶段落地建议

#### Phase 1：纯资产/字体/图音热覆盖 + Mod 管理器骨架（覆盖 `Daseson` 等纯美术/音频 Mod）
- **最小可行范围**：
  1. 在 `AppPaths` / `AssetDB.gd` 中引入独立受控的 `mods/` 目录（桌面 `<PackageRoot>/mods/`，Android/iOS `user://mods/`，完全绕开 `MobileDataBootstrap` 清理范围）及有序 `mod_manifest.json`。
  2. `AssetDB.gd` 建立分层 `_mod_indexes`（优先级高于 `_loose_index` 与 `media.pak`，且命中 Mod 时跳过 `media_hd.pak` 1×/2× 抢占）。
  3. 放宽 `UiSkin.gd` 字体加载路径以优先采纳启用 Mod 的 `.ttf`（支持指定主字体或回落映射），保留 `0x4E2D` 探针仅作原版 `Lolita.ttf` 校验。
  4. 补充移动端超 2048px 纹理的内存观测日志（提示 `2000×2600` / `4400×650` 在 iOS 64 MiB 下的逐出行为）。
- **主要风险点**：桌面玩家同时开 `media_hd.pak` 导致上色失效；Android/iOS 用户导入 `Daseson` 压缩包（326 MB `.7z` SFX）时需在 PC 端预先提取 `data/` 或引入跨端局域网/文档选择器导入散文件目录。

#### Phase 2：脚本/数据库/`BasicData.wolf` 运行时直读 + Mod 存档隔离（覆盖 `FFFox Mod` 与 `Languageset`）
- **最小可行范围**：
  1. 落地 C# `WolfArchiveReader.cs`（DXArchive v8 只读挂载 `.wolf`）与 `WolfDataLoader.cs`（直接解析 `.dat`/`.mps`，iOS NativeAOT 零反射安全）。
  2. 构建统一 `ModVfs`：支持「散文件 > 后启用 Mod `.wolf` > 先启用 Mod `.wolf` > 底座 `work/all` / `media.pak`」分层查找，打通 `op 122 mode=0x0500` 外部 `.txt` 读取、`<<GET_FILE_EXIST>>` 目录判定与 `Data/` 前缀归一化。
  3. VM 补齐 `Opcode 402`，并将 `GameSpecificPatches` `PATCH-02` 改为动态特征定位。
  4. 启用基于 `profile_id` 的独立存档槽目录（含 `language.json` 与 `System.json` 隔离）。
- **主要风险点**：
  1. **iOS NativeAOT 限制**：`WolfDataLoader.cs` 不得使用反射序列化，需直接构建 `Program` / `GameDatabase` / `MapTileData` 运行时对象。
  2. **多语言包错配 `BasicData.wolf`**：`FFFox Modular Languageset` 内部分语言包携带了不同基底（JP vs Kagura）的 `CommonEvent.dat`；Mod 管理器需支持声明 `overlay_mode`（如「仅覆盖字体与语言文本目录，忽略其内嵌 `CommonEvent.dat`」）或明确提示叠加顺序。
  3. **移动端小文件性能**：`FFFox Mod` 与语言包合计包含约 20,000–30,000 个极小 `.txt` 文件（每个数十字节），在 Android SAF/Scoped Storage 或频繁 `op 122` 读盘时易引发 I/O 抖动——导入至 `user://mods/` 内部存储时建议打包为只读索引包或构建内存路径索引缓存。
