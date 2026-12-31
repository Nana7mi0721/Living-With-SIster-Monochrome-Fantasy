using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Godot;
using Lwsmf.Core;

namespace Lwsmf.Presentation;

/// <summary>Boundary between the deterministic core and presentation. GameRoot/GameSession
/// owns the fixed 1/60s clock; VmController never adds another.</summary>
[GlobalClass]
public partial class VmController : Node, IHost, IVmSession
{
    [Signal]
    public delegate void PictureRequestedEventHandler(int number, int action, string file, string text, int[] args);

    [Signal]
    public delegate void DelayedPicturesClearedEventHandler();

    [Signal]
    public delegate void SoundRequestedEventHandler(int channel, int action, string file, int volume, int frames);

    [Signal]
    public delegate void MessageRequestedEventHandler(string text, int face);

    [Signal]
    public delegate void MessageClosedEventHandler();

    [Signal]
    public delegate void ChoicesRequestedEventHandler(string[] options);

    [Signal]
    public delegate void ProFeatureRequestedEventHandler(int kind, int milliseconds, string path);

    [Signal]
    public delegate void PointerPressObservedEventHandler();

    [Signal]
    public delegate void ForegroundEventEnteredEventHandler(int eventId, bool isRoot);

    [Signal]
    public delegate void ChoiceSelectedEventHandler(int index);

    [Signal]
    public delegate void TeleportRequestedEventHandler(int target, int map, int x, int y, int options);

    [Signal]
    public delegate void TransitionRequestedEventHandler(int kind, int flags);

    [Signal]
    public delegate void EffectRequestedEventHandler(int kind, int duration, int[] args);

    [Signal]
    public delegate void EventFinishedEventHandler(int eventId);

    [Signal]
    public delegate void ReturnToTitleRequestedEventHandler();

    [Signal]
    public delegate void EndGameRequestedEventHandler();

    [Signal]
    public delegate void ColorChangeRequestedEventHandler(int color, int frames);

    [Signal]
    public delegate void SpeakerChangedEventHandler(string speaker);

    [Signal]
    public delegate void MessageOptionsChangedEventHandler(int windowId, int posMode, int faceId, string speaker, string windowName);

    public int TransitionPhase => Vm.TransitionPhase;

    public EventVm Vm { get; } = new();

    /// <summary>Direction bits opcode 126 currently denies for basic movement.</summary>
    public uint MovementDeny => Vm.MovementDeny;

    /// <summary>Key bits opcode 126 currently denies for all basic input (map action/choice).</summary>
    public uint BasicAllDeny => Vm.BasicAllDeny;

    /// <summary>Extra fields of the last 140 command; the frozen signal keeps its 5 args.</summary>
    public int SoundLoopPoint => _lastSoundLoopPoint;
    public int SoundTempo => _lastSoundTempo;

    private ChoiceReply? _pendingChoiceReply;
    public bool ChoiceAllowsCancel { get; private set; } = true;
    public bool MessageKeptForChoice { get; private set; }
    private bool _messageDismissed = true;
    private bool _isWaitingChoice;
    private bool _isWaitingMessage;
    private string[] _currentChoices = Array.Empty<string>();
    private int _lastSoundLoopPoint;
    private int _lastSoundTempo = 100;

    /// <summary>Anchor and kind of the last 150 command (the frozen signal omits both).</summary>
    public int LastPictureAnchor => _lastPictureAnchor;
    public int LastPictureKind => _lastPictureKind;

    private int _lastPictureAnchor;
    private int _lastPictureKind;
    private readonly Dictionary<int, PictureCmd> _pictures = new();

    /// <summary>Pointer in the 1024x576 logical space; the VM never guesses it.</summary>
    public float PointerX { get; private set; }
    public float PointerY { get; private set; }
    private bool _pointerPressed;
    private bool _pointerPressPending;
    private bool _pointerPressFrame;
    private bool _pointerPressSeen;
    private int _pointerPressTtl;
    private bool _rightPressed;
    private bool _rightPressPending;
    private bool _rightPressFrame;
    private bool _rightPressSeen;
    private int _rightPressTtl;
    private bool _okConsumedThisFrame;
    private bool _cancelConsumedThisFrame;
    private bool _wheelConsumedThisFrame;
    private bool _middlePressed;
    private bool _middlePressPending;
    private bool _middlePressFrame;
    private GodotObject? _pictureStateTarget;
    private StringName _pictureStateMethod = "";
    private AutoEvents? _autoEvents;

