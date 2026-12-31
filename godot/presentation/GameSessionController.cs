using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Godot;
using Lwsmf.Core;

namespace Lwsmf.Presentation;

/// <summary>Godot adapter for <see cref="GameSession"/>; the core stays Godot-free and
/// GameRoot.gd owns no game rules.</summary>
[GlobalClass]
public partial class GameSessionController : Node
{
    private GameSession? _session;
    private VmController? _vm;
    private Godot.Control? _ui;
    private string _savePath = "";
    private string _activeSaveProfile = "default";
    private bool _faultReported;
    private int _bootHeapCompacted;
    private bool _reseedRngOnLoad;
    private bool _deterministicRng;
    private bool _autoBattleCommands;
    private bool _legacyOracleCompatMode;

    public bool Valid => _session != null;
    internal GameSession? InnerSession => _session;
    public string LastError { get; private set; } = "";
    /// <summary>Increments whenever a fresh GameSession (and fresh AutoEvents) is constructed.</summary>
    public int Generation { get; private set; }
    public bool ScriptedInput => _session?.ScriptedInput ?? false;
    public bool ReseedRngOnLoad => _session?.ReseedRngOnLoad ?? _reseedRngOnLoad;
    public bool DeterministicRng => _session?.DeterministicRng ?? _deterministicRng;
    public bool AutoBattleCommands => _session?.AutoBattleCommands ?? _autoBattleCommands;
    public bool LegacyOracleCompatMode => _session?.LegacyOracleCompatMode ?? _legacyOracleCompatMode;

    /// <summary>Enable or disable clock-based event RNG reseeding on save load; persists across Rebuild.</summary>
    public void SetReseedRngOnLoad(bool enabled)
    {
        _reseedRngOnLoad = enabled;
        if (_session != null) _session.ReseedRngOnLoad = enabled;
    }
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
    public string ActiveSaveProfile => _activeSaveProfile;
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
    public bool HasCommonEvent(int eventId) => _session?.HasCommonEvent(eventId) ?? false;

    public string DescribeEvent(int eventId) => _session?.DescribeEvent(eventId) ?? "missing";
    public string DescribeInstances() => _session?.DescribeInstances() ?? "";
    public bool HasForegroundInstance() => _session?.HasForegroundInstance() ?? false;
    public string GetForegroundStackSignature() => _session?.GetForegroundStackSignature() ?? "";
    public string GetLastSaveAuditSummary() => _session?.LastSaveAudit?.FormatSummary() ?? "none";
    public string LastImportNotice => PathRedactor.Redact(_session?.LastImportNotice ?? "");
    public uint MovementDeny => _session?.MovementDeny ?? 0;
    public uint BasicAllDeny => _session?.BasicAllDeny ?? 0;

    private readonly int[] _endFrameSessionPacked = new int[4];
    private readonly int[] _stepFramePacked = new int[16];

    /// <summary>
    /// Borrowed until the next step. Slots 0–9 match EndFrameQueryPacked, 10–13 match
    /// EndFrameSessionPacked, and 14–15 are reserved. Input observations are consumed once.
    /// </summary>
    public int[] StepFramePacked(
        float pointerX, float pointerY, bool leftPressed, bool rightPressed, bool middlePressed,
        int wheelNotch, int wallSecond, uint heldMask, bool cgInputBlocked, bool modalReleaseGuard,
        bool scriptedInput)
    {
        if (_vm != null)
        {
            _vm.BeginFrameInputWithKeyStatePacked(pointerX, pointerY, leftPressed, rightPressed,
                middlePressed, wheelNotch, wallSecond, heldMask, cgInputBlocked, modalReleaseGuard, scriptedInput);
            AdvanceFrame();
            _vm.WriteEndFrameQuery(_stepFramePacked);
        }
        WriteEndFrameSession(_stepFramePacked.AsSpan(10));
        return _stepFramePacked;
    }

    /// <summary>
    /// Packed end-of-frame session query (reused single-frame borrowed buffer; do not retain across frames):
    /// [0]=Frames, [1]=PhaseCode (0=boot, 1=title, 2=newgame, 3=bedroom, 4=failed),
    /// [2]=HasCommonEvent(131), [3]=BasicAllDeny.
    /// </summary>
    public int[] EndFrameSessionPacked()
    {
        WriteEndFrameSession(_endFrameSessionPacked);
        return _endFrameSessionPacked;
    }

    private void WriteEndFrameSession(Span<int> result)
    {
        result[0] = Frames;
        result[1] = Phase switch
        {
            "boot" => 0,
            "title" => 1,
            "newgame" => 2,
            "bedroom" => 3,
            "failed" => 4,
            _ => -1,
        };
        result[2] = HasCommonEvent(131) ? 1 : 0;
        result[3] = unchecked((int)BasicAllDeny);
    }

