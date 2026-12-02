package com.minict

import android.Manifest
import android.content.pm.PackageManager
import android.graphics.Bitmap
import android.graphics.Typeface
import android.graphics.drawable.GradientDrawable
import android.os.Bundle
import android.os.Handler
import android.os.Looper
import android.os.SystemClock
import android.util.TypedValue
import android.view.Gravity
import android.view.Surface
import android.view.SurfaceHolder
import android.view.SurfaceView
import android.view.View
import android.view.WindowManager
import android.widget.EditText
import android.widget.FrameLayout
import android.widget.LinearLayout
import android.widget.TextView
import android.widget.Toast
import androidx.appcompat.app.AlertDialog
import androidx.appcompat.app.AppCompatActivity
import androidx.core.app.ActivityCompat
import androidx.core.content.ContextCompat
import com.minict.input.KeyAction
import com.minict.input.KeyActions
import com.minict.net.PeerDevice
import com.minict.net.RemoteSession
import com.minict.net.WindowItem
import com.minict.view.RemotePad
import com.minict.view.ScreenView
import com.minict.view.WindowPickerDialog
import com.minict.voice.PhoneMic
import kotlin.math.min
import kotlin.math.roundToInt

class RemoteActivity : AppCompatActivity() {

    companion object {
        private const val REQ_MIC = 1001
    }

    private lateinit var screenView: ScreenView
    private lateinit var videoSurface: SurfaceView

    /** 当前绑给解码器的 Surface，用来判断 surfaceChanged 是不是真换了对象 */
    private var boundSurface: Surface? = null

    /** 电脑屏幕的原始宽高，来自握手。0 表示还不知道 */
    private var videoAspectW = 0
    private var videoAspectH = 0
    private lateinit var pad: RemotePad
    private lateinit var pill: TextView
    private lateinit var switchPanel: LinearLayout
    private lateinit var switchList: LinearLayout
    private lateinit var switchEmpty: TextView

    private var session: RemoteSession? = null
    private var current: PeerDevice? = null

    /** 已经发了取窗口请求、还在等回包。防连点，也用来判超时。 */
    private var waitingWindows = false

    /** 手机麦克风。按住才开始，松手立刻停，不留常驻录音。 */
    private var mic: PhoneMic? = null
    private var levelAt = 0L

    /** 每次切换设备自增，用来丢弃旧连接迟到的回调。 */
    private var token = 0

    // 面板上那一行小字由三部分组成，分开存，谁更新谁重算
    private var lastFps = 0.0
    private var lastKb = 0
    private var lastRtt = -1

    /** 断线自动重连次数。收到画面就清零，避免连上就掉的情况无限重试。 */
    private var retry = 0
    private var finishing = false

    private val main = Handler(Looper.getMainLooper())

    private val pillHide = Runnable {
        pill.animate().alpha(0f).setDuration(180).withEndAction {
            pill.visibility = View.GONE
        }.start()
    }

    /**
     * 心跳。TCP 长时间单向静默会被路由器/NAT 回收，
     * 而且被控端也要靠这个判断手机是不是还活着。
     */
    private val heartbeat = object : Runnable {
        override fun run() {
            session?.sendPing()
            main.postDelayed(this, 3000)
        }
    }

    private val peerListener: (List<PeerDevice>) -> Unit = {
        if (switchPanel.visibility == View.VISIBLE) populateSwitchList()
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContentView(R.layout.activity_remote)

        window.addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)
        enterImmersive()

        screenView = findViewById(R.id.screenView)
        pad = findViewById(R.id.pad)
        pill = findViewById(R.id.pill)
        switchPanel = findViewById(R.id.switchPanel)
        switchList = findViewById(R.id.switchList)
        switchEmpty = findViewById(R.id.switchEmpty)

        screenView.inputListener = object : ScreenView.InputListener {
            override fun onMouse(nx: Int, ny: Int, action: Int, button: Int) {
                session?.sendMouse(nx, ny, action, button)
            }

            override fun onWheel(delta: Int) {
                session?.sendWheel(delta)
            }
        }

        // 旧帧还给解码池，避免每帧重新分配 8MB
        screenView.frameRecycler = { bitmap -> session?.offerFrame(bitmap) }

