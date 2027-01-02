package com.lwsmf.remake

import android.content.Context
import android.net.ConnectivityManager
import android.net.LinkProperties
import android.net.Network
import android.net.NetworkCapabilities
import android.net.NetworkRequest
import android.os.Handler
import android.os.Looper
import java.net.Inet4Address

internal class LanIpHelper(context: Context, private val publish: (String) -> Unit) {
    private val manager = requireNotNull(context.getSystemService(ConnectivityManager::class.java))
    private var active: ConnectivityManager.NetworkCallback? = null

    fun start() {
        val request = NetworkRequest.Builder()
            .addTransportType(NetworkCapabilities.TRANSPORT_WIFI)
            .addCapability(NetworkCapabilities.NET_CAPABILITY_NOT_VPN)
            .build()
        val callback = object : ConnectivityManager.NetworkCallback() {
            private val hints = mutableMapOf<Network, String>()

            override fun onLinkPropertiesChanged(network: Network, properties: LinkProperties) {
                if (this !== active) return
                val caps = manager.getNetworkCapabilities(network)
                val address = properties.linkAddresses.map { it.address }.filterIsInstance<Inet4Address>()
                    .firstOrNull { it.isSiteLocalAddress && !it.isLoopbackAddress && !it.isLinkLocalAddress }
                if (caps != null && caps.hasTransport(NetworkCapabilities.TRANSPORT_WIFI) &&
                    !caps.hasTransport(NetworkCapabilities.TRANSPORT_VPN) &&
                    !caps.hasTransport(NetworkCapabilities.TRANSPORT_CELLULAR) && address != null
                ) {
                    hints[network] = address.hostAddress.orEmpty()
                } else hints.remove(network)
                publish(hints.values.firstOrNull().orEmpty())
            }

            override fun onLost(network: Network) {
                if (this !== active) return
                hints.remove(network)
                publish(hints.values.firstOrNull().orEmpty())
            }
        }
        runCatching { manager.registerNetworkCallback(request, callback, Handler(Looper.getMainLooper())) }
            .onSuccess { active = callback }
            .onFailure { publish("") }
    }

    fun stop() {
        val callback = active
        active = null
        if (callback != null) runCatching { manager.unregisterNetworkCallback(callback) }
        publish("")
    }
}
