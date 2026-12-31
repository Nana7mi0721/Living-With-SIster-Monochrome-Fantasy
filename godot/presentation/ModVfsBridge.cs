using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Godot;
using Lwsmf.Core;

namespace Lwsmf.Presentation;

/// <summary>
/// Godot presentation bridge over <see cref="ModVfs"/> and <see cref="ModConfigStore"/>.
/// Exposes zero-copy Image/AudioStream decoding, Mod list management, atomic .zip import,
/// and Safe Boot marker helpers to GDScript.
/// </summary>
[GlobalClass]
public partial class ModVfsBridge : RefCounted
{
    private const int SharedPoolMaxBytes = 1024 * 1024;
    private const int LargePoolRetainMaxBytes = 4 * 1024 * 1024;
    private const int DesktopLargePoolMaxSlots = 2;
    private const int MobileLargePoolMaxSlots = 1;
    private const int MaxModMetaCacheEntries = 256;
    private const int MaxConcurrentAsyncModJobs = 16;

    private sealed class CachedModEntryMeta
    {
        public long ModsJsonMtimeTicks;
        public bool IsZip;
        public bool IsDir;
        public long SizeBytes;
        public long EntryMtimeTicks;
        public bool HasScripts;
        public bool IsLikelyLanguagePack;
        public string[] NestedPatchDirs = Array.Empty<string>();
    }

    private sealed class ModImportJobResult
    {
        public bool Ok { get; init; }
        public string Id { get; init; } = "";
        public string Name { get; init; } = "";
        public string SourcePath { get; init; } = "";
        public bool HasScripts { get; init; }
        public bool IgnoreScripts { get; init; }
        public bool IsLikelyLanguagePack { get; init; }
        public int EntryCount { get; init; }
        public string[] NestedPatchDirs { get; init; } = Array.Empty<string>();
        public string Error { get; init; } = "";

        public static ModImportJobResult Fail(string error) => new()
        {
            Ok = false,
            Error = error,
        };

        public Godot.Collections.Dictionary ToGodotDictionary()
        {
            if (!Ok)
                return BuildImportError(Error);

            var nestedPatches = new Godot.Collections.Array();
            for (int i = 0; i < NestedPatchDirs.Length; i++)
                nestedPatches.Add(NestedPatchDirs[i]);

            return new Godot.Collections.Dictionary
            {
                ["ok"] = true,
                ["id"] = Id,
                ["name"] = Name,
                ["source_path"] = SourcePath,
                ["has_scripts"] = HasScripts,
                ["ignore_scripts"] = IgnoreScripts,
                ["is_likely_language_pack"] = IsLikelyLanguagePack,
                ["entry_count"] = EntryCount,
                ["nested_patch_dirs"] = nestedPatches,
                ["error"] = "",
            };
        }
    }

    private readonly ModVfs _vfs = new();
    private readonly object _largePoolGate = new();
    private readonly object _modMetaCacheGate = new();
    private readonly object _modOpGate = new();
    private readonly System.Collections.Generic.Dictionary<string, CachedModEntryMeta> _modMetaCache = new(AtomicFileIo.PathComparer);
    private readonly ConcurrentDictionary<int, Task<ModImportJobResult>> _asyncModJobs = new();
    private readonly byte[]?[] _largeBufferPool;
    private long _mountEpoch;
    private int _nextAsyncJobId;
    private int _reservedAsyncModJobs;
    private volatile bool _disposed;

    public ModVfsBridge() : this(IsMobileRuntime())
    {
    }

    private ModVfsBridge(bool isMobile) : this(ResolveLargePoolMaxSlots(isMobile))
    {
    }

    internal ModVfsBridge(int largePoolMaxSlots)
    {
        _largeBufferPool = new byte[Math.Max(1, largePoolMaxSlots)][];
    }

    internal static int ResolveLargePoolMaxSlots(bool isMobile) =>
        isMobile ? MobileLargePoolMaxSlots : DesktopLargePoolMaxSlots;

    private static bool IsMobileRuntime()
    {
        if (OperatingSystem.IsAndroid() || OperatingSystem.IsIOS())
            return true;
        try
        {
            return OS.HasFeature("mobile");
        }
        catch (Exception ex) when (ex is TypeInitializationException or DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    internal int LargeBufferPoolCapacity => _largeBufferPool.Length;

    internal int RetainedLargeBufferCount()
    {
        lock (_largePoolGate)
        {
            int count = 0;
            for (int i = 0; i < _largeBufferPool.Length; i++)
            {
                if (_largeBufferPool[i] != null) count++;
            }
            return count;
        }
    }

    internal byte[] RentScratchBuffer(int size) => RentBuffer(size);

    internal void ReturnScratchBuffer(byte[]? buf) => ReturnBuffer(buf);

    internal ModVfs Inner => _vfs;

    private string _lastError = "";
    public string LastError
    {
        get => Volatile.Read(ref _lastError);
        private set => Volatile.Write(ref _lastError, value ?? "");
    }
    public int MountedModCount => _vfs.MountedModCount;
    public int FileCount => _vfs.FileCount;
    public int DirectoryCount => _vfs.DirectoryCount;
    public bool HasActiveScriptOverrides => _vfs.HasActiveScriptOverrides;
    public string ScriptProfileHash => _vfs.ScriptProfileHash;
    public long MountEpoch => Interlocked.Read(ref _mountEpoch);

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _disposed = true;
            var pending = new System.Collections.Generic.List<Task>(_asyncModJobs.Count);
            foreach (var kv in _asyncModJobs)
            {
                if (_asyncModJobs.TryRemove(kv.Key, out Task<ModImportJobResult>? task))
                    pending.Add(task);
            }
            if (pending.Count > 0)
            {
                try { Task.WaitAll(pending.ToArray(), TimeSpan.FromSeconds(5)); }
                catch (AggregateException) { }
            }
            lock (_modOpGate)
            {
                ClearModMetaCache();
                TrimCache();
                _vfs.Dispose();
                Interlocked.Increment(ref _mountEpoch);
            }
        }
        base.Dispose(disposing);
    }

    public void Close()
    {
        lock (_modOpGate)
        {
            ClearModMetaCache();
            TrimCache();
            _vfs.Close();
            Interlocked.Increment(ref _mountEpoch);
        }
    }

    private void ClearModMetaCache()
    {
        lock (_modMetaCacheGate)
        {
            _modMetaCache.Clear();
        }
    }

    public void TrimCache()
    {
        lock (_largePoolGate)
        {
            Array.Clear(_largeBufferPool, 0, _largeBufferPool.Length);
        }
    }

    public bool HasSafeBootMarker(string modsDir) => ModConfigStore.HasSafeBootMarker(modsDir);

