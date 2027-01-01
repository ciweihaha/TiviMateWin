using System.Net;
using TiviMateWin.Services;
using Xunit;

namespace TiviMateWin.Tests;

/// <summary>秒断恢复测试（v1.4.36）：CCTV-1 事故——播放列表 200 但首个分片 403，
/// VLC 建不出 demuxer，0–2 秒就 EndReached；重连上限必须管住所有路径，
/// 触顶后秒断死流自动跳下一台（每轮最多 2 次），再不行明确显示“无法播放”。</summary>
public class StreamRecoveryTests
{
    [Fact]
    public void IsFastFail_Within3s_IsFastFail()
    {
        Assert.True(StreamRecovery.IsFastFail(TimeSpan.FromSeconds(0.5)));
        Assert.True(StreamRecovery.IsFastFail(TimeSpan.FromSeconds(2)));
        Assert.True(StreamRecovery.IsFastFail(TimeSpan.FromSeconds(2.9)));
    }

    [Fact]
    public void IsFastFail_After3s_NotFastFail()
    {
        Assert.False(StreamRecovery.IsFastFail(TimeSpan.FromSeconds(3)));
        Assert.False(StreamRecovery.IsFastFail(TimeSpan.FromSeconds(10)));
        Assert.False(StreamRecovery.IsFastFail(TimeSpan.FromMinutes(1)));
    }

    [Fact]
    public void ShouldAutoSkip_FastFail3Times_FirstSkip_Allowed()
    {
        Assert.True(StreamRecovery.ShouldAutoSkip(fastFailStreak: 3, autoSkipsDone: 0));
        Assert.True(StreamRecovery.ShouldAutoSkip(fastFailStreak: 5, autoSkipsDone: 1));
    }

    [Fact]
    public void ShouldAutoSkip_TooFewFastFails_NoSkip()
    {
        Assert.False(StreamRecovery.ShouldAutoSkip(fastFailStreak: 0, autoSkipsDone: 0));
        Assert.False(StreamRecovery.ShouldAutoSkip(fastFailStreak: 2, autoSkipsDone: 0));
    }

    [Fact]
    public void ShouldAutoSkip_AlreadySkippedTwice_Stops()
    {
        Assert.False(StreamRecovery.ShouldAutoSkip(fastFailStreak: 3, autoSkipsDone: 2));
        Assert.False(StreamRecovery.ShouldAutoSkip(fastFailStreak: 9, autoSkipsDone: 2));
    }

    [Fact]
    public void CannotPlayText_ContainsCannotPlay()
    {
        Assert.Contains("无法播放", StreamRecovery.CannotPlayText);
    }

    [Fact]
    public void TryGetFirstSegmentUrl_AbsoluteFirstSegment()
    {
        const string playlist = "#EXTM3U\n#EXT-X-VERSION:3\n#EXT-X-MEDIA-SEQUENCE:100\n#EXTINF:5.36,\nhttps://cdn.example.com/a/1.ts?svrtime=1&pid=2\n#EXTINF:5.36,\nhttps://cdn.example.com/a/2.ts?svrtime=1&pid=2\n";
        Assert.True(HlsSegmentProbe.TryGetFirstSegmentUrl(playlist, "https://relay.example.com/ysp/cctv1.m3u8", out var url));
        Assert.Equal("https://cdn.example.com/a/1.ts?svrtime=1&pid=2", url);
    }

    [Fact]
    public void TryGetFirstSegmentUrl_RelativeSegment_ResolvedAgainstPlaylist()
    {
        const string playlist = "#EXTM3U\n#EXTINF:5.0,\nseg-100.ts\n";
        Assert.True(HlsSegmentProbe.TryGetFirstSegmentUrl(playlist, "https://relay.example.com/ysp/cctv1.m3u8", out var url));
        Assert.Equal("https://relay.example.com/ysp/seg-100.ts", url);
    }

