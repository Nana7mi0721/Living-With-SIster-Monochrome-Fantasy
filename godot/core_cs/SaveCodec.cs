using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Unicode;
using System.Threading;

namespace Lwsmf.Core;

public sealed class EventSelfVars
{
    [JsonPropertyName("id")] public int Id { get; set; }

    // Dense arrays remain for saves written before the sparse format. New saves
    // leave them empty and use the index maps below.
    [JsonPropertyName("nums")] public int[] Nums { get; set; } = Array.Empty<int>();
    [JsonPropertyName("strings")] public string[] Strings { get; set; } = Array.Empty<string>();
    [JsonPropertyName("num_map")] public Dictionary<int, int>? NumMap { get; set; }
    [JsonPropertyName("str_map")] public Dictionary<int, string>? StrMap { get; set; }

    public static EventSelfVars Pack(int id, int[] nums, string[] strings)
    {
        Dictionary<int, int>? numMap = null;
        int numLimit = Math.Min(nums.Length, SelfVars.TotalSlots);
        for (int i = 0; i < numLimit; i++)
        {
            if (nums[i] == 0) continue;
            numMap ??= new Dictionary<int, int>();
            numMap[i] = nums[i];
        }
        Dictionary<int, string>? strMap = null;
        int strLimit = Math.Min(strings.Length, SelfVars.TotalSlots);
        for (int i = 0; i < strLimit; i++)
        {
            if (string.IsNullOrEmpty(strings[i])) continue;
            strMap ??= new Dictionary<int, string>();
            strMap[i] = strings[i];
        }
        return new EventSelfVars { Id = id, NumMap = numMap, StrMap = strMap };
    }

    /// <summary>Expand to a dense array, ignoring keys outside [0, SelfVars.TotalSlots) so a
    /// hand-edited save cannot allocate unboundedly or index out of range.</summary>
    public int[] ExpandNums()
    {
        int denseLen = Nums == null ? 0 : Math.Min(Nums.Length, SelfVars.TotalSlots);
        if (NumMap == null || NumMap.Count == 0) return TrimDense(Nums);
        int length = denseLen;
        foreach (int key in NumMap.Keys)
        {
            if (key >= 0 && key < SelfVars.TotalSlots) length = Math.Max(length, key + 1);
        }
        var nums = new int[length];
        if (denseLen > 0) Array.Copy(Nums!, nums, denseLen);
        foreach (var pair in NumMap)
        {
            if (pair.Key >= 0 && pair.Key < SelfVars.TotalSlots) nums[pair.Key] = pair.Value;
        }
        return nums;
    }

    public string[] ExpandStrings()
    {
        int denseLen = Strings == null ? 0 : Math.Min(Strings.Length, SelfVars.TotalSlots);
        if (StrMap == null || StrMap.Count == 0) return TrimDense(Strings);
        int length = denseLen;
        foreach (int key in StrMap.Keys)
        {
            if (key >= 0 && key < SelfVars.TotalSlots) length = Math.Max(length, key + 1);
        }
        var strings = new string[length];
        Array.Fill(strings, "");
        for (int i = 0; i < denseLen; i++)
        {
            strings[i] = Strings![i] ?? "";
        }
        foreach (var pair in StrMap)
        {
            if (pair.Key >= 0 && pair.Key < SelfVars.TotalSlots) strings[pair.Key] = pair.Value ?? "";
        }
        return strings;
    }

    private static int[] TrimDense(int[]? nums)
    {
        if (nums == null) return Array.Empty<int>();
        return nums.Length <= SelfVars.TotalSlots ? nums : nums[..SelfVars.TotalSlots];
    }

    private static string[] TrimDense(string[]? strings)
    {
        if (strings == null) return Array.Empty<string>();
        if (strings.Length <= SelfVars.TotalSlots) return strings;
        return strings[..SelfVars.TotalSlots];
    }

    /// <summary>Reject banks that would corrupt the 1000-slot arena once expanded.</summary>
    public bool IsValid()
    {
        if (Id < 0) return false;
        if (Nums is { Length: > SelfVars.TotalSlots }) return false;
        if (Strings != null)
        {
            if (Strings.Length > SelfVars.TotalSlots) return false;
            foreach (string? value in Strings)
            {
                if (value == null) return false;
            }
        }
        if (NumMap != null)
        {
            foreach (var pair in NumMap)
            {
                if (pair.Key < 0 || pair.Key >= SelfVars.TotalSlots) return false;
            }
        }
        if (StrMap != null)
        {
            foreach (var pair in StrMap)
            {
                if (pair.Key < 0 || pair.Key >= SelfVars.TotalSlots) return false;
                if (pair.Value == null) return false;
            }
        }
        return true;
    }
}

public sealed class SavedLoop
{
    [JsonPropertyName("block")] public int Block { get; set; }
    [JsonPropertyName("remaining")] public long Remaining { get; set; }
}

