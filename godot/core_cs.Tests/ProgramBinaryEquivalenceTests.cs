using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using Lwsmf.Core;
using Xunit;
using static Lwsmf.Core.Tests.AuditTestFixtures;

namespace Lwsmf.Core.Tests;

public sealed class ProgramBinaryEquivalenceTests : IDisposable
{
    private const string FixtureJson = """
    {"common_events":[{"id":5,"title":"wake","run_condition_op_var_val":[2,2,2000007,12],
    "slots":[{"op":121,"params":[2000002,99,0,4]}]},
    {"id":43,"title":"menu",
    "slots":[{"op":210,"params":[500044,0]}]},
    {"id":44,"title":"start",
    "slots":[{"op":210,"params":[500045,0]}]},
    {"id":45,"title":"leaf",
    "slots":[{"op":121,"params":[2000000,17,0,4]}]},
    {"id":46,"title":"named",
    "slots":[{"op":300,"params":[0,0],"strings":["wake"]}]},
    {"id":77,"title":"繰り返し","self_base":601,"return_value_id":4294967294,"run_condition_op_var_val":[1,3,4294967294,2147483648],"args":{"num":2,"str":1,"names":["value","繰り返し"],"defaults":[-1,7],"special_spec":[1,0],"string_pages":[[],["左","右"]],"value_pages":[[0,4294967295],[]]},
    "slots":[{"op":212,"strings":["繰り返し"]},{"op":170},{"op":111,"params":[1,2000001,0,2]},{"op":401,"params":[1]},{"op":102,"strings":["左","右"],"branch_depth":3},{"op":402,"params":[2]},{"op":201,"params":[4294967294],"move_route":{"animation_frequency":1,"behavior_options":2,"move_frequency":3,"move_route_mode":4,"move_speed":5,"route_options":6,"commands":[{"kind":29,"u32_args":[4294967295,2147483648],"u8_args":[255,1]},{"kind":3}]}},{"op":421},{"op":499},{"op":420},{"op":213,"strings":["繰り返し"]},{"op":499},{"op":498},{"op":0}]},
    {"id":78,"title":"ops",
    "slots":[{"op":99},{"op":101},{"op":102},{"op":103},{"op":104},{"op":105},{"op":106},{"op":107},{"op":111},{"op":112},{"op":121},{"op":122},{"op":123},{"op":124},{"op":125},{"op":126},{"op":130},{"op":140},{"op":150},{"op":151},{"op":160},{"op":161},{"op":162},{"op":170},{"op":171},{"op":172},{"op":174},{"op":175},{"op":176},{"op":179},{"op":180},{"op":201},{"op":210},{"op":211},{"op":212},{"op":213},{"op":220},{"op":221},{"op":222},{"op":250},{"op":270},{"op":281},{"op":290},{"op":300},{"op":401},{"op":402},{"op":420},{"op":421},{"op":498},{"op":499},{"op":1000},{"op":7777}]}],
    "maps":[{"id":3,"file":"MapData/Room.mps","name":"部屋","width":24,"height":15,"tileset_id":123,"events":[{"id":8,"title":"gate","x":2,"y":3,"graphic":"hero","direction":8,"features":40,"collision_width":4,"collision_height":2,"page_count":3,"page":1,"trigger":2,"trigger_conditions":[{"enabled":true,"operator_code":2,"variable":2000001,"value":4294967295},{"enabled":false,"operator_code":3,"value":2}],"run_condition_op_var_val":[1,3,2000001,-2],"return_value_id":1,
    "slots":[{"op":180,"params":[2]}],"stats":{"real_instructions":1}},
    {"id":8,"page":0,"page_count":3,"trigger":3,
    "slots":[{"op":0}]},
    {"id":9,"event_name":"empty","trigger":77,"page":0,
    "slots":[]}]},
    {"id":1008,"file":"TitleMap.mps","name":"Title","events":[{"id":2,"title":"menu","trigger":1,
    "slots":[{"op":210,"params":[500043,0]}],"stats":{"real_instructions":1}}]}]}
    """;

