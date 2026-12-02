package com.minict.net

import android.os.Handler
import android.os.Looper
import android.util.Log
import org.json.JSONObject
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetSocketAddress
import kotlin.concurrent.thread

/**
 * 监听电脑端的 UDP 广播，维护在线设备列表。
 * 五秒收不到同一个 id 的广播就认为掉线。
 */
class Discovery(private val onPeers: (List<PeerDevice>) -> Unit) {

    companion object {
        const val PORT = 47820
        private const val TAG = "MinictDiscovery"
        private const val EXPIRE_MS = 5000L
    }

    private val peers = LinkedHashMap<String, PeerDevice>()
    private val main = Handler(Looper.getMainLooper())
    private var socket: DatagramSocket? = null
    private var worker: Thread? = null
    private var sweeper: Thread? = null

    @Volatile
    private var running = false

    fun start() {
        if (running) return
        running = true

        try {
            socket = DatagramSocket(null).apply {
                reuseAddress = true
                broadcast = true
                bind(InetSocketAddress(PORT))
            }
        } catch (e: Exception) {
            Log.e(TAG, "bind failed", e)
            running = false
            return
        }

        worker = thread(name = "minict-discovery") {
            val buffer = ByteArray(4096)
            while (running) {
                try {
                    val packet = DatagramPacket(buffer, buffer.size)
                    socket?.receive(packet)
                    val json = String(packet.data, 0, packet.length, Charsets.UTF_8)
                    parse(json, packet.address?.hostAddress ?: continue)
                } catch (e: Exception) {
                    if (running) Log.w(TAG, "receive: ${e.message}")
                }
            }
        }

        sweeper = thread(name = "minict-sweep") {
            while (running) {
                try {
                    Thread.sleep(1500)
                } catch (e: InterruptedException) {
                    break
                }
                purgeExpired()
            }
        }
    }

    private fun parse(json: String, fromAddress: String) {
        try {
            val obj = JSONObject(json)
            if (obj.optString("m") != "MINICT") return

            val id = obj.optString("id").ifEmpty { return }
            val device = PeerDevice(
                id = id,
                name = obj.optString("name", "未知电脑"),
                // 以广播包里的 host 为准，没有就用包的来源地址
                host = obj.optString("host").ifEmpty { fromAddress },
                port = obj.optInt("port", 47821),
                width = obj.optInt("w", 0),
                height = obj.optInt("h", 0),
                allow = obj.optInt("allow", 1) == 1
            )

            val changed = synchronized(peers) {
                val old = peers[id]
                peers[id] = device
                old == null || old.host != device.host || old.name != device.name
            }
            if (changed) publish()
        } catch (e: Exception) {
            Log.w(TAG, "parse: ${e.message}")
        }
    }

    private fun purgeExpired() {
        val now = System.currentTimeMillis()
        val changed = synchronized(peers) {
            val before = peers.size
            peers.entries.removeAll { now - it.value.lastSeen > EXPIRE_MS }
            peers.size != before
        }
        if (changed) publish()
    }

    private fun publish() {
        val snapshot = synchronized(peers) { peers.values.toList() }
        main.post { onPeers(snapshot) }
    }

    fun stop() {
        running = false
        try { socket?.close() } catch (_: Exception) { }
        socket = null
        worker = null
        sweeper = null
        synchronized(peers) { peers.clear() }
    }
}
