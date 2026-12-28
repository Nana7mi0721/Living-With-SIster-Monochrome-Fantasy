using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Godot;
using Lwsmf.Core;

namespace Lwsmf.Presentation;

/// <summary>
/// Cross-platform sandboxed staging queue at user://cache/import_staging/ with atomic
/// pending_imports.json persistence, streaming quota enforcement, path confinement, and magic probing.
/// </summary>
[GlobalClass]
public partial class ImportStagingQueue : RefCounted
{
    public const int CurrentSchemaVersion = 1;
    public const long MaxRegularFileBytes = 32L * 1024L * 1024L;
    public const long MaxZipFileBytes = LanUploadLimits.ModModeMaxZipBytes;
    public const int MaxFilesPerBatch = 20;
    public const int MaxPendingBatches = 16;
    public const long MaxTotalStagingBytes = 1024L * 1024L * 1024L;
    public const long MobileMaxTotalStagingBytes = 512L * 1024L * 1024L;
    public const double DiskSpaceSafetyMultiplier = 2.5;
    public const int DefaultOrphanMaxAgeHours = 24;
    public const string IndexFileName = "pending_imports.json";

    private const int StreamCopyBufferBytes = 65536;
    private const int MagicHeadBufferBytes = 4096;
    private const int MaxFileNameUtf8Bytes = 200;
    private const long DiskRecheckIntervalBytes = 1024L * 1024L;
    private const long ReservationQuantumBytes = 1024L * 1024L;
    internal const long MinimumDiskHeadroomBytes = 4096L;
    public const long UnknownLengthDiskFloorBytes = 64L * 1024L * 1024L;

    internal static readonly object QueueLock = new();
    internal static long? MaxTotalStagingBytesOverrideForTesting { get; set; }

    private static readonly StagingSha256Cache FileSha256Cache = new(
        StagingSha256Cache.DefaultMaxEntries,
        ignoreCase: OperatingSystem.IsWindows());

    private static readonly Dictionary<string, RootLedgerState> RootLedgers = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    private static readonly HashSet<string> WindowsReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    private string? _customStagingRoot;

    public string LastError { get; private set; } = "";

    public void SetStagingRoot(string rootPath)
    {
        if (string.IsNullOrWhiteSpace(rootPath))
        {
            _customStagingRoot = null;
            return;
        }
        _customStagingRoot = Path.GetFullPath(rootPath);
        try
        {
            Directory.CreateDirectory(_customStagingRoot);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LastError = PathRedactor.Redact(ex.Message);
        }
    }

    public string GetStagingRoot()
    {
        if (!string.IsNullOrEmpty(_customStagingRoot))
        {
            return _customStagingRoot;
        }

        string userDir = OS.GetUserDataDir();
        if (!string.IsNullOrWhiteSpace(userDir))
        {
            return Path.GetFullPath(Path.Combine(userDir, "cache", "import_staging"));
        }

        string fallback = ProjectSettings.GlobalizePath("user://cache/import_staging");
        if (!string.IsNullOrWhiteSpace(fallback) && !fallback.Contains("://", StringComparison.Ordinal))
        {
            return Path.GetFullPath(fallback);
        }

        return Path.GetFullPath(Path.Combine(Path.GetTempPath(), "lwsmf_import_staging"));
    }

    private static string TruncateUtf8Runes(string input, int maxBytes)
    {
        if (maxBytes <= 0 || string.IsNullOrEmpty(input))
        {
            return "";
        }

        var sb = new StringBuilder(Math.Min(input.Length, maxBytes));
        Span<char> runeBuf = stackalloc char[2];
        int usedBytes = 0;
        int i = 0;
        while (i < input.Length)
        {
            if (Rune.DecodeFromUtf16(input.AsSpan(i), out Rune rune, out int consumed) != OperationStatus.Done)
            {
                i += Math.Max(1, consumed);
                continue;
            }
            int utf8Bytes = rune.Utf8SequenceLength;
            if (usedBytes + utf8Bytes > maxBytes)
            {
                break;
            }
            int written = rune.EncodeToUtf16(runeBuf);
            sb.Append(runeBuf[..written]);
            usedBytes += utf8Bytes;
            i += consumed;
        }
        return sb.ToString();
    }

