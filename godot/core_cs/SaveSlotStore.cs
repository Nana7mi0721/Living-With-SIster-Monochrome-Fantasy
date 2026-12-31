using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;

namespace Lwsmf.Core;

/// <summary>
/// Manages native JSON save slots, .bak fallback, in-memory op-221 snapshot cache,
/// HasSave presence cache, and opcode 220/221/222 address routing.
/// </summary>
internal sealed class SaveSlotStore
{
    private const int SaveReadCacheLimit = 32;

    internal sealed class CachedSaveEntry
    {
        public bool Exists;
        public long MainLength;
        public long MainWriteTicks;
        public SaveState? State;
        private GameDatabase.OverlayIndex? _overlayIndex;
        private bool _overlayIndexBuilt;
        /// <summary>Slot the cached state was decoded from (main file or .bak fallback).</summary>
        public SaveSlotSource Source;
        /// <summary>Decode audit captured with the cached state.</summary>
        public SaveAuditReport? Audit;
        /// <summary>Decode status returned by <see cref="SaveCodec.ReadWithSource"/>.</summary>
        public SaveReadStatus Status;
        /// <summary>Failure reason when <see cref="Status"/> is not <see cref="SaveReadStatus.Ok"/>.</summary>
        public string Error = "";

        /// <summary>Lazily builds the O(1) CData overlay index only when op221 reads database cells.</summary>
        public GameDatabase.OverlayIndex? GetOrBuildOverlayIndex()
        {
            if (!_overlayIndexBuilt)
            {
                _overlayIndex = State != null ? GameDatabase.OverlayIndex.Build(State.DbOverlays) : null;
                _overlayIndexBuilt = true;
            }
            return _overlayIndex;
        }
    }

    private static readonly StringComparer PathComparer = AtomicFileIo.PathComparer;
    private static readonly StringComparison PathComparison = AtomicFileIo.PathComparison;

    private readonly IVmSession _vm;
    private readonly IGameSessionView _view;
    private readonly string _savePath;
    private readonly string _normalizedSavePath;
    private readonly string _normalizedSaveBakPath;
    private readonly Dictionary<string, CachedSaveEntry> _saveReadCache = new(PathComparer);
    // Insertion-ordered key list backing the read cache; the tail is the most recently used slot.
    private readonly LinkedList<string> _saveReadCacheOrder = new();
    private readonly Dictionary<string, LinkedListNode<string>> _saveReadCacheOrderNodes = new(PathComparer);
    // Per-frame stat cache avoids repeating OS FileInfo syscalls when CE94 probes the same
    // save slots dozens of times within a single AdvanceFrame() step.
    private readonly Dictionary<string, CachedSaveEntry> _frameStatHits = new(PathComparer);
    private int _frameStatCacheDepth;
    private bool? _hasSaveCache;

    public SaveSlotStore(IVmSession vm, IGameSessionView view, string savePath)
    {
        _vm = vm;
        _view = view;
        _savePath = savePath;
        _normalizedSavePath = NormalizeCacheKey(savePath);
        _normalizedSaveBakPath = string.IsNullOrEmpty(savePath) ? "" : NormalizeCacheKey(savePath + ".bak");
    }

    private static string NormalizeCacheKey(string path)
    {
        if (string.IsNullOrEmpty(path)) return path;
        return AtomicFileIo.NormalizePathKey(path);
    }

    public string SavePath => _savePath;

    /// <summary>
    /// Resolves the save file path for an active script Mod profile hash.
    /// Pure-asset Mods and vanilla runs pass an empty hash and keep the default save directory;
    /// active script Mods isolate slots, System.json, and language.json under saves/profiles/&lt;hash&gt;/.
    /// </summary>
    public static string ResolveProfileSavePath(string defaultSavePath, string? scriptProfileHash)
    {
        if (string.IsNullOrWhiteSpace(defaultSavePath) || string.IsNullOrWhiteSpace(scriptProfileHash))
            return defaultSavePath;

        string safeHash = SanitizeProfileHash(scriptProfileHash);
        if (safeHash.Length == 0)
            return defaultSavePath;

        string baseDir = Path.GetDirectoryName(defaultSavePath) ?? ".";
        string fileName = Path.GetFileName(defaultSavePath);
        if (string.IsNullOrEmpty(fileName))
            fileName = "save_01.json";

        return Path.Combine(baseDir, "saves", "profiles", safeHash, fileName);
    }

    public static string SanitizeProfileHash(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "";
        var sb = new StringBuilder(Math.Min(raw.Length, 32));
        foreach (char c in raw.Trim())
        {
            if (char.IsAsciiLetterOrDigit(c) || c == '-' || c == '_')
                sb.Append(char.ToLowerInvariant(c));
            if (sb.Length >= 32)
                break;
        }
        return sb.ToString();
    }

