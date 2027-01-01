using System;
using System.Collections.Generic;
using Godot;
using Lwsmf.Core;

namespace Lwsmf.Presentation;

public partial class VmController
{
    // Per-step PictureState cache keyed by (number << 8) | field; active only inside StepFrame()
    // and invalidated whenever a picture/effect/transition/pointer mutation occurs.
    private readonly Dictionary<long, int> _pictureStateFrameCache = new();
    private bool _insideStepFrame;
    private float _pictureStateCachePointerX;
    private float _pictureStateCachePointerY;
    private bool _pictureStateCacheHasPointer;

    private readonly Dictionary<int, int> _pictureStateSnapshot = new();
    private readonly Godot.Collections.Array<Vector2I> _snapshotChanges = new();
    private readonly HashSet<int> _dirtySnapshotSlots = new();
    private readonly HashSet<int> _snapshotPolledSlots = new();
    private readonly Godot.Collections.Array<int> _snapshotPollBuffer = new();
    // Borrowed by callers until the next drain; callers must not Dispose() them.
    private readonly Godot.Collections.Dictionary _emptyPackedPictures = new();
    private readonly Godot.Collections.Dictionary _packedPictures = new();
    private int[] _packedMetaBuf = Array.Empty<int>();
    private string[] _packedFilesBuf = Array.Empty<string>();
    private string[] _packedTextsBuf = Array.Empty<string>();
    private int[] _packedArgsOffsetsBuf = Array.Empty<int>();
    private int[] _packedArgsFlatBuf = Array.Empty<int>();
    private int[] _packedAnimOffsetsBuf = Array.Empty<int>();
    private int[] _packedAnimFlatBuf = Array.Empty<int>();
    private const int PackedScratchRetentionLimit = 16384;
    private float _snapshotPointerX;
    private float _snapshotPointerY;
    private bool _hasPictureStateSnapshot;
    private bool _snapshotHitMatch;

    public void BeginFramePictureStateSnapshot(int[] pairs, float pointerX, float pointerY)
    {
        _pictureStateSnapshot.Clear();
        for (int i = 0; i < pairs.Length; i += 2)
            _pictureStateSnapshot[pairs[i]] = pairs[i + 1];
        if (_snapshotChanges.Count < pairs.Length / 2)
            _snapshotChanges.Resize(pairs.Length / 2);
        ReuseFramePictureStateSnapshot(0, pointerX, pointerY);
    }

    // The native array is shared with the stage. Marshalling a PackedInt32Array copies it to a new int[].
    public Godot.Collections.Array<Vector2I> PictureStateSnapshotChanges() => _snapshotChanges;

    public void ReuseFramePictureStateSnapshot(int changes, float pointerX, float pointerY)
    {
        for (int i = 0; i < changes; i++)
        {
            var pair = _snapshotChanges[i];
            _pictureStateSnapshot[pair.X] = pair.Y;
        }
        _snapshotPointerX = pointerX;
        _snapshotPointerY = pointerY;
        _dirtySnapshotSlots.Clear();
        ResetSnapshotPolls();
        _hasPictureStateSnapshot = true;
        // Commands left by an out-of-step draw have not reached the stage yet.
        foreach (var cmd in _pictureQueue)
            InvalidatePictureStateCacheForCommand(cmd);
    }

    private void ResetSnapshotPolls()
    {
        _snapshotPolledSlots.Clear();
        _snapshotHitMatch = false;
    }

    public bool HasSnapshotPolledHits() => _snapshotPolledSlots.Count != 0;

    public bool SnapshotHitMatched() => _snapshotHitMatch;

    // Borrowed by the stage until the next drain. Invalidation must preserve earlier polls.
    public Godot.Collections.Array<int> TakeSnapshotPolledSlots()
    {
        if (_snapshotPollBuffer.Count != _snapshotPolledSlots.Count)
            _snapshotPollBuffer.Resize(_snapshotPolledSlots.Count);
        int i = 0;
        foreach (int slot in _snapshotPolledSlots)
            _snapshotPollBuffer[i++] = slot;
        _snapshotPolledSlots.Clear();
        return _snapshotPollBuffer;
    }

