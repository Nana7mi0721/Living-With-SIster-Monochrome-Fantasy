using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace Lwsmf.Core;

/// <summary>Parsed representation of a Unity R24 <c>.wsv</c> single-slot save document.</summary>
public sealed class R24WsvDocument
{
    public int Event { get; set; }
    public bool HasEvent { get; set; }
    public int Pc { get; set; }
    public int Hub { get; set; } = -1;
    public int Rounds { get; set; }
    public string Time { get; set; } = "";
    public int PlaySeconds { get; set; }
    public string Created { get; set; } = "";
    public int Scene { get; set; }
    public string Bgm { get; set; } = "";
    public int BgmVolume { get; set; } = 70;
    public string Title { get; set; } = "";
    public Dictionary<string, string> Db { get; } = new(StringComparer.Ordinal);
    public Dictionary<int, int> Sv { get; } = new();
    public Dictionary<int, int> Numbers { get; } = new();
    public Dictionary<int, string> Strings { get; } = new();
    internal bool HasRecognizedSaveData { get; set; }
}

/// <summary>Parsed representation of a Unity R24 <c>WOLFSAVE-B1</c> multi-slot bundle.</summary>
public sealed class R24BundleDocument
{
    public int DeclaredCount { get; set; }
    public string Crc32Hex { get; set; } = "";
    public Dictionary<int, R24WsvDocument> Slots { get; } = new();
    public List<int> SkippedSlots { get; } = new();
    public bool SkippedSlotZero { get; set; }
}

/// <summary>
/// Bidirectional adapter between LWSMF <see cref="SaveState"/> and Unity R24 save formats
/// (<c>.wsv</c>, <c>WOLFSAVE-Z1</c>, and <c>WOLFSAVE-B1</c>).
/// Strictly reflection-free and isolated from Godot presentation types.
/// </summary>
public sealed class R24WsvSaveAdapter : ISaveFormatAdapter
{
    public const int FormatVersionNumber = 1;
    public const int MaxSingleDecompressedBytes = 4 * 1024 * 1024;
    public const int MaxBundleDecompressedBytes = 32 * 1024 * 1024;
    public const int MaxWsvTextBytes = 4 * 1024 * 1024;
    private const int GzipChunkBytes = 8192;
    private const uint Crc32Polynomial = 0xEDB88320u;

    private static readonly uint[] Crc32Table = BuildCrc32Table();

    public string FormatId => SaveFormatIds.R24Wsv;
    public string FormatLabel => "Unity 重制版 R24（.wsv / WOLFSAVE）";
    public int ProbeOrder => 35;

