using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Lwsmf.Core.Tests;

public sealed class SaveCompatibilityTests
{
    private static SaveState SampleState(int slot) => new()
    {
        Schema = SaveState.SchemaName,
        SchemaVersion = SaveState.SchemaVersionNumber,
        SavedAt = $"2026-12-21T00:00:{slot:00}Z",
        MapId = 1005,
        MapFile = "SampleMapA.mps",
        LeaderX = slot,
        LeaderY = slot + 1,
        PlayFrames = 3600L * slot,
        Vars = new List<int>(Enumerable.Range(0, 800).Select(index => index == 0 ? slot : index % 97)),
        StrVars = new List<string> { $"slot-{slot}", "妹！生活" },
        Audio = new List<SavedAudio>
        {
            new() { Channel = 0, File = "BGM/title.ogg", Volume = 80, Tempo = 100 },
        },
        Part1BitmapWords = [1, 2, 3, 4],
    };

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void NativeSlot_OlderSchemaVersion_ImportsAsCurrentVersion(int schemaVersion)
    {
        SaveState source = SampleState(1);
        string json = SaveCodec.ToJson(source).Replace(
            $"\"schema_version\": {SaveState.SchemaVersionNumber}",
            $"\"schema_version\": {schemaVersion}",
            StringComparison.Ordinal);

        byte[] payload = System.Text.Encoding.UTF8.GetBytes(json);
        (ISaveFormatAdapter? adapter, SaveProbeResult probe) = SaveFormatRegistry.Probe(payload);
        SaveImportResult imported = SaveFormatRegistry.NativeJson.Import(payload, new SaveImportContext());

        Assert.NotNull(adapter);
        Assert.Equal(SaveFormatIds.NativeJson, adapter!.FormatId);
        Assert.Equal(SaveMatch.Exact, probe.Match);
        Assert.True(imported.Ok, imported.Error);
        Assert.NotNull(imported.State);
        Assert.Equal(SaveState.SchemaVersionNumber, imported.State!.SchemaVersion);
        Assert.Equal(source.PlayFrames, imported.State.PlayFrames);
        Assert.Equal(source.LeaderX, imported.State.LeaderX);
        Assert.Equal(source.StrVars, imported.State.StrVars);
    }

    [Fact]
    public void NativeSlot_FutureSchemaVersion_IsRejected()
    {
        string json = SaveCodec.ToJson(SampleState(1)).Replace(
            $"\"schema_version\": {SaveState.SchemaVersionNumber}",
            $"\"schema_version\": {SaveState.SchemaVersionNumber + 1}",
            StringComparison.Ordinal);

        SaveImportResult imported = SaveFormatRegistry.NativeJson.Import(
            System.Text.Encoding.UTF8.GetBytes(json), new SaveImportContext());

        Assert.False(imported.Ok);
        Assert.Null(imported.State);
    }

    [Theory]
    [InlineData(SaveFormatIds.SteamWolf, 0x008C)]
    [InlineData(SaveFormatIds.DlsiteWolf, 0x008E)]
    public void ExportedWolfSlot_ReimportsIntoOriginalFormat(string formatId, int expectedVersion)
    {
        SaveState source = SampleState(4);
        byte[]? expectedTrailer = null;
        if (formatId == SaveFormatIds.DlsiteWolf)
        {
            expectedTrailer = Enumerable.Repeat((byte)0x7F, LegacySaveExporter.TrailerLen142).ToArray();
            source.Part2TrailerBase64 = Convert.ToBase64String(expectedTrailer);
        }
        ISaveFormatAdapter adapter = SaveFormatRegistry.GetById(formatId)!;
        SaveExportResult exported = adapter.Export(source, new SaveExportContext { SlotNumber = 4 });
        Assert.True(exported.Ok, exported.Error);

        const string fileName = "SaveData04.sav";
        (ISaveFormatAdapter? probedAdapter, SaveProbeResult probe) = SaveFormatRegistry.Probe(
            exported.Payload, new SaveProbeContext { FileName = fileName });
        SaveImportResult imported = adapter.Import(exported.Payload, new SaveImportContext { SlotIndex = 4, FileName = fileName });

        Assert.NotNull(probedAdapter);
        Assert.Equal(formatId, probedAdapter!.FormatId);
        Assert.Equal(SaveMatch.Exact, probe.Match);
        Assert.Equal(expectedVersion, probe.SourceVersion);
        Assert.True(imported.Ok, imported.Error);
        Assert.NotNull(imported.State);
        Assert.Equal(source.PlayFrames, imported.State!.PlayFrames);
        Assert.Equal(source.Vars.Take(32), imported.State.Vars.Take(32));
        Assert.Equal(source.Audio[0].File, imported.State.Audio[0].File);
        Assert.Equal(source.Part1BitmapWords, imported.State.Part1BitmapWords);
        Assert.Equal(expectedTrailer == null ? null : Convert.ToBase64String(expectedTrailer),
            imported.State.Part2TrailerBase64);
    }

    [Fact]
    public void ExportedHboxSlot_ReimportsIntoOriginalFormat()
    {
        SaveState source = SampleState(5);
        ISaveFormatAdapter adapter = SaveFormatRegistry.HboxRmmv;
        SaveExportResult exported = adapter.Export(source, new SaveExportContext { SlotNumber = 5 });
        Assert.True(exported.Ok, exported.Error);

        (ISaveFormatAdapter? probedAdapter, SaveProbeResult probe) = SaveFormatRegistry.Probe(
            exported.Payload, new SaveProbeContext { FileName = "file5.rpgsave" });
        SaveImportResult imported = adapter.Import(exported.Payload,
            new SaveImportContext { SlotIndex = 5, FileName = "file5.rpgsave" });

        Assert.NotNull(probedAdapter);
        Assert.Equal(SaveFormatIds.HboxRmmv, probedAdapter!.FormatId);
        Assert.Equal(SaveMatch.Exact, probe.Match);
        Assert.True(imported.Ok, imported.Error);
        Assert.NotNull(imported.State);
        Assert.Equal(source.PlayFrames, imported.State!.PlayFrames);
        Assert.Equal(source.Vars[WolfIds.VarDay], imported.State.Vars[WolfIds.VarDay]);
        Assert.Equal(0, imported.State.Vars[0]);
    }

    [Theory]
    [InlineData("{\"1425\":5}", 5)]
    [InlineData("{\"1425\":0}", 0)]
    [InlineData("{}", 1)]
    public void HboxBundleUsesSlotProgressOnlyForMissingSystemEntries(string variables, int expected)
    {
        var adapter = SaveFormatRegistry.HboxRmmv;
        SaveImportResult system = adapter.ImportCommonJson(
            $"{{\"gameVariables\":{variables}}}", new SaveImportContext { IsSystem = true });
        Assert.True(system.Ok, system.Error);
        SaveImportResult slot = adapter.ImportSlotJson(HboxRmmvSaveAdapter.BuildSlotJson(SampleState(1)),
            new SaveImportContext { CommonVariables = new Dictionary<int, int> { [1425] = 1, [1426] = 7 } });
        Assert.True(slot.Ok, slot.Error);

        string bundle = HboxRmmvSaveAdapter.BuildLocalStorageBundleJson(
            new Dictionary<int, SaveState> { [1] = slot.State! }, system.State, out int count);
        Assert.Equal(1, count);
        Assert.True(HboxRmmvSaveAdapter.TryParseBundle(bundle, out var slots, out string? common));
        Assert.True(slots.ContainsKey(1));
        Assert.NotNull(common);
        string? json = LzStringCodec.DecompressFromBase64(common);
        Assert.NotNull(json);
        Assert.True(HboxVariableMap.TryParseCommonVariables(json, out var progress, out _));
        Assert.Equal(expected, progress[1425]);
        Assert.Equal(7, progress[1426]);
        Assert.Equal(0, progress[1427]);
    }

    [Fact]
    public void HboxImport_MapFileMatchesCanonicalRuntimeSaveFormat()
    {
        // GameSession.BuildSaveState writes MapId=1005 and MapFile="SampleMapA.mps"
        // (programs.json / map_tiles.json leaf name); ProgramLoader.MapMatches also
        // resolves MapData/SampleMapA.mps via leaf match. Keep HBOX import on the
        // same canonical MapFile used by runtime saves.
        SaveState state = SampleState(1);
        state.SourceFormat = SaveFormatIds.HboxRmmv;
        state.MapId = 1005;
        state.MapFile = "SampleMapA.mps";
        state.Vars = new List<int>(new int[800]);
        state.Vars[WolfIds.VarDay] = 1;

        ISaveFormatAdapter hbox = SaveFormatRegistry.HboxRmmv;
        SaveExportResult exported = hbox.Export(state, new SaveExportContext { SlotNumber = 1 });
        Assert.True(exported.Ok, exported.Error);

        SaveImportResult imported = hbox.Import(exported.Payload, new SaveImportContext
        {
            SlotIndex = 0,
            FileName = "file1.rpgsave",
            MapId = 1005,
            MapFile = "SampleMapA.mps",
        });
        Assert.True(imported.Ok, imported.Error);
        Assert.NotNull(imported.State);
        Assert.Equal(1005, imported.State!.MapId);
        Assert.Equal("SampleMapA.mps", imported.State.MapFile);
        Assert.Equal(SaveFormatIds.HboxRmmv, imported.State.SourceFormat);
        Assert.Equal(1, imported.State.Vars[WolfIds.VarDay]);
    }

    [Fact]
    public void OriginalSteamSave_ProbesAndImportsWithoutWritingSource()
    {
        string? saveDir = Environment.GetEnvironmentVariable("LWSMF_COMPAT_RETAIL_SAVE_DIR");
        if (string.IsNullOrWhiteSpace(saveDir) || !Directory.Exists(saveDir))
        {
            return;
        }

        int importedCount = 0;
        foreach (string slotFile in Directory.EnumerateFiles(saveDir, "SaveData??.sav")
                     .Concat(Directory.EnumerateFiles(saveDir, "SAVEDATA??.SAV")))
        {
            byte[] raw = File.ReadAllBytes(slotFile);
            (ISaveFormatAdapter? probeAdapter, SaveProbeResult probe) = SaveFormatRegistry.Probe(
                raw, new SaveProbeContext { FileName = Path.GetFileName(slotFile) });
            Assert.NotNull(probeAdapter);
            Assert.Equal(SaveMatch.Exact, probe.Match);
            SaveImportResult imported = probeAdapter!.Import(raw,
                new SaveImportContext { FileName = Path.GetFileName(slotFile) });

            Assert.True(imported.Ok, $"{slotFile}: {imported.Error}");
            Assert.NotNull(imported.State);
            Assert.Equal(SaveState.SchemaVersionNumber, imported.State!.SchemaVersion);
            importedCount++;
        }

        Assert.True(importedCount > 0, "LWSMF_COMPAT_RETAIL_SAVE_DIR contained no SaveData??.sav files");
    }

    [Fact]
    public void OriginalDlsiteSave_ProbesAsDlsite_AndExportsToAllFormats()
    {
        string? saveDir = Environment.GetEnvironmentVariable("LWSMF_COMPAT_DLSITE_SAVE_DIR");
        if (string.IsNullOrWhiteSpace(saveDir) || !Directory.Exists(saveDir))
        {
            return;
        }

        string[] slotFiles = Directory.EnumerateFiles(saveDir, "SaveData??.sav")
            .Concat(Directory.EnumerateFiles(saveDir, "SAVEDATA??.SAV"))
            .OrderBy(path => path)
            .ToArray();
        Assert.True(slotFiles.Length > 0, "LWSMF_COMPAT_DLSITE_SAVE_DIR contained no SaveData??.sav files");

        foreach (string slotFile in slotFiles)
        {
            byte[] raw = File.ReadAllBytes(slotFile);
            (ISaveFormatAdapter? adapter, SaveProbeResult probe) = SaveFormatRegistry.Probe(
                raw, new SaveProbeContext { FileName = Path.GetFileName(slotFile) });
            Assert.NotNull(adapter);
            Assert.Equal(SaveFormatIds.DlsiteWolf, adapter!.FormatId);
            Assert.Equal(SaveMatch.Exact, probe.Match);
            Assert.InRange(probe.SourceVersion ?? 0, LegacySaveExporter.Dlsite141FileVersion,
                LegacySaveExporter.DlsiteFileVersion);

            SaveImportResult imported = adapter.Import(raw,
                new SaveImportContext { FileName = Path.GetFileName(slotFile), SlotIndex = 1 });
            Assert.True(imported.Ok, imported.Error);
            Assert.NotNull(imported.State);

            foreach (string formatId in new[]
                     { SaveFormatIds.NativeJson, SaveFormatIds.SteamWolf, SaveFormatIds.DlsiteWolf, SaveFormatIds.HboxRmmv })
            {
                ISaveFormatAdapter exportAdapter = SaveFormatRegistry.GetById(formatId)!;
                SaveExportResult exported = exportAdapter.Export(imported.State!, new SaveExportContext { SlotNumber = 1 });
                Assert.True(exported.Ok, exported.Error);

                (ISaveFormatAdapter? reProbeAdapter, SaveProbeResult reProbe) = SaveFormatRegistry.Probe(
                    exported.Payload, new SaveProbeContext { FileName = "save_01.json" });
                Assert.NotNull(reProbeAdapter);
                Assert.Equal(formatId, reProbeAdapter!.FormatId);
                Assert.Equal(SaveMatch.Exact, reProbe.Match);

                SaveImportResult reimported = exportAdapter.Import(exported.Payload,
                    new SaveImportContext { FileName = "save_01.json", SlotIndex = 1 });
                Assert.True(reimported.Ok, reimported.Error);
                Assert.NotNull(reimported.State);
            }
        }

        string systemFile = Path.Combine(saveDir, "system.sav");
        if (File.Exists(systemFile))
        {
            byte[] raw = File.ReadAllBytes(systemFile);
            (ISaveFormatAdapter? adapter, SaveProbeResult probe) = SaveFormatRegistry.Probe(
                raw, new SaveProbeContext { FileName = "system.sav" });
            Assert.NotNull(adapter);
            Assert.Equal(SaveFormatIds.DlsiteWolf, adapter!.FormatId);
            Assert.True(probe.IsSystem, "lowercase system.sav must be detected as a system save");
            SaveImportResult imported = adapter.Import(raw,
                new SaveImportContext { FileName = "system.sav", IsSystem = true });
            Assert.True(imported.Ok, imported.Error);
            Assert.NotNull(imported.State);
        }
    }

