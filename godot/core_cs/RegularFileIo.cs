using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Lwsmf.Core;

/// <summary>
/// Safe regular-file validation and opening helpers that reject symbolic links,
/// reparse points, directories, and device files atomically at open time.
/// </summary>
internal static class RegularFileIo
{
    private const int DefaultBufferSize = 16 * 1024;

    private const uint GenericRead = 0x80000000;
    private const uint OpenExisting = 3;
    private const uint FileFlagOpenReparsePoint = 0x00200000;
    private const uint FileFlagSequentialScan = 0x08000000;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const uint FileTypeDisk = 1;
    private const int ErrorFileNotFound = 2;
    private const int ErrorPathNotFound = 3;
    private const int ErrorAccessDenied = 5;

    private const int AtFdcwd = -100;
    private const int ErrnoEloop = 40;
    private const int ErrnoDarwinEloop = 62;
    private const int ErrnoEnoent = 2;
    private const int ErrnoEnotdir = 20;
    private const int ErrnoEacces = 13;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetFileType(SafeFileHandle hFile);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern uint GetFinalPathNameByHandleW(
        SafeFileHandle hFile,
        StringBuilder lpszFilePath,
        uint cchFilePath,
        uint dwFlags);

    [DllImport("libc", SetLastError = true, CharSet = CharSet.Ansi)]
    private static extern int open(string pathname, int flags);

    [DllImport("libc", SetLastError = true, CharSet = CharSet.Ansi)]
    private static extern int openat(int dirfd, string pathname, int flags);

    [DllImport("libc", SetLastError = true)]
    private static extern int close(int fd);

    private static (int OReadOnly, int ODirectory, int ONoFollow, int OCloExec, int Eloop) PosixFlags()
    {
        if (OperatingSystem.IsMacOS() || OperatingSystem.IsIOS())
            return (0, 0x100000, 0x0100, 0x1000000, ErrnoDarwinEloop);
        Architecture arch = RuntimeInformation.ProcessArchitecture;
        if (arch is Architecture.Arm64 or Architecture.Arm)
            return (0, 0x4000, 0x8000, 0x80000, ErrnoEloop);
        return (0, 0x10000, 0x20000, 0x80000, ErrnoEloop);
    }

