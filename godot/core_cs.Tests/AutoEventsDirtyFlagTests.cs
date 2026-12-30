using System;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using Xunit;
using static Lwsmf.Core.Tests.AuditTestFixtures;

namespace Lwsmf.Core.Tests;

public sealed class AutoEventsDirtyFlagTests
{
    private const int Gate = 3;

    private static Program Register(EventVm vm, int id, int gate = Gate, int value = 1, Slot? command = null)
    {
        var program = Program.FromSlots(id, $"event-{id}", [command ?? Slot.Command(104)]);
        program.RunCondition = id is 242 or 243 ? 0 : 2;
        program.ConditionOperator = 2;
        program.ConditionVariable = Magic.VarBase + gate;
        program.ConditionValue = value;
        vm.RegisterProgram(program);
        return program;
    }

    [Fact]
    public void UnchangedSyncSkipsScanningAndPreservesOnlyTheRunningCount()
    {
        var vm = new EventVm();
        Register(vm, 38);
        var scheduler = AutoEvents.FromPrograms(vm.Programs.Values);
        scheduler.Sync(vm);
        vm.StepFrame();
        Assert.Equal(default, scheduler.Sync(vm));
        Assert.Equal(1, scheduler.FullSyncCount);

        vm.Vars.Set(Gate, 1);
        Assert.Equal(1, scheduler.Sync(vm).Started);
        scheduler.Sync(vm);
        int scans = scheduler.FullSyncCount;
        int total = 0;
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++)
        {
            var report = scheduler.Sync(vm);
            total += report.Running - report.Started - report.Stopped;
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(1000, total);
        Assert.Equal(0L, allocated);
        Assert.Equal(scans, scheduler.FullSyncCount);
        vm.StepFrame();
        Assert.Equal(default, scheduler.Sync(vm));
        Assert.Equal(1, scheduler.StartsFor(38));
    }

    [Fact]
    public void VariableAliasesIndirectWritesDatabaseReadsAndBulkReplacementInvalidateTheGate()
    {
        var vm = new EventVm { Host = new DatabaseHost() };
        var program = Register(vm, 38);
        var scheduler = AutoEvents.FromPrograms(vm.Programs.Values);
        scheduler.Sync(vm);
        var vars = vm.Vars;
        ulong version = vm.StateVersion;
        vars.Set(Gate, 1);
        Assert.True(vm.StateVersion > version);
        Assert.Equal(1, scheduler.Sync(vm).Started);
        vars.Set(42, Magic.VarBase + Gate);
        vm.ExecuteSetVariable([Magic.VarBase + 42, 0, 0, 0x10], new Instance { Program = program });
        Assert.Equal(1, scheduler.Sync(vm).Stopped);

        var read = Program.FromSlots(71, "read", [Slot.Command(250, [0, 1, 2, 0x1000, Magic.VarBase + Gate])]);
        int budget = 2;
        vm.StepInstance(new Instance { Program = read }, ref budget);
        Assert.Equal(1, scheduler.Sync(vm).Started);
        vars.Clear();
        Assert.Equal(1, scheduler.Sync(vm).Stopped);
        vars.Restore([0, 0, 0, 1], null, null, null);
        Assert.Equal(1, scheduler.Sync(vm).Started);
        vars.Restore(null, null, null, null);
        Assert.Equal(1, scheduler.Sync(vm).Stopped);
        Variables borrowed = vm.Vars;
        Assert.True(vm.Vars.HasBorrowedGates);
        scheduler.Sync(vm);
        borrowed.Set(Gate, 1);
        Assert.Equal(1, scheduler.Sync(vm).Started);
        scheduler.Sync(vm);
        borrowed.Clear();
        Assert.Equal(1, scheduler.Sync(vm).Stopped);
    }

    private sealed class DatabaseHost : NullHost
    {
        public override DbValue? Database(DbOp op) => new DbValue(1);
    }

