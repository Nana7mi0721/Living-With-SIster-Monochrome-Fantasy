using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Lwsmf.Core;

/// <summary>
/// Opcode 250 database store: base .dat rows plus runtime overlays. Sentinel rows and
/// columns (-1/-2, 100+n extension slots) are answered here; database.json columns index
/// <c>fields</c>. Mirrors crates/wolf-game/src/db.rs.
/// </summary>
public sealed class GameDatabase
{
    public const int RowCountQuery = -1;
    public const int RowCountSet = -2;
    public const int FirstEmptyColumn = -1;
    public const int RowClearColumn = -2;
    public const int ExtensionRowBase = 100;
    public const int MaxRowCount = 100_000;
    public const int MaxColumnIndex = 4096;
    public const int MaxOverlayEntries = 200_000;
    public const int MaxOverlayTextChars = EventVm.MaxStringChars;
    public const long MaxOverlayTotalTextBytes = 64L * 1024 * 1024;
    public const int MaxFirstEmptySteps = 100_000;

    /// <summary>Charge scan iterations to the caller's budget; false aborts the scan.</summary>
    public Func<int, bool>? StepBudgetCharge { get; set; }

    // crates/wolf-game/src/db.rs: the engine owns the coordinate scale and the
    // system window skin even though CDataBase type 18 rows 97/98 store 0.
    private const int CoordinateScaleType = 18;
    private const int CoordinateScaleXRow = 97;
    private const int CoordinateScaleYRow = 98;
    private const int WindowSkinType = 18;
    private const int WindowSkinRow = 0;
    private const int WindowSkinColumn = 24;
    private const string WindowSkinFile = "SystemFile/WindowBase.png";

    internal sealed class ContainerDto
    {
        [JsonPropertyName("types")] public List<TypeDto> Types { get; set; } = new();
    }

    internal sealed class RootDto
    {
        [JsonPropertyName("cdata")] public ContainerDto? Cdata { get; set; }
        [JsonPropertyName("database")] public ContainerDto? Database { get; set; }
        [JsonPropertyName("system")] public ContainerDto? System { get; set; }
        [JsonPropertyName("game")] public JsonElement? Game { get; set; }
        [JsonPropertyName("map_tree")] public JsonElement? MapTree { get; set; }
        [JsonPropertyName("tilesets")] public JsonElement? Tilesets { get; set; }
    }

    internal sealed class TypeDto
    {
        [JsonPropertyName("data_id_method")] public int DataIdMethod { get; set; }
        [JsonPropertyName("fields")] public List<FieldDto> Fields { get; set; } = new();
        [JsonPropertyName("row_count")] public int RowCount { get; set; }
        [JsonPropertyName("rows")] public List<RowDto> Rows { get; set; } = new();
    }

    internal sealed class FieldDto
    {
        [JsonPropertyName("index")] public int Index { get; set; }
        [JsonPropertyName("kind")] public string Kind { get; set; } = "";
        [JsonPropertyName("raw")] public int Raw { get; set; }
    }

    internal sealed class RowDto
    {
        [JsonPropertyName("numbers")] public List<int> Numbers { get; set; } = new();
        [JsonPropertyName("strings")] public List<string> Strings { get; set; } = new();
    }

    private sealed class Field
    {
        public bool IsString { get; init; }
        public int Index { get; init; }
        public int Raw { get; init; }
    }

    private sealed class Row
    {
        public int[] Numbers { get; init; } = Array.Empty<int>();
        public string[] Strings { get; init; } = Array.Empty<string>();
    }

    private sealed class Table
    {
        public int DataIdMethod { get; init; }
        public Field[] Fields { get; init; } = Array.Empty<Field>();
        public List<Row> Rows { get; init; } = new();
    }

    private sealed class ProjectLabelIndex
    {
        public Dictionary<string, int> TypeByLabel { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, int>?[] FieldByLabel { get; init; } = Array.Empty<Dictionary<string, int>?>();
    }

    private readonly Dictionary<DbContainer, List<Table>> _tables = new();
    private readonly Dictionary<DbContainer, WolfProjectParser.ProjectType?[]> _projects = new();
    private readonly Dictionary<DbContainer, ProjectLabelIndex> _projectLabelIndices = new();
    private readonly Dictionary<(DbContainer, int), int> _rowCounts = new();
    private readonly Dictionary<(DbContainer, int, int, int), int> _cells = new();
    private readonly Dictionary<(DbContainer, int, int, int), string> _texts = new();
    private readonly Dictionary<(DbContainer, int, int, int), int> _engineCells = new();
    private readonly Dictionary<(DbContainer, int, int, int), string> _engineTexts = new();
    private long _overlayTextBytes;

    public string SourcePath { get; }

    public bool HasCData => _tables.TryGetValue(DbContainer.CData, out var list) && list.Count > 0;
    public bool HasDataBase => _tables.TryGetValue(DbContainer.Data, out var list) && list.Count > 0;
    public bool HasSysDatabase => _tables.TryGetValue(DbContainer.Sys, out var list) && list.Count > 0;
    public bool HasGameMetadata { get; private set; }
    public bool HasMapTreeMetadata { get; private set; }
    public bool HasTilesetsMetadata { get; private set; }

    public int CDataTableCount => TableCount(DbContainer.CData);

    /// <summary>Inspect a CDataBase type's field string/numeric flags and base row count for .sav export.</summary>
    public bool TryGetCDataSchema(int dbType, out bool[] fieldIsString, out int baseRowCount)
    {
        if (_tables.TryGetValue(DbContainer.CData, out var tables) && dbType >= 0 && dbType < tables.Count)
        {
            Table table = tables[dbType];
            fieldIsString = new bool[table.Fields.Length];
            for (int i = 0; i < table.Fields.Length; i++)
            {
                fieldIsString[i] = table.Fields[i].IsString;
            }
            baseRowCount = table.Rows.Count;
            return true;
        }
        fieldIsString = Array.Empty<bool>();
        baseRowCount = 0;
        return false;
    }

