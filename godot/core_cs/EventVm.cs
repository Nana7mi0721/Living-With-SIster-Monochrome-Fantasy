using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;

namespace Lwsmf.Core;

public enum Signal
{
    None,
    Continue,
    Blocked,
    Finished,
    Call,
    ReturnToTitle,
    EndGame
}

/// <summary>Numeric writes through the VM must invalidate condition caches, including bulk restores.</summary>
public sealed class VmVariables
{
    private readonly EventVm _owner;
    private readonly Variables _values = new();
    private int[]? _borrowedGates;
    private int _borrowedLength;

    internal VmVariables(EventVm owner) => _owner = owner;

    internal Variables RawReadOnly => _values;
    internal bool HasBorrowedGates => _borrowedGates != null;

    public int Get(int index) => _values.Get(index);
    public int GetSys(int index) => _values.GetSys(index);

    public void Set(int index, int value)
    {
        if ((uint)index < WolfIds.VarPollMax && Get(index) != value) _owner.InvalidateAutoEvents();
        _values.Set(index, value);
    }

    public void SetSys(int index, int value)
    {
        if ((uint)index < Variables.MaxSlots && GetSys(index) != value) _owner.InvalidateAutoEvents();
        _values.SetSys(index, value);
    }

    public void Clear() => Restore(null, null, null, null);

    public void Restore(List<int>? nums, List<string>? strings, List<int>? sysNums, List<string>? sysStrings)
    {
        _owner.InvalidateAutoEvents();
        _values.Restore(nums, strings, sysNums, sysStrings);
    }

    public long TotalStringChars => _values.TotalStringChars;
    public string GetStr(int index) => _values.GetStr(index);
    public string GetSysStr(int index) => _values.GetSysStr(index);
    public void SetStr(int index, string value) => _values.SetStr(index, value);
    public void SetSysStr(int index, string value) => _values.SetSysStr(index, value);
    public List<int> SnapshotNums() => _values.SnapshotNums();
    public List<int> SnapshotSysNums() => _values.SnapshotSysNums();
    public List<string> SnapshotStrings() => _values.SnapshotStrings();
    public List<string> SnapshotSysStrings() => _values.SnapshotSysStrings();
    public ReadOnlySpan<int> NumsSpan => _values.NumsSpan;
    public ReadOnlySpan<int> SysNumsSpan => _values.SysNumsSpan;
    public ReadOnlySpan<string> StringsSpan => _values.StringsSpan;
    public ReadOnlySpan<string> SysStringsSpan => _values.SysStringsSpan;

    // Legacy consumers can retain and write through a Variables reference. Compare only
    // the fixed numeric gate bank in that case, without hashing or walking event headers.
    public static implicit operator Variables(VmVariables vars)
    {
        if (vars._borrowedGates == null)
        {
            vars._borrowedGates = new int[WolfIds.VarPollMax];
            vars.CheckBorrowedGates();
        }
        return vars._values;
    }

    internal void CheckBorrowedGates()
    {
        if (_borrowedGates == null) return;
        var nums = _values.NumsSpan;
        var gates = nums[..Math.Min(nums.Length, WolfIds.VarPollMax)];
        if (gates.SequenceEqual(_borrowedGates.AsSpan(0, _borrowedLength))) return;
        gates.CopyTo(_borrowedGates);
        _borrowedLength = gates.Length;
        _owner.InvalidateAutoEvents();
    }
}

/// <summary>Only the VM may change membership, since each coroutine owns a budgeted bank.</summary>
public sealed class VmInstances : IReadOnlyList<Instance>
{
    private readonly List<Instance> _items;
    internal VmInstances(List<Instance> items) => _items = items;
    public Instance this[int index] => _items[index];
    public int Count => _items.Count;
    public Instance? Find(Predicate<Instance> match) => _items.Find(match);
    public bool Exists(Predicate<Instance> match) => _items.Exists(match);
    public Instance[] ToArray() => _items.ToArray();
    public List<Instance>.Enumerator GetEnumerator() => _items.GetEnumerator();
    IEnumerator<Instance> IEnumerable<Instance>.GetEnumerator() => GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}

public sealed class CommonSelfBanks : IReadOnlyDictionary<int, SelfVars>
{
    private readonly Variables _budget;
    private readonly Dictionary<int, SelfVars> _banks = new();

