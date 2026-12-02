package com.minict.input

import android.content.Context

/**
 * 键位面板的落盘状态：16 个槽位各映射哪个动作、面板展开与否、拖到哪儿了。
 *
 * 存 id 不存 index —— 以后往目录里插新按键时，老用户的映射不会错位。
 */
class KeyMapStore(context: Context) {

    companion object {
        /** 4×4 平铺 = 16 个槽位。 */
        const val SLOT_COUNT = 16

        /**
         * 默认键位，顺序与界面一致（行优先）：
         *
         * ```
         * Esc   退格  回车  Del
         * ←     ↑     ↓     →
         * 复制  粘贴  剪切  撤销
         * 全选  保存  Tab   切窗
         * ```
         *
         * 方向键排成一行而不是摆成十字：远控里方向键是用来选字、翻页、菜单上下走的，
         * 一次只按一个，从来不需要「拇指压在中间四向推」那种遥控器手感，
         * 而十字要吃掉整整 150dp 的高度——那点高度现在给了语音条。
         */
        val DEFAULT_SLOTS = listOf(
            "esc", "backspace", "enter", "delete",
            "left", "up", "down", "right",
            "copy", "paste", "cut", "undo",
            "selectall", "save", "tab", "alttab"
        )

        private const val KEY_SLOTS = "slots_v2"
        private const val KEY_LAYOUT = "layout_v"
        private const val KEY_OPEN = "pad_open_v2"
        private const val KEY_X = "pad_x_v2"
        private const val KEY_Y = "pad_y_v2"
        private const val KEY_HINT = "pad_hint_v1"

        /**
         * 布局版本。面板重排过（方向盘 → 平铺），旧槽位和新槽位没有任何位置对应关系，
         * 硬迁移只会拼出一个谁也看不懂的键位表，所以直接换新默认。
         * 用户自己改过的映射确实会丢一次——这是重排的代价，长按标题可以随时重设。
         */
        private const val LAYOUT_VERSION = 2
    }

    private val sp = context.applicationContext.getSharedPreferences("minict_pad", Context.MODE_PRIVATE)

    fun slotIds(): List<String> {
        if (sp.getInt(KEY_LAYOUT, 1) < LAYOUT_VERSION) {
            sp.edit().putInt(KEY_LAYOUT, LAYOUT_VERSION).remove(KEY_SLOTS).apply()
            return DEFAULT_SLOTS
        }

        val raw = sp.getString(KEY_SLOTS, null) ?: return DEFAULT_SLOTS
        val parts = raw.split("|")
        return if (parts.size == SLOT_COUNT) parts else DEFAULT_SLOTS
    }

    fun setSlot(index: Int, id: String) {
        if (index !in 0 until SLOT_COUNT) return
        val list = slotIds().toMutableList()
        list[index] = id
        sp.edit().putString(KEY_SLOTS, list.joinToString("|")).apply()
    }

    fun resetSlots() {
        sp.edit()
            .remove(KEY_SLOTS)
            .putInt(KEY_LAYOUT, LAYOUT_VERSION)
            .apply()
    }

    var isOpen: Boolean
        get() = sp.getBoolean(KEY_OPEN, false)
        set(value) = sp.edit().putBoolean(KEY_OPEN, value).apply()

    /** 面板左上角位置（px）。-1 表示从没摆过，用默认位置。 */
    var x: Int
        get() = sp.getInt(KEY_X, -1)
        set(value) = sp.edit().putInt(KEY_X, value).apply()

    var y: Int
        get() = sp.getInt(KEY_Y, -1)
        set(value) = sp.edit().putInt(KEY_Y, value).apply()

    /** 首次进控制页提示一次「点圆钮展开面板」，之后就别再烦人了。 */
    var hintShown: Boolean
        get() = sp.getBoolean(KEY_HINT, false)
        set(value) = sp.edit().putBoolean(KEY_HINT, value).apply()
}
