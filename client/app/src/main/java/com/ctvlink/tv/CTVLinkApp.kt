package com.ctvlink.tv

import android.app.Application
import com.ctvlink.tv.session.SessionController

/**
 * 进程级单例宿主：会话要跨 PairActivity / PlayerActivity 存活，
 * 放在 Application 里最省事，也避免 Activity 重建时把解码器一起弄丢。
 */
class CTVLinkApp : Application() {

    lateinit var session: SessionController
        private set

    override fun onCreate() {
        super.onCreate()
        session = SessionController(this)
    }
}
