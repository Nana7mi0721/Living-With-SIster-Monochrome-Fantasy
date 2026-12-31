using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Lwsmf.Core;

public sealed class WolfArchiveEntry
{
    public string RelativePath { get; init; } = "";
    public string FileName { get; init; } = "";
    public byte[] UpperNameBytes { get; init; } = Array.Empty<byte>();
    public byte[][] AncestorUpperNameBytes { get; init; } = Array.Empty<byte[]>();
    public ulong DataAddress { get; init; }
    public ulong DataSize { get; init; }
    public ulong PressDataSize { get; init; }
    public ulong HuffPressDataSize { get; init; }
    public bool IsCompressed => PressDataSize != WolfArchiveReader.NoCompress
        || HuffPressDataSize != WolfArchiveReader.NoCompress;
}

/// <summary>
/// Pure managed, reflection-free read-only DXArchive (.wolf) reader supporting
/// WOLF RPG v2/v3 archives (DXArchive v6-v8) with built-in version key tables,
/// Huffman + overlapping LZ decompression, and filename parity verification.
/// </summary>
public sealed class WolfArchiveReader : IDisposable
{
    public const ushort MagicDx = 0x5844; // "DX" little-endian
    public const ulong NoCompress = ulong.MaxValue;
    public const uint NoCompress32 = uint.MaxValue;
    public const uint FlagNoKey = 0x0001;
    public const uint FlagNoHeadPress = 0x0002;
    public const long MaxEntryBytes = 64L * 1024L * 1024L;
    public const int MaxEntries = 200_000;
    public const int MaxNameBytes = 2048;
    public const long MaxTotalNameBytes = 32L * 1024L * 1024L;

    public static readonly byte[] KeyV201 =
    {
        0x0F, 0x53, 0xE1, 0x3E, 0x04, 0x37, 0x12, 0x17, 0x60, 0x0F, 0x53, 0xE1,
    };

    public static readonly byte[] KeyV210 =
    {
        0x4C, 0xD9, 0x2A, 0xB7, 0x28, 0x9B, 0xAC, 0x07, 0x3E, 0x77, 0xEC, 0x4C,
    };

    public static readonly byte[] KeyV220 =
    {
        0x38, 0x50, 0x40, 0x28, 0x72, 0x4F, 0x21, 0x70, 0x3B, 0x73, 0x35, 0x38,
    };

    public static readonly byte[] KeyV2225 = Encoding.ASCII.GetBytes("WLFRPrO!p(;s5((8P@((UFWlu$#5(=");

    public static readonly byte[] KeyV300 =
    {
        0x0F, 0x53, 0xE1, 0x3E, 0x8E, 0xB5, 0x41, 0x91, 0x52, 0x16, 0x55, 0xAE, 0x34, 0xC9, 0x8F, 0x79,
        0x59, 0x2F, 0x59, 0x6B, 0x95, 0x19, 0x9B, 0x1B, 0x35, 0x9A, 0x2F, 0xDE, 0xC9, 0x7C, 0x12, 0x96,
        0xC3, 0x14, 0xB5, 0x0F, 0x53, 0xE1, 0x3E, 0x8E,
    };

    public static readonly byte[] KeyV314 =
    {
        0x31, 0xF9, 0x01, 0x36, 0xA3, 0xE3, 0x8D, 0x3C, 0x7B, 0xC3, 0x7D, 0x25, 0xAD, 0x63, 0x28, 0x19,
        0x1B, 0xF7, 0x8E, 0x6C, 0xC4, 0xE5, 0xE2, 0x76, 0x82, 0xEA, 0x4F, 0xED, 0x61, 0xDA, 0xE0, 0x44,
        0x5B, 0xB6, 0x46, 0x3B, 0x06, 0xD5, 0xCE, 0xB6, 0x78, 0x58, 0xD0, 0x7C, 0x82,
    };

    public static readonly byte[] KeyV331 =
    {
        0xCA, 0x08, 0x4C, 0x5D, 0x17, 0x0D, 0xDA, 0xA1, 0xD7, 0x27, 0xC8, 0x41, 0x54, 0x38, 0x82, 0x32,
        0x54, 0xB7, 0xF9, 0x46, 0x8E, 0x13, 0x6B, 0xCA, 0xD0, 0x5C, 0x95, 0x95, 0xE2, 0xDC, 0x03, 0x53,
        0x60, 0x9B, 0x4A, 0x38, 0x17, 0xF3, 0x69, 0x59, 0xA4, 0xC7, 0x9A, 0x43, 0x63, 0xE6, 0x54, 0xAF,
        0xDB, 0xBB, 0x43, 0x58,
    };

    public static readonly byte[] KeyV350 =
    {
        0xD2, 0x84, 0xCE, 0x28, 0xCE, 0x88, 0x82, 0xE4, 0x2A, 0x18, 0x2E, 0x4C, 0x06, 0xB4, 0xEA, 0x84,
        0x06, 0xB8, 0xC6, 0x88, 0x5A, 0xA0, 0x9E, 0x7C, 0x56, 0x40, 0xBA, 0x34, 0x52, 0xCC, 0xC6, 0x7C,
        0x2E, 0x14, 0x12, 0x68, 0xFE, 0x5C, 0x76, 0x94, 0x86, 0x78, 0x8E, 0x4C, 0xBE, 0x88, 0x66, 0x9C,
        0x1E, 0xE0, 0x8E, 0x6C,
    };

    private static readonly byte[] ShortKeyPad = Encoding.ASCII.GetBytes("DXLIBARC");
    private static readonly uint[] Crc32Table = BuildCrc32Table();
    private static readonly Encoding Cp932Encoding = InitCp932();

    private readonly Stream _stream;
    private readonly bool _leaveOpen;
    private readonly object _readLock = new();
    private readonly List<WolfArchiveEntry> _entries = new();
    private readonly Dictionary<string, WolfArchiveEntry> _entriesByPath = new(StringComparer.OrdinalIgnoreCase);

    private byte[] _keyString = Array.Empty<byte>();
    private byte[] _globalKey = Array.Empty<byte>();
    private ulong _dataStartAddress;
    private bool _disposed;

    public ushort Version { get; private set; }
    public uint CharCodeFormat { get; private set; }
    public uint Flags { get; private set; }
    public ushort CryptVersion => (ushort)(Flags >> 16);
    public byte HuffmanEncodeKB { get; private set; }
    public bool IsEncrypted { get; private set; }
    public IReadOnlyList<WolfArchiveEntry> Entries => _entries;

    private WolfArchiveReader(Stream stream, bool leaveOpen)
    {
        _stream = stream;
        _leaveOpen = leaveOpen;
    }

