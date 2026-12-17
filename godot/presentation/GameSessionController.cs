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
    private string _activeSaveProfile = "default";
    private bool _faultReported;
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
    public string GetForegroundStackSignature() => _session?.GetForegroundStackSignature() ?? "";
    /// <summary>Read-only one-line audit summary for the latest save load or retail import, or "none".</summary>
    public string GetLastSaveAuditSummary() => _session?.LastSaveAudit?.FormatSummary() ?? "none";
    public string LastImportNotice => PathRedactor.Redact(_session?.LastImportNotice ?? "");
    public uint MovementDeny => _session?.MovementDeny ?? 0;
    public uint BasicAllDeny => _session?.BasicAllDeny ?? 0;

    private readonly int[] _endFrameSessionPacked = new int[4];

    /// <summary>
    /// Packed end-of-frame session query:
    /// [0]=Frames, [1]=PhaseCode (0=boot, 1=title, 2=newgame, 3=bedroom, 4=failed),
    /// [2]=HasCommonEvent(131), [3]=BasicAllDeny.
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
        _endFrameSessionPacked[2] = (_session != null && _session.HasCommonEvent(131)) ? 1 : 0;
        _endFrameSessionPacked[3] = unchecked((int)(_session?.BasicAllDeny ?? 0u));
        return _endFrameSessionPacked;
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
                effectiveSavePath = DefaultSavePath(profileHash);
                _activeSaveProfile = string.IsNullOrWhiteSpace(profileHash) ? "default" : profileHash;
            }
            _session = new GameSession(vm, new CallableView(ui), DefaultDataPath(), effectiveSavePath);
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

    /// <summary>
    /// Session recovery: replace the core session instead of reusing it. AutoEvents is session-scoped,
    /// so a new session is the only way to re-arm a one-shot condition after a fault return.
    /// </summary>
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

    /// <summary>Scripted input without the historical Rust Oracle semantics bypass.</summary>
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

    /// <summary>CE43 draws the title rows; the view drives it through this pair.</summary>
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
    public bool SaveGameToSlot(int slot, bool refreshUi = true) => TrySessionBool(s => s.SaveGameToSlot(slot, refreshUi));
    public void RefreshSaveUiForSlot(int slot) => TrySessionAction(s => s.RefreshSaveUiForSlot(slot));
    public void InvalidateSaveCache() => TrySessionAction(s => s.InvalidateSaveCache());
    public bool LoadGame() => TrySessionBool(s => s.LoadGame());
    public bool LoadGameFrom(string path) => TrySessionBool(s => s.LoadGameFrom(path));
    public bool LoadGameFromSlot(int slot) => TrySessionBool(s => s.LoadGameFromSlot(slot));
    public bool SaveQuick() => TrySessionBool(s => s.SaveGameTo(QuickSavePath()));
    public bool LoadQuick() => TrySessionBool(s => s.LoadGameFrom(QuickSavePath()));
    public bool HasBgResume() => _session?.HasBgResume() ?? (SaveCodec.Read(BgResumePath()) != null);
    public bool HasNewerBgResume() => _session?.HasNewerBgResume() ?? false;
    public bool HasAnyRecoverySave() => _session?.HasAnyRecoverySave() ?? HasSave;
    public bool LoadLatestRecoverySave() => TrySessionBool(s => s.LoadLatestRecoverySave());
    public string LastLoadWarning => PathRedactor.Redact(_session?.LastLoadWarning ?? "");
    public bool SaveBgResume() => TrySessionBool(s => s.SaveBgResume());
    public bool LoadBgResume() => TrySessionBool(s => s.LoadBgResume());
    public void ClearBgResume() => TrySessionAction(s => s.ClearBgResume());
    /// <summary>Same load entry point, kept distinct for callers that want the status line.</summary>
    public bool LoadGameWithStatus() => TrySessionBool(s => s.LoadGame());
    /// <summary>True when the last successful load came from the .bak rotation.</summary>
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

    /// <summary>Import a retail System.sav file into System.json without altering the live session.</summary>
    public bool ImportRetailSystemSave(string savPath) => ImportRetailSystemSaveTo(savPath, "System.sav");

    /// <summary>Import a retail System.sav or system2.sav file into its matching JSON file without altering the live session.</summary>
    public bool ImportRetailSystemSaveTo(string savPath, string targetFileName) =>
        TrySessionTransfer((GameSession s, out string error) => s.ImportRetailSystemSaveTo(savPath, targetFileName, out error));

    /// <summary>Validate a retail .sav file and return an empty string on success or an error message.</summary>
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

    /// <summary>Export one 1-based slot into a retail WOLF .sav file.</summary>
    public bool ExportSlotToRetailSav(int slot, string destPath) =>
        TrySessionTransfer((GameSession s, out string error) => s.ExportSlotToRetailSav(slot, destPath, out error));

    /// <summary>Export System.json into a retail WOLF System.sav file.</summary>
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

    /// <summary>Content-first auto-detect import into save_NN.json without altering the live session.</summary>
    public bool ImportSaveFileToSlot(string path, int slot) =>
        TrySessionTransfer((GameSession s, out string error) => s.ImportSaveFileToSlot(path, slot, out error));

    /// <summary>Content-first auto-detect system save import (Steam/DLsite WOLF, Native JSON, or HBOX RPG Common).</summary>
    public bool ImportSystemSaveFile(string path, string targetFileName = "System.json") =>
        TrySessionTransfer((GameSession s, out string error) => s.ImportSystemSaveFile(path, targetFileName, out error));

    /// <summary>Import a multi-slot HBOX localStorage JSON dump into the save directory; returns imported count or -1 on error.</summary>
    public int ImportHboxBundleToSaveDir(string path) =>
        TrySessionCountTransfer((GameSession s, out int count, out string error) =>
            s.ImportHboxBundleToSaveDir(path, out count, out error));

    /// <summary>Export one 1-based slot to a target format (steam.wolf, dlsite.wolf, hbox.rmmv, native.json).</summary>
    public bool ExportSlotToFormat(int slot, string formatId, string destPath) =>
        TrySessionTransfer((GameSession s, out string error) => s.ExportSlotToFormat(slot, formatId, destPath, out error));

    /// <summary>Export all existing slots into destDir in a target format; returns file count or -1 on error.</summary>
    public int ExportAllToFormatDir(string formatId, string destDir, bool includeThumbnails = true) =>
        TrySessionCountTransfer((GameSession s, out int count, out string error) =>
            s.ExportAllToFormatDir(formatId, destDir, includeThumbnails, out count, out error));

    /// <summary>Encode one 1-based JSON slot into a compact clipboard save code (<c>LWSMF1:...</c>).</summary>
    public Godot.Collections.Dictionary ExportSlotToSaveCode(int slot)
    {
        if (_session == null)
        {
            LastError = "会话尚未初始化。";
            return new Godot.Collections.Dictionary
            {
                ["ok"] = false,
                ["code"] = "",
                ["length"] = 0,
                ["summary"] = "",
                ["error"] = LastError,
            };
        }
        try
        {
            bool ok = _session.ExportSlotToSaveCode(slot, out string code, out string summary, out string error);
            string safeError = ok ? "" : PathRedactor.Redact(error);
            LastError = safeError;
            return new Godot.Collections.Dictionary
            {
                ["ok"] = ok,
                ["code"] = code,
                ["length"] = code.Length,
                ["summary"] = summary,
                ["error"] = safeError,
            };
        }
        catch (Exception ex)
        {
            string safeErr = PathRedactor.Redact(ex.Message);
            LastError = safeErr;
            WriteCrashLog(ex.ToString());
            return new Godot.Collections.Dictionary
            {
                ["ok"] = false,
                ["code"] = "",
                ["length"] = 0,
                ["summary"] = "",
                ["error"] = "生成存档码失败：" + safeErr,
            };
        }
    }

    /// <summary>Validate and inspect a clipboard save code without modifying any save files or live state.</summary>
    public Godot.Collections.Dictionary InspectSaveCode(string rawText)
    {
        try
        {
            if (!SaveCodeCodec.TryDecode(rawText, out SaveState? state, out string error) || state == null)
            {
                string safeError = PathRedactor.Redact(error);
                LastError = safeError;
                return new Godot.Collections.Dictionary
                {
                    ["ok"] = false,
                    ["error"] = safeError,
                };
            }
            if (state.MapId <= 0 && string.IsNullOrWhiteSpace(state.MapFile))
            {
                LastError = "该存档码不包含有效的单槽地图存档数据。";
                return new Godot.Collections.Dictionary
                {
                    ["ok"] = false,
                    ["error"] = LastError,
                };
            }
            LastError = "";
            int day = SaveSlotStore.GetVarOrDefault(state.Vars, WolfIds.VarDay);
            string summary = SaveCodeCodec.BuildSummary(state);
            return new Godot.Collections.Dictionary
            {
                ["ok"] = true,
                ["mode"] = "single",
                ["source_kind"] = "save_code",
                ["format_id"] = "save_code",
                ["format_label"] = "剪贴板存档码（LWSMF1）",
                ["source_version"] = state.SourceVersion ?? 0,
                ["summary"] = summary,
                ["day"] = day,
                ["map_id"] = state.MapId,
                ["play_frames"] = state.PlayFrames,
                ["suggested_slot"] = -1,
                ["thumbnail_count"] = 0,
                ["losses"] = new Godot.Collections.Array(),
                ["issues"] = new Godot.Collections.Array(),
                ["error"] = "",
            };
        }
        catch (Exception ex)
        {
            string safeErr = PathRedactor.Redact(ex.Message);
            LastError = safeErr;
            WriteCrashLog(ex.ToString());
            return new Godot.Collections.Dictionary
            {
                ["ok"] = false,
                ["error"] = "解析存档码失败：" + safeErr,
            };
        }
    }

    /// <summary>Atomically import a validated clipboard save code into a 1-based slot (with .bak rotation).</summary>
    public Godot.Collections.Dictionary ImportSaveCodeToSlot(string rawText, int targetSlot)
    {
        if (_session == null)
        {
            LastError = "会话尚未初始化。";
            return new Godot.Collections.Dictionary
            {
                ["ok"] = false,
                ["slot"] = targetSlot,
                ["summary"] = "",
                ["error"] = LastError,
            };
        }
        try
        {
            bool ok = _session.ImportSaveCodeToSlot(rawText, targetSlot, out string summary, out string error);
            string safeError = ok ? "" : PathRedactor.Redact(error);
            LastError = safeError;
            return new Godot.Collections.Dictionary
            {
                ["ok"] = ok,
                ["slot"] = targetSlot,
                ["summary"] = summary,
                ["error"] = safeError,
            };
        }
        catch (Exception ex)
        {
            string safeErr = PathRedactor.Redact(ex.Message);
            LastError = safeErr;
            WriteCrashLog(ex.ToString());
            return new Godot.Collections.Dictionary
            {
                ["ok"] = false,
                ["slot"] = targetSlot,
                ["summary"] = "",
                ["error"] = "导入存档码失败：" + safeErr,
            };
        }
    }

    /// <summary>Return a JSON array summarizing all existing save_01..99.json slots.</summary>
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

    // ProjectSettings owns the user:// mapping; the core session layer writes plain OS paths.
    // Tests point LWsmf_SAVE_DIR at a scratch dir: opcodes 220/221/222 persist system data,
    // and a previous run's file would otherwise flip the first-run route branches.
    private static string DefaultSavePath(string? scriptProfileHash = null)
    {
        string? scratch = System.Environment.GetEnvironmentVariable("LWsmf_SAVE_DIR");
        string baseSavePath;
        if (!string.IsNullOrWhiteSpace(scratch))
        {
            // One directory per test process: a shared scratch would carry system data from
            // the previous gate step into the next, the same leak this isolates against.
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

    /// <summary>View bridge: every core callback becomes one named call on the GDScript root.</summary>
    private sealed class CallableView : IGameSessionView
    {
        private static readonly string[] SnapshotFlagKeys = { "blend", "scale_mode" };
        private readonly Godot.Control _host;

        public CallableView(Godot.Control host) => _host = host;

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

        public void ClearPictures() => CallHost("_on_clear_pictures");

        public void RestorePictures(IReadOnlyList<SavedPicture> pictures) =>
            CallHost("_on_restore_pictures", JsonSerializer.Serialize(pictures, LwsmfJsonContext.Default.IReadOnlyListSavedPicture));

        public IReadOnlyList<SavedPicture> SnapshotPictures()
        {
            var result = new List<SavedPicture>();
            if (!TryCallHost("_on_snapshot_pictures", out Variant raw) || raw.VariantType != Variant.Type.Array)
                return result;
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
                        saved.Args.Add(arg.VariantType == Variant.Type.Int ? arg.AsInt32() : 0);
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
                    }
                    if (animateList.Count > 0) saved.Animate = animateList;
                }
                if (entry.TryGetValue("effects_290", out Variant fxVar) && fxVar.VariantType == Variant.Type.Dictionary)
                {
                    string fxJson = Godot.Json.Stringify(fxVar);
                    using var fxDoc = JsonDocument.Parse(fxJson);
                    saved.Effects290 = fxDoc.RootElement.Clone();
                }
                result.Add(saved);
            }
            return result;
        }

        public void RestoreAudio(IReadOnlyList<SavedAudio> audio) =>
            CallHost("_on_restore_audio", JsonSerializer.Serialize(audio, LwsmfJsonContext.Default.IReadOnlyListSavedAudio));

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
