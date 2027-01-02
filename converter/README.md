# converter/ — WOLF 离线数据转换器

本目录负责在开发期或首次运行引导阶段，将合法解包后的原版 WOLF RPG 二进制数据（`BasicData/`、`MapData/`）离线转换为重制版运行时只读的紧凑 JSON 契约（`game_data/`）。原版底座运行时**不依赖 Python**，直接读取转换后的 `game_data/*.json`；而在挂载外部 Mod 时，C# 运行时（`ModVfs` / `WolfArchiveReader` / `WolfDataLoader`）会按需直读 Mod 中的 `.wolf` 归档及 `.dat` / `.mps` 覆盖层。

---

## 1. 目录职责

| 模块/文件 | 职责 |
| :--- | :--- |
| `__main__.py` / `cli.py` | 命令行统一入口 `python -m converter <stage>`，按阶段调度导出与对账 |
| `reader.py` / `schema.py` | 二进制小端序读取、字符串编码解码与紧凑 JSON / SHA-256 辅助 |
| `parse/` | 解析原版 `Game.dat`、`CommonEvent.dat`、`DataBase.dat`、`CDataBase.dat`、`SysDatabase.dat`、`TileSetData.dat`、`MapTree.dat` 与 `MapData/*.mps` |
| `export/` | 生成 `programs.json`、`database.json`、`map_tiles.json` 与 `save_import.json` |
| `validate.py` | 对账 `550` 公共事件、`73` 地图事件、`169,831` 指令与数据库 schema，输出 `reports/reconcile.json` 与 `reports/database_schema_audit.json` |
| `convert.bat` | Windows 一键转换入口脚本（供 `SetupWizard.gd` 或玩家手动转换调用） |
| `tests/` | 基于标准库 `unittest` 的转换器离线单元测试 |

---

## 2. 常用命令

```bash
# 完整执行全部阶段（programs -> database -> map-tiles -> manifest -> validate）
python -m converter all --root work/all --out game_data --reports reports

# 单独执行某个阶段
python -m converter programs --root work/all --out game_data
python -m converter database --root work/all --out game_data
python -m converter map-tiles --root work/all --out game_data
python -m converter manifest --root work/all --out game_data
python -m converter save --save-dir work/retail_backup/Save --reports reports
python -m converter validate --root work/all --out game_data --reports reports
```

- **输入前提**：`--root`（默认 `work/all`）下必须包含 `BasicData/` 全部 7 个核心 `.dat` 文件（`Game.dat`、`CommonEvent.dat`、`DataBase.dat`、`CDataBase.dat`、`SysDatabase.dat`、`TileSetData.dat`、`MapTree.dat`）及 `MapData/*.mps`（被 `.gitignore` 隔离，禁止提交商业资产）。
- **`save` 子命令**：独立读取原版 `SaveData01.sav`–`SaveData08.sav`（不参与 `all` 阶段），校验并解密存档后将可恢复字段（变量、开关、立绘、游玩时间、地图尺寸/图块、选项锚点、数据库覆盖表索引）与不可恢复运行态字段（`event_instances`、`pc`、`call_stack`、`wait`、`audio_phase`）写入 `--reports/save_import.json`。支持 `--save-dir <dir>` 显式指定目录；省略时若 `<root>/work/retail_backup/Save` 存在则优先使用，当 `--root` 位于 `work/all` 下时回退至同级 `work/retail_backup/Save`，否则回退至 `work/retail_backup/Save`。退出码：`0` 表示全部已发现槽位校验通过，`1` 表示未发现存档或校验失败，`2` 表示存档目录不存在。
- **输出产物**：写入 `--out`（默认 `game_data`）下的 `programs.json`、`database.json`、`map_tiles.json`、`manifest.json`，并在 `--reports` 下输出对账报告（`save` 子命令输出 `save_import.json`）。字段契约详见 [`converter/schema.py`](schema.py)。

---

## 3. 运行单元测试

```bash
python -m unittest discover -s converter/tests -p "test_*.py"
```
