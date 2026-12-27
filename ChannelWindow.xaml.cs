using System.ComponentModel;
using System.Windows;
using System.Windows.Threading;
using LibVLCSharp.Shared;
using TiviMateWin.Models;
using TiviMateWin.Services;

namespace TiviMateWin;

/// <summary>独立频道播放窗口：多窗口同时播放，每个窗口一个独立 MediaPlayer（共享 LibVLC 实例）</summary>
public partial class ChannelWindow : Window
{
    private readonly LibVLC _libvlc;
    private readonly MediaPlayer _player;
    private Media? _media;   // 当前 Media：Play 后需保持存活直到换台/关闭
    private ChannelItem? _channel;
    private int _volume;
    private readonly int _networkCache;   // 深查第 22 轮：旧代码写死 800，用户设置的网络缓存不生效
    private readonly bool _useLocalProxy; // v1.4.40：本机代理开关——每次建 Media 现探 10809，代理后启动也跟得上
    // 播放串行化：libVLC MediaPlayer 非线程安全，快速换台时多个 Play 需串行执行
    private readonly SemaphoreSlim _playGate = new(1, 1);
    // F6(a)：窗口关闭中标志。Window_Closing 置位后，Play 不再启动新的播放，
    // 避免关闭后继续操作已释放的播放器/Media。
    private volatile bool _closing;
    private bool _teardownStarted; // 后台释放只启动一次：Window_Closing 里置位，避免重复 Dispose
    private int _endReconnects; // v1.4.16：播完自动重播计数，上限 3 次，Play 时清零
    // v1.4.64 看门狗：独立频道窗口此前只有 EndReached 重播，缓冲卡死/停在
    // Stopped/Error 都是死角（主窗口 v1.4.63、小窗同版已补）。4 秒一查，
    // Buffering/Opening 满 5 tick（约20秒）或停播连续 2 tick 判死重播，
    // 与 EndReached 共用 _endReconnects 上限 3 次，防无限循环。
    private readonly DispatcherTimer _watchTimer = new() { Interval = TimeSpan.FromSeconds(4) };
    private int _bufferingTicks;
    private int _stopTicks;
    // v1.4.65：播稳清零 + 触顶降频（与主窗口对齐）。旧逻辑 _endReconnects 只在用户
    // 手动播放时清零，几小时累计 3 次偶发断流就耗光上限、触顶还停看门狗，之后
    // 再断永远不自愈。现连续在播 3 tick（约12秒）清零，触顶后每 60 秒慢重试。
    private int _playingTicks;
    private DateTime _lastReplayAt = DateTime.MinValue;
    // v1.4.65：补停滞检测（此前独立窗口只有缓冲/停播，IsPlaying 但画面冻结是盲区，
    // 主窗口/小窗都有位置停滞看门狗）。位置连续 2 tick 不前进判停滞重播。
    private long _lastTime = -1;
    private int _stallTicks;
    // v1.4.66：出错退避重播（与主窗口/小窗对齐）。旧逻辑独立窗口没有
    // EncounteredError 处理，出错只能等看门狗 2 tick（约 8 秒）判停播后立即
    // 重播，清单还没轮换就撞同一批坏分片，3 次上限很快烧光。现出错按退避表
    // 延迟重播，排队期间看门狗/EndReached 不抢先；_playGeneration 区分手动
    // 重播，旧的退避任务到期不顶掉用户刚手动播的同一台。
    private bool _errorRetryPending;
    private int _playGeneration;
    // v1.4.68 后台读缓存（与主窗口 v1.4.37/v1.4.67、小窗同版对齐）：旧逻辑看门狗/
    // 退避到期在 UI 线程直读 _player.IsPlaying/State/Time，流卡住时原生读阻塞
    // 冻住整个界面、看门狗永不返回。改 500ms 后台单飞读写缓存，UI 只读缓存；
    // 缓存 12 秒没更新判播放器卡死重播；代号作废旧 Media 的过期读。
    private readonly DispatcherTimer _pollTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private bool _cachedIsPlaying;
    private VLCState _cachedState = VLCState.NothingSpecial;
    private long _cachedTime = -1;
    private DateTime _cachedReadAtUtc = DateTime.MinValue;
    private int _readInFlight;
    private int _readGeneration;
    // v1.4.69：弃读——读满 12 秒没返回就弃掉起新读（主窗口同款）；owner 是
    // 当前守卫持有者代号，被弃旧读迟到返回只清自己持有的守卫、不写缓存。
    private int _readOwner;
    private DateTime _readStartedUtc = DateTime.MinValue;
    // v1.4.68 缓冲百分比：Time 恒 0 的流看百分比判停滞，百分比 <100 不算播稳。
    private float _lastBufferPercent = -1;
    private DateTime _lastBufferPercentChangedAtUtc = DateTime.MinValue;