    [Fact]
    public void ExportedNativeJson_ReimportsFromOriginalSaveAreaLayout()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "lwsmf-compat-" + Guid.NewGuid().ToString("N"));
        string originalSaveArea = Path.Combine(tempRoot, "Save");
        string exportedArea = Path.Combine(tempRoot, "Exported");
        Directory.CreateDirectory(originalSaveArea);
        Directory.CreateDirectory(exportedArea);

        try
        {
            SaveState source = SampleState(2);
            string originalPath = Path.Combine(originalSaveArea, "save_02.json");
            File.WriteAllBytes(originalPath, SaveCodec.ToBytes(source));
            byte[] originalBytes = File.ReadAllBytes(originalPath);

            SaveState loaded = SaveCodec.Read(originalPath)!;
            Assert.NotNull(loaded);
            SaveExportResult exported = SaveFormatRegistry.NativeJson.Export(loaded, new SaveExportContext { SlotNumber = 2 });
            Assert.True(exported.Ok, exported.Error);

            string exportedPath = Path.Combine(exportedArea, "save_02.json");
            File.WriteAllBytes(exportedPath, exported.Payload);
            SaveImportResult imported = SaveFormatRegistry.NativeJson.Import(
                File.ReadAllBytes(exportedPath), new SaveImportContext { FileName = "save_02.json", SlotIndex = 2 });

            Assert.True(imported.Ok, imported.Error);
            Assert.NotNull(imported.State);
            Assert.Equal(source.PlayFrames, imported.State!.PlayFrames);
            Assert.Equal(source.Vars, imported.State.Vars);
            Assert.Equal(originalBytes, File.ReadAllBytes(originalPath));
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void BatchExport_WolfAndHboxFiles_ReimportAfterBeingPlacedInSaveArea()
    {
        SaveState source = SampleState(6);
        string tempRoot = Path.Combine(Path.GetTempPath(), "lwsmf-compat-" + Guid.NewGuid().ToString("N"));
        string saveArea = Path.Combine(tempRoot, "Save");
        Directory.CreateDirectory(saveArea);

        try
        {
            foreach (string formatId in new[]
                     {
                         SaveFormatIds.SteamWolf, SaveFormatIds.DlsiteWolf, SaveFormatIds.HboxRmmv
                     })
            {
                string subDir = Path.Combine(saveArea, formatId.Replace('.', '_'));
                Directory.CreateDirectory(subDir);
                string fileName = formatId == SaveFormatIds.HboxRmmv ? "file1.rpgsave" : "SaveData01.sav";
                string exportedPath = Path.Combine(subDir, fileName);

                ISaveFormatAdapter adapter = SaveFormatRegistry.GetById(formatId)!;
                SaveExportResult exported = adapter.Export(source, new SaveExportContext { SlotNumber = 1 });
                Assert.True(exported.Ok, exported.Error);
                File.WriteAllBytes(exportedPath, exported.Payload);

                byte[] fromSaveArea = File.ReadAllBytes(exportedPath);
                (ISaveFormatAdapter? probedAdapter, SaveProbeResult probe) = SaveFormatRegistry.Probe(
                    fromSaveArea, new SaveProbeContext { FileName = fileName });
                Assert.NotNull(probedAdapter);
                Assert.Equal(formatId, probedAdapter!.FormatId);
                Assert.Equal(SaveMatch.Exact, probe.Match);

                SaveImportResult imported = adapter.Import(fromSaveArea,
                    new SaveImportContext { SlotIndex = 1, FileName = fileName });
                Assert.True(imported.Ok, imported.Error);
                Assert.NotNull(imported.State);
                Assert.Equal(source.PlayFrames, imported.State!.PlayFrames);
                Assert.Equal(SaveState.SchemaVersionNumber, imported.State.SchemaVersion);
            }

            Assert.Equal(3, Directory.GetFiles(saveArea, "*", SearchOption.AllDirectories).Length);
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void OriginalSteamSave_ExportFormats_ReimportFromRestoredSaveArea()
    {
        string? sourceDir = Environment.GetEnvironmentVariable("LWSMF_COMPAT_RETAIL_SAVE_DIR");
        if (string.IsNullOrWhiteSpace(sourceDir) || !Directory.Exists(sourceDir))
        {
            return;
        }

        string sourcePath = Path.Combine(sourceDir, "SaveData01.sav");
        if (!File.Exists(sourcePath))
        {
            sourcePath = Directory.EnumerateFiles(sourceDir, "SaveData??.sav").OrderBy(path => path).FirstOrDefault() ?? "";
        }
        Assert.False(string.IsNullOrEmpty(sourcePath), "no retail SaveData??.sav source found");

        byte[] originalBytes = File.ReadAllBytes(sourcePath);
        SaveImportResult imported = SaveFormatRegistry.SteamWolf.Import(originalBytes,
            new SaveImportContext { FileName = Path.GetFileName(sourcePath), SlotIndex = 1 });
        Assert.True(imported.Ok, imported.Error);
        Assert.NotNull(imported.State);

        string saveArea = Path.Combine(Path.GetTempPath(), "lwsmf-compat-" + Guid.NewGuid().ToString("N"), "Save");
        Directory.CreateDirectory(saveArea);
        try
        {
            foreach ((string formatId, string fileName) in new[]
                     {
                         (SaveFormatIds.SteamWolf, "SaveData01.sav"),
                         (SaveFormatIds.DlsiteWolf, "SaveData01.sav"),
                         (SaveFormatIds.HboxRmmv, "file1.rpgsave"),
                         (SaveFormatIds.NativeJson, "save_01.json"),
                     })
            {
                ISaveFormatAdapter adapter = SaveFormatRegistry.GetById(formatId)!;
                SaveExportResult exported = adapter.Export(imported.State!, new SaveExportContext { SlotNumber = 1 });
                Assert.True(exported.Ok, exported.Error);

                string exportedPath = Path.Combine(saveArea, fileName);
                File.WriteAllBytes(exportedPath, exported.Payload);
                byte[] fromSaveArea = File.ReadAllBytes(exportedPath);

                (ISaveFormatAdapter? probedAdapter, SaveProbeResult probe) = SaveFormatRegistry.Probe(
                    fromSaveArea, new SaveProbeContext { FileName = fileName });
                Assert.NotNull(probedAdapter);
                Assert.Equal(formatId, probedAdapter!.FormatId);
                Assert.Equal(SaveMatch.Exact, probe.Match);

                SaveImportResult reimported = adapter.Import(fromSaveArea,
                    new SaveImportContext { FileName = fileName, SlotIndex = 1 });
                Assert.True(reimported.Ok, reimported.Error);
                Assert.NotNull(reimported.State);
                Assert.Equal(SaveState.SchemaVersionNumber, reimported.State!.SchemaVersion);
            }

            Assert.Equal(originalBytes, File.ReadAllBytes(sourcePath));
        }
        finally
        {
            Directory.Delete(Directory.GetParent(saveArea)!.FullName, recursive: true);
        }
    }

    [Fact]
    public void HboxDiscoverySave_ExportsToAllFormats_AndReimports()
    {
        string? sourceRoot = Environment.GetEnvironmentVariable("LWSMF_COMPAT_HBOX_SAVE_DIR");
        string hboxPath = "";
        if (!string.IsNullOrWhiteSpace(sourceRoot) && Directory.Exists(sourceRoot))
        {
            hboxPath = Directory.EnumerateFiles(sourceRoot, "file1.rpgsave").FirstOrDefault() ?? "";
        }
        if (string.IsNullOrEmpty(hboxPath))
        {
            return;
        }

        byte[] raw = File.ReadAllBytes(hboxPath);
        (ISaveFormatAdapter? probeAdapter, SaveProbeResult probe) = SaveFormatRegistry.Probe(
            raw, new SaveProbeContext { FileName = "file1.rpgsave" });
        Assert.NotNull(probeAdapter);
        Assert.Equal(SaveFormatIds.HboxRmmv, probeAdapter!.FormatId);
        Assert.Equal(SaveMatch.Exact, probe.Match);

        SaveImportResult imported = SaveFormatRegistry.HboxRmmv.Import(raw,
            new SaveImportContext { FileName = "file1.rpgsave", SlotIndex = 1 });
        Assert.True(imported.Ok, imported.Error);
        Assert.NotNull(imported.State);

        foreach (string formatId in new[]
                 { SaveFormatIds.NativeJson, SaveFormatIds.SteamWolf, SaveFormatIds.DlsiteWolf, SaveFormatIds.HboxRmmv })
        {
            ISaveFormatAdapter adapter = SaveFormatRegistry.GetById(formatId)!;
            SaveExportResult exported = adapter.Export(imported.State!, new SaveExportContext { SlotNumber = 1 });
            Assert.True(exported.Ok, exported.Error);

            (ISaveFormatAdapter? reProbeAdapter, SaveProbeResult reProbe) = SaveFormatRegistry.Probe(
                exported.Payload, new SaveProbeContext { FileName = "save_01.json" });
            Assert.NotNull(reProbeAdapter);
            Assert.Equal(formatId, reProbeAdapter!.FormatId);
            Assert.Equal(SaveMatch.Exact, reProbe.Match);

            SaveImportResult reimported = adapter.Import(exported.Payload,
                new SaveImportContext { FileName = "save_01.json", SlotIndex = 1 });
            Assert.True(reimported.Ok, reimported.Error);
            Assert.NotNull(reimported.State);
            Assert.Equal(SaveState.SchemaVersionNumber, reimported.State!.SchemaVersion);
        }

        Assert.Equal(raw, File.ReadAllBytes(hboxPath));
    }

    [Fact]
    public void SyntheticSaveMatrixPreservesMappedProgressAcrossEveryNativeBridge()
    {
        ISaveFormatAdapter[] formats =
        [
            SaveFormatRegistry.NativeJson, SaveFormatRegistry.SteamWolf, SaveFormatRegistry.DlsiteWolf,
            SaveFormatRegistry.HboxRmmv, SaveFormatRegistry.R24Wsv
        ];
        var seed = new SaveState
        {
            MapId = 1006, MapFile = "SampleMapB.mps", LeaderX = 13, LeaderY = 27, Facing = 6,
            PlayFrames = 7380, SavedAt = "2026-12-21T00:00:01Z",
            Vars = new List<int>(new int[WolfIds.VarPollMax]),
            StrVars = ["hero", "旅の記録"],
            SysVars = [1, 8, 2000, 413, 227],
            CommonSelf = [new() { Id = 42, NumMap = new() { [603] = 93 } }],
        };
        seed.Vars[WolfIds.VarDay] = 23;
        seed.Vars[7] = 12345;
        seed.Vars[503] = 3;
        seed.Vars[550] = 5;
        seed.Vars[626] = 8;
        seed.Vars[548] = 17;

        int executedCombinations = 0;
        foreach (ISaveFormatAdapter source in formats)
        {
            SaveState imported = ConvertSyntheticSlot(seed, source, isSource: true);
            SaveState native = ConvertSyntheticSlot(imported, SaveFormatRegistry.NativeJson);
            foreach (ISaveFormatAdapter target in formats)
            {
                SaveState result = ConvertSyntheticSlot(native, target);
                bool nativeOnly = source == SaveFormatRegistry.NativeJson && target == SaveFormatRegistry.NativeJson;
                bool viaHbox = source == SaveFormatRegistry.HboxRmmv || target == SaveFormatRegistry.HboxRmmv;
                Assert.Equal(nativeOnly ? (1006, "SampleMapB.mps", 13, 27, 6) : (1005, "SampleMapA.mps", 0, 0, 2),
                    (result.MapId, result.MapFile, result.LeaderX, result.LeaderY, result.Facing));
                Assert.Equal(7380, result.PlayFrames);
                Assert.Equal(23, result.Vars[WolfIds.VarDay]);
                Assert.Equal(12345, result.Vars[7]);
                Assert.Equal((3, 5, 8), (result.Vars[503], result.Vars[550], result.Vars[626]));
                Assert.Equal(viaHbox ? 0 : 17, result.Vars[548]);
                Assert.Equal(viaHbox ? "" : "旅の記録", result.StrVars.ElementAtOrDefault(1) ?? "");
                Assert.Equal(viaHbox ? (512, 240) : (413, 227),
                    (result.SysVars[WolfIds.SysChoiceAnchorX], result.SysVars[WolfIds.SysChoiceAnchorY]));
                if (viaHbox) Assert.Empty(result.CommonSelf);
                else Assert.Equal(93, Assert.Single(result.CommonSelf, bank => bank.Id == 42).ExpandNums()[603]);
                if (source == SaveFormatRegistry.HboxRmmv && (target == source || target == SaveFormatRegistry.NativeJson))
                {
                    var shared = HboxRmmvSaveAdapter.CollectCommonOverrides(new Dictionary<int, SaveState> { [1] = result });
                    Assert.Equal(9, shared[1425]);
                }
                executedCombinations++;
            }
        }
        Assert.True(executedCombinations > 0);
        Assert.Equal(25, executedCombinations);
    }

    private static SaveState ConvertSyntheticSlot(SaveState input, ISaveFormatAdapter adapter, bool isSource = false)
    {
        SaveExportResult exported = adapter.Export(input, new SaveExportContext { SlotNumber = 1 });
        Assert.True(exported.Ok, exported.Error);
        byte[] payload = exported.Payload;
        if (isSource && adapter == SaveFormatRegistry.R24Wsv)
        {
            // Unity runtime keys outside the WOLF variable banks have no native equivalent.
            payload = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(payload) + "\nn 7000001 99\n");
        }
        var (detected, probe) = SaveFormatRegistry.Probe(payload);
        Assert.Equal(SaveMatch.Exact, probe.Match);
        Assert.Same(adapter, detected);
        SaveImportResult imported = adapter.Import(payload, new SaveImportContext
        {
            SlotIndex = 1,
            CommonVariables = isSource && adapter == SaveFormatRegistry.HboxRmmv
                ? new Dictionary<int, int> { [1425] = 9 } : null,
        });
        Assert.True(imported.Ok, imported.Error);
        SaveState state = Assert.IsType<SaveState>(imported.State);
        Assert.Equal(SaveState.SchemaVersionNumber, state.SchemaVersion);
        Assert.Equal(imported.Losses.Categories, state.LossManifest?.Categories ?? []);
        switch (adapter.FormatId)
        {
            case SaveFormatIds.NativeJson:
                Assert.Equal(input.SourceFormat ?? SaveFormatIds.NativeJson, state.SourceFormat);
                Assert.Equal(input.LossManifest?.Categories ?? [], imported.Losses.Categories);
                Assert.Equal(input.LossManifest?.Details ?? [], imported.Losses.Details);
                Assert.Equal(input.OpaquePayloadBase64, state.OpaquePayloadBase64);
                break;
            case SaveFormatIds.SteamWolf:
            case SaveFormatIds.DlsiteWolf:
                Assert.Contains("map_position", imported.Losses.Categories);
                Assert.Contains("event_instances", imported.Losses.Categories);
                Assert.Contains("sys_vars_tail", imported.Losses.Categories);
                Assert.DoesNotContain("string_vars", imported.Losses.Categories);
                break;
            case SaveFormatIds.HboxRmmv:
                Assert.Contains("string_vars", exported.Losses.Categories);
                Assert.Contains("map_position", imported.Losses.Categories);
                Assert.Contains("hbox_switches", imported.Losses.Categories);
                Assert.Contains("hbox_vars_unmapped", imported.Losses.Categories);
                Assert.Contains("string_vars", imported.Losses.Categories);
                break;
            case SaveFormatIds.R24Wsv:
                if (isSource) Assert.Equal(["r24_runtime_vars"], imported.Losses.Categories);
                else Assert.Empty(imported.Losses.Categories);
                break;
        }
        return state;
    }

    [Fact]
    public void CrossVersionMatrix_ImportRealSaves_ExportOtherFormats_AndReimport()
    {
        var inputs = new (string Label, string? Env, string FileName, string ExpectedSourceFormat)[]
        {
            ("steam", "LWSMF_COMPAT_RETAIL_SAVE_DIR", "SaveData01.sav", SaveFormatIds.SteamWolf),
            ("dlsite", "LWSMF_COMPAT_DLSITE_SAVE_DIR", "SaveData02.sav", SaveFormatIds.DlsiteWolf),
            ("hbox", "LWSMF_COMPAT_HBOX_SAVE_DIR", "file1.rpgsave", SaveFormatIds.HboxRmmv),
        };
        string[] targets = [SaveFormatIds.NativeJson, SaveFormatIds.SteamWolf, SaveFormatIds.DlsiteWolf, SaveFormatIds.HboxRmmv];
        string? outputDir = Environment.GetEnvironmentVariable("LWSMF_COMPAT_CROSS_OUTPUT_DIR");
        if (!string.IsNullOrWhiteSpace(outputDir))
        {
            Directory.CreateDirectory(outputDir);
        }

        foreach ((string label, string? env, string fileName, string expectedSourceFormat) in inputs)
        {
            string? sourceDir = env == null ? null : Environment.GetEnvironmentVariable(env);
            if (string.IsNullOrWhiteSpace(sourceDir) || !Directory.Exists(sourceDir))
            {
                continue;
            }

            string sourcePath = Directory.EnumerateFiles(sourceDir, fileName, SearchOption.AllDirectories).FirstOrDefault() ?? "";
            if (string.IsNullOrEmpty(sourcePath))
            {
                continue;
            }

            byte[] raw = File.ReadAllBytes(sourcePath);
            (ISaveFormatAdapter? sourceAdapter, SaveProbeResult sourceProbe) = SaveFormatRegistry.Probe(
                raw, new SaveProbeContext { FileName = fileName });
            Assert.NotNull(sourceAdapter);
            Assert.Equal(expectedSourceFormat, sourceAdapter!.FormatId);
            Assert.Equal(SaveMatch.Exact, sourceProbe.Match);

            SaveImportResult baseImport = sourceAdapter.Import(raw,
                new SaveImportContext { FileName = fileName, SlotIndex = 1 });
            Assert.True(baseImport.Ok, $"{label}: {baseImport.Error}");
            Assert.NotNull(baseImport.State);

            foreach (string targetFormat in targets)
            {
                ISaveFormatAdapter exportAdapter = SaveFormatRegistry.GetById(targetFormat)!;
                SaveExportResult exported = exportAdapter.Export(baseImport.State!, new SaveExportContext { SlotNumber = 1 });
                Assert.True(exported.Ok, $"{label}->{targetFormat}: {exported.Error}");

                if (!string.IsNullOrWhiteSpace(outputDir))
                {
                    string extension = targetFormat switch
                    {
                        SaveFormatIds.NativeJson => "json",
                        SaveFormatIds.HboxRmmv => "rpgsave",
                        _ => "sav",
                    };
                    string outputPath = Path.Combine(outputDir, $"{label}_to_{targetFormat}.{extension}");
                    File.WriteAllBytes(outputPath, exported.Payload);
                }

                (ISaveFormatAdapter? reProbeAdapter, SaveProbeResult reProbe) = SaveFormatRegistry.Probe(
                    exported.Payload, new SaveProbeContext { FileName = "save_01.json" });
                Assert.NotNull(reProbeAdapter);
                Assert.Equal(targetFormat, reProbeAdapter!.FormatId);
                Assert.Equal(SaveMatch.Exact, reProbe.Match);

                SaveImportResult reimported = reProbeAdapter.Import(exported.Payload,
                    new SaveImportContext { FileName = "save_01.json", SlotIndex = 1 });
                Assert.True(reimported.Ok, $"{label}->{targetFormat}: {reimported.Error}");
                Assert.NotNull(reimported.State);
                Assert.Equal(SaveState.SchemaVersionNumber, reimported.State!.SchemaVersion);
                Assert.Equal(baseImport.State!.PlayFrames, reimported.State.PlayFrames);
            }
        }
    }

    private static string WriteSyntheticDatabaseJson(string dir)
    {
        string dbPath = Path.Combine(dir, "database.json");
        const string json = """
        {
          "cdata": {
            "types": [
              {
                "data_id_method": 1,
                "fields": [
                  { "index": 0, "kind": "str", "raw": 2000 },
                  { "index": 0, "kind": "num", "raw": 1000 },
                  { "index": 1, "kind": "str", "raw": 2001 }
                ],
                "row_count": 2,
                "rows": [
                  { "numbers": [11], "strings": ["hero", "face_a.png"] },
                  { "numbers": [22], "strings": ["sister", "face_b.png"] }
                ]
              },
              {
                "data_id_method": 2,
                "fields": [
                  { "index": 0, "kind": "num", "raw": 1000 },
                  { "index": 1, "kind": "num", "raw": 1001 }
                ],
                "row_count": 2,
                "rows": [
                  { "numbers": [101, 202], "strings": [] },
                  { "numbers": [303, 404], "strings": [] }
                ]
              },
              {
                "data_id_method": 20002,
                "fields": [
                  { "index": 0, "kind": "num", "raw": 1000 },
                  { "index": 0, "kind": "str", "raw": 2000 }
                ],
                "row_count": 1,
                "rows": [
                  { "numbers": [77], "strings": ["untouched_base"] }
                ]
              }
            ]
          },
          "database": { "types": [] },
          "system": { "types": [] }
        }
        """;
        File.WriteAllText(dbPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        return dbPath;
    }

    private sealed record ParsedWolfExport(
        byte HeaderUtf8Flag,
        string Title,
        ushort FileVersion,
        int VarRowCount,
        int[] VarRowLengths,
        int StrVarCount,
        List<string> StrVars,
        List<(int Id, byte IsText, byte IsWin, string Name, int[] Vars61To63, int[] Vars85To89)> Pictures,
        List<(int DataIdMethod, uint[] FieldCfg, int RowCount, List<int[]> NumRows, List<string[]> StrRows)> VarDbTables);

    private static byte[] DecryptWolfPayload(byte[] encrypted)
    {
        byte[] buf = (byte[])encrypted.Clone();
        byte[] seeds = [buf[0], buf[3], buf[9]];
        int[] steps = [1, 2, 5];
        for (int p = 0; p < 3; p++)
        {
            uint state = seeds[p];
            int step = steps[p];
            for (int at = 0x14; at < buf.Length; at += step)
            {
                state = unchecked(state * 214013u + 2531011u);
                uint rnd = (state >> 16) & 0x7FFFu;
                buf[at] ^= (byte)((rnd >> 12) & 0xFFu);
            }
        }
        return buf;
    }

    private static ParsedWolfExport InspectExportedWolfSav(byte[] encrypted)
    {
        byte[] dec = DecryptWolfPayload(encrypted);
        Assert.Equal((byte)0x19, dec[0x14]);
        Assert.Equal((byte)0x19, dec[^1]);
        byte expectedChecksum = 0;
        for (int i = 0x14; i < dec.Length; i++) expectedChecksum = unchecked((byte)(expectedChecksum + dec[i]));
        Assert.Equal(expectedChecksum, encrypted[2]);

        using var ms = new MemoryStream(dec, 0x14, dec.Length - 0x14, writable: false);
        using var br = new BinaryReader(ms, Encoding.UTF8);

        static string ReadMemStr(BinaryReader r, int width)
        {
            int len = width == 2 ? r.ReadUInt16() : checked((int)r.ReadUInt32());
            byte[] raw = len > 0 ? r.ReadBytes(len) : Array.Empty<byte>();
            int end = raw.Length;
            while (end > 0 && raw[end - 1] == 0) end--;
            return Encoding.UTF8.GetString(raw, 0, end);
        }

        static void SkipObject(BinaryReader r)
        {
            r.ReadBytes(16 + 1 + 4);
            ReadMemStr(r, 2);
            r.ReadBytes(8 + 2);
            for (int s = 0; s < 2; s++)
            {
                r.ReadBytes(6);
                uint cnt = r.ReadUInt32();
                if (cnt < 0x8000_0000u)
                {
                    for (uint i = 0; i < cnt; i++)
                    {
                        r.ReadByte();
                        uint sub = r.ReadUInt32();
                        r.ReadBytes(checked((int)sub * 4));
                    }
                }
            }
            r.ReadBytes(12 + 3);
            uint c1 = r.ReadUInt32();
            if (c1 < 0x8000_0000u) r.ReadBytes(checked((int)c1 * 4));
            r.ReadBytes(2 + 16 + 4 + 12);
            ushort sc = r.ReadUInt16();
            if ((sc & 0x8000) == 0)
            {
                for (ushort i = 0; i < sc; i++) ReadMemStr(r, 4);
            }
            r.ReadBytes(4 + 1 + 16);
        }

        Assert.Equal((byte)0x19, br.ReadByte());
        string title = ReadMemStr(br, 2);
        ushort fileVer = br.ReadUInt16();

        // Part1
        br.ReadBytes(12);
        uint mw = br.ReadUInt32();
        uint mh = br.ReadUInt32();
        uint sent = br.ReadUInt32();
        if (sent != uint.MaxValue) br.ReadBytes(checked((int)(mw * mh * 3 - 1) * 4));
        ReadMemStr(br, 4);
        for (int i = 0; i < 31; i++) ReadMemStr(br, 4);
        uint bmCnt = br.ReadUInt32();
        if (bmCnt < 0x8000_0000u) br.ReadBytes(checked((int)bmCnt * 4));
        uint p1ObjCnt = br.ReadUInt32();
        if (p1ObjCnt < 0x8000_0000u) for (uint i = 0; i < p1ObjCnt; i++) SkipObject(br);
        br.ReadBytes(44);
        uint p1V3Cnt = br.ReadUInt32();
        if (p1V3Cnt < 0x8000_0000u) br.ReadBytes(checked((int)p1V3Cnt * 4));

        // Part2
        br.ReadBytes(2 + 19 * 4 + 6 + 4 + 6 + 9 * 4 + 1 + 2 + 8 + 8 + 12 + 1 + 4 + 8);
        br.ReadBytes(9);
        uint b100V1 = br.ReadUInt32();
        if (b100V1 < 0x8000_0000u) br.ReadBytes(checked((int)b100V1 * 4));
        uint b100V2 = br.ReadUInt32();
        if (b100V2 < 0x8000_0000u) br.ReadBytes(checked((int)b100V2 * 4));
        br.ReadBytes(11 * 4 + 2);
        ReadMemStr(br, 2);
        ReadMemStr(br, 2);
        br.ReadBytes(4 + 12);
        for (int a = 0; a < 2; a++) { ReadMemStr(br, 2); br.ReadBytes(12); }
        ReadMemStr(br, 2); ReadMemStr(br, 2); br.ReadByte();
        br.ReadByte();
        for (int m = 0; m < 3; m++) ReadMemStr(br, 2);
        br.ReadBytes(9 * 4); br.ReadBytes(16); br.ReadBytes(2);
        br.ReadBytes(32 * 4);
        ReadMemStr(br, 4);
        uint mds2Cnt = br.ReadUInt32();
        if (mds2Cnt < 0x8000_0000u) for (uint i = 0; i < mds2Cnt; i++) ReadMemStr(br, 4);
        if (fileVer >= LegacySaveExporter.Dlsite141FileVersion)
        {
            br.ReadBytes(fileVer >= LegacySaveExporter.DlsiteFileVersion
                ? LegacySaveExporter.TrailerLen142
                : LegacySaveExporter.TrailerLen141);
        }

        // Part3
        br.ReadUInt32();
        uint mapEvGroups = br.ReadUInt32();
        if (mapEvGroups < 0x8000_0000u)
        {
            for (uint g = 0; g < mapEvGroups; g++)
            {
                uint gc = br.ReadUInt32();
                if (gc >= 0x8000_0000u) continue;
                for (uint e = 0; e < gc; e++)
                {
                    byte per = br.ReadByte();
                    br.ReadBytes(per * 4);
                }
            }
        }
        int varRowCount = checked((int)br.ReadUInt32());
        int[] varRowLengths = new int[varRowCount];
        for (int rIdx = 0; rIdx < varRowCount; rIdx++)
        {
            int len = checked((int)br.ReadUInt32());
            varRowLengths[rIdx] = len;
            br.ReadBytes(len * 4);
        }
        int strVarCount = checked((int)br.ReadUInt32());
        var strVars = new List<string>(strVarCount);
        for (int i = 0; i < strVarCount; i++) strVars.Add(ReadMemStr(br, 4));
        uint cselfNumGroups = br.ReadUInt32();
        for (uint g = 0; g < cselfNumGroups; g++) { byte lc = br.ReadByte(); br.ReadBytes(lc * 4); }
        uint cselfStrGroups = br.ReadUInt32();
        for (uint g = 0; g < cselfStrGroups; g++) { byte sc = br.ReadByte(); for (int k = 0; k < sc; k++) ReadMemStr(br, 4); }

        // Part4
        SkipObject(br);
        uint p4ObjCnt = br.ReadUInt32();
        if (p4ObjCnt < 0x8000_0000u) for (uint i = 0; i < p4ObjCnt; i++) SkipObject(br);
        br.ReadBytes(2);
        uint p4V2 = br.ReadUInt32();
        if (p4V2 < 0x8000_0000u) br.ReadBytes(checked((int)p4V2 * 4));
        uint p4V3 = br.ReadUInt32();
        if (p4V3 < 0x8000_0000u) br.ReadBytes(checked((int)p4V3 * 8));

        // Part5
        ushort picCnt = br.ReadUInt16();
        var pics = new List<(int, byte, byte, string, int[], int[])>();
        if ((picCnt & 0x8000) == 0)
        {
            for (int p = 0; p < picCnt; p++)
            {
                int pid = br.ReadInt32();
                br.ReadBytes(4);
                byte isText = br.ReadByte();
                byte isWin = br.ReadByte();
                string nm = ReadMemStr(br, 2);
                br.ReadBytes((12 + 6 + 18) * 4 + 3 + (4 + 4 + 4 + 5 + 6 + 6) * 4);
                int[] v61 = [br.ReadInt32(), br.ReadInt32(), br.ReadInt32()];
                br.ReadBytes(21 * 4);
                int[] v85 = [br.ReadInt32(), br.ReadInt32(), br.ReadInt32(), br.ReadInt32(), br.ReadInt32()];
                uint subCnt = br.ReadUInt32();
                if (subCnt < 0x8000_0000u)
                {
                    for (uint s = 0; s < subCnt; s++)
                    {
                        uint sl = br.ReadUInt32();
                        if (sl < 0x8000_0000u) br.ReadBytes(checked((int)sl * 4));
                    }
                }
                br.ReadBytes(7 * 4);
                pics.Add((pid, isText, isWin, nm, v61, v85));
            }
        }

        // VarDb
        Assert.Equal((byte)0x6F, br.ReadByte());
        uint typeCount = br.ReadUInt32();
        var tables = new List<(int, uint[], int, List<int[]>, List<string[]>)>();
        for (uint t = 0; t < typeCount; t++)
        {
            Assert.Equal(-2, br.ReadInt32());
            int dataIdMethod = br.ReadInt32();
            int fc = checked((int)br.ReadUInt32());
            uint[] cfg = new uint[fc];
            int numCols = 0;
            int strCols = 0;
            for (int k = 0; k < fc; k++)
            {
                cfg[k] = br.ReadUInt32();
                if (cfg[k] >= 2000u) strCols++;
                else numCols++;
            }
            int rc = checked((int)br.ReadUInt32());
            var numRows = new List<int[]>(rc);
            var strRows = new List<string[]>(rc);
            for (int row = 0; row < rc; row++)
            {
                int[] nums = new int[numCols];
                for (int k = 0; k < numCols; k++) nums[k] = br.ReadInt32();
                string[] strs = new string[strCols];
                for (int k = 0; k < strCols; k++) strs[k] = ReadMemStr(br, 4);
                numRows.Add(nums);
                strRows.Add(strs);
            }
            tables.Add((dataIdMethod, cfg, rc, numRows, strRows));
        }

        Assert.Equal((byte)0, br.ReadByte());
        Assert.Equal((byte)0x19, br.ReadByte());
        Assert.Equal(ms.Length, ms.Position);

        return new ParsedWolfExport(encrypted[6], title, fileVer, varRowCount, varRowLengths, strVarCount, strVars, pics, tables);
    }

    [Theory]
    [InlineData(SaveFormatIds.SteamWolf, LegacySaveExporter.SteamFileVersion, LegacySaveExporter.DefaultSteamTitle, false)]
    [InlineData(SaveFormatIds.DlsiteWolf, LegacySaveExporter.DlsiteFileVersion, LegacySaveExporter.DefaultDlsiteTitle, false)]
    [InlineData(SaveFormatIds.SteamWolf, LegacySaveExporter.SteamFileVersion, LegacySaveExporter.DefaultSteamTitle, true)]
    [InlineData(SaveFormatIds.DlsiteWolf, LegacySaveExporter.DlsiteFileVersion, LegacySaveExporter.DefaultDlsiteTitle, true)]
    public void ExportedWolfSlot_WithGameDatabase_EmitsFullVarDbSchemaAndRetailLayout(
        string formatId,
        ushort expectedVersion,
        string expectedTitle,
        bool simulateHboxSource)
    {
        string tempDir = AuditTestFixtures.CreateTempDir("wolf_export_schema");
        try
        {
            string dbPath = WriteSyntheticDatabaseJson(tempDir);
            GameDatabase? db = GameDatabase.Load(dbPath);
            Assert.NotNull(db);
            Assert.Equal(3, db!.CDataTableCount);

            SaveState state = SampleState(2);
            if (simulateHboxSource)
            {
                state.SourceFormat = SaveFormatIds.HboxRmmv;
                state.DbOverlays = null;
                state.StrVars = new List<string>();
                state.SelfVars = new List<EventSelfVars>();
                state.Pictures = new List<SavedPicture>();
                state.Vars[64] = 0;
                state.Vars[65] = 0;
                state.Vars[69] = 0;
            }
            else
            {
                state.DbOverlays = new SavedDbOverlays
                {
                    Nums = [new SavedDbNumCell { Container = (int)DbContainer.CData, Type = 0, Row = 0, Column = 1, Value = 999 }],
                    Texts = [new SavedDbTextCell { Container = (int)DbContainer.CData, Type = 0, Row = 1, Column = 0, Value = "imouto_override" }],
                };
                state.Pictures =
                [
                    new SavedPicture { Number = 10, Kind = 0, File = "cg/bg_01_home_d.jpg", Args = [0, 1, 1, 1, 255, 0, 0, 100, 0] },
                    new SavedPicture { Number = 11, Kind = 2, Text = "hello", Args = [0, 1, 1, 1, 255, 10, 20, 100, 0] },
                    new SavedPicture { Number = 999, Kind = 4, File = "<SQUARE>", Args = [0, 100, 50, 1, 0, 0, 0, 100, 0] },
                    new SavedPicture { Number = 1993, Kind = 4, File = "<GRADX-444-000>", Args = [0, 215, 4, 1, 255, 530, 58, 40, 0] },
                    new SavedPicture { Number = 1994, Kind = 4, File = "<SQUARE><FRAME>", Args = [0, 470, 8, 1, 255, 512, 60, 100, 0] },
                    new SavedPicture { Number = 1995, Kind = 4, File = "<GRADY-779-000>", Args = [0, 20, 40, 1, 255, 10, 10, 100, 0] },
                    new SavedPicture { Number = 1996, Kind = 4, File = "<CIRCLE>", Args = [0, 20, 20, 1, 255, 10, 10, 100, 0] },
                    new SavedPicture { Number = 36000, Kind = 4, File = "BalloonBase_CafeLatte/base.png", Args = [0, 100, 50, 1, 0, 0, 0, 100, 0] },
                ];
            }

            ISaveFormatAdapter adapter = SaveFormatRegistry.GetById(formatId)!;
            SaveExportResult exported = adapter.Export(state, new SaveExportContext
            {
                Database = db,
                SlotNumber = 2,
                Title = "LWSMF Save 02",
            });
            Assert.True(exported.Ok, exported.Error);

            ParsedWolfExport parsed = InspectExportedWolfSav(exported.Payload);
            Assert.Equal((byte)0x55, parsed.HeaderUtf8Flag);
            Assert.Equal(expectedTitle, parsed.Title);
            Assert.Equal(expectedVersion, parsed.FileVersion);
            Assert.Equal(10, parsed.VarRowCount);
            Assert.Equal([800, 4, 7, 4, 1, 1, 1, 6, 1, 10], parsed.VarRowLengths);
            Assert.True(parsed.StrVarCount >= LegacySaveExporter.RetailStrVarCount);

            // VarDb must contain all 3 CDataBase tables with exact data_id_method and cfg[k] >= 1000.
            Assert.Equal(3, parsed.VarDbTables.Count);
            Assert.Equal(1, parsed.VarDbTables[0].DataIdMethod);
            Assert.Equal([2000u, 1000u, 2001u], parsed.VarDbTables[0].FieldCfg);
            Assert.Equal(2, parsed.VarDbTables[0].RowCount);
            Assert.Equal(2, parsed.VarDbTables[1].DataIdMethod);
            Assert.Equal([1000u, 1001u], parsed.VarDbTables[1].FieldCfg);
            Assert.Equal(2, parsed.VarDbTables[1].RowCount);
            Assert.Equal([101, 202], parsed.VarDbTables[1].NumRows[0]);
            Assert.Equal(20002, parsed.VarDbTables[2].DataIdMethod);
            Assert.Equal([1000u, 2000u], parsed.VarDbTables[2].FieldCfg);
            Assert.Equal(1, parsed.VarDbTables[2].RowCount);
            Assert.Equal(77, parsed.VarDbTables[2].NumRows[0][0]);
            Assert.Equal("untouched_base", parsed.VarDbTables[2].StrRows[0][0]);
            foreach (var table in parsed.VarDbTables)
            {
                Assert.All(table.FieldCfg, cfgVal => Assert.True(cfgVal >= 1000u, $"invalid cfg entry {cfgVal} < 1000"));
            }

            if (simulateHboxSource)
            {
                Assert.Equal(11, parsed.VarDbTables[0].NumRows[0][0]);
                Assert.Equal("save/system.sav", parsed.StrVars[8]);
                Assert.Equal("save/system2.sav", parsed.StrVars[10]);

                LegacySaveImporter.SlotResult reimp = LegacySaveImporter.ImportBytes(exported.Payload, 2, rejectBadChecksum: true, "SaveData02.sav");
                Assert.Equal(1, reimp.Recovered.Variables["69"]);
                Assert.True(reimp.Recovered.MapEventSelfVars.TryGetValue(1, out var map1)
                    && map1 != null
                    && map1.TryGetValue(0, out int[]? ev0)
                    && ev0 != null
                    && ev0.Length > 0
                    && ev0[0] == 1);
            }
            else
            {
                Assert.Equal(999, parsed.VarDbTables[0].NumRows[0][0]);
                Assert.Equal("imouto_override", parsed.VarDbTables[0].StrRows[1][0]);

                var byId = parsed.Pictures.ToDictionary(p => p.Id);
                Assert.Equal([-1, -1, 1], byId[10].Vars61To63);
                Assert.Equal([0, 1, 0, 100, 100], byId[10].Vars85To89);
                Assert.Equal(-1, byId[11].Vars85To89[0]);
                Assert.Equal(-1, byId[11].Vars85To89[1]);
                Assert.Equal([0, -1, 1], byId[999].Vars61To63);
                Assert.Equal([-1, -1, 0, 0, -1], byId[999].Vars85To89);
                Assert.Equal([4, 444000, 1], byId[1993].Vars61To63);
                Assert.Equal([-1, -1, 0, 0, -1], byId[1993].Vars85To89);
                Assert.Equal([0, -1, 0], byId[1994].Vars61To63);
                Assert.Equal([5, 779000, 1], byId[1995].Vars61To63);
                Assert.Equal([1, -1, 1], byId[1996].Vars61To63);
                Assert.Equal([-1, -1, 1], byId[36000].Vars61To63);
                Assert.Equal([0, 1, 0, 100, 100], byId[36000].Vars85To89);
            }
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Theory]
    [InlineData(LegacySaveExporter.SteamFileVersion, LegacySaveExporter.DefaultSteamTitle)]
    [InlineData(LegacySaveExporter.DlsiteFileVersion, LegacySaveExporter.DefaultDlsiteTitle)]
    public void ExportSystemState_WithGameDatabase_EmitsCompleteVarDbWithoutPictures(
        ushort targetVersion,
        string expectedTitle)
    {
        string tempDir = AuditTestFixtures.CreateTempDir("wolf_export_system");
        try
        {
            GameDatabase? db = GameDatabase.Load(WriteSyntheticDatabaseJson(tempDir));
            Assert.NotNull(db);

            SaveState sysState = SampleState(1);
            sysState.Pictures = [new SavedPicture { Number = 10, Kind = 0, File = "cg/bg_01_home_d.jpg", Args = [0, 1, 1, 1, 255, 0, 0, 100, 0] }];

            byte[] encoded = LegacySaveExporter.ExportSystemState(sysState, "LWSMF System", targetVersion, db);
            ParsedWolfExport parsed = InspectExportedWolfSav(encoded);

            Assert.Equal((byte)0x55, parsed.HeaderUtf8Flag);
            Assert.Equal(expectedTitle, parsed.Title);
            Assert.Equal(targetVersion, parsed.FileVersion);
            Assert.Empty(parsed.Pictures);
            Assert.Equal(db!.CDataTableCount, parsed.VarDbTables.Count);
            Assert.True(parsed.StrVarCount >= LegacySaveExporter.RetailStrVarCount);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void RetailSaveTransfer_WolfExport_RequiresCDataBaseAndFallsBackToSiblingDatabaseJson()
    {
        string tempDir = AuditTestFixtures.CreateTempDir("wolf_export_db_guard");
        try
        {
            string dataDir = Path.Combine(tempDir, "game_data");
            string saveDir = Path.Combine(tempDir, "saves");
            string outDir = Path.Combine(tempDir, "out");
            Directory.CreateDirectory(dataDir);
            Directory.CreateDirectory(saveDir);
            Directory.CreateDirectory(outDir);

            string programsPath = Path.Combine(dataDir, "programs.json");
            File.WriteAllText(programsPath, "{\"common_events\":[],\"maps\":[]}");
            string slot1Path = Path.Combine(saveDir, "save_01.json");
            SaveCodec.Write(slot1Path, SampleState(1));

            var vm = new TestVmSession();
            var view = new TestGameView();
            var session = new GameSession(vm, view, programsPath, slot1Path);

            // Without DatabaseStore or sibling database.json, WOLF exports must fail explicitly.
            string outSav = Path.Combine(outDir, "SaveData01.sav");
            Assert.False(session.ExportSlotToFormat(1, SaveFormatIds.SteamWolf, outSav, out string err1));
            Assert.Contains("CDataBase", err1, StringComparison.Ordinal);
            Assert.False(File.Exists(outSav));

            Assert.False(session.ExportAllToFormatDir(SaveFormatIds.DlsiteWolf, Path.Combine(outDir, "dl_fail"), false, out int cntFail, out string err2));
            Assert.Equal(0, cntFail);
            Assert.Contains("CDataBase", err2, StringComparison.Ordinal);

            Assert.False(session.ExportSlotToRetailSav(1, outSav, out string err3));
            Assert.Contains("CDataBase", err3, StringComparison.Ordinal);

            // Placing a valid sibling database.json alongside programs.json enables WOLF export even with vm.DatabaseStore == null.
            WriteSyntheticDatabaseJson(dataDir);
            Assert.True(session.ExportSlotToFormat(1, SaveFormatIds.SteamWolf, outSav, out string errOk), errOk);
            Assert.True(File.Exists(outSav));
            ParsedWolfExport parsed = InspectExportedWolfSav(File.ReadAllBytes(outSav));
            Assert.Equal(3, parsed.VarDbTables.Count);
            Assert.Equal(LegacySaveExporter.DefaultSteamTitle, parsed.Title);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void RetailSaveTransfer_BatchExportFailure_LeavesNoPartialSavSetInDestination()
    {
        string tempDir = AuditTestFixtures.CreateTempDir("retail_batch_atomic");
        try
        {
            string dataDir = Path.Combine(tempDir, "game_data");
            string saveDir = Path.Combine(tempDir, "saves");
            Directory.CreateDirectory(dataDir);
            Directory.CreateDirectory(saveDir);

            string programsPath = Path.Combine(dataDir, "programs.json");
            File.WriteAllText(programsPath, "{\"common_events\":[],\"maps\":[]}");
            WriteSyntheticDatabaseJson(dataDir);

            string slot1Path = Path.Combine(saveDir, "save_01.json");
            SaveCodec.Write(slot1Path, SampleState(1));

            var vm = new TestVmSession();
            var view = new TestGameView();
            var session = new GameSession(vm, view, programsPath, slot1Path);

            // Healthy batch: the exported .sav set lands in the destination directory.
            string okDir = Path.Combine(tempDir, "out_ok");
            Assert.True(session.ExportAllToRetailSavDir(okDir, false, out int okCount, out string okErr), okErr);
            Assert.True(okCount >= 1);
            Assert.True(File.Exists(Path.Combine(okDir, "SaveData01.sav")));

            // Slot 2 exists but is unreadable, so the batch must abort after slot 1 was already staged.
            File.WriteAllText(Path.Combine(saveDir, "save_02.json"), "{not-valid-json");
            string outDir = Path.Combine(tempDir, "out_fail");
            Directory.CreateDirectory(outDir);
            Assert.False(session.ExportAllToRetailSavDir(outDir, false, out int failCount, out string failErr));
            Assert.Equal(0, failCount);
            Assert.NotEmpty(failErr);
            Assert.Empty(Directory.GetFiles(outDir, "SaveData*.sav"));
            Assert.Empty(Directory.GetDirectories(tempDir, "*.lwsmf_export_tmp_*"));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void RetailSaveTransfer_PromotionFailure_RestoresExistingDestinationFiles()
    {
        string tempDir = AuditTestFixtures.CreateTempDir("retail_batch_rollback");
        try
        {
            string stagingDir = Path.Combine(tempDir, "staging");
            string destDir = Path.Combine(tempDir, "destination");
            Directory.CreateDirectory(stagingDir);
            Directory.CreateDirectory(destDir);

            File.WriteAllText(Path.Combine(stagingDir, "SaveData01.sav"), "new-save-1");
            File.WriteAllText(Path.Combine(stagingDir, "SaveData02.sav"), "new-save-2");
            File.WriteAllText(Path.Combine(destDir, "SaveData01.sav"), "existing-save-1");
            Directory.CreateDirectory(Path.Combine(destDir, "SaveData02.sav"));

            Assert.False(
                RetailSaveTransfer.PromoteExportStagingDir(stagingDir, destDir, out string error));
            Assert.NotEmpty(error);
            Assert.Equal(
                "existing-save-1",
                File.ReadAllText(Path.Combine(destDir, "SaveData01.sav")));
            Assert.True(Directory.Exists(Path.Combine(destDir, "SaveData02.sav")));
            Assert.Empty(
                Directory.GetDirectories(
                    tempDir,
                    "*.lwsmf_export_backup_*",
                    SearchOption.AllDirectories));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void SaveMigrator_HboxAndZeroPictureSampleMapASaves_NormalizeForBedroomRedraw()
    {
        var hboxZero = new SaveState
        {
            MapId = 1005,
            MapFile = "SampleMapA.mps",
            SourceFormat = SaveFormatIds.HboxRmmv,
            Vars = new List<int>(new int[800]),
            Pictures = new List<SavedPicture>(),
            Instances = new List<SavedInstance>(),
        };
        var hboxAudit = new SaveAuditReport();
        SaveMigrator.ApplyRetailPostLoadTriggerIfNeeded(hboxZero, hboxAudit);

        Assert.True(hboxAudit.RetailPostLoadTriggerApplied);
        Assert.Equal(2, hboxZero.Vars[302]);
        Assert.Equal(1, hboxZero.Vars[69]);
        Assert.Equal(0, hboxZero.Vars[64]);
        Assert.Equal(0, hboxZero.Vars[65]);
        Assert.Contains(hboxZero.SelfVars, s => s.Id == 0 && s.NumMap != null && s.NumMap.TryGetValue(100, out int v) && v == 1);

        // Late-night HBOX save with zero pictures preserves v64 = 1 and seeds late-night scene pictures.
        var hboxLateNight = new SaveState
        {
            MapId = 1005,
            MapFile = "SampleMapA.mps",
            SourceFormat = SaveFormatIds.HboxRmmv,
            Vars = new List<int>(new int[800]),
            Pictures = new List<SavedPicture>(),
            Instances = new List<SavedInstance>(),
        };
        hboxLateNight.Vars[64] = 1;
        hboxLateNight.Vars[20] = 80;
        var lateAudit = new SaveAuditReport();
        SaveMigrator.ApplyRetailPostLoadTriggerIfNeeded(hboxLateNight, lateAudit);
        Assert.True(lateAudit.RetailPostLoadTriggerApplied);
        Assert.Equal(2, hboxLateNight.Vars[302]);
        Assert.Equal(1, hboxLateNight.Vars[69]);
        Assert.Equal(1, hboxLateNight.Vars[64]);
        Assert.Equal(0, hboxLateNight.Vars[65]);
        Assert.Equal(80, hboxLateNight.Vars[20]);
        Assert.Contains(hboxLateNight.Pictures, p => p.Number == -7 && p.File == "cg/bg_01_home_f.jpg");
        Assert.Contains(hboxLateNight.Pictures, p => p.Number == -1 && p.File == "cg/blackscreen.jpg" && p.Args.Count > 6 && p.Args[4] == 128 && p.Args[6] == 36);
        Assert.Contains(hboxLateNight.Pictures, p => p.Number == 6000 && p.File == "hscene/header_bar.jpg");
        Assert.Contains(hboxLateNight.Pictures, p => p.Number == 107 && p.File == "Picture/sub_button01.png");
        Assert.Contains(hboxLateNight.Pictures, p => p.Number == 108 && p.File == "Picture/sub_button02.png");
        Assert.Contains(hboxLateNight.Pictures, p => p.Number == 109 && p.File == "Picture/sub_button03.png");

        // Non-HBOX coroutine-less SampleMapA save with zero scene pictures also triggers redraw.
        var emptyScene = new SaveState
        {
            MapId = 1005,
            MapFile = "SampleMapA.mps",
            SourceFormat = SaveFormatIds.NativeJson,
            Vars = new List<int>(new int[800]),
            Pictures = [new SavedPicture { Number = 12050, Kind = 0, File = "SystemFile/WindowBase.png" }],
            Instances = new List<SavedInstance>(),
        };
        var emptyAudit = new SaveAuditReport();
        SaveMigrator.ApplyRetailPostLoadTriggerIfNeeded(emptyScene, emptyAudit);
        Assert.True(emptyAudit.RetailPostLoadTriggerApplied);
        Assert.Equal(2, emptyScene.Vars[302]);
        Assert.Equal(1, emptyScene.Vars[69]);
        Assert.Contains(emptyScene.SelfVars, s => s.Id == 0 && s.NumMap != null && s.NumMap.TryGetValue(100, out int v) && v == 1);
    }

    [Fact]
    public void SaveMigrator_HboxMischiefScene_PreservesLateNightFlagsWithoutBedroomOverlay()
    {
        var hboxMischief = new SaveState
        {
            MapId = 1005,
            MapFile = "SampleMapA.mps",
            SourceFormat = SaveFormatIds.HboxRmmv,
            Vars = new List<int>(new int[800]),
            Pictures = new List<SavedPicture>(),
            Instances = new List<SavedInstance>(),
        };
        hboxMischief.Vars[62] = 1;
        hboxMischief.Vars[64] = 1;
        hboxMischief.Vars[65] = 0;
        hboxMischief.Vars[69] = 0;
        hboxMischief.Vars[302] = 0;

        var audit = new SaveAuditReport();
        SaveMigrator.ApplyRetailPostLoadTriggerIfNeeded(hboxMischief, audit);

        Assert.True(audit.RetailPostLoadTriggerApplied);
        Assert.Equal(2, hboxMischief.Vars[302]);
        Assert.Equal(1, hboxMischief.Vars[62]);
        Assert.Equal(1, hboxMischief.Vars[64]);
        Assert.Equal(0, hboxMischief.Vars[65]);
        Assert.Equal(0, hboxMischief.Vars[69]);
        Assert.Contains(hboxMischief.SelfVars, s => s.Id == 0 && s.NumMap != null && s.NumMap.TryGetValue(100, out int v) && v == 1);
    }

    [Fact]
    public void HboxMinimalExport_EmitsCompleteMvRuntimePluginStateAndUniqueJsonExIds()
    {
        var wolfState = new SaveState
        {
            MapId = 1005,
            MapFile = "SampleMapA.mps",
            SourceFormat = SaveFormatIds.SteamWolf,
            PlayFrames = 42540,
            Vars = new List<int>(new int[800]),
            Audio = [new SavedAudio { Channel = 0, File = "BGM/yuuyake.mp3", Volume = 70, Tempo = 100 }],
        };
        wolfState.Vars[1] = 1;
        wolfState.Vars[4] = 23;
        wolfState.Vars[5] = 34;
        wolfState.Vars[7] = 2974;
        wolfState.Vars[60] = 2;
        wolfState.Vars[62] = 1;
        wolfState.Vars[64] = 1;
        wolfState.Vars[65] = 0;
        wolfState.Vars[69] = 0;
        wolfState.Vars[124] = 1;
        wolfState.Vars[160] = 3;
        wolfState.Vars[165] = 1;
        wolfState.Vars[302] = 1;
        wolfState.Vars[519] = 21;

        SaveExportResult exported = SaveFormatRegistry.HboxRmmv.Export(wolfState, new SaveExportContext { SlotNumber = 1 });
        Assert.True(exported.Ok, exported.Error);

        string? json = LzStringCodec.DecompressFromBase64(Encoding.ASCII.GetString(exported.Payload));
        Assert.False(string.IsNullOrEmpty(json));

        using JsonDocument doc = JsonDocument.Parse(json!);
        JsonElement root = doc.RootElement;

        // Every JsonEx @c object identifier must be strictly unique to prevent circular-ref collisions.
        var seenIds = new HashSet<int>();
        void CollectJsonExIds(JsonElement elem)
        {
            if (elem.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty prop in elem.EnumerateObject())
                {
                    if (prop.Name == "@c")
                    {
                        int id = prop.Value.GetInt32();
                        Assert.True(seenIds.Add(id), $"duplicate JsonEx @c id {id}");
                    }
                    else
                    {
                        CollectJsonExIds(prop.Value);
                    }
                }
            }
            else if (elem.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in elem.EnumerateArray()) CollectJsonExIds(item);
            }
        }
        CollectJsonExIds(root);
        Assert.True(seenIds.Count >= 20);

        JsonElement system = root.GetProperty("system");
        Assert.Equal(0, system.GetProperty("_versionId").GetInt32());
        Assert.False(system.GetProperty("_menuEnabled").GetBoolean());
        Assert.False(system.GetProperty("disableFastForward").GetBoolean());

        JsonElement screen = root.GetProperty("screen");
        Assert.Equal(JsonValueKind.Array, screen.GetProperty("_pictureCidArray").ValueKind);
        Assert.Equal(JsonValueKind.Array, screen.GetProperty("_pictureSidArray").ValueKind);
        Assert.Equal(JsonValueKind.Array, screen.GetProperty("_picturePidArray").ValueKind);
        Assert.Equal(JsonValueKind.Array, screen.GetProperty("_pictureTransparentArray").ValueKind);
        Assert.Equal(1, screen.GetProperty("_paCellNumber").GetInt32());
        Assert.Equal(1, screen.GetProperty("_paFrameNumber").GetInt32());

        Assert.True(root.GetProperty("selfSwitches").GetProperty("_data").GetProperty("1,1,A").GetBoolean());
        JsonElement switchesData = root.GetProperty("switches").GetProperty("_data");
        Assert.Equal(HboxVariableMap.HboxSwitchSlotCount, switchesData.GetArrayLength());
        Assert.True(switchesData[429].GetBoolean());

        JsonElement varsData = root.GetProperty("variables").GetProperty("_data");
        Assert.Equal(JsonValueKind.Null, varsData[0].ValueKind);
        Assert.Equal(2974, varsData[7].GetInt32());
        Assert.Equal(3, varsData[160].GetInt32());
        Assert.Equal(0, varsData[60].GetInt32());
        Assert.Equal(0, varsData[62].GetInt32());
        Assert.Equal(0, varsData[64].GetInt32());
        Assert.Equal(0, varsData[65].GetInt32());
        Assert.Equal(1, varsData[69].GetInt32());
        Assert.Equal(0, varsData[124].GetInt32());
        Assert.Equal(0, varsData[165].GetInt32());
        Assert.Equal(0, varsData[302].GetInt32());
        Assert.Equal(JsonValueKind.Null, varsData[519].ValueKind);
        Assert.Equal(21, varsData[1289].GetInt32());

        JsonElement actor1 = root.GetProperty("actors").GetProperty("_data")[1];
        Assert.Equal("Game_Actor", actor1.GetProperty("@").GetString());
        Assert.Equal(1, actor1.GetProperty("_actorId").GetInt32());

        JsonElement party = root.GetProperty("party");
        Assert.False(party.GetProperty("_inBattle").GetBoolean());
        Assert.Equal(1, party.GetProperty("_actors")[0].GetInt32());
        Assert.Equal(JsonValueKind.Array, party.GetProperty("_psmMessage").ValueKind);

        JsonElement map = root.GetProperty("map");
        Assert.Equal(3, map.GetProperty("_vehicles").GetArrayLength());
        JsonElement interp = map.GetProperty("_interpreter");
        Assert.Equal(JsonValueKind.Object, interp.GetProperty("_branch").ValueKind);
        Assert.Equal(JsonValueKind.Array, interp.GetProperty("_params").ValueKind);
        Assert.Equal(0, interp.GetProperty("_indent").GetInt32());
        Assert.Equal(0, interp.GetProperty("_frameCount").GetInt32());
        Assert.Equal(0, interp.GetProperty("_freezeChecker").GetInt32());

        JsonElement followers = root.GetProperty("player").GetProperty("_followers").GetProperty("_data");
        Assert.Equal(3, followers.GetArrayLength());
    }

    [Theory]
    [InlineData(SaveFormatIds.SteamWolf)]
    [InlineData(SaveFormatIds.DlsiteWolf)]
    public void WolfExport_HboxSlot_SetsVar0AndOmitsExtensionlessAudioWhilePreservingFullExtensions(string formatId)
    {
        string tempDir = AuditTestFixtures.CreateTempDir("wolf_export_hbox_audio_var0");
        try
        {
            GameDatabase? db = GameDatabase.Load(WriteSyntheticDatabaseJson(tempDir));
            Assert.NotNull(db);
            ISaveFormatAdapter adapter = SaveFormatRegistry.GetById(formatId)!;

            var hboxState = new SaveState
            {
                MapId = 1005,
                MapFile = "SampleMapA.mps",
                SourceFormat = SaveFormatIds.HboxRmmv,
                PlayFrames = 6121,
                Vars = new List<int>(new int[800]),
                Audio =
                [
                    new SavedAudio { Channel = 0, File = "BGM/yuuyake", Volume = 70, Tempo = 100 },
                    new SavedAudio { Channel = 1, File = "BGM/se_akimusi2", Volume = 75, Tempo = 100 },
                ],
            };
            hboxState.Vars[0] = 0;
            hboxState.Vars[69] = 1;
            hboxState.Vars[7] = 2427;

            SaveExportResult hboxExported = adapter.Export(hboxState, new SaveExportContext { SlotNumber = 2, Database = db });
            Assert.True(hboxExported.Ok, hboxExported.Error);
            LegacySaveImporter.SlotResult reimpHbox = LegacySaveImporter.ImportBytes(hboxExported.Payload, 2, rejectBadChecksum: true, "SaveData02.sav");
            Assert.Equal(1, reimpHbox.Recovered.Variables["0"]);
            Assert.Equal(2427, reimpHbox.Recovered.Variables["7"]);
            SaveImportResult reimpHboxState = adapter.Import(hboxExported.Payload, new SaveImportContext { SlotIndex = 2, FileName = "SaveData02.sav" });
            Assert.True(reimpHboxState.Ok, reimpHboxState.Error);
            Assert.Empty(reimpHboxState.State!.Audio);

            var nativeState = SampleState(2);
            nativeState.Audio = [new SavedAudio { Channel = 0, File = "BGM/yuuyake.mp3", Volume = 70, Tempo = 100 }];
            SaveExportResult nativeExported = adapter.Export(nativeState, new SaveExportContext { SlotNumber = 2, Database = db });
            Assert.True(nativeExported.Ok, nativeExported.Error);
            SaveImportResult reimpNativeState = adapter.Import(nativeExported.Payload, new SaveImportContext { SlotIndex = 2, FileName = "SaveData02.sav" });
            Assert.True(reimpNativeState.Ok, reimpNativeState.Error);
            Assert.Contains(reimpNativeState.State!.Audio, a => a.Channel == 0 && a.File == "BGM/yuuyake.mp3");
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void SaveMigrator_HboxLateNight_PreservesFlagsClearsTransientTriggersAndFlagsHudRefresh()
    {
        var state = new SaveState
        {
            MapId = 1005,
            MapFile = "SampleMapA.mps",
            SourceFormat = SaveFormatIds.HboxRmmv,
            Vars = new List<int>(new int[800]),
            Pictures = new List<SavedPicture>(),
            Instances = new List<SavedInstance>(),
        };
        state.Vars[4] = 22;
        state.Vars[5] = 30;
        state.Vars[20] = 80;
        state.Vars[62] = 0;
        state.Vars[64] = 1;
        state.Vars[65] = 0;
        state.Vars[69] = 1;
        state.Vars[334] = 1;
        // Simulate residual menu, sleep-prompt, and UI-lock flags from HBOX export.
        state.Vars[9] = 1;
        state.Vars[25] = 1;
        state.Vars[26] = 1;
        state.Vars[57] = 1;
        state.Vars[63] = 1;
        state.Vars[67] = 1;
        state.Vars[68] = 1;
        state.Vars[107] = 1;
        state.Vars[304] = 1;
        state.Vars[464] = 1;
        state.Vars[467] = 1;

        var audit = new SaveAuditReport();
        SaveMigrator.ApplyRetailPostLoadTriggerIfNeeded(state, audit);

        Assert.True(audit.RetailPostLoadTriggerApplied);
        Assert.Equal(1, state.Vars[64]);
        Assert.Equal(0, state.Vars[65]);
        Assert.Equal(1, state.Vars[69]);
        Assert.Equal(80, state.Vars[20]);
        Assert.Equal(2, state.Vars[302]);
        Assert.Equal(0, state.Vars[9]);
        Assert.Equal(0, state.Vars[25]);
        Assert.Equal(0, state.Vars[26]);
        Assert.Equal(0, state.Vars[57]);
        Assert.Equal(0, state.Vars[63]);
        Assert.Equal(0, state.Vars[67]);
        Assert.Equal(0, state.Vars[68]);
        Assert.Equal(0, state.Vars[107]);
        Assert.Equal(0, state.Vars[304]);
        Assert.Equal(0, state.Vars[464]);
        Assert.Equal(0, state.Vars[467]);
        Assert.Contains(state.SelfVars, s => s.Id == 0 && s.NumMap != null && s.NumMap.TryGetValue(100, out int v) && v == 1);
        Assert.Contains(state.Pictures, p => p.Number == -7 && p.File == "cg/bg_01_home_f.jpg");
        Assert.Contains(state.Pictures, p => p.Number == -1 && p.File == "cg/blackscreen.jpg");
        Assert.Contains(state.Pictures, p => p.Number == 6000 && p.File == "hscene/header_bar.jpg");
        Assert.Contains(state.Pictures, p => p.Number == 110 && p.File == "Picture/sub_button04.png");
        Assert.True(SaveMigrator.NeedsLateNightHudRefresh(state));

        state.Pictures.Add(new SavedPicture { Number = 6200, Kind = 2, Text = "\\f[24]22:30" });
        Assert.False(SaveMigrator.NeedsLateNightHudRefresh(state));
    }

    [Fact]
    public void HboxImport_InitializesDefaultRetailSysVarsForChoiceCentering()
    {
        string minimalHboxJson = """
            {
              "system": { "_framesOnSave": 3600 },
              "variables": { "_data": [null, 1, 0, 0, 19, 30] },
              "switches": { "_data": [null] },
              "map": { "_mapId": 1 }
            }
            """;
        byte[] payload = Encoding.ASCII.GetBytes(LzStringCodec.CompressToBase64(minimalHboxJson));
        SaveImportResult imported = SaveFormatRegistry.HboxRmmv.Import(
            payload,
            new SaveImportContext { SlotIndex = 1, FileName = "file1.rpgsave" });

        Assert.True(imported.Ok, imported.Error);
        Assert.NotNull(imported.State);
        Assert.True(imported.State!.SysVars.Count >= LegacySaveExporter.DefaultRetailSysVars.Length);
        Assert.Equal(1, imported.State.SysVars[0]);
        Assert.Equal(8, imported.State.SysVars[1]);
        Assert.Equal(2000, imported.State.SysVars[2]);
        Assert.Equal(512, imported.State.SysVars[3]);
        Assert.Equal(240, imported.State.SysVars[4]);
        Assert.Equal(1, imported.State.SysVars[6]);
        Assert.Equal(2, imported.State.SysVars[7]);
    }

    [Theory]
    [InlineData(SaveFormatIds.SteamWolf)]
    [InlineData(SaveFormatIds.DlsiteWolf)]
    public void WolfExport_NativeJsonSave_BackfillsBitmapSysVarsPostLoadAndWindowKindWithoutMutatingSource(string formatId)
    {
        string tempDir = AuditTestFixtures.CreateTempDir("wolf_export_native_json_compat");
        try
        {
            GameDatabase? db = GameDatabase.Load(WriteSyntheticDatabaseJson(tempDir));
            Assert.NotNull(db);
            ISaveFormatAdapter adapter = SaveFormatRegistry.GetById(formatId)!;

            var nativeState = new SaveState
            {
                MapId = 1005,
                MapFile = "SampleMapA.mps",
                SourceFormat = SaveFormatIds.NativeJson,
                PlayFrames = 12345,
                LeaderX = 62,
                LeaderY = 35,
                Facing = 2,
                Vars = new List<int>(new int[800]),
                SysVars = [1, 0, 0, 512, 240, 0, 0, 0, 0, 0, 0, 0, 0],
                Part1BitmapWords = null,
                SelfVars = new List<EventSelfVars>(),
                Instances =
                [
                    new SavedInstance { Id = 1, EventId = 15, Kind = "map", Page = 0, Pc = 18 }
                ],
                Pictures =
                [
                    new SavedPicture
                    {
                        Number = 12050,
                        Kind = 0,
                        File = "SystemFile/WindowBase.png",
                        Args = [0, 1, 1, 1, 255, 512, 288, 100, 0],
                    },
                    new SavedPicture
                    {
                        Number = -7,
                        Kind = 0,
                        File = "cg/bg_01_home_d.jpg",
                        Args = [0, 0, 0, 0, 255, 0, 0, 100, 0],
                    },
                    new SavedPicture
                    {
                        Number = 6231,
                        Kind = 3,
                        File = "<SQUARE><FRAME>",
                        Args = [0, 0, 0, 0, 255, 450, 10, 100, 0],
                    },
                    new SavedPicture
                    {
                        Number = 6200,
                        Kind = 2,
                        Text = "\\f[24]19:30",
                        Args = [0, 0, 0, 0, 255, 140, 7, 100, 0],
                    },
                ],
            };
            nativeState.Vars[0] = 1;
            nativeState.Vars[4] = 19;
            nativeState.Vars[5] = 30;
            nativeState.Vars[68] = 1;
            nativeState.Vars[9] = 1;
            nativeState.Vars[69] = 1;
            nativeState.Vars[302] = 1;

            SaveExportResult exported = adapter.Export(nativeState, new SaveExportContext { SlotNumber = 14, Database = db });
            Assert.True(exported.Ok, exported.Error);

            // Caller SaveState must remain untouched by export normalization.
            Assert.Single(nativeState.Instances);
            Assert.Equal(1, nativeState.Vars[302]);
            Assert.Equal(1, nativeState.Vars[68]);
            Assert.Equal(1, nativeState.Vars[9]);
            Assert.Null(nativeState.Part1BitmapWords);
            Assert.Empty(nativeState.SelfVars);
            Assert.Equal(0, nativeState.SysVars[1]);
            Assert.Contains(nativeState.Pictures, p => p.Number == 12050);

            LegacySaveImporter.SlotResult reimp = LegacySaveImporter.ImportBytes(
                exported.Payload, 14, rejectBadChecksum: true, "SaveData14.sav");
            Assert.True(reimp.ChecksumOk);
            Assert.Equal(2, reimp.Recovered.Variables["302"]);
            Assert.Equal(0, reimp.Recovered.Variables["68"]);
            Assert.Equal(0, reimp.Recovered.Variables["9"]);
            Assert.True(reimp.Recovered.Part1BitmapWords.Length >= LegacySaveExporter.DefaultSampleMapAPart1BitmapWords.Length);
            int nonZeroBitmapWords = 0;
            for (int i = 0; i < LegacySaveExporter.DefaultSampleMapAPart1BitmapWords.Length; i++)
            {
                Assert.Equal(LegacySaveExporter.DefaultSampleMapAPart1BitmapWords[i], reimp.Recovered.Part1BitmapWords[i]);
                if (reimp.Recovered.Part1BitmapWords[i] != 0) nonZeroBitmapWords++;
            }
            Assert.Equal(89, nonZeroBitmapWords);

            SaveImportResult reimpState = adapter.Import(
                exported.Payload, new SaveImportContext { SlotIndex = 14, FileName = "SaveData14.sav" });
            Assert.True(reimpState.Ok, reimpState.Error);
            SaveState decoded = reimpState.State!;
            Assert.Equal(8, decoded.SysVars[1]);
            Assert.Equal(2000, decoded.SysVars[2]);
            Assert.Equal(512, decoded.SysVars[3]);
            Assert.Equal(240, decoded.SysVars[4]);
            Assert.Equal(1, decoded.SysVars[6]);
            Assert.Equal(2, decoded.SysVars[7]);
            Assert.Contains(decoded.SelfVars, s => s.Id == 0 && s.NumMap != null && s.NumMap.TryGetValue(100, out int v) && v == 1);
            Assert.DoesNotContain(decoded.Pictures, p => p.Number == 12050);

            SavedPicture bg = Assert.Single(decoded.Pictures, p => p.Number == -7);
            Assert.Equal(0, bg.Kind);
            Assert.True(bg.Args[1] >= 1 && bg.Args[2] >= 1 && bg.Args[3] >= 1);

            SavedPicture win = Assert.Single(decoded.Pictures, p => p.Number == 6231);
            Assert.Equal(4, win.Kind);
            Assert.Equal("<SQUARE><FRAME>", win.File);
            Assert.True(win.Args[1] >= 1 && win.Args[2] >= 1 && win.Args[3] >= 1);

            SavedPicture txt = Assert.Single(decoded.Pictures, p => p.Number == 6200);
            Assert.Equal(2, txt.Kind);
            Assert.True(txt.Args[1] >= 1 && txt.Args[2] >= 1 && txt.Args[3] >= 1);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Theory]
    [InlineData(SaveFormatIds.SteamWolf)]
    [InlineData(SaveFormatIds.DlsiteWolf)]
    public void WolfExport_RetailSaveWithExistingBitmap_PreservesCustomBitmapWords(string formatId)
    {
        string tempDir = AuditTestFixtures.CreateTempDir("wolf_export_preserve_bitmap");
        try
        {
            GameDatabase? db = GameDatabase.Load(WriteSyntheticDatabaseJson(tempDir));
            Assert.NotNull(db);
            ISaveFormatAdapter adapter = SaveFormatRegistry.GetById(formatId)!;

            var customBitmap = new uint[200];
            customBitmap[0] = 0x12345678u;
            customBitmap[7] = 0x9ABCDEF0u;
            var retailState = SampleState(2);
            retailState.SourceFormat = formatId;
            retailState.Part1BitmapWords = customBitmap;
            retailState.Pictures =
            [
                new SavedPicture
                {
                    Number = -7,
                    Kind = 0,
                    File = "cg/bg_01_home_f.jpg",
                    Args = [0, 1, 1, 1, 255, 0, 0, 100, 0],
                },
            ];

            SaveExportResult exported = adapter.Export(retailState, new SaveExportContext { SlotNumber = 2, Database = db });
            Assert.True(exported.Ok, exported.Error);
            LegacySaveImporter.SlotResult reimp = LegacySaveImporter.ImportBytes(
                exported.Payload, 2, rejectBadChecksum: true, "SaveData02.sav");
            Assert.True(reimp.ChecksumOk);
            Assert.Equal(0x12345678u, reimp.Recovered.Part1BitmapWords[0]);
            Assert.Equal(0x9ABCDEF0u, reimp.Recovered.Part1BitmapWords[7]);
            Assert.Contains(reimp.Recovered.PictureStates, p => p.Number == -7 && p.File == "cg/bg_01_home_f.jpg");
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Theory]
    [InlineData(SaveFormatIds.SteamWolf)]
    [InlineData(SaveFormatIds.DlsiteWolf)]
    public void WolfExport_BlendSentinelAndAlignmentTags_NormalizeForRetailSafety(string formatId)
    {
        string tempDir = AuditTestFixtures.CreateTempDir("wolf_export_blend_and_tags");
        try
        {
            GameDatabase? db = GameDatabase.Load(WriteSyntheticDatabaseJson(tempDir));
            Assert.NotNull(db);
            ISaveFormatAdapter adapter = SaveFormatRegistry.GetById(formatId)!;

            var state = SampleState(14);
            state.Pictures =
            [
                new SavedPicture
                {
                    Number = 1605,
                    Kind = 2,
                    Text = "\\c[15]\\f[14]6\n",
                    Anchor = 1,
                    Args = [0, 1, 1, 1, 255, 278, 114, 100, 0],
                    Flags = new Dictionary<string, int> { ["blend"] = 15 },
                },
                new SavedPicture
                {
                    Number = 80000,
                    Kind = 0,
                    File = "Picture/circle_w.png",
                    Anchor = 1,
                    Args = [0, 1, 1, 1, 255, 512, 288, 15, 0],
                    Flags = new Dictionary<string, int> { ["blend"] = 1 },
                },
                new SavedPicture
                {
                    Number = 119,
                    Kind = 2,
                    Text = "\\f[8]\\space[0]\\c[9]\n■",
                    Anchor = 0,
                    Args = [0, 1, 1, 1, 255, 30, 53, 100, 0],
                },
                new SavedPicture
                {
                    Number = 1621,
                    Kind = 2,
                    Text = "\\E\n<R>\\f[18]",
                    Anchor = 3,
                    Args = [0, 1, 1, 1, 255, 1000, 60, 100, 0],
                },
            ];

            SaveExportResult exported = adapter.Export(state, new SaveExportContext { SlotNumber = 14, Database = db });
            Assert.True(exported.Ok, exported.Error);

            SaveImportResult reimp = adapter.Import(
                exported.Payload, new SaveImportContext { SlotIndex = 14, FileName = "SaveData14.sav" });
            Assert.True(reimp.Ok, reimp.Error);

            SavedPicture stat = Assert.Single(reimp.State!.Pictures, p => p.Number == 1605);
            Assert.True(stat.Flags == null || !stat.Flags.TryGetValue("blend", out int sb) || sb == 0);

            SavedPicture glow = Assert.Single(reimp.State.Pictures, p => p.Number == 80000);
            Assert.NotNull(glow.Flags);
            Assert.Equal(1, glow.Flags!["blend"]);

            byte[] encodedAlign = LegacySaveExporter.EncodePictureText("<L><C><R>");
            Assert.Equal(new byte[] { 1, 2, 0x13, 1, 2, 0x14, 1, 2, 0x15, 0 }, encodedAlign);
            byte[] encodedSpace = LegacySaveExporter.EncodePictureText("\\space[0]");
            Assert.Equal(new byte[] { 1, 4, 0x12, 0x1D, 0x36, 0 }, encodedSpace);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    private sealed class CapturingSessionView : IGameSessionView
    {
        public int ShownMapId { get; private set; } = -1;
        public int SnapshotPicturesCalls { get; private set; }
        public int SnapshotPicturesForRollbackCalls { get; private set; }
        public List<SavedPicture> LivePictures { get; } = new();
        public List<SavedAudio> LiveAudio { get; } = new();
        public string LastStatus { get; private set; } = "";
        public Action<int>? OnShowMap { get; set; }

        public void SetStatus(string line) => LastStatus = line;
        public void SetMapHud(int x, int y, string text) { }
        public void ShowMap(MapDefinition map, MapRuntime runtime, int leaderX, int leaderY)
        {
            ShownMapId = map.Id;
            OnShowMap?.Invoke(map.Id);
        }
        public void ShowMessage(string text, int face) { }
        public void HideMessage() { }
        public void ShowChoices(string[] options, int selected) { }
        public void HideChoices() { }
        public void ClearPictures() => LivePictures.Clear();
        public void RestorePictures(IReadOnlyList<SavedPicture> pictures)
        {
            LivePictures.Clear();
            LivePictures.AddRange(pictures);
        }
        public IReadOnlyList<SavedPicture> SnapshotPictures()
        {
            SnapshotPicturesCalls++;
            return new List<SavedPicture>(LivePictures);
        }
        public IReadOnlyList<SavedPicture> SnapshotPicturesForRollback()
        {
            SnapshotPicturesForRollbackCalls++;
            return new List<SavedPicture>(LivePictures);
        }
        public IReadOnlyList<SavedAudio> SnapshotAudio() => new List<SavedAudio>(LiveAudio);
        public void RestoreAudio(IReadOnlyList<SavedAudio> audio)
        {
            LiveAudio.Clear();
            LiveAudio.AddRange(audio);
        }
        public bool HasMessage => false;
        public string MessageText => "";
    }

    [Fact]
    public void GameSession_FailedOrFaultingLoad_RollsBackLiveStateAndPrefetchesOnlyVisiblePictures()
    {
        string tempDir = AuditTestFixtures.CreateTempDir("session_rollback_prefetch");
        try
        {
            ProgramLoader.ClearCache();
            string programsPath = Path.Combine(tempDir, "programs.json");
            File.WriteAllText(programsPath, """
            {
              "common_events": [
                {
                  "id": 1,
                  "title": "IdleCE",
                  "slots": [ { "op": 172, "params": [], "strings": [] } ]
                },
                {
                  "id": 2,
                  "title": "FaultCE",
                  "slots": [ { "op": 999, "params": [], "strings": [] } ]
                }
              ],
              "maps": [
                {
                  "id": 1,
                  "file": "Map001.mps",
                  "name": "SafeMap",
                  "width": 10,
                  "height": 10,
                  "tileset_id": 0,
                  "events": []
                },
                {
                  "id": 2,
                  "file": "Map002.mps",
                  "name": "FaultMap",
                  "width": 10,
                  "height": 10,
                  "tileset_id": 0,
                  "events": [
                    {
                      "id": 1,
                      "page": 0,
                      "page_count": 1,
                      "trigger": 1,
                      "stats": { "real_instructions": 1 },
                      "slots": [ { "op": 999, "params": [], "strings": [] } ]
                    }
                  ]
                }
              ]
            }
            """);

            string saveDir = Path.Combine(tempDir, "saves");
            Directory.CreateDirectory(saveDir);
            string slot1Path = Path.Combine(saveDir, "save_01.json");

            var vm = new TestVmSession();
            foreach (Program ce in ProgramLoader.LoadCommonEvents(programsPath).Values)
                vm.Vm.RegisterProgram(ce);
            var view = new CapturingSessionView();
            var session = new GameSession(vm, view, programsPath, slot1Path);

            // Establish a clean live gameplay state on map 1 via slot 1.
            SaveState liveSeed = SampleState(1);
            liveSeed.MapId = 1;
            liveSeed.MapFile = "Map001.mps";
            liveSeed.LeaderX = 4;
            liveSeed.LeaderY = 7;
            liveSeed.Vars[160] = 9;
            liveSeed.Pictures =
            [
                new SavedPicture { Number = 10, Kind = 0, File = "cg/hidden_bg.jpg", Args = [0, 1, 1, 1, 0, 0, 0, 100, 0] },
                new SavedPicture { Number = 11, Kind = 0, File = "cg/visible_bg.jpg", Args = [0, 1, 1, 1, 255, 0, 0, 100, 0] },
                new SavedPicture { Number = 12, Kind = 0, File = "cg/visible_bg.jpg", Args = [0, 1, 1, 1, 255, 0, 0, 100, 0] },
                new SavedPicture { Number = 13, Kind = 4, File = "<SQUARE>", Args = [0, 10, 10, 1, 255, 0, 0, 100, 0] },
                new SavedPicture { Number = 12010, Kind = 0, File = "Picture/ui_transient.png", Args = [0, 1, 1, 1, 255, 0, 0, 100, 0] },
            ];
            liveSeed.Audio =
            [
                new SavedAudio { Channel = 0, File = "BGM/home.ogg", Volume = 100 },
            ];
            SaveCodec.Write(slot1Path, liveSeed);
            Assert.True(session.LoadGameFromSlot(1));
            Assert.Equal(1, session.MapData?.Id);
            Assert.Equal(9, vm.Vm.Vars.Get(160));
            Assert.False(vm.Faulted);

            var (prefetchMapId, prefetchPics, prefetchAudio) = session.GetCachedSlotPrefetchAssets(1);
            Assert.Equal(1, prefetchMapId);
            Assert.Equal(["cg/visible_bg.jpg"], prefetchPics);
            Assert.DoesNotContain("cg/hidden_bg.jpg", prefetchPics);
            Assert.Equal(["BGM/home.ogg"], prefetchAudio);

            // Corrupt JSON load fails without mutating live map/vars/pictures.
            string corruptPath = Path.Combine(saveDir, "save_02.json");
            File.WriteAllText(corruptPath, "{ corrupt");
            Assert.False(session.LoadGameFromSlot(2));
            Assert.Equal(1, session.MapData?.Id);
            Assert.Equal(9, vm.Vm.Vars.Get(160));
            Assert.Equal(4, view.LivePictures.Count);

            // Missing map load fails without mutating live state.
            SaveState missingMap = SampleState(3);
            missingMap.MapId = 9999;
            missingMap.MapFile = "Missing.mps";
            string slot3Path = Path.Combine(saveDir, "save_03.json");
            SaveCodec.Write(slot3Path, missingMap);
            Assert.False(session.LoadGameFromSlot(3));
            Assert.Equal(1, session.MapData?.Id);
            Assert.Equal(9, vm.Vm.Vars.Get(160));

            // Late-faulting load (unhandled opcode during EnterMap) rolls back cleanly to map 1.
            view.OnShowMap = mapId =>
            {
                if (mapId == 2)
                {
                    vm.Vm.CreateInstance(2);
                    vm.Vm.StepFrame();
                }
            };
            SaveState faulting = SampleState(4);
            faulting.MapId = 2;
            faulting.MapFile = "Map002.mps";
            faulting.Vars[160] = 77;
            string slot4Path = Path.Combine(saveDir, "save_04.json");
            SaveCodec.Write(slot4Path, faulting);
            Assert.False(session.LoadGameFromSlot(4));
            Assert.False(vm.Faulted);
            Assert.Equal(1, session.MapData?.Id);
            Assert.Equal(1, view.ShownMapId);
            Assert.Equal(9, vm.Vm.Vars.Get(160));
            Assert.Equal(4, view.LivePictures.Count);
            Assert.True(view.SnapshotPicturesForRollbackCalls > 0);
            Assert.Equal(0, view.SnapshotPicturesCalls);

            // Prefetch boundary checks: invalid slot, uncached/missing slot, hidden-only and transient-only slots.
            var (negMap, negPics, negAud) = session.GetCachedSlotPrefetchAssets(0);
            Assert.Equal(-1, negMap);
            Assert.Empty(negPics);
            Assert.Empty(negAud);

            var (missMap, missPics, missAud) = session.GetCachedSlotPrefetchAssets(19);
            Assert.Equal(-1, missMap);
            Assert.Empty(missPics);
            Assert.Empty(missAud);

            SaveState hiddenAndTransient = SampleState(5);
            hiddenAndTransient.MapId = 1;
            hiddenAndTransient.MapFile = "Map001.mps";
            hiddenAndTransient.Audio.Clear();
            hiddenAndTransient.Pictures =
            [
                new SavedPicture { Number = 12001, Kind = 0, File = "Picture/transient_only.png", Args = [0, 1, 1, 1, 255, 0, 0, 100, 0] },
                new SavedPicture { Number = 15, Kind = 0, File = "cg/hidden_only.jpg", Args = [0, 1, 1, 1, 0, 0, 0, 100, 0] },
            ];
            SaveCodec.Write(Path.Combine(saveDir, "save_05.json"), hiddenAndTransient);
            var (slot5Map, slot5Pics, slot5Aud) = session.GetCachedSlotPrefetchAssets(5);
            Assert.Equal(1, slot5Map);
            Assert.Empty(slot5Pics);
            Assert.Empty(slot5Aud);

            SaveState mixed = SampleState(6);
            mixed.Pictures =
            [
                new SavedPicture { Number = 1, File = "cg/hero.png", Args = [0, 0, 0, 0, 0] },
                new SavedPicture { Number = 2, File = "cg/room.png", Args = [0, 0, 0, 0, 255] },
                new SavedPicture { Number = 3, File = "CG/Hero.png", Args = [0, 0, 0, 0, 1] },
                new SavedPicture { Number = 4, File = "cg/room.png", Args = [0, 0, 0, 0, 64] },
                new SavedPicture { Number = 5, File = "cg/overlay.png", Args = [] },
            ];
            SaveCodec.Write(session.SlotSavePath(6), mixed);
            var (_, slot6Pics, _) = session.GetCachedSlotPrefetchAssets(6);
            Assert.Equal(["cg/room.png", "CG/Hero.png", "cg/overlay.png"], slot6Pics);
        }
        finally
        {
            ProgramLoader.ClearCache();
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void HboxExport_ReclassifiesBgsAndBgmTracksAndStripsUnknownAudio()
    {
        ISaveFormatAdapter adapter = SaveFormatRegistry.GetById(SaveFormatIds.HboxRmmv)!;

        // Mischief save pattern: WOLF ch0=se_akimusi2 (HBOX BGS-only) + ch1=Clock-Second_Hand03-1(Loop-1) (dual).
        SaveState mischief = SampleState(6);
        mischief.Audio =
        [
            new SavedAudio { Channel = 0, File = "BGM/se_akimusi2.ogg", Volume = 75, Tempo = 100 },
            new SavedAudio { Channel = 1, File = "BGM/clock-second_hand03-1(loop-1).mp3", Volume = 55, Tempo = 100 },
        ];
        SaveExportResult mischiefExport = adapter.Export(mischief, new SaveExportContext { SlotNumber = 6 });
        Assert.True(mischiefExport.Ok, mischiefExport.Error);
        string? mischiefJson = LzStringCodec.DecompressFromBase64(Encoding.ASCII.GetString(mischiefExport.Payload));
        Assert.NotNull(mischiefJson);
        using (JsonDocument doc = JsonDocument.Parse(mischiefJson!))
        {
            JsonElement sys = doc.RootElement.GetProperty("system");
            Assert.Equal("Clock-Second_Hand03-1(Loop-1)", sys.GetProperty("_bgmOnSave").GetProperty("name").GetString());
            Assert.Equal(55, sys.GetProperty("_bgmOnSave").GetProperty("volume").GetInt32());
            Assert.Equal("se_akimusi2", sys.GetProperty("_bgsOnSave").GetProperty("name").GetString());
            Assert.Equal(75, sys.GetProperty("_bgsOnSave").GetProperty("volume").GetInt32());
        }
        Assert.DoesNotContain("hbox_audio_stripped", mischiefExport.Losses.Categories);

        // Retail WOLF RAIN_&_Co maps to canonical HBOX RAIN___Co; unknown tracks are stripped without 404 nodes.
        SaveState aliasAndUnknown = SampleState(7);
        aliasAndUnknown.Audio =
        [
            new SavedAudio { Channel = 0, File = "BGM/RAIN_&_Co.ogg", Volume = 80, Tempo = 100 },
            new SavedAudio { Channel = 1, File = "BGM/custom_mod_track_404.ogg", Volume = 60, Tempo = 100 },
        ];
        SaveExportResult aliasExport = adapter.Export(aliasAndUnknown, new SaveExportContext { SlotNumber = 7 });
        Assert.True(aliasExport.Ok, aliasExport.Error);
        string? aliasJson = LzStringCodec.DecompressFromBase64(Encoding.ASCII.GetString(aliasExport.Payload));
        Assert.NotNull(aliasJson);
        using (JsonDocument doc = JsonDocument.Parse(aliasJson!))
        {
            JsonElement sys = doc.RootElement.GetProperty("system");
            Assert.Equal("RAIN___Co", sys.GetProperty("_bgmOnSave").GetProperty("name").GetString());
            Assert.Equal(JsonValueKind.Null, sys.GetProperty("_bgsOnSave").ValueKind);
        }
        Assert.Contains("hbox_audio_stripped", aliasExport.Losses.Categories);
        Assert.Contains(aliasExport.Losses.Details, d => d.Contains("custom_mod_track_404", StringComparison.Ordinal));
    }

    [Fact]
    public void LegacySavePictureText_RoundTripsAlignmentSpaceAndFontControlCodes()
    {
        string[] samples =
        [
            "<L>Left<C>Center<R>Right",
            "\\space[0]",
            "\\f[8]Small\\f[14]Normal\\c[2]Color\\E",
            "\\E\n<L>\\space[0]\\f[14]妹\\c[3]テスト<C>123<R>\\f[8]END",
        ];

        foreach (string sample in samples)
        {
            byte[] encoded = LegacySaveExporter.EncodePictureText(sample);
            string decoded = LegacySaveImporter.DecodePictureText(encoded);
            Assert.Equal(sample, decoded);
        }

        // Retail 4-byte font-size control code (non-space[0] payload) still decodes as \f[8].
        byte[] legacy4ByteFont8 = [1, 4, 18, 0, 0, (byte)'A', 0];
        Assert.Equal("\\f[8]A", LegacySaveImporter.DecodePictureText(legacy4ByteFont8));
    }

    [Fact]
    public void GameSession_PostLoadTriggerNormalization_DoesNotMutateSaveReadCache()
    {
        string tempDir = AuditTestFixtures.CreateTempDir("save_cache_immutable");
        try
        {
            string programsPath = Path.Combine(tempDir, "programs.json");
            File.WriteAllText(programsPath, """
            {
              "common_events": [
                { "id": 1, "title": "Noop", "slots": [ { "op": 0, "params": [], "strings": [] } ] },
                { "id": 2, "title": "Fault", "slots": [ { "op": 999, "params": [], "strings": [] } ] }
              ],
              "maps": [
                {
                  "id": 1005,
                  "file": "SampleMapA.mps",
                  "name": "Bedroom",
                  "width": 10,
                  "height": 10,
                  "tileset_id": 0,
                  "events": []
                }
              ]
            }
            """);

            string saveDir = Path.Combine(tempDir, "saves");
            Directory.CreateDirectory(saveDir);
            string slot1Path = Path.Combine(saveDir, "save_01.json");

            SaveState hboxEvening = SampleState(1);
            hboxEvening.MapId = 1005;
            hboxEvening.MapFile = "SampleMapA.mps";
            hboxEvening.SourceFormat = SaveFormatIds.HboxRmmv;
            hboxEvening.PlayFrames = 3600;
            hboxEvening.Vars = new List<int>(new int[800]);
            hboxEvening.Pictures.Clear();
            hboxEvening.Instances.Clear();
            hboxEvening.SelfVars.Clear();
            hboxEvening.Vars[4] = 22;
            hboxEvening.Vars[62] = 0;
            hboxEvening.Vars[64] = 0;
            hboxEvening.Vars[65] = 0;
            hboxEvening.Vars[69] = 0;
            hboxEvening.Vars[302] = 0;
            SaveCodec.Write(slot1Path, hboxEvening);

            var vm = new TestVmSession();
            foreach (Program ce in ProgramLoader.LoadCommonEvents(programsPath).Values)
                vm.Vm.RegisterProgram(ce);
            var view = new CapturingSessionView();
            var session = new GameSession(vm, view, programsPath, slot1Path);

            // Probe via op221 to warm the read cache with raw disk values (var[69]=0, var[302]=0).
            static SaveOp ReadVarOp(int slot, int varId) => new()
            {
                Opcode = 221,
                File = new SaveTarget(slot),
                Address = Magic.VarBase + varId,
            };

            int? preVar69 = session.HandleSaveLoad(ReadVarOp(1, 69));
            int? preVar302 = session.HandleSaveLoad(ReadVarOp(1, 302));
            Assert.Equal(0, preVar69);
            Assert.Equal(0, preVar302);

            // Load slot 1: live VM receives post-load normalization (var[69]=1, var[302]=2),
            // while cached slot read via op221 must still report raw disk values (0, 0).
            Assert.True(session.LoadGameFromSlot(1));
            Assert.Equal(1, vm.Vm.Vars.Get(69));
            Assert.Equal(2, vm.Vm.Vars.Get(302));
            Assert.Equal(0, session.HandleSaveLoad(ReadVarOp(1, 69)));
            Assert.Equal(0, session.HandleSaveLoad(ReadVarOp(1, 302)));

            // Failed load followed by rollback must also leave cached slot 2 untouched.
            string slot2Path = Path.Combine(saveDir, "save_02.json");
            SaveState hboxLateNight = SampleState(2);
            hboxLateNight.MapId = 1005;
            hboxLateNight.MapFile = "SampleMapA.mps";
            hboxLateNight.SourceFormat = SaveFormatIds.HboxRmmv;
            hboxLateNight.PlayFrames = 7200;
            hboxLateNight.Vars = new List<int>(new int[800]);
            hboxLateNight.Pictures.Clear();
            hboxLateNight.Instances.Clear();
            hboxLateNight.SelfVars.Clear();
            hboxLateNight.Vars[64] = 1;
            hboxLateNight.Vars[69] = 0;
            hboxLateNight.Vars[302] = 0;
            SaveCodec.Write(slot2Path, hboxLateNight);

            Assert.Equal(0, session.HandleSaveLoad(ReadVarOp(2, 69)));
            Assert.Equal(0, session.HandleSaveLoad(ReadVarOp(2, 302)));

            bool armedFault = true;
            view.OnShowMap = _ =>
            {
                if (armedFault)
                {
                    armedFault = false;
                    vm.Vm.CreateInstance(2);
                    vm.Vm.StepFrame();
                }
            };
            Assert.False(session.LoadGameFromSlot(2));
            Assert.Equal(0, session.HandleSaveLoad(ReadVarOp(2, 69)));
            Assert.Equal(0, session.HandleSaveLoad(ReadVarOp(2, 302)));
            var (_, slot2Pics, _) = session.GetCachedSlotPrefetchAssets(2);
            Assert.Empty(slot2Pics);

            // Invalid UTF-8 inside an unknown/skipped JSON property is still rejected by SaveCodec.FromBytes.
            byte[] badUnknownPropUtf8 =
            [
                .. Encoding.UTF8.GetBytes("{\"schema\":\"lwsmf.save\",\"schema_version\":3,\"extra\":\""),
                0xC0, 0xAF,
                .. Encoding.UTF8.GetBytes("\"}")
            ];
            Assert.Null(SaveCodec.FromBytes(badUnknownPropUtf8));
        }
        finally
        {
            ProgramLoader.ClearCache();
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void DeleteSlot_RemovesMainBackupThumbnailInvalidatesCacheAndRejectsSlotZero()
    {
        string tempDir = AuditTestFixtures.CreateTempDir("delete_slot_atomic");
        try
        {
            string dataDir = Path.Combine(tempDir, "game_data");
            string saveDir = Path.Combine(tempDir, "saves");
            Directory.CreateDirectory(dataDir);
            Directory.CreateDirectory(saveDir);

            string programsPath = Path.Combine(dataDir, "programs.json");
            File.WriteAllText(programsPath, "{\"common_events\":[],\"maps\":[]}");
            string slot1Path = Path.Combine(saveDir, "save_01.json");
            string slot5Path = Path.Combine(saveDir, "save_05.json");
            string slot5BakPath = slot5Path + ".bak";
            string slot5ThumbPath = Path.Combine(saveDir, "save5.jpg");

            SaveState state = SampleState(5);
            SaveCodec.Write(slot5Path, state);
            File.Copy(slot5Path, slot5BakPath, overwrite: true);
            File.WriteAllBytes(slot5ThumbPath, [0xFF, 0xD8, 0xFF, 0xD9]);

            var vm = new TestVmSession();
            var view = new TestGameView();
            var session = new GameSession(vm, view, programsPath, slot1Path);

            // Slot 0 and negative slots are strictly rejected.
            Assert.False(session.DeleteSlot(0, refreshUi: false));
            Assert.False(session.DeleteSlot(-1, refreshUi: false));

            // Prime the slot read cache before deleting slot 5.
            Assert.True(session.SlotExists(5));
            Assert.Equal(1, session.HandleSaveLoad(new SaveOp { Opcode = 221, File = new SaveTarget(5), Address = Magic.SysBase + 24 }));

            Assert.True(session.DeleteSlot(5, refreshUi: false));
            Assert.False(File.Exists(slot5Path));
            Assert.False(File.Exists(slot5BakPath));
            Assert.False(File.Exists(slot5ThumbPath));
            Assert.False(session.SlotExists(5));
            Assert.Equal(0, session.HandleSaveLoad(new SaveOp { Opcode = 221, File = new SaveTarget(5), Address = Magic.SysBase + 24 }));

            // Deleting an already-absent slot returns false cleanly.
            Assert.False(session.DeleteSlot(5, refreshUi: false));
        }
        finally
        {
            ProgramLoader.ClearCache();
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void NativeJsonSaveAdapter_Probe_SinglePassHandlesValidLegacyMissingAndInvalidPayloads()
    {
        SaveState sample = SampleState(3);
        sample.LossManifest = new SaveLossManifest { Categories = ["map_position"] };
        byte[] bom = [0xEF, 0xBB, 0xBF, (byte)' ', (byte)'\n'];
        byte[] validJson = Encoding.UTF8.GetBytes(SaveCodec.ToJson(sample));
        byte[] withBom = [.. bom, .. validJson];

        SaveProbeResult validProbe = SaveFormatRegistry.NativeJson.Probe(withBom, new SaveProbeContext { FileName = "save_03.json" });
        Assert.Equal(SaveMatch.Exact, validProbe.Match);
        Assert.Equal(SaveFormatIds.NativeJson, validProbe.FormatId);
        Assert.Equal(SaveState.SchemaVersionNumber, validProbe.SourceVersion);
        Assert.False(validProbe.IsSystem);
        Assert.Equal(["map_position"], validProbe.Losses);
        Assert.Contains("Day ", validProbe.Summary, StringComparison.Ordinal);

        // Pre-normalization schema_version is preserved in Probe output.
        string legacyJson = SaveCodec.ToJson(sample).Replace(
            $"\"schema_version\": {SaveState.SchemaVersionNumber}",
            "\"schema_version\": 1",
            StringComparison.Ordinal);
        SaveProbeResult legacyProbe = SaveFormatRegistry.NativeJson.Probe(
            Encoding.UTF8.GetBytes(legacyJson), new SaveProbeContext { FileName = "save_03.json" });
        Assert.Equal(SaveMatch.Exact, legacyProbe.Match);
        Assert.Equal(1, legacyProbe.SourceVersion);
        Assert.EndsWith("(v1)", legacyProbe.FormatLabel, StringComparison.Ordinal);

        SaveProbeResult systemProbe = SaveFormatRegistry.NativeJson.Probe(
            validJson, new SaveProbeContext { FileName = "System.json" });
        Assert.Equal(SaveMatch.Exact, systemProbe.Match);
        Assert.True(systemProbe.IsSystem);
        Assert.Contains("System save", systemProbe.Summary, StringComparison.Ordinal);

        SaveProbeResult missingVer = SaveFormatRegistry.NativeJson.Probe(
            "{\"schema\":\"lwsmf.save\"}"u8, new SaveProbeContext());
        Assert.Equal(SaveMatch.None, missingVer.Match);
        Assert.Equal("missing schema_version", missingVer.Reason);

        Assert.Equal(SaveMatch.None, SaveFormatRegistry.NativeJson.Probe(
            "{\"schema\":\"other\",\"schema_version\":3}"u8, new SaveProbeContext()).Match);
        Assert.Equal(SaveMatch.None, SaveFormatRegistry.NativeJson.Probe(
            "{\"schema\":\"lwsmf.save\",\"schema_version\":\"3\"}"u8, new SaveProbeContext()).Match);
        Assert.Equal(SaveMatch.None, SaveFormatRegistry.NativeJson.Probe(
            "{\"RPG File1\":\"abc\"}"u8, new SaveProbeContext()).Match);

        byte[] invalidUtf8 = [.. Encoding.UTF8.GetBytes("{\"schema\":\"lwsmf.save\",\"schema_version\":3,\"extra\":\""), 0xC0, 0xAF, (byte)'"', (byte)'}'];
        Assert.Equal(SaveMatch.None, SaveFormatRegistry.NativeJson.Probe(invalidUtf8, new SaveProbeContext()).Match);

        Assert.Equal(SaveMatch.None, SaveFormatRegistry.NativeJson.Probe(
            validJson, new SaveProbeContext { MaxBytes = 10 }).Match);
    }
}
