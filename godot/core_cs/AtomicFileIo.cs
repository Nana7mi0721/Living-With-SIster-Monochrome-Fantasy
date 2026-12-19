using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace Lwsmf.Core;

/// <summary>
/// Crash-safe atomic file replacement via temporary file write, fsync, and overwrite move.
/// All text writes use UTF-8 without a byte-order mark.
/// </summary>
internal static class AtomicFileIo
{
    internal static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    internal static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;
    internal static readonly StringComparison PathComparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase
        : StringComparison.Ordinal;
    private static readonly int[] MoveRetryDelaysMs = [15, 45, 75];
    private const int PathLockStripeCount = 64;
    private static readonly object[] PathLockStripes = CreatePathLockStripes();

    private static object[] CreatePathLockStripes()
    {
        var stripes = new object[PathLockStripeCount];
        for (int i = 0; i < stripes.Length; i++) stripes[i] = new object();
        return stripes;
    }

    internal static string NormalizePathKey(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        try
        {
            string full = Path.GetFullPath(path);
            string root = Path.GetPathRoot(full) ?? "";
            if (full.Length > root.Length)
                full = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return full;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return path;
        }
    }

    /// <summary>Process-local striped lock serializing same-path writes across saves/imports.</summary>
    internal static object LockForPath(string path)
    {
        return PathLockStripes[StripeIndexForPath(path)];
    }

    internal static int StripeIndexForPath(string path)
    {
        string key = NormalizePathKey(path);
        int hash = PathComparer.GetHashCode(key) & int.MaxValue;
        return hash % PathLockStripeCount;
    }

    /// <summary>Acquires path stripe locks in ascending stripe index order to prevent multi-file deadlocks.</summary>
    internal static MultiPathLockScope AcquirePathLocks(IEnumerable<string> paths)
    {
        var indices = new List<int>();
        foreach (string p in paths)
        {
            int idx = StripeIndexForPath(p);
            if (!indices.Contains(idx))
                indices.Add(idx);
        }
        indices.Sort();
        var acquired = new List<object>(indices.Count);
        try
        {
            foreach (int idx in indices)
            {
                object gate = PathLockStripes[idx];
                Monitor.Enter(gate);
                acquired.Add(gate);
            }
            return new MultiPathLockScope(acquired);
        }
        catch
        {
            for (int i = acquired.Count - 1; i >= 0; i--)
                Monitor.Exit(acquired[i]);
            throw;
        }
    }

    internal readonly struct MultiPathLockScope : IDisposable
    {
        private readonly List<object>? _gates;
        public MultiPathLockScope(List<object> gates) => _gates = gates;
        public void Dispose()
        {
            if (_gates == null) return;
            for (int i = _gates.Count - 1; i >= 0; i--)
                Monitor.Exit(_gates[i]);
        }
    }

    internal static void WriteText(string path, string content)
    {
        lock (LockForPath(path))
        {
            EnsureParentDirectory(path);
            string temp = CreateTempPath(path);
            try
            {
                using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
                using (var writer = new StreamWriter(stream, Utf8NoBom))
                {
                    writer.Write(content);
                    writer.Flush();
                    stream.Flush(true);
                }
                MoveWithRetry(temp, path);
                FsyncParentDirectory(path);
            }
            catch
            {
                TryDelete(temp);
                throw;
            }
        }
    }

    internal static void WriteBytes(string path, ReadOnlySpan<byte> data)
    {
        lock (LockForPath(path))
        {
            EnsureParentDirectory(path);
            string temp = CreateTempPath(path);
            try
            {
                using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    stream.Write(data);
                    stream.Flush(true);
                }
                MoveWithRetry(temp, path);
                FsyncParentDirectory(path);
            }
            catch
            {
                TryDelete(temp);
                throw;
            }
        }
    }

    /// <summary>POSIX durability: fsync the parent directory after the atomic rename.</summary>
    internal static void FsyncParentDirectory(string path)
    {
        if (OperatingSystem.IsWindows()) return;
        try
        {
            string? dir = Path.GetDirectoryName(Path.GetFullPath(path));
            if (string.IsNullOrEmpty(dir)) return;
            int fd = PosixOpen(dir, 0);
            if (fd < 0) return;
            try { _ = PosixFsync(fd); }
            finally { _ = PosixClose(fd); }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
        }
    }

    [DllImport("libc", SetLastError = true, EntryPoint = "open")]
    private static extern int PosixOpen(string path, int flags);

    [DllImport("libc", SetLastError = true, EntryPoint = "fsync")]
    private static extern int PosixFsync(int fd);

    [DllImport("libc", SetLastError = true, EntryPoint = "close")]
    private static extern int PosixClose(int fd);

    private static void MoveWithRetry(string temp, string path)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                File.Move(temp, path, overwrite: true);
                return;
            }
            catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException)
                                       && attempt < MoveRetryDelaysMs.Length
                                       && File.Exists(temp))
            {
                Thread.Sleep(MoveRetryDelaysMs[attempt]);
            }
        }
    }

    private static string CreateTempPath(string path) =>
        $"{path}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";

    private static void EnsureParentDirectory(string path)
    {
        string? dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }
    }

    internal static void TryDelete(string path)
    {
        if (!File.Exists(path)) return;
        try { File.Delete(path); } catch { }
    }
}
