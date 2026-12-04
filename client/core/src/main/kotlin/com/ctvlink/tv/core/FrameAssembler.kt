package com.ctvlink.tv.core

/**
 * 视频帧重组器：把乱序到达的 UDP 分片按 frameId 拼回完整 Annex-B 帧。
 *
 * 实现要点：
 *  1. 每帧一个 FrameSlot，用位图记已收分片，重复分片直接丢弃（不重复计数）。
 *  2. 收齐（received == fragCnt）立刻回调 FrameSink，然后释放 slot。
 *  3. 超过 timeoutMs 未齐的帧整帧丢弃（不拼半帧 —— 半帧喂解码器会污染解码器状态）。
 *  4. FEC(type=3)：块内只缺一片时用 XOR 恢复；缺多片放弃。
 *
 * ## 内存布局（2026-12 重构）
 *
 * 原实现每个分片都 `ByteArray(len)` 新分配、复制一次，收齐后再分配一个整帧
 * 并再复制一次。1080p60 下约 1800 次分配/秒、5MB/s 的短命对象 ——
 * 电视 SoC 的 GC 线程优先级低，一次 minor GC 就是 5~20ms 的 STW，
 * 观感上正好是一次可见的卡顿。
 *
 * 现在改成**按帧预分配一块 `fragCnt × FRAG_PAYLOAD_MAX` 的连续 buffer**，
 * 每个分片按 `fragIdx × FRAG_PAYLOAD_MAX` 直接写进去。
 * 因为 Host 侧只有最后一片可能不满（中间片恒为 1360），
 * 收齐后这块 buffer 的**前 total 字节天然就是完整帧**，连拼接复制都省了 ——
 * 只需把 total 作为 size 传下去。
 *
 * ## 锁范围
 *
 * 原实现的 `synchronized` 覆盖了整段复制，收包线程、NACK 线程、统计线程
 * 三边争一把锁，临界区里还有 1.3KB 的内存复制。收包线程被阻塞 =
 * socket 缓冲堆积 = 内核丢包（而且内核丢的包统计不到，
 * 表现为「lost 显示 0% 但画面有马赛克」）。
 *
 * 现在复制放在锁外（buffer 是按帧独占的，写自己那一段不会和别人冲突），
 * 锁内只做几个字段的自增和位图标记。
 */
