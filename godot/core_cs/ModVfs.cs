using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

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
    public int WinningFiles { get; init; }
    public int OverriddenCount { get; init; }
    public bool HasScripts { get; init; }
    public bool EffectiveScripts { get; init; }
    public bool IsLikelyLanguagePack { get; init; }
    public List<string> NestedPatchDirs { get; init; } = new();
    public string Error { get; init; } = "";
}

public sealed class ModDiagnostics
{
    public string ModId { get; init; } = "";
    public bool Mounted { get; init; }
    public int TotalFiles { get; init; }
    public int WinningFiles { get; init; }
    public int OverriddenCount { get; init; }
    public List<string> OverriddenBy { get; init; } = new();
    public List<string> SampleConflicts { get; init; } = new();
}

public sealed class ModFontMatch
{
    public string ModId { get; init; } = "";
    public string ModName { get; init; } = "";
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
    public bool IsLikelyLanguagePack { get; init; }
    public int EntryCount { get; init; }
    public List<string> FontNames { get; init; } = new();
    public List<string> NestedPatchDirs { get; init; } = new();
    public string Error { get; init; } = "";
}

/// <summary>
/// Pure managed read-only layered virtual filesystem for Mods supporting loose directories,
/// zero-extraction .zip mounts, and nested DXArchive (.wolf) mounts with priority layering,
/// wrapper/Data prefix normalization, ignore_scripts filtering, script profile hashing,
/// text decoding, cross-extension texture/audio resolution, and Zip-Slip/size guardrails.
/// </summary>
public sealed class ModVfs : IDisposable
{
    public const long MaxEntryReadBytes = 64L * 1024L * 1024L;
    public const int MaxInitialStreamBufferBytes = 64 * 1024;
    public const long MaxEmbeddedWolfBytes = 128L * 1024L * 1024L;
    public const long MaxTotalEmbeddedWolfBytes = 256L * 1024L * 1024L;
    public const long MaxNestedPatchTotalBytes = 256L * 1024L * 1024L;
    public const int MaxZipEntriesPerArchive = 100_000;
    public const int MaxDiagnosticSampleConflicts = 10;
    public const string BasicDataDirName = "basicdata";
    public const string MapDataDirName = "mapdata";
    private const string BasicDataDirPrefix = BasicDataDirName + "/";
    private const string MapDataDirPrefix = MapDataDirName + "/";

    public static readonly string[] TextureExtensions = { ".png", ".jpg", ".jpeg", ".bmp", ".webp" };
    public static readonly string[] AudioExtensions = { ".ogg", ".mp3", ".wav" };
    public static readonly string[] FontExtensions = { ".ttf", ".otf" };
    public static readonly string[] ScriptExtensions = { ".dat", ".mps", ".wolf" };

