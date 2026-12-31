using System;
using System.Buffers;
using System.Collections.Generic;
using System.Text;

namespace Lwsmf.Core;

/// <summary>
/// RPG Maker MV / HBOX compatible <c>LZString.compressToBase64</c> and
/// <c>LZString.decompressFromBase64</c> operating over UTF-16 code units.
/// </summary>
public static class LzStringCodec
{
    /// <summary>Default output ceiling (4M UTF-16 chars = 8 MiB) guarding against zip-bomb payloads.</summary>
    public const int DefaultMaxOutputChars = 4 * 1024 * 1024;

    private static readonly string[] SingleCharStrings = BuildSingleCharStrings();

    private static string[] BuildSingleCharStrings()
    {
        var table = new string[256];
        for (int i = 0; i < table.Length; i++)
            table[i] = ((char)i).ToString();
        return table;
    }

    private static string CharToString(int ch) =>
        (uint)ch < (uint)SingleCharStrings.Length ? SingleCharStrings[ch] : ((char)ch).ToString();

    /// <summary>Compress a UTF-16 string into LZString Base64 matching <c>js/libs/lz-string.js</c>.</summary>
    public static string CompressToBase64(string input)
    {
        ArgumentNullException.ThrowIfNull(input);
        List<ushort> units = CompressUnits(input);
        int byteLen = units.Count * 2;
        byte[] raw = ArrayPool<byte>.Shared.Rent(byteLen);
        try
        {
            for (int i = 0; i < units.Count; i++)
            {
                ushort u = units[i];
                raw[i * 2] = (byte)(u >> 8);
                raw[i * 2 + 1] = (byte)(u & 0xFF);
            }
            return Convert.ToBase64String(raw, 0, byteLen);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(raw);
        }
    }

    /// <summary>
    /// Decompress an LZString Base64 string back into UTF-16 characters.
    /// Returns <see langword="null"/> on empty, corrupted, truncated, or oversized input.
    /// </summary>
    public static string? DecompressFromBase64(string? base64, int maxOutputChars = DefaultMaxOutputChars)
    {
        if (string.IsNullOrEmpty(base64) || maxOutputChars <= 0) return null;
        if (base64.Length > SaveCodec.MaxSaveBytes * 2L) return null;

        // Strip ASCII whitespace while strictly rejecting any non-Base64 character.
        char[] cleanChars = ArrayPool<char>.Shared.Rent(base64.Length);
        byte[]? rawBuf = null;
        ushort[]? units = null;
        try
        {
            int cleanLen = 0;
            for (int i = 0; i < base64.Length; i++)
            {
                char ch = base64[i];
                if (ch is ' ' or '\t' or '\r' or '\n') continue;
                if (!IsBase64Char(ch)) return null;
                cleanChars[cleanLen++] = ch;
            }
            if (cleanLen == 0 || (cleanLen & 3) != 0) return null;

            int maxRawBytes = (cleanLen / 4) * 3;
            if (maxRawBytes > SaveCodec.MaxSaveBytes) return null;

            rawBuf = ArrayPool<byte>.Shared.Rent(maxRawBytes);
            if (!Convert.TryFromBase64Chars(cleanChars.AsSpan(0, cleanLen), rawBuf.AsSpan(0, maxRawBytes), out int rawLen))
            {
                return null;
            }
            if (rawLen == 0 || (rawLen & 1) != 0) return null;

            int unitCount = rawLen / 2;
            units = ArrayPool<ushort>.Shared.Rent(unitCount);
            for (int i = 0; i < unitCount; i++)
            {
                units[i] = (ushort)((rawBuf[i * 2] << 8) | rawBuf[i * 2 + 1]);
            }

            return DecompressUnits(units, unitCount, maxOutputChars);
        }
        finally
        {
            ArrayPool<char>.Shared.Return(cleanChars);
            if (rawBuf != null) ArrayPool<byte>.Shared.Return(rawBuf);
            if (units != null) ArrayPool<ushort>.Shared.Return(units);
        }
    }