    public static bool TrySanitizeFileName(string? rawName, out string safeName, out string error)
    {
        safeName = "";
        error = "";
        if (string.IsNullOrWhiteSpace(rawName))
        {
            error = "文件名不能为空";
            return false;
        }

        for (int i = 0; i < rawName.Length; i++)
        {
            char c = rawName[i];
            if (c < 0x20 || c == 0x7F)
            {
                error = "文件名包含非法控制字符";
                return false;
            }
            if (c is '/' or '\\' or ':' or '<' or '>' or '"' or '|' or '?' or '*')
            {
                error = "文件名包含非法路径分隔符或保留字符";
                return false;
            }
        }

        if (rawName.Contains("..", StringComparison.Ordinal))
        {
            error = "文件名包含非法的路径遍历序列 (..)";
            return false;
        }

        string candidate = rawName.Trim();
        if (candidate.Length == 0)
        {
            error = "文件名不能为空";
            return false;
        }

        bool hasUnpairedSurrogate = false;
        for (int i = 0; i < candidate.Length;)
        {
            if (Rune.DecodeFromUtf16(candidate.AsSpan(i), out _, out int consumed) != OperationStatus.Done)
            {
                hasUnpairedSurrogate = true;
                break;
            }
            i += consumed;
        }
        if (hasUnpairedSurrogate)
        {
            candidate = TruncateUtf8Runes(candidate, int.MaxValue).Trim().TrimEnd('.');
            if (candidate.Length == 0 || candidate is "." or "..")
            {
                error = "文件名包含无效的 Unicode 字符";
                return false;
            }
        }

        if (candidate is "." or ".." || candidate.EndsWith('.'))
        {
            error = "文件名不能为 . / .. 或以点号结尾";
            return false;
        }

        if (Encoding.UTF8.GetByteCount(candidate) > MaxFileNameUtf8Bytes)
        {
            int dotIdx = candidate.LastIndexOf('.');
            if (dotIdx > 0 && dotIdx < candidate.Length - 1)
            {
                string ext = candidate[dotIdx..];
                int extBytes = Encoding.UTF8.GetByteCount(ext);
                if (extBytes is >= 2 and <= 32)
                {
                    string stem = candidate[..dotIdx];
                    string cutStem = TruncateUtf8Runes(stem, MaxFileNameUtf8Bytes - extBytes).TrimEnd('.');
                    candidate = cutStem.Length > 0
                        ? cutStem + ext
                        : TruncateUtf8Runes(candidate, MaxFileNameUtf8Bytes).TrimEnd('.');
                }
                else
                {
                    candidate = TruncateUtf8Runes(candidate, MaxFileNameUtf8Bytes).TrimEnd('.');
                }
            }
            else
            {
                candidate = TruncateUtf8Runes(candidate, MaxFileNameUtf8Bytes).TrimEnd('.');
            }

            if (candidate.Length == 0 || candidate is "." or ".." || candidate.EndsWith('.'))
            {
                error = $"文件名截断后无效（UTF-8 上限 {MaxFileNameUtf8Bytes} 字节）";
                return false;
            }
        }

        int firstDot = candidate.IndexOf('.');
        string baseOnly = (firstDot >= 0 ? candidate[..firstDot] : candidate).TrimEnd();
        if (WindowsReservedNames.Contains(baseOnly))
        {
            error = "文件名使用了系统保留设备名";
            return false;
        }

        if (!string.Equals(Path.GetFileName(candidate), candidate, StringComparison.Ordinal))
        {
            error = "文件名未通过基名一致性校验";
            return false;
        }

        safeName = candidate;
        return true;
    }

    public static bool TryValidateBatchId(string? batchId, out string safeBatchId, out string error)
    {
        safeBatchId = "";
        error = "";
        if (string.IsNullOrWhiteSpace(batchId))
        {
            error = "batch_id 不能为空";
            return false;
        }

        string trimmed = batchId.Trim();
        if (trimmed.Length == 0 || trimmed.Length > 64)
        {
            error = "batch_id 长度必须在 1..64 之间";
            return false;
        }

        for (int i = 0; i < trimmed.Length; i++)
        {
            char c = trimmed[i];
            bool ok = (c >= 'a' && c <= 'z')
                || (c >= 'A' && c <= 'Z')
                || (c >= '0' && c <= '9')
                || c == '-'
                || c == '_';
            if (!ok)
            {
                error = "batch_id 包含非法字符（仅允许 ASCII 字母、数字、-、_）";
                return false;
            }
        }

        safeBatchId = trimmed;
        return true;
    }

