namespace CTVLink.Core.Adaptive;

/// <summary>
/// 基于电视端 1Hz 上报的闭环码率控制器（设计文档 5.6）。
///
/// 关键点是**滞回**：降档 2 秒就触发，升档要连续 5 秒达标且每分钟最多 4 次。
/// 没有滞回的话，网络在阈值附近抖动会导致分辨率/码率反复跳变，每次都要重建编码器
/// 并让电视重配解码器，画面会周期性黑一下。
///
/// 本类不做 IO，纯粹是「上一秒统计 + 当前配置 → 下一秒配置」的函数，
/// 便于单元测试与跨端复用。
/// </summary>
public sealed class BitratePolicy : IBitratePolicy
{
    /// <summary>降级链：4K60 → 4K30 → 1440p60 → 1440p30 → 1080p60 → 1080p30。</summary>
    private sealed record Level(int W, int H, int Fps, int MaxKbps);

    /* MaxKbps 是**该档位允许的上限**，不是推荐值。
     *
     * 原来 1080p60 写 12000：用户把码率设成 18000，Action 一进来就被 ClampBitrate
     * 砍到 12000 —— 相当于用户设了也没用，画面比设置值糊一截，表现成"有时候模糊"。
     * 上限必须放宽到用户可设的范围，策略只负责在拥塞时往下压，不该无端封顶。
     */
    private static readonly Level[] Ladder =
    [
        new(3840, 2160, 60, 60000),
        new(3840, 2160, 30, 40000),
        new(2560, 1440, 60, 30000),
        new(2560, 1440, 30, 20000),
        /* 1080p60 封顶 20000。
         *
         * 曾放宽到 40000 想让高动态画面更清晰，实测反而更差：
         * 策略会把目标码率一路升到 40000，VBR 输出在 26000~40000 之间大幅摆动，
         * 电视端解码压力随之上升（decQ 到 6），画面在"清晰"和"掉帧"之间反复，
         * 观感上就是模糊/马赛克/拉扯交替出现。
         * 稳定在 20000 比忽高忽低更好看。 */
        new(1920, 1080, 60, 20000),
        new(1920, 1080, 30, 12000),
        /* 720p 档位。像素数是 1080p 的 44%，同样 20000kbps 下
         * 每像素码率翻倍多，画质提升很明显；电视端解码压力也小得多。 */
        new(1280, 720, 60, 20000),
        new(1280, 720, 30, 15000),
        /* 低档兜底：网络差时逐级降到这里，优先保流畅而不是清晰度。 */
        new(854, 480, 60, 8000),
        new(854, 480, 30, 5000),
        new(640, 360, 60, 4000),
        new(640, 360, 30, 2500),
    ];

    private const double SevereLoss = 0.08;
    private const double LightLoss = 0.03;
    private const double CleanLoss = 0.005;
    private const int SeverityHoldMs = 2000;
    /* 恢复要快。
     * 原来「稳住 5s 才升 10%，且每分钟最多 4 次」：一次网络抖动把码率打到 1200 后，
     * 爬回 6300 需要 4 分钟以上，用户感受就是「波动之后一直糊、恢复不过来」。
     * 网络抖动本就是短暂事件，干净链路下应该尽快回到目标码率。 */
    private const int StableHoldMs = 3000;
    private const int UpgradeHoldMs = 5000;
    private const int MaxUpgradesPerMinute = 15;

    /* 降档后的升档锁定期。
     *
     * 每次分辨率变化，电视端都要 release + 重建 MediaCodec（50~200ms 黑屏），
     * 新解码器还要等下一个 IDR 才能出图。
     * 网络在临界点抖动时会出现「降档 → 30 秒后升档 → 又降档」的循环，
     * 每次循环都黑一次屏 —— 比一直停在低档还难受。
     * 降档后 30 秒内禁止升分辨率（升帧率不受限，帧率变化不重建解码器）。 */
    private const long DowngradeLockMs = 30_000;

    private long _lastEvalMs;

    /* 启动热身：刚连上时电视的解码队列是空的，头几秒会集中排入一批帧，
     * decQ 瞬间到 5~10，看起来像拥塞，实际只是管线在填。
     * 实测启动后 10 秒内会被误判并降到 30fps/3000kbps，
     * 用户看到的就是"刚开始投屏就卡一下，过几秒才恢复"。
     * 这段时间只信丢包，不信队列深度。 */
    private const int WarmupMs = 5000;
    private long _firstEvalMs;
    private long _congestSinceMs;
    private long _lossSinceMs;
    private long _stableSinceMs;
    private long _upgradeSinceMs;
    private long _lastDowngradeMs;
    private long _starveSinceMs;
    private readonly Queue<long> _upgradeTimes = new();

