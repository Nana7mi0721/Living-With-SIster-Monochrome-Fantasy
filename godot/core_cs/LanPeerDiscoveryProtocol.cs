using System;
using System.Collections.Generic;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;

namespace Lwsmf.Core;

/// <summary>
/// AOT-safe UDP discovery beacon exchanged on port 48721.
/// Strictly omits pairing tokens, host paths, and OS usernames.
/// </summary>
public sealed class LanPeerBeaconDto
{
    [JsonPropertyName("proto")]
    public string Proto { get; set; } = LanPeerDiscoveryProtocol.ProtocolName;

    [JsonPropertyName("kind")]
    public string Kind { get; set; } = LanPeerDiscoveryProtocol.KindAnnounce;

    [JsonPropertyName("device_id")]
    public string DeviceId { get; set; } = "";

    [JsonPropertyName("device_name")]
    public string DeviceName { get; set; } = "";

    [JsonPropertyName("platform")]
    public string Platform { get; set; } = "";

    [JsonPropertyName("http_port")]
    public int HttpPort { get; set; }

    [JsonPropertyName("save_count")]
    public int SaveCount { get; set; }

    [JsonPropertyName("ver")]
    public string Version { get; set; } = "";
}

/// <summary>
/// AOT-safe metadata payload returned by authenticated GET /api/meta.
/// </summary>
public sealed class LanPeerMetaDto
{
    [JsonPropertyName("ok")]
    public bool Ok { get; set; }

    [JsonPropertyName("device_name")]
    public string DeviceName { get; set; } = "";

    [JsonPropertyName("platform")]
    public string Platform { get; set; } = "";

    [JsonPropertyName("save_count")]
    public int SaveCount { get; set; }

    [JsonPropertyName("files")]
    public List<string> Files { get; set; } = new();

    [JsonPropertyName("ver")]
    public string Version { get; set; } = "";
}

public sealed class LanPeerEntry
{
    public string DeviceId { get; init; } = "";
    public string DeviceName { get; init; } = "";
    public string Platform { get; init; } = "";
    public string Ip { get; init; } = "";
    public int HttpPort { get; init; }
    public int SaveCount { get; init; }
    public string Version { get; init; } = "";
    public long LastSeenUtcMs { get; init; }
}

/// <summary>
/// Pure protocol encoder/decoder and sanitizer for LocalSend-style LAN peer discovery.
/// </summary>
public static class LanPeerDiscoveryProtocol
{
    public const int DiscoveryPort = 48721;
    public const string ProtocolName = "lwsmf-lan-v1";
    public const string KindAnnounce = "announce";
    public const string KindProbe = "probe";
    public const string KindReply = "reply";
    public const long DefaultPeerTtlMs = 6_000;
    public const int DefaultMaxPeers = 32;
    public const int MaxPacketBytes = 1024;
    public const int MaxDeviceIdLength = 32;
    public const int MaxDeviceNameLength = 48;
    public const int MaxPlatformLength = 16;
    public const int MaxVersionLength = 24;

    public static string GenerateEphemeralDeviceId()
    {
        Span<byte> raw = stackalloc byte[6];
        RandomNumberGenerator.Fill(raw);
        return Convert.ToHexString(raw).ToLowerInvariant();
    }

    public static string NormalizePlatform(string? rawPlatform)
    {
        string p = (rawPlatform ?? "").Trim().ToLowerInvariant();
        return p switch
        {
            "windows" or "win" or "win32" or "win64" => "windows",
            "android" => "android",
            "ios" or "iphone" or "ipad" => "ios",
            "macos" or "osx" or "darwin" => "macos",
            "linux" => "linux",
            _ => "desktop",
        };
    }

    public static string BuildDefaultDeviceName(string? rawPlatform, string? deviceId)
    {
        string platform = NormalizePlatform(rawPlatform);
        string prefix = platform switch
        {
            "windows" => "Windows 设备",
            "android" => "Android 设备",
            "ios" => "iPhone / iPad",
            "macos" => "macOS 设备",
            "linux" => "Linux 设备",
            _ => "LWSMF 设备",
        };
        string tag = SanitizeAsciiId(deviceId, 4);
        return tag.Length > 0 ? $"{prefix} #{tag}" : prefix;
    }

