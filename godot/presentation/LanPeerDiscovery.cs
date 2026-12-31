using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Godot;
using Lwsmf.Core;

namespace Lwsmf.Presentation;

/// <summary>
/// On-demand LocalSend-style UDP LAN peer discovery on port 48721.
/// Uses subnet-directed broadcast + unicast replies on desktop/Android, and a paced
/// /24 unicast probe wave on iOS so sideloaded builds work on iOS 15+ without requiring
/// the restricted com.apple.developer.networking.multicast entitlement.
/// </summary>
[GlobalClass]
public partial class LanPeerDiscovery : RefCounted
{
    private const int BroadcastIntervalMs = 1500;
    private const int IosWaveIntervalMs = 4500;
    private const int IosProbeBatchSize = 32;
    private const int IosProbeBatchDelayMs = 25;
    private const long ReplyRateLimitMs = 500;
    private const long RateWindowMs = 1000;
    private const int MaxInboundPacketsPerSecond = 120;
    private const int MaxGlobalRepliesPerSecond = 20;

    private readonly object _gate = new();
    private readonly object _rateGate = new();
    private readonly ConcurrentDictionary<string, long> _lastReplyTicksMsByIp = new(StringComparer.Ordinal);

    private long _inboundWindowStartTickMs;
    private int _inboundWindowCount;
    private long _globalReplyWindowStartTickMs;
    private int _globalReplyWindowCount;
    private bool _allowLoopbackForTesting;

    private UdpClient? _udp;
    private CancellationTokenSource? _cts;
    private Task? _receiveTask;
    private Task? _announceTask;
    private Task? _scanTask;
    private LanPeerRegistry? _registry;

    private string _selfDeviceId = "";
    private string _selfDeviceName = "";
    private string _platform = "desktop";
    private string _appVersion = "";
    private string _externalLanIpsJson = "";
    private int _httpPort;
    private int _saveCount;
    private int _modCount;
    private int _targetUdpPort = LanPeerDiscoveryProtocol.DiscoveryPort;
    private int _boundUdpPort;

    public string LastError { get; private set; } = "";

    public bool AllowLoopbackForTesting
    {
        get
        {
            lock (_gate)
            {
                return _allowLoopbackForTesting;
            }
        }
        set
        {
            SetAllowLoopbackForTesting(value);
        }
    }

    public void SetAllowLoopbackForTesting(bool enabled)
    {
        lock (_gate)
        {
            _allowLoopbackForTesting = enabled;
            if (_registry != null)
            {
                _registry.AllowLoopbackForTesting = enabled;
            }
        }
    }

    public bool MarkPeerVerified(string ip, string deviceId = "")
    {
        LanPeerRegistry? reg;
        lock (_gate)
        {
            reg = _registry;
        }
        return reg != null && reg.MarkVerified(ip, deviceId);
    }

    public void SetModCount(int modCount)
    {
        lock (_gate)
        {
            _modCount = Math.Max(0, modCount);
        }
    }

