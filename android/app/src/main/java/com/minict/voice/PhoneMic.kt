package com.minict.voice

import android.annotation.SuppressLint
import android.media.AudioFormat
import android.media.AudioRecord
import android.media.MediaRecorder
import android.util.Log
import kotlin.concurrent.thread

/**
 * 手机麦克风采集。
 *
 * 16kHz / 单声道 / 16bit，每 100ms 回调一块（3200 字节）——正好是 sherpa-onnx
 * 流式模型的喂数据节奏，也是被控端 ProcessPcm 的粒度。
 *
 * 用 VOICE_RECOGNITION 音源而不是 MIC：系统会关掉大部分 AGC/降噪里对识别有害的部分，
 * 又保留基本的噪声抑制，比裸 MIC 识别率高一截。
 *
 * 注意：AudioRecord 必须在有 Looper 之外的工作线程启动，且读循环要一直跑，
 * 否则系统缓冲区满了会丢音。
 */
class PhoneMic(
    private val onChunk: (pcm: ByteArray, peak: Int, level: Int) -> Unit
) {
    companion object {
        private const val TAG = "MinictMic"
        const val SAMPLE_RATE = 16000

        /** 100ms = 1600 采样。 */
        private const val CHUNK_SAMPLES = SAMPLE_RATE / 10
    }

    private var record: AudioRecord? = null
    private var worker: Thread? = null

    @Volatile
    private var running = false

    /** start() 失败时的原因，直接给用户看。 */
    var startError: String? = null
        private set

    val isRunning: Boolean get() = running

    @SuppressLint("MissingPermission")
    fun start(): Boolean {
        if (running) return true
        startError = null

        val minBuf = AudioRecord.getMinBufferSize(
            SAMPLE_RATE,
            AudioFormat.CHANNEL_IN_MONO,
            AudioFormat.ENCODING_PCM_16BIT
        )
        if (minBuf <= 0) {
            startError = "这台手机不支持 16kHz 录音"
            return false
        }

        // 至少半秒缓冲，弱机型 getMinBufferSize 偏小会导致 read 阻塞后丢帧
        val bufSize = maxOf(minBuf * 2, SAMPLE_RATE)

        val rec = try {
            AudioRecord(
                MediaRecorder.AudioSource.VOICE_RECOGNITION,
                SAMPLE_RATE,
                AudioFormat.CHANNEL_IN_MONO,
                AudioFormat.ENCODING_PCM_16BIT,
                bufSize
            )
        } catch (e: Exception) {
            startError = "创建录音器失败：${e.message}"
            return false
        }

        if (rec.state != AudioRecord.STATE_INITIALIZED) {
            rec.release()
            startError = "录音器初始化失败（可能被其他应用占用）"
            return false
        }

        try {
            rec.startRecording()
        } catch (e: Exception) {
            rec.release()
            startError = "启动录音失败：${e.message}"
            return false
        }

        record = rec
        running = true

        worker = thread(name = "minict-mic") {
            val buf = ShortArray(CHUNK_SAMPLES)
            val bytes = ByteArray(CHUNK_SAMPLES * 2)

            while (running) {
                val n = try {
                    rec.read(buf, 0, buf.size)
                } catch (e: Exception) {
                    Log.w(TAG, "read failed: ${e.message}")
                    break
                }

                if (n <= 0) {
                    if (!running) break
                    // -6 (DEAD_OBJECT) 之类，设备被抢走了，别空转
                    Log.w(TAG, "read returned $n")
                    break
                }

                var peak = 0
                var sumSquares = 0L
                var k = 0
                for (i in 0 until n) {
                    val s = buf[i].toInt()
                    bytes[k++] = (s and 0xFF).toByte()
                    bytes[k++] = ((s shr 8) and 0xFF).toByte()

                    val abs = if (s < 0) -s else s
                    if (abs > peak) peak = abs
                    sumSquares += s.toLong() * s
                }

                val rms = Math.sqrt(sumSquares.toDouble() / n)
                val level = ((rms / 8000.0) * 100).toInt().coerceIn(0, 100)

                // 必须拷贝：bytes 会被下一轮覆盖，而发送队列是异步的
                onChunk(bytes.copyOf(k), peak, level)
            }

            Log.i(TAG, "mic loop ended")
        }

        Log.i(TAG, "started, bufSize=$bufSize")
        return true
    }

    /**
     * 停止采集，**立刻返回**。
     *
     * 之前是先 join(400) 等录音线程退出，再 release，最后才回到
     * RemoteActivity 去发 VOICE_STOP。结果是松手到「电脑开始识别」之间
     * 白等 100–400ms，用户完全不知道发生了什么。
     *
     * 现在顺序反过来：先让 read 立刻返回（stop 会让阻塞中的 read 退出），
     * 把收尾丢到后台线程。VOICE_STOP 可以马上出门。
     */
    fun stop() {
        if (!running) return
        running = false

        val rec = record
        val w = worker
        record = null
        worker = null

        // AudioRecord.stop() 是唯一能让阻塞在 read() 里的线程返回的官方手段，
        // 但它必须在 read 线程之外调用，而且要等线程真的退出才能 release。
        try { rec?.stop() } catch (_: Exception) { }

        thread(name = "minict-mic-stop") {
            try { w?.join(300) } catch (_: InterruptedException) { }
            try { rec?.release() } catch (_: Exception) { }
            Log.i(TAG, "stopped")
        }
    }
}
