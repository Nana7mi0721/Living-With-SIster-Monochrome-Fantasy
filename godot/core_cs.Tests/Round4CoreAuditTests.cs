using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using Lwsmf.Core;
using Xunit;

namespace Lwsmf.Core.Tests;

public sealed class Round4CoreAuditTests
{
    private static string CreateTempDir(string prefix)
    {
        string dir = Path.Combine(Path.GetTempPath(), $"lwsmf_r4b1_{prefix}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private sealed class TestVmSession : IVmSession
    {
        public EventVm Vm { get; } = new();
        public MapRuntime? Map { get; set; }
        public int LeaderX { get; set; }
        public int LeaderY { get; set; }
        public int LeaderFacing { get; set; } = 2;
        public uint MovementDeny => Vm.MovementDeny;
        public uint BasicAllDeny => Vm.BasicAllDeny;
        public string MapPath(int mapId) => "";
        public bool ActionKeyRequested { get; set; }
        public bool Faulted => Vm.Faulted;
        public string FaultReason => Vm.FaultReason ?? "";
        public void StepFrame() { }
        public void StartReservedEvent() { }
        public void StopAll() => Vm.StopAll();
        public void ResetDiagnostics() => Vm.ResetDiagnostics();
        public void ResetSessionState() => Vm.ResetInputPermissions();
        public void ReturnToTitle() { }
        public bool IsWaitingForChoice() => false;
        public bool IsWaitingForMessage() => false;
        public string[] GetCurrentChoices() => Array.Empty<string>();
        public void SelectChoice(int index) { }
        public void CancelChoice() { }
        public void DismissMessage() { }
        public void RestoreDialogue(string? message, string[] choices, bool allowCancel = true) { }
        public DbValue? Database(DbOp op) => null;
        public void ApplySavedCells(IReadOnlyList<LegacySaveImporter.DatabaseCell> cells) { }
        public void ApplySavedTextCells(IReadOnlyList<LegacySaveImporter.DatabaseTextCell> cells) { }
        public Func<SaveOp, int?>? SaveLoadHandler { get; set; }
    }

    private sealed class TestGameView : IGameSessionView
    {
        public void SetStatus(string text) { }
        public void SetMapHud(int leaderX, int leaderY, string text) { }
        public void ShowMap(MapDefinition map, MapRuntime runtime, int leaderX, int leaderY) { }
        public void ShowMessage(string text, int face) { }
        public void HideMessage() { }
        public void ShowChoices(string[] options, int selected) { }
        public void HideChoices() { }
        public void ClearPictures() { }
        public void RestorePictures(IReadOnlyList<SavedPicture> pictures) { }
        public IReadOnlyList<SavedPicture> SnapshotPictures() => Array.Empty<SavedPicture>();
        public void RestoreAudio(IReadOnlyList<SavedAudio> audio) { }
        public IReadOnlyList<SavedAudio> SnapshotAudio() => Array.Empty<SavedAudio>();
        public bool HasMessage => false;
        public string MessageText => "";
    }

    // -------------------------------------------------------------------------
    // 1. ModVfs.TryPreflightZipEntryCount ambiguous sentinel + multi-disk
    // -------------------------------------------------------------------------

    [Fact]
    public void R4_P1_01_ModVfs_TryPreflightZipEntryCount_RejectsAmbiguousCdSize32Sentinel_AndMultiDiskHeaders()
    {
        string tmp = CreateTempDir("zip64_ambig");
        try
        {
            // Build an ambiguous ZIP:
            // - 110,000 real 32-bit Central Directory headers (PK\x01\x02) starting at offset 0
            // - Forged empty ZIP64 EOCD (declaredCount=0, cdSize=0, cdOffset=0) + ZIP64 Locator
            // - 32-bit EOCD with ONLY cdSize32 == 0xFFFFFFFF (thisDisk=0, cdStartDisk=0,
            //   diskEntries=1, totalEntries=1, cdOffset32=0) -> .NET ZipArchive stays in 32-bit mode!
            const int cdEntries = 110_000;
            string ambigPath = Path.Combine(tmp, "ambiguous_cdsize32.zip");
            using (var ms = new MemoryStream(cdEntries * 47 + 256))
            {
                Span<byte> cd = stackalloc byte[47];
                cd.Clear();
                cd[0] = 0x50; cd[1] = 0x4B; cd[2] = 0x01; cd[3] = 0x02;
                BinaryPrimitives.WriteUInt16LittleEndian(cd.Slice(28, 2), 1); // 1-byte name
                cd[46] = (byte)'a';
                for (int i = 0; i < cdEntries; i++)
                {
                    ms.Write(cd);
                }

                long z64EocdOffset = ms.Position;
                Span<byte> z64 = stackalloc byte[56];
                z64.Clear();
                z64[0] = 0x50; z64[1] = 0x4B; z64[2] = 0x06; z64[3] = 0x06;
                BinaryPrimitives.WriteUInt64LittleEndian(z64.Slice(4, 8), 44UL);
                ms.Write(z64);

                Span<byte> loc = stackalloc byte[20];
                loc.Clear();
                loc[0] = 0x50; loc[1] = 0x4B; loc[2] = 0x06; loc[3] = 0x07;
                BinaryPrimitives.WriteUInt64LittleEndian(loc.Slice(8, 8), (ulong)z64EocdOffset);
                BinaryPrimitives.WriteUInt32LittleEndian(loc.Slice(16, 4), 1u);
                ms.Write(loc);

                Span<byte> eocd = stackalloc byte[22];
                eocd.Clear();
                eocd[0] = 0x50; eocd[1] = 0x4B; eocd[2] = 0x05; eocd[3] = 0x06;
                BinaryPrimitives.WriteUInt16LittleEndian(eocd.Slice(4, 2), 0); // thisDisk
                BinaryPrimitives.WriteUInt16LittleEndian(eocd.Slice(6, 2), 0); // cdStartDisk
                BinaryPrimitives.WriteUInt16LittleEndian(eocd.Slice(8, 2), 1); // diskEntries
                BinaryPrimitives.WriteUInt16LittleEndian(eocd.Slice(10, 2), 1); // totalEntries
                BinaryPrimitives.WriteUInt32LittleEndian(eocd.Slice(12, 4), 0xFFFFFFFFu); // cdSize32 sentinel ONLY
                BinaryPrimitives.WriteUInt32LittleEndian(eocd.Slice(16, 4), 0u); // cdOffset32
                ms.Write(eocd);

                File.WriteAllBytes(ambigPath, ms.ToArray());
            }

            using (var fs = new FileStream(ambigPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                Assert.False(ModVfs.TryPreflightZipEntryCount(fs, maxEntries: 1000, out string err));
                Assert.False(string.IsNullOrEmpty(err));
                Assert.Equal(0L, fs.Position);
            }

            // Multi-disk 32-bit ZIP variants must also be rejected cleanly.
            string baseZip = Path.Combine(tmp, "base.zip");
            using (var fs = new FileStream(baseZip, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
            using (var za = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: true))
            {
                var entry = za.CreateEntry("Data/one.txt");
                using var es = entry.Open();
                es.WriteByte((byte)'1');
            }
            byte[] baseBytes = File.ReadAllBytes(baseZip);
            int eocdOff = baseBytes.Length - 22;
            Assert.Equal((byte)0x50, baseBytes[eocdOff]);
            Assert.Equal((byte)0x4B, baseBytes[eocdOff + 1]);
            Assert.Equal((byte)0x05, baseBytes[eocdOff + 2]);
            Assert.Equal((byte)0x06, baseBytes[eocdOff + 3]);

            byte[] multiDisk1 = (byte[])baseBytes.Clone();
            BinaryPrimitives.WriteUInt16LittleEndian(multiDisk1.AsSpan(eocdOff + 4, 2), 1);
            BinaryPrimitives.WriteUInt16LittleEndian(multiDisk1.AsSpan(eocdOff + 6, 2), 1);
            string multi1Path = Path.Combine(tmp, "multi1.zip");
            File.WriteAllBytes(multi1Path, multiDisk1);
            using (var fs = new FileStream(multi1Path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                Assert.False(ModVfs.TryPreflightZipEntryCount(fs, maxEntries: 100, out string err));
                Assert.False(string.IsNullOrEmpty(err));
                Assert.Equal(0L, fs.Position);
            }

            byte[] multiDisk2 = (byte[])baseBytes.Clone();
            BinaryPrimitives.WriteUInt16LittleEndian(multiDisk2.AsSpan(eocdOff + 8, 2), 1);
            BinaryPrimitives.WriteUInt16LittleEndian(multiDisk2.AsSpan(eocdOff + 10, 2), 2);
            string multi2Path = Path.Combine(tmp, "multi2.zip");
            File.WriteAllBytes(multi2Path, multiDisk2);
            using (var fs = new FileStream(multi2Path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                Assert.False(ModVfs.TryPreflightZipEntryCount(fs, maxEntries: 100, out string err));
                Assert.False(string.IsNullOrEmpty(err));
                Assert.Equal(0L, fs.Position);
            }
        }
        finally
        {
            Directory.Delete(tmp, recursive: true);
        }
    }

    // -------------------------------------------------------------------------
    // 2. AuthFailureTracker simultaneous per-client & global lockout
    // -------------------------------------------------------------------------

    [Fact]
    public void R4_P3_01_AuthFailureTracker_SimultaneousPerClientAndGlobalThreshold_LocksFourthIp()
    {
        long now = 50_000;
        var tracker = new AuthFailureTracker(
            perClientThreshold: 10,
            globalThreshold: 30,
            lockoutMs: 60_000,
            nowMs: () => now);

        for (int ip = 1; ip <= 3; ip++)
        {
            string client = $"10.0.0.{ip}";
            for (int attempt = 1; attempt <= 10; attempt++)
            {
                AuthFailureResult res = tracker.RegisterFailure(client);
                if (attempt == 10)
                {
                    Assert.True(res.Locked);
                    Assert.Equal(60_000, res.RetryAfterMs);
                }
                else
                {
                    Assert.False(res.Locked);
                }
            }
        }

        // On the 30th failure (3rd IP's 10th failure), global lockout must also engage immediately.
        Assert.True(tracker.IsLocked("10.0.0.4"));
        Assert.Equal(60_000, tracker.RemainingLockoutMs("10.0.0.4"));
        AuthFailureResult fourthAttempt = tracker.RegisterFailure("10.0.0.4");
        Assert.True(fourthAttempt.Locked);
        Assert.Equal(60_000, fourthAttempt.RetryAfterMs);
    }

    // -------------------------------------------------------------------------
    // 3. TextExpander output capped at MaxExpandedChars
    // -------------------------------------------------------------------------

    [Fact]
    public void R4_P3_02_TextExpander_NestedLongStringExpansion_CappedAtMaxExpandedChars()
    {
        var vars = new Variables();
        string chunk = new string('A', 600_000);
        vars.SetStr(1, chunk);
        vars.SetStr(2, "\\s[1]\\s[1]");
        vars.SetStr(3, "\\s[2]\\s[2]");

        var inst = new Instance
        {
            Id = 1,
            EventId = 1,
            Program = new Program { Id = 1, Title = "test", SelfBase = Program.CommonSelfBase }
        };

        string expanded = TextExpander.Expand("\\s[3]", inst, vars);
        Assert.Equal(TextExpander.MaxExpandedChars, expanded.Length);
        Assert.True(expanded.Length <= EventVm.MaxStringChars);
    }

    // -------------------------------------------------------------------------
    // 4. LegacySaveExporter rejects numeric column >= 2000
    // -------------------------------------------------------------------------

    [Fact]
    public void R4_P3_04_LegacySaveExporter_NumericColumnAtOrAbove2000_ThrowsInvalidDataException()
    {
        var badState = new SaveState
        {
            DbOverlays = new SavedDbOverlays
            {
                Nums = new List<SavedDbNumCell>
                {
                    new()
                    {
                        Container = (int)DbContainer.CData,
                        Type = 0,
                        Row = 0,
                        Column = 2000,
                        Value = 42
                    }
                }
            }
        };

        Assert.Throws<InvalidDataException>(() => LegacySaveExporter.ExportSaveState(badState));

        var okState = new SaveState
        {
            DbOverlays = new SavedDbOverlays
            {
                Nums = new List<SavedDbNumCell>
                {
                    new()
                    {
                        Container = (int)DbContainer.CData,
                        Type = 0,
                        Row = 0,
                        Column = 1999,
                        Value = 42
                    }
                }
            }
        };

        byte[] exported = LegacySaveExporter.ExportSaveState(okState);
        Assert.NotEmpty(exported);
    }

    // -------------------------------------------------------------------------
    // 5. GameSession .bak fallback uses .bak timestamp
    // -------------------------------------------------------------------------

    [Fact]
    public void R4_P3_03_GameSession_CorruptMainWithNewerMtime_UsesBackupTimestampForBgAndRecovery()
    {
        string tmp = CreateTempDir("bak_ts");
        try
        {
            string programsPath = Path.Combine(tmp, "programs.json");
            File.WriteAllText(programsPath, """
            {
              "common_events": [],
              "maps": [ { "id": 1005, "file": "SampleMapA.mps", "width": 10, "height": 10, "events": [] } ]
            }
            """);

            string saveDir = Path.Combine(tmp, "saves");
            Directory.CreateDirectory(saveDir);
            string slot1Path = Path.Combine(saveDir, "save_01.json");
            string slot2Path = Path.Combine(saveDir, "save_02.json");
            string bgPath = Path.Combine(saveDir, GameSession.BgResumeFileName);

            var vm = new TestVmSession();
            var view = new TestGameView();
            var session = new GameSession(vm, view, programsPath, slot1Path);

            // Case A: HasNewerBgResume
            // bg_resume.json is CORRUPT with newest mtime (12:00), bg_resume.json.bak is valid with OLD mtime (10:00).
            // save_02.json is valid with mtime (11:00) -> newer than bg_resume.json.bak (10:00).
            var bgOldState = new SaveState { MapId = 1005, MapFile = "SampleMapA.mps", SavedAt = "2026-12-01T10:00:00Z", Vars = new List<int> { 0, 100 } };
            var slot2State = new SaveState { MapId = 1005, MapFile = "SampleMapA.mps", SavedAt = "2026-12-01T11:00:00Z", Vars = new List<int> { 0, 200 } };
            SaveCodec.Write(bgPath + ".bak", bgOldState);
            File.WriteAllText(bgPath, "{corrupt json");
            SaveCodec.Write(slot2Path, slot2State);

            File.SetLastWriteTimeUtc(bgPath + ".bak", new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc));
            File.SetLastWriteTimeUtc(bgPath, new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc));
            File.SetLastWriteTimeUtc(slot2Path, new DateTime(2026, 12, 1, 11, 0, 0, DateTimeKind.Utc));

            Assert.False(session.HasNewerBgResume());

            // Case B: LoadLatestRecoverySave
            // Remove bg_resume; make save_01.json CORRUPT with newest mtime (12:00) and save_01.json.bak valid with OLD mtime (10:00).
            // Recovery must choose save_02.json (mtime 11:00) over save_01.json.bak (mtime 10:00).
            File.Delete(bgPath);
            File.Delete(bgPath + ".bak");

            var slot1OldState = new SaveState { MapId = 1005, MapFile = "SampleMapA.mps", SavedAt = "2026-12-01T10:00:00Z", Vars = new List<int> { 0, 111 } };
            SaveCodec.Write(slot1Path + ".bak", slot1OldState);
            File.WriteAllText(slot1Path, "{corrupt json");
            File.SetLastWriteTimeUtc(slot1Path + ".bak", new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc));
            File.SetLastWriteTimeUtc(slot1Path, new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc));

            Assert.True(session.LoadLatestRecoverySave());
            Assert.Equal(200, vm.Vm.Vars.Get(1));
        }
        finally
        {
            Directory.Delete(tmp, recursive: true);
        }
    }
}