    // The converter test checks this byte vector against the Python encoder.
    private const string FixtureBinary = """
    TFdTQklOMDEBAAAAAAAAABIAAAAHAAAAAgAAADwAAAAAAAAA6AAAAAAAAADkAQAAAAAAAAQCAAAAAAAAEAAAAE1hcERhdGEvUm9v
    bS5tcHMMAAAAVGl0bGVNYXAubXBzBAAAAHdha2UEAAAAbWVudQUAAABzdGFydAQAAABsZWFmBQAAAG5hbWVkDAAAAOe5sOOCiui/
    lOOBlwUAAAB2YWx1ZQMAAADlt6YDAAAA5Y+zAwAAAG9wcwYAAADpg6jlsYsEAAAAZ2F0ZQQAAABoZXJvAAAAAAUAAABlbXB0eQUA
    AABUaXRsZQUAAAAEAgAAAAAAABMAAAACAAAAh4QeAAIAAAAMAAAAAgAAACsAAAAXAgAAAAAAABIAAAAAAAAAAAAAAAAAAAAAAAAA
    AwAAACwAAAApAgAAAAAAABIAAAAAAAAAAAAAAAAAAAAAAAAABAAAAC0AAAA7AgAAAAAAABMAAAAAAAAAAAAAAAAAAAAAAAAABQAA
    AC4AAABOAgAAAAAAABEAAAAAAAAAAAAAAAAAAAAAAAAABgAAAE0AAABfAgAAAAAAAJQAAAABAAAA/v///wMAAAAAAACABwAAAE4A
    AADzAgAAAAAAAP0AAAAAAAAAAAAAAAAAAAAAAAAACwAAAAMAAADwAwAAAAAAAG0AAADwAwAAXQQAAAAAAAAoAAAAAP////8P2AQB
    eQAIgol6YwAEAAD/////D9gEAdIBAATMwh4AAAD/////D9gEAdIBAATNwh4AAAD/////D9gEAXkACICJehEABAAA/////w/YBAGs
    AgAEAAABAgECAQIIBwL/////DwcCAQACAAIJCgICAP////8PAP7///8P2QQO1AEAAAEHqgEAAABvAAgBgYl6AAIAkQMAAgEAZgMA
    AgkKkgMAAgIAyQEAA/7///8PAAECAwQFBgIdAv////8PgICAgAgC/wEBAwAApQMAAADzAwAAAKQDAAAA1QEAAAEH8wMAAADyAwAA
    AAAAAAAA/////w/YBDRjAAAAZQAAAGYAAABnAAAAaAAAAGkAAABqAAAAawAAAG8AAABwAAAAeQAAAHoAAAB7AAAAfAAAAH0AAAB+
    AAAAggEAAACMAQAAAJYBAAAAlwEAAACgAQAAAKEBAAAAogEAAACqAQAAAKsBAAAArAEAAACuAQAAAK8BAAAAsAEAAACzAQAAALQB
    AAAAyQEAAADSAQAAANMBAAAA1AEAAADVAQAAANwBAAAA3QEAAADeAQAAAPoBAAAAjgIAAACZAgAAAKICAAAArAIAAACRAwAAAJID
    AAAApAMAAAClAwAAAPIDAAAA8wMAAADoBwAAAOE8AAAADBgPewMIDQ0BgYl6A/7///8PAwECAw4CCCgEAgECAQKBiXr/////DwAD
    AAIBZAG0AQACAgAIDw8AAAAAAwAAAA8DAgAAAAAA/////w9kAQAAAAAJDxAAAAAAAQAAAA9NAgAAAAAA/////w9kABEAAAABAgMD
    AAAAAAEAAAAPAQIAAAABAP////8PZAHSAQAEy8IeAAA=
    """;

    private readonly string _dir = CreateTempDir("program_binary");
    private string JsonPath => Path.Combine(_dir, "programs.json");
    private string BinaryPath => Path.Combine(_dir, "programs.lwsbin");

    public ProgramBinaryEquivalenceTests()
    {
        ProgramLoader.ClearCache();
        ProgramLoader.ClearModOverlay();
        File.WriteAllText(JsonPath, FixtureJson);
        File.WriteAllBytes(BinaryPath, Convert.FromBase64String(FixtureBinary));
    }

    public void Dispose()
    {
        ProgramLoader.ClearModOverlay();
        ProgramLoader.ClearCache();
        Directory.Delete(_dir, recursive: true);
    }

    [Fact]
    public void WarmMapByIdSharesOnlyTheRequestedBinaryRecordAndHonorsOverlayChanges()
    {
        Assert.False(ProgramLoader.WarmMapById(JsonPath, 0));
        Assert.Equal(0, ProgramLoader.CachedArtifactCount);
        var index = ProgramLoader.LoadBootIndex(JsonPath)!;
        Assert.False(ProgramLoader.WarmMapById(JsonPath, 99999));
        var overlay = new ModProgramOverlay();
        var mod = new MapDefinition { Id = 3, File = "Room.mps", Name = "override" };
        overlay.Maps.Add(new WolfParsedMap { Id = mod.Id, File = mod.File, Definition = mod });
        ProgramLoader.SetModOverlay(overlay);
        Assert.True(ProgramLoader.WarmMapById(JsonPath, 3));
        Assert.Same(mod, ProgramLoader.LoadMap(JsonPath, "", 3));
        Assert.Equal(0, index.LoadedMapCount);
        long oldGeneration = ProgramLoader.CacheGeneration;
        ProgramLoader.ClearModOverlay();
        Assert.False(ProgramLoader.WarmMapById(BinaryPath, 3, oldGeneration));
        Assert.Equal(0, index.LoadedMapCount);
        Assert.True(ProgramLoader.WarmMapById(JsonPath, 3));
        Assert.Equal(1, index.LoadedMapCount);
        Assert.Equal(0, index.LoadedCommonCount);
        var room = index.ReadMap("", 3)!;
        Assert.Same(room.Definition, ProgramLoader.LoadMap(JsonPath, "Room.mps"));
        Assert.Same(room.Events[0], ProgramLoader.LoadMapEvent(BinaryPath, "Room.mps", 8));
        Assert.Equal(1, index.LoadedMapCount);
        ProgramLoader.ClearCache();
        Assert.Equal(0, ProgramLoader.LoadBootIndex(JsonPath)!.LoadedMapCount);
    }

