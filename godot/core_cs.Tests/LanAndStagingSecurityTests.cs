using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Lwsmf.Core;
using Xunit;
using static Lwsmf.Core.Tests.AuditTestFixtures;

namespace Lwsmf.Core.Tests;

public sealed class LanAndStagingSecurityTests
{
    [Fact]
    public void LanPullGenerationGate_CompleteExecution_ResetsInFlightWithoutClobberingNewerPull()
    {
        var gate = new LanPullGenerationGate<string>();

        Assert.True(gate.TryBeginPull(out long gen1, out CancellationTokenSource? cts1));
        Assert.NotNull(cts1);
        Assert.True(gate.IsInFlight);

        // Simulate the unhandled exception path where TrySetCompletedResult was never called.
        gate.CompleteExecution(cts1!);
        Assert.False(gate.IsInFlight);

        Assert.True(gate.TryBeginPull(out long gen2, out CancellationTokenSource? cts2));
        Assert.NotNull(cts2);
        Assert.True(gen2 > gen1);
        Assert.True(gate.IsInFlight);

        // Pull 3 can begin after cancellation while Pull 2's finally has not completed.
        gate.CancelPull();
        Assert.False(gate.IsInFlight);
        Assert.True(gate.TryBeginPull(out long gen3, out CancellationTokenSource? cts3));
        Assert.NotNull(cts3);
        Assert.True(gen3 > gen2);

        gate.CompleteExecution(cts2!);
        Assert.True(gate.IsInFlight);

        gate.CompleteExecution(cts3!);
        Assert.False(gate.IsInFlight);
    }

    [Fact]
    public void LanPeerDiscovery_DrainsScanTaskBeforeDisposingCts()
    {
        string godotRoot = FindGodotRoot();
        string discoverySource = File.ReadAllText(Path.Combine(godotRoot, "presentation", "LanPeerDiscovery.cs"));

        Assert.Contains("_scanTask", discoverySource, StringComparison.Ordinal);
        Assert.Contains("ScheduleDrainAndDispose(cts, recv, announce, scan)", discoverySource, StringComparison.Ordinal);
        Assert.Contains("ObjectDisposedException", discoverySource, StringComparison.Ordinal);
    }

    [Fact]
    public void LanPeerRegistry_IndexesByIpAndDeviceId_AndEnforcesPerIpCap()
    {
        var reg = new LanPeerRegistry("self", ttlMs: 10_000, maxPeers: 8, maxPeersPerIp: 2);
        Assert.True(reg.Upsert(new LanPeerBeaconDto { DeviceId = "peer1", DeviceName = "Legit", HttpPort = 18080 }, "192.168.1.10", 1000));
        // Spoofing the same device_id from another IP must not overwrite the legitimate entry.
        Assert.True(reg.Upsert(new LanPeerBeaconDto { DeviceId = "peer1", DeviceName = "Spoof", HttpPort = 19999 }, "192.168.1.99", 1100));

        // The per-IP cap (2) prevents this flood from evicting 192.168.1.10.
        for (int i = 0; i < 5; i++)
        {
            Assert.True(reg.Upsert(new LanPeerBeaconDto { DeviceId = $"flood_{i}", HttpPort = 18081 + i }, "192.168.1.99", 1200 + i));
        }

        List<LanPeerEntry> active = reg.GetActivePeers(2000);
        Assert.Equal(3, active.Count);
        Assert.Contains(active, p => p.Ip == "192.168.1.10" && p.DeviceId == "peer1" && p.HttpPort == 18080);
        Assert.Equal(2, active.FindAll(p => p.Ip == "192.168.1.99").Count);
    }

