package com.minict

import android.content.Intent
import android.graphics.Typeface
import android.graphics.drawable.GradientDrawable
import android.os.Bundle
import android.text.InputType
import android.util.TypedValue
import android.view.Gravity
import android.view.View
import android.widget.EditText
import android.widget.LinearLayout
import android.widget.TextView
import androidx.appcompat.app.AlertDialog
import androidx.appcompat.app.AppCompatActivity
import com.minict.net.PeerDevice

class MainActivity : AppCompatActivity() {

    private lateinit var deviceList: LinearLayout
    private lateinit var statusText: TextView

    private val peerListener: (List<PeerDevice>) -> Unit = { render(it) }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContentView(R.layout.activity_main)

        deviceList = findViewById(R.id.deviceList)
        statusText = findViewById(R.id.statusText)

        findViewById<TextView>(R.id.btnManual).setOnClickListener { showManualDialog() }
        findViewById<TextView>(R.id.btnRescan).setOnClickListener { render(PeerRegistry.peers) }

        PeerRegistry.addListener(peerListener)
    }

    override fun onDestroy() {
        PeerRegistry.removeListener(peerListener)
        super.onDestroy()
    }

    private fun render(peers: List<PeerDevice>) {
        statusText.text = if (peers.isEmpty()) {
            getString(R.string.scanning)
        } else {
            "发现 ${peers.size} 台电脑"
        }

        deviceList.removeAllViews()

        if (peers.isEmpty()) {
            deviceList.addView(TextView(this).apply {
                text = getString(R.string.no_device)
                setTextColor(0xFFA1A1AA.toInt())
                setTextSize(TypedValue.COMPLEX_UNIT_SP, 13f)
                setLineSpacing(dp(6).toFloat(), 1f)
                setPadding(0, dp(16), 0, 0)
            })
            return
        }

        peers.forEach { device ->
            deviceList.addView(buildCard(device), LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT,
                LinearLayout.LayoutParams.WRAP_CONTENT
            ).apply { bottomMargin = dp(10) })
        }
    }

    private fun buildCard(device: PeerDevice): View {
        val card = LinearLayout(this).apply {
            orientation = LinearLayout.HORIZONTAL
            gravity = Gravity.CENTER_VERTICAL
            setPadding(dp(16), dp(14), dp(16), dp(14))
            background = GradientDrawable().apply {
                setColor(0xFFFAFAFA.toInt())
                cornerRadius = dp(14).toFloat()
                setStroke(dp(1), 0xFFE4E4E7.toInt())
            }
            isClickable = true
            isFocusable = true
        }

        val ripple = TypedValue()
        if (theme.resolveAttribute(android.R.attr.selectableItemBackground, ripple, true)) {
            card.foreground = getDrawable(ripple.resourceId)
        }

        val texts = LinearLayout(this).apply { orientation = LinearLayout.VERTICAL }

        texts.addView(TextView(this).apply {
            text = device.name
            setTextColor(0xFF18181B.toInt())
            setTextSize(TypedValue.COMPLEX_UNIT_SP, 16f)
            setTypeface(typeface, Typeface.BOLD)
        })

        texts.addView(TextView(this).apply {
            text = "${device.host}:${device.port}   ${device.width}×${device.height}"
            setTextColor(0xFF71717A.toInt())
            setTextSize(TypedValue.COMPLEX_UNIT_SP, 12f)
            setPadding(0, dp(3), 0, 0)
        })

        card.addView(texts, LinearLayout.LayoutParams(0, LinearLayout.LayoutParams.WRAP_CONTENT, 1f))

        card.addView(TextView(this).apply {
            text = if (device.allow) "可控制" else "仅观看"
            setTextColor(if (device.allow) 0xFF0F6E56.toInt() else 0xFF854F0B.toInt())
            setTextSize(TypedValue.COMPLEX_UNIT_SP, 11f)
            setPadding(dp(10), dp(5), dp(10), dp(5))
            background = GradientDrawable().apply {
                setColor(if (device.allow) 0xFFE1F5EE.toInt() else 0xFFFAEEDA.toInt())
                cornerRadius = dp(20).toFloat()
            }
        })

        card.setOnClickListener { openRemote(device) }
        return card
    }

    private fun openRemote(device: PeerDevice) {
        startActivity(Intent(this, RemoteActivity::class.java).apply {
            putExtra("id", device.id)
            putExtra("name", device.name)
            putExtra("host", device.host)
            putExtra("port", device.port)
            putExtra("w", device.width)
            putExtra("h", device.height)
            putExtra("allow", device.allow)
        })
    }

    private fun showManualDialog() {
        val input = EditText(this).apply {
            hint = "192.168.1.10:47821"
            inputType = InputType.TYPE_CLASS_TEXT
            setPadding(dp(20), dp(12), dp(20), dp(12))
        }

        AlertDialog.Builder(this)
            .setTitle("手动连接")
            .setMessage("输入电脑端显示的 IP 和端口")
            .setView(input)
            .setPositiveButton("连接") { _, _ ->
                val raw = input.text.toString().trim()
                if (raw.isEmpty()) return@setPositiveButton
                val host = raw.substringBefore(":")
                val port = raw.substringAfter(":", "47821").toIntOrNull() ?: 47821
                val device = PeerDevice(
                    id = "manual-$host-$port",
                    name = host,
                    host = host,
                    port = port,
                    width = 0,
                    height = 0,
                    allow = true
                )
                PeerRegistry.addManual(device)
                openRemote(device)
            }
            .setNegativeButton("取消", null)
            .show()
    }

    private fun dp(value: Int): Int = (value * resources.displayMetrics.density).toInt()
}