    private const long MaxCrashLogBytes = 512L * 1024L;

    /// <summary>Wire the session to the live VM and the GDScript root. Call before StartTitle.</summary>
    public void Setup(VmController vm, Godot.Control ui) => Setup(vm, ui, "");

    public void Setup(VmController vm, Godot.Control ui, string savePath)
    {
        try
        {
            _vm = vm;
            _ui = ui;
            LastError = "";
            _faultReported = false;
            _savePath = savePath;
            string profileHash = vm.ModVfs?.ScriptProfileHash ?? "";
            string effectiveSavePath;
            if (savePath.Length > 0)
            {
                effectiveSavePath = savePath;
                _activeSaveProfile = "custom";
            }
            else
            {
                string legacyHash = vm.ModVfs?.LegacyScriptProfileHash ?? "";
                if (!string.IsNullOrWhiteSpace(profileHash) && !string.IsNullOrWhiteSpace(legacyHash))
                {
                    string defaultBaseSave = DefaultSavePath("");
                    SaveSlotStore.TryMigrateLegacyProfileDir(defaultBaseSave, profileHash, legacyHash);
                }
                effectiveSavePath = DefaultSavePath(profileHash);
                _activeSaveProfile = string.IsNullOrWhiteSpace(profileHash) ? "default" : profileHash;
            }
            _session = new GameSession(vm, new CallableView(ui, vm), DefaultDataPath(), effectiveSavePath);
            _session.ReseedRngOnLoad = _reseedRngOnLoad;
            _session.DeterministicRng = _deterministicRng;
            _session.AutoBattleCommands = _autoBattleCommands;
            _session.LegacyOracleCompatMode = _legacyOracleCompatMode;
            vm.SaveDirectory = Path.GetDirectoryName(_session.SavePath) ?? "";
            Generation++;
        }
        catch (Exception ex)
        {
            _session = null;
            LastError = PathRedactor.Redact(ex.Message);
            WriteCrashLog(ex.ToString());
        }
    }

    /// <summary>Replace the session because AutoEvents is session-scoped; only a fresh
    /// session can re-arm one-shot conditions after a fault return.</summary>
    public bool Rebuild()
    {
        if (_vm == null || _ui == null) return false;
        try
        {
            LastError = "";
            _faultReported = false;
            _vm.ResetSessionState();
            Setup(_vm, _ui, _savePath);
            return _session != null;
        }
        catch (Exception ex)
        {
            LastError = PathRedactor.Redact(ex.Message);
            WriteCrashLog(ex.ToString());
            return false;
        }
    }

    /// <summary>Blocking collection for the fully visible title logo hold. Rebuilds do not rearm it.</summary>
    public void CompactManagedHeap()
    {
        if (Phase != "title" || Interlocked.Exchange(ref _bootHeapCompacted, 1) != 0) return;
        TrimManagedMemory(aggressive: true);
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

        if (!OperatingSystem.IsAndroid() && !OperatingSystem.IsIOS())
            System.Runtime.GCSettings.LargeObjectHeapCompactionMode =
                System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
    }

    public void SetScriptedInput(bool value)
    {
        _deterministicRng = value;
        _autoBattleCommands = value;
        _legacyOracleCompatMode = value;
        if (_session == null) return;
        _session.ScriptedInput = value;
        _session.DeterministicRng = value;
        _session.AutoBattleCommands = value;
        _session.LegacyOracleCompatMode = value;
    }

    public void SetAutoPickChoice(bool value)
    {
        if (_session != null) _session.AutoPickChoice = value;
    }

    /// <summary>Scripted input with live WOLF VM semantics and compatibility mode disabled.</summary>
    public void SetLiveSemanticsScriptedInput(bool value)
    {
        _deterministicRng = false;
        _autoBattleCommands = false;
        _legacyOracleCompatMode = false;
        if (_session == null) return;
        _session.ScriptedInput = value;
        _session.LegacyOracleCompatMode = false;
        _session.DeterministicRng = false;
        _session.AutoBattleCommands = false;
    }

    public void SetDeterministicRng(bool value)
    {
        _deterministicRng = value;
        if (_session != null) _session.DeterministicRng = value;
    }

    public void SetAutoBattleCommands(bool value)
    {
        _autoBattleCommands = value;
        if (_session != null) _session.AutoBattleCommands = value;
    }

    public void SetLegacyOracleCompatMode(bool value)
    {
        _legacyOracleCompatMode = value;
        if (_session != null) _session.LegacyOracleCompatMode = value;
    }

    public bool StartTitle() => TrySessionBool(s => s.StartTitle());