    [Fact]
    public void TextExpansionAndMapConditionsDoNotBorrowMutableVariables()
    {
        var vm = new EventVm();
        vm.Vars.Set(Gate, 42);
        var page = new MapEventPage
        {
            Conditions = [new PageCondition { Enabled = true, Variable = Magic.VarBase + Gate, Operator = 2, Value = 42 }]
        };
        var map = new MapRuntime(new MapDefinition { Events = { new MapEventDef { Id = 1, Pages = { page } } } });
        var inst = new Instance { Program = Register(vm, 38) };
        ulong version = vm.StateVersion;

        Assert.Equal("42", vm.Expand($@"\v[{Gate}]", inst));
        Assert.Equal(0, map.SelectPage(Assert.Single(map.Events), vm));
        Assert.False(vm.Vars.HasBorrowedGates);
        Assert.Equal(version, vm.StateVersion);
    }

    [Fact]
    public void SelfAndSystemWritesRefreshMapPagesWithoutAliasingCommonEventGates()
    {
        var vm = new EventVm();
        var program = Register(vm, 38);
        var scheduler = AutoEvents.FromPrograms(vm.Programs.Values);
        var page = new MapEventPage
        {
            Conditions =
            [
                new PageCondition { Enabled = true, Variable = Magic.SelfBase + Gate, Operator = 2, Value = 1 },
                new PageCondition { Enabled = true, Variable = Magic.SysBase + Gate, Operator = 2, Value = 1 }
            ]
        };
        var map = new MapRuntime(new MapDefinition { Events = { new MapEventDef { Id = 38, Pages = { page } } } });
        var state = Assert.Single(map.Events);
        scheduler.Sync(vm);
        vm.Vars.SetSys(Gate, 1);
        Assert.Equal(default, scheduler.Sync(vm));
        Assert.Null(map.SelectPage(state, vm));
        var inst = new Instance { Program = program };
        vm.StoreNum(inst, Magic.SelfBase + Gate, 1);
        state.SelfVars.CopyFrom(inst.Self);
        Assert.Equal(0, map.SelectPage(state, vm));
        Assert.Equal(default, scheduler.Sync(vm));
        Assert.Equal(3, scheduler.FullSyncCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PrimedPaintersReplayButNeverDuplicateWhileWaiting(bool live)
    {
        var vm = new EventVm();
        int[] painters = [216, 217, 339];
        foreach (int id in painters) Register(vm, id);
        Register(vm, 38);
        Register(vm, 506);
        var scheduler = AutoEvents.FromPrograms(vm.Programs.Values);
        scheduler.LoopVisualPainters = live;
        vm.Vars.Set(Gate, 1);
        scheduler.PrimeLatched(vm);
        Assert.Equal(painters, vm.Instances.Select(i => i.EventId));
        foreach (var instance in vm.Instances)
        {
            instance.Pc = instance.Program.Len;
            instance.Wait.WaitForFrames(1);
        }
        Assert.Equal(0, scheduler.Sync(vm).Started);
        Assert.Equal(0, scheduler.Sync(vm).Started);
        foreach (var instance in vm.Instances) instance.Wait.Clear();
        Assert.Equal(3, scheduler.Sync(vm).Started);
        vm.StepFrame();
        Assert.Equal(3, scheduler.Sync(vm).Started);
        Assert.Equal(painters, vm.Instances.Select(i => i.EventId));
        vm.StopAll();
        Assert.Equal(3, scheduler.Sync(vm).Started);
        Assert.Equal(0, scheduler.StartsFor(38));
        Assert.Equal(0, scheduler.StartsFor(506));
    }

    [Fact]
    public void FailedPainterSpawnsRetryAndLateParallelOrphansStop()
    {
        var vm = new EventVm();
        var program = Register(vm, 216);
        var scheduler = AutoEvents.FromPrograms(vm.Programs.Values);
        vm.Programs.Remove(216);
        vm.Vars.Set(Gate, 1);
        scheduler.Sync(vm);
        scheduler.Sync(vm);
        Assert.Equal(2, vm.RejectedSpawnCount);
        vm.RegisterProgram(program);
        Assert.Equal(1, scheduler.Sync(vm).Started);
        vm.Vars.Set(Gate, 0);
        Assert.Equal(1, scheduler.Sync(vm).Stopped);
        scheduler.Sync(vm);
        var orphan = vm.CreateInstance(216)!;
        scheduler.Sync(vm);
        orphan.IsParallel = true;
        Assert.Equal(1, scheduler.Sync(vm).Stopped);
        vm.RestoreInstance(new Instance { Id = 80, EventId = 216, Program = program, IsParallel = true });
        vm.RestoreInstance(new Instance { Id = 81, EventId = 216, Program = program, IsParallel = true });
        Assert.Equal(2, scheduler.Sync(vm).Stopped);
        Assert.Empty(vm.Instances);
    }

    [Fact]
    public void VmIdentityModeRebindAndEnablementInvalidateTheCache()
    {
        var first = new EventVm();
        var second = new EventVm();
        Register(first, 335);
        var program = Register(second, 335);
        first.Vars.Set(4, 1);
        second.Vars.Set(Gate, 1);
        Assert.Equal(first.StateVersion, second.StateVersion);
        var scheduler = AutoEvents.FromPrograms(first.Programs.Values);
        scheduler.Sync(first);
        Assert.Equal(1, scheduler.Sync(second).Started);
        second.StepFrame();
        Assert.Equal(default, scheduler.Sync(second));
        scheduler.LoopVisualPainters = true;
        Assert.Equal(1, scheduler.Sync(second).Started);
        scheduler.Enabled = false;
        second.Vars.Set(Gate, 0);
        Assert.Equal(1, scheduler.Sync(second).Running);
        scheduler.Enabled = true;
        Assert.Equal(1, scheduler.Sync(second).Stopped);
        scheduler.LoopVisualPainters = false;
        second.Vars.Set(Gate, 1);
        scheduler.PrimeLatched(second);
        second.RestoreInstance(new Instance { Id = 100, EventId = 335, Program = program, IsParallel = true });
        Assert.Equal(0, scheduler.Sync(second).Running);
        scheduler.RebindRunning(second);
        Assert.Equal(1, scheduler.Sync(second).Running);
    }

    private static string WriteMaps(string dir)
    {
        string path = Path.Combine(dir, "programs.json");
        File.WriteAllText(path, """
            { "common_events": [], "maps": [
                { "id": 1005, "file": "A.mps", "width": 5, "height": 5, "events": [] },
                { "id": 1006, "file": "B.mps", "width": 5, "height": 5, "events": [] }
            ] }
            """);
        return path;
    }

    [Fact]
    public void SavedMapsPreferArtifactIdsAndTeleportsPreferSystemRows()
    {
        string dir = CreateTempDir("saved_map");
        try
        {
            string slot = Path.Combine(dir, "save_01.json");
            var host = new TestVmSession { MapPathOverride = id => id == 1005 ? "MapData/B.mps" : "" };
            var session = new GameSession(host, new TestGameView(), WriteMaps(dir), slot);
            SaveCodec.Write(slot, new SaveState { MapId = 1005, MapFile = "A.mps" });
            Assert.True(session.LoadGameFrom(slot));
            Assert.Equal(1005, session.MapData?.Id);
            var snapshot = session.BuildSaveState()!;
            Assert.Equal("A.mps", snapshot.MapFile);
            session.QueueTeleport(-1, 1005, 1, 1, 0);
            session.AdvanceFrame();
            Assert.Equal(1006, session.MapData?.Id);
            Assert.True(session.RestoreAfterFailedLoad(snapshot));
            Assert.Equal(1005, session.MapData?.Id);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Theory]
    [InlineData(38, false)]
    [InlineData(71, true)]
    [InlineData(242, true)]
    public void NativeLoadRetainsThePendingEdgeAndDoesNotRepeatItAfterConsumption(int eventId, bool legacy)
    {
        string dir = CreateTempDir("native_gates");
        try
        {
            string data = WriteMaps(dir);
            string slot = Path.Combine(dir, "save_01.json");
            SaveCodec.Write(slot, new SaveState { MapId = 1006, MapFile = "B.mps" });

            (GameSession Session, EventVm Vm) Load()
            {
                var host = new TestVmSession();
                Register(host.Vm, eventId, command: Slot.Command(121, [Magic.VarBase + 4, 1, 0, 0x100]));
                var session = new GameSession(host, new TestGameView(), data, slot) { LegacyOracleCompatMode = legacy };
                Assert.True(session.LoadGameFrom(slot));
                return (session, host.Vm);
            }

            var (continuous, vm) = Load();
            vm.CreateInstance(Program.FromSlots(90, "set gate", [Slot.Command(121, [Magic.VarBase + Gate, 1, 0, 0])]));
            continuous.AdvanceFrame();
            // TestVmSession leaves VM stepping to the test after the scheduler has synced.
            vm.StepFrame();
            Assert.Equal(1, vm.Vars.Get(Gate));
            Assert.Equal(0, continuous.AutoEventStarts(eventId));
            Assert.True(continuous.SaveGameTo(slot));
            SaveState saved = Assert.IsType<SaveState>(SaveCodec.Read(slot));
            Assert.Null(saved.SourceFormat);
            Assert.Null(saved.OpaquePayloadBase64);
            Assert.Equal([eventId], saved.PendingAutoEvents);
            var (resumed, restored) = Load();
            Assert.Equal(0, resumed.AutoEventStarts(eventId));
            continuous.AdvanceFrame();
            vm.StepFrame();
            resumed.AdvanceFrame();
            restored.StepFrame();
            Assert.Equal(1, continuous.AutoEventStarts(eventId));
            Assert.Equal(1, resumed.AutoEventStarts(eventId));
            Assert.Equal(1, vm.Vars.Get(4));
            Assert.Equal(vm.Vars.Get(4), restored.Vars.Get(4));
            Assert.True(resumed.SaveGameTo(slot));
            Assert.DoesNotContain("pending_auto_events", File.ReadAllText(slot));
            var (consumed, after) = Load();
            consumed.AdvanceFrame();
            after.StepFrame();
            Assert.Equal(0, consumed.AutoEventStarts(eventId));
            Assert.Equal(1, after.Vars.Get(4));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void RestoringPendingEventsReplaysOnlyTheAlreadyLatchedHudPainter()
    {
        var vm = new EventVm();
        foreach (int id in new[] { 217, 216, 71, 38 }) Register(vm, id);
        var scheduler = AutoEvents.FromPrograms(vm.Programs.Values);
        scheduler.LoopVisualPainters = true;
        vm.Vars.Set(Gate, 1);
        scheduler.RestoreAfterLoad(vm, [217, 38]);

        Assert.Equal([38, 217], scheduler.SnapshotPendingAutoEvents(vm));
        Assert.Equal(216, Assert.Single(vm.Instances).EventId);
        Assert.Equal(2, scheduler.Sync(vm).Started);
        Assert.Null(scheduler.SnapshotPendingAutoEvents(vm));
        Assert.Equal(1, scheduler.StartsFor(38));
        Assert.Equal(1, scheduler.StartsFor(216));
        Assert.Equal(1, scheduler.StartsFor(217));
        Assert.Equal(0, scheduler.StartsFor(71));
    }

    [Theory]
    [InlineData("", 1)]
    [InlineData(SaveFormatIds.NativeJson, 1)]
    [InlineData(SaveFormatIds.HboxRmmv, 0)]
    public void OnlyNativeSavesCanRequestAPendingAutoEvent(string source, int expectedStarts)
    {
        string dir = CreateTempDir("pending_gates");
        try
        {
            string slot = Path.Combine(dir, "save_01.json");
            SaveCodec.Write(slot, new SaveState
            {
                MapId = 1006, MapFile = "B.mps", SourceFormat = source,
                Vars = [0, 0, 0, 1], PendingAutoEvents = [38],
            });
            var host = new TestVmSession();
            Register(host.Vm, 38);
            var session = new GameSession(host, new TestGameView(), WriteMaps(dir), slot);
            Assert.True(session.LoadGameFrom(slot));
            Assert.Equal(0, session.AutoEventStarts(38));
            session.AdvanceFrame();
            Assert.Equal(expectedStarts, session.AutoEventStarts(38));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData(SaveFormatIds.NativeJson)]
    [InlineData(SaveFormatIds.SteamWolf)]
    [InlineData(SaveFormatIds.DlsiteWolf)]
    [InlineData(SaveFormatIds.HboxRmmv)]
    [InlineData(SaveFormatIds.R24Wsv)]
    public void SavesWithoutNativeLatchesStaySuppressedUntilTheGateDrops(string? source)
    {
        string dir = CreateTempDir("legacy_gates");
        try
        {
            string data = WriteMaps(dir);
            string slot = Path.Combine(dir, "save_01.json");
            SaveCodec.Write(slot, new SaveState
            {
                MapId = 1006, MapFile = "B.mps", SourceFormat = source, Vars = [0, 0, 0, 1]
            });
            var host = new TestVmSession();
            Register(host.Vm, 71);
            var session = new GameSession(host, new TestGameView(), data, slot);
            Assert.True(session.LoadGameFrom(slot));
            session.AdvanceFrame();
            Assert.Equal(0, session.AutoEventStarts(71));
            Assert.True(session.SaveGameTo(slot));
            var next = new TestVmSession();
            Register(next.Vm, 71);
            session = new GameSession(next, new TestGameView(), data, slot);
            Assert.True(session.LoadGameFrom(slot));
            session.AdvanceFrame();
            Assert.Equal(0, session.AutoEventStarts(71));
            next.Vm.Vars.Set(Gate, 0);
            session.AdvanceFrame();
            next.Vm.Vars.Set(Gate, 1);
            session.AdvanceFrame();
            Assert.Equal(1, session.AutoEventStarts(71));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void LoadingAndTeleportingInvalidateEvenWithIdenticalGlobals()
    {
        string dir = CreateTempDir("map_gates");
        try
        {
            string dataPath = WriteMaps(dir);
            string slot = Path.Combine(dir, "save_01.json");
            SaveCodec.Write(slot, new SaveState { MapId = 1005, MapFile = "A.mps", Vars = [0, 0, 0, 1] });
            var host = new TestVmSession();
            Register(host.Vm, 216);
            Register(host.Vm, 38);
            var session = new GameSession(host, new TestGameView(), dataPath, slot);
            Assert.True(session.LoadGameFrom(slot));
            Assert.Equal(1, session.AutoEventStarts(216));
            ulong version = host.Vm.StateVersion;
            Assert.True(session.LoadGameFrom(slot));
            Assert.True(host.Vm.StateVersion > version);
            Assert.Equal(2, session.AutoEventStarts(216));
            version = host.Vm.StateVersion;
            session.QueueTeleport(-1, 1006, 1, 1, 0);
            session.AdvanceFrame();
            Assert.Equal(1006, session.MapData?.Id);
            Assert.True(host.Vm.StateVersion > version);
            session.AdvanceFrame();
            Assert.Equal(3, session.AutoEventStarts(216));
            Assert.Equal(0, session.AutoEventStarts(38));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void BattleGaugeConsumesExactlyOneDrawPerActualStart()
    {
        var vm = new EventVm();
        vm.Rng.SetEventSeed(1);
        Register(vm, 240, command: Slot.Command(121, [Magic.SelfBase, 0, 100, 0x6000]));
        var scheduler = AutoEvents.FromPrograms(vm.Programs.Values);
        vm.Vars.Set(Gate, 1);
        scheduler.PrimeLatched(vm);
        for (int i = 0; i < 3; i++)
        {
            scheduler.Sync(vm);
            vm.StepFrame();
        }
        Assert.Equal(0UL, vm.Rng.Draws);
        vm.Vars.Set(Gate, 0);
        scheduler.Sync(vm);
        vm.Vars.Set(Gate, 1);
        var expected = WolfRng.FromEventSeed(1);
        for (int i = 0; i < 6; i++)
        {
            scheduler.LoopVisualPainters = i >= 3;
            bool shouldStart = i == 0 || i >= 3;
            Assert.Equal(shouldStart ? 1 : 0, scheduler.Sync(vm).Started);
            Assert.Equal(0, scheduler.Sync(vm).Started);
            vm.StepFrame();
            if (shouldStart) expected.Range(0, 100);
            Assert.Equal(expected.EventState, vm.Rng.EventState);
            Assert.Equal(expected.Draws, vm.Rng.Draws);
        }
        Assert.Equal(4, scheduler.StartsFor(240));
    }

    [Fact]
    public void OverlappingPainterInstancesMatchEagerCopiesAcrossFrames()
    {
        const int id = 216;
        static (EventVm Vm, AutoEvents Scheduler) Create(bool eager)
        {
            var vm = new EventVm();
            var program = Program.FromSlots(id, "painter",
            [
                Slot.Command(121, [Magic.SelfBase, 1, 0, 0x100]),
                Slot.Command(122, [Magic.SelfBase, 0x100], ["!"]),
                Slot.Command(121, [Magic.VarBase + 4, Magic.SelfBase, 0, 0]),
                Slot.Command(122, [Magic.StrBase, 1, Magic.SelfBase]),
            ]);
            program.RunCondition = 2;
            program.ConditionOperator = 2;
            program.ConditionVariable = Magic.VarBase + Gate;
            program.ConditionValue = 1;
            vm.RegisterProgram(program);
            vm.Vars.Set(Gate, 1);
            vm.CommonSelf[id] = new SelfVars();
            vm.CommonSelf[id].Restore([1], ["a"]);
            if (eager)
                vm.OnInstanceFinished = inst => CopyDense(inst.Self, vm.CommonSelf[id]);
            return (vm, AutoEvents.FromPrograms(vm.Programs.Values));
        }

        static void CopyDense(SelfVars from, SelfVars to) =>
            to.Restore(from.SnapshotNums(), from.SnapshotStrings());

        static AutoSyncReport Advance(EventVm vm, AutoEvents scheduler, int tick, bool eager)
        {
            var report = scheduler.Sync(vm);
            if (eager && report.Started != 0) CopyDense(vm.CommonSelf[id], vm.Instances[^1].Self);
            if (tick % 6 == 0)
            {
                var delayed = vm.CreateInstance(id)!;
                if (eager) CopyDense(vm.CommonSelf[id], delayed.Self);
                delayed.Wait.WaitForFrames(3);
                ulong version = vm.StateVersion;
                vm.StoreNum(delayed, Magic.SelfBase, delayed.Self.Get(0));
                Assert.Equal(version, vm.StateVersion);
                vm.StoreNum(delayed, Magic.SelfBase, 100 + tick);
                Assert.Equal(version + 1, vm.StateVersion);
                vm.StoreStr(delayed, Magic.SelfBase, "b");
            }
            vm.StepFrame();
            return report;
        }

        var (actual, scheduler) = Create(false);
        var (expected, reference) = Create(true);
        for (int tick = 0; tick < 60; tick++)
        {
            Assert.Equal(Advance(expected, reference, tick, true), Advance(actual, scheduler, tick, false));
            Assert.Equal(expected.StateVersion, actual.StateVersion);
            Assert.Equal(reference.FullSyncCount, scheduler.FullSyncCount);
            Assert.Equal(expected.Vars.Get(4), actual.Vars.Get(4));
            Assert.Equal(expected.Vars.GetStr(0), actual.Vars.GetStr(0));
            Assert.True(expected.CommonSelf[id].NumsSpan.SequenceEqual(actual.CommonSelf[id].NumsSpan));
            Assert.True(expected.CommonSelf[id].StringsSpan.SequenceEqual(actual.CommonSelf[id].StringsSpan));
            Assert.Equal(expected.CommonSelf[id].TotalStringChars, actual.CommonSelf[id].TotalStringChars);
            Assert.Equal(expected.Instances.Select(i => (i.Id, i.Pc, i.Wait.Frames, i.Self.Get(0), i.Self.GetStr(0))),
                actual.Instances.Select(i => (i.Id, i.Pc, i.Wait.Frames, i.Self.Get(0), i.Self.GetStr(0))));
            if (tick == 0)
            {
                Assert.Equal(2, actual.Vars.Get(4));
                Assert.Equal("a!", actual.Vars.GetStr(0));
                var waiting = Assert.Single(actual.Instances);
                Assert.Equal(100, waiting.Self.Get(0));
                Assert.Equal("b", waiting.Self.GetStr(0));
            }
        }
        Assert.True(scheduler.StartsFor(id) > 10);
    }

    [Fact]
    public void CachedSequenceMatchesForcedScansAcrossLoadsAndModeChanges()
    {
        int[] ids = [38, 216, 217, 240, 242, 243, 339, 404, 506];
        EventVm CreateVm()
        {
            var vm = new EventVm();
            vm.Rng.SetEventSeed(123);
            foreach (int id in ids)
                Register(vm, id, id is 242 or 243 ? 350 : Gate, id == 243 ? 2 : 1,
                    id == 240 ? Slot.Command(121, [Magic.SelfBase, 1, 999, 0x6000]) : Slot.Command(180, [2]));
            return vm;
        }

        var cached = CreateVm();
        var reference = CreateVm();
        var fast = AutoEvents.FromPrograms(cached.Programs.Values);
        var full = AutoEvents.FromPrograms(reference.Programs.Values);
        for (int tick = 0; tick < 180; tick++)
        {
            void Prepare(EventVm vm, AutoEvents scheduler)
            {
                scheduler.LoopVisualPainters = tick % 40 >= 20;
                vm.Vars.Set(Gate, tick / 9 % 2);
                vm.Vars.Set(350, tick / 7 % 3);
                vm.Vars.Set(62, tick / 11 % 2);
                if (tick % 17 == 0)
                {
                    vm.StopAll();
                    vm.Vars.Restore(vm.Vars.SnapshotNums(), null, null, null);
                    scheduler.PrimeLatched(vm);
                }
                if (tick % 13 == 0) vm.StopCommonEvents(216);
                if (tick % 29 == 0) vm.CreateInstance(506)!.IsParallel = true;
            }

            Prepare(cached, fast);
            Prepare(reference, full);
            for (int pass = 0; pass < 3; pass++)
            {
                reference.InvalidateAutoEvents();
                Assert.Equal(full.Sync(reference), fast.Sync(cached));
                Assert.Equal(reference.Instances.Select(i => (i.Id, i.EventId, i.Pc, i.Wait.Kind, i.IsParallel)),
                    cached.Instances.Select(i => (i.Id, i.EventId, i.Pc, i.Wait.Kind, i.IsParallel)));
                foreach (int id in ids)
                {
                    Assert.Equal(full.StartsFor(id), fast.StartsFor(id));
                    Assert.Equal(full.IsRunning(reference, id), fast.IsRunning(cached, id));
                }
            }
            cached.StepFrame();
            reference.StepFrame();
            Assert.Equal(reference.Rng.EventState, cached.Rng.EventState);
            Assert.Equal(reference.Rng.Draws, cached.Rng.Draws);
        }
        Assert.True(fast.FullSyncCount < full.FullSyncCount);
    }

    [Fact]
    public void PackedBridgeUsesSameWritersAsLegacyQueriesAndOnlyOneStep()
    {
        string dir = Path.Combine(FindGodotRoot(), "presentation");
        string session = File.ReadAllText(Path.Combine(dir, "GameSessionController.cs"));
        string vm = File.ReadAllText(Path.Combine(dir, "VmController.PackedBridge.cs"));
        int start = session.IndexOf("public int[] StepFramePacked(", StringComparison.Ordinal);
        int end = session.IndexOf("public int[] EndFrameSessionPacked()", StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        string step = session[start..end];
        Assert.Contains("_stepFramePacked = new int[16]", session);
        Assert.DoesNotContain("new int[", step);
        Assert.DoesNotContain("CompactManagedHeap(", step);
        Assert.DoesNotContain("TrimManagedMemory(", step);
        Assert.Equal(2, step.Split("AdvanceFrame();").Length);
        int begin = step.IndexOf("BeginFrameInputWithKeyStatePacked(", StringComparison.Ordinal);
        int advance = step.IndexOf("AdvanceFrame();", StringComparison.Ordinal);
        int query = step.IndexOf("WriteEndFrameQuery(_stepFramePacked)", StringComparison.Ordinal);
        int summary = step.IndexOf("WriteEndFrameSession(_stepFramePacked.AsSpan(10))", StringComparison.Ordinal);
        Assert.True(begin >= 0 && begin < advance && advance < query && query < summary);
        Assert.Contains("return _stepFramePacked;", step);
        Assert.Contains("WriteEndFrameQuery(_endFramePacked)", vm);
        Assert.Contains("WriteEndFrameSession(_endFrameSessionPacked)", session);
    }

    [Theory]
    [InlineData("==", "8")]
    [InlineData("!=", "5")]
    public void ProjectSelectsOneGcConservationLevelPerPlatform(string comparison, string level)
    {
        var project = XDocument.Load(Path.Combine(FindGodotRoot(), "Lwsmf.csproj"));
        var options = project.Descendants("RuntimeHostConfigurationOption")
            .Where(o => (string?)o.Attribute("Include") == "System.GC.ConserveMemory");
        var option = Assert.Single(options, o =>
            (string?)o.Parent?.Attribute("Condition") == $"'$(GodotTargetPlatform)' {comparison} 'android'");
        Assert.Equal(level, (string?)option.Attribute("Value"));
    }
}
