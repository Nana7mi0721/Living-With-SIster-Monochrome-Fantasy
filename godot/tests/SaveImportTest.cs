using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using Godot;
using Lwsmf.Core;
using Lwsmf.Presentation;

namespace Lwsmf.Tests;

public partial class SaveImportTest : Node
{
    public override void _Ready()
    {
        string rootDir = ProjectSettings.GlobalizePath("res://").TrimEnd('/', '\\');
        string saveDir = Path.GetFullPath(Path.Combine(rootDir, "..", "work", "retail_backup", "Save"));
        string reportPath = Path.GetFullPath(Path.Combine(rootDir, "..", "reports", "save_import.json"));

        GD.Print($"Testing LegacySaveImporter on: {saveDir}");
        if (!Directory.Exists(saveDir))
        {
            GD.PrintErr($"Save directory not found: {saveDir}");
            GetTree().Quit(1);
            return;
        }

        var report = LegacySaveImporter.ImportAll(saveDir, reportPath);
        if (report.Slots.Count != 8)
        {
            GD.PrintErr($"Expected 8 slots, got {report.Slots.Count}");
            GetTree().Quit(2);
            return;
        }

        foreach (var slot in report.Slots)
        {
            if (!slot.ChecksumOk)
            {
                GD.PrintErr($"Slot {slot.Index} ({slot.File}) checksum failed!");
                GetTree().Quit(3);
                return;
            }
            if (slot.Recovered.Variables.Count != 800)
            {
                GD.PrintErr($"Slot {slot.Index} expected 800 variables, got {slot.Recovered.Variables.Count}");
                GetTree().Quit(4);
                return;
            }
            GD.Print($"Slot {slot.Index:D2} ({slot.File}): playtime={slot.Recovered.PlayTime.Formatted} pictures={slot.Recovered.Pictures.Count} vars={slot.Recovered.Variables.Count} ok=True");
        }

        if (!TryValidation(saveDir))
        {
            GetTree().Quit(5);
            return;
        }

        if (!TrySaveTransferApis(rootDir, saveDir))
        {
            GetTree().Quit(6);
            return;
        }

        if (!TryRetailExportRoundtrip(rootDir, saveDir))
        {
            GetTree().Quit(7);
            return;
        }

        if (!TryMultiVersionWolfTests(rootDir))
        {
            GetTree().Quit(8);
            return;
        }

        if (!TryHboxRmmvTests(rootDir))
        {
            GetTree().Quit(9);
            return;
        }

        if (!TryHardeningAndPerfTests())
        {
            GetTree().Quit(10);
            return;
        }

        if (!TryPlaytimeAndSlotLimitTests(rootDir))
        {
            GetTree().Quit(11);
            return;
        }

        if (!TryRetailSaveBaselineTests(rootDir))
        {
            GetTree().Quit(13);
            return;
        }

        if (!TryLanUploadServerTests())
        {
            GetTree().Quit(12);
            return;
        }

        GD.Print($"SAVE_IMPORT_OK 8/8 retail saves verified and exported to {reportPath}");
        GetTree().Quit(0);
    }

#pragma warning disable IL2026, IL3050 // Test-only JsonArray fixture assembly; never shipped in Release/ExportRelease.
    private static bool TryRetailSaveBaselineTests(string rootDir)
    {
        string saveDir = Path.GetFullPath(Path.Combine(rootDir, "..", "work", "retail_backup", "Save"));
        string fixturePath = Path.GetFullPath(
            Path.Combine(rootDir, "..", "godot", "tests", "fixtures", "retail_save_baseline.json"));
        string[] checkpointFiles =
        [
            "SaveData01.sav",
            "SaveData04.sav",
            "SaveData08.sav",
            "SaveData09.sav",
            "SaveData12.sav",
            "SaveData14.sav",
            "SaveData17.sav",
        ];

        var checkpoints = new JsonArray();
        int found = 0;
        foreach (string file in checkpointFiles)
        {
            string path = Path.Combine(saveDir, file);
            if (!File.Exists(path)) continue;
            found++;
            LegacySaveImporter.SlotResult imported = LegacySaveImporter.ImportFile(
                path, found - 1, rejectBadChecksum: true);
            if (!imported.ChecksumOk)
            {
                GD.PrintErr($"RETAIL_SAVE_BASELINE_FAILED: {file} checksum mismatch");
                return false;
            }

            LegacySaveImporter.RecoveredData data = imported.Recovered;
            List<int> vars = RetailSaveTransfer.BuildRetailVarsList(data);
            var varsSlice = new JsonArray();
            for (int i = 0; i < Math.Min(64, vars.Count); i++) varsSlice.Add(vars[i]);

            var commonSelf = new JsonArray();
            foreach (KeyValuePair<int, int[]> bank in data.CommonSelfNumbers)
            {
                if (commonSelf.Count >= 8) break;
                var nums = new JsonArray();
                for (int i = 0; i < Math.Min(10, bank.Value.Length); i++) nums.Add(bank.Value[i]);
                commonSelf.Add(new JsonObject
                {
                    ["id"] = bank.Key,
                    ["nums"] = nums,
                });
            }

            string joinedStrings = string.Join("\u0001", data.StringVars);
            string stringsHash = Convert.ToHexString(
                SHA256.HashData(Encoding.UTF8.GetBytes(joinedStrings))).ToLowerInvariant();

            checkpoints.Add(new JsonObject
            {
                ["file"] = file,
                ["play_time_seconds"] = data.PlayTime.Seconds,
                ["play_time_formatted"] = data.PlayTime.Formatted,
                ["map"] = new JsonObject
                {
                    ["width"] = data.Map.Width,
                    ["height"] = data.Map.Height,
                    ["chip_image"] = data.Map.ChipImage,
                },
                ["vars"] = varsSlice,
                ["common_self"] = commonSelf,
                ["string_count"] = data.StringVars.Count,
                ["strings_sha256"] = stringsHash,
            });
        }

        if (found == 0)
        {
            GD.Print("RETAIL_SAVE_BASELINE_SKIPPED: no local retail saves");
            return true;
        }
        if (found < 5)
        {
            GD.PrintErr($"RETAIL_SAVE_BASELINE_FAILED: expected at least 5 checkpoints, found {found}");
            return false;
        }

        var root = new JsonObject
        {
            ["schema"] = 1,
            ["source"] = "work/retail_backup/Save (local retail saves; not committed)",
            ["checkpoints"] = checkpoints,
        };
        string current = root.ToJsonString(new JsonSerializerOptions
        {
            WriteIndented = true,
            TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
        }).Replace("\r\n", "\n");

        if (!File.Exists(fixturePath))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(fixturePath)!);
            File.WriteAllText(fixturePath, current + "\n", new UTF8Encoding(false));
            GD.Print($"RETAIL_SAVE_BASELINE_BOOTSTRAPPED checkpoints={found}");
            return true;
        }

        string expected = File.ReadAllText(fixturePath, Encoding.UTF8).Replace("\r\n", "\n").TrimEnd();
        if (!string.Equals(current.TrimEnd(), expected, StringComparison.Ordinal))
        {
            GD.PrintErr(
                "RETAIL_SAVE_BASELINE_FAILED: imported checkpoint summary differs from tests/fixtures/retail_save_baseline.json");
            return false;
        }

        GD.Print($"RETAIL_SAVE_BASELINE_OK checkpoints={found}");
        return true;
    }