    public bool Start(
        int httpPort,
        int saveCount,
        string deviceName = "",
        string platform = "",
        string appVersion = "",
        string externalLanIpsJson = "",
        int udpPort = LanPeerDiscoveryProtocol.DiscoveryPort)
    {
        LastError = "";
        if (httpPort < 1 || httpPort > 65535)
        {
            LastError = "invalid httpPort";
            return false;
        }

        Stop();
        lock (_gate)
        {
            _selfDeviceId = LanPeerDiscoveryProtocol.GenerateEphemeralDeviceId();
            _platform = LanPeerDiscoveryProtocol.NormalizePlatform(
                string.IsNullOrWhiteSpace(platform) ? DetectDefaultPlatform() : platform);
            string cleanName = LanPeerDiscoveryProtocol.SanitizeLabel(deviceName, LanPeerDiscoveryProtocol.MaxDeviceNameLength);
            _selfDeviceName = string.IsNullOrEmpty(cleanName)
                ? LanPeerDiscoveryProtocol.BuildDefaultDeviceName(_platform, _selfDeviceId)
                : cleanName;
            _appVersion = LanPeerDiscoveryProtocol.SanitizeLabel(appVersion, LanPeerDiscoveryProtocol.MaxVersionLength);
            _externalLanIpsJson = externalLanIpsJson ?? "";
            _httpPort = httpPort;
            _saveCount = Math.Max(0, saveCount);
            _targetUdpPort = udpPort is >= 1 and <= 65535 ? udpPort : LanPeerDiscoveryProtocol.DiscoveryPort;

            if (!TryCreateBoundUdpClient(_targetUdpPort, _allowLoopbackForTesting, _externalLanIpsJson, out UdpClient? client, out int actualPort, out string bindErr)
                || client == null)
            {
                LastError = bindErr;
                return false;
            }

            _udp = client;
            _boundUdpPort = actualPort;
            _registry = new LanPeerRegistry(_selfDeviceId)
            {
                AllowLoopbackForTesting = _allowLoopbackForTesting,
            };
            _lastReplyTicksMsByIp.Clear();
            ResetRateLimitWindows();

            var cts = new CancellationTokenSource();
            _cts = cts;
            _receiveTask = Task.Run(() => ReceiveLoopAsync(client, cts.Token));
            _announceTask = Task.Run(() => AnnounceLoopAsync(client, cts.Token));
            return true;
        }
    }

    public void Stop()
    {
        CancellationTokenSource? cts;
        UdpClient? udp;
        Task? recv;
        Task? announce;
        Task? scan;
        lock (_gate)
        {
            cts = _cts;
            udp = _udp;
            recv = _receiveTask;
            announce = _announceTask;
            scan = _scanTask;

            _cts = null;
            _udp = null;
            _receiveTask = null;
            _announceTask = null;
            _scanTask = null;
            _boundUdpPort = 0;
            _registry?.Clear();
            _registry = null;
            _lastReplyTicksMsByIp.Clear();
            ResetRateLimitWindows();
        }

        if (cts != null)
        {
            try { cts.Cancel(); } catch { }
        }
        if (udp != null)
        {
            try { udp.Close(); } catch { }
            try { udp.Dispose(); } catch { }
        }
        ScheduleDrainAndDispose(cts, recv, announce, scan);
    }

    public bool IsRunning()
    {
        lock (_gate)
        {
            return _udp != null && _cts != null && !_cts.IsCancellationRequested;
        }
    }

    public int GetBoundUdpPort()
    {
        lock (_gate)
        {
            return _boundUdpPort;
        }
    }

    public string GetSelfDeviceId()
    {
        lock (_gate)
        {
            return _selfDeviceId;
        }
    }

    public string GetSelfDeviceName()
    {
        lock (_gate)
        {
            return _selfDeviceName;
        }
    }

    public void TriggerScanNow()
    {
        lock (_gate)
        {
            if (_udp == null || _cts == null || _cts.IsCancellationRequested)
                return;
            if (_scanTask != null && !_scanTask.IsCompleted)
                return;
            UdpClient client = _udp;
            CancellationToken ct = _cts.Token;
            Task? scanTask = null;
            scanTask = Task.Run(async () =>
            {
                try
                {
                    await SendDiscoveryWaveAsync(client, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
                {
                }
                finally
                {
                    lock (_gate)
                    {
                        if (ReferenceEquals(_scanTask, scanTask))
                            _scanTask = null;
                    }
                }
            }, CancellationToken.None);
            _scanTask = scanTask;
        }
    }

    private static void ScheduleDrainAndDispose(CancellationTokenSource? cts, params Task?[] tasks)
    {
        var toWait = new List<Task>(tasks.Length);
        foreach (Task? t in tasks)
        {
            if (t != null)
                toWait.Add(t);
        }

        if (toWait.Count == 0)
        {
            try { cts?.Dispose(); } catch { }
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.WhenAll(toWait).ConfigureAwait(false);
            }
            catch
            {
            }
            finally
            {
                try { cts?.Dispose(); } catch { }
            }
        }, CancellationToken.None);
    }

