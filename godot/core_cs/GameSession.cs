using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;

namespace Lwsmf.Core;

/// <summary>VM operations needed by the core session; VmController implements them without
/// exposing Godot signals to the core.</summary>
public interface IVmSession
{
    EventVm Vm { get; }
    MapRuntime? Map { get; set; }
    int LeaderX { get; set; }
    int LeaderY { get; set; }
    int LeaderFacing { get; set; }
    uint MovementDeny { get; }
    uint BasicAllDeny { get; }
    bool ChoiceAllowsCancel => true;
    /// <summary>Map file registered for a map id (SysDatabase type 0, column 0).</summary>
    string MapPath(int mapId);
    bool ActionKeyRequested { get; set; }
    bool Faulted { get; }
    string FaultReason { get; }
    void StepFrame();
    /// <summary>Fire one queued opcode 211 reservation when the foreground is idle.</summary>
    void StartReservedEvent();
    void StopAll();
    void ResetDiagnostics();
    /// <summary>Clear session-scoped database overlays, vars and input policy.</summary>
    void ResetSessionState();
    void ReturnToTitle();
    bool IsWaitingForChoice();
    bool IsWaitingForMessage();
    string[] GetCurrentChoices();
    void SelectChoice(int index);
    void CancelChoice();
    void DismissMessage();
    /// <summary>True when the current 101 prompt is held for the following 102 choice.</summary>
    bool MessageKeptForChoice => false;
    void ResetDialogueState() { }
    void RestoreDialogue(string? message, string[] choices, bool allowCancel = true);
    DbValue? Database(DbOp op);
    GameDatabase? DatabaseStore => null;
    SavedDbOverlays? SnapshotDbOverlays() => null;
    void RestoreDbOverlays(SavedDbOverlays? overlays) { }
    DbValue? ReadDatabaseWithOverlay(DbOp op, SavedDbOverlays? overlays) => Database(op);
    DbValue? ReadDatabaseWithOverlayIndex(DbOp op, GameDatabase.OverlayIndex? index) => Database(op);
    void ApplySavedCells(IReadOnlyList<LegacySaveImporter.DatabaseCell> cells);
    void ApplySavedTextCells(IReadOnlyList<LegacySaveImporter.DatabaseTextCell> cells);
    void ApplySavedRowCounts(IReadOnlyDictionary<int, int> rowCounts) { }
    /// <summary>220/221/222 hook: the session owns the slot files, the VM only asks.</summary>
    Func<SaveOp, int?>? SaveLoadHandler { get; set; }
}

/// <summary>Presentation surface driven by the session; Godot, tests, and GameRoot.gd
/// relay through the same core logic.</summary>
public interface IGameSessionView
{
    void SetStatus(string text);
    void SetMapHud(int leaderX, int leaderY, string text);
    void ShowMap(MapDefinition map, MapRuntime runtime, int leaderX, int leaderY);
    void ShowMessage(string text, int face);
    void HideMessage();
    void ShowChoices(string[] options, int selected);
    void HideChoices();
    void ClearPictures();
    void RestorePictures(IReadOnlyList<SavedPicture> pictures);
    IReadOnlyList<SavedPicture> SnapshotPictures();
    /// <summary>Lightweight rollback picture capture that may bypass JSON encoding for in-memory rollback.</summary>
    IReadOnlyList<SavedPicture> SnapshotPicturesForRollback() => SnapshotPictures();
    void RestoreAudio(IReadOnlyList<SavedAudio> audio);
    IReadOnlyList<SavedAudio> SnapshotAudio();
    bool HasMessage { get; }
    string MessageText { get; }
    /// <summary>Close transient front-end overlays after a successful load/rollback.</summary>
    void OnLoadCompleted() { HideMessage(); HideChoices(); }
}

/// <summary>Owns map state, the frame clock, and teleport queue while orchestrating title,
/// new game, and save/load; storage/conversion delegate to SaveSlotStore/RetailSaveTransfer.</summary>
public sealed class GameSession
{
    private readonly IVmSession _vm;
    private readonly IGameSessionView _view;
    private readonly string _dataPath;
    private readonly string _savePath;
    private readonly SaveSlotStore _saveStore;
    private readonly RetailSaveTransfer _retailTransfer;
    private readonly Queue<PendingTeleport> _teleports = new();
    private AutoEvents? _autoEvents;
    private readonly BattleWiring _battleWiring = new();

    private readonly Func<Instance, bool> _canStepParallelCallback;
    private readonly Func<DbOp, DbValue?> _databaseCallback;
    private readonly Action<string> _queueGameLoadCallback;
    private readonly Action<string> _queueSystemLoadCallback;
    private readonly Func<string, int, bool> _saveGameToCallback;

    private MapDefinition? _map;
    private MapRuntime? _mapRuntime;
    private Program? _titleProgram;
    private int _leaderX;
    private int _leaderY;
    private int _facing = 2;
    private bool _actionPressed;
    private bool _messageOpen;
    private bool _hasChoices;
    private bool _pendingLoad;
    private bool _started;
    // 220 full loads queue for the frame boundary like teleports (game.rs save_requests).
    private string? _pendingGameLoad;
    private readonly Queue<string> _pendingSystemLoads = new();
    private bool _ev4HasBedroomRefresh;
    private GameSpecificPatches.BedroomRefreshAnchors? _bedroomRefreshAnchors;

    private bool _hudInitialized;
    private int _lastHudMapId;
    private int _lastHudX;
    private int _lastHudY;
    private bool _lastHudBlocked;
    private bool _lastHudHasSave;
    private int _lastHudEvents;
    private int _lastHudAutorun;
    private int _lastHudParallel;
    private int _lastHudInstances;

    /// <summary>Structured warning emitted when a loaded save had unrecoverable coroutines dropped.</summary>
    public string LastLoadWarning { get; private set; } = "";
    /// <summary>Decode status of the most recent <see cref="LoadGameFrom"/> attempt.</summary>
    public SaveReadStatus LastLoadStatus { get; private set; } = SaveReadStatus.Ok;
    /// <summary>Failure detail from the most recent failed <see cref="LoadGameFrom"/> attempt.</summary>
    public string LastLoadError { get; private set; } = "";

    public GameSession(IVmSession vm, IGameSessionView view, string dataPath, string savePath)
    {
        _vm = vm;
        _view = view;
        _dataPath = dataPath;
        _savePath = savePath;
        _saveStore = new SaveSlotStore(vm, view, savePath);
        SaveBatchTransaction.CleanupStaleArtifacts(savePath);
        _retailTransfer = new RetailSaveTransfer(vm, dataPath, _saveStore);
        _canStepParallelCallback = CanStepParallelInstanceImpl;
        _databaseCallback = _vm.Database;
        _queueGameLoadCallback = path => _pendingGameLoad = path;
        _queueSystemLoadCallback = path => { if (_pendingSystemLoads.Count < 64) _pendingSystemLoads.Enqueue(path); };
        _saveGameToCallback = SaveGameTo;

        _actionPressed = false;
        // 220/221/222 must reach the session that owns the slot files.
        _vm.SaveLoadHandler = HandleSaveLoad;
        _vm.Vm.BlockOnKeyWait = true;
        _vm.Vm.RelativeCommonCalls = true;
        _vm.Vm.ResumeOnChildReturn = true;
        _vm.Vm.ShouldSkipCall = ShouldSkipRedundantBedroomRefresh; _vm.Vm.OnInstanceFinished = OnVmInstanceFinished;
    }

    private bool CanStepParallelInstanceImpl(Instance inst) =>
        _vm.Map is { } map && map.IsParallelInstanceValid(inst, _vm.Vm);

    public void InvalidateSaveCache(string? path = null) => _saveStore.InvalidateSaveCache(path);

    private void ErasePictureSpan(int first, int last)
    {
        _vm.Vm.Host.Picture(new PictureCmd
        {
            Number = first,
            Action = PictureAction.Erase,
            HasSpan = true,
            Args = new[] { 0, 0, 0, last }
        });
    }

    public string DataPath => _dataPath;
    public string SavePath => _savePath;
    public string Phase { get; private set; } = "boot";
    public MapDefinition? MapData => _map;
    public MapRuntime? MapRuntime => _mapRuntime;
    public int LeaderX => _leaderX;
    public int LeaderY => _leaderY;
    public int Facing => _facing;
    public int Frames { get; private set; }

    /// <summary>Non-fatal data loss reported by the last successful slot import; empty when nothing was dropped.</summary>
    public string LastImportNotice => _retailTransfer.LastImportNotice;
    public bool HasChoices => _hasChoices;
    public bool ChoiceAllowsCancel { get; private set; } = true;
    public bool MessageOpen => _messageOpen;
    public int AutoEventCount => EnsureAutoEvents().EventCount;
    public int AutoEventStarts(int eventId) => EnsureAutoEvents().StartsFor(eventId);

    public bool HasEvent(int eventId) => _vm.Vm.HasEvent(eventId);

    public bool HasCommonEvent(int eventId) => _vm.Vm.HasCommonEvent(eventId);

    public string DescribeEvent(int eventId)
    {
        MapEventState? state = _mapRuntime?.Find(eventId);
        if (state == null) return "missing";
        var inst = state.InstanceId is int id ? _vm.Vm.FindInstance(id) : null;
        return $"active={state.Active} starts={state.Starts} on={state.StartsOnPage} inst={state.InstanceId} pc={inst?.Pc} wait={inst?.Wait.Kind}";
    }

    public string DescribeInstances()
    {
        var parts = new List<string>();
        foreach (var inst in _vm.Vm.Instances)
        {
            parts.Add($"{inst.EventId}:{inst.Id}@{inst.Pc} p={inst.ParentId?.ToString() ?? "-"} w={inst.Wait.Kind}");
        }
        return string.Join(" | ", parts);
    }

    public bool HasForegroundInstance() => _vm.Vm.Instances.Exists(static inst => !inst.IsParallel);

    /// <summary>Stable foreground non-parallel event ID chain (excludes pc/wait ticks and parallel loops).</summary>
    public string GetForegroundStackSignature()
    {
        var ids = new List<string>();
        foreach (var inst in _vm.Vm.Instances)
        {
            if (!inst.IsParallel) ids.Add(inst.EventId.ToString());
        }
        return string.Join(",", ids);
    }

    /// <summary>Rebuilt CE242 drive (crates/wolf-game/src/battle_wiring.rs).</summary>
    public BattleWiring BattleWiring => _battleWiring;
    public uint MovementDeny => _vm.MovementDeny;
    public uint BasicAllDeny => _vm.BasicAllDeny;
    private bool _scriptedInput;
    /// <summary>Input-driver flag: auto-dismiss messages and auto-pick choices. It never changes VM semantics.</summary>
    public bool ScriptedInput
    {
        get => _scriptedInput;
        set => _scriptedInput = value;
    }

