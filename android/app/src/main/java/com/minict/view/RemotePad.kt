package com.minict.view

import android.content.Context
import android.graphics.Typeface
import android.graphics.drawable.GradientDrawable
import android.graphics.drawable.StateListDrawable
import android.text.TextUtils
import android.util.AttributeSet
import android.util.TypedValue
import android.view.Gravity
import android.view.MotionEvent
import android.view.View
import android.widget.FrameLayout
import android.widget.LinearLayout
import android.widget.TextView
import androidx.appcompat.app.AlertDialog
import com.minict.input.KeyAction
import com.minict.input.KeyActions
import com.minict.input.KeyMapStore
import com.minict.input.KeyPickerDialog
import kotlin.math.hypot

/**
 * 悬浮键位面板。
 *
 * 老版本是两条贯穿屏幕宽度的横条，正好压住桌面最上面和最下面两指宽的区域，
 * 那里的东西永远点不着。现在视频铺满全屏，控制区只是一张能拖动、能收起的卡片：
 * 收起时是一个 52dp 的圆钮，不占任何桌面像素；展开后也只盖住自己那一小块。
 *
 * 卡片内部照小米遥控器排：方向盘 + OK、返回 / 主页 / 菜单 / 音量，
 * 下面 2×4 个功能键。**每个键都能长按改成任意动作**（回车、删除、组合键、媒体键）。
 */