    /// <summary>最近一次决策是否改变了配置（UI 可用来决定是否提示"已降档"）。</summary>
    public bool LastDecisionChanged { get; private set; }

    /// <summary>最近一次决策的原因，供诊断日志使用（空串表示无决策）。</summary>
    public string LastReason { get; private set; } = "";

    public EncoderConfig Next(StatsSample sample, EncoderConfig current)
    {
        LastDecisionChanged = false;
        LastReason = "";
        long now = Environment.TickCount64;

        // stats 理论上 1Hz，但可能重复到达；1 秒内只决策一次，避免抖动
        if (now - _lastEvalMs < 900) return current;
        _lastEvalMs = now;

        if (_firstEvalMs == 0) _firstEvalMs = now;
        bool warmingUp = now - _firstEvalMs < WarmupMs;

        var next = current.Clone();
        int idx = FindIndex(current);
        var level = Ladder[idx];

        /* dec_queue 的单位是**帧**（协议示例 "dec_queue":1）。
         * 30fps 下 4 帧≈133ms，属于完全正常的缓冲水位；原先用 >=4 判"严重拥塞"，
         * 每秒评估一次就砍 30% 码率，实测一路从 6300kbps 掉到 1200kbps，
         * 画面糊成一片。（这套阈值是按"队列积压=网络拥塞"的老思路定的，
         * 但解码队列有几帧属于管线正常深度，不是拥塞信号。）
         *
         * 现在只把「明显积压」当拥塞信号：10 帧≈330ms 才降档，8 帧才降帧率。
         * 真正的网络问题仍由 LostRate / RttMs 独立判断，灵敏度不受影响。
         */
        /* 第三类拥塞信号：**实际收帧率明显低于目标**。
         *
         * 用户把码率设到 18000（1080p60）时，如果链路只能跑 8~11fps，
         * 说明带宽根本喂不动这个码率 —— 此时丢包率可能还是 0%，
         * decQ 也只在 6 左右，光看这两个指标完全察觉不到问题，
         * 用户看到的就是"码率明明很高却一卡一卡的"。
         *
         * 用 recv_fps 相对目标帧率的比例来判断，比绝对阈值更稳。
         */
        /* 用"收到 / 发出"的比例判断，而不是"收到 / 目标帧率"。
         *
         * 静态画面会被采集循环 skip（画面没变化就不编），此时 SentFps 和 RecvFps
         * 一起降，链路是健康的；而拿 RecvFps 对比目标 60fps 会误判成带宽不足，
         * 实测把码率从 20000 一路砍到 4700，画面糊了帧率却没有任何改善。
         */
        bool starving = sample.SentFps > 5 && sample.RecvFps > 0
                        && sample.RecvFps < sample.SentFps * 0.75;

        bool severe = sample.LostRate > SevereLoss || sample.DecQueue >= 10;
        bool light = sample.LostRate > LightLoss;
        /* 电视解码队列的阈值下调。
         *
         * 实测游戏场景（60fps 全屏）下，decQ 稳定爬到 5~6，
         * 但旧阈值 >=8 才判拥塞 —— 结果是队列一直积压、
         * recv 从 52 一路掉到 29.9fps，而自适应全程没动作。
         * decQ 到 5 说明解码侧已经开始排队，再等就来不及了。
         */
        /* 阈值 5 太低：电视端 dec_queue 是 **RenderScheduler 的待渲染队列**，
         * 稳定 3~4 帧是 VSync 调度缓冲，属于正常水位。实测降到 30fps 后
         * decQ 长期停在 4 —— 既不够 5 去再降，又不够 2 去恢复，卡在 30fps 出不来。
         * 提到 8 让正常缓冲不误判；恢复阈值同步放宽到 5。 */
        bool latencyHigh = sample.RttMs > 150 || sample.DecQueue >= 8;
        bool clean = sample.LostRate < CleanLoss && sample.DecQueue <= 5;
        bool softDecode4K = level.W >= 3840 && sample.DecMs > 25.0;

        // ── 连续计时 ──────────────────────────────────────────────
        if (severe) _congestSinceMs = _congestSinceMs == 0 ? now : _congestSinceMs;
        else _congestSinceMs = 0;

        if (light) _lossSinceMs = _lossSinceMs == 0 ? now : _lossSinceMs;
        else _lossSinceMs = 0;

        if (clean) _stableSinceMs = _stableSinceMs == 0 ? now : _stableSinceMs;
        else _stableSinceMs = 0;

        /* recv 在 55~62 之间抖动是常态（电视端每帧解码耗时并不恒定），
         * 单次跌破 75% 就降码率会导致「降 → 恢复 → 再降」的反复，
         * 画质来回跳，观感比稳定在略低码率更差。要求连续 2 秒才认定。 */
        if (starving) _starveSinceMs = _starveSinceMs == 0 ? now : _starveSinceMs;
        else _starveSinceMs = 0;

        /* 1.5) 吞吐不足（收帧率远低于目标，但没丢包、解码队列也不高）：
         * 只降码率，保分辨率。画面本身是准的，降分辨率只会更糊。 */
        if (starving && !warmingUp && _starveSinceMs != 0
            && now - _starveSinceMs >= 2000 && current.BitrateKbps > 3000)
        {
            /* 先分清是"带宽喂不动"还是"电视解不动"。
             *
             * 两者都会表现为 recv < sent，但药方完全相反：
             *   带宽不足 → 降码率（帧本身编得动，只是送不过去）
             *   解码跟不上 → 降帧率（送得过去，但电视渲染不过来）
             *
             * 判据：UDP 链路带宽不足必然伴随丢包（lost 高）；
             * 若 lost 很低而 decQ 偏高，就是电视端的解码/渲染瓶颈。
             *
             * 原先一律降码率，实测电视解码慢时把 20000 砍到 9000 毫无改善 ——
             * 码率根本不是瓶颈，白糊一场。 */
            bool decodeBound = sample.DecQueue >= 6 || sample.DecMs > 22.0;
            if (decodeBound && current.Fps > 30)
            {
                next.Fps = Math.Max(30, current.Fps / 2);
                LastDecisionChanged = next.Fps != current.Fps;
                if (LastDecisionChanged) { ResetHolds(); _starveSinceMs = 0; }
                LastReason = $"starving-decode recv={sample.RecvFps:F1} sent={sample.SentFps:F1} " +
                             $"decQ={sample.DecQueue} decMs={sample.DecMs:F1} {current.Fps}->{next.Fps}fps";
                return next;
            }

            next.BitrateKbps = (int)Math.Max(3000, current.BitrateKbps * 0.75);
            ClampBitrate(next, level);
            LastDecisionChanged = next.BitrateKbps != current.BitrateKbps;
            if (LastDecisionChanged) { ResetHolds(); _starveSinceMs = 0; }
            LastReason = $"starving-bandwidth recv={sample.RecvFps:F1} sent={sample.SentFps:F1} " +
                         $"{current.BitrateKbps}->{next.BitrateKbps}";
            return next;
        }

        // 1) 严重拥塞 / 解码跟不上：降一档 + 码率 ×0.7
        if (severe && now - _congestSinceMs >= SeverityHoldMs)
        {
            if (idx < Ladder.Length - 1) idx++;
            _lastDowngradeMs = now;
            var target = Ladder[idx];
            next.Width = target.W;
            next.Height = target.H;
            next.Fps = Math.Min(next.Fps, target.Fps);
            next.BitrateKbps = (int)Math.Max(1200, current.BitrateKbps * 0.7);
            ClampBitrate(next, target);
            ResetHolds();
            LastDecisionChanged = true;
            LastReason = $"severe lost={sample.LostRate:F3} decQ={sample.DecQueue} " +
                         $"{current.Width}x{current.Height}@{current.Fps}->{next.Width}x{next.Height}@{next.Fps}";
            return next;
        }

        // 2) 轻度丢包：只降码率，保分辨率
        if (light && now - _lossSinceMs >= SeverityHoldMs)
        {
            next.BitrateKbps = (int)Math.Max(1200, current.BitrateKbps * 0.85);
            ClampBitrate(next, level);
            LastDecisionChanged = next.BitrateKbps != current.BitrateKbps;
            LastReason = $"loss {current.BitrateKbps}->{next.BitrateKbps} lost={sample.LostRate:F3}";
            return next;
        }

        // 3) 高 RTT / 解码队列堆积：60 → 30，保分辨率
        //    热身期内不降：启动阶段的队列堆积是正常的管线填充，不是拥塞。
        if (latencyHigh && !warmingUp && current.Fps > 30)
        {
            next.Fps = 30;
            LastDecisionChanged = true;
            LastReason = $"latencyHigh rtt={sample.RttMs} decQ={sample.DecQueue} fps {current.Fps}->30";
            return next;
        }

        // 4) 4K 软解征兆：降到 1440p（同帧率）
        if (softDecode4K)
        {
            next.Width = 2560;
            next.Height = 1440;
            next.BitrateKbps = Math.Min(next.BitrateKbps, 18000);
            LastDecisionChanged = true;
            return next;
        }

        // 5) 稳定回升：码率 ×1.1，顶到表值后再逐档升分辨率（每分钟≤4 次）
        if (clean && now - _stableSinceMs >= StableHoldMs)
        {
            _upgradeSinceMs = _upgradeSinceMs == 0 ? now : _upgradeSinceMs;
            while (_upgradeTimes.Count > 0 && now - _upgradeTimes.Peek() > 60_000) _upgradeTimes.Dequeue();
            bool canUpgrade = _upgradeTimes.Count < MaxUpgradesPerMinute;

            /* 帧率优先恢复。
             *
             * 降档链里「1080p60 / 1080p30」是两个独立档位，原来恢复时要求
             * 先把码率堆满当前档、再升档、再堆码率 —— 帧率排在最后，实际几乎永远回不去。
             * 而用户对流畅度（帧率）的感知远强于码率，所以只要上一档**分辨率相同、
             * 仅帧率更高**，网络干净时就直接把帧率拉回去，不占升档配额。
             */
            if (idx > 0 && Ladder[idx - 1].W == current.Width && Ladder[idx - 1].H == current.Height
                && current.Fps < Ladder[idx - 1].Fps && canUpgrade)
            {
                next.Fps = Ladder[idx - 1].Fps;
                _upgradeTimes.Enqueue(now);
                _upgradeSinceMs = now;
                LastDecisionChanged = true;
                return next;
            }

            if (next.BitrateKbps < level.MaxKbps)
            {
                if (canUpgrade)
                {
                    // ×1.3：少量多次容易长时间停在低码率，一次跨大一点更快恢复清晰度
                    next.BitrateKbps = (int)Math.Min(level.MaxKbps, current.BitrateKbps * 1.3);
                    if (next.BitrateKbps != current.BitrateKbps)
                    {
                        _upgradeTimes.Enqueue(now);
                        LastDecisionChanged = true;
                        LastReason = $"upgrade {current.BitrateKbps}->{next.BitrateKbps} decQ={sample.DecQueue}";
                    }
                }
            }
            else if (canUpgrade && now - _upgradeSinceMs >= UpgradeHoldMs && idx > 0
                     && now - _lastDowngradeMs >= DowngradeLockMs)
            {
                var up = Ladder[idx - 1];
                next.Width = up.W;
                next.Height = up.H;
                next.Fps = Math.Max(next.Fps, up.Fps);
                // 升分辨率时不要把码率砍下来：至少保持当前码率，只受目标档上限约束
                next.BitrateKbps = Math.Min(up.MaxKbps, Math.Max(next.BitrateKbps, (int)(up.MaxKbps * 0.6)));
                _upgradeTimes.Enqueue(now);
                _upgradeSinceMs = now;
                LastDecisionChanged = true;
            }
        }
        else
        {
            _upgradeSinceMs = 0;
        }

        return next;
    }

