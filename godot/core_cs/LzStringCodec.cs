using System;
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

    /// <summary>Compress a UTF-16 string into LZString Base64 matching <c>js/libs/lz-string.js</c>.</summary>
    public static string CompressToBase64(string input)
    {
        ArgumentNullException.ThrowIfNull(input);
        List<ushort> units = CompressUnits(input);
        byte[] raw = new byte[units.Count * 2];
        for (int i = 0; i < units.Count; i++)
        {
            ushort u = units[i];
            raw[i * 2] = (byte)(u >> 8);
            raw[i * 2 + 1] = (byte)(u & 0xFF);
        }
        return Convert.ToBase64String(raw);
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
        var cleanChars = new char[base64.Length];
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

        byte[] rawBuf = new byte[maxRawBytes];
        if (!Convert.TryFromBase64Chars(cleanChars.AsSpan(0, cleanLen), rawBuf, out int rawLen))
        {
            return null;
        }
        if (rawLen == 0 || (rawLen & 1) != 0) return null;

        int unitCount = rawLen / 2;
        ushort[] units = new ushort[unitCount];
        for (int i = 0; i < unitCount; i++)
        {
            units[i] = (ushort)((rawBuf[i * 2] << 8) | rawBuf[i * 2 + 1]);
        }

        return DecompressUnits(units, maxOutputChars);
    }

    private static bool IsBase64Char(char ch) =>
        (ch >= 'A' && ch <= 'Z')
        || (ch >= 'a' && ch <= 'z')
        || (ch >= '0' && ch <= '9')
        || ch == '+'
        || ch == '/'
        || ch == '=';

    private static List<ushort> CompressUnits(string input)
    {
        // Ordinal compares raw UTF-16 code units, preserving unpaired surrogates identically to JS strings.
        var dictionary = new Dictionary<string, int>(StringComparer.Ordinal);
        var dictionaryToCreate = new HashSet<string>(StringComparer.Ordinal);
        string w = "";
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

        void EmitToken(string token)
        {
            if (dictionaryToCreate.Contains(token))
            {
                int first = token[0];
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
                dictionaryToCreate.Remove(token);
            }
            else
            {
                WriteBits(dictionary[token], numBits);
            }

            enlargeIn--;
            if (enlargeIn == 0)
            {
                enlargeIn = 1 << numBits;
                numBits++;
            }
        }

        for (int i = 0; i < input.Length; i++)
        {
            string c = input.Substring(i, 1);
            if (!dictionary.ContainsKey(c))
            {
                dictionary[c] = dictSize++;
                dictionaryToCreate.Add(c);
            }

            string wc = w + c;
            if (dictionary.ContainsKey(wc))
            {
                w = wc;
                continue;
            }

            EmitToken(w);
            dictionary[wc] = dictSize++;
            w = c;
        }

        if (w.Length > 0)
        {
            EmitToken(w);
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

    private static string? DecompressUnits(ushort[] units, int maxOutputChars)
    {
        if (units.Length == 0) return null;

        const int MaxDictionaryEntries = 512 * 1024;
        var dictionary = new List<string?>(256) { null, null, null };
        int enlargeIn = 4;
        int numBits = 3;
        var result = new StringBuilder();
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
                    if (index >= units.Length)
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

        int code = ReadBits(2);
        if (overread) return null;
        string entry;
        if (code == 0)
        {
            int ch = ReadBits(8);
            if (overread) return null;
            entry = ((char)ch).ToString();
        }
        else if (code == 1)
        {
            int ch = ReadBits(16);
            if (overread) return null;
            entry = ((char)ch).ToString();
        }
        else if (code == 2)
        {
            return "";
        }
        else
        {
            return null;
        }

        dictionary.Add(entry);
        string w = entry;
        result.Append(w);

        while (true)
        {
            if (numBits > 30) return null;
            code = ReadBits(numBits);
            if (overread) return null;
            if (code == 0)
            {
                int ch = ReadBits(8);
                if (overread || dictionary.Count >= MaxDictionaryEntries) return null;
                entry = ((char)ch).ToString();
                dictionary.Add(entry);
                code = dictionary.Count - 1;
                enlargeIn--;
            }
            else if (code == 1)
            {
                int ch = ReadBits(16);
                if (overread || dictionary.Count >= MaxDictionaryEntries) return null;
                entry = ((char)ch).ToString();
                dictionary.Add(entry);
                code = dictionary.Count - 1;
                enlargeIn--;
            }
            else if (code == 2)
            {
                return result.ToString();
            }

            if (enlargeIn == 0)
            {
                enlargeIn = 1 << numBits;
                numBits++;
            }

            if (code >= 0 && code < dictionary.Count && dictionary[code] != null)
            {
                entry = dictionary[code]!;
            }
            else if (code == dictionary.Count)
            {
                entry = w + w[0];
            }
            else
            {
                return null;
            }

            if (entry.Length > maxOutputChars - result.Length) return null;
            result.Append(entry);
            if (dictionary.Count >= MaxDictionaryEntries) return null;
            dictionary.Add(w + entry[0]);
            enlargeIn--;
            w = entry;

            if (enlargeIn == 0)
            {
                enlargeIn = 1 << numBits;
                numBits++;
            }
        }
    }
}
