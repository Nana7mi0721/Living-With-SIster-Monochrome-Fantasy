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
    public const int BedroomMenuCallerPc = 335;
    public const int BedroomRefreshCallerPc = 340;
    public const int BedroomRefreshFinishedCallerPc = 336;

    /// <summary>PATCH-03: Picture spans cleared when the battle session ends.</summary>
    public static readonly (int First, int Last)[] BattleExitPictureSpans = [(2799, 4010), (5000, 5020)];

    /// <summary>PATCH-04: CE94 auto-save label slot range normalized by PictureStage.</summary>
    public const int SaveLabelPictureFirst = 12000;

    public const int SaveLabelPictureLast = 12599;

    public static bool IsSaveUiCommonEvent(int eventId) =>
        eventId == 14 || eventId == 94 || eventId == SaveUiCommonEventId;
}
