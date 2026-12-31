using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;

namespace Lwsmf.Core;

public static partial class ProgramLoader
{
    public const int MaxPagesPerEvent = 1024;
    public const int MaxCachedArtifacts = 4;
    private const int MaxDeferredTitleCaptureBytes = 4 * 1024 * 1024;
    // Shared artifact cache.
    // Stream programs.json(.br) once per canonical path (keyed by size and mtime) via Utf8JsonReader
    // into compact C# dictionaries without materializing a ~50 MB JsonDocument DOM tree.

    internal sealed class ParsedMap
    {
        public int Id;
        public string File = "";
        public MapDefinition Definition = null!;
        public List<Program> Events = new();
        public bool EventsDeferred;
        public volatile ParsedMap? Hydrated;
    }

    private sealed class CachedPrograms
    {
        public long Length;
        public DateTime WriteTimeUtc;
        public Dictionary<int, Program> CommonEvents = new();
        public List<ParsedMap> Maps = new();
        public string SourcePath = "";
        public int MapsOrdinal;
        public ProgramBinaryCodec? Binary;
        public bool HasDeferredMaps;
        public long LastAccessSeq;
    }

    private static readonly Dictionary<string, CachedPrograms> Artifacts =
        new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private sealed class ArtifactLoad(long generation, long length, DateTime writeTimeUtc, bool deferred)
    {
        public readonly long Generation = generation;
        public readonly long Length = length;
        public readonly DateTime WriteTimeUtc = writeTimeUtc;
        public readonly bool Deferred = deferred;
        public readonly TaskCompletionSource<CachedPrograms?> Completion =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private static readonly Dictionary<string, ArtifactLoad> InFlight = new(Artifacts.Comparer);
    private static readonly object CacheLock = new();
    private static long _cacheGeneration;
    private static long _cacheAccessSequence;
    private static ModProgramOverlay? _modOverlay;
    internal static Action<string>? BeforeArtifactPublish { get; set; }

    public static void SetModOverlay(ModProgramOverlay? overlay)
    {
        lock (CacheLock)
        {
            if (ReferenceEquals(_modOverlay, overlay)) return;
            _modOverlay = overlay;
            InvalidateLoadsLocked();
        }
    }

    public static void ClearModOverlay() => SetModOverlay(null);

    public static string ActiveModProfileHash
    {
        get { lock (CacheLock) return _modOverlay?.ProfileHash ?? ""; }
    }

    public static bool Exists(string jsonPath) => ResolveProgramsPath(jsonPath) != null;

    private static bool IsBinary(string path) => path.EndsWith(".lwsbin", StringComparison.OrdinalIgnoreCase);

    private static string? ResolveProgramsPath(string path, bool forceJson = false)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        if (IsBinary(path))
            return !forceJson && RegularFileIo.IsRegularFile(path) ? Path.GetFullPath(path) : null;
        string? json = JsonArtifactIo.ResolvePath(path);
        if (forceJson || !Path.GetFileName(path).Equals("programs.json", StringComparison.OrdinalIgnoreCase))
            return json;
        string binary = Path.ChangeExtension(Path.GetFullPath(path), ".lwsbin");
        if (RegularFileIo.IsRegularFile(binary)
            && (json == null || File.GetLastWriteTimeUtc(binary) >= File.GetLastWriteTimeUtc(json)))
            return binary;
        return json;
    }

