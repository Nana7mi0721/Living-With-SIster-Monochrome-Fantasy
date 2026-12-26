using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Godot;
using Lwsmf.Core;

namespace Lwsmf.Presentation;

public sealed class ImportBatchFilePayload
{
    [JsonPropertyName("staging_path")]
    public string StagingPath { get; set; } = "";

    [JsonPropertyName("display_name")]
    public string DisplayName { get; set; } = "";

    [JsonPropertyName("declared_mime")]
    public string DeclaredMime { get; set; } = "application/octet-stream";

    [JsonPropertyName("detected_magic")]
    public string DetectedMagic { get; set; } = "unknown";

    [JsonPropertyName("size_bytes")]
    public long SizeBytes { get; set; }

    [JsonPropertyName("sha256")]
    public string Sha256 { get; set; } = "";
}

public sealed class ImportBatchPayload
{
    [JsonPropertyName("schema_version")]
    public int SchemaVersion { get; set; } = ImportStagingQueue.CurrentSchemaVersion;

    [JsonPropertyName("batch_id")]
    public string BatchId { get; set; } = "";

    [JsonPropertyName("source")]
    public string Source { get; set; } = "";

    [JsonPropertyName("timestamp_utc_ms")]
    public long TimestampUtcMs { get; set; }

    [JsonPropertyName("files")]
    public List<ImportBatchFilePayload> Files { get; set; } = new();

    [JsonPropertyName("warnings")]
    public List<string> Warnings { get; set; } = new();
}

public sealed class PendingImportsIndex
{
    [JsonPropertyName("schema_version")]
    public int SchemaVersion { get; set; } = ImportStagingQueue.CurrentSchemaVersion;

    [JsonPropertyName("batches")]
    public List<ImportBatchPayload> Batches { get; set; } = new();
}

public enum StagingFailureKind
{
    None = 0,
    InvalidInput = 1,
    BatchLimitExceeded = 2,
    TotalQuotaExceeded = 3,
    InsufficientDiskSpace = 4,
    FileTooLarge = 5,
    IoError = 6,
}

public readonly record struct StagingOperationResult(
    bool Ok,
    StagingFailureKind FailureKind,
    string Error,
    ImportBatchFilePayload? StagedFile = null,
    string StagingPath = "")
{
    public int RecommendedHttpStatus => FailureKind switch
    {
        StagingFailureKind.FileTooLarge => 413,
        StagingFailureKind.TotalQuotaExceeded
            or StagingFailureKind.BatchLimitExceeded
            or StagingFailureKind.InsufficientDiskSpace => 507,
        StagingFailureKind.IoError => 500,
        StagingFailureKind.None => 200,
        _ => 400,
    };

    public string RecommendedHttpReason => RecommendedHttpStatus switch
    {
        413 => "Content Too Large",
        507 => "Insufficient Storage",
        500 => "Internal Server Error",
        200 => "OK",
        _ => "Bad Request",
    };
}

public sealed class StagingBatchLease : IDisposable
{
    private readonly string _canonicalRoot;
    private readonly string _batchId;
    private int _disposed;

    internal StagingBatchLease(string canonicalRoot, string batchId)
    {
        _canonicalRoot = canonicalRoot;
        _batchId = batchId;
    }