    public static bool IsPathInsideDirectory(string candidatePath, string baseDirectory)
    {
        if (string.IsNullOrWhiteSpace(candidatePath) || string.IsNullOrWhiteSpace(baseDirectory))
        {
            return false;
        }

        try
        {
            string baseFull = Path.GetFullPath(baseDirectory)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string candFull = Path.GetFullPath(candidatePath);
            StringComparison cmp = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;

            if (string.Equals(candFull.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), baseFull, cmp))
            {
                return false;
            }

            string baseWithSep = baseFull + Path.DirectorySeparatorChar;
            return candFull.StartsWith(baseWithSep, cmp);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    public static bool TryCheckDiskSpace(
        string directoryPath,
        long expectedBytes,
        out long availableBytes,
        out string error,
        long minFloorBytes = MinimumDiskHeadroomBytes)
    {
        availableBytes = 0;
        error = "";
        if (expectedBytes < 0)
        {
            expectedBytes = 0;
        }
        long floor = Math.Max(MinimumDiskHeadroomBytes, minFloorBytes);

        try
        {
            string fullPath = Path.GetFullPath(directoryPath);
            string? driveTarget = OperatingSystem.IsWindows()
                ? Path.GetPathRoot(fullPath)
                : FindExistingAncestorDirectory(fullPath);
            if (string.IsNullOrEmpty(driveTarget))
            {
                error = "无法解析目标磁盘卷";
                return false;
            }

            var drive = new DriveInfo(driveTarget);
            availableBytes = drive.AvailableFreeSpace;

            double requiredDouble = Math.Ceiling(expectedBytes * DiskSpaceSafetyMultiplier);
            if (requiredDouble >= long.MaxValue)
            {
                error = "请求大小超出磁盘可用空间上限";
                return false;
            }

            long requiredBytes = Math.Max(floor, (long)requiredDouble);
            if (availableBytes < requiredBytes)
            {
                error = $"磁盘剩余空间不足（可用 {availableBytes / (1024.0 * 1024.0):F1} MiB，需要 >= {requiredBytes / (1024.0 * 1024.0):F1} MiB）";
                return false;
            }

            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            error = PathRedactor.Redact($"无法检查磁盘剩余空间: {ex.Message}");
            return false;
        }
    }

    private static string? FindExistingAncestorDirectory(string path)
    {
        string? cur = path;
        while (!string.IsNullOrEmpty(cur))
        {
            if (Directory.Exists(cur))
            {
                return cur;
            }
            cur = Path.GetDirectoryName(cur);
        }
        return null;
    }

    public static string ResolveCanonicalPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return "";
        }

        string fullPath = Path.GetFullPath(path);
        if (Directory.Exists(fullPath))
        {
            return ResolveDirectorySegments(fullPath);
        }

        // Resolve only ancestor directories so the final target file retains its ReparsePoint attribute for rejection.
        string? parentDir = Path.GetDirectoryName(fullPath);
        string fileName = Path.GetFileName(fullPath);
        if (string.IsNullOrEmpty(parentDir) || string.IsNullOrEmpty(fileName))
        {
            return fullPath;
        }