    private static bool IsBase64Char(char ch) =>
        (ch >= 'A' && ch <= 'Z')
        || (ch >= 'a' && ch <= 'z')
        || (ch >= '0' && ch <= '9')
        || ch == '+'
        || ch == '/'
        || ch == '=';

    private readonly record struct TrieEdge(int Parent, char Ch);

    private static List<ushort> CompressUnits(string input)
    {
        // Integer-keyed trie avoids per-character string concatenation while preserving
        // exact UTF-16 code unit ordering (including unpaired surrogates).
        var edges = new Dictionary<TrieEdge, int>(Math.Min(4096, Math.Max(64, input.Length)));
        var pendingSingles = new HashSet<int>();
        var firstChars = new List<char>(Math.Min(1024, Math.Max(32, input.Length / 2))) { '\0', '\0', '\0' };
        int enlargeIn = 2;
        int dictSize = 3;
        int numBits = 2;
        var result = new List<ushort>(Math.Max(16, input.Length / 4));
        int bitBuffer = 0;
        int bitCount = 0;

        void WriteBits(int value, int count)
        {
            for (int i = 0; i < count; i++)
            {
                bitBuffer = (bitBuffer << 1) | (value & 1);
                if (bitCount == 15)
                {
                    result.Add((ushort)bitBuffer);
                    bitBuffer = 0;
                    bitCount = 0;
                }
                else
                {
                    bitCount++;
                }
                value >>= 1;
            }
        }

        void EmitToken(int nodeId)
        {
            if (pendingSingles.Remove(nodeId))
            {
                int first = firstChars[nodeId];
                if (first < 256)
                {
                    WriteBits(0, numBits);
                    WriteBits(first, 8);
                }
                else
                {
                    WriteBits(1, numBits);
                    WriteBits(first, 16);
                }
                enlargeIn--;
                if (enlargeIn == 0)
                {
                    enlargeIn = 1 << numBits;
                    numBits++;
                }
            }
            else
            {
                WriteBits(nodeId, numBits);
            }

            enlargeIn--;
            if (enlargeIn == 0)
            {
                enlargeIn = 1 << numBits;
                numBits++;
            }
        }

        int wNode = 0;
        for (int i = 0; i < input.Length; i++)
        {
            char c = input[i];
            var singleEdge = new TrieEdge(0, c);
            if (!edges.TryGetValue(singleEdge, out int cNode))
            {
                cNode = dictSize++;
                edges[singleEdge] = cNode;
                firstChars.Add(c);
                pendingSingles.Add(cNode);
            }

            if (wNode == 0)
            {
                wNode = cNode;
                continue;
            }

            var wcEdge = new TrieEdge(wNode, c);
            if (edges.TryGetValue(wcEdge, out int wcNode))
            {
                wNode = wcNode;
                continue;
            }

            EmitToken(wNode);
            edges[wcEdge] = dictSize++;
            firstChars.Add(firstChars[wNode]);
            wNode = cNode;
        }

        if (wNode != 0)
        {
            EmitToken(wNode);
        }

        // End-of-stream marker (2) followed by zero-bit padding to complete the final 16-bit word.
        WriteBits(2, numBits);
        while (true)
        {
            bitBuffer <<= 1;
            if (bitCount == 15)
            {
                result.Add((ushort)bitBuffer);
                break;
            }
            bitCount++;
        }

        return result;
    }