    public ChannelWindow(LibVLC libvlc, int volume, int networkCache, bool useLocalProxy = true)
    {
        InitializeComponent();
        _libvlc = libvlc;
        _volume = volume;
        _networkCache = networkCache;
        _useLocalProxy = useLocalProxy;
        _player = new MediaPlayer(_libvlc) { Volume = _volume };
        VideoView.MediaPlayer = _player;
        // v1.4.16：直播流播完（EndReached）自动重播——HLS 窗口耗尽/刷新失败时 libvlc 停在这里。
        _player.EndReached += (_, _) => Dispatcher.BeginInvoke(OnChannelEndReached);
        _player.EncounteredError += (_, _) => Dispatcher.BeginInvoke(OnChannelError);
        _player.Playing += (_, _) => Dispatcher.BeginInvoke(() =>
        {
            _lastBufferPercent = 100;   // v1.4.68：播起来了，缓冲百分比清到 100
            _lastBufferPercentChangedAtUtc = DateTime.MinValue;
        });
        _player.Buffering += (_, args) => Dispatcher.BeginInvoke(() =>
        {
            if (_lastBufferPercent < 0 || Math.Abs(args.Cache - _lastBufferPercent) >= 1)
            {
                _lastBufferPercent = args.Cache;
                _lastBufferPercentChangedAtUtc = DateTime.UtcNow;
            }
        });
        _watchTimer.Tick += (_, _) => OnWatchTick();
        _pollTimer.Tick += (_, _) => PollPlayer(); // v1.4.68：后台读缓存
    }

    /// <summary>播放出错（v1.4.66）：直播流按退避延迟重播（等清单轮换掉坏分片），
    /// 与看门狗共用 _endReconnects 上限/触顶降频；非直播不自动重播。</summary>
    private void OnChannelError()
    {
        if (_closing || _channel == null || _errorRetryPending) return;
        if (!MainWindow.IsLiveStream(_channel.Url)) return;
        if (!StreamRecovery.WatchdogRetryDue(_endReconnects, 3, _lastReplayAt, DateTime.Now)) return; // 触顶降频期：看门狗到 60 秒慢重试
        var ch = _channel;
        var generation = _playGeneration;
        _endReconnects++;
        _lastReplayAt = DateTime.Now;
        _errorRetryPending = true;
        AppLog.Error($"channel window playback error, replay #{_endReconnects} after backoff: [{ch.Name}]");
        _ = ChannelErrorRetryAsync(ch, generation, StreamRecovery.ReconnectDelaySeconds(_endReconnects));
    }

    private async Task ChannelErrorRetryAsync(ChannelItem ch, int generation, int delaySeconds)
    {
        await Task.Delay(TimeSpan.FromSeconds(delaySeconds));
        // v1.4.70：只清自己排队的标志——手动播放后新错误已排了自己的退避时，
        // 旧任务到期不能把新标志清掉（见 StreamRecovery.ShouldClearRetryPending）。
        if (StreamRecovery.ShouldClearRetryPending(generation, _playGeneration))
            _errorRetryPending = false;
        if (_closing || generation != _playGeneration) return; // 用户已手动重播/换台
        if (_channel?.Url != ch.Url) return;
        // v1.4.68：到期判定读缓存不碰播放器；真恢复（缓存新鲜+状态 Playing）才取消，
        // 正 Opening/Buffering 别顶掉，缓存过期（读卡住）照常重播（与主窗口同口径）。
        var cacheFresh = !StreamRecovery.IsPlayerReadStale(_cachedReadAtUtc, DateTime.UtcNow);
        if (StreamRecovery.WatchdogReconnectRecovered(cacheFresh, _cachedState == VLCState.Playing)) return;
        if (cacheFresh && _cachedState is VLCState.Opening or VLCState.Buffering) return;
        Play(ch, resetCounter: false);
    }

