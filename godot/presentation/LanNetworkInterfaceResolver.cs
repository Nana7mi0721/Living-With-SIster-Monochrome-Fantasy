using System;
using System.Collections.Generic;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using Godot;
using Lwsmf.Core;

namespace Lwsmf.Presentation;

public partial class LanSaveUploadServer : RefCounted
{
    private static readonly string[] VirtualAdapterKeywords =
    [
        "vethernet", "vmware", "virtualbox", "vbox", "wsl", "hyper-v",
        "docker", "br-", "veth", "tailscale", "zerotier", "utun", "wintun",
        "hamachi", "loopback", "teredo", "isatap", "pseudo",
        "rmnet", "ccmni", "pdp_ip", "awdl", "llw", "anpi", "ipsec",
        "clash", "mihomo", "sing-box", "wireguard", "openvpn", "anyconnect",
    ];

    private static readonly string[] VirtualAdapterTokenKeywords =
    [
        "tun", "tap", "ppp", "ap1",
    ];

    internal readonly record struct LanAdapterDescriptor(
        string Name,
        string Description,
        string Ip,
        bool IsOperational,
        bool IsLoopbackOrTunnel,
        bool IsWireless,
        bool IsEthernet,
        bool HasGateway);

    internal static List<(string Ip, string Source)> CaptureLanCandidates(
        IReadOnlyList<(string Ip, string Source)> externalCandidates,
        bool isAndroid,
        bool isIos,
        IEnumerable<LanAdapterDescriptor>? adapters = null)
    {
        if (externalCandidates.Count > 0)
        {
            return [.. externalCandidates];
        }

        return SelectPreferredLanCandidates(adapters ?? CaptureLanAdapters(isAndroid), isAndroid, isIos);
    }

    private static List<LanAdapterDescriptor> CaptureLanAdapters(bool isAndroid)
    {
        var descriptors = new List<LanAdapterDescriptor>();
        try
        {
            foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                bool isOperational = nic.OperationalStatus == OperationalStatus.Up
                    || (isAndroid && nic.OperationalStatus == OperationalStatus.Unknown);
                bool isLoopbackOrTunnel = nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel;
                bool isWireless = nic.NetworkInterfaceType == NetworkInterfaceType.Wireless80211;
                bool isEthernet = nic.NetworkInterfaceType == NetworkInterfaceType.Ethernet;

                IPInterfaceProperties props;
                try
                {
                    props = nic.GetIPProperties();
                }
                catch (NetworkInformationException)
                {
                    continue;
                }
                catch (PlatformNotSupportedException)
                {
                    continue;
                }

                // Android 11+ throws PlatformNotSupportedException on netlink gateway enumeration.
                bool hasGateway = false;
                if (!isAndroid)
                {
                    try
                    {
                        foreach (GatewayIPAddressInformation gw in props.GatewayAddresses)
                        {
                            if (gw.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(gw.Address))
                            {
                                hasGateway = true;
                                break;
                            }
                        }
                    }
                    catch (PlatformNotSupportedException)
                    {
                        hasGateway = false;
                    }
                    catch (NetworkInformationException)
                    {
                        hasGateway = false;
                    }
                }

                UnicastIPAddressInformationCollection unicastAddresses;
                try
                {
                    unicastAddresses = props.UnicastAddresses;
                }
                catch (NetworkInformationException)
                {
                    continue;
                }
                catch (PlatformNotSupportedException)
                {
                    continue;
                }

                foreach (UnicastIPAddressInformation uni in unicastAddresses)
                {
                    if (uni.Address.AddressFamily != AddressFamily.InterNetwork)
                    {
                        continue;
                    }

                    descriptors.Add(new LanAdapterDescriptor(
                        nic.Name ?? "",
                        nic.Description ?? "",
                        uni.Address.ToString(),
                        isOperational,
                        isLoopbackOrTunnel,
                        isWireless,
                        isEthernet,
                        hasGateway));
                }
            }
        }
        catch (NetworkInformationException)
        {
        }
        catch (PlatformNotSupportedException)
        {
        }

