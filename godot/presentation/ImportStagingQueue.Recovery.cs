using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using Godot;

namespace Lwsmf.Presentation;

public partial class ImportStagingQueue
{
    internal Action? BeforeOrphanConfirmation { get; set; }
    internal Action? BeforeFileHash { get; set; }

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

    public Godot.Collections.Dictionary GetVerifiedPendingBatch(string batchId)
    {
        LastError = "";
        if (!TryValidateBatchId(batchId, out string safeBatchId, out string err)
            || !TryLoadValidIndex(out PendingImportsIndex index, out err, importBatchId: safeBatchId)
            || index.Batches.Count == 0)
        {
            LastError = err;
            return new Godot.Collections.Dictionary();
        }
        return BatchToGodotDictionary(index.Batches[0]);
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

        string? deleteTarget = null;
        bool trackedDeleting = false;
        lock (QueueLock)
        {
            RootLedgerState ledger = GetRootLedgerUnsafe(stagingRoot);
            if (ledger.ActiveLeases.ContainsKey(safeBatchId) || ledger.DeletingBatchIds.Contains(safeBatchId))
            {
                LastError = "暂存批次正在写入或清理中，请稍后重试";
                return false;
            }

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
                ledger.DeletingBatchIds.Add(safeBatchId);
                trackedDeleting = true;
                string pendingDel = Path.Combine(stagingRoot, $".deleting.{safeBatchId}.{Guid.NewGuid():N}");
                try
                {
                    Directory.Move(batchDir, pendingDel);
                    deleteTarget = pendingDel;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    deleteTarget = batchDir;
                }
            }
            FileSha256Cache.RemoveByDirectoryPrefix(batchDir);
            MarkRootBaselineDirtyUnsafe(stagingRoot);
        }

        if (deleteTarget != null)
        {
            try
            {
                TryDeleteDirectory(deleteTarget);
            }
            finally
            {
                if (trackedDeleting)
                {
                    lock (QueueLock)
                    {
                        GetRootLedgerUnsafe(stagingRoot).DeletingBatchIds.Remove(safeBatchId);
                        MarkRootBaselineDirtyUnsafe(stagingRoot);
                    }
                }
            }
        }

