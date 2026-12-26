using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;

namespace Lwsmf.Core;

public static class ProgramLoader
{
    public const int MaxPagesPerEvent = 1024;
    public const int MaxCachedArtifacts = 4;
    private const int MaxDeferredTitleCaptureBytes = 4 * 1024 * 1024;
    // Shared artifact cache.
    // Stream programs.json(.br) once per canonical path (keyed by size and mtime) via Utf8JsonReader
    // into compact C# dictionaries without materializing a ~50 MB JsonDocument DOM tree.

    private sealed class ParsedMap
    {
        public int Id;
        public string File = "";
        public MapDefinition Definition = null!;
        public List<Program> Events = new();
        public bool EventsDeferred;
    }

    private sealed class CachedPrograms
    {
        public long Length;
        public DateTime WriteTimeUtc;
        public Dictionary<int, Program> CommonEvents = new();
        public List<ParsedMap> Maps = new();
        public bool HasDeferredMaps;
        public long LastAccessSeq;
    }

    private static readonly Dictionary<string, CachedPrograms> Artifacts =
        new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private static readonly Dictionary<string, Task<CachedPrograms?>> InFlightFullLoads =
        new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private static readonly object CacheLock = new();
    private static long _cacheAccessSequence;
    private static ModProgramOverlay? _modOverlay;

    public static void SetModOverlay(ModProgramOverlay? overlay)
    {
        lock (CacheLock) _modOverlay = overlay;
    }

    public static void ClearModOverlay()
    {
        lock (CacheLock) _modOverlay = null;
    }

    public static string ActiveModProfileHash
    {
        get { lock (CacheLock) return _modOverlay?.ProfileHash ?? ""; }
    }