        videoSurface = findViewById(R.id.videoSurface)
        videoSurface.holder.addCallback(object : SurfaceHolder.Callback {
            override fun surfaceCreated(holder: SurfaceHolder) {
                boundSurface = holder.surface
                session?.setVideoSurface(holder.surface)
            }

            override fun surfaceChanged(h: SurfaceHolder, f: Int, w: Int, hh: Int) {
                // 只有 Surface 对象真的换了才重绑。我们按视频宽高比调 videoSurface
                // 的布局时也会走到这里，那时 Surface 还是原来那个，重绑等于白白
                // 重建解码器、再要一个 IDR，画面会闪一下。
                if (h.surface !== boundSurface) {
                    boundSurface = h.surface
                    session?.setVideoSurface(h.surface)
                }
            }

            override fun surfaceDestroyed(holder: SurfaceHolder) {
                boundSurface = null
                session?.setVideoSurface(null)
            }
        })

        // 转屏或分屏后可用区域会变，画面比例得重新算一遍
        screenView.addOnLayoutChangeListener { _, _, _, _, _, _, _, _, _ ->
            applyVideoAspect(videoAspectW, videoAspectH)
        }

        setupPad()

        findViewById<TextView>(R.id.btnCloseSwitch).setOnClickListener {
            switchPanel.visibility = View.GONE
        }

        val device = PeerDevice(
            id = intent.getStringExtra("id") ?: "unknown",
            name = intent.getStringExtra("name") ?: "电脑",
            host = intent.getStringExtra("host") ?: "",
            port = intent.getIntExtra("port", 47821),
            width = intent.getIntExtra("w", 0),
            height = intent.getIntExtra("h", 0),
            allow = intent.getBooleanExtra("allow", true)
        )

        PeerRegistry.addListener(peerListener)
        connectTo(device)

