using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;

namespace Lwsmf.Core;

/// <summary>
/// Explicit variable mapping between WOLF normal variables (0..799) and HBOX RPG Maker MV
/// <c>$gameVariables._data</c> (1,661 slots, 0-based direct indexing with slot 0 reserved).
/// </summary>
public static class HboxVariableMap
{
    /// <summary>Minimum HBOX <c>variables._data</c> length from retail <c>System.json</c> (IDs 1..1660).</summary>
    public const int HboxVariableSlotCount = 1661;

    /// <summary>Minimum HBOX <c>switches._data</c> length from retail <c>System.json</c> (IDs 1..650).</summary>
    public const int HboxSwitchSlotCount = 651;

    /// <summary>HBOX <c>UTA_CommonSave</c> shared variable IDs persisted in <c>RPG Common</c>.</summary>
    public static readonly int[] CommonVariableIds =
    [
        1425, 1426, 1427, 1428, 1429, 1430, 1431, 1432, 1433, 1434, 1435, 1436, 1437, 1438, 1439, 1440, 1441,
        1450, 1451, 1452, 1453, 1454, 1455, 1456, 1457, 1458, 1459, 1460, 1461, 1462, 1463
    ];

    /// <summary>
    /// WOLF 519..631 slots with no confirmed HBOX target. Low slots 519..631 are repurposed by HBOX
    /// (titles, face animations, custom variables) and must never be read or written as WOLF indices.
    /// </summary>
    public static readonly int[] UnmappedRemapRangeIds =
    [
        548, 549, 559, 562, 563, 564, 585, 590, 591, 592, 593, 595, 596, 597, 599, 608, 609
    ];

    // WOLF 519..631 -> HBOX high-slot aliases (1260..1616).
    // Low slots 519/520 hold title strings and 529/530 hold face animations in HBOX; never alias them directly.
    private static readonly IReadOnlyDictionary<int, int> WolfToHboxAliases = new Dictionary<int, int>
    {
        [519] = 1289,
        [520] = 1290,
        [521] = 1291,
        [522] = 1292,
        [523] = 1293,
        [524] = 1294,
        [525] = 1295,
        [526] = 1296,
        [527] = 1297,
        [528] = 1298,
        [529] = 1399,
        [530] = 1400,
        [531] = 1287,
        [532] = 1288,
        [533] = 1301,
        [534] = 1260,
        [535] = 1302,
        [536] = 1303,
        [537] = 1304,
        [538] = 1263,
        [539] = 1286,
        [540] = 1305,
        [541] = 1306,
        [542] = 1307,
        [543] = 1383,
        [544] = 1392,
        [545] = 1310,
        [546] = 1311,
        [547] = 1481,
        [550] = 1312,
        [551] = 1313,
        [552] = 1314,
        [553] = 1315,
        [554] = 1316,
        [555] = 1317,
        [556] = 1318,
        [557] = 1319,
        [558] = 1550,
        [560] = 1560,
        [561] = 1568,
        [565] = 1566, // 1552 is unused; 1566 is referenced in DLC CommonEvents.
        [566] = 1528,
        [567] = 1527,
        [568] = 1526,
        [569] = 1525,
        [570] = 1524,
        [571] = 1535,
        [572] = 1536,
        [573] = 1547,
        [574] = 1548,
        [575] = 1572,
        [576] = 1571,
        [577] = 1570,
        [578] = 1569,
        [579] = 1534,
        [580] = 1533,
        [581] = 1515,
        [582] = 1516,
        [583] = 1514,
        [584] = 1513,
        [586] = 1493,
        [587] = 1494,
        [588] = 1501,
        [589] = 1503,
        [594] = 1505,
        [598] = 1574,
        [600] = 1506,
        [601] = 1576,
        [602] = 1546,
        [603] = 1508,
        [604] = 1544,
        [605] = 1549,
        [606] = 1517,
        [607] = 1518,
        [610] = 1519,
        [611] = 1520,
        [612] = 1522,
        [613] = 1511,
        [614] = 1559,
        [615] = 1581,
        [616] = 1582,
        [617] = 1577,
        [618] = 1616,
        [619] = 1561,
        [620] = 1538,
        [621] = 1539,
        [622] = 1540,
        [623] = 1541,
        [624] = 1542,
        [625] = 1605,
        [626] = 1607,
        [627] = 1585,
        [628] = 1555,
        [629] = 1556,
        [630] = 1557,
        [631] = 1558,
    };

