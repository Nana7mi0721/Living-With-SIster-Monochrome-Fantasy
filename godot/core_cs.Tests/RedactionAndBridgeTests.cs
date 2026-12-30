using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Lwsmf.Core;
using Xunit;
using static Lwsmf.Core.Tests.AuditTestFixtures;

namespace Lwsmf.Core.Tests;

public sealed class RedactionAndBridgeTests
{
    [Fact]
    public void PathRedactor_SourceIncludesJsonEscapedAndCaseInsensitiveUnixRules()
    {
        string godotRoot = FindGodotRoot();
        string redactorSource = File.ReadAllText(Path.Combine(godotRoot, "presentation", "PathRedactor.cs"));

        // Windows rules must match one or more separators ([\\/]+) for JSON-escaped paths.
        Assert.Contains(@"[A-Za-z]:[\\/]+Users[\\/]+", redactorSource, StringComparison.Ordinal);

        // Unix /Users and /home rules must tolerate case-insensitive APFS.
        Assert.Matches(
            new Regex(@"/(?:\(\?:)?Users\|home\)?/.+RegexOptions\.IgnoreCase", RegexOptions.Singleline),
            redactorSource);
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
    public void PathRedactor_RedactsCrossPlatformPaths_UncVariants_And_MultiPathNonGreedily()
    {
        string godotRoot = FindGodotRoot();
        string src = File.ReadAllText(Path.Combine(godotRoot, "presentation", "PathRedactor.cs"));
        List<(Regex Pattern, string Replacement)> rules = LoadPathRedactorRulesFromSource(src);
        Assert.True(rules.Count >= 25, $"Expected all PathRedactor rules to parse (got {rules.Count}).");
        const string posixUserRoot = "/" + "Users/";
        const string winUserRoot = "C:" + "\\Users\\";

        // iOS Bundle & AppGroup containers (/private/var and /var variants).
        string iosBundle = ApplyPathRedactorRules(rules, "/private/var/containers/Bundle/Application/12AB-34CD/MyApp.app/x");
        Assert.DoesNotContain("12AB-34CD", iosBundle, StringComparison.Ordinal);
        Assert.Equal("<USER_DIR>/MyApp.app/x", iosBundle);

        string iosBundleNoPriv = ApplyPathRedactorRules(rules, "/var/containers/Bundle/Application/99AA-BBCC/MyApp.app/y");
        Assert.DoesNotContain("99AA-BBCC", iosBundleNoPriv, StringComparison.Ordinal);
        Assert.Equal("<USER_DIR>/MyApp.app/y", iosBundleNoPriv);

        string iosAppGroup = ApplyPathRedactorRules(rules, "/private/var/mobile/Containers/Shared/AppGroup/56EF-7890/db.sqlite");
        Assert.DoesNotContain("56EF-7890", iosAppGroup, StringComparison.Ordinal);
        Assert.Equal("<USER_DIR>/db.sqlite", iosAppGroup);

        string iosAppGroupNoPriv = ApplyPathRedactorRules(rules, "/var/mobile/Containers/Shared/AppGroup/DEAD-BEEF/prefs.json");
        Assert.DoesNotContain("DEAD-BEEF", iosAppGroupNoPriv, StringComparison.Ordinal);
        Assert.Equal("<USER_DIR>/prefs.json", iosAppGroupNoPriv);

        // Android /data/user_de/ and external SD /storage/XXXX-XXXX/.
        string androidDe = ApplyPathRedactorRules(rules, "/data/user_de/0/com.lwsmf.remake/files/save.json");
        Assert.DoesNotContain("com.lwsmf.remake", androidDe, StringComparison.Ordinal);
        Assert.Equal("<USER_DIR>/files/save.json", androidDe);

        string androidSd = ApplyPathRedactorRules(rules, "/storage/1234-ABCD/LWSMF/save_01.json");
        Assert.DoesNotContain("1234-ABCD", androidSd, StringComparison.Ordinal);
        Assert.Equal("<USER_DIR>/LWSMF/save_01.json", androidSd);

        // Windows non-Users drive paths (raw, JSON-escaped, and \\?\D:\...).
        string winNonUsers = ApplyPathRedactorRules(rules, @"open D:\Secret\Project\save.json and E:\Study\My Repo\file.txt");
        Assert.DoesNotContain("Secret", winNonUsers, StringComparison.Ordinal);
        Assert.DoesNotContain("Project", winNonUsers, StringComparison.Ordinal);
        Assert.DoesNotContain("Study", winNonUsers, StringComparison.Ordinal);
        Assert.DoesNotContain("My Repo", winNonUsers, StringComparison.Ordinal);
        Assert.Equal("open <HOST_PATH>/save.json and <HOST_PATH>/file.txt", winNonUsers);

        string jsonNonUsers = ApplyPathRedactorRules(rules, "{\"p\":\"D:\\\\Secret\\\\save.json\"}");
        Assert.DoesNotContain("Secret", jsonNonUsers, StringComparison.Ordinal);
        Assert.Equal("{\"p\":\"<HOST_PATH>/save.json\"}", jsonNonUsers);

        string extWinPath = ApplyPathRedactorRules(rules, @"\\?\D:\Secret\a.txt and \\?\C:\" + "Users\\Alice\\b.txt");
        Assert.DoesNotContain("Secret", extWinPath, StringComparison.Ordinal);
        Assert.DoesNotContain("Alice", extWinPath, StringComparison.Ordinal);
        Assert.Equal("<HOST_PATH>/a.txt and <USER_DIR>/b.txt", extWinPath);

        // \\?\UNC\server\share\... (raw and JSON-escaped) and POSIX //server/share/... (preserving scheme:// and ///).
        string extUnc = ApplyPathRedactorRules(rules, @"\\?\UNC\MyNas\PrivateShare\docs\a.txt");
        Assert.DoesNotContain("MyNas", extUnc, StringComparison.Ordinal);
        Assert.DoesNotContain("PrivateShare", extUnc, StringComparison.Ordinal);
        Assert.Equal(@"<UNC_PATH>/docs\a.txt", extUnc);

        string jsonExtUnc = ApplyPathRedactorRules(rules, "{\"err\":\"\\\\\\\\?\\\\UNC\\\\MyNas\\\\PrivateShare\\\\a.txt\"}");
        Assert.DoesNotContain("MyNas", jsonExtUnc, StringComparison.Ordinal);
        Assert.DoesNotContain("PrivateShare", jsonExtUnc, StringComparison.Ordinal);
        Assert.Equal("{\"err\":\"<UNC_PATH>/a.txt\"}", jsonExtUnc);

        string posixUnc = ApplyPathRedactorRules(rules, "open //fileserver/share/save.sav and https://example.com/ok user://diagnostics/diag.txt");
        Assert.DoesNotContain("fileserver", posixUnc, StringComparison.Ordinal);
        Assert.Equal("open <UNC_PATH>/save.sav and https://example.com/ok user://diagnostics/diag.txt", posixUnc);

        // Multi-path per line must not greedily swallow intervening text.
        Assert.Equal("copy <USER_DIR> and <USER_DIR>/save.json",
            ApplyPathRedactorRules(rules, "copy " + posixUserRoot + "Alice and " + posixUserRoot + "Bob/save.json"));
        Assert.Equal("open <USER_DIR> and <USER_DIR>/save.json",
            ApplyPathRedactorRules(rules, "open " + winUserRoot + "Alice and " + winUserRoot + "Bob\\save.json"));
        Assert.Equal("open <USER_DIR> and <HOST_PATH>/save.json",
            ApplyPathRedactorRules(rules, "open " + winUserRoot + "Alice and D:\\Secret\\save.json"));
        Assert.Equal("open <USER_DIR>/a.txt and <USER_DIR>/b.txt",
            ApplyPathRedactorRules(rules, "open " + winUserRoot + "John Doe\\a.txt and " + winUserRoot + "Jane Doe\\b.txt"));
        Assert.Equal("err at <USER_DIR>",
            ApplyPathRedactorRules(rules, "err at " + winUserRoot + "John Doe"));
    }

    [Fact]
    public void DirectoryAndErrorRedactionBoundaries_AreHardened()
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

        string stagingQueue = string.Join("\n", Directory.GetFiles(presDir, "ImportStagingQueue*.cs").OrderBy(p => p, StringComparer.Ordinal).Select(File.ReadAllText));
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
    public void Presentation_AllJsonSerializerCallsUseAotContexts()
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
    public void IosFilePickerBridge_And_Utf8FilenameContract_MatchCrossPlatformSpec()
    {
        string godotRoot = FindGodotRoot();
        string presDir = Path.Combine(godotRoot, "presentation");

        string bridgeSrc = File.ReadAllText(Path.Combine(presDir, "IosFilePickerBridge.cs"));
        Assert.DoesNotContain("_emptyResult", bridgeSrc, StringComparison.Ordinal);
        Assert.Contains("dict.MakeReadOnly();", bridgeSrc, StringComparison.Ordinal);
        Assert.Contains("private readonly object _syncLock = new();", bridgeSrc, StringComparison.Ordinal);
        Assert.Contains("lock (_syncLock)", bridgeSrc, StringComparison.Ordinal);
        Assert.Contains("TryRegisterDllImportResolver(", bridgeSrc, StringComparison.Ordinal);
        Assert.Contains("catch (InvalidOperationException)", bridgeSrc, StringComparison.Ordinal);
        Assert.Contains("ArgumentException or PlatformNotSupportedException or NotSupportedException", bridgeSrc, StringComparison.Ordinal);

        string stagingSrc = string.Join("\n", Directory.GetFiles(presDir, "ImportStagingQueue*.cs").OrderBy(p => p, StringComparer.Ordinal).Select(File.ReadAllText));
        Assert.Contains("private const int MaxFileNameUtf8Bytes = 200;", stagingSrc, StringComparison.Ordinal);
        Assert.Contains("TruncateUtf8Runes(", stagingSrc, StringComparison.Ordinal);
        Assert.Contains("Rune.DecodeFromUtf16", stagingSrc, StringComparison.Ordinal);
        Assert.Contains("Encoding.UTF8.GetByteCount", stagingSrc, StringComparison.Ordinal);

        // iOS and Android native sanitizers share the exact 200 UTF-8 byte cap.
        string iosSrc = File.ReadAllText(Path.Combine(godotRoot, "platform", "ios", "LwsmfIosFilePicker.mm"));
        Assert.Contains("kMaxFilenameUtf8Bytes = 200", iosSrc, StringComparison.Ordinal);
        Assert.Contains("LwsmfTruncateUtf8Scalars", iosSrc, StringComparison.Ordinal);

        string androidPolicySrc = File.ReadAllText(Path.Combine(
            godotRoot, "addons", "lwsmf_android_importer", "android_plugin",
            "src", "main", "java", "com", "lwsmf", "remake", "importer", "StagingSecurityPolicy.kt"));
        Assert.Contains("MAX_DISPLAY_NAME_UTF8_BYTES = 200", androidPolicySrc, StringComparison.Ordinal);
        Assert.Contains("truncateUtf8Scalars", androidPolicySrc, StringComparison.Ordinal);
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
    public void Opcode150_PictureMask_UsesTopNibble_0xF0000000()
    {
        var host = new PictureCaptureHost();
        var vm = new EventVm { Host = host };
        vm.Vars.Set(5, 77);

        int packedHighNibble = unchecked((int)0x1000_0000u) | (Magic.VarBase + 5);
        int plainVar = Magic.VarBase + 5;
        int literalWithBit24 = 0x0100_0000 | 42;

        vm.RegisterProgram(Program.FromSlots(1, "PicMask", new List<Slot>
        {
            Slot.Command(150, new[] { 0, 1, packedHighNibble, plainVar, literalWithBit24 }, new[] { "pic.png" }),
            Slot.Command(172)
        }));
        vm.CreateInstance(1);
        vm.StepFrame();

        Assert.Single(host.Commands);
        PictureCmd cmd = host.Commands[0];
        Assert.Equal(packedHighNibble, cmd.Args[0]);
        Assert.Equal(77, cmd.Args[1]);
        Assert.Equal(literalWithBit24, cmd.Args[2]);
    }

    [Fact]
    public void PathRedactor_RedactsJsonCredentialsAndCookieHeaders()
    {
        string godotRoot = FindGodotRoot();
        string src = File.ReadAllText(Path.Combine(godotRoot, "presentation", "PathRedactor.cs"));
        List<(Regex Pattern, string Replacement)> rules = LoadPathRedactorRulesFromSource(src);

        string jsonStrCreds = "{\"token\":\"sec-abc\\\"123\",\"pin\":\"482910\",\"ok\":true}";
        string redactedStr = ApplyPathRedactorRules(rules, jsonStrCreds);
        Assert.DoesNotContain("sec-abc", redactedStr, StringComparison.Ordinal);
        Assert.DoesNotContain("482910", redactedStr, StringComparison.Ordinal);
        Assert.Equal("{\"token\":\"<REDACTED>\",\"pin\":\"<REDACTED>\",\"ok\":true}", redactedStr);

        string jsonBareCreds = "{\"token\": 998877, \"pin\": 123456}";
        string redactedBare = ApplyPathRedactorRules(rules, jsonBareCreds);
        Assert.DoesNotContain("998877", redactedBare, StringComparison.Ordinal);
        Assert.DoesNotContain("123456", redactedBare, StringComparison.Ordinal);
        Assert.Equal("{\"token\": <REDACTED>, \"pin\": <REDACTED>}", redactedBare);

        string headers = "cookie: sid=secret123; theme=dark\r\nSet-Cookie: auth=xyz789; HttpOnly\r\nHost: 127.0.0.1";
        string redactedHeaders = ApplyPathRedactorRules(rules, headers);
        Assert.DoesNotContain("secret123", redactedHeaders, StringComparison.Ordinal);
        Assert.DoesNotContain("xyz789", redactedHeaders, StringComparison.Ordinal);
        Assert.Contains("Cookie: <REDACTED>", redactedHeaders, StringComparison.Ordinal);
        Assert.Contains("Set-Cookie: <REDACTED>", redactedHeaders, StringComparison.Ordinal);
        Assert.Contains("Host: 127.0.0.1", redactedHeaders, StringComparison.Ordinal);
    }

    [Fact]
    public void PathRedactor_MasksEntireCookieLinesAndPreservesAdjacentHeaders()
    {
        string src = File.ReadAllText(Path.Combine(FindGodotRoot(), "presentation", "PathRedactor.cs"));
        var rules = LoadPathRedactorRulesFromSource(src);
        string headers = "cOoKiE:\ta=\"x\"; b=y; c=\"z\"\r\nSet-Cookie: d=\"u\"; Path=/; e=v\n"
            + "Cookie: \r\nHost: local\nCookie: f=w; g=\"q\"";
        string expected = "Cookie: <REDACTED>\r\nSet-Cookie: <REDACTED>\n"
            + "Cookie: <REDACTED>\r\nHost: local\nCookie: <REDACTED>";
        Assert.True(string.Equals(expected, ApplyPathRedactorRules(rules, headers), StringComparison.Ordinal),
            "Header redaction must cover quoted values and all pairs up to each line break.");
    }

    [Fact]
    public void PathRedactor_RedactsExtendedEnvDirsBeforeUserProfile()
    {
        string godotRoot = FindGodotRoot();
        string src = File.ReadAllText(Path.Combine(godotRoot, "presentation", "PathRedactor.cs"));

        int tempIdx = src.IndexOf("GetEnvironmentVariable(\"TEMP\")", StringComparison.Ordinal);
        int tmpIdx = src.IndexOf("GetEnvironmentVariable(\"TMP\")", StringComparison.Ordinal);
        int localAppIdx = src.IndexOf("GetEnvironmentVariable(\"LOCALAPPDATA\")", StringComparison.Ordinal);
        int appIdx = src.IndexOf("GetEnvironmentVariable(\"APPDATA\")", StringComparison.Ordinal);
        int userProfIdx = src.IndexOf("GetEnvironmentVariable(\"USERPROFILE\")", StringComparison.Ordinal);
        int homeIdx = src.IndexOf("GetEnvironmentVariable(\"HOME\")", StringComparison.Ordinal);

        Assert.True(tempIdx > 0 && tmpIdx > 0 && localAppIdx > 0 && appIdx > 0 && userProfIdx > 0 && homeIdx > 0);
        Assert.True(tempIdx < userProfIdx && tmpIdx < userProfIdx && localAppIdx < userProfIdx && appIdx < userProfIdx);
    }

    [Fact]
    public void MediaPakReader_And_ModVfsBridge_ProvideThreadSafeOutErrorOverloadsAndStrictUtf8()
    {
        string godotRoot = FindGodotRoot();
        string presDir = Path.Combine(godotRoot, "presentation");

        string pakSrc = File.ReadAllText(Path.Combine(presDir, "MediaPakReader.cs"));
        Assert.Contains("public byte[]? Read(string name, out string? error)", pakSrc, StringComparison.Ordinal);
        Assert.Contains("public Image? ReadImage(string name, out string? error)", pakSrc, StringComparison.Ordinal);
        Assert.Contains("public AudioStream? ReadAudioStream(string name, out string? error)", pakSrc, StringComparison.Ordinal);
        Assert.Contains("throwOnInvalidBytes: true", pakSrc, StringComparison.Ordinal);

        string bridgeSrc = File.ReadAllText(Path.Combine(presDir, "ModVfsBridge.cs"));
        Assert.Contains("public AudioStream? ReadAudioStream(string logical, out string? error)", bridgeSrc, StringComparison.Ordinal);

        string pacingSrc = File.ReadAllText(Path.Combine(presDir, "WindowsFramePacing.cs"));
        Assert.Contains("SafeWaitHandle", pacingSrc, StringComparison.Ordinal);
        Assert.Contains("DangerousAddRef", pacingSrc, StringComparison.Ordinal);
        Assert.Contains("DangerousRelease", pacingSrc, StringComparison.Ordinal);
    }
}
