using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Lwsmf.Core;

/// <summary>
/// Serializes a <see cref="SaveState"/> into a retail WOLF RPG Editor encrypted <c>.sav</c> binary
/// supporting Steam <c>0x008C</c> (140), <c>0x008D</c> (141), and DLsite <c>0x008E</c> (142).
/// </summary>
public static class LegacySaveExporter
{
    public const ushort SteamFileVersion = 0x008C;
    public const ushort Dlsite141FileVersion = 0x008D;
    public const ushort DlsiteFileVersion = 0x008E;
    public const int TrailerLen141 = 272;
    public const int TrailerLen142 = 276;
    public const string DefaultSteamTitle = "妹相随～黑白世界的缤纷冒险～";
    public const string DefaultDlsiteTitle = "妹！せいかつ　～ファンタジー～";

    /// <summary>Convert the canonical 60 fps frame counter back to retail .sav play-time seconds.</summary>
    public static uint PlaySecondsFromFrames(ulong frames) =>
        (uint)Math.Min(frames / 60UL, uint.MaxValue);

    private const int HeaderLen = 0x14;
    private const byte StartByte = 0x19;
    private const byte EndByte = 0x19;
    private const byte Utf8Flag = 0x55;
    private const int NormalVarCount = 800;
    public const int RetailStrVarCount = 26;
    private const int EventGroups = 550;
    private const int SelfNumCount = 100;
    private const int SelfStrCount = 5;
    private const int MapSelfBase = 100;
    private const int MapSelfMinSlots = 10;
    private const int MapSelfMaxSlots = 100;
    private const int MaxMapEventId = 4096;
    private const string DefaultMapChipImage = "MapChip/kiri_project.png";
    private const string DefaultBackgroundImage = "cg/bg_01_home_d.jpg";
    private const uint NeutralPictureRgb = 0x0064_6464u;

    private static readonly uint[] Part1TailVars = [0, 0, 0, 0, 100, 100, 0, 0, 0, 0, 100];
    internal static readonly int[] DefaultRetailSysVars = [1, 8, 2000, 512, 240, 0, 1, 2, 0, 0, 0, 0, 0];

    // Static tileset passability bitmap for SampleMapA (MapChip/kiri_project.png, TileSet[0][0..191],
    // 89 non-zero words; byte-identical across all retail Steam 0x8C and DLsite 0x8E slot saves).
    internal static readonly uint[] DefaultSampleMapAPart1BitmapWords =
    [
        0x00000000u, 0x00000000u, 0x00000000u, 0x00000000u, 0x0000000Fu, 0x0000000Fu, 0x0000000Fu, 0x00000210u,
        0x00000200u, 0x00000200u, 0x00000000u, 0x00000000u, 0x00000000u, 0x00000000u, 0x0000000Fu, 0x0000000Fu,
        0x00000000u, 0x00000000u, 0x00000000u, 0x00000000u, 0x00000000u, 0x00000000u, 0x00000000u, 0x00000000u,
        0x00000000u, 0x00000000u, 0x00000000u, 0x00000000u, 0x00000000u, 0x00000000u, 0x00000000u, 0x00000000u,
        0x00000040u, 0x00000000u, 0x00000000u, 0x00000000u, 0x00000000u, 0x00000000u, 0x00000000u, 0x00000000u,
        0x0000000Fu, 0x0000000Fu, 0x0000000Fu, 0x0000000Fu, 0x0000000Fu, 0x0000000Fu, 0x0000000Fu, 0x0000000Fu,
        0x0000000Fu, 0x0000000Fu, 0x0000000Fu, 0x0000000Fu, 0x0000000Fu, 0x0000000Fu, 0x0000000Fu, 0x0000000Fu,
        0x00000000u, 0x00000000u, 0x00000000u, 0x00000000u, 0x00000000u, 0x00000000u, 0x00000000u, 0x00000000u,
        0x00000000u, 0x00000000u, 0x00000000u, 0x00000000u, 0x00000000u, 0x00000000u, 0x00000000u, 0x00000000u,
        0x00000300u, 0x00000300u, 0x00000300u, 0x00000300u, 0x00000300u, 0x00000000u, 0x00000300u, 0x00000300u,
        0x00000300u, 0x00000300u, 0x00000300u, 0x00000000u, 0x00000000u, 0x00000000u, 0x00000000u, 0x00000000u,
        0x00000300u, 0x00000300u, 0x00000300u, 0x0000000Fu, 0x0000000Fu, 0x0000000Fu, 0x0000000Fu, 0x00000000u,
        0x00000300u, 0x0000000Fu, 0x00000300u, 0x0000000Fu, 0x0000000Fu, 0x0000000Fu, 0x0000000Fu, 0x0000000Fu,
        0x0000000Au, 0x0000000Fu, 0x0000000Cu, 0x0000000Fu, 0x0000000Fu, 0x0000000Fu, 0x0000000Fu, 0x0000000Fu,
        0x00000002u, 0x00000000u, 0x00000004u, 0x00000000u, 0x00000000u, 0x00000000u, 0x00000000u, 0x00000000u,
        0x00000002u, 0x00000000u, 0x00000004u, 0x00000002u, 0x00000004u, 0x00000000u, 0x0000000Eu, 0x00000000u,
        0x00000000u, 0x0000000Fu, 0x0000000Fu, 0x0000000Fu, 0x0000000Fu, 0x00000000u, 0x00000000u, 0x00000000u,
        0x00000000u, 0x00000000u, 0x00000000u, 0x00000000u, 0x00000000u, 0x00000000u, 0x00000000u, 0x00000000u,
        0x00000000u, 0x00000000u, 0x00000000u, 0x00000000u, 0x00000000u, 0x00000000u, 0x00000000u, 0x00000000u,
        0x00000000u, 0x00000000u, 0x00000000u, 0x00000000u, 0x00000000u, 0x00000000u, 0x00000000u, 0x00000000u,
        0x00000300u, 0x00000300u, 0x00000300u, 0x00000300u, 0x00000300u, 0x00000300u, 0x00000300u, 0x00000300u,
        0x00000300u, 0x00000300u, 0x00000300u, 0x0000000Fu, 0x0000000Fu, 0x0000000Fu, 0x0000000Fu, 0x0000000Fu,
        0x00000000u, 0x0000000Fu, 0x00000000u, 0x0000000Fu, 0x0000000Fu, 0x0000000Fu, 0x00000000u, 0x00000000u,
        0x00000000u, 0x00000000u, 0x00000000u, 0x00000000u, 0x00000000u, 0x00000000u, 0x00000000u, 0x00000000u,
    ];
    private static readonly int[][] RetailExtraVarBanks =
    [
        [0, 0, 0, 0],
        [0, 0, 0, 0, 0, 0, 0],
        [0, 0, 0, 0],
        [0],
        [0],
        [0],
        [512, 288, 512, 288, 24, 19],
        [0],
        [0, 0, 0, 0, 0, 0, 0, 0, 0, 0],
    ];