    private static string? DecompressUnits(ushort[] units, int unitCount, int maxOutputChars)
    {
        if (unitCount <= 0) return null;

        int maxDictionaryEntries = Math.Min(512 * 1024, Math.Max(64, maxOutputChars));
        long maxDictionaryChars = Math.Max(1024L, (long)maxOutputChars * 4L);
        long dictionaryChars = 0;
        int initialRent = Math.Min(256, maxDictionaryEntries);
        string?[] dictionary = ArrayPool<string?>.Shared.Rent(initialRent);
        int dictCount = 3;
        dictionary[0] = null;
        dictionary[1] = null;
        dictionary[2] = null;
        try
        {
            int enlargeIn = 4;
            int numBits = 3;
            var result = new StringBuilder(Math.Min(maxOutputChars, Math.Max(64, unitCount * 3)));
            int position = 32768;
            int index = 1;
            int current = units[0];
            bool overread = false;

            int ReadBits(int count)
            {
                int value = 0;
                int power = 1;
                for (int i = 0; i < count; i++)
                {
                    if (position == 0)
                    {
                        if (index >= unitCount)
                        {
                            overread = true;
                            return 0;
                        }
                        current = units[index++];
                        position = 32768;
                    }
                    int bit = (current & position) != 0 ? 1 : 0;
                    position >>= 1;
                    value |= bit * power;
                    power <<= 1;
                }
                return value;
            }

            bool TryAddDictionaryEntry(string text, out int addedIndex)
            {
                addedIndex = -1;
                if (dictCount >= maxDictionaryEntries) return false;
                if (text.Length > maxDictionaryChars - dictionaryChars) return false;
                if (dictCount == dictionary.Length)
                {
                    int nextSize = Math.Min(maxDictionaryEntries, dictionary.Length * 2);
                    string?[] grown = ArrayPool<string?>.Shared.Rent(nextSize);
                    Array.Copy(dictionary, grown, dictCount);
                    ArrayPool<string?>.Shared.Return(dictionary, clearArray: true);
                    dictionary = grown;
                }
                addedIndex = dictCount;
                dictionary[dictCount++] = text;
                dictionaryChars += text.Length;
                return true;
            }

            int code = ReadBits(2);
            if (overread) return null;
            string entry;
            if (code == 0)
            {
                int ch = ReadBits(8);
                if (overread) return null;
                entry = CharToString(ch);
            }
            else if (code == 1)
            {
                int ch = ReadBits(16);
                if (overread) return null;
                entry = CharToString(ch);
            }
            else if (code == 2)
            {
                return "";
            }
            else
            {
                return null;
            }

            if (entry.Length > maxOutputChars) return null;
            if (!TryAddDictionaryEntry(entry, out _)) return null;
            string w = entry;
            result.Append(w);

            while (true)
            {
                if (numBits >= 30) return null;
                code = ReadBits(numBits);
                if (overread) return null;
                if (code == 0)
                {
                    int ch = ReadBits(8);
                    if (overread) return null;
                    entry = ((char)ch).ToString();
                    if (!TryAddDictionaryEntry(entry, out code)) return null;
                    enlargeIn--;
                }
                else if (code == 1)
                {
                    int ch = ReadBits(16);
                    if (overread) return null;
                    entry = ((char)ch).ToString();
                    if (!TryAddDictionaryEntry(entry, out code)) return null;
                    enlargeIn--;
                }
                else if (code == 2)
                {
                    return result.ToString();
                }

                if (enlargeIn == 0)
                {
                    if (numBits >= 30) return null;
                    enlargeIn = 1 << numBits;
                    numBits++;
                }

                if (code >= 0 && code < dictCount && dictionary[code] != null)
                {
                    entry = dictionary[code]!;
                }
                else if (code == dictCount)
                {
                    entry = w + w[0];
                }
                else
                {
                    return null;
                }

                if (entry.Length > maxOutputChars - result.Length) return null;
                result.Append(entry);
                if (w.Length + 1 > maxDictionaryChars - dictionaryChars) return null;
                if (!TryAddDictionaryEntry(w + entry[0], out _)) return null;
                enlargeIn--;
                w = entry;

                if (enlargeIn == 0)
                {
                    if (numBits >= 30) return null;
                    enlargeIn = 1 << numBits;
                    numBits++;
                }
            }
        }
        finally
        {
            ArrayPool<string?>.Shared.Return(dictionary, clearArray: true);
        }
    }
}
