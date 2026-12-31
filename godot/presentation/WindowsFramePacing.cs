using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using Godot;
using Microsoft.Win32.SafeHandles;

namespace Lwsmf.Presentation;

/// <summary>
/// Windows desktop frame-pacing helper: acquires a ref-counted 1 ms timer period
/// and provides a high-resolution pre-present deadline wait for high-refresh displays
/// running at lower target frame rates (60/90/120 FPS) under DWM composition.
/// Non-Windows platforms are safe no-ops.
/// </summary>
[GlobalClass]
public partial class WindowsFramePacing : RefCounted
{
    private const uint TimerPeriodMs = 1;
    private const uint TimerrNoError = 0;
    private const uint CreateWaitableTimerHighResolution = 0x00000002;
    private const uint TimerAllAccess = 0x001F0003;
    private const uint WaitObject0 = 0;
    internal const double InitialSpinLeadSeconds = 0.00100;
    private const double SpinSafetyMarginSeconds = 0.00035;
    private const double MinSpinLeadSeconds = 0.00040;
    private const double MaxSpinLeadSeconds = 0.00250;
    private const double SpinLeadDecayAlpha = 0.0075;
    private const double FallbackSpinLeadSeconds = 0.00180;

    private static readonly object s_globalPeriodGate = new();
    private static int s_globalPeriodRefCount;

    // Owns the Win32 waitable timer handle (as a ref-counted SafeWaitHandle) and global period
    // reference independently of GodotObject's native finalizer so explicit Release() never
    // closes a handle while a waiter thread is inside WaitForSingleObject.
    private sealed class NativeResources
    {
        private SafeWaitHandle? _timerHandle;
        private int _periodAcquired;

        public bool Acquire()
        {
            if (!OperatingSystem.IsWindows())
                return false;

            if (Interlocked.CompareExchange(ref _periodAcquired, 1, 0) == 0)
            {
                if (!AcquireGlobalPeriod())
                {
                    Volatile.Write(ref _periodAcquired, 0);
                    return false;
                }
            }

            SafeWaitHandle? current = Volatile.Read(ref _timerHandle);
            if (current == null || current.IsInvalid || current.IsClosed)
            {
                IntPtr created = CreateWaitableTimerExW(
                    IntPtr.Zero,
                    IntPtr.Zero,
                    CreateWaitableTimerHighResolution,
                    TimerAllAccess);
                if (created != IntPtr.Zero && created != new IntPtr(-1))
                {
                    var handle = new SafeWaitHandle(created, ownsHandle: true);
                    SafeWaitHandle? prev = Interlocked.CompareExchange(ref _timerHandle, handle, current);
                    if (!ReferenceEquals(prev, current))
                    {
                        handle.Dispose();
                    }
                    else
                    {
                        prev?.Dispose();
                    }
                }
            }

            return true;
        }

        // Acquires a SafeWaitHandle reference for one WaitUntilTicks call so concurrent
        // Release()/Dispose() defers CloseHandle until DangerousRelease runs.
        public SafeWaitHandle? TryAcquireTimerHandle(out bool addedRef)
        {
            addedRef = false;
            SafeWaitHandle? handle = Volatile.Read(ref _timerHandle);
            if (handle == null || handle.IsInvalid || handle.IsClosed)
                return null;
            try
            {
                handle.DangerousAddRef(ref addedRef);
                return handle;
            }
            catch (ObjectDisposedException)
            {
                if (addedRef)
                {
                    handle.DangerousRelease();
                    addedRef = false;
                }
                return null;
            }
        }

        public bool IsAcquired => Volatile.Read(ref _periodAcquired) != 0;

        public void Release(bool fromFinalizer = false)
        {
            CloseTimerHandle();
            ReleasePeriodIfHeld(fromFinalizer);
        }

        public void DisposeFinal()
        {
            Release(fromFinalizer: false);
            GC.SuppressFinalize(this);
        }

        ~NativeResources()
        {
            Release(fromFinalizer: true);
        }

        private void CloseTimerHandle()
        {
            SafeWaitHandle? handle = Interlocked.Exchange(ref _timerHandle, null);
            handle?.Dispose();
        }

        private void ReleasePeriodIfHeld(bool fromFinalizer)
        {
            if (Interlocked.Exchange(ref _periodAcquired, 0) != 1)
                return;
            if (fromFinalizer)
                ThreadPool.UnsafeQueueUserWorkItem(static _ => ReleaseGlobalPeriod(), null);
            else
                ReleaseGlobalPeriod();
        }
    }

