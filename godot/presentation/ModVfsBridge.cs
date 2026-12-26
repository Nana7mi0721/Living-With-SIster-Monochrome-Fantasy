using System;
using System.Buffers;
using System.IO;
using System.Threading;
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

    private readonly ModVfs _vfs = new();
    private readonly object _largePoolGate = new();
    private readonly byte[]?[] _largeBufferPool;
    private long _mountEpoch;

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

    public string LastError { get; private set; } = "";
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
            TrimCache();
            _vfs.Dispose();
            Interlocked.Increment(ref _mountEpoch);
        }
        base.Dispose(disposing);
    }

    public void Close()
    {
        TrimCache();
        _vfs.Close();
        Interlocked.Increment(ref _mountEpoch);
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

    public bool MountFromModsDir(string modsDir, bool skipAll = false)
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
            ModZipInspectionResult? unmountedZipInspect = (!hasSummary && isZip) ? ModVfs.InspectZipArchive(fullSrc) : null;
            bool dirHasScripts = false;
            bool dirLikelyLang = false;
            System.Collections.Generic.List<string>? dirNestedPatchDirs = null;
            if (!hasSummary && isDir)
            {
                ModVfs.InspectDirectoryHeuristics(fullSrc, out dirHasScripts, out dirLikelyLang, out dirNestedPatchDirs);
            }
            bool hasScripts = hasSummary
                ? sum!.HasScripts
                : (unmountedZipInspect != null ? unmountedZipInspect.HasScriptChanges : dirHasScripts);
            bool effectiveScripts = hasSummary && sum!.EffectiveScripts;
            bool likelyLang = hasSummary
                ? sum!.IsLikelyLanguagePack
                : (unmountedZipInspect != null ? unmountedZipInspect.IsLikelyLanguagePack : dirLikelyLang);
            var patchDirs = new Godot.Collections.Array();
            if (hasSummary && sum!.NestedPatchDirs.Count > 0)
            {
                foreach (string d in sum.NestedPatchDirs)
                    patchDirs.Add(d);
            }
            else if (unmountedZipInspect != null && unmountedZipInspect.NestedPatchDirs.Count > 0)
            {
                foreach (string d in unmountedZipInspect.NestedPatchDirs)
                    patchDirs.Add(d);
            }
            else if (dirNestedPatchDirs != null && dirNestedPatchDirs.Count > 0)
            {
                foreach (string d in dirNestedPatchDirs)
                    patchDirs.Add(d);
            }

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

    public bool SetModIgnoreScripts(string modsDir, string modId, bool ignoreScripts)
    {
        LastError = "";
        if (string.IsNullOrWhiteSpace(modsDir) || string.IsNullOrWhiteSpace(modId))
            return false;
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

    /// <summary>
    /// Moves a Mod up (delta &lt; 0, higher priority) or down (delta &gt; 0, lower priority).
    /// </summary>
    public bool MoveModOrder(string modsDir, string modId, int delta)
    {
        LastError = "";
        if (string.IsNullOrWhiteSpace(modsDir) || string.IsNullOrWhiteSpace(modId) || delta == 0)
            return false;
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

    public bool DeleteMod(string modsDir, string modId)
    {
        LastError = "";
        if (string.IsNullOrWhiteSpace(modsDir) || string.IsNullOrWhiteSpace(modId))
            return false;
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
        LastError = "";
        if (string.IsNullOrWhiteSpace(modsDir) || string.IsNullOrWhiteSpace(srcZipPath) || !File.Exists(srcZipPath))
        {
            LastError = "待导入的 Mod ZIP 文件不存在";
            return BuildImportError(LastError);
        }
        try
        {
            string fullSrcZip = Path.GetFullPath(srcZipPath);
            var srcInfo = new FileInfo(fullSrcZip);
            if (!srcInfo.Exists || srcInfo.Length <= 0)
            {
                LastError = "待导入的 Mod ZIP 为空文件";
                return BuildImportError(LastError);
            }
            if ((srcInfo.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                LastError = "拒绝导入符号链接 Mod ZIP";
                return BuildImportError(LastError);
            }
            string? srcParent = Path.GetDirectoryName(fullSrcZip);
            if (!string.IsNullOrEmpty(srcParent) && ModVfs.HasReparsePointInAncestorChain(srcParent, fullSrcZip))
            {
                LastError = "拒绝导入位于符号链接或重解析点祖先目录中的 Mod ZIP";
                return BuildImportError(LastError);
            }
            if (srcInfo.Length > MaxModZipImportBytes)
            {
                LastError = "Mod 压缩包超过 512 MiB 上限";
                return BuildImportError(LastError);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return BuildImportError(RecordIoError(nameof(ImportModZip), ex, "读取 Mod ZIP 失败: "));
        }

        ModZipInspectionResult inspect = ModVfs.InspectZipArchive(srcZipPath);
        if (!inspect.Ok)
        {
            LastError = PathRedactor.Redact(inspect.Error);
            return BuildImportError(LastError);
        }
        if (inspect.HasSaveSignature)
        {
            LastError = "该 ZIP 包含存档文件，请通过「存档导入 / 导出」导入";
            return BuildImportError(LastError);
        }
        if (!inspect.HasModSignature)
        {
            LastError = "未在该 ZIP 中检测到已知 Mod 目录（如 Picture/cg/Hair/DLC_data）或字体文件";
            return BuildImportError(LastError);
        }

        string writtenZipPath = "";
        try
        {
            string fullModsDir = Path.GetFullPath(modsDir);
            if (Directory.Exists(fullModsDir) && ModVfs.HasReparsePointInAncestorChain(fullModsDir, fullModsDir))
            {
                LastError = "拒绝导入到符号链接或重解析点 Mod 目录";
                return BuildImportError(LastError);
            }
            Directory.CreateDirectory(fullModsDir);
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
                LastError = "Mod 导入目标路径不安全或包含重解析点祖先目录";
                return BuildImportError(LastError);
            }

            CopyFileAtomic(srcZipPath, targetFullPath);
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
            writtenZipPath = "";

            var nestedPatches = new Godot.Collections.Array();
            foreach (string p in inspect.NestedPatchDirs)
                nestedPatches.Add(p);

            return new Godot.Collections.Dictionary
            {
                ["ok"] = true,
                ["id"] = importedEntry.Id,
                ["name"] = importedEntry.Name,
                ["source_path"] = importedEntry.SourcePath,
                ["has_scripts"] = inspect.HasScriptChanges,
                ["ignore_scripts"] = importedEntry.IgnoreScripts,
                ["is_likely_language_pack"] = inspect.IsLikelyLanguagePack,
                ["entry_count"] = inspect.EntryCount,
                ["nested_patch_dirs"] = nestedPatches,
                ["error"] = "",
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (!string.IsNullOrEmpty(writtenZipPath))
            {
                try { if (File.Exists(writtenZipPath)) File.Delete(writtenZipPath); } catch { }
            }
            return BuildImportError(RecordIoError(nameof(ImportModZip), ex, "导入 Mod 失败: "));
        }
    }

    /// <summary>
    /// Extracts a detected nested patch <c>Data/</c> subdirectory from an existing Mod into a standalone
    /// overlay .zip placed directly above the parent Mod in priority order.
    /// </summary>
    public Godot.Collections.Dictionary ExtractNestedPatchZip(string modsDir, string modId, string patchDir)
    {
        LastError = "";
        if (string.IsNullOrWhiteSpace(modsDir) || string.IsNullOrWhiteSpace(modId) || string.IsNullOrWhiteSpace(patchDir))
        {
            LastError = "缺少 Mod 或补丁子目录参数";
            return BuildImportError(LastError);
        }

        string writtenPatchPath = "";
        try
        {
            ModConfigFileDto cfg = ModConfigStore.SyncWithDirectory(modsDir);
            int parentIdx = cfg.Mods.FindIndex(m => string.Equals(m.Id, modId, StringComparison.OrdinalIgnoreCase));
            if (parentIdx < 0)
            {
                LastError = "未找到指定的 Mod 条目";
                return BuildImportError(LastError);
            }
            ModEntryDto parent = cfg.Mods[parentIdx];
            if (!ModConfigStore.IsSafeRelativeSourcePath(parent.SourcePath))
            {
                LastError = "非法的 Mod 源路径";
                return BuildImportError(LastError);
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
                LastError = "Mod 源路径越界";
                return BuildImportError(LastError);
            }
            if (ModVfs.HasReparsePointInAncestorChain(fullModsDir, fullSrc) || IsReparsePointPath(fullSrc))
            {
                LastError = "拒绝从包含符号链接或重解析点的 Mod 路径提取补丁层";
                return BuildImportError(LastError);
            }

            bool isDir = Directory.Exists(fullSrc);
            bool isZip = !isDir && File.Exists(fullSrc) && parent.SourcePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);
            if (!isDir && !isZip)
            {
                LastError = "源 Mod 文件或目录不存在";
                return BuildImportError(LastError);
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
                LastError = "补丁层目标路径越界或包含重解析点祖先目录";
                return BuildImportError(LastError);
            }

            if (!ModVfs.TryExtractNestedPatchZip(fullSrc, isZip, patchDir, targetFullPath, out int entryCount, out string err))
            {
                LastError = string.IsNullOrWhiteSpace(err) ? "提取补丁层失败" : PathRedactor.Redact(err);
                return BuildImportError(LastError);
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
            writtenPatchPath = "";

            return new Godot.Collections.Dictionary
            {
                ["ok"] = true,
                ["id"] = patchEntry.Id,
                ["name"] = patchEntry.Name,
                ["source_path"] = patchEntry.SourcePath,
                ["has_scripts"] = patchInspect.HasScriptChanges,
                ["ignore_scripts"] = patchEntry.IgnoreScripts,
                ["is_likely_language_pack"] = patchInspect.IsLikelyLanguagePack,
                ["entry_count"] = entryCount,
                ["nested_patch_dirs"] = new Godot.Collections.Array(),
                ["error"] = "",
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (!string.IsNullOrEmpty(writtenPatchPath))
            {
                try { if (File.Exists(writtenPatchPath)) File.Delete(writtenPatchPath); } catch { }
            }
            return BuildImportError(RecordIoError(nameof(ExtractNestedPatchZip), ex, "提取补丁层失败: "));
        }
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
    public Godot.Collections.Dictionary TryReadImage(string logical)
    {
        byte[]? rented = null;
        try
        {
            if (!_vfs.TryReadTextureBytes(logical, RentBuffer, ReturnBuffer, out rented, out int size, out string ext, out string resolvedKey)
                || rented == null || size <= 0)
            {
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

            ReadOnlySpan<byte> span = rented.AsSpan(0, size);
            string fallbackExt = string.IsNullOrEmpty(ext) ? Path.GetExtension(resolvedKey) : ext;
            string format = MediaPakReader.SniffImageFormat(span, fallbackExt);
            if (!MediaPakReader.TryValidateImageHeaderDimensions(span, format, out string dimErr))
            {
                GD.PushWarning($"[ModVfsBridge] {PathRedactor.Redact($"rejected mod image {resolvedKey} ({format}): {dimErr}")}");
                return new Godot.Collections.Dictionary
                {
                    ["status"] = "decode_failed",
                    ["resolved_key"] = resolvedKey,
                    ["mod_name"] = _vfs.ResolveTextureSourceName(logical),
                };
            }
            var image = new Image();
            Error err = format switch
            {
                "png" => image.LoadPngFromBuffer(span),
                "jpg" or "jpeg" => image.LoadJpgFromBuffer(span),
                "webp" => image.LoadWebpFromBuffer(span),
                "bmp" => image.LoadBmpFromBuffer(span),
                "tga" => image.LoadTgaFromBuffer(span),
                _ => Error.FileUnrecognized,
            };
            if (err != Error.Ok)
            {
                image.Dispose();
                GD.PushWarning($"[ModVfsBridge] {PathRedactor.Redact($"failed to decode mod image {resolvedKey} ({format}): {err}")}");
                return new Godot.Collections.Dictionary
                {
                    ["status"] = "decode_failed",
                    ["resolved_key"] = resolvedKey,
                    ["mod_name"] = _vfs.ResolveTextureSourceName(logical),
                };
            }
            int width = image.GetWidth();
            int height = image.GetHeight();
            if (!MediaPakReader.AreImageDimensionsWithinCap(width, height))
            {
                image.Dispose();
                GD.PushWarning($"[ModVfsBridge] {PathRedactor.Redact($"decoded mod image {resolvedKey} ({format}) exceeds dimension/pixel cap ({width}x{height})")}");
                return new Godot.Collections.Dictionary
                {
                    ["status"] = "decode_failed",
                    ["resolved_key"] = resolvedKey,
                    ["mod_name"] = _vfs.ResolveTextureSourceName(logical),
                };
            }
            return new Godot.Collections.Dictionary
            {
                ["status"] = "ok",
                ["resolved_key"] = resolvedKey,
                ["image"] = image,
            };
        }
        finally
        {
            ReturnBuffer(rented);
        }
    }

    public Image? ReadImage(string logical)
    {
        byte[]? rented = null;
        try
        {
            if (!_vfs.TryReadTextureBytes(logical, RentBuffer, ReturnBuffer, out rented, out int size, out string ext, out string resolvedKey)
                || rented == null || size <= 0)
            {
                return null;
            }

            ReadOnlySpan<byte> span = rented.AsSpan(0, size);
            string fallbackExt = string.IsNullOrEmpty(ext) ? Path.GetExtension(resolvedKey) : ext;
            string format = MediaPakReader.SniffImageFormat(span, fallbackExt);
            if (!MediaPakReader.TryValidateImageHeaderDimensions(span, format, out string dimErr))
            {
                GD.PushWarning($"[ModVfsBridge] {PathRedactor.Redact($"rejected mod image {resolvedKey} ({format}): {dimErr}")}");
                return null;
            }
            var image = new Image();
            Error err = format switch
            {
                "png" => image.LoadPngFromBuffer(span),
                "jpg" or "jpeg" => image.LoadJpgFromBuffer(span),
                "webp" => image.LoadWebpFromBuffer(span),
                "bmp" => image.LoadBmpFromBuffer(span),
                "tga" => image.LoadTgaFromBuffer(span),
                _ => Error.FileUnrecognized,
            };
            if (err != Error.Ok)
            {
                image.Dispose();
                GD.PushWarning($"[ModVfsBridge] {PathRedactor.Redact($"failed to decode mod image {resolvedKey} ({format}): {err}")}");
                return null;
            }
            int width = image.GetWidth();
            int height = image.GetHeight();
            if (!MediaPakReader.AreImageDimensionsWithinCap(width, height))
            {
                image.Dispose();
                GD.PushWarning($"[ModVfsBridge] {PathRedactor.Redact($"decoded mod image {resolvedKey} ({format}) exceeds dimension/pixel cap ({width}x{height})")}");
                return null;
            }
            return image;
        }
        finally
        {
            ReturnBuffer(rented);
        }
    }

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
        string safeErr = PathRedactor.Redact(ex.Message);
        string msg = string.IsNullOrEmpty(prefix) ? safeErr : $"{prefix}{safeErr}";
        LastError = msg;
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
