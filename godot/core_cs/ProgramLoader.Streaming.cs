using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace Lwsmf.Core;

public static partial class ProgramLoader
{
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

        AddMapPage(mapId, mapEvents, byId, rawProgram, titleString ?? eventNameString ?? "", x, y, pageCount, page);
    }

    internal static void AddMapPage(int mapId, List<MapEventDef> mapEvents, Dictionary<int, MapEventDef> byId,
        Program rawProgram, string name, int x, int y, int pageCount, MapEventPage page)
    {
        int eventId = rawProgram.Id;
        if (!byId.TryGetValue(eventId, out var def))
        {
            if (pageCount < 0 || pageCount > MaxPagesPerEvent)
                throw new InvalidDataException($"Map {mapId} event {eventId} page_count {pageCount} out of bounds (max {MaxPagesPerEvent}).");
            def = new MapEventDef
            {
                Id = eventId,
                Name = name,
                X = x,
                Y = y,
                PageCount = pageCount,
                Graphic = page.Graphic
            };
            byId[eventId] = def;
            mapEvents.Add(def);
        }

        if (page.Page < 0) return;
        if (page.Page >= MaxPagesPerEvent)
            throw new InvalidDataException($"Map {mapId} event {eventId} page {page.Page} out of bounds (max {MaxPagesPerEvent - 1}).");
        while (def.Pages.Count <= page.Page) def.Pages.Add(new MapEventPage());
        // Instruction-less pages remain in the raw program list but cannot run.
        if (page.RealInstructions > 0)
            page.Program = rawProgram;
        def.Pages[page.Page] = page;
    }
}
