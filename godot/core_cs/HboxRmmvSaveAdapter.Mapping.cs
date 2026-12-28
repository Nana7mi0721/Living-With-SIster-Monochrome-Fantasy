using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Lwsmf.Core;

public sealed partial class HboxRmmvSaveAdapter
{
    /// <summary>Build a JsonEx slot string by patching a preserved HBOX template or synthesizing a clean minimal MV save.</summary>
    public static string BuildSlotJson(SaveState state) => BuildSlotJson(state, null);

    internal static string BuildSlotJson(SaveState state, List<string>? audioWarnings)
    {
        if (TryPatchTemplate(state, out string patched))
        {
            return patched;
        }
        return BuildMinimalJsonExSlot(state, audioWarnings);
    }

    private static bool TryPatchTemplate(SaveState state, out string resultJson)
    {
        resultJson = "";
        if (string.IsNullOrEmpty(state.OpaquePayloadBase64)) return false;
        if (!SaveCodec.TryDecodeBase64Bounded(state.OpaquePayloadBase64, SaveCodec.MaxSaveBytes, out byte[] raw)
            || raw.Length == 0)
        {
            return false;
        }

        string templateText;
        try
        {
            templateText = new UTF8Encoding(false, true).GetString(raw);
        }
        catch (DecoderFallbackException)
        {
            return false;
        }

        JsonNode? parsed;
        try
        {
            parsed = JsonNode.Parse(templateText);
        }
        catch (JsonException)
        {
            return false;
        }
        if (parsed is not JsonObject root) return false;
        if (!TryGetMutableHboxDataArray(root, "variables", out JsonArray? varData) || varData == null)
        {
            return false;
        }

        PatchMappedVariables(varData, state.Vars);

        if (root["party"] is JsonObject party)
        {
            int gold = state.Vars != null && state.Vars.Count > 7 ? state.Vars[7] : 0;
            party["_gold"] = gold;
        }
        if (root["system"] is JsonObject system)
        {
            system["_framesOnSave"] = Math.Max(0L, state.PlayFrames);
        }

        resultJson = WriteJsonNodeCompact(root);
        return true;
    }