    public static bool IsRegularFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
                return false;
            FileAttributes attrs = info.Attributes;
            if ((attrs & (FileAttributes.ReparsePoint | FileAttributes.Directory | FileAttributes.Device)) != 0)
                return false;
            if (info.LinkTarget != null)
                return false;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>Rejects linked parent directories and linked or non-regular mutation targets.</summary>
    internal static string EnsureMutationPath(string path, string? verifiedRoot = null)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("File path cannot be empty.", nameof(path));
        string fullPath = Path.GetFullPath(path);
        string? parent = Path.GetDirectoryName(fullPath);
        if (string.IsNullOrEmpty(parent))
            throw new IOException("Mutation path has no parent directory.");
        EnsureDirectoryChain(parent, verifiedRoot);
        RejectExistingPath(fullPath);
        return fullPath;
    }

    /// <summary>
    /// Checks every existing directory in a path chain before filesystem mutation.
    /// When <paramref name="verifiedRoot"/> is provided, checks stop at that boundary.
    /// </summary>
    internal static void EnsureDirectoryChain(string directory, string? verifiedRoot = null)
    {
        if (string.IsNullOrWhiteSpace(directory))
            throw new ArgumentException("Directory path cannot be empty.", nameof(directory));

        string current = Path.GetFullPath(directory);
        string? rootStop = NormalizeRootBoundary(verifiedRoot);
        if (rootStop != null && IsWithinRoot(current, rootStop))
        {
            EnsureSubpathDirectoriesWithinRoot(rootStop, current);
            return;
        }

        while (true)
        {
            CheckDirectoryNode(current);
            string? parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, StringComparison.Ordinal))
                break;
            current = parent;
        }
    }

    public static void EnsureRegularFile(string path, string? verifiedRoot = null)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("File path cannot be empty.", nameof(path));
        string fullPath = Path.GetFullPath(path);
        string? parent = Path.GetDirectoryName(fullPath);
        if (string.IsNullOrEmpty(parent))
            throw new IOException("File path has no parent directory.");
        EnsureDirectoryChain(parent, verifiedRoot);
        var info = new FileInfo(fullPath);
        FileAttributes attrs;
        try
        {
            attrs = File.GetAttributes(fullPath);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            if (info.LinkTarget != null)
                throw new IOException($"Refusing symbolic link or reparse point: {Path.GetFileName(path)}");
            throw;
        }
        if ((attrs & FileAttributes.ReparsePoint) != 0 || info.LinkTarget != null)
            throw new IOException($"Refusing symbolic link or reparse point: {Path.GetFileName(fullPath)}");
        if ((attrs & FileAttributes.Directory) != 0)
            throw new IOException($"Refusing directory as regular file: {Path.GetFileName(fullPath)}");
        if ((attrs & FileAttributes.Device) != 0)
            throw new IOException($"Refusing device file: {Path.GetFileName(fullPath)}");
        if (!info.Exists)
            throw new FileNotFoundException("Regular file not found.", Path.GetFileName(fullPath));
    }

    public static FileStream OpenRead(
        string path,
        int bufferSize = DefaultBufferSize,
        FileOptions options = FileOptions.SequentialScan,
        string? verifiedRoot = null) =>
        OpenRead(path, FileShare.Read, bufferSize, options, verifiedRoot);

    public static FileStream OpenRead(
        string path,
        FileShare share,
        int bufferSize = DefaultBufferSize,
        FileOptions options = FileOptions.SequentialScan,
        string? verifiedRoot = null)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("File path cannot be empty.", nameof(path));

        string fullPath = Path.GetFullPath(path);
        string? rootStop = NormalizeRootBoundary(verifiedRoot);
        if (rootStop != null && !IsWithinRoot(fullPath, rootStop))
            throw new IOException($"Refusing file path outside root boundary: {Path.GetFileName(fullPath)}");

        if (OperatingSystem.IsWindows())
            return OpenReadWindows(fullPath, share, bufferSize, options, rootStop);
        return OpenReadPosix(fullPath, bufferSize, options, rootStop);
    }

    public static byte[] ReadAllBytesBounded(string path, long maxBytes, string? verifiedRoot = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxBytes);
        using FileStream fs = OpenRead(path, verifiedRoot: verifiedRoot);
        if (fs.Length > maxBytes)
            throw new InvalidDataException($"File exceeds maximum allowed size of {maxBytes} bytes: {Path.GetFileName(path)}");

        int initialCap = (int)Math.Min(fs.Length, Math.Min(maxBytes, 64 * 1024));
        using var ms = new MemoryStream(Math.Max(0, initialCap));
        byte[] buffer = new byte[DefaultBufferSize];
        long total = 0;
        while (true)
        {
            long remainingBudget = (maxBytes - total) + 1L;
            int toRead = (int)Math.Min(buffer.Length, remainingBudget);
            int read = fs.Read(buffer, 0, toRead);
            if (read == 0)
                break;
            total += read;
            if (total > maxBytes)
                throw new InvalidDataException($"File exceeds maximum allowed size of {maxBytes} bytes: {Path.GetFileName(path)}");
            ms.Write(buffer, 0, read);
        }
        return ms.ToArray();
    }

    private static FileStream OpenReadWindows(
        string fullPath,
        FileShare share,
        int bufferSize,
        FileOptions options,
        string? verifiedRoot)
    {
        string? parent = Path.GetDirectoryName(fullPath);
        if (string.IsNullOrEmpty(parent))
            throw new IOException("File path has no parent directory.");
        if (verifiedRoot != null)
            EnsureSubpathDirectoriesWithinRoot(verifiedRoot, parent);
        else
            EnsureDirectoryChain(parent);

        uint shareMode = (uint)(share & (FileShare.Read | FileShare.Write | FileShare.Delete));
        uint flags = FileFlagOpenReparsePoint | FileFlagBackupSemantics | ((options & FileOptions.SequentialScan) != 0 ? FileFlagSequentialScan : 0u);
        SafeFileHandle handle = CreateFileW(
            fullPath,
            GenericRead,
            shareMode,
            IntPtr.Zero,
            OpenExisting,
            flags,
            IntPtr.Zero);
        if (handle.IsInvalid)
        {
            int err = Marshal.GetLastWin32Error();
            handle.Dispose();
            if (err == ErrorFileNotFound)
                throw new FileNotFoundException("Regular file not found.", Path.GetFileName(fullPath));
            if (err == ErrorPathNotFound)
                throw new DirectoryNotFoundException($"Directory not found for: {Path.GetFileName(fullPath)}");
            if (err == ErrorAccessDenied)
                throw new UnauthorizedAccessException($"Access denied: {Path.GetFileName(fullPath)}");
            throw new IOException($"Failed to open regular file: {Path.GetFileName(fullPath)}", unchecked((int)(0x80070000 | (uint)err)));
        }

        try
        {
            if (GetFileType(handle) != FileTypeDisk)
                throw new IOException($"Refusing non-disk file handle: {Path.GetFileName(fullPath)}");
            FileAttributes handleAttrs = File.GetAttributes(handle);
            if ((handleAttrs & (FileAttributes.ReparsePoint | FileAttributes.Directory | FileAttributes.Device)) != 0)
                throw new IOException($"Refusing non-regular file handle: {Path.GetFileName(fullPath)}");

            if (verifiedRoot != null)
                VerifyWindowsHandleWithinRoot(handle, verifiedRoot, fullPath);

            var fs = new FileStream(handle, FileAccess.Read, bufferSize, isAsync: false);
            if (!fs.CanSeek)
            {
                fs.Dispose();
                throw new IOException($"Refusing non-seekable non-regular file: {Path.GetFileName(fullPath)}");
            }
            return fs;
        }
        catch
        {
            if (!handle.IsClosed)
                handle.Dispose();
            throw;
        }
    }

    private static void VerifyWindowsHandleWithinRoot(SafeFileHandle fileHandle, string verifiedRoot, string fullPath)
    {
        string? fileFinal = TryGetFinalPath(fileHandle);
        if (string.IsNullOrEmpty(fileFinal))
            throw new IOException($"Unable to verify canonical path for: {Path.GetFileName(fullPath)}");

        string rootFinal = verifiedRoot;
        using SafeFileHandle rootHandle = CreateFileW(
            verifiedRoot,
            0,
            (uint)(FileShare.Read | FileShare.Write | FileShare.Delete),
            IntPtr.Zero,
            OpenExisting,
            FileFlagBackupSemantics | FileFlagOpenReparsePoint,
            IntPtr.Zero);
        if (!rootHandle.IsInvalid)
        {
            string? resolved = TryGetFinalPath(rootHandle);
            if (!string.IsNullOrEmpty(resolved))
                rootFinal = resolved;
        }

        string rootPrefix = Path.TrimEndingDirectorySeparator(rootFinal) + Path.DirectorySeparatorChar;
        if (!fileFinal.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
            throw new IOException($"Refusing file path escaping root boundary: {Path.GetFileName(fullPath)}");
    }

    private static string? TryGetFinalPath(SafeFileHandle handle)
    {
        var sb = new StringBuilder(512);
        uint len = GetFinalPathNameByHandleW(handle, sb, (uint)sb.Capacity, 0);
        if (len == 0)
            return null;
        if (len >= sb.Capacity)
        {
            sb.EnsureCapacity((int)len + 1);
            len = GetFinalPathNameByHandleW(handle, sb, (uint)sb.Capacity, 0);
            if (len == 0 || len >= sb.Capacity)
                return null;
        }
        string result = sb.ToString(0, (int)len);
        if (result.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
            return @"\\" + result[8..];
        if (result.StartsWith(@"\\?\", StringComparison.Ordinal))
            return result[4..];
        return result;
    }

    private static FileStream OpenReadPosix(
        string fullPath,
        int bufferSize,
        FileOptions options,
        string? verifiedRoot)
    {
        _ = options;
        (int oReadOnly, int oDirectory, int oNoFollow, int oCloExec, int eloop) = PosixFlags();
        int dirFlags = oReadOnly | oDirectory | oNoFollow | oCloExec;
        int fileFlags = oReadOnly | oNoFollow | oCloExec;

        int dirFd = -1;
        bool ownDirFd = false;
        string relativePath;

        try
        {
            if (verifiedRoot != null)
            {
                dirFd = open(verifiedRoot, oReadOnly | oDirectory | oCloExec);
                if (dirFd < 0)
                    ThrowPosixOpenError(Marshal.GetLastPInvokeError(), fullPath, eloop);
                ownDirFd = true;
                relativePath = Path.GetRelativePath(verifiedRoot, fullPath);
            }
            else
            {
                string? root = Path.GetPathRoot(fullPath);
                if (string.IsNullOrEmpty(root))
                    throw new IOException("File path has no root directory.");
                dirFd = open(root, oReadOnly | oDirectory | oCloExec);
                if (dirFd < 0)
                    ThrowPosixOpenError(Marshal.GetLastPInvokeError(), fullPath, eloop);
                ownDirFd = true;
                relativePath = fullPath[root.Length..];
            }

            string[] parts = relativePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0)
                throw new IOException($"Refusing directory as regular file: {Path.GetFileName(fullPath)}");

            for (int i = 0; i < parts.Length - 1; i++)
            {
                string part = parts[i];
                if (part is "." or "..")
                    throw new IOException($"Refusing relative traversal component: {Path.GetFileName(fullPath)}");
                int nextFd = openat(dirFd, part, dirFlags);
                if (nextFd < 0)
                    ThrowPosixOpenError(Marshal.GetLastPInvokeError(), fullPath, eloop);
                close(dirFd);
                dirFd = nextFd;
            }

            string leaf = parts[^1];
            if (leaf is "." or "..")
                throw new IOException($"Refusing invalid file leaf: {Path.GetFileName(fullPath)}");

            int fd = openat(dirFd, leaf, fileFlags);
            if (fd < 0)
                ThrowPosixOpenError(Marshal.GetLastPInvokeError(), fullPath, eloop);

            var handle = new SafeFileHandle(new IntPtr(fd), ownsHandle: true);
            try
            {
                FileAttributes handleAttrs = File.GetAttributes(handle);
                if ((handleAttrs & (FileAttributes.ReparsePoint | FileAttributes.Directory | FileAttributes.Device)) != 0)
                    throw new IOException($"Refusing non-regular file handle: {Path.GetFileName(fullPath)}");

                var fs = new FileStream(handle, FileAccess.Read, bufferSize, isAsync: false);
                if (!fs.CanSeek)
                {
                    fs.Dispose();
                    throw new IOException($"Refusing non-seekable non-regular file: {Path.GetFileName(fullPath)}");
                }
                return fs;
            }
            catch
            {
                if (!handle.IsClosed)
                    handle.Dispose();
                throw;
            }
        }
        finally
        {
            if (ownDirFd && dirFd >= 0)
                close(dirFd);
        }
    }

    private static void ThrowPosixOpenError(int errno, string fullPath, int eloop)
    {
        string leaf = Path.GetFileName(fullPath);
        if (errno == eloop)
            throw new IOException($"Refusing symbolic link or reparse point: {leaf}");
        if (errno == ErrnoEnoent)
            throw new FileNotFoundException("Regular file not found.", leaf);
        if (errno == ErrnoEnotdir)
            throw new DirectoryNotFoundException($"Directory not found for: {leaf}");
        if (errno == ErrnoEacces)
            throw new UnauthorizedAccessException($"Access denied: {leaf}");
        throw new IOException($"Failed to open regular file: {leaf} (errno={errno})");
    }

    private static string? NormalizeRootBoundary(string? verifiedRoot)
    {
        if (string.IsNullOrWhiteSpace(verifiedRoot))
            return null;
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(verifiedRoot));
    }

    private static bool IsWithinRoot(string candidateFullPath, string rootStop)
    {
        string trimmed = Path.TrimEndingDirectorySeparator(candidateFullPath);
        StringComparison cmp = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        if (string.Equals(trimmed, rootStop, cmp))
            return true;
        string prefix = rootStop + Path.DirectorySeparatorChar;
        return trimmed.StartsWith(prefix, cmp);
    }

    private static void EnsureSubpathDirectoriesWithinRoot(string rootStop, string directory)
    {
        string trimmedDir = Path.TrimEndingDirectorySeparator(directory);
        StringComparison cmp = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        if (string.Equals(trimmedDir, rootStop, cmp))
            return;
        string rel = Path.GetRelativePath(rootStop, trimmedDir);
        string current = rootStop;
        foreach (string part in rel.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
        {
            if (part is "." or "..")
                throw new IOException("Refusing directory traversal outside root boundary.");
            current = Path.Combine(current, part);
            CheckDirectoryNode(current);
        }
    }

    private static void CheckDirectoryNode(string current)
    {
        FileAttributes? attrs = TryGetAttributes(current);
        if (attrs.HasValue)
        {
            if ((attrs.Value & FileAttributes.ReparsePoint) != 0 || new DirectoryInfo(current).LinkTarget != null)
                throw new IOException($"Refusing linked directory: {Path.GetFileName(current)}");
            if ((attrs.Value & FileAttributes.Directory) == 0)
                throw new IOException($"Expected directory: {Path.GetFileName(current)}");
        }
        else if (new DirectoryInfo(current).LinkTarget != null)
        {
            throw new IOException($"Refusing linked directory: {Path.GetFileName(current)}");
        }
    }

    private static FileAttributes? TryGetAttributes(string path)
    {
        try
        {
            return File.GetAttributes(path);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    private static void RejectExistingPath(string path)
    {
        FileAttributes? attrs = TryGetAttributes(path);
        var info = new FileInfo(path);
        if (info.LinkTarget != null || (attrs.HasValue && (attrs.Value & FileAttributes.ReparsePoint) != 0))
            throw new IOException($"Refusing symbolic link or reparse point: {Path.GetFileName(path)}");
        if (attrs.HasValue && (attrs.Value & FileAttributes.Directory) != 0)
            throw new IOException($"Refusing directory as regular file: {Path.GetFileName(path)}");
        if (attrs.HasValue && (attrs.Value & FileAttributes.Device) != 0)
            throw new IOException($"Refusing device file: {Path.GetFileName(path)}");
    }
}