    public bool SetTitleMenuVisible(bool visible) => TrySessionBool(s => s.SetTitleMenuVisible(visible));
    public void RestartTitleMenu() => TrySessionAction(s => s.RestartTitleMenu());
    public void AdvanceFrame()
    {
        if (_session == null) return;
        bool threwInFrame = false;
        try
        {
            _session.AdvanceFrame();
        }
        catch (Exception ex)
        {
            threwInFrame = true;
            LastError = PathRedactor.Redact(ex.ToString());
            WriteCrashLog(LastError);
            _session.Fail("unhandled exception: " + PathRedactor.Redact(ex.Message));
        }
        if (_session.Phase == "failed" && !_faultReported)
        {
            _faultReported = true;
            string reason;
            if (threwInFrame && LastError.Length > 0)
            {
                reason = PathRedactor.Redact(LastError);
            }
            else if (!string.IsNullOrWhiteSpace(_vm?.FaultReason))
            {
                reason = PathRedactor.Redact(_vm.FaultReason);
            }
            else
            {
                reason = "session entered failed phase";
            }
            if (_ui != null && GodotObject.IsInstanceValid(_ui))
            {
                try
                {
                    _ui.Call("report_fault", reason);
                }
                catch (Exception ex)
                {
                    GD.PushError($"[GameSessionController] failed to show fault modal: {PathRedactor.Redact(ex.Message)}");
                }
            }
        }
    }
    public bool SaveGame() => TrySessionBool(s => s.SaveGame());
    public bool PersistRetailMasterVolume(int pct) => TrySessionBool(s => s.PersistRetailMasterVolume(pct));
    public bool SaveGameToSlot(int slot, bool refreshUi = true) => TrySessionBool(s => s.SaveGameToSlot(slot, refreshUi));
    public bool DeleteSlot(int slot, bool refreshUi = true) => TrySessionBool(s => s.DeleteSlot(slot, refreshUi));
    public void RefreshSaveUiForSlot(int slot)
    {
        _vm?.InvalidateBridgedPictureCache();
        TrySessionAction(s => s.RefreshSaveUiForSlot(slot));
    }

    public void InvalidateSaveCache()
    {
        _vm?.InvalidateBridgedPictureCache();
        TrySessionAction(s => s.InvalidateSaveCache());
    }

    public bool LoadGame() => TrySessionBool(s => s.LoadGame());
    private int _mapTilesWarmStarted;
    private ConcurrentDictionary<int, byte> _warmMaps = new();
    private (int Session, long Programs) _warmGeneration;

    public bool LoadGameFrom(string path) => TrySessionBool(s => s.LoadGameFrom(path));
    public bool LoadGameFromSlot(int slot) => TrySessionBool(s => s.LoadGameFromSlot(slot));

    public Godot.Collections.Dictionary GetCachedSlotPrefetchAssets(int slot)
    {
        var result = new Godot.Collections.Dictionary
        {
            ["map_id"] = -1,
            ["pictures"] = Array.Empty<string>(),
            ["audio"] = Array.Empty<string>(),
        };
        if (_session == null) return result;
        try
        {
            var (mapId, pictures, audio) = _session.GetCachedSlotPrefetchAssets(slot);
            result["map_id"] = mapId;
            result["pictures"] = pictures.ToArray();
            result["audio"] = audio.ToArray();
        }
        catch (Exception ex)
        {
            GD.PushError($"[GameSessionController] GetCachedSlotPrefetchAssets({slot}) failed: {PathRedactor.Redact(ex.Message)}");
        }
        return result;
    }

    public void WarmMapProgramAsync(int mapId)
    {
        if (_session == null || mapId <= 0) return;
        long generation = ProgramLoader.CacheGeneration;
        if (_warmGeneration != (Generation, generation))
        {
            _warmGeneration = (Generation, generation);
            _warmMaps = new();
        }
        // A retired worker can only release its own generation's reservation.
        var maps = _warmMaps;
        if (!maps.TryAdd(mapId, 0)) return;
        string path = DefaultDataPath();
        _ = Task.Run(() =>
        {
            if (!ProgramLoader.WarmMapById(path, mapId, generation))
                maps.TryRemove(mapId, out _);
        });
    }