    private static string BuildMinimalJsonExSlot(SaveState state, List<string>? audioWarnings = null)
    {
        int nextC = 1;
        int NextId() => nextC++;

        int rootId = NextId();

        var switchesArr = new JsonArray();
        for (int i = 0; i < HboxVariableMap.HboxSwitchSlotCount; i++) switchesArr.Add(null);
        // Switch 429 triggers HBOX's sole autorun common event (CE595), which self-disarms and calls CE325 + CE232
        // to render the bedroom, sister, buttons, and HUD after Map001 reloads.
        if (switchesArr.Count > 429)
        {
            switchesArr[429] = true;
        }

        var varsArr = new JsonArray();
        for (int i = 0; i < HboxVariableMap.HboxVariableSlotCount; i++) varsArr.Add(null);
        PatchMappedVariables(varsArr, state.Vars);
        // Without a preserved HBOX picture/interpreter snapshot, cross-engine saves must land in the safe bedroom
        // (var[69]=1, var[64]=0, var[65]=0) with mid-scene parallel flags cleared so CE325 renders cleanly.
        varsArr[9] = 0;
        varsArr[60] = 0;
        varsArr[62] = 0;
        varsArr[64] = 0;
        varsArr[65] = 0;
        varsArr[68] = 0;
        varsArr[69] = 1;
        varsArr[123] = 0;
        varsArr[124] = 0;
        varsArr[165] = 0;
        varsArr[302] = 0;
        varsArr[437] = 0;
        varsArr[460] = 0;

        int gold = state.Vars != null && state.Vars.Count > 7 ? state.Vars[7] : 0;
        (JsonNode? bgmOnSave, JsonNode? bgsOnSave) = BuildHboxAudioNodes(state.Audio, audioWarnings);

        var root = new JsonObject
        {
            ["system"] = new JsonObject
            {
                ["@"] = "Game_System",
                ["@c"] = NextId(),
                ["_saveEnabled"] = true,
                ["_menuEnabled"] = false,
                ["_encounterEnabled"] = true,
                ["_formationEnabled"] = true,
                ["_battleCount"] = 0,
                ["_winCount"] = 0,
                ["_escapeCount"] = 0,
                ["_saveCount"] = 1,
                // Zero versionId differs from HBOX System.json (56865138), forcing Scene_Load.reloadMapIfUpdated()
                // to rebuild Map001 events and parallel common events cleanly on load.
                ["_versionId"] = 0,
                ["_framesOnSave"] = Math.Max(0L, state.PlayFrames),
                ["_bgmOnSave"] = bgmOnSave,
                ["_bgsOnSave"] = bgsOnSave,
                ["_windowTone"] = null,
                ["_battleBgm"] = null,
                ["_victoryMe"] = null,
                ["_defeatMe"] = null,
                ["_savedBgm"] = null,
                ["_walkingBgm"] = null,
                ["disableFastForward"] = false
            },
            ["screen"] = new JsonObject
            {
                ["@"] = "Game_Screen",
                ["@c"] = NextId(),
                ["_brightness"] = 255,
                ["_fadeOutDuration"] = 0,
                ["_fadeInDuration"] = 0,
                ["_tone"] = new JsonArray(0, 0, 0, 0),
                ["_toneTarget"] = new JsonArray(0, 0, 0, 0),
                ["_toneDuration"] = 0,
                ["_flashColor"] = new JsonArray(0, 0, 0, 0),
                ["_flashDuration"] = 0,
                ["_shakePower"] = 0,
                ["_shakeSpeed"] = 0,
                ["_shakeDuration"] = 0,
                ["_shakeDirection"] = 1,
                ["_shake"] = 0,
                ["_zoomX"] = 0,
                ["_zoomY"] = 0,
                ["_zoomScale"] = 1,
                ["_zoomScaleTarget"] = 1,
                ["_zoomDuration"] = 0,
                ["_weatherType"] = "none",
                ["_weatherPower"] = 0,
                ["_weatherPowerTarget"] = 0,
                ["_weatherDuration"] = 0,
                ["_pictures"] = new JsonArray((JsonNode?)null),
                // PictureCallCommon + PictureAnimation plugin fields initialized in Game_Screen.initialize.
                ["_pictureCidArray"] = new JsonArray(),
                ["_pictureSidArray"] = new JsonArray(),
                ["_picturePidArray"] = new JsonArray(),
                ["_pictureTransparentArray"] = new JsonArray(),
                ["_paCellNumber"] = 1,
                ["_paFrameNumber"] = 1,
                ["_paDirection"] = "",
                ["_paFadeDuration"] = 0,
                ["_paSounds"] = null
            },
            ["timer"] = new JsonObject
            {
                ["@"] = "Game_Timer",
                ["@c"] = NextId(),
                ["_frames"] = 0,
                ["_working"] = false
            },
            ["switches"] = new JsonObject
            {
                ["@"] = "Game_Switches",
                ["@c"] = NextId(),
                ["_data"] = switchesArr
            },
            ["variables"] = new JsonObject
            {
                ["@"] = "Game_Variables",
                ["@c"] = NextId(),
                ["_data"] = varsArr
            },
            ["selfSwitches"] = new JsonObject
            {
                ["@"] = "Game_SelfSwitches",
                ["@c"] = NextId(),
                ["_data"] = new JsonObject
                {
                    // Marks Map001 Ev1 (new-game initialization) complete so cross-engine loads never reset progress.
                    ["1,1,A"] = true,
                    ["@c"] = NextId()
                }
            },
            ["actors"] = new JsonObject
            {
                ["@"] = "Game_Actors",
                ["@c"] = NextId(),
                ["_data"] = new JsonArray((JsonNode?)null, BuildDefaultHboxActor(NextId))
            },
            ["party"] = new JsonObject
            {
                ["@"] = "Game_Party",
                ["@c"] = NextId(),
                ["_inBattle"] = false,
                ["_gold"] = gold,
                ["_steps"] = 0,
                ["_lastItem"] = BuildHboxGameItem("", 0, NextId),
                ["_menuActorId"] = 0,
                ["_targetActorId"] = 0,
                ["_actors"] = new JsonArray(1),
                ["_items"] = new JsonObject { ["@c"] = NextId() },
                ["_weapons"] = new JsonObject { ["@c"] = NextId() },
                ["_armors"] = new JsonObject { ["@c"] = NextId() },
                // FTKR_PopupSpriteMessage plugin storage initialized in Game_Party.initialize.
                ["_psmMessage"] = new JsonArray()
            },
            ["map"] = new JsonObject
            {
                ["@"] = "Game_Map",
                ["@c"] = NextId(),
                ["_interpreter"] = new JsonObject
                {
                    ["@"] = "Game_Interpreter",
                    ["@c"] = NextId(),
                    ["_depth"] = 0,
                    ["_mapId"] = 1,
                    ["_eventId"] = 0,
                    ["_list"] = null,
                    ["_index"] = 0,
                    ["_waitCount"] = 0,
                    ["_waitMode"] = "",
                    ["_comments"] = "",
                    ["_character"] = null,
                    ["_childInterpreter"] = null,
                    ["_branch"] = new JsonObject { ["@c"] = NextId() },
                    ["_params"] = new JsonArray(),
                    ["_indent"] = 0,
                    ["_frameCount"] = 0,
                    ["_freezeChecker"] = 0
                },
                ["_mapId"] = 1,
                ["_tilesetId"] = 1,
                ["_events"] = new JsonArray((JsonNode?)null),
                ["_commonEvents"] = new JsonArray(),
                ["_vehicles"] = new JsonArray(
                    BuildHboxVehicle("boat", 0, 4, 1, NextId),
                    BuildHboxVehicle("ship", 1, 5, 1, NextId),
                    BuildHboxVehicle("airship", 3, 6, 0, NextId)),
                ["_displayX"] = 0,
                ["_displayY"] = 0,
                ["_nameDisplay"] = true,
                ["_scrollDirection"] = 2,
                ["_scrollRest"] = 0,
                ["_scrollSpeed"] = 4,
                ["_parallaxName"] = "",
                ["_parallaxZero"] = false,
                ["_parallaxLoopX"] = false,
                ["_parallaxLoopY"] = false,
                ["_parallaxSx"] = 0,
                ["_parallaxSy"] = 0,
                ["_parallaxX"] = 0,
                ["_parallaxY"] = 0,
                ["_battleback1Name"] = null,
                ["_battleback2Name"] = null,
                ["_needsRefresh"] = false,
                ["tileEvents"] = new JsonArray(),
                ["_spriteRequest"] = null,
                ["_delSpriteRequest"] = false
            },
            ["player"] = BuildDefaultHboxPlayer(NextId),
            ["@c"] = rootId
        };

        return WriteJsonNodeCompact(root);
    }

