package com.lwsmf.remake.importer

import android.content.Context
import android.net.ConnectivityManager
import android.net.LinkProperties
import android.net.Network
import android.net.NetworkCapabilities
import android.net.NetworkRequest
import android.os.Build
import org.json.JSONArray
import java.net.Inet4Address
import java.net.NetworkInterface
import java.util.Locale
import java.util.concurrent.ConcurrentHashMap

internal object AndroidLanIpResolver {
    private val cachedWifiAddresses = ConcurrentHashMap<String, List<String>>()
    private val monitorLock = Any()
    @Volatile
    private var activeCallback: ConnectivityManager.NetworkCallback? = null
    private var activeGeneration: Long = 0L

    private val BLOCKED_INTERFACE_PREFIXES = arrayOf(
        "lo", "rmnet", "ccmni", "pdp_ip", "tun", "tap", "ppp", "ipsec", "dummy", "veth", "docker", "awdl", "llw", "anpi",
    )
    private val HOTSPOT_OR_WLAN_PREFIXES = arrayOf("ap", "softap", "swlan", "wlan", "eth")

    fun startMonitor(context: Context) {
        val appCtx = context.applicationContext
        val cm = appCtx.getSystemService(Context.CONNECTIVITY_SERVICE) as? ConnectivityManager ?: return
        synchronized(monitorLock) {
            if (activeCallback != null) {
                return
            }

            val callbackGeneration = ++activeGeneration
            val callback = object : ConnectivityManager.NetworkCallback() {
                override fun onLinkPropertiesChanged(network: Network, linkProperties: LinkProperties) {
                    val ipv4s = extractUsableIpv4FromLinkProperties(linkProperties)
                    val networkKey = network.toString()
                    synchronized(monitorLock) {
                        if (activeCallback !== this || activeGeneration != callbackGeneration) {
                            return
                        }
                        updateCachedWifiAddressesLocked(networkKey, ipv4s)
                    }
                }

                override fun onLost(network: Network) {
                    val networkKey = network.toString()
                    synchronized(monitorLock) {
                        if (activeCallback !== this || activeGeneration != callbackGeneration) {
                            return
                        }
                        cachedWifiAddresses.remove(networkKey)
                    }
                }
            }

            try {
                // Removing NET_CAPABILITY_INTERNET lets ConnectivityManager match local-only Wi-Fi LANs and bypass VPNs.
                val request = NetworkRequest.Builder()
                    .addTransportType(NetworkCapabilities.TRANSPORT_WIFI)
                    .addCapability(NetworkCapabilities.NET_CAPABILITY_NOT_VPN)
                    .removeCapability(NetworkCapabilities.NET_CAPABILITY_INTERNET)
                    .build()
                activeCallback = callback
                cm.registerNetworkCallback(request, callback)
            } catch (_: Exception) {
                if (activeCallback === callback) {
                    activeCallback = null
                    activeGeneration++
                }
                cachedWifiAddresses.clear()
            }
        }
    }

    fun stopMonitor(context: Context) {
        val appCtx = context.applicationContext
        val cm = appCtx.getSystemService(Context.CONNECTIVITY_SERVICE) as? ConnectivityManager
        synchronized(monitorLock) {
            val cb = activeCallback
            activeCallback = null
            activeGeneration++
            cachedWifiAddresses.clear()
            if (cm != null && cb != null) {
                runCatching { cm.unregisterNetworkCallback(cb) }
            }
        }
    }

    private fun updateCachedWifiAddressesLocked(networkKey: String, ipv4s: List<String>) {
        if (ipv4s.isNotEmpty()) {
            cachedWifiAddresses[networkKey] = ipv4s
        } else {
            cachedWifiAddresses.remove(networkKey)
        }
    }

    internal fun beginMonitorSessionForTest(): Long {
        synchronized(monitorLock) {
            cachedWifiAddresses.clear()
            activeCallback = null
            activeGeneration++
            return activeGeneration
        }
    }

    internal fun endMonitorSessionForTest() {
        synchronized(monitorLock) {
            activeCallback = null
            activeGeneration++
            cachedWifiAddresses.clear()
        }
    }

    internal fun tryApplyLinkPropertiesForGeneration(
        expectedGeneration: Long,
        networkKey: String,
        ipv4s: List<String>,
        onInsideLock: (() -> Unit)? = null,
    ): Boolean {
        synchronized(monitorLock) {
            onInsideLock?.invoke()
            if (activeGeneration != expectedGeneration) {
                return false
            }
            updateCachedWifiAddressesLocked(networkKey, ipv4s)
            return true
        }
    }

    internal fun tryHandleLostForGeneration(
        expectedGeneration: Long,
        networkKey: String,
    ): Boolean {
        synchronized(monitorLock) {
            if (activeGeneration != expectedGeneration) {
                return false
            }
            cachedWifiAddresses.remove(networkKey)
            return true
        }
    }

    internal fun snapshotCachedWifiAddressesForTest(): Map<String, List<String>> {
        synchronized(monitorLock) {
            return cachedWifiAddresses.entries.associate { it.key to it.value.toList() }
        }
    }

    fun getLanIpv4ListJson(context: Context): String {
        val candidates = resolveLanIpv4List(context)
        val arr = JSONArray()
        for (ip in candidates) {
            arr.put(ip)
        }
        return arr.toString()
    }

