using System;
using System.IO;
using System.Text;

namespace Lwsmf.Core;

internal sealed class BoundedFileTooLargeException : IOException
{
    public int MaxBytes { get; }

    public BoundedFileTooLargeException(int maxBytes)
        : base($"File exceeds maximum allowed size of {maxBytes} bytes.")
    {
        MaxBytes = maxBytes;
    }
}

/// <summary>
/// Single-handle streaming regular-file reader that rejects symbolic links, reparse points,
/// and non-regular files, aborting immediately once <c>maxBytes + 1</c> bytes are reached.
/// </summary>
internal static class BoundedFileReader
{
    private const int ChunkSize = 16 * 1024;

    public static byte[] ReadBytes(string path, int maxBytes)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new FileNotFoundException("File path is empty.", path);
        }
        ArgumentOutOfRangeException.ThrowIfNegative(maxBytes);

        FileAttributes attrs = File.GetAttributes(path);
        if ((attrs & FileAttributes.ReparsePoint) != 0)
        {
            throw new IOException($"Refusing symbolic link or reparse point: {path}");
        }
        if ((attrs & (FileAttributes.Directory | FileAttributes.Device)) != 0)
        {
            throw new IOException($"Refusing non-regular file: {path}");
        }

        using var fs = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            ChunkSize,
            FileOptions.SequentialScan);
        if (!fs.CanSeek)
        {
            throw new IOException($"Refusing non-regular non-seekable file: {path}");
        }

        using var ms = new MemoryStream();
        byte[] buffer = new byte[ChunkSize];
        int totalRead = 0;
        while (true)
        {
            long remainingBudget = ((long)maxBytes - totalRead) + 1L;
            int toRead = (int)Math.Min(buffer.Length, remainingBudget);
            int read = fs.Read(buffer, 0, toRead);
            if (read == 0)
            {
                break;
            }
            if ((long)totalRead + read > maxBytes)
            {
                throw new BoundedFileTooLargeException(maxBytes);
            }
            ms.Write(buffer, 0, read);
            totalRead += read;
        }
        return ms.ToArray();
    }

    public static string ReadText(string path, int maxBytes, Encoding encoding)
    {
        ArgumentNullException.ThrowIfNull(encoding);
        byte[] raw = ReadBytes(path, maxBytes);
        using var ms = new MemoryStream(raw, writable: false);
        using var reader = new StreamReader(ms, encoding, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }
}
