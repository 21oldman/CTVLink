package com.ctvlink.tv.ui

import android.app.Activity
import android.os.Bundle
import android.os.Handler
import android.os.Looper
import android.util.TypedValue
import android.view.Gravity
import android.app.AlertDialog
import android.view.KeyEvent
import android.view.SurfaceHolder
import android.view.SurfaceView
import android.view.View
import android.widget.FrameLayout
import android.widget.LinearLayout
import android.widget.TextView
import com.ctvlink.tv.CTVLinkApp
import com.ctvlink.tv.session.SessionController

/**
 * 播放页：全屏 SurfaceView + 状态叠加层。
 *
 * 状态层默认显示（不是按 OK 才显示）—— 因为电视端无法接 ADB 时，
 * 屏幕是唯一能反映"卡在哪一步"的地方。有画面后按 OK 可隐藏。
 *
 * ⚠️ 渲染路径无真机环境时无法验证（UNVERIFIED）。
 */
class PlayerActivity : Activity() {

    private lateinit var session: SessionController
    private lateinit var surfaceView: SurfaceView
    private lateinit var hud: TextView
    private lateinit var status: TextView

    private val handler = Handler(Looper.getMainLooper())
    private var hudVisible = true

    private val ticker = object : Runnable {
        override fun run() {
            refresh()
            handler.postDelayed(this, 500)
        }
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        session = (application as CTVLinkApp).session

        /* 投屏期间必须阻止系统休眠/屏保。
         *
         * 缺了这一句，电视在没有任何遥控器操作几分钟后就会进入屏保
         * （com.xiaomi.mitv.hyper.screensaver），把投屏界面整个盖掉。
         * 现象就是用户说的「投屏不一会就断开了 / 画面没了」——
         * 其实连接和推流都还在，只是被屏保挡住了。
         *
         * FLAG_KEEP_SCREEN_ON 属于窗口级标志，不需要 WAKE_LOCK 权限，
         * 离开页面自动失效，比手动持有 WakeLock 更安全。
         */
        window.addFlags(android.view.WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)

        val root = FrameLayout(this).apply { setBackgroundColor(0xFF000000.toInt()) }

        surfaceView = SurfaceView(this).apply {
            holder.addCallback(object : SurfaceHolder.Callback {
                override fun surfaceCreated(h: SurfaceHolder) {
                    session.attachSurface(h.surface)
                }

                override fun surfaceChanged(h: SurfaceHolder, format: Int, width: Int, height: Int) {
                    // Surface 缓冲尺寸由解码器输出决定，这里无需干预
                }

                override fun surfaceDestroyed(h: SurfaceHolder) {
                    session.detachSurface()
                }
            })
        }

        // 中央状态：出错时用红色，正常用灰色
        status = TextView(this).apply {
            setTextColor(0xFF9AA0A6.toInt())
            setTextSize(TypedValue.COMPLEX_UNIT_SP, 18f)
            gravity = Gravity.CENTER
            text = "正在准备…"
        }

        hud = TextView(this).apply {
            setTextColor(0xFFE8EAED.toInt())
            setTextSize(TypedValue.COMPLEX_UNIT_SP, 13f)
            typeface = android.graphics.Typeface.MONOSPACE
            setBackgroundColor(0xCC000000.toInt())
            setPadding(24, 14, 24, 14)
            text = ""
        }

        root.addView(surfaceView, FrameLayout.LayoutParams(
            FrameLayout.LayoutParams.MATCH_PARENT, FrameLayout.LayoutParams.MATCH_PARENT))

        root.addView(status, FrameLayout.LayoutParams(
            FrameLayout.LayoutParams.WRAP_CONTENT, FrameLayout.LayoutParams.WRAP_CONTENT, Gravity.CENTER))

        root.addView(hud, FrameLayout.LayoutParams(
            FrameLayout.LayoutParams.WRAP_CONTENT, FrameLayout.LayoutParams.WRAP_CONTENT,
            Gravity.TOP or Gravity.END).apply { topMargin = 32; marginEnd = 32 })

        confirmLayer = buildExitConfirm(root)
        root.addView(confirmLayer, FrameLayout.LayoutParams(
            FrameLayout.LayoutParams.MATCH_PARENT,
            FrameLayout.LayoutParams.MATCH_PARENT))

        setContentView(root)
        handler.post(ticker)

        session.onHostDisconnected = { finish() }
    }

    /**
     * 兜底：有些电视/launcher 上 SurfaceView 的 surfaceCreated 回调会延迟甚至丢失
     * （窗口未真正获得焦点、或 Activity 被立即转场时）。这里在 onResume 后主动轮询
     * holder.surface.isValid，一旦有效就直接 attach，不依赖回调时序。
     */
    override fun onResume() {
        super.onResume()
        probeSurface(attempt = 0)
    }

    private fun probeSurface(attempt: Int) {
        handler.postDelayed({
            val h = surfaceView.holder
            val s = h.surface
            if (s != null && s.isValid) {
                session.attachSurface(s)
            } else if (attempt < 6) {
                probeSurface(attempt + 1)
            }
        }, if (attempt == 0) 200L else 400L)
    }

    private fun refresh() {
        val err = session.lastError
        status.text = if (err.isNotEmpty()) "⚠ $err" else session.statusText
        status.setTextColor(if (err.isNotEmpty()) 0xFFFF6B6B.toInt() else 0xFF9AA0A6.toInt())
        // 有画面后把状态文字淡出，免得挡住内容
        status.visibility = if (session.streaming && err.isEmpty()) {
            TextView.INVISIBLE
        } else {
            TextView.VISIBLE
        }

        if (hudVisible) {
            hud.text = buildHud()
            hud.visibility = TextView.VISIBLE
        } else {
            hud.visibility = TextView.GONE
        }
    }

