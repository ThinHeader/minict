package com.minict.net

import android.graphics.Bitmap
import android.graphics.BitmapFactory
import android.os.Handler
import android.os.Looper
import android.os.SystemClock
import android.util.Log
import android.view.Surface
import org.json.JSONObject
import java.io.OutputStream
import java.net.InetSocketAddress
import java.net.Socket
import kotlin.concurrent.thread

/**
 * 一条到电脑端的控制连接。
 * 网络收发在独立线程，解码也在该线程完成，主线程只负责画。
 *
 * 关键约束：**主线程绝对不能碰 socket**。
 * Android 在 targetSdk >= 11 时，主线程上的网络 I/O 会抛 NetworkOnMainThreadException。
 * 之前心跳和触摸事件都在主线程直接 write，异常被 catch 成"发送失败"把整条连接关掉，
 * 表现就是连上立刻黑屏。所以所有出站数据一律进队列，由单写线程发送。
 */
class RemoteSession(
    val device: PeerDevice,
    private val listener: Listener
) {

    companion object {
        private const val TAG = "MinictSession"
        private const val CONNECT_TIMEOUT = 4000
        private const val MAX_POOL = 3

        /** 队列上限。触摸事件几百毫秒内可能积压上千条，不设上限会吃满内存。 */
        private const val MAX_QUEUE = 96
    }

    interface Listener {
        fun onConnected(info: SessionInfo)
        fun onFrame(bitmap: Bitmap)
        fun onStats(fps: Double, kb: Int, level: String)
        fun onClosed(reason: String)
        fun onVoicePartial(text: String) {}
        fun onVoiceFinal(text: String) {}
        fun onVoiceError(message: String) {}

        /** 一次心跳往返的毫秒数。用来区分「卡在网络」还是「卡在被控端」。 */
        fun onLatency(millis: Int) {}

        /** 电脑回了窗口清单。[windows] 为空表示那边枚举不出来，不是连接问题。 */
        fun onWindowList(windows: List<WindowItem>) {}

        /** H.264 的首个关键帧已经交给解码器，画面即将出来。 */
        fun onVideoStarted() {}
    }

    data class SessionInfo(
        val name: String,
        val width: Int,
        val height: Int,
        val encoder: String,
        /** 电脑声音的采样率/声道数。sr=0 表示那边推不了音频 */
        val audioSr: Int = 0,
        val audioCh: Int = 2
    )

    private data class OutFrame(val type: Int, val payload: ByteArray, val droppable: Boolean = false)

    /**
     * H.264 直通 Surface 的解码器。为 null 表示还在用 JPEG 路径。
     *
     * 只在 Surface 就绪后才建；Surface 一换（切后台、旋转）就整个重建，
     * 并向电脑要一个新的 IDR —— 旧参考帧跟着旧 Surface 一起作废了。
     */
    private var h264: H264Decoder? = null
    private var videoSurface: Surface? = null
    private var encoderName = "jpeg"
    private var frameWidth = 0
    private var frameHeight = 0
    private var gotFirstIdr = false

    /** 电脑声音播放器。握手报了 audio 参数才建，断线释放。 */
    private var audio: AudioPlayer? = null
    private var audioSr = 0
    private var audioCh = 2

    private var socket: Socket? = null
    private var output: OutputStream? = null
    private var reader: Thread? = null
    private var opener: Thread? = null
    private var writer: Thread? = null

    /** 只有写线程和握手那一刻的 HELLO 会用到。 */
    private val writeLock = Any()
    private val main = Handler(Looper.getMainLooper())

    // ---- 发送队列 ----
    private val outLock = Object()
    private val outQueue = ArrayDeque<OutFrame>()

    /**
     * 位图复用池。
     *
     * 1080p 一帧 ARGB_8888 就是 8.3MB，30fps 下每秒要分配 250MB —— 必然卡顿甚至 OOM。
     * 解码用 inBitmap 复用已经画完的那几张，稳态下不再分配。
     */
    private val pool = ArrayDeque<Bitmap>()
    private val poolLock = Any()

    /**
     * 待上屏的帧。
     *
     * 只保留最新一帧，绝不排队。主线程一旦被布局/按键聊天之类的活绊住，
     * 排队就会越排越长——表现是手指动了画面还在补半秒前的帧，越用越滞后。
     * 远控要的是"最新的那一刻"，中间丢掉的那些帧没有价值。
     */
    private val frameLock = Any()
    private var pendingFrame: Bitmap? = null
    private var frameScheduled = false

    private val pushPendingFrame = Runnable {
        val bmp: Bitmap? = synchronized(frameLock) {
            frameScheduled = false
            val b = pendingFrame
            pendingFrame = null
            b
        }
        if (bmp == null) return@Runnable
        if (running) listener.onFrame(bmp) else offerFrame(bmp)
    }

    @Volatile
    private var running = false

    val isAlive: Boolean get() = running

    fun connect() {
        if (running) return
        running = true

        opener = thread(name = "minict-connect") {
            try {
                val sock = Socket()
                sock.tcpNoDelay = true
                // 接收缓冲压到 128KB（不到一帧）。默认值在 Android 上可以自动涨到
                // 1MB 以上，等于替我们囤五六帧 —— 解码慢的时候画面就会稳定晚
                // 200–300ms，而测出来的往返也会跟着虚高，看起来像网络问题。
                try {
                    sock.receiveBufferSize = 128 * 1024
                } catch (_: Exception) { }
                sock.connect(InetSocketAddress(device.host, device.port), CONNECT_TIMEOUT)
                sock.soTimeout = 8000
                socket = sock
                output = sock.getOutputStream()

                // 握手包直接同步写：这时候写线程还没起来，不存在并发
                val hello = """{"device":"android","ver":1,"watch":0}"""
                synchronized(writeLock) {
                    output?.writeFrame(MsgType.HELLO, hello.toByteArray(Charsets.UTF_8))
                }

                val frameReader = FrameReader(sock.getInputStream())
                val ack = frameReader.read() ?: throw IllegalStateException("连接被关闭")
                if (ack.type != MsgType.HELLO_ACK) throw IllegalStateException("握手失败")

                val ackJson = JSONObject(String(ack.payload, Charsets.UTF_8))
                val audioObj = ackJson.optJSONObject("audio")
                audioSr = audioObj?.optInt("sr", 0) ?: 0
                audioCh = audioObj?.optInt("ch", 2) ?: 2
                val info = SessionInfo(
                    name = ackJson.optString("name", device.name),
                    width = ackJson.optInt("w", device.width),
                    height = ackJson.optInt("h", device.height),
                    encoder = ackJson.optString("enc", "jpeg"),
                    audioSr = audioSr,
                    audioCh = audioCh
                )

                encoderName = info.encoder
                frameWidth = info.width
                frameHeight = info.height

                sock.soTimeout = 0

                // 必须在 onConnected 之前起来：回调里立刻就会发第一个心跳
                writer = thread(name = "minict-write") { writerLoop() }

                main.post { listener.onConnected(info) }

                receiveLoop(frameReader)
            } catch (e: Exception) {
                Log.w(TAG, "connect failed: ${e.message}")
                if (running) {
                    running = false
                    main.post { listener.onClosed(e.message ?: "连接失败") }
                }
            }
        }
    }

    private fun receiveLoop(frameReader: FrameReader) {
        while (running) {
            val frame = frameReader.read() ?: break
            when (frame.type) {
                MsgType.VIDEO -> {
                    if (encoderName == "h264") {
                        feedH264(frame.payload)
                    } else {
                        // 解码后的位图从池子里取，画完由 ScreenView 交还，
                        // 稳态下不再产生 8MB/帧 的分配。
                        val bitmap = decode(frame.payload) ?: continue
                        submitFrame(bitmap)
                    }
                }
                MsgType.AUDIO -> {
                    // 第一包才建播放器：握手没报 audio（电脑没输出设备）的
                    // 连接永远走不到这里，AudioTrack 也就一直不占资源
                    if (audioSr > 0) {
                        (audio ?: AudioPlayer(audioSr, audioCh).also { audio = it })
                            .feed(frame.payload)
                    }
                }
                MsgType.STATS -> {
                    try {
                        val obj = JSONObject(String(frame.payload, Charsets.UTF_8))
                        val fps = obj.optDouble("fps", 0.0)
                        val kb = obj.optInt("kb", 0)
                        val level = obj.optString("level", "")
                        main.post { listener.onStats(fps, kb, level) }
                    } catch (_: Exception) { }
                }
                MsgType.VOICE_PARTIAL -> {
                    val text = String(frame.payload, Charsets.UTF_8)
                    main.post { listener.onVoicePartial(text) }
                }
                MsgType.VOICE_FINAL -> {
                    val text = String(frame.payload, Charsets.UTF_8)
                    main.post { listener.onVoiceFinal(text) }
                }
                MsgType.VOICE_ERROR -> {
                    val message = String(frame.payload, Charsets.UTF_8)
                    main.post { listener.onVoiceError(message) }
                }
                MsgType.WINDOW_LIST -> {
                    // 在接收线程解好再抛主线程，主线程只做布局
                    val windows = decodeWindowList(frame.payload)
                    main.post { listener.onWindowList(windows) }
                }
                MsgType.PONG -> {
                    val sentAt = readPingPayload(frame.payload)
                    if (sentAt > 0) {
                        val rtt = (SystemClock.elapsedRealtime() - sentAt).toInt()
                        main.post { listener.onLatency(rtt) }
                    }
                }
            }
        }

        if (running) {
            running = false
            main.post { listener.onClosed("连接已断开") }
        }
    }

    private fun decode(payload: ByteArray): Bitmap? {
        val opts = BitmapFactory.Options().apply {
            inPreferredConfig = Bitmap.Config.ARGB_8888
            // 必须显式关掉：inScaled 默认按屏幕密度缩放，会让 1920 的画面
            // 被悄悄重采样一遍，字就糊了。
            inScaled = false
            inDither = false
            inMutable = true
        }

        val reuse = synchronized(poolLock) { pool.removeFirstOrNull() }
        if (reuse != null && !reuse.isRecycled) {
            opts.inBitmap = reuse
        }

        try {
            return BitmapFactory.decodeByteArray(payload, 0, payload.size, opts)
        } catch (e: Exception) {
            // 分辨率变了（自适应降档）导致复用位图尺寸对不上，退回普通解码
            Log.w(TAG, "decode reuse failed: ${e.message}")
            if (reuse != null && !reuse.isRecycled) reuse.recycle()
            return try {
                val plain = BitmapFactory.Options().apply {
                    inPreferredConfig = Bitmap.Config.ARGB_8888
                    inScaled = false
                    inDither = false
                }
                BitmapFactory.decodeByteArray(payload, 0, payload.size, plain)
            } catch (e2: Exception) {
                Log.w(TAG, "decode: ${e2.message}")
                null
            }
        } catch (e: OutOfMemoryError) {
            Log.w(TAG, "decode oom")
            return null
        }
    }

    /** 画面换下来之后把位图还回池子，由 UI 线程调用。 */
    fun offerFrame(bitmap: Bitmap) {
        if (bitmap.isRecycled) return
        synchronized(poolLock) {
            if (pool.size < MAX_POOL) {
                pool.addLast(bitmap)
                return
            }
        }
        bitmap.recycle()
    }

    // ---- H.264 直通 ----

    /**
     * 交给视频层渲染的 Surface。SurfaceView 的 surfaceCreated / destroyed
     * 都会调到这里，null 表示当前没有可用画面。
     */
    fun setVideoSurface(surface: Surface?) {
        synchronized(this) {
            videoSurface = surface
            h264?.release()
            h264 = null
            gotFirstIdr = false
        }
        // 新 Surface 上没有旧参考帧了，必须重新要一个 IDR
        if (surface != null && encoderName == "h264") requestIdr()
    }

    private fun requestIdr() {
        send(MsgType.REQUEST_IDR, ByteArray(0))
    }

    /**
     * 收一帧 H.264 就往 MediaCodec 里塞一帧。首帧要顺带把 SPS/PPS 扒出来建解码器。
     */
    private fun feedH264(payload: ByteArray) {
        val dec: H264Decoder
        synchronized(this) {
            var cur = h264
            if (cur == null) {
                val surface = videoSurface ?: return

                val sps = AnnexB.find(payload, 7)
                val pps = AnnexB.find(payload, 8)
                if (sps == null || pps == null) {
                    // 这一帧不是 IDR 开头（可能连上时正好赶上 P 帧），
                    // 没有参数集就建不了解码器，管电脑要一个 IDR 重来。
                    requestIdr()
                    return
                }

                cur = H264Decoder(surface)
                if (!cur.configure(frameWidth, frameHeight, sps, pps)) {
                    Log.w(TAG, "H.264 解码器建不起来，退回 JPEG 请求")
                    requestIdr()
                    return
                }
                h264 = cur
                gotFirstIdr = false
            }
            dec = cur
        }

        dec.feed(payload)

        if (!gotFirstIdr && AnnexB.hasIdr(payload)) {
            gotFirstIdr = true
            main.post { listener.onVideoStarted() }
        }
    }

    /**
     * 交给主线程显示。上一帧还没画上去就被替换掉是正常的，也是想要的：
     * 只保证主线程最终拿到"最新"那一帧。被替换的位图直接还池。
     */
    private fun submitFrame(bitmap: Bitmap) {        val dropped: Bitmap?
        val needPost: Boolean
        synchronized(frameLock) {
            dropped = pendingFrame
            pendingFrame = bitmap
            needPost = !frameScheduled
            if (needPost) frameScheduled = true
        }
        if (dropped != null && dropped !== bitmap) offerFrame(dropped)
        if (needPost) main.post(pushPendingFrame)
    }

    // ---- 出站 ----

    /** 任何线程都可以调，这里只入队，真正写 socket 的永远只有写线程。 */
    private fun send(type: Int, payload: ByteArray) {
        if (!running) return

        // 只有「丢了也不影响正确性」的包才允许被丢弃：
        // 鼠标移动（下一个移动事件就覆盖了）和麦克风音频（少一帧不影响识别）。
        // 按下/抬起/按键/文字/VOICE_STOP 一律不能丢 —— 丢了就是「松手了电脑还按着」。
        val droppable = (type == MsgType.MOUSE && payload.size >= 5 && payload[4] == 0.toByte()) ||
                type == MsgType.VOICE_AUDIO

        synchronized(outLock) {
            // 移动事件可以合并：手指滑动一秒能产生上百条，全发出去只会把队列堵死，
            // 而远端真正需要的只是最后一个位置。
            if (droppable && type == MsgType.MOUSE) {
                val last = outQueue.lastOrNull()
                if (last != null && last.type == MsgType.MOUSE &&
                    last.payload.size >= 5 && last.payload[4] == 0.toByte()
                ) {
                    outQueue.removeLast()
                }
            }

            while (outQueue.size >= MAX_QUEUE) {
                val idx = outQueue.indexOfFirst { it.droppable }
                if (idx < 0) break // 全是不能丢的，让它涨，溢出的风险比丢按键小
                outQueue.removeAt(idx)
            }
            outQueue.addLast(OutFrame(type, payload, droppable))
            outLock.notifyAll()
        }
    }

    private fun writerLoop() {
        try {
            while (running) {
                val item = synchronized(outLock) {
                    while (outQueue.isEmpty() && running) {
                        try {
                            outLock.wait(500)
                        } catch (_: InterruptedException) {
                            return
                        }
                    }
                    if (!running) return
                    outQueue.removeFirst()
                }

                val out = output ?: return
                synchronized(writeLock) {
                    out.writeFrame(item.type, item.payload)
                }
            }
        } catch (e: Exception) {
            Log.w(TAG, "write failed: ${e.message}")
            close("发送失败")
        }
    }

    fun sendMouse(nx: Int, ny: Int, action: Int, button: Int = 0) =
        send(MsgType.MOUSE, mousePayload(nx, ny, action, button))

    fun sendWheel(delta: Int) = send(MsgType.WHEEL, wheelPayload(delta))

    fun sendKey(vk: Int, down: Boolean) = send(MsgType.KEY, keyPayload(vk, down))

    fun sendText(text: String) {
        if (text.isBlank()) return
        send(MsgType.TEXT, text.toByteArray(Charsets.UTF_8))
    }

    /** 要一份当前电脑上的窗口清单，结果走 [Listener.onWindowList]。 */
    fun sendListWindows() = send(MsgType.LIST_WINDOWS, ByteArray(0))

    /** 把指定窗口提到前台。 */
    fun sendActivateWindow(hwnd: Long) = send(MsgType.ACTIVATE_WINDOW, activateWindowPayload(hwnd))

    /**
     * 通知被控端开始识别。
     * source = "phone" 表示音频由手机麦克风采集，随后的 VOICE_AUDIO 包就是 PCM；
     * 传 "pc" 则让电脑用本机麦克风。
     */
    fun sendVoiceStart(source: String = "phone") =
        send(MsgType.VOICE_START, source.toByteArray(Charsets.UTF_8))

    /**
     * 上传一块 PCM（16k / mono / s16le，100ms = 3200 字节）。
     * 只入队，真正的写由写线程做——录音线程绝不能直接碰 socket。
     */
    fun sendVoiceAudio(pcm: ByteArray) {
        if (pcm.isEmpty()) return
        send(MsgType.VOICE_AUDIO, pcm)
    }

    fun sendVoiceStop() = send(MsgType.VOICE_STOP, ByteArray(0))

    fun sendPing() = send(MsgType.PING, pingPayload(SystemClock.elapsedRealtime()))

    fun close(reason: String = "已断开") {
        if (!running) return
        running = false

        synchronized(this) {
            h264?.release()
            h264 = null
            videoSurface = null
            gotFirstIdr = false

            // 播放器握着一条 AudioTrack 和一条线程，断线必须放掉；
            // 重连时反正会按新握手的参数重新建
            audio?.release()
            audio = null
            audioSr = 0
        }

        synchronized(outLock) {
            outQueue.clear()
            outLock.notifyAll()
        }

        try { socket?.close() } catch (_: Exception) { }
        socket = null
        output = null

        // 还没上屏的那一帧也要收回来，不然它会跟着连接一起泄漏
        synchronized(frameLock) {
            pendingFrame?.let { offerFrame(it) }
            pendingFrame = null
        }

        synchronized(poolLock) {
            pool.forEach { if (!it.isRecycled) it.recycle() }
            pool.clear()
        }

        main.post { listener.onClosed(reason) }
    }
}
