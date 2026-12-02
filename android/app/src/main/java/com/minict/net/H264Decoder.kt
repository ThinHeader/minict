package com.minict.net

import android.media.MediaCodec
import android.media.MediaFormat
import android.util.Log
import android.view.Surface
import java.nio.ByteBuffer

/**
 * H.264 解码：MediaCodec 直接渲染到 SurfaceView 的 Surface。
 *
 * 不走「解成 Bitmap 再画」那条路：1080p 的 YUV→RGB 转换在手机上要 15–30ms，
 * 比解码本身还贵，而且每帧要分配 8MB。交给 GPU 合成，一帧的代价接近零。
 *
 * 输入是 Annex B（带 00 00 01 起始码），和电脑端编码器的输出格式一致。
 * 首帧要先扒出 SPS/PPS 填进 csd-0 / csd-1 —— 有些设备的解码器不看流里的
 * 参数集，只认 configure 时给的 csd，缺了就直接黑屏。
 */
class H264Decoder(private val surface: Surface) {

    companion object {
        private const val TAG = "MinictH264"
        private const val FRAME_US = 33_333L
        private const val TIMEOUT_US = 8_000L
    }

    private var codec: MediaCodec? = null
    private val info = MediaCodec.BufferInfo()
    private var ptsUs = 0L
    private var framesIn = 0
    private var framesOut = 0
    private var firstPtsUs = 0L
    private var lastOutputUs = 0L

    /** 收到的帧数 / 渲染出的帧数，界面上用来判断「是不是解不出来」。 */
    val decoded: Int get() = framesOut

    fun configure(width: Int, height: Int, sps: ByteArray?, pps: ByteArray?): Boolean {
        release()
        return try {
            // 编码器要求宽高偶数；畸形数据直接放弃，别让 MediaCodec 抛到接收线程上
            val w = Math.max(16, width and 1.inv())
            val h = Math.max(16, height and 1.inv())

            val format = MediaFormat.createVideoFormat(MediaFormat.MIMETYPE_VIDEO_AVC, w, h)
            if (sps != null) format.setByteBuffer("csd-0", ByteBuffer.wrap(sps))
            if (pps != null) format.setByteBuffer("csd-1", ByteBuffer.wrap(pps))
            // 低延迟：不给解码器攒帧的余地
            format.setInteger(MediaFormat.KEY_MAX_INPUT_SIZE, w * h)

            val c = MediaCodec.createDecoderByType(MediaFormat.MIMETYPE_VIDEO_AVC)
            c.configure(format, surface, null, 0)
            // 让解码器自己保持宽高比，而不是把画面硬铺满 Surface。
            // 正常情况下 SurfaceView 已经被调用方调成同样的比例（这时这一行等于
            // 没作用），但它能兜住布局还没算完就来了第一帧的情况，避免闪一下变形。
            try {
                c.setVideoScalingMode(MediaCodec.VIDEO_SCALING_MODE_SCALE_TO_FIT)
            } catch (e: Exception) {
                Log.w(TAG, "setVideoScalingMode: ${e.message}")
            }
            c.start()

            codec = c
            ptsUs = 0
            framesIn = 0
            framesOut = 0
            firstPtsUs = 0
            true
        } catch (e: Exception) {
            Log.w(TAG, "configure failed: ${e.message}")
            false
        }
    }

    /**
     * 送一个 access unit 进去。payload 里可能同时含 SPS/PPS/SEI/IDR，
     * MediaCodec 能自己顺着起始码切开，不需要我们拆。
     */
    fun feed(payload: ByteArray) {
        val c = codec ?: return
        try {
            var offset = 0
            while (offset < payload.size) {
                val inIndex = c.dequeueInputBuffer(TIMEOUT_US)
                if (inIndex < 0) {
                    // 输入队列满：先排掉已解好的，下次再试，别在这卡住接收线程
                    drain()
                    return
                }
                val buf = c.getInputBuffer(inIndex) ?: return
                buf.clear()

                val n = minOf(buf.remaining(), payload.size - offset)
                buf.put(payload, offset, n)
                offset += n

                val last = offset >= payload.size
                // 一帧被拆成多段时要标 PARTIAL_FRAME，否则解码器把半帧当完整帧解，花屏
                c.queueInputBuffer(
                    inIndex, 0, buf.position(), ptsUs,
                    if (last) 0 else MediaCodec.BUFFER_FLAG_PARTIAL_FRAME
                )
                if (last) {
                    ptsUs += FRAME_US
                    framesIn++
                }
            }
            drain()
        } catch (e: Exception) {
            Log.w(TAG, "feed: ${e.message}")
        }
    }

    private fun drain() {
        val c = codec ?: return
        while (true) {
            val outIndex = c.dequeueOutputBuffer(info, 0)
            if (outIndex >= 0) {
                // true = 立刻交给 SurfaceFlinger，不等 vsync 对齐
                c.releaseOutputBuffer(outIndex, true)
                framesOut++
                lastOutputUs = System.currentTimeMillis()
            } else if (outIndex == MediaCodec.INFO_OUTPUT_FORMAT_CHANGED) {
                Log.d(TAG, "output format: ${c.outputFormat}")
            } else {
                break
            }
        }
    }

    /** 手机切后台回来时 Surface 可能已经失效，重建解码器。 */
    fun reset() {
        val wasConfigured = codec != null
        if (!wasConfigured) return
        release()
    }

    fun release() {
        try {
            codec?.stop()
        } catch (_: Exception) {
        }
        try {
            codec?.release()
        } catch (_: Exception) {
        }
        codec = null
    }
}

/** 从 Annex B 里扒 SPS(7) / PPS(8)，用于填 csd-0 / csd-1。 */
object AnnexB {
    fun split(data: ByteArray): List<ByteArray> {
        val starts = ArrayList<Int>()
        var i = 0
        while (i + 2 < data.size) {
            if (data[i] == 0.toByte() && data[i + 1] == 0.toByte() && data[i + 2] == 1.toByte()) {
                starts.add(i + 3)
                i += 3
            } else i++
        }
        if (starts.isEmpty()) return emptyList()
        val out = ArrayList<ByteArray>(starts.size)
        for (k in starts.indices) {
            val begin = starts[k]
            val end = if (k + 1 < starts.size) starts[k + 1] - 3 else data.size
            if (end > begin) out.add(data.copyOfRange(begin, end))
        }
        return out
    }

    fun find(data: ByteArray, nalType: Int): ByteArray? =
        split(data).firstOrNull { it.isNotEmpty() && (it[0].toInt() and 0x1F) == nalType }

    fun hasIdr(data: ByteArray): Boolean = find(data, 5) != null
}
