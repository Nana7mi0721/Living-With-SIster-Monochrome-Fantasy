using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using Godot;
using Lwsmf.Core;

namespace Lwsmf.Presentation;

/// <summary>
/// Godot-side adapter for <see cref="GameSession"/>: owns the core session and turns its
/// view callbacks into calls on the GDScript presentation root (GameRoot.gd). Keeping the
/// adapter here means the core stays free of Godot types while the scene keeps no game rules.
/// </summary>
[GlobalClass]
public partial class GameSessionController : Node
{
    private GameSession? _session;
    private VmController? _vm;
    private Godot.Control? _ui;
    private string _savePath = "";
    private bool _faultReported;

    public bool Valid => _session != null;
    public string LastError { get; private set; } = "";
    /// <summary>Increments whenever a fresh GameSession (and fresh AutoEvents) is constructed.</summary>
    public int Generation { get; private set; }
    public bool ScriptedInput => _session?.ScriptedInput ?? false;
    public string Phase => _session?.Phase ?? "boot";
    public int Frames => _session?.Frames ?? 0;
    public bool HasSave => _session?.HasSave ?? false;
    public int LeaderX => _session?.LeaderX ?? 0;
    public int LeaderY => _session?.LeaderY ?? 0;
    public int Facing => _session?.Facing ?? 2;
    public int MapId => _session?.MapData?.Id ?? -1;
    public int GetEventSelf(int eventId, int slot) => _vm?.GetEventSelf(eventId, slot) ?? -1;
    public int GetCommonEventSelf(int eventId, int argIndex) => _vm?.GetCommonEventSelf(eventId, argIndex) ?? -1;
    public int[] GetEventSelfAll(int eventId, int slot) => _vm?.GetEventSelfAll(eventId, slot) ?? Array.Empty<int>();
    public int GetSaveSlotMode() => GetCommonEventSelf(131, 0);
    public string SavePath => _session?.SavePath ?? "";
    public string SlotSavePath(int slot) => _session?.SlotSavePath(slot) ?? "";
    public bool SlotExists(int slot) => _session?.SlotExists(slot) ?? false;
    public string SaveDirectory => Path.GetDirectoryName(_session?.SavePath ?? "") ?? "";
    public bool MessageOpen => _session?.MessageOpen ?? false;
    public bool HasChoices => _session?.HasChoices ?? false;
    public bool ChoiceAllowsCancel => _session?.ChoiceAllowsCancel ?? true;
    public bool Faulted => _vm?.Faulted ?? false;
    public int AutoEventStarts(int eventId) => _session?.AutoEventStarts(eventId) ?? 0;
    /// <summary>CE242 command rounds driven by the rebuilt battle wiring.</summary>
    public long BattleRounds => _session?.BattleWiring.StartedRounds ?? 0;
    public long BattleTurnStarts => _session?.BattleWiring.TurnStarts ?? 0;
    public bool BattleSawDispatch => _session?.BattleWiring.SawDispatch ?? false;
    public bool BattleSawCaller => _session?.BattleWiring.SawCaller ?? false;
    public bool HasEvent(int eventId) => _session?.HasEvent(eventId) ?? false;

    public string DescribeEvent(int eventId) => _session?.DescribeEvent(eventId) ?? "missing";
    public string DescribeInstances() => _session?.DescribeInstances() ?? "";
    public string GetForegroundStackSignature() => _session?.GetForegroundStackSignature() ?? "";
    /// <summary>Read-only one-line audit summary for the latest save load or retail import, or "none".</summary>
    public string GetLastSaveAuditSummary() => _session?.LastSaveAudit?.FormatSummary() ?? "none";
    public string LastImportNotice => _session?.LastImportNotice ?? "";
    public uint MovementDeny => _session?.MovementDeny ?? 0;
    public uint BasicAllDeny => _session?.BasicAllDeny ?? 0;

    private readonly int[] _endFrameSessionPacked = new int[4];

    /// <summary>
    /// Packed end-of-frame session query:
    /// [0]=Frames, [1]=PhaseCode (0=boot, 1=title, 2=newgame, 3=bedroom, 4=failed),
    /// [2]=HasEvent(131), [3]=BasicAllDeny.
    /// </summary>
    public int[] EndFrameSessionPacked()
    {
        _endFrameSessionPacked[0] = _session?.Frames ?? 0;
        _endFrameSessionPacked[1] = (_session?.Phase ?? "boot") switch
        {
            "boot" => 0,
            "title" => 1,
            "newgame" => 2,
            "bedroom" => 3,
            "failed" => 4,
            _ => -1,
        };
        _endFrameSessionPacked[2] = (_session != null && _session.HasEvent(131)) ? 1 : 0;
        _endFrameSessionPacked[3] = unchecked((int)(_session?.BasicAllDeny ?? 0u));
        return _endFrameSessionPacked;
    }

