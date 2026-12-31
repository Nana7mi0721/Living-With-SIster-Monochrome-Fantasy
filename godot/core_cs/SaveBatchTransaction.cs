using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text;
using System.Threading;

namespace Lwsmf.Core;

/// <summary>Stages save replacements with a durable undo journal and a single commit decision.</summary>
internal sealed class SaveBatchTransaction
{
    private sealed record PendingWrite(string TargetPath, byte[] Bytes, bool RotateBackup);

    internal sealed class StagedEntry
    {
        public required string TargetPath { get; init; }
        public required string StagePath { get; init; }
        public required string BackupPath { get; init; }
        [JsonRequired] public bool HasBackup { get; set; }

        internal byte[] Bytes { get; init; } = [];
        internal bool Committed { get; set; }
    }

    internal sealed class SaveBatchJournal
    {
        public required int Version { get; init; }
        public required int Pid { get; init; }
        public required long CreatedUnixMs { get; init; }
        public required string TransactionId { get; init; }
        public required List<StagedEntry> Entries { get; init; }

        internal string Suffix => FormattableString.Invariant($"{Pid}.{CreatedUnixMs}.{TransactionId}");
        internal string Marker => Path.Combine(Path.GetDirectoryName(Entries[0].TargetPath)!, CommitPrefix + Suffix);

        internal string[] LogPaths() => Entries.Select(e => Path.GetDirectoryName(e.TargetPath)!)
            .Distinct(AtomicFileIo.PathComparer)
            .Select((dir, i) => Path.Combine(dir, (i == 0 ? LogPrefix : PeerPrefix) + Suffix))
            .ToArray();

        internal void Add(string target, byte[] bytes) => Entries.Add(new StagedEntry
        {
            TargetPath = target,
            StagePath = $"{target}.stage.{Suffix}",
            BackupPath = $"{target}.txbak.{Suffix}",
            Bytes = bytes,
        });
    }

    internal const string RollbackFailedSuffix = ".rollback_failed";
    private const string LogPrefix = "savebatch.txlog.";
    private const string PeerPrefix = "savebatch.txpeer.";
    private const string CommitPrefix = "savebatch.txcommit.";
    private const int JournalVersion = 1;
    private const int MaxJournalBytes = 1024 * 1024;
    private const int MaxEntries = 1024;
    private const string DirectoryLeaseSuffix = ".savebatch.lock";
    private static readonly TimeSpan StaleArtifactMinAge = TimeSpan.FromMinutes(5);
    private static readonly int[] RetryDelaysMs = [15, 45, 75];
    private static readonly TimeSpan DirectoryLeaseTimeout = TimeSpan.FromSeconds(10);
    private const int ErrorSharingViolationHResult = unchecked((int)0x80070020);
    private const int ErrorLockViolationHResult = unchecked((int)0x80070021);
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> ProcessDirectoryGates = new(AtomicFileIo.PathComparer);
    [ThreadStatic] private static HashSet<string>? ActiveDirectoryLeases;
    private readonly List<PendingWrite> _entries = [];
    private readonly Dictionary<string, int> _indexByPath = new(AtomicFileIo.PathComparer);

    [DllImport("libc", EntryPoint = "geteuid")]
    private static extern uint PosixGetEuid();

    internal static string DirectoryLeasePath(string directory)
    {
        string normalized = AtomicFileIo.NormalizePathKey(directory);
        if (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS())
            normalized = normalized.ToUpperInvariant();
        byte[] digest = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        string leaseDir = OperatingSystem.IsWindows()
            ? Path.Combine(Path.GetTempPath(), ".lwsmf-savebatch")
            : Path.Combine(Path.GetTempPath(), $".lwsmf-savebatch-{TryGetPosixUid()}");
        return Path.Combine(leaseDir, Convert.ToHexString(digest) + DirectoryLeaseSuffix);
    }

    private static string TryGetPosixUid()
    {
        try
        {
            return PosixGetEuid().ToString(CultureInfo.InvariantCulture);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return "user";
        }
    }

