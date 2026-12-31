using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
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
    public void TextExpander_LiteralsReuseInputWithoutAllocating()
    {
        var vm = new EventVm();
        var inst = vm.CreateInstance(Program.FromSlots(1, "Picture", []))!;
        string text = new string('a', 64);
        Assert.Null(TextExpander.Expand(null!, inst, vm.Vars));
        Assert.Same(string.Empty, TextExpander.Expand(string.Empty, inst, vm.Vars));
        Assert.Same(text, TextExpander.Expand(text, inst, vm.Vars));

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++)
            TextExpander.Expand(text, inst, vm.Vars);
        Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    [Fact]
    public void TextExpander_TruncatesOversizedInputBeforeExpandingEscapes()
    {
        var vm = new EventVm();
        var inst = vm.CreateInstance(Program.FromSlots(1, "Picture", []))!;
        string limit = new string('x', TextExpander.MaxExpandedChars);
        Assert.Same(limit, TextExpander.Expand(limit, inst, vm.Vars));
        Assert.Equal(limit, TextExpander.Expand(limit + "y", inst, vm.Vars));
        string escaped = @"\v[1]" + limit;
        Assert.Equal(escaped[..TextExpander.MaxExpandedChars], TextExpander.Expand(escaped, inst, vm.Vars));
    }

    [Fact]
    public void TextExpander_ExpandsVariablesAndNestedDatabaseCoordinates()
    {
        var vm = new EventVm();
        var inst = vm.CreateInstance(Program.FromSlots(1, "Picture", []))!;
        vm.Vars.Set(1, 42);
        Assert.Equal("image_42", TextExpander.Expand(@"image_\v[1]", inst, vm.Vars));
        Assert.Equal("2/3/42/5", TextExpander.Expand(@"\udb[3:\v[1]:5]", inst, vm.Vars,
            static (kind, type, row, column) => $"{kind}/{type}/{row}/{column}"));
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
    public void SaveCodec_BackupRotationAndCorruptMainFallback()
    {
        string dir = Path.Combine(Path.GetTempPath(), "lwsmf-bak-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string path = Path.Combine(dir, "save_01.json");
            SaveCodec.Write(path, new SaveState { MapId = 1005, LeaderX = 10, LeaderY = 20, PlayFrames = 600 });
            SaveCodec.Write(path, new SaveState { MapId = 1005, LeaderX = 30, LeaderY = 40, PlayFrames = 1200 });

            Assert.True(File.Exists(path + ".bak"));
            SaveReadResult mainRead = SaveCodec.ReadWithSource(path);
            Assert.True(mainRead.Ok);
            Assert.Equal(SaveSlotSource.Main, mainRead.Source);
            Assert.Equal(30, mainRead.State!.LeaderX);

            // Corrupt main file: ReadWithSource must automatically fall back to .bak.
            File.WriteAllText(path, "{truncated-corrupt-json");
            SaveReadResult fallbackRead = SaveCodec.ReadWithSource(path);
            Assert.True(fallbackRead.Ok);
            Assert.Equal(SaveSlotSource.Backup, fallbackRead.Source);
            Assert.Equal(10, fallbackRead.State!.LeaderX);

            // Writing a new valid save over a corrupt main file must NOT overwrite the valid .bak with garbage.
            SaveCodec.Write(path, new SaveState { MapId = 1005, LeaderX = 50, LeaderY = 60, PlayFrames = 1800 });
            SaveState? bakAfter = SaveCodec.FromJson(File.ReadAllText(path + ".bak"));
            Assert.NotNull(bakAfter);
            Assert.Equal(10, bakAfter!.LeaderX);

            // Lone .bak (missing main) still recovers via backup fallback.
            File.Delete(path);
            SaveReadResult loneBak = SaveCodec.ReadWithSource(path);
            Assert.True(loneBak.Ok);
            Assert.Equal(SaveSlotSource.Backup, loneBak.Source);
            Assert.Equal(10, loneBak.State!.LeaderX);

            // SaveBatchTransaction rollback restores prior targets and leaves no staging artifacts.
            SaveCodec.Write(path, new SaveState { MapId = 1005, LeaderX = 70, LeaderY = 80, PlayFrames = 2400 });
            string sysPath = Path.Combine(dir, "System.json");
            SaveCodec.Write(sysPath, new SaveState { MapId = 0, PlayFrames = 100 });
            var tx = new SaveBatchTransaction();
            tx.StageSave(path, new SaveState { MapId = 1005, LeaderX = 99, LeaderY = 99, PlayFrames = 3000 });
            tx.StageSave(sysPath, new SaveState { MapId = 0, PlayFrames = 200 });
            Assert.Throws<IOException>(() =>
                tx.Commit(onBeforeCommit: target =>
                {
                    if (string.Equals(Path.GetFileName(target), "System.json", StringComparison.OrdinalIgnoreCase))
                        throw new IOException("simulated mid-commit power loss");
                }));
            Assert.Equal(70, SaveCodec.Read(path)!.LeaderX);
            Assert.Equal(100L, SaveCodec.Read(sysPath)!.PlayFrames);
            Assert.Empty(Directory.GetFiles(dir, "*.tmp"));
            Assert.Empty(Directory.GetFiles(dir, "*.stage.*"));
            Assert.Empty(Directory.GetFiles(dir, "*.txbak.*"));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    [Fact]
    public void AuthFailureTracker_LocksPerClientWithBackoffAndThrottlesGlobalBurstWithoutLockingInnocentClient()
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

        // Exponential backoff doubles lockout duration on repeat offenses.
        now += 10_001;
        Assert.False(tracker.IsLocked("10.0.0.1"));
        tracker.RegisterFailure("10.0.0.1");
        tracker.RegisterFailure("10.0.0.1");
        AuthFailureResult secondLock = tracker.RegisterFailure("10.0.0.1");
        Assert.True(secondLock.Locked);
        Assert.Equal(20_000, secondLock.RetryAfterMs);

        // Global high-threshold burst throttles failing requests without hard-locking an unrelated innocent client.
        tracker.RegisterFailure("10.0.0.2");
        tracker.RegisterFailure("10.0.0.3");
        tracker.RegisterFailure("10.0.0.4");
        tracker.RegisterFailure("10.0.0.5");
        AuthFailureResult burst = tracker.RegisterFailure("10.0.0.6");
        Assert.True(burst.Locked);
        Assert.Equal(AuthFailureTracker.GlobalThrottleMs, burst.RetryAfterMs);
        Assert.False(tracker.IsLocked("10.0.0.7"));

        tracker.Reset("10.0.0.1");
        Assert.False(tracker.IsLocked("10.0.0.1"));
        tracker.Clear();
        Assert.Equal(0, tracker.GlobalFailureCount);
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

    private static string CreateTempTestDir(string prefix)
    {
        string dir = Path.Combine(Path.GetTempPath(), $"lwsmf_{prefix}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void WriteZip(string zipPath, params (string EntryName, byte[] Data)[] entries)
    {
        using var fs = new FileStream(zipPath, FileMode.Create, FileAccess.Write, FileShare.None);
        using var archive = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: false);
        foreach ((string name, byte[] data) in entries)
        {
            ZipArchiveEntry entry = archive.CreateEntry(name, CompressionLevel.NoCompression);
            using Stream s = entry.Open();
            s.Write(data, 0, data.Length);
        }
    }

    private static byte[] BuildCraftedOversizedZip(string entryName, uint fakeUncompressedSize)
    {
        byte[] nameBytes = Encoding.UTF8.GetBytes(entryName);
        byte[] body = [1, 2, 3, 4];
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

        // Local file header
        bw.Write(0x04034B50u);
        bw.Write((ushort)20);
        bw.Write((ushort)0);
        bw.Write((ushort)0); // stored
        bw.Write((ushort)0);
        bw.Write((ushort)0);
        bw.Write(0u);
        bw.Write((uint)body.Length);
        bw.Write(fakeUncompressedSize);
        bw.Write((ushort)nameBytes.Length);
        bw.Write((ushort)0);
        bw.Write(nameBytes);
        bw.Write(body);

        uint cdOffset = (uint)ms.Position;
        // Central directory header
        bw.Write(0x02014B50u);
        bw.Write((ushort)20);
        bw.Write((ushort)20);
        bw.Write((ushort)0);
        bw.Write((ushort)0);
        bw.Write((ushort)0);
        bw.Write((ushort)0);
        bw.Write(0u);
        bw.Write((uint)body.Length);
        bw.Write(fakeUncompressedSize);
        bw.Write((ushort)nameBytes.Length);
        bw.Write((ushort)0);
        bw.Write((ushort)0);
        bw.Write((ushort)0);
        bw.Write((ushort)0);
        bw.Write(0u);
        bw.Write(0u);
        bw.Write(nameBytes);

        uint cdSize = (uint)ms.Position - cdOffset;
        // EOCD
        bw.Write(0x06054B50u);
        bw.Write((ushort)0);
        bw.Write((ushort)0);
        bw.Write((ushort)1);
        bw.Write((ushort)1);
        bw.Write(cdSize);
        bw.Write(cdOffset);
        bw.Write((ushort)0);
        bw.Flush();
        return ms.ToArray();
    }

    [Fact]
    public void ModConfigStore_AotJsonRoundtrip_SyncAndSafeBootMarker()
    {
        string modsDir = CreateTempTestDir("modcfg");
        try
        {
            Directory.CreateDirectory(Path.Combine(modsDir, "loose_mod"));
            WriteZip(Path.Combine(modsDir, "daseson.zip"), ("data/Picture/title01.png", [0x89, 0x50, 0x4E, 0x47]));

            var cfg = new ModConfigFileDto
            {
                SchemaVersion = ModConfigStore.CurrentSchemaVersion,
                Mods = new List<ModEntryDto>
                {
                    new()
                    {
                        Id = "daseson",
                        Name = "Daseson Color",
                        SourcePath = "daseson.zip",
                        Enabled = true,
                        Order = 20,
                        IgnoreScripts = true,
                    },
                    new()
                    {
                        Id = "loose",
                        Name = "Loose Pack",
                        SourcePath = "loose_mod",
                        Enabled = false,
                        Order = 10,
                        IgnoreScripts = false,
                    },
                    new()
                    {
                        Id = "evil",
                        Name = "Traversal",
                        SourcePath = "../escape.zip",
                        Enabled = true,
                        Order = 99,
                    },
                },
            };

            ModConfigStore.Save(modsDir, cfg);
            ModConfigFileDto loaded = ModConfigStore.Load(modsDir);
            Assert.Equal(2, loaded.Mods.Count);
            Assert.Equal("daseson", loaded.Mods[0].Id);
            Assert.Equal("Daseson Color", loaded.Mods[0].Name);
            Assert.True(loaded.Mods[0].Enabled);
            Assert.True(loaded.Mods[0].IgnoreScripts);
            Assert.Equal(2, loaded.Mods[0].Order);
            Assert.Equal("loose", loaded.Mods[1].Id);
            Assert.False(loaded.Mods[1].Enabled);
            Assert.Equal(1, loaded.Mods[1].Order);

            // Adding a new mod folder on disk is discovered without clobbering existing entries.
            Directory.CreateDirectory(Path.Combine(modsDir, "extra_mod"));
            ModConfigFileDto synced = ModConfigStore.SyncWithDirectory(modsDir);
            Assert.Equal(3, synced.Mods.Count);
            Assert.Equal("daseson.zip", synced.Mods[0].SourcePath);
            Assert.Equal("loose_mod", synced.Mods[1].SourcePath);
            Assert.False(synced.Mods[1].Enabled);
            Assert.Equal("extra_mod", synced.Mods[2].SourcePath);
            Assert.True(synced.Mods[2].Enabled);

            // Safe Boot marker lifecycle.
            Assert.False(ModConfigStore.HasSafeBootMarker(modsDir));
            ModConfigStore.WriteSafeBootMarker(modsDir);
            Assert.True(ModConfigStore.HasSafeBootMarker(modsDir));
            ModConfigStore.ClearSafeBootMarker(modsDir);
            Assert.False(ModConfigStore.HasSafeBootMarker(modsDir));
        }
        finally
        {
            Directory.Delete(modsDir, recursive: true);
        }
    }

    [Fact]
    public void ModVfs_LayeredMount_PriorityWrapperPrefixCrossExtAndDirs()
    {
        string modsDir = CreateTempTestDir("modvfs");
        try
        {
            // Low-priority loose directory mod (single-directory asset folder Picture/ must NOT be stripped).
            string looseDir = Path.Combine(modsDir, "base_loose");
            Directory.CreateDirectory(Path.Combine(looseDir, "Picture"));
            File.WriteAllBytes(Path.Combine(looseDir, "Picture", "title01.jpg"), Encoding.ASCII.GetBytes("LOW_JPG"));
            File.WriteAllBytes(Path.Combine(looseDir, "Picture", "only_low.png"), Encoding.ASCII.GetBytes("ONLY_LOW"));

            // High-priority read-only .zip with single wrapper dir + Data/ prefix + cross-ext override + font.
            string highZip = Path.Combine(modsDir, "high_color.zip");
            WriteZip(
                highZip,
                ("DasesonPack/Data/Picture/title01.png", Encoding.ASCII.GetBytes("HIGH_PNG")),
                ("DasesonPack/Data/Hair/Japanese/001.txt", Encoding.UTF8.GetBytes("hair_text")),
                ("DasesonPack/CustomFont.ttf", Encoding.ASCII.GetBytes("TTF_BYTES")),
                ("__MACOSX/._junk", [1, 2, 3])
            );

            var cfg = new ModConfigFileDto
            {
                Mods = new List<ModEntryDto>
                {
                    new() { Id = "high", Name = "High", SourcePath = "high_color.zip", Enabled = true, Order = 2 },
                    new() { Id = "low", Name = "Low", SourcePath = "base_loose", Enabled = true, Order = 1 },
                },
            };

            using var vfs = new ModVfs();
            vfs.Mount(modsDir, cfg);

            Assert.Equal(2, vfs.MountedModCount);
            Assert.Empty(vfs.MountErrors);

            // Wrapper DasesonPack/ and Data/ are stripped cleanly.
            Assert.True(vfs.HasFile("Picture/title01.png"));
            Assert.True(vfs.HasFile("Data/Picture/title01.png"));
            Assert.True(vfs.HasFile("Picture/only_low.png"));
            Assert.False(vfs.HasFile("__MACOSX/._junk"));

            // Virtual directory detection for Phase 2 <<GET_FILE_EXIST>> compatibility.
            Assert.True(vfs.HasDir("Hair"));
            Assert.True(vfs.HasDir("Data/Hair/Japanese"));
            Assert.True(vfs.FileOrDirExists("Data/Hair"));
            Assert.False(vfs.HasDir("NonExistentDir"));

            // High-priority .png overrides lower-priority exact .jpg when querying .jpg!
            Assert.Equal("picture/title01.png", vfs.ResolveTextureKey("Picture/title01.jpg"));
            Assert.Equal("picture/title01.png", vfs.ResolveTextureKey("Data/Picture/title01"));
            Assert.Equal("HIGH_PNG", Encoding.ASCII.GetString(vfs.ReadBytes("picture/title01.png")!));
            Assert.Equal("ONLY_LOW", Encoding.ASCII.GetString(vfs.ReadBytes("Picture/only_low.png")!));

            // Primary font discovery picks top-level .ttf from highest-priority Mod.
            ModFontMatch? font = vfs.FindPrimaryFont();
            Assert.NotNull(font);
            Assert.Equal("high", font!.ModId);
            Assert.Equal("customfont.ttf", font.FileName);
            Assert.Equal("TTF_BYTES", Encoding.ASCII.GetString(font.Bytes));
        }
        finally
        {
            Directory.Delete(modsDir, recursive: true);
        }
    }

    [Fact]
    public void ModVfs_RejectsZipSlipOversizedEntryAndClassifiesArchives()
    {
        string modsDir = CreateTempTestDir("modsec");
        try
        {
            // 1. Zip-Slip entry rejected on both Inspect and Mount.
            string slipZip = Path.Combine(modsDir, "slip.zip");
            WriteZip(slipZip, ("../evil.png", [1, 2, 3]));
            ModZipInspectionResult slipRes = ModVfs.InspectZipArchive(slipZip);
            Assert.False(slipRes.Ok);

            // 2. Oversized declared entry (>64 MiB) rejected on ReadBytes.
            string bombZip = Path.Combine(modsDir, "bomb.zip");
            File.WriteAllBytes(bombZip, BuildCraftedOversizedZip("Data/Picture/huge.png", (uint)(ModVfs.MaxEntryReadBytes + 1024)));

            var cfg = new ModConfigFileDto
            {
                Mods = new List<ModEntryDto>
                {
                    new() { Id = "slip", Name = "Slip", SourcePath = "slip.zip", Enabled = true, Order = 2 },
                    new() { Id = "bomb", Name = "Bomb", SourcePath = "bomb.zip", Enabled = true, Order = 1 },
                },
            };
            using var vfs = new ModVfs();
            vfs.Mount(modsDir, cfg);
            Assert.Single(vfs.MountErrors);
            Assert.Equal(1, vfs.MountedModCount);
            Assert.Null(vfs.ReadBytes("Picture/huge.png"));

            // 3. Archive classification: pure-asset Mod vs script Mod vs Save ZIP.
            string assetModZip = Path.Combine(modsDir, "asset_mod.zip");
            WriteZip(assetModZip, ("Daseson/data/Picture/title01.png", [0x89, 0x50, 0x4E, 0x47]));
            ModZipInspectionResult assetInspect = ModVfs.InspectZipArchive(assetModZip);
            Assert.True(assetInspect.Ok);
            Assert.True(assetInspect.IsModZip);
            Assert.False(assetInspect.HasSaveSignature);
            Assert.False(assetInspect.HasScriptChanges);

            string scriptModZip = Path.Combine(modsDir, "script_mod.zip");
            WriteZip(scriptModZip, ("Data/BasicData.wolf", [0x44, 0x58]), ("Data/Picture/a.png", [0x89]));
            ModZipInspectionResult scriptInspect = ModVfs.InspectZipArchive(scriptModZip);
            Assert.True(scriptInspect.Ok);
            Assert.True(scriptInspect.IsModZip);
            Assert.True(scriptInspect.HasScriptChanges);

            string saveZip = Path.Combine(modsDir, "save_bundle.zip");
            WriteZip(saveZip, ("save_01.json", Encoding.UTF8.GetBytes("{}")));
            ModZipInspectionResult saveInspect = ModVfs.InspectZipArchive(saveZip);
            Assert.True(saveInspect.Ok);
            Assert.False(saveInspect.IsModZip);
            Assert.True(saveInspect.HasSaveSignature);
        }
        finally
        {
            Directory.Delete(modsDir, recursive: true);
        }
    }

    private sealed class ModVfsTestHost : NullHost
    {
        private readonly ModVfs _vfs;
        public List<string> Logs { get; } = new();

        public ModVfsTestHost(ModVfs vfs) => _vfs = vfs;

        public override bool FileExists(string path) => _vfs.FileOrDirExists(path);
        public override string? ReadTextFile(string path) => _vfs.ReadTextFile(path);
        public override void Log(string message) => Logs.Add(message);
    }

    private static byte[] BuildSyntheticWolfArchiveV8(
        (string Name, byte[] Data)[] files,
        bool corruptParity = false)
    {
        // Build uncompressed-head, encrypted DXArchive v8 (cryptVersion=0x13A, Flags=0x013A0002: FlagNoHeadPress set, encrypted).
        byte[] keyStr = WolfArchiveReader.KeyV314;
        byte[] globalKey = WolfArchiveReader.KeyCreateV8(keyStr);

        using var bodyMs = new MemoryStream();
        var dataOffsets = new List<ulong>(files.Length);
        var upperNames = new List<byte[]>(files.Length);

        foreach (var (name, data) in files)
        {
            dataOffsets.Add((ulong)bodyMs.Position);
            byte[] upper = Encoding.ASCII.GetBytes(name.ToUpperInvariant());
            upperNames.Add(upper);

            byte[] keySource = new byte[keyStr.Length + upper.Length];
            Buffer.BlockCopy(keyStr, 0, keySource, 0, keyStr.Length);
            Buffer.BlockCopy(upper, 0, keySource, keyStr.Length, upper.Length);
            byte[] perFileKey = WolfArchiveReader.KeyCreateV8(keySource);

            byte[] encryptedBody = (byte[])data.Clone();
            WolfArchiveReader.KeyConvV8(encryptedBody, perFileKey, data.Length);
            bodyMs.Write(encryptedBody, 0, encryptedBody.Length);
        }

        // Build Head region: NameTable + FileTable + DirTable.
        using var nameMs = new MemoryStream();
        nameMs.Write(new byte[4], 0, 4); // leading 4 zero bytes
        var nameAddrs = new List<ulong>(files.Length);

        // Root directory dummy name at offset 0 is skipped; file names start at +4.
        Span<byte> hdr4 = stackalloc byte[4];
        for (int i = 0; i < files.Length; i++)
        {
            nameAddrs.Add((ulong)nameMs.Position);
            byte[] upper = upperNames[i];
            byte[] orig = Encoding.UTF8.GetBytes(files[i].Name);
            int alignedLen = ((Math.Max(upper.Length, orig.Length) + 1 + 3) / 4) * 4;
            ushort pack = (ushort)(alignedLen / 4);
            ushort parity = 0;
            foreach (byte b in upper)
                parity = unchecked((ushort)(parity + b));
            if (corruptParity && i == 0)
                parity ^= 0x00FF;

            BinaryPrimitives.WriteUInt16LittleEndian(hdr4.Slice(0, 2), pack);
            BinaryPrimitives.WriteUInt16LittleEndian(hdr4.Slice(2, 2), parity);
            nameMs.Write(hdr4);

            byte[] upperBlock = new byte[alignedLen];
            Buffer.BlockCopy(upper, 0, upperBlock, 0, upper.Length);
            nameMs.Write(upperBlock, 0, alignedLen);

            byte[] origBlock = new byte[alignedLen];
            Buffer.BlockCopy(orig, 0, origBlock, 0, orig.Length);
            nameMs.Write(origBlock, 0, alignedLen);
        }

        ulong fileTableRel = (ulong)nameMs.Position;
        using var headMs = new MemoryStream();
        headMs.Write(nameMs.ToArray());

        // Write root FILEHEAD (72 bytes) + one FILEHEAD per file (72 bytes each).
        Span<byte> fh = stackalloc byte[72];
        fh.Clear();
        headMs.Write(fh); // index 0 = root directory self FILEHEAD

        for (int i = 0; i < files.Length; i++)
        {
            fh.Clear();
            BinaryPrimitives.WriteUInt64LittleEndian(fh.Slice(0, 8), nameAddrs[i]);
            BinaryPrimitives.WriteUInt64LittleEndian(fh.Slice(8, 8), 0x20UL); // regular file
            BinaryPrimitives.WriteUInt64LittleEndian(fh.Slice(40, 8), dataOffsets[i]);
            BinaryPrimitives.WriteUInt64LittleEndian(fh.Slice(48, 8), (ulong)files[i].Data.Length);
            BinaryPrimitives.WriteUInt64LittleEndian(fh.Slice(56, 8), WolfArchiveReader.NoCompress);
            BinaryPrimitives.WriteUInt64LittleEndian(fh.Slice(64, 8), WolfArchiveReader.NoCompress);
            headMs.Write(fh);
        }

        ulong dirTableRel = (ulong)headMs.Position;
        Span<byte> dir = stackalloc byte[32];
        dir.Clear();
        BinaryPrimitives.WriteUInt64LittleEndian(dir.Slice(0, 8), 0UL);
        BinaryPrimitives.WriteUInt64LittleEndian(dir.Slice(8, 8), ulong.MaxValue);
        BinaryPrimitives.WriteUInt64LittleEndian(dir.Slice(16, 8), (ulong)files.Length);
        BinaryPrimitives.WriteUInt64LittleEndian(dir.Slice(24, 8), 72UL);
        headMs.Write(dir);

        byte[] headPlain = headMs.ToArray();
        byte[] headEncrypted = (byte[])headPlain.Clone();
        WolfArchiveReader.KeyConvV8(headEncrypted, globalKey, 0);

        byte[] bodyBytes = bodyMs.ToArray();
        ulong nameTabStart = 64UL + (ulong)bodyBytes.Length;

        byte[] darcHead = new byte[64];
        BinaryPrimitives.WriteUInt16LittleEndian(darcHead.AsSpan(0, 2), WolfArchiveReader.MagicDx);
        BinaryPrimitives.WriteUInt16LittleEndian(darcHead.AsSpan(2, 2), 8);
        BinaryPrimitives.WriteUInt32LittleEndian(darcHead.AsSpan(4, 4), (uint)headPlain.Length);
        BinaryPrimitives.WriteUInt64LittleEndian(darcHead.AsSpan(8, 8), 64UL);
        BinaryPrimitives.WriteUInt64LittleEndian(darcHead.AsSpan(16, 8), nameTabStart);
        BinaryPrimitives.WriteUInt64LittleEndian(darcHead.AsSpan(24, 8), fileTableRel);
        BinaryPrimitives.WriteUInt64LittleEndian(darcHead.AsSpan(32, 8), dirTableRel);
        BinaryPrimitives.WriteUInt32LittleEndian(darcHead.AsSpan(40, 4), 932u);
        BinaryPrimitives.WriteUInt32LittleEndian(darcHead.AsSpan(44, 4), (0x013Au << 16) | WolfArchiveReader.FlagNoHeadPress);
        darcHead[48] = 12;

        using var outMs = new MemoryStream(64 + bodyBytes.Length + headEncrypted.Length);
        outMs.Write(darcHead);
        outMs.Write(bodyBytes);
        outMs.Write(headEncrypted);
        return outMs.ToArray();
    }

    private static void WriteTStr(BinaryWriter bw, string value)
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(value);
        bw.Write((uint)(utf8.Length + 1));
        bw.Write(utf8);
        bw.Write((byte)0);
    }

    private static byte[] BuildSyntheticGameDat(string title, string mainFont)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        bw.Write(new byte[] { 0x00, 0x57, 0x00, 0x00, 0x4F, 0x4C, 0x00, 0x46, 0x4D });
        bw.Write((byte)0x55);
        byte[] u8 = new byte[20];
        u8[17] = 5;
        bw.Write((uint)u8.Length);
        bw.Write(u8);
        bw.Write((uint)4);
        WriteTStr(bw, title);
        WriteTStr(bw, "");
        WriteTStr(bw, "");
        WriteTStr(bw, mainFont);
        bw.Write((uint)0); // recorded_size
        bw.Write((uint)0); // unknown_size
        bw.Write((uint)0); // u16_len
        bw.Write((uint)1); // random_a
        bw.Write((uint)2); // random_b
        bw.Write((byte)0xC3); // footer
        bw.Flush();
        return ms.ToArray();
    }

    private static byte[] BuildSyntheticCommonEventDat(int ceId, string title, int setVarValue)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        bw.Write(new byte[] { 0x00, 0x57, 0x00, 0x00, 0x4F, 0x4C });
        bw.Write((byte)0x55);
        bw.Write(new byte[] { (byte)'F', (byte)'C', 0x00 });
        bw.Write((byte)0xC9);
        bw.Write((uint)1); // count

        bw.Write((byte)0x8E); // EVENT_START
        bw.Write((uint)ceId);
        bw.Write((byte)0x21); // run_condition=1, op=2
        bw.Write((uint)2_000_005); // cond var
        bw.Write((uint)1); // cond val
        bw.Write((byte)0);
        bw.Write((byte)0);
        WriteTStr(bw, title);
        bw.Write((uint)1); // 1 slot: op 121 SetVariable(2000010 = setVarValue)
        bw.Write((byte)5); // param_count = 1 (op) + 4 params
        bw.Write((uint)121);
        bw.Write((uint)2_000_010);
        bw.Write((uint)setVarValue);
        bw.Write((uint)0);
        bw.Write((uint)0);
        bw.Write((byte)0); // branch_depth
        bw.Write((byte)0); // string_count
        bw.Write((byte)0); // tail none
        bw.Write(new byte[] { 0x01, 0x00, 0x00, 0x00, 0x00 });
        WriteTStr(bw, ""); // memo
        bw.Write((byte)0x8F);
        bw.Write((uint)0); // arg_names
        bw.Write((uint)0); // arg_page_count
        bw.Write((uint)0); // string_page_count
        bw.Write((uint)0); // value_page_count
        bw.Write(0); // default_values
        bw.Write((byte)0x90);
        bw.Write((uint)0); // color
        for (int i = 0; i < 100; i++) WriteTStr(bw, "");
        bw.Write((byte)0x91);
        bw.Write(new byte[] { 0x01, 0x00, 0x00, 0x00, 0x00 });
        bw.Write((byte)0x92);
        WriteTStr(bw, ""); // return_name
        bw.Write(Program.NoReturnValue);
        bw.Write((byte)0x92);

        bw.Write((byte)0x90); // FOOTER
        bw.Flush();
        return ms.ToArray();
    }

    [Fact]
    public void WolfArchiveReader_V8KeyDerivation_LzOverlap_ParityAndModVfsMount()
    {
        // Regression guard: v3.14 key without NUL derives exact measured archive key 3F 05 F9 EE F7 1E CC.
        byte[] derivedV314 = WolfArchiveReader.KeyCreateV8(WolfArchiveReader.KeyV314);
        Assert.Equal(new byte[] { 0x3F, 0x05, 0xF9, 0xEE, 0xF7, 0x1E, 0xCC }, derivedV314);

        // Self-overlapping LZ run-length (conbo = 32 > index = 2: repeat "AB" 16 times -> 34 bytes).
        // Header: destSize=34, srcSize=9+5=14, keycode=0xFF.
        // Stream: 'A', 'B', 0xFF (escape), code=(28<<3)|0 = 0xE0 (28+4=32, 1-byte dist), dist=1 (+1=2).
        byte[] lzBlock = new byte[14];
        BinaryPrimitives.WriteUInt32LittleEndian(lzBlock.AsSpan(0, 4), 34u);
        BinaryPrimitives.WriteUInt32LittleEndian(lzBlock.AsSpan(4, 4), 14u);
        lzBlock[8] = 0xFF;
        lzBlock[9] = (byte)'A';
        lzBlock[10] = (byte)'B';
        lzBlock[11] = 0xFF;
        lzBlock[12] = 0xE0;
        lzBlock[13] = 1;
        byte[] lzOut = WolfArchiveReader.LzDecode(lzBlock);
        Assert.Equal("ABABABABABABABABABABABABABABABABAB", Encoding.ASCII.GetString(lzOut));

        // Synthetic DXArchive v8 archive decrypts cleanly and rejects flipped parity.
        byte[] gameDat = BuildSyntheticGameDat("Mod Title", "Maplestory Light");
        byte[] ceDat = BuildSyntheticCommonEventDat(555, "ModCE555", 777);
        byte[] validWolf = BuildSyntheticWolfArchiveV8(new[]
        {
            ("Game.dat", gameDat),
            ("CommonEvent.dat", ceDat),
        });

        using (var reader = WolfArchiveReader.OpenBytes(validWolf))
        {
            Assert.Equal(8, reader.Version);
            Assert.Equal(0x013A, reader.CryptVersion);
            Assert.Equal(2, reader.Entries.Count);
            Assert.True(reader.TryGetEntry("Game.dat", out WolfArchiveEntry? gdEntry));
            Assert.Equal(gameDat, reader.ReadEntry(gdEntry!));
            Assert.True(reader.TryGetEntry("CommonEvent.dat", out WolfArchiveEntry? ceEntry));
            Assert.Equal(ceDat, reader.ReadEntry(ceEntry!));
        }

        byte[] badParityWolf = BuildSyntheticWolfArchiveV8(new[] { ("Game.dat", gameDat) }, corruptParity: true);
        Assert.Throws<InvalidDataException>(() => WolfArchiveReader.OpenBytes(badParityWolf));

        // Mount nested .wolf inside a .zip through ModVfs and verify WolfDataLoader parses it directly.
        string modsDir = CreateTempTestDir("wolfzip");
        try
        {
            string zipPath = Path.Combine(modsDir, "fffox_mini.zip");
            WriteZip(
                zipPath,
                ("Data/BasicData.wolf", validWolf),
                ("Data/Maplestory Light.ttf", Encoding.ASCII.GetBytes("FONT_DATA"))
            );
            var cfg = new ModConfigFileDto
            {
                Mods = new List<ModEntryDto>
                {
                    new() { Id = "fffox", Name = "FFFox", SourcePath = "fffox_mini.zip", Enabled = true, Order = 1 },
                },
            };

            using var vfs = new ModVfs();
            vfs.Mount(modsDir, cfg);
            Assert.Empty(vfs.MountErrors);
            Assert.True(vfs.HasFile("BasicData/Game.dat"));
            Assert.True(vfs.HasFile("BasicData/CommonEvent.dat"));
            Assert.True(vfs.HasDir("BasicData"));
            Assert.True(vfs.HasActiveScriptOverrides);

            ModRuntimeData runtimeData = WolfDataLoader.LoadFromModVfs(vfs, Path.Combine(modsDir, ".cache"));
            Assert.Equal("Maplestory Light", runtimeData.MainFontName);
            Assert.NotNull(runtimeData.CommonEvents);
            Assert.True(runtimeData.CommonEvents!.TryGetValue(555, out Program? ce555));
            Assert.Equal("ModCE555", ce555!.Title);

            ModFontMatch? font = vfs.FindPrimaryFont(runtimeData.MainFontName);
            Assert.NotNull(font);
            Assert.Equal("maplestory light.ttf", font!.FileName);
        }
        finally
        {
            Directory.Delete(modsDir, recursive: true);
        }
    }

    [Fact]
    public void EventVm_Op122ReadText_GetFileExist_Opcode402_AndLenientMode()
    {
        string modsDir = CreateTempTestDir("vmmod");
        try
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            Encoding cp932 = Encoding.GetEncoding(932);
            byte[] rawUtf8 = Encoding.UTF8.GetBytes("你好\r\n世界");
            byte[] utf8WithBom = new byte[3 + rawUtf8.Length];
            utf8WithBom[0] = 0xEF;
            utf8WithBom[1] = 0xBB;
            utf8WithBom[2] = 0xBF;
            Buffer.BlockCopy(rawUtf8, 0, utf8WithBom, 3, rawUtf8.Length);
            byte[] sjisBytes = cp932.GetBytes("こんにちは\r\nテスト");

            string modZip = Path.Combine(modsDir, "lang_mod.zip");
            WriteZip(
                modZip,
                ("Data/Chinese/line01.txt", utf8WithBom),
                ("Data/Japanese/line02.txt", sjisBytes),
                ("Data/Hair/cg/style01.png", [0x89, 0x50, 0x4E, 0x47])
            );
            var cfg = new ModConfigFileDto
            {
                Mods = new List<ModEntryDto>
                {
                    new() { Id = "lang", Name = "Lang", SourcePath = "lang_mod.zip", Enabled = true, Order = 1 },
                },
            };

            using var vfs = new ModVfs();
            vfs.Mount(modsDir, cfg);
            var host = new ModVfsTestHost(vfs);
            var vm = new EventVm { Host = host, StrictMode = true };

            // 1. op 122 mode=0x0500: UTF-8 BOM + CRLF->LF, CP932 fallback, multiline invalid path -> "", <<GET_FILE_EXIST>> dirs & files.
            var textProg = Program.FromSlots(1, "TextAndExist", new List<Slot>
            {
                Slot.Command(122, new[] { 3_000_001, 0x0500, 0, 1 }, new[] { "Data/Chinese/line01.txt" }),
                Slot.Command(122, new[] { 3_000_002, 0x0500, 0, 1 }, new[] { "Japanese/line02.txt" }),
                Slot.Command(122, new[] { 3_000_003, 0x0500, 0, 1 }, new[] { "Invalid\nMultiline Text" }),
                Slot.Command(122, new[] { 3_000_004, 0x0500, 0, 1 }, new[] { "<<GET_FILE_EXIST>>Data/Chinese" }),
                Slot.Command(122, new[] { 3_000_005, 0x0500, 0, 1 }, new[] { "<<GET_FILE_EXIST>>./Data/Hair" }),
                Slot.Command(122, new[] { 3_000_006, 0x0500, 0, 1 }, new[] { "<<GET_FILE_EXIST>>Hair/cg/style01.png" }),
                Slot.Command(122, new[] { 3_000_007, 0x0500, 0, 1 }, new[] { "<<GET_FILE_EXIST>>Data/MissingDir" }),
            });
            vm.RegisterProgram(textProg);
            var inst1 = vm.CreateInstance(1)!;
            int budget = 1000;
            vm.StepInstance(inst1, ref budget);

            Assert.Equal("你好\n世界", vm.Vars.GetStr(1));
            Assert.Equal("こんにちは\nテスト", vm.Vars.GetStr(2));
            Assert.Equal("", vm.Vars.GetStr(3));
            Assert.Equal("1", vm.Vars.GetStr(4));
            Assert.Equal("1", vm.Vars.GetStr(5));
            Assert.Equal("1", vm.Vars.GetStr(6));
            Assert.Equal("0", vm.Vars.GetStr(7));

            // 2. Opcode 402 (SpecialChoiceCase) inside a 102 Choices block must not throw under StrictMode=true.
            var choice402Prog = Program.FromSlots(2, "Choice402", new List<Slot>
            {
                Slot.Command(102, new[] { 0x01 }, new[] { "OptA" }),          // pc 0
                Slot.Command(401, new[] { 2 }),                                // pc 1: choice 0 (WOLF 102 uses index + 2)
                Slot.Command(121, new[] { 2_000_001, 42, 0, 0 }),              // pc 2: v[1] = 42
                Slot.Command(402, new[] { 101 }),                              // pc 3: SpecialChoiceCase -> jumps to end
                Slot.Command(121, new[] { 2_000_001, 99, 0, 0 }),              // pc 4: skipped
                Slot.Command(421, Array.Empty<int>()),                         // pc 5: CancelCase
                Slot.Command(499, Array.Empty<int>()),                         // pc 6: BranchEnd
                Slot.Command(121, new[] { 2_000_002, 7, 0, 0 }),               // pc 7: v[2] = 7
            });
            Assert.Equal(ControlKind.Case, choice402Prog.ControlMap[3].Kind);
            vm.RegisterProgram(choice402Prog);
            var inst2 = vm.CreateInstance(2)!;
            budget = 1000;
            vm.StepInstance(inst2, ref budget); // enters choice wait
            vm.StepFrame();                     // NullHost.ChoiceMade() selects index 0 and runs to end
            Assert.Equal(42, vm.Vars.Get(1));
            Assert.Equal(7, vm.Vars.Get(2));
            Assert.False(vm.Faulted);

            // 3. LenientUnknownOpcode skips unknown decorative opcodes when opted-in, while vanilla StrictMode throws.
            var unknownProg = Program.FromSlots(3, "UnknownOp", new List<Slot>
            {
                Slot.Command(987, Array.Empty<int>()),
                Slot.Command(121, new[] { 2_000_003, 123, 0, 0 }),
            });
            vm.RegisterProgram(unknownProg);
            vm.LenientUnknownOpcode = true;
            var inst3 = vm.CreateInstance(3)!;
            budget = 1000;
            vm.StepInstance(inst3, ref budget);
            Assert.Equal(123, vm.Vars.Get(3));
            Assert.False(vm.Faulted);
            Assert.Contains(host.Logs, l => l.Contains("lenient skip unknown opcode 987", StringComparison.Ordinal));

            vm.LenientUnknownOpcode = false;
            var inst4 = vm.CreateInstance(3)!;
            budget = 1000;
            Assert.Throws<InvalidOperationException>(() => vm.StepInstance(inst4, ref budget));
        }
        finally
        {
            Directory.Delete(modsDir, recursive: true);
        }
    }

    [Fact]
    public void Patch02_DynamicSignatureScan_MatchesVanillaShiftedAndRewrittenEv4()
    {
        static MapDefinition BuildMap1005(int? ce245Pc, int? ce325Pc)
        {
            int len = Math.Max((ce245Pc ?? 0), (ce325Pc ?? 0)) + 5;
            var slots = new List<Slot>(len);
            for (int i = 0; i < len; i++)
                slots.Add(Slot.Command(99));
            if (ce245Pc.HasValue)
                slots[ce245Pc.Value] = Slot.Command(210, new[] { 500_245, 0 });
            if (ce325Pc.HasValue)
                slots[ce325Pc.Value] = Slot.Command(210, new[] { 500_325, 0 });

            var prog = Program.FromSlots(GameSpecificPatches.BedroomEventId, "ev4", slots);
            var map = new MapDefinition { Id = GameSpecificPatches.BedroomMapId };
            var ev = new MapEventDef { Id = GameSpecificPatches.BedroomEventId };
            ev.Pages.Add(new MapEventPage { Page = 0, Program = prog, RealInstructions = slots.Count });
            map.Events.Add(ev);
            return map;
        }

        // Vanilla PCs (335 -> 340, finished=336)
        Assert.True(GameSpecificPatches.TryFindBedroomRefreshAnchors(BuildMap1005(335, 340), out var vanilla));
        Assert.Equal(335, vanilla.MenuCallerPc);
        Assert.Equal(340, vanilla.RefreshCallerPc);
        Assert.Equal(336, vanilla.RefreshFinishedCallerPc);

        // Shifted FFFox Mod PCs (390 -> 396, finished=391)
        Assert.True(GameSpecificPatches.TryFindBedroomRefreshAnchors(BuildMap1005(390, 396), out var shifted));
        Assert.Equal(390, shifted.MenuCallerPc);
        Assert.Equal(396, shifted.RefreshCallerPc);
        Assert.Equal(391, shifted.RefreshFinishedCallerPc);

        // Completely rewritten ev4 (no CE245->CE325 pair) disables PATCH-02 silently.
        Assert.False(GameSpecificPatches.TryFindBedroomRefreshAnchors(BuildMap1005(null, 50), out _));
        Assert.False(GameSpecificPatches.TryFindBedroomRefreshAnchors(BuildMap1005(10, 100), out _));
    }

    [Fact]
    public void ScriptProfileHash_AndIgnoreScripts_IsolateSavesAccurately()
    {
        string modsDir = CreateTempTestDir("profiles");
        try
        {
            byte[] gameDatKo = BuildSyntheticGameDat("Mod KO", "Maplestory Light");
            byte[] ceDatMain = BuildSyntheticCommonEventDat(550, "FFFoxMain", 1);
            byte[] ceDatLang = BuildSyntheticCommonEventDat(550, "WrongLangCE", 999);
            byte[] mainWolf = BuildSyntheticWolfArchiveV8(new[] { ("CommonEvent.dat", ceDatMain) });
            byte[] langWolf = BuildSyntheticWolfArchiveV8(new[]
            {
                ("Game.dat", gameDatKo),
                ("CommonEvent.dat", ceDatLang),
            });

            WriteZip(Path.Combine(modsDir, "daseson.zip"), ("Data/Picture/title01.png", [0x89, 0x50, 0x4E, 0x47]));
            WriteZip(Path.Combine(modsDir, "fffox.zip"), ("Data/BasicData.wolf", mainWolf));
            WriteZip(Path.Combine(modsDir, "lang_ko.zip"),
                ("Data/BasicData.wolf", langWolf),
                ("Data/Maplestory Light.ttf", Encoding.ASCII.GetBytes("KO_TTF")),
                ("Data/Korean/hello.txt", Encoding.UTF8.GetBytes("안녕")));

            string baseSave = Path.Combine(modsDir, "user", "save_01.json");

            // 1. Pure-asset Mod only -> empty ScriptProfileHash -> vanilla default save path.
            using (var vfsAssetOnly = new ModVfs())
            {
                vfsAssetOnly.Mount(modsDir, new ModConfigFileDto
                {
                    Mods = new List<ModEntryDto>
                    {
                        new() { Id = "daseson", Name = "Daseson", SourcePath = "daseson.zip", Enabled = true, Order = 1 },
                    },
                });
                Assert.False(vfsAssetOnly.HasActiveScriptOverrides);
                Assert.Equal("", vfsAssetOnly.ScriptProfileHash);
                Assert.Equal("", vfsAssetOnly.LegacyScriptProfileHash);
                Assert.Equal(baseSave, SaveSlotStore.ResolveProfileSavePath(baseSave, vfsAssetOnly.ScriptProfileHash));
            }

            // 2. Script Mod (FFFox) -> non-empty ScriptProfileHash -> isolated saves/profiles/<hash>/save_01.json.
            string fffoxHash;
            using (var vfsScript = new ModVfs())
            {
                vfsScript.Mount(modsDir, new ModConfigFileDto
                {
                    Mods = new List<ModEntryDto>
                    {
                        new() { Id = "fffox", Name = "FFFox", SourcePath = "fffox.zip", Enabled = true, Order = 1 },
                    },
                });
                Assert.True(vfsScript.HasActiveScriptOverrides);
                fffoxHash = vfsScript.ScriptProfileHash;
                Assert.Equal(16, fffoxHash.Length);
                string isolated = SaveSlotStore.ResolveProfileSavePath(baseSave, fffoxHash);
                Assert.Contains(Path.Combine("saves", "profiles", fffoxHash), isolated);
            }

            // 3. Adding Languageset on top with IgnoreScripts=true keeps FFFox's CommonEvent.dat and identical ScriptProfileHash,
            //    while still exposing Languageset's Game.dat MainFont, .ttf, and Korean/ text files!
            using (var vfsWithLang = new ModVfs())
            {
                vfsWithLang.Mount(modsDir, new ModConfigFileDto
                {
                    Mods = new List<ModEntryDto>
                    {
                        new() { Id = "lang_ko", Name = "KO", SourcePath = "lang_ko.zip", Enabled = true, Order = 2, IgnoreScripts = true },
                        new() { Id = "fffox", Name = "FFFox", SourcePath = "fffox.zip", Enabled = true, Order = 1, IgnoreScripts = false },
                    },
                });
                Assert.Equal(fffoxHash, vfsWithLang.ScriptProfileHash);
                Assert.Equal("안녕", vfsWithLang.ReadTextFile("Data/Korean/hello.txt"));
                ModRuntimeData data = WolfDataLoader.LoadFromModVfs(vfsWithLang);
                Assert.Equal("Maplestory Light", data.MainFontName);
                Assert.Equal("FFFoxMain", data.CommonEvents![550].Title);
            }
        }
        finally
        {
            Directory.Delete(modsDir, recursive: true);
        }
    }

    [Fact]
    public void ModVfs_ConflictDiagnostics_ExactCrossExtIntraModAndUnmounted()
    {
        string modsDir = CreateTempTestDir("mod_diag");
        try
        {
            byte[] pngStub = { 0x89, 0x50, 0x4E, 0x47 };
            byte[] jpgStub = { 0xFF, 0xD8, 0xFF, 0xE0 };
            byte[] oggStub = { (byte)'O', (byte)'g', (byte)'g', (byte)'S' };
            byte[] wavStub = { (byte)'R', (byte)'I', (byte)'F', (byte)'F' };

            // Top Mod (order 3): overrides exact texture + cross-extension texture + cross-extension audio + 12 conflict files.
            var topEntries = new List<(string, byte[])>
            {
                ("Data/Picture/hero.png", pngStub),
                ("Data/Picture/bg.png", pngStub),
                ("Data/Sound/theme.ogg", oggStub),
            };
            for (int i = 0; i < 12; i++)
                topEntries.Add(($"Data/Picture/bulk_{i:D2}.png", pngStub));
            WriteZip(Path.Combine(modsDir, "top.zip"), topEntries.ToArray());

            // Mid Mod (order 2): overrides 1 unique file that Bot also has, plus has an intra-Mod duplicate (.png loose + .png in nested .wolf).
            byte[] intraWolf = BuildSyntheticWolfArchiveV8(new[]
            {
                ("Picture/mid_only.png", pngStub),
            });
            WriteZip(
                Path.Combine(modsDir, "mid.zip"),
                ("Data/Picture/mid_only.png", pngStub),
                ("Data/Picture/shared_mid_bot.png", pngStub),
                ("Data/Data.wolf", intraWolf)
            );

            // Bot Mod (order 1): overridden by Top (exact + cross-ext + 12 bulk) and by Mid (shared_mid_bot), plus 1 winning file.
            var botEntries = new List<(string, byte[])>
            {
                ("Data/Picture/hero.png", pngStub),             // exact conflict with Top
                ("Data/Picture/bg.jpg", jpgStub),               // cross-ext texture conflict with Top (bg.png)
                ("Data/Sound/theme.wav", wavStub),              // cross-ext audio conflict with Top (theme.ogg)
                ("Data/Picture/shared_mid_bot.png", pngStub),   // exact conflict with Mid
                ("Data/Picture/bot_winner.png", pngStub),       // wins
            };
            for (int i = 0; i < 12; i++)
                botEntries.Add(($"Data/Picture/bulk_{i:D2}.png", pngStub));
            WriteZip(Path.Combine(modsDir, "bot.zip"), botEntries.ToArray());

            var cfg = new ModConfigFileDto
            {
                Mods = new List<ModEntryDto>
                {
                    new() { Id = "top", Name = "TopMod", SourcePath = "top.zip", Enabled = true, Order = 3 },
                    new() { Id = "mid", Name = "MidMod", SourcePath = "mid.zip", Enabled = true, Order = 2 },
                    new() { Id = "bot", Name = "BotMod", SourcePath = "bot.zip", Enabled = true, Order = 1 },
                    new() { Id = "off", Name = "DisabledMod", SourcePath = "bot.zip", Enabled = false, Order = 0 },
                },
            };

            using var vfs = new ModVfs();
            vfs.Mount(modsDir, cfg);

            ModDiagnostics topDiag = vfs.GetModDiagnostics("top");
            Assert.True(topDiag.Mounted);
            Assert.Equal(15, topDiag.TotalFiles);
            Assert.Equal(15, topDiag.WinningFiles);
            Assert.Equal(0, topDiag.OverriddenCount);
            Assert.Empty(topDiag.OverriddenBy);

            ModDiagnostics midDiag = vfs.GetModDiagnostics("mid");
            Assert.True(midDiag.Mounted);
            Assert.Equal(0, midDiag.OverriddenCount); // intra-Mod loose vs .wolf is NOT a conflict
            Assert.Equal(2, midDiag.TotalFiles);
            Assert.Equal(2, midDiag.WinningFiles);

            ModDiagnostics botDiag = vfs.GetModDiagnostics("bot");
            Assert.True(botDiag.Mounted);
            Assert.Equal(17, botDiag.TotalFiles);
            Assert.Equal(1, botDiag.WinningFiles);
            Assert.Equal(16, botDiag.OverriddenCount);
            Assert.Equal(new[] { "TopMod", "MidMod" }, botDiag.OverriddenBy);
            Assert.Equal(ModVfs.MaxDiagnosticSampleConflicts, botDiag.SampleConflicts.Count);
            Assert.Contains(botDiag.SampleConflicts, s => s.Contains("picture/bg.jpg", StringComparison.Ordinal) && s.Contains("picture/bg.png", StringComparison.Ordinal));
            Assert.Contains(botDiag.SampleConflicts, s => s.Contains("sound/theme.wav", StringComparison.Ordinal) && s.Contains("sound/theme.ogg", StringComparison.Ordinal));

            ModDiagnostics offDiag = vfs.GetModDiagnostics("off");
            Assert.False(offDiag.Mounted);
            Assert.Equal(0, offDiag.TotalFiles);

            vfs.Close();
            Assert.False(vfs.GetModDiagnostics("bot").Mounted);
        }
        finally
        {
            Directory.Delete(modsDir, recursive: true);
        }
    }

    [Fact]
    public void LanPeerDiscoveryProtocol_AotSerializationSanitizationAndRegistryTtl()
    {
        // 1. AOT encode/decode round-trip with sanitization and zero token leakage.
        var beacon = new LanPeerBeaconDto
        {
            Proto = LanPeerDiscoveryProtocol.ProtocolName,
            Kind = LanPeerDiscoveryProtocol.KindAnnounce,
            DeviceId = "A1B2c3d4e5f6",
            DeviceName = "  LivingRoom\u0007 PC  ",
            Platform = "Windows",
            HttpPort = 18088,
            SaveCount = 5,
            Version = "0.1.1",
        };
        Assert.True(LanPeerDiscoveryProtocol.TryEncodeBeacon(beacon, out byte[] payload));
        string rawJson = Encoding.UTF8.GetString(payload);
        Assert.DoesNotContain("token", rawJson, StringComparison.OrdinalIgnoreCase);
        Assert.True(LanPeerDiscoveryProtocol.TryDecodeBeacon(payload, out LanPeerBeaconDto? decoded));
        Assert.NotNull(decoded);
        Assert.Equal("a1b2c3d4e5f6", decoded!.DeviceId);
        Assert.Equal("LivingRoom PC", decoded.DeviceName);
        Assert.Equal("windows", decoded.Platform);
        Assert.Equal(18088, decoded.HttpPort);
        Assert.Equal(5, decoded.SaveCount);
        Assert.Equal("0.1.1", decoded.Version);

        // 2. LanPeerMetaDto AOT round-trip via LwsmfJsonContext.
        var meta = new LanPeerMetaDto
        {
            Ok = true,
            DeviceName = "iPhone #abcd",
            Platform = "ios",
            SaveCount = 2,
            Files = new List<string> { "save_01.json", "save_02.json" },
            Version = "0.1.1",
        };
        string metaJson = JsonSerializer.Serialize(meta, LwsmfJsonContext.Default.LanPeerMetaDto);
        LanPeerMetaDto? metaRoundTrip = JsonSerializer.Deserialize(metaJson, LwsmfJsonContext.Default.LanPeerMetaDto);
        Assert.NotNull(metaRoundTrip);
        Assert.True(metaRoundTrip!.Ok);
        Assert.Equal(2, metaRoundTrip.Files.Count);

        // 3. Reject malformed, oversized, wrong-proto, invalid-port, negative-save-count payloads.
        Assert.False(LanPeerDiscoveryProtocol.TryDecodeBeacon(Array.Empty<byte>(), out _));
        Assert.False(LanPeerDiscoveryProtocol.TryDecodeBeacon(new byte[LanPeerDiscoveryProtocol.MaxPacketBytes + 1], out _));
        Assert.False(LanPeerDiscoveryProtocol.TryDecodeBeacon(Encoding.UTF8.GetBytes("{not json"), out _));
        Assert.False(LanPeerDiscoveryProtocol.TryDecodeBeacon(
            Encoding.UTF8.GetBytes("{\"proto\":\"other\",\"kind\":\"announce\",\"device_id\":\"abc\",\"http_port\":18080}"), out _));
        Assert.False(LanPeerDiscoveryProtocol.TryDecodeBeacon(
            Encoding.UTF8.GetBytes("{\"proto\":\"lwsmf-lan-v1\",\"kind\":\"evil\",\"device_id\":\"abc\",\"http_port\":18080}"), out _));
        Assert.False(LanPeerDiscoveryProtocol.TryDecodeBeacon(
            Encoding.UTF8.GetBytes("{\"proto\":\"lwsmf-lan-v1\",\"kind\":\"announce\",\"device_id\":\"abc\",\"http_port\":0}"), out _));
        Assert.False(LanPeerDiscoveryProtocol.TryDecodeBeacon(
            Encoding.UTF8.GetBytes("{\"proto\":\"lwsmf-lan-v1\",\"kind\":\"announce\",\"device_id\":\"abc\",\"http_port\":18080,\"save_count\":-1}"), out _));

        // 4. Registry: ignores self, updates existing peer IP/count, evicts after 6s TTL, caps at maxPeers.
        var reg = new LanPeerRegistry("self1111", ttlMs: 6000, maxPeers: 3);
        Assert.False(reg.Upsert(new LanPeerBeaconDto { DeviceId = "self1111", HttpPort = 18080 }, "192.168.1.10", 1000));
        Assert.True(reg.Upsert(new LanPeerBeaconDto { DeviceId = "peer1", DeviceName = "Phone A", Platform = "ios", HttpPort = 18081, SaveCount = 3 }, "192.168.1.21", 1000));
        Assert.True(reg.Upsert(new LanPeerBeaconDto { DeviceId = "peer2", DeviceName = "Phone B", Platform = "android", HttpPort = 18082, SaveCount = 1 }, "192.168.1.22", 2000));
        Assert.True(reg.Upsert(new LanPeerBeaconDto { DeviceId = "peer3", DeviceName = "PC C", Platform = "windows", HttpPort = 18083, SaveCount = 4 }, "192.168.1.23", 3000));
        Assert.Equal(3, reg.CountActive(4000));

        // Adding 4th peer when capped at 3 evicts oldest (peer1 at t=1000).
        Assert.True(reg.Upsert(new LanPeerBeaconDto { DeviceId = "peer4", DeviceName = "PC D", Platform = "windows", HttpPort = 18084, SaveCount = 2 }, "192.168.1.24", 4000));
        List<LanPeerEntry> active4k = reg.GetActivePeers(4000);
        Assert.Equal(3, active4k.Count);
        Assert.DoesNotContain(active4k, p => p.DeviceId == "peer1");

        // At t=8500 (2000 + 6000 < 8500), peer2 expires while peer3 (t=3000) & peer4 (t=4000) stay active.
        List<LanPeerEntry> active8500 = reg.GetActivePeers(8500);
        Assert.Equal(2, active8500.Count);
        Assert.DoesNotContain(active8500, p => p.DeviceId == "peer2");

        // At t=11000 all expire.
        Assert.Empty(reg.GetActivePeers(11000));
    }

    [Fact]
    public void ModVfs_DetectsMultiDataPatchDirsAndExtractsOverlayZip()
    {
        string tmp = Path.Combine(Path.GetTempPath(), $"lwsmf_patch_detect_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        try
        {
            byte[] pngStub = { 0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A };

            // 1. Single Data/ archive (including a subfolder named "Data" inside Data/) must NOT flag nested patch dirs.
            string singleZip = Path.Combine(tmp, "single.zip");
            WriteZip(singleZip,
                ("CoolMod/Data/Picture/hero.png", pngStub),
                ("CoolMod/Data/SubDir/Data/inner.png", pngStub));
            ModZipInspectionResult singleInspect = ModVfs.InspectZipArchive(singleZip);
            Assert.True(singleInspect.Ok);
            Assert.True(singleInspect.IsModZip);
            Assert.Empty(singleInspect.NestedPatchDirs);

            // 2. Multi-Data archive with top-level Data/ + optional patch subdirs detects only extra patch dirs.
            string multiZip = Path.Combine(tmp, "multi_patch.zip");
            WriteZip(multiZip,
                ("BigMod v1/Data/Picture/hero.png", Encoding.UTF8.GetBytes("main-hero")),
                ("BigMod v1/Data/Kitsune/base.png", Encoding.UTF8.GetBytes("base-only")),
                ("BigMod v1/Kagura Compatibility Patch/Data/Kitsune/patch_marker.png", Encoding.UTF8.GetBytes("kagura-marker")),
                ("BigMod v1/Kagura Compatibility Patch/Data/Picture/hero.png", Encoding.UTF8.GetBytes("kagura-hero")),
                ("BigMod v1/Hotfix/Data/Picture/fix.png", Encoding.UTF8.GetBytes("hotfix")));
            ModZipInspectionResult multiInspect = ModVfs.InspectZipArchive(multiZip);
            Assert.True(multiInspect.Ok);
            Assert.True(multiInspect.IsModZip);
            Assert.Equal(new[] { "Hotfix", "Kagura Compatibility Patch" }, multiInspect.NestedPatchDirs);

            // 3. Sibling variants without root Data/ returns both independent Data/ roots.
            string siblingZip = Path.Combine(tmp, "sibling.zip");
            WriteZip(siblingZip,
                ("VariantA/Data/Picture/a.png", pngStub),
                ("VariantB/Data/Picture/b.png", pngStub));
            ModZipInspectionResult siblingInspect = ModVfs.InspectZipArchive(siblingZip);
            Assert.True(siblingInspect.Ok);
            Assert.Equal(new[] { "VariantA", "VariantB" }, siblingInspect.NestedPatchDirs);

            // 4. ExtractNestedPatchZip produces a standalone overlay zip and rejects invalid/traversal patch paths.
            string extractedZip = Path.Combine(tmp, "kagura_overlay.zip");
            Assert.False(ModVfs.TryExtractNestedPatchZip(multiZip, true, "../escape", extractedZip, out _, out _));
            Assert.False(ModVfs.TryExtractNestedPatchZip(multiZip, true, "NonExistentPatch", extractedZip, out _, out _));
            Assert.True(ModVfs.TryExtractNestedPatchZip(multiZip, true, "Kagura Compatibility Patch", extractedZip, out int count, out string err), err);
            Assert.Equal(2, count);
            Assert.True(File.Exists(extractedZip));

            ModZipInspectionResult overlayInspect = ModVfs.InspectZipArchive(extractedZip);
            Assert.True(overlayInspect.Ok);
            Assert.Empty(overlayInspect.NestedPatchDirs);

            // 5. Mounting extracted overlay above the main archive overrides main files and exposes marker file.
            var cfg = new ModConfigFileDto
            {
                Mods = new List<ModEntryDto>
                {
                    new() { Id = "overlay", Name = "Kagura Overlay", SourcePath = "kagura_overlay.zip", Enabled = true, Order = 2 },
                    new() { Id = "main", Name = "BigMod", SourcePath = "multi_patch.zip", Enabled = true, Order = 1 },
                },
            };
            using var vfs = new ModVfs();
            vfs.Mount(tmp, cfg);
            Assert.True(vfs.HasFile("Data/Kitsune/patch_marker.png"));
            Assert.Equal("kagura-hero", Encoding.UTF8.GetString(vfs.ReadBytes("Data/Picture/hero.png")!));
            Assert.Equal("base-only", Encoding.UTF8.GetString(vfs.ReadBytes("Data/Kitsune/base.png")!));
            Assert.Contains(vfs.Summaries, s => s.Id == "main" && s.NestedPatchDirs.Contains("Kagura Compatibility Patch"));
        }
        finally
        {
            Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public void VirtualGameDataIndex_MapsLoadedGameDataPathsWithoutFalsePositives()
    {
        string tmp = Path.Combine(Path.GetTempPath(), $"lwsmf_vgd_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        try
        {
            // Empty index must always return false.
            var empty = new VirtualGameDataIndex();
            Assert.False(empty.Exists("Data/BasicData/Game.dat"));
            Assert.False(empty.Exists("Data"));

            string programsPath = Path.Combine(tmp, "programs.json");
            File.WriteAllText(programsPath, """
            {
              "common_events": [
                { "id": 1, "title": "Boot", "slots": [] }
              ],
              "maps": [
                { "id": 2, "file": "Map002.mps", "name": "Room", "width": 10, "height": 10, "tileset_id": 0, "events": [] },
                { "id": 1008, "file": "TitleMap.mps", "name": "Title", "width": 10, "height": 10, "tileset_id": 0, "events": [] }
              ]
            }
            """);

            string dbPath = Path.Combine(tmp, "database.json");
            File.WriteAllText(dbPath, """
            {
              "cdata": { "types": [ { "data_id_method": 0, "fields": [], "row_count": 0, "rows": [] } ] },
              "database": { "types": [ { "data_id_method": 0, "fields": [], "row_count": 0, "rows": [] } ] },
              "system": { "types": [ { "data_id_method": 0, "fields": [], "row_count": 0, "rows": [] } ] },
              "game": { "title": "Test" },
              "map_tree": { "nodes": [] },
              "tilesets": [ { "name": "Base" } ]
            }
            """);

            GameDatabase? db = GameDatabase.Load(dbPath);
            Assert.NotNull(db);
            Assert.True(db!.HasCData);
            Assert.True(db.HasDataBase);
            Assert.True(db.HasSysDatabase);
            Assert.True(db.HasGameMetadata);
            Assert.True(db.HasMapTreeMetadata);
            Assert.True(db.HasTilesetsMetadata);

            var index = new VirtualGameDataIndex();
            index.RegisterLoadedPrograms(programsPath, hasCommonEvents: true);
            index.RegisterLoadedDatabase(db);

            // Positive mappings for actually loaded artifacts (case-insensitive, with or without Data/ prefix).
            Assert.True(index.Exists("Data"));
            Assert.True(index.Exists("Data/BasicData"));
            Assert.True(index.Exists("Data/BasicData/Game.dat"));
            Assert.True(index.Exists("data\\basicdata\\commonevent.dat"));
            Assert.True(index.Exists("Data/BasicData/DataBase.dat"));
            Assert.True(index.Exists("BasicData/CDataBase.dat"));
            Assert.True(index.Exists("Data/BasicData/SysDatabase.dat"));
            Assert.True(index.Exists("Data/BasicData/MapTree.dat"));
            Assert.True(index.Exists("Data/BasicData/TileSetData.dat"));
            Assert.True(index.Exists("Data/MapData"));
            Assert.True(index.Exists("Data/MapData/Map002.mps"));
            Assert.True(index.Exists("Data/MapData/titlemap.mps"));

            // Negative assertions: absent maps, unknown BasicData files, DLC/version/patch flags, and traversal.
            Assert.False(index.Exists("Data/MapData/Map999.mps"));
            Assert.False(index.Exists("Data/BasicData/NotReal.dat"));
            Assert.False(index.Exists("Data/DLC_data/dlc_end_02.jpg"));
            Assert.False(index.Exists("Data/Kagura/Kagura.png"));
            Assert.False(index.Exists("Data/Kitsune/FFFox 1.7.1.png"));
            Assert.False(index.Exists("../Data/BasicData/Game.dat"));
            Assert.False(index.Exists("C:/Data/BasicData/Game.dat"));
            Assert.False(index.Exists("Data/BasicData/Game.dat\n"));

            // Partial database without game/map_tree/tilesets must NOT claim those files exist.
            string partialDbPath = Path.Combine(tmp, "partial_db.json");
            File.WriteAllText(partialDbPath, """
            {
              "database": { "types": [ { "data_id_method": 0, "fields": [], "row_count": 0, "rows": [] } ] }
            }
            """);
            GameDatabase? partialDb = GameDatabase.Load(partialDbPath);
            Assert.NotNull(partialDb);
            var partialIndex = new VirtualGameDataIndex();
            partialIndex.RegisterLoadedDatabase(partialDb);
            Assert.True(partialIndex.Exists("Data/BasicData/DataBase.dat"));
            Assert.False(partialIndex.Exists("Data/BasicData/Game.dat"));
            Assert.False(partialIndex.Exists("Data/BasicData/CommonEvent.dat"));
            Assert.False(partialIndex.Exists("Data/BasicData/TileSetData.dat"));
            Assert.False(partialIndex.Exists("Data/MapData"));
        }
        finally
        {
            ProgramLoader.ClearCache();
            Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public async Task LanPullGenerationGate_CancelAndImmediateReconnectIsolatesGenerations()
    {
        var gate = new LanPullGenerationGate<string>();
        Assert.False(gate.IsInFlight);

        // Start generation 1.
        Assert.True(gate.TryBeginPull(out long gen1, out CancellationTokenSource? cts1));
        Assert.NotNull(cts1);
        Assert.True(gate.IsInFlight);
        Assert.False(gate.TryBeginPull(out _, out _));

        // Cancel generation 1 and immediately start generation 2 before gen1 task finishes cleanup.
        gate.CancelPull();
        Assert.False(gate.IsInFlight);
        Assert.True(cts1!.IsCancellationRequested);

        Assert.True(gate.TryBeginPull(out long gen2, out CancellationTokenSource? cts2));
        Assert.NotNull(cts2);
        Assert.True(gen2 > gen1);
        Assert.True(gate.IsInFlight);
        Assert.False(cts2!.IsCancellationRequested);

        // Delayed completion & OperationCanceledException cleanup from gen1 must NOT clobber gen2.
        await Task.Run(() =>
        {
            Assert.False(gate.TrySetCompletedResult(gen1, "stale_cancelled_gen1"));
            gate.CompleteExecution(cts1);
        });

        Assert.True(gate.IsInFlight);
        Assert.False(gate.TryTakeCompletedResult(out _));
        Assert.False(cts2.IsCancellationRequested);

        // Generation 2 completes cleanly and disposes its own CTS in finally.
        Assert.True(gate.TrySetCompletedResult(gen2, "ok_gen2"));
        gate.CompleteExecution(cts2);
        Assert.False(gate.IsInFlight);
        Assert.True(gate.TryTakeCompletedResult(out string? taken));
        Assert.Equal("ok_gen2", taken);
        Assert.False(gate.TryTakeCompletedResult(out _));
    }

    [Fact]
    public void ModVfs_InspectDirectoryHeuristics_DetectsScriptsLanguagePackAndNestedPatchDirs()
    {
        string tmp = Path.Combine(Path.GetTempPath(), $"lwsmf_dir_heur_{Guid.NewGuid():N}");
        try
        {
            string modRoot = Path.Combine(tmp, "FolderBundleMod");
            Directory.CreateDirectory(Path.Combine(modRoot, "Data", "BasicData"));
            Directory.CreateDirectory(Path.Combine(modRoot, "Compat Patch", "Data", "Kitsune"));
            File.WriteAllBytes(Path.Combine(modRoot, "Data", "BasicData", "Game.dat"), new byte[] { 1, 2, 3, 4 });
            File.WriteAllBytes(Path.Combine(modRoot, "Compat Patch", "Data", "Kitsune", "flag.png"), new byte[] { 1, 2, 3, 4 });

            ModVfs.InspectDirectoryHeuristics(modRoot, out bool hasScripts, out bool likelyLang, out List<string> nestedPatches);
            Assert.True(hasScripts);
            Assert.False(likelyLang);
            Assert.Single(nestedPatches);
            Assert.Equal("Compat Patch", nestedPatches[0]);
        }
        finally
        {
            if (Directory.Exists(tmp))
                Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public void SaveCodec_RejectsEmptyObjectAndDistinguishesIoVsCorruptVsNotFound()
    {
        // Empty JSON object missing explicit "schema" must be rejected just like ValidateSaveJson.
        Assert.Null(SaveCodec.FromJson("{}"));
        Assert.Null(SaveCodec.FromJson("{\"schema_version\":3}"));
        Assert.False(GameSession.ValidateSaveJson("{}", out _));

        string tmp = Path.Combine(Path.GetTempPath(), $"lwsmf_save_status_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        try
        {
            string missingPath = Path.Combine(tmp, "missing.json");
            SaveReadResult notFound = SaveCodec.ReadWithSource(missingPath);
            Assert.False(notFound.Ok);
            Assert.Equal(SaveReadStatus.NotFound, notFound.Status);

            string corruptPath = Path.Combine(tmp, "corrupt.json");
            File.WriteAllText(corruptPath, "{not-json");
            SaveReadResult corrupt = SaveCodec.ReadWithSource(corruptPath);
            Assert.False(corrupt.Ok);
            Assert.Equal(SaveReadStatus.CorruptOrInvalid, corrupt.Status);

            // File held exclusively must report IoError, never NotFound.
            string lockedPath = Path.Combine(tmp, "locked.json");
            SaveCodec.Write(lockedPath, new SaveState { MapId = 1, MapFile = "MapA.mps" });
            using (var lockStream = new FileStream(lockedPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                if (OperatingSystem.IsWindows())
                {
                    SaveReadResult locked = SaveCodec.ReadWithSource(lockedPath);
                    Assert.False(locked.Ok);
                    Assert.Equal(SaveReadStatus.IoError, locked.Status);
                }
            }
        }
        finally
        {
            Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public void SelfVars_ReadOnlyCopiesAndEqualWritesShareBothBanksWithoutAllocating()
    {
        var source = new SelfVars();
        var copy = new SelfVars();
        Assert.True(source.NumsSpan == copy.NumsSpan);
        Assert.True(source.StringsSpan == copy.StringsSpan);
        source.Set(0, 0);
        source.SetStr(0, null!);
        Assert.True(source.NumsSpan == copy.NumsSpan);
        Assert.True(source.StringsSpan == copy.StringsSpan);

        source.Set(17, 42);
        source.SetStr(31, "abc");
        string equalText = new string("abc".AsSpan());
        copy.CopyFrom(source);
        copy.SetStr(31, equalText);
        long before = GC.GetAllocatedBytesForCurrentThread();
        int total = 0;
        for (int i = 0; i < 600; i++)
        {
            copy.CopyFrom(source);
            total += copy.Get(17) + copy.GetStr(31).Length;
            copy.Set(17, 42);
            source.SetStr(31, equalText);
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(600 * 45, total);
        Assert.Equal(0L, allocated);
        Assert.True(source.NumsSpan == copy.NumsSpan);
        Assert.True(source.StringsSpan == copy.StringsSpan);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SelfVars_FirstWriterDetachesOnlyTheChangedBank(bool sourceWritesFirst)
    {
        var source = new SelfVars();
        source.Restore([1, 2], ["one", "two"]);
        var copy = new SelfVars();
        copy.Restore([9], ["replaced"]);
        copy.CopyFrom(source);
        var first = sourceWritesFirst ? source : copy;
        var second = sourceWritesFirst ? copy : source;
        first.Set(0, 3);
        Assert.True(first.NumsSpan != second.NumsSpan);
        Assert.True(first.StringsSpan == second.StringsSpan);
        Assert.Equal(1, second.Get(0));
        first.SetStr(0, "four");
        Assert.True(first.StringsSpan != second.StringsSpan);
        Assert.Equal("one", second.GetStr(0));
        Assert.Equal(6, second.TotalStringChars);
        second.Set(1, 5);
        second.SetStr(1, "");
        Assert.Equal(2, first.Get(1));
        Assert.Equal("two", first.GetStr(1));
        Assert.Equal(7, first.TotalStringChars);
        Assert.Equal(3, second.TotalStringChars);
        var numbers = first.NumsSpan;
        var strings = first.StringsSpan;
        first.Set(0, -1);
        first.SetStr(0, "six");
        Assert.True(numbers == first.NumsSpan);
        Assert.True(strings == first.StringsSpan);
    }

    [Fact]
    public void SelfVars_CloneRestoreAndSparseRoundTripKeepSnapshotsIndependent()
    {
        var source = new SelfVars();
        source.Restore([7, -3], ["a", null!]);
        source.Set(SelfVars.TotalSlots - 1, 12);
        source.SetStr(SelfVars.TotalSlots - 1, "last");
        var clone = source.Clone();
        Assert.True(clone.NumsSpan == source.NumsSpan);
        Assert.True(clone.StringsSpan == source.StringsSpan);
        int[] nums = clone.SnapshotNums();
        string[] strings = clone.SnapshotStrings();
        Assert.Equal(SelfVars.TotalSlots, nums.Length);
        Assert.Equal(SelfVars.TotalSlots, strings.Length);
        Assert.Equal("", strings[1]);
        var packed = EventSelfVars.Pack(1, nums, strings);
        clone.Restore(null, null);
        Assert.Equal(0, clone.Get(0));
        Assert.Equal("", clone.GetStr(0));
        Assert.Equal(0, clone.TotalStringChars);
        clone.Restore(packed);
        nums[0] = 99;
        strings[0] = "changed";
        Assert.Equal(7, source.Get(0));
        Assert.Equal("a", source.GetStr(0));
        Assert.True(source.NumsSpan.SequenceEqual(clone.NumsSpan));
        Assert.True(source.StringsSpan.SequenceEqual(clone.StringsSpan));
        Assert.Equal(5, clone.TotalStringChars);
        source.Restore(nums, strings);
        nums[0] = 1;
        strings[0] = "";
        Assert.Equal(99, source.Get(0));
        Assert.Equal("changed", source.GetStr(0));
        Assert.Equal(11, source.TotalStringChars);
        Assert.Equal("a", clone.GetStr(0));
    }

    private static (string Remainder, string Unit) PopStringUnit(string text, int mode)
    {
        var vm = new EventVm();
        vm.Vars.SetStr(0, text);
        var inst = vm.CreateInstance(Program.FromSlots(1, "split", [
            Slot.Command(122, [Magic.StrBase + 1, mode, Magic.StrBase])
        ]))!;
        int budget = 1;
        vm.StepInstance(inst, ref budget);
        return (vm.Vars.GetStr(0), vm.Vars.GetStr(1));
    }

    [Theory]
    [InlineData("")]
    [InlineData("plain")]
    [InlineData("字😀")]
    [InlineData(@"ab\")]
    [InlineData(@"\\")]
    [InlineData(@"\name")]
    [InlineData(@"abc\c[1]")]
    [InlineData(@"A\c[1]😀\n[]Z")]
    [InlineData(@"\a[\a[\a[")]
    [InlineData(@"\a[\a[1]")]
    [InlineData(@"\a[1]\a[2]\a[")]
    [InlineData(@"\a[\a[\name")]
    [InlineData(@"\a[abc😀")]
    [InlineData(@"\a[\a[]]\a[1]x\9")]
    public void LastUnitMatchesRepeatedFirstUnitSplits(string text)
    {
        for (int end = 0; end <= text.Length; end++)
        {
            string input = text[..end];
            string rest = input, last = "";
            while (rest.Length > 0)
            {
                int length = rest.Length;
                (rest, last) = PopStringUnit(rest, 0x0401);
                Assert.True(rest.Length < length);
            }
            Assert.Equal((input[..(input.Length - last.Length)], last), PopStringUnit(input, 0x0501));
        }
    }

    [Fact]
    public void LastUnitScansLongUnclosedArgumentsInLinearTime()
    {
        string input = new StringBuilder().Insert(0, @"\a[", 340_000).ToString();
        var timer = Stopwatch.StartNew();
        var (rest, last) = PopStringUnit(input, 0x0501);
        timer.Stop();
        Assert.Equal("[", last);
        Assert.Equal(input[..^1], rest);
        Assert.True(timer.Elapsed < TimeSpan.FromSeconds(1), $"Unclosed argument scan took {timer.Elapsed}.");
    }

    [Fact]
    public void SelfVars_ShortLivedReadOnlyInstancesNeverAllocatePerInstanceBanks()
    {
        var vm = new EventVm();
        var program = Program.FromSlots(216, "reader", [Slot.Command(104)]);
        var bank = vm.CommonSelf[program.Id] = new SelfVars();
        bank.Restore([7], ["abc"]);
        var numbers = bank.NumsSpan;
        var strings = bank.StringsSpan;
        vm.CreateInstance(program);
        vm.StepFrame();

        const int count = 600;
        int shared = 0;
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < count; i++)
        {
            var inst = vm.CreateInstance(program)!;
            if (inst.Self.NumsSpan == numbers && inst.Self.StringsSpan == strings) shared++;
            vm.StepFrame();
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(count, shared);
        Assert.Empty(vm.Instances);
        Assert.True(bank.NumsSpan == numbers && bank.StringsSpan == strings);
        Assert.True(allocated < count * SelfVars.TotalSlots * sizeof(int),
            $"Read-only events allocated {allocated} bytes for {count} starts and completions.");
    }

    [Fact]
    public void SelfVars_RestoreClampsToBudgetAndEqualTruncatedWritesKeepSharing()
    {
        string chunk = new string('a', EventVm.MaxStringChars);
        int fullSlots = (int)(Variables.MaxTotalStringChars / chunk.Length);
        var values = new string[fullSlots + 2];
        Array.Fill(values, chunk);
        values[0] = chunk[..^2];
        var source = new SelfVars();
        source.Restore(null, values);
        Assert.Equal(Variables.MaxTotalStringChars, source.TotalStringChars);
        Assert.Equal("aa", source.GetStr(fullSlots));
        Assert.Equal("", source.GetStr(fullSlots + 1));
        var copy = source.Clone();
        long before = GC.GetAllocatedBytesForCurrentThread();
        copy.SetStr(fullSlots, "aab");
        Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - before);
        Assert.True(source.StringsSpan == copy.StringsSpan);
        copy.SetStr(fullSlots, "bbb");
        Assert.Equal("bb", copy.GetStr(fullSlots));
        Assert.Equal("aa", source.GetStr(fullSlots));
        Assert.Equal(Variables.MaxTotalStringChars, copy.TotalStringChars);
    }

    [Fact]
    public void SelfVars_SharedStringsCountOncePerLiveAndPersistedBank()
    {
        var vm = new EventVm();
        var program = Program.FromSlots(72, "budget", []);
        var bank = vm.CommonSelf[program.Id] = new SelfVars();
        string chunk = new string('a', EventVm.MaxStringChars);
        int slots = (int)(Variables.MaxTotalStringChars / (3 * chunk.Length));
        vm.Vars.SetSysStr(0, chunk);
        for (int i = 0; i < slots; i++) bank.SetStr(i, chunk);
        var first = vm.CreateInstance(program)!;
        var second = vm.CreateInstance(program)!;
        vm.StoreStr(first, Magic.SelfBase + slots, "test");
        Assert.Equal("", first.Self.GetStr(slots));
        Assert.True(first.Self.StringsSpan == second.Self.StringsSpan);
        second.Self.SetStr(0, chunk[..^2]);
        vm.StoreStr(first, Magic.SelfBase + slots, "test");
        Assert.Equal("te", first.Self.GetStr(slots));
        Assert.Equal("", second.Self.GetStr(slots));
        Assert.Equal(Variables.MaxTotalStringChars, first.Self.TotalStringChars + second.Self.TotalStringChars
            + bank.TotalStringChars + vm.Vars.TotalStringChars);
        Assert.Equal(slots * chunk.Length, bank.TotalStringChars);
        Assert.True(first.Self.NumsSpan == second.Self.NumsSpan);
    }

    private static void FillGlobalStrings(EventVm vm, int free)
    {
        string chunk = new('g', EventVm.MaxStringChars);
        int slots = (int)(Variables.MaxTotalStringChars / chunk.Length);
        for (int i = 0; i < slots - 1; i++) vm.Vars.SetStr(i, chunk);
        vm.Vars.SetSysStr(0, chunk[..^free]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CallArgumentsAndOpcodeWritesUseRemainingVmCapacity(bool opcodeCall)
    {
        var vm = new EventVm();
        FillGlobalStrings(vm, 3);
        vm.RegisterProgram(Program.FromSlots(7, "child", []));
        Instance child;
        if (opcodeCall)
        {
            var parent = vm.CreateInstance(Program.FromSlots(8, "parent", [
                Slot.Command(210, [500_007, 0x3020, 0, 0], ["", "abcd", "ef"])
            ]))!;
            int budget = 1;
            Assert.Equal(Signal.Call, vm.StepInstance(parent, ref budget));
            child = vm.FindInstance(parent.Wait.ChildId)!;
        }
        else
        {
            child = vm.StartEventWithArgs(7, [], ["abcd", "ef"])!;
        }
        Assert.Equal("abc", child.Self.GetStr(Magic.SelfArgBase + 5));
        Assert.Empty(child.Self.GetStr(Magic.SelfArgBase + 6));
        Assert.Equal(Variables.MaxTotalStringChars, vm.TotalStringChars);
        vm.StoreStr(child, Magic.SelfBase + 5, "blocked");
        Assert.Empty(child.Self.GetStr(5));
        Variables alias = vm.Vars;
        alias.SetStr(80, "blocked");
        Assert.Empty(alias.GetStr(80));
        vm.StopAll();
        vm.Vars.SetStr(80, "free");
        Assert.Equal("fre", vm.Vars.GetStr(80));
    }

    [Fact]
    public void CompletedCommonBanksShareOneLimitAndReleaseReplacedValues()
    {
        var vm = new EventVm();
        string chunk = new('x', EventVm.MaxStringChars);
        for (int id = 1; id <= 65; id++)
        {
            vm.RegisterProgram(Program.FromSlots(id, "write", []));
            vm.StartEventWithArgs(id, [], [chunk]);
            vm.ReapFinished();
        }
        Assert.Empty(vm.Instances);
        Assert.Equal(Variables.MaxTotalStringChars, vm.TotalStringChars);
        Assert.Same(chunk, vm.CommonSelf[64].GetStr(Magic.SelfArgBase + 5));
        Assert.Equal(0, vm.CommonSelf[65].TotalStringChars);
        vm.Vars.SetSysStr(0, "blocked");
        Assert.Empty(vm.Vars.GetSysStr(0));
        var old = vm.CommonSelf[1];
        vm.CommonSelf[1] = new SelfVars();
        old.SetStr(0, "detached");
        vm.StartEventWithArgs(65, [], [chunk]);
        vm.StopCommonEvents(65);
        Assert.Same(chunk, vm.CommonSelf[65].GetStr(Magic.SelfArgBase + 5));
        Assert.Equal(Variables.MaxTotalStringChars, vm.TotalStringChars);
        vm.CommonSelf.Clear();
        Assert.Equal(0, vm.TotalStringChars);
        vm.Vars.SetSysStr(0, "available");
        Assert.Equal("available", vm.Vars.GetSysStr(0));
    }

    [Fact]
    public void RestoreCopyStopAndCompletionBalanceTheSharedBudget()
    {
        var vm = new EventVm();
        FillGlobalStrings(vm, 9);
        var program = Program.FromSlots(7, "copy", []);
        var bank = vm.CommonSelf[7] = new SelfVars();
        bank.Restore([42], ["abcdef"]);
        var live = vm.CreateInstance(program)!;
        Assert.Equal("abc", live.Self.GetStr(0));
        Assert.Equal(42, live.Self.Get(0));
        Assert.Equal("abcdef", bank.GetStr(0));
        vm.ReapFinished();
        Assert.Same(bank, vm.CommonSelf[7]);
        Assert.Equal("abc", bank.GetStr(0));
        Assert.Equal(Variables.MaxTotalStringChars - 6, vm.TotalStringChars);
        var restored = new Instance { Id = 50, EventId = 7, Program = program, SelfPolicy = SelfBankPolicy.PersistentOnFinishOnly };
        restored.Self.Restore(null, ["1234", "56789"]);
        vm.RestoreInstance(restored);
        Assert.Equal("56", restored.Self.GetStr(1));
        Assert.Equal(Variables.MaxTotalStringChars, vm.TotalStringChars);
        vm.StopInstance(50);
        restored.Self.SetStr(1, "");
        Assert.Equal(Variables.MaxTotalStringChars - 6, vm.TotalStringChars);
        bank.Restore(null, ["1234567890"]);
        Assert.Equal("123456789", bank.GetStr(0));
        vm.Vars.Clear();
        Assert.Equal(9, vm.TotalStringChars);
        vm.CommonSelf.Remove(7);
        Assert.Equal(0, vm.TotalStringChars);
    }

    [Fact]
    public void LoadingAndResettingASessionReleaseThePreviousBanks()
    {
        string dir = AuditTestFixtures.CreateTempDir("session_strings");
        try
        {
            string data = Path.Combine(dir, "programs.json");
            File.WriteAllText(data, """
                { "common_events": [], "maps": [
                    { "id": 1005, "file": "A.mps", "width": 5, "height": 5, "events": [] },
                    { "id": 1008, "file": "TitleMap.mps", "width": 5, "height": 5,
                      "events": [{ "id": 2, "page": 0, "page_count": 1, "slots": [{ "op": 0 }] }] }
                ] }
                """);
            string slot = Path.Combine(dir, "save_01.json");
            var host = new FakeVmSession();
            var vm = host.Vm;
            vm.RegisterProgram(Program.FromSlots(7, "waiting", [Slot.Command(180, [10])]));
            var session = new GameSession(host, new FakeGameSessionView(), data, slot);
            SaveCodec.Write(slot, new SaveState { MapId = 1005, MapFile = "A.mps", StrVars = ["abc"], SysStrVars = ["de"] });
            Assert.True(session.LoadGameFrom(slot));
            vm.StartEventWithArgs(7, [], ["live"]);
            vm.CommonSelf[7] = new SelfVars();
            vm.CommonSelf[7].SetStr(0, "bank");
            Assert.True(session.SaveGameTo(slot));
            vm.StopAll();
            vm.Vars.Clear();
            var full = new string[64];
            Array.Fill(full, new string('x', EventVm.MaxStringChars));
            vm.CommonSelf[7].Restore(null, full);
            Assert.Equal(Variables.MaxTotalStringChars, vm.TotalStringChars);
            Assert.True(session.LoadGameFrom(slot));
            Assert.Equal(13, vm.TotalStringChars);
            Assert.Equal("abc", vm.Vars.GetStr(0));
            Assert.Equal("de", vm.Vars.GetSysStr(0));
            Assert.Equal("bank", vm.CommonSelf[7].GetStr(0));
            Assert.Equal("live", Assert.Single(vm.Instances).Self.GetStr(Magic.SelfArgBase + 5));
            Assert.True(session.StartTitle());
            Assert.Equal(0, vm.TotalStringChars);
            FillGlobalStrings(vm, 0);
            Assert.Equal(Variables.MaxTotalStringChars, vm.Vars.TotalStringChars);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void EmptySelfBanksStaySharedAcrossSpawnsWithNoRemainingCapacity()
    {
        var vm = new EventVm();
        FillGlobalStrings(vm, 0);
        var empty = new SelfVars();
        vm.RegisterProgram(Program.FromSlots(7, "empty", []));
        string[] args = ["blocked"];
        vm.StartEventWithArgs(7, [], args);
        vm.StopAll();
        long before = GC.GetAllocatedBytesForCurrentThread();
        int shared = 0;
        for (int i = 0; i < 512; i++)
        {
            var inst = vm.StartEventWithArgs(7, [], args)!;
            if (empty.NumsSpan == inst.Self.NumsSpan && empty.StringsSpan == inst.Self.StringsSpan) shared++;
            vm.StopAll();
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(512, shared);
        Assert.True(allocated < 512 * 512, $"Empty spawns allocated {allocated} bytes.");
        Assert.Equal(Variables.MaxTotalStringChars, vm.TotalStringChars);
    }

    [Fact]
    public void EventSelfVars_MergesDenseAndSparseWithoutWipingDenseSlots()
    {
        var bank = new EventSelfVars
        {
            Id = 7,
            Nums = new[] { 10, 20, 30 },
            Strings = new[] { "a", "b", "c" },
            NumMap = new Dictionary<int, int> { [1] = 200, [5] = 55 },
            StrMap = new Dictionary<int, string> { [0] = "A", [4] = "E" },
        };

        int[] nums = bank.ExpandNums();
        Assert.Equal(6, nums.Length);
        Assert.Equal(10, nums[0]);
        Assert.Equal(200, nums[1]);
        Assert.Equal(30, nums[2]);
        Assert.Equal(0, nums[3]);
        Assert.Equal(55, nums[5]);

        string[] strs = bank.ExpandStrings();
        Assert.Equal(5, strs.Length);
        Assert.Equal("A", strs[0]);
        Assert.Equal("b", strs[1]);
        Assert.Equal("c", strs[2]);
        Assert.Equal("", strs[3]);
        Assert.Equal("E", strs[4]);

        // Opcode 222 write against a legacy dense bank must preserve untouched dense indices.
        var state = new SaveState();
        state.CommonSelf.Add(new EventSelfVars
        {
            Id = 42,
            Nums = new[] { 11, 22, 33 },
            Strings = new[] { "x", "y" },
        });
        Assert.True(SaveSlotStore.WriteSaveAddress(state, new SaveOp
        {
            Opcode = 222,
            Address = Magic.SelfBase + 4,
            Value = 99,
            Owner = 42,
            OwnerIsCommon = true,
        }));
        Assert.True(SaveSlotStore.WriteSaveAddress(state, new SaveOp
        {
            Opcode = 222,
            Address = Magic.SelfBase + 5,
            IsString = true,
            StringValue = "z",
            Owner = 42,
            OwnerIsCommon = true,
        }));
        int[] expandedAfter222 = state.CommonSelf[0].ExpandNums();
        Assert.Equal(11, expandedAfter222[0]);
        Assert.Equal(22, expandedAfter222[1]);
        Assert.Equal(33, expandedAfter222[2]);
        Assert.Equal(99, expandedAfter222[4]);
        string[] expandedStrsAfter222 = state.CommonSelf[0].ExpandStrings();
        Assert.Equal("x", expandedStrsAfter222[0]);
        Assert.Equal("y", expandedStrsAfter222[1]);
        Assert.Equal("z", expandedStrsAfter222[5]);
    }

    [Fact]
    public void SaveSlotStore_RefusesToOverwriteCorruptSystemOrSlotOn222AndSync()
    {
        string tmp = Path.Combine(Path.GetTempPath(), $"lwsmf_corrupt_protect_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        try
        {
            string savePath = Path.Combine(tmp, "save_01.json");
            string systemPath = Path.Combine(tmp, "System.json");
            const string corruptPayload = "{corrupt_user_data_must_remain";
            File.WriteAllText(systemPath, corruptPayload);
            File.WriteAllText(savePath, corruptPayload);

            var vm = new FakeVmSession();
            var view = new FakeGameSessionView();
            var store = new SaveSlotStore(vm, view, savePath);

            store.SyncSystemSlotMarkers(1);
            Assert.Equal(corruptPayload, File.ReadAllText(systemPath));
            Assert.Contains("refused", view.LastStatus, StringComparison.OrdinalIgnoreCase);

            store.HandleSaveLoad(
                new SaveOp { Opcode = 222, File = new SaveTarget(1), Address = Magic.VarBase + 5, Value = 123 },
                frames: 10,
                _ => { },
                _ => { },
                (_, _) => true);
            Assert.Equal(corruptPayload, File.ReadAllText(savePath));
            Assert.Contains("refused", view.LastStatus, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public void Opcode220Save_AdvancesPcBeforeHostSaveLoad()
    {
        var vm = new EventVm();
        int? observedPcDuringSave = null;
        Instance? running = null;
        vm.Host = new CallbackHost(op =>
        {
            if (op.Opcode == 220 && op.Mode == 0 && running != null)
            {
                observedPcDuringSave = running.Pc;
            }
            return null;
        });

        var prog = new Program
        {
            Id = 435,
            Title = "AutoSave",
            SelfBase = Program.CommonSelfBase,
            Slots =
            {
                // op 220: params[0]=0 (save mode), params[1]=1 (slot 1), params[2]=0
                new Slot { Opcode = 220, Params = new[] { 0, 1, 0 }, Strings = Array.Empty<string>() },
                new Slot { Opcode = 121, Params = new[] { Magic.VarBase + 10, 77, 0, 0 }, Strings = Array.Empty<string>() },
            }
        };
        vm.RegisterProgram(prog);
        running = vm.CreateInstance(435);
        Assert.NotNull(running);

        int budget = 100;
        vm.RunInstances(ref budget);

        Assert.Equal(1, observedPcDuringSave);
        Assert.Equal(77, vm.Vars.Get(10));
    }

    [Fact]
    public void GameSession_HasForegroundInstanceMatchesStackSignatureWithoutAllocating()
    {
        var host = new FakeVmSession();
        var session = new GameSession(host, new FakeGameSessionView(), "programs.json", "save_01.json");
        var vm = host.Vm;
        vm.RegisterProgram(Program.FromSlots(1, "Event", [Slot.Command(172)]));

        void CheckForeground(bool expected)
        {
            Assert.Equal(expected, !string.IsNullOrEmpty(session.GetForegroundStackSignature()));
            Assert.Equal(expected, session.HasForegroundInstance());
        }

        CheckForeground(false);
        vm.StartEventWithArgs(1, [], [], parallel: true);
        CheckForeground(false);
        var foreground = vm.CreateInstance(1)!;
        CheckForeground(true);

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++)
            session.HasForegroundInstance();
        Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - before);

        foreground.Pc = foreground.Program.Len;
        Assert.False(vm.ForegroundBusy());
        CheckForeground(true);
        vm.StopAll();
        CheckForeground(false);
    }

    private sealed class ChoiceGame : IDisposable
    {
        private readonly string _dir = AuditTestFixtures.CreateTempDir("choice");
        private readonly Program _route;
        private string Programs => Path.Combine(_dir, "programs.json");
        private string SlotPath => Path.Combine(_dir, "save_01.json");

        public ChoiceGame(bool allowCancel = false)
        {
            File.WriteAllText(Programs, """
                { "common_events": [], "maps": [
                    { "id": 1005, "file": "A.mps", "width": 5, "height": 5, "events": [] }
                ] }
                """);
            SaveCodec.Write(SlotPath, new SaveState { MapId = 1005, MapFile = "A.mps" });
            _route = Program.FromSlots(7, "Route", [
                Slot.Command(101, [], ["Which way?"]),
                Slot.Command(102, [allowCancel ? 2 : 0x12], ["Left", "Right"]),
                Slot.Command(401, [2]),
                Slot.Command(121, [Magic.VarBase + 1, 11, 0, 0]),
                Slot.Command(401, [3]),
                Slot.Command(121, [Magic.VarBase + 1, 22, 0, 0]),
                Slot.Command(421),
                Slot.Command(121, [Magic.VarBase + 1, 33, 0, 0]),
                Slot.Command(499),
            ]);
        }

        public (GameSession Session, FakeVmSession Host) Start(bool resume = false)
        {
            var host = new FakeVmSession();
            var session = new GameSession(host, new FakeGameSessionView(), Programs, SlotPath);
            host.Session = session;
            host.Vm.RegisterProgram(_route);
            if (resume)
            {
                Assert.True(session.LoadBgResume());
            }
            else
            {
                Assert.True(session.LoadGameFrom(SlotPath));
                host.Vm.CreateInstance(_route.Id);
                session.AdvanceFrame();
                Assert.True(session.HasChoices);
            }
            Assert.NotEqual("title", session.Phase);
            Assert.Equal(WaitStateKind.Choice, Assert.Single(host.Vm.Instances).Wait.Kind);
            return (session, host);
        }

        public void Dispose() => Directory.Delete(_dir, recursive: true);
    }

    [Theory]
    [InlineData(0, 11)]
    [InlineData(1, 22)]
    public void BackgroundResume_DeliversUnpolledChoiceOnceEvenAfterAnotherPause(int index, int expected)
    {
        using var game = new ChoiceGame();
        var (session, host) = game.Start();
        session.PickChoice(index);
        Assert.False(host.IsWaitingForChoice());
        Assert.True(session.SaveBgResume());
        Assert.Equal(WaitStateKind.Choice, Assert.Single(host.Vm.Instances).Wait.Kind);
        Assert.Equal(index, host.PendingChoiceReply?.Index);
        Assert.Equal(0, host.Vm.Vars.Get(1));

        var (restored, restoredHost) = game.Start(resume: true);
        Assert.False(restored.HasChoices);
        Assert.False(restoredHost.IsWaitingForChoice());
        Assert.Equal(index, restoredHost.PendingChoiceReply?.Index);
        Assert.True(restored.SaveBgResume());
        var (resumed, resumedHost) = game.Start(resume: true);
        resumed.AdvanceFrame();
        Assert.Equal(expected, resumedHost.Vm.Vars.Get(1));
        Assert.False(resumedHost.Vm.ForegroundBusy());
        Assert.Null(resumedHost.PendingChoiceReply);
    }

    [Fact]
    public void BackgroundResume_PreservesAnUnpolledCancellation()
    {
        using var game = new ChoiceGame(allowCancel: true);
        var (session, _) = game.Start();
        Assert.True(session.ChoiceAllowsCancel);
        session.CancelChoice();
        Assert.True(session.SaveBgResume());
        var (resumed, host) = game.Start(resume: true);
        Assert.False(resumed.HasChoices);
        Assert.True(host.PendingChoiceReply?.IsCancel);
        resumed.AdvanceFrame();
        Assert.Equal(33, host.Vm.Vars.Get(1));
        Assert.False(host.Vm.ForegroundBusy());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void BackgroundResume_CancelsChoiceWithoutDialogueOrLabels(bool missingDialogue)
    {
        using var game = new ChoiceGame();
        var (session, _) = game.Start();
        var state = Assert.IsType<SaveState>(session.BuildSaveState());
        state.Dialogue = missingDialogue ? null : new SavedDialogue();
        SaveCodec.Write(session.BgResumePath(), state);

        var (resumed, host) = game.Start(resume: true);
        Assert.False(resumed.HasChoices);
        resumed.AdvanceFrame();
        Assert.Equal(33, host.Vm.Vars.Get(1));
        Assert.False(host.Vm.ForegroundBusy());
        Assert.Null(host.PendingChoiceReply);
    }

    [Fact]
    public void BackgroundResume_ReopensUnansweredChoiceWithPromptAndCancelPolicy()
    {
        using var game = new ChoiceGame();
        var (session, _) = game.Start();
        Assert.True(session.SaveBgResume());
        var (resumed, host) = game.Start(resume: true);
        resumed.AdvanceFrame();
        Assert.True(resumed.HasChoices);
        Assert.True(host.IsWaitingForChoice());
        Assert.False(resumed.ChoiceAllowsCancel);
        Assert.Equal(new[] { "Left", "Right" }, host.GetCurrentChoices());
        Assert.Equal("Which way?", resumed.BuildSaveState()?.Dialogue?.Message);
        Assert.Equal(WaitStateKind.Choice, Assert.Single(host.Vm.Instances).Wait.Kind);
        resumed.PickChoice(1);
        resumed.AdvanceFrame();
        Assert.Equal(22, host.Vm.Vars.Get(1));
        Assert.False(host.Vm.ForegroundBusy());
    }

    [Fact]
    public void SaveCodec_PendingChoiceIndexIsOptionalAndBoundedBySavedLabels()
    {
        var dialogue = new SavedDialogue { Choices = ["Left", "Right"] };
        var state = new SaveState { MapId = 1005, MapFile = "A.mps", Dialogue = dialogue };
        string open = SaveCodec.ToJson(state);
        Assert.DoesNotContain("pending_choice_index", open);
        Assert.Null(Assert.IsType<SavedDialogue>(SaveCodec.FromJson(open)?.Dialogue).PendingChoiceIndex);
        dialogue.PendingChoiceIndex = 0;
        Assert.Equal(0, SaveCodec.FromBytes(SaveCodec.ToBytes(state))?.Dialogue?.PendingChoiceIndex);
        foreach (int invalid in new[] { -1, 2, int.MaxValue })
        {
            dialogue.PendingChoiceIndex = invalid;
            Assert.Null(SaveCodec.FromJson(SaveCodec.ToJson(state)));
        }
    }

    [Fact]
    public void GameSession_RecoveryProtectsBgResumeAndPersistsInputAndSelfPolicyAndWarnsDroppedCoroutines()
    {
        string tmp = Path.Combine(Path.GetTempPath(), $"lwsmf_session_f2_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        try
        {
            string programsPath = Path.Combine(tmp, "programs.json");
            File.WriteAllText(programsPath, """
            {
              "common_events": [
                {
                  "id": 10,
                  "title": "KeepMe",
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
            string slot5Path = Path.Combine(saveDir, "save_05.json");
            string bgPath = Path.Combine(saveDir, GameSession.BgResumeFileName);

            var vm = new FakeVmSession();
            vm.Vm.RegisterProgram(ProgramLoader.LoadCommonEvents(programsPath)[10]);
            var view = new FakeGameSessionView();
            var session = new GameSession(vm, view, programsPath, slot1Path);

            // 1. File import rejects a non-existent map before touching slots or System.json.
            var badMapState = new SaveState { MapId = 99999, MapFile = "GhostMap.mps", PlayFrames = 120 };
            string badMapPath = Path.Combine(tmp, "bad-map.json");
            SaveCodec.Write(badMapPath, badMapState);
            Assert.False(session.ImportSaveFileToSlot(badMapPath, 2, out string badMapErr));
            Assert.Contains("不存在", badMapErr, StringComparison.Ordinal);
            Assert.False(File.Exists(Path.Combine(saveDir, "save_02.json")));
            Assert.False(File.Exists(Path.Combine(saveDir, "System.json")));

            // 2. bg_resume newer than slot 01 wins LoadLatestRecoverySave; slot 05 newer than slot 01 wins when bg_resume fails.
            var s1 = new SaveState { MapId = 1005, MapFile = "SampleMapA.mps", SavedAt = "2026-12-01T10:00:00Z", Vars = new List<int> { 0, 111 } };
            var s5 = new SaveState { MapId = 1005, MapFile = "SampleMapA.mps", SavedAt = "2026-12-01T11:00:00Z", Vars = new List<int> { 0, 555 } };
            var bgValid = new SaveState { MapId = 1005, MapFile = "SampleMapA.mps", SavedAt = "2026-12-01T12:00:00Z", Vars = new List<int> { 0, 999 } };
            SaveCodec.Write(slot1Path, s1);
            SaveCodec.Write(slot5Path, s5);
            SaveCodec.Write(bgPath, bgValid);
            File.SetLastWriteTimeUtc(slot1Path, new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc));
            File.SetLastWriteTimeUtc(slot5Path, new DateTime(2026, 12, 1, 11, 0, 0, DateTimeKind.Utc));
            File.SetLastWriteTimeUtc(bgPath, new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc));

            Assert.True(session.HasAnyRecoverySave());
            Assert.True(session.LoadLatestRecoverySave());
            Assert.Equal(999, vm.Vm.Vars.Get(1));
            // Cleared only AFTER successful bg_resume recovery.
            Assert.False(File.Exists(bgPath));

            // If bg_resume points to a missing map and fails recovery, recovery falls back to slot 05
            // and MUST preserve the newer bg_resume.json intact on disk.
            var bgBadMap = new SaveState { MapId = 99999, MapFile = "Missing.mps", SavedAt = "2026-12-01T13:00:00Z" };
            SaveCodec.Write(bgPath, bgBadMap);
            File.SetLastWriteTimeUtc(bgPath, new DateTime(2026, 12, 1, 13, 0, 0, DateTimeKind.Utc));

            Assert.True(session.LoadLatestRecoverySave());
            Assert.Equal(555, vm.Vm.Vars.Get(1));
            Assert.True(File.Exists(bgPath));

            // 3. InputState and SelfPolicy round-trip across BuildSaveState -> SaveCodec -> LoadGameFrom.
            vm.Vm.RestoreInputState(basicMoveDeny: 0x0F, basicAllDeny: 0x30, deviceDeny: true, autoKeys: 0x05, autoKeysTtl: 2);
            Instance? eph = vm.Vm.CreateInstance(10, selfPolicy: SelfBankPolicy.Ephemeral);
            Assert.NotNull(eph);
            eph!.Wait.WaitForFrames(5);
            string roundTripPath = Path.Combine(saveDir, "save_03.json");
            Assert.True(session.SaveGameTo(roundTripPath, 3));

            vm.Vm.ResetInputPermissions();
            Assert.True(session.LoadGameFrom(roundTripPath, preserveBgResume: true));
            Assert.Equal(0x0Fu, vm.Vm.BasicMoveDeny);
            Assert.Equal(0x30u, vm.Vm.BasicAllDeny);
            Assert.True(vm.Vm.DeviceDeny);
            Assert.Equal(0x05u, vm.Vm.AutoKeys);
            Assert.Equal(2, vm.Vm.AutoKeysTtl);
            Instance? restoredEph = vm.Vm.Instances.Find(i => i.EventId == 10);
            Assert.NotNull(restoredEph);
            Assert.Equal(SelfBankPolicy.Ephemeral, restoredEph!.SelfPolicy);

            // 4. Unrecoverable coroutine populates LastLoadWarning and LastSaveAudit.DroppedCoroutines.
            var degraded = new SaveState
            {
                MapId = 1005,
                MapFile = "SampleMapA.mps",
                Instances =
                {
                    new SavedInstance { Id = 1, EventId = 9999, Kind = "ce", Pc = 0 },
                    new SavedInstance { Id = 2, EventId = 10, Kind = "ce", Pc = 99 },
                }
            };
            string degradedPath = Path.Combine(saveDir, "save_04.json");
            SaveCodec.Write(degradedPath, degraded);
            Assert.True(session.LoadGameFrom(degradedPath, preserveBgResume: true));
            Assert.Contains("降级", session.LastLoadWarning, StringComparison.Ordinal);
            Assert.NotNull(session.LastSaveAudit);
            Assert.Equal(2, session.LastSaveAudit!.DroppedCoroutines.Count);
        }
        finally
        {
            ProgramLoader.ClearCache();
            Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public void CoreCs_HasNoReverseDependencyOnPresentationOrGodot()
    {
        // Locate godot/core_cs relative to the test assembly output directory.
        DirectoryInfo? dir = new DirectoryInfo(AppContext.BaseDirectory);
        string? coreCsDir = null;
        while (dir != null)
        {
            string candidate = Path.Combine(dir.FullName, "godot", "core_cs");
            if (Directory.Exists(candidate))
            {
                coreCsDir = candidate;
                break;
            }
            dir = dir.Parent;
        }
        Assert.NotNull(coreCsDir);
        foreach (string csFile in Directory.GetFiles(coreCsDir!, "*.cs", SearchOption.AllDirectories))
        {
            string text = File.ReadAllText(csFile);
            Assert.DoesNotContain("using Lwsmf.Presentation", text, StringComparison.Ordinal);
            Assert.DoesNotContain("using Godot", text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void WolfDataLoader_ParseDatabase_RejectsZeroColumnRowAmplification()
    {
        using var ms = new MemoryStream();
        using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
        {
            // Magic: 00 57 00 00 4F 4C 00 46 4D 00 + version_header + "DB" + 0xC2
            bw.Write(new byte[] { 0x00, 0x57, 0x00, 0x00, 0x4F, 0x4C, 0x00, 0x46, 0x4D, 0x00 });
            bw.Write((byte)0x00);
            bw.Write(new byte[] { 0x44, 0x42 });
            bw.Write((byte)0xC2);
            bw.Write((uint)10); // 10 types * 50,000 zero-col rows = 500,000 > MaxTotalDbRows (200,000)
            for (int t = 0; t < 10; t++)
            {
                bw.Write(new byte[] { 0xFE, 0xFF, 0xFF, 0xFF });
                bw.Write((uint)0); // dataIdMethod
                bw.Write((uint)0); // 0 fields -> minRowBytes == 0
                bw.Write((uint)50_000); // rowCount
            }
            bw.Write((byte)0xC2);
        }
        Assert.Throws<InvalidDataException>(() => WolfDataLoader.ParseDatabase(ms.ToArray()));
    }

    [Fact]
    public void ModVfs_InspectZip_PreflightRejectsExcessiveEntryCount()
    {
        string tmp = Path.Combine(Path.GetTempPath(), $"lwsmf_zip_preflight_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        try
        {
            string zipPath = Path.Combine(tmp, "bomb_entries.zip");
            using (var ms = new MemoryStream())
            using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
            {
                // ZIP64 EOCD record (56 bytes) at offset 0 declaring 200,000 entries.
                bw.Write(new byte[] { 0x50, 0x4B, 0x06, 0x06 });
                bw.Write((ulong)44);
                bw.Write((ushort)45);
                bw.Write((ushort)45);
                bw.Write((uint)0);
                bw.Write((uint)0);
                bw.Write((ulong)200_000);
                bw.Write((ulong)200_000);
                bw.Write((ulong)0);
                bw.Write((ulong)0);
                // ZIP64 EOCD locator (20 bytes) pointing to offset 0.
                bw.Write(new byte[] { 0x50, 0x4B, 0x06, 0x07 });
                bw.Write((uint)0);
                bw.Write((ulong)0);
                bw.Write((uint)1);
                // Standard EOCD (22 bytes) with 0xFFFF ZIP64 sentinel.
                bw.Write(new byte[] { 0x50, 0x4B, 0x05, 0x06 });
                bw.Write((ushort)0);
                bw.Write((ushort)0);
                bw.Write((ushort)0xFFFF);
                bw.Write((ushort)0xFFFF);
                bw.Write((uint)0xFFFFFFFF);
                bw.Write((uint)0xFFFFFFFF);
                bw.Write((ushort)0);
                File.WriteAllBytes(zipPath, ms.ToArray());
            }

            ModZipInspectionResult res = ModVfs.InspectZipArchive(zipPath);
            Assert.False(res.Ok);
            Assert.Contains("上限", res.Error);
        }
        finally
        {
            Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public void ModVfs_TryExtractNestedPatchZip_CleansTempFileOnFailure()
    {
        string tmp = Path.Combine(Path.GetTempPath(), $"lwsmf_patch_clean_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        try
        {
            string modDir = Path.Combine(tmp, "mod_dir");
            string patchData = Path.Combine(modDir, "OptPatch", "Data");
            Directory.CreateDirectory(patchData);
            File.WriteAllBytes(Path.Combine(patchData, "ok.txt"), Encoding.UTF8.GetBytes("ok"));
            string destZip = Path.Combine(tmp, "out_patch.zip");

            bool ok = ModVfs.TryExtractNestedPatchZip(modDir, isZip: false, "MissingPatch", destZip, out _, out string err);
            Assert.False(ok);
            Assert.NotEmpty(err);
            Assert.Empty(Directory.GetFiles(tmp, "*.tmp"));
        }
        finally
        {
            Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public void DbValue_CachesSmallIntRangeAndAvoidsHarvestAllocations()
    {
        for (int v = -1; v <= 256; v++)
        {
            DbValue a = DbValue.FromInt(v);
            DbValue b = DbValue.FromInt(v);
            Assert.Same(a, b);
            Assert.False(a.IsString);
            Assert.Equal(v, a.Num);
            Assert.Equal("", a.Str);
        }

        DbValue below = DbValue.FromInt(-2);
        DbValue above = DbValue.FromInt(257);
        Assert.Equal(-2, below.Num);
        Assert.Equal(257, above.Num);
        Assert.NotSame(below, DbValue.FromInt(-2));
        Assert.NotSame(above, DbValue.FromInt(257));

        Assert.Same(DbValue.EmptyString, DbValue.FromString(null));
        Assert.Same(DbValue.EmptyString, DbValue.FromString(""));
        Assert.Equal("skill", DbValue.FromString("skill").Str);

        string tmp = CreateTempTestDir("dbcache");
        try
        {
            string dbPath = Path.Combine(tmp, "database.json");
            File.WriteAllText(dbPath, """
            {
              "cdata": { "types": [] },
              "database": { "types": [] },
              "system": { "types": [] }
            }
            """);
            GameDatabase db = GameDatabase.Load(dbPath)!;
            void WriteCursor(int val) => db.Execute(new DbOp
            {
                Container = DbContainer.CData,
                Direction = DbDirection.Write,
                DbType = 18,
                DataId = 73,
                ItemId = 0,
                Source = DbValue.FromInt(val)
            });
            WriteCursor(1);
            DbOp cursorOp = new()
            {
                Container = DbContainer.CData,
                Direction = DbDirection.Read,
                DbType = 18,
                DataId = 73,
                ItemId = 0
            };
            Assert.Same(DbValue.FromInt(1), db.Read(cursorOp));
            WriteCursor(256);
            Assert.Same(DbValue.FromInt(256), db.Read(cursorOp));
            WriteCursor(-1);
            Assert.Same(DbValue.FromInt(-1), db.Read(cursorOp));

            WriteCursor(1);
            var vm = new EventVm();
            var wiring = new BattleWiring();
            Func<DbOp, DbValue?> reader = db.Execute;
            Assert.Equal(0, wiring.HarvestMenuRegistrations(vm, reader));

            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 1000; i++)
            {
                wiring.HarvestMenuRegistrations(vm, reader);
            }
            long after = GC.GetAllocatedBytesForCurrentThread();
            Assert.Equal(0L, after - before);
        }
        finally
        {
            Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public void BattleWiring_SinglePassScan_TracksTelemetryGuardsAndFallingEdgeRescan()
    {
        var vm = new EventVm();
        vm.RegisterProgram(Program.FromSlots(WolfIds.BattleDispatch, "Dispatch", [Slot.Command(180, [10])]));
        vm.RegisterProgram(Program.FromSlots(WolfIds.BattleCaller, "Caller", [Slot.Command(180, [10])]));
        vm.RegisterProgram(Program.FromSlots(WolfIds.BattleGauge, "Gauge", [Slot.Command(180, [10])]));
        vm.RegisterProgram(Program.FromSlots(WolfIds.BattleTurnStart, "Turn", [Slot.Command(180, [10])]));
        vm.RegisterProgram(Program.FromSlots(WolfIds.BattleCommandPhase, "Cmd", [Slot.Command(180, [10])]));
        vm.RegisterProgram(Program.FromSlots(WolfIds.BattleEnemyAction, "Enemy", [Slot.Command(180, [10])]));

        var wiring = new BattleWiring();
        var rootCaller = vm.CreateInstance(WolfIds.BattleCaller)!;
        Assert.False(BattleWiring.RealBattleRunning(vm));

        vm.CreateInstance(WolfIds.BattleDispatch);
        Assert.True(BattleWiring.RealBattleRunning(vm));

        vm.Vars.Set(WolfIds.VarBattleActive, 1);
        vm.Vars.Set(WolfIds.VarBattleCommandPhase, 0);
        int? first = wiring.Tick(vm, _ => null, allowAutoCommands: true);
        Assert.Equal(WolfIds.BattleCommandPhase, first);
        Assert.True(wiring.SawDispatch);
        Assert.False(wiring.SawCaller);

        // Child CE239 arms SawCaller; active CE242 blocks duplicate start.
        vm.CreateInstance(WolfIds.BattleCaller, parentId: rootCaller.Id);
        Assert.Null(wiring.Tick(vm, _ => null, allowAutoCommands: true));
        Assert.True(wiring.SawCaller);

        // Active CE243 blocks CE241 start on phase 2.
        vm.Vars.Set(WolfIds.VarBattleCommandPhase, 2);
        var enemy = vm.CreateInstance(WolfIds.BattleEnemyAction)!;
        Assert.Null(wiring.Tick(vm, _ => null, allowAutoCommands: true));

        // Stopping CE243 and CE242 allows CE241 start on phase 2.
        vm.StopInstance(enemy.Id);
        foreach (var inst in vm.Instances.ToArray())
        {
            if (inst.EventId == WolfIds.BattleCommandPhase) vm.StopInstance(inst.Id);
        }
        Assert.Equal(WolfIds.BattleTurnStart, wiring.Tick(vm, _ => null, allowAutoCommands: true));

        // Falling edge in manual mode stops battle coroutines and rescans cleanly.
        vm.CreateInstance(WolfIds.BattleGauge);
        vm.Vars.Set(WolfIds.VarBattleActive, 0);
        Assert.Null(wiring.Tick(vm, _ => null, allowAutoCommands: false));
        Assert.DoesNotContain(vm.Instances, i => i.EventId is WolfIds.BattleGauge or WolfIds.BattleTurnStart or WolfIds.BattleCommandPhase or WolfIds.BattleEnemyAction);
        Assert.True(BattleWiring.RealBattleRunning(vm));
    }

    [Fact]
    public void MapRuntime_StartPending_UsesLiveSelfVarsAndStopsReplacedInstance()
    {
        var map = new MapDefinition { Id = 1, File = "Test.mps", Name = "test", Width = 8, Height = 8 };
        var evDef = new MapEventDef { Id = 1, Name = "ev", X = 1, Y = 1, PageCount = 2 };
        evDef.Pages.Add(new MapEventPage
        {
            Page = 0,
            Trigger = MapTrigger.Parallel,
            Program = Program.FromSlots(101, "p0", [Slot.Command(180, [5]), Slot.Command(172)]),
            Conditions =
            [
                new PageCondition { Enabled = true, Operator = 2, Variable = Magic.SelfBase + 0, Value = 0 },
                new PageCondition(),
                new PageCondition(),
                new PageCondition()
            ]
        });
        evDef.Pages.Add(new MapEventPage
        {
            Page = 1,
            Trigger = MapTrigger.Autorun,
            Program = Program.FromSlots(102, "p1", [Slot.Command(121, [Magic.VarBase + 50, 77, 0, 0]), Slot.Command(172)]),
            Conditions =
            [
                new PageCondition { Enabled = true, Operator = 2, Variable = Magic.SelfBase + 0, Value = 1 },
                new PageCondition(),
                new PageCondition(),
                new PageCondition()
            ]
        });
        map.Events.Add(evDef);

        var vm = new EventVm();
        var runtime = new MapRuntime(map);

        // Starts page 0 (parallel) because self[0] == 0.
        Assert.Equal(1, runtime.StartPending(vm));
        int p0Id = runtime.Events[0].InstanceId!.Value;
        Instance p0Inst = vm.FindInstance(p0Id)!;

        // While live, condition check reads live.Self[0], not stale state.SelfVars[0].
        // Flipping live.Self[0] = 1 switches page 0 -> page 1, copies selfVars, stops p0, starts p1.
        p0Inst.Self.Set(0, 1);
        Assert.Equal(1, runtime.StartPending(vm));
        Assert.Null(vm.FindInstance(p0Id));
        Assert.Equal(1, runtime.Events[0].Active);
        Assert.Equal(1, runtime.Events[0].SelfVars.Get(0));

        // Stepping finishes page 1; next StartPending reaps finished instance and does not restart autorun.
        vm.StepFrame();
        Assert.Equal(77, vm.Vars.Get(50));
        Assert.Equal(0, runtime.StartPending(vm));
        Assert.Null(runtime.Events[0].InstanceId);
        Assert.Equal(1, runtime.Events[0].StartsOnPage);
    }

    [Fact]
    public void EventVm_RunInstances_DoesNotSkipNextInstance_WhenCurrentOrEarlierInstanceIsStopped()
    {
        // Case 1: index 0 stops itself during StepInstance; index 1 must still execute in the same pass.
        var vm1 = new EventVm();
        vm1.RegisterProgram(Program.FromSlots(10, "self-stop", new List<Slot>
        {
            Slot.Command(210, [10, 0]), // unreachable placeholder replaced below via callback
        }));
        var progA = Program.FromSlots(10, "A", new List<Slot>
        {
            Slot.Command(121, [Magic.VarBase + 1, 1, 0, 0]),
            Slot.Command(220, [1, 0]), // invokes SaveLoad callback which stops A
        });
        var progB = Program.FromSlots(11, "B", new List<Slot>
        {
            Slot.Command(121, [Magic.VarBase + 2, 1, 0, 0]),
        });
        var progC = Program.FromSlots(12, "C", new List<Slot>
        {
            Slot.Command(121, [Magic.VarBase + 3, 1, 0, 0]),
        });
        vm1.RegisterProgram(progA);
        vm1.RegisterProgram(progB);
        vm1.RegisterProgram(progC);

        Instance instA = vm1.CreateInstance(10)!;
        vm1.CreateInstance(11);
        vm1.CreateInstance(12);
        vm1.Host = new CallbackHost(_ =>
        {
            vm1.StopInstance(instA.Id);
            return null;
        });

        int budget1 = 1000;
        vm1.RunInstances(ref budget1);
        Assert.Equal(1, vm1.Vars.Get(1));
        Assert.Equal(1, vm1.Vars.Get(2));
        Assert.Equal(1, vm1.Vars.Get(3));

        // Case 2: index 1 stops index 0; index 2 must still execute in the same pass.
        var vm2 = new EventVm();
        vm2.RegisterProgram(Program.FromSlots(20, "A2", new List<Slot>
        {
            Slot.Command(121, [Magic.VarBase + 10, 1, 0, 0]),
        }));
        vm2.RegisterProgram(Program.FromSlots(21, "B2", new List<Slot>
        {
            Slot.Command(121, [Magic.VarBase + 11, 1, 0, 0]),
            Slot.Command(220, [1, 0]), // stops A2
        }));
        vm2.RegisterProgram(Program.FromSlots(22, "C2", new List<Slot>
        {
            Slot.Command(121, [Magic.VarBase + 12, 1, 0, 0]),
        }));

        Instance instA2 = vm2.CreateInstance(20)!;
        vm2.CreateInstance(21);
        vm2.CreateInstance(22);
        vm2.Host = new CallbackHost(_ =>
        {
            vm2.StopInstance(instA2.Id);
            return null;
        });

        int budget2 = 1000;
        vm2.RunInstances(ref budget2);
        Assert.Equal(1, vm2.Vars.Get(10));
        Assert.Equal(1, vm2.Vars.Get(11));
        Assert.Equal(1, vm2.Vars.Get(12));
    }

    [Fact]
    public void EventVm_StopInstance_SetsParentJustResumedFromChild_AndReapFinishedClearsAutoKeysDelivered()
    {
        var vm = new EventVm();
        vm.RegisterProgram(Program.FromSlots(30, "parent", new List<Slot>
        {
            Slot.Command(210, [31, 0]),
            Slot.Command(180, [5]),
        }));
        vm.RegisterProgram(Program.FromSlots(31, "child", new List<Slot>
        {
            Slot.Command(180, [10]),
        }));

        Instance parent = vm.CreateInstance(30)!;
        int budget = 100;
        vm.RunInstances(ref budget);
        Assert.Equal(WaitStateKind.Child, parent.Wait.Kind);
        int childId = parent.Wait.ChildId;

        vm.StopInstance(childId);
        Assert.Equal(WaitStateKind.None, parent.Wait.Kind);
        Assert.True(parent.JustResumedFromChild);

        // ReapFinished clears _autoKeysDelivered entries for naturally completed coroutines.
        vm.StopAll();
        vm.RegisterProgram(Program.FromSlots(40, "auto-key-reader", new List<Slot>
        {
            Slot.Command(125, [0x01]),
            Slot.Command(123, [Magic.VarBase + 5, 0x10]),
        }));
        vm.CreateInstance(40);
        int budget2 = 100;
        vm.RunInstances(ref budget2);
        Assert.Equal(1, vm.AutoKeysDeliveredCount);
        vm.ReapFinished();
        Assert.Equal(0, vm.AutoKeysDeliveredCount);
    }

    [Fact]
    public void GameDatabase_Read_MatchesOverlayWantsTextPrecedence()
    {
        var db = GameDatabase.CreateFromContainers(cdata: null, data: null, sys: null, "test://db");

        // Engine cell (CData 18, 97, 0) holds numeric 32; overlay writes text for the same key.
        var numDest = new DbOp
        {
            Container = DbContainer.CData,
            Direction = DbDirection.Read,
            DbType = 18,
            DataId = 97,
            ItemId = 0,
            Destination = 2_000_000
        };
        var strDest = new DbOp
        {
            Container = DbContainer.CData,
            Direction = DbDirection.Read,
            DbType = 18,
            DataId = 97,
            ItemId = 0,
            Destination = 3_000_000
        };
        var textOverlay = new SavedDbOverlays
        {
            Texts = [new SavedDbTextCell { Container = (int)DbContainer.CData, Type = 18, Row = 97, Column = 0, Value = "overlay-text" }]
        };
        var textIndex = GameDatabase.OverlayIndex.Build(textOverlay);

        db.Execute(new DbOp
        {
            Container = DbContainer.CData,
            Direction = DbDirection.Write,
            DbType = 18,
            DataId = 97,
            ItemId = 0,
            Source = DbValue.FromString("overlay-text")
        });

        Assert.Equal(32, db.Read(numDest)!.Num);
        Assert.Equal(32, db.ReadWithOverlay(numDest, textOverlay)!.Num);
        Assert.Equal(32, db.ReadWithOverlayIndex(numDest, textIndex)!.Num);

        Assert.Equal("overlay-text", db.Read(strDest)!.Str);
        Assert.Equal("overlay-text", db.ReadWithOverlay(strDest, textOverlay)!.Str);
        Assert.Equal("overlay-text", db.ReadWithOverlayIndex(strDest, textIndex)!.Str);

        // Engine text cell (Data 18, 0, 24) holds window skin path; overlay writes numeric 42 for the same key.
        var skinNumDest = new DbOp
        {
            Container = DbContainer.Data,
            Direction = DbDirection.Read,
            DbType = 18,
            DataId = 0,
            ItemId = 24,
            Destination = 2_000_000
        };
        var skinStrDest = new DbOp
        {
            Container = DbContainer.Data,
            Direction = DbDirection.Read,
            DbType = 18,
            DataId = 0,
            ItemId = 24,
            Destination = 3_000_000
        };
        var numOverlay = new SavedDbOverlays
        {
            Nums = [new SavedDbNumCell { Container = (int)DbContainer.Data, Type = 18, Row = 0, Column = 24, Value = 42 }]
        };
        var numIndex = GameDatabase.OverlayIndex.Build(numOverlay);

        db.Execute(new DbOp
        {
            Container = DbContainer.Data,
            Direction = DbDirection.Write,
            DbType = 18,
            DataId = 0,
            ItemId = 24,
            Source = DbValue.FromInt(42)
        });

        Assert.Equal(42, db.Read(skinNumDest)!.Num);
        Assert.Equal(42, db.ReadWithOverlay(skinNumDest, numOverlay)!.Num);
        Assert.Equal(42, db.ReadWithOverlayIndex(skinNumDest, numIndex)!.Num);

        Assert.Equal("SystemFile/WindowBase.png", db.Read(skinStrDest)!.Str);
        Assert.Equal("SystemFile/WindowBase.png", db.ReadWithOverlay(skinStrDest, numOverlay)!.Str);
        Assert.Equal("SystemFile/WindowBase.png", db.ReadWithOverlayIndex(skinStrDest, numIndex)!.Str);
    }

    private sealed class CallbackHost : NullHost
    {
        private readonly Func<SaveOp, int?> _onSaveLoad;
        public CallbackHost(Func<SaveOp, int?> onSaveLoad) => _onSaveLoad = onSaveLoad;
        public override int? SaveLoad(SaveOp op) => _onSaveLoad(op);
    }

    private sealed class FakeVmSession : NullHost, IVmSession
    {
        private string[] _choices = [];
        public FakeVmSession() => Vm.Host = this;
        public GameSession? Session { get; set; }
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
        public void StepFrame() => Vm.StepFrame();
        public void StartReservedEvent() { }
        public void StopAll() => Vm.StopAll();
        public void ResetDiagnostics() => Vm.ResetDiagnostics();
        public void ResetSessionState()
        {
            Vm.StopAll();
            Vm.CommonSelf.Clear();
            Vm.Vars.Clear();
            Vm.ResetInputPermissions();
        }

        public bool ChoiceAllowsCancel { get; private set; } = true;
        public ChoiceReply? PendingChoiceReply { get; private set; }
        public override void ShowMessage(string text, int? face) => Session?.ShowMessage(text, face ?? -1);
        public override void ShowChoices(string[] options, bool allowCancel)
        {
            _choices = options;
            ChoiceAllowsCancel = allowCancel;
            PendingChoiceReply = null;
            Session?.ShowChoices(options);
        }
        public bool IsWaitingForChoice() => _choices.Length > 0 && PendingChoiceReply == null;
        public bool IsWaitingForMessage() => false;
        public string[] GetCurrentChoices() => _choices;
        public void RestoreChoiceReply(int index, string[] choices)
        {
            _choices = choices;
            SelectChoice(index);
        }
        public void SelectChoice(int index) => PendingChoiceReply = ChoiceReply.Select(index);
        public void CancelChoice() => PendingChoiceReply = ChoiceReply.Cancel;
        public override ChoiceReply? ChoiceMade()
        {
            var reply = PendingChoiceReply;
            if (reply != null) ResetDialogueState();
            return reply;
        }
        public void ResetDialogueState()
        {
            _choices = [];
            PendingChoiceReply = null;
        }
        public void DismissMessage() { }
        public void RestoreDialogue(string? message, string[] choices, bool allowCancel = true)
        {
            if (!string.IsNullOrEmpty(message)) ShowMessage(message, null);
            if (choices.Length > 0) ShowChoices(choices, allowCancel);
        }
        public void ApplySavedCells(IReadOnlyList<LegacySaveImporter.DatabaseCell> cells) { }
        public void ApplySavedTextCells(IReadOnlyList<LegacySaveImporter.DatabaseTextCell> cells) { }
        public Func<SaveOp, int?>? SaveLoadHandler { get; set; }
    }

    private sealed class FakeGameSessionView : IGameSessionView
    {
        public string LastStatus { get; private set; } = "";
        public void SetStatus(string text) => LastStatus = text;
        public void SetMapHud(int leaderX, int leaderY, string text) { }
        public void ShowMap(MapDefinition map, MapRuntime runtime, int leaderX, int leaderY) { }
        public void ShowMessage(string text, int face) => MessageText = text;
        public void HideMessage() => MessageText = "";
        public void ShowChoices(string[] options, int selected) { }
        public void HideChoices() { }
        public void ClearPictures() { }
        public void RestorePictures(IReadOnlyList<SavedPicture> pictures) { }
        public IReadOnlyList<SavedPicture> SnapshotPictures() => Array.Empty<SavedPicture>();
        public void RestoreAudio(IReadOnlyList<SavedAudio> audio) { }
        public IReadOnlyList<SavedAudio> SnapshotAudio() => Array.Empty<SavedAudio>();
        public bool HasMessage => MessageText.Length > 0;
        public string MessageText { get; private set; } = "";
    }
}