    private static JsonObject BuildHboxGameItem(string dataClass, int itemId, Func<int> nextId) => new()
    {
        ["@"] = "Game_Item",
        ["@c"] = nextId(),
        ["_dataClass"] = dataClass,
        ["_itemId"] = itemId
    };

    private static JsonObject BuildDefaultHboxActor(Func<int> nextId) => new()
    {
        ["@"] = "Game_Actor",
        ["@c"] = nextId(),
        ["_hp"] = 450,
        ["_mp"] = 90,
        ["_tp"] = 0,
        ["_hidden"] = false,
        ["_paramPlus"] = new JsonArray(0, 0, 0, 0, 0, 0, 0, 0),
        ["_states"] = new JsonArray(),
        ["_stateTurns"] = new JsonObject { ["@c"] = nextId() },
        ["_stateSteps"] = new JsonObject { ["@c"] = nextId() },
        ["_buffs"] = new JsonArray(0, 0, 0, 0, 0, 0, 0, 0),
        ["_buffTurns"] = new JsonArray(0, 0, 0, 0, 0, 0, 0, 0),
        ["_actions"] = new JsonArray(),
        ["_speed"] = 0,
        ["_result"] = new JsonObject
        {
            ["@"] = "Game_ActionResult",
            ["@c"] = nextId(),
            ["used"] = false,
            ["missed"] = false,
            ["evaded"] = false,
            ["physical"] = false,
            ["drain"] = false,
            ["critical"] = false,
            ["success"] = false,
            ["hpAffected"] = false,
            ["hpDamage"] = 0,
            ["mpDamage"] = 0,
            ["tpDamage"] = 0,
            ["addedStates"] = new JsonArray(),
            ["removedStates"] = new JsonArray(),
            ["addedBuffs"] = new JsonArray(),
            ["addedDebuffs"] = new JsonArray(),
            ["removedBuffs"] = new JsonArray()
        },
        ["_actionState"] = "",
        ["_lastTargetIndex"] = 0,
        ["_animations"] = new JsonArray(),
        ["_damagePopup"] = false,
        ["_effectType"] = null,
        ["_motionType"] = null,
        ["_weaponImageId"] = 0,
        ["_motionRefresh"] = false,
        ["_selected"] = false,
        ["_actorId"] = 1,
        ["_name"] = "いもうと",
        ["_nickname"] = "",
        ["_classId"] = 1,
        ["_level"] = 1,
        ["_characterName"] = "",
        ["_characterIndex"] = 0,
        ["_faceName"] = "1",
        ["_faceIndex"] = 6,
        ["_battlerName"] = "",
        ["_exp"] = new JsonObject { ["1"] = 0, ["@c"] = nextId() },
        ["_skills"] = new JsonArray(8, 10),
        ["_equips"] = new JsonArray(
            BuildHboxGameItem("weapon", 1, nextId),
            BuildHboxGameItem("armor", 1, nextId),
            BuildHboxGameItem("armor", 2, nextId),
            BuildHboxGameItem("armor", 3, nextId),
            BuildHboxGameItem("armor", 0, nextId)),
        ["_actionInputIndex"] = 0,
        ["_lastMenuSkill"] = BuildHboxGameItem("", 0, nextId),
        ["_lastBattleSkill"] = BuildHboxGameItem("", 0, nextId),
        ["_lastCommandSymbol"] = "",
        ["_profile"] = ""
    };