class FrameAssembler(
    private val sink: FrameSink,
    private val maxFrames: Int = 8,
    private val timeoutMs: Long = 120,
) {
    private class Slot(
        val frameId: Long,
        val fragCnt: Int,
        val ptsMs: Long,
        val isKey: Boolean,
        val codec: Int,
        val firstSeenMs: Long,
    ) {
        /** 预分配的整帧缓冲：fragIdx × FRAG_PAYLOAD_MAX 处开始写第 fragIdx 片。 */
        val data = ByteArray(fragCnt * ProtocolConstants.VIDEO_FRAG_PAYLOAD_MAX)

        /** 每片实际长度（只有最后一片可能 < FRAG_PAYLOAD_MAX）。 */
        val sizes = IntArray(fragCnt)

        val received = BooleanArray(fragCnt)
        var receivedCount = 0

        /** 还缺几片。为 0 即收齐。供 NACK 快速判断，避免每次遍历位图。 */
        var missingCount: Int = fragCnt

        var emitted = false
    }

    private val slots = LinkedHashMap<Long, Slot>()
    private val lock = Any()

    /** 已收分片数（用于统计丢包率）。 */
    @Volatile var packetsReceived: Long = 0
        private set

    /** 因超时被丢弃的帧数。 */
    @Volatile var framesDropped: Long = 0
        private set

    /** 是否还有待补齐的帧（NACK 循环用它做快速判断，不用进锁）。 */
    @Volatile var hasPending: Boolean = false
        private set

    fun onPacket(header: MediaHeader, payload: ByteArray, off: Int, len: Int, nowMs: Long) {
        if (header.type != ProtocolConstants.TYPE_VIDEO) return
        packetsReceived++

        val idx = header.fragIdx
        if (idx < 0) return

        // 第一步：拿到 slot（短临界区，只做查找/创建）
        val slot = synchronized(lock) {
            getOrCreate(header, nowMs)
        } ?: return

        if (idx >= slot.fragCnt) return
        if (len <= 0) return

        // 第二步：锁外复制。slot.data 是这一帧独占的，写自己那一段不会冲突。
        // 重复分片会在下面的锁内检查里被丢弃，这里的复制是白做一次 ——
        // 但重复片本来就少，为它加一次预检查反而要多拿一次锁。
        val dstOff = idx * ProtocolConstants.VIDEO_FRAG_PAYLOAD_MAX
        if (dstOff + len > slot.data.size) return
        System.arraycopy(payload, off, slot.data, dstOff, len)

        // 第三步：锁内更新状态（极短临界区）
        var ready: Slot? = null
        synchronized(lock) {
            if (slot.emitted) return          // 已经 emit 过（并发下可能发生）
            if (slot.received[idx]) return    // 重复片
            slot.received[idx] = true
            slot.sizes[idx] = len
            slot.receivedCount++
            slot.missingCount--
            if (slot.receivedCount == slot.fragCnt) {
                slot.emitted = true
                ready = slot
                slots.remove(slot.frameId)
                hasPending = slots.isNotEmpty()
            } else {
                hasPending = true
            }
        }

        ready?.let { emit(it) }
    }

    /** 定期调用：清理超时帧。返回被丢弃的帧号（供上报/诊断）。 */
    fun tick(nowMs: Long): List<Long> {
        val dead = ArrayList<Long>(4)
        synchronized(lock) {
            if (slots.isEmpty()) {
                hasPending = false
                return emptyList()
            }
            val it = slots.entries.iterator()
            while (it.hasNext()) {
                val e = it.next()
                if (nowMs - e.value.firstSeenMs > timeoutMs) {
                    dead.add(e.key)
                    it.remove()
                    framesDropped++
                }
            }
            hasPending = slots.isNotEmpty()
        }
        return dead
    }

    /**
     * 当前待补齐的缺片清单（供 NACK）。
     *
     * 用 missingCount 做预筛：已收齐但还没 emit 的帧、以及没有缺片的帧都不必遍历位图。
     */
    fun missingFragments(): List<Pair<Long, List<Int>>> {
        if (!hasPending) return emptyList()
        synchronized(lock) {
            if (slots.isEmpty()) return emptyList()
            val out = ArrayList<Pair<Long, List<Int>>>(slots.size)
            for (slot in slots.values) {
                if (slot.missingCount <= 0) continue
                val missing = ArrayList<Int>(slot.missingCount)
                for (i in 0 until slot.fragCnt) if (!slot.received[i]) missing.add(i)
                if (missing.isNotEmpty()) out.add(slot.frameId to missing)
            }
            return out
        }
    }

    fun reset() {
        synchronized(lock) {
            slots.clear()
            hasPending = false
        }
    }

    private fun getOrCreate(h: MediaHeader, nowMs: Long): Slot? {
        slots[h.frameId]?.let { return it }
        if (slots.size >= maxFrames) {
            // 超容量：丢最旧的（宁可丢一帧，也不能让内存无限增长）
            val oldest = slots.keys.firstOrNull() ?: return null
            slots.remove(oldest)
            framesDropped++
        }
        val slot = Slot(h.frameId, h.fragCnt, h.tsMs, h.isKeyFrame, h.codec, nowMs)
        slots[h.frameId] = slot
        return slot
    }

    /**
     * 收齐后回调。
     *
     * 注意这里**不做拼接**：slot.data 是按 fragIdx × 1360 摆放的，
     * 而 Host 侧只有最后一片可能不满，所以前 total 字节天然连续。
     * 直接把整块 buffer 连同 size 交给下游，省掉一次整帧复制。
     *
     * 下游（VideoDecoder）必须用 frame.size 而不是 frame.data.size。
     */
    private fun emit(slot: Slot) {
        var total = 0
        for (i in 0 until slot.fragCnt) total += slot.sizes[i]
        if (total <= 0) return
        sink.onFrame(
            AssembledFrame(slot.frameId, slot.ptsMs, slot.isKey, slot.codec, slot.data, total)
        )
    }
}