    public void SetLiveInputMode(bool scripted)
    {
        ScriptedInput = scripted;
        LegacyOracleCompatMode = false;
        DeterministicRng = false;
        AutoBattleCommands = false;
    }
    /// <summary>When true, a loaded save keeps its stored RNG state instead of reseeding from the clock.</summary>
    public bool DeterministicRng { get; set; }
    /// <summary>When true, BattleWiring may synthesize battle commands for scripted runs.</summary>
    public bool AutoBattleCommands { get; set; }
    /// <summary>Compatibility mode for Rust Oracle traces; disables live WOLF VM semantics.</summary>
    public bool LegacyOracleCompatMode { get; set; }
    /// <summary>When true in live windowed play, loading a save reseeds event RNG from the clock.</summary>
    public bool ReseedRngOnLoad { get; set; }
    public bool AutoPickChoice { get; set; } = true;
    public bool HasSave => _saveStore.HasSave;
    public SaveSlotSource LoadedFrom { get; private set; } = SaveSlotSource.None;
    public bool LoadedFromBackup => LoadedFrom == SaveSlotSource.Backup;
    public string LoadedFromName => SaveCodec.SourceName(LoadedFrom);
    public SaveAuditReport? LastSaveAudit { get; private set; }

    /// <summary>Record a fatal data error without starting the VM.</summary>
    public void Fail(string reason)
    {
        Phase = "failed";
        _view.SetStatus(reason);
    }

    public void CancelChoice()
    {
        _hasChoices = false;
        ChoiceAllowsCancel = true;
        _view.HideChoices();
        ClosePairedMessage();
        _vm.CancelChoice();
    }

    /// <summary>Start the real title event (TitleMap event 2). False means the data is missing.</summary>
    public bool StartTitle()
    {
        Program? title = ProgramLoader.LoadMapEvent(_dataPath, "TitleMap.mps", 2);
        if (title == null)
        {
            _view.SetStatus("TitleMap.mps event 2 missing");
            Phase = "failed";
            return false;
        }

        _titleProgram = title;
        _vm.StopAll();
        _vm.ResetSessionState();
        _vm.ResetDiagnostics();
        _vm.Vm.CommonSelf.Clear();
        ResetTransientSessionState();
        _autoEvents = null;
        _map = null;
        _mapRuntime = null;
        _vm.Map = null;
        Frames = 0;
        _leaderX = 0;
        _leaderY = 0;
        _facing = 2;
        _view.ClearPictures();
        _vm.Vm.CreateInstance(title);
        _started = true;
        Phase = "title";
        _view.SetStatus("title: " + title.Title + $" ({title.Len} slots)");
        return true;
    }

    /// <summary>CE43 paints title rows 3/4/5, highlights Sys20, and runs in parallel while
    /// the title choice is open.</summary>
    public bool SetTitleMenuVisible(bool visible)
    {
        // Drop every live CE43 before restarting so no painter survives the title hand-off.
        StopTitleMenuInstances();
        if (!visible) return true;
        var inst = _vm.Vm.CreateInstance(WolfIds.TitleMenu);
        if (inst == null) return false;
        inst.IsParallel = true;
        return true;
    }

    private void StopTitleMenuInstances() => _vm.Vm.StopCommonEvents(WolfIds.TitleMenu);

    public void RestartTitleMenu()
    {
        SetTitleMenuVisible(false);
        SetTitleMenuVisible(true);
    }

    public void AdvanceFrame()
    {
        if (!_started || Phase == "failed") return;
        _saveStore.BeginFrameStatCache();
        try
        {
            AdvanceFrameCore();
        }
        finally
        {
            _saveStore.EndFrameStatCache();
        }
    }

    private void AdvanceFrameCore()
    {
        if (ScriptedInput)
        {
            if (_messageOpen) DismissMessage();
            if (_hasChoices && AutoPickChoice) PickChoice(0);
        }

        Frames++;
        _vm.LeaderX = _leaderX;
        _vm.LeaderY = _leaderY;
        _vm.LeaderFacing = _facing;
        _vm.ActionKeyRequested = _actionPressed && !_messageOpen && !_hasChoices
            && (BasicAllDeny & KeyCodes.Ok) == 0;
        _actionPressed = false;
        _vm.Vm.BlockOnKeyWait = !LegacyOracleCompatMode;
        _vm.Vm.RelativeCommonCalls = !LegacyOracleCompatMode;
        _vm.Vm.ResumeOnChildReturn = !LegacyOracleCompatMode;
        _vm.Vm.CanStepParallelInstance = (!LegacyOracleCompatMode && _vm.Map != null)
            ? _canStepParallelCallback
            : null;
        // Rust Game::frame syncs conditional events before the VM step so new events run now.
        var autoEvents = EnsureAutoEvents();
        autoEvents.LoopVisualPainters = !LegacyOracleCompatMode;
        autoEvents.Sync(_vm.Vm);
        _battleWiring.Tick(_vm.Vm, _databaseCallback, allowAutoCommands: AutoBattleCommands);
        bool battleBeforeStep = _vm.Vm.Vars.Get(WolfIds.VarBattleActive) != 0;
        _vm.StepFrame();
        if (!LegacyOracleCompatMode && battleBeforeStep && _vm.Vm.Vars.Get(WolfIds.VarBattleActive) == 0)
        {
            BattleWiring.StopBattleInstances(_vm.Vm);
            foreach ((int first, int last) in GameSpecificPatches.BattleExitPictureSpans)
            {
                ErasePictureSpan(first, last);
            }
        }
        if (!_vm.Vm.ReturnToTitleRequested && !_vm.Vm.EndGameRequested)
        {
            ApplyPending();
            _vm.StartReservedEvent();
            // TitleMap event 2 restarts from pc 0 after CE42 returns (e.g. canceling Save/Load UI)
            // so the retail title menu remains operable instead of deadlocking.
            if (Phase == "title" && _titleProgram != null
                && !_messageOpen && !_hasChoices && !_pendingLoad
                && _teleports.Count == 0 && _pendingGameLoad == null
                && !_vm.Vm.ForegroundBusy())
            {
                // Allow CE42 to re-evaluate post-clear Title CG/BGM when returning from Continue UI.
                _vm.Vm.Vars.Set(499, 0);
                _vm.Vm.CreateInstance(_titleProgram);
            }
        }
        if (_hasChoices && !_vm.IsWaitingForChoice())
        {
            _hasChoices = false;
            ChoiceAllowsCancel = true;
            _view.HideChoices();
        }
        if (_messageOpen && !_vm.IsWaitingForMessage() && !_hasChoices)
        {
            NotifyMessageClosed();
        }
        if (_ev4HasBedroomRefresh && !HasActiveMapEvent(4))
        {
            _ev4HasBedroomRefresh = false;
        }
        UpdateMapHud(false);
        if (_vm.Vm.ReturnToTitleRequested)
        {
            _vm.Vm.ReturnToTitleRequested = false;
            _vm.ReturnToTitle();
        }
    }

    private AutoEvents EnsureAutoEvents()
    {
        _autoEvents ??= AutoEvents.FromPrograms(_vm.Vm.Programs.Values);
        return _autoEvents;
    }

    /// <summary>Map changes and loads are applied between frames, never inside a running coroutine.</summary>
    private void ApplyPending()
    {
        if (_pendingGameLoad != null)
        {
            _teleports.Clear();
            _pendingSystemLoads.Clear();
            _pendingLoad = false;
            string path = _pendingGameLoad;
            _pendingGameLoad = null;
            LoadGameFrom(path);
            return;
        }
        if (_pendingLoad)
        {
            _teleports.Clear();
            _pendingSystemLoads.Clear();
            _pendingLoad = false;
            LoadGame();
            return;
        }
        if (_teleports.Count > 0)
        { PendingTeleport latest = _teleports.Dequeue(); while (_teleports.Count > 0) latest = _teleports.Dequeue(); ApplyTeleport(latest); }
        while (_pendingSystemLoads.Count > 0) _saveStore.LoadSystemData(_pendingSystemLoads.Dequeue());
    }

    private void UpdateMapHud(bool blocked)
    {
        if (_mapRuntime == null || _map == null) return;
        bool hasSave = HasSave;
        int mapId = _map.Id;
        int eventCount = _mapRuntime.Events.Count;
        int autorunCount = _mapRuntime.AutorunCount;
        int parallelCount = _mapRuntime.ParallelCount;
        int instCount = _vm.Vm.Instances.Count;

        if (_hudInitialized && _lastHudMapId == mapId && _lastHudX == _leaderX && _lastHudY == _leaderY
            && _lastHudBlocked == blocked && _lastHudHasSave == hasSave && _lastHudEvents == eventCount
            && _lastHudAutorun == autorunCount && _lastHudParallel == parallelCount && _lastHudInstances == instCount)
            return;

        _hudInitialized = true;
        _lastHudMapId = mapId;
        _lastHudX = _leaderX;
        _lastHudY = _leaderY;
        _lastHudBlocked = blocked;
        _lastHudHasSave = hasSave;
        _lastHudEvents = eventCount;
        _lastHudAutorun = autorunCount;
        _lastHudParallel = parallelCount;
        _lastHudInstances = instCount;

        string hud = blocked
            ? $"MAP {mapId} {_map.File}  {_map.Width}x{_map.Height}    BLOCKED    " +
              $"LEADER {_leaderX},{_leaderY}    INST {instCount}    SAVE {(hasSave ? "01" : "-")}    F {Frames}"
            : $"MAP {mapId} {_map.File}  {_map.Width}x{_map.Height}    " +
              $"EVENTS {eventCount}  AUTO {autorunCount}  PAR {parallelCount}    " +
              $"LEADER {_leaderX},{_leaderY}    INST {instCount}    SAVE {(hasSave ? "01" : "-")}    F {Frames}";
        _view.SetMapHud(_leaderX, _leaderY, hud);
    }


    public void ShowMessage(string text, int face)
    {
        _ev4HasBedroomRefresh = false;
        _messageOpen = true;
        _view.ShowMessage(text, face);
    }

    public void NotifyMessageClosed()
    {
        _messageOpen = false;
        _view.HideMessage();
    }

    public void DismissMessage()
    {
        _messageOpen = false;
        _view.HideMessage();
        _vm.DismissMessage();
    }

    public void ShowChoices(string[] options)
    {
        _ev4HasBedroomRefresh = false;
        _hasChoices = true;
        ChoiceAllowsCancel = _vm.ChoiceAllowsCancel;
        _view.ShowChoices(options, 0);
    }

    public void PickChoice(int index)
    {
        _hasChoices = false;
        ChoiceAllowsCancel = true;
        _view.HideChoices();
        ClosePairedMessage();
        // Title menu: row 0 new game (the event teleports to map 3), row 1 load, row 2 quit.
        if (Phase == "title" && index == 1 && HasSave)
        {
            _pendingLoad = true;
            return;
        }
        _vm.SelectChoice(index);
    }

