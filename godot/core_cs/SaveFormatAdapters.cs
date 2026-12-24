using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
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

/// <summary>Static zero-reflection registry of supported save format adapters in content-first probe order.</summary>
public static class SaveFormatRegistry
{
    public static readonly NativeJsonSaveAdapter NativeJson = new();
    public static readonly SteamWolfSaveAdapter SteamWolf = new();
    public static readonly DlsiteWolfSaveAdapter DlsiteWolf = new();
    public static readonly HboxRmmvSaveAdapter HboxRmmv = new();
    public static readonly R24WsvSaveAdapter R24Wsv = new();
    public static readonly R24Z1SaveAdapter R24Z1 = new();

    private static readonly ISaveFormatAdapter[] Adapters =
    [
        NativeJson,
        SteamWolf,
        DlsiteWolf,
        HboxRmmv,
        R24Wsv,
        R24Z1,
    ];

    public static IReadOnlyList<ISaveFormatAdapter> All => Adapters;

    public static ISaveFormatAdapter? GetById(string? formatId)
    {
        if (string.IsNullOrWhiteSpace(formatId)) return null;
        for (int i = 0; i < Adapters.Length; i++)
        {
            if (string.Equals(Adapters[i].FormatId, formatId, StringComparison.OrdinalIgnoreCase))
            {
                return Adapters[i];
            }
        }
        return null;
    }

    /// <summary>Probe raw bytes across all adapters in deterministic content-first order.</summary>
    public static (ISaveFormatAdapter? Adapter, SaveProbeResult Result) Probe(ReadOnlySpan<byte> payload, SaveProbeContext? ctx = null)
    {
        ctx ??= new SaveProbeContext();
        if (payload.Length == 0)
        {
            return (null, SaveProbeResult.None("empty payload"));
        }
        if (payload.Length > ctx.MaxBytes)
        {
            return (null, SaveProbeResult.None($"payload exceeds max {ctx.MaxBytes} bytes"));
        }

        ISaveFormatAdapter? bestAdapter = null;
        SaveProbeResult bestResult = SaveProbeResult.None("unrecognized save format");
        string? specificFailureReason = null;
        bool wolfDecoded = false;
        LegacySaveImporter.SlotResult? wolfParsed = null;
        for (int i = 0; i < Adapters.Length; i++)
        {
            SaveProbeResult res;
            if (Adapters[i] is WolfSaveAdapterBase wolf)
            {
                if (!wolfDecoded)
                {
                    wolfDecoded = true;
                    wolfParsed = WolfSaveAdapterBase.TryDecodeForProbe(payload, ctx);
                }
                res = wolfParsed != null ? wolf.ProbeParsed(wolfParsed, ctx) : SaveProbeResult.None();
            }
            else
            {
                res = Adapters[i].Probe(payload, ctx);
            }
            if (res.Match == SaveMatch.Exact)
            {
                return (Adapters[i], res);
            }
            if (res.Match > bestResult.Match)
            {
                bestAdapter = Adapters[i];
                bestResult = res;
            }
            else if (res.Match == SaveMatch.None
                && specificFailureReason == null
                && !string.IsNullOrEmpty(res.Reason))
            {
                specificFailureReason = res.Reason;
            }
        }
        if (bestResult.Match == SaveMatch.None && !string.IsNullOrEmpty(specificFailureReason))
        {
            bestResult = SaveProbeResult.None(specificFailureReason);
        }
        return (bestAdapter, bestResult);
    }

    /// <summary>Read and probe a file on disk, returning a JSON-serializable probe report.</summary>
    public static SaveProbeOutputDto ProbeFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return new SaveProbeOutputDto { Ok = false, Error = "save file not found" };
        }
        try
        {
            byte[] raw = BoundedFileReader.ReadBytes(path, SaveCodec.MaxSaveBytes);
            if (raw.Length == 0)
            {
                return new SaveProbeOutputDto { Ok = false, Error = "save file is empty" };
            }
            var ctx = new SaveProbeContext { FileName = Path.GetFileName(path) };
            var (adapter, result) = Probe(raw, ctx);
            if (adapter == null || result.Match == SaveMatch.None)
            {
                return new SaveProbeOutputDto
                {
                    Ok = false,
                    Error = string.IsNullOrEmpty(result.Reason) ? "unrecognized save format" : result.Reason
                };
            }

            var issueStrings = new string[result.Issues.Count];
            for (int i = 0; i < result.Issues.Count; i++) issueStrings[i] = result.Issues[i].ToString();

            return new SaveProbeOutputDto
            {
                Ok = true,
                FormatId = result.FormatId,
                FormatLabel = result.FormatLabel,
                SourceVersion = result.SourceVersion,
                IsSystem = result.IsSystem,
                IsBundle = result.IsBundle,
                IsImportable = result.IsImportable,
                BundleSlots = result.BundleSlots,
                Summary = result.Summary,
                Losses = result.Losses.ToArray(),
                Issues = issueStrings,
                Error = ""
            };
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return new SaveProbeOutputDto { Ok = false, Error = "save file not found" };
        }
        catch (BoundedFileTooLargeException)
        {
            return new SaveProbeOutputDto { Ok = false, Error = $"save file exceeds {SaveCodec.MaxSaveBytes} bytes" };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return new SaveProbeOutputDto { Ok = false, Error = ex.Message };
        }
    }

    /// <summary>Format a compact human-readable progress summary for a save state.</summary>
    public static string FormatProgressSummary(IReadOnlyList<int>? vars, long playFrames)
    {
        int day = vars != null && vars.Count > WolfIds.VarDay ? vars[WolfIds.VarDay] : 0;
        int hour = vars != null && vars.Count > 4 ? vars[4] : 0;
        int minute = vars != null && vars.Count > 5 ? vars[5] : 0;
        int gold = vars != null && vars.Count > 7 ? vars[7] : 0;
        long secs = Math.Max(0L, playFrames) / 60L;
        long h = secs / 3600L;
        long m = (secs / 60L) % 60L;
        long s = secs % 60L;
        return $"Day {day} {hour:D2}:{minute:D2} {gold}G ({h:D2}:{m:D2}:{s:D2})";
    }

    internal static bool IsSystemFileName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return false;
        string leaf = Path.GetFileName(fileName.Replace('\\', '/'));
        return leaf.Equals("System.sav", StringComparison.OrdinalIgnoreCase)
            || leaf.Equals("system2.sav", StringComparison.OrdinalIgnoreCase)
            || leaf.Equals("System.json", StringComparison.OrdinalIgnoreCase)
            || leaf.Equals("system2.json", StringComparison.OrdinalIgnoreCase)
            || leaf.Equals("common.rpgsave", StringComparison.OrdinalIgnoreCase);
    }

    internal static ReadOnlySpan<byte> SkipBomAndWhitespace(ReadOnlySpan<byte> span)
    {
        int i = 0;
        if (span.Length >= 3 && span[0] == 0xEF && span[1] == 0xBB && span[2] == 0xBF)
        {
            i = 3;
        }
        while (i < span.Length && (span[i] == (byte)' ' || span[i] == (byte)'\t'
            || span[i] == (byte)'\r' || span[i] == (byte)'\n'))
        {
            i++;
        }
        return span[i..];
    }
}

/// <summary>Adapter for native remake JSON slots (<c>schema == "lwsmf.save"</c>).</summary>
public sealed class NativeJsonSaveAdapter : ISaveFormatAdapter
{
    public string FormatId => SaveFormatIds.NativeJson;
    public string FormatLabel => "LWSMF Native JSON";
    public int ProbeOrder => 10;

    public SaveProbeResult Probe(ReadOnlySpan<byte> payload, SaveProbeContext ctx)
    {
        ReadOnlySpan<byte> trimmed = SaveFormatRegistry.SkipBomAndWhitespace(payload);
        if (trimmed.Length == 0 || trimmed[0] != (byte)'{') return SaveProbeResult.None();

        string json;
        try
        {
            json = new UTF8Encoding(false, true).GetString(trimmed);
        }
        catch (DecoderFallbackException)
        {
            return SaveProbeResult.None();
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return SaveProbeResult.None();
            if (!doc.RootElement.TryGetProperty("schema", out JsonElement schemaProp)
                || schemaProp.ValueKind != JsonValueKind.String
                || schemaProp.GetString() != SaveState.SchemaName)
            {
                return SaveProbeResult.None();
            }
            if (!doc.RootElement.TryGetProperty("schema_version", out JsonElement verProp)
                || verProp.ValueKind != JsonValueKind.Number
                || !verProp.TryGetInt32(out int schemaVersion))
            {
                return SaveProbeResult.None("missing schema_version");
            }
            SaveState? state = SaveCodec.FromJson(json);
            if (state == null)
            {
                return SaveProbeResult.None("native save JSON failed validation");
            }

            bool isSystem = SaveFormatRegistry.IsSystemFileName(ctx.FileName)
                || (state.MapId == 0 && string.IsNullOrEmpty(state.MapFile));
            string summary = isSystem
                ? $"System save (schema v{schemaVersion})"
                : SaveFormatRegistry.FormatProgressSummary(state.Vars, state.PlayFrames);
            return new SaveProbeResult
            {
                Match = SaveMatch.Exact,
                FormatId = FormatId,
                FormatLabel = $"{FormatLabel} (v{schemaVersion})",
                SourceVersion = schemaVersion,
                IsSystem = isSystem,
                Summary = summary,
                Losses = state.LossManifest != null ? new List<string>(state.LossManifest.Categories) : new List<string>()
            };
        }
        catch (JsonException)
        {
            return SaveProbeResult.None();
        }
    }

    public SaveImportResult Import(ReadOnlyMemory<byte> payload, SaveImportContext ctx)
    {
        ReadOnlySpan<byte> trimmed = SaveFormatRegistry.SkipBomAndWhitespace(payload.Span);
        if (trimmed.Length == 0) return SaveImportResult.Fail("empty native JSON payload");

        var audit = new SaveAuditReport { SourceKind = SaveAuditSource.NativeMain };
        SaveState? state;
        try
        {
            string json = new UTF8Encoding(false, true).GetString(trimmed);
            state = SaveCodec.FromJson(json, audit);
        }
        catch (DecoderFallbackException ex)
        {
            return SaveImportResult.Fail("invalid UTF-8: " + ex.Message, SaveIssueKind.BadEncoding);
        }
        if (state == null)
        {
            return SaveImportResult.Fail("native save JSON failed schema or semantic validation");
        }
        state.SourceFormat ??= FormatId;
        state.SourceVersion ??= state.SchemaVersion;
        return new SaveImportResult
        {
            Ok = true,
            State = state,
            Audit = audit,
            Provenance = new SaveProvenance
            {
                FormatId = FormatId,
                FormatLabel = FormatLabel,
                SourceVersion = state.SchemaVersion,
                IsSystem = ctx.IsSystem || SaveFormatRegistry.IsSystemFileName(ctx.FileName),
                FileName = ctx.FileName
            },
            Losses = state.LossManifest ?? new SaveLossManifest()
        };
    }

