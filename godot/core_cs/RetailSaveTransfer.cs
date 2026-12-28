using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;

namespace Lwsmf.Core;

/// <summary>
/// Bidirectional conversion between native JSON <see cref="SaveState"/> slots and retail
/// WOLF RPG <c>.sav</c> / <c>System.sav</c> binaries without mutating the live VM session.
/// </summary>
internal sealed class RetailSaveTransfer
{
    public const int MaxVisibleSaveSlots = 32;
    public const long MaxBatchDecompressedBytes = 32L * 1024L * 1024L;

    private readonly IVmSession _vm;
    private readonly string _dataPath;
    private readonly SaveSlotStore _saveStore;
    private GameDatabase? _cachedFallbackDb;

    public RetailSaveTransfer(IVmSession vm, string dataPath, SaveSlotStore saveStore)
    {
        _vm = vm;
        _dataPath = dataPath;
        _saveStore = saveStore;
    }

    private GameDatabase? ResolveExportDatabase()
    {
        if (_vm.DatabaseStore is { HasCData: true } liveDb)
        {
            return liveDb;
        }
        if (_cachedFallbackDb is { HasCData: true })
        {
            return _cachedFallbackDb;
        }
        if (!string.IsNullOrWhiteSpace(_dataPath))
        {
            string? dataDir = Path.GetDirectoryName(_dataPath);
            if (!string.IsNullOrEmpty(dataDir))
            {
                GameDatabase? loaded = GameDatabase.Load(Path.Combine(dataDir, "database.json"));
                if (loaded is { HasCData: true })
                {
                    _cachedFallbackDb = loaded;
                    return loaded;
                }
            }
        }
        return null;
    }

    private static bool IsWolfFormat(string formatId) =>
        string.Equals(formatId, SaveFormatIds.SteamWolf, StringComparison.OrdinalIgnoreCase)
        || string.Equals(formatId, SaveFormatIds.DlsiteWolf, StringComparison.OrdinalIgnoreCase);

    public string LastImportNotice { get; private set; } = "";

    public bool ImportRetailSaveToSlot(string savPath, int slot, out SaveAuditReport? auditResult, out string error)
    {
        LastImportNotice = "";
        auditResult = null;
        if (slot < 1 || slot > MaxVisibleSaveSlots)
        {
            error = $"save slot {slot} out of range (must be 1..{MaxVisibleSaveSlots})";
            return false;
        }
        if (string.IsNullOrWhiteSpace(savPath))
        {
            error = $"retail save file not found: {savPath}";
            return false;
        }

        LegacySaveImporter.SlotResult imported;
        try
        {
            imported = LegacySaveImporter.ImportFile(savPath, Math.Max(0, slot - 1), rejectBadChecksum: true);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            error = $"retail save file not found: {savPath}";
            return false;
        }
        catch (Exception ex)
        {
            error = "retail import failed: " + ex.Message;
            return false;
        }

        if (!imported.ChecksumOk)
        {
            error = "retail import failed: checksum mismatch";
            return false;
        }

        LegacySaveImporter.RecoveredData data = imported.Recovered;
        List<int> numbers = BuildRetailVarsList(data);
        List<int> sysVars = BuildRetailSysVarsList(data);

        string mapPath = _vm.MapPath(1);
        MapDefinition? map1 = mapPath.Length > 0
            ? ProgramLoader.LoadMap(_dataPath, mapPath, null)
            : ProgramLoader.LoadMap(_dataPath, "SampleMapA.mps", 1005);

        var state = new SaveState
        {
            SavedAt = DateTime.UtcNow.ToString("o"),
            // Preserve raw uint so ValidateSaveJson rejects > int.MaxValue retail saves.
            PlayFrames = data.PlayTime.Frames,
            MapId = map1?.Id ?? 1005,
            MapFile = map1?.File ?? "SampleMapA.mps",
            LeaderX = 0,
            LeaderY = 0,
            Facing = 2,
            Vars = numbers,
            StrVars = new List<string>(data.StringVars),
            SysVars = sysVars,
            Part1BitmapWords = data.Part1BitmapWords.Length > 0 ? data.Part1BitmapWords : null,
            Part2TrailerBase64 = data.Part2Trailer is { Length: > 0 } trailer ? Convert.ToBase64String(trailer) : null,
            SourceFormat = imported.FileVersion >= LegacySaveExporter.Dlsite141FileVersion
                ? SaveFormatIds.DlsiteWolf
                : SaveFormatIds.SteamWolf,
            SourceVersion = imported.FileVersion,
            LossManifest = imported.LossManifest,
        };

        foreach (KeyValuePair<int, SelfVars> bank in BuildCommonSelfFromRetail(data))
        {
            state.CommonSelf.Add(SaveSlotStore.SavedSelf(bank.Key, bank.Value));
        }

        // Preserve retail map-1 event self-vars (including Ev3 one-time migration flags)
        // while keeping new-game setup event 0 disabled so load never resets the day.
        ApplyRetailMapEventSelfVars(state, data);

        var audit = new SaveAuditReport { SourceKind = SaveAuditSource.RetailImport };
        audit.EncodingWarnings.AddRange(imported.EncodingWarnings);

        List<SavedPicture> sanitizedPics = SaveMigrator.SanitizeRestoredPictures(data.PictureStates, audit);
        var picByNum = new Dictionary<int, SavedPicture>(sanitizedPics.Count);
        foreach (SavedPicture pic in sanitizedPics)
        {
            picByNum[pic.Number] = pic;
        }
        foreach (SavedPicture pic in picByNum.Values)
        {
            if (state.Pictures.Count >= SaveCodec.MaxPictures) break;
            state.Pictures.Add(pic);
        }

        state.DbOverlays = BuildRetailDbOverlays(data);
        AddRetailAudio(state.Audio, data);

        SaveMigrator.Normalize(state, audit);
        SaveMigrator.ApplyRetailPostLoadTriggerIfNeeded(state, audit);
        SaveMigrator.InspectSuspiciousLocks(state.Vars, audit);

        if (!SaveSlotStore.ValidateSaveState(state, out string validationError))
        {
            error = "converted save failed validation: " + validationError;
            return false;
        }
        if (!ValidateImportMapExists(state, out error))
        {
            return false;
        }

        if (!WriteImportedSlotAndSyncSystem(state, slot, out error))
        {
            return false;
        }

        auditResult = audit;
        error = "";
        return true;
    }

    public static bool ValidateRetailSave(string savPath, out string error) =>
        LegacySaveImporter.ValidateFile(savPath, out error);

    public bool ImportRetailSystemSaveTo(string savPath, string targetFileName, out string error)
    {
        if (string.IsNullOrWhiteSpace(savPath))
        {
            error = "retail system save file not found";
            return false;
        }
        string cleanLeaf = Path.GetFileName((targetFileName ?? "").Replace('\\', '/'));
        string saveTarget = cleanLeaf.Equals("system2.sav", StringComparison.OrdinalIgnoreCase)
            || cleanLeaf.Equals("system2.json", StringComparison.OrdinalIgnoreCase)
            ? "save/system2.sav"
            : "Save/System.sav";

        LegacySaveImporter.SlotResult parsed;
        try
        {
            parsed = LegacySaveImporter.ImportFile(savPath, 0, rejectBadChecksum: true);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            error = "retail system save file not found";
            return false;
        }
        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException or IOException or UnauthorizedAccessException)
        {
            error = "retail system save import failed: " + ex.Message;
            return false;
        }

        var data = parsed.Recovered;
        var state = new SaveState
        {
            SavedAt = DateTime.UtcNow.ToString("o"),
            // Preserve raw uint so ValidateSaveJson rejects > int.MaxValue retail saves.
            PlayFrames = data.PlayTime.Frames,
            Vars = BuildRetailVarsList(data),
            StrVars = new List<string>(data.StringVars),
            SysVars = BuildRetailSysVarsList(data),
            DbOverlays = BuildRetailDbOverlays(data),
            Part1BitmapWords = data.Part1BitmapWords.Length > 0 ? data.Part1BitmapWords : null,
            Part2TrailerBase64 = data.Part2Trailer is { Length: > 0 } trailer ? Convert.ToBase64String(trailer) : null,
            SourceFormat = parsed.FileVersion >= LegacySaveExporter.Dlsite141FileVersion
                ? SaveFormatIds.DlsiteWolf
                : SaveFormatIds.SteamWolf,
            SourceVersion = parsed.FileVersion,
            LossManifest = parsed.LossManifest,
        };
        foreach (KeyValuePair<int, SelfVars> bank in BuildCommonSelfFromRetail(data))
        {
            state.CommonSelf.Add(SaveSlotStore.SavedSelf(bank.Key, bank.Value));
        }

        SaveMigrator.Normalize(state);
        if (!SaveSlotStore.ValidateSaveState(state, out string validationError))
        {
            error = "converted system save failed validation: " + validationError;
            return false;
        }