    /// <summary>Forward every title option directly to the VM so Continue opens the 4-slot
    /// Save/Load UI through CE42 -> CE14.</summary>
    public void SelectTitleChoice(int index)
    {
        _hasChoices = false;
        ChoiceAllowsCancel = true;
        _view.HideChoices();
        ClosePairedMessage();
        _vm.SelectChoice(index);
    }

    private void ClosePairedMessage()
    {
        if (!_messageOpen) return;
        _messageOpen = false;
        _view.HideMessage();
    }


    public const int MaxTeleportsPerFrame = 64;

    public void QueueTeleport(int target, int map, int x, int y, int options)
    {
        if (_teleports.Count >= MaxTeleportsPerFrame)
        {
            _view.SetStatus($"teleport queue full ({MaxTeleportsPerFrame}); dropping map={map}");
            return;
        }
        _teleports.Enqueue(new PendingTeleport(target, map, x, y, options));
    }

    /// <summary>Opcode 130 applied at the frame boundary (target -1 or 0 = leader).</summary>
    private void ApplyTeleport(PendingTeleport request)
    {
        _view.SetStatus($"teleport map={request.Map} x={request.X} y={request.Y} options={request.Options}");
        // 130 target -1 (and legacy 0) is the leader; any other id names a different
        // event, which the leader-mode session cannot move.
        if (request.Target != -1 && request.Target != 0)
        {
            _view.SetStatus($"teleport target {request.Target} is not the leader; ignored");
            return;
        }
        if (request.Map == 3)
        {
            if (Phase == "title")
            {
                StartNewGameNow();
                return;
            }
            _view.SetStatus("teleport map=3 ignored outside title phase");
            return;
        }
        MapDefinition? resolvedTarget = ResolveMapDefinition(request.Map);
        if (resolvedTarget == null)
        {
            _view.SetStatus($"map {request.Map} missing from programs.json");
            return;
        }
        if (_map != null && _map.Id == resolvedTarget.Id && _leaderX == request.X && _leaderY == request.Y) return;

        _leaderX = request.X;
        _leaderY = request.Y;
        EnterMap(request.Map, preResolvedMap: resolvedTarget);
    }

    public void MoveLeader(int dx, int dy, int facing)
    {
        if (_map == null) return;
        // A 126 state 1/2 ban on this direction still faces nothing and does not move
        // (crates/wolf-game/src/game.rs advance_player_input filters held directions).
        uint direction = dy < 0 ? KeyCodes.Up
            : dy > 0 ? KeyCodes.Down
            : dx < 0 ? KeyCodes.Left
            : dx > 0 ? KeyCodes.Right
            : 0;
        if ((MovementDeny & direction) != 0) return;
        _facing = facing;
        _vm.LeaderFacing = facing;
        int fromX = _leaderX;
        int fromY = _leaderY;
        int toX = _leaderX + dx;
        int toY = _leaderY + dy;
        int step = dy < 0 ? 0 : dx > 0 ? 1 : dx < 0 ? 2 : 3;
        bool blocked = _mapRuntime != null && !_mapRuntime.CanEnter(toX, toY, step);
        if (blocked)
        {
            // The attempted step still touches player-touch pages (map_runtime.rs:1031).
            FireContactTriggers(fromX, fromY, toX, toY);
            UpdateMapHud(true);
            return;
        }
        _leaderX = toX;
        _leaderY = toY;
        FireContactTriggers(fromX, fromY, toX, toY);
        UpdateMapHud(false);
    }

    private void FireContactTriggers(int fromX, int fromY, int toX, int toY)
    {
        if (_mapRuntime == null) return;
        foreach (var contact in _mapRuntime.ContactTriggers(fromX, fromY, toX, toY))
        {
            _mapRuntime.StartTriggerPage(contact.State.Def.Id, contact.Page, _vm.Vm);
        }
    }

    public void PressActionKey() => _actionPressed = true;


    [MemberNotNullWhen(true, nameof(_map), nameof(_mapRuntime))]
    private bool CanSaveMapState() =>
        _map != null && _mapRuntime != null
        && Phase is not ("title" or "boot" or "failed" or "newgame");

    public SaveState? BuildSaveState() => BuildSaveState(forRollback: false);

    private SaveState? BuildSaveState(bool forRollback)
    {
        if (!CanSaveMapState()) return null;
        if (_vm.Faulted) return null;

        var state = new SaveState
        {
            SavedAt = forRollback ? "" : DateTime.UtcNow.ToString("o"),
            PlayFrames = Frames,
            MapId = _map.Id,
            MapFile = _map.File,
            PendingAutoEvents = EnsureAutoEvents().SnapshotPendingAutoEvents(_vm.Vm),
            LeaderX = _leaderX,
            LeaderY = _leaderY,
            Facing = _facing,
            Vars = _vm.Vm.Vars.SnapshotNums(),
            StrVars = _vm.Vm.Vars.SnapshotStrings(),
            SysVars = _vm.Vm.Vars.SnapshotSysNums(),
            SysStrVars = _vm.Vm.Vars.SnapshotSysStrings(),
            RngState = _vm.Vm.Rng.State,
            RngEventState = _vm.Vm.Rng.EventState,
            RngEventSeed = _vm.Vm.Rng.EventSeed,
            RngDraws = _vm.Vm.Rng.Draws
        };

        foreach (var snapshot in _mapRuntime.SnapshotSelfVars())
        {
            state.SelfVars.Add(SaveSlotStore.SavedSelf(snapshot.Key, snapshot.Value));
        }
        foreach (var bank in _vm.Vm.CommonSelf)
        {
            state.CommonSelf.Add(SaveSlotStore.SavedSelf(bank.Key, bank.Value));
        }

        state.MapEvents = _mapRuntime.SnapshotStates(_vm.Vm);
        var liveInstances = new Dictionary<int, Instance>(_vm.Vm.Instances.Count);
        foreach (Instance inst in _vm.Vm.Instances) liveInstances[inst.Id] = inst;

        var persistedInstances = new List<Instance>(_vm.Vm.Instances.Count);
        var persistedIds = new HashSet<int>(_vm.Vm.Instances.Count);
        foreach (Instance inst in _vm.Vm.Instances)
        {
            if (!HasSaveUiAncestor(inst, liveInstances))
            {
                persistedInstances.Add(inst);
                persistedIds.Add(inst.Id);
            }
        }
        // Keep referential integrity when a map event references an omitted coroutine.
        for (int i = 0; i < state.MapEvents.Count; i++)
        {
            if (state.MapEvents[i].InstanceId is int iid && !persistedIds.Contains(iid))
            {
                state.MapEvents[i].InstanceId = null;
            }
        }

        var mapInstOwners = new Dictionary<int, MapEventState>();
        foreach (var evState in _mapRuntime.Events)
        {
            if (evState.InstanceId is int instId) mapInstOwners[instId] = evState;
        }

        bool hasMessageWait = false;
        bool hasChoiceWait = false;
        foreach (Instance inst in persistedInstances)
        {
            mapInstOwners.TryGetValue(inst.Id, out MapEventState? owner);
            bool childDropped = inst.Wait.Kind == WaitStateKind.Child
                && (inst.Wait.ChildId <= 0 || inst.Wait.ChildId == inst.Id || !persistedIds.Contains(inst.Wait.ChildId));
            int? parentId = inst.ParentId is int pid && pid != inst.Id && persistedIds.Contains(pid)
                ? pid
                : null;
            if (!childDropped)
            {
                if (inst.Wait.Kind == WaitStateKind.Message) hasMessageWait = true;
                else if (inst.Wait.Kind == WaitStateKind.Choice) hasChoiceWait = true;
            }
            var saved = new SavedInstance
            {
                Id = inst.Id,
                ParentId = parentId,
                EventId = inst.EventId,
                Pc = inst.Pc,
                ReturnTo = inst.ReturnTo,
                Kind = owner != null ? "map" : "ce",
                Page = owner?.Active ?? -1,
                IsParallel = inst.IsParallel,
                WaitKind = childDropped ? (int)WaitStateKind.None : (int)inst.Wait.Kind,
                WaitFrames = childDropped ? 0 : inst.Wait.Frames,
                WaitBlock = childDropped ? 0 : inst.Wait.Block,
                WaitChild = childDropped ? 0 : inst.Wait.ChildId,
                WaitKeyTarget = childDropped || inst.Wait.Kind != WaitStateKind.KeyInput ? 0 : inst.Wait.KeyTarget,
                WaitKeyMask = childDropped || inst.Wait.Kind != WaitStateKind.KeyInput ? 0u : inst.Wait.KeyMask,
                Self = SaveSlotStore.SavedSelf(inst.EventId, inst.Self),
                SelfPolicy = inst.SelfPolicy == SelfBankPolicy.PersistentAll ? null : (int)inst.SelfPolicy
            };
            foreach (LoopCtx loop in inst.Loops)
            {
                saved.Loops.Add(new SavedLoop { Block = loop.Block, Remaining = loop.Remaining });
            }
            state.Instances.Add(saved);
        }

        if (_vm.Vm.BasicMoveDeny != 0 || _vm.Vm.BasicAllDeny != 0 || _vm.Vm.DeviceDeny
            || _vm.Vm.AutoKeys != 0 || _vm.Vm.AutoKeysTtl > 0)
        {
            state.InputState = new SavedInputState
            {
                BasicMoveDeny = _vm.Vm.BasicMoveDeny,
                BasicAllDeny = _vm.Vm.BasicAllDeny,
                DeviceDeny = _vm.Vm.DeviceDeny,
                AutoKeys = _vm.Vm.AutoKeys,
                AutoKeysTtl = _vm.Vm.AutoKeysTtl,
            };
        }

        AddFilteredScenePictures(
            state.Pictures,
            forRollback ? _view.SnapshotPicturesForRollback() : _view.SnapshotPictures());
        state.Audio.AddRange(_view.SnapshotAudio());
        state.DbOverlays = _vm.SnapshotDbOverlays();

        if (hasMessageWait && _view.HasMessage)
        {
            state.Dialogue = new SavedDialogue { Message = _view.MessageText };
        }
        else if (hasChoiceWait && _vm.IsWaitingForChoice())
        {
            state.Dialogue = new SavedDialogue
            {
                Message = _messageOpen && _view.HasMessage ? _view.MessageText : "",
                Choices = new List<string>(_vm.GetCurrentChoices()),
                AllowCancel = ChoiceAllowsCancel
            };
        }

        return state;
    }

    private static void AddFilteredScenePictures(List<SavedPicture> dst, IReadOnlyList<SavedPicture> src)
    {
        for (int i = 0; i < src.Count; i++)
        {
            var pic = src[i];
            if (!SaveMigrator.IsTransientUiPicture(pic.Number)) dst.Add(pic);
        }
    }

    private static List<SavedPicture> FilterScenePictures(IReadOnlyList<SavedPicture> src)
    {
        var dst = new List<SavedPicture>(src.Count);
        AddFilteredScenePictures(dst, src);
        return dst;
    }

