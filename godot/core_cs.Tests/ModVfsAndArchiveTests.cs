using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Lwsmf.Core;
using Xunit;
using static Lwsmf.Core.Tests.AuditTestFixtures;

namespace Lwsmf.Core.Tests;

public sealed class ModVfsAndArchiveTests
{
    [Fact]
    public void WolfArchiveReader_RejectsMalformedPressDataSizeAndOverflow()
    {
        // HuffmanEncodeKB=1, valid HuffPressDataSize >= 2048, and forged PressDataSize values.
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
    public void ModConfigStore_DistinguishesIoLockAndRejectsMultiDotAndTruncatedReservedNames()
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
    public void WolfDataLoader_ZeroFieldRowCountGuard_And_MapTileData_Cap()
    {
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
            bw.Write(50000u);
            bw.Write((byte)0xC2);
            bw.Flush();
            Assert.Throws<InvalidDataException>(() => WolfDataLoader.ParseDatabase(ms.ToArray()));
        }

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
    public void ModVfs_PreflightCdLiveCount_And_HboxBundleBudgetAndMapValidation()
    {
        string tmp = CreateTempDir("zipcd");
        try
        {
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
            int eocdOffset = FindEocdOffset(zipBytes);
            Assert.True(eocdOffset >= 0);
            BinaryPrimitives.WriteUInt16LittleEndian(zipBytes.AsSpan(eocdOffset + 8, 2), 1);
            BinaryPrimitives.WriteUInt16LittleEndian(zipBytes.AsSpan(eocdOffset + 10, 2), 1);
            File.WriteAllBytes(zipPath, zipBytes);

            using (var fs = new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                Assert.False(ModVfs.TryPreflightZipEntryCount(fs, maxEntries: 5, out _));
            }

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
    public void ModVfs_PreflightZipTrailingBytesAndMissingEocd_FailClosed()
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
                BinaryPrimitives.WriteUInt32LittleEndian(decoy.AsSpan(12, 4), 0x00100000u);
                BinaryPrimitives.WriteUInt32LittleEndian(decoy.AsSpan(16, 4), 0x00100000u);
                return decoy;
            }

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

    [Fact]
    public void WolfArchiveReader_RejectsOversizedBlockBytes_UnterminatedName_AndTotalNameBudget()
    {
        // pack * 4 exceeds MaxNameBytes (2048).
        byte[] badPack = BuildUnencryptedV8WithCustomName(
            entryCount: 1,
            pack: 513,
            upperBytes: Encoding.ASCII.GetBytes("A.TXT"),
            origBytes: Encoding.ASCII.GetBytes("a.txt\0"));
        Assert.Throws<InvalidDataException>(() => WolfArchiveReader.OpenBytes(badPack));

        byte[] longOrigNoNul = new byte[WolfArchiveReader.MaxNameBytes + 16];
        Array.Fill(longOrigNoNul, (byte)'a');
        longOrigNoNul[^1] = 0;
        byte[] unterminatedOrig = BuildUnencryptedV8WithCustomName(
            entryCount: 1,
            pack: 2,
            upperBytes: Encoding.ASCII.GetBytes("A.TXT"),
            origBytes: longOrigNoNul);
        Assert.Throws<InvalidDataException>(() => WolfArchiveReader.OpenBytes(unterminatedOrig));

        string validLongName = new string('x', 1800);
        byte[] longNameUpper = Encoding.ASCII.GetBytes(validLongName.ToUpperInvariant());
        byte[] longNameOrig = Encoding.ASCII.GetBytes(validLongName + "\0");
        ushort longPack = (ushort)((longNameUpper.Length + 1 + 3) / 4);
        Assert.True(longPack * 4 <= WolfArchiveReader.MaxNameBytes);
        byte[] totalNameOverflow = BuildUnencryptedV8WithCustomName(
            entryCount: 4000,
            pack: longPack,
            upperBytes: longNameUpper,
            origBytes: longNameOrig);
        Assert.Throws<InvalidDataException>(() => WolfArchiveReader.OpenBytes(totalNameOverflow));
    }

    [Fact]
    public void ModVfs_TryPreflightZipEntryCount_Zip64ThisDiskSentinelAndFailClosed()
    {
        string tmp = CreateTempDir("zip64");
        try
        {
            string baseZip = Path.Combine(tmp, "base.zip");
            using (var fs = new FileStream(baseZip, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
            using (var za = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: true))
            {
                var e = za.CreateEntry("Data/one.txt");
                using var es = e.Open();
                es.WriteByte((byte)'1');
            }
            byte[] baseBytes = File.ReadAllBytes(baseZip);
            int baseEocd = FindEocdOffset(baseBytes);
            Assert.True(baseEocd >= 0);
            uint baseCdSize = BinaryPrimitives.ReadUInt32LittleEndian(baseBytes.AsSpan(baseEocd + 12, 4));
            uint baseCdOff = BinaryPrimitives.ReadUInt32LittleEndian(baseBytes.AsSpan(baseEocd + 16, 4));

            string z64OverPath = Path.Combine(tmp, "zip64_thisdisk_over.zip");
            WriteSyntheticZip64Archive(
                z64OverPath,
                baseBytes[..baseEocd],
                baseCdOff,
                baseCdSize,
                eocdThisDisk: 0xFFFF,
                eocdCdStartDisk: 0,
                eocdDiskEntries: 1,
                eocdTotalEntries: 1,
                z64DiskEntries: 150_000,
                z64TotalEntries: 150_000,
                includeZip64Locator: true);
            using (var fs = new FileStream(z64OverPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                Assert.False(ModVfs.TryPreflightZipEntryCount(fs, maxEntries: 1000, out string err));
                Assert.False(string.IsNullOrEmpty(err));
                Assert.Equal(0L, fs.Position);
            }

            string z64MissingLocPath = Path.Combine(tmp, "zip64_missing_locator.zip");
            WriteSyntheticZip64Archive(
                z64MissingLocPath,
                baseBytes[..baseEocd],
                baseCdOff,
                baseCdSize,
                eocdThisDisk: 0xFFFF,
                eocdCdStartDisk: 0,
                eocdDiskEntries: 1,
                eocdTotalEntries: 1,
                z64DiskEntries: 1,
                z64TotalEntries: 1,
                includeZip64Locator: false);
            using (var fs = new FileStream(z64MissingLocPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                Assert.False(ModVfs.TryPreflightZipEntryCount(fs, maxEntries: 1000, out string err));
                Assert.False(string.IsNullOrEmpty(err));
                Assert.Equal(0L, fs.Position);
            }

            string z64StartDiskMissingPath = Path.Combine(tmp, "zip64_cdstartdisk_missing.zip");
            WriteSyntheticZip64Archive(
                z64StartDiskMissingPath,
                baseBytes[..baseEocd],
                baseCdOff,
                baseCdSize,
                eocdThisDisk: 0,
                eocdCdStartDisk: 0xFFFF,
                eocdDiskEntries: 1,
                eocdTotalEntries: 1,
                z64DiskEntries: 1,
                z64TotalEntries: 1,
                includeZip64Locator: false);
            using (var fs = new FileStream(z64StartDiskMissingPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                Assert.False(ModVfs.TryPreflightZipEntryCount(fs, maxEntries: 1000, out _));
                Assert.Equal(0L, fs.Position);
            }

            string z64ValidPath = Path.Combine(tmp, "zip64_valid.zip");
            WriteSyntheticZip64Archive(
                z64ValidPath,
                baseBytes[..baseEocd],
                baseCdOff,
                baseCdSize,
                eocdThisDisk: 0xFFFF,
                eocdCdStartDisk: 0,
                eocdDiskEntries: 1,
                eocdTotalEntries: 1,
                z64DiskEntries: 1,
                z64TotalEntries: 1,
                includeZip64Locator: true);
            using (var fs = new FileStream(z64ValidPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                Assert.True(ModVfs.TryPreflightZipEntryCount(fs, maxEntries: 10, out string okErr), okErr);
                Assert.Equal(0L, fs.Position);
            }
        }
        finally
        {
            Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public void WolfDataLoader_RejectsCumulativeSlotsOverflow_AndMoveRouteExceedingRemainingBytes()
    {
        using var ceMs = new MemoryStream();
        using var ceBw = new BinaryWriter(ceMs, Encoding.UTF8, leaveOpen: true);
        ceBw.Write(new byte[] { 0x00, 0x57, 0x00, 0x00, 0x4F, 0x4C });
        ceBw.Write((byte)0x55);
        ceBw.Write(new byte[] { (byte)'F', (byte)'C', 0x00 });
        ceBw.Write((byte)0xC9);
        ceBw.Write(3u);

        const int slotsPerEvent = 700_000;
        byte[] emptySlotsBlock = new byte[slotsPerEvent * 3];
        for (int e = 0; e < 3; e++)
        {
            ceBw.Write((byte)0x8E);
            ceBw.Write((uint)(e + 1));
            ceBw.Write((byte)0);
            ceBw.Write(0);
            ceBw.Write(0);
            ceBw.Write((byte)0);
            ceBw.Write((byte)0);
            ceBw.Write(0u);
            ceBw.Write((uint)slotsPerEvent);
            ceBw.Write(emptySlotsBlock);
            ceBw.Write(new byte[] { 0x01, 0x00, 0x00, 0x00, 0x00 });
            ceBw.Write(0u);
            ceBw.Write((byte)0x8F);
            ceBw.Write(0u);
            ceBw.Write(0u);
            ceBw.Write(0u);
            ceBw.Write(0u);
            ceBw.Write(0);
            ceBw.Write((byte)0x90);
            ceBw.Write(0u);
            for (int s = 0; s < 100; s++) ceBw.Write(0u);
            ceBw.Write((byte)0x91);
            ceBw.Write(new byte[] { 0x01, 0x00, 0x00, 0x00, 0x00 });
            ceBw.Write((byte)0x92);
            ceBw.Write(0u);
            ceBw.Write(0u);
            ceBw.Write((byte)0x92);
        }
        ceBw.Write((byte)0x90);
        ceBw.Flush();
        Assert.Throws<InvalidDataException>(() => WolfDataLoader.ParseCommonEvents(ceMs.ToArray()));

        using var mapMs = new MemoryStream();
        using var mapBw = new BinaryWriter(mapMs, Encoding.UTF8, leaveOpen: true);
        mapBw.Write(new byte[] { 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, (byte)'W', (byte)'O', (byte)'L', (byte)'F', (byte)'M', 0x00 });
        mapBw.Write((byte)0x55);
        mapBw.Write(new byte[] { 0, 0, 0 });
        mapBw.Write(100u);
        mapBw.Write((byte)0x65);
        mapBw.Write(0u);
        mapBw.Write(0u);
        mapBw.Write(1u);
        mapBw.Write(1u);
        mapBw.Write(1u);
        mapBw.Write(0xFFFFFFFFu);
        mapBw.Write((byte)0x6F);
        mapBw.Write(12345u);
        mapBw.Write(1u);
        mapBw.Write(0u);
        mapBw.Write(0u);
        mapBw.Write(0u);
        mapBw.Write(1u);
        mapBw.Write(0u);
        mapBw.Write((byte)0x79);
        mapBw.Write(0u);
        mapBw.Write(0u);
        mapBw.Write((byte)2);
        mapBw.Write((byte)0);
        mapBw.Write((byte)255);
        mapBw.Write((byte)0);
        mapBw.Write((byte)0);
        for (int i = 0; i < 4; i++) mapBw.Write((byte)0);
        for (int i = 0; i < 4; i++) mapBw.Write(0u);
        for (int i = 0; i < 4; i++) mapBw.Write(0);
        for (int i = 0; i < 6; i++) mapBw.Write((byte)0);
        mapBw.Write(50_000u);
        mapBw.Flush();
        Assert.Throws<InvalidDataException>(() => WolfDataLoader.ParseMap(mapMs.ToArray(), 1, "TestMap.mps"));
    }

    [Fact]
    public void ModVfs_TryPreflightZipEntryCount_RejectsAmbiguousCdSize32Sentinel_AndMultiDiskHeaders()
    {
        string tmp = CreateTempDir("zip64_ambig");
        try
        {
            const int cdEntries = 110_000;
            string ambigPath = Path.Combine(tmp, "ambiguous_cdsize32.zip");
            using (var ms = new MemoryStream(cdEntries * 47 + 256))
            {
                Span<byte> cd = stackalloc byte[47];
                cd.Clear();
                cd[0] = 0x50; cd[1] = 0x4B; cd[2] = 0x01; cd[3] = 0x02;
                BinaryPrimitives.WriteUInt16LittleEndian(cd.Slice(28, 2), 1);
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
                BinaryPrimitives.WriteUInt16LittleEndian(eocd.Slice(4, 2), 0);
                BinaryPrimitives.WriteUInt16LittleEndian(eocd.Slice(6, 2), 0);
                BinaryPrimitives.WriteUInt16LittleEndian(eocd.Slice(8, 2), 1);
                BinaryPrimitives.WriteUInt16LittleEndian(eocd.Slice(10, 2), 1);
                BinaryPrimitives.WriteUInt32LittleEndian(eocd.Slice(12, 4), 0xFFFFFFFFu);
                BinaryPrimitives.WriteUInt32LittleEndian(eocd.Slice(16, 4), 0u);
                ms.Write(eocd);

                File.WriteAllBytes(ambigPath, ms.ToArray());
            }

            using (var fs = new FileStream(ambigPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                Assert.False(ModVfs.TryPreflightZipEntryCount(fs, maxEntries: 1000, out string err));
                Assert.False(string.IsNullOrEmpty(err));
                Assert.Equal(0L, fs.Position);
            }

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

    [Fact]
    public void WolfArchiveReader_HuffmanDecodeAndParseV8_RejectTruncatedStreamsWithoutZeroPadding()
    {
        Assert.Throws<InvalidDataException>(() => WolfArchiveReader.HuffmanDecode(new byte[16]));

        byte[] truncatedBody = BuildHuffmanHeaderOnly(64u * 1024u * 1024u);
        Assert.Throws<InvalidDataException>(() => WolfArchiveReader.HuffmanDecode(truncatedBody));

        byte[] v8Header = new byte[64 + 32];
        BinaryPrimitives.WriteUInt16LittleEndian(v8Header.AsSpan(0, 2), WolfArchiveReader.MagicDx);
        BinaryPrimitives.WriteUInt16LittleEndian(v8Header.AsSpan(2, 2), 8);
        BinaryPrimitives.WriteUInt32LittleEndian(v8Header.AsSpan(4, 4), 1024);
        BinaryPrimitives.WriteUInt64LittleEndian(v8Header.AsSpan(8, 8), 64);
        BinaryPrimitives.WriteUInt64LittleEndian(v8Header.AsSpan(16, 8), 64);
        BinaryPrimitives.WriteUInt32LittleEndian(v8Header.AsSpan(44, 4), 0x9999u << 16);
        Array.Fill(v8Header, (byte)0xA5, 64, 32);

        Assert.Throws<InvalidDataException>(() => WolfArchiveReader.OpenBytes(v8Header));
    }

    [Fact]
    public void WolfDataLoader_ParseCommonEvents_ValidatesRecordCountAndOverflows()
    {
        byte[] badCount = BuildCommonEventHeader(count: 1000, bodyBytes: 32);
        Assert.Throws<InvalidDataException>(() => WolfDataLoader.ParseCommonEvents(badCount));

        byte[] overCap = BuildCommonEventHeader(count: (uint)WolfDataLoader.MaxCommonEvents + 1u, bodyBytes: 32);
        Assert.Throws<InvalidDataException>(() => WolfDataLoader.ParseCommonEvents(overCap));

        byte[] overflowId = BuildSingleCommonEventStream(eid: 0x8000_0001u, argPageCount: 0);
        Assert.Throws<InvalidDataException>(() => WolfDataLoader.ParseCommonEvents(overflowId));

        byte[] badArgPage = BuildSingleCommonEventStream(eid: 1u, argPageCount: 0x8000_0050u);
        Assert.Throws<InvalidDataException>(() => WolfDataLoader.ParseCommonEvents(badArgPage));
    }

    [Fact]
    public void ModVfs_StreamingZipBounds_NestedPatchFlush_AndConsolidatedScriptRules()
    {
        string tmp = CreateTempDir("modvfs_stream");
        try
        {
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

    [Fact]
    public void MediaPakReader_And_ModVfsBridge_ImageHeaderPrevalidationIsFailClosed()
    {
        string godotRoot = FindGodotRoot();
        string pakSrc = File.ReadAllText(Path.Combine(godotRoot, "presentation", "MediaPakReader.cs"));
        string bridgeSrc = File.ReadAllText(Path.Combine(godotRoot, "presentation", "ModVfsBridge.cs"));

        Assert.Contains("internal static bool TryValidateImageHeaderDimensions(ReadOnlySpan<byte> span, string format, out string error)", pakSrc, StringComparison.Ordinal);
        Assert.Contains("internal static bool AreImageDimensionsWithinCap(long width, long height)", pakSrc, StringComparison.Ordinal);
        Assert.Contains("VP8X", pakSrc, StringComparison.Ordinal);
        Assert.Contains("VP8L", pakSrc, StringComparison.Ordinal);
        Assert.Contains("0x2F", pakSrc, StringComparison.Ordinal);
        Assert.Contains("0x9D", pakSrc, StringComparison.Ordinal);
        Assert.Contains("dibSize == 12", pakSrc, StringComparison.Ordinal);
        Assert.Contains("default:", pakSrc, StringComparison.Ordinal);
        Assert.Contains("unsupported image format", pakSrc, StringComparison.Ordinal);

        int decodeIdx = bridgeSrc.IndexOf("private bool TryDecodeImage(string logical", StringComparison.Ordinal);
        int readImgIdx = bridgeSrc.IndexOf("public Image? ReadImage(string logical)", StringComparison.Ordinal);
        int readAudioIdx = bridgeSrc.IndexOf("public AudioStream? ReadAudioStream(string logical)", StringComparison.Ordinal);
        Assert.True(decodeIdx > 0 && readImgIdx > decodeIdx && readAudioIdx > readImgIdx);
        string decodeBody = bridgeSrc[decodeIdx..readAudioIdx];

        Assert.Contains("MediaPakReader.TryValidateImageHeaderDimensions", decodeBody, StringComparison.Ordinal);
        Assert.Contains("MediaPakReader.AreImageDimensionsWithinCap", decodeBody, StringComparison.Ordinal);
        Assert.Contains("GD.PushWarning", decodeBody, StringComparison.Ordinal);
        Assert.Contains("TryDecodeImage(", bridgeSrc[readImgIdx..readAudioIdx], StringComparison.Ordinal);
        Assert.DoesNotContain("LastError", decodeBody, StringComparison.Ordinal);
    }

    [Fact]
    public void ModVfsBridge_DeleteMod_OnlyClosesWhenMountedAndRemountsOnFailureOrRemaining()
    {
        string godotRoot = FindGodotRoot();
        string bridgeSrc = File.ReadAllText(Path.Combine(godotRoot, "presentation", "ModVfsBridge.cs"));

        int delIdx = bridgeSrc.IndexOf("public bool DeleteMod(string modsDir, string modId)", StringComparison.Ordinal);
        int inspectIdx = bridgeSrc.IndexOf("public Godot.Collections.Dictionary InspectZipForMod", StringComparison.Ordinal);
        Assert.True(delIdx > 0 && inspectIdx > delIdx);
        string deleteBody = bridgeSrc[delIdx..inspectIdx];

        Assert.Contains("_vfs.GetModDiagnostics(modId).Mounted", deleteBody, StringComparison.Ordinal);
        Assert.Contains("if (wasMounted)", deleteBody, StringComparison.Ordinal);
        Assert.Contains("_vfs.Mount(modsDir,", deleteBody, StringComparison.Ordinal);
        Assert.Contains("finally", deleteBody, StringComparison.Ordinal);
    }

    [Fact]
    public void ModVfs_InspectAndMount_HandlesLargeEntryCountAssetModZip()
    {
        string tmp = Path.Combine(Path.GetTempPath(), $"lwsmf_large_mod_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        try
        {
            string modZip = Path.Combine(tmp, "color_pack_2600.zip");
            using (var fs = new FileStream(modZip, FileMode.CreateNew, FileAccess.Write))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                byte[] pngMagic = { 0x89, 0x50, 0x4E, 0x47 };
                for (int i = 0; i < 2600; i++)
                {
                    ZipArchiveEntry e = zip.CreateEntry($"Data/Picture/cg/color_{i:D4}.png", CompressionLevel.NoCompression);
                    using Stream s = e.Open();
                    s.Write(pngMagic, 0, pngMagic.Length);
                }
            }

            ModZipInspectionResult inspect = ModVfs.InspectZipArchive(modZip);
            Assert.True(inspect.Ok, inspect.Error);
            Assert.True(inspect.HasModSignature);
            Assert.False(inspect.HasSaveSignature);
            Assert.False(inspect.HasScriptChanges);

            var vfs = new ModVfs();
            try
            {
                var cfg = new ModConfigFileDto
                {
                    Mods = new List<ModEntryDto>
                    {
                        new()
                        {
                            Id = "color_pack_2600",
                            Name = "color_pack_2600",
                            SourcePath = "color_pack_2600.zip",
                            Enabled = true,
                        }
                    }
                };
                vfs.Mount(tmp, cfg);
                bool readOk = vfs.TryReadTextureBytes(
                    "Picture/cg/color_2599.png",
                    size => new byte[size],
                    _ => { },
                    out byte[]? data,
                    out int len,
                    out _,
                    out _);
                Assert.True(readOk);
                Assert.NotNull(data);
                Assert.Equal(4, len);
            }
            finally
            {
                vfs.Close();
            }
        }
        finally
        {
            Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public void ModVfs_InspectAndMount_DecodesNonUtf8Cp932AndGbkZipEntries()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        string tmp = Path.Combine(Path.GetTempPath(), $"lwsmf_cjk_zip_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        try
        {
            byte[] pngMagic = { 0x89, 0x50, 0x4E, 0x47 };
            (string fileName, int codePage, string entryPath, string lookupPath)[] cases =
            {
                ("cp932_mod.zip", 932, "Data/Picture/立ち絵_彩.png", "Picture/立ち絵_彩.png"),
                ("gbk_mod.zip", 936, "Data/Picture/彩色立绘.png", "Picture/彩色立绘.png"),
            };

            foreach (var (fileName, codePage, entryPath, lookupPath) in cases)
            {
                string zipPath = Path.Combine(tmp, fileName);
                Encoding enc = Encoding.GetEncoding(codePage);
                using (var fs = new FileStream(zipPath, FileMode.CreateNew, FileAccess.Write))
                using (var zip = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: false, entryNameEncoding: enc))
                {
                    ZipArchiveEntry entry = zip.CreateEntry(entryPath, CompressionLevel.NoCompression);
                    using Stream s = entry.Open();
                    s.Write(pngMagic, 0, pngMagic.Length);
                }

                ModZipInspectionResult inspect = ModVfs.InspectZipArchive(zipPath);
                Assert.True(inspect.Ok, $"{fileName}: {inspect.Error}");
                Assert.True(inspect.HasModSignature, $"{fileName}: expected mod signature");

                using var vfs = new ModVfs();
                var cfg = new ModConfigFileDto
                {
                    Mods = new List<ModEntryDto>
                    {
                        new() { Id = fileName, Name = fileName, SourcePath = fileName, Enabled = true },
                    }
                };
                vfs.Mount(tmp, cfg);
                string resolved = vfs.ResolveTextureKey(lookupPath);
                Assert.False(string.IsNullOrEmpty(resolved), $"{fileName}: failed to resolve {lookupPath}");
                Assert.DoesNotContain('\uFFFD', resolved);
            }
        }
        finally
        {
            Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public void ModVfs_TextureBareStemFallback_ResolvesUniqueAndSkipsAmbiguous()
    {
        string tmp = Path.Combine(Path.GetTempPath(), $"lwsmf_bare_stem_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        try
        {
            string modZip = Path.Combine(tmp, "bare.zip");
            byte[] pngMagic = { 0x89, 0x50, 0x4E, 0x47 };
            using (var fs = new FileStream(modZip, FileMode.CreateNew, FileAccess.Write))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                foreach (string rel in new[]
                {
                    "Data/cg/unique_color.png",
                    "Data/Picture/dup_color.png",
                    "Data/cg/dup_color.png",
                })
                {
                    ZipArchiveEntry e = zip.CreateEntry(rel, CompressionLevel.NoCompression);
                    using Stream s = e.Open();
                    s.Write(pngMagic, 0, pngMagic.Length);
                }
            }

            using var vfs = new ModVfs();
            vfs.Mount(tmp, new ModConfigFileDto
            {
                Mods = new List<ModEntryDto>
                {
                    new() { Id = "bare", Name = "bare", SourcePath = "bare.zip", Enabled = true },
                }
            });

            Assert.Equal("cg/unique_color.png", vfs.ResolveTextureKey("picture/unique_color.png"));
            Assert.Equal("", vfs.ResolveTextureKey("hword/dup_color.png"));
        }
        finally
        {
            Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public void ScriptProfileHash_IsStableAcrossMetadataAndFormButSensitiveToContent()
    {
        string tmp = Path.Combine(Path.GetTempPath(), $"lwsmf_prof_hash_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        try
        {
            byte[] cePayload = new byte[128];
            for (int i = 0; i < cePayload.Length; i++)
                cePayload[i] = (byte)(i & 0xFF);
            byte[] mapPayload = [0x4D, 0x41, 0x50, 0x00, 0x11, 0x22, 0x33, 0x44];

            string zipPath = Path.Combine(tmp, "fffox_a.zip");
            using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
            {
                WriteZipEntry(zip, "Data/BasicData/CommonEvent.dat", cePayload);
                WriteZipEntry(zip, "Data/MapData/Map001.mps", mapPayload);
            }
            File.SetLastWriteTimeUtc(zipPath, new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc));

            string dirPath = Path.Combine(tmp, "fffox_unpacked");
            string ceDirPath = Path.Combine(dirPath, "Data", "BasicData", "CommonEvent.dat");
            string mapDirPath = Path.Combine(dirPath, "Data", "MapData", "Map001.mps");
            Directory.CreateDirectory(Path.GetDirectoryName(ceDirPath)!);
            Directory.CreateDirectory(Path.GetDirectoryName(mapDirPath)!);
            File.WriteAllBytes(ceDirPath, cePayload);
            File.WriteAllBytes(mapDirPath, mapPayload);
            File.SetLastWriteTimeUtc(ceDirPath, new DateTime(2026, 6, 15, 12, 30, 0, DateTimeKind.Utc));
            File.SetLastWriteTimeUtc(mapDirPath, new DateTime(2026, 6, 16, 8, 0, 0, DateTimeKind.Utc));

            string assetZip = Path.Combine(tmp, "pure_asset.zip");
            using (var zip = ZipFile.Open(assetZip, ZipArchiveMode.Create))
            {
                WriteZipEntry(zip, "Data/Picture/title.png", [0x89, 0x50, 0x4E, 0x47]);
            }

            string zipHash;
            string legacyZipHash;
            using (var vfsZip = new ModVfs())
            {
                vfsZip.Mount(tmp, new ModConfigFileDto
                {
                    Mods = [new() { Id = "fffox_a", Name = "FFFox A", SourcePath = "fffox_a.zip", Enabled = true, Order = 1 }],
                });
                zipHash = vfsZip.ScriptProfileHash;
                legacyZipHash = vfsZip.LegacyScriptProfileHash;
            }

            Assert.Equal(16, zipHash.Length);
            Assert.Matches("^[0-9a-f]{16}$", zipHash);
            Assert.Equal(16, legacyZipHash.Length);
            Assert.NotEqual(zipHash, legacyZipHash);

            // Different ModId, unpacked dir form, and different mtimes yield identical content hash.
            using (var vfsDir = new ModVfs())
            {
                vfsDir.Mount(tmp, new ModConfigFileDto
                {
                    Mods = [new() { Id = "fffox_b", Name = "FFFox B", SourcePath = "fffox_unpacked", Enabled = true, Order = 5 }],
                });
                Assert.Equal(zipHash, vfsDir.ScriptProfileHash);
                Assert.NotEqual(legacyZipHash, vfsDir.LegacyScriptProfileHash);
            }

            // Adding a pure-asset Mod on top leaves ScriptProfileHash unchanged.
            using (var vfsWithAsset = new ModVfs())
            {
                vfsWithAsset.Mount(tmp, new ModConfigFileDto
                {
                    Mods =
                    [
                        new() { Id = "fffox_a", Name = "FFFox A", SourcePath = "fffox_a.zip", Enabled = true, Order = 1 },
                        new() { Id = "daseson", Name = "Asset", SourcePath = "pure_asset.zip", Enabled = true, Order = 2 },
                    ],
                });
                Assert.Equal(zipHash, vfsWithAsset.ScriptProfileHash);
            }

            // Flipping a single byte while keeping file size identical must produce a different hash.
            byte[] mutatedCe = (byte[])cePayload.Clone();
            mutatedCe[64] ^= 0x01;
            File.WriteAllBytes(ceDirPath, mutatedCe);
            using (var vfsMutCe = new ModVfs())
            {
                vfsMutCe.Mount(tmp, new ModConfigFileDto
                {
                    Mods = [new() { Id = "fffox_b", Name = "FFFox B", SourcePath = "fffox_unpacked", Enabled = true, Order = 5 }],
                });
                Assert.NotEqual(zipHash, vfsMutCe.ScriptProfileHash);
            }

            File.WriteAllBytes(ceDirPath, cePayload);
            byte[] mutatedMap = (byte[])mapPayload.Clone();
            mutatedMap[5] ^= 0x01;
            File.WriteAllBytes(mapDirPath, mutatedMap);
            using (var vfsMutMap = new ModVfs())
            {
                vfsMutMap.Mount(tmp, new ModConfigFileDto
                {
                    Mods = [new() { Id = "fffox_b", Name = "FFFox B", SourcePath = "fffox_unpacked", Enabled = true, Order = 5 }],
                });
                Assert.NotEqual(zipHash, vfsMutMap.ScriptProfileHash);
            }

            // Pure-asset Mod only yields empty current and legacy hashes.
            using (var vfsAssetOnly = new ModVfs())
            {
                vfsAssetOnly.Mount(tmp, new ModConfigFileDto
                {
                    Mods = [new() { Id = "daseson", Name = "Asset", SourcePath = "pure_asset.zip", Enabled = true, Order = 1 }],
                });
                Assert.Equal("", vfsAssetOnly.ScriptProfileHash);
                Assert.Equal("", vfsAssetOnly.LegacyScriptProfileHash);
            }
        }
        finally
        {
            Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public void SaveSlotStore_TryMigrateLegacyProfileDir_CopiesWithoutOverwritingAndIsIdempotent()
    {
        string tmp = Path.Combine(Path.GetTempPath(), $"lwsmf_prof_mig_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        try
        {
            string baseSave = Path.Combine(tmp, "save_01.json");
            string legacyHash = "1111111111111111";
            string currentHash = "2222222222222222";
            string oldDir = Path.GetDirectoryName(SaveSlotStore.ResolveProfileSavePath(baseSave, legacyHash))!;
            string newDir = Path.GetDirectoryName(SaveSlotStore.ResolveProfileSavePath(baseSave, currentHash))!;

            // Missing oldDir or identical hashes return false.
            Assert.False(SaveSlotStore.TryMigrateLegacyProfileDir(baseSave, currentHash, legacyHash));
            Assert.False(SaveSlotStore.TryMigrateLegacyProfileDir(baseSave, currentHash, currentHash));
            Assert.False(SaveSlotStore.TryMigrateLegacyProfileDir(baseSave, "", legacyHash));

            Directory.CreateDirectory(oldDir);
            File.WriteAllText(Path.Combine(oldDir, "save_01.json"), "{\"slot\":1}", Encoding.UTF8);
            File.WriteAllText(Path.Combine(oldDir, "save_01.json.bak"), "{\"slot\":1,\"bak\":true}", Encoding.UTF8);
            File.WriteAllText(Path.Combine(oldDir, "System.json"), "{\"sys\":true}", Encoding.UTF8);
            File.WriteAllText(Path.Combine(oldDir, "ignored.txt"), "skip", Encoding.UTF8);

            // First migration copies allowlisted files and preserves oldDir.
            Assert.True(SaveSlotStore.TryMigrateLegacyProfileDir(baseSave, currentHash, legacyHash));
            Assert.Equal("{\"slot\":1}", File.ReadAllText(Path.Combine(newDir, "save_01.json"), Encoding.UTF8));
            Assert.Equal("{\"slot\":1,\"bak\":true}", File.ReadAllText(Path.Combine(newDir, "save_01.json.bak"), Encoding.UTF8));
            Assert.Equal("{\"sys\":true}", File.ReadAllText(Path.Combine(newDir, "System.json"), Encoding.UTF8));
            Assert.False(File.Exists(Path.Combine(newDir, "ignored.txt")));
            Assert.True(File.Exists(Path.Combine(oldDir, "save_01.json")));

            // Calling again is idempotent and returns false without overwriting newDir.
            File.WriteAllText(Path.Combine(newDir, "save_01.json"), "{\"slot\":999}", Encoding.UTF8);
            Assert.False(SaveSlotStore.TryMigrateLegacyProfileDir(baseSave, currentHash, legacyHash));
            Assert.Equal("{\"slot\":999}", File.ReadAllText(Path.Combine(newDir, "save_01.json"), Encoding.UTF8));
        }
        finally
        {
            Directory.Delete(tmp, recursive: true);
        }
    }

    private static void WriteZipEntry(ZipArchive zip, string entryName, byte[] payload)
    {
        ZipArchiveEntry entry = zip.CreateEntry(entryName, CompressionLevel.NoCompression);
        using Stream stream = entry.Open();
        stream.Write(payload, 0, payload.Length);
    }

    [Fact]
    public void TextExpander_NestedAndSelfReferentialDbEscapes_TerminateWithoutStackOverflow()
    {
        var prog = new Program { Id = 1, Title = "test", SelfBase = 0 };
        var inst = new Instance { Program = prog };
        var vars = new Variables();
        vars.SetStr(1, "\\udb[\\s[1]:0:0]");

        string selfRef = TextExpander.Expand("\\s[1]", inst, vars, (k, t, r, c) => "0");
        Assert.NotNull(selfRef);

        var deep = new StringBuilder();
        for (int i = 0; i < 40; i++) deep.Append("\\udb[");
        deep.Append('0');
        for (int i = 0; i < 40; i++) deep.Append(":0:0]");
        string nested = TextExpander.Expand(deep.ToString(), inst, vars, (k, t, r, c) => "1");
        Assert.NotNull(nested);
    }

    [Fact]
    public void ModConfigStore_CorruptedConfigFailsClosed_AndSyncDisablesDiscoveredMods()
    {
        string tmp = Path.Combine(Path.GetTempPath(), $"lwsmf_modcfg_corrupt_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        try
        {
            string modZip = Path.Combine(tmp, "untrusted_mod.zip");
            using (var zip = ZipFile.Open(modZip, ZipArchiveMode.Create))
            {
                WriteZipEntry(zip, "Data/Picture/title.png", [0x89, 0x50, 0x4E, 0x47]);
            }
            string cfgPath = ModConfigStore.GetConfigPath(tmp);
            File.WriteAllText(cfgPath, "{corrupted json", Encoding.UTF8);

            Assert.False(ModConfigStore.TryLoad(tmp, out ModConfigFileDto loaded, out string err));
            Assert.NotEmpty(err);
            Assert.Empty(loaded.Mods);
            string[] corruptBackups = Directory.GetFiles(tmp, Path.GetFileName(cfgPath) + ".corrupt.*");
            Assert.NotEmpty(corruptBackups);

            ModConfigFileDto synced = ModConfigStore.SyncWithDirectory(tmp);
            ModEntryDto entry = Assert.Single(synced.Mods);
            Assert.False(entry.Enabled);
            Assert.True(entry.IgnoreScripts);
        }
        finally
        {
            Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public void ModVfs_MountRejectsDuplicateZipEntryPaths()
    {
        string tmp = Path.Combine(Path.GetTempPath(), $"lwsmf_dup_zip_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        try
        {
            string dupZip = Path.Combine(tmp, "dup_entries.zip");
            using (var zip = ZipFile.Open(dupZip, ZipArchiveMode.Create))
            {
                WriteZipEntry(zip, "Data/BasicData/CommonEvent.dat", [1, 2, 3, 4]);
                WriteZipEntry(zip, "data/basicdata/commonevent.dat", [9, 9, 9, 9]);
            }

            using var vfs = new ModVfs();
            vfs.Mount(tmp, new ModConfigFileDto
            {
                Mods = [new() { Id = "dup", Name = "Dup", SourcePath = "dup_entries.zip", Enabled = true, Order = 1 }],
            });
            Assert.Equal(0, vfs.MountedModCount);
            Assert.Contains(vfs.MountErrors, msg => msg.Contains("重复条目路径", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public void ModVfs_TryExtractNestedPatchZip_RejectsDuplicateEntryPaths()
    {
        string tmp = CreateTempDir("modvfs_nested_dup");
        try
        {
            string dupZip = Path.Combine(tmp, "nested_dup.zip");
            using (var fs = new FileStream(dupZip, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var archive = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: false))
            {
                WriteZipEntry(archive, "Hotfix/Data/Picture/dup.png", [0x89, 0x50, 0x4E, 0x47]);
                WriteZipEntry(archive, "Hotfix/Data/Picture/dup.png", [0x89, 0x50, 0x4E, 0x47]);
            }

            string extracted = Path.Combine(tmp, "nested_dup_extracted.zip");
            Assert.False(ModVfs.TryExtractNestedPatchZip(dupZip, isZip: true, "Hotfix", extracted, out int count, out string err));
            Assert.Equal(0, count);
            Assert.Contains("重复条目路径", err, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public void ModConfigStore_IsSafeRelativeSourcePath_RejectsWindowsReservedDeviceNames()
    {
        Assert.False(ModConfigStore.IsSafeRelativeSourcePath("CON"));
        Assert.False(ModConfigStore.IsSafeRelativeSourcePath("CON.zip"));
        Assert.False(ModConfigStore.IsSafeRelativeSourcePath("nul.zip"));
        Assert.False(ModConfigStore.IsSafeRelativeSourcePath("COM1"));
        Assert.False(ModConfigStore.IsSafeRelativeSourcePath("LPT9.txt"));
        Assert.True(ModConfigStore.IsSafeRelativeSourcePath("my_mod.zip"));
        Assert.True(ModConfigStore.IsSafeRelativeSourcePath("CONsole.zip"));
    }

    [Fact]
    public void ModVfs_GetModDiagnostics_DeduplicatesIntraModLogicalKeysAndTracksOverrides()
    {
        string tmp = CreateTempDir("diag_dedup");
        try
        {
            byte[] pngStub = [0x89, 0x50, 0x4E, 0x47];
            byte[] wolfBytes = BuildMinimalUnencryptedV8Archive(
                "dup.png",
                dataSize: (ulong)pngStub.Length,
                pressDataSize: WolfArchiveReader.NoCompress,
                huffPressDataSize: WolfArchiveReader.NoCompress,
                dataPayload: pngStub,
                huffmanKb: 0xFF);

            string highZip = Path.Combine(tmp, "high.zip");
            using (var zip = ZipFile.Open(highZip, ZipArchiveMode.Create))
            {
                WriteZipEntry(zip, "Data/Picture/shared.png", pngStub);
            }

            string lowZip = Path.Combine(tmp, "low.zip");
            using (var zip = ZipFile.Open(lowZip, ZipArchiveMode.Create))
            {
                WriteZipEntry(zip, "Data/Picture/shared.png", pngStub);
                WriteZipEntry(zip, "Data/Picture/dup.png", pngStub);
                WriteZipEntry(zip, "Data/Picture/unique.png", pngStub);
                WriteZipEntry(zip, "Data/Picture.wolf", wolfBytes);
            }

            using var vfs = new ModVfs();
            vfs.Mount(tmp, new ModConfigFileDto
            {
                Mods =
                [
                    new() { Id = "high", Name = "HighMod", SourcePath = "high.zip", Enabled = true, Order = 2 },
                    new() { Id = "low", Name = "LowMod", SourcePath = "low.zip", Enabled = true, Order = 1 },
                ],
            });

            ModDiagnostics highDiag = vfs.GetModDiagnostics("high");
            Assert.True(highDiag.Mounted);
            Assert.Equal(1, highDiag.TotalFiles);
            Assert.Equal(1, highDiag.WinningFiles);
            Assert.Equal(0, highDiag.OverriddenCount);

            ModDiagnostics lowDiag = vfs.GetModDiagnostics("low");
            Assert.True(lowDiag.Mounted);
            Assert.Equal(3, lowDiag.TotalFiles);
            Assert.Equal(2, lowDiag.WinningFiles);
            Assert.Equal(1, lowDiag.OverriddenCount);
            Assert.Equal(["HighMod"], lowDiag.OverriddenBy);

            ModMountSummary lowSummary = Assert.Single(vfs.Summaries, s => s.Id == "low");
            Assert.Equal(4, lowSummary.FileCount);
            Assert.Equal(2, lowSummary.WinningFiles);
            Assert.Equal(1, lowSummary.OverriddenCount);
        }
        finally
        {
            Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public void ModVfs_HasReparsePointInAncestorChain_RejectsParentReparseOnDiskReadAndMount()
    {
        string tmp = CreateTempDir("ancestor_reparse");
        string? linkToDelete = null;
        string? modLinkToDelete = null;
        try
        {
            string modsDir = Path.Combine(tmp, "mods");
            string modRoot = Path.Combine(modsDir, "mod_a");
            string subDir = Path.Combine(modRoot, "Data", "sub");
            string secretDir = Path.Combine(tmp, "secret");
            Directory.CreateDirectory(subDir);
            Directory.CreateDirectory(secretDir);
            string normalFile = Path.Combine(subDir, "asset.txt");
            File.WriteAllText(normalFile, "NORMAL", Encoding.UTF8);
            File.WriteAllText(Path.Combine(secretDir, "asset.txt"), "SECRET", Encoding.UTF8);

            Assert.False(ModVfs.HasReparsePointInAncestorChain(modRoot, normalFile));

            using var vfs = new ModVfs();
            vfs.Mount(modsDir, new ModConfigFileDto
            {
                Mods = [new() { Id = "mod_a", Name = "ModA", SourcePath = "mod_a", Enabled = true, Order = 1 }],
            });
            Assert.Equal("NORMAL", vfs.ReadTextFile("sub/asset.txt"));

            // Replace mounted subdirectory with a symlink/junction pointing outside the mod root.
            Directory.Delete(subDir, recursive: true);
            if (!TryCreateDirectoryLink(subDir, secretDir))
            {
                return;
            }
            linkToDelete = subDir;

            Assert.True(ModVfs.HasReparsePointInAncestorChain(modRoot, normalFile));
            Assert.Null(vfs.ReadBytes("sub/asset.txt"));
            Assert.False(vfs.TryReadTextureBytes(
                "sub/asset.txt",
                size => new byte[size],
                _ => { },
                out _,
                out _,
                out _,
                out _));

            // Mounting a mod whose root directory (an ancestor of the mod entry) is a reparse point must fail closed.
            string linkedModsDir = Path.Combine(tmp, "linked_mods");
            if (TryCreateDirectoryLink(linkedModsDir, secretDir))
            {
                modLinkToDelete = linkedModsDir;
                string nestedDir = Path.Combine(secretDir, "inner_mod");
                Directory.CreateDirectory(nestedDir);
                File.WriteAllText(Path.Combine(nestedDir, "pic.png"), "x", Encoding.UTF8);
                using var vfs2 = new ModVfs();
                vfs2.Mount(linkedModsDir, new ModConfigFileDto
                {
                    Mods = [new() { Id = "linked", Name = "Linked", SourcePath = "inner_mod", Enabled = true, Order = 1 }],
                });
                Assert.Equal(0, vfs2.MountedModCount);
                Assert.Contains(vfs2.Summaries, s => s.Id == "linked" && !s.Mounted && !string.IsNullOrEmpty(s.Error));
            }
        }
        finally
        {
            if (linkToDelete != null && Directory.Exists(linkToDelete))
            {
                try { Directory.Delete(linkToDelete, recursive: false); } catch { }
            }
            if (modLinkToDelete != null && Directory.Exists(modLinkToDelete))
            {
                try { Directory.Delete(modLinkToDelete, recursive: false); } catch { }
            }
            Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public void ModVfsBridge_SharesAncestorReparseHelperAcrossAllPaths()
    {
        string godotRoot = FindGodotRoot();
        string bridgeSrc = File.ReadAllText(Path.Combine(godotRoot, "presentation", "ModVfsBridge.cs"));

        Assert.DoesNotContain("private static bool HasReparsePointInAncestorChain", bridgeSrc, StringComparison.Ordinal);

        string getModListBody = ExtractMethodBody(bridgeSrc, "public Godot.Collections.Array GetModList", "public bool SetModEnabled");
        string deleteModBody = ExtractMethodBody(bridgeSrc, "public bool DeleteMod", "public Godot.Collections.Dictionary InspectZipForMod");
        string importBody = ExtractMethodBody(bridgeSrc, "public Godot.Collections.Dictionary ImportModZip", "public Godot.Collections.Dictionary ExtractNestedPatchZip");
        string extractBody = ExtractMethodBody(bridgeSrc, "public Godot.Collections.Dictionary ExtractNestedPatchZip", "public bool HasFile");

        Assert.Contains("ModVfs.HasReparsePointInAncestorChain", getModListBody, StringComparison.Ordinal);
        Assert.Contains("ModVfs.HasReparsePointInAncestorChain", deleteModBody, StringComparison.Ordinal);
        Assert.Contains("ModVfs.HasReparsePointInAncestorChain", importBody, StringComparison.Ordinal);
        Assert.Contains("ModVfs.HasReparsePointInAncestorChain", extractBody, StringComparison.Ordinal);
    }

    [Fact]
    public void WolfProjectParser_RejectsInvalidUtf8Names()
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        bw.Write(1u);
        byte[] invalidName = [0xFF, 0xFE, 0x41, 0x00];
        bw.Write((uint)invalidName.Length);
        bw.Write(invalidName);
        bw.Flush();

        WolfProjectParser.ProjectType?[]? parsed = WolfProjectParser.Parse(ms.ToArray(), typeCount: 1);
        Assert.NotNull(parsed);
        Assert.Single(parsed);
        Assert.Null(parsed[0]);
    }

    [Fact]
    public void ModVfs_UsesUnifiedCaseInsensitiveComparersForDuplicateAndLogicalTracking()
    {
        string godotRoot = FindGodotRoot();
        string vfsSrc = string.Join("\n", System.Linq.Enumerable.Select(System.Linq.Enumerable.OrderBy(Directory.GetFiles(Path.Combine(godotRoot, "core_cs"), "ModVfs*.cs"), p => p, StringComparer.Ordinal), File.ReadAllText));
        Assert.Contains("var seenZipPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);", vfsSrc, StringComparison.Ordinal);
        Assert.Contains("var seenLogicalKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);", vfsSrc, StringComparison.Ordinal);
    }

    private static string ExtractMethodBody(string source, string startMarker, string endMarker)
    {
        int start = source.IndexOf(startMarker, StringComparison.Ordinal);
        int end = source.IndexOf(endMarker, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start, $"Could not locate range [{startMarker}]..[{endMarker}].");
        return source[start..end];
    }

    private static bool TryCreateDirectoryLink(string linkPath, string targetPath)
    {
        try
        {
            Directory.CreateSymbolicLink(linkPath, targetPath);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
        }

        if (!OperatingSystem.IsWindows())
            return false;

        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c mklink /J \"{linkPath}\" \"{targetPath}\"",
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using var proc = System.Diagnostics.Process.Start(psi);
            if (proc == null)
                return false;
            proc.WaitForExit(5000);
            return proc.ExitCode == 0 && Directory.Exists(linkPath);
        }
        catch (Exception)
        {
            return false;
        }
    }

    [Fact]
    public void ModVfs_ZipAudioReturnsOnlyFailedRentalsAndAllowsRetryAfterCancellation()
    {
        string tmp = CreateTempDir("zip_audio");
        try
        {
            byte[] payload = [1, 2, 3, 4];
            using (var zip = ZipFile.Open(Path.Combine(tmp, "audio.zip"), ZipArchiveMode.Create))
                WriteZipEntry(zip, "Data/BGM/sample.ogg", payload);
            using var vfs = new ModVfs();
            vfs.Mount(tmp, new ModConfigFileDto
            {
                Mods = [new() { Id = "audio", SourcePath = "audio.zip", Enabled = true }],
            });
            const string path = "BGM/sample.ogg";
            var returned = new List<byte[]>();
            Assert.Throws<OperationCanceledException>(() => vfs.TryReadAudioBytes(path,
                _ => throw new OperationCanceledException(), returned.Add, out _, out _, out _, out _));
            Assert.Empty(returned);
            byte[] shortBuffer = new byte[payload.Length - 1];
            Assert.False(vfs.TryReadAudioBytes(path, _ => shortBuffer, returned.Add,
                out byte[]? failed, out int failedLength, out _, out _));
            Assert.Null(failed);
            Assert.Equal(0, failedLength);
            Assert.Same(shortBuffer, Assert.Single(returned));
            Assert.True(vfs.TryReadAudioBytes(path, size => new byte[size], returned.Add,
                out byte[]? result, out int length, out _, out _));
            Assert.Equal(payload.Length, length);
            Assert.Equal(payload, result);
            Assert.Single(returned);
        }
        finally
        {
            Directory.Delete(tmp, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ModVfs_ZipBufferCallbackAllowsConcurrentCloseAndReentry(bool nestedWolf)
    {
        string tmp = CreateTempDir("zip_callback");
        try
        {
            byte[] payload = new byte[40_000];
            new Random(42).NextBytes(payload);
            using (var zip = ZipFile.Open(Path.Combine(tmp, "textures.zip"), ZipArchiveMode.Create))
            {
                var entry = zip.CreateEntry(nestedWolf ? "Data/Picture.wolf" : "Data/Picture/img.png");
                using Stream stream = entry.Open();
                stream.Write(nestedWolf
                    ? BuildMinimalUnencryptedV8Archive("img.png", (ulong)payload.Length,
                        WolfArchiveReader.NoCompress, WolfArchiveReader.NoCompress, payload, 0xFF)
                    : payload);
            }

            using var vfs = new ModVfs();
            vfs.Mount(tmp, new ModConfigFileDto
            {
                Mods = [new() { Id = "textures", SourcePath = "textures.zip", Enabled = true }],
            });
            Assert.True(vfs.HasFile("Picture/img.png"));
            var timeout = TimeSpan.FromSeconds(5);
            var renting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var closed = new ManualResetEventSlim();
            var close = Task.Run(async () =>
            {
                await renting.Task.WaitAsync(timeout);
                vfs.Close();
                closed.Set();
            });
            var read = Task.Run(() =>
            {
                byte[]? rented = null;
                int returns = 0;
                bool ok = vfs.TryReadTextureBytes("Picture/img.png", size =>
                {
                    renting.SetResult();
                    Assert.True(closed.Wait(timeout), "Close was blocked by the buffer callback");
                    Assert.Equal(0, vfs.FileCount);
                    Assert.Equal(payload.Length, size);
                    return rented = new byte[size];
                }, returned =>
                {
                    Assert.Same(rented, returned);
                    Assert.Equal(0, vfs.FileCount);
                    returns++;
                }, out byte[]? buffer, out int length, out _, out _);

                if (nestedWolf)
                {
                    Assert.False(ok);
                    Assert.Null(buffer);
                    Assert.Equal(0, length);
                    Assert.Equal(1, returns);
                }
                else
                {
                    Assert.True(ok);
                    Assert.Same(rented, buffer);
                    Assert.Equal(payload.Length, length);
                    Assert.Equal(payload, buffer);
                    Assert.Equal(0, returns);
                }
            });
            await Task.WhenAll(read, close).WaitAsync(timeout + timeout);
        }
        finally
        {
            Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public void ModVfs_NestedWolfTempFile_ReadsWithoutDoubleCopyAndCleansUpOnClose()
    {
        string tmp = CreateTempDir("nested_wolf_tmp");
        try
        {
            byte[] payload = new byte[128];
            for (int i = 0; i < payload.Length; i++)
                payload[i] = (byte)(i * 3 + 7);
            byte[] wolfBytes = BuildMinimalUnencryptedV8Archive(
                "wolf_img.png",
                dataSize: (ulong)payload.Length,
                pressDataSize: WolfArchiveReader.NoCompress,
                huffPressDataSize: WolfArchiveReader.NoCompress,
                dataPayload: payload,
                huffmanKb: 0xFF);

            string modZip = Path.Combine(tmp, "wolf_mod.zip");
            using (var zip = ZipFile.Open(modZip, ZipArchiveMode.Create))
            {
                WriteZipEntry(zip, "Data/Picture.wolf", wolfBytes);
            }

            IReadOnlyList<string> tempPaths;
            using (var vfs = new ModVfs())
            {
                vfs.Mount(tmp, new ModConfigFileDto
                {
                    Mods = [new() { Id = "wm", Name = "WolfMod", SourcePath = "wolf_mod.zip", Enabled = true, Order = 1 }],
                });

                tempPaths = vfs.GetNestedWolfTempPaths();
                Assert.Single(tempPaths);
                Assert.True(File.Exists(tempPaths[0]));

                byte[]? direct = vfs.ReadBytes("Picture/wolf_img.png");
                Assert.NotNull(direct);
                Assert.Equal(payload, direct);

                int rentCalls = 0;
                int lastRented = 0;
                bool ok = vfs.TryReadTextureBytes(
                    "Picture/wolf_img.png",
                    size =>
                    {
                        rentCalls++;
                        lastRented = size;
                        return new byte[size];
                    },
                    _ => { },
                    out byte[]? buf,
                    out int len,
                    out _,
                    out _);
                Assert.True(ok);
                Assert.NotNull(buf);
                Assert.Equal(payload.Length, len);
                Assert.Equal(1, rentCalls);
                Assert.Equal(payload.Length, lastRented);
                Assert.Equal(payload, buf![..len]);

                vfs.Close();
                Assert.Empty(vfs.GetNestedWolfTempPaths());
                Assert.False(File.Exists(tempPaths[0]));
            }
        }
        finally
        {
            Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public void WolfArchiveReader_MultiKeyFallbackAndHuffmanDecode_PreserveOutputParity()
    {
        byte[] payload = Encoding.UTF8.GetBytes("hello-multi-key-wolf-archive-parity");
        byte[] archive = BuildEncryptedV8Archive(
            "secret.txt",
            payload,
            WolfArchiveReader.KeyV220,
            cryptVersion: 0x0000);

        using (var reader = WolfArchiveReader.OpenBytes(archive))
        {
            Assert.True(reader.IsEncrypted);
            Assert.Single(reader.Entries);
            byte[] read = reader.ReadEntry(reader.Entries[0]);
            Assert.Equal(payload, read);

            bool ok = reader.TryReadEntryIntoBuffer(
                reader.Entries[0],
                size => new byte[size],
                _ => { },
                out byte[]? buf,
                out int len);
            Assert.True(ok);
            Assert.NotNull(buf);
            Assert.Equal(payload.Length, len);
            Assert.Equal(payload, buf![..len]);
        }

        byte[] huffInput = BuildEncodedHuffmanPayload("ABRACADABRA_HUFFMAN_PARITY"u8);
        byte[] decoded1 = WolfArchiveReader.HuffmanDecode(huffInput);
        byte[] decoded2 = WolfArchiveReader.HuffmanDecode(huffInput);
        Assert.Equal("ABRACADABRA_HUFFMAN_PARITY"u8.ToArray(), decoded1);
        Assert.Equal(decoded1, decoded2);

        string godotRoot = FindGodotRoot();
        string pakSrc = File.ReadAllText(Path.Combine(godotRoot, "presentation", "MediaPakReader.cs"));
        Assert.Contains("private const int GodotReadChunkSize = 64 * 1024;", pakSrc, StringComparison.Ordinal);
    }

    [Fact]
    public void TextExpander_SinglePass_PreservesParityForFlatNestedAndBoundaryEscapes()
    {
        var prog = new Program { Id = 1, Title = "t", SelfBase = 0 };
        var inst = new Instance { Program = prog };
        inst.Self.Set(3, 77);
        var vars = new Variables();
        vars.Set(1, 42);
        vars.SetStr(2, "Alice");
        vars.SetSys(4, 9);
        vars.SetStr(10, "\\v[1]");
        vars.Set(11, 2);

        string noEsc = "plain text with no escapes";
        Assert.Same(noEsc, TextExpander.Expand(noEsc, inst, vars));

        string flat = "\\c[2]Hi \\s[2] v=\\v[1] self=\\cself[3] sys=\\sys[4] db=\\udb[1:2:3]!";
        string flatOut = TextExpander.Expand(flat, inst, vars, (k, t, r, c) => $"{k}-{t}-{r}-{c}");
        Assert.Equal("\\c[2]Hi Alice v=42 self=77 sys=9 db=2-1-2-3!", flatOut);

        Assert.Equal("\\42", TextExpander.Expand("\\\\v[1]", inst, vars));
        Assert.Equal("Alice", TextExpander.Expand("\\s[\\v[11]]", inst, vars));
        Assert.Equal("42", TextExpander.Expand("\\s[10]", inst, vars));

        var many = new StringBuilder();
        for (int i = 0; i < 70; i++)
            many.Append("\\v[1],");
        string manyOut = TextExpander.Expand(many.ToString(), inst, vars);
        Assert.StartsWith("\\v[1],\\v[1],\\v[1],\\v[1],\\v[1],\\v[1],42,", manyOut, StringComparison.Ordinal);
        Assert.EndsWith("42,", manyOut, StringComparison.Ordinal);

        vars.SetStr(20, new string('X', TextExpander.MaxExpandedChars + 10));
        string truncOut = TextExpander.Expand("A\\s[20]Z", inst, vars);
        Assert.Equal(TextExpander.MaxExpandedChars, truncOut.Length);
        Assert.StartsWith("AX", truncOut, StringComparison.Ordinal);
    }

    [Fact]
    public void BattleWiring_ClearsMenuSelectionsAfterBattleEnds()
    {
        var store = new Dictionary<(int, int, int), int>();
        DbValue? ReadCell(DbOp op) =>
            store.TryGetValue((op.DbType, op.DataId, op.ItemId), out int v)
                ? new DbValue(v)
                : new DbValue(0);

        var vm = new EventVm();
        var wiring = new BattleWiring();
        wiring.SetEnabled(false);

        store[(18, 73, 0)] = 1;
        vm.Vars.Set(BattleWiring.VarBattleActive, 1);
        wiring.Tick(vm, ReadCell);

        store[(BattleWiring.CmdListType, 1, 0)] = 1;
        store[(BattleWiring.CmdListType, 1, 3)] = 26;
        store[(18, 73, 0)] = 2;
        Assert.Equal(1, wiring.HarvestMenuRegistrations(vm, ReadCell));
        Assert.Single(wiring.MenuSelections);

        vm.Vars.Set(BattleWiring.VarBattleActive, 0);
        wiring.Tick(vm, ReadCell);
        Assert.Empty(wiring.MenuSelections);
        Assert.Equal(0, wiring.MenuQueueLength);

        // Next battle harvests cleanly without carrying prior entries.
        store[(18, 73, 0)] = 1;
        vm.Vars.Set(BattleWiring.VarBattleActive, 1);
        wiring.Tick(vm, ReadCell);
        store[(BattleWiring.CmdListType, 1, 0)] = 1;
        store[(BattleWiring.CmdListType, 1, 3)] = 99;
        store[(18, 73, 0)] = 2;
        Assert.Equal(1, wiring.HarvestMenuRegistrations(vm, ReadCell));
        Assert.Single(wiring.MenuSelections);
        Assert.Equal(99, wiring.MenuSelections[0].Skill);
    }

    [Fact]
    public void ModVfs_ComputeScriptProfileHashV2_CachesAndInvalidatesOnChange()
    {
        string tmp = CreateTempDir("script_hash_cache");
        try
        {
            string modDir = Path.Combine(tmp, "mod_a");
            string cePath = Path.Combine(modDir, "Data", "BasicData", "CommonEvent.dat");
            Directory.CreateDirectory(Path.GetDirectoryName(cePath)!);
            File.WriteAllBytes(cePath, [1, 2, 3, 4, 5, 6, 7, 8]);
            File.SetLastWriteTimeUtc(cePath, new DateTime(2026, 1, 10, 0, 0, 0, DateTimeKind.Utc));

            var cfg = new ModConfigFileDto
            {
                Mods = [new() { Id = "mod_a", Name = "ModA", SourcePath = "mod_a", Enabled = true, Order = 1 }],
            };

            using var vfs = new ModVfs();
            vfs.Mount(tmp, cfg);
            string hash1 = vfs.ScriptProfileHash;
            Assert.Equal(16, hash1.Length);
            Assert.Equal(1, vfs.ScriptHashCacheMisses);
            Assert.Equal(0, vfs.ScriptHashCacheHits);

            Assert.Equal(hash1, vfs.ComputeCurrentScriptProfileHash());
            Assert.Equal(hash1, vfs.ScriptProfileHash);
            Assert.Equal(1, vfs.ScriptHashCacheMisses);
            Assert.Equal(1, vfs.ScriptHashCacheHits);

            vfs.Mount(tmp, cfg);
            Assert.Equal(hash1, vfs.ScriptProfileHash);
            Assert.Equal(2, vfs.ScriptHashCacheMisses);
            Assert.Equal(1, vfs.ScriptHashCacheHits);

            File.WriteAllBytes(cePath, [9, 8, 7, 6, 5, 4, 3, 2, 1]);
            File.SetLastWriteTimeUtc(cePath, new DateTime(2026, 1, 11, 0, 0, 0, DateTimeKind.Utc));
            vfs.Mount(tmp, cfg);
            string hash2 = vfs.ScriptProfileHash;
            Assert.NotEqual(hash1, hash2);
            Assert.Equal(3, vfs.ScriptHashCacheMisses);
            Assert.Equal(1, vfs.ScriptHashCacheHits);
            vfs.Close();
            Assert.Equal(0, vfs.ScriptHashCacheCount);
        }
        finally
        {
            Directory.Delete(tmp, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ModVfs_RemountReplacesSameMetadataHashEvenWhenOldDigestFinishesLate(bool delayOldDigest)
    {
        string tmp = CreateTempDir("script_remount");
        using var vfs = new ModVfs();
        using var release = new ManualResetEventSlim();
        var computed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var timeout = TimeSpan.FromSeconds(5);
        Task oldMount = Task.CompletedTask;
        try
        {
            string path = Path.Combine(tmp, "mod", "BasicData", "CommonEvent.dat");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, "first"u8.ToArray());
            DateTime stamp = File.GetLastWriteTimeUtc(path);
            var cfg = new ModConfigFileDto
            {
                Mods = [new() { Id = "mod", SourcePath = "mod", Enabled = true }],
            };
            using var reference = new ModVfs();
            reference.Mount(tmp, cfg);
            string original = reference.ScriptProfileHash;
            Assert.Equal(16, original.Length);
            if (delayOldDigest)
            {
                vfs.BeforeScriptHashPublish = () =>
                {
                    computed.SetResult();
                    Assert.True(release.Wait(timeout));
                };
                oldMount = Task.Run(() => vfs.Mount(tmp, cfg));
                await computed.Task.WaitAsync(timeout);
                vfs.BeforeScriptHashPublish = null;
            }
            else
            {
                vfs.Mount(tmp, cfg);
                Assert.Equal(original, vfs.ScriptProfileHash);
            }

            byte[] replacement = "other"u8.ToArray();
            Assert.Equal(new FileInfo(path).Length, replacement.LongLength);
            File.WriteAllBytes(path, replacement);
            File.SetLastWriteTimeUtc(path, stamp);
            Assert.Equal(stamp, File.GetLastWriteTimeUtc(path));
            using var fresh = new ModVfs();
            fresh.Mount(tmp, cfg);
            Assert.NotEqual(original, fresh.ScriptProfileHash);
            Assert.Equal(reference.LegacyScriptProfileHash, fresh.LegacyScriptProfileHash);
            vfs.Mount(tmp, cfg);
            release.Set();
            await oldMount.WaitAsync(timeout);

            Assert.Equal(replacement, vfs.ReadBytes("BasicData/CommonEvent.dat"));
            Assert.Equal(fresh.ScriptProfileHash, vfs.ScriptProfileHash);
            Assert.Equal(fresh.ScriptProfileHash, vfs.ComputeCurrentScriptProfileHash());
            Assert.Equal(1, vfs.ScriptHashCacheCount);
            Assert.Equal(1, vfs.ScriptHashCacheHits);
        }
        finally
        {
            release.Set();
            await oldMount.WaitAsync(timeout);
            Directory.Delete(tmp, recursive: true);
        }
    }

    private static byte[] BuildEncryptedV8Archive(string fileName, byte[] plainPayload, byte[] keyString, ushort cryptVersion)
    {
        byte[] globalKey = WolfArchiveReader.KeyCreateV8(keyString);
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
        headMs.Write(fh);
        fh.Clear();
        BinaryPrimitives.WriteUInt64LittleEndian(fh.Slice(0, 8), nameAddr);
        BinaryPrimitives.WriteUInt64LittleEndian(fh.Slice(8, 8), 0x20UL);
        BinaryPrimitives.WriteUInt64LittleEndian(fh.Slice(40, 8), 0UL);
        BinaryPrimitives.WriteUInt64LittleEndian(fh.Slice(48, 8), (ulong)plainPayload.Length);
        BinaryPrimitives.WriteUInt64LittleEndian(fh.Slice(56, 8), WolfArchiveReader.NoCompress);
        BinaryPrimitives.WriteUInt64LittleEndian(fh.Slice(64, 8), WolfArchiveReader.NoCompress);
        headMs.Write(fh);

        ulong dirTableRel = (ulong)headMs.Position;
        Span<byte> dir = stackalloc byte[32];
        dir.Clear();
        BinaryPrimitives.WriteUInt64LittleEndian(dir.Slice(8, 8), ulong.MaxValue);
        BinaryPrimitives.WriteUInt64LittleEndian(dir.Slice(16, 8), 1UL);
        BinaryPrimitives.WriteUInt64LittleEndian(dir.Slice(24, 8), 72UL);
        headMs.Write(dir);

        byte[] headBytes = headMs.ToArray();
        WolfArchiveReader.KeyConvV8(headBytes, globalKey, 0);

        byte[] combinedKeySrc = new byte[keyString.Length + upper.Length];
        Buffer.BlockCopy(keyString, 0, combinedKeySrc, 0, keyString.Length);
        Buffer.BlockCopy(upper, 0, combinedKeySrc, keyString.Length, upper.Length);
        byte[] perFileKey = WolfArchiveReader.KeyCreateV8(combinedKeySrc);

        byte[] encPayload = (byte[])plainPayload.Clone();
        WolfArchiveReader.KeyConvV8(encPayload, perFileKey, plainPayload.Length);

        ulong nameTabStart = 64UL + (ulong)encPayload.Length;
        byte[] darcHead = new byte[64];
        BinaryPrimitives.WriteUInt16LittleEndian(darcHead.AsSpan(0, 2), WolfArchiveReader.MagicDx);
        BinaryPrimitives.WriteUInt16LittleEndian(darcHead.AsSpan(2, 2), 8);
        BinaryPrimitives.WriteUInt32LittleEndian(darcHead.AsSpan(4, 4), (uint)headBytes.Length);
        BinaryPrimitives.WriteUInt64LittleEndian(darcHead.AsSpan(8, 8), 64UL);
        BinaryPrimitives.WriteUInt64LittleEndian(darcHead.AsSpan(16, 8), nameTabStart);
        BinaryPrimitives.WriteUInt64LittleEndian(darcHead.AsSpan(24, 8), fileTableRel);
        BinaryPrimitives.WriteUInt64LittleEndian(darcHead.AsSpan(32, 8), dirTableRel);
        BinaryPrimitives.WriteUInt32LittleEndian(darcHead.AsSpan(40, 4), 65001u);
        BinaryPrimitives.WriteUInt32LittleEndian(darcHead.AsSpan(44, 4), WolfArchiveReader.FlagNoHeadPress | ((uint)cryptVersion << 16));
        darcHead[48] = 0xFF;

        using var outMs = new MemoryStream(64 + encPayload.Length + headBytes.Length);
        outMs.Write(darcHead);
        outMs.Write(encPayload);
        outMs.Write(headBytes);
        return outMs.ToArray();
    }

    private static byte[] BuildEncodedHuffmanPayload(ReadOnlySpan<byte> data)
    {
        ushort[] weights = new ushort[256];
        foreach (byte b in data)
            weights[b]++;

        ulong[] nodeWeight = new ulong[511];
        int[] parent = new int[511];
        int[] child0 = new int[511];
        int[] child1 = new int[511];
        Array.Fill(parent, -1);
        for (int i = 0; i < 256; i++) nodeWeight[i] = weights[i];
        for (int nodeNum = 256; nodeNum < 511; nodeNum++)
        {
            int min1 = -1, min2 = -1;
            for (int j = 0; j < nodeNum; j++)
            {
                if (parent[j] != -1) continue;
                if (min1 == -1 || nodeWeight[min1] > nodeWeight[j]) { min2 = min1; min1 = j; }
                else if (min2 == -1 || nodeWeight[min2] > nodeWeight[j]) { min2 = j; }
            }
            child0[nodeNum] = min1;
            child1[nodeNum] = min2;
            nodeWeight[nodeNum] = nodeWeight[min1] + nodeWeight[min2];
            parent[min1] = nodeNum;
            parent[min2] = nodeNum;
        }

        var headerBits = new List<int>(64 + 256 * 12);
        void WriteHeaderMsb(uint val, int count)
        {
            for (int i = count - 1; i >= 0; i--)
                headerBits.Add((int)((val >> i) & 1));
        }

        WriteHeaderMsb(15u, 6);
        WriteHeaderMsb((uint)data.Length, 16);
        WriteHeaderMsb(15u, 6);
        WriteHeaderMsb(0u, 16);
        for (int i = 0; i < 256; i++)
        {
            int diff = i == 0 ? weights[0] : weights[i] - weights[i - 1];
            uint minus = diff < 0 ? 1u : 0u;
            uint mag = (uint)Math.Abs(diff);
            int bitNum = mag <= 3 ? 2 : mag <= 15 ? 4 : mag <= 63 ? 6 : mag <= 255 ? 8 : 16;
            WriteHeaderMsb((uint)((bitNum / 2) - 1), 3);
            WriteHeaderMsb(minus, 1);
            WriteHeaderMsb(mag, bitNum);
        }
        while ((headerBits.Count & 7) != 0)
            headerBits.Add(0);

        var bodyBytes = new List<byte>();
        int curByte = 0;
        int bitPos = 0;
        void WriteBodyLsb(int bit)
        {
            curByte |= (bit & 1) << bitPos;
            bitPos++;
            if (bitPos == 8)
            {
                bodyBytes.Add((byte)curByte);
                curByte = 0;
                bitPos = 0;
            }
        }

        var path = new List<int>(32);
        foreach (byte sym in data)
        {
            path.Clear();
            int cur = sym;
            while (cur != 510)
            {
                int p = parent[cur];
                path.Add(child1[p] == cur ? 1 : 0);
                cur = p;
            }
            for (int i = path.Count - 1; i >= 0; i--)
                WriteBodyLsb(path[i]);
        }
        if (bitPos > 0)
            bodyBytes.Add((byte)curByte);

        byte[] result = new byte[(headerBits.Count / 8) + bodyBytes.Count];
        for (int i = 0; i < headerBits.Count; i++)
        {
            if (headerBits[i] != 0)
                result[i >> 3] |= (byte)(1 << (7 - (i & 7)));
        }
        bodyBytes.CopyTo(result, headerBits.Count / 8);
        return result;
    }
}