    public SaveExportResult Export(SaveState state, SaveExportContext ctx)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (!SaveCodec.TryToBytes(state, out byte[] bytes, out string error))
        {
            return SaveExportResult.Fail(error);
        }
        return new SaveExportResult
        {
            Ok = true,
            Payload = bytes,
            SourceVersion = state.SchemaVersion
        };
    }
}

/// <summary>Shared WOLF binary probe/import/export implementation parameterized by version family.</summary>
public abstract class WolfSaveAdapterBase : ISaveFormatAdapter
{
    public abstract string FormatId { get; }
    public abstract string FormatLabel { get; }
    public abstract int ProbeOrder { get; }
    protected abstract ushort DefaultExportVersion { get; }
    protected abstract bool MatchesVersion(ushort fileVersion);

    public SaveProbeResult Probe(ReadOnlySpan<byte> payload, SaveProbeContext ctx)
    {
        LegacySaveImporter.SlotResult? parsed = TryDecodeForProbe(payload, ctx);
        return parsed != null ? ProbeParsed(parsed, ctx) : SaveProbeResult.None();
    }

    internal static LegacySaveImporter.SlotResult? TryDecodeForProbe(ReadOnlySpan<byte> payload, SaveProbeContext ctx)
    {
        if (payload.Length <= 0x15 || payload.Length > ctx.MaxBytes)
        {
            return null;
        }
        try
        {
            return LegacySaveImporter.ImportBytes(payload.ToArray(), 0, rejectBadChecksum: true, ctx.FileName);
        }
        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException)
        {
            return null;
        }
    }

    internal SaveProbeResult ProbeParsed(LegacySaveImporter.SlotResult parsed, SaveProbeContext ctx)
    {
        if (!MatchesVersion(parsed.FileVersion))
        {
            return SaveProbeResult.None();
        }

        List<int> vars = RetailSaveTransfer.BuildRetailVarsList(parsed.Recovered);
        bool isSystem = SaveFormatRegistry.IsSystemFileName(ctx.FileName);
        string label = parsed.FileVersion switch
        {
            <= LegacySaveExporter.SteamFileVersion => $"Steam WOLF ({parsed.FileVersion})",
            LegacySaveExporter.Dlsite141FileVersion => "DLsite WOLF (141)",
            _ => $"DLsite WOLF ({parsed.FileVersion})"
        };
        string summary = isSystem
            ? $"System save (WOLF {parsed.FileVersion}, {parsed.Recovered.Part1BitmapWords.Length} bitmap words)"
            : SaveFormatRegistry.FormatProgressSummary(vars, parsed.Recovered.PlayTime.Frames);

        var issues = new List<SaveIssue>();
        foreach (string warn in parsed.EncodingWarnings)
        {
            issues.Add(new SaveIssue
            {
                Kind = SaveIssueKind.BadEncoding,
                Severity = SaveIssueSeverity.Warning,
                Recoverable = true,
                Message = warn
            });
        }

        return new SaveProbeResult
        {
            Match = SaveMatch.Exact,
            FormatId = FormatId,
            FormatLabel = label,
            SourceVersion = parsed.FileVersion,
            IsSystem = isSystem,
            Summary = summary,
            Losses = new List<string>(parsed.LossManifest.Categories),
            Issues = issues
        };
    }

    public SaveImportResult Import(ReadOnlyMemory<byte> payload, SaveImportContext ctx)
    {
        LegacySaveImporter.SlotResult imported;
        try
        {
            imported = LegacySaveImporter.ImportBytes(
                payload.ToArray(), Math.Max(0, ctx.SlotIndex), rejectBadChecksum: true, ctx.FileName);
        }
        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException)
        {
            return SaveImportResult.Fail("WOLF import failed: " + ex.Message, SaveIssueKind.InvalidField);
        }

        if (!imported.ChecksumOk)
        {
            return SaveImportResult.Fail("WOLF import failed: checksum mismatch", SaveIssueKind.BadChecksum);
        }
        if (!MatchesVersion(imported.FileVersion))
        {
            return SaveImportResult.Fail($"WOLF version 0x{imported.FileVersion:X4} does not match adapter {FormatId}",
                SaveIssueKind.UnsupportedVersion, "file_version");
        }

        LegacySaveImporter.RecoveredData data = imported.Recovered;
        var audit = new SaveAuditReport { SourceKind = SaveAuditSource.RetailImport };
        audit.EncodingWarnings.AddRange(imported.EncodingWarnings);

        var state = new SaveState
        {
            SavedAt = DateTime.UtcNow.ToString("o"),
            PlayFrames = data.PlayTime.Frames,
            Vars = RetailSaveTransfer.BuildRetailVarsList(data),
            StrVars = new List<string>(data.StringVars),
            SysVars = RetailSaveTransfer.BuildRetailSysVarsList(data),
            Part1BitmapWords = data.Part1BitmapWords.Length > 0 ? data.Part1BitmapWords : null,
            Part2TrailerBase64 = data.Part2Trailer is { Length: > 0 } trailer ? Convert.ToBase64String(trailer) : null,
            SourceFormat = FormatId,
            SourceVersion = imported.FileVersion,
            LossManifest = imported.LossManifest,
        };

        foreach (KeyValuePair<int, SelfVars> bank in RetailSaveTransfer.BuildCommonSelfFromRetail(data))
        {
            state.CommonSelf.Add(SaveSlotStore.SavedSelf(bank.Key, bank.Value));
        }

        if (!ctx.IsSystem)
        {
            state.MapId = ctx.MapId;
            state.MapFile = ctx.MapFile;
            state.LeaderX = 0;
            state.LeaderY = 0;
            state.Facing = 2;

            RetailSaveTransfer.ApplyRetailMapEventSelfVars(state, data);

            List<SavedPicture> sanitizedPics = SaveMigrator.SanitizeRestoredPictures(data.PictureStates, audit);
            var picByNum = new Dictionary<int, SavedPicture>(sanitizedPics.Count);
            foreach (SavedPicture pic in sanitizedPics) picByNum[pic.Number] = pic;
            foreach (SavedPicture pic in picByNum.Values)
            {
                if (state.Pictures.Count >= SaveCodec.MaxPictures) break;
                state.Pictures.Add(pic);
            }
            RetailSaveTransfer.AddRetailAudio(state.Audio, data);
        }

        state.DbOverlays = RetailSaveTransfer.BuildRetailDbOverlays(data, ctx.Database);

        SaveMigrator.Normalize(state, audit);
        if (!ctx.IsSystem)
        {
            SaveMigrator.ApplyRetailPostLoadTriggerIfNeeded(state, audit);
        }
        SaveMigrator.InspectSuspiciousLocks(state.Vars, audit);

        if (!SaveSlotStore.ValidateSaveState(state, out string validationError))
        {
            return SaveImportResult.Fail("converted WOLF save failed validation: " + validationError, SaveIssueKind.ValidationFailed);
        }

        var issues = new List<SaveIssue>();
        foreach (string warn in imported.EncodingWarnings)
        {
            issues.Add(new SaveIssue
            {
                Kind = SaveIssueKind.BadEncoding,
                Severity = SaveIssueSeverity.Warning,
                Recoverable = true,
                Message = warn
            });
        }

        return new SaveImportResult
        {
            Ok = true,
            State = state,
            Audit = audit,
            Issues = issues,
            Losses = imported.LossManifest,
            OpaquePayload = data.Part2Trailer,
            Provenance = new SaveProvenance
            {
                FormatId = FormatId,
                FormatLabel = FormatLabel,
                SourceVersion = imported.FileVersion,
                IsSystem = ctx.IsSystem,
                FileName = ctx.FileName
            }
        };
    }

    public SaveExportResult Export(SaveState state, SaveExportContext ctx)
    {
        ArgumentNullException.ThrowIfNull(state);
        ushort targetVersion = ctx.TargetVersion ?? DefaultExportVersion;
        try
        {
            byte[] encoded = ctx.IsSystem
                ? LegacySaveExporter.ExportSystemState(state, ctx.Title, targetVersion, ctx.Database)
                : LegacySaveExporter.ExportSaveState(state, ctx.Database, ctx.Title, targetVersion);
            return new SaveExportResult
            {
                Ok = true,
                Payload = encoded,
                SourceVersion = targetVersion
            };
        }
        catch (Exception ex) when (ex is InvalidDataException or ArgumentException)
        {
            return SaveExportResult.Fail("WOLF export failed: " + ex.Message);
        }
    }
}

/// <summary>Adapter for Steam WOLF RPG Editor 140 (<c>0x008C</c>, no SavePart2 trailer).</summary>
public sealed class SteamWolfSaveAdapter : WolfSaveAdapterBase
{
    public override string FormatId => SaveFormatIds.SteamWolf;
    public override string FormatLabel => "Steam WOLF (140)";
    public override int ProbeOrder => 20;
    protected override ushort DefaultExportVersion => LegacySaveExporter.SteamFileVersion;
    protected override bool MatchesVersion(ushort fileVersion) => fileVersion <= LegacySaveExporter.SteamFileVersion;
}

/// <summary>Adapter for DLsite WOLF RPG Editor 141/142 (<c>0x008D</c> 272 B / <c>0x008E</c> 276 B trailer).</summary>
public sealed class DlsiteWolfSaveAdapter : WolfSaveAdapterBase
{
    public override string FormatId => SaveFormatIds.DlsiteWolf;
    public override string FormatLabel => "DLsite WOLF (142)";
    public override int ProbeOrder => 30;
    protected override ushort DefaultExportVersion => LegacySaveExporter.DlsiteFileVersion;
    protected override bool MatchesVersion(ushort fileVersion) => fileVersion >= LegacySaveExporter.Dlsite141FileVersion;
}

