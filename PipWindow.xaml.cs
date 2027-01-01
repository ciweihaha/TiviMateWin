using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using LibVLCSharp.Shared;
using TiviMateWin.Models;
using TiviMateWin.Services;

namespace TiviMateWin;

/// <summary>独立悬浮小窗（画中画）：无边框窗口，可拖到屏幕任意位置，浮在其他窗口之上</summary>
public partial class PipWindow : Window
{
    private readonly LibVLC _libvlc;
    private readonly MediaPlayer _player;
    private Media? _media;   // 当前 Media：Play 后需保持存活直到换台/关闭
    private readonly int _networkCache;   // 深查第 22 轮：旧代码写死 800，用户设置的网络缓存不生效
    private readonly bool _useLocalProxy; // v1.4.40：本机代理开关——每次建 Media 现探 10809，代理后启动也跟得上
    private bool _isPaused;
    private bool _stopped;   // 停止后：再次按播放应重播当前媒体，而不是先走一次无意义的 Pause
    private bool _pipFullscreen;      // 小窗是否全屏中（最大化）
    private Rect _pipPreBounds;       // 小窗全屏前的位置尺寸：退出时原样恢复
    private ChannelItem? _currentChannel; // 小窗当前频道：全屏切回来画面丢了时重播用
    private readonly DispatcherTimer _pipFsCheckTimer = new() { Interval = TimeSpan.FromMilliseconds(300) };
    private readonly DispatcherTimer _pipOpenCheckTimer = new() { Interval = TimeSpan.FromMilliseconds(1000) };
    private bool _pipOpenCheckArmed; // 开播检查是否待触发：只兜底一次，避免循环重播
    // 停滞看门狗（v1.4.15 2-6）：主窗口同款思路的简化版——播出中断流/黑屏后不再静默，
    // 4 秒一查，位置连续 2 次不前进则重播一次（最多 2 次），仍失败则显示文案等用户点重播。
    private readonly DispatcherTimer _pipStallTimer = new() { Interval = TimeSpan.FromSeconds(4) };
    private long _pipLastTime = -1;
    private int _pipStallTicks;
    private int _pipStopTicks; // v1.4.69：停播防抖 2 tick（主窗口/独立窗口已有，小窗此前一 tick 就重播，启动瞬间状态抖动会烧重试上限）
    private int _pipStallRetries;
    private int _pipBufferingTicks; // v1.4.64：Buffering/Opening 持续 tick 数，满 5（约20秒）判卡死重播（主窗口 v1.4.63 同款，小窗此前是盲区）
    // v1.4.65：与主窗口/独立窗口对齐——播稳清零（Time 恒 0 的流旧逻辑永不清零）、
    // 触顶降频每 60 秒慢重试（旧逻辑触顶停表永久停手）、出错自动退避重播
    // （旧逻辑 EncounteredError 直接停看门狗等点击，瞬时分片错误也死在那）。
    private int _pipPlayingTicks;
    private DateTime _pipLastReplayAt = DateTime.MinValue;
    private bool _pipErrorRetryPending; // 出错退避重播已排队：看门狗别抢先立即重播撞坏分片
    private int _pipPlayGeneration; // v1.4.66：手动播放代号——旧退避任务到期不顶掉用户刚手动播的同一台
    // v1.4.68 后台读缓存（与主窗口 v1.4.37/v1.4.67 对齐）：旧逻辑看门狗/开播检查/
    // 退避到期都在 UI 线程直读 _player.IsPlaying/State/Time——主窗口转储已证实流
    // 卡住时这些原生读会阻塞，UI 冻住、看门狗自己永不返回，小窗冻住无法自愈。
    // 改 500ms 后台单飞读写缓存，UI 只读缓存；缓存 12 秒没更新判播放器卡死重播；
    // 代号区分新旧 Media，旧读阻塞后返回的过期数值直接丢弃不污染缓存。
    private readonly DispatcherTimer _pipPollTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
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
    // v1.4.68 缓冲百分比（主窗口 v1.4.67 同款）：Time 恒 0 的流看百分比判停滞，
    // 百分比停在 <100 时不算播稳、不清重试计数（旧逻辑小窗无此判定）。
    private float _lastBufferPercent = -1;
    private DateTime _lastBufferPercentChangedAtUtc = DateTime.MinValue;
    // 关闭中标志（与 ChannelWindow 的 F6(a) 同款）：Window_Closing 置位后 Play 不再启动新播放，
    // 避免主窗口异步续体在小窗关闭后继续对已释放的播放器 Play。
    private volatile bool _closing;
    private bool _teardownStarted; // 后台释放只启动一次：Window_Closing 里置位，避免重复 Dispose
    // 小窗最小化托盘图标：小窗隐藏后唯一的恢复入口（小窗不进任务栏、无托盘图标时用户找不到窗口）。
    private readonly PipTrayIcon _tray;