    internal static IDisposable AcquireForMutation(string path)
    {
        string fullPath = RegularFileIo.EnsureMutationPath(path);
        string directory = Path.GetDirectoryName(fullPath)!;
        if (IsDirectoryLeased(directory)) return NoopLease.Instance;

        DirectoryLeaseScope lease = AcquireDirectoryLeases([directory]);
        try
        {
            if (Directory.Exists(directory) && !RecoverPendingTransactionsCore(directory))
                throw new IOException("Save recovery pending in save directory.");
            if (Directory.Exists(directory) && JournalFiles(directory).Any())
                throw new IOException("Save recovery pending in save directory.");
            return lease;
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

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
        StageBytesCore(path, payload, rotateBackup: true);
    }

    /// <summary>Stage raw bytes for atomic replacement as part of this transaction.</summary>
    public void StageBytes(string path, byte[] bytes) => StageBytesCore(path, bytes, rotateBackup: false);

    private void StageBytesCore(string path, byte[] bytes, bool rotateBackup)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("Target path cannot be empty.", nameof(path));
        ArgumentNullException.ThrowIfNull(bytes);
        string fullPath = Path.GetFullPath(path);
        var write = new PendingWrite(fullPath, bytes, rotateBackup);
        if (_indexByPath.TryAdd(fullPath, _entries.Count))
            _entries.Add(write);
        else
            _entries[_indexByPath[fullPath]] = write;
    }

    public void Commit(Action<string>? invalidateCache = null, Action<string>? onBeforeCommit = null)
    {
        if (_entries.Count == 0) return;

        // The directory lease serializes recovery and the complete transaction across processes.
        string[] directories = _entries.Select(e => Path.GetDirectoryName(e.TargetPath)!)
            .Distinct(AtomicFileIo.PathComparer).ToArray();
        using var directoryLeases = AcquireDirectoryLeases(directories);
        foreach (string dir in directories)
        {
            RejectLinkedDirectories(dir);
            if (Directory.Exists(dir) && !RecoverPendingTransactionsCore(dir, invalidateCache))
                throw new IOException("Cannot start a save batch while recovery is incomplete.");
        }

        var targets = new List<string>(directories);
        foreach (PendingWrite write in _entries)
        {
            targets.Add(write.TargetPath);
            if (write.RotateBackup) targets.Add(write.TargetPath + ".bak");
        }
        using var locks = AtomicFileIo.AcquirePathLocks(targets);
        foreach (string dir in directories)
        {
            if (Directory.Exists(dir) && JournalFiles(dir).Any())
                throw new IOException("Another save batch is pending in the save directory.");
        }

        SaveBatchJournal journal = SnapshotWrites();
        string[] logs = journal.LogPaths();
        try
        {
            foreach (StagedEntry entry in journal.Entries)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(entry.TargetPath)!);
                ValidateEntry(entry, journal.Suffix);
                WriteAndFlush(entry.StagePath, entry.Bytes);
                if (FilePresent(entry.TargetPath))
                {
                    CopyFileAndFlush(entry.TargetPath, entry.BackupPath);
                    entry.HasBackup = true;
                }
            }

            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(journal, LwsmfJsonContext.Default.SaveBatchJournal);
            if (bytes.Length > MaxJournalBytes) throw new IOException("Save batch journal too large.");

            // Publish the anchor last. No target may change until every directory has a durable copy.
            for (int i = logs.Length - 1; i >= 0; i--)
            {
                AtomicFileIo.FsyncParentDirectory(logs[i]);
                Publish(logs[i], bytes);
                AtomicFileIo.FsyncParentDirectory(logs[i]);
            }