    /// <summary>Encode a slot <see cref="SaveState"/> into encrypted retail <c>.sav</c> bytes.</summary>
    public static byte[] ExportSaveState(SaveState state, GameDatabase? db = null, string title = "",
        ushort targetFileVersion = SteamFileVersion)
    {
        ArgumentNullException.ThrowIfNull(state);
        SaveState exportView = BuildSlotExportView(state, out bool ensureSampleMapAIntroDone);
        byte[] plain = BuildPlaintext(exportView, db, ResolveTitle(title, targetFileVersion),
            targetFileVersion, includePictures: true, includeVarDb: true,
            ensureSampleMapAIntroDone: ensureSampleMapAIntroDone);
        return LegacySaveImporter.Decrypt(plain);
    }

    /// <summary>
    /// Build a zero-side-effect shallow export view for slot <c>.sav</c> serialization.
    /// WOLF <c>.sav</c> files omit coroutine stacks, so states with active instances or a
    /// pending Save-UI lock (<c>var[302] == 1</c>) are normalized on the copy to trigger
    /// SampleMapA Ev3 (<c>var[302] = 2</c>), mark Ev0 intro complete, and drop transient UI pictures.
    /// </summary>
    private static SaveState BuildSlotExportView(SaveState source, out bool ensureSampleMapAIntroDone)
    {
        bool isHbox = string.Equals(source.SourceFormat, SaveFormatIds.HboxRmmv, StringComparison.Ordinal);
        bool needsCoroutineLessLanding = (source.Instances is { Count: > 0 })
            || SaveMigrator.NeedsRetailPostLoadTrigger(source.Vars);
        ensureSampleMapAIntroDone = isHbox || needsCoroutineLessLanding;

        List<int> exportVars;
        if (needsCoroutineLessLanding)
        {
            int srcCount = source.Vars?.Count ?? 0;
            exportVars = new List<int>(Math.Max(srcCount, 303));
            if (source.Vars != null) exportVars.AddRange(source.Vars);
            while (exportVars.Count <= 302) exportVars.Add(0);
            SaveMigrator.ApplyRetailPostLoadVars(exportVars, report: null, force: true);
        }
        else
        {
            exportVars = source.Vars ?? new List<int>();
        }

        List<SavedPicture> exportPictures = source.Pictures is { Count: > 0 }
            ? SaveMigrator.SanitizeRestoredPictures(source.Pictures)
            : new List<SavedPicture>();

        return new SaveState
        {
            Schema = source.Schema,
            SchemaVersion = source.SchemaVersion,
            SavedAt = source.SavedAt,
            PlayFrames = source.PlayFrames,
            MapId = source.MapId,
            MapFile = source.MapFile,
            LeaderX = source.LeaderX,
            LeaderY = source.LeaderY,
            Facing = source.Facing,
            Vars = exportVars,
            StrVars = source.StrVars,
            SysVars = source.SysVars,
            SysStrVars = source.SysStrVars,
            SelfVars = source.SelfVars,
            CommonSelf = source.CommonSelf,
            MapEvents = source.MapEvents,
            Instances = new List<SavedInstance>(),
            Pictures = exportPictures,
            Audio = source.Audio,
            DbOverlays = source.DbOverlays,
            Part1BitmapWords = source.Part1BitmapWords,
            Part2TrailerBase64 = source.Part2TrailerBase64,
            SourceFormat = source.SourceFormat,
            SourceVersion = source.SourceVersion,
        };
    }

    /// <summary>Encode a system <see cref="SaveState"/> into encrypted retail <c>System.sav</c> bytes.</summary>
    public static byte[] ExportSystemState(SaveState systemState, string title = "",
        ushort targetFileVersion = SteamFileVersion, GameDatabase? db = null)
    {
        ArgumentNullException.ThrowIfNull(systemState);
        bool includeVarDb = db != null || systemState.DbOverlays != null;
        byte[] plain = BuildPlaintext(systemState, db, ResolveTitle(title, targetFileVersion),
            targetFileVersion, includePictures: false, includeVarDb: includeVarDb,
            ensureSampleMapAIntroDone: false);
        return LegacySaveImporter.Decrypt(plain);
    }

    private static string ResolveTitle(string title, ushort targetFileVersion)
    {
        if (!string.IsNullOrWhiteSpace(title)
            && !string.Equals(title, "LWSMF Save", StringComparison.Ordinal)
            && !title.StartsWith("LWSMF Save ", StringComparison.Ordinal)
            && !string.Equals(title, "LWSMF System", StringComparison.Ordinal)
            && !title.StartsWith("LWSMF System", StringComparison.Ordinal))
        {
            return title;
        }
        return targetFileVersion >= Dlsite141FileVersion ? DefaultDlsiteTitle : DefaultSteamTitle;
    }

    /// <summary>Atomically write encrypted <c>.sav</c> bytes via temporary file replacement.</summary>
    public static void WriteAtomic(string path, byte[] data) => AtomicFileIo.WriteBytes(path, data);

