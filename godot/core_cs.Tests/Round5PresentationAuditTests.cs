using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text.RegularExpressions;
using System.Threading;
using Lwsmf.Core;
using Xunit;

namespace Lwsmf.Core.Tests;

public sealed class Round5PresentationAuditTests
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

    [Theory]
    [InlineData("10.0.0.1", true)]
    [InlineData("10.255.255.254", true)]
    [InlineData("172.16.0.1", true)]
    [InlineData("172.31.255.254", true)]
    [InlineData("192.168.0.1", true)]
    [InlineData("192.168.255.254", true)]
    [InlineData("127.0.0.1", false)]
    [InlineData("127.1.2.3", false)]
    [InlineData("169.254.169.254", false)]
    [InlineData("169.254.1.1", false)]
    [InlineData("8.8.8.8", false)]
    [InlineData("1.1.1.1", false)]
    [InlineData("100.64.0.1", false)]
    [InlineData("172.15.255.255", false)]
    [InlineData("172.32.0.1", false)]
    [InlineData("192.167.1.1", false)]
    [InlineData("192.169.1.1", false)]
    [InlineData("0.0.0.0", false)]
    [InlineData("224.0.0.1", false)]
    [InlineData("255.255.255.255", false)]
    [InlineData("::1", false)]
    [InlineData("fe80::1%12", false)]
    [InlineData("::ffff:192.168.1.1", false)]
    [InlineData("localhost", false)]
    [InlineData("", false)]
    public void LanPeerDiscoveryProtocol_Rfc1918Guard_EnforcesStrictPrivateIpv4Allowlist(string rawIp, bool expectedAllowed)
    {
        bool ok = LanPeerDiscoveryProtocol.TryParseRfc1918Ipv4(rawIp, out IPAddress parsed, out string normalized);
        Assert.Equal(expectedAllowed, ok);
        if (expectedAllowed)
        {
            Assert.True(LanPeerDiscoveryProtocol.IsRfc1918Ipv4(parsed));
            Assert.False(string.IsNullOrEmpty(normalized));
        }

        // Loopback opt-in for local tests must only relax 127.0.0.1 and never other 127/8, public, link-local, or IPv6 addresses.
        bool okWithLoopback = LanPeerDiscoveryProtocol.TryParseRfc1918Ipv4(rawIp, out _, out _, allowLoopback: true);
        if (string.Equals(rawIp, "127.0.0.1", StringComparison.Ordinal))
        {
            Assert.True(okWithLoopback);
        }
        else
        {
            Assert.Equal(expectedAllowed, okWithLoopback);
        }
    }

    [Fact]
    public void LanPeerRegistry_ProtectsVerifiedPeersFromUnverifiedEvictionSpam_AndRejectsNonRfc1918()
    {
        var reg = new LanPeerRegistry("self0001", ttlMs: 10_000, maxPeers: 3, maxPeersPerIp: 2);

        // Non-RFC1918 sender IPs are rejected by default.
        var beacon = new LanPeerBeaconDto { DeviceId = "peer_a", HttpPort = 18080, DeviceName = "PeerA" };
        Assert.False(reg.Upsert(beacon, "8.8.8.8", 1_000));
        Assert.False(reg.Upsert(beacon, "169.254.169.254", 1_000));
        Assert.False(reg.Upsert(beacon, "127.0.0.1", 1_000));
        Assert.False(reg.Upsert(beacon, "fe80::1%12", 1_000));

        // Add 1 verified peer and 2 unverified peers.
        Assert.True(reg.Upsert(new LanPeerBeaconDto { DeviceId = "verified1", HttpPort = 18081, DeviceName = "Verified" }, "192.168.1.10", 1_000, verified: true));
        Assert.True(reg.Upsert(new LanPeerBeaconDto { DeviceId = "unver1", HttpPort = 18082, DeviceName = "U1" }, "192.168.1.11", 1_500, verified: false));
        Assert.True(reg.Upsert(new LanPeerBeaconDto { DeviceId = "unver2", HttpPort = 18083, DeviceName = "U2" }, "192.168.1.12", 2_000, verified: false));

        // Flood with unverified spam from new IPs: verified1 (oldest timestamp!) must survive while unverified entries churn.
        for (int i = 0; i < 20; i++)
        {
            var spam = new LanPeerBeaconDto { DeviceId = $"spam_{i:D2}", HttpPort = 18100 + i, DeviceName = $"Spam{i}" };
            Assert.True(reg.Upsert(spam, $"192.168.2.{10 + i}", 2_500 + i, verified: false));
        }

        List<LanPeerEntry> active = reg.GetActivePeers(3_000);
        Assert.Equal(3, active.Count);
        Assert.Contains(active, p => p.DeviceId == "verified1" && p.IsVerified);

        // Even an unverified re-announcement for verified1 must not strip its verified status.
        Assert.True(reg.Upsert(new LanPeerBeaconDto { DeviceId = "verified1", HttpPort = 18081, DeviceName = "Verified" }, "192.168.1.10", 3_100, verified: false));
        active = reg.GetActivePeers(3_100);
        Assert.Contains(active, p => p.DeviceId == "verified1" && p.IsVerified);

        // When all slots are occupied by verified peers, unverified spam is rejected outright.
        var allVerifiedReg = new LanPeerRegistry("self0002", ttlMs: 10_000, maxPeers: 2, maxPeersPerIp: 2);
        Assert.True(allVerifiedReg.Upsert(new LanPeerBeaconDto { DeviceId = "v1", HttpPort = 18081 }, "10.0.0.1", 1_000, verified: true));
        Assert.True(allVerifiedReg.Upsert(new LanPeerBeaconDto { DeviceId = "v2", HttpPort = 18082 }, "10.0.0.1", 2_000, verified: true));
        Assert.False(allVerifiedReg.Upsert(new LanPeerBeaconDto { DeviceId = "spam_ip", HttpPort = 18083 }, "10.0.0.1", 3_000, verified: false));
        Assert.False(allVerifiedReg.Upsert(new LanPeerBeaconDto { DeviceId = "spam_global", HttpPort = 18084 }, "10.0.0.2", 3_000, verified: false));

        List<LanPeerEntry> kept = allVerifiedReg.GetActivePeers(3_100);
        Assert.Equal(2, kept.Count);
        Assert.Contains(kept, p => p.DeviceId == "v1");
        Assert.Contains(kept, p => p.DeviceId == "v2");
    }

    [Fact]
    public void AuthFailureTracker_DefaultClock_UsesMonotonicTickCount64()
    {
        var tracker = new AuthFailureTracker(perClientThreshold: 2, globalThreshold: 10, lockoutMs: 400);
        Assert.False(tracker.RegisterFailure("192.168.1.50").Locked);
        AuthFailureResult locked = tracker.RegisterFailure("192.168.1.50");
        Assert.True(locked.Locked);
        Assert.True(tracker.IsLocked("192.168.1.50"));
        long remaining = tracker.RemainingLockoutMs("192.168.1.50");
        Assert.InRange(remaining, 1, 400);

        Thread.Sleep(450);
        Assert.False(tracker.IsLocked("192.168.1.50"));

        string godotRoot = FindGodotRoot();
        string trackerSrc = File.ReadAllText(Path.Combine(godotRoot, "core_cs", "AuthFailureTracker.cs"));
        Assert.Contains("Environment.TickCount64", trackerSrc, StringComparison.Ordinal);
        Assert.DoesNotContain("DateTimeOffset.UtcNow", trackerSrc, StringComparison.Ordinal);
        Assert.DoesNotContain("DateTime.UtcNow", trackerSrc, StringComparison.Ordinal);
    }

    [Fact]
    public void Presentation_LanAndStagingGuards_UseRfc1918_MonotonicClock_QuotaLedger_AndSmugglingChecks()
    {
        string godotRoot = FindGodotRoot();
        string presDir = Path.Combine(godotRoot, "presentation");

        string clientSrc = File.ReadAllText(Path.Combine(presDir, "LanPeerClient.cs"));
        Assert.Contains("LanPeerDiscoveryProtocol.TryParseRfc1918Ipv4", clientSrc, StringComparison.Ordinal);
        Assert.Contains("ConnectCallback", clientSrc, StringComparison.Ordinal);
        Assert.Contains("DetectedMagic, \"zip\"", clientSrc, StringComparison.Ordinal);
        Assert.Contains("TryAcquireBatchLease", clientSrc, StringComparison.Ordinal);

        string discoverySrc = File.ReadAllText(Path.Combine(presDir, "LanPeerDiscovery.cs"));
        Assert.Contains("LanPeerDiscoveryProtocol.TryParseRfc1918Ipv4", discoverySrc, StringComparison.Ordinal);
        Assert.Contains("LanPeerDiscoveryProtocol.IsRfc1918Ipv4", discoverySrc, StringComparison.Ordinal);
        Assert.Contains("TryConsumeGlobalInboundBudget", discoverySrc, StringComparison.Ordinal);
        Assert.Contains("TryConsumeGlobalReplyBudget", discoverySrc, StringComparison.Ordinal);
        Assert.Contains("Environment.TickCount64", discoverySrc, StringComparison.Ordinal);

        string resolverSrc = File.ReadAllText(Path.Combine(presDir, "LanNetworkInterfaceResolver.cs"));
        Assert.Contains("LanPeerDiscoveryProtocol.TryParseRfc1918Ipv4", resolverSrc, StringComparison.Ordinal);
        Assert.Contains("LanPeerDiscoveryProtocol.IsRfc1918Ipv4", resolverSrc, StringComparison.Ordinal);

        string httpSrc = File.ReadAllText(Path.Combine(presDir, "LanHttpProtocol.cs"));
        Assert.Contains("IsValidHttpHeaderName", httpSrc, StringComparison.Ordinal);
        Assert.Contains("headers.ContainsKey(\"Transfer-Encoding\") && headers.ContainsKey(\"Content-Length\")", httpSrc, StringComparison.Ordinal);
        Assert.Contains("Environment.TickCount64", httpSrc, StringComparison.Ordinal);
        Assert.Contains("touchActivity?.Invoke()", httpSrc, StringComparison.Ordinal);
        Assert.DoesNotContain("DateTime.UtcNow", httpSrc, StringComparison.Ordinal);

        string serverSrc = File.ReadAllText(Path.Combine(presDir, "LanSaveUploadServer.cs"));
        Assert.Contains("MaxConcurrentClientsPerIp", serverSrc, StringComparison.Ordinal);
        Assert.Contains("TryAcquirePerIpSlot", serverSrc, StringComparison.Ordinal);
        Assert.Contains("_authFailures.RemainingLockoutMs(remoteIp)", serverSrc, StringComparison.Ordinal);
        Assert.Contains("DispatchFastReject", serverSrc, StringComparison.Ordinal);
        Assert.Contains("GetPullTempDirectory", serverSrc, StringComparison.Ordinal);
        Assert.DoesNotContain("\".pull_tmp\"", serverSrc, StringComparison.Ordinal);
        Assert.Contains("ImportStagingQueue.TryCheckDiskSpace", serverSrc, StringComparison.Ordinal);
        Assert.Contains("Environment.TickCount64", serverSrc, StringComparison.Ordinal);

        string stagingSrc = File.ReadAllText(Path.Combine(presDir, "ImportStagingQueue.cs"));
        Assert.Contains("RootLedgerState", stagingSrc, StringComparison.Ordinal);
        Assert.Contains("BatchLeaseState", stagingSrc, StringComparison.Ordinal);
        Assert.Contains("StagingOperationResult", stagingSrc, StringComparison.Ordinal);
        Assert.Contains("StagingFailureKind", stagingSrc, StringComparison.Ordinal);
        Assert.Contains("GetPullTempDirectory", stagingSrc, StringComparison.Ordinal);
    }

    [Fact]
    public void Presentation_IosFilePickerBridge_And_Utf8FilenameContract_MatchCrossPlatformSpec()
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

        string stagingSrc = File.ReadAllText(Path.Combine(presDir, "ImportStagingQueue.cs"));
        Assert.Contains("private const int MaxFileNameUtf8Bytes = 200;", stagingSrc, StringComparison.Ordinal);
        Assert.Contains("TruncateUtf8Runes(", stagingSrc, StringComparison.Ordinal);
        Assert.Contains("Rune.DecodeFromUtf16", stagingSrc, StringComparison.Ordinal);
        Assert.Contains("Encoding.UTF8.GetByteCount", stagingSrc, StringComparison.Ordinal);

        // Verify iOS and Android native sanitizers share the exact 200 UTF-8 byte cap.
        string iosSrc = File.ReadAllText(Path.Combine(godotRoot, "platform", "ios", "LwsmfIosFilePicker.mm"));
        Assert.Contains("kMaxFilenameUtf8Bytes = 200", iosSrc, StringComparison.Ordinal);
        Assert.Contains("LwsmfTruncateUtf8Scalars", iosSrc, StringComparison.Ordinal);

        string androidPolicySrc = File.ReadAllText(Path.Combine(
            godotRoot, "addons", "lwsmf_android_importer", "android_plugin",
            "src", "main", "java", "com", "lwsmf", "remake", "importer", "StagingSecurityPolicy.kt"));
        Assert.Contains("MAX_DISPLAY_NAME_UTF8_BYTES = 200", androidPolicySrc, StringComparison.Ordinal);
        Assert.Contains("truncateUtf8Scalars", androidPolicySrc, StringComparison.Ordinal);
    }

    private static List<(Regex Pattern, string Replacement)> LoadPathRedactorRulesFromSource(string pathRedactorCs)
    {
        var ruleLineRx = new Regex(
            @"\(new Regex\(@""((?:[^""]|"""")*)"",\s*([^,]+),\s*TimeSpan\.FromMilliseconds\(\d+\)\),\s*""([^""]*)""\)",
            RegexOptions.Compiled);
        var rules = new List<(Regex, string)>();
        foreach (Match m in ruleLineRx.Matches(pathRedactorCs))
        {
            string pattern = m.Groups[1].Value.Replace("\"\"", "\"");
            string optsRaw = m.Groups[2].Value;
            string repl = m.Groups[3].Value;
            RegexOptions opts = RegexOptions.Compiled;
            if (optsRaw.Contains("RegexOptions.IgnoreCase", StringComparison.Ordinal))
            {
                opts |= RegexOptions.IgnoreCase;
            }
            rules.Add((new Regex(pattern, opts, TimeSpan.FromMilliseconds(200)), repl));
        }
        return rules;
    }

    private static string ApplyPathRedactorRules(List<(Regex Pattern, string Replacement)> rules, string input)
    {
        string text = input;
        foreach (var (rx, repl) in rules)
        {
            text = rx.Replace(text, repl);
        }
        return text;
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
}
