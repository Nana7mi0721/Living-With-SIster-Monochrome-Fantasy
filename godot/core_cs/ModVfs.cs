using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;

namespace Lwsmf.Core;

public sealed class ModMountSummary
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string SourcePath { get; init; } = "";
    public string Kind { get; init; } = "dir";
    public bool Enabled { get; init; }
    public int Order { get; init; }
    public bool IgnoreScripts { get; init; }
    public bool Mounted { get; init; }
    public int FileCount { get; init; }
    public bool HasScripts { get; init; }
    public string Error { get; init; } = "";
}

public sealed class ModFontMatch
{
    public string ModId { get; init; } = "";
    public string LogicalPath { get; init; } = "";
    public string FileName { get; init; } = "";
    public byte[] Bytes { get; init; } = Array.Empty<byte>();
}

public sealed class ModZipInspectionResult
{
    public bool Ok { get; init; }
    public bool IsModZip { get; init; }
    public bool HasSaveSignature { get; init; }
    public bool HasModSignature { get; init; }
    public bool HasScriptChanges { get; init; }
    public int EntryCount { get; init; }
    public List<string> FontNames { get; init; } = new();
    public string Error { get; init; } = "";
}

/// <summary>
/// Pure managed read-only layered virtual filesystem for Mods supporting loose directories
/// and direct zero-extraction .zip mounts with priority layering, wrapper/Data prefix
/// normalization, cross-extension texture/audio resolution, and Zip-Slip/size guardrails.
/// </summary>
public sealed class ModVfs : IDisposable
{
    public const long MaxEntryReadBytes = 64L * 1024L * 1024L;
    public const int MaxZipEntriesPerArchive = 100_000;

    public static readonly string[] TextureExtensions = { ".png", ".jpg", ".jpeg", ".bmp", ".webp" };
    public static readonly string[] AudioExtensions = { ".ogg", ".mp3", ".wav" };
    public static readonly string[] FontExtensions = { ".ttf", ".otf" };
    public static readonly string[] ScriptExtensions = { ".dat", ".mps", ".wolf" };

    private static readonly HashSet<string> TextureExtSet = new(TextureExtensions, StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> AudioExtSet = new(AudioExtensions, StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> FontExtSet = new(FontExtensions, StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> ScriptExtSet = new(ScriptExtensions, StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> KnownAssetTopDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        "systemgraphic",
        "hword",
        "systemfile",
        "picture",
        "dlc_data",
        "cg",
        "hscene",
        "cutin",
        "1.4.0",
        "kagura",
        "charachip",
        "ficon",
        "battleeffect",
        "enemygraphic",
        "mapchip",
        "bgm",
        "bgs",
        "se",
        "sound",
        "movie",
        "hair",
        "basicdata",
        "mapdata",
        "japanese",
        "english",
        "chinese",
        "korean",
        "thai",
        "spanish",
        "french",
        "russian",
        "german",
        "succubus",
    };

    private static readonly HashSet<string> IgnorableFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".ds_store",
        "thumbs.db",
        "desktop.ini",
    };

    private static readonly HashSet<string> SaveExactFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "system.json",
        "system.sav",
        "save_system.json",
        "save_manifest.json",
        "hbox_localstorage.json",
        "global.rpgsave",
        "common.rpgsave",
        "config.rpgsave",
    };

    private sealed class MountedSource : IDisposable
    {
        public string ModId { get; init; } = "";
        public int Rank { get; init; }
        public bool IsZip { get; init; }
        public string RootPath { get; init; } = "";
        public ZipArchive? Archive { get; init; }
        public object ReadLock { get; } = new();
        public bool HasScripts { get; set; }
        public int FileCount { get; set; }

        public void Dispose()
        {
            lock (ReadLock)
            {
                Archive?.Dispose();
            }
        }
    }

    private sealed class FileRecord
    {
        public MountedSource Source { get; init; } = null!;
        public string LogicalPath { get; init; } = "";
        public string RawLocator { get; init; } = "";
        public string Extension { get; init; } = "";
        public long SizeBytes { get; init; }
    }

    private readonly object _gate = new();
    private readonly List<MountedSource> _mounts = new();
    private readonly List<ModMountSummary> _summaries = new();
    private readonly List<string> _mountErrors = new();
    private readonly Dictionary<string, FileRecord> _files = new(StringComparer.Ordinal);
    private readonly HashSet<string> _dirs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, FileRecord> _bestTexByStem = new(StringComparer.Ordinal);
    private readonly Dictionary<string, FileRecord> _bestAudioByStem = new(StringComparer.Ordinal);
    private FileRecord? _primaryFont;
    private bool _disposed;

    public int MountedModCount
    {
        get { lock (_gate) return _mounts.Count; }
    }

    public int FileCount
    {
        get { lock (_gate) return _files.Count; }
    }

    public int DirectoryCount
    {
        get { lock (_gate) return _dirs.Count; }
    }

    public IReadOnlyList<string> MountErrors
    {
        get { lock (_gate) return _mountErrors.ToArray(); }
    }

    public IReadOnlyList<ModMountSummary> Summaries
    {
        get { lock (_gate) return _summaries.ToArray(); }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            ClearUnsafe();
            _disposed = true;
        }
    }

