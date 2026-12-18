using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Lwsmf.Core;
using Xunit;

namespace Lwsmf.Core.Tests;

internal static class AuditTestFixtures
{
    internal static string CreateTempDir(string prefix)
    {
        string dir = Path.Combine(Path.GetTempPath(), $"lwsmf_audit_{prefix}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    internal static string FindGodotRoot()
    {
        DirectoryInfo? dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            string candidate = Path.Combine(dir.FullName, "godot");
            if (Directory.Exists(Path.Combine(candidate, "presentation"))
                && Directory.Exists(Path.Combine(candidate, "core_cs")))
            {
                return candidate;
            }
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate godot/ directory from test base directory.");
    }

    internal static int FindEocdOffset(byte[] zipBytes)
    {
        for (int i = zipBytes.Length - 22; i >= 0; i--)
        {
            if (zipBytes[i] == 0x50 && zipBytes[i + 1] == 0x4B && zipBytes[i + 2] == 0x05 && zipBytes[i + 3] == 0x06)
                return i;
        }
        return -1;
    }

    internal static void WriteSyntheticZip64Archive(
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

    internal static void PatchZipUncompressedSize(byte[] zipBytes, uint expectedOrigSize, uint forgedSize)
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

    internal static byte[] BuildStoredHuffmanPayload(int outputLength)
    {
        var bits = new List<int>(64 + 256 * 6 + outputLength * 8);
        void WriteBitsMsb(uint value, int count)
        {
            for (int i = count - 1; i >= 0; i--)
                bits.Add((int)((value >> i) & 1));
        }

        WriteBitsMsb(15u, 6);
        WriteBitsMsb((uint)outputLength, 16);
        WriteBitsMsb(15u, 6);
        WriteBitsMsb(0u, 16);
        for (int i = 0; i < 256; i++)
        {
            WriteBitsMsb(0u, 3);
            WriteBitsMsb(0u, 1);
            WriteBitsMsb(i == 0 ? 1u : 0u, 2);
        }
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

    internal static byte[] BuildMinimalUnencryptedV8Archive(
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
        headMs.Write(fh);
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

    internal static byte[] BuildUnencryptedV8WithCustomName(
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
        nameMs.Write(new byte[4], 0, 4);
        ulong nameAddr = (ulong)nameMs.Position;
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
        headMs.Write(fh);

        for (int i = 0; i < entryCount; i++)
        {
            fh.Clear();
            BinaryPrimitives.WriteUInt64LittleEndian(fh.Slice(0, 8), nameAddr);
            BinaryPrimitives.WriteUInt64LittleEndian(fh.Slice(8, 8), 0x20UL);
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

    internal static byte[] BuildHuffmanHeaderOnly(uint origSize)
    {
        var bits = new List<int>(64 + 256 * 6);
        void WriteBitsMsb(uint value, int count)
        {
            for (int i = count - 1; i >= 0; i--)
                bits.Add((int)((value >> i) & 1));
        }

        WriteBitsMsb(31u, 6);
        WriteBitsMsb(origSize, 32);
        WriteBitsMsb(15u, 6);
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

    internal static byte[] BuildCommonEventHeader(uint count, int bodyBytes)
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

    internal static byte[] BuildSingleCommonEventStream(uint eid, uint argPageCount)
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
        WriteU32(1);
        ms.WriteByte(0x8E);
        WriteU32(eid);
        ms.WriteByte(0);
        WriteU32(0);
        WriteU32(0);
        ms.WriteByte(0);
        ms.WriteByte(0);
        WriteU32(0);
        WriteU32(0);
        ms.Write([0x01, 0x00, 0x00, 0x00, 0x00]);
        WriteU32(0);
        ms.WriteByte(0x8F);
        WriteU32(0);
        WriteU32(argPageCount);
        ms.Write(new byte[512]);
        return ms.ToArray();
    }

    internal static List<(Regex Pattern, string Replacement)> LoadPathRedactorRulesFromSource(string pathRedactorCs)
    {
        var ruleLineRx = new Regex(
            @"\(new Regex\(@""((?:[^""]|"""")*)"",\s*([^,]+),\s*TimeSpan\.FromMilliseconds\(\d+\)\),\s*""([^""]*)""\)",
            RegexOptions.Compiled);
        var rules = new List<(Regex, string)>();
        foreach (Match m in ruleLineRx.Matches(pathRedactorCs))
        {
            string pattern = m.Groups[1].Value.Replace("\"\"", "\"");
            string optsRaw = m.Groups[2].Value;
            string repl = m.Groups[3].Value;
            RegexOptions opts = RegexOptions.Compiled;
            if (optsRaw.Contains("RegexOptions.IgnoreCase", StringComparison.Ordinal))
            {
                opts |= RegexOptions.IgnoreCase;
            }
            rules.Add((new Regex(pattern, opts, TimeSpan.FromMilliseconds(200)), repl));
        }
        return rules;
    }

    internal static string ApplyPathRedactorRules(List<(Regex Pattern, string Replacement)> rules, string input)
    {
        string text = input;
        foreach (var (rx, repl) in rules)
        {
            text = rx.Replace(text, repl);
        }
        return text;
    }
}

internal sealed class TestVmSession : IVmSession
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

internal sealed class TestGameView : IGameSessionView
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

internal sealed class PictureCaptureHost : NullHost
{
    public readonly List<PictureCmd> Commands = new();
    public override void Picture(PictureCmd cmd) => Commands.Add(cmd);
}