    [Fact]
    public void TryGetFirstSegmentUrl_NoSegments_ReturnsFalse()
    {
        Assert.False(HlsSegmentProbe.TryGetFirstSegmentUrl("#EXTM3U\n#EXT-X-ENDLIST\n", "https://h/p.m3u8", out _));
        Assert.False(HlsSegmentProbe.TryGetFirstSegmentUrl("", "https://h/p.m3u8", out _));
        Assert.False(HlsSegmentProbe.TryGetFirstSegmentUrl("   \n\n  ", "https://h/p.m3u8", out _));
    }

    private sealed class CannedHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _respond;
        public CannedHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) => _respond = respond;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(_respond(request));
    }

    [Fact]
    public async Task ProbeFirstSegmentAsync_Segment403_Reports403()
    {
        const string playlist = "#EXTM3U\n#EXTINF:5.36,\nhttps://cdn.example.com/a/1.ts?svrtime=1\n";
        var handler = new CannedHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith(".m3u8"))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(playlist) };
            return new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("<html>forbidden</html>") };
        });
        using var http = new HttpClient(handler);
        var r = await HlsSegmentProbe.ProbeFirstSegmentAsync(http, "https://relay.example.com/ysp/cctv1.m3u8", CancellationToken.None);
        Assert.Equal(200, r.PlaylistStatus);
        Assert.Equal(403, r.SegmentStatus);
        Assert.Null(r.Error);
        Assert.EndsWith("/a/1.ts?svrtime=1", r.SegmentUrl);
    }

    [Fact]
    public async Task ProbeFirstSegmentAsync_SegmentOk_ReportsBytes()
    {
        const string playlist = "#EXTM3U\n#EXTINF:5.36,\nhttps://cdn.example.com/a/1.ts\n";
        var segBytes = new byte[1000];
        segBytes[0] = 0x47; // TS sync byte
        var handler = new CannedHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith(".m3u8"))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(playlist) };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(segBytes) };
        });
        using var http = new HttpClient(handler);
        var r = await HlsSegmentProbe.ProbeFirstSegmentAsync(http, "https://relay.example.com/ysp/cctv1.m3u8", CancellationToken.None);
        Assert.Equal(200, r.PlaylistStatus);
        Assert.Equal(200, r.SegmentStatus);
        Assert.Equal(1000, r.SegmentBytes);
        Assert.Null(r.Error);
    }

    [Fact]
    public async Task ProbeFirstSegmentAsync_Playlist404_ReportsPlaylistError()
    {
        var handler = new CannedHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        using var http = new HttpClient(handler);
        var r = await HlsSegmentProbe.ProbeFirstSegmentAsync(http, "https://relay.example.com/ysp/cctv1.m3u8", CancellationToken.None);
        Assert.Equal(404, r.PlaylistStatus);
        Assert.Null(r.SegmentStatus);
        Assert.NotNull(r.Error);
    }

    // v1.4.59：主播放列表跟随——多码率源先返回主清单，里面第一条 URI 是 variant
    // 清单地址、不是分片；旧实现直接把它当分片探，variant 清单文本 200 + 字节数
    // 会谎报“分片能下”，秒断诊断被误导。
    [Fact]
    public void IsMasterPlaylist_MasterPlaylist_True()
    {
        const string master = "#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=2500000,RESOLUTION=1280x720\n720p.m3u8\n#EXT-X-STREAM-INF:BANDWIDTH=800000,RESOLUTION=640x360\n360p.m3u8\n";
        Assert.True(HlsSegmentProbe.IsMasterPlaylist(master));
    }

    [Fact]
    public void IsMasterPlaylist_MediaPlaylist_False()
    {
        const string media = "#EXTM3U\n#EXT-X-VERSION:3\n#EXT-X-MEDIA-SEQUENCE:100\n#EXTINF:5.36,\nhttps://cdn.example.com/a/1.ts\n";
        Assert.False(HlsSegmentProbe.IsMasterPlaylist(media));
        Assert.False(HlsSegmentProbe.IsMasterPlaylist(""));
        Assert.False(HlsSegmentProbe.IsMasterPlaylist("   \n\n  "));
    }

    [Fact]
    public async Task ProbeFirstSegmentAsync_MasterPlaylist_FollowsVariantToSegment403()
    {
        const string master = "#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=2500000,RESOLUTION=1280x720\nhttps://cdn.example.com/720p.m3u8\n#EXT-X-STREAM-INF:BANDWIDTH=800000\nhttps://cdn.example.com/360p.m3u8\n";
        const string media = "#EXTM3U\n#EXTINF:5.36,\nhttps://cdn.example.com/a/1.ts?svrtime=1\n";
        var handler = new CannedHandler(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/master.m3u8")) return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(master) };
            if (path.EndsWith("/720p.m3u8")) return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(media) };
            return new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("<html>forbidden</html>") };
        });
        using var http = new HttpClient(handler);
        var r = await HlsSegmentProbe.ProbeFirstSegmentAsync(http, "https://relay.example.com/ysp/master.m3u8", CancellationToken.None);
        Assert.Equal(200, r.PlaylistStatus);
        // 关键：报的是真实分片的 403，而不是 variant 清单的 200。
        Assert.Equal(403, r.SegmentStatus);
        Assert.Null(r.Error);
        Assert.EndsWith("/a/1.ts?svrtime=1", r.SegmentUrl);
    }

    [Fact]
    public async Task ProbeFirstSegmentAsync_MasterPlaylist_RelativeVariant_ResolvedAgainstVariant()
    {
        const string master = "#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=2500000\n720p.m3u8\n";
        const string media = "#EXTM3U\n#EXTINF:5.0,\nseg-1.ts\n";
        var segBytes = new byte[500];
        segBytes[0] = 0x47;
        var handler = new CannedHandler(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/master.m3u8")) return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(master) };
            if (path.EndsWith("/720p.m3u8")) return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(media) };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(segBytes) };
        });
        using var http = new HttpClient(handler);
        var r = await HlsSegmentProbe.ProbeFirstSegmentAsync(http, "https://relay.example.com/ysp/master.m3u8", CancellationToken.None);
        Assert.Equal(200, r.PlaylistStatus);
        Assert.Equal(200, r.SegmentStatus);
        Assert.Equal(500, r.SegmentBytes);
        // 相对分片按 variant 清单地址解析，而不是按主清单地址。
        Assert.Equal("https://relay.example.com/ysp/seg-1.ts", r.SegmentUrl);
    }

    [Fact]
    public async Task ProbeFirstSegmentAsync_MasterPlaylist_Variant404_ReportsError()
    {
        const string master = "#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=2500000\nhttps://cdn.example.com/720p.m3u8\n";
        var handler = new CannedHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/master.m3u8"))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(master) };
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        using var http = new HttpClient(handler);
        var r = await HlsSegmentProbe.ProbeFirstSegmentAsync(http, "https://relay.example.com/ysp/master.m3u8", CancellationToken.None);
        Assert.Equal(200, r.PlaylistStatus);
        Assert.Null(r.SegmentStatus);
        Assert.Null(r.SegmentUrl);
        Assert.Contains("variant", r.Error);
    }

    // v1.4.46：触顶日志去重——看门狗每 8 秒调一次、错误事件可连发，
    // 同频道 10 分钟内只记一条，换频道或过 10 分钟才再记。
    [Fact]
    public void CappedLogDue_FirstTime_Due()
    {
        var now = new DateTime(2026, 12, 2, 5, 0, 0, DateTimeKind.Utc);
        Assert.True(StreamRecovery.CappedLogDue(null, DateTime.MinValue, "http://a.m3u8", now));
    }

    [Fact]
    public void CappedLogDue_SameUrlWithin10Min_NotDue()
    {
        var now = new DateTime(2026, 12, 2, 5, 0, 0, DateTimeKind.Utc);
        Assert.False(StreamRecovery.CappedLogDue("http://a.m3u8", now.AddMinutes(-1), "http://a.m3u8", now));
        Assert.False(StreamRecovery.CappedLogDue("http://a.m3u8", now.AddMinutes(-10), "http://a.m3u8", now));
    }

    [Fact]
    public void CappedLogDue_SameUrlAfter10Min_Due()
    {
        var now = new DateTime(2026, 12, 2, 5, 0, 0, DateTimeKind.Utc);
        Assert.True(StreamRecovery.CappedLogDue("http://a.m3u8", now.AddMinutes(-11), "http://a.m3u8", now));
    }

    [Fact]
    public void CappedLogDue_DifferentUrl_Due()
    {
        var now = new DateTime(2026, 12, 2, 5, 0, 0, DateTimeKind.Utc);
        Assert.True(StreamRecovery.CappedLogDue("http://a.m3u8", now, "http://b.m3u8", now));
    }

    // v1.4.63 直播卡顿：旧默认缓存 800 迁移 3000，手动值保留并钳制。
    [Fact]
    public void MigrateNetworkCache_LegacyDefault800_Becomes3000()
        => Assert.Equal(3000, StreamRecovery.MigrateNetworkCache(800));

    [Fact]
    public void MigrateNetworkCache_ManualValue_KeptAndClamped()
    {
        Assert.Equal(5000, StreamRecovery.MigrateNetworkCache(5000));
        Assert.Equal(200, StreamRecovery.MigrateNetworkCache(50));
        Assert.Equal(10000, StreamRecovery.MigrateNetworkCache(99999));
        Assert.Equal(3000, StreamRecovery.DefaultNetworkCacheMs);
    }

    [Fact]
    public void IsBufferingStuck_FiveTicks_Stuck()
    {
        Assert.False(StreamRecovery.IsBufferingStuck(4));
        Assert.True(StreamRecovery.IsBufferingStuck(5));
        Assert.True(StreamRecovery.IsBufferingStuck(9));
    }

    [Fact]
    public void ReconnectDelaySeconds_BackoffCapped60()
    {
        Assert.Equal(4, StreamRecovery.ReconnectDelaySeconds(1));
        Assert.Equal(8, StreamRecovery.ReconnectDelaySeconds(2));
        Assert.Equal(15, StreamRecovery.ReconnectDelaySeconds(3));
        Assert.Equal(30, StreamRecovery.ReconnectDelaySeconds(4));
        Assert.Equal(60, StreamRecovery.ReconnectDelaySeconds(5));
        Assert.Equal(60, StreamRecovery.ReconnectDelaySeconds(20));
    }

    [Fact]
    public void StallRetryDue_FirstThreeFast_ThenEvery60s()
    {
        var now = new DateTime(2026, 12, 19, 9, 0, 0, DateTimeKind.Utc);
        Assert.True(StreamRecovery.StallRetryDue(0, now, now));
        Assert.True(StreamRecovery.StallRetryDue(2, now, now));
        Assert.False(StreamRecovery.StallRetryDue(3, now.AddSeconds(-30), now));
        Assert.True(StreamRecovery.StallRetryDue(3, now.AddSeconds(-60), now));
        Assert.True(StreamRecovery.StallRetryDue(9, now.AddMinutes(-5), now));
    }

    // v1.4.65：小窗/独立窗口看门狗触顶降频——上限内照常重播，触顶后每 60 秒慢重试，
    // 不再永久停手（源恢复后能自己播回来）。
    [Fact]
    public void WatchdogRetryDue_UnderCap_AlwaysDue()
    {
        var now = new DateTime(2026, 12, 20, 11, 0, 0, DateTimeKind.Utc);
        Assert.True(StreamRecovery.WatchdogRetryDue(0, 3, now, now));
        Assert.True(StreamRecovery.WatchdogRetryDue(2, 3, now, now));
        Assert.True(StreamRecovery.WatchdogRetryDue(1, 2, now, now));
    }

    [Fact]
    public void WatchdogRetryDue_AtCap_SlowRetryEvery60s()
    {
        var now = new DateTime(2026, 12, 20, 11, 0, 0, DateTimeKind.Utc);
        Assert.False(StreamRecovery.WatchdogRetryDue(3, 3, now.AddSeconds(-30), now));
        Assert.False(StreamRecovery.WatchdogRetryDue(3, 3, now.AddSeconds(-59), now));
        Assert.True(StreamRecovery.WatchdogRetryDue(3, 3, now.AddSeconds(-60), now));
        Assert.True(StreamRecovery.WatchdogRetryDue(9, 2, now.AddMinutes(-5), now));
    }

    // v1.4.65：稳定播放清零——连续 3 tick（约 12 秒）在播才算播稳，
    // 偶发断流累计的重试计数清零，不再几小时累计耗光上限。
    [Fact]
    public void IsStablePlay_ThreeTicks_Stable()
    {
        Assert.False(StreamRecovery.IsStablePlay(0));
        Assert.False(StreamRecovery.IsStablePlay(2));
        Assert.True(StreamRecovery.IsStablePlay(3));
        Assert.True(StreamRecovery.IsStablePlay(10));
    }

    // v1.4.66：主窗口播稳清零时长口径——Playing 后满 10 秒才算播稳，
    // Time 恒 0 的流也走这一条（旧逻辑看门狗 t<=0 直接 return，失败链永不清零）。
    [Fact]
    public void IsStablePlayDuration_TenSeconds_Stable()
    {
        var start = new DateTime(2026, 12, 21, 5, 0, 0, DateTimeKind.Utc);
        Assert.False(StreamRecovery.IsStablePlayDuration(start, start.AddSeconds(9.9)));
        Assert.True(StreamRecovery.IsStablePlayDuration(start, start.AddSeconds(10)));
        Assert.True(StreamRecovery.IsStablePlayDuration(start, start.AddHours(2)));
        Assert.Equal(10, StreamRecovery.StablePlayResetSeconds);
    }

    [Fact]
    public void IsStablePlayDuration_NeverPlayed_NotStable()
    {
        var now = new DateTime(2026, 12, 21, 5, 0, 0, DateTimeKind.Utc);
        Assert.False(StreamRecovery.IsStablePlayDuration(DateTime.MinValue, now));
    }

    // v1.4.67：直播停滞不恢复——Buffering 计时不以 IsPlaying 为前提
    // （判定函数根本不收 IsPlaying），暂停/小窗/非直播仍排除。
    [Fact]
    public void ShouldCountBuffering_LiveBuffering_CountsRegardlessOfPlaying()
    {
        Assert.True(StreamRecovery.ShouldCountBuffering(
            hasCurrent: true, isPaused: false, pipEffectActive: false,
            isLive: true, isBufferingOrOpening: true));
    }

    [Fact]
    public void ShouldCountBuffering_ExcludedCases_DoNotCount()
    {
        // 暂停（含新窗口暂停主窗口）/小窗效果：主播放器故意停着，不判卡死
        Assert.False(StreamRecovery.ShouldCountBuffering(true, true, false, true, true));
        Assert.False(StreamRecovery.ShouldCountBuffering(true, false, true, true, true));
        // 非直播/无当前台/不在 Buffering·Opening：不计数
        Assert.False(StreamRecovery.ShouldCountBuffering(true, false, false, false, true));
        Assert.False(StreamRecovery.ShouldCountBuffering(false, false, false, true, true));
        Assert.False(StreamRecovery.ShouldCountBuffering(true, false, false, true, false));
    }

    [Fact]
    public void BufferingTickCounts_TimeAdvancing_NotStuck()
    {
        // 状态停在 Buffering 但位置在前进 = 画面在出，不计数防误杀
        Assert.False(StreamRecovery.BufferingTickCounts(8000, 4000));
        Assert.False(StreamRecovery.BufferingTickCounts(4000, 8000));
    }

    [Fact]
    public void BufferingTickCounts_FrozenOrZeroTime_Counts()
    {
        Assert.True(StreamRecovery.BufferingTickCounts(4000, 4000)); // 位置冻结
        Assert.True(StreamRecovery.BufferingTickCounts(0, -1));      // Time 恒 0
        Assert.True(StreamRecovery.BufferingTickCounts(0, 0));
        Assert.True(StreamRecovery.BufferingTickCounts(-1, -1));     // 还没读到位置
        Assert.True(StreamRecovery.BufferingTickCounts(4000, -1));   // 首 tick 无对照，先计数
    }

    // v1.4.67：后台进度读阻塞——缓存 12 秒没更新判播放器卡死。
    [Fact]
    public void IsPlayerReadStale_TwelveSeconds_Stale()
    {
        var now = new DateTime(2026, 12, 21, 20, 8, 0, DateTimeKind.Utc);
        Assert.False(StreamRecovery.IsPlayerReadStale(now.AddSeconds(-11.9), now));
        Assert.True(StreamRecovery.IsPlayerReadStale(now.AddSeconds(-12), now));
        Assert.True(StreamRecovery.IsPlayerReadStale(now.AddMinutes(-5), now));
        Assert.Equal(12, StreamRecovery.PlayerReadStaleSeconds);
    }

    [Fact]
    public void IsPlayerReadStale_NeverRead_NotStale()
    {
        var now = new DateTime(2026, 12, 21, 20, 8, 0, DateTimeKind.Utc);
        Assert.False(StreamRecovery.IsPlayerReadStale(DateTime.MinValue, now));
        Assert.False(StreamRecovery.IsPlayerReadStale(now, now));
    }

    // v1.4.67：Time 恒 0 结合缓冲百分比判停滞，不误杀正常播放的 Time 恒 0 流。
    [Fact]
    public void IsZeroTimeBufferStalled_PercentFrozenUnder100_Stalled()
    {
        var now = new DateTime(2026, 12, 21, 20, 8, 0, DateTimeKind.Utc);
        Assert.True(StreamRecovery.IsZeroTimeBufferStalled(0, 40f, now.AddSeconds(-20), now));
        Assert.True(StreamRecovery.IsZeroTimeBufferStalled(-1, 0f, now.AddMinutes(-2), now));
        Assert.Equal(20, StreamRecovery.ZeroTimeBufferStuckSeconds);
    }

    [Fact]
    public void IsZeroTimeBufferStalled_NormalZeroTimeStream_NotStalled()
    {
        var now = new DateTime(2026, 12, 21, 20, 8, 0, DateTimeKind.Utc);
        // 正常播放：百分比到 100（Playing 清到 100），多久都不判
        Assert.False(StreamRecovery.IsZeroTimeBufferStalled(0, 100f, now.AddHours(-2), now));
        // 百分比未知（没收到过缓冲事件）：不判
        Assert.False(StreamRecovery.IsZeroTimeBufferStalled(0, -1f, DateTime.MinValue, now));
        // 百分比还在变化（正常缓冲中，未满 20 秒）：不判
        Assert.False(StreamRecovery.IsZeroTimeBufferStalled(0, 40f, now.AddSeconds(-19.9), now));
        // Time 在走的流走位置停滞分支，不走这一条
        Assert.False(StreamRecovery.IsZeroTimeBufferStalled(5000, 40f, now.AddMinutes(-2), now));
    }

    [Fact]
    public void CanResetStableChainZeroTime_RebufferingUnder100_NoReset()
    {
        Assert.False(StreamRecovery.CanResetStableChainZeroTime(40f));
        Assert.False(StreamRecovery.CanResetStableChainZeroTime(99f));
        Assert.True(StreamRecovery.CanResetStableChainZeroTime(100f));
        Assert.True(StreamRecovery.CanResetStableChainZeroTime(-1f));
    }

    // v1.4.67：判卡死排的延迟重连只在真恢复（缓存新鲜+状态 Playing）时取消，
    // 不能再因 IsPlaying 为真就取消（冻住时 IsPlaying 本来就可能为真）。
    [Fact]
    public void WatchdogReconnectRecovered_OnlyFreshCacheAndPlaying()
    {
        Assert.True(StreamRecovery.WatchdogReconnectRecovered(cacheFresh: true, statePlaying: true));
        Assert.False(StreamRecovery.WatchdogReconnectRecovered(cacheFresh: true, statePlaying: false));
        Assert.False(StreamRecovery.WatchdogReconnectRecovered(cacheFresh: false, statePlaying: true));
        Assert.False(StreamRecovery.WatchdogReconnectRecovered(cacheFresh: false, statePlaying: false));
    }

    [Fact]
    public void IsStopLikeState_PlayingStateButNotPlaying_IsStopLike()
    {
        // v1.4.68：状态 Playing、IsPlaying=false 的冻住此前三窗都是盲区
        Assert.True(StreamRecovery.IsStopLikeState(isPlaying: false, stoppedEndedError: false, statePlaying: true));
        Assert.True(StreamRecovery.IsStopLikeState(isPlaying: false, stoppedEndedError: true, statePlaying: false));
    }

    [Fact]
    public void IsStopLikeState_ActuallyPlayingOrBuffering_NotStopLike()
    {
        Assert.False(StreamRecovery.IsStopLikeState(isPlaying: true, stoppedEndedError: false, statePlaying: true));
        Assert.False(StreamRecovery.IsStopLikeState(isPlaying: false, stoppedEndedError: false, statePlaying: false)); // Buffering/Opening 走缓冲超时
    }

    // v1.4.69：后台读卡死弃读——单飞守卫永不释放会让缓存永远过期，
    // 看门狗反复杀已恢复的播放；读满 12 秒弃掉起新读。
    [Fact]
    public void ShouldAbandonPlayerRead_TwelveSeconds_Abandon()
    {
        var now = new DateTime(2026, 12, 24, 2, 10, 0, DateTimeKind.Utc);
        Assert.False(StreamRecovery.ShouldAbandonPlayerRead(now.AddSeconds(-11.9), now));
        Assert.True(StreamRecovery.ShouldAbandonPlayerRead(now.AddSeconds(-12), now));
        Assert.True(StreamRecovery.ShouldAbandonPlayerRead(now.AddMinutes(-5), now));
        Assert.False(StreamRecovery.ShouldAbandonPlayerRead(DateTime.MinValue, now));
    }

    [Fact]
    public void IsStopLikeState_NothingSpecialNotPlaying_IsStopLike()
    {
        // v1.4.69：流死后状态落回 NothingSpecial 且未播，此前三窗无分支接得住
        Assert.True(StreamRecovery.IsStopLikeState(isPlaying: false, stoppedEndedError: false, statePlaying: false, nothingSpecial: true));
        Assert.False(StreamRecovery.IsStopLikeState(isPlaying: true, stoppedEndedError: false, statePlaying: false, nothingSpecial: true));
    }

    [Fact]
    public void IsStopLikeState_PausedNotPlaying_IsStopLike()
    {
        // v1.4.70：Paused 是最后一个没覆盖的 VLCState；有意暂停已被各窗
        // _isPaused 排除，走到看门狗的 Paused 是非用户暂停的冻住。
        Assert.True(StreamRecovery.IsStopLikeState(isPlaying: false, stoppedEndedError: false, statePlaying: false, paused: true));
        Assert.False(StreamRecovery.IsStopLikeState(isPlaying: true, stoppedEndedError: false, statePlaying: false, paused: true));
        Assert.False(StreamRecovery.IsStopLikeState(isPlaying: false, stoppedEndedError: false, statePlaying: false));
    }

    [Fact]
    public void ShouldClearRetryPending_OnlyOwnGeneration()
    {
        // v1.4.70：旧退避任务到期不能清掉手动播放后新排队的标志
        Assert.True(StreamRecovery.ShouldClearRetryPending(3, 3));
        Assert.False(StreamRecovery.ShouldClearRetryPending(3, 4));
    }

    [Fact]
    public void ShouldCountPositionStall_OnlyLive()
    {
        // v1.4.71：主窗口/小窗位置停滞此前没查直播，点播/本地文件冻 8 秒被从头重播
        Assert.True(StreamRecovery.ShouldCountPositionStall(isLive: true));
        Assert.False(StreamRecovery.ShouldCountPositionStall(isLive: false));
    }

    [Fact]
    public void ShouldRefreshBufferGrace_OnlyMidBuffering()
    {
        // v1.4.74：新窗口关闭自动恢复漏了 v1.4.73 的清计数+缓冲宽限；
        // 百分比停在 0–99 才刷新时刻给宽限，未知/已满不用。
        Assert.True(StreamRecovery.ShouldRefreshBufferGrace(0f));
        Assert.True(StreamRecovery.ShouldRefreshBufferGrace(40f));
        Assert.True(StreamRecovery.ShouldRefreshBufferGrace(99.9f));
        Assert.False(StreamRecovery.ShouldRefreshBufferGrace(-1f));
        Assert.False(StreamRecovery.ShouldRefreshBufferGrace(100f));
    }
}