    [Fact]
    public void LanPeerRegistry_ProtectsVerifiedPeersFromUnverifiedEvictionSpam_AndRejectsNonRfc1918()
    {
        var reg = new LanPeerRegistry("self0001", ttlMs: 10_000, maxPeers: 3, maxPeersPerIp: 2);

        var beacon = new LanPeerBeaconDto { DeviceId = "peer_a", HttpPort = 18080, DeviceName = "PeerA" };
        Assert.False(reg.Upsert(beacon, "8.8.8.8", 1_000));
        Assert.False(reg.Upsert(beacon, "169.254.169.254", 1_000));
        Assert.False(reg.Upsert(beacon, "127.0.0.1", 1_000));
        Assert.False(reg.Upsert(beacon, "fe80::1%12", 1_000));

        Assert.True(reg.Upsert(new LanPeerBeaconDto { DeviceId = "verified1", HttpPort = 18081, DeviceName = "Verified" }, "192.168.1.10", 1_000, verified: true));
        Assert.True(reg.Upsert(new LanPeerBeaconDto { DeviceId = "unver1", HttpPort = 18082, DeviceName = "U1" }, "192.168.1.11", 1_500, verified: false));
        Assert.True(reg.Upsert(new LanPeerBeaconDto { DeviceId = "unver2", HttpPort = 18083, DeviceName = "U2" }, "192.168.1.12", 2_000, verified: false));

        // Unverified spam from new IPs must not evict the older verified entry.
        for (int i = 0; i < 20; i++)
        {
            var spam = new LanPeerBeaconDto { DeviceId = $"spam_{i:D2}", HttpPort = 18100 + i, DeviceName = $"Spam{i}" };
            Assert.True(reg.Upsert(spam, $"192.168.2.{10 + i}", 2_500 + i, verified: false));
        }

        List<LanPeerEntry> active = reg.GetActivePeers(3_000);
        Assert.Equal(3, active.Count);
        Assert.Contains(active, p => p.DeviceId == "verified1" && p.IsVerified);

        Assert.True(reg.Upsert(new LanPeerBeaconDto { DeviceId = "verified1", HttpPort = 18081, DeviceName = "Verified" }, "192.168.1.10", 3_100, verified: false));
        active = reg.GetActivePeers(3_100);
        Assert.Contains(active, p => p.DeviceId == "verified1" && p.IsVerified);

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

        // Loopback opt-in relaxes only 127.0.0.1, never 127/8, public, link-local, or IPv6 addresses.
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
    public void AuthFailureTracker_CapsClientMap_ResetsExpiredGlobalLockout_AndReturnsZeroRetryWhenUnlocked()
    {
        long now = 10_000;
        var tracker = new AuthFailureTracker(perClientThreshold: 3, globalThreshold: 5, lockoutMs: 1_000, nowMs: () => now);

        AuthFailureResult first = tracker.RegisterFailure("10.0.0.1");
        Assert.False(first.Locked);
        Assert.Equal(0, first.RetryAfterMs);
        Assert.Equal(1, first.ClientFailures);
        Assert.Equal(1, first.GlobalFailures);

        Assert.False(tracker.RegisterFailure("10.0.0.2").Locked);
        Assert.False(tracker.RegisterFailure("10.0.0.3").Locked);
        Assert.False(tracker.RegisterFailure("10.0.0.4").Locked);
        AuthFailureResult globalLocked = tracker.RegisterFailure("10.0.0.5");
        Assert.True(globalLocked.Locked);
        Assert.Equal(1_000, globalLocked.RetryAfterMs);

        // RegisterFailure must reset an expired global lockout without a prior RemainingLockoutMs call.
        now += 1_001;
        AuthFailureResult afterExpiry = tracker.RegisterFailure("10.0.0.6");
        Assert.False(afterExpiry.Locked);
        Assert.Equal(0, afterExpiry.RetryAfterMs);
        Assert.Equal(1, afterExpiry.GlobalFailures);

        tracker.Clear();
        var capTracker = new AuthFailureTracker(perClientThreshold: 5, globalThreshold: 100_000, lockoutMs: 5_000, nowMs: () => now);
        for (int i = 0; i < 1_500; i++)
        {
            now += 1;
            AuthFailureResult res = capTracker.RegisterFailure($"192.168.{i / 256}.{i % 256}");
            Assert.False(res.Locked);
            Assert.Equal(0, res.RetryAfterMs);
            Assert.True(capTracker.TrackedClientCount <= AuthFailureTracker.MaxTrackedClients);
        }
        Assert.Equal(AuthFailureTracker.MaxTrackedClients, capTracker.TrackedClientCount);
    }

    [Fact]
    public void AuthFailureTracker_SimultaneousPerClientAndGlobalThreshold_LocksFourthIp()
    {
        long now = 50_000;
        var tracker = new AuthFailureTracker(
            perClientThreshold: 10,
            globalThreshold: 30,
            lockoutMs: 60_000,
            nowMs: () => now);

        for (int ip = 1; ip <= 3; ip++)
        {
            string client = $"10.0.0.{ip}";
            for (int attempt = 1; attempt <= 10; attempt++)
            {
                AuthFailureResult res = tracker.RegisterFailure(client);
                if (attempt == 10)
                {
                    Assert.True(res.Locked);
                    Assert.Equal(60_000, res.RetryAfterMs);
                }
                else
                {
                    Assert.False(res.Locked);
                }
            }
        }

        Assert.True(tracker.IsLocked("10.0.0.4"));
        Assert.Equal(60_000, tracker.RemainingLockoutMs("10.0.0.4"));
        AuthFailureResult fourthAttempt = tracker.RegisterFailure("10.0.0.4");
        Assert.True(fourthAttempt.Locked);
        Assert.Equal(60_000, fourthAttempt.RetryAfterMs);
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

        // TrySanitizeFileName must strip from the first dot, not use GetFileNameWithoutExtension.
        int sanIdx = queueSrc.IndexOf("public static bool TrySanitizeFileName(", StringComparison.Ordinal);
        int valBatchIdx = queueSrc.IndexOf("public static bool TryValidateBatchId(", StringComparison.Ordinal);
        Assert.True(sanIdx > 0 && valBatchIdx > sanIdx);
        string sanBody = queueSrc[sanIdx..valBatchIdx];
        Assert.Contains("candidate.IndexOf('.')", sanBody, StringComparison.Ordinal);
        Assert.DoesNotContain("GetFileNameWithoutExtension", sanBody, StringComparison.Ordinal);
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

        Assert.False(LanHttpRequestParser.TryParseHeaders(
            "POST /api/peer/save HTTP/1.1\r\nTransfer-Encoding: chunked\r\nContent-Length: 1",
            out _,
            out _,
            out _,
            out _,
            out _));
        Assert.False(LanHttpRequestParser.TryParseHeaders(
            "POST /api/peer/save HTTP/1.1\r\nX Invalid: value",
            out _,
            out _,
            out _,
            out _,
            out _));

        string httpSrc = File.ReadAllText(Path.Combine(presDir, "LanHttpProtocol.cs"));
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
    public void LanPeerDiscoveryProtocol_ModCountRoundTripAndLeafNameValidation()
    {
        var beacon = new LanPeerBeaconDto
        {
            Kind = LanPeerDiscoveryProtocol.KindAnnounce,
            DeviceId = "modpeer01",
            DeviceName = "Desktop Mod Host",
            Platform = "windows",
            HttpPort = 18088,
            SaveCount = 4,
            ModCount = 3,
            Version = "0.1.2",
        };
        Assert.True(LanPeerDiscoveryProtocol.TryEncodeBeacon(beacon, out byte[] payload));
        Assert.True(LanPeerDiscoveryProtocol.TryDecodeBeacon(payload, out LanPeerBeaconDto? decoded));
        Assert.NotNull(decoded);
        Assert.Equal(4, decoded!.SaveCount);
        Assert.Equal(3, decoded.ModCount);

        // Backward compatibility: legacy beacons without mod_count decode with ModCount == 0.
        byte[] legacyJson = System.Text.Encoding.UTF8.GetBytes(
            "{\"proto\":\"lwsmf-lan-v1\",\"kind\":\"announce\",\"device_id\":\"oldpeer1\",\"device_name\":\"Old\",\"platform\":\"android\",\"http_port\":18080,\"save_count\":2,\"ver\":\"0.1.1\"}");
        Assert.True(LanPeerDiscoveryProtocol.TryDecodeBeacon(legacyJson, out LanPeerBeaconDto? legacyDecoded));
        Assert.NotNull(legacyDecoded);
        Assert.Equal(2, legacyDecoded!.SaveCount);
        Assert.Equal(0, legacyDecoded.ModCount);

        // Peer mod leaf name validation rejects traversal, paths, NUL, and non-.zip extensions.
        Assert.True(LanPeerDiscoveryProtocol.IsSafePeerModLeafName("FFox_Mod_1.7.zip"));
        Assert.True(LanPeerDiscoveryProtocol.IsSafePeerModLeafName("上色轻量版MOD.zip"));
        Assert.False(LanPeerDiscoveryProtocol.IsSafePeerModLeafName("../secret.zip"));
        Assert.False(LanPeerDiscoveryProtocol.IsSafePeerModLeafName("sub/mod.zip"));
        Assert.False(LanPeerDiscoveryProtocol.IsSafePeerModLeafName("sub\\mod.zip"));
        Assert.False(LanPeerDiscoveryProtocol.IsSafePeerModLeafName("C:mod.zip"));
        Assert.False(LanPeerDiscoveryProtocol.IsSafePeerModLeafName("mod\0.zip"));
        Assert.False(LanPeerDiscoveryProtocol.IsSafePeerModLeafName("readme.txt"));
        Assert.False(LanPeerDiscoveryProtocol.IsSafePeerModLeafName(".hidden.zip"));

        string godotRoot = FindGodotRoot();
        string serverSrc = File.ReadAllText(Path.Combine(godotRoot, "presentation", "LanSaveUploadServer.cs"));
        Assert.Contains("/api/peer/mods", serverSrc, StringComparison.Ordinal);
        Assert.Contains("/api/peer/mods/download", serverSrc, StringComparison.Ordinal);
        Assert.Contains("X-Pairing-Pin", serverSrc, StringComparison.Ordinal);
        Assert.Contains("IsSafePeerModLeafName", serverSrc, StringComparison.Ordinal);
        Assert.Contains("TryValidateShareableModZip", serverSrc, StringComparison.Ordinal);
        Assert.Contains("disposeSemaphores: true", serverSrc, StringComparison.Ordinal);

        string httpSrc = File.ReadAllText(Path.Combine(godotRoot, "presentation", "LanHttpProtocol.cs"));
        Assert.Contains("Content-Security-Policy:", httpSrc, StringComparison.Ordinal);

        string redactorSrc = File.ReadAllText(Path.Combine(godotRoot, "presentation", "PathRedactor.cs"));
        Assert.Contains("x-upload-token", redactorSrc, StringComparison.Ordinal);
        Assert.Contains("x-pairing-pin", redactorSrc, StringComparison.Ordinal);

        string stagingSrc = File.ReadAllText(Path.Combine(godotRoot, "presentation", "ImportStagingQueue.cs"));
        Assert.Contains("HasReparsePointInsideRoot(canonicalRoot, batchDir)", stagingSrc, StringComparison.Ordinal);

        string bridgeSrc = File.ReadAllText(Path.Combine(godotRoot, "presentation", "ModVfsBridge.cs"));
        Assert.Contains("HasReparsePointInAncestorChain", bridgeSrc, StringComparison.Ordinal);

        Assert.False(SaveCodec.IsSafeAssetPath("Picture/bad\nname.png"));
        Assert.False(SaveCodec.IsSafeAssetPath("Picture/trailing .png "));
        Assert.True(SaveCodec.IsSafeAssetPath("Picture/valid_name.png"));
    }

    [Fact]
    public void LanResponseCommitState_AfterHeadersCommitted_RejectsErrorResponse()
    {
        var state = new LanResponseCommitState();

        Assert.True(state.CanWriteErrorResponse);
        state.MarkCommitted();
        Assert.True(state.IsCommitted);
        Assert.False(state.CanWriteErrorResponse);
    }

    [Fact]
    public void LanUploadLimits_SaveAndModModesHaveIsolatedCeilings()
    {
        Assert.Equal(128L * 1024L * 1024L, LanUploadLimits.GetMaxZipBytes(false));
        Assert.Equal(512L * 1024L * 1024L, LanUploadLimits.GetMaxZipBytes(true));
        Assert.True(LanUploadLimits.ModModeMaxZipBytes > LanUploadLimits.SaveModeMaxZipBytes);
    }

    [Fact]
    public async Task LanHttpRequestParser_RejectsDuplicateContentType_AndBodyStreamHonorsCancellation()
    {
        Assert.False(LanHttpRequestParser.TryParseHeaders(
            "POST /api/peer/save HTTP/1.1\r\nContent-Type: multipart/form-data\r\ncontent-type: multipart/form-data\r\nContent-Length: 4",
            out _,
            out _,
            out _,
            out _,
            out _));
        Assert.True(LanHttpRequestParser.TryParseHeaders(
            "POST /api/peer/save?token=abc HTTP/1.1\r\nContent-Type: multipart/form-data\r\nContent-Length: 4",
            out string method,
            out string path,
            out string queryToken,
            out string rawQuery,
            out Dictionary<string, string> headers));
        Assert.Equal("POST", method);
        Assert.Equal("/api/peer/save", path);
        Assert.Equal("abc", queryToken);
        Assert.Equal("token=abc", rawQuery);
        Assert.Equal("multipart/form-data", headers["Content-Type"]);

        using var source = new CancellationAwareReadStream();
        await using var body = new LanBoundedHttpBodyStream(
            source,
            new ArraySegment<byte>(Array.Empty<byte>()),
            contentLength: 1);
        using var cancellation = new CancellationTokenSource();
        Task<int> pendingRead = body.ReadAsync(
            new byte[1].AsMemory(),
            cancellation.Token).AsTask();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await pendingRead);
        Assert.True(source.ObservedCancellation);
    }

    private sealed class CancellationAwareReadStream : Stream
    {
        internal bool ObservedCancellation { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            ObservedCancellation = cancellationToken.CanBeCanceled;
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }

        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