    private static JsonObject BuildHboxCharacterBase(
        int x, int y, int moveSpeed, int direction, int priorityType,
        string charName, int charIndex, bool walkAnime, bool through, Func<int> nextId) => new()
        {
            ["_x"] = x,
            ["_y"] = y,
            ["_realX"] = x,
            ["_realY"] = y,
            ["_moveSpeed"] = moveSpeed,
            ["_moveFrequency"] = 6,
            ["_opacity"] = 255,
            ["_blendMode"] = 0,
            ["_direction"] = direction,
            ["_pattern"] = 1,
            ["_priorityType"] = priorityType,
            ["_tileId"] = 0,
            ["_characterName"] = charName,
            ["_characterIndex"] = charIndex,
            ["_isObjectCharacter"] = null,
            ["_walkAnime"] = walkAnime,
            ["_stepAnime"] = false,
            ["_directionFix"] = false,
            ["_through"] = through,
            ["_transparent"] = true,
            ["_bushDepth"] = 0,
            ["_animationId"] = 0,
            ["_balloonId"] = 0,
            ["_animationPlaying"] = false,
            ["_balloonPlaying"] = false,
            ["_animationCount"] = 0,
            ["_stopCount"] = 0,
            ["_jumpCount"] = 0,
            ["_jumpPeak"] = 0,
            ["_movementSuccess"] = true,
            ["_moveRouteForcing"] = false,
            ["_moveRoute"] = null,
            ["_moveRouteIndex"] = 0,
            ["_originalMoveRoute"] = null,
            ["_originalMoveRouteIndex"] = 0,
            ["_waitCount"] = 0,
            ["@c"] = nextId()
        };

    private static JsonObject BuildHboxVehicle(
        string type, int charIndex, int moveSpeed, int priorityType, Func<int> nextId)
    {
        JsonObject obj = BuildHboxCharacterBase(0, 0, moveSpeed, 4, priorityType, "Vehicle", charIndex, false, false, nextId);
        obj["_type"] = type;
        obj["_mapId"] = 0;
        obj["_altitude"] = 0;
        obj["_driving"] = false;
        obj["_bgm"] = null;
        obj["@"] = "Game_Vehicle";
        return obj;
    }

