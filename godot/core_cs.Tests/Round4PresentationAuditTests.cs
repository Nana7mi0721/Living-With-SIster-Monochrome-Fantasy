using System;
using System.IO;
using System.Text.RegularExpressions;
using Xunit;

namespace Lwsmf.Core.Tests;

public sealed class Round4PresentationAuditTests
{
    private static string FindGodotRoot()
    {
        DirectoryInfo? dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            string candidate = Path.Combine(dir.FullName, "godot");
            if (Directory.Exists(Path.Combine(candidate, "presentation"))
                && Directory.Exists(Path.Combine(candidate, "core_cs")))
            {
                return candidate;
            }
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate godot/ directory from test base directory.");
    }

    [Fact]
    public void PathRedactor_UncRegex_RedactsRawAndJsonEscapedUncPaths()
    {
        string godotRoot = FindGodotRoot();
        string src = File.ReadAllText(Path.Combine(godotRoot, "presentation", "PathRedactor.cs"));

        const string expectedPattern = @"\\{2,4}[^\\/\s""'<>|]+\\{1,2}[^\\/\s""'<>|]+(?:\\{1,2}|/)?";
        Assert.Contains(expectedPattern.Replace("\"", "\"\""), src, StringComparison.Ordinal);

        var rx = new Regex(expectedPattern, RegexOptions.Compiled, TimeSpan.FromMilliseconds(200));

        string rawUnc = @"cannot open \\fileserver\alice\save.sav";
        string redactedRaw = rx.Replace(rawUnc, "<UNC_PATH>/");
        Assert.DoesNotContain("fileserver", redactedRaw, StringComparison.Ordinal);
        Assert.DoesNotContain("alice", redactedRaw, StringComparison.Ordinal);
        Assert.Equal("cannot open <UNC_PATH>/save.sav", redactedRaw);

        string jsonEscapedUnc = "{\"error\":\"cannot open \\\\\\\\fileserver\\\\alice\\\\save.sav\"}";
        string redactedJson = rx.Replace(jsonEscapedUnc, "<UNC_PATH>/");
        Assert.DoesNotContain("fileserver", redactedJson, StringComparison.Ordinal);
        Assert.DoesNotContain("alice", redactedJson, StringComparison.Ordinal);
        Assert.Equal("{\"error\":\"cannot open <UNC_PATH>/save.sav\"}", redactedJson);
    }

    [Fact]
    public void MediaPakReader_And_ModVfsBridge_ImageHeaderPrevalidationIsFailClosed()
    {
        string godotRoot = FindGodotRoot();
        string pakSrc = File.ReadAllText(Path.Combine(godotRoot, "presentation", "MediaPakReader.cs"));
        string bridgeSrc = File.ReadAllText(Path.Combine(godotRoot, "presentation", "ModVfsBridge.cs"));

        Assert.Contains("internal static bool TryValidateImageHeaderDimensions(ReadOnlySpan<byte> span, string format, out string error)", pakSrc, StringComparison.Ordinal);
        Assert.Contains("internal static bool AreImageDimensionsWithinCap(long width, long height)", pakSrc, StringComparison.Ordinal);
        Assert.Contains("VP8X", pakSrc, StringComparison.Ordinal);
        Assert.Contains("VP8L", pakSrc, StringComparison.Ordinal);
        Assert.Contains("0x2F", pakSrc, StringComparison.Ordinal);
        Assert.Contains("0x9D", pakSrc, StringComparison.Ordinal);
        Assert.Contains("dibSize == 12", pakSrc, StringComparison.Ordinal);
        Assert.Contains("default:", pakSrc, StringComparison.Ordinal);
        Assert.Contains("unsupported image format", pakSrc, StringComparison.Ordinal);

        // ModVfsBridge.ReadImage must pre-validate, post-validate, and never touch LastError.
        int readImgIdx = bridgeSrc.IndexOf("public Image? ReadImage(string logical)", StringComparison.Ordinal);
        int readAudioIdx = bridgeSrc.IndexOf("public AudioStream? ReadAudioStream(string logical)", StringComparison.Ordinal);
        Assert.True(readImgIdx > 0 && readAudioIdx > readImgIdx);
        string readImageBody = bridgeSrc[readImgIdx..readAudioIdx];

        Assert.Contains("MediaPakReader.TryValidateImageHeaderDimensions", readImageBody, StringComparison.Ordinal);
        Assert.Contains("MediaPakReader.AreImageDimensionsWithinCap", readImageBody, StringComparison.Ordinal);
        Assert.Contains("GD.PushWarning", readImageBody, StringComparison.Ordinal);
        Assert.DoesNotContain("LastError", readImageBody, StringComparison.Ordinal);
    }

    [Fact]
    public void ModVfsBridge_DeleteMod_OnlyClosesWhenMountedAndRemountsOnFailureOrRemaining()
    {
        string godotRoot = FindGodotRoot();
        string bridgeSrc = File.ReadAllText(Path.Combine(godotRoot, "presentation", "ModVfsBridge.cs"));

        int delIdx = bridgeSrc.IndexOf("public bool DeleteMod(string modsDir, string modId)", StringComparison.Ordinal);
        int inspectIdx = bridgeSrc.IndexOf("public Godot.Collections.Dictionary InspectZipForMod", StringComparison.Ordinal);
        Assert.True(delIdx > 0 && inspectIdx > delIdx);
        string deleteBody = bridgeSrc[delIdx..inspectIdx];

        Assert.Contains("_vfs.GetModDiagnostics(modId).Mounted", deleteBody, StringComparison.Ordinal);
        Assert.Contains("if (wasMounted)", deleteBody, StringComparison.Ordinal);
        Assert.Contains("_vfs.Mount(modsDir,", deleteBody, StringComparison.Ordinal);
        Assert.Contains("finally", deleteBody, StringComparison.Ordinal);
    }