        // 面板尺寸要等布局完才知道，位置恢复放到下一帧
        pad.restorePosition()
        showFirstRunHint()
    }

    /** 第一次进来提示一下那个圆钮是干什么的，之后不再出现。 */
    private fun showFirstRunHint() {
        val store = com.minict.input.KeyMapStore(this)
        if (store.hintShown) return
        store.hintShown = true
        showPill("点右侧 ☰ 展开遥控面板，长按任意按键可以改映射", sticky = true)
        main.postDelayed({ hidePill() }, 5200)
    }

    private fun setupPad() {
        pad.setDeviceName(current?.name ?: intent.getStringExtra("name") ?: "电脑")

        pad.keyHandler = { action -> sendKeyAction(action) }

        pad.toolHandler = { tool ->
            when (tool) {
                "keyboard" -> showKeyboardDialog()
                "windows" -> requestWindowList()
                "switch" -> toggleSwitchPanel()
                "disconnect" -> finish()
            }
        }

        pad.voiceDown = {
            when {
                !hasMicPermission() -> {
                    requestMicPermission()
                    false
                }
                session == null -> {
                    showPill("还没连上电脑")
                    false
                }
                else -> startTalking()
            }
        }

        pad.voiceUp = { stopTalking() }
    }

    /**
     * 把一个映射动作发给电脑。
     * 组合键要按顺序发（修饰键按下 → 主键 → 修饰键抬起），
     * 所以这里逐条入队，不能合并成一个包。
     */
    private fun sendKeyAction(action: KeyAction) {
        // 本地动作（例如「窗口列表」）不产生任何键帧
        val local = action.localAction
        if (local != null) {
            when (local) {
                "windows" -> requestWindowList()
                else -> showPill("未知动作：$local")
            }
            return
        }

        val s = session
        if (s == null) {
            showPill("还没连上电脑")
            return
        }
        action.sequence().forEach { (vk, down) -> s.sendKey(vk, down) }
        showPill(action.keyText)
    }

    // ---- 切窗 ----

    /**
     * 向电脑要一份窗口清单。
     *
     * 之所以不直接发 Alt+Tab：切换器在远端屏幕上一闪而过，手机这边只在画面刷新后
     * 才看得到那一瞬，手指完全没法判断切到了哪个窗口。清单点选是唯一能"看得见再决定"的做法。
     */
    private fun requestWindowList() {
        val s = session
        if (s == null) {
            showPill("还没连上电脑")
            return
        }
        if (waitingWindows) return

        waitingWindows = true
        showPill("正在读取窗口…")
        s.sendListWindows()

        main.postDelayed({
            if (waitingWindows) {
                waitingWindows = false
                showPill("电脑没有回窗口清单")
            }
        }, 2500)
    }

    private fun onWindowListReceived(windows: List<WindowItem>) {
        waitingWindows = false
        hidePill()

        WindowPickerDialog.show(
            this,
            windows,
            onActivate = { item ->
                session?.sendActivateWindow(item.hwnd)
                showPill("切到 " + item.title.take(20))
            },
            onAltTab = {
                // 老用法保留：不想翻列表时按一下就是切到上一个窗口
                KeyActions.byId("alttab")?.let { sendKeyAction(it) }
            }
        )
    }

    // ---- 临时提示 ----

    /** 顶部小胶囊，用来回执按键、显示识别中间结果。sticky = 不自动消失。 */
    private fun showPill(text: String, sticky: Boolean = false) {
        if (text.isEmpty()) return
        main.removeCallbacks(pillHide)
        pill.animate().cancel()
        pill.alpha = 1f
        pill.text = text
        pill.visibility = View.VISIBLE
        if (!sticky) main.postDelayed(pillHide, 1600)
    }

    private fun hidePill() {
        main.removeCallbacks(pillHide)
        pill.visibility = View.GONE
    }

    // ---- 语音 ----

    private fun hasMicPermission(): Boolean =
        ContextCompat.checkSelfPermission(this, Manifest.permission.RECORD_AUDIO) ==
                PackageManager.PERMISSION_GRANTED

    private fun requestMicPermission() {
        toast("需要麦克风权限才能语音输入")
        ActivityCompat.requestPermissions(
            this,
            arrayOf(Manifest.permission.RECORD_AUDIO),
            REQ_MIC
        )
    }

    override fun onRequestPermissionsResult(
        requestCode: Int,
        permissions: Array<out String>,
        grantResults: IntArray
    ) {
        super.onRequestPermissionsResult(requestCode, permissions, grantResults)
        if (requestCode != REQ_MIC) return

        if (grantResults.firstOrNull() == PackageManager.PERMISSION_GRANTED) {
            toast("已授权，按住「语音」再试一次")
        } else {
            toast("没有麦克风权限，无法语音输入")
        }
    }

    /** @return 麦克风是否真的开起来了 */
    private fun startTalking(): Boolean {
        val s = session ?: return false

        val m = PhoneMic { pcm, peak, level ->
            // 只入队，写 socket 的是写线程
            s.sendVoiceAudio(pcm)
            showLevel(peak, level)
        }

        if (!m.start()) {
            showPill(m.startError ?: "手机麦克风打不开")
            return false
        }

        mic = m

        // 顺序不能反：先开麦再通知电脑，否则开头一两个字会丢
        s.sendVoiceStart("phone")
        showPill("录音中…", sticky = true)
        return true
    }

    private fun stopTalking() {
        val m = mic ?: return
        mic = null
        m.stop()
        session?.sendVoiceStop()
        showPill("识别中…", sticky = true)
    }

    /** 手机上也要能看到电平在跳——不然用户不知道自己到底有没有在录音。 */
    private fun showLevel(peak: Int, level: Int) {
        val now = SystemClock.elapsedRealtime()
        if (now - levelAt < 120) return
        levelAt = now

        val text = if (peak < 20) "录音中 · 没声音（检查是否静音）" else "录音中 · 电平 $level%"
        main.post {
            if (mic != null) pill.text = text
        }
    }

    override fun onDestroy() {
        finishing = true
        PeerRegistry.removeListener(peerListener)
        token++
        main.removeCallbacks(heartbeat)
        main.removeCallbacks(pillHide)
        // 必须先收麦再断线：先断线的话手机一直在录、电脑那头也不会收到结束包。
        // stopTalking 内部已经发过 VOICE_STOP，不要再发一次。
        stopTalking()
        session?.close()
        session = null
        super.onDestroy()
    }

    override fun onStop() {
        // 切后台时把麦克风关掉，别在用户看不见的地方一直录
        stopTalking()
        super.onStop()
    }

    /**
     * 让承载视频的 SurfaceView 严格等于电脑屏幕的宽高比，四周留黑边。
     *
     * 为什么必须这么做：MediaCodec 输出到 Surface 时，是把整帧铺满 Surface 的，
     * 不认比例。SurfaceView 之前是 match_parent，手机竖屏（约 9:20）去装电脑的
     * 16:9，画面就被硬生生拉长。ScreenView 那层算光标位置用的是「等比缩放后
     * 居中」的矩形，两边不一致还会导致点屏幕右侧却点到电脑中间。
     *
     * 只改子 View 的布局，不动 Surface 本身：表面尺寸跟着 relayout 变，
     * 解码器不用重建（minSdk 26，SurfaceView 恰好在 24 之后不再为尺寸变化销毁表面）。
     */
    private fun applyVideoAspect(w: Int, h: Int) {
        if (w <= 0 || h <= 0) return
        videoAspectW = w
        videoAspectH = h

        val availW = screenView.width
        val availH = screenView.height
        if (availW <= 0 || availH <= 0) return

        val scale = min(availW.toFloat() / w, availH.toFloat() / h)
        val vw = (w * scale).roundToInt().coerceIn(1, availW)
        val vh = (h * scale).roundToInt().coerceIn(1, availH)

        val lp = videoSurface.layoutParams as? FrameLayout.LayoutParams ?: return
        if (lp.width == vw && lp.height == vh) return
        lp.width = vw
        lp.height = vh
        lp.gravity = Gravity.CENTER
        videoSurface.layoutParams = lp
    }

    private fun connectTo(device: PeerDevice, isRetry: Boolean = false) {
        val myToken = ++token
        lastFps = 0.0
        lastKb = 0
        lastRtt = -1
        if (!isRetry) retry = 0
        session?.close()
        session = null
        current = device

        pad.setDeviceName(device.name)
        pad.setStats("连接中…")
        screenView.clearVideo()
        switchPanel.visibility = View.GONE

        val newSession = RemoteSession(device, object : RemoteSession.Listener {
            override fun onConnected(info: RemoteSession.SessionInfo) {
                if (myToken != token) return

                val isH264 = info.encoder == "h264"
                screenView.externalVideo = isH264
                screenView.setVideoSize(info.width, info.height)

                // 先把 SurfaceView 调成电脑屏幕的宽高比，再绑 Surface：
                // 反过来的话第一帧会按全屏比例铺一次，看得见一下变形。
                applyVideoAspect(info.width, info.height)

                // Surface 通常比握手先建好（Activity 一起来就有），这里补一次绑定。
                // 万一还没有，surfaceCreated 时也会绑。
                val surf = videoSurface.holder.surface
                if (isH264 && surf != null && surf.isValid) {
                    boundSurface = surf
                    session?.setVideoSurface(surf)
                }

                pad.setStats("${info.width}×${info.height} · ${info.encoder}")
                main.removeCallbacks(heartbeat)
                main.post(heartbeat)
            }

            override fun onVideoStarted() {
                if (myToken != token) return
                // H.264 路径没有 onFrame，连上但解不出画面时重试计数不该被清零
                retry = 0
            }

            override fun onFrame(bitmap: Bitmap) {
                if (myToken != token) {
                    if (!bitmap.isRecycled) bitmap.recycle()
                    return
                }
                // 真收到画面才算连好了，这时才把重试计数清零
                retry = 0
                screenView.setFrame(bitmap)
            }

            override fun onStats(fps: Double, kb: Int, level: String) {
                if (myToken != token) return
                lastFps = fps
                lastKb = kb
                updateStatsLine()
            }

            override fun onLatency(millis: Int) {
                if (myToken != token) return
                lastRtt = millis
                updateStatsLine()
            }

            override fun onClosed(reason: String) {
                if (myToken != token) return
                main.removeCallbacks(heartbeat)
                waitingWindows = false
                if (finishing) return

                // 局域网里 Wi-Fi 抖动、路由器休眠都会瞬断，直接让人退出去重连太糟。
                // 这里自动重试，最多三次；真连不上才把错误摆到明面上。
                if (retry < 3) {
                    retry++
                    pad.setStats("$reason，重连 $retry/3…")
                    main.postDelayed({
                        if (!finishing && myToken == token) connectTo(device, isRetry = true)
                    }, 1200)
                } else {
                    pad.setStats(reason)
                    showPill(reason)
                }
            }

            override fun onVoicePartial(text: String) {
                if (myToken != token) return
                showPill(text, sticky = true)
            }

            override fun onWindowList(windows: List<WindowItem>) {
                if (myToken != token) return
                onWindowListReceived(windows)
            }

            override fun onVoiceFinal(text: String) {
                if (myToken != token) return
                showPill("已上屏：$text")
            }

            override fun onVoiceError(message: String) {
                if (myToken != token) return
                showPill(message)
                toast(message)
            }
        })

        session = newSession
        newSession.connect()
    }

    /**
     * 面板状态行：帧率 · 每帧体积 · 往返延迟。
     *
     * 那个 ms 是最关键的一个数字，它把「卡」拆成了两种完全不同的情况：
     *   - 十几毫秒还卡 → 问题在被控端的采集/编码，不在网络；
     *   - 上百毫秒 → 真的在丢包/拥塞，检查 Wi-Fi。
     * 以前只显示 fps，fps 又是两秒才刷一次的平均值，根本看不出是哪一头的问题。
     */
    private fun updateStatsLine() {
        val sb = StringBuilder()
        if (lastFps > 0) sb.append(String.format(java.util.Locale.US, "%.1f fps", lastFps))
        if (lastKb > 0) {
            if (sb.isNotEmpty()) sb.append(" · ")
            sb.append(lastKb).append(" KB")
        }
        if (lastRtt >= 0) {
            if (sb.isNotEmpty()) sb.append(" · ")
            sb.append(lastRtt).append(" ms")
        }
        if (sb.isNotEmpty()) pad.setStats(sb.toString())
    }

    private fun toggleSwitchPanel() {
        if (switchPanel.visibility == View.VISIBLE) {
            switchPanel.visibility = View.GONE
            return
        }
        populateSwitchList()
        switchPanel.visibility = View.VISIBLE
    }

    private fun populateSwitchList() {
        switchList.removeAllViews()
        val others = PeerRegistry.peers.filter { it.id != current?.id }

        switchEmpty.visibility = if (others.isEmpty()) View.VISIBLE else View.GONE

        others.forEach { device ->
            switchList.addView(buildSwitchChip(device))
        }
    }

    private fun buildSwitchChip(device: PeerDevice): View {
        val chip = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            setPadding(dp(14), dp(10), dp(14), dp(10))
            background = GradientDrawable().apply {
                setColor(0xFF27272A.toInt())
                cornerRadius = dp(12).toFloat()
                setStroke(dp(1), 0xFF3F3F46.toInt())
            }
            isClickable = true
            isFocusable = true
        }

        chip.addView(TextView(this).apply {
            text = device.name
            setTextColor(0xFFF4F4F5.toInt())
            setTextSize(TypedValue.COMPLEX_UNIT_SP, 13f)
            setTypeface(typeface, Typeface.BOLD)
        })

        chip.addView(TextView(this).apply {
            text = device.host
            setTextColor(0xFFA1A1AA.toInt())
            setTextSize(TypedValue.COMPLEX_UNIT_SP, 11f)
            setPadding(0, dp(2), 0, 0)
        })

        val params = LinearLayout.LayoutParams(
            LinearLayout.LayoutParams.WRAP_CONTENT,
            LinearLayout.LayoutParams.WRAP_CONTENT
        ).apply { rightMargin = dp(10) }
        chip.layoutParams = params

        chip.setOnClickListener {
            switchPanel.visibility = View.GONE
            connectTo(device)
        }
        return chip
    }

    private fun showKeyboardDialog() {
        val input = EditText(this).apply {
            hint = "输入要发送到电脑的文字"
            setSingleLine(false)
            minLines = 2
            setPadding(dp(8), dp(8), dp(8), dp(8))
        }

        val dialog = AlertDialog.Builder(this)
            .setTitle("发送文字")
            .setView(input)
            .setPositiveButton("发送", null)
            .setNegativeButton("取消", null)
            .create()

        dialog.setOnShowListener {
            dialog.getButton(AlertDialog.BUTTON_POSITIVE).setOnClickListener {
                val text = input.text.toString().trim()
                if (text.isNotEmpty()) {
                    session?.sendText(text)
                    showPill("已发送")
                } else {
                    showPill("内容是空的")
                }
                dialog.dismiss()
            }
        }
        dialog.show()
    }

    @Suppress("DEPRECATION")
    private fun enterImmersive() {
        window.decorView.systemUiVisibility = (
                View.SYSTEM_UI_FLAG_IMMERSIVE_STICKY
                        or View.SYSTEM_UI_FLAG_FULLSCREEN
                        or View.SYSTEM_UI_FLAG_HIDE_NAVIGATION
                        or View.SYSTEM_UI_FLAG_LAYOUT_STABLE
                )
    }

    private fun toast(message: String) {
        Toast.makeText(this, message, Toast.LENGTH_SHORT).show()
    }

    private fun dp(value: Int): Int = (value * resources.displayMetrics.density).toInt()
}
