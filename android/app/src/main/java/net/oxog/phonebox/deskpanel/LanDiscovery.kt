package net.oxog.phonebox.deskpanel

import android.content.Context
import android.net.nsd.NsdManager
import android.net.nsd.NsdServiceInfo
import android.util.Log
import java.util.concurrent.ConcurrentLinkedQueue
import java.util.concurrent.atomic.AtomicBoolean

/**
 * Pure matching helpers for mDNS / Bonjour LAN discovery, kept Android-free so JVM unit tests verify them directly.
 */
object LanDiscoveryMatch {
    const val SERVICE_TYPE = "_phonebox._tcp."

    /** Extracts the lowercase hex certificate-fingerprint prefix from mDNS TXT attributes, or null when absent/invalid. */
    fun extractFingerprintPrefix(attributes: Map<String, ByteArray?>?): String? {
        val raw = attributes?.get("fp") ?: return null
        val text = String(raw, Charsets.UTF_8).trim().lowercase()
        return text.takeIf { it.length in 8..64 && it.all { ch -> ch in '0'..'9' || ch in 'a'..'f' } }
    }

    /** True when [pcId] (64-char SHA-256 fingerprint) matches [fpPrefix], or when no prefix was advertised. */
    fun matchesPairedPc(pcId: String, fpPrefix: String?): Boolean {
        if (fpPrefix == null) return true
        return pcId.lowercase().startsWith(fpPrefix.lowercase())
    }

    /** Only private RFC 1918 or Tailscale CGNAT IPv4 addresses are accepted from LAN mDNS advertisements. */
    fun isPrivateIpv4(host: String?): Boolean {
        if (host.isNullOrBlank()) return false
        val parts = host.trim().split('.')
        if (parts.size != 4) return false
        val octets = parts.map { it.toIntOrNull() ?: return false }
        if (octets.any { it !in 0..255 }) return false
        return octets[0] == 10
            || (octets[0] == 172 && octets[1] in 16..31)
            || (octets[0] == 192 && octets[1] == 168)
            || (octets[0] == 100 && octets[1] in 64..127)
    }
}

/**
 * Passively discovers paired PhoneBox desktop agents over mDNS / Bonjour (`_phonebox._tcp.`) using Android's built-in
 * [NsdManager] (no extra permissions, no subnet port-scanning). Every discovered host is handed to [onCandidate], where
 * [AgentLink] still verifies the full pinned SHA-256 TLS certificate before sending any token.
 */
class LanDiscovery(
    context: Context,
    private val onCandidate: (host: String, port: Int, fpPrefix: String?) -> Unit,
) {
    private val nsd: NsdManager? = runCatching {
        context.applicationContext.getSystemService(Context.NSD_SERVICE) as? NsdManager
    }.getOrNull()

    private val lock = Any()
    private var discoveryListener: NsdManager.DiscoveryListener? = null
    private val pendingResolves = ConcurrentLinkedQueue<NsdServiceInfo>()
    private val resolving = AtomicBoolean(false)

    fun start() {
        val manager = nsd ?: return
        synchronized(lock) {
            if (discoveryListener != null) return
            val listener = object : NsdManager.DiscoveryListener {
                override fun onDiscoveryStarted(regType: String) {
                    Log.i("PhoneBox", "mDNS discovery started for $regType")
                }

                override fun onServiceFound(service: NsdServiceInfo) {
                    if (!service.serviceType.contains("_phonebox._tcp", ignoreCase = true)) return
                    pendingResolves.offer(service)
                    drainResolves()
                }

                override fun onServiceLost(service: NsdServiceInfo) {}
                override fun onDiscoveryStopped(serviceType: String) {}

                override fun onStartDiscoveryFailed(serviceType: String, errorCode: Int) {
                    Log.w("PhoneBox", "mDNS start failed: $errorCode")
                    synchronized(lock) { discoveryListener = null }
                    runCatching { manager.stopServiceDiscovery(this) }
                }

                override fun onStopDiscoveryFailed(serviceType: String, errorCode: Int) {
                    synchronized(lock) { discoveryListener = null }
                }
            }
            try {
                manager.discoverServices(LanDiscoveryMatch.SERVICE_TYPE, NsdManager.PROTOCOL_DNS_SD, listener)
                discoveryListener = listener
            } catch (e: Exception) {
                Log.w("PhoneBox", "mDNS discovery unavailable: ${e.message}")
            }
        }
    }

    fun stop() {
        val manager = nsd ?: return
        val active = synchronized(lock) {
            discoveryListener.also { discoveryListener = null }
        }
        pendingResolves.clear()
        resolving.set(false)
        if (active != null) {
            runCatching { manager.stopServiceDiscovery(active) }
        }
    }

    /** Restarts mDNS browsing so Android sends a fresh PTR query right away (e.g. after Mac wake or Reconnect tap). */
    fun refresh() {
        stop()
        start()
    }

    @Suppress("DEPRECATION")
    private fun drainResolves() {
        val manager = nsd ?: return
        if (!resolving.compareAndSet(false, true)) return
        val next = pendingResolves.poll()
        if (next == null) {
            resolving.set(false)
            return
        }
        try {
            manager.resolveService(next, object : NsdManager.ResolveListener {
                override fun onResolveFailed(serviceInfo: NsdServiceInfo, errorCode: Int) {
                    resolving.set(false)
                    drainResolves()
                }

                override fun onServiceResolved(serviceInfo: NsdServiceInfo) {
                    try {
                        val host = serviceInfo.host?.hostAddress
                        val port = serviceInfo.port
                        val fp = LanDiscoveryMatch.extractFingerprintPrefix(serviceInfo.attributes)
                        if (port in 1024..65535 && LanDiscoveryMatch.isPrivateIpv4(host) && host != null) {
                            onCandidate(host, port, fp)
                        }
                    } finally {
                        resolving.set(false)
                        drainResolves()
                    }
                }
            })
        } catch (_: Exception) {
            resolving.set(false)
        }
    }
}
