using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Lwsmf.Core;

public static class TextExpander
{
    public const int MaxExpandedChars = EventVm.MaxStringChars;
    public const int MaxRecursionDepth = 16;
    public const int MaxTotalExpansions = 256;
    public const int MaxTotalWork = 8 * 1024 * 1024;

    private sealed class ExpandBudget
    {
        public int RemainingExpansions;
        public int RemainingWork;
        public readonly StringBuilder Scratch = new();
        public HashSet<int>? FailedOpens;
    }

    /// <summary>
    /// Expand variable and database escapes. <paramref name="readDb"/> receives the WOLF
    /// database kind (0 = \cdb, 1 = \sdb, 2 = \udb) plus type/row/column and returns the cell
    /// text; without it the database escapes stay verbatim for a caller that cannot read cells.
    /// </summary>
    public static string Expand(string text, Instance inst, Variables vars,
        Func<int, int, int, int, string>? readDb = null)
    {
        if (string.IsNullOrEmpty(text))
            return text;
        if (text.Length > MaxExpandedChars)
            return text.Substring(0, MaxExpandedChars);
        if (!text.Contains('\\'))
            return text;

        var budget = new ExpandBudget
        {
            RemainingExpansions = MaxTotalExpansions,
            RemainingWork = MaxTotalWork,
        };
        return ExpandInternal(text, inst, vars, readDb, recursionDepth: 0, budget);
    }

    // Recursive calls only pass slices containing a backslash from an already bounded input.
    private static string ExpandInternal(string text, Instance inst, Variables vars,
        Func<int, int, int, int, string>? readDb, int recursionDepth, ExpandBudget budget)
    {
        if (recursionDepth >= MaxRecursionDepth || budget.RemainingExpansions <= 0 || budget.RemainingWork <= 0)
            return text;

        const int maxExpansionsPerCall = 64;
        int callBudget = Math.Min(maxExpansionsPerCall, budget.RemainingExpansions);
        HashSet<int>? prevFailedOpens = budget.FailedOpens;
        budget.FailedOpens = null;
        try
        {
            if (TryExpandSinglePass(text, inst, vars, readDb, recursionDepth, callBudget, budget, out string singlePass))
                return singlePass;

            string current = text;
            for (int pass = 0; pass < callBudget; pass++)
            {
                if (budget.RemainingExpansions <= 0 || budget.RemainingWork <= 0)
                    break;
                budget.FailedOpens?.Clear();
                if (!TryExpandOnce(current, inst, vars, readDb, recursionDepth, budget, out string next, out bool truncated))
                    break;
                current = next;
                if (truncated)
                    break;
            }
            return current;
        }
        finally
        {
            budget.FailedOpens = prevFailedOpens;
        }
    }

    private static bool TryExpandSinglePass(string text, Instance inst, Variables vars,
        Func<int, int, int, int, string>? readDb, int recursionDepth, int maxExpansions, ExpandBudget budget, out string result)
    {
        ReadOnlySpan<char> span = text.AsSpan();
        StringBuilder? sb = null;
        int copyFrom = 0;
        int expansions = 0;
        int openBrackets = 0;
        int scanBracketFrom = 0;
        int i = 0;

        while (i < span.Length)
        {
            if (budget.RemainingWork <= 0)
                break;
            int rel = span.Slice(i).IndexOf('\\');
            if (rel < 0)
                break;
            int bs = i + rel;
            budget.RemainingWork -= rel + 1;

            for (int k = scanBracketFrom; k < bs; k++)
            {
                char ch = span[k];
                if (ch == '[') openBrackets++;
                else if (ch == ']' && openBrackets > 0) openBrackets--;
            }
            scanBracketFrom = bs;

            if (!TryParseEscape(span, bs, inst, vars, readDb, recursionDepth, budget, out int end, out string replacement, out bool bodyHasBackslash))
            {
                i = bs + 1;
                continue;
            }

            // Escapes inside unclosed brackets, nested escapes, replacements introducing escapes,
            // or boundary limits fall back to the right-to-left loop so precedence, budget, and
            // truncation stay identical.
            if (openBrackets > 0 || bodyHasBackslash || replacement.Contains('\\') || expansions >= maxExpansions || budget.RemainingExpansions <= 0)
            {
                result = text;
                return false;
            }

            int litLen = bs - copyFrom;
            int currentLen = sb?.Length ?? 0;
            if (currentLen + litLen + replacement.Length > MaxExpandedChars)
            {
                result = text;
                return false;
            }

            if (sb == null)
            {
                sb = budget.Scratch;
                sb.Clear();
                sb.EnsureCapacity(Math.Min(MaxExpandedChars, Math.Max(text.Length, 32)));
            }
            if (litLen > 0)
                sb.Append(text, copyFrom, litLen);
            if (replacement.Length > 0)
                sb.Append(replacement);

            copyFrom = end;
            scanBracketFrom = end;
            i = end;
            expansions++;
            budget.RemainingExpansions--;
        }

        if (sb == null)
        {
            result = text;
            return true;
        }

        int tailLen = text.Length - copyFrom;
        if (sb.Length + tailLen > MaxExpandedChars)
        {
            result = text;
            return false;
        }
        if (tailLen > 0)
            sb.Append(text, copyFrom, tailLen);

        result = sb.ToString();
        return true;
    }