    private static uint[] BuildCrc32Table()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i;
            for (int bit = 0; bit < 8; bit++)
            {
                c = (c & 1u) != 0u ? (Crc32Polynomial ^ (c >> 1)) : (c >> 1);
            }
            table[i] = c;
        }
        return table;
    }

    /// <summary>Compute standard IEEE CRC-32 (reflected polynomial 0xEDB88320).</summary>
    public static uint ComputeCrc32(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFFu;
        for (int i = 0; i < data.Length; i++)
        {
            crc = Crc32Table[(crc ^ data[i]) & 0xFFu] ^ (crc >> 8);
        }
        return crc ^ 0xFFFFFFFFu;
    }

    public static string ComputeCrc32Hex(ReadOnlySpan<byte> data) =>
        ComputeCrc32(data).ToString("x8", CultureInfo.InvariantCulture);

    public static byte[] CompressGzip(ReadOnlySpan<byte> raw)
    {
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true))
        {
            gz.Write(raw);
        }
        return ms.ToArray();
    }

    public static bool TryDecompressGzipBounded(byte[] gzBytes, int maxBytes, out byte[] decompressed, out string error)
    {
        decompressed = Array.Empty<byte>();
        error = "";
        if (gzBytes == null || gzBytes.Length == 0)
        {
            error = "empty gzip payload";
            return false;
        }
        if (maxBytes <= 0)
        {
            error = "invalid decompression limit";
            return false;
        }
        try
        {
            using var input = new MemoryStream(gzBytes, writable: false);
            using var gz = new GZipStream(input, CompressionMode.Decompress, leaveOpen: false);
            using var output = new MemoryStream();
            byte[] buffer = new byte[GzipChunkBytes];
            long total = 0;
            while (true)
            {
                int read = gz.Read(buffer, 0, buffer.Length);
                if (read <= 0) break;
                total += read;
                if (total > maxBytes)
                {
                    error = $"decompressed payload exceeds {maxBytes} byte limit";
                    return false;
                }
                output.Write(buffer, 0, read);
            }
            decompressed = output.ToArray();
            return true;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException)
        {
            error = "gzip decompression failed: " + ex.Message;
            return false;
        }
    }

    /// <summary>Detect whether raw bytes begin with an R24 header (<c>WOLFSAVE 1</c>, <c>WOLFSAVE-Z1</c>, or <c>WOLFSAVE-B1</c>).</summary>
    public static string DetectEnvelopeKind(ReadOnlySpan<byte> payload)
    {
        if (payload.Length == 0) return "";
        int i = 0;
        if (payload.Length >= 3 && payload[0] == 0xEF && payload[1] == 0xBB && payload[2] == 0xBF)
            i = 3;
        while (i < payload.Length && (payload[i] == (byte)' ' || payload[i] == (byte)'\t' || payload[i] == (byte)'\r' || payload[i] == (byte)'\n'))
            i++;
        ReadOnlySpan<byte> tail = payload[i..];
        if (StartsWithAscii(tail, "WOLFSAVE-B1"))
        {
            if (tail.Length == 11 || IsAsciiWhitespace(tail[11])) return "b1";
        }
        if (StartsWithAscii(tail, "WOLFSAVE-Z1"))
        {
            if (tail.Length == 11 || IsAsciiWhitespace(tail[11])) return "z1";
        }
        if (StartsWithAscii(tail, "WOLFSAVE 1"))
        {
            if (tail.Length == 10 || tail[10] == (byte)'\n' || tail[10] == (byte)'\r' || tail[10] == (byte)' ' || tail[10] == (byte)'\t')
                return "wsv";
        }
        return "";
    }

    private static bool StartsWithAscii(ReadOnlySpan<byte> span, string prefix)
    {
        if (span.Length < prefix.Length) return false;
        for (int i = 0; i < prefix.Length; i++)
        {
            if (span[i] != (byte)prefix[i]) return false;
        }
        return true;
    }

    private static bool IsAsciiWhitespace(byte b) =>
        b == (byte)' ' || b == (byte)'\t' || b == (byte)'\r' || b == (byte)'\n';

    private static bool TryDecodeBase64Utf8(string b64, out string decoded)
    {
        decoded = "";
        if (string.IsNullOrEmpty(b64)) return false;
        if (!SaveCodec.TryDecodeBase64Bounded(b64, MaxSingleDecompressedBytes, out byte[] bytes))
            return false;
        decoded = AtomicFileIo.Utf8NoBom.GetString(bytes);
        return true;
    }

    private static string EncodeBase64Utf8(string text) =>
        Convert.ToBase64String(AtomicFileIo.Utf8NoBom.GetBytes(text ?? ""));

    private static string StripBomAndNormalizeNewlines(string text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        string s = text[0] == '\uFEFF' ? text[1..] : text;
        return s.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
    }

    /// <summary>Tolerant parser for R24 <c>.wsv</c> text: ignores unknown keys (including <c>title</c>), order-independent, strips BOM, normalizes line endings.</summary>
    public static bool ParseWsv(string text, out R24WsvDocument? doc, out string error)
    {
        doc = null;
        error = "";
        if (string.IsNullOrEmpty(text))
        {
            error = "empty .wsv save text";
            return false;
        }
        if (Encoding.UTF8.GetByteCount(text) > MaxWsvTextBytes)
        {
            error = $"wsv text exceeds {MaxWsvTextBytes} byte limit";
            return false;
        }

        string normalized = StripBomAndNormalizeNewlines(text);
        string[] lines = normalized.Split('\n');
        if (lines.Length == 0)
        {
            error = "empty .wsv save text";
            return false;
        }
        string firstLine = lines[0];
        if (firstLine.Length > 0 && firstLine[0] == '\uFEFF')
            firstLine = firstLine[1..];
        if (!string.Equals(firstLine.Trim(), "WOLFSAVE 1", StringComparison.Ordinal))
        {
            error = "invalid .wsv header (expected 'WOLFSAVE 1')";
            return false;
        }

        var result = new R24WsvDocument();
        bool recognizedData = false;
        for (int lineIdx = 1; lineIdx < lines.Length; lineIdx++)
        {
            string line = lines[lineIdx].Trim();
            if (line.Length == 0) continue;
            string[] parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) continue;

            switch (parts[0])
            {
                case "event":
                    if (int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int evVal))
                    {
                        result.Event = evVal;
                        result.HasEvent = true;
                        recognizedData = true;
                    }
                    break;
                case "pc":
                    if (int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int pcVal))
                    {
                        result.Pc = pcVal;
                        recognizedData = true;
                    }
                    break;
                case "hub":
                    if (int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int hubVal))
                    {
                        result.Hub = hubVal;
                        recognizedData = true;
                    }
                    break;
                case "rounds":
                    if (int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int roundsVal))
                    {
                        result.Rounds = roundsVal;
                        recognizedData = true;
                    }
                    break;
                case "play":
                    if (int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int playVal))
                    {
                        result.PlaySeconds = Math.Max(0, playVal);
                        recognizedData = true;
                    }
                    break;
                case "scene":
                    if (int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int sceneVal))
                    {
                        result.Scene = sceneVal;
                        recognizedData = true;
                    }
                    break;
                case "bgmvol":
                    if (int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int volVal))
                    {
                        result.BgmVolume = Math.Clamp(volVal, 0, 100);
                        recognizedData = true;
                    }
                    break;
                case "time":
                    if (parts.Length >= 3)
                    {
                        result.Time = parts[1] + " " + parts[2];
                        recognizedData = true;
                    }
                    break;
                case "created":
                    if (parts.Length >= 3)
                    {
                        result.Created = parts[1] + " " + parts[2];
                        recognizedData = true;
                    }
                    break;
                case "bgm":
                    if (TryDecodeBase64Utf8(parts[1], out string bgmPath))
                    {
                        result.Bgm = bgmPath;
                        recognizedData = true;
                    }
                    break;
                case "db":
                    if (parts.Length >= 3 && TryDecodeBase64Utf8(parts[2], out string dbVal))
                    {
                        result.Db[parts[1]] = dbVal;
                        recognizedData = true;
                    }
                    break;
                case "s":
                    if (parts.Length >= 3
                        && int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int sKey)
                        && TryDecodeBase64Utf8(parts[2], out string sVal))
                    {
                        result.Strings[sKey] = sVal;
                        recognizedData = true;
                    }
                    break;
                case "n":
                    if (parts.Length >= 3
                        && int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int nKey)
                        && int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int nVal))
                    {
                        result.Numbers[nKey] = nVal;
                        recognizedData = true;
                    }
                    break;
                case "sv":
                    if (parts.Length >= 3
                        && int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int svKey)
                        && int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int svVal))
                    {
                        result.Sv[svKey] = svVal;
                        recognizedData = true;
                    }
                    break;
                case "title":
                    // Display-only key ignored by R24 ParseText; decode opportunistically without failing.
                    if (TryDecodeBase64Utf8(parts[1], out string titleVal))
                        result.Title = titleVal;
                    break;
                default:
                    // Tolerate unknown keys per R24 ParseText semantics.
                    break;
            }
        }

        if (!recognizedData)
        {
            error = "R24 .wsv contains no recognized save data fields";
            return false;
        }
        result.HasRecognizedSaveData = true;
        doc = result;
        return true;
    }

    /// <summary>Serialize an <see cref="R24WsvDocument"/> in canonical R24 <c>SerializeText</c> order with sorted keys and <c>3000000+id</c> string keys.</summary>
    public static string SerializeWsv(R24WsvDocument doc)
    {
        ArgumentNullException.ThrowIfNull(doc);
        string nowText = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        string timeText = ValidateHeaderTimestamp(doc.Time, nowText, nameof(doc.Time));
        string createdText = ValidateHeaderTimestamp(doc.Created, timeText, nameof(doc.Created));

        var sb = new StringBuilder(4096);
        sb.Append("WOLFSAVE 1\n");
        sb.Append("event ").Append(doc.Event.ToString(CultureInfo.InvariantCulture)).Append('\n');
        sb.Append("pc ").Append(doc.Pc.ToString(CultureInfo.InvariantCulture)).Append('\n');
        sb.Append("hub ").Append(doc.Hub.ToString(CultureInfo.InvariantCulture)).Append('\n');
        sb.Append("rounds ").Append(doc.Rounds.ToString(CultureInfo.InvariantCulture)).Append('\n');
        sb.Append("time ").Append(timeText).Append('\n');
        sb.Append("play ").Append(Math.Max(0, doc.PlaySeconds).ToString(CultureInfo.InvariantCulture)).Append('\n');
        sb.Append("created ").Append(createdText).Append('\n');
        sb.Append("scene ").Append(doc.Scene.ToString(CultureInfo.InvariantCulture)).Append('\n');

        if (doc.Db.Count > 0)
        {
            var dbKeys = new List<string>(doc.Db.Keys);
            dbKeys.Sort(StringComparer.Ordinal);
            for (int i = 0; i < dbKeys.Count; i++)
            {
                string key = dbKeys[i];
                if (string.IsNullOrWhiteSpace(key) || key.Contains(' ')) continue;
                sb.Append("db ").Append(key).Append(' ').Append(EncodeBase64Utf8(doc.Db[key])).Append('\n');
            }
        }

        if (!string.IsNullOrEmpty(doc.Bgm))
        {
            sb.Append("bgm ").Append(EncodeBase64Utf8(doc.Bgm)).Append('\n');
            sb.Append("bgmvol ").Append(Math.Clamp(doc.BgmVolume, 0, 100).ToString(CultureInfo.InvariantCulture)).Append('\n');
        }

        if (doc.Sv.Count > 0)
        {
            var svKeys = new List<int>(doc.Sv.Keys);
            svKeys.Sort();
            for (int i = 0; i < svKeys.Count; i++)
            {
                int k = svKeys[i];
                sb.Append("sv ")
                    .Append(k.ToString(CultureInfo.InvariantCulture))
                    .Append(' ')
                    .Append(doc.Sv[k].ToString(CultureInfo.InvariantCulture))
                    .Append('\n');
            }
        }

        if (doc.Numbers.Count > 0)
        {
            var numKeys = new List<int>(doc.Numbers.Keys);
            numKeys.Sort();
            for (int i = 0; i < numKeys.Count; i++)
            {
                int k = numKeys[i];
                sb.Append("n ")
                    .Append(k.ToString(CultureInfo.InvariantCulture))
                    .Append(' ')
                    .Append(doc.Numbers[k].ToString(CultureInfo.InvariantCulture))
                    .Append('\n');
            }
        }

        if (doc.Strings.Count > 0)
        {
            var strKeys = new List<int>(doc.Strings.Keys);
            strKeys.Sort();
            for (int i = 0; i < strKeys.Count; i++)
            {
                int k = strKeys[i];
                string val = doc.Strings[k] ?? "";
                if (val.Length == 0) continue;
                sb.Append("s ")
                    .Append(k.ToString(CultureInfo.InvariantCulture))
                    .Append(' ')
                    .Append(EncodeBase64Utf8(val))
                    .Append('\n');
            }
        }

        return sb.ToString();
    }

    private static string ValidateHeaderTimestamp(string? raw, string fallback, string fieldName)
    {
        if (string.IsNullOrWhiteSpace(raw)) return fallback;
        string trimmed = raw.Trim();
        for (int i = 0; i < trimmed.Length; i++)
        {
            if (char.IsControl(trimmed[i]))
                throw new ArgumentException($"R24 .wsv header field '{fieldName}' cannot contain control characters or newlines.", fieldName);
        }
        return trimmed;
    }

    private static bool IsValidHex8(string token)
    {
        if (token.Length != 8) return false;
        for (int i = 0; i < 8; i++)
        {
            char c = token[i];
            bool ok = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
            if (!ok) return false;
        }
        return true;
    }

    private static string[] SplitEnvelopeTokens(string text)
    {
        string cleaned = text;
        if (cleaned.Length > 0 && cleaned[0] == '\uFEFF') cleaned = cleaned[1..];
        return cleaned.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
    }

    /// <summary>Parse and validate a single-slot <c>WOLFSAVE-Z1</c> text envelope. Rejects slot 0, CRC mismatches, and GZip bombs (&gt; 4 MiB).</summary>
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private static bool TryDecodeUtf8Strict(ReadOnlySpan<byte> bytes, out string text)
    {
        try
        {
            text = StrictUtf8.GetString(bytes);
            return true;
        }
        catch (DecoderFallbackException)
        {
            text = "";
            return false;
        }
    }

    public static bool ParseZ1(string text, out int slot, out R24WsvDocument? doc, out string error)
    {
        slot = 0;
        doc = null;
        error = "";
        if (string.IsNullOrWhiteSpace(text))
        {
            error = "empty WOLFSAVE-Z1 payload";
            return false;
        }
        string[] parts = SplitEnvelopeTokens(text);
        if (parts.Length != 4 || !string.Equals(parts[0], "WOLFSAVE-Z1", StringComparison.Ordinal))
        {
            error = "invalid WOLFSAVE-Z1 header";
            return false;
        }
        if (!int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out slot))
        {
            error = "invalid WOLFSAVE-Z1 slot number";
            return false;
        }
        if (slot <= 0)
        {
            error = "autosave slot 0 cannot be imported";
            return false;
        }
        if (!IsValidHex8(parts[2]))
        {
            error = "invalid WOLFSAVE-Z1 CRC-32 format";
            return false;
        }
        if (!SaveCodec.TryDecodeBase64Bounded(parts[3], SaveCodec.MaxSaveBytes, out byte[] gzipBytes) || gzipBytes.Length == 0)
        {
            error = "invalid WOLFSAVE-Z1 base64 payload";
            return false;
        }

        string actualCrc = ComputeCrc32Hex(gzipBytes);
        string expectedCrc = parts[2].ToLowerInvariant();
        if (!string.Equals(actualCrc, expectedCrc, StringComparison.Ordinal))
        {
            error = $"WOLFSAVE-Z1 CRC-32 mismatch (expected {expectedCrc}, got {actualCrc})";
            return false;
        }

        if (!TryDecompressGzipBounded(gzipBytes, MaxSingleDecompressedBytes, out byte[] rawBytes, out string gzErr))
        {
            error = $"WOLFSAVE-Z1 {gzErr}";
            return false;
        }

        if (!TryDecodeUtf8Strict(rawBytes, out string wsvText))
        {
            error = "WOLFSAVE-Z1 body is not valid UTF-8";
            return false;
        }
        if (!ParseWsv(wsvText, out doc, out string wsvErr))
        {
            error = $"WOLFSAVE-Z1 body invalid: {wsvErr}";
            return false;
        }
        return true;
    }

    public static string SerializeZ1(int slot, R24WsvDocument doc)
    {
        if (slot <= 0)
            throw new ArgumentOutOfRangeException(nameof(slot), "WOLFSAVE-Z1 slot must be >= 1");
        string wsv = SerializeWsv(doc);
        byte[] gzipBytes = CompressGzip(AtomicFileIo.Utf8NoBom.GetBytes(wsv));
        string crc = ComputeCrc32Hex(gzipBytes);
        return $"WOLFSAVE-Z1 {slot.ToString(CultureInfo.InvariantCulture)} {crc} {Convert.ToBase64String(gzipBytes)}";
    }

    /// <summary>Parse and validate a multi-slot <c>WOLFSAVE-B1</c> bundle. Enforces IEEE CRC-32 over gzip bytes, 32 MiB cap, and skips slot 0.</summary>
    public static bool ParseB1(string text, out R24BundleDocument? bundle, out string error)
    {
        bundle = null;
        error = "";
        if (string.IsNullOrWhiteSpace(text))
        {
            error = "empty WOLFSAVE-B1 payload";
            return false;
        }
        string[] parts = SplitEnvelopeTokens(text);
        if (parts.Length != 4 || !string.Equals(parts[0], "WOLFSAVE-B1", StringComparison.Ordinal))
        {
            error = "invalid WOLFSAVE-B1 header";
            return false;
        }
        if (!int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int declaredCount) || declaredCount < 0)
        {
            error = "invalid WOLFSAVE-B1 slot count";
            return false;
        }
        if (!IsValidHex8(parts[2]))
        {
            error = "invalid WOLFSAVE-B1 CRC-32 format";
            return false;
        }
        if (!SaveCodec.TryDecodeBase64Bounded(parts[3], SaveCodec.MaxSaveBytes, out byte[] gzipBytes) || gzipBytes.Length == 0)
        {
            error = "invalid WOLFSAVE-B1 base64 payload";
            return false;
        }

        string actualCrc = ComputeCrc32Hex(gzipBytes);
        string expectedCrc = parts[2].ToLowerInvariant();
        if (!string.Equals(actualCrc, expectedCrc, StringComparison.Ordinal))
        {
            error = $"WOLFSAVE-B1 CRC-32 mismatch (expected {expectedCrc}, got {actualCrc})";
            return false;
        }

        if (!TryDecompressGzipBounded(gzipBytes, MaxBundleDecompressedBytes, out byte[] rawBytes, out string gzErr))
        {
            error = $"WOLFSAVE-B1 {gzErr}";
            return false;
        }

        if (!TryDecodeUtf8Strict(rawBytes, out string pkgRaw))
        {
            error = "WOLFSAVE-B1 package is not valid UTF-8";
            return false;
        }
        string pkgText = StripBomAndNormalizeNewlines(pkgRaw);
        string[] lines = pkgText.Split('\n');
        if (lines.Length == 0 || !string.Equals(lines[0].Trim(), "WOLFSAVE-PKG 1", StringComparison.Ordinal))
        {
            error = "invalid WOLFSAVE-B1 package header (expected 'WOLFSAVE-PKG 1')";
            return false;
        }

        var result = new R24BundleDocument
        {
            DeclaredCount = declaredCount,
            Crc32Hex = actualCrc,
        };

        int currentSlot = -1;
        bool inSlot = false;
        int skippedSlotZeroCount = 0;
        var currentBody = new StringBuilder();

        bool FlushCurrentSlot(out string flushErr)
        {
            flushErr = "";
            if (!inSlot) return true;
            string body = currentBody.ToString();
            currentBody.Clear();
            inSlot = false;
            if (!ParseWsv(body, out R24WsvDocument? slotDoc, out string parseErr) || slotDoc == null)
            {
                flushErr = $"WOLFSAVE-B1 slot {currentSlot} invalid: {parseErr}";
                return false;
            }
            if (currentSlot == 0)
            {
                result.SkippedSlotZero = true;
                skippedSlotZeroCount++;
                if (!result.SkippedSlots.Contains(0)) result.SkippedSlots.Add(0);
                return true;
            }
            result.Slots[currentSlot] = slotDoc;
            return true;
        }

        var seenSlots = new HashSet<int>();
        for (int i = 1; i < lines.Length; i++)
        {
            string rawLine = lines[i];
            if (rawLine.StartsWith("=slot ", StringComparison.Ordinal))
            {
                if (!FlushCurrentSlot(out error)) return false;
                string slotToken = rawLine[6..].Trim();
                if (!int.TryParse(slotToken, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedSlot) || parsedSlot < 0)
                {
                    error = $"invalid WOLFSAVE-B1 slot header: {rawLine.Trim()}";
                    return false;
                }
                if (!seenSlots.Add(parsedSlot))
                {
                    error = $"duplicate WOLFSAVE-B1 slot header: {parsedSlot}";
                    return false;
                }
                currentSlot = parsedSlot;
                inSlot = true;
                continue;
            }
            if (inSlot)
            {
                if (currentBody.Length > 0) currentBody.Append('\n');
                currentBody.Append(rawLine);
            }
            else if (!string.IsNullOrWhiteSpace(rawLine))
            {
                error = "unexpected content before first =slot header in WOLFSAVE-B1";
                return false;
            }
        }

        if (!FlushCurrentSlot(out error)) return false;
        if (result.Slots.Count == 0)
        {
            error = result.SkippedSlotZero
                ? "WOLFSAVE-B1 contains only autosave slot 0, which cannot be imported"
                : "WOLFSAVE-B1 contains no valid save slots";
            return false;
        }
        int expectedTotal = result.Slots.Count + skippedSlotZeroCount;
        if (declaredCount != result.Slots.Count && !(result.SkippedSlotZero && declaredCount == expectedTotal))
        {
            error = $"WOLFSAVE-B1 slot count mismatch (declared {declaredCount}, parsed {result.Slots.Count})";
            return false;
        }

        bundle = result;
        return true;
    }

    public static string SerializeB1(IReadOnlyDictionary<int, R24WsvDocument> slots)
    {
        ArgumentNullException.ThrowIfNull(slots);
        var slotNums = new List<int>();
        foreach (int k in slots.Keys)
        {
            if (k >= 1) slotNums.Add(k);
        }
        slotNums.Sort();
        if (slotNums.Count == 0)
            throw new InvalidOperationException("cannot serialize WOLFSAVE-B1 with zero valid manual slots");

        var sb = new StringBuilder(slotNums.Count * 2048);
        sb.Append("WOLFSAVE-PKG 1\n");
        for (int i = 0; i < slotNums.Count; i++)
        {
            int s = slotNums[i];
            sb.Append("=slot ").Append(s.ToString(CultureInfo.InvariantCulture)).Append('\n');
            string body = SerializeWsv(slots[s]);
            sb.Append(body);
            if (!body.EndsWith('\n')) sb.Append('\n');
        }

        byte[] gzipBytes = CompressGzip(AtomicFileIo.Utf8NoBom.GetBytes(sb.ToString()));
        string crc = ComputeCrc32Hex(gzipBytes);
        return $"WOLFSAVE-B1 {slotNums.Count.ToString(CultureInfo.InvariantCulture)} {crc} {Convert.ToBase64String(gzipBytes)}";
    }

    /// <summary>Convert an <see cref="R24WsvDocument"/> into a normalized LWSMF <see cref="SaveState"/>.</summary>
    public static SaveState ToSaveState(
        R24WsvDocument doc,
        SaveImportContext ctx,
        out SaveAuditReport audit,
        out SaveLossManifest losses,
        out List<SaveIssue> issues)
    {
        ArgumentNullException.ThrowIfNull(doc);
        if (!HasMeaningfulSaveData(doc))
            throw new InvalidDataException("R24 document contains no recognized save data fields");
        audit = new SaveAuditReport { SourceKind = SaveAuditSource.RetailImport };
        losses = new SaveLossManifest();
        issues = new List<SaveIssue>();

        int maxVarIdx = WolfIds.VarPollMax - 1;
        int maxSysIdx = -1;
        int unmappedNumbers = 0;
        foreach (var pair in doc.Numbers)
        {
            if (pair.Key >= Magic.VarBase && pair.Key < Magic.VarBase + Variables.MaxSlots)
            {
                int idx = pair.Key - Magic.VarBase;
                if (idx > maxVarIdx) maxVarIdx = idx;
            }
            else if (pair.Key >= Magic.SysBase && pair.Key < Magic.SysBase + Variables.MaxSlots)
            {
                int sysIdx = pair.Key - Magic.SysBase;
                if (sysIdx > maxSysIdx) maxSysIdx = sysIdx;
            }
            else
            {
                unmappedNumbers++;
            }
        }

        var vars = new List<int>(maxVarIdx + 1);
        for (int i = 0; i <= maxVarIdx; i++) vars.Add(0);
        var sysVars = maxSysIdx >= 0 ? new List<int>(maxSysIdx + 1) : new List<int>();
        for (int i = 0; i <= maxSysIdx; i++) sysVars.Add(0);

        foreach (var pair in doc.Numbers)
        {
            if (pair.Key >= Magic.VarBase && pair.Key < Magic.VarBase + Variables.MaxSlots)
            {
                vars[pair.Key - Magic.VarBase] = pair.Value;
            }
            else if (pair.Key >= Magic.SysBase && pair.Key < Magic.SysBase + Variables.MaxSlots)
            {
                sysVars[pair.Key - Magic.SysBase] = pair.Value;
            }
        }

        // Lenient string read: accept both 2000000+id and canonical 3000000+id (3000000+id takes precedence).
        var strByIndex = new Dictionary<int, string>();
        var sysStrByIndex = new Dictionary<int, string>();
        int maxStrIdx = -1;
        int maxSysStrIdx = -1;
        foreach (var pair in doc.Strings)
        {
            if (pair.Key >= Magic.VarBase && pair.Key < Magic.VarBase + Variables.MaxSlots)
            {
                int idx = pair.Key - Magic.VarBase;
                strByIndex[idx] = pair.Value ?? "";
                if (idx > maxStrIdx) maxStrIdx = idx;
            }
        }
        foreach (var pair in doc.Strings)
        {
            if (pair.Key >= Magic.StrBase && pair.Key < Magic.StrBase + Variables.MaxSlots)
            {
                int idx = pair.Key - Magic.StrBase;
                strByIndex[idx] = pair.Value ?? "";
                if (idx > maxStrIdx) maxStrIdx = idx;
            }
            else if (pair.Key >= Magic.SysBase + Magic.SysStrOffset
                && pair.Key < Magic.SysBase + Magic.SysStrOffset + Variables.MaxSlots)
            {
                int idx = pair.Key - (Magic.SysBase + Magic.SysStrOffset);
                sysStrByIndex[idx] = pair.Value ?? "";
                if (idx > maxSysStrIdx) maxSysStrIdx = idx;
            }
        }

        var strVars = maxStrIdx >= 0 ? new List<string>(maxStrIdx + 1) : new List<string>();
        for (int i = 0; i <= maxStrIdx; i++) strVars.Add("");
        foreach (var pair in strByIndex) strVars[pair.Key] = pair.Value;

        var sysStrVars = maxSysStrIdx >= 0 ? new List<string>(maxSysStrIdx + 1) : new List<string>();
        for (int i = 0; i <= maxSysStrIdx; i++) sysStrVars.Add("");
        foreach (var pair in sysStrByIndex) sysStrVars[pair.Key] = pair.Value;

        // Common event self-variables: svKey = ce_id * 1000 + self_index -> CommonSelf[ce_id][600 + self_index].
        var ceBanks = new Dictionary<int, Dictionary<int, int>>();
        foreach (var pair in doc.Sv)
        {
            if (pair.Key < 0 || pair.Value == 0) continue;
            int ceId = pair.Key / 1000;
            int selfIdx = pair.Key % 1000;
            if (selfIdx < 0 || selfIdx >= Magic.SelfSlotsPerGroup) continue;
            if (!ceBanks.TryGetValue(ceId, out Dictionary<int, int>? map))
            {
                map = new Dictionary<int, int>();
                ceBanks[ceId] = map;
            }
            map[Magic.SelfArgBase + selfIdx] = pair.Value;
        }

        var commonSelf = new List<EventSelfVars>(ceBanks.Count);
        var ceIds = new List<int>(ceBanks.Keys);
        ceIds.Sort();
        for (int i = 0; i < ceIds.Count; i++)
        {
            int ceId = ceIds[i];
            commonSelf.Add(new EventSelfVars { Id = ceId, NumMap = ceBanks[ceId] });
        }

        // Mutable CDataBase overlays: key = c:<type>:<row>:<attr>, value = n:<int> | s:<text>.
        SavedDbOverlays? overlays = null;
        if (doc.Db.Count > 0)
        {
            overlays = new SavedDbOverlays();
            foreach (var pair in doc.Db)
            {
                if (!TryParseDbKey(pair.Key, out int dbType, out int dbRow, out int dbCol))
                    continue;
                string rawVal = pair.Value ?? "";
                if (rawVal.StartsWith("n:", StringComparison.Ordinal))
                {
                    if (int.TryParse(rawVal.AsSpan(2), NumberStyles.Integer, CultureInfo.InvariantCulture, out int numVal))
                    {
                        overlays.Nums.Add(new SavedDbNumCell
                        {
                            Container = (int)DbContainer.CData,
                            Type = dbType,
                            Row = dbRow,
                            Column = dbCol,
                            Value = numVal,
                        });
                    }
                }
                else if (rawVal.StartsWith("s:", StringComparison.Ordinal))
                {
                    overlays.Texts.Add(new SavedDbTextCell
                    {
                        Container = (int)DbContainer.CData,
                        Type = dbType,
                        Row = dbRow,
                        Column = dbCol,
                        Value = rawVal[2..],
                    });
                }
            }
            if (overlays.Nums.Count == 0 && overlays.Texts.Count == 0 && overlays.RowCounts.Count == 0)
                overlays = null;
        }

        string savedAt = ParseR24TimestampToIso(doc.Time);
        long playFrames = Math.Clamp((long)Math.Max(0, doc.PlaySeconds) * 60L, 0L, int.MaxValue);

        string mapFile = !string.IsNullOrWhiteSpace(ctx.MapFile) ? ctx.MapFile : "SampleMapA.mps";
        if (!SaveCodec.IsSafeAssetPath(mapFile))
        {
            issues.Add(new SaveIssue
            {
                Kind = SaveIssueKind.InvalidField,
                Field = "map_file",
                Severity = SaveIssueSeverity.Warning,
                Message = "ignored unsafe map_file path"
            });
            mapFile = "SampleMapA.mps";
        }

        var state = new SaveState
        {
            SavedAt = savedAt,
            PlayFrames = playFrames,
            MapId = ctx.MapId > 0 ? ctx.MapId : 1005,
            MapFile = mapFile,
            LeaderX = 0,
            LeaderY = 0,
            Facing = 2,
            Vars = vars,
            StrVars = strVars,
            SysVars = sysVars,
            SysStrVars = sysStrVars,
            CommonSelf = commonSelf,
            DbOverlays = overlays,
            SourceFormat = SaveFormatIds.R24Wsv,
            SourceVersion = FormatVersionNumber,
        };

        // Mark map event 0 completed so SampleMapA new-game intro never replays on load.
        state.MapEvents.Add(new SavedMapEvent
        {
            Id = 0,
            Active = null,
            InstanceId = null,
            Runs = false,
            Starts = 1,
            StartsOnPage = 1,
            Self = new EventSelfVars { Id = 0, NumMap = new Dictionary<int, int> { [100] = 1 } },
        });

        if (!string.IsNullOrWhiteSpace(doc.Bgm))
        {
            string bgmPath = doc.Bgm.Replace('\\', '/').Trim();
            if (SaveCodec.IsSafeAssetPath(bgmPath))
            {
                state.Audio.Add(new SavedAudio
                {
                    Channel = 0,
                    File = bgmPath,
                    Volume = Math.Clamp(doc.BgmVolume, 0, 100),
                    Loop = true,
                    Tempo = 100,
                });
            }
            else
            {
                issues.Add(new SaveIssue
                {
                    Kind = SaveIssueKind.InvalidField,
                    Field = "bgm",
                    Severity = SaveIssueSeverity.Warning,
                    Message = "ignored unsafe BGM asset path"
                });
                losses.Categories.Add("unsafe_bgm_path");
                losses.Details.Add("dropped unsafe BGM asset path during R24 import");
            }
        }

        if (unmappedNumbers > 0)
        {
            losses.Categories.Add("r24_runtime_vars");
            losses.Details.Add($"ignored {unmappedNumbers} Unity R24-only runtime numeric key(s)");
        }
        state.LossManifest = losses;

        SaveMigrator.Normalize(state, audit);
        SaveMigrator.ApplyRetailPostLoadTriggerIfNeeded(state, audit);
        SaveMigrator.InspectSuspiciousLocks(state.Vars, audit);
        return state;
    }

    private static bool HasMeaningfulSaveData(R24WsvDocument doc) =>
        doc.HasRecognizedSaveData
        || doc.HasEvent
        || doc.Event != 0
        || doc.Pc != 0
        || doc.Hub != -1
        || doc.Rounds != 0
        || !string.IsNullOrWhiteSpace(doc.Time)
        || doc.PlaySeconds != 0
        || !string.IsNullOrWhiteSpace(doc.Created)
        || doc.Scene != 0
        || !string.IsNullOrWhiteSpace(doc.Bgm)
        || doc.BgmVolume != 70
        || doc.Db.Count > 0
        || doc.Sv.Count > 0
        || doc.Numbers.Count > 0
        || doc.Strings.Count > 0;

    /// <summary>Convert an LWSMF <see cref="SaveState"/> into a canonical <see cref="R24WsvDocument"/>.</summary>
    public static R24WsvDocument FromSaveState(SaveState state, DateTime? nowOverride = null)
    {
        ArgumentNullException.ThrowIfNull(state);
        int hour = state.Vars != null && state.Vars.Count > 4 ? state.Vars[4] : 0;
        int v62 = state.Vars != null && state.Vars.Count > 62 ? state.Vars[62] : 0;
        int v64 = state.Vars != null && state.Vars.Count > 64 ? state.Vars[64] : 0;
        bool isDay = hour is >= 5 and <= 16;
        int hub = isDay ? 251 : 245;
        int scene = v62 >= 1 ? 2 : (v64 == 1 ? 1 : 0);

        DateTime stamp = ParseIsoOrNow(state.SavedAt, nowOverride);
        string stampText = stamp.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        int playSeconds = (int)Math.Clamp(Math.Max(0L, state.PlayFrames) / 60L, 0L, int.MaxValue);

        var doc = new R24WsvDocument
        {
            Event = hub,
            HasEvent = true,
            Pc = 0,
            Hub = hub,
            Rounds = 0,
            Time = stampText,
            PlaySeconds = playSeconds,
            Created = stampText,
            Scene = scene,
            BgmVolume = 70,
        };

        if (state.Audio != null)
        {
            SavedAudio? bgm = null;
            SavedAudio? bgs = null;
            for (int i = 0; i < state.Audio.Count; i++)
            {
                SavedAudio a = state.Audio[i];
                if (a == null || string.IsNullOrWhiteSpace(a.File)) continue;
                if (a.Channel == 0 && bgm == null) bgm = a;
                else if (a.Channel == 1 && bgs == null) bgs = a;
            }
            SavedAudio? chosen = bgm ?? bgs;
            if (chosen != null)
            {
                doc.Bgm = chosen.File.Replace('\\', '/').Trim();
                doc.BgmVolume = Math.Clamp(chosen.Volume, 0, 100);
            }
        }

        if (state.DbOverlays != null)
        {
            foreach (SavedDbNumCell cell in state.DbOverlays.Nums)
            {
                if (cell == null || cell.Container != (int)DbContainer.CData) continue;
                if (cell.Type < 0 || cell.Row < 0 || cell.Column < 0) continue;
                doc.Db[$"c:{cell.Type}:{cell.Row}:{cell.Column}"] = "n:" + cell.Value.ToString(CultureInfo.InvariantCulture);
            }
            foreach (SavedDbTextCell cell in state.DbOverlays.Texts)
            {
                if (cell == null || cell.Container != (int)DbContainer.CData) continue;
                if (cell.Type < 0 || cell.Row < 0 || cell.Column < 0) continue;
                doc.Db[$"c:{cell.Type}:{cell.Row}:{cell.Column}"] = "s:" + (cell.Value ?? "");
            }
        }

        if (state.CommonSelf != null)
        {
            foreach (EventSelfVars bank in state.CommonSelf)
            {
                if (bank == null || bank.Id < 0) continue;
                int[] expanded = bank.ExpandNums();
                int end = Math.Min(expanded.Length, Magic.SelfArgBase + Magic.SelfSlotsPerGroup);
                for (int idx = Magic.SelfArgBase; idx < end; idx++)
                {
                    int val = expanded[idx];
                    if (val == 0) continue;
                    int selfIndex = idx - Magic.SelfArgBase;
                    doc.Sv[bank.Id * 1000 + selfIndex] = val;
                }
            }
        }

        if (state.Vars != null)
        {
            int limit = Math.Min(state.Vars.Count, Variables.MaxSlots);
            for (int id = 0; id < limit; id++)
            {
                int val = state.Vars[id];
                if (val == 0) continue;
                doc.Numbers[Magic.VarBase + id] = val;
            }
        }

        if (state.SysVars != null)
        {
            int limit = Math.Min(state.SysVars.Count, Variables.MaxSlots);
            for (int id = 0; id < limit; id++)
            {
                int val = state.SysVars[id];
                if (val == 0) continue;
                doc.Numbers[Magic.SysBase + id] = val;
            }
        }

        // Canonical write: string variables always use 3000000 + id.
        if (state.StrVars != null)
        {
            int limit = Math.Min(state.StrVars.Count, Variables.MaxSlots);
            for (int id = 0; id < limit; id++)
            {
                string val = state.StrVars[id];
                if (string.IsNullOrEmpty(val)) continue;
                doc.Strings[Magic.StrBase + id] = val;
            }
        }

        if (state.SysStrVars != null)
        {
            int limit = Math.Min(state.SysStrVars.Count, Variables.MaxSlots);
            for (int id = 0; id < limit; id++)
            {
                string val = state.SysStrVars[id];
                if (string.IsNullOrEmpty(val)) continue;
                doc.Strings[Magic.SysBase + Magic.SysStrOffset + id] = val;
            }
        }

        return doc;
    }

    private static bool TryParseDbKey(string key, out int type, out int row, out int col)
    {
        type = row = col = 0;
        if (string.IsNullOrEmpty(key) || !key.StartsWith("c:", StringComparison.Ordinal)) return false;
        string[] parts = key.Split(':');
        if (parts.Length != 4) return false;
        return int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out type) && type >= 0
            && int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out row) && row >= 0
            && int.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out col) && col >= 0;
    }

    private static string ParseR24TimestampToIso(string raw)
    {
        if (!string.IsNullOrWhiteSpace(raw)
            && DateTime.TryParseExact(
                raw.Trim(),
                "yyyy-MM-dd HH:mm:ss",
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeLocal,
                out DateTime parsed))
        {
            return parsed.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture);
        }
        return DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
    }

    private static DateTime ParseIsoOrNow(string? iso, DateTime? nowOverride)
    {
        if (!string.IsNullOrWhiteSpace(iso)
            && DateTime.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTime parsed))
        {
            return parsed;
        }
        return nowOverride ?? DateTime.UtcNow;
    }

    private static string FormatWsvSummary(R24WsvDocument doc)
    {
        int day = doc.Numbers.TryGetValue(Magic.VarBase + WolfIds.VarDay, out int d) ? d : 0;
        int hour = doc.Numbers.TryGetValue(Magic.VarBase + 4, out int h) ? h : 0;
        int minute = doc.Numbers.TryGetValue(Magic.VarBase + 5, out int m) ? m : 0;
        int gold = doc.Numbers.TryGetValue(Magic.VarBase + 7, out int g) ? g : 0;
        long secs = Math.Max(0, doc.PlaySeconds);
        long ph = secs / 3600L;
        long pm = (secs / 60L) % 60L;
        long ps = secs % 60L;
        return $"Day {day} {hour:D2}:{minute:D2} {gold}G ({ph:D2}:{pm:D2}:{ps:D2})";
    }

    public SaveProbeResult Probe(ReadOnlySpan<byte> payload, SaveProbeContext ctx)
    {
        string kind = DetectEnvelopeKind(payload);
        if (string.IsNullOrEmpty(kind))
            return SaveProbeResult.None();

        if (!TryDecodeUtf8Strict(payload, out string text))
            return SaveProbeResult.None("R24 save payload is not valid UTF-8");
        if (kind == "wsv")
        {
            if (!ParseWsv(text, out R24WsvDocument? doc, out string err) || doc == null)
                return SaveProbeResult.None(err);
            return new SaveProbeResult
            {
                Match = SaveMatch.Exact,
                FormatId = FormatId,
                FormatLabel = "Unity 重制版 R24（.wsv）",
                SourceVersion = FormatVersionNumber,
                IsBundle = false,
                IsImportable = true,
                Summary = FormatWsvSummary(doc),
            };
        }
        if (kind == "z1")
        {
            if (!ParseZ1(text, out int slot, out R24WsvDocument? doc, out string err) || doc == null)
                return SaveProbeResult.None(err);
            return new SaveProbeResult
            {
                Match = SaveMatch.Exact,
                FormatId = FormatId,
                FormatLabel = "Unity 重制版 R24（WOLFSAVE-Z1）",
                SourceVersion = FormatVersionNumber,
                IsBundle = false,
                IsImportable = true,
                BundleSlots = [slot],
                Summary = FormatWsvSummary(doc),
            };
        }
        if (kind == "b1")
        {
            if (!ParseB1(text, out R24BundleDocument? bundle, out string err) || bundle == null)
                return SaveProbeResult.None(err);
            var validSlots = new List<int>();
            var probeIssues = new List<SaveIssue>();
            if (bundle.SkippedSlotZero)
            {
                probeIssues.Add(new SaveIssue
                {
                    Kind = SaveIssueKind.InvalidField,
                    Field = "slot",
                    Severity = SaveIssueSeverity.Warning,
                    Message = "已自动跳过自动存档槽位（Slot 0）"
                });
            }
            foreach (int s in bundle.Slots.Keys)
            {
                if (s >= 1 && s <= RetailSaveTransfer.MaxVisibleSaveSlots)
                    validSlots.Add(s);
                else if (s > RetailSaveTransfer.MaxVisibleSaveSlots)
                {
                    probeIssues.Add(new SaveIssue
                    {
                        Kind = SaveIssueKind.InvalidField,
                        Field = "slot",
                        Severity = SaveIssueSeverity.Warning,
                        Message = $"已跳过超出 {RetailSaveTransfer.MaxVisibleSaveSlots} 槽显示上限的存档 save_{s:00}"
                    });
                }
            }
            validSlots.Sort();
            if (validSlots.Count == 0)
            {
                return SaveProbeResult.None($"WOLFSAVE-B1 中未包含 1..{RetailSaveTransfer.MaxVisibleSaveSlots} 范围内的有效槽位");
            }
            string firstSummary = FormatWsvSummary(bundle.Slots[validSlots[0]]);
            return new SaveProbeResult
            {
                Match = SaveMatch.Exact,
                FormatId = FormatId,
                FormatLabel = "Unity 重制版 R24 整包（WOLFSAVE-B1）",
                SourceVersion = FormatVersionNumber,
                IsBundle = true,
                IsImportable = true,
                BundleSlots = validSlots.ToArray(),
                Summary = $"{validSlots.Count} 个槽位（首槽：{firstSummary}）",
                Issues = probeIssues,
            };
        }
        return SaveProbeResult.None();
    }

    public SaveImportResult Import(ReadOnlyMemory<byte> payload, SaveImportContext ctx)
    {
        if (ctx.IsSystem)
        {
            return SaveImportResult.Fail("Unity R24 .wsv/WOLFSAVE-Z1 is a gameplay slot format, not a system save");
        }
        string kind = DetectEnvelopeKind(payload.Span);
        if (string.IsNullOrEmpty(kind))
        {
            return SaveImportResult.Fail("unrecognized Unity R24 save format", SaveIssueKind.BadMagic);
        }
        if (kind == "b1")
        {
            return SaveImportResult.Fail("file is a multi-slot WOLFSAVE-B1 bundle; use ImportR24BundleToSaveDir", SaveIssueKind.UnsupportedContainer);
        }

        if (!TryDecodeUtf8Strict(payload.Span, out string text))
            return SaveImportResult.Fail("R24 save payload is not valid UTF-8", SaveIssueKind.InvalidField);
        R24WsvDocument? doc;
        string parseErr;
        if (kind == "z1")
        {
            if (!ParseZ1(text, out _, out doc, out parseErr) || doc == null)
            {
                SaveIssueKind errKind = parseErr.Contains("CRC-32", StringComparison.Ordinal)
                    ? SaveIssueKind.BadChecksum
                    : SaveIssueKind.InvalidField;
                return SaveImportResult.Fail(parseErr, errKind);
            }
        }
        else
        {
            if (!ParseWsv(text, out doc, out parseErr) || doc == null)
            {
                return SaveImportResult.Fail(parseErr, SaveIssueKind.InvalidField);
            }
        }

        SaveState state = ToSaveState(doc, ctx, out SaveAuditReport audit, out SaveLossManifest losses, out List<SaveIssue> issues);
        if (!SaveSlotStore.ValidateSaveState(state, out string valErr))
        {
            return SaveImportResult.Fail("converted Unity R24 save failed validation: " + valErr);
        }

        return new SaveImportResult
        {
            Ok = true,
            State = state,
            Provenance = new SaveProvenance
            {
                FormatId = FormatId,
                FormatLabel = kind == "z1" ? "Unity 重制版 R24（WOLFSAVE-Z1）" : "Unity 重制版 R24（.wsv）",
                SourceVersion = FormatVersionNumber,
                FileName = ctx.FileName,
            },
            Issues = issues,
            Losses = losses,
            Audit = audit,
        };
    }

    public SaveExportResult Export(SaveState state, SaveExportContext ctx)
    {
        if (state == null) return SaveExportResult.Fail("save state is null");
        if (ctx.IsSystem) return SaveExportResult.Fail("Unity R24 .wsv export does not support system saves");
        R24WsvDocument doc = FromSaveState(state);
        string text = SerializeWsv(doc);
        return new SaveExportResult
        {
            Ok = true,
            Payload = AtomicFileIo.Utf8NoBom.GetBytes(text),
            SourceVersion = FormatVersionNumber,
        };
    }
}