    public static Dictionary<string, int> GetBaseMapIdsByFileName(string jsonPath)
    {
        var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        string? resolvedPrograms = JsonArtifactIo.ResolvePath(jsonPath);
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

    public static bool Exists(string jsonPath) => JsonArtifactIo.ResolvePath(jsonPath) != null;

    /// <summary>
    /// Fast cold-boot preload: parses common events and TitleMap.mps immediately while deferring
    /// event materialization for gameplay maps until idle warmup or first map entry.
    /// </summary>
    public static Dictionary<int, Program> PreloadCommonEventsForBoot(string jsonPath)
    {
        ModProgramOverlay? overlay;
        lock (CacheLock) overlay = _modOverlay;
        if (overlay?.CommonEvents != null)
            return new Dictionary<int, Program>(overlay.CommonEvents);
        CachedPrograms? artifact = LoadArtifact(jsonPath, deferNonTitleMaps: true);
        return artifact != null
            ? new Dictionary<int, Program>(artifact.CommonEvents)
            : new Dictionary<int, Program>();
    }

    /// <summary>
    /// Materializes deferred gameplay maps in the background so the first save-load or new-game
    /// transition finds SampleMapA.mps already parsed in the shared cache.
    /// </summary>
    public static bool WarmDeferredMaps(string jsonPath)
    {
        string? resolved = JsonArtifactIo.ResolvePath(jsonPath);
        if (resolved == null) return false;
        string key = Path.GetFullPath(resolved);
        lock (CacheLock)
        {
            if (Artifacts.TryGetValue(key, out CachedPrograms? cached) && !cached.HasDeferredMaps)
            {
                cached.LastAccessSeq = ++_cacheAccessSequence;
                return true;
            }
        }
        return LoadArtifact(jsonPath, deferNonTitleMaps: false) != null;
    }

    private static CachedPrograms? LoadArtifact(string jsonPath, bool deferNonTitleMaps = false)
    {
        try
        {
            string? resolved = JsonArtifactIo.ResolvePath(jsonPath);
            if (resolved == null) return null;
            string key = Path.GetFullPath(resolved);
            var info = new FileInfo(key);
            if (!info.Exists) return null;

            long fileLength = info.Length;
            DateTime writeTimeUtc = info.LastWriteTimeUtc;
            Task<CachedPrograms?>? sharedTask = null;
            TaskCompletionSource<CachedPrograms?>? ownedTcs = null;

            lock (CacheLock)
            {
                if (Artifacts.TryGetValue(key, out var cached))
                {
                    if (cached.Length == fileLength && cached.WriteTimeUtc == writeTimeUtc)
                    {
                        if (deferNonTitleMaps || !cached.HasDeferredMaps)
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
                if (!deferNonTitleMaps)
                {
                    if (InFlightFullLoads.TryGetValue(key, out sharedTask))
                    {
                        // Join the single in-flight full parse instead of decompressing programs.json twice.
                    }
                    else
                    {
                        ownedTcs = new TaskCompletionSource<CachedPrograms?>(TaskCreationOptions.RunContinuationsAsynchronously);
                        InFlightFullLoads[key] = ownedTcs.Task;
                    }
                }
            }

            if (sharedTask != null)
            {
                return sharedTask.GetAwaiter().GetResult();
            }

            try
            {
                CachedPrograms? parsed = ParseArtifactFromDisk(key, jsonPath, fileLength, writeTimeUtc, deferNonTitleMaps);
                if (parsed != null)
                {
                    lock (CacheLock)
                    {
                        // Never downgrade a fully materialized cache entry back to a deferred-maps entry.
                        if (!Artifacts.TryGetValue(key, out CachedPrograms? existing)
                            || existing.Length != fileLength
                            || existing.WriteTimeUtc != writeTimeUtc
                            || existing.HasDeferredMaps
                            || !parsed.HasDeferredMaps)
                        {
                            EvictArtifactsIfNeededLocked(key);
                            parsed.LastAccessSeq = ++_cacheAccessSequence;
                            Artifacts[key] = parsed;
                        }
                        else
                        {
                            existing.LastAccessSeq = ++_cacheAccessSequence;
                            parsed = existing;
                        }
                    }
                }
                ownedTcs?.TrySetResult(parsed);
                return parsed;
            }
            catch
            {
                ownedTcs?.TrySetResult(null);
                throw;
            }
            finally
            {
                if (ownedTcs != null)
                {
                    lock (CacheLock)
                    {
                        if (InFlightFullLoads.TryGetValue(key, out Task<CachedPrograms?>? current)
                            && ReferenceEquals(current, ownedTcs.Task))
                        {
                            InFlightFullLoads.Remove(key);
                        }
                    }
                }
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

    private static CachedPrograms? ParseArtifactFromDisk(
        string key,
        string jsonPath,
        long fileLength,
        DateTime writeTimeUtc,
        bool deferNonTitleMaps)
    {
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
            HasDeferredMaps = hasDeferredMaps
        };
    }

    private sealed class StreamDecompressException : Exception
    {
        public StreamDecompressException(InvalidDataException inner) : base(inner.Message, inner) { }
    }

    private sealed class StreamingParseScratch : IDisposable
    {
        public readonly List<int> Params = new(16);
        public readonly List<string> Strings = new(8);
        public readonly List<int> U32Args = new(8);
        public readonly List<int> U8Args = new(8);
        public readonly List<int> RunCondition = new(4);
        public readonly MemoryStream CapturedEvents = new();

        public void Dispose() => CapturedEvents.Dispose();
    }

    private ref struct Utf8StreamJsonReader
    {
        private const int InitialBufferSize = 128 * 1024;
        private const int MaxBufferSize = 32 * 1024 * 1024;

        private readonly Stream _stream;
        private byte[] _buffer;
        private int _validLength;
        private bool _isFinalBlock;
        private bool _hasInitialized;
        private Utf8JsonReader _reader;

        public Utf8StreamJsonReader(Stream stream)
        {
            _stream = stream;
            _buffer = ArrayPool<byte>.Shared.Rent(InitialBufferSize);
            _validLength = 0;
            _isFinalBlock = false;
            _hasInitialized = false;
            _reader = default;
        }

        public void Dispose()
        {
            byte[] buf = _buffer;
            _buffer = Array.Empty<byte>();
            if (buf.Length > 0)
                ArrayPool<byte>.Shared.Return(buf);
        }

        public JsonTokenType TokenType => _reader.TokenType;
        public bool ValueTextEquals(ReadOnlySpan<byte> utf8Text) => _reader.ValueTextEquals(utf8Text);
        public string? GetString() => _reader.GetString();
        public bool TryGetInt32(out int value) => _reader.TryGetInt32(out value);
        public bool TryGetUInt32(out uint value) => _reader.TryGetUInt32(out value);
        public bool TryGetInt64(out long value) => _reader.TryGetInt64(out value);
        public double GetDouble() => _reader.GetDouble();

        public bool Read()
        {
            if (!_hasInitialized)
                InitializeFirstChunk();
            while (!_reader.Read())
            {
                if (_isFinalBlock)
                    return false;
                Refill();
            }
            return true;
        }

        public void SkipValue()
        {
            if (_reader.TokenType != JsonTokenType.StartObject && _reader.TokenType != JsonTokenType.StartArray)
                return;
            int depth = 1;
            while (depth > 0)
            {
                if (!Read())
                    throw new JsonException("Unexpected end of JSON while skipping value.");
                if (_reader.TokenType == JsonTokenType.StartObject || _reader.TokenType == JsonTokenType.StartArray)
                    depth++;
                else if (_reader.TokenType == JsonTokenType.EndObject || _reader.TokenType == JsonTokenType.EndArray)
                    depth--;
            }
        }

        public bool TrySkipAndCaptureValue(MemoryStream target, int maxBytes)
        {
            target.SetLength(0);
            if (_reader.TokenType != JsonTokenType.StartObject && _reader.TokenType != JsonTokenType.StartArray)
                return false;

            int start = checked((int)_reader.TokenStartIndex);
            bool capturing = true;
            int depth = 1;
            while (depth > 0)
            {
                if (!_hasInitialized)
                    InitializeFirstChunk();
                while (!_reader.Read())
                {
                    if (_isFinalBlock)
                        throw new JsonException("Unexpected end of JSON while skipping value.");
                    if (capturing)
                    {
                        int consumed = checked((int)_reader.BytesConsumed);
                        int len = consumed - start;
                        if (len > 0)
                        {
                            if (target.Length + len > maxBytes)
                            {
                                capturing = false;
                                target.SetLength(0);
                            }
                            else
                            {
                                target.Write(_buffer, start, len);
                            }
                        }
                    }
                    Refill();
                    start = 0;
                }
                if (_reader.TokenType == JsonTokenType.StartObject || _reader.TokenType == JsonTokenType.StartArray)
                    depth++;
                else if (_reader.TokenType == JsonTokenType.EndObject || _reader.TokenType == JsonTokenType.EndArray)
                    depth--;
            }

            if (capturing)
            {
                int end = checked((int)_reader.BytesConsumed);
                int len = end - start;
                if (len > 0)
                {
                    if (target.Length + len > maxBytes)
                    {
                        capturing = false;
                        target.SetLength(0);
                    }
                    else
                    {
                        target.Write(_buffer, start, len);
                    }
                }
            }
            return capturing;
        }

        private void InitializeFirstChunk()
        {
            _hasInitialized = true;
            FillBuffer();
            if (_validLength >= 3 && _buffer[0] == 0xEF && _buffer[1] == 0xBB && _buffer[2] == 0xBF)
            {
                int remaining = _validLength - 3;
                if (remaining > 0)
                    Buffer.BlockCopy(_buffer, 3, _buffer, 0, remaining);
                _validLength = remaining;
                if (!_isFinalBlock)
                    FillBuffer();
            }
            _reader = new Utf8JsonReader(
                _buffer.AsSpan(0, _validLength),
                _isFinalBlock,
                new JsonReaderState(new JsonReaderOptions { MaxDepth = 64 }));
        }

        private void Refill()
        {
            int consumed = checked((int)_reader.BytesConsumed);
            int leftover = _validLength - consumed;
            JsonReaderState state = _reader.CurrentState;
            if (leftover > 0 && consumed > 0)
                Buffer.BlockCopy(_buffer, consumed, _buffer, 0, leftover);
            _validLength = leftover;

            if (_validLength == _buffer.Length)
            {
                if (_buffer.Length >= MaxBufferSize)
                    throw new JsonException("JSON token exceeds streaming buffer limit.");
                int nextSize = Math.Min(_buffer.Length * 2, MaxBufferSize);
                byte[] bigger = ArrayPool<byte>.Shared.Rent(nextSize);
                Buffer.BlockCopy(_buffer, 0, bigger, 0, _validLength);
                ArrayPool<byte>.Shared.Return(_buffer);
                _buffer = bigger;
            }

            FillBuffer();
            _reader = new Utf8JsonReader(_buffer.AsSpan(0, _validLength), _isFinalBlock, state);
        }

        private void FillBuffer()
        {
            while (_validLength < _buffer.Length)
            {
                int read;
                try
                {
                    read = _stream.Read(_buffer, _validLength, _buffer.Length - _validLength);
                }
                catch (InvalidDataException ex)
                {
                    throw new StreamDecompressException(ex);
                }
                if (read == 0)
                {
                    _isFinalBlock = true;
                    break;
                }
                _validLength += read;
            }
        }
    }

    private static int ReadInt32Streaming(ref Utf8StreamJsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.Number)
        {
            reader.SkipValue();
            return 0;
        }
        if (reader.TryGetInt32(out int v)) return v;
        if (reader.TryGetInt64(out long l)) return unchecked((int)l);
        return unchecked((int)(long)reader.GetDouble());
    }

    private static int ReadStrictInt32Streaming(ref Utf8StreamJsonReader reader, string fieldName)
    {
        if (reader.TokenType != JsonTokenType.Number || !reader.TryGetInt32(out int value))
            throw new FormatException($"Expected Int32 JSON number for '{fieldName}', got {reader.TokenType}.");
        return value;
    }

    private static uint ReadStrictUInt32Streaming(ref Utf8StreamJsonReader reader, string fieldName)
    {
        if (reader.TokenType != JsonTokenType.Number || !reader.TryGetUInt32(out uint value))
            throw new FormatException($"Expected UInt32 JSON number for '{fieldName}', got {reader.TokenType}.");
        return value;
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

    private static void ParseRootStreaming(
        ref Utf8StreamJsonReader reader,
        Dictionary<int, Program> commonEvents,
        List<ParsedMap> maps,
        bool deferNonTitleMaps,
        out int finalMapsOrdinal)
    {
        finalMapsOrdinal = -1;
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            throw new JsonException("Expected root JSON object.");

        int mapsOccurrence = -1;
        using var scratch = new StreamingParseScratch();
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName)
                throw new JsonException("Expected property name in root object.");
            bool isCommonEvents = reader.ValueTextEquals("common_events"u8);
            bool isMaps = !isCommonEvents && reader.ValueTextEquals("maps"u8);
            if (!reader.Read())
                throw new JsonException("Unexpected end of JSON after root property name.");

            if (isCommonEvents)
            {
                commonEvents.Clear();
                if (reader.TokenType == JsonTokenType.StartArray)
                {
                    while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                    {
                        Program prog = ParseProgramStreaming(ref reader, scratch);
                        commonEvents[prog.Id] = prog;
                    }
                    if (reader.TokenType != JsonTokenType.EndArray)
                        throw new JsonException("Unexpected EOF inside common_events array.");
                }
                else
                {
                    reader.SkipValue();
                }
            }
            else if (isMaps)
            {
                mapsOccurrence++;
                finalMapsOrdinal = mapsOccurrence;
                maps.Clear();
                if (reader.TokenType == JsonTokenType.StartArray)
                {
                    while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                    {
                        maps.Add(ParseMapEntryStreaming(ref reader, scratch, deferNonTitleMaps));
                    }
                    if (reader.TokenType != JsonTokenType.EndArray)
                        throw new JsonException("Unexpected EOF inside maps array.");
                }
                else
                {
                    reader.SkipValue();
                }
            }
            else
            {
                reader.SkipValue();
            }
        }

        if (reader.TokenType != JsonTokenType.EndObject)
            throw new JsonException("Unexpected EOF inside root object.");
        if (reader.Read())
            throw new JsonException("Unexpected trailing JSON tokens.");
    }

    private static void HydrateSpecificMapsStreaming(
        ref Utf8StreamJsonReader reader,
        int targetMapsOrdinal,
        HashSet<int> targetMapIndices,
        List<ParsedMap> maps)
    {
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            throw new JsonException("Expected root JSON object.");

        int mapsOccurrence = -1;
        using var scratch = new StreamingParseScratch();
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName)
                throw new JsonException("Expected property name in root object.");
            bool isMaps = reader.ValueTextEquals("maps"u8);
            if (!reader.Read())
                throw new JsonException("Unexpected end of JSON after root property name.");

            if (!isMaps)
            {
                reader.SkipValue();
                continue;
            }

            mapsOccurrence++;
            if (mapsOccurrence != targetMapsOrdinal || reader.TokenType != JsonTokenType.StartArray)
            {
                reader.SkipValue();
                continue;
            }

            int mapIndex = 0;
            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            {
                if (targetMapIndices.Contains(mapIndex) && mapIndex < maps.Count)
                    maps[mapIndex] = ParseMapEntryStreaming(ref reader, scratch, deferNonTitleMaps: false);
                else
                    reader.SkipValue();
                mapIndex++;
            }
            if (reader.TokenType != JsonTokenType.EndArray)
                throw new JsonException("Unexpected EOF inside maps array.");
        }

        if (reader.TokenType != JsonTokenType.EndObject)
            throw new JsonException("Unexpected EOF inside root object.");
        if (reader.Read())
            throw new JsonException("Unexpected trailing JSON tokens.");
    }

    private static Slot ParseSlotStreaming(ref Utf8StreamJsonReader reader, StreamingParseScratch scratch)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
            throw new InvalidOperationException("Expected slot JSON object.");

        bool hasOp = false;
        int op = 0;
        int depth = 0;
        int[] parameters = Array.Empty<int>();
        string[] strings = Array.Empty<string>();
        MoveRouteData? moveRoute = null;

        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName)
                throw new JsonException("Expected property name in slot object.");