    /// <summary>直播流意外播完（v1.4.16）：自动重播同一频道（最多 3 次）；点播文件播完不重播。
    /// 自动重播不重置计数（Play 的 resetCounter=false），否则每次重播都清零、上限永不到、无限循环。</summary>
    private void OnChannelEndReached()
    {
        if (_closing || _channel == null || _errorRetryPending) return; // 出错退避已排队，不抢先立即重播
        if (!MainWindow.IsLiveStream(_channel.Url)) return;
        if (StreamRecovery.WatchdogRetryDue(_endReconnects, 3, _lastReplayAt, DateTime.Now))
        {
            _endReconnects++;
            _lastReplayAt = DateTime.Now;
            AppLog.Info($"channel window stream ended, replay #{_endReconnects}: [{_channel.Name}]");
            Play(_channel, resetCounter: false);
        }
    }

    /// <summary>v1.4.64 看门狗：直播流缓冲卡死/意外停播自动重播（上限与 EndReached 共用）。</summary>
    private void OnWatchTick()
    {
        if (_closing || _channel == null || _errorRetryPending) return; // 出错退避已排队，看门狗别抢先立即重播撞坏分片
        try
        {
            // v1.4.68 缓存读阻塞：后台读 12 秒没返回说明原生读卡住，直接判卡死
            // 重播（主窗口 v1.4.67 同款，独立窗口此前盲区）；以下判定全读缓存。
            if (MainWindow.IsLiveStream(_channel.Url)
                && StreamRecovery.IsPlayerReadStale(_cachedReadAtUtc, DateTime.UtcNow))
            {
                _stallTicks = 0; _lastTime = -1;
                ReplayFromWatchdog("player read stale");
                return;
            }
            // v1.4.67：Buffering/Opening 计时不以 IsPlaying 为前提（与主窗口对齐）——
            // 旧逻辑先走 IsPlaying 分支，Time 恒 0 且状态 Buffering 时只累计播稳
            // tick、永不判卡死。位置还在前进的 tick 不计数防误杀。
            var state0 = _cachedState;
            if (MainWindow.IsLiveStream(_channel.Url)
                && (state0 == VLCState.Buffering || state0 == VLCState.Opening))
            {
                _stopTicks = 0;
                _playingTicks = 0; // 缓冲中不算播稳
                var bt = _cachedIsPlaying ? _cachedTime : -1;
                if (!StreamRecovery.BufferingTickCounts(bt, _lastTime))
                {
                    _bufferingTicks = 0;
                    _lastTime = bt;
                    return;
                }
                _lastTime = bt;
                _stallTicks = 0;
                if (StreamRecovery.IsBufferingStuck(++_bufferingTicks))
                {
                    _bufferingTicks = 0;
                    ReplayFromWatchdog("buffering stuck");
                }
                return;
            }
            if (_cachedIsPlaying)
            {
                _bufferingTicks = 0;
                _stopTicks = 0;
                var t = _cachedTime;
                // v1.4.68：Time 恒 0 且缓冲百分比停在 <100 满 20 秒判卡死重播
                // （主窗口 v1.4.67 同款）；百分比 <100 时不累计播稳清零。
                if (t <= 0 && MainWindow.IsLiveStream(_channel.Url)
                    && StreamRecovery.IsZeroTimeBufferStalled(t, _lastBufferPercent,
                        _lastBufferPercentChangedAtUtc, DateTime.UtcNow))
                {
                    _playingTicks = 0;
                    ReplayFromWatchdog($"zero-time buffer stalled at {_lastBufferPercent:F0}%");
                    return;
                }
                if (t > 0 && t == _lastTime)
                {
                    _playingTicks = 0; // 位置冻结不算播稳
                    // v1.4.72：非直播位置冻结不清零旧计数（主窗口/小窗 v1.4.71 同款
                    // ShouldCountPositionStall）——旧逻辑非直播也一直 ++，计数无界
                    // 增长且与直播口径不一致；非直播只清计数等它自己恢复。
                    if (!StreamRecovery.ShouldCountPositionStall(MainWindow.IsLiveStream(_channel.Url)))
                        _stallTicks = 0;
                    else if (++_stallTicks >= 2)
                    {
                        _stallTicks = 0;
                        _lastTime = -1;
                        ReplayFromWatchdog("stall");
                    }
                    return;
                }
                _stallTicks = 0;
                _lastTime = t;
                // v1.4.65：位置前进（或 Time 恒 0 的流连续在播）约 12 秒清零重试计数，
                // 偶发断流不累计耗光上限。v1.4.68：Time 恒 0 且百分比 <100 不算播稳。
                if ((t > 0 || StreamRecovery.CanResetStableChainZeroTime(_lastBufferPercent))
                    && StreamRecovery.IsStablePlay(++_playingTicks) && _endReconnects > 0)
                    _endReconnects = 0;
                return;
            }
            _playingTicks = 0;
            _stallTicks = 0;
            _lastTime = -1;
            if (!MainWindow.IsLiveStream(_channel.Url)) return;
            var state = _cachedState;
            if (state == VLCState.Buffering || state == VLCState.Opening)
            {
                _stopTicks = 0;
                if (StreamRecovery.IsBufferingStuck(++_bufferingTicks))
                {
                    _bufferingTicks = 0;
                    ReplayFromWatchdog("buffering stuck");
                }
            }
            // v1.4.68：状态 Playing 但 IsPlaying=false 的冻住也算停播（IsStopLikeState）。
            else if (StreamRecovery.IsStopLikeState(_cachedIsPlaying,
                state is VLCState.Stopped or VLCState.Ended or VLCState.Error,
                state == VLCState.Playing,
                state == VLCState.NothingSpecial,
                state == VLCState.Paused))
            {
                _bufferingTicks = 0;
                if (++_stopTicks >= 2)
                {
                    _stopTicks = 0;
                    ReplayFromWatchdog("unexpected stop");
                }
            }
            else
            {
                _bufferingTicks = 0;
                _stopTicks = 0;
            }
        }
        catch { }
    }

