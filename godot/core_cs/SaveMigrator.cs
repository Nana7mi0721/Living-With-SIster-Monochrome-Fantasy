using System;
using System.Collections.Generic;

namespace Lwsmf.Core;

/// <summary>
/// Single normalization and schema-migration pipeline invoked after decoding any SaveState
/// (main slot, .bak backup, or legacy import cleanup).
/// </summary>
public static class SaveMigrator
{
    public const int UiPictureFirst = 12000;
    public const int UiPictureLast = 12599;
    public const int UniversalWindowFirst = 15000;
    public const int UniversalWindowLast = 15999;
    public const int PopupWindowFirst = 16000;
    public const int PopupWindowLast = 16999;

    /// <summary>True for transient overlay picture slots that must never survive save/load.</summary>
    public static bool IsTransientUiPicture(int number) =>
        (number >= UiPictureFirst && number <= UiPictureLast)
        || (number >= UniversalWindowFirst && number <= UniversalWindowLast)
        || (number >= PopupWindowFirst && number <= PopupWindowLast);

    private static bool IsLeakedToiletEyePicture(SavedPicture? pic) =>
        pic != null
        && pic.Number == -6
        && pic.File.Contains("dlc_imouto01_eye", StringComparison.OrdinalIgnoreCase);

    /// <summary>True when picture -6 carries the toilet DLC eye without its parent CG body (#-8).</summary>
    public static bool ShouldStripLeakedToiletEye(IReadOnlyList<SavedPicture> pictures)
    {
        bool hasEye = false;
        bool hasBody = false;
        for (int i = 0; i < pictures.Count; i++)
        {
            var pic = pictures[i];
            if (pic == null) continue;
            if (pic.Number == -8 && pic.File.Contains("dlc_imouto01_", StringComparison.OrdinalIgnoreCase))
            {
                hasBody = true;
                break;
            }
            if (IsLeakedToiletEyePicture(pic))
            {
                hasEye = true;
            }
        }
        return hasEye && !hasBody;
    }

    /// <summary>Filter transient overlay slots and leaked retail toilet-eye (#-6) frames before display.</summary>
    public static List<SavedPicture> SanitizeRestoredPictures(IReadOnlyList<SavedPicture> pictures, SaveAuditReport? report = null)
    {
        bool stripEye = ShouldStripLeakedToiletEye(pictures);
        var result = new List<SavedPicture>(pictures.Count);
        for (int i = 0; i < pictures.Count; i++)
        {
            var pic = pictures[i];
            if (pic == null) continue;
            if (IsTransientUiPicture(pic.Number))
            {
                if (report != null) report.StrippedTransientPictures++;
                continue;
            }
            if (stripEye && IsLeakedToiletEyePicture(pic))
            {
                if (report != null) report.StrippedLeakedToiletEye = true;
                continue;
            }
            result.Add(pic);
        }
        return result;
    }

    /// <summary>
    /// Retail manual saves record var[302] == 1 (Save-UI lock) and retail AutoSaves record
    /// var[302] == 0 with var[68] == 1 &amp;&amp; var[9] == 1; CE131 pc=261 patches var[302] = 2 before
    /// loading so SampleMapA Ev3 ("ロード後の処理") clears stale state and restores bedroom clicks.
    /// Imported retail saves have no coroutine stack to resume Ev15 pc=18, so normalize var[302] = 2.
    /// </summary>
    public static bool NeedsRetailPostLoadTrigger(IReadOnlyList<int>? vars)
    {
        if (vars == null || vars.Count <= 302) return false;
        int v302 = vars[302];
        if (v302 == 1) return true;
        if (v302 == 0)
        {
            int v68 = vars.Count > 68 ? vars[68] : 0;
            int v9 = vars.Count > 9 ? vars[9] : 0;
            if (v68 != 0 && v9 != 0) return true;
        }
        return false;
    }

    /// <summary>
    /// Apply retail post-load var[302] = 2 trigger to a raw variable array and pre-clear
    /// var[68]/var[9] (which SampleMapA Ev3 p0 pc=24..25 unconditionally clears when v65 == 0)
    /// so MapRuntime's multi-autorun dispatch cannot start Ev4 p0 before Ev3 finishes.
    /// </summary>
    public static void ApplyRetailPostLoadVars(List<int>? vars, SaveAuditReport? report = null, bool force = false)
    {
        if (vars == null || vars.Count <= 302) return;
        if (!force && !NeedsRetailPostLoadTrigger(vars)) return;
        vars[302] = 2;
        int v65 = vars.Count > 65 ? vars[65] : 0;
        if (v65 == 0)
        {
            if (vars.Count > 68) vars[68] = 0;
            if (vars.Count > 9) vars[9] = 0;
        }
        if (report != null) report.RetailPostLoadTriggerApplied = true;
    }