    fun resolveLanIpv4List(context: Context): List<String> {
        val appCtx = context.applicationContext
        val cm = appCtx.getSystemService(Context.CONNECTIVITY_SERVICE) as? ConnectivityManager

        val activeNonVpnIps = ArrayList<String>()
        val legacyWifiIps = ArrayList<String>()

        if (cm != null) {
            val activeNet = runCatching { cm.activeNetwork }.getOrNull()
            if (activeNet != null) {
                val caps = runCatching { cm.getNetworkCapabilities(activeNet) }.getOrNull()
                if (caps != null &&
                    caps.hasCapability(NetworkCapabilities.NET_CAPABILITY_NOT_VPN) &&
                    (caps.hasTransport(NetworkCapabilities.TRANSPORT_WIFI) ||
                        caps.hasTransport(NetworkCapabilities.TRANSPORT_ETHERNET))
                ) {
                    val lp = runCatching { cm.getLinkProperties(activeNet) }.getOrNull()
                    if (lp != null) {
                        activeNonVpnIps.addAll(extractUsableIpv4FromLinkProperties(lp))
                    }
                }
            }

            if (Build.VERSION.SDK_INT < Build.VERSION_CODES.S) {
                @Suppress("DEPRECATION")
                val allNets = runCatching { cm.allNetworks }.getOrNull()
                if (allNets != null) {
                    for (net in allNets) {
                        val caps = runCatching { cm.getNetworkCapabilities(net) }.getOrNull() ?: continue
                        if (caps.hasCapability(NetworkCapabilities.NET_CAPABILITY_NOT_VPN) &&
                            caps.hasTransport(NetworkCapabilities.TRANSPORT_WIFI)
                        ) {
                            val lp = runCatching { cm.getLinkProperties(net) }.getOrNull() ?: continue
                            legacyWifiIps.addAll(extractUsableIpv4FromLinkProperties(lp))
                        }
                    }
                }
            }
        }

        val callbackCachedIps = ArrayList<String>()
        for (entry in cachedWifiAddresses.values) {
            callbackCachedIps.addAll(entry)
        }

        val hotspotFallbackIps = collectHotspotAndWlanFallbackIpv4()
        return mergePrioritizedIpv4(
            activeNonVpnIps = activeNonVpnIps,
            callbackCachedIps = callbackCachedIps,
            legacyWifiIps = legacyWifiIps,
            hotspotFallbackIps = hotspotFallbackIps,
        )
    }

    private fun extractUsableIpv4FromLinkProperties(linkProperties: LinkProperties): List<String> {
        val out = ArrayList<String>()
        for (la in linkProperties.linkAddresses) {
            val addr = la.address
            if (addr is Inet4Address) {
                val host = addr.hostAddress.orEmpty()
                if (isUsableLanIpv4(host)) {
                    out.add(host)
                }
            }
        }
        return out
    }

    private fun collectHotspotAndWlanFallbackIpv4(): List<String> {
        val out = ArrayList<String>()
        val ifaces = runCatching { NetworkInterface.getNetworkInterfaces() }.getOrNull() ?: return out
        while (ifaces.hasMoreElements()) {
            val nic = ifaces.nextElement()
            val up = runCatching { nic.isUp && !nic.isLoopback }.getOrDefault(false)
            if (!up) {
                continue
            }
            val ifName = nic.name.orEmpty()
            if (!isAllowedFallbackInterfaceName(ifName)) {
                continue
            }
            val addrs = runCatching { nic.inetAddresses }.getOrNull() ?: continue
            while (addrs.hasMoreElements()) {
                val addr = addrs.nextElement()
                if (addr is Inet4Address) {
                    val host = addr.hostAddress.orEmpty()
                    if (isRfc1918PrivateIpv4(host)) {
                        out.add(host)
                    }
                }
            }
        }
        return out
    }

    internal fun mergePrioritizedIpv4(
        activeNonVpnIps: List<String>,
        callbackCachedIps: List<String>,
        legacyWifiIps: List<String>,
        hotspotFallbackIps: List<String>,
    ): List<String> {
        val ordered = LinkedHashSet<String>()
        for (bucket in listOf(activeNonVpnIps, callbackCachedIps, legacyWifiIps, hotspotFallbackIps)) {
            for (ip in bucket) {
                if (isUsableLanIpv4(ip)) {
                    ordered.add(ip.trim())
                }
            }
        }
        return ordered.toList()
    }

    internal fun isAllowedFallbackInterfaceName(rawName: String?): Boolean {
        val name = rawName?.lowercase(Locale.ROOT)?.trim().orEmpty()
        if (name.isEmpty()) {
            return false
        }
        if (BLOCKED_INTERFACE_PREFIXES.any { name.startsWith(it) }) {
            return false
        }
        return HOTSPOT_OR_WLAN_PREFIXES.any { name.startsWith(it) }
    }

    internal fun isUsableLanIpv4(ip: String?): Boolean {
        val octets = parseIpv4Octets(ip) ?: return false
        val a = octets[0]
        val b = octets[1]
        if (a == 0 || a == 127 || a >= 224) {
            return false
        }
        // Exclude link-local 169.254.0.0/16 and carrier-grade NAT 100.64.0.0/10.
        if (a == 169 && b == 254) {
            return false
        }
        if (a == 100 && b in 64..127) {
            return false
        }
        return true
    }

    internal fun isRfc1918PrivateIpv4(ip: String?): Boolean {
        val octets = parseIpv4Octets(ip) ?: return false
        val a = octets[0]
        val b = octets[1]
        return a == 10 || (a == 172 && b in 16..31) || (a == 192 && b == 168)
    }

    private fun parseIpv4Octets(ip: String?): IntArray? {
        val raw = ip?.trim().orEmpty()
        if (raw.isEmpty()) {
            return null
        }
        val parts = raw.split('.')
        if (parts.size != 4) {
            return null
        }
        val octets = IntArray(4)
        for (i in 0 until 4) {
            val v = parts[i].toIntOrNull() ?: return null
            if (v !in 0..255) {
                return null
            }
            octets[i] = v
        }
        return octets
    }
}
