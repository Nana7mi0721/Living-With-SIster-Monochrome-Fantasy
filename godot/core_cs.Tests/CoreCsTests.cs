using System;
using System.Collections.Generic;
using System.IO;
using Lwsmf.Core;
using Xunit;

namespace Lwsmf.Core.Tests;

public sealed class CoreCsTests
{
    private sealed class KeyHost : NullHost
    {
        public uint Held;

        public override int KeyCode(uint mask) => KeyCodes.Code(Held);
    }

    [Fact]
    public void RelativeCommonCalls_ResolveAgainstCaller()
    {
        // 600094 is absolute CE94 for legacy oracle traces, but caller-relative 264 in live mode.
        Assert.Equal(94, EventVm.ResolveCallTarget(600_094, 270));
        Assert.Equal(264, EventVm.ResolveCallTarget(600_094, 270, relative600: true));
        Assert.Equal(268, EventVm.ResolveCallTarget(600_104, 264, relative600: true));

        var child = Program.FromSlots(264, "RelativeChild", new List<Slot>
        {
            Slot.Command(121, [2_000_000, 264, 0, 0x0004]),
            Slot.Command(172)
        });
        var caller = Program.FromSlots(270, "RelativeCaller", new List<Slot>
        {
            Slot.Command(210, [600_094, 0]),
            Slot.Command(172)
        });

        var vm = new EventVm { RelativeCommonCalls = true };
        vm.RegisterProgram(child);
        vm.RegisterProgram(caller);
        vm.CreateInstance(270);
        vm.StepFrame();
        vm.StepFrame();
        Assert.Equal(264, vm.Vars.Get(0));
    }

    [Fact]
    public void ResumeOnChildReturn_CompletesZeroWaitChildrenInSameFrame()
    {
        var childA = Program.FromSlots(91, "ChildA", new List<Slot>
        {
            Slot.Command(121, [2_000_000, 1, 0, 0x0004])
        });
        var childB = Program.FromSlots(92, "ChildB", new List<Slot>
        {
            Slot.Command(121, [2_000_000, 2, 0, 0x0004])
        });
        var parent = Program.FromSlots(90, "Parent", new List<Slot>
        {
            Slot.Command(210, [500_091, 0]),
            Slot.Command(210, [500_092, 0]),
            Slot.Command(121, [2_000_001, 9, 0, 0x0004])
        });

        var legacy = new EventVm();
        legacy.RegisterProgram(childA);
        legacy.RegisterProgram(childB);
        legacy.RegisterProgram(parent);
        legacy.CreateInstance(90);
        legacy.StepFrame();
        Assert.Equal(1, legacy.Vars.Get(0));
        Assert.Equal(0, legacy.Vars.Get(1));

        var live = new EventVm { ResumeOnChildReturn = true };
        live.RegisterProgram(childA);
        live.RegisterProgram(childB);
        live.RegisterProgram(parent);
        live.CreateInstance(90);
        live.StepFrame();
        Assert.Equal(2, live.Vars.Get(0));
        Assert.Equal(9, live.Vars.Get(1));
        Assert.Empty(live.Instances);
    }

    [Fact]
    public void BlockOnKeyWait_RequiresReleaseThenFreshPress()
    {
        var host = new KeyHost { Held = KeyCodes.Ok };
        var vm = new EventVm { Host = host, BlockOnKeyWait = true };
        vm.RegisterProgram(Program.FromSlots(117, "Blocking123", new List<Slot>
        {
            Slot.Command(123, [2_000_060, 145]),
            Slot.Command(121, [2_000_061, 99, 0, 0x0000]),
            Slot.Command(172)
        }));
        var inst = vm.CreateInstance(117)!;

        vm.StepFrame();
        Assert.Equal(WaitStateKind.KeyInput, inst.Wait.Kind);
        Assert.True(inst.Wait.KeyRequireRelease);
        Assert.Equal(0, vm.Vars.Get(61));

        host.Held = 0;
        vm.StepFrame();
        Assert.Equal(WaitStateKind.KeyInput, inst.Wait.Kind);
        Assert.False(inst.Wait.KeyRequireRelease);

        host.Held = KeyCodes.Ok;
        vm.StepFrame();
        Assert.Equal(KeyCodes.CodeOk, vm.Vars.Get(60));
        Assert.Equal(99, vm.Vars.Get(61));
    }

    [Fact]
    public void WolfRng_MatchesRetailVectors()
    {
        var rng = new WolfRng(1);
        ushort[] expected = [41, 18467, 6334, 26500, 19169, 15724, 11478, 29358];
        foreach (ushort value in expected)
        {
            Assert.Equal(value, rng.NextRaw());
        }

        var eventRng = WolfRng.FromEventSeed(1);
        uint[] expectedEvent =
        [
            16_807,
            282_475_249,
            1_622_650_073,
            984_943_658,
            1_144_108_930,
            470_211_272,
            101_027_544,
            1_457_850_878
        ];
        foreach (uint value in expectedEvent)
        {
            Assert.Equal(value, eventRng.NextEventDraw());
        }
    }

    [Fact]
    public void PlayTime_SecondsFramesRoundTrip()
    {
        Assert.Equal(18_582U * 60U, LegacySaveImporter.PlayFramesFromSeconds(18_582));
        Assert.Equal(18_582U, LegacySaveExporter.PlaySecondsFromFrames(18_582U * 60U));
        Assert.Equal(uint.MaxValue, LegacySaveImporter.PlayFramesFromSeconds(uint.MaxValue));
    }

    [Fact]
    public void SaveCodec_AtomicWriteLeavesNoTempFiles()
    {
        string dir = Path.Combine(Path.GetTempPath(), "lwsmf-core-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string path = Path.Combine(dir, "save_01.json");
            SaveCodec.Write(path, new SaveState
            {
                MapId = 1005,
                LeaderX = 12,
                LeaderY = 34,
                PlayFrames = 3600
            });
            SaveState? loaded = SaveCodec.Read(path);
            Assert.NotNull(loaded);
            Assert.Equal(1005, loaded!.MapId);
            Assert.Equal(12, loaded.LeaderX);
            Assert.Equal(34, loaded.LeaderY);
            Assert.Equal(3600L, loaded.PlayFrames);
            Assert.Empty(Directory.GetFiles(dir, "*.tmp"));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    [Fact]
    public void AuthFailureTracker_LocksPerClientAndGlobally()
    {
        long now = 1_000;
        var tracker = new AuthFailureTracker(perClientThreshold: 3, globalThreshold: 5, lockoutMs: 10_000, nowMs: () => now);
        Assert.False(tracker.RegisterFailure("10.0.0.1").Locked);
        Assert.False(tracker.RegisterFailure("10.0.0.1").Locked);
        AuthFailureResult locked = tracker.RegisterFailure("10.0.0.1");
        Assert.True(locked.Locked);
        Assert.Equal(10_000, locked.RetryAfterMs);
        Assert.True(tracker.IsLocked("10.0.0.1"));
        Assert.False(tracker.IsLocked("10.0.0.2"));

        now += 10_001;
        Assert.False(tracker.IsLocked("10.0.0.1"));

        tracker.RegisterFailure("10.0.0.2");
        tracker.RegisterFailure("10.0.0.3");
        tracker.RegisterFailure("10.0.0.4");
        tracker.RegisterFailure("10.0.0.5");
        Assert.True(tracker.RegisterFailure("10.0.0.6").Locked);
        Assert.True(tracker.IsLocked("10.0.0.7"));

        tracker.Reset("10.0.0.1");
        Assert.False(tracker.IsLocked("10.0.0.7"));
    }
}
