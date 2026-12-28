using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace Lwsmf.Core;

/// <summary>One tileset row from game_data/map_tiles.json.</summary>
public sealed class MapTileset
{
    public int Index { get; init; }
    public string Name { get; init; } = "";
    public string BaseImage { get; init; } = "";
    public List<string> Autotiles { get; init; } = new();
    public uint[] Passability { get; init; } = Array.Empty<uint>();
}

/// <summary>One map's three tile layers from game_data/map_tiles.json.</summary>
public sealed class MapTileEntry
{
    public int Id { get; init; }
    public string File { get; init; } = "";
    public int Width { get; init; }
    public int Height { get; init; }
    public int TilesetId { get; init; }
    public bool HasTileData { get; init; }

    /// <summary>Three u32 layers, layer-major, width*height words each (missing layers are empty).</summary>
    public List<uint[]> Layers { get; init; } = new();
}

/// <summary>
/// Reads game_data/map_tiles.json (converter export/map_tiles.py) and builds a
/// <see cref="Terrain"/> for a loaded map, since programs.json carries no tile words.
/// </summary>
public sealed class MapTileData
{
    public const int MaxMapDimension = 4096;
    public const int MaxCachedArtifacts = 8;
    public const int MaxTilesets = 1024;
    public const int MaxAutotilesPerTileset = 128;
    public const int MaxPassabilityEntries = 65536;
    public const int MaxMaps = 4096;
    public const int MaxLayersPerMap = 8;

    private sealed class Cached
    {
        public long Length { get; init; }
        public DateTime WriteTimeUtc { get; init; }
        public MapTileData Data { get; init; } = null!;
        public long LastAccessSeq { get; set; }
    }

    private static readonly Dictionary<string, Cached> Cache =
        new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private static readonly object CacheLock = new();
    private static long _cacheAccessSequence;
    private static ModTileOverlay? _modOverlay;

    public static void SetModOverlay(ModTileOverlay? overlay)
    {
        lock (CacheLock) _modOverlay = overlay;
    }

    public static void ClearModOverlay()
    {
        lock (CacheLock) _modOverlay = null;
    }

    public List<MapTileset> Tilesets { get; } = new();
    public List<MapTileEntry> Maps { get; } = new();

    /// <summary>Artifact path next to the programs.json the session already loads.</summary>
    public static string Alongside(string programsPath) =>
        Path.Combine(Path.GetDirectoryName(Path.GetFullPath(programsPath)) ?? ".", "map_tiles.json");

