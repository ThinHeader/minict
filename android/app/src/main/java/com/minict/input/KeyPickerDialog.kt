package com.minict.input

import android.content.Context
import android.text.InputType
import android.util.TypedValue
import android.view.Gravity
import android.view.ViewGroup
import android.widget.EditText
import android.widget.LinearLayout
import android.widget.ScrollView
import android.widget.TextView
import androidx.appcompat.app.AlertDialog

/**
 * 「把这个键设成什么」的选择器。
 *
 * 分组列出全部可用动作，选中即刻生效（写进 [KeyMapStore]，不需要点确定）。
 * 最后一行可以手填任意 Windows 虚拟键码，覆盖目录里没有的键。
 */
object KeyPickerDialog {

    fun show(context: Context, slotTitle: String, currentId: String, onPick: (String) -> Unit) {
        val density = context.resources.displayMetrics.density
        fun d(v: Int) = (v * density).toInt()

        val list = LinearLayout(context).apply {
            orientation = LinearLayout.VERTICAL
            setPadding(d(6), d(4), d(6), d(8))
        }

        // 50 多个候选项，高度必须锁死，否则对话框会顶出屏幕
        val maxHeight = (context.resources.displayMetrics.heightPixels * 0.62f).toInt()
        val scroll = ScrollView(context).apply {
            addView(list)
            layoutParams = ViewGroup.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT,
                maxHeight
            )
        }

        val dialog = AlertDialog.Builder(context)
            .setTitle(slotTitle)
            .setView(scroll)
            .setNegativeButton("取消", null)
            .create()

        fun addRow(label: String, hint: String, id: String, highlight: Boolean) {
            val row = LinearLayout(context).apply {
                orientation = LinearLayout.HORIZONTAL
                gravity = Gravity.CENTER_VERTICAL
                setPadding(d(12), d(11), d(12), d(11))
                isClickable = true
                isFocusable = true
                if (highlight) setBackgroundColor(0x1F3B82F6)
                setOnClickListener {
                    onPick(id)
                    dialog.dismiss()
                }
            }

            row.addView(TextView(context).apply {
                text = label
                setTextColor(if (highlight) 0xFF93C5FD.toInt() else 0xFFE4E4E7.toInt())
                setTextSize(TypedValue.COMPLEX_UNIT_SP, 14f)
            }, LinearLayout.LayoutParams(0, LinearLayout.LayoutParams.WRAP_CONTENT, 1f))

            if (hint.isNotEmpty()) {
                row.addView(TextView(context).apply {
                    text = hint
                    setTextColor(0xFF71717A.toInt())
                    setTextSize(TypedValue.COMPLEX_UNIT_SP, 11f)
                })
            }

            list.addView(row, LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT,
                LinearLayout.LayoutParams.WRAP_CONTENT
            ))
        }

        fun addHeader(text: String) {
            list.addView(TextView(context).apply {
                this.text = text
                setTextColor(0xFF60A5FA.toInt())
                setTextSize(TypedValue.COMPLEX_UNIT_SP, 11f)
                setPadding(d(12), d(14), d(12), d(4))
            })
        }

        addHeader("不用这个键")
        addRow("空（隐藏此键）", "", "none", currentId == "none")

        KeyActions.groups().forEach { (group, actions) ->
            addHeader(group)
            actions.forEach { action ->
                addRow(action.label, action.keyText, action.id, action.id == currentId)
            }
        }

        addHeader("其他")
        addRow("自定义键码…", "手填 VK", "__custom__", false)

        // 「自定义键码」要再弹一层输入框，所以放在点击里单独处理
        val last = list.getChildAt(list.childCount - 1)
        last.setOnClickListener {
            dialog.dismiss()
            askVk(context, slotTitle, onPick)
        }

        dialog.show()
    }

    private fun askVk(context: Context, slotTitle: String, onPick: (String) -> Unit) {
        val density = context.resources.displayMetrics.density
        val input = EditText(context).apply {
            hint = "十六进制或十进制，例如 0x2E 或 46"
            inputType = InputType.TYPE_CLASS_TEXT
            setSingleLine()
            setPadding((12 * density).toInt(), (8 * density).toInt(), (12 * density).toInt(), (8 * density).toInt())
        }

        val dialog = AlertDialog.Builder(context)
            .setTitle("$slotTitle · 自定义键码")
            .setMessage("填 Windows 虚拟键码（VK）。例如 0x2E 是 Delete，0x0D 是回车。")
            .setView(input)
            .setPositiveButton("确定", null)
            .setNegativeButton("取消", null)
            .create()

        dialog.setOnShowListener {
            dialog.getButton(AlertDialog.BUTTON_POSITIVE).setOnClickListener {
                val raw = input.text.toString().trim()
                val vk = runCatching {
                    if (raw.startsWith("0x", true)) raw.substring(2).toInt(16) else raw.toInt()
                }.getOrNull()

                if (vk == null || vk <= 0 || vk > 0xFF) {
                    input.error = "键码要在 1–255 之间"
                    return@setOnClickListener
                }
                onPick("vk:$vk")
                dialog.dismiss()
            }
        }
        dialog.show()
    }
}
