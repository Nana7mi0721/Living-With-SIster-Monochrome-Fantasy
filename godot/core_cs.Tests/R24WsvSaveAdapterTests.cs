using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Lwsmf.Core;
using Xunit;

namespace Lwsmf.Core.Tests;

public sealed class R24WsvSaveAdapterTests
{
    private static string ResolveGoldenFixturePath()
    {
        string? dir = AppContext.BaseDirectory;
        for (int i = 0; i < 8 && !string.IsNullOrEmpty(dir); i++)
        {
            string candidate = Path.Combine(dir, "Fixtures", "WolfSave_all_20261224_1710.txt");
            if (File.Exists(candidate)) return candidate;
            candidate = Path.Combine(dir, "godot", "core_cs.Tests", "Fixtures", "WolfSave_all_20261224_1710.txt");
            if (File.Exists(candidate)) return candidate;
            dir = Path.GetDirectoryName(dir);
        }
        throw new FileNotFoundException("Golden fixture WolfSave_all_20261224_1710.txt not found");
    }

    private static string WriteMinimalProgramsJson(string dataDir)
    {
        string programsPath = Path.Combine(dataDir, "programs.json");
        string json = """
        {
          "common_events": [
            { "id": 1, "name": "noop", "program": { "instructions": [{ "op": 0, "args": [] }] } }
          ],
          "maps": [
            {
              "id": 1005,
              "file": "SampleMapA.mps",
              "name": "SampleMapA",
              "width": 20,
              "height": 20,
              "events": [
                {
                  "id": 0,
                  "name": "intro",
                  "x": 0,
                  "y": 0,
                  "pages": [
                    {
                      "page_index": 0,
                      "trigger": 0,
                      "conditions": [],
                      "program": { "instructions": [{ "op": 0, "args": [] }] }
                    }
                  ]
                }
              ]
            }
          ]
        }
        """;
        File.WriteAllText(programsPath, json, new UTF8Encoding(false));
        return programsPath;
    }

    private static string BuildB1WithSlotBody(string body)
    {
        string package = "WOLFSAVE-PKG 1\n=slot 1\n" + body;
        byte[] gzip = R24WsvSaveAdapter.CompressGzip(Encoding.UTF8.GetBytes(package));
        return $"WOLFSAVE-B1 1 {R24WsvSaveAdapter.ComputeCrc32Hex(gzip)} {Convert.ToBase64String(gzip)}";
    }

