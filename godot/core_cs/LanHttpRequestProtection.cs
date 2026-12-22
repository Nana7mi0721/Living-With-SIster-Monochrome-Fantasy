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
            queryToken = ExtractQueryParam(rawQuery, "token");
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
            if ((string.Equals(key, "Content-Length", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(key, "Transfer-Encoding", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(key, "Content-Type", StringComparison.OrdinalIgnoreCase))
                && headers.ContainsKey(key))
            {
                return false;
            }
            headers[key] = line[(colon + 1)..].Trim();
        }

        return !(headers.ContainsKey("Transfer-Encoding")
            && headers.ContainsKey("Content-Length"));
    }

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
                continue;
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

internal sealed class LanBoundedHttpBodyStream : Stream
{
    private readonly Stream _inner;
    private readonly byte[] _initialBuffer;
    private readonly int _initialEnd;
    private readonly long _deadlineTickMs;
    private int _initialPosition;
    private long _remaining;

    internal LanBoundedHttpBodyStream(
        Stream inner,
        ArraySegment<byte> initial,
        long contentLength,
        TimeSpan totalReadTimeout = default)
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
            return copy;
        }

        int read = _inner.Read(buffer, offset, toRead);
        if (read <= 0)
        {
            throw new IOException("unexpected EOF before Content-Length reached");
        }
        CheckDeadline();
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
            return copy;
        }

        int read = await _inner.ReadAsync(buffer[..toRead], cancellationToken).ConfigureAwait(false);
        if (read <= 0)
        {
            throw new IOException("unexpected EOF before Content-Length reached");
        }
        CheckDeadline();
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