    /// <summary>
    /// Copies allowlisted save files from a legacy profile directory to the current profile directory
    /// without deleting the legacy directory or overwriting any save already present in the destination.
    /// </summary>
    public static bool TryMigrateLegacyProfileDir(
        string defaultSavePath,
        string? currentProfileHash,
        string? legacyProfileHash)
    {
        if (string.IsNullOrWhiteSpace(defaultSavePath)
            || string.IsNullOrWhiteSpace(currentProfileHash)
            || string.IsNullOrWhiteSpace(legacyProfileHash))
        {
            return false;
        }

        string safeCurrent = SanitizeProfileHash(currentProfileHash);
        string safeLegacy = SanitizeProfileHash(legacyProfileHash);
        if (safeCurrent.Length == 0 || safeLegacy.Length == 0
            || string.Equals(safeCurrent, safeLegacy, StringComparison.Ordinal))
        {
            return false;
        }

        string? newDir = Path.GetDirectoryName(ResolveProfileSavePath(defaultSavePath, safeCurrent));
        string? oldDir = Path.GetDirectoryName(ResolveProfileSavePath(defaultSavePath, safeLegacy));
        if (string.IsNullOrEmpty(newDir) || string.IsNullOrEmpty(oldDir) || !Directory.Exists(oldDir))
            return false;

        try
        {
            RegularFileIo.EnsureDirectoryChain(oldDir);
            RegularFileIo.EnsureDirectoryChain(newDir);
            var oldDirInfo = new DirectoryInfo(oldDir);
            if ((oldDirInfo.Attributes & FileAttributes.ReparsePoint) != 0 || oldDirInfo.LinkTarget != null)
                return false;

            var candidates = new List<FileInfo>();
            foreach (FileInfo fi in oldDirInfo.EnumerateFiles("*", SearchOption.TopDirectoryOnly))
            {
                if ((fi.Attributes & FileAttributes.ReparsePoint) != 0 || fi.LinkTarget != null)
                    continue;
                if (IsMigratableProfileFile(fi.Name))
                    candidates.Add(fi);
            }
            if (candidates.Count == 0)
                return false;

            if (Directory.Exists(newDir))
            {
                var newDirInfo = new DirectoryInfo(newDir);
                if ((newDirInfo.Attributes & FileAttributes.ReparsePoint) != 0 || newDirInfo.LinkTarget != null)
                    return false;
                foreach (FileInfo existing in newDirInfo.EnumerateFiles("*", SearchOption.TopDirectoryOnly))
                {
                    if (IsSlotSaveFile(existing.Name))
                        return false;
                }
            }
            else
            {
                Directory.CreateDirectory(newDir);
                RegularFileIo.EnsureDirectoryChain(newDir);
            }

            int copied = 0;
            foreach (FileInfo src in candidates)
            {
                string destPath = Path.Combine(newDir, src.Name);
                if (File.Exists(destPath))
                    continue;
                if (TryCopyFileAtomicNoOverwrite(src.FullName, destPath))
                    copied++;
            }
            return copied > 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            return false;
        }
    }

    private static bool IsSlotSaveFile(string fileName)
    {
        if (string.Equals(fileName, "quicksave.json", PathComparison))
            return true;
        return fileName.StartsWith("save_", PathComparison) && fileName.EndsWith(".json", PathComparison);
    }

    private static bool IsMigratableProfileFile(string fileName)
    {
        if (IsSlotSaveFile(fileName))
            return true;
        if (string.Equals(fileName, "quicksave.json.bak", PathComparison)
            || string.Equals(fileName, "System.json", PathComparison)
            || string.Equals(fileName, "System.json.bak", PathComparison)
            || string.Equals(fileName, "language.json", PathComparison)
            || string.Equals(fileName, "bg_resume.json", PathComparison))
        {
            return true;
        }
        return fileName.StartsWith("save_", PathComparison) && fileName.EndsWith(".json.bak", PathComparison);
    }