    internal CommonSelfBanks(Variables budget) => _budget = budget;
    public int Count => _banks.Count;
    public IEnumerable<int> Keys => _banks.Keys;
    public IEnumerable<SelfVars> Values => _banks.Values;
    public bool ContainsKey(int id) => _banks.ContainsKey(id);
    public bool TryGetValue(int id, [MaybeNullWhen(false)] out SelfVars bank) => _banks.TryGetValue(id, out bank);
    public Dictionary<int, SelfVars>.Enumerator GetEnumerator() => _banks.GetEnumerator();
    IEnumerator<KeyValuePair<int, SelfVars>> IEnumerable<KeyValuePair<int, SelfVars>>.GetEnumerator() => GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public SelfVars this[int id]
    {
        get => _banks[id];
        set
        {
            if (_banks.TryGetValue(id, out var previous))
            {
                if (ReferenceEquals(value, previous)) return;
                previous.Detach();
            }
            var bank = value.IsAttached ? value.Clone() : value;
            bank.Attach(_budget);
            _banks[id] = bank;
        }
    }

    public bool Remove(int id)
    {
        if (!_banks.Remove(id, out var bank)) return false;
        bank.Detach();
        return true;
    }

    public void Clear()
    {
        foreach (var bank in _banks.Values) bank.Detach();
        _banks.Clear();
    }
}

public sealed partial class EventVm
{
    public VmVariables Vars { get; }
    public long TotalStringChars => Variables.MaxTotalStringChars - Vars.RawReadOnly.RemainingStringChars;
    private ulong _stateVersion;
    public ulong StateVersion
    {
        get
        {
            Vars.CheckBorrowedGates();
            return _stateVersion;
        }
    }
    internal void InvalidateAutoEvents() => _stateVersion++;
    public WolfRng Rng { get; } = WolfRng.FromEnvironment();
    private readonly List<Instance> _instances = new();
    public VmInstances Instances { get; }
    public ProgramDictionary Programs { get; } = new();
    public ulong Frame { get; private set; }
    public IHost Host { get; set; } = new NullHost();
    /// <summary>Persistent CSelf bank per common event (exec.rs common_self).</summary>
    public CommonSelfBanks CommonSelf { get; }
    public const int MaxInstances = 4096;
    public int UnhandledOpcodeCount { get; private set; }
    public int RejectedSpawnCount { get; private set; }
    public bool StrictMode { get; set; }
    /// <summary>Active script Mods may opt into skipping decorative unknown opcodes;
    /// vanilla runs must keep this false.</summary>
    public bool LenientUnknownOpcode { get; set; }
    /// <summary>Call depth ceiling; a deeper 210/300 call is dropped (exec.rs spawn_child).</summary>
    public const int MaxCallDepth = 64;
    /// <summary>Latest unimplemented-opcode error, also the save-blocking fault reason.</summary>
    public string? FaultReason { get; private set; }
    public bool Faulted => FaultReason != null;
    /// <summary>When true, opcode 123 with bit 0x80 suspends the coroutine until an accepted key is pressed.</summary>
    public bool BlockOnKeyWait { get; set; }
    /// <summary>When true, 600xxx common-event call targets resolve relative to the caller (raw - 600100).</summary>
    public bool RelativeCommonCalls { get; set; }
    /// <summary>When true, parents woken by a zero-wait 210 child finish resume in the same frame.</summary>
    public bool ResumeOnChildReturn { get; set; }
    /// <summary>Optional guard queried before stepping a parallel instance at Pc == 0.</summary>
    public Func<Instance, bool>? CanStepParallelInstance { get; set; }
    /// <summary>Optional hook returning true to skip a 210 CallCommonEvent invocation.</summary>
    public Func<Instance, int, bool>? ShouldSkipCall { get; set; }
    /// <summary>Optional hook invoked when a child/common coroutine finishes and is reaped.</summary>
    public Action<Instance>? OnInstanceFinished { get; set; }
    /// <summary>Transition sub-phase reported alongside TransitionRequested (0=store, 1=freeze, 2=fadeout).</summary>
    public int TransitionPhase { get; private set; }
    /// <summary>Auto-input mask requested by opcode 125, in WOLF editor key layout.</summary>
    public uint AutoKeys { get; private set; }
    /// <summary>Remaining frames the 125 injection stays available (0/1/2).</summary>
    private int _autoKeysTtl;
    /// <summary>Coroutines that already consumed the current 125 injection.</summary>
    private readonly HashSet<int> _autoKeysDelivered = new();
    /// <summary>126 state 1: these keys stop walking but still reach 123.</summary>
    public uint BasicMoveDeny { get; private set; }
    /// <summary>126 state 2: these keys stop both walking and 123.</summary>
    public uint BasicAllDeny { get; private set; }
    /// <summary>Dedupe key for the reserved sound-type warning.</summary>
    private readonly HashSet<(int EventId, int Pc, int SoundType)> _unknownSoundTypeLogs = new();
    /// <summary>126 device form: physical input denied (125 auto input still passes).</summary>
    public bool DeviceDeny { get; private set; }
    /// <summary>Bits blocked for walking (both 126 permission states).</summary>
    public uint MovementDeny => BasicMoveDeny | BasicAllDeny;
    /// <summary>Target bits in the low byte of a 126 argument.</summary>
    public const uint InputTargetMask = 0xFF;
    /// <summary>Bit 28 selects 126's device form.</summary>
    public const uint InputDeviceFlag = 0x1000_0000;

