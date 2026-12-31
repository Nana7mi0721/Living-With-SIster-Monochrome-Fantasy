using System;
using System.Threading;

namespace Lwsmf.Presentation;

internal sealed class MediaPakDecodeBudget(bool isMobile) : IDisposable
{
    private const long MiB = 1024L * 1024;
    private const long LargeCanvasBytes = 16 * MiB;
    private static readonly SemaphoreSlim LargeDecode = new(1, 1);
    private readonly long _limit = (isMobile ? 256 : 384) * MiB;
    private (int Width, int Height) _canvas;
    private long _patchBytes;
    private bool _holdsGate;

    internal long ReservedBytes { get; private set; }

    internal bool TryReserveCanvas(int width, int height, out string? error) =>
        TryReserve(width, height, 0, 0, out error);

    internal bool TryReserveDelta(int width, int height, int patchWidth, int patchHeight,
        bool cacheable, out string? error)
    {
        long canvas = (long)width * height * 4;
        long patch = (long)patchWidth * patchHeight * 4;
        // Cached paths can hold a snapshot, rented canvas and GetData patch together.
        // The owned path trades each native image for its managed copy in turn.
        long workspace = cacheable ? 2 * canvas + patch : canvas;
        return TryReserve(width, height, patch, workspace, out error);
    }

    private bool TryReserve(int width, int height, long patch, long workspace, out string? error)
    {
        if (ReservedBytes != 0 && _canvas != (width, height))
        {
            error = "delta base size mismatch";
            return false;
        }

        // A chain has one base canvas. Ancestor patches stay live, but only one
        // frame applies a patch at a time, so their workspaces never overlap.
        long canvas = (long)width * height * 4;
        long peak = canvas + _patchBytes + patch + workspace;
        if (peak > _limit)
        {
            error = $"image decode memory budget exceeded ({_limit / MiB} MiB)";
            return false;
        }

        // The entire synchronous chain owns one permit, including its unwind.
        if (canvas >= LargeCanvasBytes && !_holdsGate)
        {
            LargeDecode.Wait();
            _holdsGate = true;
        }
        _canvas = (width, height);
        _patchBytes += patch;
        ReservedBytes = Math.Max(ReservedBytes, peak);
        error = null;
        return true;
    }

    public void Dispose()
    {
        ReservedBytes = 0;
        _patchBytes = 0;
        if (_holdsGate)
        {
            _holdsGate = false;
            LargeDecode.Release();
        }
    }
}
