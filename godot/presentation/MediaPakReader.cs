using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Godot;
using Lwsmf.Core;

namespace Lwsmf.Presentation;

/// <summary>
/// Read-only reader for a WOLF media pack (<c>media.pak</c>).
///
/// The on-disk format matches the Rust <c>wolf-format</c> reader:
/// a 32-byte plaintext header, 16-byte-aligned file bodies, and an obfuscated
/// index at the end of the file. Every body and the index are XORed with a
/// fixed offset-indexed splitmix64 stream, and every body carries a zlib CRC-32.
/// Lookup is case-insensitive, with the same five-extension probe used by the
/// Rust asset layer when a name has no extension.
/// </summary>
[GlobalClass]
public partial class MediaPakReader : RefCounted
{
    private const int HeaderSize = 32;
    private const int IndexFixed = 22;
    private const ulong DataAlignment = 16;
    private const int StreamBlockSize = 64;
    private const int GodotReadChunkSize = 64 * 1024;
    private const int SharedPoolMaxBytes = 1024 * 1024;
    private const int LargePoolMaxBytes = 16 * 1024 * 1024;
    private const int DesktopLargePoolMaxSlots = 2;
    private const int MobileLargePoolMaxSlots = 1;
    private const int DesktopBaseImageCacheMaxSlots = 4;
    private const long DesktopBaseImageCacheMaxBytes = 8L * 1024 * 1024;
    private const int MobileBaseImageCacheMaxSlots = 2;
    private const long MobileBaseImageCacheMaxBytes = 6L * 1024 * 1024;
    private const ulong MaxIndexBytes = 64UL * 1024 * 1024;
    private const ulong MaxEntryBytes = 256UL * 1024 * 1024;
    private const int MaxDecodedImageDimension = 8192;
    private const long MaxDecodedImagePixels = 33_554_432L;
    private const ulong Golden = 0x9E3779B97F4A7C15UL;

    private static readonly byte[] Magic = "WOLFMPK1"u8.ToArray();
    private static readonly byte[] Seed =
    {
        0x9F, 0x2E, 0x4B, 0xD7, 0x18, 0x63, 0xA5, 0x0C,
        0xE4, 0x71, 0x35, 0x8A, 0xC2, 0x5D, 0x90, 0x26,
        0x6B, 0xF3, 0x04, 0xBE, 0x57, 0xA1, 0xD8, 0x39,
        0x82, 0x4C, 0xEF, 0x16, 0x75, 0xB0, 0x2D, 0x9A,
    };
    private static readonly ulong[] SeedWords = BuildSeedWords();
    private static readonly string[] ProbeExtensions = { "png", "jpg", "bmp", "jpeg", "webp" };
    private static readonly uint[] CrcTables = BuildCrcTables();
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private sealed class Entry
    {
        public string Path = "";
        public ulong Offset;
        public ulong Size;
        public uint Crc;
    }

    private interface IPakReaderStream : IDisposable
    {
        long Length { get; }
        long Position { set; }
        void ReadExactly(Span<byte> destination);
    }

    private sealed class FileStreamAdapter : IPakReaderStream
    {
        private readonly FileStream _stream;

        public FileStreamAdapter(string path)
        {
            _stream = new FileStream(path, FileMode.Open, System.IO.FileAccess.Read, FileShare.Read);
        }

        public long Length => _stream.Length;

        public long Position
        {
            set => _stream.Position = value;
        }

        public void ReadExactly(Span<byte> destination) => _stream.ReadExactly(destination);

        public void Dispose() => _stream.Dispose();
    }

    private sealed class GodotFileAccessStream : IPakReaderStream
    {
        private Godot.FileAccess? _file;
        private readonly long _length;

        public GodotFileAccessStream(string path)
        {
            Godot.FileAccess? file = Godot.FileAccess.Open(path, Godot.FileAccess.ModeFlags.Read);
            if (file == null)
            {
                Error err = Godot.FileAccess.GetOpenError();
                throw new IOException($"Cannot open '{PathRedactor.Redact(path)}' via Godot.FileAccess: {err}");
            }
            _file = file;
            ulong rawLength = file.GetLength();
            if (rawLength > long.MaxValue)
            {
                Dispose();
                throw new IOException($"File '{PathRedactor.Redact(path)}' exceeds maximum supported length");
            }
            _length = (long)rawLength;
        }

        public long Length => _length;

        public long Position
        {
            set
            {
                Godot.FileAccess file = Volatile.Read(ref _file)
                    ?? throw new IOException("Media pack stream is disposed");
                if (value < 0)
                    throw new ArgumentOutOfRangeException(nameof(value));
                file.Seek((ulong)value);
            }
        }

        public void ReadExactly(Span<byte> destination)
        {
            Godot.FileAccess file = Volatile.Read(ref _file)
                ?? throw new IOException("Media pack stream is disposed");
            int remaining = destination.Length;
            int offset = 0;
            while (remaining > 0)
            {
                int toRead = Math.Min(remaining, GodotReadChunkSize);
                byte[] chunk = file.GetBuffer(toRead);
                if (chunk.Length != toRead)
                {
                    throw new EndOfStreamException(
                        $"Unexpected EOF reading media pack: expected {toRead} bytes, got {chunk.Length}");
                }
                chunk.AsSpan().CopyTo(destination.Slice(offset, toRead));
                offset += toRead;
                remaining -= toRead;
            }
        }

        public void Dispose()
        {
            Godot.FileAccess? file = Interlocked.Exchange(ref _file, null);
            if (file != null && GodotObject.IsInstanceValid(file))
            {
                file.Close();
                file.Dispose();
            }
        }
    }

    private sealed class BaseImageCacheEntry
    {
        public string Key = "";
        public int Width;
        public int Height;
        public uint Crc;
        public byte[] Rgba8Data = null!;
        public long Bytes;
    }

    private readonly object _gate = new();
    private readonly object _largePoolGate = new();
    private readonly object _baseCacheGate = new();
    private readonly byte[]?[] _largeBufferPool;
    private readonly LinkedList<BaseImageCacheEntry> _baseImageLru = new();
    private readonly Dictionary<string, LinkedListNode<BaseImageCacheEntry>> _baseImageMap = new(StringComparer.Ordinal);
    private readonly int _baseImageCacheMaxSlots;
    private readonly long _baseImageCacheMaxBytes;
    private long _baseImageCacheBytes;
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _dirs = new(StringComparer.OrdinalIgnoreCase);
    private IPakReaderStream? _file;
    private string _packPath = "";
    private string _lastError = "";
    private long _packGeneration;

    public MediaPakReader() : this(IsMobileRuntime())
    {
    }

    private MediaPakReader(bool isMobile) : this(
        ResolveLargePoolMaxSlots(isMobile),
        ResolveBaseImageCacheMaxSlots(isMobile),
        ResolveBaseImageCacheMaxBytes(isMobile))
    {
    }

    internal MediaPakReader(int largePoolMaxSlots) : this(
        largePoolMaxSlots,
        ResolveBaseImageCacheMaxSlots(largePoolMaxSlots <= MobileLargePoolMaxSlots),
        ResolveBaseImageCacheMaxBytes(largePoolMaxSlots <= MobileLargePoolMaxSlots))
    {
    }

    internal MediaPakReader(int largePoolMaxSlots, int baseImageCacheMaxSlots, long baseImageCacheMaxBytes)
    {
        _largeBufferPool = new byte[Math.Max(1, largePoolMaxSlots)][];
        _baseImageCacheMaxSlots = Math.Max(0, baseImageCacheMaxSlots);
        _baseImageCacheMaxBytes = Math.Max(0L, baseImageCacheMaxBytes);
    }

    internal static int ResolveLargePoolMaxSlots(bool isMobile) =>
        isMobile ? MobileLargePoolMaxSlots : DesktopLargePoolMaxSlots;

    internal static int ResolveBaseImageCacheMaxSlots(bool isMobile) =>
        isMobile ? MobileBaseImageCacheMaxSlots : DesktopBaseImageCacheMaxSlots;

    internal static long ResolveBaseImageCacheMaxBytes(bool isMobile) =>
        isMobile ? MobileBaseImageCacheMaxBytes : DesktopBaseImageCacheMaxBytes;