    private int _nextInstanceId = 1;
    private int _saveUi131Count;
    public bool EndGameRequested { get; set; }
    public bool ReturnToTitleRequested { get; set; }
    private readonly Dictionary<string, int> _titleToId = new(StringComparer.Ordinal);
    private readonly HashSet<int> _enteredInstanceIds = new();
    private readonly HashSet<int> _budgetExhausted = new();
    private readonly HashSet<int> _stopDoomed = new();

    // Transition setting installed by opcode 160 and consumed by 161/162
    // (Rust crates/wolf-vm/src/exec.rs:910-937).
    private int _transitionKind;
    private int _transitionFlags;
    private bool _transitionPrepared;
    private int _runCursor;
    private int _iterIndex = -1;
    private int _iterStart = -1;

    /// <summary>True between 161 PrepareTransition and 162 ExecuteTransition.</summary>
    public bool TransitionPrepared => _transitionPrepared;

    public bool HasSaveUi131 => _saveUi131Count > 0;

    public bool HasEvent(int eventId)
    {
        if (eventId == GameSpecificPatches.SaveUiCommonEventId && _saveUi131Count > 0) return true;
        for (int i = 0; i < Instances.Count; i++)
        {
            if (Instances[i].EventId == eventId) return true;
        }
        return false;
    }

    public bool HasCommonEvent(int eventId)
    {
        if (eventId == GameSpecificPatches.SaveUiCommonEventId) return _saveUi131Count > 0;
        for (int i = 0; i < Instances.Count; i++)
        {
            var inst = Instances[i];
            if (inst.IsCommonEvent && inst.EventId == eventId) return true;
        }
        return false;
    }

    public void RegisterProgram(Program program)
    {
        Programs[program.Id] = program;
        InvalidateAutoEvents();
        if (!string.IsNullOrEmpty(program.Title)) _titleToId.TryAdd(program.Title, program.Id);
    }

    /// <summary>Resolve the target of a 300 CallByName (exec.rs id_by_name).</summary>
    public Program? GetProgramByTitle(string title)
    {
        return _titleToId.TryGetValue(title, out int id) ? GetProgram(id) : null;
    }

    public void ResetDiagnostics()
    {
        FaultReason = null;
        UnhandledOpcodeCount = 0;
        RejectedSpawnCount = 0;
    }

    public int CallDepth(Instance inst)
    {
        int depth = 0;
        var current = inst;
        Span<int> seen = stackalloc int[MaxCallDepth + 1];
        int seenCount = 0;
        while (current.ParentId.HasValue && depth <= MaxCallDepth)
        {
            int parentId = current.ParentId.Value;
            bool alreadySeen = false;
            for (int i = 0; i < seenCount; i++)
            {
                if (seen[i] == parentId)
                {
                    alreadySeen = true;
                    break;
                }
            }
            if (alreadySeen) break;
            seen[seenCount++] = parentId;
            var parent = FindInstance(parentId);
            if (parent == null) break;
            depth++;
            current = parent;
        }
        return depth;
    }

    public Program? GetProgram(int id)
    {
        return Programs.TryGetValue(id, out var prog) ? prog : null;
    }

    /// <summary>Reattach a coroutine loaded from a save slot without restarting its program.</summary>
    public void RestoreInstance(Instance inst)
    {
        ArgumentNullException.ThrowIfNull(inst);
        if (inst.Id <= 0 || inst.Id >= int.MaxValue)
        {
            throw new ArgumentOutOfRangeException(
                nameof(inst),
                $"Restored instance id {inst.Id} is outside the valid range [1, {int.MaxValue - 1}].");
        }
        if (inst.Wait.Kind is < WaitStateKind.None or > WaitStateKind.KeyInput)
        {
            throw new ArgumentOutOfRangeException(
                nameof(inst),
                $"Restored instance wait kind {(int)inst.Wait.Kind} is outside the valid range [{(int)WaitStateKind.None}, {(int)WaitStateKind.KeyInput}].");
        }
        if (FindInstance(inst.Id) != null)
        {
            throw new InvalidOperationException(
                $"Restored instance id {inst.Id} collides with an existing live instance.");
        }
        if (Instances.Count >= MaxInstances)
        {
            throw new InvalidOperationException(
                $"Cannot restore instance {inst.Id}: instance limit ({MaxInstances}) reached.");
        }
        inst.Self.Attach(Vars.RawReadOnly);
        _instances.Add(inst);
        InvalidateAutoEvents();
        if (inst.IsCommonEvent && inst.EventId == GameSpecificPatches.SaveUiCommonEventId) _saveUi131Count++;
        if (inst.Id >= _nextInstanceId) _nextInstanceId = inst.Id + 1;
    }

