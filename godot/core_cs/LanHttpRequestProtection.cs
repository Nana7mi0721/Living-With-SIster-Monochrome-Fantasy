using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Lwsmf.Core;

internal static class LanHttpRequestParser
{
    internal static bool TryParseHeaders(
        string headerText,
        out string method,
        out string path,
        out string queryToken,
        out string rawQuery,
        out Dictionary<string, string> headers)
    {
        method = "";
        path = "";
        queryToken = "";
        rawQuery = "";
        headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        string[] lines = headerText.Split(["\r\n"], StringSplitOptions.None);
        if (lines.Length == 0 || lines.Length > 65)
        {
            return false;
        }

        string[] requestParts = lines[0].Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
        if (requestParts.Length < 2)
        {
            return false;
        }

        method = requestParts[0].Trim();
        string rawTarget = requestParts[1].Trim();
        if (string.IsNullOrEmpty(method) || string.IsNullOrEmpty(rawTarget))
        {
            return false;
        }

        int queryIndex = rawTarget.IndexOf('?');
        if (queryIndex >= 0)
        {
            path = rawTarget[..queryIndex];
            rawQuery = rawTarget[(queryIndex + 1)..];
            if (!TryExtractSingleQueryParam(rawQuery, "token", out queryToken))
            {
                return false;
            }
        }
        else
        {
            path = rawTarget;
        }

        for (int i = 1; i < lines.Length; i++)
        {
            string line = lines[i];
            if (string.IsNullOrWhiteSpace(line))
            {
                return false;
            }
            int colon = line.IndexOf(':');
            if (colon <= 0)
            {
                return false;
            }
            string key = line[..colon];
            if (!IsValidHeaderName(key))
            {
                return false;
            }
            if (IsSingleValueHeader(key) && headers.ContainsKey(key))
            {
                return false;
            }
            headers[key] = line[(colon + 1)..].Trim();
        }

        return !(headers.ContainsKey("Transfer-Encoding")
            && headers.ContainsKey("Content-Length"));
    }

    internal static bool IsSingleValueHeader(string name) =>
        string.Equals(name, "Content-Length", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "Transfer-Encoding", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "Content-Type", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "Host", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "X-Upload-Token", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "X-Pairing-Pin", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "Content-Disposition", StringComparison.OrdinalIgnoreCase);

    private static bool IsValidHeaderName(string name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return false;
        }
        for (int i = 0; i < name.Length; i++)
        {
            char value = name[i];
            bool isAlphaNumeric = (value >= 'a' && value <= 'z')
                || (value >= 'A' && value <= 'Z')
                || (value >= '0' && value <= '9');
            bool isTokenSymbol = value is '!' or '#' or '$' or '%' or '&' or '\''
                or '*' or '+' or '-' or '.' or '^' or '_' or '`' or '|' or '~';
            if (!isAlphaNumeric && !isTokenSymbol)
            {
                return false;
            }
        }
        return true;
    }

    internal static bool TryExtractSingleQueryParam(string query, string paramName, out string value)
    {
        value = "";
        if (string.IsNullOrEmpty(query))
        {
            return true;
        }
        bool found = false;
        string[] pairs = query.Split('&', StringSplitOptions.RemoveEmptyEntries);
        foreach (string pair in pairs)
        {
            int equals = pair.IndexOf('=');
            string rawKey = equals >= 0 ? pair[..equals] : pair;
            string key;
            try
            {
                key = Uri.UnescapeDataString(rawKey.Replace('+', ' '));
            }
            catch (UriFormatException)
            {
                value = "";
                return false;
            }
            if (!string.Equals(key, paramName, StringComparison.Ordinal))
            {
                continue;
            }
            if (found)
            {
                value = "";
                return false;
            }
            found = true;
            if (equals >= 0)
            {
                try
                {
                    value = Uri.UnescapeDataString(pair[(equals + 1)..].Replace('+', ' '));
                }
                catch (UriFormatException)
                {
                    value = "";
                    return false;
                }
            }
        }
        return true;
    }

    internal static string ExtractQueryParam(string query, string paramName)
    {
        if (string.IsNullOrEmpty(query))
        {
            return "";
        }
        string[] pairs = query.Split('&', StringSplitOptions.RemoveEmptyEntries);
        foreach (string pair in pairs)
        {
            int equals = pair.IndexOf('=');
            if (equals <= 0)
            {
                continue;
            }
            string key;
            try
            {
                key = Uri.UnescapeDataString(pair[..equals].Replace('+', ' '));
            }
            catch (UriFormatException)
            {
                return "";
            }
            if (!string.Equals(key, paramName, StringComparison.Ordinal))
            {
                continue;
            }
            try
            {
                return Uri.UnescapeDataString(pair[(equals + 1)..].Replace('+', ' '));
            }
            catch (UriFormatException)
            {
                return "";
            }
        }
        return "";
    }
}

