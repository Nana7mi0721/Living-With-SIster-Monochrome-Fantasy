using System;
using System.Buffers.Binary;

namespace Lwsmf.Core;

public readonly record struct WolfAstcHeader(int Width, int Height, byte BlockSize, byte Flags)
{
    public const int HeaderSize = 20;
    public const int MaxDimension = 8192;
    public static ReadOnlySpan<byte> Magic => "WOLFASTC"u8;
    public bool HasAlpha => (Flags & 1) != 0;
    public bool Srgb => (Flags & 2) != 0;

    public static bool HasMagic(ReadOnlySpan<byte> payload) => payload.StartsWith(Magic);

    /// <summary>Returns zero for invalid geometry. The largest allowed block grid is 2048 × 2048.</summary>
    public static int ExpectedPayloadBytes(int width, int height, int blockSize)
    {
        if (blockSize is not (4 or 6) || width is < 1 or > MaxDimension || height is < 1 or > MaxDimension)
            return 0;
        return ((width + blockSize - 1) / blockSize) * ((height + blockSize - 1) / blockSize) * 16;
    }

    public static bool TryParse(ReadOnlySpan<byte> payload, out WolfAstcHeader header, out string error)
    {
        header = default;
        if (payload.Length < HeaderSize || !HasMagic(payload))
        {
            error = "missing or truncated WOLFASTC header";
            return false;
        }
        byte blockSize = payload[9];
        byte flags = payload[10];
        if (payload[8] != 1 || flags > 3 || payload[11] != 0)
        {
            error = "invalid WOLFASTC version, flags or reserved byte";
            return false;
        }

        // Values with the high bit set are outside the allowed dimension range.
        int width = BinaryPrimitives.ReadInt32LittleEndian(payload[12..]);
        int height = BinaryPrimitives.ReadInt32LittleEndian(payload[16..]);
        int expected = ExpectedPayloadBytes(width, height, blockSize);
        if (expected == 0 || payload.Length - HeaderSize != expected)
        {
            error = "invalid WOLFASTC dimensions, block size or payload length";
            return false;
        }
        header = new WolfAstcHeader(width, height, blockSize, flags);
        error = "";
        return true;
    }
}