/// <summary>Export-only adapter emitting single-slot <c>WOLFSAVE-Z1</c> text envelopes for Unity R24.</summary>
public sealed class R24Z1SaveAdapter : ISaveFormatAdapter
{
    public string FormatId => SaveFormatIds.R24Z1;
    public string FormatLabel => "Unity 重制版 R24 单槽（WOLFSAVE-Z1 .txt）";
    public int ProbeOrder => 36;

    // Probing and importing of WOLFSAVE-Z1 are handled directly by R24WsvSaveAdapter.
    public SaveProbeResult Probe(ReadOnlySpan<byte> payload, SaveProbeContext ctx) => SaveProbeResult.None();

    public SaveImportResult Import(ReadOnlyMemory<byte> payload, SaveImportContext ctx) =>
        SaveFormatRegistry.R24Wsv.Import(payload, ctx);

    public SaveExportResult Export(SaveState state, SaveExportContext ctx)
    {
        if (state == null) return SaveExportResult.Fail("save state is null");
        if (ctx.IsSystem) return SaveExportResult.Fail("Unity R24 WOLFSAVE-Z1 export does not support system saves");
        int slot = Math.Max(1, ctx.SlotNumber);
        R24WsvDocument doc = R24WsvSaveAdapter.FromSaveState(state);
        string z1 = R24WsvSaveAdapter.SerializeZ1(slot, doc);
        return new SaveExportResult
        {
            Ok = true,
            Payload = AtomicFileIo.Utf8NoBom.GetBytes(z1),
            SourceVersion = R24WsvSaveAdapter.FormatVersionNumber,
        };
    }
}