        string systemPath = _saveStore.ResolveSaveTarget(new SaveTarget(saveTarget));
        try
        {
            SaveCodec.Write(systemPath, state);
            _saveStore.InvalidateSaveCache(systemPath);
        }
        catch (Exception ex)
        {
            error = "system save write failed: " + ex.Message;
            return false;
        }

        error = "";
        return true;
    }

    public bool ExportSlotToRetailSav(int slot, string destPath, out string error)
    {
        if (slot < 1 || slot > MaxVisibleSaveSlots)
        {
            error = $"slot {slot} out of range (1..{MaxVisibleSaveSlots})";
            return false;
        }
        if (string.IsNullOrWhiteSpace(destPath))
        {
            error = "destination path is empty";
            return false;
        }
        string srcPath = _saveStore.SlotSavePath(slot);
        SaveState? state = SaveCodec.Read(srcPath);
        if (state == null)
        {
            error = $"save slot {slot:00} not found or unreadable";
            return false;
        }
        GameDatabase? exportDb = ResolveExportDatabase();
        if (exportDb == null)
        {
            error = "retail export failed: game database (database.json) with CDataBase is required";
            return false;
        }
        try
        {
            byte[] encoded = LegacySaveExporter.ExportSaveState(state, exportDb, "");
            LegacySaveExporter.WriteAtomic(destPath, encoded);
            error = "";
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            error = "retail export failed: " + ex.Message;
            return false;
        }
    }

    public bool ExportSystemTargetToRetailSav(string saveTarget, string destPath, string label, out string error)
    {
        if (string.IsNullOrWhiteSpace(destPath))
        {
            error = "destination path is empty";
            return false;
        }
        string systemPath = _saveStore.ResolveSaveTarget(new SaveTarget(saveTarget));
        SaveState? state = SaveCodec.Read(systemPath);
        if (state == null)
        {
            error = $"{Path.GetFileName(systemPath)} not found or unreadable";
            return false;
        }
        GameDatabase? exportDb = ResolveExportDatabase();
        if (exportDb == null)
        {
            error = "retail system export failed: game database (database.json) with CDataBase is required";
            return false;
        }
        try
        {
            byte[] encoded = LegacySaveExporter.ExportSystemState(state, label, LegacySaveExporter.SteamFileVersion, exportDb);
            LegacySaveExporter.WriteAtomic(destPath, encoded);
            error = "";
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            error = "retail system export failed: " + ex.Message;
            return false;
        }
    }

    public bool ExportAllToRetailSavDir(string destDir, bool includeThumbnails, out int exportedCount, out string error)
    {
        exportedCount = 0;
        if (string.IsNullOrWhiteSpace(destDir))
        {
            error = "destination directory is empty";
            return false;
        }
        string saveDir = Path.GetDirectoryName(_saveStore.SavePath) ?? ".";
        if (!Directory.Exists(saveDir))
        {
            error = "save directory does not exist";
            return false;
        }

        string stagingDir = CreateExportStagingDir(destDir, out string stagingErr);
        if (string.IsNullOrEmpty(stagingDir))
        {
            error = stagingErr;
            return false;
        }

        try
        {
            for (int slot = 1; slot <= MaxVisibleSaveSlots; slot++)
            {
                string srcPath = _saveStore.SlotSavePath(slot);
                if (!SaveCodec.Exists(srcPath)) continue;
                string outSav = Path.Combine(stagingDir, $"SaveData{slot:00}.sav");
                if (!ExportSlotToRetailSav(slot, outSav, out string slotErr))
                {
                    error = slotErr;
                    CleanupExportStagingDir(stagingDir);
                    exportedCount = 0;
                    return false;
                }
                exportedCount++;
                if (includeThumbnails)
                {
                    exportedCount += CopySlotThumbnailIfPresent(saveDir, stagingDir, slot);
                }
            }

            foreach (var (sysTarget, outLeaf, label) in new[]
            {
                ("Save/System.sav", "System.sav", "LWSMF System"),
                ("save/system2.sav", "system2.sav", "LWSMF System2")
            })
            {
                string systemPath = _saveStore.ResolveSaveTarget(new SaveTarget(sysTarget));
                if (SaveCodec.Exists(systemPath))
                {
                    if (!ExportSystemTargetToRetailSav(sysTarget, Path.Combine(stagingDir, outLeaf), label, out string sysErr))
                    { error = sysErr; CleanupExportStagingDir(stagingDir); exportedCount = 0; return false; }
                    exportedCount++;
                }
            }

            if (exportedCount == 0)
            {
                error = "no save slots found to export";
                CleanupExportStagingDir(stagingDir);
                exportedCount = 0;
                return false;
            }

            if (!PromoteExportStagingDir(stagingDir, destDir, out string promoteErr))
            {
                CleanupExportStagingDir(stagingDir);
                exportedCount = 0;
                error = promoteErr;
                return false;
            }
            CleanupExportStagingDir(stagingDir);
            error = "";
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            CleanupExportStagingDir(stagingDir);
            exportedCount = 0;
            error = "batch retail export failed: " + ex.Message;
            return false;
        }
    }

    private const string ExportStagingDirMarker = ".lwsmf_export_tmp_";
    private const string ExportBackupDirMarker = ".lwsmf_export_backup_";

    /// <summary>Stage exports in a sibling directory so promotion stays a same-volume rename.</summary>
    private static string CreateExportStagingDir(string destDir, out string error)
    {
        error = "";
        try
        {
            string fullDest = Path.GetFullPath(destDir);
            string? parent = Path.GetDirectoryName(fullDest);
            if (string.IsNullOrEmpty(parent))
            {
                parent = ".";
            }
            Directory.CreateDirectory(parent);
            string leaf = Path.GetFileName(fullDest);
            if (string.IsNullOrEmpty(leaf))
            {
                leaf = "export";
            }
            string staging = Path.Combine(parent, leaf + ExportStagingDirMarker + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(staging);
            return staging;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            error = "failed to create export staging directory: " + ex.Message;
            return "";
        }
    }

    private static void CleanupExportStagingDir(string stagingDir)
    {
        if (string.IsNullOrEmpty(stagingDir)) return;
        try
        {
            if (Directory.Exists(stagingDir))
            {
                Directory.Delete(stagingDir, true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>Move staged exports into the destination; a partial promotion is rolled back so no half set remains.</summary>
    internal static bool PromoteExportStagingDir(string stagingDir, string destDir, out string error)
    {
        error = "";
        string backupDir = "";
        var promotionStates = new List<(string Destination, string? BackupPath, bool NewFileInstalled)>();
        try
        {
            string fullDest = Path.GetFullPath(destDir);
            Directory.CreateDirectory(fullDest);
            backupDir = Path.Combine(fullDest, ExportBackupDirMarker + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(backupDir);
            string[] stagedFiles = Directory.GetFiles(stagingDir);
            Array.Sort(stagedFiles, StringComparer.Ordinal);
            foreach (string src in stagedFiles)
            {
                if (!RegularFileIo.IsRegularFile(src)) throw new IOException("refusing non-regular staged export file");
                string dst = Path.Combine(fullDest, Path.GetFileName(src));
                string? backupPath = null;
                if (File.Exists(dst))
                {
                    if ((File.GetAttributes(dst) & FileAttributes.ReparsePoint) != 0) throw new IOException("refusing reparse point export destination");
                    backupPath = Path.Combine(backupDir, Path.GetFileName(dst));
                    File.Move(dst, backupPath, overwrite: false);
                }
                int stateIndex = promotionStates.Count;
                promotionStates.Add((dst, backupPath, false));
                File.Move(src, dst, overwrite: false);
                promotionStates[stateIndex] = (dst, backupPath, true);
            }
            CleanupExportStagingDir(backupDir);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            bool rollbackComplete = true;
            for (int i = promotionStates.Count - 1; i >= 0; i--)
            {
                var state = promotionStates[i];
                try
                {
                    if (state.NewFileInstalled && File.Exists(state.Destination) && (File.GetAttributes(state.Destination) & FileAttributes.ReparsePoint) == 0)
                        File.Delete(state.Destination);
                    if (!string.IsNullOrEmpty(state.BackupPath) && File.Exists(state.BackupPath) && (File.GetAttributes(state.BackupPath) & FileAttributes.ReparsePoint) == 0)
                        File.Move(state.BackupPath, state.Destination, overwrite: false);
                }
                catch (Exception rollbackEx) when (rollbackEx is IOException or UnauthorizedAccessException) { rollbackComplete = false; }
            }
            if (rollbackComplete) CleanupExportStagingDir(backupDir);
            error = "failed to move exported files into destination: " + ex.Message;
            if (!rollbackComplete)
            {
                error += "; rollback incomplete, previous files retained in export backup directory";
            }
            return false;
        }
    }

    internal static bool TryDecompressWithinBundleBudget(
        string payload,
        ref long totalDecompressedBytes,
        out string? decompressed,
        out string budgetError)
    {
        decompressed = null;
        budgetError = "";
        long remainingBytes = MaxBatchDecompressedBytes - totalDecompressedBytes;
        int allowedChars = (int)Math.Min(LzStringCodec.DefaultMaxOutputChars, remainingBytes / sizeof(char));
        if (allowedChars <= 0)
        {
            budgetError = $"exceeds batch decompression budget ({MaxBatchDecompressedBytes} bytes)";
            return false;
        }
        string? result = LzStringCodec.DecompressFromBase64(payload, allowedChars);
        if (string.IsNullOrEmpty(result))
        {
            if (allowedChars < LzStringCodec.DefaultMaxOutputChars)
            {
                budgetError = $"failed LZString decompression or exceeds batch decompression budget ({MaxBatchDecompressedBytes} bytes)";
            }
            return false;
        }
        long byteCount = (long)result.Length * sizeof(char);
        if (totalDecompressedBytes + byteCount > MaxBatchDecompressedBytes)
        {
            budgetError = $"exceeds batch decompression budget ({MaxBatchDecompressedBytes} bytes)";
            return false;
        }
        totalDecompressedBytes += byteCount;
        decompressed = result;
        return true;
    }

    private static string? ResolveExistingFileCaseInsensitive(string dir, string fileName)
    {
        string exact = Path.Combine(dir, fileName);
        if (File.Exists(exact)) return exact;
        try
        {
            foreach (string existing in Directory.EnumerateFiles(dir))
            {
                if (string.Equals(Path.GetFileName(existing), fileName, StringComparison.OrdinalIgnoreCase))
                    return existing;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
        }
        return null;
    }

    public static Dictionary<int, SelfVars> BuildCommonSelfFromRetail(LegacySaveImporter.RecoveredData data)
    {
        var result = new Dictionary<int, SelfVars>();
        foreach (KeyValuePair<int, int[]> pair in data.CommonSelfNumbers)
        {
            var bank = new SelfVars();
            bool any = false;
            for (int i = 0; i < pair.Value.Length; i++)
            {
                if (pair.Value[i] == 0) continue;
                bank.Set(600 + i, pair.Value[i]);
                any = true;
            }
            if (any) result[pair.Key] = bank;
        }
        foreach (KeyValuePair<int, string[]> pair in data.CommonSelfStrings)
        {
            SelfVars? bank = result.GetValueOrDefault(pair.Key);
            for (int i = 0; i < pair.Value.Length; i++)
            {
                if (string.IsNullOrEmpty(pair.Value[i])) continue;
                if (bank == null)
                {
                    bank = new SelfVars();
                    result[pair.Key] = bank;
                }
                bank.SetStr(605 + i, pair.Value[i]);
            }
        }
        return result;
    }

    public static List<int> BuildRetailVarsList(LegacySaveImporter.RecoveredData data)
    {
        int count = WolfIds.VarPollMax;
        foreach (string key in data.Variables.Keys)
        {
            if (int.TryParse(key, NumberStyles.Integer, CultureInfo.InvariantCulture, out int idx) && idx >= count && idx < Variables.MaxSlots)
                count = idx + 1;
        }
        var numbers = new List<int>(count);
        for (int i = 0; i < count; i++) numbers.Add(0);
        foreach (KeyValuePair<string, int> pair in data.Variables)
        {
            if (int.TryParse(pair.Key, NumberStyles.Integer, CultureInfo.InvariantCulture, out int index) && index >= 0 && index < numbers.Count)
            {
                numbers[index] = pair.Value;
            }
        }
        return numbers;
    }

    public static List<int> BuildRetailSysVarsList(LegacySaveImporter.RecoveredData data)
    {
        if (data.SysVars is { Length: > 0 })
        {
            return new List<int>(data.SysVars);
        }
        var sysVars = new List<int>();
        if (data.ChoiceAnchor is { Length: >= 2 })
        {
            int needed = Math.Max(WolfIds.SysChoiceAnchorX, WolfIds.SysChoiceAnchorY) + 1;
            while (sysVars.Count < needed) sysVars.Add(0);
            sysVars[WolfIds.SysChoiceAnchorX] = data.ChoiceAnchor[0];
            sysVars[WolfIds.SysChoiceAnchorY] = data.ChoiceAnchor[1];
        }
        return sysVars;
    }

    public static Dictionary<int, SelfVars>? BuildRetailMapSelfVars(LegacySaveImporter.RecoveredData data)
    {
        if (!data.MapEventSelfVars.TryGetValue(1, out Dictionary<int, int[]>? map1Events) || map1Events.Count == 0)
            return null;
        var result = new Dictionary<int, SelfVars>(map1Events.Count);
        foreach (var pair in map1Events)
        {
            var sv = new SelfVars();
            for (int k = 0; k < pair.Value.Length; k++)
            {
                if (pair.Value[k] != 0) sv.Set(100 + k, pair.Value[k]);
            }
            result[pair.Key] = sv;
        }
        return result;
    }

    public static void ApplyRetailMapEventSelfVars(SaveState state, LegacySaveImporter.RecoveredData data)
    {
        Dictionary<int, SelfVars>? mapSelf = BuildRetailMapSelfVars(data);
        if (mapSelf != null)
        {
            foreach (var pair in mapSelf)
            {
                state.SelfVars.Add(SaveSlotStore.SavedSelf(pair.Key, pair.Value));
            }
        }
        EventSelfVars ev0Self = mapSelf != null && mapSelf.TryGetValue(0, out SelfVars? sv0)
            ? SaveSlotStore.SavedSelf(0, sv0)
            : new EventSelfVars { Id = 0 };
        state.MapEvents.Add(new SavedMapEvent
        {
            Id = 0,
            Active = null,
            InstanceId = null,
            Runs = false,
            Starts = 1,
            StartsOnPage = 1,
            Self = ev0Self,
        });
    }

    private SavedDbOverlays? BuildRetailDbOverlays(LegacySaveImporter.RecoveredData data) =>
        BuildRetailDbOverlays(data, _vm.DatabaseStore);

    public static SavedDbOverlays? BuildRetailDbOverlays(LegacySaveImporter.RecoveredData data, GameDatabase? db)
    {
        if (data.DatabaseRowCounts.Count == 0 && data.DatabaseCells.Count == 0 && data.DatabaseTextCells.Count == 0)
            return null;
        if (db != null)
        {
            return db.BuildSparseOverlays(data.DatabaseRowCounts, data.DatabaseCells, data.DatabaseTextCells);
        }
        var overlays = new SavedDbOverlays();
        foreach (var rc in data.DatabaseRowCounts)
        {
            if (rc.Key < 0 || rc.Value < 0) continue;
            overlays.RowCounts.Add(new SavedDbRowCount { Container = (int)DbContainer.CData, Type = rc.Key, Count = rc.Value });
        }
        foreach (var cell in data.DatabaseCells)
        {
            if (cell.Type < 0 || cell.Row < 0 || cell.Column < 0) continue;
            overlays.Nums.Add(new SavedDbNumCell
            {
                Container = (int)DbContainer.CData,
                Type = cell.Type,
                Row = cell.Row,
                Column = cell.Column,
                Value = cell.Value
            });
        }
        foreach (var cell in data.DatabaseTextCells)
        {
            if (cell.Type < 0 || cell.Row < 0 || cell.Column < 0) continue;
            overlays.Texts.Add(new SavedDbTextCell
            {
                Container = (int)DbContainer.CData,
                Type = cell.Type,
                Row = cell.Row,
                Column = cell.Column,
                Value = cell.Value
            });
        }
        return overlays;
    }

    /// <summary>Probe a save file by content and return a JSON-serialized <see cref="SaveProbeOutputDto"/>.</summary>
    public static string ProbeSaveFileJson(string path) =>
        JsonSerializer.Serialize(SaveFormatRegistry.ProbeFile(path), LwsmfJsonContext.Default.SaveProbeOutputDto);

    /// <summary>Auto-detect format by content and import a save file into <c>save_NN.json</c> without altering the live VM.</summary>
    public bool ImportSaveFileToSlot(string path, int slot, out SaveAuditReport? auditResult, out string error)
    {
        LastImportNotice = "";
        auditResult = null;
        if (slot < 1 || slot > MaxVisibleSaveSlots)
        {
            error = $"save slot {slot} out of range (must be 1..{MaxVisibleSaveSlots})";
            return false;
        }
        if (string.IsNullOrWhiteSpace(path))
        {
            error = $"save file not found: {path}";
            return false;
        }

        byte[] raw;
        try
        {
            raw = BoundedFileReader.ReadBytes(path, SaveCodec.MaxSaveBytes);
            if (raw.Length == 0)
            {
                error = "save file is empty";
                return false;
            }
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            error = $"save file not found: {path}";
            return false;
        }
        catch (BoundedFileTooLargeException)
        {
            error = $"save file exceeds {SaveCodec.MaxSaveBytes} bytes";
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            error = "failed to read save file: " + ex.Message;
            return false;
        }

        string fileName = Path.GetFileName(path);
        var (adapter, probe) = SaveFormatRegistry.Probe(raw, new SaveProbeContext { FileName = fileName });
        if (adapter == null || probe.Match == SaveMatch.None)
        {
            error = string.IsNullOrEmpty(probe.Reason) ? "unrecognized save format" : probe.Reason;
            return false;
        }
        if (!probe.IsImportable)
        {
            error = string.IsNullOrEmpty(probe.Reason) ? "save file is metadata-only and cannot be imported" : probe.Reason;
            return false;
        }
        if (probe.IsBundle)
        {
            error = adapter.FormatId == SaveFormatIds.R24Wsv
                ? "file is a multi-slot WOLFSAVE-B1 bundle; use ImportR24BundleToSaveDir"
                : "file is a multi-slot HBOX bundle; use ImportHboxBundleToSaveDir";
            return false;
        }
        if (probe.IsSystem)
        {
            error = "system save file cannot be imported into a gameplay slot; use ImportSystemSaveFile";
            return false;
        }

        (int mapId, string mapFile) = ResolveSafeBedroomMap();
        Dictionary<int, int>? commonVars = adapter.FormatId == SaveFormatIds.HboxRmmv
            ? TryReadHboxCommonFromSystemJson()
            : null;

        SaveImportResult imported = adapter.Import(raw, new SaveImportContext
        {
            Database = _vm.DatabaseStore,
            SlotIndex = Math.Max(0, slot - 1),
            IsSystem = false,
            MapId = mapId,
            MapFile = mapFile,
            FileName = fileName,
            CommonVariables = commonVars
        });
        if (!imported.Ok || imported.State == null)
        {
            error = string.IsNullOrEmpty(imported.Error) ? "save import failed" : imported.Error;
            return false;
        }

        if (adapter.FormatId == SaveFormatIds.HboxRmmv && imported.State.PlayFrames <= 0)
        {
            TryBackfillPlayFramesFromSiblingGlobal(path, fileName, slot, imported.State);
        }

        if (!ValidateImportMapExists(imported.State, out error))
        {
            return false;
        }

        if (!WriteImportedSlotAndSyncSystem(imported.State, slot, out error))
        {
            return false;
        }

        if (adapter.FormatId == SaveFormatIds.HboxRmmv && imported.Losses.Categories.Count > 0)
        {
            LastImportNotice = $"HBOX import: {imported.Losses.Categories.Count} non-transferable categories (safe bedroom landing)";
        }
        else if (imported.Issues.Count > 0)
        {
            LastImportNotice = imported.Issues[0].ToString();
        }

        auditResult = imported.Audit;
        error = "";
        return true;
    }

    /// <summary>Auto-detect format by content and import a system save (Steam/DLsite WOLF, Native JSON, or HBOX RPG Common).</summary>
    public bool ImportSystemSaveFile(string path, string targetFileName, out string error)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            error = "system save file not found";
            return false;
        }

        byte[] raw;
        try
        {
            raw = BoundedFileReader.ReadBytes(path, SaveCodec.MaxSaveBytes);
            if (raw.Length == 0)
            {
                error = "system save file size invalid (0 bytes)";
                return false;
            }
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            error = "system save file not found";
            return false;
        }
        catch (BoundedFileTooLargeException)
        {
            error = $"system save file exceeds {SaveCodec.MaxSaveBytes} bytes";
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            error = "failed to read system save file: " + ex.Message;
            return false;
        }

        string fileName = Path.GetFileName(path);
        var (adapter, probe) = SaveFormatRegistry.Probe(raw, new SaveProbeContext { FileName = fileName });
        if (adapter == null || probe.Match == SaveMatch.None)
        {
            error = string.IsNullOrEmpty(probe.Reason) ? "unrecognized system save format" : probe.Reason;
            return false;
        }
        if (!probe.IsImportable)
        {
            error = string.IsNullOrEmpty(probe.Reason) ? "system save file is metadata-only and cannot be imported" : probe.Reason;
            return false;
        }
        if (probe.IsBundle)
        {
            error = adapter.FormatId == SaveFormatIds.R24Wsv
                ? "file is a multi-slot WOLFSAVE-B1 bundle; use ImportR24BundleToSaveDir"
                : "file is a multi-slot HBOX bundle; use ImportHboxBundleToSaveDir";
            return false;
        }
        if ((adapter.FormatId == SaveFormatIds.HboxRmmv || adapter.FormatId == SaveFormatIds.R24Wsv) && !probe.IsSystem)
        {
            error = $"{adapter.FormatLabel} gameplay slot cannot be imported as a system save";
            return false;
        }

        SaveImportResult imported = adapter.Import(raw, new SaveImportContext
        {
            Database = _vm.DatabaseStore,
            SlotIndex = 0,
            IsSystem = true,
            FileName = fileName
        });
        if (!imported.Ok || imported.State == null)
        {
            error = string.IsNullOrEmpty(imported.Error) ? "system save import failed" : imported.Error;
            return false;
        }

        string cleanLeaf = Path.GetFileName((targetFileName ?? "").Replace('\\', '/'));
        string saveTarget = cleanLeaf.Equals("system2.sav", StringComparison.OrdinalIgnoreCase)
            || cleanLeaf.Equals("system2.json", StringComparison.OrdinalIgnoreCase)
            ? "save/system2.sav"
            : "Save/System.sav";

        string systemPath = _saveStore.ResolveSaveTarget(new SaveTarget(saveTarget));
        SaveState finalState = imported.State;
        if (adapter.FormatId == SaveFormatIds.HboxRmmv)
        {
            // Preserve existing System.json progress while storing HBOX RPG Common payload.
            SaveReadResult sysRead = SaveCodec.ReadWithSource(systemPath);
            if (sysRead.Status != SaveReadStatus.Ok && sysRead.Status != SaveReadStatus.NotFound)
            {
                error = $"cannot merge HBOX RPG Common into unreadable/corrupt {Path.GetFileName(systemPath)}: " + sysRead.Error;
                return false;
            }
            if (sysRead.State != null)
            {
                sysRead.State.OpaquePayloadBase64 = imported.State.OpaquePayloadBase64;
                sysRead.State.SourceFormat = imported.State.SourceFormat;
                sysRead.State.SourceVersion = imported.State.SourceVersion;
                sysRead.State.SavedAt = DateTime.UtcNow.ToString("o");
                finalState = sysRead.State;
            }
        }

        if (!SaveSlotStore.ValidateSaveState(finalState, out string validationError))
        {
            error = "converted system save failed validation: " + validationError;
            return false;
        }

        try
        {
            SaveCodec.Write(systemPath, finalState);
            _saveStore.InvalidateSaveCache(systemPath);
            error = "";
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            error = "system save write failed: " + ex.Message;
            return false;
        }
    }

    /// <summary>Import a multi-slot HBOX <c>localStorage</c> JSON dump (<c>RPG File1..20</c>, <c>RPG Common</c>) into the save directory.</summary>
    public bool ImportHboxBundleToSaveDir(string path, out int importedCount, out string error)
    {
        importedCount = 0;
        LastImportNotice = "";
        if (string.IsNullOrWhiteSpace(path))
        {
            error = "HBOX bundle file not found";
            return false;
        }

        string jsonText;
        try
        {
            jsonText = BoundedFileReader.ReadText(path, SaveCodec.MaxSaveBytes, AtomicFileIo.Utf8NoBom);
            if (jsonText.Length == 0)
            {
                error = "HBOX bundle file size invalid (0 bytes)";
                return false;
            }
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            error = "HBOX bundle file not found";
            return false;
        }
        catch (BoundedFileTooLargeException)
        {
            error = $"HBOX bundle file exceeds {SaveCodec.MaxSaveBytes} bytes";
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            error = "failed to read HBOX bundle: " + ex.Message;
            return false;
        }

        if (!HboxRmmvSaveAdapter.TryParseBundle(jsonText, out Dictionary<int, string> slotPayloads, out string? commonPayload, out string? globalPayload))
        {
            error = "file is not a valid HBOX localStorage bundle";
            return false;
        }
        long totalDecompressedBytes = 0;
        Dictionary<int, long> globalPlaytimes;
        if (string.IsNullOrWhiteSpace(globalPayload))
        {
            globalPlaytimes = new Dictionary<int, long>();
        }
        else
        {
            string trimmedGlobal = globalPayload.Trim();
            if (trimmedGlobal[0] == '[' || trimmedGlobal[0] == '{')
            {
                long rawGlobalBytes = (long)trimmedGlobal.Length * sizeof(char);
                if (rawGlobalBytes > MaxBatchDecompressedBytes - totalDecompressedBytes)
                {
                    error = $"HBOX bundle RPG Global exceeds batch decompression budget ({MaxBatchDecompressedBytes} bytes)";
                    return false;
                }
                totalDecompressedBytes += rawGlobalBytes;
                globalPlaytimes = HboxRmmvSaveAdapter.ParseGlobalPlaytimeSecondsFromJson(trimmedGlobal);
            }
            else if (TryDecompressWithinBundleBudget(trimmedGlobal, ref totalDecompressedBytes, out string? decGlobal, out string globalBudgetErr))
            {
                globalPlaytimes = HboxRmmvSaveAdapter.ParseGlobalPlaytimeSecondsFromJson(decGlobal);
            }
            else if (!string.IsNullOrEmpty(globalBudgetErr))
            {
                error = $"HBOX bundle RPG Global {globalBudgetErr}";
                return false;
            }
            else
            {
                globalPlaytimes = new Dictionary<int, long>();
            }
        }

        string systemPath = _saveStore.ResolveSaveTarget(new SaveTarget("Save/System.sav"));
        SaveState? pendingSystemState = null;
        Dictionary<int, int>? commonVars = null;
        if (!string.IsNullOrEmpty(commonPayload))
        {
            if (!TryDecompressWithinBundleBudget(commonPayload, ref totalDecompressedBytes, out string? decCommon, out string budgetErr))
            {
                error = string.IsNullOrEmpty(budgetErr)
                    ? "HBOX bundle RPG Common failed LZString decompression"
                    : $"HBOX bundle RPG Common {budgetErr}";
                return false;
            }
            if (!HboxVariableMap.TryParseCommonVariables(decCommon!, out Dictionary<int, int> parsedCommon, out _))
            {
                error = "HBOX bundle RPG Common missing valid gameVariables object";
                return false;
            }
            commonVars = parsedCommon;
            SaveImportResult commonImport = SaveFormatRegistry.HboxRmmv.ImportCommonJson(decCommon!, new SaveImportContext
            {
                IsSystem = true,
                FileName = "RPG Common"
            });
            if (!commonImport.Ok || commonImport.State == null)
            {
                error = $"HBOX bundle RPG Common: {commonImport.Error}";
                return false;
            }
            SaveReadResult sysRead = SaveCodec.ReadWithSource(systemPath);
            if (sysRead.State == null && sysRead.Status != SaveReadStatus.NotFound)
            {
                error = "cannot merge HBOX RPG Common into unreadable/corrupt System.json: " + sysRead.Error;
                return false;
            }
            pendingSystemState = sysRead.State ?? commonImport.State;
            pendingSystemState.OpaquePayloadBase64 = commonImport.State.OpaquePayloadBase64;
            pendingSystemState.SourceFormat = SaveFormatIds.HboxRmmv;
            pendingSystemState.SourceVersion = HboxRmmvSaveAdapter.RmmvVersionNumber;
            pendingSystemState.SavedAt = DateTime.UtcNow.ToString("o");
            if (!SaveSlotStore.ValidateSaveState(pendingSystemState, out string sysValError))
            {
                error = "HBOX bundle RPG Common failed validation: " + sysValError;
                return false;
            }
        }

        (int mapId, string mapFile) = ResolveSafeBedroomMap();
        var sortedSlots = new List<int>(slotPayloads.Keys);
        sortedSlots.Sort();
        var preparedSlots = new List<(int Slot, SaveState State)>(sortedSlots.Count);
        var skippedSlots = new List<int>();
        foreach (int slot in sortedSlots)
        {
            if (slot < 1 || slot > MaxVisibleSaveSlots)
            {
                skippedSlots.Add(slot);
                continue;
            }
            if (!TryDecompressWithinBundleBudget(slotPayloads[slot], ref totalDecompressedBytes, out string? decSlot, out string slotBudgetErr))
            {
                error = string.IsNullOrEmpty(slotBudgetErr)
                    ? $"HBOX bundle slot {slot} failed LZString decompression"
                    : $"HBOX bundle slot {slot} {slotBudgetErr}";
                return false;
            }
            SaveImportResult slotRes = SaveFormatRegistry.HboxRmmv.ImportSlotJson(decSlot!, new SaveImportContext
            {
                Database = _vm.DatabaseStore,
                SlotIndex = slot - 1,
                IsSystem = false,
                MapId = mapId,
                MapFile = mapFile,
                FileName = $"RPG File{slot}",
                CommonVariables = commonVars
            });
            if (!slotRes.Ok || slotRes.State == null)
            {
                error = $"HBOX bundle slot {slot}: {slotRes.Error}";
                return false;
            }
            if (slotRes.State.PlayFrames <= 0
                && globalPlaytimes.TryGetValue(slot, out long globalSecs)
                && globalSecs > 0)
            {
                slotRes.State.PlayFrames = HboxRmmvSaveAdapter.SecondsToClampedFrames(globalSecs);
            }
            if (!SaveSlotStore.ValidateSaveState(slotRes.State, out string slotValError))
            {
                error = $"HBOX bundle slot {slot} failed validation: " + slotValError;
                return false;
            }
            if (!ValidateImportMapExists(slotRes.State, out error))
            {
                return false;
            }
            preparedSlots.Add((slot, slotRes.State));
        }

        int plannedCount = (pendingSystemState != null ? 1 : 0) + preparedSlots.Count;
        if (plannedCount == 0)
        {
            error = skippedSlots.Count > 0
                ? $"HBOX bundle contained no importable slots within 1..{MaxVisibleSaveSlots} (skipped: {string.Join(", ", skippedSlots)})"
                : "HBOX bundle contained no importable slots or RPG Common";
            return false;
        }

        SaveState? finalSystemState = pendingSystemState;
        if (preparedSlots.Count > 0)
        {
            if (finalSystemState == null)
            {
                SaveReadResult sysRead = SaveCodec.ReadWithSource(systemPath);
                if (sysRead.State == null && sysRead.Status != SaveReadStatus.NotFound)
                {
                    error = "cannot sync HBOX slots into unreadable/corrupt System.json: " + sysRead.Error;
                    return false;
                }
                finalSystemState = sysRead.State ?? new SaveState();
            }
            foreach (var (slot, state) in preparedSlots)
            {
                int normalizedSlot = slot <= 1 ? 1 : slot;
                SyncSystemMarkers(finalSystemState, state, normalizedSlot);
            }
            if (!SaveSlotStore.ValidateSaveState(finalSystemState, out string finalSysErr))
            {
                error = "HBOX bundle system sync failed validation: " + finalSysErr;
                return false;
            }
        }

        // Persist validated slots and System.json atomically only after all entries succeed in memory.
        string dir = Path.GetDirectoryName(_saveStore.SavePath) ?? ".";
        var tx = new SaveBatchTransaction();
        try
        {
            foreach (var (slot, state) in preparedSlots)
            {
                int normalizedSlot = slot <= 1 ? 1 : slot;
                string targetPath = Path.Combine(dir, $"save_{normalizedSlot:00}.json");
                tx.StageSave(targetPath, state);
            }
            if (finalSystemState != null)
            {
                tx.StageSave(systemPath, finalSystemState);
            }
            tx.Commit(_saveStore.InvalidateSaveCache);
            importedCount = preparedSlots.Count + (pendingSystemState != null ? 1 : 0);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            importedCount = 0;
            error = "HBOX bundle write failed: " + ex.Message;
            return false;
        }

        LastImportNotice = skippedSlots.Count > 0
            ? $"Imported {importedCount} HBOX item(s); skipped out-of-range slot(s): {string.Join(", ", skippedSlots)}"
            : $"Imported {importedCount} HBOX item(s)";
        error = "";
        return true;
    }

    /// <summary>Import a multi-slot Unity R24 <c>WOLFSAVE-B1</c> text bundle into the save directory atomically.</summary>
    public bool ImportR24BundleToSaveDir(string path, out int importedCount, out string error)
    {
        importedCount = 0;
        LastImportNotice = "";
        if (string.IsNullOrWhiteSpace(path))
        {
            error = "Unity R24 bundle file not found";
            return false;
        }

        string text;
        try
        {
            text = BoundedFileReader.ReadText(path, SaveCodec.MaxSaveBytes, AtomicFileIo.Utf8NoBom);
            if (text.Length == 0)
            {
                error = "Unity R24 bundle file is empty";
                return false;
            }
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            error = "Unity R24 bundle file not found";
            return false;
        }
        catch (BoundedFileTooLargeException)
        {
            error = $"Unity R24 bundle file exceeds {SaveCodec.MaxSaveBytes} bytes";
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            error = "failed to read Unity R24 bundle: " + ex.Message;
            return false;
        }

        if (!R24WsvSaveAdapter.ParseB1(text, out R24BundleDocument? bundle, out string parseErr) || bundle == null)
        {
            error = string.IsNullOrEmpty(parseErr) ? "file is not a valid WOLFSAVE-B1 bundle" : parseErr;
            return false;
        }

        (int mapId, string mapFile) = ResolveSafeBedroomMap();
        var sortedSlots = new List<int>(bundle.Slots.Keys);
        sortedSlots.Sort();
        var preparedSlots = new List<(int Slot, SaveState State)>(sortedSlots.Count);
        var skippedSlots = new List<int>(bundle.SkippedSlots);
        foreach (int slot in sortedSlots)
        {
            if (slot < 1 || slot > MaxVisibleSaveSlots)
            {
                if (!skippedSlots.Contains(slot)) skippedSlots.Add(slot);
                continue;
            }
            R24WsvDocument doc = bundle.Slots[slot];
            SaveState state = R24WsvSaveAdapter.ToSaveState(
                doc,
                new SaveImportContext
                {
                    Database = _vm.DatabaseStore,
                    SlotIndex = slot - 1,
                    IsSystem = false,
                    MapId = mapId,
                    MapFile = mapFile,
                    FileName = $"slot{slot}.wsv",
                },
                out _,
                out _,
                out _);
            if (!SaveSlotStore.ValidateSaveState(state, out string slotValError))
            {
                error = $"Unity R24 bundle slot {slot} failed validation: {slotValError}";
                return false;
            }
            if (!ValidateImportMapExists(state, out error))
            {
                return false;
            }
            preparedSlots.Add((slot, state));
        }

        if (preparedSlots.Count == 0)
        {
            error = skippedSlots.Count > 0
                ? $"WOLFSAVE-B1 contained no importable slots within 1..{MaxVisibleSaveSlots} (skipped: {string.Join(", ", skippedSlots)})"
                : "WOLFSAVE-B1 contained no importable slots";
            return false;
        }

        string systemPath = _saveStore.ResolveSaveTarget(new SaveTarget("Save/System.sav"));
        SaveReadResult sysRead = SaveCodec.ReadWithSource(systemPath);
        if (sysRead.State == null && sysRead.Status != SaveReadStatus.NotFound)
        {
            error = "cannot sync Unity R24 slots into unreadable/corrupt System.json: " + sysRead.Error;
            return false;
        }
        SaveState finalSystemState = sysRead.State ?? new SaveState();
        foreach (var (slot, state) in preparedSlots)
        {
            SyncSystemMarkers(finalSystemState, state, slot);
        }
        if (!SaveSlotStore.ValidateSaveState(finalSystemState, out string finalSysErr))
        {
            error = "Unity R24 bundle system sync failed validation: " + finalSysErr;
            return false;
        }

        string dir = Path.GetDirectoryName(_saveStore.SavePath) ?? ".";
        var tx = new SaveBatchTransaction();
        try
        {
            foreach (var (slot, state) in preparedSlots)
            {
                string targetPath = Path.Combine(dir, $"save_{slot:00}.json");
                tx.StageSave(targetPath, state);
            }
            tx.StageSave(systemPath, finalSystemState);
            tx.Commit(_saveStore.InvalidateSaveCache);
            importedCount = preparedSlots.Count;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            importedCount = 0;
            error = "Unity R24 bundle write failed: " + ex.Message;
            return false;
        }

        LastImportNotice = skippedSlots.Count > 0
            ? $"Imported {importedCount} Unity R24 slot(s); skipped slot(s): {string.Join(", ", skippedSlots)}"
            : $"Imported {importedCount} Unity R24 slot(s)";
        error = "";
        return true;
    }

    /// <summary>Export all existing manual slots (1..32, excluding slot 0) into a single <c>WOLFSAVE-B1</c> text file.</summary>
    public bool ExportAllToR24BundleFile(string destPath, out int exportedCount, out string error)
    {
        exportedCount = 0;
        if (string.IsNullOrWhiteSpace(destPath))
        {
            error = "destination path is empty";
            return false;
        }

        var docs = new Dictionary<int, R24WsvDocument>();
        for (int slot = 1; slot <= MaxVisibleSaveSlots; slot++)
        {
            string srcPath = _saveStore.SlotSavePath(slot);
            if (!SaveCodec.Exists(srcPath)) continue;
            SaveState? state = SaveCodec.Read(srcPath);
            if (state == null) continue;
            docs[slot] = R24WsvSaveAdapter.FromSaveState(state);
        }

        if (docs.Count == 0)
        {
            error = "no manual save slots found to export";
            return false;
        }

        try
        {
            string b1 = R24WsvSaveAdapter.SerializeB1(docs);
            AtomicFileIo.WriteBytes(destPath, AtomicFileIo.Utf8NoBom.GetBytes(b1));
            exportedCount = docs.Count;
            error = "";
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            exportedCount = 0;
            error = "Unity R24 bundle export failed: " + ex.Message;
            return false;
        }
    }

    /// <summary>Export one 1-based JSON slot to any supported format (<c>steam.wolf</c>, <c>dlsite.wolf</c>, <c>hbox.rmmv</c>, <c>native.json</c>).</summary>
    public bool ExportSlotToFormat(int slot, string formatId, string destPath, out string error)
    {
        if (slot < 1 || slot > MaxVisibleSaveSlots)
        {
            error = $"slot {slot} out of range (1..{MaxVisibleSaveSlots})";
            return false;
        }
        if (string.IsNullOrWhiteSpace(destPath))
        {
            error = "destination path is empty";
            return false;
        }
        ISaveFormatAdapter? adapter = SaveFormatRegistry.GetById(formatId);
        if (adapter == null)
        {
            error = $"unsupported export format: {formatId}";
            return false;
        }

        string srcPath = _saveStore.SlotSavePath(slot);
        SaveState? state = SaveCodec.Read(srcPath);
        if (state == null)
        {
            error = $"save slot {slot:00} not found or unreadable";
            return false;
        }

        GameDatabase? exportDb = IsWolfFormat(adapter.FormatId) ? ResolveExportDatabase() : _vm.DatabaseStore;
        if (IsWolfFormat(adapter.FormatId) && exportDb == null)
        {
            error = "WOLF export failed: game database (database.json) with CDataBase is required";
            return false;
        }

        SaveExportResult exported = adapter.Export(state, new SaveExportContext
        {
            Database = exportDb,
            SlotNumber = slot,
            IsSystem = false,
            Title = ""
        });
        if (!exported.Ok)
        {
            error = string.IsNullOrEmpty(exported.Error) ? "export failed" : exported.Error;
            return false;
        }

        try
        {
            AtomicFileIo.WriteBytes(destPath, exported.Payload);
            error = "";
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = "export write failed: " + ex.Message;
            return false;
        }
    }

    /// <summary>Export all existing slots (and system saves/thumbnails) to a directory in the requested format.</summary>
    public bool ExportAllToFormatDir(string formatId, string destDir, bool includeThumbnails, out int exportedCount, out string error)
    {
        exportedCount = 0;
        if (string.IsNullOrWhiteSpace(destDir))
        {
            error = "destination directory is empty";
            return false;
        }
        ISaveFormatAdapter? adapter = SaveFormatRegistry.GetById(formatId);
        if (adapter == null)
        {
            error = $"unsupported export format: {formatId}";
            return false;
        }
        string saveDir = Path.GetDirectoryName(_saveStore.SavePath) ?? ".";
        if (!Directory.Exists(saveDir))
        {
            error = "save directory does not exist";
            return false;
        }

        string stagingDir = CreateExportStagingDir(destDir, out string stagingErr);
        if (string.IsNullOrEmpty(stagingDir))
        {
            error = stagingErr;
            return false;
        }

        try
        {
            if (adapter.FormatId == SaveFormatIds.HboxRmmv)
            {
                if (!ExportAllToHboxDir(stagingDir, out exportedCount, out error))
                {
                    CleanupExportStagingDir(stagingDir);
                    exportedCount = 0;
                    return false;
                }
            }
            else if (adapter.FormatId == SaveFormatIds.NativeJson)
            {
                if (!ExportAllToNativeDir(saveDir, stagingDir, includeThumbnails, out exportedCount, out error))
                {
                    CleanupExportStagingDir(stagingDir);
                    exportedCount = 0;
                    return false;
                }
            }
            else if (adapter.FormatId == SaveFormatIds.R24Wsv || adapter.FormatId == SaveFormatIds.R24Z1)
            {
                if (!ExportAllToR24Dir(stagingDir, out exportedCount, out error))
                {
                    CleanupExportStagingDir(stagingDir);
                    exportedCount = 0;
                    return false;
                }
            }
            else
            {
                bool isDlsite = adapter.FormatId == SaveFormatIds.DlsiteWolf;
                ushort targetVer = isDlsite ? LegacySaveExporter.DlsiteFileVersion : LegacySaveExporter.SteamFileVersion;
                GameDatabase? exportDb = ResolveExportDatabase();
                if (exportDb == null)
                {
                    error = "WOLF batch export failed: game database (database.json) with CDataBase is required";
                    CleanupExportStagingDir(stagingDir);
                    exportedCount = 0;
                    return false;
                }
                for (int slot = 1; slot <= MaxVisibleSaveSlots; slot++)
                {
                    string srcPath = _saveStore.SlotSavePath(slot);
                    if (!SaveCodec.Exists(srcPath)) continue;
                    string outSav = Path.Combine(stagingDir, $"SaveData{slot:00}.sav");
                    if (!ExportSlotToFormat(slot, adapter.FormatId, outSav, out string slotErr))
                    {
                        error = slotErr;
                        CleanupExportStagingDir(stagingDir);
                        exportedCount = 0;
                        return false;
                    }
                    exportedCount++;
                    if (includeThumbnails)
                    {
                        exportedCount += CopySlotThumbnailIfPresent(saveDir, stagingDir, slot);
                    }
                }

                string sys1OutName = isDlsite ? "system.sav" : "System.sav";
                foreach (var (sysTarget, outLeaf) in new[]
                {
                    ("Save/System.sav", sys1OutName),
                    ("save/system2.sav", "system2.sav")
                })
                {
                    string systemPath = _saveStore.ResolveSaveTarget(new SaveTarget(sysTarget));
                    SaveState? sysState = SaveCodec.Exists(systemPath) ? SaveCodec.Read(systemPath) : null;
                    if (sysState == null) continue;
                    byte[] encoded = LegacySaveExporter.ExportSystemState(sysState, "", targetVer, exportDb);
                    AtomicFileIo.WriteBytes(Path.Combine(stagingDir, outLeaf), encoded);
                    exportedCount++;
                }

                if (exportedCount == 0)
                {
                    error = "no save slots found to export";
                    CleanupExportStagingDir(stagingDir);
                    exportedCount = 0;
                    return false;
                }
            }

            if (!PromoteExportStagingDir(stagingDir, destDir, out string promoteErr))
            {
                CleanupExportStagingDir(stagingDir);
                exportedCount = 0;
                error = promoteErr;
                return false;
            }
            CleanupExportStagingDir(stagingDir);
            error = "";
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            CleanupExportStagingDir(stagingDir);
            exportedCount = 0;
            error = "batch format export failed: " + ex.Message;
            return false;
        }
    }

    /// <summary>Return a JSON array of existing <c>save_01..32.json</c> slot summaries.</summary>
    public string GetExistingSlotsJson()
    {
        var list = new List<SaveSlotSummaryDto>();
        for (int slot = 1; slot <= MaxVisibleSaveSlots; slot++)
        {
            string path = _saveStore.SlotSavePath(slot);
            SaveState? state = _saveStore.ReadCachedSave(path).State;
            if (state == null) continue;
            list.Add(new SaveSlotSummaryDto
            {
                Slot = slot,
                Summary = SaveFormatRegistry.FormatProgressSummary(state.Vars, state.PlayFrames),
                SourceFormat = string.IsNullOrEmpty(state.SourceFormat) ? SaveFormatIds.NativeJson : state.SourceFormat,
                SavedAt = state.SavedAt ?? ""
            });
        }
        return JsonSerializer.Serialize(list, LwsmfJsonContext.Default.ListSaveSlotSummaryDto);
    }

    private bool ExportAllToHboxDir(string destDir, out int exportedCount, out string error)
    {
        exportedCount = 0;
        var slots = new Dictionary<int, SaveState>();
        var compressedSlots = new Dictionary<int, string>();
        for (int slot = 1; slot <= 20; slot++)
        {
            string srcPath = _saveStore.SlotSavePath(slot);
            if (!SaveCodec.Exists(srcPath)) continue;
            SaveState? state = SaveCodec.Read(srcPath);
            if (state == null) continue;
            slots[slot] = state;
            SaveExportResult res = SaveFormatRegistry.HboxRmmv.Export(state, new SaveExportContext
            {
                SlotNumber = slot,
                IsSystem = false
            });
            if (!res.Ok)
            {
                error = res.Error;
                return false;
            }
            compressedSlots[slot] = System.Text.Encoding.ASCII.GetString(res.Payload);
            AtomicFileIo.WriteBytes(Path.Combine(destDir, $"file{slot}.rpgsave"), res.Payload);
            exportedCount++;
        }

        string systemPath = _saveStore.ResolveSaveTarget(new SaveTarget("Save/System.sav"));
        SaveState? systemState = SaveCodec.Exists(systemPath) ? SaveCodec.Read(systemPath) : null;
        if (slots.Count == 0 && systemState == null)
        {
            error = "no save slots found to export";
            return false;
        }

        string globalPayload = HboxRmmvSaveAdapter.EncodeGlobalPayload(slots);
        AtomicFileIo.WriteText(Path.Combine(destDir, "global.rpgsave"), globalPayload);
        exportedCount++;

        Dictionary<int, int> commonOverrides = HboxRmmvSaveAdapter.CollectCommonOverrides(slots);
        string commonPayload = HboxRmmvSaveAdapter.EncodeCommonPayload(systemState, commonOverrides);
        AtomicFileIo.WriteText(Path.Combine(destDir, "common.rpgsave"), commonPayload);
        exportedCount++;

        string bundleJson = HboxRmmvSaveAdapter.BuildLocalStorageBundleJsonFromCompressed(
            compressedSlots, globalPayload, commonPayload);
        AtomicFileIo.WriteText(Path.Combine(destDir, "hbox_localstorage.json"), bundleJson);
        exportedCount++;

        error = "";
        return true;
    }

    private bool ExportAllToR24Dir(string destDir, out int exportedCount, out string error)
    {
        exportedCount = 0;
        var docs = new Dictionary<int, R24WsvDocument>();
        for (int slot = 1; slot <= MaxVisibleSaveSlots; slot++)
        {
            string srcPath = _saveStore.SlotSavePath(slot);
            if (!SaveCodec.Exists(srcPath)) continue;
            SaveState? state = SaveCodec.Read(srcPath);
            if (state == null) continue;
            R24WsvDocument doc = R24WsvSaveAdapter.FromSaveState(state);
            docs[slot] = doc;
            AtomicFileIo.WriteText(Path.Combine(destDir, $"slot{slot}.wsv"), R24WsvSaveAdapter.SerializeWsv(doc));
            exportedCount++;
        }
        if (docs.Count == 0)
        {
            error = "no save slots found to export";
            return false;
        }
        AtomicFileIo.WriteText(Path.Combine(destDir, "WolfSave_all_B1.txt"), R24WsvSaveAdapter.SerializeB1(docs));
        exportedCount++;
        error = "";
        return true;
    }

    private bool ExportAllToNativeDir(string saveDir, string destDir, bool includeThumbnails, out int exportedCount, out string error)
    {
        exportedCount = 0;
        for (int slot = 1; slot <= MaxVisibleSaveSlots; slot++)
        {
            string srcPath = _saveStore.SlotSavePath(slot);
            if (!SaveCodec.Exists(srcPath)) continue;
            SaveState? state = SaveCodec.Read(srcPath);
            if (state == null) continue;
            AtomicFileIo.WriteBytes(Path.Combine(destDir, $"save_{slot:00}.json"), SaveCodec.ToBytes(state));
            exportedCount++;
            if (includeThumbnails)
            {
                exportedCount += CopySlotThumbnailIfPresent(saveDir, destDir, slot);
            }
        }
        foreach (var (sysTarget, outLeaf) in new[]
        {
            ("Save/System.sav", "System.json"),
            ("save/system2.sav", "system2.json")
        })
        {
            string systemPath = _saveStore.ResolveSaveTarget(new SaveTarget(sysTarget));
            SaveState? sysState = SaveCodec.Exists(systemPath) ? SaveCodec.Read(systemPath) : null;
            if (sysState == null) continue;
            AtomicFileIo.WriteBytes(Path.Combine(destDir, outLeaf), SaveCodec.ToBytes(sysState));
            exportedCount++;
        }
        if (exportedCount == 0)
        {
            error = "no save slots found to export";
            return false;
        }
        error = "";
        return true;
    }

    internal static int CopySlotThumbnailIfPresent(string saveDir, string destDir, int slot)
    {
        string thumbName = $"save{slot}.jpg";
        string? thumbSrc = ResolveExistingFileCaseInsensitive(saveDir, thumbName);
        if (thumbSrc == null) return 0;
        RegularFileIo.EnsureRegularFile(thumbSrc);

        byte[] thumbBytes = BoundedFileReader.ReadBytes(thumbSrc, SaveCodec.MaxSaveBytes);
        string destPath = Path.Combine(destDir, thumbName);
        try
        {
            FileAttributes destAttrs = File.GetAttributes(destPath);
            if ((destAttrs & (FileAttributes.ReparsePoint | FileAttributes.Directory | FileAttributes.Device)) != 0)
            {
                throw new IOException($"Refusing symbolic link or non-regular thumbnail destination: {destPath}");
            }
        }
        catch (FileNotFoundException)
        {
        }
        catch (DirectoryNotFoundException)
        {
        }
        AtomicFileIo.WriteBytes(destPath, thumbBytes);
        return 1;
    }

    private (int MapId, string MapFile) ResolveSafeBedroomMap()
    {
        string mapPath = _vm.MapPath(1);
        MapDefinition? map1 = mapPath.Length > 0
            ? ProgramLoader.LoadMap(_dataPath, mapPath, null)
            : ProgramLoader.LoadMap(_dataPath, "SampleMapA.mps", 1005);
        return (map1?.Id ?? 1005, map1?.File ?? "SampleMapA.mps");
    }

    private Dictionary<int, int>? TryReadHboxCommonFromSystemJson()
    {
        string systemPath = _saveStore.ResolveSaveTarget(new SaveTarget("Save/System.sav"));
        SaveState? sys = SaveCodec.Read(systemPath);
        if (sys == null || string.IsNullOrEmpty(sys.OpaquePayloadBase64)) return null;
        if (!SaveCodec.TryDecodeBase64Bounded(sys.OpaquePayloadBase64, SaveCodec.MaxSaveBytes, out byte[] raw)
            || raw.Length == 0)
        {
            return null;
        }
        string rawJson;
        try { rawJson = new System.Text.UTF8Encoding(false, true).GetString(raw); }
        catch (System.Text.DecoderFallbackException) { return null; }
        return HboxVariableMap.TryParseCommonVariables(rawJson, out Dictionary<int, int> vars, out _)
            ? vars
            : null;
    }

    private static void TryBackfillPlayFramesFromSiblingGlobal(string filePath, string fileName, int targetSlot, SaveState state)
    {
        if (state.PlayFrames > 0) return;
        string? dir = Path.GetDirectoryName(filePath);
        if (string.IsNullOrEmpty(dir)) return;

        string? globalPath = ResolveExistingFileCaseInsensitive(dir, "global.rpgsave");
        if (globalPath == null) return;

        try
        {
            string rawGlobal = BoundedFileReader.ReadText(globalPath, SaveCodec.MaxSaveBytes, AtomicFileIo.Utf8NoBom);
            if (rawGlobal.Length == 0) return;
            Dictionary<int, long> playtimes = HboxRmmvSaveAdapter.ParseGlobalPlaytimeSeconds(rawGlobal);
            if (playtimes.Count == 0) return;

            int sourceSlot = TryParseHboxSlotNumberFromFileName(fileName);
            if (sourceSlot > 0 && playtimes.TryGetValue(sourceSlot, out long srcSecs) && srcSecs > 0)
            {
                state.PlayFrames = HboxRmmvSaveAdapter.SecondsToClampedFrames(srcSecs);
                return;
            }
            if (playtimes.TryGetValue(targetSlot, out long tgtSecs) && tgtSecs > 0)
            {
                state.PlayFrames = HboxRmmvSaveAdapter.SecondsToClampedFrames(tgtSecs);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
        }
    }

    internal static int TryParseHboxSlotNumberFromFileName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return 0;
        string leaf = Path.GetFileName(fileName.Replace('\\', '/'));
        if (leaf.StartsWith("file", StringComparison.OrdinalIgnoreCase)
            && leaf.EndsWith(".rpgsave", StringComparison.OrdinalIgnoreCase))
        {
            ReadOnlySpan<char> digits = leaf.AsSpan(4, leaf.Length - 12);
            if (digits.Length is >= 1 and <= 2
                && int.TryParse(digits, NumberStyles.Integer, CultureInfo.InvariantCulture, out int slot)
                && slot is >= 1 and <= 99)
            {
                return slot;
            }
        }
        return 0;
    }

    private static void SyncSystemMarkers(SaveState systemState, SaveState state, int normalizedSlot)
    {
        SaveSlotStore.WriteSaveAddress(systemState, new SaveOp { Opcode = 222, Address = Magic.VarBase + 0, Value = normalizedSlot });
        SaveSlotStore.WriteSaveAddress(systemState, new SaveOp { Opcode = 222, Address = Magic.VarBase + 546, Value = normalizedSlot });
        SaveSlotStore.MergeMaxSaveVar(systemState, 626, SaveSlotStore.GetVarOrDefault(state.Vars, 531));
        SaveSlotStore.MergeMaxSaveVar(systemState, 550, SaveSlotStore.GetVarOrDefault(state.Vars, 550));
        SaveSlotStore.MergeMaxSaveVar(systemState, 503, SaveSlotStore.GetVarOrDefault(state.Vars, 503));
        SaveSlotStore.MergeMaxSaveVar(systemState, 300, SaveSlotStore.GetVarOrDefault(state.Vars, 300));
        for (int v = 80; v <= 87; v++) SaveSlotStore.MergeMaxSaveVar(systemState, v, SaveSlotStore.GetVarOrDefault(state.Vars, v));
        for (int v = 324; v <= 328; v++) SaveSlotStore.MergeMaxSaveVar(systemState, v, SaveSlotStore.GetVarOrDefault(state.Vars, v));
    }

    private bool ValidateImportMapExists(SaveState state, out string error)
    {
        if (state.MapId <= 0 && string.IsNullOrWhiteSpace(state.MapFile))
        {
            error = "该存档不包含有效的单槽地图存档数据。";
            return false;
        }
        if (string.IsNullOrWhiteSpace(_dataPath) || !ProgramLoader.Exists(_dataPath))
        {
            error = "";
            return true;
        }

        MapDefinition? byId = null;
        if (state.MapId > 0)
        {
            string mapPath = _vm.MapPath(state.MapId);
            byId = mapPath.Length > 0
                ? ProgramLoader.LoadMap(_dataPath, mapPath, null)
                : ProgramLoader.LoadMap(_dataPath, "", state.MapId);
            if (byId == null)
            {
                string label = !string.IsNullOrWhiteSpace(state.MapFile) ? $"{state.MapFile} (ID={state.MapId})" : $"ID={state.MapId}";
                error = $"存档指向的地图（{label}）在当前游戏数据中不存在，已拒绝导入。";
                return false;
            }
        }
        if (!string.IsNullOrWhiteSpace(state.MapFile))
        {
            MapDefinition? byFile = ProgramLoader.LoadMap(_dataPath, state.MapFile, null);
            if (byFile == null)
            {
                error = $"存档指向的地图文件（{state.MapFile}）在当前游戏数据中不存在，已拒绝导入。";
                return false;
            }
            if (byId != null && !string.Equals(byId.File, byFile.File, StringComparison.OrdinalIgnoreCase))
            {
                error = $"存档地图 ID={state.MapId} 与地图文件（{state.MapFile}）不一致，已拒绝导入。";
                return false;
            }
        }
        error = "";
        return true;
    }

    private bool WriteImportedSlotAndSyncSystem(SaveState state, int slot, out string error)
    {
        string dir = Path.GetDirectoryName(_saveStore.SavePath) ?? ".";
        int normalizedSlot = slot <= 1 ? 1 : slot;
        string targetPath = Path.Combine(dir, $"save_{normalizedSlot:00}.json");
        try
        {
            // Sync System.json slot markers & monotonic progression without downgrading existing System.sav data.
            string systemPath = _saveStore.ResolveSaveTarget(new SaveTarget("Save/System.sav"));
            SaveReadResult sysRead = SaveCodec.ReadWithSource(systemPath);
            if (sysRead.State == null && sysRead.Status != SaveReadStatus.NotFound)
            {
                error = "现有 System.json 不可读或已损坏，为防止丢档已拒绝写入：" + sysRead.Error;
                return false;
            }
            SaveState systemState = sysRead.State ?? new SaveState();
            SyncSystemMarkers(systemState, state, normalizedSlot);

            var tx = new SaveBatchTransaction();
            tx.StageSave(targetPath, state);
            tx.StageSave(systemPath, systemState);
            tx.Commit(_saveStore.InvalidateSaveCache);
            error = "";
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            error = "save write failed: " + ex.Message;
            return false;
        }
    }

    public static void AddRetailAudio(List<SavedAudio> target, LegacySaveImporter.RecoveredData data)
    {
        if (!string.IsNullOrEmpty(data.BgmFile))
        {
            target.Add(new SavedAudio
            {
                Channel = 0,
                File = data.BgmFile,
                Volume = data.BgmVolume,
                Loop = true,
                LoopPoint = data.BgmLoopPoint,
                Tempo = data.BgmTempo
            });
        }
        if (!string.IsNullOrEmpty(data.BgsFile))
        {
            target.Add(new SavedAudio
            {
                Channel = 1,
                File = data.BgsFile,
                Volume = data.BgsVolume,
                Loop = true,
                LoopPoint = data.BgsLoopPoint,
                Tempo = data.BgsTempo
            });
        }
    }
}