            var committedDirs = new HashSet<string>(AtomicFileIo.PathComparer);
            foreach (StagedEntry entry in journal.Entries)
            {
                onBeforeCommit?.Invoke(entry.TargetPath);
                ApplyStage(entry, fsyncParent: false);
                committedDirs.Add(Path.GetDirectoryName(entry.TargetPath)!);
                invalidateCache?.Invoke(entry.TargetPath);
            }
            foreach (string dir in committedDirs)
                AtomicFileIo.FsyncParentDirectory(Path.Combine(dir, ".sync"));
            Publish(journal.Marker, "1"u8);
        }
        catch (Exception commitEx)
        {
            List<Exception> errors = Rollback(journal, invalidateCache, recovering: false);
            if (errors.Count == 0)
            {
                FinishRollback(journal, logs);
                throw;
            }

            foreach (StagedEntry entry in journal.Entries)
                AtomicFileIo.TryDelete(entry.StagePath);
            errors.Insert(0, commitEx);
            throw new IOException(
                $"{commitEx.Message} (rollback failed with {errors.Count - 1} error(s): {errors[1].Message})",
                new AggregateException(errors));
        }

        // Once the marker is published, a cleanup failure must never trigger rollback.
        AtomicFileIo.FsyncParentDirectory(journal.Marker);
        FinishCommit(journal, logs);
    }

    private SaveBatchJournal SnapshotWrites()
    {
        var journal = new SaveBatchJournal
        {
            Version = JournalVersion,
            Pid = Environment.ProcessId,
            CreatedUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            TransactionId = Guid.NewGuid().ToString("N"),
            Entries = [],
        };
        // Snapshot valid .bak rotations inside the same locks as the live slots.
        foreach (PendingWrite write in _entries)
        {
            EnsureSafeSavePath(write.TargetPath, write.TargetPath);
            if (write.RotateBackup)
            {
                string bakPath = write.TargetPath + ".bak";
                EnsureSafeSavePath(bakPath, write.TargetPath);
                if (!_indexByPath.ContainsKey(bakPath) && File.Exists(write.TargetPath))
                {
                    byte[]? current = SaveCodec.TryReadBytes(write.TargetPath);
                    if (current != null && SaveCodec.FromUtf8Bytes(current, stripBom: true) != null)
                        journal.Add(bakPath, current);
                }
            }
            journal.Add(write.TargetPath, write.Bytes);
        }
        if (journal.Entries.Count > MaxEntries) throw new IOException("Too many save batch entries.");
        return journal;
    }

    private static void WriteAndFlush(string path, ReadOnlySpan<byte> bytes)
    {
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        stream.Write(bytes);
        stream.Flush(flushToDisk: true);
    }

    // AtomicFileIo.WriteBytes would acquire an additional, unordered stripe under the target locks.
    private static void Publish(string path, ReadOnlySpan<byte> bytes)
    {
        string temp = path + ".tmp";
        EnsureSafeSavePath(path, path);
        EnsureSafeSavePath(temp, path);
        try
        {
            WriteAndFlush(temp, bytes);
            AtomicFileIo.MoveWithRetry(temp, path);
        }
        finally
        {
            AtomicFileIo.TryDelete(temp);
        }
    }

    private static void ApplyStage(StagedEntry entry, bool fsyncParent = true)
    {
        EnsureSafeSavePath(entry.TargetPath, entry.TargetPath);
        EnsureSafeSavePath(entry.StagePath, entry.TargetPath);
        AtomicFileIo.MoveWithRetry(entry.StagePath, entry.TargetPath);
        entry.Committed = true;
        if (fsyncParent)
            AtomicFileIo.FsyncParentDirectory(entry.TargetPath);
    }

    private static List<Exception> Rollback(SaveBatchJournal journal, Action<string>? invalidateCache, bool recovering)
    {
        var errors = new List<Exception>();
        for (int i = journal.Entries.Count - 1; i >= 0; i--)
        {
            StagedEntry entry = journal.Entries[i];
            if (!recovering && !entry.Committed) continue;
            int before = errors.Count;
            try
            {
                ValidateEntry(entry, journal.Suffix);
                if (entry.HasBackup)
                {
                    // Keep the undo copy until the whole rollback is durable, including on a second crash.
                    string backup = entry.BackupPath;
                    if (!FilePresent(backup))
                    {
                        backup += RollbackFailedSuffix;
                        if (!FilePresent(backup)) throw new IOException("rollback backup missing");
                    }
                    DeleteWithRetry(entry.StagePath);
                    CopyFileAndFlush(backup, entry.StagePath);
                    ApplyStage(entry);
                }
                else
                {
                    DeleteWithRetry(entry.TargetPath);
                    AtomicFileIo.FsyncParentDirectory(entry.TargetPath);
                }
            }
            catch (Exception ex)
            {
                errors.Add(RollbackError(entry, ex));
            }
            try
            {
                invalidateCache?.Invoke(entry.TargetPath);
            }
            catch (Exception ex)
            {
                errors.Add(RollbackError(entry, ex));
            }
            if (errors.Count != before && entry.HasBackup)
                MarkRollbackFailedBackup(entry.BackupPath);
        }
        return errors;
    }

    private static IOException RollbackError(StagedEntry entry, Exception ex)
    {
        string message = $"rollback failed for '{RedactPathLabel(entry.TargetPath)}': {RedactErrorMessage(ex.Message, entry)}";
        Console.Error.WriteLine($"[SaveBatchTransaction] {message}");
        return new IOException(message, ex);
    }

    private static void MarkRollbackFailedBackup(string backupPath)
    {
        string markedPath = backupPath + RollbackFailedSuffix;
        try
        {
            EnsureSafeSavePath(backupPath, backupPath);
            EnsureSafeSavePath(markedPath, backupPath);
            if (!File.Exists(backupPath) || File.Exists(markedPath)) return;
            try
            {
                File.Move(backupPath, markedPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A locked backup may only allow creation of a separate protection marker.
                WriteAndFlush(markedPath, []);
            }
            AtomicFileIo.FsyncParentDirectory(backupPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // The journal still protects the original backup.
        }
    }

    private static void FinishRollback(SaveBatchJournal journal, string[] logs)
    {
        foreach (StagedEntry entry in journal.Entries)
            DeleteWithRetry(entry.StagePath);
        DeleteWithRetry(journal.Marker + ".tmp");
        // With no commit marker, retire the journal before discarding any undo data.
        RetireLogs(logs);
        foreach (StagedEntry entry in journal.Entries)
            DeleteBackups(entry);
    }

    private static void FinishCommit(SaveBatchJournal journal, string[] logs)
    {
        foreach (StagedEntry entry in journal.Entries)
            DeleteBackups(entry);
        // Removing the marker first would make a crash during cleanup look like an aborted batch.
        RetireLogs(logs);
        DeleteWithRetry(journal.Marker);
        AtomicFileIo.FsyncParentDirectory(journal.Marker);
    }

    private static void DeleteBackups(StagedEntry entry)
    {
        DeleteWithRetry(entry.BackupPath);
        DeleteWithRetry(entry.BackupPath + RollbackFailedSuffix);
    }

    private static void RetireLogs(string[] logs)
    {
        foreach (string log in logs)
        {
            DeleteWithRetry(log);
            AtomicFileIo.FsyncParentDirectory(log);
        }
    }

    private static IEnumerable<string> JournalFiles(string dir) =>
        Directory.EnumerateFiles(dir, "savebatch.tx*").Where(path =>
        {
            string name = Path.GetFileName(path);
            return (name.StartsWith(LogPrefix, AtomicFileIo.PathComparison)
                || name.StartsWith(PeerPrefix, AtomicFileIo.PathComparison))
                && !name.EndsWith(".tmp", AtomicFileIo.PathComparison);
        });

    private static string? SaveDirectory(string directoryOrFile)
    {
        if (string.IsNullOrWhiteSpace(directoryOrFile)) return null;
        string full = Path.GetFullPath(directoryOrFile);
        return Directory.Exists(full) ? Path.TrimEndingDirectorySeparator(full) : Path.GetDirectoryName(full);
    }

    private static bool IsDirectoryLeased(string directory)
    {
        string full = AtomicFileIo.NormalizePathKey(directory);
        return ActiveDirectoryLeases?.Contains(full) == true;
    }

    private static DirectoryLeaseScope AcquireDirectoryLeases(IEnumerable<string> directories)
    {
        string[] ordered = directories
            .Select(AtomicFileIo.NormalizePathKey)
            .Distinct(AtomicFileIo.PathComparer)
            .OrderBy(path => path, AtomicFileIo.PathComparer)
            .ToArray();
        var opened = new List<(string Directory, FileStream Stream, SemaphoreSlim Gate)>();
        var pendingGates = new List<SemaphoreSlim>();
        try
        {
            foreach (string directory in ordered)
            {
                if (IsDirectoryLeased(directory)) continue;
                RejectLinkedDirectories(directory);
                SemaphoreSlim gate = ProcessDirectoryGates.GetOrAdd(directory, static _ => new SemaphoreSlim(1, 1));
                gate.Wait();
                pendingGates.Add(gate);

                string lockPath = DirectoryLeasePath(directory);
                string lockDirectory = Path.GetDirectoryName(lockPath)!;
                RejectReparsePointIfPresent(lockDirectory);
                Directory.CreateDirectory(lockDirectory);
                RejectReparsePointIfPresent(lockDirectory);
                RejectReparsePointIfPresent(lockPath);

                FileStream? stream = null;
                Stopwatch? elapsed = null;
                int delayMs = 10;
                while (true)
                {
                    try
                    {
                        stream = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite,
                            FileShare.None, bufferSize: 1, FileOptions.WriteThrough);
                        break;
                    }
                    catch (Exception ex) when (IsLeaseContentionError(ex))
                    {
                        elapsed ??= Stopwatch.StartNew();
                        if (elapsed.Elapsed >= DirectoryLeaseTimeout)
                            throw;
                        int jitterMs = Random.Shared.Next(0, delayMs + 1);
                        Thread.Sleep(delayMs + jitterMs);
                        delayMs = Math.Min(delayMs * 2, 100);
                    }
                }
                pendingGates.RemoveAt(pendingGates.Count - 1);
                opened.Add((directory, stream!, gate));
            }

            if (opened.Count > 0)
            {
                ActiveDirectoryLeases ??= new HashSet<string>(AtomicFileIo.PathComparer);
                foreach ((string directory, _, _) in opened) ActiveDirectoryLeases.Add(directory);
            }
            return new DirectoryLeaseScope(opened);
        }
        catch
        {
            for (int i = pendingGates.Count - 1; i >= 0; i--) pendingGates[i].Release();
            for (int i = opened.Count - 1; i >= 0; i--)
            {
                opened[i].Stream.Dispose();
                ActiveDirectoryLeases?.Remove(opened[i].Directory);
                opened[i].Gate.Release();
            }
            if (ActiveDirectoryLeases is { Count: 0 }) ActiveDirectoryLeases = null;
            throw;
        }
    }

    private static bool IsLeaseContentionError(Exception ex) =>
        ex is UnauthorizedAccessException
        || (ex is IOException ioEx && (!OperatingSystem.IsWindows()
            || ioEx.HResult == ErrorSharingViolationHResult
            || ioEx.HResult == ErrorLockViolationHResult));

    private sealed class DirectoryLeaseScope : IDisposable
    {
        private readonly List<(string Directory, FileStream Stream, SemaphoreSlim Gate)> _leases;
        private bool _disposed;

        public DirectoryLeaseScope(List<(string Directory, FileStream Stream, SemaphoreSlim Gate)> leases) => _leases = leases;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            for (int i = _leases.Count - 1; i >= 0; i--)
            {
                try { _leases[i].Stream.Dispose(); }
                finally
                {
                    ActiveDirectoryLeases?.Remove(_leases[i].Directory);
                    _leases[i].Gate.Release();
                }
            }
            if (ActiveDirectoryLeases is { Count: 0 }) ActiveDirectoryLeases = null;
        }
    }

    private sealed class NoopLease : IDisposable
    {
        internal static readonly NoopLease Instance = new();
        public void Dispose() { }
    }

    /// <summary>Returns false if a dead owner's journal could not be safely resolved.</summary>
    internal static bool RecoverPendingTransactions(string directoryOrFile, Action<string>? invalidateCache = null)
    {
        try
        {
            string? dir = SaveDirectory(directoryOrFile);
            if (dir == null || !Directory.Exists(dir)) return true;
            if (IsDirectoryLeased(dir)) return RecoverPendingTransactionsCore(dir, invalidateCache);
            using var directoryLeases = AcquireDirectoryLeases([dir]);
            return RecoverPendingTransactionsCore(dir, invalidateCache);
        }
        catch (Exception ex) when (IsRecoveryError(ex))
        {
            return false;
        }
    }

    private static bool RecoverPendingTransactionsCore(string directoryOrFile, Action<string>? invalidateCache = null)
    {
        bool complete = true;
        try
        {
            string? dir = SaveDirectory(directoryOrFile);
            if (dir == null || !Directory.Exists(dir)) return true;
            RejectLinkedDirectories(dir);
            foreach (string path in JournalFiles(dir).ToArray())
            {
                try
                {
                    string name = Path.GetFileName(path);
                    string suffix = name[(name.StartsWith(LogPrefix, AtomicFileIo.PathComparison)
                        ? LogPrefix.Length : PeerPrefix.Length)..];
                    if (!TryParseArtifactPid(suffix, out int pid))
                        throw new IOException("Invalid journal name.");
                    if (IsProcessAlive(pid)) continue;
                    RecoverJournal(path, suffix, invalidateCache);
                }
                catch (Exception ex) when (IsRecoveryError(ex))
                {
                    complete = false;
                    Console.Error.WriteLine($"[SaveBatchTransaction] recovery incomplete for '{RedactPathLabel(path)}'");
                }
            }
            if (complete) RemoveAbandonedMetadata(dir);
        }
        catch (Exception ex) when (IsRecoveryError(ex))
        {
            return false;
        }
        return complete;
    }

    private static bool IsRecoveryError(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException;

    private static void RecoverJournal(string path, string suffix, Action<string>? invalidateCache)
    {
        EnsureSafeSavePath(path, path);
        byte[] bytes = BoundedFileReader.ReadBytes(path, MaxJournalBytes);
        SaveBatchJournal? journal = JsonSerializer.Deserialize(bytes, LwsmfJsonContext.Default.SaveBatchJournal);
        if (journal == null || journal.Version != JournalVersion || journal.Suffix != suffix
            || !Guid.TryParseExact(journal.TransactionId, "N", out _)
            || journal.Entries is not { Count: > 0 and <= MaxEntries })
            throw new IOException("Invalid save batch journal.");

        var targets = new HashSet<string>(AtomicFileIo.PathComparer);
        foreach (StagedEntry entry in journal.Entries)
        {
            if (entry == null || !targets.Add(entry.TargetPath))
                throw new IOException("Invalid or repeated save batch target.");
            ValidateEntry(entry, suffix);
        }

        string[] logs = journal.LogPaths();
        if (!logs.Contains(path, AtomicFileIo.PathComparer))
            throw new IOException("Journal outside its transaction directories.");
        using var directoryLeases = AcquireDirectoryLeases(logs.Select(path => Path.GetDirectoryName(path)!).Distinct(AtomicFileIo.PathComparer));
        using var locks = AtomicFileIo.AcquirePathLocks(targets.Concat(logs.Select(p => Path.GetDirectoryName(p)!)));
        if (!FilePresent(path)) return;
        foreach (string log in logs)
        {
            string dir = Path.GetDirectoryName(log)!;
            RejectLinkedDirectories(dir);
            if (!Directory.Exists(dir))
                throw new IOException("A save batch directory is unavailable.");
        }
        // Peer copies can outlive an interrupted publication or retirement of the anchor.
        if (!AtomicFileIo.PathComparer.Equals(path, logs[0]) && !FilePresent(logs[0]))
        {
            DeleteWithRetry(path);
            AtomicFileIo.FsyncParentDirectory(path);
            return;
        }
        // A path in untrusted JSON cannot by itself authorize changes in another directory.
        foreach (string log in logs)
        {
            EnsureSafeSavePath(log, log);
            if (!bytes.AsSpan().SequenceEqual(BoundedFileReader.ReadBytes(log, MaxJournalBytes)))
                throw new IOException("Save batch journals disagree.");
        }

        // Other processes can also discover the same dead owner on startup.
        using var ownership = RegularFileIo.OpenRead(logs[0], OperatingSystem.IsWindows() ? FileShare.Delete : FileShare.None);
        EnsureSafeSavePath(journal.Marker, logs[0]);
        if (FilePresent(journal.Marker))
        {
            foreach (StagedEntry entry in journal.Entries)
            {
                ValidateEntry(entry, suffix);
                if (FilePresent(entry.StagePath))
                    ApplyStage(entry);
                else
                    RegularFileIo.EnsureRegularFile(entry.TargetPath);
                try
                {
                    invalidateCache?.Invoke(entry.TargetPath);
                }
                catch (Exception ex)
                {
                    throw new IOException("Save batch cache invalidation failed.", ex);
                }
            }
            FinishCommit(journal, logs);
        }
        else
        {
            if (Rollback(journal, invalidateCache, recovering: true).Count != 0)
                throw new IOException("Incomplete save batch rollback.");
            FinishRollback(journal, logs);
        }
    }

    private static void RemoveAbandonedMetadata(string dir)
    {
        foreach (string path in Directory.EnumerateFiles(dir, "savebatch.tx*"))
        {
            string name = Path.GetFileName(path);
            bool temp = name.EndsWith(".tmp", AtomicFileIo.PathComparison);
            if (temp) name = name[..^4];
            string prefix = name.StartsWith(CommitPrefix, AtomicFileIo.PathComparison) ? CommitPrefix
                : temp && name.StartsWith(LogPrefix, AtomicFileIo.PathComparison) ? LogPrefix
                : temp && name.StartsWith(PeerPrefix, AtomicFileIo.PathComparison) ? PeerPrefix : "";
            if (prefix.Length == 0) continue;
            string suffix = name[prefix.Length..];
            if (!TryParseArtifactPid(suffix, out int pid) || IsProcessAlive(pid)) continue;
            if (FilePresent(Path.Combine(dir, LogPrefix + suffix))
                || FilePresent(Path.Combine(dir, PeerPrefix + suffix))) continue;
            EnsureSafeSavePath(path, path);
            DeleteWithRetry(path);
        }
    }

    /// <summary>
    /// Startup sweep of residual .stage.* / .txbak.* files left by a crashed save batch.
    /// Preserves rollback-failed backups, files younger than 5 minutes, and artifacts owned by live PIDs.
    /// </summary>
    public static int CleanupStaleArtifacts(string directoryOrFile)
    {
        return TryCleanupStaleArtifacts(directoryOrFile, out int removed, out _) ? removed : 0;
    }

    internal static bool TryCleanupStaleArtifacts(string directoryOrFile, out int removed, out string error)
    {
        removed = 0;
        error = "";
        try
        {
            string? dir = SaveDirectory(directoryOrFile);
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return true;
            IDisposable directoryLeases = IsDirectoryLeased(dir)
                ? NoopLease.Instance
                : AcquireDirectoryLeases([dir]);
            using (directoryLeases)
            {
                if (!RecoverPendingTransactionsCore(dir))
                {
                    error = "unresolved save transaction";
                    return false;
                }
                if (JournalFiles(dir).Any())
                {
                    error = "save transaction is still pending";
                    return false;
                }
                removed = CleanupStaleArtifactsCore(dir);
            }
            return true;
        }
        catch (Exception ex) when (IsRecoveryError(ex))
        {
            error = "save recovery is unavailable";
            return false;
        }
    }

    private static int CleanupStaleArtifactsCore(string dir)
    {
        DateTime nowUtc = DateTime.UtcNow;
        int removed = 0;
        try
        {
            foreach (string file in Directory.EnumerateFiles(dir))
            {
                string name = Path.GetFileName(file);
                if (name.StartsWith("savebatch.tx", AtomicFileIo.PathComparison)
                    || name.Contains(RollbackFailedSuffix, StringComparison.Ordinal))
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

                string suffix = name[markerEnd..];
                if (File.Exists(Path.Combine(dir, LogPrefix + suffix))
                    || File.Exists(Path.Combine(dir, PeerPrefix + suffix))
                    || File.Exists(Path.Combine(dir, CommitPrefix + suffix))) continue;
                try
                {
                    EnsureSafeSavePath(file, file);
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
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or UnauthorizedAccessException
                                   or NotSupportedException or InvalidOperationException)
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
                File.Delete(path);
                return;
            }
            catch (DirectoryNotFoundException)
            {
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

    private static void ValidateEntry(StagedEntry entry, string suffix)
    {
        string target = entry.TargetPath;
        if (string.IsNullOrWhiteSpace(target) || !Path.IsPathFullyQualified(target)
            || !string.Equals(Path.GetFullPath(target), target, StringComparison.Ordinal)
            || entry.StagePath != $"{target}.stage.{suffix}"
            || entry.BackupPath != $"{target}.txbak.{suffix}")
            throw new IOException("Invalid transaction paths.");
        string name = Path.GetFileName(target);
        if (name.Length == 0 || name.StartsWith("savebatch.tx", AtomicFileIo.PathComparison)
            || name.Contains(".stage.", AtomicFileIo.PathComparison)
            || name.Contains(".txbak.", AtomicFileIo.PathComparison)
            || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
            || (OperatingSystem.IsWindows() && (name.EndsWith(' ') || name.EndsWith('.'))))
            throw new IOException("Invalid transaction target.");
        EnsureSafeSavePath(target, target);
        EnsureSafeSavePath(entry.StagePath, target);
        bool backupExists = EnsureSafeSavePath(entry.BackupPath, target);
        bool markedExists = EnsureSafeSavePath(entry.BackupPath + RollbackFailedSuffix, target);
        if (!entry.HasBackup && (backupExists || markedExists))
            throw new IOException("Unexpected backup for new save batch target.");
    }

    private static bool EnsureSafeSavePath(string candidatePath, string anchorPath)
    {
        string full = Path.GetFullPath(candidatePath);
        string? dir = Path.GetDirectoryName(Path.GetFullPath(anchorPath));
        if (string.IsNullOrEmpty(dir) || !AtomicFileIo.PathComparer.Equals(Path.GetDirectoryName(full), dir))
            throw new IOException("Refusing save path outside target save directory.");
        RegularFileIo.EnsureDirectoryChain(dir);
        return RejectReparsePointIfPresent(full).HasValue;
    }

    private static void RejectLinkedDirectories(string dir)
    {
        RegularFileIo.EnsureDirectoryChain(dir);
    }

    // File.Exists also returns false for inaccessible paths. Only absence permits a rollback decision.
    private static bool FilePresent(string path)
    {
        FileAttributes? attrs = RejectReparsePointIfPresent(path);
        if (attrs == null) return false;
        if ((attrs & (FileAttributes.Directory | FileAttributes.Device)) != 0)
            throw new IOException($"Expected regular save file: {RedactPathLabel(path)}");
        return true;
    }

    private static FileAttributes? RejectReparsePointIfPresent(string path)
    {
        FileAttributes? attrs;
        try
        {
            attrs = File.GetAttributes(path);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            attrs = null;
        }
        if ((attrs.HasValue && (attrs.Value & FileAttributes.ReparsePoint) != 0)
            || new FileInfo(path).LinkTarget != null)
            throw new IOException($"Refusing linked save path: {RedactPathLabel(path)}");
        return attrs;
    }

    private static void CopyFileAndFlush(string sourcePath, string destPath)
    {
        RejectReparsePointIfPresent(destPath);
        using var src = RegularFileIo.OpenRead(sourcePath, FileShare.ReadWrite);
        using var dst = new FileStream(destPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        src.CopyTo(dst);
        dst.Flush(flushToDisk: true);
    }
}