    public static WolfArchiveReader OpenFile(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            throw new ArgumentException("Archive path is empty.", nameof(filePath));
        var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            var reader = new WolfArchiveReader(fs, leaveOpen: false);
            reader.ParseHeaderAndDirectory();
            return reader;
        }
        catch
        {
            fs.Dispose();
            throw;
        }
    }

    public static WolfArchiveReader OpenBytes(byte[] data)
    {
        if (data == null)
            throw new ArgumentNullException(nameof(data));
        var ms = new MemoryStream(data, writable: false);
        try
        {
            var reader = new WolfArchiveReader(ms, leaveOpen: false);
            reader.ParseHeaderAndDirectory();
            return reader;
        }
        catch
        {
            ms.Dispose();
            throw;
        }
    }

    internal static WolfArchiveReader OpenStream(Stream stream, bool leaveOpen = false)
    {
        if (stream == null)
            throw new ArgumentNullException(nameof(stream));
        var reader = new WolfArchiveReader(stream, leaveOpen);
        reader.ParseHeaderAndDirectory();
        return reader;
    }

    public bool TryGetEntry(string relativePath, out WolfArchiveEntry? entry)
    {
        string norm = relativePath.Replace('\\', '/').TrimStart('/');
        return _entriesByPath.TryGetValue(norm, out entry);
    }

    public byte[] ReadEntry(WolfArchiveEntry entry)
    {
        if (entry == null)
            throw new ArgumentNullException(nameof(entry));
        if (_disposed)
            throw new ObjectDisposedException(nameof(WolfArchiveReader));
        if (entry.DataSize > (ulong)MaxEntryBytes)
            throw new InvalidDataException($"Entry '{entry.RelativePath}' exceeds maximum read size ({entry.DataSize} bytes).");
        if (entry.PressDataSize != NoCompress && entry.PressDataSize > (ulong)MaxEntryBytes)
            throw new InvalidDataException($"Entry '{entry.RelativePath}' compressed size exceeds maximum read size ({entry.PressDataSize} bytes).");
        if (entry.HuffPressDataSize != NoCompress && entry.HuffPressDataSize > (ulong)MaxEntryBytes)
            throw new InvalidDataException($"Entry '{entry.RelativePath}' Huffman size exceeds maximum read size ({entry.HuffPressDataSize} bytes).");

        if (entry.DataSize == 0)
            return Array.Empty<byte>();

        lock (_readLock)
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(WolfArchiveReader));

            try
            {
                if (Version >= 8)
                    return ReadEntryV8Locked(entry);
                return ReadEntryV6Locked(entry);
            }
            catch (OverflowException ex)
            {
                throw new InvalidDataException($"Entry '{entry.RelativePath}' size or offset overflow.", ex);
            }
        }
    }

    internal bool TryReadEntryIntoBuffer(
        WolfArchiveEntry entry,
        Func<int, byte[]> rentBuffer,
        Action<byte[]> returnBuffer,
        out byte[]? buffer,
        out int length)
    {
        buffer = null;
        length = 0;
        if (entry == null || _disposed)
            return false;
        if (entry.DataSize == 0 || entry.DataSize > (ulong)MaxEntryBytes)
            return false;
        if (entry.PressDataSize != NoCompress && entry.PressDataSize > (ulong)MaxEntryBytes)
            return false;
        if (entry.HuffPressDataSize != NoCompress && entry.HuffPressDataSize > (ulong)MaxEntryBytes)
            return false;

        byte[]? rented = null;
        lock (_readLock)
        {
            if (_disposed)
                return false;
            try
            {
                int targetLen = checked((int)entry.DataSize);
                rented = rentBuffer(targetLen);
                Span<byte> dest = rented.AsSpan(0, targetLen);
                bool ok = Version >= 8
                    ? ReadEntryV8IntoLocked(entry, dest)
                    : ReadEntryV6IntoLocked(entry, dest);
                if (!ok)
                {
                    returnBuffer(rented);
                    rented = null;
                    return false;
                }
                buffer = rented;
                length = targetLen;
                rented = null;
                return true;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ObjectDisposedException or OverflowException)
            {
                if (rented != null)
                    returnBuffer(rented);
                return false;
            }
        }
    }

    public void Dispose()
    {
        lock (_readLock)
        {
            if (_disposed)
                return;
            _disposed = true;
            if (!_leaveOpen)
                _stream.Dispose();
        }
    }

    /// <summary>
    /// Derives the 7-byte DXArchive v8 XOR key from source key bytes (without trailing NUL).
    /// </summary>
    public static byte[] KeyCreateV8(ReadOnlySpan<byte> source)
    {
        int effectiveLen = source.Length < 4 ? source.Length + ShortKeyPad.Length : source.Length;
        byte[]? effectivePool = null;
        Span<byte> effective = effectiveLen <= 256
            ? stackalloc byte[effectiveLen]
            : (effectivePool = ArrayPool<byte>.Shared.Rent(effectiveLen)).AsSpan(0, effectiveLen);
        int evenCount = (effectiveLen + 1) / 2;
        int oddCount = effectiveLen / 2;
        byte[]? evenPool = null;
        byte[]? oddPool = null;
        try
        {
            if (source.Length < 4)
            {
                source.CopyTo(effective);
                ShortKeyPad.CopyTo(effective.Slice(source.Length));
            }
            else
            {
                source.CopyTo(effective);
            }

            Span<byte> even = evenCount <= 128
                ? stackalloc byte[evenCount]
                : (evenPool = ArrayPool<byte>.Shared.Rent(evenCount)).AsSpan(0, evenCount);
            Span<byte> odd = oddCount <= 128
                ? stackalloc byte[oddCount]
                : (oddPool = ArrayPool<byte>.Shared.Rent(oddCount)).AsSpan(0, oddCount);
            for (int i = 0; i < effectiveLen; i++)
            {
                if ((i & 1) == 0)
                    even[i >> 1] = effective[i];
                else
                    odd[i >> 1] = effective[i];
            }

            uint crc0 = ComputeCrc32(even);
            uint crc1 = ComputeCrc32(odd);

            byte[] key = new byte[7];
            BinaryPrimitives.WriteUInt32LittleEndian(key.AsSpan(0, 4), crc0);
            Span<byte> tmp = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(tmp, crc1);
            key[4] = tmp[0];
            key[5] = tmp[1];
            key[6] = tmp[2];
            return key;
        }
        finally
        {
            if (oddPool != null) ArrayPool<byte>.Shared.Return(oddPool);
            if (evenPool != null) ArrayPool<byte>.Shared.Return(evenPool);
            if (effectivePool != null) ArrayPool<byte>.Shared.Return(effectivePool);
        }
    }

    public static void KeyConvV8(Span<byte> data, ReadOnlySpan<byte> key7, long position)
    {
        if (key7.Length != 7 || data.Length == 0)
            return;
        int pos = (int)(position % 7);
        if (pos < 0)
            pos += 7;
        for (int i = 0; i < data.Length; i++)
        {
            data[i] ^= key7[pos];
            pos++;
            if (pos == 7)
                pos = 0;
        }
    }

    public static void KeyConvV6(Span<byte> data, ReadOnlySpan<byte> key12, long position)
    {
        if (key12.Length == 0 || data.Length == 0)
            return;
        int len = key12.Length;
        int pos = (int)(position % len);
        if (pos < 0)
            pos += len;
        for (int i = 0; i < data.Length; i++)
        {
            data[i] ^= key12[pos];
            pos++;
            if (pos == len)
                pos = 0;
        }
    }

    public static uint ComputeCrc32(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFFu;
        for (int i = 0; i < data.Length; i++)
        {
            crc = (crc >> 8) ^ Crc32Table[(crc ^ data[i]) & 0xFF];
        }
        return crc ^ 0xFFFFFFFFu;
    }

    private static ulong ReadBitsMsb(ReadOnlySpan<byte> src, ref int bitPos, int count)
    {
        if (count < 0 || bitPos < 0 || (long)bitPos + count > (long)src.Length * 8L)
            throw new InvalidDataException("Huffman header bitstream truncated.");

        ulong val = 0;
        for (int i = 0; i < count; i++)
        {
            int byteIdx = bitPos >> 3;
            int bitIdx = 7 - (bitPos & 7);
            int bit = (src[byteIdx] >> bitIdx) & 1;
            val = (val << 1) | (uint)bit;
            bitPos++;
        }
        return val;
    }

    public static byte[] HuffmanDecode(ReadOnlySpan<byte> src)
    {
        byte[]? rented = HuffmanDecodePooled(src, (ulong)MaxEntryBytes, long.MaxValue, out int length);
        if (rented == null || length == 0)
            return Array.Empty<byte>();
        try
        {
            byte[] exact = new byte[length];
            Buffer.BlockCopy(rented, 0, exact, 0, length);
            return exact;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static byte[]? HuffmanDecodePooled(
        ReadOnlySpan<byte> src,
        ulong maxOutputBytes,
        long maxDecodeSteps,
        out int length)
    {
        if (!TryParseHuffmanHeaderAndBuildTree(
            src,
            maxOutputBytes,
            out int origSize,
            out int bodyByteOffset,
            stackalloc int[511],
            stackalloc int[511],
            out Span<int> child0,
            out Span<int> child1))
        {
            length = 0;
            return null;
        }

        byte[] output = ArrayPool<byte>.Shared.Rent(origSize);
        try
        {
            DecodeHuffmanBody(src, bodyByteOffset, output.AsSpan(0, origSize), child0, child1, maxDecodeSteps);
            length = origSize;
            return output;
        }
        catch
        {
            ArrayPool<byte>.Shared.Return(output);
            throw;
        }
    }

    private static int HuffmanDecodeInto(
        ReadOnlySpan<byte> src,
        ulong maxOutputBytes,
        long maxDecodeSteps,
        Span<byte> destination)
    {
        if (!TryParseHuffmanHeaderAndBuildTree(
            src,
            maxOutputBytes,
            out int origSize,
            out int bodyByteOffset,
            stackalloc int[511],
            stackalloc int[511],
            out Span<int> child0,
            out Span<int> child1))
        {
            return 0;
        }

        if (origSize > destination.Length)
            throw new InvalidDataException($"Huffman output size ({origSize}) exceeds destination ({destination.Length}).");

        DecodeHuffmanBody(src, bodyByteOffset, destination.Slice(0, origSize), child0, child1, maxDecodeSteps);
        return origSize;
    }

    private static bool TryParseHuffmanHeaderAndBuildTree(
        ReadOnlySpan<byte> src,
        ulong maxOutputBytes,
        out int origSizeOut,
        out int bodyByteOffset,
        Span<int> child0Buf,
        Span<int> child1Buf,
        out Span<int> child0,
        out Span<int> child1)
    {
        if (src.Length < 4)
            throw new InvalidDataException("Huffman stream is too short.");

        int bitPos = 0;
        int origBits = (int)ReadBitsMsb(src, ref bitPos, 6) + 1;
        if (origBits > 32)
            throw new InvalidDataException($"Invalid Huffman original size bit width: {origBits}.");
        ulong origSize = ReadBitsMsb(src, ref bitPos, origBits);
        if (origSize > maxOutputBytes || origSize > (ulong)MaxEntryBytes)
            throw new InvalidDataException($"Huffman output size exceeds limit: {origSize}.");

        int pressBits = (int)ReadBitsMsb(src, ref bitPos, 6) + 1;
        if (pressBits > 32)
            throw new InvalidDataException($"Invalid Huffman compressed size bit width: {pressBits}.");
        _ = ReadBitsMsb(src, ref bitPos, pressBits);

        Span<ushort> weights = stackalloc ushort[256];
        for (int i = 0; i < 256; i++)
        {
            int bitNum = ((int)ReadBitsMsb(src, ref bitPos, 3) + 1) * 2;
            int minus = (int)ReadBitsMsb(src, ref bitPos, 1);
            ushort saveData = (ushort)ReadBitsMsb(src, ref bitPos, bitNum);
            if (i == 0)
            {
                weights[0] = saveData;
            }
            else
            {
                weights[i] = minus != 0
                    ? unchecked((ushort)(weights[i - 1] - saveData))
                    : unchecked((ushort)(weights[i - 1] + saveData));
            }
        }

        bodyByteOffset = (bitPos + 7) >> 3;
        if (bodyByteOffset > src.Length)
            throw new InvalidDataException("Huffman header exceeds input length.");
        if (origSize == 0)
        {
            origSizeOut = 0;
            child0 = default;
            child1 = default;
            return false;
        }

        long availableBodyBits = ((long)src.Length - bodyByteOffset) * 8L;
        if (origSize > (ulong)availableBodyBits)
            throw new InvalidDataException("Huffman bitstream truncated before declared output size.");

        // Build exact DXLib 511-node Huffman tree (0..255 leaves, 256..510 internal, root = 510) on the stack.
        Span<ulong> nodeWeight = stackalloc ulong[511];
        Span<int> parent = stackalloc int[511];
        parent.Fill(-1);
        child0Buf.Clear();
        child1Buf.Clear();

        for (int i = 0; i < 256; i++)
            nodeWeight[i] = weights[i];

        int nodeNum = 256;
        while (nodeNum < 511)
        {
            int min1 = -1;
            int min2 = -1;
            ulong w1 = 0;
            ulong w2 = 0;
            for (int j = 0; j < nodeNum; j++)
            {
                if (parent[j] != -1)
                    continue;
                ulong wj = nodeWeight[j];
                if (min1 == -1 || w1 > wj)
                {
                    min2 = min1;
                    w2 = w1;
                    min1 = j;
                    w1 = wj;
                }
                else if (min2 == -1 || w2 > wj)
                {
                    min2 = j;
                    w2 = wj;
                }
            }

            if (min1 == -1 || min2 == -1)
                throw new InvalidDataException("Failed to construct Huffman tree.");

            child0Buf[nodeNum] = min1;
            child1Buf[nodeNum] = min2;
            nodeWeight[nodeNum] = w1 + w2;
            parent[min1] = nodeNum;
            parent[min2] = nodeNum;
            nodeNum++;
        }

        origSizeOut = (int)origSize;
        child0 = child0Buf;
        child1 = child1Buf;
        return true;
    }

    private static void DecodeHuffmanBody(
        ReadOnlySpan<byte> src,
        int bodyByteOffset,
        Span<byte> output,
        ReadOnlySpan<int> child0,
        ReadOnlySpan<int> child1,
        long maxDecodeSteps)
    {
        int bp = bodyByteOffset;
        int bitCount = 0;
        int curByte = 0;
        long totalBitSteps = 0;
        int srcLen = src.Length;

        for (int o = 0; o < output.Length; o++)
        {
            int node = 510;
            int treeDepth = 0;
            while (node > 255)
            {
                if (++treeDepth > 256)
                    throw new InvalidDataException("Huffman tree traversal depth exceeded.");
                if (++totalBitSteps > maxDecodeSteps)
                    throw new InvalidDataException("Huffman decode step budget exceeded.");
                if (bitCount == 0)
                {
                    if (bp >= srcLen)
                        throw new InvalidDataException("Huffman bitstream truncated.");
                    curByte = src[bp++];
                    bitCount = 8;
                }
                int bit = curByte & 1;
                curByte >>= 1;
                bitCount--;
                node = bit == 0 ? child0[node] : child1[node];
            }
            output[o] = (byte)node;
        }
    }

    public static byte[] LzDecode(ReadOnlySpan<byte> src)
    {
        if (src.Length < 9)
            throw new InvalidDataException("DXArchive LZ block is shorter than 9-byte header.");
        uint destSize = BinaryPrimitives.ReadUInt32LittleEndian(src.Slice(0, 4));
        if (destSize > (uint)MaxEntryBytes)
            throw new InvalidDataException($"DXArchive LZ output size exceeds limit: {destSize}.");
        byte[] output = new byte[destSize];
        int written = LzDecodeInto(src, output);
        if (written != output.Length)
            throw new InvalidDataException($"DXArchive LZ output length mismatch: got {written}, expected {output.Length}.");
        return output;
    }

    private static int LzDecodeInto(ReadOnlySpan<byte> src, Span<byte> output)
    {
        if (src.Length < 9)
            throw new InvalidDataException("DXArchive LZ block is shorter than 9-byte header.");

        uint destSize = BinaryPrimitives.ReadUInt32LittleEndian(src.Slice(0, 4));
        uint srcSizeTotal = BinaryPrimitives.ReadUInt32LittleEndian(src.Slice(4, 4));
        if (destSize > (uint)MaxEntryBytes)
            throw new InvalidDataException($"DXArchive LZ output size exceeds limit: {destSize}.");
        if (destSize > (uint)output.Length)
            throw new InvalidDataException($"DXArchive LZ output size ({destSize}) exceeds destination ({output.Length}).");
        if (srcSizeTotal < 9 || srcSizeTotal > (uint)src.Length)
            throw new InvalidDataException($"DXArchive LZ compressed size out of bounds: {srcSizeTotal} (available {src.Length}).");

        int destLen = (int)destSize;
        byte keycode = src[8];
        int sp = 9;
        int srcRem = (int)(srcSizeTotal - 9);
        int op = 0;

        while (srcRem > 0)
        {
            if (sp >= src.Length)
                throw new InvalidDataException("DXArchive LZ unexpected end of stream.");

            byte b = src[sp];
            if (b != keycode)
            {
                if (op >= destLen)
                    throw new InvalidDataException("DXArchive LZ literal overflow.");
                output[op++] = b;
                sp++;
                srcRem--;
                continue;
            }

            if (srcRem < 2 || sp + 1 >= src.Length)
                throw new InvalidDataException("DXArchive LZ truncated escape sequence.");

            byte next = src[sp + 1];
            if (next == keycode)
            {
                if (op >= destLen)
                    throw new InvalidDataException("DXArchive LZ escaped literal overflow.");
                output[op++] = keycode;
                sp += 2;
                srcRem -= 2;
                continue;
            }

            int code = next;
            if (code > keycode)
                code--;
            sp += 2;
            srcRem -= 2;

            int conbo = code >> 3;
            if ((code & 4) != 0)
            {
                if (srcRem < 1 || sp >= src.Length)
                    throw new InvalidDataException("DXArchive LZ truncated extended length.");
                conbo |= src[sp] << 5;
                sp++;
                srcRem--;
            }
            conbo += 4;

            int indexSize = code & 3;
            int index;
            switch (indexSize)
            {
                case 0:
                    if (srcRem < 1 || sp >= src.Length)
                        throw new InvalidDataException("DXArchive LZ truncated 1-byte distance.");
                    index = src[sp];
                    sp += 1;
                    srcRem -= 1;
                    break;
                case 1:
                    if (srcRem < 2 || sp + 1 >= src.Length)
                        throw new InvalidDataException("DXArchive LZ truncated 2-byte distance.");
                    index = src[sp] | (src[sp + 1] << 8);
                    sp += 2;
                    srcRem -= 2;
                    break;
                case 2:
                    if (srcRem < 3 || sp + 2 >= src.Length)
                        throw new InvalidDataException("DXArchive LZ truncated 3-byte distance.");
                    index = src[sp] | (src[sp + 1] << 8) | (src[sp + 2] << 16);
                    sp += 3;
                    srcRem -= 3;
                    break;
                default:
                    throw new InvalidDataException("DXArchive LZ invalid distance size code 3.");
            }

            index += 1;
            if (index <= 0 || index > op || op + conbo > destLen)
                throw new InvalidDataException($"DXArchive LZ back-reference out of bounds (op={op}, index={index}, len={conbo}, dest={destLen}).");

            // Byte-by-byte copy preserves self-overlapping run-length references (conbo > index).
            for (int k = 0; k < conbo; k++)
            {
                output[op] = output[op - index];
                op++;
            }
        }

        if (op != destLen)
            throw new InvalidDataException($"DXArchive LZ output length mismatch: got {op}, expected {destLen}.");

        return op;
    }

    private void ParseHeaderAndDirectory()
    {
        if (_stream.Length < 24)
            throw new InvalidDataException("DXArchive file is too short.");

        Span<byte> headPeek = stackalloc byte[4];
        _stream.Seek(0, SeekOrigin.Begin);
        _stream.ReadExactly(headPeek);
        ushort magic = BinaryPrimitives.ReadUInt16LittleEndian(headPeek.Slice(0, 2));
        ushort version = BinaryPrimitives.ReadUInt16LittleEndian(headPeek.Slice(2, 2));
        if (magic != MagicDx)
            throw new InvalidDataException($"Invalid DXArchive magic: 0x{magic:X4}.");

        Version = version;
        try
        {
            if (version == 8)
                ParseV8();
            else if (version == 6 || version == 7)
                ParseV6OrV7();
            else
                throw new InvalidDataException($"Unsupported DXArchive version: {version}.");
        }
        catch (OverflowException ex)
        {
            throw new InvalidDataException("DXArchive header offset or size overflow.", ex);
        }
    }

    private void ParseV8()
    {
        if (_stream.Length < 64)
            throw new InvalidDataException("DXArchive v8 header truncated.");

        byte[] hdr = new byte[64];
        _stream.Seek(0, SeekOrigin.Begin);
        _stream.ReadExactly(hdr);

        uint headSize = BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(4, 4));
        ulong dataStart = BinaryPrimitives.ReadUInt64LittleEndian(hdr.AsSpan(8, 8));
        ulong nameTabStart = BinaryPrimitives.ReadUInt64LittleEndian(hdr.AsSpan(16, 8));
        ulong fileTabRel = BinaryPrimitives.ReadUInt64LittleEndian(hdr.AsSpan(24, 8));
        ulong dirTabRel = BinaryPrimitives.ReadUInt64LittleEndian(hdr.AsSpan(32, 8));
        uint charCodeFormat = BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(40, 4));
        uint flags = BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(44, 4));
        byte huffmanKb = hdr[48];

        if (headSize == 0 || headSize > (uint)MaxEntryBytes)
            throw new InvalidDataException($"DXArchive v8 HeadSize invalid: {headSize}.");
        if (nameTabStart >= (ulong)_stream.Length)
            throw new InvalidDataException($"DXArchive v8 FileNameTableStartAddress out of bounds: {nameTabStart}.");
        if (fileTabRel > headSize || dirTabRel > headSize)
            throw new InvalidDataException("DXArchive v8 table offsets exceed HeadSize.");

        _dataStartAddress = dataStart;
        CharCodeFormat = charCodeFormat;
        Flags = flags;
        HuffmanEncodeKB = huffmanKb;
        IsEncrypted = (flags & FlagNoKey) == 0;
        bool headCompressed = (flags & FlagNoHeadPress) == 0;

        long rawHeadLen = _stream.Length - (long)nameTabStart;
        if (rawHeadLen <= 0 || rawHeadLen > MaxEntryBytes)
            throw new InvalidDataException($"DXArchive v8 head region length invalid: {rawHeadLen}.");

        // Must read all bytes from FileNameTableStartAddress through EOF so small archives never truncate Huffman streams.
        byte[] rawHead = ArrayPool<byte>.Shared.Rent((int)rawHeadLen);
        byte[] working = ArrayPool<byte>.Shared.Rent((int)rawHeadLen);
        try
        {
            _stream.Seek((long)nameTabStart, SeekOrigin.Begin);
            _stream.ReadExactly(rawHead.AsSpan(0, (int)rawHeadLen));

            byte[][] keyCandidates = SelectV8KeyCandidates(CryptVersion, IsEncrypted);
            Exception? lastErr = null;
            const int maxKeyAttempts = 8;
            int attempt = 0;

            foreach (byte[] candidateKeyStr in keyCandidates)
            {
                if (++attempt > maxKeyAttempts)
                    break;

                byte[]? huffPooled = null;
                byte[]? headPooled = null;
                try
                {
                    byte[] candidateGlobalKey = IsEncrypted ? KeyCreateV8(candidateKeyStr) : Array.Empty<byte>();
                    Span<byte> workSpan = working.AsSpan(0, (int)rawHeadLen);
                    rawHead.AsSpan(0, (int)rawHeadLen).CopyTo(workSpan);

                    if (IsEncrypted)
                        KeyConvV8(workSpan, candidateGlobalKey, 0);

                    byte[] headArr;
                    int headLen;
                    if (headCompressed)
                    {
                        ulong maxHuffOut = Math.Min((ulong)MaxEntryBytes, (ulong)headSize * 2UL + 65536UL);
                        long maxHuffSteps = Math.Min((long)rawHeadLen * 8L, Math.Max(4096L, (long)maxHuffOut * 16L));
                        huffPooled = HuffmanDecodePooled(workSpan, maxHuffOut, maxHuffSteps, out int huffLen);
                        if (huffPooled == null || huffLen < 9)
                            throw new InvalidDataException("DXArchive v8 compressed header is too short.");
                        ReadOnlySpan<byte> huffSpan = huffPooled.AsSpan(0, huffLen);
                        uint lzDestSize = BinaryPrimitives.ReadUInt32LittleEndian(huffSpan.Slice(0, 4));
                        if (lzDestSize != headSize)
                            throw new InvalidDataException($"DXArchive v8 LZ header size mismatch: got {lzDestSize}, expected {headSize}.");
                        headPooled = ArrayPool<byte>.Shared.Rent((int)headSize);
                        headLen = LzDecodeInto(huffSpan, headPooled.AsSpan(0, (int)headSize));
                        headArr = headPooled;
                    }
                    else
                    {
                        headArr = working;
                        headLen = (int)rawHeadLen;
                    }

                    if (headLen != (int)headSize)
                        throw new InvalidDataException($"DXArchive v8 decompressed head size mismatch: got {headLen}, expected {headSize}.");

                    var entries = new List<WolfArchiveEntry>();
                    long totalNameBytes = 0;
                    int dirStepBudget = MaxEntries * 2;
                    WalkDirectoryV8(
                        headArr,
                        headLen,
                        fileTabOffset: checked((int)fileTabRel),
                        dirTabOffset: checked((int)dirTabRel),
                        dirRelOffset: 0,
                        dirPrefix: "",
                        ancestorsBottomUp: Array.Empty<byte[]>(),
                        visitedDirs: new HashSet<ulong>(),
                        depth: 0,
                        entries: entries,
                        totalNameBytes: ref totalNameBytes,
                        stepBudget: ref dirStepBudget);

                    _keyString = candidateKeyStr;
                    _globalKey = candidateGlobalKey;
                    _entries.Clear();
                    _entriesByPath.Clear();
                    foreach (WolfArchiveEntry e in entries)
                    {
                        if (_entriesByPath.TryAdd(e.RelativePath, e))
                            _entries.Add(e);
                    }
                    return;
                }
                catch (Exception ex) when (ex is InvalidDataException or ArgumentOutOfRangeException or OverflowException)
                {
                    lastErr = ex;
                }
                finally
                {
                    if (headPooled != null) ArrayPool<byte>.Shared.Return(headPooled);
                    if (huffPooled != null) ArrayPool<byte>.Shared.Return(huffPooled);
                }
            }

            throw new InvalidDataException($"Failed to parse DXArchive v8 (cryptVersion=0x{CryptVersion:X}): {lastErr?.Message}", lastErr);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(working);
            ArrayPool<byte>.Shared.Return(rawHead);
        }
    }

    private void ParseV6OrV7()
    {
        const int headerLen = 28;
        if (_stream.Length < headerLen)
            throw new InvalidDataException($"DXArchive v{Version} header truncated.");

        byte[] hdr = new byte[headerLen];
        _stream.Seek(0, SeekOrigin.Begin);
        _stream.ReadExactly(hdr);

        uint headSize = BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(4, 4));
        uint dataStart = BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(8, 4));
        uint nameTabStart = BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(12, 4));
        uint fileTabRel = BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(16, 4));
        uint dirTabRel = BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(20, 4));
        uint codePage = BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(24, 4));

        if (headSize == 0 || headSize > (uint)MaxEntryBytes)
            throw new InvalidDataException($"DXArchive v{Version} HeadSize invalid: {headSize}.");
        if (nameTabStart >= (ulong)_stream.Length)
            throw new InvalidDataException($"DXArchive v{Version} NameTable offset out of bounds.");

        _dataStartAddress = dataStart;
        CharCodeFormat = codePage == 0 ? 932u : codePage;
        Flags = 0;
        HuffmanEncodeKB = 0xFF;

        long rawHeadLen = Math.Min((long)headSize, _stream.Length - nameTabStart);
        if (rawHeadLen < headSize)
            throw new InvalidDataException($"DXArchive v{Version} head region truncated.");

        int headIntLen = checked((int)headSize);
        byte[] rawHead = ArrayPool<byte>.Shared.Rent(headIntLen);
        byte[] working = ArrayPool<byte>.Shared.Rent(headIntLen);
        try
        {
            _stream.Seek(nameTabStart, SeekOrigin.Begin);
            _stream.ReadExactly(rawHead.AsSpan(0, headIntLen));

            byte[][] candidates = { Array.Empty<byte>(), KeyV220, KeyV2225, KeyV210, KeyV201 };
            Exception? lastErr = null;
            foreach (byte[] key in candidates)
            {
                try
                {
                    Span<byte> workSpan = working.AsSpan(0, headIntLen);
                    rawHead.AsSpan(0, headIntLen).CopyTo(workSpan);
                    bool encrypted = key.Length > 0;
                    if (encrypted)
                        KeyConvV6(workSpan, key, 0);

                    var entries = new List<WolfArchiveEntry>();
                    long totalNameBytes = 0;
                    int dirStepBudget = MaxEntries * 2;
                    WalkDirectoryV6(
                        working,
                        headIntLen,
                        fileTabOffset: checked((int)fileTabRel),
                        dirTabOffset: checked((int)dirTabRel),
                        dirRelOffset: 0,
                        dirPrefix: "",
                        visitedDirs: new HashSet<ulong>(),
                        depth: 0,
                        entries: entries,
                        totalNameBytes: ref totalNameBytes,
                        stepBudget: ref dirStepBudget);

                    IsEncrypted = encrypted;
                    _keyString = key;
                    _globalKey = key;
                    _entries.Clear();
                    _entriesByPath.Clear();
                    foreach (WolfArchiveEntry e in entries)
                    {
                        if (_entriesByPath.TryAdd(e.RelativePath, e))
                            _entries.Add(e);
                    }
                    return;
                }
                catch (Exception ex) when (ex is InvalidDataException or ArgumentOutOfRangeException or OverflowException)
                {
                    lastErr = ex;
                }
            }

            throw new InvalidDataException($"Failed to parse DXArchive v{Version}: {lastErr?.Message}", lastErr);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(working);
            ArrayPool<byte>.Shared.Return(rawHead);
        }
    }

    private void WalkDirectoryV8(
        byte[] head,
        int headLen,
        int fileTabOffset,
        int dirTabOffset,
        ulong dirRelOffset,
        string dirPrefix,
        byte[][] ancestorsBottomUp,
        HashSet<ulong> visitedDirs,
        int depth,
        List<WolfArchiveEntry> entries,
        ref long totalNameBytes,
        ref int stepBudget)
    {
        if (depth > 64)
            throw new InvalidDataException("DXArchive directory nesting exceeds 64 levels.");
        if (--stepBudget < 0)
            throw new InvalidDataException("DXArchive directory traversal step budget exceeded.");
        if (!visitedDirs.Add(dirRelOffset))
            throw new InvalidDataException("DXArchive cyclic directory detected.");

        ReadOnlySpan<byte> headSpan = head.AsSpan(0, headLen);
        int dirPos = checked(dirTabOffset + checked((int)dirRelOffset));
        if (dirPos < dirTabOffset || dirPos + 32 > headLen)
            throw new InvalidDataException($"DXArchive v8 directory out of bounds: {dirPos}.");

        ulong fileHeadNum = BinaryPrimitives.ReadUInt64LittleEndian(headSpan.Slice(dirPos + 16, 8));
        ulong fileHeadAddr = BinaryPrimitives.ReadUInt64LittleEndian(headSpan.Slice(dirPos + 24, 8));
        if (fileHeadNum > (ulong)MaxEntries)
            throw new InvalidDataException($"DXArchive v8 directory entry count exceeds limit: {fileHeadNum}.");
        if (dirTabOffset >= fileTabOffset && fileHeadNum > (ulong)((dirTabOffset - fileTabOffset) / 72))
            throw new InvalidDataException($"DXArchive v8 directory entry count exceeds file table capacity: {fileHeadNum}.");

        for (ulong i = 0; i < fileHeadNum; i++)
        {
            if (--stepBudget < 0)
                throw new InvalidDataException("DXArchive directory traversal step budget exceeded.");
            if (entries.Count >= MaxEntries)
                throw new InvalidDataException($"DXArchive total entries exceed limit ({MaxEntries}).");

            int fhPos = checked(fileTabOffset + checked((int)fileHeadAddr) + checked((int)(i * 72)));
            if (fhPos < fileTabOffset || fhPos + 72 > dirTabOffset)
                throw new InvalidDataException($"DXArchive v8 FILEHEAD out of bounds: {fhPos}.");

            ulong nameAddr = BinaryPrimitives.ReadUInt64LittleEndian(head.AsSpan(fhPos + 0, 8));
            ulong attrs = BinaryPrimitives.ReadUInt64LittleEndian(head.AsSpan(fhPos + 8, 8));
            ulong dataAddr = BinaryPrimitives.ReadUInt64LittleEndian(head.AsSpan(fhPos + 40, 8));
            ulong dataSize = BinaryPrimitives.ReadUInt64LittleEndian(head.AsSpan(fhPos + 48, 8));
            ulong pressSize = BinaryPrimitives.ReadUInt64LittleEndian(head.AsSpan(fhPos + 56, 8));
            ulong huffPressSize = BinaryPrimitives.ReadUInt64LittleEndian(head.AsSpan(fhPos + 64, 8));

            (string origName, byte[] upperBytes) = ReadAndVerifyName(head, checked((int)nameAddr), fileTabOffset);
            if (!IsSafeArchiveSegment(origName))
                throw new InvalidDataException($"DXArchive entry segment invalid: '{origName}'.");
            string fullRel = string.IsNullOrEmpty(dirPrefix) ? origName : $"{dirPrefix}/{origName}";
            if (fullRel.Length > MaxNameBytes)
                throw new InvalidDataException($"DXArchive entry relative path exceeds MaxNameBytes ({fullRel.Length} > {MaxNameBytes}).");
            totalNameBytes += origName.Length * 2L + upperBytes.Length + fullRel.Length * 2L;
            if (totalNameBytes > MaxTotalNameBytes)
                throw new InvalidDataException($"DXArchive total filename bytes exceed MaxTotalNameBytes ({totalNameBytes} > {MaxTotalNameBytes}).");

            if ((attrs & 0x10UL) != 0)
            {
                byte[][] childAncestors = new byte[ancestorsBottomUp.Length + 1][];
                childAncestors[0] = upperBytes;
                Array.Copy(ancestorsBottomUp, 0, childAncestors, 1, ancestorsBottomUp.Length);
                WalkDirectoryV8(head, headLen, fileTabOffset, dirTabOffset, dataAddr, fullRel, childAncestors, visitedDirs, depth + 1, entries, ref totalNameBytes, ref stepBudget);
            }
            else
            {
                entries.Add(new WolfArchiveEntry
                {
                    RelativePath = fullRel,
                    FileName = origName,
                    UpperNameBytes = upperBytes,
                    AncestorUpperNameBytes = ancestorsBottomUp,
                    DataAddress = dataAddr,
                    DataSize = dataSize,
                    PressDataSize = pressSize,
                    HuffPressDataSize = huffPressSize,
                });
            }
        }
    }

    private void WalkDirectoryV6(
        byte[] head,
        int headLen,
        int fileTabOffset,
        int dirTabOffset,
        ulong dirRelOffset,
        string dirPrefix,
        HashSet<ulong> visitedDirs,
        int depth,
        List<WolfArchiveEntry> entries,
        ref long totalNameBytes,
        ref int stepBudget)
    {
        if (depth > 64)
            throw new InvalidDataException("DXArchive directory nesting exceeds 64 levels.");
        if (--stepBudget < 0)
            throw new InvalidDataException("DXArchive directory traversal step budget exceeded.");
        if (!visitedDirs.Add(dirRelOffset))
            throw new InvalidDataException("DXArchive cyclic directory detected.");

        ReadOnlySpan<byte> headSpan = head.AsSpan(0, headLen);
        int dirPos = checked(dirTabOffset + checked((int)dirRelOffset));
        if (dirPos < dirTabOffset || dirPos + 16 > headLen)
            throw new InvalidDataException($"DXArchive v{Version} directory out of bounds.");

        uint fileHeadNum = BinaryPrimitives.ReadUInt32LittleEndian(headSpan.Slice(dirPos + 8, 4));
        uint fileHeadAddr = BinaryPrimitives.ReadUInt32LittleEndian(headSpan.Slice(dirPos + 12, 4));
        if (fileHeadNum > (uint)MaxEntries || fileHeadNum > (uint)(MaxEntries - entries.Count))
            throw new InvalidDataException($"DXArchive v{Version} entry count exceeds limit.");
        int fileTableStart = checked(fileTabOffset + checked((int)fileHeadAddr));
        if (fileTableStart < fileTabOffset || fileTableStart > dirTabOffset
            || (long)fileHeadNum * 44L > dirTabOffset - fileTableStart)
            throw new InvalidDataException($"DXArchive v{Version} FILEHEAD table out of bounds.");

        for (uint i = 0; i < fileHeadNum; i++)
        {
            if (--stepBudget < 0)
                throw new InvalidDataException("DXArchive directory traversal step budget exceeded.");
            if (entries.Count >= MaxEntries)
                throw new InvalidDataException($"DXArchive total entries exceed limit ({MaxEntries}).");

            int fhPos = checked(fileTabOffset + checked((int)fileHeadAddr) + checked((int)(i * 44)));
            if (fhPos < fileTabOffset || fhPos + 44 > dirTabOffset)
                throw new InvalidDataException($"DXArchive v{Version} FILEHEAD out of bounds.");

            uint nameAddr = BinaryPrimitives.ReadUInt32LittleEndian(headSpan.Slice(fhPos + 0, 4));
            uint attrs = BinaryPrimitives.ReadUInt32LittleEndian(headSpan.Slice(fhPos + 4, 4));
            uint dataAddr = BinaryPrimitives.ReadUInt32LittleEndian(headSpan.Slice(fhPos + 32, 4));
            uint dataSize = BinaryPrimitives.ReadUInt32LittleEndian(headSpan.Slice(fhPos + 36, 4));
            uint pressSize = BinaryPrimitives.ReadUInt32LittleEndian(headSpan.Slice(fhPos + 40, 4));

            (string origName, byte[] upperBytes) = ReadAndVerifyName(head, checked((int)nameAddr), fileTabOffset);
            if (!IsSafeArchiveSegment(origName))
                throw new InvalidDataException($"DXArchive entry segment invalid: '{origName}'.");
            string fullRel = string.IsNullOrEmpty(dirPrefix) ? origName : $"{dirPrefix}/{origName}";
            if (fullRel.Length > MaxNameBytes)
                throw new InvalidDataException($"DXArchive entry relative path exceeds MaxNameBytes ({fullRel.Length} > {MaxNameBytes}).");
            totalNameBytes += origName.Length * 2L + upperBytes.Length + fullRel.Length * 2L;
            if (totalNameBytes > MaxTotalNameBytes)
                throw new InvalidDataException($"DXArchive total filename bytes exceed MaxTotalNameBytes ({totalNameBytes} > {MaxTotalNameBytes}).");

            if ((attrs & 0x10U) != 0)
            {
                WalkDirectoryV6(head, headLen, fileTabOffset, dirTabOffset, dataAddr, fullRel, visitedDirs, depth + 1, entries, ref totalNameBytes, ref stepBudget);
            }
            else
            {
                entries.Add(new WolfArchiveEntry
                {
                    RelativePath = fullRel,
                    FileName = origName,
                    UpperNameBytes = upperBytes,
                    AncestorUpperNameBytes = Array.Empty<byte[]>(),
                    DataAddress = dataAddr,
                    DataSize = dataSize,
                    PressDataSize = pressSize == NoCompress32 ? NoCompress : pressSize,
                    HuffPressDataSize = NoCompress,
                });
            }
        }
    }

    private (string OrigName, byte[] UpperNameBytes) ReadAndVerifyName(byte[] head, int nameAddr, int nameTableEnd)
    {
        if (nameAddr < 0 || nameAddr + 4 > nameTableEnd)
            throw new InvalidDataException($"DXArchive name address out of bounds: {nameAddr}.");

        ushort pack = BinaryPrimitives.ReadUInt16LittleEndian(head.AsSpan(nameAddr, 2));
        ushort expectedParity = BinaryPrimitives.ReadUInt16LittleEndian(head.AsSpan(nameAddr + 2, 2));
        int blockBytes = pack * 4;
        if (blockBytes > MaxNameBytes)
            throw new InvalidDataException($"DXArchive name entry blockBytes exceeds MaxNameBytes ({blockBytes} > {MaxNameBytes}) at {nameAddr}.");
        int upperStart = nameAddr + 4;
        int origStart = upperStart + blockBytes;
        if (pack == 0 || origStart > nameTableEnd)
            throw new InvalidDataException($"DXArchive name entry pack invalid at {nameAddr} (pack={pack}).");

        // Compute parity over uppercase bytes before NUL terminator (per DXArchive AddFileNameData).
        int upperLen = 0;
        ushort parity = 0;
        if (CharCodeFormat == 1200)
        {
            while (upperLen + 1 < blockBytes && (head[upperStart + upperLen] != 0 || head[upperStart + upperLen + 1] != 0))
            {
                parity = unchecked((ushort)(parity + head[upperStart + upperLen] + head[upperStart + upperLen + 1]));
                upperLen += 2;
            }
        }
        else
        {
            while (upperLen < blockBytes && head[upperStart + upperLen] != 0)
            {
                parity = unchecked((ushort)(parity + head[upperStart + upperLen]));
                upperLen++;
            }
        }

        if (parity != expectedParity)
            throw new InvalidDataException($"DXArchive filename parity mismatch at {nameAddr}: got 0x{parity:X4}, expected 0x{expectedParity:X4}.");

        byte[] upperBytes = new byte[upperLen];
        Buffer.BlockCopy(head, upperStart, upperBytes, 0, upperLen);

        int origEnd = Math.Min(nameTableEnd, origStart + MaxNameBytes);
        int origLen = 0;
        bool foundNul = false;
        if (CharCodeFormat == 1200)
        {
            while (origStart + origLen + 1 < origEnd)
            {
                if (head[origStart + origLen] == 0 && head[origStart + origLen + 1] == 0)
                {
                    foundNul = true;
                    break;
                }
                origLen += 2;
            }
            if (!foundNul && (origEnd < nameTableEnd || origLen + 1 >= MaxNameBytes))
                throw new InvalidDataException($"DXArchive original filename exceeds MaxNameBytes ({MaxNameBytes}) without NUL terminator at {nameAddr}.");
        }
        else
        {
            while (origStart + origLen < origEnd)
            {
                if (head[origStart + origLen] == 0)
                {
                    foundNul = true;
                    break;
                }
                origLen++;
            }
            if (!foundNul && (origEnd < nameTableEnd || origLen >= MaxNameBytes))
                throw new InvalidDataException($"DXArchive original filename exceeds MaxNameBytes ({MaxNameBytes}) without NUL terminator at {nameAddr}.");
        }

        string origName = DecodeNameBytes(head.AsSpan(origStart, origLen), CharCodeFormat);
        return (origName, upperBytes);
    }

    private byte[] ReadEntryV8Locked(WolfArchiveEntry entry)
    {
        byte[] result = new byte[checked((int)entry.DataSize)];
        if (!ReadEntryV8IntoLocked(entry, result))
            throw new InvalidDataException($"Entry '{entry.RelativePath}' decode failed.");
        return result;
    }

    private bool ReadEntryV8IntoLocked(WolfArchiveEntry entry, Span<byte> destination)
    {
        int expectedLen = checked((int)entry.DataSize);
        if (destination.Length < expectedLen)
            throw new InvalidDataException($"Entry '{entry.RelativePath}' destination buffer too small.");
        Span<byte> outSpan = destination.Slice(0, expectedLen);

        byte[] perFileKey = IsEncrypted ? DerivePerFileKeyV8(entry) : Array.Empty<byte>();
        ulong rawOffset = checked(_dataStartAddress + entry.DataAddress);
        long dataOffset = checked((long)rawOffset);
        if (dataOffset < 0 || dataOffset > _stream.Length)
            throw new InvalidDataException($"Entry '{entry.RelativePath}' offset out of bounds.");
        long remaining = _stream.Length - dataOffset;

        bool hasLz = entry.PressDataSize != NoCompress;
        bool hasHuff = entry.HuffPressDataSize != NoCompress;
        int hBytes = HuffmanEncodeKB * 1024;
        int decodedLen;

        if (!hasLz && !hasHuff)
        {
            if (entry.DataSize > (ulong)remaining)
                throw new InvalidDataException($"Entry '{entry.RelativePath}' exceeds remaining archive bytes.");
            ReadExactInto(dataOffset, outSpan);
            if (IsEncrypted)
                KeyConvV8(outSpan, perFileKey, (long)entry.DataSize);
            decodedLen = expectedLen;
        }
        else if (hasLz && !hasHuff)
        {
            if (entry.PressDataSize > (ulong)MaxEntryBytes || entry.PressDataSize > (ulong)remaining)
                throw new InvalidDataException($"Entry '{entry.RelativePath}' compressed size out of bounds ({entry.PressDataSize} bytes).");
            int pressLen = checked((int)entry.PressDataSize);
            byte[] compressed = ArrayPool<byte>.Shared.Rent(pressLen);
            try
            {
                Span<byte> compSpan = compressed.AsSpan(0, pressLen);
                ReadExactInto(dataOffset, compSpan);
                if (IsEncrypted)
                    KeyConvV8(compSpan, perFileKey, (long)entry.DataSize);
                decodedLen = LzDecodeInto(compSpan, outSpan);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(compressed);
            }
        }
        else if (hasLz && hasHuff)
        {
            if (entry.HuffPressDataSize > (ulong)MaxEntryBytes || entry.HuffPressDataSize > (ulong)remaining)
                throw new InvalidDataException($"Entry '{entry.RelativePath}' Huffman size out of bounds ({entry.HuffPressDataSize} bytes).");
            if (entry.PressDataSize > (ulong)MaxEntryBytes)
                throw new InvalidDataException($"Entry '{entry.RelativePath}' compressed size exceeds maximum ({entry.PressDataSize} bytes).");
            int huffLen = checked((int)entry.HuffPressDataSize);
            byte[] huffIn = ArrayPool<byte>.Shared.Rent(huffLen);
            byte[]? huffOut = null;
            byte[]? lzIn = null;
            try
            {
                Span<byte> huffInSpan = huffIn.AsSpan(0, huffLen);
                ReadExactInto(dataOffset, huffInSpan);
                if (IsEncrypted)
                    KeyConvV8(huffInSpan, perFileKey, (long)entry.DataSize);
                bool splitC = HuffmanEncodeKB != 0xFF && entry.PressDataSize > (ulong)(hBytes * 2);
                ulong maxHuffOutC = splitC ? (ulong)(hBytes * 2) : Math.Min(entry.PressDataSize, (ulong)MaxEntryBytes);
                long maxHuffStepsC = Math.Max(65536L, (long)Math.Min(maxHuffOutC, (ulong)MaxEntryBytes) * 64L);
                huffOut = HuffmanDecodePooled(huffInSpan, maxHuffOutC, maxHuffStepsC, out int huffOutLen);
                ReadOnlySpan<byte> huffOutSpan = huffOut != null ? huffOut.AsSpan(0, huffOutLen) : ReadOnlySpan<byte>.Empty;

                if (splitC)
                {
                    int pressLen = checked((int)entry.PressDataSize);
                    int midLen = checked(pressLen - hBytes * 2);
                    long afterHuff = checked(dataOffset + huffLen);
                    if (midLen < 0 || afterHuff > _stream.Length || midLen > _stream.Length - afterHuff)
                        throw new InvalidDataException($"Entry '{entry.RelativePath}' compressed mid-span exceeds remaining archive bytes.");
                    if (huffOutSpan.Length < hBytes * 2)
                        throw new InvalidDataException($"Entry '{entry.RelativePath}' Huffman head/tail output too small.");

                    lzIn = ArrayPool<byte>.Shared.Rent(pressLen);
                    Span<byte> lzInSpan = lzIn.AsSpan(0, pressLen);
                    huffOutSpan.Slice(0, hBytes).CopyTo(lzInSpan);
                    Span<byte> midSpan = lzInSpan.Slice(hBytes, midLen);
                    ReadExactInto(afterHuff, midSpan);
                    if (IsEncrypted)
                        KeyConvV8(midSpan, perFileKey, (long)entry.DataSize + huffLen);
                    huffOutSpan.Slice(hBytes, hBytes).CopyTo(lzInSpan.Slice(pressLen - hBytes, hBytes));
                    decodedLen = LzDecodeInto(lzInSpan, outSpan);
                }
                else
                {
                    decodedLen = LzDecodeInto(huffOutSpan, outSpan);
                }
            }
            finally
            {
                if (lzIn != null) ArrayPool<byte>.Shared.Return(lzIn);
                if (huffOut != null) ArrayPool<byte>.Shared.Return(huffOut);
                ArrayPool<byte>.Shared.Return(huffIn);
            }
        }
        else
        {
            if (entry.HuffPressDataSize > (ulong)MaxEntryBytes || entry.HuffPressDataSize > (ulong)remaining)
                throw new InvalidDataException($"Entry '{entry.RelativePath}' Huffman size out of bounds ({entry.HuffPressDataSize} bytes).");
            int huffLen = checked((int)entry.HuffPressDataSize);
            byte[] huffIn = ArrayPool<byte>.Shared.Rent(huffLen);
            byte[]? huffOut = null;
            try
            {
                Span<byte> huffInSpan = huffIn.AsSpan(0, huffLen);
                ReadExactInto(dataOffset, huffInSpan);
                if (IsEncrypted)
                    KeyConvV8(huffInSpan, perFileKey, (long)entry.DataSize);
                bool splitD = HuffmanEncodeKB != 0xFF && entry.DataSize > (ulong)(hBytes * 2);
                ulong maxHuffOutD = splitD ? (ulong)(hBytes * 2) : Math.Min(entry.DataSize, (ulong)MaxEntryBytes);
                long maxHuffStepsD = Math.Max(65536L, (long)Math.Min(maxHuffOutD, (ulong)MaxEntryBytes) * 64L);

                if (splitD)
                {
                    huffOut = HuffmanDecodePooled(huffInSpan, maxHuffOutD, maxHuffStepsD, out int huffOutLen);
                    int outLen = expectedLen;
                    int midLen = checked(outLen - hBytes * 2);
                    long afterHuff = checked(dataOffset + huffLen);
                    if (midLen < 0 || afterHuff > _stream.Length || midLen > _stream.Length - afterHuff)
                        throw new InvalidDataException($"Entry '{entry.RelativePath}' mid-span exceeds remaining archive bytes.");
                    if (huffOut == null || huffOutLen < hBytes * 2)
                        throw new InvalidDataException($"Entry '{entry.RelativePath}' Huffman head/tail output too small.");

                    ReadOnlySpan<byte> huffOutSpan = huffOut.AsSpan(0, huffOutLen);
                    huffOutSpan.Slice(0, hBytes).CopyTo(outSpan);
                    Span<byte> midSpan = outSpan.Slice(hBytes, midLen);
                    ReadExactInto(afterHuff, midSpan);
                    if (IsEncrypted)
                        KeyConvV8(midSpan, perFileKey, (long)entry.DataSize + huffLen);
                    huffOutSpan.Slice(hBytes, hBytes).CopyTo(outSpan.Slice(outLen - hBytes, hBytes));
                    decodedLen = outLen;
                }
                else
                {
                    decodedLen = HuffmanDecodeInto(huffInSpan, maxHuffOutD, maxHuffStepsD, outSpan);
                }
            }
            finally
            {
                if (huffOut != null) ArrayPool<byte>.Shared.Return(huffOut);
                ArrayPool<byte>.Shared.Return(huffIn);
            }
        }

        if (decodedLen != expectedLen)
            throw new InvalidDataException($"Entry '{entry.RelativePath}' decoded size mismatch: got {decodedLen}, expected {entry.DataSize}.");

        return true;
    }

    private byte[] ReadEntryV6Locked(WolfArchiveEntry entry)
    {
        byte[] result = new byte[checked((int)entry.DataSize)];
        if (!ReadEntryV6IntoLocked(entry, result))
            throw new InvalidDataException($"Entry '{entry.RelativePath}' decode failed.");
        return result;
    }

    private bool ReadEntryV6IntoLocked(WolfArchiveEntry entry, Span<byte> destination)
    {
        int expectedLen = checked((int)entry.DataSize);
        if (destination.Length < expectedLen)
            throw new InvalidDataException($"Entry '{entry.RelativePath}' destination buffer too small.");
        Span<byte> outSpan = destination.Slice(0, expectedLen);

        ulong rawOffset = checked(_dataStartAddress + entry.DataAddress);
        long dataOffset = checked((long)rawOffset);
        if (dataOffset < 0 || dataOffset > _stream.Length)
            throw new InvalidDataException($"Entry '{entry.RelativePath}' offset out of bounds.");
        long remaining = _stream.Length - dataOffset;
        if (entry.PressDataSize == NoCompress)
        {
            if (entry.DataSize > (ulong)remaining)
                throw new InvalidDataException($"Entry '{entry.RelativePath}' exceeds remaining archive bytes.");
            ReadExactInto(dataOffset, outSpan);
            if (IsEncrypted)
                KeyConvV6(outSpan, _globalKey, 0);
            return true;
        }

        if (entry.PressDataSize > (ulong)MaxEntryBytes || entry.PressDataSize > (ulong)remaining)
            throw new InvalidDataException($"Entry '{entry.RelativePath}' compressed size out of bounds ({entry.PressDataSize} bytes).");
        int pressLen = checked((int)entry.PressDataSize);
        byte[] press = ArrayPool<byte>.Shared.Rent(pressLen);
        try
        {
            Span<byte> pressSpan = press.AsSpan(0, pressLen);
            ReadExactInto(dataOffset, pressSpan);
            if (IsEncrypted)
                KeyConvV6(pressSpan, _globalKey, 0);
            int decodedLen = LzDecodeInto(pressSpan, outSpan);
            if (decodedLen != expectedLen)
                throw new InvalidDataException($"Entry '{entry.RelativePath}' decoded size mismatch.");
            return true;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(press);
        }
    }

    private byte[] DerivePerFileKeyV8(WolfArchiveEntry entry)
    {
        int totalLen = _keyString.Length + entry.UpperNameBytes.Length;
        for (int i = 0; i < entry.AncestorUpperNameBytes.Length; i++)
            totalLen += entry.AncestorUpperNameBytes[i].Length;

        byte[]? pooled = null;
        try
        {
            Span<byte> combined = totalLen <= 256
                ? stackalloc byte[totalLen]
                : (pooled = ArrayPool<byte>.Shared.Rent(totalLen)).AsSpan(0, totalLen);
            int offset = 0;
            _keyString.AsSpan().CopyTo(combined.Slice(offset));
            offset += _keyString.Length;
            entry.UpperNameBytes.AsSpan().CopyTo(combined.Slice(offset));
            offset += entry.UpperNameBytes.Length;
            for (int i = 0; i < entry.AncestorUpperNameBytes.Length; i++)
            {
                byte[] anc = entry.AncestorUpperNameBytes[i];
                anc.AsSpan().CopyTo(combined.Slice(offset));
                offset += anc.Length;
            }
            return KeyCreateV8(combined);
        }
        finally
        {
            if (pooled != null) ArrayPool<byte>.Shared.Return(pooled);
        }
    }

    private static bool IsSafeArchiveSegment(string seg)
    {
        if (string.IsNullOrEmpty(seg) || seg == "." || seg == "..")
            return false;
        foreach (char c in seg)
        {
            if (c < 0x20 || c == '/' || c == '\\')
                return false;
        }
        return true;
    }

    private void ReadExactInto(long offset, Span<byte> destination)
    {
        if (destination.Length < 0 || destination.Length > MaxEntryBytes)
            throw new InvalidDataException($"Read length out of bounds: {destination.Length}.");
        if (offset < 0 || destination.Length > _stream.Length || offset > _stream.Length - destination.Length)
            throw new InvalidDataException($"Read span [{offset}..{offset + (long)destination.Length}) exceeds archive length {_stream.Length}.");
        _stream.Seek(offset, SeekOrigin.Begin);
        _stream.ReadExactly(destination);
    }

    private static byte[][] SelectV8KeyCandidates(ushort cryptVersion, bool isEncrypted)
    {
        if (!isEncrypted)
            return new[] { Array.Empty<byte>() };

        return cryptVersion switch
        {
            0x013A => new[] { KeyV314 },
            0x012C => new[] { KeyV300 },
            0x014B => new[] { KeyV331 },
            0x015E => new[] { KeyV350 },
            _ => new[] { KeyV314, KeyV300, KeyV331, KeyV350, KeyV2225, KeyV220, KeyV210, KeyV201 },
        };
    }

    private static string DecodeNameBytes(ReadOnlySpan<byte> bytes, uint charCodeFormat)
    {
        if (bytes.IsEmpty)
            return "";
        return charCodeFormat switch
        {
            65001 => Encoding.UTF8.GetString(bytes),
            1200 => Encoding.Unicode.GetString(bytes),
            _ => Cp932Encoding.GetString(bytes),
        };
    }

    private static Encoding InitCp932()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return Encoding.GetEncoding(932);
    }

    private static uint[] BuildCrc32Table()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i;
            for (int bit = 0; bit < 8; bit++)
                c = (c & 1) != 0 ? (0xEDB88320u ^ (c >> 1)) : (c >> 1);
            table[i] = c;
        }
        return table;
    }
}