    [Fact]
    public void WarmMapByIdHydratesOnlyTheTargetInTheFinalJsonMapsArray()
    {
        File.Delete(BinaryPath);
        // An invalid unrelated event body makes any eager parse of the whole artifact fail.
        string json = FixtureJson.Replace("\"maps\":[", """
            "maps":[{"id":3,"file":"ignored.mps"}],
            "maps":[{"id":7,"file":"later.mps","events":[{"id":"invalid"}]},
            """);
        File.WriteAllText(JsonPath, json);
        var common = ProgramLoader.PreloadCommonEventsForBoot(JsonPath);
        var title = ProgramLoader.LoadMap(JsonPath, "TitleMap.mps");
        Assert.NotNull(title);
        Assert.True(ProgramLoader.WarmMapById(JsonPath, 3));
        var room = ProgramLoader.LoadMap(JsonPath, "", 3);
        Assert.NotNull(room);
        Assert.Same(room.Events[0].Pages[1].Program, ProgramLoader.LoadMapEvents(JsonPath, "Room.mps")[0]);
        Assert.Same(room, ProgramLoader.LoadMap(JsonPath, "Room.mps"));
        Assert.False(ProgramLoader.WarmMapById(JsonPath, 7));
        Assert.Same(title, ProgramLoader.LoadMap(JsonPath, "TitleMap.mps"));
        Assert.Same(common[5], ProgramLoader.PreloadCommonEventsForBoot(JsonPath)[5]);
        Assert.Same(room, ProgramLoader.LoadMap(JsonPath, "", 3));
    }

    [Fact]
    public void InvalidatedMapWarmCannotPublishItsDeferredJsonBody()
    {
        File.Delete(BinaryPath);
        ProgramLoader.PreloadCommonEventsForBoot(JsonPath);
        try
        {
            ProgramLoader.BeforeArtifactPublish = _ => ProgramLoader.ClearCache();
            Assert.False(ProgramLoader.WarmMapById(JsonPath, 3));
            Assert.Equal(0, ProgramLoader.CachedArtifactCount);
        }
        finally
        {
            ProgramLoader.BeforeArtifactPublish = null;
        }
        Assert.True(ProgramLoader.WarmMapById(JsonPath, 3));
        Assert.Equal("gate", ProgramLoader.LoadMapEvent(JsonPath, "Room.mps", 8)!.Title);
    }

    [Fact]
    public void SyntheticRecordsMatchStreamingAndKeepArgumentMetadata()
    {
        CompareArtifacts(JsonPath, BinaryPath, 7, 2);
        var index = ProgramBinaryCodec.LoadBootIndex(BinaryPath);
        var entry = index.ReadCommon(77)!;
        var args = Assert.IsType<ProgramBinaryCodec.Arguments>(entry.Args);
        Assert.Equal(2, args.NumericCount);
        Assert.Equal(1, args.StringCount);
        Assert.Equal(new[] { "value", "繰り返し" }, args.Names);
        Assert.Equal(new[] { -1, 7 }, args.Defaults);
        Assert.Equal(new[] { 1, 0 }, args.SpecialSpec);
        Assert.Empty(args.StringPages[0]);
        Assert.Equal(new[] { "左", "右" }, args.StringPages[1]);
        Assert.Equal(new[] { 0, -1 }, args.ValuePages[0]);
        Assert.Empty(args.ValuePages[1]);
        Assert.Same(entry.Program.Title, entry.Program.Slots[0].Strings[0]);
        Assert.Same(entry.Program.Title, args.Names[1]);
    }