    private int AllocateInstanceId()
    {
        int candidate = _nextInstanceId;
        if (candidate <= 0 || candidate >= int.MaxValue)
        {
            candidate = 1;
        }
        while (FindInstance(candidate) != null)
        {
            candidate = candidate >= int.MaxValue - 1 ? 1 : candidate + 1;
        }
        _nextInstanceId = candidate >= int.MaxValue - 1 ? 1 : candidate + 1;
        return candidate;
    }

    public Instance? CreateInstance(Program program, int? parentId = null, int? returnTo = null,
        SelfBankPolicy selfPolicy = SelfBankPolicy.PersistentAll)
    {
        if (Instances.Count >= MaxInstances)
        {
            RejectedSpawnCount++;
            Host.Log($"instance limit reached; start dropped (event {program.Id})");
            return null;
        }
        var inst = new Instance
        {
            Id = AllocateInstanceId(),
            ParentId = parentId,
            EventId = program.Id,
            Program = program,
            Pc = 0,
            ReturnTo = returnTo,
            SelfPolicy = selfPolicy
        };
        inst.Self.Attach(Vars.RawReadOnly);
        if (selfPolicy != SelfBankPolicy.Ephemeral
            && program.SelfBase == Program.CommonSelfBase
            && CommonSelf.TryGetValue(program.Id, out var bank))
        {
            inst.Self.CopyFrom(bank);
        }
        _instances.Add(inst);
        InvalidateAutoEvents();
        if (inst.IsCommonEvent && program.Id == GameSpecificPatches.SaveUiCommonEventId) _saveUi131Count++;
        return inst;
    }

    public Instance? CreateInstance(int eventId, int? parentId = null, int? returnTo = null,
        SelfBankPolicy selfPolicy = SelfBankPolicy.PersistentAll)
    {
        var prog = GetProgram(eventId);
        if (prog == null)
        {
            RejectedSpawnCount++;
            Host.Log($"unknown common event id {eventId}; call dropped");
            return null;
        }
        return CreateInstance(prog, parentId, returnTo, selfPolicy);
    }

    /// <summary>Blank self bank with no persistence write-back (exec.rs start_event_fresh);
    /// CE241/CE242 per-invocation state must not leak through CommonSelf.</summary>
    public Instance? CreateFreshInstance(int eventId, int? parentId = null, int? returnTo = null) =>
        CreateInstance(eventId, parentId, returnTo, SelfBankPolicy.Ephemeral);

    public Instance? StartEventWithArgs(int eventId, int[] args, string[] strings, bool parallel = false)
    {
        var inst = CreateInstance(eventId);
        if (inst == null) return null;
        inst.IsParallel = parallel;
        BindCallArgs(inst, args, strings);
        return inst;
    }

    private static void BindCallArgs(Instance target, int[] args, string[] strings)
    {
        for (int i = 0; i < args.Length; i++)
        {
            target.Self.Set(Magic.SelfArgBase + i, args[i]);
        }
        for (int k = 0; k < strings.Length; k++)
        {
            target.Self.SetStr(Magic.SelfArgBase + 5 + k, strings[k] ?? "");
        }
    }

    /// <summary>exec.rs run_instances: last live foreground event, +500000 for common events.</summary>
    private int? ForegroundEventId()
    {
        for (int i = Instances.Count - 1; i >= 0; i--)
        {
            var other = Instances[i];
            if (other.IsParallel) continue;
            if (other.Pc >= other.Program.Len && other.Wait.Kind == WaitStateKind.None) continue;
            return other.Program.SelfBase == Program.CommonSelfBase ? other.EventId + 500_000 : other.EventId;
        }
        return null;
    }

    public bool ForegroundBusy()
    {
        for (int i = 0; i < Instances.Count; i++)
        {
            var inst = Instances[i];
            if (inst.IsParallel) continue;
            if (inst.Pc < inst.Program.Len || inst.Wait.Kind != WaitStateKind.None) return true;
        }
        return false;
    }

