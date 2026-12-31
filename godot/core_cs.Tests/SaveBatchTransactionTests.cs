using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Lwsmf.Core;
using Xunit;
using Entry = Lwsmf.Core.SaveBatchTransaction.StagedEntry;
using Journal = Lwsmf.Core.SaveBatchTransaction.SaveBatchJournal;

namespace Lwsmf.Core.Tests;

public sealed class SaveBatchTransactionTests : IDisposable
{
    private readonly string _dir = AuditTestFixtures.CreateTempDir("save_batch");

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string Target(string name) => Path.Combine(_dir, name);

    private static Journal NewJournal(int pid = 999_999) => new()
    {
        Version = 1,
        Pid = pid,
        CreatedUnixMs = DateTimeOffset.UtcNow.AddMinutes(-15).ToUnixTimeMilliseconds(),
        TransactionId = Guid.NewGuid().ToString("N"),
        Entries = [],
    };

    private Entry Add(Journal journal, string name, string? original, bool applied)
    {
        string path = Target(name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var entry = new Entry
        {
            TargetPath = path,
            StagePath = $"{path}.stage.{journal.Suffix}",
            BackupPath = $"{path}.txbak.{journal.Suffix}",
            HasBackup = original != null,
        };
        journal.Entries.Add(entry);
        if (original != null)
        {
            File.WriteAllText(entry.BackupPath, original);
            File.WriteAllText(path, original);
        }
        File.WriteAllText(applied ? path : entry.StagePath, "new " + name);
        return entry;
    }

    private string Persist(Journal journal, bool committed = false)
    {
        string log = Target("savebatch.txlog." + journal.Suffix);
        File.WriteAllBytes(log, JsonSerializer.SerializeToUtf8Bytes(journal, LwsmfJsonContext.Default.SaveBatchJournal));
        if (committed) File.WriteAllText(Target("savebatch.txcommit." + journal.Suffix), "1");
        return log;
    }

    private void AgeFiles()
    {
        foreach (string file in Directory.GetFiles(_dir))
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddMinutes(-10));
    }

    private void AssertOnlyFiles(params string[] paths) =>
        Assert.Equal(paths.Order(), Directory.GetFiles(_dir, "*", SearchOption.AllDirectories).Order());

    [Fact]
    public void BeforeMarkerRestoresOverwritesAndRemovesNewTargetsInReverseOrder()
    {
        Journal journal = NewJournal();
        Entry slot = Add(journal, "save_01.json", "old slot", applied: true);
        Entry created = Add(journal, "save_02.json", null, applied: true);
        Entry system = Add(journal, "System.json", "old system", applied: false);
        Entry pending = Add(journal, "save_03.json", null, applied: false);
        Persist(journal);
        File.WriteAllText(journal.Marker + ".tmp", "1");
        var invalidated = new List<string>();

        Assert.True(SaveBatchTransaction.RecoverPendingTransactions(slot.TargetPath, invalidated.Add));

        Assert.Equal([pending.TargetPath, system.TargetPath, created.TargetPath, slot.TargetPath], invalidated);
        Assert.Equal("old slot", File.ReadAllText(slot.TargetPath));
        Assert.Equal("old system", File.ReadAllText(system.TargetPath));
        AssertOnlyFiles(slot.TargetPath, system.TargetPath);
        Assert.True(SaveBatchTransaction.RecoverPendingTransactions(_dir, invalidated.Add));
        Assert.Equal(4, invalidated.Count);
    }

    [Fact]
    public void AfterMarkerAppliesRemainingStagesInOrderBeforeDiscardingBackups()
    {
        Journal journal = NewJournal();
        Entry slot = Add(journal, "save_01.json", "old slot", applied: true);
        Entry system = Add(journal, "System.json", "old system", applied: false);
        Entry created = Add(journal, "save_02.json", null, applied: false);
        string log = Persist(journal, committed: true);
        var invalidated = new List<string>();

        Assert.True(SaveBatchTransaction.RecoverPendingTransactions(_dir, path =>
        {
            Assert.True(File.Exists(log));
            Assert.True(File.Exists(journal.Marker));
            Assert.True(File.Exists(slot.BackupPath));
            Assert.True(File.Exists(system.BackupPath));
            Assert.Equal("new " + Path.GetFileName(path), File.ReadAllText(path));
            invalidated.Add(path);
        }));

        Assert.Equal([slot.TargetPath, system.TargetPath, created.TargetPath], invalidated);
        AssertOnlyFiles(slot.TargetPath, system.TargetPath, created.TargetPath);
    }