    private static bool IsSaveUiEvent(int eventId) => GameSpecificPatches.IsSaveUiCommonEvent(eventId);

    private static bool IsSaveUiEvent(Instance inst) => inst.IsCommonEvent && IsSaveUiEvent(inst.EventId);

    private static bool IsSaveUiEvent(SavedInstance inst) => inst.Kind == "ce" && IsSaveUiEvent(inst.EventId);

    private static bool HasSaveUiAncestor(Instance inst, IReadOnlyDictionary<int, Instance> byId)
    {
        var seen = new HashSet<int>();
        Instance? current = inst;
        while (current != null && seen.Add(current.Id))
        {
            if (IsSaveUiEvent(current)) return true;
            current = current.ParentId is int parent && byId.TryGetValue(parent, out Instance? found)
                ? found
                : null;
        }
        return false;
    }

    private static bool HasSaveUiAncestor(SavedInstance inst, IReadOnlyDictionary<int, SavedInstance> byId)
    {
        var seen = new HashSet<int>();
        SavedInstance? current = inst;
        while (current != null && seen.Add(current.Id))
        {
            if (IsSaveUiEvent(current)) return true;
            current = current.ParentId is int parent && byId.TryGetValue(parent, out SavedInstance? found)
                ? found
                : null;
        }
        return false;
    }

    public bool SaveGame() => SaveGameTo(_savePath);

    public bool PersistRetailMasterVolume(int pct) => _saveStore.PersistRetailMasterVolume(pct, Frames);

    public string SlotSavePath(int slot) => _saveStore.SlotSavePath(slot);

    public bool SlotExists(int slot) => _saveStore.SlotExists(slot);

    /// <summary>
    /// Collect unique non-synthetic texture and audio paths from a cached save slot so
    /// the presentation layer can decode them asynchronously while the load confirmation
    /// dialog is open. Hidden pictures stay deferred until they become visible.
    /// </summary>
    public (int MapId, List<string> PictureFiles, List<string> AudioFiles) GetCachedSlotPrefetchAssets(int slot)
    {
        var pictures = new List<string>();
        var audio = new List<string>();
        if (slot <= 0) return (-1, pictures, audio);

        SaveSlotStore.CachedSaveEntry cached = _saveStore.ReadCachedSave(SlotSavePath(slot));
        SaveState? state = cached.State;
        if (state == null) return (-1, pictures, audio);

        var seenPic = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < state.Pictures.Count; i++)
        {
            SavedPicture? pic = state.Pictures[i];
            if (pic == null || SaveMigrator.IsTransientUiPicture(pic.Number)) continue;
            if (pic.Args.Count > 4 && pic.Args[4] == 0) continue;
            string file = pic.File?.Trim() ?? "";
            if (file.Length > 0 && file[0] != '<' && seenPic.Add(file))
                pictures.Add(file);
        }