    // 124 engine_state telemetry: wheel notch for this frame plus per-frame pointer motion.
    private int _wheelDelta;
    private float _pointerDeltaX;
    private float _pointerDeltaY;
    private float _prevPointerX = -1f;
    private float _prevPointerY = -1f;
    private readonly Queue<(int EventId, int[] Args, string[] Strings)> _reservedEvents = new();

    private Func<uint, int>? _keyCodeProvider;

    /// <summary>Opcode 123 input source; the screen supplies it, the VM never guesses.</summary>
    public Func<uint, int>? KeyCodeProvider
    {
        get => _keyCodeProvider;
        set
        {
            _keyCodeProvider = value;
            _packedInputEvalEnabled = false;
            _packedInputEvalActive = false;
        }
    }

    public GameDatabase? DatabaseStore { get; private set; }

    private static readonly object ModCacheTransitionLock = new();
    private static string _lastAppliedScriptProfileHash = "";

    private readonly VirtualGameDataIndex _virtualGameData = new();

    private string _lastError = "";
    public string LastError
    {
        get => Volatile.Read(ref _lastError);
        private set => Volatile.Write(ref _lastError, value ?? "");
    }

    public VmController()
    {
        Vm.Host = this;
    }

    public override void _Ready()
    {
        Vm.Host = this;
    }

    /// <summary>Optional cache directory (e.g. &lt;mods_dir&gt;/.cache) for extracted Mod binary payloads.</summary>
    public string ModCacheDir { get; set; } = "";

    /// <summary>When true, active script Mods enable lenient skipping of unknown decorative opcodes.</summary>
    public bool AllowLenientModOpcodes { get; set; } = true;

    public void SetModCacheDir(string dir) => ModCacheDir = dir ?? "";

    private string _bootPreloadProgramsPath = "";
    private Task<Dictionary<int, Program>>? _bootPreloadProgramsTask;
    private Task<GameDatabase?>? _bootPreloadDatabaseTask;
    private int _deferredMapsWarmStarted;

    /// <summary>
    /// Starts pure-managed background loading of programs.json (common events + TitleMap) and
    /// database.json while the main thread initializes AssetDB and Godot UI nodes.
    /// Background workers never touch Godot APIs.
    /// </summary>
    public void BeginBackgroundBootPreload(string? path = null)
    {
        if (ModVfs != null && ModVfs.HasActiveScriptOverrides)
            return;
        string programsPath = string.IsNullOrEmpty(path)
            ? Path.GetFullPath(Path.Combine(AppPaths.PackageRoot(), "game_data", "programs.json"))
            : Path.GetFullPath(path);
        if (!ProgramLoader.Exists(programsPath))
            return;
        string dataDir = Path.GetDirectoryName(programsPath) ?? ".";
        string basicDir = Path.GetFullPath(Path.Combine(AppPaths.PackageRoot(), "work", "all", "BasicData"));
        string databasePath = Path.Combine(dataDir, "database.json");
        _bootPreloadProgramsPath = programsPath;
        _bootPreloadProgramsTask = Task.Run(() => ProgramLoader.PreloadCommonEventsForBoot(programsPath));
        _bootPreloadDatabaseTask = Task.Run(() => GameDatabase.Load(databasePath, basicDir));
    }

    /// <summary>
    /// Materializes deferred gameplay maps on a background thread during title idle frames
    /// so the first save-load or new-game transition never blocks on SampleMapA.mps parsing.
    /// </summary>
    public void WarmDeferredMapsAsync(string? path = null)
    {
        if (ModVfs != null && ModVfs.HasActiveScriptOverrides)
            return;
        if (Interlocked.CompareExchange(ref _deferredMapsWarmStarted, 1, 0) != 0)
            return;
        string programsPath = string.IsNullOrEmpty(path)
            ? Path.GetFullPath(Path.Combine(AppPaths.PackageRoot(), "game_data", "programs.json"))
            : Path.GetFullPath(path);
        _ = Task.Run(() =>
        {
            try
            {
                if (!ProgramLoader.WarmDeferredMaps(programsPath))
                {
                    Interlocked.Exchange(ref _deferredMapsWarmStarted, 0);
                }
            }
            catch
            {
                Interlocked.Exchange(ref _deferredMapsWarmStarted, 0);
            }
        });
    }

