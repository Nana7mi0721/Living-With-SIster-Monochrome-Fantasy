using System;
using System.IO;
using System.IO.Compression;
using System.Threading;
using System.Threading.Tasks;

namespace Lwsmf.Core;

/// <summary>
/// Resolves game_data JSON artifacts with transparent `.json.br` preference.
/// When a Brotli-compressed sibling exists, streams decompression directly without
/// landing an uncompressed copy on disk.
/// </summary>
internal static class JsonArtifactIo
{
    /// <summary>Default maximum decompressed byte budget for JSON artifacts.</summary>
    internal const long DefaultMaxDecompressedBytes = 256L * 1024L * 1024L;

    public static string? ResolvePath(string? jsonPath)
    {
        if (string.IsNullOrWhiteSpace(jsonPath)) return null;
        string full = Path.GetFullPath(jsonPath);
        string brPath = full.EndsWith(".br", StringComparison.OrdinalIgnoreCase)
            ? full
            : full + ".br";
        bool hasFull = File.Exists(full);
        bool hasBr = File.Exists(brPath);
        if (hasFull && hasBr && !string.Equals(full, brPath, StringComparison.OrdinalIgnoreCase))
        {
            return File.GetLastWriteTimeUtc(full) > File.GetLastWriteTimeUtc(brPath)
                ? full
                : brPath;
        }
        if (hasBr) return brPath;
        if (hasFull) return full;
        return null;
    }

    public static Stream OpenReadStream(string resolvedPath) =>
        OpenReadStream(resolvedPath, DefaultMaxDecompressedBytes);

    public static Stream OpenReadStream(string resolvedPath, long maxDecompressedBytes)
    {
        if (maxDecompressedBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxDecompressedBytes), "Maximum decompressed bytes must be positive.");
        EnsureRegularFile(resolvedPath);
        Stream raw = new FileStream(resolvedPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (!resolvedPath.EndsWith(".br", StringComparison.OrdinalIgnoreCase))
        {
            return raw;
        }
        try
        {
            var brotli = new BrotliStream(raw, CompressionMode.Decompress, leaveOpen: false);
            return new BoundedReadStream(brotli, maxDecompressedBytes);
        }
        catch
        {
            raw.Dispose();
            throw;
        }
    }

    private static void EnsureRegularFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("Artifact path cannot be empty.", nameof(path));
        var info = new FileInfo(path);
        if (!info.Exists)
            throw new FileNotFoundException("Artifact file not found.", Path.GetFileName(path));
        if ((info.Attributes & FileAttributes.ReparsePoint) != 0 || info.LinkTarget != null)
            throw new IOException($"Refusing to open symlink or reparse point: {Path.GetFileName(path)}");
        if ((info.Attributes & FileAttributes.Directory) != 0)
            throw new IOException($"Refusing to open directory as artifact: {Path.GetFileName(path)}");
        if ((info.Attributes & FileAttributes.Device) != 0)
            throw new IOException($"Refusing to open non-regular device file: {Path.GetFileName(path)}");
    }

    private sealed class BoundedReadStream : Stream
    {
        private readonly Stream _inner;
        private readonly long _maxBytes;
        private long _totalRead;

        public BoundedReadStream(Stream inner, long maxBytes)
        {
            _inner = inner;
            _maxBytes = maxBytes;
        }

        public override bool CanRead => _inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => _totalRead;
            set => throw new NotSupportedException();
        }

        public override void Flush() => _inner.Flush();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (count <= 0) return _inner.Read(buffer, offset, count);
            long remaining = _maxBytes - _totalRead;
            int allowed = remaining >= int.MaxValue ? count : (int)Math.Min(count, remaining + 1L);
            int read = _inner.Read(buffer, offset, allowed);
            RecordRead(read);
            return read;
        }

        public override int Read(Span<byte> buffer)
        {
            if (buffer.Length == 0) return _inner.Read(buffer);
            long remaining = _maxBytes - _totalRead;
            int allowed = remaining >= int.MaxValue ? buffer.Length : (int)Math.Min(buffer.Length, remaining + 1L);
            int read = _inner.Read(buffer[..allowed]);
            RecordRead(read);
            return read;
        }

        public override int ReadByte()
        {
            int b = _inner.ReadByte();
            if (b >= 0) RecordRead(1);
            return b;
        }

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            if (count <= 0) return await _inner.ReadAsync(buffer, offset, count, cancellationToken).ConfigureAwait(false);
            long remaining = _maxBytes - _totalRead;
            int allowed = remaining >= int.MaxValue ? count : (int)Math.Min(count, remaining + 1L);
            int read = await _inner.ReadAsync(buffer, offset, allowed, cancellationToken).ConfigureAwait(false);
            RecordRead(read);
            return read;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (buffer.Length == 0) return await _inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            long remaining = _maxBytes - _totalRead;
            int allowed = remaining >= int.MaxValue ? buffer.Length : (int)Math.Min(buffer.Length, remaining + 1L);
            int read = await _inner.ReadAsync(buffer[..allowed], cancellationToken).ConfigureAwait(false);
            RecordRead(read);
            return read;
        }

        private void RecordRead(int read)
        {
            if (read <= 0) return;
            _totalRead += read;
            if (_totalRead > _maxBytes)
                throw new InvalidDataException($"Decompressed artifact exceeds {_maxBytes} byte limit.");
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _inner.Dispose();
            base.Dispose(disposing);
        }
    }
}
