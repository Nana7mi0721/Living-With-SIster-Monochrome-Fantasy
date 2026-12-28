using System;
using System.Collections.Generic;
using System.IO;

namespace Lwsmf.Presentation;

public partial class ImportStagingQueue
{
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
}
