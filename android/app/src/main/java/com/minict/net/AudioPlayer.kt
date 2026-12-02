package com.minict.net

import android.media.AudioAttributes
import android.media.AudioFormat
import android.media.AudioManager
import android.media.AudioTrack
import android.util.Log
import java.util.concurrent.Executors

/**
 * 电脑声音的播放端。
 *
 * 电脑端 WASAPI loopback 每 40ms 推一包 s16le PCM，采样率/声道数以握手
 * "audio" 字段为准（一般是 48000/2）。写到 AudioTrack 的活不能在接收线程
 * 上干 —— write(BLOCKING) 一旦阻塞，心跳、触摸回执全都被堵在后面。
 * 所以 feed() 只是把数据丢进单线程队列，真正写 AudioTrack 的是这条专用线程。
 *
 * 缓冲刻意压得很小（约 230ms）：远控里声音晚半秒比断一下更难受。
 * 网络一堵，电脑端会自己丢包（队列里音频超过 4 个就丢新的），
 * 手机端这里的表现就是偶尔出声断一下，但永远不会越听越晚。
 */
class AudioPlayer(private val sampleRate: Int, private val channels: Int) {

    companion object {
        private const val TAG = "MinictAudio"
    }

    private val executor = Executors.newSingleThreadExecutor { r ->
        Thread(r, "minict-audio").apply { isDaemon = true }
    }

    @Volatile
    private var released = false

    private var track: AudioTrack? = null

    /** 收到的总字节数，给面板的流量统计用 */
    @Volatile
    var bytesReceived: Long = 0
        private set

    private fun ensureTrack(): AudioTrack? {
        if (released) return null
        track?.let { return it }

        val channelMask =
            if (channels == 1) AudioFormat.CHANNEL_OUT_MONO
            else AudioFormat.CHANNEL_OUT_STEREO

        // 6 个包的缓冲（40ms × 6 ≈ 240ms）：再小就会在调度抖动时 UNDERFLOW 出杂音
        val minBuf = AudioTrack.getMinBufferSize(
            sampleRate, channelMask, AudioFormat.ENCODING_PCM_16BIT
        )
        val bufSize = maxOf(minBuf, 7680 * 6)

        return try {
            val t = AudioTrack(
                AudioAttributes.Builder()
                    .setUsage(AudioAttributes.USAGE_MEDIA)
                    .setContentType(AudioAttributes.CONTENT_TYPE_MUSIC)
                    .build(),
                AudioFormat.Builder()
                    .setSampleRate(sampleRate)
                    .setEncoding(AudioFormat.ENCODING_PCM_16BIT)
                    .setChannelMask(channelMask)
                    .build(),
                bufSize,
                AudioTrack.MODE_STREAM,
                AudioManager.AUDIO_SESSION_ID_GENERATE
            )
            t.play()
            track = t
            t
        } catch (e: Exception) {
            Log.w(TAG, "AudioTrack 建不起来: ${e.message}")
            null
        }
    }

    /** 在调用方线程（网络接收线程）上执行：只入队，不碰 AudioTrack。 */
    fun feed(pcm: ByteArray) {
        if (released || pcm.isEmpty()) return
        bytesReceived += pcm.size
        executor.execute {
            if (released) return@execute
            val t = ensureTrack() ?: return@execute
            try {
                t.write(pcm, 0, pcm.size, AudioTrack.WRITE_BLOCKING)
            } catch (e: Exception) {
                Log.w(TAG, "write: ${e.message}")
            }
        }
    }

    fun release() {
        if (released) return
        released = true
        executor.execute {
            try {
                track?.stop()
                track?.release()
            } catch (_: Exception) {
            }
            track = null
        }
        executor.shutdown()
    }
}
