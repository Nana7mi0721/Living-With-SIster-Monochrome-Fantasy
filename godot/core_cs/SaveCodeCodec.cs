using System;
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace Lwsmf.Core;

/// <summary>
/// Compact zero-network single-slot save code encoder/decoder:
/// <c>LWSMF1:&lt;Base64Url(4B_CRC32_LE + Brotli(canonical_slot_json))&gt;</c>.
/// Contains only a single <see cref="SaveState"/> (no thumbnails), strictly bounds
/// input/decompressed sizes, verifies IEEE CRC32 before decompression, and validates
/// decoded payloads through <see cref="SaveCodec.FromJson"/>.
/// </summary>
public static class SaveCodeCodec
{
    public const string Prefix = "LWSMF1:";
    public const int MaxDecodedBytes = 2 * 1024 * 1024;
    public const int MaxCompressedBytes = MaxDecodedBytes + 1024;
    public const int MaxEncodedCodeLength = 3 * 1024 * 1024;

    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly uint[] Crc32Table = BuildCrc32Table();

    private static uint[] BuildCrc32Table()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i;
            for (int bit = 0; bit < 8; bit++)
            {
                c = (c & 1u) != 0 ? (0xEDB88320u ^ (c >> 1)) : (c >> 1);
            }
            table[i] = c;
        }
        return table;
    }

    /// <summary>Compute standard IEEE 802.3 CRC32 over <paramref name="data"/>.</summary>
    public static uint ComputeCrc32(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFFu;
        for (int i = 0; i < data.Length; i++)
        {
            crc = Crc32Table[(crc ^ data[i]) & 0xFFu] ^ (crc >> 8);
        }
        return crc ^ 0xFFFFFFFFu;
    }

    /// <summary>Human-readable progress summary for previewing a decoded save slot.</summary>
    public static string BuildSummary(SaveState state)
    {
        if (state == null) return "";
        return SaveFormatRegistry.FormatProgressSummary(state.Vars, state.PlayFrames);
    }

    /// <summary>
    /// Encode a single validated <see cref="SaveState"/> into a compact clipboard save code.
    /// Never throws on invalid input; returns a Chinese error message on failure.
    /// </summary>
    public static bool TryEncode(SaveState? state, out string code, out string error)
    {
        code = "";
        error = "";
        if (state == null)
        {
            error = "存档数据为空，无法生成存档码。";
            return false;
        }
        if (SaveCodec.HasLoneSurrogates(state) || !SaveCodec.Validate(state))
        {
            error = "存档数据未通过结构校验，无法生成存档码。";
            return false;
        }

        try
        {
            using var jsonStream = new BoundedWriteStream(MaxDecodedBytes);
            JsonSerializer.Serialize(jsonStream, state, LwsmfJsonContext.Default.SaveState);
            byte[] jsonBytes = jsonStream.ToArray();
            if (jsonBytes.Length == 0)
            {
                error = "存档序列化结果为空，无法生成存档码。";
                return false;
            }

            byte[] compressed;
            using (var compMs = new MemoryStream())
            {
                using (var brotli = new BrotliStream(compMs, CompressionLevel.Optimal, leaveOpen: true))
                {
                    brotli.Write(jsonBytes, 0, jsonBytes.Length);
                }
                compressed = compMs.ToArray();
            }

            if (compressed.Length == 0 || compressed.Length > MaxCompressedBytes)
            {
                error = "压缩后的存档码体积超出安全上限，请改用文件导出。";
                return false;
            }

            uint crc = ComputeCrc32(compressed);
            byte[] payload = new byte[4 + compressed.Length];
            BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(0, 4), crc);
            Buffer.BlockCopy(compressed, 0, payload, 4, compressed.Length);

            code = Prefix + EncodeBase64Url(payload);
            return true;
        }
        catch (PayloadTooLargeException)
        {
            error = "该存档体积超过剪贴板存档码上限（2 MB），请改用文件或局域网导出。";
            return false;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or ArgumentException
                                   or InvalidDataException or IOException)
        {
            error = "生成存档码失败：" + ex.Message;
            return false;
        }
    }

    /// <summary>
    /// Decode and validate a clipboard save code. Strips surrounding and embedded whitespace/newlines,
    /// verifies prefix, Base64Url encoding, CRC32, bounded Brotli decompression (&lt;= 2 MB), strict UTF-8,
    /// and <see cref="SaveCodec.FromJson"/> semantic validation. Never throws.
    /// </summary>
    public static bool TryDecode(string? rawText, out SaveState? state, out string error)
    {
        state = null;
        error = "";
        if (string.IsNullOrWhiteSpace(rawText))
        {
            error = "剪贴板为空，请先复制有效存档码（LWSMF1:...）。";
            return false;
        }

        if (!TryStripWhitespaceBounded(rawText, MaxEncodedCodeLength, out string cleaned))
        {
            error = "存档码长度超过上限，已拒绝解析。";
            return false;
        }

        if (!cleaned.StartsWith(Prefix, StringComparison.Ordinal))
        {
            error = "存档码前缀无效（应以 LWSMF1: 开头）。";
            return false;
        }

        string body = cleaned[Prefix.Length..];
        if (body.Length == 0)
        {
            error = "存档码缺少正文数据。";
            return false;
        }

        if (!TryDecodeBase64UrlBounded(body, MaxCompressedBytes + 4, out byte[] payload, out bool tooLarge))
        {
            error = tooLarge
                ? "存档码压缩载荷超过安全上限，已拒绝解析。"
                : "存档码格式无效（Base64Url 编码损坏）。";
            return false;
        }

        if (payload.Length < 5)
        {
            error = "存档码数据不完整（缺少校验头或载荷）。";
            return false;
        }

        uint expectedCrc = BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(0, 4));
        ReadOnlySpan<byte> compressedSpan = payload.AsSpan(4);
        uint actualCrc = ComputeCrc32(compressedSpan);
        if (actualCrc != expectedCrc)
        {
            error = "存档码校验失败（CRC32 不匹配，可能复制不完整或内容已被篡改）。";
            return false;
        }

        if (!TryDecompressBrotliBounded(payload, 4, payload.Length - 4, MaxDecodedBytes, out byte[] jsonBytes, out bool exceededLimit))
        {
            error = exceededLimit
                ? "存档码解压后体积超过 2 MB 安全上限，已拒绝导入。"
                : "存档码压缩数据损坏，无法解压。";
            return false;
        }

        string json;
        try
        {
            json = StrictUtf8.GetString(jsonBytes);
        }
        catch (DecoderFallbackException)
        {
            error = "存档码文本编码无效（非合法 UTF-8）。";
            return false;
        }

        SaveState? parsed = SaveCodec.FromJson(json);
        if (parsed == null)
        {
            error = "存档码内容未通过存档结构校验，已拒绝导入。";
            return false;
        }

        state = parsed;
        return true;
    }

    internal static string EncodeBase64Url(byte[] bytes)
    {
        return Convert.ToBase64String(bytes)
            .Replace('+', '-')
            .Replace('/', '_')
            .TrimEnd('=');
    }

    private static bool TryStripWhitespaceBounded(string rawText, int maxNonWhitespace, out string cleaned)
    {
        cleaned = "";
        int estimated = Math.Min(rawText.Length, Math.Min(maxNonWhitespace, 4096));
        var sb = new StringBuilder(estimated);
        for (int i = 0; i < rawText.Length; i++)
        {
            char c = rawText[i];
            if (char.IsWhiteSpace(c)) continue;
            if (sb.Length >= maxNonWhitespace) return false;
            sb.Append(c);
        }
        cleaned = sb.ToString();
        return true;
    }

    private static bool TryDecodeBase64UrlBounded(string body, int maxDecodedBytes, out byte[] decoded, out bool tooLarge)
    {
        decoded = Array.Empty<byte>();
        tooLarge = false;
        if (string.IsNullOrEmpty(body)) return false;

        int pad = 0;
        if (body.EndsWith("==", StringComparison.Ordinal)) pad = 2;
        else if (body.EndsWith('=')) pad = 1;

        int contentLen = body.Length - pad;
        if (contentLen <= 0) return false;

        int rem = body.Length % 4;
        if (rem == 1) return false;
        if (pad > 0 && rem != 0) return false;

        int totalLen = rem == 0 ? body.Length : body.Length + (4 - rem);
        long estimatedBytes = ((long)totalLen / 4L) * 3L;
        if (estimatedBytes > (long)maxDecodedBytes + 3L)
        {
            tooLarge = true;
            return false;
        }

        var chars = new char[totalLen];
        for (int i = 0; i < contentLen; i++)
        {
            char c = body[i];
            if ((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9'))
            {
                chars[i] = c;
            }
            else if (c == '-')
            {
                chars[i] = '+';
            }
            else if (c == '_')
            {
                chars[i] = '/';
            }
            else
            {
                return false;
            }
        }
        for (int i = contentLen; i < totalLen; i++)
        {
            chars[i] = '=';
        }

        byte[] buffer = new byte[(int)estimatedBytes];
        if (!Convert.TryFromBase64Chars(chars, buffer, out int written))
        {
            return false;
        }
        if (written > maxDecodedBytes)
        {
            tooLarge = true;
            return false;
        }
        if (written == buffer.Length)
        {
            decoded = buffer;
        }
        else
        {
            decoded = new byte[written];
            Buffer.BlockCopy(buffer, 0, decoded, 0, written);
        }
        return true;
    }

    private static bool TryDecompressBrotliBounded(
        byte[] source,
        int offset,
        int count,
        int maxDecodedBytes,
        out byte[] decoded,
        out bool exceededLimit)
    {
        decoded = Array.Empty<byte>();
        exceededLimit = false;
        try
        {
            using var input = new MemoryStream(source, offset, count, writable: false);
            using var brotli = new BrotliStream(input, CompressionMode.Decompress);
            using var output = new MemoryStream();
            byte[] chunk = new byte[16384];
            int total = 0;
            while (true)
            {
                int remainingPlusOne = (maxDecodedBytes - total) + 1;
                int toRead = Math.Min(chunk.Length, remainingPlusOne);
                int read = brotli.Read(chunk, 0, toRead);
                if (read <= 0) break;
                total += read;
                if (total > maxDecodedBytes)
                {
                    exceededLimit = true;
                    return false;
                }
                output.Write(chunk, 0, read);
            }
            decoded = output.ToArray();
            return decoded.Length > 0;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or ArgumentException)
        {
            return false;
        }
    }

    private sealed class PayloadTooLargeException : Exception { }

    private sealed class BoundedWriteStream : Stream
    {
        private readonly MemoryStream _inner = new();
        private readonly int _maxBytes;

        public BoundedWriteStream(int maxBytes) => _maxBytes = maxBytes;

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => _inner.Length;
        public override long Position
        {
            get => _inner.Position;
            set => throw new NotSupportedException();
        }

        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
            if (count < 0) throw new ArgumentOutOfRangeException(nameof(count));
            if (_inner.Length + count > _maxBytes) throw new PayloadTooLargeException();
            _inner.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (_inner.Length + buffer.Length > _maxBytes) throw new PayloadTooLargeException();
            _inner.Write(buffer);
        }

        public override void WriteByte(byte value)
        {
            if (_inner.Length + 1 > _maxBytes) throw new PayloadTooLargeException();
            _inner.WriteByte(value);
        }

        public byte[] ToArray() => _inner.ToArray();

        protected override void Dispose(bool disposing)
        {
            if (disposing) _inner.Dispose();
            base.Dispose(disposing);
        }
    }
}