        return true;
    }

    private bool TryCollectProtectedBatchIdsUnsafe(string stagingRoot, out HashSet<string> activeIds)
    {
        activeIds = new HashSet<string>(RootLedgers.Comparer);
        try
        {
            PendingImportsIndex index = ReadIndexUnsafe(stagingRoot, out bool readValidIndex);
            RootLedgerState ledger = GetRootLedgerUnsafe(stagingRoot);
            // New commits cannot recover lost references. Resume only with a clean index
            // and all corrupt backups removed after recovery.
            using var backups = Directory.EnumerateFiles(stagingRoot, IndexFileName + ".corrupt.*").GetEnumerator();
            if (backups.MoveNext())
                ledger.IndexRecoveryPending = true;
            else if (readValidIndex)
                ledger.IndexRecoveryPending = false;
            if (ledger.IndexRecoveryPending)
            {
                LastError = "暂存队列索引损坏，恢复完成前暂停孤儿目录清理";
                return false;
            }

            foreach (ImportBatchPayload batch in index.Batches)
                activeIds.Add(batch.BatchId);
            activeIds.UnionWith(ledger.ActiveLeases.Keys);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LastError = PathRedactor.Redact($"读取暂存队列索引失败，跳过本次孤儿目录清理: {ex.Message}");
            return false;
        }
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
            if (!TryCollectProtectedBatchIdsUnsafe(stagingRoot, out activeIds))
                return 0;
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
            BeforeOrphanConfirmation?.Invoke();
            lock (QueueLock)
            {
                if (!TryCollectProtectedBatchIdsUnsafe(stagingRoot, out HashSet<string> latestActive))
                    return 0;
                RootLedgerState ledger = GetRootLedgerUnsafe(stagingRoot);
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

    private bool TryLoadValidIndex(out PendingImportsIndex validIndex, out string error, string? importBatchId = null)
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
        string transientDiagnostic = "";
        foreach (ImportBatchPayload batch in snapshotBatches)
        {
            if (importBatchId != null && batch.BatchId != importBatchId)
                continue;
            bool ok;
            ImportBatchPayload? validBatch = null;
            string batchErr = "";
            bool transientIoError = false;
            try
            {
                // Size and mtime can be restored after a rewrite. Only polling may reuse a digest.
                ok = ValidateExternalBatch(batch, stagingRoot, out validBatch, out batchErr, out transientIoError,
                    allowCachedHash: importBatchId == null);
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
                invalidSnapshots[batch.BatchId] = batch;
            }
        }

        if (invalidSnapshots.Count > 0)
        {
            lock (QueueLock)
            {
                try
                {
                    PendingImportsIndex latest = ReadIndexUnsafe(stagingRoot);
                    RootLedgerState ledger = GetRootLedgerUnsafe(stagingRoot);
                    int removed = latest.Batches.RemoveAll(b =>
                    {
                        if (ledger.ActiveLeases.ContainsKey(b.BatchId))
                            return false;
                        if (!invalidSnapshots.TryGetValue(b.BatchId, out ImportBatchPayload? snap))
                            return false;
                        return b.TimestampUtcMs == snap.TimestampUtcMs
                            && b.Files.Count == snap.Files.Count;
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
        ImportBatchPayload? candidate,
        string stagingRoot,
        out ImportBatchPayload? validated,
        out string error,
        out bool transientIoError,
        bool allowCachedHash = false)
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

        List<string> allowedRoots = GetAllowedStagingRoots(stagingRoot);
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

            if (CheckReparsePointsInsideRoot(matchedRoot, canonicalFilePath))
            {
                error = "拒绝 Staging 目录内的符号链接路径";
                return false;
            }

            string? matchedLexicalRoot = FindContainingRoot(lexicalFilePath, allowedRoots);
            if (matchedLexicalRoot != null && CheckReparsePointsInsideRoot(matchedLexicalRoot, lexicalFilePath))
            {
                error = "拒绝 Staging 目录内的符号链接路径";
                return false;
            }

            long fileLength;
            string magic;
            string sha;
            try
            {
                FileAttributes attributes = File.GetAttributes(canonicalFilePath);
                if ((attributes & FileAttributes.Directory) != 0)
                {
                    error = "拒绝目录进入 Staging 文件队列";
                    return false;
                }

                if ((attributes & FileAttributes.ReparsePoint) != 0)
                {
                    error = "拒绝链接文件进入 Staging 队列";
                    return false;
                }
                var info = new FileInfo(canonicalFilePath);
                fileLength = info.Length;
                if (fileLength <= 0)
                {
                    error = $"Staging 文件为空: {safeName}";
                    return false;
                }

                byte[] head = ReadHeadBytes(canonicalFilePath, MagicHeadBufferBytes);
                long limit = IsZipMagic(head) ? MaxZipFileBytes : MaxRegularFileBytes;
                if (fileLength > limit)
                {
                    error = $"Staging 文件 {safeName} 超出大小上限";
                    return false;
                }

                magic = DetectMagic(head, safeName);
                long lastWriteTimeUtcTicks = info.LastWriteTimeUtc.Ticks;
                string? expectedSha = file.Sha256?.Trim();
                if (!allowCachedHash
                    || !FileSha256Cache.TryGet(canonicalFilePath, fileLength, lastWriteTimeUtcTicks, out sha, out string cachedMagic)
                    || cachedMagic != magic
                    || (!string.IsNullOrEmpty(expectedSha) && !string.Equals(expectedSha, sha, StringComparison.OrdinalIgnoreCase)))
                {
                    BeforeFileHash?.Invoke();
                    sha = ComputeFileSha256(canonicalFilePath);
                    info.Refresh();
                    if (info.Length != fileLength || info.LastWriteTimeUtc.Ticks != lastWriteTimeUtcTicks)
                    {
                        transientIoError = true;
                        error = $"暂存文件 {safeName} 在校验时发生变化（待下次轮询重试）";
                        return false;
                    }
                    if (!string.IsNullOrEmpty(expectedSha) && !string.Equals(expectedSha, sha, StringComparison.OrdinalIgnoreCase))
                    {
                        error = $"Staging 文件 {safeName} 哈希校验不匹配";
                        return false;
                    }
                    FileSha256Cache.Set(canonicalFilePath, fileLength, lastWriteTimeUtcTicks, sha, magic);
                }
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                error = $"Staging 文件不存在: {safeName}";
                return false;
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

    private static void BackupCorruptIndexUnsafe(string indexPath)
    {
        const int MaxCorruptBackups = 3;
        // The backup is also the durable recovery marker. A failed rename must prevent replacement.
        long ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        string backupPath = $"{indexPath}.corrupt.{ts}";
        File.Move(indexPath, backupPath, overwrite: true);
        try
        {
            string? dir = Path.GetDirectoryName(indexPath);
            string prefix = Path.GetFileName(indexPath) + ".corrupt.";
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
            {
                var backups = new List<string>(Directory.EnumerateFiles(dir, prefix + "*"));
                backups.Sort(StringComparer.Ordinal);
                while (backups.Count > MaxCorruptBackups)
                {
                    string oldest = backups[0];
                    backups.RemoveAt(0);
                    try { File.Delete(oldest); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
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
}
