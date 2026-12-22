using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using Godot;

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
    private const double HighResSpinLeadSeconds = 0.00125;
    private const double MinSpinLeadSeconds = 0.00085;
    private const double MaxSpinLeadSeconds = 0.00160;
    private const double SpinLeadOvershootAlpha = 0.10;
    private const double FallbackSpinLeadSeconds = 0.00180;

    private static readonly object s_globalPeriodGate = new();
    private static int s_globalPeriodRefCount;

    // Owns the Win32 waitable timer handle and global period reference independently of
    // GodotObject's native finalizer so explicit Release() never suppresses RefCounted cleanup.
    private sealed class NativeResources
    {
        private IntPtr _timerHandle;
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

            if (Volatile.Read(ref _timerHandle) == IntPtr.Zero)
            {
                IntPtr created = CreateWaitableTimerExW(
                    IntPtr.Zero,
                    IntPtr.Zero,
                    CreateWaitableTimerHighResolution,
                    TimerAllAccess);
                if (created != IntPtr.Zero)
                {
                    IntPtr prev = Interlocked.CompareExchange(ref _timerHandle, created, IntPtr.Zero);
                    if (prev != IntPtr.Zero)
                        CloseHandle(created);
                }
            }

            return true;
        }

        public IntPtr TimerHandle => Volatile.Read(ref _timerHandle);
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
            IntPtr handle = Interlocked.Exchange(ref _timerHandle, IntPtr.Zero);
            if (handle != IntPtr.Zero && OperatingSystem.IsWindows())
                CloseHandle(handle);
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
    private double _spinLeadOvershootSeconds;

    public bool IsActive => _resources.IsAcquired;

    public bool Acquire()
    {
        if (!OperatingSystem.IsWindows())
            return false;
        lock (_gate)
        {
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

        IntPtr timerHandle;
        long deadline;
        long freq = Stopwatch.Frequency;
        if (freq <= 0)
            return;

        lock (_gate)
        {
            if (!_resources.IsAcquired && !_resources.Acquire())
                return;
            timerHandle = _resources.TimerHandle;

            long now = Stopwatch.GetTimestamp();
            if (_anchorTicks == 0 || _scheduledFps != targetFps)
            {
                _anchorTicks = now;
                _frameIndex = 0;
                _scheduledFps = targetFps;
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
                    _anchorTicks = now;
                    _frameIndex = 0;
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
        }

        WaitUntilTicks(deadline, freq, timerHandle);
    }

    private void WaitUntilTicks(long deadline, long freq, IntPtr timerHandle)
    {
        long remaining = deadline - Stopwatch.GetTimestamp();
        if (remaining <= 0)
            return;

        if (timerHandle != IntPtr.Zero)
        {
            long spinLeadTicks = (long)(SpinLeadSeconds() * freq);
            if (remaining > spinLeadTicks)
            {
                long wakeTargetTicks = deadline - spinLeadTicks;
                long sleepTicks = remaining - spinLeadTicks;
                long dueTime100Ns = -(long)(((Int128)sleepTicks * 10_000_000L) / freq);
                if (dueTime100Ns < 0
                    && SetWaitableTimer(timerHandle, ref dueTime100Ns, 0, IntPtr.Zero, IntPtr.Zero, false))
                {
                    WaitForSingleObject(timerHandle, 200);
                    RecordWakeOvershoot(Stopwatch.GetTimestamp() - wakeTargetTicks, freq);
                }
            }
        }
        else
        {
            long fallbackSpinLeadTicks = (long)(FallbackSpinLeadSeconds * freq);
            while ((remaining = deadline - Stopwatch.GetTimestamp()) > fallbackSpinLeadTicks)
            {
                int sleepMs = (int)((remaining - fallbackSpinLeadTicks) * 1000L / freq);
                Thread.Sleep(Math.Max(1, sleepMs));
            }
        }

        while (Stopwatch.GetTimestamp() < deadline)
            Thread.SpinWait(16);
    }

    // The high-resolution waitable timer occasionally wakes past its due time. The
    // exponential average of that overshoot widens the spin lead so the deadline is
    // still met, bounded by the fixed minimum/maximum so the busy wait stays cheap.
    private double SpinLeadSeconds()
    {
        double lead = HighResSpinLeadSeconds + _spinLeadOvershootSeconds;
        if (lead < MinSpinLeadSeconds)
            return MinSpinLeadSeconds;
        if (lead > MaxSpinLeadSeconds)
            return MaxSpinLeadSeconds;
        return lead;
    }

    private void RecordWakeOvershoot(long overshootTicks, long freq)
    {
        if (freq <= 0)
            return;
        double sample = (double)overshootTicks / freq;
        if (sample < 0.0)
            sample = 0.0;
        double next = (_spinLeadOvershootSeconds * (1.0 - SpinLeadOvershootAlpha)) + (sample * SpinLeadOvershootAlpha);
        double maxOvershoot = MaxSpinLeadSeconds - HighResSpinLeadSeconds;
        if (next > maxOvershoot)
            next = maxOvershoot;
        if (next < 0.0)
            next = 0.0;
        _spinLeadOvershootSeconds = next;
    }

    private void ResetScheduleLocked()
    {
        _anchorTicks = 0;
        _frameIndex = 0;
        _scheduledFps = 0;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            lock (_gate)
            {
                ResetScheduleLocked();
                _resources.DisposeFinal();
            }
        }
        else
        {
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

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);
}