    private readonly object _gate = new();
    private readonly NativeResources _resources = new();
    private FrameSchedule _schedule;
    private bool _disposed;

    public bool IsActive => _resources.IsAcquired;

    public bool Acquire()
    {
        if (!OperatingSystem.IsWindows())
            return false;
        lock (_gate)
        {
            if (_disposed)
                return false;
            bool wasActive = _resources.IsAcquired;
            bool ok = _resources.Acquire();
            if (ok && !wasActive)
                _schedule.Reset();
            return ok;
        }
    }

    public void Release()
    {
        lock (_gate)
        {
            _schedule.Reset();
            _resources.Release();
        }
    }

    public void ResetSchedule()
    {
        lock (_gate)
        {
            _schedule.Reset();
        }
    }

    public void WaitForNextFrame(int targetFps)
    {
        if (!OperatingSystem.IsWindows() || targetFps <= 0)
            return;

        SafeWaitHandle? timerHandle = null;
        bool addedRef = false;
        long deadline, scheduleAnchor, spinLeadTicks;
        long freq = Stopwatch.Frequency;
        if (freq <= 0)
            return;

        lock (_gate)
        {
            if (_disposed)
                return;
            if (!_resources.IsAcquired && !_resources.Acquire())
                return;

            if (!_schedule.TryBeginFrame(Stopwatch.GetTimestamp(), targetFps, freq, out deadline))
                return;

            scheduleAnchor = _schedule.AnchorTicks;
            spinLeadTicks = (long)(_schedule.SpinLeadSeconds * freq);
            timerHandle = _resources.TryAcquireTimerHandle(out addedRef);
        }

        try
        {
            long? timerOvershoot = WaitUntilTicks(deadline, freq, timerHandle, spinLeadTicks);
            long afterWait = Stopwatch.GetTimestamp();
            lock (_gate)
            {
                if (!_disposed && _schedule.AnchorTicks == scheduleAnchor && _schedule.Fps == targetFps)
                    _schedule.FinishWait(afterWait, deadline, freq, timerOvershoot);
            }
        }
        finally
        {
            if (addedRef && timerHandle != null)
                timerHandle.DangerousRelease();
        }
    }

    private long? WaitUntilTicks(long deadline, long freq, SafeWaitHandle? timerHandle, long spinLeadTicks)
    {
        long remaining = deadline - Stopwatch.GetTimestamp();
        if (remaining <= 0)
            return null;

        long? timerOvershoot = null;
        if (timerHandle != null)
        {
            timerOvershoot = WaitForTimer(timerHandle, remaining, spinLeadTicks, deadline, freq);
            // If the waitable timer timed out or failed early, sleep down to the spin window
            // instead of busy-waiting for hundreds of milliseconds.
            if (!timerOvershoot.HasValue)
            {
                long fallbackSpinLeadTicks = Math.Max(spinLeadTicks, (long)(FallbackSpinLeadSeconds * freq));
                while (!Volatile.Read(ref _disposed) && (remaining = deadline - Stopwatch.GetTimestamp()) > fallbackSpinLeadTicks)
                {
                    int sleepMs = (int)((remaining - fallbackSpinLeadTicks) * 1000L / freq);
                    Thread.Sleep(Math.Clamp(sleepMs, 1, 50));
                }
            }
        }
        else
        {
            long fallbackSpinLeadTicks = (long)(FallbackSpinLeadSeconds * freq);
            while (!Volatile.Read(ref _disposed) && (remaining = deadline - Stopwatch.GetTimestamp()) > fallbackSpinLeadTicks)
            {
                int sleepMs = (int)((remaining - fallbackSpinLeadTicks) * 1000L / freq);
                Thread.Sleep(Math.Max(1, sleepMs));
            }
        }

        while (!Volatile.Read(ref _disposed) && Stopwatch.GetTimestamp() < deadline)
            Thread.SpinWait(16);
        return timerOvershoot;
    }

    internal static long? WaitForTimer(SafeWaitHandle timerHandle, long remaining, long spinLeadTicks,
        long deadline, long freq)
    {
        // A spin-only frame must still let a previously inflated lead decay.
        if (remaining <= spinLeadTicks) return 0;
        IntPtr rawHandle = timerHandle.DangerousGetHandle();
        long sleepTicks = remaining - spinLeadTicks;
        long dueTime100Ns = -(long)(((Int128)sleepTicks * 10_000_000L) / freq);
        if (rawHandle != IntPtr.Zero && dueTime100Ns < 0
            && SetWaitableTimer(rawHandle, ref dueTime100Ns, 0, IntPtr.Zero, IntPtr.Zero, false)
            && WaitForSingleObject(rawHandle, 200) == WaitObject0)
            return Stopwatch.GetTimestamp() - (deadline - spinLeadTicks);
        return null;
    }