class RemotePad @JvmOverloads constructor(
    context: Context,
    attrs: AttributeSet? = null
) : LinearLayout(context, attrs) {

    companion object {
        private const val SLOT_COUNT = KeyMapStore.SLOT_COUNT
        private const val CARD_W = 212
        private const val HANDLE = 52

        private const val C_BG = 0xF215151B.toInt()
        private const val C_STROKE = 0x5952525B
        private const val C_KEY = 0xFF2A2A33.toInt()
        private const val C_KEY_PRESS = 0xFF4B5563.toInt()
        private const val C_TEXT = 0xFFE4E4E7.toInt()
        private const val C_DIM = 0xFF9CA3AF.toInt()
    }

    // ---- 对外回调 ----

    /** 按下一个已映射的键。 */
    var keyHandler: ((KeyAction) -> Unit)? = null

    /** 工具行：keyboard / switch / disconnect。 */
    var toolHandler: ((String) -> Unit)? = null

    /** 按下语音键，返回 true 表示真的开始录音了（没权限 / 没连接时返回 false）。 */
    var voiceDown: (() -> Boolean)? = null

    /** 松开语音键。 */
    var voiceUp: (() -> Unit)? = null

    // ---- 内部 ----

    private val store = KeyMapStore(context)
    private val slotViews = arrayOfNulls<TextView>(SLOT_COUNT)

    private lateinit var card: LinearLayout
    private lateinit var handle: TextView
    private lateinit var titleView: TextView
    private lateinit var statsView: TextView
    private lateinit var voiceBtn: TextView

    private val compact = context.resources.configuration.screenHeightDp < 660
    private val dpadSize = if (compact) 136 else 156

    private var expandedState = false
    private var voiceHeld = false

    // 拖动
    private var dragging = false
    private var allowDrag = false
    private var dragStartRawX = 0f
    private var dragStartRawY = 0f
    private var dragOriginX = 0f
    private var dragOriginY = 0f
    private val dragSlop = dp(8)

    // 闲置半透明
    private val fadeOut = Runnable { animate().alpha(0.32f).setDuration(240).start() }

    init {
        orientation = VERTICAL
        clipChildren = false
        clipToPadding = false

        card = LinearLayout(context).apply {
            orientation = VERTICAL
            background = shape(C_BG, dp(18), 1, C_STROKE)
            setPadding(dp(10), dp(7), dp(10), dp(10))
            elevation = dp(12).toFloat()
        }
        addView(card, LayoutParams(dp(CARD_W), LayoutParams.WRAP_CONTENT))

        buildHeader()
        buildDpad()
        buildGrid()
        buildHint()
        buildTools()

        handle = TextView(context).apply {
            text = "☰"
            gravity = Gravity.CENTER
            setTextColor(C_TEXT)
            setTextSize(TypedValue.COMPLEX_UNIT_SP, 19f)
            background = shape(0xE615151B.toInt(), dp(26), 1, C_STROKE)
            elevation = dp(12).toFloat()
            isClickable = true
            setOnClickListener { setExpanded(true) }
        }
        addView(handle, LayoutParams(dp(HANDLE), dp(HANDLE)))

        refreshLabels()
        applyState(store.isOpen, persist = false)
    }

    // ---- 构建 ----

    private fun buildHeader() {
        val row = LinearLayout(context).apply {
            orientation = HORIZONTAL
            gravity = Gravity.CENTER_VERTICAL
        }

        val col = LinearLayout(context).apply { orientation = VERTICAL }
        titleView = TextView(context).apply {
            text = "电脑 ▾"
            setTextColor(C_TEXT)
            setTextSize(TypedValue.COMPLEX_UNIT_SP, 13f)
            typeface = Typeface.DEFAULT_BOLD
            maxLines = 1
            ellipsize = TextUtils.TruncateAt.END
            isClickable = true
            // 点设备名换机器——这是最符合直觉的位置，工具行那一格就能腾给「窗口」了
            setOnClickListener { toolHandler?.invoke("switch") }
            // 键位改乱了总要有个一键回退的地方
            setOnLongClickListener {
                showMapMenu()
                true
            }
        }
        statsView = TextView(context).apply {
            text = "连接中…"
            setTextColor(C_DIM)
            setTextSize(TypedValue.COMPLEX_UNIT_SP, 10f)
            maxLines = 1
            ellipsize = TextUtils.TruncateAt.END
        }
        col.addView(titleView)
        col.addView(statsView)
        row.addView(col, LinearLayout.LayoutParams(0, LinearLayout.LayoutParams.WRAP_CONTENT, 1f))

        val collapse = TextView(context).apply {
            text = "—"
            gravity = Gravity.CENTER
            setTextColor(C_DIM)
            setTextSize(TypedValue.COMPLEX_UNIT_SP, 14f)
            isClickable = true
            setOnClickListener { setExpanded(false) }
        }
        row.addView(collapse, LinearLayout.LayoutParams(dp(32), dp(28)))

        card.addView(row, LinearLayout.LayoutParams(
            LinearLayout.LayoutParams.MATCH_PARENT, dp(34)
        ))
    }

    private fun buildDpad() {
        val pad = FrameLayout(context)
        val lp = LinearLayout.LayoutParams(dp(dpadSize), dp(dpadSize))
        lp.gravity = Gravity.CENTER_HORIZONTAL
        lp.topMargin = dp(4)
        card.addView(pad, lp)

        val armW = dp(if (compact) 48 else 54)
        val armH = dp(if (compact) 40 else 46)
        // 左右两格放的是「切窗 / 反切」，两个字，得比方向键宽一点
        val thin = dp(if (compact) 40 else 46)

        slotViews[0] = addArm(pad, "↑", Gravity.TOP or Gravity.CENTER_HORIZONTAL, armW, thin)
        slotViews[1] = addArm(pad, "↓", Gravity.BOTTOM or Gravity.CENTER_HORIZONTAL, armW, thin)
        slotViews[2] = addArm(pad, "←", Gravity.START or Gravity.CENTER_VERTICAL, thin, armH)
        slotViews[3] = addArm(pad, "→", Gravity.END or Gravity.CENTER_VERTICAL, thin, armH)

        val okSize = dp(if (compact) 50 else 56)
        val ok = keyButton("OK", dp(2), okSize, round = true, accent = true)
        ok.layoutParams = FrameLayout.LayoutParams(okSize, okSize, Gravity.CENTER)
        pad.addView(ok)
        slotViews[4] = ok
    }

    private fun addArm(
        parent: FrameLayout,
        text: String,
        gravity: Int,
        w: Int,
        h: Int
    ): TextView {
        val v = keyButton(text, dp(2), h, round = false)
        parent.addView(v, FrameLayout.LayoutParams(w, h, gravity))
        return v
    }

    private fun buildGrid() {
        val grid = LinearLayout(context).apply { orientation = VERTICAL }
        val lp = LinearLayout.LayoutParams(
            LinearLayout.LayoutParams.MATCH_PARENT, LinearLayout.LayoutParams.WRAP_CONTENT
        )
        lp.topMargin = dp(9)
        card.addView(grid, lp)

        val rowH = dp(if (compact) 30 else 38)
        val gap = dp(if (compact) 4 else 6)

        for (row in 0 until 3) {
            val rowLayout = LinearLayout(context).apply { orientation = HORIZONTAL }
            for (col in 0 until 4) {
                val index = 5 + row * 4 + col
                val v = keyButton("", dp(2), rowH, round = false)
                val clp = LinearLayout.LayoutParams(0, rowH, 1f)
                if (col > 0) clp.marginStart = gap
                rowLayout.addView(v, clp)
                slotViews[index] = v
            }
            val rlp = LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT, LinearLayout.LayoutParams.WRAP_CONTENT
            )
            if (row > 0) rlp.topMargin = gap
            grid.addView(rowLayout, rlp)
        }
    }

    private fun buildHint() {
        val hint = TextView(context).apply {
            text = "点设备名换机器 · 长按按键改映射"
            setTextColor(0xFF6B7280.toInt())
            setTextSize(TypedValue.COMPLEX_UNIT_SP, 9f)
            gravity = Gravity.CENTER_HORIZONTAL
        }
        val lp = LinearLayout.LayoutParams(
            LinearLayout.LayoutParams.MATCH_PARENT, LinearLayout.LayoutParams.WRAP_CONTENT
        )
        lp.topMargin = dp(8)
        card.addView(hint, lp)
    }

    private fun buildTools() {
        val row = LinearLayout(context).apply { orientation = HORIZONTAL }
        val lp = LinearLayout.LayoutParams(
            LinearLayout.LayoutParams.MATCH_PARENT, dp(38)
        )
        lp.topMargin = dp(7)
        card.addView(row, lp)

        // 「切换」挪到了标题栏（点设备名换机器），这一格让给「窗口」：
        // 拉清单点选比盲切 Alt+Tab 准得多，是这里最该有的一个入口。
        val names = listOf("键盘", "语音", "窗口", "断开")
        val ids = listOf("keyboard", "voice", "windows", "disconnect")

        names.forEachIndexed { i, name ->
            val v = TextView(context).apply {
                text = name
                gravity = Gravity.CENTER
                setTextColor(if (ids[i] == "disconnect") 0xFFFCA5A5.toInt() else C_TEXT)
                setTextSize(TypedValue.COMPLEX_UNIT_SP, 11f)
                background = stateShape(0x00000000, 0x33FFFFFF, dp(9), 0x3FFFFFFF)
                isClickable = true
            }
            val clp = LinearLayout.LayoutParams(0, LinearLayout.LayoutParams.MATCH_PARENT, 1f)
            if (i > 0) clp.marginStart = dp(6)
            row.addView(v, clp)

            if (ids[i] == "voice") {
                voiceBtn = v
                installVoiceTouch()
            } else {
                v.setOnClickListener { toolHandler?.invoke(ids[i]) }
            }
        }
    }

    /**
     * 按住说话：按下先问一声能不能录（权限、连接），能录才做视觉反馈。
     * 录音是由电脑端识别的，这里只管采集和上传。
     */
    private fun installVoiceTouch() {
        voiceBtn.setOnTouchListener { v, event ->
            when (event.actionMasked) {
                MotionEvent.ACTION_DOWN -> {
                    voiceHeld = voiceDown?.invoke() == true
                    if (voiceHeld) {
                        v.background = shape(0xFF2563EB.toInt(), dp(9), 0, 0)
                        (v as TextView).text = "松开"
                    }
                    true
                }

                MotionEvent.ACTION_UP, MotionEvent.ACTION_CANCEL -> {
                    if (voiceHeld) {
                        voiceHeld = false
                        voiceUp?.invoke()
                        (v as TextView).text = "语音"
                        v.background = stateShape(0x00000000, 0x33FFFFFF, dp(9), 0x3FFFFFFF)
                    }
                    true
                }

                else -> false
            }
        }
    }

    // ---- 键位 ----

    fun refreshLabels() {
        val ids = store.slotIds()
        for (i in 0 until SLOT_COUNT) {
            val view = slotViews[i] ?: continue
            val action = KeyActions.byId(ids[i])
            if (action == null) {
                view.visibility = View.INVISIBLE
                view.tag = null
                continue
            }
            view.visibility = View.VISIBLE
            view.text = action.label
            view.tag = action

            view.setOnClickListener {
                val a = view.tag as? KeyAction ?: return@setOnClickListener
                keyHandler?.invoke(a)
            }
            view.setOnLongClickListener {
                openPicker(i)
                true
            }
        }
    }

    private fun openPicker(index: Int) {
        KeyPickerDialog.show(context, "第 ${index + 1} 个键", store.slotIds()[index]) { id ->
            store.setSlot(index, id)
            refreshLabels()
            armIdle()
        }
    }

    fun resetKeyMap() {
        store.resetSlots()
        refreshLabels()
    }

    private fun showMapMenu() {
        AlertDialog.Builder(context)
            .setTitle("键位设置")
            .setMessage("长按任意按键可以改成别的动作，支持回车、删除、组合键和媒体键。\n\n拖动标题栏可以移动面板，点「—」收起。")
            .setPositiveButton("恢复默认") { _, _ -> resetKeyMap() }
            .setNegativeButton("关闭", null)
            .show()
    }

    // ---- 状态 ----

    fun setDeviceName(name: String) {
        titleView.text = "$name ▾"
    }

    fun setStats(text: String) {
        statsView.text = text
    }

    // ---- 展开 / 收起 ----

    val isExpanded: Boolean get() = expandedState

    fun setExpanded(open: Boolean, persist: Boolean = true) {
        applyState(open, persist)
    }

    private fun applyState(open: Boolean, persist: Boolean) {
        expandedState = open
        card.visibility = if (open) View.VISIBLE else View.GONE
        handle.visibility = if (open) View.GONE else View.VISIBLE
        if (persist) store.isOpen = open
        alpha = 1f
        // 尺寸变了要重新夹回屏幕内，否则展开时可能一半在屏幕外
        post { clampIntoParent() }
        if (open) armIdle()
    }

    /** 3.5 秒没人碰就把面板压到 32% 透明，隔着它也能看清桌面。 */
    fun armIdle() {
        removeCallbacks(fadeOut)
        if (alpha < 1f) animate().alpha(1f).setDuration(120).start()
        if (expandedState) postDelayed(fadeOut, 3500)
    }

    /** 面板宽度/高度定下来之后再摆位置。第一次启动默认贴右边、靠上一点。 */
    fun restorePosition() {
        post { restoreNow() }
    }

    private var positionRestored = false

    private fun restoreNow() {
        if (positionRestored) return
        val parentView = parent as? View ?: return
        val pw = parentView.width
        val ph = parentView.height
        if (pw == 0 || ph == 0) return

        positionRestored = true

        val sx = store.x
        val sy = store.y
        if (sx < 0 || sy < 0) {
            translationX = (pw - width - dp(6)).toFloat()
            translationY = (ph * 0.28f)
        } else {
            translationX = sx.toFloat()
            translationY = sy.toFloat()
        }
        clampIntoParent()
    }

    /**
     * onCreate 里 post 出来的位置恢复可能早于第一次布局（那时父容器还是 0 宽），
     * 所以在尺寸变化时再试一次。
     */
    override fun onSizeChanged(w: Int, h: Int, oldw: Int, oldh: Int) {
        super.onSizeChanged(w, h, oldw, oldh)
        post { restoreNow() }
    }

    private fun clampIntoParent() {
        val parentView = parent as? View ?: return
        val pw = parentView.width
        val ph = parentView.height
        if (pw == 0 || ph == 0) return
        val maxX = (pw - width).coerceAtLeast(0)
        val maxY = (ph - height).coerceAtLeast(0)
        translationX = translationX.coerceIn(0f, maxX.toFloat())
        translationY = translationY.coerceIn(0f, maxY.toFloat())
    }

    // ---- 拖动 ----

    override fun dispatchTouchEvent(ev: MotionEvent): Boolean {
        if (ev.actionMasked == MotionEvent.ACTION_DOWN) armIdle()
        return super.dispatchTouchEvent(ev)
    }

    /**
     * 拖动只在「收起时的圆钮」和「展开时的标题栏」上生效。
     * 如果整个卡片都能拖，按按键时手指一抖就会变成拖面板。
     */
    override fun onInterceptTouchEvent(ev: MotionEvent): Boolean {
        when (ev.actionMasked) {
            MotionEvent.ACTION_DOWN -> {
                dragStartRawX = ev.rawX
                dragStartRawY = ev.rawY
                dragOriginX = translationX
                dragOriginY = translationY
                dragging = false
                allowDrag = !expandedState || ev.y <= dp(40)
            }

            MotionEvent.ACTION_MOVE -> {
                if (!allowDrag) return false
                val dx = ev.rawX - dragStartRawX
                val dy = ev.rawY - dragStartRawY
                if (!dragging && hypot(dx, dy) > dragSlop) {
                    dragging = true
                    parent?.requestDisallowInterceptTouchEvent(true)
                    return true
                }
            }
        }
        return false
    }

    override fun onTouchEvent(ev: MotionEvent): Boolean {
        when (ev.actionMasked) {
            MotionEvent.ACTION_MOVE -> {
                if (!dragging) return super.onTouchEvent(ev)
                val parentView = parent as? View
                if (parentView != null) {
                    val maxX = (parentView.width - width).coerceAtLeast(0).toFloat()
                    val maxY = (parentView.height - height).coerceAtLeast(0).toFloat()
                    translationX = (dragOriginX + ev.rawX - dragStartRawX).coerceIn(0f, maxX)
                    translationY = (dragOriginY + ev.rawY - dragStartRawY).coerceIn(0f, maxY)
                }
                return true
            }

            MotionEvent.ACTION_UP, MotionEvent.ACTION_CANCEL -> {
                if (dragging) {
                    dragging = false
                    store.x = translationX.toInt()
                    store.y = translationY.toInt()
                    armIdle()
                }
                return true
            }
        }
        return super.onTouchEvent(ev)
    }

    // ---- 画小工具 ----

    private fun dp(v: Int): Int = (v * resources.displayMetrics.density).toInt()

    private fun shape(color: Int, radius: Int, strokeW: Int, strokeColor: Int): GradientDrawable =
        GradientDrawable().apply {
            setColor(color)
            cornerRadius = radius.toFloat()
            if (strokeW > 0) setStroke(strokeW, strokeColor)
        }

    private fun stateShape(normal: Int, pressed: Int, radius: Int, strokeColor: Int): StateListDrawable =
        StateListDrawable().apply {
            addState(intArrayOf(android.R.attr.state_pressed), shape(pressed, radius, if (strokeColor != 0) 1 else 0, strokeColor))
            addState(intArrayOf(), shape(normal, radius, if (strokeColor != 0) 1 else 0, strokeColor))
        }

    private fun keyButton(text: String, minWidth: Int, height: Int, round: Boolean, accent: Boolean = false): TextView =
        TextView(context).apply {
            this.text = text
            gravity = Gravity.CENTER
            setTextColor(if (accent) 0xFF0B0B0E.toInt() else C_TEXT)
            setTextSize(TypedValue.COMPLEX_UNIT_SP, 12f)
            setAutoSizeTextTypeUniformWithConfiguration(7, 12, 1, TypedValue.COMPLEX_UNIT_SP)
            val radius = if (round) height / 2 else dp(if (compact) 8 else 9)
            background = stateShape(
                normal = if (accent) 0xFFE4E4E7.toInt() else C_KEY,
                pressed = if (accent) 0xFFFFFFFF.toInt() else C_KEY_PRESS,
                radius = radius,
                strokeColor = if (accent) 0 else 0x33FFFFFF
            )
            isClickable = true
            setPadding(minWidth, 0, minWidth, 0)
        }
}