        string resolvedParent = ResolveDirectorySegments(parentDir);
        return Path.GetFullPath(Path.Combine(resolvedParent, fileName));
    }

    private static string ResolveDirectorySegments(string fullDirPath)
    {
        string normalized = Path.GetFullPath(fullDirPath);
        string? root = Path.GetPathRoot(normalized);
        if (string.IsNullOrEmpty(root))
        {
            return normalized;
        }

        string remainder = normalized[root.Length..];
        string[] segments = remainder.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);

        string current = root;
        for (int i = 0; i < segments.Length; i++)
        {
            string next = Path.Combine(current, segments[i]);
            if (Directory.Exists(next))
            {
                try
                {
                    FileSystemInfo? target = Directory.ResolveLinkTarget(next, returnFinalTarget: true);
                    current = target != null ? Path.GetFullPath(target.FullName) : next;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
                {
                    current = next;
                }
            }
            else
            {
                for (int j = i; j < segments.Length; j++)
                {
                    current = Path.Combine(current, segments[j]);
                }
                return Path.GetFullPath(current);
            }
        }
        return Path.GetFullPath(current);
    }

    private static string? FindContainingRoot(string candidatePath, List<string> allowedRoots)
    {
        foreach (string root in allowedRoots)
        {
            if (IsPathInsideDirectory(candidatePath, root))
            {
                return root;
            }
        }
        return null;
    }

    private static bool HasReparsePointInsideRoot(string matchedRoot, string candidateFilePath)
    {
        StringComparison cmp = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        string rootTrimmed = Path.GetFullPath(matchedRoot)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string? cur = Path.GetDirectoryName(Path.GetFullPath(candidateFilePath));

        while (!string.IsNullOrEmpty(cur))
        {
            string curTrimmed = cur.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (string.Equals(curTrimmed, rootTrimmed, cmp))
            {
                return false;
            }

            if (Directory.Exists(cur))
            {
                try
                {
                    if ((File.GetAttributes(cur) & FileAttributes.ReparsePoint) != 0)
                    {
                        return true;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    return true;
                }
            }
            cur = Path.GetDirectoryName(cur);
        }
        return false;
    }

    private List<string> GetAllowedStagingRoots(string primaryStagingRoot, string? source)
    {
        var roots = new List<string>();
        AddAllowedRootWithAliases(roots, primaryStagingRoot);

        string userDir = OS.GetUserDataDir();
        if (!string.IsNullOrWhiteSpace(userDir))
        {
            string src = source ?? "";
            if (OperatingSystem.IsIOS() || src.StartsWith("ios_", StringComparison.OrdinalIgnoreCase))
            {
                AddAllowedRootWithAliases(roots, Path.Combine(userDir, "..", "Library", "Caches", "ImportStaging"));
            }
            if (OperatingSystem.IsAndroid() || src.StartsWith("android_", StringComparison.OrdinalIgnoreCase))
            {
                AddAllowedRootWithAliases(roots, Path.Combine(userDir, "..", "cache", "import_staging"));
            }
        }
        return roots;
    }

    private static void AddAllowedRootWithAliases(List<string> roots, string rawRoot)
    {
        if (string.IsNullOrWhiteSpace(rawRoot))
        {
            return;
        }

        string lexical = Path.GetFullPath(rawRoot);
        string canonical = ResolveCanonicalPath(lexical);
        AddUniqueRoot(roots, canonical);
        AddUniqueRoot(roots, lexical);
        ExpandPlatformSymlinkAliases(roots, canonical);
        ExpandPlatformSymlinkAliases(roots, lexical);
    }

    private static void ExpandPlatformSymlinkAliases(List<string> roots, string path)
    {
        // On iOS /var symlinks to /private/var and on Android /data/data symlinks to /data/user/0;
        // register both spellings so validation succeeds even before the native staging directory exists.
        if (path.StartsWith("/var/", StringComparison.Ordinal))
        {
            AddUniqueRoot(roots, "/private" + path);
        }
        else if (path.StartsWith("/private/var/", StringComparison.Ordinal))
        {
            AddUniqueRoot(roots, path["/private".Length..]);
        }

        if (path.StartsWith("/data/data/", StringComparison.Ordinal))
        {
            AddUniqueRoot(roots, "/data/user/0/" + path["/data/data/".Length..]);
        }
        else if (path.StartsWith("/data/user/0/", StringComparison.Ordinal))
        {
            AddUniqueRoot(roots, "/data/data/" + path["/data/user/0/".Length..]);
        }
    }

    private static void AddUniqueRoot(List<string> roots, string candidate)
    {
        StringComparison cmp = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        string normalized = Path.GetFullPath(candidate)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        for (int i = 0; i < roots.Count; i++)
        {
            if (string.Equals(roots[i], normalized, cmp))
            {
                return;
            }
        }
        roots.Add(normalized);
    }

    internal static long GetEffectiveMaxTotalStagingBytes()
    {
        if (MaxTotalStagingBytesOverrideForTesting is long overrideBytes && overrideBytes > 0)
        {
            return overrideBytes;
        }
        try
        {
            return OS.HasFeature("mobile") ? MobileMaxTotalStagingBytes : MaxTotalStagingBytes;
        }
        catch
        {
            return (OperatingSystem.IsAndroid() || OperatingSystem.IsIOS())
                ? MobileMaxTotalStagingBytes
                : MaxTotalStagingBytes;
        }
    }

    internal static string GetPullTempDirectory(string stagingRoot)
    {
        if (!string.IsNullOrWhiteSpace(stagingRoot))
        {
            string normalized = Path.GetFullPath(stagingRoot)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string? parent = Path.GetDirectoryName(normalized);
            string leaf = Path.GetFileName(normalized);
            if (!string.IsNullOrEmpty(parent) && !string.IsNullOrEmpty(leaf))
            {
                return Path.Combine(parent, $"{leaf}_pull_tmp");
            }
        }
        return Path.Combine(Path.GetTempPath(), "lwsmf_pull_tmp");
    }

    private static Godot.Collections.Dictionary BatchToGodotDictionary(ImportBatchPayload batch)
    {
        var filesArr = new Godot.Collections.Array();
        foreach (ImportBatchFilePayload file in batch.Files)
        {
            filesArr.Add(new Godot.Collections.Dictionary
            {
                ["staging_path"] = file.StagingPath,
                ["display_name"] = file.DisplayName,
                ["declared_mime"] = file.DeclaredMime,
                ["detected_magic"] = file.DetectedMagic,
                ["size_bytes"] = file.SizeBytes,
                ["sha256"] = file.Sha256,
            });
        }

        var warnArr = new Godot.Collections.Array();
        foreach (string w in batch.Warnings)
        {
            warnArr.Add(w);
        }

        return new Godot.Collections.Dictionary
        {
            ["schema_version"] = batch.SchemaVersion,
            ["batch_id"] = batch.BatchId,
            ["source"] = batch.Source,
            ["timestamp_utc_ms"] = batch.TimestampUtcMs,
            ["files"] = filesArr,
            ["warnings"] = warnArr,
        };
    }

    private static string ResolveUniqueTargetPath(string batchDir, string safeName)
    {
        string candidate = Path.GetFullPath(Path.Combine(batchDir, safeName));
        if (!File.Exists(candidate))
        {
            return candidate;
        }

        string stem = Path.GetFileNameWithoutExtension(safeName);
        string ext = Path.GetExtension(safeName);
        for (int n = 1; n <= 999; n++)
        {
            string numbered = $"{stem}_{n}{ext}";
            string next = Path.GetFullPath(Path.Combine(batchDir, numbered));
            if (!File.Exists(next))
            {
                return next;
            }
        }
        return Path.GetFullPath(Path.Combine(batchDir, $"{stem}_{Guid.NewGuid():N}{ext}"));
    }

    private static byte[] ReadHeadBytes(string path, int maxBytes)
    {
        using var fs = new FileStream(path, FileMode.Open, System.IO.FileAccess.Read, FileShare.Read);
        int toRead = (int)Math.Min(maxBytes, fs.Length);
        byte[] buf = new byte[toRead];
        int offset = 0;
        while (offset < toRead)
        {
            int r = fs.Read(buf, offset, toRead - offset);
            if (r <= 0) break;
            offset += r;
        }
        return offset == toRead ? buf : buf.AsSpan(0, offset).ToArray();
    }

    private static string ComputeFileSha256(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, System.IO.FileAccess.Read, FileShare.Read);
        byte[] hash = SHA256.HashData(fs);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static void CleanupEmptyDir(string dirPath)
    {
        try
        {
            if (!Directory.Exists(dirPath)) return;
            using var enumerator = Directory.EnumerateFileSystemEntries(dirPath).GetEnumerator();
            if (!enumerator.MoveNext())
            {
                Directory.Delete(dirPath, recursive: false);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
