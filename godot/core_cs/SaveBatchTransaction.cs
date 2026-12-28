using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;

namespace Lwsmf.Core;

/// <summary>
/// Stages a multi-file save batch to <c>.stage.&lt;guid&gt;</c> files, swaps targets atomically,
/// and rolls back committed files in reverse order if any step fails.
/// </summary>
internal sealed class SaveBatchTransaction
{
    private sealed class StagedEntry
    {
        public required string TargetPath { get; init; }
        public required byte[] Bytes { get; init; }
        public required string StagePath { get; init; }
        public required string BackupPath { get; init; }
        public bool HasBackup { get; set; }
        public bool Committed { get; set; }
        public bool RollbackFailed { get; set; }
        public bool RotateBackup { get; set; }
    }

    internal const string RollbackFailedSuffix = ".rollback_failed";
    private static readonly TimeSpan StaleArtifactMinAge = TimeSpan.FromMinutes(5);
    private static readonly int[] RetryDelaysMs = [15, 45, 75];
    private readonly int _pid = Environment.ProcessId;
    private readonly long _createdUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    private readonly string _txId = Guid.NewGuid().ToString("N");
    private readonly List<StagedEntry> _entries = new();
    private readonly Dictionary<string, int> _indexByPath = new(AtomicFileIo.PathComparer);

    /// <summary>Stage a save slot or system JSON write along with its valid-slot <c>.bak</c> rotation.</summary>
    public void StageSave(string path, SaveState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (!SaveCodec.TryToBytes(state, out byte[] payload, out string error))
        {
            throw new IOException(error);
        }
        StageSaveBytes(path, payload);
    }

    /// <summary>Stage pre-validated UTF-8 save JSON bytes along with valid-slot <c>.bak</c> rotation.</summary>
    public void StageSaveBytes(string path, byte[] payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        if (payload.Length == 0 || payload.Length > SaveCodec.MaxSaveBytes)
        {
            throw new IOException($"save JSON size out of bounds ({payload.Length} bytes, max {SaveCodec.MaxSaveBytes})");
        }
        string fullPath = Path.GetFullPath(path);
        StagedEntry entry = StageBytesCore(fullPath, payload);
        entry.RotateBackup = true;
    }

    /// <summary>Stage raw bytes for atomic replacement as part of this transaction.</summary>
    public void StageBytes(string path, byte[] bytes) => _ = StageBytesCore(path, bytes);

