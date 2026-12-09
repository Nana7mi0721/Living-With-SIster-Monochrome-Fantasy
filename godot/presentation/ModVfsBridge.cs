using System;
using System.Buffers;
using System.IO;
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
    private const int LargePoolMaxBytes = 16 * 1024 * 1024;
    private const int LargePoolSlotCount = 2;

    private readonly ModVfs _vfs = new();
    private readonly object _largePoolGate = new();
    private readonly byte[]?[] _largeBufferPool = new byte[LargePoolSlotCount][];

    internal ModVfs Inner => _vfs;

    public string LastError { get; private set; } = "";
    public int MountedModCount => _vfs.MountedModCount;
    public int FileCount => _vfs.FileCount;
    public int DirectoryCount => _vfs.DirectoryCount;
    public bool HasActiveScriptOverrides => _vfs.HasActiveScriptOverrides;
    public string ScriptProfileHash => _vfs.ScriptProfileHash;

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            TrimCache();
            _vfs.Dispose();
        }
        base.Dispose(disposing);
    }

    public void Close()
    {
        TrimCache();
        _vfs.Close();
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
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { LastError = ex.Message; }
    }

    public void ClearSafeBootMarker(string modsDir) => ModConfigStore.ClearSafeBootMarker(modsDir);

    public bool HasAnyEnabledMod(string modsDir)
    {
        if (string.IsNullOrWhiteSpace(modsDir) || !Directory.Exists(modsDir))
            return false;
        ModConfigFileDto cfg = ModConfigStore.SyncWithDirectory(modsDir);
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
            return false;
        }
        ModConfigFileDto cfg = ModConfigStore.SyncWithDirectory(modsDir);
        _vfs.Mount(modsDir, cfg, skipAll);
        return _vfs.MountedModCount > 0;
    }

    public Godot.Collections.Array GetMountErrors()
    {
        var arr = new Godot.Collections.Array();
        foreach (string err in _vfs.MountErrors)
            arr.Add(err);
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
        var list = new Godot.Collections.Array();
        if (string.IsNullOrWhiteSpace(modsDir) || !Directory.Exists(modsDir))
            return list;

        ModConfigFileDto cfg = ModConfigStore.SyncWithDirectory(modsDir);
        var summaryById = new System.Collections.Generic.Dictionary<string, ModMountSummary>(StringComparer.OrdinalIgnoreCase);
        foreach (ModMountSummary s in _vfs.Summaries)
            summaryById[s.Id] = s;

        string fullModsDir = Path.GetFullPath(modsDir);
        foreach (ModEntryDto entry in cfg.Mods)
        {
            bool hasSummary = summaryById.TryGetValue(entry.Id, out ModMountSummary? sum) && sum != null;
            string fullSrc = Path.GetFullPath(Path.Combine(fullModsDir, entry.SourcePath));
            bool isZip = entry.SourcePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) && File.Exists(fullSrc);
            bool hasScripts = hasSummary
                ? sum!.HasScripts
                : (isZip && ModVfs.InspectZipArchive(fullSrc).HasScriptChanges);
            bool effectiveScripts = hasSummary && sum!.EffectiveScripts;
            bool likelyLang = hasSummary
                ? sum!.IsLikelyLanguagePack
                : (isZip && ModVfs.InspectZipArchive(fullSrc).IsLikelyLanguagePack);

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
                ["error"] = hasSummary ? sum!.Error : "",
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
            LastError = ex.Message;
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
            LastError = ex.Message;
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
            LastError = ex.Message;
            return false;
        }
    }

    public bool DeleteMod(string modsDir, string modId)
    {
        LastError = "";
        if (string.IsNullOrWhiteSpace(modsDir) || string.IsNullOrWhiteSpace(modId))
            return false;
        try
        {
            ModConfigFileDto cfg = ModConfigStore.SyncWithDirectory(modsDir);
            int idx = cfg.Mods.FindIndex(m => string.Equals(m.Id, modId, StringComparison.OrdinalIgnoreCase));
            if (idx < 0)
                return false;
            ModEntryDto entry = cfg.Mods[idx];
            if (!ModConfigStore.IsSafeRelativeSourcePath(entry.SourcePath))
                return false;

            // Close open ZIP handles before deleting files on Windows.
            _vfs.Close();

            string fullModsDir = Path.GetFullPath(modsDir);
            string fullTarget = Path.GetFullPath(Path.Combine(fullModsDir, entry.SourcePath));
            string rootWithSep = fullModsDir.EndsWith(Path.DirectorySeparatorChar)
                ? fullModsDir
                : fullModsDir + Path.DirectorySeparatorChar;
            StringComparison cmp = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            if (!fullTarget.StartsWith(rootWithSep, cmp))
                return false;

            if (File.Exists(fullTarget))
                File.Delete(fullTarget);
            else if (Directory.Exists(fullTarget))
                Directory.Delete(fullTarget, recursive: true);

            cfg.Mods.RemoveAt(idx);
            ModConfigStore.NormalizeOrdersDescending(cfg.Mods);
            ModConfigStore.Save(modsDir, cfg);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LastError = ex.Message;
            return false;
        }
    }

    public Godot.Collections.Dictionary InspectZipForMod(string zipPath)
    {
        ModZipInspectionResult res = ModVfs.InspectZipArchive(zipPath);
        var fonts = new Godot.Collections.Array();
        foreach (string f in res.FontNames)
            fonts.Add(f);
        return new Godot.Collections.Dictionary
        {
            ["ok"] = res.Ok,
            ["is_mod_zip"] = res.IsModZip,
            ["has_save_signature"] = res.HasSaveSignature,
            ["has_mod_signature"] = res.HasModSignature,
            ["has_script_changes"] = res.HasScriptChanges,
            ["entry_count"] = res.EntryCount,
            ["fonts"] = fonts,
            ["error"] = res.Error,
        };
    }

    public Godot.Collections.Dictionary ImportModZip(string modsDir, string srcZipPath, string displayName = "")
    {
        LastError = "";
        if (string.IsNullOrWhiteSpace(modsDir) || string.IsNullOrWhiteSpace(srcZipPath) || !File.Exists(srcZipPath))
        {
            LastError = "待导入的 Mod ZIP 文件不存在";
            return BuildImportError(LastError);
        }

        ModZipInspectionResult inspect = ModVfs.InspectZipArchive(srcZipPath);
        if (!inspect.Ok)
        {
            LastError = inspect.Error;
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

        try
        {
            Directory.CreateDirectory(modsDir);
            string rawName = string.IsNullOrWhiteSpace(displayName) ? Path.GetFileName(srcZipPath) : displayName;
            string safeFileName = ModConfigStore.SanitizeModFileName(rawName, requireZipExtension: true);
            string targetFileName = ResolveUniqueFileName(modsDir, safeFileName);
            string targetFullPath = Path.Combine(modsDir, targetFileName);

            CopyFileAtomic(srcZipPath, targetFullPath);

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
                ["error"] = "",
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LastError = $"导入 Mod 失败: {ex.Message}";
            return BuildImportError(LastError);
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
            string format = MediaPakReader.SniffImageFormat(span, ext);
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
                LastError = $"failed to decode mod image {resolvedKey} ({format}): {err}";
                return null;
            }
            LastError = "";
            return image;
        }
        finally
        {
            ReturnBuffer(rented);
        }
    }

    public AudioStream? ReadAudioStream(string logical)
    {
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
                LastError = $"failed to decode mod audio {resolvedKey} ({format})";
                return null;
            }
            LastError = "";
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

    private static Godot.Collections.Dictionary BuildImportError(string error) => new()
    {
        ["ok"] = false,
        ["id"] = "",
        ["name"] = "",
        ["source_path"] = "",
        ["has_scripts"] = false,
        ["entry_count"] = 0,
        ["error"] = error,
    };

    private static string ResolveUniqueFileName(string modsDir, string baseFileName)
    {
        if (!File.Exists(Path.Combine(modsDir, baseFileName)))
            return baseFileName;
        string stem = baseFileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
            ? baseFileName[..^4]
            : baseFileName;
        string ext = baseFileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ? ".zip" : "";
        for (int i = 2; i < 10_000; i++)
        {
            string candidate = $"{stem}_{i}{ext}";
            if (!File.Exists(Path.Combine(modsDir, candidate)))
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
            using (var dst = new FileStream(tempPath, FileMode.Create, System.IO.FileAccess.Write, FileShare.None))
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

        if (size <= LargePoolMaxBytes)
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

    private void ReturnBuffer(byte[]? buf)
    {
        if (buf == null || buf.Length == 0)
            return;
        if (buf.Length <= SharedPoolMaxBytes)
        {
            ArrayPool<byte>.Shared.Return(buf);
            return;
        }
        if (buf.Length <= LargePoolMaxBytes)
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
