using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Lwsmf.Core;

internal sealed class ProgramBinaryCodec
{
    private const int HeaderBytes = 60;
    private const int CommonIndexBytes = 36;
    private const int MapIndexBytes = 16;
    private const int MaxPoolBytes = 32 * 1024 * 1024;
    private const int MaxPayloadBytes = 32 * 1024 * 1024;
    private const int MaxRecordBytes = 16 * 1024 * 1024;
    private const int MaxSlots = 128 * 1024;
    private const int MaxPages = 16 * 1024;
    private const int MaxArgs = 4096;
    private const int MaxNesting = 256;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal readonly record struct Body(long Offset, int Length);
    internal readonly record struct CommonEventHeader(int Id, Body Body, int Trigger, int Variable,
        int Operator, int Value, string Title);
    private readonly record struct MapHeader(int Id, Body Body, string File);
    internal sealed record Arguments(int NumericCount, int StringCount, string[] Names, int[] Defaults,
        int[] SpecialSpec, string[][] StringPages, int[][] ValuePages);
    internal sealed record CommonEvent(Program Program, Arguments? Args);

    private readonly string _path;
    private readonly long _length;
    private readonly DateTime _writeTime;
    private readonly string[] _pool;
    private readonly Dictionary<int, CommonEventHeader> _events;
    private readonly Dictionary<int, MapHeader> _maps;
    private readonly Dictionary<string, int> _files = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lru<CommonEvent> _eventCache = new(96);
    private readonly Lru<ProgramLoader.ParsedMap> _mapCache = new(4);
    private readonly object _fullLoadLock = new();
    private volatile Dictionary<int, CommonEvent>? _allEvents;
    private volatile Dictionary<int, ProgramLoader.ParsedMap>? _allMaps;
    internal IEnumerable<CommonEventHeader> Headers => _events.Values;
    internal int CommonCount => _events.Count;
    internal int MapCount => _maps.Count;
    internal int LoadedCommonCount => _allEvents?.Count ?? _eventCache.Count;
    internal int LoadedMapCount => _allMaps?.Count ?? _mapCache.Count;

    private ProgramBinaryCodec(string path, long length, DateTime writeTime, int strings, int events, int maps)
    {
        _path = path;
        _length = length;
        _writeTime = writeTime;
        _pool = new string[strings];
        _events = new(events);
        _maps = new(maps);
    }

    private static InvalidDataException Invalid(string field) => new($"Invalid programs.lwsbin {field}.");

    internal static ProgramBinaryCodec LoadBootIndex(string path)
    {
        using var stream = RegularFileIo.OpenRead(path, bufferSize: 1, options: FileOptions.RandomAccess);
        long length = stream.Length;
        if (length < HeaderBytes) throw Invalid("length");
        Span<byte> header = stackalloc byte[HeaderBytes];
        stream.ReadExactly(header);
        if (!header[..8].SequenceEqual("LWSBIN01"u8)
            || BinaryPrimitives.ReadUInt32LittleEndian(header[8..]) != 1
            || BinaryPrimitives.ReadUInt32LittleEndian(header[12..]) != 0)
            throw Invalid("header");

        int strings = BinaryPrimitives.ReadInt32LittleEndian(header[16..]);
        int events = BinaryPrimitives.ReadInt32LittleEndian(header[20..]);
        int maps = BinaryPrimitives.ReadInt32LittleEndian(header[24..]);
        long poolAt = BinaryPrimitives.ReadInt64LittleEndian(header[28..]);
        long eventsAt = BinaryPrimitives.ReadInt64LittleEndian(header[36..]);
        long mapsAt = BinaryPrimitives.ReadInt64LittleEndian(header[44..]);
        long dataAt = BinaryPrimitives.ReadInt64LittleEndian(header[52..]);
        if ((uint)strings > 512 * 1024 || (uint)events > WolfDataLoader.MaxCommonEvents
            || (uint)maps > 16384 || maps > strings
            || poolAt != HeaderBytes || eventsAt < HeaderBytes + strings * 4L
            || eventsAt > HeaderBytes + MaxPoolBytes
            || mapsAt != eventsAt + events * CommonIndexBytes
            || dataAt != mapsAt + maps * MapIndexBytes || dataAt > length || length - dataAt > MaxPayloadBytes)
            throw Invalid("section boundaries");

        var index = new ProgramBinaryCodec(path, length, File.GetLastWriteTimeUtc(stream.SafeFileHandle),
            strings, events, maps);
        byte[] metadata = new byte[dataAt - HeaderBytes];
        stream.ReadExactly(metadata);
        index.ReadPool(metadata.AsSpan(0, (int)(eventsAt - HeaderBytes)));
        index.ReadIndexes(metadata.AsSpan((int)(eventsAt - HeaderBytes)), events, maps, dataAt);
        return index;
    }