    /// <summary>Common-event call addresses: 500000+ absolute, 600100+ caller-relative in live mode.</summary>
    public static int? ResolveCallTarget(int raw, int callerEventId, bool relative600 = false)
    {
        if (raw >= 500_000 && raw < 600_000) return raw - 500_000;
        if (raw >= 600_000 && raw < 700_000)
        {
            if (relative600)
            {
                int resolved = callerEventId + (raw - 600_100);
                return resolved >= 0 ? resolved : null;
            }
            return raw - 600_000;
        }
        return raw >= 0 ? raw : null;
    }

    /// <summary>Fold a stopped/finished bank back by <see cref="SelfBankPolicy"/>;
    /// a running instance never sees another instance's writes.</summary>
    private void ReleaseSelf(Instance inst, bool isForcedStop)
    {
        // Transfer capacity before copying into the persisted slot, even at the ceiling.
        inst.Self.Detach();
        if (inst.Program.SelfBase != Program.CommonSelfBase) return;
        if (inst.SelfPolicy == SelfBankPolicy.Ephemeral) return;
        if (isForcedStop && inst.SelfPolicy == SelfBankPolicy.PersistentOnFinishOnly) return;
        if (CoreRuntimeConfig.TraceAutoEvents)
        {
            for (int i = 0; i < Instances.Count; i++)
            {
                var other = Instances[i];
                if (other.Id != inst.Id
                    && other.EventId == inst.EventId
                    && other.Program.SelfBase == Program.CommonSelfBase
                    && other.SelfPolicy != SelfBankPolicy.Ephemeral)
                {
                    Console.Error.WriteLine(
                        $"[EventVm] concurrent CommonSelf write on event {inst.EventId}: persisting instance {inst.Id} while instance {other.Id} is still active");
                    break;
                }
            }
        }
        if (CommonSelf.TryGetValue(inst.EventId, out var existing))
        {
            existing.CopyFrom(inst.Self);
        }
        else
        {
            CommonSelf[inst.EventId] = inst.Self.Clone();
        }
    }

    private (int[] Args, string[] Strings, int? ReturnTo) DecodeCallArguments(Slot slot, Instance inst)
    {
        int status = slot.Params.Length > 1 ? slot.Params[1] : 0;
        int numCount = status & 0x0F;
        int rawStrCount = (status >> 4) & 0x0F;
        int strCount = Math.Min(rawStrCount, 4);
        bool hasRet = ((status >> 24) & 1) != 0;

        int[] args = numCount == 0 ? Array.Empty<int>() : new int[numCount];
        for (int i = 0; i < numCount; i++)
        {
            args[i] = EvalNum(2 + i < slot.Params.Length ? slot.Params[2 + i] : 0, inst);
        }

        string[] strings = strCount == 0 ? Array.Empty<string>() : new string[strCount];
        for (int k = 0; k < strCount; k++)
        {
            bool literal = ((status >> (12 + k)) & 1) != 0;
            int wordIndex = 2 + numCount + k;
            int word = wordIndex < slot.Params.Length ? slot.Params[wordIndex] : 0;
            strings[k] = (literal || word == 0
                ? (1 + k < slot.Strings.Length ? slot.Strings[1 + k] : "")
                : EvalStr(word, inst)) ?? "";
        }

        int retIndex = 2 + numCount + rawStrCount;
        int? returnTo = hasRet && retIndex < slot.Params.Length ? slot.Params[retIndex] : null;
        return (args, strings, returnTo);
    }

    private readonly Func<int, int, int, int, string> _readDbTextDelegate;

    public EventVm()
    {
        Vars = new VmVariables(this);
        Instances = new VmInstances(_instances);
        CommonSelf = new CommonSelfBanks(Vars.RawReadOnly);
        _readDbTextDelegate = ReadDbText;
    }

    public string Expand(string text, Instance inst)
    {
        return TextExpander.Expand(text, inst, Vars.RawReadOnly, _readDbTextDelegate);
    }

    /// <summary>Database cell text for \cdb (0 = CData), \sdb (1 = Sys), and \udb (2 = Data) escapes.</summary>
    private string ReadDbText(int kind, int dbType, int row, int column)
        => Host.DbText(kind, dbType, row, column);

    /// <summary>Called once per executed instruction, before dispatch, with the program counter.</summary>
    public Action<Instance, int>? StepHook { get; set; }

