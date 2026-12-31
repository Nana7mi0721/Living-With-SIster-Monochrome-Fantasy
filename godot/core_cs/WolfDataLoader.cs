using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace Lwsmf.Core;

public sealed class WolfGameDatInfo
{
    public byte VersionHeader { get; init; }
    public byte[] U8Settings { get; init; } = Array.Empty<byte>();
    public string[] Strings { get; init; } = Array.Empty<string>();
    public string Title => Strings.Length > 0 ? Strings[0] : "";
    public string MainFont => Strings.Length > 3 ? Strings[3] : "";
    public byte LanguageCode => U8Settings.Length > 17 ? U8Settings[17] : (byte)0;
}

public sealed class WolfParsedMap
{
    public int Id { get; init; }
    public string File { get; init; } = "";
    public MapDefinition Definition { get; init; } = null!;
    public List<Program> Events { get; init; } = new();
    public MapTileEntry TileEntry { get; init; } = null!;
}

public sealed class ModProgramOverlay
{
    public string ProfileHash { get; init; } = "";
    public Dictionary<int, Program>? CommonEvents { get; init; }
    public List<WolfParsedMap> Maps { get; } = new();
}

public sealed class ModTileOverlay
{
    public string ProfileHash { get; init; } = "";
    public List<MapTileset>? Tilesets { get; init; }
    public List<MapTileEntry> Maps { get; } = new();
}

public sealed class ModRuntimeData
{
    public string ProfileHash { get; init; } = "";
    public string MainFontName { get; init; } = "";
    public Dictionary<int, Program>? CommonEvents { get; init; }
    internal GameDatabase.ContainerDto? DataBase { get; init; }
    internal GameDatabase.ContainerDto? CDataBase { get; init; }
    internal GameDatabase.ContainerDto? SysDatabase { get; init; }
    public byte[]? DataBaseProjectBytes { get; init; }
    public byte[]? CDataBaseProjectBytes { get; init; }
    public byte[]? SysDatabaseProjectBytes { get; init; }
    public List<MapTileset>? Tilesets { get; init; }
    public List<WolfParsedMap> Maps { get; } = new();

    public bool HasProgramOverrides => CommonEvents != null || Maps.Count > 0;
    public bool HasDatabaseOverrides => DataBase != null || CDataBase != null || SysDatabase != null
        || DataBaseProjectBytes != null || CDataBaseProjectBytes != null || SysDatabaseProjectBytes != null;
    public bool HasTileOverrides => Tilesets != null || Maps.Count > 0;

    public ModProgramOverlay? ToProgramOverlay()
    {
        if (!HasProgramOverrides)
            return null;
        var overlay = new ModProgramOverlay
        {
            ProfileHash = ProfileHash,
            CommonEvents = CommonEvents,
        };
        overlay.Maps.AddRange(Maps);
        return overlay;
    }

    public ModTileOverlay? ToTileOverlay()
    {
        if (!HasTileOverrides)
            return null;
        var overlay = new ModTileOverlay
        {
            ProfileHash = ProfileHash,
            Tilesets = Tilesets,
        };
        foreach (WolfParsedMap m in Maps)
            overlay.Maps.Add(m.TileEntry);
        return overlay;
    }
}

/// <summary>
/// Pure managed, reflection-free binary loader for WOLF RPG v3 .dat and .mps files
/// (CommonEvent.dat, DataBase.dat, CDataBase.dat, SysDatabase.dat, TileSetData.dat,
/// Game.dat, and MapData/*.mps). Directly constructs runtime Program, GameDatabase,
/// and MapTileData structures with optional extracted-payload caching by script hash.
/// </summary>
public static class WolfDataLoader
{
    public const int MaxTotalSlotsPerFile = 2_000_000;
    public const int MaxTotalRouteCommandsPerFile = 500_000;
    public const int MaxCommonEvents = 65_536;
    // Keep aligned with ProgramBinaryCodec.MaxNesting for all slot parsers.
    private const int MaxProgramNesting = 256;
    private const int MinCommonEventRecordBytes = 475;

    private static readonly byte[] CommonMagic = { 0x00, 0x57, 0x00, 0x00, 0x4F, 0x4C };
    private static readonly byte[] CommonMagicType = { (byte)'F', (byte)'C', 0x00 };
    private static readonly byte[] CommonUnknown4 = { 0x01, 0x00, 0x00, 0x00, 0x00 };

