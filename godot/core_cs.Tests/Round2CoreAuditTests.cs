using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using Lwsmf.Core;
using Xunit;

namespace Lwsmf.Core.Tests;

public sealed class Round2CoreAuditTests
{
    private static string CreateTempDir(string prefix)
    {
        string dir = Path.Combine(Path.GetTempPath(), $"lwsmf_r2b2_{prefix}_{Guid.NewGuid():N}");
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
        public string LastStatus { get; private set; } = "";
        public void SetStatus(string text) => LastStatus = text;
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

    private sealed class PictureCaptureHost : NullHost
    {
        public readonly List<PictureCmd> Commands = new();
        public override void Picture(PictureCmd cmd) => Commands.Add(cmd);
    }

    [Fact]
    public void B2_1_CoroutineDegradation_ClearsDanglingParentIdAndChildWait_AndPassesValidate()
    {
        string tmp = CreateTempDir("b21");
        try
        {
            string programsPath = Path.Combine(tmp, "programs.json");
            File.WriteAllText(programsPath, """
            {
              "common_events": [
                {
                  "id": 10,
                  "title": "ValidCE10",
                  "slots": [
                    { "op": 180, "params": [10], "strings": [] }
                  ]
                },
                {
                  "id": 11,
                  "title": "ValidCE11",
                  "slots": [
                    { "op": 180, "params": [10], "strings": [] }
                  ]
                }
              ],
              "maps": [
                {
                  "id": 1005,
                  "file": "SampleMapA.mps",
                  "width": 10,
                  "height": 10,
                  "events": []
                }
              ]
            }
            """);

            string saveDir = Path.Combine(tmp, "saves");
            Directory.CreateDirectory(saveDir);
            string slot1Path = Path.Combine(saveDir, "save_01.json");
            string degradedSlotPath = Path.Combine(saveDir, "save_02.json");

            var state = new SaveState
            {
                MapId = 1005,
                MapFile = "SampleMapA.mps",
                Instances =
                {
                    // Missing CE 999 -> dropped during restore.
                    new SavedInstance
                    {
                        Id = 1,
                        EventId = 999,
                        Kind = "ce",
                        Pc = 0,
                        WaitKind = (int)WaitStateKind.Child,
                        WaitChild = 2,
                    },
                    // Valid CE 10 whose ParentId=1 (dropped) and WaitChild=3 (also dropped).
                    new SavedInstance
                    {
                        Id = 2,
                        ParentId = 1,
                        EventId = 10,
                        Kind = "ce",
                        Pc = 0,
                        WaitKind = (int)WaitStateKind.Child,
                        WaitChild = 3,
                    },
                    // Missing CE 998 -> dropped during restore.
                    new SavedInstance
                    {
                        Id = 3,
                        ParentId = 2,
                        EventId = 998,
                        Kind = "ce",
                        Pc = 0,
                    },
                    // Valid CE 10 whose ParentId=2 (survives).
                    new SavedInstance
                    {
                        Id = 4,
                        ParentId = 2,
                        EventId = 10,
                        Kind = "ce",
                        Pc = 0,
                    },
                    // Valid CE 10 with out-of-bounds Pc -> dropped during restore.
                    new SavedInstance
                    {
                        Id = 5,
                        EventId = 10,
                        Kind = "ce",
                        Pc = 99,
                    },
                    // Valid CE 11 whose ParentId=5 (dropped due to Pc out of bounds).
                    new SavedInstance
                    {
                        Id = 6,
                        ParentId = 5,
                        EventId = 11,
                        Kind = "ce",
                        Pc = 0,
                    },
                }
            };
            Assert.True(SaveCodec.Validate(state));
            SaveCodec.Write(degradedSlotPath, state);

            var vm = new TestVmSession();
            foreach (var kv in ProgramLoader.LoadCommonEvents(programsPath))
                vm.Vm.RegisterProgram(kv.Value);
            var view = new TestGameView();
            var session = new GameSession(vm, view, programsPath, slot1Path);

            Assert.True(session.LoadGameFrom(degradedSlotPath));
            Assert.False(string.IsNullOrEmpty(session.LastLoadWarning));

            Instance? inst2 = vm.Vm.FindInstance(2);
            Instance? inst4 = vm.Vm.FindInstance(4);
            Instance? inst6 = vm.Vm.FindInstance(6);
            Assert.NotNull(inst2);
            Assert.NotNull(inst4);
            Assert.NotNull(inst6);
            Assert.Null(inst2!.ParentId);
            Assert.Equal(WaitStateKind.None, inst2.Wait.Kind);
            Assert.True(inst2.JustResumedFromChild);
            Assert.Equal(2, inst4!.ParentId);
            Assert.Null(inst6!.ParentId);

            SaveState? rebuilt = session.BuildSaveState();
            Assert.NotNull(rebuilt);
            Assert.True(SaveCodec.Validate(rebuilt!));

            string reSavedPath = Path.Combine(saveDir, "save_03.json");
            Assert.True(session.SaveGameTo(reSavedPath, 3));
            Assert.NotNull(SaveCodec.Read(reSavedPath));
        }
        finally
        {
            Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public void B2_2_SaveSlotStore_TransientIoError_DoesNotPoisonSaveReadCache()
    {
        string tmp = CreateTempDir("b22");
        try
        {
            string savePath = Path.Combine(tmp, "save_01.json");
            var state = new SaveState { MapId = 1005, MapFile = "SampleMapA.mps", PlayFrames = 321 };
            state.Vars.AddRange(new[] { 0, 42 });
            SaveCodec.Write(savePath, state);

            var vm = new TestVmSession();
            var view = new TestGameView();
            var store = new SaveSlotStore(vm, view, savePath);

            // Simulate transient exclusive OS/AV lock while file stamp remains intact.
            using (var locked = new FileStream(savePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                SaveSlotStore.CachedSaveEntry lockedEntry = store.ReadCachedSave(savePath);
                Assert.False(lockedEntry.Exists);
                Assert.Null(lockedEntry.State);
            }

            // Once lock clears (without modifying mtime/length), ReadCachedSave must retry and succeed.
            SaveSlotStore.CachedSaveEntry retried = store.ReadCachedSave(savePath);
            Assert.True(retried.Exists);
            Assert.NotNull(retried.State);
            Assert.Equal(321L, retried.State!.PlayFrames);
            Assert.Equal(42, retried.State.Vars[1]);
        }
        finally
        {
            Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public void B2_3_RetailSaveTransfer_ImportSystemSaveFile_TransientLockAndCorruptPreserveSystemJson()
    {
        string tmp = CreateTempDir("b23");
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
            string systemPath = Path.Combine(saveDir, "System.json");

            var existingSystem = new SaveState { MapId = 0, PlayFrames = 555 };
            while (existingSystem.Vars.Count <= 50) existingSystem.Vars.Add(0);
            existingSystem.Vars[50] = 777;
            SaveCodec.Write(systemPath, existingSystem);

            string commonPath = Path.Combine(tmp, "common.rpgsave");
            string hboxCommonJson = "{\"gameVariables\":{\"@\":\"Game_Variables\",\"_data\":[null,1,2,3]}}";
            File.WriteAllText(commonPath, LzStringCodec.CompressToBase64(hboxCommonJson));

            var vm = new TestVmSession();
            var view = new TestGameView();
            var store = new SaveSlotStore(vm, view, slot1Path);
            var transfer = new RetailSaveTransfer(vm, programsPath, store);

            // 1. Transient exclusive lock on System.json must abort without clobbering.
            using (var locked = new FileStream(systemPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Assert.False(transfer.ImportSystemSaveFile(commonPath, "System.json", out string lockErr));
                Assert.False(string.IsNullOrEmpty(lockErr));
            }
            SaveState? afterLock = SaveCodec.Read(systemPath);
            Assert.NotNull(afterLock);
            Assert.Equal(777, afterLock!.Vars[50]);

            // 2. Corrupt System.json must also abort without overwriting.
            string corruptText = "{corrupt_system_json";
            File.WriteAllText(systemPath, corruptText);
            Assert.False(transfer.ImportSystemSaveFile(commonPath, "System.json", out string corruptErr));
            Assert.False(string.IsNullOrEmpty(corruptErr));
            Assert.Equal(corruptText, File.ReadAllText(systemPath));

            // 3. Missing System.json (NotFound) is allowed to create a new System.json.
            File.Delete(systemPath);
            Assert.True(transfer.ImportSystemSaveFile(commonPath, "System.json", out string okErr), okErr);
            SaveState? created = SaveCodec.Read(systemPath);
            Assert.NotNull(created);
            Assert.Equal(SaveFormatIds.HboxRmmv, created!.SourceFormat);
        }
        finally
        {
            Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public void B2_4_WolfArchiveReader_RejectsMalformedPressDataSizeAndOverflow()
    {
        // Build a minimal unencrypted DXArchive v8 with HuffmanEncodeKB = 1 (hBytes = 1024),
        // valid HuffPressDataSize pointing to tiny Huffman output (>= 2048 bytes),
        // and forged PressDataSize = 0x7FFF_FFFF (2 GiB - 1) and >= 4 GiB.
        byte[] dummyHuffPayload = BuildStoredHuffmanPayload(2048);

        byte[] archiveHugePress = BuildMinimalUnencryptedV8Archive(
            "test.txt",
            dataSize: 10,
            pressDataSize: 0x7FFF_FFFFUL,
            huffPressDataSize: (ulong)dummyHuffPayload.Length,
            dataPayload: dummyHuffPayload,
            huffmanKb: 1);

        using (var reader = WolfArchiveReader.OpenBytes(archiveHugePress))
        {
            Assert.Single(reader.Entries);
            Assert.Throws<InvalidDataException>(() => reader.ReadEntry(reader.Entries[0]));
        }

        byte[] archiveOverflowPress = BuildMinimalUnencryptedV8Archive(
            "test.txt",
            dataSize: 10,
            pressDataSize: 0x1_0000_0000UL,
            huffPressDataSize: (ulong)dummyHuffPayload.Length,
            dataPayload: dummyHuffPayload,
            huffmanKb: 1);

        using (var reader = WolfArchiveReader.OpenBytes(archiveOverflowPress))
        {
            Assert.Throws<InvalidDataException>(() => reader.ReadEntry(reader.Entries[0]));
        }

        byte[] archiveOverflowOffset = BuildMinimalUnencryptedV8Archive(
            "test.txt",
            dataSize: 10,
            pressDataSize: WolfArchiveReader.NoCompress,
            huffPressDataSize: WolfArchiveReader.NoCompress,
            dataPayload: new byte[10],
            huffmanKb: 0xFF,
            dataAddressOverride: ulong.MaxValue - 1);

        using (var reader = WolfArchiveReader.OpenBytes(archiveOverflowOffset))
        {
            Assert.Throws<InvalidDataException>(() => reader.ReadEntry(reader.Entries[0]));
        }
    }

    [Fact]
    public void B2_5_Opcode150_PictureMask_UsesTopNibble0xF000_0000()
    {
        var host = new PictureCaptureHost();
        var vm = new EventVm { Host = host };
        vm.Vars.Set(5, 77);

        int packedHighNibble = unchecked((int)0x1000_0000u) | (Magic.VarBase + 5);
        int plainVar = Magic.VarBase + 5;
        int literalWithBit24 = 0x0100_0000 | 42;

        vm.RegisterProgram(Program.FromSlots(1, "PicMask", new List<Slot>
        {
            Slot.Command(150, new[] { 0, 1, packedHighNibble, plainVar, literalWithBit24 }, new[] { "pic.png" }),
            Slot.Command(172)
        }));
        vm.CreateInstance(1);
        vm.StepFrame();

        Assert.Single(host.Commands);
        PictureCmd cmd = host.Commands[0];
        Assert.Equal(packedHighNibble, cmd.Args[0]);
        Assert.Equal(77, cmd.Args[1]);
        Assert.Equal(literalWithBit24, cmd.Args[2]);
    }

    [Fact]
    public void B2_5_GameDatabase_IsTextDestination_CoversCself5To9AndSysStr()
    {
        Assert.True(GameDatabase.IsTextDestination(Magic.StrBase));
        Assert.True(GameDatabase.IsTextDestination(Magic.StrBase + 50));
        Assert.True(GameDatabase.IsTextDestination(Magic.SelfBase + 5));
        Assert.True(GameDatabase.IsTextDestination(Magic.SelfBase + 9));
        Assert.True(GameDatabase.IsTextDestination(Magic.SelfBase + 605));
        Assert.True(GameDatabase.IsTextDestination(Magic.SelfBase + 609));
        Assert.True(GameDatabase.IsTextDestination(Magic.SysBase + Magic.SysStrOffset));
        Assert.True(GameDatabase.IsTextDestination(Magic.SysBase + Magic.SysStrOffset + 12));

        Assert.False(GameDatabase.IsTextDestination(null));
        Assert.False(GameDatabase.IsTextDestination(Magic.SelfBase));
        Assert.False(GameDatabase.IsTextDestination(Magic.SelfBase + 4));
        Assert.False(GameDatabase.IsTextDestination(Magic.SelfBase + 604));
        Assert.False(GameDatabase.IsTextDestination(Magic.VarBase + 5));
        Assert.False(GameDatabase.IsTextDestination(Magic.SysBase + 5));

        var db = GameDatabase.CreateFromContainers(null, null, null);
        DbValue? cself5Read = db.Read(new DbOp
        {
            Container = DbContainer.CData,
            Direction = DbDirection.Read,
            DbType = 0,
            DataId = GameDatabase.ExtensionRowBase,
            ItemId = 0,
            Destination = Magic.SelfBase + 5
        });
        Assert.NotNull(cself5Read);
        Assert.True(cself5Read!.IsString);

        DbValue? sysStrRead = db.Read(new DbOp
        {
            Container = DbContainer.CData,
            Direction = DbDirection.Read,
            DbType = 0,
            DataId = GameDatabase.ExtensionRowBase,
            ItemId = 0,
            Destination = Magic.SysBase + Magic.SysStrOffset + 3
        });
        Assert.NotNull(sysStrRead);
        Assert.True(sysStrRead!.IsString);
    }

    [Fact]
    public void B2_5_ProgramLoader_CapsExcessivePageAndPageCount()
    {
        string tmp = CreateTempDir("progpages");
        try
        {
            string path1 = Path.Combine(tmp, "bad_count.json");
            File.WriteAllText(path1, """
            {
              "common_events": [],
              "maps": [
                {
                  "id": 1,
                  "file": "M1.mps",
                  "width": 10,
                  "height": 10,
                  "events": [
                    { "id": 1, "page": 0, "page_count": 500000000, "slots": [] }
                  ]
                }
              ]
            }
            """);
            Assert.Throws<InvalidDataException>(() => ProgramLoader.LoadMap(path1, "M1.mps", 1));

            string path2 = Path.Combine(tmp, "bad_index.json");
            File.WriteAllText(path2, """
            {
              "common_events": [],
              "maps": [
                {
                  "id": 1,
                  "file": "M1.mps",
                  "width": 10,
                  "height": 10,
                  "events": [
                    { "id": 1, "page": 500000000, "page_count": 1, "slots": [] }
                  ]
                }
              ]
            }
            """);
            Assert.Throws<InvalidDataException>(() => ProgramLoader.LoadMap(path2, "M1.mps", 1));
        }
        finally
        {
            Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public void B2_5_Opcode122_CapsSingleStringLength()
    {
        var vm = new EventVm();
        string chunk = new string('A', 4096);
        vm.Vars.SetStr(0, chunk);
        vm.Vars.SetStr(1, new string('B', 2048));

        // 20 iterations of s0 += s0 would reach 4 GiB without cap; must clamp cleanly at MaxStringChars.
        var prog = new Program
        {
            Id = 1,
            Title = "StrCap",
            Slots =
            {
                Slot.Command(122, new[] { Magic.StrBase + 0, 0x0101, Magic.StrBase + 0 }),
                Slot.Command(122, new[] { Magic.StrBase + 1, 0x0900 }, new[] { "B", new string('C', 2048) }),
                Slot.Command(172)
            }
        };
        vm.RegisterProgram(prog);
        for (int i = 0; i < 12; i++)
        {
            vm.CreateInstance(1);
            vm.StepFrame();
        }

        Assert.True(vm.Vars.GetStr(0).Length <= EventVm.MaxStringChars);
        Assert.Equal(EventVm.MaxStringChars, vm.Vars.GetStr(0).Length);
        Assert.True(vm.Vars.GetStr(1).Length <= EventVm.MaxStringChars);
        Assert.Equal(EventVm.MaxStringChars, vm.Vars.GetStr(1).Length);
    }

    [Fact]
    public void B2_5_SaveBatchTransaction_RedactsLogsAndPropagatesRollbackFailure()
    {
        string tmp = CreateTempDir("txrollback");
        try
        {
            string fileA = Path.Combine(tmp, "save_01.json");
            string fileB = Path.Combine(tmp, "System.json");
            SaveCodec.Write(fileA, new SaveState { MapId = 1005, LeaderX = 1 });
            SaveCodec.Write(fileB, new SaveState { MapId = 0, PlayFrames = 2 });

            var tx = new SaveBatchTransaction();
            tx.StageSave(fileA, new SaveState { MapId = 1005, LeaderX = 99 });
            tx.StageSave(fileB, new SaveState { MapId = 0, PlayFrames = 88 });

            TextWriter origErr = Console.Error;
            using var capturedErr = new StringWriter();
            Console.SetError(capturedErr);
            try
            {
                IOException ex = Assert.Throws<IOException>(() =>
                    tx.Commit(onBeforeCommit: target =>
                    {
                        if (string.Equals(Path.GetFileName(target), "System.json", StringComparison.OrdinalIgnoreCase))
                        {
                            // Remove all txbak files so Rollback of fileA fails.
                            foreach (string bak in Directory.GetFiles(tmp, "*.txbak.*"))
                                File.Delete(bak);
                            throw new IOException("simulated commit failure");
                        }
                    }));

                Assert.Contains("rollback failed", ex.Message, StringComparison.OrdinalIgnoreCase);
                Assert.IsType<AggregateException>(ex.InnerException);
            }
            finally
            {
                Console.SetError(origErr);
            }

            string errLog = capturedErr.ToString();
            Assert.Contains("save_01.json", errLog);
            Assert.DoesNotContain(tmp, errLog, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public void B2_5_ModConfigStore_DistinguishesIoLockAndRejectsMultiDotAndTruncatedReservedNames()
    {
        Assert.Equal("mod.zip", ModConfigStore.SanitizeModFileName("CON.foo.zip", requireZipExtension: true));
        Assert.Equal("mod", ModConfigStore.SanitizeModFileName("NUL.tar.gz", requireZipExtension: false));
        Assert.Equal("mod.zip", ModConfigStore.SanitizeModFileName("COM1   .extra.zip", requireZipExtension: true));
        Assert.Equal("mod.zip", ModConfigStore.SanitizeModFileName("CON." + new string('a', 200) + ".zip", requireZipExtension: true));

        string tmp = CreateTempDir("modcfglock");
        try
        {
            string missingDir = Path.Combine(tmp, "does_not_exist");
            Assert.Empty(ModConfigStore.Load(missingDir).Mods);

            Directory.CreateDirectory(Path.Combine(tmp, "mod_a"));
            var cfg = new ModConfigFileDto
            {
                Mods =
                {
                    new ModEntryDto { Id = "mod_a", Name = "Mod A", SourcePath = "mod_a", Enabled = false, Order = 1 }
                }
            };
            ModConfigStore.Save(tmp, cfg);
            string cfgPath = ModConfigStore.GetConfigPath(tmp);

            using (var locked = new FileStream(cfgPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Assert.Throws<IOException>(() => ModConfigStore.Load(tmp));
                Assert.Throws<IOException>(() => ModConfigStore.SyncWithDirectory(tmp));
                Assert.False(ModConfigStore.TryLoad(tmp, out _, out string err));
                Assert.False(string.IsNullOrEmpty(err));
            }

            ModConfigFileDto reloaded = ModConfigStore.Load(tmp);
            Assert.Single(reloaded.Mods);
            Assert.False(reloaded.Mods[0].Enabled);
        }
        finally
        {
            Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public void B2_5_LanPeerRegistry_IndexesByIpAndDeviceId_AndEnforcesPerIpCap()
    {
        var reg = new LanPeerRegistry("self", ttlMs: 10_000, maxPeers: 8, maxPeersPerIp: 2);
        Assert.True(reg.Upsert(new LanPeerBeaconDto { DeviceId = "peer1", DeviceName = "Legit", HttpPort = 18080 }, "192.168.1.10", 1000));
        // Spoof same device_id from another IP -> must not overwrite legit entry.
        Assert.True(reg.Upsert(new LanPeerBeaconDto { DeviceId = "peer1", DeviceName = "Spoof", HttpPort = 19999 }, "192.168.1.99", 1100));

        // Flood 5 distinct device_ids from 192.168.1.99 -> per-IP cap (2) prevents evicting 192.168.1.10.
        for (int i = 0; i < 5; i++)
        {
            Assert.True(reg.Upsert(new LanPeerBeaconDto { DeviceId = $"flood_{i}", HttpPort = 18081 + i }, "192.168.1.99", 1200 + i));
        }

        List<LanPeerEntry> active = reg.GetActivePeers(2000);
        Assert.Equal(3, active.Count);
        Assert.Contains(active, p => p.Ip == "192.168.1.10" && p.DeviceId == "peer1" && p.HttpPort == 18080);
        Assert.Equal(2, active.FindAll(p => p.Ip == "192.168.1.99").Count);
    }

    [Fact]
    public void B2_5_WolfDataLoader_ZeroFieldRowCountGuard_And_MapTileData_Cap()
    {
        // Minimal DataBase.dat with 1 type having fieldCount = 0 and rowCount = 50000.
        using (var ms = new MemoryStream())
        using (var bw = new BinaryWriter(ms))
        {
            bw.Write(new byte[] { 0x00, 0x57, 0x00, 0x00, 0x4F, 0x4C });
            bw.Write((byte)0);
            bw.Write(new byte[] { (byte)'F', (byte)'M', 0x00 });
            bw.Write((byte)0xC2); // version
            bw.Write(1u); // typeCount = 1
            bw.Write(new byte[] { 0xFE, 0xFF, 0xFF, 0xFF }); // DbTypeSep
            bw.Write(0u); // dataIdMethod
            bw.Write(0u); // fieldCount = 0
            bw.Write(50000u); // rowCount = 50000
            bw.Write((byte)0xC2);
            bw.Flush();
            Assert.Throws<InvalidDataException>(() => WolfDataLoader.ParseDatabase(ms.ToArray()));
        }

        // Retail-compatible zero-field type (e.g. rowCount = 800) must still load cleanly.
        using (var ms = new MemoryStream())
        using (var bw = new BinaryWriter(ms))
        {
            bw.Write(new byte[] { 0x00, 0x57, 0x00, 0x00, 0x4F, 0x4C });
            bw.Write((byte)0);
            bw.Write(new byte[] { (byte)'F', (byte)'M', 0x00 });
            bw.Write((byte)0xC2);
            bw.Write(1u);
            bw.Write(new byte[] { 0xFE, 0xFF, 0xFF, 0xFF });
            bw.Write(0u);
            bw.Write(0u);
            bw.Write(800u);
            bw.Write((byte)0xC2);
            bw.Flush();
            GameDatabase.ContainerDto parsed = WolfDataLoader.ParseDatabase(ms.ToArray());
            Assert.Single(parsed.Types);
            Assert.Equal(800, parsed.Types[0].RowCount);
        }

        string tmp = CreateTempDir("mapcap");
        try
        {
            string tilesPath = Path.Combine(tmp, "map_tiles.json");
            File.WriteAllText(tilesPath, """
            {
              "tilesets": [ { "index": 0, "passability": "" } ],
              "maps": [
                { "id": 1, "file": "M1.mps", "width": 5000, "height": 5000, "tileset_id": 0, "layers": [] }
              ]
            }
            """);
            Assert.Null(MapTileData.Load(tilesPath));

            var tileData = new MapTileData();
            tileData.Tilesets.Add(new MapTileset { Index = 0, Passability = Array.Empty<uint>() });
            tileData.Maps.Add(new MapTileEntry
            {
                Id = 1,
                Width = 10,
                Height = 10,
                TilesetId = 0,
                Layers = { new uint[100] }
            });
            Assert.Null(tileData.BuildTerrain(new MapDefinition { Id = 1, Width = 5000, Height = 5000 }));
        }
        finally
        {
            Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public void B2_5_ModVfs_PreflightCdLiveCount_And_HboxBundleBudgetAndMapValidation()
    {
        string tmp = CreateTempDir("zipcd");
        try
        {
            // Forge a ZIP with 10 real entries, then patch EOCD totalEntries/diskEntries down to 1.
            string zipPath = Path.Combine(tmp, "forged_eocd.zip");
            using (var fs = new FileStream(zipPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
            using (var za = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: true))
            {
                for (int i = 0; i < 10; i++)
                {
                    var e = za.CreateEntry($"Data/file_{i}.txt");
                    using var es = e.Open();
                    es.WriteByte((byte)'x');
                }
            }

            byte[] zipBytes = File.ReadAllBytes(zipPath);
            int eocdOffset = -1;
            for (int i = zipBytes.Length - 22; i >= 0; i--)
            {
                if (zipBytes[i] == 0x50 && zipBytes[i + 1] == 0x4B && zipBytes[i + 2] == 0x05 && zipBytes[i + 3] == 0x06)
                {
                    eocdOffset = i;
                    break;
                }
            }
            Assert.True(eocdOffset >= 0);
            BinaryPrimitives.WriteUInt16LittleEndian(zipBytes.AsSpan(eocdOffset + 8, 2), 1);
            BinaryPrimitives.WriteUInt16LittleEndian(zipBytes.AsSpan(eocdOffset + 10, 2), 1);
            File.WriteAllBytes(zipPath, zipBytes);

            using (var fs = new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                Assert.False(ModVfs.TryPreflightZipEntryCount(fs, maxEntries: 5, out _));
            }

            // HBOX bundle map existence validation: bundle targets bedroom map 1005, absent from programs.json.
            string programsPath = Path.Combine(tmp, "programs.json");
            File.WriteAllText(programsPath, """
            {
              "common_events": [],
              "maps": [ { "id": 2000, "file": "OtherMap.mps", "width": 10, "height": 10, "events": [] } ]
            }
            """);
            string saveDir = Path.Combine(tmp, "saves");
            Directory.CreateDirectory(saveDir);
            var vm = new TestVmSession();
            var view = new TestGameView();
            var store = new SaveSlotStore(vm, view, Path.Combine(saveDir, "save_01.json"));
            var transfer = new RetailSaveTransfer(vm, programsPath, store);

            string slotPayload = LzStringCodec.CompressToBase64("{\"variables\":{\"@\":\"Game_Variables\",\"_data\":[null,5]}}");
            string bundlePath = Path.Combine(tmp, "bundle.json");
            File.WriteAllText(bundlePath, "{\"RPG File1\":\"" + slotPayload + "\"}");
            Assert.False(transfer.ImportHboxBundleToSaveDir(bundlePath, out _, out string mapErr));
            Assert.Contains("不存在", mapErr);

            // HBOX bundle cumulative decompression budget guard across multiple large slots.
            string programsPathWithMap = Path.Combine(tmp, "programs_with_map.json");
            File.WriteAllText(programsPathWithMap, """
            {
              "common_events": [],
              "maps": [ { "id": 1005, "file": "SampleMapA.mps", "width": 10, "height": 10, "events": [] } ]
            }
            """);
            var transferWithMap = new RetailSaveTransfer(vm, programsPathWithMap, store);
            string largePadding = new string('1', 3_800_000);
            string hugeSlotPayload = LzStringCodec.CompressToBase64("{\"variables\":{\"@\":\"Game_Variables\",\"_data\":[null,1]},\"note\":\"" + largePadding + "\"}");
            var sb = new StringBuilder("{");
            for (int s = 1; s <= 5; s++)
            {
                if (s > 1) sb.Append(',');
                sb.Append($"\"RPG File{s}\":\"{hugeSlotPayload}\"");
            }
            sb.Append('}');
            string hugeBundlePath = Path.Combine(tmp, "huge_bundle.json");
            File.WriteAllText(hugeBundlePath, sb.ToString());
            Assert.False(transferWithMap.ImportHboxBundleToSaveDir(hugeBundlePath, out _, out string budgetErr));
            Assert.Contains("budget", budgetErr, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public void B2_5b_ModVfs_PreflightZipTrailingBytesAndMissingEocd_FailClosed()
    {
        string tmp = CreateTempDir("ziptrail");
        try
        {
            static byte[] BuildZipBytes(string dir, string name, int entryCount)
            {
                string path = Path.Combine(dir, name);
                using (var fs = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
                using (var za = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: true))
                {
                    for (int i = 0; i < entryCount; i++)
                    {
                        var e = za.CreateEntry($"Data/file_{i}.txt");
                        using var es = e.Open();
                        es.WriteByte((byte)'x');
                    }
                }
                return File.ReadAllBytes(path);
            }

            static byte[] BuildOutOfBoundsEocdDecoy()
            {
                byte[] decoy = new byte[22];
                decoy[0] = 0x50;
                decoy[1] = 0x4B;
                decoy[2] = 0x05;
                decoy[3] = 0x06;
                BinaryPrimitives.WriteUInt32LittleEndian(decoy.AsSpan(12, 4), 0x00100000u); // cdSize > file
                BinaryPrimitives.WriteUInt32LittleEndian(decoy.AsSpan(16, 4), 0x00100000u); // cdOffset > file
                return decoy;
            }

            // 1. Over-limit ZIP with 1 trailing byte after EOCD must still be rejected.
            byte[] overZip = BuildZipBytes(tmp, "over.zip", 10);
            string overTrailingPath = Path.Combine(tmp, "over_trailing_1byte.zip");
            byte[] overPlusOne = new byte[overZip.Length + 1];
            Buffer.BlockCopy(overZip, 0, overPlusOne, 0, overZip.Length);
            overPlusOne[^1] = 0x00;
            File.WriteAllBytes(overTrailingPath, overPlusOne);
            using (var fs = new FileStream(overTrailingPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                Assert.False(ModVfs.TryPreflightZipEntryCount(fs, maxEntries: 5, out string err));
                Assert.False(string.IsNullOrEmpty(err));
            }

            // 2. Over-limit ZIP with out-of-bounds PK\x05\x06 decoy in trailing garbage must still be rejected.
            byte[] decoy = BuildOutOfBoundsEocdDecoy();
            string overDecoyPath = Path.Combine(tmp, "over_decoy.zip");
            byte[] overPlusDecoy = new byte[overZip.Length + decoy.Length];
            Buffer.BlockCopy(overZip, 0, overPlusDecoy, 0, overZip.Length);
            Buffer.BlockCopy(decoy, 0, overPlusDecoy, overZip.Length, decoy.Length);
            File.WriteAllBytes(overDecoyPath, overPlusDecoy);
            using (var fs = new FileStream(overDecoyPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                Assert.False(ModVfs.TryPreflightZipEntryCount(fs, maxEntries: 5, out _));
            }

            // 3. Valid small ZIP with trailing bytes / invalid decoy EOCD passes preflight.
            byte[] smallZip = BuildZipBytes(tmp, "small.zip", 2);
            string smallTrailingPath = Path.Combine(tmp, "small_trailing.zip");
            byte[] smallPlusTrailing = new byte[smallZip.Length + decoy.Length + 3];
            Buffer.BlockCopy(smallZip, 0, smallPlusTrailing, 0, smallZip.Length);
            Buffer.BlockCopy(decoy, 0, smallPlusTrailing, smallZip.Length, decoy.Length);
            File.WriteAllBytes(smallTrailingPath, smallPlusTrailing);
            using (var fs = new FileStream(smallTrailingPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                Assert.True(ModVfs.TryPreflightZipEntryCount(fs, maxEntries: 5, out string okErr));
                Assert.Equal("", okErr);
            }

            // 4. Non-ZIP / missing EOCD (>= 22 bytes) fails closed.
            string nonZipPath = Path.Combine(tmp, "not_a_zip.bin");
            File.WriteAllBytes(nonZipPath, new byte[64]);
            using (var fs = new FileStream(nonZipPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                Assert.False(ModVfs.TryPreflightZipEntryCount(fs, maxEntries: 5, out string missingErr));
                Assert.False(string.IsNullOrEmpty(missingErr));
            }
        }
        finally
        {
            Directory.Delete(tmp, recursive: true);
        }
    }

    private static byte[] BuildStoredHuffmanPayload(int outputLength)
    {
        var bits = new List<int>(64 + 256 * 6 + outputLength * 8);
        void WriteBitsMsb(uint value, int count)
        {
            for (int i = count - 1; i >= 0; i--)
                bits.Add((int)((value >> i) & 1));
        }

        // origBits = 16 (encoded as 15), origSize = outputLength
        WriteBitsMsb(15u, 6);
        WriteBitsMsb((uint)outputLength, 16);
        // pressBits = 16 (encoded as 15), pressSize = 0
        WriteBitsMsb(15u, 6);
        WriteBitsMsb(0u, 16);

        // 256 weights all equal to 1: bitNum = 2 (encoded as 0), minus = 0, delta = 1 for i==0 else 0
        for (int i = 0; i < 256; i++)
        {
            WriteBitsMsb(0u, 3);
            WriteBitsMsb(0u, 1);
            WriteBitsMsb(i == 0 ? 1u : 0u, 2);
        }

        // Pad header to byte boundary as HuffmanDecode sets bodyByteOffset = (bitPos + 7) >> 3.
        while ((bits.Count & 7) != 0)
            bits.Add(0);

        for (int i = 0; i < outputLength * 8; i++)
            bits.Add(0);

        byte[] result = new byte[(bits.Count + 7) / 8];
        for (int i = 0; i < bits.Count; i++)
        {
            if (bits[i] != 0)
                result[i >> 3] |= (byte)(1 << (7 - (i & 7)));
        }
        return result;
    }

    private static byte[] BuildMinimalUnencryptedV8Archive(
        string fileName,
        ulong dataSize,
        ulong pressDataSize,
        ulong huffPressDataSize,
        byte[] dataPayload,
        byte huffmanKb,
        ulong dataAddressOverride = 0)
    {
        byte[] upper = Encoding.ASCII.GetBytes(fileName.ToUpperInvariant());
        byte[] orig = Encoding.UTF8.GetBytes(fileName);
        int alignedLen = ((Math.Max(upper.Length, orig.Length) + 1 + 3) / 4) * 4;
        ushort pack = (ushort)(alignedLen / 4);
        ushort parity = 0;
        foreach (byte b in upper) parity = unchecked((ushort)(parity + b));

        using var nameMs = new MemoryStream();
        nameMs.Write(new byte[4], 0, 4);
        ulong nameAddr = (ulong)nameMs.Position;
        Span<byte> hdr4 = stackalloc byte[4];
        BinaryPrimitives.WriteUInt16LittleEndian(hdr4.Slice(0, 2), pack);
        BinaryPrimitives.WriteUInt16LittleEndian(hdr4.Slice(2, 2), parity);
        nameMs.Write(hdr4);
        byte[] upperBlock = new byte[alignedLen];
        Buffer.BlockCopy(upper, 0, upperBlock, 0, upper.Length);
        nameMs.Write(upperBlock, 0, alignedLen);
        byte[] origBlock = new byte[alignedLen];
        Buffer.BlockCopy(orig, 0, origBlock, 0, orig.Length);
        nameMs.Write(origBlock, 0, alignedLen);

        ulong fileTableRel = (ulong)nameMs.Position;
        using var headMs = new MemoryStream();
        headMs.Write(nameMs.ToArray());
        Span<byte> fh = stackalloc byte[72];
        fh.Clear();
        headMs.Write(fh); // root dir FILEHEAD
        fh.Clear();
        BinaryPrimitives.WriteUInt64LittleEndian(fh.Slice(0, 8), nameAddr);
        BinaryPrimitives.WriteUInt64LittleEndian(fh.Slice(8, 8), 0x20UL);
        BinaryPrimitives.WriteUInt64LittleEndian(fh.Slice(40, 8), dataAddressOverride);
        BinaryPrimitives.WriteUInt64LittleEndian(fh.Slice(48, 8), dataSize);
        BinaryPrimitives.WriteUInt64LittleEndian(fh.Slice(56, 8), pressDataSize);
        BinaryPrimitives.WriteUInt64LittleEndian(fh.Slice(64, 8), huffPressDataSize);
        headMs.Write(fh);

        ulong dirTableRel = (ulong)headMs.Position;
        Span<byte> dir = stackalloc byte[32];
        dir.Clear();
        BinaryPrimitives.WriteUInt64LittleEndian(dir.Slice(8, 8), ulong.MaxValue);
        BinaryPrimitives.WriteUInt64LittleEndian(dir.Slice(16, 8), 1UL);
        BinaryPrimitives.WriteUInt64LittleEndian(dir.Slice(24, 8), 72UL);
        headMs.Write(dir);

        byte[] headBytes = headMs.ToArray();
        ulong nameTabStart = 64UL + (ulong)dataPayload.Length;
        byte[] darcHead = new byte[64];
        BinaryPrimitives.WriteUInt16LittleEndian(darcHead.AsSpan(0, 2), WolfArchiveReader.MagicDx);
        BinaryPrimitives.WriteUInt16LittleEndian(darcHead.AsSpan(2, 2), 8);
        BinaryPrimitives.WriteUInt32LittleEndian(darcHead.AsSpan(4, 4), (uint)headBytes.Length);
        BinaryPrimitives.WriteUInt64LittleEndian(darcHead.AsSpan(8, 8), 64UL);
        BinaryPrimitives.WriteUInt64LittleEndian(darcHead.AsSpan(16, 8), nameTabStart);
        BinaryPrimitives.WriteUInt64LittleEndian(darcHead.AsSpan(24, 8), fileTableRel);
        BinaryPrimitives.WriteUInt64LittleEndian(darcHead.AsSpan(32, 8), dirTableRel);
        BinaryPrimitives.WriteUInt32LittleEndian(darcHead.AsSpan(40, 4), 65001u);
        BinaryPrimitives.WriteUInt32LittleEndian(darcHead.AsSpan(44, 4), WolfArchiveReader.FlagNoKey | WolfArchiveReader.FlagNoHeadPress);
        darcHead[48] = huffmanKb;

        using var outMs = new MemoryStream(64 + dataPayload.Length + headBytes.Length);
        outMs.Write(darcHead);
        outMs.Write(dataPayload);
        outMs.Write(headBytes);
        return outMs.ToArray();
    }
}