    [Fact]
    public void LocalProgramsMatchStreamingAcrossEveryEventAndMap()
    {
        string dir = Path.Combine(FindGodotRoot(), "..", "game_data");
        string json = Path.Combine(dir, "programs.json");
        string binary = Path.Combine(dir, "programs.lwsbin");
        if (!File.Exists(json) || !File.Exists(binary)) return;
        var index = ProgramLoader.LoadBootIndex(binary)!;
        Assert.Equal(0, index.LoadedCommonCount);
        var boot = ProgramLoader.PreloadCommonEventsForBoot(binary);
        Assert.Equal(550, boot.Count);
        Assert.Equal(new[] { 38, WolfIds.TitleMenu, 549 }, boot.Values.Where(p => p.Len != 0).Select(p => p.Id));
        Assert.Equal(3, index.LoadedCommonCount);
        Assert.Equal(0, index.LoadedMapCount);
        var expected = AutoEvents.FromPrograms(ProgramLoader.LoadCommonEvents(json, forceJson: true).Values);
        var actual = AutoEvents.FromPrograms(boot.Values);
        Assert.Equal(expected.Events.Select(Gate), actual.Events.Select(Gate));
        Assert.Equal(3, index.LoadedCommonCount);
        Assert.NotNull(ProgramLoader.LoadMapEvent(binary, "TitleMap.mps", 2));
        Assert.Equal(1, index.LoadedMapCount);
        CompareArtifacts(json, binary, 550, 9);

        static object Gate(AutoEvent e) => (e.Id, e.Title, e.Operator, e.Variable, e.Value, e.ResumeOnLoad, e.IsParallel);
    }

    private static EventVm Register(Dictionary<int, Program> events)
    {
        var vm = new EventVm { ResumeOnChildReturn = true };
        foreach (var program in events.Values) vm.RegisterProgram(program);
        return vm;
    }

    [Fact]
    public void BootRegistersHeadersAndOnlyDecodesTitleCallClosureUntilFirstUse()
    {
        var index = ProgramLoader.LoadBootIndex(JsonPath)!;
        Assert.Same(index, ProgramLoader.LoadBootIndex(BinaryPath));
        Assert.Equal(7, index.CommonCount);
        Assert.Equal(2, index.MapCount);
        Assert.Equal(0, index.LoadedCommonCount);
        Assert.Equal(0, index.LoadedMapCount);
        var boot = ProgramLoader.PreloadCommonEventsForBoot(JsonPath);
        var vm = Register(boot);
        var auto = AutoEvents.FromPrograms(vm.Programs.Values);
        var gate = Assert.Single(auto.Events);
        Assert.Equal((5, "wake", 2, 2000007, 12), (gate.Id, gate.Title, gate.Operator, gate.Variable, gate.Value));
        Assert.Equal(3, index.LoadedCommonCount);
        Assert.Equal(0, index.LoadedMapCount);
        Assert.Equal(new[] { 43, 44, 45 }, boot.Values.Where(p => p.Len != 0).Select(p => p.Id));
        var reference = Register(ProgramLoader.LoadCommonEvents(JsonPath, forceJson: true));
        foreach (var machine in new[] { vm, reference })
        {
            machine.CreateInstance(WolfIds.TitleMenu);
            machine.StepFrame();
            Assert.Equal(17, machine.Vars.Get(0));
            machine.CreateInstance(Program.FromSlots(900, "caller", [Slot.Command(210, [500046, 0])]));
            machine.StepFrame();
            Assert.Equal(99, machine.Vars.Get(2));
            Assert.Empty(machine.Instances);
            Assert.Equal(0, machine.RejectedSpawnCount);
            Assert.False(machine.Faulted);
        }
        Assert.Equal(5, index.LoadedCommonCount);
        Assert.Same(vm.GetProgramByTitle("wake"), ProgramLoader.LoadSingleCommonEvent(JsonPath, 5));
        Assert.Same(vm.Programs[77], ProgramLoader.LoadSingleCommonEvent(BinaryPath, 77));
        Assert.True(vm.Programs.TryGetValue(77, out var direct));
        Assert.NotEmpty(direct!.Slots);
        Assert.Equal(6, index.LoadedCommonCount);
        Assert.Null(ProgramLoader.LoadSingleCommonEvent(JsonPath, 999));
        Assert.Null(ProgramLoader.LoadMap(JsonPath, "", 123456));
        Assert.Equal(0, index.LoadedMapCount);
        var room = ProgramLoader.LoadMap(JsonPath, "", 3);
        Assert.NotNull(room);
        Assert.Same(room, ProgramLoader.LoadMap(BinaryPath, "ROOM.mps"));
        Assert.Same(room.Events[0].Pages[1].Program, ProgramLoader.LoadMapEvents(JsonPath, "Room.mps")[0]);
        Assert.Equal(1, index.LoadedMapCount);
    }

