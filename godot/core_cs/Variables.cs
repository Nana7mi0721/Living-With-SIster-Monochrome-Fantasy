using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace Lwsmf.Core;

public sealed class Variables
{
    public const int MaxSlots = 65536;
    // Global UTF-16 character cap across strings, sysStrings, and tracked SelfVars (128 MiB).
    public const long MaxTotalStringChars = 64L * 1024 * 1024;

    private readonly List<int> _nums = new();
    private readonly List<string> _strings = new();
    private readonly List<int> _sysNums = new();
    private readonly List<string> _sysStrings = new();
    private long _stringChars;

    public long TotalStringChars => _stringChars;

    internal string ClampForExternalBudget(long externalChars, int oldLen, string? value)
    {
        string safe = value ?? "";
        long remaining = MaxTotalStringChars - (_stringChars + externalChars) + oldLen;
        if (remaining <= 0)
            return "";
        return safe.Length <= remaining ? safe : safe.Substring(0, (int)remaining);
    }

    public int Get(int index) => index >= 0 && index < _nums.Count ? _nums[index] : 0;

    public void Set(int index, int value)
    {
        if (index < 0 || index >= MaxSlots) return;
        while (index >= _nums.Count) _nums.Add(0);
        _nums[index] = value;
    }

    public string GetStr(int index) => index >= 0 && index < _strings.Count ? _strings[index] : "";

    public void SetStr(int index, string value)
    {
        if (index < 0 || index >= MaxSlots) return;
        while (index >= _strings.Count) _strings.Add("");
        int oldLen = _strings[index].Length;
        string next = ClampForWrite(oldLen, value);
        _strings[index] = next;
        _stringChars += next.Length - oldLen;
    }

    public int GetSys(int index) => index >= 0 && index < _sysNums.Count ? _sysNums[index] : 0;

    public void SetSys(int index, int value)
    {
        if (index < 0 || index >= MaxSlots) return;
        while (index >= _sysNums.Count) _sysNums.Add(0);
        _sysNums[index] = value;
    }

    public List<int> SnapshotNums() => new(_nums);
    public List<string> SnapshotStrings() => new(_strings);
    public List<int> SnapshotSysNums() => new(_sysNums);
    public List<string> SnapshotSysStrings() => new(_sysStrings);

    public ReadOnlySpan<int> NumsSpan => CollectionsMarshal.AsSpan(_nums);
    public ReadOnlySpan<string> StringsSpan => CollectionsMarshal.AsSpan(_strings);
    public ReadOnlySpan<int> SysNumsSpan => CollectionsMarshal.AsSpan(_sysNums);
    public ReadOnlySpan<string> SysStringsSpan => CollectionsMarshal.AsSpan(_sysStrings);

    public void Clear() => Restore(null, null, null, null);

    public void Restore(List<int>? nums, List<string>? strings, List<int>? sysNums, List<string>? sysStrings)
    {
        RestoreInts(_nums, nums);
        _stringChars = 0;
        _stringChars += RestoreStrings(_strings, strings, MaxTotalStringChars);
        RestoreInts(_sysNums, sysNums);
        _stringChars += RestoreStrings(_sysStrings, sysStrings, Math.Max(0L, MaxTotalStringChars - _stringChars));
    }

    private string ClampForWrite(int oldLen, string? value)
    {
        string safe = value ?? "";
        long remaining = MaxTotalStringChars - _stringChars + oldLen;
        if (remaining <= 0)
            return "";
        return safe.Length <= remaining ? safe : safe.Substring(0, (int)remaining);
    }

    private static void RestoreInts(List<int> target, List<int>? source)
    {
        target.Clear();
        if (source == null) return;
        int n = Math.Min(source.Count, MaxSlots);
        target.EnsureCapacity(n);
        for (int i = 0; i < n; i++) target.Add(source[i]);
    }

