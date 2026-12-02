package com.minict

import android.app.Application
import com.minict.net.Discovery
import com.minict.net.PeerDevice

/**
 * 设备列表放在应用级，切换面板回到列表页都读同一份数据，
 * 不用重启发现服务。
 */
object PeerRegistry {

    private val items = mutableListOf<PeerDevice>()
    private val listeners = mutableListOf<(List<PeerDevice>) -> Unit>()

    val peers: List<PeerDevice> get() = items.toList()

    fun update(list: List<PeerDevice>) {
        items.clear()
        items.addAll(list)
        listeners.toList().forEach { it(peers) }
    }

    fun addManual(device: PeerDevice) {
        items.removeAll { it.id == device.id }
        items.add(device)
        listeners.toList().forEach { it(peers) }
    }

    fun addListener(listener: (List<PeerDevice>) -> Unit) {
        listeners.add(listener)
        listener(peers)
    }

    fun removeListener(listener: (List<PeerDevice>) -> Unit) {
        listeners.remove(listener)
    }

    fun find(id: String): PeerDevice? = items.firstOrNull { it.id == id }
}

class MinictApp : Application() {

    lateinit var discovery: Discovery
        private set

    override fun onCreate() {
        super.onCreate()
        discovery = Discovery { peers -> PeerRegistry.update(peers) }
        discovery.start()
    }
}