    public void WarmMapTilesAsync(string mapTilesPath)
    {
        if (string.IsNullOrWhiteSpace(mapTilesPath)) return;
        if (Interlocked.CompareExchange(ref _mapTilesWarmStarted, 1, 0) != 0) return;
        string pathCopy = mapTilesPath;
        _ = Task.Run(() =>
        {
            try
            {
                if (MapTileData.Load(pathCopy) == null)
                {
                    Interlocked.Exchange(ref _mapTilesWarmStarted, 0);
                }
            }
            catch
            {
                Interlocked.Exchange(ref _mapTilesWarmStarted, 0);
            }
        });
    }
    public bool SaveQuick() => TrySessionBool(s => s.SaveGameTo(QuickSavePath()));
    public bool LoadQuick() => TrySessionBool(s => s.LoadGameFrom(QuickSavePath()));
    public bool HasBgResume() => _session?.HasBgResume() ?? (SaveCodec.Read(BgResumePath()) != null);
    public bool HasNewerBgResume() => _session?.HasNewerBgResume() ?? false;
    public bool HasAnyRecoverySave() => _session?.HasAnyRecoverySave() ?? HasSave;
    public bool LoadLatestRecoverySave() => TrySessionBool(s => s.LoadLatestRecoverySave());
    public string LastLoadWarning => PathRedactor.Redact(_session?.LastLoadWarning ?? "");
    public string LastLoadStatus => _session?.LastLoadStatus switch
    {
        SaveReadStatus.NotFound => "not_found",
        SaveReadStatus.CorruptOrInvalid => "corrupt",
        SaveReadStatus.IoError => "io_error",
        _ => "ok",
    };
    public string LastLoadError => PathRedactor.Redact(_session?.LastLoadError ?? "");
    public bool SaveBgResume() => TrySessionBool(s => s.SaveBgResume());
    public bool LoadBgResume() => TrySessionBool(s => s.LoadBgResume());
    public void ClearBgResume() => TrySessionAction(s => s.ClearBgResume());
    public bool LoadGameWithStatus() => TrySessionBool(s => s.LoadGame());
    public bool LoadedFromBackup => _session?.LoadedFromBackup ?? false;
    /// <summary>"main", "backup" or "none" for the last load attempt.</summary>
    public string LoadedFrom => _session?.LoadedFromName ?? "none";
    public bool LoadRetailSave(string path, int slotIndex = 0) =>
        TrySessionBool(s => s.LoadRetailSave(path, slotIndex));

    /// <summary>Validate save JSON and return an empty string on success or an error message.</summary>
    public string ValidateSaveJson(string json)
    {
        try
        {
            return GameSession.ValidateSaveJson(json, out string error) ? "" : PathRedactor.Redact(error);
        }
        catch (Exception ex)
        {
            string safeErr = PathRedactor.Redact(ex.Message);
            LastError = safeErr;
            return safeErr;
        }
    }

    /// <summary>Import a retail .sav file into save_NN.json without altering the live session.</summary>
    public bool ImportRetailSaveToSlot(string savPath, int targetSlot) =>
        TrySessionTransfer((GameSession s, out string error) => s.ImportRetailSaveToSlot(savPath, targetSlot, out error));

    public bool ImportRetailSystemSave(string savPath) => ImportRetailSystemSaveTo(savPath, "System.sav");

    /// <summary>Import a retail System.sav or system2.sav file into its matching JSON file without altering the live session.</summary>
    public bool ImportRetailSystemSaveTo(string savPath, string targetFileName) =>
        TrySessionTransfer((GameSession s, out string error) => s.ImportRetailSystemSaveTo(savPath, targetFileName, out error));

    public string ValidateRetailSave(string savPath)
    {
        try
        {
            return GameSession.ValidateRetailSave(savPath, out string error) ? "" : PathRedactor.Redact(error);
        }
        catch (Exception ex)
        {
            string safeErr = PathRedactor.Redact(ex.Message);
            LastError = safeErr;
            return safeErr;
        }
    }

    public bool ExportSlotToRetailSav(int slot, string destPath) =>
        TrySessionTransfer((GameSession s, out string error) => s.ExportSlotToRetailSav(slot, destPath, out error));

    public bool ExportSystemToRetailSav(string destPath) =>
        TrySessionTransfer((GameSession s, out string error) => s.ExportSystemToRetailSav(destPath, out error));

    /// <summary>Export all slots and optional thumbnails as retail .sav files into destDir; returns count or -1 on error.</summary>
    public int ExportAllToRetailSavDir(string destDir, bool includeThumbnails = true) =>
        TrySessionCountTransfer((GameSession s, out int count, out string error) =>
            s.ExportAllToRetailSavDir(destDir, includeThumbnails, out count, out error));

