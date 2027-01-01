using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Lwsmf.Core;
using Xunit;
using static Lwsmf.Core.Tests.AuditTestFixtures;

namespace Lwsmf.Core.Tests;

public sealed class LanAndStagingSecurityTests
{
    // The core test project has no Godot dependency. Exercise the Release handlers without constructing native RefCounted objects.
    private static object CreatePresentationInstance(string name)
    {
        string bin = Path.Combine(FindGodotRoot(), ".godot", "mono", "temp", "bin", "Release");
        Assembly.LoadFrom(Path.Combine(bin, "GodotSharp.dll"));
        var assembly = Assembly.LoadFrom(Path.Combine(bin, "Lwsmf.dll"));
        Type type = assembly.GetType("Lwsmf.Presentation." + name, throwOnError: true)!;
        object instance = RuntimeHelpers.GetUninitializedObject(type);
        GC.SuppressFinalize(instance);
        return instance;
    }

    private static T Bind<T>(object target, string name) where T : Delegate =>
        target.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!
            .CreateDelegate<T>(target);

    private sealed class StagingFixture : IDisposable
    {
        public readonly string Root = CreateTempDir("staging");
        public readonly object Queue = CreatePresentationInstance("ImportStagingQueue");
        public readonly Func<string, Func<string>, Func<string, bool>, bool, bool> Ingest;
        private readonly PropertyInfo _quota;
        public string IndexPath => Path.Combine(Root, "pending_imports.json");
        public int Cleanup() => Bind<Func<int, int>>(Queue, "CleanupOrphanStagingDirs")(0);

        public object Ledger => Queue.GetType()
            .GetMethod("GetRootLedgerUnsafe", BindingFlags.NonPublic | BindingFlags.Static)!
            .Invoke(null, [Root])!;

        public bool RecoveryPending => (bool)Ledger.GetType().GetField("IndexRecoveryPending")!.GetValue(Ledger)!;

        public StagingFixture()
        {
            Bind<Action<string>>(Queue, "SetStagingRoot")(Root);
            _quota = Queue.GetType().GetProperty("MaxTotalStagingBytesOverrideForTesting", BindingFlags.Static | BindingFlags.NonPublic)!;
            _quota.SetValue(null, 1024L * 1024L);
            Ingest = Bind<Func<string, Func<string>, Func<string, bool>, bool, bool>>(Queue, "IngestNativeBatches");
        }

        public string Batch(string id, string displayName)
        {
            string file = Path.Combine(Directory.CreateDirectory(Path.Combine(Root, id)).FullName, "data.json");
            File.WriteAllText(file, "{}");
            string path = JsonSerializer.Serialize(file, LwsmfJsonContext.Default.String);
            return $$"""
                {"batch_id":"{{id}}","files":[{"staging_path":{{path}},"display_name":"{{displayName}}"}]}
                """;
        }

        public string[] PendingIds()
        {
            using var doc = JsonDocument.Parse(Bind<Func<string>>(Queue, "PollPendingBatchesJson")());
            return doc.RootElement.GetProperty("batches").EnumerateArray()
                .Select(item => item.GetProperty("batch_id").GetString()!).ToArray();
        }

        public void Dispose()
        {
            _quota.SetValue(null, null);
            Directory.Delete(Root, recursive: true);
        }
    }

    [Theory]
    [InlineData("""{"batches":null}""")]
    [InlineData("""{"batches":[null]}""")]
    [InlineData("""{"schema_version":-1,"batches":[]}""")]
    [InlineData("""{"schema_version":2,"batches":[]}""")]
    [InlineData("""[{"files":[{"staging_path":"x"}]}]""")]
    [InlineData("""[{"batch_id":"","files":[{"staging_path":"x"}]}]""")]
    [InlineData("""[{"batch_id":" pending ","files":[{"staging_path":"x"}]}]""")]
    [InlineData("""[{"batch_id":"../pending","files":[{"staging_path":"x"}]}]""")]
    [InlineData("""[{"batch_id":"a\\b","files":[{"staging_path":"x"}]}]""")]
    [InlineData("""[{"batch_id":"same","files":[{"staging_path":"x"}]},{"batch_id":"same","files":[{"staging_path":"y"}]}]""")]
    [InlineData("""[{"batch_id":"pending","files":null}]""")]
    [InlineData("""[{"batch_id":"pending"}]""")]
    [InlineData("""[{"batch_id":"pending","files":[]}]""")]
    [InlineData("""[{"batch_id":"pending","files":[null]}]""")]
    [InlineData("""[{"batch_id":"pending","files":[{}]}]""")]
    [InlineData("""[{"batch_id":"pending","files":[{"staging_path":""}]}]""")]
    [InlineData("""[{"batch_id":"pending","files":[{"staging_path":"  "}]}]""")]
    public void StagingIndex_InvalidStructureQuarantinesOriginalAndSuspendsDirectCleanup(string json)
    {
        using var staging = new StagingFixture();
        staging.Batch("pending", "save.json");
        staging.Batch("unreferenced", "other.json");
        File.WriteAllText(staging.IndexPath, json);
        object ledger = staging.Ledger;
        var dirty = ledger.GetType().GetField("BaselineDirty")!;
        dirty.SetValue(ledger, false);

        Assert.Equal(0, staging.Cleanup());
        Assert.True(staging.RecoveryPending);
        Assert.True((bool)dirty.GetValue(ledger)!);
        Assert.False(File.Exists(staging.IndexPath));
        string backup = Assert.Single(Directory.GetFiles(staging.Root, "pending_imports.json.corrupt.*"));
        Assert.Equal(json, File.ReadAllText(backup));
        Assert.Equal(0, staging.Cleanup());
        Assert.Equal("{}", File.ReadAllText(Path.Combine(staging.Root, "pending", "data.json")));
        Assert.True(File.Exists(Path.Combine(staging.Root, "unreferenced", "data.json")));
    }

    [Fact]
    public void StagingIndex_PollQuarantinesWholeSnapshotUntilCleanIndexAndBackupRemoval()
    {
        using var staging = new StagingFixture();
        string batch = staging.Batch("pending", "save.json");
        string valid = $$"""{"batches":[{{batch}}]}""";
        File.WriteAllText(staging.IndexPath, $$"""{"batches":[{{batch}},{"batch_id":"broken","files":null}]}""");
        Assert.Empty(staging.PendingIds());
        Assert.True(staging.RecoveryPending);
        string backup = Assert.Single(Directory.GetFiles(staging.Root, "pending_imports.json.corrupt.*"));
        File.WriteAllText(staging.IndexPath, """{"batches":[]}""");
        Assert.Equal(0, staging.Cleanup());
        Assert.True(staging.RecoveryPending);
        File.Delete(staging.IndexPath);
        File.Delete(backup);
        Assert.Equal(0, staging.Cleanup());
        Assert.True(staging.RecoveryPending);

        File.WriteAllText(staging.IndexPath, valid);
        staging.Batch("orphan", "other.json");
        Assert.Equal(1, staging.Cleanup());
        Assert.False(staging.RecoveryPending);
        Assert.Equal(["pending"], staging.PendingIds());
        Assert.False(Directory.Exists(Path.Combine(staging.Root, "orphan")));
    }

