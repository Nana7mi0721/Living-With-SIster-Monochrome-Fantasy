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

        public void Release()
        {
            CloseTimerHandle();
            ReleasePeriodIfHeld();
        }

        public void DisposeFinal()
        {
            Release();
            GC.SuppressFinalize(this);
        }

        ~NativeResources()
        {
            Release();
        }

        private void CloseTimerHandle()
        {
            SafeWaitHandle? handle = Interlocked.Exchange(ref _timerHandle, null);
            handle?.Dispose();
        }

        private void ReleasePeriodIfHeld()
        {
            if (Interlocked.Exchange(ref _periodAcquired, 0) == 1)
                ReleaseGlobalPeriod();
        }
    }

    private readonly object _gate = new();
    private readonly NativeResources _resources = new();
    private long _anchorTicks;
    private long _frameIndex;
    private int _scheduledFps;
    private double _spinLeadSeconds;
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
                ResetScheduleLocked();
            return ok;
        }
    }

    public void Release()
    {
        lock (_gate)
        {
            ResetScheduleLocked();
            _resources.Release();
        }
    }

    public void ResetSchedule()
    {
        lock (_gate)
        {
            ResetScheduleLocked();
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

            long now = Stopwatch.GetTimestamp();
            if (_anchorTicks == 0 || _scheduledFps != targetFps)
            {
                ResetScheduleLocked(now, targetFps);
                return;
            }

            _frameIndex++;
            long elapsedTicks = (long)(((Int128)_frameIndex * freq + (targetFps / 2)) / targetFps);
            deadline = _anchorTicks + elapsedTicks;

            if (now >= deadline)
            {
                long periodTicks = Math.Max(1L, freq / targetFps);
                long overshootTicks = now - deadline;
                if (overshootTicks > periodTicks / 2)
                {
                    ResetScheduleLocked(now, targetFps);
                }
                else if (overshootTicks > 0)
                {
                    // A mild overshoot must not compress the next slot: sliding the grid
                    // with the overshoot keeps the cadence at one full period instead of
                    // period - overshoot, which would show up as a one-frame sawtooth.
                    _anchorTicks += overshootTicks;
                }
                return;
            }

            scheduleAnchor = _anchorTicks;
            spinLeadTicks = (long)(_spinLeadSeconds * freq);
            timerHandle = _resources.TryAcquireTimerHandle(out addedRef);
        }

        try
        {
            WaitUntilTicks(deadline, freq, addedRef ? timerHandle : null, spinLeadTicks, scheduleAnchor);
        }
        finally
        {
            if (addedRef && timerHandle != null)
                timerHandle.DangerousRelease();
        }
    }

    private void WaitUntilTicks(long deadline, long freq, SafeWaitHandle? timerHandle,
        long spinLeadTicks, long scheduleAnchor)
    {
        long remaining = deadline - Stopwatch.GetTimestamp();
        if (remaining <= 0)
            return;

        if (timerHandle != null)
        {
            IntPtr rawHandle = timerHandle.DangerousGetHandle();
            if (rawHandle != IntPtr.Zero && remaining > spinLeadTicks)
            {
                long wakeTargetTicks = deadline - spinLeadTicks;
                long sleepTicks = remaining - spinLeadTicks;
                long dueTime100Ns = -(long)(((Int128)sleepTicks * 10_000_000L) / freq);
                if (dueTime100Ns < 0
                    && SetWaitableTimer(rawHandle, ref dueTime100Ns, 0, IntPtr.Zero, IntPtr.Zero, false)
                    && WaitForSingleObject(rawHandle, 200) == WaitObject0)
                {
                    long overshootTicks = Stopwatch.GetTimestamp() - wakeTargetTicks;
                    lock (_gate)
                    {
                        // A reset during the wait starts a new schedule with its own lead.
                        if (_anchorTicks == scheduleAnchor)
                            _spinLeadSeconds = NextSpinLeadSeconds(_spinLeadSeconds, overshootTicks, freq);
                    }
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

    private void ResetScheduleLocked(long anchorTicks = 0, int targetFps = 0)
    {
        _anchorTicks = anchorTicks;
        _frameIndex = 0;
        _scheduledFps = targetFps;
        _spinLeadSeconds = InitialSpinLeadSeconds;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            lock (_gate)
            {
                _disposed = true;
                ResetScheduleLocked();
                _resources.DisposeFinal();
            }
        }
        else
        {
            Volatile.Write(ref _disposed, true);
            _resources.Release();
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
