using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace Lwsmf.Core;

public static partial class ProgramLoader
{
    // A VM can outlive the artifact cache or coexist with another VM using the same numeric IDs.
    private static readonly ConditionalWeakTable<Program, ProgramBinaryCodec> DeferredPrograms = new();

    internal static Program ResolveProgram(Program program) =>
        DeferredPrograms.TryGetValue(program, out var index) ? index.ReadCommon(program.Id)!.Program : program;

    internal static ProgramBinaryCodec? LoadBootIndex(string path) =>
        LoadArtifact(path, deferNonTitleMaps: true)?.Binary;

    public static Dictionary<string, int> GetBaseMapIdsByFileName(string jsonPath, bool forceJson = false)
    {
        var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        string? resolvedPrograms = ResolveProgramsPath(jsonPath, forceJson);
        if (resolvedPrograms == null)
            return map;
        string cacheKey = Path.GetFullPath(resolvedPrograms);

        try
        {
            var info = new FileInfo(cacheKey);
            if (!info.Exists)
                return map;
            long fileLength = info.Length;
            DateTime writeTimeUtc = info.LastWriteTimeUtc;
            lock (CacheLock)
            {
                if (Artifacts.TryGetValue(cacheKey, out var cached))
                {
                    if (cached.Length == fileLength && cached.WriteTimeUtc == writeTimeUtc)
                    {
                        cached.LastAccessSeq = ++_cacheAccessSequence;
                        if (cached.Binary is { } index) return index.MapIds();
                        foreach (var entry in cached.Maps)
                        {
                            string leaf = Path.GetFileName(entry.File.Replace('\\', '/'));
                            if (!string.IsNullOrEmpty(leaf))
                                map.TryAdd(leaf, entry.Id);
                        }
                        return map;
                    }
                    Artifacts.Remove(cacheKey);
                }
            }
            if (IsBinary(cacheKey)) return ProgramBinaryCodec.LoadBootIndex(cacheKey).MapIds();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return map;
        }

        // Prefer lightweight sibling map_tiles.json so mounting a script Mod never parses/caches full programs.json.
        if (TryReadMapIdsFromMapTiles(resolvedPrograms, map))
            return map;

        TryReadMapIdsFromProgramsWithoutCaching(resolvedPrograms, jsonPath, map);
        return map;
    }