    private StagedEntry StageBytesCore(string path, byte[] bytes)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("Target path cannot be empty.", nameof(path));
        ArgumentNullException.ThrowIfNull(bytes);
        string fullPath = Path.GetFullPath(path);
        var entry = CreateEntry(fullPath, bytes);
        if (_indexByPath.TryGetValue(fullPath, out int existingIndex))
        {
            _entries[existingIndex] = entry;
        }
        else
        {
            _indexByPath[fullPath] = _entries.Count;
            _entries.Add(entry);
        }
        return entry;
    }

    private StagedEntry CreateEntry(string fullPath, byte[] bytes) => new()
    {
        TargetPath = fullPath,
        Bytes = bytes,
        StagePath = $"{fullPath}.stage.{_pid}.{_createdUnixMs}.{_txId}",
        BackupPath = $"{fullPath}.txbak.{_pid}.{_createdUnixMs}.{_txId}",
    };

    /// <summary>Write all staged files, commit them atomically, and roll back in reverse on any failure.</summary>
    public void Commit(Action<string>? invalidateCache = null, Action<string>? onBeforeCommit = null)
    {
        if (_entries.Count == 0) return;

        var targetPaths = new List<string>(_entries.Count * 2);
        for (int i = 0; i < _entries.Count; i++)
        {
            targetPaths.Add(_entries[i].TargetPath);
            if (_entries[i].RotateBackup)
                targetPaths.Add(_entries[i].TargetPath + ".bak");
        }

        bool committedAll = false;
        var txEntries = new List<StagedEntry>(_entries.Count * 2);
        using var lockScope = AtomicFileIo.AcquirePathLocks(targetPaths);
        try
        {
            // Snapshot valid .bak rotations inside the commit lock so concurrent writers cannot
            // cause a stale backup snapshot taken during staging to overwrite a newer slot.
            for (int i = 0; i < _entries.Count; i++)
            {
                StagedEntry entry = _entries[i];
                if (entry.RotateBackup)
                {
                    string bakPath = entry.TargetPath + ".bak";
                    EnsureSafeSavePath(bakPath, entry.TargetPath);
                    if (!_indexByPath.ContainsKey(bakPath) && File.Exists(entry.TargetPath))
                    {
                        EnsureSafeSavePath(entry.TargetPath, entry.TargetPath);
                        byte[]? currentBytes = SaveCodec.TryReadBytes(entry.TargetPath);
                        if (currentBytes != null && SaveCodec.FromUtf8Bytes(currentBytes, stripBom: true) != null)
                        {
                            txEntries.Add(CreateEntry(bakPath, currentBytes));
                        }
                    }
                }
                EnsureSafeSavePath(entry.TargetPath, entry.TargetPath);
                txEntries.Add(entry);
            }

            // Write staged payloads and flush rollback backups before touching any live target
            // so the commit phase performs a single atomic replace per file without a missing-target window.
            for (int i = 0; i < txEntries.Count; i++)
            {
                StagedEntry entry = txEntries[i];
                string? dir = Path.GetDirectoryName(entry.TargetPath);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }
                EnsureSafeSavePath(entry.TargetPath, entry.TargetPath);
                EnsureSafeSavePath(entry.StagePath, entry.TargetPath);
                EnsureSafeSavePath(entry.BackupPath, entry.TargetPath);
                using (var stream = new FileStream(entry.StagePath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    stream.Write(entry.Bytes, 0, entry.Bytes.Length);
                    stream.Flush(flushToDisk: true);
                }
                if (File.Exists(entry.TargetPath))
                {
                    CopyFileAndFlush(entry.TargetPath, entry.BackupPath);
                    entry.HasBackup = true;
                }
            }

            for (int i = 0; i < txEntries.Count; i++)
            {
                StagedEntry entry = txEntries[i];
                onBeforeCommit?.Invoke(entry.TargetPath);
                EnsureSafeSavePath(entry.TargetPath, entry.TargetPath);
                EnsureSafeSavePath(entry.StagePath, entry.TargetPath);
                AtomicFileIo.MoveWithRetry(entry.StagePath, entry.TargetPath);
                entry.Committed = true;
                AtomicFileIo.FsyncParentDirectory(entry.TargetPath);
                invalidateCache?.Invoke(entry.TargetPath);
            }
            committedAll = true;
        }
        catch (Exception commitEx)
        {
            List<Exception>? rollbackErrors = Rollback(txEntries, invalidateCache);
            if (rollbackErrors is { Count: > 0 })
            {
                var all = new List<Exception>(1 + rollbackErrors.Count) { commitEx };
                all.AddRange(rollbackErrors);
                throw new IOException(
                    $"{commitEx.Message} (rollback failed for {rollbackErrors.Count} file(s): {rollbackErrors[0].Message})",
                    new AggregateException(all));
            }
            throw;
        }
        finally
        {
            for (int i = 0; i < txEntries.Count; i++)
            {
                StagedEntry entry = txEntries[i];
                TryDelete(entry.StagePath);
                if (committedAll || !entry.RollbackFailed)
                {
                    TryDelete(entry.BackupPath);
                }
            }
        }
    }

    private static List<Exception>? Rollback(List<StagedEntry> txEntries, Action<string>? invalidateCache)
    {
        List<Exception>? errors = null;
        for (int i = txEntries.Count - 1; i >= 0; i--)
        {
            StagedEntry entry = txEntries[i];
            if (!entry.Committed) continue;
            try
            {
                if (entry.HasBackup)
                {
                    if (File.Exists(entry.BackupPath))
                    {
                        AtomicFileIo.MoveWithRetry(entry.BackupPath, entry.TargetPath);
                        AtomicFileIo.FsyncParentDirectory(entry.TargetPath);
                    }
                    else
                    {
                        entry.RollbackFailed = true;
                        string label = RedactPathLabel(entry.TargetPath);
                        string bakLabel = RedactPathLabel(entry.BackupPath);
                        Console.Error.WriteLine(
                            $"[SaveBatchTransaction] rollback backup missing for '{label}': '{bakLabel}'");
                        errors ??= new List<Exception>();
                        errors.Add(new IOException($"rollback backup missing for '{label}'"));
                    }
                }
                else if (File.Exists(entry.TargetPath))
                {
                    DeleteWithRetry(entry.TargetPath);
                }
            }
            catch (Exception ex)
            {
                entry.RollbackFailed = true;
                string preservedPath = MarkRollbackFailedBackup(entry.BackupPath);
                string label = RedactPathLabel(entry.TargetPath);
                string bakLabel = RedactPathLabel(preservedPath);
                string safeMessage = RedactErrorMessage(ex.Message, entry);
                Console.Error.WriteLine(
                    $"[SaveBatchTransaction] rollback failed for '{label}' (backup preserved at '{bakLabel}'): {safeMessage}");
                errors ??= new List<Exception>();
                errors.Add(new IOException($"rollback failed for '{label}': {safeMessage}", ex));
            }
            invalidateCache?.Invoke(entry.TargetPath);
        }
        return errors;
    }

    private static string MarkRollbackFailedBackup(string backupPath)
    {
        if (string.IsNullOrEmpty(backupPath) || !File.Exists(backupPath)) return backupPath;
        string markedPath = backupPath + RollbackFailedSuffix;
        try
        {
            File.Move(backupPath, markedPath, overwrite: true);
            return markedPath;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            try
            {
                using var marker = new FileStream(markedPath, FileMode.Create, FileAccess.Write, FileShare.Read);
                marker.Flush(flushToDisk: true);
            }
            catch (Exception markerEx) when (markerEx is IOException or UnauthorizedAccessException or NotSupportedException)
            {
            }
            return backupPath;
        }
    }

    /// <summary>
    /// Startup sweep of residual .stage.* / .txbak.* files left by a crashed save batch.
    /// Preserves rollback-failed backups, files younger than 5 minutes, and artifacts owned by live PIDs.
    /// </summary>
    public static int CleanupStaleArtifacts(string directoryOrFile)
    {
        if (string.IsNullOrWhiteSpace(directoryOrFile)) return 0;
        string? dir = Directory.Exists(directoryOrFile)
            ? directoryOrFile
            : Path.GetDirectoryName(directoryOrFile);
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return 0;
        DateTime nowUtc = DateTime.UtcNow;
        int removed = 0;
        try
        {
            foreach (string file in Directory.EnumerateFiles(dir))
            {
                string name = Path.GetFileName(file);
                if (name.Contains(RollbackFailedSuffix, StringComparison.Ordinal))
                    continue;
                int markerEnd = FindArtifactSuffixStart(name);
                if (markerEnd < 0) continue;
                if (File.Exists(file + RollbackFailedSuffix))
                    continue;

                DateTime lastWriteUtc;
                try
                {
                    lastWriteUtc = File.GetLastWriteTimeUtc(file);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    continue;
                }
                if (nowUtc - lastWriteUtc < StaleArtifactMinAge)
                    continue;

                if (!TryParseArtifactPid(name.AsSpan(markerEnd), out int pid) || IsProcessAlive(pid))
                    continue;

                try
                {
                    File.Delete(file);
                    removed++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
        return removed;
    }

    private static int FindArtifactSuffixStart(string fileName)
    {
        const string stageMarker = ".stage.";
        const string bakMarker = ".txbak.";
        int idx = fileName.IndexOf(stageMarker, StringComparison.Ordinal);
        if (idx >= 0) return idx + stageMarker.Length;
        idx = fileName.IndexOf(bakMarker, StringComparison.Ordinal);
        if (idx >= 0) return idx + bakMarker.Length;
        return -1;
    }

    private static bool TryParseArtifactPid(ReadOnlySpan<char> suffix, out int pid)
    {
        pid = 0;
        int firstDot = suffix.IndexOf('.');
        if (firstDot <= 0) return false;
        ReadOnlySpan<char> rest = suffix[(firstDot + 1)..];
        int secondDot = rest.IndexOf('.');
        if (secondDot <= 0) return false;
        ReadOnlySpan<char> pidSpan = suffix[..firstDot];
        ReadOnlySpan<char> tsSpan = rest[..secondDot];
        ReadOnlySpan<char> nonceSpan = rest[(secondDot + 1)..];
        if (nonceSpan.IsEmpty || nonceSpan.Length > 64) return false;
        for (int i = 0; i < nonceSpan.Length; i++)
        {
            char c = nonceSpan[i];
            if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || c == '_' || c == '-'))
                return false;
        }
        return int.TryParse(pidSpan, NumberStyles.None, CultureInfo.InvariantCulture, out pid)
            && pid > 0
            && long.TryParse(tsSpan, NumberStyles.None, CultureInfo.InvariantCulture, out long ts)
            && ts > 0;
    }

    private static bool IsProcessAlive(int pid)
    {
        if (pid == Environment.ProcessId) return true;
        try
        {
            using Process proc = Process.GetProcessById(pid);
            return !proc.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or UnauthorizedAccessException or NotSupportedException)
        {
            // Fail closed when process liveness cannot be queried.
            return true;
        }
    }

    private static void DeleteWithRetry(string path)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                if (!File.Exists(path)) return;
                File.Delete(path);
                return;
            }
            catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException)
                                       && attempt < RetryDelaysMs.Length)
            {
                Thread.Sleep(RetryDelaysMs[attempt]);
            }
        }
    }

    private static string RedactPathLabel(string path)
    {
        string leaf = Path.GetFileName(path);
        return string.IsNullOrEmpty(leaf) ? "<file>" : leaf;
    }

    private static string RedactErrorMessage(string? message, StagedEntry entry)
    {
        if (string.IsNullOrEmpty(message)) return "I/O error";
        string clean = message;
        foreach (string path in new[] { entry.TargetPath, entry.BackupPath, entry.StagePath })
        {
            if (!string.IsNullOrEmpty(path))
                clean = clean.Replace(path, RedactPathLabel(path), StringComparison.OrdinalIgnoreCase);
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
                clean = clean.Replace(dir, "<dir>", StringComparison.OrdinalIgnoreCase);
        }
        return clean;
    }

    private static void EnsureSafeSavePath(string candidatePath, string anchorPath)
    {
        string fullCandidate = Path.GetFullPath(candidatePath);
        string fullAnchor = Path.GetFullPath(anchorPath);
        string? saveDir = Path.GetDirectoryName(fullAnchor);
        if (!string.IsNullOrEmpty(saveDir))
        {
            string fullSaveDir = Path.GetFullPath(saveDir);
            string dirWithSep = fullSaveDir.EndsWith(Path.DirectorySeparatorChar)
                ? fullSaveDir
                : fullSaveDir + Path.DirectorySeparatorChar;
            StringComparison cmp = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            if (!fullCandidate.StartsWith(dirWithSep, cmp))
                throw new IOException($"Refusing save path outside target save directory: {RedactPathLabel(fullCandidate)}");
            RejectReparsePointIfPresent(fullSaveDir);
        }
        RejectReparsePointIfPresent(fullCandidate);
    }

    private static void RejectReparsePointIfPresent(string path)
    {
        if (!File.Exists(path) && !Directory.Exists(path))
            return;
        FileAttributes attrs = File.GetAttributes(path);
        if ((attrs & FileAttributes.ReparsePoint) != 0)
            throw new IOException($"Refusing symlink or reparse point in save path: {RedactPathLabel(path)}");
        FileSystemInfo info = Directory.Exists(path) ? new DirectoryInfo(path) : new FileInfo(path);
        if (info.LinkTarget != null)
            throw new IOException($"Refusing linked save path: {RedactPathLabel(path)}");
    }

    private static void CopyFileAndFlush(string sourcePath, string destPath)
    {
        RejectReparsePointIfPresent(sourcePath);
        RejectReparsePointIfPresent(destPath);
        using var src = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var dst = new FileStream(destPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        src.CopyTo(dst);
        dst.Flush(flushToDisk: true);
    }

    private static void TryDelete(string path)
    {
        if (!File.Exists(path)) return;
        try { File.Delete(path); } catch { }
    }
}