    /// <summary>Wire the session to the live VM and the GDScript root. Call before StartTitle.</summary>
    public void Setup(VmController vm, Godot.Control ui) => Setup(vm, ui, "");

    public void Setup(VmController vm, Godot.Control ui, string savePath)
    {
        _vm = vm;
        _ui = ui;
        LastError = "";
        _faultReported = false;
        _savePath = savePath.Length > 0 ? savePath : DefaultSavePath();
        _session = new GameSession(vm, new CallableView(ui), DefaultDataPath(), _savePath);
        vm.SaveDirectory = Path.GetDirectoryName(_session.SavePath) ?? "";
        Generation++;
    }

    /// <summary>
    /// Session recovery: replace the core session instead of reusing it. AutoEvents is session-scoped,
    /// so a new session is the only way to re-arm a one-shot condition after a fault return.
    /// </summary>
    public bool Rebuild()
    {
        if (_vm == null || _ui == null) return false;
        LastError = "";
        _faultReported = false;
        _vm.ResetSessionState();
        Setup(_vm, _ui, _savePath);
        return true;
    }

    public void TrimManagedMemory(bool aggressive = false)
    {
        if (!aggressive)
        {
            long threshold = (OperatingSystem.IsIOS() || OperatingSystem.IsAndroid())
                ? 64L * 1024L * 1024L
                : 256L * 1024L * 1024L;
            if (GC.GetTotalMemory(false) <= threshold) return;
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, blocking: false);
            return;
        }

