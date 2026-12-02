package com.minict.view

import android.content.Context
import android.graphics.Typeface
import android.util.TypedValue
import android.view.Gravity
import android.view.ViewGroup
import android.widget.LinearLayout
import android.widget.ScrollView
import android.widget.TextView
import androidx.appcompat.app.AlertDialog
import com.minict.net.WindowItem

/**
 * 「切到哪个窗口」。
 *
 * 这是替掉「盲按 Alt+Tab」的关键：以前的切窗只能一下一下地按，切换器在远端屏幕上一闪，
 * 手指这边根本不知道自己切到了哪，常常要连点五六次才碰上想要的窗口。
 * 现在把电脑上的窗口清单直接列到手机上，点哪个跳哪个，一次到位。
 *
 * 列表按电脑的 Z 序排（前台窗口在最上），和用户脑子里的「刚才用过」顺序一致。
 */
object WindowPickerDialog {

    fun show(
        context: Context,
        windows: List<WindowItem>,
        onActivate: (WindowItem) -> Unit,
        onAltTab: () -> Unit
    ) {
        val density = context.resources.displayMetrics.density
        fun d(v: Int) = (v * density).toInt()

        val body = LinearLayout(context).apply {
            orientation = LinearLayout.VERTICAL
            setPadding(d(4), d(2), d(4), d(6))
        }

        // 和键位选择器一样，高度必须锁死，否则几十个窗口会把对话框顶出屏幕
        val maxHeight = (context.resources.displayMetrics.heightPixels * 0.58f).toInt()
        val scroll = ScrollView(context).apply {
            addView(body)
            isFillViewport = false
            layoutParams = ViewGroup.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, maxHeight)
        }

        val dialog = AlertDialog.Builder(context)
            .setTitle(if (windows.isEmpty()) "切换窗口" else "切到哪个窗口（${windows.size}）")
            .setView(scroll)
            .setNeutralButton("上一窗口", null)
            .setNegativeButton("关闭", null)
            .create()

        // 老习惯还得留着：不想翻列表时，按一下就是原来的 Alt+Tab
        dialog.setOnShowListener {
            dialog.getButton(AlertDialog.BUTTON_NEUTRAL).setOnClickListener {
                dialog.dismiss()
                onAltTab()
            }
        }

        if (windows.isEmpty()) {
            body.addView(TextView(context).apply {
                text = "没有可切换的窗口\n\n电脑那边可能只有桌面，或者窗口在另一台显示器上"
                setTextColor(0xFF9CA3AF.toInt())
                setTextSize(TypedValue.COMPLEX_UNIT_SP, 13f)
                gravity = Gravity.CENTER
                setPadding(d(16), d(28), d(16), d(28))
            }, LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT,
                LinearLayout.LayoutParams.WRAP_CONTENT
            ))
        }

        windows.forEach { item ->
            body.addView(makeRow(context, item) {
                dialog.dismiss()
                onActivate(item)
            })
        }

        dialog.show()
    }

    private fun makeRow(
        context: Context,
        item: WindowItem,
        onClick: () -> Unit
    ): LinearLayout {
        val density = context.resources.displayMetrics.density
        fun d(v: Int) = (v * density).toInt()

        val row = LinearLayout(context).apply {
            orientation = LinearLayout.HORIZONTAL
            gravity = Gravity.CENTER_VERTICAL
            setPadding(d(10), d(10), d(10), d(10))
            isClickable = true
            isFocusable = true
            // 前台窗口给一层很淡的底色，一眼能认出"现在在这"
            if (item.foreground) setBackgroundColor(0x1F3B82F6)
            setOnClickListener { onClick() }
        }

        // 进程首字母做的方块，比图标省事，也不依赖对方发图
        val badge = TextView(context).apply {
            val ch = item.process.firstOrNull()?.uppercase() ?: "·"
            text = ch
            gravity = Gravity.CENTER
            setTextColor(0xFF93C5FD.toInt())
            setTextSize(TypedValue.COMPLEX_UNIT_SP, 14f)
            typeface = Typeface.DEFAULT_BOLD
            background = android.graphics.drawable.GradientDrawable().apply {
                cornerRadius = d(9).toFloat()
                setColor(0x2643A0FF)
            }
        }
        row.addView(badge, LinearLayout.LayoutParams(d(34), d(34)))

        val texts = LinearLayout(context).apply {
            orientation = LinearLayout.VERTICAL
        }
        val textLp = LinearLayout.LayoutParams(0, LinearLayout.LayoutParams.WRAP_CONTENT, 1f)
        textLp.marginStart = d(10)
        row.addView(texts, textLp)

        texts.addView(TextView(context).apply {
            text = item.title
            setTextColor(0xFFE4E4E7.toInt())
            setTextSize(TypedValue.COMPLEX_UNIT_SP, 14f)
            maxLines = 2
            ellipsize = android.text.TextUtils.TruncateAt.END
        })

        if (item.subtitle.isNotEmpty()) {
            texts.addView(TextView(context).apply {
                text = item.subtitle
                setTextColor(0xFF71717A.toInt())
                setTextSize(TypedValue.COMPLEX_UNIT_SP, 10f)
                maxLines = 1
                ellipsize = android.text.TextUtils.TruncateAt.END
                setPadding(0, d(2), 0, 0)
            })
        }

        if (item.foreground) {
            row.addView(TextView(context).apply {
                text = "当前"
                setTextColor(0xFF60A5FA.toInt())
                setTextSize(TypedValue.COMPLEX_UNIT_SP, 10f)
                setPadding(d(8), 0, d(2), 0)
            })
        }

        return row
    }
}