    [Fact]
    public void AutoSyncAndKeyedLookupsKeepTheirOriginalArtifactAfterEviction()
    {
        var vm = Register(ProgramLoader.PreloadCommonEventsForBoot(BinaryPath));
        var index = ProgramLoader.LoadBootIndex(BinaryPath)!;
        var auto = AutoEvents.FromPrograms(vm.Programs.Values);
        Assert.Equal(0, auto.Sync(vm).Started);
        Assert.Equal(3, index.LoadedCommonCount);
        ProgramLoader.ClearCache();
        vm.Vars.Set(7, 12);
        Assert.Equal(1, auto.Sync(vm).Started);
        Assert.Equal(4, index.LoadedCommonCount);
        vm.StepFrame();
        Assert.Equal(99, vm.Vars.Get(2));
        Assert.Equal(601, vm.GetProgram(77)!.SelfBase);
        Assert.Equal(0, ProgramLoader.CachedArtifactCount);
    }

    [Fact]
    public void BinaryOnlyBootResolvesTheCanonicalJsonPathForEventsAndMaps()
    {
        File.Delete(JsonPath);
        Assert.Equal(BinaryPath, Assert.Single(Directory.GetFiles(_dir)));
        Assert.True(ProgramLoader.Exists(JsonPath));
        var boot = ProgramLoader.PreloadCommonEventsForBoot(JsonPath);
        Assert.Equal(7, boot.Count);
        Assert.Equal("menu", boot[WolfIds.TitleMenu].Title);
        Assert.NotEmpty(boot[WolfIds.TitleMenu].Slots);
        var ids = ProgramLoader.GetBaseMapIdsByFileName(JsonPath);
        Assert.Equal(1008, ids["TitleMap.mps"]);
        Assert.Equal(3, ids["Room.mps"]);
        Assert.Equal(1008, ProgramLoader.LoadMap(JsonPath, "TitleMap.mps")!.Id);
        Assert.Equal("gate", ProgramLoader.LoadMapEvent(JsonPath, "Room.mps", 8)!.Title);
    }

    [Fact]
    public void WarmupKeepsUnrelatedRecordsDeferredAndSupportsBinaryOnlyInstallations()
    {
        File.Delete(JsonPath);
        Assert.True(ProgramLoader.Exists(JsonPath));
        var index = ProgramLoader.LoadBootIndex(JsonPath)!;
        Assert.Equal(0, index.LoadedCommonCount);
        Assert.Equal(0, index.LoadedMapCount);
        Assert.True(ProgramLoader.WarmDeferredMaps(JsonPath));
        Assert.Equal(0, index.LoadedCommonCount);
        Assert.Equal(0, index.LoadedMapCount);
        Assert.Equal(3, ProgramLoader.GetBaseMapIdsByFileName(JsonPath)["room.mps"]);
        Assert.Equal(3, ProgramLoader.LoadMap(JsonPath, "room.mps")!.Id);
        Assert.Equal(1, index.LoadedMapCount);
        Assert.Equal(0, index.LoadedCommonCount);
    }

    [Fact]
    public void JsonWarmupSharesBootProgramsUntilTheArtifactChanges()
    {
        File.Delete(BinaryPath);
        var boot = ProgramLoader.PreloadCommonEventsForBoot(JsonPath);
        var vm = Register(boot);
        boot.Clear();

        var replacement = Program.FromSlots(5, "override", []);
        ProgramLoader.SetModOverlay(new ModProgramOverlay { CommonEvents = new() { [5] = replacement } });
        Assert.True(ProgramLoader.WarmDeferredMaps(JsonPath));
        Assert.Same(replacement, ProgramLoader.LoadSingleCommonEvent(JsonPath, 5));
        ProgramLoader.ClearModOverlay();

        Assert.Equal("gate", ProgramLoader.LoadMapEvent(JsonPath, "Room.mps", 8)!.Title);
        var warmed = ProgramLoader.LoadCommonEvents(JsonPath);
        Assert.Equal(7, warmed.Count);
        foreach (var (id, program) in warmed)
            Assert.Same(vm.GetProgram(id), program);

        DateTime modified = File.GetLastWriteTimeUtc(JsonPath);
        File.WriteAllText(JsonPath, FixtureJson.Replace("wake", "dawn"));
        File.SetLastWriteTimeUtc(JsonPath, modified.AddMinutes(1));
        Assert.Equal("dawn", ProgramLoader.LoadSingleCommonEvent(JsonPath, 5)!.Title);
        Assert.Equal("wake", vm.GetProgram(5)!.Title);
    }

