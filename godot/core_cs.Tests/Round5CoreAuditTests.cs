using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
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

    // -------------------------------------------------------------------------
    // 5. WolfArchiveReader Huffman/ParseV8 truncation & key-fallback bounds
    // -------------------------------------------------------------------------

    [Fact]
    public void WolfArchiveReader_HuffmanDecodeAndParseV8_RejectTruncatedStreamsWithoutZeroPadding()
    {
        // Truncated header (only 16 bytes) must fail immediately rather than zero-padding.
        Assert.Throws<InvalidDataException>(() => WolfArchiveReader.HuffmanDecode(new byte[16]));

        // Full 256-weight header declaring 64 MiB output but zero body bytes must fail before LOH allocation.
        byte[] truncatedBody = BuildHuffmanHeaderOnly(64u * 1024u * 1024u);
        Assert.Throws<InvalidDataException>(() => WolfArchiveReader.HuffmanDecode(truncatedBody));

        // Unknown CryptVersion triggers multi-key fallback in ParseV8; truncated compressed head must fail fast.
        byte[] v8Header = new byte[64 + 32];
        BinaryPrimitives.WriteUInt16LittleEndian(v8Header.AsSpan(0, 2), WolfArchiveReader.MagicDx);
        BinaryPrimitives.WriteUInt16LittleEndian(v8Header.AsSpan(2, 2), 8);
        BinaryPrimitives.WriteUInt32LittleEndian(v8Header.AsSpan(4, 4), 1024); // headSize
        BinaryPrimitives.WriteUInt64LittleEndian(v8Header.AsSpan(8, 8), 64);   // dataStart
        BinaryPrimitives.WriteUInt64LittleEndian(v8Header.AsSpan(16, 8), 64);  // nameTabStart
        BinaryPrimitives.WriteUInt32LittleEndian(v8Header.AsSpan(44, 4), 0x9999u << 16); // encrypted + compressed head, unknown cryptVersion
        Array.Fill(v8Header, (byte)0xA5, 64, 32);

        Assert.Throws<InvalidDataException>(() => WolfArchiveReader.OpenBytes(v8Header));
    }

    private static byte[] BuildHuffmanHeaderOnly(uint origSize)
    {
        var bits = new List<int>(64 + 256 * 6);
        void WriteBitsMsb(uint value, int count)
        {
            for (int i = count - 1; i >= 0; i--)
                bits.Add((int)((value >> i) & 1));
        }

        WriteBitsMsb(31u, 6); // origBits = 32
        WriteBitsMsb(origSize, 32);
        WriteBitsMsb(15u, 6); // pressBits = 16
        WriteBitsMsb(0u, 16);
        for (int i = 0; i < 256; i++)
        {
            WriteBitsMsb(0u, 3);
            WriteBitsMsb(0u, 1);
            WriteBitsMsb(i == 0 ? 1u : 0u, 2);
        }
        while ((bits.Count & 7) != 0)
            bits.Add(0);

        byte[] bytes = new byte[bits.Count / 8];
        for (int i = 0; i < bits.Count; i++)
        {
            if (bits[i] != 0)
                bytes[i >> 3] |= (byte)(1 << (7 - (i & 7)));
        }
        return bytes;
    }

    // -------------------------------------------------------------------------
    // 6. WolfDataLoader CommonEvent bounds & checked u32 overflow conversion
    // -------------------------------------------------------------------------

    [Fact]
    public void WolfDataLoader_ParseCommonEvents_ValidatesRecordCountAndOverflows()
    {
        // Forged huge count in tiny buffer must throw InvalidDataException without huge dictionary allocation.
        byte[] badCount = BuildCommonEventHeader(count: 1000, bodyBytes: 32);
        Assert.Throws<InvalidDataException>(() => WolfDataLoader.ParseCommonEvents(badCount));

        byte[] overCap = BuildCommonEventHeader(count: (uint)WolfDataLoader.MaxCommonEvents + 1u, bodyBytes: 32);
        Assert.Throws<InvalidDataException>(() => WolfDataLoader.ParseCommonEvents(overCap));

        // CommonEvent id > int.MaxValue must throw InvalidDataException (not OverflowException).
        byte[] overflowId = BuildSingleCommonEventStream(eid: 0x8000_0001u, argPageCount: 0);
        Assert.Throws<InvalidDataException>(() => WolfDataLoader.ParseCommonEvents(overflowId));

        // argPageCount > Remaining must throw InvalidDataException (not OverflowException).
        byte[] badArgPage = BuildSingleCommonEventStream(eid: 1u, argPageCount: 0x8000_0050u);
        Assert.Throws<InvalidDataException>(() => WolfDataLoader.ParseCommonEvents(badArgPage));
    }

    private static byte[] BuildCommonEventHeader(uint count, int bodyBytes)
    {
        using var ms = new MemoryStream();
        ms.Write([0x00, 0x57, 0x00, 0x00, 0x4F, 0x4C]);
        ms.WriteByte(0x55);
        ms.Write([(byte)'F', (byte)'C', 0x00]);
        ms.WriteByte(0xC9);
        Span<byte> u32 = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(u32, count);
        ms.Write(u32);
        ms.Write(new byte[bodyBytes]);
        return ms.ToArray();
    }

    private static byte[] BuildSingleCommonEventStream(uint eid, uint argPageCount)
    {
        using var ms = new MemoryStream();
        void WriteU32(uint v)
        {
            Span<byte> b = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(b, v);
            ms.Write(b);
        }

        ms.Write([0x00, 0x57, 0x00, 0x00, 0x4F, 0x4C]);
        ms.WriteByte(0x55);
        ms.Write([(byte)'F', (byte)'C', 0x00]);
        ms.WriteByte(0xC9);
        WriteU32(1); // count = 1
        ms.WriteByte(0x8E);
        WriteU32(eid);
        ms.WriteByte(0); // rawCondition
        WriteU32(0); // condVar
        WriteU32(0); // condVal
        ms.WriteByte(0); // arg_num_count
        ms.WriteByte(0); // arg_str_count
        WriteU32(0); // title empty
        WriteU32(0); // lineCount = 0
        ms.Write([0x01, 0x00, 0x00, 0x00, 0x00]); // CommonUnknown4
        WriteU32(0); // memo empty
        ms.WriteByte(0x8F);
        WriteU32(0); // arg_names count = 0
        WriteU32(argPageCount);
        ms.Write(new byte[512]);
        return ms.ToArray();
    }

    // -------------------------------------------------------------------------
    // 7. ModVfs ZIP streaming bounds, nested patch flush, & script ownership
    // -------------------------------------------------------------------------

    [Fact]
    public void ModVfs_StreamingZipBounds_NestedPatchFlush_AndConsolidatedScriptRules()
    {
        string tmp = CreateTempDir("modvfs_b2");
        try
        {
            // Craft a ZIP whose Central Directory & Local Header claim 64_000_000 bytes for a 4-byte stored entry.
            string forgedZip = Path.Combine(tmp, "forged_len.zip");
            byte[] smallPayload = [0x89, 0x50, 0x4E, 0x47];
            using (var fs = new FileStream(forgedZip, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var archive = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: false))
            {
                ZipArchiveEntry e = archive.CreateEntry("Data/Picture/forged.png", CompressionLevel.NoCompression);
                using Stream es = e.Open();
                es.Write(smallPayload);
            }
            byte[] zipBytes = File.ReadAllBytes(forgedZip);
            // Patch the declared uncompressed size (from 4 to 60_000_000) in both Local File Header and Central Directory.
            PatchZipUncompressedSize(zipBytes, expectedOrigSize: (uint)smallPayload.Length, forgedSize: 60_000_000u);
            File.WriteAllBytes(forgedZip, zipBytes);

            var cfg = new ModConfigFileDto
            {
                Mods = new List<ModEntryDto>
                {
                    new() { Id = "forged", Name = "Forged", SourcePath = "forged_len.zip", Enabled = true, Order = 1 },
                },
            };
            using (var vfs = new ModVfs())
            {
                vfs.Mount(tmp, cfg);
                int maxRented = 0;
                bool readOk = vfs.TryReadTextureBytes(
                    "Picture/forged.png",
                    size =>
                    {
                        if (size > maxRented) maxRented = size;
                        return new byte[size];
                    },
                    _ => { },
                    out byte[]? buf,
                    out int len,
                    out _,
                    out _);
                Assert.True(readOk);
                Assert.NotNull(buf);
                Assert.Equal(smallPayload.Length, len);
                Assert.True(maxRented <= smallPayload.Length, $"rentBuffer was called with {maxRented} instead of streaming.");
            }

            // Consolidated script override directory ownership checks.
            Assert.True(ModVfs.IsScriptOverridePath("BasicData/CommonEvent.dat"));
            Assert.True(ModVfs.IsScriptOverridePath("CommonEvent.dat"));
            Assert.True(ModVfs.IsScriptOverridePath("MapData/Map001.mps"));
            Assert.False(ModVfs.IsScriptOverridePath("Picture/CommonEvent.dat"));
            Assert.False(ModVfs.IsScriptOverridePath("Picture/fake.mps"));
            Assert.False(ModVfs.IsScriptOverridePath("BasicData/Game.dat"));

            string nonScriptZip = Path.Combine(tmp, "non_script_misplaced.zip");
            using (var fs = new FileStream(nonScriptZip, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var archive = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: false))
            {
                using (var s1 = archive.CreateEntry("Data/Picture/CommonEvent.dat").Open())
                    s1.Write([1, 2, 3]);
                using (var s2 = archive.CreateEntry("Data/Picture/fake.mps").Open())
                    s2.Write([1, 2, 3]);
            }
            ModZipInspectionResult misplacedInspect = ModVfs.InspectZipArchive(nonScriptZip);
            Assert.True(misplacedInspect.Ok);
            Assert.False(misplacedInspect.HasScriptChanges);

            using (var vfs2 = new ModVfs())
            {
                vfs2.Mount(tmp, new ModConfigFileDto
                {
                    Mods = new List<ModEntryDto>
                    {
                        new() { Id = "misplaced", Name = "Misplaced", SourcePath = "non_script_misplaced.zip", Enabled = true, Order = 1 },
                    },
                });
                Assert.False(vfs2.HasActiveScriptOverrides);
                Assert.Equal("", vfs2.ScriptProfileHash);
            }

            // Nested patch extraction from directory flushes cleanly to disk and yields a valid archive.
            string srcDir = Path.Combine(tmp, "bundle_dir");
            Directory.CreateDirectory(Path.Combine(srcDir, "Data", "Picture"));
            Directory.CreateDirectory(Path.Combine(srcDir, "Hotfix", "Data", "Picture"));
            File.WriteAllBytes(Path.Combine(srcDir, "Data", "Picture", "a.png"), [0x89, 0x50]);
            File.WriteAllBytes(Path.Combine(srcDir, "Hotfix", "Data", "Picture", "b.png"), [0x89, 0x50, 0x4E, 0x47]);

            string extractedPatch = Path.Combine(tmp, "extracted_hotfix.zip");
            Assert.True(ModVfs.TryExtractNestedPatchZip(srcDir, isZip: false, "Hotfix", extractedPatch, out int count, out string err), err);
            Assert.Equal(1, count);
            using var checkZip = ZipFile.OpenRead(extractedPatch);
            Assert.NotNull(checkZip.GetEntry("Data/Picture/b.png"));
        }
        finally
        {
            Directory.Delete(tmp, recursive: true);
        }
    }

    private static void PatchZipUncompressedSize(byte[] zipBytes, uint expectedOrigSize, uint forgedSize)
    {
        int patched = 0;
        for (int i = 0; i <= zipBytes.Length - 30; i++)
        {
            if (zipBytes[i] == 0x50 && zipBytes[i + 1] == 0x4B && zipBytes[i + 2] == 0x03 && zipBytes[i + 3] == 0x04)
            {
                if (BinaryPrimitives.ReadUInt32LittleEndian(zipBytes.AsSpan(i + 22, 4)) == expectedOrigSize)
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(zipBytes.AsSpan(i + 22, 4), forgedSize);
                    patched++;
                }
            }
            else if (i <= zipBytes.Length - 46 && zipBytes[i] == 0x50 && zipBytes[i + 1] == 0x4B && zipBytes[i + 2] == 0x01 && zipBytes[i + 3] == 0x02)
            {
                if (BinaryPrimitives.ReadUInt32LittleEndian(zipBytes.AsSpan(i + 24, 4)) == expectedOrigSize)
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(zipBytes.AsSpan(i + 24, 4), forgedSize);
                    patched++;
                }
            }
        }
        Assert.Equal(2, patched);
    }

    // -------------------------------------------------------------------------
    // 8. GameDatabase row cap & FirstEmptyRowCore step budget
    // -------------------------------------------------------------------------

    [Fact]
    public void GameDatabase_EnforcesRowCountCap_AndFirstEmptyRowStepBudget()
    {
        var cdata = new GameDatabase.ContainerDto
        {
            Types =
            {
                new GameDatabase.TypeDto
                {
                    Fields =
                    {
                        new GameDatabase.FieldDto { Kind = "num", Index = 0 },
                        new GameDatabase.FieldDto { Kind = "str", Index = 0 },
                    },
                    Rows =
                    {
                        new GameDatabase.RowDto { Numbers = { 1 }, Strings = { "x" } },
                        new GameDatabase.RowDto { Numbers = { 2 }, Strings = { "y" } },
                    },
                },
            },
        };
        GameDatabase db = GameDatabase.CreateFromContainers(cdata, null, null);

        // Op 250 SetRowCount clamps to GameDatabase.MaxRowCount (100_000) and 0.
        db.Execute(new DbOp
        {
            Container = DbContainer.CData,
            Direction = DbDirection.Write,
            DbType = 0,
            DataId = GameDatabase.RowCountSet,
            Source = new DbValue(int.MaxValue),
        });
        Assert.Equal(GameDatabase.MaxRowCount, db.RowCount(DbContainer.CData, 0));

        db.Execute(new DbOp
        {
            Container = DbContainer.CData,
            Direction = DbDirection.Write,
            DbType = 0,
            DataId = GameDatabase.RowCountSet,
            Source = new DbValue(-50),
        });
        Assert.Equal(0, db.RowCount(DbContainer.CData, 0));

        // RestoreOverlays rejects row counts > MaxRowCount.
        var badOverlays = new SavedDbOverlays
        {
            RowCounts = { new SavedDbRowCount { Container = (int)DbContainer.CData, Type = 0, Count = 500_000 } },
        };
        db.RestoreOverlays(badOverlays);
        Assert.Equal(2, db.RowCount(DbContainer.CData, 0));
        Assert.Null(GameDatabase.OverlayIndex.Build(badOverlays) is { } idx && idx.RowCounts.ContainsKey((DbContainer.CData, 0)) ? idx : null);

        // FirstEmptyRowCore charges StepBudgetCharge and stops early when budget returns false.
        int chargedSteps = 0;
        db.StepBudgetCharge = steps =>
        {
            chargedSteps += steps;
            return false;
        };
        DbValue? firstEmpty = db.Read(new DbOp
        {
            Container = DbContainer.CData,
            Direction = DbDirection.Read,
            DbType = 0,
            ItemId = GameDatabase.FirstEmptyColumn,
        });
        Assert.NotNull(firstEmpty);
        Assert.Equal(2, firstEmpty!.Num);
        Assert.True(chargedSteps > 0);
    }

    // -------------------------------------------------------------------------
    // 9. ProgramLoader.LoadArtifact controlled failure on I/O & parse errors
    // -------------------------------------------------------------------------

    [Fact]
    public void ProgramLoader_LoadArtifact_ReturnsControlledFailureOnCorruptOrMissingSchema()
    {
        string tmp = CreateTempDir("prog_load_fail");
        try
        {
            ProgramLoader.ClearCache();

            string corruptJson = Path.Combine(tmp, "corrupt_programs.json");
            File.WriteAllText(corruptJson, "{ \"common_events\": [ { \"id\": ");
            Assert.Empty(ProgramLoader.LoadCommonEvents(corruptJson));
            Assert.Null(ProgramLoader.LoadMap(corruptJson, "M1.mps", 1));
            Assert.Empty(ProgramLoader.GetBaseMapIdsByFileName(corruptJson));

            string missingFieldJson = Path.Combine(tmp, "missing_id.json");
            File.WriteAllText(missingFieldJson, "{ \"common_events\": [ { \"title\": \"no_id\" } ] }");
            Assert.Empty(ProgramLoader.LoadCommonEvents(missingFieldJson));

            string corruptBr = Path.Combine(tmp, "corrupt_br.json.br");
            File.WriteAllBytes(corruptBr, [0xFF, 0x00, 0xAA, 0x55, 0x12]);
            Assert.Empty(ProgramLoader.LoadCommonEvents(Path.Combine(tmp, "corrupt_br.json")));
        }
        finally
        {
            ProgramLoader.ClearCache();
            Directory.Delete(tmp, recursive: true);
        }
    }

    // -------------------------------------------------------------------------
    // 10. storage startup cleanup, .bak cache invalidation, HBOX UTF-8, SavedPicture transfers
    // -------------------------------------------------------------------------

    [Fact]
    public void SaveBatchTransaction_CleanupStaleArtifacts_RemovesStageAndTxBakOnly()
    {
        string tmp = CreateTempDir("stale_stage");
        try
        {
            string target = Path.Combine(tmp, "save_01.json");
            File.WriteAllText(target, "{}");
            string stage = target + ".stage.deadbeef";
            string txbak = target + ".txbak.deadbeef";
            string unrelated = Path.Combine(tmp, "keep.tmp");
            File.WriteAllText(stage, "stage");
            File.WriteAllText(txbak, "bak");
            File.WriteAllText(unrelated, "keep");

            int removed = SaveBatchTransaction.CleanupStaleArtifacts(tmp);
            Assert.Equal(2, removed);
            Assert.False(File.Exists(stage));
            Assert.False(File.Exists(txbak));
            Assert.True(File.Exists(target));
            Assert.True(File.Exists(unrelated));

            File.WriteAllText(stage, "stage");
            Assert.Equal(1, SaveBatchTransaction.CleanupStaleArtifacts(target));
            Assert.False(File.Exists(stage));
        }
        finally
        {
            Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public void SaveSlotStore_InvalidateBakCache_AlsoEvictsCachedMainEntry()
    {
        string tmp = CreateTempDir("bak_cache");
        try
        {
            string savePath = Path.Combine(tmp, "save_01.json");
            var state = new SaveState
            {
                Schema = SaveState.SchemaName,
                SchemaVersion = SaveState.SchemaVersionNumber,
                MapId = 1,
                MapFile = "SampleMapA.mps",
                PlayFrames = 60,
            };
            SaveCodec.Write(savePath, state);
            var store = new SaveSlotStore(new TestVmSession(), new TestGameView(), savePath);
            Assert.True(store.ReadCachedSave(savePath).Exists);

            long len = new FileInfo(savePath).Length;
            DateTime stamp = File.GetLastWriteTimeUtc(savePath);
            File.WriteAllBytes(savePath, new byte[len]);
            File.SetLastWriteTimeUtc(savePath, stamp);

            store.InvalidateSaveCache(savePath + ".bak");
            Assert.False(store.ReadCachedSave(savePath).Exists);
        }
        finally
        {
            Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public void HboxRmmvSaveAdapter_RejectsLoneSurrogateTemplate()
    {
        string badJson = "{\"variables\":{\"_data\":[]},\"note\":\"x" + (char)0xD800 + "y\"}";
        string compressed = LzStringCodec.CompressToBase64(badJson);
        byte[] payload = System.Text.Encoding.ASCII.GetBytes(compressed);
        SaveImportResult res = SaveFormatRegistry.HboxRmmv.Import(payload, new SaveImportContext());
        Assert.False(res.Ok);
    }

    [Fact]
    public void SavedPicture_AnimateAndEffects290_RoundtripAndLegacyCompatibility()
    {
        using var fxDoc = System.Text.Json.JsonDocument.Parse(
            "{\"color_corr\":[1,2,3],\"zoom\":{\"scale\":1.25},\"effects\":[{\"kind\":5}]}");
        var state = new SaveState
        {
            Schema = SaveState.SchemaName,
            SchemaVersion = SaveState.SchemaVersionNumber,
            MapId = 1,
            MapFile = "SampleMapA.mps",
            PlayFrames = 60,
            Pictures = new List<SavedPicture>
            {
                new()
                {
                    Number = 3,
                    Kind = 0,
                    Action = 0,
                    File = "Picture/hero.png",
                    Args = new List<int> { 0, 1, 1, 1, 255, 100, 100, 100, 0 },
                    Animate = new List<int> { 12, 0, 1, 0, 1 },
                    Effects290 = fxDoc.RootElement.Clone(),
                }
            }
        };
        Assert.True(SaveCodec.TryToBytes(state, out byte[] bytes, out string error), error);
        SaveState? parsed = SaveCodec.FromJson(System.Text.Encoding.UTF8.GetString(bytes));
        Assert.NotNull(parsed);
        SavedPicture pic = Assert.Single(parsed!.Pictures);
        Assert.Equal(new[] { 12, 0, 1, 0, 1 }, pic.Animate);
        Assert.NotNull(pic.Effects290);
        Assert.Equal(System.Text.Json.JsonValueKind.Object, pic.Effects290!.Value.ValueKind);
        Assert.Contains("\"scale\"", pic.Effects290.Value.GetRawText());
        Assert.Contains("1.25", pic.Effects290.Value.GetRawText());

        const string legacyPic = "{\"schema\":\"lwsmf.save\",\"schema_version\":3,\"map_id\":1,\"map_file\":\"SampleMapA.mps\",\"pictures\":[{\"number\":3,\"kind\":0,\"action\":0,\"file\":\"Picture/hero.png\"}]}";
        SaveState? legacy = SaveCodec.FromJson(legacyPic);
        Assert.NotNull(legacy);
        Assert.Single(legacy!.Pictures);
        Assert.Null(legacy.Pictures[0].Animate);
        Assert.Null(legacy.Pictures[0].Effects290);
    }
}
