using System;
using System.Buffers;
using System.IO;
using System.IO.Compression;

namespace Lwsmf.Core;

internal static class BoundedDeflateReader
{
    private const int ChunkBytes = 65536;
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

    internal static uint ComputeCrc32(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFFu;
        foreach (byte b in data)
        {
            crc = Crc32Table[(crc ^ b) & 0xFFu] ^ (crc >> 8);
        }
        return crc ^ 0xFFFFFFFFu;
    }

    /// <summary>
    /// Inflates a raw RFC 1951 Deflate payload (ZIP method 8) with a hard upper bound on output bytes.
    /// Aborts immediately as soon as decompressed output would exceed the limit so ZIP bombs with
    /// forged small headers never allocate unbounded memory.
    /// </summary>
    internal static bool TryInflateRawDeflate(
        ReadOnlySpan<byte> compressed,
        int maxOutputBytes,
        int expectedOutputBytes,
        long expectedCrc32,
        out byte[] output,
        out string error)
    {
        output = Array.Empty<byte>();
        error = "";

        if (maxOutputBytes < 0)
        {
            error = "无效的 ZIP 解压上限";
            return false;
        }
        if (expectedOutputBytes > maxOutputBytes)
        {
            error = "单个文件超过允许上限";
            return false;
        }

        int hardLimit = expectedOutputBytes >= 0
            ? Math.Min(maxOutputBytes, expectedOutputBytes)
            : maxOutputBytes;

        byte[]? pooledInput = null;
        byte[]? exactOutput = null;
        byte[] chunk = ArrayPool<byte>.Shared.Rent(ChunkBytes);
        try
        {
            int inputLen = compressed.Length;
            byte[] inputBuf;
            if (inputLen == 0)
            {
                inputBuf = Array.Empty<byte>();
            }
            else
            {
                pooledInput = ArrayPool<byte>.Shared.Rent(inputLen);
                compressed.CopyTo(pooledInput);
                inputBuf = pooledInput;
            }
            using var src = new MemoryStream(inputBuf, 0, inputLen, writable: false);
            using var deflate = new DeflateStream(src, CompressionMode.Decompress, leaveOpen: false);
            using MemoryStream? dst = expectedOutputBytes >= 0 ? null : new MemoryStream(Math.Min(hardLimit, ChunkBytes));
            if (expectedOutputBytes >= 0)
                exactOutput = expectedOutputBytes == 0 ? Array.Empty<byte>() : new byte[expectedOutputBytes];

            int total = 0;
            uint crc = 0xFFFFFFFFu;
            while (true)
            {
                int remaining = hardLimit - total;
                if (remaining == 0)
                {
                    int extra = deflate.Read(chunk, 0, 1);
                    if (extra > 0)
                    {
                        error = "ZIP 条目解压长度超过上限或与目录不一致";
                        return false;
                    }
                    break;
                }

                int read;
                if (exactOutput != null)
                {
                    read = deflate.Read(exactOutput, total, remaining);
                    if (read <= 0)
                        break;
                    for (int i = 0; i < read; i++)
                        crc = Crc32Table[(crc ^ exactOutput[total + i]) & 0xFFu] ^ (crc >> 8);
                }
                else
                {
                    int toRead = Math.Min(ChunkBytes, remaining);
                    read = deflate.Read(chunk, 0, toRead);
                    if (read <= 0)
                        break;
                    dst!.Write(chunk, 0, read);
                    for (int i = 0; i < read; i++)
                        crc = Crc32Table[(crc ^ chunk[i]) & 0xFFu] ^ (crc >> 8);
                }
                total += read;
            }

            if (expectedOutputBytes >= 0 && total != expectedOutputBytes)
            {
                error = "ZIP 条目解压长度与目录不一致";
                return false;
            }

            if (expectedCrc32 >= 0)
            {
                uint actualCrc = crc ^ 0xFFFFFFFFu;
                if (actualCrc != (uint)expectedCrc32)
                {
                    error = "ZIP 条目 CRC32 校验失败";
                    return false;
                }
            }

            output = exactOutput ?? dst!.ToArray();
            return true;
        }
        catch (InvalidDataException)
        {
            error = "ZIP 条目 Deflate 压缩流损坏";
            return false;
        }
        catch (IOException)
        {
            error = "读取 ZIP 条目 Deflate 流失败";
            return false;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
            if (pooledInput != null) ArrayPool<byte>.Shared.Return(pooledInput);
        }
    }
}
