using System;
using System.Collections.Generic;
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
    }

    private static readonly int[] RetryDelaysMs = [15, 45, 75];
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
        lock (AtomicFileIo.LockForPath(fullPath))
        {
            if (File.Exists(fullPath))
            {
                string? current = SaveCodec.TryReadText(fullPath);
                if (current != null && SaveCodec.FromJson(current) != null)
                {
                    StageBytes(fullPath + ".bak", AtomicFileIo.Utf8NoBom.GetBytes(current));
                }
            }
        }
        StageBytes(fullPath, payload);
    }

    /// <summary>Stage raw bytes for atomic replacement as part of this transaction.</summary>
    public void StageBytes(string path, byte[] bytes)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("Target path cannot be empty.", nameof(path));
        ArgumentNullException.ThrowIfNull(bytes);
        string fullPath = Path.GetFullPath(path);
        var entry = new StagedEntry
        {
            TargetPath = fullPath,
            Bytes = bytes,
            StagePath = $"{fullPath}.stage.{_txId}",
            BackupPath = $"{fullPath}.txbak.{_txId}",
        };
        if (_indexByPath.TryGetValue(fullPath, out int existingIndex))
        {
            _entries[existingIndex] = entry;
        }
        else
        {
            _indexByPath[fullPath] = _entries.Count;
            _entries.Add(entry);
        }
    }

    /// <summary>Write all staged files, commit them atomically, and roll back in reverse on any failure.</summary>
    public void Commit(Action<string>? invalidateCache = null, Action<string>? onBeforeCommit = null)
    {
        if (_entries.Count == 0) return;

        var targetPaths = new string[_entries.Count];
        for (int i = 0; i < _entries.Count; i++)
            targetPaths[i] = _entries[i].TargetPath;

        bool committedAll = false;
        using var lockScope = AtomicFileIo.AcquirePathLocks(targetPaths);
        try
        {
            // Write staged payloads and flush rollback backups before touching any live target
            // so the commit phase performs a single atomic replace per file without a missing-target window.
            for (int i = 0; i < _entries.Count; i++)
            {
                StagedEntry entry = _entries[i];
                string? dir = Path.GetDirectoryName(entry.TargetPath);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }
                using (var stream = new FileStream(entry.StagePath, FileMode.Create, FileAccess.Write, FileShare.None))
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

            for (int i = 0; i < _entries.Count; i++)
            {
                StagedEntry entry = _entries[i];
                onBeforeCommit?.Invoke(entry.TargetPath);
                MoveWithRetry(entry.StagePath, entry.TargetPath);
                entry.Committed = true;
                invalidateCache?.Invoke(entry.TargetPath);
            }
            committedAll = true;
        }
        catch (Exception commitEx)
        {
            List<Exception>? rollbackErrors = Rollback(invalidateCache);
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
            for (int i = 0; i < _entries.Count; i++)
            {
                StagedEntry entry = _entries[i];
                TryDelete(entry.StagePath);
                if (committedAll || !entry.RollbackFailed)
                {
                    TryDelete(entry.BackupPath);
                }
            }
        }
    }

    private List<Exception>? Rollback(Action<string>? invalidateCache)
    {
        List<Exception>? errors = null;
        for (int i = _entries.Count - 1; i >= 0; i--)
        {
            StagedEntry entry = _entries[i];
            if (!entry.Committed) continue;
            try
            {
                if (entry.HasBackup)
                {
                    if (File.Exists(entry.BackupPath))
                    {
                        MoveWithRetry(entry.BackupPath, entry.TargetPath);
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
                string label = RedactPathLabel(entry.TargetPath);
                string bakLabel = RedactPathLabel(entry.BackupPath);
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

    /// <summary>Startup sweep of residual .stage.* / .txbak.* files left by a crashed save batch.</summary>
    public static int CleanupStaleArtifacts(string directoryOrFile)
    {
        if (string.IsNullOrWhiteSpace(directoryOrFile)) return 0;
        string? dir = Directory.Exists(directoryOrFile)
            ? directoryOrFile
            : Path.GetDirectoryName(directoryOrFile);
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return 0;
        int removed = 0;
        try
        {
            foreach (string file in Directory.EnumerateFiles(dir))
            {
                string name = Path.GetFileName(file);
                bool stale = name.Contains(".stage.", StringComparison.Ordinal)
                    || name.Contains(".txbak.", StringComparison.Ordinal);
                if (!stale) continue;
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

    private static void MoveWithRetry(string sourcePath, string destPath)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                File.Move(sourcePath, destPath, overwrite: true);
                AtomicFileIo.FsyncParentDirectory(destPath);
                return;
            }
            catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException)
                                       && attempt < RetryDelaysMs.Length
                                       && File.Exists(sourcePath))
            {
                Thread.Sleep(RetryDelaysMs[attempt]);
            }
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

    private static void CopyFileAndFlush(string sourcePath, string destPath)
    {
        using var src = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var dst = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None);
        src.CopyTo(dst);
        dst.Flush(flushToDisk: true);
    }

    private static void TryDelete(string path)
    {
        if (!File.Exists(path)) return;
        try { File.Delete(path); } catch { }
    }
}