    private void ReplayFromWatchdog(string reason)
    {
        if (_closing || _channel == null) return;
        // v1.4.65：触顶不再停看门狗永久停手，降频每 60 秒慢重试，源恢复后自己播回来。
        if (StreamRecovery.WatchdogRetryDue(_endReconnects, 3, _lastReplayAt, DateTime.Now))
        {
            _endReconnects++;
            _lastReplayAt = DateTime.Now;
            AppLog.Info($"channel window {reason}, replay #{_endReconnects}: [{_channel.Name}]");
            Play(_channel, resetCounter: false);
        }
    }

    /// <summary>后台读播放器状态写缓存（单飞，v1.4.68）：读可能在流卡住时阻塞，
    /// 在后台线程阻塞不冻 UI；代号已变（换了 Media）则丢弃过期数值。</summary>
    private void PollPlayer()
    {
        if (_closing || _channel == null) return;
        if (_readInFlight != 0
            && !StreamRecovery.ShouldAbandonPlayerRead(_readStartedUtc, DateTime.UtcNow)) return;
        var generation = ++_readGeneration;
        _readOwner = generation;
        _readStartedUtc = DateTime.UtcNow;
        Interlocked.Exchange(ref _readInFlight, 1);
        var player = _player;
        _ = Task.Run(() =>
        {
            bool playing = false; var state = VLCState.NothingSpecial; long t = -1;
            try { playing = player.IsPlaying; state = player.State; t = player.Time; }
            catch { }
            finally { if (_readOwner == generation) Interlocked.Exchange(ref _readInFlight, 0); }
            if (_closing || generation != _readGeneration) return; // 旧 Media 的过期读
            _cachedTime = t;
            _cachedIsPlaying = playing;
            _cachedState = state;
            _cachedReadAtUtc = DateTime.UtcNow;
        });
    }

