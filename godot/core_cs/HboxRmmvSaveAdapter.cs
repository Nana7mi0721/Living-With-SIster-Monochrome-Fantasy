using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Lwsmf.Core;

/// <summary>
/// Adapter for HBOX Android RPG Maker MV 1.6.1 saves (LZString Base64 + JsonEx for <c>RPG FileN</c>/<c>RPG Common</c>,
/// plain JSON + LZString for <c>RPG Global</c>, and multi-slot <c>localStorage</c> JSON bundles).
/// </summary>
public sealed partial class HboxRmmvSaveAdapter : ISaveFormatAdapter
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public const int RmmvVersionNumber = 161;
    public const string DefaultHboxTitle = "妹相随～黑白世界的缤纷冒险～彼梦精翻&彩绘";
    public const int MaxOpaqueTemplateBytes = 5 * 1024 * 1024;

    public static readonly string[] HboxLossCategories =
    [
        "map_position",
        "event_instances",
        "pc",
        "call_stack",
        "wait",
        "dialogue",
        "rng",
        "hbox_switches",
        "hbox_self_switches",
        "hbox_vars_unmapped",
        "string_vars",
        "cdata_partial",
        "pictures",
        "audio_phase",
        "se"
    ];

    private static readonly JsonWriterOptions CompactWriterOptions = new()
    {
        Indented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public string FormatId => SaveFormatIds.HboxRmmv;
    public string FormatLabel => "HBOX RPG Maker MV";
    public int ProbeOrder => 40;

    public SaveProbeResult Probe(ReadOnlySpan<byte> payload, SaveProbeContext ctx)
    {
        ReadOnlySpan<byte> trimmed = SaveFormatRegistry.SkipBomAndWhitespace(payload);
        if (trimmed.Length == 0) return SaveProbeResult.None();

        // Case 1: localStorage JSON dump bundle ({"RPG File1": "...", "RPG Common": "...", "RPG Global": "..."}).
        if (trimmed[0] == (byte)'{')
        {
            if (TryProbeBundle(trimmed, out SaveProbeResult bundleResult))
            {
                return bundleResult;
            }
            return SaveProbeResult.None();
        }

        // Case 2: single LZString Base64 payload (.rpgsave / RPG FileN / RPG Common / RPG Global).
        if (!TryDecodeAsciiPayload(trimmed, out string compressed))
        {
            return SaveProbeResult.None();
        }
        string? decompressed = LzStringCodec.DecompressFromBase64(compressed);
        if (string.IsNullOrEmpty(decompressed))
        {
            return SaveProbeResult.None();
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(decompressed);
            JsonElement root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                if (TryGetHboxDataArray(root, "variables", out JsonElement varArray)
                    || TryGetHboxDataArray(root, "switches", out _))
                {
                    int day = varArray.ValueKind == JsonValueKind.Array ? ReadIntAt(varArray, WolfIds.VarDay) : 0;
                    int hour = varArray.ValueKind == JsonValueKind.Array ? ReadIntAt(varArray, 4) : 0;
                    int minute = varArray.ValueKind == JsonValueKind.Array ? ReadIntAt(varArray, 5) : 0;
                    int gold = varArray.ValueKind == JsonValueKind.Array ? ReadIntAt(varArray, 7) : 0;
                    long frames = ReadFramesOnSave(root);
                    long secs = Math.Max(0L, frames) / 60L;
                    string summary = $"Day {day} {hour:D2}:{minute:D2} {gold}G ({secs / 3600:D2}:{(secs / 60) % 60:D2}:{secs % 60:D2})";
                    return new SaveProbeResult
                    {
                        Match = SaveMatch.Exact,
                        FormatId = FormatId,
                        FormatLabel = FormatLabel,
                        SourceVersion = RmmvVersionNumber,
                        IsSystem = false,
                        IsBundle = false,
                        Summary = summary,
                        Losses = new List<string>(HboxLossCategories)
                    };
                }
                if (root.TryGetProperty("gameVariables", out JsonElement gv) && gv.ValueKind == JsonValueKind.Object)
                {
                    return new SaveProbeResult
                    {
                        Match = SaveMatch.Exact,
                        FormatId = FormatId,
                        FormatLabel = $"{FormatLabel} (RPG Common)",
                        SourceVersion = RmmvVersionNumber,
                        IsSystem = true,
                        IsBundle = false,
                        Summary = "HBOX RPG Common shared variables (1425..1463)",
                        Losses = ["hbox_switches", "hbox_vars_unmapped"]
                    };
                }
            }
            else if (root.ValueKind == JsonValueKind.Array && LooksLikeRpgGlobal(root))
            {
                return new SaveProbeResult
                {
                    Match = SaveMatch.Exact,
                    FormatId = FormatId,
                    FormatLabel = $"{FormatLabel} (RPG Global)",
                    SourceVersion = RmmvVersionNumber,
                    IsSystem = false,
                    IsBundle = false,
                    IsImportable = false,
                    Summary = "HBOX RPG Global slot index metadata",
                    Reason = "HBOX RPG Global contains display metadata only and cannot be imported"
                };
            }
        }
        catch (JsonException)
        {
            return SaveProbeResult.None();
        }

        return SaveProbeResult.None();
    }

    public SaveImportResult Import(ReadOnlyMemory<byte> payload, SaveImportContext ctx)
    {
        ReadOnlySpan<byte> trimmed = SaveFormatRegistry.SkipBomAndWhitespace(payload.Span);
        if (trimmed.Length == 0 || !TryDecodeAsciiPayload(trimmed, out string compressed))
        {
            return SaveImportResult.Fail("invalid HBOX Base64 payload", SaveIssueKind.BadEncoding);
        }

        string? decompressed = LzStringCodec.DecompressFromBase64(compressed);
        if (string.IsNullOrEmpty(decompressed))
        {
            return SaveImportResult.Fail("LZString decompression failed for HBOX payload", SaveIssueKind.InvalidField);
        }

        if (ctx.IsSystem)
        {
            return ImportCommonJson(decompressed, ctx);
        }

        return ImportSlotJson(decompressed, ctx);
    }

    public SaveExportResult Export(SaveState state, SaveExportContext ctx)
    {
        ArgumentNullException.ThrowIfNull(state);
        try
        {
            List<string>? audioWarnings = ctx.IsSystem ? null : new List<string>();
            string json = ctx.IsSystem
                ? BuildCommonJson(state)
                : BuildSlotJson(state, audioWarnings);
            string compressed = LzStringCodec.CompressToBase64(json);
            SaveLossManifest losses = BuildExportLossManifest();
            if (audioWarnings != null && audioWarnings.Count > 0)
            {
                losses.Categories.Add("hbox_audio_stripped");
                losses.Details.AddRange(audioWarnings);
            }
            return new SaveExportResult
            {
                Ok = true,
                Payload = Encoding.ASCII.GetBytes(compressed),
                SourceVersion = RmmvVersionNumber,
                Losses = losses
            };
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or ArgumentException)
        {
            return SaveExportResult.Fail("HBOX export failed: " + ex.Message);
        }
    }

    /// <summary>Parse a single <c>RPG Common</c> JsonEx string into a system <see cref="SaveState"/>.</summary>
    public SaveImportResult ImportCommonJson(string jsonEx, SaveImportContext ctx)
    {
        if (!HboxVariableMap.TryParseCommonVariables(jsonEx, out Dictionary<int, int> commonVars, out int strippedMeta))
        {
            return SaveImportResult.Fail("HBOX RPG Common missing valid gameVariables object", SaveIssueKind.InvalidField, "gameVariables");
        }

        byte[] rawUtf8 = AtomicFileIo.Utf8NoBom.GetBytes(jsonEx);
        bool templateOmitted = rawUtf8.Length > MaxOpaqueTemplateBytes;
        string? opaqueBase64 = templateOmitted ? null : Convert.ToBase64String(rawUtf8);

        var losses = new SaveLossManifest
        {
            Categories = ["hbox_switches", "hbox_vars_unmapped"],
            Details = [$"common_vars_extracted={commonVars.Count}", $"jsonex_metadata_stripped={strippedMeta}"]
        };
        var issues = new List<SaveIssue>();
        if (templateOmitted)
        {
            losses.Categories.Add("opaque_template_omitted");
            losses.Details.Add($"opaque_template_omitted: payload {rawUtf8.Length} bytes exceeds {MaxOpaqueTemplateBytes} byte cap");
            issues.Add(new SaveIssue
            {
                Kind = SaveIssueKind.ValidationFailed,
                Field = "opaque_payload_base64",
                Severity = SaveIssueSeverity.Warning,
                Recoverable = true,
                Message = $"opaque template ({rawUtf8.Length} bytes) exceeded {MaxOpaqueTemplateBytes} byte cap and was omitted"
            });
        }

        var state = new SaveState
        {
            SavedAt = DateTime.UtcNow.ToString("o"),
            Vars = new List<int>(new int[WolfIds.VarPollMax]),
            SourceFormat = FormatId,
            SourceVersion = RmmvVersionNumber,
            OpaquePayloadBase64 = opaqueBase64,
            LossManifest = losses
        };

        List<int>? unmappedCommonIds = null;
        foreach (KeyValuePair<int, int> pair in commonVars)
        {
            if (HboxVariableMap.TryHboxToWolf(pair.Key, out int wolfId) && wolfId >= 0 && wolfId < state.Vars.Count)
            {
                state.Vars[wolfId] = pair.Value;
            }
            else if (HboxVariableMap.IsCommonVariable(pair.Key))
            {
                (unmappedCommonIds ??= new()).Add(pair.Key);
            }
        }
        if (unmappedCommonIds is { Count: > 0 })
        {
            unmappedCommonIds.Sort();
            losses.Categories.Add("unmapped_common_variable");
            losses.Details.Add($"unmapped_common_variable: {string.Join(',', unmappedCommonIds)}");
        }

        SaveMigrator.Normalize(state);
        return new SaveImportResult
        {
            Ok = true,
            State = state,
            OpaquePayload = templateOmitted ? null : rawUtf8,
            Issues = issues,
            Losses = losses,
            Provenance = new SaveProvenance
            {
                FormatId = FormatId,
                FormatLabel = $"{FormatLabel} (RPG Common)",
                SourceVersion = RmmvVersionNumber,
                IsSystem = true,
                FileName = ctx.FileName
            }
        };
    }

    /// <summary>Parse a single <c>RPG FileN</c> JsonEx string into a normalized <see cref="SaveState"/>.</summary>
    public SaveImportResult ImportSlotJson(string jsonEx, SaveImportContext ctx)
    {
        string workingJson = jsonEx;
        if (ctx.CommonVariables is { Count: > 0 })
        {
            workingJson = MergeCommonVariablesIntoSlotJson(jsonEx, ctx.CommonVariables) ?? jsonEx;
        }

        var issues = new List<SaveIssue>();
        var vars = new List<int>(WolfIds.VarPollMax);
        for (int i = 0; i < WolfIds.VarPollMax; i++) vars.Add(0);

        long playFrames = 0;
        var audioList = new List<SavedAudio>();

        try
        {
            using JsonDocument doc = JsonDocument.Parse(workingJson);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return SaveImportResult.Fail("HBOX slot JSON root must be an object", SaveIssueKind.InvalidField);
            }
            if (!TryGetHboxDataArray(root, "variables", out JsonElement varData))
            {
                return SaveImportResult.Fail("HBOX slot JSON missing variables._data array", SaveIssueKind.InvalidField, "variables._data");
            }

            // Direct 1:1 slots: 1..506 and 510..518 (never read slot 0, 507..509, or low 519..631).
            int directUpper = Math.Min(varData.GetArrayLength(), 519);
            for (int id = 1; id < directUpper; id++)
            {
                if (!HboxVariableMap.IsDirectSlot(id)) continue;
                JsonElement elem = varData[id];
                if (elem.ValueKind == JsonValueKind.Null) continue;
                if (HboxVariableMap.TryReadJsonInt(elem, out int val))
                {
                    vars[id] = val;
                }
                else
                {
                    issues.Add(new SaveIssue
                    {
                        Kind = SaveIssueKind.InvalidField,
                        Field = $"variables._data[{id}]",
                        Severity = SaveIssueSeverity.Warning,
                        Recoverable = true,
                        Message = $"non-numeric value ({elem.ValueKind}) ignored"
                    });
                }
            }

            // High-slot aliases for WOLF 519..631 (strictly 1260..1616, never low slots 519/520/529/530).
            foreach (KeyValuePair<int, int> pair in HboxVariableMap.WolfToHboxAliasTable)
            {
                int wolfId = pair.Key;
                int hboxId = pair.Value;
                if (hboxId >= varData.GetArrayLength()) continue;
                JsonElement elem = varData[hboxId];
                if (elem.ValueKind == JsonValueKind.Null) continue;
                if (HboxVariableMap.TryReadJsonInt(elem, out int val))
                {
                    vars[wolfId] = val;
                }
                else
                {
                    issues.Add(new SaveIssue
                    {
                        Kind = SaveIssueKind.InvalidField,
                        Field = $"variables._data[{hboxId}]",
                        Severity = SaveIssueSeverity.Warning,
                        Recoverable = true,
                        Message = $"non-numeric alias for WOLF var[{wolfId}] ignored"
                    });
                }
            }

            // Cross-check party._gold against var[7].
            if (root.TryGetProperty("party", out JsonElement party)
                && party.ValueKind == JsonValueKind.Object
                && party.TryGetProperty("_gold", out JsonElement goldProp)
                && HboxVariableMap.TryReadJsonInt(goldProp, out int partyGold))
            {
                bool hasVar7 = varData.GetArrayLength() > 7 && varData[7].ValueKind != JsonValueKind.Null;
                if (!hasVar7)
                {
                    vars[7] = partyGold;
                }
                else if (partyGold != vars[7])
                {
                    issues.Add(new SaveIssue
                    {
                        Kind = SaveIssueKind.InvalidField,
                        Field = "party._gold",
                        Severity = SaveIssueSeverity.Warning,
                        Recoverable = true,
                        Message = $"party._gold ({partyGold}) differs from var[7] ({vars[7]}); keeping var[7]"
                    });
                }
            }

            playFrames = ReadFramesOnSave(root);
            ExtractHboxAudio(root, "_bgmOnSave", 0, audioList, issues);
            ExtractHboxAudio(root, "_bgsOnSave", 1, audioList, issues);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or EncoderFallbackException)
        {
            return SaveImportResult.Fail("malformed HBOX JSON: " + ex.Message, SaveIssueKind.InvalidField);
        }

        byte[] templateBytes;
        try
        {
            templateBytes = StrictUtf8.GetBytes(workingJson);
        }
        catch (EncoderFallbackException)
        {
            return SaveImportResult.Fail("HBOX JSON contains invalid UTF-16 surrogate", SaveIssueKind.BadEncoding);
        }
        bool templateOmitted = templateBytes.Length > MaxOpaqueTemplateBytes;
        string? opaqueBase64 = templateOmitted
            ? null
            : Convert.ToBase64String(templateBytes);

        var losses = new SaveLossManifest
        {
            Categories = new List<string>(HboxLossCategories),
            Details =
            [
                "vars_unmapped: WOLF 0, 507..509, 632..799 and unmapped 519..631 (559/564/585/590..593/597/599) not mapped",
                "hbox_switches: 651 MV switches preserved only in opaque HBOX template",
                "map_position: cross-engine import lands in safe bedroom (1005/SampleMapA.mps 0,0)"
            ]
        };
        if (templateOmitted)
        {
            losses.Categories.Add("opaque_template_omitted");
            losses.Details.Add($"opaque_template_omitted: payload {templateBytes.Length} bytes exceeds {MaxOpaqueTemplateBytes} byte cap");
            issues.Add(new SaveIssue
            {
                Kind = SaveIssueKind.ValidationFailed,
                Field = "opaque_payload_base64",
                Severity = SaveIssueSeverity.Warning,
                Recoverable = true,
                Message = $"opaque template ({templateBytes.Length} bytes) exceeded {MaxOpaqueTemplateBytes} byte cap and was omitted"
            });
        }

        var state = new SaveState
        {
            SavedAt = DateTime.UtcNow.ToString("o"),
            PlayFrames = playFrames,
            MapId = ctx.MapId,
            MapFile = ctx.MapFile,
            LeaderX = 0,
            LeaderY = 0,
            Facing = 2,
            Vars = vars,
            SysVars = new List<int>(LegacySaveExporter.DefaultRetailSysVars),
            Audio = audioList,
            SourceFormat = FormatId,
            SourceVersion = RmmvVersionNumber,
            OpaquePayloadBase64 = opaqueBase64,
            LossManifest = losses
        };

        // Keep new-game setup event 0 disabled so safe bedroom landing never resets progress to Day 1.
        state.MapEvents.Add(new SavedMapEvent
        {
            Id = 0,
            Active = null,
            InstanceId = null,
            Runs = false,
            Starts = 1,
            StartsOnPage = 1,
            Self = new EventSelfVars { Id = 0, NumMap = new Dictionary<int, int> { [100] = 1 } }
        });
        state.SelfVars.Add(new EventSelfVars
        {
            Id = 0,
            NumMap = new Dictionary<int, int> { [100] = 1 }
        });

        var audit = new SaveAuditReport { SourceKind = SaveAuditSource.RetailImport };
        SaveMigrator.Normalize(state, audit);
        SaveMigrator.ApplyRetailPostLoadTriggerIfNeeded(state, audit);
        SaveMigrator.InspectSuspiciousLocks(state.Vars, audit);

        if (!SaveSlotStore.ValidateSaveState(state, out string validationError))
        {
            return SaveImportResult.Fail("converted HBOX save failed validation: " + validationError, SaveIssueKind.ValidationFailed);
        }

        return new SaveImportResult
        {
            Ok = true,
            State = state,
            Audit = audit,
            Issues = issues,
            Losses = losses,
            OpaquePayload = templateOmitted ? null : templateBytes,
            Provenance = new SaveProvenance
            {
                FormatId = FormatId,
                FormatLabel = FormatLabel,
                SourceVersion = RmmvVersionNumber,
                IsSystem = false,
                FileName = ctx.FileName
            }
        };
    }

    /// <summary>
    /// Parse an HBOX <c>localStorage</c> JSON dump (<c>RPG File1..20</c>, <c>RPG Common</c>, <c>RPG Global</c>).
    /// </summary>
    public static bool TryParseBundle(string jsonText, out Dictionary<int, string> slotPayloads, out string? commonPayload) =>
        TryParseBundle(jsonText, out slotPayloads, out commonPayload, out _);

    /// <summary>
    /// Parse an HBOX <c>localStorage</c> JSON dump including optional <c>RPG Global</c> payload.
    /// </summary>
    public static bool TryParseBundle(
        string jsonText,
        out Dictionary<int, string> slotPayloads,
        out string? commonPayload,
        out string? globalPayload)
    {
        slotPayloads = new Dictionary<int, string>();
        commonPayload = null;
        globalPayload = null;
        if (string.IsNullOrWhiteSpace(jsonText)) return false;

        try
        {
            using JsonDocument doc = JsonDocument.Parse(jsonText);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;
            bool sawAnyRpgKey = false;
            foreach (JsonProperty prop in doc.RootElement.EnumerateObject())
            {
                if (prop.Value.ValueKind != JsonValueKind.String) continue;
                string? value = prop.Value.GetString();
                if (string.IsNullOrEmpty(value)) continue;

                if (prop.Name.Equals("RPG Common", StringComparison.Ordinal))
                {
                    commonPayload = value;
                    sawAnyRpgKey = true;
                }
                else if (prop.Name.Equals("RPG Global", StringComparison.Ordinal))
                {
                    globalPayload = value;
                    sawAnyRpgKey = true;
                }
                else if (TryParseRpgFileSlotKey(prop.Name, out int slot))
                {
                    slotPayloads[slot] = value;
                    sawAnyRpgKey = true;
                }
            }
            return sawAnyRpgKey;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>Parse LZString-compressed (or raw JSON) <c>global.rpgsave</c> / <c>RPG Global</c> into a 1-based slot -> playtime seconds map.</summary>
    public static Dictionary<int, long> ParseGlobalPlaytimeSeconds(string? globalPayload)
    {
        if (string.IsNullOrWhiteSpace(globalPayload)) return new Dictionary<int, long>();
        string trimmed = globalPayload.Trim();
        string? json = LzStringCodec.DecompressFromBase64(trimmed);
        if (string.IsNullOrEmpty(json) && (trimmed[0] == '[' || trimmed[0] == '{'))
        {
            json = trimmed;
        }
        return ParseGlobalPlaytimeSecondsFromJson(json);
    }

    internal static Dictionary<int, long> ParseGlobalPlaytimeSecondsFromJson(string? globalJson)
    {
        var result = new Dictionary<int, long>();
        if (string.IsNullOrWhiteSpace(globalJson)) return result;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(globalJson);
            JsonElement arrayElem = doc.RootElement;
            if (arrayElem.ValueKind == JsonValueKind.Object && arrayElem.TryGetProperty("@a", out JsonElement wrapped))
            {
                arrayElem = wrapped;
            }
            if (arrayElem.ValueKind != JsonValueKind.Array) return result;

            int idx = 0;
            foreach (JsonElement elem in arrayElem.EnumerateArray())
            {
                if (idx >= 1
                    && elem.ValueKind == JsonValueKind.Object
                    && elem.TryGetProperty("playtime", out JsonElement ptProp)
                    && TryParsePlaytimeSeconds(ptProp, out long secs)
                    && secs > 0)
                {
                    result[idx] = secs;
                }
                idx++;
            }
        }
        catch (JsonException)
        {
        }
        return result;
    }

    /// <summary>
    /// Build plain JSON (<c>JSON.stringify</c>, NOT JsonEx) for <c>RPG Global</c> slot metadata.
    /// </summary>
    public static string BuildGlobalJson(IReadOnlyDictionary<int, SaveState> slots)
    {
        int maxSlot = 0;
        foreach (int slot in slots.Keys)
        {
            if (slot is >= 1 and <= 20 && slot > maxSlot) maxSlot = slot;
        }

        using var ms = new MemoryStream(1024);
        using (var writer = new Utf8JsonWriter(ms, CompactWriterOptions))
        {
            writer.WriteStartArray();
            writer.WriteNullValue(); // Index 0 is always null in RPG Maker MV globalInfo.
            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            for (int slot = 1; slot <= maxSlot; slot++)
            {
                if (!slots.TryGetValue(slot, out SaveState? state) || state == null)
                {
                    writer.WriteNullValue();
                    continue;
                }
                int Var(int id) => state.Vars != null && id < state.Vars.Count ? state.Vars[id] : 0;
                long secs = Math.Max(0L, state.PlayFrames) / 60L;
                string playtime = $"{secs / 3600:D2}:{(secs / 60) % 60:D2}:{secs % 60:D2}";

                writer.WriteStartObject();
                writer.WriteString("globalId", "RPGMV");
                writer.WriteString("title", DefaultHboxTitle);
                writer.WritePropertyName("characters");
                writer.WriteStartArray();
                writer.WriteStartArray();
                writer.WriteStringValue("");
                writer.WriteNumberValue(0);
                writer.WriteEndArray();
                writer.WriteEndArray();
                writer.WritePropertyName("faces");
                writer.WriteStartArray();
                writer.WriteStartArray();
                writer.WriteStringValue("1");
                writer.WriteNumberValue(6);
                writer.WriteEndArray();
                writer.WriteEndArray();
                writer.WriteString("playtime", playtime);
                writer.WriteNumber("timestamp", nowMs);
                writer.WriteString("katagaki", "");
                writer.WriteString("katagaki2", "");
                writer.WriteNumber("hard", Var(216));
                writer.WriteNumber("keikanissu", Var(160));
                writer.WriteNumber("youbi", Var(6));
                writer.WriteNumber("jikan", Var(4));
                writer.WriteNumber("dlchen", Var(558));
                writer.WriteNumber("storyend", Var(492));
                writer.WriteNumber("akatuki", Var(533));
                writer.WriteNumber("onsen", Var(494));
                writer.WriteNumber("gradeVariable", Var(499));
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
        }
        return ms.TryGetBuffer(out ArraySegment<byte> seg)
            ? StrictUtf8.GetString(seg.AsSpan())
            : StrictUtf8.GetString(ms.ToArray());
    }

    /// <summary>Encode <c>RPG Global</c> plain JSON with LZString Base64.</summary>
    public static string EncodeGlobalPayload(IReadOnlyDictionary<int, SaveState> slots) =>
        LzStringCodec.CompressToBase64(BuildGlobalJson(slots));

    /// <summary>Build JsonEx string for <c>RPG Common</c> preserving or synthesizing all 31 shared variable IDs.</summary>
    public static string BuildCommonJson(SaveState? systemState, IReadOnlyDictionary<int, int>? overrides = null)
    {
        var values = new Dictionary<int, int>(HboxVariableMap.CommonVariableIds.Length);
        // Slot templates only fill gaps. An explicit zero in RPG Common resets shared progress.
        foreach (int id in HboxVariableMap.CommonVariableIds) values[id] = overrides?.GetValueOrDefault(id) ?? 0;

        if (systemState != null
            && SaveCodec.TryDecodeBase64Bounded(systemState.OpaquePayloadBase64, SaveCodec.MaxSaveBytes, out byte[] rawBytes)
            && rawBytes.Length > 0)
        {
            try
            {
                string rawJson = StrictUtf8.GetString(rawBytes);
                if (HboxVariableMap.TryParseCommonVariables(rawJson, out Dictionary<int, int> existing, out _))
                {
                    foreach (KeyValuePair<int, int> pair in existing)
                    {
                        if (HboxVariableMap.IsCommonVariable(pair.Key)) values[pair.Key] = pair.Value;
                    }
                }
            }
            catch (DecoderFallbackException)
            {
            }
        }

        using var ms = new MemoryStream(512);
        using (var writer = new Utf8JsonWriter(ms, CompactWriterOptions))
        {
            writer.WriteStartObject();
            writer.WritePropertyName("gameSwitches");
            writer.WriteStartObject();
            writer.WriteNumber("@c", 2);
            writer.WriteEndObject();
            writer.WritePropertyName("gameVariables");
            writer.WriteStartObject();
            foreach (int id in HboxVariableMap.CommonVariableIds)
            {
                writer.WriteNumber(id.ToString(), values[id]);
            }
            writer.WriteNumber("@c", 3);
            writer.WriteEndObject();
            writer.WriteNumber("@c", 1);
            writer.WriteEndObject();
        }
        return ms.TryGetBuffer(out ArraySegment<byte> seg)
            ? StrictUtf8.GetString(seg.AsSpan())
            : StrictUtf8.GetString(ms.ToArray());
    }

    /// <summary>Encode <c>RPG Common</c> JsonEx string with LZString Base64.</summary>
    public static string EncodeCommonPayload(SaveState? systemState, IReadOnlyDictionary<int, int>? overrides = null) =>
        LzStringCodec.CompressToBase64(BuildCommonJson(systemState, overrides));

    /// <summary>Collect fallback <c>RPG Common</c> variable values (1425..1463) across slots 1..20.</summary>
    internal static Dictionary<int, int> CollectCommonOverrides(IReadOnlyDictionary<int, SaveState> slots)
    {
        var commonOverrides = new Dictionary<int, int>();
        foreach (KeyValuePair<int, SaveState> pair in slots)
        {
            if (pair.Key is < 1 or > 20 || pair.Value == null) continue;
            ExtractCommonVarsFromSlotTemplate(pair.Value, commonOverrides);
        }
        return commonOverrides;
    }

    /// <summary>Build a multi-slot <c>hbox_localstorage.json</c> bundle string containing RPG FileN, RPG Global, and RPG Common.</summary>
    public static string BuildLocalStorageBundleJson(
        IReadOnlyDictionary<int, SaveState> slots,
        SaveState? systemState,
        out int exportedSlotCount)
    {
        var compressedSlots = new Dictionary<int, string>(slots.Count);
        foreach (KeyValuePair<int, SaveState> pair in slots)
        {
            if (pair.Key is < 1 or > 20 || pair.Value == null) continue;
            compressedSlots[pair.Key] = LzStringCodec.CompressToBase64(BuildSlotJson(pair.Value));
        }
        Dictionary<int, int> commonOverrides = CollectCommonOverrides(slots);
        string globalPayload = EncodeGlobalPayload(slots);
        string commonPayload = EncodeCommonPayload(systemState, commonOverrides);
        exportedSlotCount = compressedSlots.Count;
        return BuildLocalStorageBundleJsonFromCompressed(compressedSlots, globalPayload, commonPayload);
    }

    internal static string BuildLocalStorageBundleJsonFromCompressed(
        IReadOnlyDictionary<int, string> compressedSlots,
        string compressedGlobal,
        string compressedCommon)
    {
        var bundle = new Dictionary<string, string>(compressedSlots.Count + 2);
        foreach (KeyValuePair<int, string> pair in compressedSlots)
        {
            if (pair.Key is < 1 or > 20 || string.IsNullOrEmpty(pair.Value)) continue;
            bundle[$"RPG File{pair.Key}"] = pair.Value;
        }
        bundle["RPG Global"] = compressedGlobal;
        bundle["RPG Common"] = compressedCommon;
        return JsonSerializer.Serialize(bundle, LwsmfJsonContext.SaveIndented.DictionaryStringString);
    }

    private bool TryProbeBundle(ReadOnlySpan<byte> trimmedUtf8, out SaveProbeResult result)
    {
        result = SaveProbeResult.None();
        string jsonText;
        try
        {
            jsonText = new UTF8Encoding(false, true).GetString(trimmedUtf8);
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
        if (!TryParseBundle(jsonText, out Dictionary<int, string> slotPayloads, out string? commonPayload))
        {
            return false;
        }

        // Verify at least one entry actually decompresses into valid MV JSON within the shared 32 MiB bundle budget.
        var validSlots = new List<int>(slotPayloads.Count);
        long totalDecompressedBytes = 0;
        foreach (KeyValuePair<int, string> pair in slotPayloads)
        {
            if (!RetailSaveTransfer.TryDecompressWithinBundleBudget(pair.Value, ref totalDecompressedBytes, out string? dec, out string budgetErr))
            {
                if (!string.IsNullOrEmpty(budgetErr))
                    return false;
                continue;
            }
            try
            {
                using JsonDocument doc = JsonDocument.Parse(dec!);
                if (doc.RootElement.ValueKind == JsonValueKind.Object
                    && TryGetHboxDataArray(doc.RootElement, "variables", out _))
                {
                    validSlots.Add(pair.Key);
                }
            }
            catch (JsonException)
            {
            }
        }
        validSlots.Sort();

        bool hasValidCommon = false;
        if (!string.IsNullOrEmpty(commonPayload))
        {
            if (!RetailSaveTransfer.TryDecompressWithinBundleBudget(commonPayload, ref totalDecompressedBytes, out string? decCommon, out string commonBudgetErr))
            {
                if (!string.IsNullOrEmpty(commonBudgetErr))
                    return false;
            }
            else
            {
                hasValidCommon = HboxVariableMap.TryParseCommonVariables(decCommon!, out _, out _);
            }
        }

        if (validSlots.Count == 0 && !hasValidCommon) return false;

        string summary = validSlots.Count > 0
            ? $"HBOX localStorage bundle ({validSlots.Count} slot(s){(hasValidCommon ? " + RPG Common" : "")})"
            : "HBOX localStorage bundle (RPG Common only)";
        result = new SaveProbeResult
        {
            Match = SaveMatch.Exact,
            FormatId = FormatId,
            FormatLabel = $"{FormatLabel} Bundle",
            SourceVersion = RmmvVersionNumber,
            IsSystem = validSlots.Count == 0 && hasValidCommon,
            IsBundle = true,
            BundleSlots = validSlots.ToArray(),
            Summary = summary,
            Losses = new List<string>(HboxLossCategories)
        };
        return true;
    }

    private static bool TryParseRpgFileSlotKey(string key, out int slot)
    {
        slot = 0;
        const string prefix = "RPG File";
        if (!key.StartsWith(prefix, StringComparison.Ordinal)) return false;
        ReadOnlySpan<char> suffix = key.AsSpan(prefix.Length);
        if (suffix.Length == 0 || suffix.Length > 2) return false;
        for (int i = 0; i < suffix.Length; i++)
        {
            if (suffix[i] is < '0' or > '9') return false;
        }
        return int.TryParse(suffix, NumberStyles.Integer, CultureInfo.InvariantCulture, out slot) && slot is >= 1 and <= 20;
    }

    private static bool TryDecodeAsciiPayload(ReadOnlySpan<byte> span, out string text)
    {
        text = "";
        for (int i = 0; i < span.Length; i++)
        {
            byte b = span[i];
            if (b == 0 || b > 0x7F) return false;
        }
        text = Encoding.ASCII.GetString(span);
        return true;
    }

    private static bool LooksLikeRpgGlobal(JsonElement arrayRoot)
    {
        foreach (JsonElement elem in arrayRoot.EnumerateArray())
        {
            if (elem.ValueKind == JsonValueKind.Null) continue;
            if (elem.ValueKind == JsonValueKind.Object
                && (elem.TryGetProperty("globalId", out _)
                    || elem.TryGetProperty("title", out _)
                    || elem.TryGetProperty("playtime", out _)))
            {
                return true;
            }
            return false;
        }
        return false;
    }

    private static SaveLossManifest BuildExportLossManifest() => new()
    {
        Categories = ["hbox_vars_unmapped", "string_vars", "cdata_partial", "pictures", "event_instances"],
        Details =
        [
            "WOLF 0, 507..509, 632..799 and unmapped 519..631 omitted from HBOX variables._data",
            "Low slots 519..631 left untouched; mapped WOLF 519..631 written to high-slot aliases 1260..1616"
        ]
    };
}