    private static JsonObject BuildHboxFollower(int memberIndex, Func<int> nextId)
    {
        JsonObject obj = BuildHboxCharacterBase(8, 6, 4, 2, 1, "", 0, true, true, nextId);
        obj["_memberIndex"] = memberIndex;
        obj["@"] = "Game_Follower";
        return obj;
    }

    private static JsonObject BuildDefaultHboxPlayer(Func<int> nextId)
    {
        JsonObject obj = BuildHboxCharacterBase(8, 6, 4, 2, 1, "", 0, true, false, nextId);
        obj["_vehicleType"] = "walk";
        obj["_vehicleGettingOn"] = false;
        obj["_vehicleGettingOff"] = false;
        obj["_dashing"] = false;
        obj["_needsMapReload"] = false;
        obj["_transferring"] = false;
        obj["_newMapId"] = 0;
        obj["_newX"] = 0;
        obj["_newY"] = 0;
        obj["_newDirection"] = 0;
        obj["_followers"] = new JsonObject
        {
            ["@"] = "Game_Followers",
            ["@c"] = nextId(),
            ["_visible"] = false,
            ["_gathering"] = false,
            ["_data"] = new JsonArray(
                BuildHboxFollower(1, nextId),
                BuildHboxFollower(2, nextId),
                BuildHboxFollower(3, nextId))
        };
        obj["_encounterCount"] = 30;
        obj["@"] = "Game_Player";
        return obj;
    }

    // Canonical HBOX 1.2.8 (jp.hbox.ImoutoFantasy.DLC) audio/bgm/ and audio/bgs/ stems.
    // HBOX AudioStreaming.js turns any missing audio 404 into a fatal load exception, so
    // exported nodes must use exact HBOX directory placement and casing or be omitted.
    private static readonly Dictionary<string, string> HboxBgmCanonicalNames = BuildCanonicalAudioMap(
        new[]
        {
            "03 2NEONS", "Acoustic_High_Collar", "Across_-Battle_Results-", "Be_yourself",
            "Clock-Second_Hand03-1(Loop-1)", "Die_Letzte_Revolution", "InstaVista", "Killer_Roll",
            "Migratory_Birds", "Our_Construction", "RAIN___Co", "Sunshine!", "Tenseness",
            "The_End_of_Destruction", "Veil_Nebula", "We_are_Going", "White_Base", "ango",
            "autumncome", "bgm01", "bgm02", "bgm03", "bgm04", "bgm06", "bgm07", "bgm08", "bgm09",
            "centennial_loop", "decision21", "decision27", "destiny", "gulp_down_water1",
            "karuizawa-birds-1", "line", "madoromu2", "morning", "nagare", "nc51105", "nekomimi",
            "nemesis_loop", "nonbiri", "okiraku", "oyasumi no kiss wo1", "p_egg_loop", "sirorenga",
            "soul_engage_loop", "sparrows", "straightcontrast", "summer", "syuuenn", "takibi",
            "train", "waste_loop", "wave1", "wind1_night", "windletter", "you_wind", "yuuyake"
        },
        new[] { ("RAIN_&_Co", "RAIN___Co") });

    private static readonly Dictionary<string, string> HboxBgsCanonicalNames = BuildCanonicalAudioMap(
        new[]
        {
            "City", "Clock-Second_Hand03-1(Loop-1)", "Darkness", "Drips", "Night", "Quake",
            "River", "Sea", "Storm1", "Storm2", "Wind", "rain_loop", "se_akimusi2",
            "se_minmin", "se_ofuro", "se_ofuro2", "stream", "wave1"
        });

    private static Dictionary<string, string> BuildCanonicalAudioMap(
        string[] canonicalNames,
        (string Alias, string Canonical)[]? aliases = null)
    {
        var map = new Dictionary<string, string>(
            canonicalNames.Length + (aliases?.Length ?? 0),
            StringComparer.OrdinalIgnoreCase);
        foreach (string name in canonicalNames)
        {
            map[name] = name;
        }
        if (aliases != null)
        {
            foreach ((string alias, string canonical) in aliases)
            {
                map[alias] = canonical;
            }
        }
        return map;
    }