        System.Runtime.GCSettings.LargeObjectHeapCompactionMode =
            System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
    }

    public void SetScriptedInput(bool value)
    {
        if (_session != null) _session.ScriptedInput = value;
    }

    public void SetAutoPickChoice(bool value)
    {
        if (_session != null) _session.AutoPickChoice = value;
    }

    public bool StartTitle() => _session?.StartTitle() ?? false;

    /// <summary>CE43 draws the title rows; the view drives it through this pair.</summary>
    public bool SetTitleMenuVisible(bool visible) => _session?.SetTitleMenuVisible(visible) ?? false;
    public void RestartTitleMenu() => _session?.RestartTitleMenu();
    public void AdvanceFrame()
    {
        if (_session == null) return;
        try
        {
            _session.AdvanceFrame();
        }
        catch (Exception ex)
        {
            LastError = ex.ToString();
            WriteCrashLog(LastError);
            _session.Fail("unhandled exception: " + ex.Message);
        }
        if (_session.Phase == "failed" && !_faultReported)
        {
            _faultReported = true;
            string reason = LastError.Length > 0 ? LastError : "session entered failed phase";
            if (_ui != null && GodotObject.IsInstanceValid(_ui))
            {
                try
                {
                    _ui.Call("report_fault", reason);
                }
                catch (Exception ex)
                {
                    GD.PushError($"[GameSessionController] failed to show fault modal: {ex.Message}");
                }
            }
        }
    }
    public bool SaveGame() => _session?.SaveGame() ?? false;
    public bool SaveGameToSlot(int slot, bool refreshUi = true) => _session?.SaveGameToSlot(slot, refreshUi) ?? false;
    public void RefreshSaveUiForSlot(int slot) => _session?.RefreshSaveUiForSlot(slot);
    public void InvalidateSaveCache() => _session?.InvalidateSaveCache();
    public bool LoadGame() => _session?.LoadGame() ?? false;
    public bool LoadGameFrom(string path) => _session?.LoadGameFrom(path) ?? false;
    public bool LoadGameFromSlot(int slot) => _session?.LoadGameFromSlot(slot) ?? false;
    public bool SaveQuick() => _session?.SaveGameTo(QuickSavePath()) ?? false;
    public bool LoadQuick() => _session?.LoadGameFrom(QuickSavePath()) ?? false;
    /// <summary>Same load entry point, kept distinct for callers that want the status line.</summary>
    public bool LoadGameWithStatus() => _session?.LoadGame() ?? false;
    /// <summary>True when the last successful load came from the .bak rotation.</summary>
    public bool LoadedFromBackup => _session?.LoadedFromBackup ?? false;
    /// <summary>"main", "backup" or "none" for the last load attempt.</summary>
    public string LoadedFrom => _session?.LoadedFromName ?? "none";
    public bool LoadRetailSave(string path, int slotIndex = 0) =>
        _session?.LoadRetailSave(path, slotIndex) ?? false;

    /// <summary>Validate save JSON and return an empty string on success or an error message.</summary>
    public string ValidateSaveJson(string json) =>
        GameSession.ValidateSaveJson(json, out string error) ? "" : error;

    /// <summary>Import a retail .sav file into save_NN.json without altering the live session.</summary>
    public bool ImportRetailSaveToSlot(string savPath, int targetSlot)
    {
        if (_session == null)
        {
            LastError = "session not initialized";
            return false;
        }
        bool ok = _session.ImportRetailSaveToSlot(savPath, targetSlot, out string error);
        LastError = ok ? "" : error;
        return ok;
    }

    /// <summary>Import a retail System.sav file into System.json without altering the live session.</summary>
    public bool ImportRetailSystemSave(string savPath) => ImportRetailSystemSaveTo(savPath, "System.sav");

    /// <summary>Import a retail System.sav or system2.sav file into its matching JSON file without altering the live session.</summary>
    public bool ImportRetailSystemSaveTo(string savPath, string targetFileName)
    {
        if (_session == null)
        {
            LastError = "session not initialized";
            return false;
        }
        bool ok = _session.ImportRetailSystemSaveTo(savPath, targetFileName, out string error);
        LastError = ok ? "" : error;
        return ok;
    }

    /// <summary>Validate a retail .sav file and return an empty string on success or an error message.</summary>
    public string ValidateRetailSave(string savPath) =>
        GameSession.ValidateRetailSave(savPath, out string error) ? "" : error;

    /// <summary>Export one 1-based slot into a retail WOLF .sav file.</summary>
    public bool ExportSlotToRetailSav(int slot, string destPath)
    {
        if (_session == null)
        {
            LastError = "session not initialized";
            return false;
        }
        bool ok = _session.ExportSlotToRetailSav(slot, destPath, out string error);
        LastError = ok ? "" : error;
        return ok;
    }

    /// <summary>Export System.json into a retail WOLF System.sav file.</summary>
    public bool ExportSystemToRetailSav(string destPath)
    {
        if (_session == null)
        {
            LastError = "session not initialized";
            return false;
        }
        bool ok = _session.ExportSystemToRetailSav(destPath, out string error);
        LastError = ok ? "" : error;
        return ok;
    }

    /// <summary>Export all slots and optional thumbnails as retail .sav files into destDir; returns count or -1 on error.</summary>
    public int ExportAllToRetailSavDir(string destDir, bool includeThumbnails = true)
    {
        if (_session == null)
        {
            LastError = "session not initialized";
            return -1;
        }
        bool ok = _session.ExportAllToRetailSavDir(destDir, includeThumbnails, out int count, out string error);
        LastError = ok ? "" : error;
        return ok ? count : -1;
    }

    /// <summary>Probe any supported save file by content and return a JSON probe report.</summary>
    public string ProbeSaveFile(string path) => GameSession.ProbeSaveFile(path);

    /// <summary>Content-first auto-detect import into save_NN.json without altering the live session.</summary>
    public bool ImportSaveFileToSlot(string path, int slot)
    {
        if (_session == null)
        {
            LastError = "session not initialized";
            return false;
        }
        bool ok = _session.ImportSaveFileToSlot(path, slot, out string error);
        LastError = ok ? "" : error;
        return ok;
    }

    /// <summary>Content-first auto-detect system save import (Steam/DLsite WOLF, Native JSON, or HBOX RPG Common).</summary>
    public bool ImportSystemSaveFile(string path, string targetFileName = "System.json")
    {
        if (_session == null)
        {
            LastError = "session not initialized";
            return false;
        }
        bool ok = _session.ImportSystemSaveFile(path, targetFileName, out string error);
        LastError = ok ? "" : error;
        return ok;
    }

    /// <summary>Import a multi-slot HBOX localStorage JSON dump into the save directory; returns imported count or -1 on error.</summary>
    public int ImportHboxBundleToSaveDir(string path)
    {
        if (_session == null)
        {
            LastError = "session not initialized";
            return -1;
        }
        bool ok = _session.ImportHboxBundleToSaveDir(path, out int count, out string error);
        LastError = ok ? "" : error;
        return ok ? count : -1;
    }

    /// <summary>Export one 1-based slot to a target format (steam.wolf, dlsite.wolf, hbox.rmmv, native.json).</summary>
    public bool ExportSlotToFormat(int slot, string formatId, string destPath)
    {
        if (_session == null)
        {
            LastError = "session not initialized";
            return false;
        }
        bool ok = _session.ExportSlotToFormat(slot, formatId, destPath, out string error);
        LastError = ok ? "" : error;
        return ok;
    }

    /// <summary>Export all existing slots into destDir in a target format; returns file count or -1 on error.</summary>
    public int ExportAllToFormatDir(string formatId, string destDir, bool includeThumbnails = true)
    {
        if (_session == null)
        {
            LastError = "session not initialized";
            return -1;
        }
        bool ok = _session.ExportAllToFormatDir(formatId, destDir, includeThumbnails, out int count, out string error);
        LastError = ok ? "" : error;
        return ok ? count : -1;
    }

    /// <summary>Return a JSON array summarizing all existing save_01..99.json slots.</summary>
    public string GetExistingSlotsJson() => _session?.GetExistingSlotsJson() ?? "[]";
    public void MoveLeader(int dx, int dy, int facing) => _session?.MoveLeader(dx, dy, facing);
    public void PressActionKey() => _session?.PressActionKey();
    public void PickChoice(int index) => _session?.PickChoice(index);
    public void SelectTitleChoice(int index) => _session?.SelectTitleChoice(index);
    public void CancelChoice() => _session?.CancelChoice();
    public void DismissMessage() => _session?.DismissMessage();
    public void ShowMessage(string text, int face) => _session?.ShowMessage(text, face);
    public void NotifyMessageClosed() => _session?.NotifyMessageClosed();
    public void ShowChoices(string[] options) => _session?.ShowChoices(options);
    public void QueueTeleport(int target, int map, int x, int y, int options) =>
        _session?.QueueTeleport(target, map, x, y, options);

    public void Fail(string reason) => _session?.Fail(reason);

    private static string DefaultDataPath() => Path.Combine(AppPaths.GameDataDir(), "programs.json");

    private static void WriteCrashLog(string detail)
    {
        try
        {
            string path = ProjectSettings.GlobalizePath("user://crash.log");
            File.AppendAllText(path,
                $"[{DateTime.UtcNow:O}] {detail}{System.Environment.NewLine}{System.Environment.NewLine}");
        }
        catch (Exception ex)
        {
            GD.PushError($"[GameSessionController] crash log write failed: {ex.Message}");
        }
    }

    // ProjectSettings owns the user:// mapping; the core session layer writes plain OS paths.
    // Tests point LWsmf_SAVE_DIR at a scratch dir: opcodes 220/221/222 persist system data,
    // and a previous run's file would otherwise flip the first-run route branches.
    private static string DefaultSavePath()
    {
        string? scratch = System.Environment.GetEnvironmentVariable("LWsmf_SAVE_DIR");
        if (!string.IsNullOrWhiteSpace(scratch))
        {
            // One directory per test process: a shared scratch would carry system data from
            // the previous gate step into the next, the same leak this isolates against.
            string dir = Path.Combine(scratch, "run-" + System.Environment.ProcessId);
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, "save_01.json");
        }
        return ProjectSettings.GlobalizePath("user://save_01.json");
    }

    public string QuickSavePath()
    {
        string basePath = _savePath.Length > 0 ? _savePath : DefaultSavePath();
        return Path.Combine(Path.GetDirectoryName(basePath) ?? ".", "quicksave.json");
    }

    /// <summary>View bridge: every core callback becomes one named call on the GDScript root.</summary>
    private sealed class CallableView : IGameSessionView
    {
        private static readonly string[] SnapshotFlagKeys = { "blend", "scale_mode" };
        private readonly Godot.Control _host;

        public CallableView(Godot.Control host) => _host = host;

        private bool HostAlive => GodotObject.IsInstanceValid(_host);

        private static bool TryGetInt(Godot.Collections.Dictionary dict, string key, out int value)
        {
            if (dict.TryGetValue(key, out Variant raw) && raw.VariantType != Variant.Type.Nil)
            {
                value = raw.AsInt32();
                return true;
            }
            value = 0;
            return false;
        }

        private static int GetInt(Godot.Collections.Dictionary dict, string key, int fallback) =>
            TryGetInt(dict, key, out int value) ? value : fallback;

        private static string GetString(Godot.Collections.Dictionary dict, string key, string fallback) =>
            dict.TryGetValue(key, out Variant raw) && raw.VariantType != Variant.Type.Nil
                ? raw.AsString()
                : fallback;

        private static bool GetBool(Godot.Collections.Dictionary dict, string key, bool fallback) =>
            dict.TryGetValue(key, out Variant raw) && raw.VariantType != Variant.Type.Nil
                ? raw.AsBool()
                : fallback;

        public void SetStatus(string line)
        {
            if (HostAlive) _host.Call("_on_session_status", line);
        }

        public void SetMapHud(int x, int y, string text)
        {
            if (HostAlive) _host.Call("_on_session_hud", x, y, text);
        }

        public void ShowMap(MapDefinition map, MapRuntime runtime, int leaderX, int leaderY)
        {
            if (HostAlive) _host.Call("_on_session_map", map.Id, leaderX, leaderY);
        }

        public void ShowMessage(string text, int face)
        {
            if (HostAlive) _host.Call("_on_message", text, face);
        }

        public void HideMessage()
        {
            if (HostAlive) _host.Call("_on_message_closed");
        }

        public void ShowChoices(string[] options, int selected)
        {
            if (HostAlive) _host.Call("_on_choices", options, selected);
        }

        public void HideChoices()
        {
            if (HostAlive) _host.Call("_on_choices_closed");
        }

        public void OnLoadCompleted()
        {
            if (HostAlive) _host.Call("_on_load_completed");
        }

        public void ClearPictures()
        {
            if (HostAlive) _host.Call("_on_clear_pictures");
        }

        public void RestorePictures(IReadOnlyList<SavedPicture> pictures)
        {
            if (HostAlive) _host.Call("_on_restore_pictures", JsonSerializer.Serialize(pictures, LwsmfJsonContext.Default.IReadOnlyListSavedPicture));
        }

        public IReadOnlyList<SavedPicture> SnapshotPictures()
        {
            var result = new List<SavedPicture>();
            if (!HostAlive) return result;
            Variant raw = _host.Call("_on_snapshot_pictures");
            if (raw.VariantType != Variant.Type.Array) return result;
            foreach (var item in raw.AsGodotArray())
            {
                if (item.VariantType != Variant.Type.Dictionary) continue;
                var entry = item.AsGodotDictionary();
                if (!TryGetInt(entry, "number", out int number)) continue;
                var saved = new SavedPicture
                {
                    Number = number,
                    Kind = GetInt(entry, "kind", 0),
                    Action = GetInt(entry, "action", 0),
                    File = GetString(entry, "file", ""),
                    Text = GetString(entry, "text", ""),
                    Anchor = GetInt(entry, "anchor", 0),
                };
                if (entry.TryGetValue("args", out Variant argsVar) && argsVar.VariantType == Variant.Type.Array)
                {
                    foreach (var arg in argsVar.AsGodotArray())
                    {
                        saved.Args.Add(arg.AsInt32());
                    }
                }
                if (entry.TryGetValue("flags", out Variant flagsVar) && flagsVar.VariantType == Variant.Type.Dictionary)
                {
                    var flagsDict = flagsVar.AsGodotDictionary();
                    Dictionary<string, int>? parsedFlags = null;
                    foreach (string key in SnapshotFlagKeys)
                    {
                        if (TryGetInt(flagsDict, key, out int fv) && fv != 0)
                        {
                            parsedFlags ??= new Dictionary<string, int>();
                            parsedFlags[key] = fv;
                        }
                    }
                    saved.Flags = parsedFlags;
                }
                result.Add(saved);
            }
            return result;
        }

        public void RestoreAudio(IReadOnlyList<SavedAudio> audio)
        {
            if (HostAlive) _host.Call("_on_restore_audio", JsonSerializer.Serialize(audio, LwsmfJsonContext.Default.IReadOnlyListSavedAudio));
        }

        public IReadOnlyList<SavedAudio> SnapshotAudio()
        {
            var result = new List<SavedAudio>();
            if (!HostAlive) return result;
            Variant raw = _host.Call("_on_snapshot_audio");
            if (raw.VariantType != Variant.Type.Array) return result;
            foreach (var item in raw.AsGodotArray())
            {
                if (item.VariantType != Variant.Type.Dictionary) continue;
                var entry = item.AsGodotDictionary();
                if (!TryGetInt(entry, "channel", out int channel)) continue;
                result.Add(new SavedAudio
                {
                    Channel = channel,
                    File = GetString(entry, "file", ""),
                    Volume = GetInt(entry, "volume", 100),
                    Loop = GetBool(entry, "loop", false),
                    LoopPoint = GetInt(entry, "loop_point", 0),
                    Tempo = GetInt(entry, "tempo", 100),
                    PositionMs = GetInt(entry, "position_ms", 0),
                });
            }
            return result;
        }

        public bool HasMessage => HostAlive && _host.Call("_on_has_message").AsBool();

        public string MessageText => HostAlive ? _host.Call("_on_message_text").AsString() : "";
    }
}