    /// <summary>Probe any supported save file by content and return a JSON probe report.</summary>
    public string ProbeSaveFile(string path)
    {
        try
        {
            string rawJson = PathRedactor.Redact(GameSession.ProbeSaveFile(path));
            SaveProbeOutputDto? dto = JsonSerializer.Deserialize(rawJson, LwsmfJsonContext.Default.SaveProbeOutputDto);
            if (dto != null && !string.IsNullOrEmpty(dto.Error))
            {
                dto.Error = PathRedactor.Redact(dto.Error);
                rawJson = JsonSerializer.Serialize(dto, LwsmfJsonContext.Default.SaveProbeOutputDto);
            }
            return PathRedactor.Redact(rawJson);
        }
        catch (Exception ex)
        {
            string safeErr = PathRedactor.Redact(ex.Message);
            LastError = safeErr;
            WriteCrashLog(ex.ToString());
            return "{\"ok\":false,\"error\":\"" + JsonEncodedText.Encode(safeErr).Value + "\"}";
        }
    }

    public bool ImportSaveFileToSlot(string path, int slot) =>
        TrySessionTransfer((GameSession s, out string error) => s.ImportSaveFileToSlot(path, slot, out error));

    public bool ImportSystemSaveFile(string path, string targetFileName = "System.json") =>
        TrySessionTransfer((GameSession s, out string error) => s.ImportSystemSaveFile(path, targetFileName, out error));

    /// <summary>Import a multi-slot HBOX localStorage JSON dump into the save directory; returns imported count or -1 on error.</summary>
    public int ImportHboxBundleToSaveDir(string path) =>
        TrySessionCountTransfer((GameSession s, out int count, out string error) =>
            s.ImportHboxBundleToSaveDir(path, out count, out error));

    /// <summary>Import a multi-slot Unity R24 WOLFSAVE-B1 text bundle into the save directory; returns imported count or -1 on error.</summary>
    public int ImportR24BundleToSaveDir(string path) =>
        TrySessionCountTransfer((GameSession s, out int count, out string error) =>
            s.ImportR24BundleToSaveDir(path, out count, out error));

    public bool ExportSlotToFormat(int slot, string formatId, string destPath) =>
        TrySessionTransfer((GameSession s, out string error) => s.ExportSlotToFormat(slot, formatId, destPath, out error));

    /// <summary>Export all existing manual slots into a Unity R24 WOLFSAVE-B1 text file; returns slot count or -1 on error.</summary>
    public int ExportAllToR24BundleFile(string destPath) =>
        TrySessionCountTransfer((GameSession s, out int count, out string error) =>
            s.ExportAllToR24BundleFile(destPath, out count, out error));

    /// <summary>Export all existing slots into destDir in a target format; returns file count or -1 on error.</summary>
    public int ExportAllToFormatDir(string formatId, string destDir, bool includeThumbnails = true) =>
        TrySessionCountTransfer((GameSession s, out int count, out string error) =>
            s.ExportAllToFormatDir(formatId, destDir, includeThumbnails, out count, out error));

    public string GetExistingSlotsJson()
    {
        if (_session == null) return "[]";
        try
        {
            return _session.GetExistingSlotsJson();
        }
        catch (Exception ex)
        {
            LastError = PathRedactor.Redact(ex.Message);
            WriteCrashLog(ex.ToString());
            return "[]";
        }
    }

    public void MoveLeader(int dx, int dy, int facing) => TrySessionAction(s => s.MoveLeader(dx, dy, facing));
    public void PressActionKey() => TrySessionAction(s => s.PressActionKey());
    public void PickChoice(int index) => TrySessionAction(s => s.PickChoice(index));
    public void SelectTitleChoice(int index) => TrySessionAction(s => s.SelectTitleChoice(index));
    public void CancelChoice() => TrySessionAction(s => s.CancelChoice());
    public void DismissMessage() => TrySessionAction(s => s.DismissMessage());
    public void ShowMessage(string text, int face) => TrySessionAction(s => s.ShowMessage(text, face));
    public void NotifyMessageClosed() => TrySessionAction(s => s.NotifyMessageClosed());
    public void ShowChoices(string[] options) => TrySessionAction(s => s.ShowChoices(options));
    public void QueueTeleport(int target, int map, int x, int y, int options) =>
        TrySessionAction(s => s.QueueTeleport(target, map, x, y, options));

    public void Fail(string reason) => TrySessionAction(s => s.Fail(reason));

    private delegate bool SessionTransferCall(GameSession session, out string error);
    private delegate bool SessionCountTransferCall(GameSession session, out int count, out string error);

    private bool TrySessionBool(Func<GameSession, bool> action)
    {
        if (_session == null)
        {
            LastError = "session not initialized";
            return false;
        }
        try
        {
            return action(_session);
        }
        catch (Exception ex)
        {
            LastError = PathRedactor.Redact(ex.Message);
            WriteCrashLog(ex.ToString());
            return false;
        }
    }

    private void TrySessionAction(Action<GameSession> action)
    {
        if (_session == null) return;
        try
        {
            action(_session);
        }
        catch (Exception ex)
        {
            LastError = PathRedactor.Redact(ex.Message);
            WriteCrashLog(ex.ToString());
        }
    }

