using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Lwsmf.Core;

namespace Lwsmf.Presentation;

public partial class ImportStagingQueue
{
    public bool IngestExternalBatchJson(string rawJson)
    {
        if (OperatingSystem.IsIOS())
        {
            using var picker = new IosFilePickerBridge();
            return IngestNativeBatches(rawJson, picker.PollPendingBatchJson, picker.AckPendingBatch, oneAtATime: true);
        }
        if (OperatingSystem.IsAndroid() && Godot.Engine.HasSingleton("LwsmfAndroidImporter"))
        {
            var importer = Godot.Engine.GetSingleton("LwsmfAndroidImporter");
            return IngestNativeBatches(rawJson,
                () => importer.Call("poll_pending_batches").AsString(),
                id => importer.Call("ack_batch", id).AsBool(), oneAtATime: false);
        }
        LastError = "";
        return IngestBatchSnapshot(rawJson, out _);
    }

    internal bool IngestNativeBatches(string rawJson, Func<string> poll, Func<string, bool> acknowledge, bool oneAtATime)
    {
        LastError = "";
        for (int i = 0; i < MaxPendingBatches && !string.IsNullOrWhiteSpace(rawJson); i++)
        {
            IngestBatchSnapshot(rawJson, out HashSet<string> terminalIds);
            if (terminalIds.Count == 0)
                break;

            // Native acknowledgement deletes staged files. Only acknowledge the exact snapshot still pending.
            if (!string.Equals(rawJson, poll(), StringComparison.Ordinal))
            {
                LastError = "原生导入队列已变化，待下次轮询重试";
                return false;
            }
            foreach (string id in terminalIds)
            {
                if (!acknowledge(id))
                {
                    LastError = "无法确认已拒绝的原生导入批次，待下次轮询重试";
                    return false;
                }
            }
            if (!oneAtATime)
                break;
            rawJson = poll();
        }
        return LastError.Length == 0;
    }

    private bool IngestBatchSnapshot(string rawJson, out HashSet<string> terminalIds)
    {
        terminalIds = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(rawJson))
            return true;

        string stagingRoot = GetStagingRoot();
        var validated = new List<ImportBatchPayload>();
        var retainedIds = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            foreach (JsonElement item in EnumerateBatchInput(rawJson))
            {
                string? id = item.ValueKind == JsonValueKind.Object
                    && item.TryGetProperty("batch_id", out JsonElement key) && key.ValueKind == JsonValueKind.String
                    ? key.GetString() : null;
                bool transient = false;
                string err;
                try
                {
                    var candidate = item.Deserialize(PresentationJsonContext.Default.ImportBatchPayload);
                    if (ValidateExternalBatch(candidate, stagingRoot, out ImportBatchPayload? cleanBatch, out err, out transient)
                        && cleanBatch != null)
                    {
                        validated.Add(cleanBatch);
                        retainedIds.Add(cleanBatch.BatchId);
                        continue;
                    }
                }
                catch (JsonException ex)
                {
                    err = $"外部导入批次格式无效: {ex.Message}";
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    transient = true;
                    err = $"读取待导入批次文件失败（稍后重试）: {ex.Message}";
                }
                LastError = PathRedactor.Redact(err);
                if (TryValidateBatchId(id, out string safeId, out _) && id == safeId)
                {
                    if (transient)
                        retainedIds.Add(safeId);
                    else
                        terminalIds.Add(safeId);
                }
            }
        }
        catch (JsonException ex)
        {
            LastError = PathRedactor.Redact($"外部导入批次 JSON 解析失败: {ex.Message}");
            return false;
        }

        terminalIds.ExceptWith(retainedIds);
        if (validated.Count == 0)
            return LastError.Length == 0;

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

        return LastError.Length == 0;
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
                await Task.Run(() => fs.Flush(flushToDisk: true), ct).ConfigureAwait(false);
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

    private static IEnumerable<JsonElement> EnumerateBatchInput(string rawJson)
    {
        using JsonDocument doc = JsonDocument.Parse(rawJson);
        JsonElement root = doc.RootElement;
        if (root.ValueKind == JsonValueKind.Object)
        {
            if (!root.TryGetProperty("batches", out JsonElement batches))
            {
                yield return root;
                yield break;
            }
            root = batches;
        }
        if (root.ValueKind != JsonValueKind.Array)
            throw new JsonException("JSON root must be an object or array.");
        foreach (JsonElement item in root.EnumerateArray())
            yield return item;
    }

    private static bool HasValidIndexStructure(PendingImportsIndex index)
    {
        if (index.Batches == null || index.SchemaVersion is < 0 or > CurrentSchemaVersion)
            return false;

        var ids = new HashSet<string>(RootLedgers.Comparer);
        foreach (ImportBatchPayload batch in index.Batches)
        {
            if (batch == null || !TryValidateBatchId(batch.BatchId, out string id, out _)
                || id != batch.BatchId || !ids.Add(id)
                || batch.Files is not { Count: > 0 and <= MaxFilesPerBatch }
                || batch.Files.Exists(static file => file == null || string.IsNullOrWhiteSpace(file.StagingPath)))
                return false;
        }
        return true;
    }

    private static PendingImportsIndex ReadIndexUnsafe(string stagingRoot) =>
        ReadIndexUnsafe(stagingRoot, out _);

    private static PendingImportsIndex ReadIndexUnsafe(string stagingRoot, out bool readValidIndex)
    {
        readValidIndex = false;
        string indexPath = Path.Combine(stagingRoot, IndexFileName);
        string raw;
        try
        {
            raw = File.ReadAllText(indexPath, AtomicFileIo.Utf8NoBom).Trim();
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return new PendingImportsIndex();
        }

        try
        {
            PendingImportsIndex? index = raw.StartsWith('[')
                ? new PendingImportsIndex
                {
                    Batches = JsonSerializer.Deserialize(raw, PresentationJsonContext.Default.ListImportBatchPayload)!,
                }
                : JsonSerializer.Deserialize(raw, PresentationJsonContext.Default.PendingImportsIndex);
            if (index != null && HasValidIndexStructure(index))
            {
                if (index.SchemaVersion == 0) index.SchemaVersion = CurrentSchemaVersion;
                readValidIndex = true;
                return index;
            }
        }
        catch (JsonException)
        {
        }

        RootLedgerState ledger = GetRootLedgerUnsafe(stagingRoot);
        ledger.IndexRecoveryPending = true;
        ledger.BaselineDirty = true;
        BackupCorruptIndexUnsafe(indexPath);
        return new PendingImportsIndex();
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
}