        return descriptors;
    }

    internal static List<(string Ip, string Source)> SelectPreferredLanCandidates(
        IEnumerable<LanAdapterDescriptor> adapters,
        bool isAndroid,
        bool isIos)
    {
        var scored = new List<(int Score, string Ip, string Source)>();
        foreach (LanAdapterDescriptor nic in adapters)
        {
            if (!nic.IsOperational || nic.IsLoopbackOrTunnel)
            {
                continue;
            }
            if (IsVirtualAdapter(nic.Name) || IsVirtualAdapter(nic.Description))
            {
                continue;
            }
            if (!TryNormalizeLanIpv4(nic.Ip, out string normalizedIp, out byte[] bytes))
            {
                continue;
            }

            int nicScore = nic.HasGateway ? 100 : 0;
            string nameLower = (nic.Name ?? "").ToLowerInvariant();
            string source = "fallback";

            if (isAndroid)
            {
                if (nameLower.StartsWith("wlan", StringComparison.Ordinal) || nameLower.StartsWith("eth", StringComparison.Ordinal))
                {
                    nicScore += 50;
                    source = "wifi";
                }
                else if (nameLower.StartsWith("ap", StringComparison.Ordinal)
                    || nameLower.StartsWith("softap", StringComparison.Ordinal)
                    || nameLower.StartsWith("swlan", StringComparison.Ordinal))
                {
                    nicScore += 25;
                    source = "hotspot";
                }
                else if (nic.IsWireless)
                {
                    nicScore += 40;
                    source = "wifi";
                }
                else if (nic.IsEthernet)
                {
                    nicScore += 35;
                }
            }
            else if (isIos)
            {
                if (nameLower.StartsWith("en", StringComparison.Ordinal))
                {
                    nicScore += 50;
                    source = "wifi";
                }
                else if (nameLower.StartsWith("bridge", StringComparison.Ordinal))
                {
                    nicScore += 25;
                    source = "hotspot";
                }
                else if (nic.IsWireless)
                {
                    nicScore += 40;
                    source = "wifi";
                }
                else if (nic.IsEthernet)
                {
                    nicScore += 35;
                }
            }
            else
            {
                if (nic.IsWireless)
                {
                    nicScore += 40;
                    source = "wifi";
                }
                else if (nic.IsEthernet)
                {
                    nicScore += 35;
                }
            }

            int addrScore = nicScore;
            if (bytes[0] == 192 && bytes[1] == 168) addrScore += 30;
            else if (bytes[0] == 10) addrScore += 20;
            else if (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31) addrScore += 15;

            scored.Add((addrScore, normalizedIp, source));
        }

        scored.Sort((a, b) =>
        {
            int cmp = b.Score.CompareTo(a.Score);
            return cmp != 0 ? cmp : string.CompareOrdinal(a.Ip, b.Ip);
        });

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<(string Ip, string Source)>(scored.Count);
        foreach ((_, string ip, string source) in scored)
        {
            if (seen.Add(ip))
            {
                result.Add((ip, source));
            }
        }
        return result;
    }

    internal static List<(string Ip, string Source)> ParseExternalLanCandidatesJson(string? candidatesJson)
    {
        var result = new List<(string Ip, string Source)>();
        if (string.IsNullOrWhiteSpace(candidatesJson))
        {
            return result;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(candidatesJson);
            var seen = new HashSet<string>(StringComparer.Ordinal);

            void TryAdd(string? rawIp, string source)
            {
                if (TryNormalizeLanIpv4(rawIp, out string normalizedIp, out _) && seen.Add(normalizedIp))
                {
                    result.Add((normalizedIp, source));
                }
            }

            JsonElement root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement elem in root.EnumerateArray())
                {
                    if (elem.ValueKind == JsonValueKind.String)
                    {
                        TryAdd(elem.GetString(), "native");
                    }
                }
            }
            else if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("wifi", out JsonElement wifiEl) && wifiEl.ValueKind == JsonValueKind.String)
                {
                    TryAdd(wifiEl.GetString(), "wifi");
                }
                if (root.TryGetProperty("hotspot", out JsonElement hotspotEl) && hotspotEl.ValueKind == JsonValueKind.String)
                {
                    TryAdd(hotspotEl.GetString(), "hotspot");
                }
                foreach (JsonProperty prop in root.EnumerateObject())
                {
                    if (string.Equals(prop.Name, "wifi", StringComparison.Ordinal)
                        || string.Equals(prop.Name, "hotspot", StringComparison.Ordinal))
                    {
                        continue;
                    }
                    if (prop.Value.ValueKind == JsonValueKind.String)
                    {
                        TryAdd(prop.Value.GetString(), "native");
                    }
                }
            }
        }
        catch (JsonException)
        {
            result.Clear();
        }

        return result;
    }

    private static bool TryNormalizeLanIpv4(string? rawIp, out string normalizedIp, out byte[] bytes)
    {
        normalizedIp = "";
        bytes = Array.Empty<byte>();
        if (!LanPeerDiscoveryProtocol.TryParseRfc1918Ipv4(rawIp, out IPAddress ip, out string norm))
        {
            return false;
        }

        byte[] rawBytes = ip.GetAddressBytes();
        if (rawBytes.Length != 4)
        {
            return false;
        }

        bytes = rawBytes;
        normalizedIp = norm;
        return true;
    }

    internal static bool IsVirtualAdapter(string? text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        foreach (string kw in VirtualAdapterKeywords)
        {
            if (text.Contains(kw, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        foreach (string token in VirtualAdapterTokenKeywords)
        {
            if (ContainsAdapterToken(text, token))
            {
                return true;
            }
        }
        return false;
    }

    private static bool ContainsAdapterToken(string text, string token)
    {
        int start = 0;
        while (start < text.Length)
        {
            int idx = text.IndexOf(token, start, StringComparison.OrdinalIgnoreCase);
            if (idx < 0)
            {
                return false;
            }

            bool prevOk = idx == 0 || !char.IsLetter(text[idx - 1]);
            int afterIdx = idx + token.Length;
            bool nextOk = afterIdx >= text.Length
                || (!char.IsLetter(text[afterIdx]) && !(char.IsDigit(token[^1]) && char.IsDigit(text[afterIdx])));
            if (prevOk && nextOk)
            {
                return true;
            }

            start = idx + 1;
        }
        return false;
    }

    internal static List<(IPAddress LocalIp, IPAddress BroadcastIp)> GetActiveSubnetBroadcastTargets(string? externalLanIpsJson = "")
    {
        var results = new List<(IPAddress LocalIp, IPAddress BroadcastIp)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        void TryAddTarget(IPAddress localIp, IPAddress? mask)
        {
            if (!LanPeerDiscoveryProtocol.IsRfc1918Ipv4(localIp))
                return;
            byte[] ipBytes = localIp.GetAddressBytes();
            if (ipBytes.Length != 4)
                return;
            byte[] bcastBytes = new byte[4];
            if (mask != null && mask.AddressFamily == AddressFamily.InterNetwork)
            {
                byte[] maskBytes = mask.GetAddressBytes();
                if (maskBytes.Length == 4)
                {
                    for (int i = 0; i < 4; i++)
                        bcastBytes[i] = (byte)(ipBytes[i] | ~maskBytes[i]);
                }
                else
                {
                    bcastBytes = [ipBytes[0], ipBytes[1], ipBytes[2], 255];
                }
            }
            else
            {
                bcastBytes = [ipBytes[0], ipBytes[1], ipBytes[2], 255];
            }
            var bcastIp = new IPAddress(bcastBytes);
            if (!LanPeerDiscoveryProtocol.IsRfc1918Ipv4(bcastIp))
            {
                bcastIp = new IPAddress([ipBytes[0], ipBytes[1], ipBytes[2], 255]);
            }
            string key = $"{localIp}->{bcastIp}";
            if (seen.Add(key))
                results.Add((localIp, bcastIp));
        }

        List<(string Ip, string Source)> external = ParseExternalLanCandidatesJson(externalLanIpsJson);
        foreach ((string ipStr, _) in external)
        {
            if (IPAddress.TryParse(ipStr, out IPAddress? extIp))
                TryAddTarget(extIp, null);
        }

        bool isAndroid = OperatingSystem.IsAndroid();
        try
        {
            foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                bool isOperational = nic.OperationalStatus == OperationalStatus.Up
                    || (isAndroid && nic.OperationalStatus == OperationalStatus.Unknown);
                if (!isOperational || nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                    continue;
                if (IsVirtualAdapter(nic.Name) || IsVirtualAdapter(nic.Description))
                    continue;

                UnicastIPAddressInformationCollection? unicastAddresses = null;
                try { unicastAddresses = nic.GetIPProperties().UnicastAddresses; }
                catch (NetworkInformationException) { continue; }
                catch (PlatformNotSupportedException) { continue; }

                foreach (UnicastIPAddressInformation uni in unicastAddresses)
                {
                    if (uni.Address.AddressFamily != AddressFamily.InterNetwork)
                        continue;
                    IPAddress? mask = null;
                    try { mask = uni.IPv4Mask; }
                    catch (PlatformNotSupportedException) { mask = null; }
                    catch (NotImplementedException) { mask = null; }
                    TryAddTarget(uni.Address, mask);
                }
            }
        }
        catch (NetworkInformationException)
        {
        }
        catch (PlatformNotSupportedException)
        {
        }

        return results;
    }

    internal static IPAddress ResolvePreferredPrivateBindAddress(string externalLanIpsJson = "") =>
        ResolvePreferredPrivateBindAddress(null, OperatingSystem.IsAndroid(), OperatingSystem.IsIOS(), externalLanIpsJson);

    internal static IPAddress ResolvePreferredPrivateBindAddress(
        IEnumerable<LanAdapterDescriptor>? adapters, bool isAndroid, bool isIos, string externalLanIpsJson = "")
    {
        var candidates = CaptureLanCandidates(ParseExternalLanCandidatesJson(externalLanIpsJson), isAndroid, isIos, adapters);
        return candidates.Count > 0 ? IPAddress.Parse(candidates[0].Ip) : IPAddress.Loopback;
    }

    internal static SocketError TryBindLanCandidates(
        IReadOnlyList<(string Ip, string Source)> candidates,
        Func<IPAddress, SocketError> tryBind,
        out string source)
    {
        source = "none";
        foreach ((string ip, string candidateSource) in candidates)
        {
            SocketError result = tryBind(IPAddress.Parse(ip));
            if (result == SocketError.Success)
            {
                source = candidateSource;
                return result;
            }
            if (result == SocketError.AccessDenied)
                return result;
        }
        return tryBind(IPAddress.Loopback);
    }
}