    private static JsonObject CreateHboxAudioJsonObject(string canonicalName, SavedAudio entry) => new()
    {
        ["name"] = canonicalName,
        ["volume"] = Math.Clamp(entry.Volume, 0, 100),
        ["pitch"] = Math.Clamp(entry.Tempo <= 0 ? 100 : entry.Tempo, 50, 150),
        ["pan"] = 0
    };

    private static (JsonNode? BgmNode, JsonNode? BgsNode) BuildHboxAudioNodes(
        List<SavedAudio>? audio,
        List<string>? warnings)
    {
        if (audio == null || audio.Count == 0) return (null, null);

        SavedAudio? ch0 = null;
        SavedAudio? ch1 = null;
        foreach (SavedAudio entry in audio)
        {
            if (entry == null || string.IsNullOrWhiteSpace(entry.File)) continue;
            if (entry.Channel == 0 && ch0 == null) ch0 = entry;
            else if (entry.Channel == 1 && ch1 == null) ch1 = entry;
        }

        JsonNode? bgmNode = null;
        JsonNode? bgsNode = null;
        var dualCandidates = new List<(SavedAudio Entry, string BgmName, string BgsName)>(2);

        void Classify(SavedAudio? entry)
        {
            if (entry == null) return;
            string stem = Path.GetFileNameWithoutExtension(entry.File.Replace('\\', '/')).Trim();
            if (string.IsNullOrEmpty(stem)) return;

            bool inBgm = HboxBgmCanonicalNames.TryGetValue(stem, out string? bgmName);
            bool inBgs = HboxBgsCanonicalNames.TryGetValue(stem, out string? bgsName);
            if (inBgm && !inBgs)
            {
                bgmNode ??= CreateHboxAudioJsonObject(bgmName!, entry);
                return;
            }
            if (!inBgm && inBgs)
            {
                bgsNode ??= CreateHboxAudioJsonObject(bgsName!, entry);
                return;
            }
            if (inBgm && inBgs)
            {
                dualCandidates.Add((entry, bgmName!, bgsName!));
                return;
            }

            string warn = $"stripped unsupported HBOX audio '{stem}' from channel {entry.Channel}";
            warnings?.Add(warn);
            Console.Error.WriteLine($"[HboxRmmvSaveAdapter] {warn}");
        }

        // Place single-directory tracks first (e.g. se_akimusi2 -> _bgsOnSave) so dual-directory
        // tracks (e.g. Clock-Second_Hand03-1(Loop-1)) claim the complementary slot cleanly.
        Classify(ch0);
        Classify(ch1);

        foreach ((SavedAudio entry, string bgmName, string bgsName) in dualCandidates)
        {
            if (bgmNode == null)
            {
                bgmNode = CreateHboxAudioJsonObject(bgmName, entry);
            }
            else if (bgsNode == null)
            {
                bgsNode = CreateHboxAudioJsonObject(bgsName, entry);
            }
            else
            {
                string warn = $"dropped conflicting dual-directory HBOX audio '{bgmName}' from channel {entry.Channel}";
                warnings?.Add(warn);
                Console.Error.WriteLine($"[HboxRmmvSaveAdapter] {warn}");
            }
        }

        return (bgmNode, bgsNode);
    }

    private static void PatchMappedVariables(JsonArray varData, List<int>? wolfVars)
    {
        while (varData.Count < HboxVariableMap.HboxVariableSlotCount) varData.Add(null);
        if (wolfVars == null || wolfVars.Count == 0) return;

        // Direct 1:1 slots (1..506, 510..518). Slot 0, 507..509, and low slots 519..631 are never written.
        int directLimit = Math.Min(wolfVars.Count, 519);
        for (int id = 1; id < directLimit; id++)
        {
            if (!HboxVariableMap.IsDirectSlot(id)) continue;
            varData[id] = wolfVars[id];
        }

        // High-slot aliases for WOLF 519..631 (1260..1616).
        foreach (KeyValuePair<int, int> pair in HboxVariableMap.WolfToHboxAliasTable)
        {
            int wolfId = pair.Key;
            int hboxId = pair.Value;
            if (wolfId >= wolfVars.Count) continue;
            while (varData.Count <= hboxId) varData.Add(null);
            varData[hboxId] = wolfVars[wolfId];
        }
    }

