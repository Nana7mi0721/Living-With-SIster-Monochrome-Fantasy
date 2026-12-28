using System;
using System.Buffers.Binary;
using Xunit;

namespace Lwsmf.Core.Tests;

public sealed class WolfAstcHeaderTests
{
    private static byte[] Payload(uint width = 4, uint height = 4, byte blockSize = 4, byte flags = 0, int bytes = 16)
    {
        byte[] payload = new byte[20 + bytes];
        "WOLFASTC"u8.CopyTo(payload);
        payload[8] = 1;
        payload[9] = blockSize;
        payload[10] = flags;
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(12), width);
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(16), height);
        return payload;
    }

    [Theory]
    [InlineData(1, 1, 4, 0, 16)]
    [InlineData(8, 12, 4, 1, 96)]
    [InlineData(9, 5, 4, 2, 96)]
    [InlineData(13, 7, 6, 3, 96)]
    [InlineData(12, 6, 6, 0, 32)]
    [InlineData(8192, 1, 4, 3, 32768)]
    public void ValidatesBlockGridAndFlags(int width, int height, byte blockSize, byte flags, int bytes)
    {
        byte[] payload = Payload((uint)width, (uint)height, blockSize, flags, bytes);
        Assert.True(WolfAstcHeader.HasMagic(payload));
        Assert.True(WolfAstcHeader.TryParse(payload, out var header, out string error), error);
        Assert.Equal(width, header.Width);
        Assert.Equal(height, header.Height);
        Assert.Equal(blockSize, header.BlockSize);
        Assert.Equal((flags & 1) != 0, header.HasAlpha);
        Assert.Equal((flags & 2) != 0, header.Srgb);
        Assert.Equal(bytes, WolfAstcHeader.ExpectedPayloadBytes(width, height, blockSize));
        Assert.Equal(WolfAstcHeader.HeaderSize + bytes, payload.Length);
    }

    [Fact]
    public void RequiresExactlyOneCompleteBlockForSmallestTexture()
    {
        byte[] payload = Payload(1, 1, bytes: 17);
        for (int length = 0; length < 36; length++)
        {
            var prefix = payload.AsSpan(0, length);
            Assert.Equal(length >= 8, WolfAstcHeader.HasMagic(prefix));
            Assert.False(WolfAstcHeader.TryParse(prefix, out _, out _));
        }
        Assert.False(WolfAstcHeader.TryParse(payload, out _, out _));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(7, 255)]
    [InlineData(8, 0)]
    [InlineData(8, 2)]
    [InlineData(9, 0)]
    [InlineData(9, 5)]
    [InlineData(9, 8)]
    [InlineData(10, 4)]
    [InlineData(10, 255)]
    [InlineData(11, 1)]
    public void RejectsInvalidHeaderFields(int offset, byte value)
    {
        byte[] payload = Payload();
        payload[offset] = value;
        Assert.False(WolfAstcHeader.TryParse(payload, out var header, out string error));
        Assert.Equal(default, header);
        Assert.NotEmpty(error);
    }

    [Theory]
    [InlineData(0u)]
    [InlineData(8193u)]
    [InlineData(0x80000000u)]
    [InlineData(uint.MaxValue)]
    public void RejectsOutOfRangeUnsignedDimensions(uint dimension)
    {
        Assert.False(WolfAstcHeader.TryParse(Payload(width: dimension), out _, out _));
        Assert.False(WolfAstcHeader.TryParse(Payload(height: dimension), out _, out _));
    }

    [Fact]
    public void BoundsGeometryBeforeArithmetic()
    {
        Assert.Equal(67_108_864, WolfAstcHeader.ExpectedPayloadBytes(8192, 8192, 4));
        Assert.Equal(1366 * 1366 * 16, WolfAstcHeader.ExpectedPayloadBytes(8192, 8192, 6));
        Assert.Equal(0, WolfAstcHeader.ExpectedPayloadBytes(int.MaxValue, int.MaxValue, 4));
        Assert.Equal(0, WolfAstcHeader.ExpectedPayloadBytes(1, 1, 0));
    }
}