    /// <summary>Load and cache by full path + length + mtime. Returns null when missing or malformed.</summary>
    public static MapTileData? Load(string path)
    {
        try
        {
            string? resolved = JsonArtifactIo.ResolvePath(path);
            if (resolved == null) return null;
            string key = Path.GetFullPath(resolved);
            var info = new FileInfo(key);
            if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0 || info.LinkTarget != null)
                return null;
            MapTileData? baseData = null;
            ModTileOverlay? overlay;
            lock (CacheLock)
            {
                overlay = _modOverlay;
                if (Cache.TryGetValue(key, out Cached? cached) &&
                    cached.Length == info.Length && cached.WriteTimeUtc == info.LastWriteTimeUtc)
                {
                    cached.LastAccessSeq = ++_cacheAccessSequence;
                    baseData = cached.Data;
                }
            }
            if (baseData != null)
                return ApplyOverlay(baseData, overlay);

            using Stream stream = JsonArtifactIo.OpenReadStream(key);
            using var doc = JsonDocument.Parse(stream);
            JsonElement root = doc.RootElement;
            var data = new MapTileData();
            foreach (JsonElement element in root.GetProperty("tilesets").EnumerateArray())
            {
                if (data.Tilesets.Count >= MaxTilesets)
                    throw new InvalidDataException($"Tileset count exceeds limit ({MaxTilesets}).");
                var autotiles = new List<string>();
                if (element.TryGetProperty("autotiles", out JsonElement auto))
                {
                    foreach (JsonElement item in auto.EnumerateArray())
                    {
                        if (autotiles.Count >= MaxAutotilesPerTileset)
                            throw new InvalidDataException($"Autotile count exceeds limit ({MaxAutotilesPerTileset}).");
                        autotiles.Add(item.GetString() ?? "");
                    }
                }
                uint[] passability = DecodeU32(element.GetProperty("passability").GetString() ?? "");
                if (passability.Length > MaxPassabilityEntries)
                    throw new InvalidDataException($"Passability entry count exceeds limit ({MaxPassabilityEntries}).");
                data.Tilesets.Add(new MapTileset
                {
                    Index = element.GetProperty("index").GetInt32(),
                    Name = element.TryGetProperty("name", out JsonElement name) ? name.GetString() ?? "" : "",
                    BaseImage = element.TryGetProperty("base_image", out JsonElement image) ? image.GetString() ?? "" : "",
                    Autotiles = autotiles,
                    Passability = passability
                });
            }

            foreach (JsonElement element in root.GetProperty("maps").EnumerateArray())
            {
                if (data.Maps.Count >= MaxMaps)
                    throw new InvalidDataException($"Map count exceeds limit ({MaxMaps}).");
                int mapId = element.GetProperty("id").GetInt32();
                int width = element.GetProperty("width").GetInt32();
                int height = element.GetProperty("height").GetInt32();
                if (width < 0 || width > MaxMapDimension || height < 0 || height > MaxMapDimension)
                    throw new InvalidDataException($"Map {mapId} dimensions out of bounds ({width}x{height}).");
                long expectedCells = (long)width * height;
                var layers = new List<uint[]>();
                if (element.TryGetProperty("layers", out JsonElement layerArray))
                {
                    foreach (JsonElement layer in layerArray.EnumerateArray())
                    {
                        if (layers.Count >= MaxLayersPerMap)
                            throw new InvalidDataException($"Map {mapId} layer count exceeds limit ({MaxLayersPerMap}).");
                        uint[] words = DecodeU32(layer.GetString() ?? "");
                        if (words.Length != 0 && words.Length != expectedCells)
                            throw new InvalidDataException($"Map {mapId} layer length {words.Length} does not match {width}x{height}.");
                        layers.Add(words);
                    }
                }
                data.Maps.Add(new MapTileEntry
                {
                    Id = mapId,
                    File = element.TryGetProperty("file", out JsonElement file) ? file.GetString() ?? "" : "",
                    Width = width,
                    Height = height,
                    TilesetId = element.GetProperty("tileset_id").GetInt32(),
                    HasTileData = element.TryGetProperty("has_tile_data", out JsonElement has) && has.GetBoolean(),
                    Layers = layers
                });
            }

            lock (CacheLock)
            {
                EvictCacheIfNeededLocked(key);
                Cache[key] = new Cached
                {
                    Length = info.Length,
                    WriteTimeUtc = info.LastWriteTimeUtc,
                    Data = data,
                    LastAccessSeq = ++_cacheAccessSequence
                };
                overlay = _modOverlay;
            }
            return ApplyOverlay(data, overlay);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or FormatException or InvalidOperationException or KeyNotFoundException)
        {
            Console.Error.WriteLine($"[MapTileData] failed to load {SafeLogFileName(path, "map_tiles.json")}: {ex.GetType().Name}");
            return null;
        }
    }

    private static string SafeLogFileName(string? path, string fallback)
    {
        if (string.IsNullOrWhiteSpace(path))
            return fallback;
        string name = Path.GetFileName(path);
        return string.IsNullOrEmpty(name) ? fallback : name;
    }

    public static MapTileData? LoadAlongside(string programsPath) =>
        string.IsNullOrEmpty(programsPath) ? null : Load(Alongside(programsPath));

    public MapTileEntry? Find(int mapId)
    {
        foreach (MapTileEntry entry in Maps)
        {
            if (entry.Id == mapId) return entry;
        }
        return null;
    }

    /// <summary>Terrain for a loaded map, or null when the artifact has no tile data for it.</summary>
    public Terrain? BuildTerrain(MapDefinition map)
    {
        MapTileEntry? entry = Find(map.Id);
        if (entry == null || entry.Layers.Count == 0) return null;
        MapTileset? tileset = null;
        foreach (MapTileset candidate in Tilesets)
        {
            if (candidate.Index == entry.TilesetId)
            {
                tileset = candidate;
                break;
            }
        }
        if (tileset == null) return null;
        int width = map.Width > 0 ? map.Width : entry.Width;
        int height = map.Height > 0 ? map.Height : entry.Height;
        if (width <= 0 || height <= 0 || width > MaxMapDimension || height > MaxMapDimension) return null;
        return Terrain.FromLayers(width, height, entry.Layers, tileset.Passability);
    }

    public static int CachedArtifactCount
    {
        get { lock (CacheLock) return Cache.Count; }
    }

    public static void ClearCache()
    {
        lock (CacheLock)
        {
            Cache.Clear();
            _cacheAccessSequence = 0;
        }
    }

    private static void EvictCacheIfNeededLocked(string incomingKey)
    {
        while (Cache.Count >= MaxCachedArtifacts && !Cache.ContainsKey(incomingKey))
        {
            string? oldestKey = null;
            long oldestSeq = long.MaxValue;
            foreach (var kv in Cache)
            {
                if (kv.Value.LastAccessSeq < oldestSeq)
                {
                    oldestSeq = kv.Value.LastAccessSeq;
                    oldestKey = kv.Key;
                }
            }
            if (oldestKey == null)
                break;
            Cache.Remove(oldestKey);
        }
    }

    private static MapTileData ApplyOverlay(MapTileData baseData, ModTileOverlay? overlay)
    {
        if (overlay == null || (overlay.Tilesets == null && overlay.Maps.Count == 0))
            return baseData;

        var merged = new MapTileData();
        merged.Tilesets.AddRange(overlay.Tilesets ?? baseData.Tilesets);
        var byId = new Dictionary<int, MapTileEntry>();
        foreach (MapTileEntry entry in baseData.Maps)
            byId[entry.Id] = entry;
        foreach (MapTileEntry modEntry in overlay.Maps)
            byId[modEntry.Id] = modEntry;
        foreach (MapTileEntry entry in byId.Values)
            merged.Maps.Add(entry);
        return merged;
    }

    private static uint[] DecodeU32(string base64)
    {
        if (base64.Length == 0) return Array.Empty<uint>();
        byte[] bytes = Convert.FromBase64String(base64);
        if ((bytes.Length & 3) != 0)
            throw new InvalidDataException($"Encoded u32 array byte length {bytes.Length} is not 4-byte aligned.");
        var values = new uint[bytes.Length / 4];
        for (int i = 0; i < values.Length; i++)
        {
            values[i] = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(i * 4, 4));
        }
        return values;
    }
}