    [Fact]
    public void SiblingSelectionHonorsNewerJsonBrotliAndModOverrides()
    {
        const string changed = """{"common_events":[{"id":5,"title":"changed","slots":[]}],"maps":[]}""";
        File.WriteAllText(JsonPath, changed);
        DateTime modified = File.GetLastWriteTimeUtc(BinaryPath);
        File.SetLastWriteTimeUtc(JsonPath, modified.AddMinutes(-1));
        Assert.Equal("wake", ProgramLoader.LoadSingleCommonEvent(JsonPath, 5)!.Title);
        Assert.Equal("changed", ProgramLoader.LoadSingleCommonEvent(JsonPath, 5, forceJson: true)!.Title);
        File.SetLastWriteTimeUtc(JsonPath, modified.AddMinutes(1));
        Assert.Equal("changed", ProgramLoader.LoadSingleCommonEvent(JsonPath, 5)!.Title);
        Assert.Equal("wake", ProgramLoader.LoadSingleCommonEvent(BinaryPath, 5)!.Title);
        File.Delete(JsonPath);
        using (var stream = new BrotliStream(File.Create(JsonPath + ".br"), CompressionLevel.Fastest))
            stream.Write(Encoding.UTF8.GetBytes(changed));
        File.SetLastWriteTimeUtc(JsonPath + ".br", modified.AddMinutes(1));
        Assert.Equal("changed", ProgramLoader.LoadSingleCommonEvent(JsonPath, 5)!.Title);
        File.SetLastWriteTimeUtc(JsonPath + ".br", modified.AddMinutes(-1));
        Assert.Equal("wake", ProgramLoader.LoadSingleCommonEvent(JsonPath, 5)!.Title);

        var replacement = Program.FromSlots(5, "override", []);
        var overlay = new ModProgramOverlay { CommonEvents = new() { [5] = replacement } };
        var map = new MapDefinition { Id = 3, File = "Room.mps", Name = "override" };
        overlay.Maps.Add(new WolfParsedMap { Id = 3, File = map.File, Definition = map });
        ProgramLoader.SetModOverlay(overlay);
        Assert.Same(replacement, ProgramLoader.PreloadCommonEventsForBoot(JsonPath)[5]);
        Assert.Same(replacement, ProgramLoader.LoadSingleCommonEvent(BinaryPath, 5));
        Assert.Null(ProgramLoader.LoadSingleCommonEvent(JsonPath, 43));
        Assert.Same(map, ProgramLoader.LoadMap(JsonPath, "", 3));
        Assert.Equal(1008, ProgramLoader.LoadMap(JsonPath, "TitleMap.mps")!.Id);
        ProgramLoader.ClearModOverlay();
        File.Delete(BinaryPath);
        Assert.Equal("changed", ProgramLoader.LoadSingleCommonEvent(JsonPath, 5)!.Title);
    }

    [Fact]
    public void IndexRejectsMalformedHeadersPoolsAndExtents()
    {
        byte[] original = File.ReadAllBytes(BinaryPath);
        int events = (int)BinaryPrimitives.ReadUInt64LittleEndian(original.AsSpan(36));
        int maps = (int)BinaryPrimitives.ReadUInt64LittleEndian(original.AsSpan(44));
        foreach (int size in new[] { 0, 8, 59, events - 1, maps, original.Length - 1 })
        {
            File.WriteAllBytes(BinaryPath, original[..size]);
            Assert.Throws<InvalidDataException>(() => ProgramBinaryCodec.LoadBootIndex(BinaryPath));
        }
        foreach (int field in new[] { 0, 8, 12, 16, 20, 24, 28, 36, 44, 52, 60, 64,
                                      events, events + 4, events + 12, events + 32, maps, maps + 4, maps + 12 })
        {
            byte[] corrupt = (byte[])original.Clone();
            BinaryPrimitives.WriteInt32LittleEndian(corrupt.AsSpan(field),
                field == events || field == maps ? int.MaxValue : -1);
            File.WriteAllBytes(BinaryPath, corrupt);
            Assert.Throws<InvalidDataException>(() => ProgramBinaryCodec.LoadBootIndex(BinaryPath));
        }
    }