    private static bool TryReadMapIdsFromMapTiles(string resolvedProgramsPath, Dictionary<string, int> map)
    {
        string progName = Path.GetFileName(resolvedProgramsPath);
        if (!string.Equals(progName, "programs.json", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(progName, "programs.json.br", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string tilesPath = MapTileData.Alongside(resolvedProgramsPath);
        string? resolvedTiles = JsonArtifactIo.ResolvePath(tilesPath);
        if (resolvedTiles == null)
            return false;

        try
        {
            using Stream stream = JsonArtifactIo.OpenReadStream(resolvedTiles);
            using JsonDocument doc = JsonDocument.Parse(stream);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("maps", out JsonElement mapsElem)
                || mapsElem.ValueKind != JsonValueKind.Array)
            {
                return false;
            }

            var parsed = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (JsonElement elem in mapsElem.EnumerateArray())
            {
                if (elem.ValueKind != JsonValueKind.Object)
                    continue;
                if (!elem.TryGetProperty("id", out JsonElement idProp) || !idProp.TryGetInt32(out int id))
                    continue;
                if (!elem.TryGetProperty("file", out JsonElement fileProp) || fileProp.ValueKind != JsonValueKind.String)
                    continue;
                string? rawFile = fileProp.GetString();
                if (string.IsNullOrEmpty(rawFile))
                    continue;
                string leaf = Path.GetFileName(rawFile.Replace('\\', '/'));
                if (!string.IsNullOrEmpty(leaf))
                    parsed.TryAdd(leaf, id);
            }

            if (parsed.Count == 0)
                return false;

            foreach (var kv in parsed)
                map.TryAdd(kv.Key, kv.Value);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
                                   or JsonException or FormatException or InvalidOperationException
                                   or OverflowException or NotSupportedException or ArgumentException)
        {
            return false;
        }
    }

    private static void TryReadMapIdsFromProgramsWithoutCaching(
        string resolvedProgramsPath,
        string originalJsonPath,
        Dictionary<string, int> map)
    {
        try
        {
            var parsed = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            using Stream stream = JsonArtifactIo.OpenReadStream(resolvedProgramsPath);
            var reader = new Utf8StreamJsonReader(stream);
            try
            {
                ReadMapIdsStreaming(ref reader, parsed);
            }
            finally
            {
                reader.Dispose();
            }
            foreach (var kv in parsed)
                map.TryAdd(kv.Key, kv.Value);
        }
        catch (StreamDecompressException ex)
        {
            Console.Error.WriteLine($"[ProgramLoader] failed to decompress {SafeLogFileName(resolvedProgramsPath, "programs.json")}: {ex.InnerException?.GetType().Name ?? nameof(InvalidDataException)}");
        }
        catch (InvalidDataException ex)
        {
            Console.Error.WriteLine($"[ProgramLoader] failed to decompress {SafeLogFileName(resolvedProgramsPath, "programs.json")}: {ex.GetType().Name}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException
                                   or FormatException or InvalidOperationException or KeyNotFoundException
                                   or OverflowException or NotSupportedException or ArgumentException)
        {
            Console.Error.WriteLine($"[ProgramLoader] failed to read {SafeLogFileName(originalJsonPath, "programs.json")}: {ex.GetType().Name}");
        }
    }

    /// <summary>
    /// The binary index provides every title and auto-event gate independently of command bodies.
    /// </summary>
    public static Dictionary<int, Program> PreloadCommonEventsForBoot(string jsonPath, bool forceJson = false)
    {
        ModProgramOverlay? overlay;
        lock (CacheLock) overlay = _modOverlay;
        if (overlay?.CommonEvents != null)
            return new Dictionary<int, Program>(overlay.CommonEvents);
        CachedPrograms? artifact = LoadArtifact(jsonPath, deferNonTitleMaps: true, forceJson: forceJson);
        if (artifact?.Binary is { } index) return PreloadIndexedEvents(index);
        return artifact != null
            ? new Dictionary<int, Program>(artifact.CommonEvents)
            : new Dictionary<int, Program>();
    }

    private static Dictionary<int, Program> PreloadIndexedEvents(ProgramBinaryCodec index)
    {
        var programs = new Dictionary<int, Program>(index.CommonCount);
        var titles = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var header in index.Headers)
        {
            var program = new Program
            {
                Id = header.Id, Title = header.Title,
                RunCondition = header.Trigger, ConditionVariable = header.Variable,
                ConditionOperator = header.Operator, ConditionValue = header.Value
            };
            DeferredPrograms.Add(program, index);
            programs.Add(header.Id, program);
            if (header.Title.Length != 0) titles.TryAdd(header.Title, header.Id);
        }

        // Limit speculative decoding even if an untrusted call graph fans out to every event.
        const int maxBootSlots = 16384;
        const int maxBootEvents = 96;
        int bootSlots = 0;
        var pending = new Queue<int>();
        var scheduled = new HashSet<int>();
        void Schedule(int id)
        {
            if (scheduled.Count < maxBootEvents && programs.ContainsKey(id) && scheduled.Add(id))
                pending.Enqueue(id);
        }

        // The day sentinel runs on the first auto sync. TitleMap event 2 calls 549 before input.
        Schedule(WolfIds.TitleMenu);
        Schedule(38);
        Schedule(549);
        while (bootSlots < maxBootSlots && pending.TryDequeue(out int id))
        {
            var body = index.ReadCommon(id)!.Program;
            programs[id] = body;
            bootSlots += body.Len;
            foreach (var slot in body.Slots)
            {
                if (slot.Opcode == 210 && slot.Params.Length != 0
                    && !Magic.Decode(slot.Params[0]).IsStorage
                    && EventVm.ResolveCallTarget(slot.Params[0], id, relative600: true) is int target)
                    Schedule(target);
                else if (slot.Opcode == 300 && slot.Strings.Length != 0
                         && titles.TryGetValue(slot.Strings[0], out int named))
                    Schedule(named);
            }
        }
        return programs;
    }

    /// <summary>
    /// Materializes deferred gameplay maps in the background so the first save-load or new-game
    /// transition finds SampleMapA.mps already parsed in the shared cache.
    /// </summary>
    public static bool WarmDeferredMaps(string jsonPath)
    {
        var artifact = LoadArtifact(jsonPath);
        if (artifact?.Binary is { } index)
        {
            index.ReadCommon(42);
            index.ReadCommon(14);
            index.ReadMap("Map003.mps");
            index.ReadMap("SampleMapA.mps");
        }
        return artifact != null;
    }

    internal static long CacheGeneration
    {
        get { lock (CacheLock) return _cacheGeneration; }
    }

    public static bool WarmMapById(string jsonPath, int mapId) =>
        WarmMapById(jsonPath, mapId, CacheGeneration);

    internal static bool WarmMapById(string jsonPath, int mapId, long generation)
    {
        if (mapId <= 0 || generation != CacheGeneration) return false;
        if (FindOverlayMap("", mapId) != null) return generation == CacheGeneration;
        try
        {
            var artifact = LoadArtifact(jsonPath, deferNonTitleMaps: true, expectedGeneration: generation);
            if (artifact == null || generation != CacheGeneration) return false;
            if (artifact.Binary is { } index)
                return index.ReadMap("", mapId) != null && generation == CacheGeneration;

            int position = artifact.Maps.FindIndex(map => map.Id == mapId);
            if (position < 0) return false;
            var entry = artifact.Maps[position];
            if (!entry.EventsDeferred || entry.Hydrated != null) return true;

            // Parse into a private list. Readers must see a complete definition and event list together.
            var maps = new List<ParsedMap>(artifact.Maps);
            using var stream = JsonArtifactIo.OpenReadStream(artifact.SourcePath);
            var reader = new Utf8StreamJsonReader(stream);
            try
            {
                HydrateSpecificMapsStreaming(ref reader, artifact.MapsOrdinal, [position], maps);
            }
            finally
            {
                reader.Dispose();
            }
            var target = maps[position];
            if (target.EventsDeferred || target.Id != entry.Id || target.File != entry.File) return false;
            BeforeArtifactPublish?.Invoke(artifact.SourcePath);
            var info = new FileInfo(artifact.SourcePath);
            if (!info.Exists || info.Length != artifact.Length || info.LastWriteTimeUtc != artifact.WriteTimeUtc)
                return false;
            lock (CacheLock)
            {
                if (generation != _cacheGeneration || Artifacts.GetValueOrDefault(artifact.SourcePath) != artifact)
                    return false;
                entry.Hydrated ??= target;
                return true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
                                   or StreamDecompressException or JsonException or FormatException
                                   or InvalidOperationException or OverflowException or NotSupportedException
                                   or ArgumentException or KeyNotFoundException)
        {
            return false;
        }
    }

    private static void ReadMapIdsStreaming(ref Utf8StreamJsonReader reader, Dictionary<string, int> map)
    {
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            throw new JsonException("Expected root JSON object.");

        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName)
                throw new JsonException("Expected property name in programs root object.");
            bool isMaps = reader.ValueTextEquals("maps"u8);
            if (!reader.Read())
                throw new JsonException("Unexpected end of JSON after root property name.");
            if (!isMaps)
            {
                reader.SkipValue();
                continue;
            }
            // Match JsonDocument last-property-wins semantics when "maps" repeats.
            map.Clear();
            if (reader.TokenType != JsonTokenType.StartArray)
            {
                reader.SkipValue();
                continue;
            }

            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            {
                if (reader.TokenType != JsonTokenType.StartObject)
                {
                    reader.SkipValue();
                    continue;
                }
                bool hasId = false;
                int id = 0;
                string? rawFile = null;
                while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
                {
                    if (reader.TokenType != JsonTokenType.PropertyName)
                        throw new JsonException("Expected property name in map entry.");
                    bool isId = reader.ValueTextEquals("id"u8);
                    bool isFile = !isId && reader.ValueTextEquals("file"u8);
                    if (!reader.Read())
                        throw new JsonException("Unexpected end of JSON in map entry.");
                    if (isId)
                    {
                        if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out int parsedId))
                        {
                            id = parsedId;
                            hasId = true;
                        }
                        else
                        {
                            hasId = false;
                            reader.SkipValue();
                        }
                    }
                    else if (isFile)
                    {
                        if (reader.TokenType == JsonTokenType.String)
                        {
                            rawFile = reader.GetString();
                        }
                        else
                        {
                            rawFile = null;
                            reader.SkipValue();
                        }
                    }
                    else
                    {
                        reader.SkipValue();
                    }
                }
                if (reader.TokenType != JsonTokenType.EndObject)
                    throw new JsonException("Unexpected EOF inside map entry.");
                if (hasId && !string.IsNullOrEmpty(rawFile))
                {
                    string leaf = Path.GetFileName(rawFile.Replace('\\', '/'));
                    if (!string.IsNullOrEmpty(leaf))
                        map.TryAdd(leaf, id);
                }
            }
            if (reader.TokenType != JsonTokenType.EndArray)
                throw new JsonException("Unexpected EOF inside maps array.");
        }
        if (reader.TokenType != JsonTokenType.EndObject)
            throw new JsonException("Unexpected EOF inside root object.");
        if (reader.Read())
            throw new JsonException("Unexpected trailing JSON tokens.");
    }

    private static bool IsTitleMapFile(string mapFile)
    {
        if (string.IsNullOrEmpty(mapFile)) return false;
        string leaf = Path.GetFileName(mapFile.Replace('\\', '/'));
        return string.Equals(leaf, "TitleMap.mps", StringComparison.OrdinalIgnoreCase);
    }

    private static bool MapMatches(int entryId, string entryFile, string mapFile, int? mapId)
    {
        if (mapId.HasValue && entryId == mapId.Value)
            return true;
        if (!string.IsNullOrEmpty(mapFile) && !string.IsNullOrEmpty(entryFile))
        {
            string want = mapFile.Replace('\\', '/');
            string have = entryFile.Replace('\\', '/');
            if (string.Equals(have, want, StringComparison.OrdinalIgnoreCase)
                || have.EndsWith("/" + want, StringComparison.OrdinalIgnoreCase)
                || string.Equals(Path.GetFileName(have), Path.GetFileName(want), StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static WolfParsedMap? FindOverlayMap(string mapFile, int? mapId)
    {
        ModProgramOverlay? overlay;
        lock (CacheLock) overlay = _modOverlay;
        if (overlay == null || overlay.Maps.Count == 0)
            return null;
        foreach (var entry in overlay.Maps)
        {
            if (MapMatches(entry.Id, entry.File, mapFile, mapId))
                return entry;
        }
        return null;
    }

    private static ParsedMap? FindMap(CachedPrograms artifact, string mapFile, int? mapId)
    {
        foreach (var entry in artifact.Maps)
        {
            if (MapMatches(entry.Id, entry.File, mapFile, mapId))
                return entry.Hydrated ?? entry;
        }
        return null;
    }
}

/// <summary>
/// Keyed program lookup resolves deferred binary bodies on demand while <c>Values</c>
/// enumeration stays metadata-only for <see cref="AutoEvents"/>.
/// </summary>
public sealed class ProgramDictionary : Dictionary<int, Program>
{
    public new Program this[int key]
    {
        get => ProgramLoader.ResolveProgram(base[key]);
        set => base[key] = value;
    }

    public new bool TryGetValue(int key, [MaybeNullWhen(false)] out Program value)
    {
        if (!base.TryGetValue(key, out value)) return false;
        value = ProgramLoader.ResolveProgram(value);
        return true;
    }
}

/// <summary>
/// Tracks vanilla WolfRPG <c>BasicData/*.dat</c> and <c>MapData/*.mps</c> logical paths
/// backed by the currently loaded <c>game_data/*.json</c> artifacts so <c>&lt;&lt;GET_FILE_EXIST&gt;&gt;</c>
/// resolves base engine data accurately on packaged builds without returning false positives
/// for absent maps, DLC markers, or optional patch flags.
/// </summary>
public sealed class VirtualGameDataIndex
{
    private readonly HashSet<string> _paths = new(StringComparer.OrdinalIgnoreCase);

    public int EntryCount => _paths.Count;

    public void Clear() => _paths.Clear();

    public void RegisterLoadedPrograms(string programsJsonPath, bool hasCommonEvents, IEnumerable<string>? extraMapFiles = null)
    {
        IEnumerable<string>? baseMapFiles = !string.IsNullOrWhiteSpace(programsJsonPath)
            ? ProgramLoader.GetBaseMapIdsByFileName(programsJsonPath).Keys
            : null;
        RegisterLoadedProgramsCore(hasCommonEvents, baseMapFiles, extraMapFiles);
    }

    internal void RegisterLoadedProgramsCore(
        bool hasCommonEvents,
        IEnumerable<string>? baseMapFiles,
        IEnumerable<string>? extraMapFiles)
    {
        if (hasCommonEvents)
        {
            Register("basicdata");
            Register("basicdata/commonevent.dat");
        }

        if (baseMapFiles != null)
        {
            foreach (string mapFile in baseMapFiles)
                RegisterMapFile(mapFile);
        }

        if (extraMapFiles != null)
        {
            foreach (string mapFile in extraMapFiles)
                RegisterMapFile(mapFile);
        }
    }

    public void RegisterLoadedDatabase(GameDatabase? db)
    {
        if (db == null)
            return;

        if (db.HasDataBase)
        {
            Register("basicdata");
            Register("basicdata/database.dat");
        }
        if (db.HasCData)
        {
            Register("basicdata");
            Register("basicdata/cdatabase.dat");
        }
        if (db.HasSysDatabase)
        {
            Register("basicdata");
            Register("basicdata/sysdatabase.dat");
        }
        if (db.HasGameMetadata)
        {
            Register("basicdata");
            Register("basicdata/game.dat");
        }
        if (db.HasMapTreeMetadata)
        {
            Register("basicdata");
            Register("basicdata/maptree.dat");
        }
        if (db.HasTilesetsMetadata)
        {
            Register("basicdata");
            Register("basicdata/tilesetdata.dat");
        }
    }

    public void RegisterLoadedMapTiles(MapTileData? tiles)
    {
        if (tiles == null)
            return;
        if (tiles.Tilesets.Count > 0)
        {
            Register("basicdata");
            Register("basicdata/tilesetdata.dat");
        }
        foreach (MapTileEntry entry in tiles.Maps)
            RegisterMapFile(entry.File);
    }

    public bool Exists(string? rawPath)
    {
        if (_paths.Count == 0 || string.IsNullOrWhiteSpace(rawPath))
            return false;
        if (rawPath.IndexOf('\r') >= 0 || rawPath.IndexOf('\n') >= 0 || rawPath.IndexOf('\0') >= 0)
            return false;
        string s = rawPath.Replace('\\', '/').Trim();
        if (s.StartsWith('/') || s.Contains(':') || Path.IsPathRooted(s))
            return false;

        string[] parts = s.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var segs = new List<string>(parts.Length);
        foreach (string part in parts)
        {
            if (part == ".") continue;
            if (part == "..") return false;
            segs.Add(part);
        }
        if (segs.Count == 0)
            return false;

        if (segs.Count == 1 && segs[0].Equals("data", StringComparison.OrdinalIgnoreCase))
            return true;

        int start = segs[0].Equals("data", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
        if (start >= segs.Count)
            return false;

        string key = start == 0
            ? string.Join('/', segs)
            : string.Join('/', segs.GetRange(start, segs.Count - start));
        return _paths.Contains(key);
    }

    private void RegisterMapFile(string? mapFile)
    {
        if (string.IsNullOrWhiteSpace(mapFile))
            return;
        string leaf = Path.GetFileName(mapFile.Replace('\\', '/')).Trim();
        if (leaf.Length == 0)
            return;
        Register("mapdata");
        Register("mapdata/" + leaf);
    }

    private void Register(string normalizedLogical)
    {
        _paths.Add(normalizedLogical);
    }
}