    /// <summary>播放指定频道（串行化，避免并发调用 MediaPlayer 崩溃）</summary>
    public async void Play(ChannelItem ch, bool resetCounter = true)
    {
        // F6(a)：关闭中不再启动新播放。
        if (_closing) return;
        _channel = ch;
        if (resetCounter)
        {
            _endReconnects = 0; _lastReplayAt = DateTime.MinValue; // 用户主动播放清零；自动重播不清零（播稳清零见看门狗）
            _playGeneration++; // 作废排队中的出错退避任务，别顶掉这次手动播放
            _errorRetryPending = false;
        }
        _bufferingTicks = 0;
        _stopTicks = 0;
        _playingTicks = 0;
        _stallTicks = 0;
        _lastTime = -1;
        // v1.4.68：新 Media 起读缓存重新记——代号作废旧读，读时刻给 12 秒宽限。
        _readGeneration++;
        _cachedIsPlaying = false;
        _cachedState = VLCState.Opening;
        _cachedTime = -1;
        _cachedReadAtUtc = DateTime.UtcNow;
        _lastBufferPercent = -1;
        _lastBufferPercentChangedAtUtc = DateTime.MinValue;
        _watchTimer.Stop();
        _watchTimer.Start(); // v1.4.64：看门狗随播放启动（自动重播也重启计时）
        _pollTimer.Start();
        PollPlayer();
        Title = ch.Name;
        TitleText.Text = ch.Name;
        try
        {
            await _playGate.WaitAsync();
            try
            {
                if (_closing) return;   // 等待期间窗口已关闭：不再启动播放
                var playTask = Task.Run(() =>
                {
                    // v1.4.15 迭代 3：锁内再校验一次关闭状态——等锁期间窗口已关时，
                    // 后台释放可能正在 Dispose 同一个播放器，Play 会撞上去。
                    if (_closing) return;
                    var media = ch.Url.Contains("://")
                        ? new Media(_libvlc, new Uri(ch.Url))
                        : new Media(_libvlc, ch.Url, FromType.FromPath);
                    media.AddOption($":network-caching={_networkCache}");
                    // v1.4.40：每次建 Media 现探本机代理（与主窗口同款，见 LocalProxyProbe）。
                    if (_useLocalProxy)
                    {
                        var proxyOpt = LocalProxyProbe.GetHttpProxyMediaOption();
                        if (proxyOpt != null) media.AddOption(proxyOpt);
                    }
                    if (_closing)
                    {
                        // M1：关闭已开始，不再触碰可能正在释放的播放器，丢弃新建的 Media。
                        media.Dispose();
                        return;
                    }
                    _player.Play(media);
                    var old = _media;
                    _media = media;   // 新 Media 接管
                    old?.Dispose();
                });
                await playTask;
                if (!_closing) AppLog.Info($"channel window play [{ch.Name}]");
            }
            finally { _playGate.Release(); }
        }
        catch (Exception ex)
        {
            AppLog.Error($"channel window play failed [{ch.Name}]: {ex.Message}");
        }
    }

    private void BtnVolUp_Click(object sender, RoutedEventArgs e)
    {
        _volume = Math.Min(125, _volume + 5);
        _player.Volume = _volume;
    }

    private void BtnVolDown_Click(object sender, RoutedEventArgs e)
    {
        _volume = Math.Max(0, _volume - 5);
        _player.Volume = _volume;
    }

    private void Window_Closing(object sender, CancelEventArgs e)
    {
        // F6(a)：先置位再 Stop，使关闭后到达的 Play 直接返回。
        _closing = true;
        _watchTimer.Stop(); // v1.4.64：关窗停看门狗，不再对释放中的播放器动手
        _pollTimer.Stop(); // v1.4.68：后台读缓存也停掉
        // v1.4.15 1-3：删掉 _playGate.Wait(2s)——与主窗口同款，Play 的释放续体需回 UI 线程，
        // Window_Closing 正阻塞 UI 线程等这把锁，刚换台就关窗口必冻满 2 秒；
        // _closing 守卫已能拦住关闭后的后续播放操作（Play 里已有两处 _closing 检查）。
        // Stop() 可能阻塞（等卡住的流拆掉），连同 Dispose 一起放后台线程，
        // 避免关窗口时 UI 卡死；不要在 Window_Closed 里同步 Dispose 播放器——
        // Dispose → libvlc_media_player_release() → 销毁时 input_Stop + input_Close
        //（join 输入线程），和同步 Stop() 是同一处等待，UI 线程一样会堵死
        //（小窗 v1.4.13 关窗卡死的根因同款）。断面也不在 UI 线程先做：
        // 断面与后台 Stop 并发触同一个 native 播放器，11-12 关小窗崩在 Stop 即这一竞态，
        // 改成 Stop 完成后再回 UI 线程断面（见 StartTeardown）。
        StartTeardown();
    }

    /// <summary>后台释放播放器：Stop + Dispose 全部在后台线程做，UI 线程绝不碰播放器释放。</summary>
    private void StartTeardown()
    {
        if (_teardownStarted) return;  // 只在 UI 线程调用，单线程置位即可
        _teardownStarted = true;
        var playerToStop = _player;
        var mediaToDispose = _media;
        _ = Task.Run(() =>
        {
            try { playerToStop.Stop(); } catch { }
            try { mediaToDispose?.Dispose(); } catch { }
            try { playerToStop.Dispose(); } catch { }
            // Stop 完成后再回 UI 线程断开视频面：断面与 Stop 不再并发触同一个 native 播放器。
            try
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    try { VideoView.MediaPlayer = null; } catch { }
                }));
            }
            catch { }
            AppLog.Info("channel player released on background thread");
        });
    }

    private void Window_Closed(object sender, EventArgs e)
    {
        // 播放器释放已交给后台 StartTeardown，UI 线程在这里 Dispose 会阻塞。
        AppLog.Info($"channel window closed [{_channel?.Name}]");
    }
}
