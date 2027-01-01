using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Lwsmf.Core;
using Xunit;
using static Lwsmf.Core.Tests.AuditTestFixtures;

namespace Lwsmf.Core.Tests;

public sealed class SaveAndVmSecurityTests
{
    [Fact]
    public void CoroutineDegradation_ClearsDanglingParentIdAndChildWait_AndPassesValidate()
    {
        string tmp = CreateTempDir("coroutine_degradation");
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
                    new SavedInstance
                    {
                        Id = 1,
                        EventId = 999,
                        Kind = "ce",
                        Pc = 0,
                        WaitKind = (int)WaitStateKind.Child,
                        WaitChild = 2,
                    },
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
                    new SavedInstance
                    {
                        Id = 3,
                        ParentId = 2,
                        EventId = 998,
                        Kind = "ce",
                        Pc = 0,
                    },
                    new SavedInstance
                    {
                        Id = 4,
                        ParentId = 2,
                        EventId = 10,
                        Kind = "ce",
                        Pc = 0,
                    },
                    new SavedInstance
                    {
                        Id = 5,
                        EventId = 10,
                        Kind = "ce",
                        Pc = 99,
                    },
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
    public void SaveSlotStore_ReadCache_EvictsOnlyTheLeastRecentlyUsedSlotOnOverflow()
    {
        string tmp = CreateTempDir("save_cache_lru");
        try
        {
            var store = new SaveSlotStore(
                new TestVmSession(),
                new TestGameView(),
                Path.Combine(tmp, "save_01.json"));
            var paths = new List<string>();
            for (int i = 0; i < 40; i++)
            {
                string path = Path.Combine(tmp, $"slot_{i:00}.json");
                SaveCodec.Write(path, new SaveState
                {
                    MapId = 1005,
                    MapFile = "SampleMapA.mps",
                    PlayFrames = i,
                });
                paths.Add(path);
            }

            SaveSlotStore.CachedSaveEntry first = store.ReadCachedSave(paths[0]);
            Assert.True(first.Exists);

            SaveSlotStore.CachedSaveEntry newest = first;
            for (int i = 1; i < paths.Count; i++)
            {
                newest = store.ReadCachedSave(paths[i]);
            }

            // The most recently used slot stays cached; only the coldest slot is dropped.
            Assert.Same(newest, store.ReadCachedSave(paths[paths.Count - 1]));

            SaveSlotStore.CachedSaveEntry firstAgain = store.ReadCachedSave(paths[0]);
            Assert.NotSame(first, firstAgain);
            Assert.NotNull(firstAgain.State);
            Assert.Equal(0L, firstAgain.State!.PlayFrames);
        }
        finally
        {
            Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public void LoadGameFrom_ReusesTheDecodedSlot_AndRefreshesAfterTheSlotChanged()
    {
        string tmp = CreateTempDir("load_cached_slot");
        try
        {
            string programsPath = Path.Combine(tmp, "programs.json");
            File.WriteAllText(programsPath, """
            {
              "common_events": [],
              "maps": [
                { "id": 1005, "file": "SampleMapA.mps", "width": 10, "height": 10, "events": [] }
              ]
            }
            """);

            string saveDir = Path.Combine(tmp, "saves");
            Directory.CreateDirectory(saveDir);
            string slotPath = Path.Combine(saveDir, "save_01.json");
            SaveCodec.Write(slotPath, new SaveState
            {
                MapId = 1005,
                MapFile = "SampleMapA.mps",
                PlayFrames = 11,
            });

            var vm = new TestVmSession();
            var view = new TestGameView();
            var session = new GameSession(vm, view, programsPath, slotPath);

            Assert.True(session.LoadGameFrom(slotPath));
            Assert.Equal(11, session.Frames);

            // The decoded slot is reused, so a second load must stay consistent.
            Assert.True(session.LoadGameFrom(slotPath));
            Assert.Equal(11, session.Frames);

            // A rewritten slot changes length and write time, so the cached decode must be dropped.
            SaveCodec.Write(slotPath, new SaveState
            {
                MapId = 1005,
                MapFile = "SampleMapA.mps",
                PlayFrames = 4242,
            });
            Assert.True(session.LoadGameFrom(slotPath));
            Assert.Equal(4242, session.Frames);
        }
        finally
        {
            Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public void SaveSlotStore_TransientIoError_DoesNotPoisonSaveReadCache()
    {
        string tmp = CreateTempDir("save_cache_io");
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
    public void RetailSaveTransfer_ImportSystemSaveFile_TransientLockAndCorruptPreserveSystemJson()
    {
        string tmp = CreateTempDir("system_import_preserve");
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

            using (var locked = new FileStream(systemPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Assert.False(transfer.ImportSystemSaveFile(commonPath, "System.json", out string lockErr));
                Assert.False(string.IsNullOrEmpty(lockErr));
            }
            SaveState? afterLock = SaveCodec.Read(systemPath);
            Assert.NotNull(afterLock);
            Assert.Equal(777, afterLock!.Vars[50]);

            string corruptText = "{corrupt_system_json";
            File.WriteAllText(systemPath, corruptText);
            Assert.False(transfer.ImportSystemSaveFile(commonPath, "System.json", out string corruptErr));
            Assert.False(string.IsNullOrEmpty(corruptErr));
            Assert.Equal(corruptText, File.ReadAllText(systemPath));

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
    public void GameDatabase_IsTextDestination_CoversCself5To9AndSysStr()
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
    public void ProgramLoader_CapsExcessivePageAndPageCount()
    {
        string tmp = CreateTempDir("program_page_caps");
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
    public void Opcode122_CapsSingleStringLength()
    {
        var vm = new EventVm();
        string chunk = new string('A', 4096);
        vm.Vars.SetStr(0, chunk);
        vm.Vars.SetStr(1, new string('B', 2048));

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
    public void SaveBatchTransaction_RedactsLogsAndPropagatesRollbackFailure()
    {
        string tmp = CreateTempDir("tx_rollback");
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
    public void LegacySaveImporter_RejectsVariableDatabaseExceedingMaxTotalDbCells()
    {
        byte[] baseEncrypted = LegacySaveExporter.ExportSaveState(new SaveState());
        byte[] basePlain = LegacySaveImporter.Decrypt(baseEncrypted);

        Assert.Equal((byte)0x6F, basePlain[^7]);
        Assert.Equal((byte)0x19, basePlain[^1]);

        int prefixLen = basePlain.Length - 7;
        const int typeCount = 6;
        const int fieldsPerType = 100;
        const int rowsPerType = 1000;

        using var ms = new MemoryStream(prefixLen + 4_000_000);
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        bw.Write(basePlain, 0, prefixLen);
        bw.Write((byte)0x6F);
        bw.Write((uint)typeCount);

        byte[] zeroCellRow = new byte[fieldsPerType * 4];
        for (int t = 0; t < typeCount; t++)
        {
            bw.Write(fieldsPerType);
            for (int f = 0; f < fieldsPerType; f++)
                bw.Write(0u);
            bw.Write((uint)rowsPerType);
            for (int row = 0; row < rowsPerType; row++)
                bw.Write(zeroCellRow);
        }
        bw.Write((byte)0);
        bw.Write((byte)0x19);
        bw.Flush();

        byte[] craftedPlain = ms.ToArray();
        byte checksum = 0;
        for (int i = 0x14; i < craftedPlain.Length; i++)
            checksum = unchecked((byte)(checksum + craftedPlain[i]));
        craftedPlain[2] = checksum;

        byte[] craftedEncrypted = LegacySaveImporter.Decrypt(craftedPlain);
        Assert.Throws<InvalidDataException>(() => LegacySaveImporter.ImportBytes(craftedEncrypted, 0, rejectBadChecksum: true));
    }

    [Fact]
    public void Hbox21SlotBundleProbeAndGlobalImport_Enforce32MiBBudget()
    {
        string slotPadding = new string('A', 860_000);
        string slotPayload = LzStringCodec.CompressToBase64("{\"variables\":{\"@\":\"Game_Variables\",\"_data\":[null,1]},\"pad\":\"" + slotPadding + "\"}");
        string commonPayload = LzStringCodec.CompressToBase64("{\"gameVariables\":{\"_data\":[null,1]},\"pad\":\"" + slotPadding + "\"}");

        var sb = new StringBuilder("{");
        for (int s = 1; s <= 20; s++)
        {
            if (s > 1) sb.Append(',');
            sb.Append($"\"RPG File{s}\":\"{slotPayload}\"");
        }
        sb.Append($",\"RPG Common\":\"{commonPayload}\"");
        sb.Append('}');

        byte[] bundleUtf8 = Encoding.UTF8.GetBytes(sb.ToString());
        var (adapter, probe) = SaveFormatRegistry.Probe(bundleUtf8);
        Assert.Null(adapter);
        Assert.Equal(SaveMatch.None, probe.Match);

        string tmp = CreateTempDir("hbox_global_budget");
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
            var vm = new TestVmSession();
            var view = new TestGameView();
            var store = new SaveSlotStore(vm, view, Path.Combine(saveDir, "save_01.json"));
            var transfer = new RetailSaveTransfer(vm, programsPath, store);

            string globalPad = new string('G', 3_200_000);
            string globalPayload = LzStringCodec.CompressToBase64("[null,{\"playtime\":10,\"pad\":\"" + globalPad + "\"}]");
            string bigSlotPad = new string('B', 3_400_000);
            string bigSlotPayload = LzStringCodec.CompressToBase64("{\"variables\":{\"@\":\"Game_Variables\",\"_data\":[null,1]},\"pad\":\"" + bigSlotPad + "\"}");

            var gb = new StringBuilder("{");
            gb.Append($"\"RPG Global\":\"{globalPayload}\"");
            for (int s = 1; s <= 4; s++)
                gb.Append($",\"RPG File{s}\":\"{bigSlotPayload}\"");
            gb.Append('}');

            string bundlePath = Path.Combine(tmp, "global_budget_bundle.json");
            File.WriteAllText(bundlePath, gb.ToString());
            Assert.False(transfer.ImportHboxBundleToSaveDir(bundlePath, out _, out string err));
            Assert.Contains("budget", err, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public void SaveProbeAndValidateRetailSave_HandleLockedAndMissingFilesCleanly()
    {
        string tempDir = CreateTempDir("locked_save_probe");
        try
        {
            string lockedPath = Path.Combine(tempDir, "locked.sav");
            File.WriteAllBytes(lockedPath, new byte[] { 1, 2, 3, 4 });
            using var lockStream = new FileStream(lockedPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

            string json = GameSession.ProbeSaveFile(lockedPath);
            Assert.Contains("\"ok\":false", json, StringComparison.Ordinal);

            Assert.False(GameSession.ValidateRetailSave(lockedPath, out string err));
            Assert.False(string.IsNullOrWhiteSpace(err));
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public void TextExpander_NestedLongStringExpansion_CappedAtMaxExpandedChars()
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

    [Fact]
    public void LegacySaveExporter_NumericColumnAtOrAbove2000_ThrowsInvalidDataException()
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

    [Fact]
    public void GameSession_CorruptMainWithNewerMtime_UsesBackupTimestampForBgAndRecovery()
    {
        string tmp = CreateTempDir("backup_timestamp");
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

            var bgOldState = new SaveState { MapId = 1005, MapFile = "SampleMapA.mps", SavedAt = "2026-12-01T10:00:00Z", Vars = new List<int> { 0, 100 } };
            var slot2State = new SaveState { MapId = 1005, MapFile = "SampleMapA.mps", SavedAt = "2026-12-01T11:00:00Z", Vars = new List<int> { 0, 200 } };
            SaveCodec.Write(bgPath + ".bak", bgOldState);
            File.WriteAllText(bgPath, "{corrupt json");
            SaveCodec.Write(slot2Path, slot2State);

            File.SetLastWriteTimeUtc(bgPath + ".bak", new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc));
            File.SetLastWriteTimeUtc(bgPath, new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc));
            File.SetLastWriteTimeUtc(slot2Path, new DateTime(2026, 12, 1, 11, 0, 0, DateTimeKind.Utc));

            Assert.False(session.HasNewerBgResume());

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
                fs.Write(new byte[32 * 1024 + 1]);
            }
            Assert.Throws<BoundedFileTooLargeException>(() => BoundedFileReader.ReadBytes(overFile, 32 * 1024));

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
                Assert.Throws<IOException>(() => RegularFileIo.OpenRead(linkPath, verifiedRoot: tmp));
                SaveReadResult linkRead = SaveCodec.ReadWithSource(linkPath);
                Assert.False(linkRead.Ok);
                Assert.Equal(SaveReadStatus.IoError, linkRead.Status);

                SaveProbeOutputDto linkProbe = SaveFormatRegistry.ProbeFile(linkPath);
                Assert.False(linkProbe.Ok);
            }
            string outsideSibling = Path.Combine(Path.GetDirectoryName(tmp)!, Path.GetFileName(tmp) + "_escape.json");
            Assert.Throws<IOException>(() => RegularFileIo.OpenRead(outsideSibling, verifiedRoot: tmp));
            using (FileStream okStream = RegularFileIo.OpenRead(targetFile, verifiedRoot: tmp))
            {
                Assert.True(okStream.CanRead);
            }
        }
        finally
        {
            Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public void RegularFileIo_PosixUnrestrictedRoot_ReadsTraversablePathsAndRejectsLinks()
    {
        if (OperatingSystem.IsWindows())
            return;

        string tmp = CreateTempDir("posix_open_read");
        string restrictedDir = Path.Combine(tmp, "仅穿透");
        Directory.CreateDirectory(restrictedDir);
        byte[] payload = Encoding.UTF8.GetBytes("posix database payload");
        string restrictedTarget = Path.Combine(restrictedDir, "目标.json");
        File.WriteAllBytes(restrictedTarget, payload);

        try
        {
            File.SetUnixFileMode(restrictedDir, UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
            using (FileStream stream = RegularFileIo.OpenRead(restrictedTarget))
            using (var ms = new MemoryStream())
            {
                stream.CopyTo(ms);
                Assert.Equal(payload, ms.ToArray());
            }

            string realDir = Path.Combine(tmp, "real");
            Directory.CreateDirectory(realDir);
            string linkedDir = Path.Combine(tmp, "prefix-symlink");
            Directory.CreateSymbolicLink(linkedDir, realDir);
            string linkedParentTarget = Path.Combine(linkedDir, "中文目标.json");
            File.WriteAllBytes(linkedParentTarget, payload);

            using (FileStream stream = RegularFileIo.OpenRead(linkedParentTarget))
            using (var ms = new MemoryStream())
            {
                stream.CopyTo(ms);
                Assert.Equal(payload, ms.ToArray());
            }

            Assert.ThrowsAny<IOException>(() => RegularFileIo.OpenRead(linkedParentTarget, verifiedRoot: tmp));

            string leafLink = Path.Combine(tmp, "leaf-symlink.json");
            File.CreateSymbolicLink(leafLink, restrictedTarget);
            Assert.Throws<IOException>(() => RegularFileIo.OpenRead(leafLink));
        }
        finally
        {
            File.SetUnixFileMode(restrictedDir,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            Directory.Delete(tmp, recursive: true);
        }
    }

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
            [3] = 99,
            [7] = 1,
            [1200] = 555,
            [1425] = 42,
            [1463] = 88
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

        byte[] pattern =
        [
            0x0A, 0x00, 0x00, 0x00,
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

        var badOverlays = new SavedDbOverlays
        {
            RowCounts = { new SavedDbRowCount { Container = (int)DbContainer.CData, Type = 0, Count = 500_000 } },
        };
        db.RestoreOverlays(badOverlays);
        Assert.Equal(2, db.RowCount(DbContainer.CData, 0));
        Assert.Null(GameDatabase.OverlayIndex.Build(badOverlays) is { } idx && idx.RowCounts.ContainsKey((DbContainer.CData, 0)) ? idx : null);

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

    [Fact]
    public void ProgramLoader_LoadArtifact_ReturnsControlledFailureOnCorruptOrMissingSchema()
    {
        string tmp = CreateTempDir("program_load_failure");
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

    [Fact]
    public void SaveBatchTransaction_CleanupStaleArtifacts_RemovesStageAndTxBakOnly()
    {
        string tmp = CreateTempDir("stale_stage");
        try
        {
            string target = Path.Combine(tmp, "save_01.json");
            File.WriteAllText(target, "{}");
            const int deadPid = 999_999;
            long oldUnixMs = DateTimeOffset.UtcNow.AddMinutes(-10).ToUnixTimeMilliseconds();
            string stage = $"{target}.stage.{deadPid}.{oldUnixMs}.deadbeef";
            string txbak = $"{target}.txbak.{deadPid}.{oldUnixMs}.deadbeef";
            string unparseable = target + ".stage.deadbeef";
            string unrelated = Path.Combine(tmp, "keep.tmp");
            File.WriteAllText(stage, "stage");
            File.WriteAllText(txbak, "bak");
            File.WriteAllText(unparseable, "keep");
            File.WriteAllText(unrelated, "keep");
            DateTime oldTime = DateTime.UtcNow.AddMinutes(-10);
            File.SetLastWriteTimeUtc(stage, oldTime);
            File.SetLastWriteTimeUtc(txbak, oldTime);
            File.SetLastWriteTimeUtc(unparseable, oldTime);

            int removed = SaveBatchTransaction.CleanupStaleArtifacts(tmp);
            Assert.Equal(2, removed);
            Assert.False(File.Exists(stage));
            Assert.False(File.Exists(txbak));
            Assert.True(File.Exists(unparseable));
            Assert.True(File.Exists(target));
            Assert.True(File.Exists(unrelated));

            File.WriteAllText(stage, "stage");
            File.SetLastWriteTimeUtc(stage, oldTime);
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

    private sealed class DevicePollKeyHost : NullHost
    {
        public uint Held { get; set; }
        public uint MouseButtons { get; set; }
        public int MouseX { get; set; }
        public int MouseY { get; set; }
        public int WheelNotch { get; set; }
        public bool WheelConsumed;

        public override int KeyCodeAuto(uint mask, uint autoKeys) =>
            KeyCodes.EvaluatePoll(mask, Held, autoKeys, MouseButtons, MouseX, MouseY, WheelNotch, out WheelConsumed);
    }

    [Fact]
    public void KeyCodes_EvaluatePoll_SupportsMouseButtonsCoordinatesWheelAndDeviceIsolation()
    {
        // Mouse click polls (device 3, low nibble 0, button bits 0x10/0x20/0x40).
        Assert.Equal(KeyCodes.CodeMouseLeft, KeyCodes.EvaluatePoll(0x310, KeyCodes.Ok, 0xFF, KeyCodes.MouseLeft, 512, 250, 0, out bool wc1));
        Assert.False(wc1);
        Assert.Equal(KeyCodes.CodeNone, KeyCodes.EvaluatePoll(0x310, KeyCodes.Ok, 0xFF, KeyCodes.MouseRight | KeyCodes.MouseMiddle, 512, 250, 0, out _));
        Assert.Equal(KeyCodes.CodeMouseRight, KeyCodes.EvaluatePoll(0x320, 0, 0, KeyCodes.MouseRight, 512, 250, 0, out _));
        Assert.Equal(KeyCodes.CodeMouseMiddle, KeyCodes.EvaluatePoll(0x340, 0, 0, KeyCodes.MouseMiddle, 512, 250, 0, out _));
        Assert.Equal(KeyCodes.CodeMouseLeft, KeyCodes.EvaluatePoll(0x370, 0, 0, KeyCodes.MouseLeft | KeyCodes.MouseRight | KeyCodes.MouseMiddle, 0, 0, 0, out _));
        Assert.Equal(KeyCodes.CodeMouseRight, KeyCodes.EvaluatePoll(0x370, 0, 0, KeyCodes.MouseRight | KeyCodes.MouseMiddle, 0, 0, 0, out _));
        Assert.Equal(KeyCodes.CodeNone, KeyCodes.EvaluatePoll(0x300, KeyCodes.Ok, 0xFF, KeyCodes.MouseLeft, 512, 250, 1, out _));

        // Mouse coordinate & wheel polls (0x301=X, 0x302=Y, 0x303=wheel).
        Assert.Equal(512, KeyCodes.EvaluatePoll(0x301, KeyCodes.Ok, 0, 0, 512, 250, 0, out _));
        Assert.Equal(250, KeyCodes.EvaluatePoll(0x302, KeyCodes.Ok, 0, 0, 512, 250, 0, out _));
        Assert.Equal(0, KeyCodes.EvaluatePoll(0x301, 0, 0, 0, -1, -1, 0, out _));
        Assert.Equal(0, KeyCodes.EvaluatePoll(0x302, 0, 0, 0, -1, -1, 0, out _));
        Assert.Equal(1, KeyCodes.EvaluatePoll(0x303, KeyCodes.Ok, 0, 0, 0, 0, 1, out bool wcUp));
        Assert.True(wcUp);
        Assert.Equal(-1, KeyCodes.EvaluatePoll(0x303, KeyCodes.Ok, 0, 0, 0, 0, -1, out bool wcDown));
        Assert.True(wcDown);
        Assert.Equal(0, KeyCodes.EvaluatePoll(0x303, KeyCodes.Ok | KeyCodes.Down | KeyCodes.Left, 0xFF, KeyCodes.MouseLeft, 0, 0, 0, out bool wcZero));
        Assert.False(wcZero);

        // Keyboard (0x100) and Pad (0x200) device polls must not leak basic key codes.
        Assert.Equal(KeyCodes.CodeNone, KeyCodes.EvaluatePoll(0x101, KeyCodes.Ok | KeyCodes.Up, 0xFF, KeyCodes.MouseLeft, 512, 250, 1, out _));
        Assert.Equal(KeyCodes.CodeNone, KeyCodes.EvaluatePoll(0x200, KeyCodes.Ok | KeyCodes.Up, 0xFF, KeyCodes.MouseLeft, 512, 250, 1, out _));

        // Basic input (device 0) still honors held keys and autoKeys unchanged.
        Assert.Equal(KeyCodes.CodeOk, KeyCodes.EvaluatePoll(0x010, KeyCodes.Ok, 0, 0, 0, 0, 0, out _));
        Assert.Equal(KeyCodes.CodeCancel, KeyCodes.EvaluatePoll(0x031, 0, 0x02, 0, 0, 0, 0, out _));
    }

    [Fact]
    public void EventVm_Opcode123_MouseClickBlockingReleaseDedupAndDeviceDeny()
    {
        var host = new DevicePollKeyHost
        {
            MouseButtons = KeyCodes.MouseLeft,
            MouseX = 10,
            MouseY = 11,
            WheelNotch = 1,
        };
        var vm = new EventVm { Host = host, BlockOnKeyWait = true };

        // Program 1: non-blocking mouse polls while BasicAllDeny blocks Ok/Cancel/Down/Left,
        // then DeviceDeny blocks all device polls, then DeviceDeny is lifted.
        vm.RegisterProgram(Program.FromSlots(401, "MouseDeviceAndDeny", new List<Slot>
        {
            Slot.Command(126, [0x2FF]),                 // BasicAllDeny all basic keys
            Slot.Command(123, [2_000_010, 784]),        // 0x310 mouse left -> 20
            Slot.Command(123, [2_000_011, 769]),        // 0x301 mouse X=10 (must not be zeroed by BasicAllDeny Ok)
            Slot.Command(123, [2_000_012, 770]),        // 0x302 mouse Y=11 (must not be zeroed by BasicAllDeny Cancel)
            Slot.Command(123, [2_000_013, 771]),        // 0x303 wheel=+1 (must not be zeroed by BasicAllDeny Down|Left)
            Slot.Command(126, [0x10000101]),            // DeviceDeny = true
            Slot.Command(123, [2_000_014, 784]),        // blocked -> 0
            Slot.Command(123, [2_000_015, 769]),        // blocked -> 0
            Slot.Command(123, [2_000_016, 771]),        // blocked -> 0
            Slot.Command(126, [0x10000001]),            // DeviceDeny = false
            Slot.Command(123, [2_000_017, 784]),        // restored -> 20
            Slot.Command(172)
        }));
        vm.CreateInstance(401);
        vm.StepFrame();

        Assert.Equal(KeyCodes.CodeMouseLeft, vm.Vars.Get(10));
        Assert.Equal(10, vm.Vars.Get(11));
        Assert.Equal(11, vm.Vars.Get(12));
        Assert.Equal(1, vm.Vars.Get(13));
        Assert.Equal(0, vm.Vars.Get(14));
        Assert.Equal(0, vm.Vars.Get(15));
        Assert.Equal(0, vm.Vars.Get(16));
        Assert.Equal(KeyCodes.CodeMouseLeft, vm.Vars.Get(17));

        // Program 2: blocking mouse left wait (912 = 0x390 = 0x300 | 0x80 | 0x10)
        // requires release before a fresh press wakes the coroutine.
        vm.RegisterProgram(Program.FromSlots(402, "MouseBlockingWait", new List<Slot>
        {
            Slot.Command(123, [2_000_020, 912]),
            Slot.Command(121, [2_000_021, 1, 0, 0]),
            Slot.Command(172)
        }));
        var inst = vm.CreateInstance(402)!;

        vm.StepFrame();
        Assert.Equal(WaitStateKind.KeyInput, inst.Wait.Kind);
        Assert.True(inst.Wait.KeyRequireRelease);
        Assert.Equal(0, vm.Vars.Get(21));

        // Still held: stays blocked.
        vm.StepFrame();
        Assert.Equal(WaitStateKind.KeyInput, inst.Wait.Kind);
        Assert.True(inst.Wait.KeyRequireRelease);

        // Released: clears requireRelease, still waiting for fresh press.
        host.MouseButtons = 0;
        vm.StepFrame();
        Assert.Equal(WaitStateKind.KeyInput, inst.Wait.Kind);
        Assert.False(inst.Wait.KeyRequireRelease);

        // DeviceDeny blocks even a fresh press until cleared.
        vm.ApplyInputPermission(0x10000101u);
        host.MouseButtons = KeyCodes.MouseLeft;
        vm.StepFrame();
        Assert.Equal(WaitStateKind.KeyInput, inst.Wait.Kind);
        Assert.Equal(0, vm.Vars.Get(21));

        // Clear DeviceDeny: fresh mouse left press wakes wait and stores 20.
        vm.ApplyInputPermission(0x10000001u);
        vm.StepFrame();
        Assert.Equal(KeyCodes.CodeMouseLeft, vm.Vars.Get(20));
        Assert.Equal(1, vm.Vars.Get(21));
    }

    private sealed class RecordingCommonEventHost : NullHost
    {
        public List<(int Target, string[] Strings)> Calls { get; } = new();

        public override void CommonEventCall(int target, int[] args, string[] strings)
        {
            Calls.Add((target, (string[])strings.Clone()));
        }
    }

    [Fact]
    public void SpeakerNameplateCall_ExpandsCallerEscapesForHostWithoutMutatingCalleeArgs()
    {
        var host = new RecordingCommonEventHost();
        var vm = new EventVm { Host = host };
        vm.Vars.SetStr(46, "妹");
        vm.Vars.SetStr(53, "?");

        // Callee 264 records the raw string bound to cself[5] (slot SelfBase + 5) into s[90] (mode 1 = string var source).
        vm.RegisterProgram(Program.FromSlots(WolfIds.SpeakerNameplate, "MessageWindowInterface", new List<Slot>
        {
            Slot.Command(122, [3_000_090, 1, 1_600_005]),
            Slot.Command(172)
        }));
        vm.RegisterProgram(Program.FromSlots(265, "OtherEvent", new List<Slot>
        {
            Slot.Command(172)
        }));

        // status: strCount=2 (<<4 = 32), literal bits 12 and 13 set (0x3000) -> 0x3020 = 12320.
        const int literalTwoStringsStatus = (2 << 4) | (1 << 12) | (1 << 13);
        vm.RegisterProgram(Program.FromSlots(410, "Caller", new List<Slot>
        {
            Slot.Command(210, [500_000 + WolfIds.SpeakerNameplate, literalTwoStringsStatus, 0, 0], ["", "\\s[46]\\s[53]", "\\cself[5]"]),
            Slot.Command(300, [0, literalTwoStringsStatus, 0, 0], ["MessageWindowInterface", "\\s[46]", ""]),
            Slot.Command(210, [500_265, literalTwoStringsStatus, 0, 0], ["", "\\s[46]", ""]),
            Slot.Command(172)
        }));

        var caller = vm.CreateInstance(410)!;
        caller.Self.SetStr(caller.Program.SelfBase + 5, "WinA");
        for (int i = 0; i < 6; i++)
            vm.StepFrame();

        Assert.Equal(3, host.Calls.Count);
        Assert.Equal(WolfIds.SpeakerNameplate, host.Calls[0].Target);
        Assert.Equal(new[] { "妹?", "WinA" }, host.Calls[0].Strings);
        Assert.Equal(WolfIds.SpeakerNameplate, host.Calls[1].Target);
        Assert.Equal(new[] { "妹", "" }, host.Calls[1].Strings);
        Assert.Equal(265, host.Calls[2].Target);
        Assert.Equal(new[] { "\\s[46]", "" }, host.Calls[2].Strings);

        // Callee's own bound argument remains raw unexpanded text.
        Assert.Equal("\\s[46]", vm.Vars.GetStr(90));
    }

    [Fact]
    public void SaveCodec_RejectsMissingOrInvalidSchema_InvalidUtf8_AndLoneSurrogates()
    {
        string[] rejectedJsonInputs =
        [
            "{}",
            "{\"schema_version\":3}",
            "{\"schema_version\":3,\"map_id\":1005,\"map_file\":\"SampleMapA.mps\"}",
            "{\"map_id\":1005,\"map_file\":\"SampleMapA.mps\"}",
            "{\"schema\":123,\"schema_version\":3}",
            "{\"schema\":true,\"schema_version\":3}",
            "{\"schema\":null,\"schema_version\":3}",
            "{\"schema\":{},\"schema_version\":3}",
            "{\"schema\":[],\"schema_version\":3}",
            "{\"schema\":\"lwsmf.other\",\"schema_version\":3}",
            "[]",
            "null",
            "123",
            "\"lwsmf.save\"",
            "{\"schema\":\"lwsmf.save\",\"schema_version\":3,\"map_file\":\"bad\\uD800.mps\"}",
            "{\"schema\":\"lwsmf.save\",\"schema_version\":3,\"map_file\":\"bad\\uDC00.mps\"}",
            "{\"schema\":\"lwsmf.save\",\"schema_version\":3,\"map_file\":\"bad" + '\uD800' + ".mps\"}",
            "{\"schema\":\"lwsmf.save\",\"schema_version\":3,\"map_file\":\"bad" + '\uDC00' + ".mps\"}",
        ];

        foreach (string badJson in rejectedJsonInputs)
        {
            Assert.Null(SaveCodec.FromJson(badJson));
            Assert.False(GameSession.ValidateSaveJson(badJson, out string err));
            Assert.False(string.IsNullOrWhiteSpace(err));
        }

        string[] rejectedUtf8JsonStrings =
        [
            "{}",
            "{\"schema_version\":3}",
            "{\"schema_version\":3,\"map_id\":1005,\"map_file\":\"SampleMapA.mps\"}",
            "{\"schema\":123,\"schema_version\":3}",
            "{\"schema\":true,\"schema_version\":3}",
            "{\"schema\":null,\"schema_version\":3}",
            "{\"schema\":{},\"schema_version\":3}",
            "{\"schema\":[],\"schema_version\":3}",
            "{\"schema\":\"lwsmf.save\",\"schema_version\":3,\"map_file\":\"bad\\uD800.mps\"}",
            "{\"schema\":\"lwsmf.save\",\"schema_version\":3,\"map_file\":\"bad\\uDC00.mps\"}",
        ];

        foreach (string badText in rejectedUtf8JsonStrings)
        {
            Assert.Null(SaveCodec.FromBytes(Encoding.UTF8.GetBytes(badText)));
        }

        byte[] truncatedUtf8 =
        [
            .. Encoding.UTF8.GetBytes("{\"schema\":\"lwsmf.save\",\"schema_version\":3,\"map_file\":\""),
            0xE4, 0xB8,
            .. Encoding.UTF8.GetBytes("\"}")
        ];
        byte[] overlongUtf8 =
        [
            .. Encoding.UTF8.GetBytes("{\"schema\":\"lwsmf.save\",\"schema_version\":3,\"map_file\":\""),
            0xC0, 0xAF,
            .. Encoding.UTF8.GetBytes("\"}")
        ];
        byte[][] invalidUtf8Payloads =
        [
            new byte[] { 0xFF, 0xFE },
            truncatedUtf8,
            overlongUtf8,
        ];

        string tmp = CreateTempDir("invalid_utf8_codec");
        try
        {
            int idx = 0;
            foreach (byte[] badBytes in invalidUtf8Payloads)
            {
                Assert.Null(SaveCodec.FromBytes(badBytes));
                string filePath = Path.Combine(tmp, $"bad_{idx++}.json");
                File.WriteAllBytes(filePath, badBytes);
                SaveReadResult read = SaveCodec.ReadWithSource(filePath);
                Assert.False(read.Ok);
                Assert.Equal(SaveReadStatus.CorruptOrInvalid, read.Status);
            }
        }
        finally
        {
            Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public async Task SaveCodec_WriteSerializedAndSaveBatchTransaction_DoNotDeadlockConcurrently()
    {
        string tmp = CreateTempDir("write_batch_lock_order");
        try
        {
            // Pick a filename whose .bak path hashes to a smaller lock stripe than the main path
            // so reversed lock acquisition would expose an AB-BA deadlock.
            string targetPath = Path.Combine(tmp, "slot_0.json");
            for (int i = 0; i < 256; i++)
            {
                string candidate = Path.Combine(tmp, $"slot_{i}.json");
                if (AtomicFileIo.StripeIndexForPath(candidate + ".bak") < AtomicFileIo.StripeIndexForPath(candidate))
                {
                    targetPath = candidate;
                    break;
                }
            }

            var initialState = new SaveState { MapId = 1005, MapFile = "SampleMapA.mps", PlayFrames = 60, Vars = new List<int> { 0, 1 } };
            var stateA = new SaveState { MapId = 1005, MapFile = "SampleMapA.mps", PlayFrames = 120, Vars = new List<int> { 0, 2 } };
            var stateB = new SaveState { MapId = 1005, MapFile = "SampleMapA.mps", PlayFrames = 180, Vars = new List<int> { 0, 3 } };
            byte[] payloadA = SaveCodec.ToBytes(stateA);
            byte[] payloadB = SaveCodec.ToBytes(stateB);
            SaveCodec.Write(targetPath, initialState);

            using var startGate = new ManualResetEventSlim(false);
            Exception? writerError = null;
            Exception? batchError = null;

            Task writerTask = Task.Factory.StartNew(() =>
            {
                startGate.Wait();
                try
                {
                    for (int i = 0; i < 40; i++)
                    {
                        SaveCodec.WriteSerialized(targetPath, payloadA);
                    }
                }
                catch (Exception ex)
                {
                    writerError = ex;
                }
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

            Task batchTask = Task.Factory.StartNew(() =>
            {
                startGate.Wait();
                try
                {
                    for (int i = 0; i < 40; i++)
                    {
                        var tx = new SaveBatchTransaction();
                        tx.StageSaveBytes(targetPath, payloadB);
                        tx.Commit();
                    }
                }
                catch (Exception ex)
                {
                    batchError = ex;
                }
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

            startGate.Set();
            Task both = Task.WhenAll(writerTask, batchTask);
            Task completed = await Task.WhenAny(both, Task.Delay(TimeSpan.FromSeconds(15)));
            Assert.True(completed == both, "Concurrent WriteSerialized and SaveBatchTransaction timed out (potential lock-order deadlock).");
            await both;
            Assert.Null(writerError);
            Assert.Null(batchError);
            SaveReadResult finalRead = SaveCodec.ReadWithSource(targetPath);
            Assert.True(finalRead.Ok);
        }
        finally
        {
            Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public void GameSession_HasNewerBgResume_PrunesOlderSlotsAndHandlesCorruptMainBackupFallback()
    {
        string tmp = CreateTempDir("bg_resume_pruning_34_slots");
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
            string quickPath = Path.Combine(saveDir, "quicksave.json");
            string bgPath = Path.Combine(saveDir, GameSession.BgResumeFileName);

            var vm = new TestVmSession();
            var view = new TestGameView();
            var session = new GameSession(vm, view, programsPath, slot1Path);

            DateTime olderMtime = new(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
            DateTime bgMtime = new(2026, 12, 1, 11, 0, 0, DateTimeKind.Utc);
            DateTime newerMtime = new(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);

            var quickState = new SaveState { MapId = 1005, MapFile = "SampleMapA.mps", SavedAt = "2026-12-01T10:00:00Z", Vars = new List<int> { 0, 10 } };
            SaveCodec.Write(quickPath, quickState);
            File.SetLastWriteTimeUtc(quickPath, olderMtime);

            for (int slot = 1; slot <= RetailSaveTransfer.MaxVisibleSaveSlots; slot++)
            {
                string path = Path.Combine(saveDir, $"save_{slot:00}.json");
                var state = new SaveState { MapId = 1005, MapFile = "SampleMapA.mps", SavedAt = "2026-12-01T10:00:00Z", Vars = new List<int> { 0, slot } };
                SaveCodec.Write(path, state);
                File.SetLastWriteTimeUtc(path, olderMtime);
            }

            // Slot 15 has corrupt main older than bg_resume; slot 20 has corrupt main newer than bg_resume
            // but valid .bak older than bg_resume: bg_resume must still win.
            File.WriteAllText(Path.Combine(saveDir, "save_15.json"), "{corrupt");
            File.SetLastWriteTimeUtc(Path.Combine(saveDir, "save_15.json"), new DateTime(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc));

            string slot20Path = Path.Combine(saveDir, "save_20.json");
            SaveCodec.Write(slot20Path + ".bak", new SaveState { MapId = 1005, MapFile = "SampleMapA.mps", SavedAt = "2026-12-01T10:00:00Z", Vars = new List<int> { 0, 20 } });
            File.SetLastWriteTimeUtc(slot20Path + ".bak", olderMtime);
            File.WriteAllText(slot20Path, "{corrupt main");
            File.SetLastWriteTimeUtc(slot20Path, newerMtime);

            var bgState = new SaveState { MapId = 1005, MapFile = "SampleMapA.mps", SavedAt = "2026-12-01T11:00:00Z", Vars = new List<int> { 0, 999 } };
            SaveCodec.Write(bgPath, bgState);
            File.SetLastWriteTimeUtc(bgPath, bgMtime);

            Assert.True(session.HasNewerBgResume());
            Assert.True(session.HasAnyRecoverySave());

            // Same mtime on slot 32: SavedAt tie-breaker decides.
            // Invalidate the save cache after same-length/same-mtime rewrites so NTFS tick granularity cannot return stale data.
            string slot32Path = Path.Combine(saveDir, "save_32.json");
            SaveCodec.Write(slot32Path, new SaveState { MapId = 1005, MapFile = "SampleMapA.mps", SavedAt = "2026-12-01T10:59:59Z", Vars = new List<int> { 0, 32 } });
            File.SetLastWriteTimeUtc(slot32Path, bgMtime);
            session.InvalidateSaveCache(slot32Path);
            Assert.True(session.HasNewerBgResume());

            SaveCodec.Write(slot32Path, new SaveState { MapId = 1005, MapFile = "SampleMapA.mps", SavedAt = "2026-12-01T11:00:00Z", Vars = new List<int> { 0, 32 } });
            File.SetLastWriteTimeUtc(slot32Path, bgMtime);
            session.InvalidateSaveCache(slot32Path);
            Assert.False(session.HasNewerBgResume());

            // Reset slot 32 back to older, then make slot 25 .bak newer than bg_resume with corrupt main.
            File.SetLastWriteTimeUtc(slot32Path, olderMtime);
            session.InvalidateSaveCache(slot32Path);
            string slot25Path = Path.Combine(saveDir, "save_25.json");
            SaveCodec.Write(slot25Path + ".bak", new SaveState { MapId = 1005, MapFile = "SampleMapA.mps", SavedAt = "2026-12-01T12:00:00Z", Vars = new List<int> { 0, 250 } });
            File.SetLastWriteTimeUtc(slot25Path + ".bak", newerMtime);
            File.WriteAllText(slot25Path, "{corrupt main");
            File.SetLastWriteTimeUtc(slot25Path, newerMtime.AddMinutes(5));
            session.InvalidateSaveCache(slot25Path);
            Assert.False(session.HasNewerBgResume());

            // LoadLatestRecoverySave selects slot 25 (.bak at 12:00:00Z) over bg_resume (11:00:00Z).
            Assert.True(session.LoadLatestRecoverySave());
            Assert.Equal(250, vm.Vm.Vars.Get(1));
        }
        finally
        {
            Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public void LoadGameFrom_DistinguishesNotFoundCorruptAndIoError_AndFormatsQuickSaveLabel()
    {
        string tmp = CreateTempDir("load_status_reasons");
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
            var vm = new TestVmSession();
            var view = new TestGameView();
            var session = new GameSession(vm, view, programsPath, slot1Path);

            // 1. Missing slot reports NotFound.
            string missingPath = session.SlotSavePath(5);
            Assert.False(session.LoadGameFrom(missingPath));
            Assert.Equal(SaveReadStatus.NotFound, session.LastLoadStatus);
            Assert.Equal("load: slot 05 not found", view.LastStatus);

            // 2. Corrupt slot reports CorruptOrInvalid with detail.
            string corruptPath = session.SlotSavePath(6);
            File.WriteAllText(corruptPath, "{corrupt json");
            Assert.False(session.LoadGameFrom(corruptPath));
            Assert.Equal(SaveReadStatus.CorruptOrInvalid, session.LastLoadStatus);
            Assert.StartsWith("load: slot 06 corrupt or invalid", view.LastStatus, StringComparison.Ordinal);
            Assert.False(string.IsNullOrEmpty(session.LastLoadError));

            // 3. Transient I/O lock reports IoError, is not cached, and recovers once unlocked.
            string lockedPath = session.SlotSavePath(7);
            SaveCodec.Write(lockedPath, new SaveState { MapId = 1005, MapFile = "SampleMapA.mps", PlayFrames = 77 });
            using (var hold = new FileStream(lockedPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Assert.False(session.LoadGameFrom(lockedPath));
                Assert.Equal(SaveReadStatus.IoError, session.LastLoadStatus);
                Assert.StartsWith("load: slot 07 I/O error", view.LastStatus, StringComparison.Ordinal);
            }
            Assert.True(session.LoadGameFrom(lockedPath));
            Assert.Equal(SaveReadStatus.Ok, session.LastLoadStatus);
            Assert.Equal(77, session.Frames);

            // 4. Saving quicksave.json logs "saved quicksave" instead of "saved slot 01".
            string quickPath = Path.Combine(saveDir, "quicksave.json");
            Assert.True(session.SaveGameTo(quickPath));
            Assert.StartsWith("saved quicksave (", view.LastStatus, StringComparison.Ordinal);
        }
        finally
        {
            ProgramLoader.ClearCache();
            Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public void LoadSystemData_DistinguishesNotFoundCorruptAndIoError()
    {
        string tmp = CreateTempDir("load_system_status");
        try
        {
            string sysPath = Path.Combine(tmp, "System.json");
            var vm = new TestVmSession();
            var view = new TestGameView();
            var store = new SaveSlotStore(vm, view, Path.Combine(tmp, "save_01.json"));

            store.LoadSystemData(sysPath);
            Assert.Equal("system load: no system data at System.json", view.LastStatus);

            File.WriteAllText(sysPath, "{not valid json");
            store.LoadSystemData(sysPath);
            Assert.StartsWith("system load: corrupt or invalid System.json", view.LastStatus, StringComparison.Ordinal);

            var validSys = new SaveState { Vars = new List<int> { 0, 55 } };
            SaveCodec.Write(sysPath, validSys);
            using (var hold = new FileStream(sysPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                store.LoadSystemData(sysPath);
                Assert.StartsWith("system load: I/O error reading System.json", view.LastStatus, StringComparison.Ordinal);
            }

            store.LoadSystemData(sysPath);
            Assert.Equal("system load: restored System.json", view.LastStatus);
            Assert.Equal(55, vm.Vm.Vars.Get(1));
        }
        finally
        {
            Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public void RetailSaveTransfer_GetExistingSlotsJson_UsesSlotStoreCache_AndOp221ExistsCheckWorks()
    {
        string tmp = CreateTempDir("slots_json_cache");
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
            var vm = new TestVmSession();
            var view = new TestGameView();
            var store = new SaveSlotStore(vm, view, slot1Path);
            var transfer = new RetailSaveTransfer(vm, programsPath, store);

            string slot2Path = store.SlotSavePath(2);
            SaveCodec.Write(slot2Path, new SaveState { MapId = 1005, MapFile = "SampleMapA.mps", PlayFrames = 3600 });

            string json1 = transfer.GetExistingSlotsJson();
            Assert.Contains("\"slot\":2", json1, StringComparison.Ordinal);

            // Second call returns consistent cached summaries and op221 SysBase+24 reports slot presence.
            string json2 = transfer.GetExistingSlotsJson();
            Assert.Equal(json1, json2);
            int? exists2 = store.HandleSaveLoad(
                new SaveOp { Opcode = 221, File = new SaveTarget(2), Address = Magic.SysBase + 24 },
                0,
                _ => { },
                _ => { },
                (_, _) => false);
            int? exists3 = store.HandleSaveLoad(
                new SaveOp { Opcode = 221, File = new SaveTarget(3), Address = Magic.SysBase + 24 },
                0,
                _ => { },
                _ => { },
                (_, _) => false);
            Assert.Equal(1, exists2);
            Assert.Equal(0, exists3);

            // Rewriting slot 2 invalidates by stamp and surfaces the updated summary.
            SaveCodec.Write(slot2Path, new SaveState { MapId = 1005, MapFile = "SampleMapA.mps", PlayFrames = 7200, SourceFormat = "wolf_sav" });
            string json3 = transfer.GetExistingSlotsJson();
            Assert.Contains("wolf_sav", json3, StringComparison.Ordinal);
        }
        finally
        {
            ProgramLoader.ClearCache();
            Directory.Delete(tmp, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InvalidSaveNeverReplacesThePrimaryOrRotatesItsBackup(bool staged)
    {
        string tmp = CreateTempDir("invalid_save");
        try
        {
            string path = Path.Combine(tmp, "save_01.json");
            SaveCodec.Write(path, new SaveState { PlayFrames = 101 });
            SaveCodec.Write(path, new SaveState { PlayFrames = 202 });
            byte[] primary = File.ReadAllBytes(path);
            byte[] backup = File.ReadAllBytes(path + ".bak");
            long hits = SaveCodec.VerifiedWriteRotationHits;
            SaveState[] invalidStates =
            [
                new() { PlayFrames = (long)int.MaxValue + 1 },
                new() { MapId = -1 },
                new() { MapFile = "../map.mps" },
                new() { Instances = [new() { Id = 1, ParentId = 2 }] },
                new() { PlayFrames = -5, Instances = [new() { Id = 1, Self = null! }] },
                new() { Audio = [new() { Tempo = 0 }, null!] },
                new() { Vars = null! },
                new() { CommonSelf = [new() { NumMap = new() { [SelfVars.TotalSlots] = 1 } }] },
                new() { PendingAutoEvents = [-1] },
                new() { PendingAutoEvents = [38, 38] },
            ];
            foreach (SaveState state in invalidStates)
            {
                Assert.False(SaveCodec.TryToBytes(state, out byte[] bytes, out string error));
                Assert.Empty(bytes);
                Assert.NotEmpty(error);
                for (int i = 0; i < 2; i++)
                {
                    if (staged)
                    {
                        var transaction = new SaveBatchTransaction();
                        Assert.Throws<IOException>(() => transaction.StageSave(path, state));
                        transaction.Commit();
                    }
                    else
                    {
                        Assert.Throws<IOException>(() => SaveCodec.Write(path, state));
                    }
                    Assert.Equal(hits, SaveCodec.VerifiedWriteRotationHits);
                    Assert.Equal(primary, File.ReadAllBytes(path));
                    Assert.Equal(backup, File.ReadAllBytes(path + ".bak"));
                    Assert.Equal(2, Directory.GetFiles(tmp).Length);
                }
            }
        }
        finally
        {
            Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public void LegacyTimingDefaultsAreValidatedAndSerializedWithoutChangingTheCaller()
    {
        var state = new SaveState { PlayFrames = -5, Audio = [new() { Tempo = 0 }] };
        Assert.True(SaveCodec.TryToBytes(state, out byte[] bytes, out string error), error);
        using var document = System.Text.Json.JsonDocument.Parse(bytes);
        Assert.Equal(0, document.RootElement.GetProperty("play_frames").GetInt64());
        Assert.Equal(100, document.RootElement.GetProperty("audio")[0].GetProperty("tempo").GetInt32());
        Assert.Equal(-5, state.PlayFrames);
        Assert.Equal(0, state.Audio[0].Tempo);
    }

    [Fact]
    public void PendingAutoEventsMustBeUniqueNonnegativeAndBoundedOnLoad()
    {
        var state = new SaveState { PendingAutoEvents = [0, 38] };
        Assert.Equal(state.PendingAutoEvents, SaveCodec.FromBytes(SaveCodec.ToBytes(state))!.PendingAutoEvents);
        state.PendingAutoEvents = [0, -1];
        Assert.Null(SaveCodec.FromJson(SaveCodec.ToJson(state)));
        state.PendingAutoEvents = [38, 38];
        Assert.Null(SaveCodec.FromJson(SaveCodec.ToJson(state)));
        state.PendingAutoEvents.Clear();
        for (int id = 0; id < WolfDataLoader.MaxCommonEvents; id++) state.PendingAutoEvents.Add(id);
        Assert.True(SaveCodec.Validate(state));
        state.PendingAutoEvents.Add(WolfDataLoader.MaxCommonEvents);
        Assert.Null(SaveCodec.FromJson(SaveCodec.ToJson(state)));
    }

    [Fact]
    public void SaveCodec_WriteSerialized_HitsVerifiedStampFastPath_AndRefusesCorruptBakOverwrite()
    {
        string tmp = CreateTempDir("write_stamp_fastpath");
        try
        {
            string slotPath = Path.Combine(tmp, "save_01.json");
            string bakPath = slotPath + ".bak";

            SaveCodec.Write(slotPath, new SaveState { MapId = 1005, MapFile = "SampleMapA.mps", PlayFrames = 101 });
            long hitsBefore = SaveCodec.VerifiedWriteRotationHits;
            SaveCodec.Write(slotPath, new SaveState { MapId = 1005, MapFile = "SampleMapA.mps", PlayFrames = 202 });
            Assert.True(SaveCodec.VerifiedWriteRotationHits > hitsBefore);
            Assert.Equal(101, SaveCodec.Read(bakPath)?.PlayFrames);

            // Corrupt main with exact same byte length and timestamp; hash mismatch forces fallback and protects .bak.
            byte[] prevMain = File.ReadAllBytes(slotPath);
            DateTime prevMtime = File.GetLastWriteTimeUtc(slotPath);
            byte[] corruptSameLen = new byte[prevMain.Length];
            Array.Fill(corruptSameLen, (byte)'!');
            File.WriteAllBytes(slotPath, corruptSameLen);
            File.SetLastWriteTimeUtc(slotPath, prevMtime);

            long hitsBeforeCorrupt = SaveCodec.VerifiedWriteRotationHits;
            SaveCodec.Write(slotPath, new SaveState { MapId = 1005, MapFile = "SampleMapA.mps", PlayFrames = 303 });
            Assert.Equal(hitsBeforeCorrupt, SaveCodec.VerifiedWriteRotationHits);
            Assert.Equal(101, SaveCodec.Read(bakPath)?.PlayFrames);
            Assert.Equal(303, SaveCodec.Read(slotPath)?.PlayFrames);
        }
        finally
        {
            Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public void SaveCodec_Validate_EnforcesEffects290ByteLimit()
    {
        using var okDoc = System.Text.Json.JsonDocument.Parse("{\"scale\":1.25}");
        var okState = new SaveState
        {
            MapId = 1005,
            MapFile = "SampleMapA.mps",
            Pictures =
            {
                new SavedPicture { Number = 1, Kind = 0, File = "Picture/a.png", Effects290 = okDoc.RootElement.Clone() }
            }
        };
        Assert.True(SaveCodec.Validate(okState));

        string hugeVal = new string('x', 33_000);
        using var hugeDoc = System.Text.Json.JsonDocument.Parse($"{{\"blob\":\"{hugeVal}\"}}");
        var hugeState = new SaveState
        {
            MapId = 1005,
            MapFile = "SampleMapA.mps",
            Pictures =
            {
                new SavedPicture { Number = 1, Kind = 0, File = "Picture/a.png", Effects290 = hugeDoc.RootElement.Clone() }
            }
        };
        Assert.False(SaveCodec.Validate(hugeState));
    }

    [Fact]
    public void SaveBatchTransaction_CleanupStaleArtifacts_PreservesRecentLivePidAndRollbackFailedBackups()
    {
        string tmp = CreateTempDir("tx_cleanup_guards");
        try
        {
            string target = Path.Combine(tmp, "save_01.json");
            DateTime oldTime = DateTime.UtcNow.AddMinutes(-10);
            long oldUnixMs = DateTimeOffset.UtcNow.AddMinutes(-10).ToUnixTimeMilliseconds();
            const int deadPid = 999_999;

            string recentDeadStage = $"{target}.stage.{deadPid}.{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}.recent";
            string oldLiveStage = $"{target}.stage.{Environment.ProcessId}.{oldUnixMs}.live";
            string oldRollbackFailedBak = $"{target}.txbak.{deadPid}.{oldUnixMs}.failed{SaveBatchTransaction.RollbackFailedSuffix}";
            string oldMarkerProtectedBak = $"{target}.txbak.{deadPid}.{oldUnixMs}.marked";
            string oldMarkerFile = oldMarkerProtectedBak + SaveBatchTransaction.RollbackFailedSuffix;
            string oldDeadStage = $"{target}.stage.{deadPid}.{oldUnixMs}.stale";

            File.WriteAllText(recentDeadStage, "recent");
            File.WriteAllText(oldLiveStage, "live");
            File.WriteAllText(oldRollbackFailedBak, "rf");
            File.WriteAllText(oldMarkerProtectedBak, "marked");
            File.WriteAllText(oldMarkerFile, "");
            File.WriteAllText(oldDeadStage, "stale");

            File.SetLastWriteTimeUtc(oldLiveStage, oldTime);
            File.SetLastWriteTimeUtc(oldRollbackFailedBak, oldTime);
            File.SetLastWriteTimeUtc(oldMarkerProtectedBak, oldTime);
            File.SetLastWriteTimeUtc(oldMarkerFile, oldTime);
            File.SetLastWriteTimeUtc(oldDeadStage, oldTime);

            int removed = SaveBatchTransaction.CleanupStaleArtifacts(tmp);
            Assert.Equal(1, removed);
            Assert.False(File.Exists(oldDeadStage));
            Assert.True(File.Exists(recentDeadStage));
            Assert.True(File.Exists(oldLiveStage));
            Assert.True(File.Exists(oldRollbackFailedBak));
            Assert.True(File.Exists(oldMarkerProtectedBak));
            Assert.True(File.Exists(oldMarkerFile));
        }
        finally
        {
            Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public void SaveBatchTransaction_RollbackFailure_MarksBackupAndSurvivesCleanup()
    {
        string tmp = CreateTempDir("tx_rollback_marker");
        try
        {
            string fileA = Path.Combine(tmp, "save_01.json");
            string fileB = Path.Combine(tmp, "System.json");
            SaveCodec.Write(fileA, new SaveState { MapId = 1005, LeaderX = 1 });
            SaveCodec.Write(fileB, new SaveState { MapId = 0, PlayFrames = 2 });

            var tx = new SaveBatchTransaction();
            tx.StageSave(fileA, new SaveState { MapId = 1005, LeaderX = 77 });
            tx.StageSave(fileB, new SaveState { MapId = 0, PlayFrames = 88 });

            FileStream? holdLock = null;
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
                            // Lock backup file during rollback so MoveWithRetry fails and marks it preserved.
                            string? bakA = Directory.GetFiles(tmp, "save_01.json.txbak.*").Length > 0
                                ? Directory.GetFiles(tmp, "save_01.json.txbak.*")[0]
                                : null;
                            if (bakA != null)
                            {
                                holdLock = new FileStream(bakA, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                            }
                            throw new IOException("simulated failure");
                        }
                    }));
                Assert.Contains("rollback failed", ex.Message, StringComparison.OrdinalIgnoreCase);
            }
            finally
            {
                holdLock?.Dispose();
                Console.SetError(origErr);
            }

            string[] markedFiles = Directory.GetFiles(tmp, $"*{SaveBatchTransaction.RollbackFailedSuffix}");
            Assert.NotEmpty(markedFiles);
            DateTime oldTime = DateTime.UtcNow.AddMinutes(-10);
            foreach (string path in Directory.GetFiles(tmp, "*.txbak.*"))
            {
                File.SetLastWriteTimeUtc(path, oldTime);
            }
            Assert.Equal(0, SaveBatchTransaction.CleanupStaleArtifacts(tmp));
            foreach (string marked in markedFiles)
            {
                Assert.True(File.Exists(marked));
            }
        }
        finally
        {
            Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public void SaveBatchTransaction_StageSaveBytes_SnapshotsBakInsideCommitLock()
    {
        string tmp = CreateTempDir("tx_bak_commit_lock");
        try
        {
            string slotPath = Path.Combine(tmp, "save_01.json");
            SaveCodec.Write(slotPath, new SaveState { MapId = 1005, MapFile = "SampleMapA.mps", PlayFrames = 11 });

            var tx = new SaveBatchTransaction();
            tx.StageSave(slotPath, new SaveState { MapId = 1005, MapFile = "SampleMapA.mps", PlayFrames = 33 });

            // External write happens between StageSave and Commit.
            SaveCodec.Write(slotPath, new SaveState { MapId = 1005, MapFile = "SampleMapA.mps", PlayFrames = 22 });

            tx.Commit();

            Assert.Equal(33L, SaveCodec.Read(slotPath)?.PlayFrames);
            Assert.Equal(22L, SaveCodec.Read(slotPath + ".bak")?.PlayFrames);
        }
        finally
        {
            Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public async Task SaveSlotStore_ConcurrentDeleteAndOpcode222Writes_CompleteWithoutDeadlockOrCorruption()
    {
        string tmp = CreateTempDir("concurrent_slot_ops");
        try
        {
            string slot1Path = Path.Combine(tmp, "save_01.json");
            var vm = new TestVmSession();
            var view = new TestGameView();
            var store = new SaveSlotStore(vm, view, slot1Path);
            string slot5Path = store.SlotSavePath(5);
            SaveCodec.Write(slot5Path, new SaveState { MapId = 1005, MapFile = "SampleMapA.mps", PlayFrames = 1 });

            const int workers = 4, iterations = 40, markerIndex = 10;
            int writes = 0, confirmedWrites = 0, deletes = 0, missingDeletes = 0;
            int reads = 0, missingReads = 0, ioErrors = 0;
            void WriteMarker(int marker)
            {
                store.HandleSaveLoad(new SaveOp
                {
                    Opcode = 222,
                    File = new SaveTarget(5),
                    Address = Magic.VarBase + markerIndex,
                    Value = marker,
                }, 0, _ => { }, _ => { }, (_, _) => false);
                // Opcode 222 returns null on both success and failure. Errors go to the view.
                Assert.Empty(view.LastStatus);
            }

            var tasks = new List<Task>();
            for (int t = 0; t < workers; t++)
            {
                int worker = t;
                tasks.Add(Task.Run(() =>
                {
                    for (int i = 0; i < iterations; i++)
                    {
                        int marker = 0;
                        if ((worker + i) % 3 == 0)
                        {
                            if (store.DeleteSlot(5)) Interlocked.Increment(ref deletes);
                            else Interlocked.Increment(ref missingDeletes);
                            Assert.Empty(view.LastStatus);
                        }
                        else
                        {
                            marker = worker * iterations + i + 1;
                            WriteMarker(marker);
                            Interlocked.Increment(ref writes);
                        }

                        SaveReadResult read = SaveCodec.ReadWithSource(slot5Path);
                        switch (read.Status)
                        {
                            case SaveReadStatus.Ok:
                                Assert.Equal(SaveSlotSource.Main, read.Source);
                                Assert.NotNull(read.State);
                                int actual = read.State.Vars[markerIndex];
                                Assert.InRange(actual, 1, workers * iterations);
                                Interlocked.Increment(ref reads);
                                // A competing write or delete can win the race to the next read.
                                if (actual == marker) Interlocked.Increment(ref confirmedWrites);
                                break;
                            case SaveReadStatus.NotFound:
                                Interlocked.Increment(ref missingReads);
                                break;
                            case SaveReadStatus.IoError:
                                Interlocked.Increment(ref ioErrors);
                                break;
                            default:
                                Assert.Fail($"Unexpected concurrent read status {read.Status}");
                                break;
                        }
                    }
                }));
            }

            await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal(workers * iterations, writes + deletes + missingDeletes);
            Assert.Equal(workers * iterations, reads + missingReads + ioErrors);
            Assert.InRange(confirmedWrites, 1, writes);
            Assert.True(deletes > 0);
            Assert.True(reads > 0);
            Assert.True(ioErrors < reads);

            const int finalMarker = 987654;
            WriteMarker(finalMarker);
            Assert.True(File.Exists(slot5Path));
            SaveState? primary = SaveCodec.FromBytes(File.ReadAllBytes(slot5Path));
            Assert.NotNull(primary);
            Assert.Equal(finalMarker, primary.Vars[markerIndex]);
            SaveReadResult finalRead = SaveCodec.ReadWithSource(slot5Path);
            Assert.Equal(SaveReadStatus.Ok, finalRead.Status);
            Assert.Equal(SaveSlotSource.Main, finalRead.Source);
            Assert.Equal(finalMarker, finalRead.State!.Vars[markerIndex]);
        }
        finally
        {
            Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public void SaveState_CloneForLoadMutation_DeepCopiesAllMutableCollectionsAndNestedObjects()
    {
        using var fxDoc = System.Text.Json.JsonDocument.Parse("{\"tint\":5}");
        var original = new SaveState
        {
            MapId = 1005,
            MapFile = "SampleMapA.mps",
            Vars = new List<int> { 1, 2 },
            StrVars = new List<string> { "a" },
            SysVars = new List<int> { 3 },
            SysStrVars = new List<string> { "sys" },
            SelfVars = new List<EventSelfVars>
            {
                new() { Id = 1, Nums = [7], Strings = ["s"], NumMap = new() { [2] = 9 }, StrMap = new() { [3] = "m" } }
            },
            CommonSelf = new List<EventSelfVars>
            {
                new() { Id = 4, NumMap = new() { [600] = 11 }, StrMap = new() { [605] = "ce" } }
            },
            MapEvents = new List<SavedMapEvent>
            {
                new() { Id = 10, Active = 1, Self = new EventSelfVars { Id = 10, NumMap = new() { [100] = 1 } } }
            },
            Instances = new List<SavedInstance>
            {
                new()
                {
                    Id = 1,
                    EventId = 10,
                    Loops = new List<SavedLoop> { new() { Block = 2, Remaining = 5 } },
                    Self = new EventSelfVars { Id = 10, NumMap = new() { [101] = 8 } }
                }
            },
            Pictures = new List<SavedPicture>
            {
                new()
                {
                    Number = 1,
                    Args = new List<int> { 10, 20 },
                    Flags = new Dictionary<string, int> { ["blend"] = 1 },
                    Animate = new List<int> { 1, 2, 3 },
                    Effects290 = fxDoc.RootElement.Clone(),
                }
            },
            Audio = new List<SavedAudio>
            {
                new() { Channel = 0, File = "BGM/a.ogg", Volume = 80 }
            },
            Dialogue = new SavedDialogue
            {
                Message = "hi",
                Choices = new List<string> { "yes" },
                AllowCancel = true,
            },
            DbOverlays = new SavedDbOverlays
            {
                RowCounts = new List<SavedDbRowCount> { new() { Container = 0, Type = 1, Count = 4 } },
                Nums = new List<SavedDbNumCell> { new() { Container = 0, Type = 1, Row = 2, Column = 3, Value = 42 } },
                Texts = new List<SavedDbTextCell> { new() { Container = 0, Type = 1, Row = 2, Column = 4, Value = "orig" } },
            },
            Part1BitmapWords = [0x1111u, 0x2222u],
            PendingAutoEvents = [38],
            LossManifest = new SaveLossManifest
            {
                Categories = new List<string> { "cat" },
                Details = new List<string> { "det" },
            },
            InputState = new SavedInputState
            {
                BasicMoveDeny = 1,
                BasicAllDeny = 2,
                DeviceDeny = true,
                AutoKeys = 3,
                AutoKeysTtl = 4,
            },
        };

        SaveState clone = original.CloneForLoadMutation();

        clone.Vars[0] = 999;
        clone.StrVars[0] = "changed";
        clone.SysVars[0] = 888;
        clone.SysStrVars[0] = "changed_sys";
        clone.SelfVars[0].Nums[0] = 99;
        clone.SelfVars[0].Strings[0] = "x";
        clone.SelfVars[0].NumMap![2] = 999;
        clone.SelfVars[0].StrMap![3] = "z";
        clone.CommonSelf[0].NumMap![600] = 999;
        clone.CommonSelf[0].StrMap![605] = "zz";
        clone.MapEvents[0].Active = 0;
        clone.MapEvents[0].Self.NumMap![100] = 0;
        clone.Instances[0].Loops[0].Remaining = 0;
        clone.Instances[0].Self.NumMap![101] = 0;
        clone.Pictures[0].Number = 99;
        clone.Pictures[0].Args[0] = 999;
        clone.Pictures[0].Flags!["blend"] = 99;
        clone.Pictures[0].Animate![0] = 99;
        clone.Audio[0].Volume = 0;
        clone.Dialogue!.Message = "bye";
        clone.Dialogue.Choices[0] = "no";
        clone.DbOverlays!.RowCounts[0].Count = 999;
        clone.DbOverlays.Nums[0].Value = 999;
        clone.DbOverlays.Texts[0].Value = "mutated";
        clone.Part1BitmapWords![0] = 0xDEADu;
        clone.PendingAutoEvents![0] = 71;
        clone.LossManifest!.Categories[0] = "mut";
        clone.LossManifest.Details[0] = "mut_det";
        clone.InputState!.AutoKeysTtl = 9;

        Assert.Equal(1, original.Vars[0]);
        Assert.Equal("a", original.StrVars[0]);
        Assert.Equal(3, original.SysVars[0]);
        Assert.Equal("sys", original.SysStrVars[0]);
        Assert.Equal(7, original.SelfVars[0].Nums[0]);
        Assert.Equal("s", original.SelfVars[0].Strings[0]);
        Assert.Equal(9, original.SelfVars[0].NumMap![2]);
        Assert.Equal("m", original.SelfVars[0].StrMap![3]);
        Assert.Equal(11, original.CommonSelf[0].NumMap![600]);
        Assert.Equal("ce", original.CommonSelf[0].StrMap![605]);
        Assert.Equal(1, original.MapEvents[0].Active);
        Assert.Equal(1, original.MapEvents[0].Self.NumMap![100]);
        Assert.Equal(5, original.Instances[0].Loops[0].Remaining);
        Assert.Equal(8, original.Instances[0].Self.NumMap![101]);
        Assert.Equal(1, original.Pictures[0].Number);
        Assert.Equal(10, original.Pictures[0].Args[0]);
        Assert.Equal(1, original.Pictures[0].Flags!["blend"]);
        Assert.Equal(1, original.Pictures[0].Animate![0]);
        Assert.Equal(80, original.Audio[0].Volume);
        Assert.Equal("hi", original.Dialogue!.Message);
        Assert.Equal("yes", original.Dialogue.Choices[0]);
        Assert.Equal(4, original.DbOverlays!.RowCounts[0].Count);
        Assert.Equal(42, original.DbOverlays.Nums[0].Value);
        Assert.Equal("orig", original.DbOverlays.Texts[0].Value);
        Assert.Equal(0x1111u, original.Part1BitmapWords![0]);
        Assert.Equal(38, original.PendingAutoEvents![0]);
        Assert.Equal("cat", original.LossManifest!.Categories[0]);
        Assert.Equal("det", original.LossManifest.Details[0]);
        Assert.Equal(4, original.InputState!.AutoKeysTtl);
    }

    [Fact]
    public void LzStringCodec_DecompressFromBase64_RejectsHighExpansionPayloads()
    {
        string hugeInput = new string('A', LzStringCodec.DefaultMaxOutputChars + 512 * 1024);
        string bombCompressed = LzStringCodec.CompressToBase64(hugeInput);
        Assert.True(bombCompressed.Length < 100_000);
        Assert.Null(LzStringCodec.DecompressFromBase64(bombCompressed));

        string medium = new string('Z', 65_536);
        string mediumCompressed = LzStringCodec.CompressToBase64(medium);
        Assert.Null(LzStringCodec.DecompressFromBase64(mediumCompressed, maxOutputChars: 1024));
        Assert.Equal(medium, LzStringCodec.DecompressFromBase64(mediumCompressed, maxOutputChars: 65_536));
    }

    [Fact]
    public void JsonArtifactIo_OpenReadStream_EnforcesBrotliByteCapAndRejectsSymlink()
    {
        string tmp = CreateTempDir("json_artifact_io");
        try
        {
            byte[] payload = Encoding.UTF8.GetBytes("{\"data\":\"" + new string('B', 65_536) + "\"}");
            string brPath = Path.Combine(tmp, "sample.json.br");
            using (var fs = new FileStream(brPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var br = new System.IO.Compression.BrotliStream(fs, System.IO.Compression.CompressionLevel.Optimal))
            {
                br.Write(payload);
            }

            Assert.Throws<InvalidDataException>(() =>
            {
                using Stream stream = JsonArtifactIo.OpenReadStream(brPath, maxDecompressedBytes: 1024);
                using var ms = new MemoryStream();
                stream.CopyTo(ms);
            });

            using (Stream exact = JsonArtifactIo.OpenReadStream(brPath, maxDecompressedBytes: payload.Length))
            using (var ms = new MemoryStream())
            {
                exact.CopyTo(ms);
                Assert.Equal(payload, ms.ToArray());
            }

            string rawTarget = Path.Combine(tmp, "target.json");
            File.WriteAllText(rawTarget, "{}");
            string linkPath = Path.Combine(tmp, "link.json");
            bool linkCreated = false;
            try
            {
                File.CreateSymbolicLink(linkPath, rawTarget);
                linkCreated = true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
            }
            if (linkCreated)
            {
                Assert.Throws<IOException>(() => JsonArtifactIo.OpenReadStream(linkPath));
            }
        }
        finally
        {
            Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public void AtomicFileIo_WriteTextAndBytes_EmitUtf8NoBomAndCleanTempFiles()
    {
        string tmp = CreateTempDir("atomic_io_createnew");
        try
        {
            string textPath = Path.Combine(tmp, "note.json");
            AtomicFileIo.WriteText(textPath, "{\"ok\":true}");
            byte[] textBytes = File.ReadAllBytes(textPath);
            Assert.False(textBytes.Length >= 3 && textBytes[0] == 0xEF && textBytes[1] == 0xBB && textBytes[2] == 0xBF);
            Assert.Equal("{\"ok\":true}", Encoding.UTF8.GetString(textBytes));

            string binPath = Path.Combine(tmp, "blob.bin");
            byte[] expected = [1, 2, 3, 4, 5];
            AtomicFileIo.WriteBytes(binPath, expected);
            Assert.Equal(expected, File.ReadAllBytes(binPath));
            Assert.Empty(Directory.GetFiles(tmp, "*.tmp"));
        }
        finally
        {
            Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public void EventVm_RestoreInstance_RejectsInvalidWaitKindDuplicateIdAndMaxInstances()
    {
        var vm = new EventVm();
        var prog = new Program { Id = 1, Title = "test", SelfBase = Program.CommonSelfBase };
        vm.RegisterProgram(prog);

        var negativeWait = new Instance { Id = 1, EventId = 1, Program = prog };
        negativeWait.Wait.Kind = (WaitStateKind)(-1);
        Assert.Throws<ArgumentOutOfRangeException>(() => vm.RestoreInstance(negativeWait));

        var overflowWait = new Instance { Id = 2, EventId = 1, Program = prog };
        overflowWait.Wait.Kind = (WaitStateKind)((int)WaitStateKind.KeyInput + 1);
        Assert.Throws<ArgumentOutOfRangeException>(() => vm.RestoreInstance(overflowWait));
        Assert.Empty(vm.Instances);

        vm.RestoreInstance(new Instance { Id = 10, EventId = 1, Program = prog });
        Assert.Throws<InvalidOperationException>(() =>
            vm.RestoreInstance(new Instance { Id = 10, EventId = 1, Program = prog }));
        Assert.Single(vm.Instances);

        for (int i = 2; i <= EventVm.MaxInstances; i++)
        {
            vm.RestoreInstance(new Instance { Id = 100 + i, EventId = 1, Program = prog });
        }
        Assert.Equal(EventVm.MaxInstances, vm.Instances.Count);
        Assert.Throws<InvalidOperationException>(() =>
            vm.RestoreInstance(new Instance { Id = 99_999, EventId = 1, Program = prog }));
    }

    [Fact]
    public void GameSession_RestoreInstances_DropsInvalidWaitKindDuplicatesAndExcessInstances()
    {
        string tmp = CreateTempDir("restore_instances_validation");
        try
        {
            string programsPath = Path.Combine(tmp, "programs.json");
            File.WriteAllText(programsPath, """
            {
              "common_events": [
                {
                  "id": 10,
                  "title": "ValidCE10",
                  "slots": [ { "op": 180, "params": [10], "strings": [] } ]
                }
              ],
              "maps": [
                { "id": 1005, "file": "SampleMapA.mps", "width": 10, "height": 10, "events": [] }
              ]
            }
            """);

            string savePath = Path.Combine(tmp, "save_01.json");
            var vm = new TestVmSession();
            var view = new TestGameView();
            var session = new GameSession(vm, view, programsPath, savePath);
            vm.Vm.RegisterProgram(Program.FromSlots(10, "ValidCE10", [Slot.Command(180, [10])]));

            var state = new SaveState
            {
                MapId = 1005,
                MapFile = "SampleMapA.mps",
                Instances = new List<SavedInstance>
                {
                    new() { Id = 1, Kind = "ce", EventId = 10, Pc = 0, WaitKind = 0 },
                    new() { Id = 1, Kind = "ce", EventId = 10, Pc = 0, WaitKind = 0 },
                    new() { Id = 2, ParentId = 1, Kind = "ce", EventId = 10, Pc = 0, WaitKind = 0 },
                    new() { Id = 3, Kind = "ce", EventId = 10, Pc = 0, WaitKind = 99 },
                    new() { Id = 4, Kind = "ce", EventId = 10, Pc = 0, WaitKind = -1 },
                }
            };
            var audit = new SaveAuditReport();
            MethodInfo restoreMethod = typeof(GameSession).GetMethod(
                "RestoreInstances",
                BindingFlags.Instance | BindingFlags.NonPublic)!;
            restoreMethod.Invoke(session, [state, audit]);

            Assert.Equal(2, vm.Vm.Instances.Count);
            Assert.NotNull(vm.Vm.FindInstance(1));
            Instance? child = vm.Vm.FindInstance(2);
            Assert.NotNull(child);
            Assert.Equal(1, child!.ParentId);
            Assert.Null(vm.Vm.FindInstance(3));
            Assert.Null(vm.Vm.FindInstance(4));
            Assert.Equal(3, audit.DroppedCoroutines.Count);

            // Verify MaxInstances cap across restore.
            vm.Vm.StopAll();
            var huge = new SaveState { MapId = 1005, MapFile = "SampleMapA.mps" };
            for (int i = 1; i <= EventVm.MaxInstances + 5; i++)
            {
                huge.Instances.Add(new SavedInstance { Id = i, Kind = "ce", EventId = 10, Pc = 0, WaitKind = 0 });
            }
            var capAudit = new SaveAuditReport();
            restoreMethod.Invoke(session, [huge, capAudit]);
            Assert.Equal(EventVm.MaxInstances, vm.Vm.Instances.Count);
            Assert.Equal(5, capAudit.DroppedCoroutines.Count);
        }
        finally
        {
            Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public void GameSession_MissingMapTeleport_PreservesLiveState_AndMap3GuardBlocksNonTitle()
    {
        string tmp = CreateTempDir("teleport_guards");
        try
        {
            string programsPath = Path.Combine(tmp, "programs.json");
            File.WriteAllText(programsPath, """
            {
              "common_events": [
                {
                  "id": 10,
                  "title": "LiveCE",
                  "slots": [ { "op": 180, "params": [10], "strings": [] } ]
                }
              ],
              "maps": [
                { "id": 1005, "file": "SampleMapA.mps", "width": 10, "height": 10, "events": [] }
              ]
            }
            """);

            string savePath = Path.Combine(tmp, "save_01.json");
            var vm = new TestVmSession();
            foreach (var kv in ProgramLoader.LoadCommonEvents(programsPath))
                vm.Vm.RegisterProgram(kv.Value);
            var view = new TestGameView();
            var session = new GameSession(vm, view, programsPath, savePath);
            SaveCodec.Write(savePath, new SaveState
            {
                MapId = 1005,
                MapFile = "SampleMapA.mps",
                LeaderX = 4,
                LeaderY = 7,
                Vars = new List<int> { 0, 77 },
                Instances = new List<SavedInstance>
                {
                    new() { Id = 1, Kind = "ce", EventId = 10, Pc = 0, WaitKind = (int)WaitStateKind.Frames, WaitFrames = 10 }
                }
            });

            Assert.True(session.LoadGameFrom(savePath));
            Assert.Equal("bedroom", session.Phase);
            Assert.Equal(1005, session.MapData?.Id);
            Assert.Equal(4, session.LeaderX);
            Assert.Equal(7, session.LeaderY);
            Assert.Single(vm.Vm.Instances);

            // Teleport to a missing map must preserve phase, map, leader position, and live VM state.
            session.QueueTeleport(-1, 9999, 1, 2, 0);
            session.AdvanceFrame();
            Assert.Equal("bedroom", session.Phase);
            Assert.Equal(1005, session.MapData?.Id);
            Assert.Equal(4, session.LeaderX);
            Assert.Equal(7, session.LeaderY);
            Assert.Single(vm.Vm.Instances);
            Assert.Equal(77, vm.Vm.Vars.Get(1));
            Assert.Contains("missing", view.LastStatus, StringComparison.OrdinalIgnoreCase);

            // Teleport to map 3 outside title phase must not call StartNewGameNow().
            session.QueueTeleport(-1, 3, 2, 3, 0);
            session.AdvanceFrame();
            Assert.Equal("bedroom", session.Phase);
            Assert.Equal(1005, session.MapData?.Id);
            Assert.Equal(4, session.LeaderX);
            Assert.Equal(7, session.LeaderY);
            Assert.Single(vm.Vm.Instances);
            Assert.Equal(77, vm.Vm.Vars.Get(1));
            Assert.Contains("title", view.LastStatus, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public void EventVm_ReapFinished_RemovesBeforeCallbackAndToleratesReentrantMutation()
    {
        var vm = new EventVm();
        var parentProg = Program.FromSlots(10, "Parent", [Slot.Command(210, [500_020, 0]), Slot.Command(172)]);
        var childProg = Program.FromSlots(20, "Child", [Slot.Command(172)]);
        var extraProg = Program.FromSlots(30, "Extra", [Slot.Command(180, [5])]);
        vm.RegisterProgram(parentProg);
        vm.RegisterProgram(childProg);
        vm.RegisterProgram(extraProg);

        var parent = vm.CreateInstance(10)!;
        parent.Pc = 1;
        var child = vm.CreateInstance(20, parentId: parent.Id)!;
        child.Pc = child.Program.Len;
        parent.Wait.WaitForChild(child.Id);
        var sibling = vm.CreateInstance(20)!;
        sibling.Pc = sibling.Program.Len;

        var seen = new List<int>();
        bool sawChildAlreadyRemoved = false;
        bool sawParentStillWaiting = false;
        vm.OnInstanceFinished = inst =>
        {
            seen.Add(inst.Id);
            if (inst.Id == child.Id)
            {
                sawChildAlreadyRemoved = vm.FindInstance(child.Id) == null;
                sawParentStillWaiting = parent.Wait.Kind == WaitStateKind.Child && parent.Wait.ChildId == child.Id;
                vm.CreateInstance(extraProg);
            }
            // Re-entrant ReapFinished must be safe and must not double-notify already-reaped coroutines.
            vm.ReapFinished();
        };

        int woken = vm.ReapFinished();
        Assert.Equal(1, woken);
        Assert.True(sawChildAlreadyRemoved);
        Assert.True(sawParentStillWaiting);
        Assert.Equal(2, seen.Count);
        Assert.Contains(child.Id, seen);
        Assert.Contains(sibling.Id, seen);
        Assert.Equal(WaitStateKind.None, parent.Wait.Kind);
        Assert.True(parent.JustResumedFromChild);
        Assert.Contains(vm.Instances, i => i.EventId == 30);
    }

    private sealed class OrderedCallHost : NullHost
    {
        public List<(int Target, bool ArgBoundWhenNotified)> Events { get; } = new();
        public EventVm? Vm { get; set; }

        public override void CommonEventCall(int target, int[] args, string[] strings)
        {
            Instance? callee = null;
            if (Vm != null)
            {
                for (int i = Vm.Instances.Count - 1; i >= 0; i--)
                {
                    if (Vm.Instances[i].EventId == target)
                    {
                        callee = Vm.Instances[i];
                        break;
                    }
                }
            }
            bool bound = callee != null && callee.Self.Get(Magic.SelfArgBase) == (args.Length > 0 ? args[0] : -1);
            Events.Add((target, bound));
        }
    }

    [Fact]
    public void EventVm_CallByName300_PreservesHostOrderingParallelFlagAndShouldSkipCallScope()
    {
        var host = new OrderedCallHost();
        var vm = new EventVm { Host = host };
        host.Vm = vm;

        int skipHookCalls = 0;
        vm.ShouldSkipCall = (_, _) =>
        {
            skipHookCalls++;
            return true;
        };

        vm.RegisterProgram(Program.FromSlots(55, "TargetByName", [Slot.Command(180, [10])]));
        // status: 1 numeric arg (low nibble = 1), literal arg 42.
        vm.RegisterProgram(Program.FromSlots(66, "Caller300",
        [
            Slot.Command(300, [0, 1, 42], ["TargetByName"]),
            Slot.Command(172)
        ]));

        var caller = vm.CreateInstance(66)!;
        caller.IsParallel = true;
        vm.StepFrame();

        Assert.Equal(0, skipHookCalls);
        Assert.Single(host.Events);
        Assert.Equal(55, host.Events[0].Target);
        Assert.False(host.Events[0].ArgBoundWhenNotified);

        var spawned = vm.Instances.Find(i => i.EventId == 55);
        Assert.NotNull(spawned);
        Assert.True(spawned!.IsParallel);
        Assert.Equal(42, spawned.Self.Get(Magic.SelfArgBase));
    }

    [Fact]
    public void SaveSlotStore_FrameStatCache_ReusesWithinFrameAndInvalidatesOnWriteOrEnd()
    {
        string tmp = CreateTempDir("frame_stat_cache");
        try
        {
            string slotPath = Path.Combine(tmp, "save_01.json");
            var vm = new TestVmSession();
            var view = new TestGameView();
            var store = new SaveSlotStore(vm, view, slotPath);

            var initial = new SaveState { MapId = 1005, MapFile = "SampleMapA.mps", PlayFrames = 100 };
            Assert.True(store.WriteSlot(slotPath, 1, initial));

            store.BeginFrameStatCache();
            try
            {
                var first = store.ReadCachedSave(slotPath);
                Assert.True(first.Exists);
                Assert.Equal(100, first.State?.PlayFrames);
                Assert.False(store.LastReadWasCacheHit);

                // Second read in the same frame hits the per-frame stat cache without re-statting disk.
                var second = store.ReadCachedSave(slotPath);
                Assert.True(store.LastReadWasCacheHit);
                Assert.Same(first, second);

                // Writing a new version invalidates the per-frame stat cache immediately.
                var updated = new SaveState { MapId = 1005, MapFile = "SampleMapA.mps", PlayFrames = 250 };
                Assert.True(store.WriteSlot(slotPath, 1, updated));
                var afterWrite = store.ReadCachedSave(slotPath);
                Assert.False(store.LastReadWasCacheHit);
                Assert.Equal(250, afterWrite.State?.PlayFrames);

                // Next read in the same frame hits again.
                var afterWriteHit = store.ReadCachedSave(slotPath);
                Assert.True(store.LastReadWasCacheHit);
                Assert.Same(afterWrite, afterWriteHit);
            }
            finally
            {
                store.EndFrameStatCache();
            }

            // Outside the frame scope, external disk edits are detected on the next read.
            var external = new SaveState { MapId = 1005, MapFile = "SampleMapA.mps", PlayFrames = 999, SavedAt = "2026-12-27T00:00:01Z" };
            SaveCodec.Write(slotPath, external);
            var afterExternal = store.ReadCachedSave(slotPath);
            Assert.False(store.LastReadWasCacheHit);
            Assert.Equal(999, afterExternal.State?.PlayFrames);
        }
        finally
        {
            Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public void TextExpander_SharedBudgetAndUnclosedBrackets_TerminateCleanly()
    {
        var prog = new Program { Id = 1, Title = "test", SelfBase = 0 };
        var inst = new Instance { Program = prog };
        var vars = new Variables();
        vars.SetStr(1, "\\s[1]");
        int dbCalls = 0;
        string selfNested = TextExpander.Expand("\\udb[\\s[1]:0:0]\\udb[\\s[1]:0:0]", inst, vars, (k, t, r, c) =>
        {
            dbCalls++;
            return "1";
        });
        Assert.NotNull(selfNested);
        Assert.True(dbCalls <= TextExpander.MaxTotalExpansions);

        var unclosed = new System.Text.StringBuilder();
        for (int i = 0; i < 4000; i++)
            unclosed.Append("\\s[");
        string unclosedOut = TextExpander.Expand(unclosed.ToString(), inst, vars);
        Assert.Equal(unclosed.ToString(), unclosedOut);
    }

    [Fact]
    public void Variables_TracksGlobalStringCharCount_AcrossStringsSysStringsAndSelfVars()
    {
        var vars = new Variables();
        vars.SetStr(0, "abcde");
        Assert.Equal(5, vars.TotalStringChars);
        vars.SetSysStr(0, "xyz");
        Assert.Equal(8, vars.TotalStringChars);
        vars.SetStr(0, "a");
        Assert.Equal(4, vars.TotalStringChars);
        vars.Clear();
        Assert.Equal(0, vars.TotalStringChars);

        var self = new SelfVars();
        self.SetStr(0, "hello");
        Assert.Equal(5, self.TotalStringChars);
        self.SetStr(0, "hi");
        Assert.Equal(2, self.TotalStringChars);
        var cloned = self.Clone();
        Assert.Equal(2, cloned.TotalStringChars);
    }

    [Fact]
    public void GameDatabase_RejectsOutOfRangeOverlayColumns_AndCapsTotalEntries()
    {
        var db = GameDatabase.CreateFromContainers(null, null, null);
        var badOverlays = new SavedDbOverlays();
        badOverlays.Nums.Add(new SavedDbNumCell
        {
            Container = (int)DbContainer.CData,
            Type = 0,
            Row = 0,
            Column = GameDatabase.MaxColumnIndex + 10,
            Value = 123
        });
        badOverlays.Texts.Add(new SavedDbTextCell
        {
            Container = (int)DbContainer.CData,
            Type = 0,
            Row = 0,
            Column = GameDatabase.MaxColumnIndex + 1,
            Value = "bad"
        });
        db.RestoreOverlays(badOverlays);
        var snap = db.SnapshotOverlays();
        Assert.Empty(snap.Nums);
        Assert.Empty(snap.Texts);
        Assert.Null(GameDatabase.OverlayIndex.Build(badOverlays) is { } idx && (idx.Nums.Count > 0 || idx.Texts.Count > 0) ? idx : null);
    }

    [Fact]
    public void R24WsvSaveAdapter_RoundTripsSysStrVars_AndRejectsDuplicateB1Slots()
    {
        var state = new SaveState
        {
            MapId = 1005,
            MapFile = "SampleMapA.mps",
            SysStrVars = { "", "sys_value_one", "", "sys_value_three" },
        };
        R24WsvDocument doc = R24WsvSaveAdapter.FromSaveState(state);
        Assert.Equal("sys_value_one", doc.Strings[Magic.SysBase + Magic.SysStrOffset + 1]);
        SaveState restored = R24WsvSaveAdapter.ToSaveState(doc, new SaveImportContext(), out _, out _, out _);
        Assert.Equal("sys_value_one", restored.SysStrVars[1]);
        Assert.Equal("sys_value_three", restored.SysStrVars[3]);

        string validWsv = R24WsvSaveAdapter.SerializeWsv(doc);
        string dupPkg = "WOLFSAVE-PKG 1\n=slot 1\n" + validWsv + "=slot 1\n" + validWsv;
        byte[] dupGz = R24WsvSaveAdapter.CompressGzip(System.Text.Encoding.UTF8.GetBytes(dupPkg));
        string dupCrc = R24WsvSaveAdapter.ComputeCrc32Hex(dupGz);
        string dupBundle = $"WOLFSAVE-B1 2 {dupCrc} {Convert.ToBase64String(dupGz)}";
        Assert.False(R24WsvSaveAdapter.ParseB1(dupBundle, out _, out string dupErr));
        Assert.Contains("duplicate", dupErr, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SaveSlotStore_DeleteSlot_BlocksOnUnresolvedRecoveryAndRetriesAfterUnlock()
    {
        string tmp = CreateTempDir("delete_recovery_gate");
        try
        {
            string path = Path.Combine(tmp, "save_01.json");
            SaveState original = new() { MapId = 1005, MapFile = "SampleMapA.mps", PlayFrames = 11 };
            File.WriteAllText(path, SaveCodec.ToJson(original));
            long created = DateTimeOffset.UtcNow.AddMinutes(-15).ToUnixTimeMilliseconds();
            string transactionId = Guid.NewGuid().ToString("N");
            string suffix = $"999999.{created}.{transactionId}";
            string stage = $"{path}.stage.{suffix}";
            string backup = $"{path}.txbak.{suffix}";
            var entry = new SaveBatchTransaction.StagedEntry
            {
                TargetPath = path,
                StagePath = stage,
                BackupPath = backup,
                HasBackup = true,
            };
            var journal = new SaveBatchTransaction.SaveBatchJournal
            {
                Version = 1,
                Pid = 999999,
                CreatedUnixMs = created,
                TransactionId = transactionId,
                Entries = [entry],
            };
            File.WriteAllText(backup, SaveCodec.ToJson(original));
            File.WriteAllText(stage, SaveCodec.ToJson(new SaveState { PlayFrames = 12 }));
            string log = Path.Combine(tmp, "savebatch.txlog." + suffix);
            File.WriteAllBytes(log, System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(journal, LwsmfJsonContext.Default.SaveBatchJournal));
            File.WriteAllText(journal.Marker, "1");

            var view = new TestGameView();
            var store = new SaveSlotStore(new TestVmSession(), view, path);
            using (var targetLock = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Assert.False(store.DeleteSlot(1));
                Assert.Contains("recovery", view.LastStatus, StringComparison.OrdinalIgnoreCase);
            }

            Assert.True(store.DeleteSlot(1));
            Assert.False(File.Exists(path));
        }
        finally
        {
            Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public void ResolveSaveTarget_RejectsDriveRelativeAndNestedExplicitLeaves()
    {
        string tmp = CreateTempDir("save_target_containment");
        try
        {
            string savePath = Path.Combine(tmp, "save_01.json");
            var store = new SaveSlotStore(new TestVmSession(), new TestGameView(), savePath);
            string resolved = store.ResolveSaveTarget(new SaveTarget("save/C:progress.sav"));
            Assert.Equal(Path.Combine(tmp, "System.json"), resolved);
            Assert.Equal(Path.GetFullPath(tmp), Path.GetDirectoryName(Path.GetFullPath(resolved)));
            Assert.Equal(Path.Combine(tmp, "System.json"), store.ResolveSaveTarget(new SaveTarget("C:\\progress.sav")));
        }
        finally
        {
            Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public void SaveMutations_RejectLinkedParentsBakTargetsAndThumbnails()
    {
        string tmp = CreateTempDir("save_mutation_containment");
        string outside = CreateTempDir("save_mutation_outside");
        try
        {
            string linkedDir = Path.Combine(tmp, "linked");
            try
            {
                Directory.CreateSymbolicLink(linkedDir, outside);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
                return;
            }

            SaveState valid = new() { MapId = 1005, MapFile = "SampleMapA.mps", PlayFrames = 3 };
            Assert.Throws<IOException>(() => SaveCodec.Write(Path.Combine(linkedDir, "save_01.json"), valid));
            Assert.Empty(Directory.GetFiles(outside));

            string path = Path.Combine(tmp, "save_01.json");
            SaveCodec.Write(path, valid);
            byte[] before = File.ReadAllBytes(path);
            string outsideBak = Path.Combine(outside, "outside.bak");
            File.WriteAllText(outsideBak, "outside");
            File.Delete(path + ".bak");
            File.CreateSymbolicLink(path + ".bak", outsideBak);
            Assert.Throws<IOException>(() => SaveCodec.Write(path, new SaveState { MapId = 1005, MapFile = "SampleMapA.mps", PlayFrames = 4 }));
            Assert.Equal(before, File.ReadAllBytes(path));
            Assert.Equal("outside", File.ReadAllText(outsideBak));

            File.Delete(path + ".bak");
            var view = new TestGameView();
            var store = new SaveSlotStore(new TestVmSession(), view, path);
            string thumb = Path.Combine(tmp, "save1.jpg");
            File.CreateSymbolicLink(thumb, outsideBak);
            Assert.False(store.DeleteSlot(1));
            Assert.Contains("symbolic link", view.LastStatus, StringComparison.OrdinalIgnoreCase);
            Assert.True(File.Exists(path));
            Assert.Equal("outside", File.ReadAllText(outsideBak));
            File.Delete(thumb);
        }
        finally
        {
            Directory.Delete(tmp, recursive: true);
            Directory.Delete(outside, recursive: true);
        }
    }

    [Fact]
    public void SaveCodec_RejectsAggregateSelfBankCountBeforeCloneOrRestore()
    {
        var state = new SaveState();
        for (int i = 0; i < 8_000; i++) state.SelfVars.Add(new EventSelfVars { Id = i });
        for (int i = 0; i < 8_385; i++) state.CommonSelf.Add(new EventSelfVars { Id = i });
        Assert.False(SaveCodec.Validate(state));
        string json = SaveCodec.ToJson(state);
        Assert.Null(SaveCodec.FromJson(json));
        Assert.False(SaveCodec.TryToBytes(state, out byte[] bytes, out string error));
        Assert.Empty(bytes);
        Assert.Contains("validation", error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SaveCodec_RejectsExpandedStringBankBudgetBeforeRuntimeRestore()
    {
        int bankCount = SaveCodec.MaxExpandedBankStringSlots / SelfVars.TotalSlots + 1;
        var state = new SaveState();
        for (int i = 0; i < bankCount; i++)
        {
            state.SelfVars.Add(new EventSelfVars
            {
                Id = i,
                StrMap = new Dictionary<int, string> { [SelfVars.TotalSlots - 1] = "" },
            });
        }
        Assert.True(bankCount < SaveCodec.MaxTotalSelfBanks);
        Assert.False(SaveCodec.Validate(state));
        Assert.Null(SaveCodec.FromJson(SaveCodec.ToJson(state)));

        // Non-empty strings at index 0 still allocate a full 1000-slot CoW bank on restore.
        var sparseNonEmpty = new SaveState();
        for (int i = 0; i < bankCount; i++)
        {
            sparseNonEmpty.CommonSelf.Add(new EventSelfVars
            {
                Id = i,
                StrMap = new Dictionary<int, string> { [0] = "x" },
            });
        }
        Assert.False(SaveCodec.Validate(sparseNonEmpty));
        Assert.Null(SaveCodec.FromJson(SaveCodec.ToJson(sparseNonEmpty)));
    }
}
