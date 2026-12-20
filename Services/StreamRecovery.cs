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
}
