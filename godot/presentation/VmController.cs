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

    public string LastError { get; private set; } = "";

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

    /// <summary>Active map runtime: pages start on their own each frame (map_runtime.rs start_pending).</summary>
    public MapRuntime? Map { get; set; }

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
            _pictureStateFrameCache.Clear();
        }
    }

    public void StepFrames(int count)
    {
        for (int i = 0; i < count; i++)
        {
            StepFrame();
        }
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

    public void Wait(uint frames)
    {
    }

    public void ShowMessage(string text, int? face)
    {
        ShowMessage(text, face, false);
    }

    public void ShowMessage(string text, int? face, bool keepOpen)
    {
        MessageKeptForChoice = keepOpen;
        _messageDismissed = keepOpen;
        _isWaitingMessage = !keepOpen;
        EmitSignal(SignalName.MessageRequested, text, face ?? -1);
    }

    /// <summary>GDScript-facing bridge: nullable overloads are not part of the method table.</summary>
    public void ShowMessageForChoice(string text, int face) => ShowMessage(text, face, true);

    public bool MessageDismissed() => _messageDismissed;

    public void CloseMessage()
    {
        MessageKeptForChoice = false;
        EmitSignal(SignalName.MessageClosed);
    }

    public void ShowChoices(string[] options)
    {
        ShowChoices(options, true);
    }

    public void ShowChoices(string[] options, bool allowCancel)
    {
        _currentChoices = options;
        ChoiceAllowsCancel = allowCancel;
        _isWaitingChoice = true;
        _pendingChoiceReply = null;
        EmitSignal(SignalName.ChoicesRequested, options);
    }

    public ChoiceReply? ChoiceMade()
    {
        var reply = _pendingChoiceReply;
        if (reply != null)
        {
            _pendingChoiceReply = null;
            return reply;
        }
        return null;
    }

    // Common-event routing stays in EventVm; presentation hooks are forwarded below.
    public void CommonEventCall(int target, int[] args, string[] strings)
    {
        // CE264 passes the speaker name just before opcode 101; forward only for the nameplate.
        if (target == WolfIds.SpeakerNameplate)
        {
            int windowId = args.Length > 0 ? args[0] : 0;
            int posMode = args.Length > 1 ? args[1] : 2002;
            int faceId = args.Length > 2 ? args[2] : 0;
            string speaker = strings.Length > 0 ? (strings[0] ?? "") : "";
            string windowName = strings.Length > 1 ? (strings[1] ?? "") : "";
            EmitSignal(SignalName.MessageOptionsChanged, windowId, posMode, faceId, speaker, windowName);
            EmitSignal(SignalName.SpeakerChanged, speaker);
        }
    }

    /// <summary>Test hook: stop emitting the signal while still tracking picture state.</summary>
    public bool EmitPictureSignals { get; set; } = true;

    private const int PicJsonBuilderInitialCapacity = 4096;
    private const int PicJsonBuilderMaxCapacity = 64 * 1024;
    private const int MaxPictureQueueSize = 4096;
    private const int MaxDelayedPictures = MaxPictureQueueSize;
    private const int MaxPictureSpanExpand = 256;
    private const int PictureUnchanged = -1000000;

    private struct DelayedPictureEntry
    {
        public int Slot;
        public PictureCmd Cmd;
        public int Remaining;

        public DelayedPictureEntry(int slot, PictureCmd cmd, int remaining)
        {
            Slot = slot;
            Cmd = cmd;
            Remaining = remaining;
        }
    }

    private readonly System.Collections.Generic.List<PictureCmd> _pictureQueue = new();
    private readonly List<DelayedPictureEntry> _delayedPictures = new();
    private readonly System.Text.StringBuilder _picJsonSb = new(PicJsonBuilderInitialCapacity);
    private readonly List<int> _pictureKeysToRemove = new();
    private int _pictureQueueCompactThreshold = MaxPictureQueueSize;

    // Per-step PictureState cache keyed by (number << 8) | field; active only inside StepFrame()
    // and invalidated whenever a picture/effect/transition/pointer mutation occurs.
    private readonly Dictionary<long, int> _pictureStateFrameCache = new();
    private bool _insideStepFrame;
    private float _pictureStateCachePointerX;
    private float _pictureStateCachePointerY;
    private bool _pictureStateCacheHasPointer;

    /// <summary>Queue JSON picture commands; disable only for tests on the frozen signal.</summary>
    public bool QueuePictureSignals { get; set; } = true;

    /// <summary>Test hook: drain queued pictures into track-only state instead of drawing Controls.</summary>
    public bool TrackPicturesOnly { get; set; }

    public bool HasQueuedPictures() => _pictureQueue.Count > 0;

    public bool HasQueuedPictureForSlot(int slot)
    {
        int count = _pictureQueue.Count;
        for (int i = 0; i < count; i++)
        {
            PictureCmd cmd = _pictureQueue[i];
            if (cmd.HasSpan && TryGetSpanRange(cmd, out int lo, out int hi))
            {
                if (slot >= lo && slot <= hi) return true;
            }
            else if (cmd.Number == slot)
            {
                return true;
            }
        }
        return false;
    }

    public bool HasQueuedPictureInRange(int lo, int hi)
    {
        int count = _pictureQueue.Count;
        if (count == 0) return false;
        int minSlot = Math.Min(lo, hi);
        int maxSlot = Math.Max(lo, hi);
        for (int i = 0; i < count; i++)
        {
            PictureCmd cmd = _pictureQueue[i];
            if (cmd.HasSpan && TryGetSpanRange(cmd, out int spanLo, out int spanHi))
            {
                if (spanLo <= maxSlot && spanHi >= minSlot) return true;
            }
            else if (cmd.Number >= minSlot && cmd.Number <= maxSlot)
            {
                return true;
            }
        }
        return false;
    }

    public void InvalidatePictureStateCache()
    {
        _pictureStateFrameCache.Clear();
    }

    private void InvalidatePictureStateCacheForCommand(PictureCmd cmd)
    {
        if (_pictureStateFrameCache.Count == 0) return;
        if (cmd.HasSpan)
        {
            _pictureStateFrameCache.Clear();
            return;
        }
        long baseKey = (long)cmd.Number << 8;
        _pictureStateFrameCache.Remove(baseKey | 0L);
        _pictureStateFrameCache.Remove(baseKey | 1L);
        _pictureStateFrameCache.Remove(baseKey | 2L);
        _pictureStateFrameCache.Remove(baseKey | 3L);
        _pictureStateFrameCache.Remove(baseKey | 4L);
        _pictureStateFrameCache.Remove(baseKey | 5L);
        _pictureStateFrameCache.Remove(baseKey | 8L);
        _pictureStateFrameCache.Remove(baseKey | 9L);
        _pictureStateFrameCache.Remove(baseKey | 10L);
    }

    /// <summary>Drain queued picture commands as flat packed typed arrays (zero JSON churn).</summary>
    public Godot.Collections.Dictionary TakePicturesPacked()
    {
        int count = _pictureQueue.Count;
        if (count == 0)
            return new Godot.Collections.Dictionary();

        int totalArgs = 0;
        int totalAnim = 0;
        for (int i = 0; i < count; i++)
        {
            PictureCmd cmd = _pictureQueue[i];
            if (cmd.Args != null) totalArgs += cmd.Args.Length;
            if (cmd.Animate != null) totalAnim += cmd.Animate.Length;
        }

        var meta = new int[count * 7];
        var files = new string[count];
        var texts = new string[count];
        var argsOffsets = new int[count + 1];
        var argsFlat = totalArgs > 0 ? new int[totalArgs] : Array.Empty<int>();
        var animOffsets = new int[count + 1];
        var animFlat = totalAnim > 0 ? new int[totalAnim] : Array.Empty<int>();

        int argWrite = 0;
        int animWrite = 0;
        for (int i = 0; i < count; i++)
        {
            PictureCmd cmd = _pictureQueue[i];
            int m = i * 7;
            meta[m] = cmd.Number;
            meta[m + 1] = (int)cmd.Action;
            meta[m + 2] = cmd.Anchor;
            meta[m + 3] = cmd.Kind;
            meta[m + 4] = cmd.ScaleMode;
            meta[m + 5] = cmd.BlendMode;
            meta[m + 6] = (cmd.KeepShift ? 1 : 0) | (cmd.Relative ? 2 : 0) | (cmd.HasSpan ? 4 : 0);
            files[i] = cmd.File ?? string.Empty;
            texts[i] = cmd.Text ?? string.Empty;

            argsOffsets[i] = argWrite;
            if (cmd.Args is { Length: > 0 } args)
            {
                Array.Copy(args, 0, argsFlat, argWrite, args.Length);
                argWrite += args.Length;
            }

            animOffsets[i] = animWrite;
            if (cmd.Animate is { Length: > 0 } anim)
            {
                Array.Copy(anim, 0, animFlat, animWrite, anim.Length);
                animWrite += anim.Length;
            }
        }
        argsOffsets[count] = argWrite;
        animOffsets[count] = animWrite;

        _pictureQueue.Clear();
        _pictureQueueCompactThreshold = MaxPictureQueueSize;

        return new Godot.Collections.Dictionary
        {
            ["count"] = count,
            ["meta"] = meta,
            ["files"] = files,
            ["texts"] = texts,
            ["args_offsets"] = argsOffsets,
            ["args_flat"] = argsFlat,
            ["anim_offsets"] = animOffsets,
            ["anim_flat"] = animFlat,
        };
    }

    /// <summary>Drain queued picture commands as a JSON array (avoids managed Variant containers).</summary>
    public string TakePicturesJson()
    {
        if (_pictureQueue.Count == 0)
            return string.Empty;
        var sb = _picJsonSb;
        sb.Clear();
        sb.Append('[');
        for (int i = 0; i < _pictureQueue.Count; i++)
        {
            var cmd = _pictureQueue[i];
            if (i > 0) sb.Append(',');
            sb.Append("{\"number\":").Append(cmd.Number);
            sb.Append(",\"action\":").Append((int)cmd.Action);
            sb.Append(",\"file\":");
            AppendJsonString(sb, cmd.File);
            sb.Append(",\"text\":");
            AppendJsonString(sb, cmd.Text);
            sb.Append(",\"args\":[");
            var args = cmd.Args;
            if (args != null)
            {
                for (int k = 0; k < args.Length; k++)
                {
                    if (k > 0) sb.Append(',');
                    sb.Append(args[k]);
                }
            }
            sb.Append("],\"anchor\":").Append(cmd.Anchor);
            sb.Append(",\"kind\":").Append(cmd.Kind);
            sb.Append(",\"scale_mode\":").Append(cmd.ScaleMode);
            sb.Append(",\"blend\":").Append(cmd.BlendMode);
            sb.Append(",\"keep_shift\":").Append(cmd.KeepShift ? "true" : "false");
            sb.Append(",\"relative\":").Append(cmd.Relative ? "true" : "false");
            sb.Append(",\"has_span\":").Append(cmd.HasSpan ? "true" : "false");
            sb.Append(",\"animate\":[");
            var animate = cmd.Animate;
            if (animate != null)
            {
                for (int k = 0; k < animate.Length; k++)
                {
                    if (k > 0) sb.Append(',');
                    sb.Append(animate[k]);
                }
            }
            sb.Append("]}");
        }
        sb.Append(']');
        _pictureQueue.Clear();
        _pictureQueueCompactThreshold = MaxPictureQueueSize;
        string json = sb.ToString();
        sb.Clear();
        if (sb.Capacity > PicJsonBuilderMaxCapacity)
        {
            sb.Capacity = PicJsonBuilderInitialCapacity;
        }
        return json;
    }

    private static void AppendJsonString(System.Text.StringBuilder sb, string? value)
    {
        if (value == null) { sb.Append("\"\""); return; }
        sb.Append('"');
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (char.IsHighSurrogate(c))
            {
                if (i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]))
                {
                    sb.Append(c);
                    sb.Append(value[++i]);
                }
                else
                {
                    sb.Append('\uFFFD');
                }
                continue;
            }
            if (char.IsLowSurrogate(c))
            {
                sb.Append('\uFFFD');
                continue;
            }
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4"));
                    else sb.Append(c);
                    break;
            }
        }
        sb.Append('"');
    }

    public void Picture(PictureCmd cmd)
    {
        _lastPictureAnchor = cmd.Anchor;
        _lastPictureKind = cmd.Kind;
        InvalidatePictureStateCacheForCommand(cmd);
        int delay = GetPictureDelay(cmd);
        if (cmd.Action != PictureAction.DelayReset && delay > 0)
        {
            EnqueueDelayedPicture(cmd, delay);
        }
        else
        {
            ApplyPictureImmediate(cmd, cancelPendingOnErase: true);
        }
        if (!EmitPictureSignals)
            return;
        if (QueuePictureSignals)
        {
            _pictureQueue.Add(cmd);
            if (_pictureQueue.Count >= _pictureQueueCompactThreshold)
            {
                CompactPictureQueue();
                if (_pictureQueue.Count >= _pictureQueueCompactThreshold)
                {
                    RebuildPictureQueueFromAuthoritativeState();
                }
            }
            return;
        }
        EmitSignal(SignalName.PictureRequested, cmd.Number, (int)cmd.Action,
            cmd.File ?? string.Empty, cmd.Text ?? string.Empty,
            cmd.Args ?? System.Array.Empty<int>());
    }

    private void ApplyPictureImmediate(PictureCmd cmd, bool cancelPendingOnErase)
    {
        switch (cmd.Action)
        {
            case PictureAction.Draw:
            case PictureAction.Set:
                if (TryGetSpanRange(cmd, out int drawLo, out int drawHi))
                {
                    if ((long)drawHi - drawLo <= MaxPictureSpanExpand)
                    {
                        for (long n = drawLo; n <= drawHi; n++)
                        {
                            int slot = (int)n;
                            _pictures[slot] = ClonePictureForSlot(cmd, slot, overrideDelay: 0, clearRelative: true);
                        }
                    }
                    else
                    {
                        _pictureKeysToRemove.Clear();
                        bool sawPrimary = false;
                        foreach (int key in _pictures.Keys)
                        {
                            if (key >= drawLo && key <= drawHi)
                            {
                                _pictureKeysToRemove.Add(key);
                                if (key == cmd.Number) sawPrimary = true;
                            }
                        }
                        if (!sawPrimary) _pictureKeysToRemove.Add(cmd.Number);
                        for (int i = 0; i < _pictureKeysToRemove.Count; i++)
                        {
                            int slot = _pictureKeysToRemove[i];
                            _pictures[slot] = ClonePictureForSlot(cmd, slot, overrideDelay: 0, clearRelative: true);
                        }
                        _pictureKeysToRemove.Clear();
                    }
                }
                else
                {
                    _pictures[cmd.Number] = (GetPictureDelay(cmd) > 0 || cmd.HasSpan)
                        ? ClonePictureForSlot(cmd, cmd.Number, overrideDelay: 0, clearRelative: true)
                        : cmd;
                }
                break;
            case PictureAction.Move:
                if (TryGetSpanRange(cmd, out int moveLo, out int moveHi))
                {
                    _pictureKeysToRemove.Clear();
                    foreach (int key in _pictures.Keys)
                    {
                        if (key >= moveLo && key <= moveHi) _pictureKeysToRemove.Add(key);
                    }
                    for (int i = 0; i < _pictureKeysToRemove.Count; i++)
                    {
                        int slot = _pictureKeysToRemove[i];
                        _pictures[slot] = MergeMoveIntoPicture(_pictures[slot], cmd, slot);
                    }
                    _pictureKeysToRemove.Clear();
                }
                else if (_pictures.TryGetValue(cmd.Number, out PictureCmd? existing))
                {
                    _pictures[cmd.Number] = MergeMoveIntoPicture(existing, cmd, cmd.Number);
                }
                break;
            case PictureAction.Erase:
                if (TryGetSpanRange(cmd, out int eraseLo, out int eraseHi))
                {
                    if (cancelPendingOnErase)
                    {
                        CancelDelayedPictures(eraseLo, eraseHi);
                    }
                    if ((long)eraseHi - eraseLo <= MaxPictureSpanExpand)
                    {
                        for (long n = eraseLo; n <= eraseHi; n++) _pictures.Remove((int)n);
                    }
                    else
                    {
                        _pictureKeysToRemove.Clear();
                        foreach (int key in _pictures.Keys)
                        {
                            if (key >= eraseLo && key <= eraseHi) _pictureKeysToRemove.Add(key);
                        }
                        for (int i = 0; i < _pictureKeysToRemove.Count; i++)
                        {
                            _pictures.Remove(_pictureKeysToRemove[i]);
                        }
                        _pictureKeysToRemove.Clear();
                    }
                }
                else
                {
                    if (cancelPendingOnErase)
                    {
                        CancelDelayedPictures(cmd.Number, cmd.Number);
                    }
                    _pictures.Remove(cmd.Number);
                }
                break;
            case PictureAction.DelayReset:
                // Wire 3 cancels pending delayed commands without mutating visible slots.
                if (TryGetSpanRange(cmd, out int resetLo, out int resetHi))
                {
                    CancelDelayedPictures(resetLo, resetHi);
                }
                else
                {
                    CancelDelayedPictures(cmd.Number, cmd.Number);
                }
                break;
        }
    }

    private void EnqueueDelayedPicture(PictureCmd cmd, int delay)
    {
        // Match PictureDelayQueue: the command's frame runs before tick, so Delay=N fires on the N-th next tick.
        int remaining = delay < int.MaxValue ? delay + 1 : int.MaxValue;
        if (TryGetSpanRange(cmd, out int lo, out int hi))
        {
            if ((long)hi - lo <= MaxPictureSpanExpand)
            {
                for (long n = lo; n <= hi; n++)
                {
                    int slot = (int)n;
                    AppendDelayedPicture(new DelayedPictureEntry(
                        slot,
                        ClonePictureForSlot(cmd, slot, overrideDelay: delay),
                        remaining));
                }
                return;
            }
            _pictureKeysToRemove.Clear();
            foreach (int key in _pictures.Keys)
            {
                if (key >= lo && key <= hi) _pictureKeysToRemove.Add(key);
            }
            int existingDelayedCount = _delayedPictures.Count;
            for (int i = 0; i < existingDelayedCount; i++)
            {
                int slot = _delayedPictures[i].Slot;
                if (slot >= lo && slot <= hi) _pictureKeysToRemove.Add(slot);
            }
            if (cmd.Action is PictureAction.Draw or PictureAction.Set && cmd.Number >= lo && cmd.Number <= hi)
            {
                _pictureKeysToRemove.Add(cmd.Number);
            }
            _pictureKeysToRemove.Sort();
            int prevSlot = 0;
            for (int i = 0; i < _pictureKeysToRemove.Count; i++)
            {
                int slot = _pictureKeysToRemove[i];
                if (i > 0 && slot == prevSlot) continue;
                prevSlot = slot;
                AppendDelayedPicture(new DelayedPictureEntry(
                    slot,
                    ClonePictureForSlot(cmd, slot, overrideDelay: delay),
                    remaining));
            }
            _pictureKeysToRemove.Clear();
            return;
        }

        AppendDelayedPicture(new DelayedPictureEntry(cmd.Number, cmd, remaining));
    }

    private void AppendDelayedPicture(DelayedPictureEntry entry)
    {
        if (_delayedPictures.Count >= MaxDelayedPictures)
        {
            int dropCount = MaxDelayedPictures / 4;
            GD.PushWarning(
                $"[VmController] delayed picture queue reached {MaxDelayedPictures} entries; dropping oldest {dropCount} entries.");
            _delayedPictures.RemoveRange(0, dropCount);
        }
        _delayedPictures.Add(entry);
    }

    private void CancelDelayedPictures(int lo, int hi)
    {
        if (_delayedPictures.Count == 0) return;
        int write = 0;
        for (int i = 0; i < _delayedPictures.Count; i++)
        {
            DelayedPictureEntry entry = _delayedPictures[i];
            if (entry.Slot >= lo && entry.Slot <= hi)
                continue;
            _delayedPictures[write++] = entry;
        }
        if (write < _delayedPictures.Count)
        {
            _delayedPictures.RemoveRange(write, _delayedPictures.Count - write);
        }
    }

    private void TickDelayedPictures()
    {
        if (_delayedPictures.Count == 0) return;
        int write = 0;
        for (int i = 0; i < _delayedPictures.Count; i++)
        {
            DelayedPictureEntry entry = _delayedPictures[i];
            entry.Remaining--;
            if (entry.Remaining <= 0)
            {
                // A delayed Erase firing on schedule must not cancel later delayed commands queued behind it.
                ApplyPictureImmediate(entry.Cmd, cancelPendingOnErase: false);
            }
            else
            {
                _delayedPictures[write++] = entry;
            }
        }
        if (write < _delayedPictures.Count)
        {
            _delayedPictures.RemoveRange(write, _delayedPictures.Count - write);
        }
    }

    private static PictureCmd ClonePictureForSlot(
        PictureCmd cmd,
        int slot,
        int? overrideDelay = null,
        bool clearRelative = false,
        bool forceDrawIfMove = false)
    {
        int[] args = cmd.Args ?? Array.Empty<int>();
        if (overrideDelay.HasValue)
        {
            int delayIndex = cmd.Action == PictureAction.Erase ? 1 : 11;
            if (args.Length > delayIndex && args[delayIndex] != overrideDelay.Value)
            {
                args = (int[])args.Clone();
                args[delayIndex] = overrideDelay.Value;
            }
        }
        int[] animate = cmd.Animate ?? Array.Empty<int>();
        if (overrideDelay.HasValue && cmd.Action is PictureAction.Draw or PictureAction.Move
            && animate.Length > 0 && animate[0] != overrideDelay.Value)
        {
            animate = (int[])animate.Clone();
            animate[0] = overrideDelay.Value;
        }
        return new PictureCmd
        {
            Number = slot,
            Kind = cmd.Kind,
            Action = (forceDrawIfMove && cmd.Action == PictureAction.Move) ? PictureAction.Draw : cmd.Action,
            File = cmd.File,
            Text = cmd.Text,
            Args = args,
            Anchor = cmd.Anchor,
            Animate = animate,
            ScaleMode = cmd.ScaleMode,
            BlendMode = cmd.BlendMode,
            KeepShift = cmd.KeepShift,
            Relative = clearRelative ? false : cmd.Relative,
            HasSpan = false,
        };
    }

    private static int GetPictureDelay(PictureCmd cmd)
    {
        int[]? args = cmd.Args;
        if (args == null) return 0;
        if (cmd.Action is PictureAction.Draw or PictureAction.Move)
            return args.Length > 11 ? Math.Max(0, args[11]) : 0;
        if (cmd.Action == PictureAction.Erase)
            return args.Length > 1 ? Math.Max(0, args[1]) : 0;
        return 0;
    }

    private static bool IsImmediateZeroFadeErase(PictureCmd cmd)
    {
        if (cmd.Action != PictureAction.Erase || GetPictureDelay(cmd) > 0) return false;
        int fade = cmd.Args is { Length: > 0 } ? cmd.Args[0] : 0;
        return fade <= 0;
    }

    private static bool IsImmediateFullOverwriteDraw(PictureCmd cmd)
    {
        if (cmd.Action is not (PictureAction.Draw or PictureAction.Set)) return false;
        if (cmd.HasSpan || cmd.Relative || cmd.KeepShift) return false;
        return GetPictureDelay(cmd) == 0;
    }

    private static bool TryGetSpanRange(PictureCmd cmd, out int lo, out int hi)
    {
        lo = cmd.Number;
        hi = cmd.Number;
        if (!cmd.HasSpan || cmd.Args == null) return false;
        int? endpoint = cmd.Action switch
        {
            PictureAction.Draw or PictureAction.Set or PictureAction.Move => cmd.Args.Length > 12 ? cmd.Args[12] : null,
            PictureAction.Erase => cmd.Args.Length > 3 ? cmd.Args[3] : null,
            PictureAction.DelayReset => cmd.Args.Length > 0 ? cmd.Args[0] : null,
            _ => null,
        };
        if (!endpoint.HasValue) return false;
        lo = Math.Min(cmd.Number, endpoint.Value);
        hi = Math.Max(cmd.Number, endpoint.Value);
        return true;
    }

    private static bool IsCoveredByRange(List<(int Lo, int Hi)> ranges, int slot)
    {
        for (int i = 0; i < ranges.Count; i++)
        {
            if (slot >= ranges[i].Lo && slot <= ranges[i].Hi)
                return true;
        }
        return false;
    }

    private static bool IsSpanCoveredByRanges(List<(int Lo, int Hi)> ranges, int lo, int hi)
    {
        for (int i = 0; i < ranges.Count; i++)
        {
            if (lo >= ranges[i].Lo && hi <= ranges[i].Hi)
                return true;
        }
        return false;
    }

    private static PictureCmd MergeMoveIntoPicture(PictureCmd prev, PictureCmd move, int slot)
    {
        int[] prevArgs = prev.Args ?? Array.Empty<int>();
        int[] moveArgs = move.Args ?? Array.Empty<int>();
        int len = Math.Max(prevArgs.Length, moveArgs.Length);
        int[] mergedArgs = len == 0 ? Array.Empty<int>() : new int[len];
        for (int i = 0; i < prevArgs.Length; i++)
        {
            mergedArgs[i] = prevArgs[i];
        }
        for (int i = 0; i < moveArgs.Length; i++)
        {
            // Keep original grid/window dimensions in args[1..2] and pattern in args[3] when unchanged.
            if (i == 1 || i == 2)
            {
                if (i >= prevArgs.Length) mergedArgs[i] = moveArgs[i];
                continue;
            }
            if (i == 3 && prevArgs.Length > 3 && (moveArgs[i] == 0 || moveArgs[i] == PictureUnchanged))
            {
                continue;
            }
            if (moveArgs[i] == PictureUnchanged)
            {
                continue;
            }
            if (move.Relative && (i == 5 || i == 6) && i < prevArgs.Length)
            {
                mergedArgs[i] = prevArgs[i] + moveArgs[i];
            }
            else
            {
                mergedArgs[i] = moveArgs[i];
            }
        }
        if (mergedArgs.Length > 11 && mergedArgs[11] > 0)
        {
            mergedArgs[11] = 0;
        }
        return new PictureCmd
        {
            Number = slot,
            Kind = prev.Kind,
            Action = PictureAction.Draw,
            File = !string.IsNullOrEmpty(move.File) ? move.File : prev.File,
            Text = !string.IsNullOrEmpty(move.Text) ? move.Text : prev.Text,
            Args = mergedArgs,
            Anchor = move.Anchor != 0 ? move.Anchor : prev.Anchor,
            Animate = move.Animate is { Length: > 0 } ? move.Animate : prev.Animate,
            ScaleMode = move.ScaleMode != 0 ? move.ScaleMode : prev.ScaleMode,
            BlendMode = move.BlendMode != 15 ? (byte)(move.BlendMode & 0x0F) : prev.BlendMode,
            KeepShift = move.KeepShift,
            Relative = false,
            HasSpan = false,
        };
    }

    // Coalesce zero-delay per-slot commands while preserving delayed ordering and Move dependencies.
    private void CompactPictureQueue()
    {
        int count = _pictureQueue.Count;
        if (count <= 1) return;

        var keep = new bool[count];
        var overwrittenImmediateSlots = new HashSet<int>();
        var erasedSlots = new HashSet<int>();
        var delayResetSlots = new HashSet<int>();
        var erasedSpans = new List<(int Lo, int Hi)>();
        var delayResetSpans = new List<(int Lo, int Hi)>();

        for (int i = count - 1; i >= 0; i--)
        {
            PictureCmd cmd = _pictureQueue[i];
            int delay = GetPictureDelay(cmd);

            if (cmd.HasSpan)
            {
                bool hasRange = TryGetSpanRange(cmd, out int lo, out int hi);
                if (hasRange && IsSpanCoveredByRanges(erasedSpans, lo, hi))
                {
                    continue;
                }
                if (hasRange && (delay > 0 || cmd.Action == PictureAction.DelayReset)
                    && IsSpanCoveredByRanges(delayResetSpans, lo, hi))
                {
                    continue;
                }
                keep[i] = true;
                if (hasRange)
                {
                    if (IsImmediateZeroFadeErase(cmd))
                    {
                        erasedSpans.Add((lo, hi));
                        delayResetSpans.Add((lo, hi));
                    }
                    else if (cmd.Action == PictureAction.DelayReset || (cmd.Action == PictureAction.Erase && delay == 0))
                    {
                        delayResetSpans.Add((lo, hi));
                    }
                }
                continue;
            }

            int slot = cmd.Number;
            if (erasedSlots.Contains(slot) || IsCoveredByRange(erasedSpans, slot))
            {
                continue;
            }
            if (delay > 0)
            {
                if (delayResetSlots.Contains(slot) || IsCoveredByRange(delayResetSpans, slot))
                {
                    continue;
                }
                keep[i] = true;
                continue;
            }
            if (cmd.Action == PictureAction.DelayReset)
            {
                if (delayResetSlots.Contains(slot) || IsCoveredByRange(delayResetSpans, slot))
                {
                    continue;
                }
                keep[i] = true;
                delayResetSlots.Add(slot);
                continue;
            }

            if (cmd.Action == PictureAction.Erase)
            {
        // Keep zero-delay Erase even if a later Draw overwrites the slot, unless a later
        // Erase/DelayReset already cancels pre-frame delayed commands for that slot.
                bool delayAlreadyReset = delayResetSlots.Contains(slot) || IsCoveredByRange(delayResetSpans, slot);
                if (overwrittenImmediateSlots.Contains(slot) && delayAlreadyReset)
                {
                    continue;
                }
                keep[i] = true;
                delayResetSlots.Add(slot);
                if (IsImmediateZeroFadeErase(cmd))
                {
                    erasedSlots.Add(slot);
                    overwrittenImmediateSlots.Add(slot);
                }
                continue;
            }

            if (overwrittenImmediateSlots.Contains(slot))
            {
                continue;
            }

            keep[i] = true;
            if (IsImmediateFullOverwriteDraw(cmd))
            {
                overwrittenImmediateSlots.Add(slot);
            }
        }

        int write = 0;
        for (int i = 0; i < count; i++)
        {
            if (keep[i])
            {
                _pictureQueue[write++] = _pictureQueue[i];
            }
        }
        if (write < count)
        {
            _pictureQueue.RemoveRange(write, count - write);
        }
    }

    // Rebuild as full-stage Erase plus live snapshots and delayed commands so PictureStage
    // converges to authoritative C# state instead of dropping head commands.
    private void RebuildPictureQueueFromAuthoritativeState()
    {
        GD.PushWarning(
            $"[VmController] picture queue reached {_pictureQueue.Count} entries after compaction; rebuilding from {_pictures.Count} live picture(s) and {_delayedPictures.Count} pending delayed command(s).");
        _pictureQueue.Clear();
        _pictureQueue.Add(new PictureCmd
        {
            Number = int.MinValue,
            Action = PictureAction.Erase,
            Args = new[] { 0, 0, 0, int.MaxValue },
            HasSpan = true,
        });
        if (_pictures.Count > 0)
        {
            _pictureKeysToRemove.Clear();
            foreach (int key in _pictures.Keys)
            {
                _pictureKeysToRemove.Add(key);
            }
            _pictureKeysToRemove.Sort();
            for (int i = 0; i < _pictureKeysToRemove.Count; i++)
            {
                PictureCmd snap = _pictures[_pictureKeysToRemove[i]];
                if (GetPictureDelay(snap) > 0 || snap.HasSpan || snap.Action == PictureAction.Move || snap.Relative)
                {
                    snap = ClonePictureForSlot(snap, snap.Number, overrideDelay: 0, clearRelative: true, forceDrawIfMove: true);
                }
                _pictureQueue.Add(snap);
            }
            _pictureKeysToRemove.Clear();
        }
        for (int i = 0; i < _delayedPictures.Count; i++)
        {
            DelayedPictureEntry entry = _delayedPictures[i];
            int emitDelay = Math.Max(1, entry.Remaining - 1);
            _pictureQueue.Add(ClonePictureForSlot(entry.Cmd, entry.Slot, overrideDelay: emitDelay));
        }
        _pictureQueueCompactThreshold = Math.Max(MaxPictureQueueSize, _pictureQueue.Count + MaxPictureQueueSize / 2);
    }

    public void Sound(SoundCmd cmd)
    {
        _lastSoundLoopPoint = cmd.LoopPoint;
        _lastSoundTempo = cmd.Tempo;
        EmitSignal(SignalName.SoundRequested, (int)cmd.Channel, (int)cmd.Action, cmd.File, cmd.Volume, cmd.Frames);
    }

    public DbValue? Database(DbOp op)
    {
        var value = DatabaseStore?.Execute(op);
        if (op.Container == DbContainer.Data && op.DbType == 9)
        {
            BattleDataReads++;
            _hasBattleDataLast = true;
            _battleDataLastRow = op.DataId;
            _battleDataLastCol = op.ItemId;
            _battleDataLastDir = op.Direction;
            _battleDataLastValue = value;
            _battleDataLastCached = null;
        }
        return value;
    }

    /// <summary>Text for \cdb/\sdb/\udb escapes; read the store directly so display lookups
    /// do not look like script 250/251 in the trace.</summary>
    public string DbText(int kind, int dbType, int row, int column)
    {
        var value = DatabaseStore?.Read(new DbOp
        {
            Container = kind == 2 ? DbContainer.Data : kind == 1 ? DbContainer.Sys : DbContainer.CData,
            Direction = DbDirection.Read,
            DbType = dbType,
            DataId = row,
            ItemId = column
        });
        if (value == null) return "";
        return value.IsString ? value.Str : value.Num.ToString();
    }

    private bool _hasBattleDataLast;
    private int _battleDataLastRow;
    private int _battleDataLastCol;
    private DbDirection _battleDataLastDir;
    private DbValue? _battleDataLastValue;
    private string? _battleDataLastCached;

    public int BattleDataReads { get; private set; }

    public string BattleDataLast
    {
        get
        {
            if (!_hasBattleDataLast) return string.Empty;
            return _battleDataLastCached ??= "row=" + _battleDataLastRow + " col=" + _battleDataLastCol
                + " dir=" + _battleDataLastDir + " -> "
                + (_battleDataLastValue != null
                    ? (_battleDataLastValue.IsString ? "s:" + _battleDataLastValue.Str : _battleDataLastValue.Num.ToString())
                    : "null");
        }
    }

    public string DescribeBattleData()
    {
        var sb = new System.Text.StringBuilder();
        for (int c = 0; c < 7; c++)
        {
            var v = DatabaseStore?.Read(new DbOp { Container = DbContainer.Data, Direction = DbDirection.Read, DbType = 9, DataId = 0, ItemId = c, Flags = 0x1200 });
            if (c > 0) sb.Append(' ');
            sb.Append(c).Append('=');
            sb.Append(v != null ? (v.IsString ? v.Str : v.Num.ToString()) : "null");
        }
        return sb.ToString();
    }

    public string MapPath(int mapId) =>
        DatabaseStore?.ReadText(DbContainer.Sys, 0, mapId, 0) ?? "";

    /// <summary>Seeds battle fixture cells into <paramref name="store"/> for test harnesses only.</summary>
    internal static int SeedBattleDatabase(GameDatabase store, int partyCount = 1, int enemyCount = 1)
    {
        var cells = new List<LegacySaveImporter.DatabaseCell>
        {
            new() { Type = 18, Row = 4, Column = 0, Value = partyCount },
            new() { Type = 18, Row = 69, Column = 0, Value = enemyCount },
        };
        int[] commandSlots = [3, 4, 6, 7, 0, 0, 0, 0];
        for (int i = 0; i < commandSlots.Length; i++)
            cells.Add(new LegacySaveImporter.DatabaseCell { Type = 0, Row = 12, Column = 47 + i, Value = commandSlots[i] });
        int[] leaderStats = [100, 100, 50, 50, 20, 15, 10, 30, 30, 20, 10, 10];
        int[] leaderColumns = [20, 21, 22, 23, 24, 25, 26, 27, 28, 9, 10, 4];
        for (int i = 0; i < leaderStats.Length; i++)
            cells.Add(new LegacySaveImporter.DatabaseCell { Type = 0, Row = 12, Column = leaderColumns[i], Value = leaderStats[i] });
        cells.Add(new LegacySaveImporter.DatabaseCell { Type = 7, Row = 0, Column = 0, Value = 1 });
        cells.Add(new LegacySaveImporter.DatabaseCell { Type = 8, Row = 0, Column = 0, Value = 1 });
        cells.Add(new LegacySaveImporter.DatabaseCell { Type = 8, Row = 1, Column = 0, Value = 1 });
        cells.Add(new LegacySaveImporter.DatabaseCell { Type = 8, Row = 2, Column = 0, Value = 1 });

        string[] labels = ["蓄力", "防御", "强斩", "反击", "普通攻击", "普通攻击", "普通攻击", "普通攻击"];
        var textCells = new List<LegacySaveImporter.DatabaseTextCell>(labels.Length);
        for (int row = 0; row < labels.Length; row++)
            textCells.Add(new LegacySaveImporter.DatabaseTextCell { Type = 19, Row = row, Column = 0, Value = labels[row] });

        return store.ApplySavedCells(cells) + store.ApplySavedTextCells(textCells);
    }

    /// <summary>Battle data precondition; tests call this, the game never does.</summary>
    public int SeedBattle(int partyCount = 1, int enemyCount = 1) =>
        DatabaseStore == null ? 0 : SeedBattleDatabase(DatabaseStore, partyCount, enemyCount);

    public void Teleport(int target, int map, int x, int y, int options)
    {
        EmitSignal(SignalName.TeleportRequested, target, map, x, y, options);
    }

    public void Transition(int kind, int flags)
    {
        _pictureStateFrameCache.Clear();
        EmitSignal(SignalName.TransitionRequested, kind, flags);
    }

    /// <summary><see cref="GameSession"/> owns slot files, so 220/221/222 route through
    /// this hook instead of a second copy of the format.</summary>
    public Func<SaveOp, int?>? SaveLoadHandler { get; set; }

    /// <summary>220/221/222: null means the VM stores nothing back into a variable.</summary>
    public int? SaveLoad(SaveOp op) => SaveLoadHandler?.Invoke(op);

    /// <summary>151 ChangeColor: the argument is a palette index, so the colour layer maps it.</summary>
    public void ChangeColor(int color, int frames)
    {
        _pictureStateFrameCache.Clear();
        EmitSignal(SignalName.ColorChangeRequested, color, frames);
    }

    /// <summary>174 ReturnToTitle: the VM unwinds its instances; the view restarts the title.</summary>
    public void ReturnToTitle() => EmitSignal(SignalName.ReturnToTitleRequested);

    /// <summary>175 EndGame: the VM already cleared its instances, so the view only quits.</summary>
    public void EndGame() => EmitSignal(SignalName.EndGameRequested);

    /// <summary>Opcode 124: PictureStage owns real geometry and answers fields 8/9 even
    /// for absent pictures.</summary>
    public int? PictureState(int number, int field)
    {
        if (_pictureStateTarget == null || !GodotObject.IsInstanceValid(_pictureStateTarget)) return null;
        bool useCache = _insideStepFrame && (uint)field <= 0xFFu;
        long cacheKey = ((long)number << 8) | ((uint)field & 0xFFu);
        if (useCache)
        {
            if (!_pictureStateCacheHasPointer
                || _pictureStateCachePointerX != PointerX
                || _pictureStateCachePointerY != PointerY)
            {
                _pictureStateFrameCache.Clear();
                _pictureStateCachePointerX = PointerX;
                _pictureStateCachePointerY = PointerY;
                _pictureStateCacheHasPointer = true;
            }
            else if (_pictureStateFrameCache.TryGetValue(cacheKey, out int cached))
            {
                return cached == int.MinValue ? null : cached;
            }
        }
        try
        {
            Variant answer = _pictureStateTarget.Call(_pictureStateMethod, number, field, new Vector2(PointerX, PointerY));
            int? resolved = answer.VariantType == Variant.Type.Int ? answer.AsInt32() : null;
            if (useCache)
            {
                _pictureStateFrameCache[cacheKey] = resolved ?? int.MinValue;
            }
            return resolved;
        }
        catch (Exception ex)
        {
            GD.PushError($"[VmController] PictureState callback failed: {PathRedactor.Redact(ex.Message)}");
            return null;
        }
    }

    /// <summary>Opcode 124 0x1000/0x1200: target -2 is the party leader; positive targets
    /// address map events.</summary>
    public int? CharacterState(int target, int field)
    {
        const int tilePx = 16;
        if (target == -2)
        {
            return field switch
            {
                0 => LeaderX,
                1 => LeaderY,
                2 => LeaderX * 2,
                3 => LeaderY * 2,
                4 => 0,
                5 => LeaderFacing,
                6 or 8 => LeaderX * tilePx + tilePx / 2,
                7 or 9 => (LeaderY + 1) * tilePx,
                10 => -1,
                _ => null,
            };
        }
        if (target < 0) return null;
        var ev = Map?.Find(target);
        if (ev == null) return null;
        int direction = ev.Active is int page && page >= 0 && page < ev.Def.Pages.Count
            ? ev.Def.Pages[page].Direction
            : 2;
        return field switch
        {
            0 => ev.Def.X,
            1 => ev.Def.Y,
            2 => ev.Def.X * 2,
            3 => ev.Def.Y * 2,
            4 => 0,
            5 => direction,
            6 or 8 => ev.Def.X * tilePx + tilePx / 2,
            7 or 9 => (ev.Def.Y + 1) * tilePx,
            10 => ev.Def.Id,
            _ => null,
        };
    }

    /// <summary>Opcode 124 0x3000 tri-state: 0=up, 1=held, 2=went down this frame.
    /// Fields 7/8/9 are left/right/middle, each with a one-frame edge latch.</summary>
    public int? EngineState(int field)
    {
        bool firstPressObservation = field == 7 && _pointerPressFrame && !_pointerPressSeen;
        if (firstPressObservation) _pointerPressSeen = true;
        // Consume touch OK/Cancel pulses only after held (1) is observed so picture menus
        // polling EngineState(7/8) == 1 (CE245/CE251/CE310/CE346) see 2 -> 1 -> 0.
        if (field == 7 && _pointerPressed && !_pointerPressFrame) _okConsumedThisFrame = true;
        if (field == 8)
        {
            if (_rightPressFrame && !_rightPressSeen) _rightPressSeen = true;
            if (_rightPressed && !_rightPressFrame) _cancelConsumedThisFrame = true;
        }
        int? result = field switch
        {
            // game.rs 6898-6900: the static map id and BGM id are 0 and -1.
            0 => 0,
            1 => -1,
            7 => TriState(_pointerPressed, _pointerPressFrame),
            8 => TriState(_rightPressed, _rightPressFrame),
            9 => TriState(_middlePressed, _middlePressFrame),
            10 => _wheelDelta,
            11 => (int)_pointerDeltaX,
            12 => (int)_pointerDeltaY,
            20 => (int)PointerX,
            21 => (int)PointerY,
            // Unknown fields have no answer (game.rs returns None), so 124 must not
            // store a fabricated 0; field 18 in particular falls through to EventVm.
            _ => null,
        };
        if (firstPressObservation) EmitSignal(SignalName.PointerPressObserved);
        return result;
    }

    private static int TriState(bool held, bool pressedThisFrame) => pressedThisFrame ? 2 : (held ? 1 : 0);

    // Godot marshalling rejects Nullable<int>; int.MinValue is the bridge's "no answer" sentinel.
    public int PictureStateBridge(int number, int field) => PictureState(number, field) ?? int.MinValue;

    public int EngineStateBridge(int field) => EngineState(field) ?? int.MinValue;

    public int CharacterStateBridge(int target, int field) => CharacterState(target, field) ?? int.MinValue;

    /// <summary>Windowed play opts into the live event RNG; headless fixtures stay fixed.</summary>
    public void SetEventSeed(uint eventSeed) => Vm.Rng.SetEventSeed(eventSeed);

    public int KeyCode(uint mask) => KeyCodeAuto(mask, 0);

    /// <summary>Store target plus method name and call through Object.Call because a lambda
    /// held in a C# Callable loses its GDScript binding.</summary>
    public void SetPictureStateProvider(GodotObject target, StringName method)
    {
        _pictureStateTarget = target;
        _pictureStateMethod = method;
        _pictureStateFrameCache.Clear();
        _pictureStateCacheHasPointer = false;
    }

    public void ApplyInputPermission(uint raw) => Vm.ApplyInputPermission(raw);
    public uint BasicMoveDeny => Vm.BasicMoveDeny;
    public bool DeviceDeny => Vm.DeviceDeny;

    public void SetPointer(float x, float y)
    {
        PointerX = x;
        PointerY = y;
    }

    public void SetFrameWheel(int notch) => _wheelDelta = notch;

    public void SetPointerPressed(bool pressed)
    {
        if (pressed && !_pointerPressed) _pointerPressPending = true;
        _pointerPressed = pressed;
    }

    /// <summary>Set held without the one-frame "went down" edge so menus polling 124==1
    /// do not read a scripted click as 2.</summary>
    public void SetPointerHeld(bool held)
    {
        _pointerPressed = held;
        _pointerPressPending = false;
        _pointerPressFrame = false;
        _pointerPressSeen = false;
        _pointerPressTtl = 0;
    }

    public void SetPointerRightPressed(bool pressed)
    {
        if (pressed && !_rightPressed) _rightPressPending = true;
        _rightPressed = pressed;
    }

    public void SetPointerMiddlePressed(bool pressed)
    {
        if (pressed && !_middlePressed) _middlePressPending = true;
        _middlePressed = pressed;
    }

    public void ResetPointer()
    {
        PointerX = -1.0f;
        PointerY = -1.0f;
        _pointerPressed = false;
        _pointerPressPending = false;
        _pointerPressFrame = false;
        _pointerPressSeen = false;
        _pointerPressTtl = 0;
        _rightPressed = false;
        _rightPressPending = false;
        _rightPressFrame = false;
        _rightPressSeen = false;
        _rightPressTtl = 0;
        _okConsumedThisFrame = false;
        _cancelConsumedThisFrame = false;
        _wheelConsumedThisFrame = false;
        _middlePressed = false;
        _middlePressPending = false;
        _middlePressFrame = false;
        _prevPointerX = -1f;
        _prevPointerY = -1f;
        _pointerDeltaX = 0f;
        _pointerDeltaY = 0f;
        _wheelDelta = 0;
    }

    private readonly int[] _endFramePacked = new int[10];

    /// <summary>Packed frame input/clock update; wallSecond &lt; 0 leaves Sys82 unchanged.</summary>
    public void BeginFrameInputPacked(
        float pointerX,
        float pointerY,
        bool leftPressed,
        bool rightPressed,
        bool middlePressed,
        int wheelNotch,
        int wallSecond)
    {
        PointerX = pointerX;
        PointerY = pointerY;
        SetPointerPressed(leftPressed);
        SetPointerRightPressed(rightPressed);
        SetPointerMiddlePressed(middlePressed);
        _wheelDelta = wheelNotch;
        if (wallSecond >= 0)
        {
            Vm.Vars.SetSys(82, wallSecond);
        }
        BeginFrameInput();
    }

    /// <summary>Packed frame input/clock update plus folded opcode-123 key-eval state.</summary>
    public void BeginFrameInputWithKeyStatePacked(
        float pointerX,
        float pointerY,
        bool leftPressed,
        bool rightPressed,
        bool middlePressed,
        int wheelNotch,
        int wallSecond,
        uint heldMask,
        bool cgInputBlocked,
        bool modalReleaseGuard,
        bool scriptedInput)
    {
        BeginFrameInputPacked(pointerX, pointerY, leftPressed, rightPressed, middlePressed, wheelNotch, wallSecond);
        SyncPackedKeyState(heldMask, cgInputBlocked, modalReleaseGuard, scriptedInput);
    }

    public void SyncPackedKeyState(
        uint heldMask,
        bool cgInputBlocked,
        bool modalReleaseGuard,
        bool scriptedInput)
    {
        _packedHeldMask = heldMask;
        _packedCgInputBlocked = cgInputBlocked;
        _packedModalReleaseGuard = modalReleaseGuard;
        _packedScriptedInput = scriptedInput;
        _packedInputEvalActive = _packedInputEvalEnabled;
    }

    /// <summary>10-element buffer: [0]=Faulted, [1]=Ok, [2]=Cancel, [3]=Wheel,
    /// [4..6]=Sys100..102, [7]=Var357, [8]=HasSaveUi131, [9]=BasicAllDeny.</summary>
    public int[] EndFrameQueryPacked()
    {
        _endFramePacked[0] = Faulted ? 1 : 0;
        _endFramePacked[1] = ConsumeOkObserved() ? 1 : 0;
        _endFramePacked[2] = ConsumeCancelObserved() ? 1 : 0;
        _endFramePacked[3] = ConsumeWheelObserved() ? 1 : 0;
        _endFramePacked[4] = Vm.Vars.GetSys(100);
        _endFramePacked[5] = Vm.Vars.GetSys(101);
        _endFramePacked[6] = Vm.Vars.GetSys(102);
        _endFramePacked[7] = Vm.Vars.Get(357);
        _endFramePacked[8] = Vm.HasSaveUi131 ? 1 : 0;
        _endFramePacked[9] = unchecked((int)Vm.BasicAllDeny);
        return _endFramePacked;
    }

    public void BeginFrameInput()
    {
        _packedInputEvalActive = false;
        _okConsumedThisFrame = false;
        _cancelConsumedThisFrame = false;
        _wheelConsumedThisFrame = false;
        if (_pointerPressPending)
        {
            _pointerPressFrame = true;
            _pointerPressPending = false;
            _pointerPressSeen = false;
            _pointerPressTtl = 2;
        }
        else if (_pointerPressFrame && !_pointerPressSeen && _pointerPressTtl > 0 && _pointerPressed)
        {
            _pointerPressTtl--;
        }
        else
        {
            _pointerPressFrame = false;
            _pointerPressSeen = false;
            _pointerPressTtl = 0;
        }
        if (_rightPressPending)
        {
            _rightPressFrame = true;
            _rightPressPending = false;
            _rightPressSeen = false;
            _rightPressTtl = 2;
        }
        else if (_rightPressFrame && !_rightPressSeen && _rightPressTtl > 0 && _rightPressed)
        {
            _rightPressTtl--;
        }
        else
        {
            _rightPressFrame = false;
            _rightPressSeen = false;
            _rightPressTtl = 0;
        }
        _middlePressFrame = _middlePressPending;
        _middlePressPending = false;

        if (_prevPointerX < 0f || _prevPointerY < 0f)
        {
            _pointerDeltaX = 0f;
            _pointerDeltaY = 0f;
        }
        else
        {
            _pointerDeltaX = PointerX - _prevPointerX;
            _pointerDeltaY = PointerY - _prevPointerY;
        }
        _prevPointerX = PointerX;
        _prevPointerY = PointerY;
    }

    /// <summary>Scripted sessions answer every poll with the OK key (legacy title-path parity).</summary>
    public int ScriptedKeyCode => KeyCodes.CodeOk;

    /// <summary>Expose KeyCodes.EvaluatePoll because C# statics are invisible to GDScript.
    /// Evaluates basic input as well as mouse click, coordinate, and wheel device polls.</summary>
    public int KeyCodeForPoll(uint mask, uint held, uint autoKeys, int wheelNotch)
    {
        uint mouseButtons = (_pointerPressed ? KeyCodes.MouseLeft : 0u)
            | (_rightPressed ? KeyCodes.MouseRight : 0u)
            | (_middlePressed ? KeyCodes.MouseMiddle : 0u);
        int mouseX = PointerX >= 0f ? (int)PointerX : 0;
        int mouseY = PointerY >= 0f ? (int)PointerY : 0;
        int code = KeyCodes.EvaluatePoll(
            mask,
            held,
            autoKeys,
            mouseButtons,
            mouseX,
            mouseY,
            wheelNotch,
            out bool wheelConsumed);
        if (wheelConsumed)
        {
            _wheelConsumedThisFrame = true;
        }
        return code;
    }

    // Opcode 123 passes poll/auto-key bits; mask 771 means a signed wheel notch. Store
    // target+method so freed nodes or lambda bindings cannot dangle.
    private GodotObject? _keyStateTarget;
    private StringName _keyStateMethod = "";
    private bool _packedInputEvalEnabled;
    private bool _packedInputEvalActive;
    private uint _packedHeldMask;
    private bool _packedCgInputBlocked;
    private bool _packedModalReleaseGuard;
    private bool _packedScriptedInput;

    public void SetKeyStateProvider(GodotObject target, StringName method)
    {
        _keyStateTarget = target;
        _keyStateMethod = method;
        _packedInputEvalEnabled = false;
        _packedInputEvalActive = false;
    }

    public void SetPackedInputEvalEnabled(bool enabled)
    {
        _packedInputEvalEnabled = enabled;
        if (!enabled)
        {
            _packedInputEvalActive = false;
        }
    }

    private int EvaluatePackedKeyCode(uint mask, uint autoKeys)
    {
        if (_packedScriptedInput)
        {
            return ScriptedKeyCode;
        }
        int device = KeyCodes.DeviceOf(mask);
        if (_packedCgInputBlocked)
        {
            if (device != 0)
            {
                return 0;
            }
            return KeyCodeForPoll(mask, 0u, autoKeys, 0);
        }
        if (_packedModalReleaseGuard && device == KeyCodes.DeviceMouse && (mask & 0x0F) == 0)
        {
            return 0;
        }
        return KeyCodeForPoll(mask, _packedHeldMask, autoKeys, _wheelDelta);
    }

    public int KeyCodeAuto(uint mask, uint autoKeys)
    {
        int code = 0;
        if (_packedInputEvalEnabled && _packedInputEvalActive)
        {
            code = EvaluatePackedKeyCode(mask, autoKeys);
        }
        else
        {
            try
            {
                if (_keyStateTarget != null && GodotObject.IsInstanceValid(_keyStateTarget))
                {
                    Variant raw = _keyStateTarget.Call(_keyStateMethod, (long)mask, (long)autoKeys);
                    code = raw.VariantType == Variant.Type.Int ? raw.AsInt32() : 0;
                }
                else
                {
                    code = KeyCodeProvider?.Invoke(mask) ?? 0;
                }
            }
            catch (Exception ex)
            {
                GD.PushError($"[VmController] KeyCodeAuto callback failed: {PathRedactor.Redact(ex.Message)}");
                code = 0;
            }
        }
        int device = KeyCodes.DeviceOf(mask);
        if (device == KeyCodes.DeviceBasic)
        {
            if (code == KeyCodes.CodeOk) _okConsumedThisFrame = true;
            else if (code == KeyCodes.CodeCancel) _cancelConsumedThisFrame = true;
        }
        else if (device == KeyCodes.DeviceMouse && (mask & 0x0F) == 0)
        {
            if (code == KeyCodes.CodeMouseLeft) _okConsumedThisFrame = true;
            else if (code == KeyCodes.CodeMouseRight) _cancelConsumedThisFrame = true;
        }
        return code;
    }

    public bool ConsumeOkObserved()
    {
        bool seen = _okConsumedThisFrame;
        _okConsumedThisFrame = false;
        return seen;
    }

    public bool ConsumeCancelObserved()
    {
        bool seen = _cancelConsumedThisFrame;
        _cancelConsumedThisFrame = false;
        return seen;
    }

    public bool ConsumeWheelObserved()
    {
        bool seen = _wheelConsumedThisFrame;
        _wheelConsumedThisFrame = false;
        return seen;
    }

    /// End every running script; GDScript cannot reach the EventVm property (Vm).
    public void StopAll()
    {
        Vm.StopAll();
        ResetDialogueState();
        _pictures.Clear();
        _delayedPictures.Clear();
        _pictureQueue.Clear();
        _pictureQueueCompactThreshold = MaxPictureQueueSize;
        _pictureStateFrameCache.Clear();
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
        _pictures.Clear();
        _delayedPictures.Clear();
        _pictureQueue.Clear();
        _pictureQueueCompactThreshold = MaxPictureQueueSize;
        _pictureStateFrameCache.Clear();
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

    public void Effect(int kind, int duration, int[] args)
    {
        _pictureStateFrameCache.Clear();
        EmitSignal(SignalName.EffectRequested, kind, duration, args);
    }

    public void ProFeature(int kind, int milliseconds) => ProFeature(kind, milliseconds, "");

    public void ProFeature(int kind, int milliseconds, string path) =>
        EmitSignal(SignalName.ProFeatureRequested, kind, milliseconds, path ?? "");

    private string? _cachedPackageRoot;

    /// <summary>Directory holding runtime saves and thumbnail JPGs for GET_FILE_EXIST.</summary>
    public string SaveDirectory { get; set; } = "";

    /// <summary>Optional active media.pak reader for mobile GET_FILE_EXIST probes.</summary>
    public MediaPakReader? MediaPak { get; set; }

    /// <summary>Optional active Mod virtual filesystem for Mod text/file/dir probes.</summary>
    public ModVfs? ModVfs { get; set; }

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
        System.Runtime.GCSettings.LargeObjectHeapCompactionMode =
            System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
    }

    public bool FileExists(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        if (path.IndexOf('\r') >= 0 || path.IndexOf('\n') >= 0 || path.IndexOf('\0') >= 0) return false;
        string raw = path.Replace('\\', '/').Trim();
        if (raw.StartsWith('/') || raw.Contains(':')) return false;
        if (Path.IsPathRooted(raw)) return false;

        string[] parts = raw.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var segments = new List<string>(parts.Length);
        foreach (string part in parts)
        {
            if (part == ".") continue;
            if (part == "..") return false;
            segments.Add(part);
        }
        if (segments.Count == 0) return false;

        string relPath = Path.Combine(segments.ToArray());
        if (segments[0].Equals("save", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrEmpty(SaveDirectory))
        {
            if (segments.Count == 1)
                return Directory.Exists(SaveDirectory);
            string saveSubRel = Path.Combine(segments.GetRange(1, segments.Count - 1).ToArray());
            if (ExistsWithinRoot(SaveDirectory, saveSubRel, allowDirectory: true)) return true;
            if (ExistsWithinRoot(SaveDirectory, relPath, allowDirectory: true)) return true;
            if (segments.Count == 2 && ExistsInSaveDirectoryCaseInsensitive(SaveDirectory, segments[1])) return true;
        }

        if (ModVfs != null && ModVfs.FileOrDirExists(raw)) return true;

        bool hasDataPrefix = segments[0].Equals("data", StringComparison.OrdinalIgnoreCase);
        string[] strippedSegs = hasDataPrefix && segments.Count > 1
            ? segments.GetRange(1, segments.Count - 1).ToArray()
            : segments.ToArray();
        string logicalSlash = string.Join('/', strippedSegs);

        if (MediaPak != null && MediaPak.IsOpen && logicalSlash.Length > 0)
        {
            if (MediaPak.Has(logicalSlash) || MediaPak.HasDir(logicalSlash))
                return true;
        }

        if (_virtualGameData.Exists(raw))
            return true;

        if (!string.IsNullOrEmpty(AssetRoot) && strippedSegs.Length > 0)
        {
            if (ExistsSegmentsWithinRoot(AssetRoot, strippedSegs, allowDirectory: true))
                return true;
        }

        string pkgRoot = GetCachedPackageRoot();
        if (!string.IsNullOrEmpty(pkgRoot))
        {
            if (ExistsSegmentsWithinRoot(pkgRoot, segments.ToArray(), allowDirectory: true))
                return true;
            if (strippedSegs.Length > 0)
            {
                string workAll = Path.Combine(pkgRoot, "work", "all");
                if (Directory.Exists(workAll) && ExistsSegmentsWithinRoot(workAll, strippedSegs, allowDirectory: true))
                    return true;
            }
        }
        return false;
    }

    private const long MaxTextReadBytes = 2L * 1024L * 1024L;

    public string? ReadTextFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        for (int i = 0; i < path.Length; i++)
        {
            char c = path[i];
            if (c == '\r' || c == '\n' || c == '\0' || c < 0x20) return null;
        }

        string raw = path.Replace('\\', '/').Trim();
        if (raw.StartsWith('/') || raw.Contains(':') || Path.IsPathRooted(raw)) return null;
        string[] parts = raw.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var segments = new List<string>(parts.Length);
        foreach (string part in parts)
        {
            if (part == ".") continue;
            if (part == "..") return null;
            segments.Add(part);
        }
        if (segments.Count == 0) return null;

        bool hasDataPrefix = segments[0].Equals("data", StringComparison.OrdinalIgnoreCase);
        string[] strippedSegs = hasDataPrefix && segments.Count > 1
            ? segments.GetRange(1, segments.Count - 1).ToArray()
            : segments.ToArray();
        string logicalSlash = string.Join('/', strippedSegs);

        if (!IsAllowedTextReadExtension(strippedSegs)) return null;

        if (ModVfs != null)
        {
            string? fromMod = ModVfs.ReadTextFile(raw, MaxTextReadBytes);
            if (fromMod != null) return fromMod;
        }

        if (MediaPak != null && MediaPak.IsOpen && logicalSlash.Length > 0 && MediaPak.Has(logicalSlash))
        {
            byte[]? pakBytes = MediaPak.Read(logicalSlash);
            if (pakBytes != null && pakBytes.Length <= MaxTextReadBytes) return ModVfs.DecodeTextBytes(pakBytes);
        }

        if (!string.IsNullOrEmpty(AssetRoot) && strippedSegs.Length > 0)
        {
            string? resolved = ResolveFilePathWithinRoot(AssetRoot, strippedSegs);
            if (resolved != null) return ReadSmallTextFile(resolved);
        }

        string pkgRoot = GetCachedPackageRoot();
        if (!string.IsNullOrEmpty(pkgRoot))
        {
            if (IsAllowedPackageSubdirForTextRead(segments))
            {
                string? direct = ResolveFilePathWithinRoot(pkgRoot, segments.ToArray());
                if (direct != null) return ReadSmallTextFile(direct);
            }
            if (strippedSegs.Length > 0)
            {
                string workAll = Path.Combine(pkgRoot, "work", "all");
                if (Directory.Exists(workAll))
                {
                    string? inWorkAll = ResolveFilePathWithinRoot(workAll, strippedSegs);
                    if (inWorkAll != null) return ReadSmallTextFile(inWorkAll);
                }
            }
        }
        return null;
    }

    private static readonly HashSet<string> AllowedTextReadExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".ini", ".cfg", ".csv", ".tsv", ".lang", ".json",
    };

    private static readonly HashSet<string> AllowedPackageTextTopDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        "data", "game_data", "basicdata", "mapdata", "picture", "charachip", "mapchip",
        "systemfile", "dlc_data", "korean", "english", "chinese", "japanese", "text", "lang", "locale", "story",
    };

    private static bool IsAllowedTextReadExtension(string[] segments)
    {
        if (segments.Length == 0) return false;
        string ext = Path.GetExtension(segments[^1]);
        return !string.IsNullOrEmpty(ext) && AllowedTextReadExtensions.Contains(ext);
    }

    private static bool IsAllowedPackageSubdirForTextRead(List<string> segments)
    {
        return segments.Count >= 2 && AllowedPackageTextTopDirs.Contains(segments[0]);
    }

    private static string? ReadSmallTextFile(string filePath)
    {
        try
        {
            if ((File.GetAttributes(filePath) & FileAttributes.ReparsePoint) != 0)
                return null;
            using var fs = new FileStream(filePath, FileMode.Open, System.IO.FileAccess.Read, FileShare.Read);
            if (fs.Length > MaxTextReadBytes) return null;
            byte[] buf = new byte[(int)fs.Length];
            fs.ReadExactly(buf);
            return ModVfs.DecodeTextBytes(buf);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private string GetCachedPackageRoot()
    {
        if (_cachedPackageRoot != null)
            return _cachedPackageRoot;
        string root = AppPaths.PackageRoot();
        if (!string.IsNullOrEmpty(root))
            _cachedPackageRoot = root;
        return root;
    }

    private static bool ExistsInSaveDirectoryCaseInsensitive(string saveDir, string fileName)
    {
        if (string.IsNullOrEmpty(fileName) || !Directory.Exists(saveDir)) return false;
        try
        {
            string? jsonName = fileName.EndsWith(".sav", StringComparison.OrdinalIgnoreCase)
                ? Path.ChangeExtension(fileName, ".json")
                : null;
            string? jsonBakName = jsonName != null ? jsonName + ".bak" : null;

            string lowerFileName = fileName.ToLowerInvariant();
            if (!string.Equals(lowerFileName, fileName, StringComparison.Ordinal)
                && ExistsWithinRoot(saveDir, lowerFileName))
            {
                return true;
            }
            if (jsonName != null)
            {
                if (ExistsWithinRoot(saveDir, jsonName) || ExistsWithinRoot(saveDir, jsonBakName!))
                    return true;
                string lowerJson = jsonName.ToLowerInvariant();
                if (!string.Equals(lowerJson, jsonName, StringComparison.Ordinal)
                    && (ExistsWithinRoot(saveDir, lowerJson) || ExistsWithinRoot(saveDir, lowerJson + ".bak")))
                {
                    return true;
                }
            }

            if (OperatingSystem.IsWindows())
                return false;

            foreach (string existing in Directory.EnumerateFiles(saveDir))
            {
                string existingName = Path.GetFileName(existing);
                bool matched = string.Equals(existingName, fileName, StringComparison.OrdinalIgnoreCase)
                    || (jsonName != null && (string.Equals(existingName, jsonName, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(existingName, jsonBakName, StringComparison.OrdinalIgnoreCase)));
                if (!matched)
                    continue;
                if ((File.GetAttributes(existing) & FileAttributes.ReparsePoint) != 0)
                    continue;
                return true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
        return false;
    }

    private static bool HasReparsePointInChain(string fullRoot, string fullTarget)
    {
        string normRoot = fullRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        StringComparison cmp = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        string? cur = fullTarget.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        while (!string.IsNullOrEmpty(cur) && !string.Equals(cur, normRoot, cmp))
        {
            try
            {
                if (File.Exists(cur) || Directory.Exists(cur))
                {
                    if ((File.GetAttributes(cur) & FileAttributes.ReparsePoint) != 0)
                        return true;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                return true;
            }
            string? parent = Path.GetDirectoryName(cur);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, cur, cmp))
                break;
            cur = parent.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        return false;
    }

    private static bool ExistsWithinRoot(string rootDir, string relPath, bool allowDirectory = false)
    {
        try
        {
            string fullRoot = Path.GetFullPath(rootDir);
            string fullTarget = Path.GetFullPath(Path.Combine(fullRoot, relPath));
            string rootWithSep = fullRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            StringComparison cmp = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            if (!fullTarget.StartsWith(rootWithSep, cmp))
                return false;
            if (!(File.Exists(fullTarget) || (allowDirectory && Directory.Exists(fullTarget))))
                return false;
            return !HasReparsePointInChain(fullRoot, fullTarget);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static bool ExistsSegmentsWithinRoot(string rootDir, string[] segments, bool allowDirectory)
    {
        if (segments.Length == 0 || !Directory.Exists(rootDir)) return false;
        string relPath = Path.Combine(segments);
        if (ExistsWithinRoot(rootDir, relPath, allowDirectory)) return true;
        if (OperatingSystem.IsWindows()) return false;
        return ResolvePathCaseInsensitive(rootDir, segments, allowDirectory) != null;
    }

    private static string? ResolveFilePathWithinRoot(string rootDir, string[] segments)
    {
        if (segments.Length == 0 || !Directory.Exists(rootDir)) return null;
        try
        {
            string fullRoot = Path.GetFullPath(rootDir);
            string fullTarget = Path.GetFullPath(Path.Combine(fullRoot, Path.Combine(segments)));
            string rootWithSep = fullRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            StringComparison cmp = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            if (fullTarget.StartsWith(rootWithSep, cmp) && File.Exists(fullTarget) && !HasReparsePointInChain(fullRoot, fullTarget))
                return fullTarget;
            if (!OperatingSystem.IsWindows())
                return ResolvePathCaseInsensitive(fullRoot, segments, allowDirectory: false);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
        }
        return null;
    }

    private static string? ResolvePathCaseInsensitive(string fullRoot, string[] segments, bool allowDirectory)
    {
        string current = fullRoot;
        try
        {
            for (int i = 0; i < segments.Length; i++)
            {
                bool isLast = i == segments.Length - 1;
                string seg = segments[i];
                string direct = Path.Combine(current, seg);
                if (isLast)
                {
                    if ((File.Exists(direct) || (allowDirectory && Directory.Exists(direct)))
                        && !HasReparsePointInChain(fullRoot, direct))
                    {
                        return direct;
                    }
                    foreach (string cand in Directory.EnumerateFileSystemEntries(current))
                    {
                        if (!string.Equals(Path.GetFileName(cand), seg, StringComparison.OrdinalIgnoreCase))
                            continue;
                        if ((File.Exists(cand) || (allowDirectory && Directory.Exists(cand)))
                            && !HasReparsePointInChain(fullRoot, cand))
                        {
                            return cand;
                        }
                    }
                    return null;
                }
                if (Directory.Exists(direct))
                {
                    if ((File.GetAttributes(direct) & FileAttributes.ReparsePoint) != 0)
                        return null;
                    current = direct;
                    continue;
                }
                string? nextDir = null;
                foreach (string cand in Directory.EnumerateDirectories(current))
                {
                    if (string.Equals(Path.GetFileName(cand), seg, StringComparison.OrdinalIgnoreCase))
                    {
                        if ((File.GetAttributes(cand) & FileAttributes.ReparsePoint) != 0)
                            return null;
                        nextDir = cand;
                        break;
                    }
                }
                if (nextDir == null) return null;
                current = nextDir;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
        return null;
    }

    public void EventEntered(int eventId, bool isRoot) => EmitSignal(SignalName.ForegroundEventEntered, eventId, isRoot);

    public void Reserve(int target) => Reserve(target, Array.Empty<int>(), Array.Empty<string>());

    public int PendingReserveCount => _reservedEvents.Count;

    private const int MaxReservedEvents = 64;

    /// <summary>Opcode 211: queue one common event; the frame scheduler fires it when idle.</summary>
    public void Reserve(int target, int[] args, string[] strings)
    {
        if (_reservedEvents.Count >= MaxReservedEvents)
        {
            GD.PushError($"[VmController] 211 Reserve queue full ({MaxReservedEvents}), dropping event {target}");
            return;
        }
        _reservedEvents.Enqueue((target, args ?? Array.Empty<int>(), strings ?? Array.Empty<string>()));
    }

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

    public void Log(string message)
    {
        GD.Print($"[EventVm Log] {message}");
    }
}