    public void Close()
    {
        lock (_gate)
        {
            ClearUnsafe();
        }
    }

    public void Mount(string modsDir, ModConfigFileDto config, bool skipAll = false)
    {
        lock (_gate)
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(ModVfs));
            ClearUnsafe();
            if (string.IsNullOrWhiteSpace(modsDir) || config?.Mods == null || config.Mods.Count == 0)
                return;

            string fullModsDir = Path.GetFullPath(modsDir);
            var ordered = new List<ModEntryDto>(config.Mods);
            ordered.Sort((a, b) =>
            {
                int cmp = b.Order.CompareTo(a.Order);
                return cmp != 0 ? cmp : string.Compare(a.SourcePath, b.SourcePath, StringComparison.OrdinalIgnoreCase);
            });

            int rank = 0;
            foreach (ModEntryDto entry in ordered)
            {
                if (!ModConfigStore.IsSafeRelativeSourcePath(entry.SourcePath))
                    continue;

                string fullSource = Path.GetFullPath(Path.Combine(fullModsDir, entry.SourcePath));
                if (!IsPathInsideRoot(fullSource, fullModsDir))
                    continue;

                bool isDir = Directory.Exists(fullSource);
                bool isZip = !isDir && File.Exists(fullSource) && entry.SourcePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);
                string kind = isZip ? "zip" : "dir";

                if (!isDir && !isZip)
                {
                    _summaries.Add(new ModMountSummary
                    {
                        Id = entry.Id,
                        Name = entry.Name,
                        SourcePath = entry.SourcePath,
                        Kind = kind,
                        Enabled = entry.Enabled,
                        Order = entry.Order,
                        IgnoreScripts = entry.IgnoreScripts,
                        Mounted = false,
                        Error = "source missing",
                    });
                    continue;
                }

                if (skipAll || !entry.Enabled)
                {
                    bool hasScripts = false;
                    if (isZip)
                    {
                        ModZipInspectionResult inspect = InspectZipArchive(fullSource);
                        hasScripts = inspect.HasScriptChanges;
                    }
                    else
                    {
                        hasScripts = DirectoryContainsScripts(fullSource);
                    }
                    _summaries.Add(new ModMountSummary
                    {
                        Id = entry.Id,
                        Name = entry.Name,
                        SourcePath = entry.SourcePath,
                        Kind = kind,
                        Enabled = entry.Enabled,
                        Order = entry.Order,
                        IgnoreScripts = entry.IgnoreScripts,
                        Mounted = false,
                        HasScripts = hasScripts,
                    });
                    continue;
                }