    [Fact]
    public void GoldenSampleB1_VerifiesGzipCrc32AndAllThreeRealSlots()
    {
        string fixturePath = ResolveGoldenFixturePath();
        string rawText = File.ReadAllText(fixturePath, Encoding.UTF8).Trim();
        Assert.StartsWith("WOLFSAVE-B1 3 0659e9e3 H4sI", rawText, StringComparison.Ordinal);

        // Confirm IEEE CRC-32 is computed over gzip_bytes (0659e9e3), not plaintext (6e75e8e0).
        string[] tokens = rawText.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(4, tokens.Length);
        byte[] gzBytes = Convert.FromBase64String(tokens[3]);
        Assert.Equal("0659e9e3", R24WsvSaveAdapter.ComputeCrc32Hex(gzBytes));
        Assert.True(R24WsvSaveAdapter.TryDecompressGzipBounded(gzBytes, R24WsvSaveAdapter.MaxBundleDecompressedBytes, out byte[] plainBytes, out string gzErr), gzErr);
        Assert.Equal("6e75e8e0", R24WsvSaveAdapter.ComputeCrc32Hex(plainBytes));

        // Probe recognizes WOLFSAVE-B1 as multi-slot bundle with slots [1, 2, 3].
        SaveProbeOutputDto probe = SaveFormatRegistry.ProbeFile(fixturePath);
        Assert.True(probe.Ok, probe.Error);
        Assert.Equal(SaveFormatIds.R24Wsv, probe.FormatId);
        Assert.True(probe.IsBundle);
        Assert.Equal([1, 2, 3], probe.BundleSlots);

        Assert.True(R24WsvSaveAdapter.ParseB1(rawText, out R24BundleDocument? bundle, out string parseErr), parseErr);
        Assert.NotNull(bundle);
        Assert.Equal(3, bundle!.DeclaredCount);
        Assert.Equal("0659e9e3", bundle.Crc32Hex);
        Assert.False(bundle.SkippedSlotZero);
        Assert.Equal([1, 2, 3], bundle.Slots.Keys.OrderBy(k => k).ToArray());

        // Slot 1 (evening .sav import): scene=0, bgm=BGM/yuuyake.mp3, db c:0:12:0/1.
        R24WsvDocument slot1 = bundle.Slots[1];
        Assert.Equal(0, slot1.Scene);
        Assert.Equal(733, slot1.PlaySeconds);
        Assert.Equal("BGM/yuuyake.mp3", slot1.Bgm);
        Assert.Equal(30, slot1.BgmVolume);
        Assert.Equal("s:沟通障碍", slot1.Db["c:0:12:0"]);
        Assert.Equal("s:温柔的", slot1.Db["c:0:12:1"]);
        Assert.Equal("周六", slot1.Strings[3000000]);
        Assert.Equal(1, slot1.Sv[42010]);
        Assert.Equal(200, slot1.Sv[549010]);

        // Slot 2 (late-night .sav import): scene=1, v64=1, bgm=BGM/nc51105.ogg.
        R24WsvDocument slot2 = bundle.Slots[2];
        Assert.Equal(1, slot2.Scene);
        Assert.Equal(25283, slot2.PlaySeconds);
        Assert.Equal(1, slot2.Numbers[2000064]);
        Assert.Equal("BGM/nc51105.ogg", slot2.Bgm);
        Assert.Equal(50, slot2.BgmVolume);
        Assert.Equal("s:温柔的", slot2.Db["c:0:12:0"]);
        Assert.Equal("s:尖叫的", slot2.Db["c:0:12:1"]);
        Assert.Equal("周二", slot2.Strings[3000000]);
        Assert.Equal(17, slot2.Sv[48010]);

        // Slot 3 (Unity native mischief): scene=2, v64=1, v62=5, bgm=BGM/se_akimusi2.ogg, 9000000+ sys vars.
        R24WsvDocument slot3 = bundle.Slots[3];
        Assert.Equal(2, slot3.Scene);
        Assert.Equal(25308, slot3.PlaySeconds);
        Assert.Equal(1, slot3.Numbers[2000064]);
        Assert.Equal(5, slot3.Numbers[2000062]);
        Assert.Equal("BGM/se_akimusi2.ogg", slot3.Bgm);
        Assert.Equal(60, slot3.BgmVolume);
        Assert.Equal("s:温柔的", slot3.Db["c:0:12:0"]);
        Assert.Equal("s:尖叫的", slot3.Db["c:0:12:1"]);
        Assert.Equal("轻轻把被子盖好", slot3.Strings[3000000]);
        Assert.Equal(280, slot3.Numbers[9000004]);
        Assert.Equal(703, slot3.Numbers[9000071]);
        Assert.Equal(155, slot3.Numbers[9000072]);
        Assert.True(slot3.Sv.ContainsKey(217000));
    }

