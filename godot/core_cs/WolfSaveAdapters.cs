using System;
using System.Collections.Generic;
using System.IO;

namespace Lwsmf.Core;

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