    internal static string? MergeCommonVariablesIntoSlotJson(string slotJson, IReadOnlyDictionary<int, int> commonVars)
    {
        try
        {
            JsonNode? parsed = JsonNode.Parse(slotJson);
            if (parsed is not JsonObject root) return null;
            if (!TryGetMutableHboxDataArray(root, "variables", out JsonArray? varData) || varData == null) return null;

            foreach (KeyValuePair<int, int> pair in commonVars)
            {
                if (!HboxVariableMap.IsCommonVariable(pair.Key)) continue;
                while (varData.Count <= pair.Key) varData.Add(null);
                varData[pair.Key] = pair.Value;
            }
            return WriteJsonNodeCompact(root);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static void ExtractCommonVarsFromSlotTemplate(SaveState state, Dictionary<int, int> target)
    {
        if (string.IsNullOrEmpty(state.OpaquePayloadBase64)) return;
        if (!SaveCodec.TryDecodeBase64Bounded(state.OpaquePayloadBase64, SaveCodec.MaxSaveBytes, out byte[] raw)
            || raw.Length == 0)
        {
            return;
        }
        try
        {
            using JsonDocument doc = JsonDocument.Parse(raw);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return;
            if (!TryGetHboxDataArray(doc.RootElement, "variables", out JsonElement varData)) return;
            foreach (int id in HboxVariableMap.CommonVariableIds)
            {
                if (id < varData.GetArrayLength() && HboxVariableMap.TryReadJsonInt(varData[id], out int val) && val != 0)
                {
                    if (!target.TryGetValue(id, out int existing) || val > existing)
                    {
                        target[id] = val;
                    }
                }
            }
        }
        catch (JsonException)
        {
        }
    }

    private static string WriteJsonNodeCompact(JsonNode node)
    {
        using var ms = new MemoryStream(16 * 1024);
        using (var writer = new Utf8JsonWriter(ms, CompactWriterOptions))
        {
            node.WriteTo(writer);
        }
        return StrictUtf8.GetString(ms.ToArray());
    }

    private static bool TryGetHboxDataArray(JsonElement root, string sectionName, out JsonElement dataArray)
    {
        dataArray = default;
        if (!root.TryGetProperty(sectionName, out JsonElement section) || section.ValueKind != JsonValueKind.Object)
        {
            return false;
        }
        if (!section.TryGetProperty("_data", out JsonElement rawData))
        {
            return false;
        }
        if (rawData.ValueKind == JsonValueKind.Array)
        {
            dataArray = rawData;
            return true;
        }
        if (rawData.ValueKind == JsonValueKind.Object
            && rawData.TryGetProperty("@a", out JsonElement wrapped)
            && wrapped.ValueKind == JsonValueKind.Array)
        {
            dataArray = wrapped;
            return true;
        }
        return false;
    }

    private static bool TryGetMutableHboxDataArray(JsonObject root, string sectionName, out JsonArray? dataArray)
    {
        dataArray = null;
        if (root[sectionName] is not JsonObject section) return false;
        JsonNode? rawData = section["_data"];
        if (rawData is JsonArray arr)
        {
            dataArray = arr;
            return true;
        }
        if (rawData is JsonObject wrapper && wrapper["@a"] is JsonArray wrapped)
        {
            dataArray = wrapped;
            return true;
        }
        return false;
    }

    private static int ReadIntAt(JsonElement array, int index) =>
        index >= 0 && index < array.GetArrayLength() && HboxVariableMap.TryReadJsonInt(array[index], out int val)
            ? val
            : 0;

    internal static long SecondsToClampedFrames(long seconds)
    {
        if (seconds <= 0) return 0;
        const long maxSeconds = int.MaxValue / 60L;
        return seconds >= maxSeconds ? int.MaxValue : seconds * 60L;
    }

    internal static bool TryParsePlaytimeSeconds(JsonElement elem, out long seconds)
    {
        seconds = 0;
        if (elem.ValueKind == JsonValueKind.Number)
        {
            if (elem.TryGetInt64(out long intVal) && intVal >= 0)
            {
                seconds = intVal;
                return true;
            }
            if (elem.TryGetDouble(out double dblVal) && dblVal >= 0 && !double.IsNaN(dblVal) && !double.IsInfinity(dblVal))
            {
                seconds = dblVal >= int.MaxValue ? int.MaxValue : (long)Math.Floor(dblVal);
                return true;
            }
            return false;
        }

        if (elem.ValueKind != JsonValueKind.String) return false;
        string? raw = elem.GetString();
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string trimmed = raw.Trim();

        int firstColon = trimmed.IndexOf(':');
        if (firstColon >= 0)
        {
            string[] parts = trimmed.Split(':');
            if (parts.Length != 3) return false;
            if (!long.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out long hours) || hours < 0)
                return false;
            if (!int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int mins) || mins is < 0 or > 59)
                return false;
            if (!int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int secs) || secs is < 0 or > 59)
                return false;
            const long maxHours = int.MaxValue / 3600L;
            seconds = hours >= maxHours ? int.MaxValue : hours * 3600L + mins * 60L + secs;
            return true;
        }

