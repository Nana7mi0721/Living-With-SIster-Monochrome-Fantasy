using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Godot;
using Lwsmf.Core;

namespace Lwsmf.Presentation;

public partial class LanSaveUploadServer : RefCounted
{
    internal sealed class MultipartStreamReader
    {
        private readonly Stream _body;
        private readonly byte[] _dashBoundary;
        private readonly byte[] _crlfDashBoundary;
        private readonly Action? _touchActivity;
        private readonly LanUploadThroughputWatchdog? _throughputWatchdog;
        private readonly byte[] _buf;
        private int _pos;
        private int _len;
        private bool _eof;

        public bool HasCurrentPart { get; private set; }

        public MultipartStreamReader(
            Stream body,
            string boundary,
            Action? touchActivity = null,
            LanUploadThroughputWatchdog? throughputWatchdog = null)
        {
            _body = body;
            _touchActivity = touchActivity;
            _throughputWatchdog = throughputWatchdog;
            _dashBoundary = Encoding.ASCII.GetBytes("--" + boundary);
            _crlfDashBoundary = Encoding.ASCII.GetBytes("\r\n--" + boundary);
            _buf = new byte[128 * 1024 + _crlfDashBoundary.Length + 16];
        }

        public bool MoveToFirstPart()
        {
            EnsureAvailable(_dashBoundary.Length + 2);
            if (_len - _pos >= _dashBoundary.Length
                && _buf.AsSpan(_pos, _dashBoundary.Length).SequenceEqual(_dashBoundary))
            {
                _pos += _dashBoundary.Length;
                return ConsumeBoundarySuffix();
            }

            while (true)
            {
                int idx = _buf.AsSpan(_pos, _len - _pos).IndexOf(_crlfDashBoundary);
                if (idx >= 0)
                {
                    _pos += idx + _crlfDashBoundary.Length;
                    return ConsumeBoundarySuffix();
                }

                if (_eof || _len - _pos > MaxPartHeaderBytes)
                {
                    return false;
                }

                if (!FillBuffer())
                {
                    return false;
                }
            }
        }

        private const int MaxPartHeaderLines = 32;

        public Dictionary<string, string> ReadPartHeaders(int maxHeaderBytes)
        {
            if (maxHeaderBytes <= 0)
                maxHeaderBytes = MaxPartHeaderBytes;
            int headerEnd = -1;
            while (true)
            {
                headerEnd = _buf.AsSpan(_pos, _len - _pos).IndexOf("\r\n\r\n"u8);
                if (headerEnd >= 0)
                {
                    if (headerEnd > maxHeaderBytes)
                    {
                        throw new UploadRejectException(400, "Bad Request", "multipart part 请求头过大");
                    }
                    break;
                }
                if (_len - _pos >= maxHeaderBytes)
                {
                    throw new UploadRejectException(400, "Bad Request", "multipart part 请求头过大");
                }
                if (_eof || !FillBuffer())
                {
                    throw new InvalidDataException("truncated multipart part headers");
                }
            }

            string headerText = Encoding.UTF8.GetString(_buf, _pos, headerEnd);
            _pos += headerEnd + 4;

            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            string[] lines = headerText.Split(["\r\n"], StringSplitOptions.None);
            if (lines.Length > MaxPartHeaderLines)
            {
                throw new UploadRejectException(400, "Bad Request", "multipart part 请求头行数过多");
            }
            foreach (string line in lines)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                int colon = line.IndexOf(':');
                if (colon <= 0)
                {
                    throw new UploadRejectException(400, "Bad Request", "multipart part 请求头格式无效");
                }
                string headerName = line[..colon].Trim();
                if (LanHttpRequestParser.IsSingleValueHeader(headerName) && headers.ContainsKey(headerName))
                {
                    throw new UploadRejectException(400, "Bad Request", "multipart part 包含重复请求头");
                }
                headers[headerName] = line[(colon + 1)..].Trim();
            }
            return headers;
        }

        public Stream OpenPartBodyStream() => new MultipartPartBodyStream(this);

        public void DrainCurrentPart(int maxBytes)
        {
            byte[] scratch = new byte[4096];
            int total = 0;
            while (true)
            {
                int r = ReadPartBody(scratch, 0, scratch.Length);
                if (r <= 0) break;
                total += r;
                if (total > maxBytes)
                {
                    throw new UploadRejectException(400, "Bad Request", "表单字段超出长度限制");
                }
            }
        }