    public PipWindow(LibVLC libvlc, int volume, int networkCache, bool useLocalProxy = true)
    {
        InitializeComponent();
        _tray = new PipTrayIcon(RestorePip, Close);
        _libvlc = libvlc;
        _networkCache = networkCache;
        _useLocalProxy = useLocalProxy;
        _player = new MediaPlayer(_libvlc) { Volume = volume };
        VideoView.MediaPlayer = _player;
        _pipFsCheckTimer.Tick += (_, _) => OnPipFsCheckTick();
        _pipOpenCheckTimer.Tick += (_, _) => OnPipOpenCheckTick();
        _pipStallTimer.Tick += (_, _) => OnPipStallTick();
        _pipPollTimer.Tick += (_, _) => PollPlayer(); // v1.4.68：后台读缓存
        // v1.4.15 2-6：播出失败有提示、可重播，不再静默黑屏；出画面后提示自动消失。
        _player.EncounteredError += (_, _) => Dispatcher.BeginInvoke(OnPipError);
        // v1.4.16：直播流播完（EndReached）自动重播——HLS 窗口耗尽/刷新失败时 libvlc 停在这里；
        // 点播文件播完是正常的，不重播。
        _player.EndReached += (_, _) => Dispatcher.BeginInvoke(OnPipEndReached);
        _player.Playing += (_, _) => Dispatcher.BeginInvoke(() =>
        {
            HidePipStatus();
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
        // 标题栏拖动走 Win32 层：Loaded 后挂 WndProc，WM_NCHITTEST 对标题栏区返回 HTCAPTION，
        // 系统接管拖动，不走 WPF 鼠标事件（标题栏点按偶尔到不了 WPF 处理器时仍能拖动）。
        Loaded += (_, _) =>
        {
            var source = PresentationSource.FromVisual(this) as HwndSource;
            source?.AddHook(PipWndProc);
        };
        // 兜底：Win+M / 系统菜单 / 任务栏等旁路最小化也会进 Minimized 态，
        // 同样会漂出一条白色标题栏；一律改成隐藏窗口并把状态复位为 Normal，
        // 恢复入口在系统托盘图标（单击/双击恢复，右键菜单“显示小窗”）和主窗口。
        StateChanged += (_, _) =>
        {
            if (WindowState == WindowState.Minimized)
            {
                Visibility = Visibility.Hidden;   // 先藏起来：不再漂出白色标题栏
                WindowState = WindowState.Normal; // 再复位状态，避免一直停在 Minimized
                _tray.Show(); // 托盘图标是最小化后的恢复入口
                AppLog.Info("pip window hidden (minimized via system)");
            }
        };
    }

    /// <summary>恢复小窗显示（托盘图标/主窗口小窗按钮共用）：显示窗口、撤掉托盘图标、抢回焦点。</summary>
    public void RestorePip()
    {
        if (_closing) return;
        _tray.Hide();
        WindowState = WindowState.Normal;
        Show();
        Activate();
    }

    /// <summary>仅恢复可见（主窗口退出全屏共用）：显示窗口并撤掉托盘图标，不改窗口状态、不抢焦点。</summary>
    public void ShowPip()
    {
        if (_closing) return;
        _tray.Hide();
        Visibility = Visibility.Visible;
    }

    /// <summary>全屏时临时隐藏小窗（主窗口全屏进出共用）：只改可见性，不触动托盘图标
    /// （全屏隐藏不是最小化，托盘图标不应出现；全屏退出时由 ShowPip 恢复）。</summary>
    public void HidePipForFullscreen()
    {
        Visibility = Visibility.Hidden;
    }

    /// <summary>小窗全屏切换：只改 WindowState（不改 WindowStyle），视频 HWND 不重建，
    /// 画面应直接跟随；300ms 后检查，若播放器未在播则重挂视频面并重播当前频道兜底。</summary>
    public bool IsPipFullscreen => _pipFullscreen;

    public void TogglePipFullscreen()
    {
        if (_closing) return;
        if (!_pipFullscreen)
        {
            _pipPreBounds = new Rect(Left, Top, Width, Height);
            WindowState = WindowState.Maximized;
            _pipFullscreen = true;
        }
        else
        {
            WindowState = WindowState.Normal;
            Left = _pipPreBounds.Left;
            Top = _pipPreBounds.Top;
            Width = _pipPreBounds.Width;
            Height = _pipPreBounds.Height;
            _pipFullscreen = false;
        }
        UpdateFullscreenButton();
        _pipFsCheckTimer.Stop();
        _pipFsCheckTimer.Start();
    }

    /// <summary>全屏按钮图标跟随状态：正常时 □（点按全屏），全屏时 ▣（点按还原）。
    /// 双击视频区、F11、Esc 切全屏也走 TogglePipFullscreen，图标在这里统一同步。</summary>
    private void UpdateFullscreenButton()
    {
        try
        {
            BtnFullscreen.Content = _pipFullscreen ? "▣" : "□";
            BtnFullscreen.ToolTip = _pipFullscreen ? "退出全屏" : "全屏";
        }
        catch { }
    }

    private void Minimize_Click(object sender, RoutedEventArgs e)
    {
        // 小窗不进任务栏（ShowInTaskbar=False）且无边框（WindowStyle=None）：
        // 直接 WindowState=Minimized 时，Win32 会把窗口画成一条漂在桌面左下角的
        // 白色标题栏（内容区消失；最小化画成斜杠；还原/最大化同时出现），
        // 且系统菜单“还原”点按后窗口也回不来。改成隐藏窗口：流继续播，
        // 恢复入口在系统托盘图标（单击/双击恢复，右键菜单“显示小窗”）
        // 和主窗口：工具栏小窗按钮、右键“小窗播放”都会把已隐藏的小窗恢复出来（见 MainWindow）。
        Visibility = Visibility.Hidden;
        _tray.Show(); // 托盘图标是最小化后的恢复入口
        AppLog.Info("pip window hidden (minimized)");
    }

    private void Fullscreen_Click(object sender, RoutedEventArgs e) => TogglePipFullscreen();

    private void OnPipFsCheckTick()
    {
        _pipFsCheckTimer.Stop();
        if (_closing) return;
        try
        {
            // v1.4.15 迭代 1：缓冲中 IsPlaying 为 false，慢启动流会被误判未出画面而多播一次。
            if (!_isPaused && !_stopped && !_cachedIsPlaying && _cachedState != VLCState.Buffering && _currentChannel != null)
            {
                VideoView.MediaPlayer = null;
                VideoView.MediaPlayer = _player;
                Play(_currentChannel);
                AppLog.Info("pip fullscreen: video surface reattached + replayed");
            }
        }
        catch { }
    }

    private IntPtr PipWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int WM_NCHITTEST = 0x0084;
        if (msg == WM_NCHITTEST)
        {
            var x = (short)(lParam.ToInt32() & 0xFFFF);
            var y = (short)((lParam.ToInt32() >> 16) & 0xFFFF);
            var pt = PointFromScreen(new Point(x, y));
            // 标题栏（高 30px）且不在右侧四个按钮区（4×28px）→ 按标题栏处理，系统接管拖动
            if (pt.Y >= 0 && pt.Y < 30 && pt.X >= 0 && pt.X < ActualWidth - 112)
            {
                handled = true;
                return (IntPtr)HTCAPTION;
            }
        }
        return IntPtr.Zero;
    }

    /// <summary>播放指定频道</summary>
    public void Play(ChannelItem ch)
    {
        if (_closing) return;   // 关闭中不再启动新播放
        _currentChannel = ch;
        TitleText.Text = ch.Name;
        _isPaused = false;
        _stopped = false;
        BtnPlayPause.Content = "⏸";
        HidePipStatus(); // 新播放开始：清掉上次的失败文案
        _pipLastTime = -1;
        _pipStallTicks = 0;
        _pipStopTicks = 0;
        _pipStallRetries = 0;
        _pipBufferingTicks = 0;
        _pipPlayingTicks = 0;
        _pipLastReplayAt = DateTime.MinValue;
        _pipErrorRetryPending = false;
        _pipPlayGeneration++; // 作废排队中的出错退避任务
        _pipStallTimer.Stop();
        _pipStallTimer.Start(); // 停滞看门狗开始计时
        StartPlayback(ch);
        // 开播 1 秒检查：仍未出画面时重挂视频面并重播一次兜底（见 OnPipOpenCheckTick）。
        _pipOpenCheckArmed = true;
        _pipOpenCheckTimer.Stop();
        _pipOpenCheckTimer.Start();
        AppLog.Info($"pip window play [{ch.Name}]");
    }

    /// <summary>真正启动一次播放（建 Media 并 Play）；开播检查的兜底重播也走这里，但不重设检查定时器。</summary>
    private void StartPlayback(ChannelItem ch)
    {
        // v1.4.72：看门狗计数随每次新 Media 清零——自动重播（看门狗/出错退避/
        // EndReached）直走这里、不经 Play 的清零，残留的停播/缓冲/停滞计数会让
        // 新流开播瞬间凑满防抖误重播、烧 2 次重试上限（独立窗口 Play 同口径；
        // 重试计数与上次重播时刻不在此清，触顶降频照常管住）。
        _pipLastTime = -1;
        _pipStallTicks = 0;
        _pipStopTicks = 0;
        _pipBufferingTicks = 0;
        _pipPlayingTicks = 0;
        // v1.4.68：新 Media 起读缓存重新记——代号作废旧读，读时刻给 12 秒宽限
        // （首读若阻塞超 12 秒，看门狗按读卡死判重播，与主窗口同口径）。
        _readGeneration++;
        _cachedIsPlaying = false;
        _cachedState = VLCState.Opening;
        _cachedTime = -1;
        _cachedReadAtUtc = DateTime.UtcNow;
        _lastBufferPercent = -1;
        _lastBufferPercentChangedAtUtc = DateTime.MinValue;
        _pipPollTimer.Start();
        PollPlayer();
        try
        {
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
            _player.Play(media);
            var old = _media;
            _media = media;   // 新 Media 接管
            old?.Dispose();
            // L2：成功日志放 try 内，播放抛错时不再先记 Error 紧接着又记 Info 成功。
            AppLog.Info($"pip window play [{ch.Name}]");
        }
        catch (Exception ex)
        {
            AppLog.Error($"pip window play failed [{ch.Name}]: {ex.Message}");
        }
    }

    /// <summary>开播 1 秒检查：小窗仍未出画面时重挂视频面并重播一次兜底（只兜底一次）。
    /// 覆盖“小窗一打开就黑屏”的偶发面挂失败；主窗口的 1 秒重挂检查同款思路。</summary>
    private void OnPipOpenCheckTick()
    {
        _pipOpenCheckTimer.Stop();
        if (_closing || !_pipOpenCheckArmed) return;
        _pipOpenCheckArmed = false; // 只兜底一次
        try
        {
            // v1.4.15 迭代 1：缓冲中 IsPlaying 为 false，慢启动流会被误判未出画面而多播一次。
            if (!_isPaused && !_stopped && !_cachedIsPlaying && _cachedState != VLCState.Buffering && _currentChannel != null)
            {
                VideoView.MediaPlayer = null;
                VideoView.MediaPlayer = _player;
                StartPlayback(_currentChannel);
                AppLog.Info("pip open check: video surface reattached + replayed");
            }
        }
        catch { }
    }

    /// <summary>后台读播放器状态写缓存（单飞，v1.4.68）：读可能在流卡住时阻塞，
    /// 在后台线程阻塞不冻 UI；代号已变（换了 Media）则丢弃过期数值。</summary>
    private void PollPlayer()
    {
        if (_closing || _currentChannel == null) return;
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

    /// <summary>看门狗判死重播（v1.4.68 抽共用）：上限内重播，触顶降频期提示等慢重试。</summary>
    private void ReplayFromWatchdog(string reason)
    {
        if (_currentChannel == null) return;
        if (StreamRecovery.WatchdogRetryDue(_pipStallRetries, 2, _pipLastReplayAt, DateTime.Now))
        {
            _pipStallRetries++;
            _pipLastReplayAt = DateTime.Now;
            AppLog.Info($"pip {reason}, replay #{_pipStallRetries}: [{_currentChannel.Name}]");
            StartPlayback(_currentChannel);
        }
        else ShowPipStatus("直播中断，点击重播"); // 降频期提示，60 秒到点看门狗慢重试
    }

    /// <summary>播放失败（v1.4.65 改）：直播流先按退避自动重播（与主窗口错误路径同款，
    /// 等清单轮换掉坏分片），触顶/降频期或非直播才显示文案等用户点重播；
    /// 旧逻辑一出错就停看门狗，瞬时分片 403 也死在那只能手动点。</summary>
    private void OnPipError()
    {
        if (_closing || _isPaused || _stopped || _currentChannel == null) return;
        // v1.4.66：退避重播已排队时后续错误是同一次失败链的余波，直接丢弃——
        // 旧逻辑落到下面显示“播放失败，点击重播”，明明已排了自动重播却撒谎。
        if (_pipErrorRetryPending) return;
        var ch = _currentChannel;
        if (MainWindow.IsLiveStream(ch.Url)
            && StreamRecovery.WatchdogRetryDue(_pipStallRetries, 2, _pipLastReplayAt, DateTime.Now))
        {
            _pipStallRetries++;
            _pipLastReplayAt = DateTime.Now;
            _pipErrorRetryPending = true;
            AppLog.Error($"pip playback error, replay #{_pipStallRetries} after backoff: [{ch.Name}]");
            _ = PipErrorRetryAsync(ch, _pipPlayGeneration, StreamRecovery.ReconnectDelaySeconds(_pipStallRetries));
            return;
        }
        ShowPipStatus("播放失败，点击重播");
        AppLog.Error($"pip playback error [{ch.Name}]");
    }

    private async Task PipErrorRetryAsync(ChannelItem ch, int generation, int delaySeconds)
    {
        await Task.Delay(TimeSpan.FromSeconds(delaySeconds));
        // v1.4.70：只清自己排队的标志——手动播放后新错误已排了自己的退避时，
        // 旧任务到期不能把新标志清掉（见 StreamRecovery.ShouldClearRetryPending）。
        if (StreamRecovery.ShouldClearRetryPending(generation, _pipPlayGeneration))
            _pipErrorRetryPending = false;
        if (_closing || _isPaused || _stopped) return;
        if (generation != _pipPlayGeneration) return; // 用户已手动重播/换台，不顶掉
        if (_currentChannel?.Url != ch.Url) return; // 用户已换台
        // v1.4.68：到期判定读缓存不碰播放器（UI 线程原生读可能阻塞冻界面）；
        // 真恢复口径与主窗口一致：缓存新鲜且状态回到 Playing 才取消；
        // 正 Opening/Buffering（另一条路径已重播）别顶掉；缓存过期（读卡住）照常重播。
        var cacheFresh = !StreamRecovery.IsPlayerReadStale(_cachedReadAtUtc, DateTime.UtcNow);
        if (StreamRecovery.WatchdogReconnectRecovered(cacheFresh, _cachedState == VLCState.Playing)) return;
        if (cacheFresh && _cachedState is VLCState.Opening or VLCState.Buffering) return;
        StartPlayback(ch);
    }

    /// <summary>直播流意外播完（v1.4.16）：自动重播同一频道（最多 2 次，与停滞看门狗共用计数），
    /// 仍失败则显示文案等用户点重播；点播文件播完不重播。</summary>
    private void OnPipEndReached()
    {
        if (_closing || _isPaused || _stopped || _currentChannel == null || _pipErrorRetryPending) return; // 出错退避已排队，不抢先
        if (!MainWindow.IsLiveStream(_currentChannel.Url)) return;
        if (StreamRecovery.WatchdogRetryDue(_pipStallRetries, 2, _pipLastReplayAt, DateTime.Now))
        {
            _pipStallRetries++;
            _pipLastReplayAt = DateTime.Now;
            AppLog.Info($"pip stream ended, replay #{_pipStallRetries}: [{_currentChannel.Name}]");
            StartPlayback(_currentChannel);
        }
        else
        {
            // 触顶降频期内先提示，看门狗到 60 秒慢重试时自己播回来（不再永久停手）。
            ShowPipStatus("直播中断，点击重播");
            AppLog.Error($"pip stream ended after retries: [{_currentChannel.Name}]");
        }
    }

    private void HidePipStatus()
    {
        try { PipStatusText.Visibility = Visibility.Collapsed; } catch { }
    }

    private void ShowPipStatus(string text)
    {
        try
        {
            PipStatusText.Text = text;
            PipStatusText.Visibility = Visibility.Visible;
        }
        catch { }
    }

    /// <summary>失败文案点击重播（Handled=true，不触发根网格的拖动）。</summary>
    private void PipStatusText_MouseDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (_closing || _currentChannel == null) return;
        HidePipStatus();
        Play(_currentChannel);
    }

    /// <summary>停滞看门狗：IsPlaying 但位置连续 2 次（8 秒）不前进则重播一次（最多 2 次），
    /// 仍失败则显示文案等用户点重播；暂停/停止/未播/部分 Time 恒 0 的流不监控。</summary>
    private void OnPipStallTick()
    {
        if (_closing || _isPaused || _stopped || _currentChannel == null)
        {
            // v1.4.73：暂停/停止期间防抖计数全清（主窗口同口径）——旧逻辑只清
            // 停滞计数，残留 _pipStopTicks=1/_pipBufferingTicks=4 在恢复后第一个
            // 停播/缓冲 tick 就凑满误重播、烧 2 次重试上限；播稳计数残留还会
            // 把暂停前的在播时长算进恢复后的播稳清零、误清失败链。
            _pipStallTicks = 0;
            _pipLastTime = -1;
            _pipStopTicks = 0;
            _pipBufferingTicks = 0;
            _pipPlayingTicks = 0;
            return;
        }
        try
        {
            if (_pipErrorRetryPending) return; // 出错退避重播已排队，别抢先立即重播
            // v1.4.68 缓存读阻塞：后台读 12 秒没返回说明原生读卡住（流卡死），
            // 缓存状态全是旧的，直接判卡死重播（主窗口 v1.4.67 同款，小窗此前盲区）。
            if (MainWindow.IsLiveStream(_currentChannel.Url)
                && StreamRecovery.IsPlayerReadStale(_cachedReadAtUtc, DateTime.UtcNow))
            {
                ReplayFromWatchdog("player read stale");
                _pipStallTicks = 0; _pipLastTime = -1;
                return;
            }
            // v1.4.16 意外停播：停在 Stopped/Ended/Error 态（非缓冲中）且是直播流 → 重播
            // （计入 2 次上限），否则播完/停住是死角，只能手动点重播。
            // Opening/Buffering 态不算停，不动手，避开启动瞬间。
            if (StreamRecovery.IsStopLikeState(_cachedIsPlaying,
                    _cachedState is VLCState.Stopped or VLCState.Ended or VLCState.Error,
                    _cachedState == VLCState.Playing,
                    _cachedState == VLCState.NothingSpecial,
                    _cachedState == VLCState.Paused)
                && MainWindow.IsLiveStream(_currentChannel.Url))
            {
                // v1.4.69：连续 2 tick（约 8 秒）仍停才重播，与主窗口/独立窗口
                // 对齐——旧逻辑一 tick 就动手，开播瞬间 NothingSpecial/状态抖动
                // 会误重播并烧掉 2 次重试上限。
                if (++_pipStopTicks >= 2)
                {
                    _pipStopTicks = 0;
                    ReplayFromWatchdog("unexpected stop");
                }
                _pipStallTicks = 0; _pipLastTime = -1;
                return;
            }
            _pipStopTicks = 0;
            // v1.4.64 缓冲超时：停在 Buffering/Opening 约 20 秒判卡死重播（计入 2 次上限），
            // 旧逻辑对这两个状态不监控，小窗无限缓冲只能手动点重播。
            // v1.4.67：与主窗口对齐，不再以 !IsPlaying 为前提（重缓冲时 IsPlaying
            // 可能为 true，旧前提永不触发）；位置还在前进的 tick 不计数防误杀。
            if ((_cachedState == VLCState.Buffering || _cachedState == VLCState.Opening)
                && MainWindow.IsLiveStream(_currentChannel.Url))
            {
                _pipStopTicks = 0; // v1.4.71：缓冲中不是停播，停播 2 tick 防抖重新计（主窗口/独立窗口同款）
                _pipPlayingTicks = 0; // 缓冲中不算播稳（v1.4.67）
                var bt = _cachedIsPlaying ? _cachedTime : -1;
                if (!StreamRecovery.BufferingTickCounts(bt, _pipLastTime))
                {
                    _pipBufferingTicks = 0;
                    _pipLastTime = bt;
                    return;
                }
                _pipLastTime = bt;
                if (StreamRecovery.IsBufferingStuck(++_pipBufferingTicks))
                {
                    _pipBufferingTicks = 0;
                    ReplayFromWatchdog("buffering stuck");
                }
                _pipStallTicks = 0; // _pipLastTime 保留 bt，下一 tick 比位置是否前进（v1.4.67）
                return;
            }
            _pipBufferingTicks = 0;
            if (!_cachedIsPlaying) { _pipStallTicks = 0; _pipLastTime = -1; _pipPlayingTicks = 0; return; }
            var t = _cachedTime;
            if (t <= 0)
            {
                // Time 恒 0 的流没法靠位置前进判播稳：连续在播约 12 秒清零重试计数
                // （旧逻辑这类流计数永不清零，累计耗光上限）。位置冻结的流 t>0 不走这里，
                // 不会把停滞失败链误清零。
                // v1.4.68：百分比停在 <100 且 20 秒没变化判卡死重播（主窗口 v1.4.67
                // 同款，小窗此前盲区）；百分比 <100 时不算播稳、不清计数。
                _pipStallTicks = 0; _pipLastTime = -1;
                if (MainWindow.IsLiveStream(_currentChannel.Url)
                    && StreamRecovery.IsZeroTimeBufferStalled(t, _lastBufferPercent,
                        _lastBufferPercentChangedAtUtc, DateTime.UtcNow))
                {
                    _pipPlayingTicks = 0;
                    ReplayFromWatchdog($"zero-time buffer stalled at {_lastBufferPercent:F0}%");
                    return;
                }
                if (StreamRecovery.CanResetStableChainZeroTime(_lastBufferPercent)
                    && StreamRecovery.IsStablePlay(++_pipPlayingTicks) && _pipStallRetries > 0)
                    _pipStallRetries = 0;
                return;
            }
            if (t == _pipLastTime)
            {
                _pipPlayingTicks = 0; // 位置冻结不算播稳
                // v1.4.71：位置停滞重播只对直播（主窗口同款）；非直播冻结等它自己恢复。
                if (!StreamRecovery.ShouldCountPositionStall(MainWindow.IsLiveStream(_currentChannel.Url)))
                    _pipStallTicks = 0;
                else if (++_pipStallTicks >= 2)
                {
                    _pipStallTicks = 0;
                    ReplayFromWatchdog("stall detected");
                }
            }
            else
            {
                _pipStallTicks = 0;
                _pipBufferingTicks = 0;
                // v1.4.65：位置持续前进约 12 秒才清零（旧逻辑前进 1 tick 就清零，
                // Playing 闪一下又断的失败链会被误清、绕过上限，与主窗口播稳 10 秒同理）。
                if (StreamRecovery.IsStablePlay(++_pipPlayingTicks) && _pipStallRetries > 0)
                    _pipStallRetries = 0;
            }
            _pipLastTime = t;
        }
        catch { }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void PlayPause_Click(object sender, RoutedEventArgs e) => TogglePlayPause();

    /// <summary>小窗播放/暂停切换</summary>
    public void TogglePlayPause()
    {
        if (_closing) return;
        // v1.4.73：暂停/恢复都清看门狗防抖计数（短暂停不足一个 tick 时看门狗
        // 没机会清，见 OnPipStallTick）；恢复时缓冲百分比时刻刷新给宽限。
        _pipStallTicks = 0;
        _pipLastTime = -1;
        _pipStopTicks = 0;
        _pipBufferingTicks = 0;
        _pipPlayingTicks = 0;
        if (StreamRecovery.ShouldRefreshBufferGrace(_lastBufferPercent))
            _lastBufferPercentChangedAtUtc = DateTime.UtcNow;
        try
        {
            if (_stopped)
            {
                // 停止后 Media 仍挂在播放器上，Play() 从头重播当前媒体；
                // 旧代码走 Pause 分支，第一次点击只翻图标、播不出来。
                _player.Play();
                _stopped = false;
                _isPaused = false;
                BtnPlayPause.Content = "⏸";
            }
            else if (_isPaused)
            {
                _player.Play();
                _isPaused = false;
                BtnPlayPause.Content = "⏸";
            }
            else
            {
                _player.Pause();
                _isPaused = true;
                BtnPlayPause.Content = "▶";
            }
        }
        catch { }
    }

    // 无边框窗口拖动：Win32 方式（ReleaseCapture + WM_NCLBUTTONDOWN/HTCAPTION），
    // 由系统接管移动，不依赖 WPF 鼠标捕获——窗口未激活时 CaptureMouse 可能失败，
    // 导致标题栏拖不动。按钮上的按下不拖动（Click 正常走按钮）。
    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();
    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);
    private const int WM_NCLBUTTONDOWN = 0x00A1;
    private const int HTCAPTION = 2;

    private void Root_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed) return;
        if (IsInsideButton(e.OriginalSource as DependencyObject)) return; // 点按钮不拖动
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;
            ReleaseCapture();
            SendMessage(hwnd, WM_NCLBUTTONDOWN, HTCAPTION, 0);
            e.Handled = true;
            AppLog.Info("pip drag start");
        }
        catch (Exception ex)
        {
            AppLog.Error($"pip drag failed: {ex.Message}");
        }
    }

    /// <summary>点按是否落在按钮内：按钮 Content 是字符串时 OriginalSource 是内容里的 TextBlock 而非 Button 本身，
    /// 直接 is Button 判不到，标题栏按钮点按会同时触发拖动（日志里出现 pip drag start）。沿视觉树向上找 Button。</summary>
    private static bool IsInsideButton(DependencyObject? obj)
    {
        while (obj != null)
        {
            if (obj is System.Windows.Controls.Button) return true;
            obj = System.Windows.Media.VisualTreeHelper.GetParent(obj);
        }
        return false;
    }

    private void Window_Closing(object sender, CancelEventArgs e)
    {
        // 先置位再 Stop：关闭后到达的 Play 直接返回，不再操作已释放的播放器。
        _closing = true;
        // 两个检查定时器都停掉：否则 DispatcherTimer 会一直持有窗口引用（泄漏），
        // 且关闭后触发的 Tick 还会去碰已释放的播放器/视频面。
        try { _pipOpenCheckTimer.Stop(); } catch { }
        try { _pipFsCheckTimer.Stop(); } catch { }
        try { _pipStallTimer.Stop(); } catch { } // v1.4.15 2-6：停滞看门狗也停掉
        try { _pipPollTimer.Stop(); } catch { } // v1.4.68：后台读缓存也停掉
        // 不再先在 UI 线程断开视频面：断面（set Hwnd=0）与后台 Stop 并发触同一个
        // native 播放器，11-12 两次关小窗崩在 Stop 即这一竞态。改成后台 Stop 完成
        // 后再回 UI 线程断面（见 StartTeardown）；窗口正在关闭，断面晚一点不影响显示。
        StartTeardown();
    }

    /// <summary>
    /// 后台释放播放器：Stop + Dispose 全部在后台线程做，UI 线程绝不碰播放器释放。
    /// 根因（v1.4.13 关小窗卡死）：MediaPlayer.Dispose() → libvlc_media_player_release()
    /// → 销毁时 input_Stop + input_Close（join 输入线程），要等卡住的直播流拆掉，
    /// 和同步 Stop() 是同一处等待；v1.4.13 只把 Stop 移到了后台，Window_Closed 里
    /// 的 Dispose 仍在 UI 线程同步执行，Close() 在 Window_Closed 里就堵死了——
    /// 底层鼠标钩子也跑在 UI 线程上，所以整机鼠标都像死机。另：后台 Stop 和 UI 线程
    /// Dispose 还会在同一个 native 播放器对象上竞态。上游 VLC 3.0.12 的说明也明确讲：
    /// release 会等析构线程结束，UI 销毁时不应直接 release（应放后台或程序退出时才释放）。
    /// </summary>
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
            AppLog.Info("pip player released on background thread");
        });
    }

    private void Window_Closed(object sender, EventArgs e)
    {
        // 播放器释放已交给后台 StartTeardown：UI 线程在这里 Dispose 会阻塞
        // （等卡住的流拆掉），就是 v1.4.13 关小窗卡死的根因。
        // 托盘图标也在这里撤掉，否则图标残留在托盘里要点一下才消失。
        try { _tray.Dispose(); } catch { }
        AppLog.Info("pip window closed");
    }
}