    private bool TrySessionTransfer(SessionTransferCall action)
    {
        if (_session == null)
        {
            LastError = "session not initialized";
            return false;
        }
        try
        {
            bool ok = action(_session, out string error);
            LastError = ok ? "" : PathRedactor.Redact(error);
            return ok;
        }
        catch (Exception ex)
        {
            LastError = PathRedactor.Redact(ex.Message);
            WriteCrashLog(ex.ToString());
            return false;
        }
    }

    private int TrySessionCountTransfer(SessionCountTransferCall action)
    {
        if (_session == null)
        {
            LastError = "session not initialized";
            return -1;
        }
        try
        {
            bool ok = action(_session, out int count, out string error);
            LastError = ok ? "" : PathRedactor.Redact(error);
            return ok ? count : -1;
        }
        catch (Exception ex)
        {
            LastError = PathRedactor.Redact(ex.Message);
            WriteCrashLog(ex.ToString());
            return -1;
        }
    }

    private static string DefaultDataPath() => Path.Combine(AppPaths.GameDataDir(), "programs.json");

    internal static string RedactCrashDetail(string detail) => PathRedactor.Redact(detail);

    private static void WriteCrashLog(string detail)
    {
        try
        {
            string safeDetail = PathRedactor.Redact(detail);
            string path = ProjectSettings.GlobalizePath("user://crash.log");
            var info = new FileInfo(path);
            if (info.Exists && info.Length >= MaxCrashLogBytes)
            {
                File.Move(path, path + ".1", overwrite: true);
            }
            File.AppendAllText(path,
                $"[{DateTime.UtcNow:O}] {safeDetail}{System.Environment.NewLine}{System.Environment.NewLine}");
        }
        catch (Exception ex)
        {
            GD.PushError($"[GameSessionController] crash log write failed: {PathRedactor.Redact(ex.Message)}");
        }
    }

    // ProjectSettings owns user://; tests isolate LWsmf_SAVE_DIR because opcodes 220/221/222
    // persist system data that would otherwise alter first-run route branches.
    private static string DefaultSavePath(string? scriptProfileHash = null)
    {
        string? scratch = System.Environment.GetEnvironmentVariable("LWsmf_SAVE_DIR");
        string baseSavePath;
        if (!string.IsNullOrWhiteSpace(scratch))
        {
            // One directory per test process prevents system data leaking between gate steps.
            string dir = Path.Combine(scratch, "run-" + System.Environment.ProcessId);
            try
            {
                Directory.CreateDirectory(dir);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                GD.PushError($"[GameSessionController] failed to create scratch save directory: {PathRedactor.Redact(ex.Message)}");
            }
            baseSavePath = Path.Combine(dir, "save_01.json");
        }
        else
        {
            baseSavePath = ProjectSettings.GlobalizePath("user://save_01.json");
        }

        string resolved = SaveSlotStore.ResolveProfileSavePath(baseSavePath, scriptProfileHash);
        if (!string.Equals(resolved, baseSavePath, StringComparison.Ordinal))
        {
            string? profileDir = Path.GetDirectoryName(resolved);
            if (!string.IsNullOrEmpty(profileDir))
            {
                try
                {
                    Directory.CreateDirectory(profileDir);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    GD.PushError($"[GameSessionController] failed to create profile save directory: {PathRedactor.Redact(ex.Message)}");
                }
            }
        }
        return resolved;
    }

    public string QuickSavePath()
    {
        string basePath = _session?.SavePath ?? (_savePath.Length > 0 ? _savePath : DefaultSavePath(_vm?.ModVfs?.ScriptProfileHash));
        return Path.Combine(Path.GetDirectoryName(basePath) ?? ".", "quicksave.json");
    }

    public string BgResumePath()
    {
        if (_session != null) return _session.BgResumePath();
        string basePath = _savePath.Length > 0 ? _savePath : DefaultSavePath(_vm?.ModVfs?.ScriptProfileHash);
        return Path.Combine(Path.GetDirectoryName(basePath) ?? ".", GameSession.BgResumeFileName);
    }

    private sealed class CallableView(Godot.Control host, VmController vm) : IGameSessionView
    {
        private static readonly string[] SnapshotFlagKeys = { "blend", "scale_mode" };
        private readonly Godot.Control _host = host;

        private bool HostAlive => GodotObject.IsInstanceValid(_host);