    public bool HasPendingPictures() => _pictureQueue.Count > 0;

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
        _hasPictureStateSnapshot = false;
        _pictureStateFrameCache.Clear();
    }

    private void InvalidatePictureStateCacheForCommand(PictureCmd cmd)
    {
        if (cmd.HasSpan)
        {
            InvalidatePictureStateCache();
            return;
        }
        if (_hasPictureStateSnapshot) _dirtySnapshotSlots.Add(cmd.Number);
        if (_pictureStateFrameCache.Count == 0) return;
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

    private static void EnsureScratchBuffer<T>(ref T[] buffer, int needed)
    {
        if (buffer.Length >= needed) return;
        int next = buffer.Length == 0 ? 64 : buffer.Length * 2;
        if (next < needed) next = needed;
        buffer = new T[next];
    }

    private static void TrimOversizedBuffer<T>(ref T[] buffer)
    {
        if (buffer.Length > PackedScratchRetentionLimit)
            buffer = Array.Empty<T>();
    }

    /// <summary>Drain queued picture commands as flat packed typed arrays (zero JSON churn).</summary>
    public Godot.Collections.Dictionary TakePicturesPacked()
    {
        int count = _pictureQueue.Count;
        if (count == 0)
            return _emptyPackedPictures;

        int totalArgs = 0;
        int totalAnim = 0;
        for (int i = 0; i < count; i++)
        {
            PictureCmd cmd = _pictureQueue[i];
            if (cmd.Args != null) totalArgs += cmd.Args.Length;
            if (cmd.Animate != null) totalAnim += cmd.Animate.Length;
        }

        int metaLen = count * 7;
        int offsetsLen = count + 1;
        EnsureScratchBuffer(ref _packedMetaBuf, metaLen);
        EnsureScratchBuffer(ref _packedFilesBuf, count);
        EnsureScratchBuffer(ref _packedTextsBuf, count);
        EnsureScratchBuffer(ref _packedArgsOffsetsBuf, offsetsLen);
        EnsureScratchBuffer(ref _packedAnimOffsetsBuf, offsetsLen);
        if (totalArgs > 0) EnsureScratchBuffer(ref _packedArgsFlatBuf, totalArgs);
        if (totalAnim > 0) EnsureScratchBuffer(ref _packedAnimFlatBuf, totalAnim);

        int[] meta = _packedMetaBuf;
        string[] files = _packedFilesBuf;
        string[] texts = _packedTextsBuf;
        int[] argsOffsets = _packedArgsOffsetsBuf;
        int[] argsFlat = _packedArgsFlatBuf;
        int[] animOffsets = _packedAnimOffsetsBuf;
        int[] animFlat = _packedAnimFlatBuf;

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

        _packedPictures["count"] = count;
        _packedPictures["meta"] = Variant.CreateFrom(meta.AsSpan(0, metaLen));
        _packedPictures["files"] = Variant.CreateFrom(files.AsSpan(0, count));
        _packedPictures["texts"] = Variant.CreateFrom(texts.AsSpan(0, count));
        _packedPictures["args_offsets"] = Variant.CreateFrom(argsOffsets.AsSpan(0, offsetsLen));
        _packedPictures["args_flat"] = totalArgs > 0
            ? Variant.CreateFrom(argsFlat.AsSpan(0, totalArgs))
            : Variant.CreateFrom(Span<int>.Empty);
        _packedPictures["anim_offsets"] = Variant.CreateFrom(animOffsets.AsSpan(0, offsetsLen));
        _packedPictures["anim_flat"] = totalAnim > 0
            ? Variant.CreateFrom(animFlat.AsSpan(0, totalAnim))
            : Variant.CreateFrom(Span<int>.Empty);

        Array.Clear(files, 0, count);
        Array.Clear(texts, 0, count);
        TrimOversizedBuffer(ref _packedMetaBuf);
        TrimOversizedBuffer(ref _packedFilesBuf);
        TrimOversizedBuffer(ref _packedTextsBuf);
        TrimOversizedBuffer(ref _packedArgsOffsetsBuf);
        TrimOversizedBuffer(ref _packedArgsFlatBuf);
        TrimOversizedBuffer(ref _packedAnimOffsetsBuf);
        TrimOversizedBuffer(ref _packedAnimFlatBuf);

        return _packedPictures;
    }

    // Godot marshalling rejects Nullable<int>; int.MinValue is the bridge's "no answer" sentinel.
    public int PictureStateBridge(int number, int field) => PictureState(number, field) ?? int.MinValue;

    public int EngineStateBridge(int field) => EngineState(field) ?? int.MinValue;

    public int CharacterStateBridge(int target, int field) => CharacterState(target, field) ?? int.MinValue;

    /// <summary>Store target plus method name and call through Object.Call because a lambda
    /// held in a C# Callable loses its GDScript binding.</summary>
    public void SetPictureStateProvider(GodotObject target, StringName method)
    {
        _pictureStateTarget = target;
        _pictureStateMethod = method;
        InvalidatePictureStateCache();
        _pictureStateCacheHasPointer = false;
    }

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

    /// <summary>10-element reused buffer (single-frame borrowed contract; copy if retaining across frames):
    /// [0]=Faulted, [1]=Ok, [2]=Cancel, [3]=Wheel,
    /// [4..6]=Sys100..102, [7]=Var357, [8]=HasSaveUi131, [9]=BasicAllDeny.</summary>
    public int[] EndFrameQueryPacked()
    {
        WriteEndFrameQuery(_endFramePacked);
        return _endFramePacked;
    }

    internal void WriteEndFrameQuery(Span<int> result)
    {
        result[0] = Faulted ? 1 : 0;
        result[1] = ConsumeOkObserved() ? 1 : 0;
        result[2] = ConsumeCancelObserved() ? 1 : 0;
        result[3] = ConsumeWheelObserved() ? 1 : 0;
        result[4] = Vm.Vars.GetSys(100);
        result[5] = Vm.Vars.GetSys(101);
        result[6] = Vm.Vars.GetSys(102);
        result[7] = Vm.Vars.Get(357);
        result[8] = Vm.HasSaveUi131 ? 1 : 0;
        result[9] = unchecked((int)Vm.BasicAllDeny);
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
}