    private static bool IsMobileRuntime()
    {
        if (OperatingSystem.IsAndroid() || OperatingSystem.IsIOS())
            return true;
        try
        {
            return OS.HasFeature("mobile");
        }
        catch (Exception ex) when (ex is TypeInitializationException or DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    internal int LargeBufferPoolCapacity => _largeBufferPool.Length;

    internal int BaseImageCacheCapacity => _baseImageCacheMaxSlots;

    internal long BaseImageCacheBudgetBytes => _baseImageCacheMaxBytes;

    internal int BaseImageCacheCount()
    {
        lock (_baseCacheGate)
        {
            return _baseImageLru.Count;
        }
    }

    internal long BaseImageCacheBytes()
    {
        lock (_baseCacheGate)
        {
            return _baseImageCacheBytes;
        }
    }

    internal int RetainedLargeBufferCount()
    {
        lock (_largePoolGate)
        {
            int count = 0;
            for (int i = 0; i < _largeBufferPool.Length; i++)
            {
                if (_largeBufferPool[i] != null) count++;
            }
            return count;
        }
    }

    internal byte[] RentScratchBuffer(int size) => RentBuffer(size);

    internal void ReturnScratchBuffer(byte[]? buf) => ReturnBuffer(buf);

    /// <summary>True after a successful <see cref="Open"/>.</summary>
    public bool IsOpen => Volatile.Read(ref _file) != null;

    /// <summary>Number of indexed files.</summary>
    public int Count
    {
        get { lock (_gate) return _entries.Count; }
    }

    /// <summary>Absolute path of the pack, or empty when not open.</summary>
    public string PackPath
    {
        get { lock (_gate) return _packPath; }
    }

    /// <summary>Last human-readable failure, cleared by a successful read.</summary>
    public string LastError
    {
        get { lock (_gate) return _lastError; }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Close();
        }
        else
        {
            // Never call Godot.FileAccess.Close() from the GC finalizer thread; only release pure managed FileStream handles.
            IPakReaderStream? file = Interlocked.Exchange(ref _file, null);
            if (file is FileStreamAdapter)
            {
                try { file.Dispose(); } catch { }
            }
        }
        base.Dispose(disposing);
    }

    /// <summary>Opens a pack and loads only its header and index.</summary>
    public bool Open(string path)
    {
        lock (_gate)
        {
            CloseLocked();
            _lastError = "";
            if (string.IsNullOrWhiteSpace(path))
            {
                _lastError = "media pack path is empty";
                return false;
            }

            IPakReaderStream? stream = null;
            bool opened = false;
            try
            {
                stream = OpenStream(path);
                long fileLength = stream.Length;
                if (fileLength < HeaderSize)
                {
                    _lastError = $"media pack is {fileLength} bytes, shorter than the {HeaderSize}-byte header";
                    return false;
                }

                Span<byte> header = stackalloc byte[HeaderSize];
                stream.ReadExactly(header);
                if (!header[..8].SequenceEqual(Magic))
                {
                    _lastError = "media pack has bad magic";
                    return false;
                }
                ushort version = BinaryPrimitives.ReadUInt16LittleEndian(header.Slice(8, 2));
                if (version != 1)
                {
                    _lastError = $"unsupported media pack version {version}";
                    return false;
                }
                ushort flags = BinaryPrimitives.ReadUInt16LittleEndian(header.Slice(10, 2));
                if (flags != 0)
                {
                    _lastError = $"unsupported media pack header flags 0x{flags:X4}";
                    return false;
                }

                uint count = BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(12, 4));
                ulong indexOffset = BinaryPrimitives.ReadUInt64LittleEndian(header.Slice(16, 8));
                ulong indexSize = BinaryPrimitives.ReadUInt64LittleEndian(header.Slice(24, 8));
                if (indexOffset < HeaderSize || (indexOffset & (DataAlignment - 1)) != 0)
                {
                    _lastError = $"media pack index offset {indexOffset} is invalid";
                    return false;
                }
                if (indexOffset > (ulong)fileLength || indexSize > (ulong)fileLength - indexOffset)
                {
                    _lastError = "media pack index range is outside the file";
                    return false;
                }
                if (indexOffset + indexSize != (ulong)fileLength)
                {
                    _lastError = "media pack index does not end at end of file";
                    return false;
                }
                if (indexSize > MaxIndexBytes || count > indexSize / IndexFixed)
                {
                    _lastError = "media pack index is too large or internally inconsistent";
                    return false;
                }

                stream.Position = (long)indexOffset;
                int indexLength = (int)indexSize;
                byte[] rentedIndex = ArrayPool<byte>.Shared.Rent(indexLength);
                try
                {
                    Span<byte> index = rentedIndex.AsSpan(0, indexLength);
                    stream.ReadExactly(index);
                    XorBytes(index, indexOffset);
                    if (!ParseIndex(index, count, indexOffset, out string parseError))
                    {
                        _lastError = parseError;
                        return false;
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(rentedIndex);
                }

                Volatile.Write(ref _file, stream);
                _packPath = path;
                opened = true;
                return true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
            {
                _lastError = PathRedactor.Redact(error.Message);
                return false;
            }
            finally
            {
                if (!opened)
                {
                    _entries.Clear();
                    _dirs.Clear();
                    _packPath = "";
                    Volatile.Write(ref _file, null);
                    stream?.Dispose();
                }
            }
        }
    }

    /// <summary>Closes the file handle and drops the index.</summary>
    public void Close()
    {
        lock (_gate)
        {
            CloseLocked();
        }
    }

    /// <summary>Releases retained large scratch buffers and cached delta base images.</summary>
    public void TrimBufferPool()
    {
        ClearLargeBufferPool();
        ClearBaseImageCache();
    }

    private static bool IsVirtualGodotPath(string path) =>
        path.StartsWith("res://", StringComparison.OrdinalIgnoreCase)
        || path.StartsWith("user://", StringComparison.OrdinalIgnoreCase);

    private static IPakReaderStream OpenStream(string path) =>
        IsVirtualGodotPath(path) ? new GodotFileAccessStream(path) : new FileStreamAdapter(path);

    private void CloseLocked()
    {
        IPakReaderStream? file = Interlocked.Exchange(ref _file, null);
        file?.Dispose();
        _entries.Clear();
        _dirs.Clear();
        _packPath = "";
        ClearLargeBufferPool();
        ClearBaseImageCache(incrementGeneration: true);
    }

    /// <summary>Canonical paths in index order.</summary>
    public string[] Paths()
    {
        lock (_gate)
        {
            string[] paths = new string[_entries.Count];
            int index = 0;
            foreach (Entry entry in _entries.Values)
            {
                paths[index++] = entry.Path;
            }
            Array.Sort(paths, StringComparer.Ordinal);
            return paths;
        }
    }

    /// <summary>True when the pack contains the name (case-insensitive).</summary>
    public bool Has(string name)
    {
        lock (_gate)
        {
            return TryFind(name, out _);
        }
    }

    /// <summary>True when the pack contains any entry beneath the given virtual directory (case-insensitive).</summary>
    public bool HasDir(string dirPath)
    {
        if (string.IsNullOrWhiteSpace(dirPath))
            return false;
        string norm = dirPath.Replace('\\', '/').Trim().Trim('/');
        if (norm.Length == 0)
            return false;
        lock (_gate)
        {
            return _file != null && _dirs.Contains(norm);
        }
    }

    /// <summary>Returns the uncompressed byte size of an entry, or 0 when absent or closed.</summary>
    public long GetEntrySize(string name)
    {
        lock (_gate)
        {
            if (_file == null || !TryFind(name, out Entry? entry) || entry == null)
            {
                return 0;
            }
            return entry.Size > long.MaxValue ? 0 : (long)entry.Size;
        }
    }

    /// <summary>
    /// Reads one file by path. Returns null when absent or damaged; a damaged body
    /// sets <see cref="LastError"/> instead of being returned silently.
    /// </summary>
    public byte[]? Read(string name)
    {
        byte[]? bytes = Read(name, out string? error);
        SetLastError(error ?? "");
        return bytes;
    }

    /// <summary>
    /// Thread-safe read overload that reports any failure through <paramref name="error"/>
    /// without mutating <see cref="LastError"/>.
    /// </summary>
    public byte[]? Read(string name, out string? error)
    {
        error = null;
        Entry entry;
        byte[] bytes;
        lock (_gate)
        {
            if (_file == null)
            {
                error = "media pack is not open";
                return null;
            }
            if (!TryFind(name, out Entry? found) || found == null)
            {
                return null;
            }
            if (!IsEntryWithinFile(found, _file.Length))
            {
                error = PathRedactor.Redact($"{found.Path} exceeds maximum readable entry size");
                return null;
            }

            try
            {
                _file.Position = (long)found.Offset;
                bytes = new byte[(int)found.Size];
                _file.ReadExactly(bytes);
                entry = found;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
            {
                error = PathRedactor.Redact(ex.Message);
                return null;
            }
        }

        XorBytes(bytes, entry.Offset);
        uint actual = Crc32(bytes);
        if (actual != entry.Crc)
        {
            error = PathRedactor.Redact($"media pack CRC mismatch for {entry.Path}: expected {entry.Crc:X8}, got {actual:X8}");
            return null;
        }
        return bytes;
    }

    /// <summary>
    /// Decodes one packed image directly via a pooled byte buffer so large 2x textures do
    /// not churn the .NET LOH or cross the GDScript boundary as PackedByteArray copies.
    /// Supports <c>WOLFDLT2</c> Modes 1–3 deltas up to <see cref="WolfDeltaHeader.MaxDeltaDepth"/>
    /// hops backed by an internal base LRU.
    /// </summary>
    public Image? ReadImage(string name)
    {
        Image? image = ReadImage(name, out string? error);
        SetLastError(error ?? "");
        return image;
    }

    /// <summary>
    /// Thread-safe image decode overload that reports any failure through <paramref name="error"/>
    /// without mutating <see cref="LastError"/>.
    /// </summary>
    public Image? ReadImage(string name, out string? error) =>
        ReadImageInternal(name, depth: 0, expectedCrc: null, ancestor0: null, ancestor1: null, ancestor2: null, out _, out error);

    private static bool MatchesAncestor(string path, string? a0, string? a1, string? a2) =>
        (a0 != null && string.Equals(path, a0, StringComparison.OrdinalIgnoreCase))
        || (a1 != null && string.Equals(path, a1, StringComparison.OrdinalIgnoreCase))
        || (a2 != null && string.Equals(path, a2, StringComparison.OrdinalIgnoreCase));

    private static void ApplyMaskedPatchRgba8(Span<byte> dst, Image patch, WolfDeltaHeader hdr)
    {
        if (patch.GetFormat() != Image.Format.Rgba8)
            patch.Convert(Image.Format.Rgba8);
        byte[] src = patch.GetData();
        ApplyMaskedPatchRgba8(dst, src, hdr.CanvasWidth, hdr.PatchX, hdr.PatchY, hdr.PatchWidth, hdr.PatchHeight);
    }

    internal static void ApplyMaskedPatchRgba8(
        Span<byte> dst,
        ReadOnlySpan<byte> src,
        int cw,
        int px,
        int py,
        int pw,
        int ph)
    {
        int rowBytes = pw * 4;
        if (BitConverter.IsLittleEndian && Vector.IsHardwareAccelerated && pw >= Vector<uint>.Count)
        {
            int vecPixels = Vector<uint>.Count;
            Vector<uint> alphaMask = new(0xFF00_0000u);
            Vector<uint> zero = Vector<uint>.Zero;
            for (int ry = 0; ry < ph; ry++)
            {
                int dstRowOffset = ((py + ry) * cw + px) * 4;
                int srcRowOffset = ry * rowBytes;
                Span<uint> dstPixels = MemoryMarshal.Cast<byte, uint>(dst.Slice(dstRowOffset, rowBytes));
                ReadOnlySpan<uint> srcPixels = MemoryMarshal.Cast<byte, uint>(src.Slice(srcRowOffset, rowBytes));

                int p = 0;
                for (; p <= pw - vecPixels; p += vecPixels)
                {
                    var s = new Vector<uint>(srcPixels.Slice(p));
                    var d = new Vector<uint>(dstPixels.Slice(p));
                    Vector<uint> isTransparent = Vector.Equals(s & alphaMask, zero);
                    Vector.ConditionalSelect(isTransparent, d, s).CopyTo(dstPixels.Slice(p));
                }
                for (; p < pw; p++)
                {
                    uint sp = srcPixels[p];
                    if ((sp & 0xFF00_0000u) != 0u)
                        dstPixels[p] = sp;
                }
            }
            return;
        }

        for (int ry = 0; ry < ph; ry++)
        {
            int dstRow = ((py + ry) * cw + px) * 4;
            int srcRow = ry * rowBytes;
            for (int k = 0; k < rowBytes; k += 4)
            {
                byte maskAlpha = src[srcRow + k + 3];
                if (maskAlpha != 0)
                {
                    dst[dstRow + k] = src[srcRow + k];
                    dst[dstRow + k + 1] = src[srcRow + k + 1];
                    dst[dstRow + k + 2] = src[srcRow + k + 2];
                    dst[dstRow + k + 3] = maskAlpha;
                }
            }
        }
    }

    private static void ApplyResidualPatchRgba8(Span<byte> dst, Image patch, WolfDeltaHeader hdr)
    {
        if (patch.GetFormat() != Image.Format.Rgba8)
            patch.Convert(Image.Format.Rgba8);
        byte[] src = patch.GetData();
        ApplyResidualPatchRgba8(dst, src, hdr.CanvasWidth, hdr.PatchX, hdr.PatchY, hdr.PatchWidth, hdr.PatchHeight);
    }

    internal static void ApplyResidualPatchRgba8(
        Span<byte> dst,
        ReadOnlySpan<byte> src,
        int cw,
        int px,
        int py,
        int pw,
        int ph)
    {
        int rowBytes = pw * 4;
        if (Vector.IsHardwareAccelerated && rowBytes >= Vector<byte>.Count)
        {
            int vecBytes = Vector<byte>.Count;
            Vector<byte> one = Vector<byte>.One;
            Vector<byte> zero = Vector<byte>.Zero;
            for (int ry = 0; ry < ph; ry++)
            {
                int dstRowOffset = ((py + ry) * cw + px) * 4;
                int srcRowOffset = ry * rowBytes;
                Span<byte> dstRow = dst.Slice(dstRowOffset, rowBytes);
                ReadOnlySpan<byte> srcRow = src.Slice(srcRowOffset, rowBytes);

                int k = 0;
                for (; k <= rowBytes - vecBytes; k += vecBytes)
                {
                    var z = new Vector<byte>(srcRow.Slice(k));
                    Vector<byte> half = Vector.ShiftRightLogical(z, 1);
                    Vector<byte> signMask = zero - (z & one);
                    Vector<byte> diff = half ^ signMask;
                    var d = new Vector<byte>(dstRow.Slice(k));
                    (d + diff).CopyTo(dstRow.Slice(k));
                }
                for (; k < rowBytes; k++)
                {
                    int z = srcRow[k];
                    int diff = (z >> 1) ^ -(z & 1);
                    dstRow[k] = unchecked((byte)(dstRow[k] + diff));
                }
            }
            return;
        }

        for (int ry = 0; ry < ph; ry++)
        {
            int dstRow = ((py + ry) * cw + px) * 4;
            int srcRow = ry * rowBytes;
            for (int k = 0; k < rowBytes; k++)
            {
                int z = src[srcRow + k];
                int diff = (z >> 1) ^ -(z & 1);
                dst[dstRow + k] = unchecked((byte)(dst[dstRow + k] + diff));
            }
        }
    }

    private Image ApplyDeltaToOwnedImage(Image canvas, Image patch, WolfDeltaHeader hdr)
    {
        if (hdr.Mode == WolfDeltaHeader.ModeRectPatchOverBase)
        {
            if (canvas.GetFormat() != patch.GetFormat())
            {
                canvas.Convert(Image.Format.Rgba8);
                patch.Convert(Image.Format.Rgba8);
            }
            canvas.BlitRect(
                patch,
                new Rect2I(0, 0, hdr.PatchWidth, hdr.PatchHeight),
                new Vector2I(hdr.PatchX, hdr.PatchY));
        }
        else
        {
            if (canvas.GetFormat() != Image.Format.Rgba8)
                canvas.Convert(Image.Format.Rgba8);
            byte[] dst = canvas.GetData();
            if (hdr.Mode == WolfDeltaHeader.ModeMaskedPatchOverBase)
                ApplyMaskedPatchRgba8(dst, patch, hdr);
            else
                ApplyResidualPatchRgba8(dst, patch, hdr);
            canvas.SetData(hdr.CanvasWidth, hdr.CanvasHeight, false, Image.Format.Rgba8, dst);
        }
        return canvas;
    }

    private Image? ReadImageInternal(
        string name,
        int depth,
        uint? expectedCrc,
        string? ancestor0,
        string? ancestor1,
        string? ancestor2,
        out long entryGeneration,
        out string? error)
    {
        entryGeneration = 0;
        error = null;
        WolfDeltaHeader deltaHeader = default;
        bool isDelta = false;
        Entry entry;
        Image? patchOrFullImage;

        byte[]? rented = null;
        try
        {
            if (!TryReadAndDecodeEntry(name, out entry, out rented, out int size, out entryGeneration, out error))
            {
                return null;
            }
            if (expectedCrc.HasValue && entry.Crc != expectedCrc.Value)
            {
                error = PathRedactor.Redact(
                    $"media pack delta base CRC mismatch for {entry.Path}: expected {expectedCrc.Value:X8}, got {entry.Crc:X8}");
                return null;
            }

            ReadOnlySpan<byte> span = rented.AsSpan(0, size);
            if (WolfDeltaHeader.HasMagic(span))
            {
                if (depth >= WolfDeltaHeader.MaxDeltaDepth)
                {
                    error = PathRedactor.Redact($"delta chain exceeds maximum depth {WolfDeltaHeader.MaxDeltaDepth}: {entry.Path}");
                    return null;
                }
                if (MatchesAncestor(entry.Path, ancestor0, ancestor1, ancestor2))
                {
                    error = PathRedactor.Redact($"delta cycle detected at {entry.Path}");
                    return null;
                }
                if (!WolfDeltaHeader.TryParse(span, out deltaHeader, out string parseError))
                {
                    error = PathRedactor.Redact($"invalid delta header in {entry.Path}: {parseError}");
                    return null;
                }
                ReadOnlySpan<byte> patchSpan = span.Slice(deltaHeader.PatchOffset);
                patchOrFullImage = DecodeStandardImage(patchSpan, "", $"{entry.Path} (patch)", out error);
                if (patchOrFullImage == null)
                {
                    return null;
                }
                if (patchOrFullImage.GetWidth() != deltaHeader.PatchWidth
                    || patchOrFullImage.GetHeight() != deltaHeader.PatchHeight)
                {
                    int actualW = patchOrFullImage.GetWidth();
                    int actualH = patchOrFullImage.GetHeight();
                    patchOrFullImage.Dispose();
                    error = PathRedactor.Redact(
                        $"delta patch size mismatch in {entry.Path}: expected {deltaHeader.PatchWidth}x{deltaHeader.PatchHeight}, got {actualW}x{actualH}");
                    return null;
                }
                isDelta = true;
            }
            else
            {
                patchOrFullImage = DecodeStandardImage(span, Path.GetExtension(entry.Path), entry.Path, out error);
                if (patchOrFullImage == null)
                {
                    return null;
                }
                return patchOrFullImage;
            }
        }
        finally
        {
            ReturnBuffer(rented);
        }

        if (!isDelta || patchOrFullImage == null)
        {
            return null;
        }
        using Image deltaPatch = patchOrFullImage;

        // Resolve delta base strictly inside the open media.pak instance and verify its index CRC-32.
        Entry? baseEntry;
        lock (_gate)
        {
            if (_file == null)
            {
                error = "media pack is not open";
                return null;
            }
            if (!TryFind(deltaHeader.BasePath, out baseEntry) || baseEntry == null)
            {
                error = PathRedactor.Redact($"delta base not found in pack for {entry.Path}: {deltaHeader.BasePath}");
                return null;
            }
            if (baseEntry.Crc != deltaHeader.BaseCrc32)
            {
                error = PathRedactor.Redact(
                    $"delta base CRC mismatch for {entry.Path} -> {baseEntry.Path}: expected {deltaHeader.BaseCrc32:X8}, got {baseEntry.Crc:X8}");
                return null;
            }
        }

        if (string.Equals(baseEntry.Path, entry.Path, StringComparison.OrdinalIgnoreCase)
            || MatchesAncestor(baseEntry.Path, ancestor0, ancestor1, ancestor2))
        {
            error = PathRedactor.Redact($"delta cycle detected: {entry.Path} -> {baseEntry.Path}");
            return null;
        }

        string? nextA0 = depth == 0 ? entry.Path : ancestor0;
        string? nextA1 = depth == 1 ? entry.Path : ancestor1;
        string? nextA2 = depth == 2 ? entry.Path : ancestor2;

        string cacheKey = $"{baseEntry.Path}\0{baseEntry.Crc:X8}";
        CachedBaseLookup lookup = TryGetCachedBaseRgba8(
            cacheKey,
            deltaHeader.CanvasWidth,
            deltaHeader.CanvasHeight,
            deltaHeader.BaseCrc32,
            out byte[]? baseRgba8,
            out int cachedW,
            out int cachedH);

        if (lookup == CachedBaseLookup.DimensionMismatch)
        {
            error = PathRedactor.Redact(
                $"cached delta base size mismatch for {entry.Path}: expected {deltaHeader.CanvasWidth}x{deltaHeader.CanvasHeight}, got {cachedW}x{cachedH}");
            return null;
        }

        if (lookup == CachedBaseLookup.Miss)
        {
            Image? decodedBase = ReadImageInternal(
                baseEntry.Path,
                depth + 1,
                deltaHeader.BaseCrc32,
                nextA0,
                nextA1,
                nextA2,
                out long baseGeneration,
                out error);
            if (decodedBase == null)
            {
                return null;
            }
            if (decodedBase.GetWidth() != deltaHeader.CanvasWidth
                || decodedBase.GetHeight() != deltaHeader.CanvasHeight)
            {
                int baseW = decodedBase.GetWidth();
                int baseH = decodedBase.GetHeight();
                decodedBase.Dispose();
                error = PathRedactor.Redact(
                    $"delta base size mismatch for {entry.Path}: expected {deltaHeader.CanvasWidth}x{deltaHeader.CanvasHeight}, got {baseW}x{baseH}");
                return null;
            }

            long rgba8Bytes = (long)deltaHeader.CanvasWidth * deltaHeader.CanvasHeight * 4L;
            bool canCache = _baseImageCacheMaxSlots > 0
                && _baseImageCacheMaxBytes > 0
                && rgba8Bytes > 0
                && rgba8Bytes <= _baseImageCacheMaxBytes;

            if (!canCache)
            {
                return ApplyDeltaToOwnedImage(decodedBase, deltaPatch, deltaHeader);
            }

            if (decodedBase.GetFormat() != Image.Format.Rgba8)
            {
                decodedBase.Convert(Image.Format.Rgba8);
            }
            byte[] extracted = decodedBase.GetData();
            baseRgba8 = CacheBaseRgba8(
                cacheKey,
                deltaHeader.CanvasWidth,
                deltaHeader.CanvasHeight,
                deltaHeader.BaseCrc32,
                extracted,
                baseGeneration);

            if (deltaHeader.Mode == WolfDeltaHeader.ModeRectPatchOverBase)
            {
                // Cache miss already holds an unshared RGBA8 Image; blit directly to avoid an extra full-image copy.
                if (deltaPatch.GetFormat() != Image.Format.Rgba8)
                {
                    deltaPatch.Convert(Image.Format.Rgba8);
                }
                decodedBase.BlitRect(
                    deltaPatch,
                    new Rect2I(0, 0, deltaHeader.PatchWidth, deltaHeader.PatchHeight),
                    new Vector2I(deltaHeader.PatchX, deltaHeader.PatchY));
                return decodedBase;
            }

            decodedBase.Dispose();
        }

        if (baseRgba8 == null)
        {
            error = PathRedactor.Redact($"delta base cache returned empty buffer for {entry.Path}");
            return null;
        }

        if (deltaHeader.Mode == WolfDeltaHeader.ModeRectPatchOverBase)
        {
            Image canvas = Image.CreateFromData(
                deltaHeader.CanvasWidth,
                deltaHeader.CanvasHeight,
                false,
                Image.Format.Rgba8,
                baseRgba8);
            if (deltaPatch.GetFormat() != Image.Format.Rgba8)
            {
                deltaPatch.Convert(Image.Format.Rgba8);
            }
            canvas.BlitRect(
                deltaPatch,
                new Rect2I(0, 0, deltaHeader.PatchWidth, deltaHeader.PatchHeight),
                new Vector2I(deltaHeader.PatchX, deltaHeader.PatchY));
            return canvas;
        }

        int canvasBytes = checked(deltaHeader.CanvasWidth * deltaHeader.CanvasHeight * 4);
        byte[]? scratch = null;
        try
        {
            scratch = RentBuffer(canvasBytes);
            Span<byte> dstSpan = scratch.AsSpan(0, canvasBytes);
            baseRgba8.AsSpan(0, canvasBytes).CopyTo(dstSpan);
            if (deltaHeader.Mode == WolfDeltaHeader.ModeMaskedPatchOverBase)
            {
                ApplyMaskedPatchRgba8(dstSpan, deltaPatch, deltaHeader);
            }
            else
            {
                ApplyResidualPatchRgba8(dstSpan, deltaPatch, deltaHeader);
            }
            Image canvas = Image.CreateFromData(
                deltaHeader.CanvasWidth,
                deltaHeader.CanvasHeight,
                false,
                Image.Format.Rgba8,
                dstSpan);
            return canvas;
        }
        finally
        {
            ReturnBuffer(scratch);
        }
    }

    internal static bool AreImageDimensionsWithinCap(long width, long height)
    {
        if (width <= 0 || height <= 0)
            return false;
        if (width > MaxDecodedImageDimension || height > MaxDecodedImageDimension)
            return false;
        return width * height <= MaxDecodedImagePixels;
    }

    internal static bool TryValidateImageHeaderDimensions(ReadOnlySpan<byte> span, string format, out string error)
    {
        error = "";
        string fmt = (format ?? "").TrimStart('.').ToLowerInvariant();
        switch (fmt)
        {
            case "png":
                if (span.Length < 24
                    || span[0] != 0x89 || span[1] != 0x50 || span[2] != 0x4E || span[3] != 0x47
                    || span[4] != 0x0D || span[5] != 0x0A || span[6] != 0x1A || span[7] != 0x0A
                    || span[12] != (byte)'I' || span[13] != (byte)'H' || span[14] != (byte)'D' || span[15] != (byte)'R')
                {
                    error = "corrupt or truncated png header";
                    return false;
                }
                uint pngW = BinaryPrimitives.ReadUInt32BigEndian(span.Slice(16, 4));
                uint pngH = BinaryPrimitives.ReadUInt32BigEndian(span.Slice(20, 4));
                if (!AreImageDimensionsWithinCap(pngW, pngH))
                {
                    error = $"exceeds dimension/pixel cap ({pngW}x{pngH})";
                    return false;
                }
                return true;

            case "webp":
                if (span.Length < 20
                    || span[0] != (byte)'R' || span[1] != (byte)'I' || span[2] != (byte)'F' || span[3] != (byte)'F'
                    || span[8] != (byte)'W' || span[9] != (byte)'E' || span[10] != (byte)'B' || span[11] != (byte)'P')
                {
                    error = "corrupt or truncated webp RIFF header";
                    return false;
                }
                long webpW;
                long webpH;
                if (span[12] == (byte)'V' && span[13] == (byte)'P' && span[14] == (byte)'8' && span[15] == (byte)'X')
                {
                    if (span.Length < 30)
                    {
                        error = "truncated webp VP8X header";
                        return false;
                    }
                    webpW = (long)(span[24] | (span[25] << 8) | (span[26] << 16)) + 1L;
                    webpH = (long)(span[27] | (span[28] << 8) | (span[29] << 16)) + 1L;
                }
                else if (span[12] == (byte)'V' && span[13] == (byte)'P' && span[14] == (byte)'8' && span[15] == (byte)'L')
                {
                    if (span.Length < 25 || span[20] != 0x2F)
                    {
                        error = "corrupt or truncated webp VP8L header";
                        return false;
                    }
                    uint bits = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(21, 4));
                    webpW = (bits & 0x3FFFu) + 1L;
                    webpH = ((bits >> 14) & 0x3FFFu) + 1L;
                }
                else if (span[12] == (byte)'V' && span[13] == (byte)'P' && span[14] == (byte)'8' && span[15] == (byte)' ')
                {
                    if (span.Length < 30
                        || (span[20] & 0x01) != 0
                        || span[23] != 0x9D || span[24] != 0x01 || span[25] != 0x2A)
                    {
                        error = "corrupt or truncated webp VP8 header";
                        return false;
                    }
                    webpW = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(26, 2)) & 0x3FFF;
                    webpH = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(28, 2)) & 0x3FFF;
                }
                else
                {
                    error = "unsupported or corrupt webp chunk header";
                    return false;
                }
                if (!AreImageDimensionsWithinCap(webpW, webpH))
                {
                    error = $"exceeds dimension/pixel cap ({webpW}x{webpH})";
                    return false;
                }
                return true;

            case "jpg":
            case "jpeg":
                if (span.Length < 4 || span[0] != 0xFF || span[1] != 0xD8)
                {
                    error = "corrupt or truncated jpeg SOI header";
                    return false;
                }
                int pos = 2;
                while (pos < span.Length)
                {
                    if (span[pos] != 0xFF)
                    {
                        error = "corrupt jpeg marker stream";
                        return false;
                    }
                    while (pos < span.Length && span[pos] == 0xFF)
                        pos++;
                    if (pos >= span.Length)
                    {
                        error = "truncated jpeg marker header";
                        return false;
                    }
                    byte marker = span[pos++];
                    if (marker == 0x00)
                    {
                        error = "corrupt jpeg marker";
                        return false;
                    }
                    if (marker == 0x01 || marker == 0xD8 || (marker >= 0xD0 && marker <= 0xD7))
                    {
                        continue;
                    }
                    if (marker == 0xD9 || marker == 0xDA)
                    {
                        error = "jpeg missing start-of-frame header";
                        return false;
                    }
                    if (pos + 2 > span.Length)
                    {
                        error = "truncated jpeg segment length";
                        return false;
                    }
                    int segLen = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(pos, 2));
                    if (segLen < 2)
                    {
                        error = "corrupt jpeg segment length";
                        return false;
                    }
                    bool isSof = (marker >= 0xC0 && marker <= 0xC3)
                        || (marker >= 0xC5 && marker <= 0xC7)
                        || (marker >= 0xC9 && marker <= 0xCB)
                        || (marker >= 0xCD && marker <= 0xCF);
                    if (isSof)
                    {
                        if (segLen < 7 || pos + 7 > span.Length)
                        {
                            error = "truncated jpeg SOF header";
                            return false;
                        }
                        ushort jpgH = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(pos + 3, 2));
                        ushort jpgW = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(pos + 5, 2));
                        if (!AreImageDimensionsWithinCap(jpgW, jpgH))
                        {
                            error = $"exceeds dimension/pixel cap ({jpgW}x{jpgH})";
                            return false;
                        }
                        return true;
                    }
                    if (pos + segLen > span.Length)
                    {
                        error = "truncated jpeg segment payload";
                        return false;
                    }
                    pos += segLen;
                }
                error = "truncated jpeg header before SOF";
                return false;

            case "bmp":
                if (span.Length < 18 || span[0] != (byte)'B' || span[1] != (byte)'M')
                {
                    error = "corrupt or truncated bmp header";
                    return false;
                }
                uint dibSize = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(14, 4));
                long bmpW;
                long bmpH;
                if (dibSize >= 40)
                {
                    if (span.Length < 26)
                    {
                        error = "truncated bmp BITMAPINFOHEADER";
                        return false;
                    }
                    int rawW = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(18, 4));
                    int rawH = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(22, 4));
                    bmpW = rawW;
                    bmpH = rawH == int.MinValue ? (long)int.MaxValue + 1 : Math.Abs(rawH);
                }
                else if (dibSize == 12)
                {
                    if (span.Length < 22)
                    {
                        error = "truncated bmp BITMAPCOREHEADER";
                        return false;
                    }
                    bmpW = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(18, 2));
                    bmpH = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(20, 2));
                }
                else
                {
                    error = $"unsupported bmp DIB header size ({dibSize})";
                    return false;
                }
                if (!AreImageDimensionsWithinCap(bmpW, bmpH))
                {
                    error = $"exceeds dimension/pixel cap ({bmpW}x{bmpH})";
                    return false;
                }
                return true;

            case "tga":
                if (span.Length < 18)
                {
                    error = "truncated tga header";
                    return false;
                }
                ushort tgaW = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(12, 2));
                ushort tgaH = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(14, 2));
                if (!AreImageDimensionsWithinCap(tgaW, tgaH))
                {
                    error = $"exceeds dimension/pixel cap ({tgaW}x{tgaH})";
                    return false;
                }
                return true;

            default:
                error = $"unsupported image format ({fmt})";
                return false;
        }
    }

    private static bool ValidateHeaderDimensionsBeforeDecode(ReadOnlySpan<byte> span, string format, string label, out string? error)
    {
        if (!TryValidateImageHeaderDimensions(span, format, out string dimError))
        {
            error = PathRedactor.Redact($"image {label} ({format}) {dimError}");
            return false;
        }
        error = null;
        return true;
    }

    private static Image? DecodeStandardImage(ReadOnlySpan<byte> span, string fallbackExtension, string label, out string? error)
    {
        string format = SniffImageFormat(span, fallbackExtension);
        if (!ValidateHeaderDimensionsBeforeDecode(span, format, label, out error))
        {
            return null;
        }
        var image = new Image();
        Error err = format switch
        {
            "png" => image.LoadPngFromBuffer(span),
            "jpg" or "jpeg" => image.LoadJpgFromBuffer(span),
            "webp" => image.LoadWebpFromBuffer(span),
            "bmp" => image.LoadBmpFromBuffer(span),
            "tga" => image.LoadTgaFromBuffer(span),
            _ => Error.FileUnrecognized
        };
        if (err != Error.Ok)
        {
            image.Dispose();
            error = PathRedactor.Redact($"failed to decode image {label} ({format}): {err}");
            return null;
        }
        int width = image.GetWidth();
        int height = image.GetHeight();
        if (!AreImageDimensionsWithinCap(width, height))
        {
            image.Dispose();
            error = PathRedactor.Redact($"decoded image {label} ({format}) exceeds dimension/pixel cap ({width}x{height})");
            return null;
        }
        error = null;
        return image;
    }

    private enum CachedBaseLookup
    {
        Miss,
        Hit,
        DimensionMismatch
    }

    private CachedBaseLookup TryGetCachedBaseRgba8(
        string cacheKey,
        int expectedWidth,
        int expectedHeight,
        uint expectedCrc,
        out byte[]? rgba8Data,
        out int actualWidth,
        out int actualHeight)
    {
        rgba8Data = null;
        actualWidth = 0;
        actualHeight = 0;
        if (_baseImageCacheMaxSlots <= 0 || _baseImageCacheMaxBytes <= 0)
            return CachedBaseLookup.Miss;

        lock (_baseCacheGate)
        {
            if (!_baseImageMap.TryGetValue(cacheKey, out LinkedListNode<BaseImageCacheEntry>? node))
                return CachedBaseLookup.Miss;

            BaseImageCacheEntry entry = node.Value;
            if (entry.Width != expectedWidth || entry.Height != expectedHeight || entry.Crc != expectedCrc)
            {
                actualWidth = entry.Width;
                actualHeight = entry.Height;
                return CachedBaseLookup.DimensionMismatch;
            }

            _baseImageLru.Remove(node);
            _baseImageLru.AddLast(node);
            rgba8Data = entry.Rgba8Data;
            return CachedBaseLookup.Hit;
        }
    }

    private byte[] CacheBaseRgba8(
        string cacheKey,
        int width,
        int height,
        uint crc,
        byte[] rgba8Data,
        long expectedGeneration)
    {
        long imgBytes = rgba8Data.LongLength;
        if (_baseImageCacheMaxSlots <= 0 || _baseImageCacheMaxBytes <= 0 || imgBytes <= 0 || imgBytes > _baseImageCacheMaxBytes)
            return rgba8Data;

        lock (_baseCacheGate)
        {
            if (expectedGeneration != Volatile.Read(ref _packGeneration))
            {
                return rgba8Data;
            }
            if (_baseImageMap.TryGetValue(cacheKey, out LinkedListNode<BaseImageCacheEntry>? existing))
            {
                _baseImageLru.Remove(existing);
                _baseImageLru.AddLast(existing);
                return existing.Value.Rgba8Data;
            }

            var entry = new BaseImageCacheEntry
            {
                Key = cacheKey,
                Width = width,
                Height = height,
                Crc = crc,
                Rgba8Data = rgba8Data,
                Bytes = imgBytes
            };
            LinkedListNode<BaseImageCacheEntry> node = _baseImageLru.AddLast(entry);
            _baseImageMap[cacheKey] = node;
            _baseImageCacheBytes += imgBytes;

            while (_baseImageLru.Count > _baseImageCacheMaxSlots || _baseImageCacheBytes > _baseImageCacheMaxBytes)
            {
                LinkedListNode<BaseImageCacheEntry>? oldest = _baseImageLru.First;
                if (oldest == null)
                    break;
                _baseImageLru.RemoveFirst();
                _baseImageMap.Remove(oldest.Value.Key);
                _baseImageCacheBytes = Math.Max(0L, _baseImageCacheBytes - oldest.Value.Bytes);
            }

            return rgba8Data;
        }
    }

    private void ClearBaseImageCache(bool incrementGeneration = false)
    {
        lock (_baseCacheGate)
        {
            if (incrementGeneration)
            {
                Interlocked.Increment(ref _packGeneration);
            }
            _baseImageLru.Clear();
            _baseImageMap.Clear();
            _baseImageCacheBytes = 0;
        }
    }

    /// <summary>
    /// Decodes one packed audio entry directly via a pooled byte buffer so large BGM tracks
    /// do not churn the .NET LOH or cross the GDScript boundary as PackedByteArray copies.
    /// </summary>
    public AudioStream? ReadAudioStream(string name)
    {
        AudioStream? stream = ReadAudioStream(name, out string? error);
        SetLastError(error ?? "");
        return stream;
    }

    /// <summary>
    /// Thread-safe audio decode overload that reports any failure through <paramref name="error"/>
    /// without mutating <see cref="LastError"/>.
    /// </summary>
    public AudioStream? ReadAudioStream(string name, out string? error)
    {
        error = null;
        byte[]? rented = null;
        try
        {
            if (!TryReadAndDecodeEntry(name, out Entry entry, out rented, out int size, out _, out error))
            {
                return null;
            }

            ReadOnlySpan<byte> span = rented.AsSpan(0, size);
            string format = SniffAudioFormat(span, Path.GetExtension(entry.Path));
            AudioStream? stream = format switch
            {
                "ogg" => AudioStreamOggVorbis.LoadFromBuffer(span),
                "mp3" => AudioStreamMP3.LoadFromBuffer(span),
                "wav" => LoadWavFromBuffer(span),
                _ => null
            };
            if (stream == null)
            {
                error = PathRedactor.Redact($"failed to decode audio {entry.Path} ({format})");
                return null;
            }
            return stream;
        }
        finally
        {
            ReturnBuffer(rented);
        }
    }

    private bool TryReadAndDecodeEntry(string name, out Entry entry, out byte[]? rented, out int size, out long generation, out string? error)
    {
        entry = null!;
        rented = null;
        size = 0;
        generation = 0;
        error = null;

        byte[]? buf = null;
        try
        {
            lock (_gate)
            {
                if (_file == null)
                {
                    error = "media pack is not open";
                    return false;
                }
                generation = _packGeneration;
                if (!TryFind(name, out Entry? found) || found == null)
                {
                    return false;
                }
                if (!IsEntryWithinFile(found, _file.Length))
                {
                    error = PathRedactor.Redact($"{found.Path} exceeds maximum readable entry size");
                    return false;
                }
                size = (int)found.Size;
                if (size <= 0)
                {
                    error = PathRedactor.Redact($"media pack entry {found.Path} is empty");
                    return false;
                }

                buf = RentBuffer(size);
                _file.Position = (long)found.Offset;
                _file.ReadExactly(buf.AsSpan(0, size));
                entry = found;
            }

            Span<byte> span = buf.AsSpan(0, size);
            XorBytes(span, entry.Offset);
            uint actual = Crc32(span);
            if (actual != entry.Crc)
            {
                error = PathRedactor.Redact($"media pack CRC mismatch for {entry.Path}: expected {entry.Crc:X8}, got {actual:X8}");
                return false;
            }

            rented = buf;
            buf = null;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException or ArgumentException)
        {
            error = PathRedactor.Redact(ex.Message);
            return false;
        }
        finally
        {
            ReturnBuffer(buf);
        }
    }

    private void SetLastError(string error)
    {
        string safeError = PathRedactor.Redact(error);
        lock (_gate)
        {
            _lastError = safeError;
        }
    }

    private static bool IsEntryWithinFile(Entry entry, long fileLength)
    {
        if (fileLength < 0)
            return false;
        ulong len = (ulong)fileLength;
        return entry.Size <= MaxEntryBytes && entry.Offset <= len && entry.Size <= len - entry.Offset;
    }

    /// <summary>
    /// Clamps truncated RIFF/chunk sizes to the actual buffer length so retail WAV files with
    /// off-by-few-bytes headers decode without triggering Godot's native truncation warning path.
    /// Returns null when the input header already fits within <paramref name="span"/> (zero copy).
    /// </summary>
    internal static byte[]? TrySanitizeTruncatedWav(ReadOnlySpan<byte> span)
    {
        if (span.Length < 12)
            return null;
        if (span[0] != (byte)'R' || span[1] != (byte)'I' || span[2] != (byte)'F' || span[3] != (byte)'F'
            || span[8] != (byte)'W' || span[9] != (byte)'A' || span[10] != (byte)'V' || span[11] != (byte)'E')
        {
            return null;
        }

        uint maxRiffSize = (uint)(span.Length - 8);
        uint riffSize = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(4, 4));
        bool needsClamp = riffSize > maxRiffSize;

        if (!needsClamp)
        {
            int pos = 12;
            while (pos + 8 <= span.Length)
            {
                uint chunkSize = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(pos + 4, 4));
                long avail = (long)span.Length - (pos + 8);
                if (chunkSize > avail)
                {
                    needsClamp = true;
                    break;
                }
                long nextPos = (long)pos + 8L + chunkSize + ((chunkSize & 1u) != 0 ? 1L : 0L);
                if (nextPos > span.Length || nextPos <= pos)
                    break;
                pos = (int)nextPos;
            }
        }

        if (!needsClamp)
            return null;

        byte[] copy = span.ToArray();
        if (riffSize > maxRiffSize)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(copy.AsSpan(4, 4), maxRiffSize);
        }

        int writePos = 12;
        while (writePos + 8 <= copy.Length)
        {
            uint chunkSize = BinaryPrimitives.ReadUInt32LittleEndian(copy.AsSpan(writePos + 4, 4));
            uint avail = (uint)(copy.Length - (writePos + 8));
            if (chunkSize > avail)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(copy.AsSpan(writePos + 4, 4), avail);
                break;
            }
            long nextPos = (long)writePos + 8L + chunkSize + ((chunkSize & 1u) != 0 ? 1L : 0L);
            if (nextPos > copy.Length || nextPos <= writePos)
                break;
            writePos = (int)nextPos;
        }
        return copy;
    }

    internal static AudioStream? LoadWavFromBuffer(ReadOnlySpan<byte> span)
    {
        byte[]? sanitized = TrySanitizeTruncatedWav(span);
        ReadOnlySpan<byte> effective = sanitized != null ? sanitized.AsSpan() : span;
        // Local options dictionary avoids racing with Dispose() on another thread.
        using var options = new Godot.Collections.Dictionary();
        return AudioStreamWav.LoadFromBuffer(effective, options);
    }

    private byte[] RentBuffer(int size)
    {
        if (size <= SharedPoolMaxBytes)
            return ArrayPool<byte>.Shared.Rent(size);

        if (size <= LargePoolMaxBytes)
        {
            lock (_largePoolGate)
            {
                int bestIndex = -1;
                int bestLen = int.MaxValue;
                for (int i = 0; i < _largeBufferPool.Length; i++)
                {
                    byte[]? candidate = _largeBufferPool[i];
                    if (candidate != null && candidate.Length >= size && candidate.Length < bestLen)
                    {
                        bestIndex = i;
                        bestLen = candidate.Length;
                    }
                }
                if (bestIndex >= 0)
                {
                    byte[] reused = _largeBufferPool[bestIndex]!;
                    _largeBufferPool[bestIndex] = null;
                    return reused;
                }
            }
        }
        return new byte[size];
    }

    private void ReturnBuffer(byte[]? buf)
    {
        if (buf == null || buf.Length == 0)
            return;
        if (buf.Length <= SharedPoolMaxBytes)
        {
            ArrayPool<byte>.Shared.Return(buf);
            return;
        }
        if (buf.Length <= LargePoolMaxBytes)
        {
            lock (_largePoolGate)
            {
                int emptyIndex = -1;
                int smallestIndex = -1;
                int smallestLen = int.MaxValue;
                for (int i = 0; i < _largeBufferPool.Length; i++)
                {
                    byte[]? slot = _largeBufferPool[i];
                    if (slot == null)
                    {
                        emptyIndex = i;
                        break;
                    }
                    if (slot.Length < smallestLen)
                    {
                        smallestLen = slot.Length;
                        smallestIndex = i;
                    }
                }
                if (emptyIndex >= 0)
                {
                    _largeBufferPool[emptyIndex] = buf;
                }
                else if (smallestIndex >= 0 && buf.Length > smallestLen)
                {
                    _largeBufferPool[smallestIndex] = buf;
                }
            }
        }
    }

    private void ClearLargeBufferPool()
    {
        lock (_largePoolGate)
        {
            Array.Clear(_largeBufferPool, 0, _largeBufferPool.Length);
        }
    }

    internal static string SniffAudioFormat(ReadOnlySpan<byte> bytes, string fallbackExtension)
    {
        if (bytes.Length >= 4
            && bytes[0] == 0x4F && bytes[1] == 0x67 && bytes[2] == 0x67 && bytes[3] == 0x53)
        {
            return "ogg";
        }
        if (bytes.Length >= 12
            && bytes[0] == 0x52 && bytes[1] == 0x49 && bytes[2] == 0x46 && bytes[3] == 0x46
            && bytes[8] == 0x57 && bytes[9] == 0x41 && bytes[10] == 0x56 && bytes[11] == 0x45)
        {
            return "wav";
        }
        if (bytes.Length >= 3 && bytes[0] == 0x49 && bytes[1] == 0x44 && bytes[2] == 0x33)
        {
            return "mp3";
        }
        if (bytes.Length >= 2 && bytes[0] == 0xFF && (bytes[1] & 0xE0) == 0xE0)
        {
            return "mp3";
        }
        return fallbackExtension.TrimStart('.').ToLowerInvariant();
    }

    internal static string SniffImageFormat(ReadOnlySpan<byte> bytes, string fallbackExtension)
    {
        if (bytes.Length >= 12
            && bytes[0] == 0x52 && bytes[1] == 0x49 && bytes[2] == 0x46 && bytes[3] == 0x46
            && bytes[8] == 0x57 && bytes[9] == 0x45 && bytes[10] == 0x42 && bytes[11] == 0x50)
        {
            return "webp";
        }
        if (bytes.Length >= 8 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47)
        {
            return "png";
        }
        if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
        {
            return "jpg";
        }
        if (bytes.Length >= 2 && bytes[0] == 0x42 && bytes[1] == 0x4D)
        {
            return "bmp";
        }
        return fallbackExtension.TrimStart('.').ToLowerInvariant();
    }

    private bool ParseIndex(ReadOnlySpan<byte> index, uint count, ulong indexOffset, out string error)
    {
        error = "";
        _entries.Clear();
        _dirs.Clear();
        int cursor = 0;
        for (uint number = 0; number < count; number++)
        {
            if (index.Length - cursor < IndexFixed)
            {
                error = $"media pack entry {number} is truncated";
                return false;
            }
            int pathLength = BinaryPrimitives.ReadUInt16LittleEndian(index.Slice(cursor, 2));
            ulong offset = BinaryPrimitives.ReadUInt64LittleEndian(index.Slice(cursor + 2, 8));
            ulong size = BinaryPrimitives.ReadUInt64LittleEndian(index.Slice(cursor + 10, 8));
            uint crc = BinaryPrimitives.ReadUInt32LittleEndian(index.Slice(cursor + 18, 4));
            cursor += IndexFixed;
            if (pathLength < 0 || cursor > index.Length - pathLength)
            {
                error = $"media pack entry {number} has a truncated path";
                return false;
            }
            string path;
            try
            {
                path = StrictUtf8.GetString(index.Slice(cursor, pathLength));
            }
            catch (DecoderFallbackException)
            {
                error = $"media pack entry {number} has invalid UTF-8 in path";
                return false;
            }
            cursor += pathLength;
            if (!IsValidPath(path))
            {
                error = $"media pack entry {number} has an invalid path";
                return false;
            }
            if (_entries.ContainsKey(path))
            {
                error = $"media pack has a duplicate path: {path}";
                return false;
            }
            if (offset < HeaderSize || (offset & (DataAlignment - 1)) != 0)
            {
                error = $"media pack entry {path} has an invalid offset";
                return false;
            }
            if (size > MaxEntryBytes || size > indexOffset || offset > indexOffset - size)
            {
                error = $"media pack entry {path} has invalid size or extends past the index";
                return false;
            }
            _entries[path] = new Entry { Path = path, Offset = offset, Size = size, Crc = crc };
            int slash = path.IndexOf('/');
            while (slash > 0)
            {
                _dirs.Add(path[..slash]);
                slash = path.IndexOf('/', slash + 1);
            }
        }
        if (cursor != index.Length)
        {
            error = $"media pack index has {index.Length - cursor} trailing byte(s)";
            return false;
        }
        return true;
    }

    private bool TryFind(string name, out Entry? entry)
    {
        entry = null;
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }
        string lookup = name.Trim();
        if (lookup.Contains('\\'))
        {
            lookup = lookup.Replace('\\', '/');
        }
        if (_entries.TryGetValue(lookup, out entry))
        {
            return true;
        }
        if (HasExtension(lookup))
        {
            return false;
        }
        foreach (string extension in ProbeExtensions)
        {
            if (_entries.TryGetValue(lookup + "." + extension, out entry))
            {
                return true;
            }
        }
        return false;
    }

    private static bool HasExtension(string path)
    {
        int slash = path.LastIndexOf('/');
        int dot = path.LastIndexOf('.');
        return dot > slash && dot >= 0;
    }

    private static bool IsValidPath(string path)
    {
        if (path.Length == 0 || path.Length > ushort.MaxValue)
        {
            return false;
        }
        if (path.Contains('\0') || path.Contains('\\') || path.Contains(':') || path.StartsWith('/'))
        {
            return false;
        }
        foreach (string segment in path.Split('/'))
        {
            if (segment.Length == 0 || segment == "." || segment == "..")
            {
                return false;
            }
        }
        return true;
    }

    internal static uint Crc32(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFF_FFFFu;
        int i = 0;
        uint[] tables = CrcTables;
        while (i + 8 <= data.Length)
        {
            uint lo = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(i, 4)) ^ crc;
            uint hi = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(i + 4, 4));
            crc = tables[7 * 256 + (lo & 0xFF)]
                ^ tables[6 * 256 + ((lo >> 8) & 0xFF)]
                ^ tables[5 * 256 + ((lo >> 16) & 0xFF)]
                ^ tables[4 * 256 + (lo >> 24)]
                ^ tables[3 * 256 + (hi & 0xFF)]
                ^ tables[2 * 256 + ((hi >> 8) & 0xFF)]
                ^ tables[1 * 256 + ((hi >> 16) & 0xFF)]
                ^ tables[0 * 256 + (hi >> 24)];
            i += 8;
        }
        while (i < data.Length)
        {
            crc = tables[(crc ^ data[i]) & 0xFF] ^ (crc >> 8);
            i++;
        }
        return crc ^ 0xFFFF_FFFFu;
    }

    private static uint[] BuildCrcTables()
    {
        uint[] tables = new uint[8 * 256];
        for (uint index = 0; index < 256; index++)
        {
            uint value = index;
            for (int bit = 0; bit < 8; bit++)
            {
                value = (value & 1) != 0 ? (value >> 1) ^ 0xEDB8_8320u : value >> 1;
            }
            tables[index] = value;
        }
        for (int slice = 1; slice < 8; slice++)
        {
            int prevBase = (slice - 1) * 256;
            int curBase = slice * 256;
            for (int index = 0; index < 256; index++)
            {
                uint prev = tables[prevBase + index];
                tables[curBase + index] = (prev >> 8) ^ tables[prev & 0xFF];
            }
        }
        return tables;
    }

    private static ulong[] BuildSeedWords()
    {
        var words = new ulong[Seed.Length / 8];
        for (int i = 0; i < words.Length; i++)
        {
            words[i] = BinaryPrimitives.ReadUInt64LittleEndian(Seed.AsSpan(i * 8, 8));
        }
        return words;
    }

    internal static void XorBytes(Span<byte> bytes, ulong offset)
    {
        int done = 0;
        ulong currentBlock = ulong.MaxValue;
        Span<byte> stream = stackalloc byte[StreamBlockSize];
        while (done < bytes.Length)
        {
            ulong absolute = unchecked(offset + (ulong)done);
            ulong block = absolute / StreamBlockSize;
            int within = (int)(absolute % StreamBlockSize);
            if (block != currentBlock)
            {
                WriteStreamBlock(block, stream);
                currentBlock = block;
            }
            int take = Math.Min(StreamBlockSize - within, bytes.Length - done);
            int index = 0;
            while (index + 8 <= take)
            {
                ulong dataWord = Unsafe.ReadUnaligned<ulong>(ref bytes[done + index]);
                ulong keyWord = Unsafe.ReadUnaligned<ulong>(ref stream[within + index]);
                Unsafe.WriteUnaligned(ref bytes[done + index], dataWord ^ keyWord);
                index += 8;
            }
            while (index < take)
            {
                bytes[done + index] ^= stream[within + index];
                index++;
            }
            done += take;
        }
    }

    private static void WriteStreamBlock(ulong block, Span<byte> output)
    {
        ulong state = unchecked(block * Golden);
        ulong[] seedWords = SeedWords;
        for (int i = 0; i < seedWords.Length; i++)
        {
            state = unchecked((state + seedWords[i]) * Golden);
            state ^= state >> 29;
        }
        for (int offset = 0; offset < StreamBlockSize; offset += 8)
        {
            state = unchecked(state + Golden);
            ulong value = state;
            value = unchecked((value ^ (value >> 30)) * 0xBF58_476D_1CE4_E5B9UL);
            value = unchecked((value ^ (value >> 27)) * 0x94D0_49BB_1331_11EBUL);
            value ^= value >> 31;
            BinaryPrimitives.WriteUInt64LittleEndian(output.Slice(offset, 8), value);
        }
    }
}
