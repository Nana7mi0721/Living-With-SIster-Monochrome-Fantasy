using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;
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

    private static byte[] BuildDeltaBlob(
        string basePath,
        ushort canvasW,
        ushort canvasH,
        ushort patchX,
        ushort patchY,
        ushort patchW,
        ushort patchH,
        uint baseCrc32,
        byte[] patchBytes,
        byte mode = WolfDeltaHeader.ModeRectPatchOverBase,
        byte flags = 0)
    {
        byte[] pathBytes = Encoding.UTF8.GetBytes(basePath);
        byte[] blob = new byte[WolfDeltaHeader.HeaderSize + pathBytes.Length + patchBytes.Length];
        WolfDeltaHeader.Magic.CopyTo(blob);
        blob[8] = mode;
        blob[9] = flags;
        BinaryPrimitives.WriteUInt16LittleEndian(blob.AsSpan(10, 2), (ushort)pathBytes.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(blob.AsSpan(12, 2), canvasW);
        BinaryPrimitives.WriteUInt16LittleEndian(blob.AsSpan(14, 2), canvasH);
        BinaryPrimitives.WriteUInt16LittleEndian(blob.AsSpan(16, 2), patchX);
        BinaryPrimitives.WriteUInt16LittleEndian(blob.AsSpan(18, 2), patchY);
        BinaryPrimitives.WriteUInt16LittleEndian(blob.AsSpan(20, 2), patchW);
        BinaryPrimitives.WriteUInt16LittleEndian(blob.AsSpan(22, 2), patchH);
        BinaryPrimitives.WriteUInt32LittleEndian(blob.AsSpan(24, 4), baseCrc32);
        pathBytes.CopyTo(blob, WolfDeltaHeader.HeaderSize);
        patchBytes.CopyTo(blob, WolfDeltaHeader.HeaderSize + pathBytes.Length);
        return blob;
    }

    [Fact]
    public void WolfDeltaHeader_ParsesValidAndRejectsMalformedPayloads()
    {
        byte[] dummyPatch = [0x52, 0x49, 0x46, 0x46, 0x00, 0x00, 0x00, 0x00, 0x57, 0x45, 0x42, 0x50];
        byte[] valid = BuildDeltaBlob("cg/base_01.png", 1024, 576, 100, 50, 200, 120, 0x1234ABCDu, dummyPatch);
        Assert.True(WolfDeltaHeader.HasMagic(valid));
        Assert.True(WolfDeltaHeader.TryParse(valid, out WolfDeltaHeader parsed, out string err), err);
        Assert.Equal("cg/base_01.png", parsed.BasePath);
        Assert.Equal((ushort)1024, parsed.CanvasWidth);
        Assert.Equal((ushort)576, parsed.CanvasHeight);
        Assert.Equal((ushort)100, parsed.PatchX);
        Assert.Equal((ushort)50, parsed.PatchY);
        Assert.Equal((ushort)200, parsed.PatchWidth);
        Assert.Equal((ushort)120, parsed.PatchHeight);
        Assert.Equal(0x1234ABCDu, parsed.BaseCrc32);
        Assert.Equal(WolfDeltaHeader.HeaderSize + Encoding.UTF8.GetByteCount("cg/base_01.png"), parsed.PatchOffset);

        // Truncated header
        Assert.False(WolfDeltaHeader.TryParse(valid.AsSpan(0, 20), out _, out _));

        // Mode 2 (masked sparse) and Mode 3 (ZigZag residual) are valid.
        byte[] mode2 = BuildDeltaBlob("cg/base_01.png", 100, 100, 0, 0, 10, 10, 1u, dummyPatch, mode: WolfDeltaHeader.ModeMaskedPatchOverBase);
        Assert.True(WolfDeltaHeader.TryParse(mode2, out WolfDeltaHeader parsedM2, out err), err);
        Assert.Equal(WolfDeltaHeader.ModeMaskedPatchOverBase, parsedM2.Mode);
        byte[] mode3 = BuildDeltaBlob("cg/base_01.png", 100, 100, 0, 0, 10, 10, 1u, dummyPatch, mode: WolfDeltaHeader.ModeResidualPatchOverBase);
        Assert.True(WolfDeltaHeader.TryParse(mode3, out WolfDeltaHeader parsedM3, out err), err);
        Assert.Equal(WolfDeltaHeader.ModeResidualPatchOverBase, parsedM3.Mode);

        // Unsupported mode and flags
        byte[] badMode0 = BuildDeltaBlob("cg/base_01.png", 100, 100, 0, 0, 10, 10, 1u, dummyPatch, mode: 0);
        Assert.False(WolfDeltaHeader.TryParse(badMode0, out _, out _));
        byte[] badMode4 = BuildDeltaBlob("cg/base_01.png", 100, 100, 0, 0, 10, 10, 1u, dummyPatch, mode: 4);
        Assert.False(WolfDeltaHeader.TryParse(badMode4, out _, out _));
        byte[] badFlags = BuildDeltaBlob("cg/base_01.png", 100, 100, 0, 0, 10, 10, 1u, dummyPatch, flags: 1);
        Assert.False(WolfDeltaHeader.TryParse(badFlags, out _, out _));

        // Out-of-bounds patch rect
        byte[] oob = BuildDeltaBlob("cg/base_01.png", 100, 100, 90, 0, 11, 10, 1u, dummyPatch);
        Assert.False(WolfDeltaHeader.TryParse(oob, out _, out _));

        // Zero-dimension patch or canvas
        byte[] zeroW = BuildDeltaBlob("cg/base_01.png", 100, 100, 0, 0, 0, 10, 1u, dummyPatch);
        Assert.False(WolfDeltaHeader.TryParse(zeroW, out _, out _));

        // Path traversal / invalid base path
        byte[] traversal = BuildDeltaBlob("../secret.png", 100, 100, 0, 0, 10, 10, 1u, dummyPatch);
        Assert.False(WolfDeltaHeader.TryParse(traversal, out _, out _));

        // Empty patch payload
        byte[] emptyPatch = BuildDeltaBlob("cg/base_01.png", 100, 100, 0, 0, 10, 10, 1u, []);
        Assert.False(WolfDeltaHeader.TryParse(emptyPatch, out _, out _));

        // Nested WOLFDLT2 magic inside patch
        byte[] nested = BuildDeltaBlob("cg/base_01.png", 100, 100, 0, 0, 10, 10, 1u, valid);
        Assert.False(WolfDeltaHeader.TryParse(nested, out _, out _));
    }
}