    private static bool TryExpandOnce(string text, Instance inst, Variables vars,
        Func<int, int, int, int, string>? readDb, int recursionDepth, ExpandBudget budget, out string expanded, out bool truncated)
    {
        ReadOnlySpan<char> span = text.AsSpan();
        int searchEnd = span.Length;
        while (searchEnd > 0)
        {
            if (budget.RemainingWork <= 0)
                break;
            int i = span.Slice(0, searchEnd).LastIndexOf('\\');
            if (i < 0)
            {
                budget.RemainingWork -= searchEnd;
                break;
            }
            budget.RemainingWork -= searchEnd - i;
            searchEnd = i;

            if (TryParseEscape(span, i, inst, vars, readDb, recursionDepth, budget, out int end, out string replacement, out _))
            {
                budget.RemainingExpansions--;
                int prefixLen = Math.Min(i, MaxExpandedChars);
                int remaining = MaxExpandedChars - prefixLen;
                int replaceLen = Math.Min(replacement.Length, remaining);
                remaining -= replaceLen;
                int suffixAvail = text.Length - end;
                int suffixLen = Math.Min(suffixAvail, remaining);
                truncated = prefixLen < i || replaceLen < replacement.Length || suffixLen < suffixAvail;

                var sb = budget.Scratch;
                sb.Clear();
                sb.EnsureCapacity(prefixLen + replaceLen + suffixLen);
                if (prefixLen > 0)
                    sb.Append(text, 0, prefixLen);
                if (replaceLen > 0)
                    sb.Append(replacement, 0, replaceLen);
                if (suffixLen > 0)
                    sb.Append(text, end, suffixLen);
                expanded = sb.ToString();
                return true;
            }
        }

        expanded = text;
        truncated = false;
        return false;
    }

    private static bool TryParseEscape(ReadOnlySpan<char> text, int start, Instance inst, Variables vars,
        Func<int, int, int, int, string>? readDb, int recursionDepth, ExpandBudget budget, out int end, out string replacement,
        out bool bodyHasBackslash)
    {
        end = start;
        replacement = "";
        bodyHasBackslash = false;

        int j = start + 1;
        while (j < text.Length && (char.IsAsciiLetter(text[j]) || text[j] == '_'))
        {
            j++;
        }
        if (j == start + 1) return false;

        ReadOnlySpan<char> name = text.Slice(start + 1, j - (start + 1));
        if (j >= text.Length || text[j] != '[') return false;

        int close = FindClose(text, j, budget);
        if (close < 0) return false;
        ReadOnlySpan<char> body = text.Slice(j + 1, close - (j + 1));
        bodyHasBackslash = body.Contains('\\');
        end = close + 1;

        int dbKind = name.Equals("udb", StringComparison.OrdinalIgnoreCase) ? 2
            : name.Equals("sdb", StringComparison.OrdinalIgnoreCase) ? 1
            : name.Equals("cdb", StringComparison.OrdinalIgnoreCase) ? 0
            : -1;
        if (dbKind >= 0)
        {
            // A database escape is a cell read, not a colour: [type:row:column], each
            // field itself an expression.
            if (readDb == null) return false;
            replacement = ReadDb(body, dbKind, inst, vars, readDb, recursionDepth, budget);
            return true;
        }

        if (!int.TryParse(body.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int index)) return false;

        if (name.Equals("s", StringComparison.OrdinalIgnoreCase)
            || name.Equals("corgs", StringComparison.OrdinalIgnoreCase))
        {
            replacement = vars.GetStr(index);
            return true;
        }

        if (name.Equals("cself", StringComparison.OrdinalIgnoreCase)
            || name.Equals("self", StringComparison.OrdinalIgnoreCase)
            || name.Equals("cself_s", StringComparison.OrdinalIgnoreCase)
            || name.Equals("self_s", StringComparison.OrdinalIgnoreCase))
        {
            int slot = inst.Program.SelfBase + index;
            string s = inst.Self.GetStr(slot);
            if (string.IsNullOrEmpty(s))
            {
                replacement = (index % 100) is >= 5 and <= 9 ? string.Empty : inst.Self.Get(slot).ToString();
            }
            else
            {
                replacement = s;
            }
            return true;
        }

        if (name.Equals("v", StringComparison.OrdinalIgnoreCase)
            || name.Equals("corgv", StringComparison.OrdinalIgnoreCase))
        {
            replacement = vars.Get(index).ToString();
            return true;
        }

        if (name.Equals("sys", StringComparison.OrdinalIgnoreCase)
            || name.Equals("csys", StringComparison.OrdinalIgnoreCase))
        {
            replacement = vars.GetSys(index).ToString();
            return true;
        }

        return false;
    }

