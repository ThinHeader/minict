package com.minict.view

import android.annotation.SuppressLint
import android.content.Context
import android.graphics.Bitmap
import android.graphics.Canvas
import android.graphics.Color
import android.graphics.Paint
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

    private var downX = 0f
    private var downY = 0f
    private var lastScrollY = 0f
    private var moved = false
    private var multiTouch = false
    private var wheelAccum = 0f
    private var pendingRightClick = false

    private val touchSlop = (8 * resources.displayMetrics.density).toInt()

    private val longPressRunnable = Runnable {
        if (!moved && !multiTouch) {
            val point = mapPoint(downX, downY) ?: return@Runnable
            pendingRightClick = true
            inputListener?.onMouse(point[0], point[1], 1, 1)
            inputListener?.onMouse(point[0], point[1], 2, 1)
            pendingRightClick = false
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
        canvas.drawColor(Color.BLACK)
        val bitmap = frame ?: return
        if (bitmap.isRecycled) return
        computeDst(bitmap.width, bitmap.height)
        canvas.drawBitmap(bitmap, null, dst, paint)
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

    private fun mapPoint(x: Float, y: Float): IntArray? {
        if (dst.isEmpty) {
            frame?.let { computeDst(it.width, it.height) }
        }
        if (dst.isEmpty) return null
        val nx = ((x - dst.left) / dst.width() * 65535f).toInt().coerceIn(0, 65535)
        val ny = ((y - dst.top) / dst.height() * 65535f).toInt().coerceIn(0, 65535)
        return intArrayOf(nx, ny)
    }

    @SuppressLint("ClickableViewAccessibility")
    override fun onTouchEvent(event: MotionEvent): Boolean {
        if (frame == null) return false

        when (event.actionMasked) {
            MotionEvent.ACTION_DOWN -> {
                downX = event.x
                downY = event.y
                lastScrollY = event.y
                moved = false
                multiTouch = false
                wheelAccum = 0f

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
                    mapPoint(event.x, event.y)?.let {
                        inputListener?.onMouse(it[0], it[1], 0, 0)
                    }
                }
                return true
            }

            MotionEvent.ACTION_UP -> {
                removeCallbacks(longPressRunnable)
                if (!moved && !multiTouch) {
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
                return true
            }
        }
        return super.onTouchEvent(event)
    }

    override fun onDetachedFromWindow() {
        removeCallbacks(longPressRunnable)
        frame?.let { if (!it.isRecycled) it.recycle() }
        frame = null
        super.onDetachedFromWindow()
    }
}
