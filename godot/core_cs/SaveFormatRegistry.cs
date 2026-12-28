using System;
using System.Collections.Generic;
using System.IO;

namespace Lwsmf.Core;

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