    private static readonly HashSet<string> TextureExtSet = new(TextureExtensions, StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> AudioExtSet = new(AudioExtensions, StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> FontExtSet = new(FontExtensions, StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> ScriptExtSet = new(ScriptExtensions, StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> ScriptDatFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "commonevent.dat",
        "database.dat",
        "cdatabase.dat",
        "sysdatabase.dat",
        "tilesetdata.dat",
        "database.project",
        "cdatabase.project",
        "sysdatabase.project",
    };

    private static readonly HashSet<string> LanguageTopDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        "chinese",
        "korean",
        "thai",
        "spanish",
        "french",
        "russian",
        "german",
        "vietnamese",
        "portuguese",
        "italian",
        "indonesian",
    };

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

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly Encoding Cp932Strict = InitStrictCodePage(932);
    private static readonly Encoding GbkStrict = InitStrictCodePage(936);
    private static readonly Encoding EucKrStrict = InitStrictCodePage(949);
    private static readonly Encoding Cp932Lossy = InitLossyCodePage(932);

    private sealed class MountedSource : IDisposable
    {
        public string ModId { get; init; } = "";
        public string ModName { get; init; } = "";
        public int Rank { get; init; }
        public bool IsZip { get; init; }
        public bool IgnoreScripts { get; init; }
        public string RootPath { get; init; } = "";
        public ZipArchive? Archive { get; init; }
        public List<WolfArchiveReader> WolfArchives { get; } = new();
        public List<string> TempFiles { get; } = new();
        public object ReadLock { get; } = new();
        public bool HasScripts { get; set; }
        public bool EffectiveScripts { get; set; }
        public bool IsLikelyLanguagePack { get; set; }
        public List<string> NestedPatchDirs { get; } = new();
        public int FileCount { get; set; }
        public int UniqueLogicalKeyCount { get; set; }
        public int WinningFiles { get; set; }
        public int OverriddenCount { get; set; }
        public Dictionary<string, (int Rank, string Name)> OverriddenByMap { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<string> SampleConflicts { get; } = new();

        public void Dispose()
        {
            lock (ReadLock)
            {
                foreach (WolfArchiveReader wolf in WolfArchives)
                    wolf.Dispose();
                WolfArchives.Clear();
                Archive?.Dispose();
                foreach (string tempPath in TempFiles)
                    TryDeleteTempFile(tempPath);
                TempFiles.Clear();
            }
        }
    }

    private sealed class FileRecord
    {
        public MountedSource Source { get; init; } = null!;
        public string LogicalPath { get; init; } = "";
        public string RawLocator { get; init; } = "";
        public string CacheScope { get; init; } = "";
        public ZipArchiveEntry? ZipEntry { get; init; }
        public WolfArchiveReader? WolfArchive { get; init; }
        public WolfArchiveEntry? WolfEntry { get; init; }
        public string Extension { get; init; } = "";
        public long SizeBytes { get; init; }
        public long LastWriteUtcTicks { get; init; }
    }

    private readonly record struct ScriptHashCacheKey(
        string SourceRoot,
        bool IsZip,
        string CacheScope,
        string Locator,
        long SizeBytes,
        long LastWriteUtcTicks);

    private const int MaxScriptHashCacheEntries = 512;

    private static readonly string[] KnownZipDirPrefixes =
    {
        "data/",
        "picture/",
        "chara/",
        "mapdata/",
        "basicdata/",
        "cg/",
        "cutin/",
        "hword/",
        "systemgraphic/",
        "systemfile/",
        "mapchip/",
        "bgm/",
        "bgs/",
        "se/",
    };

    private readonly object _gate = new();
    private readonly object _scriptHashCacheGate = new();
    private readonly Dictionary<ScriptHashCacheKey, byte[]> _scriptHashCache = new();
    private readonly List<MountedSource> _mounts = new();
    private readonly List<ModMountSummary> _summaries = new();
    private readonly List<string> _mountErrors = new();
    private readonly Dictionary<string, FileRecord> _files = new(StringComparer.Ordinal);
    private readonly HashSet<string> _dirs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, FileRecord> _bestTexByStem = new(StringComparer.Ordinal);
    private readonly Dictionary<string, FileRecord> _bestTexByBareStem = new(StringComparer.Ordinal);
    private readonly HashSet<string> _ambiguousTexBareStems = new(StringComparer.Ordinal);
    private readonly Dictionary<string, FileRecord> _bestAudioByStem = new(StringComparer.Ordinal);
    private readonly List<FileRecord> _fontRecords = new();
    private FileRecord? _primaryFont;
    private string _scriptProfileHash = "";
    private string _legacyScriptProfileHash = "";
    private long _embeddedWolfSpilledBytes;
    private long _mountGeneration;
    private long _scriptHashCacheHits;
    private long _scriptHashCacheMisses;
    private bool _disposed;

    internal long ScriptHashCacheHits => Interlocked.Read(ref _scriptHashCacheHits);
    internal long ScriptHashCacheMisses => Interlocked.Read(ref _scriptHashCacheMisses);
    internal int ScriptHashCacheCount
    {
        get { lock (_scriptHashCacheGate) return _scriptHashCache.Count; }
    }

    internal IReadOnlyList<string> GetNestedWolfTempPaths()
    {
        lock (_gate)
        {
            var paths = new List<string>();
            foreach (MountedSource m in _mounts)
            {
                lock (m.ReadLock)
                {
                    paths.AddRange(m.TempFiles);
                }
            }
            return paths;
        }
    }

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

    public bool HasActiveScriptOverrides
    {
        get { lock (_gate) return _scriptProfileHash.Length > 0; }
    }

    public string ScriptProfileHash
    {
        get { lock (_gate) return _scriptProfileHash; }
    }

    /// <summary>Legacy metadata-based profile hash (v1) retained only for one-time save migration discovery.</summary>
    public string LegacyScriptProfileHash
    {
        get { lock (_gate) return _legacyScriptProfileHash; }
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
        lock (_scriptHashCacheGate)
        {
            _scriptHashCache.Clear();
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
        List<FileRecord> activeScriptRecords;
        long gen;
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
                if (HasReparsePointInAncestorChain(fullModsDir, fullSource))
                {
                    _summaries.Add(new ModMountSummary
                    {
                        Id = entry.Id,
                        Name = entry.Name,
                        SourcePath = entry.SourcePath,
                        Kind = entry.SourcePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ? "zip" : "dir",
                        Enabled = entry.Enabled,
                        Order = entry.Order,
                        IgnoreScripts = entry.IgnoreScripts,
                        Mounted = false,
                        Error = "refusing mod path with reparse point ancestor",
                    });
                    continue;
                }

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
                    bool hasScripts;
                    bool likelyLang;
                    List<string> nestedPatchDirs;
                    if (isZip)
                    {
                        ModZipInspectionResult inspect = InspectZipArchive(fullSource);
                        hasScripts = inspect.HasScriptChanges;
                        likelyLang = inspect.IsLikelyLanguagePack;
                        nestedPatchDirs = inspect.NestedPatchDirs;
                    }
                    else
                    {
                        InspectDirectoryHeuristics(fullSource, out hasScripts, out likelyLang, out nestedPatchDirs);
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
                        EffectiveScripts = false,
                        IsLikelyLanguagePack = likelyLang,
                        NestedPatchDirs = nestedPatchDirs,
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
                        WinningFiles = mount.WinningFiles,
                        OverriddenCount = mount.OverriddenCount,
                        HasScripts = mount.HasScripts,
                        EffectiveScripts = mount.EffectiveScripts,
                        IsLikelyLanguagePack = mount.IsLikelyLanguagePack,
                        NestedPatchDirs = new List<string>(mount.NestedPatchDirs),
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

            activeScriptRecords = CollectActiveScriptRecordsUnsafe();
            _legacyScriptProfileHash = ComputeLegacyScriptProfileHashV1Unsafe(activeScriptRecords);
            _scriptProfileHash = "";
            gen = Volatile.Read(ref _mountGeneration);
        }

        if (activeScriptRecords.Count == 0)
            return;

        // Compute content SHA-256 outside _gate so concurrent asset reads are not stalled.
        string v2Hash = ComputeScriptProfileHashV2(activeScriptRecords, gen, out List<string>? hashErrors);
        lock (_gate)
        {
            if (!_disposed && Volatile.Read(ref _mountGeneration) == gen)
            {
                _scriptProfileHash = v2Hash;
                if (hashErrors != null && hashErrors.Count > 0)
                    _mountErrors.AddRange(hashErrors);
            }
        }
    }

    public static bool IsScriptOverridePath(string logicalPath)
    {
        if (string.IsNullOrEmpty(logicalPath))
            return false;
        string lower = StripLeadingDataPrefix(logicalPath.Replace('\\', '/').TrimStart('/').ToLowerInvariant());
        if (lower.Length == 0)
            return false;
        return IsMapScriptPath(lower) || IsBasicDataScriptFile(lower);
    }

    internal static (string Primary, string Fallback) GetBasicDataPathPair(string fileName)
    {
        string lower = fileName.Trim().ToLowerInvariant();
        return (BasicDataDirPrefix + lower, lower);
    }

    private static bool IsMapScriptPath(string normalizedLowerPath) =>
        normalizedLowerPath.StartsWith(MapDataDirPrefix, StringComparison.Ordinal)
        && normalizedLowerPath.EndsWith(".mps", StringComparison.Ordinal);

    private static bool IsBasicDataScriptFile(string normalizedLowerPath)
    {
        string rel = normalizedLowerPath.StartsWith(BasicDataDirPrefix, StringComparison.Ordinal)
            ? normalizedLowerPath[BasicDataDirPrefix.Length..]
            : normalizedLowerPath;
        if (rel.IndexOf('/') >= 0)
            return false;
        return ScriptDatFileNames.Contains(rel);
    }

    internal static bool IsScriptHeuristicPath(string normalizedLowerPath)
    {
        if (string.IsNullOrEmpty(normalizedLowerPath))
            return false;
        if (IsScriptOverridePath(normalizedLowerPath))
            return true;
        string ext = GetLowerExtension(normalizedLowerPath);
        if (!ScriptExtSet.Contains(ext))
            return false;
        if (ext == ".wolf")
            return true;
        if (ext == ".mps")
            return normalizedLowerPath.StartsWith(MapDataDirPrefix, StringComparison.Ordinal);
        return normalizedLowerPath.StartsWith(BasicDataDirPrefix, StringComparison.Ordinal)
            || normalizedLowerPath.IndexOf('/') < 0;
    }

    public static string NormalizeLogicalPath(string? rawPath, bool isDirectory = false)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
            return "";
        if (rawPath.Contains('\r') || rawPath.Contains('\n') || rawPath.Contains('\0'))
            return "";
        string s = rawPath.Replace('\\', '/').Trim();
        if (s.Contains(':'))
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
            return "";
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

    public ModDiagnostics GetModDiagnostics(string? modId)
    {
        string targetId = modId ?? "";
        if (targetId.Length == 0)
            return new ModDiagnostics { ModId = "", Mounted = false };
        lock (_gate)
        {
            MountedSource? match = null;
            foreach (MountedSource mount in _mounts)
            {
                if (string.Equals(mount.ModId, targetId, StringComparison.OrdinalIgnoreCase))
                {
                    match = mount;
                    break;
                }
            }
            if (match == null)
                return new ModDiagnostics { ModId = targetId, Mounted = false };

            var winners = new List<(int Rank, string Name)>(match.OverriddenByMap.Values);
            winners.Sort((a, b) => a.Rank.CompareTo(b.Rank));
            var overriddenBy = new List<string>(winners.Count);
            foreach (var item in winners)
                overriddenBy.Add(item.Name);

            return new ModDiagnostics
            {
                ModId = match.ModId,
                Mounted = true,
                TotalFiles = match.UniqueLogicalKeyCount,
                WinningFiles = match.WinningFiles,
                OverriddenCount = match.OverriddenCount,
                OverriddenBy = overriddenBy,
                SampleConflicts = new List<string>(match.SampleConflicts),
            };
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

    public List<string> ListLogicalPathsWithPrefix(string prefix)
    {
        string normPrefix = NormalizeLogicalPath(prefix, isDirectory: true);
        string slashPrefix = normPrefix.Length > 0 ? normPrefix + "/" : "";
        var result = new List<string>();
        lock (_gate)
        {
            foreach (string key in _files.Keys)
            {
                if (slashPrefix.Length == 0 || key.StartsWith(slashPrefix, StringComparison.Ordinal))
                    result.Add(key);
            }
        }
        result.Sort(StringComparer.Ordinal);
        return result;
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

    public string ResolveTextureSourceName(string rawPath)
    {
        lock (_gate)
        {
            FileRecord? rec = ResolveTextureRecordUnsafe(rawPath);
            if (rec == null) return "";
            return string.IsNullOrWhiteSpace(rec.Source.ModName) ? rec.Source.ModId : rec.Source.ModName;
        }
    }

    public string ResolveAudioSourceName(string rawPath)
    {
        lock (_gate)
        {
            FileRecord? rec = ResolveAudioRecordUnsafe(rawPath);
            if (rec == null) return "";
            return string.IsNullOrWhiteSpace(rec.Source.ModName) ? rec.Source.ModId : rec.Source.ModName;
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

    /// <summary>
    /// Reads an external text file (for WOLF op 122 mode=0x0500) with UTF-8 strict (BOM stripped)
    /// and CP932/GBK/EUC-KR fallback decoding, normalizing line endings to LF.
    /// Returns null for invalid paths (e.g. containing newlines) or missing entries.
    /// </summary>
    public string? ReadTextFile(string rawPath) => ReadTextFile(rawPath, MaxEntryReadBytes);

    public string? ReadTextFile(string rawPath, long maxBytes)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
            return null;
        if (maxBytes <= 0 || maxBytes > MaxEntryReadBytes)
            maxBytes = MaxEntryReadBytes;
        for (int i = 0; i < rawPath.Length; i++)
        {
            char c = rawPath[i];
            if (c == '\r' || c == '\n' || c == '\0' || c < 0x20)
                return null;
        }
        string key = NormalizeLogicalPath(rawPath, isDirectory: false);
        if (key.Length == 0)
            return null;
        FileRecord? rec;
        lock (_gate)
        {
            if (!_files.TryGetValue(key, out rec))
                return null;
        }
        if (rec.SizeBytes < 0 || rec.SizeBytes > maxBytes)
            return null;
        byte[]? bytes = ReadRecordBytes(rec, maxBytes);
        if (bytes == null)
            return null;
        return DecodeTextBytes(bytes);
    }

    public static string DecodeTextBytes(byte[] bytes)
    {
        if (bytes == null || bytes.Length == 0)
            return "";

        int offset = 0;
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            offset = 3;

        string decoded;
        try
        {
            decoded = StrictUtf8.GetString(bytes, offset, bytes.Length - offset);
        }
        catch (DecoderFallbackException)
        {
            decoded = DecodeNonUtf8Fallback(bytes, offset);
        }

        if (decoded.Contains('\r'))
            decoded = decoded.Replace("\r\n", "\n").Replace('\r', '\n');
        return decoded;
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

    public ModFontMatch? FindPrimaryFont(string? preferredFontName = null) =>
        FindPrimaryFont(preferredFontName, allowEmptyBytes: false);

    public ModFontMatch? FindPrimaryFont(string? preferredFontName, bool allowEmptyBytes)
    {
        FileRecord? fontRec = null;
        lock (_gate)
        {
            if (!string.IsNullOrWhiteSpace(preferredFontName) && _fontRecords.Count > 0)
            {
                fontRec = MatchPreferredFontUnsafe(preferredFontName);
            }
            fontRec ??= _primaryFont;
        }
        if (fontRec == null)
            return null;
        byte[]? bytes = ReadRecordBytes(fontRec);
        if ((bytes == null || bytes.Length == 0) && !allowEmptyBytes)
            return null;
        string fileName = fontRec.LogicalPath.Contains('/')
            ? fontRec.LogicalPath[(fontRec.LogicalPath.LastIndexOf('/') + 1)..]
            : fontRec.LogicalPath;
        return new ModFontMatch
        {
            ModId = fontRec.Source.ModId,
            ModName = string.IsNullOrWhiteSpace(fontRec.Source.ModName) ? fontRec.Source.ModId : fontRec.Source.ModName,
            LogicalPath = fontRec.LogicalPath,
            FileName = fileName,
            Bytes = bytes ?? Array.Empty<byte>(),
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
            if ((File.GetAttributes(zipPath) & FileAttributes.ReparsePoint) != 0)
            {
                return new ModZipInspectionResult { Ok = false, Error = "拒绝符号链接 Mod ZIP" };
            }
            using var fs = new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (!TryPreflightZipEntryCount(fs, MaxZipEntriesPerArchive, out string preflightErr, out Encoding zipEncoding))
            {
                return new ModZipInspectionResult { Ok = false, Error = preflightErr };
            }
            using var archive = OpenZipArchiveForRead(fs, zipEncoding);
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
            List<string> nestedPatchDirs = DetectNestedPatchDataDirs(strippedPaths);
            bool hasSave = false;
            bool hasMod = false;
            bool hasScripts = false;
            bool hasBasicDataWolf = false;
            bool hasMapDataWolf = false;
            bool hasStoryIni = false;
            bool hasLangDir = false;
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

                if (IsScriptHeuristicPath(logical))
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

                if (fileName == "basicdata.wolf")
                    hasBasicDataWolf = true;
                if (fileName == "mapdata.wolf")
                    hasMapDataWolf = true;
                if (fileName == "story.ini")
                    hasStoryIni = true;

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
                    if (LanguageTopDirs.Contains(top))
                        hasLangDir = true;
                }
            }

            bool likelyLangPack = DetectLikelyLanguagePack(hasBasicDataWolf, hasMapDataWolf, hasStoryIni, hasLangDir, fonts.Count > 0, strippedPaths.Count);

            return new ModZipInspectionResult
            {
                Ok = true,
                IsModZip = hasMod && !hasSave,
                HasSaveSignature = hasSave,
                HasModSignature = hasMod,
                HasScriptChanges = hasScripts,
                IsLikelyLanguagePack = likelyLangPack,
                EntryCount = rawFilePaths.Count,
                FontNames = fonts,
                NestedPatchDirs = nestedPatchDirs,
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
        Interlocked.Increment(ref _mountGeneration);
        foreach (MountedSource mount in _mounts)
            mount.Dispose();
        _mounts.Clear();
        _summaries.Clear();
        _mountErrors.Clear();
        _files.Clear();
        _dirs.Clear();
        _bestTexByStem.Clear();
        _bestTexByBareStem.Clear();
        _ambiguousTexBareStems.Clear();
        _bestAudioByStem.Clear();
        _fontRecords.Clear();
        _primaryFont = null;
        _scriptProfileHash = "";
        _legacyScriptProfileHash = "";
        _embeddedWolfSpilledBytes = 0;
    }

    private static void TryDeleteTempFile(string tempPath)
    {
        if (string.IsNullOrEmpty(tempPath))
            return;
        try
        {
            if (File.Exists(tempPath))
                File.Delete(tempPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private bool TryMountSource(ModEntryDto entry, string fullSource, bool isZip, int rank, out MountedSource? mount, out string error)
    {
        mount = null;
        error = "";
        ZipArchive? archive = null;
        var rawItems = new List<(string SafeRel, string RawLocator, ZipArchiveEntry? ZipEntry, long SizeBytes, long LastWriteTicks)>();

        try
        {
            long zipMtimeTicks = 0;
            if (isZip)
            {
                if ((File.GetAttributes(fullSource) & FileAttributes.ReparsePoint) != 0)
                {
                    error = "拒绝符号链接 Mod ZIP";
                    return false;
                }
                try { zipMtimeTicks = File.GetLastWriteTimeUtc(fullSource).Ticks; } catch { }
                var fs = new FileStream(fullSource, FileMode.Open, FileAccess.Read, FileShare.Read);
                try
                {
                    if (!TryPreflightZipEntryCount(fs, MaxZipEntriesPerArchive, out string preflightErr, out Encoding zipEncoding))
                    {
                        fs.Dispose();
                        error = preflightErr;
                        return false;
                    }
                    archive = OpenZipArchiveForRead(fs, zipEncoding);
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

                var seenZipPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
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
                    if (!seenZipPaths.Add(safePath))
                    {
                        archive.Dispose();
                        error = $"ZIP 包含重复条目路径: {safePath}";
                        return false;
                    }
                    rawItems.Add((safePath, fullName, ze, ze.Length, zipMtimeTicks));
                }
            }
            else
            {
                if ((File.GetAttributes(fullSource) & FileAttributes.ReparsePoint) != 0)
                {
                    error = "拒绝符号链接/联接点 Mod 目录";
                    return false;
                }
                foreach (string filePath in EnumerateSafeDirectoryFiles(fullSource))
                {
                    string rel = Path.GetRelativePath(fullSource, filePath);
                    if (!IsSafeArchiveEntryPath(rel, out string safePath))
                        continue;
                    if (IsIgnorableEntry(safePath))
                        continue;
                    long size = 0;
                    long mtime = 0;
                    try
                    {
                        var fi = new FileInfo(filePath);
                        size = fi.Length;
                        mtime = fi.LastWriteTimeUtc.Ticks;
                    }
                    catch { }
                    rawItems.Add((safePath, filePath, null, size, mtime));
                }
                rawItems.Sort((a, b) => string.Compare(a.SafeRel, b.SafeRel, StringComparison.OrdinalIgnoreCase));
            }

            var source = new MountedSource
            {
                ModId = entry.Id,
                ModName = string.IsNullOrWhiteSpace(entry.Name) ? entry.Id : entry.Name,
                Rank = rank,
                IsZip = isZip,
                IgnoreScripts = entry.IgnoreScripts,
                RootPath = fullSource,
                Archive = archive,
            };

            var relOnly = new List<string>(rawItems.Count);
            foreach (var item in rawItems)
                relOnly.Add(item.SafeRel);
            List<string> stripped = StripCommonWrapperDirs(relOnly);
            source.NestedPatchDirs.AddRange(DetectNestedPatchDataDirs(stripped));

            FileRecord? modBestFont = null;
            int modBestFontDepth = int.MaxValue;
            var seenLogicalKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var wolfItems = new List<(string LogicalWolfPath, string RawLocator, ZipArchiveEntry? ZipEntry, long SizeBytes, long LastWriteTicks)>();

            bool hasBasicDataWolf = false;
            bool hasMapDataWolf = false;
            bool hasStoryIni = false;
            bool hasLangDir = false;
            bool hasFont = false;

            // Pass 1: mount loose / zip entries first (within a Mod, loose files beat nested .wolf).
            for (int i = 0; i < rawItems.Count; i++)
            {
                string logical = StripLeadingDataPrefix(stripped[i].ToLowerInvariant());
                if (logical.Length == 0)
                    continue;

                string ext = GetLowerExtension(logical);
                string leaf = logical.Contains('/') ? logical[(logical.LastIndexOf('/') + 1)..] : logical;
                if (leaf == "basicdata.wolf") hasBasicDataWolf = true;
                if (leaf == "mapdata.wolf") hasMapDataWolf = true;
                if (leaf == "story.ini") hasStoryIni = true;
                int firstSlash = logical.IndexOf('/');
                if (firstSlash > 0 && LanguageTopDirs.Contains(logical[..firstSlash]))
                    hasLangDir = true;
                if (FontExtSet.Contains(ext))
                    hasFont = true;

                if (ext == ".wolf")
                {
                    wolfItems.Add((logical, rawItems[i].RawLocator, rawItems[i].ZipEntry, rawItems[i].SizeBytes, rawItems[i].LastWriteTicks));
                    continue;
                }

                bool isScript = IsScriptOverridePath(logical);
                if (isScript)
                {
                    source.HasScripts = true;
                    if (entry.IgnoreScripts)
                        continue;
                    source.EffectiveScripts = true;
                }

                var record = new FileRecord
                {
                    Source = source,
                    LogicalPath = logical,
                    RawLocator = rawItems[i].RawLocator,
                    ZipEntry = rawItems[i].ZipEntry,
                    Extension = ext,
                    SizeBytes = rawItems[i].SizeBytes,
                    LastWriteUtcTicks = rawItems[i].LastWriteTicks,
                };

                RegisterRecordUnsafe(source, record, seenLogicalKeys, ref modBestFont, ref modBestFontDepth);
            }

            // Pass 2: mount nested .wolf archives in deterministic order.
            foreach (var w in wolfItems)
            {
                MountNestedWolfUnsafe(source, entry, w.LogicalWolfPath, w.RawLocator, w.ZipEntry, w.SizeBytes, w.LastWriteTicks, seenLogicalKeys, ref modBestFont, ref modBestFontDepth);
            }

            source.UniqueLogicalKeyCount = seenLogicalKeys.Count;

            source.IsLikelyLanguagePack = DetectLikelyLanguagePack(
                hasBasicDataWolf, hasMapDataWolf, hasStoryIni, hasLangDir, hasFont, rawItems.Count);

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

    private void MountNestedWolfUnsafe(
        MountedSource source,
        ModEntryDto entry,
        string logicalWolfPath,
        string rawLocator,
        ZipArchiveEntry? zipEntry,
        long wolfSizeBytes,
        long mtimeTicks,
        HashSet<string> seenLogicalKeys,
        ref FileRecord? modBestFont,
        ref int modBestFontDepth)
    {
        if (wolfSizeBytes <= 0 || wolfSizeBytes > MaxEmbeddedWolfBytes)
        {
            _mountErrors.Add($"{entry.SourcePath}/{logicalWolfPath}: .wolf size out of bounds ({wolfSizeBytes} bytes)");
            return;
        }

        WolfArchiveReader? reader = null;
        FileStream? tempFs = null;
        string? tempPath = null;
        long spilledBytes = 0;
        bool ownedBySource = false;
        try
        {
            if (!source.IsZip)
            {
                if (HasReparsePointInAncestorChain(source.RootPath, rawLocator)
                    || (File.GetAttributes(rawLocator) & FileAttributes.ReparsePoint) != 0)
                {
                    _mountErrors.Add($"{entry.SourcePath}/{logicalWolfPath}: refusing symlink/reparse point .wolf");
                    return;
                }
                reader = WolfArchiveReader.OpenFile(rawLocator);
            }
            else
            {
                long remainingBudget = MaxTotalEmbeddedWolfBytes - _embeddedWolfSpilledBytes;
                if (remainingBudget <= 0 || wolfSizeBytes > remainingBudget)
                {
                    _mountErrors.Add($"{entry.SourcePath}/{logicalWolfPath}: embedded .wolf total budget ({MaxTotalEmbeddedWolfBytes} bytes) exceeded");
                    return;
                }
                long maxAllowed = Math.Min(MaxEmbeddedWolfBytes, remainingBudget);
                tempPath = Path.Combine(Path.GetTempPath(), $"lwsmf_wolf_{Environment.ProcessId}_{Guid.NewGuid():N}.tmp");
                FileOptions options = OperatingSystem.IsWindows() ? FileOptions.DeleteOnClose : FileOptions.None;
                tempFs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, bufferSize: 65536, options);
                byte[] copyBuf = ArrayPool<byte>.Shared.Rent(65536);
                try
                {
                    lock (source.ReadLock)
                    {
                        ZipArchiveEntry? ze = zipEntry ?? source.Archive?.GetEntry(rawLocator);
                        if (ze == null || ze.Length <= 0 || ze.Length > MaxEmbeddedWolfBytes || ze.Length > remainingBudget)
                        {
                            return;
                        }
                        using Stream zs = ze.Open();
                        int n;
                        while ((n = zs.Read(copyBuf, 0, Math.Min(copyBuf.Length, 65536))) > 0)
                        {
                            spilledBytes += n;
                            if (spilledBytes > maxAllowed)
                                throw new InvalidDataException($"embedded .wolf exceeds size limit ({maxAllowed} bytes)");
                            tempFs.Write(copyBuf, 0, n);
                        }
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(copyBuf);
                }
                if (spilledBytes <= 0)
                    return;

                tempFs.Flush(flushToDisk: false);
                tempFs.Seek(0, SeekOrigin.Begin);
                reader = WolfArchiveReader.OpenStream(tempFs, leaveOpen: false);
                tempFs = null;
            }

            source.WolfArchives.Add(reader);
            if (tempPath != null)
            {
                source.TempFiles.Add(tempPath);
                _embeddedWolfSpilledBytes += spilledBytes;
            }
            ownedBySource = true;
            string virtualPrefix = StripExtension(logicalWolfPath);
            if (virtualPrefix.Length > 0)
            {
                _dirs.Add(virtualPrefix);
                RecordParentDirsUnsafe(virtualPrefix);
            }

            foreach (WolfArchiveEntry we in reader.Entries)
            {
                string rawSub = we.RelativePath.Replace('\\', '/').TrimStart('/');
                if (!IsSafeArchiveEntryPath(rawSub, out string safeSub))
                    continue;
                string combined = virtualPrefix.Length > 0
                    ? $"{virtualPrefix}/{safeSub.ToLowerInvariant()}"
                    : safeSub.ToLowerInvariant();
                combined = StripLeadingDataPrefix(combined);
                if (combined.Length == 0)
                    continue;

                bool isScript = IsScriptOverridePath(combined);
                if (isScript)
                {
                    source.HasScripts = true;
                    if (entry.IgnoreScripts)
                        continue;
                    source.EffectiveScripts = true;
                }

                string ext = GetLowerExtension(combined);
                var record = new FileRecord
                {
                    Source = source,
                    LogicalPath = combined,
                    RawLocator = we.RelativePath,
                    CacheScope = logicalWolfPath,
                    WolfArchive = reader,
                    WolfEntry = we,
                    Extension = ext,
                    SizeBytes = (long)Math.Min(we.DataSize, (ulong)long.MaxValue),
                    LastWriteUtcTicks = mtimeTicks,
                };

                RegisterRecordUnsafe(source, record, seenLogicalKeys, ref modBestFont, ref modBestFontDepth);
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or OverflowException)
        {
            _mountErrors.Add($"{entry.SourcePath}/{logicalWolfPath}: {ex.Message}");
        }
        finally
        {
            if (!ownedBySource)
            {
                reader?.Dispose();
                tempFs?.Dispose();
                if (tempPath != null)
                    TryDeleteTempFile(tempPath);
            }
        }
    }

    private void RegisterRecordUnsafe(
        MountedSource source,
        FileRecord record,
        HashSet<string> seenLogicalKeys,
        ref FileRecord? modBestFont,
        ref int modBestFontDepth)
    {
        source.FileCount++;
        RecordParentDirsUnsafe(record.LogicalPath);

        bool isTex = TextureExtSet.Contains(record.Extension);
        bool isAudio = !isTex && AudioExtSet.Contains(record.Extension);
        string stem = (isTex || isAudio) ? StripExtension(record.LogicalPath) : "";

        if (seenLogicalKeys.Add(record.LogicalPath))
        {
            FileRecord? winner = null;
            if (_files.TryGetValue(record.LogicalPath, out FileRecord? exactWinner)
                && !string.Equals(exactWinner.Source.ModId, source.ModId, StringComparison.OrdinalIgnoreCase))
            {
                winner = exactWinner;
            }
            else if (isTex && _bestTexByStem.TryGetValue(stem, out FileRecord? texWinner)
                && !string.Equals(texWinner.Source.ModId, source.ModId, StringComparison.OrdinalIgnoreCase))
            {
                winner = texWinner;
            }
            else if (isAudio && _bestAudioByStem.TryGetValue(stem, out FileRecord? audWinner)
                && !string.Equals(audWinner.Source.ModId, source.ModId, StringComparison.OrdinalIgnoreCase))
            {
                winner = audWinner;
            }

            if (winner != null)
            {
                source.OverriddenCount++;
                string winnerName = string.IsNullOrWhiteSpace(winner.Source.ModName)
                    ? winner.Source.ModId
                    : winner.Source.ModName;
                if (!source.OverriddenByMap.ContainsKey(winner.Source.ModId))
                    source.OverriddenByMap[winner.Source.ModId] = (winner.Source.Rank, winnerName);
                if (source.SampleConflicts.Count < MaxDiagnosticSampleConflicts)
                {
                    string sample = string.Equals(winner.LogicalPath, record.LogicalPath, StringComparison.Ordinal)
                        ? $"{record.LogicalPath} ← {winnerName}"
                        : $"{record.LogicalPath} ← {winnerName} ({winner.LogicalPath})";
                    source.SampleConflicts.Add(sample);
                }
            }
            else
            {
                source.WinningFiles++;
            }
        }

        _files.TryAdd(record.LogicalPath, record);

        if (isTex)
        {
            _bestTexByStem.TryAdd(stem, record);
            int lastSlash = stem.LastIndexOf('/');
            string bareStem = lastSlash >= 0 ? stem[(lastSlash + 1)..] : stem;
            if (bareStem.Length > 0 && !_ambiguousTexBareStems.Contains(bareStem))
            {
                if (_bestTexByBareStem.TryGetValue(bareStem, out FileRecord? existingBare))
                {
                    if (existingBare.Source.Rank == record.Source.Rank
                        && !string.Equals(StripExtension(existingBare.LogicalPath), stem, StringComparison.Ordinal))
                    {
                        _bestTexByBareStem.Remove(bareStem);
                        _ambiguousTexBareStems.Add(bareStem);
                    }
                }
                else
                {
                    _bestTexByBareStem[bareStem] = record;
                }
            }
        }
        else if (isAudio)
        {
            _bestAudioByStem.TryAdd(stem, record);
        }
        else if (FontExtSet.Contains(record.Extension))
        {
            _fontRecords.Add(record);
            int depth = CountSlashes(record.LogicalPath);
            if (modBestFont == null || depth < modBestFontDepth
                || (depth == modBestFontDepth && string.CompareOrdinal(record.LogicalPath, modBestFont.LogicalPath) < 0))
            {
                modBestFont = record;
                modBestFontDepth = depth;
            }
        }
    }

    private string ComputeScriptProfileHashV2(
        List<FileRecord> activeScriptRecords,
        long mountGen,
        out List<string>? errors)
    {
        errors = null;
        if (activeScriptRecords.Count == 0)
            return "";

        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hasher.AppendData("lwsmf-script-profile-v2\n"u8);

        Span<byte> sizeBuf = stackalloc byte[8];
        Span<byte> zeroByte = [0];
        foreach (FileRecord rec in activeScriptRecords)
        {
            if (Volatile.Read(ref _mountGeneration) != mountGen)
                return "";

            hasher.AppendData(Encoding.UTF8.GetBytes(rec.LogicalPath));
            hasher.AppendData(zeroByte);
            BinaryPrimitives.WriteInt64LittleEndian(sizeBuf, rec.SizeBytes);
            hasher.AppendData(sizeBuf);

            byte[]? fileDigest = null;
            bool canCache = rec.SizeBytes >= 0 && rec.LastWriteUtcTicks > 0;
            ScriptHashCacheKey cacheKey = default;
            if (canCache)
            {
                cacheKey = new ScriptHashCacheKey(
                    rec.Source.RootPath,
                    rec.Source.IsZip,
                    rec.CacheScope,
                    rec.RawLocator,
                    rec.SizeBytes,
                    rec.LastWriteUtcTicks);
                lock (_scriptHashCacheGate)
                {
                    if (_scriptHashCache.TryGetValue(cacheKey, out byte[]? cached))
                    {
                        fileDigest = cached;
                        Interlocked.Increment(ref _scriptHashCacheHits);
                    }
                }
            }

            if (fileDigest == null)
            {
                byte[]? content = ReadRecordBytes(rec);
                if (content != null)
                {
                    fileDigest = SHA256.HashData(content);
                    Interlocked.Increment(ref _scriptHashCacheMisses);
                    if (canCache)
                    {
                        lock (_scriptHashCacheGate)
                        {
                            if (_scriptHashCache.Count >= MaxScriptHashCacheEntries)
                                _scriptHashCache.Clear();
                            _scriptHashCache[cacheKey] = fileDigest;
                        }
                    }
                }
                else
                {
                    if (Volatile.Read(ref _mountGeneration) != mountGen)
                        return "";
                    errors ??= new List<string>();
                    errors.Add($"ModVfs: failed to read script entry '{rec.LogicalPath}' while computing profile hash.");
                }
            }

            if (fileDigest != null)
                hasher.AppendData(fileDigest);
            else
                hasher.AppendData("<unreadable>"u8);
        }

        byte[] digest = hasher.GetHashAndReset();
        return Convert.ToHexString(digest, 0, 8).ToLowerInvariant();
    }

    private string ComputeLegacyScriptProfileHashV1Unsafe(List<FileRecord> activeScriptRecords)
    {
        if (activeScriptRecords.Count == 0)
            return "";

        var sb = new StringBuilder(512);
        sb.Append("lwsmf-script-profile-v1\n");
        int scriptRank = 0;
        foreach (MountedSource m in _mounts)
        {
            if (m.EffectiveScripts)
                sb.Append("mod:").Append(m.ModId).Append(':').Append(scriptRank++).Append('\n');
        }
        foreach (FileRecord rec in activeScriptRecords)
        {
            sb.Append(rec.LogicalPath)
              .Append('|')
              .Append(rec.Source.ModId)
              .Append('|')
              .Append(rec.SizeBytes)
              .Append('|')
              .Append(rec.LastWriteUtcTicks)
              .Append('\n');
        }

        byte[] digest = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(digest, 0, 8).ToLowerInvariant();
    }

    private List<FileRecord> CollectActiveScriptRecordsUnsafe()
    {
        var activeScriptRecords = new List<FileRecord>();
        foreach (var kv in _files)
        {
            if (IsScriptOverridePath(kv.Key))
                activeScriptRecords.Add(kv.Value);
        }
        activeScriptRecords.Sort((a, b) => string.CompareOrdinal(a.LogicalPath, b.LogicalPath));
        return activeScriptRecords;
    }

    private FileRecord? MatchPreferredFontUnsafe(string preferredFontName)
    {
        string targetNorm = NormalizeFontToken(preferredFontName);
        if (targetNorm.Length == 0)
            return null;

        FileRecord? prefixMatch = null;
        foreach (FileRecord rec in _fontRecords)
        {
            string fileName = rec.LogicalPath.Contains('/')
                ? rec.LogicalPath[(rec.LogicalPath.LastIndexOf('/') + 1)..]
                : rec.LogicalPath;
            string stem = StripExtension(fileName);
            string stemNorm = NormalizeFontToken(stem);
            if (stemNorm == targetNorm)
                return rec;
            if (prefixMatch == null && (stemNorm.StartsWith(targetNorm, StringComparison.Ordinal)
                || targetNorm.StartsWith(stemNorm, StringComparison.Ordinal)))
            {
                prefixMatch = rec;
            }
        }
        return prefixMatch;
    }

    private static string NormalizeFontToken(string raw)
    {
        var sb = new StringBuilder(raw.Length);
        foreach (char c in raw)
        {
            if (char.IsWhiteSpace(c) || c == '-' || c == '_' || c == ',')
                continue;
            sb.Append(char.ToLowerInvariant(c));
        }
        return sb.ToString();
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

        string bareKey = TextureExtSet.Contains(GetLowerExtension(key)) ? StripExtension(key) : key;
        int bareSlash = bareKey.LastIndexOf('/');
        string bareStem = bareSlash >= 0 ? bareKey[(bareSlash + 1)..] : bareKey;
        if (bareStem.Length > 0 && _bestTexByBareStem.TryGetValue(bareStem, out found))
            return found;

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

    private static byte[]? ReadRecordBytes(FileRecord record, long maxBytes = MaxEntryReadBytes)
    {
        if (maxBytes <= 0 || maxBytes > MaxEntryReadBytes)
            maxBytes = MaxEntryReadBytes;
        if (record.SizeBytes < 0 || record.SizeBytes > maxBytes)
            return null;

        try
        {
            if (record.WolfArchive != null && record.WolfEntry != null)
            {
                return record.WolfArchive.ReadEntry(record.WolfEntry);
            }

            if (!record.Source.IsZip)
            {
                if (HasReparsePointInAncestorChain(record.Source.RootPath, record.RawLocator)
                    || (File.GetAttributes(record.RawLocator) & FileAttributes.ReparsePoint) != 0)
                    return null;
                using var fs = new FileStream(record.RawLocator, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (fs.Length > maxBytes)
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
                ZipArchiveEntry? entry = record.ZipEntry ?? archive.GetEntry(record.RawLocator);
                if (entry == null || entry.Length > maxBytes)
                    return null;

                using Stream stream = entry.Open();
                return ReadBoundedBytes(stream, (int)Math.Min(entry.Length, MaxInitialStreamBufferBytes), maxBytes);
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ObjectDisposedException or OverflowException)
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
            if (record.WolfArchive != null && record.WolfEntry != null)
            {
                return record.WolfArchive.TryReadEntryIntoBuffer(
                    record.WolfEntry,
                    rentBuffer,
                    returnBuffer,
                    out buffer,
                    out length);
            }

            if (!record.Source.IsZip)
            {
                if (HasReparsePointInAncestorChain(record.Source.RootPath, record.RawLocator)
                    || (File.GetAttributes(record.RawLocator) & FileAttributes.ReparsePoint) != 0)
                    return false;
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
                ZipArchiveEntry? entry = record.ZipEntry ?? archive.GetEntry(record.RawLocator);
                if (entry == null || entry.Length <= 0 || entry.Length > MaxEntryReadBytes)
                    return false;

                using Stream stream = entry.Open();
                byte[] poolBuf = ArrayPool<byte>.Shared.Rent(16384);
                try
                {
                    int total = 0;
                    while (true)
                    {
                        if (total >= poolBuf.Length)
                        {
                            long nextCapLong = Math.Min((long)poolBuf.Length * 2L, MaxEntryReadBytes);
                            if (nextCapLong <= total)
                                return false;
                            byte[] grown = ArrayPool<byte>.Shared.Rent((int)nextCapLong);
                            poolBuf.AsSpan(0, total).CopyTo(grown);
                            ArrayPool<byte>.Shared.Return(poolBuf);
                            poolBuf = grown;
                        }

                        int remaining = (int)Math.Min(poolBuf.Length - total, MaxEntryReadBytes - total + 1);
                        int n = stream.Read(poolBuf, total, remaining);
                        if (n <= 0)
                            break;
                        total += n;
                        if (total > MaxEntryReadBytes)
                            return false;
                    }
                    if (total <= 0)
                        return false;

                    rented = rentBuffer(total);
                    poolBuf.AsSpan(0, total).CopyTo(rented);
                    buffer = rented;
                    length = total;
                    rented = null;
                    return true;
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(poolBuf);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ObjectDisposedException or OverflowException)
        {
            return false;
        }
        finally
        {
            if (rented != null)
                returnBuffer(rented);
        }
    }

    private static byte[]? ReadBoundedBytes(Stream stream, int initialCapacity, long maxBytes)
    {
        int cappedInitial = Math.Clamp(initialCapacity, 0, MaxInitialStreamBufferBytes);
        using var ms = new MemoryStream(cappedInitial);
        byte[] chunk = new byte[16384];
        long total = 0;
        int n;
        while ((n = stream.Read(chunk, 0, chunk.Length)) > 0)
        {
            total += n;
            if (total > maxBytes)
                return null;
            ms.Write(chunk, 0, n);
        }
        return ms.ToArray();
    }

    private static string DecodeNonUtf8Fallback(byte[] bytes, int offset)
    {
        int count = bytes.Length - offset;
        try { return Cp932Strict.GetString(bytes, offset, count); } catch (DecoderFallbackException) { }
        try { return GbkStrict.GetString(bytes, offset, count); } catch (DecoderFallbackException) { }
        try { return EucKrStrict.GetString(bytes, offset, count); } catch (DecoderFallbackException) { }
        return Cp932Lossy.GetString(bytes, offset, count);
    }

    private static Encoding InitStrictCodePage(int codePage)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return Encoding.GetEncoding(codePage, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
    }

    private static Encoding InitLossyCodePage(int codePage)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return Encoding.GetEncoding(codePage);
    }

    private static bool DetectLikelyLanguagePack(
        bool hasBasicDataWolf,
        bool hasMapDataWolf,
        bool hasStoryIni,
        bool hasLangDir,
        bool hasFont,
        int totalFiles)
    {
        if (hasMapDataWolf)
            return false;
        if (hasStoryIni)
            return true;
        if (hasBasicDataWolf && (hasLangDir || (hasFont && totalFiles <= 8)))
            return true;
        return false;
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

    /// <summary>
    /// Scans wrapper-stripped relative paths for multiple independent <c>Data/</c> roots
    /// (for example <c>Data/</c> alongside <c>Kagura Compatibility Patch/Data/</c> or <c>Hotfix/Data/</c>).
    /// Subpaths inside an existing <c>Data/</c> subtree are excluded. Returns an empty list when
    /// at most one distinct <c>Data/</c> root exists so single-Data mods keep zero-extraction behavior.
    /// </summary>
    public static List<string> DetectNestedPatchDataDirs(List<string> strippedPaths)
    {
        if (strippedPaths == null || strippedPaths.Count == 0)
            return new List<string>();

        var rootsByLower = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string rel in strippedPaths)
        {
            if (string.IsNullOrEmpty(rel))
                continue;
            string[] parts = rel.Split('/');
            for (int i = 0; i < parts.Length - 1; i++)
            {
                if (!string.Equals(parts[i], "data", StringComparison.OrdinalIgnoreCase))
                    continue;
                string prefix = i == 0 ? "" : string.Join('/', parts, 0, i);
                rootsByLower.TryAdd(prefix, prefix);
                break;
            }
        }

        if (rootsByLower.Count < 2)
            return new List<string>();

        bool hasTopLevelData = rootsByLower.ContainsKey("");
        var result = new List<string>(rootsByLower.Count);
        foreach (var kv in rootsByLower)
        {
            if (hasTopLevelData && kv.Value.Length == 0)
                continue;
            result.Add(kv.Value);
        }
        result.Sort(StringComparer.OrdinalIgnoreCase);
        return result;
    }

    /// <summary>
    /// Extracts one detected nested patch <c>Data/</c> subtree from a Mod .zip or directory
    /// into a standalone atomic overlay .zip whose entries start at <c>Data/...</c>.
    /// </summary>
    public static bool TryExtractNestedPatchZip(
        string sourcePath,
        bool isZip,
        string patchDir,
        string destZipPath,
        out int entryCount,
        out string error)
    {
        entryCount = 0;
        error = "";
        if (string.IsNullOrWhiteSpace(sourcePath) || string.IsNullOrWhiteSpace(destZipPath))
        {
            error = "无效的源路径或目标路径";
            return false;
        }
        if (!IsSafeArchiveEntryPath(patchDir, out string safePatchDir))
        {
            error = "非法的补丁子目录路径";
            return false;
        }

        string tempPath = $"{destZipPath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        bool moved = false;
        try
        {
            var rawItems = new List<(string SafeRel, string RawLocator, long SizeBytes)>();
            if (isZip)
            {
                if (!File.Exists(sourcePath))
                {
                    error = "源 Mod ZIP 不存在";
                    return false;
                }
                if ((File.GetAttributes(sourcePath) & FileAttributes.ReparsePoint) != 0)
                {
                    error = "拒绝符号链接 Mod ZIP";
                    return false;
                }
                using var fs = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (!TryPreflightZipEntryCount(fs, MaxZipEntriesPerArchive, out string preflightErr, out Encoding zipEncoding))
                {
                    error = preflightErr;
                    return false;
                }
                using var srcArchive = OpenZipArchiveForRead(fs, zipEncoding);
                if (srcArchive.Entries.Count > MaxZipEntriesPerArchive)
                {
                    error = $"ZIP 条目数超出上限 ({MaxZipEntriesPerArchive})";
                    return false;
                }
                var seenRawNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var seenSafeRels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (ZipArchiveEntry ze in srcArchive.Entries)
                {
                    string fullName = ze.FullName;
                    if (string.IsNullOrEmpty(fullName) || fullName.EndsWith('/') || fullName.EndsWith('\\'))
                        continue;
                    if (!IsSafeArchiveEntryPath(fullName, out string safeRel))
                    {
                        error = $"检测到不安全的 ZIP 路径条目: {fullName}";
                        return false;
                    }
                    if (IsIgnorableEntry(safeRel))
                        continue;
                    if (!seenRawNames.Add(fullName))
                    {
                        error = $"补丁 ZIP 包含重复条目路径: {fullName}";
                        return false;
                    }
                    if (!seenSafeRels.Add(safeRel))
                    {
                        error = $"补丁 ZIP 包含重复条目路径: {safeRel}";
                        return false;
                    }
                    rawItems.Add((safeRel, fullName, ze.Length));
                }

                List<string> relOnly = new(rawItems.Count);
                foreach (var item in rawItems)
                    relOnly.Add(item.SafeRel);
                List<string> stripped = StripCommonWrapperDirs(relOnly);
                List<string> validPatches = DetectNestedPatchDataDirs(stripped);
                if (!ContainsIgnoreCase(validPatches, safePatchDir))
                {
                    error = $"未在归档中检测到补丁子目录: {safePatchDir}";
                    return false;
                }

                string targetPrefix = safePatchDir + "/data/";
                string? destDir = Path.GetDirectoryName(destZipPath);
                if (!string.IsNullOrEmpty(destDir))
                    Directory.CreateDirectory(destDir);

                using (var outFs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    using (var outArchive = new ZipArchive(outFs, ZipArchiveMode.Create, leaveOpen: true))
                    {
                        var written = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        long totalExtractedBytes = 0;
                        for (int i = 0; i < rawItems.Count; i++)
                        {
                            string rel = stripped[i];
                            if (!rel.StartsWith(targetPrefix, StringComparison.OrdinalIgnoreCase))
                                continue;
                            string inner = rel[targetPrefix.Length..];
                            if (inner.Length == 0 || !IsSafeArchiveEntryPath(inner, out string safeInner))
                                continue;
                            if (rawItems[i].SizeBytes < 0 || rawItems[i].SizeBytes > MaxEmbeddedWolfBytes)
                            {
                                error = $"补丁条目大小超出限制: {safeInner}";
                                return false;
                            }
                            long remainingBudget = MaxNestedPatchTotalBytes - totalExtractedBytes;
                            if (remainingBudget <= 0 || rawItems[i].SizeBytes > remainingBudget)
                            {
                                error = $"补丁累计解压大小超出上限 ({MaxNestedPatchTotalBytes} bytes)";
                                return false;
                            }
                            string outEntryName = "Data/" + safeInner;
                            if (!written.Add(outEntryName))
                                continue;
                            ZipArchiveEntry? srcEntry = srcArchive.GetEntry(rawItems[i].RawLocator);
                            if (srcEntry == null)
                                continue;
                            CompressionLevel level = IsPrecompressedExtension(GetLowerExtension(safeInner))
                                ? CompressionLevel.NoCompression
                                : CompressionLevel.Fastest;
                            ZipArchiveEntry dstEntry = outArchive.CreateEntry(outEntryName, level);
                            using Stream inStream = srcEntry.Open();
                            using Stream outStream = dstEntry.Open();
                            long copied = CopyBounded(inStream, outStream, Math.Min(MaxEmbeddedWolfBytes, remainingBudget));
                            totalExtractedBytes += copied;
                            entryCount++;
                        }
                    }
                    outFs.Flush(flushToDisk: true);
                }
            }
            else
            {
                if (!Directory.Exists(sourcePath) || (File.GetAttributes(sourcePath) & FileAttributes.ReparsePoint) != 0)
                {
                    error = "源 Mod 目录不存在或为符号链接";
                    return false;
                }
                foreach (string filePath in EnumerateSafeDirectoryFiles(sourcePath))
                {
                    string rel = Path.GetRelativePath(sourcePath, filePath);
                    if (!IsSafeArchiveEntryPath(rel, out string safeRel) || IsIgnorableEntry(safeRel))
                        continue;
                    long size = 0;
                    try { size = new FileInfo(filePath).Length; } catch { }
                    rawItems.Add((safeRel, filePath, size));
                }
                rawItems.Sort((a, b) => string.Compare(a.SafeRel, b.SafeRel, StringComparison.OrdinalIgnoreCase));

                List<string> relOnly = new(rawItems.Count);
                foreach (var item in rawItems)
                    relOnly.Add(item.SafeRel);
                List<string> stripped = StripCommonWrapperDirs(relOnly);
                List<string> validPatches = DetectNestedPatchDataDirs(stripped);
                if (!ContainsIgnoreCase(validPatches, safePatchDir))
                {
                    error = $"未在目录中检测到补丁子目录: {safePatchDir}";
                    return false;
                }

                string targetPrefix = safePatchDir + "/data/";
                string? destDir = Path.GetDirectoryName(destZipPath);
                if (!string.IsNullOrEmpty(destDir))
                    Directory.CreateDirectory(destDir);

                using (var outFs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    using (var outArchive = new ZipArchive(outFs, ZipArchiveMode.Create, leaveOpen: true))
                    {
                        var written = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        long totalExtractedBytes = 0;
                        for (int i = 0; i < rawItems.Count; i++)
                        {
                            string rel = stripped[i];
                            if (!rel.StartsWith(targetPrefix, StringComparison.OrdinalIgnoreCase))
                                continue;
                            string inner = rel[targetPrefix.Length..];
                            if (inner.Length == 0 || !IsSafeArchiveEntryPath(inner, out string safeInner))
                                continue;
                            if (rawItems[i].SizeBytes < 0 || rawItems[i].SizeBytes > MaxEmbeddedWolfBytes)
                            {
                                error = $"补丁条目大小超出限制: {safeInner}";
                                return false;
                            }
                            long remainingBudget = MaxNestedPatchTotalBytes - totalExtractedBytes;
                            if (remainingBudget <= 0 || rawItems[i].SizeBytes > remainingBudget)
                            {
                                error = $"补丁累计解压大小超出上限 ({MaxNestedPatchTotalBytes} bytes)";
                                return false;
                            }
                            string outEntryName = "Data/" + safeInner;
                            if (!written.Add(outEntryName))
                                continue;
                            CompressionLevel level = IsPrecompressedExtension(GetLowerExtension(safeInner))
                                ? CompressionLevel.NoCompression
                                : CompressionLevel.Fastest;
                            ZipArchiveEntry dstEntry = outArchive.CreateEntry(outEntryName, level);
                            using var inStream = new FileStream(rawItems[i].RawLocator, FileMode.Open, FileAccess.Read, FileShare.Read);
                            using Stream outStream = dstEntry.Open();
                            long copied = CopyBounded(inStream, outStream, Math.Min(MaxEmbeddedWolfBytes, remainingBudget));
                            totalExtractedBytes += copied;
                            entryCount++;
                        }
                    }
                    outFs.Flush(flushToDisk: true);
                }
            }

            if (entryCount == 0)
            {
                error = $"补丁子目录 {safePatchDir}/Data 中没有可提取的文件";
                return false;
            }

            File.Move(tempPath, destZipPath, overwrite: true);
            moved = true;
            return true;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            error = ex.Message;
            entryCount = 0;
            return false;
        }
        finally
        {
            if (!moved && File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { }
            }
        }
    }

    private static bool ContainsIgnoreCase(List<string> items, string target)
    {
        for (int i = 0; i < items.Count; i++)
        {
            if (string.Equals(items[i], target, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static bool IsPrecompressedExtension(string lowerExt) =>
        lowerExt is ".png" or ".jpg" or ".jpeg" or ".webp" or ".ogg" or ".mp3" or ".wolf" or ".zip";

    private static long CopyBounded(Stream input, Stream output, long maxBytes)
    {
        byte[] buf = new byte[65536];
        long total = 0;
        int n;
        while ((n = input.Read(buf, 0, buf.Length)) > 0)
        {
            total += n;
            if (total > maxBytes)
                throw new InvalidDataException($"条目解压后超过上限 ({maxBytes} bytes)");
            output.Write(buf, 0, n);
        }
        return total;
    }

    public static void InspectDirectoryHeuristics(
        string dirPath,
        out bool hasScripts,
        out bool likelyLangPack,
        out List<string> nestedPatchDirs)
    {
        hasScripts = false;
        likelyLangPack = false;
        nestedPatchDirs = new List<string>();
        bool hasBasicDataWolf = false;
        bool hasMapDataWolf = false;
        bool hasStoryIni = false;
        bool hasLangDir = false;
        bool hasFont = false;
        int fileCount = 0;
        var safeRels = new List<string>();
        try
        {
            if (!Directory.Exists(dirPath) || (File.GetAttributes(dirPath) & FileAttributes.ReparsePoint) != 0)
                return;
            foreach (string file in EnumerateSafeDirectoryFiles(dirPath))
            {
                string rawRel = Path.GetRelativePath(dirPath, file);
                if (IsSafeArchiveEntryPath(rawRel, out string safeRel) && !IsIgnorableEntry(safeRel))
                    safeRels.Add(safeRel);
            }
            if (safeRels.Count > 0)
            {
                List<string> stripped = StripCommonWrapperDirs(safeRels);
                nestedPatchDirs = DetectNestedPatchDataDirs(stripped);
                fileCount = stripped.Count;
                foreach (string rel in stripped)
                {
                    string logical = StripLeadingDataPrefix(rel.ToLowerInvariant());
                    if (logical.Length == 0)
                        continue;
                    string leaf = logical.Contains('/') ? logical[(logical.LastIndexOf('/') + 1)..] : logical;
                    string ext = GetLowerExtension(leaf);
                    if (IsScriptHeuristicPath(logical))
                        hasScripts = true;
                    if (FontExtSet.Contains(ext))
                        hasFont = true;
                    if (leaf == "basicdata.wolf") hasBasicDataWolf = true;
                    if (leaf == "mapdata.wolf") hasMapDataWolf = true;
                    if (leaf == "story.ini") hasStoryIni = true;
                    int slash = logical.IndexOf('/');
                    if (slash > 0 && LanguageTopDirs.Contains(logical[..slash]))
                        hasLangDir = true;
                }
            }
            likelyLangPack = DetectLikelyLanguagePack(hasBasicDataWolf, hasMapDataWolf, hasStoryIni, hasLangDir, hasFont, fileCount);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static IEnumerable<string> EnumerateSafeDirectoryFiles(string rootDir)
    {
        var pending = new Stack<string>();
        pending.Push(rootDir);
        while (pending.Count > 0)
        {
            string current = pending.Pop();
            IEnumerable<string> subDirs;
            try { subDirs = Directory.EnumerateDirectories(current); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            foreach (string sub in subDirs)
            {
                try
                {
                    if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) != 0)
                        continue;
                    pending.Push(sub);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }

            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(current); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            foreach (string f in files)
            {
                bool isReparse = false;
                try { isReparse = (File.GetAttributes(f) & FileAttributes.ReparsePoint) != 0; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
                if (!isReparse)
                    yield return f;
            }
        }
    }

    private static ZipArchive OpenZipArchiveForRead(FileStream fs, Encoding entryNameEncoding)
    {
        fs.Position = 0;
        return new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: false, entryNameEncoding: entryNameEncoding);
    }

    private static Encoding DetectZipEntryNameEncoding(List<byte[]> rawNonAsciiNames)
    {
        if (rawNonAsciiNames.Count == 0)
            return Encoding.UTF8;

        Encoding[] candidates = { StrictUtf8, Cp932Strict, GbkStrict, EucKrStrict, Cp932Lossy };
        Encoding? best = null;
        int bestPrefixHits = -1;
        int bestReplacements = int.MaxValue;
        for (int c = 0; c < candidates.Length; c++)
        {
            Encoding enc = candidates[c];
            int prefixHits = 0;
            int replacements = 0;
            bool ok = true;
            for (int i = 0; i < rawNonAsciiNames.Count; i++)
            {
                string decoded;
                try
                {
                    decoded = enc.GetString(rawNonAsciiNames[i]);
                }
                catch (DecoderFallbackException)
                {
                    ok = false;
                    break;
                }
                for (int k = 0; k < decoded.Length; k++)
                {
                    if (decoded[k] == '\uFFFD')
                        replacements++;
                }
                string norm = decoded.Replace('\\', '/').TrimStart('/').ToLowerInvariant();
                for (int p = 0; p < KnownZipDirPrefixes.Length; p++)
                {
                    if (norm.StartsWith(KnownZipDirPrefixes[p], StringComparison.Ordinal))
                    {
                        prefixHits++;
                        break;
                    }
                }
            }
            if (!ok)
                continue;
            if (best == null
                || replacements < bestReplacements
                || (replacements == bestReplacements && prefixHits > bestPrefixHits))
            {
                best = enc;
                bestReplacements = replacements;
                bestPrefixHits = prefixHits;
            }
        }
        return best ?? Cp932Lossy;
    }

    internal static bool TryPreflightZipEntryCount(FileStream fs, int maxEntries, out string error)
        => TryPreflightZipEntryCount(fs, maxEntries, out error, out _);

    internal static bool TryPreflightZipEntryCount(FileStream fs, int maxEntries, out string error, out Encoding entryNameEncoding)
    {
        error = "";
        entryNameEncoding = Encoding.UTF8;
        long len = fs.Length;
        if (len < 22)
        {
            error = "ZIP 归档格式无效（文件过短）";
            return false;
        }
        int searchLen = (int)Math.Min(len, 22 + 65535);
        long searchStart = len - searchLen;
        byte[] tail = new byte[searchLen];
        fs.Position = searchStart;
        fs.ReadExactly(tail);
        int eocdOff = -1;
        for (int i = searchLen - 22; i >= 0; i--)
        {
            if (tail[i] == 0x50 && tail[i + 1] == 0x4B && tail[i + 2] == 0x05 && tail[i + 3] == 0x06)
            {
                ushort commentLen = BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(i + 20, 2));
                if (i + 22 + commentLen <= searchLen)
                {
                    long candidateAbs = searchStart + i;
                    ushort candThisDisk = BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(i + 4, 2));
                    ushort candCdStartDisk = BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(i + 6, 2));
                    ushort candDiskEntries = BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(i + 8, 2));
                    ushort candTotalEntries = BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(i + 10, 2));
                    uint candCdSize32 = BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(i + 12, 4));
                    uint candCdOffset32 = BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(i + 16, 4));
                    bool candIsZip64 = candThisDisk == 0xFFFF
                        || candTotalEntries == 0xFFFF
                        || candCdOffset32 == 0xFFFFFFFF;
                    bool candHasAmbiguousSentinel = !candIsZip64
                        && (candCdStartDisk == 0xFFFF
                            || candDiskEntries == 0xFFFF
                            || candCdSize32 == 0xFFFFFFFF);
                    bool boundsValid;
                    if (candIsZip64)
                    {
                        boundsValid = TryReadZip64Eocd(fs, candidateAbs, out _, out ulong z64CdSize, out ulong z64CdOffset, out long z64Off)
                            && z64CdOffset <= (ulong)z64Off
                            && z64CdSize <= (ulong)z64Off - z64CdOffset;
                    }
                    else if (candHasAmbiguousSentinel)
                    {
                        boundsValid = (ulong)candCdOffset32 <= (ulong)candidateAbs;
                    }
                    else
                    {
                        boundsValid = (ulong)candCdOffset32 <= (ulong)candidateAbs
                            && (ulong)candCdSize32 <= (ulong)candidateAbs - (ulong)candCdOffset32;
                    }
                    if (boundsValid)
                    {
                        eocdOff = i;
                        break;
                    }
                }
            }
        }
        if (eocdOff < 0)
        {
            fs.Position = 0;
            error = "ZIP 归档格式无效（缺少有效的 EOCD 记录）";
            return false;
        }
        ushort thisDisk = BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(eocdOff + 4, 2));
        ushort cdStartDisk = BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(eocdOff + 6, 2));
        ushort diskEntries = BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(eocdOff + 8, 2));
        ushort totalEntries = BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(eocdOff + 10, 2));
        uint cdSize32 = BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(eocdOff + 12, 4));
        uint cdOffset32 = BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(eocdOff + 16, 4));
        bool isZip64 = thisDisk == 0xFFFF
            || totalEntries == 0xFFFF
            || cdOffset32 == 0xFFFFFFFF;
        if (!isZip64 && (cdStartDisk == 0xFFFF || diskEntries == 0xFFFF || cdSize32 == 0xFFFFFFFF))
        {
            fs.Position = 0;
            error = "ZIP 归档格式无效（存在歧义 ZIP64 哨兵字段）";
            return false;
        }
        if ((thisDisk != 0 && thisDisk != 0xFFFF)
            || (cdStartDisk != 0 && cdStartDisk != 0xFFFF)
            || (!isZip64 && (thisDisk != cdStartDisk || diskEntries != totalEntries))
            || (isZip64 && diskEntries != totalEntries))
        {
            fs.Position = 0;
            error = "ZIP 归档格式无效（不支持分卷 ZIP 归档）";
            return false;
        }
        ulong declaredCount = Math.Max(diskEntries, totalEntries);
        ulong cdOffset = cdOffset32;
        long eocdAbs = searchStart + eocdOff;
        long cdEndLimit = eocdAbs;
        if (isZip64)
        {
            if (!TryReadZip64Eocd(fs, eocdAbs, out ulong z64Declared, out _, out ulong z64CdOffset, out long z64Off))
            {
                fs.Position = 0;
                error = "ZIP 归档格式无效（缺少有效的 ZIP64 EOCD 记录）";
                return false;
            }
            declaredCount = z64Declared;
            cdOffset = z64CdOffset;
            cdEndLimit = z64Off;
        }
        if (declaredCount > (ulong)maxEntries)
        {
            fs.Position = 0;
            error = $"ZIP 条目数量超过上限 ({maxEntries})";
            return false;
        }

        // Live-count actual Central Directory headers (PK\x01\x02) so a forged EOCD entry count cannot bypass the cap.
        const int maxEncodingSamples = 1024;
        const int maxSampleNameBytes = 4096;
        List<byte[]>? nonAsciiNames = null;
        if (cdOffset <= (ulong)cdEndLimit)
        {
            long pos = (long)cdOffset;
            int liveCount = 0;
            Span<byte> cdHdr = stackalloc byte[46];
            while (pos + 46 <= cdEndLimit)
            {
                fs.Position = pos;
                fs.ReadExactly(cdHdr);
                if (cdHdr[0] != 0x50 || cdHdr[1] != 0x4B || cdHdr[2] != 0x01 || cdHdr[3] != 0x02)
                    break;
                liveCount++;
                if (liveCount > maxEntries)
                {
                    fs.Position = 0;
                    error = $"ZIP 条目数量超过上限 ({maxEntries})";
                    return false;
                }
                ushort flags = BinaryPrimitives.ReadUInt16LittleEndian(cdHdr.Slice(8, 2));
                ushort nameLen = BinaryPrimitives.ReadUInt16LittleEndian(cdHdr.Slice(28, 2));
                ushort extraLen = BinaryPrimitives.ReadUInt16LittleEndian(cdHdr.Slice(30, 2));
                ushort commentLen = BinaryPrimitives.ReadUInt16LittleEndian(cdHdr.Slice(32, 2));
                if ((flags & 0x0800) == 0 && nameLen > 0 && nameLen <= maxSampleNameBytes
                    && pos + 46L + nameLen <= cdEndLimit
                    && (nonAsciiNames == null || nonAsciiNames.Count < maxEncodingSamples))
                {
                    byte[] nameBytes = new byte[nameLen];
                    fs.ReadExactly(nameBytes);
                    for (int b = 0; b < nameBytes.Length; b++)
                    {
                        if (nameBytes[b] >= 0x80)
                        {
                            nonAsciiNames ??= new List<byte[]>();
                            nonAsciiNames.Add(nameBytes);
                            break;
                        }
                    }
                }
                long step = 46L + nameLen + extraLen + commentLen;
                if (step <= 46L && (nameLen + extraLen + commentLen) < 0)
                    break;
                pos += step;
            }
        }
        if (nonAsciiNames != null)
            entryNameEncoding = DetectZipEntryNameEncoding(nonAsciiNames);

        fs.Position = 0;
        return true;
    }

    private static bool TryReadZip64Eocd(
        FileStream fs,
        long eocdAbs,
        out ulong declaredCount,
        out ulong cdSize,
        out ulong cdOffset,
        out long z64Off)
    {
        declaredCount = 0;
        cdSize = 0;
        cdOffset = 0;
        z64Off = 0;
        if (eocdAbs < 76)
            return false;
        Span<byte> loc = stackalloc byte[20];
        fs.Position = eocdAbs - 20;
        fs.ReadExactly(loc);
        if (loc[0] != 0x50 || loc[1] != 0x4B || loc[2] != 0x06 || loc[3] != 0x07)
            return false;
        ulong z64OffU = BinaryPrimitives.ReadUInt64LittleEndian(loc.Slice(8, 8));
        if (z64OffU > (ulong)(eocdAbs - 76))
            return false;
        Span<byte> z64 = stackalloc byte[56];
        fs.Position = (long)z64OffU;
        fs.ReadExactly(z64);
        if (z64[0] != 0x50 || z64[1] != 0x4B || z64[2] != 0x06 || z64[3] != 0x06)
            return false;
        uint z64ThisDisk = BinaryPrimitives.ReadUInt32LittleEndian(z64.Slice(16, 4));
        uint z64CdStartDisk = BinaryPrimitives.ReadUInt32LittleEndian(z64.Slice(20, 4));
        ulong z64Disk = BinaryPrimitives.ReadUInt64LittleEndian(z64.Slice(24, 8));
        ulong z64Total = BinaryPrimitives.ReadUInt64LittleEndian(z64.Slice(32, 8));
        if (z64ThisDisk != 0 || z64CdStartDisk != 0 || z64Disk != z64Total)
            return false;
        declaredCount = z64Total;
        cdSize = BinaryPrimitives.ReadUInt64LittleEndian(z64.Slice(40, 8));
        cdOffset = BinaryPrimitives.ReadUInt64LittleEndian(z64.Slice(48, 8));
        z64Off = (long)z64OffU;
        return true;
    }

    /// <summary>
    /// Returns true when any ancestor directory from <paramref name="fullTarget"/>'s parent up to
    /// and including <paramref name="fullRoot"/> is a symlink/junction/reparse point, or when
    /// inspection fails (fail closed).
    /// </summary>
    internal static bool HasReparsePointInAncestorChain(string fullRoot, string fullTarget)
    {
        if (string.IsNullOrWhiteSpace(fullRoot) || string.IsNullOrWhiteSpace(fullTarget))
            return true;
        try
        {
            string normRoot = Path.GetFullPath(fullRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string normTarget = Path.GetFullPath(fullTarget).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (string.Equals(normTarget, normRoot, AtomicFileIo.PathComparison))
            {
                return (Directory.Exists(normRoot) || File.Exists(normRoot))
                    && (File.GetAttributes(normRoot) & FileAttributes.ReparsePoint) != 0;
            }
            string? cursor = Path.GetDirectoryName(normTarget);
            while (!string.IsNullOrEmpty(cursor))
            {
                string normCursor = cursor.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (Directory.Exists(normCursor)
                    && (File.GetAttributes(normCursor) & FileAttributes.ReparsePoint) != 0)
                {
                    return true;
                }
                if (string.Equals(normCursor, normRoot, AtomicFileIo.PathComparison))
                {
                    break;
                }
                string? parent = Path.GetDirectoryName(normCursor);
                if (string.IsNullOrEmpty(parent) || string.Equals(parent, normCursor, AtomicFileIo.PathComparison))
                {
                    break;
                }
                cursor = parent;
            }
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or PathTooLongException)
        {
            return true;
        }
    }

    private static bool IsPathInsideRoot(string fullTarget, string fullRoot)
    {
        string rootWithSep = fullRoot.EndsWith(Path.DirectorySeparatorChar)
            ? fullRoot
            : fullRoot + Path.DirectorySeparatorChar;
        return fullTarget.StartsWith(rootWithSep, AtomicFileIo.PathComparison);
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
