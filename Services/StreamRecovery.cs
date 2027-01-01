namespace TiviMateWin.Services;

/// <summary>秒断恢复纯逻辑（v1.4.36，供 MainWindow 与测试共用）：
/// - 播放开始 3 秒内就断即秒断（demuxer 没建起来，分片 403 等），不是播着播着断网；
///   3 秒是 CCTV-1 事故里的实测秒断窗口（0–2 秒）；
/// - 触顶后秒断满 3 次自动跳下一台，每轮最多跳 2 次，再不行明确显示“无法播放”。</summary>
public static class StreamRecovery
{
    public const int FastFailSeconds = 3;
    public const int MaxAutoSkips = 2;
    public const string CannotPlayText = "无法播放，请手动重进";
    public static bool IsFastFail(TimeSpan sincePlayStart) => sincePlayStart < TimeSpan.FromSeconds(FastFailSeconds);
    public static bool ShouldAutoSkip(int fastFailStreak, int autoSkipsDone) => fastFailStreak >= 3 && autoSkipsDone < MaxAutoSkips;

    /// <summary>触顶日志是否该记（v1.4.46）：换了频道、或同频道上次记已超过 10 分钟才记。
    /// 看门狗每 8 秒调一次、错误事件也可能连发，三条触顶路径（重连上限/看门狗/错误）
    /// 共用这一条去重规则，各自维护自己的已记状态。</summary>
    public static bool CappedLogDue(string? loggedUrl, DateTime loggedUtc, string url, DateTime now)
        => loggedUrl != url || (now - loggedUtc).TotalMinutes > 10;

    // v1.4.63 直播卡顿：默认网络缓存 800ms 太小，清单/分片一抖就断（自家实测
    // 5000ms 能撑 100–146 秒）。默认改 3000ms；存量配置里正好是旧默认 800 的
    // 迁移到新默认，用户手动调过的其他值原样保留（仍钳制 200–10000）。
    public const int DefaultNetworkCacheMs = 3000;
    public const int LegacyDefaultNetworkCacheMs = 800;
    public static int MigrateNetworkCache(int storedMs)
        => storedMs == LegacyDefaultNetworkCacheMs
            ? DefaultNetworkCacheMs
            : Math.Clamp(storedMs, 200, 10000);

    // 缓冲/连接超时：看门狗每 4 秒一 tick，连续 5 tick（约 20 秒）还停在
    // Buffering/Opening 就判卡死重连——旧逻辑对这两个状态完全不监控，
    // 无限缓冲只能手动重进。
    public const int BufferingStuckTicks = 5;
    public static bool IsBufferingStuck(int bufferingTicks) => bufferingTicks >= BufferingStuckTicks;

    // 重连退避：第 1 次等 4 秒（等 HLS 清单轮换掉坏分片），之后 8/15/30，
    // 封顶 60 秒——旧逻辑错误路径立即重播、撞同一批坏分片。
    public static int ReconnectDelaySeconds(int attempt) => attempt switch
    {
        <= 1 => 4,
        2 => 8,
        3 => 15,
        4 => 30,
        _ => 60,
    };

    // 停滞降频重试：前 3 次照常重连，之后不再永久停手，改为每 60 秒
    // 再试一次——源恢复后能自己播回来，又不刷屏死循环。
    public const int StallFastRetries = 3;
    public const int StallSlowRetrySeconds = 60;
    public static bool StallRetryDue(int retryCount, DateTime lastStallRetryAt, DateTime now)
        => retryCount < StallFastRetries
           || (now - lastStallRetryAt).TotalSeconds >= StallSlowRetrySeconds;

    // v1.4.65 小窗/独立频道窗口看门狗与主窗口对齐：
    // - 触顶不再永久停手：上限内照常重播，触顶后每 60 秒慢重试一次
    //   （旧逻辑独立窗口触顶直接停看门狗、小窗停表显示点击重播，源恢复了也播不回来）；
    // - 稳定播放清零：连续 3 个看门狗 tick（4 秒一 tick，约 12 秒）在播即算播稳，
    //   重试计数清零（旧逻辑独立窗口计数只在用户手动播放时清零，几小时里累计
    //   3 次偶发断流就把上限耗光，之后再断永远不自愈；主窗口播稳 10 秒清零同理）。
    public const int WatchdogSlowRetrySeconds = 60;
    public static bool WatchdogRetryDue(int retries, int cap, DateTime lastRetryAt, DateTime now)
        => retries < cap
           || (now - lastRetryAt).TotalSeconds >= WatchdogSlowRetrySeconds;

    public const int StablePlayTicksToReset = 3;
    public static bool IsStablePlay(int playingTicks) => playingTicks >= StablePlayTicksToReset;