    private static bool TryCopyFileAtomicNoOverwrite(string srcPath, string destPath)
    {
        string tempPath = $"{destPath}.migrate.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        try
        {
            RegularFileIo.EnsureRegularFile(srcPath);
            RegularFileIo.EnsureMutationPath(destPath);
            RegularFileIo.EnsureMutationPath(tempPath);
            using (var input = new FileStream(srcPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var output = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                input.CopyTo(output);
                output.Flush(true);
            }
            if (File.Exists(destPath))
            {
                AtomicFileIo.TryDelete(tempPath);
                return false;
            }
            File.Move(tempPath, destPath, overwrite: false);
            AtomicFileIo.FsyncParentDirectory(destPath);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            AtomicFileIo.TryDelete(tempPath);
            return false;
        }
    }

    public bool HasSave
    {
        get
        {
            _hasSaveCache ??= _savePath.Length > 0 && SaveCodec.Exists(_savePath);
            return _hasSaveCache.Value;
        }
    }

    public void BeginFrameStatCache()
    {
        _frameStatCacheDepth++;
    }

    public void EndFrameStatCache()
    {
        if (_frameStatCacheDepth <= 0)
        {
            _frameStatCacheDepth = 0;
            _frameStatHits.Clear();
            return;
        }
        _frameStatCacheDepth--;
        if (_frameStatCacheDepth == 0)
        {
            _frameStatHits.Clear();
        }
    }

    public void InvalidateSaveCache(string? path = null)
    {
        _frameStatHits.Clear();
        if (string.IsNullOrEmpty(path))
        {
            ClearSaveReadCache();
            _hasSaveCache = null;
            return;
        }
        string key = NormalizeCacheKey(path);
        RemoveSaveReadCacheKey(key);
        string mainKey = key;
        if (key.EndsWith(".bak", StringComparison.OrdinalIgnoreCase))
        {
            mainKey = key[..^4];
            RemoveSaveReadCacheKey(mainKey);
        }
        else
        {
            RemoveSaveReadCacheKey(key + ".bak");
        }
        if (string.Equals(mainKey, _normalizedSavePath, PathComparison)
            || string.Equals(key, _normalizedSavePath, PathComparison)
            || string.Equals(mainKey, _normalizedSaveBakPath, PathComparison)
            || string.Equals(key, _normalizedSaveBakPath, PathComparison))
        {
            _hasSaveCache = null;
        }
    }

    public bool LastReadWasCacheHit { get; private set; }

    public CachedSaveEntry ReadCachedSave(string path)
    {
        LastReadWasCacheHit = false;
        string key = NormalizeCacheKey(path);
        if (_frameStatCacheDepth > 0 && _frameStatHits.TryGetValue(key, out CachedSaveEntry? frameCached))
        {
            LastReadWasCacheHit = true;
            TouchSaveReadCache(key);
            return frameCached;
        }

        long mainLen, mainTicks;
        bool missing;
        try
        {
            (mainLen, mainTicks) = ReadFileStamp(key);
            missing = mainLen < 0 && ReadFileStamp(key + ".bak").Length < 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            InvalidateSaveCache(key);
            return new CachedSaveEntry { Status = SaveReadStatus.IoError, Error = "unable to access save file" };
        }

        if (_saveReadCache.TryGetValue(key, out CachedSaveEntry? cached)
            && cached.MainLength == mainLen && cached.MainWriteTicks == mainTicks
            && missing == !cached.Exists)
        {
            LastReadWasCacheHit = true;
            TouchSaveReadCache(key);
            if (_frameStatCacheDepth > 0) _frameStatHits[key] = cached;
            return cached;
        }

        SaveReadResult read = missing
            ? new SaveReadResult(null, SaveSlotSource.None)
            : SaveCodec.ReadWithSource(key);
        var entry = new CachedSaveEntry
        {
            Exists = read.Ok,
            MainLength = mainLen,
            MainWriteTicks = mainTicks,
            State = read.State,
            Source = read.Source,
            Audit = read.Audit,
            Status = read.Status,
            Error = read.Error,
        };
        // A fallback or failed read cannot establish a reusable main-file snapshot.
        if (!missing && (mainLen < 0 || read.Source != SaveSlotSource.Main))
        {
            InvalidateSaveCache(key);
            return entry;
        }

        StoreSaveReadCache(key, entry);
        if (_frameStatCacheDepth > 0)
        {
            _frameStatHits[key] = entry;
        }
        return entry;
    }

    /// <summary>Inserts a cache entry and evicts the least recently used slot when the cap is hit.</summary>
    private void StoreSaveReadCache(string key, CachedSaveEntry entry)
    {
        RemoveSaveReadCacheKey(key);
        _saveReadCache[key] = entry;
        _saveReadCacheOrderNodes[key] = _saveReadCacheOrder.AddLast(key);
        while (_saveReadCache.Count > SaveReadCacheLimit)
        {
            LinkedListNode<string>? oldest = _saveReadCacheOrder.First;
            if (oldest == null) break;
            _saveReadCacheOrder.RemoveFirst();
            _saveReadCacheOrderNodes.Remove(oldest.Value);
            _saveReadCache.Remove(oldest.Value);
        }
    }

    /// <summary>Marks a slot as most recently used so the hot save slot survives eviction.</summary>
    private void TouchSaveReadCache(string key)
    {
        if (!_saveReadCacheOrderNodes.TryGetValue(key, out LinkedListNode<string>? node)) return;
        _saveReadCacheOrder.Remove(node);
        _saveReadCacheOrder.AddLast(node);
    }

    private void RemoveSaveReadCacheKey(string key)
    {
        _frameStatHits.Remove(key);
        _saveReadCache.Remove(key);
        if (!_saveReadCacheOrderNodes.TryGetValue(key, out LinkedListNode<string>? node)) return;
        _saveReadCacheOrder.Remove(node);
        _saveReadCacheOrderNodes.Remove(key);
    }

    private void ClearSaveReadCache()
    {
        _saveReadCache.Clear();
        _saveReadCacheOrder.Clear();
        _saveReadCacheOrderNodes.Clear();
    }

    private static (long Length, long WriteTicks) ReadFileStamp(string path)
    {
        var info = new FileInfo(path);
        // Exists suppresses access errors. Attributes returns -1 for a missing path.
        if (info.Attributes == (FileAttributes)(-1)) return (-1, 0);
        if ((info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
            throw new IOException("Refusing non-regular save file.");
        return (info.Length, info.LastWriteTimeUtc.Ticks);
    }

    public string SlotSavePath(int slot) => ResolveSaveTarget(new SaveTarget(Math.Max(1, slot)));

    public bool SlotExists(int slot)
    {
        string path = SlotSavePath(slot);
        if (string.Equals(NormalizeCacheKey(path), _normalizedSavePath, PathComparison))
        {
            return HasSave;
        }
        return SaveCodec.Exists(path);
    }

    /// <summary>Atomically removes a manual save slot (slot >= 1), its backup, and matching thumbnail,
    /// then invalidates the slot cache. Refuses slot <= 0 (autosave/system slots).</summary>
    public bool DeleteSlot(int slot)
    {
        if (slot <= 0) return false;
        string mainPath = SlotSavePath(slot);
        string bakPath = mainPath + ".bak";
        string? mainTombstone = null;
        string? bakTombstone = null;
        try
        {
            using var directoryLease = SaveBatchTransaction.AcquireForMutation(mainPath);
            RegularFileIo.EnsureMutationPath(bakPath);
            using var lockScope = AtomicFileIo.AcquirePathLocks([mainPath, bakPath]);
            bool hadMain = File.Exists(mainPath);
            bool hadBak = File.Exists(bakPath);
            string dir = Path.GetDirectoryName(mainPath) ?? ".";
            foreach (string ext in new[] { ".jpg", ".png", ".bmp" })
                RegularFileIo.EnsureMutationPath(Path.Combine(dir, $"save{slot}{ext}"));
            if (!hadMain && !hadBak)
            {
                InvalidateSaveCache(mainPath);
                InvalidateSaveCache(bakPath);
                return false;
            }

            if (hadMain)
            {
                mainTombstone = $"{mainPath}.del.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
                RegularFileIo.EnsureMutationPath(mainTombstone);
                File.Move(mainPath, mainTombstone, overwrite: true);
            }
            if (hadBak)
            {
                bakTombstone = $"{bakPath}.del.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
                RegularFileIo.EnsureMutationPath(bakTombstone);
                File.Move(bakPath, bakTombstone, overwrite: true);
            }
            if (mainTombstone != null) AtomicFileIo.TryDelete(mainTombstone);
            if (bakTombstone != null) AtomicFileIo.TryDelete(bakTombstone);

            foreach (string ext in new[] { ".jpg", ".png", ".bmp" })
            {
                string thumbPath = Path.Combine(dir, $"save{slot}{ext}");
                if (File.Exists(thumbPath))
                    AtomicFileIo.TryDelete(thumbPath);
            }

            AtomicFileIo.FsyncParentDirectory(mainPath);
            InvalidateSaveCache(mainPath);
            InvalidateSaveCache(bakPath);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            bool rolledBack = false;
            if (bakTombstone != null && File.Exists(bakTombstone) && !File.Exists(bakPath))
            {
                try { File.Move(bakTombstone, bakPath); rolledBack = true; }
                catch (Exception rbEx) when (rbEx is IOException or UnauthorizedAccessException)
                {
                    Console.Error.WriteLine($"[SaveSlotStore] backup rollback failed for slot {slot:00}: {rbEx.GetType().Name}");
                }
            }
            if (mainTombstone != null && File.Exists(mainTombstone) && !File.Exists(mainPath))
            {
                try { File.Move(mainTombstone, mainPath); rolledBack = true; }
                catch (Exception rbEx) when (rbEx is IOException or UnauthorizedAccessException)
                {
                    Console.Error.WriteLine($"[SaveSlotStore] main rollback failed for slot {slot:00}: {rbEx.GetType().Name}");
                }
            }
            if (rolledBack)
                AtomicFileIo.FsyncParentDirectory(mainPath);
            InvalidateSaveCache(mainPath);
            InvalidateSaveCache(bakPath);
            _view.SetStatus($"delete slot {slot:00} failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Map a 220/221/222 file operand onto this port's slots. A numeric slot is one-based
    /// (WOLF names them SaveDataNN); an explicit path keeps only its file name and lives
    /// beside slot 01, so a retail "Save/System.sav" can never write outside the user dir.
    /// </summary>
    public string ResolveSaveTarget(SaveTarget file)
    {
        string dir = Path.GetFullPath(Path.GetDirectoryName(_savePath) ?? ".");
        if (file.IsPath)
        {
            string rawPath = file.Path.Trim();
            string name = Path.GetFileName(rawPath.Replace('\\', '/')).Trim();
            if (rawPath.Length == 0 || Path.IsPathRooted(rawPath) || rawPath.Contains(':')
                || name.Length == 0 || name == "." || name == ".."
                || name.Contains(':') || name.Contains('/') || name.Contains('\\')
                || IsReservedWindowsDeviceBaseName(name))
                name = "System.sav";
            string targetName = Path.ChangeExtension(name, ".json");
            string candidate = Path.Combine(dir, targetName);
            string candidateParent = Path.GetDirectoryName(Path.GetFullPath(candidate)) ?? "";
            if (!PathComparer.Equals(candidateParent, dir))
                candidate = Path.Combine(dir, "System.json");
            if (!File.Exists(candidate) && Directory.Exists(dir))
            {
                // Retail scripts mix "save/system.sav" (TitleMap) and "Save/System.sav" (CE131);
                // share one backing file on case-sensitive filesystems without breaking callers
                // that inspect System.json on creation.
                foreach (string existing in Directory.EnumerateFiles(dir, "*.json"))
                {
                    if (string.Equals(Path.GetFileName(existing), targetName, StringComparison.OrdinalIgnoreCase))
                        return existing;
                }
                string bakName = targetName + ".bak";
                foreach (string existingBak in Directory.EnumerateFiles(dir, "*.json.bak"))
                {
                    if (string.Equals(Path.GetFileName(existingBak), bakName, StringComparison.OrdinalIgnoreCase))
                        return existingBak[..^4];
                }
            }
            return candidate;
        }
        int slot = file.Slot <= 1 ? 1 : file.Slot;
        return Path.Combine(dir, $"save_{slot:00}.json");
    }

    private static bool IsReservedWindowsDeviceBaseName(string fileName)
    {
        string baseName = fileName;
        int dot = baseName.IndexOf('.');
        if (dot >= 0) baseName = baseName[..dot];
        baseName = baseName.TrimEnd(' ', '.').ToUpperInvariant();
        return baseName is "CON" or "PRN" or "AUX" or "NUL"
            or "COM1" or "COM2" or "COM3" or "COM4" or "COM5" or "COM6" or "COM7" or "COM8" or "COM9"
            or "LPT1" or "LPT2" or "LPT3" or "LPT4" or "LPT5" or "LPT6" or "LPT7" or "LPT8" or "LPT9";
    }

    public static string FormatSlotLabel(string path)
    {
        string fileName = Path.GetFileName(path);
        if (fileName.StartsWith("save_", StringComparison.OrdinalIgnoreCase)
            && fileName.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
            && int.TryParse(fileName.AsSpan(5, fileName.Length - 10), NumberStyles.Integer, CultureInfo.InvariantCulture, out int slot))
        {
            return $"slot {slot:00}";
        }
        if (string.Equals(fileName, "quicksave.json", StringComparison.OrdinalIgnoreCase))
        {
            return "quicksave";
        }
        return string.IsNullOrEmpty(fileName) ? "slot" : fileName;
    }

    public SaveState BuildSystemState(int frames)
    {
        var state = new SaveState
        {
            SavedAt = DateTime.UtcNow.ToString("o"),
            PlayFrames = frames,
            Vars = _vm.Vm.Vars.SnapshotNums(),
            StrVars = _vm.Vm.Vars.SnapshotStrings(),
            SysVars = _vm.Vm.Vars.SnapshotSysNums(),
            SysStrVars = _vm.Vm.Vars.SnapshotSysStrings(),
        };
        foreach (var bank in _vm.Vm.CommonSelf) state.CommonSelf.Add(SavedSelf(bank.Key, bank.Value));
        return state;
    }

    public void SaveSystemData(string path, int frames)
    {
        SaveState state = BuildSystemState(frames);
        if (!ValidateSaveState(state, out byte[] payload, out string error))
        {
            _view.SetStatus("system save failed: " + error);
            return;
        }
        try
        {
            SaveCodec.WriteSerialized(path, payload);
            InvalidateSaveCache(path);
        }
        catch (Exception ex)
        {
            _view.SetStatus("system save failed: " + ex.Message);
        }
    }

    public bool PersistRetailMasterVolume(int pct, int frames)
    {
        int clamped = Math.Clamp(pct, 1, 120);
        string path = ResolveSaveTarget(new SaveTarget("save/system.sav"));
        try
        {
            using var directoryLease = SaveBatchTransaction.AcquireForMutation(path);
            using var lockScope = AtomicFileIo.AcquirePathLocks([path, path + ".bak"]);
            SaveReadResult read = SaveCodec.ReadWithSource(path);
            if (read.Status is SaveReadStatus.IoError or SaveReadStatus.CorruptOrInvalid)
            {
                _view.SetStatus("system volume save skipped: " + read.Error);
                return false;
            }
            SaveState state = read.State ?? BuildSystemState(frames);
            WriteSaveAddress(state, new SaveOp { Opcode = 222, Address = Magic.VarBase + 357, Value = clamped });
            WriteSaveAddress(state, new SaveOp { Opcode = 222, Address = Magic.SysBase + 100, Value = clamped });
            WriteSaveAddress(state, new SaveOp { Opcode = 222, Address = Magic.SysBase + 101, Value = clamped });
            WriteSaveAddress(state, new SaveOp { Opcode = 222, Address = Magic.SysBase + 102, Value = clamped });
            if (!ValidateSaveState(state, out byte[] payload, out string error))
            {
                _view.SetStatus("system volume save failed: " + error);
                return false;
            }
            SaveCodec.WriteSerialized(path, payload);
            InvalidateSaveCache(path);
            return true;
        }
        catch (Exception ex)
        {
            _view.SetStatus("system volume save failed: " + ex.Message);
            return false;
        }
    }

    public void LoadSystemData(string path)
    {
        string fileName = Path.GetFileName(path);
        SaveReadResult read = SaveCodec.ReadWithSource(path);
        if (read.State == null)
        {
            string detail = string.IsNullOrEmpty(read.Error) ? "" : $": {read.Error}";
            string msg = read.Status switch
            {
                SaveReadStatus.NotFound => "system load: no system data at " + fileName,
                SaveReadStatus.IoError => $"system load: I/O error reading {fileName}{detail}",
                _ => $"system load: corrupt or invalid {fileName}{detail}",
            };
            _view.SetStatus(msg);
            return;
        }
        _vm.Vm.Vars.Restore(read.State.Vars, read.State.StrVars, read.State.SysVars, read.State.SysStrVars);
        _view.SetStatus("system load: restored " + fileName);
    }

    public bool WriteSlot(string path, int slot, SaveState state)
    {
        if (!ValidateSaveState(state, out byte[] payload, out string error))
        {
            _view.SetStatus("save failed: " + error);
            return false;
        }
        try
        {
            SaveCodec.WriteSerialized(path, payload);
            InvalidateSaveCache(path);
            return true;
        }
        catch (Exception ex)
        {
            _view.SetStatus("save failed: " + ex.Message);
            return false;
        }
    }

    public void SyncSystemSlotMarkers(int clampedSlot)
    {
        string systemPath = ResolveSaveTarget(new SaveTarget("Save/System.sav"));
        try
        {
            using var directoryLease = SaveBatchTransaction.AcquireForMutation(systemPath);
            using var lockScope = AtomicFileIo.AcquirePathLocks([systemPath, systemPath + ".bak"]);
            SaveReadResult read = SaveCodec.ReadWithSource(systemPath);
            if (read.State == null && read.Status != SaveReadStatus.NotFound)
            {
                _view.SetStatus("system save refused to overwrite unreadable/corrupt file: " + read.Error);
                return;
            }
            SaveState systemState = read.State ?? new SaveState();
            WriteSaveAddress(systemState, new SaveOp { Opcode = 222, Address = Magic.VarBase + 0, Value = clampedSlot });
            WriteSaveAddress(systemState, new SaveOp { Opcode = 222, Address = Magic.VarBase + 546, Value = clampedSlot });
            MergeMaxSaveVar(systemState, 626, _vm.Vm.Vars.Get(531));
            MergeMaxSaveVar(systemState, 550, _vm.Vm.Vars.Get(550));
            MergeMaxSaveVar(systemState, 503, _vm.Vm.Vars.Get(503));
            MergeMaxSaveVar(systemState, 300, _vm.Vm.Vars.Get(300));
            for (int v = 80; v <= 87; v++) MergeMaxSaveVar(systemState, v, _vm.Vm.Vars.Get(v));
            for (int v = 324; v <= 328; v++) MergeMaxSaveVar(systemState, v, _vm.Vm.Vars.Get(v));
            if (!ValidateSaveState(systemState, out byte[] payload, out string error))
            {
                _view.SetStatus("system save failed: " + error);
                return;
            }
            SaveCodec.WriteSerialized(systemPath, payload);
            InvalidateSaveCache(systemPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException
                                   or ArgumentException or NotSupportedException or InvalidOperationException)
        {
            _view.SetStatus("system save failed: " + ex.Message);
        }
    }

    public int? HandleSaveLoad(
        SaveOp op,
        int frames,
        Action<string> queueGameLoad,
        Action<string> queueSystemLoad,
        Func<string, int, bool> saveGameTo)
    {
        string path = ResolveSaveTarget(op.File);
        switch (op.Opcode)
        {
            case 220:
                // A path target is the retail system data (banks only); a slot target is a
                // whole game save. Full loads are queued for the frame boundary.
                if (op.File.IsPath)
                {
                    if (op.Mode == 1) queueSystemLoad(path);
                    else SaveSystemData(path, frames);
                }
                else if (op.Mode == 1)
                {
                    queueGameLoad(path);
                }
                else
                {
                    int slot = Math.Max(1, op.File.Slot);
                    bool ok = saveGameTo(path, slot);
                    if (op.Owner == 435)
                        _view.SetStatus($"[AutoSave] slot={slot} {(ok ? "ok" : "fail")}");
                }
                return null;
            case 221:
            {
                if (op.Address == Magic.SysBase + 24)
                {
                    return ReadCachedSave(path).Exists ? 1 : 0;
                }
                CachedSaveEntry cached = ReadCachedSave(path);
                // A missing tier is the normal "no data here" answer for the existence probes.
                return cached.State == null ? 0 : ReadSaveAddress(cached.State, cached, op);
            }
            case 222:
            {
                // Lock both slot and .bak in canonical stripe order to match WriteSerialized/DeleteSlot
                // and prevent AB-BA deadlocks during read-modify-write.
                using var directoryLease = SaveBatchTransaction.AcquireForMutation(path);
                using var lockScope = AtomicFileIo.AcquirePathLocks([path, path + ".bak"]);
                SaveReadResult read = SaveCodec.ReadWithSource(path);
                if (read.State == null && read.Status != SaveReadStatus.NotFound)
                {
                    _view.SetStatus("save write refused to overwrite unreadable/corrupt file: " + read.Error);
                    return null;
                }
                SaveState state = read.State ?? new SaveState();
                if (WriteSaveAddress(state, op))
                {
                    if (!ValidateSaveState(state, out byte[] payload, out string error))
                    {
                        _view.SetStatus("save write failed: " + error);
                        return null;
                    }
                    try
                    {
                        SaveCodec.WriteSerialized(path, payload);
                        InvalidateSaveCache(path);
                    }
                    catch (Exception ex)
                    {
                        _view.SetStatus($"save write failed ({ex.GetType().Name}): " + ex.Message);
                    }
                }
                return null;
            }
        }
        return null;
    }

    /// <summary>Read a 221 address: CData cells read target save's overlay via lazy O(1) index; variable banks decode via Magic.</summary>
    private int ReadSaveAddress(SaveState state, CachedSaveEntry cached, SaveOp op)
    {
        int address = op.Address;
        if (address is >= 1_100_000_000 and < 1_200_000_000)
        {
            int offset = address - 1_100_000_000;
            int dbType = offset / 1_000_000;
            int rem = offset % 1_000_000;
            int row = rem / 100;
            int col = rem % 100;
            var dbOp = new DbOp
            {
                Container = DbContainer.CData,
                Direction = DbDirection.Read,
                DbType = dbType,
                DataId = row,
                ItemId = col,
                Destination = op.Destination
            };
            DbValue? cell = _vm.DatabaseStore != null
                ? _vm.ReadDatabaseWithOverlayIndex(dbOp, cached.GetOrBuildOverlayIndex())
                : _vm.ReadDatabaseWithOverlay(dbOp, state.DbOverlays);
            if (cell == null) return 0;
            if (cell.IsString)
            {
                op.LoadedString = cell.Str;
                return 0;
            }
            return cell.Num;
        }

        var magic = Magic.Decode(address);
        switch (magic.Kind)
        {
            case MagicKind.Var:
            {
                int index = (int)magic.Index;
                return index >= 0 && index < state.Vars.Count ? state.Vars[index] : 0;
            }
            case MagicKind.StrVar:
            {
                int index = (int)magic.Index;
                op.LoadedString = index >= 0 && index < state.StrVars.Count ? state.StrVars[index] : "";
                return 0;
            }
            case MagicKind.SelfVar:
            {
                EventSelfVars? bank = FindSelfBank(state, op.Owner, op.OwnerIsCommon);
                int index = (int)magic.Index;
                if (magic.IsStringSlot)
                {
                    if (bank == null)
                    {
                        op.LoadedString = "";
                        return 0;
                    }
                    if (bank.StrMap != null && bank.StrMap.TryGetValue(index, out string? sVal))
                    {
                        op.LoadedString = sVal ?? "";
                        return 0;
                    }
                    op.LoadedString = index >= 0 && index < bank.Strings.Length ? (bank.Strings[index] ?? "") : "";
                    return 0;
                }
                if (bank == null) return 0;
                if (bank.NumMap != null && bank.NumMap.TryGetValue(index, out int value)) return value;
                return index >= 0 && index < bank.Nums.Length ? bank.Nums[index] : 0;
            }
            case MagicKind.SysVar:
            {
                if (magic.IsSysStr)
                {
                    int strIdx = (int)(magic.Index - Magic.SysStrOffset);
                    op.LoadedString = strIdx >= 0 && strIdx < state.SysStrVars.Count ? state.SysStrVars[strIdx] : "";
                    return 0;
                }
                int index = (int)magic.Index;
                if (index == 24) return 1;
                if (index == 29) return (int)(state.PlayFrames / 60);
                return index >= 0 && index < state.SysVars.Count ? state.SysVars[index] : 0;
            }
            default:
                return 0;
        }
    }

    /// <summary>Write one 222 value; false means the address is outside every bank.</summary>
    public static bool WriteSaveAddress(SaveState state, SaveOp op)
    {
        var magic = Magic.Decode(op.Address);
        switch (magic.Kind)
        {
            case MagicKind.Var:
            {
                int index = (int)magic.Index;
                if (index < 0 || index >= Variables.MaxSlots) return false;
                while (state.Vars.Count <= index) state.Vars.Add(0);
                state.Vars[index] = op.Value;
                return true;
            }
            case MagicKind.StrVar:
            {
                int index = (int)magic.Index;
                if (index < 0 || index >= Variables.MaxSlots) return false;
                while (state.StrVars.Count <= index) state.StrVars.Add("");
                state.StrVars[index] = op.StringValue ?? "";
                return true;
            }
            case MagicKind.SelfVar:
            {
                int index = (int)magic.Index;
                if (index < 0 || index >= SelfVars.TotalSlots) return false;
                EventSelfVars? bank = FindSelfBank(state, op.Owner, op.OwnerIsCommon);
                if (bank == null)
                {
                    bank = new EventSelfVars { Id = op.Owner };
                    (op.OwnerIsCommon ? state.CommonSelf : state.SelfVars).Add(bank);
                }
                if (magic.IsStringSlot || op.IsString)
                {
                    bank.StrMap ??= new Dictionary<int, string>();
                    if (bank.Strings is { Length: > 0 })
                    {
                        int limit = Math.Min(bank.Strings.Length, SelfVars.TotalSlots);
                        for (int i = 0; i < limit; i++)
                        {
                            if (!string.IsNullOrEmpty(bank.Strings[i]) && !bank.StrMap.ContainsKey(i))
                                bank.StrMap[i] = bank.Strings[i];
                        }
                        bank.Strings = Array.Empty<string>();
                    }
                    bank.StrMap[index] = op.StringValue ?? "";
                }
                else
                {
                    bank.NumMap ??= new Dictionary<int, int>();
                    if (bank.Nums is { Length: > 0 })
                    {
                        int limit = Math.Min(bank.Nums.Length, SelfVars.TotalSlots);
                        for (int i = 0; i < limit; i++)
                        {
                            if (bank.Nums[i] != 0 && !bank.NumMap.ContainsKey(i))
                                bank.NumMap[i] = bank.Nums[i];
                        }
                        bank.Nums = Array.Empty<int>();
                    }
                    bank.NumMap[index] = op.Value;
                }
                return true;
            }
            case MagicKind.SysVar:
            {
                if (magic.IsSysStr)
                {
                    int strIdx = (int)(magic.Index - Magic.SysStrOffset);
                    if (strIdx < 0 || strIdx >= Variables.MaxSlots) return false;
                    while (state.SysStrVars.Count <= strIdx) state.SysStrVars.Add("");
                    state.SysStrVars[strIdx] = op.StringValue ?? "";
                    return true;
                }
                int index = (int)magic.Index;
                if (index == 29)
                {
                    state.PlayFrames = Math.Max(0, op.Value) * 60L;
                    return true;
                }
                if (index < 0 || index >= Variables.MaxSlots) return false;
                while (state.SysVars.Count <= index) state.SysVars.Add(0);
                state.SysVars[index] = op.Value;
                return true;
            }
            default:
                return false;
        }
    }

    private static EventSelfVars? FindSelfBank(SaveState state, int owner, bool isCommon)
    {
        List<EventSelfVars> banks = isCommon ? state.CommonSelf : state.SelfVars;
        foreach (var bank in banks) if (bank.Id == owner) return bank;
        return null;
    }

    /// <summary>Refresh NG+ / clear-unlock variables from System.json and system2.json before New Game.</summary>
    public void SyncPersistentSystemVarsFromDisk()
    {
        string sys1Path = ResolveSaveTarget(new SaveTarget("Save/System.sav"));
        SaveState? sys1 = ReadCachedSave(sys1Path).State;
        if (sys1 != null)
        {
            int[] sys1MergeVars = [300, 80, 81, 82, 83, 84, 85, 86, 87, 324, 325, 326, 327, 328, 503, 546, 550, 626];
            foreach (int v in sys1MergeVars)
            {
                int diskVal = GetVarOrDefault(sys1.Vars, v);
                if (diskVal > _vm.Vm.Vars.Get(v)) _vm.Vm.Vars.Set(v, diskVal);
            }
            int diskVol = GetVarOrDefault(sys1.Vars, 357);
            if (diskVol > 0 && _vm.Vm.Vars.Get(357) <= 0) _vm.Vm.Vars.Set(357, diskVol);
        }

        string sys2Path = ResolveSaveTarget(new SaveTarget("save/system2.sav"));
        SaveState? sys2 = ReadCachedSave(sys2Path).State;
        if (sys2 != null)
        {
            int v503 = GetVarOrDefault(sys2.Vars, 503);
            if (v503 > _vm.Vm.Vars.Get(503)) _vm.Vm.Vars.Set(503, v503);
            int v531 = GetVarOrDefault(sys2.Vars, 531);
            if (v531 > _vm.Vm.Vars.Get(626)) _vm.Vm.Vars.Set(626, v531);
            int v550 = GetVarOrDefault(sys2.Vars, 550);
            if (v550 > _vm.Vm.Vars.Get(550)) _vm.Vm.Vars.Set(550, v550);
        }
    }

    public static EventSelfVars SavedSelf(int id, SelfVars vars)
    {
        return EventSelfVars.Pack(id, vars.SnapshotNums(), vars.SnapshotStrings());
    }

    public static int GetVarOrDefault(IReadOnlyList<int> vars, int index) =>
        index >= 0 && index < vars.Count ? vars[index] : 0;

    public static void MergeMaxSaveVar(SaveState systemState, int varIndex, int candidate)
    {
        if (candidate <= 0) return;
        int current = GetVarOrDefault(systemState.Vars, varIndex);
        if (candidate > current)
        {
            WriteSaveAddress(systemState, new SaveOp { Opcode = 222, Address = Magic.VarBase + varIndex, Value = candidate });
        }
    }

    /// <summary>Validate an in-memory <see cref="SaveState"/> against schema, semantic, strict UTF-8, and size limits.</summary>
    public static bool ValidateSaveState(SaveState? state, out string error) =>
        ValidateSaveState(state, out _, out error);

    /// <summary>Copies a decode audit so each load owns its own diagnostic state.</summary>
    public static SaveAuditReport CopyAudit(SaveAuditReport? source, SaveAuditSource fallbackKind)
    {
        var copy = new SaveAuditReport
        {
            SourceKind = source?.SourceKind ?? fallbackKind,
        };
        if (source == null) return copy;
        copy.MigratedFromSchema = source.MigratedFromSchema;
        copy.StrippedTransientPictures = source.StrippedTransientPictures;
        copy.StrippedLeakedToiletEye = source.StrippedLeakedToiletEye;
        copy.StrippedTransientSe = source.StrippedTransientSe;
        copy.RetailPostLoadTriggerApplied = source.RetailPostLoadTriggerApplied;
        copy.EncodingWarnings.AddRange(source.EncodingWarnings);
        copy.SuspiciousLocks.AddRange(source.SuspiciousLocks);
        copy.DroppedCoroutines.AddRange(source.DroppedCoroutines);
        return copy;
    }

    /// <summary>
    /// Validate an in-memory <see cref="SaveState"/> and output its serialized UTF-8 JSON bytes
    /// so writers can persist the validated payload without serializing twice.
    /// </summary>
    public static bool ValidateSaveState(SaveState? state, out byte[] serializedBytes, out string error)
    {
        serializedBytes = Array.Empty<byte>();
        if (state == null)
        {
            error = "save state is null";
            return false;
        }
        if (state.Schema != SaveState.SchemaName)
        {
            error = $"missing or invalid save schema (expected {SaveState.SchemaName})";
            return false;
        }
        if (state.SchemaVersion < 1 || state.SchemaVersion > SaveState.SchemaVersionNumber)
        {
            error = $"unsupported save schema_version {state.SchemaVersion}";
            return false;
        }
        if (SaveCodec.HasLoneSurrogates(state))
        {
            error = "save state contains invalid lone UTF-16 surrogate";
            return false;
        }
        if (!SaveCodec.Validate(state, checkSurrogates: false))
        {
            error = "save state failed schema or semantic validation";
            return false;
        }
        return SaveCodec.TryToBytesValidated(state, out serializedBytes, out error);
    }

    /// <summary>Validate remake save JSON against the SaveCodec schema and semantic constraints.</summary>
    public static bool ValidateSaveJson(string json, out string error)
    {
        if (!SaveCodec.TryFromJson(json, out SaveState? state, out error))
        {
            return false;
        }
        if (state == null || !state.HasExplicitSchemaVersion)
        {
            error = "missing or invalid save schema_version";
            return false;
        }
        return true;
    }
}
