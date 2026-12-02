package com.minict.input

/**
 * 一个可以映射到手机按钮上的按键动作。
 *
 * vk 是 Windows 虚拟键码，[mods] 是要先按住的修饰键（Ctrl / Alt / Shift / Win）。
 * 组合键的按下顺序是固定的：修饰键先按下、主键后按下、主键先抬起、修饰键最后抬起，
 * 否则 Windows 收不到组合（只当成普通字符）。
 *
 * [localAction] 不为空时表示这不是一个按键，而是手机本地动作（例如拉窗口列表），
 * 此时 [vk] 无意义，也不会往电脑发任何键。
 */
data class KeyAction(
    val id: String,
    val label: String,
    val vk: Int,
    val mods: IntArray = intArrayOf(),
    val group: String = "",
    val localAction: String? = null
) {
    /** 要依次发给电脑的 (vk, down) 序列。 */
    fun sequence(): List<Pair<Int, Boolean>> {
        if (localAction != null) return emptyList()
        val out = ArrayList<Pair<Int, Boolean>>(mods.size * 2 + 2)
        mods.forEach { out.add(it to true) }
        out.add(vk to true)
        out.add(vk to false)
        for (i in mods.indices.reversed()) out.add(mods[i] to false)
        return out
    }

    /** 给人看的键名，例如 `Ctrl + C` / `回车`。 */
    val keyText: String
        get() {
            if (localAction != null) return label
            val main = KeyActions.nameOf(vk)
            if (mods.isEmpty()) return main
            return mods.joinToString(" + ") { KeyActions.modNameOf(it) } + " + " + main
        }
}

/**
 * 按键目录。
 *
 * 全部用 Windows 虚拟键码，电脑端 [InputInjector.Key] 原样 SendInput，
 * 所以这里加条目不需要改电脑端。
 */
object KeyActions {

    const val VK_SHIFT = 0x10
    const val VK_CTRL = 0x11
    const val VK_ALT = 0x12
    const val VK_WIN = 0x5B

    private val gBasic = "基础"
    private val gArrow = "方向"
    private val gCombo = "组合键"
    private val gWin = "窗口"
    private val gFn = "功能键"
    private val gMedia = "媒体"

    private val all: List<KeyAction> = listOf(
        // ---- 基础 ----
        KeyAction("enter", "回车", 0x0D, group = gBasic),
        KeyAction("esc", "Esc", 0x1B, group = gBasic),
        KeyAction("backspace", "退格", 0x08, group = gBasic),
        KeyAction("delete", "Del", 0x2E, group = gBasic),
        KeyAction("space", "空格", 0x20, group = gBasic),
        KeyAction("tab", "Tab", 0x09, group = gBasic),
        KeyAction("win", "Win", VK_WIN, group = gBasic),
        KeyAction("apps", "菜单", 0x5D, group = gBasic),
        KeyAction("insert", "Ins", 0x2D, group = gBasic),
        KeyAction("caps", "大写", 0x14, group = gBasic),

        // ---- 方向 ----
        KeyAction("up", "↑", 0x26, group = gArrow),
        KeyAction("down", "↓", 0x28, group = gArrow),
        KeyAction("left", "←", 0x25, group = gArrow),
        KeyAction("right", "→", 0x27, group = gArrow),
        KeyAction("home", "Home", 0x24, group = gArrow),
        KeyAction("end", "End", 0x23, group = gArrow),
        KeyAction("pageup", "PgUp", 0x21, group = gArrow),
        KeyAction("pagedown", "PgDn", 0x22, group = gArrow),

        // ---- 组合 ----
        KeyAction("copy", "复制", 0x43, intArrayOf(VK_CTRL), gCombo),
        KeyAction("paste", "粘贴", 0x56, intArrayOf(VK_CTRL), gCombo),
        KeyAction("cut", "剪切", 0x58, intArrayOf(VK_CTRL), gCombo),
        KeyAction("selectall", "全选", 0x41, intArrayOf(VK_CTRL), gCombo),
        KeyAction("undo", "撤销", 0x5A, intArrayOf(VK_CTRL), gCombo),
        KeyAction("redo", "重做", 0x59, intArrayOf(VK_CTRL), gCombo),
        KeyAction("save", "保存", 0x53, intArrayOf(VK_CTRL), gCombo),
        KeyAction("find", "查找", 0x46, intArrayOf(VK_CTRL), gCombo),
        KeyAction("newwin", "新窗口", 0x4E, intArrayOf(VK_CTRL), gCombo),
        KeyAction("closetab", "关标签", 0x57, intArrayOf(VK_CTRL), gCombo),
        KeyAction("nexttab", "下个标签", 0x09, intArrayOf(VK_CTRL), gCombo),
        KeyAction("alttab", "切窗", 0x09, intArrayOf(VK_ALT), gCombo),
        KeyAction("alttabrev", "反切", 0x09, intArrayOf(VK_ALT, VK_SHIFT), gCombo),
        // 本地动作：把电脑上的窗口列出来点选。盲切 Alt+Tab 看不到切换器，这个才准。
        KeyAction("windowlist", "窗口", 0, group = gWin, localAction = "windows"),
        KeyAction("closewin", "关窗口", 0x73, intArrayOf(VK_ALT), gCombo),
        KeyAction("back", "后退", 0x25, intArrayOf(VK_ALT), gCombo),
        KeyAction("forward", "前进", 0x27, intArrayOf(VK_ALT), gCombo),
        KeyAction("taskmgr", "任务管理器", 0x1B, intArrayOf(VK_CTRL, VK_SHIFT), gCombo),
        KeyAction("desktop", "桌面", 0x44, intArrayOf(VK_WIN), gCombo),
        KeyAction("explorer", "资源管理器", 0x45, intArrayOf(VK_WIN), gCombo),
        KeyAction("run", "运行", 0x52, intArrayOf(VK_WIN), gCombo),
        KeyAction("lock", "锁屏", 0x4C, intArrayOf(VK_WIN), gCombo),
        KeyAction("snip", "截图", 0x53, intArrayOf(VK_WIN, VK_SHIFT), gCombo),
        KeyAction("shifttab", "反Tab", 0x09, intArrayOf(VK_SHIFT), gCombo),

        // ---- 功能键 ----
        KeyAction("f2", "F2", 0x71, group = gFn),
        KeyAction("f5", "F5", 0x74, group = gFn),
        KeyAction("f11", "F11", 0x7A, group = gFn),
        KeyAction("f12", "F12", 0x7B, group = gFn),
        KeyAction("prtsc", "截全屏", 0x2C, group = gFn),

        // ---- 媒体（小米遥控器那种音量键） ----
        KeyAction("volup", "音量+", 0xAF, group = gMedia),
        KeyAction("voldown", "音量-", 0xAE, group = gMedia),
        KeyAction("mute", "静音", 0xAD, group = gMedia),
        KeyAction("play", "播放/暂停", 0xB3, group = gMedia),
        KeyAction("prev", "上一曲", 0xB1, group = gMedia),
        KeyAction("next", "下一曲", 0xB0, group = gMedia)
    )

