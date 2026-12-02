package com.minict.net

import java.io.IOException
import java.io.InputStream
import java.io.OutputStream

object MsgType {
    const val HELLO = 0x01
    const val HELLO_ACK = 0x02
    const val VIDEO = 0x10

    /** 电脑正在播放的声音。s16le，参数看握手里的 "audio"；电脑安静时不发包。 */
    const val AUDIO = 0x11

    const val MOUSE = 0x20
    const val WHEEL = 0x21
    const val KEY = 0x22
    const val TEXT = 0x23

    /** 窗口直选：拉一份窗口清单过来点选，比盲切 Alt+Tab 准得多。 */
    const val LIST_WINDOWS = 0x24
    const val WINDOW_LIST = 0x25
    const val ACTIVATE_WINDOW = 0x26

    // 语音：音频由手机采集上传，识别在被控端完成
    const val VOICE_START = 0x30
    const val VOICE_STOP = 0x31
    const val VOICE_PARTIAL = 0x32
    const val VOICE_FINAL = 0x33
    const val VOICE_ERROR = 0x34

    /** 手机 → 电脑：PCM 裸流，16kHz / 单声道 / 16bit 小端，每包 100ms。 */
    const val VOICE_AUDIO = 0x35

    const val STATS = 0x40
    const val PING = 0x41
    const val PONG = 0x42

    /** H.264：丢了参考帧（切后台、刚连上、丢包）就向电脑要一个 IDR */
    const val REQUEST_IDR = 0x43
}

class Frame(val type: Int, val payload: ByteArray)

class FrameReader(private val input: InputStream) {

    fun read(): Frame? {
        val header = ByteArray(7)
        var off = 0
        while (off < 7) {
            val n = input.read(header, off, 7 - off)
            if (n <= 0) return null
            off += n
        }

        if (header[0] != 'M'.code.toByte() || header[1] != 'C'.code.toByte()) {
            throw IOException("bad magic")
        }

        val type = header[2].toInt() and 0xFF
        val length = ((header[3].toInt() and 0xFF) shl 24) or
                ((header[4].toInt() and 0xFF) shl 16) or
                ((header[5].toInt() and 0xFF) shl 8) or
                (header[6].toInt() and 0xFF)
        if (length < 0 || length > 8 * 1024 * 1024) {
            throw IOException("bad length $length")
        }

        val payload = ByteArray(length)
        var read = 0
        while (read < length) {
            val n = input.read(payload, read, length - read)
            if (n <= 0) return null
            read += n
        }
        return Frame(type, payload)
    }
}

fun OutputStream.writeFrame(type: Int, payload: ByteArray) {
    val header = ByteArray(7)
    header[0] = 'M'.code.toByte()
    header[1] = 'C'.code.toByte()
    header[2] = type.toByte()
    header[3] = ((payload.size ushr 24) and 0xFF).toByte()
    header[4] = ((payload.size ushr 16) and 0xFF).toByte()
    header[5] = ((payload.size ushr 8) and 0xFF).toByte()
    header[6] = (payload.size and 0xFF).toByte()
    write(header)
    if (payload.isNotEmpty()) write(payload)
    flush()
}

fun mousePayload(nx: Int, ny: Int, action: Int, button: Int): ByteArray {
    val p = ByteArray(6)
    p[0] = ((nx ushr 8) and 0xFF).toByte()
    p[1] = (nx and 0xFF).toByte()
    p[2] = ((ny ushr 8) and 0xFF).toByte()
    p[3] = (ny and 0xFF).toByte()
    p[4] = action.toByte()
    p[5] = button.toByte()
    return p
}

fun wheelPayload(delta: Int): ByteArray {
    val p = ByteArray(2)
    p[0] = ((delta ushr 8) and 0xFF).toByte()
    p[1] = (delta and 0xFF).toByte()
    return p
}

/**
 * 心跳载荷：8 字节的大端时间戳（SystemClock.elapsedRealtime）。
 *
 * 以前 PING 发空包、PONG 也回空包，只能证明「通」，量不出「多快」。
 * 现在把手机的时钟原样送过去，电脑那头一个字节都不改地送回来，
 * 相减就是一次干净的往返。用它才能分清「卡在网络」还是「卡在被控端」。
 */
fun pingPayload(sentAt: Long): ByteArray {
    val p = ByteArray(8)
    for (i in 0 until 8) {
        p[i] = ((sentAt ushr (56 - i * 8)) and 0xFF).toByte()
    }
    return p
}

fun readPingPayload(p: ByteArray): Long {
    if (p.size < 8) return 0L
    var v = 0L
    for (i in 0 until 8) {
        v = (v shl 8) or (p[i].toLong() and 0xFF)
    }
    return v
}

fun keyPayload(vk: Int, down: Boolean): ByteArray {
    val p = ByteArray(4)
    p[0] = ((vk ushr 8) and 0xFF).toByte()
    p[1] = (vk and 0xFF).toByte()
    p[2] = if (down) 1 else 0
    p[3] = 0
    return p
}

/** 电脑上一个可以跳过去的主窗口。 */
data class WindowItem(
    val hwnd: Long,
    val title: String,
    val process: String,
    val minimized: Boolean,
    val foreground: Boolean
) {
    /** 列表右侧那行小字。进程名跟标题常常重复，重复就不显示。 */
    val subtitle: String
        get() = when {
            minimized && process.isEmpty() -> "已最小化"
            minimized -> "$process · 已最小化"
            else -> process
        }
}

fun activateWindowPayload(hwnd: Long): ByteArray {
    val p = ByteArray(4)
    p[0] = ((hwnd ushr 24) and 0xFF).toByte()
    p[1] = ((hwnd ushr 16) and 0xFF).toByte()
    p[2] = ((hwnd ushr 8) and 0xFF).toByte()
    p[3] = (hwnd and 0xFF).toByte()
    return p
}

/**
 * 解 [MsgType.WINDOW_LIST] 的载荷。
 *
 * 逐字段判边界而不是一把 readFully：被控端枚举到一半出错会发空包，
 * 主控端不该因为一个空包就崩掉整条连接的读取线程。
 */
fun decodeWindowList(payload: ByteArray): List<WindowItem> {
    if (payload.size < 2) return emptyList()
    var off = 0

    fun u8(): Int {
        if (off >= payload.size) throw IndexOutOfBoundsException()
        return payload[off++].toInt() and 0xFF
    }

    fun u16(): Int = (u8() shl 8) or u8()

    fun u32(): Long {
        var v = 0L
        repeat(4) { v = (v shl 8) or u8().toLong() }
        return v
    }

    fun str(n: Int): String {
        if (off + n > payload.size) throw IndexOutOfBoundsException()
        val s = String(payload, off, n, Charsets.UTF_8)
        off += n
        return s
    }

    val out = ArrayList<WindowItem>()
    try {
        val count = u16()
        repeat(count) {
            val hwnd = u32()
            val flags = u8()
            val proc = str(u16())
            val title = str(u16())
            out.add(
                WindowItem(
                    hwnd = hwnd,
                    title = title,
                    process = proc,
                    minimized = (flags and 0x01) != 0,
                    foreground = (flags and 0x02) != 0
                )
            )
        }
    } catch (_: Exception) {
        // 被截断就返回已经解出来的部分，比整份丢弃有用
    }
    return out
}


