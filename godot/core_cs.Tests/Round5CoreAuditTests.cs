using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Lwsmf.Core;
using Xunit;

namespace Lwsmf.Core.Tests;

public sealed class Round5CoreAuditTests
{
    private static string CreateTempDir(string prefix)
    {
        string dir = Path.Combine(Path.GetTempPath(), $"lwsmf_core_sec_{prefix}_{Guid.NewGuid():N}");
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
        public Func<int, string>? MapPathOverride { get; set; }
        public Action<IReadOnlyList<LegacySaveImporter.DatabaseCell>>? OnApplySavedCells { get; set; }
        public string MapPath(int mapId) => MapPathOverride != null ? MapPathOverride(mapId) : "";
        public bool ActionKeyRequested { get; set; }
        public bool Faulted => Vm.Faulted;
        public string FaultReason => Vm.FaultReason ?? "";
        public void StepFrame() { }
        public void StartReservedEvent() { }
        public void StopAll() => Vm.StopAll();
        public void ResetDiagnostics() => Vm.ResetDiagnostics();
        public void ResetSessionState()
        {
            Vm.ResetInputPermissions();
            DbOverlays = null;
        }
        public void ReturnToTitle() { }
        public bool IsWaitingForChoice() => false;
        public bool IsWaitingForMessage() => false;
        public string[] GetCurrentChoices() => Array.Empty<string>();
        public void SelectChoice(int index) { }
        public void CancelChoice() { }
        public void DismissMessage() { }
        public void RestoreDialogue(string? message, string[] choices, bool allowCancel = true) { }
        public DbValue? Database(DbOp op) => null;
        public SavedDbOverlays? DbOverlays { get; private set; }
        public SavedDbOverlays? SnapshotDbOverlays() => DbOverlays;
        public void RestoreDbOverlays(SavedDbOverlays? overlays) => DbOverlays = overlays;
        public void ApplySavedCells(IReadOnlyList<LegacySaveImporter.DatabaseCell> cells) =>
            OnApplySavedCells?.Invoke(cells);
        public void ApplySavedTextCells(IReadOnlyList<LegacySaveImporter.DatabaseTextCell> cells) { }
        public Func<SaveOp, int?>? SaveLoadHandler { get; set; }
    }

    private sealed class TestGameView : IGameSessionView
    {
        public List<SavedPicture> LastPictures { get; } = new();
        public List<SavedAudio> LastAudio { get; } = new();
        public string LastStatus { get; private set; } = "";

        public void SetStatus(string text) => LastStatus = text;
        public void SetMapHud(int leaderX, int leaderY, string text) { }
        public void ShowMap(MapDefinition map, MapRuntime runtime, int leaderX, int leaderY) { }
        public void ShowMessage(string text, int face) { }
        public void HideMessage() { }
        public void ShowChoices(string[] options, int selected) { }
        public void HideChoices() { }
        public void ClearPictures() => LastPictures.Clear();
        public void RestorePictures(IReadOnlyList<SavedPicture> pictures)
        {
            LastPictures.Clear();
            LastPictures.AddRange(pictures);
        }
        public IReadOnlyList<SavedPicture> SnapshotPictures() => new List<SavedPicture>(LastPictures);
        public void RestoreAudio(IReadOnlyList<SavedAudio> audio)
        {
            LastAudio.Clear();
            LastAudio.AddRange(audio);
        }
        public IReadOnlyList<SavedAudio> SnapshotAudio() => new List<SavedAudio>(LastAudio);
        public bool HasMessage => false;
        public string MessageText => "";
    }

    // -------------------------------------------------------------------------
    // 1. SaveCodec validation & EventVm instance ID overflow protection
    // -------------------------------------------------------------------------

