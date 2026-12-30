using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Threading;

namespace Lwsmf.Core;

/// <summary>
/// Pure managed read-only layered virtual filesystem for Mods supporting loose directories,
/// zero-extraction .zip mounts, and nested DXArchive (.wolf) mounts with priority layering,
/// wrapper/Data prefix normalization, ignore_scripts filtering, script profile hashing,
/// text decoding, cross-extension texture/audio resolution, and Zip-Slip/size guardrails.
/// </summary>
public sealed partial class ModVfs : IDisposable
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
    internal Action? BeforeScriptHashPublish { get; set; }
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

    private void ClearUnsafe()
    {
        // Cache publication and invalidation must observe the same generation under one lock.
        lock (_scriptHashCacheGate)
        {
            Interlocked.Increment(ref _mountGeneration);
            _scriptHashCache.Clear();
        }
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
                tempPath = CreatePrivateEmbeddedWolfTempPath();
                tempFs = CreatePrivateEmbeddedWolfTempStream(tempPath);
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
                if (!OperatingSystem.IsWindows())
                {
                    // POSIX keeps the opened inode alive after unlink so no spilled file remains visible.
                    try
                    {
                        File.Delete(tempPath);
                        tempPath = null;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                    }
                }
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

    private void RecordParentDirsUnsafe(string logicalPath)
    {
        int idx = logicalPath.IndexOf('/');
        while (idx > 0)
        {
            _dirs.Add(logicalPath[..idx]);
            idx = logicalPath.IndexOf('/', idx + 1);
        }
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

    private static int _staleWolfTempDirsCleaned;

    private static string CreatePrivateEmbeddedWolfTempPath()
    {
        if (Interlocked.Exchange(ref _staleWolfTempDirsCleaned, 1) == 0)
            CleanupStaleEmbeddedWolfTempDirs();

        string root = Path.GetTempPath();
        if (!OperatingSystem.IsWindows())
        {
            string pidDir = Path.Combine(root, $"lwsmf_wolf_{Environment.ProcessId}");
            Directory.CreateDirectory(pidDir);
            try { File.SetUnixFileMode(pidDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException) { }
            return Path.Combine(pidDir, $"{Guid.NewGuid():N}.tmp");
        }
        return Path.Combine(root, $"lwsmf_wolf_{Environment.ProcessId}_{Guid.NewGuid():N}.tmp");
    }

    private static FileStream CreatePrivateEmbeddedWolfTempStream(string tempPath)
    {
        if (!OperatingSystem.IsWindows())
        {
            var opts = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.ReadWrite,
                Share = FileShare.None,
                BufferSize = 65536,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
            };
            return new FileStream(tempPath, opts);
        }
        return new FileStream(tempPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, bufferSize: 65536, FileOptions.DeleteOnClose);
    }

    private static void CleanupStaleEmbeddedWolfTempDirs()
    {
        if (OperatingSystem.IsWindows())
            return;
        try
        {
            string root = Path.GetTempPath();
            const string prefix = "lwsmf_wolf_";
            foreach (string dir in Directory.EnumerateDirectories(root, prefix + "*"))
            {
                string name = Path.GetFileName(dir);
                if (!int.TryParse(name.AsSpan(prefix.Length), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int pid) || pid <= 0 || pid == Environment.ProcessId)
                    continue;
                if (IsProcessAlive(pid))
                    continue;
                try { Directory.Delete(dir, recursive: true); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static bool IsProcessAlive(int pid)
    {
        try
        {
            using var proc = System.Diagnostics.Process.GetProcessById(pid);
            return !proc.HasExited;
        }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
        catch { return true; }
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