    private val byId: Map<String, KeyAction> = all.associateBy { it.id }

    private val specialNames = mapOf(
        0x0D to "回车", 0x1B to "Esc", 0x08 to "退格", 0x2E to "Del", 0x20 to "空格",
        0x09 to "Tab", 0x5B to "Win", 0x5D to "菜单", 0x2D to "Ins", 0x14 to "大写",
        0x26 to "↑", 0x28 to "↓", 0x25 to "←", 0x27 to "→",
        0x24 to "Home", 0x23 to "End", 0x21 to "PgUp", 0x22 to "PgDn",
        0x2C to "截屏", 0xAD to "静音", 0xAE to "音量-", 0xAF to "音量+",
        0xB0 to "下一曲", 0xB1 to "上一曲", 0xB2 to "停止", 0xB3 to "播放"
    )

    fun nameOf(vk: Int): String = when {
        specialNames.containsKey(vk) -> specialNames.getValue(vk)
        vk in 0x30..0x39 -> (vk.toChar()).toString()
        vk in 0x41..0x5A -> vk.toChar().toString()
        vk in 0x70..0x7B -> "F${vk - 0x6F}"
        else -> String.format("0x%02X", vk)
    }

    fun modNameOf(vk: Int): String = when (vk) {
        VK_CTRL -> "Ctrl"
        VK_ALT -> "Alt"
        VK_SHIFT -> "Shift"
        VK_WIN -> "Win"
        else -> nameOf(vk)
    }

    /** 按组给出目录，给选择器用。 */
    fun groups(): List<Pair<String, List<KeyAction>>> =
        all.groupBy { it.group }.map { it.key to it.value }

    /**
     * id → 动作。除了目录里的固定项，还认两种动态写法：
     * - `none`：这个键不显示
     * - `vk:27`：用户手填的键码
     */
    fun byId(id: String): KeyAction? {
        if (id == "none") return null
        byId[id]?.let { return it }
        if (id.startsWith("vk:")) {
            val vk = id.substring(3).toIntOrNull() ?: return null
            if (vk <= 0 || vk > 0xFF) return null
            return KeyAction(id, nameOf(vk), vk, group = "自定义")
        }
        return null
    }

    fun fromVk(vk: Int): KeyAction =
        KeyAction("vk:$vk", nameOf(vk), vk, group = "自定义")
}