    [Theory]
    [InlineData("""[BATCH]""")]
    [InlineData("""{"schema_version":0,"batches":[BATCH]}""")]
    [InlineData("""{"schema_version":1,"batches":[BATCH]}""")]
    public void StagingIndex_LegacyAndCurrentIndexesProtectOnlyPendingBatches(string format)
    {
        using var staging = new StagingFixture();
        string batch = staging.Batch("pending_1-A", "save.json");
        staging.Batch("orphan", "other.json");
        File.WriteAllText(staging.IndexPath, format.Replace("BATCH", batch, StringComparison.Ordinal));
        Assert.Equal(1, staging.Cleanup());
        Assert.False(Directory.Exists(Path.Combine(staging.Root, "orphan")));
        Assert.Equal(["pending_1-A"], staging.PendingIds());
        Assert.False(staging.RecoveryPending);
        Assert.Empty(Directory.GetFiles(staging.Root, "*.corrupt.*"));
    }

    [Fact]
    public void StagingIndex_RepeatedPollsReuseDigestsUntilLengthOrTimestampChanges()
    {
        using var staging = new StagingFixture();
        string batch = staging.Batch("pending", "save.json");
        string file = Path.Combine(staging.Root, "pending", "data.json");
        File.WriteAllText(staging.IndexPath, $"[{batch}]");
        int hashes = 0;
        Action count = () => hashes++;
        staging.Queue.GetType().GetProperty("BeforeFileHash", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(staging.Queue, count);

        Assert.Equal(["pending"], staging.PendingIds());
        Assert.Equal(["pending"], staging.PendingIds());
        Assert.Equal(1, hashes);

        DateTime stamp = File.GetLastWriteTimeUtc(file);
        File.WriteAllText(file, "{ }");
        File.SetLastWriteTimeUtc(file, stamp);
        Assert.Equal(["pending"], staging.PendingIds());
        Assert.Equal(2, hashes);
        File.SetLastWriteTimeUtc(file, stamp.AddSeconds(-10));
        Assert.Equal(["pending"], staging.PendingIds());
        Assert.Equal(["pending"], staging.PendingIds());
        Assert.Equal(3, hashes);
    }

    [Fact]
    public void StagingIndex_ConfirmationRescansForStructuralCorruptionBeforeDeletion()
    {
        using var staging = new StagingFixture();
        staging.Batch("pending", "save.json");
        File.WriteAllText(staging.IndexPath, "[]");
        Action corrupt = () => File.WriteAllText(staging.IndexPath, """[{"batch_id":""}]""");
        staging.Queue.GetType().GetProperty("BeforeOrphanConfirmation", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(staging.Queue, corrupt);
        Assert.Equal(0, staging.Cleanup());
        Assert.True(staging.RecoveryPending);
        Assert.True(File.Exists(Path.Combine(staging.Root, "pending", "data.json")));
    }

    [Theory]
    [InlineData("CON.sav")]
    [InlineData("nul.json")]
    [InlineData("com1.zip")]
    [InlineData("LPT9.rpgsave")]
    [InlineData("con .sav")]
    [InlineData("aux.tar.gz")]
    public void NativeQueue_AcknowledgesOnlyReservedHeadAndIngestsNextBatchImmediately(string name)
    {
        using var staging = new StagingFixture();
        var pending = new Queue<string>([staging.Batch("bad", name), staging.Batch("next", "_" + name)]);
        string Poll() => pending.Peek();
        bool Ack(string id)
        {
            Assert.Equal("bad", id);
            pending.Dequeue();
            return true;
        }

        Assert.False(staging.Ingest(Poll(), Poll, Ack, true));
        Assert.Single(pending);
        Assert.Equal(["next"], staging.PendingIds());
        Assert.True(staging.Ingest(Poll(), Poll, Ack, true));
        Assert.Equal(["next"], staging.PendingIds());
    }

    [Fact]
    public void NativeQueue_MixedArraySkipsMalformedBatchesAndRetainsTransientFilesForRetry()
    {
        using var staging = new StagingFixture();
        string reserved = staging.Batch("reserved", "Con.sav");
        string busy = staging.Batch("busy", "save_01.json");
        string valid = staging.Batch("ready", "save_02.json");
        string snapshot = $$"""[{{reserved}},{"batch_id":"malformed","files":42},{{busy}},{{valid}}]""";
        var acked = new List<string>();
        using (File.Open(Path.Combine(staging.Root, "busy", "data.json"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.False(staging.Ingest(snapshot, () => snapshot, id => { acked.Add(id); return true; }, false));
            Assert.Equal(["malformed", "reserved"], acked.OrderBy(id => id));
            Assert.Equal(["ready"], staging.PendingIds());
        }
        Assert.True(staging.Ingest(busy, () => busy, _ => throw new InvalidOperationException(), false));
        Assert.Equal(["ready", "busy"], staging.PendingIds());
    }

    [Fact]
    public void NativeQueue_DoesNotAcknowledgeStaleSnapshotsOrDiscardValidSiblingsWithTheSameId()
    {
        using var staging = new StagingFixture();
        string rejected = staging.Batch("same", "prn.sav");
        string valid = staging.Batch("same", "SaveData01.sav");
        bool UnexpectedAck(string id) => throw new InvalidOperationException(id);
        Assert.False(staging.Ingest(rejected, () => valid, UnexpectedAck, true));
        string mixed = $"[{rejected},{valid}]";
        Assert.False(staging.Ingest(mixed, () => mixed, UnexpectedAck, false));
        Assert.Equal(["same"], staging.PendingIds());
    }

    private sealed class LanFixture : IDisposable
    {
        private readonly StagingFixture _staging = new();
        private readonly SemaphoreSlim _pullSlots = new(2);
        private readonly object _server = CreatePresentationInstance("LanSaveUploadServer");
        private readonly Func<NetworkStream, string, CancellationToken, Task<bool>> _handle;
        private readonly string _pin;

        public LanFixture(string mode)
        {
            FieldInfo Field(string name) => _server.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!;
            Field("_lifecycleLock").SetValue(_server, new object());
            Field("_pullSlots").SetValue(_server, _pullSlots);
            Field("_stagingQueue").SetValue(_server, _staging.Queue);
            foreach (string name in new[] { "_completedBatches", "_modMetaCache", "_authFailures" })
            {
                var field = Field(name);
                object[] args = name == "_authFailures" ? [10, 30, 60_000L, null!, 0L] : [];
                field.SetValue(_server, Activator.CreateInstance(field.FieldType, args));
            }
            Bind<Action>(_server, "RotateTokenUnsafe")();
            _pin = Bind<Func<string>>(_server, "GetToken")();
            Bind<Action<int>>(_server, "SetHeaderReadTimeoutMs")(5000);
            Bind<Action<string>>(_server, "SetStagingRoot")(_staging.Root);
            var saves = Directory.CreateDirectory(Path.Combine(_staging.Root, "saves"));
            var mods = Directory.CreateDirectory(Path.Combine(_staging.Root, "mods"));
            File.WriteAllText(Path.Combine(saves.FullName, "save_01.json"), "{}");
            using (var archive = ZipFile.Open(Path.Combine(mods.FullName, "sample.zip"), ZipArchiveMode.Create))
            using (var entry = archive.CreateEntry("Picture/test.png").Open())
                entry.WriteByte(1);
            Bind<Action<string>>(_server, "SetSaveDirectory")(saves.FullName);
            Bind<Action<string>>(_server, "SetModsDirectory")(mods.FullName);
            Bind<Action<string>>(_server, "SetTransferMode")(mode);
            _handle = Bind<Func<NetworkStream, string, CancellationToken, Task<bool>>>(_server, "HandleHttpRequestAsync");
        }

        public async Task<string> Request(string path, int status, string? fileName = null, long? declaredBytes = null)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            using var client = new TcpClient();
            await client.ConnectAsync((IPEndPoint)listener.LocalEndpoint, timeout.Token);
            using var peer = await listener.AcceptTcpClientAsync(timeout.Token);
            string method = fileName == null ? "GET" : "POST";
            string request = $"{method} {path} HTTP/1.1\r\nHost: localhost\r\nX-Pairing-Pin: {_pin}\r\n";
            if (fileName != null)
            {
                string body = $"--part\r\nContent-Disposition: form-data; name=\"file\"; filename=\"{fileName}\"\r\n\r\n{{}}\r\n--part--\r\n";
                request += $"Content-Type: multipart/form-data; boundary=part\r\nContent-Length: {declaredBytes ?? body.Length}\r\n\r\n{body}";
            }
            else
                request += "\r\n";
            await client.GetStream().WriteAsync(Encoding.ASCII.GetBytes(request), timeout.Token);
            Assert.True(await _handle(peer.GetStream(), "127.0.0.1", timeout.Token));
            peer.Client.Shutdown(SocketShutdown.Send);
            using var reader = new StreamReader(client.GetStream());
            string response = await reader.ReadToEndAsync(timeout.Token);
            Assert.StartsWith($"HTTP/1.1 {status} ", response);
            string[] parts = response.Split("\r\n\r\n", 2);
            if (status != 200)
            {
                Assert.Contains("application/json", parts[0]);
                using var error = JsonDocument.Parse(parts[1]);
                Assert.False(error.RootElement.GetProperty("ok").GetBoolean());
                Assert.NotEmpty(error.RootElement.GetProperty("error").GetString()!);
            }
            return parts[1];
        }

        public void Dispose()
        {
            _pullSlots.Dispose();
            _staging.Dispose();
        }
    }

    [Theory]
    [InlineData("save")]
    [InlineData("mod")]
    public async Task LanServer_BothDirectoriesConfigured_OnlyExposesActiveMode(string mode)
    {
        using var server = new LanFixture(mode);
        bool mods = mode == "mod";
        foreach (string path in new[] { "/api/meta", "/api/peer/meta" })
        {
            var meta = JsonSerializer.Deserialize(await server.Request(path, 200), LwsmfJsonContext.Default.LanPeerMetaDto);
            Assert.NotNull(meta);
            Assert.True(meta.Ok);
            Assert.Equal(mods ? 0 : 1, meta.SaveCount);
            Assert.Equal(mods ? 1 : 0, meta.ModCount);
            Assert.Equal(mods ? Array.Empty<string>() : ["save_01.json"], meta.Files);
        }
        await server.Request("/api/peer/mods", mods ? 200 : 403);
        await server.Request("/api/peer/mods/download?name=sample.zip", mods ? 200 : 403);
        await server.Request("/api/pull-saves", mods ? 403 : 200);
        await server.Request("/api/pull/saves.zip", mods ? 403 : 200);
    }

    [Fact]
    public async Task LanServer_UploadEnforcesModZipAndSaveSizeCeilings()
    {
        using (var modServer = new LanFixture("mod"))
        {
            await modServer.Request("/upload", 400, "data.json");
            await modServer.Request("/upload", 400, "fake.zip");
        }
        using var saveServer = new LanFixture("save");
        await saveServer.Request("/upload", 413, "large.zip", 133L * 1024 * 1024);
        await saveServer.Request("/upload", 200, "save_01.json");
    }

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
        AuthFailureResult globalThrottled = tracker.RegisterFailure("10.0.0.5");
        Assert.True(globalThrottled.Locked);
        Assert.Equal(1_000, globalThrottled.RetryAfterMs);
        Assert.False(tracker.IsLocked("10.0.0.6"));

        // Sliding window decay clears prior failures without needing a separate global lock reset.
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

        // When all tracked slots hold active lockouts, unknown IPs receive transient backoff without evicting active locks.
        var fullLockTracker = new AuthFailureTracker(perClientThreshold: 1, globalThreshold: 100_000, lockoutMs: 30_000, nowMs: () => now);
        for (int i = 0; i < AuthFailureTracker.MaxTrackedClients; i++)
        {
            Assert.True(fullLockTracker.RegisterFailure($"10.1.{i / 256}.{i % 256}").Locked);
        }
        AuthFailureResult overflow = fullLockTracker.RegisterFailure("10.99.99.99");
        Assert.True(overflow.Locked);
        Assert.Equal(AuthFailureTracker.TableFullBackoffMs, overflow.RetryAfterMs);
        Assert.True(fullLockTracker.IsLocked("10.1.0.0"));
        Assert.False(fullLockTracker.IsLocked("10.99.99.99"));
        Assert.Equal(AuthFailureTracker.MaxTrackedClients, fullLockTracker.TrackedClientCount);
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

        Assert.False(tracker.IsLocked("10.0.0.4"));
        AuthFailureResult fourthAttempt = tracker.RegisterFailure("10.0.0.4");
        Assert.True(fourthAttempt.Locked);
        Assert.Equal(AuthFailureTracker.GlobalThrottleMs, fourthAttempt.RetryAfterMs);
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
        string queueSrc = string.Join("\n", Directory.GetFiles(Path.Combine(godotRoot, "presentation"), "ImportStagingQueue*.cs").OrderBy(p => p, StringComparer.Ordinal).Select(File.ReadAllText));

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

        string serverSrc = string.Join("\n", Directory.GetFiles(presDir, "LanSaveUploadServer*.cs").OrderBy(p => p, StringComparer.Ordinal).Select(File.ReadAllText));
        Assert.Contains("MaxConcurrentClientsPerIp", serverSrc, StringComparison.Ordinal);
        Assert.Contains("TryAcquirePerIpSlot", serverSrc, StringComparison.Ordinal);
        Assert.Contains("_authFailures.RemainingLockoutMs(remoteIp)", serverSrc, StringComparison.Ordinal);
        Assert.Contains("DispatchFastReject", serverSrc, StringComparison.Ordinal);
        Assert.Contains("GetPullTempDirectory", serverSrc, StringComparison.Ordinal);
        Assert.DoesNotContain("\".pull_tmp\"", serverSrc, StringComparison.Ordinal);
        Assert.Contains("ImportStagingQueue.TryCheckDiskSpace", serverSrc, StringComparison.Ordinal);
        Assert.Contains("Environment.TickCount64", serverSrc, StringComparison.Ordinal);

        string stagingSrc = string.Join("\n", Directory.GetFiles(presDir, "ImportStagingQueue*.cs").OrderBy(p => p, StringComparer.Ordinal).Select(File.ReadAllText));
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
        string serverSrc = string.Join("\n", Directory.GetFiles(Path.Combine(godotRoot, "presentation"), "LanSaveUploadServer*.cs").OrderBy(p => p, StringComparer.Ordinal).Select(File.ReadAllText));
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

        string stagingSrc = string.Join("\n", Directory.GetFiles(Path.Combine(godotRoot, "presentation"), "ImportStagingQueue*.cs").OrderBy(p => p, StringComparer.Ordinal).Select(File.ReadAllText));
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

    [Fact]
    public void LanUploadThroughputWatchdog_RejectsSlowlorisTrickleAndAllowsHealthyUploads()
    {
        long now = 1_000;
        var watchdog = new LanUploadThroughputWatchdog(
            windowMs: 15_000,
            minBytesPerWindow: 64 * 1024,
            nowMs: () => now);

        // Sending 1 byte per second across 15 seconds must fail the minimum throughput check.
        for (int sec = 1; sec < 15; sec++)
        {
            now += 1_000;
            Assert.True(watchdog.RecordBytesAndCheck(1, out bool advanced));
            Assert.False(advanced);
        }
        now += 1_000;
        Assert.False(watchdog.RecordBytesAndCheck(1, out _));
        Assert.Throws<IOException>(() => watchdog.ThrowIfStalled(1));

        // Healthy upload delivering >= 64 KiB within the window advances cleanly.
        now = 10_000;
        var healthy = new LanUploadThroughputWatchdog(
            windowMs: 15_000,
            minBytesPerWindow: 64 * 1024,
            nowMs: () => now);
        Assert.True(healthy.RecordBytesAndCheck(64 * 1024, out bool earlyAdvance));
        Assert.False(earlyAdvance);
        now += 15_000;
        Assert.True(healthy.RecordBytesAndCheck(1, out bool windowAdvanced));
        Assert.True(windowAdvanced);
        // After advancing, the next window starts fresh at 0 bytes.
        now += 15_000;
        Assert.False(healthy.RecordBytesAndCheck(1024, out _));

        // Bounded body stream enforces the watchdog on reads.
        now = 20_000;
        var streamWatchdog = new LanUploadThroughputWatchdog(
            windowMs: 15_000,
            minBytesPerWindow: 64 * 1024,
            nowMs: () => now);
        using var inner = new MemoryStream(new byte[16]);
        using var bounded = new LanBoundedHttpBodyStream(
            inner,
            new ArraySegment<byte>(Array.Empty<byte>()),
            contentLength: 16,
            throughputWatchdog: streamWatchdog);
        byte[] buf = new byte[1];
        Assert.Equal(1, bounded.Read(buf, 0, 1));
        now += 15_001;
        Assert.Throws<IOException>(() => bounded.Read(buf, 0, 1));
    }

    [Fact]
    public void AuthFailureTracker_GlobalFailuresDecayAcrossSlidingWindow()
    {
        long now = 1_000;
        var tracker = new AuthFailureTracker(
            perClientThreshold: 10,
            globalThreshold: 5,
            lockoutMs: 10_000,
            nowMs: () => now,
            globalWindowMs: 10_000);

        // Spread 20 failures across distinct clients at 3s intervals (never >= 5 within any 10s window).
        for (int i = 0; i < 20; i++)
        {
            AuthFailureResult res = tracker.RegisterFailure($"10.0.1.{i}");
            Assert.False(res.Locked);
            Assert.True(res.GlobalFailures < 5);
            now += 3_000;
        }

        // Wait past the window; sporadic failures must decay completely to zero.
        now += 15_000;
        Assert.Equal(0, tracker.GlobalFailureCount);
        Assert.False(tracker.IsLocked("10.0.1.99"));

        // Burst of 5 failures within the same window still triggers global lockout.
        for (int i = 0; i < 4; i++)
        {
            Assert.False(tracker.RegisterFailure($"10.0.2.{i}").Locked);
        }
        AuthFailureResult burstLocked = tracker.RegisterFailure("10.0.2.4");
        Assert.True(burstLocked.Locked);
        Assert.Equal(AuthFailureTracker.GlobalThrottleMs, burstLocked.RetryAfterMs);
        Assert.False(tracker.IsLocked("10.0.2.99"));
    }

    [Theory]
    [InlineData("GET / HTTP/1.1\r\nHost: a\r\nHost: b")]
    [InlineData("POST /upload HTTP/1.1\r\nX-Upload-Token: 111111\r\nx-upload-token: 222222\r\nContent-Length: 0")]
    [InlineData("POST /upload HTTP/1.1\r\nX-Pairing-Pin: 111111\r\nX-Pairing-Pin: 222222\r\nContent-Length: 0")]
    [InlineData("POST /upload HTTP/1.1\r\nContent-Disposition: form-data; name=\"a\"\r\nContent-Disposition: form-data; name=\"b\"\r\nContent-Length: 0")]
    [InlineData("GET /?token=111111&token=222222 HTTP/1.1\r\nHost: 192.168.1.1")]
    [InlineData("GET /?token=&token=222222 HTTP/1.1\r\nHost: 192.168.1.1")]
    [InlineData("GET /?token&token=222222 HTTP/1.1\r\nHost: 192.168.1.1")]
    public void LanHttpRequestParser_RejectsDuplicateSensitiveHeadersAndMultipleTokenParams(string request)
    {
        Assert.False(LanHttpRequestParser.TryParseHeaders(
            request,
            out _,
            out _,
            out _,
            out _,
            out _));
    }

    [Fact]
    public void StagingSha256Cache_ReusesEntriesUntilSizeOrTimestampChangesAndBoundsCapacity()
    {
        var cache = new StagingSha256Cache(maxEntries: 2, ignoreCase: false);
        cache.Set("/tmp/batch1/a.sav", 100, 1000, "sha_a", "wolf_sav");

        Assert.True(cache.TryGet("/tmp/batch1/a.sav", 100, 1000, out string sha, out string magic));
        Assert.Equal("sha_a", sha);
        Assert.Equal("wolf_sav", magic);

        // Size change invalidates cache hit.
        Assert.False(cache.TryGet("/tmp/batch1/a.sav", 101, 1000, out _, out _));
        // Timestamp change invalidates cache hit.
        Assert.False(cache.TryGet("/tmp/batch1/a.sav", 100, 1001, out _, out _));

        // Directory prefix eviction removes entries inside the acknowledged batch directory.
        cache.Set("/tmp/batch2/b.sav", 200, 2000, "sha_b", "wolf_sav");
        cache.RemoveByDirectoryPrefix("/tmp/batch1");
        Assert.False(cache.TryGet("/tmp/batch1/a.sav", 100, 1000, out _, out _));
        Assert.True(cache.TryGet("/tmp/batch2/b.sav", 200, 2000, out _, out _));

        // Capacity cap evicts oldest entry.
        cache.Set("/tmp/batch3/c.sav", 300, 3000, "sha_c", "zip");
        cache.Set("/tmp/batch4/d.sav", 400, 4000, "sha_d", "zip");
        Assert.False(cache.TryGet("/tmp/batch2/b.sav", 200, 2000, out _, out _));
        Assert.True(cache.TryGet("/tmp/batch3/c.sav", 300, 3000, out _, out _));
        Assert.True(cache.TryGet("/tmp/batch4/d.sav", 400, 4000, out _, out _));
    }

    [Fact]
    public void Presentation_LanHardening_CoversThrottlingLifecycleSingleHandleAndPageControls()
    {
        string godotRoot = FindGodotRoot();
        string presDir = Path.Combine(godotRoot, "presentation");

        // Peer mods list is throttled behind _pullSlots with cancellation and cache budget.
        string serverSrc = string.Join("\n", Directory.GetFiles(presDir, "LanSaveUploadServer*.cs").OrderBy(p => p, StringComparer.Ordinal).Select(File.ReadAllText));
        int modsListIdx = serverSrc.IndexOf("private async Task HandlePeerModsListGetAsync(", StringComparison.Ordinal);
        int modsEvictIdx = serverSrc.IndexOf("private void EvictStaleModMetaCache(", StringComparison.Ordinal);
        Assert.True(modsListIdx > 0 && modsEvictIdx > modsListIdx);
        string modsListBody = serverSrc[modsListIdx..modsEvictIdx];
        Assert.Contains("_pullSlots.Wait(0)", modsListBody, StringComparison.Ordinal);
        Assert.Contains("_pullSlots.Release()", modsListBody, StringComparison.Ordinal);
        Assert.Contains("MaxModMetaCacheEntries", serverSrc, StringComparison.Ordinal);

        // Listener exit clears _listener/_cts via AcceptLoopAsync finally and StartServer/CheckIdleTimeout guard _disposed.
        int acceptIdx = serverSrc.IndexOf("private async Task AcceptLoopAsync(", StringComparison.Ordinal);
        int handleSafeIdx = serverSrc.IndexOf("private async Task HandleClientSafeAsync(", StringComparison.Ordinal);
        Assert.True(acceptIdx > 0 && handleSafeIdx > acceptIdx);
        string acceptBody = serverSrc[acceptIdx..handleSafeIdx];
        Assert.Contains("finally", acceptBody, StringComparison.Ordinal);
        Assert.Contains("DetachServerUnsafe()", acceptBody, StringComparison.Ordinal);
        Assert.Contains("Volatile.Read(ref _disposed) != 0", serverSrc, StringComparison.Ordinal);

        // Single RemainingLockoutMs check in HandleHttpRequestAsync.
        Assert.DoesNotContain("_authFailures.IsLocked(remoteIp)", serverSrc, StringComparison.Ordinal);

        // Download uses single open handle validation and LanHttpProtocol throws IOException on premature EOF.
        int dlIdx = serverSrc.IndexOf("private async Task HandlePeerModDownloadGetAsync(", StringComparison.Ordinal);
        int collectIdx = serverSrc.IndexOf("internal static List<string> CollectShareableModZipNames(", StringComparison.Ordinal);
        Assert.True(dlIdx > 0 && collectIdx > dlIdx);
        string dlBody = serverSrc[dlIdx..collectIdx];
        Assert.Contains("ValidateOpenModZipStream(modStream, ct)", dlBody, StringComparison.Ordinal);
        Assert.DoesNotContain("HasZipFileMagic(candidatePath)", dlBody, StringComparison.Ordinal);

        string httpSrc = File.ReadAllText(Path.Combine(presDir, "LanHttpProtocol.cs"));
        Assert.Contains("unexpected EOF while streaming download file", httpSrc, StringComparison.Ordinal);

        // Multipart reader rejects duplicate single-value headers and enforces throughput watchdog.
        string mpSrc = File.ReadAllText(Path.Combine(presDir, "LanMultipartReader.cs"));
        Assert.Contains("IsSingleValueHeader", mpSrc, StringComparison.Ordinal);
        Assert.Contains("LanUploadThroughputWatchdog", mpSrc, StringComparison.Ordinal);

        // Discovery backs off 50 ms on SocketException.
        string discoverySrc = File.ReadAllText(Path.Combine(presDir, "LanPeerDiscovery.cs"));
        Assert.Contains("await Task.Delay(50, ct)", discoverySrc, StringComparison.Ordinal);

        // Virtual NIC keywords include proxy/VPN adapters.
        string resolverSrc = File.ReadAllText(Path.Combine(presDir, "LanNetworkInterfaceResolver.cs"));
        foreach (string kw in new[] { "clash", "mihomo", "sing-box", "wireguard", "openvpn", "anyconnect" })
        {
            Assert.Contains($"\"{kw}\"", resolverSrc, StringComparison.Ordinal);
        }

        // Upload page sets XHR timeout, cancel button, clears selectedFiles on success, and scrubs URL query params.
        string pageSrc = File.ReadAllText(Path.Combine(presDir, "LanUploadPageTemplate.cs"));
        Assert.Contains("xhr.timeout = UPLOAD_TIMEOUT_MS;", pageSrc, StringComparison.Ordinal);
        Assert.Contains("cancelBtn", pageSrc, StringComparison.Ordinal);
        Assert.Contains("activeXhr.abort()", pageSrc, StringComparison.Ordinal);
        Assert.Contains("selectedFiles = [];", pageSrc, StringComparison.Ordinal);
        Assert.Contains("window.history.replaceState(null, \"\", \"/\")", pageSrc, StringComparison.Ordinal);

        // Only polling may reuse a digest. External intake and import must verify file contents.
        string stagingSrc = string.Join("\n", Directory.GetFiles(presDir, "ImportStagingQueue*.cs").OrderBy(p => p, StringComparer.Ordinal).Select(File.ReadAllText));
        Assert.Contains("public long StagedBytes;", stagingSrc, StringComparison.Ordinal);
        Assert.Contains("DeletingBatchIds", stagingSrc, StringComparison.Ordinal);
        string recoverySrc = File.ReadAllText(Path.Combine(presDir, "ImportStagingQueue.Recovery.cs"));
        string ingestSrc = File.ReadAllText(Path.Combine(presDir, "ImportStagingQueue.Ingest.cs"));
        Assert.DoesNotContain("FileSha256Cache.TryGet", ingestSrc, StringComparison.Ordinal);
        Assert.Contains("ComputeFileSha256", recoverySrc, StringComparison.Ordinal);
        Assert.Contains("bool allowCachedHash = false", recoverySrc, StringComparison.Ordinal);
        Assert.Contains("allowCachedHash: importBatchId == null", recoverySrc, StringComparison.Ordinal);
        Assert.DoesNotContain("allowCachedHash: true", ingestSrc, StringComparison.Ordinal);
    }

    [Fact]
    public void LanHttpRequestParser_ParsesValidRequestAndRejectsSmugglingOrMalformedHeaders()
    {
        bool ok = LanHttpRequestParser.TryParseHeaders(
            "POST /upload?token=abc%20123&mode=mod HTTP/1.1\r\n" +
            "Host: 192.168.1.5:18080\r\n" +
            "Content-Type: multipart/form-data; boundary=xyz\r\n" +
            "X-Custom: first\r\n" +
            "X-Custom: second\r\n" +
            "Content-Length: 42",
            out string method,
            out string path,
            out string queryToken,
            out string rawQuery,
            out Dictionary<string, string> headers);

        Assert.True(ok);
        Assert.Equal("POST", method);
        Assert.Equal("/upload", path);
        Assert.Equal("abc 123", queryToken);
        Assert.Equal("token=abc%20123&mode=mod", rawQuery);
        Assert.Equal("42", headers["Content-Length"]);
        Assert.Equal("second", headers["X-Custom"]);

        // Reject duplicate single-value headers and Transfer-Encoding + Content-Length coexistence.
        Assert.False(LanHttpRequestParser.TryParseHeaders(
            "POST /upload HTTP/1.1\r\nHost: 127.0.0.1\r\nContent-Length: 1\r\nContent-Length: 1",
            out _, out _, out _, out _, out _));
        Assert.False(LanHttpRequestParser.TryParseHeaders(
            "POST /upload HTTP/1.1\r\nHost: 127.0.0.1\r\nX-Upload-Token: a\r\nX-Upload-Token: b",
            out _, out _, out _, out _, out _));
        Assert.False(LanHttpRequestParser.TryParseHeaders(
            "POST /upload HTTP/1.1\r\nHost: 127.0.0.1\r\nTransfer-Encoding: chunked\r\nContent-Length: 0",
            out _, out _, out _, out _, out _));

        // Reject duplicate token query parameter, bad header name, missing colon, blank line, and excessive header lines.
        Assert.False(LanHttpRequestParser.TryParseHeaders(
            "GET /upload?token=a&token=b HTTP/1.1\r\nHost: 127.0.0.1",
            out _, out _, out _, out _, out _));
        Assert.False(LanHttpRequestParser.TryParseHeaders(
            "GET /upload HTTP/1.1\r\nBad Name: 1",
            out _, out _, out _, out _, out _));
        Assert.False(LanHttpRequestParser.TryParseHeaders(
            "GET /upload HTTP/1.1\r\nMissingColon",
            out _, out _, out _, out _, out _));
        Assert.False(LanHttpRequestParser.TryParseHeaders(
            "GET /upload HTTP/1.1\r\n\r\nHost: 127.0.0.1",
            out _, out _, out _, out _, out _));
        Assert.False(LanHttpRequestParser.TryParseHeaders(
            "GET",
            out _, out _, out _, out _, out _));

        var tooMany = new System.Text.StringBuilder("GET / HTTP/1.1");
        for (int i = 0; i < 65; i++)
        {
            tooMany.Append("\r\nX-H").Append(i).Append(": v");
        }
        Assert.False(LanHttpRequestParser.TryParseHeaders(
            tooMany.ToString(), out _, out _, out _, out _, out _));
    }

    [Fact]
    public void LanHttpRequestParser_QueryParamHelpersHandleEscapingAndDuplicates()
    {
        Assert.True(LanHttpRequestParser.TryExtractSingleQueryParam("", "token", out string empty));
        Assert.Equal("", empty);
        Assert.True(LanHttpRequestParser.TryExtractSingleQueryParam("a=1&token=hello+world%21", "token", out string decoded));
        Assert.Equal("hello world!", decoded);
        Assert.True(LanHttpRequestParser.TryExtractSingleQueryParam("a=1&token=%ZZ", "token", out string badPct));
        Assert.Equal("%ZZ", badPct);
        Assert.False(LanHttpRequestParser.TryExtractSingleQueryParam("token=a&token=b", "token", out string dup));
        Assert.Equal("", dup);

        Assert.Equal("val", LanHttpRequestParser.ExtractQueryParam("foo=%ZZ&bar=val", "bar"));
        Assert.Equal("", LanHttpRequestParser.ExtractQueryParam("foo=1", "missing"));
        Assert.Equal("", LanHttpRequestParser.ExtractQueryParam("", "missing"));
        Assert.Equal("%ZZ", LanHttpRequestParser.ExtractQueryParam("bar=%ZZ", "bar"));
    }

    [Fact]
    public void LanPeerModLeafName_RejectsTraversalAbsoluteDriveAndReservedNames()
    {
        Assert.True(LanPeerDiscoveryProtocol.IsSafePeerModLeafName("SampleColorMod.zip"));
        Assert.False(LanPeerDiscoveryProtocol.IsSafePeerModLeafName("../evil.zip"));
        Assert.False(LanPeerDiscoveryProtocol.IsSafePeerModLeafName("sub/mod.zip"));
        Assert.False(LanPeerDiscoveryProtocol.IsSafePeerModLeafName("sub\\mod.zip"));
        Assert.False(LanPeerDiscoveryProtocol.IsSafePeerModLeafName("/abs/mod.zip"));
        Assert.False(LanPeerDiscoveryProtocol.IsSafePeerModLeafName("C:mod.zip"));
        Assert.False(LanPeerDiscoveryProtocol.IsSafePeerModLeafName("CON.zip"));
        Assert.False(LanPeerDiscoveryProtocol.IsSafePeerModLeafName("NUL.zip"));
        Assert.False(LanPeerDiscoveryProtocol.IsSafePeerModLeafName("com1.zip"));
        Assert.False(LanPeerDiscoveryProtocol.IsSafePeerModLeafName("lpt9.extra.zip"));
        Assert.False(LanPeerDiscoveryProtocol.IsSafePeerModLeafName("bad..zip"));
        Assert.False(LanPeerDiscoveryProtocol.IsSafePeerModLeafName("trailing .zip"));
    }

    [Fact]
    public void LanResponseCommitState_AndUploadLimits_EnforceContracts()
    {
        var state = new LanResponseCommitState();
        Assert.False(state.IsCommitted);
        Assert.True(state.CanWriteErrorResponse);
        state.MarkCommitted();
        Assert.True(state.IsCommitted);
        Assert.False(state.CanWriteErrorResponse);

        Assert.Equal(128L * 1024L * 1024L, LanUploadLimits.GetMaxZipBytes(isModMode: false));
        Assert.Equal(512L * 1024L * 1024L, LanUploadLimits.GetMaxZipBytes(isModMode: true));
    }

    [Fact]
    public void LanUploadThroughputWatchdog_AdvancesWindowAndRejectsStalledStreams()
    {
        long clock = 1000;
        var watchdog = new LanUploadThroughputWatchdog(windowMs: 1000, minBytesPerWindow: 100, nowMs: () => clock);

        // Before the window elapses, even zero bytes is permitted.
        Assert.True(watchdog.RecordBytesAndCheck(40, out bool advanced));
        Assert.False(advanced);

        // Meeting minimum throughput across the window boundary advances and resets the counter.
        clock = 2000;
        Assert.True(watchdog.RecordBytesAndCheck(60, out advanced));
        Assert.True(advanced);

        // Next window with insufficient throughput stalls and throws.
        clock = 3000;
        Assert.Throws<IOException>(() => watchdog.ThrowIfStalled(10));
    }

    [Fact]
    public void StagingSha256Cache_EvictsLruAndRemovesOnlyMatchingDirectoryPrefix()
    {
        var cache = new StagingSha256Cache(maxEntries: 2, ignoreCase: true);
        string dirA = Path.Combine(Path.GetTempPath(), "lwsmf_cache_a");
        string dirA2 = dirA + "2";
        string k1 = Path.Combine(dirA, "one.zip");
        string k2 = Path.Combine(dirA2, "two.zip");
        string k3 = Path.Combine(dirA, "three.zip");

        cache.Set(k1, 10, 100, "sha1", "zip");
        cache.Set(k2, 20, 200, "sha2", "zip");
        // Touch k1 so k2 becomes the least-recently-used entry.
        Assert.True(cache.TryGet(k1.ToUpperInvariant(), 10, 100, out string sha, out string magic));
        Assert.Equal("sha1", sha);
        Assert.Equal("zip", magic);
        Assert.False(cache.TryGet(k1, 11, 100, out _, out _));

        // Adding k3 must evict k2, keeping k1.
        cache.Set(k3, 30, 300, "sha3", "zip");
        Assert.True(cache.TryGet(k1, 10, 100, out _, out _));
        Assert.False(cache.TryGet(k2, 20, 200, out _, out _));

        // Prefix removal on dirA must not remove entries under sibling dirA2.
        cache.Set(k2, 20, 200, "sha2", "zip");
        cache.RemoveByDirectoryPrefix(dirA);
        Assert.False(cache.TryGet(k1, 10, 100, out _, out _));
        Assert.False(cache.TryGet(k3, 30, 300, out _, out _));
        Assert.True(cache.TryGet(k2, 20, 200, out _, out _));

        cache.Clear();
        Assert.False(cache.TryGet(k2, 20, 200, out _, out _));
    }

    [Fact]
    public async Task LanBoundedHttpBodyStream_ReadsInitialAndInnerStreamAndEnforcesBounds()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new LanBoundedHttpBodyStream(Stream.Null, ArraySegment<byte>.Empty, -1));

        byte[] initial = System.Text.Encoding.ASCII.GetBytes("hello ");
        byte[] rest = System.Text.Encoding.ASCII.GetBytes("world!");
        using var inner = new MemoryStream(rest);
        using var bounded = new LanBoundedHttpBodyStream(
            inner,
            new ArraySegment<byte>(initial),
            contentLength: initial.Length + rest.Length,
            totalReadTimeout: TimeSpan.FromSeconds(5));

        Assert.True(bounded.CanRead);
        Assert.False(bounded.CanSeek);
        Assert.False(bounded.CanWrite);
        Assert.Throws<NotSupportedException>(() => bounded.Length);
        Assert.Throws<NotSupportedException>(() => bounded.Position);
        Assert.Throws<NotSupportedException>(() => bounded.Seek(0, SeekOrigin.Begin));
        Assert.Throws<NotSupportedException>(() => bounded.SetLength(0));
        Assert.Throws<NotSupportedException>(() => bounded.Write(initial, 0, 1));
        Assert.Throws<NotSupportedException>(() => bounded.Flush());

        byte[] outBuf = new byte[32];
        int total = 0;
        int n;
        while ((n = await bounded.ReadAsync(outBuf, total, 4, CancellationToken.None)) > 0)
        {
            total += n;
        }
        Assert.Equal("hello world!", System.Text.Encoding.ASCII.GetString(outBuf, 0, total));

        // Unexpected EOF before Content-Length must throw IOException.
        using var shortInner = new MemoryStream(new byte[] { 1, 2 });
        using var truncated = new LanBoundedHttpBodyStream(
            shortInner,
            ArraySegment<byte>.Empty,
            contentLength: 5,
            totalReadTimeout: TimeSpan.FromSeconds(5));
        byte[] small = new byte[5];
        int first = truncated.Read(small, 0, 5);
        Assert.Equal(2, first);
        Assert.Throws<IOException>(() => truncated.Read(small, 2, 3));

        // Exceeded throughput watchdog throws IOException on inner stream read.
        long clock = 0;
        var stalledWatchdog = new LanUploadThroughputWatchdog(windowMs: 10, minBytesPerWindow: 1000, nowMs: () => clock);
        clock = 100;
        using var dataInner = new MemoryStream(new byte[8]);
        using var watched = new LanBoundedHttpBodyStream(
            dataInner,
            ArraySegment<byte>.Empty,
            contentLength: 8,
            totalReadTimeout: TimeSpan.FromSeconds(5),
            throughputWatchdog: stalledWatchdog);
        Assert.Throws<IOException>(() => watched.Read(new byte[8], 0, 8));
    }

    [Fact]
    public void LanUploadThroughputWatchdog_BodyStreamAccountsBytesOnceAndTriggersActivityAcrossWindows()
    {
        // Single-layer accounting: reading N bytes through LanBoundedHttpBodyStream records exactly N bytes
        // (not 2N), and fails at minBytesPerWindow - 1 after the window expires.
        long clock = 1_000;
        int activityTouches = 0;
        const int windowMs = 15_000;
        const int minBytes = 64 * 1024;
        var watchdog = new LanUploadThroughputWatchdog(
            windowMs: windowMs,
            minBytesPerWindow: minBytes,
            nowMs: () => clock,
            onWindowAdvanced: () => activityTouches++);

        byte[] initialChunk = new byte[1024];
        byte[] innerPayload = new byte[minBytes - 1 - initialChunk.Length];
        using (var inner = new MemoryStream(innerPayload))
        using (var body = new LanBoundedHttpBodyStream(
            inner,
            new ArraySegment<byte>(initialChunk),
            contentLength: initialChunk.Length + innerPayload.Length,
            totalReadTimeout: TimeSpan.FromMinutes(10),
            throughputWatchdog: watchdog))
        {
            byte[] buf = new byte[4096];
            int total = 0;
            int read;
            while ((read = body.Read(buf, 0, buf.Length)) > 0)
            {
                total += read;
            }
            Assert.Equal(minBytes - 1, total);
            Assert.Equal(minBytes - 1, watchdog.TotalBytesRecorded);
            Assert.Equal(minBytes - 1, watchdog.BytesInCurrentWindow);
            Assert.Equal(0, activityTouches);
        }

        // Advancing past one window with minBytes - 1 recorded must stall (would pass if double-counted).
        clock += windowMs;
        Assert.False(watchdog.RecordBytesAndCheck(0, out _));
        Assert.Equal(0, activityTouches);

        // Slow-but-valid upload spanning 25 x 15 s = 375 s (> 300 s idle timeout) triggers TouchActivity
        // on every window advance and never gets killed prematurely.
        long longClock = 10_000;
        int longTouches = 0;
        var longWatchdog = new LanUploadThroughputWatchdog(
            windowMs: windowMs,
            minBytesPerWindow: minBytes,
            nowMs: () => longClock,
            onWindowAdvanced: () => longTouches++);
        const int windows = 25;
        byte[] largeBody = new byte[(windows + 1) * minBytes];
        using (var inner = new MemoryStream(largeBody))
        using (var body = new LanBoundedHttpBodyStream(
            inner,
            ArraySegment<byte>.Empty,
            contentLength: largeBody.Length,
            totalReadTimeout: TimeSpan.FromMinutes(10),
            throughputWatchdog: longWatchdog))
        {
            byte[] buf = new byte[minBytes];
            for (int w = 0; w < windows; w++)
            {
                Assert.Equal(minBytes, body.Read(buf, 0, minBytes));
                longClock += windowMs;
            }
            // One final read after the 25th window triggers the 25th window advance.
            Assert.Equal(minBytes, body.Read(buf, 0, minBytes));
        }
        Assert.Equal((long)(windows + 1) * minBytes, longWatchdog.TotalBytesRecorded);
        Assert.Equal(windows, longTouches);

        // Verify LanSaveUploadServer wires onWindowAdvanced: TouchActivity and does not double-wire MultipartStreamReader.
        string godotRoot = FindGodotRoot();
        string serverSrc = string.Join("\n", Directory.GetFiles(Path.Combine(godotRoot, "presentation"), "LanSaveUploadServer*.cs").OrderBy(p => p, StringComparer.Ordinal).Select(File.ReadAllText));
        Assert.Contains("onWindowAdvanced: TouchActivity", serverSrc, StringComparison.Ordinal);
        Assert.Contains("new MultipartStreamReader(bodyStream, boundary, touchActivity: null, throughputWatchdog: null)", serverSrc, StringComparison.Ordinal);
    }

    [Fact]
    public void BoundedDeflateReader_InflatesValidPayloadAndAbortsForgedBombsWithoutUnboundedAllocation()
    {
        static byte[] RawDeflate(byte[] raw)
        {
            using var ms = new MemoryStream();
            using (var ds = new DeflateStream(ms, CompressionLevel.SmallestSize, leaveOpen: true))
            {
                ds.Write(raw, 0, raw.Length);
            }
            return ms.ToArray();
        }

        byte[] sample = System.Text.Encoding.UTF8.GetBytes("{\"schema\":\"lwsmf.save\",\"slot\":1}");
        byte[] compressedSample = RawDeflate(sample);
        uint sampleCrc = BoundedDeflateReader.ComputeCrc32(sample);

        Assert.True(BoundedDeflateReader.TryInflateRawDeflate(
            compressedSample,
            maxOutputBytes: 1024,
            expectedOutputBytes: sample.Length,
            expectedCrc32: sampleCrc,
            out byte[] inflated,
            out string err));
        Assert.Equal("", err);
        Assert.Equal(sample, inflated);

        // CRC-32 mismatch must be rejected.
        Assert.False(BoundedDeflateReader.TryInflateRawDeflate(
            compressedSample,
            maxOutputBytes: 1024,
            expectedOutputBytes: sample.Length,
            expectedCrc32: sampleCrc ^ 1u,
            out _,
            out _));

        // Forged larger expected length must be rejected.
        Assert.False(BoundedDeflateReader.TryInflateRawDeflate(
            compressedSample,
            maxOutputBytes: 1024,
            expectedOutputBytes: sample.Length + 5,
            expectedCrc32: sampleCrc,
            out _,
            out _));

        // 48 MiB zero bomb compresses to ~48 KiB; forged expectedOutputBytes=128 or maxOutputBytes=1 MiB must abort immediately.
        byte[] bombRaw = new byte[48 * 1024 * 1024];
        byte[] bombDeflate = RawDeflate(bombRaw);
        Assert.True(bombDeflate.Length < 256 * 1024);

        Assert.False(BoundedDeflateReader.TryInflateRawDeflate(
            bombDeflate,
            maxOutputBytes: 32 * 1024 * 1024,
            expectedOutputBytes: 128,
            expectedCrc32: -1,
            out byte[] forgedOut,
            out string forgedErr));
        Assert.Empty(forgedOut);
        Assert.NotEmpty(forgedErr);

        Assert.False(BoundedDeflateReader.TryInflateRawDeflate(
            bombDeflate,
            maxOutputBytes: 1024 * 1024,
            expectedOutputBytes: -1,
            expectedCrc32: -1,
            out byte[] cappedOut,
            out string cappedErr));
        Assert.Empty(cappedOut);
        Assert.NotEmpty(cappedErr);

        // Corrupt deflate stream must fail cleanly without throwing.
        Assert.False(BoundedDeflateReader.TryInflateRawDeflate(
            new byte[] { 0xFF, 0xFF, 0xFF, 0xFF },
            maxOutputBytes: 1024,
            expectedOutputBytes: -1,
            expectedCrc32: -1,
            out _,
            out _));
    }
}
