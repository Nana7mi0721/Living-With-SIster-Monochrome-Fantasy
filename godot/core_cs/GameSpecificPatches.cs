using System;

namespace Lwsmf.Core;

/// <summary>
/// Single registry for game-specific compatibility patches.
/// Every entry carries a sequential PATCH-NN id naming the deviation it fixes.
/// </summary>
public static class GameSpecificPatches
{
    /// <summary>PATCH-01: Save/Load UI common events that own transient picture/UI state.</summary>
    public const int SaveUiCommonEventId = 131;

    public static readonly int[] SaveUiCommonEventIds = [14, 94, SaveUiCommonEventId];

    /// <summary>PATCH-02: Bedroom refresh dedupe (SampleMapA event 4 around CE245/CE325).</summary>
    public const int BedroomMapId = 1005;

    public const int BedroomEventId = 4;
    public const int BedroomMenuExitEventId = 245;
    public const int BedroomRefreshEventId = 325;

    /// <summary>Maximum slot distance between the CE245 call and the trailing CE325 call in ev4.</summary>
    public const int BedroomRefreshScanWindow = 16;

    public readonly record struct BedroomRefreshAnchors(
        int MenuCallerPc,
        int RefreshCallerPc,
        int RefreshFinishedCallerPc);

    /// <summary>PATCH-03: Picture spans cleared when the battle session ends.</summary>
    public static readonly (int First, int Last)[] BattleExitPictureSpans = [(2799, 4010), (5000, 5020)];

    /// <summary>PATCH-04: CE94 auto-save label slot range normalized by PictureStage.</summary>
    public const int SaveLabelPictureFirst = 12000;

    public const int SaveLabelPictureLast = 12599;

    public static bool IsSaveUiCommonEvent(int eventId) =>
        eventId == 14 || eventId == 94 || eventId == SaveUiCommonEventId;

    /// <summary>
    /// Dynamically locates the PATCH-02 CE245 -> CE325 call pair inside SampleMapA ev4 so
    /// both vanilla (335/340) and shifted script Mods (e.g. FFFox 390/396) match without
    /// hardcoded PCs. Returns false when ev4 was rewritten and no matching pair exists.
    /// </summary>
    public static bool TryFindBedroomRefreshAnchors(MapDefinition? map, out BedroomRefreshAnchors anchors)
    {
        anchors = default;
        if (map == null || map.Id != BedroomMapId)
            return false;

        foreach (MapEventDef ev in map.Events)
        {
            if (ev.Id != BedroomEventId)
                continue;
            foreach (MapEventPage page in ev.Pages)
            {
                if (page.Program != null && TryFindBedroomRefreshAnchors(page.Program, out anchors))
                    return true;
            }
        }
        return false;
    }

    public static bool TryFindBedroomRefreshAnchors(Program? ev4Program, out BedroomRefreshAnchors anchors)
    {
        anchors = default;
        if (ev4Program == null || ev4Program.Slots.Count == 0)
            return false;

        var slots = ev4Program.Slots;
        for (int pc = 0; pc < slots.Count; pc++)
        {
            if (!IsDirectCommonCallTo(slots[pc], ev4Program.Id, BedroomMenuExitEventId))
                continue;

            int windowEnd = Math.Min(slots.Count - 1, pc + BedroomRefreshScanWindow);
            for (int nextPc = pc + 1; nextPc <= windowEnd; nextPc++)
            {
                Slot candidate = slots[nextPc];
                if (IsDirectCommonCallTo(candidate, ev4Program.Id, BedroomMenuExitEventId))
                    break;
                if (IsDirectCommonCallTo(candidate, ev4Program.Id, BedroomRefreshEventId))
                {
                    anchors = new BedroomRefreshAnchors(
                        MenuCallerPc: pc,
                        RefreshCallerPc: nextPc,
                        RefreshFinishedCallerPc: pc + 1);
                    return true;
                }
            }
        }
        return false;
    }

    private static bool IsDirectCommonCallTo(Slot slot, int callerEventId, int expectedCommonEventId)
    {
        if (slot.Opcode != 210 || slot.Params.Length == 0)
            return false;
        int rawTarget = slot.Params[0];
        if (Magic.Decode(rawTarget).IsStorage)
            return false;
        int? resolved = EventVm.ResolveCallTarget(rawTarget, callerEventId, relative600: false);
        return resolved == expectedCommonEventId;
    }
}