        public bool AdvanceAfterPartEnd()
        {
            EnsureAvailable(_crlfDashBoundary.Length + 2);
            if (_len - _pos < _crlfDashBoundary.Length
                || !_buf.AsSpan(_pos, _crlfDashBoundary.Length).SequenceEqual(_crlfDashBoundary))
            {
                throw new InvalidDataException("expected multipart boundary");
            }
            _pos += _crlfDashBoundary.Length;
            return ConsumeBoundarySuffix();
        }

        internal int ReadPartBody(byte[] dest, int offset, int count)
        {
            if (count <= 0) return 0;

            while (true)
            {
                if (!_eof)
                {
                    EnsureAvailable(_crlfDashBoundary.Length);
                }

                int avail = _len - _pos;
                int idx = _buf.AsSpan(_pos, avail).IndexOf(_crlfDashBoundary);
                if (idx >= 0)
                {
                    if (idx == 0)
                    {
                        return 0;
                    }
                    int toCopy = Math.Min(count, idx);
                    Buffer.BlockCopy(_buf, _pos, dest, offset, toCopy);
                    _pos += toCopy;
                    RecordReadProgress(toCopy);
                    return toCopy;
                }

                if (_eof)
                {
                    throw new InvalidDataException("multipart 数据截断，缺少结束分隔符");
                }

                int safeCount = avail - (_crlfDashBoundary.Length - 1);
                if (safeCount > 0)
                {
                    int toCopy = Math.Min(count, safeCount);
                    Buffer.BlockCopy(_buf, _pos, dest, offset, toCopy);
                    _pos += toCopy;
                    RecordReadProgress(toCopy);
                    return toCopy;
                }

                FillBuffer();
            }
        }

        private void RecordReadProgress(int bytesRead)
        {
            if (_throughputWatchdog == null)
            {
                _touchActivity?.Invoke();
                return;
            }
            if (!_throughputWatchdog.RecordBytesAndCheck(bytesRead, out bool windowAdvanced))
            {
                throw new IOException("upload minimum throughput not met");
            }
            if (windowAdvanced && !_throughputWatchdog.HasWindowAdvancedCallback)
            {
                _touchActivity?.Invoke();
            }
        }

        private bool ConsumeBoundarySuffix()
        {
            EnsureAvailable(2);
            int avail = _len - _pos;
            if (avail >= 2 && _buf[_pos] == (byte)'-' && _buf[_pos + 1] == (byte)'-')
            {
                _pos += 2;
                HasCurrentPart = false;
                return false;
            }
            if (avail >= 2 && _buf[_pos] == (byte)'\r' && _buf[_pos + 1] == (byte)'\n')
            {
                _pos += 2;
                HasCurrentPart = true;
                return true;
            }
            if (avail >= 1 && _buf[_pos] == (byte)'\n')
            {
                _pos += 1;
                HasCurrentPart = true;
                return true;
            }
            HasCurrentPart = false;
            throw new InvalidDataException("multipart 数据截断或边界后缀无效");
        }

        private void EnsureAvailable(int minBytes)
        {
            while (_len - _pos < minBytes && !_eof)
            {
                if (!FillBuffer())
                {
                    break;
                }
            }
        }

        private bool FillBuffer()
        {
            if (_eof) return false;
            if (_pos > 0)
            {
                int unread = _len - _pos;
                if (unread > 0)
                {
                    Buffer.BlockCopy(_buf, _pos, _buf, 0, unread);
                }
                _pos = 0;
                _len = unread;
            }

            if (_len >= _buf.Length)
            {
                return false;
            }

            int read = _body.Read(_buf, _len, _buf.Length - _len);
            if (read <= 0)
            {
                _eof = true;
                return false;
            }
            _len += read;
            return true;
        }

        private sealed class MultipartPartBodyStream(MultipartStreamReader owner) : Stream
        {
            private readonly MultipartStreamReader _owner = owner;
            private bool _done;

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

            public override int Read(byte[] buffer, int offset, int count)
            {
                if (_done) return 0;
                int r = _owner.ReadPartBody(buffer, offset, count);
                if (r == 0) _done = true;
                return r;
            }

            public override void Flush() => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }
}
