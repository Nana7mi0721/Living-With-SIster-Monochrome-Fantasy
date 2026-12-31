using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Lwsmf.Core;
using Xunit;
using static Lwsmf.Core.Tests.AuditTestFixtures;

[assembly: Xunit.CollectionBehavior(DisableTestParallelization = true)]

namespace Lwsmf.Core.Tests;

public sealed class ProgramLoaderModCacheTests
{
    private const string ActiveProfileHash = "0123456789abcdef";

    private const string SampleProgramsJson = """
    {
      "common_events": [
        {
          "id": 1,
          "title": "Boot",
          "slots": [
            { "op": 101, "params": [1], "strings": ["vanilla"], "branch_depth": 0 }
          ]
        }
      ],
      "maps": [
        { "id": 2, "file": "Map002.mps", "name": "Room", "width": 10, "height": 10, "tileset_id": 0, "events": [] },
        { "id": 1008, "file": "TitleMap.mps", "name": "Title", "width": 10, "height": 10, "tileset_id": 0, "events": [] }
      ]
    }
    """;

    private const string SampleMapTilesJson = """
    {
      "tilesets": [],
      "maps": [
        { "id": 2, "file": "MapData/Map002.mps", "width": 10, "height": 10, "tileset_id": 0, "has_tile_data": false, "layers": [] },
        { "id": 1008, "file": "TitleMap.mps", "width": 10, "height": 10, "tileset_id": 0, "has_tile_data": false, "layers": [] }
      ]
    }
    """;

    private static string? PrepareModCacheDirectory(string cacheRoot, string profileHash)
    {
        MethodInfo method = typeof(WolfDataLoader).GetMethod(
            "PrepareCacheDirectory",
            BindingFlags.NonPublic | BindingFlags.Static)!;
        return (string?)method.Invoke(null, [cacheRoot, profileHash]);
    }

    private static bool TryCreateDirectoryLink(string linkPath, string targetPath)
    {
        try
        {
            Directory.CreateSymbolicLink(linkPath, targetPath);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return false;
        }
    }

    private static void WriteWolfTStr(BinaryWriter writer, string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        writer.Write((uint)(bytes.Length + 1));
        writer.Write(bytes);
        writer.Write((byte)0);
    }

    private static void WriteModSlots(BinaryWriter writer, IReadOnlyList<int> opcodes)
    {
        writer.Write((uint)opcodes.Count);
        for (int i = 0; i < opcodes.Count; i++)
        {
            writer.Write((byte)1);
            writer.Write((uint)opcodes[i]);
            writer.Write((byte)0);
            writer.Write((byte)0);
            writer.Write((byte)0);
        }
    }