    /// <summary>
    /// Resolve the three colon-separated database coordinates. Split at bracket depth
    /// zero so a nested escape such as \udb[\cself[90]:\cself[10]:8] keeps its fields.
    /// </summary>
    private static string ReadDb(ReadOnlySpan<char> body, int kind, Instance inst, Variables vars,
        Func<int, int, int, int, string> readDb, int recursionDepth, ExpandBudget budget)
    {
        int start0 = 0, len0 = 0;
        int start1 = 0, len1 = 0;
        int start2 = 0, len2 = 0;
        int fieldIndex = 0;
        int depth = 0;
        int from = 0;
        for (int i = 0; i < body.Length; i++)
        {
            if (--budget.RemainingWork < 0)
                return "";
            char c = body[i];
            if (c == '\\')
            {
                i++;
                continue;
            }
            if (c == '[') depth++;
            else if (c == ']') depth--;
            else if (c == ':' && depth == 0)
            {
                if (fieldIndex == 0) { start0 = from; len0 = i - from; }
                else if (fieldIndex == 1) { start1 = from; len1 = i - from; }
                else if (fieldIndex == 2) { start2 = from; len2 = i - from; }
                fieldIndex++;
                from = i + 1;
            }
        }
        if (fieldIndex == 0) { start0 = from; len0 = body.Length - from; }
        else if (fieldIndex == 1) { start1 = from; len1 = body.Length - from; }
        else if (fieldIndex == 2) { start2 = from; len2 = body.Length - from; }
        int fieldCount = fieldIndex + 1;

        int Coord(ReadOnlySpan<char> slice)
        {
            if (!slice.Contains('\\'))
            {
                return int.TryParse(slice.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int direct) ? direct : 0;
            }
            if (recursionDepth + 1 >= MaxRecursionDepth || budget.RemainingExpansions <= 0 || budget.RemainingWork <= 0)
            {
                return 0;
            }
            string field = ExpandInternal(slice.ToString(), inst, vars, readDb, recursionDepth + 1, budget).Trim();
            return int.TryParse(field, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) ? value : 0;
        }

        int c0 = fieldCount > 0 ? Coord(body.Slice(start0, len0)) : 0;
        int c1 = fieldCount > 1 ? Coord(body.Slice(start1, len1)) : 0;
        int c2 = fieldCount > 2 ? Coord(body.Slice(start2, len2)) : 0;
        return readDb(kind, c0, c1, c2);
    }

    /// <summary>Matching ']' with bracket depth, skipping escaped characters.</summary>
    private static int FindClose(ReadOnlySpan<char> text, int open, ExpandBudget budget)
    {
        if (budget.FailedOpens != null && budget.FailedOpens.Contains(open))
            return -1;
        if (budget.RemainingWork <= 0)
            return -1;

        int depth = 0;
        List<int>? openStack = null;
        for (int i = open; i < text.Length; i++)
        {
            if (--budget.RemainingWork < 0)
                return -1;
            char c = text[i];
            if (c == '\\')
            {
                i++;
                continue;
            }
            if (c == '[')
            {
                depth++;
                if (depth > 1)
                {
                    openStack ??= new List<int> { open };
                    openStack.Add(i);
                }
            }
            else if (c == ']')
            {
                depth--;
                if (openStack != null && openStack.Count > 0)
                    openStack.RemoveAt(openStack.Count - 1);
                if (depth == 0) return i;
            }
        }
        budget.FailedOpens ??= new HashSet<int>();
        budget.FailedOpens.Add(open);
        if (openStack != null)
        {
            for (int k = 0; k < openStack.Count; k++)
                budget.FailedOpens.Add(openStack[k]);
        }
        return -1;
    }
}