    [Fact]
    public void InvalidDeferredBodiesAreRejectedOnlyWhenAddressedAndNeverCached()
    {
        byte[] bytes = File.ReadAllBytes(BinaryPath);
        var header = ProgramBinaryCodec.LoadBootIndex(BinaryPath).Headers.Single(h => h.Id == 46);
        int maps = (int)BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(44));
        int room = (int)BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(maps + 4));
        bytes[room] = 127;
        bytes[(int)header.Body.Offset + header.Body.Length - 1] = 127;
        File.WriteAllBytes(BinaryPath, bytes);
        var index = ProgramLoader.LoadBootIndex(BinaryPath)!;
        Assert.Equal(7, ProgramLoader.PreloadCommonEventsForBoot(BinaryPath).Count);
        Assert.NotNull(ProgramLoader.LoadMap(JsonPath, "TitleMap.mps"));
        Assert.Throws<InvalidDataException>(() => ProgramLoader.LoadMap(JsonPath, "", 3));
        Assert.Throws<InvalidDataException>(() => ProgramLoader.LoadSingleCommonEvent(BinaryPath, 46));
        Assert.Equal(3, index.LoadedCommonCount);
        Assert.Equal(1, index.LoadedMapCount);
        int body = (int)header.Body.Offset;
        byte[] original = Convert.FromBase64String(FixtureBinary);
        foreach (int pos in new[] { body + 1, body + 8 })
        {
            byte[] malformed = (byte[])original.Clone();
            malformed.AsSpan(pos, 5).Fill(255);
            File.WriteAllBytes(BinaryPath, malformed);
            var invalid = ProgramBinaryCodec.LoadBootIndex(BinaryPath);
            Assert.Throws<InvalidDataException>(() => invalid.ReadCommon(46));
        }
        original[body + 8] = 0;
        File.WriteAllBytes(BinaryPath, original);
        Assert.Throws<InvalidDataException>(() => ProgramBinaryCodec.LoadBootIndex(BinaryPath).ReadCommon(46));
    }

    private GameSession LoadTitleMap(TestVmSession host)
    {
        foreach (var program in ProgramLoader.PreloadCommonEventsForBoot(BinaryPath).Values)
            host.Vm.RegisterProgram(program);
        string slot = Path.Combine(_dir, "save_01.json");
        SaveCodec.Write(slot, new SaveState { MapId = 1008, MapFile = "TitleMap.mps" });
        var session = new GameSession(host, new TestGameView(), BinaryPath, slot);
        Assert.True(session.LoadGame());
        return session;
    }

    [Fact]
    public void CompletedSinglePageAutorunDoesNotRestartAfterReload()
    {
        var host = new TestVmSession();
        var session = LoadTitleMap(host);
        host.Vm.StepFrame();
        session.MapRuntime!.StartPending(host.Vm);
        Assert.Equal(17, host.Vm.Vars.Get(0));
        Assert.Empty(host.Vm.Instances);

        Assert.True(session.SaveGame());
        Assert.True(session.LoadGame());
        Assert.Empty(host.Vm.Instances);
        Assert.Equal(1, Assert.Single(session.MapRuntime!.Events).Starts);
    }

    [Fact]
    public void MalformedDeferredCommonEventLeavesLiveSessionIntactOnLoad()
    {
        byte[] bytes = File.ReadAllBytes(BinaryPath);
        var body = ProgramBinaryCodec.LoadBootIndex(BinaryPath).Headers.Single(h => h.Id == 46).Body;
        bytes[(int)body.Offset + body.Length - 1] = 127;
        File.WriteAllBytes(BinaryPath, bytes);

        var host = new TestVmSession();
        var session = LoadTitleMap(host);
        var running = Assert.Single(host.Vm.Instances);
        host.Vm.Vars.Set(0, 42);
        string slot = Path.Combine(_dir, "save_02.json");
        SaveCodec.Write(slot, new SaveState
        {
            MapId = 3, MapFile = "MapData/Room.mps", Vars = [99],
            Instances = [new SavedInstance { Id = 1, EventId = 46 }]
        });

        Assert.False(session.LoadGameFrom(slot));
        Assert.Equal(SaveReadStatus.CorruptOrInvalid, session.LastLoadStatus);
        Assert.Equal(1008, session.MapData!.Id);
        Assert.Equal(42, host.Vm.Vars.Get(0));
        Assert.Same(running, Assert.Single(host.Vm.Instances));
    }

    private static void CompareArtifacts(string json, string binary, int events, int maps)
    {
        var expected = ProgramLoader.LoadCommonEvents(json, forceJson: true);
        var actual = ProgramLoader.LoadCommonEvents(binary);
        Assert.Equal(events, expected.Count);
        Assert.Equal(events, actual.Count);
        foreach (var pair in expected) EqualProgram(pair.Value, actual[pair.Key]);
        var names = ProgramLoader.GetBaseMapIdsByFileName(json, forceJson: true);
        var files = ProgramLoader.GetBaseMapIdsByFileName(binary);
        Assert.Equal(maps, names.Count);
        Assert.Equal(maps, files.Count);
        foreach (var (file, id) in names)
        {
            Assert.Equal(id, files[file]);
            var reference = ProgramLoader.LoadMap(json, file, id, forceJson: true)!;
            var decoded = ProgramLoader.LoadMap(binary, "", id)!;
            Assert.Same(decoded, ProgramLoader.LoadMap(binary, file));
            EqualMap(reference, decoded);
            var raw = ProgramLoader.LoadMapEvents(json, file, id, forceJson: true);
            var programs = ProgramLoader.LoadMapEvents(binary, file, id);
            Assert.Equal(raw.Count, programs.Count);
            for (int i = 0; i < raw.Count; i++) EqualProgram(raw[i], programs[i]);
        }
    }

    private static void EqualProgram(Program a, Program b)
    {
        Assert.Equal((a.Id, a.Title, a.SelfBase, a.ReturnValueId), (b.Id, b.Title, b.SelfBase, b.ReturnValueId));
        Assert.Equal((a.RunCondition, a.ConditionOperator, a.ConditionVariable, a.ConditionValue),
                     (b.RunCondition, b.ConditionOperator, b.ConditionVariable, b.ConditionValue));
        Assert.Equal(a.Len, b.Len);
        Assert.Equal(a.ControlMap.Length, b.ControlMap.Length);
        Assert.Equal(a.Labels.OrderBy(p => p.Key), b.Labels.OrderBy(p => p.Key));
        Assert.Equal(a.Blocks.Count, b.Blocks.Count);
        for (int i = 0; i < a.Blocks.Count; i++)
        {
            var x = a.Blocks[i];
            var y = b.Blocks[i];
            Assert.Equal((x.Head, x.Kind, x.ElsePc, x.CancelPc, x.EndPc),
                         (y.Head, y.Kind, y.ElsePc, y.CancelPc, y.EndPc));
            Assert.Equal(x.Cases, y.Cases);
        }
        for (int i = 0; i < a.Len; i++)
        {
            Assert.Equal((a.ControlMap[i].Kind, a.ControlMap[i].BlockIndex),
                         (b.ControlMap[i].Kind, b.ControlMap[i].BlockIndex));
            var x = a.Slots[i];
            var y = b.Slots[i];
            Assert.Equal((x.Opcode, x.BranchDepth), (y.Opcode, y.BranchDepth));
            Assert.Equal(x.Params, y.Params);
            Assert.Equal(x.Strings, y.Strings);
            if (x.MoveRoute == null) Assert.Null(y.MoveRoute);
            else EqualRoute(x.MoveRoute, Assert.IsType<MoveRouteData>(y.MoveRoute));
        }
    }

    private static void EqualRoute(MoveRouteData a, MoveRouteData b)
    {
        Assert.Equal((a.AnimationFrequency, a.BehaviorOptions, a.MoveFrequency, a.MoveRouteMode, a.MoveSpeed, a.RouteOptions),
                     (b.AnimationFrequency, b.BehaviorOptions, b.MoveFrequency, b.MoveRouteMode, b.MoveSpeed, b.RouteOptions));
        Assert.Equal(a.Commands.Count, b.Commands.Count);
        for (int i = 0; i < a.Commands.Count; i++)
        {
            Assert.Equal(a.Commands[i].Kind, b.Commands[i].Kind);
            Assert.Equal(a.Commands[i].U32Args, b.Commands[i].U32Args);
            Assert.Equal(a.Commands[i].U8Args, b.Commands[i].U8Args);
        }
    }

    private static void EqualMap(MapDefinition a, MapDefinition b)
    {
        Assert.Equal((a.Id, a.File, a.Name, a.Width, a.Height, a.TilesetId),
                     (b.Id, b.File, b.Name, b.Width, b.Height, b.TilesetId));
        Assert.Equal(a.Events.Count, b.Events.Count);
        for (int i = 0; i < a.Events.Count; i++)
        {
            var x = a.Events[i];
            var y = b.Events[i];
            Assert.Equal((x.Id, x.Name, x.X, x.Y, x.Graphic, x.PageCount, x.Pages.Count),
                         (y.Id, y.Name, y.X, y.Y, y.Graphic, y.PageCount, y.Pages.Count));
            for (int j = 0; j < x.Pages.Count; j++)
            {
                var p = x.Pages[j];
                var q = y.Pages[j];
                Assert.Equal((p.Page, p.Trigger, p.Direction, p.Graphic, p.RealInstructions),
                             (q.Page, q.Trigger, q.Direction, q.Graphic, q.RealInstructions));
                Assert.Equal((p.BehaviorOptions, p.CollisionWidth, p.CollisionHeight),
                             (q.BehaviorOptions, q.CollisionWidth, q.CollisionHeight));
                Assert.Equal(p.Conditions.Length, q.Conditions.Length);
                for (int k = 0; k < p.Conditions.Length; k++)
                {
                    var u = p.Conditions[k];
                    var v = q.Conditions[k];
                    Assert.Equal((u.Enabled, u.Operator, u.Variable, u.Value),
                                 (v.Enabled, v.Operator, v.Variable, v.Value));
                }
                if (p.Program == null) Assert.Null(q.Program);
                else EqualProgram(p.Program, Assert.IsType<Program>(q.Program));
            }
        }
    }
}