    private static byte[] BuildCommonEventWithSlots(IReadOnlyList<int> opcodes)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        writer.Write(new byte[] { 0x00, 0x57, 0x00, 0x00, 0x4F, 0x4C });
        writer.Write((byte)0x55);
        writer.Write(new byte[] { (byte)'F', (byte)'C', 0x00 });
        writer.Write((byte)0xC9);
        writer.Write((uint)1);
        writer.Write((byte)0x8E);
        writer.Write((uint)1);
        writer.Write((byte)0);
        writer.Write((uint)0);
        writer.Write((uint)0);
        writer.Write((byte)0);
        writer.Write((byte)0);
        WriteWolfTStr(writer, "Nested");
        WriteModSlots(writer, opcodes);
        writer.Write(new byte[] { 0x01, 0x00, 0x00, 0x00, 0x00 });
        WriteWolfTStr(writer, "");
        writer.Write((byte)0x8F);
        writer.Write((uint)0);
        writer.Write((uint)0);
        writer.Write((uint)0);
        writer.Write((uint)0);
        writer.Write((uint)0);
        writer.Write((byte)0x90);
        writer.Write((uint)0);
        for (int i = 0; i < 100; i++) WriteWolfTStr(writer, "");
        writer.Write((byte)0x91);
        writer.Write(new byte[] { 0x01, 0x00, 0x00, 0x00, 0x00 });
        writer.Write((byte)0x92);
        WriteWolfTStr(writer, "");
        writer.Write(Program.NoReturnValue);
        writer.Write((byte)0x92);
        writer.Write((byte)0x90);
        writer.Flush();
        return stream.ToArray();
    }

    private static byte[] BuildMapWithSlots(IReadOnlyList<int> opcodes)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        writer.Write(new byte[]
        {
            0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
            (byte)'W', (byte)'O', (byte)'L', (byte)'F', (byte)'M', 0
        });
        writer.Write((byte)0x55);
        writer.Write(new byte[] { 0, 0, 0 });
        writer.Write((uint)100);
        writer.Write((byte)0x65);
        WriteWolfTStr(writer, "NestedMap");
        writer.Write((uint)0);
        writer.Write((uint)1);
        writer.Write((uint)1);
        writer.Write((uint)1);
        writer.Write(uint.MaxValue);
        writer.Write((byte)0x6F);
        writer.Write((uint)12345);
        writer.Write((uint)1);
        WriteWolfTStr(writer, "NestedEvent");
        writer.Write((uint)0);
        writer.Write((uint)0);
        writer.Write((uint)1);
        writer.Write((uint)0);
        writer.Write((byte)0x79);
        writer.Write((uint)0);
        WriteWolfTStr(writer, "");
        writer.Write(new byte[5]);
        writer.Write(new byte[4]);
        for (int i = 0; i < 4; i++) writer.Write((uint)0);
        for (int i = 0; i < 4; i++) writer.Write(0);
        writer.Write(new byte[6]);
        writer.Write((uint)0);
        WriteModSlots(writer, opcodes);
        writer.Write((uint)0);
        writer.Write(new byte[3]);
        writer.Write((byte)0x7A);
        writer.Write((byte)0x70);
        writer.Write((byte)0x66);
        writer.Flush();
        return stream.ToArray();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task InvalidatedParseCannotRepopulateTheArtifactCache(bool deferred, bool metadataOnly)
    {
        string dir = CreateTempDir("artifact_publish");
        string path = Path.Combine(dir, "programs.json");
        using var release = new ManualResetEventSlim();
        var parsed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var timeout = TimeSpan.FromSeconds(10);
        ProgramLoader.ClearCache();
        ProgramLoader.ClearModOverlay();
        File.WriteAllText(path, SampleProgramsJson);
        DateTime stamp = File.GetLastWriteTimeUtc(path);
        ProgramLoader.BeforeArtifactPublish = _ =>
        {
            parsed.SetResult();
            Assert.True(release.Wait(timeout));
        };
        var old = Task.Run(() => deferred ? ProgramLoader.PreloadCommonEventsForBoot(path) : ProgramLoader.LoadCommonEvents(path));
        try
        {
            await parsed.Task.WaitAsync(timeout);
            if (!metadataOnly) ProgramLoader.ClearCache();
            File.WriteAllText(path, SampleProgramsJson.Replace("Boot", "Next"));
            File.SetLastWriteTimeUtc(path, metadataOnly ? stamp.AddMinutes(1) : stamp);
            ProgramLoader.BeforeArtifactPublish = null;
            release.Set();
            Assert.Equal("Boot", (await old.WaitAsync(timeout))[1].Title);
            Assert.Equal(0, ProgramLoader.CachedArtifactCount);
            Assert.Equal("Next", ProgramLoader.LoadCommonEvents(path)[1].Title);
            Assert.Equal(1, ProgramLoader.CachedArtifactCount);
        }
        finally
        {
            release.Set();
            ProgramLoader.BeforeArtifactPublish = null;
            await old.WaitAsync(timeout);
            ProgramLoader.ClearCache();
            Directory.Delete(dir, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SupersededLoadCannotJoinOrRemoveTheReplacement(bool clear)
    {
        string dir = CreateTempDir("artifact_owner");
        string path = Path.Combine(dir, "programs.json");
        ProgramLoader.ClearModOverlay();
        ProgramLoader.ClearCache();
        File.WriteAllText(path, SampleProgramsJson);
        DateTime stamp = File.GetLastWriteTimeUtc(path);
        using var releaseOld = new ManualResetEventSlim();
        using var releaseNew = new ManualResetEventSlim();
        var oldParsed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var newParsed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var timeout = TimeSpan.FromSeconds(10);
        int parses = 0;
        ProgramLoader.BeforeArtifactPublish = _ =>
        {
            bool first = Interlocked.Increment(ref parses) == 1;
            (first ? oldParsed : newParsed).SetResult();
            Assert.True((first ? releaseOld : releaseNew).Wait(timeout));
        };
        var old = Task.Run(() => ProgramLoader.LoadSingleCommonEvent(path, 1));
        Task<Program?>? fresh = null;
        try
        {
            await oldParsed.Task.WaitAsync(timeout);
            if (clear) ProgramLoader.ClearCache();
            File.WriteAllText(path, SampleProgramsJson.Replace("Boot", "Next"));
            File.SetLastWriteTimeUtc(path, clear ? stamp : stamp.AddMinutes(1));
            fresh = Task.Run(() => ProgramLoader.LoadSingleCommonEvent(path, 1));
            await newParsed.Task.WaitAsync(timeout);
            releaseOld.Set();
            Assert.Equal("Boot", (await old.WaitAsync(timeout))?.Title);
            Assert.Equal(0, ProgramLoader.CachedArtifactCount);
            releaseNew.Set();
            Program? replacement = await fresh.WaitAsync(timeout);
            Assert.Equal("Next", replacement?.Title);
            Assert.Equal(1, ProgramLoader.CachedArtifactCount);
            Assert.Same(replacement, ProgramLoader.LoadSingleCommonEvent(path, 1));
            Assert.Equal(2, parses);
        }
        finally
        {
            releaseOld.Set();
            releaseNew.Set();
            ProgramLoader.BeforeArtifactPublish = null;
            await old.WaitAsync(timeout);
            if (fresh != null) await fresh.WaitAsync(timeout);
            ProgramLoader.ClearCache();
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void GetBaseMapIdsByFileName_ReadsMapTilesWithoutPopulatingProgramOrTileCaches()
    {
        string tmp = CreateTempDir("prog_map_tiles");
        try
        {
            ProgramLoader.ClearModOverlay();
            MapTileData.ClearModOverlay();
            ProgramLoader.ClearCache();
            MapTileData.ClearCache();

            string programsPath = Path.Combine(tmp, "programs.json");
            string mapTilesPath = Path.Combine(tmp, "map_tiles.json");
            // Corrupt programs.json body after checking existence proves map_tiles.json is preferred without parsing programs.json.
            File.WriteAllText(programsPath, "{ invalid json");
            File.WriteAllText(mapTilesPath, SampleMapTilesJson);

            Dictionary<string, int> ids = ProgramLoader.GetBaseMapIdsByFileName(programsPath);
            Assert.Equal(2, ids.Count);
            Assert.Equal(2, ids["Map002.mps"]);
            Assert.Equal(1008, ids["titlemap.mps"]);
            Assert.Equal(0, ProgramLoader.CachedArtifactCount);
            Assert.Equal(0, MapTileData.CachedArtifactCount);

            var index = new VirtualGameDataIndex();
            index.RegisterLoadedPrograms(programsPath, hasCommonEvents: true, extraMapFiles: new[] { "Map003.mps" });
            Assert.True(index.Exists("Data/BasicData/CommonEvent.dat"));
            Assert.True(index.Exists("Data/MapData/Map002.mps"));
            Assert.True(index.Exists("Data/MapData/TitleMap.mps"));
            Assert.True(index.Exists("Data/MapData/Map003.mps"));
            Assert.Equal(0, ProgramLoader.CachedArtifactCount);
            Assert.Equal(0, MapTileData.CachedArtifactCount);
        }
        finally
        {
            ProgramLoader.ClearModOverlay();
            MapTileData.ClearModOverlay();
            ProgramLoader.ClearCache();
            MapTileData.ClearCache();
            Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public void GetBaseMapIdsByFileName_SupportsBrotliSiblingsWithoutPopulatingCaches()
    {
        string tmp = CreateTempDir("prog_map_tiles_br");
        try
        {
            ProgramLoader.ClearModOverlay();
            MapTileData.ClearModOverlay();
            ProgramLoader.ClearCache();
            MapTileData.ClearCache();

            string programsLogicalPath = Path.Combine(tmp, "programs.json");
            WriteBrotli(programsLogicalPath + ".br", "{ invalid json");
            WriteBrotli(Path.Combine(tmp, "map_tiles.json.br"), SampleMapTilesJson);

            Dictionary<string, int> ids = ProgramLoader.GetBaseMapIdsByFileName(programsLogicalPath);
            Assert.Equal(2, ids.Count);
            Assert.Equal(2, ids["Map002.mps"]);
            Assert.Equal(1008, ids["TitleMap.mps"]);
            Assert.Equal(0, ProgramLoader.CachedArtifactCount);
            Assert.Equal(0, MapTileData.CachedArtifactCount);
        }
        finally
        {
            ProgramLoader.ClearModOverlay();
            MapTileData.ClearModOverlay();
            ProgramLoader.ClearCache();
            MapTileData.ClearCache();
            Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public void GetBaseMapIdsByFileName_FallsBackToProgramsWithoutCachingWhenMapTilesMissingOrInvalid()
    {
        string tmp = CreateTempDir("prog_fallback");
        try
        {
            ProgramLoader.ClearModOverlay();
            MapTileData.ClearModOverlay();
            ProgramLoader.ClearCache();
            MapTileData.ClearCache();

            string programsPath = Path.Combine(tmp, "programs.json");
            File.WriteAllText(programsPath, SampleProgramsJson);

            // Case 1: map_tiles.json missing.
            Dictionary<string, int> missingTilesIds = ProgramLoader.GetBaseMapIdsByFileName(programsPath);
            Assert.Equal(2, missingTilesIds.Count);
            Assert.Equal(2, missingTilesIds["Map002.mps"]);
            Assert.Equal(1008, missingTilesIds["TitleMap.mps"]);
            Assert.Equal(0, ProgramLoader.CachedArtifactCount);

            // Case 2: map_tiles.json corrupt.
            string mapTilesPath = Path.Combine(tmp, "map_tiles.json");
            File.WriteAllText(mapTilesPath, "{ corrupt");
            Dictionary<string, int> corruptTilesIds = ProgramLoader.GetBaseMapIdsByFileName(programsPath);
            Assert.Equal(2, corruptTilesIds.Count);
            Assert.Equal(0, ProgramLoader.CachedArtifactCount);

            // Case 3: map_tiles.json lacks a usable maps array.
            File.WriteAllText(mapTilesPath, "{ \"tilesets\": [], \"maps\": [] }");
            Dictionary<string, int> emptyMapsTilesIds = ProgramLoader.GetBaseMapIdsByFileName(programsPath);
            Assert.Equal(2, emptyMapsTilesIds.Count);
            Assert.Equal(0, ProgramLoader.CachedArtifactCount);

            // Case 4: missing programs.json returns empty even if map_tiles.json exists.
            File.WriteAllText(mapTilesPath, SampleMapTilesJson);
            File.Delete(programsPath);
            Assert.Empty(ProgramLoader.GetBaseMapIdsByFileName(programsPath));
        }
        finally
        {
            ProgramLoader.ClearModOverlay();
            MapTileData.ClearModOverlay();
            ProgramLoader.ClearCache();
            MapTileData.ClearCache();
            Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public void ModCachePreparation_RejectsReparsePathsAndPrunesOnlyOwnedHashDirectories()
    {
        string tmp = CreateTempDir("mod_cache_reparse");
        var links = new List<string>();
        try
        {
            string externalRoot = Path.Combine(tmp, "external-root");
            Directory.CreateDirectory(externalRoot);
            string externalMarker = Path.Combine(externalRoot, "keep.txt");
            File.WriteAllText(externalMarker, "external");

            string linkedRoot = Path.Combine(tmp, "cache-link");
            if (TryCreateDirectoryLink(linkedRoot, externalRoot))
            {
                links.Add(linkedRoot);
                Assert.Null(PrepareModCacheDirectory(linkedRoot, ActiveProfileHash));
                Assert.Equal("external", File.ReadAllText(externalMarker));
            }

            string cacheRoot = Path.Combine(tmp, "cache");
            Directory.CreateDirectory(cacheRoot);
            string target = Path.Combine(cacheRoot, ActiveProfileHash);
            File.WriteAllText(target, "regular file");
            Assert.Null(PrepareModCacheDirectory(cacheRoot, ActiveProfileHash));
            File.Delete(target);

            string targetExternal = Path.Combine(tmp, "target-external");
            Directory.CreateDirectory(targetExternal);
            string targetMarker = Path.Combine(targetExternal, "keep.txt");
            File.WriteAllText(targetMarker, "target");
            if (TryCreateDirectoryLink(target, targetExternal))
            {
                links.Add(target);
                Assert.Null(PrepareModCacheDirectory(cacheRoot, ActiveProfileHash));
                Assert.Equal("target", File.ReadAllText(targetMarker));
                Directory.Delete(target);
                links.Remove(target);
            }

            string stale = Path.Combine(cacheRoot, "fedcba9876543210");
            Directory.CreateDirectory(stale);
            File.WriteAllText(Path.Combine(stale, "payload.bin"), "stale");
            string decoy = Path.Combine(cacheRoot, "keep-this-directory");
            Directory.CreateDirectory(decoy);
            File.WriteAllText(Path.Combine(decoy, "payload.bin"), "decoy");

            string siblingExternal = Path.Combine(tmp, "sibling-external");
            Directory.CreateDirectory(siblingExternal);
            string siblingMarker = Path.Combine(siblingExternal, "keep.txt");
            File.WriteAllText(siblingMarker, "sibling");
            string linkedSibling = Path.Combine(cacheRoot, "abcdef0123456789");
            bool hasLinkedSibling = TryCreateDirectoryLink(linkedSibling, siblingExternal);
            if (hasLinkedSibling) links.Add(linkedSibling);

            string? prepared = PrepareModCacheDirectory(cacheRoot, ActiveProfileHash);
            Assert.Equal(Path.GetFullPath(target), prepared);
            Assert.False(Directory.Exists(stale));
            Assert.Equal("decoy", File.ReadAllText(Path.Combine(decoy, "payload.bin")));
            Assert.True(Directory.Exists(target));
            if (hasLinkedSibling)
                Assert.Equal("sibling", File.ReadAllText(siblingMarker));
        }
        finally
        {
            for (int i = links.Count - 1; i >= 0; i--)
            {
                try { Directory.Delete(links[i]); } catch (IOException) { }
            }
            Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public void ModScriptReaders_RejectBlockNestingBeyondTheProgramBudget()
    {
        var opcodes = new int[260];
        Array.Fill(opcodes, 170);
        opcodes[256] = 499;
        opcodes[257] = 499;
        opcodes[258] = 499;
        opcodes[259] = 170;

        Assert.Throws<InvalidDataException>(() =>
            WolfDataLoader.ParseCommonEvents(BuildCommonEventWithSlots(opcodes)));
        Assert.Throws<InvalidDataException>(() =>
            WolfDataLoader.ParseMap(BuildMapWithSlots(opcodes), 1005, "NestedMap.mps"));
    }

    [Fact]
    public void LoadCommonEvents_WithAndWithoutModOverlay_PreservesVanillaCacheAndSkipsWhenOverridden()
    {
        string tmp = CreateTempDir("prog_overlay_cache");
        try
        {
            ProgramLoader.ClearModOverlay();
            MapTileData.ClearModOverlay();
            ProgramLoader.ClearCache();
            MapTileData.ClearCache();

            string programsPath = Path.Combine(tmp, "programs.json");
            File.WriteAllText(programsPath, SampleProgramsJson);
            File.WriteAllText(Path.Combine(tmp, "map_tiles.json"), SampleMapTilesJson);

            // Full script overlay: neither GetBaseMapIdsByFileName, LoadCommonEvents, nor LoadMap caches base programs.json.
            var overlay = new ModProgramOverlay
            {
                ProfileHash = "0123456789abcdef",
                CommonEvents = new Dictionary<int, Program>
                {
                    [1] = Program.FromSlots(1, "ModBoot", new List<Slot> { Slot.Command(172) })
                }
            };
            overlay.Maps.Add(new WolfParsedMap
            {
                Id = 2,
                File = "Map002.mps",
                Definition = new MapDefinition { Id = 2, File = "Map002.mps", Name = "ModRoom", Width = 10, Height = 10 },
                Events = new List<Program>(),
                TileEntry = new MapTileEntry { Id = 2, File = "Map002.mps", Width = 10, Height = 10 }
            });
            overlay.Maps.Add(new WolfParsedMap
            {
                Id = 1008,
                File = "TitleMap.mps",
                Definition = new MapDefinition { Id = 1008, File = "TitleMap.mps", Name = "ModTitle", Width = 10, Height = 10 },
                Events = new List<Program>(),
                TileEntry = new MapTileEntry { Id = 1008, File = "TitleMap.mps", Width = 10, Height = 10 }
            });

            ProgramLoader.SetModOverlay(overlay);
            Assert.Equal("0123456789abcdef", ProgramLoader.ActiveModProfileHash);

            Dictionary<string, int> mapIds = ProgramLoader.GetBaseMapIdsByFileName(programsPath);
            Assert.Equal(2, mapIds.Count);
            Dictionary<int, Program> modCes = ProgramLoader.LoadCommonEvents(programsPath);
            Assert.Single(modCes);
            Assert.Equal("ModBoot", modCes[1].Title);
            MapDefinition? modTitle = ProgramLoader.LoadMap(programsPath, "TitleMap.mps", 1008);
            Assert.NotNull(modTitle);
            Assert.Equal("ModTitle", modTitle!.Name);
            Assert.Equal(0, ProgramLoader.CachedArtifactCount);

            // Vanilla (no overlay): LoadCommonEvents populates and retains the base artifact cache across repeated loads.
            ProgramLoader.ClearModOverlay();
            Assert.Equal("", ProgramLoader.ActiveModProfileHash);
            Dictionary<int, Program> vanillaCes = ProgramLoader.LoadCommonEvents(programsPath);
            Assert.Single(vanillaCes);
            Assert.Equal("Boot", vanillaCes[1].Title);
            Assert.Equal(1, ProgramLoader.CachedArtifactCount);

            Dictionary<string, int> cachedIds = ProgramLoader.GetBaseMapIdsByFileName(programsPath);
            Assert.Equal(2, cachedIds.Count);
            Assert.Equal(1, ProgramLoader.CachedArtifactCount);
        }
        finally
        {
            ProgramLoader.ClearModOverlay();
            MapTileData.ClearModOverlay();
            ProgramLoader.ClearCache();
            MapTileData.ClearCache();
            Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public void LoadMap_WithPartialOverlay_ServesModMapsAndFallsBackToBaseForUncoveredMaps()
    {
        string tmp = CreateTempDir("prog_partial_overlay");
        try
        {
            ProgramLoader.ClearModOverlay();
            MapTileData.ClearModOverlay();
            ProgramLoader.ClearCache();
            MapTileData.ClearCache();

            string programsPath = Path.Combine(tmp, "programs.json");
            File.WriteAllText(programsPath, SampleProgramsJson);
            File.WriteAllText(Path.Combine(tmp, "map_tiles.json"), SampleMapTilesJson);

            // Case 1: CommonEvents + subset of maps overridden (TitleMap.mps only; Map002.mps left vanilla).
            var partialMapOverlay = new ModProgramOverlay
            {
                ProfileHash = "partial_ce_and_one_map",
                CommonEvents = new Dictionary<int, Program>
                {
                    [1] = Program.FromSlots(1, "ModBoot", new List<Slot> { Slot.Command(172) })
                }
            };
            partialMapOverlay.Maps.Add(new WolfParsedMap
            {
                Id = 1008,
                File = "TitleMap.mps",
                Definition = new MapDefinition { Id = 1008, File = "TitleMap.mps", Name = "ModTitle", Width = 10, Height = 10 },
                Events = new List<Program>(),
                TileEntry = new MapTileEntry { Id = 1008, File = "TitleMap.mps", Width = 10, Height = 10 }
            });

            ProgramLoader.SetModOverlay(partialMapOverlay);
            Assert.Equal(2, ProgramLoader.GetBaseMapIdsByFileName(programsPath).Count);
            Dictionary<int, Program> modCes = ProgramLoader.LoadCommonEvents(programsPath);
            Assert.Equal("ModBoot", modCes[1].Title);
            Assert.Equal(0, ProgramLoader.CachedArtifactCount);

            MapDefinition? coveredMap = ProgramLoader.LoadMap(programsPath, "TitleMap.mps", 1008);
            Assert.NotNull(coveredMap);
            Assert.Equal("ModTitle", coveredMap!.Name);
            Assert.Equal(0, ProgramLoader.CachedArtifactCount);

            MapDefinition? uncoveredMap = ProgramLoader.LoadMap(programsPath, "Map002.mps", 2);
            Assert.NotNull(uncoveredMap);
            Assert.Equal("Room", uncoveredMap!.Name);
            Assert.Equal(1, ProgramLoader.CachedArtifactCount);

            // Case 2: Map-only overlay without CommonEvents falls back to base programs.json for common events and uncovered maps.
            ProgramLoader.ClearCache();
            var mapOnlyOverlay = new ModProgramOverlay
            {
                ProfileHash = "partial_map_only",
                CommonEvents = null
            };
            mapOnlyOverlay.Maps.Add(new WolfParsedMap
            {
                Id = 1008,
                File = "TitleMap.mps",
                Definition = new MapDefinition { Id = 1008, File = "TitleMap.mps", Name = "ModTitleOnly", Width = 10, Height = 10 },
                Events = new List<Program>(),
                TileEntry = new MapTileEntry { Id = 1008, File = "TitleMap.mps", Width = 10, Height = 10 }
            });
            ProgramLoader.SetModOverlay(mapOnlyOverlay);

            Dictionary<int, Program> baseCes = ProgramLoader.LoadCommonEvents(programsPath);
            Assert.Equal("Boot", baseCes[1].Title);
            Assert.Equal(1, ProgramLoader.CachedArtifactCount);
            Assert.Equal("ModTitleOnly", ProgramLoader.LoadMap(programsPath, "TitleMap.mps", 1008)!.Name);
            Assert.Equal("Room", ProgramLoader.LoadMap(programsPath, "Map002.mps", 2)!.Name);
        }
        finally
        {
            ProgramLoader.ClearModOverlay();
            MapTileData.ClearModOverlay();
            ProgramLoader.ClearCache();
            MapTileData.ClearCache();
            Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public void ClearingProgramArtifactCache_ReleasesOver20MiBManagedHeap()
    {
        string tmp = CreateTempDir("prog_heap_drop");
        try
        {
            ProgramLoader.ClearModOverlay();
            MapTileData.ClearModOverlay();
            ProgramLoader.ClearCache();
            MapTileData.ClearCache();

            string repoRoot = Path.GetFullPath(Path.Combine(FindGodotRoot(), ".."));
            string realProgramsPath = Path.Combine(repoRoot, "game_data", "programs.json");
            string targetProgramsPath;

            if (File.Exists(realProgramsPath))
            {
                targetProgramsPath = realProgramsPath;
                Assert.True(ProgramLoader.GetBaseMapIdsByFileName(targetProgramsPath).Count >= 9);
                Assert.Equal(0, ProgramLoader.CachedArtifactCount);
            }
            else
            {
                targetProgramsPath = Path.Combine(tmp, "programs.json");
                WriteLargeSyntheticProgramsJson(targetProgramsPath, commonEventCount: 550, slotsPerEvent: 400);
                File.WriteAllText(Path.Combine(tmp, "map_tiles.json"), SampleMapTilesJson);
                Assert.Equal(2, ProgramLoader.GetBaseMapIdsByFileName(targetProgramsPath).Count);
                Assert.Equal(0, ProgramLoader.CachedArtifactCount);
            }

            long beforeLoad = GC.GetTotalMemory(forceFullCollection: true);
            Dictionary<int, Program> loaded = ProgramLoader.LoadCommonEvents(targetProgramsPath);
            Assert.True(loaded.Count >= 550);
            loaded.Clear();
            loaded = null!;
            Assert.Equal(1, ProgramLoader.CachedArtifactCount);

            long withCachedArtifact = GC.GetTotalMemory(forceFullCollection: true);
            Assert.True(withCachedArtifact - beforeLoad >= 20L * 1024L * 1024L,
                $"Expected cached programs artifact to retain >=20 MiB, observed {(withCachedArtifact - beforeLoad) / (1024.0 * 1024.0):F2} MiB.");

            ProgramLoader.ClearCache();
            Assert.Equal(0, ProgramLoader.CachedArtifactCount);

            long afterClear = GC.GetTotalMemory(forceFullCollection: true);
            long droppedBytes = withCachedArtifact - afterClear;
            Assert.True(droppedBytes >= 20L * 1024L * 1024L,
                $"Expected ClearCache to release >=20 MiB managed heap, released {droppedBytes / (1024.0 * 1024.0):F2} MiB.");
        }
        finally
        {
            ProgramLoader.ClearModOverlay();
            MapTileData.ClearModOverlay();
            ProgramLoader.ClearCache();
            MapTileData.ClearCache();
            Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public void ModVfs_GetModDiagnostics_RemainsIdenticalAcrossProgramCacheOperations()
    {
        string tmp = CreateTempDir("prog_mod_diag");
        try
        {
            ProgramLoader.ClearModOverlay();
            MapTileData.ClearModOverlay();
            ProgramLoader.ClearCache();
            MapTileData.ClearCache();

            string modsDir = Path.Combine(tmp, "mods");
            Directory.CreateDirectory(modsDir);
            WriteZip(
                Path.Combine(modsDir, "daseson.zip"),
                ("Data/Picture/title01.png", new byte[] { 0x89, 0x50, 0x4E, 0x47 }),
                ("Data/Picture/shared.png", new byte[] { 1, 2, 3 }));
            WriteZip(
                Path.Combine(modsDir, "fffox.zip"),
                ("Data/BasicData/Game.dat", new byte[] { 1 }),
                ("Data/Picture/shared.png", new byte[] { 4, 5, 6 }));

            var cfg = new ModConfigFileDto
            {
                Mods =
                {
                    new ModEntryDto { Id = "daseson", Name = "Daseson", SourcePath = "daseson.zip", Enabled = true, Order = 2 },
                    new ModEntryDto { Id = "fffox", Name = "FFFox", SourcePath = "fffox.zip", Enabled = true, Order = 1 },
                }
            };

            using var vfs = new ModVfs();
            vfs.Mount(modsDir, cfg);

            ModDiagnostics beforeTop = vfs.GetModDiagnostics("daseson");
            ModDiagnostics beforeBottom = vfs.GetModDiagnostics("fffox");

            string programsPath = Path.Combine(tmp, "programs.json");
            File.WriteAllText(programsPath, SampleProgramsJson);
            File.WriteAllText(Path.Combine(tmp, "map_tiles.json"), SampleMapTilesJson);
            _ = ProgramLoader.GetBaseMapIdsByFileName(programsPath);
            ProgramLoader.ClearCache();
            MapTileData.ClearCache();

            ModDiagnostics afterTop = vfs.GetModDiagnostics("daseson");
            ModDiagnostics afterBottom = vfs.GetModDiagnostics("fffox");

            Assert.Equal(beforeTop.Mounted, afterTop.Mounted);
            Assert.Equal(beforeTop.TotalFiles, afterTop.TotalFiles);
            Assert.Equal(beforeTop.WinningFiles, afterTop.WinningFiles);
            Assert.Equal(beforeTop.OverriddenCount, afterTop.OverriddenCount);
            Assert.Equal(beforeTop.OverriddenBy, afterTop.OverriddenBy);
            Assert.Equal(beforeTop.SampleConflicts, afterTop.SampleConflicts);

            Assert.Equal(beforeBottom.Mounted, afterBottom.Mounted);
            Assert.Equal(beforeBottom.TotalFiles, afterBottom.TotalFiles);
            Assert.Equal(beforeBottom.WinningFiles, afterBottom.WinningFiles);
            Assert.Equal(beforeBottom.OverriddenCount, afterBottom.OverriddenCount);
            Assert.Equal(beforeBottom.OverriddenBy, afterBottom.OverriddenBy);
            Assert.Equal(beforeBottom.SampleConflicts, afterBottom.SampleConflicts);
        }
        finally
        {
            ProgramLoader.ClearModOverlay();
            MapTileData.ClearModOverlay();
            ProgramLoader.ClearCache();
            MapTileData.ClearCache();
            Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public void StreamingParser_MatchesJsonDocumentOnEdgeCasesChunkBoundariesAndBrotli()
    {
        string tmp = CreateTempDir("prog_stream_equiv");
        try
        {
            ProgramLoader.ClearModOverlay();
            ProgramLoader.ClearCache();

            // Build a payload exceeding the 128 KiB streaming chunk size with a large string
            // and out-of-order fields, BOM prefix, u32 bit-pattern operands, move_route, and multi-page events.
            string longPadding = new string('A', 150_000);
            string json = $$"""
            {
              "extra_ignored": { "nested": [1, 2, { "k": "v" }] },
              "common_events": [
                {
                  "slots": [
                    {
                      "branch_depth": 2,
                      "params": [4294967295, -2147483648, 2147483647, "non_num", 0],
                      "strings": ["", "hello \"world\"\nline2", "{{longPadding}}"],
                      "move_route": {
                        "animation_frequency": 3,
                        "behavior_options": 7,
                        "move_frequency": 4,
                        "move_route_mode": 1,
                        "move_speed": 5,
                        "route_options": 2,
                        "commands": [
                          { "kind": 12, "u32_args": [4294967295, 10], "u8_args": [1, 2] },
                          { "kind": 0, "u32_args": [], "u8_args": [] }
                        ]
                      },
                      "op": 201
                    },
                    { "op": 172, "params": [], "strings": [] }
                  ],
                  "run_condition_op_var_val": [2, 1, 2000005, 4294967295],
                  "return_value_id": 1600001,
                  "self_base": 600,
                  "title": "OutOfOrderCE",
                  "id": 77
                }
              ],
              "maps": [
                {
                  "events": [
                    {
                      "stats": { "real_instructions": 1, "extra": 99 },
                      "trigger_conditions": [
                        { "enabled": true, "operator_code": 2, "variable": 2000010, "value": 4294967295 },
                        { "enabled": false, "operator_code": 0, "variable": 0, "value": 0 },
                        { "enabled": true, "operator_code": 1, "variable": 1, "value": 2 },
                        { "enabled": true, "operator_code": 3, "variable": 3, "value": 4 },
                        { "enabled": true, "operator_code": 9, "variable": 9, "value": 9 }
                      ],
                      "slots": [
                        { "op": 101, "params": [1], "strings": ["ev_p0"], "branch_depth": 0 }
                      ],
                      "event_name": "FallbackName",
                      "title": null,
                      "page_count": 3,
                      "page": 0,
                      "x": 11,
                      "y": 22,
                      "graphic": "chara.png",
                      "trigger": 1,
                      "direction": 4,
                      "features": 5,
                      "collision_width": 1,
                      "collision_height": 2,
                      "id": 5
                    },
                    {
                      "id": 5,
                      "page": 2,
                      "page_count": 3,
                      "title": "Page2Title",
                      "graphic": "chara2.png",
                      "stats": { "real_instructions": 0 },
                      "slots": []
                    },
                    {
                      "id": 5,
                      "page": -1,
                      "page_count": 3,
                      "slots": []
                    }
                  ],
                  "tileset_id": 4,
                  "height": 30,
                  "width": 20,
                  "name": "TestMap",
                  "file": "MapData/Map099.mps",
                  "id": 99
                }
              ]
            }
            """;

            string bomJsonPath = Path.Combine(tmp, "programs.json");
            byte[] utf8WithBom = new byte[] { 0xEF, 0xBB, 0xBF };
            byte[] bodyBytes = Encoding.UTF8.GetBytes(json);
            byte[] combined = new byte[utf8WithBom.Length + bodyBytes.Length];
            Buffer.BlockCopy(utf8WithBom, 0, combined, 0, utf8WithBom.Length);
            Buffer.BlockCopy(bodyBytes, 0, combined, utf8WithBom.Length, bodyBytes.Length);
            File.WriteAllBytes(bomJsonPath, combined);

            // Reference DOM parse for CE 77.
            using JsonDocument refDoc = JsonDocument.Parse(json);
            JsonElement refCeElem = refDoc.RootElement.GetProperty("common_events")[0];
            Program refCe = ProgramLoader.ParseProgram(ref refCeElem);

            // Streaming plain JSON with UTF-8 BOM.
            Dictionary<int, Program> streamedCes = ProgramLoader.LoadCommonEvents(bomJsonPath);
            Assert.Single(streamedCes);
            AssertProgramsEqual(refCe, streamedCes[77]);

            MapDefinition? streamedMap = ProgramLoader.LoadMap(bomJsonPath, "Map099.mps", 99);
            Assert.NotNull(streamedMap);
            Assert.Equal(99, streamedMap!.Id);
            Assert.Equal("TestMap", streamedMap.Name);
            Assert.Equal(20, streamedMap.Width);
            Assert.Equal(30, streamedMap.Height);
            Assert.Equal(4, streamedMap.TilesetId);
            Assert.Single(streamedMap.Events);
            MapEventDef ev = streamedMap.Events[0];
            Assert.Equal("FallbackName", ev.Name);
            Assert.Equal(11, ev.X);
            Assert.Equal(22, ev.Y);
            Assert.Equal(3, ev.Pages.Count);
            Assert.NotNull(ev.Pages[0].Program);
            Assert.Equal(1, ev.Pages[0].RealInstructions);
            Assert.True(ev.Pages[0].Conditions[0].Enabled);
            Assert.Equal(unchecked((int)4294967295u), ev.Pages[0].Conditions[0].Value);
            Assert.Null(ev.Pages[2].Program);
            Assert.Equal("chara2.png", ev.Pages[2].Graphic);

            // Streaming Brotli .json.br must produce identical results and support map ID lookup without caching.
            ProgramLoader.ClearCache();
            string brLogical = Path.Combine(tmp, "br_programs.json");
            WriteBrotli(brLogical + ".br", "\uFEFF" + json);

            Dictionary<string, int> brMapIds = ProgramLoader.GetBaseMapIdsByFileName(brLogical);
            Assert.Single(brMapIds);
            Assert.Equal(99, brMapIds["Map099.mps"]);
            Assert.Equal(0, ProgramLoader.CachedArtifactCount);

            Dictionary<int, Program> brCes = ProgramLoader.LoadCommonEvents(brLogical);
            Assert.Single(brCes);
            AssertProgramsEqual(refCe, brCes[77]);
        }
        finally
        {
            ProgramLoader.ClearModOverlay();
            ProgramLoader.ClearCache();
            Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public void StreamingParser_HandlesMalformedInputsSafely()
    {
        string tmp = CreateTempDir("prog_stream_malformed");
        try
        {
            ProgramLoader.ClearCache();

            string[] badCases =
            {
                "[]",
                "{ \"common_events\": [ { \"id\": 1, \"slots\": [ { \"params\": [1] } ] } ] }",
                "{ \"common_events\": [] } trailing_garbage",
                "{ \"common_events\": [ { \"id\": 1, \"title\": 123 } ] }",
            };
            for (int i = 0; i < badCases.Length; i++)
            {
                string p = Path.Combine(tmp, $"bad_{i}.json");
                File.WriteAllText(p, badCases[i]);
                Assert.Empty(ProgramLoader.LoadCommonEvents(p));
                Assert.Null(ProgramLoader.LoadMap(p, "Map001.mps", 1));
            }

            // ReadMapIdsStreaming must reject trailing tokens and truncated roots without returning partial IDs.
            string trailingMaps = Path.Combine(tmp, "trailing_maps.json");
            File.WriteAllText(trailingMaps, "{ \"maps\": [ { \"id\": 2, \"file\": \"Map002.mps\" } ] } garbage");
            Assert.Empty(ProgramLoader.GetBaseMapIdsByFileName(trailingMaps));

            string truncatedMaps = Path.Combine(tmp, "truncated_maps.json");
            File.WriteAllText(truncatedMaps, "{ \"maps\": [ { \"id\": 2, \"file\": \"Map002.mps\" } ");
            Assert.Empty(ProgramLoader.GetBaseMapIdsByFileName(truncatedMaps));
        }
        finally
        {
            ProgramLoader.ClearCache();
            Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public void StreamingParser_MatchesDomDuplicateKeyOverwriteAndMapEventTitleFallback()
    {
        string tmp = CreateTempDir("prog_stream_dup_keys");
        try
        {
            ProgramLoader.ClearCache();

            string jsonPath = Path.Combine(tmp, "programs.json");
            File.WriteAllText(jsonPath, """
            {
              "common_events": [
                { "id": 1, "title": "stale_ce", "slots": [ { "op": 101, "params": [1], "strings": ["old"] } ] }
              ],
              "common_events": [
                {
                  "id": 2,
                  "title": "final_ce",
                  "slots": [ { "op": 101, "params": [1], "strings": ["first"] } ],
                  "slots": [ { "op": 102, "params": [2], "strings": ["last"] } ]
                }
              ],
              "maps": [
                { "id": 9, "file": "OldMap.mps", "name": "Old", "width": 5, "height": 5, "events": [] }
              ],
              "maps": [
                {
                  "id": 5,
                  "file": "FinalMap.mps",
                  "name": "Final",
                  "width": 10,
                  "height": 10,
                  "events": [
                    { "id": 1, "title": "old_ev", "page": 0, "page_count": 1, "slots": [] }
                  ],
                  "events": [
                    {
                      "id": 7,
                      "title": 42,
                      "event_name": "FallbackEventName",
                      "page": 0,
                      "page_count": 1,
                      "stats": { "real_instructions": 1 },
                      "slots": [ { "op": 101, "params": [9], "strings": ["first"] } ],
                      "slots": [ { "op": 103, "params": [8], "strings": ["last"] } ]
                    }
                  ]
                }
              ]
            }
            """);

            Dictionary<string, int> mapIds = ProgramLoader.GetBaseMapIdsByFileName(jsonPath);
            Assert.Single(mapIds);
            Assert.Equal(5, mapIds["FinalMap.mps"]);

            Dictionary<int, Program> ces = ProgramLoader.LoadCommonEvents(jsonPath);
            Assert.Single(ces);
            Assert.True(ces.ContainsKey(2));
            Assert.False(ces.ContainsKey(1));
            Assert.Single(ces[2].Slots);
            Assert.Equal(102, ces[2].Slots[0].Opcode);

            Assert.Null(ProgramLoader.LoadMap(jsonPath, "OldMap.mps", 9));
            MapDefinition? map = ProgramLoader.LoadMap(jsonPath, "FinalMap.mps", 5);
            Assert.NotNull(map);
            Assert.Single(map!.Events);
            Assert.Equal(7, map.Events[0].Id);
            Assert.Equal("FallbackEventName", map.Events[0].Name);
            Assert.NotNull(map.Events[0].Pages[0].Program);
            Assert.Single(map.Events[0].Pages[0].Program!.Slots);
            Assert.Equal(103, map.Events[0].Pages[0].Program!.Slots[0].Opcode);
        }
        finally
        {
            ProgramLoader.ClearCache();
            Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public void BootPreload_DefersNonTitleMapsUntilWarmOrOnDemandLoad()
    {
        string tmp = CreateTempDir("prog_boot_deferred_maps");
        try
        {
            ProgramLoader.ClearCache();

            string jsonPath = Path.Combine(tmp, "programs.json");
            File.WriteAllText(jsonPath, """
            {
              "common_events": [
                { "id": 1, "title": "BootCe", "slots": [ { "op": 101, "params": [1], "strings": ["hi"] } ] }
              ],
              "maps": [
                {
                  "id": 1005,
                  "file": "SampleMapA.mps",
                  "name": "Bedroom",
                  "width": 16,
                  "height": 12,
                  "events": [
                    {
                      "id": 3,
                      "title": "BedroomRedraw",
                      "page": 0,
                      "page_count": 1,
                      "stats": { "real_instructions": 1 },
                      "slots": [ { "op": 121, "params": [302, 2], "strings": [] } ]
                    }
                  ]
                },
                {
                  "id": 1008,
                  "file": "TitleMap.mps",
                  "name": "Title",
                  "width": 10,
                  "height": 10,
                  "events": [
                    {
                      "id": 2,
                      "title": "TitleEvent",
                      "page": 0,
                      "page_count": 1,
                      "stats": { "real_instructions": 1 },
                      "slots": [ { "op": 0, "params": [], "strings": [] } ]
                    }
                  ]
                }
              ]
            }
            """);

            // Boot preload materializes common events and TitleMap.mps immediately.
            Dictionary<int, Program> ces = ProgramLoader.PreloadCommonEventsForBoot(jsonPath);
            Assert.Single(ces);
            Assert.Equal("BootCe", ces[1].Title);
            Program? titleEv = ProgramLoader.LoadMapEvent(jsonPath, "TitleMap.mps", 2);
            Assert.NotNull(titleEv);
            Assert.Equal("TitleEvent", titleEv!.Title);

            // Loading a deferred gameplay map materializes its full events transparently.
            MapDefinition? bedroom = ProgramLoader.LoadMap(jsonPath, "SampleMapA.mps", 1005);
            Assert.NotNull(bedroom);
            Assert.Single(bedroom!.Events);
            Assert.Equal(3, bedroom.Events[0].Id);
            Assert.NotNull(bedroom.Events[0].Pages[0].Program);
            Assert.Equal(121, bedroom.Events[0].Pages[0].Program!.Slots[0].Opcode);

            // Reset and verify explicit background warm also materializes SampleMapA.mps cleanly.
            ProgramLoader.ClearCache();
            Assert.Single(ProgramLoader.PreloadCommonEventsForBoot(jsonPath));
            Assert.True(ProgramLoader.WarmDeferredMaps(jsonPath));
            List<Program> warmEvents = ProgramLoader.LoadMapEvents(jsonPath, "SampleMapA.mps", 1005);
            Assert.Single(warmEvents);
            Assert.Equal("BedroomRedraw", warmEvents[0].Title);
        }
        finally
        {
            ProgramLoader.ClearCache();
            Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public void ParseMapEventStreaming_DefaultsSelfBaseToMapSelfBaseWhileCommonEventsKeepCommonSelfBase()
    {
        string tmp = CreateTempDir("prog_map_self_base");
        try
        {
            ProgramLoader.ClearCache();
            string jsonPath = Path.Combine(tmp, "programs.json");
            File.WriteAllText(jsonPath, """
            {
              "common_events": [
                { "id": 1, "title": "CeDefault", "slots": [ { "op": 172 } ] }
              ],
              "maps": [
                {
                  "events": [
                    {
                      "id": 10,
                      "page": 0,
                      "page_count": 1,
                      "slots": [ { "op": 172 } ],
                      "stats": { "real_instructions": 1 },
                      "title": "DefaultMapEv"
                    },
                    {
                      "id": 11,
                      "page": 0,
                      "page_count": 1,
                      "self_base": 250,
                      "slots": [ { "op": 172 } ],
                      "stats": { "real_instructions": 1 },
                      "title": "ExplicitMapEv"
                    }
                  ],
                  "file": "SampleMapA.mps",
                  "height": 10,
                  "id": 1005,
                  "name": "Bedroom",
                  "tileset_id": 0,
                  "width": 10
                }
              ]
            }
            """);

            Dictionary<int, Program> ces = ProgramLoader.LoadCommonEvents(jsonPath);
            Assert.Equal(Program.CommonSelfBase, ces[1].SelfBase);

            MapDefinition? map = ProgramLoader.LoadMap(jsonPath, "SampleMapA.mps", 1005);
            Assert.NotNull(map);
            Assert.Equal(2, map!.Events.Count);
            Assert.Equal(Program.MapSelfBase, map.Events[0].Pages[0].Program!.SelfBase);
            Assert.Equal(250, map.Events[1].Pages[0].Program!.SelfBase);
        }
        finally
        {
            ProgramLoader.ClearCache();
            Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public void BootPreload_WithSortedKeys_DefersNonTitleMapsAndHydratesOnDemand()
    {
        string tmp = CreateTempDir("prog_sorted_keys_defer");
        try
        {
            ProgramLoader.ClearCache();

            // Case 1: valid sorted-keys artifact with TitleMap.mps events spanning >128 KiB streaming refill boundary.
            string titlePadding = new string('T', 150_000);
            string validPath = Path.Combine(tmp, "sorted_valid.json");
            File.WriteAllText(validPath, $$"""
            {
              "common_events": [
                { "id": 1, "slots": [ { "op": 101, "params": [1], "strings": ["boot"] } ], "title": "BootCe" }
              ],
              "maps": [
                {
                  "events": [
                    {
                      "id": 3,
                      "page": 0,
                      "page_count": 1,
                      "slots": [ { "op": 121, "params": [302, 2], "strings": [] } ],
                      "stats": { "real_instructions": 1 },
                      "title": "BedroomRedraw"
                    }
                  ],
                  "file": "SampleMapA.mps",
                  "height": 12,
                  "id": 1005,
                  "name": "Bedroom",
                  "tileset_id": 0,
                  "width": 16
                },
                {
                  "events": [
                    {
                      "id": 2,
                      "page": 0,
                      "page_count": 1,
                      "slots": [ { "op": 101, "params": [0], "strings": ["{{titlePadding}}"] } ],
                      "stats": { "real_instructions": 1 },
                      "title": "TitleEvent"
                    }
                  ],
                  "file": "MapData/TitleMap.mps",
                  "height": 10,
                  "id": 1008,
                  "name": "Title",
                  "tileset_id": 0,
                  "width": 10
                }
              ]
            }
            """);

            Dictionary<int, Program> ces = ProgramLoader.PreloadCommonEventsForBoot(validPath);
            Assert.Single(ces);
            Assert.Equal("BootCe", ces[1].Title);

            Program? titleEv = ProgramLoader.LoadMapEvent(validPath, "TitleMap.mps", 2);
            Assert.NotNull(titleEv);
            Assert.Equal("TitleEvent", titleEv!.Title);
            Assert.Equal(titlePadding.Length, titleEv.Slots[0].Strings[0].Length);

            MapDefinition? bedroom = ProgramLoader.LoadMap(validPath, "SampleMapA.mps", 1005);
            Assert.NotNull(bedroom);
            Assert.Single(bedroom!.Events);
            Assert.Equal("BedroomRedraw", bedroom.Events[0].Name);
            Assert.Equal(Program.MapSelfBase, bedroom.Events[0].Pages[0].Program!.SelfBase);

            ProgramLoader.ClearCache();
            Assert.Single(ProgramLoader.PreloadCommonEventsForBoot(validPath));
            Assert.True(ProgramLoader.WarmDeferredMaps(validPath));
            List<Program> warmed = ProgramLoader.LoadMapEvents(validPath, "SampleMapA.mps", 1005);
            Assert.Single(warmed);
            Assert.Equal("BedroomRedraw", warmed[0].Title);

            // Case 2: sorted-keys non-title map containing an invalid token must be skipped during boot preload
            // and fail with FormatException only when hydrated on demand.
            ProgramLoader.ClearCache();
            string invalidDeferredPath = Path.Combine(tmp, "sorted_deferred_bad.json");
            File.WriteAllText(invalidDeferredPath, """
            {
              "common_events": [
                { "id": 1, "slots": [ { "op": 172 } ], "title": "BootCe" }
              ],
              "maps": [
                {
                  "events": [
                    {
                      "id": 3,
                      "page": 0,
                      "page_count": "not_an_int",
                      "slots": [],
                      "stats": { "real_instructions": 0 }
                    }
                  ],
                  "file": "SampleMapA.mps",
                  "height": 12,
                  "id": 1005,
                  "name": "Bedroom",
                  "tileset_id": 0,
                  "width": 16
                },
                {
                  "events": [
                    {
                      "id": 2,
                      "page": 0,
                      "page_count": 1,
                      "slots": [ { "op": 172 } ],
                      "stats": { "real_instructions": 1 },
                      "title": "TitleEvent"
                    }
                  ],
                  "file": "TitleMap.mps",
                  "height": 10,
                  "id": 1008,
                  "name": "Title",
                  "tileset_id": 0,
                  "width": 10
                }
              ]
            }
            """);

            Dictionary<int, Program> bootCes = ProgramLoader.PreloadCommonEventsForBoot(invalidDeferredPath);
            Assert.Single(bootCes);
            Program? eagerTitle = ProgramLoader.LoadMapEvent(invalidDeferredPath, "TitleMap.mps", 2);
            Assert.NotNull(eagerTitle);
            Assert.Equal("TitleEvent", eagerTitle!.Title);

            string stderr = CaptureStderr(() => Assert.Null(ProgramLoader.LoadMap(invalidDeferredPath, "SampleMapA.mps", 1005)));
            Assert.Contains(nameof(FormatException), stderr, StringComparison.Ordinal);

            // Case 3: sorted-keys TitleMap.mps exceeding the inline capture cap falls back to targeted hydration
            // while still leaving non-title maps deferred.
            ProgramLoader.ClearCache();
            string hugeTitlePadding = new string('H', 4 * 1024 * 1024 + 1024);
            string largeTitlePath = Path.Combine(tmp, "sorted_large_title.json");
            File.WriteAllText(largeTitlePath, $$"""
            {
              "common_events": [
                { "id": 1, "slots": [ { "op": 172 } ], "title": "BootCe" }
              ],
              "maps": [
                {
                  "events": [
                    {
                      "id": 9,
                      "page": 0,
                      "page_count": "still_deferred",
                      "slots": [],
                      "stats": { "real_instructions": 0 }
                    }
                  ],
                  "file": "SampleMapA.mps",
                  "height": 10,
                  "id": 1005,
                  "name": "Bedroom",
                  "tileset_id": 0,
                  "width": 10
                },
                {
                  "events": [
                    {
                      "id": 2,
                      "page": 0,
                      "page_count": 1,
                      "slots": [ { "op": 101, "params": [0], "strings": ["{{hugeTitlePadding}}"] } ],
                      "stats": { "real_instructions": 1 },
                      "title": "HugeTitleEvent"
                    }
                  ],
                  "file": "TitleMap.mps",
                  "height": 10,
                  "id": 1008,
                  "name": "Title",
                  "tileset_id": 0,
                  "width": 10
                }
              ]
            }
            """);

            Assert.Single(ProgramLoader.PreloadCommonEventsForBoot(largeTitlePath));
            Program? hugeTitle = ProgramLoader.LoadMapEvent(largeTitlePath, "TitleMap.mps", 2);
            Assert.NotNull(hugeTitle);
            Assert.Equal("HugeTitleEvent", hugeTitle!.Title);
            Assert.Equal(hugeTitlePadding.Length, hugeTitle.Slots[0].Strings[0].Length);
        }
        finally
        {
            ProgramLoader.ClearCache();
            Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public void ArtifactCaches_CanonicalizeRelativeAndAbsolutePathsAndEnforceEvictionBounds()
    {
        string tmp = CreateTempDir("prog_cache_canon_bounds");
        string originalCwd = Directory.GetCurrentDirectory();
        try
        {
            ProgramLoader.ClearModOverlay();
            MapTileData.ClearModOverlay();
            ProgramLoader.ClearCache();
            MapTileData.ClearCache();

            string subDir = Path.Combine(tmp, "sub");
            Directory.CreateDirectory(subDir);
            string programsPath = Path.Combine(tmp, "programs.json");
            string mapTilesPath = Path.Combine(tmp, "map_tiles.json");
            File.WriteAllText(programsPath, SampleProgramsJson);
            File.WriteAllText(mapTilesPath, SampleMapTilesJson);

            Directory.SetCurrentDirectory(tmp);
            string dotSegmentPrograms = Path.Combine(subDir, "..", "programs.json");
            string dotSegmentTiles = Path.Combine(subDir, "..", "map_tiles.json");

            Assert.Single(ProgramLoader.LoadCommonEvents("programs.json"));
            Assert.Single(ProgramLoader.LoadCommonEvents(dotSegmentPrograms));
            Assert.Single(ProgramLoader.LoadCommonEvents(programsPath));
            Assert.Equal(1, ProgramLoader.CachedArtifactCount);

            Assert.NotNull(MapTileData.Load("map_tiles.json"));
            Assert.NotNull(MapTileData.Load(dotSegmentTiles));
            Assert.NotNull(MapTileData.Load(mapTilesPath));
            Assert.Equal(1, MapTileData.CachedArtifactCount);

            ProgramLoader.ClearCache();
            Assert.Equal(0, ProgramLoader.CachedArtifactCount);
            int totalPrograms = ProgramLoader.MaxCachedArtifacts + 2;
            for (int i = 0; i < totalPrograms; i++)
            {
                string p = Path.Combine(tmp, $"programs_{i}.json");
                File.WriteAllText(p, SampleProgramsJson);
                Assert.Single(ProgramLoader.LoadCommonEvents(p));
                Assert.True(ProgramLoader.CachedArtifactCount <= ProgramLoader.MaxCachedArtifacts);
            }
            Assert.Equal(ProgramLoader.MaxCachedArtifacts, ProgramLoader.CachedArtifactCount);
            ProgramLoader.ClearCache();
            Assert.Equal(0, ProgramLoader.CachedArtifactCount);

            MapTileData.ClearCache();
            Assert.Equal(0, MapTileData.CachedArtifactCount);
            int totalTiles = MapTileData.MaxCachedArtifacts + 2;
            for (int i = 0; i < totalTiles; i++)
            {
                string p = Path.Combine(tmp, $"map_tiles_{i}.json");
                File.WriteAllText(p, SampleMapTilesJson);
                Assert.NotNull(MapTileData.Load(p));
                Assert.True(MapTileData.CachedArtifactCount <= MapTileData.MaxCachedArtifacts);
            }
            Assert.Equal(MapTileData.MaxCachedArtifacts, MapTileData.CachedArtifactCount);
            MapTileData.ClearCache();
            Assert.Equal(0, MapTileData.CachedArtifactCount);
        }
        finally
        {
            Directory.SetCurrentDirectory(originalCwd);
            ProgramLoader.ClearModOverlay();
            MapTileData.ClearModOverlay();
            ProgramLoader.ClearCache();
            MapTileData.ClearCache();
            Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public void StreamingParser_RejectsInvalidNumericTokenTypesWithFormatException()
    {
        string tmp = CreateTempDir("prog_bad_numeric_tokens");
        try
        {
            ProgramLoader.ClearCache();
            string[] badCases =
            {
                "{ \"common_events\": [ { \"id\": 1, \"slots\": [ { \"op\": \"101\" } ] } ] }",
                "{ \"common_events\": [ { \"id\": 1, \"slots\": [ { \"op\": 101, \"branch_depth\": true } ] } ] }",
                "{ \"common_events\": [ { \"id\": 1.5, \"slots\": [] } ] }",
                "{ \"common_events\": [ { \"id\": 1, \"return_value_id\": -1, \"slots\": [] } ] }",
                "{ \"common_events\": [ { \"id\": 1, \"return_value_id\": \"42\", \"slots\": [] } ] }",
                "{ \"common_events\": [ { \"id\": 1, \"self_base\": null, \"slots\": [] } ] }",
                "{ \"maps\": [ { \"id\": \"5\", \"file\": \"Map.mps\", \"events\": [] } ] }",
                "{ \"maps\": [ { \"id\": 5, \"file\": \"Map.mps\", \"width\": [], \"events\": [] } ] }",
                "{ \"maps\": [ { \"id\": 5, \"file\": \"Map.mps\", \"height\": {}, \"events\": [] } ] }",
                "{ \"maps\": [ { \"id\": 5, \"file\": \"Map.mps\", \"tileset_id\": false, \"events\": [] } ] }",
                "{ \"maps\": [ { \"id\": 5, \"file\": \"Map.mps\", \"events\": [ { \"id\": \"1\" } ] } ] }",
                "{ \"maps\": [ { \"id\": 5, \"file\": \"Map.mps\", \"events\": [ { \"id\": 1, \"return_value_id\": -5 } ] } ] }",
                "{ \"maps\": [ { \"id\": 5, \"file\": \"Map.mps\", \"events\": [ { \"id\": 1, \"self_base\": \"100\" } ] } ] }",
                "{ \"maps\": [ { \"id\": 5, \"file\": \"Map.mps\", \"events\": [ { \"id\": 1, \"page_count\": true } ] } ] }",
                "{ \"maps\": [ { \"id\": 5, \"file\": \"Map.mps\", \"events\": [ { \"id\": 1, \"x\": \"3\" } ] } ] }",
                "{ \"maps\": [ { \"id\": 5, \"file\": \"Map.mps\", \"events\": [ { \"id\": 1, \"y\": null } ] } ] }",
                "{ \"maps\": [ { \"id\": 5, \"file\": \"Map.mps\", \"events\": [ { \"id\": 1, \"page\": 0.5 } ] } ] }",
                "{ \"maps\": [ { \"id\": 5, \"file\": \"Map.mps\", \"events\": [ { \"id\": 1, \"trigger\": [] } ] } ] }",
                "{ \"maps\": [ { \"id\": 5, \"file\": \"Map.mps\", \"events\": [ { \"id\": 1, \"direction\": {} } ] } ] }",
                "{ \"maps\": [ { \"id\": 5, \"file\": \"Map.mps\", \"events\": [ { \"id\": 1, \"features\": \"0\" } ] } ] }",
                "{ \"maps\": [ { \"id\": 5, \"file\": \"Map.mps\", \"events\": [ { \"id\": 1, \"collision_width\": \"1\" } ] } ] }",
                "{ \"maps\": [ { \"id\": 5, \"file\": \"Map.mps\", \"events\": [ { \"id\": 1, \"collision_height\": \"1\" } ] } ] }",
                "{ \"maps\": [ { \"id\": 5, \"file\": \"Map.mps\", \"events\": [ { \"id\": 1, \"stats\": { \"real_instructions\": \"2\" } } ] } ] }",
                "{ \"maps\": [ { \"id\": 5, \"file\": \"Map.mps\", \"events\": [ { \"id\": 1, \"trigger_conditions\": [ { \"enabled\": true, \"operator_code\": \"2\" } ] } ] } ] }",
            };

            for (int i = 0; i < badCases.Length; i++)
            {
                string p = Path.Combine(tmp, $"bad_num_{i}.json");
                File.WriteAllText(p, badCases[i]);
                string stderr = CaptureStderr(() =>
                {
                    Assert.Empty(ProgramLoader.LoadCommonEvents(p));
                    Assert.Null(ProgramLoader.LoadMap(p, "Map.mps", 5));
                });
                Assert.Contains(nameof(FormatException), stderr, StringComparison.Ordinal);
            }
        }
        finally
        {
            ProgramLoader.ClearCache();
            Directory.Delete(tmp, recursive: true);
        }
    }

    private static string CaptureStderr(Action action)
    {
        TextWriter previous = Console.Error;
        using var writer = new StringWriter();
        Console.SetError(writer);
        try
        {
            action();
            return writer.ToString();
        }
        finally
        {
            Console.SetError(previous);
        }
    }

    private static void AssertProgramsEqual(Program expected, Program actual)
    {
        Assert.Equal(expected.Id, actual.Id);
        Assert.Equal(expected.Title, actual.Title);
        Assert.Equal(expected.ReturnValueId, actual.ReturnValueId);
        Assert.Equal(expected.SelfBase, actual.SelfBase);
        Assert.Equal(expected.RunCondition, actual.RunCondition);
        Assert.Equal(expected.ConditionOperator, actual.ConditionOperator);
        Assert.Equal(expected.ConditionVariable, actual.ConditionVariable);
        Assert.Equal(expected.ConditionValue, actual.ConditionValue);
        Assert.Equal(expected.Slots.Count, actual.Slots.Count);
        for (int i = 0; i < expected.Slots.Count; i++)
        {
            Slot es = expected.Slots[i];
            Slot aslot = actual.Slots[i];
            Assert.Equal(es.Opcode, aslot.Opcode);
            Assert.Equal(es.BranchDepth, aslot.BranchDepth);
            Assert.Equal(es.Params, aslot.Params);
            Assert.Equal(es.Strings, aslot.Strings);
            if (es.MoveRoute == null)
            {
                Assert.Null(aslot.MoveRoute);
            }
            else
            {
                Assert.NotNull(aslot.MoveRoute);
                Assert.Equal(es.MoveRoute.AnimationFrequency, aslot.MoveRoute!.AnimationFrequency);
                Assert.Equal(es.MoveRoute.BehaviorOptions, aslot.MoveRoute.BehaviorOptions);
                Assert.Equal(es.MoveRoute.MoveFrequency, aslot.MoveRoute.MoveFrequency);
                Assert.Equal(es.MoveRoute.MoveRouteMode, aslot.MoveRoute.MoveRouteMode);
                Assert.Equal(es.MoveRoute.MoveSpeed, aslot.MoveRoute.MoveSpeed);
                Assert.Equal(es.MoveRoute.RouteOptions, aslot.MoveRoute.RouteOptions);
                Assert.Equal(es.MoveRoute.Commands.Count, aslot.MoveRoute.Commands.Count);
                for (int j = 0; j < es.MoveRoute.Commands.Count; j++)
                {
                    Assert.Equal(es.MoveRoute.Commands[j].Kind, aslot.MoveRoute.Commands[j].Kind);
                    Assert.Equal(es.MoveRoute.Commands[j].U32Args, aslot.MoveRoute.Commands[j].U32Args);
                    Assert.Equal(es.MoveRoute.Commands[j].U8Args, aslot.MoveRoute.Commands[j].U8Args);
                }
            }
        }
    }

    private static void WriteBrotli(string path, string utf8Text)
    {
        byte[] raw = Encoding.UTF8.GetBytes(utf8Text);
        using FileStream fs = File.Create(path);
        using var br = new BrotliStream(fs, CompressionLevel.Fastest, leaveOpen: false);
        br.Write(raw, 0, raw.Length);
    }

    private static void WriteZip(string path, params (string Entry, byte[] Bytes)[] entries)
    {
        using FileStream fs = File.Create(path);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: false);
        foreach ((string entryName, byte[] bytes) in entries)
        {
            ZipArchiveEntry entry = zip.CreateEntry(entryName);
            using Stream s = entry.Open();
            s.Write(bytes, 0, bytes.Length);
        }
    }

    private static void WriteLargeSyntheticProgramsJson(string path, int commonEventCount, int slotsPerEvent)
    {
        using var sw = new StreamWriter(path, append: false, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        sw.Write("{\"common_events\":[");
        for (int ce = 0; ce < commonEventCount; ce++)
        {
            if (ce > 0) sw.Write(',');
            sw.Write("{\"id\":");
            sw.Write(ce + 1);
            sw.Write(",\"title\":\"CE");
            sw.Write(ce);
            sw.Write("\",\"slots\":[");
            for (int s = 0; s < slotsPerEvent; s++)
            {
                if (s > 0) sw.Write(',');
                sw.Write("{\"op\":101,\"params\":[");
                sw.Write(ce);
                sw.Write(',');
                sw.Write(s);
                sw.Write(",3,4],\"strings\":[\"s");
                sw.Write(ce);
                sw.Write('_');
                sw.Write(s);
                sw.Write("\"]}");
            }
            sw.Write("]}");
        }
        sw.Write("],\"maps\":[");
        sw.Write("{\"id\":2,\"file\":\"Map002.mps\",\"name\":\"Room\",\"width\":10,\"height\":10,\"tileset_id\":0,\"events\":[]},");
        sw.Write("{\"id\":1008,\"file\":\"TitleMap.mps\",\"name\":\"Title\",\"width\":10,\"height\":10,\"tileset_id\":0,\"events\":[]}");
        sw.Write("]}");
    }
}
