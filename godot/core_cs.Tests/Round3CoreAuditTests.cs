using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using Lwsmf.Core;
using Xunit;

namespace Lwsmf.Core.Tests;

public sealed class Round3CoreAuditTests
{
    private static string CreateTempDir(string prefix)
    {
        string dir = Path.Combine(Path.GetTempPath(), $"lwsmf_r3b2_{prefix}_{Guid.NewGuid():N}");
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
    // 1. [R3-01] WolfArchiveReader MaxNameBytes & MaxTotalNameBytes
    // -------------------------------------------------------------------------

    [Fact]
    public void R3_01_WolfArchiveReader_RejectsOversizedBlockBytes_UnterminatedName_AndTotalNameBudget()
    {
        // Case A: pack * 4 > MaxNameBytes (2048) -> pack = 513 => blockBytes = 2052
        byte[] badPack = BuildUnencryptedV8WithCustomName(
            entryCount: 1,
            pack: 513,
            upperBytes: Encoding.ASCII.GetBytes("A.TXT"),
            origBytes: Encoding.ASCII.GetBytes("a.txt\0"));
        Assert.Throws<InvalidDataException>(() => WolfArchiveReader.OpenBytes(badPack));

        // Case B: origName exceeds MaxNameBytes (2048) without NUL terminator within MaxNameBytes
        byte[] longOrigNoNul = new byte[WolfArchiveReader.MaxNameBytes + 16];
        Array.Fill(longOrigNoNul, (byte)'a');
        longOrigNoNul[^1] = 0; // NUL is past MaxNameBytes
        byte[] unterminatedOrig = BuildUnencryptedV8WithCustomName(
            entryCount: 1,
            pack: 2, // blockBytes = 8 <= MaxNameBytes
            upperBytes: Encoding.ASCII.GetBytes("A.TXT"),
            origBytes: longOrigNoNul);
        Assert.Throws<InvalidDataException>(() => WolfArchiveReader.OpenBytes(unterminatedOrig));

        // Case C: Duplicate nameAddr = 4 referencing a valid ~1800-char filename 4000 times.
        // Per entry: origName.Length*2 + upperBytes.Length + fullRel.Length*2 = 1800*2 + 1800 + 1800*2 = 9000 bytes.
        // 4000 entries => 36,000,000 bytes > MaxTotalNameBytes (32 MiB), well below MaxEntries (200,000).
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

    private static byte[] BuildUnencryptedV8WithCustomName(
        int entryCount,
        ushort pack,
        byte[] upperBytes,
        byte[] origBytes)
    {
        int blockBytes = pack * 4;
        ushort parity = 0;
        for (int i = 0; i < upperBytes.Length && i < blockBytes; i++)
            parity = unchecked((ushort)(parity + upperBytes[i]));

        using var nameMs = new MemoryStream();
        nameMs.Write(new byte[4], 0, 4); // root empty entry at 0
        ulong nameAddr = (ulong)nameMs.Position; // 4
        Span<byte> hdr4 = stackalloc byte[4];
        BinaryPrimitives.WriteUInt16LittleEndian(hdr4.Slice(0, 2), pack);
        BinaryPrimitives.WriteUInt16LittleEndian(hdr4.Slice(2, 2), parity);
        nameMs.Write(hdr4);

        byte[] upperBlock = new byte[blockBytes];
        Buffer.BlockCopy(upperBytes, 0, upperBlock, 0, Math.Min(upperBytes.Length, blockBytes));
        nameMs.Write(upperBlock);
        nameMs.Write(origBytes);
        while ((nameMs.Position & 3) != 0)
            nameMs.WriteByte(0);

        ulong fileTableRel = (ulong)nameMs.Position;
        using var headMs = new MemoryStream();
        headMs.Write(nameMs.ToArray());

        Span<byte> fh = stackalloc byte[72];
        fh.Clear();
        headMs.Write(fh); // root dir FILEHEAD at offset 0

        for (int i = 0; i < entryCount; i++)
        {
            fh.Clear();
            BinaryPrimitives.WriteUInt64LittleEndian(fh.Slice(0, 8), nameAddr);
            BinaryPrimitives.WriteUInt64LittleEndian(fh.Slice(8, 8), 0x20UL); // regular file
            BinaryPrimitives.WriteUInt64LittleEndian(fh.Slice(40, 8), 0UL);
            BinaryPrimitives.WriteUInt64LittleEndian(fh.Slice(48, 8), 0UL);
            BinaryPrimitives.WriteUInt64LittleEndian(fh.Slice(56, 8), WolfArchiveReader.NoCompress);
            BinaryPrimitives.WriteUInt64LittleEndian(fh.Slice(64, 8), WolfArchiveReader.NoCompress);
            headMs.Write(fh);
        }

        ulong dirTableRel = (ulong)headMs.Position;
        Span<byte> dir = stackalloc byte[32];
        dir.Clear();
        BinaryPrimitives.WriteUInt64LittleEndian(dir.Slice(8, 8), ulong.MaxValue);
        BinaryPrimitives.WriteUInt64LittleEndian(dir.Slice(16, 8), (ulong)entryCount);
        BinaryPrimitives.WriteUInt64LittleEndian(dir.Slice(24, 8), 72UL);
        headMs.Write(dir);

        byte[] headBytes = headMs.ToArray();
        byte[] darcHead = new byte[64];
        BinaryPrimitives.WriteUInt16LittleEndian(darcHead.AsSpan(0, 2), WolfArchiveReader.MagicDx);
        BinaryPrimitives.WriteUInt16LittleEndian(darcHead.AsSpan(2, 2), 8);
        BinaryPrimitives.WriteUInt32LittleEndian(darcHead.AsSpan(4, 4), (uint)headBytes.Length);
        BinaryPrimitives.WriteUInt64LittleEndian(darcHead.AsSpan(8, 8), 64UL);
        BinaryPrimitives.WriteUInt64LittleEndian(darcHead.AsSpan(16, 8), 64UL);
        BinaryPrimitives.WriteUInt64LittleEndian(darcHead.AsSpan(24, 8), fileTableRel);
        BinaryPrimitives.WriteUInt64LittleEndian(darcHead.AsSpan(32, 8), dirTableRel);
        BinaryPrimitives.WriteUInt32LittleEndian(darcHead.AsSpan(40, 4), 65001u);
        BinaryPrimitives.WriteUInt32LittleEndian(darcHead.AsSpan(44, 4), WolfArchiveReader.FlagNoKey | WolfArchiveReader.FlagNoHeadPress);
        darcHead[48] = 0xFF;

        byte[] full = new byte[64 + headBytes.Length];
        Buffer.BlockCopy(darcHead, 0, full, 0, 64);
        Buffer.BlockCopy(headBytes, 0, full, 64, headBytes.Length);
        return full;
    }

    // -------------------------------------------------------------------------
    // 2. [R3-02] ModVfs ZIP64 EOCD differential & fail-closed
    // -------------------------------------------------------------------------

    [Fact]
    public void R3_02_ModVfs_TryPreflightZipEntryCount_Zip64ThisDiskSentinelAndFailClosed()
    {
        string tmp = CreateTempDir("zip64");
        try
        {
            // Base valid 1-entry ZIP to get valid Central Directory bytes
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

            // Case 1: NumberOfThisDisk == 0xFFFF pointing to ZIP64 EOCD declaring 150,000 entries
            // while 32-bit diskEntries/totalEntries remain 1. Must be rejected!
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

            // Case 2: Sentinel set (thisDisk == 0xFFFF) with MISSING ZIP64 Locator/EOCD,
            // while 32-bit fields look valid (1 entry). Must fail-closed returning false!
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

            // Case 3: Sentinel cdStartDisk == 0xFFFF with missing ZIP64 Locator -> also fail-closed!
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

            // Case 4: Valid ZIP64 with NumberOfThisDisk == 0xFFFF and 1 entry within maxEntries -> passes!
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

    private static int FindEocdOffset(byte[] zipBytes)
    {
        for (int i = zipBytes.Length - 22; i >= 0; i--)
        {
            if (zipBytes[i] == 0x50 && zipBytes[i + 1] == 0x4B && zipBytes[i + 2] == 0x05 && zipBytes[i + 3] == 0x06)
                return i;
        }
        return -1;
    }

    private static void WriteSyntheticZip64Archive(
        string outPath,
        byte[] prefixWithCd,
        uint cdOffset,
        uint cdSize,
        ushort eocdThisDisk,
        ushort eocdCdStartDisk,
        ushort eocdDiskEntries,
        ushort eocdTotalEntries,
        ulong z64DiskEntries,
        ulong z64TotalEntries,
        bool includeZip64Locator)
    {
        using var ms = new MemoryStream(prefixWithCd.Length + 128);
        ms.Write(prefixWithCd);

        if (includeZip64Locator)
        {
            long z64EocdOffset = ms.Position;
            Span<byte> z64 = stackalloc byte[56];
            z64.Clear();
            z64[0] = 0x50; z64[1] = 0x4B; z64[2] = 0x06; z64[3] = 0x06;
            BinaryPrimitives.WriteUInt64LittleEndian(z64.Slice(4, 8), 44UL);
            BinaryPrimitives.WriteUInt64LittleEndian(z64.Slice(24, 8), z64DiskEntries);
            BinaryPrimitives.WriteUInt64LittleEndian(z64.Slice(32, 8), z64TotalEntries);
            BinaryPrimitives.WriteUInt64LittleEndian(z64.Slice(40, 8), cdSize);
            BinaryPrimitives.WriteUInt64LittleEndian(z64.Slice(48, 8), cdOffset);
            ms.Write(z64);

            Span<byte> loc = stackalloc byte[20];
            loc.Clear();
            loc[0] = 0x50; loc[1] = 0x4B; loc[2] = 0x06; loc[3] = 0x07;
            BinaryPrimitives.WriteUInt64LittleEndian(loc.Slice(8, 8), (ulong)z64EocdOffset);
            BinaryPrimitives.WriteUInt32LittleEndian(loc.Slice(16, 4), 1u);
            ms.Write(loc);
        }

        Span<byte> eocd = stackalloc byte[22];
        eocd.Clear();
        eocd[0] = 0x50; eocd[1] = 0x4B; eocd[2] = 0x05; eocd[3] = 0x06;
        BinaryPrimitives.WriteUInt16LittleEndian(eocd.Slice(4, 2), eocdThisDisk);
        BinaryPrimitives.WriteUInt16LittleEndian(eocd.Slice(6, 2), eocdCdStartDisk);
        BinaryPrimitives.WriteUInt16LittleEndian(eocd.Slice(8, 2), eocdDiskEntries);
        BinaryPrimitives.WriteUInt16LittleEndian(eocd.Slice(10, 2), eocdTotalEntries);
        BinaryPrimitives.WriteUInt32LittleEndian(eocd.Slice(12, 4), cdSize);
        BinaryPrimitives.WriteUInt32LittleEndian(eocd.Slice(16, 4), cdOffset);
        ms.Write(eocd);

        File.WriteAllBytes(outPath, ms.ToArray());
    }

    // -------------------------------------------------------------------------
    // 3. [R3-04, R3-05, R3-06] WolfDataLoader, LegacySaveImporter, HBOX 32 MiB
    // -------------------------------------------------------------------------

    [Fact]
    public void R3_04_WolfDataLoader_RejectsCumulativeSlotsOverflow_AndMoveRouteExceedingRemainingBytes()
    {
        // Case A: CommonEvent.dat with 3 events of 700,000 empty 3-byte slots each = 2,100,000 > MaxTotalSlotsPerFile (2,000,000)
        using var ceMs = new MemoryStream();
        using var ceBw = new BinaryWriter(ceMs, Encoding.UTF8, leaveOpen: true);
        ceBw.Write(new byte[] { 0x00, 0x57, 0x00, 0x00, 0x4F, 0x4C }); // CommonMagic
        ceBw.Write((byte)0x55);
        ceBw.Write(new byte[] { (byte)'F', (byte)'C', 0x00 });
        ceBw.Write((byte)0xC9);
        ceBw.Write(3u); // count

        const int slotsPerEvent = 700_000;
        byte[] emptySlotsBlock = new byte[slotsPerEvent * 3]; // paramCount=0, branchDepth=0, emptyStrCount=0
        for (int e = 0; e < 3; e++)
        {
            ceBw.Write((byte)0x8E);
            ceBw.Write((uint)(e + 1));
            ceBw.Write((byte)0); // rawCondition
            ceBw.Write(0); // condVar
            ceBw.Write(0); // condVal
            ceBw.Write((byte)0); // arg_num_count
            ceBw.Write((byte)0); // arg_str_count
            ceBw.Write(0u); // empty TStr title
            ceBw.Write((uint)slotsPerEvent);
            ceBw.Write(emptySlotsBlock);
            ceBw.Write(new byte[] { 0x01, 0x00, 0x00, 0x00, 0x00 }); // CommonUnknown4
            ceBw.Write(0u); // memo
            ceBw.Write((byte)0x8F);
            ceBw.Write(0u); // arg_names
            ceBw.Write(0u); // argPageCount
            ceBw.Write(0u); // strPageCount
            ceBw.Write(0u); // valPageCount
            ceBw.Write(0);  // default_values
            ceBw.Write((byte)0x90);
            ceBw.Write(0u); // color
            for (int s = 0; s < 100; s++) ceBw.Write(0u);
            ceBw.Write((byte)0x91);
            ceBw.Write(new byte[] { 0x01, 0x00, 0x00, 0x00, 0x00 });
            ceBw.Write((byte)0x92);
            ceBw.Write(0u); // return_name
            ceBw.Write(0u); // returnValueId
            ceBw.Write((byte)0x92);
        }
        ceBw.Write((byte)0x90);
        ceBw.Flush();
        Assert.Throws<InvalidDataException>(() => WolfDataLoader.ParseCommonEvents(ceMs.ToArray()));

        // Case B: MoveRoute with count = 50,000 (<= 100,000) in a tiny .mps buffer -> rejected by Remaining / 3
        using var mapMs = new MemoryStream();
        using var mapBw = new BinaryWriter(mapMs, Encoding.UTF8, leaveOpen: true);
        mapBw.Write(new byte[] { 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, (byte)'W', (byte)'O', (byte)'L', (byte)'F', (byte)'M', 0x00 });
        mapBw.Write((byte)0x55);
        mapBw.Write(new byte[] { 0, 0, 0 });
        mapBw.Write(100u); // unknown1
        mapBw.Write((byte)0x65); // version
        mapBw.Write(0u); // map name
        mapBw.Write(0u); // tilesetId
        mapBw.Write(1u); // width
        mapBw.Write(1u); // height
        mapBw.Write(1u); // eventCount
        mapBw.Write(0xFFFFFFFFu); // no tile data
        // Map event header
        mapBw.Write((byte)0x6F);
        mapBw.Write(12345u);
        mapBw.Write(1u); // eventId
        mapBw.Write(0u); // name
        mapBw.Write(0u); // x
        mapBw.Write(0u); // y
        mapBw.Write(1u); // pageCount
        mapBw.Write(0u); // sep
        // Map page header
        mapBw.Write((byte)0x79);
        mapBw.Write(0u); // graphic_chip_id
        mapBw.Write(0u); // graphic
        mapBw.Write((byte)2); // direction
        mapBw.Write((byte)0); // frame
        mapBw.Write((byte)255); // opacity
        mapBw.Write((byte)0); // display_type
        mapBw.Write((byte)0); // trigger
        for (int i = 0; i < 4; i++) mapBw.Write((byte)0); // switches
        for (int i = 0; i < 4; i++) mapBw.Write(0u); // variables
        for (int i = 0; i < 4; i++) mapBw.Write(0); // values
        // MoveRoute header with count = 50,000 and no remaining command bytes
        for (int i = 0; i < 6; i++) mapBw.Write((byte)0);
        mapBw.Write(50_000u);
        mapBw.Flush();
        Assert.Throws<InvalidDataException>(() => WolfDataLoader.ParseMap(mapMs.ToArray(), 1, "TestMap.mps"));
    }

    [Fact]
    public void R3_05_LegacySaveImporter_RejectsVariableDatabaseExceedingMaxTotalDbCells()
    {
        byte[] baseEncrypted = LegacySaveExporter.ExportSaveState(new SaveState());
        byte[] basePlain = LegacySaveImporter.Decrypt(baseEncrypted);

        // basePlain ends with: 0x6F (WriteVarDb marker), 0u (typeCount=0), 0x00 (SavePart7=0), 0x19 (EndByte)
        Assert.Equal((byte)0x6F, basePlain[^7]);
        Assert.Equal((byte)0x19, basePlain[^1]);

        int prefixLen = basePlain.Length - 7;
        const int typeCount = 6;
        const int fieldsPerType = 100;
        const int rowsPerType = 1000; // 6 * 100 * 1000 = 600,000 > MaxTotalDbCells (500,000)

        using var ms = new MemoryStream(prefixLen + 4_000_000);
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        bw.Write(basePlain, 0, prefixLen);
        bw.Write((byte)0x6F);
        bw.Write((uint)typeCount);

        byte[] zeroCellRow = new byte[fieldsPerType * 4];
        for (int t = 0; t < typeCount; t++)
        {
            bw.Write(fieldsPerType); // unk >= 0 => cfg.Length = fieldsPerType
            for (int f = 0; f < fieldsPerType; f++)
                bw.Write(0u); // < 2000 => numeric int cell
            bw.Write((uint)rowsPerType);
            for (int row = 0; row < rowsPerType; row++)
                bw.Write(zeroCellRow);
        }
        bw.Write((byte)0); // SavePart7
        bw.Write((byte)0x19); // EndByte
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
    public void R3_06_Hbox21SlotBundleProbeAndGlobalImport_Enforce32MiBBudget()
    {
        // Build a 21-slot HBOX bundle (RPG File1..20 + RPG Common) where each entry is ~1.7 MiB UTF-16
        // (< 8 MiB single-entry limit, but 21 * ~1.7 MiB > 32 MiB cumulative budget).
        string slotPadding = new string('A', 860_000); // ~1.72 MiB UTF-16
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

        // Also verify ImportHboxBundleToSaveDir accounts for RPG Global inside the same 32 MiB budget.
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

            // RPG Global (~6.4 MiB) + 4 slots (~6.8 MiB each) = ~33.6 MiB > 32 MiB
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

    // -------------------------------------------------------------------------
    // 4. [R3-15] AuthFailureTracker cap, global expiry reset, unlocked RetryAfterMs
    // -------------------------------------------------------------------------

    [Fact]
    public void R3_15_AuthFailureTracker_CapsClientMap_ResetsExpiredGlobalLockout_AndReturnsZeroRetryWhenUnlocked()
    {
        long now = 10_000;
        var tracker = new AuthFailureTracker(perClientThreshold: 3, globalThreshold: 5, lockoutMs: 1_000, nowMs: () => now);

        // Unlocked failure must report RetryAfterMs == 0
        AuthFailureResult first = tracker.RegisterFailure("10.0.0.1");
        Assert.False(first.Locked);
        Assert.Equal(0, first.RetryAfterMs);
        Assert.Equal(1, first.ClientFailures);
        Assert.Equal(1, first.GlobalFailures);

        // Trigger global lockout at 5 failures
        Assert.False(tracker.RegisterFailure("10.0.0.2").Locked);
        Assert.False(tracker.RegisterFailure("10.0.0.3").Locked);
        Assert.False(tracker.RegisterFailure("10.0.0.4").Locked);
        AuthFailureResult globalLocked = tracker.RegisterFailure("10.0.0.5");
        Assert.True(globalLocked.Locked);
        Assert.Equal(1_000, globalLocked.RetryAfterMs);

        // Advance past lockout WITHOUT calling RemainingLockoutMs first; RegisterFailure must reset expired global lockout
        now += 1_001;
        AuthFailureResult afterExpiry = tracker.RegisterFailure("10.0.0.6");
        Assert.False(afterExpiry.Locked);
        Assert.Equal(0, afterExpiry.RetryAfterMs);
        Assert.Equal(1, afterExpiry.GlobalFailures);

        // > 1024 unique IPs must remain bounded at MaxTrackedClients (1024)
        tracker.Clear();
        var capTracker = new AuthFailureTracker(perClientThreshold: 5, globalThreshold: 100_000, lockoutMs: 5_000, nowMs: () => now);
        for (int i = 0; i < 1_500; i++)
        {
            now += 1;
            AuthFailureResult res = capTracker.RegisterFailure($"192.168.{i / 256}.{i % 256}");
            Assert.False(res.Locked);
            Assert.Equal(0, res.RetryAfterMs);
            Assert.True(capTracker.TrackedClientCount <= AuthFailureTracker.MaxTrackedClients);
        }
        Assert.Equal(AuthFailureTracker.MaxTrackedClients, capTracker.TrackedClientCount);
    }
}