    [Fact]
    public void ImportStagingQueue_EnforcesQuotas_UnlocksAroundSha256_AndRejectsMultiDotReservedNames()
    {
        string godotRoot = FindGodotRoot();
        string queueSrc = File.ReadAllText(Path.Combine(godotRoot, "presentation", "ImportStagingQueue.cs"));

        Assert.Contains("public const int MaxPendingBatches = 16;", queueSrc, StringComparison.Ordinal);
        Assert.Contains("public const long MaxTotalStagingBytes = 1024L * 1024L * 1024L;", queueSrc, StringComparison.Ordinal);
        Assert.Contains("public const long MobileMaxTotalStagingBytes = 512L * 1024L * 1024L;", queueSrc, StringComparison.Ordinal);
        Assert.Contains("OS.HasFeature(\"mobile\")", queueSrc, StringComparison.Ordinal);

        // TryLoadValidIndex must run ValidateExternalBatch outside QueueLock.
        int loadIdx = queueSrc.IndexOf("private bool TryLoadValidIndex(", StringComparison.Ordinal);
        int validateIdx = queueSrc.IndexOf("private bool ValidateExternalBatch(", StringComparison.Ordinal);
        Assert.True(loadIdx > 0 && validateIdx > loadIdx);
        string loadBody = queueSrc[loadIdx..validateIdx];
        int firstLockEnd = loadBody.IndexOf("snapshotBatches = new List<ImportBatchPayload>(raw.Batches);", StringComparison.Ordinal);
        int validateCall = loadBody.IndexOf("ValidateExternalBatch(batch,", StringComparison.Ordinal);
        Assert.True(firstLockEnd > 0 && validateCall > firstLockEnd);

        // TrySanitizeFileName must strip from the FIRST dot, not Path.GetFileNameWithoutExtension.
        int sanIdx = queueSrc.IndexOf("public static bool TrySanitizeFileName(", StringComparison.Ordinal);
        int valBatchIdx = queueSrc.IndexOf("public static bool TryValidateBatchId(", StringComparison.Ordinal);
        Assert.True(sanIdx > 0 && valBatchIdx > sanIdx);
        string sanBody = queueSrc[sanIdx..valBatchIdx];
        Assert.Contains("candidate.IndexOf('.')", sanBody, StringComparison.Ordinal);
        Assert.DoesNotContain("GetFileNameWithoutExtension", sanBody, StringComparison.Ordinal);
    }

    [Fact]
    public void GameSessionController_And_LanPeerClient_HardenFaultsProbeAndTimeouts()
    {
        string godotRoot = FindGodotRoot();
        string ctrlSrc = File.ReadAllText(Path.Combine(godotRoot, "presentation", "GameSessionController.cs"));
        string lanSrc = File.ReadAllText(Path.Combine(godotRoot, "presentation", "LanPeerClient.cs"));

        int advIdx = ctrlSrc.IndexOf("public void AdvanceFrame()", StringComparison.Ordinal);
        int saveIdx = ctrlSrc.IndexOf("public bool SaveGame()", StringComparison.Ordinal);
        Assert.True(advIdx > 0 && saveIdx > advIdx);
        string advBody = ctrlSrc[advIdx..saveIdx];
        Assert.Contains("_vm?.FaultReason", advBody, StringComparison.Ordinal);
        Assert.Contains("threwInFrame", advBody, StringComparison.Ordinal);

        int probeIdx = ctrlSrc.IndexOf("public string ProbeSaveFile(string path)", StringComparison.Ordinal);
        int importIdx = ctrlSrc.IndexOf("public bool ImportSaveFileToSlot(", StringComparison.Ordinal);
        Assert.True(probeIdx > 0 && importIdx > probeIdx);
        string probeBody = ctrlSrc[probeIdx..importIdx];
        Assert.Contains("LwsmfJsonContext.Default.SaveProbeOutputDto", probeBody, StringComparison.Ordinal);
        Assert.Contains("dto.Error = PathRedactor.Redact(dto.Error)", probeBody, StringComparison.Ordinal);

        Assert.Contains("CancellationTokenSource.CreateLinkedTokenSource(ct)", lanSrc, StringComparison.Ordinal);
        Assert.Contains("TimeSpan.FromSeconds(180)", lanSrc, StringComparison.Ordinal);
        Assert.Contains("catch (OperationCanceledException) when (ct.IsCancellationRequested)", lanSrc, StringComparison.Ordinal);
        Assert.Contains("连接或传输超时，请重试", lanSrc, StringComparison.Ordinal);
    }

    [Fact]
    public void Presentation_AllJsonSerializerCalls_UseAotContexts()
    {
        string godotRoot = FindGodotRoot();
        string presDir = Path.Combine(godotRoot, "presentation");
        foreach (string csFile in Directory.GetFiles(presDir, "*.cs", SearchOption.AllDirectories))
        {
            string text = File.ReadAllText(csFile);
            if (!text.Contains("JsonSerializer.", StringComparison.Ordinal))
                continue;
            Assert.True(
                text.Contains("LwsmfJsonContext", StringComparison.Ordinal)
                || text.Contains("PresentationJsonContext", StringComparison.Ordinal),
                $"{Path.GetFileName(csFile)} uses JsonSerializer without AOT JsonSerializerContext.");
        }
    }
}
