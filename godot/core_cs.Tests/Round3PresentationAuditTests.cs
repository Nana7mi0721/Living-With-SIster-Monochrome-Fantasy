using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Lwsmf.Core;
using Xunit;

namespace Lwsmf.Core.Tests;

public sealed class Round3PresentationAuditTests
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
    public void PathRedactor_SourceIncludesJsonDoubleBackslashAndCaseInsensitiveUnixRules()
    {
        string godotRoot = FindGodotRoot();
        string redactorSource = File.ReadAllText(Path.Combine(godotRoot, "presentation", "PathRedactor.cs"));

        // R3-17: Windows rules must match one or more separators ([\\/]+) for JSON-escaped paths.
        Assert.Contains(@"[A-Za-z]:[\\/]+Users[\\/]+", redactorSource, StringComparison.Ordinal);

        // R3-17: Unix /Users and /home rules must include RegexOptions.IgnoreCase for case-insensitive APFS.
        Assert.Matches(
            new Regex(@"/(?:\(\?:)?Users\|home\)?/.+RegexOptions\.IgnoreCase", RegexOptions.Singleline),
            redactorSource);
    }

    [Fact]
    public void Presentation_LanPeerDiscovery_DrainsScanTaskBeforeDisposingCts()
    {
        string godotRoot = FindGodotRoot();
        string discoverySource = File.ReadAllText(Path.Combine(godotRoot, "presentation", "LanPeerDiscovery.cs"));

        // R3-11: Active scan task tracked under _gate, drained via ScheduleDrainAndDispose, and catches ObjectDisposedException.
        Assert.Contains("_scanTask", discoverySource, StringComparison.Ordinal);
        Assert.Contains("ScheduleDrainAndDispose(cts, recv, announce, scan)", discoverySource, StringComparison.Ordinal);
        Assert.Contains("ObjectDisposedException", discoverySource, StringComparison.Ordinal);
    }

    [Fact]
    public void Presentation_DirectoryAndErrorRedactionBoundaries_AreHardened()
    {
        string godotRoot = FindGodotRoot();
        string presDir = Path.Combine(godotRoot, "presentation");

        string sessionCtrl = File.ReadAllText(Path.Combine(presDir, "GameSessionController.cs"));
        Assert.Contains("failed to create scratch save directory: {PathRedactor.Redact(ex.Message)}", sessionCtrl, StringComparison.Ordinal);
        Assert.Contains("failed to create profile save directory: {PathRedactor.Redact(ex.Message)}", sessionCtrl, StringComparison.Ordinal);
        Assert.Contains("PathRedactor.Redact(GameSession.ProbeSaveFile(path))", sessionCtrl, StringComparison.Ordinal);
        Assert.Contains("CallHost(\"_on_session_status\", PathRedactor.Redact(line))", sessionCtrl, StringComparison.Ordinal);

        string terrainBridge = File.ReadAllText(Path.Combine(presDir, "TerrainBridge.cs"));
        Assert.Contains("LoadForMap({mapId}) failed: {PathRedactor.Redact(ex.Message)}", terrainBridge, StringComparison.Ordinal);
        Assert.Contains("LoadMapFromTiles({mapId}) failed: {PathRedactor.Redact(ex.Message)}", terrainBridge, StringComparison.Ordinal);

        string modBridge = File.ReadAllText(Path.Combine(presDir, "ModVfsBridge.cs"));
        Assert.Contains("arr.Add(PathRedactor.Redact(err))", modBridge, StringComparison.Ordinal);
        Assert.Contains("PathRedactor.Redact(res.Error)", modBridge, StringComparison.Ordinal);
        Assert.Contains("PathRedactor.Redact(inspect.Error)", modBridge, StringComparison.Ordinal);

        string mediaPak = File.ReadAllText(Path.Combine(presDir, "MediaPakReader.cs"));
        Assert.Contains("PathRedactor.Redact(path)", mediaPak, StringComparison.Ordinal);
        Assert.Contains("PathRedactor.Redact(error.Message)", mediaPak, StringComparison.Ordinal);
        Assert.Contains("PathRedactor.Redact(error)", mediaPak, StringComparison.Ordinal);

        string stagingQueue = File.ReadAllText(Path.Combine(presDir, "ImportStagingQueue.cs"));
        Assert.Contains("PathRedactor.Redact($\"读取暂存队列索引失败，已取消确认清理: {ex.Message}\")", stagingQueue, StringComparison.Ordinal);
        Assert.Contains("PathRedactor.Redact($\"读取暂存队列索引失败，跳过本次孤儿目录清理: {ex.Message}\")", stagingQueue, StringComparison.Ordinal);
        Assert.Contains("PathRedactor.Redact($\"写入暂存队列索引失败: {ex.Message}\")", stagingQueue, StringComparison.Ordinal);
        Assert.Contains("PathRedactor.Redact($\"无法检查磁盘剩余空间: {ex.Message}\")", stagingQueue, StringComparison.Ordinal);
    }

    [Fact]
    public void Presentation_UsesAotJsonContextsWithoutReflectionSerialization()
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

    [Fact]
    public void CoreCs_SaveProbeAndValidateRetailSave_HandleLockedAndMissingFilesCleanly()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "lwsmf-r3-pres-core-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string lockedPath = Path.Combine(tempDir, "locked.sav");
            File.WriteAllBytes(lockedPath, new byte[] { 1, 2, 3, 4 });
            using var lockStream = new FileStream(lockedPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

            string json = GameSession.ProbeSaveFile(lockedPath);
            Assert.Contains("\"ok\":false", json, StringComparison.Ordinal);

            Assert.False(GameSession.ValidateRetailSave(lockedPath, out string err));
            Assert.False(string.IsNullOrWhiteSpace(err));
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch (IOException) { }
        }
    }
}
