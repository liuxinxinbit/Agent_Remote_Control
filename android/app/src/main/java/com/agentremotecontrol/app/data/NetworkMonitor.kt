package com.agentremotecontrol.app.data

import android.content.Context
import android.net.ConnectivityManager
import android.net.Network
import android.net.NetworkCapabilities
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow

data class NetworkStatus(val network: Network?, val isOnline: Boolean)

class NetworkMonitor(context: Context) {
    private val connectivityManager =
        context.applicationContext.getSystemService(Context.CONNECTIVITY_SERVICE) as ConnectivityManager

    private val _status = MutableStateFlow(checkCurrentConnectivity())
    val status: StateFlow<NetworkStatus> = _status.asStateFlow()

    private var registered = false

    private val callback = object : ConnectivityManager.NetworkCallback() {
        override fun onLost(network: Network) {
            if (_status.value.network == network) {
                _status.value = NetworkStatus(null, false)
            }
        }

        override fun onCapabilitiesChanged(network: Network, networkCapabilities: NetworkCapabilities) {
            _status.value = NetworkStatus(
                network, networkCapabilities.hasCapability(NetworkCapabilities.NET_CAPABILITY_INTERNET)
            )
        }
    }

    fun start() {
        if (registered) return
        try {
            connectivityManager.registerDefaultNetworkCallback(callback)
            registered = true
        } catch (_: Exception) {
            _status.value = checkCurrentConnectivity()
        }
    }

    fun stop() {
        if (!registered) return
        try {
            connectivityManager.unregisterNetworkCallback(callback)
        } catch (_: Exception) {
            // Ignore unregister race
        } finally {
            registered = false
        }
    }

    private fun checkCurrentConnectivity(): NetworkStatus {
        val active = connectivityManager.activeNetwork
        val caps = connectivityManager.getNetworkCapabilities(active)
        return NetworkStatus(active, caps?.hasCapability(NetworkCapabilities.NET_CAPABILITY_INTERNET) == true)
    }
}
