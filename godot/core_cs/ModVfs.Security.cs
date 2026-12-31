using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace Lwsmf.Core;

public sealed partial class ModVfs : IDisposable
{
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
            if (seg.EndsWith('.') || seg.EndsWith(' '))
                return false;
            if (ModConfigStore.IsWindowsReservedName(seg))
                return false;
            kept.Add(seg);
        }
        if (kept.Count == 0)
            return false;
        normalizedSlashPath = string.Join('/', kept);
        return true;
    }

    public static ModZipInspectionResult InspectZipArchive(string zipPath)
    {
        if (string.IsNullOrWhiteSpace(zipPath) || !File.Exists(zipPath))
        {
            return new ModZipInspectionResult { Ok = false, Error = "ZIP 文件不存在" };
        }

        try
        {
            using var fs = RegularFileIo.OpenRead(zipPath, FileShare.Read);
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
                using var fs = RegularFileIo.OpenRead(sourcePath, FileShare.Read);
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
                    try { size = new FileInfo(filePath).Length; }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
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
                            if (HasReparsePointInAncestorChain(sourcePath, rawItems[i].RawLocator)
                                || !RegularFileIo.IsRegularFile(rawItems[i].RawLocator))
                            {
                                error = $"拒绝读取符号链接或非常规文件: {safeInner}";
                                return false;
                            }
                            using var inStream = RegularFileIo.OpenRead(rawItems[i].RawLocator);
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

            if (File.Exists(destZipPath) && !RegularFileIo.IsRegularFile(destZipPath))
            {
                error = "拒绝覆盖符号链接或非常规目标文件";
                return false;
            }
            string? destDirCheck = Path.GetDirectoryName(Path.GetFullPath(destZipPath));
            if (!string.IsNullOrEmpty(destDirCheck) && HasReparsePointInAncestorChain(destDirCheck, Path.GetFullPath(destZipPath)))
            {
                error = "目标路径包含重解析点祖先目录";
                return false;
            }
            AtomicFileIo.MoveWithRetry(tempPath, destZipPath);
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
        byte[] buf = ArrayPool<byte>.Shared.Rent(65536);
        try
        {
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
        finally
        {
            ArrayPool<byte>.Shared.Return(buf);
        }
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
        byte[] tailBuf = ArrayPool<byte>.Shared.Rent(searchLen);
        int eocdOff = -1;
        ushort thisDisk;
        ushort cdStartDisk;
        ushort diskEntries;
        ushort totalEntries;
        uint cdSize32;
        uint cdOffset32;
        try
        {
            Span<byte> tail = tailBuf.AsSpan(0, searchLen);
            fs.Position = searchStart;
            fs.ReadExactly(tail);
            for (int i = searchLen - 22; i >= 0; i--)
            {
                if (tail[i] == 0x50 && tail[i + 1] == 0x4B && tail[i + 2] == 0x05 && tail[i + 3] == 0x06)
                {
                    ushort commentLen = BinaryPrimitives.ReadUInt16LittleEndian(tail.Slice(i + 20, 2));
                    if (i + 22 + commentLen <= searchLen)
                    {
                        long candidateAbs = searchStart + i;
                        ushort candThisDisk = BinaryPrimitives.ReadUInt16LittleEndian(tail.Slice(i + 4, 2));
                        ushort candCdStartDisk = BinaryPrimitives.ReadUInt16LittleEndian(tail.Slice(i + 6, 2));
                        ushort candDiskEntries = BinaryPrimitives.ReadUInt16LittleEndian(tail.Slice(i + 8, 2));
                        ushort candTotalEntries = BinaryPrimitives.ReadUInt16LittleEndian(tail.Slice(i + 10, 2));
                        uint candCdSize32 = BinaryPrimitives.ReadUInt32LittleEndian(tail.Slice(i + 12, 4));
                        uint candCdOffset32 = BinaryPrimitives.ReadUInt32LittleEndian(tail.Slice(i + 16, 4));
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
            thisDisk = BinaryPrimitives.ReadUInt16LittleEndian(tail.Slice(eocdOff + 4, 2));
            cdStartDisk = BinaryPrimitives.ReadUInt16LittleEndian(tail.Slice(eocdOff + 6, 2));
            diskEntries = BinaryPrimitives.ReadUInt16LittleEndian(tail.Slice(eocdOff + 8, 2));
            totalEntries = BinaryPrimitives.ReadUInt16LittleEndian(tail.Slice(eocdOff + 10, 2));
            cdSize32 = BinaryPrimitives.ReadUInt32LittleEndian(tail.Slice(eocdOff + 12, 4));
            cdOffset32 = BinaryPrimitives.ReadUInt32LittleEndian(tail.Slice(eocdOff + 16, 4));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(tailBuf);
        }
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
                if (step > cdEndLimit - pos)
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
}
