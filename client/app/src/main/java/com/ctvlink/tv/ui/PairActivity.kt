package com.ctvlink.tv.ui

import android.app.Activity
import android.content.Intent
import android.os.Bundle
import android.os.Handler
import android.os.Looper
import android.util.TypedValue
import android.view.Gravity
import android.widget.LinearLayout
import android.widget.TextView
import com.ctvlink.tv.CTVLinkApp
import com.ctvlink.tv.R
import com.ctvlink.tv.net.Capabilities
import com.ctvlink.tv.session.SessionController

/**
 * 配对页：显示配对码、设备信息、连接状态。
 *
 * 交互极简 —— 电视端用户只有遥控器，没有键盘输入，所以配对码是「电视显示、电脑输入」的方向。
 */
class PairActivity : Activity() {

    private lateinit var session: SessionController
    private lateinit var codeView: TextView
    private lateinit var statusView: TextView
    private lateinit var infoView: TextView

    private val handler = Handler(Looper.getMainLooper())
    private var jumped = false
    private var lastLoggedPin = ""

    private val ticker = object : Runnable {
        override fun run() {
            refresh()
            handler.postDelayed(this, 1000)
        }
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)

        session = (application as CTVLinkApp).session
        session.startServices()
        session.rotatePin()

        // 配对页同样要常亮：用户可能正对着电视上的 6 位配对码去电脑上输入，
        // 这段时间没有任何遥控操作，屏保一启动码就看不见了。
        window.addFlags(android.view.WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)

        session.onHostConnected = { name ->
            if (!jumped) {
                jumped = true
                statusView.text = "已连接：$name，正在开流…"
                startActivity(Intent(this, PlayerActivity::class.java))
            }
        }
        session.onHostDisconnected = { reason ->
            jumped = false
            statusView.text = "已断开（$reason）"
            session.rotatePin()
        }

        buildUi()
        handler.post(ticker)
    }

    private fun buildUi() {
        val root = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            gravity = Gravity.CENTER
            setBackgroundColor(0xFF0B0D10.toInt())
            setPadding(80, 60, 80, 60)
        }

        /* 品牌名「视连 CTVLink」单行展示。
         * 用一个 TextView + RelativeSizeSpan：中文正常大小、英文略小并带品牌蓝，
         * 既保持一行、又有视觉层次。（早先拆成两个 TextView 是两行，不符合要求。）
         */
        val title = TextView(this).apply {
            val brand = "视连 CTVLink"
            val sp = android.text.SpannableString(brand)
            val cnEnd = 2                     // 「视连」两字
            sp.setSpan(android.text.style.RelativeSizeSpan(0.52f),
                cnEnd + 1, brand.length, android.text.Spanned.SPAN_EXCLUSIVE_EXCLUSIVE)
            sp.setSpan(android.text.style.ForegroundColorSpan(0xFF5B8DEF.toInt()),
                cnEnd + 1, brand.length, android.text.Spanned.SPAN_EXCLUSIVE_EXCLUSIVE)
            sp.setSpan(android.text.style.StyleSpan(android.graphics.Typeface.BOLD),
                cnEnd + 1, brand.length, android.text.Spanned.SPAN_EXCLUSIVE_EXCLUSIVE)
            text = sp
            setTextColor(0xFFE8EAED.toInt())
            setTextSize(TypedValue.COMPLEX_UNIT_SP, 40f)
            gravity = Gravity.CENTER
        }

        statusView = TextView(this).apply {
            text = getString(R.string.waiting)
            setTextColor(0xFF9AA0A6.toInt())
            setTextSize(TypedValue.COMPLEX_UNIT_SP, 17f)
            gravity = Gravity.CENTER
        }

        val pinLabel = TextView(this).apply {
            text = getString(R.string.pair_code)
            setTextColor(0xFF9AA0A6.toInt())
            setTextSize(TypedValue.COMPLEX_UNIT_SP, 15f)
            gravity = Gravity.CENTER
        }

        codeView = TextView(this).apply {
            text = "— — — — — —"
            setTextColor(0xFF3B82F6.toInt())
            setTextSize(TypedValue.COMPLEX_UNIT_SP, 64f)
            letterSpacing = 0.25f
            typeface = android.graphics.Typeface.MONOSPACE
            gravity = Gravity.CENTER
        }

        infoView = TextView(this).apply {
            setTextColor(0xFF6B7280.toInt())
            setTextSize(TypedValue.COMPLEX_UNIT_SP, 13f)
            gravity = Gravity.CENTER
            text = buildInfo()
        }

        fun lp(top: Int) = LinearLayout.LayoutParams(
            LinearLayout.LayoutParams.WRAP_CONTENT,
            LinearLayout.LayoutParams.WRAP_CONTENT,
        ).apply { topMargin = top }

        root.addView(title)
        root.addView(statusView, lp(24))
        root.addView(pinLabel, lp(56))
        root.addView(codeView, lp(4))
        root.addView(infoView, lp(48))

        setContentView(root)
    }

    private fun buildInfo(): String {
        val (w, h) = Capabilities.displaySize(windowManager.defaultDisplay)
        val caps = Capabilities.current()
        return "${Capabilities.deviceName()}  ·  显示 ${w}×${h}  ·  解码上限 ${caps.maxW}×${caps.maxH}  ·  ${caps.codecs.joinToString("/")}"
    }

    private fun refresh() {
        val pin = session.control?.currentPin ?: ""
        codeView.text = if (pin.length == 6) pin.toCharArray().joinToString(" ") else "— — — — — —"

        // 打到 logcat：模拟器/ADB 联调时用 `adb logcat -s CTVLink` 就能拿到配对码。
        // 连 nonce 一起打，是为了在 UDP 发现通道不可用时（模拟器 NAT、AP 隔离）
        // 仍能算出 pin 哈希、直接用 TCP 配对。
        if (pin.length == 6 && pin != lastLoggedPin) {
            lastLoggedPin = pin
            val nonce = session.control?.currentNonce ?: ""
            android.util.Log.i("CTVLink", "PAIR_CODE=$pin NONCE=$nonce")
        }

        val remain = (300_000 - (System.currentTimeMillis() - (session.control?.pinIssuedAt ?: 0))) / 1000
        if (remain <= 0) {
            session.rotatePin()
        } else if (!session.streaming) {
            infoView.text = buildInfo() + "\n配对码 ${remain}s 后刷新"
        }
    }

    override fun onResume() {
        super.onResume()
        /* 原来的写法是 jumped = session.streaming，这是个死锁：
         * 一旦播放页被系统回收/崩溃退回配对页，streaming 仍是 true，
         * jumped 就被置成 true，之后 onHostConnected 再也不触发跳转 ——
         * 电脑一直在发流，电视却停在配对页（用户感受：「投屏突然没了」）。
         *
         * 正确语义：只要会话在推流，就应该回到播放页。
         */
        if (session.streaming) {
            if (!jumped) {
                jumped = true
                startActivity(Intent(this, PlayerActivity::class.java))
            }
        } else {
            jumped = false
            statusView.text = getString(R.string.waiting)
        }
    }

    override fun onDestroy() {
        handler.removeCallbacks(ticker)
        super.onDestroy()
    }
}