    public static string SanitizeLabel(string? raw, int maxLen)
    {
        if (string.IsNullOrWhiteSpace(raw) || maxLen <= 0)
            return "";
        var sb = new StringBuilder(Math.Min(raw.Length, maxLen));
        foreach (char c in raw.Trim())
        {
            if (char.IsControl(c))
                continue;
            sb.Append(c);
            if (sb.Length >= maxLen)
                break;
        }
        return sb.ToString().Trim();
    }

    public static string SanitizeAsciiId(string? raw, int maxLen)
    {
        if (string.IsNullOrWhiteSpace(raw) || maxLen <= 0)
            return "";
        var sb = new StringBuilder(Math.Min(raw.Length, maxLen));
        foreach (char c in raw.Trim())
        {
            if ((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '-' || c == '_')
            {
                sb.Append(char.ToLowerInvariant(c));
                if (sb.Length >= maxLen)
                    break;
            }
        }
        return sb.ToString();
    }

    public static bool TryEncodeBeacon(LanPeerBeaconDto beacon, out byte[] payload)
    {
        payload = Array.Empty<byte>();
        if (beacon == null)
            return false;
        string kind = (beacon.Kind ?? "").Trim().ToLowerInvariant();
        if (kind is not (KindAnnounce or KindProbe or KindReply))
            return false;
        string deviceId = SanitizeAsciiId(beacon.DeviceId, MaxDeviceIdLength);
        if (deviceId.Length == 0 || beacon.HttpPort < 1 || beacon.HttpPort > 65535)
            return false;

        string platform = NormalizePlatform(beacon.Platform);
        string name = SanitizeLabel(beacon.DeviceName, MaxDeviceNameLength);
        if (name.Length == 0)
            name = BuildDefaultDeviceName(platform, deviceId);

        var clean = new LanPeerBeaconDto
        {
            Proto = ProtocolName,
            Kind = kind,
            DeviceId = deviceId,
            DeviceName = name,
            Platform = platform,
            HttpPort = beacon.HttpPort,
            SaveCount = Math.Max(0, beacon.SaveCount),
            Version = SanitizeLabel(beacon.Version, MaxVersionLength),
        };
        byte[] encoded = JsonSerializer.SerializeToUtf8Bytes(clean, LwsmfJsonContext.Default.LanPeerBeaconDto);
        if (encoded.Length == 0 || encoded.Length > MaxPacketBytes)
            return false;
        payload = encoded;
        return true;
    }

    public static bool TryDecodeBeacon(ReadOnlySpan<byte> payload, out LanPeerBeaconDto? beacon)
    {
        beacon = null;
        if (payload.IsEmpty || payload.Length > MaxPacketBytes)
            return false;
        try
        {
            LanPeerBeaconDto? raw = JsonSerializer.Deserialize(payload, LwsmfJsonContext.Default.LanPeerBeaconDto);
            if (raw == null)
                return false;
            if (!string.Equals(raw.Proto, ProtocolName, StringComparison.Ordinal))
                return false;
            string kind = (raw.Kind ?? "").Trim().ToLowerInvariant();
            if (kind is not (KindAnnounce or KindProbe or KindReply))
                return false;
            string deviceId = SanitizeAsciiId(raw.DeviceId, MaxDeviceIdLength);
            if (deviceId.Length == 0)
                return false;
            if (raw.HttpPort < 1 || raw.HttpPort > 65535)
                return false;
            if (raw.SaveCount < 0)
                return false;

            string platform = NormalizePlatform(raw.Platform);
            string name = SanitizeLabel(raw.DeviceName, MaxDeviceNameLength);
            if (name.Length == 0)
                name = BuildDefaultDeviceName(platform, deviceId);

            beacon = new LanPeerBeaconDto
            {
                Proto = ProtocolName,
                Kind = kind,
                DeviceId = deviceId,
                DeviceName = name,
                Platform = platform,
                HttpPort = raw.HttpPort,
                SaveCount = raw.SaveCount,
                Version = SanitizeLabel(raw.Version, MaxVersionLength),
            };
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
        catch (NotSupportedException)
        {
            return false;
        }
    }
}

/// <summary>
/// Thread-safe bounded registry of recently discovered LAN peers with deterministic TTL expiry.
/// </summary>
public sealed class LanPeerRegistry
{
    public const int DefaultMaxPeersPerIp = 4;

    private readonly object _gate = new();
    private readonly Dictionary<(string Ip, string DeviceId), LanPeerEntry> _peers = new();
    private readonly string _selfDeviceId;
    private readonly long _ttlMs;
    private readonly int _maxPeers;
    private readonly int _maxPeersPerIp;

    public LanPeerRegistry(
        string selfDeviceId,
        long ttlMs = LanPeerDiscoveryProtocol.DefaultPeerTtlMs,
        int maxPeers = LanPeerDiscoveryProtocol.DefaultMaxPeers,
        int maxPeersPerIp = DefaultMaxPeersPerIp)
    {
        _selfDeviceId = LanPeerDiscoveryProtocol.SanitizeAsciiId(selfDeviceId, LanPeerDiscoveryProtocol.MaxDeviceIdLength);
        _ttlMs = Math.Max(1000, ttlMs);
        _maxPeers = Math.Max(1, maxPeers);
        _maxPeersPerIp = Math.Max(1, maxPeersPerIp);
    }

    public bool Upsert(LanPeerBeaconDto beacon, string senderIp, long nowUtcMs)
    {
        if (beacon == null || string.IsNullOrWhiteSpace(senderIp))
            return false;
        string deviceId = LanPeerDiscoveryProtocol.SanitizeAsciiId(beacon.DeviceId, LanPeerDiscoveryProtocol.MaxDeviceIdLength);
        if (deviceId.Length == 0 || string.Equals(deviceId, _selfDeviceId, StringComparison.Ordinal))
            return false;
        if (beacon.HttpPort < 1 || beacon.HttpPort > 65535)
            return false;
        if (!IPAddress.TryParse(senderIp.Trim(), out IPAddress? parsedIp))
            return false;
        if (parsedIp.IsIPv4MappedToIPv6)
            parsedIp = parsedIp.MapToIPv4();
        string normIp = parsedIp.ToString();

        var entry = new LanPeerEntry
        {
            DeviceId = deviceId,
            DeviceName = string.IsNullOrWhiteSpace(beacon.DeviceName)
                ? LanPeerDiscoveryProtocol.BuildDefaultDeviceName(beacon.Platform, deviceId)
                : LanPeerDiscoveryProtocol.SanitizeLabel(beacon.DeviceName, LanPeerDiscoveryProtocol.MaxDeviceNameLength),
            Platform = LanPeerDiscoveryProtocol.NormalizePlatform(beacon.Platform),
            Ip = normIp,
            HttpPort = beacon.HttpPort,
            SaveCount = Math.Max(0, beacon.SaveCount),
            Version = LanPeerDiscoveryProtocol.SanitizeLabel(beacon.Version, LanPeerDiscoveryProtocol.MaxVersionLength),
            LastSeenUtcMs = nowUtcMs,
        };

        var key = (normIp, deviceId);
        lock (_gate)
        {
            EvictExpiredUnsafe(nowUtcMs);
            if (!_peers.ContainsKey(key))
            {
                int ipCount = 0;
                (string Ip, string DeviceId)? oldestForIp = null;
                long oldestForIpSeen = long.MaxValue;
                foreach (var kv in _peers)
                {
                    if (string.Equals(kv.Key.Ip, normIp, StringComparison.Ordinal))
                    {
                        ipCount++;
                        if (kv.Value.LastSeenUtcMs < oldestForIpSeen)
                        {
                            oldestForIpSeen = kv.Value.LastSeenUtcMs;
                            oldestForIp = kv.Key;
                        }
                    }
                }
                if (ipCount >= _maxPeersPerIp && oldestForIp is { } evictIpKey)
                {
                    _peers.Remove(evictIpKey);
                }
                else if (_peers.Count >= _maxPeers)
                {
                    (string Ip, string DeviceId)? oldestKey = null;
                    long oldestSeen = long.MaxValue;
                    foreach (var kv in _peers)
                    {
                        if (kv.Value.LastSeenUtcMs < oldestSeen)
                        {
                            oldestSeen = kv.Value.LastSeenUtcMs;
                            oldestKey = kv.Key;
                        }
                    }
                    if (oldestKey is { } evictGlobalKey)
                        _peers.Remove(evictGlobalKey);
                }
            }
            _peers[key] = entry;
            return true;
        }
    }

    public List<LanPeerEntry> GetActivePeers(long nowUtcMs)
    {
        lock (_gate)
        {
            EvictExpiredUnsafe(nowUtcMs);
            var list = new List<LanPeerEntry>(_peers.Values);
            list.Sort((a, b) =>
            {
                int cmp = string.Compare(a.DeviceName, b.DeviceName, StringComparison.OrdinalIgnoreCase);
                if (cmp != 0)
                    return cmp;
                cmp = string.CompareOrdinal(a.Ip, b.Ip);
                if (cmp != 0)
                    return cmp;
                return string.CompareOrdinal(a.DeviceId, b.DeviceId);
            });
            return list;
        }
    }

    public int CountActive(long nowUtcMs)
    {
        lock (_gate)
        {
            EvictExpiredUnsafe(nowUtcMs);
            return _peers.Count;
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _peers.Clear();
        }
    }

    private void EvictExpiredUnsafe(long nowUtcMs)
    {
        if (_peers.Count == 0)
            return;
        List<(string Ip, string DeviceId)>? expired = null;
        foreach (var kv in _peers)
        {
            if (nowUtcMs - kv.Value.LastSeenUtcMs > _ttlMs)
            {
                expired ??= new List<(string Ip, string DeviceId)>();
                expired.Add(kv.Key);
            }
        }
        if (expired != null)
        {
            foreach (var key in expired)
                _peers.Remove(key);
        }
    }
}

/// <summary>
/// Thread-safe monotonic generation gate for cancellable async LAN pull operations.
/// Prevents late completions or OperationCanceledException from a previous generation
/// from clobbering a newly started pull or disposing an active CancellationTokenSource.
/// </summary>
public sealed class LanPullGenerationGate<TResult> where TResult : class
{
    private readonly object _gate = new();
    private CancellationTokenSource? _cts;
    private long _generation;
    private bool _inFlight;
    private TResult? _completedResult;

    public bool IsInFlight
    {
        get
        {
            lock (_gate)
                return _inFlight;
        }
    }

    public long CurrentGeneration
    {
        get
        {
            lock (_gate)
                return _generation;
        }
    }

    public bool TryBeginPull(out long generation, out CancellationTokenSource? cts)
    {
        lock (_gate)
        {
            if (_inFlight)
            {
                generation = _generation;
                cts = null;
                return false;
            }
            _generation++;
            generation = _generation;
            cts = new CancellationTokenSource();
            _cts = cts;
            _inFlight = true;
            _completedResult = null;
            return true;
        }
    }

    public void CancelPull()
    {
        CancellationTokenSource? toCancel;
        lock (_gate)
        {
            _generation++;
            toCancel = _cts;
            _cts = null;
            _inFlight = false;
        }
        if (toCancel != null)
        {
            try { toCancel.Cancel(); }
            catch (ObjectDisposedException) { }
        }
    }

    public bool TrySetCompletedResult(long generation, TResult result)
    {
        lock (_gate)
        {
            if (generation != _generation)
                return false;
            _inFlight = false;
            _completedResult = result;
            return true;
        }
    }

    public bool TrySetImmediateFailure(TResult failure)
    {
        lock (_gate)
        {
            if (_inFlight)
                return false;
            _completedResult = failure;
            return true;
        }
    }

    public void CompleteExecution(CancellationTokenSource cts)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_cts, cts))
            {
                _cts = null;
                _inFlight = false;
            }
        }
        cts.Dispose();
    }

    public bool TryTakeCompletedResult(out TResult? result)
    {
        lock (_gate)
        {
            if (_completedResult == null)
            {
                result = null;
                return false;
            }
            result = _completedResult;
            _completedResult = null;
            return true;
        }
    }
}