    public Signal StepInstance(Instance inst, ref int budget)
    {
        var prog = inst.Program;
        while (inst.Pc < prog.Len)
        {
            if (budget <= 0) return Signal.Continue;
            budget--;

            int pc = inst.Pc;
            var slot = prog.Slots[pc];
            StepHook?.Invoke(inst, pc);

            var ctrl = pc < prog.ControlMap.Length ? prog.ControlMap[pc] : Control.None;
            if (TryStepControlFlow(inst, prog, slot, ctrl, out Signal flowSignal))
            {
                if (flowSignal != Signal.None) return flowSignal;
                continue;
            }

            if (TryStepDataOpcode(inst, slot, out Signal dataSignal))
            {
                if (dataSignal != Signal.None) return dataSignal;
                continue;
            }

            if (TryStepMediaOpcode(inst, prog, slot, ctrl, out Signal mediaSignal))
            {
                if (mediaSignal != Signal.None) return mediaSignal;
                continue;
            }

            if (TryStepControlOpcode(inst, prog, slot, out Signal ctrlSignal))
            {
                if (ctrlSignal != Signal.None) return ctrlSignal;
                continue;
            }

            UnhandledOpcodeCount++;
            if (LenientUnknownOpcode)
            {
                Host.Log($"[EventVm] lenient skip unknown opcode {slot.Opcode} at event {inst.EventId} pc {pc}");
                inst.Pc++;
                continue;
            }
            FaultReason ??= $"unhandled opcode {slot.Opcode} at event {inst.EventId} pc {pc}";
            Host.Log($"unhandled opcode {slot.Opcode} at event {inst.EventId} pc {pc}");
            if (StrictMode)
            {
                throw new InvalidOperationException(FaultReason);
            }
            inst.Pc++;
        }

        return Signal.Finished;
    }

    public void StepFrame()
    {
        Frame++;
        for (int i = 0; i < Instances.Count; i++)
        {
            Instances[i].JustResumedFromChild = false;
        }
        PollWaits();
        int budget = 200_000;
        if (!ResumeOnChildReturn)
        {
            RunInstances(ref budget);
            ReapFinished();
        }
        else
        {
            if (_budgetExhausted.Count > 0) _budgetExhausted.Clear();
            for (int pass = 0; pass < 16 && budget > 0; pass++)
            {
                RunInstances(ref budget, _budgetExhausted);
                int woken = ReapFinished();
                if (woken == 0 || ReturnToTitleRequested || EndGameRequested)
                {
                    break;
                }
            }
        }
        // 125 auto input lives up to two frames; each coroutine may consume it once (exec.rs step_frame).
        if (_autoKeysTtl > 0)
        {
            _autoKeysTtl--;
            if (_autoKeysTtl == 0)
            {
                AutoKeys = 0;
                _autoKeysDelivered.Clear();
            }
        }
        else
        {
            AutoKeys = 0;
            _autoKeysDelivered.Clear();
        }
    }

    public void PollWaits()
    {
        for (int i = 0; i < Instances.Count; i++)
        {
            var inst = Instances[i];
            if (inst.Wait.Kind == WaitStateKind.Frames)
            {
                if (inst.Wait.Frames <= 1)
                {
                    inst.Wait.Clear();
                }
                else
                {
                    inst.Wait.Frames--;
                }
            }
            else if (inst.Wait.Kind == WaitStateKind.Choice)
            {
                var reply = Host.ChoiceMade();
                if (reply != null)
                {
                    if ((uint)inst.Wait.Block >= (uint)inst.Program.Blocks.Count)
                    {
                        inst.Pc = inst.Program.Len;
                        inst.Wait.Clear();
                        continue;
                    }
                    var block = inst.Program.Blocks[inst.Wait.Block];
                    int target = reply.IsCancel
                        ? block.CancelPc ?? block.EndTarget(inst.Program.Len)
                        : block.CaseTarget(reply.Index + 2) ?? block.EndTarget(inst.Program.Len);
                    inst.Pc = target;
                    inst.Wait.Clear();
                }
            }
            else if (inst.Wait.Kind == WaitStateKind.Message)
            {
                if (Host.MessageDismissed())
                {
                    Host.CloseMessage();
                    inst.Wait.Clear();
                }
            }
            else if (inst.Wait.Kind == WaitStateKind.KeyInput)
            {
                bool autoAvailable = AutoKeys != 0 && !_autoKeysDelivered.Contains(inst.Id);
                bool autoConsumed = autoAvailable && KeyCodes.AcceptsWolfBits(inst.Wait.KeyMask, AutoKeys);
                uint effectiveAuto = autoAvailable ? AutoKeys : 0;
                int key = FilterKeyCode(inst.Wait.KeyMask, Host.KeyCodeAuto(inst.Wait.KeyMask, effectiveAuto));
                if (inst.Wait.KeyRequireRelease && !(autoConsumed && key != 0))
                {
                    if (key == 0) inst.Wait.KeyRequireRelease = false;
                }
                else if (key != 0)
                {
                    if (autoConsumed) _autoKeysDelivered.Add(inst.Id);
                    StoreNum(inst, inst.Wait.KeyTarget, key);
                    inst.Wait.Clear();
                }
            }
        }
    }

