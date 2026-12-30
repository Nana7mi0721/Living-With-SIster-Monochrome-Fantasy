using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace Lwsmf.Core;

public sealed partial class ModVfs : IDisposable
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly Encoding Cp932Strict = InitStrictCodePage(932);
    private static readonly Encoding GbkStrict = InitStrictCodePage(936);
    private static readonly Encoding EucKrStrict = InitStrictCodePage(949);
    private static readonly Encoding Cp932Lossy = InitLossyCodePage(932);

    private const int MaxScriptHashCacheEntries = 512;

    public string ResolveTextureKey(string rawPath)
    {
        lock (_gate)
        {
            FileRecord? rec = ResolveTextureRecordUnsafe(rawPath);
            return rec?.LogicalPath ?? "";
        }
    }

    public string ResolveAudioKey(string rawPath)
    {
        lock (_gate)
        {
            FileRecord? rec = ResolveAudioRecordUnsafe(rawPath);
            return rec?.LogicalPath ?? "";
        }
    }

    public string ResolveTextureSourceName(string rawPath)
    {
        lock (_gate)
        {
            FileRecord? rec = ResolveTextureRecordUnsafe(rawPath);
            if (rec == null) return "";
            return string.IsNullOrWhiteSpace(rec.Source.ModName) ? rec.Source.ModId : rec.Source.ModName;
        }
    }

    public string ResolveAudioSourceName(string rawPath)
    {
        lock (_gate)
        {
            FileRecord? rec = ResolveAudioRecordUnsafe(rawPath);
            if (rec == null) return "";
            return string.IsNullOrWhiteSpace(rec.Source.ModName) ? rec.Source.ModId : rec.Source.ModName;
        }
    }

    public long GetEntrySize(string rawPath)
    {
        string key = NormalizeLogicalPath(rawPath, isDirectory: false);
        if (key.Length == 0)
            return 0;
        lock (_gate)
        {
            return _files.TryGetValue(key, out FileRecord? rec) ? rec.SizeBytes : 0;
        }
    }

    public long GetAudioEntrySize(string rawPath)
    {
        lock (_gate)
        {
            FileRecord? rec = ResolveAudioRecordUnsafe(rawPath);
            return rec?.SizeBytes ?? 0;
        }
    }

    public byte[]? ReadBytes(string rawPath)
    {
        string key = NormalizeLogicalPath(rawPath, isDirectory: false);
        if (key.Length == 0)
            return null;
        FileRecord? rec;
        lock (_gate)
        {
            if (!_files.TryGetValue(key, out rec))
                return null;
        }
        return ReadRecordBytes(rec);
    }

    /// <summary>
    /// Reads an external text file (for WOLF op 122 mode=0x0500) with UTF-8 strict (BOM stripped)
    /// and CP932/GBK/EUC-KR fallback decoding, normalizing line endings to LF.
    /// Returns null for invalid paths (e.g. containing newlines) or missing entries.
    /// </summary>
    public string? ReadTextFile(string rawPath) => ReadTextFile(rawPath, MaxEntryReadBytes);

    public string? ReadTextFile(string rawPath, long maxBytes)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
            return null;
        if (maxBytes <= 0 || maxBytes > MaxEntryReadBytes)
            maxBytes = MaxEntryReadBytes;
        for (int i = 0; i < rawPath.Length; i++)
        {
            char c = rawPath[i];
            if (c == '\r' || c == '\n' || c == '\0' || c < 0x20)
                return null;
        }
        string key = NormalizeLogicalPath(rawPath, isDirectory: false);
        if (key.Length == 0)
            return null;
        FileRecord? rec;
        lock (_gate)
        {
            if (!_files.TryGetValue(key, out rec))
                return null;
        }
        if (rec.SizeBytes < 0 || rec.SizeBytes > maxBytes)
            return null;
        byte[]? bytes = ReadRecordBytes(rec, maxBytes);
        if (bytes == null)
            return null;
        return DecodeTextBytes(bytes);
    }

    public static string DecodeTextBytes(byte[] bytes)
    {
        if (bytes == null || bytes.Length == 0)
            return "";

        int offset = 0;
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            offset = 3;

        string decoded;
        try
        {
            decoded = StrictUtf8.GetString(bytes, offset, bytes.Length - offset);
        }
        catch (DecoderFallbackException)
        {
            decoded = DecodeNonUtf8Fallback(bytes, offset);
        }

        if (decoded.Contains('\r'))
            decoded = decoded.Replace("\r\n", "\n").Replace('\r', '\n');
        return decoded;
    }

    public bool TryReadTextureBytes(string rawPath, Func<int, byte[]> rentBuffer, Action<byte[]> returnBuffer, out byte[]? buffer, out int length, out string resolvedExt, out string resolvedKey)
    {
        buffer = null;
        length = 0;
        resolvedExt = "";
        resolvedKey = "";
        FileRecord? rec;
        lock (_gate)
        {
            rec = ResolveTextureRecordUnsafe(rawPath);
        }
        if (rec == null)
            return false;
        resolvedExt = rec.Extension;
        resolvedKey = rec.LogicalPath;
        return TryReadRecordIntoBuffer(rec, rentBuffer, returnBuffer, out buffer, out length);
    }

    public bool TryReadAudioBytes(string rawPath, Func<int, byte[]> rentBuffer, Action<byte[]> returnBuffer, out byte[]? buffer, out int length, out string resolvedExt, out string resolvedKey)
    {
        buffer = null;
        length = 0;
        resolvedExt = "";
        resolvedKey = "";
        FileRecord? rec;
        lock (_gate)
        {
            rec = ResolveAudioRecordUnsafe(rawPath);
        }
        if (rec == null)
            return false;
        resolvedExt = rec.Extension;
        resolvedKey = rec.LogicalPath;
        return TryReadRecordIntoBuffer(rec, rentBuffer, returnBuffer, out buffer, out length);
    }

    public ModFontMatch? FindPrimaryFont(string? preferredFontName = null) =>
        FindPrimaryFont(preferredFontName, allowEmptyBytes: false);

    public ModFontMatch? FindPrimaryFont(string? preferredFontName, bool allowEmptyBytes)
    {
        FileRecord? fontRec = null;
        lock (_gate)
        {
            if (!string.IsNullOrWhiteSpace(preferredFontName) && _fontRecords.Count > 0)
            {
                fontRec = MatchPreferredFontUnsafe(preferredFontName);
            }
            fontRec ??= _primaryFont;
        }
        if (fontRec == null)
            return null;
        byte[]? bytes = ReadRecordBytes(fontRec);
        if ((bytes == null || bytes.Length == 0) && !allowEmptyBytes)
            return null;
        string fileName = fontRec.LogicalPath.Contains('/')
            ? fontRec.LogicalPath[(fontRec.LogicalPath.LastIndexOf('/') + 1)..]
            : fontRec.LogicalPath;
        return new ModFontMatch
        {
            ModId = fontRec.Source.ModId,
            ModName = string.IsNullOrWhiteSpace(fontRec.Source.ModName) ? fontRec.Source.ModId : fontRec.Source.ModName,
            LogicalPath = fontRec.LogicalPath,
            FileName = fileName,
            Bytes = bytes ?? Array.Empty<byte>(),
        };
    }

    internal string ComputeCurrentScriptProfileHash()
    {
        List<FileRecord> records;
        long generation;
        lock (_gate)
        {
            records = CollectActiveScriptRecordsUnsafe();
            generation = _mountGeneration;
        }
        return ComputeScriptProfileHashV2(records, generation, out _);
    }

    private string ComputeScriptProfileHashV2(
        List<FileRecord> activeScriptRecords,
        long mountGen,
        out List<string>? errors)
    {
        errors = null;
        if (activeScriptRecords.Count == 0)
            return "";

        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hasher.AppendData("lwsmf-script-profile-v2\n"u8);

        Span<byte> sizeBuf = stackalloc byte[8];
        Span<byte> zeroByte = [0];
        foreach (FileRecord rec in activeScriptRecords)
        {
            if (Volatile.Read(ref _mountGeneration) != mountGen)
                return "";

            hasher.AppendData(Encoding.UTF8.GetBytes(rec.LogicalPath));
            hasher.AppendData(zeroByte);
            BinaryPrimitives.WriteInt64LittleEndian(sizeBuf, rec.SizeBytes);
            hasher.AppendData(sizeBuf);

            byte[]? fileDigest = null;
            bool canCache = rec.SizeBytes >= 0 && rec.LastWriteUtcTicks > 0;
            ScriptHashCacheKey cacheKey = default;
            if (canCache)
            {
                cacheKey = new ScriptHashCacheKey(
                    rec.Source.RootPath,
                    rec.Source.IsZip,
                    rec.CacheScope,
                    rec.RawLocator,
                    rec.SizeBytes,
                    rec.LastWriteUtcTicks);
                lock (_scriptHashCacheGate)
                {
                    if (_mountGeneration != mountGen)
                        return "";
                    if (_scriptHashCache.TryGetValue(cacheKey, out byte[]? cached))
                    {
                        fileDigest = cached;
                        Interlocked.Increment(ref _scriptHashCacheHits);
                    }
                }
            }

            if (fileDigest == null)
            {
                byte[]? content = ReadRecordBytes(rec);
                if (content != null)
                {
                    fileDigest = SHA256.HashData(content);
                    Interlocked.Increment(ref _scriptHashCacheMisses);
                    if (canCache)
                    {
                        BeforeScriptHashPublish?.Invoke();
                        lock (_scriptHashCacheGate)
                        {
                            if (_mountGeneration != mountGen)
                                return "";
                            if (_scriptHashCache.Count >= MaxScriptHashCacheEntries)
                                _scriptHashCache.Clear();
                            _scriptHashCache[cacheKey] = fileDigest;
                        }
                    }
                }
                else
                {
                    if (Volatile.Read(ref _mountGeneration) != mountGen)
                        return "";
                    errors ??= new List<string>();
                    errors.Add($"ModVfs: failed to read script entry '{rec.LogicalPath}' while computing profile hash.");
                }
            }

            if (fileDigest != null)
                hasher.AppendData(fileDigest);
            else
                hasher.AppendData("<unreadable>"u8);
        }

        byte[] digest = hasher.GetHashAndReset();
        return Convert.ToHexString(digest, 0, 8).ToLowerInvariant();
    }

    private string ComputeLegacyScriptProfileHashV1Unsafe(List<FileRecord> activeScriptRecords)
    {
        if (activeScriptRecords.Count == 0)
            return "";

        var sb = new StringBuilder(512);
        sb.Append("lwsmf-script-profile-v1\n");
        int scriptRank = 0;
        foreach (MountedSource m in _mounts)
        {
            if (m.EffectiveScripts)
                sb.Append("mod:").Append(m.ModId).Append(':').Append(scriptRank++).Append('\n');
        }
        foreach (FileRecord rec in activeScriptRecords)
        {
            sb.Append(rec.LogicalPath)
              .Append('|')
              .Append(rec.Source.ModId)
              .Append('|')
              .Append(rec.SizeBytes)
              .Append('|')
              .Append(rec.LastWriteUtcTicks)
              .Append('\n');
        }

        byte[] digest = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(digest, 0, 8).ToLowerInvariant();
    }

    private List<FileRecord> CollectActiveScriptRecordsUnsafe()
    {
        var activeScriptRecords = new List<FileRecord>();
        foreach (var kv in _files)
        {
            if (IsScriptOverridePath(kv.Key))
                activeScriptRecords.Add(kv.Value);
        }
        activeScriptRecords.Sort((a, b) => string.CompareOrdinal(a.LogicalPath, b.LogicalPath));
        return activeScriptRecords;
    }

    private FileRecord? MatchPreferredFontUnsafe(string preferredFontName)
    {
        string targetNorm = NormalizeFontToken(preferredFontName);
        if (targetNorm.Length == 0)
            return null;

        FileRecord? prefixMatch = null;
        foreach (FileRecord rec in _fontRecords)
        {
            string fileName = rec.LogicalPath.Contains('/')
                ? rec.LogicalPath[(rec.LogicalPath.LastIndexOf('/') + 1)..]
                : rec.LogicalPath;
            string stem = StripExtension(fileName);
            string stemNorm = NormalizeFontToken(stem);
            if (stemNorm == targetNorm)
                return rec;
            if (prefixMatch == null && (stemNorm.StartsWith(targetNorm, StringComparison.Ordinal)
                || targetNorm.StartsWith(stemNorm, StringComparison.Ordinal)))
            {
                prefixMatch = rec;
            }
        }
        return prefixMatch;
    }

    private static string NormalizeFontToken(string raw)
    {
        var sb = new StringBuilder(raw.Length);
        foreach (char c in raw)
        {
            if (char.IsWhiteSpace(c) || c == '-' || c == '_' || c == ',')
                continue;
            sb.Append(char.ToLowerInvariant(c));
        }
        return sb.ToString();
    }

    private FileRecord? ResolveTextureRecordUnsafe(string rawPath)
    {
        string key = NormalizeLogicalPath(rawPath, isDirectory: false);
        if (key.Length == 0)
            return null;

        FileRecord? found = MatchTextureKeyUnsafe(key);
        if (found != null)
            return found;

        if (key.StartsWith("picture/word_effect", StringComparison.Ordinal))
        {
            int slash = key.LastIndexOf('/');
            string leaf = slash >= 0 ? key[(slash + 1)..] : key;
            found = MatchTextureKeyUnsafe("hword/" + leaf);
            if (found != null)
                return found;
        }

        string bareKey = TextureExtSet.Contains(GetLowerExtension(key)) ? StripExtension(key) : key;
        int bareSlash = bareKey.LastIndexOf('/');
        string bareStem = bareSlash >= 0 ? bareKey[(bareSlash + 1)..] : bareKey;
        if (bareStem.Length > 0 && _bestTexByBareStem.TryGetValue(bareStem, out found))
            return found;

        return null;
    }

    private FileRecord? MatchTextureKeyUnsafe(string key)
    {
        FileRecord? exact = null;
        if (_files.TryGetValue(key, out FileRecord? cand) && TextureExtSet.Contains(cand.Extension))
            exact = cand;

        string stem = TextureExtSet.Contains(GetLowerExtension(key)) ? StripExtension(key) : key;
        _bestTexByStem.TryGetValue(stem, out FileRecord? stemBest);

        if (exact != null && stemBest != null)
            return exact.Source.Rank <= stemBest.Source.Rank ? exact : stemBest;
        return exact ?? stemBest;
    }

    private FileRecord? ResolveAudioRecordUnsafe(string rawPath)
    {
        string key = NormalizeLogicalPath(rawPath, isDirectory: false);
        if (key.Length == 0)
            return null;

        FileRecord? exact = null;
        if (_files.TryGetValue(key, out FileRecord? cand) && AudioExtSet.Contains(cand.Extension))
            exact = cand;

        string stem = AudioExtSet.Contains(GetLowerExtension(key)) ? StripExtension(key) : key;
        _bestAudioByStem.TryGetValue(stem, out FileRecord? stemBest);

        if (exact != null && stemBest != null)
            return exact.Source.Rank <= stemBest.Source.Rank ? exact : stemBest;
        return exact ?? stemBest;
    }

    private static byte[]? ReadRecordBytes(FileRecord record, long maxBytes = MaxEntryReadBytes)
    {
        if (maxBytes <= 0 || maxBytes > MaxEntryReadBytes)
            maxBytes = MaxEntryReadBytes;
        if (record.SizeBytes < 0 || record.SizeBytes > maxBytes)
            return null;

        try
        {
            if (record.WolfArchive != null && record.WolfEntry != null)
            {
                return record.WolfArchive.ReadEntry(record.WolfEntry);
            }

            if (!record.Source.IsZip)
            {
                if (HasReparsePointInAncestorChain(record.Source.RootPath, record.RawLocator)
                    || (File.GetAttributes(record.RawLocator) & FileAttributes.ReparsePoint) != 0)
                    return null;
                using var fs = new FileStream(record.RawLocator, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (fs.Length > maxBytes)
                    return null;
                byte[] buf = new byte[(int)fs.Length];
                fs.ReadExactly(buf);
                return buf;
            }

            lock (record.Source.ReadLock)
            {
                ZipArchive? archive = record.Source.Archive;
                if (archive == null)
                    return null;
                ZipArchiveEntry? entry = record.ZipEntry ?? archive.GetEntry(record.RawLocator);
                if (entry == null || entry.Length > maxBytes)
                    return null;

                using Stream stream = entry.Open();
                return ReadBoundedBytes(stream, (int)Math.Min(entry.Length, MaxInitialStreamBufferBytes), maxBytes);
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ObjectDisposedException or OverflowException)
        {
            return null;
        }
    }

    private static bool TryReadRecordIntoBuffer(
        FileRecord record,
        Func<int, byte[]> rentBuffer,
        Action<byte[]> returnBuffer,
        out byte[]? buffer,
        out int length)
    {
        buffer = null;
        length = 0;
        if (record.SizeBytes < 0 || record.SizeBytes > MaxEntryReadBytes)
            return false;

        byte[]? rented = null;
        byte[]? poolBuf = null;
        try
        {
            if (record.WolfArchive != null && record.WolfEntry is { } wolf)
            {
                // The nested reader holds its own lock through both callbacks. Keep ownership here.
                if (record.SizeBytes == 0
                    || (wolf.PressDataSize != WolfArchiveReader.NoCompress && wolf.PressDataSize > WolfArchiveReader.MaxEntryBytes)
                    || (wolf.HuffPressDataSize != WolfArchiveReader.NoCompress && wolf.HuffPressDataSize > WolfArchiveReader.MaxEntryBytes))
                    return false;
                byte[] destination = rentBuffer((int)record.SizeBytes);
                rented = destination;
                if (destination.Length < record.SizeBytes)
                    return false;
                if (!record.WolfArchive.TryReadEntryIntoBuffer(
                    wolf, _ => destination, static _ => { }, out buffer, out length))
                    return false;
                rented = null;
                return true;
            }

            if (!record.Source.IsZip)
            {
                if (HasReparsePointInAncestorChain(record.Source.RootPath, record.RawLocator)
                    || (File.GetAttributes(record.RawLocator) & FileAttributes.ReparsePoint) != 0)
                    return false;
                int size;
                using (var fs = new FileStream(record.RawLocator, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    long fileLength = fs.Length;
                    if (fileLength <= 0 || fileLength > MaxEntryReadBytes)
                        return false;
                    size = (int)fileLength;
                    rented = rentBuffer(size);
                    if (rented.Length < size)
                        return false;
                    fs.ReadExactly(rented.AsSpan(0, size));
                }
                buffer = rented;
                length = size;
                rented = null;
                return true;
            }

            int total = 0;
            lock (record.Source.ReadLock)
            {
                ZipArchive? archive = record.Source.Archive;
                if (archive == null)
                    return false;
                ZipArchiveEntry? entry = record.ZipEntry ?? archive.GetEntry(record.RawLocator);
                if (entry == null || entry.Length <= 0 || entry.Length > MaxEntryReadBytes)
                    return false;

                using Stream stream = entry.Open();
                poolBuf = ArrayPool<byte>.Shared.Rent(16384);
                while (true)
                {
                    if (total >= poolBuf.Length)
                    {
                        long nextCapLong = Math.Min((long)poolBuf.Length * 2L, MaxEntryReadBytes);
                        if (nextCapLong <= total)
                        {
                            Span<byte> probe = stackalloc byte[1];
                            if (stream.Read(probe) > 0)
                                return false;
                            break;
                        }
                        byte[] grown = ArrayPool<byte>.Shared.Rent((int)nextCapLong);
                        poolBuf.AsSpan(0, total).CopyTo(grown);
                        ArrayPool<byte>.Shared.Return(poolBuf);
                        poolBuf = grown;
                    }

                    int remaining = (int)Math.Min(poolBuf.Length - total, MaxEntryReadBytes - total);
                    int n = stream.Read(poolBuf, total, remaining);
                    if (n <= 0)
                        break;
                    total += n;
                }
            }

            // The bounded snapshot survives archive disposal. Caller callbacks may reenter the VFS.
            if (total <= 0)
                return false;
            rented = rentBuffer(total);
            if (rented.Length < total)
                return false;
            poolBuf.AsSpan(0, total).CopyTo(rented);
            buffer = rented;
            length = total;
            rented = null;
            return true;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ObjectDisposedException or OverflowException)
        {
            return false;
        }
        finally
        {
            if (poolBuf != null)
                ArrayPool<byte>.Shared.Return(poolBuf);
            if (rented != null)
                returnBuffer(rented);
        }
    }

    private static byte[]? ReadBoundedBytes(Stream stream, int initialCapacity, long maxBytes)
    {
        int cappedInitial = Math.Clamp(initialCapacity, 0, MaxInitialStreamBufferBytes);
        using var ms = new MemoryStream(cappedInitial);
        byte[] chunk = new byte[16384];
        long total = 0;
        int n;
        while ((n = stream.Read(chunk, 0, chunk.Length)) > 0)
        {
            total += n;
            if (total > maxBytes)
                return null;
            ms.Write(chunk, 0, n);
        }
        return ms.ToArray();
    }

    private static string DecodeNonUtf8Fallback(byte[] bytes, int offset)
    {
        int count = bytes.Length - offset;
        try { return Cp932Strict.GetString(bytes, offset, count); } catch (DecoderFallbackException) { }
        try { return GbkStrict.GetString(bytes, offset, count); } catch (DecoderFallbackException) { }
        try { return EucKrStrict.GetString(bytes, offset, count); } catch (DecoderFallbackException) { }
        return Cp932Lossy.GetString(bytes, offset, count);
    }

    private static Encoding InitStrictCodePage(int codePage)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return Encoding.GetEncoding(codePage, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
    }

    private static Encoding InitLossyCodePage(int codePage)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return Encoding.GetEncoding(codePage);
    }
}