        var seenAudio = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < state.Audio.Count; i++)
        {
            SavedAudio? aud = state.Audio[i];
            string file = aud?.File?.Trim() ?? "";
            if (file.Length > 0 && seenAudio.Add(file))
                audio.Add(file);
        }

        return (state.MapId, pictures, audio);
    }

    public bool LoadGameFromSlot(int slot) => LoadGameFrom(SlotSavePath(slot));

    public const string BgResumeFileName = "bg_resume.json";

    public string BgResumePath()
    {
        string dir = Path.GetDirectoryName(_savePath) ?? ".";
        return Path.Combine(dir, BgResumeFileName);
    }

    public bool HasBgResume() => _saveStore.ReadCachedSave(BgResumePath()).State != null;

    /// <summary>True when valid bg_resume.json is strictly newer than manual slots/quicksave,
    /// ignoring system files.</summary>
    public bool HasNewerBgResume()
    {
        string bgPath = BgResumePath();
        SaveSlotStore.CachedSaveEntry bgRead = _saveStore.ReadCachedSave(bgPath);
        if (bgRead.State == null) return false;

        string bgActualPath = bgRead.Source == SaveSlotSource.Backup ? bgPath + ".bak" : bgPath;
        (DateTime bgMtime, DateTime bgSavedAt) = ReadSaveTimestamp(bgActualPath, bgRead.State);
        string dir = Path.GetDirectoryName(_savePath) ?? ".";
        if (!Directory.Exists(dir)) return true;

        string quickPath = Path.Combine(dir, "quicksave.json");
        if (IsManualSlotAtLeastAsNew(quickPath, bgMtime, bgSavedAt))
            return false;

        for (int slot = 1; slot <= RetailSaveTransfer.MaxVisibleSaveSlots; slot++)
        {
            string slotPath = Path.Combine(dir, $"save_{slot:00}.json");
            if (IsManualSlotAtLeastAsNew(slotPath, bgMtime, bgSavedAt))
                return false;
        }
        return true;
    }

    private bool IsManualSlotAtLeastAsNew(string manualPath, DateTime bgMtime, DateTime bgSavedAt)
    {
        if (!TryGetSlotMaxMtimeUtc(manualPath, out DateTime maxMtime)) return false;
        if (maxMtime < bgMtime) return false;

        SaveSlotStore.CachedSaveEntry manualRead = _saveStore.ReadCachedSave(manualPath);
        if (manualRead.State == null) return false;
        string manualActualPath = manualRead.Source == SaveSlotSource.Backup ? manualPath + ".bak" : manualPath;
        (DateTime manualMtime, DateTime manualSavedAt) = ReadSaveTimestamp(manualActualPath, manualRead.State);
        if (bgMtime < manualMtime) return true;
        return bgMtime == manualMtime && bgSavedAt <= manualSavedAt;
    }

    /// <summary>Atomically persist an in-game background survival snapshot without touching quicksave.json.</summary>
    public bool SaveBgResume()
    {
        if (!CanSaveMapState() || _vm.Faulted) return false;
        SaveState? state = BuildSaveState();
        if (state == null) return false;
        string path = BgResumePath();
        if (!_saveStore.WriteSlot(path, 0, state)) return false;
        _view.SetStatus($"saved bg_resume (map {state.MapId} {state.LeaderX},{state.LeaderY})");
        return true;
    }

    public bool LoadBgResume() => LoadGameFrom(BgResumePath(), preserveBgResume: true);

    /// <summary>True when any valid recovery snapshot exists (bg_resume.json, quicksave.json, or save_01..32.json).</summary>
    public bool HasAnyRecoverySave()
    {
        foreach ((string candidatePath, _) in EnumerateRecoveryCandidatePaths())
        {
            if (!SaveCodec.Exists(candidatePath)) continue;
            if (_saveStore.ReadCachedSave(candidatePath).State != null) return true;
        }
        return false;
    }

    /// <summary>Compare bg_resume/quicksave/slots by timestamp and load the newest valid one.
    /// Clear bg_resume only after success; another slot leaves newer bg_resume untouched.</summary>
    public bool LoadLatestRecoverySave()
    {
        var queue = new PriorityQueue<(string Path, bool IsBgResume, bool Parsed), RecoveryQueueKey>();
        int seq = 0;
        foreach ((string candidatePath, bool isBg) in EnumerateRecoveryCandidatePaths())
        {
            if (!TryGetSlotMaxMtimeUtc(candidatePath, out DateTime maxMtime)) continue;
            queue.Enqueue((candidatePath, isBg, false), new RecoveryQueueKey(maxMtime, false, DateTime.MinValue, isBg, seq++));
        }

        if (queue.Count == 0)
        {
            _view.SetStatus("fault recovery: no valid save candidate");
            return false;
        }

        bool foundAnyValid = false;
        while (queue.TryDequeue(out var item, out RecoveryQueueKey key))
        {
            if (!item.Parsed)
            {
                SaveSlotStore.CachedSaveEntry read = _saveStore.ReadCachedSave(item.Path);
                if (read.State == null) continue;
                foundAnyValid = true;
                string actualPath = read.Source == SaveSlotSource.Backup ? item.Path + ".bak" : item.Path;
                (DateTime mtime, DateTime savedAt) = ReadSaveTimestamp(actualPath, read.State);
                queue.Enqueue(
                    (item.Path, item.IsBgResume, true),
                    new RecoveryQueueKey(mtime, true, savedAt, item.IsBgResume, key.Seq));
                continue;
            }

            if (LoadGameFrom(item.Path, preserveBgResume: true))
            {
                if (item.IsBgResume)
                {
                    ClearBgResume();
                }
                return true;
            }
        }

        if (!foundAnyValid)
        {
            _view.SetStatus("fault recovery: no valid save candidate");
        }
        return false;
    }

    private readonly record struct RecoveryQueueKey(
        DateTime MtimeUtc,
        bool Parsed,
        DateTime SavedAtUtc,
        bool IsBgResume,
        int Seq) : IComparable<RecoveryQueueKey>
    {
        public int CompareTo(RecoveryQueueKey other)
        {
            int cmpMtime = other.MtimeUtc.CompareTo(MtimeUtc);
            if (cmpMtime != 0) return cmpMtime;
            // At identical mtime, evaluate unparsed candidates before committing to a parsed one
            // so SavedAtUtc and IsBgResume tie-breakers stay identical to an eager full scan.
            if (Parsed != other.Parsed) return Parsed ? 1 : -1;
            int cmpSavedAt = other.SavedAtUtc.CompareTo(SavedAtUtc);
            if (cmpSavedAt != 0) return cmpSavedAt;
            int cmpBg = other.IsBgResume.CompareTo(IsBgResume);
            if (cmpBg != 0) return cmpBg;
            return Seq.CompareTo(other.Seq);
        }
    }

    private IEnumerable<(string Path, bool IsBgResume)> EnumerateRecoveryCandidatePaths()
    {
        var seen = new HashSet<string>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        bool TryTrack(string candidatePath)
        {
            if (string.IsNullOrWhiteSpace(candidatePath)) return false;
            string full;
            try { full = Path.GetFullPath(candidatePath); }
            catch { full = candidatePath; }
            return seen.Add(full);
        }

        string bgPath = BgResumePath();
        if (TryTrack(bgPath)) yield return (bgPath, true);
        string dir = Path.GetDirectoryName(_savePath) ?? ".";
        string quickPath = Path.Combine(dir, "quicksave.json");
        if (TryTrack(quickPath)) yield return (quickPath, false);
        if (TryTrack(_savePath)) yield return (_savePath, false);
        for (int slot = 1; slot <= RetailSaveTransfer.MaxVisibleSaveSlots; slot++)
        {
            string slotPath = SlotSavePath(slot);
            if (TryTrack(slotPath)) yield return (slotPath, false);
        }
    }

    private static bool TryGetSlotMaxMtimeUtc(string basePath, out DateTime maxMtime)
    {
        bool anyExists = false;
        maxMtime = DateTime.MinValue;
        if (TryGetFileMtimeUtc(basePath, out DateTime mainMtime, out bool mainError))
        {
            anyExists = true;
            if (mainMtime > maxMtime) maxMtime = mainMtime;
        }
        else if (mainError)
        {
            maxMtime = DateTime.MaxValue;
            return true;
        }

        if (TryGetFileMtimeUtc(basePath + ".bak", out DateTime bakMtime, out bool bakError))
        {
            anyExists = true;
            if (bakMtime > maxMtime) maxMtime = bakMtime;
        }
        else if (bakError)
        {
            maxMtime = DateTime.MaxValue;
            return true;
        }

        return anyExists;
    }

    private static bool TryGetFileMtimeUtc(string path, out DateTime mtimeUtc, out bool ioError)
    {
        mtimeUtc = DateTime.MinValue;
        ioError = false;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return false;
            mtimeUtc = info.LastWriteTimeUtc;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ioError = true;
            return false;
        }
    }

    public void ClearBgResume()
    {
        string bgPath = BgResumePath();
        TryDeleteFile(bgPath);
        TryDeleteFile(bgPath + ".bak");
        _saveStore.InvalidateSaveCache(bgPath);
        _saveStore.InvalidateSaveCache(bgPath + ".bak");
    }

    private bool IsBgResumePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            StringComparison cmp = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            return string.Equals(Path.GetFullPath(path), Path.GetFullPath(BgResumePath()), cmp);
        }
        catch
        {
            return string.Equals(Path.GetFileName(path), BgResumeFileName, StringComparison.OrdinalIgnoreCase);
        }
    }

    private static (DateTime MtimeUtc, DateTime SavedAtUtc) ReadSaveTimestamp(string path, SaveState state)
    {
        DateTime mtime = DateTime.MinValue;
        try
        {
            if (File.Exists(path))
                mtime = File.GetLastWriteTimeUtc(path);
            else if (File.Exists(path + ".bak"))
                mtime = File.GetLastWriteTimeUtc(path + ".bak");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
        DateTime savedAt = DateTime.MinValue;
        if (!string.IsNullOrEmpty(state.SavedAt)
            && DateTimeOffset.TryParse(state.SavedAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset parsed))
        {
            savedAt = parsed.UtcDateTime;
        }
        return (mtime, savedAt);
    }

    private static void TryDeleteFile(string path)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public bool SaveGameTo(string path) => SaveGameTo(path, 1);

    public bool SaveGameTo(string path, int slot)
    {
        if (!CanSaveMapState())
        {
            _view.SetStatus("save: only while walking a map");
            return false;
        }
        if (_vm.Faulted)
        {
            // An unimplemented opcode means the live state diverged from the retail VM;
            // writing it would produce a slot that cannot be trusted on load.
            _view.SetStatus("save disabled: " + _vm.FaultReason);
            return false;
        }

        SaveState? state = BuildSaveState();
        if (state == null) return false;
        if (!_saveStore.WriteSlot(path, slot, state)) return false;

        string slotLabel = SaveSlotStore.FormatSlotLabel(path);
        _view.SetStatus($"saved {slotLabel} (map {state.MapId} {state.LeaderX},{state.LeaderY})");
        UpdateMapHud(false);
        return true;
    }

    public bool SaveGameToSlot(int slot, bool refreshUi = true)
    {
        int clamped = Math.Clamp(slot, 1, RetailSaveTransfer.MaxVisibleSaveSlots);
        string path = SlotSavePath(clamped);
        if (!SaveGameTo(path, clamped)) return false;

        _vm.Vm.Vars.Set(546, clamped);
        _saveStore.SyncSystemSlotMarkers(clamped);

        if (refreshUi) RefreshSaveUiForSlot(clamped);
        return true;
    }

    public bool DeleteSlot(int slot, bool refreshUi = true)
    {
        if (slot <= 0) return false;
        bool ok = _saveStore.DeleteSlot(slot);
        if (ok && refreshUi) RefreshSaveUiForSlot(slot);
        return ok;
    }

    public void RefreshSaveUiForSlot(int slot)
    {
        int clamped = Math.Clamp(slot, 1, RetailSaveTransfer.MaxVisibleSaveSlots);
        Instance? ce131 = null;
        foreach (Instance inst in _vm.Vm.Instances)
        {
            if (inst.IsCommonEvent && inst.EventId == 131)
            {
                ce131 = inst;
                break;
            }
        }
        if (ce131 == null) return;

        int perPage = ce131.Self.Get(Magic.SelfArgBase + 27);
        if (perPage <= 0) perPage = 4;
        int row = (clamped - 1) % perPage;
        int page = (clamped - 1) / perPage;

        ce131.Self.Set(Magic.SelfArgBase + 10, row);
        ce131.Self.Set(Magic.SelfArgBase + 11, page);
        ce131.Self.Set(Magic.SelfArgBase + 12, clamped);

        _vm.Vm.StopCommonEvents(94);
        int mode = ce131.Self.Get(Magic.SelfArgBase + 0) != 0 ? 1 : 0;
        _vm.Vm.StartEventWithArgs(94, new[] { mode, row, page }, Array.Empty<string>(), parallel: true);
    }

    /// <summary>Prefer main then .bak; missing/unreadable slots and unknown maps leave live
    /// state untouched, and late faults roll back to the pre-load snapshot.</summary>
    public bool LoadGame() => LoadGameFrom(_savePath);

    private static readonly bool ProfileEnabled =
        string.Equals(
            Environment.GetEnvironmentVariable("LWSMF_PROFILE")
                ?? Environment.GetEnvironmentVariable("LWsmf_PROFILE"),
            "1",
            StringComparison.Ordinal);

    private long _lastEnterMapTicks;

    public bool LoadGameFrom(string path, bool preserveBgResume = false)
    {
        long tStart = ProfileEnabled ? Stopwatch.GetTimestamp() : 0;
        LoadedFrom = SaveSlotSource.None;
        LastLoadWarning = "";
        LastLoadStatus = SaveReadStatus.Ok;
        LastLoadError = "";
        string slotLabel = SaveSlotStore.FormatSlotLabel(path);
        // The slot probe cache already decoded this slot for the load screen; reuse it
        // instead of reading and parsing the same JSON a second time.
        long t1Start = ProfileEnabled ? Stopwatch.GetTimestamp() : 0;
        SaveSlotStore.CachedSaveEntry cached = _saveStore.ReadCachedSave(path);
        long t1End = ProfileEnabled ? Stopwatch.GetTimestamp() : 0;
        bool t1Hit = _saveStore.LastReadWasCacheHit;
        SaveState? state = cached.State;
        if (state == null)
        {
            LastLoadStatus = cached.Status == SaveReadStatus.Ok ? SaveReadStatus.CorruptOrInvalid : cached.Status;
            LastLoadError = cached.Error ?? "";
            string detail = string.IsNullOrEmpty(LastLoadError) ? "" : $": {LastLoadError}";
            string msg = LastLoadStatus switch
            {
                SaveReadStatus.NotFound => $"load: {slotLabel} not found",
                SaveReadStatus.IoError => $"load: {slotLabel} I/O error{detail}",
                _ => $"load: {slotLabel} corrupt or invalid{detail}",
            };
            _view.SetStatus(msg);
            return false;
        }

        bool RejectLoad(string error)
        {
            LastLoadStatus = SaveReadStatus.CorruptOrInvalid;
            LastLoadError = error;
            _view.SetStatus($"load failed: {error}");
            return false;
        }

        // Resolve deferred programs before replacing the live VM, even when no rollback is available.
        MapDefinition? resolvedMap = ResolveSavedMap(state);
        if (resolvedMap == null) return RejectLoad($"map {state.MapId} missing from programs.json");
        if (!SaveCodec.ValidateLoadShape(state)) return RejectLoad($"{slotLabel} has an unusable save structure");
        try
        {
            foreach (SavedInstance saved in state.Instances)
            {
                if (saved.Kind != "map" || saved.Page < 0) _vm.Vm.GetProgram(saved.EventId);
            }
        }
        catch (InvalidDataException)
        {
            return RejectLoad("failed to decode a saved common event");
        }

        SaveAuditReport audit = SaveSlotStore.CopyAudit(cached.Audit,
            cached.Source == SaveSlotSource.Backup
                ? SaveAuditSource.NativeBackupFallback
                : SaveAuditSource.NativeMain);
        // Isolate post-load normalization mutations from the cached SaveState so op221 and
        // retries after a failed load always see the unmodified disk snapshot.
        SaveState workingState = state.CloneForLoadMutation();
        long t2Start = ProfileEnabled ? Stopwatch.GetTimestamp() : 0;
        SaveState? rollback = CanSaveMapState() && !_vm.Faulted ? BuildSaveState(forRollback: true) : null;
        long t2End = ProfileEnabled ? Stopwatch.GetTimestamp() : 0;
        long t3Start = ProfileEnabled ? Stopwatch.GetTimestamp() : 0;
        _lastEnterMapTicks = 0;
        if (!ApplyLoadedState(workingState, audit, isRollback: false, preResolvedMap: resolvedMap))
        {
            LastLoadStatus = SaveReadStatus.CorruptOrInvalid;
            LastLoadError = _vm.Faulted ? _vm.FaultReason : "failed to apply save state";
            RollbackFailedLoad(rollback, "load failed");
            return false;
        }
        long t3End = ProfileEnabled ? Stopwatch.GetTimestamp() : 0;

        LoadedFrom = cached.Source;
        LastSaveAudit = audit;
        // EnterMap -> ShowMap clears the layer, so the saved slots are replayed after it.
        long t45Start = ProfileEnabled ? Stopwatch.GetTimestamp() : 0;
        _view.RestorePictures(FilterScenePictures(workingState.Pictures));
        long t45End = ProfileEnabled ? Stopwatch.GetTimestamp() : 0;
        // Audio last: the map load above may start its own track, and the slot wins.
        long tAudStart = ProfileEnabled ? Stopwatch.GetTimestamp() : 0;
        _view.RestoreAudio(workingState.Audio);
        long tAudEnd = ProfileEnabled ? Stopwatch.GetTimestamp() : 0;
        long tDoneStart = ProfileEnabled ? Stopwatch.GetTimestamp() : 0;
        _view.OnLoadCompleted();
        RestoreLoadedDialogue(workingState);
        long tDoneEnd = ProfileEnabled ? Stopwatch.GetTimestamp() : 0;
        string statusMsg = $"loaded {slotLabel} from {SaveCodec.SourceName(cached.Source)} (map {workingState.MapId} {workingState.LeaderX},{workingState.LeaderY})";
        if (!string.IsNullOrEmpty(LastLoadWarning))
        {
            statusMsg += " | " + LastLoadWarning;
        }
        _view.SetStatus(statusMsg);
        if (!preserveBgResume && !IsBgResumePath(path)) ClearBgResume();
        UpdateMapHud(false);
        if (ProfileEnabled)
        {
            double toMs = 1000.0 / Stopwatch.Frequency;
            _view.SetStatus(
                $"[LOAD_PROFILE] slot={slotLabel} T1_read_ms={(t1End - t1Start) * toMs:F3} (hit={t1Hit}) " +
                $"T2_rollback_ms={(t2End - t2Start) * toMs:F3} (built={rollback != null}) " +
                $"T3_apply_ms={(t3End - t3Start) * toMs:F3} (enter_map_ms={_lastEnterMapTicks * toMs:F3}) " +
                $"T4_5_pics_ms={(t45End - t45Start) * toMs:F3} (pics={workingState.Pictures.Count}) " +
                $"audio_ms={(tAudEnd - tAudStart) * toMs:F3} done_ms={(tDoneEnd - tDoneStart) * toMs:F3} " +
                $"total_ms={(Stopwatch.GetTimestamp() - tStart) * toMs:F3}");
        }
        return true;
    }

    private void RestoreLoadedDialogue(SaveState state)
    {
        if (state.Dialogue == null) return;
        bool messageWait = false;
        bool choiceWait = false;
        var instances = _vm.Vm.Instances;
        for (int i = 0; i < instances.Count; i++)
        {
            var kind = instances[i].Wait.Kind;
            if (kind == WaitStateKind.Message) messageWait = true;
            else if (kind == WaitStateKind.Choice) choiceWait = true;
        }
        if (messageWait && !string.IsNullOrEmpty(state.Dialogue.Message))
        {
            _vm.RestoreDialogue(state.Dialogue.Message, Array.Empty<string>());
        }
        else if (choiceWait && state.Dialogue.Choices.Count > 0)
        {
            _vm.RestoreDialogue(state.Dialogue.Message, state.Dialogue.Choices.ToArray(),
                state.Dialogue.AllowCancel);
        }
        else if (choiceWait)
        {
        // Resolve a label-less legacy choice wait instead of leaving an invisible modal gate.
            _vm.CancelChoice();
        }
    }


    /// <summary>220/221/222 entry point. Null means the VM has nothing to store back.</summary>
    public int? HandleSaveLoad(SaveOp op) =>
        _saveStore.HandleSaveLoad(op, Frames, _queueGameLoadCallback, _queueSystemLoadCallback, _saveGameToCallback);

    /// <summary>Apply a slot that already passed the codec gates and the map-file check.</summary>
    private bool ApplyLoadedState(
        SaveState state,
        SaveAuditReport? audit = null,
        bool isRollback = false,
        MapDefinition? preResolvedMap = null)
    {
        // Structural gate first: a payload that cannot be applied must not tear down live state.
        if (!SaveCodec.ValidateLoadShape(state))
        {
            _view.SetStatus("load failed: save structure is unusable");
            return false;
        }
        _vm.StopAll();
        _vm.ResetDiagnostics();
        ResetTransientSessionState();
        if (!isRollback) LastLoadWarning = "";
        if (state.InputState != null)
        {
            _vm.Vm.RestoreInputState(
                state.InputState.BasicMoveDeny,
                state.InputState.BasicAllDeny,
                state.InputState.DeviceDeny,
                state.InputState.AutoKeys,
                state.InputState.AutoKeysTtl);
        }
        _view.ClearPictures();
        _vm.Map = null;
        _mapRuntime = null;
        _map = null;
        Frames = (int)Math.Clamp(state.PlayFrames, 0L, int.MaxValue);
        _leaderX = state.LeaderX;
        _leaderY = state.LeaderY;
        _facing = state.Facing is >= 0 and <= 3 or 4 or 6 or 8 ? state.Facing : 2;
        SaveMigrator.ApplyRetailPostLoadTriggerIfNeeded(state, audit);
        SaveMigrator.InspectSuspiciousLocks(state.Vars, audit);
        _vm.Vm.CommonSelf.Clear();
        _vm.Vm.Vars.Restore(state.Vars, state.StrVars, state.SysVars, state.SysStrVars);
        if (!isRollback && ReseedRngOnLoad && !DeterministicRng)
        {
            _vm.Vm.Rng.SetRawState(state.RngState);
            _vm.Vm.Rng.ReseedEventFromClock();
        }
        else if (!isRollback && !DeterministicRng && state.RngEventState == 0 && state.RngEventSeed == 0)
        {
            // Keep the live event RNG cursor for zero-RNG imports so ReseedRngOnLoad=false does not lock to seed 1.
            _vm.Vm.Rng.SetRawState(state.RngState);
        }
        else
        {
            _vm.Vm.Rng.RestoreState(state.RngState, state.RngEventState, state.RngEventSeed, state.RngDraws);
        }
        _vm.RestoreDbOverlays(state.DbOverlays);
        foreach (var saved in state.CommonSelf)
        {
            var bank = new SelfVars();
            bank.Restore(saved);
            _vm.Vm.CommonSelf[saved.Id] = bank;
        }

        var selfVars = new Dictionary<int, SelfVars>();
        foreach (var saved in state.SelfVars)
        {
            var vars = new SelfVars();
            vars.Restore(saved);
            selfVars[saved.Id] = vars;
        }

        long emStart = ProfileEnabled ? Stopwatch.GetTimestamp() : 0;
        EnterMap(state.MapId, selfVars, state, skipEventId: null, audit: audit, preResolvedMap: preResolvedMap);
        if (ProfileEnabled) _lastEnterMapTicks = Stopwatch.GetTimestamp() - emStart;
        bool isNative = string.IsNullOrEmpty(state.SourceFormat)
            || string.Equals(state.SourceFormat, SaveFormatIds.NativeJson, StringComparison.Ordinal);
        EnsureAutoEvents().RestoreAfterLoad(_vm.Vm, isNative ? state.PendingAutoEvents : null);
        if (SaveMigrator.NeedsLateNightHudRefresh(state) && _vm.Vm.GetProgram(331) != null)
        {
            _vm.Vm.CreateInstance(331);
        }
        if (_vm.Faulted)
        {
            _view.SetStatus("load faulted: " + _vm.FaultReason);
            return false;
        }
        if (Phase == "failed") return false;
        // A load into a freshly rebuilt session (fault recovery) must resume the clock.
        _started = true;
        return true;
    }

    /// <summary>Best-effort rollback after a late load failure; diagnostics must not latch.</summary>
    internal bool RestoreAfterFailedLoad(SaveState snapshot)
    {
        _vm.ResetDiagnostics();
        return ApplyLoadedState(snapshot, audit: null, isRollback: true);
    }

    private void RollbackFailedLoad(SaveState? rollback, string failurePrefix)
    {
        if (rollback != null && RestoreAfterFailedLoad(rollback))
        {
            _view.RestorePictures(FilterScenePictures(rollback.Pictures));
            _view.RestoreAudio(rollback.Audio);
            _view.OnLoadCompleted();
            RestoreLoadedDialogue(rollback);
            _view.SetStatus($"{failurePrefix}: kept map {rollback.MapId} at {rollback.LeaderX},{rollback.LeaderY}");
        }
    }

    private MapDefinition? ResolveSavedMap(SaveState state) =>
        ProgramLoader.LoadMap(_dataPath, "", state.MapId)
        ?? (state.MapFile.Length > 0 ? ProgramLoader.LoadMap(_dataPath, state.MapFile) : null)
        ?? ResolveMapDefinition(state.MapId);

    /// <summary>Resolve a SystemDB map row or artifact id into its MapDefinition.</summary>
    private MapDefinition? ResolveMapDefinition(int mapRowId)
    {
        string mapPath = _vm.MapPath(mapRowId);
        return mapPath.Length > 0
            ? ProgramLoader.LoadMap(_dataPath, mapPath, null)
            : ProgramLoader.LoadMap(_dataPath, "", mapRowId);
    }

    private bool CanEnterMap(int mapId) => ResolveMapDefinition(mapId) != null;

    public static bool ValidateSaveJson(string json, out string error) =>
        SaveSlotStore.ValidateSaveJson(json, out error);

    /// <summary>Import a retail .sav into save_NN.json without mutating the live session.</summary>
    public bool ImportRetailSaveToSlot(string savPath, int slot, out string error)
    {
        bool ok = _retailTransfer.ImportRetailSaveToSlot(savPath, slot, out SaveAuditReport? audit, out error);
        if (ok && audit != null) LastSaveAudit = audit;
        return ok;
    }

    /// <summary>Validate a retail .sav file without altering live session state.</summary>
    public static bool ValidateRetailSave(string savPath, out string error) =>
        RetailSaveTransfer.ValidateRetailSave(savPath, out error);

    public bool ImportRetailSystemSave(string savPath, out string error) =>
        ImportRetailSystemSaveTo(savPath, "System.sav", out error);

    /// <summary>Import a retail System.sav or system2.sav file into its matching JSON target without mutating the live session.</summary>
    public bool ImportRetailSystemSaveTo(string savPath, string targetFileName, out string error) =>
        _retailTransfer.ImportRetailSystemSaveTo(savPath, targetFileName, out error);

    /// <summary>Export one 1-based JSON slot to a retail WOLF .sav file atomically.</summary>
    public bool ExportSlotToRetailSav(int slot, string destPath, out string error) =>
        _retailTransfer.ExportSlotToRetailSav(slot, destPath, out error);

    public bool ExportSystemToRetailSav(string destPath, out string error) =>
        _retailTransfer.ExportSystemTargetToRetailSav("Save/System.sav", destPath, "LWSMF System", out error);

    public bool ExportAllToRetailSavDir(string destDir, bool includeThumbnails, out int exportedCount, out string error) =>
        _retailTransfer.ExportAllToRetailSavDir(destDir, includeThumbnails, out exportedCount, out error);

    /// <summary>Probe a save file by content and return a JSON-serialized <see cref="SaveProbeOutputDto"/>.</summary>
    public static string ProbeSaveFile(string path) => RetailSaveTransfer.ProbeSaveFileJson(path);

    /// <summary>Auto-detect format by content and import a save file into <c>save_NN.json</c> without altering the live session.</summary>
    public bool ImportSaveFileToSlot(string path, int slot, out string error)
    {
        bool ok = _retailTransfer.ImportSaveFileToSlot(path, slot, out SaveAuditReport? audit, out error);
        if (ok && audit != null) LastSaveAudit = audit;
        return ok;
    }

    /// <summary>Auto-detect format by content and import a system save (Steam/DLsite WOLF, Native JSON, or HBOX RPG Common).</summary>
    public bool ImportSystemSaveFile(string path, string targetFileName, out string error) =>
        _retailTransfer.ImportSystemSaveFile(path, targetFileName, out error);

    public bool ImportHboxBundleToSaveDir(string path, out int importedCount, out string error) =>
        _retailTransfer.ImportHboxBundleToSaveDir(path, out importedCount, out error);

    public bool ImportR24BundleToSaveDir(string path, out int importedCount, out string error) =>
        _retailTransfer.ImportR24BundleToSaveDir(path, out importedCount, out error);

    /// <summary>Export one 1-based JSON slot to any supported format (<c>steam.wolf</c>, <c>dlsite.wolf</c>, <c>hbox.rmmv</c>, <c>native.json</c>, <c>r24.wsv</c>, <c>r24.z1</c>).</summary>
    public bool ExportSlotToFormat(int slot, string formatId, string destPath, out string error) =>
        _retailTransfer.ExportSlotToFormat(slot, formatId, destPath, out error);

    public bool ExportAllToR24BundleFile(string destPath, out int exportedCount, out string error) =>
        _retailTransfer.ExportAllToR24BundleFile(destPath, out exportedCount, out error);

    public bool ExportAllToFormatDir(string formatId, string destDir, bool includeThumbnails, out int exportedCount, out string error) =>
        _retailTransfer.ExportAllToFormatDir(formatId, destDir, includeThumbnails, out exportedCount, out error);

    public string GetExistingSlotsJson() => _retailTransfer.GetExistingSlotsJson();

    /// <summary>Load retail .sav into the bedroom: restore vars, Part3 self banks, Part5 pictures,
    /// and 250 overlays; map 1 skips event 0 so the loaded day is not reset (Rust resume).</summary>
    public bool LoadRetailSave(string path, int slotIndex = 0)
    {
        LegacySaveImporter.SlotResult slot;
        try
        {
            slot = LegacySaveImporter.ImportFile(path, slotIndex, rejectBadChecksum: true);
        }
        catch (Exception ex)
        {
            _view.SetStatus("retail load failed: " + ex.Message);
            return false;
        }

        if (!slot.ChecksumOk)
        {
            _view.SetStatus("retail load: checksum mismatch");
            return false;
        }

        if (!CanEnterMap(1))
        {
            _view.SetStatus("retail load failed: map 1 missing from programs.json");
            return false;
        }

        SaveState? rollback = CanSaveMapState() && !_vm.Faulted ? BuildSaveState(forRollback: true) : null;
        if (!ApplyRetailSaveState(slot, out SaveAuditReport audit))
        {
            RollbackFailedLoad(rollback, "retail load failed");
            return false;
        }

        _view.RestorePictures(SaveMigrator.SanitizeRestoredPictures(slot.Recovered.PictureStates, audit));
        var retailAudio = new List<SavedAudio>();
        RetailSaveTransfer.AddRetailAudio(retailAudio, slot.Recovered);
        _view.RestoreAudio(retailAudio);
        _view.OnLoadCompleted();
        LastSaveAudit = audit;
        _started = true;
        ClearBgResume();
        _view.SetStatus($"loaded retail save {slot.File} (map 1 day {_vm.Vm.Vars.Get(WolfIds.VarDay)})");
        UpdateMapHud(false);
        return true;
    }

    private bool ApplyRetailSaveState(LegacySaveImporter.SlotResult slot, out SaveAuditReport audit)
    {
        LegacySaveImporter.RecoveredData data = slot.Recovered;
        audit = new SaveAuditReport { SourceKind = SaveAuditSource.RetailImport };
        audit.EncodingWarnings.AddRange(slot.EncodingWarnings);

        try
        {
            _vm.StopAll();
            _vm.ResetSessionState();
            _vm.ResetDiagnostics();
            ResetTransientSessionState();
            _vm.Map = null;
            _mapRuntime = null;
            _map = null;

            Frames = (int)Math.Min(data.PlayTime.Frames, (uint)int.MaxValue);
            _leaderX = 0;
            _leaderY = 0;
            _facing = 2;

            List<int> numbers = RetailSaveTransfer.BuildRetailVarsList(data);
            SaveMigrator.ApplyRetailPostLoadVars(numbers, audit);
            SaveMigrator.InspectSuspiciousLocks(numbers, audit);
            List<int> sysVars = RetailSaveTransfer.BuildRetailSysVarsList(data);
            _vm.Vm.CommonSelf.Clear();
            _vm.Vm.Vars.Restore(numbers, data.StringVars, sysVars, null);
            _vm.Vm.Rng.RestoreState(WolfRng.DefaultSeed, WolfRng.EventSeedDefault, WolfRng.EventSeedDefault, 0UL);
            if (ReseedRngOnLoad && !DeterministicRng)
            {
                _vm.Vm.Rng.ReseedEventFromClock();
            }

            foreach (KeyValuePair<int, SelfVars> bank in RetailSaveTransfer.BuildCommonSelfFromRetail(data))
            {
                _vm.Vm.CommonSelf[bank.Key] = bank.Value;
            }

            _vm.ApplySavedRowCounts(data.DatabaseRowCounts);
            _vm.ApplySavedCells(data.DatabaseCells);
            _vm.ApplySavedTextCells(data.DatabaseTextCells);
            _view.ClearPictures();
            Dictionary<int, SelfVars>? mapSelfVars = RetailSaveTransfer.BuildRetailMapSelfVars(data);
            EnterMap(1, mapSelfVars, null, skipEventId: 0);
            if (_vm.Faulted)
            {
                _view.SetStatus("retail load faulted: " + _vm.FaultReason);
                return false;
            }
            if (Phase == "failed") return false;

            EnsureAutoEvents().PrimeLatched(_vm.Vm);
            return true;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or InvalidOperationException)
        {
            _view.SetStatus("retail load failed: " + ex.Message);
            return false;
        }
    }

    private void ResetTransientSessionState()
    {
        _vm.Vm.InvalidateAutoEvents();
        _vm.Vm.ResetInputPermissions();
        _vm.ResetDialogueState();
        _battleWiring.Reset();
        _messageOpen = false;
        _hasChoices = false;
        ChoiceAllowsCancel = true;
        _actionPressed = false;
        _pendingLoad = false;
        _pendingGameLoad = null;
        _pendingSystemLoads.Clear();
        _teleports.Clear();
        _ev4HasBedroomRefresh = false;
        _hudInitialized = false;
        _view.HideMessage();
        _view.HideChoices();
    }

    private bool HasActiveMapEvent(int eventId)
    {
        foreach (Instance inst in _vm.Vm.Instances)
        {
            if (inst.EventId == eventId && inst.Program.SelfBase != Program.CommonSelfBase)
                return true;
        }
        return false;
    }

        // CE328/CE245 call CE325 before SampleMapA ev4 repeats it after Wait(15), flashing
        // pic 120. Resolve anchors per loaded map so shifted script Mods remain supported.
    private bool ShouldSkipRedundantBedroomRefresh(Instance caller, int targetEventId)
    {
        if (LegacyOracleCompatMode
            || _map?.Id != GameSpecificPatches.BedroomMapId
            || _bedroomRefreshAnchors is not { } anchors)
            return false;
        if (caller.Program.SelfBase != Program.CommonSelfBase
            && caller.EventId == GameSpecificPatches.BedroomEventId)
        {
            if (targetEventId == GameSpecificPatches.BedroomMenuExitEventId
                && caller.Pc == anchors.MenuCallerPc)
            {
                _ev4HasBedroomRefresh = false;
                return false;
            }
            if (targetEventId == GameSpecificPatches.BedroomRefreshEventId
                && caller.Pc == anchors.RefreshCallerPc
                && _ev4HasBedroomRefresh)
            {
                _ev4HasBedroomRefresh = false;
                return true;
            }
        }
        else if (_ev4HasBedroomRefresh
            && targetEventId is not (GameSpecificPatches.BedroomRefreshEventId or 232 or 218))
        {
            _ev4HasBedroomRefresh = false;
        }
        return false;
    }

    private void OnVmInstanceFinished(Instance inst)
    {
        if (LegacyOracleCompatMode
            || _map?.Id != GameSpecificPatches.BedroomMapId
            || _bedroomRefreshAnchors is not { } anchors)
            return;
        if (inst.Program.SelfBase != Program.CommonSelfBase
            || inst.EventId != GameSpecificPatches.BedroomRefreshEventId)
            return;
        foreach (Instance other in _vm.Vm.Instances)
        {
            if (other.EventId == GameSpecificPatches.BedroomEventId
                && other.Program.SelfBase != Program.CommonSelfBase
                && other.Pc == anchors.RefreshFinishedCallerPc
                && other.Wait.Kind == WaitStateKind.Child)
            {
                _ev4HasBedroomRefresh = true;
                return;
            }
        }
    }

    private void StartNewGameNow()
    {
        Phase = "newgame";
        ClearBgResume();
        _vm.StopAll();
        // Preserve Vm.Vars initialized by TitleMap while clearing op250 DB overlays.
        List<int> savedNums = _vm.Vm.Vars.SnapshotNums();
        List<string> savedStrings = _vm.Vm.Vars.SnapshotStrings();
        List<int> savedSysNums = _vm.Vm.Vars.SnapshotSysNums();
        List<string> savedSysStrings = _vm.Vm.Vars.SnapshotSysStrings();
        _vm.ResetSessionState();
        _vm.Vm.CommonSelf.Clear();
        _vm.Vm.Vars.Restore(savedNums, savedStrings, savedSysNums, savedSysStrings);
        if (!ScriptedInput) _saveStore.SyncPersistentSystemVarsFromDisk();
        ResetTransientSessionState();
        // AutoEvents is session-scoped; re-arming here would replay event 38 and shift IDs.
        _vm.ResetDiagnostics();
        _vm.Map = null;
        _mapRuntime = null;
        _map = null;
        _view.ClearPictures();
        Program? newGame = ProgramLoader.LoadMapEvent(_dataPath, "Map003.mps", 1);
        if (newGame == null)
        {
            _view.SetStatus("Map003 event 1 (new game) missing");
            Phase = "failed";
            return;
        }
        _vm.Vm.CreateInstance(newGame);
        _view.SetStatus("new game: " + newGame.Title);
    }

    private void RestoreInstances(SaveState state, SaveAuditReport? audit = null)
    {
        var savedById = new Dictionary<int, SavedInstance>(state.Instances.Count);
        foreach (SavedInstance saved in state.Instances) savedById.TryAdd(saved.Id, saved);
        var seenIds = new HashSet<int>(state.Instances.Count);
        var droppedIds = new HashSet<int>();
        var restoredIds = new HashSet<int>(state.Instances.Count);
        var pending = new List<(SavedInstance Saved, Program Program, bool IsParallel, bool RetainAfterFinish, SelfBankPolicy SelfPolicy)>(
            Math.Min(state.Instances.Count, EventVm.MaxInstances));
        int droppedCount = 0;
        foreach (SavedInstance saved in state.Instances)
        {
            if (saved.Id <= 0 || saved.Id >= int.MaxValue)
            {
                string detail = $"instance={saved.Id} kind={saved.Kind} event={saved.EventId} invalid_id";
                Console.Error.WriteLine($"[Session] cannot restore instance {saved.Id}: id out of range");
                audit?.DroppedCoroutines.Add(detail);
                droppedIds.Add(saved.Id);
                droppedCount++;
                continue;
            }
            if (!seenIds.Add(saved.Id))
            {
                string detail = $"instance={saved.Id} kind={saved.Kind} event={saved.EventId} duplicate_id";
                Console.Error.WriteLine($"[Session] cannot restore instance {saved.Id}: duplicate id");
                audit?.DroppedCoroutines.Add(detail);
                droppedCount++;
                continue;
            }
            if (saved.WaitKind is < (int)WaitStateKind.None or > (int)WaitStateKind.KeyInput)
            {
                string detail = $"instance={saved.Id} kind={saved.Kind} event={saved.EventId} wait_kind={saved.WaitKind} invalid";
                Console.Error.WriteLine($"[Session] cannot restore instance {saved.Id}: invalid wait kind {saved.WaitKind}");
                audit?.DroppedCoroutines.Add(detail);
                droppedIds.Add(saved.Id);
                droppedCount++;
                continue;
            }
            if (_vm.Vm.Instances.Count + pending.Count >= EventVm.MaxInstances)
            {
                string detail = $"instance={saved.Id} kind={saved.Kind} event={saved.EventId} instance_limit";
                Console.Error.WriteLine($"[Session] cannot restore instance {saved.Id}: instance limit ({EventVm.MaxInstances}) reached");
                audit?.DroppedCoroutines.Add(detail);
                droppedIds.Add(saved.Id);
                droppedCount++;
                continue;
            }
            if (HasSaveUiAncestor(saved, savedById))
            {
                droppedIds.Add(saved.Id);
                continue;
            }
            bool isParallel = false;
            bool retainAfterFinish = false;
            Program? program = null;
            if (saved.Kind == "map" && saved.Page >= 0)
            {
                MapEventDef? def = FindMapEventDef(_map, saved.EventId);
                if (def != null && saved.Page < def.Pages.Count)
                {
                    program = def.Pages[saved.Page].Program;
                    isParallel = saved.IsParallel ?? (def.Pages[saved.Page].Trigger == MapTrigger.Parallel);
                    retainAfterFinish = true;
                }
            }
            else
            {
                program = _vm.Vm.GetProgram(saved.EventId);
                if (program != null)
                {
                    isParallel = saved.IsParallel ?? InferLegacyParallel(saved, program, savedById);
                }
            }

            if (program == null)
            {
                string detail = $"instance={saved.Id} kind={saved.Kind} event={saved.EventId} page={saved.Page} missing";
                Console.Error.WriteLine($"[Session] cannot restore instance {saved.Id}: program {saved.EventId} page {saved.Page}");
                audit?.DroppedCoroutines.Add(detail);
                droppedIds.Add(saved.Id);
                droppedCount++;
                continue;
            }

            if (saved.Pc < 0 || saved.Pc > program.Len)
            {
                string detail = $"instance={saved.Id} kind={saved.Kind} event={saved.EventId} pc={saved.Pc} len={program.Len}";
                Console.Error.WriteLine($"[Session] cannot restore instance {saved.Id}: pc {saved.Pc} outside program {saved.EventId} (len {program.Len})");
                audit?.DroppedCoroutines.Add(detail);
                droppedIds.Add(saved.Id);
                droppedCount++;
                continue;
            }

            SelfBankPolicy selfPolicy = saved.SelfPolicy is int sp && sp is >= 0 and <= 2
                ? (SelfBankPolicy)sp
                : SelfBankPolicy.PersistentAll;

            restoredIds.Add(saved.Id);
            pending.Add((saved, program, isParallel, retainAfterFinish, selfPolicy));
        }

        foreach (var item in pending)
        {
            SavedInstance saved = item.Saved;
            // Clear dangling ParentId pointing to dropped or absent instances so future saves pass SaveCodec.Validate().
            int? parentId = saved.ParentId is int pid && pid != saved.Id && !droppedIds.Contains(pid) && restoredIds.Contains(pid)
                ? pid
                : null;
            var inst = new Instance
            {
                Id = saved.Id,
                ParentId = parentId,
                EventId = saved.EventId,
                Program = item.Program,
                Pc = saved.Pc,
                ReturnTo = saved.ReturnTo,
                SelfPolicy = item.SelfPolicy,
                IsParallel = item.IsParallel,
                RetainAfterFinish = item.RetainAfterFinish
            };
            int blockCount = item.Program.Blocks.Count;
            inst.Wait.Kind = (WaitStateKind)saved.WaitKind;
            inst.Wait.Frames = saved.WaitFrames;
            inst.Wait.Block = saved.WaitBlock >= 0 && saved.WaitBlock < blockCount ? saved.WaitBlock : 0;
            inst.Wait.ChildId = saved.WaitChild;
            if (inst.Wait.Kind == WaitStateKind.KeyInput)
            {
                if (saved.WaitKeyMask != 0)
                {
                    inst.Wait.WaitForKeyInput(saved.WaitKeyTarget, saved.WaitKeyMask, requireRelease: false);
                }
                else
                {
                    inst.Wait.Clear();
                    if (inst.Pc > 0) inst.Pc--;
                }
            }
            inst.Self.Restore(saved.Self);
            foreach (SavedLoop loop in saved.Loops)
            { if (inst.Loops.Count >= 64 || loop.Block < 0 || loop.Block >= blockCount) break; inst.Loops.Add(new LoopCtx { Block = loop.Block, Remaining = loop.Remaining }); }
            if (_vm.Vm.Instances.Count >= EventVm.MaxInstances || _vm.Vm.FindInstance(inst.Id) != null)
            {
                string detail = $"instance={saved.Id} kind={saved.Kind} event={saved.EventId} collision_or_limit";
                Console.Error.WriteLine($"[Session] cannot restore instance {saved.Id}: live id collision or instance limit");
                audit?.DroppedCoroutines.Add(detail);
                droppedCount++;
                continue;
            }
            _vm.Vm.RestoreInstance(inst);
        }
        ClearMissingChildWaits();
        if (droppedCount > 0)
        {
            LastLoadWarning = $"存档因数据/Mod 变更部分降级（已跳过 {droppedCount} 个不兼容事件协程）";
        }
    }

    private static MapEventDef? FindMapEventDef(MapDefinition? map, int eventId)
    {
        if (map == null) return null;
        for (int i = 0; i < map.Events.Count; i++)
        {
            if (map.Events[i].Id == eventId) return map.Events[i];
        }
        return null;
    }

    private bool InferLegacyParallel(SavedInstance saved, Program program, IReadOnlyDictionary<int, SavedInstance> byId)
    {
        if (program.RunCondition == 2 || Array.IndexOf(AutoEvents.GatedCallOnly, program.Id) >= 0) return true;
        var seen = new HashSet<int> { saved.Id };
        int? parentId = saved.ParentId;
        while (parentId is int pid && seen.Add(pid) && byId.TryGetValue(pid, out SavedInstance? parent))
        {
            if (parent.IsParallel == true) return true;
            if (parent.Kind == "map" && parent.Page >= 0)
            {
                MapEventDef? def = FindMapEventDef(_map, parent.EventId);
                if (def != null && parent.Page < def.Pages.Count && def.Pages[parent.Page].Trigger == MapTrigger.Parallel)
                    return true;
            }
            else
            {
                Program? parentProg = _vm.Vm.GetProgram(parent.EventId);
                if (parentProg is { RunCondition: 2 }
                    || (parentProg != null && Array.IndexOf(AutoEvents.GatedCallOnly, parentProg.Id) >= 0))
                {
                    return true;
                }
            }
            parentId = parent.ParentId;
        }
        return false;
    }

    /// <summary>Save-UI children are intentionally omitted; release any caller left waiting on them.</summary>
    private void ClearMissingChildWaits()
    {
        var liveIds = new HashSet<int>(_vm.Vm.Instances.Count);
        foreach (Instance inst in _vm.Vm.Instances) liveIds.Add(inst.Id);
        foreach (Instance inst in _vm.Vm.Instances)
        {
            if (inst.Wait.Kind != WaitStateKind.Child || liveIds.Contains(inst.Wait.ChildId)) continue;
            inst.Wait.Clear();
            inst.JustResumedFromChild = true;
        }
    }

    private void EnterMap(int mapId, Dictionary<int, SelfVars>? selfVars = null, SaveState? restore = null,
        int? skipEventId = null, SaveAuditReport? audit = null, MapDefinition? preResolvedMap = null)
    {
        // Opcode 130 carries a SystemDB row, not the artifact map id; resolve the file first
        // so a missing destination leaves the live VM, dialogue, and map state untouched.
        MapDefinition? resolvedMap = preResolvedMap ?? (restore == null ? ResolveMapDefinition(mapId) : ResolveSavedMap(restore));
        if (resolvedMap == null)
        {
            _view.SetStatus($"map {mapId} missing from programs.json");
            if (_map == null) Phase = "failed";
            return;
        }

        _vm.StopAll();
        _vm.ResetDialogueState();
        _messageOpen = false;
        _hasChoices = false;
        ChoiceAllowsCancel = true;
        _hudInitialized = false;
        _view.HideMessage();
        _view.HideChoices();
        _vm.Map = null;
        _mapRuntime = null;
        _map = resolvedMap;
        _vm.Vm.InvalidateAutoEvents();

        _ev4HasBedroomRefresh = false;
        _bedroomRefreshAnchors = GameSpecificPatches.TryFindBedroomRefreshAnchors(_map, out var anchors)
            ? anchors
            : null;

        _mapRuntime = new MapRuntime(_map);
        MapTileData? tileData = MapTileData.LoadAlongside(_dataPath);
        if (tileData != null) _mapRuntime.SetTerrain(tileData.BuildTerrain(_map));
        _vm.Map = _mapRuntime;
        Phase = "bedroom";

        if (_leaderX < 0 || _leaderX >= _map.Width) _leaderX = Math.Clamp(_leaderX, 0, Math.Max(0, _map.Width - 1));
        if (_leaderY < 0 || _leaderY >= _map.Height) _leaderY = Math.Clamp(_leaderY, 0, Math.Max(0, _map.Height - 1));

        if (selfVars != null) _mapRuntime.RestoreSelfVars(selfVars);
        if (restore != null)
        {
            _mapRuntime.RestoreStates(restore.MapEvents);
            RestoreInstances(restore, audit);
        // A skipped instance must not leave a page pointing at a missing coroutine.
            foreach (var state in _mapRuntime.Events)
            {
                if (state.InstanceId is int restoredId && _vm.Vm.FindInstance(restoredId) == null)
                {
                    state.InstanceId = null;
                }
            }
        }
        if (skipEventId is int skipped)
        {
            MapEventState? state = _mapRuntime.Find(skipped);
            if (state != null)
            {
                state.Runs = false;
                state.Active = null;
                state.InstanceId = null;
            }
        }
        _view.ShowMap(_map, _mapRuntime, _leaderX, _leaderY);
        _mapRuntime.StartPending(_vm.Vm);
    }

    private readonly struct PendingTeleport
    {
        public PendingTeleport(int target, int map, int x, int y, int options)
        {
            Target = target;
            Map = map;
            X = x;
            Y = y;
            Options = options;
        }

        public readonly int Target;
        public readonly int Map;
        public readonly int X;
        public readonly int Y;
        public readonly int Options;
    }
}
