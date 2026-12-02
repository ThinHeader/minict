package com.minict.input

import android.content.Context

/**
 * 键位面板的落盘状态：13 个槽位各映射哪个动作、面板展开与否、拖到哪儿了。
 *
 * 存 id 不存 index —— 以后往目录里插新按键时，老用户的映射不会错位。
 */
class KeyMapStore(context: Context) {

    companion object {
        /** 5 个方向盘槽位 + 3×4 网格 = 17。 */
        const val SLOT_COUNT = 17

        /**
         * 默认键位，顺序与界面一致：
         * 0–4 是方向盘（上 / 下 / 窗口列表 / 回上一个窗口 / 中间 OK），5–16 是下面 3×4 的功能键。
         *
         * 方向盘左右不放方向键而放切应用：远控时最常做的是在两三个窗口之间跳，
         * 方向键留在网格里（还能拿来选字、翻页）。
         *
         * 左边给「窗口列表」而不是 Alt+Tab：切换器在远端屏幕上一闪，
         * 手机这边根本看不清切到了哪个，拉清单点选才是一次到位。
         * 右边留 Alt+Tab，两个窗口来回倒的时候比开列表快。
         */
        val DEFAULT_SLOTS = listOf(
            "up", "down", "windowlist", "alttab", "enter",
            "copy", "paste", "cut", "undo",
            "selectall", "save", "esc", "backspace",
            "left", "right", "delete", "tab"
        )

        private const val KEY_SLOTS = "slots_v1"
        private const val KEY_OPEN = "pad_open_v1"
        private const val KEY_X = "pad_x_v1"
        private const val KEY_Y = "pad_y_v1"
        private const val KEY_HINT = "pad_hint_v1"

        /** 上一版的槽位数。用户改过的映射要能带过来。 */
        private const val LEGACY_SLOT_COUNT = 13

        /** 上一版的默认键位。用来判断老用户到底改过没有。 */
        private val LEGACY_DEFAULTS = listOf(
            "up", "down", "left", "right", "enter",
            "esc", "win", "apps", "volup",
            "backspace", "delete", "tab", "voldown"
        )

        /** 17 槽的第一版默认（方向盘左右是切窗 / 反切）。升上来的一律换新默认。 */
        private val PREV_DEFAULTS_17 = listOf(
            "up", "down", "alttab", "alttabrev", "enter",
            "copy", "paste", "cut", "undo",
            "selectall", "save", "esc", "backspace",
            "left", "right", "delete", "tab"
        )
    }

    private val sp = context.applicationContext.getSharedPreferences("minict_pad", Context.MODE_PRIVATE)

    fun slotIds(): List<String> {
        val raw = sp.getString(KEY_SLOTS, null) ?: return DEFAULT_SLOTS
        val parts = raw.split("|")

        if (parts.size == SLOT_COUNT) {
            // 从 17 槽第一版默认升上来的（方向盘左还是「切窗」）也换新默认，
            // 否则用户永远看不到新的「窗口列表」入口——他压根没改过，不该被当成自定义。
            if (parts == PREV_DEFAULTS_17) {
                sp.edit().putString(KEY_SLOTS, DEFAULT_SLOTS.joinToString("|")).apply()
                return DEFAULT_SLOTS
            }
            return parts
        }

        // 13 槽的老配置：如果还是老默认（等于没改过），直接换成新默认——
        // 新默认才有「切窗 / 反切 / 复制 / 粘贴」，让用户升级就看得到。
        // 真改过的，保留他改的那 13 个，把新增的 4 个补在末尾。
        if (parts.size == LEGACY_SLOT_COUNT) {
            val merged = if (parts == LEGACY_DEFAULTS) {
                DEFAULT_SLOTS
            } else {
                parts + DEFAULT_SLOTS.drop(LEGACY_SLOT_COUNT)
            }
            sp.edit().putString(KEY_SLOTS, merged.joinToString("|")).apply()
            return merged
        }

        return DEFAULT_SLOTS
    }

    fun setSlot(index: Int, id: String) {
        if (index !in 0 until SLOT_COUNT) return
        val list = slotIds().toMutableList()
        list[index] = id
        sp.edit().putString(KEY_SLOTS, list.joinToString("|")).apply()
    }

    fun resetSlots() {
        sp.edit().remove(KEY_SLOTS).apply()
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