    private static bool HasScenePicture(IReadOnlyList<SavedPicture>? pictures)
    {
        if (pictures == null || pictures.Count == 0) return false;
        for (int i = 0; i < pictures.Count; i++)
        {
            SavedPicture? pic = pictures[i];
            if (pic != null && !IsTransientUiPicture(pic.Number))
            {
                return true;
            }
        }
        return false;
    }

    private static bool HasPictureSlot(IReadOnlyList<SavedPicture>? pictures, int slot)
    {
        if (pictures == null) return false;
        for (int i = 0; i < pictures.Count; i++)
        {
            if (pictures[i]?.Number == slot) return true;
        }
        return false;
    }

    private static SavedPicture BuildScenePicture(int number, string file, int opacity, int x, int y) => new()
    {
        Number = number,
        Kind = 0,
        Action = 0,
        File = file,
        Text = "",
        Anchor = 0,
        Args = [0, 1, 1, 1, opacity, x, y, 100, 0]
    };

    /// <summary>
    /// Populate the retail late-night bedroom backdrop, dark shade, and sub-buttons matching
    /// CE328 pc=820 and CE331 pc=3..16 so coroutine-less late-night imports (whose CE325 exits
    /// early when v64 == 1) render cleanly on both LWSMF and exported retail WOLF .sav files.
    /// </summary>
    private static void PopulateLateNightBedroomPictures(SaveState state)
    {
        state.Pictures ??= new List<SavedPicture>();
        var pics = state.Pictures;
        if (!HasPictureSlot(pics, -7))
            pics.Add(BuildScenePicture(-7, "cg/bg_01_home_f.jpg", 255, 0, 0));
        if (!HasPictureSlot(pics, -1))
            pics.Add(BuildScenePicture(-1, "cg/blackscreen.jpg", 128, 0, 36));
        if (!HasPictureSlot(pics, 6000))
            pics.Add(BuildScenePicture(6000, "hscene/header_bar.jpg", 255, 0, 4));
        int v545 = state.Vars != null && state.Vars.Count > 545 ? state.Vars[545] : 0;
        if (v545 == 0)
        {
            if (!HasPictureSlot(pics, 107))
                pics.Add(BuildScenePicture(107, "Picture/sub_button01.png", 255, 20, 505));
            if (!HasPictureSlot(pics, 108))
                pics.Add(BuildScenePicture(108, "Picture/sub_button02.png", 255, 20, 430));
            if (!HasPictureSlot(pics, 109))
                pics.Add(BuildScenePicture(109, "Picture/sub_button03.png", 255, 950, 430));
            int v334 = state.Vars != null && state.Vars.Count > 334 ? state.Vars[334] : 0;
            if (v334 >= 1 && !HasPictureSlot(pics, 110))
                pics.Add(BuildScenePicture(110, "Picture/sub_button04.png", 255, 950, 505));
        }
    }

    private static void ClearTransientBedroomMenuVars(List<int> vars)
    {
        // Clear transient menu/sleep-confirm/UI-lock flags so coroutine-less HBOX bedroom
        // landings enter free roam instead of triggering Ev4 (CE327->CE328) or blocking clicks.
        ReadOnlySpan<int> transientIds = [9, 25, 26, 57, 63, 67, 68, 304, 464];
        for (int i = 0; i < transientIds.Length; i++)
        {
            int idx = transientIds[i];
            if (idx < vars.Count) vars[idx] = 0;
        }
    }

    /// <summary>
    /// True when loading a coroutine-less SampleMapA late-night idle state (v64 >= 1, v62 == 0,
    /// v65 == 0) whose picture list lacks the live HUD clock text (#6200) and needs CE331 to draw
    /// the header stats via CE232(1).
    /// </summary>
    internal static bool NeedsLateNightHudRefresh(SaveState state)
    {
        bool isSampleMapA = state.MapId == 1005
            || string.Equals(state.MapFile, "SampleMapA.mps", StringComparison.OrdinalIgnoreCase);
        if (!isSampleMapA || state.Instances.Count > 0) return false;
        if (state.Vars == null || state.Vars.Count <= 65) return false;
        return state.Vars[62] == 0
            && state.Vars[64] >= 1
            && state.Vars[65] == 0
            && !HasPictureSlot(state.Pictures, 6200);
    }

