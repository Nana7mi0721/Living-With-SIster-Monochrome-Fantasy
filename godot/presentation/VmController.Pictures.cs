using System;
using System.Collections.Generic;
using Godot;
using Lwsmf.Core;

namespace Lwsmf.Presentation;

public partial class VmController
{
    /// <summary>Test hook: stop emitting the signal while still tracking picture state.</summary>
    public bool EmitPictureSignals
    {
        get => _emitPictureSignals;
        set => SetPictureMode(ref _emitPictureSignals, value);
    }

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
    private bool _emitPictureSignals = true;
    private bool _queuePictureSignals = true;
    private bool _trackPicturesOnly;

    /// <summary>Queue picture commands; disable only for tests on the frozen signal.</summary>
    public bool QueuePictureSignals
    {
        get => _queuePictureSignals;
        set => SetPictureMode(ref _queuePictureSignals, value);
    }

    /// <summary>Test hook: drain queued pictures into track-only state instead of drawing Controls.</summary>
    public bool TrackPicturesOnly
    {
        get => _trackPicturesOnly;
        set => SetPictureMode(ref _trackPicturesOnly, value);
    }

    private void SetPictureMode(ref bool mode, bool value)
    {
        if (mode == value) return;
        mode = value;
        InvalidateBridgedPictureCache();
    }

    // The stage can retain opcode 290 effects across same-graphic redraws, including after load.
    private readonly record struct BridgedPicture(PictureCmd? StaticCommand, bool HasEffect);
    private readonly Dictionary<int, BridgedPicture> _bridgedPictures = new();

    public void InvalidateBridgedPictureCache()
    {
        InvalidateBridgedRange(int.MinValue, int.MaxValue);
        InvalidatePictureStateCache();
    }

    public void InvalidateBridgedPictureSlot(int slot)
    {
        if (_bridgedPictures.TryGetValue(slot, out var previous) && previous.StaticCommand != null)
            _bridgedPictures[slot] = new(null, previous.HasEffect);
    }

    internal void ClearBridgedPictures()
    {
        _pictures.Clear();
        _delayedPictures.Clear();
        _pictureQueue.Clear();
        _pictureQueueCompactThreshold = MaxPictureQueueSize;
        _bridgedPictures.Clear();
        InvalidatePictureStateCache();
        ResetSnapshotPolls();
        // Map changes retain visible stage slots but cancel pending actions before the next draw.
        EmitSignal(SignalName.DelayedPicturesCleared);
    }

    internal void RestoreBridgedPicture(SavedPicture picture)
    {
        InvalidatePictureStateCache();
        // A saved slot is an immediate, absolute draw, even when its source command had a delay.
        int[] args = picture.Args.ToArray();
        if (args.Length > 0) args[0] = 0;
        if (args.Length > 11) args[11] = 0;
        int[] animate = picture.Animate?.ToArray() ?? [];
        if (animate.Length > 0) animate[0] = 0;
        _pictures[picture.Number] = new PictureCmd
        {
            Number = picture.Number,
            Action = PictureAction.Draw,
            File = picture.File,
            Text = picture.Text,
            Kind = (byte)picture.Kind,
            Anchor = (byte)picture.Anchor,
            Args = args,
            Animate = animate,
            ScaleMode = (byte)(picture.Flags?.GetValueOrDefault("scale_mode") ?? 0),
            BlendMode = (byte)(picture.Flags?.GetValueOrDefault("blend") ?? 0),
        };
        _bridgedPictures[picture.Number] = new(null, picture.Effects290.HasValue || picture.RollbackEffects290 != null);
    }

    private void InvalidateBridgedRange(int lo, int hi, bool erase = false, bool effect = false)
    {
        if (_bridgedPictures.Count == 0) return;
        _pictureKeysToRemove.Clear();
        foreach (int slot in _bridgedPictures.Keys)
        {
            if (slot >= lo && slot <= hi)
                _pictureKeysToRemove.Add(slot);
        }
        for (int i = 0; i < _pictureKeysToRemove.Count; i++)
        {
            int slot = _pictureKeysToRemove[i];
            if (erase)
                _bridgedPictures.Remove(slot);
            else
                _bridgedPictures[slot] = new(null, effect || _bridgedPictures[slot].HasEffect);
        }
        _pictureKeysToRemove.Clear();
    }