    /// <summary>把配置对回降级链。分辨率/帧率不在表里时取最接近且不超出的档位。</summary>
    private static int FindIndex(EncoderConfig cfg)
    {
        for (int i = 0; i < Ladder.Length; i++)
            if (Ladder[i].W == cfg.Width && Ladder[i].H == cfg.Height && Ladder[i].Fps == cfg.Fps)
                return i;

        for (int i = 0; i < Ladder.Length; i++)
            if (Ladder[i].W == cfg.Width && Ladder[i].H == cfg.Height)
                return i;

        // 找不到（例如源是 16:10）就按像素量选最近档
        long px = (long)cfg.Width * cfg.Height;
        int best = Ladder.Length - 1;
        long bestDiff = long.MaxValue;
        for (int i = 0; i < Ladder.Length; i++)
        {
            long diff = Math.Abs((long)Ladder[i].W * Ladder[i].H - px);
            if (diff < bestDiff) { bestDiff = diff; best = i; }
        }
        return best;
    }

    private static void ClampBitrate(EncoderConfig cfg, Level level)
    {
        cfg.BitrateKbps = Math.Clamp(cfg.BitrateKbps, 1200, level.MaxKbps);
        // 编码器普遍要求偶数分辨率
        if ((cfg.Width & 1) != 0) cfg.Width--;
        if ((cfg.Height & 1) != 0) cfg.Height--;
    }

    private void ResetHolds()
    {
        _congestSinceMs = 0;
        _lossSinceMs = 0;
        _stableSinceMs = 0;
        _upgradeSinceMs = 0;
    }
}