    /// <summary>Apply retail post-load var[302] = 2 trigger when loading a coroutine-less SampleMapA save.</summary>
    public static void ApplyRetailPostLoadTriggerIfNeeded(SaveState state, SaveAuditReport? report = null)
    {
        bool isSampleMapA = state.MapId == 1005
            || string.Equals(state.MapFile, "SampleMapA.mps", StringComparison.OrdinalIgnoreCase);
        if (!isSampleMapA || state.Instances.Count > 0) return;

        bool isHbox = string.Equals(state.SourceFormat, SaveFormatIds.HboxRmmv, StringComparison.Ordinal);
        bool lacksScenePictures = !HasScenePicture(state.Pictures);
        if (isHbox || lacksScenePictures)
        {
            if (isHbox && state.Vars != null && state.Vars.Count <= 302)
            {
                while (state.Vars.Count <= 302) state.Vars.Add(0);
            }
            if (state.Vars != null && state.Vars.Count > 302)
            {
                int v62 = state.Vars[62];
                int v64 = state.Vars[64];
                int v65 = state.Vars[65];
                int v69 = state.Vars[69];
                if (v62 == 0 && v64 >= 1 && v65 == 0)
                {
                    // Late-night bedroom idle: CE325 exits early whenever v64 == 1, so preserve
                    // v64 >= 1 and v69 = 1 while seeding the CE328/CE331 backdrop + dark overlay.
                    state.Vars[65] = 0;
                    state.Vars[69] = 1;
                    if (state.Vars.Count > 107) state.Vars[107] = 0;
                    if (state.Vars.Count > 467) state.Vars[467] = 0;
                    if (lacksScenePictures)
                    {
                        PopulateLateNightBedroomPictures(state);
                    }
                }
                else if (lacksScenePictures && v62 == 0 && (isHbox || (v64 == 0 && v65 == 0 && v69 == 0)))
                {
                    // Evening bedroom landing: SampleMapA Ev3 delegates redraw to CE325, which
                    // renders only when v64 == 0, v65 == 0, v69 == 1. Active mischief H-scenes
                    // (v62 != 0) are left untouched so Ev9..Ev39 / Ev23 / Ev37 resume intact.
                    state.Vars[64] = 0;
                    state.Vars[65] = 0;
                    state.Vars[69] = 1;
                }
                if (isHbox && v62 == 0)
                {
                    ClearTransientBedroomMenuVars(state.Vars);
                }
            }
            EnsureSampleMapAIntroCompleted(state);
            ApplyRetailPostLoadVars(state.Vars, report, force: true);
            return;
        }
        ApplyRetailPostLoadVars(state.Vars, report);
    }

    private static void EnsureSampleMapAIntroCompleted(SaveState state)
    {
        state.SelfVars ??= new List<EventSelfVars>();
        EventSelfVars? ev0 = null;
        for (int i = 0; i < state.SelfVars.Count; i++)
        {
            if (state.SelfVars[i]?.Id == 0)
            {
                ev0 = state.SelfVars[i];
                break;
            }
        }
        if (ev0 == null)
        {
            state.SelfVars.Add(new EventSelfVars
            {
                Id = 0,
                NumMap = new Dictionary<int, int> { [100] = 1 }
            });
            return;
        }
        if (ev0.NumMap != null && ev0.NumMap.TryGetValue(100, out int mapped) && mapped != 0) return;
        if (ev0.Nums != null && ev0.Nums.Length > 100 && ev0.Nums[100] != 0) return;
        ev0.NumMap ??= new Dictionary<int, int>();
        ev0.NumMap[100] = 1;
    }

    /// <summary>
    /// Read-only diagnostic scan for residual lock variables from third-party/damaged saves.
    /// Never mutates <paramref name="vars"/> so retail state semantics stay intact.
    /// </summary>
    public static void InspectSuspiciousLocks(IReadOnlyList<int>? vars, SaveAuditReport? report)
    {
        if (report == null) return;
        report.SuspiciousLocks.Clear();
        if (vars == null || vars.Count == 0) return;

        int Get(int index) => index >= 0 && index < vars.Count ? vars[index] : 0;

        int v545 = Get(545);
        if (v545 != 0) report.SuspiciousLocks.Add($"var[545]={v545}(other_action_lock)");

        int v439 = Get(439);
        if (v439 != 0) report.SuspiciousLocks.Add($"var[439]={v439}(encyclopedia_lock)");

        int v464 = Get(464);
        if (v464 != 0) report.SuspiciousLocks.Add($"var[464]={v464}(ui_lock)");

        int v60 = Get(60);
        int v127 = Get(127);
        if (v60 != 0 && v127 != 0) report.SuspiciousLocks.Add($"var[60]={v60},var[127]={v127}(night_raid_lock)");
    }