internal sealed class LanResponseCommitState
{
    internal bool IsCommitted { get; private set; }

    internal bool CanWriteErrorResponse => !IsCommitted;

    internal void MarkCommitted()
    {
        IsCommitted = true;
    }
}

public static class LanUploadLimits
{
    public const long SaveModeMaxZipBytes = 128L * 1024L * 1024L;
    public const long ModModeMaxZipBytes = 512L * 1024L * 1024L;

    public static long GetMaxZipBytes(bool isModMode) =>
        isModMode ? ModModeMaxZipBytes : SaveModeMaxZipBytes;
}

internal sealed class LanUploadThroughputWatchdog
{
    public const int DefaultWindowMs = 15_000;
    public const long DefaultMinBytesPerWindow = 64L * 1024L;

    private readonly long _windowMs;
    private readonly long _minBytesPerWindow;
    private readonly Func<long> _nowMs;
    private readonly Action? _onWindowAdvanced;
    private long _windowStartMs;
    private long _bytesInWindow;

    internal long TotalBytesRecorded { get; private set; }
    internal long BytesInCurrentWindow => _bytesInWindow;
    internal bool HasWindowAdvancedCallback => _onWindowAdvanced != null;

    internal LanUploadThroughputWatchdog(
        long windowMs = DefaultWindowMs,
        long minBytesPerWindow = DefaultMinBytesPerWindow,
        Func<long>? nowMs = null,
        Action? onWindowAdvanced = null)
    {
        _windowMs = Math.Max(1L, windowMs);
        _minBytesPerWindow = Math.Max(1L, minBytesPerWindow);
        _nowMs = nowMs ?? (() => Environment.TickCount64);
        _onWindowAdvanced = onWindowAdvanced;
        _windowStartMs = _nowMs();
    }

    internal bool RecordBytesAndCheck(int bytesRead, out bool windowAdvanced)
    {
        windowAdvanced = false;
        if (bytesRead > 0)
        {
            _bytesInWindow += bytesRead;
            TotalBytesRecorded += bytesRead;
        }
        long now = _nowMs();
        long elapsed = now - _windowStartMs;
        if (elapsed < _windowMs)
        {
            return true;
        }
        if (_bytesInWindow < _minBytesPerWindow)
        {
            return false;
        }
        _windowStartMs = now;
        _bytesInWindow = 0;
        windowAdvanced = true;
        _onWindowAdvanced?.Invoke();
        return true;
    }

    internal void ThrowIfStalled(int bytesRead = 0)
    {
        if (!RecordBytesAndCheck(bytesRead, out _))
        {
            throw new IOException("upload minimum throughput not met");
        }
    }
}

internal sealed class StagingSha256Cache
{
    public const int DefaultMaxEntries = 256;

    private readonly record struct CacheEntry(
        long Length,
        long LastWriteTimeUtcTicks,
        string Sha256,
        string DetectedMagic,
        long Sequence);

    private readonly object _gate = new();
    private readonly Dictionary<string, CacheEntry> _entries;
    private readonly int _maxEntries;
    private long _nextSeq;

