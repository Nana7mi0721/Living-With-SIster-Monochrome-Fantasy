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
    }

    private readonly string _txId = Guid.NewGuid().ToString("N");
    private readonly List<StagedEntry> _entries = new();
    private readonly Dictionary<string, int> _indexByPath = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    /// <summary>Stage a save slot or system JSON write along with its valid-slot <c>.bak</c> rotation.</summary>
    public void StageSave(string path, SaveState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        string fullPath = Path.GetFullPath(path);
        if (File.Exists(fullPath))
        {
            string? current = SaveCodec.TryReadText(fullPath);
            if (current != null && SaveCodec.FromJson(current) != null)
            {
                StageBytes(fullPath + ".bak", AtomicFileIo.Utf8NoBom.GetBytes(current));
            }
        }
        StageBytes(fullPath, SaveCodec.ToBytes(state));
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

        try
        {
            for (int i = 0; i < _entries.Count; i++)
            {
                StagedEntry entry = _entries[i];
                string? dir = Path.GetDirectoryName(entry.TargetPath);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }
                using var stream = new FileStream(entry.StagePath, FileMode.Create, FileAccess.Write, FileShare.None);
                stream.Write(entry.Bytes, 0, entry.Bytes.Length);
                stream.Flush(true);
            }

            for (int i = 0; i < _entries.Count; i++)
            {
                StagedEntry entry = _entries[i];
                onBeforeCommit?.Invoke(entry.TargetPath);
                if (File.Exists(entry.TargetPath))
                {
                    File.Move(entry.TargetPath, entry.BackupPath, overwrite: true);
                    entry.HasBackup = true;
                }
                File.Move(entry.StagePath, entry.TargetPath, overwrite: true);
                entry.Committed = true;
                invalidateCache?.Invoke(entry.TargetPath);
            }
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
                TryDelete(_entries[i].StagePath);
                TryDelete(_entries[i].BackupPath);
            }
        }
    }

    private void Rollback(Action<string>? invalidateCache)
    {
        for (int i = _entries.Count - 1; i >= 0; i--)
        {
            StagedEntry entry = _entries[i];
            if (!entry.Committed && !entry.HasBackup) continue;
            try
            {
                if (entry.HasBackup && File.Exists(entry.BackupPath))
                {
                    File.Move(entry.BackupPath, entry.TargetPath, overwrite: true);
                }
                else if (!entry.HasBackup && File.Exists(entry.TargetPath))
                {
                    File.Delete(entry.TargetPath);
                }
            }
            catch
            {
            }
            invalidateCache?.Invoke(entry.TargetPath);
        }
    }

    private static void TryDelete(string path)
    {
        if (!File.Exists(path)) return;
        try { File.Delete(path); } catch { }
    }
}