    private void ReadPool(ReadOnlySpan<byte> bytes)
    {
        try
        {
            for (int i = 0; i < _pool.Length; i++)
            {
                if (bytes.Length < 4) throw Invalid("string length");
                int size = BinaryPrimitives.ReadInt32LittleEndian(bytes);
                bytes = bytes[4..];
                if ((uint)size > 1024 * 1024 || size > bytes.Length) throw Invalid("string bounds");
                _pool[i] = StrictUtf8.GetString(bytes[..size]);
                bytes = bytes[size..];
            }
        }
        catch (DecoderFallbackException ex)
        {
            throw new InvalidDataException("Invalid programs.lwsbin UTF-8.", ex);
        }
        if (!bytes.IsEmpty) throw Invalid("pool size");
    }

    private void ReadIndexes(ReadOnlySpan<byte> table, int events, int maps, long next)
    {
        int previous = 0;
        for (int i = 0; i < events + maps; i++)
        {
            int id = BinaryPrimitives.ReadInt32LittleEndian(table);
            if (i != 0 && i != events && id <= previous) throw Invalid("index order");
            previous = id;
            long offset = BinaryPrimitives.ReadInt64LittleEndian(table[4..]);
            int size = BinaryPrimitives.ReadInt32LittleEndian(table[12..]);
            if (offset != next || size < (i < events ? 4 : 5) || size > MaxRecordBytes || size > _length - next)
                throw Invalid("record extent");
            next += size;
            var body = new Body(offset, size);
            if (i < events)
            {
                var row = new CommonEventHeader(id, body,
                    BinaryPrimitives.ReadInt32LittleEndian(table[16..]),
                    BinaryPrimitives.ReadInt32LittleEndian(table[20..]),
                    BinaryPrimitives.ReadInt32LittleEndian(table[24..]),
                    BinaryPrimitives.ReadInt32LittleEndian(table[28..]),
                    StringAt(BinaryPrimitives.ReadUInt32LittleEndian(table[32..])));
                _events.Add(id, row);
                table = table[CommonIndexBytes..];
            }
            else
            {
                // File names occupy the first mapCount string IDs in map index order.
                string file = _pool[i - events];
                _maps.Add(id, new MapHeader(id, body, file));
                string leaf = Path.GetFileName(file.Replace('\\', '/'));
                if (leaf.Length != 0) _files.TryAdd(leaf, id);
                table = table[MapIndexBytes..];
            }
        }
        if (next != _length) throw Invalid("payload size");
    }

    private string StringAt(uint id) => id < _pool.Length ? _pool[id] : throw Invalid("string ID");

    internal Dictionary<string, int> MapIds() => new(_files, StringComparer.OrdinalIgnoreCase);

