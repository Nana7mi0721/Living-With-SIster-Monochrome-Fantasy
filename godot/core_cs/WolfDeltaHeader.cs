using System;
using System.Buffers.Binary;
using System.Text;

namespace Lwsmf.Core;

/// <summary>
/// Pure-managed parser and validator for the 28-byte <c>WOLFDLT2</c> media delta header
/// supporting Mode 1 (dense rect), Mode 2 (masked sparse rect), and Mode 3 (ZigZag residual rect).
/// </summary>
public readonly record struct WolfDeltaHeader(
    byte Mode,
    byte Flags,
    string BasePath,
    ushort CanvasWidth,
    ushort CanvasHeight,
    ushort PatchX,
    ushort PatchY,
    ushort PatchWidth,
    ushort PatchHeight,
    uint BaseCrc32,
    int PatchOffset)
{
    public const int HeaderSize = 28;
    public const byte ModeRectPatchOverBase = 1;
    public const byte ModeMaskedPatchOverBase = 2;
    public const byte ModeResidualPatchOverBase = 3;
    public const int MaxDeltaDepth = 3;
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    public static ReadOnlySpan<byte> Magic => "WOLFDLT2"u8;

    public static bool HasMagic(ReadOnlySpan<byte> payload) =>
        payload.Length >= Magic.Length && payload[..Magic.Length].SequenceEqual(Magic);

    internal static bool AllowsDelta(int ancestors, int baseDepth = 0) =>
        ancestors + 1 + baseDepth <= MaxDeltaDepth;

    public static bool TryParse(
        ReadOnlySpan<byte> payload,
        out WolfDeltaHeader header,
        out string error)
    {
        header = default;
        if (!HasMagic(payload))
        {
            error = "payload does not start with WOLFDLT2 magic";
            return false;
        }
        if (payload.Length < HeaderSize)
        {
            error = $"truncated WOLFDLT2 header ({payload.Length} < {HeaderSize} bytes)";
            return false;
        }

        byte mode = payload[8];
        byte flags = payload[9];
        if (mode is not (ModeRectPatchOverBase or ModeMaskedPatchOverBase or ModeResidualPatchOverBase))
        {
            error = $"unsupported WOLFDLT2 mode {mode}";
            return false;
        }
        if (flags != 0)
        {
            error = $"unsupported WOLFDLT2 flags 0x{flags:X2}";
            return false;
        }

        ushort basePathLen = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(10, 2));
        ushort canvasW = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(12, 2));
        ushort canvasH = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(14, 2));
        ushort patchX = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(16, 2));
        ushort patchY = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(18, 2));
        ushort patchW = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(20, 2));
        ushort patchH = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(22, 2));
        uint baseCrc32 = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(24, 4));

        if (basePathLen == 0 || HeaderSize + basePathLen > payload.Length)
        {
            error = "WOLFDLT2 base path length is invalid or truncated";
            return false;
        }
        if (canvasW == 0 || canvasH == 0 || patchW == 0 || patchH == 0)
        {
            error = "WOLFDLT2 canvas and patch dimensions must be positive";
            return false;
        }
        if ((uint)patchX + patchW > canvasW || (uint)patchY + patchH > canvasH)
        {
            error = $"WOLFDLT2 patch rect ({patchX},{patchY},{patchW},{patchH}) exceeds canvas ({canvasW}x{canvasH})";
            return false;
        }

        string basePath;
        try
        {
            basePath = StrictUtf8.GetString(payload.Slice(HeaderSize, basePathLen));
        }
        catch (DecoderFallbackException)
        {
            error = "WOLFDLT2 base path is not valid UTF-8";
            return false;
        }

        if (!IsValidRelativePath(basePath))
        {
            error = $"WOLFDLT2 base path is invalid: {basePath}";
            return false;
        }

        int patchOffset = HeaderSize + basePathLen;
        ReadOnlySpan<byte> patchSpan = payload.Slice(patchOffset);
        if (patchSpan.IsEmpty)
        {
            error = "WOLFDLT2 patch payload is empty";
            return false;
        }
        if (HasMagic(patchSpan))
        {
            error = "nested WOLFDLT2 payload inside patch is forbidden";
            return false;
        }

        header = new WolfDeltaHeader(
            mode,
            flags,
            basePath,
            canvasW,
            canvasH,
            patchX,
            patchY,
            patchW,
            patchH,
            baseCrc32,
            patchOffset);
        error = "";
        return true;
    }

    public static bool IsValidRelativePath(string path)
    {
        if (string.IsNullOrEmpty(path) || path.Length > ushort.MaxValue)
            return false;
        if (path.Contains('\0') || path.Contains('\\') || path.Contains(':') || path.StartsWith('/'))
            return false;
        foreach (string segment in path.Split('/'))
        {
            if (segment.Length == 0 || segment == "." || segment == "..")
                return false;
        }
        return true;
    }
}