    [Fact]
    public void SaveCodec_Validate_RejectsMaxIntInstanceId_NegativePlayFrames_NegativeMapId_AndOutOfRangeReturnTo()
    {
        static SaveState BaseState() => new()
        {
            Schema = SaveState.SchemaName,
            SchemaVersion = SaveState.SchemaVersionNumber,
            MapId = 1,
            MapFile = "SampleMapA.mps",
            PlayFrames = 120
        };

        Assert.True(SaveCodec.Validate(BaseState()));

        SaveState maxIdState = BaseState();
        maxIdState.Instances.Add(new SavedInstance { Id = int.MaxValue, EventId = 1, Kind = "ce", Pc = 0 });
        Assert.False(SaveCodec.Validate(maxIdState));
        Assert.Null(SaveCodec.FromJson(SaveCodec.ToJson(maxIdState)));

        SaveState zeroIdState = BaseState();
        zeroIdState.Instances.Add(new SavedInstance { Id = 0, EventId = 1, Kind = "ce", Pc = 0 });
        Assert.False(SaveCodec.Validate(zeroIdState));

        SaveState negPlayFrames = BaseState();
        negPlayFrames.PlayFrames = -1;
        Assert.False(SaveCodec.Validate(negPlayFrames));

        SaveState negMapId = BaseState();
        negMapId.MapId = -1;
        Assert.False(SaveCodec.Validate(negMapId));

        SaveState systemZeroMapId = BaseState();
        systemZeroMapId.MapId = 0;
        systemZeroMapId.MapFile = "";
        Assert.True(SaveCodec.Validate(systemZeroMapId));

        SaveState negReturnTo = BaseState();
        negReturnTo.Instances.Add(new SavedInstance { Id = 1, EventId = 1, Kind = "ce", Pc = 0, ReturnTo = -1 });
        Assert.False(SaveCodec.Validate(negReturnTo));
        Assert.Null(SaveCodec.FromJson(SaveCodec.ToJson(negReturnTo)));

        SaveState hugeReturnTo = BaseState();
        hugeReturnTo.Instances.Add(new SavedInstance { Id = 1, EventId = 1, Kind = "ce", Pc = 0, ReturnTo = 10_000_001 });
        Assert.False(SaveCodec.Validate(hugeReturnTo));
        Assert.Null(SaveCodec.FromJson(SaveCodec.ToJson(hugeReturnTo)));

        SaveState validReturnTo = BaseState();
        validReturnTo.Instances.Add(new SavedInstance { Id = 1, EventId = 1, Kind = "ce", Pc = 0, ReturnTo = Magic.VarBase + 5 });
        Assert.True(SaveCodec.Validate(validReturnTo));
    }