    /// <summary>Inspect a CDataBase type's retail VariableDatabase header metadata and raw field cfg entries.</summary>
    public bool TryGetCDataExportSchema(int dbType, out int dataIdMethod, out uint[] fieldRawCfg, out int baseRowCount)
    {
        if (_tables.TryGetValue(DbContainer.CData, out var tables) && dbType >= 0 && dbType < tables.Count)
        {
            Table table = tables[dbType];
            dataIdMethod = table.DataIdMethod;
            fieldRawCfg = new uint[table.Fields.Length];
            for (int i = 0; i < table.Fields.Length; i++)
            {
                fieldRawCfg[i] = unchecked((uint)table.Fields[i].Raw);
            }
            baseRowCount = table.Rows.Count;
            return true;
        }
        dataIdMethod = 0;
        fieldRawCfg = Array.Empty<uint>();
        baseRowCount = 0;
        return false;
    }

    /// <summary>Read base CDataBase numeric cell (including static engine cells, excluding live session overlays).</summary>
    public int ReadBaseCDataNum(int dbType, int row, int column)
    {
        if (_engineCells.TryGetValue((DbContainer.CData, dbType, row, column), out int engineNum))
        {
            return engineNum;
        }
        return TryTableNum(DbContainer.CData, dbType, row, column, out int baseNum) ? baseNum : 0;
    }

    /// <summary>Read base CDataBase text cell (including static engine cells, excluding live session overlays).</summary>
    public string ReadBaseCDataText(int dbType, int row, int column)
    {
        if (_engineTexts.TryGetValue((DbContainer.CData, dbType, row, column), out string? engineText))
        {
            return engineText ?? "";
        }
        return TryTableText(DbContainer.CData, dbType, row, column, out string baseText) ? baseText : "";
    }

    private GameDatabase(string sourcePath)
    {
        SourcePath = sourcePath;
        _engineCells[(DbContainer.CData, CoordinateScaleType, CoordinateScaleXRow, 0)] = 32;
        _engineCells[(DbContainer.CData, CoordinateScaleType, CoordinateScaleYRow, 0)] = 24;
        _engineTexts[(DbContainer.Data, WindowSkinType, WindowSkinRow, WindowSkinColumn)] = WindowSkinFile;
    }

    /// <summary>Loads database.json and optional .project labels; a missing companion
    /// only disables label drift correction.</summary>
    public static GameDatabase? Load(string databasePath, string? basicDataDir = null)
    {
        string? actualPath = JsonArtifactIo.ResolvePath(databasePath);
        if (actualPath == null) return null;
        RootDto? root;
        try
        {
            using Stream stream = JsonArtifactIo.OpenReadStream(actualPath);
            root = JsonSerializer.Deserialize(stream, LwsmfJsonContext.Default.RootDto);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[GameDatabase] failed to read {SafeLogFileName(actualPath, "database.json")}: {ex.GetType().Name}");
            return null;
        }
        if (root == null) return null;

        var db = new GameDatabase(actualPath);
        db.AddContainer(DbContainer.CData, root.Cdata);
        db.AddContainer(DbContainer.Data, root.Database);
        db.AddContainer(DbContainer.Sys, root.System);
        db.HasGameMetadata = root.Game.HasValue && root.Game.Value.ValueKind == JsonValueKind.Object;
        db.HasMapTreeMetadata = root.MapTree.HasValue && root.MapTree.Value.ValueKind == JsonValueKind.Object;
        db.HasTilesetsMetadata = root.Tilesets.HasValue && root.Tilesets.Value.ValueKind == JsonValueKind.Array
            && root.Tilesets.Value.GetArrayLength() > 0;
        if (!string.IsNullOrEmpty(basicDataDir))
        {
            db.LoadProject(DbContainer.CData, ResolveCaseInsensitivePath(basicDataDir, "CDataBase.project"));
            db.LoadProject(DbContainer.Data, ResolveCaseInsensitivePath(basicDataDir, "DataBase.project"));
            db.LoadProject(DbContainer.Sys, ResolveCaseInsensitivePath(basicDataDir, "SysDatabase.project"));
        }
        return db;
    }

    internal static GameDatabase CreateFromContainers(
        ContainerDto? cdata,
        ContainerDto? data,
        ContainerDto? sys,
        string sourceLabel = "mod://database")
    {
        var db = new GameDatabase(sourceLabel);
        db.AddContainer(DbContainer.CData, cdata);
        db.AddContainer(DbContainer.Data, data);
        db.AddContainer(DbContainer.Sys, sys);
        return db;
    }

    public void ApplyModOverrides(ModRuntimeData modData)
    {
        if (modData == null)
            return;
        if (modData.CDataBase != null)
            AddContainer(DbContainer.CData, modData.CDataBase);
        if (modData.DataBase != null)
            AddContainer(DbContainer.Data, modData.DataBase);
        if (modData.SysDatabase != null)
            AddContainer(DbContainer.Sys, modData.SysDatabase);
        if (modData.Tilesets != null && modData.Tilesets.Count > 0)
            HasTilesetsMetadata = true;
        if (modData.CDataBaseProjectBytes != null)
            LoadProjectBytes(DbContainer.CData, modData.CDataBaseProjectBytes, "mod://basicdata/cdatabase.project");
        if (modData.DataBaseProjectBytes != null)
            LoadProjectBytes(DbContainer.Data, modData.DataBaseProjectBytes, "mod://basicdata/database.project");
        if (modData.SysDatabaseProjectBytes != null)
            LoadProjectBytes(DbContainer.Sys, modData.SysDatabaseProjectBytes, "mod://basicdata/sysdatabase.project");
    }