    private void InvalidateBridgedEffect(int[] args)
    {
        if (args.Length < 4)
        {
            InvalidateBridgedPictureCache();
            return;
        }
        int lo = Math.Min(args[2], args[3]), hi = Math.Max(args[2], args[3]);
        if (lo == hi)
        {
            if (_bridgedPictures.ContainsKey(lo)) _bridgedPictures[lo] = new(null, true);
            return;
        }
        InvalidateBridgedRange(lo, hi, effect: true);
    }

    private void InvalidateBridgedCommand(PictureCmd cmd)
    {
        bool erase = IsImmediateZeroFadeErase(cmd);
        if (TryGetSpanRange(cmd, out int lo, out int hi))
            InvalidateBridgedRange(lo, hi, erase);
        else if (erase)
            _bridgedPictures.Remove(cmd.Number);
        else
            InvalidateBridgedPictureSlot(cmd.Number);
        if (cmd.Action is PictureAction.Draw or PictureAction.Set)
            _bridgedPictures.TryAdd(cmd.Number, default);
    }

    private bool CanCacheStaticPicture(PictureCmd cmd)
    {
        ReadOnlySpan<int> args = cmd.Args;
        if (cmd.Relative || cmd.KeepShift || cmd.BlendMode == 15
            || args is [> 0, ..] || args.Contains(PictureUnchanged)
            || cmd.Animate.AsSpan().ContainsAnyExcept(0))
            return false;
        // PictureStage hides zero-tone raster windows until an effect changes their brightness.
        if (cmd.Kind is 3 or 4 && cmd.BlendMode == 0 && args.Length >= 16
            && (args[10] & 0x02000000) != 0 && args[13] <= 0 && args[14] <= 0 && args[15] <= 0)
            return false;

        // AssetDB resolves relative prefixes and either slash before looking up live thumbnails.
        var file = cmd.File.AsSpan().TrimStart().TrimStart("./\\");
        if (file.StartsWith("<") || file.StartsWith("Save/", StringComparison.OrdinalIgnoreCase)
            || file.StartsWith(@"Save\", StringComparison.OrdinalIgnoreCase)
            || file.StartsWith("DLC_Data/save_sd_", StringComparison.OrdinalIgnoreCase)
            || file.StartsWith(@"DLC_Data\save_sd_", StringComparison.OrdinalIgnoreCase))
            return false;
        if (OperatingSystem.IsIOS() && cmd.Number == 5) return false;
        for (int i = 0; i < _delayedPictures.Count; i++)
            if (_delayedPictures[i].Slot == cmd.Number) return false;
        return true;
    }

    private bool IsRepeatedStaticPicture(PictureCmd cmd, int delay)
    {
        if (delay != 0 || cmd.HasSpan || cmd.Action is not (PictureAction.Draw or PictureAction.Set))
        {
            InvalidateBridgedCommand(cmd);
            return false;
        }
        _bridgedPictures.TryGetValue(cmd.Number, out var previous);
        if (previous.HasEffect) return false;
        if (!CanCacheStaticPicture(cmd))
        {
            _bridgedPictures[cmd.Number] = default;
            return false;
        }
        // Opcode 150 owns immutable command payloads. Compare the full wire values, including lengths.
        if (previous.StaticCommand is { } last && last.Action == cmd.Action
            && last.Kind == cmd.Kind && last.Anchor == cmd.Anchor && last.ScaleMode == cmd.ScaleMode
            && last.BlendMode == cmd.BlendMode && last.File == cmd.File && last.Text == cmd.Text
            && last.Args.AsSpan().SequenceEqual(cmd.Args) && last.Animate.AsSpan().SequenceEqual(cmd.Animate))
            return true;
        _bridgedPictures[cmd.Number] = new(cmd, false);
        return false;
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
        int delay = GetPictureDelay(cmd);
        if (cmd.Action != PictureAction.DelayReset && delay > 0)
        {
            EnqueueDelayedPicture(cmd, delay);
        }
        else
        {
            ApplyPictureImmediate(cmd, cancelPendingOnErase: true);
        }
        if (EmitPictureSignals && QueuePictureSignals && !TrackPicturesOnly && IsRepeatedStaticPicture(cmd, delay))
            return;
        InvalidatePictureStateCacheForCommand(cmd);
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
                InvalidatePictureStateCache();
                InvalidateBridgedPictureSlot(entry.Slot);
                if (entry.Cmd.Action is PictureAction.Draw or PictureAction.Set)
                    _bridgedPictures.TryAdd(entry.Slot, default);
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
        _bridgedPictures.Clear();
        InvalidatePictureStateCache();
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
                _bridgedPictures[snap.Number] = default;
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
}