                if (TryMountSource(entry, fullSource, isZip, rank, out MountedSource? mount, out string err) && mount != null)
                {
                    _mounts.Add(mount);
                    _summaries.Add(new ModMountSummary
                    {
                        Id = entry.Id,
                        Name = entry.Name,
                        SourcePath = entry.SourcePath,
                        Kind = kind,
                        Enabled = entry.Enabled,
                        Order = entry.Order,
                        IgnoreScripts = entry.IgnoreScripts,
                        Mounted = true,
                        FileCount = mount.FileCount,
                        HasScripts = mount.HasScripts,
                    });
                    rank++;
                }
                else
                {
                    string message = $"{entry.SourcePath}: {err}";
                    _mountErrors.Add(message);
                    _summaries.Add(new ModMountSummary
                    {
                        Id = entry.Id,
                        Name = entry.Name,
                        SourcePath = entry.SourcePath,
                        Kind = kind,
                        Enabled = entry.Enabled,
                        Order = entry.Order,
                        IgnoreScripts = entry.IgnoreScripts,
                        Mounted = false,
                        Error = err,
                    });
                }
            }
        }
    }

    public static string NormalizeLogicalPath(string? rawPath, bool isDirectory = false)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
            return "";
        string s = rawPath.Replace('\\', '/').Trim();
        if (s.Contains('\0') || s.Contains(':'))
            return "";
        while (s.StartsWith("./", StringComparison.Ordinal))
            s = s[2..];
        s = s.TrimStart('/');
        if (isDirectory)
            s = s.TrimEnd('/');
        if (s.Length == 0)
            return "";

        string[] parts = s.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
            return "";
        for (int i = 0; i < parts.Length; i++)
        {
            if (parts[i] == "." || parts[i] == "..")
                return "";
        }

        string lower = string.Join('/', parts).ToLowerInvariant();
        if (lower == "data")
            return isDirectory ? "" : "";
        if (lower.StartsWith("data/", StringComparison.Ordinal))
            lower = lower[5..];
        return lower;
    }

    public static bool IsSafeArchiveEntryPath(string? entryPath, out string normalizedSlashPath)
    {
        normalizedSlashPath = "";
        if (string.IsNullOrEmpty(entryPath))
            return false;
        if (entryPath.Contains('\0') || entryPath.Contains(':'))
            return false;
        string s = entryPath.Replace('\\', '/');
        if (s.StartsWith('/'))
            return false;
        string[] rawSegments = s.Split('/');
        var kept = new List<string>(rawSegments.Length);
        for (int i = 0; i < rawSegments.Length; i++)
        {
            string seg = rawSegments[i];
            if (seg.Length == 0)
            {
                // Trailing slash indicates a directory entry, allowed only as the last token.
                if (i == rawSegments.Length - 1)
                    break;
                return false;
            }
            if (seg == "." || seg == "..")
                return false;
            kept.Add(seg);
        }
        if (kept.Count == 0)
            return false;
        normalizedSlashPath = string.Join('/', kept);
        return true;
    }

    public bool HasFile(string rawPath)
    {
        string key = NormalizeLogicalPath(rawPath, isDirectory: false);
        if (key.Length == 0)
            return false;
        lock (_gate)
        {
            return _files.ContainsKey(key);
        }
    }

    public bool HasDir(string rawDirPath)
    {
        string key = NormalizeLogicalPath(rawDirPath, isDirectory: true);
        if (key.Length == 0)
            return false;
        lock (_gate)
        {
            return _dirs.Contains(key);
        }
    }

    public bool FileOrDirExists(string rawPath)
    {
        string key = NormalizeLogicalPath(rawPath, isDirectory: true);
        if (key.Length == 0)
            return false;
        lock (_gate)
        {
            return _files.ContainsKey(key) || _dirs.Contains(key);
        }
    }

    public string ResolveTextureKey(string rawPath)
    {
        lock (_gate)
        {
            FileRecord? rec = ResolveTextureRecordUnsafe(rawPath);
            return rec?.LogicalPath ?? "";
        }
    }

    public string ResolveAudioKey(string rawPath)
    {
        lock (_gate)
        {
            FileRecord? rec = ResolveAudioRecordUnsafe(rawPath);
            return rec?.LogicalPath ?? "";
        }
    }

    public long GetEntrySize(string rawPath)
    {
        string key = NormalizeLogicalPath(rawPath, isDirectory: false);
        if (key.Length == 0)
            return 0;
        lock (_gate)
        {
            return _files.TryGetValue(key, out FileRecord? rec) ? rec.SizeBytes : 0;
        }
    }

    public long GetAudioEntrySize(string rawPath)
    {
        lock (_gate)
        {
            FileRecord? rec = ResolveAudioRecordUnsafe(rawPath);
            return rec?.SizeBytes ?? 0;
        }
    }

    public byte[]? ReadBytes(string rawPath)
    {
        string key = NormalizeLogicalPath(rawPath, isDirectory: false);
        if (key.Length == 0)
            return null;
        FileRecord? rec;
        lock (_gate)
        {
            if (!_files.TryGetValue(key, out rec))
                return null;
        }
        return ReadRecordBytes(rec);
    }

    public bool TryReadTextureBytes(string rawPath, Func<int, byte[]> rentBuffer, Action<byte[]> returnBuffer, out byte[]? buffer, out int length, out string resolvedExt, out string resolvedKey)
    {
        buffer = null;
        length = 0;
        resolvedExt = "";
        resolvedKey = "";
        FileRecord? rec;
        lock (_gate)
        {
            rec = ResolveTextureRecordUnsafe(rawPath);
        }
        if (rec == null)
            return false;
        resolvedExt = rec.Extension;
        resolvedKey = rec.LogicalPath;
        return TryReadRecordIntoBuffer(rec, rentBuffer, returnBuffer, out buffer, out length);
    }

    public bool TryReadAudioBytes(string rawPath, Func<int, byte[]> rentBuffer, Action<byte[]> returnBuffer, out byte[]? buffer, out int length, out string resolvedExt, out string resolvedKey)
    {
        buffer = null;
        length = 0;
        resolvedExt = "";
        resolvedKey = "";
        FileRecord? rec;
        lock (_gate)
        {
            rec = ResolveAudioRecordUnsafe(rawPath);
        }
        if (rec == null)
            return false;
        resolvedExt = rec.Extension;
        resolvedKey = rec.LogicalPath;
        return TryReadRecordIntoBuffer(rec, rentBuffer, returnBuffer, out buffer, out length);
    }

    public ModFontMatch? FindPrimaryFont()
    {
        FileRecord? fontRec;
        lock (_gate)
        {
            fontRec = _primaryFont;
        }
        if (fontRec == null)
            return null;
        byte[]? bytes = ReadRecordBytes(fontRec);
        if (bytes == null || bytes.Length == 0)
            return null;
        string fileName = fontRec.LogicalPath.Contains('/')
            ? fontRec.LogicalPath[(fontRec.LogicalPath.LastIndexOf('/') + 1)..]
            : fontRec.LogicalPath;
        return new ModFontMatch
        {
            ModId = fontRec.Source.ModId,
            LogicalPath = fontRec.LogicalPath,
            FileName = fileName,
            Bytes = bytes,
        };
    }

    public static ModZipInspectionResult InspectZipArchive(string zipPath)
    {
        if (string.IsNullOrWhiteSpace(zipPath) || !File.Exists(zipPath))
        {
            return new ModZipInspectionResult { Ok = false, Error = "ZIP 文件不存在" };
        }

        try
        {
            using var fs = new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var archive = new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: false);
            if (archive.Entries.Count > MaxZipEntriesPerArchive)
            {
                return new ModZipInspectionResult
                {
                    Ok = false,
                    Error = $"ZIP 条目数量超过上限 ({MaxZipEntriesPerArchive})",
                };
            }

            var rawFilePaths = new List<string>();
            foreach (ZipArchiveEntry entry in archive.Entries)
            {
                string fullName = entry.FullName;
                if (string.IsNullOrEmpty(fullName))
                    continue;
                if (!IsSafeArchiveEntryPath(fullName, out string safePath))
                {
                    return new ModZipInspectionResult
                    {
                        Ok = false,
                        Error = $"检测到不安全的 ZIP 路径条目: {fullName}",
                    };
                }
                if (fullName.EndsWith('/') || fullName.EndsWith('\\'))
                    continue;
                if (IsIgnorableEntry(safePath))
                    continue;
                rawFilePaths.Add(safePath);
            }

            if (rawFilePaths.Count == 0)
            {
                return new ModZipInspectionResult { Ok = false, Error = "ZIP 归档为空" };
            }

            List<string> strippedPaths = StripCommonWrapperDirs(rawFilePaths);
            bool hasSave = false;
            bool hasMod = false;
            bool hasScripts = false;
            var fonts = new List<string>();

            foreach (string rel in strippedPaths)
            {
                string logical = StripLeadingDataPrefix(rel.ToLowerInvariant());
                if (logical.Length == 0)
                    continue;

                string fileName = logical.Contains('/')
                    ? logical[(logical.LastIndexOf('/') + 1)..]
                    : logical;
                string ext = GetLowerExtension(fileName);

                if (IsSaveFileName(fileName, ext))
                    hasSave = true;

                if (ScriptExtSet.Contains(ext))
                {
                    hasScripts = true;
                    hasMod = true;
                }

                if (FontExtSet.Contains(ext))
                {
                    hasMod = true;
                    if (fonts.Count < 8)
                        fonts.Add(fileName);
                }

                if (fileName == "story.ini" || fileName == "commonevent.dat" || fileName == "database.dat"
                    || fileName == "game.dat" || fileName == "basicdata.wolf" || fileName == "mapdata.wolf")
                {
                    hasMod = true;
                }

                int slash = logical.IndexOf('/');
                if (slash > 0)
                {
                    string top = logical[..slash];
                    if (KnownAssetTopDirs.Contains(top))
                        hasMod = true;
                }
            }

            return new ModZipInspectionResult
            {
                Ok = true,
                IsModZip = hasMod && !hasSave,
                HasSaveSignature = hasSave,
                HasModSignature = hasMod,
                HasScriptChanges = hasScripts,
                EntryCount = rawFilePaths.Count,
                FontNames = fonts,
                Error = "",
            };
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return new ModZipInspectionResult { Ok = false, Error = $"无法解析 ZIP 归档: {ex.Message}" };
        }
    }

    private void ClearUnsafe()
    {
        foreach (MountedSource mount in _mounts)
            mount.Dispose();
        _mounts.Clear();
        _summaries.Clear();
        _mountErrors.Clear();
        _files.Clear();
        _dirs.Clear();
        _bestTexByStem.Clear();
        _bestAudioByStem.Clear();
        _primaryFont = null;
    }

    private bool TryMountSource(ModEntryDto entry, string fullSource, bool isZip, int rank, out MountedSource? mount, out string error)
    {
        mount = null;
        error = "";
        ZipArchive? archive = null;
        var rawItems = new List<(string SafeRel, string RawLocator, long SizeBytes)>();

        try
        {
            if (isZip)
            {
                var fs = new FileStream(fullSource, FileMode.Open, FileAccess.Read, FileShare.Read);
                try
                {
                    archive = new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: false);
                }
                catch
                {
                    fs.Dispose();
                    throw;
                }

                if (archive.Entries.Count > MaxZipEntriesPerArchive)
                {
                    archive.Dispose();
                    error = $"ZIP 条目数超出上限 ({MaxZipEntriesPerArchive})";
                    return false;
                }

                foreach (ZipArchiveEntry ze in archive.Entries)
                {
                    string fullName = ze.FullName;
                    if (string.IsNullOrEmpty(fullName))
                        continue;
                    if (!IsSafeArchiveEntryPath(fullName, out string safePath))
                    {
                        archive.Dispose();
                        error = $"ZIP 包含非法路径条目: {fullName}";
                        return false;
                    }
                    if (fullName.EndsWith('/') || fullName.EndsWith('\\'))
                        continue;
                    if (IsIgnorableEntry(safePath))
                        continue;
                    rawItems.Add((safePath, fullName, ze.Length));
                }
            }
            else
            {
                foreach (string filePath in Directory.EnumerateFiles(fullSource, "*", SearchOption.AllDirectories))
                {
                    string rel = Path.GetRelativePath(fullSource, filePath);
                    if (!IsSafeArchiveEntryPath(rel, out string safePath))
                        continue;
                    if (IsIgnorableEntry(safePath))
                        continue;
                    long size = 0;
                    try { size = new FileInfo(filePath).Length; } catch { }
                    rawItems.Add((safePath, filePath, size));
                }
                rawItems.Sort((a, b) => string.Compare(a.SafeRel, b.SafeRel, StringComparison.OrdinalIgnoreCase));
            }

            var source = new MountedSource
            {
                ModId = entry.Id,
                Rank = rank,
                IsZip = isZip,
                RootPath = fullSource,
                Archive = archive,
            };

            var relOnly = new List<string>(rawItems.Count);
            foreach (var item in rawItems)
                relOnly.Add(item.SafeRel);
            List<string> stripped = StripCommonWrapperDirs(relOnly);

            FileRecord? modBestFont = null;
            int modBestFontDepth = int.MaxValue;

            for (int i = 0; i < rawItems.Count; i++)
            {
                string logical = StripLeadingDataPrefix(stripped[i].ToLowerInvariant());
                if (logical.Length == 0)
                    continue;

                string ext = GetLowerExtension(logical);
                if (ScriptExtSet.Contains(ext))
                    source.HasScripts = true;

                var record = new FileRecord
                {
                    Source = source,
                    LogicalPath = logical,
                    RawLocator = rawItems[i].RawLocator,
                    Extension = ext,
                    SizeBytes = rawItems[i].SizeBytes,
                };

                source.FileCount++;
                RecordParentDirsUnsafe(logical);
                _files.TryAdd(logical, record);

                if (TextureExtSet.Contains(ext))
                {
                    string stem = StripExtension(logical);
                    _bestTexByStem.TryAdd(stem, record);
                }
                else if (AudioExtSet.Contains(ext))
                {
                    string stem = StripExtension(logical);
                    _bestAudioByStem.TryAdd(stem, record);
                }
                else if (FontExtSet.Contains(ext))
                {
                    int depth = CountSlashes(logical);
                    if (modBestFont == null || depth < modBestFontDepth
                        || (depth == modBestFontDepth && string.CompareOrdinal(logical, modBestFont.LogicalPath) < 0))
                    {
                        modBestFont = record;
                        modBestFontDepth = depth;
                    }
                }
            }

            if (_primaryFont == null && modBestFont != null)
            {
                _primaryFont = modBestFont;
            }

            mount = source;
            return true;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            archive?.Dispose();
            error = ex.Message;
            return false;
        }
    }

    private void RecordParentDirsUnsafe(string logicalPath)
    {
        int idx = logicalPath.IndexOf('/');
        while (idx > 0)
        {
            _dirs.Add(logicalPath[..idx]);
            idx = logicalPath.IndexOf('/', idx + 1);
        }
    }

    private FileRecord? ResolveTextureRecordUnsafe(string rawPath)
    {
        string key = NormalizeLogicalPath(rawPath, isDirectory: false);
        if (key.Length == 0)
            return null;

        FileRecord? found = MatchTextureKeyUnsafe(key);
        if (found != null)
            return found;

        if (key.StartsWith("picture/word_effect", StringComparison.Ordinal))
        {
            int slash = key.LastIndexOf('/');
            string leaf = slash >= 0 ? key[(slash + 1)..] : key;
            found = MatchTextureKeyUnsafe("hword/" + leaf);
            if (found != null)
                return found;
        }

        return null;
    }

    private FileRecord? MatchTextureKeyUnsafe(string key)
    {
        FileRecord? exact = null;
        if (_files.TryGetValue(key, out FileRecord? cand) && TextureExtSet.Contains(cand.Extension))
            exact = cand;

        string stem = TextureExtSet.Contains(GetLowerExtension(key)) ? StripExtension(key) : key;
        _bestTexByStem.TryGetValue(stem, out FileRecord? stemBest);

        if (exact != null && stemBest != null)
            return exact.Source.Rank <= stemBest.Source.Rank ? exact : stemBest;
        return exact ?? stemBest;
    }

    private FileRecord? ResolveAudioRecordUnsafe(string rawPath)
    {
        string key = NormalizeLogicalPath(rawPath, isDirectory: false);
        if (key.Length == 0)
            return null;

        FileRecord? exact = null;
        if (_files.TryGetValue(key, out FileRecord? cand) && AudioExtSet.Contains(cand.Extension))
            exact = cand;

        string stem = AudioExtSet.Contains(GetLowerExtension(key)) ? StripExtension(key) : key;
        _bestAudioByStem.TryGetValue(stem, out FileRecord? stemBest);

        if (exact != null && stemBest != null)
            return exact.Source.Rank <= stemBest.Source.Rank ? exact : stemBest;
        return exact ?? stemBest;
    }

    private static byte[]? ReadRecordBytes(FileRecord record)
    {
        if (record.SizeBytes < 0 || record.SizeBytes > MaxEntryReadBytes)
            return null;

        try
        {
            if (!record.Source.IsZip)
            {
                using var fs = new FileStream(record.RawLocator, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (fs.Length > MaxEntryReadBytes)
                    return null;
                byte[] buf = new byte[(int)fs.Length];
                fs.ReadExactly(buf);
                return buf;
            }

            lock (record.Source.ReadLock)
            {
                ZipArchive? archive = record.Source.Archive;
                if (archive == null)
                    return null;
                ZipArchiveEntry? entry = archive.GetEntry(record.RawLocator);
                if (entry == null || entry.Length > MaxEntryReadBytes)
                    return null;

                using Stream stream = entry.Open();
                return ReadBoundedBytes(stream, (int)Math.Min(entry.Length, MaxEntryReadBytes));
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ObjectDisposedException)
        {
            return null;
        }
    }

    private static bool TryReadRecordIntoBuffer(
        FileRecord record,
        Func<int, byte[]> rentBuffer,
        Action<byte[]> returnBuffer,
        out byte[]? buffer,
        out int length)
    {
        buffer = null;
        length = 0;
        if (record.SizeBytes < 0 || record.SizeBytes > MaxEntryReadBytes)
            return false;

        byte[]? rented = null;
        try
        {
            if (!record.Source.IsZip)
            {
                using var fs = new FileStream(record.RawLocator, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (fs.Length <= 0 || fs.Length > MaxEntryReadBytes)
                    return false;
                int size = (int)fs.Length;
                rented = rentBuffer(size);
                fs.ReadExactly(rented.AsSpan(0, size));
                buffer = rented;
                length = size;
                rented = null;
                return true;
            }

            lock (record.Source.ReadLock)
            {
                ZipArchive? archive = record.Source.Archive;
                if (archive == null)
                    return false;
                ZipArchiveEntry? entry = archive.GetEntry(record.RawLocator);
                if (entry == null || entry.Length <= 0 || entry.Length > MaxEntryReadBytes)
                    return false;

                int declared = (int)entry.Length;
                rented = rentBuffer(declared);
                using Stream stream = entry.Open();
                int total = 0;
                while (total < declared)
                {
                    int n = stream.Read(rented, total, declared - total);
                    if (n <= 0)
                        break;
                    total += n;
                }
                // Guard against entries whose decompressed stream exceeds the declared Central Directory size.
                Span<byte> probe = stackalloc byte[1];
                int extra = stream.Read(probe);
                if (extra > 0)
                {
                    if (total + 1 > MaxEntryReadBytes)
                        return false;
                    using var ms = new MemoryStream(total + 4096);
                    ms.Write(rented, 0, total);
                    ms.WriteByte(probe[0]);
                    byte[] chunk = new byte[8192];
                    int n;
                    while ((n = stream.Read(chunk, 0, chunk.Length)) > 0)
                    {
                        if (ms.Length + n > MaxEntryReadBytes)
                            return false;
                        ms.Write(chunk, 0, n);
                    }
                    returnBuffer(rented);
                    rented = null;
                    int finalLen = (int)ms.Length;
                    rented = rentBuffer(finalLen);
                    ms.GetBuffer().AsSpan(0, finalLen).CopyTo(rented);
                    buffer = rented;
                    length = finalLen;
                    rented = null;
                    return true;
                }

                if (total <= 0)
                    return false;
                buffer = rented;
                length = total;
                rented = null;
                return true;
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ObjectDisposedException)
        {
            return false;
        }
        finally
        {
            if (rented != null)
                returnBuffer(rented);
        }
    }

    private static byte[]? ReadBoundedBytes(Stream stream, int initialCapacity)
    {
        using var ms = new MemoryStream(Math.Max(0, initialCapacity));
        byte[] chunk = new byte[16384];
        long total = 0;
        int n;
        while ((n = stream.Read(chunk, 0, chunk.Length)) > 0)
        {
            total += n;
            if (total > MaxEntryReadBytes)
                return null;
            ms.Write(chunk, 0, n);
        }
        return ms.ToArray();
    }

    private static List<string> StripCommonWrapperDirs(List<string> paths)
    {
        var current = new List<string>(paths);
        for (int pass = 0; pass < 3 && current.Count > 0; pass++)
        {
            string? commonTop = null;
            bool allUnderCommonTop = true;
            foreach (string p in current)
            {
                int slash = p.IndexOf('/');
                if (slash <= 0)
                {
                    allUnderCommonTop = false;
                    break;
                }
                string top = p[..slash];
                if (commonTop == null)
                    commonTop = top;
                else if (!string.Equals(commonTop, top, StringComparison.OrdinalIgnoreCase))
                {
                    allUnderCommonTop = false;
                    break;
                }
            }

            if (!allUnderCommonTop || string.IsNullOrEmpty(commonTop))
                break;
            if (string.Equals(commonTop, "data", StringComparison.OrdinalIgnoreCase)
                || KnownAssetTopDirs.Contains(commonTop))
            {
                break;
            }

            int prefixLen = commonTop.Length + 1;
            for (int i = 0; i < current.Count; i++)
            {
                current[i] = current[i][prefixLen..];
            }
        }
        return current;
    }

    private static string StripLeadingDataPrefix(string lowerPath)
    {
        if (lowerPath == "data")
            return "";
        return lowerPath.StartsWith("data/", StringComparison.Ordinal) ? lowerPath[5..] : lowerPath;
    }

    private static bool IsIgnorableEntry(string safePath)
    {
        string[] parts = safePath.Split('/');
        if (parts.Length == 0)
            return true;
        if (string.Equals(parts[0], "__MACOSX", StringComparison.OrdinalIgnoreCase))
            return true;
        string leaf = parts[^1];
        if (leaf.StartsWith("._", StringComparison.Ordinal))
            return true;
        return IgnorableFileNames.Contains(leaf);
    }

    private static bool IsSaveFileName(string lowerFileName, string lowerExt)
    {
        if (lowerExt == ".sav" || lowerExt == ".rpgsave")
            return true;
        if (SaveExactFileNames.Contains(lowerFileName))
            return true;
        if (lowerExt == ".json" && (lowerFileName.StartsWith("save_", StringComparison.Ordinal)
            || lowerFileName.StartsWith("slot_", StringComparison.Ordinal)))
        {
            return true;
        }
        return false;
    }

    private static bool DirectoryContainsScripts(string dirPath)
    {
        try
        {
            foreach (string file in Directory.EnumerateFiles(dirPath, "*", SearchOption.AllDirectories))
            {
                string ext = Path.GetExtension(file);
                if (ScriptExtSet.Contains(ext))
                    return true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
        return false;
    }

    private static bool IsPathInsideRoot(string fullTarget, string fullRoot)
    {
        string rootWithSep = fullRoot.EndsWith(Path.DirectorySeparatorChar)
            ? fullRoot
            : fullRoot + Path.DirectorySeparatorChar;
        StringComparison cmp = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        return fullTarget.StartsWith(rootWithSep, cmp);
    }

    private static string GetLowerExtension(string path)
    {
        int slash = path.LastIndexOf('/');
        int dot = path.LastIndexOf('.');
        if (dot <= slash || dot < 0)
            return "";
        return path[dot..].ToLowerInvariant();
    }

    private static string StripExtension(string path)
    {
        int slash = path.LastIndexOf('/');
        int dot = path.LastIndexOf('.');
        if (dot <= slash || dot < 0)
            return path;
        return path[..dot];
    }

    private static int CountSlashes(string path)
    {
        int count = 0;
        for (int i = 0; i < path.Length; i++)
        {
            if (path[i] == '/')
                count++;
        }
        return count;
    }
}