    [Fact]
    public void AfterMarkerResumesInterruptedCleanupWithoutUndoingCommittedFiles()
    {
        Journal journal = NewJournal();
        Entry slot = Add(journal, "save_01.json", "old slot", applied: true);
        Entry system = Add(journal, "System.json", "old system", applied: true);
        Persist(journal, committed: true);
        File.Delete(slot.BackupPath);

        Assert.True(SaveBatchTransaction.RecoverPendingTransactions(_dir));
        Assert.Equal("new save_01.json", File.ReadAllText(slot.TargetPath));
        Assert.Equal("new System.json", File.ReadAllText(system.TargetPath));
        AssertOnlyFiles(slot.TargetPath, system.TargetPath);

        File.WriteAllText(journal.Marker, "1");
        Assert.True(SaveBatchTransaction.RecoverPendingTransactions(_dir));
        AssertOnlyFiles(slot.TargetPath, system.TargetPath);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void StartupRecoversAgedBatchBeforeSweepingOrphans(bool committed)
    {
        Journal journal = NewJournal();
        Entry slot = Add(journal, "save_01.json", "old slot", applied: true);
        Entry system = Add(journal, "System.json", "old system", applied: false);
        Persist(journal, committed);
        File.WriteAllText(Target("unrelated.stage.999999.1234.orphan"), "orphan");
        AgeFiles();

        Assert.Equal(1, SaveBatchTransaction.CleanupStaleArtifacts(slot.TargetPath));

        Assert.Equal(committed ? "new save_01.json" : "old slot", File.ReadAllText(slot.TargetPath));
        Assert.Equal(committed ? "new System.json" : "old system", File.ReadAllText(system.TargetPath));
        AssertOnlyFiles(slot.TargetPath, system.TargetPath);
    }

    [Fact]
    public void LiveOwnerKeepsAgedJournalMarkerStagesAndBackups()
    {
        Journal journal = NewJournal(Environment.ProcessId);
        Entry entry = Add(journal, "System.json", "old system", applied: false);
        string log = Persist(journal, committed: true);
        AgeFiles();

        Assert.Equal(0, SaveBatchTransaction.CleanupStaleArtifacts(_dir));
        var tx = new SaveBatchTransaction();
        tx.StageBytes(entry.TargetPath, [1]);
        Assert.Throws<IOException>(() => tx.Commit());
        Assert.Equal("old system", File.ReadAllText(entry.TargetPath));
        Assert.Equal("new System.json", File.ReadAllText(entry.StagePath));
        Assert.Equal("old system", File.ReadAllText(entry.BackupPath));
        AssertOnlyFiles(entry.TargetPath, entry.StagePath, entry.BackupPath, log, journal.Marker);
    }

    [Fact]
    public void FailedRecoveryKeepsUndoCopiesAndRetriesMarkedBackup()
    {
        Journal journal = NewJournal();
        Entry slot = Add(journal, "save_01.json", "old slot", applied: true);
        Entry system = Add(journal, "System.json", "old system", applied: true);
        string log = Persist(journal);
        File.Delete(system.TargetPath);
        Directory.CreateDirectory(system.TargetPath);
        AgeFiles();

        Assert.Equal(0, SaveBatchTransaction.CleanupStaleArtifacts(_dir));
        string marked = system.BackupPath + SaveBatchTransaction.RollbackFailedSuffix;
        Assert.Equal("old system", File.ReadAllText(marked));
        Assert.Equal("old slot", File.ReadAllText(slot.TargetPath));
        Assert.Equal("old slot", File.ReadAllText(slot.BackupPath));
        Assert.True(File.Exists(log));

        Directory.Delete(system.TargetPath);
        Assert.True(SaveBatchTransaction.RecoverPendingTransactions(_dir));
        Assert.Equal("old system", File.ReadAllText(system.TargetPath));
        Assert.Equal("old slot", File.ReadAllText(slot.TargetPath));
        AssertOnlyFiles(slot.TargetPath, system.TargetPath);
    }

    [Fact]
    public void FailedRollForwardKeepsDecisionAndUnappliedStagesForRetry()
    {
        Journal journal = NewJournal();
        Entry slot = Add(journal, "save_01.json", "old slot", applied: false);
        Entry system = Add(journal, "System.json", "old system", applied: false);
        string log = Persist(journal, committed: true);
        AgeFiles();
        Assert.False(SaveBatchTransaction.RecoverPendingTransactions(_dir, _ => throw new InvalidOperationException()));
        Assert.Equal("new save_01.json", File.ReadAllText(slot.TargetPath));
        AssertOnlyFiles(log, journal.Marker, slot.TargetPath, slot.BackupPath,
            system.TargetPath, system.StagePath, system.BackupPath);

        Assert.Equal(0, SaveBatchTransaction.CleanupStaleArtifacts(_dir));
        Assert.Equal("new System.json", File.ReadAllText(system.TargetPath));
        AssertOnlyFiles(slot.TargetPath, system.TargetPath);
    }

    [Fact]
    public void CommitRecoversBeforeTakingBackupSnapshot()
    {
        Journal journal = NewJournal();
        Entry entry = Add(journal, "save_01.json", SaveCodec.ToJson(new SaveState { PlayFrames = 12 }), applied: true);
        Persist(journal);

        var tx = new SaveBatchTransaction();
        tx.StageSave(entry.TargetPath, new SaveState { PlayFrames = 34 });
        var invalidated = new List<string>();
        tx.Commit(invalidated.Add);

        Assert.Equal([entry.TargetPath, entry.TargetPath + ".bak", entry.TargetPath], invalidated);
        Assert.Equal(12, SaveCodec.Read(entry.TargetPath + ".bak")!.PlayFrames);
        Assert.Equal(34, SaveCodec.Read(entry.TargetPath)!.PlayFrames);
        AssertOnlyFiles(entry.TargetPath, entry.TargetPath + ".bak");
    }

    [Fact]
    public void CommitPublishesOrderedJournalAndPeerBeforeFirstMoveAndCleansAllMetadata()
    {
        string slot = Target("save_01.json");
        string system = Target(Path.Combine("other", "System.json"));
        File.WriteAllText(slot, "original");
        var tx = new SaveBatchTransaction();
        tx.StageBytes(slot, [1]);
        tx.StageBytes(system, [2]);
        tx.StageBytes(slot, [3]);
        var moves = new List<string>();
        tx.Commit(onBeforeCommit: path =>
        {
            string log = Assert.Single(Directory.GetFiles(_dir, "savebatch.txlog.*"));
            string peer = Assert.Single(Directory.GetFiles(Path.GetDirectoryName(system)!, "savebatch.txpeer.*"));
            byte[] bytes = File.ReadAllBytes(log);
            Assert.Equal(bytes, File.ReadAllBytes(peer));
            Journal journal = JsonSerializer.Deserialize(bytes, LwsmfJsonContext.Default.SaveBatchJournal)!;
            Assert.Equal(1, journal.Version);
            Assert.Equal(Environment.ProcessId, journal.Pid);
            Assert.True(journal.CreatedUnixMs > 0);
            Assert.True(Guid.TryParseExact(journal.TransactionId, "N", out _));
            Assert.Equal(Target("savebatch.txlog." + journal.Suffix), log);
            Assert.False(File.Exists(journal.Marker));
            Assert.Equal([slot, system], journal.Entries.Select(e => e.TargetPath));
            Assert.True(journal.Entries[0].HasBackup);
            Assert.False(journal.Entries[1].HasBackup);
            Assert.Equal("original", File.ReadAllText(journal.Entries[0].BackupPath));
            if (path == slot)
            {
                Assert.Equal("original", File.ReadAllText(slot));
                Assert.All(journal.Entries, e => Assert.True(File.Exists(e.StagePath)));
            }
            moves.Add(path);
        });

        Assert.Equal([slot, system], moves);
        Assert.Equal(new byte[] { 3 }, File.ReadAllBytes(slot));
        Assert.Equal(new byte[] { 2 }, File.ReadAllBytes(system));
        AssertOnlyFiles(slot, system);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RecoveryFromPeerHonorsTheSingleAnchorDecision(bool committed)
    {
        Journal journal = NewJournal();
        Entry slot = Add(journal, "save_01.json", "old slot", applied: true);
        string name = Path.Combine("other", "System.json");
        Entry system = Add(journal, name, "old system", applied: false);
        string log = Persist(journal, committed);
        File.Copy(log, Target(Path.Combine("other", "savebatch.txpeer." + journal.Suffix)));
        Assert.True(SaveBatchTransaction.RecoverPendingTransactions(system.TargetPath));

        Assert.Equal(committed ? "new save_01.json" : "old slot", File.ReadAllText(slot.TargetPath));
        Assert.Equal(committed ? "new " + name : "old system", File.ReadAllText(system.TargetPath));
        AssertOnlyFiles(slot.TargetPath, system.TargetPath);
    }

    [Fact]
    public void UnavailableAnchorDirectoryPreservesThePeerAndAgedUndoCopy()
    {
        Journal journal = NewJournal();
        journal.Add(Target(Path.Combine("unavailable", "save_01.json")), [1]);
        Entry entry = Add(journal, "System.json", "original", applied: true);
        string peer = Target("savebatch.txpeer." + journal.Suffix);
        File.Move(Persist(journal), peer);
        AgeFiles();

        Assert.Equal(0, SaveBatchTransaction.CleanupStaleArtifacts(_dir));
        Assert.Equal("original", File.ReadAllText(entry.BackupPath));
        Assert.Equal("new System.json", File.ReadAllText(entry.TargetPath));
        AssertOnlyFiles(peer, entry.TargetPath, entry.BackupPath);
    }

    [Fact]
    public void RollbackAggregatesRestoreAndCallbackFailuresAndContinuesToFirstMove()
    {
        string a = Target("a.json"), b = Target("b.json"), c = Target("c.json"), d = Target("d.json");
        var tx = new SaveBatchTransaction();
        foreach (string path in new[] { a, b, c, d })
        {
            File.WriteAllText(path, "original");
            tx.StageBytes(path, [1]);
        }

        var rolledBack = new List<string>();
        bool abort = false;
        IOException failure = Assert.Throws<IOException>(() => tx.Commit(invalidateCache: path =>
        {
            if (!abort) return;
            rolledBack.Add(path);
            if (path == c || path == b) throw new InvalidOperationException("cache " + Path.GetFileName(path));
        }, onBeforeCommit: path =>
        {
            if (path != d) return;
            abort = true;
            File.Delete(c);
            Directory.CreateDirectory(c);
            throw new IOException("stop before d");
        }));

        var errors = Assert.IsType<AggregateException>(failure.InnerException).InnerExceptions;
        Assert.Equal(4, errors.Count);
        Assert.Equal("stop before d", errors[0].Message);
        Assert.Contains("c.json", errors[1].Message);
        Assert.Contains("cache c.json", errors[2].Message);
        Assert.Contains("cache b.json", errors[3].Message);
        Assert.Equal([c, b, a], rolledBack);
        Assert.Equal("original", File.ReadAllText(a));
        Assert.Equal("original", File.ReadAllText(b));
        Assert.Equal("original", File.ReadAllText(d));
        Assert.Single(Directory.GetFiles(_dir, "savebatch.txlog.*"));
        Assert.Empty(Directory.GetFiles(_dir, "*.stage.*"));
        string backup = Assert.Single(Directory.GetFiles(_dir, "c.json.txbak.*.rollback_failed"));
        Assert.Equal("original", File.ReadAllText(backup));
    }

    [Fact]
    public void FailedMoveBeforeMarkerRestoresAllEarlierMovesAndLeavesNoMetadata()
    {
        string slot = Target("save_01.json"), system = Target("System.json");
        File.WriteAllText(slot, "original");
        var tx = new SaveBatchTransaction();
        tx.StageBytes(slot, [1]);
        tx.StageBytes(system, [2]);
        Assert.Throws<FileNotFoundException>(() => tx.Commit(onBeforeCommit: path =>
        {
            if (path == system)
                File.Delete(Assert.Single(Directory.GetFiles(_dir, "System.json.stage.*")));
        }));

        Assert.Equal("original", File.ReadAllText(slot));
        AssertOnlyFiles(slot);
    }

    [Fact]
    public void MarkerPublicationFailureAfterLastMoveRollsBackEveryTarget()
    {
        string slot = Target("save_01.json"), system = Target("System.json");
        File.WriteAllText(slot, "original");
        var tx = new SaveBatchTransaction();
        tx.StageBytes(slot, [1]);
        tx.StageBytes(system, [2]);
        var invalidated = new List<string>();
        Assert.Throws<IOException>(() => tx.Commit(path =>
        {
            invalidated.Add(path);
            if (invalidated.Count != 2) return;
            Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(slot));
            Assert.Equal(new byte[] { 2 }, File.ReadAllBytes(system));
            string log = Assert.Single(Directory.GetFiles(_dir, "savebatch.txlog.*"));
            string marker = log.Replace("savebatch.txlog.", "savebatch.txcommit.");
            Assert.False(File.Exists(marker));
            File.WriteAllText(marker + ".tmp", "occupied");
        }));

        Assert.Equal([slot, system, system, slot], invalidated);
        Assert.Equal("original", File.ReadAllText(slot));
        AssertOnlyFiles(slot);
    }

    [Theory]
    [InlineData("marker")]
    [InlineData("stage")]
    [InlineData("missingTarget")]
    [InlineData("unexpectedBackup")]
    public void AmbiguousRecoveryStatePreservesTheJournalAndBackup(string invalid)
    {
        Journal journal = NewJournal();
        Entry slot = Add(journal, "save_01.json", "old", applied: invalid != "stage");
        if (invalid == "unexpectedBackup") slot.HasBackup = false;
        string log = Persist(journal, committed: invalid is "stage" or "missingTarget");
        if (invalid == "marker") Directory.CreateDirectory(journal.Marker);
        if (invalid == "stage")
        {
            File.Delete(slot.StagePath);
            Directory.CreateDirectory(slot.StagePath);
        }
        if (invalid == "missingTarget") File.Delete(slot.TargetPath);
        AgeFiles();

        Assert.False(SaveBatchTransaction.RecoverPendingTransactions(_dir));
        Assert.Equal(0, SaveBatchTransaction.CleanupStaleArtifacts(_dir));
        Assert.True(File.Exists(log));
        Assert.Equal("old", File.ReadAllText(slot.BackupPath));
        if (invalid == "missingTarget") Assert.False(File.Exists(slot.TargetPath));
        else Assert.Equal(invalid == "stage" ? "old" : "new save_01.json", File.ReadAllText(slot.TargetPath));
    }

    [Fact]
    public void LinkedAncestorRejectsBothNewWritesAndRecovery()
    {
        string real = Target("real"), link = Target("link");
        Directory.CreateDirectory(Path.Combine(real, "saves"));
        try
        {
            Directory.CreateSymbolicLink(link, real);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return;
        }
        string name = Path.Combine("link", "saves", "save_01.json");
        var tx = new SaveBatchTransaction();
        tx.StageBytes(Target(name), [1]);
        Assert.Throws<IOException>(() => tx.Commit());
        Assert.Empty(Directory.GetFiles(Path.Combine(real, "saves")));

        Journal journal = NewJournal();
        Entry entry = Add(journal, name, "original", applied: true);
        File.Move(Persist(journal), journal.LogPaths()[0]);
        File.SetLastWriteTimeUtc(entry.BackupPath, DateTime.UtcNow.AddMinutes(-10));
        Assert.False(SaveBatchTransaction.RecoverPendingTransactions(entry.TargetPath));
        Assert.Equal(0, SaveBatchTransaction.CleanupStaleArtifacts(entry.TargetPath));
        Assert.Equal("new " + name, File.ReadAllText(entry.TargetPath));
        Assert.Equal("original", File.ReadAllText(entry.BackupPath));
    }

    [Theory]
    [InlineData("target")]
    [InlineData("stage")]
    [InlineData("backup")]
    [InlineData("foreign")]
    [InlineData("duplicate")]
    public void UntrustedPathsRejectWholeJournalBeforeAnyMove(string invalid)
    {
        Journal journal = NewJournal();
        Entry first = Add(journal, "save_01.json", "original", applied: false);
        Entry second = Add(journal, "System.json", "old system", applied: false);
        string other = Target(Path.Combine("other", "outside.json"));
        Directory.CreateDirectory(Path.GetDirectoryName(other)!);
        File.WriteAllText(other, "untouched");
        string target = invalid switch
        {
            "target" => Target(Path.Combine("other", "..", "outside.json")),
            "foreign" => other,
            "duplicate" => first.TargetPath,
            _ => second.TargetPath,
        };
        journal.Entries[1] = new Entry
        {
            TargetPath = target,
            StagePath = invalid == "stage" ? other : $"{target}.stage.{journal.Suffix}",
            BackupPath = invalid == "backup" ? other : $"{target}.txbak.{journal.Suffix}",
            HasBackup = true,
        };
        string log = Persist(journal, committed: true);
        AgeFiles();

        Assert.False(SaveBatchTransaction.RecoverPendingTransactions(_dir));
        Assert.Equal(0, SaveBatchTransaction.CleanupStaleArtifacts(_dir));
        Assert.Equal("untouched", File.ReadAllText(other));
        Assert.Equal("original", File.ReadAllText(first.TargetPath));
        Assert.Equal("old system", File.ReadAllText(second.TargetPath));
        AssertOnlyFiles(first.TargetPath, first.StagePath, first.BackupPath, second.TargetPath,
            second.StagePath, second.BackupPath, other, log, journal.Marker);
    }

    [Theory]
    [InlineData("truncated")]
    [InlineData("pid")]
    [InlineData("version")]
    [InlineData("missingBackupFlag")]
    [InlineData("oversized")]
    public void InvalidJournalBlocksCommitAndProtectsAgedArtifacts(string invalid)
    {
        Journal journal = NewJournal();
        Entry slot = Add(journal, "save_01.json", "old", applied: true);
        string log = Persist(journal);
        string json = File.ReadAllText(log);
        File.WriteAllText(log, invalid switch
        {
            "pid" => json.Replace("\"Pid\":999999", "\"Pid\":1"),
            "version" => json.Replace("\"Version\":1", "\"Version\":9"),
            "missingBackupFlag" => json.Replace(",\"HasBackup\":true", ""),
            "oversized" => json + new string(' ', 1024 * 1024),
            _ => json[..^1],
        });
        AgeFiles();
        Assert.Equal(0, SaveBatchTransaction.CleanupStaleArtifacts(_dir));
        var tx = new SaveBatchTransaction();
        tx.StageBytes(slot.TargetPath, [1]);
        Assert.Throws<IOException>(() => tx.Commit());
        Assert.Equal("new save_01.json", File.ReadAllText(slot.TargetPath));
        Assert.Equal("old", File.ReadAllText(slot.BackupPath));
        AssertOnlyFiles(slot.TargetPath, slot.BackupPath, log);
    }

    [Theory]
    [InlineData("journal")]
    [InlineData("marker")]
    [InlineData("target")]
    [InlineData("stage")]
    [InlineData("backup")]
    public void RecoveryRejectsSymbolicLinks(string component)
    {
        Journal journal = NewJournal();
        Entry entry = Add(journal, "save_01.json", "old", applied: false);
        string log = Persist(journal, committed: true);
        string link = component switch
        {
            "journal" => log,
            "marker" => journal.Marker,
            "target" => entry.TargetPath,
            "stage" => entry.StagePath,
            _ => entry.BackupPath,
        };
        string original = Target("outside.json");
        File.Move(link, original);
        try
        {
            File.CreateSymbolicLink(link, original);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return;
        }
        byte[] untouched = File.ReadAllBytes(original);
        Assert.False(SaveBatchTransaction.RecoverPendingTransactions(_dir));
        Assert.Equal(0, SaveBatchTransaction.CleanupStaleArtifacts(_dir));
        Assert.Equal(untouched, File.ReadAllBytes(original));
        Assert.NotNull(new FileInfo(link).LinkTarget);
        AssertOnlyFiles(entry.TargetPath, entry.StagePath, entry.BackupPath, log, journal.Marker, original);
    }

    [Fact]
    public void UnresolvedStartupRecoveryBlocksWritesUntilTheLockedTargetIsReleased()
    {
        string path = Target("save_01.json");
        SaveState original = new() { MapId = 1005, MapFile = "SampleMapA.mps", PlayFrames = 7 };
        File.WriteAllText(path, SaveCodec.ToJson(original));
        Journal journal = NewJournal();
        Entry entry = Add(journal, "save_01.json", SaveCodec.ToJson(original), applied: false);
        Persist(journal, committed: true);

        using (var targetLock = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.False(SaveBatchTransaction.TryCleanupStaleArtifacts(_dir, out _, out string startupError));
            Assert.Contains("transaction", startupError, StringComparison.OrdinalIgnoreCase);
            Assert.Throws<IOException>(() => SaveCodec.Write(path, new SaveState { PlayFrames = 8 }));
        }

        Assert.True(SaveBatchTransaction.TryCleanupStaleArtifacts(_dir, out _, out string retryError), retryError);
        SaveCodec.Write(path, new SaveState { MapId = 1005, MapFile = "SampleMapA.mps", PlayFrames = 8 });
        Assert.Equal(8, SaveCodec.Read(path)!.PlayFrames);
        Assert.False(File.Exists(entry.StagePath));
    }

    [Fact]
    public async Task DirectoryLeaseSerializesConcurrentCommitsAndRejectsExternalContention()
    {
        string path = Target("save_01.json");
        string leasePath = SaveBatchTransaction.DirectoryLeasePath(_dir);
        Directory.CreateDirectory(Path.GetDirectoryName(leasePath)!);
        using (var externalLease = new FileStream(leasePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            var blocked = new SaveBatchTransaction();
            blocked.StageBytes(path, [1]);
            Task blockedCommit = Task.Run(() => blocked.Commit());
            Thread.Sleep(250);
            Assert.False(blockedCommit.IsCompleted);
            externalLease.Dispose();
            await blockedCommit.WaitAsync(TimeSpan.FromSeconds(10));
        }

        var first = new SaveBatchTransaction();
        var second = new SaveBatchTransaction();
        first.StageBytes(path, [2]);
        second.StageBytes(path, [3]);
        using var firstEntered = new ManualResetEventSlim();
        using var releaseFirst = new ManualResetEventSlim();
        using var secondEntered = new ManualResetEventSlim();
        int active = 0;
        int maxActive = 0;
        void TrackEntry(ManualResetEventSlim entered, bool hold)
        {
            entered.Set();
            int current = Interlocked.Increment(ref active);
            int observed;
            do
            {
                observed = Volatile.Read(ref maxActive);
                if (current <= observed) break;
            } while (Interlocked.CompareExchange(ref maxActive, current, observed) != observed);
            if (hold) releaseFirst.Wait(TimeSpan.FromSeconds(10));
            Interlocked.Decrement(ref active);
        }

        Task firstCommit = Task.Run(() => first.Commit(onBeforeCommit: _ => TrackEntry(firstEntered, hold: true)));
        Assert.True(firstEntered.Wait(TimeSpan.FromSeconds(10)));
        Task secondCommit = Task.Run(() => second.Commit(onBeforeCommit: _ => TrackEntry(secondEntered, hold: false)));
        await Task.Delay(250);
        Assert.False(secondEntered.IsSet);
        releaseFirst.Set();
        await Task.WhenAll(firstCommit, secondCommit).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, maxActive);
    }
}