    private static readonly byte[] DbMagicType = { (byte)'F', (byte)'M', 0x00 };
    private static readonly byte[] DbTypeSep = { 0xFE, 0xFF, 0xFF, 0xFF };
    private static readonly byte[] GameMagic = { 0x00, 0x57, 0x00, 0x00, 0x4F, 0x4C, 0x00, 0x46, 0x4D };
    private static readonly byte[] MpsMagic =
    {
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        (byte)'W', (byte)'O', (byte)'L', (byte)'F', (byte)'M', 0x00,
    };

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly UTF8Encoding LossyUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);

    private struct BinaryCursor
    {
        private readonly byte[] _buf;
        public int Pos;

        public BinaryCursor(byte[] buf)
        {
            _buf = buf;
            Pos = 0;
        }

        public int Remaining => _buf.Length - Pos;
        public bool AtEnd => Pos == _buf.Length;
        public byte PeekByte() => _buf[Pos];

        public ReadOnlySpan<byte> Take(int count)
        {
            if (count < 0 || Remaining < count)
                throw new InvalidDataException($"Unexpected EOF at {Pos}: need {count}, remaining {Remaining}.");
            var span = _buf.AsSpan(Pos, count);
            Pos += count;
            return span;
        }

        public void Skip(int count) => _ = Take(count);

        public byte ReadU8() => Take(1)[0];
        public ushort ReadU16() => BinaryPrimitives.ReadUInt16LittleEndian(Take(2));
        public uint ReadU32() => BinaryPrimitives.ReadUInt32LittleEndian(Take(4));
        public int ReadI32() => BinaryPrimitives.ReadInt32LittleEndian(Take(4));

        public int ReadNonNegativeI32(string what)
        {
            uint val = ReadU32();
            if (val > int.MaxValue)
                throw new InvalidDataException($"{what} value {val} exceeds Int32.MaxValue at {Pos - 4}.");
            return (int)val;
        }

        public void ExpectBytes(ReadOnlySpan<byte> expected, string what)
        {
            int at = Pos;
            ReadOnlySpan<byte> actual = Take(expected.Length);
            if (!actual.SequenceEqual(expected))
                throw new InvalidDataException($"{what} mismatch at offset {at}.");
        }

        public void ExpectU8(byte expected, string what)
        {
            int at = Pos;
            byte actual = ReadU8();
            if (actual != expected)
                throw new InvalidDataException($"{what} at {at}: expected 0x{expected:X2}, got 0x{actual:X2}.");
        }

        public ReadOnlySpan<byte> ReadTStrBytes()
        {
            uint n = ReadU32();
            if (n == 0)
                return ReadOnlySpan<byte>.Empty;
            if (n > (uint)Remaining)
                throw new InvalidDataException($"String length {n} at {Pos} exceeds remaining {Remaining}.");
            ReadOnlySpan<byte> raw = Take((int)n);
            return raw[^1] == 0 ? raw[..^1] : raw;
        }

        public string ReadTStr()
        {
            ReadOnlySpan<byte> raw = ReadTStrBytes();
            if (raw.IsEmpty)
                return "";
            try
            {
                return StrictUtf8.GetString(raw);
            }
            catch (DecoderFallbackException)
            {
                return LossyUtf8.GetString(raw);
            }
        }

        public void SkipTStr() => _ = ReadTStrBytes();

        public void SkipTStrArray()
        {
            uint count = ReadU32();
            if (count > (uint)(Remaining / 4))
                throw new InvalidDataException($"String array count {count} exceeds remaining bytes at {Pos}.");
            for (uint i = 0; i < count; i++)
                SkipTStr();
        }

        public void SkipTU32Array()
        {
            uint count = ReadU32();
            if (count > (uint)(Remaining / 4))
                throw new InvalidDataException($"u32 array count {count} exceeds remaining bytes at {Pos}.");
            Skip((int)(count * 4));
        }

        public void SkipTI32Array()
        {
            int count = ReadI32();
            if (count <= 0)
                return;
            if (count > Remaining / 4)
                throw new InvalidDataException($"i32 array count {count} exceeds remaining bytes at {Pos}.");
            Skip(count * 4);
        }
    }

    public static string ReadGameDatMainFont(byte[] data)
    {
        try
        {
            return ParseGameDat(data).MainFont;
        }
        catch (Exception ex) when (ex is InvalidDataException or OverflowException or ArgumentException)
        {
            return "";
        }
    }

    public static WolfGameDatInfo ParseGameDat(byte[] data)
    {
        var r = new BinaryCursor(data);
        r.ExpectBytes(GameMagic, "Game.dat magic");
        byte versionHeader = r.ReadU8();
        uint u8Len = r.ReadU32();
        if (u8Len > (uint)r.Remaining)
            throw new InvalidDataException($"Game.dat u8_settings length {u8Len} exceeds remaining bytes.");
        byte[] u8Settings = r.Take(checked((int)u8Len)).ToArray();
        uint stringCount = r.ReadU32();
        if (stringCount > 1024)
            throw new InvalidDataException($"Game.dat string count unreasonable: {stringCount}.");
        string[] strings = new string[stringCount];
        for (uint i = 0; i < stringCount; i++)
            strings[i] = r.ReadTStr();

        _ = r.ReadU32(); // recorded_size
        _ = r.ReadU32(); // unknown_size
        uint u16Len = r.ReadU32();
        if (u16Len > (uint)(r.Remaining / 2))
            throw new InvalidDataException("Game.dat u16_settings exceeds remaining bytes.");
        r.Skip(checked((int)(u16Len * 2)));
        _ = r.ReadU32(); // random_a
        _ = r.ReadU32(); // random_b
        if (r.Remaining < 1)
            throw new InvalidDataException("Game.dat missing footer.");
        r.Skip(r.Remaining - 1);
        r.ExpectU8(0xC3, "Game.dat footer");

        return new WolfGameDatInfo
        {
            VersionHeader = versionHeader,
            U8Settings = u8Settings,
            Strings = strings,
        };
    }

    public static Dictionary<int, Program> ParseCommonEvents(byte[] data)
    {
        var r = new BinaryCursor(data);
        r.ExpectBytes(CommonMagic, "CommonEvent.dat magic");
        byte versionHeader = r.ReadU8();
        if (versionHeader != 0x55)
            throw new InvalidDataException($"CommonEvent.dat unsupported version header: 0x{versionHeader:X2}.");
        r.ExpectBytes(CommonMagicType, "CommonEvent.dat type suffix");
        byte version = r.ReadU8();
        if (version != 0xC9)
            throw new InvalidDataException($"CommonEvent.dat unsupported version: 0x{version:X2}.");

        uint count = r.ReadU32();
        if (count > MaxCommonEvents || count > (uint)(r.Remaining / MinCommonEventRecordBytes))
            throw new InvalidDataException($"CommonEvent.dat count {count} exceeds limit or remaining bytes.");

        var events = new Dictionary<int, Program>((int)count);
        int totalSlots = 0;
        int totalRouteCommands = 0;
        for (uint i = 0; i < count; i++)
        {
            Program prog = ReadCommonEvent(ref r, ref totalSlots, ref totalRouteCommands);
            events[prog.Id] = prog;
        }

        r.ExpectU8(0x90, "CommonEvent.dat footer");
        while (!r.AtEnd)
        {
            if (r.ReadU8() != 0)
                throw new InvalidDataException($"CommonEvent.dat non-zero trailing byte at {r.Pos - 1}.");
        }

        return events;
    }

    internal static GameDatabase.ContainerDto ParseDatabase(byte[] data)
    {
        var r = new BinaryCursor(data);
        r.ExpectBytes(CommonMagic, "Database magic");
        _ = r.ReadU8(); // version_header
        r.ExpectBytes(DbMagicType, "Database type suffix");
        byte version = r.ReadU8();
        if (version != 0xC2)
            throw new InvalidDataException($"Database unsupported version: 0x{version:X2}.");

        const uint MaxDbTypes = 1024;
        const uint MaxDbFieldsPerType = 2048;
        const uint MaxDbRowsPerType = 65_536;
        const uint MaxZeroFieldDbRowsPerType = 4096;
        const long MaxTotalDbRows = 200_000;
        const long MaxTotalDbCells = 4_000_000;

        uint typeCount = r.ReadU32();
        if (typeCount > MaxDbTypes)
            throw new InvalidDataException($"Database type count unreasonable: {typeCount}.");

        long totalRows = 0;
        long totalCells = 0;
        var container = new GameDatabase.ContainerDto();
        for (uint t = 0; t < typeCount; t++)
        {
            r.ExpectBytes(DbTypeSep, "Database type separator");
            uint dataIdMethod = r.ReadU32();
            uint fieldCount = r.ReadU32();
            if (dataIdMethod == 0x0001D4C0u)
                r.SkipTStr();

            if (fieldCount > MaxDbFieldsPerType || fieldCount > (uint)(r.Remaining / 4))
                throw new InvalidDataException($"Database type {t} field count {fieldCount} exceeds limit or remaining bytes.");

            var fields = new List<GameDatabase.FieldDto>((int)fieldCount);
            int numCols = 0;
            int strCols = 0;
            for (uint f = 0; f < fieldCount; f++)
            {
                uint raw = r.ReadU32();
                if (raw >= 2000u)
                {
                    ulong strIdx = raw - 2000u;
                    if (strIdx > (ulong)int.MaxValue)
                        throw new InvalidDataException($"Database type {t} string field index overflow: {raw}.");
                    fields.Add(new GameDatabase.FieldDto { Kind = "str", Index = (int)strIdx, Raw = unchecked((int)raw) });
                    strCols++;
                }
                else if (raw >= 1000)
                {
                    fields.Add(new GameDatabase.FieldDto { Kind = "num", Index = (int)(raw - 1000), Raw = unchecked((int)raw) });
                    numCols++;
                }
                else
                {
                    fields.Add(new GameDatabase.FieldDto { Kind = "absent", Index = (int)raw, Raw = unchecked((int)raw) });
                    numCols++;
                }
            }

            uint rowCount = r.ReadU32();
            if (rowCount > MaxDbRowsPerType)
                throw new InvalidDataException($"Database type {t} row count unreasonable: {rowCount}.");
            if (numCols == 0 && strCols == 0 && rowCount > MaxZeroFieldDbRowsPerType)
                throw new InvalidDataException($"Database type {t} zero-field row count exceeds limit ({MaxZeroFieldDbRowsPerType}): {rowCount}.");
            totalRows += rowCount;
            if (totalRows > MaxTotalDbRows)
                throw new InvalidDataException($"Database total row count exceeds limit ({MaxTotalDbRows}).");
            long typeCells = (long)rowCount * (numCols + strCols);
            totalCells += typeCells;
            if (totalCells > MaxTotalDbCells)
                throw new InvalidDataException($"Database total cell count exceeds limit ({MaxTotalDbCells}).");
            int minRowBytes = checked(numCols * 4 + strCols * 4);
            if (minRowBytes > 0 && rowCount > (uint)(r.Remaining / minRowBytes))
                throw new InvalidDataException($"Database type {t} rows ({rowCount}) exceed remaining bytes.");

            var rows = new List<GameDatabase.RowDto>((int)rowCount);
            for (uint rowIdx = 0; rowIdx < rowCount; rowIdx++)
            {
                var nums = new List<int>(numCols);
                for (int c = 0; c < numCols; c++)
                    nums.Add(r.ReadI32());
                var strs = new List<string>(strCols);
                for (int c = 0; c < strCols; c++)
                    strs.Add(r.ReadTStr());
                rows.Add(new GameDatabase.RowDto { Numbers = nums, Strings = strs });
            }

            container.Types.Add(new GameDatabase.TypeDto
            {
                DataIdMethod = unchecked((int)dataIdMethod),
                Fields = fields,
                RowCount = (int)rowCount,
                Rows = rows,
            });
        }

        r.ExpectU8(0xC2, "Database footer");
        return container;
    }

    public static List<MapTileset> ParseTileSetData(byte[] data)
    {
        var r = new BinaryCursor(data);
        r.ExpectBytes(CommonMagic, "TileSetData.dat magic");
        _ = r.ReadU8(); // version_header
        r.ExpectBytes(DbMagicType, "TileSetData.dat type suffix");
        byte version = r.ReadU8();
        if (version != 0xD2 && version != 0xD1)
            throw new InvalidDataException($"TileSetData.dat unsupported version: 0x{version:X2}.");

        uint count = r.ReadU32();
        if (count > 2048)
            throw new InvalidDataException($"TileSetData.dat count unreasonable: {count}.");

        int autotileSlots = version == 0xD2 ? 31 : 15;
        var tilesets = new List<MapTileset>((int)count);
        for (int index = 0; index < (int)count; index++)
        {
            string name = r.ReadTStr();
            string baseImage = r.ReadTStr();
            var autotiles = new List<string>(autotileSlots);
            for (int a = 0; a < autotileSlots; a++)
            {
                ReadOnlySpan<byte> raw = r.ReadTStrBytes();
                autotiles.Add(raw.IsEmpty ? "" : LossyUtf8.GetString(raw));
            }
            r.ExpectU8(0xFF, "TileSetData.dat separator 1");
            uint tagCount = r.ReadU32();
            if (tagCount > (uint)r.Remaining)
                throw new InvalidDataException($"TileSetData.dat tag count {tagCount} exceeds remaining bytes.");
            r.Skip(checked((int)tagCount));
            r.ExpectU8(0xFF, "TileSetData.dat separator 2");
            uint passCount = r.ReadU32();
            if (passCount > (uint)(r.Remaining / 4))
                throw new InvalidDataException($"TileSetData.dat passability count {passCount} exceeds remaining bytes.");
            uint[] passability = new uint[passCount];
            for (uint p = 0; p < passCount; p++)
                passability[p] = r.ReadU32();

            tilesets.Add(new MapTileset
            {
                Index = index,
                Name = name,
                BaseImage = baseImage,
                Autotiles = autotiles,
                Passability = passability,
            });
        }

        r.ExpectU8(0xCF, "TileSetData.dat footer");
        return tilesets;
    }

    public static WolfParsedMap ParseMap(byte[] data, int mapId, string fileName)
    {
        var r = new BinaryCursor(data);
        r.ExpectBytes(MpsMagic, $"{fileName} WOLFM magic");
        r.ExpectU8(0x55, $"{fileName} version_header");
        r.ExpectBytes(new byte[] { 0, 0, 0 }, $"{fileName} magic2");
        uint unknown1 = r.ReadU32();
        if (unknown1 != 100)
            throw new InvalidDataException($"{fileName}: expected unknown1=100, got {unknown1}.");
        byte version = r.ReadU8();
        if (version != 0x65 && version != 0x66)
            throw new InvalidDataException($"{fileName}: unsupported map version 0x{version:X2}.");

        string name = r.ReadTStr();
        uint rawTilesetId = r.ReadU32();
        uint rawWidth = r.ReadU32();
        uint rawHeight = r.ReadU32();
        uint rawEventCount = r.ReadU32();
        if (rawTilesetId > int.MaxValue || rawWidth == 0 || rawWidth > 4096 || rawHeight == 0 || rawHeight > 4096)
            throw new InvalidDataException($"{fileName}: invalid map header dimensions ({rawWidth}x{rawHeight}, tileset={rawTilesetId}).");
        int tilesetId = (int)rawTilesetId;
        int width = (int)rawWidth;
        int height = (int)rawHeight;
        if (rawEventCount > (uint)(r.Remaining / 8))
            throw new InvalidDataException($"{fileName}: invalid event count {rawEventCount}.");
        int eventCount = (int)rawEventCount;

        uint firstPixel = r.ReadU32();
        bool hasTileData = firstPixel != 0xFFFFFFFFu;
        var layers = new List<uint[]>(hasTileData ? 3 : 0);
        if (hasTileData)
        {
            long stride = (long)width * height;
            long totalWords = stride * 3;
            long neededBytes = totalWords * 4 - 4;
            if (stride <= 0 || neededBytes < 0 || neededBytes > r.Remaining)
                throw new InvalidDataException($"{fileName}: tile data size out of bounds ({width}x{height}).");

            int strideInt = checked((int)stride);
            for (int layerIdx = 0; layerIdx < 3; layerIdx++)
            {
                uint[] layer = new uint[strideInt];
                int start = 0;
                if (layerIdx == 0)
                {
                    layer[0] = firstPixel;
                    start = 1;
                }
                for (int idx = start; idx < strideInt; idx++)
                    layer[idx] = r.ReadU32();
                layers.Add(layer);
            }
        }

        var mapDef = new MapDefinition
        {
            Id = mapId,
            File = fileName,
            Name = name,
            Width = width,
            Height = height,
            TilesetId = tilesetId,
        };
        var rawPrograms = new List<Program>();
        int totalSlots = 0;
        int totalRouteCommands = 0;

        while (!r.AtEnd && r.PeekByte() == 0x6F)
        {
            MapEventDef evDef = ReadMapEvent(ref r, fileName, rawPrograms, ref totalSlots, ref totalRouteCommands);
            mapDef.Events.Add(evDef);
        }

        if (mapDef.Events.Count != eventCount)
            throw new InvalidDataException($"{fileName}: expected {eventCount} events, read {mapDef.Events.Count}.");

        r.ExpectU8(0x66, $"{fileName} file footer");
        while (!r.AtEnd)
        {
            if (r.ReadU8() != 0)
                throw new InvalidDataException($"{fileName}: non-zero trailing byte at {r.Pos - 1}.");
        }

        var tileEntry = new MapTileEntry
        {
            Id = mapId,
            File = fileName,
            Width = width,
            Height = height,
            TilesetId = tilesetId,
            HasTileData = hasTileData,
            Layers = layers,
        };

        return new WolfParsedMap
        {
            Id = mapId,
            File = fileName,
            Definition = mapDef,
            Events = rawPrograms,
            TileEntry = tileEntry,
        };
    }

    public static ModRuntimeData LoadFromModVfs(
        ModVfs vfs,
        string? cacheRootDir = null,
        IReadOnlyDictionary<string, int>? baseMapIdsByFileName = null)
    {
        string profileHash = vfs.ScriptProfileHash;
        string mainFont = "";
        (string gamePrimary, string gameFallback) = ModVfs.GetBasicDataPathPair("game.dat");
        byte[]? gameDatBytes = vfs.ReadBytes(gamePrimary) ?? vfs.ReadBytes(gameFallback);
        if (gameDatBytes != null && gameDatBytes.Length > 0)
            mainFont = ReadGameDatMainFont(gameDatBytes);

        if (!vfs.HasActiveScriptOverrides)
        {
            return new ModRuntimeData
            {
                ProfileHash = "",
                MainFontName = mainFont,
            };
        }

        string? cacheDir = PrepareCacheDirectory(cacheRootDir, profileHash);

        byte[]? ceBytes = ReadBasicDataPayload(vfs, cacheDir, "commonevent.dat");
        byte[]? dbBytes = ReadBasicDataPayload(vfs, cacheDir, "database.dat");
        byte[]? cdbBytes = ReadBasicDataPayload(vfs, cacheDir, "cdatabase.dat");
        byte[]? sysBytes = ReadBasicDataPayload(vfs, cacheDir, "sysdatabase.dat");
        byte[]? tsBytes = ReadBasicDataPayload(vfs, cacheDir, "tilesetdata.dat");

        byte[]? dbProj = ReadBasicDataPayload(vfs, cacheDir, "database.project");
        byte[]? cdbProj = ReadBasicDataPayload(vfs, cacheDir, "cdatabase.project");
        byte[]? sysProj = ReadBasicDataPayload(vfs, cacheDir, "sysdatabase.project");

        Dictionary<int, Program>? commonEvents = ceBytes != null ? ParseCommonEvents(ceBytes) : null;
        GameDatabase.ContainerDto? db = dbBytes != null ? ParseDatabase(dbBytes) : null;
        GameDatabase.ContainerDto? cdb = cdbBytes != null ? ParseDatabase(cdbBytes) : null;
        GameDatabase.ContainerDto? sys = sysBytes != null ? ParseDatabase(sysBytes) : null;
        List<MapTileset>? tilesets = tsBytes != null ? ParseTileSetData(tsBytes) : null;

        var data = new ModRuntimeData
        {
            ProfileHash = profileHash,
            MainFontName = mainFont,
            CommonEvents = commonEvents,
            DataBase = db,
            CDataBase = cdb,
            SysDatabase = sys,
            DataBaseProjectBytes = dbProj,
            CDataBaseProjectBytes = cdbProj,
            SysDatabaseProjectBytes = sysProj,
            Tilesets = tilesets,
        };

        List<string> mapPaths = vfs.ListLogicalPathsWithPrefix(ModVfs.MapDataDirName);
        var mpsPaths = new List<string>();
        foreach (string p in mapPaths)
        {
            if (ModVfs.IsScriptOverridePath(p))
                mpsPaths.Add(p);
        }
        mpsPaths.Sort(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < mpsPaths.Count; i++)
        {
            string logical = mpsPaths[i];
            string leaf = logical.Contains('/') ? logical[(logical.LastIndexOf('/') + 1)..] : logical;
            byte[]? mpsBytes = ReadPayloadWithCache(vfs, cacheDir, logical, null);
            if (mpsBytes == null || mpsBytes.Length == 0)
                continue;

            int mapId = ResolveMapId(leaf, i, baseMapIdsByFileName, sys);
            data.Maps.Add(ParseMap(mpsBytes, mapId, leaf));
        }

        return data;
    }

    private static int ResolveMapId(
        string fileName,
        int sortedIndex,
        IReadOnlyDictionary<string, int>? baseMapIdsByFileName,
        GameDatabase.ContainerDto? sysOverride)
    {
        if (baseMapIdsByFileName != null && baseMapIdsByFileName.TryGetValue(fileName, out int baseId))
            return baseId;

        if (sysOverride != null && sysOverride.Types.Count > 0)
        {
            var mapType = sysOverride.Types[0];
            for (int r = 0; r < mapType.Rows.Count; r++)
            {
                if (mapType.Rows[r].Strings.Count == 0)
                    continue;
                string cell = mapType.Rows[r].Strings[0].Replace('\\', '/');
                string leaf = cell.Contains('/') ? cell[(cell.LastIndexOf('/') + 1)..] : cell;
                if (string.Equals(leaf, fileName, StringComparison.OrdinalIgnoreCase))
                    return r;
            }
        }

        string stem = Path.GetFileNameWithoutExtension(fileName);
        var digits = new StringBuilder(stem.Length);
        foreach (char c in stem)
        {
            if (char.IsAsciiDigit(c))
                digits.Append(c);
        }
        if (digits.Length > 0 && int.TryParse(digits.ToString(), out int parsed))
            return parsed;
        return 1000 + sortedIndex;
    }

    private static Program ReadCommonEvent(ref BinaryCursor r, ref int totalSlots, ref int totalRouteCommands)
    {
        r.ExpectU8(0x8E, "CommonEvent start marker");
        int eid = r.ReadNonNegativeI32("CommonEvent id");
        byte rawCondition = r.ReadU8();
        int condVar = unchecked((int)r.ReadU32());
        int condVal = unchecked((int)r.ReadU32());
        _ = r.ReadU8(); // arg_num_count
        _ = r.ReadU8(); // arg_str_count
        string title = r.ReadTStr();

        uint lineCount = r.ReadU32();
        if (lineCount > (uint)(r.Remaining / 3))
            throw new InvalidDataException($"CommonEvent {eid} line count {lineCount} exceeds remaining bytes.");
        if (lineCount > (uint)(MaxTotalSlotsPerFile - totalSlots))
            throw new InvalidDataException($"CommonEvent.dat total slots exceed MaxTotalSlotsPerFile ({MaxTotalSlotsPerFile}).");
        totalSlots += (int)lineCount;
        var slots = new List<Slot>((int)lineCount);
        for (int pc = 0; pc < (int)lineCount; pc++)
            slots.Add(ReadSlot(ref r, pc, ref totalRouteCommands));

        r.ExpectBytes(CommonUnknown4, "CommonEvent unknown4");
        r.SkipTStr(); // memo
        r.ExpectU8(0x8F, "CommonEvent sep1");
        r.SkipTStrArray(); // arg_names
        uint argPageCount = r.ReadU32();
        if (argPageCount > (uint)r.Remaining)
            throw new InvalidDataException($"CommonEvent {eid} argPageCount {argPageCount} exceeds remaining bytes.");
        r.Skip((int)argPageCount);
        uint strPageCount = r.ReadU32();
        if (strPageCount > (uint)(r.Remaining / 4))
            throw new InvalidDataException($"CommonEvent {eid} strPageCount {strPageCount} exceeds remaining bytes.");
        for (uint p = 0; p < strPageCount; p++)
            r.SkipTStrArray();
        uint valPageCount = r.ReadU32();
        if (valPageCount > (uint)(r.Remaining / 4))
            throw new InvalidDataException($"CommonEvent {eid} valPageCount {valPageCount} exceeds remaining bytes.");
        for (uint p = 0; p < valPageCount; p++)
            r.SkipTU32Array();
        r.SkipTI32Array(); // default_values
        r.ExpectU8(0x90, "CommonEvent sep2");
        _ = r.ReadU32(); // color
        for (int s = 0; s < 100; s++)
            r.SkipTStr(); // self_variable_names
        r.ExpectU8(0x91, "CommonEvent sep3");
        r.ExpectBytes(CommonUnknown4, "CommonEvent unknown5");
        r.ExpectU8(0x92, "CommonEvent sep4");
        r.SkipTStr(); // return_name
        uint returnValueId = r.ReadU32();
        r.ExpectU8(0x92, "CommonEvent sep5");

        ValidateProgramNesting(slots, $"CommonEvent {eid}");
        Program prog = Program.FromSlots(eid, title, slots);
        prog.ReturnValueId = returnValueId;
        prog.SelfBase = Program.CommonSelfBase;
        prog.RunCondition = rawCondition & 0x0F;
        prog.ConditionOperator = (rawCondition >> 4) & 0x0F;
        prog.ConditionVariable = condVar;
        prog.ConditionValue = condVal;
        return prog;
    }

    private static MapEventDef ReadMapEvent(
        ref BinaryCursor r,
        string fileName,
        List<Program> rawPrograms,
        ref int totalSlots,
        ref int totalRouteCommands)
    {
        r.ExpectU8(0x6F, $"{fileName} event magic");
        uint magic2 = r.ReadU32();
        if (magic2 != 12345)
            throw new InvalidDataException($"{fileName}: event magic2 expected 12345, got {magic2}.");

        int eventId = r.ReadNonNegativeI32($"{fileName}: event id");
        string name = r.ReadTStr();
        int x = r.ReadNonNegativeI32($"{fileName}: event {eventId} x");
        int y = r.ReadNonNegativeI32($"{fileName}: event {eventId} y");
        int pageCount = r.ReadNonNegativeI32($"{fileName}: event {eventId} pageCount");
        uint sep = r.ReadU32();
        if (sep != 0)
            throw new InvalidDataException($"{fileName}: event {eventId} separator expected 0, got {sep}.");
        if (pageCount < 0 || pageCount > r.Remaining / 8)
            throw new InvalidDataException($"{fileName}: event {eventId} invalid page count {pageCount}.");

        var def = new MapEventDef
        {
            Id = eventId,
            Name = name,
            X = x,
            Y = y,
            PageCount = pageCount,
        };

        for (int pageIndex = 0; pageIndex < pageCount; pageIndex++)
        {
            MapEventPage page = ReadMapPage(ref r, fileName, eventId, name, pageIndex, rawPrograms, ref totalSlots, ref totalRouteCommands);
            if (pageIndex == 0)
                def.Graphic = page.Graphic;
            def.Pages.Add(page);
        }

        r.ExpectU8(0x70, $"{fileName} event {eventId} footer");
        return def;
    }

    private static MapEventPage ReadMapPage(
        ref BinaryCursor r,
        string fileName,
        int eventId,
        string eventName,
        int pageIndex,
        List<Program> rawPrograms,
        ref int totalSlots,
        ref int totalRouteCommands)
    {
        r.ExpectU8(0x79, $"{fileName} event {eventId} page {pageIndex} magic");
        _ = r.ReadU32(); // graphic_chip_id
        string graphic = r.ReadTStr();
        byte direction = r.ReadU8();
        _ = r.ReadU8(); // frame
        _ = r.ReadU8(); // opacity
        _ = r.ReadU8(); // display_type
        byte trigger = r.ReadU8();

        byte[] switches = new byte[4];
        for (int i = 0; i < 4; i++) switches[i] = r.ReadU8();
        uint[] variables = new uint[4];
        for (int i = 0; i < 4; i++) variables[i] = r.ReadU32();
        int[] values = new int[4];
        for (int i = 0; i < 4; i++) values[i] = r.ReadI32();

        _ = ReadMoveRoute(ref r, ref totalRouteCommands);

        uint commandCount = r.ReadU32();
        if (commandCount > (uint)(r.Remaining / 3))
            throw new InvalidDataException($"{fileName}: event {eventId} page {pageIndex} command count {commandCount} exceeds remaining bytes.");
        if (commandCount > (uint)(MaxTotalSlotsPerFile - totalSlots))
            throw new InvalidDataException($"{fileName}: total slots exceed MaxTotalSlotsPerFile ({MaxTotalSlotsPerFile}).");
        totalSlots += (int)commandCount;

        var slots = new List<Slot>((int)commandCount);
        int realInstructions = 0;
        for (int pc = 0; pc < (int)commandCount; pc++)
        {
            Slot slot = ReadSlot(ref r, pc, ref totalRouteCommands);
            if (slot.Opcode != 0)
                realInstructions++;
            slots.Add(slot);
        }

        uint features = r.ReadU32();
        _ = r.ReadU8(); // shadow_graphic
        byte collisionWidth = r.ReadU8();
        byte collisionHeight = r.ReadU8();
        if (features > 3)
            r.Skip(1);

        byte footer = r.ReadU8();
        if (footer != 0x7A)
        {
            bool tolerated = footer == 0x00 && (r.AtEnd || r.PeekByte() == 0x70 || r.PeekByte() == 0x79);
            if (!tolerated)
                throw new InvalidDataException($"{fileName}: event {eventId} page {pageIndex} bad footer 0x{footer:X2}.");
        }

        ValidateProgramNesting(slots, $"{fileName}: event {eventId} page {pageIndex}");
        Program prog = Program.FromSlots(eventId, eventName, slots);
        prog.SelfBase = Program.MapSelfBase;
        rawPrograms.Add(prog);

        var conditions = new PageCondition[4];
        for (int i = 0; i < 4; i++)
        {
            conditions[i] = new PageCondition
            {
                Enabled = (switches[i] & 0x0F) == 1,
                Operator = switches[i] >> 4,
                Variable = unchecked((int)variables[i]),
                Value = values[i],
            };
        }

        return new MapEventPage
        {
            Page = pageIndex,
            Trigger = MapTriggerExtensions.FromByte(trigger),
            Direction = direction,
            Graphic = graphic,
            BehaviorOptions = unchecked((int)features),
            CollisionWidth = collisionWidth,
            CollisionHeight = collisionHeight,
            RealInstructions = realInstructions,
            Conditions = conditions,
            Program = realInstructions > 0 ? prog : null,
        };
    }

    private static Slot ReadSlot(ref BinaryCursor r, int pc, ref int totalRouteCommands)
    {
        byte paramCount = r.ReadU8();
        if (paramCount == 0)
        {
            _ = r.ReadU8(); // branch_depth
            byte emptyStrCount = r.ReadU8();
            for (int i = 0; i < emptyStrCount; i++)
                r.SkipTStr();
            return new Slot { Opcode = 0 };
        }

        int opcode = r.ReadNonNegativeI32($"Slot opcode at pc {pc}");
        int[] parameters = paramCount > 1 ? new int[paramCount - 1] : Array.Empty<int>();
        for (int i = 0; i < parameters.Length; i++)
            parameters[i] = unchecked((int)r.ReadU32());

        byte branchDepth = r.ReadU8();
        byte stringCount = r.ReadU8();
        string[] strings = stringCount > 0 ? new string[stringCount] : Array.Empty<string>();
        for (int i = 0; i < stringCount; i++)
            strings[i] = r.ReadTStr();

        byte tail = r.ReadU8();
        MoveRouteData? route = tail switch
        {
            0 => null,
            1 => ReadMoveRoute(ref r, ref totalRouteCommands),
            _ => throw new InvalidDataException($"Unknown command tail kind {tail} at pc {pc}."),
        };

        return new Slot
        {
            Opcode = opcode,
            Params = parameters,
            Strings = strings,
            BranchDepth = branchDepth,
            MoveRoute = route,
        };
    }

    private static void ValidateProgramNesting(IReadOnlyList<Slot> slots, string context)
    {
        Span<bool> openBlocks = stackalloc bool[MaxProgramNesting];
        int nesting = 0;
        for (int pc = 0; pc < slots.Count; pc++)
        {
            int opcode = slots[pc].Opcode;
            if (opcode is 111 or 112 or 102 or 170 or 179)
            {
                if (nesting == MaxProgramNesting)
                {
                    throw new InvalidDataException(
                        $"{context} block nesting exceeds {MaxProgramNesting} at pc {pc}.");
                }
                openBlocks[nesting++] = opcode is 170 or 179;
            }
            else if (opcode is 498 or 499)
            {
                bool loop = opcode == 498;
                int top = -1;
                for (int i = nesting - 1; i >= 0; i--)
                {
                    if (openBlocks[i] == loop)
                    {
                        top = i;
                        break;
                    }
                }
                if (top >= 0)
                    nesting = top;
            }
        }
    }

    private static MoveRouteData ReadMoveRoute(ref BinaryCursor r, ref int totalRouteCommands)
    {
        byte animFreq = r.ReadU8();
        byte moveSpeed = r.ReadU8();
        byte moveFreq = r.ReadU8();
        byte routeMode = r.ReadU8();
        byte behaviorOpts = r.ReadU8();
        byte routeOpts = r.ReadU8();
        uint count = r.ReadU32();
        if (count > 100_000 || count > (uint)(r.Remaining / 3))
            throw new InvalidDataException($"MoveRoute command count unreasonable: {count} (remaining {r.Remaining}).");
        if (count > (uint)(MaxTotalRouteCommandsPerFile - totalRouteCommands))
            throw new InvalidDataException($"MoveRoute total command count exceeds MaxTotalRouteCommandsPerFile ({MaxTotalRouteCommandsPerFile}).");
        totalRouteCommands += (int)count;

        var commands = new List<RouteCommand>((int)count);
        for (uint i = 0; i < count; i++)
        {
            byte kind = r.ReadU8();
            byte n32 = r.ReadU8();
            int[] u32Args = n32 > 0 ? new int[n32] : Array.Empty<int>();
            for (int j = 0; j < n32; j++)
                u32Args[j] = unchecked((int)r.ReadU32());
            byte n8 = r.ReadU8();
            int[] u8Args = n8 > 0 ? new int[n8] : Array.Empty<int>();
            for (int j = 0; j < n8; j++)
                u8Args[j] = r.ReadU8();
            commands.Add(new RouteCommand
            {
                Kind = kind,
                U32Args = u32Args,
                U8Args = u8Args,
            });
        }

        return new MoveRouteData
        {
            AnimationFrequency = animFreq,
            MoveSpeed = moveSpeed,
            MoveFrequency = moveFreq,
            MoveRouteMode = routeMode,
            BehaviorOptions = behaviorOpts,
            RouteOptions = routeOpts,
            Commands = commands,
        };
    }

    private static string? PrepareCacheDirectory(string? cacheRootDir, string profileHash)
    {
        if (string.IsNullOrWhiteSpace(cacheRootDir) || !IsValidHexProfileHash(profileHash))
            return null;
        try
        {
            string root = Path.GetFullPath(cacheRootDir);
            RegularFileIo.EnsureDirectoryChain(root);
            Directory.CreateDirectory(root);
            RegularFileIo.EnsureDirectoryChain(root);
            string target = Path.Combine(root, profileHash);

            if (File.Exists(target) || Directory.Exists(target) || new DirectoryInfo(target).LinkTarget != null)
            {
                FileAttributes targetAttributes = File.GetAttributes(target);
                DirectoryInfo targetInfo = new(target);
                if ((targetAttributes & FileAttributes.ReparsePoint) != 0
                    || targetInfo.LinkTarget != null
                    || (targetAttributes & FileAttributes.Directory) == 0)
                {
                    return null;
                }
            }

            // Prune stale hash directories so cache does not grow unbounded across Mod changes.
            foreach (string existing in Directory.EnumerateDirectories(root))
            {
                string existingFull = Path.GetFullPath(existing);
                string? parent = Path.GetDirectoryName(existingFull);
                if (string.IsNullOrEmpty(parent)
                    || !AtomicFileIo.PathComparer.Equals(Path.GetFullPath(parent), root))
                {
                    continue;
                }

                string name = Path.GetFileName(existingFull);
                if (!IsValidHexProfileHash(name)
                    || string.Equals(name, profileHash, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                FileAttributes attributes = File.GetAttributes(existingFull);
                DirectoryInfo existingInfo = new(existingFull);
                if ((attributes & FileAttributes.ReparsePoint) != 0 || existingInfo.LinkTarget != null)
                    continue;

                try
                {
                    Directory.Delete(existingFull, recursive: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }
            Directory.CreateDirectory(target);
            RegularFileIo.EnsureDirectoryChain(target);
            return target;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool IsValidHexProfileHash(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length < 16 || value.Length > 64)
            return false;
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F')))
                return false;
        }
        return true;
    }

    private static byte[]? ReadBasicDataPayload(ModVfs vfs, string? cacheDir, string fileName)
    {
        (string primary, string fallback) = ModVfs.GetBasicDataPathPair(fileName);
        return ReadPayloadWithCache(vfs, cacheDir, primary, fallback);
    }

    private static byte[]? ReadPayloadWithCache(ModVfs vfs, string? cacheDir, string primaryPath, string? fallbackPath)
    {
        string? hitPath = vfs.HasFile(primaryPath)
            ? primaryPath
            : (!string.IsNullOrEmpty(fallbackPath) && vfs.HasFile(fallbackPath) ? fallbackPath : null);
        if (hitPath == null)
            return null;

        string? cacheFile = null;
        if (!string.IsNullOrEmpty(cacheDir))
        {
            var sbSafe = new StringBuilder(hitPath.Length);
            foreach (char c in hitPath)
            {
                sbSafe.Append(char.IsAsciiLetterOrDigit(c) || c == '.' || c == '-' || c == '_' ? c : '_');
            }
            string safeBase = sbSafe.ToString().Trim('.');
            if (safeBase.Length == 0) safeBase = "payload";
            if (safeBase.Length > 64) safeBase = safeBase[..64];
            byte[] pathHash = SHA256.HashData(Encoding.UTF8.GetBytes(hitPath));
            string hashSuffix = Convert.ToHexString(pathHash).Substring(0, 12).ToLowerInvariant();
            string safeName = $"{safeBase}_{hashSuffix}";
            cacheFile = Path.Combine(cacheDir, safeName + ".bin");
            if (File.Exists(cacheFile))
            {
                try
                {
                    byte[] cachedBytes = BoundedFileReader.ReadBytes(cacheFile, (int)ModVfs.MaxEntryReadBytes);
                    if (cachedBytes.Length > 0)
                        return cachedBytes;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }
        }

        byte[]? bytes = vfs.ReadBytes(hitPath);
        if (bytes != null && bytes.Length > 0 && !string.IsNullOrEmpty(cacheFile))
        {
            try
            {
                AtomicFileIo.WriteBytes(cacheFile, bytes);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
        return bytes;
    }
}