/// <summary>
/// Adapter for HBOX Android RPG Maker MV 1.6.1 saves (LZString Base64 + JsonEx for <c>RPG FileN</c>/<c>RPG Common</c>,
/// plain JSON + LZString for <c>RPG Global</c>, and multi-slot <c>localStorage</c> JSON bundles).
/// </summary>
public sealed class HboxRmmvSaveAdapter : ISaveFormatAdapter
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public const int RmmvVersionNumber = 161;
    public const string DefaultHboxTitle = "妹相随～黑白世界的缤纷冒险～彼梦精翻&彩绘";
    public const int MaxOpaqueTemplateBytes = 5 * 1024 * 1024;

    public static readonly string[] HboxLossCategories =
    [
        "map_position",
        "event_instances",
        "pc",
        "call_stack",
        "wait",
        "dialogue",
        "rng",
        "hbox_switches",
        "hbox_self_switches",
        "hbox_vars_unmapped",
        "string_vars",
        "cdata_partial",
        "pictures",
        "audio_phase",
        "se"
    ];

    private static readonly JsonWriterOptions CompactWriterOptions = new()
    {
        Indented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public string FormatId => SaveFormatIds.HboxRmmv;
    public string FormatLabel => "HBOX RPG Maker MV";
    public int ProbeOrder => 40;

    public SaveProbeResult Probe(ReadOnlySpan<byte> payload, SaveProbeContext ctx)
    {
        ReadOnlySpan<byte> trimmed = SaveFormatRegistry.SkipBomAndWhitespace(payload);
        if (trimmed.Length == 0) return SaveProbeResult.None();

        // Case 1: localStorage JSON dump bundle ({"RPG File1": "...", "RPG Common": "...", "RPG Global": "..."}).
        if (trimmed[0] == (byte)'{')
        {
            if (TryProbeBundle(trimmed, out SaveProbeResult bundleResult))
            {
                return bundleResult;
            }
            return SaveProbeResult.None();
        }

        // Case 2: single LZString Base64 payload (.rpgsave / RPG FileN / RPG Common / RPG Global).
        if (!TryDecodeAsciiPayload(trimmed, out string compressed))
        {
            return SaveProbeResult.None();
        }
        string? decompressed = LzStringCodec.DecompressFromBase64(compressed);
        if (string.IsNullOrEmpty(decompressed))
        {
            return SaveProbeResult.None();
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(decompressed);
            JsonElement root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                if (TryGetHboxDataArray(root, "variables", out JsonElement varArray)
                    || TryGetHboxDataArray(root, "switches", out _))
                {
                    int day = varArray.ValueKind == JsonValueKind.Array ? ReadIntAt(varArray, WolfIds.VarDay) : 0;
                    int hour = varArray.ValueKind == JsonValueKind.Array ? ReadIntAt(varArray, 4) : 0;
                    int minute = varArray.ValueKind == JsonValueKind.Array ? ReadIntAt(varArray, 5) : 0;
                    int gold = varArray.ValueKind == JsonValueKind.Array ? ReadIntAt(varArray, 7) : 0;
                    long frames = ReadFramesOnSave(root);
                    long secs = Math.Max(0L, frames) / 60L;
                    string summary = $"Day {day} {hour:D2}:{minute:D2} {gold}G ({secs / 3600:D2}:{(secs / 60) % 60:D2}:{secs % 60:D2})";
                    return new SaveProbeResult
                    {
                        Match = SaveMatch.Exact,
                        FormatId = FormatId,
                        FormatLabel = FormatLabel,
                        SourceVersion = RmmvVersionNumber,
                        IsSystem = false,
                        IsBundle = false,
                        Summary = summary,
                        Losses = new List<string>(HboxLossCategories)
                    };
                }
                if (root.TryGetProperty("gameVariables", out JsonElement gv) && gv.ValueKind == JsonValueKind.Object)
                {
                    return new SaveProbeResult
                    {
                        Match = SaveMatch.Exact,
                        FormatId = FormatId,
                        FormatLabel = $"{FormatLabel} (RPG Common)",
                        SourceVersion = RmmvVersionNumber,
                        IsSystem = true,
                        IsBundle = false,
                        Summary = "HBOX RPG Common shared variables (1425..1463)",
                        Losses = ["hbox_switches", "hbox_vars_unmapped"]
                    };
                }
            }
            else if (root.ValueKind == JsonValueKind.Array && LooksLikeRpgGlobal(root))
            {
                return new SaveProbeResult
                {
                    Match = SaveMatch.Exact,
                    FormatId = FormatId,
                    FormatLabel = $"{FormatLabel} (RPG Global)",
                    SourceVersion = RmmvVersionNumber,
                    IsSystem = false,
                    IsBundle = false,
                    IsImportable = false,
                    Summary = "HBOX RPG Global slot index metadata",
                    Reason = "HBOX RPG Global contains display metadata only and cannot be imported"
                };
            }
        }
        catch (JsonException)
        {
            return SaveProbeResult.None();
        }

        return SaveProbeResult.None();
    }

    public SaveImportResult Import(ReadOnlyMemory<byte> payload, SaveImportContext ctx)
    {
        ReadOnlySpan<byte> trimmed = SaveFormatRegistry.SkipBomAndWhitespace(payload.Span);
        if (trimmed.Length == 0 || !TryDecodeAsciiPayload(trimmed, out string compressed))
        {
            return SaveImportResult.Fail("invalid HBOX Base64 payload", SaveIssueKind.BadEncoding);
        }

        string? decompressed = LzStringCodec.DecompressFromBase64(compressed);
        if (string.IsNullOrEmpty(decompressed))
        {
            return SaveImportResult.Fail("LZString decompression failed for HBOX payload", SaveIssueKind.InvalidField);
        }

        if (ctx.IsSystem)
        {
            return ImportCommonJson(decompressed, ctx);
        }

        return ImportSlotJson(decompressed, ctx);
    }

    public SaveExportResult Export(SaveState state, SaveExportContext ctx)
    {
        ArgumentNullException.ThrowIfNull(state);
        try
        {
            List<string>? audioWarnings = ctx.IsSystem ? null : new List<string>();
            string json = ctx.IsSystem
                ? BuildCommonJson(state)
                : BuildSlotJson(state, audioWarnings);
            string compressed = LzStringCodec.CompressToBase64(json);
            SaveLossManifest losses = BuildExportLossManifest();
            if (audioWarnings != null && audioWarnings.Count > 0)
            {
                losses.Categories.Add("hbox_audio_stripped");
                losses.Details.AddRange(audioWarnings);
            }
            return new SaveExportResult
            {
                Ok = true,
                Payload = Encoding.ASCII.GetBytes(compressed),
                SourceVersion = RmmvVersionNumber,
                Losses = losses
            };
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or ArgumentException)
        {
            return SaveExportResult.Fail("HBOX export failed: " + ex.Message);
        }
    }

    /// <summary>Parse a single <c>RPG Common</c> JsonEx string into a system <see cref="SaveState"/>.</summary>
    public SaveImportResult ImportCommonJson(string jsonEx, SaveImportContext ctx)
    {
        if (!HboxVariableMap.TryParseCommonVariables(jsonEx, out Dictionary<int, int> commonVars, out int strippedMeta))
        {
            return SaveImportResult.Fail("HBOX RPG Common missing valid gameVariables object", SaveIssueKind.InvalidField, "gameVariables");
        }

        byte[] rawUtf8 = AtomicFileIo.Utf8NoBom.GetBytes(jsonEx);
        bool templateOmitted = rawUtf8.Length > MaxOpaqueTemplateBytes;
        string? opaqueBase64 = templateOmitted ? null : Convert.ToBase64String(rawUtf8);

        var losses = new SaveLossManifest
        {
            Categories = ["hbox_switches", "hbox_vars_unmapped"],
            Details = [$"common_vars_extracted={commonVars.Count}", $"jsonex_metadata_stripped={strippedMeta}"]
        };
        var issues = new List<SaveIssue>();
        if (templateOmitted)
        {
            losses.Categories.Add("opaque_template_omitted");
            losses.Details.Add($"opaque_template_omitted: payload {rawUtf8.Length} bytes exceeds {MaxOpaqueTemplateBytes} byte cap");
            issues.Add(new SaveIssue
            {
                Kind = SaveIssueKind.ValidationFailed,
                Field = "opaque_payload_base64",
                Severity = SaveIssueSeverity.Warning,
                Recoverable = true,
                Message = $"opaque template ({rawUtf8.Length} bytes) exceeded {MaxOpaqueTemplateBytes} byte cap and was omitted"
            });
        }

        var state = new SaveState
        {
            SavedAt = DateTime.UtcNow.ToString("o"),
            Vars = new List<int>(new int[WolfIds.VarPollMax]),
            SourceFormat = FormatId,
            SourceVersion = RmmvVersionNumber,
            OpaquePayloadBase64 = opaqueBase64,
            LossManifest = losses
        };

        foreach (KeyValuePair<int, int> pair in commonVars)
        {
            if (HboxVariableMap.TryHboxToWolf(pair.Key, out int wolfId) && wolfId >= 0 && wolfId < state.Vars.Count)
            {
                state.Vars[wolfId] = pair.Value;
            }
        }

        SaveMigrator.Normalize(state);
        return new SaveImportResult
        {
            Ok = true,
            State = state,
            OpaquePayload = templateOmitted ? null : rawUtf8,
            Issues = issues,
            Losses = losses,
            Provenance = new SaveProvenance
            {
                FormatId = FormatId,
                FormatLabel = $"{FormatLabel} (RPG Common)",
                SourceVersion = RmmvVersionNumber,
                IsSystem = true,
                FileName = ctx.FileName
            }
        };
    }

    /// <summary>Parse a single <c>RPG FileN</c> JsonEx string into a normalized <see cref="SaveState"/>.</summary>
    public SaveImportResult ImportSlotJson(string jsonEx, SaveImportContext ctx)
    {
        string workingJson = jsonEx;
        if (ctx.CommonVariables is { Count: > 0 })
        {
            workingJson = MergeCommonVariablesIntoSlotJson(jsonEx, ctx.CommonVariables) ?? jsonEx;
        }

        var issues = new List<SaveIssue>();
        var vars = new List<int>(WolfIds.VarPollMax);
        for (int i = 0; i < WolfIds.VarPollMax; i++) vars.Add(0);

        long playFrames = 0;
        var audioList = new List<SavedAudio>();

        try
        {
            using JsonDocument doc = JsonDocument.Parse(workingJson);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return SaveImportResult.Fail("HBOX slot JSON root must be an object", SaveIssueKind.InvalidField);
            }
            if (!TryGetHboxDataArray(root, "variables", out JsonElement varData))
            {
                return SaveImportResult.Fail("HBOX slot JSON missing variables._data array", SaveIssueKind.InvalidField, "variables._data");
            }

            // Direct 1:1 slots: 1..506 and 510..518 (never read slot 0, 507..509, or low 519..631).
            int directUpper = Math.Min(varData.GetArrayLength(), 519);
            for (int id = 1; id < directUpper; id++)
            {
                if (!HboxVariableMap.IsDirectSlot(id)) continue;
                JsonElement elem = varData[id];
                if (elem.ValueKind == JsonValueKind.Null) continue;
                if (HboxVariableMap.TryReadJsonInt(elem, out int val))
                {
                    vars[id] = val;
                }
                else
                {
                    issues.Add(new SaveIssue
                    {
                        Kind = SaveIssueKind.InvalidField,
                        Field = $"variables._data[{id}]",
                        Severity = SaveIssueSeverity.Warning,
                        Recoverable = true,
                        Message = $"non-numeric value ({elem.ValueKind}) ignored"
                    });
                }
            }

            // High-slot aliases for WOLF 519..631 (strictly 1260..1616, never low slots 519/520/529/530).
            foreach (KeyValuePair<int, int> pair in HboxVariableMap.WolfToHboxAliasTable)
            {
                int wolfId = pair.Key;
                int hboxId = pair.Value;
                if (hboxId >= varData.GetArrayLength()) continue;
                JsonElement elem = varData[hboxId];
                if (elem.ValueKind == JsonValueKind.Null) continue;
                if (HboxVariableMap.TryReadJsonInt(elem, out int val))
                {
                    vars[wolfId] = val;
                }
                else
                {
                    issues.Add(new SaveIssue
                    {
                        Kind = SaveIssueKind.InvalidField,
                        Field = $"variables._data[{hboxId}]",
                        Severity = SaveIssueSeverity.Warning,
                        Recoverable = true,
                        Message = $"non-numeric alias for WOLF var[{wolfId}] ignored"
                    });
                }
            }

            // Cross-check party._gold against var[7].
            if (root.TryGetProperty("party", out JsonElement party)
                && party.ValueKind == JsonValueKind.Object
                && party.TryGetProperty("_gold", out JsonElement goldProp)
                && HboxVariableMap.TryReadJsonInt(goldProp, out int partyGold))
            {
                bool hasVar7 = varData.GetArrayLength() > 7 && varData[7].ValueKind != JsonValueKind.Null;
                if (!hasVar7)
                {
                    vars[7] = partyGold;
                }
                else if (partyGold != vars[7])
                {
                    issues.Add(new SaveIssue
                    {
                        Kind = SaveIssueKind.InvalidField,
                        Field = "party._gold",
                        Severity = SaveIssueSeverity.Warning,
                        Recoverable = true,
                        Message = $"party._gold ({partyGold}) differs from var[7] ({vars[7]}); keeping var[7]"
                    });
                }
            }

            playFrames = ReadFramesOnSave(root);
            ExtractHboxAudio(root, "_bgmOnSave", 0, audioList, issues);
            ExtractHboxAudio(root, "_bgsOnSave", 1, audioList, issues);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or EncoderFallbackException)
        {
            return SaveImportResult.Fail("malformed HBOX JSON: " + ex.Message, SaveIssueKind.InvalidField);
        }

        byte[] templateBytes;
        try
        {
            templateBytes = StrictUtf8.GetBytes(workingJson);
        }
        catch (EncoderFallbackException)
        {
            return SaveImportResult.Fail("HBOX JSON contains invalid UTF-16 surrogate", SaveIssueKind.BadEncoding);
        }
        bool templateOmitted = templateBytes.Length > MaxOpaqueTemplateBytes;
        string? opaqueBase64 = templateOmitted
            ? null
            : Convert.ToBase64String(templateBytes);

        var losses = new SaveLossManifest
        {
            Categories = new List<string>(HboxLossCategories),
            Details =
            [
                "vars_unmapped: WOLF 0, 507..509, 632..799 and unmapped 519..631 (559/564/585/590..593/597/599) not mapped",
                "hbox_switches: 651 MV switches preserved only in opaque HBOX template",
                "map_position: cross-engine import lands in safe bedroom (1005/SampleMapA.mps 0,0)"
            ]
        };
        if (templateOmitted)
        {
            losses.Categories.Add("opaque_template_omitted");
            losses.Details.Add($"opaque_template_omitted: payload {templateBytes.Length} bytes exceeds {MaxOpaqueTemplateBytes} byte cap");
            issues.Add(new SaveIssue
            {
                Kind = SaveIssueKind.ValidationFailed,
                Field = "opaque_payload_base64",
                Severity = SaveIssueSeverity.Warning,
                Recoverable = true,
                Message = $"opaque template ({templateBytes.Length} bytes) exceeded {MaxOpaqueTemplateBytes} byte cap and was omitted"
            });
        }

        var state = new SaveState
        {
            SavedAt = DateTime.UtcNow.ToString("o"),
            PlayFrames = playFrames,
            MapId = ctx.MapId,
            MapFile = ctx.MapFile,
            LeaderX = 0,
            LeaderY = 0,
            Facing = 2,
            Vars = vars,
            SysVars = new List<int>(LegacySaveExporter.DefaultRetailSysVars),
            Audio = audioList,
            SourceFormat = FormatId,
            SourceVersion = RmmvVersionNumber,
            OpaquePayloadBase64 = opaqueBase64,
            LossManifest = losses
        };

        // Keep new-game setup event 0 disabled so safe bedroom landing never resets progress to Day 1.
        state.MapEvents.Add(new SavedMapEvent
        {
            Id = 0,
            Active = null,
            InstanceId = null,
            Runs = false,
            Starts = 1,
            StartsOnPage = 1,
            Self = new EventSelfVars { Id = 0, NumMap = new Dictionary<int, int> { [100] = 1 } }
        });
        state.SelfVars.Add(new EventSelfVars
        {
            Id = 0,
            NumMap = new Dictionary<int, int> { [100] = 1 }
        });

        var audit = new SaveAuditReport { SourceKind = SaveAuditSource.RetailImport };
        SaveMigrator.Normalize(state, audit);
        SaveMigrator.ApplyRetailPostLoadTriggerIfNeeded(state, audit);
        SaveMigrator.InspectSuspiciousLocks(state.Vars, audit);

        if (!SaveSlotStore.ValidateSaveState(state, out string validationError))
        {
            return SaveImportResult.Fail("converted HBOX save failed validation: " + validationError, SaveIssueKind.ValidationFailed);
        }

        return new SaveImportResult
        {
            Ok = true,
            State = state,
            Audit = audit,
            Issues = issues,
            Losses = losses,
            OpaquePayload = templateOmitted ? null : templateBytes,
            Provenance = new SaveProvenance
            {
                FormatId = FormatId,
                FormatLabel = FormatLabel,
                SourceVersion = RmmvVersionNumber,
                IsSystem = false,
                FileName = ctx.FileName
            }
        };
    }

    /// <summary>
    /// Parse an HBOX <c>localStorage</c> JSON dump (<c>RPG File1..20</c>, <c>RPG Common</c>, <c>RPG Global</c>).
    /// </summary>
    public static bool TryParseBundle(string jsonText, out Dictionary<int, string> slotPayloads, out string? commonPayload) =>
        TryParseBundle(jsonText, out slotPayloads, out commonPayload, out _);

    /// <summary>
    /// Parse an HBOX <c>localStorage</c> JSON dump including optional <c>RPG Global</c> payload.
    /// </summary>
    public static bool TryParseBundle(
        string jsonText,
        out Dictionary<int, string> slotPayloads,
        out string? commonPayload,
        out string? globalPayload)
    {
        slotPayloads = new Dictionary<int, string>();
        commonPayload = null;
        globalPayload = null;
        if (string.IsNullOrWhiteSpace(jsonText)) return false;

        try
        {
            using JsonDocument doc = JsonDocument.Parse(jsonText);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;
            bool sawAnyRpgKey = false;
            foreach (JsonProperty prop in doc.RootElement.EnumerateObject())
            {
                if (prop.Value.ValueKind != JsonValueKind.String) continue;
                string? value = prop.Value.GetString();
                if (string.IsNullOrEmpty(value)) continue;

                if (prop.Name.Equals("RPG Common", StringComparison.Ordinal))
                {
                    commonPayload = value;
                    sawAnyRpgKey = true;
                }
                else if (prop.Name.Equals("RPG Global", StringComparison.Ordinal))
                {
                    globalPayload = value;
                    sawAnyRpgKey = true;
                }
                else if (TryParseRpgFileSlotKey(prop.Name, out int slot))
                {
                    slotPayloads[slot] = value;
                    sawAnyRpgKey = true;
                }
            }
            return sawAnyRpgKey;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>Parse LZString-compressed (or raw JSON) <c>global.rpgsave</c> / <c>RPG Global</c> into a 1-based slot -> playtime seconds map.</summary>
    public static Dictionary<int, long> ParseGlobalPlaytimeSeconds(string? globalPayload)
    {
        if (string.IsNullOrWhiteSpace(globalPayload)) return new Dictionary<int, long>();
        string trimmed = globalPayload.Trim();
        string? json = LzStringCodec.DecompressFromBase64(trimmed);
        if (string.IsNullOrEmpty(json) && (trimmed[0] == '[' || trimmed[0] == '{'))
        {
            json = trimmed;
        }
        return ParseGlobalPlaytimeSecondsFromJson(json);
    }

    internal static Dictionary<int, long> ParseGlobalPlaytimeSecondsFromJson(string? globalJson)
    {
        var result = new Dictionary<int, long>();
        if (string.IsNullOrWhiteSpace(globalJson)) return result;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(globalJson);
            JsonElement arrayElem = doc.RootElement;
            if (arrayElem.ValueKind == JsonValueKind.Object && arrayElem.TryGetProperty("@a", out JsonElement wrapped))
            {
                arrayElem = wrapped;
            }
            if (arrayElem.ValueKind != JsonValueKind.Array) return result;

            int idx = 0;
            foreach (JsonElement elem in arrayElem.EnumerateArray())
            {
                if (idx >= 1
                    && elem.ValueKind == JsonValueKind.Object
                    && elem.TryGetProperty("playtime", out JsonElement ptProp)
                    && TryParsePlaytimeSeconds(ptProp, out long secs)
                    && secs > 0)
                {
                    result[idx] = secs;
                }
                idx++;
            }
        }
        catch (JsonException)
        {
        }
        return result;
    }

    /// <summary>
    /// Build plain JSON (<c>JSON.stringify</c>, NOT JsonEx) for <c>RPG Global</c> slot metadata.
    /// </summary>
    public static string BuildGlobalJson(IReadOnlyDictionary<int, SaveState> slots)
    {
        int maxSlot = 0;
        foreach (int slot in slots.Keys)
        {
            if (slot is >= 1 and <= 20 && slot > maxSlot) maxSlot = slot;
        }

        using var ms = new MemoryStream(1024);
        using (var writer = new Utf8JsonWriter(ms, CompactWriterOptions))
        {
            writer.WriteStartArray();
            writer.WriteNullValue(); // Index 0 is always null in RPG Maker MV globalInfo.
            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            for (int slot = 1; slot <= maxSlot; slot++)
            {
                if (!slots.TryGetValue(slot, out SaveState? state) || state == null)
                {
                    writer.WriteNullValue();
                    continue;
                }
                int Var(int id) => state.Vars != null && id < state.Vars.Count ? state.Vars[id] : 0;
                long secs = Math.Max(0L, state.PlayFrames) / 60L;
                string playtime = $"{secs / 3600:D2}:{(secs / 60) % 60:D2}:{secs % 60:D2}";

                writer.WriteStartObject();
                writer.WriteString("globalId", "RPGMV");
                writer.WriteString("title", DefaultHboxTitle);
                writer.WritePropertyName("characters");
                writer.WriteStartArray();
                writer.WriteStartArray();
                writer.WriteStringValue("");
                writer.WriteNumberValue(0);
                writer.WriteEndArray();
                writer.WriteEndArray();
                writer.WritePropertyName("faces");
                writer.WriteStartArray();
                writer.WriteStartArray();
                writer.WriteStringValue("1");
                writer.WriteNumberValue(6);
                writer.WriteEndArray();
                writer.WriteEndArray();
                writer.WriteString("playtime", playtime);
                writer.WriteNumber("timestamp", nowMs);
                writer.WriteString("katagaki", "");
                writer.WriteString("katagaki2", "");
                writer.WriteNumber("hard", Var(216));
                writer.WriteNumber("keikanissu", Var(160));
                writer.WriteNumber("youbi", Var(6));
                writer.WriteNumber("jikan", Var(4));
                writer.WriteNumber("dlchen", Var(558));
                writer.WriteNumber("storyend", Var(492));
                writer.WriteNumber("akatuki", Var(533));
                writer.WriteNumber("onsen", Var(494));
                writer.WriteNumber("gradeVariable", Var(499));
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
        }
        return StrictUtf8.GetString(ms.ToArray());
    }

    /// <summary>Encode <c>RPG Global</c> plain JSON with LZString Base64.</summary>
    public static string EncodeGlobalPayload(IReadOnlyDictionary<int, SaveState> slots) =>
        LzStringCodec.CompressToBase64(BuildGlobalJson(slots));

    /// <summary>Build JsonEx string for <c>RPG Common</c> preserving or synthesizing all 31 shared variable IDs.</summary>
    public static string BuildCommonJson(SaveState? systemState, IReadOnlyDictionary<int, int>? overrides = null)
    {
        var values = new Dictionary<int, int>(HboxVariableMap.CommonVariableIds.Length);
        foreach (int id in HboxVariableMap.CommonVariableIds) values[id] = 0;

        if (systemState != null
            && SaveCodec.TryDecodeBase64Bounded(systemState.OpaquePayloadBase64, SaveCodec.MaxSaveBytes, out byte[] rawBytes)
            && rawBytes.Length > 0)
        {
            try
            {
                string rawJson = StrictUtf8.GetString(rawBytes);
                if (HboxVariableMap.TryParseCommonVariables(rawJson, out Dictionary<int, int> existing, out _))
                {
                    foreach (KeyValuePair<int, int> pair in existing)
                    {
                        if (HboxVariableMap.IsCommonVariable(pair.Key)) values[pair.Key] = pair.Value;
                    }
                }
            }
            catch (DecoderFallbackException)
            {
            }
        }
        if (overrides != null)
        {
            foreach (KeyValuePair<int, int> pair in overrides)
            {
                if (HboxVariableMap.IsCommonVariable(pair.Key)) values[pair.Key] = pair.Value;
            }
        }

        using var ms = new MemoryStream(512);
        using (var writer = new Utf8JsonWriter(ms, CompactWriterOptions))
        {
            writer.WriteStartObject();
            writer.WritePropertyName("gameSwitches");
            writer.WriteStartObject();
            writer.WriteNumber("@c", 2);
            writer.WriteEndObject();
            writer.WritePropertyName("gameVariables");
            writer.WriteStartObject();
            foreach (int id in HboxVariableMap.CommonVariableIds)
            {
                writer.WriteNumber(id.ToString(), values[id]);
            }
            writer.WriteNumber("@c", 3);
            writer.WriteEndObject();
            writer.WriteNumber("@c", 1);
            writer.WriteEndObject();
        }
        return StrictUtf8.GetString(ms.ToArray());
    }

    /// <summary>Encode <c>RPG Common</c> JsonEx string with LZString Base64.</summary>
    public static string EncodeCommonPayload(SaveState? systemState, IReadOnlyDictionary<int, int>? overrides = null) =>
        LzStringCodec.CompressToBase64(BuildCommonJson(systemState, overrides));

    /// <summary>Collect shared <c>RPG Common</c> variable overrides (1425..1463) across slots 1..20.</summary>
    internal static Dictionary<int, int> CollectCommonOverrides(IReadOnlyDictionary<int, SaveState> slots)
    {
        var commonOverrides = new Dictionary<int, int>();
        foreach (KeyValuePair<int, SaveState> pair in slots)
        {
            if (pair.Key is < 1 or > 20 || pair.Value == null) continue;
            ExtractCommonVarsFromSlotTemplate(pair.Value, commonOverrides);
        }
        return commonOverrides;
    }

    /// <summary>Build a multi-slot <c>hbox_localstorage.json</c> bundle string containing RPG FileN, RPG Global, and RPG Common.</summary>
    public static string BuildLocalStorageBundleJson(
        IReadOnlyDictionary<int, SaveState> slots,
        SaveState? systemState,
        out int exportedSlotCount)
    {
        var compressedSlots = new Dictionary<int, string>(slots.Count);
        foreach (KeyValuePair<int, SaveState> pair in slots)
        {
            if (pair.Key is < 1 or > 20 || pair.Value == null) continue;
            compressedSlots[pair.Key] = LzStringCodec.CompressToBase64(BuildSlotJson(pair.Value));
        }
        Dictionary<int, int> commonOverrides = CollectCommonOverrides(slots);
        string globalPayload = EncodeGlobalPayload(slots);
        string commonPayload = EncodeCommonPayload(systemState, commonOverrides);
        exportedSlotCount = compressedSlots.Count;
        return BuildLocalStorageBundleJsonFromCompressed(compressedSlots, globalPayload, commonPayload);
    }

    internal static string BuildLocalStorageBundleJsonFromCompressed(
        IReadOnlyDictionary<int, string> compressedSlots,
        string compressedGlobal,
        string compressedCommon)
    {
        var bundle = new Dictionary<string, string>(compressedSlots.Count + 2);
        foreach (KeyValuePair<int, string> pair in compressedSlots)
        {
            if (pair.Key is < 1 or > 20 || string.IsNullOrEmpty(pair.Value)) continue;
            bundle[$"RPG File{pair.Key}"] = pair.Value;
        }
        bundle["RPG Global"] = compressedGlobal;
        bundle["RPG Common"] = compressedCommon;
        return JsonSerializer.Serialize(bundle, LwsmfJsonContext.SaveIndented.DictionaryStringString);
    }

    /// <summary>Build a JsonEx slot string by patching a preserved HBOX template or synthesizing a clean minimal MV save.</summary>
    public static string BuildSlotJson(SaveState state) => BuildSlotJson(state, null);

    internal static string BuildSlotJson(SaveState state, List<string>? audioWarnings)
    {
        if (TryPatchTemplate(state, out string patched))
        {
            return patched;
        }
        return BuildMinimalJsonExSlot(state, audioWarnings);
    }

    private static bool TryPatchTemplate(SaveState state, out string resultJson)
    {
        resultJson = "";
        if (string.IsNullOrEmpty(state.OpaquePayloadBase64)) return false;
        if (!SaveCodec.TryDecodeBase64Bounded(state.OpaquePayloadBase64, SaveCodec.MaxSaveBytes, out byte[] raw)
            || raw.Length == 0)
        {
            return false;
        }

        string templateText;
        try
        {
            templateText = new UTF8Encoding(false, true).GetString(raw);
        }
        catch (DecoderFallbackException)
        {
            return false;
        }

        JsonNode? parsed;
        try
        {
            parsed = JsonNode.Parse(templateText);
        }
        catch (JsonException)
        {
            return false;
        }
        if (parsed is not JsonObject root) return false;
        if (!TryGetMutableHboxDataArray(root, "variables", out JsonArray? varData) || varData == null)
        {
            return false;
        }

        PatchMappedVariables(varData, state.Vars);

        if (root["party"] is JsonObject party)
        {
            int gold = state.Vars != null && state.Vars.Count > 7 ? state.Vars[7] : 0;
            party["_gold"] = gold;
        }
        if (root["system"] is JsonObject system)
        {
            system["_framesOnSave"] = Math.Max(0L, state.PlayFrames);
        }

        resultJson = WriteJsonNodeCompact(root);
        return true;
    }

    private static string BuildMinimalJsonExSlot(SaveState state, List<string>? audioWarnings = null)
    {
        int nextC = 1;
        int NextId() => nextC++;

        int rootId = NextId();

        var switchesArr = new JsonArray();
        for (int i = 0; i < HboxVariableMap.HboxSwitchSlotCount; i++) switchesArr.Add(null);
        // Switch 429 triggers HBOX's sole autorun common event (CE595), which self-disarms and calls CE325 + CE232
        // to render the bedroom, sister, buttons, and HUD after Map001 reloads.
        if (switchesArr.Count > 429)
        {
            switchesArr[429] = true;
        }

        var varsArr = new JsonArray();
        for (int i = 0; i < HboxVariableMap.HboxVariableSlotCount; i++) varsArr.Add(null);
        PatchMappedVariables(varsArr, state.Vars);
        // Without a preserved HBOX picture/interpreter snapshot, cross-engine saves must land in the safe bedroom
        // (var[69]=1, var[64]=0, var[65]=0) with mid-scene parallel flags cleared so CE325 renders cleanly.
        varsArr[9] = 0;
        varsArr[60] = 0;
        varsArr[62] = 0;
        varsArr[64] = 0;
        varsArr[65] = 0;
        varsArr[68] = 0;
        varsArr[69] = 1;
        varsArr[123] = 0;
        varsArr[124] = 0;
        varsArr[165] = 0;
        varsArr[302] = 0;
        varsArr[437] = 0;
        varsArr[460] = 0;

        int gold = state.Vars != null && state.Vars.Count > 7 ? state.Vars[7] : 0;
        (JsonNode? bgmOnSave, JsonNode? bgsOnSave) = BuildHboxAudioNodes(state.Audio, audioWarnings);

        var root = new JsonObject
        {
            ["system"] = new JsonObject
            {
                ["@"] = "Game_System",
                ["@c"] = NextId(),
                ["_saveEnabled"] = true,
                ["_menuEnabled"] = false,
                ["_encounterEnabled"] = true,
                ["_formationEnabled"] = true,
                ["_battleCount"] = 0,
                ["_winCount"] = 0,
                ["_escapeCount"] = 0,
                ["_saveCount"] = 1,
                // Zero versionId differs from HBOX System.json (56865138), forcing Scene_Load.reloadMapIfUpdated()
                // to rebuild Map001 events and parallel common events cleanly on load.
                ["_versionId"] = 0,
                ["_framesOnSave"] = Math.Max(0L, state.PlayFrames),
                ["_bgmOnSave"] = bgmOnSave,
                ["_bgsOnSave"] = bgsOnSave,
                ["_windowTone"] = null,
                ["_battleBgm"] = null,
                ["_victoryMe"] = null,
                ["_defeatMe"] = null,
                ["_savedBgm"] = null,
                ["_walkingBgm"] = null,
                ["disableFastForward"] = false
            },
            ["screen"] = new JsonObject
            {
                ["@"] = "Game_Screen",
                ["@c"] = NextId(),
                ["_brightness"] = 255,
                ["_fadeOutDuration"] = 0,
                ["_fadeInDuration"] = 0,
                ["_tone"] = new JsonArray(0, 0, 0, 0),
                ["_toneTarget"] = new JsonArray(0, 0, 0, 0),
                ["_toneDuration"] = 0,
                ["_flashColor"] = new JsonArray(0, 0, 0, 0),
                ["_flashDuration"] = 0,
                ["_shakePower"] = 0,
                ["_shakeSpeed"] = 0,
                ["_shakeDuration"] = 0,
                ["_shakeDirection"] = 1,
                ["_shake"] = 0,
                ["_zoomX"] = 0,
                ["_zoomY"] = 0,
                ["_zoomScale"] = 1,
                ["_zoomScaleTarget"] = 1,
                ["_zoomDuration"] = 0,
                ["_weatherType"] = "none",
                ["_weatherPower"] = 0,
                ["_weatherPowerTarget"] = 0,
                ["_weatherDuration"] = 0,
                ["_pictures"] = new JsonArray((JsonNode?)null),
                // PictureCallCommon + PictureAnimation plugin fields initialized in Game_Screen.initialize.
                ["_pictureCidArray"] = new JsonArray(),
                ["_pictureSidArray"] = new JsonArray(),
                ["_picturePidArray"] = new JsonArray(),
                ["_pictureTransparentArray"] = new JsonArray(),
                ["_paCellNumber"] = 1,
                ["_paFrameNumber"] = 1,
                ["_paDirection"] = "",
                ["_paFadeDuration"] = 0,
                ["_paSounds"] = null
            },
            ["timer"] = new JsonObject
            {
                ["@"] = "Game_Timer",
                ["@c"] = NextId(),
                ["_frames"] = 0,
                ["_working"] = false
            },
            ["switches"] = new JsonObject
            {
                ["@"] = "Game_Switches",
                ["@c"] = NextId(),
                ["_data"] = switchesArr
            },
            ["variables"] = new JsonObject
            {
                ["@"] = "Game_Variables",
                ["@c"] = NextId(),
                ["_data"] = varsArr
            },
            ["selfSwitches"] = new JsonObject
            {
                ["@"] = "Game_SelfSwitches",
                ["@c"] = NextId(),
                ["_data"] = new JsonObject
                {
                    // Marks Map001 Ev1 (new-game initialization) complete so cross-engine loads never reset progress.
                    ["1,1,A"] = true,
                    ["@c"] = NextId()
                }
            },
            ["actors"] = new JsonObject
            {
                ["@"] = "Game_Actors",
                ["@c"] = NextId(),
                ["_data"] = new JsonArray((JsonNode?)null, BuildDefaultHboxActor(NextId))
            },
            ["party"] = new JsonObject
            {
                ["@"] = "Game_Party",
                ["@c"] = NextId(),
                ["_inBattle"] = false,
                ["_gold"] = gold,
                ["_steps"] = 0,
                ["_lastItem"] = BuildHboxGameItem("", 0, NextId),
                ["_menuActorId"] = 0,
                ["_targetActorId"] = 0,
                ["_actors"] = new JsonArray(1),
                ["_items"] = new JsonObject { ["@c"] = NextId() },
                ["_weapons"] = new JsonObject { ["@c"] = NextId() },
                ["_armors"] = new JsonObject { ["@c"] = NextId() },
                // FTKR_PopupSpriteMessage plugin storage initialized in Game_Party.initialize.
                ["_psmMessage"] = new JsonArray()
            },
            ["map"] = new JsonObject
            {
                ["@"] = "Game_Map",
                ["@c"] = NextId(),
                ["_interpreter"] = new JsonObject
                {
                    ["@"] = "Game_Interpreter",
                    ["@c"] = NextId(),
                    ["_depth"] = 0,
                    ["_mapId"] = 1,
                    ["_eventId"] = 0,
                    ["_list"] = null,
                    ["_index"] = 0,
                    ["_waitCount"] = 0,
                    ["_waitMode"] = "",
                    ["_comments"] = "",
                    ["_character"] = null,
                    ["_childInterpreter"] = null,
                    ["_branch"] = new JsonObject { ["@c"] = NextId() },
                    ["_params"] = new JsonArray(),
                    ["_indent"] = 0,
                    ["_frameCount"] = 0,
                    ["_freezeChecker"] = 0
                },
                ["_mapId"] = 1,
                ["_tilesetId"] = 1,
                ["_events"] = new JsonArray((JsonNode?)null),
                ["_commonEvents"] = new JsonArray(),
                ["_vehicles"] = new JsonArray(
                    BuildHboxVehicle("boat", 0, 4, 1, NextId),
                    BuildHboxVehicle("ship", 1, 5, 1, NextId),
                    BuildHboxVehicle("airship", 3, 6, 0, NextId)),
                ["_displayX"] = 0,
                ["_displayY"] = 0,
                ["_nameDisplay"] = true,
                ["_scrollDirection"] = 2,
                ["_scrollRest"] = 0,
                ["_scrollSpeed"] = 4,
                ["_parallaxName"] = "",
                ["_parallaxZero"] = false,
                ["_parallaxLoopX"] = false,
                ["_parallaxLoopY"] = false,
                ["_parallaxSx"] = 0,
                ["_parallaxSy"] = 0,
                ["_parallaxX"] = 0,
                ["_parallaxY"] = 0,
                ["_battleback1Name"] = null,
                ["_battleback2Name"] = null,
                ["_needsRefresh"] = false,
                ["tileEvents"] = new JsonArray(),
                ["_spriteRequest"] = null,
                ["_delSpriteRequest"] = false
            },
            ["player"] = BuildDefaultHboxPlayer(NextId),
            ["@c"] = rootId
        };

        return WriteJsonNodeCompact(root);
    }

    private static JsonObject BuildHboxGameItem(string dataClass, int itemId, Func<int> nextId) => new()
    {
        ["@"] = "Game_Item",
        ["@c"] = nextId(),
        ["_dataClass"] = dataClass,
        ["_itemId"] = itemId
    };

    private static JsonObject BuildDefaultHboxActor(Func<int> nextId) => new()
    {
        ["@"] = "Game_Actor",
        ["@c"] = nextId(),
        ["_hp"] = 450,
        ["_mp"] = 90,
        ["_tp"] = 0,
        ["_hidden"] = false,
        ["_paramPlus"] = new JsonArray(0, 0, 0, 0, 0, 0, 0, 0),
        ["_states"] = new JsonArray(),
        ["_stateTurns"] = new JsonObject { ["@c"] = nextId() },
        ["_stateSteps"] = new JsonObject { ["@c"] = nextId() },
        ["_buffs"] = new JsonArray(0, 0, 0, 0, 0, 0, 0, 0),
        ["_buffTurns"] = new JsonArray(0, 0, 0, 0, 0, 0, 0, 0),
        ["_actions"] = new JsonArray(),
        ["_speed"] = 0,
        ["_result"] = new JsonObject
        {
            ["@"] = "Game_ActionResult",
            ["@c"] = nextId(),
            ["used"] = false,
            ["missed"] = false,
            ["evaded"] = false,
            ["physical"] = false,
            ["drain"] = false,
            ["critical"] = false,
            ["success"] = false,
            ["hpAffected"] = false,
            ["hpDamage"] = 0,
            ["mpDamage"] = 0,
            ["tpDamage"] = 0,
            ["addedStates"] = new JsonArray(),
            ["removedStates"] = new JsonArray(),
            ["addedBuffs"] = new JsonArray(),
            ["addedDebuffs"] = new JsonArray(),
            ["removedBuffs"] = new JsonArray()
        },
        ["_actionState"] = "",
        ["_lastTargetIndex"] = 0,
        ["_animations"] = new JsonArray(),
        ["_damagePopup"] = false,
        ["_effectType"] = null,
        ["_motionType"] = null,
        ["_weaponImageId"] = 0,
        ["_motionRefresh"] = false,
        ["_selected"] = false,
        ["_actorId"] = 1,
        ["_name"] = "いもうと",
        ["_nickname"] = "",
        ["_classId"] = 1,
        ["_level"] = 1,
        ["_characterName"] = "",
        ["_characterIndex"] = 0,
        ["_faceName"] = "1",
        ["_faceIndex"] = 6,
        ["_battlerName"] = "",
        ["_exp"] = new JsonObject { ["1"] = 0, ["@c"] = nextId() },
        ["_skills"] = new JsonArray(8, 10),
        ["_equips"] = new JsonArray(
            BuildHboxGameItem("weapon", 1, nextId),
            BuildHboxGameItem("armor", 1, nextId),
            BuildHboxGameItem("armor", 2, nextId),
            BuildHboxGameItem("armor", 3, nextId),
            BuildHboxGameItem("armor", 0, nextId)),
        ["_actionInputIndex"] = 0,
        ["_lastMenuSkill"] = BuildHboxGameItem("", 0, nextId),
        ["_lastBattleSkill"] = BuildHboxGameItem("", 0, nextId),
        ["_lastCommandSymbol"] = "",
        ["_profile"] = ""
    };

    private static JsonObject BuildHboxCharacterBase(
        int x, int y, int moveSpeed, int direction, int priorityType,
        string charName, int charIndex, bool walkAnime, bool through, Func<int> nextId) => new()
        {
            ["_x"] = x,
            ["_y"] = y,
            ["_realX"] = x,
            ["_realY"] = y,
            ["_moveSpeed"] = moveSpeed,
            ["_moveFrequency"] = 6,
            ["_opacity"] = 255,
            ["_blendMode"] = 0,
            ["_direction"] = direction,
            ["_pattern"] = 1,
            ["_priorityType"] = priorityType,
            ["_tileId"] = 0,
            ["_characterName"] = charName,
            ["_characterIndex"] = charIndex,
            ["_isObjectCharacter"] = null,
            ["_walkAnime"] = walkAnime,
            ["_stepAnime"] = false,
            ["_directionFix"] = false,
            ["_through"] = through,
            ["_transparent"] = true,
            ["_bushDepth"] = 0,
            ["_animationId"] = 0,
            ["_balloonId"] = 0,
            ["_animationPlaying"] = false,
            ["_balloonPlaying"] = false,
            ["_animationCount"] = 0,
            ["_stopCount"] = 0,
            ["_jumpCount"] = 0,
            ["_jumpPeak"] = 0,
            ["_movementSuccess"] = true,
            ["_moveRouteForcing"] = false,
            ["_moveRoute"] = null,
            ["_moveRouteIndex"] = 0,
            ["_originalMoveRoute"] = null,
            ["_originalMoveRouteIndex"] = 0,
            ["_waitCount"] = 0,
            ["@c"] = nextId()
        };

    private static JsonObject BuildHboxVehicle(
        string type, int charIndex, int moveSpeed, int priorityType, Func<int> nextId)
    {
        JsonObject obj = BuildHboxCharacterBase(0, 0, moveSpeed, 4, priorityType, "Vehicle", charIndex, false, false, nextId);
        obj["_type"] = type;
        obj["_mapId"] = 0;
        obj["_altitude"] = 0;
        obj["_driving"] = false;
        obj["_bgm"] = null;
        obj["@"] = "Game_Vehicle";
        return obj;
    }

    private static JsonObject BuildHboxFollower(int memberIndex, Func<int> nextId)
    {
        JsonObject obj = BuildHboxCharacterBase(8, 6, 4, 2, 1, "", 0, true, true, nextId);
        obj["_memberIndex"] = memberIndex;
        obj["@"] = "Game_Follower";
        return obj;
    }

    private static JsonObject BuildDefaultHboxPlayer(Func<int> nextId)
    {
        JsonObject obj = BuildHboxCharacterBase(8, 6, 4, 2, 1, "", 0, true, false, nextId);
        obj["_vehicleType"] = "walk";
        obj["_vehicleGettingOn"] = false;
        obj["_vehicleGettingOff"] = false;
        obj["_dashing"] = false;
        obj["_needsMapReload"] = false;
        obj["_transferring"] = false;
        obj["_newMapId"] = 0;
        obj["_newX"] = 0;
        obj["_newY"] = 0;
        obj["_newDirection"] = 0;
        obj["_followers"] = new JsonObject
        {
            ["@"] = "Game_Followers",
            ["@c"] = nextId(),
            ["_visible"] = false,
            ["_gathering"] = false,
            ["_data"] = new JsonArray(
                BuildHboxFollower(1, nextId),
                BuildHboxFollower(2, nextId),
                BuildHboxFollower(3, nextId))
        };
        obj["_encounterCount"] = 30;
        obj["@"] = "Game_Player";
        return obj;
    }

    // Canonical HBOX 1.2.8 (jp.hbox.ImoutoFantasy.DLC) audio/bgm/ and audio/bgs/ stems.
    // HBOX AudioStreaming.js turns any missing audio 404 into a fatal load exception, so
    // exported nodes must use exact HBOX directory placement and casing or be omitted.
    private static readonly Dictionary<string, string> HboxBgmCanonicalNames = BuildCanonicalAudioMap(
        new[]
        {
            "03 2NEONS", "Acoustic_High_Collar", "Across_-Battle_Results-", "Be_yourself",
            "Clock-Second_Hand03-1(Loop-1)", "Die_Letzte_Revolution", "InstaVista", "Killer_Roll",
            "Migratory_Birds", "Our_Construction", "RAIN___Co", "Sunshine!", "Tenseness",
            "The_End_of_Destruction", "Veil_Nebula", "We_are_Going", "White_Base", "ango",
            "autumncome", "bgm01", "bgm02", "bgm03", "bgm04", "bgm06", "bgm07", "bgm08", "bgm09",
            "centennial_loop", "decision21", "decision27", "destiny", "gulp_down_water1",
            "karuizawa-birds-1", "line", "madoromu2", "morning", "nagare", "nc51105", "nekomimi",
            "nemesis_loop", "nonbiri", "okiraku", "oyasumi no kiss wo1", "p_egg_loop", "sirorenga",
            "soul_engage_loop", "sparrows", "straightcontrast", "summer", "syuuenn", "takibi",
            "train", "waste_loop", "wave1", "wind1_night", "windletter", "you_wind", "yuuyake"
        },
        new[] { ("RAIN_&_Co", "RAIN___Co") });

    private static readonly Dictionary<string, string> HboxBgsCanonicalNames = BuildCanonicalAudioMap(
        new[]
        {
            "City", "Clock-Second_Hand03-1(Loop-1)", "Darkness", "Drips", "Night", "Quake",
            "River", "Sea", "Storm1", "Storm2", "Wind", "rain_loop", "se_akimusi2",
            "se_minmin", "se_ofuro", "se_ofuro2", "stream", "wave1"
        });

    private static Dictionary<string, string> BuildCanonicalAudioMap(
        string[] canonicalNames,
        (string Alias, string Canonical)[]? aliases = null)
    {
        var map = new Dictionary<string, string>(
            canonicalNames.Length + (aliases?.Length ?? 0),
            StringComparer.OrdinalIgnoreCase);
        foreach (string name in canonicalNames)
        {
            map[name] = name;
        }
        if (aliases != null)
        {
            foreach ((string alias, string canonical) in aliases)
            {
                map[alias] = canonical;
            }
        }
        return map;
    }

    private static JsonObject CreateHboxAudioJsonObject(string canonicalName, SavedAudio entry) => new()
    {
        ["name"] = canonicalName,
        ["volume"] = Math.Clamp(entry.Volume, 0, 100),
        ["pitch"] = Math.Clamp(entry.Tempo <= 0 ? 100 : entry.Tempo, 50, 150),
        ["pan"] = 0
    };

    private static (JsonNode? BgmNode, JsonNode? BgsNode) BuildHboxAudioNodes(
        List<SavedAudio>? audio,
        List<string>? warnings)
    {
        if (audio == null || audio.Count == 0) return (null, null);

        SavedAudio? ch0 = null;
        SavedAudio? ch1 = null;
        foreach (SavedAudio entry in audio)
        {
            if (entry == null || string.IsNullOrWhiteSpace(entry.File)) continue;
            if (entry.Channel == 0 && ch0 == null) ch0 = entry;
            else if (entry.Channel == 1 && ch1 == null) ch1 = entry;
        }

        JsonNode? bgmNode = null;
        JsonNode? bgsNode = null;
        var dualCandidates = new List<(SavedAudio Entry, string BgmName, string BgsName)>(2);

        void Classify(SavedAudio? entry)
        {
            if (entry == null) return;
            string stem = Path.GetFileNameWithoutExtension(entry.File.Replace('\\', '/')).Trim();
            if (string.IsNullOrEmpty(stem)) return;

            bool inBgm = HboxBgmCanonicalNames.TryGetValue(stem, out string? bgmName);
            bool inBgs = HboxBgsCanonicalNames.TryGetValue(stem, out string? bgsName);
            if (inBgm && !inBgs)
            {
                bgmNode ??= CreateHboxAudioJsonObject(bgmName!, entry);
                return;
            }
            if (!inBgm && inBgs)
            {
                bgsNode ??= CreateHboxAudioJsonObject(bgsName!, entry);
                return;
            }
            if (inBgm && inBgs)
            {
                dualCandidates.Add((entry, bgmName!, bgsName!));
                return;
            }

            string warn = $"stripped unsupported HBOX audio '{stem}' from channel {entry.Channel}";
            warnings?.Add(warn);
            Console.Error.WriteLine($"[HboxRmmvSaveAdapter] {warn}");
        }

        // Place single-directory tracks first (e.g. se_akimusi2 -> _bgsOnSave) so dual-directory
        // tracks (e.g. Clock-Second_Hand03-1(Loop-1)) claim the complementary slot cleanly.
        Classify(ch0);
        Classify(ch1);

        foreach ((SavedAudio entry, string bgmName, string bgsName) in dualCandidates)
        {
            if (bgmNode == null)
            {
                bgmNode = CreateHboxAudioJsonObject(bgmName, entry);
            }
            else if (bgsNode == null)
            {
                bgsNode = CreateHboxAudioJsonObject(bgsName, entry);
            }
        }

        return (bgmNode, bgsNode);
    }

    private static void PatchMappedVariables(JsonArray varData, List<int>? wolfVars)
    {
        while (varData.Count < HboxVariableMap.HboxVariableSlotCount) varData.Add(null);
        if (wolfVars == null || wolfVars.Count == 0) return;

        // Direct 1:1 slots (1..506, 510..518). Slot 0, 507..509, and low slots 519..631 are never written.
        int directLimit = Math.Min(wolfVars.Count, 519);
        for (int id = 1; id < directLimit; id++)
        {
            if (!HboxVariableMap.IsDirectSlot(id)) continue;
            varData[id] = wolfVars[id];
        }

        // High-slot aliases for WOLF 519..631 (1260..1616).
        foreach (KeyValuePair<int, int> pair in HboxVariableMap.WolfToHboxAliasTable)
        {
            int wolfId = pair.Key;
            int hboxId = pair.Value;
            if (wolfId >= wolfVars.Count) continue;
            while (varData.Count <= hboxId) varData.Add(null);
            varData[hboxId] = wolfVars[wolfId];
        }
    }

    internal static string? MergeCommonVariablesIntoSlotJson(string slotJson, IReadOnlyDictionary<int, int> commonVars)
    {
        try
        {
            JsonNode? parsed = JsonNode.Parse(slotJson);
            if (parsed is not JsonObject root) return null;
            if (!TryGetMutableHboxDataArray(root, "variables", out JsonArray? varData) || varData == null) return null;

            foreach (KeyValuePair<int, int> pair in commonVars)
            {
                if (!HboxVariableMap.IsCommonVariable(pair.Key)) continue;
                while (varData.Count <= pair.Key) varData.Add(null);
                varData[pair.Key] = pair.Value;
            }
            return WriteJsonNodeCompact(root);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static void ExtractCommonVarsFromSlotTemplate(SaveState state, Dictionary<int, int> target)
    {
        if (string.IsNullOrEmpty(state.OpaquePayloadBase64)) return;
        if (!SaveCodec.TryDecodeBase64Bounded(state.OpaquePayloadBase64, SaveCodec.MaxSaveBytes, out byte[] raw)
            || raw.Length == 0)
        {
            return;
        }
        try
        {
            using JsonDocument doc = JsonDocument.Parse(raw);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return;
            if (!TryGetHboxDataArray(doc.RootElement, "variables", out JsonElement varData)) return;
            foreach (int id in HboxVariableMap.CommonVariableIds)
            {
                if (id < varData.GetArrayLength() && HboxVariableMap.TryReadJsonInt(varData[id], out int val) && val != 0)
                {
                    if (!target.TryGetValue(id, out int existing) || val > existing)
                    {
                        target[id] = val;
                    }
                }
            }
        }
        catch (JsonException)
        {
        }
    }

    private static string WriteJsonNodeCompact(JsonNode node)
    {
        using var ms = new MemoryStream(16 * 1024);
        using (var writer = new Utf8JsonWriter(ms, CompactWriterOptions))
        {
            node.WriteTo(writer);
        }
        return StrictUtf8.GetString(ms.ToArray());
    }

    private bool TryProbeBundle(ReadOnlySpan<byte> trimmedUtf8, out SaveProbeResult result)
    {
        result = SaveProbeResult.None();
        string jsonText;
        try
        {
            jsonText = new UTF8Encoding(false, true).GetString(trimmedUtf8);
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
        if (!TryParseBundle(jsonText, out Dictionary<int, string> slotPayloads, out string? commonPayload))
        {
            return false;
        }

        // Verify at least one entry actually decompresses into valid MV JSON within the shared 32 MiB bundle budget.
        var validSlots = new List<int>(slotPayloads.Count);
        long totalDecompressedBytes = 0;
        foreach (KeyValuePair<int, string> pair in slotPayloads)
        {
            if (!RetailSaveTransfer.TryDecompressWithinBundleBudget(pair.Value, ref totalDecompressedBytes, out string? dec, out string budgetErr))
            {
                if (!string.IsNullOrEmpty(budgetErr))
                    return false;
                continue;
            }
            try
            {
                using JsonDocument doc = JsonDocument.Parse(dec!);
                if (doc.RootElement.ValueKind == JsonValueKind.Object
                    && TryGetHboxDataArray(doc.RootElement, "variables", out _))
                {
                    validSlots.Add(pair.Key);
                }
            }
            catch (JsonException)
            {
            }
        }
        validSlots.Sort();

        bool hasValidCommon = false;
        if (!string.IsNullOrEmpty(commonPayload))
        {
            if (!RetailSaveTransfer.TryDecompressWithinBundleBudget(commonPayload, ref totalDecompressedBytes, out string? decCommon, out string commonBudgetErr))
            {
                if (!string.IsNullOrEmpty(commonBudgetErr))
                    return false;
            }
            else
            {
                hasValidCommon = HboxVariableMap.TryParseCommonVariables(decCommon!, out _, out _);
            }
        }

        if (validSlots.Count == 0 && !hasValidCommon) return false;

        string summary = validSlots.Count > 0
            ? $"HBOX localStorage bundle ({validSlots.Count} slot(s){(hasValidCommon ? " + RPG Common" : "")})"
            : "HBOX localStorage bundle (RPG Common only)";
        result = new SaveProbeResult
        {
            Match = SaveMatch.Exact,
            FormatId = FormatId,
            FormatLabel = $"{FormatLabel} Bundle",
            SourceVersion = RmmvVersionNumber,
            IsSystem = validSlots.Count == 0 && hasValidCommon,
            IsBundle = true,
            BundleSlots = validSlots.ToArray(),
            Summary = summary,
            Losses = new List<string>(HboxLossCategories)
        };
        return true;
    }

    private static bool TryParseRpgFileSlotKey(string key, out int slot)
    {
        slot = 0;
        const string prefix = "RPG File";
        if (!key.StartsWith(prefix, StringComparison.Ordinal)) return false;
        ReadOnlySpan<char> suffix = key.AsSpan(prefix.Length);
        if (suffix.Length == 0 || suffix.Length > 2) return false;
        for (int i = 0; i < suffix.Length; i++)
        {
            if (suffix[i] is < '0' or > '9') return false;
        }
        return int.TryParse(suffix, NumberStyles.Integer, CultureInfo.InvariantCulture, out slot) && slot is >= 1 and <= 20;
    }

    private static bool TryDecodeAsciiPayload(ReadOnlySpan<byte> span, out string text)
    {
        text = "";
        for (int i = 0; i < span.Length; i++)
        {
            byte b = span[i];
            if (b == 0 || b > 0x7F) return false;
        }
        text = Encoding.ASCII.GetString(span);
        return true;
    }

    private static bool TryGetHboxDataArray(JsonElement root, string sectionName, out JsonElement dataArray)
    {
        dataArray = default;
        if (!root.TryGetProperty(sectionName, out JsonElement section) || section.ValueKind != JsonValueKind.Object)
        {
            return false;
        }
        if (!section.TryGetProperty("_data", out JsonElement rawData))
        {
            return false;
        }
        if (rawData.ValueKind == JsonValueKind.Array)
        {
            dataArray = rawData;
            return true;
        }
        if (rawData.ValueKind == JsonValueKind.Object
            && rawData.TryGetProperty("@a", out JsonElement wrapped)
            && wrapped.ValueKind == JsonValueKind.Array)
        {
            dataArray = wrapped;
            return true;
        }
        return false;
    }

    private static bool TryGetMutableHboxDataArray(JsonObject root, string sectionName, out JsonArray? dataArray)
    {
        dataArray = null;
        if (root[sectionName] is not JsonObject section) return false;
        JsonNode? rawData = section["_data"];
        if (rawData is JsonArray arr)
        {
            dataArray = arr;
            return true;
        }
        if (rawData is JsonObject wrapper && wrapper["@a"] is JsonArray wrapped)
        {
            dataArray = wrapped;
            return true;
        }
        return false;
    }

    private static bool LooksLikeRpgGlobal(JsonElement arrayRoot)
    {
        foreach (JsonElement elem in arrayRoot.EnumerateArray())
        {
            if (elem.ValueKind == JsonValueKind.Null) continue;
            if (elem.ValueKind == JsonValueKind.Object
                && (elem.TryGetProperty("globalId", out _)
                    || elem.TryGetProperty("title", out _)
                    || elem.TryGetProperty("playtime", out _)))
            {
                return true;
            }
            return false;
        }
        return false;
    }

    private static int ReadIntAt(JsonElement array, int index) =>
        index >= 0 && index < array.GetArrayLength() && HboxVariableMap.TryReadJsonInt(array[index], out int val)
            ? val
            : 0;

    internal static long SecondsToClampedFrames(long seconds)
    {
        if (seconds <= 0) return 0;
        const long maxSeconds = int.MaxValue / 60L;
        return seconds >= maxSeconds ? int.MaxValue : seconds * 60L;
    }

    internal static bool TryParsePlaytimeSeconds(JsonElement elem, out long seconds)
    {
        seconds = 0;
        if (elem.ValueKind == JsonValueKind.Number)
        {
            if (elem.TryGetInt64(out long intVal) && intVal >= 0)
            {
                seconds = intVal;
                return true;
            }
            if (elem.TryGetDouble(out double dblVal) && dblVal >= 0 && !double.IsNaN(dblVal) && !double.IsInfinity(dblVal))
            {
                seconds = dblVal >= int.MaxValue ? int.MaxValue : (long)Math.Floor(dblVal);
                return true;
            }
            return false;
        }

        if (elem.ValueKind != JsonValueKind.String) return false;
        string? raw = elem.GetString();
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string trimmed = raw.Trim();

        int firstColon = trimmed.IndexOf(':');
        if (firstColon >= 0)
        {
            string[] parts = trimmed.Split(':');
            if (parts.Length != 3) return false;
            if (!long.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out long hours) || hours < 0)
                return false;
            if (!int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int mins) || mins is < 0 or > 59)
                return false;
            if (!int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int secs) || secs is < 0 or > 59)
                return false;
            const long maxHours = int.MaxValue / 3600L;
            seconds = hours >= maxHours ? int.MaxValue : hours * 3600L + mins * 60L + secs;
            return true;
        }

        if (long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out long plainSecs) && plainSecs >= 0)
        {
            seconds = plainSecs;
            return true;
        }
        return false;
    }

    private static long ReadFramesOnSave(JsonElement root)
    {
        if (root.TryGetProperty("system", out JsonElement sys) && sys.ValueKind == JsonValueKind.Object)
        {
            if (sys.TryGetProperty("_framesOnSave", out JsonElement framesProp)
                && framesProp.ValueKind == JsonValueKind.Number
                && framesProp.TryGetInt64(out long frames)
                && frames > 0)
            {
                return Math.Min(frames, int.MaxValue);
            }

            if (sys.TryGetProperty("_playtime", out JsonElement sysPlaytime)
                && TryParsePlaytimeSeconds(sysPlaytime, out long sysSecs)
                && sysSecs > 0)
            {
                return SecondsToClampedFrames(sysSecs);
            }
        }

        if (root.TryGetProperty("playtime", out JsonElement rootPlaytime)
            && TryParsePlaytimeSeconds(rootPlaytime, out long rootSecs)
            && rootSecs > 0)
        {
            return SecondsToClampedFrames(rootSecs);
        }

        return 0;
    }

    private static void ExtractHboxAudio(JsonElement root, string propName, int channel,
        List<SavedAudio> target, List<SaveIssue> issues)
    {
        if (!root.TryGetProperty("system", out JsonElement sys) || sys.ValueKind != JsonValueKind.Object) return;
        if (!sys.TryGetProperty(propName, out JsonElement audio) || audio.ValueKind != JsonValueKind.Object) return;
        if (!audio.TryGetProperty("name", out JsonElement nameProp) || nameProp.ValueKind != JsonValueKind.String) return;

        string? name = nameProp.GetString();
        if (string.IsNullOrWhiteSpace(name)) return;

        // Retail data stores both BGM (channel 0) and BGS (channel 1) under BGM/; no BGS/ folder exists,
        // and AssetDB falls back to basename lookup when an ambient track lives under SE/.
        string defaultFolder = channel == (int)SoundChannel.Se ? "SE" : "BGM";
        string candidate = name.Contains('/') || name.Contains('\\') ? name : $"{defaultFolder}/{name}";
        if (candidate.Length > 260 || !SaveCodec.IsSafeAssetPath(candidate))
        {
            issues.Add(new SaveIssue
            {
                Kind = SaveIssueKind.InvalidField,
                Field = $"system.{propName}.name",
                Severity = SaveIssueSeverity.Warning,
                Recoverable = true,
                Message = candidate.Length > 260
                    ? $"overly long audio path ({candidate.Length} chars) skipped"
                    : $"unsafe audio path '{name}' ignored"
            });
            return;
        }

        int vol = audio.TryGetProperty("volume", out JsonElement vProp) && HboxVariableMap.TryReadJsonInt(vProp, out int v)
            ? Math.Clamp(v, 0, 100)
            : 100;
        int tempo = audio.TryGetProperty("pitch", out JsonElement pProp) && HboxVariableMap.TryReadJsonInt(pProp, out int p)
            ? Math.Clamp(p, 25, 400)
            : 100;

        target.Add(new SavedAudio
        {
            Channel = channel,
            File = candidate,
            Volume = vol,
            Loop = true,
            Tempo = tempo
        });
    }

    private static SaveLossManifest BuildExportLossManifest() => new()
    {
        Categories = ["hbox_vars_unmapped", "string_vars", "cdata_partial", "pictures", "event_instances"],
        Details =
        [
            "WOLF 0, 507..509, 632..799 and unmapped 519..631 omitted from HBOX variables._data",
            "Low slots 519..631 left untouched; mapped WOLF 519..631 written to high-slot aliases 1260..1616"
        ]
    };
}
