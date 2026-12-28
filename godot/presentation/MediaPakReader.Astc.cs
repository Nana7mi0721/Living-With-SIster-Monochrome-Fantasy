using System;
using Godot;
using Lwsmf.Core;

namespace Lwsmf.Presentation;

public partial class MediaPakReader
{
    // Query the renderer once, before any worker threads start prefetching.
    private readonly bool _hardwareAstc = RenderingServer.HasOsFeature("astc");
    private volatile bool _hasAstcEntries;

    public bool SupportsHardwareAstc() => _hardwareAstc;

    /// <summary>The index has no format tags. Detect ASTC lazily without scanning entry bodies.</summary>
    public bool HasAstcEntries() => _hasAstcEntries;

    private Image? ReadAstcImage(ReadOnlySpan<byte> raw, int depth, long generation, out string? error)
    {
        if (depth != 0)
        {
            error = "WOLFASTC cannot be a WOLFDLT2 base";
            return null;
        }
        if (!WolfAstcHeader.TryParse(raw, out var header, out string parseError))
        {
            error = parseError;
            return null;
        }
        if (header.BlockSize != 4)
        {
            error = "Godot Image does not support WOLFASTC 6x6. Repack from source with ASTC 4x4.";
            return null;
        }

        // CreateFromData copies the span before the pooled entry buffer is returned.
        Image image = Image.CreateFromData(header.Width, header.Height, false, Image.Format.Astc4X4,
            raw[WolfAstcHeader.HeaderSize..]);
        if (image.IsEmpty())
        {
            image.Dispose();
            error = "failed to create compressed WOLFASTC image";
            return null;
        }
        if (!_hasAstcEntries)
        {
            lock (_gate)
            {
                if (generation == _packGeneration)
                    _hasAstcEntries = true;
            }
        }
        error = null;
        return image;
    }

    /// <summary>Resolve software fallback before the cache measures the upload size.</summary>
    public Image? ReadImageForUpload(string name)
    {
        Image? image = ReadImage(name, out string? error);
        if (!_hardwareAstc && image != null && image.IsCompressed())
        {
            if (!AreImageDimensionsWithinCap(image.GetWidth(), image.GetHeight()))
                error = "WOLFASTC software fallback exceeds decoded pixel cap";
            else if (image.Decompress() != Error.Ok)
                error = "WOLFASTC software decompression unavailable";
            if (error != null)
            {
                image.Dispose();
                image = null;
            }
        }
        SetLastError(error ?? "");
        return image;
    }
}