    public Instance? FindInstance(int id)
    {
        for (int i = 0; i < Instances.Count; i++)
        {
            if (Instances[i].Id == id) return Instances[i];
        }
        return null;
    }

    public void StopInstance(int id)
    {
        var inst = FindInstance(id);
        if (inst == null) return;

        // Descendants die with their ancestor; otherwise a page parked in a 210
        // call chain would leak a whole story event into the next page.
        _stopDoomed.Clear();
        _stopDoomed.Add(id);
        StopDoomedSet();
    }

    public void StopCommonEvents(int eventId)
    {
        _stopDoomed.Clear();
        for (int i = 0; i < Instances.Count; i++)
        {
            var inst = Instances[i];
            if (inst.IsCommonEvent && inst.EventId == eventId)
            {
                _stopDoomed.Add(inst.Id);
            }
        }
        if (_stopDoomed.Count == 0) return;
        StopDoomedSet();
    }

    private void StopDoomedSet()
    {
        if (Instances.Count > 1 && _stopDoomed.Count > 0)
        {
            Dictionary<int, List<int>>? childrenByParent = null;
            for (int i = 0; i < Instances.Count; i++)
            {
                var other = Instances[i];
                if (!other.ParentId.HasValue) continue;
                int parentId = other.ParentId.Value;
                childrenByParent ??= new Dictionary<int, List<int>>();
                if (!childrenByParent.TryGetValue(parentId, out List<int>? children))
                {
                    children = new List<int>(2);
                    childrenByParent[parentId] = children;
                }
                children.Add(other.Id);
            }
            if (childrenByParent != null)
            {
                var frontier = new Queue<int>(_stopDoomed);
                while (frontier.Count > 0)
                {
                    int parentId = frontier.Dequeue();
                    if (!childrenByParent.TryGetValue(parentId, out List<int>? children)) continue;
                    for (int i = 0; i < children.Count; i++)
                    {
                        int childId = children[i];
                        if (_stopDoomed.Add(childId))
                            frontier.Enqueue(childId);
                    }
                }
            }
        }

        for (int i = 0; i < Instances.Count; i++)
        {
            var other = Instances[i];
            if (_stopDoomed.Contains(other.Id)) ReleaseSelf(other, isForcedStop: true);
        }
        for (int i = Instances.Count - 1; i >= 0; i--)
        {
            var other = Instances[i];
            if (_stopDoomed.Contains(other.Id))
            {
                _enteredInstanceIds.Remove(other.Id);
                _autoKeysDelivered.Remove(other.Id);
                if (other.IsCommonEvent
                    && other.EventId == GameSpecificPatches.SaveUiCommonEventId
                    && _saveUi131Count > 0)
                    _saveUi131Count--;
                RemoveInstanceAt(i);
            }
        }
        for (int i = 0; i < Instances.Count; i++)
        {
            var other = Instances[i];
            if (other.Wait.Kind == WaitStateKind.Child && _stopDoomed.Contains(other.Wait.ChildId))
            {
                other.Wait.Clear();
                other.JustResumedFromChild = true;
            }
        }
        _stopDoomed.Clear();
    }

    private void RemoveInstanceAt(int index)
    {
        _instances.RemoveAt(index);
        InvalidateAutoEvents();
        if (_iterIndex >= 0 && index <= _iterIndex)
            _iterIndex--;
        if (_iterStart > 0 && index < _iterStart)
            _iterStart--;
    }

    public void StopAll()
    {
        EndGameRequested = false;
        ReturnToTitleRequested = false;
        ClearInstancesState();
    }

    private void ClearInstancesState()
    {
        ResetTransitionState();
        _enteredInstanceIds.Clear();
        _autoKeysDelivered.Clear();
        _runCursor = 0;
        _saveUi131Count = 0;
        foreach (var inst in _instances) inst.Self.Detach();
        _instances.Clear();
        InvalidateAutoEvents();
        if (_iterIndex >= 0) _iterIndex = -1;
        if (_iterStart >= 0) _iterStart = 0;
    }

    private void ResetTransitionState()
    {
        _transitionKind = 0;
        _transitionFlags = 0;
        _transitionPrepared = false;
        TransitionPhase = 0;
    }

    public int EnteredInstanceCount => _enteredInstanceIds.Count;
    internal int AutoKeysDeliveredCount => _autoKeysDelivered.Count;
    public const int PerInstanceFrameBudget = 50_000;