#pragma warning restore IL2026, IL3050

    private static bool TryValidation(string saveDir)
    {
        string sample = Path.Combine(saveDir, "SaveData01.sav");
        byte[] original = File.ReadAllBytes(sample);
        string temp = Path.Combine(Path.GetTempPath(), $"lwsmf_save_validation_{System.Environment.ProcessId}.tmp");

        byte[] badChecksum = (byte[])original.Clone();
        badChecksum[2] ^= 0xFF;
        File.WriteAllBytes(temp, badChecksum);
        try
        {
            var relaxed = LegacySaveImporter.ImportFile(temp, 1);
            if (relaxed.ChecksumOk)
            {
                GD.PrintErr("SAVE_IMPORT_VALIDATION_FAILED: tampered checksum reported ok");
                return false;
            }

            bool strictThrew = false;
            try { _ = LegacySaveImporter.ImportFile(temp, 1, true); }
            catch (InvalidDataException) { strictThrew = true; }
            if (!strictThrew)
            {
                GD.PrintErr("SAVE_IMPORT_VALIDATION_FAILED: strict import accepted bad checksum");
                return false;
            }
        }
        finally
        {
            File.Delete(temp);
        }

        byte[] badStart = (byte[])original.Clone();
        badStart[0x14] ^= 1;
        File.WriteAllBytes(temp, badStart);
        try
        {
            bool startThrew = false;
            try { _ = LegacySaveImporter.ImportFile(temp, 1); }
            catch (InvalidDataException) { startThrew = true; }
            if (!startThrew)
            {
                GD.PrintErr("SAVE_IMPORT_VALIDATION_FAILED: tampered start byte accepted");
                return false;
            }
        }
        finally
        {
            File.Delete(temp);
        }

        var warnings = new List<string>();
        var valid = new LegacySaveImporter.SaveReader(new byte[] { 4, 0, 0xE3, 0x81, 0x82, 0 }, 0, warnings);
        if (valid.ReadMemDataString(2, "name") != "あ" || warnings.Count != 0)
        {
            GD.PrintErr("SAVE_IMPORT_VALIDATION_FAILED: valid UTF-8 mis-decoded");
            return false;
        }

        var invalid = new LegacySaveImporter.SaveReader(new byte[] { 2, 0, 0xFF, 0xFE }, 0, warnings);
        string replaced = invalid.ReadMemDataString(2, "name");
        if (warnings.Count != 1 || replaced.Length == 0)
        {
            GD.PrintErr($"SAVE_IMPORT_VALIDATION_FAILED: invalid UTF-8 warnings={warnings.Count} text={replaced.Length}");
            return false;
        }

        var pictureWarnings = new List<string>();
        string pictureText = LegacySaveImporter.DecodePictureText(
            new byte[] { 0xFF, 0xFE, 0 }, pictureWarnings, "picture_test");
        if (!pictureText.Contains('\uFFFD') || pictureWarnings.Count != 1
            || !pictureWarnings[0].Contains("invalid UTF-8"))
        {
            GD.PrintErr($"SAVE_IMPORT_VALIDATION_FAILED: picture UTF-8 warnings={pictureWarnings.Count} text={pictureText.Length}");
            return false;
        }

        // Invalid UTF-8 lead byte must advance by 1 so following ASCII/control bytes survive.
        string preservedAscii = LegacySaveImporter.DecodePictureText(
            new byte[] { 0xFF, (byte)'A', 0 }, new List<string>(), "picture_step");
        if (preservedAscii != "\uFFFDA")
        {
            GD.PrintErr($"SAVE_IMPORT_VALIDATION_FAILED: invalid UTF-8 lead byte swallowed trailing char: '{preservedAscii}'");
            return false;
        }

        // A truncated multibyte lead must not swallow the next valid character.
        string truncatedLead = LegacySaveImporter.DecodePictureText(
            new byte[] { 0xE3, 0xE3, 0x81, 0x82, 0 }, new List<string>(), "picture_lead");
        if (truncatedLead != "\uFFFD\u3042")
        {
            GD.PrintErr($"SAVE_IMPORT_VALIDATION_FAILED: truncated multibyte lead swallowed next character: '{truncatedLead}'");
            return false;
        }

        // ReadBytes integer-overflow guard: Position + count overflow must throw InvalidDataException.
        var overflowReader = new LegacySaveImporter.SaveReader(new byte[16], 8);
        bool readBytesThrew = false;
        try { overflowReader.ReadBytes(int.MaxValue); }
        catch (InvalidDataException) { readBytesThrew = true; }
        if (!readBytesThrew)
        {
            GD.PrintErr("SAVE_IMPORT_VALIDATION_FAILED: ReadBytes accepted overflowing count");
            return false;
        }

        // Crafted .sav guards: map cell overflow, VariableDatabase fc/zero-field loop, unsafe picName, oversized file.
        byte[] BuildEncryptedSave(byte[] plainPayload)
        {
            byte[] buf = new byte[0x15 + plainPayload.Length];
            buf[0] = 7; buf[3] = 11; buf[9] = 13;
            buf[0x14] = 0x19;
            Array.Copy(plainPayload, 0, buf, 0x15, plainPayload.Length);
            byte sum = 0;
            for (int i = 0x14; i < buf.Length; i++) sum = unchecked((byte)(sum + buf[i]));
            buf[2] = sum;
            byte[] seeds = [buf[0], buf[3], buf[9]];
            int[] steps = [1, 2, 5];
            for (int pass = 0; pass < 3; pass++)
            {
                uint st = seeds[pass];
                for (int at = 0x14; at < buf.Length; at += steps[pass])
                {
                    st = unchecked(st * 214013u + 2531011u);
                    buf[at] ^= (byte)(((st >> 16) & 0x7FFFu) >> 12);
                }
            }
            return buf;
        }

        bool ExpectInvalidSav(byte[] plainPayload, string label)
        {
            string craftPath = Path.Combine(Path.GetTempPath(), $"lwsmf_craft_{Guid.NewGuid():N}.sav");
            try
            {
                File.WriteAllBytes(craftPath, BuildEncryptedSave(plainPayload));
                try
                {
                    _ = LegacySaveImporter.ImportFile(craftPath, 1);
                    GD.PrintErr($"SAVE_IMPORT_VALIDATION_FAILED: {label} was not rejected");
                    return false;
                }
                catch (InvalidDataException)
                {
                    return true;
                }
            }
            finally
            {
                if (File.Exists(craftPath)) File.Delete(craftPath);
            }
        }

        // Map dimension multiplication overflow: width=0xFFFFFFFF, height=0xFFFFFFFF, sentinel=0
        using (var ms = new MemoryStream())
        using (var bw = new BinaryWriter(ms))
        {
            bw.Write((ushort)0); // save_name len 0
            bw.Write((ushort)1); // version
            bw.Write(0u); bw.Write(0u); bw.Write(0u);
            bw.Write(uint.MaxValue); // mapWidth
            bw.Write(uint.MaxValue); // mapHeight
            bw.Write(0u); // sentinel != MaxValue
            if (!ExpectInvalidSav(ms.ToArray(), "map dimension overflow")) return false;
        }

        // Oversized file guard (> SaveCodec.MaxSaveBytes)
        string bigPath = Path.Combine(Path.GetTempPath(), $"lwsmf_big_{Guid.NewGuid():N}.sav");
        try
        {
            using (var fs = new FileStream(bigPath, FileMode.Create, System.IO.FileAccess.Write))
            {
                fs.SetLength(SaveCodec.MaxSaveBytes + 1);
            }
            bool bigThrew = false;
            try { _ = LegacySaveImporter.ImportFile(bigPath, 1); }
            catch (InvalidDataException) { bigThrew = true; }
            if (!bigThrew)
            {
                GD.PrintErr("SAVE_IMPORT_VALIDATION_FAILED: oversized save file was accepted");
                return false;
            }
        }
        finally
        {
            if (File.Exists(bigPath)) File.Delete(bigPath);
        }

        // VariableDatabase fc >= 0x80000000 and cfg.Length==0 with typeRowCount=0xFFFFFFFF:
        // build a minimal valid prefix up to VariableDatabase by splicing SavePart7 of a decrypted retail save?
        // Instead craft a minimal save stream with 0-count sections up to VariableDatabase.
        byte[] BuildSaveUpToVarDb(int unk, uint? fc, uint typeRowCount)
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms);
            bw.Write((ushort)0); bw.Write((ushort)1); // save_name + version
            bw.Write(0u); bw.Write(0u); bw.Write(0u);
            bw.Write(0u); bw.Write(0u); bw.Write(uint.MaxValue); // map sentinel
            bw.Write(0u); // chip_image
            for (int i = 0; i < 31; i++) bw.Write(0u);
            bw.Write(0u); // vars2Count
            bw.Write(0u); // objectCount
            for (int i = 0; i < 11; i++) bw.Write(0u);
            bw.Write(0u); // vars3Count
            // SavePart2
            bw.Write((byte)0); bw.Write((byte)0);
            for (int i = 0; i < 19; i++) bw.Write(0u);
            for (int i = 0; i < 3; i++) bw.Write((ushort)0);
            bw.Write(0u);
            for (int i = 0; i < 3; i++) bw.Write((ushort)0);
            for (int i = 0; i < 9; i++) bw.Write(0u);
            bw.Write((byte)0); bw.Write((ushort)0);
            bw.Write(0u); bw.Write(0u);
            for (int i = 0; i < 4; i++) bw.Write((ushort)0);
            for (int i = 0; i < 3; i++) bw.Write(0u);
            bw.Write((byte)0); bw.Write(0u); bw.Write(0u); bw.Write(0u);
            // block 100
            bw.Write(0u); bw.Write(0u); bw.Write((byte)0);
            bw.Write(0u); bw.Write(0u);
            for (int i = 0; i < 11; i++) bw.Write(0u);
            bw.Write((ushort)0);
            bw.Write((ushort)0); bw.Write((ushort)0);
            bw.Write(0u);
            for (int i = 0; i < 3; i++) bw.Write(0u);
            bw.Write((ushort)0); for (int i = 0; i < 3; i++) bw.Write(0u);
            bw.Write((ushort)0); for (int i = 0; i < 3; i++) bw.Write(0u);
            bw.Write((ushort)0); bw.Write((ushort)0); bw.Write((byte)0);
            bw.Write((byte)0);
            for (int i = 0; i < 3; i++) bw.Write((ushort)0);
            for (int i = 0; i < 9; i++) bw.Write(0u);
            for (int i = 0; i < 4; i++) bw.Write(0u);
            bw.Write((byte)0); bw.Write((byte)0);
            for (int i = 0; i < 32; i++) bw.Write(0u);
            bw.Write(0u); // readmemdata(4)
            bw.Write(0u); // mds2Count
            // SavePart3
            bw.Write(0u); bw.Write(0u); bw.Write(0u); bw.Write(0u); bw.Write(0u); bw.Write(0u);
            // SavePart4 (SkipObject)
            bw.Write(0u); bw.Write(0u); bw.Write(0u); bw.Write(0u); bw.Write((byte)0); bw.Write(0u);
            bw.Write((ushort)0);
            for (int i = 0; i < 4; i++) bw.Write((ushort)0);
            bw.Write((byte)0); bw.Write((byte)0);
            for (int s = 0; s < 2; s++) { for (int i = 0; i < 6; i++) bw.Write((byte)0); bw.Write(0u); }
            for (int i = 0; i < 6; i++) bw.Write((ushort)0);
            for (int i = 0; i < 3; i++) bw.Write((byte)0);
            bw.Write(0u);
            bw.Write((byte)0); bw.Write((byte)0);
            for (int i = 0; i < 8; i++) bw.Write(0u);
            bw.Write((ushort)0);
            bw.Write(0u); bw.Write((byte)0); bw.Write(0u); bw.Write(0u); bw.Write(0u); bw.Write(0u);
            bw.Write(0u); // p4Count
            bw.Write((byte)0); bw.Write((byte)0);
            bw.Write(0u); bw.Write(0u);
            // SavePart5
            bw.Write((ushort)0);
            // VariableDatabase
            bw.Write((byte)0);
            bw.Write(1u); // typeCount=1
            bw.Write(unk);
            if (fc.HasValue) bw.Write(fc.Value);
            bw.Write(typeRowCount);
            return ms.ToArray();
        }

        if (!ExpectInvalidSav(BuildSaveUpToVarDb(-1, 0x8000_0001u, 1u), "VariableDatabase fc > int.MaxValue")) return false;
        if (!ExpectInvalidSav(BuildSaveUpToVarDb(-1, 10_000u, 1u), "VariableDatabase fc > remaining")) return false;
        if (!ExpectInvalidSav(BuildSaveUpToVarDb(0, null, uint.MaxValue), "VariableDatabase zero-field infinite row loop")) return false;

        // Oversized mds1Count in SavePart3 must throw InvalidDataException before List<string> pre-allocation (no OOM).
        byte[] BuildSaveWithMds1Count(uint mds1Count)
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms);
            bw.Write((ushort)0); bw.Write((ushort)1);
            bw.Write(0u); bw.Write(0u); bw.Write(0u);
            bw.Write(0u); bw.Write(0u); bw.Write(uint.MaxValue);
            bw.Write(0u);
            for (int i = 0; i < 31; i++) bw.Write(0u);
            bw.Write(0u); bw.Write(0u);
            for (int i = 0; i < 11; i++) bw.Write(0u);
            bw.Write(0u);
            bw.Write((byte)0); bw.Write((byte)0);
            for (int i = 0; i < 19; i++) bw.Write(0u);
            for (int i = 0; i < 3; i++) bw.Write((ushort)0);
            bw.Write(0u);
            for (int i = 0; i < 3; i++) bw.Write((ushort)0);
            for (int i = 0; i < 9; i++) bw.Write(0u);
            bw.Write((byte)0); bw.Write((ushort)0);
            bw.Write(0u); bw.Write(0u);
            for (int i = 0; i < 4; i++) bw.Write((ushort)0);
            for (int i = 0; i < 3; i++) bw.Write(0u);
            bw.Write((byte)0); bw.Write(0u); bw.Write(0u); bw.Write(0u);
            bw.Write(0u); bw.Write(0u); bw.Write((byte)0);
            bw.Write(0u); bw.Write(0u);
            for (int i = 0; i < 11; i++) bw.Write(0u);
            bw.Write((ushort)0); bw.Write((ushort)0); bw.Write((ushort)0);
            bw.Write(0u);
            for (int i = 0; i < 3; i++) bw.Write(0u);
            bw.Write((ushort)0); for (int i = 0; i < 3; i++) bw.Write(0u);
            bw.Write((ushort)0); for (int i = 0; i < 3; i++) bw.Write(0u);
            bw.Write((ushort)0); bw.Write((ushort)0); bw.Write((byte)0);
            bw.Write((byte)0);
            for (int i = 0; i < 3; i++) bw.Write((ushort)0);
            for (int i = 0; i < 9; i++) bw.Write(0u);
            for (int i = 0; i < 4; i++) bw.Write(0u);
            bw.Write((byte)0); bw.Write((byte)0);
            for (int i = 0; i < 32; i++) bw.Write(0u);
            bw.Write(0u); bw.Write(0u);
            // SavePart3: var1=0, groupCount=0, rowCount=0, mds1Count=crafted
            bw.Write(0u); bw.Write(0u); bw.Write(0u);
            bw.Write(mds1Count);
            return ms.ToArray();
        }
        if (!ExpectInvalidSav(BuildSaveWithMds1Count(0x7FFF_FFFFu), "mds1Count int.MaxValue OOM guard")) return false;
        if (!ExpectInvalidSav(BuildSaveWithMds1Count((uint)(Variables.MaxSlots + 1)), "mds1Count > MaxSlots guard")) return false;
        string mds1CraftPath = Path.Combine(Path.GetTempPath(), $"lwsmf_mds1_{Guid.NewGuid():N}.sav");
        try
        {
            File.WriteAllBytes(mds1CraftPath, BuildEncryptedSave(BuildSaveWithMds1Count(0x7FFF_FFFFu)));
            if (LegacySaveImporter.ValidateFile(mds1CraftPath, out string mds1Err) || string.IsNullOrEmpty(mds1Err))
            {
                GD.PrintErr("SAVE_IMPORT_VALIDATION_FAILED: ValidateFile accepted oversized mds1Count");
                return false;
            }
        }
        finally
        {
            if (File.Exists(mds1CraftPath)) File.Delete(mds1CraftPath);
        }

        // Unsafe picName path traversal in SavePart5 (isText=0, picName="../evil.png")
        byte[] BuildSaveWithUnsafePicName(string picName)
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms);
            bw.Write((ushort)0); bw.Write((ushort)1);
            bw.Write(0u); bw.Write(0u); bw.Write(0u);
            bw.Write(0u); bw.Write(0u); bw.Write(uint.MaxValue);
            bw.Write(0u);
            for (int i = 0; i < 31; i++) bw.Write(0u);
            bw.Write(0u); bw.Write(0u);
            for (int i = 0; i < 11; i++) bw.Write(0u);
            bw.Write(0u);
            bw.Write((byte)0); bw.Write((byte)0);
            for (int i = 0; i < 19; i++) bw.Write(0u);
            for (int i = 0; i < 3; i++) bw.Write((ushort)0);
            bw.Write(0u);
            for (int i = 0; i < 3; i++) bw.Write((ushort)0);
            for (int i = 0; i < 9; i++) bw.Write(0u);
            bw.Write((byte)0); bw.Write((ushort)0);
            bw.Write(0u); bw.Write(0u);
            for (int i = 0; i < 4; i++) bw.Write((ushort)0);
            for (int i = 0; i < 3; i++) bw.Write(0u);
            bw.Write((byte)0); bw.Write(0u); bw.Write(0u); bw.Write(0u);
            bw.Write(0u); bw.Write(0u); bw.Write((byte)0);
            bw.Write(0u); bw.Write(0u);
            for (int i = 0; i < 11; i++) bw.Write(0u);
            bw.Write((ushort)0); bw.Write((ushort)0); bw.Write((ushort)0);
            bw.Write(0u);
            for (int i = 0; i < 3; i++) bw.Write(0u);
            bw.Write((ushort)0); for (int i = 0; i < 3; i++) bw.Write(0u);
            bw.Write((ushort)0); for (int i = 0; i < 3; i++) bw.Write(0u);
            bw.Write((ushort)0); bw.Write((ushort)0); bw.Write((byte)0);
            bw.Write((byte)0);
            for (int i = 0; i < 3; i++) bw.Write((ushort)0);
            for (int i = 0; i < 9; i++) bw.Write(0u);
            for (int i = 0; i < 4; i++) bw.Write(0u);
            bw.Write((byte)0); bw.Write((byte)0);
            for (int i = 0; i < 32; i++) bw.Write(0u);
            bw.Write(0u); bw.Write(0u);
            bw.Write(0u); bw.Write(0u); bw.Write(0u); bw.Write(0u); bw.Write(0u); bw.Write(0u);
            bw.Write(0u); bw.Write(0u); bw.Write(0u); bw.Write(0u); bw.Write((byte)0); bw.Write(0u);
            bw.Write((ushort)0);
            for (int i = 0; i < 4; i++) bw.Write((ushort)0);
            bw.Write((byte)0); bw.Write((byte)0);
            for (int s = 0; s < 2; s++) { for (int i = 0; i < 6; i++) bw.Write((byte)0); bw.Write(0u); }
            for (int i = 0; i < 6; i++) bw.Write((ushort)0);
            for (int i = 0; i < 3; i++) bw.Write((byte)0);
            bw.Write(0u); bw.Write((byte)0); bw.Write((byte)0);
            for (int i = 0; i < 8; i++) bw.Write(0u);
            bw.Write((ushort)0);
            bw.Write(0u); bw.Write((byte)0); bw.Write(0u); bw.Write(0u); bw.Write(0u); bw.Write(0u);
            bw.Write(0u); bw.Write((byte)0); bw.Write((byte)0); bw.Write(0u); bw.Write(0u);
            // SavePart5: 1 picture entry
            bw.Write((ushort)1);
            bw.Write(1u); // picId
            bw.Write((byte)0); bw.Write((byte)0);
            bw.Write((ushort)0); // anchor
            bw.Write((byte)0); // isText = 0
            bw.Write((byte)0); // isWin = 0
            byte[] nameBytes = System.Text.Encoding.UTF8.GetBytes(picName);
            bw.Write((ushort)nameBytes.Length);
            bw.Write(nameBytes);
            return ms.ToArray();
        }
        if (!ExpectInvalidSav(BuildSaveWithUnsafePicName("../evil.png"), "unsafe picName ..")) return false;
        if (!ExpectInvalidSav(BuildSaveWithUnsafePicName("/etc/passwd"), "unsafe rooted picName")) return false;
        if (!ExpectInvalidSav(BuildSaveWithUnsafePicName("bad\0.png"), "unsafe NUL picName")) return false;

        // Unsafe bgmPath1 in SavePart2 block 100 must be rejected via SaveCodec.IsSafeAssetPath.
        byte[] BuildSaveWithUnsafeBgm(string bgmPath)
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms);
            bw.Write((ushort)0); bw.Write((ushort)1);
            bw.Write(0u); bw.Write(0u); bw.Write(0u);
            bw.Write(0u); bw.Write(0u); bw.Write(uint.MaxValue);
            bw.Write(0u);
            for (int i = 0; i < 31; i++) bw.Write(0u);
            bw.Write(0u); bw.Write(0u);
            for (int i = 0; i < 11; i++) bw.Write(0u);
            bw.Write(0u);
            bw.Write((byte)0); bw.Write((byte)0);
            for (int i = 0; i < 19; i++) bw.Write(0u);
            for (int i = 0; i < 3; i++) bw.Write((ushort)0);
            bw.Write(0u);
            for (int i = 0; i < 3; i++) bw.Write((ushort)0);
            for (int i = 0; i < 9; i++) bw.Write(0u);
            bw.Write((byte)0); bw.Write((ushort)0);
            bw.Write(0u); bw.Write(0u);
            for (int i = 0; i < 4; i++) bw.Write((ushort)0);
            for (int i = 0; i < 3; i++) bw.Write(0u);
            bw.Write((byte)0); bw.Write(0u); bw.Write(0u); bw.Write(0u);
            // block 100 up to bgmPath1
            bw.Write(0u); bw.Write(0u); bw.Write((byte)0);
            bw.Write(0u); bw.Write(0u);
            for (int i = 0; i < 11; i++) bw.Write(0u);
            bw.Write((ushort)0);
            bw.Write((ushort)0); bw.Write((ushort)0);
            bw.Write(0u);
            for (int i = 0; i < 3; i++) bw.Write(0u);
            byte[] bgmBytes = System.Text.Encoding.UTF8.GetBytes(bgmPath);
            bw.Write((ushort)bgmBytes.Length);
            bw.Write(bgmBytes);
            return ms.ToArray();
        }
        if (!ExpectInvalidSav(BuildSaveWithUnsafeBgm("../evil.ogg"), "unsafe bgmPath1 ..")) return false;
        if (!ExpectInvalidSav(BuildSaveWithUnsafeBgm("bad\0.ogg"), "unsafe bgmPath1 NUL")) return false;

        // Crafted oversized vars2Count in SavePart1 must throw InvalidDataException cleanly.
        using (var ms = new MemoryStream())
        using (var bw = new BinaryWriter(ms))
        {
            bw.Write((ushort)0); bw.Write((ushort)1);
            bw.Write(0u); bw.Write(0u); bw.Write(0u);
            bw.Write(0u); bw.Write(0u); bw.Write(uint.MaxValue);
            bw.Write(0u);
            for (int i = 0; i < 31; i++) bw.Write(0u);
            bw.Write(0x7FFF_FFFFu); // vars2Count
            if (!ExpectInvalidSav(ms.ToArray(), "oversized vars2Count")) return false;
        }

        // ImportAll per-slot resilience, case-insensitive filename fallback, & atomic report write (UTF-8 no BOM)
        string batchDir = Path.Combine(Path.GetTempPath(), $"lwsmf_import_batch_{Guid.NewGuid():N}");
        Directory.CreateDirectory(batchDir);
        try
        {
            File.Copy(sample, Path.Combine(batchDir, "savedata01.sav"));
            File.WriteAllBytes(Path.Combine(batchDir, "SaveData02.sav"), new byte[] { 1, 2, 3 });
            string batchReport = Path.Combine(batchDir, "report.json");
            var batch = LegacySaveImporter.ImportAll(batchDir, batchReport);
            byte[] reportBytes = File.ReadAllBytes(batchReport);
            bool hasBom = reportBytes.Length >= 3 && reportBytes[0] == 0xEF && reportBytes[1] == 0xBB && reportBytes[2] == 0xBF;
            if (batch.Slots.Count != 1 || batch.Errors.Count != 1 || !File.Exists(batchReport) || File.Exists(batchReport + ".tmp") || hasBom)
            {
                GD.PrintErr($"SAVE_IMPORT_VALIDATION_FAILED: batch isolation slots={batch.Slots.Count} errors={batch.Errors.Count} hasBom={hasBom}");
                return false;
            }
        }
        finally
        {
            try { Directory.Delete(batchDir, true); } catch (IOException) { }
        }

        GD.Print("SAVE_IMPORT_VALIDATION_OK checksum=strict start=strict utf8=warn-once picture-utf8=warn-once");
        return true;
    }

    private bool TrySaveTransferApis(string rootDir, string saveDir)
    {
        var validState = new SaveState { MapId = 1005, MapFile = "SampleMapA.mps" };
        string validJson = SaveCodec.ToJson(validState);
        if (!GameSession.ValidateSaveJson(validJson, out string validErr) || validErr.Length != 0)
        {
            GD.PrintErr($"SAVE_TRANSFER_FAILED: valid JSON rejected: {validErr}");
            return false;
        }

        foreach (string bad in new[] { "", "{bad", "{}", "{\"schema\":\"lwsmf.other\",\"schema_version\":1}" })
        {
            if (GameSession.ValidateSaveJson(bad, out string badErr) || string.IsNullOrEmpty(badErr))
            {
                GD.PrintErr($"SAVE_TRANSFER_FAILED: malformed JSON accepted: {bad}");
                return false;
            }
        }

        string sampleSav = Path.Combine(saveDir, "SaveData01.sav");
        string dataPath = Path.GetFullPath(Path.Combine(rootDir, "..", "game_data", "programs.json"));
        string transferDir = Path.Combine(Path.GetTempPath(), $"lwsmf_transfer_{Guid.NewGuid():N}");
        Directory.CreateDirectory(transferDir);

        var controllerUi = new Godot.Control();
        AddChild(controllerUi);
        var controllerVm = new VmController { Name = "TransferCtrlVm" };
        AddChild(controllerVm);
        controllerVm.LoadPrograms(dataPath);
        var controller = new GameSessionController();
        AddChild(controller);

        try
        {
            string slot1Path = Path.Combine(transferDir, "save_01.json");
            var harness = new SessionHarness(this, dataPath, slot1Path);
            if (!harness.RunToBedroom(4000))
            {
                GD.PrintErr($"SAVE_TRANSFER_FAILED: could not reach bedroom ({harness.Session.Phase})");
                return false;
            }

            harness.Vm.Vm.Vars.Set(500, 12345);
            int beforeFrames = harness.Session.Frames;
            string beforePhase = harness.Session.Phase;
            int beforeMapId = harness.Session.MapData?.Id ?? -1;

            if (!harness.Session.ImportRetailSaveToSlot(sampleSav, 2, out string importErr) || importErr.Length != 0)
            {
                GD.PrintErr($"SAVE_TRANSFER_FAILED: ImportRetailSaveToSlot failed: {importErr}");
                return false;
            }
            if (harness.Session.LastSaveAudit == null
                || harness.Session.LastSaveAudit.SourceKind != SaveAuditSource.RetailImport)
            {
                GD.PrintErr($"SAVE_TRANSFER_FAILED: ImportRetailSaveToSlot must record RetailImport SaveAudit (got {harness.Session.LastSaveAudit?.SourceKind})");
                return false;
            }

            if (harness.Session.Phase != beforePhase
                || harness.Session.Frames != beforeFrames
                || (harness.Session.MapData?.Id ?? -1) != beforeMapId
                || harness.Vm.Vm.Vars.Get(500) != 12345)
            {
                GD.PrintErr("SAVE_TRANSFER_FAILED: ImportRetailSaveToSlot mutated active live session");
                return false;
            }

            string slot2Path = Path.Combine(transferDir, "save_02.json");
            if (!File.Exists(slot2Path))
            {
                GD.PrintErr("SAVE_TRANSFER_FAILED: save_02.json was not written");
                return false;
            }

            SaveState? imported = SaveCodec.Read(slot2Path);
            if (imported == null || imported.Vars.Count != WolfIds.VarPollMax || imported.PlayFrames <= 0
                || imported.MapId != 1005 || imported.CommonSelf.Count == 0
                || !imported.MapEvents.Exists(e => e.Id == 0 && !e.Runs)
                || !imported.Pictures.Exists(p => p.Number < 0))
            {
                GD.PrintErr("SAVE_TRANSFER_FAILED: imported save_02.json missing expected state");
                return false;
            }
            var rawSlot = LegacySaveImporter.ImportFile(sampleSav, 1);
            if (rawSlot.Recovered.DatabaseCells.Count > 0)
            {
                if (imported.DbOverlays == null || imported.DbOverlays.Nums.Count == 0
                    || imported.DbOverlays.Nums.Count >= rawSlot.Recovered.DatabaseCells.Count)
                {
                    GD.PrintErr($"SAVE_TRANSFER_FAILED: expected sparse diffed DbOverlays (0 < n < {rawSlot.Recovered.DatabaseCells.Count}), got {imported.DbOverlays?.Nums.Count ?? 0}");
                    return false;
                }
                // Spot-check that sparse DbOverlays still reproduces every cell value via ReadWithOverlay.
                if (harness.Vm.DatabaseStore != null)
                {
                    var idx = GameDatabase.OverlayIndex.Build(imported.DbOverlays);
                    foreach (var cell in rawSlot.Recovered.DatabaseCells)
                    {
                        var readVal = harness.Vm.DatabaseStore.ReadWithOverlayIndex(new DbOp
                        {
                            Container = DbContainer.CData,
                            Direction = DbDirection.Read,
                            DbType = cell.Type,
                            DataId = cell.Row,
                            ItemId = cell.Column
                        }, idx);
                        if (readVal == null || readVal.IsString || readVal.Num != cell.Value)
                        {
                            GD.PrintErr($"SAVE_TRANSFER_FAILED: sparse overlay mismatch at [{cell.Type}:{cell.Row}:{cell.Column}] expected {cell.Value}, got {readVal?.Num}");
                            return false;
                        }
                    }
                }
                if (!string.IsNullOrEmpty(harness.Session.LastImportNotice))
                {
                    GD.PrintErr($"SAVE_TRANSFER_FAILED: unexpected LastImportNotice when DbOverlays persisted: {harness.Session.LastImportNotice}");
                    return false;
                }
            }

            if (harness.Session.ImportRetailSaveToSlot(sampleSav, 0, out string badSlotErr) || string.IsNullOrEmpty(badSlotErr))
            {
                GD.PrintErr("SAVE_TRANSFER_FAILED: slot 0 should be rejected");
                return false;
            }
            if (harness.Session.ImportRetailSaveToSlot(sampleSav, 100, out string highSlotErr) || string.IsNullOrEmpty(highSlotErr))
            {
                GD.PrintErr("SAVE_TRANSFER_FAILED: slot 100 should be rejected");
                return false;
            }

            controller.Setup(controllerVm, controllerUi, slot1Path);
            if (controller.ValidateSaveJson(validJson) != "")
            {
                GD.PrintErr("SAVE_TRANSFER_FAILED: controller.ValidateSaveJson rejected valid JSON");
                return false;
            }
            if (string.IsNullOrEmpty(controller.ValidateSaveJson("{bad")))
            {
                GD.PrintErr("SAVE_TRANSFER_FAILED: controller.ValidateSaveJson accepted malformed JSON");
                return false;
            }
            if (controller.GetLastSaveAuditSummary() != "none")
            {
                GD.PrintErr($"SAVE_TRANSFER_FAILED: fresh controller GetLastSaveAuditSummary expected 'none', got '{controller.GetLastSaveAuditSummary()}'");
                return false;
            }
            if (!controller.ImportRetailSaveToSlot(sampleSav, 3) || controller.LastError.Length != 0)
            {
                GD.PrintErr($"SAVE_TRANSFER_FAILED: controller.ImportRetailSaveToSlot failed: {controller.LastError}");
                return false;
            }
            string ctrlAuditSummary = controller.GetLastSaveAuditSummary();
            if (!ctrlAuditSummary.StartsWith("source=RetailImport", StringComparison.Ordinal))
            {
                GD.PrintErr($"SAVE_TRANSFER_FAILED: controller GetLastSaveAuditSummary mismatch: '{ctrlAuditSummary}'");
                return false;
            }
            if (!File.Exists(Path.Combine(transferDir, "save_03.json")))
            {
                GD.PrintErr("SAVE_TRANSFER_FAILED: save_03.json was not written by controller");
                return false;
            }
            if (controller.ImportRetailSaveToSlot(Path.Combine(transferDir, "missing.sav"), 4) || string.IsNullOrEmpty(controller.LastError))
            {
                GD.PrintErr("SAVE_TRANSFER_FAILED: missing .sav should fail and populate LastError");
                return false;
            }

            if (!harness.Session.LoadGameFrom(slot2Path) || harness.Session.Phase != "bedroom")
            {
                GD.PrintErr("SAVE_TRANSFER_FAILED: imported save_02.json failed to load into live session");
                return false;
            }

            harness.Session.ShowMessage("stale", 0);
            harness.Session.ShowChoices(new[] { "stale" });
            if (!harness.Session.LoadRetailSave(sampleSav, 0)
                || !harness.Session.ChoiceAllowsCancel
                || harness.Session.MessageOpen || harness.Session.HasChoices
                || harness.View.HasMessage || harness.View.HasChoices)
            {
                GD.PrintErr("SAVE_TRANSFER_FAILED: LoadRetailSave did not clear stale choice/popup state");
                return false;
            }
            if (harness.Session.LastSaveAudit == null
                || harness.Session.LastSaveAudit.SourceKind != SaveAuditSource.RetailImport)
            {
                GD.PrintErr($"SAVE_TRANSFER_FAILED: LoadRetailSave must populate RetailImport SaveAudit (got {harness.Session.LastSaveAudit?.SourceKind})");
                return false;
            }
        }
        finally
        {
            controller.QueueFree();
            controllerVm.QueueFree();
            controllerUi.QueueFree();
            try { Directory.Delete(transferDir, true); } catch (IOException) { }
        }

        GD.Print("SAVE_TRANSFER_API_OK");
        return true;
    }

    private bool TryRetailExportRoundtrip(string rootDir, string saveDir)
    {
        // 1. Shift-JIS (raw[6] != 0x55) decoding verification in SaveReader & DecodePictureText.
        System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
        var sjis = System.Text.Encoding.GetEncoding(932);
        byte[] sjisBytes = sjis.GetBytes("妹相随");
        byte[] memBuf = new byte[2 + sjisBytes.Length + 1];
        memBuf[0] = (byte)(sjisBytes.Length + 1);
        memBuf[1] = 0;
        Array.Copy(sjisBytes, 0, memBuf, 2, sjisBytes.Length);
        var sjisWarnings = new List<string>();
        var sjisReader = new LegacySaveImporter.SaveReader(memBuf, 0, sjisWarnings, isUtf8: false);
        string decodedSjis = sjisReader.ReadMemDataString(2, "sjis_test");
        if (decodedSjis != "妹相随" || sjisWarnings.Count != 0)
        {
            GD.PrintErr($"RETAIL_EXPORT_FAILED: Shift-JIS decode mismatch got '{decodedSjis}' warnings={sjisWarnings.Count}");
            return false;
        }

        // 2. EncodePictureText <-> DecodePictureText roundtrip for \E, \f[n], \c[n].
        string styled = "\\E\\c[1]周六\\c[0] \\f[24]大字";
        byte[] encodedText = LegacySaveExporter.EncodePictureText(styled);
        string decodedText = LegacySaveImporter.DecodePictureText(encodedText);
        if (decodedText != styled)
        {
            GD.PrintErr($"RETAIL_EXPORT_FAILED: picture text roundtrip mismatch want='{styled}' got='{decodedText}'");
            return false;
        }

        // 3. Full SaveState -> LegacySaveExporter -> LegacySaveImporter roundtrip (Vars, CommonSelf, Pictures, DbOverlays, Audio, PlayFrames, ChoiceAnchor).
        string tempDir = Path.Combine(Path.GetTempPath(), $"lwsmf_retail_rt_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string dataPath = Path.GetFullPath(Path.Combine(rootDir, "..", "game_data", "programs.json"));
        try
        {
            var state = new SaveState
            {
                PlayFrames = 123480,
                MapId = 1005,
                MapFile = "SampleMapA.mps",
                Vars = new List<int>(new int[800]),
                StrVars = ["周六", "", "save/system.sav"],
                SysVars = [0, 0, 0, 480, 260, 0, 0, 0, 20],
                SelfVars =
                [
                    new EventSelfVars
                    {
                        Id = 3,
                        NumMap = new Dictionary<int, int> { [100] = 1, [104] = 99 }
                    },
                    new EventSelfVars
                    {
                        Id = 12,
                        NumMap = new Dictionary<int, int> { [112] = -7 }
                    }
                ],
                CommonSelf =
                [
                    new EventSelfVars
                    {
                        Id = 12,
                        NumMap = new Dictionary<int, int> { [600] = 777, [604] = -42 },
                        StrMap = new Dictionary<int, string> { [605] = "你好世界", [609] = "tail" }
                    }
                ],
                Pictures =
                [
                    new SavedPicture
                    {
                        Number = 50,
                        Kind = 0,
                        File = "cg/bg_01.png",
                        Anchor = 1,
                        Args = [0, 2, 2, 3, 200, 100, 200, 100, 0, 0, 0x0200_0000, 0, 0, 50, 25, 140, 75],
                        Flags = new Dictionary<string, int> { ["blend"] = 1, ["scale_mode"] = 3 }
                    },
                    new SavedPicture { Number = 51, Kind = 2, Text = styled, Anchor = 0, Args = [0, 320, 64, 1, 255, 20, 30, 100, 0] },
                    new SavedPicture { Number = 12050, Kind = 0, File = "SystemFile/WindowBase.png", Anchor = 0, Args = [0, 1, 1, 1, 255, 0, 0, 100, 0] }
                ],
                Audio =
                [
                    new SavedAudio { Channel = 0, File = "BGM/test.ogg", Volume = 80, Loop = true, Tempo = 105 },
                    new SavedAudio { Channel = 1, File = "BGM/rain.ogg", Volume = 40, Loop = true, Tempo = 95 }
                ],
                DbOverlays = new SavedDbOverlays
                {
                    Nums = [new SavedDbNumCell { Container = (int)DbContainer.CData, Type = 2, Row = 1, Column = 0, Value = 9876 }],
                    Texts = [new SavedDbTextCell { Container = (int)DbContainer.CData, Type = 2, Row = 1, Column = 1, Value = "自定义名称" }]
                }
            };
            state.Vars[0] = 3;
            state.Vars[160] = 25;
            state.Vars[531] = 4;
            state.Vars[550] = 22;
            state.Vars[799] = -99;

            string savPath = Path.Combine(tempDir, "SaveData01.sav");
            byte[] encoded = LegacySaveExporter.ExportSaveState(state, null, "Roundtrip Test");
            LegacySaveExporter.WriteAtomic(savPath, encoded);

            if (!GameSession.ValidateRetailSave(savPath, out string valErr))
            {
                GD.PrintErr($"RETAIL_EXPORT_FAILED: exported .sav failed ValidateRetailSave: {valErr}");
                return false;
            }
            var parsed = LegacySaveImporter.ImportFile(savPath, 1, rejectBadChecksum: true);
            var rec = parsed.Recovered;
            if (!parsed.ChecksumOk
                || rec.PlayTime.Frames != 123480
                || rec.PlayTime.Seconds != 2058
                || rec.PlayTime.Formatted != "00:34:18"
                || rec.ChoiceAnchor[0] != 480 || rec.ChoiceAnchor[1] != 260
                || rec.SysVars.Length < 9 || rec.SysVars[8] != 20
                || rec.StringVars.Count != LegacySaveExporter.RetailStrVarCount || rec.StringVars[0] != "周六" || rec.StringVars[2] != "save/system.sav"
                || rec.Variables["0"] != 3 || rec.Variables["160"] != 25 || rec.Variables["550"] != 22 || rec.Variables["799"] != -99
                || rec.CommonSelfNumbers[12][0] != 777 || rec.CommonSelfNumbers[12][4] != -42
                || rec.CommonSelfStrings[12][0] != "你好世界" || rec.CommonSelfStrings[12][4] != "tail"
                || !rec.MapEventSelfVars.TryGetValue(1, out var map1Self)
                || !map1Self.TryGetValue(3, out var ev3Self) || ev3Self.Length < 5 || ev3Self[0] != 1 || ev3Self[4] != 99
                || !map1Self.TryGetValue(12, out var ev12Self) || ev12Self.Length < 13 || ev12Self[12] != -7
                || rec.PictureStates.Count != 2
                || rec.PictureStates[0].File != "cg/bg_01.png"
                || rec.PictureStates[0].Args.Count < 17 || rec.PictureStates[0].Args[3] != 3 || rec.PictureStates[0].Args[16] != 75
                || (rec.PictureStates[0].Args[10] & 0x0200_0000) == 0
                || rec.PictureStates[0].Args[13] != 50
                || rec.PictureStates[0].Args[14] != 25
                || rec.PictureStates[0].Args[15] != 140
                || !(rec.PictureStates[0].Flags is { } p0Flags
                    && p0Flags.TryGetValue("blend", out int p0Blend) && p0Blend == 1
                    && p0Flags.TryGetValue("scale_mode", out int p0ScaleMode) && p0ScaleMode == 3)
                || rec.PictureStates[1].Text != styled || rec.PictureStates[1].Args.Count != 9
                || rec.BgmFile != "BGM/test.ogg" || rec.BgmVolume != 80 || rec.BgmTempo != 105
                || rec.BgsFile != "BGM/rain.ogg" || rec.BgsVolume != 40 || rec.BgsTempo != 95
                || !rec.DatabaseCells.Exists(c => c.Type == 2 && c.Row == 1 && c.Column == 0 && c.Value == 9876)
                || !rec.DatabaseTextCells.Exists(c => c.Type == 2 && c.Row == 1 && c.Column == 1 && c.Value == "自定义名称"))
            {
                GD.PrintErr("RETAIL_EXPORT_FAILED: SaveState -> .sav -> ImportFile roundtrip data mismatch");
                return false;
            }

            state.PlayFrames = 18540L * 60L;
            byte[] fiveNineBytes = LegacySaveExporter.ExportSaveState(state, null, "Playtime 5:09");
            var fiveNinePlayTime = LegacySaveImporter
                .ImportBytes(fiveNineBytes, 9, rejectBadChecksum: true, "SaveData09.sav")
                .Recovered.PlayTime;
            if (fiveNinePlayTime.Seconds != 18540
                || fiveNinePlayTime.Frames != 18540U * 60U
                || fiveNinePlayTime.Formatted != "05:09:00")
            {
                GD.PrintErr($"RETAIL_EXPORT_FAILED: 18540-second playtime mismatch (seconds={fiveNinePlayTime.Seconds}, frames={fiveNinePlayTime.Frames}, formatted={fiveNinePlayTime.Formatted})");
                return false;
            }

            // 4. Session ImportRetailSystemSave + ImportRetailSaveToSlot System.json sync + ExportAllToRetailSavDir.
            string slot1Path = Path.Combine(tempDir, "saves", "save_01.json");
            Directory.CreateDirectory(Path.GetDirectoryName(slot1Path)!);
            var harness = new SessionHarness(this, dataPath, slot1Path);

            string retailSysSav = Path.Combine(saveDir, "System.sav");
            if (File.Exists(retailSysSav))
            {
                if (!harness.Session.ImportRetailSystemSave(retailSysSav, out string sysErr))
                {
                    GD.PrintErr($"RETAIL_EXPORT_FAILED: ImportRetailSystemSave failed on retail System.sav: {sysErr}");
                    return false;
                }
                if (!harness.Session.ImportRetailSystemSaveTo(retailSysSav, "system2.sav", out string sys2Err)
                    || !File.Exists(Path.Combine(Path.GetDirectoryName(slot1Path)!, "system2.json")))
                {
                    GD.PrintErr($"RETAIL_EXPORT_FAILED: ImportRetailSystemSaveTo(system2.sav) failed: {sys2Err}");
                    return false;
                }
            }

            if (!harness.Session.ImportRetailSaveToSlot(savPath, 4, out string slotErr))
            {
                GD.PrintErr($"RETAIL_EXPORT_FAILED: ImportRetailSaveToSlot failed on exported .sav: {slotErr}");
                return false;
            }
            string sysJsonPath = Path.Combine(Path.GetDirectoryName(slot1Path)!, "System.json");
            SaveState? sysAfter = SaveCodec.Read(sysJsonPath);
            if (sysAfter == null || sysAfter.Vars.Count <= 626
                || sysAfter.Vars[0] != 4 || sysAfter.Vars[546] != 4 || sysAfter.Vars[626] != 4
                || sysAfter.Vars[550] < 22)
            {
                GD.PrintErr("RETAIL_EXPORT_FAILED: ImportRetailSaveToSlot did not sync System.json slot markers & NG+ var550");
                return false;
            }
            // Verify MapEventSelfVars survive .sav -> JSON -> .sav -> JSON roundtrip.
            string reExportSav = Path.Combine(tempDir, "SaveData04_rt.sav");
            string reImpErr = "";
            if (!harness.Session.ExportSlotToRetailSav(4, reExportSav, out string reExpErr)
                || !harness.Session.ImportRetailSaveToSlot(reExportSav, 5, out reImpErr))
            {
                GD.PrintErr($"RETAIL_EXPORT_FAILED: SelfVars roundtrip export/import failed: {reExpErr} / {reImpErr}");
                return false;
            }
            SaveState? slot5State = SaveCodec.Read(harness.Session.SlotSavePath(5));
            EventSelfVars? rtEv3 = slot5State?.SelfVars.Find(s => s.Id == 3);
            EventSelfVars? rtEv12 = slot5State?.SelfVars.Find(s => s.Id == 12);
            if (rtEv3?.NumMap == null || rtEv3.NumMap.GetValueOrDefault(100) != 1 || rtEv3.NumMap.GetValueOrDefault(104) != 99
                || rtEv12?.NumMap == null || rtEv12.NumMap.GetValueOrDefault(112) != -7)
            {
                GD.PrintErr("RETAIL_EXPORT_FAILED: MapEventSelfVars lost across .sav -> JSON -> .sav -> JSON roundtrip");
                return false;
            }

            // ImportRetailSystemSaveTo must validate before writing (PlayFrames > int.MaxValue must fail cleanly).
            var invalidSysState = new SaveState
            {
                PlayFrames = ((long)int.MaxValue / 60L + 1L) * 60L
            };
            string badSysSavPath = Path.Combine(tempDir, "bad_system.sav");
            LegacySaveExporter.WriteAtomic(badSysSavPath, LegacySaveExporter.ExportSystemState(invalidSysState, "Bad Sys"));
            string badSysTargetDir = Path.Combine(tempDir, "bad_sys_target");
            Directory.CreateDirectory(badSysTargetDir);
            var badSysHarness = new SessionHarness(this, dataPath, Path.Combine(badSysTargetDir, "save_01.json"));
            if (badSysHarness.Session.ImportRetailSystemSaveTo(badSysSavPath, "System.sav", out string badSysErr)
                || string.IsNullOrEmpty(badSysErr)
                || File.Exists(Path.Combine(badSysTargetDir, "System.json")))
            {
                GD.PrintErr("RETAIL_EXPORT_FAILED: ImportRetailSystemSaveTo wrote unvalidated System.json");
                return false;
            }

            // ImportRetailSaveToSlot must sanitize transient UI pictures and leaked toilet eye before MaxPictures truncation.
            byte[] BuildSavWithTransientAnd256ScenePics()
            {
                using var ms = new MemoryStream();
                using var bw = new BinaryWriter(ms);
                byte[] header = new byte[0x14];
                header[0] = 0x3A; header[3] = 0x71; header[6] = 0x55; header[9] = 0xC5;
                bw.Write(header);
                bw.Write((byte)0x19);
                bw.Write((ushort)1); bw.Write((byte)0); // save_name
                bw.Write((ushort)0x008C);
                // SavePart1
                bw.Write(1u); bw.Write(0u); bw.Write(0u);
                bw.Write(64u); bw.Write(36u); bw.Write(uint.MaxValue);
                bw.Write(0u);
                for (int i = 0; i < 31; i++) bw.Write(0u);
                bw.Write(0u); bw.Write(0u);
                for (int i = 0; i < 11; i++) bw.Write(0u);
                bw.Write(0u);
                // SavePart2
                bw.Write((byte)0); bw.Write((byte)0);
                for (int i = 0; i < 19; i++) bw.Write(0u);
                for (int i = 0; i < 3; i++) bw.Write((ushort)0);
                bw.Write(0u);
                for (int i = 0; i < 3; i++) bw.Write((ushort)0);
                for (int i = 0; i < 9; i++) bw.Write(0u);
                bw.Write((byte)0); bw.Write((ushort)0);
                bw.Write(0u); bw.Write(0u);
                for (int i = 0; i < 4; i++) bw.Write((ushort)0);
                for (int i = 0; i < 3; i++) bw.Write(0u);
                bw.Write((byte)0); bw.Write(0u); bw.Write(0u); bw.Write(0u);
                bw.Write(0u); bw.Write(0u); bw.Write((byte)0);
                bw.Write(0u); bw.Write(0u);
                for (int i = 0; i < 11; i++) bw.Write(0u);
                bw.Write((ushort)0); bw.Write((ushort)0); bw.Write((ushort)0);
                bw.Write(0u);
                for (int i = 0; i < 3; i++) bw.Write(0u);
                bw.Write((ushort)0); for (int i = 0; i < 3; i++) bw.Write(0u);
                bw.Write((ushort)0); for (int i = 0; i < 3; i++) bw.Write(0u);
                bw.Write((ushort)0); bw.Write((ushort)0); bw.Write((byte)0);
                bw.Write((byte)0);
                for (int i = 0; i < 3; i++) bw.Write((ushort)0);
                for (int i = 0; i < 9; i++) bw.Write(0u);
                for (int i = 0; i < 4; i++) bw.Write(0u);
                bw.Write((byte)0); bw.Write((byte)0);
                for (int i = 0; i < 32; i++) bw.Write(0u);
                bw.Write(0u); bw.Write(0u);
                // SavePart3
                bw.Write(0u); bw.Write(0u); bw.Write(0u); bw.Write(0u); bw.Write(0u); bw.Write(0u);
                // SavePart4
                bw.Write(0u); bw.Write(0u); bw.Write(0u); bw.Write(0u); bw.Write((byte)0); bw.Write(0u);
                bw.Write((ushort)0);
                for (int i = 0; i < 4; i++) bw.Write((ushort)0);
                bw.Write((byte)0); bw.Write((byte)0);
                for (int s = 0; s < 2; s++) { for (int i = 0; i < 6; i++) bw.Write((byte)0); bw.Write(0u); }
                for (int i = 0; i < 6; i++) bw.Write((ushort)0);
                for (int i = 0; i < 3; i++) bw.Write((byte)0);
                bw.Write(0u); bw.Write((byte)0); bw.Write((byte)0);
                for (int i = 0; i < 8; i++) bw.Write(0u);
                bw.Write((ushort)0);
                bw.Write(0u); bw.Write((byte)0); bw.Write(0u); bw.Write(0u); bw.Write(0u); bw.Write(0u);
                bw.Write(0u); bw.Write((byte)0); bw.Write((byte)0); bw.Write(0u); bw.Write(0u);
                // SavePart5: 10 transient UI (15000..15009) + 1 leaked toilet eye (-6) + 256 scene pictures (1..256)
                int totalPics = 10 + 1 + SaveCodec.MaxPictures;
                bw.Write((ushort)totalPics);
                void WritePicEntry(int picNum, string file)
                {
                    bw.Write(unchecked((uint)picNum));
                    bw.Write((byte)0); bw.Write((byte)0);
                    bw.Write((ushort)0);
                    bw.Write((byte)0); bw.Write((byte)0);
                    byte[] name = System.Text.Encoding.UTF8.GetBytes(file + "\0");
                    bw.Write((ushort)name.Length);
                    bw.Write(name);
                    for (int k = 0; k < 36; k++) bw.Write(0);
                    bw.Write((byte)0); bw.Write((byte)0); bw.Write((byte)0);
                    for (int k = 0; k < 66; k++) bw.Write(0u);
                }
                for (int i = 0; i < 10; i++) WritePicEntry(15000 + i, "SystemFile/WindowBase.png");
                WritePicEntry(-6, "DLC_data/dlc_imouto01_eye.png");
                for (int i = 1; i <= SaveCodec.MaxPictures; i++) WritePicEntry(i, "cg/bg_01.png");
                // VariableDatabase + SavePart7 + EndByte
                bw.Write((byte)0x6F); bw.Write(0u);
                bw.Write((byte)0); bw.Write((byte)0x19);
                bw.Flush();
                byte[] plain = ms.ToArray();
                byte sum = 0;
                for (int i = 0x14; i < plain.Length; i++) sum = unchecked((byte)(sum + plain[i]));
                plain[2] = sum;
                return LegacySaveImporter.Decrypt(plain);
            }
            string picOrderSav = Path.Combine(tempDir, "pic_order.sav");
            LegacySaveExporter.WriteAtomic(picOrderSav, BuildSavWithTransientAnd256ScenePics());
            if (!harness.Session.ImportRetailSaveToSlot(picOrderSav, 6, out string picOrderErr))
            {
                GD.PrintErr($"RETAIL_EXPORT_FAILED: ImportRetailSaveToSlot failed on transient+256 scene pics: {picOrderErr}");
                return false;
            }
            SaveState? slot6State = SaveCodec.Read(harness.Session.SlotSavePath(6));
            if (slot6State == null
                || slot6State.Pictures.Count != SaveCodec.MaxPictures
                || !slot6State.Pictures.Exists(p => p.Number == SaveCodec.MaxPictures)
                || slot6State.Pictures.Exists(p => p.Number == -6 || SaveMigrator.IsTransientUiPicture(p.Number)))
            {
                GD.PrintErr($"RETAIL_EXPORT_FAILED: transient pictures crowded out scene pictures (count={slot6State?.Pictures.Count ?? -1})");
                return false;
            }

            string outDir = Path.Combine(tempDir, "exported");
            if (!harness.Session.ExportAllToRetailSavDir(outDir, true, out int expCount, out string expErr)
                || expCount < 2
                || !File.Exists(Path.Combine(outDir, "SaveData04.sav"))
                || !File.Exists(Path.Combine(outDir, "System.sav"))
                || (File.Exists(Path.Combine(Path.GetDirectoryName(slot1Path)!, "system2.json"))
                    && !File.Exists(Path.Combine(outDir, "system2.sav"))))
            {
                GD.PrintErr($"RETAIL_EXPORT_FAILED: ExportAllToRetailSavDir failed count={expCount} err={expErr}");
                return false;
            }
            bool okSav = GameSession.ValidateRetailSave(Path.Combine(outDir, "SaveData04.sav"), out string e1);
            bool okSys = GameSession.ValidateRetailSave(Path.Combine(outDir, "System.sav"), out string e2);
            if (!okSav || !okSys)
            {
                GD.PrintErr($"RETAIL_EXPORT_FAILED: batch exported .sav failed validation: {e1} / {e2}");
                return false;
            }

            // 5. Retail H-scene save regression: picture RGB tone restore, steady face state without
            // 1-frame intermediate flicker on chained CE333 calls, and H-scene motion CE auto-resume.
            string hSave08 = Path.Combine(saveDir, "SaveData08.sav");
            if (File.Exists(hSave08))
            {
                var imp08 = LegacySaveImporter.ImportFile(hSave08, 8);
                var pic1992 = imp08.Recovered.PictureStates.Find(p => p.Number == 1992);
                var pic1994 = imp08.Recovered.PictureStates.Find(p => p.Number == 1994);
                if (pic1992 == null || pic1992.Args.Count < 16 || (pic1992.Args[10] & 0x0200_0000) == 0
                    || pic1992.Args[13] != 50 || pic1992.Args[14] != 50 || pic1992.Args[15] != 50
                    || pic1994 == null || pic1994.Args.Count < 16 || (pic1994.Args[10] & 0x0200_0000) == 0
                    || pic1994.Args[13] != 25 || pic1994.Args[14] != 25 || pic1994.Args[15] != 25)
                {
                    string d1992 = pic1992 == null ? "null" : string.Join(",", pic1992.Args);
                    string d1994 = pic1994 == null ? "null" : string.Join(",", pic1994.Args);
                    GD.PrintErr($"RETAIL_EXPORT_FAILED: SaveData08 H-scene gauge track/frame tone mismatch: 1992=[{d1992}] 1994=[{d1994}]");
                    return false;
                }

                string hSlotPath = Path.Combine(tempDir, "hscene_saves", "save_01.json");
                Directory.CreateDirectory(Path.GetDirectoryName(hSlotPath)!);
                var hHarness = new SessionHarness(this, dataPath, hSlotPath);
                hHarness.Session.SetLiveInputMode(scripted: false);
                if (!hHarness.Session.LoadRetailSave(hSave08, 0))
                {
                    GD.PrintErr("RETAIL_EXPORT_FAILED: LoadRetailSave failed on SaveData08.sav");
                    return false;
                }
                int expectedFaceState = hHarness.Vm.Vm.Vars.Get(241);
                for (int f = 0; f < 80; f++)
                {
                    hHarness.Session.AdvanceFrame();
                    int actualFaceState = hHarness.Vm.Vm.Vars.Get(241);
                    if (actualFaceState != expectedFaceState)
                    {
                        GD.PrintErr($"RETAIL_EXPORT_FAILED: SaveData08 face state var[241] flickered on frame {f}: expected {expectedFaceState}, got {actualFaceState}");
                        return false;
                    }
                }
                if (hHarness.Session.AutoEventStarts(334) < 1)
                {
                    GD.PrintErr("RETAIL_EXPORT_FAILED: SaveData08 did not auto-resume CE334 blink painter");
                    return false;
                }
            }

            string hSave12 = Path.Combine(saveDir, "SaveData12.sav");
            if (File.Exists(hSave12))
            {
                string hSlot12 = Path.Combine(tempDir, "hscene_saves12", "save_01.json");
                Directory.CreateDirectory(Path.GetDirectoryName(hSlot12)!);
                var hHarness12 = new SessionHarness(this, dataPath, hSlot12);
                hHarness12.Session.SetLiveInputMode(scripted: false);
                if (!hHarness12.Session.LoadRetailSave(hSave12, 0))
                {
                    GD.PrintErr("RETAIL_EXPORT_FAILED: LoadRetailSave failed on SaveData12.sav");
                    return false;
                }
                for (int f = 0; f < 10; f++) hHarness12.Session.AdvanceFrame();
                if (hHarness12.Session.AutoEventStarts(348) < 1 || hHarness12.Session.AutoEventStarts(353) < 1)
                {
                    GD.PrintErr($"RETAIL_EXPORT_FAILED: SaveData12 did not auto-resume CE348/CE353 (starts 348={hHarness12.Session.AutoEventStarts(348)} 353={hHarness12.Session.AutoEventStarts(353)})");
                    return false;
                }
            }

            // Optional external probe output for Rust wolf-save cross-check when LWsmf_EXPORT_PROBE is set.
            string? probeOut = System.Environment.GetEnvironmentVariable("LWsmf_EXPORT_PROBE");
            if (!string.IsNullOrWhiteSpace(probeOut))
            {
                LegacySaveExporter.WriteAtomic(probeOut, encoded);
            }
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch (IOException) { }
        }

        GD.Print("RETAIL_EXPORT_ROUNDTRIP_OK");
        return true;
    }

    /// <summary>W1..W10: Steam 140 / 0x8D / DLsite 142 trailers, 2376-word bitmap, trailing-byte rejection, cross-conversion.</summary>
    private bool TryMultiVersionWolfTests(string rootDir)
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"lwsmf_wolf_mv_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string dataPath = Path.GetFullPath(Path.Combine(rootDir, "..", "game_data", "programs.json"));
        var controllerUi = new Godot.Control();
        AddChild(controllerUi);
        var controllerVm = new VmController { Name = "WolfMvCtrlVm" };
        AddChild(controllerVm);
        controllerVm.LoadPrograms(dataPath);
        var controller = new GameSessionController();
        AddChild(controller);

        try
        {
            // W1: Steam 140 (0x008C) default title, no trailer, 800 vars + 26 strings + 13 sys vars.
            var baseState = new SaveState
            {
                PlayFrames = 54321,
                MapId = 1005,
                MapFile = "SampleMapA.mps",
                Vars = new List<int>(new int[800]),
                StrVars = new List<string>(26),
                SysVars = [1, 2, 3, 512, 240, 5, 6, 7, 8, 9, 10, 11, 12],
                Audio =
                [
                    new SavedAudio { Channel = 0, File = "BGM/home.ogg", Volume = 75, Loop = true, Tempo = 100 },
                    new SavedAudio { Channel = 1, File = "BGM/wind.ogg", Volume = 45, Loop = true, Tempo = 100 }
                ]
            };
            for (int i = 0; i < 26; i++) baseState.StrVars.Add($"str_{i:D2}");
            baseState.Vars[4] = 18;
            baseState.Vars[5] = 30;
            baseState.Vars[7] = 3145;
            baseState.Vars[160] = 12;

            byte[] steam140 = LegacySaveExporter.ExportSaveState(baseState, null, "", LegacySaveExporter.SteamFileVersion);
            var parsed140 = LegacySaveImporter.ImportBytes(steam140, 1, rejectBadChecksum: true, "SaveData01.sav");
            if (parsed140.FileVersion != LegacySaveExporter.SteamFileVersion
                || parsed140.Recovered.Part2Trailer != null
                || parsed140.Recovered.SaveName != LegacySaveExporter.DefaultSteamTitle
                || parsed140.Recovered.Part1BitmapWords.Length != 192
                || parsed140.Recovered.Variables.Count != 800
                || parsed140.Recovered.StringVars.Count != 26
                || parsed140.Recovered.SysVars.Length != 13
                || parsed140.Recovered.Variables["7"] != 3145
                || parsed140.Recovered.Variables["160"] != 12)
            {
                GD.PrintErr("WOLF_MV_FAILED: W1 Steam 140 roundtrip mismatch");
                return false;
            }
            var (probeAdapter140, probeRes140) = SaveFormatRegistry.Probe(steam140, new SaveProbeContext { FileName = "SaveData01.sav" });
            if (probeAdapter140?.FormatId != SaveFormatIds.SteamWolf || probeRes140.SourceVersion != 0x008C)
            {
                GD.PrintErr($"WOLF_MV_FAILED: W1 probe mismatch format={probeAdapter140?.FormatId} ver={probeRes140.SourceVersion}");
                return false;
            }

            // DLsite 142 (0x008E): synthetic 276 B trailer with non-all-1 custom bytes preserved verbatim.
            byte[] custom276 = new byte[LegacySaveExporter.TrailerLen142];
            for (int i = 0; i < custom276.Length; i++) custom276[i] = (byte)((i * 37 + 13) & 0xFF);
            var state142 = new SaveState
            {
                PlayFrames = 4800,
                MapId = 1005,
                MapFile = "SampleMapA.mps",
                Vars = new List<int>(baseState.Vars),
                StrVars = new List<string>(baseState.StrVars),
                SysVars = new List<int>(baseState.SysVars),
                Part2TrailerBase64 = Convert.ToBase64String(custom276)
            };
            byte[] dlsite142 = LegacySaveExporter.ExportSaveState(state142, null, "", LegacySaveExporter.DlsiteFileVersion);
            var parsed142 = LegacySaveImporter.ImportBytes(dlsite142, 2, rejectBadChecksum: true, "SaveData02.sav");
            if (parsed142.FileVersion != LegacySaveExporter.DlsiteFileVersion
                || parsed142.Recovered.SaveName != LegacySaveExporter.DefaultDlsiteTitle
                || parsed142.Recovered.Part2Trailer == null
                || parsed142.Recovered.Part2Trailer.Length != 276
                || !parsed142.Recovered.Part2Trailer.AsSpan().SequenceEqual(custom276)
                || parsed142.Recovered.Variables["7"] != 3145)
            {
                GD.PrintErr("WOLF_MV_FAILED: W2 DLsite 142 custom 276B trailer mismatch");
                return false;
            }
            var (probeAdapter142, probeRes142) = SaveFormatRegistry.Probe(dlsite142, new SaveProbeContext { FileName = "SaveData02.sav" });
            if (probeAdapter142?.FormatId != SaveFormatIds.DlsiteWolf || probeRes142.SourceVersion != 0x008E)
            {
                GD.PrintErr($"WOLF_MV_FAILED: W2 probe mismatch format={probeAdapter142?.FormatId} ver={probeRes142.SourceVersion}");
                return false;
            }

            // 0x008D synthetic 272 B trailer (no m_var123, clean 0x19 EOF).
            byte[] custom272 = new byte[LegacySaveExporter.TrailerLen141];
            for (int i = 0; i < custom272.Length; i++) custom272[i] = (byte)((i * 53 + 7) & 0xFF);
            var state141 = new SaveState
            {
                PlayFrames = 1200,
                MapId = 1005,
                MapFile = "SampleMapA.mps",
                Vars = new List<int>(baseState.Vars),
                Part2TrailerBase64 = Convert.ToBase64String(custom272)
            };
            byte[] wolf141 = LegacySaveExporter.ExportSaveState(state141, null, "", LegacySaveExporter.Dlsite141FileVersion);
            var parsed141 = LegacySaveImporter.ImportBytes(wolf141, 3, rejectBadChecksum: true, "SaveData03.sav");
            if (parsed141.FileVersion != LegacySaveExporter.Dlsite141FileVersion
                || parsed141.Recovered.Part2Trailer == null
                || parsed141.Recovered.Part2Trailer.Length != 272
                || !parsed141.Recovered.Part2Trailer.AsSpan().SequenceEqual(custom272))
            {
                GD.PrintErr("WOLF_MV_FAILED: W3 0x8D 272B trailer mismatch");
                return false;
            }
            var (probeAdapter141, probeRes141) = SaveFormatRegistry.Probe(wolf141, new SaveProbeContext { FileName = "SaveData03.sav" });
            if (probeAdapter141?.FormatId != SaveFormatIds.DlsiteWolf || probeRes141.SourceVersion != 0x008D)
            {
                GD.PrintErr($"WOLF_MV_FAILED: W3 probe mismatch format={probeAdapter141?.FormatId} ver={probeRes141.SourceVersion}");
                return false;
            }

            // W4/W5/W6: 2,376-word Part1BitmapWords on Steam 0x8C (NO trailer!) and DLsite 0x8E system.sav.
            uint[] words2376 = new uint[2376];
            words2376[0] = 15u;
            words2376[191] = 768u;
            words2376[2375] = 0x1234_5678u;
            var steamBigBitmap = new SaveState
            {
                PlayFrames = 9000,
                MapId = 1005,
                MapFile = "SampleMapA.mps",
                Vars = new List<int>(baseState.Vars),
                Part1BitmapWords = words2376,
                Part2TrailerBase64 = Convert.ToBase64String(custom276) // Must be ignored for 0x8C!
            };
            byte[] steam2376Bytes = LegacySaveExporter.ExportSaveState(steamBigBitmap, null, "", LegacySaveExporter.SteamFileVersion);
            var parsedSteam2376 = LegacySaveImporter.ImportBytes(steam2376Bytes, 15, rejectBadChecksum: true, "SaveData15.sav");
            if (parsedSteam2376.FileVersion != 0x008C
                || parsedSteam2376.Recovered.Part2Trailer != null
                || parsedSteam2376.Recovered.Part1BitmapWords.Length != 2376
                || parsedSteam2376.Recovered.Part1BitmapWords[0] != 15u
                || parsedSteam2376.Recovered.Part1BitmapWords[191] != 768u
                || parsedSteam2376.Recovered.Part1BitmapWords[2375] != 0x1234_5678u)
            {
                GD.PrintErr("WOLF_MV_FAILED: W6 Steam 0x8C 2376-word bitmap wrote trailer or corrupted words");
                return false;
            }

            byte[] dlsiteSysBytes = LegacySaveExporter.ExportSystemState(steamBigBitmap, "", LegacySaveExporter.DlsiteFileVersion);
            var parsedDlsiteSys = LegacySaveImporter.ImportBytes(dlsiteSysBytes, 0, rejectBadChecksum: true, "system.sav");
            if (parsedDlsiteSys.FileVersion != 0x008E
                || parsedDlsiteSys.Recovered.Part2Trailer is not { Length: 276 }
                || !parsedDlsiteSys.Recovered.Part2Trailer.AsSpan().SequenceEqual(custom276)
                || parsedDlsiteSys.Recovered.Part1BitmapWords.Length != 2376
                || parsedDlsiteSys.Recovered.PictureStates.Count != 0)
            {
                GD.PrintErr("WOLF_MV_FAILED: W5 DLsite 0x8E system.sav mismatch");
                return false;
            }

            // W9: Trailing garbage bytes after final 0x19 must be strictly rejected even with valid recomputed checksum.
            byte[] decrypted140 = LegacySaveImporter.Decrypt(steam140);
            byte[] withTrailing = new byte[decrypted140.Length + 2];
            Buffer.BlockCopy(decrypted140, 0, withTrailing, 0, decrypted140.Length);
            withTrailing[^2] = 0xAA;
            withTrailing[^1] = 0x19;
            byte trailingSum = 0;
            for (int i = 0x14; i < withTrailing.Length; i++) trailingSum = unchecked((byte)(trailingSum + withTrailing[i]));
            withTrailing[2] = trailingSum;
            byte[] encTrailing = LegacySaveImporter.Decrypt(withTrailing);
            bool trailingThrew = false;
            try { _ = LegacySaveImporter.ImportBytes(encTrailing, 1, rejectBadChecksum: true); }
            catch (InvalidDataException) { trailingThrew = true; }
            if (!trailingThrew)
            {
                GD.PrintErr("WOLF_MV_FAILED: W9 trailing bytes after final 0x19 were not rejected");
                return false;
            }

            // W7/W8/W10: Case-insensitive System.sav/system.sav/SYSTEM.SAV, slot 0/99/100 bounds, and 140 <-> 142 conversion via controller.
            string saveDir = Path.Combine(tempDir, "saves");
            Directory.CreateDirectory(saveDir);
            controller.Setup(controllerVm, controllerUi, Path.Combine(saveDir, "save_01.json"));

            foreach (string sysName in new[] { "System.sav", "system.sav", "SYSTEM.SAV" })
            {
                string sysFile = Path.Combine(tempDir, sysName);
                File.WriteAllBytes(sysFile, dlsiteSysBytes);
                if (!controller.ImportSystemSaveFile(sysFile, "System.json") || controller.LastError.Length != 0)
                {
                    GD.PrintErr($"WOLF_MV_FAILED: W7 ImportSystemSaveFile failed for {sysName}: {controller.LastError}");
                    return false;
                }
            }

            // System saves (both System.sav and System.json) must be rejected when targeted at a gameplay slot.
            string systemSavProbe = Path.Combine(tempDir, "System.sav");
            string systemJsonProbe = Path.Combine(tempDir, "System.json");
            File.WriteAllBytes(systemJsonProbe, SaveCodec.ToBytes(new SaveState { MapId = 0, MapFile = "" }));
            if (controller.ImportSaveFileToSlot(systemSavProbe, 1) || string.IsNullOrEmpty(controller.LastError))
            {
                GD.PrintErr("WOLF_MV_FAILED: ImportSaveFileToSlot must reject System.sav");
                return false;
            }
            if (controller.ImportSaveFileToSlot(systemJsonProbe, 1) || string.IsNullOrEmpty(controller.LastError))
            {
                GD.PrintErr("WOLF_MV_FAILED: ImportSaveFileToSlot must reject System.json");
                return false;
            }

            string dlsiteSlotFile = Path.Combine(tempDir, "SaveData02_142.sav");
            File.WriteAllBytes(dlsiteSlotFile, LegacySaveExporter.ExportSaveState(steamBigBitmap, null, "", LegacySaveExporter.DlsiteFileVersion));
            if (controller.ImportSaveFileToSlot(dlsiteSlotFile, 0)
                || controller.ImportSaveFileToSlot(dlsiteSlotFile, 33)
                || controller.ImportSaveFileToSlot(dlsiteSlotFile, 100))
            {
                GD.PrintErr("WOLF_MV_FAILED: W8 slot 0, 33, or 100 must be rejected");
                return false;
            }
            if (!controller.ImportSaveFileToSlot(dlsiteSlotFile, 32) || controller.LastError.Length != 0)
            {
                GD.PrintErr($"WOLF_MV_FAILED: W8 slot 32 import failed: {controller.LastError}");
                return false;
            }

            // W10: 142 -> 140 drops 276 B trailer while preserving 2,376 bitmap words; 140 -> 142 writes 276 B default trailer.
            string converted140Path = Path.Combine(tempDir, "converted_140.sav");
            if (!controller.ExportSlotToFormat(32, SaveFormatIds.SteamWolf, converted140Path))
            {
                GD.PrintErr($"WOLF_MV_FAILED: W10 142->140 export failed: {controller.LastError}");
                return false;
            }
            var parsedConv140 = LegacySaveImporter.ImportFile(converted140Path, 32, rejectBadChecksum: true);
            if (parsedConv140.FileVersion != 0x008C
                || parsedConv140.Recovered.Part2Trailer != null
                || parsedConv140.Recovered.Part1BitmapWords.Length != 2376
                || parsedConv140.Recovered.Part1BitmapWords[2375] != 0x1234_5678u)
            {
                GD.PrintErr("WOLF_MV_FAILED: W10 142->140 did not drop trailer or lost 2376 bitmap words");
                return false;
            }

            if (!controller.ImportSaveFileToSlot(converted140Path, 10))
            {
                GD.PrintErr($"WOLF_MV_FAILED: W10 re-import 140 failed: {controller.LastError}");
                return false;
            }
            string converted142Path = Path.Combine(tempDir, "converted_142.sav");
            if (!controller.ExportSlotToFormat(10, SaveFormatIds.DlsiteWolf, converted142Path))
            {
                GD.PrintErr($"WOLF_MV_FAILED: W10 140->142 export failed: {controller.LastError}");
                return false;
            }
            var parsedConv142 = LegacySaveImporter.ImportFile(converted142Path, 10, rejectBadChecksum: true);
            if (parsedConv142.FileVersion != 0x008E
                || parsedConv142.Recovered.Part2Trailer is not { Length: 276 }
                || parsedConv142.Recovered.Part2Trailer[0] != 0x01
                || parsedConv142.Recovered.Part2Trailer[272] != 0x01
                || parsedConv142.Recovered.Part2Trailer[273] != 0x00
                || parsedConv142.Recovered.Part2Trailer[275] != 0x00
                || parsedConv142.Recovered.Part1BitmapWords.Length != 2376)
            {
                GD.PrintErr("WOLF_MV_FAILED: W10 140->142 default trailer or 2376 bitmap mismatch");
                return false;
            }

            // ExportAllToFormatDir for dlsite.wolf must emit lowercase system.sav.
            string dlsiteOutDir = Path.Combine(tempDir, "out_dlsite");
            int dlsiteCount = controller.ExportAllToFormatDir(SaveFormatIds.DlsiteWolf, dlsiteOutDir, false);
            if (dlsiteCount < 2 || !File.Exists(Path.Combine(dlsiteOutDir, "system.sav"))
                || !File.Exists(Path.Combine(dlsiteOutDir, "SaveData32.sav")))
            {
                GD.PrintErr($"WOLF_MV_FAILED: ExportAllToFormatDir(dlsite.wolf) failed count={dlsiteCount} err={controller.LastError}");
                return false;
            }

            // Verify ProbeSaveFile & GetExistingSlotsJson JSON bridge contracts.
            string probeJson = controller.ProbeSaveFile(dlsiteSlotFile);
            using (JsonDocument pdoc = JsonDocument.Parse(probeJson))
            {
                if (!pdoc.RootElement.GetProperty("ok").GetBoolean()
                    || pdoc.RootElement.GetProperty("format_id").GetString() != SaveFormatIds.DlsiteWolf
                    || pdoc.RootElement.GetProperty("source_version").GetInt32() != 0x008E
                    || pdoc.RootElement.GetProperty("losses").GetArrayLength() < 10)
                {
                    GD.PrintErr($"WOLF_MV_FAILED: ProbeSaveFile JSON contract mismatch: {probeJson}");
                    return false;
                }
            }
            string slotsJson = controller.GetExistingSlotsJson();
            using (JsonDocument sdoc = JsonDocument.Parse(slotsJson))
            {
                if (sdoc.RootElement.ValueKind != JsonValueKind.Array || sdoc.RootElement.GetArrayLength() < 2)
                {
                    GD.PrintErr($"WOLF_MV_FAILED: GetExistingSlotsJson unexpected result: {slotsJson}");
                    return false;
                }
            }
        }
        finally
        {
            controller.QueueFree();
            controllerVm.QueueFree();
            controllerUi.QueueFree();
            try { Directory.Delete(tempDir, true); } catch (IOException) { }
        }

        GD.Print("WOLF_MULTI_VERSION_OK W1-W10");
        return true;
    }

    /// <summary>H1..H9: LZString parity, JsonEx metadata transplant, 0-based &amp; high-slot alias mapping, RPG Global/Common, bundle &amp; probing.</summary>
    private bool TryHboxRmmvTests(string rootDir)
    {
        // H1: LZString exact parity vectors against APK js/libs/lz-string.js.
        (string Plain, string ExpectedB64)[] vectors =
        [
            ("", "QAA="),
            ("hello", "BYUwNmD2QAA="),
            ("妹相随", "p2ag+3TxaUA="),
            ("\uD800", "gAbQAA=="),
            ("{\"system\":{\"_saveCount\":3},\"player\":{\"_x\":12,\"_y\":8}}",
             "N4IgzgnmAuCmC2IBcoD6YCGA3WBhA9gK4B20yAzAL4A0IADgDYYSwBOyaAHsgIwBMtVBGQAOSpSAAA==")
        ];
        foreach (var (plain, expected) in vectors)
        {
            string actual = LzStringCodec.CompressToBase64(plain);
            string? roundtrip = LzStringCodec.DecompressFromBase64(actual);
            if (actual != expected || roundtrip != plain)
            {
                GD.PrintErr($"HBOX_FAILED: H1 LZString mismatch len={plain.Length} expected='{expected}' actual='{actual}'");
                return false;
            }
        }
        foreach (string badB64 in new[] { "", "!!!not-base64!!!", "QAA", "AAAA", "BYUwNm", "ILbbMQ==" })
        {
            if (LzStringCodec.DecompressFromBase64(badB64) != null)
            {
                GD.PrintErr($"HBOX_FAILED: H1 corrupted/truncated Base64 '{badB64}' was not rejected");
                return false;
            }
        }
        if (LzStringCodec.DecompressFromBase64(new string('A', SaveCodec.MaxSaveBytes * 2 + 4)) != null)
        {
            GD.PrintErr("HBOX_FAILED: H1 oversized Base64 payload was not rejected");
            return false;
        }

        // H4/H9: Verify unmapped 519..631 slots and alias bijection (no duplicate HBOX targets, 565 -> 1566).
        foreach (int unmapped in new[] { 0, 507, 508, 509, 559, 564, 585, 590, 591, 592, 593, 597, 599, 632, 799 })
        {
            if (HboxVariableMap.TryWolfToHbox(unmapped, out int unexpectedTarget))
            {
                GD.PrintErr($"HBOX_FAILED: H4 unmapped WOLF var {unmapped} unexpectedly mapped to {unexpectedTarget}");
                return false;
            }
        }
        if (HboxVariableMap.WolfToHboxAliasTable.Count != 96
            || HboxVariableMap.HboxToWolfAliasTable.Count != 96
            || !HboxVariableMap.TryWolfToHbox(519, out int a519) || a519 != 1289
            || !HboxVariableMap.TryWolfToHbox(520, out int a520) || a520 != 1290
            || !HboxVariableMap.TryWolfToHbox(529, out int a529) || a529 != 1399
            || !HboxVariableMap.TryWolfToHbox(530, out int a530) || a530 != 1400
            || !HboxVariableMap.TryWolfToHbox(565, out int a565) || a565 != 1566)
        {
            GD.PrintErr("HBOX_FAILED: H4/H9 alias table invariant check failed");
            return false;
        }

        string tempDir = Path.Combine(Path.GetTempPath(), $"lwsmf_hbox_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string dataPath = Path.GetFullPath(Path.Combine(rootDir, "..", "game_data", "programs.json"));
        var controllerUi = new Godot.Control();
        AddChild(controllerUi);
        var controllerVm = new VmController { Name = "HboxCtrlVm" };
        AddChild(controllerVm);
        controllerVm.LoadPrograms(dataPath);
        var controller = new GameSessionController();
        AddChild(controller);

        try
        {
            // Build a realistic HBOX JsonEx slot using @a array wrapper, @c/@/@r metadata, low-slot titles/face animations,
            // high-slot aliases, and custom unknown plugin fields (H2, H3, H7, H9).
            string BuildRealisticHboxSlotJson(int goldVar7, int partyGold, int day160)
            {
                var sb = new StringBuilder();
                sb.Append("{\"system\":{\"@\":\"Game_System\",\"@c\":2,\"_framesOnSave\":24420,\"_bgmOnSave\":{\"name\":\"home_bgm\",\"volume\":70,\"pitch\":100,\"pan\":0}},");
                sb.Append("\"screen\":{\"@\":\"Game_Screen\",\"@c\":3,\"_pictures\":[null]},");
                sb.Append("\"timer\":{\"@\":\"Game_Timer\",\"@c\":4,\"_frames\":0,\"_working\":false},");
                sb.Append("\"switches\":{\"@\":\"Game_Switches\",\"@c\":5,\"_data\":{\"@a\":[null,true,false],\"@c\":6}},");
                sb.Append("\"variables\":{\"@\":\"Game_Variables\",\"@c\":7,\"_data\":{\"@a\":[");
                for (int i = 0; i < HboxVariableMap.HboxVariableSlotCount; i++)
                {
                    if (i > 0) sb.Append(',');
                    switch (i)
                    {
                        case 0: sb.Append("null"); break;
                        case 1: sb.Append("111"); break;
                        case 4: sb.Append("18"); break;
                        case 5: sb.Append("30"); break;
                        case 7: sb.Append(goldVar7); break;
                        case 13: sb.Append("60"); break;
                        case 14: sb.Append("55"); break;
                        case 160: sb.Append(day160); break;
                        case 507: sb.Append("[\"title_a\"]"); break;
                        case 510: sb.Append("77"); break;
                        case 519: sb.Append("\"沟通障碍\""); break;
                        case 520: sb.Append("\"水滴石穿的\""); break;
                        case 529: sb.Append("99"); break;
                        case 530: sb.Append("88"); break;
                        case 650: sb.Append("444"); break;
                        case 1289: sb.Append("21"); break; // WOLF 519
                        case 1290: sb.Append("22"); break; // WOLF 520
                        case 1399: sb.Append("29"); break; // WOLF 529
                        case 1400: sb.Append("30"); break; // WOLF 530
                        case 1550: sb.Append("1"); break;  // WOLF 558 DLC編
                        case 1552: sb.Append("999"); break; // Unused duplicate for 565
                        case 1566: sb.Append("65"); break;  // WOLF 565 カスミ復帰
                        default: sb.Append("null"); break;
                    }
                }
                sb.Append("],\"@c\":8}},");
                sb.Append("\"selfSwitches\":{\"@\":\"Game_SelfSwitches\",\"@c\":9,\"_data\":{}},");
                sb.Append("\"actors\":{\"@\":\"Game_Actors\",\"@c\":10,\"_data\":[null]},");
                sb.Append($"\"party\":{{\"@\":\"Game_Party\",\"@c\":11,\"_gold\":{partyGold},\"_ref\":{{\"@r\":2}}}},");
                sb.Append("\"map\":{\"@\":\"Game_Map\",\"@c\":12,\"_mapId\":1},");
                sb.Append("\"player\":{\"@\":\"Game_Player\",\"@c\":13,\"_x\":8,\"_y\":6},");
                sb.Append("\"customPluginData\":{\"keepMe\":\"verbatim\",\"nested\":{\"@c\":99}},");
                sb.Append("\"@c\":1}");
                return sb.ToString();
            }

            string hboxJson = BuildRealisticHboxSlotJson(goldVar7: 2398, partyGold: 9999, day160: 7);
            string hboxCompressed = LzStringCodec.CompressToBase64(hboxJson);
            byte[] hboxBytes = Encoding.ASCII.GetBytes(hboxCompressed);

            // H8: .rpgsave probing never falls into WOLF, even if disguised with a .sav extension!
            var (disguisedAdapter, disguisedProbe) = SaveFormatRegistry.Probe(hboxBytes, new SaveProbeContext { FileName = "SaveData01.sav" });
            if (disguisedAdapter?.FormatId != SaveFormatIds.HboxRmmv || disguisedProbe.Match != SaveMatch.Exact)
            {
                GD.PrintErr($"HBOX_FAILED: H8 disguised .rpgsave fell into {disguisedAdapter?.FormatId ?? "null"}");
                return false;
            }

            // H2/H3/H4/H9: Import HBOX slot and verify direct 1..506/510..518, high-slot 519..631, low-slot protection, party._gold mismatch warning.
            SaveImportResult impRes = SaveFormatRegistry.HboxRmmv.Import(hboxBytes, new SaveImportContext { SlotIndex = 0, FileName = "file1.rpgsave" });
            if (!impRes.Ok || impRes.State == null)
            {
                GD.PrintErr($"HBOX_FAILED: HBOX slot import failed: {impRes.Error}");
                return false;
            }
            SaveState hState = impRes.State;
            if (hState.Vars[0] != 0
                || hState.Vars[1] != 111
                || hState.Vars[7] != 2398
                || hState.Vars[160] != 7
                || hState.Vars[507] != 0
                || hState.Vars[510] != 77
                || hState.Vars[519] != 21
                || hState.Vars[520] != 22
                || hState.Vars[529] != 29
                || hState.Vars[530] != 30
                || hState.Vars[558] != 1
                || hState.Vars[565] != 65
                || hState.Vars[650] != 0
                || hState.PlayFrames != 24420
                || hState.MapId != 1005
                || hState.SourceFormat != SaveFormatIds.HboxRmmv
                || !impRes.Issues.Exists(i => i.Field == "party._gold"))
            {
                GD.PrintErr($"HBOX_FAILED: H3/H4/H9 imported variable mapping mismatch (519={hState.Vars[519]} 529={hState.Vars[529]} 565={hState.Vars[565]})");
                return false;
            }

            // H2/H7/H9: Mutate WOLF vars and export back via template transplant -> unknown fields & @/@c/@a/@r preserved, low slots untouched!
            hState.Vars[0] = 999; // Must NOT be written to _data[0]!
            hState.Vars[7] = 5555;
            hState.Vars[519] = 321;
            hState.Vars[520] = 322;
            hState.Vars[529] = 329;
            hState.Vars[530] = 330;
            hState.Vars[565] = 365;
            hState.PlayFrames = 30000;
            SaveExportResult expRes = SaveFormatRegistry.HboxRmmv.Export(hState, new SaveExportContext { SlotNumber = 1 });
            if (!expRes.Ok)
            {
                GD.PrintErr($"HBOX_FAILED: H7 template export failed: {expRes.Error}");
                return false;
            }
            string? transplantedJson = LzStringCodec.DecompressFromBase64(Encoding.ASCII.GetString(expRes.Payload));
            if (string.IsNullOrEmpty(transplantedJson))
            {
                GD.PrintErr("HBOX_FAILED: H7 transplanted payload failed LZString decode");
                return false;
            }
            using (JsonDocument tdoc = JsonDocument.Parse(transplantedJson))
            {
                JsonElement root = tdoc.RootElement;
                JsonElement dataArr = root.GetProperty("variables").GetProperty("_data").GetProperty("@a");
                if (root.GetProperty("@c").GetInt32() != 1
                    || root.GetProperty("party").GetProperty("_ref").GetProperty("@r").GetInt32() != 2
                    || root.GetProperty("party").GetProperty("_gold").GetInt32() != 5555
                    || root.GetProperty("system").GetProperty("_framesOnSave").GetInt64() != 30000
                    || root.GetProperty("customPluginData").GetProperty("keepMe").GetString() != "verbatim"
                    || dataArr[0].ValueKind != JsonValueKind.Null
                    || dataArr[7].GetInt32() != 5555
                    || dataArr[519].GetString() != "沟通障碍"
                    || dataArr[520].GetString() != "水滴石穿的"
                    || dataArr[529].GetInt32() != 99
                    || dataArr[530].GetInt32() != 88
                    || dataArr[1289].GetInt32() != 321
                    || dataArr[1290].GetInt32() != 322
                    || dataArr[1399].GetInt32() != 329
                    || dataArr[1400].GetInt32() != 330
                    || dataArr[1552].GetInt32() != 999
                    || dataArr[1566].GetInt32() != 365)
                {
                    GD.PrintErr("HBOX_FAILED: H2/H7/H9 template transplant corrupted metadata, unknown fields, or low slots");
                    return false;
                }
            }

            // Minimal export without template must produce 1661 vars / 651 switches and valid JsonEx.
            var freshWolfState = new SaveState { Vars = new List<int>(new int[800]), PlayFrames = 3600 };
            freshWolfState.Vars[1] = 42;
            freshWolfState.Vars[7] = 1000;
            freshWolfState.Vars[519] = 5;
            freshWolfState.Vars[565] = 9;
            SaveExportResult freshExp = SaveFormatRegistry.HboxRmmv.Export(freshWolfState, new SaveExportContext { SlotNumber = 1 });
            string? freshJson = freshExp.Ok ? LzStringCodec.DecompressFromBase64(Encoding.ASCII.GetString(freshExp.Payload)) : null;
            if (string.IsNullOrEmpty(freshJson))
            {
                GD.PrintErr("HBOX_FAILED: H4 minimal HBOX export failed");
                return false;
            }
            using (JsonDocument fdoc = JsonDocument.Parse(freshJson))
            {
                JsonElement vArr = fdoc.RootElement.GetProperty("variables").GetProperty("_data");
                JsonElement sArr = fdoc.RootElement.GetProperty("switches").GetProperty("_data");
                if (vArr.GetArrayLength() < HboxVariableMap.HboxVariableSlotCount
                    || sArr.GetArrayLength() < HboxVariableMap.HboxSwitchSlotCount
                    || vArr[0].ValueKind != JsonValueKind.Null
                    || vArr[1].GetInt32() != 42
                    || vArr[519].ValueKind != JsonValueKind.Null
                    || vArr[1289].GetInt32() != 5
                    || vArr[1566].GetInt32() != 9)
                {
                    GD.PrintErr("HBOX_FAILED: H4 minimal HBOX array length or mapping mismatch");
                    return false;
                }
            }

            // H5/H6: RPG Common strips @c/@a/@r/@ keys & merges 1425..1441, 1450..1463; RPG Global is plain JSON (no @c).
            string commonJsonEx = "{\"gameSwitches\":{\"@c\":2},\"gameVariables\":{\"1425\":3,\"1441\":7,\"1450\":1,\"1463\":9,\"@c\":3,\"@a\":[],\"@r\":1,\"@\":\"Object\"},\"@c\":1}";
            if (!HboxVariableMap.TryParseCommonVariables(commonJsonEx, out Dictionary<int, int> commonParsed, out int strippedMeta)
                || strippedMeta != 4
                || commonParsed.Count != 4
                || commonParsed[1425] != 3
                || commonParsed[1450] != 1
                || commonParsed[1463] != 9)
            {
                GD.PrintErr($"HBOX_FAILED: H6 RPG Common parsing/stripping mismatch count={commonParsed.Count} stripped={strippedMeta}");
                return false;
            }

            string commonCompressed = LzStringCodec.CompressToBase64(commonJsonEx);
            string globalJsonPlain = HboxRmmvSaveAdapter.BuildGlobalJson(new Dictionary<int, SaveState> { [1] = hState });
            if (globalJsonPlain.Contains("\"@c\"", StringComparison.Ordinal) || globalJsonPlain.Contains("\"@\"", StringComparison.Ordinal))
            {
                GD.PrintErr($"HBOX_FAILED: H5 RPG Global must use plain JSON without JsonEx metadata: {globalJsonPlain}");
                return false;
            }
            string globalCompressed = LzStringCodec.CompressToBase64(globalJsonPlain);

            // End-to-end controller test: ImportHboxBundleToSaveDir + ExportAllToFormatDir("hbox.rmmv") + ImportSystemSaveFile(common.rpgsave).
            string saveDir = Path.Combine(tempDir, "saves");
            Directory.CreateDirectory(saveDir);
            controller.Setup(controllerVm, controllerUi, Path.Combine(saveDir, "save_01.json"));

            // Verify standalone RPG Global is rejected by both ImportSaveFileToSlot and ImportSystemSaveFile.
            string globalFile = Path.Combine(tempDir, "global.rpgsave");
            File.WriteAllText(globalFile, globalCompressed);
            if (controller.ImportSaveFileToSlot(globalFile, 2) || controller.ImportSystemSaveFile(globalFile, "System.json"))
            {
                GD.PrintErr("HBOX_FAILED: standalone RPG Global must be rejected as non-importable");
                return false;
            }

            string bundlePath = Path.Combine(tempDir, "hbox_bundle.json");
            var bundleObj = new Dictionary<string, string>
            {
                ["RPG File1"] = hboxCompressed,
                ["RPG File1bak"] = hboxCompressed,
                ["RPG Global"] = globalCompressed,
                ["RPG Common"] = commonCompressed
            };
            File.WriteAllText(bundlePath, JsonSerializer.Serialize(bundleObj, LwsmfJsonContext.SaveIndented.DictionaryStringString));

            string bundleProbeJson = controller.ProbeSaveFile(bundlePath);
            using (JsonDocument bp = JsonDocument.Parse(bundleProbeJson))
            {
                if (!bp.RootElement.GetProperty("ok").GetBoolean()
                    || bp.RootElement.GetProperty("format_id").GetString() != SaveFormatIds.HboxRmmv
                    || !bp.RootElement.GetProperty("is_bundle").GetBoolean()
                    || bp.RootElement.GetProperty("bundle_slots").GetArrayLength() != 1
                    || bp.RootElement.GetProperty("bundle_slots")[0].GetInt32() != 1)
                {
                    GD.PrintErr($"HBOX_FAILED: H8 bundle ProbeSaveFile mismatch: {bundleProbeJson}");
                    return false;
                }
            }

            int bundleImported = controller.ImportHboxBundleToSaveDir(bundlePath);
            if (bundleImported != 2 || controller.LastError.Length != 0)
            {
                GD.PrintErr($"HBOX_FAILED: H6 ImportHboxBundleToSaveDir expected 2 (common+slot1), got {bundleImported} err={controller.LastError}");
                return false;
            }
            // Verify RPG Common var 1450=1 was merged into slot 1's preserved HBOX template.
            SaveState? slot1AfterBundle = SaveCodec.Read(Path.Combine(saveDir, "save_01.json"));
            if (slot1AfterBundle == null
                || !SaveCodec.TryDecodeBase64Bounded(slot1AfterBundle.OpaquePayloadBase64, SaveCodec.MaxSaveBytes, out byte[] slot1Template))
            {
                GD.PrintErr("HBOX_FAILED: H6 slot 1 template missing after bundle import");
                return false;
            }
            using (JsonDocument s1Doc = JsonDocument.Parse(slot1Template))
            {
                JsonElement arr = s1Doc.RootElement.GetProperty("variables").GetProperty("_data").GetProperty("@a");
                if (arr[1450].GetInt32() != 1 || arr[1463].GetInt32() != 9)
                {
                    GD.PrintErr("HBOX_FAILED: H6 RPG Common shared variables not merged into slot 1 template");
                    return false;
                }
            }

            // Verify System.json retains both HBOX RPG Common metadata and synced slot markers.
            SaveState? sysAfterBundle = SaveCodec.Read(Path.Combine(saveDir, "System.json"));
            if (sysAfterBundle == null
                || sysAfterBundle.SourceFormat != SaveFormatIds.HboxRmmv
                || string.IsNullOrEmpty(sysAfterBundle.OpaquePayloadBase64)
                || sysAfterBundle.Vars.Count <= 546
                || sysAfterBundle.Vars[0] != 1
                || sysAfterBundle.Vars[546] != 1)
            {
                GD.PrintErr("HBOX_FAILED: H6 System.json missing HBOX metadata or synced slot markers after bundle import");
                return false;
            }

            // Atomic failure: corrupt slot 2 or corrupt RPG Common must fail without writing slot 1 or System.json.
            string atomicDir = Path.Combine(tempDir, "atomic_saves");
            Directory.CreateDirectory(atomicDir);
            var atomicCtrl = new GameSessionController();
            AddChild(atomicCtrl);
            try
            {
                atomicCtrl.Setup(controllerVm, controllerUi, Path.Combine(atomicDir, "save_01.json"));
                string badSlot2Bundle = Path.Combine(tempDir, "bad_slot2_bundle.json");
                var badSlot2Obj = new Dictionary<string, string>
                {
                    ["RPG File1"] = hboxCompressed,
                    ["RPG File2"] = "ILbbMQ==",
                    ["RPG Common"] = commonCompressed
                };
                File.WriteAllText(badSlot2Bundle, JsonSerializer.Serialize(badSlot2Obj, LwsmfJsonContext.SaveIndented.DictionaryStringString));
                if (atomicCtrl.ImportHboxBundleToSaveDir(badSlot2Bundle) != -1
                    || string.IsNullOrEmpty(atomicCtrl.LastError)
                    || File.Exists(Path.Combine(atomicDir, "save_01.json"))
                    || File.Exists(Path.Combine(atomicDir, "save_02.json"))
                    || File.Exists(Path.Combine(atomicDir, "System.json")))
                {
                    GD.PrintErr("HBOX_FAILED: ImportHboxBundleToSaveDir wrote partial files when slot 2 was corrupt");
                    return false;
                }

                string badCommonBundle = Path.Combine(tempDir, "bad_common_bundle.json");
                var badCommonObj = new Dictionary<string, string>
                {
                    ["RPG File1"] = hboxCompressed,
                    ["RPG Common"] = "ILbbMQ=="
                };
                File.WriteAllText(badCommonBundle, JsonSerializer.Serialize(badCommonObj, LwsmfJsonContext.SaveIndented.DictionaryStringString));
                if (atomicCtrl.ImportHboxBundleToSaveDir(badCommonBundle) != -1
                    || string.IsNullOrEmpty(atomicCtrl.LastError)
                    || File.Exists(Path.Combine(atomicDir, "save_01.json"))
                    || File.Exists(Path.Combine(atomicDir, "System.json")))
                {
                    GD.PrintErr("HBOX_FAILED: ImportHboxBundleToSaveDir wrote partial files when RPG Common was corrupt");
                    return false;
                }

                // Verify ExportAllToHboxDir common.rpgsave matches hbox_localstorage.json["RPG Common"] including slot commonOverrides.
                var slotStateOverride = SaveCodec.Read(Path.Combine(saveDir, "save_01.json"))!;
                string slotTplJson = Encoding.UTF8.GetString(Convert.FromBase64String(slotStateOverride.OpaquePayloadBase64!));
                var rootNode = System.Text.Json.Nodes.JsonNode.Parse(slotTplJson)!.AsObject();
                var dataNode = rootNode["variables"]!["_data"]!["@a"]!.AsArray();
                dataNode[1450] = 77;
                string patchedTpl = rootNode.ToJsonString();
                slotStateOverride.OpaquePayloadBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(patchedTpl));
                SaveCodec.Write(Path.Combine(atomicDir, "save_01.json"), slotStateOverride);

                string overrideOutDir = Path.Combine(tempDir, "hbox_override_out");
                int overrideCount = atomicCtrl.ExportAllToFormatDir(SaveFormatIds.HboxRmmv, overrideOutDir, false);
                if (overrideCount < 4)
                {
                    GD.PrintErr($"HBOX_FAILED: ExportAllToFormatDir with slot commonOverrides failed: {atomicCtrl.LastError}");
                    return false;
                }
                string exportedCommonFile = File.ReadAllText(Path.Combine(overrideOutDir, "common.rpgsave"));
                string bundleTextOut = File.ReadAllText(Path.Combine(overrideOutDir, "hbox_localstorage.json"));
                using (JsonDocument outBundleDoc = JsonDocument.Parse(bundleTextOut))
                {
                    string? bundleCommon = outBundleDoc.RootElement.GetProperty("RPG Common").GetString();
                    if (exportedCommonFile != bundleCommon)
                    {
                        GD.PrintErr("HBOX_FAILED: exported common.rpgsave does not match hbox_localstorage.json[\"RPG Common\"]");
                        return false;
                    }
                }
                string? decExportedCommon = LzStringCodec.DecompressFromBase64(exportedCommonFile);
                if (string.IsNullOrEmpty(decExportedCommon)
                    || !HboxVariableMap.TryParseCommonVariables(decExportedCommon, out Dictionary<int, int> expCommonVars, out _)
                    || !expCommonVars.TryGetValue(1450, out int v1450)
                    || v1450 != 77)
                {
                    GD.PrintErr("HBOX_FAILED: exported common.rpgsave did not include slot commonOverrides (1450=77)");
                    return false;
                }
            }
            finally
            {
                atomicCtrl.QueueFree();
            }

            string hboxExportDir = Path.Combine(tempDir, "hbox_out");
            int hboxOutCount = controller.ExportAllToFormatDir(SaveFormatIds.HboxRmmv, hboxExportDir, false);
            if (hboxOutCount < 4
                || !File.Exists(Path.Combine(hboxExportDir, "file1.rpgsave"))
                || !File.Exists(Path.Combine(hboxExportDir, "global.rpgsave"))
                || !File.Exists(Path.Combine(hboxExportDir, "common.rpgsave"))
                || !File.Exists(Path.Combine(hboxExportDir, "hbox_localstorage.json")))
            {
                GD.PrintErr($"HBOX_FAILED: ExportAllToFormatDir(hbox.rmmv) failed count={hboxOutCount} err={controller.LastError}");
                return false;
            }
            string rawCommonRpgsave = File.ReadAllText(Path.Combine(hboxExportDir, "common.rpgsave"));
            using (JsonDocument bOut = JsonDocument.Parse(File.ReadAllText(Path.Combine(hboxExportDir, "hbox_localstorage.json"))))
            {
                if (rawCommonRpgsave != bOut.RootElement.GetProperty("RPG Common").GetString())
                {
                    GD.PrintErr("HBOX_FAILED: common.rpgsave and hbox_localstorage.json[\"RPG Common\"] diverged");
                    return false;
                }
            }

            // Verify exported common.rpgsave imports cleanly via ImportSystemSaveFile.
            if (!controller.ImportSystemSaveFile(Path.Combine(hboxExportDir, "common.rpgsave"), "System.json"))
            {
                GD.PrintErr($"HBOX_FAILED: H6 ImportSystemSaveFile(common.rpgsave) failed: {controller.LastError}");
                return false;
            }
            // Verify exported global.rpgsave decompresses to plain JSON array (no @c).
            string? exportedGlobalText = LzStringCodec.DecompressFromBase64(File.ReadAllText(Path.Combine(hboxExportDir, "global.rpgsave")));
            if (string.IsNullOrEmpty(exportedGlobalText) || exportedGlobalText.Contains("\"@c\"", StringComparison.Ordinal))
            {
                GD.PrintErr("HBOX_FAILED: H5 exported global.rpgsave is invalid or contains JsonEx @c");
                return false;
            }

            // Headless gray-screen regression: loading an HBOX zero-picture save (v302=0, v68=0, v9=0, v69=0)
            // must trigger SampleMapA Ev3 bedroom redraw with visible pictures and zero VM faults.
            string hboxLoadDir = Path.Combine(tempDir, "hbox_load_redraw");
            Directory.CreateDirectory(hboxLoadDir);
            string hboxLoadSlot1 = Path.Combine(hboxLoadDir, "save_01.json");
            var hboxRedrawState = new SaveState
            {
                MapId = 1005,
                MapFile = "SampleMapA.mps",
                SourceFormat = SaveFormatIds.HboxRmmv,
                Vars = new List<int>(new int[800]),
                Pictures = new List<SavedPicture>(),
                Instances = new List<SavedInstance>()
            };
            hboxRedrawState.Vars[160] = 3;
            hboxRedrawState.Vars[7] = 2398;
            SaveCodec.Write(Path.Combine(hboxLoadDir, "save_08.json"), hboxRedrawState);
            var hboxHarness = new SessionHarness(this, dataPath, hboxLoadSlot1);
            try
            {
                hboxHarness.Vm.QueuePictureSignals = false;
                hboxHarness.Vm.PictureRequested += (num, act, file, text, args) =>
                    hboxHarness.View.DrawPicture(new PictureCmd
                    {
                        Number = num,
                        Action = (PictureAction)act,
                        File = file,
                        Text = text,
                        Args = args,
                        Kind = (byte)hboxHarness.Vm.LastPictureKind,
                        Anchor = (byte)hboxHarness.Vm.LastPictureAnchor
                    });
                if (!hboxHarness.Session.LoadGameFromSlot(8))
                {
                    GD.PrintErr("HBOX_FAILED: LoadGameFromSlot(8) failed for zero-picture HBOX save");
                    return false;
                }
                for (int f = 0; f < 30; f++) hboxHarness.Session.AdvanceFrame();
                if (hboxHarness.Vm.Faulted
                    || hboxHarness.Session.LastSaveAudit?.RetailPostLoadTriggerApplied != true
                    || hboxHarness.View.Pictures.Count == 0
                    || hboxHarness.Vm.Vm.Vars.Get(302) != 0)
                {
                    GD.PrintErr($"HBOX_FAILED: zero-picture HBOX bedroom redraw failed (fault={hboxHarness.Vm.Faulted} trigger={hboxHarness.Session.LastSaveAudit?.RetailPostLoadTriggerApplied} pics={hboxHarness.View.Pictures.Count} v302={hboxHarness.Vm.Vm.Vars.Get(302)})");
                    return false;
                }
            }
            finally
            {
                hboxHarness.Vm.QueueFree();
            }
        }
        finally
        {
            controller.QueueFree();
            controllerVm.QueueFree();
            controllerUi.QueueFree();
            try { Directory.Delete(tempDir, true); } catch (IOException) { }
        }

        GD.Print("HBOX_RMMV_OK H1-H9");
        return true;
    }

    private static bool TryHardeningAndPerfTests()
    {
        // 1. WriteVarDb bounds check must throw InvalidDataException instead of OOMing.
        var sparseBombState = new SaveState
        {
            MapId = 1005,
            MapFile = "SampleMapA.mps",
            DbOverlays = new SavedDbOverlays
            {
                Nums =
                [
                    new SavedDbNumCell
                    {
                        Container = (int)DbContainer.CData,
                        Type = 0,
                        Row = 100_000,
                        Column = 4096,
                        Value = 1
                    }
                ]
            }
        };
        bool threwVarDbLimit = false;
        try
        {
            LegacySaveExporter.ExportSaveState(sparseBombState);
        }
        catch (InvalidDataException)
        {
            threwVarDbLimit = true;
        }
        if (!threwVarDbLimit)
        {
            GD.PrintErr("HARDENING_FAILED: WriteVarDb did not reject 100000x4096 sparse DbOverlays");
            return false;
        }

        // 2. SaveBatchTransaction must roll back committed files in reverse and invalidate caches on failure.
        string txDir = Path.Combine(Path.GetTempPath(), "lwsmf_tx_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(txDir);
        try
        {
            string fileA = Path.Combine(txDir, "save_01.json");
            string fileB = Path.Combine(txDir, "System.json");
            var originalA = new SaveState { MapId = 1005, MapFile = "SampleMapA.mps", LeaderX = 11 };
            SaveCodec.Write(fileA, originalA);

            var nextA = new SaveState { MapId = 1005, MapFile = "SampleMapA.mps", LeaderX = 99 };
            var nextB = new SaveState { MapId = 0, MapFile = "", PlayFrames = 555 };
            var invalidated = new List<string>();
            var tx = new SaveBatchTransaction();
            tx.StageSave(fileA, nextA);
            tx.StageSave(fileB, nextB);

            bool txThrew = false;
            try
            {
                tx.Commit(
                    p => invalidated.Add(p),
                    target =>
                    {
                        if (string.Equals(target, Path.GetFullPath(fileB), StringComparison.OrdinalIgnoreCase))
                        {
                            throw new IOException("simulated commit failure on System.json");
                        }
                    });
            }
            catch (IOException)
            {
                txThrew = true;
            }
            if (!txThrew)
            {
                GD.PrintErr("HARDENING_FAILED: SaveBatchTransaction did not propagate simulated failure");
                return false;
            }
            SaveState? rolledBackA = SaveCodec.Read(fileA);
            if (rolledBackA == null || rolledBackA.LeaderX != 11 || File.Exists(fileB))
            {
                GD.PrintErr("HARDENING_FAILED: SaveBatchTransaction did not roll back save_01.json / delete System.json");
                return false;
            }
            if (Directory.GetFiles(txDir, "*.stage.*").Length != 0 || Directory.GetFiles(txDir, "*.txbak.*").Length != 0)
            {
                GD.PrintErr("HARDENING_FAILED: SaveBatchTransaction left staging/backup temp files behind");
                return false;
            }
            if (invalidated.Count == 0)
            {
                GD.PrintErr("HARDENING_FAILED: SaveBatchTransaction did not invoke cache invalidation during rollback");
                return false;
            }
        }
        finally
        {
            try { Directory.Delete(txDir, true); } catch (IOException) { }
        }

        // 3. OpaquePayloadBase64 > 5 MiB omitted into LossManifest, and > 260 char BGS skipped with warning.
        string bigFiller = new string('x', HboxRmmvSaveAdapter.MaxOpaqueTemplateBytes + 4096);
        string bigSlotJson = "{\"system\":{\"@\":\"Game_System\",\"_framesOnSave\":120,\"_bgsOnSave\":{\"name\":\""
            + new string('b', 270) + "\",\"volume\":50,\"pitch\":100}},\"variables\":{\"_data\":[null,42]},\"big\":\""
            + bigFiller + "\"}";
        SaveImportResult bigRes = SaveFormatRegistry.HboxRmmv.ImportSlotJson(bigSlotJson, new SaveImportContext());
        if (!bigRes.Ok || bigRes.State == null
            || bigRes.State.OpaquePayloadBase64 != null
            || bigRes.State.Audio.Count != 0
            || !bigRes.Losses.Categories.Contains("opaque_template_omitted")
            || bigRes.Issues.Count < 2)
        {
            GD.PrintErr($"HARDENING_FAILED: HBOX template cap / long BGS skip mismatch ok={bigRes.Ok} err={bigRes.Error}");
            return false;
        }

        string normalBgsJson = "{\"system\":{\"@\":\"Game_System\",\"_framesOnSave\":120,\"_bgsOnSave\":{\"name\":\"se_akimusi2.ogg\",\"volume\":60,\"pitch\":100}},\"variables\":{\"_data\":[null,1]}}";
        SaveImportResult bgsRes = SaveFormatRegistry.HboxRmmv.ImportSlotJson(normalBgsJson, new SaveImportContext());
        if (!bgsRes.Ok || bgsRes.State == null || bgsRes.State.Audio.Count != 1
            || bgsRes.State.Audio[0].Channel != 1 || bgsRes.State.Audio[0].File != "BGM/se_akimusi2.ogg")
        {
            GD.PrintErr("HARDENING_FAILED: HBOX BGS track should resolve under BGM/ retail audio folder");
            return false;
        }

        // 4. RPG Global must probe as IsImportable == false and fail ImportSaveFileToSlot/ImportSystemSaveFile.
        string globalJson = HboxRmmvSaveAdapter.BuildGlobalJson(new Dictionary<int, SaveState>
        {
            [1] = new SaveState { MapId = 1005, PlayFrames = 120 }
        });
        byte[] globalBytes = Encoding.ASCII.GetBytes(LzStringCodec.CompressToBase64(globalJson));
        var (globalAdapter, globalProbe) = SaveFormatRegistry.Probe(globalBytes, new SaveProbeContext { FileName = "global.rpgsave" });
        if (globalAdapter == null || globalProbe.Match != SaveMatch.Exact || globalProbe.IsImportable)
        {
            GD.PrintErr("HARDENING_FAILED: RPG Global must probe as Match.Exact with IsImportable == false");
            return false;
        }

        // 5. stackalloc EncodePictureText parity.
        byte[] encodedPic = LegacySaveExporter.EncodePictureText("\\E\\f[20]\\c[3]Aあ😀");
        byte[] expectedPrefix = [1, 2, 5, 1, 5, 3, 0x0E, 34, 1, 1, 6, 2, 0x0E, 0x0E, 17, 1, (byte)'A'];
        if (encodedPic.Length < expectedPrefix.Length + 1
            || !encodedPic.AsSpan(0, expectedPrefix.Length).SequenceEqual(expectedPrefix)
            || encodedPic[^1] != 0)
        {
            GD.PrintErr("HARDENING_FAILED: EncodePictureText stackalloc output mismatch");
            return false;
        }

        GD.Print("HARDENING_AND_PERF_OK");
        return true;
    }

    private bool TryPlaytimeAndSlotLimitTests(string rootDir)
    {
        string dataPath = Path.GetFullPath(Path.Combine(rootDir, "..", "game_data", "programs.json"));
        string tempDir = Path.Combine(Path.GetTempPath(), "lwsmf_playtime_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        string retailSave9 = Path.GetFullPath(Path.Combine(rootDir, "..", "work", "retail_backup", "Save", "SaveData09.sav"));
        if (File.Exists(retailSave9))
        {
            var retailPlayTime = LegacySaveImporter.ImportFile(retailSave9, 9, rejectBadChecksum: true).Recovered.PlayTime;
            if (retailPlayTime.Seconds != 18582
                || retailPlayTime.Frames != 18582U * 60U
                || retailPlayTime.Formatted != "05:09:42")
            {
                GD.PrintErr($"PLAYTIME_SLOT_FAILED: SaveData09 retail seconds mismatch (seconds={retailPlayTime.Seconds}, frames={retailPlayTime.Frames}, formatted={retailPlayTime.Formatted})");
                return false;
            }
        }

        var controllerVm = new VmController { Name = "PlaytimeCtrlVm" };
        AddChild(controllerVm);
        controllerVm.LoadPrograms(dataPath);
        var controllerUi = new Godot.Control();
        AddChild(controllerUi);
        var controller = new GameSessionController();
        AddChild(controller);
        SessionHarness? harness = null;
        try
        {
            string saveDir = Path.Combine(tempDir, "saves");
            Directory.CreateDirectory(saveDir);
            string slot1Path = Path.Combine(saveDir, "save_01.json");
            controller.Setup(controllerVm, controllerUi, slot1Path);
            if (!controller.Valid)
            {
                GD.PrintErr($"PLAYTIME_SLOT_FAILED: GameSessionController.Setup failed: {controller.LastError}");
                return false;
            }

            // 1. system._playtime (HH:MM:SS and numeric seconds) and root playtime fallbacks when _framesOnSave is missing or 0.
            string sysPlaytimeJson = "{\"system\":{\"@\":\"Game_System\",\"_framesOnSave\":0,\"_playtime\":\"01:23:45\"},\"variables\":{\"_data\":[null,1,2,3,10,30,1,500]}}";
            SaveImportResult sysPtRes = SaveFormatRegistry.HboxRmmv.ImportSlotJson(sysPlaytimeJson, new SaveImportContext());
            if (!sysPtRes.Ok || sysPtRes.State == null || sysPtRes.State.PlayFrames != 5025L * 60L)
            {
                GD.PrintErr($"PLAYTIME_SLOT_FAILED: system._playtime string fallback mismatch (got {sysPtRes.State?.PlayFrames})");
                return false;
            }

            string rootPlaytimeJson = "{\"playtime\":1234,\"system\":{\"@\":\"Game_System\"},\"variables\":{\"_data\":[null,1,2,3,10,30,1,500]}}";
            SaveImportResult rootPtRes = SaveFormatRegistry.HboxRmmv.ImportSlotJson(rootPlaytimeJson, new SaveImportContext());
            if (!rootPtRes.Ok || rootPtRes.State == null || rootPtRes.State.PlayFrames != 1234L * 60L)
            {
                GD.PrintErr($"PLAYTIME_SLOT_FAILED: root playtime numeric fallback mismatch (got {rootPtRes.State?.PlayFrames})");
                return false;
            }

            // 2. Sibling global.rpgsave backfill for single-slot file3.rpgsave missing _framesOnSave, plus load -> step -> autosave monotonicity.
            string hboxStageDir = Path.Combine(tempDir, "hbox_stage");
            Directory.CreateDirectory(hboxStageDir);
            string zeroFramesSlotJson = "{\"system\":{\"@\":\"Game_System\",\"_framesOnSave\":0},\"variables\":{\"_data\":[null,1,2,3,12,0,1,777]}}";
            string file3Path = Path.Combine(hboxStageDir, "file3.rpgsave");
            File.WriteAllText(file3Path, LzStringCodec.CompressToBase64(zeroFramesSlotJson), AtomicFileIo.Utf8NoBom);

            string globalJson = "[null,null,{\"globalId\":\"RPGMV\",\"playtime\":\"00:10:00\"},{\"globalId\":\"RPGMV\",\"playtime\":\"01:23:45\"}]";
            string globalCompressed = LzStringCodec.CompressToBase64(globalJson);
            File.WriteAllText(Path.Combine(hboxStageDir, "global.rpgsave"), globalCompressed, AtomicFileIo.Utf8NoBom);

            if (!controller.ImportSaveFileToSlot(file3Path, 1))
            {
                GD.PrintErr($"PLAYTIME_SLOT_FAILED: ImportSaveFileToSlot(file3.rpgsave -> 1) failed: {controller.LastError}");
                return false;
            }

            SaveState? importedSlot1 = SaveCodec.Read(slot1Path);
            if (importedSlot1 == null || importedSlot1.PlayFrames != 5025L * 60L)
            {
                GD.PrintErr($"PLAYTIME_SLOT_FAILED: expected save_01.json play_frames == {5025L * 60L}, got {importedSlot1?.PlayFrames}");
                return false;
            }

            // Load slot 1 into live SessionHarness, advance 120 frames, and trigger SaveGameToSlot(1) -> must increase monotonically.
            harness = new SessionHarness(this, dataPath, slot1Path);
            if (!harness.Session.LoadGame())
            {
                GD.PrintErr("PLAYTIME_SLOT_FAILED: LoadGame after HBOX import failed");
                return false;
            }
            for (int f = 0; f < 120; f++)
            {
                harness.Session.AdvanceFrame();
            }
            if (!harness.Session.SaveGameToSlot(1, refreshUi: false))
            {
                GD.PrintErr("PLAYTIME_SLOT_FAILED: SaveGameToSlot(1) after load failed");
                return false;
            }
            SaveState? resavedSlot1 = SaveCodec.Read(slot1Path);
            if (resavedSlot1 == null || resavedSlot1.PlayFrames < 5025L * 60L + 120L)
            {
                GD.PrintErr($"PLAYTIME_SLOT_FAILED: post-load autosave play_frames did not increase monotonically (got {resavedSlot1?.PlayFrames})");
                return false;
            }

            // 3. HBOX localStorage bundle backfill from "RPG Global".
            string bundlePath = Path.Combine(tempDir, "hbox_localstorage.json");
            var bundleObj = new Dictionary<string, string>
            {
                ["RPG File2"] = LzStringCodec.CompressToBase64(zeroFramesSlotJson),
                ["RPG File35"] = LzStringCodec.CompressToBase64(zeroFramesSlotJson),
                ["RPG Global"] = globalCompressed,
            };
            File.WriteAllText(bundlePath, JsonSerializer.Serialize(bundleObj, LwsmfJsonContext.SaveIndented.DictionaryStringString), AtomicFileIo.Utf8NoBom);
            if (controller.ImportHboxBundleToSaveDir(bundlePath) <= 0)
            {
                GD.PrintErr($"PLAYTIME_SLOT_FAILED: ImportHboxBundleToSaveDir failed: {controller.LastError}");
                return false;
            }
            if (File.Exists(Path.Combine(saveDir, "save_35.json")))
            {
                GD.PrintErr("PLAYTIME_SLOT_FAILED: out-of-range RPG File35 must not write save_35.json");
                return false;
            }
            SaveState? sysAfterBundle = SaveCodec.Read(Path.Combine(saveDir, "System.json"));
            if (sysAfterBundle != null
                && ((sysAfterBundle.Vars.Count > 0 && sysAfterBundle.Vars[0] == 35)
                    || (sysAfterBundle.Vars.Count > 546 && sysAfterBundle.Vars[546] == 35)))
            {
                GD.PrintErr("PLAYTIME_SLOT_FAILED: System.json marker polluted by out-of-range slot 35");
                return false;
            }
            SaveState? importedSlot2 = SaveCodec.Read(Path.Combine(saveDir, "save_02.json"));
            if (importedSlot2 == null || importedSlot2.PlayFrames != 600L * 60L)
            {
                GD.PrintErr($"PLAYTIME_SLOT_FAILED: expected bundle slot 2 play_frames == 36000, got {importedSlot2?.PlayFrames}");
                return false;
            }

            // 4. MaxVisibleSaveSlots == 32 enforcement across import/export/listing.
            int maxVisibleSlots = RetailSaveTransfer.MaxVisibleSaveSlots;
            if (maxVisibleSlots != 32)
            {
                GD.PrintErr($"PLAYTIME_SLOT_FAILED: MaxVisibleSaveSlots must be 32, got {maxVisibleSlots}");
                return false;
            }
            if (controller.ImportSaveFileToSlot(file3Path, 33)
                || controller.ExportSlotToFormat(33, SaveFormatIds.NativeJson, Path.Combine(tempDir, "out33.json"))
                || controller.ExportSlotToRetailSav(33, Path.Combine(tempDir, "out33.sav")))
            {
                GD.PrintErr("PLAYTIME_SLOT_FAILED: slot 33 must be rejected by import/export APIs");
                return false;
            }
            if (!controller.ImportSaveFileToSlot(file3Path, 32))
            {
                GD.PrintErr($"PLAYTIME_SLOT_FAILED: slot 32 import failed: {controller.LastError}");
                return false;
            }

            // Even if a legacy save_35.json exists on disk, GetExistingSlotsJson must only surface 1..32.
            SaveCodec.Write(Path.Combine(saveDir, "save_35.json"), importedSlot1);
            using (JsonDocument slotsDoc = JsonDocument.Parse(controller.GetExistingSlotsJson()))
            {
                foreach (JsonElement elem in slotsDoc.RootElement.EnumerateArray())
                {
                    int slotNum = elem.GetProperty("slot").GetInt32();
                    if (slotNum < 1 || slotNum > 32)
                    {
                        GD.PrintErr($"PLAYTIME_SLOT_FAILED: GetExistingSlotsJson surfaced out-of-range slot {slotNum}");
                        return false;
                    }
                }
            }
        }
        finally
        {
            harness?.Vm.QueueFree();
            controller.QueueFree();
            controllerVm.QueueFree();
            controllerUi.QueueFree();
            try { Directory.Delete(tempDir, true); } catch (IOException) { }
        }

        GD.Print("PLAYTIME_AND_SLOT_LIMIT_OK");
        return true;
    }

    private bool TryLanUploadServerTests()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"lwsmf_lan_test_{System.Environment.ProcessId}");
        var server = new LanSaveUploadServer();
        try
        {
            server.SetStagingRoot(tempDir);

            // 1. Virtual, cellular, loopback, and link-local NIC filtering + Android/iOS weighting.
            var androidMix = new[]
            {
                new LanSaveUploadServer.LanAdapterDescriptor("rmnet0", "Cellular", "10.120.0.5", true, false, false, false, true),
                new LanSaveUploadServer.LanAdapterDescriptor("ccmni0", "MediaTek", "10.120.0.6", true, false, false, false, false),
                new LanSaveUploadServer.LanAdapterDescriptor("pdp_ip0", "Cellular", "10.120.0.7", true, false, false, false, false),
                new LanSaveUploadServer.LanAdapterDescriptor("ap1", "Virtual AP1", "192.168.49.1", true, false, true, false, false),
                new LanSaveUploadServer.LanAdapterDescriptor("ipsec0", "IPSec", "10.8.0.2", true, false, false, false, false),
                new LanSaveUploadServer.LanAdapterDescriptor("ppp0", "PPP", "10.9.0.2", true, false, false, false, false),
                new LanSaveUploadServer.LanAdapterDescriptor("ap0", "SoftAP", "192.168.43.1", true, false, true, false, false),
                new LanSaveUploadServer.LanAdapterDescriptor("wlan0", "Wi-Fi", "192.168.1.88", true, false, true, false, false),
                new LanSaveUploadServer.LanAdapterDescriptor("eth9", "LinkLocal", "169.254.12.3", true, false, false, true, false),
                new LanSaveUploadServer.LanAdapterDescriptor("eth8", "Down", "192.168.1.99", false, false, false, true, false),
            };
            var androidPicked = LanSaveUploadServer.SelectPreferredLanCandidates(androidMix, isAndroid: true, isIos: false);
            if (androidPicked.Count != 2
                || androidPicked[0].Ip != "192.168.1.88" || androidPicked[0].Source != "wifi"
                || androidPicked[1].Ip != "192.168.43.1" || androidPicked[1].Source != "hotspot")
            {
                GD.PrintErr($"LAN_UPLOAD_TEST_FAILED: Android NIC weighting/filtering mismatch (count={androidPicked.Count})");
                return false;
            }

            var iosMix = new[]
            {
                new LanSaveUploadServer.LanAdapterDescriptor("awdl0", "AWDL", "192.168.99.1", true, false, true, false, false),
                new LanSaveUploadServer.LanAdapterDescriptor("llw0", "LLW", "192.168.99.2", true, false, true, false, false),
                new LanSaveUploadServer.LanAdapterDescriptor("anpi0", "ANPI", "192.168.99.3", true, false, false, true, false),
                new LanSaveUploadServer.LanAdapterDescriptor("utun0", "VPN", "10.10.0.1", true, false, false, false, false),
                new LanSaveUploadServer.LanAdapterDescriptor("pdp_ip0", "WWAN", "10.10.0.2", true, false, false, false, false),
                new LanSaveUploadServer.LanAdapterDescriptor("bridge100", "Hotspot", "172.20.10.1", true, false, false, true, false),
                new LanSaveUploadServer.LanAdapterDescriptor("en0", "Wi-Fi", "192.168.2.42", true, false, true, false, false),
            };
            var iosPicked = LanSaveUploadServer.SelectPreferredLanCandidates(iosMix, isAndroid: false, isIos: true);
            if (iosPicked.Count != 2
                || iosPicked[0].Ip != "192.168.2.42" || iosPicked[0].Source != "wifi"
                || iosPicked[1].Ip != "172.20.10.1" || iosPicked[1].Source != "hotspot")
            {
                GD.PrintErr($"LAN_UPLOAD_TEST_FAILED: iOS NIC weighting/filtering mismatch (count={iosPicked.Count})");
                return false;
            }

            // 2. External LAN candidates injection: iOS object + Android array + empty fallback.
            bool MatchesExternalBinding(Godot.Collections.Dictionary start, List<(string Ip, string Source)> candidates)
            {
                IPEndPoint? endpoint = server.GetBoundEndpoint();
                int port = start["port"].AsInt32();
                if (!start["ok"].AsBool() || start["error_code"].AsString() != ""
                    || endpoint == null || port <= 0 || port != endpoint.Port)
                    return false;
                var urls = start["all_urls"].AsGodotArray();
                var sources = start["url_sources"].AsGodotArray();
                string url = start["url"].AsString();
                string source = start["lan_source"].AsString();
                if (IPAddress.IsLoopback(endpoint.Address))
                    return !start["has_lan_ip"].AsBool() && url == "" && source == "none" && urls.Count == 0 && sources.Count == 0;
                return start["has_lan_ip"].AsBool() && candidates.Contains((endpoint.Address.ToString(), source))
                    && url.StartsWith($"http://{endpoint.Address}:{port}/", StringComparison.Ordinal)
                    && urls.Count == 1 && urls[0].AsString() == url && sources.Count == 1 && sources[0].AsString() == source;
            }

            const string iosJson = """{"wifi":"192.168.1.50","hotspot":"172.20.10.1"}""";
            var iosCandidates = LanSaveUploadServer.ParseExternalLanCandidatesJson(iosJson);
            server.SetExternalLanCandidatesJson(iosJson);
            Godot.Collections.Dictionary iosStart = server.StartServer();
            if (iosCandidates.Count != 2 || iosCandidates[0] != ("192.168.1.50", "wifi")
                || iosCandidates[1] != ("172.20.10.1", "hotspot") || !MatchesExternalBinding(iosStart, iosCandidates))
            {
                GD.PrintErr($"LAN_UPLOAD_TEST_FAILED: iOS candidate order or binding mismatch: error={iosStart["error"].AsString()}");
                return false;
            }
            server.StopServer();

            const string androidJson = """["10.0.0.8","127.0.0.1","169.254.1.2"]""";
            var androidCandidates = LanSaveUploadServer.ParseExternalLanCandidatesJson(androidJson);
            server.SetExternalLanCandidatesJson(androidJson);
            Godot.Collections.Dictionary androidStart = server.StartServer();
            if (androidCandidates.Count != 1 || androidCandidates[0] != ("10.0.0.8", "native")
                || !MatchesExternalBinding(androidStart, androidCandidates))
            {
                GD.PrintErr("LAN_UPLOAD_TEST_FAILED: Android external candidates mismatch");
                return false;
            }
            server.StopServer();

            server.SetExternalLanCandidatesJson("");
            Godot.Collections.Dictionary fallbackStart = server.StartServer();
            if (!fallbackStart["ok"].AsBool() || fallbackStart["error_code"].AsString() != "")
            {
                GD.PrintErr($"LAN_UPLOAD_TEST_FAILED: empty candidate fallback failed: {fallbackStart["error"].AsString()}");
                return false;
            }
            server.StopServer();

            // 3. WeChat in-app browser overlay + copy link fallback in generated HTML.
            string html = LanSaveUploadServer.BuildUploadPageHtml("123456");
            if (!html.Contains("MicroMessenger", StringComparison.Ordinal)
                || !html.Contains("wechatMask", StringComparison.Ordinal)
                || !html.Contains("copyUrlBtn", StringComparison.Ordinal)
                || !html.Contains("navigator.clipboard", StringComparison.Ordinal)
                || !html.Contains("execCommand", StringComparison.Ordinal)
                || !html.Contains("window.prompt", StringComparison.Ordinal))
            {
                GD.PrintErr("LAN_UPLOAD_TEST_FAILED: upload HTML missing WeChat overlay or copy fallback");
                return false;
            }
            if (!html.Contains("\"X-Upload-Token\"", StringComparison.Ordinal)
                || html.Contains("/upload?token=", StringComparison.Ordinal))
            {
                GD.PrintErr("LAN_UPLOAD_TEST_FAILED: upload HTML must authenticate POST /upload via header only");
                return false;
            }

            // 4. Binary download response headers for save export/download safety.
            string dlHeaders = LanSaveUploadServer.BuildBinaryDownloadHeaders("my ../save\\test.sav", 42);
            if (!dlHeaders.Contains("Content-Type: application/octet-stream\r\n", StringComparison.Ordinal)
                || !dlHeaders.Contains("Content-Disposition: attachment; filename=\"", StringComparison.Ordinal)
                || !dlHeaders.Contains("filename*=UTF-8''", StringComparison.Ordinal)
                || !dlHeaders.Contains("X-Content-Type-Options: nosniff\r\n", StringComparison.Ordinal)
                || !dlHeaders.Contains("Content-Length: 42\r\n", StringComparison.Ordinal)
                || dlHeaders.Contains("..", StringComparison.Ordinal))
            {
                GD.PrintErr("LAN_UPLOAD_TEST_FAILED: binary download headers validation failed");
                return false;
            }

            // 5. Auth hardening: header-only upload token, oversized body fast-fail, and 403 circuit breaker.
            server.SetExternalLanCandidatesJson("");
            Godot.Collections.Dictionary authStart = server.StartServer();
            if (!authStart["ok"].AsBool())
            {
                GD.PrintErr($"LAN_UPLOAD_TEST_FAILED: auth test server start failed: {authStart["error"].AsString()}");
                return false;
            }
            int authPort = authStart["port"].AsInt32();
            string authToken = authStart["token"].AsString();
            string emptyUpload = "POST /upload?token=" + authToken + " HTTP/1.1\r\n"
                + "Host: 127.0.0.1\r\n"
                + "Content-Type: multipart/form-data; boundary=test\r\n"
                + "Content-Length: 0\r\n"
                + "Connection: close\r\n\r\n";
            (int status, string _) = SendLanRawRequest(authPort, emptyUpload);
            if (status != 403)
            {
                GD.PrintErr($"LAN_UPLOAD_TEST_FAILED: POST /upload with query token must return 403, got {status}");
                return false;
            }

            long oversizedLength = 128L * 1024L * 1024L + 4L * 1024L * 1024L + 1L;
            string oversizedUpload = "POST /upload HTTP/1.1\r\n"
                + "Host: 127.0.0.1\r\n"
                + "X-Upload-Token: " + authToken + "\r\n"
                + "Content-Type: multipart/form-data; boundary=test\r\n"
                + $"Content-Length: {oversizedLength}\r\n"
                + "Connection: close\r\n\r\n";
            (status, _) = SendLanRawRequest(authPort, oversizedUpload);
            if (status != 413)
            {
                GD.PrintErr($"LAN_UPLOAD_TEST_FAILED: oversized upload must return 413 before body read, got {status}");
                return false;
            }

            int lastFailureStatus = 0;
            for (int attempt = 0; attempt < 10; attempt++)
            {
                string badUpload = "POST /upload HTTP/1.1\r\n"
                    + "Host: 127.0.0.1\r\n"
                    + "X-Upload-Token: invalid-token-xyz\r\n"
                    + "Content-Type: multipart/form-data; boundary=test\r\n"
                    + "Content-Length: 0\r\n"
                    + "Connection: close\r\n\r\n";
                (lastFailureStatus, _) = SendLanRawRequest(authPort, badUpload);
                int expected = attempt < 9 ? 403 : 429;
                if (lastFailureStatus != expected)
                {
                    GD.PrintErr($"LAN_UPLOAD_TEST_FAILED: auth failure #{attempt + 1} expected {expected}, got {lastFailureStatus}");
                    return false;
                }
            }
            string lockedValidUpload = "POST /upload HTTP/1.1\r\n"
                + "Host: 127.0.0.1\r\n"
                + "X-Upload-Token: " + authToken + "\r\n"
                + "Content-Type: multipart/form-data; boundary=test\r\n"
                + "Content-Length: 0\r\n"
                + "Connection: close\r\n\r\n";
            (status, _) = SendLanRawRequest(authPort, lockedValidUpload);
            if (status != 429)
            {
                GD.PrintErr($"LAN_UPLOAD_TEST_FAILED: valid token while locked must return 429, got {status}");
                return false;
            }

            server.StopServer();
            Godot.Collections.Dictionary restarted = server.StartServer();
            if (!restarted["ok"].AsBool())
            {
                GD.PrintErr("LAN_UPLOAD_TEST_FAILED: restart after auth lockout failed");
                return false;
            }
        }
        finally
        {
            try { server.StopServer(); } catch { }
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch (IOException) { }
        }

        GD.Print("LAN_UPLOAD_SERVER_TESTS_OK");
        return true;
    }

    private static (int Status, string Body) SendLanRawRequest(int port, string requestText)
    {
        using var client = new TcpClient();
        client.Connect(IPAddress.Loopback, port);
        client.ReceiveTimeout = 5000;
        using NetworkStream stream = client.GetStream();
        byte[] requestBytes = Encoding.ASCII.GetBytes(requestText);
        stream.Write(requestBytes, 0, requestBytes.Length);
        stream.Flush();

        using var response = new MemoryStream();
        byte[] buffer = new byte[8192];
        while (response.Length < 1024 * 1024)
        {
            int read;
            try
            {
                read = stream.Read(buffer, 0, buffer.Length);
            }
            catch (IOException)
            {
                break;
            }
            if (read <= 0)
            {
                break;
            }
            response.Write(buffer, 0, read);
        }

        string text = Encoding.UTF8.GetString(response.ToArray());
        int status = 0;
        if (text.StartsWith("HTTP/1.1 ", StringComparison.Ordinal) && text.Length >= 12)
        {
            int.TryParse(text.Substring(9, 3), out status);
        }
        int bodyOffset = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        string body = bodyOffset >= 0 ? text[(bodyOffset + 4)..] : "";
        return (status, body);
    }
}
