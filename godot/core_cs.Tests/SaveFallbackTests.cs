using System;
using System.IO;
using Lwsmf.Core;
using Xunit;

namespace Lwsmf.Core.Tests;

public sealed class SaveFallbackTests : IDisposable
{
    private readonly string _dir = AuditTestFixtures.CreateTempDir("save_fallback");
    private readonly TestVmSession _vm = new();
    private readonly TestGameView _view = new();
    private readonly SaveSlotStore _store;
    private string Slot => Path.Combine(_dir, "save_01.json");

    public SaveFallbackTests() => _store = new SaveSlotStore(_vm, _view, Slot);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static SaveState Progress(int frames) => new()
    {
        MapId = 1005, MapFile = "SampleMapA.mps", PlayFrames = frames, Vars = [0, frames]
    };

    private static void WriteTwoVersions(string path)
    {
        SaveCodec.Write(path, Progress(100));
        SaveCodec.Write(path, Progress(200));
        Assert.Equal(100, SaveCodec.Read(path + ".bak")!.PlayFrames);
    }

    private static FileStream LockFile(string path) =>
        new(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

    private GameSession CreateSession()
    {
        string programs = Path.Combine(_dir, "programs.json");
        File.WriteAllText(programs, """
            {
              "common_events": [],
              "maps": [{ "id": 1005, "file": "SampleMapA.mps", "width": 10, "height": 10, "events": [] }]
            }
            """);
        return new GameSession(_vm, _view, programs, Slot);
    }

    private int? SlotOp(byte opcode, int index, int value = 0) => _store.HandleSaveLoad(
        new SaveOp { Opcode = opcode, File = new SaveTarget(1), Address = Magic.VarBase + index, Value = value },
        0, _ => { }, _ => { }, (_, _) => false);

    [Fact]
    public void ReadWithSource_LockedMainReportsIoErrorDespiteValidBackup()
    {
        WriteTwoVersions(Slot);
        using (LockFile(Slot))
        {
            SaveReadResult read = SaveCodec.ReadWithSource(Slot);
            Assert.Equal(SaveReadStatus.IoError, read.Status);
            Assert.Null(read.State);
            Assert.Equal(SaveSlotSource.None, read.Source);
            Assert.Equal(SaveAuditSource.NativeMain, read.Audit?.SourceKind);
            Assert.NotEmpty(read.Error);
            Assert.Null(SaveCodec.Read(Slot));
        }

        Assert.Equal(200, SaveCodec.Read(Slot)!.PlayFrames);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReadCachedSave_LockedMainRetriesWithinFrameWithoutCachingBackupOrError(bool warmPreviousVersion)
    {
        SaveCodec.Write(Slot, Progress(100));
        if (warmPreviousVersion) Assert.Equal(100, SlotOp(221, 1));
        SaveCodec.Write(Slot, Progress(200));
        // Ensure the newer main has a distinct timestamp so a warm prior entry misses cache.
        File.SetLastWriteTimeUtc(Slot, File.GetLastWriteTimeUtc(Slot).AddSeconds(2));

        _store.BeginFrameStatCache();
        try
        {
            using (LockFile(Slot))
            {
                var failed = _store.ReadCachedSave(Slot);
                Assert.False(_store.LastReadWasCacheHit);
                Assert.Equal(SaveReadStatus.IoError, failed.Status);
                Assert.False(failed.Exists);
                Assert.Null(failed.State);
                Assert.Equal(SaveSlotSource.None, failed.Source);
                Assert.NotEmpty(failed.Error);
                Assert.Equal(0, SlotOp(221, 1));
                Assert.False(_store.LastReadWasCacheHit);
            }

            var retried = _store.ReadCachedSave(Slot);
            Assert.False(_store.LastReadWasCacheHit);
            Assert.Equal(SaveReadStatus.Ok, retried.Status);
            Assert.Equal(SaveSlotSource.Main, retried.Source);
            Assert.Equal(200, retried.State!.PlayFrames);
            Assert.Same(retried, _store.ReadCachedSave(Slot));
            Assert.True(_store.LastReadWasCacheHit);
        }
        finally
        {
            _store.EndFrameStatCache();
        }
    }

    [Fact]
    public void ReadCachedSave_MissingSlotProbeDetectsNewLockedMainAndNewBackupAfterFrameEnds()
    {
        _store.BeginFrameStatCache();
        try
        {
            Assert.Equal(SaveReadStatus.NotFound, _store.ReadCachedSave(Slot).Status);
            Assert.Equal(SaveReadStatus.NotFound, _store.ReadCachedSave(Slot).Status);
            Assert.True(_store.LastReadWasCacheHit);
        }
        finally
        {
            _store.EndFrameStatCache();
        }

        // Adding only .bak while main stays absent must bypass the cached NotFound entry.
        SaveCodec.Write(Slot + ".bak", Progress(100));
        Assert.Equal(SaveSlotSource.Backup, _store.ReadCachedSave(Slot).Source);
        Assert.False(_store.LastReadWasCacheHit);

        WriteTwoVersions(Slot);
        using (LockFile(Slot))
        {
            Assert.Equal(SaveReadStatus.IoError, _store.ReadCachedSave(Slot).Status);
        }
        Assert.Equal(200, SlotOp(221, 1));
        Assert.False(_store.LastReadWasCacheHit);
    }

    [Fact]
    public void ReadCachedSave_HealthyMainDoesNotRequireAReadableBackup()
    {
        SaveCodec.Write(Slot, Progress(200));
        Directory.CreateDirectory(Slot + ".bak");
        Assert.Equal(SaveSlotSource.Main, SaveCodec.ReadWithSource(Slot).Source);
        Assert.Equal(200, SlotOp(221, 1));
        Assert.Equal(SaveSlotSource.Main, _store.ReadCachedSave(Slot).Source);
        Assert.True(_store.LastReadWasCacheHit);
    }

    [Fact]
    public void Opcode222_LockedMainRefusesWriteUntilNewerProgressIsReadable()
    {
        WriteTwoVersions(Slot);
        byte[] main = File.ReadAllBytes(Slot);
        byte[] backup = File.ReadAllBytes(Slot + ".bak");
        Assert.Equal(200, SlotOp(221, 1));
        using (LockFile(Slot))
        {
            SlotOp(222, 2, 42);
            Assert.StartsWith("save write refused", _view.LastStatus);
        }

        Assert.Equal(main, File.ReadAllBytes(Slot));
        Assert.Equal(backup, File.ReadAllBytes(Slot + ".bak"));
        SlotOp(222, 2, 42);
        Assert.Equal(200, SlotOp(221, 1));
        Assert.Equal(42, SlotOp(221, 2));
    }

    [Fact]
    public void SystemData_LockedMainBlocksRestoreVolumeAndMarkerUpdates()
    {
        string path = Path.Combine(_dir, "System.json");
        WriteTwoVersions(path);
        byte[] main = File.ReadAllBytes(path);
        byte[] backup = File.ReadAllBytes(path + ".bak");
        _vm.Vm.Vars.Set(1, 77);
        using (LockFile(path))
        {
            _store.LoadSystemData(path);
            Assert.StartsWith("system load: I/O error", _view.LastStatus);
            Assert.Equal(77, _vm.Vm.Vars.Get(1));
            Assert.False(_store.PersistRetailMasterVolume(75, 0));
            Assert.StartsWith("system volume save skipped", _view.LastStatus);
            _store.SyncSystemSlotMarkers(3);
            Assert.StartsWith("system save refused", _view.LastStatus);
        }

        Assert.Equal(main, File.ReadAllBytes(path));
        Assert.Equal(backup, File.ReadAllBytes(path + ".bak"));
        _store.LoadSystemData(path);
        Assert.Equal(200, _vm.Vm.Vars.Get(1));
        Assert.True(_store.PersistRetailMasterVolume(75, 0));
        _store.SyncSystemSlotMarkers(3);
        var saved = SaveCodec.Read(path)!;
        Assert.Equal(200, saved.Vars[1]);
        Assert.Equal(75, saved.Vars[357]);
        Assert.Equal(3, saved.Vars[546]);
    }

    [Fact]
    public void LoadGameFrom_LockedMainPreservesLiveStateUntilRetryDespiteValidBackup()
    {
        WriteTwoVersions(Slot);
        var session = CreateSession();
        _vm.Vm.Vars.Set(1, 77);
        using (LockFile(Slot))
        {
            Assert.False(session.LoadGameFrom(Slot));
            Assert.Equal(SaveReadStatus.IoError, session.LastLoadStatus);
            Assert.Equal(SaveSlotSource.None, session.LoadedFrom);
            Assert.NotEmpty(session.LastLoadError);
            Assert.Equal(77, _vm.Vm.Vars.Get(1));
        }

        Assert.True(session.LoadGameFrom(Slot));
        Assert.Equal(SaveReadStatus.Ok, session.LastLoadStatus);
        Assert.Equal(SaveSlotSource.Main, session.LoadedFrom);
        Assert.Equal(200, session.Frames);
    }

    [Theory]
    [InlineData(null, SaveReadStatus.NotFound)]
    [InlineData("{", SaveReadStatus.CorruptOrInvalid)]
    [InlineData("{}", SaveReadStatus.CorruptOrInvalid)]
    public void MissingOrInvalidMain_RecoversBackupWithoutCachingIt(string? contents, SaveReadStatus expected)
    {
        if (contents != null) File.WriteAllText(Slot, contents);
        Assert.Equal(expected, SaveCodec.ReadWithSource(Slot).Status);
        SaveCodec.Write(Slot + ".bak", Progress(100));

        var read = SaveCodec.ReadWithSource(Slot);
        Assert.Equal(SaveReadStatus.Ok, read.Status);
        Assert.Equal(SaveSlotSource.Backup, read.Source);
        Assert.Equal(SaveAuditSource.NativeBackupFallback, read.Audit?.SourceKind);
        Assert.Equal(100, read.State!.PlayFrames);

        var session = CreateSession();
        Assert.True(session.LoadGameFrom(Slot));
        Assert.Equal(SaveReadStatus.Ok, session.LastLoadStatus);
        Assert.Equal(SaveSlotSource.Backup, session.LoadedFrom);
        Assert.Equal(100, session.Frames);

        _store.BeginFrameStatCache();
        try
        {
            var recovered = _store.ReadCachedSave(Slot);
            Assert.Equal(SaveReadStatus.Ok, recovered.Status);
            Assert.Equal(SaveSlotSource.Backup, recovered.Source);
            Assert.Equal(100, SlotOp(221, 1));
            Assert.False(_store.LastReadWasCacheHit);
            SaveCodec.Write(Slot, Progress(200));
            Assert.Equal(200, SlotOp(221, 1));
            Assert.False(_store.LastReadWasCacheHit);
        }
        finally
        {
            _store.EndFrameStatCache();
        }
    }

    [Fact]
    public void ReadCachedSave_NonRegularMainEvictsPreviousEntryAndRefusesBackup()
    {
        WriteTwoVersions(Slot);
        Assert.Equal(200, SlotOp(221, 1));
        string held = Slot + ".held";
        File.Move(Slot, held);
        Directory.CreateDirectory(Slot);
        Assert.Equal(SaveReadStatus.IoError, SaveCodec.ReadWithSource(Slot).Status);
        Assert.Equal(SaveReadStatus.IoError, _store.ReadCachedSave(Slot).Status);
        Directory.Delete(Slot);
        File.Move(held, Slot);
        Assert.Equal(200, SlotOp(221, 1));
        Assert.False(_store.LastReadWasCacheHit);
    }

    [Fact]
    public void ReadCachedSave_LockedBackupWithMissingMainRetriesAfterUnlock()
    {
        SaveCodec.Write(Slot + ".bak", Progress(100));
        using (LockFile(Slot + ".bak"))
        {
            Assert.Equal(SaveReadStatus.IoError, _store.ReadCachedSave(Slot).Status);
        }
        Assert.Equal(SaveSlotSource.Backup, _store.ReadCachedSave(Slot).Source);
        Assert.False(_store.LastReadWasCacheHit);
    }
}