    // v1.4.66 主窗口播稳清零（时长口径）：Playing 后连续播满 10 秒才算播稳。
    // 小窗/独立窗口 v1.4.65 已修 Time 恒 0 的流永不清零，主窗口看门狗却在
    // t<=0 分支直接 return、播稳清零只在位置前进分支——这类流自动重连成功后
    // 播几小时，_failCount/_recentFailedUrls 也永不清零，下一次出错直接按旧
    // 失败链跳台/停手、备用线路永远算已失败。播稳判定只看持续时长，与位置
    // 是否前进解耦，t<=0 分支同样走。
    public const int StablePlayResetSeconds = 10;
    public static bool IsStablePlayDuration(DateTime playingSinceUtc, DateTime nowUtc)
        => playingSinceUtc != DateTime.MinValue
           && (nowUtc - playingSinceUtc).TotalSeconds >= StablePlayResetSeconds;

    // v1.4.67 直播停滞不恢复（2026-12-21 笔记本 CCTV财经画面冻住、底部「连接中…」、
    // 时间 00:00，后端清单序号正常推进）：看门狗三处盲区——
    // ① Buffering/Opening 超时分支要求 !IsPlaying，libvlc 重缓冲/重连时 IsPlaying
    //    可能为 true，分支永不触发；② Time 恒 0 时直接跳过停滞检测；
    // ③ 后台进度读阻塞时缓存变旧，注释说超 8 秒算停滞、代码却没查缓存年龄。
    // 修法纯逻辑如下，MainWindow/PipWindow/ChannelWindow 共用。

    /// <summary>是否该给 Buffering/Opening 计时（v1.4.67）：故意不带 IsPlaying
    /// 参数——重缓冲时 IsPlaying 可能为 true，旧逻辑以它为前提导致永不判卡死。
    /// 暂停/小窗效果（主播放器故意停着）仍排除，非直播不自动重连。</summary>
    public static bool ShouldCountBuffering(bool hasCurrent, bool isPaused,
        bool pipEffectActive, bool isLive, bool isBufferingOrOpening)
        => hasCurrent && !isPaused && !pipEffectActive && isLive && isBufferingOrOpening;

    /// <summary>Buffering 这一 tick 是否算卡住（v1.4.67）：位置还在前进说明画面
    /// 在出（个别流状态停在 Buffering 但正常播），不计数防误杀；位置冻结或
    /// Time 恒 0（没法证明在前进）才计数，满 BufferingStuckTicks 判卡死。</summary>
    public static bool BufferingTickCounts(long timeMs, long lastTimeMs)
        => !(timeMs > 0 && lastTimeMs > 0 && timeMs != lastTimeMs);

    // 后台进度读阻塞判定：进度每 500ms 读一次，缓存 12 秒没更新说明原生读
    // 本身卡住了（流卡住时 get_time/is_playing 阻塞，v1.4.37 转储已证实），
    // 此时缓存里的状态/位置全是旧的，拿它判断没有意义，直接判播放器卡死重连。
    public const int PlayerReadStaleSeconds = 12;
    public static bool IsPlayerReadStale(DateTime readAtUtc, DateTime nowUtc)
        => readAtUtc != DateTime.MinValue
           && (nowUtc - readAtUtc).TotalSeconds >= PlayerReadStaleSeconds;

    // v1.4.69 后台读弃读：单飞守卫此前只在读返回时释放——原生读真卡死
    // （阻塞不返回）时守卫永不释放，后续轮询全部被挡，缓存永远过期，
    // 看门狗判卡死重播后新播放明明播起来了，缓存仍是旧的，12 秒后又被
    // 判卡死杀掉，如此循环烧光重连上限。读满 12 秒没返回就弃掉它、允许
    // 起新读；被弃的旧读迟到返回时靠代号丢弃，不写缓存、不清新读的守卫。
    public static bool ShouldAbandonPlayerRead(DateTime readStartedUtc, DateTime nowUtc)
        => readStartedUtc != DateTime.MinValue
           && (nowUtc - readStartedUtc).TotalSeconds >= PlayerReadStaleSeconds;

    // Time 恒 0 的流没法靠位置判停滞，改看缓冲百分比：百分比停在 <100 且
    // 20 秒没变化（与 Buffering 超时同一口径）判卡死；正常播放的 Time 恒 0
    // 流百分比到 100（Playing 事件清到 100），不会误杀；百分比还在变化
    // （正常缓冲中）也不判。
    public const int ZeroTimeBufferStuckSeconds = 20;
    public static bool IsZeroTimeBufferStalled(long timeMs, float bufferPercent,
        DateTime bufferPercentChangedAtUtc, DateTime nowUtc)
        => timeMs <= 0
           && bufferPercent >= 0 && bufferPercent < 100
           && bufferPercentChangedAtUtc != DateTime.MinValue
           && (nowUtc - bufferPercentChangedAtUtc).TotalSeconds >= ZeroTimeBufferStuckSeconds;