    // Overshoot is relative to the timer target, so only the safety margin needs adding.
    // Cover spikes on the very next frame and release the extra lead gradually.
    internal static double NextSpinLeadSeconds(double currentLead, long overshootTicks, long freq)
    {
        double target = SpinSafetyMarginSeconds + Math.Max(0L, overshootTicks) / (double)freq;
        double next = target >= currentLead
            ? target
            : currentLead + (target - currentLead) * SpinLeadDecayAlpha;
        return Math.Clamp(next, MinSpinLeadSeconds, MaxSpinLeadSeconds);
    }

    // Accessed under _gate. The wait itself runs outside the lock and may outlive a reset.
    internal struct FrameSchedule
    {
        internal long AnchorTicks { get; private set; }
        internal long FrameIndex { get; private set; }
        internal int Fps { get; private set; }
        internal double SpinLeadSeconds { get; private set; }

        internal void Reset(long anchorTicks = 0, int targetFps = 0)
        {
            AnchorTicks = anchorTicks;
            FrameIndex = 0;
            Fps = targetFps;
            SpinLeadSeconds = InitialSpinLeadSeconds;
        }

        internal bool TryBeginFrame(long now, int targetFps, long freq, out long deadline)
        {
            if (AnchorTicks == 0 || Fps != targetFps)
            {
                Reset(now, targetFps);
                deadline = now;
                return false;
            }
            FrameIndex++;
            deadline = AnchorTicks + (long)(((Int128)FrameIndex * freq + Fps / 2) / Fps);
            if (now < deadline) return true;
            AdjustForLateFrame(now, deadline, freq);
            return false;
        }

        internal void FinishWait(long afterWait, long deadline, long freq, long? timerOvershoot)
        {
            if (timerOvershoot.HasValue)
                SpinLeadSeconds = NextSpinLeadSeconds(SpinLeadSeconds, timerOvershoot.Value, freq);
            if (afterWait > deadline)
                AdjustForLateFrame(afterWait, deadline, freq);
        }

        private void AdjustForLateFrame(long now, long deadline, long freq)
        {
            // Slide the grid so a late frame never shortens the next period.
            long overshoot = now - deadline;
            if (overshoot > (freq / Fps) / 2)
                Reset(now, Fps);
            else
                AnchorTicks += overshoot;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            lock (_gate)
            {
                _disposed = true;
                _schedule.Reset();
                _resources.DisposeFinal();
            }
        }
        else
        {
            Volatile.Write(ref _disposed, true);
            _resources.Release(fromFinalizer: true);
        }
        base.Dispose(disposing);
    }

    private static bool AcquireGlobalPeriod()
    {
        if (!OperatingSystem.IsWindows())
            return false;
        lock (s_globalPeriodGate)
        {
            if (s_globalPeriodRefCount == 0)
            {
                if (timeBeginPeriod(TimerPeriodMs) != TimerrNoError)
                    return false;
            }
            s_globalPeriodRefCount++;
            return true;
        }
    }

    private static void ReleaseGlobalPeriod()
    {
        if (!OperatingSystem.IsWindows())
            return;
        lock (s_globalPeriodGate)
        {
            if (s_globalPeriodRefCount <= 0)
                return;
            s_globalPeriodRefCount--;
            if (s_globalPeriodRefCount == 0)
                timeEndPeriod(TimerPeriodMs);
        }
    }

    [DllImport("winmm.dll")]
    private static extern uint timeBeginPeriod(uint uPeriod);

    [DllImport("winmm.dll")]
    private static extern uint timeEndPeriod(uint uPeriod);

    [DllImport("kernel32.dll", EntryPoint = "CreateWaitableTimerExW", SetLastError = true)]
    private static extern IntPtr CreateWaitableTimerExW(
        IntPtr lpTimerAttributes,
        IntPtr lpTimerName,
        uint dwFlags,
        uint dwDesiredAccess);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetWaitableTimer(
        IntPtr hTimer,
        ref long pDueTime,
        int lPeriod,
        IntPtr pfnCompletionRoutine,
        IntPtr lpArgToCompletionRoutine,
        [MarshalAs(UnmanagedType.Bool)] bool fResume);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);
}
