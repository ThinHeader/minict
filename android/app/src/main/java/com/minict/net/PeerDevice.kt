package com.minict.net

data class PeerDevice(
    val id: String,
    val name: String,
    val host: String,
    val port: Int,
    val width: Int,
    val height: Int,
    val allow: Boolean,
    val lastSeen: Long = System.currentTimeMillis()
) {
    val label: String get() = "$host:$port"
}