    private static string ResolveCaseInsensitivePath(string dir, string fileName)
    {
        string exact = Path.Combine(dir, fileName);
        if (File.Exists(exact) || !Directory.Exists(dir)) return exact;
        try
        {
            foreach (string candidate in Directory.EnumerateFiles(dir))
            {
                if (string.Equals(Path.GetFileName(candidate), fileName, StringComparison.OrdinalIgnoreCase))
                {
                    return candidate;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
        return exact;
    }

    private void AddContainer(DbContainer container, ContainerDto? dto)
    {
        var tables = new List<Table>();
        if (dto != null)
        {
            foreach (var typeDto in dto.Types)
            {
                var fields = new Field[typeDto.Fields.Count];
                for (int i = 0; i < fields.Length; i++)
                {
                    var field = typeDto.Fields[i];
                    bool isStr = field.Kind == "str";
                    int raw = field.Raw > 0
                        ? field.Raw
                        : (isStr ? 2000 + field.Index : 1000 + field.Index);
                    fields[i] = new Field { IsString = isStr, Index = field.Index, Raw = raw };
                }
                var rows = new List<Row>(typeDto.Rows.Count);
                foreach (var rowDto in typeDto.Rows)
                {
                    rows.Add(new Row
                    {
                        Numbers = rowDto.Numbers.ToArray(),
                        Strings = rowDto.Strings.ToArray()
                    });
                }
                tables.Add(new Table { DataIdMethod = typeDto.DataIdMethod, Fields = fields, Rows = rows });
            }
        }
        _tables[container] = tables;
    }

    private const long MaxProjectFileBytes = 32L * 1024L * 1024L;

    private void LoadProject(DbContainer container, string path)
    {
        if (!RegularFileIo.IsRegularFile(path)) return;
        try
        {
            LoadProjectBytes(container, RegularFileIo.ReadAllBytesBounded(path, MaxProjectFileBytes), path);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[GameDatabase] ignored project {SafeLogFileName(path, "project")}: {ex.GetType().Name}");
        }
    }

    internal void LoadProjectBytes(DbContainer container, byte[] bytes, string label = "project")
    {
        if (bytes == null || bytes.Length == 0) return;
        try
        {
            int tableCount = TableCount(container);
            var parsed = WolfProjectParser.Parse(bytes, tableCount);
            if (parsed == null) return;
            _projects[container] = parsed;
            if (container != DbContainer.Sys && _tables.TryGetValue(container, out var tables))
            {
                var fieldMaps = new Dictionary<string, int>?[Math.Min(parsed.Length, tables.Count)];
                var labelIndex = new ProjectLabelIndex { FieldByLabel = fieldMaps };
                for (int i = 0; i < fieldMaps.Length; i++)
                {
                    var record = parsed[i];
                    if (record == null) continue;
                    string normType = NormaliseLabel(record.Name);
                    if (normType.Length > 0)
                    {
                        labelIndex.TypeByLabel.TryAdd(normType, i);
                    }
                    if (record.Fields.Count == tables[i].Fields.Length)
                    {
                        var fieldMap = new Dictionary<string, int>(record.Fields.Count, StringComparer.Ordinal);
                        for (int f = 0; f < record.Fields.Count; f++)
                        {
                            string normField = NormaliseLabel(record.Fields[f]);
                            if (normField.Length > 0)
                            {
                                fieldMap.TryAdd(normField, f);
                            }
                        }
                        fieldMaps[i] = fieldMap;
                    }
                }
                _projectLabelIndices[container] = labelIndex;
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[GameDatabase] ignored project {SafeLogFileName(label, "project")}: {ex.GetType().Name}");
        }
    }

    private static string SafeLogFileName(string? path, string fallback)
    {
        if (string.IsNullOrWhiteSpace(path))
            return fallback;
        string name = Path.GetFileName(path);
        return string.IsNullOrEmpty(name) ? fallback : name;
    }

    private int TableCount(DbContainer container)
        => _tables.TryGetValue(container, out var tables) ? tables.Count : 0;

    public string? TypeName(DbContainer container, int dbType)
    {
        if (!_projects.TryGetValue(container, out var project)) return null;
        if (dbType < 0 || dbType >= project.Length) return null;
        return project[dbType]?.Name;
    }

    /// <summary>Number of logical fields of one table, or -1 when it does not exist.</summary>
    public int FieldCount(DbContainer container, int dbType)
    {
        if (!_tables.TryGetValue(container, out var tables)) return -1;
        if (dbType < 0 || dbType >= tables.Count) return -1;
        return tables[dbType].Fields.Length;
    }

    public void ClearOverlays()
    {
        _cells.Clear();
        _texts.Clear();
        _rowCounts.Clear();
        _overlayTextBytes = 0;
    }

    private bool IsValidColumn(DbContainer container, int dbType, int column)
    {
        if (column < 0 || column > MaxColumnIndex)
            return false;
        int fieldCount = FieldCount(container, dbType);
        return fieldCount < 0 || column < Math.Max(fieldCount, MaxColumnIndex + 1);
    }

    private void RemoveOverlayText((DbContainer, int, int, int) key)
    {
        if (_texts.Remove(key, out string? oldText) && oldText != null)
            _overlayTextBytes = Math.Max(0L, _overlayTextBytes - oldText.Length * 2L);
    }

    private bool TrySetOverlayNum((DbContainer, int, int, int) key, int value)
    {
        bool exists = _cells.ContainsKey(key) || _texts.ContainsKey(key);
        if (!exists && _cells.Count + _texts.Count >= MaxOverlayEntries)
            return false;
        _cells[key] = value;
        RemoveOverlayText(key);
        return true;
    }

    private bool TrySetOverlayText((DbContainer, int, int, int) key, string? value)
    {
        bool exists = _cells.ContainsKey(key) || _texts.ContainsKey(key);
        if (!exists && _cells.Count + _texts.Count >= MaxOverlayEntries)
            return false;
        string safe = value ?? "";
        if (safe.Length > MaxOverlayTextChars)
            safe = safe.Substring(0, MaxOverlayTextChars);
        long oldBytes = _texts.TryGetValue(key, out string? prev) && prev != null ? prev.Length * 2L : 0L;
        long remainingBytes = MaxOverlayTotalTextBytes - _overlayTextBytes + oldBytes;
        if (remainingBytes <= 0)
            return false;
        long maxCharsByBudget = remainingBytes / 2L;
        if (safe.Length > maxCharsByBudget)
            safe = safe.Substring(0, (int)maxCharsByBudget);
        _cells.Remove(key);
        _texts[key] = safe;
        _overlayTextBytes = Math.Max(0L, _overlayTextBytes - oldBytes + safe.Length * 2L);
        return true;
    }

    /// <summary>Capture all runtime op250 overlay writes in deterministic order for SaveState persistence.</summary>
    public SavedDbOverlays SnapshotOverlays()
    {
        var snapshot = new SavedDbOverlays();
        foreach (var pair in _rowCounts)
        {
            snapshot.RowCounts.Add(new SavedDbRowCount
            {
                Container = (int)pair.Key.Item1,
                Type = pair.Key.Item2,
                Count = pair.Value
            });
        }
        snapshot.RowCounts.Sort((a, b) =>
        {
            int c = a.Container.CompareTo(b.Container);
            return c != 0 ? c : a.Type.CompareTo(b.Type);
        });

        foreach (var pair in _cells)
        {
            snapshot.Nums.Add(new SavedDbNumCell
            {
                Container = (int)pair.Key.Item1,
                Type = pair.Key.Item2,
                Row = pair.Key.Item3,
                Column = pair.Key.Item4,
                Value = pair.Value
            });
        }
        snapshot.Nums.Sort((a, b) =>
        {
            int c = a.Container.CompareTo(b.Container);
            if (c != 0) return c;
            c = a.Type.CompareTo(b.Type);
            if (c != 0) return c;
            c = a.Row.CompareTo(b.Row);
            return c != 0 ? c : a.Column.CompareTo(b.Column);
        });

        foreach (var pair in _texts)
        {
            snapshot.Texts.Add(new SavedDbTextCell
            {
                Container = (int)pair.Key.Item1,
                Type = pair.Key.Item2,
                Row = pair.Key.Item3,
                Column = pair.Key.Item4,
                Value = pair.Value
            });
        }
        snapshot.Texts.Sort((a, b) =>
        {
            int c = a.Container.CompareTo(b.Container);
            if (c != 0) return c;
            c = a.Type.CompareTo(b.Type);
            if (c != 0) return c;
            c = a.Row.CompareTo(b.Row);
            return c != 0 ? c : a.Column.CompareTo(b.Column);
        });
        return snapshot;
    }

    /// <summary>Replace all runtime op250 overlays with a loaded save's sparse overlay layer, pruning cells matching base data.</summary>
    public void RestoreOverlays(SavedDbOverlays? overlays)
    {
        ClearOverlays();
        if (overlays == null) return;
        foreach (var rc in overlays.RowCounts)
        {
            if (rc.Container is < 0 or > 2 || rc.Type < 0 || rc.Count is < 0 or > MaxRowCount) continue;
            var container = (DbContainer)rc.Container;
            if (rc.Count == BaseRowCount(container, rc.Type)) continue;
            _rowCounts[(container, rc.Type)] = rc.Count;
        }
        foreach (var cell in overlays.Nums)
        {
            if (cell.Container is < 0 or > 2 || cell.Type < 0 || cell.Row is < 0 or > MaxRowCount || cell.Column is < 0 or > MaxColumnIndex) continue;
            var container = (DbContainer)cell.Container;
            var key = (container, cell.Type, cell.Row, cell.Column);
            if (!_engineCells.ContainsKey(key) && !_engineTexts.ContainsKey(key)
                && TryTableNum(container, cell.Type, cell.Row, cell.Column, out int baseNum) && baseNum == cell.Value)
            {
                continue;
            }
            if (!TrySetOverlayNum(key, cell.Value))
                break;
        }
        foreach (var cell in overlays.Texts)
        {
            if (cell.Container is < 0 or > 2 || cell.Type < 0 || cell.Row is < 0 or > MaxRowCount || cell.Column is < 0 or > MaxColumnIndex) continue;
            var container = (DbContainer)cell.Container;
            string textVal = cell.Value ?? "";
            if (textVal.Length > MaxOverlayTextChars)
                textVal = textVal.Substring(0, MaxOverlayTextChars);
            var key = (container, cell.Type, cell.Row, cell.Column);
            if (!_engineCells.ContainsKey(key) && !_engineTexts.ContainsKey(key)
                && TryTableText(container, cell.Type, cell.Row, cell.Column, out string baseText)
                && string.Equals(baseText, textVal, StringComparison.Ordinal))
            {
                continue;
            }
            if (!TrySetOverlayText(key, textVal))
                break;
        }
    }

    /// <summary>Emit only VariableDatabase row counts and cells that differ from base
    /// CDataBase tables so imported saves stay compact.</summary>
    public SavedDbOverlays? BuildSparseOverlays(
        IReadOnlyDictionary<int, int>? rowCounts,
        IReadOnlyList<LegacySaveImporter.DatabaseCell> numCells,
        IReadOnlyList<LegacySaveImporter.DatabaseTextCell> textCells)
    {
        var overlays = new SavedDbOverlays();
        if (rowCounts != null)
        {
            foreach (var pair in rowCounts)
            {
                if (pair.Key < 0 || pair.Value < 0) continue;
                if (pair.Value == BaseRowCount(DbContainer.CData, pair.Key)) continue;
                overlays.RowCounts.Add(new SavedDbRowCount
                {
                    Container = (int)DbContainer.CData,
                    Type = pair.Key,
                    Count = pair.Value
                });
            }
            overlays.RowCounts.Sort((a, b) => a.Type.CompareTo(b.Type));
        }

        foreach (var cell in numCells)
        {
            if (cell.Type < 0 || cell.Row < 0 || cell.Column < 0) continue;
            if (TryTableNum(DbContainer.CData, cell.Type, cell.Row, cell.Column, out int baseNum))
            {
                if (baseNum == cell.Value) continue;
            }
            else if (cell.Value == 0)
            {
                continue;
            }
            overlays.Nums.Add(new SavedDbNumCell
            {
                Container = (int)DbContainer.CData,
                Type = cell.Type,
                Row = cell.Row,
                Column = cell.Column,
                Value = cell.Value
            });
        }

        foreach (var cell in textCells)
        {
            if (cell.Type < 0 || cell.Row < 0 || cell.Column < 0) continue;
            string val = cell.Value ?? "";
            if (TryTableText(DbContainer.CData, cell.Type, cell.Row, cell.Column, out string baseText))
            {
                if (string.Equals(baseText, val, StringComparison.Ordinal)) continue;
            }
            else if (val.Length == 0)
            {
                continue;
            }
            overlays.Texts.Add(new SavedDbTextCell
            {
                Container = (int)DbContainer.CData,
                Type = cell.Type,
                Row = cell.Row,
                Column = cell.Column,
                Value = val
            });
        }

        if (overlays.RowCounts.Count == 0 && overlays.Nums.Count == 0 && overlays.Texts.Count == 0)
            return null;
        return overlays;
    }

    /// <summary>O(1) dictionary index built once per cached SaveState for op 221 CData probes.</summary>
    public sealed class OverlayIndex
    {
        public Dictionary<(DbContainer, int), int> RowCounts { get; } = new();
        public Dictionary<(DbContainer, int, int, int), int> Nums { get; } = new();
        public Dictionary<(DbContainer, int, int, int), string> Texts { get; } = new();

        public static OverlayIndex? Build(SavedDbOverlays? overlays)
        {
            if (overlays == null) return null;
            if ((overlays.RowCounts == null || overlays.RowCounts.Count == 0)
                && (overlays.Nums == null || overlays.Nums.Count == 0)
                && (overlays.Texts == null || overlays.Texts.Count == 0))
            {
                return null;
            }
            var idx = new OverlayIndex();
            if (overlays.RowCounts != null)
            {
                foreach (var rc in overlays.RowCounts)
                {
                    if (rc.Container is < 0 or > 2 || rc.Type < 0 || rc.Count is < 0 or > MaxRowCount) continue;
                    idx.RowCounts[((DbContainer)rc.Container, rc.Type)] = rc.Count;
                }
            }
            if (overlays.Nums != null)
            {
                foreach (var c in overlays.Nums)
                {
                    if (c.Container is < 0 or > 2 || c.Type < 0 || c.Row is < 0 or > MaxRowCount || c.Column is < 0 or > MaxColumnIndex) continue;
                    if (idx.Nums.Count + idx.Texts.Count >= MaxOverlayEntries && !idx.Nums.ContainsKey(((DbContainer)c.Container, c.Type, c.Row, c.Column)))
                        break;
                    idx.Nums[((DbContainer)c.Container, c.Type, c.Row, c.Column)] = c.Value;
                }
            }
            if (overlays.Texts != null)
            {
                long totalTextBytes = 0;
                foreach (var c in overlays.Texts)
                {
                    if (c.Container is < 0 or > 2 || c.Type < 0 || c.Row is < 0 or > MaxRowCount || c.Column is < 0 or > MaxColumnIndex) continue;
                    var key = ((DbContainer)c.Container, c.Type, c.Row, c.Column);
                    if (idx.Nums.Count + idx.Texts.Count >= MaxOverlayEntries && !idx.Texts.ContainsKey(key))
                        break;
                    string safe = c.Value ?? "";
                    if (safe.Length > MaxOverlayTextChars)
                        safe = safe.Substring(0, MaxOverlayTextChars);
                    long oldBytes = idx.Texts.TryGetValue(key, out string? prev) && prev != null ? prev.Length * 2L : 0L;
                    long remainingBytes = MaxOverlayTotalTextBytes - totalTextBytes + oldBytes;
                    if (remainingBytes <= 0)
                        break;
                    long maxCharsByBudget = remainingBytes / 2L;
                    if (safe.Length > maxCharsByBudget)
                        safe = safe.Substring(0, (int)maxCharsByBudget);
                    idx.Texts[key] = safe;
                    totalTextBytes = Math.Max(0L, totalTextBytes - oldBytes + safe.Length * 2L);
                }
            }
            return idx;
        }
    }

    public DbValue? ReadWithOverlayIndex(DbOp op, OverlayIndex? index) =>
        ReadWithSource(op, index, overlays: null, liveRuntime: false);

    public void ApplySavedRowCounts(IReadOnlyDictionary<int, int> rowCounts)
    {
        foreach (var pair in rowCounts)
        {
            if (pair.Key < 0 || pair.Value < 0) continue;
            int clamped = Math.Min(pair.Value, MaxRowCount);
            if (clamped == BaseRowCount(DbContainer.CData, pair.Key))
                _rowCounts.Remove((DbContainer.CData, pair.Key));
            else
                _rowCounts[(DbContainer.CData, pair.Key)] = clamped;
        }
    }

    /// <summary>Read base tables plus an explicit save overlay, isolated from runtime writes.</summary>
    public DbValue? ReadWithOverlay(DbOp op, SavedDbOverlays? overlays) =>
        ReadWithSource(op, index: null, overlays, liveRuntime: false);

    private DbValue? ReadWithSource(DbOp op, OverlayIndex? index, SavedDbOverlays? overlays, bool liveRuntime)
    {
        var container = op.Container;
        var (dbType, column) = ResolveLabels(container, op.DbType, op.ItemId, op.TypeLabel, op.FieldLabel);
        int row = op.DataId;

        bool hasRowCountOverride;
        int effectiveRowCount;
        if (liveRuntime)
        {
            hasRowCountOverride = _rowCounts.TryGetValue((container, dbType), out int runtimeRowCount);
            effectiveRowCount = hasRowCountOverride ? runtimeRowCount : BaseRowCount(container, dbType);
        }
        else if (index != null)
        {
            hasRowCountOverride = index.RowCounts.TryGetValue((container, dbType), out int overlayRowCount);
            effectiveRowCount = hasRowCountOverride ? overlayRowCount : BaseRowCount(container, dbType);
        }
        else
        {
            hasRowCountOverride = TryFindOverlayRowCount(overlays, container, dbType, out int overlayRowCount);
            effectiveRowCount = hasRowCountOverride ? Math.Clamp(overlayRowCount, 0, MaxRowCount) : BaseRowCount(container, dbType);
        }

        if (row == RowCountQuery) return NumValue(effectiveRowCount);
        if (column == FirstEmptyColumn)
        {
            int firstEmpty = liveRuntime
                ? FirstEmptyRow(container, dbType)
                : index != null
                    ? FirstEmptyRowWithIndex(container, dbType, effectiveRowCount, index)
                    : FirstEmptyRowWithOverlay(container, dbType, effectiveRowCount, overlays);
            return NumValue(firstEmpty);
        }
        bool wantsText = IsTextDestination(op.Destination);
        if (column < 0) return EmptyLike(wantsText);

        var key = (container, dbType, row, column);
        if (!wantsText)
        {
            if (TryReadRuntimeOrOverlayNum(key, index, overlays, liveRuntime, out int number))
                return NumValue(number);
            if (TryReadRuntimeOrOverlayText(key, index, overlays, liveRuntime, out string text))
                return StrValue(text);
        }
        else
        {
            if (TryReadRuntimeOrOverlayText(key, index, overlays, liveRuntime, out string text))
                return StrValue(text);
            if (TryReadRuntimeOrOverlayNum(key, index, overlays, liveRuntime, out int number))
                return NumValue(number);
        }

        bool hasTable = _tables.TryGetValue(container, out var tables)
            && dbType >= 0 && dbType < tables.Count;
        if (hasTable && row >= 0 && row < effectiveRowCount)
        {
            if (TryTableNum(container, dbType, row, column, out int tableNum)) return NumValue(tableNum);
            if (TryTableText(container, dbType, row, column, out string tableText)) return StrValue(tableText);
        }
        if (row >= ExtensionRowBase) return EmptyLike(wantsText);
        if (row >= 0 && hasRowCountOverride) return EmptyLike(wantsText);
        int fieldCount = FieldCount(container, dbType);
        if (fieldCount >= 0 && column >= fieldCount) return EmptyLike(wantsText);
        return null;
    }

    private bool TryReadRuntimeOrOverlayNum(
        (DbContainer Container, int DbType, int Row, int Column) key,
        OverlayIndex? index,
        SavedDbOverlays? overlays,
        bool liveRuntime,
        out int value)
    {
        if (liveRuntime)
            return TryEngineNum(key.Container, key.DbType, key.Row, key.Column, out value);
        if (index != null && index.Nums.TryGetValue(key, out value))
            return true;
        if (overlays != null && TryFindOverlayNum(overlays, key.Container, key.DbType, key.Row, key.Column, out value))
            return true;
        return _engineCells.TryGetValue(key, out value);
    }

    private bool TryReadRuntimeOrOverlayText(
        (DbContainer Container, int DbType, int Row, int Column) key,
        OverlayIndex? index,
        SavedDbOverlays? overlays,
        bool liveRuntime,
        out string value)
    {
        if (liveRuntime)
            return TryEngineText(key.Container, key.DbType, key.Row, key.Column, out value);
        if (index != null && index.Texts.TryGetValue(key, out string? indexedText))
        {
            value = indexedText;
            return true;
        }
        if (overlays != null && TryFindOverlayText(overlays, key.Container, key.DbType, key.Row, key.Column, out value))
            return true;
        if (_engineTexts.TryGetValue(key, out string? engineText))
        {
            value = engineText;
            return true;
        }
        value = "";
        return false;
    }

    private int BaseRowCount(DbContainer container, int dbType)
    {
        if (!_tables.TryGetValue(container, out var tables)) return 0;
        return dbType >= 0 && dbType < tables.Count ? tables[dbType].Rows.Count : 0;
    }

    private static bool TryFindOverlayRowCount(SavedDbOverlays? overlays, DbContainer container, int dbType, out int count)
    {
        if (overlays?.RowCounts != null)
        {
            int c = (int)container;
            for (int i = overlays.RowCounts.Count - 1; i >= 0; i--)
            {
                var rc = overlays.RowCounts[i];
                if (rc.Container == c && rc.Type == dbType)
                {
                    count = rc.Count;
                    return true;
                }
            }
        }
        count = 0;
        return false;
    }

    private static bool TryFindOverlayNum(SavedDbOverlays? overlays, DbContainer container, int dbType, int row, int column, out int value)
    {
        if (overlays?.Nums != null)
        {
            int c = (int)container;
            for (int i = overlays.Nums.Count - 1; i >= 0; i--)
            {
                var cell = overlays.Nums[i];
                if (cell.Container == c && cell.Type == dbType && cell.Row == row && cell.Column == column)
                {
                    value = cell.Value;
                    return true;
                }
            }
        }
        value = 0;
        return false;
    }

    private static bool TryFindOverlayText(SavedDbOverlays? overlays, DbContainer container, int dbType, int row, int column, out string value)
    {
        if (overlays?.Texts != null)
        {
            int c = (int)container;
            for (int i = overlays.Texts.Count - 1; i >= 0; i--)
            {
                var cell = overlays.Texts[i];
                if (cell.Container == c && cell.Type == dbType && cell.Row == row && cell.Column == column)
                {
                    value = cell.Value ?? "";
                    return true;
                }
            }
        }
        value = "";
        return false;
    }

    private int FirstEmptyRowWithIndex(DbContainer container, int dbType, int count, OverlayIndex index) =>
        FirstEmptyRowCore(
            container,
            dbType,
            count,
            (row, column) => index.Texts.TryGetValue((container, dbType, row, column), out string? overlay)
                ? overlay
                : TableText(container, dbType, row, column),
            (row, column) => index.Nums.TryGetValue((container, dbType, row, column), out int overlay)
                ? overlay
                : TableNum(container, dbType, row, column));

    private int FirstEmptyRowWithOverlay(DbContainer container, int dbType, int count, SavedDbOverlays? overlays)
    {
        OverlayIndex? index = OverlayIndex.Build(overlays);
        if (index != null)
            return FirstEmptyRowWithIndex(container, dbType, count, index);
        return FirstEmptyRowCore(
            container,
            dbType,
            count,
            (row, column) => TableText(container, dbType, row, column),
            (row, column) => TableNum(container, dbType, row, column));
    }

    /// <summary>Current row count, including a runtime 250 row-count write.</summary>
    public int RowCount(DbContainer container, int dbType)
    {
        if (_rowCounts.TryGetValue((container, dbType), out int count)) return count;
        if (!_tables.TryGetValue(container, out var tables)) return 0;
        return dbType >= 0 && dbType < tables.Count ? tables[dbType].Rows.Count : 0;
    }

    /// <summary>Map editor labels to .dat indices; SysDatabase always stays numeric.</summary>
    public (int Type, int Column) ResolveLabels(
        DbContainer container, int dbType, int column, string? typeLabel, string? fieldLabel)
    {
        if (container == DbContainer.Sys) return (dbType, column);
        if (string.IsNullOrEmpty(typeLabel) && string.IsNullOrEmpty(fieldLabel)) return (dbType, column);
        if (!_projectLabelIndices.TryGetValue(container, out var index)) return (dbType, column);

        string wantedType = NormaliseLabel(typeLabel);
        if (wantedType.Length > 0 && index.TypeByLabel.TryGetValue(wantedType, out int resolvedType))
        {
            dbType = resolvedType;
        }

        string wantedField = NormaliseLabel(fieldLabel);
        if (wantedField.Length == 0) return (dbType, column);
        if (dbType < 0 || dbType >= index.FieldByLabel.Length) return (dbType, column);
        var fieldMap = index.FieldByLabel[dbType];
        if (fieldMap != null && fieldMap.TryGetValue(wantedField, out int resolvedColumn))
        {
            return (dbType, resolvedColumn);
        }
        return (dbType, column);
    }

    public DbValue? Execute(DbOp op)
    {
        if (op.Direction == DbDirection.Read) return Read(op);
        Write(op);
        return null;
    }

    public DbValue? Read(DbOp op) => ReadWithSource(op, index: null, overlays: null, liveRuntime: true);

    public bool TryReadInt(DbContainer container, int dbType, int row, int column, out int value)
    {
        if (row == RowCountQuery)
        {
            value = RowCount(container, dbType);
            return true;
        }
        if (column == FirstEmptyColumn)
        {
            value = FirstEmptyRow(container, dbType);
            return true;
        }
        if (column < 0)
        {
            value = 0;
            return true;
        }
        if (TryEngineNum(container, dbType, row, column, out value)) return true;
        if (TryEngineText(container, dbType, row, column, out _))
        {
            value = 0;
            return false;
        }
        bool hasTable = _tables.TryGetValue(container, out var tables)
            && dbType >= 0 && dbType < tables.Count;
        if (hasTable && RowExists(container, dbType, row))
        {
            if (TryTableNum(container, dbType, row, column, out value)) return true;
            if (TryTableText(container, dbType, row, column, out _))
            {
                value = 0;
                return false;
            }
        }
        if (row >= ExtensionRowBase
            || (row >= 0 && _rowCounts.ContainsKey((container, dbType)))
            || (FieldCount(container, dbType) is int fieldCount && fieldCount >= 0 && column >= fieldCount))
        {
            value = 0;
            return true;
        }
        value = 0;
        return false;
    }

    private void Write(DbOp op)
    {
        var container = op.Container;
        var (dbType, column) = ResolveLabels(container, op.DbType, op.ItemId, op.TypeLabel, op.FieldLabel);
        int row = op.DataId;
        if (row == RowCountSet)
        {
            if (op.Source is { IsString: false }) SetRowCount(container, dbType, op.Source.Num);
            return;
        }
        if (column == RowClearColumn)
        {
            ClearRow(container, dbType, row);
            return;
        }
        if (row < 0 || column < 0 || op.Source == null) return;
        if (op.Source.IsString)
        {
            SetText(container, dbType, row, column, op.Source.Str);
            return;
        }

        int current = 0;
        if (TryEngineNum(container, dbType, row, column, out int overlay))
        {
            current = overlay;
        }
        else if (RowExists(container, dbType, row)
                 && TryTableNum(container, dbType, row, column, out int fileValue))
        {
            current = fileValue;
        }
        SetNum(container, dbType, row, column, CombineCell(op.Op, current, op.Source.Num));
    }

    private static int CombineCell(byte op, int current, int operand) => op switch
    {
        1 => unchecked(current + operand),
        2 => unchecked(current - operand),
        3 => unchecked(current * operand),
        4 => operand == 0 ? current : (current == int.MinValue && operand == -1 ? int.MinValue : current / operand),
        5 => operand == 0 ? current : (current == int.MinValue && operand == -1 ? 0 : current % operand),
        6 => Math.Max(current, operand),
        7 => Math.Min(current, operand),
        _ => operand
    };

    private void SetRowCount(DbContainer container, int dbType, int count)
    {
        const int FilterRebuildThreshold = 64;
        count = Math.Clamp(count, 0, MaxRowCount);
        int prevCount = _rowCounts.TryGetValue((container, dbType), out int existing)
            ? existing
            : BaseRowCount(container, dbType);
        _rowCounts[(container, dbType)] = count;
        if (count >= prevCount && _cells.Count < FilterRebuildThreshold && _texts.Count < FilterRebuildThreshold)
            return;
        if (_cells.Count > 0)
        {
            List<(DbContainer, int, int, int)>? staleCells = null;
            foreach (var key in _cells.Keys)
            {
                if (key.Item1 == container && key.Item2 == dbType && key.Item3 >= count && key.Item3 >= 0)
                    (staleCells ??= new()).Add(key);
            }
            if (staleCells != null)
            {
                foreach (var key in staleCells) _cells.Remove(key);
            }
        }
        if (_texts.Count > 0)
        {
            List<(DbContainer, int, int, int)>? staleTexts = null;
            foreach (var key in _texts.Keys)
            {
                if (key.Item1 == container && key.Item2 == dbType && key.Item3 >= count && key.Item3 >= 0)
                    (staleTexts ??= new()).Add(key);
            }
            if (staleTexts != null)
            {
                foreach (var key in staleTexts) RemoveOverlayText(key);
            }
        }
    }

    private bool ClearRow(DbContainer container, int dbType, int row)
    {
        if (row < 0) return false;
        if (!_tables.TryGetValue(container, out var tables)) return false;
        if (dbType < 0 || dbType >= tables.Count) return false;
        var table = tables[dbType];
        for (int column = 0; column < table.Fields.Length; column++)
        {
            var key = (container, dbType, row, column);
            _cells.Remove(key);
            RemoveOverlayText(key);
        }
        for (int column = 0; column < table.Fields.Length; column++)
        {
            if (table.Fields[column].IsString)
            {
                if (TableText(container, dbType, row, column).Length > 0)
                    TrySetOverlayText((container, dbType, row, column), "");
            }
            else if (TableNum(container, dbType, row, column) != 0)
            {
                TrySetOverlayNum((container, dbType, row, column), 0);
            }
        }
        return true;
    }

    private bool SetNum(DbContainer container, int dbType, int row, int column, int value)
    {
        if (!IsValidColumn(container, dbType, column))
            return false;
        if (column >= 0 && column < FieldCount(container, dbType))
        {
            // A numeric write never overwrites a text cell that already has text,
            // matching Databases::set_num in db.rs.
            var field = _tables[container][dbType].Fields[column];
            if (field.IsString)
            {
                string text = _texts.TryGetValue((container, dbType, row, column), out string? overlay)
                    ? overlay
                    : TableText(container, dbType, row, column);
                if (text.Length > 0) return false;
            }
        }
        return TrySetOverlayNum((container, dbType, row, column), value);
    }

    private void SetText(DbContainer container, int dbType, int row, int column, string value)
    {
        if (!IsValidColumn(container, dbType, column))
            return;
        if (column >= 0 && column < FieldCount(container, dbType))
        {
            var field = _tables[container][dbType].Fields[column];
            if (!field.IsString)
            {
                if (int.TryParse(value, System.Globalization.NumberStyles.Integer,
                        System.Globalization.CultureInfo.InvariantCulture, out int parsed))
                {
                    SetNum(container, dbType, row, column, parsed);
                }
                return;
            }
        }
        TrySetOverlayText((container, dbType, row, column), value);
    }

    private int FirstEmptyRow(DbContainer container, int dbType) =>
        FirstEmptyRowCore(
            container,
            dbType,
            RowCount(container, dbType),
            (row, column) => _texts.TryGetValue((container, dbType, row, column), out var overlay)
                ? overlay
                : TableText(container, dbType, row, column),
            (row, column) => _cells.TryGetValue((container, dbType, row, column), out var overlay)
                ? overlay
                : TableNum(container, dbType, row, column));

    private int FirstEmptyRowCore(
        DbContainer container,
        int dbType,
        int count,
        Func<int, int, string> readText,
        Func<int, int, int> readNum)
    {
        if (count <= 0) return 0;
        int rowLimit = Math.Min(count, MaxRowCount);
        int fieldCount = FieldCount(container, dbType);
        if (fieldCount <= 0) return 0;
        var fields = _tables[container][dbType].Fields;
        var budgetHook = StepBudgetCharge;
        int totalSteps = 0;
        int pendingBudgetSteps = 0;
        for (int row = 0; row < rowLimit; row++)
        {
            bool empty = true;
            for (int column = 0; column < fieldCount; column++)
            {
                totalSteps++;
                pendingBudgetSteps++;
                if (totalSteps > MaxFirstEmptySteps)
                {
                    if (pendingBudgetSteps > 0)
                        budgetHook?.Invoke(pendingBudgetSteps);
                    return rowLimit;
                }
                if (fields[column].IsString)
                {
                    if (readText(row, column).Length != 0) { empty = false; break; }
                }
                else
                {
                    if (readNum(row, column) != 0) { empty = false; break; }
                }
            }
            if (empty)
            {
                if (pendingBudgetSteps > 0)
                    budgetHook?.Invoke(pendingBudgetSteps);
                return row;
            }
            if ((row & 0xFF) == 0xFF && budgetHook != null && pendingBudgetSteps > 0)
            {
                if (!budgetHook(pendingBudgetSteps))
                    return rowLimit;
                pendingBudgetSteps = 0;
            }
        }
        if (pendingBudgetSteps > 0)
            budgetHook?.Invoke(pendingBudgetSteps);
        return rowLimit;
    }

    private bool TryEngineNum(DbContainer container, int dbType, int row, int column, out int value)
    {
        if (_cells.TryGetValue((container, dbType, row, column), out value)) return true;
        return _engineCells.TryGetValue((container, dbType, row, column), out value);
    }

    private bool TryEngineText(DbContainer container, int dbType, int row, int column, out string value)
    {
        if (_texts.TryGetValue((container, dbType, row, column), out string? text))
        {
            value = text;
            return true;
        }
        if (_engineTexts.TryGetValue((container, dbType, row, column), out string? engine))
        {
            value = engine;
            return true;
        }
        value = "";
        return false;
    }

    private bool TryTableNum(DbContainer container, int dbType, int row, int column, out int value)
    {
        value = 0;
        if (!_tables.TryGetValue(container, out var tables)) return false;
        if (dbType < 0 || dbType >= tables.Count) return false;
        var table = tables[dbType];
        if (row < 0 || row >= table.Rows.Count || column < 0 || column >= table.Fields.Length) return false;
        var field = table.Fields[column];
        if (field.IsString || field.Index < 0 || field.Index >= table.Rows[row].Numbers.Length) return false;
        value = table.Rows[row].Numbers[field.Index];
        return true;
    }

    private bool TryTableText(DbContainer container, int dbType, int row, int column, out string value)
    {
        value = "";
        if (!_tables.TryGetValue(container, out var tables)) return false;
        if (dbType < 0 || dbType >= tables.Count) return false;
        var table = tables[dbType];
        if (row < 0 || row >= table.Rows.Count || column < 0 || column >= table.Fields.Length) return false;
        var field = table.Fields[column];
        if (!field.IsString || field.Index < 0 || field.Index >= table.Rows[row].Strings.Length) return false;
        value = table.Rows[row].Strings[field.Index] ?? "";
        return true;
    }

    private string TableText(DbContainer container, int dbType, int row, int column)
        => TryTableText(container, dbType, row, column, out string text) ? text : "";

    /// <summary>Engine cells first, then the .dat table, like <see cref="Read"/>.</summary>
    public string ReadText(DbContainer container, int dbType, int row, int column)
    {
        if (TryEngineText(container, dbType, row, column, out string text)) return text;
        return TableText(container, dbType, row, column);
    }

    public int ApplySavedCells(IEnumerable<LegacySaveImporter.DatabaseCell> cells)
    {
        int written = 0;
        foreach (var cell in cells)
        {
            if (SetNum(DbContainer.CData, cell.Type, cell.Row, cell.Column, cell.Value)) written++;
        }
        return written;
    }

    public int ApplySavedTextCells(IEnumerable<LegacySaveImporter.DatabaseTextCell> cells)
    {
        int written = 0;
        foreach (var cell in cells)
        {
            SetText(DbContainer.CData, cell.Type, cell.Row, cell.Column, cell.Value);
            written++;
        }
        return written;
    }

    private int TableNum(DbContainer container, int dbType, int row, int column)
        => TryTableNum(container, dbType, row, column, out int number) ? number : 0;

    private bool RowExists(DbContainer container, int dbType, int row)
        => row >= 0 && row < RowCount(container, dbType);

    internal static bool IsTextDestination(int? destination)
        => destination is int raw && Magic.Decode(raw).IsStringSlot;

    private static readonly DbValue EmptyStr = DbValue.EmptyString;
    private static readonly DbValue EmptyNum = DbValue.FromInt(0);

    private static DbValue EmptyLike(bool wantsText) => wantsText ? EmptyStr : EmptyNum;
    private static DbValue NumValue(int value) => DbValue.FromInt(value);
    private static DbValue StrValue(string value) => DbValue.FromString(value);

    private static string NormaliseLabel(string? label)
    {
        if (string.IsNullOrEmpty(label)) return "";
        return label.TrimEnd('\0')
            .Replace('—', '-')
            .Replace('―', '-')
            .Replace('　', ' ')
            .Trim();
    }
}
