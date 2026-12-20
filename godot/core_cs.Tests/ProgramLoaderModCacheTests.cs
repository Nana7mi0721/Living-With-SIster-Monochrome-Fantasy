using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using Lwsmf.Core;
using Xunit;
using static Lwsmf.Core.Tests.AuditTestFixtures;

[assembly: Xunit.CollectionBehavior(DisableTestParallelization = true)]

namespace Lwsmf.Core.Tests;

public sealed class ProgramLoaderModCacheTests
{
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