        if (long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out long plainSecs) && plainSecs >= 0)
        {
            seconds = plainSecs;
            return true;
        }
        return false;
    }

    private static long ReadFramesOnSave(JsonElement root)
    {
        if (root.TryGetProperty("system", out JsonElement sys) && sys.ValueKind == JsonValueKind.Object)
        {
            if (sys.TryGetProperty("_framesOnSave", out JsonElement framesProp)
                && framesProp.ValueKind == JsonValueKind.Number
                && framesProp.TryGetInt64(out long frames)
                && frames > 0)
            {
                return Math.Min(frames, int.MaxValue);
            }

            if (sys.TryGetProperty("_playtime", out JsonElement sysPlaytime)
                && TryParsePlaytimeSeconds(sysPlaytime, out long sysSecs)
                && sysSecs > 0)
            {
                return SecondsToClampedFrames(sysSecs);
            }
        }

        if (root.TryGetProperty("playtime", out JsonElement rootPlaytime)
            && TryParsePlaytimeSeconds(rootPlaytime, out long rootSecs)
            && rootSecs > 0)
        {
            return SecondsToClampedFrames(rootSecs);
        }

        return 0;
    }

    private static void ExtractHboxAudio(JsonElement root, string propName, int channel,
        List<SavedAudio> target, List<SaveIssue> issues)
    {
        if (!root.TryGetProperty("system", out JsonElement sys) || sys.ValueKind != JsonValueKind.Object) return;
        if (!sys.TryGetProperty(propName, out JsonElement audio) || audio.ValueKind != JsonValueKind.Object) return;
        if (!audio.TryGetProperty("name", out JsonElement nameProp) || nameProp.ValueKind != JsonValueKind.String) return;

        string? name = nameProp.GetString();
        if (string.IsNullOrWhiteSpace(name)) return;

        // Retail data stores both BGM (channel 0) and BGS (channel 1) under BGM/; no BGS/ folder exists,
        // and AssetDB falls back to basename lookup when an ambient track lives under SE/.
        string defaultFolder = channel == (int)SoundChannel.Se ? "SE" : "BGM";
        string candidate = name.Contains('/') || name.Contains('\\') ? name : $"{defaultFolder}/{name}";
        if (candidate.Length > 260 || !SaveCodec.IsSafeAssetPath(candidate))
        {
            issues.Add(new SaveIssue
            {
                Kind = SaveIssueKind.InvalidField,
                Field = $"system.{propName}.name",
                Severity = SaveIssueSeverity.Warning,
                Recoverable = true,
                Message = candidate.Length > 260
                    ? $"overly long audio path ({candidate.Length} chars) skipped"
                    : $"unsafe audio path '{name}' ignored"
            });
            return;
        }

        int vol = audio.TryGetProperty("volume", out JsonElement vProp) && HboxVariableMap.TryReadJsonInt(vProp, out int v)
            ? Math.Clamp(v, 0, 100)
            : 100;
        int tempo = audio.TryGetProperty("pitch", out JsonElement pProp) && HboxVariableMap.TryReadJsonInt(pProp, out int p)
            ? Math.Clamp(p, 25, 400)
            : 100;

        target.Add(new SavedAudio
        {
            Channel = channel,
            File = candidate,
            Volume = vol,
            Loop = true,
            Tempo = tempo
        });
    }
}