    private FileStream OpenPayload()
    {
        var stream = RegularFileIo.OpenRead(_path, bufferSize: 1, options: FileOptions.RandomAccess);
        try
        {
            if (stream.Length != _length || File.GetLastWriteTimeUtc(stream.SafeFileHandle) != _writeTime)
                throw Invalid("file changed since indexing");
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    private static byte[] ReadBody(FileStream stream, Body body)
    {
        byte[] bytes = new byte[body.Length];
        stream.Position = body.Offset;
        stream.ReadExactly(bytes);
        return bytes;
    }

    internal CommonEvent? ReadCommon(int id)
    {
        if (!_events.TryGetValue(id, out var header)) return null;
        if (_allEvents is { } all) return all[id];
        if (_eventCache.Get(id) is { } cached) return cached;
        using var stream = OpenPayload();
        var result = DecodeCommon(header, ReadBody(stream, header.Body));
        return _eventCache.Put(id, result);
    }

    private CommonEvent DecodeCommon(CommonEventHeader header, byte[] data)
    {
        var reader = new PayloadReader(this, data);
        Arguments? args = reader.ReadArguments();
        Program program = reader.ReadProgram(header.Id, header.Title);
        reader.Finish();
        program.RunCondition = header.Trigger;
        program.ConditionVariable = header.Variable;
        program.ConditionOperator = header.Operator;
        program.ConditionValue = header.Value;
        return new CommonEvent(program, args);
    }

    internal ProgramLoader.ParsedMap? ReadMap(string file, int? mapId = null)
    {
        if (!mapId.HasValue || !_maps.TryGetValue(mapId.Value, out var header))
        {
            if (!_files.TryGetValue(Path.GetFileName(file.Replace('\\', '/')), out int id)) return null;
            header = _maps[id];
        }
        if (_allMaps is { } all) return all[header.Id];
        if (_mapCache.Get(header.Id) is { } cached) return cached;
        using var stream = OpenPayload();
        return _mapCache.Put(header.Id, DecodeMap(header, ReadBody(stream, header.Body)));
    }

    private ProgramLoader.ParsedMap DecodeMap(MapHeader header, byte[] data)
    {
        var reader = new PayloadReader(this, data);
        var result = reader.ReadMap(header.Id, header.File);
        reader.Finish();
        return result;
    }

    // The explicit bulk API retains the complete artifact until ClearCache or artifact eviction.
    internal Dictionary<int, Program> LoadAllCommonEvents()
    {
        lock (_fullLoadLock)
        {
            if (_allEvents == null)
            {
                using var stream = OpenPayload();
                var events = new Dictionary<int, CommonEvent>(_events.Count);
                var maps = new Dictionary<int, ProgramLoader.ParsedMap>(_maps.Count);
                int slots = 0, pages = 0;
                foreach (var header in _events.Values)
                {
                    var entry = _eventCache.Get(header.Id) ?? DecodeCommon(header, ReadBody(stream, header.Body));
                    slots += entry.Program.Len;
                    if (slots > WolfDataLoader.MaxTotalSlotsPerFile) throw Invalid("total slots");
                    events.Add(header.Id, entry);
                }
                foreach (var header in _maps.Values)
                {
                    var entry = _mapCache.Get(header.Id) ?? DecodeMap(header, ReadBody(stream, header.Body));
                    foreach (var program in entry.Events) slots += program.Len;
                    foreach (var def in entry.Definition.Events) pages += def.Pages.Count;
                    if (slots > WolfDataLoader.MaxTotalSlotsPerFile || pages > 65536) throw Invalid("map totals");
                    maps.Add(header.Id, entry);
                }
                _allMaps = maps;
                _allEvents = events;
            }
            var programs = new Dictionary<int, Program>(_events.Count);
            foreach (var pair in _allEvents) programs.Add(pair.Key, pair.Value.Program);
            return programs;
        }
    }

    private ref struct PayloadReader
    {
        private readonly ProgramBinaryCodec _index;
        private ReadOnlySpan<byte> _data;
        private int _remainingSlots = MaxSlots;
        private int _remainingCommands = 65536;
        private int _remainingValues = 2_000_000;

        internal PayloadReader(ProgramBinaryCodec index, ReadOnlySpan<byte> data)
        {
            _index = index;
            _data = data;
        }

        internal void Finish()
        {
            if (!_data.IsEmpty) throw Invalid("trailing record bytes");
        }

        private uint Word()
        {
            uint value = 0;
            for (int shift = 0; shift <= 28; shift += 7)
            {
                if (_data.IsEmpty) throw Invalid("truncated word");
                byte b = _data[0];
                _data = _data[1..];
                if ((shift == 28 && b > 15) || (shift > 0 && b == 0)) throw Invalid("LEB128");
                value |= (uint)(b & 127) << shift;
                if (b < 128) return value;
            }
            throw Invalid("LEB128");
        }

        private int Int() => unchecked((int)Word());
        private string Text() => _index.StringAt(Word());
        private int Bounded(int max)
        {
            uint n = Word();
            return n <= max ? (int)n : throw Invalid("field range");
        }

        private int Count(int max, int minBytes = 1)
        {
            int count = Bounded(max);
            if (count > _data.Length / minBytes || count > _remainingValues) throw Invalid("count");
            _remainingValues -= count;
            return count;
        }

        private int[] Words(int count)
        {
            if (count == 0) return Array.Empty<int>();
            var values = new int[count];
            for (int i = 0; i < values.Length; i++) values[i] = Int();
            return values;
        }

        private string[] Strings()
        {
            int count = Count(MaxArgs);
            if (count == 0) return Array.Empty<string>();
            var values = new string[count];
            for (int i = 0; i < values.Length; i++) values[i] = Text();
            return values;
        }

        internal Arguments? ReadArguments()
        {
            if (Bounded(1) == 0) return null;
            int numbers = Bounded(255), strings = Bounded(255);
            string[] names = Strings();
            int[] defaults = Words(Count(MaxArgs));
            int[] spec = Words(Count(MaxArgs));
            var stringPages = new string[Count(MaxArgs)][];
            for (int i = 0; i < stringPages.Length; i++) stringPages[i] = Strings();
            var valuePages = new int[Count(MaxArgs)][];
            for (int i = 0; i < valuePages.Length; i++) valuePages[i] = Words(Count(MaxArgs));
            return new Arguments(numbers, strings, names, defaults, spec, stringPages, valuePages);
        }

        private MoveRouteData ReadRoute()
        {
            var route = new MoveRouteData
            {
                AnimationFrequency = Int(), BehaviorOptions = Int(), MoveFrequency = Int(),
                MoveRouteMode = Int(), MoveSpeed = Int(), RouteOptions = Int()
            };
            int count = Count(_remainingCommands, 3);
            _remainingCommands -= count;
            for (int i = 0; i < count; i++)
            {
                route.Commands.Add(new RouteCommand
                {
                    Kind = Int(),
                    U32Args = Words(Count(MaxArgs)),
                    U8Args = Words(Count(MaxArgs))
                });
            }
            return route;
        }

        internal Program ReadProgram(int id, string title)
        {
            uint returnId = Word();
            int selfBase = Int();
            int count = Count(_remainingSlots, 4);
            _remainingSlots -= count;
            var slots = new List<Slot>(count);
            Span<bool> loops = stackalloc bool[MaxNesting];
            int nesting = 0;
            for (int i = 0; i < count; i++)
            {
                int opcode = Int();
                int depth = Bounded(MaxNesting);
                int tag = Bounded(2 * MaxArgs + 1);
                int n = tag >> 1;
                if (n > _data.Length || n > _remainingValues) throw Invalid("parameters");
                _remainingValues -= n;
                slots.Add(Slot.Command(opcode, Words(n), Strings(), depth, (tag & 1) != 0 ? ReadRoute() : null));

                // Bound the open-block scans in Program.FromSlots independently of claimed branch depths.
                if (opcode is 111 or 112 or 102 or 170 or 179)
                {
                    if (nesting == MaxNesting) throw Invalid("block nesting");
                    loops[nesting++] = opcode is 170 or 179;
                }
                else if (opcode is 498 or 499)
                {
                    int top = loops[..nesting].LastIndexOf(opcode == 498);
                    if (top >= 0) nesting = top;
                }
            }
            var program = Program.FromSlots(id, title, slots);
            program.ReturnValueId = returnId;
            program.SelfBase = selfBase;
            return program;
        }

        internal ProgramLoader.ParsedMap ReadMap(int id, string file)
        {
            var map = new MapDefinition
            {
                Id = id, File = file, Name = Text(), Width = Int(), Height = Int(), TilesetId = Int()
            };
            int count = Count(MaxPages, 22);
            var raw = new List<Program>(count);
            var byId = new Dictionary<int, MapEventDef>();
            int remainingPages = MaxPages;
            for (int i = 0; i < count; i++)
            {
                int eventId = Int();
                string title = Text(), name = Text();
                int trigger = Int(), variable = Int(), op = Int(), value = Int();
                int pages = Bounded(ProgramLoader.MaxPagesPerEvent);
                int pageIndex = Int();
                if (pageIndex < -1 || pageIndex >= ProgramLoader.MaxPagesPerEvent) throw Invalid("page number");
                int x = Int(), y = Int();
                var page = new MapEventPage
                {
                    Page = pageIndex, Graphic = Text(), Trigger = MapTriggerExtensions.FromByte(Int()),
                    Direction = Int(), BehaviorOptions = Int(), CollisionWidth = Int(), CollisionHeight = Int(),
                    RealInstructions = Bounded(MaxSlots)
                };
                int conditions = Count(page.Conditions.Length, 4);
                for (int j = 0; j < conditions; j++)
                {
                    var condition = page.Conditions[j];
                    condition.Enabled = Bounded(1) != 0;
                    condition.Operator = Int();
                    condition.Variable = Int();
                    condition.Value = Int();
                }

                var program = ReadProgram(eventId, title);
                program.RunCondition = trigger;
                program.ConditionVariable = variable;
                program.ConditionOperator = op;
                program.ConditionValue = value;
                raw.Add(program);
                int oldSize = byId.TryGetValue(eventId, out var def) ? Math.Max(def.PageCount, def.Pages.Count) : 0;
                int newSize = Math.Max(def?.PageCount ?? pages, pageIndex + 1);
                remainingPages -= Math.Max(0, newSize - oldSize);
                if (remainingPages < 0) throw Invalid("total map pages");
                ProgramLoader.AddMapPage(id, map.Events, byId, program, name, x, y, pages, page);
            }
            foreach (var def in map.Events)
                while (def.Pages.Count < def.PageCount) def.Pages.Add(new MapEventPage());
            return new ProgramLoader.ParsedMap { Id = id, File = file, Definition = map, Events = raw };
        }
    }

    private sealed class Lru<T>(int capacity) where T : class
    {
        private readonly LinkedList<(int Id, T Value)> _recent = new();
        private readonly Dictionary<int, LinkedListNode<(int Id, T Value)>> _items = new();
        internal int Count { get { lock (_items) return _items.Count; } }

        internal T? Get(int id)
        {
            lock (_items)
            {
                if (!_items.TryGetValue(id, out var node)) return null;
                _recent.Remove(node);
                _recent.AddFirst(node);
                return node.Value.Value;
            }
        }

        internal T Put(int id, T value)
        {
            lock (_items)
            {
                if (_items.TryGetValue(id, out var node)) return node.Value.Value;
                if (_items.Count == capacity)
                {
                    _items.Remove(_recent.Last!.Value.Id);
                    _recent.RemoveLast();
                }
                _items.Add(id, _recent.AddFirst((id, value)));
                return value;
            }
        }
    }
}