        private static bool TryGetInt(Godot.Collections.Dictionary dict, string key, out int value)
        {
            if (dict.TryGetValue(key, out Variant raw) && raw.VariantType == Variant.Type.Int)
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
            dict.TryGetValue(key, out Variant raw)
            && (raw.VariantType == Variant.Type.String || raw.VariantType == Variant.Type.StringName)
                ? raw.AsString()
                : fallback;

        private static bool GetBool(Godot.Collections.Dictionary dict, string key, bool fallback) =>
            dict.TryGetValue(key, out Variant raw) && raw.VariantType == Variant.Type.Bool
                ? raw.AsBool()
                : fallback;

        private void CallHost(StringName method, params Variant[] args)
        {
            if (!HostAlive) return;
            try
            {
                _host.Call(method, args);
            }
            catch (Exception ex)
            {
                GD.PushError($"[GameSessionController] host call '{method}' failed: {PathRedactor.Redact(ex.Message)}");
            }
        }

        private bool TryCallHost(StringName method, out Variant result)
        {
            result = default;
            if (!HostAlive) return false;
            try
            {
                result = _host.Call(method);
                return true;
            }
            catch (Exception ex)
            {
                GD.PushError($"[GameSessionController] host call '{method}' failed: {PathRedactor.Redact(ex.Message)}");
                return false;
            }
        }

        public void SetStatus(string line) => CallHost("_on_session_status", PathRedactor.Redact(line));

        public void SetMapHud(int x, int y, string text) => CallHost("_on_session_hud", x, y, text);

        public void ShowMap(MapDefinition map, MapRuntime runtime, int leaderX, int leaderY) =>
            CallHost("_on_session_map", map.Id, leaderX, leaderY);

        public void ShowMessage(string text, int face) => CallHost("_on_message", text, face);

        public void HideMessage() => CallHost("_on_message_closed");

        public void ShowChoices(string[] options, int selected) => CallHost("_on_choices", options, selected);

        public void HideChoices() => CallHost("_on_choices_closed");

        public void OnLoadCompleted() => CallHost("_on_load_completed");

        public void ClearPictures()
        {
            vm.ClearBridgedPictures();
            CallHost("_on_clear_pictures");
        }

        private static readonly bool ProfileEnabled =
            string.Equals(System.Environment.GetEnvironmentVariable("LWSMF_PROFILE"), "1", StringComparison.Ordinal)
            || string.Equals(System.Environment.GetEnvironmentVariable("LWsmf_PROFILE"), "1", StringComparison.Ordinal);

        public void RestorePictures(IReadOnlyList<SavedPicture> pictures)
        {
            long t0 = ProfileEnabled ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
            vm.ClearBridgedPictures();
            var entries = new Godot.Collections.Array();
            for (int i = 0; i < pictures.Count; i++)
            {
                SavedPicture? picture = pictures[i];
                if (picture == null) continue;
                vm.RestoreBridgedPicture(picture);
                entries.Add(ToGodotPicture(picture));
            }
            long t1 = ProfileEnabled ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
            CallHost("_on_restore_pictures", entries);
            if (ProfileEnabled)
            {
                long t2 = System.Diagnostics.Stopwatch.GetTimestamp();
                double toMs = 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                GD.Print(
                    $"[LOAD_PROFILE_PICS] count={entries.Count} T4_bridge_ms={(t1 - t0) * toMs:F3} T5_host_ms={(t2 - t1) * toMs:F3}");
            }
        }

        /// <summary>Builds the picture slot entry the presentation layer consumes directly.</summary>
        private static Godot.Collections.Dictionary ToGodotPicture(SavedPicture picture)
        {
            var entry = new Godot.Collections.Dictionary
            {
                ["number"] = picture.Number,
                ["kind"] = picture.Kind,
            };
            if (!string.IsNullOrEmpty(picture.File)) entry["file"] = picture.File;
            if (!string.IsNullOrEmpty(picture.Text)) entry["text"] = picture.Text;
            if (picture.Anchor != 0) entry["anchor"] = picture.Anchor;
            if (picture.Args.Count > 0) entry["args"] = picture.Args.ToArray();
            if (picture.Flags != null && picture.Flags.Count > 0)
            {
                var flags = new Godot.Collections.Dictionary();
                foreach (KeyValuePair<string, int> flag in picture.Flags) flags[flag.Key] = flag.Value;
                entry["flags"] = flags;
            }
            if (picture.Animate != null && picture.Animate.Count > 0)
            {
                entry["animate"] = picture.Animate.ToArray();
            }
            if (picture.RollbackEffects290 is Godot.Collections.Dictionary rawEffects)
                entry["effects_290"] = rawEffects;
            else if (picture.Effects290 is JsonElement effects)
                entry["effects_290"] = ToGodotJson(effects);
            return entry;
        }

        /// <summary>Converts a decoded JSON value into the matching Godot container without re-encoding it.</summary>
        private static Variant ToGodotJson(JsonElement element)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Object:
                {
                    var obj = new Godot.Collections.Dictionary();
                    foreach (JsonProperty property in element.EnumerateObject())
                    {
                        obj[property.Name] = ToGodotJson(property.Value);
                    }
                    return obj;
                }
                case JsonValueKind.Array:
                {
                    var array = new Godot.Collections.Array();
                    foreach (JsonElement item in element.EnumerateArray()) array.Add(ToGodotJson(item));
                    return array;
                }
                case JsonValueKind.String:
                    return element.GetString() ?? "";
                case JsonValueKind.Number:
                    if (element.TryGetInt64(out long integral)
                        && integral >= int.MinValue && integral <= int.MaxValue)
                    {
                        return (int)integral;
                    }
                    return element.GetDouble();
                case JsonValueKind.True:
                    return true;
                case JsonValueKind.False:
                    return false;
                default:
                    return default;
            }
        }