    public void RunInstances(ref int budget, HashSet<int>? budgetExhausted = null)
    {
        if (Instances.Count == 0)
        {
            _runCursor = 0;
            return;
        }
        int prevIterIndex = _iterIndex;
        int prevIterStart = _iterStart;
        _iterStart = _runCursor % Instances.Count;
        bool stopped = false;

        try
        {
            for (_iterIndex = _iterStart; _iterIndex < Instances.Count; _iterIndex++)
            {
                if (!StepInstanceAt(_iterIndex, ref budget, budgetExhausted, out stopped)) break;
            }
            if (!stopped)
            {
                for (_iterIndex = 0; _iterIndex < _iterStart && _iterIndex < Instances.Count; _iterIndex++)
                {
                    if (!StepInstanceAt(_iterIndex, ref budget, budgetExhausted, out stopped)) break;
                }
            }
            if (!stopped)
            {
                _runCursor = 0;
            }
        }
        finally
        {
            _iterIndex = prevIterIndex;
            _iterStart = prevIterStart;
        }
    }

    private bool StepInstanceAt(int index, ref int totalBudget, HashSet<int>? budgetExhausted, out bool stopped)
    {
        if (ReturnToTitleRequested || EndGameRequested)
        {
            _runCursor = 0;
            stopped = true;
            return false;
        }
        if (totalBudget <= 0)
        {
            _runCursor = index;
            stopped = true;
            return false;
        }
        stopped = false;
        var inst = Instances[index];
        if (inst.IsRunnable)
        {
            if (budgetExhausted != null && budgetExhausted.Contains(inst.Id))
            {
                return true;
            }
            if (inst.IsParallel && inst.Pc == 0 && CanStepParallelInstance != null && !CanStepParallelInstance(inst))
            {
                return true;
            }
            if (!inst.IsParallel && _enteredInstanceIds.Add(inst.Id))
            {
                Host.EventEntered(inst.EventId, !inst.ParentId.HasValue);
            }
            int instBudget = Math.Min(totalBudget, PerInstanceFrameBudget);
            int rem = instBudget;
            StepInstance(inst, ref rem);
            int consumed = instBudget - rem;
            totalBudget -= consumed;
            if (rem <= 0 && consumed >= PerInstanceFrameBudget && inst.IsRunnable)
            {
                budgetExhausted?.Add(inst.Id);
                Host.Log($"Event {inst.EventId} (pc={inst.Pc}) hit per-instance frame budget ({PerInstanceFrameBudget})");
            }
        }
        return true;
    }

    public int ReapFinished()
    {
        int woken = 0;
        List<(Instance Inst, Instance? Parent)>? finished = null;
        for (int i = Instances.Count - 1; i >= 0; i--)
        {
            var inst = Instances[i];
            if (inst.Pc >= inst.Program.Len && inst.Wait.Kind == WaitStateKind.None && !inst.RetainAfterFinish)
            {
                Instance? parent = inst.ParentId.HasValue ? FindInstance(inst.ParentId.Value) : null;
                if (parent != null && inst.ReturnTo.HasValue && inst.Program.ReturnValueId != Program.NoReturnValue)
                {
                    int val = inst.Self.Get((int)(Magic.SelfArgBase + inst.Program.ReturnValueId));
                    StoreNum(parent, inst.ReturnTo.Value, val);
                }

                // exec.rs reap_finished: capture the bank before dropping it.
                ReleaseSelf(inst, isForcedStop: false);
                _enteredInstanceIds.Remove(inst.Id);
                _autoKeysDelivered.Remove(inst.Id);

                if (inst.IsCommonEvent
                    && inst.EventId == GameSpecificPatches.SaveUiCommonEventId
                    && _saveUi131Count > 0)
                    _saveUi131Count--;
                RemoveInstanceAt(i);
                finished ??= new List<(Instance, Instance?)>();
                finished.Add((inst, parent));
            }
        }
        if (finished != null)
        {
            for (int i = 0; i < finished.Count; i++)
            {
                var (inst, parent) = finished[i];
                // Remove finished instances before invoking callbacks so re-entrant mutations cannot corrupt
                // iteration, while keeping parent.Wait in Child state so observers still see the active caller.
                OnInstanceFinished?.Invoke(inst);
                if (parent != null
                    && parent.Wait.Kind == WaitStateKind.Child
                    && parent.Wait.ChildId == inst.Id
                    && ReferenceEquals(FindInstance(parent.Id), parent))
                {
                    parent.Wait.Clear();
                    parent.JustResumedFromChild = true;
                    woken++;
                }
            }
        }
        return woken;
    }
}