    private fun buildHud(): String {
        val ctrl = session.control
        return buildString {
            appendLine("CTVLink  ${if (session.streaming) "投屏中" else "未开流"}")
            appendLine("来自: ${ctrl?.connectedHostName ?: "-"}")
            // 音画偏移是设置项，调好后不需要常看；实时帧率才是判断卡不卡的关键指标。
            val fps = session.displayFps
            append("实时帧率: %.1f fps".format(fps))
            if (session.streaming && fps < 20) append("  (偏低)")
        }
    }

    /** 退出确认覆盖层（同窗口，不遮挡 SurfaceView）。 */
    private var confirmLayer: View? = null
    private var confirmExitBtn: TextView? = null
    private var confirmStayBtn: TextView? = null

    override fun onKeyDown(keyCode: Int, event: KeyEvent): Boolean {
        when (keyCode) {
            KeyEvent.KEYCODE_DPAD_CENTER, KeyEvent.KEYCODE_ENTER -> {
                hudVisible = !hudVisible
                refresh()
                return true
            }
            KeyEvent.KEYCODE_BACK -> {
                /* 遥控器返回键必须二次确认。
                 *
                 * 电视遥控器的返回键就在方向键正下方，误触概率很高，
                 * 而一旦退出就要重新配对/开流，体验很差。
                 *
                 * 注意：这里**不能用 AlertDialog**。AlertDialog 是独立 Window，
                 * 会整块覆盖 SurfaceView，背景变成全黑（实测 HUD 还在跳帧率、
                 * 画面却是黑的，用户会以为卡死了）。改成同一 Window 内的覆盖层，
                 * 半透明压暗背景，投屏画面仍然可见。
                 */
                if (confirmLayer?.visibility == View.VISIBLE) {
                    hideExitConfirm()
                } else {
                    showExitConfirm()
                }
                return true
            }
        }
        return super.onKeyDown(keyCode, event)
    }

    /** 构建"退出投屏"确认层。半透明黑底 + 居中卡片，焦点默认在"继续投屏"。 */
    private fun buildExitConfirm(root: FrameLayout): View {
        val overlay = FrameLayout(this).apply {
            setBackgroundColor(0xB3000000.toInt())
            visibility = View.GONE
            isFocusable = true
            isFocusableInTouchMode = true
        }

        val card = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            setPadding(dp(40), dp(32), dp(40), dp(28))
            background = android.graphics.drawable.GradientDrawable().apply {
                setColor(0xFF2B2D31.toInt())
                cornerRadius = dp(12).toFloat()
            }
        }

        card.addView(TextView(this).apply {
            text = "退出投屏"
            setTextColor(0xFFE8EAED.toInt())
            setTextSize(TypedValue.COMPLEX_UNIT_SP, 22f)
        })
        card.addView(TextView(this).apply {
            text = "确定要断开与电脑的连接吗？"
            setTextColor(0xFF9AA0A6.toInt())
            setTextSize(TypedValue.COMPLEX_UNIT_SP, 16f)
            setPadding(0, dp(14), 0, dp(26))
        })

        val row = LinearLayout(this).apply {
            orientation = LinearLayout.HORIZONTAL
            gravity = android.view.Gravity.END
        }
        confirmStayBtn = tvButton("继续投屏") { hideExitConfirm() }
        confirmExitBtn = tvButton("退出") {
            session.stopStreaming("user")
            finish()
        }
        row.addView(confirmStayBtn)
        row.addView(confirmExitBtn, LinearLayout.LayoutParams(
            LinearLayout.LayoutParams.WRAP_CONTENT,
            LinearLayout.LayoutParams.WRAP_CONTENT).apply { leftMargin = dp(24) })
        card.addView(row)

        overlay.addView(card, FrameLayout.LayoutParams(
            FrameLayout.LayoutParams.WRAP_CONTENT,
            FrameLayout.LayoutParams.WRAP_CONTENT,
            android.view.Gravity.CENTER))

        return overlay
    }

    private fun tvButton(label: String, onClick: () -> Unit): TextView =
        TextView(this).apply {
            text = label
            setTextSize(TypedValue.COMPLEX_UNIT_SP, 17f)
            setPadding(dp(20), dp(10), dp(20), dp(10))
            isFocusable = true
            isClickable = true
            setOnClickListener { onClick() }
            setOnFocusChangeListener { v, has ->
                (v as TextView).setTextColor(
                    if (has) 0xFF202124.toInt() else 0xFFE8EAED.toInt())
                v.background = android.graphics.drawable.GradientDrawable().apply {
                    cornerRadius = dp(8).toFloat()
                    setColor(if (has) 0xFF8AB4F8.toInt() else 0x00000000)
                }
            }
            setOnKeyListener { _, keyCode, ev ->
                if (ev.action == KeyEvent.ACTION_DOWN && keyCode == KeyEvent.KEYCODE_BACK) {
                    hideExitConfirm(); true
                } else false
            }
        }

    private fun showExitConfirm() {
        confirmLayer?.visibility = View.VISIBLE
        // 默认焦点给"继续投屏"：误按确认键时不会直接退出
        confirmStayBtn?.requestFocus()
    }

    private fun hideExitConfirm() {
        confirmLayer?.visibility = View.GONE
        runCatching { refresh() }
    }

    private fun dp(v: Int): Int =
        (v * resources.displayMetrics.density).toInt()

    override fun onDestroy() {
        handler.removeCallbacks(ticker)
        super.onDestroy()
    }
}