        public IReadOnlyList<SavedPicture> SnapshotPictures() => SnapshotPicturesCore(forRollback: false);

        public IReadOnlyList<SavedPicture> SnapshotPicturesForRollback() => SnapshotPicturesCore(forRollback: true);

        private IReadOnlyList<SavedPicture> SnapshotPicturesCore(bool forRollback)
        {
            var result = new List<SavedPicture>();
            if (!TryCallHost("_on_snapshot_pictures", out Variant raw) || raw.VariantType != Variant.Type.Array)
                return result;
            foreach (var item in raw.AsGodotArray())
            {
                if (item.VariantType != Variant.Type.Dictionary) continue;
                var entry = item.AsGodotDictionary();
                if (!TryGetInt(entry, "number", out int number)) continue;
                // Transient UI slots never reach a save file, so the snapshot skips them
                // before they cost a slot object and an effect-state conversion.
                if (SaveMigrator.IsTransientUiPicture(number)) continue;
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
                        // JSON.parse_string in PictureStage yields Variant.Type.Float for integer args.
                        saved.Args.Add(arg.VariantType switch
                        {
                            Variant.Type.Int => arg.AsInt32(),
                            Variant.Type.Float => (int)Math.Round(arg.AsDouble()),
                            _ => 0,
                        });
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
                if (entry.TryGetValue("animate", out Variant animateVar) && animateVar.VariantType == Variant.Type.Array)
                {
                    var animateList = new List<int>();
                    foreach (var animItem in animateVar.AsGodotArray())
                    {
                        if (animItem.VariantType == Variant.Type.Int) animateList.Add(animItem.AsInt32());
                        else if (animItem.VariantType == Variant.Type.Float) animateList.Add((int)Math.Round(animItem.AsDouble()));
                    }
                    if (animateList.Count > 0) saved.Animate = animateList;
                }
                if (entry.TryGetValue("effects_290", out Variant fxVar) && fxVar.VariantType == Variant.Type.Dictionary)
                {
                    if (forRollback)
                    {
                        // Rollback snapshots stay in memory and are discarded on successful loads,
                        // so preserve the Godot dictionary directly instead of Stringify -> Parse -> Clone.
                        saved.RollbackEffects290 = fxVar.AsGodotDictionary();
                    }
                    else
                    {
                        string fxJson = Godot.Json.Stringify(fxVar);
                        using var fxDoc = JsonDocument.Parse(fxJson);
                        saved.Effects290 = fxDoc.RootElement.Clone();
                    }
                }
                result.Add(saved);
            }
            return result;
        }

        public void RestoreAudio(IReadOnlyList<SavedAudio> audio)
        {
            var entries = new Godot.Collections.Array();
            for (int i = 0; i < audio.Count; i++)
            {
                SavedAudio? track = audio[i];
                if (track == null) continue;
                entries.Add(new Godot.Collections.Dictionary
                {
                    ["channel"] = track.Channel,
                    ["file"] = track.File,
                    ["volume"] = track.Volume,
                    ["loop"] = track.Loop,
                    ["loop_point"] = track.LoopPoint,
                    ["tempo"] = track.Tempo,
                    ["position_ms"] = track.PositionMs,
                });
            }
            CallHost("_on_restore_audio", entries);
        }

        public IReadOnlyList<SavedAudio> SnapshotAudio()
        {
            var result = new List<SavedAudio>();
            if (!TryCallHost("_on_snapshot_audio", out Variant raw) || raw.VariantType != Variant.Type.Array)
                return result;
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

        public bool HasMessage =>
            TryCallHost("_on_has_message", out Variant raw) && raw.VariantType == Variant.Type.Bool && raw.AsBool();

        public string MessageText =>
            TryCallHost("_on_message_text", out Variant raw)
            && (raw.VariantType == Variant.Type.String || raw.VariantType == Variant.Type.StringName)
                ? raw.AsString()
                : "";
    }
}