    public bool SendUnicastProbe(string ip, int udpPort = LanPeerDiscoveryProtocol.DiscoveryPort)
    {
        int port;
        UdpClient? client;
        byte[] payload;
        bool allowLoopback;
        lock (_gate)
        {
            if (_udp == null || _cts == null || _cts.IsCancellationRequested)
                return false;
            port = udpPort is >= 1 and <= 65535 ? udpPort : _targetUdpPort;
            client = _udp;
            allowLoopback = _allowLoopbackForTesting;
            if (!LanPeerDiscoveryProtocol.TryParseRfc1918Ipv4(ip, out _, out _, allowLoopback))
                return false;
            if (!TryBuildBeaconUnsafe(LanPeerDiscoveryProtocol.KindProbe, out payload))
                return false;
        }

        if (!LanPeerDiscoveryProtocol.TryParseRfc1918Ipv4(ip, out IPAddress addr, out _, allowLoopback))
            return false;

        try
        {
            client.Send(payload, payload.Length, new IPEndPoint(addr, port));
            return true;
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        {
            return false;
        }
    }

    public Godot.Collections.Array GetPeers()
    {
        var arr = new Godot.Collections.Array();
        LanPeerRegistry? reg;
        lock (_gate)
        {
            reg = _registry;
        }
        if (reg == null)
            return arr;

        long nowMs = System.Environment.TickCount64;
        List<LanPeerEntry> active = reg.GetActivePeers(nowMs);
        foreach (LanPeerEntry peer in active)
        {
            arr.Add(new Godot.Collections.Dictionary
            {
                ["device_id"] = peer.DeviceId,
                ["device_name"] = peer.DeviceName,
                ["platform"] = peer.Platform,
                ["ip"] = peer.Ip,
                ["http_port"] = peer.HttpPort,
                ["save_count"] = peer.SaveCount,
                ["mod_count"] = peer.ModCount,
                ["version"] = peer.Version,
            });
        }
        return arr;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            Stop();
        base.Dispose(disposing);
    }

    private static bool TryCreateBoundUdpClient(int preferredPort, bool allowLoopbackForTesting, string externalLanIpsJson, out UdpClient? client, out int boundPort, out string error)
    {
        client = null;
        boundPort = 0;
        error = "";
        IPAddress bindAddr = allowLoopbackForTesting
            ? IPAddress.Loopback
            : LanSaveUploadServer.ResolvePreferredPrivateBindAddress(externalLanIpsJson);

        foreach (int candidatePort in new[] { preferredPort, 0 })
        {
            UdpClient? udp = null;
            try
            {
                udp = new UdpClient(AddressFamily.InterNetwork);
                udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                try { udp.ExclusiveAddressUse = false; }
                catch (SocketException) { }
                catch (PlatformNotSupportedException) { }
                udp.EnableBroadcast = true;
                udp.Client.Bind(new IPEndPoint(bindAddr, candidatePort));
                boundPort = ((IPEndPoint)udp.Client.LocalEndPoint!).Port;
                client = udp;
                return true;
            }
            catch (SocketException ex)
            {
                error = ex.Message;
                try { udp?.Dispose(); } catch { }
            }
            catch (Exception ex) when (ex is PlatformNotSupportedException or ObjectDisposedException)
            {
                error = ex.Message;
                try { udp?.Dispose(); } catch { }
            }
        }

        return false;
    }

    private bool TryBuildBeaconUnsafe(string kind, out byte[] payload)
    {
        var dto = new LanPeerBeaconDto
        {
            Proto = LanPeerDiscoveryProtocol.ProtocolName,
            Kind = kind,
            DeviceId = _selfDeviceId,
            DeviceName = _selfDeviceName,
            Platform = _platform,
            HttpPort = _httpPort,
            SaveCount = _saveCount,
            ModCount = _modCount,
            Version = _appVersion,
        };
        return LanPeerDiscoveryProtocol.TryEncodeBeacon(dto, out payload);
    }

    private async Task ReceiveLoopAsync(UdpClient client, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            UdpReceiveResult received;
            try
            {
                received = await client.ReceiveAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException)
            {
                if (ct.IsCancellationRequested)
                    break;
                try
                {
                    await Task.Delay(50, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                continue;
            }

            long nowMs = System.Environment.TickCount64;
            if (!TryConsumeGlobalInboundBudget(nowMs))
                continue;

            IPAddress senderAddr = received.RemoteEndPoint.Address;
            if (senderAddr.IsIPv4MappedToIPv6)
                senderAddr = senderAddr.MapToIPv4();

            bool allowLoopback;
            LanPeerRegistry? reg;
            lock (_gate)
            {
                allowLoopback = _allowLoopbackForTesting;
                reg = _registry;
            }
            if (!LanPeerDiscoveryProtocol.IsRfc1918Ipv4(senderAddr, allowLoopback))
                continue;

            if (!LanPeerDiscoveryProtocol.TryDecodeBeacon(received.Buffer, out LanPeerBeaconDto? beacon) || beacon == null)
                continue;

            string senderIp = senderAddr.ToString();
            byte[]? replyPayload = null;
            lock (_gate)
            {
                reg = _registry;
                if (!string.Equals(beacon.DeviceId, _selfDeviceId, StringComparison.Ordinal)
                    && (beacon.Kind == LanPeerDiscoveryProtocol.KindProbe || beacon.Kind == LanPeerDiscoveryProtocol.KindAnnounce)
                    && _httpPort > 0)
                {
                    if (TryBuildBeaconUnsafe(LanPeerDiscoveryProtocol.KindReply, out byte[] encoded))
                        replyPayload = encoded;
                }
            }

            if (reg != null)
                reg.Upsert(beacon, senderIp, nowMs);

            if (replyPayload != null && ShouldSendReply(senderIp, nowMs))
            {
                try
                {
                    await client.SendAsync(replyPayload, received.RemoteEndPoint, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is SocketException or ObjectDisposedException or OperationCanceledException)
                {
                }
            }
        }
    }

    private void ResetRateLimitWindows()
    {
        lock (_rateGate)
        {
            _inboundWindowStartTickMs = 0;
            _inboundWindowCount = 0;
            _globalReplyWindowStartTickMs = 0;
            _globalReplyWindowCount = 0;
        }
    }

    internal bool TryConsumeGlobalInboundBudget(long nowMs)
    {
        lock (_rateGate)
        {
            if (_inboundWindowStartTickMs == 0 || nowMs - _inboundWindowStartTickMs >= RateWindowMs)
            {
                _inboundWindowStartTickMs = nowMs;
                _inboundWindowCount = 1;
                return true;
            }
            if (_inboundWindowCount >= MaxInboundPacketsPerSecond)
            {
                return false;
            }
            _inboundWindowCount++;
            return true;
        }
    }

    internal bool TryConsumeGlobalReplyBudget(long nowMs)
    {
        lock (_rateGate)
        {
            if (_globalReplyWindowStartTickMs == 0 || nowMs - _globalReplyWindowStartTickMs >= RateWindowMs)
            {
                _globalReplyWindowStartTickMs = nowMs;
                _globalReplyWindowCount = 1;
                return true;
            }
            if (_globalReplyWindowCount >= MaxGlobalRepliesPerSecond)
            {
                return false;
            }
            _globalReplyWindowCount++;
            return true;
        }
    }

    private bool ShouldSendReply(string senderIp, long nowMs)
    {
        if (_lastReplyTicksMsByIp.TryGetValue(senderIp, out long prev) && nowMs - prev < ReplyRateLimitMs)
            return false;
        if (!TryConsumeGlobalReplyBudget(nowMs))
            return false;
        _lastReplyTicksMsByIp[senderIp] = nowMs;
        while (_lastReplyTicksMsByIp.Count > 128)
        {
            string? oldestKey = null;
            long oldestTs = long.MaxValue;
            foreach (KeyValuePair<string, long> kv in _lastReplyTicksMsByIp)
            {
                if (kv.Value < oldestTs)
                {
                    oldestTs = kv.Value;
                    oldestKey = kv.Key;
                }
            }
            if (oldestKey == null || !_lastReplyTicksMsByIp.TryRemove(oldestKey, out _))
                break;
        }
        return true;
    }

    private async Task AnnounceLoopAsync(UdpClient client, CancellationToken ct)
    {
        bool isIos = OperatingSystem.IsIOS();
        int delayMs = isIos ? IosWaveIntervalMs : BroadcastIntervalMs;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await SendDiscoveryWaveAsync(client, ct).ConfigureAwait(false);
                await Task.Delay(delayMs, ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
        }
    }

    private async Task SendDiscoveryWaveAsync(UdpClient client, CancellationToken ct)
    {
        string extJson;
        int targetPort;
        byte[] announceBytes;
        byte[] probeBytes;
        lock (_gate)
        {
            if (_cts == null || _cts.IsCancellationRequested)
                return;
            extJson = _externalLanIpsJson;
            targetPort = _targetUdpPort;
            if (!TryBuildBeaconUnsafe(LanPeerDiscoveryProtocol.KindAnnounce, out announceBytes))
                return;
            if (!TryBuildBeaconUnsafe(LanPeerDiscoveryProtocol.KindProbe, out probeBytes))
                return;
        }

        List<(IPAddress LocalIp, IPAddress BroadcastIp)> targets = LanSaveUploadServer.GetActiveSubnetBroadcastTargets(extJson);

        if (OperatingSystem.IsIOS())
        {
            // Sideloaded iOS 15+ builds lack the multicast entitlement; send a paced /24 unicast probe wave
            // so desktop/Android/iOS peers on the same Wi-Fi reply directly via unicast.
            foreach ((IPAddress localIp, _) in targets)
            {
                if (ct.IsCancellationRequested)
                    break;
                byte[] ipBytes = localIp.GetAddressBytes();
                if (ipBytes.Length != 4)
                    continue;
                int sentInBatch = 0;
                for (int host = 1; host <= 254; host++)
                {
                    if (ct.IsCancellationRequested)
                        break;
                    if (host == ipBytes[3])
                        continue;
                    var dest = new IPEndPoint(new IPAddress([ipBytes[0], ipBytes[1], ipBytes[2], (byte)host]), targetPort);
                    try
                    {
                        await client.SendAsync(probeBytes, dest, ct).ConfigureAwait(false);
                    }
                    catch (SocketException)
                    {
                    }
                    catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
                    {
                        return;
                    }
                    sentInBatch++;
                    if (sentInBatch >= IosProbeBatchSize)
                    {
                        sentInBatch = 0;
                        try { await Task.Delay(IosProbeBatchDelayMs, ct).ConfigureAwait(false); }
                        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException) { return; }
                    }
                }
            }
            return;
        }

        var broadcastIps = new HashSet<string>(StringComparer.Ordinal);
        foreach ((_, IPAddress bcastIp) in targets)
        {
            if (ct.IsCancellationRequested)
                break;
            if (broadcastIps.Add(bcastIp.ToString()))
            {
                try
                {
                    await client.SendAsync(announceBytes, new IPEndPoint(bcastIp, targetPort), ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is SocketException or ObjectDisposedException or OperationCanceledException)
                {
                }
            }
        }

        if (!ct.IsCancellationRequested)
        {
            try
            {
                await client.SendAsync(announceBytes, new IPEndPoint(IPAddress.Broadcast, targetPort), ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException or OperationCanceledException)
            {
            }
        }
    }

    private static string DetectDefaultPlatform()
    {
        if (OperatingSystem.IsIOS()) return "ios";
        if (OperatingSystem.IsAndroid()) return "android";
        if (OperatingSystem.IsWindows()) return "windows";
        if (OperatingSystem.IsMacOS()) return "macos";
        if (OperatingSystem.IsLinux()) return "linux";
        return "desktop";
    }
}