/// <summary>One live EventVm coroutine: enough to resume at the same pc/wait without replay.</summary>
public sealed class SavedInstance
{
    [JsonPropertyName("id")] public int Id { get; set; }
    [JsonPropertyName("parent_id")] public int? ParentId { get; set; }
    [JsonPropertyName("event_id")] public int EventId { get; set; }
    [JsonPropertyName("pc")] public int Pc { get; set; }
    [JsonPropertyName("return_to")] public int? ReturnTo { get; set; }
    [JsonPropertyName("kind")] public string Kind { get; set; } = "ce";
    [JsonPropertyName("page")] public int Page { get; set; } = -1;
    [JsonPropertyName("is_parallel")] public bool? IsParallel { get; set; }
    [JsonPropertyName("wait_kind")] public int WaitKind { get; set; }
    [JsonPropertyName("wait_frames")] public uint WaitFrames { get; set; }
    [JsonPropertyName("wait_block")] public int WaitBlock { get; set; }
    [JsonPropertyName("wait_child")] public int WaitChild { get; set; }
    [JsonPropertyName("wait_key_target")] public int WaitKeyTarget { get; set; }
    [JsonPropertyName("wait_key_mask")] public uint WaitKeyMask { get; set; }
    [JsonPropertyName("loops")] public List<SavedLoop> Loops { get; set; } = new();
    [JsonPropertyName("self")] public EventSelfVars Self { get; set; } = new();
    [JsonPropertyName("self_policy")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? SelfPolicy { get; set; }
}

/// <summary>Persisted VM input-permission and auto-key state (opcodes 125/126).</summary>
public sealed class SavedInputState
{
    [JsonPropertyName("basic_move_deny")] public uint BasicMoveDeny { get; set; }
    [JsonPropertyName("basic_all_deny")] public uint BasicAllDeny { get; set; }
    [JsonPropertyName("device_deny")] public bool DeviceDeny { get; set; }
    [JsonPropertyName("auto_keys")] public uint AutoKeys { get; set; }
    [JsonPropertyName("auto_keys_ttl")] public int AutoKeysTtl { get; set; }
}

public sealed class SavedMapEvent
{
    [JsonPropertyName("id")] public int Id { get; set; }
    [JsonPropertyName("active")] public int? Active { get; set; }
    [JsonPropertyName("instance_id")] public int? InstanceId { get; set; }
    [JsonPropertyName("runs")] public bool Runs { get; set; }
    [JsonPropertyName("starts")] public int Starts { get; set; }
    [JsonPropertyName("starts_on_page")] public int StartsOnPage { get; set; }
    [JsonPropertyName("self")] public EventSelfVars Self { get; set; } = new();
}

public sealed class SavedPicture
{
    [JsonPropertyName("number")] public int Number { get; set; }
    [JsonPropertyName("kind")] public int Kind { get; set; }
    [JsonPropertyName("action")] public int Action { get; set; }
    [JsonPropertyName("file")] public string File { get; set; } = "";
    [JsonPropertyName("text")] public string Text { get; set; } = "";
    [JsonPropertyName("args")] public List<int> Args { get; set; } = new();
    [JsonPropertyName("anchor")] public int Anchor { get; set; }
    [JsonPropertyName("flags")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, int>? Flags { get; set; }
    /// <summary>Opcode 150 transition/animation arguments carried across save/restore.</summary>
    [JsonPropertyName("animate")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<int>? Animate { get; set; }
    /// <summary>Persistent opcode 290 picture effect state (JSON object), preserved for load replay.</summary>
    [JsonPropertyName("effects_290")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? Effects290 { get; set; }
    /// <summary>In-memory presentation payload preserved for rollback snapshots to skip JSON roundtrips.</summary>
    [JsonIgnore]
    internal object? RollbackEffects290 { get; set; }
}

public sealed class SavedAudio
{
    [JsonPropertyName("channel")] public int Channel { get; set; }
    [JsonPropertyName("file")] public string File { get; set; } = "";
    [JsonPropertyName("volume")] public int Volume { get; set; }
    [JsonPropertyName("loop")] public bool Loop { get; set; }
    [JsonPropertyName("loop_point")] public int LoopPoint { get; set; }
    [JsonPropertyName("tempo")] public int Tempo { get; set; } = 100;
    [JsonPropertyName("position_ms")] public int PositionMs { get; set; }
}

public sealed class SavedDialogue
{
    [JsonPropertyName("message")] public string? Message { get; set; }
    [JsonPropertyName("choices")] public List<string> Choices { get; set; } = new();
    [JsonPropertyName("allow_cancel")] public bool AllowCancel { get; set; } = true;
    [JsonPropertyName("pending_choice_index")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? PendingChoiceIndex { get; set; }
}

public sealed class SavedDbNumCell
{
    [JsonPropertyName("c")] public int Container { get; set; }
    [JsonPropertyName("t")] public int Type { get; set; }
    [JsonPropertyName("r")] public int Row { get; set; }
    [JsonPropertyName("k")] public int Column { get; set; }
    [JsonPropertyName("v")] public int Value { get; set; }
}

public sealed class SavedDbTextCell
{
    [JsonPropertyName("c")] public int Container { get; set; }
    [JsonPropertyName("t")] public int Type { get; set; }
    [JsonPropertyName("r")] public int Row { get; set; }
    [JsonPropertyName("k")] public int Column { get; set; }
    [JsonPropertyName("v")] public string Value { get; set; } = "";
}

public sealed class SavedDbRowCount
{
    [JsonPropertyName("c")] public int Container { get; set; }
    [JsonPropertyName("t")] public int Type { get; set; }
    [JsonPropertyName("n")] public int Count { get; set; }
}

/// <summary>Sparse runtime op250 database overrides persisted per save slot.</summary>
public sealed class SavedDbOverlays
{
    [JsonPropertyName("row_counts")] public List<SavedDbRowCount> RowCounts { get; set; } = new();
    [JsonPropertyName("nums")] public List<SavedDbNumCell> Nums { get; set; } = new();
    [JsonPropertyName("texts")] public List<SavedDbTextCell> Texts { get; set; } = new();
}

public sealed class SaveLossManifest
{
    [JsonPropertyName("categories")] public List<string> Categories { get; set; } = new();
    [JsonPropertyName("details")] public List<string> Details { get; set; } = new();
}

/// <summary>Remake save slot (user://); optional provenance fields preserve opaque retail data.</summary>
public sealed class SaveState
{
    public const string SchemaName = "lwsmf.save";
    public const int SchemaVersionNumber = 3;

    private int _schemaVersion = SchemaVersionNumber;
    internal bool HasExplicitSchemaVersion { get; private set; }

    [JsonPropertyName("schema")]
    [JsonRequired]
    public string Schema { get; set; } = SchemaName;

    [JsonPropertyName("schema_version")]
    public int SchemaVersion
    {
        get => _schemaVersion;
        set
        {
            _schemaVersion = value;
            HasExplicitSchemaVersion = true;
        }
    }
    [JsonPropertyName("saved_at")] public string SavedAt { get; set; } = "";
    [JsonPropertyName("play_frames")] public long PlayFrames { get; set; }
    [JsonPropertyName("map_id")] public int MapId { get; set; }
    [JsonPropertyName("map_file")] public string MapFile { get; set; } = "";
    [JsonPropertyName("leader_x")] public int LeaderX { get; set; }
    [JsonPropertyName("leader_y")] public int LeaderY { get; set; }
    [JsonPropertyName("facing")] public int Facing { get; set; } = 2;
    [JsonPropertyName("vars")] public List<int> Vars { get; set; } = new();
    [JsonPropertyName("str_vars")] public List<string> StrVars { get; set; } = new();
    [JsonPropertyName("sys_vars")] public List<int> SysVars { get; set; } = new();
    [JsonPropertyName("sys_str_vars")] public List<string> SysStrVars { get; set; } = new();
    [JsonPropertyName("self_vars")] public List<EventSelfVars> SelfVars { get; set; } = new();
    [JsonPropertyName("common_self")] public List<EventSelfVars> CommonSelf { get; set; } = new();
    [JsonPropertyName("rng_state")] public uint RngState { get; set; }
    [JsonPropertyName("rng_event_state")] public uint RngEventState { get; set; }
    [JsonPropertyName("rng_event_seed")] public uint RngEventSeed { get; set; }
    [JsonPropertyName("rng_draws")] public ulong RngDraws { get; set; }
    [JsonPropertyName("map_events")] public List<SavedMapEvent> MapEvents { get; set; } = new();
    [JsonPropertyName("instances")] public List<SavedInstance> Instances { get; set; } = new();
    [JsonPropertyName("pictures")] public List<SavedPicture> Pictures { get; set; } = new();
    [JsonPropertyName("audio")] public List<SavedAudio> Audio { get; set; } = new();
    [JsonPropertyName("dialogue")] public SavedDialogue? Dialogue { get; set; }
    [JsonPropertyName("db_overlays")] public SavedDbOverlays? DbOverlays { get; set; }

    /// <summary>Opaque WOLF SavePart1 <c>m_vars2New</c> words (preserved verbatim, never conflated with bool switches).</summary>
    [JsonPropertyName("part1_bitmap_words")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public uint[]? Part1BitmapWords { get; set; }

    /// <summary>Raw WOLF SavePart2 version trailer bytes (272 B for 0x8D, 276 B for 0x8E), Base64-encoded.</summary>
    [JsonPropertyName("part2_trailer_base64")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Part2TrailerBase64 { get; set; }

    /// <summary>Origin save format identifier (steam.wolf / dlsite.wolf / hbox.rmmv / native.json).</summary>
    [JsonPropertyName("source_format")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SourceFormat { get; set; }

    /// <summary>Origin engine/file format version (e.g. 0x008C=140, 0x008D=141, 0x008E=142, MV 161).</summary>
    [JsonPropertyName("source_version")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? SourceVersion { get; set; }

    /// <summary>Format-specific opaque template payload (e.g. HBOX JsonEx UTF-8 bytes), Base64-encoded.</summary>
    [JsonPropertyName("opaque_payload_base64")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? OpaquePayloadBase64 { get; set; }

    /// <summary>Structured loss manifest captured on cross-format import.</summary>
    [JsonPropertyName("loss_manifest")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SaveLossManifest? LossManifest { get; set; }

    /// <summary>Persisted VM input-permission and auto-key state (opcodes 125/126); optional for legacy saves.</summary>
    [JsonPropertyName("input_state")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SavedInputState? InputState { get; set; }

    [JsonPropertyName("pending_auto_events")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<int>? PendingAutoEvents { get; set; }

    // Match the loader's legacy timing defaults without mutating the caller or stripping
    // transient pictures and audio before the load audit can account for them.
    internal SaveState WithLegacyTimingDefaults()
    {
        if (Audio is not { Count: <= SaveCodec.MaxAudio } || Audio.Exists(a => a == null)) return this;
        if (PlayFrames >= 0 && !Audio.Exists(a => a.Tempo == 0)) return this;
        var copy = (SaveState)MemberwiseClone();
        copy.PlayFrames = Math.Max(0, PlayFrames);
        copy.Audio = CloneAudioList(Audio);
        foreach (var track in copy.Audio)
            if (track.Tempo == 0) track.Tempo = 100;
        return copy;
    }

    /// <summary>
    /// Deep-copies all mutable collections and nested objects so post-load normalization
    /// and runtime mutations never pollute cached slot snapshots.
    /// </summary>
    internal SaveState CloneForLoadMutation()
    {
        var copy = (SaveState)MemberwiseClone();
        copy.Vars = Vars != null ? new List<int>(Vars) : new List<int>();
        copy.StrVars = StrVars != null ? new List<string>(StrVars) : new List<string>();
        copy.SysVars = SysVars != null ? new List<int>(SysVars) : new List<int>();
        copy.SysStrVars = SysStrVars != null ? new List<string>(SysStrVars) : new List<string>();
        copy.SelfVars = CloneSelfVarsList(SelfVars);
        copy.CommonSelf = CloneSelfVarsList(CommonSelf);
        copy.MapEvents = CloneMapEvents(MapEvents);
        copy.Instances = CloneInstances(Instances);
        copy.Pictures = ClonePictures(Pictures);
        copy.Audio = CloneAudioList(Audio);
        copy.Dialogue = Dialogue != null
            ? new SavedDialogue
            {
                Message = Dialogue.Message,
                Choices = Dialogue.Choices != null ? new List<string>(Dialogue.Choices) : new List<string>(),
                AllowCancel = Dialogue.AllowCancel,
                PendingChoiceIndex = Dialogue.PendingChoiceIndex,
            }
            : null;
        copy.DbOverlays = CloneDbOverlays(DbOverlays);
        copy.PendingAutoEvents = PendingAutoEvents == null ? null : new List<int>(PendingAutoEvents);
        copy.Part1BitmapWords = Part1BitmapWords != null ? (uint[])Part1BitmapWords.Clone() : null;
        copy.LossManifest = LossManifest != null
            ? new SaveLossManifest
            {
                Categories = LossManifest.Categories != null ? new List<string>(LossManifest.Categories) : new List<string>(),
                Details = LossManifest.Details != null ? new List<string>(LossManifest.Details) : new List<string>(),
            }
            : null;
        copy.InputState = InputState != null
            ? new SavedInputState
            {
                BasicMoveDeny = InputState.BasicMoveDeny,
                BasicAllDeny = InputState.BasicAllDeny,
                DeviceDeny = InputState.DeviceDeny,
                AutoKeys = InputState.AutoKeys,
                AutoKeysTtl = InputState.AutoKeysTtl,
            }
            : null;
        return copy;
    }

    private static EventSelfVars CloneSelfVars(EventSelfVars? bank)
    {
        if (bank == null) return new EventSelfVars();
        return new EventSelfVars
        {
            Id = bank.Id,
            Nums = bank.Nums is { Length: > 0 } ? (int[])bank.Nums.Clone() : Array.Empty<int>(),
            Strings = bank.Strings is { Length: > 0 } ? (string[])bank.Strings.Clone() : Array.Empty<string>(),
            NumMap = bank.NumMap != null ? new Dictionary<int, int>(bank.NumMap) : null,
            StrMap = bank.StrMap != null ? new Dictionary<int, string>(bank.StrMap) : null,
        };
    }

    private static List<EventSelfVars> CloneSelfVarsList(List<EventSelfVars>? source)
    {
        var result = new List<EventSelfVars>(source?.Count ?? 0);
        if (source == null) return result;
        for (int i = 0; i < source.Count; i++)
        {
            if (source[i] == null) continue;
            result.Add(CloneSelfVars(source[i]));
        }
        return result;
    }

    private static List<SavedMapEvent> CloneMapEvents(List<SavedMapEvent>? source)
    {
        var result = new List<SavedMapEvent>(source?.Count ?? 0);
        if (source == null) return result;
        for (int i = 0; i < source.Count; i++)
        {
            SavedMapEvent? ev = source[i];
            if (ev == null) continue;
            result.Add(new SavedMapEvent
            {
                Id = ev.Id,
                Active = ev.Active,
                InstanceId = ev.InstanceId,
                Runs = ev.Runs,
                Starts = ev.Starts,
                StartsOnPage = ev.StartsOnPage,
                Self = CloneSelfVars(ev.Self),
            });
        }
        return result;
    }

    private static List<SavedInstance> CloneInstances(List<SavedInstance>? source)
    {
        var result = new List<SavedInstance>(source?.Count ?? 0);
        if (source == null) return result;
        for (int i = 0; i < source.Count; i++)
        {
            SavedInstance? inst = source[i];
            if (inst == null) continue;
            var loops = new List<SavedLoop>(inst.Loops?.Count ?? 0);
            if (inst.Loops != null)
            {
                for (int j = 0; j < inst.Loops.Count; j++)
                {
                    SavedLoop? loop = inst.Loops[j];
                    if (loop == null) continue;
                    loops.Add(new SavedLoop { Block = loop.Block, Remaining = loop.Remaining });
                }
            }
            result.Add(new SavedInstance
            {
                Id = inst.Id,
                ParentId = inst.ParentId,
                EventId = inst.EventId,
                Pc = inst.Pc,
                ReturnTo = inst.ReturnTo,
                Kind = inst.Kind,
                Page = inst.Page,
                IsParallel = inst.IsParallel,
                WaitKind = inst.WaitKind,
                WaitFrames = inst.WaitFrames,
                WaitBlock = inst.WaitBlock,
                WaitChild = inst.WaitChild,
                WaitKeyTarget = inst.WaitKeyTarget,
                WaitKeyMask = inst.WaitKeyMask,
                Loops = loops,
                Self = CloneSelfVars(inst.Self),
                SelfPolicy = inst.SelfPolicy,
            });
        }
        return result;
    }

    private static List<SavedPicture> ClonePictures(List<SavedPicture>? source)
    {
        var result = new List<SavedPicture>(source?.Count ?? 0);
        if (source == null) return result;
        for (int i = 0; i < source.Count; i++)
        {
            SavedPicture? pic = source[i];
            if (pic == null) continue;
            result.Add(new SavedPicture
            {
                Number = pic.Number,
                Kind = pic.Kind,
                Action = pic.Action,
                File = pic.File,
                Text = pic.Text,
                Args = pic.Args != null ? new List<int>(pic.Args) : new List<int>(),
                Anchor = pic.Anchor,
                Flags = pic.Flags != null ? new Dictionary<string, int>(pic.Flags) : null,
                Animate = pic.Animate != null ? new List<int>(pic.Animate) : null,
                Effects290 = pic.Effects290?.Clone(),
                RollbackEffects290 = pic.RollbackEffects290,
            });
        }
        return result;
    }

    private static List<SavedAudio> CloneAudioList(List<SavedAudio>? source)
    {
        var result = new List<SavedAudio>(source?.Count ?? 0);
        if (source == null) return result;
        for (int i = 0; i < source.Count; i++)
        {
            SavedAudio? audio = source[i];
            if (audio == null) continue;
            result.Add(new SavedAudio
            {
                Channel = audio.Channel,
                File = audio.File,
                Volume = audio.Volume,
                Loop = audio.Loop,
                LoopPoint = audio.LoopPoint,
                Tempo = audio.Tempo,
                PositionMs = audio.PositionMs,
            });
        }
        return result;
    }

    private static SavedDbOverlays? CloneDbOverlays(SavedDbOverlays? source)
    {
        if (source == null) return null;
        var rowCounts = new List<SavedDbRowCount>(source.RowCounts?.Count ?? 0);
        if (source.RowCounts != null)
        {
            for (int i = 0; i < source.RowCounts.Count; i++)
            {
                SavedDbRowCount? rc = source.RowCounts[i];
                if (rc == null) continue;
                rowCounts.Add(new SavedDbRowCount
                {
                    Container = rc.Container,
                    Type = rc.Type,
                    Count = rc.Count,
                });
            }
        }
        var nums = new List<SavedDbNumCell>(source.Nums?.Count ?? 0);
        if (source.Nums != null)
        {
            for (int i = 0; i < source.Nums.Count; i++)
            {
                SavedDbNumCell? cell = source.Nums[i];
                if (cell == null) continue;
                nums.Add(new SavedDbNumCell
                {
                    Container = cell.Container,
                    Type = cell.Type,
                    Row = cell.Row,
                    Column = cell.Column,
                    Value = cell.Value,
                });
            }
        }
        var texts = new List<SavedDbTextCell>(source.Texts?.Count ?? 0);
        if (source.Texts != null)
        {
            for (int i = 0; i < source.Texts.Count; i++)
            {
                SavedDbTextCell? cell = source.Texts[i];
                if (cell == null) continue;
                texts.Add(new SavedDbTextCell
                {
                    Container = cell.Container,
                    Type = cell.Type,
                    Row = cell.Row,
                    Column = cell.Column,
                    Value = cell.Value,
                });
            }
        }
        return new SavedDbOverlays
        {
            RowCounts = rowCounts,
            Nums = nums,
            Texts = texts,
        };
    }
}

public enum SaveSlotSource
{
    None = 0,
    Main = 1,
    Backup = 2,
}

public enum SaveReadStatus
{
    Ok = 0,
    NotFound = 1,
    IoError = 2,
    CorruptOrInvalid = 3,
}

/// <summary>Payload, source file, and read status; callers must not overwrite locked or
/// corrupt saves based on a failed read.</summary>
public readonly struct SaveReadResult
{
    public SaveReadResult(SaveState? state, SaveSlotSource source)
        : this(state, source, null, state != null ? SaveReadStatus.Ok : SaveReadStatus.NotFound, "")
    {
    }

    public SaveReadResult(SaveState? state, SaveSlotSource source, SaveAuditReport? audit)
        : this(state, source, audit, state != null ? SaveReadStatus.Ok : SaveReadStatus.NotFound, "")
    {
    }

    public SaveReadResult(SaveState? state, SaveSlotSource source, SaveAuditReport? audit, SaveReadStatus status, string error)
    {
        State = state;
        Source = source;
        Audit = audit;
        Status = status;
        Error = error ?? "";
    }

    public SaveState? State { get; }
    public SaveSlotSource Source { get; }
    public SaveAuditReport? Audit { get; }
    public SaveReadStatus Status { get; }
    public string Error { get; }
    public bool Ok => State != null;
    public string SourceName => SaveCodec.SourceName(Source);
}

public static class SaveCodec
{
    /// <summary>Hard ceiling for one slot; user:// files above it are not parsed.</summary>
    public const int MaxSaveBytes = 8 * 1024 * 1024;
    /// <summary>Live coroutine ceiling (EventVm.MaxInstances); the loader must not build more.</summary>
    public const int MaxInstances = 4096;
    public const int MaxTotalSelfBanks = 8_192;
    public const int MaxExpandedBankNumericSlots = 4_096_000;
    public const int MaxExpandedBankStringSlots = 4_096_000;
    public const int MaxBankStringChars = 32 * 1024 * 1024;
    private const int MaxPc = 10_000_000;
    private const int MaxDialogue = 1_000_000;
    /// <summary>The retail screen never has more live picture slots than this.</summary>
    public const int MaxPictures = 256;
    /// <summary>Exactly one BGM, one BGS and one SE track can be live.</summary>
    public const int MaxAudio = 3;
    public const int MaxPart1BitmapWords = 65_536;
    public const int MaxPart2TrailerBytes = 4096;
    public const int MaxSourceFormatLength = 64;
    public const int MaxLossEntries = 256;
    public const int MaxLossEntryLength = 256;

    // Invalid UTF-8 must fail the read instead of silently decoding replacement chars.
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static string ToJson(SaveState state) =>
        JsonSerializer.Serialize(state, LwsmfJsonContext.SaveIndented.SaveState);

    public static SaveState? FromJson(string json, SaveAuditReport? report = null) =>
        TryFromJson(json, out SaveState? state, out _, report) ? state : null;

    internal static bool TryFromJson(string json, out SaveState? state, out string error, SaveAuditReport? report = null)
    {
        state = null;
        if (string.IsNullOrWhiteSpace(json))
        {
            error = "save JSON is empty";
            return false;
        }
        try
        {
            if (StrictUtf8.GetByteCount(json) > MaxSaveBytes)
            {
                error = $"save JSON exceeds {MaxSaveBytes} bytes";
                return false;
            }
            SaveState? parsed = JsonSerializer.Deserialize(json, LwsmfJsonContext.SaveIndented.SaveState);
            return FinalizeParsedState(parsed, report, out state, out error);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or EncoderFallbackException or ArgumentException)
        {
            error = "malformed save JSON: " + ex.Message;
            return false;
        }
    }

    private static bool FinalizeParsedState(
        SaveState? parsed,
        SaveAuditReport? report,
        out SaveState? state,
        out string error)
    {
        state = null;
        if (parsed == null)
        {
            error = "save JSON root must be an object";
            return false;
        }
        if (parsed.Schema != SaveState.SchemaName)
        {
            error = $"missing or invalid save schema (expected {SaveState.SchemaName})";
            return false;
        }
        if (parsed.SchemaVersion < 0 || parsed.SchemaVersion > SaveState.SchemaVersionNumber)
        {
            error = $"unsupported save schema_version {parsed.SchemaVersion}";
            return false;
        }
        SaveMigrator.Normalize(parsed, report);
        if (parsed.SchemaVersion < 1 || parsed.SchemaVersion > SaveState.SchemaVersionNumber)
        {
            error = $"unsupported save schema_version {parsed.SchemaVersion}";
            return false;
        }
        if (!Validate(parsed))
        {
            error = "save JSON failed schema or semantic validation";
            return false;
        }
        state = parsed;
        error = "";
        return true;
    }

    /// <summary>
    /// Semantic gate that runs before any state reaches the runtime: a malformed slot
    /// must fall back to .bak, never expand keys or index past a 1000-slot bank.
    /// </summary>
    public static bool Validate(SaveState state)
    {
        return Validate(state, checkSurrogates: true);
    }

    /// <summary>
    /// Semantic gate for callers that already scanned the payload for lone surrogates;
    /// the string scan is the expensive part of the gate and must not run twice.
    /// </summary>
    internal static bool Validate(SaveState state, bool checkSurrogates)
    {
        if (!ValidateLoadShape(state)) return false;
        if (checkSurrogates && HasLoneSurrogates(state)) return false;
        if (!ValidVars(state.Vars, state.StrVars)) return false;
        if (!ValidVars(state.SysVars, state.SysStrVars)) return false;
        if (!ValidBanks(state.SelfVars) || !ValidBanks(state.CommonSelf)) return false;
        if (state.PlayFrames < 0 || state.PlayFrames > int.MaxValue) return false;
        if (state.PendingAutoEvents is { Count: > 0 } pending)
        {
            if (pending.Count > WolfDataLoader.MaxCommonEvents) return false;
            var ids = new HashSet<int>();
            foreach (int id in pending)
                if (id < 0 || !ids.Add(id)) return false;
        }

        var byId = new Dictionary<int, SavedInstance>(state.Instances.Count);
        foreach (var inst in state.Instances)
        {
            if (inst == null || !ValidInstance(inst)) return false;
            if (!byId.TryAdd(inst.Id, inst)) return false;
        }

        // Memoized parent-chain verification: 1 = on current path, 2 = verified acyclic.
        var visitState = new Dictionary<int, int>(byId.Count);
        var chain = new List<int>();
        foreach (var inst in state.Instances)
        {
            if (visitState.TryGetValue(inst.Id, out int st) && st == 2) continue;
            chain.Clear();
            SavedInstance? cursor = inst;
            while (cursor != null)
            {
                if (visitState.TryGetValue(cursor.Id, out int curState))
                {
                    if (curState == 2) break;
                    return false;
                }
                visitState[cursor.Id] = 1;
                chain.Add(cursor.Id);
                if (chain.Count > MaxInstances) return false;
                if (cursor.ParentId is not int parentId) break;
                if (!byId.TryGetValue(parentId, out cursor)) return false;
            }
            for (int i = 0; i < chain.Count; i++)
            {
                visitState[chain[i]] = 2;
            }
        }

        var eventIds = new HashSet<int>();
        foreach (var ev in state.MapEvents)
        {
            if (ev == null) return false;
            if (ev.Id < 0 || !eventIds.Add(ev.Id)) return false;
            if (ev.Active is int active && active < -1) return false;
            if (ev.InstanceId is int iid && (iid <= 0 || !byId.ContainsKey(iid))) return false;
            if (ev.Starts < 0 || ev.StartsOnPage < 0) return false;
            if (ev.Self == null || !ev.Self.IsValid()) return false;
        }

        if (state.Pictures.Count > MaxPictures) return false;
        var slots = new HashSet<int>();
        foreach (var pic in state.Pictures)
        {
            if (pic == null || pic.File == null || pic.Text == null || pic.Args == null) return false;
            if (!slots.Add(pic.Number)) return false;
            if (pic.Kind is < 0 or > 255) return false;
            if (pic.Action is < 0 or > 4) return false;
            if (pic.File.Length > 260 || pic.Text.Length > MaxDialogue) return false;
            if (!IsSafeAssetPath(pic.File)) return false;
            if (pic.Args.Count > 32) return false;
            if (pic.Anchor is < 0 or > 255) return false;
            if (pic.Flags != null)
            {
                if (pic.Flags.Count > 16) return false;
                foreach (string key in pic.Flags.Keys)
                {
                    if (string.IsNullOrEmpty(key) || key.Length > 32) return false;
                }
            }
            if (pic.Animate != null && pic.Animate.Count > 32) return false;
            if (pic.Effects290 is JsonElement fx)
            {
                if (fx.ValueKind != JsonValueKind.Object) return false;
                if (ExceedsJsonByteLimit(fx, 32_768)) return false;
            }
        }

        if (state.Audio.Count > MaxAudio) return false;
        var audioChannels = new HashSet<int>();
        foreach (var audio in state.Audio)
        {
            if (audio == null || audio.File == null) return false;
            if (audio.Channel is < 0 or > 2 || !audioChannels.Add(audio.Channel)) return false;
            if (audio.File.Length > 260 || !IsSafeAssetPath(audio.File)) return false;
            if (audio.Volume is < 0 or > 200) return false;
            if (audio.LoopPoint < 0 || audio.LoopPoint > 86_400 * 60 || audio.Tempo is < 25 or > 400) return false;
            if (audio.PositionMs < 0 || audio.PositionMs > 86_400_000) return false;
        }

        if (state.Dialogue != null)
        {
            if (state.Dialogue.Message is { Length: > MaxDialogue }) return false;
            if (state.Dialogue.Choices == null || state.Dialogue.Choices.Count > 64) return false;
            if (state.Dialogue.PendingChoiceIndex is int index && (uint)index >= (uint)state.Dialogue.Choices.Count) return false;
            foreach (string choice in state.Dialogue.Choices)
            {
                if (choice == null || choice.Length > MaxDialogue) return false;
            }
        }
        if (state.DbOverlays != null)
        {
            if (state.DbOverlays.RowCounts == null || state.DbOverlays.Nums == null || state.DbOverlays.Texts == null) return false;
            if (state.DbOverlays.RowCounts.Count > 4096) return false;
            if (state.DbOverlays.Nums.Count > 100_000 || state.DbOverlays.Texts.Count > 100_000) return false;
            foreach (var rc in state.DbOverlays.RowCounts)
            {
                if (rc == null || rc.Container is < 0 or > 2 || rc.Type is < 0 or > 4096 || rc.Count is < 0 or > 100_000) return false;
            }
            foreach (var cell in state.DbOverlays.Nums)
            {
                if (cell == null || cell.Container is < 0 or > 2 || cell.Type is < 0 or > 4096 || cell.Row is < 0 or > 100_000 || cell.Column is < 0 or > 4096) return false;
            }
            foreach (var cell in state.DbOverlays.Texts)
            {
                if (cell == null || cell.Container is < 0 or > 2 || cell.Type is < 0 or > 4096 || cell.Row is < 0 or > 100_000 || cell.Column is < 0 or > 4096) return false;
                if (cell.Value == null || cell.Value.Length > MaxDialogue) return false;
            }
        }
        if (state.Part1BitmapWords is { Length: > MaxPart1BitmapWords }) return false;
        if (state.Part2TrailerBase64 != null && !TryDecodeBase64Bounded(state.Part2TrailerBase64, MaxPart2TrailerBytes, out _)) return false;
        if (state.OpaquePayloadBase64 != null && !TryDecodeBase64Bounded(state.OpaquePayloadBase64, MaxSaveBytes, out _)) return false;
        if (state.SourceFormat is { Length: > MaxSourceFormatLength }) return false;
        if (state.LossManifest != null)
        {
            if (state.LossManifest.Categories == null || state.LossManifest.Categories.Count > MaxLossEntries) return false;
            if (state.LossManifest.Details == null || state.LossManifest.Details.Count > MaxLossEntries) return false;
            foreach (string? cat in state.LossManifest.Categories)
            {
                if (cat == null || cat.Length > MaxLossEntryLength) return false;
            }
            foreach (string? detail in state.LossManifest.Details)
            {
                if (detail == null || detail.Length > MaxLossEntryLength) return false;
            }
        }
        if (state.InputState != null)
        {
            if (state.InputState.AutoKeysTtl is < 0 or > 16) return false;
        }
        return true;
    }

    /// <summary>
    /// Cheap structural gate for a decoded slot: rejects payloads that cannot be applied
    /// before live state is torn down. Semantic validation already ran while decoding.
    /// </summary>
    internal static bool ValidateLoadShape(SaveState? state)
    {
        if (state == null) return false;
        if (state.Schema != SaveState.SchemaName) return false;
        if (state.SchemaVersion < 1 || state.SchemaVersion > SaveState.SchemaVersionNumber) return false;
        if (state.MapId < 0) return false;
        if (state.MapFile == null || state.SavedAt == null) return false;
        if (state.MapFile.Length > 260 || state.SavedAt.Length > 64) return false;
        if (!IsSafeAssetPath(state.MapFile)) return false;
        if (state.Vars == null || state.StrVars == null || state.SysVars == null || state.SysStrVars == null) return false;
        if (state.SelfVars == null || state.CommonSelf == null) return false;
        if (state.MapEvents == null || state.Instances == null) return false;
        if (state.Pictures == null || state.Audio == null) return false;
        if (state.Instances.Count > MaxInstances || state.MapEvents.Count > MaxInstances) return false;
        if (!ValidateBankStorageBudget(state)) return false;
        return true;
    }

    /// <summary>Decode Base64 strictly within <paramref name="maxDecodedBytes"/> without unbounded allocation.</summary>
    public static bool TryDecodeBase64Bounded(string? base64, int maxDecodedBytes, out byte[] decoded)
    {
        decoded = Array.Empty<byte>();
        if (base64 == null || maxDecodedBytes < 0) return false;
        if (base64.Length == 0) return true;
        // Quick upper-bound check allowing folded-line whitespace before allocating.
        long base64Chars = (((long)maxDecodedBytes + 2L) / 3L) * 4L;
        long maxEncodedEstimate = base64Chars + (base64Chars / 8L) + 64L;
        if (base64.Length > maxEncodedEstimate || base64.Length > MaxSaveBytes * 2L) return false;
        int bufLen = Math.Min(maxDecodedBytes, (int)Math.Min(int.MaxValue, ((long)base64.Length + 3) / 4 * 3));
        byte[] buffer = bufLen > 0 ? new byte[bufLen] : Array.Empty<byte>();
        if (!Convert.TryFromBase64String(base64, buffer, out int written) || written > maxDecodedBytes)
        {
            return false;
        }
        if (written == buffer.Length)
        {
            decoded = buffer;
        }
        else
        {
            decoded = new byte[written];
            Buffer.BlockCopy(buffer, 0, decoded, 0, written);
        }
        return true;
    }

    /// <summary>
    /// True when an asset path stays relative to work/all without NUL bytes, drive
    /// prefixes, rooted paths, or parent-directory traversal.
    /// </summary>
    public static bool IsSafeAssetPath(string path)
    {
        if (string.IsNullOrEmpty(path)) return true;
        foreach (char c in path)
        {
            if (char.IsControl(c)) return false;
        }
        if (Path.IsPathRooted(path) || path[0] == '/' || path[0] == '\\') return false;
        if (path.Contains(':')) return false;
        foreach (string segment in path.Split('/', '\\'))
        {
            if (segment == "..") return false;
            if (segment.Length > 0 && (segment[^1] == ' ' || (segment != "." && segment[^1] == '.')))
                return false;
        }
        return true;
    }

    private static bool ValidVars(List<int> nums, List<string> strings)
    {
        if (nums.Count > Variables.MaxSlots || strings.Count > Variables.MaxSlots) return false;
        foreach (string value in strings) if (value == null) return false;
        return true;
    }

    private static bool ValidBanks(List<EventSelfVars> banks)
    {
        if (banks.Count > MaxTotalSelfBanks) return false;
        var ids = new HashSet<int>();
        foreach (var bank in banks)
        {
            if (bank == null || !bank.IsValid() || !ids.Add(bank.Id)) return false;
        }
        return true;
    }

    private static bool ValidateBankStorageBudget(SaveState state)
    {
        long bankCount = 0;
        long numericSlots = 0;
        long stringSlots = 0;
        long stringChars = 0;

        bool AddBank(EventSelfVars? bank)
        {
            if (bank == null || !bank.IsValid()) return false;
            bankCount++;
            if (bankCount > MaxTotalSelfBanks) return false;
            numericSlots += ExpandedNumericLength(bank);
            stringSlots += ExpandedStringLength(bank);
            stringChars += BankStringChars(bank);
            return numericSlots <= MaxExpandedBankNumericSlots
                && stringSlots <= MaxExpandedBankStringSlots
                && stringChars <= MaxBankStringChars;
        }

        foreach (EventSelfVars bank in state.SelfVars)
            if (!AddBank(bank)) return false;
        foreach (EventSelfVars bank in state.CommonSelf)
            if (!AddBank(bank)) return false;
        foreach (SavedMapEvent mapEvent in state.MapEvents)
        {
            if (mapEvent == null || !AddBank(mapEvent.Self)) return false;
        }
        foreach (SavedInstance instance in state.Instances)
        {
            if (instance == null || !AddBank(instance.Self)) return false;
        }
        return true;
    }

    private static int ExpandedNumericLength(EventSelfVars bank)
    {
        int length = Math.Min(bank.Nums?.Length ?? 0, SelfVars.TotalSlots);
        if (bank.Nums != null)
        {
            for (int i = 0; i < length; i++)
                if (bank.Nums[i] != 0) return SelfVars.TotalSlots;
        }
        if (bank.NumMap != null)
        {
            foreach (KeyValuePair<int, int> pair in bank.NumMap)
            {
                if ((uint)pair.Key >= SelfVars.TotalSlots) continue;
                if (pair.Value != 0) return SelfVars.TotalSlots;
                length = Math.Max(length, pair.Key + 1);
            }
        }
        return length;
    }

    private static int ExpandedStringLength(EventSelfVars bank)
    {
        int length = Math.Min(bank.Strings?.Length ?? 0, SelfVars.TotalSlots);
        if (bank.Strings != null)
        {
            for (int i = 0; i < length; i++)
                if (bank.Strings[i].Length > 0) return SelfVars.TotalSlots;
        }
        if (bank.StrMap != null)
        {
            foreach (KeyValuePair<int, string> pair in bank.StrMap)
            {
                if ((uint)pair.Key >= SelfVars.TotalSlots) continue;
                if (pair.Value.Length > 0) return SelfVars.TotalSlots;
                length = Math.Max(length, pair.Key + 1);
            }
        }
        return length;
    }

    private static long BankStringChars(EventSelfVars bank)
    {
        long chars = 0;
        if (bank.Strings != null)
            foreach (string value in bank.Strings) chars += value.Length;
        if (bank.StrMap != null)
            foreach (string value in bank.StrMap.Values) chars += value.Length;
        return chars;
    }

    private static bool ValidInstance(SavedInstance inst)
    {
        if (inst.Id <= 0 || inst.Id >= int.MaxValue || inst.EventId < 0) return false;
        if (inst.Pc < 0 || inst.Pc > MaxPc) return false;
        if (inst.ReturnTo is int returnTo && (returnTo < 0 || returnTo > MaxPc)) return false;
        if (inst.WaitKind is < 0 or > 5) return false;
        if (inst.WaitBlock < 0 || inst.WaitBlock > MaxPc) return false;
        if (inst.WaitChild < 0) return false;
        if (inst.WaitKind == (int)WaitStateKind.Child && (inst.WaitChild <= 0 || inst.WaitChild == inst.Id)) return false;
        if (inst.WaitKeyTarget < 0) return false;
        if (inst.Page < -1) return false;
        if (inst.Kind is not ("ce" or "map")) return false;
        if (inst.SelfPolicy is int sp && sp is < 0 or > 2) return false;
        if (inst.Loops == null || inst.Loops.Count > 64) return false;
        foreach (var loop in inst.Loops)
        {
            if (loop == null || loop.Block < 0) return false;
        }
        return inst.Self != null && inst.Self.IsValid();
    }

    public static void Write(string path, SaveState state)
    {
        if (!TryToBytes(state, out byte[] payload, out string error))
        {
            throw new IOException(error);
        }
        WriteSerialized(path, payload);
    }

    /// <summary>Persist pre-validated UTF-8 save JSON bytes atomically with valid-slot <c>.bak</c> rotation.</summary>
    internal static void WriteSerialized(string path, byte[] payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        if (payload.Length == 0 || payload.Length > MaxSaveBytes)
        {
            throw new IOException($"save JSON size out of bounds ({payload.Length} bytes, max {MaxSaveBytes})");
        }
        path = RegularFileIo.EnsureMutationPath(path);
        string bakPath = path + ".bak";
        RegularFileIo.EnsureMutationPath(bakPath);
        using var directoryLease = SaveBatchTransaction.AcquireForMutation(path);
        using var lockScope = AtomicFileIo.AcquirePathLocks([path, bakPath]);
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        // Rotate a known-good slot to .bak. A corrupt main file must never overwrite
        // the last good backup; the backup itself is written through a fsynced temp.
        if (File.Exists(path))
        {
            bool hasStamp = TryGetFileStamp(path, out long currentLen, out long currentTicks);
            byte[]? currentBytes = TryReadBytes(path);
            if (currentBytes != null)
            {
                bool currentValid;
                if (hasStamp && MatchesVerifiedWriteStamp(path, currentLen, currentTicks, currentBytes))
                {
                    Interlocked.Increment(ref _verifiedWriteRotationHits);
                    currentValid = true;
                }
                else
                {
                    currentValid = FromUtf8Bytes(currentBytes, stripBom: true) != null;
                }
                if (currentValid)
                {
                    try
                    {
                        AtomicFileIo.WriteBytes(bakPath, currentBytes);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        // Backup is best effort; the atomic replace below still protects the target slot.
                    }
                }
            }
        }

        AtomicFileIo.WriteBytes(path, payload);
        if (TryGetFileStamp(path, out long writtenLen, out long writtenTicks) && writtenLen == payload.Length)
        {
            RecordVerifiedWriteStamp(path, writtenLen, writtenTicks, SHA256.HashData(payload));
        }
    }

    private const int MaxVerifiedWriteStamps = 64;
    private readonly record struct VerifiedWriteStamp(long Length, long LastWriteTimeUtcTicks, byte[] Sha256);
    private static readonly object VerifiedWriteStampsLock = new();
    private static readonly Dictionary<string, VerifiedWriteStamp> VerifiedWriteStamps = new(AtomicFileIo.PathComparer);
    private static readonly LinkedList<string> VerifiedWriteStampOrder = new();
    private static readonly Dictionary<string, LinkedListNode<string>> VerifiedWriteStampNodes = new(AtomicFileIo.PathComparer);
    private static long _verifiedWriteRotationHits;

    internal static long VerifiedWriteRotationHits => Volatile.Read(ref _verifiedWriteRotationHits);

    private static bool TryGetFileStamp(string path, out long length, out long writeTicks)
    {
        try
        {
            var info = new FileInfo(path);
            if (info.Exists)
            {
                length = info.Length;
                writeTicks = info.LastWriteTimeUtc.Ticks;
                return true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
        length = -1;
        writeTicks = 0;
        return false;
    }

    private static bool MatchesVerifiedWriteStamp(string path, long length, long writeTicks, ReadOnlySpan<byte> content)
    {
        string key = AtomicFileIo.NormalizePathKey(path);
        VerifiedWriteStamp cached;
        lock (VerifiedWriteStampsLock)
        {
            if (!VerifiedWriteStamps.TryGetValue(key, out cached)) return false;
        }
        if (cached.Length != length || cached.LastWriteTimeUtcTicks != writeTicks || content.Length != length)
            return false;
        Span<byte> digest = stackalloc byte[32];
        SHA256.HashData(content, digest);
        return CryptographicOperations.FixedTimeEquals(cached.Sha256, digest);
    }

    private static void RecordVerifiedWriteStamp(string path, long length, long writeTicks, byte[] digest)
    {
        string key = AtomicFileIo.NormalizePathKey(path);
        lock (VerifiedWriteStampsLock)
        {
            if (VerifiedWriteStampNodes.TryGetValue(key, out LinkedListNode<string>? existingNode))
            {
                VerifiedWriteStampOrder.Remove(existingNode);
                VerifiedWriteStampNodes.Remove(key);
            }
            VerifiedWriteStamps[key] = new VerifiedWriteStamp(length, writeTicks, digest);
            VerifiedWriteStampNodes[key] = VerifiedWriteStampOrder.AddLast(key);
            while (VerifiedWriteStamps.Count > MaxVerifiedWriteStamps)
            {
                LinkedListNode<string>? oldest = VerifiedWriteStampOrder.First;
                if (oldest == null) break;
                VerifiedWriteStampOrder.RemoveFirst();
                VerifiedWriteStampNodes.Remove(oldest.Value);
                VerifiedWriteStamps.Remove(oldest.Value);
            }
        }
    }

    /// <summary>A corrupt or missing main slot falls back to .bak; <see cref="Read"/>
    /// remains the state-only API.</summary>
    public static SaveReadResult ReadWithSource(string path)
    {
        lock (AtomicFileIo.LockForPath(path))
        {
            var mainAudit = new SaveAuditReport { SourceKind = SaveAuditSource.NativeMain };
            (SaveState? main, SaveReadStatus mainStatus, string mainError) = ReadOneDetailed(path, mainAudit);
            if (mainStatus is not (SaveReadStatus.NotFound or SaveReadStatus.CorruptOrInvalid))
                return new SaveReadResult(main, main == null ? SaveSlotSource.None : SaveSlotSource.Main,
                    mainAudit, mainStatus, mainError);

            var backupAudit = new SaveAuditReport { SourceKind = SaveAuditSource.NativeBackupFallback };
            (SaveState? backup, SaveReadStatus bakStatus, string bakError) = ReadOneDetailed(path + ".bak", backupAudit);
            if (backup != null)
                return new SaveReadResult(backup, SaveSlotSource.Backup, backupAudit, SaveReadStatus.Ok, "");

            if (mainStatus == SaveReadStatus.NotFound && bakStatus == SaveReadStatus.NotFound)
                return new SaveReadResult(null, SaveSlotSource.None, null, SaveReadStatus.NotFound, "");

            if (bakStatus == SaveReadStatus.IoError)
                return new SaveReadResult(null, SaveSlotSource.None, null, SaveReadStatus.IoError, bakError);

            string corruptErr = !string.IsNullOrEmpty(mainError) ? mainError : bakError;
            return new SaveReadResult(null, SaveSlotSource.None, null, SaveReadStatus.CorruptOrInvalid, corruptErr);
        }
    }

    public static SaveState? Read(string path) => ReadWithSource(path).State;

    public static string SourceName(SaveSlotSource source) => source switch
    {
        SaveSlotSource.Main => "main",
        SaveSlotSource.Backup => "backup",
        _ => "none",
    };

    /// <summary>True when a slot (save_01..99.json, quicksave, or System.json) or its backup exists.</summary>
    public static bool Exists(string path)
    {
        return File.Exists(path) || File.Exists(path + ".bak");
    }

    private static (SaveState? State, SaveReadStatus Status, string Error) ReadOneDetailed(string path, SaveAuditReport? report = null)
    {
        if (string.IsNullOrWhiteSpace(path)) return (null, SaveReadStatus.NotFound, "");
        try
        {
            byte[] bytes = BoundedFileReader.ReadBytes(path, MaxSaveBytes);
            SaveState? state = FromUtf8Bytes(bytes, stripBom: true, report);
            if (state == null)
                return (null, SaveReadStatus.CorruptOrInvalid, "save JSON is corrupt or incompatible");
            return (state, SaveReadStatus.Ok, "");
        }
        catch (FileNotFoundException)
        {
            return (null, SaveReadStatus.NotFound, "");
        }
        catch (DirectoryNotFoundException)
        {
            return (null, SaveReadStatus.NotFound, "");
        }
        catch (BoundedFileTooLargeException)
        {
            return (null, SaveReadStatus.CorruptOrInvalid, $"save file exceeds {MaxSaveBytes} bytes");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (null, SaveReadStatus.IoError, ex.Message);
        }
        catch (Exception ex) when (ex is DecoderFallbackException or NotSupportedException)
        {
            return (null, SaveReadStatus.CorruptOrInvalid, ex.Message);
        }
    }

    internal static byte[]? TryReadBytes(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            return BoundedFileReader.ReadBytes(path, MaxSaveBytes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    internal static string? TryReadText(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            return BoundedFileReader.ReadText(path, MaxSaveBytes, StrictUtf8);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                   or DecoderFallbackException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>Validate before producing bytes eligible for staging or verified backup rotation.</summary>
    public static bool TryToBytes(SaveState? state, out byte[] bytes, out string error)
    {
        bytes = Array.Empty<byte>();
        if (state == null)
        {
            error = "save state is null";
            return false;
        }
        if (HasLoneSurrogates(state))
        {
            error = "save state contains invalid lone UTF-16 surrogate";
            return false;
        }
        state = state.WithLegacyTimingDefaults();
        if (!Validate(state, checkSurrogates: false))
        {
            error = "save state failed schema or semantic validation";
            return false;
        }
        return TryToBytesValidated(state, out bytes, out error);
    }

    /// <summary>
    /// Serialize a state whose lone-surrogate scan already passed. The serializer emits
    /// well-formed UTF-8, so the produced bytes need no second strict-UTF-8 traversal.
    /// </summary>
    internal static bool TryToBytesValidated(SaveState state, out byte[] bytes, out string error)
    {
        bytes = Array.Empty<byte>();
        try
        {
            using var bounded = new BoundedMemoryStream(MaxSaveBytes);
            JsonSerializer.Serialize(bounded, state, LwsmfJsonContext.SaveIndented.SaveState);
            byte[] utf8 = bounded.ToArray();
            bytes = utf8;
            error = "";
            return true;
        }
        catch (SaveSizeLimitExceededException)
        {
            error = $"save JSON exceeds {MaxSaveBytes} bytes";
            return false;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or ArgumentException
                                   or EncoderFallbackException or DecoderFallbackException)
        {
            error = "failed to serialize save state: " + ex.Message;
            return false;
        }
    }

    public static byte[] ToBytes(SaveState state)
    {
        if (!TryToBytes(state, out byte[] bytes, out string error))
        {
            throw new InvalidDataException(error);
        }
        return bytes;
    }

    internal static bool HasLoneSurrogates(SaveState state)
    {
        if (HasLoneSurrogate(state.Schema) || HasLoneSurrogate(state.SavedAt)
            || HasLoneSurrogate(state.MapFile) || HasLoneSurrogate(state.Part2TrailerBase64)
            || HasLoneSurrogate(state.SourceFormat) || HasLoneSurrogate(state.OpaquePayloadBase64))
        {
            return true;
        }
        if (HasLoneSurrogates(state.StrVars) || HasLoneSurrogates(state.SysStrVars)) return true;
        if (HasLoneSurrogates(state.SelfVars) || HasLoneSurrogates(state.CommonSelf)) return true;
        if (state.MapEvents != null)
        {
            for (int i = 0; i < state.MapEvents.Count; i++)
            {
                if (HasLoneSurrogates(state.MapEvents[i]?.Self)) return true;
            }
        }
        if (state.Instances != null)
        {
            for (int i = 0; i < state.Instances.Count; i++)
            {
                SavedInstance? inst = state.Instances[i];
                if (inst != null && (HasLoneSurrogate(inst.Kind) || HasLoneSurrogates(inst.Self))) return true;
            }
        }
        if (state.Pictures != null)
        {
            for (int i = 0; i < state.Pictures.Count; i++)
            {
                SavedPicture? pic = state.Pictures[i];
                if (pic == null) continue;
                if (HasLoneSurrogate(pic.File) || HasLoneSurrogate(pic.Text)) return true;
                if (pic.Flags != null)
                {
                    foreach (string key in pic.Flags.Keys)
                    {
                        if (HasLoneSurrogate(key)) return true;
                    }
                }
            }
        }
        if (state.Audio != null)
        {
            for (int i = 0; i < state.Audio.Count; i++)
            {
                if (HasLoneSurrogate(state.Audio[i]?.File)) return true;
            }
        }
        if (state.Dialogue != null)
        {
            if (HasLoneSurrogate(state.Dialogue.Message) || HasLoneSurrogates(state.Dialogue.Choices)) return true;
        }
        if (state.DbOverlays?.Texts != null)
        {
            for (int i = 0; i < state.DbOverlays.Texts.Count; i++)
            {
                if (HasLoneSurrogate(state.DbOverlays.Texts[i]?.Value)) return true;
            }
        }
        if (state.LossManifest != null)
        {
            if (HasLoneSurrogates(state.LossManifest.Categories) || HasLoneSurrogates(state.LossManifest.Details)) return true;
        }
        return false;
    }

    private static bool HasLoneSurrogates(List<string>? values)
    {
        if (values == null) return false;
        for (int i = 0; i < values.Count; i++)
        {
            if (HasLoneSurrogate(values[i])) return true;
        }
        return false;
    }

    private static bool HasLoneSurrogates(List<EventSelfVars>? banks)
    {
        if (banks == null) return false;
        for (int i = 0; i < banks.Count; i++)
        {
            if (HasLoneSurrogates(banks[i])) return true;
        }
        return false;
    }

    private static bool HasLoneSurrogates(EventSelfVars? bank)
    {
        if (bank == null) return false;
        if (bank.Strings != null)
        {
            for (int i = 0; i < bank.Strings.Length; i++)
            {
                if (HasLoneSurrogate(bank.Strings[i])) return true;
            }
        }
        if (bank.StrMap != null)
        {
            foreach (string value in bank.StrMap.Values)
            {
                if (HasLoneSurrogate(value)) return true;
            }
        }
        return false;
    }

    private static bool HasLoneSurrogate(string? text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (char.IsHighSurrogate(c))
            {
                if (i + 1 >= text.Length || !char.IsLowSurrogate(text[i + 1])) return true;
                i++;
            }
            else if (char.IsLowSurrogate(c))
            {
                return true;
            }
        }
        return false;
    }

    private sealed class SaveSizeLimitExceededException : Exception { }

    private sealed class BoundedMemoryStream : Stream
    {
        private readonly MemoryStream _inner = new();
        private readonly int _maxBytes;

        public BoundedMemoryStream(int maxBytes) => _maxBytes = maxBytes;

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => _inner.Length;
        public override long Position
        {
            get => _inner.Position;
            set => throw new NotSupportedException();
        }

        public override void Flush() { }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
            if (count < 0) throw new ArgumentOutOfRangeException(nameof(count));
            if (_inner.Length + count > _maxBytes) throw new SaveSizeLimitExceededException();
            _inner.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (_inner.Length + buffer.Length > _maxBytes) throw new SaveSizeLimitExceededException();
            _inner.Write(buffer);
        }

        public override void WriteByte(byte value)
        {
            if (_inner.Length + 1 > _maxBytes) throw new SaveSizeLimitExceededException();
            _inner.WriteByte(value);
        }

        public byte[] ToArray() => _inner.ToArray();

        protected override void Dispose(bool disposing)
        {
            if (disposing) _inner.Dispose();
            base.Dispose(disposing);
        }
    }

    private static bool ExceedsJsonByteLimit(JsonElement element, int maxBytes)
    {
        using var counter = new BoundedJsonByteCounter(maxBytes);
        try
        {
            using var writer = new Utf8JsonWriter(counter, new JsonWriterOptions { SkipValidation = true });
            element.WriteTo(writer);
            writer.Flush();
            return counter.WrittenBytes > maxBytes;
        }
        catch (SaveSizeLimitExceededException)
        {
            return true;
        }
    }

    private sealed class BoundedJsonByteCounter : IBufferWriter<byte>, IDisposable
    {
        private readonly int _maxBytes;
        private byte[] _buffer;
        public int WrittenBytes { get; private set; }

        public BoundedJsonByteCounter(int maxBytes)
        {
            _maxBytes = maxBytes;
            _buffer = ArrayPool<byte>.Shared.Rent(4096);
        }

        public void Advance(int count)
        {
            if (count < 0) throw new ArgumentOutOfRangeException(nameof(count));
            WrittenBytes += count;
            if (WrittenBytes > _maxBytes) throw new SaveSizeLimitExceededException();
        }

        public Memory<byte> GetMemory(int sizeHint = 0)
        {
            EnsureCapacity(sizeHint);
            return _buffer;
        }

        public Span<byte> GetSpan(int sizeHint = 0)
        {
            EnsureCapacity(sizeHint);
            return _buffer;
        }

        private void EnsureCapacity(int sizeHint)
        {
            int needed = Math.Max(sizeHint, 1);
            if (needed <= _buffer.Length) return;
            byte[] next = ArrayPool<byte>.Shared.Rent(needed);
            ArrayPool<byte>.Shared.Return(_buffer);
            _buffer = next;
        }

        public void Dispose()
        {
            if (_buffer.Length > 0)
            {
                ArrayPool<byte>.Shared.Return(_buffer);
                _buffer = Array.Empty<byte>();
            }
        }
    }

    public static SaveState? FromBytes(byte[]? bytes, SaveAuditReport? report = null)
    {
        if (bytes == null) return null;
        return FromUtf8Bytes(bytes, stripBom: false, report);
    }

    internal static SaveState? FromUtf8Bytes(ReadOnlySpan<byte> bytes, bool stripBom, SaveAuditReport? report = null)
    {
        if (bytes.Length == 0 || bytes.Length > MaxSaveBytes) return null;
        try
        {
            if (stripBom && bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            {
                bytes = bytes[3..];
                if (bytes.Length == 0) return null;
            }
            if (!Utf8.IsValid(bytes)) return null;
            SaveState? parsed = JsonSerializer.Deserialize(bytes, LwsmfJsonContext.SaveIndented.SaveState);
            return FinalizeParsedState(parsed, report, out SaveState? state, out _) ? state : null;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or DecoderFallbackException or ArgumentException)
        {
            return null;
        }
    }
}