    public string BatchId => _batchId;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            ImportStagingQueue.ReleaseBatchLease(_canonicalRoot, _batchId);
        }
    }
}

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

    private sealed class BatchLeaseState
    {
        public readonly string BatchId;
        public int RefCount;
        public long PreExistingBatchBytes;
        public long StagedBytes;
        public long ReservedBytes;
        public bool Committed;

        public BatchLeaseState(string batchId)
        {
            BatchId = batchId;
        }
    }

    private sealed class RootLedgerState
    {
        public readonly Dictionary<string, BatchLeaseState> ActiveLeases = new(StringComparer.Ordinal);
        public readonly HashSet<string> DeletingBatchIds = new(StringComparer.Ordinal);
        public long NonLeasedUsedBytes;
        public bool BaselineDirty = true;
    }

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

    public Godot.Collections.Array PollPendingBatches()
    {
        LastError = "";
        var result = new Godot.Collections.Array();
        if (!TryLoadValidIndex(out PendingImportsIndex index, out string err))
        {
            LastError = err;
            return result;
        }
        if (!string.IsNullOrEmpty(err))
        {
            LastError = err;
        }
        foreach (ImportBatchPayload batch in index.Batches)
        {
            result.Add(BatchToGodotDictionary(batch));
        }
        return result;
    }

    public string PollPendingBatchesJson()
    {
        LastError = "";
        if (!TryLoadValidIndex(out PendingImportsIndex index, out string err))
        {
            LastError = err;
            return "";
        }
        if (!string.IsNullOrEmpty(err))
        {
            LastError = err;
        }
        return JsonSerializer.Serialize(index, PresentationJsonContext.SaveIndented.PendingImportsIndex);
    }

    public bool IngestExternalBatchJson(string rawJson)
    {
        LastError = "";
        if (string.IsNullOrWhiteSpace(rawJson))
        {
            return true;
        }

        List<ImportBatchPayload>? parsedBatches;
        try
        {
            parsedBatches = ParseBatchInputJson(rawJson);
        }
        catch (JsonException ex)
        {
            LastError = PathRedactor.Redact($"外部导入批次 JSON 解析失败: {ex.Message}");
            return false;
        }

        if (parsedBatches == null || parsedBatches.Count == 0)
        {
            return true;
        }

        string stagingRoot = GetStagingRoot();
        var validated = new List<ImportBatchPayload>(parsedBatches.Count);
        foreach (ImportBatchPayload candidate in parsedBatches)
        {
            bool valid;
            string err;
            try
            {
                valid = ValidateExternalBatch(candidate, stagingRoot, out ImportBatchPayload? cleanBatch, out err, out _);
                if (valid && cleanBatch != null)
                {
                    validated.Add(cleanBatch);
                    continue;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                LastError = PathRedactor.Redact($"读取待导入批次文件失败（稍后重试）: {ex.Message}");
                return false;
            }
            LastError = PathRedactor.Redact(err);
            return false;
        }

        lock (QueueLock)
        {
            PendingImportsIndex index;
            try
            {
                index = ReadIndexUnsafe(stagingRoot);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                LastError = PathRedactor.Redact($"读取暂存队列索引失败（暂未覆写原索引）: {ex.Message}");
                return false;
            }
            if (!TryCheckQueueBatchQuotaUnsafe(stagingRoot, index, validated, out _, out string quotaErr))
            {
                LastError = quotaErr;
                return false;
            }
            foreach (ImportBatchPayload cleanBatch in validated)
            {
                UpsertBatch(index, cleanBatch);
            }
            if (!TryWriteIndexUnsafe(stagingRoot, index, out string writeErr))
            {
                LastError = writeErr;
                return false;
            }
            MarkRootBaselineDirtyUnsafe(stagingRoot);
        }

        return true;
    }

    public bool AckImportBatch(string batchId)
    {
        LastError = "";
        if (!TryValidateBatchId(batchId, out string safeBatchId, out string idErr))
        {
            LastError = idErr;
            return false;
        }

        string stagingRoot = GetStagingRoot();
        string batchDir = Path.GetFullPath(Path.Combine(stagingRoot, safeBatchId));
        if (!IsPathInsideDirectory(batchDir, stagingRoot))
        {
            LastError = "批次目录越界，拒绝清理";
            return false;
        }

        lock (QueueLock)
        {
            PendingImportsIndex index;
            try
            {
                index = ReadIndexUnsafe(stagingRoot);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                LastError = PathRedactor.Redact($"读取暂存队列索引失败，已取消确认清理: {ex.Message}");
                return false;
            }
            index.Batches.RemoveAll(b => string.Equals(b.BatchId, safeBatchId, StringComparison.Ordinal));
            if (Directory.Exists(stagingRoot) || index.Batches.Count > 0)
            {
                if (!TryWriteIndexUnsafe(stagingRoot, index, out string writeErr))
                {
                    LastError = writeErr;
                    return false;
                }
            }

            if (Directory.Exists(batchDir))
            {
                TryDeleteDirectory(batchDir);
            }
            FileSha256Cache.RemoveByDirectoryPrefix(batchDir);
            MarkRootBaselineDirtyUnsafe(stagingRoot);
        }

        return true;
    }

    public int CleanupOrphanStagingDirs(int maxAgeHours = DefaultOrphanMaxAgeHours)
    {
        LastError = "";
        string stagingRoot = GetStagingRoot();
        if (!Directory.Exists(stagingRoot))
        {
            return 0;
        }

        int removedCount = 0;
        DateTime cutoffUtc = maxAgeHours <= 0
            ? DateTime.MaxValue
            : DateTime.UtcNow - TimeSpan.FromHours(maxAgeHours);

        HashSet<string> activeIds;
        lock (QueueLock)
        {
            PendingImportsIndex index;
            try
            {
                index = ReadIndexUnsafe(stagingRoot);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                LastError = PathRedactor.Redact($"读取暂存队列索引失败，跳过本次孤儿目录清理: {ex.Message}");
                return 0;
            }
            activeIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (ImportBatchPayload batch in index.Batches)
            {
                if (!string.IsNullOrEmpty(batch.BatchId))
                {
                    activeIds.Add(batch.BatchId);
                }
            }

            RootLedgerState ledger = GetRootLedgerUnsafe(stagingRoot);
            foreach (string leasedBatchId in ledger.ActiveLeases.Keys)
            {
                activeIds.Add(leasedBatchId);
            }
        }

        var candidateDirs = new List<(string DirName, string FullPath)>();
        try
        {
            foreach (string subDir in Directory.EnumerateDirectories(stagingRoot))
            {
                string dirName = Path.GetFileName(subDir);
                if (activeIds.Contains(dirName))
                {
                    continue;
                }
                if (!IsPathInsideDirectory(subDir, stagingRoot))
                {
                    continue;
                }

                try
                {
                    var info = new DirectoryInfo(subDir);
                    DateTime stamp = GetDirectoryLatestWriteTimeUtc(info);
                    if (maxAgeHours <= 0 || stamp <= cutoffUtc)
                    {
                        candidateDirs.Add((dirName, subDir));
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Best-effort cleanup; active handles on another platform thread are skipped safely.
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LastError = PathRedactor.Redact($"枚举暂存孤儿目录失败: {ex.Message}");
        }

        var confirmedDirs = new List<(string DirName, string FullPath)>();
        if (candidateDirs.Count > 0)
        {
            lock (QueueLock)
            {
                PendingImportsIndex? latestIndex = null;
                try
                {
                    latestIndex = ReadIndexUnsafe(stagingRoot);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    LastError = PathRedactor.Redact($"读取暂存队列索引失败，跳过本次孤儿目录清理: {ex.Message}");
                    return 0;
                }

                var latestActive = new HashSet<string>(StringComparer.Ordinal);
                foreach (ImportBatchPayload batch in latestIndex.Batches)
                {
                    if (!string.IsNullOrEmpty(batch.BatchId))
                    {
                        latestActive.Add(batch.BatchId);
                    }
                }
                RootLedgerState ledger = GetRootLedgerUnsafe(stagingRoot);
                foreach (string leasedBatchId in ledger.ActiveLeases.Keys)
                {
                    latestActive.Add(leasedBatchId);
                }
                foreach ((string dirName, string fullPath) in candidateDirs)
                {
                    if (!latestActive.Contains(dirName) && ledger.DeletingBatchIds.Add(dirName))
                    {
                        confirmedDirs.Add((dirName, fullPath));
                    }
                }
            }
        }

        try
        {
            foreach ((_, string fullPath) in confirmedDirs)
            {
                try
                {
                    if (Directory.Exists(fullPath))
                    {
                        new DirectoryInfo(fullPath).Delete(recursive: true);
                        FileSha256Cache.RemoveByDirectoryPrefix(fullPath);
                        removedCount++;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Best-effort cleanup; active handles on another platform thread are skipped safely.
                }
            }
        }
        finally
        {
            if (confirmedDirs.Count > 0)
            {
                lock (QueueLock)
                {
                    RootLedgerState ledger = GetRootLedgerUnsafe(stagingRoot);
                    foreach ((string dirName, _) in confirmedDirs)
                    {
                        ledger.DeletingBatchIds.Remove(dirName);
                    }
                    if (removedCount > 0)
                    {
                        ledger.BaselineDirty = true;
                    }
                }
            }
        }

        try
        {
            foreach (string filePath in Directory.EnumerateFiles(stagingRoot))
            {
                string name = Path.GetFileName(filePath);
                if (string.Equals(name, IndexFileName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (!name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                try
                {
                    var info = new FileInfo(filePath);
                    if (maxAgeHours <= 0 || info.LastWriteTimeUtc <= cutoffUtc)
                    {
                        info.Delete();
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (string.IsNullOrEmpty(LastError))
            {
                LastError = PathRedactor.Redact($"枚举暂存临时文件失败: {ex.Message}");
            }
        }

        return removedCount;
    }

    public Godot.Collections.Dictionary StageBytes(
        string batchId,
        string source,
        string rawFileName,
        byte[] data,
        string declaredMime = "application/octet-stream")
    {
        LastError = "";
        if (data == null)
        {
            LastError = "待写入字节数组为空";
            return new Godot.Collections.Dictionary { ["ok"] = false, ["error"] = LastError };
        }

        if (!TryValidateBatchId(batchId, out string safeBatchId, out string idErr))
        {
            LastError = idErr;
            return new Godot.Collections.Dictionary { ["ok"] = false, ["error"] = LastError };
        }

        string cleanSource = string.IsNullOrWhiteSpace(source) ? "local_stage" : source.Trim();
        string stagingRoot = GetStagingRoot();
        string batchDir = Path.GetFullPath(Path.Combine(stagingRoot, safeBatchId));
        bool createdBatchDir = !Directory.Exists(batchDir);
        StagingBatchLease? batchLease = null;

        lock (QueueLock)
        {
            PendingImportsIndex index;
            try
            {
                index = ReadIndexUnsafe(stagingRoot);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                LastError = PathRedactor.Redact($"读取暂存队列索引失败: {ex.Message}");
                return new Godot.Collections.Dictionary { ["ok"] = false, ["error"] = LastError };
            }
            ImportBatchPayload? existingBatch = index.Batches.Find(b =>
                string.Equals(b.BatchId, safeBatchId, StringComparison.Ordinal));
            RootLedgerState ledger = GetRootLedgerUnsafe(stagingRoot);
            int activeNewLeases = CountActiveUncommittedNewLeasesUnsafe(ledger, index, safeBatchId);
            if (existingBatch == null && index.Batches.Count + activeNewLeases >= MaxPendingBatches)
            {
                LastError = $"待处理导入批次数量已达上限（最多 {MaxPendingBatches} 批），请先处理或清理暂存队列";
                return new Godot.Collections.Dictionary { ["ok"] = false, ["error"] = LastError };
            }
            if (existingBatch != null && existingBatch.Files.Count >= MaxFilesPerBatch)
            {
                LastError = $"单批次最多允许 {MaxFilesPerBatch} 个文件";
                return new Godot.Collections.Dictionary { ["ok"] = false, ["error"] = LastError };
            }
            long maxTotalBytes = GetEffectiveMaxTotalStagingBytes();
            long usedStagingBytes = GetTotalUsedBytesWithLeasesUnsafe(stagingRoot, index, ledger);
            if (usedStagingBytes >= maxTotalBytes || data.LongLength > maxTotalBytes - usedStagingBytes)
            {
                LastError = $"导入暂存区总容量已达上限（{maxTotalBytes / (1024L * 1024L)} MiB），请先处理或清理暂存队列";
                return new Godot.Collections.Dictionary { ["ok"] = false, ["error"] = LastError };
            }
            if (!TryAcquireOrAttachLeaseUnsafe(stagingRoot, safeBatchId, expectedBytes: 0, out _, out StagingOperationResult leaseErr))
            {
                LastError = leaseErr.Error;
                return new Godot.Collections.Dictionary { ["ok"] = false, ["error"] = LastError };
            }
            batchLease = new StagingBatchLease(stagingRoot, safeBatchId);
        }

        try
        {
            ImportBatchFilePayload stagedFile;
            using (var ms = new MemoryStream(data, writable: false))
            {
                StagingOperationResult stageRes = StageStreamWithResult(
                    ms,
                    stagingRoot,
                    safeBatchId,
                    rawFileName,
                    declaredMime,
                    data.LongLength);
                if (!stageRes.Ok || stageRes.StagedFile == null)
                {
                    LastError = stageRes.Error;
                    return new Godot.Collections.Dictionary { ["ok"] = false, ["error"] = stageRes.Error };
                }
                stagedFile = stageRes.StagedFile;
            }

            string commitErr = "";
            lock (QueueLock)
            {
                PendingImportsIndex index;
                try
                {
                    index = ReadIndexUnsafe(stagingRoot);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    commitErr = PathRedactor.Redact($"读取暂存队列索引失败: {ex.Message}");
                    index = null!;
                }

                if (string.IsNullOrEmpty(commitErr))
                {
                    ImportBatchPayload? existingBatch = index.Batches.Find(b =>
                        string.Equals(b.BatchId, safeBatchId, StringComparison.Ordinal));
                    RootLedgerState ledger = GetRootLedgerUnsafe(stagingRoot);
                    int activeNewLeases = CountActiveUncommittedNewLeasesUnsafe(ledger, index, safeBatchId);
                    if (existingBatch == null && index.Batches.Count + activeNewLeases >= MaxPendingBatches)
                    {
                        commitErr = $"待处理导入批次数量已达上限（最多 {MaxPendingBatches} 批），请先处理或清理暂存队列";
                    }
                    else if (existingBatch != null && existingBatch.Files.Count >= MaxFilesPerBatch)
                    {
                        commitErr = $"单批次最多允许 {MaxFilesPerBatch} 个文件";
                    }
                    else
                    {
                        if (existingBatch == null)
                        {
                            existingBatch = new ImportBatchPayload
                            {
                                SchemaVersion = CurrentSchemaVersion,
                                BatchId = safeBatchId,
                                Source = cleanSource,
                                TimestampUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                            };
                            index.Batches.Add(existingBatch);
                        }

                        existingBatch.Files.Add(stagedFile);
                        if (!TryWriteIndexUnsafe(stagingRoot, index, out string writeErr))
                        {
                            commitErr = writeErr;
                        }
                        else
                        {
                            if (ledger.ActiveLeases.TryGetValue(safeBatchId, out BatchLeaseState? leaseState))
                            {
                                leaseState.Committed = true;
                                leaseState.PreExistingBatchBytes = SumBatchBytes(existingBatch);
                                leaseState.StagedBytes = Math.Max(0L, leaseState.StagedBytes - stagedFile.SizeBytes);
                            }
                            ledger.BaselineDirty = true;
                        }
                    }
                }
            }

            if (!string.IsNullOrEmpty(commitErr))
            {
                lock (QueueLock)
                {
                    RootLedgerState ledger = GetRootLedgerUnsafe(stagingRoot);
                    if (ledger.ActiveLeases.TryGetValue(safeBatchId, out BatchLeaseState? leaseState))
                    {
                        leaseState.StagedBytes = Math.Max(0L, leaseState.StagedBytes - stagedFile.SizeBytes);
                    }
                }
                TryDeleteFile(stagedFile.StagingPath);
                if (createdBatchDir)
                {
                    CleanupEmptyDir(batchDir);
                }
                LastError = commitErr;
                return new Godot.Collections.Dictionary { ["ok"] = false, ["error"] = commitErr };
            }

            return new Godot.Collections.Dictionary
            {
                ["ok"] = true,
                ["batch_id"] = safeBatchId,
                ["staging_path"] = stagedFile.StagingPath,
                ["display_name"] = stagedFile.DisplayName,
                ["detected_magic"] = stagedFile.DetectedMagic,
                ["size_bytes"] = stagedFile.SizeBytes,
                ["sha256"] = stagedFile.Sha256,
                ["error"] = "",
            };
        }
        finally
        {
            batchLease?.Dispose();
        }
    }

    public bool EnqueueBatch(ImportBatchPayload batch)
    {
        StagingOperationResult res = EnqueueBatchWithResult(batch, GetStagingRoot());
        LastError = res.Ok ? "" : res.Error;
        return res.Ok;
    }

    internal bool EnqueueBatchAtRoot(ImportBatchPayload batch, string stagingRoot)
    {
        StagingOperationResult res = EnqueueBatchWithResult(batch, stagingRoot);
        LastError = res.Ok ? "" : res.Error;
        return res.Ok;
    }

    public StagingOperationResult EnqueueBatchWithResult(ImportBatchPayload batch, string? stagingRootOverride = null)
    {
        string stagingRoot = string.IsNullOrWhiteSpace(stagingRootOverride)
            ? GetStagingRoot()
            : Path.GetFullPath(stagingRootOverride);
        return EnqueueBatchCore(batch, stagingRoot);
    }

    private static StagingOperationResult EnqueueBatchCore(ImportBatchPayload? batch, string stagingRoot)
    {
        if (batch == null)
        {
            return new StagingOperationResult(false, StagingFailureKind.InvalidInput, "导入批次为空");
        }
        if (!TryValidateBatchId(batch.BatchId, out string safeBatchId, out string idErr))
        {
            return new StagingOperationResult(false, StagingFailureKind.InvalidInput, idErr);
        }
        if (batch.Files == null || batch.Files.Count == 0 || batch.Files.Count > MaxFilesPerBatch)
        {
            return new StagingOperationResult(
                false,
                StagingFailureKind.InvalidInput,
                $"批次文件数量无效（允许 1..{MaxFilesPerBatch}，实际 {batch.Files?.Count ?? 0}）");
        }

        batch.SchemaVersion = CurrentSchemaVersion;
        batch.BatchId = safeBatchId;
        if (batch.TimestampUtcMs <= 0)
        {
            batch.TimestampUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        }

        lock (QueueLock)
        {
            PendingImportsIndex index;
            try
            {
                index = ReadIndexUnsafe(stagingRoot);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return new StagingOperationResult(
                    false,
                    StagingFailureKind.IoError,
                    PathRedactor.Redact($"读取暂存队列索引失败: {ex.Message}"));
            }
            if (!TryCheckQueueBatchQuotaUnsafe(stagingRoot, index, new[] { batch }, out StagingFailureKind quotaKind, out string quotaErr))
            {
                return new StagingOperationResult(false, quotaKind, quotaErr);
            }
            UpsertBatch(index, batch);
            if (!TryWriteIndexUnsafe(stagingRoot, index, out string writeErr))
            {
                return new StagingOperationResult(false, StagingFailureKind.IoError, writeErr);
            }

            RootLedgerState ledger = GetRootLedgerUnsafe(stagingRoot);
            if (ledger.ActiveLeases.TryGetValue(safeBatchId, out BatchLeaseState? lease))
            {
                lease.Committed = true;
                lease.PreExistingBatchBytes = Math.Max(lease.PreExistingBatchBytes, SumBatchBytes(batch));
                lease.StagedBytes = 0;
            }
            ledger.BaselineDirty = true;
        }
        return new StagingOperationResult(true, StagingFailureKind.None, "");
    }

    internal static StagingOperationResult TryAcquireBatchLease(
        string stagingRoot,
        string batchId,
        out StagingBatchLease? lease)
    {
        lease = null;
        if (string.IsNullOrWhiteSpace(stagingRoot))
        {
            return new StagingOperationResult(false, StagingFailureKind.InvalidInput, "Staging 根目录不能为空");
        }
        if (!TryValidateBatchId(batchId, out string safeBatchId, out string idErr))
        {
            return new StagingOperationResult(false, StagingFailureKind.InvalidInput, idErr);
        }

        string canonicalRoot = Path.GetFullPath(stagingRoot);
        if (!IsPathInsideDirectory(Path.GetFullPath(Path.Combine(canonicalRoot, safeBatchId)), canonicalRoot))
        {
            return new StagingOperationResult(false, StagingFailureKind.InvalidInput, "批次目录路径越界");
        }

        lock (QueueLock)
        {
            if (!TryAcquireOrAttachLeaseUnsafe(canonicalRoot, safeBatchId, expectedBytes: -1, out _, out StagingOperationResult err))
            {
                return err;
            }
            lease = new StagingBatchLease(canonicalRoot, safeBatchId);
            return new StagingOperationResult(true, StagingFailureKind.None, "");
        }
    }

    public static bool StageStream(
        Stream sourceStream,
        string stagingRoot,
        string batchId,
        string rawFileName,
        string declaredMime,
        long expectedBytes,
        out ImportBatchFilePayload? stagedFile,
        out string error)
    {
        StagingOperationResult res = StageStreamWithResult(
            sourceStream,
            stagingRoot,
            batchId,
            rawFileName,
            declaredMime,
            expectedBytes);
        stagedFile = res.StagedFile;
        error = res.Ok ? "" : res.Error;
        return res.Ok;
    }

    public static StagingOperationResult StageStreamWithResult(
        Stream sourceStream,
        string stagingRoot,
        string batchId,
        string rawFileName,
        string declaredMime,
        long expectedBytes,
        long maxZipBytesOverride = 0)
    {
        if (!TryPrepareStageStream(
            sourceStream,
            stagingRoot,
            batchId,
            rawFileName,
            expectedBytes,
            maxZipBytesOverride,
            out StageStreamContext? ctx,
            out StagingOperationResult prepFailure) || ctx == null)
        {
            return prepFailure;
        }

        byte[] buffer = new byte[StreamCopyBufferBytes];
        byte[] headBuf = new byte[MagicHeadBufferBytes];
        int headLen = 0;
        long totalWritten = 0;
        long nextDiskCheckAt = DiskRecheckIntervalBytes;
        long maxAllowedBytes = MaxRegularFileBytes;
        bool limitEvaluated = false;
        bool createdByThisCall = false;
        StagingFailureKind failureKind = StagingFailureKind.IoError;

        try
        {
            using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using (var fs = new FileStream(ctx.TargetPath, FileMode.CreateNew, System.IO.FileAccess.Write, FileShare.None))
            {
                createdByThisCall = true;
                while (true)
                {
                    int read = sourceStream.Read(buffer, 0, buffer.Length);
                    if (read <= 0)
                    {
                        break;
                    }

                    if (headLen < MagicHeadBufferBytes)
                    {
                        int toHead = Math.Min(read, MagicHeadBufferBytes - headLen);
                        Buffer.BlockCopy(buffer, 0, headBuf, headLen, toHead);
                        headLen += toHead;
                    }

                    if (!limitEvaluated && headLen >= 4)
                    {
                        maxAllowedBytes = IsZipMagic(headBuf.AsSpan(0, headLen))
                            ? ctx.EffectiveMaxZipBytes
                            : MaxRegularFileBytes;
                        limitEvaluated = true;
                    }

                    if (totalWritten + read > maxAllowedBytes)
                    {
                        failureKind = StagingFailureKind.FileTooLarge;
                        throw new InvalidDataException(
                            maxAllowedBytes == ctx.EffectiveMaxZipBytes
                                ? $"ZIP 文件超过 {ctx.EffectiveMaxZipBytes / (1024 * 1024)} MiB 上限"
                                : $"文件超过 {MaxRegularFileBytes / (1024 * 1024)} MiB 上限");
                    }

                    if (totalWritten + read > ctx.ReservedByStream)
                    {
                        long minNeeded = (totalWritten + read) - ctx.ReservedByStream;
                        if (!TryReserveStreamBytes(ctx, minNeeded, out StagingOperationResult quotaErr))
                        {
                            failureKind = quotaErr.FailureKind;
                            throw new InvalidDataException(quotaErr.Error);
                        }
                    }

                    if (totalWritten + read >= nextDiskCheckAt)
                    {
                        long remainingExpected = expectedBytes > totalWritten
                            ? expectedBytes - totalWritten
                            : read;
                        if (!TryCheckDiskSpace(ctx.CanonicalRoot, remainingExpected, out _, out string spaceErr, ctx.FloorBytes))
                        {
                            failureKind = StagingFailureKind.InsufficientDiskSpace;
                            throw new IOException(spaceErr);
                        }
                        nextDiskCheckAt = totalWritten + read + DiskRecheckIntervalBytes;
                    }

                    fs.Write(buffer, 0, read);
                    sha256.AppendData(buffer, 0, read);
                    totalWritten += read;
                }

                fs.Flush(flushToDisk: true);
            }

            if (totalWritten <= 0)
            {
                RollbackFailedStageStream(ctx, createdByThisCall);
                return new StagingOperationResult(false, StagingFailureKind.InvalidInput, "文件内容为空（0 字节）");
            }

            FinalizeSuccessfulStageStream(ctx, totalWritten);
            string sha256Hex = Convert.ToHexString(sha256.GetHashAndReset()).ToLowerInvariant();
            string detectedMagic = DetectMagic(headBuf.AsSpan(0, headLen), ctx.SafeName);
            string mime = string.IsNullOrWhiteSpace(declaredMime) ? "application/octet-stream" : declaredMime.Trim();

            var stagedFile = new ImportBatchFilePayload
            {
                StagingPath = ctx.TargetPath,
                DisplayName = ctx.SafeName,
                DeclaredMime = mime,
                DetectedMagic = detectedMagic,
                SizeBytes = totalWritten,
                Sha256 = sha256Hex,
            };
            return new StagingOperationResult(true, StagingFailureKind.None, "", stagedFile, ctx.TargetPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            RollbackFailedStageStream(ctx, createdByThisCall);
            return new StagingOperationResult(false, failureKind, PathRedactor.Redact(ex.Message));
        }
    }

    public static async Task<(bool Ok, ImportBatchFilePayload? StagedFile, string Error)> StageStreamAsync(
        Stream sourceStream,
        string stagingRoot,
        string batchId,
        string rawFileName,
        string declaredMime,
        long expectedBytes,
        CancellationToken ct,
        TimeSpan idleReadTimeout,
        long maxZipBytesOverride = 0)
    {
        StagingOperationResult res = await StageStreamAsyncWithResult(
            sourceStream,
            stagingRoot,
            batchId,
            rawFileName,
            declaredMime,
            expectedBytes,
            ct,
            idleReadTimeout,
            maxZipBytesOverride).ConfigureAwait(false);
        return (res.Ok, res.StagedFile, res.Ok ? "" : res.Error);
    }

    public static async Task<StagingOperationResult> StageStreamAsyncWithResult(
        Stream sourceStream,
        string stagingRoot,
        string batchId,
        string rawFileName,
        string declaredMime,
        long expectedBytes,
        CancellationToken ct,
        TimeSpan idleReadTimeout,
        long maxZipBytesOverride = 0)
    {
        if (idleReadTimeout <= TimeSpan.Zero)
            idleReadTimeout = TimeSpan.FromSeconds(15);

        if (!TryPrepareStageStream(
            sourceStream,
            stagingRoot,
            batchId,
            rawFileName,
            expectedBytes,
            maxZipBytesOverride,
            out StageStreamContext? ctx,
            out StagingOperationResult prepFailure) || ctx == null)
        {
            return prepFailure;
        }

        byte[] buffer = new byte[StreamCopyBufferBytes];
        byte[] headBuf = new byte[MagicHeadBufferBytes];
        int headLen = 0;
        long totalWritten = 0;
        long nextDiskCheckAt = DiskRecheckIntervalBytes;
        long maxAllowedBytes = MaxRegularFileBytes;
        bool limitEvaluated = false;
        bool createdByThisCall = false;
        StagingFailureKind failureKind = StagingFailureKind.IoError;

        try
        {
            using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var fs = new FileStream(
                ctx.TargetPath,
                FileMode.CreateNew,
                System.IO.FileAccess.Write,
                FileShare.None,
                StreamCopyBufferBytes,
                useAsync: true))
            {
                createdByThisCall = true;
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    int read;
                    using (var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                    {
                        readCts.CancelAfter(idleReadTimeout);
                        try
                        {
                            read = await sourceStream.ReadAsync(buffer.AsMemory(0, buffer.Length), readCts.Token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                        {
                            throw new IOException("读取数据超时，连接已中断");
                        }
                    }

                    if (read <= 0)
                        break;

                    if (headLen < MagicHeadBufferBytes)
                    {
                        int toHead = Math.Min(read, MagicHeadBufferBytes - headLen);
                        Buffer.BlockCopy(buffer, 0, headBuf, headLen, toHead);
                        headLen += toHead;
                    }

                    if (!limitEvaluated && headLen >= 4)
                    {
                        maxAllowedBytes = IsZipMagic(headBuf.AsSpan(0, headLen))
                            ? ctx.EffectiveMaxZipBytes
                            : MaxRegularFileBytes;
                        limitEvaluated = true;
                    }

                    if (totalWritten + read > maxAllowedBytes)
                    {
                        failureKind = StagingFailureKind.FileTooLarge;
                        throw new InvalidDataException(
                            maxAllowedBytes == ctx.EffectiveMaxZipBytes
                                ? $"ZIP 文件超过 {ctx.EffectiveMaxZipBytes / (1024 * 1024)} MiB 上限"
                                : $"文件超过 {MaxRegularFileBytes / (1024 * 1024)} MiB 上限");
                    }

                    if (totalWritten + read > ctx.ReservedByStream)
                    {
                        long minNeeded = (totalWritten + read) - ctx.ReservedByStream;
                        if (!TryReserveStreamBytes(ctx, minNeeded, out StagingOperationResult quotaErr))
                        {
                            failureKind = quotaErr.FailureKind;
                            throw new InvalidDataException(quotaErr.Error);
                        }
                    }

                    if (totalWritten + read >= nextDiskCheckAt)
                    {
                        long remainingExpected = expectedBytes > totalWritten
                            ? expectedBytes - totalWritten
                            : read;
                        if (!TryCheckDiskSpace(ctx.CanonicalRoot, remainingExpected, out _, out string spaceErr, ctx.FloorBytes))
                        {
                            failureKind = StagingFailureKind.InsufficientDiskSpace;
                            throw new IOException(spaceErr);
                        }
                        nextDiskCheckAt = totalWritten + read + DiskRecheckIntervalBytes;
                    }

                    await fs.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    sha256.AppendData(buffer, 0, read);
                    totalWritten += read;
                }

                await fs.FlushAsync(ct).ConfigureAwait(false);
                fs.Flush(flushToDisk: true);
            }

            if (totalWritten <= 0)
            {
                RollbackFailedStageStream(ctx, createdByThisCall);
                return new StagingOperationResult(false, StagingFailureKind.InvalidInput, "文件内容为空（0 字节）");
            }

            FinalizeSuccessfulStageStream(ctx, totalWritten);
            string sha256Hex = Convert.ToHexString(sha256.GetHashAndReset()).ToLowerInvariant();
            string detectedMagic = DetectMagic(headBuf.AsSpan(0, headLen), ctx.SafeName);
            string mime = string.IsNullOrWhiteSpace(declaredMime) ? "application/octet-stream" : declaredMime.Trim();

            var stagedFile = new ImportBatchFilePayload
            {
                StagingPath = ctx.TargetPath,
                DisplayName = ctx.SafeName,
                DeclaredMime = mime,
                DetectedMagic = detectedMagic,
                SizeBytes = totalWritten,
                Sha256 = sha256Hex,
            };
            return new StagingOperationResult(true, StagingFailureKind.None, "", stagedFile, ctx.TargetPath);
        }
        catch (OperationCanceledException)
        {
            RollbackFailedStageStream(ctx, createdByThisCall);
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ObjectDisposedException)
        {
            RollbackFailedStageStream(ctx, createdByThisCall);
            return new StagingOperationResult(false, failureKind, PathRedactor.Redact(ex.Message));
        }
    }

    private sealed class StageStreamContext
    {
        public string CanonicalRoot = "";
        public string SafeBatchId = "";
        public string SafeName = "";
        public string BatchDir = "";
        public string TargetPath = "";
        public bool CreatedBatchDir;
        public long EffectiveMaxZipBytes;
        public long FloorBytes;
        public long ReservedByStream;
        public StagingBatchLease? Lease;
    }

    private static bool TryPrepareStageStream(
        Stream sourceStream,
        string stagingRoot,
        string batchId,
        string rawFileName,
        long expectedBytes,
        long maxZipBytesOverride,
        out StageStreamContext? context,
        out StagingOperationResult failure)
    {
        context = null;
        failure = default;

        if (sourceStream == null || !sourceStream.CanRead)
        {
            failure = new StagingOperationResult(false, StagingFailureKind.InvalidInput, "输入流不可读");
            return false;
        }
        if (string.IsNullOrWhiteSpace(stagingRoot))
        {
            failure = new StagingOperationResult(false, StagingFailureKind.InvalidInput, "Staging 根目录不能为空");
            return false;
        }
        if (!TryValidateBatchId(batchId, out string safeBatchId, out string idErr))
        {
            failure = new StagingOperationResult(false, StagingFailureKind.InvalidInput, idErr);
            return false;
        }
        if (!TrySanitizeFileName(rawFileName, out string safeName, out string nameErr))
        {
            failure = new StagingOperationResult(false, StagingFailureKind.InvalidInput, nameErr);
            return false;
        }

        long effectiveMaxZipBytes = (maxZipBytesOverride > 0 && maxZipBytesOverride < MaxZipFileBytes)
            ? maxZipBytesOverride
            : MaxZipFileBytes;

        string canonicalRoot = Path.GetFullPath(stagingRoot);
        try
        {
            Directory.CreateDirectory(canonicalRoot);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            failure = new StagingOperationResult(false, StagingFailureKind.IoError, PathRedactor.Redact(ex.Message));
            return false;
        }

        string batchDir = Path.GetFullPath(Path.Combine(canonicalRoot, safeBatchId));
        if (!IsPathInsideDirectory(batchDir, canonicalRoot))
        {
            failure = new StagingOperationResult(false, StagingFailureKind.InvalidInput, "批次目录路径越界");
            return false;
        }

        if (expectedBytes > effectiveMaxZipBytes)
        {
            failure = new StagingOperationResult(
                false,
                StagingFailureKind.FileTooLarge,
                $"文件超过 {effectiveMaxZipBytes / (1024 * 1024)} MiB 上限");
            return false;
        }

        long floorBytes = expectedBytes <= 0 ? UnknownLengthDiskFloorBytes : MinimumDiskHeadroomBytes;
        long spaceCheckBytes = expectedBytes > 0 ? expectedBytes : 0L;
        if (!TryCheckDiskSpace(canonicalRoot, spaceCheckBytes, out _, out string initSpaceErr, floorBytes))
        {
            failure = new StagingOperationResult(false, StagingFailureKind.InsufficientDiskSpace, initSpaceErr);
            return false;
        }

        StagingBatchLease? lease = null;
        long initialReserved = 0;
        lock (QueueLock)
        {
            if (!TryAcquireOrAttachLeaseUnsafe(canonicalRoot, safeBatchId, expectedBytes, out long granted, out StagingOperationResult quotaErr))
            {
                failure = quotaErr;
                return false;
            }
            initialReserved = granted;
            lease = new StagingBatchLease(canonicalRoot, safeBatchId);
        }

        if (HasReparsePointInsideRoot(canonicalRoot, batchDir))
        {
            ReleaseStreamReservationAndLease(canonicalRoot, safeBatchId, initialReserved, lease);
            failure = new StagingOperationResult(false, StagingFailureKind.InvalidInput, "拒绝指向符号链接或重解析点的暂存目录");
            return false;
        }

        bool createdBatchDir = !Directory.Exists(batchDir);
        try
        {
            Directory.CreateDirectory(batchDir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ReleaseStreamReservationAndLease(canonicalRoot, safeBatchId, initialReserved, lease);
            failure = new StagingOperationResult(false, StagingFailureKind.IoError, PathRedactor.Redact(ex.Message));
            return false;
        }

        string canonicalBatchDir = ResolveCanonicalPath(batchDir);
        if (HasReparsePointInsideRoot(canonicalRoot, batchDir) || !IsPathInsideDirectory(canonicalBatchDir, canonicalRoot))
        {
            if (createdBatchDir) CleanupEmptyDir(batchDir);
            ReleaseStreamReservationAndLease(canonicalRoot, safeBatchId, initialReserved, lease);
            failure = new StagingOperationResult(false, StagingFailureKind.InvalidInput, "暂存批次目录路径越界或包含符号链接");
            return false;
        }

        string targetPath = ResolveUniqueTargetPath(batchDir, safeName);
        if (!IsPathInsideDirectory(targetPath, batchDir))
        {
            if (createdBatchDir) CleanupEmptyDir(batchDir);
            ReleaseStreamReservationAndLease(canonicalRoot, safeBatchId, initialReserved, lease);
            failure = new StagingOperationResult(false, StagingFailureKind.InvalidInput, "目标文件路径越界");
            return false;
        }

        context = new StageStreamContext
        {
            CanonicalRoot = canonicalRoot,
            SafeBatchId = safeBatchId,
            SafeName = safeName,
            BatchDir = batchDir,
            TargetPath = targetPath,
            CreatedBatchDir = createdBatchDir,
            EffectiveMaxZipBytes = effectiveMaxZipBytes,
            FloorBytes = floorBytes,
            ReservedByStream = initialReserved,
            Lease = lease,
        };
        return true;
    }

    private static bool TryReserveStreamBytes(StageStreamContext ctx, long minNeeded, out StagingOperationResult failure)
    {
        failure = default;
        if (minNeeded <= 0)
        {
            return true;
        }

        lock (QueueLock)
        {
            long maxTotalBytes = GetEffectiveMaxTotalStagingBytes();
            RootLedgerState ledger = GetRootLedgerUnsafe(ctx.CanonicalRoot);
            if (!ledger.ActiveLeases.TryGetValue(ctx.SafeBatchId, out BatchLeaseState? leaseState))
            {
                failure = new StagingOperationResult(false, StagingFailureKind.IoError, "暂存批次租约已失效");
                return false;
            }

            PendingImportsIndex index;
            try
            {
                index = ReadIndexUnsafe(ctx.CanonicalRoot);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failure = new StagingOperationResult(
                    false,
                    StagingFailureKind.IoError,
                    PathRedactor.Redact($"读取暂存队列索引失败: {ex.Message}"));
                return false;
            }

            long used = GetTotalUsedBytesWithLeasesUnsafe(ctx.CanonicalRoot, index, ledger);
            long available = Math.Max(0L, maxTotalBytes - used);
            if (available < minNeeded)
            {
                failure = new StagingOperationResult(
                    false,
                    StagingFailureKind.TotalQuotaExceeded,
                    $"导入暂存区总容量已达上限（{maxTotalBytes / (1024L * 1024L)} MiB），请先处理或清理暂存队列");
                return false;
            }

            long desired = Math.Max(minNeeded, ReservationQuantumBytes);
            long grant = Math.Min(available, desired);
            leaseState.ReservedBytes += grant;
            ctx.ReservedByStream += grant;
            return true;
        }
    }

    private static void FinalizeSuccessfulStageStream(StageStreamContext ctx, long totalWritten)
    {
        lock (QueueLock)
        {
            RootLedgerState ledger = GetRootLedgerUnsafe(ctx.CanonicalRoot);
            if (ledger.ActiveLeases.TryGetValue(ctx.SafeBatchId, out BatchLeaseState? state))
            {
                state.ReservedBytes = Math.Max(0L, state.ReservedBytes - ctx.ReservedByStream);
                state.StagedBytes += totalWritten;
            }
            ctx.ReservedByStream = 0;
            ctx.Lease?.Dispose();
            ctx.Lease = null;
        }
    }

    private static void RollbackFailedStageStream(StageStreamContext ctx, bool createdByThisCall)
    {
        if (createdByThisCall)
        {
            TryDeleteFile(ctx.TargetPath);
        }
        if (ctx.CreatedBatchDir)
        {
            CleanupEmptyDir(ctx.BatchDir);
        }
        ReleaseStreamReservationAndLease(ctx.CanonicalRoot, ctx.SafeBatchId, ctx.ReservedByStream, ctx.Lease);
        ctx.ReservedByStream = 0;
        ctx.Lease = null;
    }

    private static void ReleaseStreamReservationAndLease(
        string canonicalRoot,
        string safeBatchId,
        long bytesToRelease,
        StagingBatchLease? lease)
    {
        lock (QueueLock)
        {
            if (bytesToRelease > 0)
            {
                RootLedgerState ledger = GetRootLedgerUnsafe(canonicalRoot);
                if (ledger.ActiveLeases.TryGetValue(safeBatchId, out BatchLeaseState? state))
                {
                    state.ReservedBytes = Math.Max(0L, state.ReservedBytes - bytesToRelease);
                }
            }
            lease?.Dispose();
        }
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

    public static bool IsZipMagic(ReadOnlySpan<byte> headBytes)
    {
        if (headBytes.Length < 4)
        {
            return false;
        }
        if (headBytes[0] != 0x50 || headBytes[1] != 0x4B)
        {
            return false;
        }
        return (headBytes[2] == 0x03 && headBytes[3] == 0x04)
            || (headBytes[2] == 0x05 && headBytes[3] == 0x06)
            || (headBytes[2] == 0x07 && headBytes[3] == 0x08);
    }

    public static string DetectMagic(ReadOnlySpan<byte> headBytes, string? fileName = null)
    {
        if (headBytes.Length == 0)
        {
            return "unknown";
        }

        if (IsZipMagic(headBytes))
        {
            return "zip";
        }

        ReadOnlySpan<byte> trimmed = SkipBomAndWhitespace(headBytes);
        if (trimmed.Length > 0 && (trimmed[0] == (byte)'{' || trimmed[0] == (byte)'['))
        {
            if (LooksLikeValidUtf8Text(trimmed))
            {
                return "json_text";
            }
        }

        if (IsPureBase64OrWhitespace(headBytes))
        {
            if (trimmed.Length >= 2)
            {
                bool startsLikeLzJson = (trimmed[0] == (byte)'N' && trimmed[1] == (byte)'4')
                    || (trimmed.Length >= 3 && trimmed[0] == (byte)'N' && trimmed[1] == (byte)'o' && trimmed[2] == (byte)'b');
                bool hasRpgExt = !string.IsNullOrEmpty(fileName)
                    && fileName.EndsWith(".rpgsave", StringComparison.OrdinalIgnoreCase);
                if (startsLikeLzJson || (hasRpgExt && trimmed.Length >= 4))
                {
                    return "hbox_rpgsave";
                }
            }
            return "unknown";
        }

        if (LooksLikeWolfSav(headBytes))
        {
            return "wolf_sav";
        }

        return "unknown";
    }

    private static bool LooksLikeWolfSav(ReadOnlySpan<byte> head)
    {
        // WOLF .sav obfuscates StartByte (0x19) at offset 0x14 using three MSVC LCG passes seeded by bytes 0, 3, and 9.
        if (head.Length <= 0x14)
        {
            return false;
        }

        int dec20 = head[0x14];
        ReadOnlySpan<byte> seeds = [head[0], head[3], head[9]];
        for (int i = 0; i < seeds.Length; i++)
        {
            uint state = unchecked((uint)seeds[i] * 214013u + 2531011u);
            uint randVal = (state >> 16) & 0x7FFFu;
            dec20 ^= (int)((randVal >> 12) & 0xFFu);
        }
        return dec20 == 0x19;
    }

    private static bool IsPureBase64OrWhitespace(ReadOnlySpan<byte> span)
    {
        bool sawNonWs = false;
        for (int i = 0; i < span.Length; i++)
        {
            byte b = span[i];
            if (b is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
            {
                continue;
            }
            bool isB64 = (b >= (byte)'0' && b <= (byte)'9')
                || (b >= (byte)'A' && b <= (byte)'Z')
                || (b >= (byte)'a' && b <= (byte)'z')
                || b is (byte)'+' or (byte)'/' or (byte)'=' or (byte)'-' or (byte)'_';
            if (!isB64)
            {
                return false;
            }
            sawNonWs = true;
        }
        return sawNonWs;
    }

    private static bool LooksLikeValidUtf8Text(ReadOnlySpan<byte> span)
    {
        for (int i = 0; i < span.Length; i++)
        {
            if (span[i] == 0)
            {
                return false;
            }
        }
        return true;
    }

    private static ReadOnlySpan<byte> SkipBomAndWhitespace(ReadOnlySpan<byte> span)
    {
        int i = 0;
        if (span.Length >= 3 && span[0] == 0xEF && span[1] == 0xBB && span[2] == 0xBF)
        {
            i = 3;
        }
        while (i < span.Length && span[i] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
        {
            i++;
        }
        return span[i..];
    }

    private bool TryLoadValidIndex(out PendingImportsIndex validIndex, out string error)
    {
        validIndex = new PendingImportsIndex { SchemaVersion = CurrentSchemaVersion };
        error = "";
        string stagingRoot = GetStagingRoot();
        List<ImportBatchPayload> snapshotBatches;
        lock (QueueLock)
        {
            PendingImportsIndex raw;
            try
            {
                raw = ReadIndexUnsafe(stagingRoot);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                error = PathRedactor.Redact($"读取暂存队列索引失败: {ex.Message}");
                return false;
            }
            if (raw.Batches.Count == 0)
            {
                validIndex = raw;
                return true;
            }
            snapshotBatches = new List<ImportBatchPayload>(raw.Batches);
        }

        var ready = new PendingImportsIndex { SchemaVersion = CurrentSchemaVersion };
        var invalidSnapshots = new Dictionary<string, ImportBatchPayload>(StringComparer.Ordinal);
        bool pruneNullOrEmptyIds = false;
        string transientDiagnostic = "";
        foreach (ImportBatchPayload batch in snapshotBatches)
        {
            bool ok;
            ImportBatchPayload? validBatch = null;
            string batchErr = "";
            bool transientIoError = false;
            try
            {
                ok = ValidateExternalBatch(batch, stagingRoot, out validBatch, out batchErr, out transientIoError);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ok = false;
                transientIoError = true;
                batchErr = PathRedactor.Redact($"读取暂存批次失败（待下次轮询重试）: {ex.Message}");
            }

            if (ok && validBatch != null)
            {
                ready.Batches.Add(validBatch);
            }
            else if (transientIoError)
            {
                string safeDiag = PathRedactor.Redact(batchErr);
                if (string.IsNullOrEmpty(transientDiagnostic))
                {
                    transientDiagnostic = safeDiag;
                }
                GD.PushWarning($"[ImportStagingQueue] {safeDiag}");
            }
            else
            {
                if (batch == null || string.IsNullOrEmpty(batch.BatchId))
                {
                    pruneNullOrEmptyIds = true;
                }
                else
                {
                    invalidSnapshots[batch.BatchId] = batch;
                }
            }
        }

        if (invalidSnapshots.Count > 0 || pruneNullOrEmptyIds)
        {
            lock (QueueLock)
            {
                try
                {
                    PendingImportsIndex latest = ReadIndexUnsafe(stagingRoot);
                    int removed = latest.Batches.RemoveAll(b =>
                    {
                        if (b == null || string.IsNullOrEmpty(b.BatchId))
                            return pruneNullOrEmptyIds;
                        if (!invalidSnapshots.TryGetValue(b.BatchId, out ImportBatchPayload? snap))
                            return false;
                        return b.TimestampUtcMs == snap.TimestampUtcMs
                            && (b.Files?.Count ?? 0) == (snap.Files?.Count ?? 0);
                    });
                    if (removed > 0)
                    {
                        TryWriteIndexUnsafe(stagingRoot, latest, out _);
                        MarkRootBaselineDirtyUnsafe(stagingRoot);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }
        }

        validIndex = ready;
        error = transientDiagnostic;
        return true;
    }

    private bool ValidateExternalBatch(
        ImportBatchPayload candidate,
        string stagingRoot,
        out ImportBatchPayload? validated,
        out string error,
        out bool transientIoError)
    {
        validated = null;
        error = "";
        transientIoError = false;
        if (candidate == null)
        {
            error = "批次对象为空";
            return false;
        }
        if (!TryValidateBatchId(candidate.BatchId, out string safeBatchId, out error))
        {
            return false;
        }
        if (candidate.Files == null || candidate.Files.Count == 0 || candidate.Files.Count > MaxFilesPerBatch)
        {
            error = $"批次 {safeBatchId} 文件数越界（允许 1..{MaxFilesPerBatch}）";
            return false;
        }

        List<string> allowedRoots = GetAllowedStagingRoots(stagingRoot, candidate.Source);
        var cleanFiles = new List<ImportBatchFilePayload>(candidate.Files.Count);
        foreach (ImportBatchFilePayload file in candidate.Files)
        {
            if (file == null || string.IsNullOrWhiteSpace(file.StagingPath))
            {
                error = "批次文件缺少 staging_path";
                return false;
            }

            string rawName = string.IsNullOrWhiteSpace(file.DisplayName)
                ? Path.GetFileName(file.StagingPath)
                : file.DisplayName;
            if (!TrySanitizeFileName(rawName, out string safeName, out error))
            {
                return false;
            }

            string lexicalFilePath;
            string canonicalFilePath;
            try
            {
                lexicalFilePath = Path.GetFullPath(file.StagingPath);
                canonicalFilePath = ResolveCanonicalPath(lexicalFilePath);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                error = PathRedactor.Redact($"非法路径: {ex.Message}");
                return false;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                transientIoError = true;
                error = PathRedactor.Redact($"暂存文件 {safeName} 路径解析暂时失败（待下次轮询重试）: {ex.Message}");
                return false;
            }

            string? matchedRoot = FindContainingRoot(canonicalFilePath, allowedRoots);
            if (matchedRoot == null)
            {
                error = "staging_path 越界，不在允许的 Staging 目录内";
                return false;
            }

            if (HasReparsePointInsideRoot(matchedRoot, canonicalFilePath))
            {
                error = "拒绝 Staging 目录内的符号链接路径";
                return false;
            }

            string? matchedLexicalRoot = FindContainingRoot(lexicalFilePath, allowedRoots);
            if (matchedLexicalRoot != null && HasReparsePointInsideRoot(matchedLexicalRoot, lexicalFilePath))
            {
                error = "拒绝 Staging 目录内的符号链接路径";
                return false;
            }

            long fileLength;
            string magic;
            string sha;
            try
            {
                if (!File.Exists(canonicalFilePath))
                {
                    error = $"Staging 文件不存在: {safeName}";
                    return false;
                }

                var info = new FileInfo(canonicalFilePath);
                if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    error = "拒绝链接文件进入 Staging 队列";
                    return false;
                }
                fileLength = info.Length;
                if (fileLength <= 0)
                {
                    error = $"Staging 文件为空: {safeName}";
                    return false;
                }

                long lastWriteTicks = info.LastWriteTimeUtc.Ticks;
                if (FileSha256Cache.TryGet(canonicalFilePath, fileLength, lastWriteTicks, out string cachedSha, out string cachedMagic))
                {
                    long cachedLimit = string.Equals(cachedMagic, "zip", StringComparison.Ordinal)
                        ? MaxZipFileBytes
                        : MaxRegularFileBytes;
                    if (fileLength > cachedLimit)
                    {
                        error = $"Staging 文件 {safeName} 超出大小上限";
                        return false;
                    }
                    if (!string.IsNullOrWhiteSpace(file.Sha256)
                        && !string.Equals(file.Sha256.Trim(), cachedSha, StringComparison.OrdinalIgnoreCase))
                    {
                        error = $"Staging 文件 {safeName} 哈希校验不匹配";
                        return false;
                    }
                    magic = cachedMagic;
                    sha = cachedSha;
                }
                else
                {
                    byte[] head = ReadHeadBytes(canonicalFilePath, MagicHeadBufferBytes);
                    long limit = IsZipMagic(head) ? MaxZipFileBytes : MaxRegularFileBytes;
                    if (fileLength > limit)
                    {
                        error = $"Staging 文件 {safeName} 超出大小上限";
                        return false;
                    }

                    magic = DetectMagic(head, safeName);
                    string actualSha = ComputeFileSha256(canonicalFilePath);
                    FileSha256Cache.Set(canonicalFilePath, fileLength, lastWriteTicks, actualSha, magic);
                    if (!string.IsNullOrWhiteSpace(file.Sha256)
                        && !string.Equals(file.Sha256.Trim(), actualSha, StringComparison.OrdinalIgnoreCase))
                    {
                        error = $"Staging 文件 {safeName} 哈希校验不匹配";
                        return false;
                    }
                    sha = actualSha;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                transientIoError = true;
                error = PathRedactor.Redact($"暂存文件 {safeName} 暂时不可读（待下次轮询重试）: {ex.Message}");
                return false;
            }

            cleanFiles.Add(new ImportBatchFilePayload
            {
                StagingPath = canonicalFilePath,
                DisplayName = safeName,
                DeclaredMime = string.IsNullOrWhiteSpace(file.DeclaredMime) ? "application/octet-stream" : file.DeclaredMime.Trim(),
                DetectedMagic = magic,
                SizeBytes = fileLength,
                Sha256 = sha,
            });
        }

        validated = new ImportBatchPayload
        {
            SchemaVersion = candidate.SchemaVersion > 0 ? candidate.SchemaVersion : CurrentSchemaVersion,
            BatchId = safeBatchId,
            Source = string.IsNullOrWhiteSpace(candidate.Source) ? "external" : candidate.Source.Trim(),
            TimestampUtcMs = candidate.TimestampUtcMs > 0
                ? candidate.TimestampUtcMs
                : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            Files = cleanFiles,
            Warnings = candidate.Warnings != null ? new List<string>(candidate.Warnings) : new List<string>(),
        };
        return true;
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

    private static List<ImportBatchPayload>? ParseBatchInputJson(string rawJson)
    {
        string trimmed = rawJson.Trim();
        if (trimmed.Length == 0)
        {
            return null;
        }
        if (trimmed[0] == '[')
        {
            return JsonSerializer.Deserialize(trimmed, PresentationJsonContext.Default.ListImportBatchPayload);
        }

        using JsonDocument doc = JsonDocument.Parse(trimmed);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("JSON root must be an object or array.");
        }

        if (doc.RootElement.TryGetProperty("batches", out _))
        {
            PendingImportsIndex? idx = JsonSerializer.Deserialize(trimmed, PresentationJsonContext.Default.PendingImportsIndex);
            return idx?.Batches;
        }

        ImportBatchPayload? single = JsonSerializer.Deserialize(trimmed, PresentationJsonContext.Default.ImportBatchPayload);
        return single != null ? [single] : null;
    }

    private static PendingImportsIndex ReadIndexUnsafe(string stagingRoot)
    {
        string indexPath = Path.Combine(stagingRoot, IndexFileName);
        if (!File.Exists(indexPath))
        {
            return new PendingImportsIndex { SchemaVersion = CurrentSchemaVersion };
        }

        string raw = File.ReadAllText(indexPath, AtomicFileIo.Utf8NoBom).Trim();
        if (raw.Length == 0)
        {
            BackupCorruptIndexBestEffort(indexPath);
            return new PendingImportsIndex { SchemaVersion = CurrentSchemaVersion };
        }

        try
        {
            if (raw[0] == '[')
            {
                List<ImportBatchPayload>? list = JsonSerializer.Deserialize(raw, PresentationJsonContext.Default.ListImportBatchPayload);
                return new PendingImportsIndex
                {
                    SchemaVersion = CurrentSchemaVersion,
                    Batches = list ?? new List<ImportBatchPayload>(),
                };
            }

            PendingImportsIndex? index = JsonSerializer.Deserialize(raw, PresentationJsonContext.Default.PendingImportsIndex);
            if (index != null)
            {
                index.Batches ??= new List<ImportBatchPayload>();
                if (index.SchemaVersion <= 0) index.SchemaVersion = CurrentSchemaVersion;
                return index;
            }

            BackupCorruptIndexBestEffort(indexPath);
            return new PendingImportsIndex { SchemaVersion = CurrentSchemaVersion };
        }
        catch (JsonException)
        {
            BackupCorruptIndexBestEffort(indexPath);
            return new PendingImportsIndex { SchemaVersion = CurrentSchemaVersion };
        }
    }

    private static void BackupCorruptIndexBestEffort(string indexPath)
    {
        try
        {
            long ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            string backupPath = $"{indexPath}.corrupt.{ts}";
            File.Move(indexPath, backupPath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static bool TryWriteIndexUnsafe(string stagingRoot, PendingImportsIndex index, out string error)
    {
        error = "";
        try
        {
            Directory.CreateDirectory(stagingRoot);
            string indexPath = Path.Combine(stagingRoot, IndexFileName);
            string json = JsonSerializer.Serialize(index, PresentationJsonContext.SaveIndented.PendingImportsIndex);
            AtomicFileIo.WriteText(indexPath, json);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = PathRedactor.Redact($"写入暂存队列索引失败: {ex.Message}");
            return false;
        }
    }

    private static void UpsertBatch(PendingImportsIndex index, ImportBatchPayload batch)
    {
        int existingIdx = index.Batches.FindIndex(b =>
            string.Equals(b.BatchId, batch.BatchId, StringComparison.Ordinal));
        if (existingIdx >= 0)
        {
            index.Batches[existingIdx] = batch;
        }
        else
        {
            index.Batches.Add(batch);
        }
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

    private static RootLedgerState GetRootLedgerUnsafe(string stagingRoot)
    {
        string key = Path.GetFullPath(stagingRoot)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (!RootLedgers.TryGetValue(key, out RootLedgerState? ledger))
        {
            ledger = new RootLedgerState();
            RootLedgers[key] = ledger;
        }
        return ledger;
    }

    private static void MarkRootBaselineDirtyUnsafe(string stagingRoot)
    {
        string key = Path.GetFullPath(stagingRoot)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (RootLedgers.TryGetValue(key, out RootLedgerState? ledger))
        {
            ledger.BaselineDirty = true;
        }
    }

    private static bool TryAcquireOrAttachLeaseUnsafe(
        string canonicalRoot,
        string safeBatchId,
        long expectedBytes,
        out long grantedBytes,
        out StagingOperationResult failure)
    {
        grantedBytes = 0;
        failure = default;

        PendingImportsIndex index;
        try
        {
            index = ReadIndexUnsafe(canonicalRoot);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            failure = new StagingOperationResult(
                false,
                StagingFailureKind.IoError,
                PathRedactor.Redact($"读取暂存队列索引失败: {ex.Message}"));
            return false;
        }

        RootLedgerState ledger = GetRootLedgerUnsafe(canonicalRoot);
        if (ledger.DeletingBatchIds.Contains(safeBatchId))
        {
            failure = new StagingOperationResult(
                false,
                StagingFailureKind.IoError,
                "暂存批次目录正在清理中，请稍后重试");
            return false;
        }
        bool leaseAlreadyActive = ledger.ActiveLeases.TryGetValue(safeBatchId, out BatchLeaseState? state);
        bool isIndexedBatch = index.Batches.Exists(b =>
            string.Equals(b.BatchId, safeBatchId, StringComparison.Ordinal));

        if (!leaseAlreadyActive && !isIndexedBatch)
        {
            int activeNewLeases = CountActiveUncommittedNewLeasesUnsafe(ledger, index, excludeBatchId: null);
            if (index.Batches.Count + activeNewLeases >= MaxPendingBatches)
            {
                failure = new StagingOperationResult(
                    false,
                    StagingFailureKind.BatchLimitExceeded,
                    $"待处理导入批次数量已达上限（最多 {MaxPendingBatches} 批），请先处理或清理暂存队列");
                return false;
            }
        }

        long maxTotalBytes = GetEffectiveMaxTotalStagingBytes();
        long usedBytes = GetTotalUsedBytesWithLeasesUnsafe(canonicalRoot, index, ledger);
        long remainingBytes = Math.Max(0L, maxTotalBytes - usedBytes);
        if (remainingBytes <= 0 || (expectedBytes > 0 && expectedBytes > remainingBytes))
        {
            failure = new StagingOperationResult(
                false,
                StagingFailureKind.TotalQuotaExceeded,
                $"导入暂存区总容量已达上限（{maxTotalBytes / (1024L * 1024L)} MiB），请先处理或清理暂存队列");
            return false;
        }

        if (!leaseAlreadyActive || state == null)
        {
            long preExisting = ComputeBatchExistingBytesUnsafe(canonicalRoot, index, safeBatchId);
            state = new BatchLeaseState(safeBatchId)
            {
                PreExistingBatchBytes = preExisting,
            };
            ledger.ActiveLeases[safeBatchId] = state;
            ledger.BaselineDirty = true;
        }

        state.RefCount++;
        if (expectedBytes > 0)
        {
            state.ReservedBytes += expectedBytes;
            grantedBytes = expectedBytes;
        }
        return true;
    }

    internal static void ReleaseBatchLease(string canonicalRoot, string batchId)
    {
        lock (QueueLock)
        {
            RootLedgerState ledger = GetRootLedgerUnsafe(canonicalRoot);
            if (!ledger.ActiveLeases.TryGetValue(batchId, out BatchLeaseState? state))
            {
                return;
            }
            state.RefCount--;
            if (state.RefCount <= 0)
            {
                ledger.ActiveLeases.Remove(batchId);
                ledger.BaselineDirty = true;
            }
        }
    }

    private static int CountActiveUncommittedNewLeasesUnsafe(
        RootLedgerState ledger,
        PendingImportsIndex index,
        string? excludeBatchId)
    {
        int count = 0;
        foreach (string leasedId in ledger.ActiveLeases.Keys)
        {
            if (excludeBatchId != null && string.Equals(leasedId, excludeBatchId, StringComparison.Ordinal))
                continue;
            if (!index.Batches.Exists(b => string.Equals(b.BatchId, leasedId, StringComparison.Ordinal)))
                count++;
        }
        return count;
    }

    private static long GetTotalUsedBytesWithLeasesUnsafe(
        string canonicalRoot,
        PendingImportsIndex index,
        RootLedgerState ledger)
    {
        if (ledger.BaselineDirty)
        {
            HashSet<string>? exclude = ledger.ActiveLeases.Count > 0
                ? new HashSet<string>(ledger.ActiveLeases.Keys, StringComparer.Ordinal)
                : null;
            ledger.NonLeasedUsedBytes = GetUsedStagingBytesUnsafe(canonicalRoot, index, exclude);
            ledger.BaselineDirty = false;
        }

        long total = ledger.NonLeasedUsedBytes;
        foreach (BatchLeaseState lease in ledger.ActiveLeases.Values)
        {
            long leaseBytes = lease.PreExistingBatchBytes + lease.StagedBytes + lease.ReservedBytes;
            total = total > long.MaxValue - leaseBytes ? long.MaxValue : total + leaseBytes;
        }
        return total;
    }

    private static long ComputeBatchExistingBytesUnsafe(
        string canonicalRoot,
        PendingImportsIndex index,
        string batchId)
    {
        long indexBytes = 0;
        ImportBatchPayload? existing = index.Batches.Find(b => string.Equals(b.BatchId, batchId, StringComparison.Ordinal));
        if (existing != null)
        {
            indexBytes = SumBatchBytes(existing);
        }

        long diskBytes = 0;
        string batchDir = Path.Combine(canonicalRoot, batchId);
        if (Directory.Exists(batchDir))
        {
            try
            {
                foreach (string filePath in Directory.EnumerateFiles(batchDir, "*", SearchOption.AllDirectories))
                {
                    try
                    {
                        long len = new FileInfo(filePath).Length;
                        if (len > 0)
                        {
                            diskBytes = diskBytes > long.MaxValue - len ? long.MaxValue : diskBytes + len;
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
        return Math.Max(indexBytes, diskBytes);
    }

    private static DateTime GetDirectoryLatestWriteTimeUtc(DirectoryInfo dirInfo)
    {
        DateTime latest = dirInfo.LastWriteTimeUtc;
        try
        {
            foreach (FileSystemInfo entry in dirInfo.EnumerateFileSystemInfos("*", SearchOption.AllDirectories))
            {
                try
                {
                    if (entry.LastWriteTimeUtc > latest)
                    {
                        latest = entry.LastWriteTimeUtc;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
        return latest;
    }

    private static bool TryCheckQueueBatchQuotaUnsafe(
        string canonicalRoot,
        PendingImportsIndex index,
        IReadOnlyList<ImportBatchPayload> incomingBatches,
        out StagingFailureKind failureKind,
        out string error)
    {
        failureKind = StagingFailureKind.None;
        error = "";
        var incomingIds = new HashSet<string>(StringComparer.Ordinal);
        long incomingBytes = 0;
        foreach (ImportBatchPayload batch in incomingBatches)
        {
            incomingIds.Add(batch.BatchId);
            long batchBytes = SumBatchBytes(batch);
            incomingBytes = incomingBytes > long.MaxValue - batchBytes
                ? long.MaxValue
                : incomingBytes + batchBytes;
        }

        int survivingCount = 0;
        foreach (ImportBatchPayload existing in index.Batches)
        {
            if (!incomingIds.Contains(existing.BatchId))
                survivingCount++;
        }

        RootLedgerState ledger = GetRootLedgerUnsafe(canonicalRoot);
        int otherActiveNewLeases = 0;
        long otherActiveLeaseBytes = 0;
        var excludeIds = new HashSet<string>(incomingIds, StringComparer.Ordinal);
        foreach (KeyValuePair<string, BatchLeaseState> kv in ledger.ActiveLeases)
        {
            if (incomingIds.Contains(kv.Key))
                continue;
            excludeIds.Add(kv.Key);
            if (!index.Batches.Exists(b => string.Equals(b.BatchId, kv.Key, StringComparison.Ordinal)))
                otherActiveNewLeases++;
            long lb = kv.Value.PreExistingBatchBytes + kv.Value.StagedBytes + kv.Value.ReservedBytes;
            otherActiveLeaseBytes = otherActiveLeaseBytes > long.MaxValue - lb
                ? long.MaxValue
                : otherActiveLeaseBytes + lb;
        }

        if (survivingCount + otherActiveNewLeases + incomingIds.Count > MaxPendingBatches)
        {
            failureKind = StagingFailureKind.BatchLimitExceeded;
            error = $"待处理导入批次数量已达上限（最多 {MaxPendingBatches} 批），请先处理或清理暂存队列";
            return false;
        }

        long maxTotalBytes = GetEffectiveMaxTotalStagingBytes();
        long existingBytes = GetUsedStagingBytesUnsafe(canonicalRoot, index, excludeIds);
        long combinedExisting = existingBytes > long.MaxValue - otherActiveLeaseBytes
            ? long.MaxValue
            : existingBytes + otherActiveLeaseBytes;
        if (combinedExisting >= maxTotalBytes || incomingBytes > maxTotalBytes - combinedExisting)
        {
            failureKind = StagingFailureKind.TotalQuotaExceeded;
            error = $"导入暂存区总容量已达上限（{maxTotalBytes / (1024L * 1024L)} MiB），请先处理或清理暂存队列";
            return false;
        }
        return true;
    }

    private static long SumBatchBytes(ImportBatchPayload? batch)
    {
        if (batch?.Files == null)
            return 0;
        long total = 0;
        foreach (ImportBatchFilePayload? file in batch.Files)
        {
            if (file == null || file.SizeBytes <= 0)
                continue;
            total = total > long.MaxValue - file.SizeBytes
                ? long.MaxValue
                : total + file.SizeBytes;
        }
        return total;
    }

    private static long GetUsedStagingBytesUnsafe(
        string canonicalRoot,
        PendingImportsIndex index,
        IReadOnlySet<string>? excludeBatchIds = null)
    {
        long indexBytes = 0;
        foreach (ImportBatchPayload batch in index.Batches)
        {
            if (excludeBatchIds != null && excludeBatchIds.Contains(batch.BatchId))
                continue;
            long batchBytes = SumBatchBytes(batch);
            indexBytes = indexBytes > long.MaxValue - batchBytes
                ? long.MaxValue
                : indexBytes + batchBytes;
        }

        long diskBytes = 0;
        if (Directory.Exists(canonicalRoot))
        {
            try
            {
                foreach (string subDir in Directory.EnumerateDirectories(canonicalRoot))
                {
                    string dirName = Path.GetFileName(subDir);
                    if (excludeBatchIds != null && excludeBatchIds.Contains(dirName))
                        continue;
                    try
                    {
                        foreach (string filePath in Directory.EnumerateFiles(subDir, "*", SearchOption.AllDirectories))
                        {
                            try
                            {
                                long len = new FileInfo(filePath).Length;
                                if (len > 0)
                                {
                                    diskBytes = diskBytes > long.MaxValue - len
                                        ? long.MaxValue
                                        : diskBytes + len;
                                }
                            }
                            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                            {
                            }
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                    }
                }

                foreach (string topFile in Directory.EnumerateFiles(canonicalRoot))
                {
                    string name = Path.GetFileName(topFile);
                    if (string.Equals(name, IndexFileName, StringComparison.OrdinalIgnoreCase)
                        || name.StartsWith(IndexFileName + ".corrupt.", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    try
                    {
                        long len = new FileInfo(topFile).Length;
                        if (len > 0)
                        {
                            diskBytes = diskBytes > long.MaxValue - len
                                ? long.MaxValue
                                : diskBytes + len;
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        return Math.Max(indexBytes, diskBytes);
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

    public Godot.Collections.Dictionary InflateZipEntryBounded(
        byte[] compressed,
        int maxOutputBytes,
        int expectedOutputBytes,
        long expectedCrc32 = -1)
    {
        byte[] safeInput = compressed ?? Array.Empty<byte>();
        bool ok = BoundedDeflateReader.TryInflateRawDeflate(
            safeInput,
            maxOutputBytes,
            expectedOutputBytes,
            expectedCrc32,
            out byte[] data,
            out string error);
        return new Godot.Collections.Dictionary
        {
            ["ok"] = ok,
            ["data"] = data,
            ["error"] = error,
        };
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