    public void WriteSafeBootMarker(string modsDir)
    {
        try { ModConfigStore.WriteSafeBootMarker(modsDir); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { RecordIoError(nameof(WriteSafeBootMarker), ex); }
    }

    public void ClearSafeBootMarker(string modsDir) => ModConfigStore.ClearSafeBootMarker(modsDir);

    public bool HasAnyEnabledMod(string modsDir)
    {
        lock (_modOpGate)
        {
            LastError = "";
            if (string.IsNullOrWhiteSpace(modsDir) || !Directory.Exists(modsDir))
                return false;
            if (!TrySyncConfig(modsDir, nameof(HasAnyEnabledMod), out ModConfigFileDto cfg))
                return false;
            foreach (ModEntryDto entry in cfg.Mods)
            {
                if (entry.Enabled)
                    return true;
            }
            return false;
        }
    }

    public bool MountFromModsDir(string modsDir, bool skipAll = false)
    {
        lock (_modOpGate)
        {
            LastError = "";
            if (string.IsNullOrWhiteSpace(modsDir) || !Directory.Exists(modsDir))
            {
                _vfs.Close();
                Interlocked.Increment(ref _mountEpoch);
                return false;
            }
            if (!TrySyncConfig(modsDir, nameof(MountFromModsDir), out ModConfigFileDto cfg))
            {
                _vfs.Close();
                Interlocked.Increment(ref _mountEpoch);
                return false;
            }
            _vfs.Mount(modsDir, cfg, skipAll);
            Interlocked.Increment(ref _mountEpoch);
            return _vfs.MountedModCount > 0;
        }
    }

    public Godot.Collections.Array GetMountErrors()
    {
        var arr = new Godot.Collections.Array();
        foreach (string err in _vfs.MountErrors)
            arr.Add(PathRedactor.Redact(err));
        return arr;
    }

    public Godot.Collections.Dictionary GetModDiagnostics(string modId)
    {
        ModDiagnostics diag = _vfs.GetModDiagnostics(modId);
        var overriddenBy = new Godot.Collections.Array();
        foreach (string name in diag.OverriddenBy)
            overriddenBy.Add(name);
        var samples = new Godot.Collections.Array();
        foreach (string s in diag.SampleConflicts)
            samples.Add(s);
        return new Godot.Collections.Dictionary
        {
            ["mod_id"] = diag.ModId,
            ["mounted"] = diag.Mounted,
            ["total_files"] = diag.TotalFiles,
            ["winning_files"] = diag.WinningFiles,
            ["overridden_count"] = diag.OverriddenCount,
            ["overridden_by"] = overriddenBy,
            ["sample_conflicts"] = samples,
        };
    }

    public Godot.Collections.Array GetModList(string modsDir)
    {
        lock (_modOpGate)
            return GetModListLocked(modsDir);
    }

    private Godot.Collections.Array GetModListLocked(string modsDir)
    {
        LastError = "";
        var list = new Godot.Collections.Array();
        if (string.IsNullOrWhiteSpace(modsDir) || !Directory.Exists(modsDir))
            return list;

        if (!TrySyncConfig(modsDir, nameof(GetModList), out ModConfigFileDto cfg))
            return list;
        var summaryById = new System.Collections.Generic.Dictionary<string, ModMountSummary>(StringComparer.OrdinalIgnoreCase);
        foreach (ModMountSummary s in _vfs.Summaries)
            summaryById[s.Id] = s;

        string fullModsDir = Path.GetFullPath(modsDir);
        string rootWithSep = fullModsDir.EndsWith(Path.DirectorySeparatorChar)
            ? fullModsDir
            : fullModsDir + Path.DirectorySeparatorChar;
        StringComparison pathCmp = AtomicFileIo.PathComparison;
        long modsJsonMtimeTicks = 0;
        try
        {
            string cfgPath = ModConfigStore.GetConfigPath(fullModsDir);
            if (File.Exists(cfgPath))
                modsJsonMtimeTicks = File.GetLastWriteTimeUtc(cfgPath).Ticks;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        foreach (ModEntryDto entry in cfg.Mods)
        {
            bool hasSummary = summaryById.TryGetValue(entry.Id, out ModMountSummary? sum) && sum != null;
            bool safePath = ModConfigStore.IsSafeRelativeSourcePath(entry.SourcePath);
            string fullSrc = safePath ? Path.GetFullPath(Path.Combine(fullModsDir, entry.SourcePath)) : "";
            if (safePath && !fullSrc.StartsWith(rootWithSep, pathCmp))
                safePath = false;
            if (safePath && (ModVfs.HasReparsePointInAncestorChain(fullModsDir, fullSrc) || IsReparsePointPath(fullSrc)))
                safePath = false;
            bool isZip = safePath && entry.SourcePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) && File.Exists(fullSrc);
            bool isDir = safePath && !isZip && Directory.Exists(fullSrc);
            bool hasScripts;
            bool likelyLang;
            string[] cachedPatchDirs;
            if (hasSummary)
            {
                hasScripts = sum!.HasScripts;
                likelyLang = sum.IsLikelyLanguagePack;
                cachedPatchDirs = sum.NestedPatchDirs.Count > 0 ? sum.NestedPatchDirs.ToArray() : Array.Empty<string>();
            }
            else if (isZip || isDir)
            {
                long entrySize = 0;
                long entryMtime = 0;
                try
                {
                    if (isZip)
                    {
                        var fi = new FileInfo(fullSrc);
                        entrySize = fi.Length;
                        entryMtime = fi.LastWriteTimeUtc.Ticks;
                    }
                    else
                    {
                        entryMtime = Directory.GetLastWriteTimeUtc(fullSrc).Ticks;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }

                CachedModEntryMeta? cached = null;
                if (entryMtime != 0)
                {
                    lock (_modMetaCacheGate)
                    {
                        if (_modMetaCache.TryGetValue(fullSrc, out CachedModEntryMeta? hit)
                            && hit.ModsJsonMtimeTicks == modsJsonMtimeTicks
                            && hit.IsZip == isZip
                            && hit.IsDir == isDir
                            && hit.SizeBytes == entrySize
                            && hit.EntryMtimeTicks == entryMtime)
                        {
                            cached = hit;
                        }
                    }
                }

                if (cached == null)
                {
                    bool inspectedHasScripts = false;
                    bool inspectedLikelyLang = false;
                    string[] inspectedPatchDirs = Array.Empty<string>();
                    if (isZip)
                    {
                        ModZipInspectionResult zipInspect = ModVfs.InspectZipArchive(fullSrc);
                        inspectedHasScripts = zipInspect.HasScriptChanges;
                        inspectedLikelyLang = zipInspect.IsLikelyLanguagePack;
                        if (zipInspect.NestedPatchDirs.Count > 0)
                            inspectedPatchDirs = zipInspect.NestedPatchDirs.ToArray();
                    }
                    else
                    {
                        ModVfs.InspectDirectoryHeuristics(fullSrc, out inspectedHasScripts, out inspectedLikelyLang, out var dirNestedPatchDirs);
                        if (dirNestedPatchDirs != null && dirNestedPatchDirs.Count > 0)
                            inspectedPatchDirs = dirNestedPatchDirs.ToArray();
                    }
                    cached = new CachedModEntryMeta
                    {
                        ModsJsonMtimeTicks = modsJsonMtimeTicks,
                        IsZip = isZip,
                        IsDir = isDir,
                        SizeBytes = entrySize,
                        EntryMtimeTicks = entryMtime,
                        HasScripts = inspectedHasScripts,
                        IsLikelyLanguagePack = inspectedLikelyLang,
                        NestedPatchDirs = inspectedPatchDirs,
                    };
                    if (entryMtime != 0)
                    {
                        lock (_modMetaCacheGate)
                        {
                            if (_modMetaCache.Count >= MaxModMetaCacheEntries)
                                _modMetaCache.Clear();
                            _modMetaCache[fullSrc] = cached;
                        }
                    }
                }

                hasScripts = cached.HasScripts;
                likelyLang = cached.IsLikelyLanguagePack;
                cachedPatchDirs = cached.NestedPatchDirs;
            }
            else
            {
                hasScripts = false;
                likelyLang = false;
                cachedPatchDirs = Array.Empty<string>();
            }
            bool effectiveScripts = hasSummary && sum!.EffectiveScripts;
            var patchDirs = new Godot.Collections.Array();
            for (int p = 0; p < cachedPatchDirs.Length; p++)
                patchDirs.Add(cachedPatchDirs[p]);

            list.Add(new Godot.Collections.Dictionary
            {
                ["id"] = entry.Id,
                ["name"] = entry.Name,
                ["source_path"] = entry.SourcePath,
                ["kind"] = isZip ? "zip" : "dir",
                ["enabled"] = entry.Enabled,
                ["order"] = entry.Order,
                ["ignore_scripts"] = entry.IgnoreScripts,
                ["mounted"] = hasSummary && sum!.Mounted,
                ["file_count"] = hasSummary ? sum!.FileCount : 0,
                ["winning_files"] = hasSummary ? sum!.WinningFiles : 0,
                ["overridden_count"] = hasSummary ? sum!.OverriddenCount : 0,
                ["has_scripts"] = hasScripts,
                ["effective_scripts"] = effectiveScripts,
                ["is_likely_language_pack"] = likelyLang,
                ["nested_patch_dirs"] = patchDirs,
                ["error"] = hasSummary ? PathRedactor.Redact(sum!.Error) : "",
            });
        }
        return list;
    }

    public bool SetModEnabled(string modsDir, string modId, bool enabled)
    {
        LastError = "";
        if (string.IsNullOrWhiteSpace(modsDir) || string.IsNullOrWhiteSpace(modId))
            return false;
        lock (_modOpGate)
        {
            try
            {
                ModConfigFileDto cfg = ModConfigStore.SyncWithDirectory(modsDir);
                bool changed = false;
                foreach (ModEntryDto entry in cfg.Mods)
                {
                    if (string.Equals(entry.Id, modId, StringComparison.OrdinalIgnoreCase))
                    {
                        entry.Enabled = enabled;
                        changed = true;
                        break;
                    }
                }
                if (!changed)
                    return false;
                ModConfigStore.Save(modsDir, cfg);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                RecordIoError(nameof(SetModEnabled), ex);
                return false;
            }
        }
    }

    public bool SetModIgnoreScripts(string modsDir, string modId, bool ignoreScripts)
    {
        LastError = "";
        if (string.IsNullOrWhiteSpace(modsDir) || string.IsNullOrWhiteSpace(modId))
            return false;
        lock (_modOpGate)
        {
            try
            {
                ModConfigFileDto cfg = ModConfigStore.SyncWithDirectory(modsDir);
                bool changed = false;
                foreach (ModEntryDto entry in cfg.Mods)
                {
                    if (string.Equals(entry.Id, modId, StringComparison.OrdinalIgnoreCase))
                    {
                        entry.IgnoreScripts = ignoreScripts;
                        changed = true;
                        break;
                    }
                }
                if (!changed)
                    return false;
                ModConfigStore.Save(modsDir, cfg);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                RecordIoError(nameof(SetModIgnoreScripts), ex);
                return false;
            }
        }
    }

    /// <summary>
    /// Moves a Mod up (delta &lt; 0, higher priority) or down (delta &gt; 0, lower priority).
    /// </summary>
    public bool MoveModOrder(string modsDir, string modId, int delta)
    {
        LastError = "";
        if (string.IsNullOrWhiteSpace(modsDir) || string.IsNullOrWhiteSpace(modId) || delta == 0)
            return false;
        lock (_modOpGate)
        {
            try
            {
                ModConfigFileDto cfg = ModConfigStore.SyncWithDirectory(modsDir);
                int idx = cfg.Mods.FindIndex(m => string.Equals(m.Id, modId, StringComparison.OrdinalIgnoreCase));
                if (idx < 0)
                    return false;
                int targetIdx = idx + (delta < 0 ? -1 : 1);
                if (targetIdx < 0 || targetIdx >= cfg.Mods.Count)
                    return false;

                ModEntryDto item = cfg.Mods[idx];
                cfg.Mods.RemoveAt(idx);
                cfg.Mods.Insert(targetIdx, item);
                ModConfigStore.NormalizeOrdersDescending(cfg.Mods);
                ModConfigStore.Save(modsDir, cfg);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                RecordIoError(nameof(MoveModOrder), ex);
                return false;
            }
        }
    }

    public bool DeleteMod(string modsDir, string modId)
    {
        LastError = "";
        if (string.IsNullOrWhiteSpace(modsDir) || string.IsNullOrWhiteSpace(modId))
            return false;
        lock (_modOpGate)
        {
            bool wasMounted = false;
            bool deleted = false;
            ModConfigFileDto? latestCfg = null;
            try
            {
                ModConfigFileDto cfg = ModConfigStore.SyncWithDirectory(modsDir);
                latestCfg = cfg;
                int idx = cfg.Mods.FindIndex(m => string.Equals(m.Id, modId, StringComparison.OrdinalIgnoreCase));
                if (idx < 0)
                    return false;
                ModEntryDto entry = cfg.Mods[idx];
                if (!ModConfigStore.IsSafeRelativeSourcePath(entry.SourcePath))
                {
                    LastError = "非法的 Mod 源路径";
                    return false;
                }

                string fullModsDir = Path.GetFullPath(modsDir);
                string fullTarget = Path.GetFullPath(Path.Combine(fullModsDir, entry.SourcePath));
                string rootWithSep = fullModsDir.EndsWith(Path.DirectorySeparatorChar)
                    ? fullModsDir
                    : fullModsDir + Path.DirectorySeparatorChar;
                StringComparison cmp = OperatingSystem.IsWindows()
                    ? StringComparison.OrdinalIgnoreCase
                    : StringComparison.Ordinal;
                if (!fullTarget.StartsWith(rootWithSep, cmp))
                {
                    LastError = "Mod 源路径越界";
                    return false;
                }

                if (ModVfs.HasReparsePointInAncestorChain(fullModsDir, fullTarget))
                {
                    LastError = "拒绝删除包含符号链接或重解析点祖先目录的 Mod 路径";
                    return false;
                }

                wasMounted = _vfs.GetModDiagnostics(modId).Mounted;
                if (wasMounted)
                {
                    // Close open ZIP handles only after path validation succeeds and only when target mod is mounted.
                    _vfs.Close();
                    Interlocked.Increment(ref _mountEpoch);
                }

                if (File.Exists(fullTarget))
                {
                    if ((File.GetAttributes(fullTarget) & FileAttributes.ReparsePoint) != 0)
                    {
                        LastError = "拒绝删除符号链接 Mod 文件";
                        return false;
                    }
                    File.Delete(fullTarget);
                }
                else if (Directory.Exists(fullTarget))
                {
                    if ((File.GetAttributes(fullTarget) & FileAttributes.ReparsePoint) != 0)
                        Directory.Delete(fullTarget, recursive: false);
                    else
                        Directory.Delete(fullTarget, recursive: true);
                }

                cfg.Mods.RemoveAt(idx);
                ModConfigStore.NormalizeOrdersDescending(cfg.Mods);
                ModConfigStore.Save(modsDir, cfg);
                latestCfg = cfg;
                ClearModMetaCache();
                deleted = true;
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                RecordIoError(nameof(DeleteMod), ex);
                return false;
            }
            finally
            {
                if (wasMounted)
                {
                    ModConfigFileDto? remountCfg = latestCfg;
                    if (!deleted && Directory.Exists(modsDir))
                    {
                        try
                        {
                            remountCfg = ModConfigStore.SyncWithDirectory(modsDir);
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                        }
                    }
                    bool hasEnabled = false;
                    if (remountCfg != null)
                    {
                        foreach (ModEntryDto m in remountCfg.Mods)
                        {
                            if (m.Enabled)
                            {
                                hasEnabled = true;
                                break;
                            }
                        }
                    }
                    if ((!deleted || hasEnabled) && remountCfg != null)
                    {
                        _vfs.Mount(modsDir, remountCfg);
                        Interlocked.Increment(ref _mountEpoch);
                    }
                }
            }
        }
    }

    public Godot.Collections.Dictionary InspectZipForMod(string zipPath)
    {
        ModZipInspectionResult res = ModVfs.InspectZipArchive(zipPath);
        var fonts = new Godot.Collections.Array();
        foreach (string f in res.FontNames)
            fonts.Add(f);
        var nestedPatches = new Godot.Collections.Array();
        foreach (string p in res.NestedPatchDirs)
            nestedPatches.Add(p);
        return new Godot.Collections.Dictionary
        {
            ["ok"] = res.Ok,
            ["is_mod_zip"] = res.IsModZip,
            ["has_save_signature"] = res.HasSaveSignature,
            ["has_mod_signature"] = res.HasModSignature,
            ["has_script_changes"] = res.HasScriptChanges,
            ["entry_count"] = res.EntryCount,
            ["fonts"] = fonts,
            ["nested_patch_dirs"] = nestedPatches,
            ["error"] = PathRedactor.Redact(res.Error),
        };
    }

    public const long MaxModZipImportBytes = 512L * 1024L * 1024L;

    public Godot.Collections.Dictionary ImportModZip(string modsDir, string srcZipPath, string displayName = "")
    {
        ModImportJobResult res = ImportModZipCore(modsDir, srcZipPath, displayName, logErrors: true);
        LastError = res.Ok ? "" : res.Error;
        return res.ToGodotDictionary();
    }

    private ModImportJobResult ImportModZipCore(string modsDir, string srcZipPath, string displayName, bool logErrors)
    {
        if (string.IsNullOrWhiteSpace(modsDir) || string.IsNullOrWhiteSpace(srcZipPath) || !File.Exists(srcZipPath))
        {
            return ModImportJobResult.Fail("待导入的 Mod ZIP 文件不存在");
        }
        try
        {
            string fullSrcZip = Path.GetFullPath(srcZipPath);
            var srcInfo = new FileInfo(fullSrcZip);
            if (!srcInfo.Exists || srcInfo.Length <= 0)
            {
                return ModImportJobResult.Fail("待导入的 Mod ZIP 为空文件");
            }
            if ((srcInfo.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                return ModImportJobResult.Fail("拒绝导入符号链接 Mod ZIP");
            }
            string? srcParent = Path.GetDirectoryName(fullSrcZip);
            if (!string.IsNullOrEmpty(srcParent) && ModVfs.HasReparsePointInAncestorChain(srcParent, fullSrcZip))
            {
                return ModImportJobResult.Fail("拒绝导入位于符号链接或重解析点祖先目录中的 Mod ZIP");
            }
            if (srcInfo.Length > MaxModZipImportBytes)
            {
                return ModImportJobResult.Fail("Mod 压缩包超过 512 MiB 上限");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            string msg = FormatIoError(nameof(ImportModZip), ex, "读取 Mod ZIP 失败: ", logErrors);
            return ModImportJobResult.Fail(msg);
        }

        string writtenZipPath = "";
        string tempZipCopy = "";
        lock (_modOpGate)
        {
            try
            {
                string fullModsDir = Path.GetFullPath(modsDir);
                if (Directory.Exists(fullModsDir) && ModVfs.HasReparsePointInAncestorChain(fullModsDir, fullModsDir))
                {
                    return ModImportJobResult.Fail("拒绝导入到符号链接或重解析点 Mod 目录");
                }
                Directory.CreateDirectory(fullModsDir);

                // Copy to a private temp file inside modsDir before inspecting to eliminate source TOCTOU.
                tempZipCopy = Path.Combine(fullModsDir, $".import_tmp_{System.Environment.ProcessId}_{Guid.NewGuid():N}.zip");
                using (FileStream srcFs = RegularFileIo.OpenRead(srcZipPath, bufferSize: 65536))
                using (FileStream tmpFs = new(tempZipCopy, FileMode.CreateNew, System.IO.FileAccess.Write, FileShare.None, bufferSize: 65536))
                {
                    byte[] copyBuf = new byte[65536];
                    long copied = 0;
                    int n;
                    while ((n = srcFs.Read(copyBuf, 0, copyBuf.Length)) > 0)
                    {
                        copied += n;
                        if (copied > MaxModZipImportBytes)
                            return ModImportJobResult.Fail("Mod 压缩包超过 512 MiB 上限");
                        tmpFs.Write(copyBuf, 0, n);
                    }
                    if (copied <= 0)
                        return ModImportJobResult.Fail("待导入的 Mod ZIP 为空文件");
                    tmpFs.Flush(flushToDisk: true);
                }

                ModZipInspectionResult inspect = ModVfs.InspectZipArchive(tempZipCopy);
                if (!inspect.Ok)
                {
                    return ModImportJobResult.Fail(PathRedactor.Redact(inspect.Error));
                }
                if (inspect.HasSaveSignature)
                {
                    return ModImportJobResult.Fail("该 ZIP 包含存档文件，请通过「存档导入 / 导出」导入");
                }
                if (!inspect.HasModSignature)
                {
                    return ModImportJobResult.Fail("未在该 ZIP 中检测到已知 Mod 目录（如 Picture/cg/Hair/DLC_data）或字体文件");
                }

                string rawName = string.IsNullOrWhiteSpace(displayName) ? Path.GetFileName(srcZipPath) : displayName;
                string safeFileName = ModConfigStore.SanitizeModFileName(rawName, requireZipExtension: true);
                string targetFileName = ResolveUniqueFileName(fullModsDir, safeFileName);
                string targetFullPath = Path.GetFullPath(Path.Combine(fullModsDir, targetFileName));
                string rootWithSep = fullModsDir.EndsWith(Path.DirectorySeparatorChar)
                    ? fullModsDir
                    : fullModsDir + Path.DirectorySeparatorChar;
                if (!targetFullPath.StartsWith(rootWithSep, AtomicFileIo.PathComparison)
                    || ModVfs.HasReparsePointInAncestorChain(fullModsDir, targetFullPath))
                {
                    return ModImportJobResult.Fail("Mod 导入目标路径不安全或包含重解析点祖先目录");
                }

                AtomicFileIo.MoveWithRetry(tempZipCopy, targetFullPath);
                tempZipCopy = "";
                writtenZipPath = targetFullPath;

                ModConfigFileDto cfg = ModConfigStore.SyncWithDirectory(modsDir);
                int idx = cfg.Mods.FindIndex(m => string.Equals(m.SourcePath, targetFileName, StringComparison.OrdinalIgnoreCase));
                ModEntryDto importedEntry;
                if (idx >= 0)
                {
                    importedEntry = cfg.Mods[idx];
                    cfg.Mods.RemoveAt(idx);
                    importedEntry.Enabled = true;
                    if (inspect.IsLikelyLanguagePack)
                        importedEntry.IgnoreScripts = true;
                    cfg.Mods.Insert(0, importedEntry);
                }
                else
                {
                    importedEntry = new ModEntryDto
                    {
                        Id = ModConfigStore.MakeModId(targetFileName),
                        Name = targetFileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
                            ? targetFileName[..^4]
                            : targetFileName,
                        SourcePath = targetFileName,
                        Enabled = true,
                        Order = cfg.Mods.Count + 1,
                        IgnoreScripts = inspect.IsLikelyLanguagePack,
                    };
                    cfg.Mods.Insert(0, importedEntry);
                }
                ModConfigStore.NormalizeOrdersDescending(cfg.Mods);
                ModConfigStore.Save(modsDir, cfg);
                ClearModMetaCache();
                writtenZipPath = "";

                return new ModImportJobResult
                {
                    Ok = true,
                    Id = importedEntry.Id,
                    Name = importedEntry.Name,
                    SourcePath = importedEntry.SourcePath,
                    HasScripts = inspect.HasScriptChanges,
                    IgnoreScripts = importedEntry.IgnoreScripts,
                    IsLikelyLanguagePack = inspect.IsLikelyLanguagePack,
                    EntryCount = inspect.EntryCount,
                    NestedPatchDirs = inspect.NestedPatchDirs.Count > 0 ? inspect.NestedPatchDirs.ToArray() : Array.Empty<string>(),
                };
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (!string.IsNullOrEmpty(writtenZipPath))
                {
                    try { if (File.Exists(writtenZipPath)) File.Delete(writtenZipPath); } catch { }
                }
                string msg = FormatIoError(nameof(ImportModZip), ex, "导入 Mod 失败: ", logErrors);
                return ModImportJobResult.Fail(msg);
            }
            finally
            {
                if (!string.IsNullOrEmpty(tempZipCopy))
                {
                    try { if (File.Exists(tempZipCopy)) File.Delete(tempZipCopy); } catch { }
                }
            }
        }
    }

    /// <summary>
    /// Extracts a detected nested patch <c>Data/</c> subdirectory from an existing Mod into a standalone
    /// overlay .zip placed directly above the parent Mod in priority order.
    /// </summary>
    public Godot.Collections.Dictionary ExtractNestedPatchZip(string modsDir, string modId, string patchDir)
    {
        ModImportJobResult res = ExtractNestedPatchZipCore(modsDir, modId, patchDir, logErrors: true);
        LastError = res.Ok ? "" : res.Error;
        return res.ToGodotDictionary();
    }

    private ModImportJobResult ExtractNestedPatchZipCore(string modsDir, string modId, string patchDir, bool logErrors)
    {
        if (string.IsNullOrWhiteSpace(modsDir) || string.IsNullOrWhiteSpace(modId) || string.IsNullOrWhiteSpace(patchDir))
        {
            return ModImportJobResult.Fail("缺少 Mod 或补丁子目录参数");
        }

        string writtenPatchPath = "";
        lock (_modOpGate)
        {
            try
            {
                ModConfigFileDto cfg = ModConfigStore.SyncWithDirectory(modsDir);
                int parentIdx = cfg.Mods.FindIndex(m => string.Equals(m.Id, modId, StringComparison.OrdinalIgnoreCase));
                if (parentIdx < 0)
                {
                    return ModImportJobResult.Fail("未找到指定的 Mod 条目");
                }
                ModEntryDto parent = cfg.Mods[parentIdx];
                if (!ModConfigStore.IsSafeRelativeSourcePath(parent.SourcePath))
                {
                    return ModImportJobResult.Fail("非法的 Mod 源路径");
                }

                string fullModsDir = Path.GetFullPath(modsDir);
                string fullSrc = Path.GetFullPath(Path.Combine(fullModsDir, parent.SourcePath));
                string rootWithSep = fullModsDir.EndsWith(Path.DirectorySeparatorChar)
                    ? fullModsDir
                    : fullModsDir + Path.DirectorySeparatorChar;
                StringComparison cmp = OperatingSystem.IsWindows()
                    ? StringComparison.OrdinalIgnoreCase
                    : StringComparison.Ordinal;
                if (!fullSrc.StartsWith(rootWithSep, cmp))
                {
                    return ModImportJobResult.Fail("Mod 源路径越界");
                }
                if (ModVfs.HasReparsePointInAncestorChain(fullModsDir, fullSrc) || IsReparsePointPath(fullSrc))
                {
                    return ModImportJobResult.Fail("拒绝从包含符号链接或重解析点的 Mod 路径提取补丁层");
                }

                bool isDir = Directory.Exists(fullSrc);
                bool isZip = !isDir && File.Exists(fullSrc) && parent.SourcePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);
                if (!isDir && !isZip)
                {
                    return ModImportJobResult.Fail("源 Mod 文件或目录不存在");
                }

                string patchLeaf = patchDir.Replace('\\', '/').Trim('/');
                int slash = patchLeaf.LastIndexOf('/');
                if (slash >= 0)
                    patchLeaf = patchLeaf[(slash + 1)..];
                string rawOutName = $"{parent.Name} - {patchLeaf}.zip";
                string safeFileName = ModConfigStore.SanitizeModFileName(rawOutName, requireZipExtension: true);
                string targetFileName = ResolveUniqueFileName(fullModsDir, safeFileName);
                string targetFullPath = Path.GetFullPath(Path.Combine(fullModsDir, targetFileName));
                if (!targetFullPath.StartsWith(rootWithSep, cmp)
                    || ModVfs.HasReparsePointInAncestorChain(fullModsDir, targetFullPath))
                {
                    return ModImportJobResult.Fail("补丁层目标路径越界或包含重解析点祖先目录");
                }

                if (!ModVfs.TryExtractNestedPatchZip(fullSrc, isZip, patchDir, targetFullPath, out int entryCount, out string err))
                {
                    return ModImportJobResult.Fail(string.IsNullOrWhiteSpace(err) ? "提取补丁层失败" : PathRedactor.Redact(err));
                }
                writtenPatchPath = targetFullPath;

                ModZipInspectionResult patchInspect = ModVfs.InspectZipArchive(targetFullPath);
                cfg = ModConfigStore.SyncWithDirectory(modsDir);
                parentIdx = cfg.Mods.FindIndex(m => string.Equals(m.Id, modId, StringComparison.OrdinalIgnoreCase));
                int patchIdx = cfg.Mods.FindIndex(m => string.Equals(m.SourcePath, targetFileName, StringComparison.OrdinalIgnoreCase));
                ModEntryDto patchEntry;
                if (patchIdx >= 0)
                {
                    patchEntry = cfg.Mods[patchIdx];
                    cfg.Mods.RemoveAt(patchIdx);
                    if (parentIdx > patchIdx)
                        parentIdx--;
                }
                else
                {
                    patchEntry = new ModEntryDto
                    {
                        Id = ModConfigStore.MakeModId(targetFileName),
                        Name = targetFileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
                            ? targetFileName[..^4]
                            : targetFileName,
                        SourcePath = targetFileName,
                    };
                }
                patchEntry.Enabled = true;
                patchEntry.IgnoreScripts = false;
                int insertIdx = parentIdx >= 0 ? parentIdx : 0;
                cfg.Mods.Insert(insertIdx, patchEntry);
                ModConfigStore.NormalizeOrdersDescending(cfg.Mods);
                ModConfigStore.Save(modsDir, cfg);
                ClearModMetaCache();
                writtenPatchPath = "";

                return new ModImportJobResult
                {
                    Ok = true,
                    Id = patchEntry.Id,
                    Name = patchEntry.Name,
                    SourcePath = patchEntry.SourcePath,
                    HasScripts = patchInspect.HasScriptChanges,
                    IgnoreScripts = patchEntry.IgnoreScripts,
                    IsLikelyLanguagePack = patchInspect.IsLikelyLanguagePack,
                    EntryCount = entryCount,
                };
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (!string.IsNullOrEmpty(writtenPatchPath))
                {
                    try { if (File.Exists(writtenPatchPath)) File.Delete(writtenPatchPath); } catch { }
                }
                string msg = FormatIoError(nameof(ExtractNestedPatchZip), ex, "提取补丁层失败: ", logErrors);
                return ModImportJobResult.Fail(msg);
            }
        }
    }

    private bool TryReserveAsyncModJobSlot()
    {
        while (true)
        {
            int cur = Volatile.Read(ref _reservedAsyncModJobs);
            if (cur >= MaxConcurrentAsyncModJobs)
                return false;
            if (Interlocked.CompareExchange(ref _reservedAsyncModJobs, cur + 1, cur) == cur)
                return true;
        }
    }

    private void ReleaseAsyncModJobSlot() => Interlocked.Decrement(ref _reservedAsyncModJobs);

    public int StartImportModZipAsync(string modsDir, string srcZipPath, string displayName = "")
    {
        if (_disposed
            || string.IsNullOrWhiteSpace(modsDir)
            || string.IsNullOrWhiteSpace(srcZipPath)
            || !TryReserveAsyncModJobSlot())
        {
            return -1;
        }
        int jobId = Interlocked.Increment(ref _nextAsyncJobId);
        if (jobId <= 0)
        {
            ReleaseAsyncModJobSlot();
            return -1;
        }
        string modsDirCopy = modsDir;
        string srcZipCopy = srcZipPath;
        string displayCopy = displayName ?? "";
        Task<ModImportJobResult> task = Task.Run(() => ImportModZipCore(modsDirCopy, srcZipCopy, displayCopy, logErrors: false));
        if (!_asyncModJobs.TryAdd(jobId, task))
        {
            ReleaseAsyncModJobSlot();
            return -1;
        }
        return jobId;
    }

    public int StartExtractNestedPatchZipAsync(string modsDir, string modId, string patchDir)
    {
        if (_disposed
            || string.IsNullOrWhiteSpace(modsDir)
            || string.IsNullOrWhiteSpace(modId)
            || string.IsNullOrWhiteSpace(patchDir)
            || !TryReserveAsyncModJobSlot())
        {
            return -1;
        }
        int jobId = Interlocked.Increment(ref _nextAsyncJobId);
        if (jobId <= 0)
        {
            ReleaseAsyncModJobSlot();
            return -1;
        }
        string modsDirCopy = modsDir;
        string modIdCopy = modId;
        string patchDirCopy = patchDir;
        Task<ModImportJobResult> task = Task.Run(() => ExtractNestedPatchZipCore(modsDirCopy, modIdCopy, patchDirCopy, logErrors: false));
        if (!_asyncModJobs.TryAdd(jobId, task))
        {
            ReleaseAsyncModJobSlot();
            return -1;
        }
        return jobId;
    }

    public Godot.Collections.Dictionary PollAsyncModJob(int jobId)
    {
        if (jobId <= 0 || !_asyncModJobs.TryGetValue(jobId, out Task<ModImportJobResult>? task))
        {
            return new Godot.Collections.Dictionary
            {
                ["done"] = true,
                ["result"] = BuildImportError("无效的异步 Mod 任务 ID"),
            };
        }
        if (!task.IsCompleted)
        {
            return new Godot.Collections.Dictionary
            {
                ["done"] = false,
            };
        }
        if (!_asyncModJobs.TryRemove(jobId, out _))
        {
            return new Godot.Collections.Dictionary
            {
                ["done"] = true,
                ["result"] = BuildImportError("异步 Mod 任务结果已被读取"),
            };
        }
        ReleaseAsyncModJobSlot();

        ModImportJobResult res;
        try
        {
            res = task.GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            res = ModImportJobResult.Fail(PathRedactor.Redact(ex.Message));
        }
        LastError = res.Ok ? "" : res.Error;
        return new Godot.Collections.Dictionary
        {
            ["done"] = true,
            ["result"] = res.ToGodotDictionary(),
        };
    }

    public bool HasFile(string logical) => _vfs.HasFile(logical);

    public bool HasDir(string dirPath) => _vfs.HasDir(dirPath);

    public bool FileOrDirExists(string path) => _vfs.FileOrDirExists(path);

    public string ResolveTextureKey(string logical) => _vfs.ResolveTextureKey(logical);

    public string ResolveAudioKey(string logical) => _vfs.ResolveAudioKey(logical);

    public string ResolveTextureSourceName(string logical) => _vfs.ResolveTextureSourceName(logical);

    public string ResolveAudioSourceName(string logical) => _vfs.ResolveAudioSourceName(logical);

    public long GetAudioEntrySize(string logical) => _vfs.GetAudioEntrySize(logical);

    public byte[] ReadBytes(string logical) => _vfs.ReadBytes(logical) ?? Array.Empty<byte>();

    public string ReadTextFile(string rawPath) => _vfs.ReadTextFile(rawPath) ?? "";

    public string GetGameDatMainFontName()
    {
        byte[]? gameDat = _vfs.ReadBytes("basicdata/game.dat") ?? _vfs.ReadBytes("game.dat");
        if (gameDat == null || gameDat.Length == 0)
            return "";
        return WolfDataLoader.ReadGameDatMainFont(gameDat);
    }

    /// <summary>
    /// Resolves and decodes a Mod texture in a single thread-safe call.
    /// Status is returned exclusively by value ("miss", "ok", or "decode_failed") so concurrent
    /// WorkerThreadPool prefetches never race on shared instance fields.
    /// </summary>
    private bool TryDecodeImage(string logical, out Image? image, out string resolvedKey)
    {
        image = null;
        byte[]? rented = null;
        try
        {
            if (!_vfs.TryReadTextureBytes(logical, RentBuffer, ReturnBuffer, out rented, out int size, out string ext, out resolvedKey)
                || rented == null || size <= 0)
            {
                return false;
            }

            ReadOnlySpan<byte> span = rented.AsSpan(0, size);
            string fallbackExt = string.IsNullOrEmpty(ext) ? Path.GetExtension(resolvedKey) : ext;
            string format = MediaPakReader.SniffImageFormat(span, fallbackExt);
            if (!MediaPakReader.TryValidateImageHeaderDimensions(span, format, out string dimErr))
            {
                GD.PushWarning($"[ModVfsBridge] {PathRedactor.Redact($"rejected mod image {resolvedKey} ({format}): {dimErr}")}");
                return false;
            }
            var decoded = new Image();
            Error err = format switch
            {
                "png" => decoded.LoadPngFromBuffer(span),
                "jpg" or "jpeg" => decoded.LoadJpgFromBuffer(span),
                "webp" => decoded.LoadWebpFromBuffer(span),
                "bmp" => decoded.LoadBmpFromBuffer(span),
                "tga" => decoded.LoadTgaFromBuffer(span),
                _ => Error.FileUnrecognized,
            };
            if (err != Error.Ok)
            {
                decoded.Dispose();
                GD.PushWarning($"[ModVfsBridge] {PathRedactor.Redact($"failed to decode mod image {resolvedKey} ({format}): {err}")}");
                return false;
            }
            int width = decoded.GetWidth();
            int height = decoded.GetHeight();
            if (!MediaPakReader.AreImageDimensionsWithinCap(width, height))
            {
                decoded.Dispose();
                GD.PushWarning($"[ModVfsBridge] {PathRedactor.Redact($"decoded mod image {resolvedKey} ({format}) exceeds dimension/pixel cap ({width}x{height})")}");
                return false;
            }
            image = decoded;
            return true;
        }
        finally
        {
            ReturnBuffer(rented);
        }
    }

    public Godot.Collections.Dictionary TryReadImage(string logical)
    {
        if (TryDecodeImage(logical, out Image? image, out string resolvedKey) && image != null)
        {
            return new Godot.Collections.Dictionary
            {
                ["status"] = "ok",
                ["resolved_key"] = resolvedKey,
                ["image"] = image,
            };
        }
        if (string.IsNullOrEmpty(resolvedKey))
        {
            return new Godot.Collections.Dictionary
            {
                ["status"] = "miss",
                ["resolved_key"] = "",
            };
        }
        return new Godot.Collections.Dictionary
        {
            ["status"] = "decode_failed",
            ["resolved_key"] = resolvedKey,
            ["mod_name"] = _vfs.ResolveTextureSourceName(logical),
        };
    }

    public Image? ReadImage(string logical) =>
        TryDecodeImage(logical, out Image? image, out _) ? image : null;

    public AudioStream? ReadAudioStream(string logical)
    {
        AudioStream? stream = ReadAudioStream(logical, out string? error);
        if (stream != null)
            LastError = "";
        else if (error != null)
            LastError = error;
        return stream;
    }

    /// <summary>
    /// Thread-safe audio decode overload that reports any decode failure through <paramref name="error"/>
    /// without mutating <see cref="LastError"/>.
    /// </summary>
    public AudioStream? ReadAudioStream(string logical, out string? error)
    {
        error = null;
        byte[]? rented = null;
        try
        {
            if (!_vfs.TryReadAudioBytes(logical, RentBuffer, ReturnBuffer, out rented, out int size, out string ext, out string resolvedKey)
                || rented == null || size <= 0)
            {
                return null;
            }

            ReadOnlySpan<byte> span = rented.AsSpan(0, size);
            string format = MediaPakReader.SniffAudioFormat(span, ext);
            AudioStream? stream = format switch
            {
                "ogg" => AudioStreamOggVorbis.LoadFromBuffer(span),
                "mp3" => AudioStreamMP3.LoadFromBuffer(span),
                "wav" => MediaPakReader.LoadWavFromBuffer(span),
                _ => null,
            };
            if (stream == null)
            {
                error = PathRedactor.Redact($"failed to decode mod audio {resolvedKey} ({format})");
                return null;
            }
            return stream;
        }
        finally
        {
            ReturnBuffer(rented);
        }
    }

    public Godot.Collections.Dictionary FindPrimaryFont()
    {
        string preferred = GetGameDatMainFontName();
        ModFontMatch? match = _vfs.FindPrimaryFont(preferred, allowEmptyBytes: true);
        if (match == null)
            return new Godot.Collections.Dictionary();
        return new Godot.Collections.Dictionary
        {
            ["mod_id"] = match.ModId,
            ["mod_name"] = match.ModName,
            ["path"] = match.LogicalPath,
            ["file_name"] = match.FileName,
            ["bytes"] = match.Bytes,
        };
    }

    private bool TrySyncConfig(string modsDir, string callerName, out ModConfigFileDto cfg)
    {
        try
        {
            cfg = ModConfigStore.SyncWithDirectory(modsDir);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            RecordIoError(callerName, ex);
            cfg = new ModConfigFileDto { SchemaVersion = ModConfigStore.CurrentSchemaVersion };
            return false;
        }
    }

    private string RecordIoError(string callerName, Exception ex, string prefix = "")
    {
        string msg = FormatIoError(callerName, ex, prefix, logError: true);
        LastError = msg;
        return msg;
    }

    private static string FormatIoError(string callerName, Exception ex, string prefix, bool logError)
    {
        string safeErr = PathRedactor.Redact(ex.Message);
        string msg = string.IsNullOrEmpty(prefix) ? safeErr : $"{prefix}{safeErr}";
        if (logError)
            GD.PushError($"[ModVfsBridge] {callerName} failed: {msg}");
        return msg;
    }

    private static Godot.Collections.Dictionary BuildImportError(string error) => new()
    {
        ["ok"] = false,
        ["id"] = "",
        ["name"] = "",
        ["source_path"] = "",
        ["has_scripts"] = false,
        ["entry_count"] = 0,
        ["nested_patch_dirs"] = new Godot.Collections.Array(),
        ["error"] = error,
    };

    private static bool NameOccupiedIgnoreCase(string modsDir, string fileName)
    {
        if (!Directory.Exists(modsDir))
            return false;
        try
        {
            foreach (string entry in Directory.EnumerateFileSystemEntries(modsDir))
            {
                if (string.Equals(Path.GetFileName(entry), fileName, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return File.Exists(Path.Combine(modsDir, fileName));
        }
        return false;
    }

    private static string ResolveUniqueFileName(string modsDir, string baseFileName)
    {
        if (!NameOccupiedIgnoreCase(modsDir, baseFileName))
            return baseFileName;
        string stem = baseFileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
            ? baseFileName[..^4]
            : baseFileName;
        string ext = baseFileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ? ".zip" : "";
        for (int i = 2; i < 10_000; i++)
        {
            string candidate = $"{stem}_{i}{ext}";
            if (!NameOccupiedIgnoreCase(modsDir, candidate))
                return candidate;
        }
        return $"{stem}_{Guid.NewGuid():N}{ext}";
    }

    private static void CopyFileAtomic(string srcPath, string dstPath)
    {
        string tempPath = $"{dstPath}.{System.Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var src = new FileStream(srcPath, FileMode.Open, System.IO.FileAccess.Read, FileShare.Read))
            using (var dst = new FileStream(tempPath, FileMode.CreateNew, System.IO.FileAccess.Write, FileShare.None))
            {
                src.CopyTo(dst, 65536);
                dst.Flush(true);
            }
            File.Move(tempPath, dstPath, overwrite: true);
        }
        catch
        {
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { }
            }
            throw;
        }
    }

    private byte[] RentBuffer(int size)
    {
        if (size <= SharedPoolMaxBytes)
            return ArrayPool<byte>.Shared.Rent(size);

        if (size <= LargePoolRetainMaxBytes)
        {
            lock (_largePoolGate)
            {
                int bestIndex = -1;
                int bestLen = int.MaxValue;
                for (int i = 0; i < _largeBufferPool.Length; i++)
                {
                    byte[]? candidate = _largeBufferPool[i];
                    if (candidate != null && candidate.Length >= size && candidate.Length < bestLen)
                    {
                        bestIndex = i;
                        bestLen = candidate.Length;
                    }
                }
                if (bestIndex >= 0)
                {
                    byte[] reused = _largeBufferPool[bestIndex]!;
                    _largeBufferPool[bestIndex] = null;
                    return reused;
                }
            }
        }
        return new byte[size];
    }

    private static bool IsReparsePointPath(string path)
    {
        try
        {
            return (File.Exists(path) || Directory.Exists(path))
                && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return true;
        }
    }

    private void ReturnBuffer(byte[]? buf)
    {
        if (buf == null || buf.Length == 0)
            return;
        if (buf.Length <= SharedPoolMaxBytes)
        {
            ArrayPool<byte>.Shared.Return(buf);
            return;
        }
        if (buf.Length <= LargePoolRetainMaxBytes)
        {
            lock (_largePoolGate)
            {
                int emptyIndex = -1;
                int smallestIndex = -1;
                int smallestLen = int.MaxValue;
                for (int i = 0; i < _largeBufferPool.Length; i++)
                {
                    byte[]? slot = _largeBufferPool[i];
                    if (slot == null)
                    {
                        emptyIndex = i;
                        break;
                    }
                    if (slot.Length < smallestLen)
                    {
                        smallestLen = slot.Length;
                        smallestIndex = i;
                    }
                }
                if (emptyIndex >= 0)
                    _largeBufferPool[emptyIndex] = buf;
                else if (smallestIndex >= 0 && buf.Length > smallestLen)
                    _largeBufferPool[smallestIndex] = buf;
            }
        }
    }
}