    /// <summary>
    /// Normalize a decoded save payload in place so legacy/older-build residues (transient UI
    /// boxes, negative counters, null collections, transient SE audio) are repaired in one place.
    /// </summary>
    public static SaveState Normalize(SaveState state, SaveAuditReport? report = null)
    {
        int originalSchema = state.SchemaVersion;
        if (state.SchemaVersion == 0)
        {
            state.SchemaVersion = SaveState.SchemaVersionNumber;
            if (report != null) report.MigratedFromSchema = originalSchema;
        }
        else if (state.SchemaVersion == 1)
        {
            state.SchemaVersion = SaveState.SchemaVersionNumber;
            state.DbOverlays ??= new SavedDbOverlays();
            if (report != null) report.MigratedFromSchema = originalSchema;
        }
        else if (state.SchemaVersion == 2)
        {
            state.SchemaVersion = SaveState.SchemaVersionNumber;
            if (report != null) report.MigratedFromSchema = originalSchema;
        }
        if (state.PlayFrames < 0) state.PlayFrames = 0;
        if (state.MapId < 0) state.MapId = 0;

        state.MapFile ??= "";
        state.SavedAt ??= "";
        state.Vars ??= new List<int>();
        state.StrVars ??= new List<string>();
        state.SysVars ??= new List<int>();
        state.SysStrVars ??= new List<string>();
        state.SelfVars ??= new List<EventSelfVars>();
        state.CommonSelf ??= new List<EventSelfVars>();
        state.MapEvents ??= new List<SavedMapEvent>();
        state.Instances ??= new List<SavedInstance>();
        state.Pictures ??= new List<SavedPicture>();
        state.Audio ??= new List<SavedAudio>();
        if (state.Dialogue != null) state.Dialogue.Choices ??= new List<string>();
        foreach (var audio in state.Audio)
        {
            if (audio == null) continue;
            audio.File ??= "";
            if (audio.Tempo == 0) audio.Tempo = 100;
        }
        foreach (var pic in state.Pictures)
        {
            if (pic == null) continue;
            pic.File ??= "";
            pic.Text ??= "";
            pic.Args ??= new List<int>();
        }
        foreach (var inst in state.Instances)
        {
            if (inst == null) continue;
            inst.Loops ??= new List<SavedLoop>();
            inst.Self ??= new EventSelfVars();
            inst.Kind ??= "ce";
        }
        foreach (var ev in state.MapEvents)
        {
            if (ev == null) continue;
            ev.Self ??= new EventSelfVars();
        }
        if (state.DbOverlays != null)
        {
            state.DbOverlays.RowCounts ??= new List<SavedDbRowCount>();
            state.DbOverlays.Nums ??= new List<SavedDbNumCell>();
            state.DbOverlays.Texts ??= new List<SavedDbTextCell>();
            foreach (var text in state.DbOverlays.Texts)
            {
                if (text != null) text.Value ??= "";
            }
        }
        if (state.LossManifest != null)
        {
            state.LossManifest.Categories ??= new List<string>();
            state.LossManifest.Details ??= new List<string>();
        }

        int strippedPics = state.Pictures.RemoveAll(p => p != null && IsTransientUiPicture(p.Number));
        if (report != null && strippedPics > 0)
        {
            report.StrippedTransientPictures += strippedPics;
        }
        if (ShouldStripLeakedToiletEye(state.Pictures))
        {
            int strippedEye = state.Pictures.RemoveAll(IsLeakedToiletEyePicture);
            if (report != null && strippedEye > 0)
            {
                report.StrippedLeakedToiletEye = true;
            }
        }
        int strippedSe = state.Audio.RemoveAll(a => a != null && a.Channel == 2); // CHANNEL_SE is transient.
        if (report != null && strippedSe > 0)
        {
            report.StrippedTransientSe += strippedSe;
        }
        InspectSuspiciousLocks(state.Vars, report);
        return state;
    }
}
