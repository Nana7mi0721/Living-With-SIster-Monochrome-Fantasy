using System;
using System.Collections.Generic;
using System.IO;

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

    private readonly string _txId = Guid.NewGuid().ToString("N");
    private readonly List<StagedEntry> _entries = new();
    private readonly Dictionary<string, int> _indexByPath = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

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
        if (File.Exists(fullPath))
        {
            string? current = SaveCodec.TryReadText(fullPath);
            if (current != null && SaveCodec.FromJson(current) != null)
            {
                StageBytes(fullPath + ".bak", AtomicFileIo.Utf8NoBom.GetBytes(current));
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

        bool committedAll = false;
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
                File.Move(entry.StagePath, entry.TargetPath, overwrite: true);
                entry.Committed = true;
                invalidateCache?.Invoke(entry.TargetPath);
            }
            committedAll = true;
        }
        catch
        {
            Rollback(invalidateCache);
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

    private void Rollback(Action<string>? invalidateCache)
    {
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
                        File.Move(entry.BackupPath, entry.TargetPath, overwrite: true);
                    }
                    else
                    {
                        entry.RollbackFailed = true;
                        Console.Error.WriteLine(
                            $"[SaveBatchTransaction] rollback backup missing for '{entry.TargetPath}': '{entry.BackupPath}'");
                    }
                }
                else if (File.Exists(entry.TargetPath))
                {
                    File.Delete(entry.TargetPath);
                }
            }
            catch (Exception ex)
            {
                entry.RollbackFailed = true;
                Console.Error.WriteLine(
                    $"[SaveBatchTransaction] rollback failed for '{entry.TargetPath}' (backup preserved at '{entry.BackupPath}'): {ex.Message}");
            }
            invalidateCache?.Invoke(entry.TargetPath);
        }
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