            if (reader.ValueTextEquals("op"u8))
            {
                if (!reader.Read()) throw new JsonException("Unexpected EOF in slot.op.");
                op = ReadStrictInt32Streaming(ref reader, "slot.op");
                hasOp = true;
            }
            else if (reader.ValueTextEquals("branch_depth"u8))
            {
                if (!reader.Read()) throw new JsonException("Unexpected EOF in slot.branch_depth.");
                depth = ReadStrictInt32Streaming(ref reader, "slot.branch_depth");
            }
            else if (reader.ValueTextEquals("params"u8))
            {
                if (!reader.Read()) throw new JsonException("Unexpected EOF in slot.params.");
                if (reader.TokenType == JsonTokenType.StartArray)
                {
                    scratch.Params.Clear();
                    while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                        scratch.Params.Add(ReadInt32Streaming(ref reader));
                    parameters = scratch.Params.Count == 0 ? Array.Empty<int>() : scratch.Params.ToArray();
                }
                else
                {
                    reader.SkipValue();
                }
            }
            else if (reader.ValueTextEquals("strings"u8))
            {
                if (!reader.Read()) throw new JsonException("Unexpected EOF in slot.strings.");
                if (reader.TokenType == JsonTokenType.StartArray)
                {
                    scratch.Strings.Clear();
                    while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                        scratch.Strings.Add(reader.GetString() ?? "");
                    strings = scratch.Strings.Count == 0 ? Array.Empty<string>() : scratch.Strings.ToArray();
                }
                else
                {
                    reader.SkipValue();
                }
            }
            else if (reader.ValueTextEquals("move_route"u8))
            {
                if (!reader.Read()) throw new JsonException("Unexpected EOF in slot.move_route.");
                if (reader.TokenType == JsonTokenType.StartObject)
                    moveRoute = ParseMoveRouteStreaming(ref reader, scratch);
                else
                    reader.SkipValue();
            }
            else
            {
                if (!reader.Read()) throw new JsonException("Unexpected EOF in slot.");
                reader.SkipValue();
            }
        }

        if (!hasOp)
            throw new KeyNotFoundException("Slot missing required 'op' property.");

        return new Slot
        {
            Opcode = op,
            Params = parameters,
            Strings = strings,
            BranchDepth = depth,
            MoveRoute = moveRoute
        };
    }

    private static MoveRouteData ParseMoveRouteStreaming(ref Utf8StreamJsonReader reader, StreamingParseScratch scratch)
    {
        int animationFrequency = 0;
        int behaviorOptions = 0;
        int moveFrequency = 0;
        int moveRouteMode = 0;
        int moveSpeed = 0;
        int routeOptions = 0;
        var commands = new List<RouteCommand>();

        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName)
                throw new JsonException("Expected property name in move_route.");

            if (reader.ValueTextEquals("commands"u8))
            {
                if (!reader.Read()) throw new JsonException("Unexpected EOF in move_route.commands.");
                if (reader.TokenType == JsonTokenType.StartArray)
                {
                    while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                    {
                        if (reader.TokenType != JsonTokenType.StartObject)
                            throw new InvalidOperationException("Expected route command object.");
                        int kind = 0;
                        int[] u32Args = Array.Empty<int>();
                        int[] u8Args = Array.Empty<int>();
                        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
                        {
                            if (reader.TokenType != JsonTokenType.PropertyName)
                                throw new JsonException("Expected property name in route command.");
                            if (reader.ValueTextEquals("kind"u8))
                            {
                                if (!reader.Read()) throw new JsonException("Unexpected EOF in command.kind.");
                                kind = ReadInt32Streaming(ref reader);
                            }
                            else if (reader.ValueTextEquals("u32_args"u8))
                            {
                                if (!reader.Read()) throw new JsonException("Unexpected EOF in command.u32_args.");
                                if (reader.TokenType == JsonTokenType.StartArray)
                                {
                                    scratch.U32Args.Clear();
                                    while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                                        scratch.U32Args.Add(ReadInt32Streaming(ref reader));
                                    u32Args = scratch.U32Args.Count == 0 ? Array.Empty<int>() : scratch.U32Args.ToArray();
                                }
                                else
                                {
                                    reader.SkipValue();
                                }
                            }
                            else if (reader.ValueTextEquals("u8_args"u8))
                            {
                                if (!reader.Read()) throw new JsonException("Unexpected EOF in command.u8_args.");
                                if (reader.TokenType == JsonTokenType.StartArray)
                                {
                                    scratch.U8Args.Clear();
                                    while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                                        scratch.U8Args.Add(ReadInt32Streaming(ref reader));
                                    u8Args = scratch.U8Args.Count == 0 ? Array.Empty<int>() : scratch.U8Args.ToArray();
                                }
                                else
                                {
                                    reader.SkipValue();
                                }
                            }
                            else
                            {
                                if (!reader.Read()) throw new JsonException("Unexpected EOF in route command.");
                                reader.SkipValue();
                            }
                        }
                        commands.Add(new RouteCommand { Kind = kind, U32Args = u32Args, U8Args = u8Args });
                    }
                }
                else
                {
                    reader.SkipValue();
                }
            }
            else if (reader.ValueTextEquals("animation_frequency"u8))
            {
                if (!reader.Read()) throw new JsonException("Unexpected EOF.");
                animationFrequency = ReadInt32Streaming(ref reader);
            }
            else if (reader.ValueTextEquals("behavior_options"u8))
            {
                if (!reader.Read()) throw new JsonException("Unexpected EOF.");
                behaviorOptions = ReadInt32Streaming(ref reader);
            }
            else if (reader.ValueTextEquals("move_frequency"u8))
            {
                if (!reader.Read()) throw new JsonException("Unexpected EOF.");
                moveFrequency = ReadInt32Streaming(ref reader);
            }
            else if (reader.ValueTextEquals("move_route_mode"u8))
            {
                if (!reader.Read()) throw new JsonException("Unexpected EOF.");
                moveRouteMode = ReadInt32Streaming(ref reader);
            }
            else if (reader.ValueTextEquals("move_speed"u8))
            {
                if (!reader.Read()) throw new JsonException("Unexpected EOF.");
                moveSpeed = ReadInt32Streaming(ref reader);
            }
            else if (reader.ValueTextEquals("route_options"u8))
            {
                if (!reader.Read()) throw new JsonException("Unexpected EOF.");
                routeOptions = ReadInt32Streaming(ref reader);
            }
            else
            {
                if (!reader.Read()) throw new JsonException("Unexpected EOF in move_route.");
                reader.SkipValue();
            }
        }

        return new MoveRouteData
        {
            AnimationFrequency = animationFrequency,
            BehaviorOptions = behaviorOptions,
            MoveFrequency = moveFrequency,
            MoveRouteMode = moveRouteMode,
            MoveSpeed = moveSpeed,
            RouteOptions = routeOptions,
            Commands = commands
        };
    }

    private static Program ParseProgramStreaming(ref Utf8StreamJsonReader reader, StreamingParseScratch scratch)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
            throw new InvalidOperationException("Expected program JSON object.");

        bool hasId = false;
        int id = 0;
        string title = "";
        uint retValId = Program.NoReturnValue;
        int selfBase = Program.CommonSelfBase;
        var slots = new List<Slot>();
        bool hasRunCond = false;
        int runCond = 0, condOp = 0, condVar = 0, condVal = 0;

        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName)
                throw new JsonException("Expected property name in program object.");

            if (reader.ValueTextEquals("id"u8))
            {
                if (!reader.Read()) throw new JsonException("Unexpected EOF in program.id.");
                id = ReadStrictInt32Streaming(ref reader, "program.id");
                hasId = true;
            }
            else if (reader.ValueTextEquals("title"u8))
            {
                if (!reader.Read()) throw new JsonException("Unexpected EOF in program.title.");
                title = reader.GetString() ?? "";
            }
            else if (reader.ValueTextEquals("return_value_id"u8))
            {
                if (!reader.Read()) throw new JsonException("Unexpected EOF in program.return_value_id.");
                retValId = ReadStrictUInt32Streaming(ref reader, "program.return_value_id");
            }
            else if (reader.ValueTextEquals("self_base"u8))
            {
                if (!reader.Read()) throw new JsonException("Unexpected EOF in program.self_base.");
                selfBase = ReadStrictInt32Streaming(ref reader, "program.self_base");
            }
            else if (reader.ValueTextEquals("slots"u8))
            {
                if (!reader.Read()) throw new JsonException("Unexpected EOF in program.slots.");
                slots.Clear();
                if (reader.TokenType == JsonTokenType.StartArray)
                {
                    while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                        slots.Add(ParseSlotStreaming(ref reader, scratch));
                    if (reader.TokenType != JsonTokenType.EndArray)
                        throw new JsonException("Unexpected EOF inside program.slots.");
                }
                else
                {
                    reader.SkipValue();
                }
            }
            else if (reader.ValueTextEquals("run_condition_op_var_val"u8))
            {
                if (!reader.Read()) throw new JsonException("Unexpected EOF in program.run_condition_op_var_val.");
                hasRunCond = false;
                if (reader.TokenType == JsonTokenType.StartArray)
                {
                    scratch.RunCondition.Clear();
                    while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                        scratch.RunCondition.Add(ReadInt32Streaming(ref reader));
                    if (reader.TokenType != JsonTokenType.EndArray)
                        throw new JsonException("Unexpected EOF inside run_condition_op_var_val.");
                    if (scratch.RunCondition.Count >= 4)
                    {
                        hasRunCond = true;
                        runCond = scratch.RunCondition[0];
                        condOp = scratch.RunCondition[1];
                        condVar = scratch.RunCondition[2];
                        condVal = scratch.RunCondition[3];
                    }
                }
                else
                {
                    reader.SkipValue();
                }
            }
            else
            {
                if (!reader.Read()) throw new JsonException("Unexpected EOF in program.");
                reader.SkipValue();
            }
        }

        if (!hasId)
            throw new KeyNotFoundException("Program missing required 'id' property.");

        var prog = Program.FromSlots(id, title, slots);
        prog.ReturnValueId = retValId;
        prog.SelfBase = selfBase;
        if (hasRunCond)
        {
            prog.RunCondition = runCond;
            prog.ConditionOperator = condOp;
            prog.ConditionVariable = condVar;
            prog.ConditionValue = condVal;
        }
        return prog;
    }

    private static bool IsTitleMapFile(string mapFile)
    {
        if (string.IsNullOrEmpty(mapFile)) return false;
        string leaf = Path.GetFileName(mapFile.Replace('\\', '/'));
        return string.Equals(leaf, "TitleMap.mps", StringComparison.OrdinalIgnoreCase);
    }

    private static ParsedMap ParseMapEntryStreaming(
        ref Utf8StreamJsonReader reader,
        StreamingParseScratch scratch,
        bool deferNonTitleMaps = false)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
            throw new InvalidOperationException("Expected map JSON object.");

        int mapId = 0;
        string mapFile = "";
        string mapName = "";
        int width = 0;
        int height = 0;
        int tilesetId = 0;
        bool eventsDeferred = false;
        bool hasCapturedEvents = false;
        var mapEvents = new List<MapEventDef>();
        var rawEvents = new List<Program>();
        var byId = new Dictionary<int, MapEventDef>();

        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName)
                throw new JsonException("Expected property name in map object.");

            if (reader.ValueTextEquals("id"u8))
            {
                if (!reader.Read()) throw new JsonException("Unexpected EOF in map.id.");
                mapId = ReadStrictInt32Streaming(ref reader, "map.id");
            }
            else if (reader.ValueTextEquals("file"u8))
            {
                if (!reader.Read()) throw new JsonException("Unexpected EOF in map.file.");
                mapFile = reader.GetString() ?? "";
            }
            else if (reader.ValueTextEquals("name"u8))
            {
                if (!reader.Read()) throw new JsonException("Unexpected EOF in map.name.");
                mapName = reader.GetString() ?? "";
            }
            else if (reader.ValueTextEquals("width"u8))
            {
                if (!reader.Read()) throw new JsonException("Unexpected EOF in map.width.");
                width = ReadStrictInt32Streaming(ref reader, "map.width");
            }
            else if (reader.ValueTextEquals("height"u8))
            {
                if (!reader.Read()) throw new JsonException("Unexpected EOF in map.height.");
                height = ReadStrictInt32Streaming(ref reader, "map.height");
            }
            else if (reader.ValueTextEquals("tileset_id"u8))
            {
                if (!reader.Read()) throw new JsonException("Unexpected EOF in map.tileset_id.");
                tilesetId = ReadStrictInt32Streaming(ref reader, "map.tileset_id");
            }
            else if (reader.ValueTextEquals("events"u8))
            {
                if (!reader.Read()) throw new JsonException("Unexpected EOF in map.events.");
                mapEvents.Clear();
                rawEvents.Clear();
                byId.Clear();
                eventsDeferred = false;
                hasCapturedEvents = false;
                scratch.CapturedEvents.SetLength(0);
                if (reader.TokenType != JsonTokenType.StartArray)
                {
                    reader.SkipValue();
                }
                else if (deferNonTitleMaps && string.IsNullOrEmpty(mapFile))
                {
                    // With sorted keys, "events" precedes "file": keep raw UTF-8 bytes so TitleMap.mps
                    // can still be hydrated inline once "file" is read while non-title maps stay deferred.
                    hasCapturedEvents = reader.TrySkipAndCaptureValue(scratch.CapturedEvents, MaxDeferredTitleCaptureBytes);
                    eventsDeferred = true;
                }
                else if (deferNonTitleMaps && !IsTitleMapFile(mapFile))
                {
                    reader.SkipValue();
                    eventsDeferred = true;
                }
                else
                {
                    ParseMapEventsArrayStreaming(ref reader, scratch, mapId, rawEvents, mapEvents, byId);
                }
            }
            else
            {
                if (!reader.Read()) throw new JsonException("Unexpected EOF in map.");
                reader.SkipValue();
            }
        }

        if (eventsDeferred && hasCapturedEvents && IsTitleMapFile(mapFile))
        {
            using var capturedStream = new MemoryStream(
                scratch.CapturedEvents.GetBuffer(),
                0,
                checked((int)scratch.CapturedEvents.Length),
                writable: false);
            var capturedReader = new Utf8StreamJsonReader(capturedStream);
            try
            {
                if (!capturedReader.Read() || capturedReader.TokenType != JsonTokenType.StartArray)
                    throw new JsonException("Expected captured map.events JSON array.");
                ParseMapEventsArrayStreaming(ref capturedReader, scratch, mapId, rawEvents, mapEvents, byId);
            }
            finally
            {
                capturedReader.Dispose();
            }
            eventsDeferred = false;
        }
        scratch.CapturedEvents.SetLength(0);

        foreach (var def in mapEvents)
        {
            int targetPages = Math.Min(def.PageCount, MaxPagesPerEvent);
            while (def.Pages.Count < targetPages) def.Pages.Add(new MapEventPage());
        }

        var map = new MapDefinition
        {
            Id = mapId,
            File = mapFile,
            Name = mapName,
            Width = width,
            Height = height,
            TilesetId = tilesetId
        };
        map.Events.AddRange(mapEvents);
        return new ParsedMap
        {
            Id = map.Id,
            File = map.File,
            Definition = map,
            Events = rawEvents,
            EventsDeferred = eventsDeferred
        };
    }

    private static void ParseMapEventsArrayStreaming(
        ref Utf8StreamJsonReader reader,
        StreamingParseScratch scratch,
        int mapId,
        List<Program> rawEvents,
        List<MapEventDef> mapEvents,
        Dictionary<int, MapEventDef> byId)
    {
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            ParseMapEventStreaming(ref reader, scratch, mapId, rawEvents, mapEvents, byId);
        }
        if (reader.TokenType != JsonTokenType.EndArray)
            throw new JsonException("Unexpected EOF inside map.events.");
    }

    private static void ParseMapEventStreaming(
        ref Utf8StreamJsonReader reader,
        StreamingParseScratch scratch,
        int mapId,
        List<Program> rawEvents,
        List<MapEventDef> mapEvents,
        Dictionary<int, MapEventDef> byId)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
            throw new InvalidOperationException("Expected map event JSON object.");

        bool hasId = false;
        int eventId = 0;
        string progTitle = "";
        string? titleString = null;
        string? eventNameString = null;
        uint retValId = Program.NoReturnValue;
        int selfBase = Program.MapSelfBase;
        var slots = new List<Slot>();
        bool hasRunCond = false;
        int runCond = 0, condOp = 0, condVar = 0, condVal = 0;

        int pageCount = 1;
        int x = 0;
        int y = 0;
        string graphic = "";
        int pageIndex = 0;
        int trigger = 0;
        int direction = 2;
        int features = 0;
        int collisionWidth = 0;
        int collisionHeight = 0;
        int realInstructions = 0;
        var pageConditions = new PageCondition[4];

        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName)
                throw new JsonException("Expected property name in map event.");

            if (reader.ValueTextEquals("id"u8))
            {
                if (!reader.Read()) throw new JsonException("Unexpected EOF in event.id.");
                eventId = ReadStrictInt32Streaming(ref reader, "event.id");
                hasId = true;
            }
            else if (reader.ValueTextEquals("title"u8))
            {
                if (!reader.Read()) throw new JsonException("Unexpected EOF in event.title.");
                if (reader.TokenType == JsonTokenType.String)
                {
                    string s = reader.GetString() ?? "";
                    progTitle = s;
                    titleString = s;
                }
                else
                {
                    progTitle = "";
                    titleString = null;
                    reader.SkipValue();
                }
            }
            else if (reader.ValueTextEquals("event_name"u8))
            {
                if (!reader.Read()) throw new JsonException("Unexpected EOF in event.event_name.");
                if (reader.TokenType == JsonTokenType.String)
                    eventNameString = reader.GetString() ?? "";
                else
                {
                    eventNameString = null;
                    reader.SkipValue();
                }
            }
            else if (reader.ValueTextEquals("return_value_id"u8))
            {
                if (!reader.Read()) throw new JsonException("Unexpected EOF.");
                retValId = ReadStrictUInt32Streaming(ref reader, "event.return_value_id");
            }
            else if (reader.ValueTextEquals("self_base"u8))
            {
                if (!reader.Read()) throw new JsonException("Unexpected EOF.");
                selfBase = ReadStrictInt32Streaming(ref reader, "event.self_base");
            }
            else if (reader.ValueTextEquals("slots"u8))
            {
                if (!reader.Read()) throw new JsonException("Unexpected EOF in event.slots.");
                slots.Clear();
                if (reader.TokenType == JsonTokenType.StartArray)
                {
                    while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                        slots.Add(ParseSlotStreaming(ref reader, scratch));
                    if (reader.TokenType != JsonTokenType.EndArray)
                        throw new JsonException("Unexpected EOF inside event.slots.");
                }
                else
                {
                    reader.SkipValue();
                }
            }
            else if (reader.ValueTextEquals("run_condition_op_var_val"u8))
            {
                if (!reader.Read()) throw new JsonException("Unexpected EOF.");
                hasRunCond = false;
                if (reader.TokenType == JsonTokenType.StartArray)
                {
                    scratch.RunCondition.Clear();
                    while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                        scratch.RunCondition.Add(ReadInt32Streaming(ref reader));
                    if (reader.TokenType != JsonTokenType.EndArray)
                        throw new JsonException("Unexpected EOF inside event.run_condition_op_var_val.");
                    if (scratch.RunCondition.Count >= 4)
                    {
                        hasRunCond = true;
                        runCond = scratch.RunCondition[0];
                        condOp = scratch.RunCondition[1];
                        condVar = scratch.RunCondition[2];
                        condVal = scratch.RunCondition[3];
                    }
                }
                else
                {
                    reader.SkipValue();
                }
            }
            else if (reader.ValueTextEquals("page_count"u8))
            {
                if (!reader.Read()) throw new JsonException("Unexpected EOF.");
                pageCount = ReadStrictInt32Streaming(ref reader, "event.page_count");
            }
            else if (reader.ValueTextEquals("x"u8))
            {
                if (!reader.Read()) throw new JsonException("Unexpected EOF.");
                x = ReadStrictInt32Streaming(ref reader, "event.x");
            }
            else if (reader.ValueTextEquals("y"u8))
            {
                if (!reader.Read()) throw new JsonException("Unexpected EOF.");
                y = ReadStrictInt32Streaming(ref reader, "event.y");
            }
            else if (reader.ValueTextEquals("graphic"u8))
            {
                if (!reader.Read()) throw new JsonException("Unexpected EOF.");
                graphic = reader.GetString() ?? "";
            }
            else if (reader.ValueTextEquals("page"u8))
            {
                if (!reader.Read()) throw new JsonException("Unexpected EOF.");
                pageIndex = ReadStrictInt32Streaming(ref reader, "event.page");
            }
            else if (reader.ValueTextEquals("trigger"u8))
            {
                if (!reader.Read()) throw new JsonException("Unexpected EOF.");
                trigger = ReadStrictInt32Streaming(ref reader, "event.trigger");
            }
            else if (reader.ValueTextEquals("direction"u8))
            {
                if (!reader.Read()) throw new JsonException("Unexpected EOF.");
                direction = ReadStrictInt32Streaming(ref reader, "event.direction");
            }
            else if (reader.ValueTextEquals("features"u8))
            {
                if (!reader.Read()) throw new JsonException("Unexpected EOF.");
                features = ReadStrictInt32Streaming(ref reader, "event.features");
            }
            else if (reader.ValueTextEquals("collision_width"u8))
            {
                if (!reader.Read()) throw new JsonException("Unexpected EOF.");
                collisionWidth = ReadStrictInt32Streaming(ref reader, "event.collision_width");
            }
            else if (reader.ValueTextEquals("collision_height"u8))
            {
                if (!reader.Read()) throw new JsonException("Unexpected EOF.");
                collisionHeight = ReadStrictInt32Streaming(ref reader, "event.collision_height");
            }
            else if (reader.ValueTextEquals("stats"u8))
            {
                if (!reader.Read()) throw new JsonException("Unexpected EOF.");
                if (reader.TokenType == JsonTokenType.StartObject)
                {
                    while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
                    {
                        if (reader.TokenType != JsonTokenType.PropertyName)
                            throw new JsonException("Expected property name in stats.");
                        bool isRi = reader.ValueTextEquals("real_instructions"u8);
                        if (!reader.Read()) throw new JsonException("Unexpected EOF in stats.");
                        if (isRi)
                            realInstructions = ReadStrictInt32Streaming(ref reader, "stats.real_instructions");
                        else
                            reader.SkipValue();
                    }
                }
                else
                {
                    reader.SkipValue();
                }
            }
            else if (reader.ValueTextEquals("trigger_conditions"u8))
            {
                if (!reader.Read()) throw new JsonException("Unexpected EOF.");
                Array.Clear(pageConditions);
                if (reader.TokenType == JsonTokenType.StartArray)
                {
                    int condIdx = 0;
                    while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                    {
                        if (condIdx >= pageConditions.Length)
                        {
                            reader.SkipValue();
                            continue;
                        }
                        if (reader.TokenType != JsonTokenType.StartObject)
                            throw new InvalidOperationException("Expected trigger condition object.");
                        bool enabled = false;
                        int condOpCode = 0;
                        int condVariable = 0;
                        int condValue = 0;
                        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
                        {
                            if (reader.TokenType != JsonTokenType.PropertyName)
                                throw new JsonException("Expected property name in trigger_condition.");
                            if (reader.ValueTextEquals("enabled"u8))
                            {
                                if (!reader.Read()) throw new JsonException("Unexpected EOF.");
                                enabled = reader.TokenType == JsonTokenType.True;
                                if (reader.TokenType == JsonTokenType.StartObject || reader.TokenType == JsonTokenType.StartArray)
                                    reader.SkipValue();
                            }
                            else if (reader.ValueTextEquals("operator_code"u8))
                            {
                                if (!reader.Read()) throw new JsonException("Unexpected EOF.");
                                condOpCode = ReadStrictInt32Streaming(ref reader, "trigger_condition.operator_code");
                            }
                            else if (reader.ValueTextEquals("variable"u8))
                            {
                                if (!reader.Read()) throw new JsonException("Unexpected EOF.");
                                condVariable = ReadInt32Streaming(ref reader);
                            }
                            else if (reader.ValueTextEquals("value"u8))
                            {
                                if (!reader.Read()) throw new JsonException("Unexpected EOF.");
                                condValue = ReadInt32Streaming(ref reader);
                            }
                            else
                            {
                                if (!reader.Read()) throw new JsonException("Unexpected EOF.");
                                reader.SkipValue();
                            }
                        }
                        pageConditions[condIdx++] = new PageCondition
                        {
                            Enabled = enabled,
                            Operator = condOpCode,
                            Variable = condVariable,
                            Value = condValue
                        };
                    }
                }
                else
                {
                    reader.SkipValue();
                }
            }
            else
            {
                if (!reader.Read()) throw new JsonException("Unexpected EOF in map event.");
                reader.SkipValue();
            }
        }

        if (!hasId)
            throw new KeyNotFoundException("Map event missing required 'id' property.");

        var rawProgram = Program.FromSlots(eventId, progTitle, slots);
        rawProgram.ReturnValueId = retValId;
        rawProgram.SelfBase = selfBase;
        if (hasRunCond)
        {
            rawProgram.RunCondition = runCond;
            rawProgram.ConditionOperator = condOp;
            rawProgram.ConditionVariable = condVar;
            rawProgram.ConditionValue = condVal;
        }
        rawEvents.Add(rawProgram);

        if (!byId.TryGetValue(eventId, out var def))
        {
            if (pageCount < 0 || pageCount > MaxPagesPerEvent)
                throw new InvalidDataException($"Map {mapId} event {eventId} page_count {pageCount} out of bounds (max {MaxPagesPerEvent}).");
            def = new MapEventDef
            {
                Id = eventId,
                Name = titleString ?? eventNameString ?? "",
                X = x,
                Y = y,
                PageCount = pageCount,
                Graphic = graphic
            };
            byId[eventId] = def;
            mapEvents.Add(def);
        }

        if (pageIndex < 0) return;
        if (pageIndex >= MaxPagesPerEvent)
            throw new InvalidDataException($"Map {mapId} event {eventId} page {pageIndex} out of bounds (max {MaxPagesPerEvent - 1}).");
        while (def.Pages.Count <= pageIndex) def.Pages.Add(new MapEventPage());

        var page = new MapEventPage
        {
            Page = pageIndex,
            Trigger = MapTriggerExtensions.FromByte(trigger),
            Direction = direction,
            Graphic = graphic,
            BehaviorOptions = features,
            CollisionWidth = collisionWidth,
            CollisionHeight = collisionHeight,
            RealInstructions = realInstructions
        };
        for (int i = 0; i < page.Conditions.Length && i < pageConditions.Length; i++)
        {
            if (pageConditions[i] != null)
                page.Conditions[i] = pageConditions[i];
        }

        // An instruction-less page is not a runnable program (map_runtime.rs collect_except).
        if (realInstructions > 0)
            page.Program = rawProgram;

        def.Pages[pageIndex] = page;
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
            InFlightFullLoads.Clear();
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
                return entry;
        }
        return null;
    }

    /// <summary>Parse every event page of one map out of the programs artifact.</summary>
    /// <remarks>
    /// Map programs are not registered in the common-event set: the original runs a map
    /// page as its own coroutine (an Instance owns its Program), and event ids in a map
    /// collide with common-event ids.
    /// </remarks>
    public static List<Program> LoadMapEvents(string jsonPath, string mapFile, int? mapId = null)
    {
        WolfParsedMap? modMap = FindOverlayMap(mapFile, mapId);
        if (modMap != null)
            return new List<Program>(modMap.Events);
        bool preferDeferred = IsTitleMapFile(mapFile);
        var artifact = LoadArtifact(jsonPath, deferNonTitleMaps: preferDeferred);
        if (artifact == null) return new List<Program>();
        var entry = FindMap(artifact, mapFile, mapId);
        if (entry != null && entry.EventsDeferred)
        {
            artifact = LoadArtifact(jsonPath, deferNonTitleMaps: false);
            if (artifact == null) return new List<Program>();
            entry = FindMap(artifact, mapFile, mapId);
        }
        return entry != null ? new List<Program>(entry.Events) : new List<Program>();
    }

    /// <summary>
    /// Load a whole map with its event pages (trigger, conditions, program). Mirrors the
    /// page grouping converter/parse/mps.py:302-348 performs: every page of an event is a
    /// separate entry in the artifact and is regrouped here by event id.
    /// </summary>
    public static MapDefinition? LoadMap(string jsonPath, string mapFile, int? mapId = null)
    {
        WolfParsedMap? modMap = FindOverlayMap(mapFile, mapId);
        if (modMap != null)
            return modMap.Definition;
        bool preferDeferred = IsTitleMapFile(mapFile);
        var artifact = LoadArtifact(jsonPath, deferNonTitleMaps: preferDeferred);
        if (artifact == null) return null;
        var entry = FindMap(artifact, mapFile, mapId);
        if (entry != null && entry.EventsDeferred)
        {
            artifact = LoadArtifact(jsonPath, deferNonTitleMaps: false);
            if (artifact == null) return null;
            entry = FindMap(artifact, mapFile, mapId);
        }
        return entry?.Definition;
    }

    /// <summary>First page of one map event, or null.</summary>
    public static Program? LoadMapEvent(string jsonPath, string mapFile, int eventId)
    {
        foreach (var prog in LoadMapEvents(jsonPath, mapFile))
        {
            if (prog.Id == eventId) return prog;
        }
        return null;
    }

    public static Dictionary<int, Program> LoadCommonEvents(string jsonPath)
    {
        ModProgramOverlay? overlay;
        lock (CacheLock) overlay = _modOverlay;
        if (overlay?.CommonEvents != null)
            return new Dictionary<int, Program>(overlay.CommonEvents);
        var artifact = LoadArtifact(jsonPath, deferNonTitleMaps: false);
        if (artifact == null) return new Dictionary<int, Program>();
        return new Dictionary<int, Program>(artifact.CommonEvents);
    }

    public static Program? LoadSingleCommonEvent(string jsonPath, int targetId)
    {
        ModProgramOverlay? overlay;
        lock (CacheLock) overlay = _modOverlay;
        if (overlay?.CommonEvents != null)
            return overlay.CommonEvents.TryGetValue(targetId, out var modProg) ? modProg : null;
        var artifact = LoadArtifact(jsonPath, deferNonTitleMaps: false);
        if (artifact == null) return null;
        return artifact.CommonEvents.TryGetValue(targetId, out var prog) ? prog : null;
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