    [Fact]
    public void EventVm_RestoreInstance_RejectsOutOfRangeIds_AndPreventsWrapAround()
    {
        var vm = new EventVm();
        var prog = new Program { Id = 1, Title = "test", SelfBase = Program.CommonSelfBase };
        vm.RegisterProgram(prog);

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            vm.RestoreInstance(new Instance { Id = int.MaxValue, EventId = 1, Program = prog }));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            vm.RestoreInstance(new Instance { Id = 0, EventId = 1, Program = prog }));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            vm.RestoreInstance(new Instance { Id = -5, EventId = 1, Program = prog }));

        vm.RestoreInstance(new Instance { Id = int.MaxValue - 1, EventId = 1, Program = prog });
        Instance? created1 = vm.CreateInstance(prog);
        Instance? created2 = vm.CreateInstance(prog);

        Assert.NotNull(created1);
        Assert.NotNull(created2);
        Assert.True(created1.Id > 0 && created1.Id < int.MaxValue);
        Assert.True(created2.Id > 0 && created2.Id < int.MaxValue);
        Assert.NotEqual(created1.Id, created2.Id);
    }

    // -------------------------------------------------------------------------
    // 2. BoundedFileReader & TOCTOU elimination
    // -------------------------------------------------------------------------

    [Fact]
    public void BoundedFileReader_RejectsOversizedFiles_AndSymlinks_WithoutGiantAllocation()
    {
        string tmp = CreateTempDir("bounded_reader");
        try
        {
            string exactFile = Path.Combine(tmp, "exact.bin");
            byte[] exactData = new byte[1024];
            Array.Fill(exactData, (byte)0x41);
            File.WriteAllBytes(exactFile, exactData);
            Assert.Equal(exactData, BoundedFileReader.ReadBytes(exactFile, 1024));

            string overFile = Path.Combine(tmp, "over.bin");
            using (var fs = new FileStream(overFile, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                // Seek sparse or write 32 KiB + 1 byte beyond a 32 KiB limit.
                fs.Write(new byte[32 * 1024 + 1]);
            }
            Assert.Throws<BoundedFileTooLargeException>(() => BoundedFileReader.ReadBytes(overFile, 32 * 1024));

            // Oversized save JSON (> SaveCodec.MaxSaveBytes) is rejected without OOM.
            string hugeSavePath = Path.Combine(tmp, "huge_save.json");
            using (var fs = new FileStream(hugeSavePath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                byte[] header = Encoding.UTF8.GetBytes("{\"schema\":\"lwsmf.save\",\"schema_version\":3}");
                fs.Write(header);
                fs.SetLength(SaveCodec.MaxSaveBytes + 128L);
            }
            SaveReadResult hugeRead = SaveCodec.ReadWithSource(hugeSavePath);
            Assert.False(hugeRead.Ok);
            Assert.Equal(SaveReadStatus.CorruptOrInvalid, hugeRead.Status);

            SaveProbeOutputDto hugeProbe = SaveFormatRegistry.ProbeFile(hugeSavePath);
            Assert.False(hugeProbe.Ok);
            Assert.Contains("exceeds", hugeProbe.Error, StringComparison.OrdinalIgnoreCase);

            Assert.Throws<InvalidDataException>(() => LegacySaveImporter.ImportFile(hugeSavePath, 0));

            // Reject directories and symlinks.
            Assert.Throws<IOException>(() => BoundedFileReader.ReadBytes(tmp, 1024));

            string targetFile = Path.Combine(tmp, "real_save.json");
            SaveCodec.Write(targetFile, new SaveState { MapId = 1005, MapFile = "SampleMapA.mps" });
            string linkPath = Path.Combine(tmp, "link_save.json");
            bool symlinkCreated = false;
            try
            {
                File.CreateSymbolicLink(linkPath, targetFile);
                symlinkCreated = true;
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
            }

            if (symlinkCreated)
            {
                Assert.Throws<IOException>(() => BoundedFileReader.ReadBytes(linkPath, SaveCodec.MaxSaveBytes));
                SaveReadResult linkRead = SaveCodec.ReadWithSource(linkPath);
                Assert.False(linkRead.Ok);
                Assert.Equal(SaveReadStatus.IoError, linkRead.Status);

                SaveProbeOutputDto linkProbe = SaveFormatRegistry.ProbeFile(linkPath);
                Assert.False(linkProbe.Ok);
            }
        }
        finally
        {
            Directory.Delete(tmp, recursive: true);
        }
    }

    // -------------------------------------------------------------------------
    // 3. LoadRetailSave snapshot & rollback on post-mutation failure
    // -------------------------------------------------------------------------

    [Fact]
    public void LoadRetailSave_FailureAfterMutation_RestoresPriorActiveSessionIntact()
    {
        string tmp = CreateTempDir("retail_rollback");
        try
        {
            string programsPath = Path.Combine(tmp, "programs.json");
            File.WriteAllText(programsPath, """
            {
              "common_events": [],
              "maps": [
                { "id": 1, "file": "Map001.mps", "width": 8, "height": 8, "events": [] },
                { "id": 1005, "file": "SampleMapA.mps", "width": 10, "height": 10, "events": [] }
              ]
            }
            """);

            string saveDir = Path.Combine(tmp, "saves");
            Directory.CreateDirectory(saveDir);
            string slotPath = Path.Combine(saveDir, "save_01.json");

            var vm = new TestVmSession();
            var view = new TestGameView();
            var session = new GameSession(vm, view, programsPath, slotPath);

            // Establish an active map session via a valid native slot load.
            var activeState = new SaveState
            {
                MapId = 1005,
                MapFile = "SampleMapA.mps",
                LeaderX = 4,
                LeaderY = 6,
                Facing = 3,
                PlayFrames = 3600,
                Vars = new List<int> { 0, 777, 888 },
                Pictures = new List<SavedPicture>
                {
                    new() { Number = 5, Kind = 0, File = "Picture/portrait.png", Args = new List<int> { 0, 10, 20 } }
                },
                Audio = new List<SavedAudio>
                {
                    new() { Channel = 0, File = "BGM/bedroom.ogg", Volume = 80, Loop = true, Tempo = 100 }
                }
            };
            SaveCodec.Write(slotPath, activeState);
            Assert.True(session.LoadGame());
            Assert.Equal("bedroom", session.Phase);
            Assert.Equal(1005, session.MapData?.Id);
            Assert.Equal(4, session.LeaderX);
            Assert.Equal(6, session.LeaderY);
            Assert.Equal(777, vm.Vm.Vars.Get(1));

            // Create a valid retail .sav whose DbOverlays trigger a post-mutation failure.
            var retailState = new SaveState
            {
                MapId = 1,
                MapFile = "Map001.mps",
                PlayFrames = 7200,
                Vars = new List<int> { 0, 123, 456 },
                DbOverlays = new SavedDbOverlays
                {
                    Nums = new List<SavedDbNumCell>
                    {
                        new() { Container = (int)DbContainer.CData, Type = 0, Row = 0, Column = 0, Value = 99 }
                    }
                }
            };
            string savPath = Path.Combine(tmp, "SaveData01.sav");
            LegacySaveExporter.WriteAtomic(savPath, LegacySaveExporter.ExportSaveState(retailState));

            // First MapPath(1) succeeds in CanEnterMap(1), then simulated failure during ApplySavedCells / MapPath(1).
            int map1Lookups = 0;
            vm.MapPathOverride = mapId =>
            {
                if (mapId == 1)
                {
                    map1Lookups++;
                    return map1Lookups == 1 ? "Map001.mps" : "MissingMap.mps";
                }
                return mapId == 1005 ? "SampleMapA.mps" : "";
            };

            Assert.False(session.LoadRetailSave(savPath));

            Assert.Equal("bedroom", session.Phase);
            Assert.False(vm.Faulted);
            Assert.Equal(1005, session.MapData?.Id);
            Assert.Equal(4, session.LeaderX);
            Assert.Equal(6, session.LeaderY);
            Assert.Equal(3, session.Facing);
            Assert.Equal(3600, session.Frames);
            Assert.Equal(777, vm.Vm.Vars.Get(1));
            Assert.Equal(888, vm.Vm.Vars.Get(2));
            Assert.Single(view.LastPictures);
            Assert.Equal("Picture/portrait.png", view.LastPictures[0].File);
            Assert.Single(view.LastAudio);
            Assert.Equal("BGM/bedroom.ogg", view.LastAudio[0].File);
        }
        finally
        {
            Directory.Delete(tmp, recursive: true);
        }
    }

    // -------------------------------------------------------------------------
    // 4. HBOX common-var filter, atomic thumbnail copy, LegacySaveImporter column cap
    // -------------------------------------------------------------------------

    [Fact]
    public void HboxRmmvSaveAdapter_MergeCommonVariablesIntoSlotJson_FiltersNonCommonIds()
    {
        string slotJson = """
        {
          "@c": 1,
          "variables": {
            "@c": 6,
            "_data": [null, 10, 20, 30, 40, 50, 60, 999]
          }
        }
        """;

        var mixedCommon = new Dictionary<int, int>
        {
            [3] = 99,      // Non-common: Day variable must not be overwritten.
            [7] = 1,       // Non-common: Gold must not be overwritten.
            [1200] = 555,  // Non-common high variable.
            [1425] = 42,   // Valid RPG Common variable.
            [1463] = 88    // Valid RPG Common variable.
        };

        string? merged = HboxRmmvSaveAdapter.MergeCommonVariablesIntoSlotJson(slotJson, mixedCommon);
        Assert.NotNull(merged);

        var ctx = new SaveImportContext { MapId = 1005, MapFile = "SampleMapA.mps", CommonVariables = mixedCommon };
        SaveImportResult res = SaveFormatRegistry.HboxRmmv.ImportSlotJson(slotJson, ctx);
        Assert.True(res.Ok);
        Assert.NotNull(res.State);
        Assert.Equal(30, res.State!.Vars[3]);
        Assert.Equal(999, res.State.Vars[7]);

        using var doc = System.Text.Json.JsonDocument.Parse(merged!);
        var data = doc.RootElement.GetProperty("variables").GetProperty("_data");
        Assert.Equal(30, data[3].GetInt32());
        Assert.Equal(999, data[7].GetInt32());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, data[1200].ValueKind);
        Assert.Equal(42, data[1425].GetInt32());
        Assert.Equal(88, data[1463].GetInt32());
    }

    [Fact]
    public void RetailSaveTransfer_ThumbnailCopy_RejectsSymlinkSourceOrDest_AndWritesRegularAtomically()
    {
        string tmp = CreateTempDir("thumb_copy");
        try
        {
            string saveDir = Path.Combine(tmp, "save");
            string destDir = Path.Combine(tmp, "dest");
            Directory.CreateDirectory(saveDir);
            Directory.CreateDirectory(destDir);

            string regularThumb = Path.Combine(saveDir, "save1.jpg");
            byte[] jpegHeader = [0xFF, 0xD8, 0xFF, 0xE0, 0x01, 0x02, 0x03];
            File.WriteAllBytes(regularThumb, jpegHeader);

            Assert.Equal(1, RetailSaveTransfer.CopySlotThumbnailIfPresent(saveDir, destDir, 1));
            string copiedPath = Path.Combine(destDir, "save1.jpg");
            Assert.Equal(jpegHeader, File.ReadAllBytes(copiedPath));

            string secretTarget = Path.Combine(tmp, "secret.txt");
            File.WriteAllText(secretTarget, "untouched");

            string symlinkDest = Path.Combine(destDir, "save2.jpg");
            string regularSrc2 = Path.Combine(saveDir, "save2.jpg");
            File.WriteAllBytes(regularSrc2, jpegHeader);

            string symlinkSrc = Path.Combine(saveDir, "save3.jpg");

            bool symlinkCreated = false;
            try
            {
                File.CreateSymbolicLink(symlinkDest, secretTarget);
                File.CreateSymbolicLink(symlinkSrc, secretTarget);
                symlinkCreated = true;
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
            }

            if (symlinkCreated)
            {
                Assert.Throws<IOException>(() => RetailSaveTransfer.CopySlotThumbnailIfPresent(saveDir, destDir, 2));
                Assert.Equal("untouched", File.ReadAllText(secretTarget));
                Assert.Throws<IOException>(() => RetailSaveTransfer.CopySlotThumbnailIfPresent(saveDir, destDir, 3));
            }
        }
        finally
        {
            Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public void LegacySaveImporter_TruncatesExcessVarColumnsBeyondMaxSlots()
    {
        var baseState = new SaveState
        {
            MapId = 1,
            MapFile = "SampleMapA.mps",
            PlayFrames = 600,
            Vars = new List<int> { 0x13572468, 42, 99 }
        };
        byte[] encrypted = LegacySaveExporter.ExportSaveState(baseState);
        byte[] plain = LegacySaveImporter.Decrypt(encrypted);

        // Locate row_count=1, col_count=800, vars[0]=0x13572468 in SavePart3.
        byte[] pattern =
        [
            0x01, 0x00, 0x00, 0x00,
            0x20, 0x03, 0x00, 0x00,
            0x68, 0x24, 0x57, 0x13
        ];
        int matchIdx = plain.AsSpan().IndexOf(pattern);
        Assert.True(matchIdx > 0x14);

        int colCountOffset = matchIdx + 4;
        int varsEndOffset = matchIdx + 8 + 800 * 4;
        int targetCols = Variables.MaxSlots + 123;
        int extraCols = targetCols - 800;

        byte[] expanded = new byte[plain.Length + extraCols * 4];
        Buffer.BlockCopy(plain, 0, expanded, 0, varsEndOffset);
        BinaryPrimitives.WriteUInt32LittleEndian(expanded.AsSpan(colCountOffset, 4), (uint)targetCols);
        for (int k = 800; k < targetCols; k++)
        {
            BinaryPrimitives.WriteInt32LittleEndian(expanded.AsSpan(matchIdx + 8 + k * 4, 4), k);
        }
        Buffer.BlockCopy(plain, varsEndOffset, expanded, varsEndOffset + extraCols * 4, plain.Length - varsEndOffset);

        byte checksum = 0;
        for (int i = 0x14; i < expanded.Length; i++)
        {
            checksum = unchecked((byte)(checksum + expanded[i]));
        }
        expanded[2] = checksum;

        byte[] crafted = LegacySaveImporter.Decrypt(expanded);
        LegacySaveImporter.SlotResult result = LegacySaveImporter.ImportBytes(crafted, 0, rejectBadChecksum: true);

        Assert.True(result.ChecksumOk);
        Assert.Equal(Variables.MaxSlots, result.Recovered.Variables.Count);
        Assert.Equal(42, result.Recovered.Variables["1"]);
        Assert.Equal(99, result.Recovered.Variables["2"]);
        Assert.Equal(Variables.MaxSlots - 1, result.Recovered.Variables[(Variables.MaxSlots - 1).ToString()]);
        Assert.False(result.Recovered.Variables.ContainsKey(Variables.MaxSlots.ToString()));
    }
}
