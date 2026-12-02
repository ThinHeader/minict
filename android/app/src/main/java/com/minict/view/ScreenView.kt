package com.minict.view

import android.annotation.SuppressLint
import android.content.Context
import android.graphics.Bitmap
import android.graphics.Canvas
import android.graphics.Color
import android.graphics.Paint
import android.graphics.Path
import android.graphics.RectF
import android.util.AttributeSet
import android.view.MotionEvent
import android.view.View
import kotlin.math.abs
import kotlin.math.min

/**
 * 只负责画帧和把触摸换算成远端的归一化坐标。
 * 不做倍速和动画：远控要的是跟手，画面多顺滑都不如少 20ms 延迟。
 */
class ScreenView @JvmOverloads constructor(
    context: Context,
    attrs: AttributeSet? = null
) : View(context, attrs) {

    interface InputListener {
        fun onMouse(nx: Int, ny: Int, action: Int, button: Int)
        fun onWheel(delta: Int)
    }

    var inputListener: InputListener? = null

    /**
     * 旧帧交还回调。设置后不再自行 recycle，而是把位图还给解码池复用。
     * 不设就退化成原来的直接回收。
     */
    var frameRecycler: ((Bitmap) -> Unit)? = null

    private var frame: Bitmap? = null
    private val paint = Paint(Paint.FILTER_BITMAP_FLAG or Paint.DITHER_FLAG)
    private val dst = RectF()

    /**
     * H.264 直通模式：画面由底下的 SurfaceView 渲染，这一层退化成透明覆盖层，
     * 只负责画光标和接触摸。此时 frame 恒为 null，尺寸从握手信息来。
     */
    var externalVideo = false
    private var videoW = 0
    private var videoH = 0

    /** 握手给的画面尺寸。H.264 没有 Bitmap，触摸映射全靠它。 */
    fun setVideoSize(w: Int, h: Int) {
        videoW = w
        videoH = h
        if (frame == null && w > 0 && h > 0) {
            computeDst(w, h)
            invalidate()
        }
    }

    /** 清掉上一条连接留下的画面，避免换机时还显示旧桌面。 */
    fun clearVideo() {
        frame = null
        videoW = 0
        videoH = 0
        dst.setEmpty()
        invalidate()
    }

    private var downX = 0f
    private var downY = 0f
    private var lastScrollY = 0f
    private var moved = false
    private var multiTouch = false
    private var wheelAccum = 0f
    private var pendingRightClick = false
    private var longPressFired = false

    /** 按下落在黑边上，这段手势要整段丢掉 */
    private var tapOutside = false

    private val touchSlop = (8 * resources.displayMetrics.density).toInt()

    // ---- 本地光标 ----
    //
    // 抓屏是不带鼠标指针的（屏幕 DC 里没有硬件光标，DXGI 桌面帧里也没有），
    // 所以远端指针位置本来是"看不见"的：点完要等下一帧看到悬停效果才知道自己点在哪。
    // 这里在手指位置自己画一个箭头，按下即出现、跟手移动，等于白送一个即时反馈，
    // 不需要任何网络往返。
    private val cursorPaint = Paint(Paint.ANTI_ALIAS_FLAG).apply {
        style = Paint.Style.FILL
        color = Color.WHITE
    }
    private val cursorStroke = Paint(Paint.ANTI_ALIAS_FLAG).apply {
        style = Paint.Style.STROKE
        color = 0xB4000000.toInt()
        strokeWidth = 1.4f * resources.displayMetrics.density
        strokeJoin = Paint.Join.ROUND
    }
    private val cursorPath = Path()
    private var cursorX = Float.NaN
    private var cursorY = Float.NaN
    private var cursorAlpha = 0f
    private var cursorShown = false

    private val fadeCursor = object : Runnable {
        override fun run() {
            cursorAlpha -= 0.12f
            if (cursorAlpha <= 0f) {
                cursorAlpha = 0f
                cursorShown = false
                invalidateCursor()
                return
            }
            invalidateCursor()
            postDelayed(this, 28)
        }
    }

    private fun showCursor(x: Float, y: Float) {
        removeCallbacks(fadeCursor)
        cursorAlpha = 1f
        cursorShown = true
        moveCursor(x, y)
    }

    private fun moveCursor(x: Float, y: Float) {
        if (cursorShown && x == cursorX && y == cursorY) return
        invalidateCursor()
        cursorX = x
        cursorY = y
        invalidateCursor()
    }

    private fun hideCursorSoon() {
        removeCallbacks(fadeCursor)
        postDelayed(fadeCursor, 800)
    }

    /** 只重绘光标那一小块，别为了挪一个小箭头把整幅画面重画一遍。 */
    private fun invalidateCursor() {
        val d = resources.displayMetrics.density
        val pad = 2f * d
        val size = 22f * d
        if (!cursorX.isNaN() && !cursorY.isNaN()) {
            invalidate(
                (cursorX - pad).toInt(), (cursorY - pad).toInt(),
                (cursorX + size).toInt(), (cursorY + size).toInt()
            )
        }
    }

    private fun buildCursor(x: Float, y: Float) {
        val d = resources.displayMetrics.density
        cursorPath.reset()
        cursorPath.moveTo(x, y)
        cursorPath.lineTo(x, y + 17.5f * d)
        cursorPath.lineTo(x + 4.3f * d, y + 13.2f * d)
        cursorPath.lineTo(x + 6.9f * d, y + 19.0f * d)
        cursorPath.lineTo(x + 9.2f * d, y + 17.9f * d)
        cursorPath.lineTo(x + 6.7f * d, y + 12.3f * d)
        cursorPath.lineTo(x + 11.7f * d, y + 11.6f * d)
        cursorPath.close()
    }

    private val longPressRunnable = Runnable {
        if (!moved && !multiTouch) {
            val point = mapPoint(downX, downY) ?: return@Runnable
            // 标记「这一下已经用掉了」，抬手时不能再补一次左键。
            // 原来这里是 pendingRightClick = true 然后立刻 false，
            // 于是长按出右键菜单后手指一抬，又补了一个左键点击，
            // 正好点在刚弹出来的菜单第一项上 —— 用户看到的是
            // 「我什么都没点，它自己执行了一个命令」。
            longPressFired = true
            inputListener?.onMouse(point[0], point[1], 1, 1)
            inputListener?.onMouse(point[0], point[1], 2, 1)
        }
    }

    fun setFrame(bitmap: Bitmap) {
        val old = frame
        frame = bitmap
        if (old != null && old !== bitmap && !old.isRecycled) {
            val recycler = frameRecycler
            if (recycler != null) recycler(old) else old.recycle()
        }
        invalidate()
    }

    fun armRightClick() {
        pendingRightClick = true
    }

    override fun onDraw(canvas: Canvas) {
        val bitmap = frame
        if (bitmap != null && !bitmap.isRecycled) {
            canvas.drawColor(Color.BLACK)
            computeDst(bitmap.width, bitmap.height)
            canvas.drawBitmap(bitmap, null, dst, paint)
        } else if (!externalVideo) {
            // H.264 直通时这一层是透明的：背景由 SurfaceView 提供，
            // 这里铺黑会把画面盖住。
            canvas.drawColor(Color.BLACK)
        }
        drawCursor(canvas)
    }

    private fun drawCursor(canvas: Canvas) {
        if (!cursorShown || cursorX.isNaN() || cursorY.isNaN()) return
        buildCursor(cursorX, cursorY)
        val a = (cursorAlpha * 255).toInt().coerceIn(0, 255)

        cursorPaint.alpha = a
        cursorStroke.alpha = (a * 0.75f).toInt()
        canvas.drawPath(cursorPath, cursorPaint)
        canvas.drawPath(cursorPath, cursorStroke)
    }

    override fun onSizeChanged(w: Int, h: Int, oldw: Int, oldh: Int) {
        super.onSizeChanged(w, h, oldw, oldh)
        frame?.let { computeDst(it.width, it.height) }
    }

    private fun computeDst(w: Int, h: Int) {
        if (w <= 0 || h <= 0 || width == 0 || height == 0) return
        val scale = min(width.toFloat() / w, height.toFloat() / h)
        val dw = w * scale
        val dh = h * scale
        val left = (width - dw) / 2f
        val top = (height - dh) / 2f
        dst.set(left, top, left + dw, top + dh)
    }

    private fun ensureDst() {
        if (!dst.isEmpty) return
        val bmp = frame
        if (bmp != null) computeDst(bmp.width, bmp.height)
        else if (videoW > 0 && videoH > 0) computeDst(videoW, videoH)
    }

    private fun mapPoint(x: Float, y: Float): IntArray? {
        ensureDst()
        if (dst.isEmpty) return null
        val nx = ((x - dst.left) / dst.width() * 65535f).toInt().coerceIn(0, 65535)
        val ny = ((y - dst.top) / dst.height() * 65535f).toInt().coerceIn(0, 65535)
        return intArrayOf(nx, ny)
    }

    @SuppressLint("ClickableViewAccessibility")
    override fun onTouchEvent(event: MotionEvent): Boolean {
        if (frame == null && videoW <= 0) return false

        // 上一次按下落在黑边上：整段手势作废，连 UP 也不发。
        // 只拦 DOWN 是不够的 —— 代表我们有按下过却只收到抬起，那一下会把
        // 电脑上的键「补」上去，松手也释放不掉。
        if (tapOutside && event.actionMasked != MotionEvent.ACTION_DOWN) {
            if (event.actionMasked == MotionEvent.ACTION_UP ||
                event.actionMasked == MotionEvent.ACTION_CANCEL
            ) {
                tapOutside = false
            }
            return true
        }

        if (event.actionMasked == MotionEvent.ACTION_DOWN) {
            ensureDst()
            // 按比例显示后四周会留黑边，那不是电脑屏幕。
            // 点在黑边上照样发坐标的话，鼠标会被顶到屏幕边缘，一碰就是误操作。
            if (externalVideo && !dst.isEmpty && !dst.contains(event.x, event.y)) {
                tapOutside = true
                cursorShown = false
                invalidate()
                return true
            }
            tapOutside = false
        }

        when (event.actionMasked) {
            MotionEvent.ACTION_DOWN -> {
                downX = event.x
                downY = event.y
                lastScrollY = event.y
                moved = false
                multiTouch = false
                wheelAccum = 0f
                longPressFired = false
                showCursor(event.x, event.y)

                // 按下就先把光标移过去。等到抬起才移动的话，第一次点击会落在
                // 上一次手指的位置，表现为"点了没点中"。
                mapPoint(event.x, event.y)?.let {
                    inputListener?.onMouse(it[0], it[1], 0, 0)
                }

                if (!pendingRightClick) {
                    postDelayed(longPressRunnable, 520)
                }
                return true
            }

            MotionEvent.ACTION_POINTER_DOWN -> {
                removeCallbacks(longPressRunnable)
                multiTouch = true
                lastScrollY = event.getY(1)
                return true
            }

            MotionEvent.ACTION_MOVE -> {
                if (multiTouch && event.pointerCount >= 2) {
                    val y = event.getY(1)
                    wheelAccum += lastScrollY - y
                    lastScrollY = y
                    while (wheelAccum >= 26f) {
                        inputListener?.onWheel(120)
                        wheelAccum -= 26f
                    }
                    while (wheelAccum <= -26f) {
                        inputListener?.onWheel(-120)
                        wheelAccum += 26f
                    }
                } else {
                    if (abs(event.x - downX) > touchSlop || abs(event.y - downY) > touchSlop) {
                        moved = true
                        removeCallbacks(longPressRunnable)
                    }
                    moveCursor(event.x, event.y)
                    mapPoint(event.x, event.y)?.let {
                        inputListener?.onMouse(it[0], it[1], 0, 0)
                    }
                }
                return true
            }

            MotionEvent.ACTION_UP -> {
                removeCallbacks(longPressRunnable)
                moveCursor(event.x, event.y)
                hideCursorSoon()

                if (longPressFired) {
                    // 长按已经发过右键了，抬手什么都不发
                    longPressFired = false
                } else if (!moved && !multiTouch) {
                    mapPoint(event.x, event.y)?.let {
                        val button = if (pendingRightClick) 1 else 0
                        inputListener?.onMouse(it[0], it[1], 1, button)
                        inputListener?.onMouse(it[0], it[1], 2, button)
                    }
                    pendingRightClick = false
                }
                return true
            }

            MotionEvent.ACTION_CANCEL -> {
                removeCallbacks(longPressRunnable)
                pendingRightClick = false
                longPressFired = false
                hideCursorSoon()
                return true
            }
        }
        return super.onTouchEvent(event)
    }

    override fun onDetachedFromWindow() {
        removeCallbacks(longPressRunnable)
        removeCallbacks(fadeCursor)
        frame?.let { if (!it.isRecycled) it.recycle() }
        frame = null
        super.onDetachedFromWindow()
    }
}