    private static long RestoreStrings(List<string> target, List<string>? source, long budget)
    {
        target.Clear();
        if (source == null || budget <= 0) return 0;
        int n = Math.Min(source.Count, MaxSlots);
        target.EnsureCapacity(n);
        long used = 0;
        for (int i = 0; i < n; i++)
        {
            string s = source[i] ?? "";
            long remaining = budget - used;
            if (remaining <= 0)
            {
                target.Add("");
                continue;
            }
            if (s.Length > remaining)
                s = s.Substring(0, (int)remaining);
            target.Add(s);
            used += s.Length;
        }
        return used;
    }

    public string GetSysStr(int index) => index >= 0 && index < _sysStrings.Count ? _sysStrings[index] : "";

    public void SetSysStr(int index, string value)
    {
        if (index < 0 || index >= MaxSlots) return;
        while (index >= _sysStrings.Count) _sysStrings.Add("");
        int oldLen = _sysStrings[index].Length;
        string next = ClampForWrite(oldLen, value);
        _sysStrings[index] = next;
        _stringChars += next.Length - oldLen;
    }
}

public sealed class SelfVars
{
    public const int TotalSlots = Magic.SelfGroups * Magic.SelfSlotsPerGroup; // 1000

    private static readonly int[] EmptyNums = new int[TotalSlots];
    private static readonly string[] EmptyStrings = new string[TotalSlots];

    static SelfVars() => Array.Fill(EmptyStrings, "");

    private int[] _nums = EmptyNums;
    private string[] _strings = EmptyStrings;
    private bool _ownsNums;
    private bool _ownsStrings;
    private long _stringChars;

    public long TotalStringChars => _stringChars;

    public int Get(int index) => (uint)index < TotalSlots ? _nums[index] : 0;

    public void Set(int index, int value)
    {
        if ((uint)index >= TotalSlots || _nums[index] == value) return;
        if (!_ownsNums)
        {
            _nums = (int[])_nums.Clone();
            _ownsNums = true;
        }
        _nums[index] = value;
    }

    public string GetStr(int index) => (uint)index < TotalSlots ? _strings[index] : "";

    public void SetStr(int index, string value)
    {
        if ((uint)index >= TotalSlots) return;
        string old = _strings[index];
        value ??= "";
        if (value == old) return;
        int remaining = (int)(Variables.MaxTotalStringChars - _stringChars + old.Length);
        if (value.Length > remaining)
        {
            if (value.AsSpan(0, remaining).SequenceEqual(old)) return;
            value = value[..remaining];
        }
        if (!_ownsStrings)
        {
            _strings = (string[])_strings.Clone();
            _ownsStrings = true;
        }
        _strings[index] = value;
        _stringChars += value.Length - old.Length;
    }

    /// <summary>Both owners must detach the affected bank before changing a shared slot.</summary>
    public void CopyFrom(SelfVars other)
    {
        if (ReferenceEquals(this, other)) return;
        _nums = other._nums;
        _strings = other._strings;
        _ownsNums = other._ownsNums = false;
        _ownsStrings = other._ownsStrings = false;
        _stringChars = other._stringChars;
    }

    public int[] SnapshotNums() => (int[])_nums.Clone();
    public string[] SnapshotStrings() => (string[])_strings.Clone();
    public ReadOnlySpan<int> NumsSpan => _nums;
    public ReadOnlySpan<string> StringsSpan => _strings;

    public void Restore(EventSelfVars saved) => Restore(saved.ExpandNums(), saved.ExpandStrings());

    public void Restore(int[]? nums, string[]? strings)
    {
        _nums = EmptyNums;
        _strings = EmptyStrings;
        _ownsNums = _ownsStrings = false;
        _stringChars = 0;
        if (nums != null)
        {
            int n = Math.Min(nums.Length, TotalSlots);
            for (int i = 0; i < n; i++) Set(i, nums[i]);
        }
        if (strings != null)
        {
            int n = Math.Min(strings.Length, TotalSlots);
            for (int i = 0; i < n && _stringChars < Variables.MaxTotalStringChars; i++)
                SetStr(i, strings[i]);
        }
    }

    public SelfVars Clone()
    {
        var clone = new SelfVars();
        clone.CopyFrom(this);
        return clone;
    }
}
