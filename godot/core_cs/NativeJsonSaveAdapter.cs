using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;

namespace Lwsmf.Core;

/// <summary>Adapter for native remake JSON slots (<c>schema == "lwsmf.save"</c>).</summary>
public sealed class NativeJsonSaveAdapter : ISaveFormatAdapter
{
    public string FormatId => SaveFormatIds.NativeJson;
    public string FormatLabel => "LWSMF Native JSON";
    public int ProbeOrder => 10;

    public SaveProbeResult Probe(ReadOnlySpan<byte> payload, SaveProbeContext ctx)
    {
        ReadOnlySpan<byte> trimmed = SaveFormatRegistry.SkipBomAndWhitespace(payload);
        if (trimmed.Length == 0 || trimmed[0] != (byte)'{' || trimmed.Length > ctx.MaxBytes)
            return SaveProbeResult.None();
        if (!System.Text.Unicode.Utf8.IsValid(trimmed))
            return SaveProbeResult.None();

        SaveState? state;
        try
        {
            state = JsonSerializer.Deserialize(trimmed, LwsmfJsonContext.SaveIndented.SaveState);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or ArgumentException)
        {
            return SaveProbeResult.None();
        }
        if (state == null || state.Schema != SaveState.SchemaName)
            return SaveProbeResult.None();
        if (!state.HasExplicitSchemaVersion)
            return SaveProbeResult.None("missing schema_version");

        int schemaVersion = state.SchemaVersion;
        if (schemaVersion < 0 || schemaVersion > SaveState.SchemaVersionNumber)
            return SaveProbeResult.None("native save JSON failed validation");

        SaveMigrator.Normalize(state, report: null);
        if (state.SchemaVersion < 1 || state.SchemaVersion > SaveState.SchemaVersionNumber || !SaveCodec.Validate(state))
            return SaveProbeResult.None("native save JSON failed validation");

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
