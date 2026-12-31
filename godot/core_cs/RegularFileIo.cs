using System;
using System.IO;
using Microsoft.Win32.SafeHandles;

namespace Lwsmf.Core;

/// <summary>
/// Safe regular-file validation and opening helpers that reject symbolic links,
/// reparse points, directories, and device files before and after opening.
/// </summary>
internal static class RegularFileIo
{
    private const int DefaultBufferSize = 16 * 1024;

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
    internal static string EnsureMutationPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("File path cannot be empty.", nameof(path));
        string fullPath = Path.GetFullPath(path);
        string? parent = Path.GetDirectoryName(fullPath);
        if (string.IsNullOrEmpty(parent))
            throw new IOException("Mutation path has no parent directory.");
        EnsureDirectoryChain(parent);
        RejectExistingPath(fullPath);
        return fullPath;
    }

    /// <summary>Checks every existing directory in a path chain before filesystem mutation.</summary>
    internal static void EnsureDirectoryChain(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory))
            throw new ArgumentException("Directory path cannot be empty.", nameof(directory));

        string current = Path.GetFullPath(directory);
        while (true)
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

            string? parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, StringComparison.Ordinal))
                break;
            current = parent;
        }
    }

    public static void EnsureRegularFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("File path cannot be empty.", nameof(path));
        string fullPath = Path.GetFullPath(path);
        string? parent = Path.GetDirectoryName(fullPath);
        if (string.IsNullOrEmpty(parent))
            throw new IOException("File path has no parent directory.");
        EnsureDirectoryChain(parent);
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

    public static FileStream OpenRead(string path, int bufferSize = DefaultBufferSize, FileOptions options = FileOptions.SequentialScan)
    {
        EnsureRegularFile(path);
        var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize, options);
        try
        {
            VerifyOpenedReadHandle(path, fs);
            return fs;
        }
        catch
        {
            fs.Dispose();
            throw;
        }
    }

    public static FileStream OpenRead(string path, FileShare share, int bufferSize = DefaultBufferSize, FileOptions options = FileOptions.SequentialScan)
    {
        EnsureRegularFile(path);
        var fs = new FileStream(path, FileMode.Open, FileAccess.Read, share, bufferSize, options);
        try
        {
            VerifyOpenedReadHandle(path, fs);
            return fs;
        }
        catch
        {
            fs.Dispose();
            throw;
        }
    }

    public static byte[] ReadAllBytesBounded(string path, long maxBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxBytes);
        using FileStream fs = OpenRead(path);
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

    private static void VerifyOpenedReadHandle(string path, FileStream fs)
    {
        if (!fs.CanSeek)
            throw new IOException($"Refusing non-seekable non-regular file: {Path.GetFileName(path)}");

        SafeFileHandle handle = fs.SafeFileHandle;
        FileAttributes handleAttrs = File.GetAttributes(handle);
        if ((handleAttrs & (FileAttributes.ReparsePoint | FileAttributes.Directory | FileAttributes.Device)) != 0)
            throw new IOException($"Refusing non-regular file handle: {Path.GetFileName(path)}");

        var postInfo = new FileInfo(path);
        if ((postInfo.Attributes & FileAttributes.ReparsePoint) != 0 || postInfo.LinkTarget != null)
            throw new IOException($"Refusing symbolic link or reparse point: {Path.GetFileName(path)}");
    }
}