    private static CachedPrograms? LoadArtifact(string jsonPath, bool deferNonTitleMaps = false, bool forceJson = false,
        bool acceptDeferredCache = false, long? expectedGeneration = null)
    {
        try
        {
            string? resolved = ResolveProgramsPath(jsonPath, forceJson);
            if (resolved == null) return null;
            string key = Path.GetFullPath(resolved);
            if (IsBinary(key)) deferNonTitleMaps = false;
            var info = new FileInfo(key);
            if (!info.Exists) return null;

            long fileLength = info.Length;
            DateTime writeTimeUtc = info.LastWriteTimeUtc;
            ArtifactLoad load;
            bool join;

            lock (CacheLock)
            {
                if (expectedGeneration.HasValue && expectedGeneration.Value != _cacheGeneration) return null;
                if (Artifacts.TryGetValue(key, out var cached))
                {
                    if (cached.Length == fileLength && cached.WriteTimeUtc == writeTimeUtc)
                    {
                        if (deferNonTitleMaps || acceptDeferredCache || !cached.HasDeferredMaps)
                        {
                            cached.LastAccessSeq = ++_cacheAccessSequence;
                            return cached;
                        }
                    }
                    else
                    {
                        Artifacts.Remove(key);
                    }
                }
                if (InFlight.TryGetValue(key, out var pending)
                    && pending.Generation == _cacheGeneration && pending.Length == fileLength
                    && pending.WriteTimeUtc == writeTimeUtc && (deferNonTitleMaps || !pending.Deferred))
                {
                    load = pending;
                    join = true;
                }
                else
                {
                    load = new ArtifactLoad(_cacheGeneration, fileLength, writeTimeUtc, deferNonTitleMaps);
                    InFlight[key] = load;
                    join = false;
                }
            }

            if (join) return load.Completion.Task.GetAwaiter().GetResult();

            CachedPrograms? parsed = null;
            try
            {
                parsed = ParseArtifactFromDisk(key, jsonPath, fileLength, writeTimeUtc, deferNonTitleMaps);
                if (parsed == null) return null;
                BeforeArtifactPublish?.Invoke(key);
                info.Refresh();
                lock (CacheLock)
                {
                    if (!OwnsLoadLocked(key, load) || !info.Exists
                        || info.Length != load.Length || info.LastWriteTimeUtc != load.WriteTimeUtc)
                        return parsed;
                    if (Artifacts.TryGetValue(key, out CachedPrograms? existing)
                        && existing.Length == fileLength && existing.WriteTimeUtc == writeTimeUtc)
                    {
                        // Only promote deferred maps. The VM already holds the published common programs.
                        if (existing.HasDeferredMaps && !parsed.HasDeferredMaps)
                            parsed.CommonEvents = existing.CommonEvents;
                        else
                            parsed = existing;
                    }
                    EvictArtifactsIfNeededLocked(key);
                    parsed.LastAccessSeq = ++_cacheAccessSequence;
                    Artifacts[key] = parsed;
                }
                return parsed;
            }
            finally
            {
                lock (CacheLock)
                {
                    if (OwnsLoadLocked(key, load)) InFlight.Remove(key);
                }
                load.Completion.TrySetResult(parsed);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException
                                   or FormatException or InvalidOperationException or KeyNotFoundException
                                   or OverflowException or NotSupportedException or ArgumentException)
        {
            Console.Error.WriteLine($"[ProgramLoader] failed to read {SafeLogFileName(jsonPath, "programs.json")}: {ex.GetType().Name}");
            return null;
        }
    }

    private static bool OwnsLoadLocked(string key, ArtifactLoad load) =>
        load.Generation == _cacheGeneration && InFlight.GetValueOrDefault(key) == load;

    private static void InvalidateLoadsLocked()
    {
        _cacheGeneration++;
        InFlight.Clear();
    }

    private static CachedPrograms? ParseArtifactFromDisk(
        string key,
        string jsonPath,
        long fileLength,
        DateTime writeTimeUtc,
        bool deferNonTitleMaps)
    {
        if (IsBinary(key))
        {
            return new CachedPrograms
            {
                Length = fileLength, WriteTimeUtc = writeTimeUtc,
                Binary = ProgramBinaryCodec.LoadBootIndex(key)
            };
        }
        var commonEvents = new Dictionary<int, Program>(512);
        var maps = new List<ParsedMap>(16);
        int finalMapsOrdinal = -1;
        try
        {
            using Stream stream = JsonArtifactIo.OpenReadStream(key);
            var reader = new Utf8StreamJsonReader(stream);
            try
            {
                ParseRootStreaming(ref reader, commonEvents, maps, deferNonTitleMaps, out finalMapsOrdinal);
            }
            finally
            {
                reader.Dispose();
            }

            if (deferNonTitleMaps && finalMapsOrdinal >= 0)
            {
                HashSet<int>? deferredTitleIndices = null;
                for (int i = 0; i < maps.Count; i++)
                {
                    if (maps[i].EventsDeferred && IsTitleMapFile(maps[i].File))
                    {
                        deferredTitleIndices ??= new HashSet<int>();
                        deferredTitleIndices.Add(i);
                    }
                }

                // Only re-open when a TitleMap.mps events array preceded "file" and exceeded the inline capture cap.
                if (deferredTitleIndices != null)
                {
                    using Stream hydrateStream = JsonArtifactIo.OpenReadStream(key);
                    var hydrateReader = new Utf8StreamJsonReader(hydrateStream);
                    try
                    {
                        HydrateSpecificMapsStreaming(ref hydrateReader, finalMapsOrdinal, deferredTitleIndices, maps);
                    }
                    finally
                    {
                        hydrateReader.Dispose();
                    }
                }
            }
        }
        catch (StreamDecompressException ex)
        {
            Console.Error.WriteLine($"[ProgramLoader] failed to decompress {SafeLogFileName(key, "programs.json")}: {ex.InnerException?.GetType().Name ?? nameof(InvalidDataException)}");
            return null;
        }

        bool hasDeferredMaps = false;
        for (int i = 0; i < maps.Count; i++)
        {
            if (maps[i].EventsDeferred)
            {
                hasDeferredMaps = true;
                break;
            }
        }

        return new CachedPrograms
        {
            Length = fileLength,
            WriteTimeUtc = writeTimeUtc,
            CommonEvents = commonEvents,
            Maps = maps,
            SourcePath = key,
            MapsOrdinal = finalMapsOrdinal,
            HasDeferredMaps = hasDeferredMaps
        };
    }

    private static string SafeLogFileName(string? path, string fallback)
    {
        if (string.IsNullOrWhiteSpace(path))
            return fallback;
        string name = Path.GetFileName(path);
        return string.IsNullOrEmpty(name) ? fallback : name;
    }

    /// <summary>Number of parsed artifacts currently held (tests assert the cache is shared).</summary>
    public static int CachedArtifactCount
    {
        get { lock (CacheLock) return Artifacts.Count; }
    }

    /// <summary>Forget parsed artifacts (tests that rewrite programs.json in place).</summary>
    public static void ClearCache()
    {
        lock (CacheLock)
        {
            Artifacts.Clear();
            InvalidateLoadsLocked();
            _cacheAccessSequence = 0;
        }
    }

    private static void EvictArtifactsIfNeededLocked(string incomingKey)
    {
        while (Artifacts.Count >= MaxCachedArtifacts && !Artifacts.ContainsKey(incomingKey))
        {
            string? oldestKey = null;
            long oldestSeq = long.MaxValue;
            foreach (var kv in Artifacts)
            {
                if (kv.Value.LastAccessSeq < oldestSeq)
                {
                    oldestSeq = kv.Value.LastAccessSeq;
                    oldestKey = kv.Key;
                }
            }
            if (oldestKey == null)
                break;
            Artifacts.Remove(oldestKey);
        }
    }

    public static Slot ParseSlot(ref JsonElement elem)
    {
        int op = elem.GetProperty("op").GetInt32();
        int depth = elem.TryGetProperty("branch_depth", out var dProp) ? dProp.GetInt32() : 0;

        int[] parameters = Array.Empty<int>();
        if (elem.TryGetProperty("params", out var pElem) && pElem.ValueKind == JsonValueKind.Array)
        {
            parameters = new int[pElem.GetArrayLength()];
            int idx = 0;
            foreach (var p in pElem.EnumerateArray())
            {
                parameters[idx++] = ReadInt32(p);
            }
        }

        string[] strings = Array.Empty<string>();
        if (elem.TryGetProperty("strings", out var strElem) && strElem.ValueKind == JsonValueKind.Array)
        {
            strings = new string[strElem.GetArrayLength()];
            int idx = 0;
            foreach (var str in strElem.EnumerateArray())
            {
                strings[idx++] = str.GetString() ?? "";
            }
        }

        MoveRouteData? moveRoute = null;
        if (elem.TryGetProperty("move_route", out var routeElem) && routeElem.ValueKind == JsonValueKind.Object)
        {
            moveRoute = ParseMoveRoute(routeElem);
        }

        return new Slot
        {
            Opcode = op,
            Params = parameters,
            Strings = strings,
            BranchDepth = depth,
            MoveRoute = moveRoute
        };
    }

    /// <summary>
    /// Parse the WolfTL move-route tail carried by opcode 201. Command arguments are
    /// kept split the way the container stores them (u32 then u8); the interpreter
    /// only hands the whole route to the host.
    /// </summary>
    private static MoveRouteData ParseMoveRoute(JsonElement elem)
    {
        var commands = new List<RouteCommand>();
        if (elem.TryGetProperty("commands", out var cmdElem) && cmdElem.ValueKind == JsonValueKind.Array)
        {
            foreach (var c in cmdElem.EnumerateArray())
            {
                var u32 = new List<int>();
                if (c.TryGetProperty("u32_args", out var u32Elem) && u32Elem.ValueKind == JsonValueKind.Array)
                {
                    foreach (var value in u32Elem.EnumerateArray()) u32.Add(ReadInt32(value));
                }
                var u8 = new List<int>();
                if (c.TryGetProperty("u8_args", out var u8Elem) && u8Elem.ValueKind == JsonValueKind.Array)
                {
                    foreach (var value in u8Elem.EnumerateArray()) u8.Add(ReadInt32(value));
                }
                commands.Add(new RouteCommand
                {
                    Kind = c.TryGetProperty("kind", out var kindElem) ? ReadInt32(kindElem) : 0,
                    U32Args = u32.ToArray(),
                    U8Args = u8.ToArray()
                });
            }
        }

        return new MoveRouteData
        {
            AnimationFrequency = ReadRouteInt(elem, "animation_frequency"),
            BehaviorOptions = ReadRouteInt(elem, "behavior_options"),
            MoveFrequency = ReadRouteInt(elem, "move_frequency"),
            MoveRouteMode = ReadRouteInt(elem, "move_route_mode"),
            MoveSpeed = ReadRouteInt(elem, "move_speed"),
            RouteOptions = ReadRouteInt(elem, "route_options"),
            Commands = commands
        };
    }

    private static int ReadRouteInt(JsonElement elem, string name)
    {
        return elem.TryGetProperty(name, out var value) ? ReadInt32(value) : 0;
    }

    /// <summary>
    /// Reads one operand. The artifact stores operands as raw u32 bit patterns, so values
    /// above int.MaxValue (NO_RETURN_VALUE = 0xFFFFFFFF, magic with the high bit set) only
    /// fit after an unchecked narrowing read.
    /// </summary>
    private static int ReadInt32(JsonElement elem)
    {
        if (elem.ValueKind != JsonValueKind.Number) return 0;
        if (elem.TryGetInt32(out int v)) return v;
        if (elem.TryGetInt64(out long l)) return unchecked((int)l);
        return unchecked((int)(long)elem.GetDouble());
    }

    public static Program ParseProgram(ref JsonElement elem)
    {
        int id = elem.GetProperty("id").GetInt32();
        string title = elem.TryGetProperty("title", out var titleProp) ? titleProp.GetString() ?? "" : "";
        uint retValId = elem.TryGetProperty("return_value_id", out var retProp) ? retProp.GetUInt32() : Program.NoReturnValue;
        int selfBase = elem.TryGetProperty("self_base", out var selfProp) ? selfProp.GetInt32() : Program.CommonSelfBase;

        var slots = new List<Slot>();
        if (elem.TryGetProperty("slots", out var slotsElem) && slotsElem.ValueKind == JsonValueKind.Array)
        {
            foreach (var s in slotsElem.EnumerateArray())
            {
                var localSlot = s;
                slots.Add(ParseSlot(ref localSlot));
            }
        }

        var prog = Program.FromSlots(id, title, slots);
        prog.ReturnValueId = retValId;
        prog.SelfBase = selfBase;
        if (elem.TryGetProperty("run_condition_op_var_val", out var condition)
            && condition.ValueKind == JsonValueKind.Array
            && condition.GetArrayLength() >= 4)
        {
            prog.RunCondition = ReadInt32(condition[0]);
            prog.ConditionOperator = ReadInt32(condition[1]);
            prog.ConditionVariable = ReadInt32(condition[2]);
            prog.ConditionValue = ReadInt32(condition[3]);
        }
        return prog;
    }


    /// <summary>Parse every event page of one map out of the programs artifact.</summary>
    /// <remarks>
    /// Map programs are not registered in the common-event set: the original runs a map
    /// page as its own coroutine (an Instance owns its Program), and event ids in a map
    /// collide with common-event ids.
    /// </remarks>
    public static List<Program> LoadMapEvents(string jsonPath, string mapFile, int? mapId = null, bool forceJson = false)
    {
        WolfParsedMap? modMap = FindOverlayMap(mapFile, mapId);
        if (modMap != null)
            return new List<Program>(modMap.Events);
        var entry = LoadBaseMap(jsonPath, mapFile, mapId, forceJson);
        return entry != null ? new List<Program>(entry.Events) : new List<Program>();
    }

    /// <summary>
    /// Load a whole map with its event pages (trigger, conditions, program). Mirrors the
    /// page grouping converter/parse/mps.py:302-348 performs: every page of an event is a
    /// separate entry in the artifact and is regrouped here by event id.
    /// </summary>
    public static MapDefinition? LoadMap(string jsonPath, string mapFile, int? mapId = null, bool forceJson = false)
    {
        WolfParsedMap? modMap = FindOverlayMap(mapFile, mapId);
        if (modMap != null)
            return modMap.Definition;
        return LoadBaseMap(jsonPath, mapFile, mapId, forceJson)?.Definition;
    }

    private static ParsedMap? LoadBaseMap(string jsonPath, string mapFile, int? mapId, bool forceJson)
    {
        var artifact = LoadArtifact(jsonPath, IsTitleMapFile(mapFile), forceJson, acceptDeferredCache: true);
        if (artifact == null) return null;
        if (artifact.Binary is { } index) return index.ReadMap(mapFile, mapId);
        var entry = FindMap(artifact, mapFile, mapId);
        if (entry != null && entry.EventsDeferred)
        {
            artifact = LoadArtifact(jsonPath, forceJson: forceJson);
            if (artifact == null) return null;
            entry = FindMap(artifact, mapFile, mapId);
        }
        return entry;
    }

    /// <summary>First page of one map event, or null.</summary>
    public static Program? LoadMapEvent(string jsonPath, string mapFile, int eventId, bool forceJson = false)
    {
        foreach (var prog in LoadMapEvents(jsonPath, mapFile, forceJson: forceJson))
        {
            if (prog.Id == eventId) return prog;
        }
        return null;
    }

    public static Dictionary<int, Program> LoadCommonEvents(string jsonPath, bool forceJson = false)
    {
        ModProgramOverlay? overlay;
        lock (CacheLock) overlay = _modOverlay;
        if (overlay?.CommonEvents != null)
            return new Dictionary<int, Program>(overlay.CommonEvents);
        var artifact = LoadArtifact(jsonPath, forceJson: forceJson);
        if (artifact == null) return new Dictionary<int, Program>();
        if (artifact.Binary is { } index) return index.LoadAllCommonEvents();
        return new Dictionary<int, Program>(artifact.CommonEvents);
    }

    public static Program? LoadSingleCommonEvent(string jsonPath, int targetId, bool forceJson = false)
    {
        ModProgramOverlay? overlay;
        lock (CacheLock) overlay = _modOverlay;
        if (overlay?.CommonEvents != null)
            return overlay.CommonEvents.TryGetValue(targetId, out var modProg) ? modProg : null;
        var artifact = LoadArtifact(jsonPath, forceJson: forceJson);
        if (artifact == null) return null;
        if (artifact.Binary is { } index) return index.ReadCommon(targetId)?.Program;
        return artifact.CommonEvents.TryGetValue(targetId, out var prog) ? prog : null;
    }
}