    [Fact]
    public void SessionBundleImportExportAndRoundtrip_IsIdempotentAcrossWsvZ1AndB1()
    {
        string tempDir = AuditTestFixtures.CreateTempDir("r24_roundtrip");
        try
        {
            string dataDir = Path.Combine(tempDir, "game_data");
            string saveDir = Path.Combine(tempDir, "saves");
            string exportDir = Path.Combine(tempDir, "export");
            Directory.CreateDirectory(dataDir);
            Directory.CreateDirectory(saveDir);
            Directory.CreateDirectory(exportDir);

            string programsPath = WriteMinimalProgramsJson(dataDir);
            string slot1Path = Path.Combine(saveDir, "save_01.json");
            var vm = new TestVmSession();
            var view = new TestGameView();
            var session = new GameSession(vm, view, programsPath, slot1Path);

            // Import real 3-slot golden B1 bundle into saveDir.
            string fixturePath = ResolveGoldenFixturePath();
            Assert.True(session.ImportR24BundleToSaveDir(fixturePath, out int importedCount, out string impErr), impErr);
            Assert.Equal(3, importedCount);

            SaveState? s1 = SaveCodec.Read(session.SlotSavePath(1));
            SaveState? s2 = SaveCodec.Read(session.SlotSavePath(2));
            SaveState? s3 = SaveCodec.Read(session.SlotSavePath(3));
            Assert.NotNull(s1);
            Assert.NotNull(s2);
            Assert.NotNull(s3);

            // Check mapped fields in LWSMF SaveState.
            Assert.Equal(733L * 60L, s1!.PlayFrames);
            Assert.Equal("BGM/yuuyake.mp3", s1.Audio[0].File);
            Assert.Equal(30, s1.Audio[0].Volume);
            Assert.Equal("周六", s1.StrVars[0]);
            Assert.Contains(s1.DbOverlays!.Texts, t => t.Type == 0 && t.Row == 12 && t.Column == 0 && t.Value == "沟通障碍");
            Assert.Contains(s1.DbOverlays.Texts, t => t.Type == 0 && t.Row == 12 && t.Column == 1 && t.Value == "温柔的");
            EventSelfVars? ce42 = s1.CommonSelf.FirstOrDefault(b => b.Id == 42);
            Assert.NotNull(ce42);
            Assert.Equal(1, ce42!.NumMap![610]);
            EventSelfVars? ce549 = s1.CommonSelf.FirstOrDefault(b => b.Id == 549);
            Assert.NotNull(ce549);
            Assert.Equal(200, ce549!.NumMap![610]);

            Assert.Equal(1, s2!.Vars[64]);
            Assert.Equal("BGM/nc51105.ogg", s2.Audio[0].File);
            Assert.NotEmpty(s2.Pictures);

            Assert.Equal(1, s3!.Vars[64]);
            Assert.Equal(5, s3.Vars[62]);
            Assert.Equal(2, s3.Vars[302]); // Post-load trigger normalized for coroutine-less SampleMapA load.
            Assert.Equal("BGM/se_akimusi2.ogg", s3.Audio[0].File);
            Assert.Equal(280, s3.SysVars[4]);
            Assert.Equal(703, s3.SysVars[71]);
            Assert.Equal(155, s3.SysVars[72]);

            // Load all 3 slots through GameSession cleanly.
            Assert.True(session.LoadGameFromSlot(1));
            Assert.Equal(1, vm.Vm.Vars.Get(160));
            Assert.True(session.LoadGameFromSlot(2));
            Assert.Equal(1, vm.Vm.Vars.Get(64));
            Assert.True(session.LoadGameFromSlot(3));
            Assert.Equal(5, vm.Vm.Vars.Get(62));

            // Export slot 1 as .wsv and slot 3 as WOLFSAVE-Z1, and all 3 as WOLFSAVE-B1.
            string outWsv = Path.Combine(exportDir, "slot1.wsv");
            string outZ1 = Path.Combine(exportDir, "WolfSave_slot03.txt");
            string outB1 = Path.Combine(exportDir, "WolfSave_all.txt");
            Assert.True(session.ExportSlotToFormat(1, SaveFormatIds.R24Wsv, outWsv, out string e1), e1);
            Assert.True(session.ExportSlotToFormat(3, SaveFormatIds.R24Z1, outZ1, out string e2), e2);
            Assert.True(session.ExportAllToR24BundleFile(outB1, out int b1Count, out string e3), e3);
            Assert.Equal(3, b1Count);

            // Verify canonical 3000000+id string keys in exported .wsv (never 2000000+id).
            string wsvText = File.ReadAllText(outWsv, Encoding.UTF8);
            Assert.Contains("\ns 3000000 ", wsvText, StringComparison.Ordinal);
            Assert.DoesNotContain("\ns 2000000 ", wsvText, StringComparison.Ordinal);

            // Re-import exported .wsv, Z1, and B1 into fresh slots and verify full parity.
            Assert.True(session.ImportSaveFileToSlot(outWsv, 11, out string re1), re1);
            Assert.True(session.ImportSaveFileToSlot(outZ1, 13, out string re2), re2);

            SaveState? s11 = SaveCodec.Read(session.SlotSavePath(11));
            SaveState? s13 = SaveCodec.Read(session.SlotSavePath(13));
            Assert.NotNull(s11);
            Assert.NotNull(s13);
            Assert.Equal(s1.PlayFrames, s11!.PlayFrames);
            Assert.Equal(s1.StrVars[0], s11.StrVars[0]);
            Assert.Equal(s1.Audio[0].File, s11.Audio[0].File);
            Assert.Contains(s11.DbOverlays!.Texts, t => t.Type == 0 && t.Row == 12 && t.Column == 0 && t.Value == "沟通障碍");
            Assert.Equal(200, s11.CommonSelf.First(b => b.Id == 549).NumMap![610]);

            Assert.Equal(s3.PlayFrames, s13!.PlayFrames);
            Assert.Equal(5, s13.Vars[62]);
            Assert.Equal(1, s13.Vars[64]);
            Assert.Equal(280, s13.SysVars[4]);
            Assert.Equal("BGM/se_akimusi2.ogg", s13.Audio[0].File);

            // Re-importing exported B1 into a clean directory reproduces all 3 slots identically.
            string saveDir2 = Path.Combine(tempDir, "saves2");
            Directory.CreateDirectory(saveDir2);
            var session2 = new GameSession(new TestVmSession(), new TestGameView(), programsPath, Path.Combine(saveDir2, "save_01.json"));
            Assert.True(session2.ImportR24BundleToSaveDir(outB1, out int reB1Count, out string re3), re3);
            Assert.Equal(3, reB1Count);
            SaveState? b1Slot3 = SaveCodec.Read(session2.SlotSavePath(3));
            Assert.NotNull(b1Slot3);
            Assert.Equal(5, b1Slot3!.Vars[62]);
            Assert.Equal("轻轻把被子盖好", b1Slot3.StrVars[0]);
        }
        finally
        {
            ProgramLoader.ClearCache();
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void ParseWsv_IsTolerantAndSupportsBoth2000000And3000000StringKeys()
    {
        string b64Legacy = Convert.ToBase64String(Encoding.UTF8.GetBytes("旧前缀值"));
        string b64Canon = Convert.ToBase64String(Encoding.UTF8.GetBytes("新前缀值"));
        string b64OnlyLegacy = Convert.ToBase64String(Encoding.UTF8.GetBytes("兼容读取"));
        string b64Title = Convert.ToBase64String(Encoding.UTF8.GetBytes("外部标题"));
        string b64Bgm = Convert.ToBase64String(Encoding.UTF8.GetBytes("BGM/day.ogg"));

        // BOM + CRLF + shuffled order + unknown key + title + malformed optional int.
        string raw = "\uFEFFWOLFSAVE 1\r\n"
            + $"s 2000001 {b64OnlyLegacy}\r\n"
            + $"s 2000002 {b64Legacy}\r\n"
            + $"s 3000002 {b64Canon}\r\n"
            + "unknown_key foo bar\r\n"
            + $"title {b64Title}\r\n"
            + "rounds not_an_int\r\n"
            + "play 120\r\n"
            + "n 2000004 14\r\n"
            + $"bgm {b64Bgm}\r\n"
            + "bgmvol 85\r\n"
            + "event 251\r\n";

        Assert.True(R24WsvSaveAdapter.ParseWsv(raw, out R24WsvDocument? doc, out string err), err);
        Assert.NotNull(doc);
        Assert.Equal(251, doc!.Event);
        Assert.Equal(0, doc.Rounds); // Malformed int ignored cleanly.
        Assert.Equal(120, doc.PlaySeconds);

        SaveState state = R24WsvSaveAdapter.ToSaveState(doc, new SaveImportContext(), out _, out _, out _);
        Assert.Equal(120L * 60L, state.PlayFrames);
        Assert.Equal(14, state.Vars[4]);
        Assert.Equal("兼容读取", state.StrVars[1]);
        Assert.Equal("新前缀值", state.StrVars[2]); // 3000000+ takes precedence over 2000000+.

        // Exporting writes strictly canonical 3000000+id keys.
        R24WsvDocument exported = R24WsvSaveAdapter.FromSaveState(state);
        Assert.Equal("兼容读取", exported.Strings[3000001]);
        Assert.Equal("新前缀值", exported.Strings[3000002]);
        Assert.False(exported.Strings.ContainsKey(2000001));
        Assert.False(exported.Strings.ContainsKey(2000002));
    }

    [Fact]
    public void R24ParsersRejectDocumentsWithoutRecognizedDataAndPreserveExistingSlots()
    {
        string[] invalidWsvBodies =
        [
            "WOLFSAVE 1\n",
            "WOLFSAVE 1\n\n\t\n",
            "WOLFSAVE 1\nunknown_key value\n",
            " \t\r\n",
        ];

        foreach (string body in invalidWsvBodies)
        {
            Assert.False(R24WsvSaveAdapter.ParseWsv(body, out R24WsvDocument? doc, out string parseError));
            Assert.Null(doc);
            Assert.False(string.IsNullOrWhiteSpace(parseError));

            (ISaveFormatAdapter? adapter, SaveProbeResult probe) = SaveFormatRegistry.Probe(
                Encoding.UTF8.GetBytes(body),
                new SaveProbeContext { FileName = "empty.wsv" });
            Assert.Equal(SaveMatch.None, probe.Match);
            Assert.Null(adapter);
        }

        Assert.Throws<InvalidDataException>(() => R24WsvSaveAdapter.ToSaveState(
            new R24WsvDocument(), new SaveImportContext(), out _, out _, out _));

        string tempDir = AuditTestFixtures.CreateTempDir("r24_empty_documents");
        try
        {
            string dataDir = Path.Combine(tempDir, "game_data");
            string saveDir = Path.Combine(tempDir, "saves");
            Directory.CreateDirectory(dataDir);
            Directory.CreateDirectory(saveDir);
            string programsPath = WriteMinimalProgramsJson(dataDir);
            string slotPath = Path.Combine(saveDir, "save_01.json");
            File.WriteAllText(slotPath, "existing-slot", Encoding.UTF8);
            var session = new GameSession(new TestVmSession(), new TestGameView(), programsPath, slotPath);

            string wsvPath = Path.Combine(tempDir, "empty.wsv");
            File.WriteAllText(wsvPath, invalidWsvBodies[2], new UTF8Encoding(false));
            Assert.False(session.ImportSaveFileToSlot(wsvPath, 1, out string wsvError));
            Assert.False(string.IsNullOrWhiteSpace(wsvError));
            Assert.Equal("existing-slot", File.ReadAllText(slotPath, Encoding.UTF8));

            foreach (string body in invalidWsvBodies[..3])
            {
                string bundlePath = Path.Combine(tempDir, "empty-bundle.txt");
                File.WriteAllText(bundlePath, BuildB1WithSlotBody(body), new UTF8Encoding(false));
                Assert.False(session.ImportR24BundleToSaveDir(bundlePath, out int importedCount, out string bundleError));
                Assert.Equal(0, importedCount);
                Assert.Contains("recognized save data", bundleError, StringComparison.OrdinalIgnoreCase);
                Assert.Equal("existing-slot", File.ReadAllText(slotPath, Encoding.UTF8));
            }
        }
        finally
        {
            ProgramLoader.ClearCache();
            Directory.Delete(tempDir, recursive: true);
        }

        foreach (string body in invalidWsvBodies[..3])
        {
            string bundle = BuildB1WithSlotBody(body);
            Assert.False(R24WsvSaveAdapter.ParseB1(bundle, out R24BundleDocument? parsed, out string error));
            Assert.Null(parsed);
            Assert.Contains("recognized save data", error, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void EnvelopeSecurity_RejectsBadCrcGzipBombsAndSlotZero()
    {
        var doc = new R24WsvDocument
        {
            Event = 245,
            HasEvent = true,
            Hub = 245,
            PlaySeconds = 60,
        };
        doc.Numbers[2000004] = 20;

        // 1. CRC mismatch rejected in both Z1 and B1.
        string validZ1 = R24WsvSaveAdapter.SerializeZ1(1, doc);
        string[] z1Parts = validZ1.Split(' ');
        string badCrcZ1 = $"{z1Parts[0]} {z1Parts[1]} deadbeef {z1Parts[3]}";
        Assert.False(R24WsvSaveAdapter.ParseZ1(badCrcZ1, out _, out _, out string z1CrcErr));
        Assert.Contains("CRC-32 mismatch", z1CrcErr, StringComparison.Ordinal);

        string validB1 = R24WsvSaveAdapter.SerializeB1(new Dictionary<int, R24WsvDocument> { [1] = doc });
        string[] b1Parts = validB1.Split(' ');
        string badCrcB1 = $"{b1Parts[0]} {b1Parts[1]} deadbeef {b1Parts[3]}";
        Assert.False(R24WsvSaveAdapter.ParseB1(badCrcB1, out _, out string b1CrcErr));
        Assert.Contains("CRC-32 mismatch", b1CrcErr, StringComparison.Ordinal);

        // 2. GZip bomb exceeding 4 MiB rejected in Z1 (even with valid CRC over gzip_bytes).
        byte[] z1BombPlain = new byte[R24WsvSaveAdapter.MaxSingleDecompressedBytes + 4096];
        Array.Fill(z1BombPlain, (byte)'A');
        byte[] z1BombGz = R24WsvSaveAdapter.CompressGzip(z1BombPlain);
        string z1Bomb = $"WOLFSAVE-Z1 1 {R24WsvSaveAdapter.ComputeCrc32Hex(z1BombGz)} {Convert.ToBase64String(z1BombGz)}";
        Assert.False(R24WsvSaveAdapter.ParseZ1(z1Bomb, out _, out _, out string z1BombErr));
        Assert.Contains("exceeds", z1BombErr, StringComparison.Ordinal);

        // 3. GZip bomb exceeding 32 MiB rejected in B1 (even with valid CRC over gzip_bytes).
        byte[] b1BombPlain = new byte[R24WsvSaveAdapter.MaxBundleDecompressedBytes + 4096];
        Array.Fill(b1BombPlain, (byte)'B');
        byte[] b1BombGz = R24WsvSaveAdapter.CompressGzip(b1BombPlain);
        string b1Bomb = $"WOLFSAVE-B1 1 {R24WsvSaveAdapter.ComputeCrc32Hex(b1BombGz)} {Convert.ToBase64String(b1BombGz)}";
        Assert.False(R24WsvSaveAdapter.ParseB1(b1Bomb, out _, out string b1BombErr));
        Assert.Contains("exceeds", b1BombErr, StringComparison.Ordinal);

        // 4. Slot 0 rejected in Z1 and skipped in B1; B1 containing ONLY slot 0 is rejected.
        string z1Slot0 = $"WOLFSAVE-Z1 0 {z1Parts[2]} {z1Parts[3]}";
        Assert.False(R24WsvSaveAdapter.ParseZ1(z1Slot0, out _, out _, out string z1Slot0Err));
        Assert.Contains("slot 0", z1Slot0Err, StringComparison.OrdinalIgnoreCase);

        string wsvBody = R24WsvSaveAdapter.SerializeWsv(doc);
        string pkgOnlySlot0 = "WOLFSAVE-PKG 1\n=slot 0\n" + wsvBody;
        byte[] pkg0Gz = R24WsvSaveAdapter.CompressGzip(Encoding.UTF8.GetBytes(pkgOnlySlot0));
        string b1OnlySlot0 = $"WOLFSAVE-B1 1 {R24WsvSaveAdapter.ComputeCrc32Hex(pkg0Gz)} {Convert.ToBase64String(pkg0Gz)}";
        Assert.False(R24WsvSaveAdapter.ParseB1(b1OnlySlot0, out _, out string b1Only0Err));
        Assert.Contains("slot 0", b1Only0Err, StringComparison.OrdinalIgnoreCase);

        string pkgSlot0And2 = "WOLFSAVE-PKG 1\n=slot 0\n" + wsvBody + "=slot 2\n" + wsvBody;
        byte[] pkg02Gz = R24WsvSaveAdapter.CompressGzip(Encoding.UTF8.GetBytes(pkgSlot0And2));
        string b1Slot0And2 = $"WOLFSAVE-B1 2 {R24WsvSaveAdapter.ComputeCrc32Hex(pkg02Gz)} {Convert.ToBase64String(pkg02Gz)}";
        Assert.True(R24WsvSaveAdapter.ParseB1(b1Slot0And2, out R24BundleDocument? mixedBundle, out string mixedErr), mixedErr);
        Assert.NotNull(mixedBundle);
        Assert.True(mixedBundle!.SkippedSlotZero);
        Assert.DoesNotContain(0, mixedBundle.Slots.Keys);
        Assert.Equal([2], mixedBundle.Slots.Keys.ToArray());
    }

    [Fact]
    public void SerializeWsv_RejectsCrlfAndControlCharactersInHeaderTimestamps()
    {
        var injectedTimeCrLf = new R24WsvDocument
        {
            Event = 245,
            Time = "2026-12-26 12:00:00\r\nn 2000007 999999",
        };
        Assert.Throws<ArgumentException>(() => R24WsvSaveAdapter.SerializeWsv(injectedTimeCrLf));

        var injectedTimeLf = new R24WsvDocument
        {
            Event = 245,
            Time = "2026-12-26 12:00:00\nscene 2",
        };
        Assert.Throws<ArgumentException>(() => R24WsvSaveAdapter.SerializeWsv(injectedTimeLf));

        var injectedCreated = new R24WsvDocument
        {
            Event = 245,
            Time = "2026-12-26 12:00:00",
            Created = "2026-12-26 12:00:00\nevent 999",
        };
        Assert.Throws<ArgumentException>(() => R24WsvSaveAdapter.SerializeWsv(injectedCreated));
    }

    [Fact]
    public void ParseB1_RejectsDeclaredCountMismatchAndDuplicateSlotMismatch()
    {
        var doc = new R24WsvDocument { Event = 245, HasEvent = true, Hub = 245, PlaySeconds = 12 };
        string wsvBody = R24WsvSaveAdapter.SerializeWsv(doc);

        string twoSlotsPkg = "WOLFSAVE-PKG 1\n=slot 1\n" + wsvBody + "=slot 2\n" + wsvBody;
        byte[] twoSlotsGz = R24WsvSaveAdapter.CompressGzip(Encoding.UTF8.GetBytes(twoSlotsPkg));
        string twoSlotsCrc = R24WsvSaveAdapter.ComputeCrc32Hex(twoSlotsGz);
        string twoSlotsB64 = Convert.ToBase64String(twoSlotsGz);

        Assert.False(R24WsvSaveAdapter.ParseB1($"WOLFSAVE-B1 3 {twoSlotsCrc} {twoSlotsB64}", out _, out string overErr));
        Assert.Contains("count mismatch", overErr, StringComparison.OrdinalIgnoreCase);

        Assert.False(R24WsvSaveAdapter.ParseB1($"WOLFSAVE-B1 1 {twoSlotsCrc} {twoSlotsB64}", out _, out string underErr));
        Assert.Contains("count mismatch", underErr, StringComparison.OrdinalIgnoreCase);

        string dupSlotPkg = "WOLFSAVE-PKG 1\n=slot 1\n" + wsvBody + "=slot 1\n" + wsvBody;
        byte[] dupGz = R24WsvSaveAdapter.CompressGzip(Encoding.UTF8.GetBytes(dupSlotPkg));
        string dupCrc = R24WsvSaveAdapter.ComputeCrc32Hex(dupGz);
        Assert.False(R24WsvSaveAdapter.ParseB1($"WOLFSAVE-B1 2 {dupCrc} {Convert.ToBase64String(dupGz)}", out _, out string dupErr));
        Assert.Contains("duplicate", dupErr, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ToSaveState_DropsUnsafeBgmAndMapFilePaths()
    {
        var doc = new R24WsvDocument
        {
            Event = 245,
            HasEvent = true,
            Bgm = "../../etc/passwd",
            BgmVolume = 50,
        };
        var ctx = new SaveImportContext { MapId = 1005, MapFile = "C:/Windows/System32/cmd.exe" };

        SaveState state = R24WsvSaveAdapter.ToSaveState(doc, ctx, out _, out SaveLossManifest losses, out List<SaveIssue> issues);
        Assert.Empty(state.Audio);
        Assert.Equal("SampleMapA.mps", state.MapFile);
        Assert.Contains("unsafe_bgm_path", losses.Categories);
        Assert.Contains(issues, i => i.Field == "bgm");
        Assert.Contains(issues, i => i.Field == "map_file");
        Assert.True(SaveCodec.Validate(state));
    }
}
