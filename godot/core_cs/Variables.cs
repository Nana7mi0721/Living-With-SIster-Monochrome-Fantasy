using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace Lwsmf.Core;

public sealed class Variables
{
    public const int MaxSlots = 65536;

    private readonly List<int> _nums = new();
    private readonly List<string> _strings = new();
    private readonly List<int> _sysNums = new();
    private readonly List<string> _sysStrings = new();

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
        _strings[index] = value ?? "";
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
        RestoreStrings(_strings, strings);
        RestoreInts(_sysNums, sysNums);
        RestoreStrings(_sysStrings, sysStrings);
    }

    private static void RestoreInts(List<int> target, List<int>? source)
    {
        target.Clear();
        if (source == null) return;
        int n = Math.Min(source.Count, MaxSlots);
        target.EnsureCapacity(n);
        for (int i = 0; i < n; i++) target.Add(source[i]);
    }

    private static void RestoreStrings(List<string> target, List<string>? source)
    {
        target.Clear();
        if (source == null) return;
        int n = Math.Min(source.Count, MaxSlots);
        target.EnsureCapacity(n);
        for (int i = 0; i < n; i++) target.Add(source[i] ?? "");
    }

    public string GetSysStr(int index) => index >= 0 && index < _sysStrings.Count ? _sysStrings[index] : "";

    public void SetSysStr(int index, string value)
    {
        if (index < 0 || index >= MaxSlots) return;
        while (index >= _sysStrings.Count) _sysStrings.Add("");
        _sysStrings[index] = value ?? "";
    }
}

public sealed class SelfVars
{
    public const int TotalSlots = Magic.SelfGroups * Magic.SelfSlotsPerGroup; // 1000

    private readonly int[] _nums = new int[TotalSlots];
    private readonly string[] _strings = new string[TotalSlots];

    public SelfVars()
    {
        Array.Fill(_strings, "");
    }

    public int Get(int index)
    {
        if (index >= 0 && index < TotalSlots) return _nums[index];
        return 0;
    }

    public void Set(int index, int value)
    {
        if (index >= 0 && index < TotalSlots)
        {
            _nums[index] = value;
        }
    }

    public string GetStr(int index)
    {
        if (index >= 0 && index < TotalSlots) return _strings[index];
        return "";
    }

    public void SetStr(int index, string value)
    {
        if (index >= 0 && index < TotalSlots)
        {
            _strings[index] = value ?? "";
        }
    }

    /// <summary>Carry a finished page's self variables onto the event state.</summary>
    public void CopyFrom(SelfVars other)
    {
        Array.Copy(other._nums, _nums, TotalSlots);
        Array.Copy(other._strings, _strings, TotalSlots);
    }

    public int[] SnapshotNums() => (int[])_nums.Clone();
    public string[] SnapshotStrings() => (string[])_strings.Clone();
    public ReadOnlySpan<int> NumsSpan => _nums;
    public ReadOnlySpan<string> StringsSpan => _strings;

    public void Restore(EventSelfVars saved) => Restore(saved.ExpandNums(), saved.ExpandStrings());

    public void Restore(int[]? nums, string[]? strings)
    {
        Array.Clear(_nums);
        if (nums != null) Array.Copy(nums, _nums, Math.Min(nums.Length, TotalSlots));
        Array.Fill(_strings, "");
        if (strings != null)
        {
            int n = Math.Min(strings.Length, TotalSlots);
            for (int i = 0; i < n; i++) _strings[i] = strings[i] ?? "";
        }
    }

    public SelfVars Clone()
    {
        var clone = new SelfVars();
        clone.CopyFrom(this);
        return clone;
    }
}
