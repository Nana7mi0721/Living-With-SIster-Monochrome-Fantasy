using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Lwsmf.Core;

/// <summary>Stable format identifiers shared by adapters, <see cref="SaveState.SourceFormat"/>, and UI bridges.</summary>
public static class SaveFormatIds
{
    public const string NativeJson = "native.json";
    public const string SteamWolf = "steam.wolf";
    public const string DlsiteWolf = "dlsite.wolf";
    public const string HboxRmmv = "hbox.rmmv";
    public const string R24Wsv = "r24.wsv";
    public const string R24Z1 = "r24.z1";
    public const string R24B1 = "r24.b1";
}

public enum SaveMatch
{
    None = 0,
    Possible = 1,
    Exact = 2,
}

public enum SaveIssueKind
{
    NotRecognized = 0,
    UnsupportedVersion = 1,
    Truncated = 2,
    BadMagic = 3,
    BadChecksum = 4,
    BadEncoding = 5,
    InvalidField = 6,
    UnsupportedContainer = 7,
    MissingAssetMap = 8,
    ValidationFailed = 9,
    IoError = 10,
}

public enum SaveIssueSeverity
{
    Info = 0,
    Warning = 1,
    Error = 2,
}

public sealed class SaveIssue
{
    public SaveIssueKind Kind { get; init; }
    public string Field { get; init; } = "";
    public long? Offset { get; init; }
    public SaveIssueSeverity Severity { get; init; } = SaveIssueSeverity.Warning;
    public bool Recoverable { get; init; } = true;
    public string Message { get; init; } = "";

    public override string ToString() =>
        string.IsNullOrEmpty(Field) ? Message : $"{Field}: {Message}";
}

public sealed class SaveProvenance
{
    public string FormatId { get; init; } = "";
    public string FormatLabel { get; init; } = "";
    public int? SourceVersion { get; init; }
    public bool IsSystem { get; init; }
    public bool IsBundle { get; init; }
    public int[] BundleSlots { get; init; } = Array.Empty<int>();
    public string FileName { get; init; } = "";
}

public sealed class SaveProbeContext
{
    public string FileName { get; init; } = "";
    public int MaxBytes { get; init; } = SaveCodec.MaxSaveBytes;
}

public sealed class SaveProbeResult
{
    public SaveMatch Match { get; init; } = SaveMatch.None;
    public string FormatId { get; init; } = "";
    public string FormatLabel { get; init; } = "";
    public int? SourceVersion { get; init; }
    public bool IsSystem { get; init; }
    public bool IsBundle { get; init; }
    public bool IsImportable { get; init; } = true;
    public int[] BundleSlots { get; init; } = Array.Empty<int>();
    public string Summary { get; init; } = "";
    public List<string> Losses { get; init; } = new();
    public List<SaveIssue> Issues { get; init; } = new();
    public string Reason { get; init; } = "";

    public static SaveProbeResult None(string reason = "") => new() { Match = SaveMatch.None, IsImportable = false, Reason = reason };
}

public sealed class SaveImportContext
{
    public GameDatabase? Database { get; init; }
    public int SlotIndex { get; init; }
    public bool IsSystem { get; init; }
    public int MapId { get; init; } = 1005;
    public string MapFile { get; init; } = "SampleMapA.mps";
    public string FileName { get; init; } = "";
    public IReadOnlyDictionary<int, int>? CommonVariables { get; init; }
    public int MaxBytes { get; init; } = SaveCodec.MaxSaveBytes;
}

public sealed class SaveImportResult
{
    public bool Ok { get; init; }
    public SaveState? State { get; init; }
    public SaveProvenance Provenance { get; init; } = new();
    public List<SaveIssue> Issues { get; init; } = new();
    public SaveLossManifest Losses { get; init; } = new();
    public byte[]? OpaquePayload { get; init; }
    public SaveAuditReport? Audit { get; init; }
    public string Error { get; init; } = "";

    public static SaveImportResult Fail(string error, SaveIssueKind kind = SaveIssueKind.ValidationFailed, string field = "")
    {
        return new SaveImportResult
        {
            Ok = false,
            Error = error,
            Issues = [new SaveIssue { Kind = kind, Field = field, Severity = SaveIssueSeverity.Error, Recoverable = false, Message = error }]
        };
    }
}

public sealed class SaveExportContext
{
    public GameDatabase? Database { get; init; }
    public int SlotNumber { get; init; } = 1;
    public bool IsSystem { get; init; }
    public string Title { get; init; } = "";
    public ushort? TargetVersion { get; init; }
}

public sealed class SaveExportResult
{
    public bool Ok { get; init; }
    public byte[] Payload { get; init; } = Array.Empty<byte>();
    public int? SourceVersion { get; init; }
    public List<SaveIssue> Issues { get; init; } = new();
    public SaveLossManifest Losses { get; init; } = new();
    public string Error { get; init; } = "";

    public static SaveExportResult Fail(string error) => new() { Ok = false, Error = error };
}

/// <summary>JSON bridge DTO returned by <c>GameSessionController.ProbeSaveFile</c>.</summary>
public sealed class SaveProbeOutputDto
{
    [JsonPropertyName("ok")] public bool Ok { get; set; }
    [JsonPropertyName("format_id")] public string FormatId { get; set; } = "";
    [JsonPropertyName("format_label")] public string FormatLabel { get; set; } = "";
    [JsonPropertyName("source_version")] public int? SourceVersion { get; set; }
    [JsonPropertyName("is_system")] public bool IsSystem { get; set; }
    [JsonPropertyName("is_bundle")] public bool IsBundle { get; set; }
    [JsonPropertyName("is_importable")] public bool IsImportable { get; set; } = true;
    [JsonPropertyName("bundle_slots")] public int[] BundleSlots { get; set; } = Array.Empty<int>();
    [JsonPropertyName("summary")] public string Summary { get; set; } = "";
    [JsonPropertyName("losses")] public string[] Losses { get; set; } = Array.Empty<string>();
    [JsonPropertyName("issues")] public string[] Issues { get; set; } = Array.Empty<string>();
    [JsonPropertyName("error")] public string Error { get; set; } = "";
}

/// <summary>JSON bridge DTO returned by <c>GameSessionController.GetExistingSlotsJson</c>.</summary>
public sealed class SaveSlotSummaryDto
{
    [JsonPropertyName("slot")] public int Slot { get; set; }
    [JsonPropertyName("summary")] public string Summary { get; set; } = "";
    [JsonPropertyName("source_format")] public string SourceFormat { get; set; } = "";
    [JsonPropertyName("saved_at")] public string SavedAt { get; set; } = "";
}

/// <summary>Format-neutral save probe/import/export contract (no live VM mutation or direct file I/O).</summary>
public interface ISaveFormatAdapter
{
    string FormatId { get; }
    string FormatLabel { get; }
    int ProbeOrder { get; }
    SaveProbeResult Probe(ReadOnlySpan<byte> payload, SaveProbeContext ctx);
    SaveImportResult Import(ReadOnlyMemory<byte> payload, SaveImportContext ctx);
    SaveExportResult Export(SaveState state, SaveExportContext ctx);
}