    /// <summary>Time 恒 0 时能否走播稳清零（v1.4.67）：缓冲百分比停在 &lt;100
    /// 说明还在重缓冲，不算播稳、不能清失败链；百分比未知（没收到过缓冲
    /// 事件）或已到 100 才清。</summary>
    public static bool CanResetStableChainZeroTime(float bufferPercent)
        => bufferPercent < 0 || bufferPercent >= 100;

    /// <summary>看门狗判卡死后排的延迟重连，到期时是否已真恢复可取消
    /// （v1.4.67）：旧逻辑 IsPlaying 为真就取消——而判卡死的前提正是
    /// IsPlaying 可能为真却冻住，取消等于把修复抵消。真恢复的口径：
    /// 后台读缓存新鲜（读没卡住）且状态已回到 Playing。</summary>
    public static bool WatchdogReconnectRecovered(bool cacheFresh, bool statePlaying)
        => cacheFresh && statePlaying;

    // v1.4.68 停播判定盲区（三窗共有）：状态停在 Playing、IsPlaying 却为 false
    // （画面冻住、非用户暂停——暂停已由各窗 _isPaused 守卫排除）时，旧逻辑
    // 既不进停播分支（只认 Stopped/Ended/Error）也不进位置停滞分支
    // （要求 IsPlaying），冻住永不恢复。持续 2 tick（约 8 秒）按停播重连，
    // 瞬时状态抖动不会误杀。
    // v1.4.69：NothingSpecial 同理——流死后状态落回 NothingSpecial 且未播时
    // 三窗同样没有任何分支接得住；开播瞬间可能短暂出现，靠各窗 2 tick
    // 防抖（小窗本版补齐）避开误杀。
    // v1.4.70：Paused 是最后一个没覆盖的 VLCState——三窗所有有意暂停都置
    // _isPaused（主窗口含新窗口暂停、小窗暂停键；独立窗口根本没有暂停），
    // 看门狗入口已排除 _isPaused/小窗效果，所以走到这里的 Paused 只可能是
    // 非用户暂停（音频设备切换/流不连续时 libvlc 自行落入 Paused），旧逻辑
    // 三窗都直接 return，画面冻住永不恢复。纳入停播判定，2 tick 防抖照旧。
    public static bool IsStopLikeState(bool isPlaying, bool stoppedEndedError,
        bool statePlaying, bool nothingSpecial = false, bool paused = false)
        => !isPlaying && (stoppedEndedError || statePlaying || nothingSpecial || paused);

    /// <summary>退避重播任务到期时能否清排队标志（v1.4.70）：小窗/独立窗口
    /// 手动播放会重置排队标志并递增播放代号，之后新错误可再排一次退避；
    /// 旧任务到期无条件清标志会把新排队的标志清掉，看门狗/EndReached 抢先
    /// 立即重播、错误还能再排第二次，烧重试上限（主窗口 v1.4.66 已按 URL
    /// 修同款，小窗/独立窗口漏了）。代号没变（标志还是自己的）才清。</summary>
    public static bool ShouldClearRetryPending(int taskGeneration, int currentGeneration)
        => taskGeneration == currentGeneration;

    /// <summary>位置冻结是否该计停滞重播（v1.4.71）：只有直播流才重播——
    /// 主窗口/小窗位置停滞分支此前没查直播（独立窗口有查），点播/本地文件
    /// 缓冲冻住 8 秒就被从头重播、进度丢失还烧重试上限；非直播位置冻结
    /// 只清停滞计数等它自己恢复，位置前进的播稳清零照走。</summary>
    public static bool ShouldCountPositionStall(bool isLive) => isLive;

    /// <summary>暂停恢复时是否刷新缓冲百分比变化时刻给宽限（v1.4.74）：
    /// 百分比停在 0–99 说明暂停前还在缓冲，暂停期间百分比冻住不算卡死，
    /// 恢复时刷新时刻给满 20 秒宽限，否则 Time 恒 0 的流恢复后第一个
    /// 看门狗 tick 就按暂停时长误判卡死重连。百分比未知（-1）或已到
    /// 100 不用刷新（恒 0 停滞判定本来就不接这两种）。</summary>
    public static bool ShouldRefreshBufferGrace(float bufferPercent)
        => bufferPercent >= 0 && bufferPercent < 100;
}
