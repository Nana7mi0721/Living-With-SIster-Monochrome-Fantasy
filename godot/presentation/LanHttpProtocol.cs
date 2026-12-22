using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Godot;
using Lwsmf.Core;

namespace Lwsmf.Presentation;

public sealed class LanUploadResponseDto
{
    [JsonPropertyName("ok")]
    public bool Ok { get; set; }

    [JsonPropertyName("batch_id")]
    public string BatchId { get; set; } = "";

    [JsonPropertyName("file_count")]
    public int FileCount { get; set; }

    [JsonPropertyName("error")]
    public string Error { get; set; } = "";

    [JsonPropertyName("warnings")]
    public List<string> Warnings { get; set; } = new();
}

public partial class LanSaveUploadServer : RefCounted
{
    private async Task<(int Filled, int HeaderEnd)> ReadHttpHeadersAsync(NetworkStream stream, byte[] headerBuf, CancellationToken ct)
    {
        // NetworkStream.ReadAsync ignores Socket.ReceiveTimeout, so enforce a linked CTS to bound slow-loris headers.
        int timeoutMs = Volatile.Read(ref _headerReadTimeoutMs);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeoutMs);

        int filled = 0;
        while (filled < MaxHeaderBytes)
        {
            int read = await stream.ReadAsync(headerBuf.AsMemory(filled, MaxHeaderBytes - filled), timeoutCts.Token).ConfigureAwait(false);
            if (read <= 0)
            {
                return (-1, -1);
            }
            filled += read;
            int headerEnd = FindHeaderTerminator(headerBuf.AsSpan(0, filled));
            if (headerEnd >= 0)
            {
                return (filled, headerEnd);
            }
        }
        return (filled, -1);
    }

    private static int FindHeaderTerminator(ReadOnlySpan<byte> span)
    {
        ReadOnlySpan<byte> crlfcrlf = "\r\n\r\n"u8;
        return span.IndexOf(crlfcrlf);
    }

    internal static bool TryParseHttpHeaders(
        string headerText,
        out string method,
        out string path,
        out string queryToken,
        out Dictionary<string, string> headers) =>
        TryParseHttpHeaders(headerText, out method, out path, out queryToken, out _, out headers);

    internal static bool TryParseHttpHeaders(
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

        int qIdx = rawTarget.IndexOf('?');
        if (qIdx >= 0)
        {
            path = rawTarget[..qIdx];
            rawQuery = rawTarget[(qIdx + 1)..];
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
            if (!IsValidHttpHeaderName(key))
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
            string val = line[(colon + 1)..].Trim();
            headers[key] = val;
        }

        if (headers.ContainsKey("Transfer-Encoding") && headers.ContainsKey("Content-Length"))
        {
            return false;
        }

        return true;
    }

    private static bool IsValidHttpHeaderName(string name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return false;
        }
        for (int i = 0; i < name.Length; i++)
        {
            char c = name[i];
            bool isAlphaNum = (c >= 'a' && c <= 'z')
                || (c >= 'A' && c <= 'Z')
                || (c >= '0' && c <= '9');
            bool isTokenSymbol = c is '!' or '#' or '$' or '%' or '&' or '\'' or '*' or '+' or '-' or '.' or '^' or '_' or '`' or '|' or '~';
            if (!isAlphaNum && !isTokenSymbol)
            {
                return false;
            }
        }
        return true;
    }

    private static string ExtractQueryParam(string query, string paramName)
    {
        if (string.IsNullOrEmpty(query)) return "";
        string[] pairs = query.Split('&', StringSplitOptions.RemoveEmptyEntries);
        foreach (string pair in pairs)
        {
            int eq = pair.IndexOf('=');
            if (eq <= 0) continue;
            string k;
            try
            {
                k = Uri.UnescapeDataString(pair[..eq].Replace('+', ' '));
            }
            catch (UriFormatException)
            {
                continue;
            }
            if (string.Equals(k, paramName, StringComparison.Ordinal))
            {
                try
                {
                    return Uri.UnescapeDataString(pair[(eq + 1)..].Replace('+', ' '));
                }
                catch (UriFormatException)
                {
                    return "";
                }
            }
        }
        return "";
    }

    private static bool TryExtractMultipartBoundary(string contentType, out string boundary)
    {
        boundary = "";
        if (string.IsNullOrWhiteSpace(contentType))
        {
            return false;
        }

        List<string> segments = SplitHeaderParameters(contentType);
        if (segments.Count == 0 || !segments[0].Trim().Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string? foundBoundary = null;
        for (int i = 1; i < segments.Count; i++)
        {
            string seg = segments[i].Trim();
            if (!seg.StartsWith("boundary=", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (foundBoundary != null)
            {
                return false;
            }
            string raw = UnquoteHeaderValue(seg["boundary=".Length..].Trim());
            if (raw.Length > 0 && raw.Length <= MaxBoundaryBytes && IsAsciiNoControl(raw))
            {
                foundBoundary = raw;
            }
            else
            {
                return false;
            }
        }
        if (foundBoundary == null)
        {
            return false;
        }
        boundary = foundBoundary;
        return true;
    }

    private static bool IsAsciiNoControl(string text)
    {
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c < 0x20 || c > 0x7E) return false;
        }
        return true;
    }

    private static bool TryParseContentDisposition(string? headerValue, out bool hasFilename, out string fileName)
    {
        hasFilename = false;
        fileName = "";
        if (string.IsNullOrWhiteSpace(headerValue))
        {
            return false;
        }

        List<string> parts = SplitHeaderParameters(headerValue);
        if (parts.Count == 0 || !parts[0].Trim().Equals("form-data", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string? quotedFileName = null;
        string? extFileName = null;

        for (int i = 1; i < parts.Count; i++)
        {
            string seg = parts[i].Trim();
            if (seg.StartsWith("filename*=", StringComparison.OrdinalIgnoreCase))
            {
                if (extFileName != null) return false;
                hasFilename = true;
                string raw = seg["filename*=".Length..].Trim();
                int tick = raw.IndexOf("''", StringComparison.Ordinal);
                string encoded = tick >= 0 ? raw[(tick + 2)..] : raw;
                try { extFileName = Uri.UnescapeDataString(encoded); } catch { extFileName = encoded; }
            }
            else if (seg.StartsWith("filename=", StringComparison.OrdinalIgnoreCase))
            {
                if (quotedFileName != null) return false;
                hasFilename = true;
                string raw = seg["filename=".Length..].Trim();
                quotedFileName = UnquoteHeaderValue(raw);
            }
        }

        if (hasFilename)
        {
            fileName = !string.IsNullOrEmpty(extFileName) ? extFileName : (quotedFileName ?? "");
        }
        return true;
    }

    private static List<string> SplitHeaderParameters(string headerValue)
    {
        var result = new List<string>();
        bool inQuotes = false;
        bool escaped = false;
        int start = 0;

        for (int i = 0; i < headerValue.Length; i++)
        {
            char c = headerValue[i];
            if (inQuotes)
            {
                if (escaped)
                {
                    escaped = false;
                }
                else if (c == '\\')
                {
                    escaped = true;
                }
                else if (c == '"')
                {
                    inQuotes = false;
                }
            }
            else
            {
                if (c == '"')
                {
                    inQuotes = true;
                }
                else if (c == ';')
                {
                    result.Add(headerValue[start..i]);
                    start = i + 1;
                }
            }
        }
        result.Add(headerValue[start..]);
        return result;
    }

    private static string UnquoteHeaderValue(string raw)
    {
        if (raw.Length < 2 || raw[0] != '"' || raw[^1] != '"')
        {
            return raw;
        }

        var sb = new StringBuilder(raw.Length - 2);
        for (int i = 1; i < raw.Length - 1; i++)
        {
            char c = raw[i];
            if (c == '\\' && i + 1 < raw.Length - 1)
            {
                sb.Append(raw[++i]);
            }
            else
            {
                sb.Append(c);
            }
        }
        return sb.ToString();
    }

    private const string HtmlContentSecurityPolicyHeader =
        "Content-Security-Policy: default-src 'self'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; img-src 'self' data:; connect-src 'self'; frame-ancestors 'none'; base-uri 'none'\r\n";

    private static async Task WriteHtmlResponseAsync(NetworkStream stream, int statusCode, string reason, string html, CancellationToken ct)
    {
        byte[] body = AtomicFileIo.Utf8NoBom.GetBytes(html);
        await WriteRawResponseAsync(stream, statusCode, reason, "text/html; charset=utf-8", body, ct, HtmlContentSecurityPolicyHeader).ConfigureAwait(false);
    }

    private static async Task WriteTextResponseAsync(NetworkStream stream, int statusCode, string reason, string text, CancellationToken ct)
    {
        byte[] body = AtomicFileIo.Utf8NoBom.GetBytes(text);
        await WriteRawResponseAsync(stream, statusCode, reason, "text/plain; charset=utf-8", body, ct).ConfigureAwait(false);
    }

    private static async Task WriteJsonResponseAsync(NetworkStream stream, int statusCode, string reason, LanUploadResponseDto dto, CancellationToken ct)
    {
        string json = JsonSerializer.Serialize(dto, PresentationJsonContext.Default.LanUploadResponseDto);
        byte[] body = AtomicFileIo.Utf8NoBom.GetBytes(json);
        await WriteRawResponseAsync(stream, statusCode, reason, "application/json; charset=utf-8", body, ct).ConfigureAwait(false);
    }

    private static async Task WriteMetaJsonResponseAsync(NetworkStream stream, LanPeerMetaDto dto, CancellationToken ct)
    {
        string json = JsonSerializer.Serialize(dto, LwsmfJsonContext.Default.LanPeerMetaDto);
        byte[] body = AtomicFileIo.Utf8NoBom.GetBytes(json);
        await WriteRawResponseAsync(stream, 200, "OK", "application/json; charset=utf-8", body, ct).ConfigureAwait(false);
    }

    private static async Task WriteModListJsonResponseAsync(NetworkStream stream, LanPeerModListDto dto, CancellationToken ct)
    {
        string json = JsonSerializer.Serialize(dto, LwsmfJsonContext.Default.LanPeerModListDto);
        byte[] body = AtomicFileIo.Utf8NoBom.GetBytes(json);
        await WriteRawResponseAsync(stream, 200, "OK", "application/json; charset=utf-8", body, ct).ConfigureAwait(false);
    }

    private static async Task WriteRateLimitResponseAsync(NetworkStream stream, bool json, long retryAfterMs, CancellationToken ct)
    {
        long retryAfterSeconds = Math.Max(1, (Math.Max(0, retryAfterMs) + 999) / 1000);
        string extraHeaders = $"Retry-After: {retryAfterSeconds}\r\n";
        if (json)
        {
            var dto = new LanUploadResponseDto
            {
                Ok = false,
                Error = "鉴权失败次数过多，请稍后重新扫码",
            };
            string serialized = JsonSerializer.Serialize(dto, PresentationJsonContext.Default.LanUploadResponseDto);
            byte[] body = AtomicFileIo.Utf8NoBom.GetBytes(serialized);
            await WriteRawResponseAsync(stream, 429, "Too Many Requests", "application/json; charset=utf-8", body, ct, extraHeaders).ConfigureAwait(false);
            return;
        }

        byte[] textBody = AtomicFileIo.Utf8NoBom.GetBytes("429 Too Many Requests: 鉴权失败次数过多，请稍后重新扫码");
        await WriteRawResponseAsync(stream, 429, "Too Many Requests", "text/plain; charset=utf-8", textBody, ct, extraHeaders).ConfigureAwait(false);
    }

    internal static string BuildBinaryDownloadHeaders(string fileName, long contentLength)
    {
        string raw = fileName ?? "";
        int lastSep = raw.LastIndexOfAny(['/', '\\']);
        string leaf = lastSep >= 0 ? raw[(lastSep + 1)..] : raw;
        if (!ImportStagingQueue.TrySanitizeFileName(leaf, out string safeName, out _) || string.IsNullOrEmpty(safeName))
        {
            safeName = "save_export.bin";
        }

        var asciiBuilder = new StringBuilder(safeName.Length);
        foreach (char c in safeName)
        {
            if (c >= 0x20 && c <= 0x7E && c != '"' && c != '\\' && c != ';')
            {
                asciiBuilder.Append(c);
            }
            else
            {
                asciiBuilder.Append('_');
            }
        }
        string asciiName = asciiBuilder.ToString();
        string utf8EncodedName = Uri.EscapeDataString(safeName);

        return
            "HTTP/1.1 200 OK\r\n" +
            "Content-Type: application/octet-stream\r\n" +
            $"Content-Disposition: attachment; filename=\"{asciiName}\"; filename*=UTF-8''{utf8EncodedName}\r\n" +
            $"Content-Length: {Math.Max(0, contentLength)}\r\n" +
            "Cache-Control: no-store\r\n" +
            "X-Content-Type-Options: nosniff\r\n" +
            "Referrer-Policy: no-referrer\r\n" +
            "X-Frame-Options: DENY\r\n" +
            "Connection: close\r\n\r\n";
    }

    private static async Task WriteWithTimeoutAsync(NetworkStream stream, ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        writeCts.CancelAfter(SocketIoTimeoutMs);
        try
        {
            await stream.WriteAsync(data, writeCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new IOException("socket write timed out");
        }
    }

    private static async Task FlushWithTimeoutAsync(NetworkStream stream, CancellationToken ct)
    {
        using var flushCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        flushCts.CancelAfter(SocketIoTimeoutMs);
        try
        {
            await stream.FlushAsync(flushCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new IOException("socket flush timed out");
        }
    }

    private static async Task WriteNoContentResponseAsync(NetworkStream stream, CancellationToken ct)
    {
        const string header =
            "HTTP/1.1 204 No Content\r\n" +
            "Cache-Control: no-store\r\n" +
            "X-Content-Type-Options: nosniff\r\n" +
            "Referrer-Policy: no-referrer\r\n" +
            "X-Frame-Options: DENY\r\n" +
            "Connection: close\r\n\r\n";
        byte[] headerBytes = Encoding.ASCII.GetBytes(header);
        await WriteWithTimeoutAsync(stream, headerBytes, ct).ConfigureAwait(false);
        await FlushWithTimeoutAsync(stream, ct).ConfigureAwait(false);
    }

    private static async Task WriteFileDownloadResponseAsync(
        NetworkStream stream,
        string fileName,
        FileStream openStream,
        long contentLength,
        CancellationToken ct,
        Action? touchActivity = null,
        Action? onHeadersCommitted = null)
    {
        string header = BuildBinaryDownloadHeaders(fileName, contentLength);
        byte[] headerBytes = Encoding.ASCII.GetBytes(header);
        await WriteWithTimeoutAsync(stream, headerBytes, ct).ConfigureAwait(false);
        onHeadersCommitted?.Invoke();
        byte[] buffer = new byte[65536];
        long remaining = contentLength;
        while (remaining > 0)
        {
            int toRead = (int)Math.Min(buffer.Length, remaining);
            int read = await openStream.ReadAsync(buffer.AsMemory(0, toRead), ct).ConfigureAwait(false);
            if (read <= 0)
            {
                break;
            }
            await WriteWithTimeoutAsync(stream, buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            remaining -= read;
            touchActivity?.Invoke();
        }
        await FlushWithTimeoutAsync(stream, ct).ConfigureAwait(false);
    }

    private static async Task WriteFileDownloadResponseAsync(
        NetworkStream stream,
        string fileName,
        string filePath,
        long contentLength,
        CancellationToken ct,
        Action? touchActivity = null,
        Action? onHeadersCommitted = null)
    {
        await using var fs = new FileStream(filePath, FileMode.Open, System.IO.FileAccess.Read, FileShare.Read, 65536, useAsync: true);
        await WriteFileDownloadResponseAsync(stream, fileName, fs, contentLength, ct, touchActivity, onHeadersCommitted).ConfigureAwait(false);
    }

    private static async Task WriteRawResponseAsync(
        NetworkStream stream,
        int statusCode,
        string reason,
        string contentType,
        byte[] body,
        CancellationToken ct,
        string extraHeaders = "")
    {
        string header =
            $"HTTP/1.1 {statusCode} {reason}\r\n" +
            $"Content-Type: {contentType}\r\n" +
            $"Content-Length: {body.Length}\r\n" +
            "Cache-Control: no-store\r\n" +
            "X-Content-Type-Options: nosniff\r\n" +
            "Referrer-Policy: no-referrer\r\n" +
            "X-Frame-Options: DENY\r\n" +
            extraHeaders +
            "Connection: close\r\n\r\n";
        byte[] headerBytes = Encoding.ASCII.GetBytes(header);
        await WriteWithTimeoutAsync(stream, headerBytes, ct).ConfigureAwait(false);
        if (body.Length > 0)
        {
            await WriteWithTimeoutAsync(stream, body, ct).ConfigureAwait(false);
        }
        await FlushWithTimeoutAsync(stream, ct).ConfigureAwait(false);
    }

    private sealed class UploadRejectException(int statusCode, string reasonPhrase, string message) : Exception(message)
    {
        public int StatusCode { get; } = statusCode;
        public string ReasonPhrase { get; } = reasonPhrase;
    }

    private sealed class BoundedHttpBodyStream : Stream
    {
        private readonly NetworkStream _inner;
        private readonly byte[] _initialBuffer;
        private int _initialPos;
        private readonly int _initialEnd;
        private long _remaining;
        private readonly long _deadlineTickMs;

        public BoundedHttpBodyStream(
            NetworkStream inner,
            ArraySegment<byte> initial,
            long contentLength,
            TimeSpan totalReadTimeout = default)
        {
            _inner = inner;
            _initialBuffer = initial.Array ?? Array.Empty<byte>();
            _initialPos = initial.Offset;
            _initialEnd = initial.Offset + initial.Count;
            _remaining = contentLength;
            long timeoutMs = Math.Max(1L, (long)(totalReadTimeout > TimeSpan.Zero ? totalReadTimeout : TimeSpan.FromSeconds(180)).TotalMilliseconds);
            _deadlineTickMs = System.Environment.TickCount64 + timeoutMs;
        }

        private void CheckDeadline()
        {
            if (System.Environment.TickCount64 > _deadlineTickMs)
            {
                throw new IOException("upload total timeout exceeded");
            }
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_remaining <= 0 || count <= 0)
            {
                return 0;
            }
            CheckDeadline();

            int toRead = (int)Math.Min(count, _remaining);
            if (_initialPos < _initialEnd)
            {
                int avail = _initialEnd - _initialPos;
                int copy = Math.Min(toRead, avail);
                Buffer.BlockCopy(_initialBuffer, _initialPos, buffer, offset, copy);
                _initialPos += copy;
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

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_remaining <= 0 || buffer.Length <= 0)
            {
                return 0;
            }
            cancellationToken.ThrowIfCancellationRequested();
            CheckDeadline();

            int toRead = (int)Math.Min(buffer.Length, _remaining);
            if (_initialPos < _initialEnd)
            {
                int avail = _initialEnd - _initialPos;
                int copy = Math.Min(toRead, avail);
                _initialBuffer.AsMemory(_initialPos, copy).CopyTo(buffer);
                _initialPos += copy;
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
    }

    private sealed class ChunkedHttpBodyStream : Stream
    {
        private readonly NetworkStream _inner;
        private readonly byte[] _initialBuffer;
        private int _initialPos;
        private readonly int _initialEnd;
        private readonly long _maxTotalBytes;
        private readonly long _deadlineTickMs;
        private long _totalRead;
        private long _chunkRemaining;
        private bool _needChunkCrlf;
        private bool _eof;
        private readonly byte[] _singleByte = new byte[1];

        public ChunkedHttpBodyStream(NetworkStream inner, ArraySegment<byte> initial, long maxTotalBytes, TimeSpan totalReadTimeout)
        {
            _inner = inner;
            _initialBuffer = initial.Array ?? Array.Empty<byte>();
            _initialPos = initial.Offset;
            _initialEnd = initial.Offset + initial.Count;
            _maxTotalBytes = maxTotalBytes;
            long timeoutMs = Math.Max(1L, (long)(totalReadTimeout > TimeSpan.Zero ? totalReadTimeout : TimeSpan.FromSeconds(180)).TotalMilliseconds);
            _deadlineTickMs = System.Environment.TickCount64 + timeoutMs;
        }

        private void CheckDeadline()
        {
            if (System.Environment.TickCount64 > _deadlineTickMs)
            {
                throw new IOException("chunked upload total timeout exceeded");
            }
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_eof || count <= 0)
            {
                return 0;
            }
            CheckDeadline();

            if (_chunkRemaining == 0)
            {
                if (_needChunkCrlf)
                {
                    ExpectCrlf();
                    _needChunkCrlf = false;
                }

                string line = ReadAsciiLine(128);
                int semi = line.IndexOf(';');
                string hex = (semi >= 0 ? line[..semi] : line).Trim();
                if (!long.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out long chunkSize) || chunkSize < 0)
                {
                    throw new InvalidDataException("invalid HTTP chunk size");
                }
                if (chunkSize == 0)
                {
                    // Consume optional trailer lines terminated by an empty CRLF line.
                    for (int trailerIdx = 0; trailerIdx < 32; trailerIdx++)
                    {
                        string trailer = ReadAsciiLine(1024);
                        if (trailer.Length == 0)
                            break;
                    }
                    _eof = true;
                    return 0;
                }
                _chunkRemaining = chunkSize;
                _needChunkCrlf = true;
            }

            long remainingBudget = _maxTotalBytes - _totalRead;
            if (remainingBudget <= 0)
            {
                throw new InvalidDataException("chunked request exceeds maximum size");
            }
            int toRead = (int)Math.Min(Math.Min(count, _chunkRemaining), remainingBudget + 1);
            int read = ReadRawBytes(buffer, offset, toRead);
            if (read <= 0)
            {
                throw new IOException("unexpected EOF inside HTTP chunk");
            }
            _chunkRemaining -= read;
            _totalRead += read;
            if (_totalRead > _maxTotalBytes)
            {
                throw new InvalidDataException("chunked request exceeds maximum size");
            }
            return read;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_eof || buffer.Length <= 0)
            {
                return 0;
            }
            cancellationToken.ThrowIfCancellationRequested();
            CheckDeadline();

            if (_chunkRemaining == 0)
            {
                if (_needChunkCrlf)
                {
                    await ExpectCrlfAsync(cancellationToken).ConfigureAwait(false);
                    _needChunkCrlf = false;
                }

                string line = await ReadAsciiLineAsync(128, cancellationToken).ConfigureAwait(false);
                int semi = line.IndexOf(';');
                string hex = (semi >= 0 ? line[..semi] : line).Trim();
                if (!long.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out long chunkSize) || chunkSize < 0)
                {
                    throw new InvalidDataException("invalid HTTP chunk size");
                }
                if (chunkSize == 0)
                {
                    // Consume optional trailer lines terminated by an empty CRLF line.
                    for (int trailerIdx = 0; trailerIdx < 32; trailerIdx++)
                    {
                        string trailer = await ReadAsciiLineAsync(1024, cancellationToken).ConfigureAwait(false);
                        if (trailer.Length == 0)
                            break;
                    }
                    _eof = true;
                    return 0;
                }
                _chunkRemaining = chunkSize;
                _needChunkCrlf = true;
            }

            long remainingBudget = _maxTotalBytes - _totalRead;
            if (remainingBudget <= 0)
            {
                throw new InvalidDataException("chunked request exceeds maximum size");
            }
            int toRead = (int)Math.Min(Math.Min(buffer.Length, _chunkRemaining), remainingBudget + 1);
            int read = await ReadRawBytesAsync(buffer[..toRead], cancellationToken).ConfigureAwait(false);
            if (read <= 0)
            {
                throw new IOException("unexpected EOF inside HTTP chunk");
            }
            _chunkRemaining -= read;
            _totalRead += read;
            if (_totalRead > _maxTotalBytes)
            {
                throw new InvalidDataException("chunked request exceeds maximum size");
            }
            return read;
        }

        private int ReadRawBytes(byte[] buffer, int offset, int count)
        {
            if (_initialPos < _initialEnd)
            {
                int copy = Math.Min(count, _initialEnd - _initialPos);
                Buffer.BlockCopy(_initialBuffer, _initialPos, buffer, offset, copy);
                _initialPos += copy;
                return copy;
            }
            return _inner.Read(buffer, offset, count);
        }

        private async ValueTask<int> ReadRawBytesAsync(Memory<byte> buffer, CancellationToken ct)
        {
            if (_initialPos < _initialEnd)
            {
                int copy = Math.Min(buffer.Length, _initialEnd - _initialPos);
                _initialBuffer.AsMemory(_initialPos, copy).CopyTo(buffer);
                _initialPos += copy;
                return copy;
            }
            return await _inner.ReadAsync(buffer, ct).ConfigureAwait(false);
        }

        private int ReadByteRaw()
        {
            CheckDeadline();
            if (_initialPos < _initialEnd)
            {
                return _initialBuffer[_initialPos++];
            }
            return _inner.ReadByte();
        }

        private async ValueTask<int> ReadByteRawAsync(CancellationToken ct)
        {
            CheckDeadline();
            if (_initialPos < _initialEnd)
            {
                return _initialBuffer[_initialPos++];
            }
            _singleByte[0] = 0;
            int read = await _inner.ReadAsync(_singleByte.AsMemory(0, 1), ct).ConfigureAwait(false);
            return read <= 0 ? -1 : _singleByte[0];
        }

        private string ReadAsciiLine(int maxLen)
        {
            Span<byte> lineBuf = stackalloc byte[maxLen];
            int idx = 0;
            while (true)
            {
                int b = ReadByteRaw();
                if (b < 0) throw new IOException("unexpected EOF reading chunk header");
                if (b == '\n')
                {
                    int len = idx > 0 && lineBuf[idx - 1] == '\r' ? idx - 1 : idx;
                    return Encoding.ASCII.GetString(lineBuf[..len]);
                }
                if (idx >= maxLen) throw new InvalidDataException("chunk header line too long");
                lineBuf[idx++] = (byte)b;
            }
        }

        private async ValueTask<string> ReadAsciiLineAsync(int maxLen, CancellationToken ct)
        {
            byte[] lineBuf = new byte[maxLen];
            int idx = 0;
            while (true)
            {
                int b = await ReadByteRawAsync(ct).ConfigureAwait(false);
                if (b < 0) throw new IOException("unexpected EOF reading chunk header");
                if (b == '\n')
                {
                    int len = idx > 0 && lineBuf[idx - 1] == '\r' ? idx - 1 : idx;
                    return Encoding.ASCII.GetString(lineBuf, 0, len);
                }
                if (idx >= maxLen) throw new InvalidDataException("chunk header line too long");
                lineBuf[idx++] = (byte)b;
            }
        }

        private void ExpectCrlf()
        {
            int first = ReadByteRaw();
            if (first == '\r')
            {
                if (ReadByteRaw() != '\n') throw new InvalidDataException("invalid chunk terminator");
                return;
            }
            if (first != '\n')
            {
                throw new InvalidDataException("missing chunk CRLF");
            }
        }

        private async ValueTask ExpectCrlfAsync(CancellationToken ct)
        {
            int first = await ReadByteRawAsync(ct).ConfigureAwait(false);
            if (first == '\r')
            {
                if (await ReadByteRawAsync(ct).ConfigureAwait(false) != '\n') throw new InvalidDataException("invalid chunk terminator");
                return;
            }
            if (first != '\n')
            {
                throw new InvalidDataException("missing chunk CRLF");
            }
        }

        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