    internal StagingSha256Cache(int maxEntries = DefaultMaxEntries, bool ignoreCase = false)
    {
        _maxEntries = Math.Max(1, maxEntries);
        _entries = new Dictionary<string, CacheEntry>(
            ignoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    }

    internal bool TryGet(
        string key,
        long length,
        long lastWriteTimeUtcTicks,
        out string sha256,
        out string detectedMagic)
    {
        sha256 = "";
        detectedMagic = "";
        lock (_gate)
        {
            if (_entries.TryGetValue(key, out CacheEntry entry)
                && entry.Length == length
                && entry.LastWriteTimeUtcTicks == lastWriteTimeUtcTicks)
            {
                sha256 = entry.Sha256;
                detectedMagic = entry.DetectedMagic;
                _entries[key] = entry with { Sequence = ++_nextSeq };
                return true;
            }
            return false;
        }
    }

    internal void Set(
        string key,
        long length,
        long lastWriteTimeUtcTicks,
        string sha256,
        string detectedMagic)
    {
        lock (_gate)
        {
            if (!_entries.ContainsKey(key) && _entries.Count >= _maxEntries)
            {
                EvictOldestLocked();
            }
            _entries[key] = new CacheEntry(length, lastWriteTimeUtcTicks, sha256, detectedMagic, ++_nextSeq);
        }
    }

    internal void RemoveByDirectoryPrefix(string dirPath)
    {
        if (string.IsNullOrEmpty(dirPath))
        {
            return;
        }
        string trimmed = dirPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        StringComparison cmp = _entries.Comparer == StringComparer.OrdinalIgnoreCase
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        lock (_gate)
        {
            List<string>? toRemove = null;
            foreach (string key in _entries.Keys)
            {
                if (key.Length > trimmed.Length
                    && key.StartsWith(trimmed, cmp)
                    && (key[trimmed.Length] == Path.DirectorySeparatorChar
                        || key[trimmed.Length] == Path.AltDirectorySeparatorChar))
                {
                    toRemove ??= new List<string>();
                    toRemove.Add(key);
                }
            }
            if (toRemove != null)
            {
                foreach (string key in toRemove)
                {
                    _entries.Remove(key);
                }
            }
        }
    }

    internal void Clear()
    {
        lock (_gate)
        {
            _entries.Clear();
        }
    }

    private void EvictOldestLocked()
    {
        string? oldestKey = null;
        long oldestSeq = long.MaxValue;
        foreach (KeyValuePair<string, CacheEntry> kv in _entries)
        {
            if (kv.Value.Sequence < oldestSeq)
            {
                oldestSeq = kv.Value.Sequence;
                oldestKey = kv.Key;
            }
        }
        if (oldestKey != null)
        {
            _entries.Remove(oldestKey);
        }
    }
}

internal sealed class LanBoundedHttpBodyStream : Stream
{
    private readonly Stream _inner;
    private readonly byte[] _initialBuffer;
    private readonly int _initialEnd;
    private readonly long _deadlineTickMs;
    private readonly LanUploadThroughputWatchdog? _throughputWatchdog;
    private int _initialPosition;
    private long _remaining;

    internal LanBoundedHttpBodyStream(
        Stream inner,
        ArraySegment<byte> initial,
        long contentLength,
        TimeSpan totalReadTimeout = default,
        LanUploadThroughputWatchdog? throughputWatchdog = null)
    {
        if (contentLength < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(contentLength));
        }
        _inner = inner;
        _initialBuffer = initial.Array ?? Array.Empty<byte>();
        _initialPosition = initial.Offset;
        _initialEnd = initial.Offset + initial.Count;
        _remaining = contentLength;
        _throughputWatchdog = throughputWatchdog;
        long timeoutMs = Math.Max(
            1L,
            (long)(totalReadTimeout > TimeSpan.Zero
                ? totalReadTimeout
                : TimeSpan.FromSeconds(180)).TotalMilliseconds);
        _deadlineTickMs = Environment.TickCount64 + timeoutMs;
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        if (_remaining <= 0 || count <= 0)
        {
            return 0;
        }
        CheckDeadline();

        int toRead = (int)Math.Min(count, _remaining);
        if (_initialPosition < _initialEnd)
        {
            int copy = Math.Min(toRead, _initialEnd - _initialPosition);
            Buffer.BlockCopy(_initialBuffer, _initialPosition, buffer, offset, copy);
            _initialPosition += copy;
            _remaining -= copy;
            _throughputWatchdog?.ThrowIfStalled(copy);
            return copy;
        }

        int read = _inner.Read(buffer, offset, toRead);
        if (read <= 0)
        {
            throw new IOException("unexpected EOF before Content-Length reached");
        }
        CheckDeadline();
        _throughputWatchdog?.ThrowIfStalled(read);
        _remaining -= read;
        return read;
    }

    public override Task<int> ReadAsync(
        byte[] buffer,
        int offset,
        int count,
        CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask<int> ReadAsync(
        Memory<byte> buffer,
        CancellationToken cancellationToken = default)
    {
        if (_remaining <= 0 || buffer.Length <= 0)
        {
            return 0;
        }
        cancellationToken.ThrowIfCancellationRequested();
        CheckDeadline();

        int toRead = (int)Math.Min(buffer.Length, _remaining);
        if (_initialPosition < _initialEnd)
        {
            int copy = Math.Min(toRead, _initialEnd - _initialPosition);
            _initialBuffer.AsMemory(_initialPosition, copy).CopyTo(buffer);
            _initialPosition += copy;
            _remaining -= copy;
            _throughputWatchdog?.ThrowIfStalled(copy);
            return copy;
        }

        int read = await _inner.ReadAsync(buffer[..toRead], cancellationToken).ConfigureAwait(false);
        if (read <= 0)
        {
            throw new IOException("unexpected EOF before Content-Length reached");
        }
        CheckDeadline();
        _throughputWatchdog?.ThrowIfStalled(read);
        _remaining -= read;
        return read;
    }

    public override void Flush() => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    private void CheckDeadline()
    {
        if (Environment.TickCount64 > _deadlineTickMs)
        {
            throw new IOException("upload total timeout exceeded");
        }
    }
}