    public bool LoadPrograms(string? path = null)
    {
        InvalidateBridgedPictureCache();
        LastError = "";
        _virtualGameData.Clear();
        try
        {
            if (string.IsNullOrEmpty(path))
            {
                string rootDir = AppPaths.PackageRoot();
                path = Path.GetFullPath(Path.Combine(rootDir, "game_data", "programs.json"));
            }

            if (!ProgramLoader.Exists(path))
            {
                LastError = PathRedactor.Redact($"programs.json not found at: {path}");
                GD.PrintErr($"[VmController] {LastError}");
                return false;
            }

            ModRuntimeData? modData = null;
            Dictionary<string, int>? baseMapIds = null;
            string prevProfileHash;
            lock (ModCacheTransitionLock)
            {
                prevProfileHash = !string.IsNullOrEmpty(_lastAppliedScriptProfileHash)
                    ? _lastAppliedScriptProfileHash
                    : ProgramLoader.ActiveModProfileHash;
            }
            if (ModVfs != null && ModVfs.HasActiveScriptOverrides)
            {
                baseMapIds = ProgramLoader.GetBaseMapIdsByFileName(path);
                modData = WolfDataLoader.LoadFromModVfs(ModVfs, ModCacheDir, baseMapIds);
                if (!string.IsNullOrEmpty(prevProfileHash)
                    && !string.Equals(prevProfileHash, modData.ProfileHash, StringComparison.Ordinal))
                {
                    ProgramLoader.ClearCache();
                    MapTileData.ClearCache();
                }
                ProgramLoader.SetModOverlay(modData.ToProgramOverlay());
                MapTileData.SetModOverlay(modData.ToTileOverlay());
                lock (ModCacheTransitionLock) _lastAppliedScriptProfileHash = modData.ProfileHash;
                Vm.LenientUnknownOpcode = AllowLenientModOpcodes;
                GD.Print($"[VmController] Applied Mod binary overlay profile={modData.ProfileHash} ce={modData.CommonEvents?.Count ?? 0} maps={modData.Maps.Count}.");
            }
            else
            {
                ProgramLoader.ClearModOverlay();
                MapTileData.ClearModOverlay();
                if (!string.IsNullOrEmpty(prevProfileHash))
                {
                    // Drop caches when unloading a script Mod back to vanilla so no Mod-era state lingers.
                    ProgramLoader.ClearCache();
                    MapTileData.ClearCache();
                }
                lock (ModCacheTransitionLock) _lastAppliedScriptProfileHash = "";
                Vm.LenientUnknownOpcode = false;
            }

            Vm.Programs.Clear();
            string resolvedFullPath = Path.GetFullPath(path);
            string dataDir = Path.GetDirectoryName(resolvedFullPath) ?? ".";
            string projectRoot = AppPaths.PackageRoot();
            string basicDir = Path.GetFullPath(Path.Combine(projectRoot, "work", "all", "BasicData"));
            string databasePath = Path.Combine(dataDir, "database.json");

            Task<Dictionary<int, Program>>? preloadedProgramsTask = null;
            Task<GameDatabase?>? preloadedDbTask = null;
            if (modData == null
                && _bootPreloadProgramsTask != null
                && string.Equals(_bootPreloadProgramsPath, resolvedFullPath,
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            {
                preloadedProgramsTask = _bootPreloadProgramsTask;
                preloadedDbTask = _bootPreloadDatabaseTask;
            }
            if (preloadedProgramsTask == null && _bootPreloadProgramsTask != null)
            {
                Task<Dictionary<int, Program>> abandonedProg = _bootPreloadProgramsTask;
                _ = abandonedProg.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            }
            if (preloadedDbTask == null && _bootPreloadDatabaseTask != null)
            {
                Task<GameDatabase?> abandonedDb = _bootPreloadDatabaseTask;
                _ = abandonedDb.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            }
            _bootPreloadProgramsPath = "";
            _bootPreloadProgramsTask = null;
            _bootPreloadDatabaseTask = null;

            // When not already kicked off before AssetDB init, overlap database and programs loads.
            Task<GameDatabase?> dbTask = preloadedDbTask ?? Task.Run(() => GameDatabase.Load(databasePath, basicDir));
            Dictionary<int, Program> programs = preloadedProgramsTask != null
                ? preloadedProgramsTask.GetAwaiter().GetResult()
                : (modData == null
                    ? ProgramLoader.PreloadCommonEventsForBoot(path)
                    : ProgramLoader.LoadCommonEvents(path));
            foreach (var prog in programs.Values)
            {
                Vm.RegisterProgram(prog);
            }
            GD.Print($"[VmController] Loaded {programs.Count} common event programs.");

            DatabaseStore = dbTask.GetAwaiter().GetResult();
            if (DatabaseStore == null)
            {
                LastError = PathRedactor.Redact($"缺失或无法解析游戏数据库 database.json: {databasePath}");
                Vm.Programs.Clear();
                _virtualGameData.Clear();
                RollbackModOverlayOnLoadFailure();
                Vm.LenientUnknownOpcode = false;
                GD.PrintErr($"[VmController] {LastError}");
                return false;
            }
            if (modData != null && modData.HasDatabaseOverrides)
            {
                DatabaseStore.ApplyModOverrides(modData);
                GD.Print($"[VmController] Applied Mod database overrides (profile={modData.ProfileHash}).");
            }
            GD.Print($"[VmController] Loaded database from {PathRedactor.Redact(DatabaseStore.SourcePath)}.");
            List<string>? modMapFiles = null;
            if (modData != null && modData.Maps.Count > 0)
            {
                modMapFiles = new List<string>(modData.Maps.Count);
                foreach (WolfParsedMap m in modData.Maps)
                    modMapFiles.Add(m.File);
            }
            if (baseMapIds != null)
            {
                _virtualGameData.RegisterLoadedProgramsCore(programs.Count > 0, baseMapIds.Keys, modMapFiles);
            }
            else
            {
                _virtualGameData.RegisterLoadedPrograms(path, programs.Count > 0, modMapFiles);
            }
            if (modData != null && baseMapIds != null && IsFullScriptOverride(modData, baseMapIds))
            {
                ProgramLoader.ClearCache();
            }
            _virtualGameData.RegisterLoadedDatabase(DatabaseStore);
            return true;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            string safeMsg = PathRedactor.Redact(ex.Message);
            string safePath = PathRedactor.Redact(path ?? "");
            LastError = $"游戏数据文件缺失: {safeMsg}";
            Vm.Programs.Clear();
            DatabaseStore = null;
            _virtualGameData.Clear();
            RollbackModOverlayOnLoadFailure();
            Vm.LenientUnknownOpcode = false;
            GD.PrintErr($"[VmController] Missing data while loading programs from '{safePath}': {safeMsg}");
            return false;
        }
        catch (Exception ex) when (ex is InvalidDataException or System.Text.Json.JsonException
                                   or FormatException or OverflowException or ArgumentException or NotSupportedException or InvalidOperationException)
        {
            string safeMsg = PathRedactor.Redact(ex.Message);
            string safePath = PathRedactor.Redact(path ?? "");
            LastError = $"游戏数据或 Mod 格式畸形: {safeMsg}";
            Vm.Programs.Clear();
            DatabaseStore = null;
            _virtualGameData.Clear();
            RollbackModOverlayOnLoadFailure();
            Vm.LenientUnknownOpcode = false;
            GD.PrintErr($"[VmController] Malformed data/Mod while loading programs from '{safePath}': {safeMsg}");
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            string safeMsg = PathRedactor.Redact(ex.Message);
            string safePath = PathRedactor.Redact(path ?? "");
            LastError = $"读取游戏数据失败: {safeMsg}";
            Vm.Programs.Clear();
            DatabaseStore = null;
            _virtualGameData.Clear();
            RollbackModOverlayOnLoadFailure();
            Vm.LenientUnknownOpcode = false;
            GD.PrintErr($"[VmController] I/O failure loading programs from '{safePath}': {safeMsg}");
            return false;
        }
    }

    private static void RollbackModOverlayOnLoadFailure()
    {
        ProgramLoader.ClearModOverlay();
        MapTileData.ClearModOverlay();
        lock (ModCacheTransitionLock) _lastAppliedScriptProfileHash = "";
    }

    private static bool IsFullScriptOverride(ModRuntimeData modData, IReadOnlyDictionary<string, int> baseMapIds)
    {
        if (modData.CommonEvents == null || modData.CommonEvents.Count == 0)
            return false;
        if (baseMapIds.Count == 0)
            return true;
        if (modData.Maps.Count < baseMapIds.Count)
            return false;

        var overriddenIds = new HashSet<int>();
        var overriddenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (WolfParsedMap m in modData.Maps)
        {
            overriddenIds.Add(m.Id);
            string leaf = Path.GetFileName(m.File.Replace('\\', '/'));
            if (!string.IsNullOrEmpty(leaf))
                overriddenFiles.Add(leaf);
        }

        foreach (var kv in baseMapIds)
        {
            if (!overriddenIds.Contains(kv.Value) && !overriddenFiles.Contains(kv.Key))
                return false;
        }
        return true;
    }

    public Instance? StartCommonEvent(int eventId)
    {
        var inst = Vm.CreateInstance(eventId);
        if (inst == null)
        {
            GD.PrintErr($"[VmController] Common Event {eventId} could not start");
            return null;
        }
        GD.Print($"[VmController] Started Common Event {eventId} (Instance {inst.Id})");
        return inst;
    }

    public bool StartEventAt(int eventId, int pc)
    {
        var inst = Vm.CreateInstance(eventId);
        if (inst == null)
        {
            GD.PrintErr($"[VmController] Common Event {eventId} could not start at pc {pc}");
            return false;
        }
        if (pc < 0 || pc >= inst.Program.Len)
        {
            Vm.StopInstance(inst.Id);
            GD.PrintErr($"[VmController] Common Event {eventId} pc {pc} out of range (len {inst.Program.Len})");
            return false;
        }
        inst.Pc = pc;
        inst.Wait.Clear();
        return true;
    }

    private MapRuntime? _map;

    /// <summary>Active map runtime: pages start on their own each frame (map_runtime.rs start_pending).</summary>
    public MapRuntime? Map
    {
        get => _map;
        set
        {
            if (_map != value) InvalidateBridgedPictureCache();
            _map = value;
        }
    }

    /// <summary>One-shot action-key press for the current frame (map_runtime.rs try_trigger).</summary>
    public bool ActionKeyRequested { get; set; }
    public int LeaderX { get; set; }
    public int LeaderY { get; set; }
    public int LeaderFacing { get; set; } = 2;
    public int TriggeredPages { get; private set; }

    public void StepFrame()
    {
        _insideStepFrame = true;
        _pictureStateFrameCache.Clear();
        if (!_hasPictureStateSnapshot) ResetSnapshotPolls();
        try
        {
            if (Map != null && ActionKeyRequested)
            {
                var candidates = Map.TriggerCandidates(true, false, LeaderX, LeaderY, LeaderFacing);
                foreach (var candidate in candidates)
                {
                    if (Map.StartTriggerPage(candidate.State.Def.Id, candidate.Page, Vm))
                    {
                        TriggeredPages++;
                        break;
                    }
                }
            }
            ActionKeyRequested = false;

            Vm.StepFrame();
            if (!Vm.ReturnToTitleRequested && !Vm.EndGameRequested)
            {
                Map?.StartPending(Vm);
                TickDelayedPictures();
            }
            _wheelDelta = 0;
        }
        finally
        {
            _insideStepFrame = false;
            InvalidatePictureStateCache();
        }
    }

    public void StepFrames(int count)
    {
        for (int i = 0; i < count; i++)
        {
            StepFrame();
        }
    }

    ChoiceReply? IVmSession.PendingChoiceReply => _pendingChoiceReply;

    void IVmSession.RestoreChoiceReply(int index, string[] choices)
    {
        // Keep labels for another snapshot without emitting a second selection signal.
        _currentChoices = choices;
        _pendingChoiceReply = ChoiceReply.Select(index);
    }

    public void SelectChoice(int index)
    {
        ChoiceAllowsCancel = true;
        _pendingChoiceReply = ChoiceReply.Select(index);
        _isWaitingChoice = false;
        EmitSignal(SignalName.ChoiceSelected, index);
    }

    public void CancelChoice()
    {
        ChoiceAllowsCancel = true;
        _pendingChoiceReply = ChoiceReply.Cancel;
        _isWaitingChoice = false;
    }

    public void DismissMessage()
    {
        _messageDismissed = true;
        _isWaitingMessage = false;
    }

    public void ResetDialogueState()
    {
        _pendingChoiceReply = null;
        ChoiceAllowsCancel = true;
        MessageKeptForChoice = false;
        _isWaitingChoice = false;
        _isWaitingMessage = false;
        _messageDismissed = true;
        _currentChoices = Array.Empty<string>();
    }

    /// <summary>Reopen the saved dialogue window without replaying the opcode that produced it.</summary>
    public void RestoreDialogue(string? message, string[] choices, bool allowCancel = true)
    {
        _pendingChoiceReply = null;
        ChoiceAllowsCancel = allowCancel;
        MessageKeptForChoice = choices.Length > 0 && !string.IsNullOrEmpty(message);
        if (!string.IsNullOrEmpty(message))
        {
            _messageDismissed = MessageKeptForChoice;
            EmitSignal(SignalName.MessageRequested, message, -1);
        }
        if (choices.Length > 0)
        {
            _currentChoices = choices;
            _isWaitingChoice = true;
            _isWaitingMessage = false;
            EmitSignal(SignalName.ChoicesRequested, choices);
        }
        else
        {
            _isWaitingChoice = false;
            _isWaitingMessage = !string.IsNullOrEmpty(message);
        }
    }

    public int GetVar(int varId) => Vm.Vars.Get(varId);
    public void SetVar(int varId, int value) => Vm.Vars.Set(varId, value);

    /// <summary>Live instance self slot, falling back to the persisted common-self bank.</summary>
    public int GetEventSelf(int eventId, int slot)
    {
        foreach (var inst in Vm.Instances)
        {
            if (inst.EventId == eventId) return inst.Self.Get(slot);
        }
        if (Vm.CommonSelf.TryGetValue(eventId, out SelfVars? bank)) return bank.Get(slot);
        return -1;
    }

    /// <summary>Common-event argument cself[argIndex] stored at Magic.SelfArgBase + argIndex.</summary>
    public int GetCommonEventSelf(int eventId, int argIndex)
    {
        if (argIndex < 0) return -1;
        return GetEventSelf(eventId, Magic.SelfArgBase + argIndex);
    }

    /// <summary>All live instance self slots for an event (test telemetry: stage28/29 coexist).</summary>
    public int[] GetEventSelfAll(int eventId, int slot)
    {
        var values = new List<int>();
        foreach (var inst in Vm.Instances)
        {
            if (inst.EventId == eventId) values.Add(inst.Self.Get(slot));
        }
        return values.ToArray();
    }

    public int GetSys(int sysId) => Vm.Vars.GetSys(sysId);
    public void SetSys(int sysId, int value) => Vm.Vars.SetSys(sysId, value);
    public string GetStrVar(int varId) => Vm.Vars.GetStr(varId);
    public void SetStrVar(int varId, string value) => Vm.Vars.SetStr(varId, value);

    private bool HasWaitingInstance(WaitStateKind kind)
    {
        var instances = Vm.Instances;
        for (int i = 0; i < instances.Count; i++)
        {
            if (instances[i].Wait.Kind == kind) return true;
        }
        return false;
    }

    public bool IsWaitingForChoice()
    {
        if (!HasWaitingInstance(WaitStateKind.Choice))
        {
            _isWaitingChoice = false;
            _pendingChoiceReply = null;
            _currentChoices = Array.Empty<string>();
            if (!HasWaitingInstance(WaitStateKind.Message))
            {
                MessageKeptForChoice = false;
            }
            return false;
        }
        return _isWaitingChoice;
    }

    public bool IsWaitingForMessage()
    {
        if (!HasWaitingInstance(WaitStateKind.Message))
        {
            _isWaitingMessage = false;
            _messageDismissed = true;
            if (!HasWaitingInstance(WaitStateKind.Choice))
            {
                MessageKeptForChoice = false;
            }
            return false;
        }
        return _isWaitingMessage;
    }
    public bool IsWaitingForKeyInput() => HasWaitingInstance(WaitStateKind.KeyInput);
    public bool IsRunning() => Vm.Instances.Count > 0;

    /// <summary>True while any non-parallel coroutine is executing or waiting on input/dialogue/choice.</summary>
    public bool IsForegroundBusy() => Vm.ForegroundBusy();

    /// <summary>Start the run-condition-2 helpers once, like Game::new_game (H scene fixtures).</summary>
    public void PrimeAutoEvents()
    {
        _autoEvents ??= AutoEvents.FromPrograms(Vm.Programs.Values);
        _autoEvents.PrimeLatched(Vm);
    }

    /// <summary>Advance the auto-event latch once per frame; no-op until PrimeAutoEvents runs.</summary>
    public void SyncAutoEvents()
    {
        _autoEvents?.Sync(Vm);
    }

    public bool HasEvent(int eventId) => Vm.HasEvent(eventId);

    /// <summary>True while a common-event instance is live (excludes map events with matching ids).</summary>
    public bool HasCommonEvent(int eventId) => Vm.HasCommonEvent(eventId);

    public string[] GetCurrentChoices() => _currentChoices;

    /// <summary>True once the core met an unhandled opcode. Presentation must stop the
    /// clock and must never overwrite a save slot while this holds.</summary>
    public bool StrictMode
    {
        get => Vm.StrictMode;
        set => Vm.StrictMode = value;
    }

    public bool Faulted => Vm.Faulted;

    public string FaultReason => PathRedactor.Redact(Vm.FaultReason ?? "");

    /// <summary>Windowed play opts into the live event RNG; headless fixtures stay fixed.</summary>
    public void SetEventSeed(uint eventSeed) => Vm.Rng.SetEventSeed(eventSeed);

    public void ApplyInputPermission(uint raw) => Vm.ApplyInputPermission(raw);
    public uint BasicMoveDeny => Vm.BasicMoveDeny;
    public bool DeviceDeny => Vm.DeviceDeny;

    /// End every running script; GDScript cannot reach the EventVm property (Vm).
    public void StopAll()
    {
        Vm.StopAll();
        ResetDialogueState();
        ClearBridgedPictures();
        _reservedEvents.Clear();
    }
    public void ResetDiagnostics() => Vm.ResetDiagnostics();

    /// <summary>A rebuilt session must not inherit the previous run's overlays, variables,
    /// input policy, or UI/picture state.</summary>
    public void ResetSessionState()
    {
        Vm.StopAll();
        Vm.ResetDiagnostics();
        Vm.CommonSelf.Clear();
        _autoEvents = null;
        Map = null;
        ActionKeyRequested = false;
        TriggeredPages = 0;
        LeaderX = 0;
        LeaderY = 0;
        LeaderFacing = 2;
        Vm.Vars.Clear();
        Vm.ResetInputPermissions();
        DatabaseStore?.ClearOverlays();
    // Returning to title drops pending 211 reservations; a rebuilt session must not fire them.
        _reservedEvents.Clear();
        _pendingChoiceReply = null;
        ChoiceAllowsCancel = true;
        MessageKeptForChoice = false;
        _isWaitingChoice = false;
        _isWaitingMessage = false;
        _messageDismissed = true;
        _currentChoices = Array.Empty<string>();
        ClearBridgedPictures();
        _pictureStateCacheHasPointer = false;
        Vm.ReturnToTitleRequested = false;
        Vm.EndGameRequested = false;
        _packedHeldMask = 0;
        _packedCgInputBlocked = false;
        _packedModalReleaseGuard = false;
        _packedScriptedInput = false;
        _packedInputEvalActive = false;
        ResetPointer();
    }

    public void ApplySavedCells(IReadOnlyList<LegacySaveImporter.DatabaseCell> cells)
    {
        DatabaseStore?.ApplySavedCells(cells);
    }

    public void ApplySavedTextCells(IReadOnlyList<LegacySaveImporter.DatabaseTextCell> cells)
    {
        DatabaseStore?.ApplySavedTextCells(cells);
    }

    public void ApplySavedRowCounts(IReadOnlyDictionary<int, int> rowCounts)
    {
        DatabaseStore?.ApplySavedRowCounts(rowCounts);
    }

    public SavedDbOverlays? SnapshotDbOverlays() => DatabaseStore?.SnapshotOverlays();

    public void RestoreDbOverlays(SavedDbOverlays? overlays) => DatabaseStore?.RestoreOverlays(overlays);

    public DbValue? ReadDatabaseWithOverlay(DbOp op, SavedDbOverlays? overlays) =>
        DatabaseStore?.ReadWithOverlay(op, overlays);

    public DbValue? ReadDatabaseWithOverlayIndex(DbOp op, GameDatabase.OverlayIndex? index) =>
        DatabaseStore?.ReadWithOverlayIndex(op, index);

    /// Start a common event by id. The real starter returns Instance, a project type that
    /// GDScript cannot marshal, so the presentation layer gets a bool.
    public bool StartEvent(int eventId) => StartCommonEvent(eventId) != null;

    /// <summary>Directory holding runtime saves and thumbnail JPGs for GET_FILE_EXIST.</summary>
    public string SaveDirectory { get; set; } = "";

    /// <summary>Optional active media.pak reader for mobile GET_FILE_EXIST probes.</summary>
    public MediaPakReader? MediaPak { get; set; }

    private ModVfs? _modVfs;

    /// <summary>Optional active Mod virtual filesystem for Mod text/file/dir probes.</summary>
    public ModVfs? ModVfs
    {
        get => _modVfs;
        set
        {
            InvalidateBridgedPictureCache();
            _modVfs = value;
        }
    }

    /// <summary>Optional unpacked asset root (e.g., work/all) for base game file/dir probes.</summary>
    public string AssetRoot { get; set; } = "";

    public void SetMediaPak(MediaPakReader? pak) => MediaPak = pak;

    public void SetModVfs(ModVfsBridge? bridge)
    {
        ModVfs? next = bridge?.Inner;
        string prevHash;
        lock (ModCacheTransitionLock)
        {
            prevHash = ModVfs is { HasActiveScriptOverrides: true } prev
                ? prev.ScriptProfileHash
                : (!string.IsNullOrEmpty(ProgramLoader.ActiveModProfileHash)
                    ? ProgramLoader.ActiveModProfileHash
                    : _lastAppliedScriptProfileHash);
        }
        string nextHash = next is { HasActiveScriptOverrides: true }
            ? next.ScriptProfileHash
            : "";
        ModVfs = next;
        if (!string.IsNullOrEmpty(prevHash) && !string.Equals(prevHash, nextHash, StringComparison.Ordinal))
        {
            ProgramLoader.ClearModOverlay();
            MapTileData.ClearModOverlay();
            ProgramLoader.ClearCache();
            MapTileData.ClearCache();
            lock (ModCacheTransitionLock) _lastAppliedScriptProfileHash = "";
        }
    }

    public void SetAssetRoot(string root) => AssetRoot = root ?? "";

    public bool LenientUnknownOpcode
    {
        get => Vm.LenientUnknownOpcode;
        set => Vm.LenientUnknownOpcode = value;
    }

    public void SetLenientUnknownOpcode(bool enabled) => Vm.LenientUnknownOpcode = enabled;

    public void TrimManagedMemory(bool aggressive = false)
    {
        MediaPak?.TrimBufferPool();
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

    public int PendingReserveCount => _reservedEvents.Count;

    /// <summary>exec.rs frame tail: at most one reservation per frame, only while no
    /// non-parallel instance is running or blocked.</summary>
    public void StartReservedEvent()
    {
        if (_reservedEvents.Count == 0) return;
        if (Vm.ForegroundBusy()) return;
        var next = _reservedEvents.Dequeue();
        var inst = Vm.StartEventWithArgs(next.EventId, next.Args, next.Strings);
        if (inst == null)
        {
            GD.PushError($"211 Reserve: event {next.EventId} is not in programs.json");
        }
    }
}