    private static readonly IReadOnlyDictionary<int, int> HboxToWolfAliases = BuildReverseMap(WolfToHboxAliases);
    private static readonly HashSet<int> CommonIdSet = new(CommonVariableIds);

    private static IReadOnlyDictionary<int, int> BuildReverseMap(IReadOnlyDictionary<int, int> forward)
    {
        var reverse = new Dictionary<int, int>(forward.Count);
        foreach (KeyValuePair<int, int> pair in forward)
        {
            reverse[pair.Value] = pair.Key;
        }
        return reverse;
    }

    /// <summary>Read-only WOLF 519..631 -> HBOX high-slot alias table.</summary>
    public static IReadOnlyDictionary<int, int> WolfToHboxAliasTable => WolfToHboxAliases;

    /// <summary>Read-only HBOX high-slot alias -> WOLF 519..631 table.</summary>
    public static IReadOnlyDictionary<int, int> HboxToWolfAliasTable => HboxToWolfAliases;

    /// <summary>True when a WOLF normal variable index maps 1:1 to the same HBOX index.</summary>
    public static bool IsDirectSlot(int wolfId) =>
        (wolfId >= 1 && wolfId <= 506) || (wolfId >= 510 && wolfId <= 518);

    /// <summary>True when an HBOX variable ID belongs to <c>RPG Common</c> (1425..1441, 1450..1463).</summary>
    public static bool IsCommonVariable(int hboxId) => CommonIdSet.Contains(hboxId);

    /// <summary>True for JsonEx internal metadata keys (<c>@</c>, <c>@c</c>, <c>@a</c>, <c>@r</c>).</summary>
    public static bool IsJsonExMetadataKey(string key) =>
        key is "@" or "@c" or "@a" or "@r";

    /// <summary>Map a WOLF normal variable ID (0..799) to its target HBOX <c>_data</c> index, if confirmed.</summary>
    public static bool TryWolfToHbox(int wolfId, out int hboxId)
    {
        if (IsDirectSlot(wolfId))
        {
            hboxId = wolfId;
            return true;
        }
        return WolfToHboxAliases.TryGetValue(wolfId, out hboxId);
    }

    /// <summary>Map an HBOX <c>_data</c> index back to its WOLF normal variable ID, if confirmed.</summary>
    public static bool TryHboxToWolf(int hboxId, out int wolfId)
    {
        if (IsDirectSlot(hboxId))
        {
            wolfId = hboxId;
            return true;
        }
        return HboxToWolfAliases.TryGetValue(hboxId, out wolfId);
    }

    /// <summary>
    /// Parse <c>RPG Common</c> JsonEx payload into numeric variable ID -> value pairs while stripping
    /// JsonEx metadata keys (<c>@</c>, <c>@c</c>, <c>@a</c>, <c>@r</c>) so <c>@c</c> never leaks as a slot key.
    /// </summary>
    public static bool TryParseCommonVariables(string jsonEx, out Dictionary<int, int> variables, out int strippedMetadataKeys)
    {
        variables = new Dictionary<int, int>();
        strippedMetadataKeys = 0;
        if (string.IsNullOrWhiteSpace(jsonEx)) return false;

        try
        {
            using JsonDocument doc = JsonDocument.Parse(jsonEx);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;
            if (!doc.RootElement.TryGetProperty("gameVariables", out JsonElement gameVars)
                || gameVars.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            foreach (JsonProperty prop in gameVars.EnumerateObject())
            {
                if (IsJsonExMetadataKey(prop.Name))
                {
                    strippedMetadataKeys++;
                    continue;
                }
                if (!int.TryParse(prop.Name, NumberStyles.Integer, CultureInfo.InvariantCulture, out int id) || id <= 0) continue;
                if (TryReadJsonInt(prop.Value, out int val))
                {
                    variables[id] = val;
                }
            }
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>Extract an integer from a JSON number element (truncating finite floating values).</summary>
    public static bool TryReadJsonInt(JsonElement element, out int value)
    {
        if (element.ValueKind == JsonValueKind.Number)
        {
            if (element.TryGetInt32(out value)) return true;
            if (element.TryGetDouble(out double d) && !double.IsNaN(d) && !double.IsInfinity(d))
            {
                double clamped = Math.Clamp(Math.Truncate(d), int.MinValue, int.MaxValue);
                value = (int)clamped;
                return true;
            }
        }
        value = 0;
        return false;
    }
}