    /// <summary>
    /// Encode a text picture string back into WOLF's SavePart5_1 <c>md1</c> style bytecode
    /// (<c>\E</c>, <c>\f[n]</c>, <c>\c[n]</c>) with trailing NUL byte.
    /// </summary>
    public static byte[] EncodePictureText(string text)
    {
        using var ms = new MemoryStream(Math.Max(16, text.Length * 2));
        Span<byte> escapeBuf = stackalloc byte[8];
        Span<byte> utf8Buf = stackalloc byte[4];
        int i = 0;
        while (i < text.Length)
        {
            if (text[i] == '\\' && TryEncodeEscape(text, i, escapeBuf, out int consumed, out int writtenEscape))
            {
                ms.Write(escapeBuf[..writtenEscape]);
                i += consumed;
                continue;
            }
            if (text[i] == '<' && TryEncodeAlignTag(text, i, escapeBuf, out int alignConsumed, out int alignWritten))
            {
                ms.Write(escapeBuf[..alignWritten]);
                i += alignConsumed;
                continue;
            }
            int charLen = char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]) ? 2 : 1;
            int writtenUtf8 = Encoding.UTF8.GetBytes(text.AsSpan(i, charLen), utf8Buf);
            ms.Write(utf8Buf[..writtenUtf8]);
            i += charLen;
        }
        ms.WriteByte(0);
        return ms.ToArray();
    }

    private static bool TryEncodeEscape(string text, int index, Span<byte> dst, out int consumed, out int written)
    {
        consumed = 0;
        written = 0;
        if (index + 1 >= text.Length) return false;
        char kind = text[index + 1];
        if (kind == 'E')
        {
            consumed = 2;
            dst[0] = 1;
            dst[1] = 2;
            dst[2] = 5;
            written = 3;
            return true;
        }
        if (text.AsSpan(index).StartsWith("\\space[0]".AsSpan(), StringComparison.Ordinal))
        {
            consumed = 9;
            dst[0] = 1;
            dst[1] = 4;
            dst[2] = 0x12;
            dst[3] = 0x1D;
            dst[4] = 0x36;
            written = 5;
            return true;
        }
        if ((kind == 'f' || kind == 'c') && index + 2 < text.Length && text[index + 2] == '[')
        {
            int end = index + 3;
            int value = 0;
            while (end < text.Length && text[end] is >= '0' and <= '9')
            {
                value = value * 10 + (text[end] - '0');
                if (value > 1000) return false;
                end++;
            }
            if (end == index + 3 || end >= text.Length || text[end] != ']')
                return false;
            int code = value + 14;
            if (code is < 1 or > 255)
                return false;
            consumed = (end + 1) - index;
            if (kind == 'f')
            {
                dst[0] = 1;
                dst[1] = 5;
                dst[2] = 3;
                dst[3] = 0x0E;
                dst[4] = (byte)code;
                dst[5] = 1;
                written = 6;
            }
            else
            {
                dst[0] = 1;
                dst[1] = 6;
                dst[2] = 2;
                dst[3] = 0x0E;
                dst[4] = 0x0E;
                dst[5] = (byte)code;
                dst[6] = 1;
                written = 7;
            }
            return true;
        }
        return false;
    }

    private static bool TryEncodeAlignTag(string text, int index, Span<byte> dst, out int consumed, out int written)
    {
        consumed = 0;
        written = 0;
        if (index + 2 >= text.Length || text[index + 2] != '>') return false;
        byte code = text[index + 1] switch
        {
            'L' => 0x13,
            'C' => 0x14,
            'R' => 0x15,
            _ => 0,
        };
        if (code == 0) return false;
        consumed = 3;
        dst[0] = 1;
        dst[1] = 2;
        dst[2] = code;
        written = 3;
        return true;
    }

    private static byte[] BuildPlaintext(SaveState state, GameDatabase? db, string title,
        ushort targetFileVersion, bool includePictures, bool includeVarDb, bool ensureSampleMapAIntroDone)
    {
        using var ms = new MemoryStream(64 * 1024);
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

        // 20-byte header: LCG seeds at [0/3/9], UTF-8 flag 0x55 at [6], checksum patched at [2].
        var header = new byte[HeaderLen];
        header[0] = 0x3A;
        header[3] = 0x71;
        header[6] = Utf8Flag;
        header[9] = 0xC5;
        bw.Write(header);

        bw.Write(StartByte);
        WriteMemDataString(bw, title, 2, alwaysNul: true);
        bw.Write(targetFileVersion);

        WritePart1(bw, state);
        WritePart2(bw, state, targetFileVersion, isSlotSave: includePictures);
        WritePart3(bw, state, db, includePictures, ensureSampleMapAIntroDone);
        WritePart4(bw);
        WritePart5(bw, includePictures ? state.Pictures : null);
        WriteVarDb(bw, includeVarDb ? state.DbOverlays : null, includeVarDb ? db : null, includeVarDb);

        // SavePart7 gate byte (0 = empty) + trailing EndByte.
        bw.Write((byte)0);
        bw.Write(EndByte);
        bw.Flush();

        byte[] plain = ms.ToArray();
        byte checksum = 0;
        for (int i = HeaderLen; i < plain.Length; i++)
        {
            checksum = unchecked((byte)(checksum + plain[i]));
        }
        plain[2] = checksum;
        return plain;
    }

    private static void WritePart1(BinaryWriter bw, SaveState state)
    {
        bw.Write(1u);
        bw.Write(0u);
        bw.Write(0u);
        bw.Write(64u);
        bw.Write(36u);
        bw.Write(uint.MaxValue); // No map snapshot sentinel.
        WriteMemDataString(bw, DefaultMapChipImage, 4, alwaysNul: true);
        for (int i = 0; i < 31; i++) WriteMemDataString(bw, "", 4, alwaysNul: true); // 31 NUL auto_tiles.
        uint[] bitmapWords = state.Part1BitmapWords is { Length: > 0 } savedBitmap
            ? savedBitmap
            : DefaultSampleMapAPart1BitmapWords;
        bw.Write((uint)bitmapWords.Length);
        for (int i = 0; i < bitmapWords.Length; i++) bw.Write(bitmapWords[i]);
        bw.Write(0u); // 0 objects.
        for (int i = 0; i < Part1TailVars.Length; i++) bw.Write(Part1TailVars[i]);
        bw.Write(0u); // 0 vars3.
    }

    private static void WritePart2(BinaryWriter bw, SaveState state, ushort targetFileVersion, bool isSlotSave)
    {
        bw.Write((byte)0);
        bw.Write((byte)0);

        uint playSeconds = state.PlayFrames > 0 ? PlaySecondsFromFrames((ulong)state.PlayFrames) : 0u;
        uint[] vars3_21 = new uint[19];
        vars3_21[0] = playSeconds;
        vars3_21[1] = 0u;
        vars3_21[2] = unchecked((uint)-3);
        vars3_21[3] = unchecked((uint)-3);
        vars3_21[4] = 0x3F80_0000u; // IEEE 754 float 1.0f.
        vars3_21[5] = 0u;
        if (state.SysVars is { Count: > 0 })
        {
            int sysCopy = Math.Min(state.SysVars.Count, 13);
            for (int i = 0; i < sysCopy; i++)
            {
                vars3_21[6 + i] = unchecked((uint)state.SysVars[i]);
            }
            if (isSlotSave)
            {
                // Native saves leave uninitialized retail system defaults (Sys[1]=8, Sys[2]=2000,
                // Sys[6]=1, Sys[7]=2) as 0; backfill non-zero retail defaults so WOLF does not
                // divide by zero or reject uninitialized system slots on load.
                for (int i = 0; i < DefaultRetailSysVars.Length; i++)
                {
                    if (DefaultRetailSysVars[i] != 0 && vars3_21[6 + i] == 0u)
                    {
                        vars3_21[6 + i] = unchecked((uint)DefaultRetailSysVars[i]);
                    }
                }
            }
            if (state.SysVars.Count <= WolfIds.SysChoiceAnchorX)
            {
                vars3_21[6 + WolfIds.SysChoiceAnchorX] = 512u;
            }
            if (state.SysVars.Count <= WolfIds.SysChoiceAnchorY)
            {
                vars3_21[6 + WolfIds.SysChoiceAnchorY] = 240u;
            }
        }
        else
        {
            for (int i = 0; i < DefaultRetailSysVars.Length; i++)
            {
                vars3_21[6 + i] = unchecked((uint)DefaultRetailSysVars[i]);
            }
        }
        for (int i = 0; i < 19; i++) bw.Write(vars3_21[i]);

        bw.Write((ushort)0); bw.Write(ushort.MaxValue); bw.Write(ushort.MaxValue); // vars22_24
        bw.Write(0u); // var25
        bw.Write((ushort)0); bw.Write(ushort.MaxValue); bw.Write(ushort.MaxValue); // vars26_28
        bw.Write(20u); bw.Write(2u); bw.Write(0u); bw.Write(0u); bw.Write(uint.MaxValue);
        bw.Write(0u); bw.Write(0u); bw.Write(0u); bw.Write(255u); // vars29_37
        bw.Write((byte)0); // var38
        bw.Write((ushort)2); // var39
        bw.Write(14u); bw.Write(8u); // vars40_41
        bw.Write((ushort)160); bw.Write((ushort)68); bw.Write((ushort)75); bw.Write((ushort)200); // vars42_45
        bw.Write(120u); bw.Write(1_000_000u); bw.Write(6u); // vars46_48
        bw.Write((byte)1); // var49
        bw.Write(0u); // var51 (var50 omitted at file_version > 96)
        bw.Write(0u); bw.Write(0u); // vars52_53

        // block100
        bw.Write(uint.MaxValue); bw.Write(10u); bw.Write((byte)1);
        bw.Write(0u); // vars1 count
        bw.Write(5u); // vars2 count
        for (int i = 0; i < 5; i++) bw.Write(uint.MaxValue);
        bw.Write(1u); bw.Write(1u); bw.Write(0u); bw.Write(0u); bw.Write(0u); // vars59_63

        bw.Write(144u); bw.Write(16u); bw.Write(145u); bw.Write(32u); bw.Write(146u); bw.Write(64u); // vars64_69
        bw.Write((ushort)2); // var70
        WriteMemDataString(bw, "", 2, alwaysNul: true); // md1
        WriteMemDataString(bw, "", 2, alwaysNul: true); // md2
        bw.Write(unchecked((uint)Math.Min(Math.Max(0L, state.PlayFrames), uint.MaxValue))); // var71
        bw.Write(60u); bw.Write(60u); bw.Write(60u); // vars72_74 (master BGM/BGS/SE volume)

        // bgm (file_version >= 108): channel 0 BGM and channel 1 BGS.
        SavedAudio? bgm = FindAudioSlot(state.Audio, 0);
        SavedAudio? bgs = FindAudioSlot(state.Audio, 1);
        WriteAudioSlot(bw, bgm);
        WriteAudioSlot(bw, bgs);

        // block109
        WriteMemDataString(bw, DefaultBackgroundImage, 2, alwaysNul: true);
        WriteMemDataString(bw, "", 2, alwaysNul: true);
        bw.Write((byte)1);
        bw.Write((byte)1); // var82
        for (int i = 0; i < 3; i++) WriteMemDataString(bw, "", 2, alwaysNul: true); // mds7_9
        bw.Write(0u); bw.Write(1u); bw.Write(0u); bw.Write(12u); bw.Write(0u); // var83..87
        bw.Write(0u); bw.Write(5u); // vars88_89
        bw.Write(0u); bw.Write(0u); // var90, var91
        bw.Write(100u); bw.Write(100u); bw.Write(0u); bw.Write(0u); // vars92_95
        bw.Write((byte)1); bw.Write((byte)1); // var96, var97
        // block137
        bw.Write(1u); bw.Write(0u); bw.Write(0u); bw.Write(0u);
        for (int i = 0; i < 24; i++) bw.Write(0u);
        // block8a
        bw.Write(0u); bw.Write(14u); bw.Write(14u); bw.Write(uint.MaxValue);
        WriteMemDataString(bw, "", 4, alwaysNul: true); // md10
        bw.Write(5u); // mds2 count
        for (int i = 0; i < 5; i++) WriteMemDataString(bw, "", 4, alwaysNul: true);

        // SavePart2.h version trailer: written strictly according to targetFileVersion, never Part1 bitmap length.
        if (targetFileVersion == Dlsite141FileVersion)
        {
            if (SaveCodec.TryDecodeBase64Bounded(state.Part2TrailerBase64, SaveCodec.MaxPart2TrailerBytes, out byte[] savedTrailer)
                && savedTrailer.Length >= TrailerLen141)
            {
                bw.Write(savedTrailer, 0, TrailerLen141);
            }
            else
            {
                byte[] default141 = new byte[TrailerLen141];
                Array.Fill(default141, (byte)0x01);
                bw.Write(default141);
            }
        }
        else if (targetFileVersion >= DlsiteFileVersion)
        {
            if (SaveCodec.TryDecodeBase64Bounded(state.Part2TrailerBase64, SaveCodec.MaxPart2TrailerBytes, out byte[] savedTrailer)
                && savedTrailer.Length >= TrailerLen142)
            {
                bw.Write(savedTrailer, 0, TrailerLen142);
            }
            else if (savedTrailer.Length >= TrailerLen141)
            {
                bw.Write(savedTrailer, 0, TrailerLen141);
                bw.Write(1u); // m_var123 default
            }
            else
            {
                // Retail DLsite 0x8E default: 273 * 0x01 + 3 * 0x00 (m_var107..122 all 1, m_var123 = u32(1)).
                byte[] default142 = new byte[TrailerLen142];
                Array.Fill(default142, (byte)0x01, 0, 273);
                bw.Write(default142);
            }
        }
    }

    private static void WriteAudioSlot(BinaryWriter bw, SavedAudio? audio)
    {
        // Retail WOLF engines open SavePart2 audio paths verbatim and fail with "Sound File Rear Error"
        // on extensionless names (e.g. HBOX RPG Maker MV "BGM/yuuyake"); omit unresolved audio slots.
        if (audio == null
            || string.IsNullOrEmpty(audio.File)
            || string.IsNullOrEmpty(Path.GetExtension(audio.File)))
        {
            WriteMemDataString(bw, "", 2, alwaysNul: true);
            bw.Write(0u); bw.Write(0u); bw.Write(0u);
            return;
        }
        WriteMemDataString(bw, audio.File, 2, alwaysNul: true);
        bw.Write((uint)Math.Clamp(audio.Volume, 0, 100));
        bw.Write((uint)Math.Clamp(audio.Tempo <= 0 ? 100 : audio.Tempo, 1, 1000));
        bw.Write((uint)Math.Max(0, audio.LoopPoint));
    }

    private static void WritePart3(BinaryWriter bw, SaveState state, GameDatabase? db, bool isSlotSave,
        bool ensureSampleMapAIntroDone)
    {
        bool isHboxSlot = isSlotSave
            && string.Equals(state.SourceFormat, SaveFormatIds.HboxRmmv, StringComparison.Ordinal);
        bw.Write(0u);
        WriteMapEventSelfVars(bw, state, db, ensureSampleMapAIntroDone: isHboxSlot || ensureSampleMapAIntroDone);

        // All 10 retail variable banks (row 0 = 800 normal vars, rows 1..9 = fixed retail auxiliary banks).
        bw.Write((uint)(1 + RetailExtraVarBanks.Length));
        bw.Write((uint)NormalVarCount);
        var vars = state.Vars;
        bool forceHomeFlag = isHboxSlot
            && (vars == null || vars.Count <= 69 || (vars[64] == 0 && vars[65] == 0 && vars[69] == 0));
        for (int i = 0; i < NormalVarCount; i++)
        {
            int val = vars != null && i < vars.Count ? vars[i] : 0;
            // Retail WOLF parallel common event CE43 redraws title-screen menu buttons whenever var[0] == 0;
            // HBOX leaves slot 0 unmapped, so mark gameplay active (var[0] = 1) when exporting HBOX slots to WOLF.
            if (isHboxSlot && i == 0 && val == 0) val = 1;
            if (forceHomeFlag && i == 69) val = 1;
            bw.Write(val);
        }
        for (int bankIdx = 0; bankIdx < RetailExtraVarBanks.Length; bankIdx++)
        {
            int[] bank = RetailExtraVarBanks[bankIdx];
            bw.Write((uint)bank.Length);
            for (int j = 0; j < bank.Length; j++) bw.Write(bank[j]);
        }

        int existingStrCount = state.StrVars?.Count ?? 0;
        int strCount = Math.Max(RetailStrVarCount, existingStrCount);
        bw.Write((uint)strCount); // mds1Count
        for (int i = 0; i < strCount; i++)
        {
            string s = i < existingStrCount ? (state.StrVars![i] ?? "") : "";
            if (isHboxSlot && s.Length == 0)
            {
                s = i switch
                {
                    8 or 9 or 15 => "save/system.sav",
                    10 or 23 => "save/system2.sav",
                    _ => ""
                };
            }
            WriteMemDataString(bw, s, 4, alwaysNul: true);
        }

        // Index CommonSelf banks by event id.
        var byEvent = new Dictionary<int, EventSelfVars>();
        if (state.CommonSelf != null)
        {
            foreach (var bank in state.CommonSelf)
            {
                if (bank != null && bank.Id >= 0) byEvent[bank.Id] = bank;
            }
        }

        // var5: 550 groups x 100 CSelf numeric slots (indices 600..699).
        bw.Write((uint)EventGroups);
        for (int ev = 0; ev < EventGroups; ev++)
        {
            bw.Write((byte)SelfNumCount);
            EventSelfVars? bank = byEvent.GetValueOrDefault(ev);
            int[]? dense = bank != null && (bank.NumMap == null || bank.NumMap.Count == 0) ? bank.Nums : null;
            for (int k = 0; k < SelfNumCount; k++)
            {
                int slot = 600 + k;
                int val = 0;
                if (bank != null)
                {
                    if (bank.NumMap != null && bank.NumMap.TryGetValue(slot, out int mapped)) val = mapped;
                    else if (dense != null && slot < dense.Length) val = dense[slot];
                }
                bw.Write(val);
            }
        }

        // var6: 550 groups x 5 CSelf string slots (indices 605..609). Must never be 0.
        bw.Write((uint)EventGroups);
        for (int ev = 0; ev < EventGroups; ev++)
        {
            bw.Write((byte)SelfStrCount);
            EventSelfVars? bank = byEvent.GetValueOrDefault(ev);
            string[]? dense = bank != null && (bank.StrMap == null || bank.StrMap.Count == 0) ? bank.Strings : null;
            for (int k = 0; k < SelfStrCount; k++)
            {
                int slot = 605 + k;
                string str = "";
                if (bank != null)
                {
                    if (bank.StrMap != null && bank.StrMap.TryGetValue(slot, out string? mapped)) str = mapped ?? "";
                    else if (dense != null && slot < dense.Length) str = dense[slot] ?? "";
                }
                WriteMemDataString(bw, str, 4, alwaysNul: true);
            }
        }
    }

    private static void WritePart4(BinaryWriter bw)
    {
        WriteRetailActorObject(bw, unchecked((uint)-2), 62u, 18u, isPlayer: true);
        bw.Write(5u); // 5 follower objects matching retail SampleMapA layout.
        for (int i = 0; i < 5; i++)
        {
            WriteRetailActorObject(bw, unchecked((uint)(-3 - i)), 62u, (uint)(20 + Math.Min(i, 3) * 2), isPlayer: false);
        }
        bw.Write((byte)0); bw.Write((byte)0); // var2, var3
        bw.Write(100u); // vars2 count (movement history buffer)
        for (int i = 0; i < 100; i++) bw.Write(0u);
        bw.Write(0u); // vars3 count
    }

    private static void WriteMapEventSelfVars(BinaryWriter bw, SaveState state, GameDatabase? db, bool ensureSampleMapAIntroDone)
    {
        var byEvent = new Dictionary<int, (int[] Values, int Per)>();
        int maxEventId = -1;
        if (state.SelfVars != null)
        {
            foreach (EventSelfVars bank in state.SelfVars)
            {
                if (bank == null || bank.Id is < 0 or > MaxMapEventId) continue;
                int[]? values = null;
                int maxSlot = -1;

                if (bank.NumMap != null && bank.NumMap.Count > 0)
                {
                    foreach (KeyValuePair<int, int> pair in bank.NumMap)
                    {
                        int k = pair.Key - MapSelfBase;
                        if (k is < 0 or >= MapSelfMaxSlots || pair.Value == 0) continue;
                        values ??= new int[MapSelfMaxSlots];
                        values[k] = pair.Value;
                        if (k > maxSlot) maxSlot = k;
                    }
                }
                else if (bank.Nums != null && bank.Nums.Length > MapSelfBase)
                {
                    int limit = Math.Min(bank.Nums.Length - MapSelfBase, MapSelfMaxSlots);
                    for (int k = 0; k < limit; k++)
                    {
                        int val = bank.Nums[MapSelfBase + k];
                        if (val == 0) continue;
                        values ??= new int[MapSelfMaxSlots];
                        values[k] = val;
                        if (k > maxSlot) maxSlot = k;
                    }
                }

                if (values == null || maxSlot < 0) continue;
                int per = Math.Max(MapSelfMinSlots, maxSlot + 1);
                byEvent[bank.Id] = (values, per);
                if (bank.Id > maxEventId) maxEventId = bank.Id;
            }
        }

        if (ensureSampleMapAIntroDone)
        {
            if (byEvent.TryGetValue(0, out var ev0))
            {
                if (ev0.Values[0] == 0) ev0.Values[0] = 1;
            }
            else
            {
                var ev0Vals = new int[MapSelfMaxSlots];
                ev0Vals[0] = 1;
                byEvent[0] = (ev0Vals, MapSelfMinSlots);
                if (maxEventId < 0) maxEventId = 0;
            }
        }

        if (byEvent.Count == 0 || maxEventId < 0)
        {
            bw.Write(0u);
            return;
        }

        int mapGroup = ResolveRetailMapGroup(state, db);
        int groupCount = mapGroup + 1;
        bw.Write((uint)groupCount);
        for (int g = 0; g < groupCount; g++)
        {
            if (g != mapGroup)
            {
                bw.Write(0u);
                continue;
            }
            int eventCount = maxEventId + 1;
            bw.Write((uint)eventCount);
            for (int evId = 0; evId < eventCount; evId++)
            {
                if (byEvent.TryGetValue(evId, out var entry))
                {
                    bw.Write((byte)entry.Per);
                    for (int k = 0; k < entry.Per; k++) bw.Write(entry.Values[k]);
                }
                else
                {
                    bw.Write((byte)MapSelfMinSlots);
                    for (int k = 0; k < MapSelfMinSlots; k++) bw.Write(0);
                }
            }
        }
    }

    private static int ResolveRetailMapGroup(SaveState state, GameDatabase? db)
    {
        if (db != null && !string.IsNullOrEmpty(state.MapFile))
        {
            string targetLeaf = Path.GetFileName(state.MapFile.Replace('\\', '/'));
            int mapRows = db.RowCount(DbContainer.Sys, 0);
            for (int row = 0; row < mapRows; row++)
            {
                string rowPath = db.ReadText(DbContainer.Sys, 0, row, 0);
                if (string.IsNullOrEmpty(rowPath)) continue;
                string rowLeaf = Path.GetFileName(rowPath.Replace('\\', '/'));
                if (string.Equals(rowLeaf, targetLeaf, StringComparison.OrdinalIgnoreCase))
                    return row;
            }
        }
        if (state.MapId == 1005
            || string.Equals(Path.GetFileName((state.MapFile ?? "").Replace('\\', '/')),
                "SampleMapA.mps", StringComparison.OrdinalIgnoreCase))
        {
            return 1;
        }
        return state.MapId is >= 0 and <= 255 ? state.MapId : 1;
    }

    private static void WriteRetailActorObject(BinaryWriter bw, uint actorId, uint x, uint y, bool isPlayer)
    {
        bw.Write(actorId); bw.Write(x); bw.Write(y); bw.Write(0u); // var1..4
        bw.Write((byte)0); // var5
        bw.Write(uint.MaxValue); // var6
        WriteMemDataString(bw, "", 2, alwaysNul: true); // md1
        bw.Write((ushort)0); bw.Write((ushort)0); bw.Write((ushort)2); bw.Write((ushort)1); // var7..10
        bw.Write((byte)0); bw.Write(isPlayer ? (byte)0 : (byte)1); // var11, var12
        for (int s = 0; s < 2; s++) // sp1, sp2
        {
            for (int i = 0; i < 6; i++) bw.Write((byte)0);
            bw.Write(0u);
        }
        bw.Write((ushort)0); bw.Write((ushort)6); bw.Write((ushort)6);
        bw.Write((ushort)2); bw.Write((ushort)0); bw.Write((ushort)0); // var13..18
        for (int i = 0; i < 3; i++) bw.Write((byte)0); // var19..21
        bw.Write(0u); // vars1 count
        bw.Write((byte)1); bw.Write(isPlayer ? (byte)1 : (byte)0); // var23, var24
        for (int i = 0; i < 4; i++) bw.Write(0u); // var25..28
        bw.Write(1u); // var29
        for (int i = 0; i < 3; i++) bw.Write(0u); // var30..32
        bw.Write((ushort)0); // mds1 count
        bw.Write(0u); // var34
        bw.Write((byte)0); // var35
        bw.Write(0u); bw.Write(0u); // var36, var37
        bw.Write(0u); // var38
        bw.Write(131073u); // var39
    }

    private static void WritePart5(BinaryWriter bw, List<SavedPicture>? pictures)
    {
        var filtered = new List<SavedPicture>();
        if (pictures != null)
        {
            foreach (var pic in pictures)
            {
                if (pic == null || SaveMigrator.IsTransientUiPicture(pic.Number)) continue;
                filtered.Add(pic);
                if (filtered.Count >= 0x7FFF) break;
            }
        }

        bw.Write((ushort)filtered.Count);
        foreach (var pic in filtered)
        {
            bw.Write(unchecked((uint)pic.Number));
            bw.Write((byte)0);
            bw.Write((byte)0);
            bw.Write((ushort)Math.Clamp(pic.Anchor, 0, ushort.MaxValue));
            byte isText = pic.Kind == 2 ? (byte)1 : (byte)0;
            int windowShape = 0;
            int windowParam = -1;
            bool hasWindowFrame = false;
            bool hasSyntheticTag = isText == 0
                && TryParseSyntheticWindowTag(pic.File, out windowShape, out windowParam, out hasWindowFrame);
            // Live VM opcode 150 emits kind == 3 for free-window / procedural <SQUARE>/<GRADX>
            // shapes whereas LegacySaveImporter emits kind == 4; both must serialize as isWin == 1.
            byte isWin = (pic.Kind == 3 || pic.Kind == 4 || hasSyntheticTag) ? (byte)1 : (byte)0;
            bw.Write(isText);
            bw.Write(isWin);

            byte[] md1 = isText == 1
                ? EncodePictureText(pic.Text ?? "")
                : AppendNul(Encoding.UTF8.GetBytes(pic.File ?? ""));
            WriteMemDataBytes(bw, md1, 2);

            int Arg(int idx, int fallback) => pic.Args != null && idx < pic.Args.Count ? pic.Args[idx] : fallback;
            int scale = Arg(7, 100);
            int vscale = (pic.Flags != null && pic.Flags.TryGetValue("scale_mode", out int sm) && sm == 3
                && pic.Args != null && pic.Args.Count > 16 && pic.Args[16] != 0)
                ? pic.Args[16]
                : scale;
            // Opcode 150 uses blend == 15 (0x0F) as the "keep previous / normal" sentinel;
            // retail WOLF SavePart5 vars7_18[6] indexes DXLib blend modes (0..3) directly.
            int rawBlend = pic.Flags != null && pic.Flags.TryGetValue("blend", out int b) ? b : 0;
            int blend = rawBlend is >= 0 and <= 3 ? rawBlend : 0;

            // Reverse mapping of LegacySaveImporter: vars7_18 = (x,y,w,h,pattern,opacity,blend,-1,fade,scale,vscale,0).
            // Clamp split cols/rows/window dims and 1-based pattern >= 1 so retail WOLF never divides by zero.
            bw.Write(Arg(5, 0));
            bw.Write(Arg(6, 0));
            bw.Write(Math.Max(1, Arg(1, 1)));
            bw.Write(Math.Max(1, Arg(2, 1)));
            bw.Write(Math.Max(1, Arg(3, 1)));
            bw.Write(Arg(4, 255));
            bw.Write(blend);
            bw.Write(unchecked((int)uint.MaxValue));
            bw.Write(0);
            bw.Write(scale);
            bw.Write(vscale);
            bw.Write(0);

            bool hasTone = (Arg(10, 0) & 0x0200_0000) != 0 && pic.Args != null && pic.Args.Count > 15;
            int toneDeltaR = hasTone ? Math.Clamp((int)Math.Round((Math.Clamp(Arg(13, 100), 0, 200) - 100) * 255.0 / 100.0, MidpointRounding.AwayFromZero), -255, 255) : 0;
            int toneDeltaG = hasTone ? Math.Clamp((int)Math.Round((Math.Clamp(Arg(14, 100), 0, 200) - 100) * 255.0 / 100.0, MidpointRounding.AwayFromZero), -255, 255) : 0;
            int toneDeltaB = hasTone ? Math.Clamp((int)Math.Round((Math.Clamp(Arg(15, 100), 0, 200) - 100) * 255.0 / 100.0, MidpointRounding.AwayFromZero), -255, 255) : 0;
            bw.Write(toneDeltaR);
            bw.Write(toneDeltaG);
            bw.Write(toneDeltaB);
            bw.Write(toneDeltaR);
            bw.Write(toneDeltaG);
            bw.Write(toneDeltaB);
            // vars19_36: neutral RGB multipliers (100,100,100 = 0x00646464) and scale factors (100,100).
            bw.Write(NeutralPictureRgb);
            bw.Write(NeutralPictureRgb);
            for (int k = 2; k < 16; k++) bw.Write(0u);
            bw.Write(100u);
            bw.Write(100u);
            bw.Write((byte)0); bw.Write((byte)0); bw.Write((byte)0); // var37..39
            for (int k = 0; k < 4; k++) bw.Write(0u);  // vals2
            for (int k = 0; k < 4; k++) bw.Write(0u);  // vals3
            for (int k = 0; k < 4; k++) bw.Write(0u);  // vars40_43
            for (int k = 0; k < 5; k++) bw.Write(0u);  // vars44_48
            for (int k = 0; k < 6; k++) bw.Write(0u);  // vars49_54
            bool isSyntheticWindow = isWin == 1 && hasSyntheticTag;
            bw.Write(uint.MaxValue); bw.Write(uint.MaxValue); bw.Write(0u);
            bw.Write(uint.MaxValue); bw.Write(uint.MaxValue); bw.Write(uint.MaxValue); // vars55_60
            // Synthetic <SQUARE>/<CIRCLE>/<GRADX>/<GRADY> windows require non-negative vars61_63[0]
            // and vars85_89[0..1] == -1 so retail WOLF renders the procedural shape instead of
            // dereferencing an image-backed window-skin texture.
            bw.Write(isSyntheticWindow ? unchecked((uint)windowShape) : uint.MaxValue);
            bw.Write(isSyntheticWindow ? unchecked((uint)windowParam) : uint.MaxValue);
            bw.Write(isSyntheticWindow && hasWindowFrame ? 0u : 1u); // vars61_63
            for (int k = 0; k < 6; k++) bw.Write(0u);
            for (int k = 6; k < 10; k++) bw.Write(100u);
            for (int k = 10; k < 21; k++) bw.Write(0u); // vars64_84
            if (isSyntheticWindow)
            {
                bw.Write(uint.MaxValue); bw.Write(uint.MaxValue); bw.Write(0u); bw.Write(0u); bw.Write(uint.MaxValue);
            }
            else if (isText == 1)
            {
                bw.Write(uint.MaxValue); bw.Write(uint.MaxValue); bw.Write(0u); bw.Write(0u); bw.Write(32u);
            }
            else
            {
                bw.Write(0u); bw.Write(1u); bw.Write(0u); bw.Write(100u); bw.Write(100u);
            } // vars85_89
            bw.Write(0u);                              // var90 (sub_tables count)
            bw.Write(0u); bw.Write(uint.MaxValue);
            for (int k = 2; k < 7; k++) bw.Write(0u);  // vars91_97
        }
    }

    private static bool TryParseSyntheticWindowTag(string? file, out int shapeKind, out int shapeParam, out bool hasFrame)
    {
        shapeKind = 0;
        shapeParam = -1;
        hasFrame = false;
        if (string.IsNullOrEmpty(file)) return false;
        ReadOnlySpan<char> span = file.AsSpan().Trim();
        if (span.Length == 0 || span[0] != '<') return false;

        hasFrame = span.IndexOf("<FRAME>".AsSpan(), StringComparison.OrdinalIgnoreCase) >= 0;
        if (span.StartsWith("<GRADX-".AsSpan(), StringComparison.OrdinalIgnoreCase)
            && TryParseGradientColors(span.Slice(7), out int gradXParam))
        {
            shapeKind = 4;
            shapeParam = gradXParam;
            return true;
        }
        if (span.StartsWith("<GRADY-".AsSpan(), StringComparison.OrdinalIgnoreCase)
            && TryParseGradientColors(span.Slice(7), out int gradYParam))
        {
            shapeKind = 5;
            shapeParam = gradYParam;
            return true;
        }
        if (span.StartsWith("<CIRCLE>".AsSpan(), StringComparison.OrdinalIgnoreCase))
        {
            shapeKind = 1;
            shapeParam = -1;
            return true;
        }
        shapeKind = 0;
        shapeParam = -1;
        return true;
    }

    private static bool TryParseGradientColors(ReadOnlySpan<char> rest, out int packed)
    {
        packed = -1;
        // Format: "AAA-BBB>" where AAA and BBB are 3-digit decimal RGB triples (000..999).
        if (rest.Length < 8 || rest[3] != '-' || rest[7] != '>') return false;
        int a = 0;
        int b = 0;
        for (int i = 0; i < 3; i++)
        {
            char ca = rest[i];
            char cb = rest[4 + i];
            if (ca is < '0' or > '9' || cb is < '0' or > '9') return false;
            a = a * 10 + (ca - '0');
            b = b * 10 + (cb - '0');
        }
        packed = a * 1000 + b;
        return true;
    }

    private static void WriteVarDb(BinaryWriter bw, SavedDbOverlays? overlays, GameDatabase? db, bool includeVarDb)
    {
        bw.Write((byte)0x6F);
        int baseTypeCount = includeVarDb && db != null ? db.CDataTableCount : 0;
        if (!includeVarDb || (overlays == null && baseTypeCount <= 0))
        {
            bw.Write(0u);
            return;
        }

        var numsByType = new Dictionary<int, Dictionary<(int Row, int Col), int>>();
        var textsByType = new Dictionary<int, Dictionary<(int Row, int Col), string>>();
        var rowCountsByType = new Dictionary<int, int>();
        int maxType = baseTypeCount - 1;

        if (overlays?.Nums != null)
        {
            foreach (var cell in overlays.Nums)
            {
                if (cell == null
                    || cell.Container != (int)DbContainer.CData
                    || cell.Type is < 0 or > 4096
                    || cell.Row is < 0 or > 100_000
                    || cell.Column < 0)
                {
                    continue;
                }
                if (cell.Column >= 2000)
                {
                    throw new InvalidDataException($"VarDb numeric column index {cell.Column} exceeds WOLF limit (< 2000).");
                }
                if (!numsByType.TryGetValue(cell.Type, out var map))
                {
                    map = new Dictionary<(int, int), int>();
                    numsByType[cell.Type] = map;
                }
                map[(cell.Row, cell.Column)] = cell.Value;
                if (cell.Type > maxType) maxType = cell.Type;
            }
        }
        if (overlays?.Texts != null)
        {
            foreach (var cell in overlays.Texts)
            {
                if (cell == null
                    || cell.Container != (int)DbContainer.CData
                    || cell.Type is < 0 or > 4096
                    || cell.Row is < 0 or > 100_000
                    || cell.Column < 0)
                {
                    continue;
                }
                if (cell.Column >= 2000)
                {
                    throw new InvalidDataException($"VarDb text column index {cell.Column} exceeds WOLF limit (< 2000).");
                }
                if (!textsByType.TryGetValue(cell.Type, out var map))
                {
                    map = new Dictionary<(int, int), string>();
                    textsByType[cell.Type] = map;
                }
                map[(cell.Row, cell.Column)] = cell.Value ?? "";
                if (cell.Type > maxType) maxType = cell.Type;
            }
        }
        if (overlays?.RowCounts != null)
        {
            foreach (var rc in overlays.RowCounts)
            {
                if (rc == null
                    || rc.Container != (int)DbContainer.CData
                    || rc.Type is < 0 or > 4096
                    || rc.Count is < 0 or > 100_000)
                {
                    continue;
                }
                rowCountsByType[rc.Type] = rc.Count;
                if (rc.Type > maxType) maxType = rc.Type;
            }
        }

        if (maxType < 0)
        {
            bw.Write(0u);
            return;
        }

        const long MaxVarDbCells = SaveCodec.MaxSaveBytes / sizeof(int);
        int typeCount = maxType + 1;
        long totalCells = 0;
        long estimatedBytes = checked((long)typeCount * 16L);
        if (estimatedBytes > SaveCodec.MaxSaveBytes)
        {
            throw new InvalidDataException($"VarDb header exceeds safe save size limit ({estimatedBytes} bytes).");
        }
        bw.Write((uint)typeCount);

        for (int t = 0; t < typeCount; t++)
        {
            numsByType.TryGetValue(t, out var tNums);
            textsByType.TryGetValue(t, out var tTexts);
            bool hasRowCount = rowCountsByType.TryGetValue(t, out int explicitRows);
            int dataIdMethod = 0;
            uint[] baseCfg = Array.Empty<uint>();
            int baseRows = 0;
            bool hasBaseSchema = db != null && db.TryGetCDataExportSchema(t, out dataIdMethod, out baseCfg, out baseRows);
            bool touched = (tNums is { Count: > 0 }) || (tTexts is { Count: > 0 }) || hasRowCount;
            if (!hasBaseSchema && !touched)
            {
                bw.Write(-2);
                bw.Write(0);
                bw.Write(0u);
                bw.Write(0u);
                continue;
            }

            int maxCol = baseCfg.Length - 1;
            int maxRow = (hasRowCount ? explicitRows : baseRows) - 1;
            var textCols = new HashSet<int>();
            if (tNums != null)
            {
                foreach (var key in tNums.Keys)
                {
                    if (key.Col > maxCol) maxCol = key.Col;
                    if (key.Row > maxRow) maxRow = key.Row;
                }
            }
            if (tTexts != null)
            {
                foreach (var key in tTexts.Keys)
                {
                    if (key.Col > maxCol) maxCol = key.Col;
                    if (key.Row > maxRow) maxRow = key.Row;
                    textCols.Add(key.Col);
                }
            }

            int fieldCount = Math.Max(0, maxCol + 1);
            int rowCount = Math.Max(0, maxRow + 1);
            uint[] cfg = new uint[fieldCount];
            int nextNumIdx = 0;
            int nextStrIdx = 0;
            int strFieldCount = 0;
            for (int k = 0; k < fieldCount; k++)
            {
                if (k < baseCfg.Length)
                {
                    uint raw = baseCfg[k];
                    cfg[k] = raw;
                    if (raw >= 2000u)
                    {
                        strFieldCount++;
                        int si = (int)(raw - 2000u);
                        if (si >= nextStrIdx) nextStrIdx = si + 1;
                    }
                    else if (raw >= 1000u)
                    {
                        int ni = (int)(raw - 1000u);
                        if (ni >= nextNumIdx) nextNumIdx = ni + 1;
                    }
                    else
                    {
                        nextNumIdx++;
                    }
                    continue;
                }
                bool isStr = textCols.Contains(k);
                if (isStr)
                {
                    cfg[k] = (uint)(2000 + nextStrIdx++);
                    strFieldCount++;
                }
                else
                {
                    if (k >= 2000)
                    {
                        throw new InvalidDataException($"VarDb numeric column index {k} exceeds WOLF limit (< 2000).");
                    }
                    int ni = nextNumIdx++;
                    // WOLF numeric field IDs use INT_START (1000) + index while staying strictly < STRING_START (2000).
                    cfg[k] = ni < 1000 ? (uint)(1000 + ni) : (uint)ni;
                }
            }

            long tableCells;
            try
            {
                tableCells = checked((long)rowCount * fieldCount);
                totalCells = checked(totalCells + tableCells);
                long textPayloadBytes = 0;
                if (tTexts != null)
                {
                    foreach (string? val in tTexts.Values)
                    {
                        if (string.IsNullOrEmpty(val)) continue;
                        if (val.Length > SaveCodec.MaxSaveBytes)
                        {
                            throw new InvalidDataException(
                                $"VarDb table {t} text cell exceeds safe export limit ({val.Length} chars).");
                        }
                        textPayloadBytes = checked(textPayloadBytes + Encoding.UTF8.GetByteCount(val));
                    }
                }
                long tableBytes = checked(
                    16L + (long)fieldCount * sizeof(uint) + tableCells * sizeof(int)
                    + (long)rowCount * strFieldCount + textPayloadBytes);
                estimatedBytes = checked(estimatedBytes + tableBytes);
            }
            catch (OverflowException ex)
            {
                throw new InvalidDataException($"VarDb table {t} dimensions overflow safe export bounds ({rowCount}x{fieldCount}).", ex);
            }
            if (tableCells > MaxVarDbCells || totalCells > MaxVarDbCells || estimatedBytes > SaveCodec.MaxSaveBytes)
            {
                throw new InvalidDataException(
                    $"VarDb table {t} exceeds safe export limit ({rowCount}x{fieldCount}={tableCells} cells, total={totalCells}, estimatedBytes={estimatedBytes}).");
            }

            bw.Write(-2);
            bw.Write(dataIdMethod);
            bw.Write((uint)fieldCount);
            for (int k = 0; k < fieldCount; k++) bw.Write(cfg[k]);
            bw.Write((uint)rowCount);

            for (int row = 0; row < rowCount; row++)
            {
                // First pass: all numeric fields (< 2000).
                for (int k = 0; k < fieldCount; k++)
                {
                    if (cfg[k] >= 2000) continue;
                    int val;
                    if (tNums != null && tNums.TryGetValue((row, k), out int overNum))
                    {
                        val = overNum;
                    }
                    else if (db != null)
                    {
                        val = db.ReadBaseCDataNum(t, row, k);
                    }
                    else
                    {
                        val = 0;
                    }
                    bw.Write(val);
                }
                // Second pass: all textual fields (>= 2000).
                for (int k = 0; k < fieldCount; k++)
                {
                    if (cfg[k] < 2000) continue;
                    string str;
                    if (tTexts != null && tTexts.TryGetValue((row, k), out string? overStr))
                    {
                        str = overStr ?? "";
                    }
                    else if (db != null)
                    {
                        str = db.ReadBaseCDataText(t, row, k);
                    }
                    else
                    {
                        str = "";
                    }
                    WriteMemDataString(bw, str, 4, alwaysNul: true);
                }
            }
        }
    }

    private static byte[] AppendNul(byte[] utf8)
    {
        byte[] result = new byte[utf8.Length + 1];
        Buffer.BlockCopy(utf8, 0, result, 0, utf8.Length);
        return result;
    }

    private static void WriteMemDataString(BinaryWriter bw, string value, int sizeWidth, bool alwaysNul)
    {
        byte[] utf8 = string.IsNullOrEmpty(value) ? Array.Empty<byte>() : Encoding.UTF8.GetBytes(value);
        byte[] payload = alwaysNul ? AppendNul(utf8) : utf8;
        WriteMemDataBytes(bw, payload, sizeWidth);
    }

    private static void WriteMemDataBytes(BinaryWriter bw, byte[] payload, int sizeWidth)
    {
        switch (sizeWidth)
        {
            case 2:
                if (payload.Length > ushort.MaxValue)
                    throw new InvalidDataException($"MemData<u16> payload too large: {payload.Length}");
                bw.Write((ushort)payload.Length);
                break;
            case 4:
                bw.Write((uint)payload.Length);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(sizeWidth));
        }
        if (payload.Length > 0) bw.Write(payload);
    }

    private static SavedAudio? FindAudioSlot(List<SavedAudio>? audio, int channel)
    {
        if (audio == null) return null;
        foreach (SavedAudio entry in audio)
        {
            if (entry != null && entry.Channel == channel && !string.IsNullOrEmpty(entry.File))
            {
                return entry;
            }
        }
        return null;
    }
}
