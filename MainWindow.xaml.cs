using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using LibVLCSharp.Shared;
using TiviMateWin.Dialogs;
using TiviMateWin.Models;
using TiviMateWin.Services;

// System.Windows.Media 引入后 MediaPlayer 与 LibVLCSharp.Shared.MediaPlayer 二义：
// 本文件用的 MediaPlayer 一律是 LibVLC 的，用别名固定下来。
using MediaPlayer = LibVLCSharp.Shared.MediaPlayer;

namespace TiviMateWin;

/// <summary>
/// 主窗口：频道列表 + VLC 播放。
/// 性能要点：引擎后台初始化、缓存秒开、搜索防抖、列表虚拟化、硬件解码。
/// </summary>
public partial class MainWindow : Window
{
    private AppConfig _config = new();
    private List<ChannelItem> _all = new();
    // P3：归一化频道名 → 同名频道列表（AdoptChannels 建好），FindBackupChannel 查表，
    // 不再每次播放出错时对全列表做 4 次 Replace+Trim。
    private Dictionary<string, List<ChannelItem>> _backupByName = new();
    // 频道列表视图：用 ICollectionView.Filter 过滤/排序，避免每次搜索/切分组全量重建列表
    private ICollectionView _view = CollectionViewSource.GetDefaultView(new List<ChannelItem>());
    // P1：过滤后列表缓存——ApplyFilter 一次枚举建出，翻台/回车直接取用，
    // 不再每按键重枚举 ICollectionView。
    private List<ChannelItem> _filtered = new();

    private LibVLC? _libvlc;
    private MediaPlayer? _player;
    private readonly SemaphoreSlim _engineGate = new(1, 1);
    private volatile bool _engineReady;
    private volatile bool _engineFailed;   // 引擎初始化失败标志：避免反复弹窗
    // 主播放器当前 Media：Play 后需保持存活直到换台/关闭。
    // 用锁保护：快速换台时多个 Task.Run 并发访问，避免竞态释放正在播放的 Media
    private Media? _currentMedia;
    private readonly object _mediaLock = new();

    // gzip/deflate 自动解压：大清单（如 697KB 全球源）压缩后降 ~70%，下载时间从 35s 级降到 10s 级
    private readonly HttpClient _http = new(new HttpClientHandler
    {
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
        MaxConnectionsPerServer = 8,   // 连接复用：多源/多窗口并发拉取不互相拖慢
        UseCookies = false
    })
    { Timeout = TimeSpan.FromSeconds(60) };
    private readonly DispatcherTimer _searchDebounce = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly DispatcherTimer _saveDebounce = new() { Interval = TimeSpan.FromSeconds(2) };

    private bool _suppressEvents;
    private bool _suppressSrcList; // 源列表防回写标志
    private bool _favOnly;
    private ChannelItem? _current;
    private bool _fullscreen;
    private WindowState _preFullscreenState = WindowState.Normal; // 进全屏前的窗口状态：退出时原样恢复，不再写死 Normal
    private Rect _preFullscreenBounds;                            // 进全屏前的普通窗口位置尺寸（最大化时取 RestoreBounds）
    private bool _fsSideCollapsed; // 进全屏前侧栏是否已收起（小窗收起或用户手动收起）：退出时保持收起，不恢复宽度
    private readonly DispatcherTimer _reattachCheckTimer = new() { Interval = TimeSpan.FromSeconds(1) }; // 重挂视频面后 1 秒检查：仍未恢复播放则重播当前频道兜底

    // 视频区双击切换全屏：VideoView 是 LibVLC 原生 HWND，WPF 收不到它的鼠标事件，
    // 在线程消息层按两次左键按下自己识别双击（不依赖窗口类有没有 CS_DBLCLKS）。
    private DateTime _lastVideoClickUtc = DateTime.MinValue;  // 上一次落在视频区的左键按下
    private Point _lastVideoClickPoint;                        // 上一次按下的屏幕坐标
    // 同一次物理按下去重（v1.4.15 2-1）：钩子与线程消息层都会看到同一按下的消息，
    // 视频面不存在时（未开播/停播）两路各记一次会误算双击；50ms 内同点按下只计一次。
    private DateTime _lastClickDedupeUtc = DateTime.MinValue;
    private Point _lastClickDedupePoint;
    private DateTime _lastFullscreenToggleUtc = DateTime.MinValue; // 上一次切换全屏：300ms 内忽略按下，防止双击“退出全屏”按钮后第二下又切回来
    private string _closeSource = CloseSource.Unknown; // v1.4.43：关闭来源（只记日志，见 CloseSource）
    private HwndSource? _closeSourceHook;              // 主窗口消息钩子：只观察关闭相关消息

    // 线程消息层双击识别用的 Win32 API（本仓第一处 P/Invoke）
    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);
    [DllImport("user32.dll")]
    private static extern bool IsChild(IntPtr hWndParent, IntPtr hWnd);
    [DllImport("user32.dll")]
    private static extern uint GetDoubleClickTime();
    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    // ---------- 底层鼠标钩子（WH_MOUSE_LL） ----------
    // 根因：libvlc 视频窗口由 vout 线程创建/拥有，其鼠标消息进的是 vout 线程的消息队列，
    // 根本到不了 UI 线程的 ComponentDispatcher.ThreadFilterMessage——v1.4.8 的双击识别
    // 因此一个按下都收不到（CI 在 Linux 上只能验构建，无法验真机行为）。
    // WH_MOUSE_LL 在原始输入层看鼠标，不依赖视频窗口归属与生命周期；钩子只观察、永不吞消息。
    private const int WH_MOUSE_LL = 14;
    private const int WM_MOUSEMOVE = 0x0200;
    private const int WM_LBUTTONDOWN = 0x0201;
    private const int WM_LBUTTONUP = 0x0202;
    private const int WM_LBUTTONDBLCLK = 0x0203;
    private const int WM_RBUTTONUP = 0x0205;
    private const int WM_NCLBUTTONDOWN = 0x00A1;
    private const int HTCAPTION = 2;
    private const int VK_LBUTTON = 0x01;
    private delegate IntPtr LowLevelMouseProc(int nCode, IntPtr wParam, IntPtr lParam);
    private LowLevelMouseProc? _mouseHookProc; // 必须保存在字段里，防 GC 回收导致钩子崩溃
    private IntPtr _mouseHook = IntPtr.Zero;
    private DateTime _lastPipClickUtc = DateTime.MinValue; // 小窗视频区双击配对
    private Point _lastPipClickPoint;
    private Point? _pipVideoDownPoint; // 小窗视频区按下点：拖动候选
    private bool _pipDragging;

    [DllImport("user32.dll")]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelMouseProc lpfn, IntPtr hMod, uint dwThreadId);
    [DllImport("user32.dll")]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);
    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);
    [DllImport("kernel32.dll")]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);
    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);
    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct MSLLHOOKSTRUCT
    {
        public POINT pt;
        public uint mouseData;
        public uint flags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    private bool _sideCollapsed;   // 侧栏是否收起（缩进最左）
    private GridLength _sideWidth = new(300);

    // 换台防抖：连按↑↓只播最后一个频道（150ms 窗口内）
    private readonly DispatcherTimer _switchDebounce = new() { Interval = TimeSpan.FromMilliseconds(150) };
    private ChannelItem? _pendingPlay;
    // 全屏 OSD：换台/状态变化时状态栏临时显示 3 秒
    private readonly DispatcherTimer _osdTimer = new() { Interval = TimeSpan.FromSeconds(3) };
    // 全屏控制浮层：鼠标移动显示，静止 3 秒自动隐藏
    private readonly DispatcherTimer _fsHideTimer = new() { Interval = TimeSpan.FromSeconds(3) };
    // 坏源容错：连续失败计数 + 本轮已失败线路（防主备来回死循环）
    private int _failCount;
    private readonly HashSet<string> _recentFailedUrls = new();
    // 同一次失败去重（v1.4.15 迭代 1）：libvlc 对同一次失败可能多次触发 EncounteredError，
    // 800ms 内同一 URL 只处理一次，避免 _failCount 连加、备用切换与自动跳台并行触发。
    private DateTime _lastPlayErrorUtc = DateTime.MinValue;
    private string? _lastPlayErrorUrl;
    // 直播停滞看门狗：IsPlaying 但 8 秒播放位置不前进 → 自动重连（上限 3 次）
    private readonly DispatcherTimer _stallWatch = new() { Interval = TimeSpan.FromSeconds(4) };
    private long _lastMediaTime = -1;
    private int _stallTicks;
    private int _stallRetryCount;
    private DateTime _lastStallAt = DateTime.MinValue;
    private DateTime _lastStallRetryAt = DateTime.MinValue;   // v1.4.63：上次停滞重连时刻，降频判定用
    // 意外停播自动重连（v1.4.16）：直播 HLS 的 playlist 刷新可能失败（SCF 在 200/302 间切换、
    // 偶发相对分片地址），libvlc 播完当前窗口就停（EndReached）或停在 Stopped 态；
    // 看门狗原来只在 IsPlaying 时才动，停播后是死角，必须手动重进。
    // _stopTicks：意外停播持续 tick 数，连续 2 次（8 秒）仍停才重连，避开启动/切台瞬间。
    // _autoReconnectCount：连续自动重连次数，Playing 事件里清零（播起来了就不算失败）；
    // 连续 5 次都没播起来就停手等用户，避免死流无限循环重播。
    private int _stopTicks;
    private int _bufferingTicks;   // v1.4.63：Buffering/Opening 持续 tick 数，满 5（约20秒）判卡死重连
    private int _autoReconnectCount;
    // 直播断线恢复（CCTV-6 云电脑软解黑屏修复）：
    // 根因——SCF 分片下载偶发被截断（连接在响应头后即断，TS 报 Can't read TS packet），
    // libvlc 自适应模块不重试该分片、直接停到 EndReached；旧逻辑立即重播（清单还没轮换，
    // 仍是同一批坏分片）且 5 次后永久停手，看门狗再调也进不来，只能手动重进。
    // _lastAutoReconnectUtc：上次排重连的时间；超过 60 秒没再失败则计数清零（播稳后偶发
    // 断一次不再算进旧的失败链）；_reconnectPending：延迟重连排队中，避免看门狗重复排。
    private DateTime _lastAutoReconnectUtc = DateTime.MinValue;
    private bool _reconnectPending;
    // v1.4.65：错误路径退避重连排队标志。旧逻辑 RetryAfterDelayAsync 无排队守卫，
    // 错误事件连发（只有 800ms 去重）可排多个延迟重连；先到的重播进入缓冲时
    // IsPlaying 仍为 false，后到的检查拦不住，又重播一次顶掉正在缓冲的 Media。
    private bool _errorRetryPending;
    private string? _errorRetryUrl; // v1.4.66：排队中的退避重连属于哪个 URL——换台后新台的错误不能被旧台的排队标志吞掉
    // v1.4.36：秒断（demuxer 建不出）追踪——播放开始 3 秒内 EndReached/Error 即秒断；
    // 同一 URL 连续秒断说明流本身有问题（分片 403），不再死磕同一地址。
    // _fastFailProbed：本轮秒断已打过分片探针（只探一次）；_autoSkipCount：本轮自动跳台次数（上限 2）。
    private DateTime _lastPlayStartedUtc = DateTime.MinValue;
    private int _fastFailStreak;
    private string? _fastFailUrl;
    private bool _fastFailProbed;
    private int _autoSkipCount;
    // v1.4.31：触顶降频——触顶后 5 分钟内看门狗再调也不重试、不再刷 ERROR；
    // 5 分钟后 60 秒冷却已过，计数清零再试 5 次（死源最多每 5 分钟试 5 次，而不是无限重试）。
    private DateTime _autoReconnectCappedUntilUtc = DateTime.MinValue;
    // 触顶 ERROR 只记一次：同频道 10 分钟内不再重复记（看门狗每 8 秒调一次）。
    private string? _autoReconnectLimitLoggedUrl;
    private DateTime _autoReconnectLimitLoggedUtc = DateTime.MinValue;
    // v1.4.46：看门狗/错误路径的触顶日志也走专用去重状态（同频道 10 分钟一条），
    // 不再靠状态栏文字是否等于“无法播放”来去重——状态栏被别的路径改写就会重复刷。
    private string? _stopCappedLoggedUrl;
    private DateTime _stopCappedLoggedUtc = DateTime.MinValue;
    private string? _errorCappedLoggedUrl;
    private DateTime _errorCappedLoggedUtc = DateTime.MinValue;
    // v1.4.48：EndReached 路径的触顶日志同样走专用去重状态（同频道 10 分钟一条）——
    // 此前四条触顶日志里只有这一条每次 EndReached 都记，与 v1.4.46 的去重口径不一致。
    private string? _endCappedLoggedUrl;
    private DateTime _endCappedLoggedUtc = DateTime.MinValue;
    // 防重复重播：同一次失败可能同时触发 EndReached 与 EncounteredError，两条重连路径
    // 各调一次 PlayAsync；3 秒内同一 URL 只播一次，避免两个 Media 互相顶掉、秒断连锁。
    private DateTime _lastAutoPlayUtc = DateTime.MinValue;
    private string? _lastAutoPlayUrl;
    // 硬件解码自动回退：硬解失败时连续失败会触发回退到软解并重启；每会话只触发一次。
    private bool _hwFallbackDone;
    // 持续播放判定：Playing 触发时只记时间，连续播满 10 秒才算真正播起来、清零失败计数。
    // 旧代码在 Playing 里立即清零，硬解失败时 Playing 可能闪一下又立刻 EndReached，
    // 计数永远清零、重连上限形同虚设、无限循环（一天 568 次重连）。
    private DateTime _lastPlayingAt = DateTime.MinValue;
    private bool _closing;

    // 独立悬浮小窗（画中画）：无边框窗口，可拖到屏幕任意位置
    private PipWindow? _pipWindow;
    private ChannelItem? _pipChannel;
    // 小窗打开序号（与 _loadSeq/_epgSeq 同款）：只采纳最新一次 OpenPip 的续体；
    // OpenPip 是 async void，await 引擎期间用户可能已关小窗、甚至已关主窗口，
    // 旧续体若继续执行，会在已释放的引擎上建小窗（崩溃）或把已关掉的小窗复活。
    private int _pipSeq;
    // 深查第 12 轮：小窗是否收起了侧栏——仅它收起的才由它恢复；用户手动收起时
    // OpenPip 不动侧栏，关小窗也不得把 _sideWidth 恢复出来（否则侧栏自动弹开）。
    private bool _pipCollapsedSidebar;

    // 小窗播放时主窗口的效果（用户要的效果）：主窗口变黑并最小化，小窗浮在桌面上。
    // 1.4.7 的重挂/重播会把主窗口画面拉回来，与该效果冲突，故小窗开着时跳过重挂/重播。
    private WindowState _prePipState = WindowState.Normal; // 开小窗前的主窗口状态：关小窗时还原
    private bool _pipEffectActive;                          // 小窗效果是否生效中（主窗口黑+最小化）

    // 多窗口播放：跟踪所有打开的独立频道窗口，主窗口关闭时统一关闭，避免引擎释放后子窗口崩溃
    private readonly List<ChannelWindow> _channelWindows = new();

    // v1.4.35：显示隐藏频道开关（会话内有效，不落盘；默认关，隐藏的台不在列表里）；
    // 新窗口暂停主窗口的标记（关最后一个新窗口时恢复用，用户手动接管暂停态后清零）。
    private bool _showHidden;
    private bool _pausedForNewWindow;

    /// <summary>标题栏基准：星辰直播 + 版本号（v1.4.35：用户不知道自己在用哪个版本）。
    /// 播放时后面再拼频道名（见 PlayAsync），停播时恢复成这个。</summary>
    private static string AppTitleBase =>
        "星辰直播 " + AppVersion.Display(System.Reflection.Assembly.GetExecutingAssembly().GetName().Version);

    // 当前列表所属源地址：切源时据此判断缓存是否可用、失败时列表是否已错源。
    // 深查第 21 轮：旧代码只在 _all 为空时读缓存，切源后网络失败仍显示旧源频道。
    private string? _loadedSourceUrl;

    /// <summary>是否需要先上缓存：列表为空，或当前列表属于另一源（切源时）。
    /// 同源刷新不走缓存，避免缓存回滚刚刷新的列表。</summary>
    internal static bool NeedsCacheFirst(int loadedCount, string? loadedSourceUrl, string srcUrl)
        => loadedCount == 0 || loadedSourceUrl != srcUrl;

    /// <summary>是否直播流（v1.4.16）：HLS（.m3u8）地址即直播；本地文件/点播文件播完是正常的，
    /// 不自动重连。查询参数与大小写不影响判定。</summary>
    internal static bool IsLiveStream(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        var u = url.Trim();
        var q = u.IndexOfAny(new[] { '?', '#' });
        if (q >= 0) u = u[..q];
        return u.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>出错恢复决策（v1.4.16，纯逻辑，自测覆盖）：连续失败超 5 次停手；有备用先切备用；
    /// 无备用时前 3 次重连同一频道（直播闪断常见，跳台是错误体验），再失败才跳下一个频道。</summary>
    internal enum RecoveryAction { RetrySame, UseBackup, SkipNext, Stop }
    internal static RecoveryAction DecideRecovery(int failCount, bool hasBackup)
    {
        if (failCount > 5) return RecoveryAction.Stop;
        if (hasBackup) return RecoveryAction.UseBackup;
        return failCount <= 3 ? RecoveryAction.RetrySame : RecoveryAction.SkipNext;
    }


    // 播放列表加载并发保护：快速切换源/刷新时避免并发覆盖 _all 与 UI 竞态
    private readonly SemaphoreSlim _loadGate = new(1, 1);
    private int _loadSeq;   // 加载序号：只采纳最后一次请求的结果，防止旧结果覆盖新结果

    // 网络请求取消：窗口关闭时取消挂起的播放列表/EPG/Xtream 拉取，避免后台线程继续占用
    private readonly CancellationTokenSource _netCts = new();

    // 播放串行化：libVLC MediaPlayer 非线程安全，快速换台时多个 Play 需串行执行，避免并发崩溃
    private readonly SemaphoreSlim _playGate = new(1, 1);

    // 播放代号（v1.4.15）：每次 PlayAsync 启动新播放时递增；后台 Stop 执行前校验代号，
    // 避免迟到的 Stop 停掉新起的流（2-2 停止竞态、2-3 小窗竞态、2-4 切源竞态同款）。
    private int _playSeq;
    // 主播放器释放锁：后台 Stop（停止/切源/小窗效果）与退出时后台释放串行化，
    // 避免 Stop 与 Dispose 在同一个 native 播放器上竞态；UI 线程永不拿这把锁。
    private readonly object _mainPlayerLock = new();
    private bool _mainTeardownStarted; // 主播放器后台释放只启动一次

    // 播放控制状态：暂停标志 + 进度条拖动标志 + 进度刷新定时器
    private bool _isPaused;
    private bool _seekDragging;
    private bool _seekPending;   // 拖动结束后待跳转
    private readonly DispatcherTimer _progressTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    // v1.4.37：播放器状态后台缓存——转储证实，流卡住时 libvlc 的 get_time/is_playing/
    // get_state（原生调用）在 UI 线程上阻塞，把界面冻住（hang-watch.dmp：UI 线程卡在
    // UpdateProgress → LibVLCMediaPlayerGetTime）。500ms 进度定时器只在后台线程读播放器，
    // 把数值写进缓存再贴回 UI；看门狗/重挂检查只读缓存，UI 线程永不碰播放器。
    private int _progressReadInFlight;           // 后台读进度单飞守卫（0 空闲 / 1 进行中）
    // v1.4.69：弃读代号——读满 12 秒没返回就弃掉起新读（见 StreamRecovery.
    // ShouldAbandonPlayerRead）；_progressReadGeneration 是缓存有效代号（新播放
    // 递增作废旧读），_progressReadOwner 是当前守卫持有者代号，旧读迟到返回
    // 只清自己持有的守卫、不写缓存。
    private int _progressReadGeneration;
    private int _progressReadOwner;
    private DateTime _progressReadStartedUtc = DateTime.MinValue;
    private long _cachedPlayerTime = -1;         // 后台读到的最新 Time（毫秒）
    private long _cachedPlayerLength = -1;       // 后台读到的最新 Length（毫秒）
    private bool _cachedIsPlaying;               // 后台读到的最新 IsPlaying
    private VLCState _cachedPlayerState = VLCState.NothingSpecial; // 后台读到的最新 State
    private DateTime _cachedPlayerReadAt = DateTime.MinValue;      // 上次后台读返回的时间（UTC）
    // v1.4.67：Time 恒 0 的流靠缓冲百分比判停滞——记最近一次百分比（-1=未知）
    // 与它上次变化的时刻；Playing 事件清到 100，百分比停在 <100 超 20 秒判卡死。
    private float _lastBufferPercent = -1;
    private DateTime _lastBufferPercentChangedAtUtc = DateTime.MinValue;
    private string _aspectRatio = "";   // 画面比例（空=原始，16:9/4:3/拉伸）
    private float _playbackRate = 1.0f; // 倍速
    private string _sortMode = "号码";  // 频道排序：号码/名称

    // EPG 电子节目指南：频道id → 节目列表
    private Dictionary<string, List<EpgProgram>> _epg = new();
    private string? _epgUrl;
    private string? _epgKnownUrl;   // v1.4.55：最近一次从播放列表解析出的 EPG 地址（无论加载成败）；首抓失败后 _epgUrl 仍为 null，自动刷新凭它重试，见 TryRefreshEpgIfDue
    private int _epgSeq;   // F7：EPG 加载序号：只采纳最后一次请求的结果，防止旧结果覆盖新结果
    private string? _epgLoadingUrl;   // M3：正在加载的 EPG 地址（与 _epgUrl 分离：失败时 _epgUrl 不动，下次刷新可重试；加载中不重复发起）
    private DateTime? _epgLoadedAt;   // v1.4.32：上次成功抓到 EPG 的时间；超 1 小时触发自动重抓
    private DateTime _lastEpgFetchAttempt = DateTime.MinValue; // v1.4.32：最近一次 EPG 拉取尝试（含失败）；5 分钟内不重复发起，避免失败/回前台时刷屏重试
    // EPG 频道名 → 节目列表索引：GetPrograms 的名称回退查索引，不再线性扫整个 EPG 字典；与 _epg 同步重建。
    // 键的来源是 EPG 的 &lt;channel&gt; display-name（见 LoadEpgAsync），不是 id 的原样复制——
    // 旧实现只抄 id 键，名字回退基本查不到；id 键仍先占位，撞名时 id 优先。
    private Dictionary<string, List<EpgProgram>> _epgByName = new(StringComparer.OrdinalIgnoreCase);

    // 数字键换台（V1.4）：输入缓冲 + 超时确认；匹配规则在 DigitTuner（纯逻辑可自测）
    private string _digitBuf = "";
    private readonly DispatcherTimer _digitTimer = new() { Interval = TimeSpan.FromMilliseconds(1200) };
    // 换台信息条（V1.4）：左下角频道名 + 正在播放 / 接下来 2 个节目卡片，5 秒自动隐藏
    private readonly DispatcherTimer _osdHideTimer = new() { Interval = TimeSpan.FromSeconds(5) };

    // 直播实时字幕（听写+翻译）：服务只在设置开启时创建；字幕条 5 秒无新字幕自动隐藏。
    private LiveSubtitleService? _subtitleService;
    private readonly DispatcherTimer _subtitleHideTimer = new() { Interval = TimeSpan.FromSeconds(5) };
    // v1.4.35：字幕状态提示（如“免费接口未配置”）5 秒自动消失的计时器，
    // + 本会话已显示过的提示（同一条不重复弹）。见 SubtitleStatusPolicy。
    private readonly DispatcherTimer _subtitleStatusTimer = new() { Interval = TimeSpan.FromSeconds(SubtitleStatusPolicy.AutoHideSeconds) };
    private string? _lastSubtitleStatus;
    // EPG 时效刷新（V1.4）：每分钟刷新本地正在播放显示，避免长时间停留时节目过期
    private readonly DispatcherTimer _epgRefreshTimer = new() { Interval = TimeSpan.FromMinutes(1) };
    // 节目单常驻面板开关（v1.4.33）：默认不常驻（用户嫌右边常驻难看）；
    // 手动按"节目单"按钮或 E 键打开，停播/切源时自动收起。
    private bool _epgPanelManuallyOpen;
    // 翻译手动强制（v1.4.33）：null=按模式自动，true=当前台强制开，false=当前台强制关；
    // 切台后清零恢复自动。只在会话内有效，不落盘。
    private bool? _subtitleForceOverride;
    // 当前处于播放态的列表项引用（列表高亮用；AdoptChannels 整体替换列表后按 Url 恢复）
    private ChannelItem? _playingItem;
    // v1.4.40：引擎创建时探到的本机代理状态（true=当时 10809 在监听）；
    // 每次播放现探一次，状态变了才记一行日志（见 LogProxyTransition）。
    // v1.4.41：引擎级 --http-proxy 已去掉，代理只走每次播放的 :http-proxy 媒体选项。
    private bool _lastProxyListening;

    public MainWindow()
    {
        InitializeComponent();
        _searchDebounce.Tick += (_, _) => { _searchDebounce.Stop(); ApplyFilter(); };
        _saveDebounce.Tick += (_, _) =>
        {
            _saveDebounce.Stop();
            // v1.4.15 迭代 1：配置写盘（DPAPI 加密 + 原子换名）放后台线程，避免慢盘/
            // 杀毒软件扫描时卡 UI；读盘失败待确认时仍走 UI 线程（Save 里要弹确认框）。
            // SaveGate 已串行化并发保存，后台写失败只记日志、下次再存，不影响运行。
            if (AppConfig.ReadFailurePending) _config.Save();
            else _ = Task.Run(() => _config.Save());
        };
        _switchDebounce.Tick += (_, _) =>
        {
            _switchDebounce.Stop();
            if (_closing) return;
            if (_pendingPlay is not { } ch) return;
            _pendingPlay = null;
            // 深查第 21 轮：切源/刷新期间列表已换，按 Url 在新列表中找对应频道；
            // 找不到说明该频道已不在当前源，不再播放旧对象。
            var fresh = _all.FirstOrDefault(c => c.Url == ch.Url);
            if (fresh is null) return;
            _ = PlayAsync(fresh);
        };
        _osdTimer.Tick += (_, _) => { _osdTimer.Stop(); if (_fullscreen) StatusBar.Visibility = Visibility.Collapsed; };
        _fsHideTimer.Tick += (_, _) => { _fsHideTimer.Stop(); FullscreenOverlay.Visibility = Visibility.Collapsed; };
        _stallWatch.Tick += OnStallWatchTick;
        _progressTimer.Tick += (_, _) => PollPlayerProgress();
        _digitTimer.Tick += (_, _) => CommitDigits();
        _osdHideTimer.Tick += (_, _) => HideChannelOsd();
        _subtitleHideTimer.Tick += (_, _) => { _subtitleHideTimer.Stop(); SubtitleBar.Visibility = Visibility.Collapsed; };
        // v1.4.35：状态提示 5 秒自动消失（UnBox 0.9.16 同款）；到点只清提示行，
        // 字幕本身有字时字幕条留着、没字时整条一起藏。
        _subtitleStatusTimer.Tick += (_, _) =>
        {
            _subtitleStatusTimer.Stop();
            SubtitleStatus.Text = "";
            SubtitleStatus.Visibility = Visibility.Collapsed;
            if (string.IsNullOrEmpty(SubtitleChinese.Text) && string.IsNullOrEmpty(SubtitleEnglish.Text))
                SubtitleBar.Visibility = Visibility.Collapsed;
        };
        _epgRefreshTimer.Tick += (_, _) => OnEpgRefreshTick();
        _reattachCheckTimer.Tick += (_, _) => { _reattachCheckTimer.Stop(); OnReattachCheckTick(); };
        // v1.4.27（轻微 5）：拉伸模式的 DAR 按视频区实时尺寸算，窗口尺寸变了要重算，
        // 否则拉伸比例停留在旧尺寸上；非拉伸模式不碰，避免无意义地重设播放器参数。
        VideoView.SizeChanged += (_, _) => { if (_aspectRatio == "拉伸") ApplyAspectRatio("拉伸"); };

        // 焦点守护：窗口激活/VLC原生窗口拖走焦点时，把键盘焦点还给频道列表，保证↑↓换台始终可用
        Activated += OnWindowActivated;

        // 线程消息层拦截方向键：无论焦点在 WPF 还是 VLC 原生窗口（HwndHost），↑↓换台都生效
        ComponentDispatcher.ThreadFilterMessage += OnThreadFilterMessage;

        InstallMouseHook(); // 底层鼠标钩子：视频区双击/小窗视频区拖动（见 OnLowLevelMouse）
    }

    /// <summary>挂主窗口消息钩子记录关闭来源（v1.4.43）：笔记本三次干净退出日志只有 exit，
    /// 分不清关闭请求从哪来；钩子只观察 SC_CLOSE/WM_CLOSE/关机消息，永不拦截。</summary>
    private void InstallCloseSourceHook()
    {
        try
        {
            _closeSourceHook = PresentationSource.FromVisual(this) as HwndSource;
            _closeSourceHook?.AddHook(MainWndProc);
        }
        catch (Exception ex) { AppLog.Error($"install close-source hook failed: {ex.Message}"); }
    }

    private IntPtr MainWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        _closeSource = CloseSource.FromMessage(msg, wParam.ToInt64(), _closeSource);
        return IntPtr.Zero;
    }

    private void OnWindowActivated(object? sender, EventArgs e)
    {
        ReturnFocusToList();
        // v1.4.32：回前台时节目单可能已过期（服务端每天更新、旧缓存停在昨天）——到期就重抓，不用重启 app。
        TryRefreshEpgIfDue();
    }

    private void ReturnFocusToList()
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (Keyboard.FocusedElement is TextBox) return; // 搜索框输入中不接管
            ChannelList.Focus();
        }, DispatcherPriority.Input);
    }

    /// <summary>线程消息层拦截全局快捷键：焦点被 VLC 原生窗口夺走时换台/全屏/音量等仍可用</summary>
    private void OnThreadFilterMessage(ref MSG msg, ref bool handled)
    {
        const int WM_KEYDOWN = 0x0100;
        if (handled) return;
        // 视频区双击切换全屏：VideoView 是原生 HWND，WPF 收不到它的鼠标事件，
        // 在此按两次左键按下识别双击。单击、拖动不受影响（只在第二次按下时切换）。
        if (msg.message == WM_LBUTTONDOWN)
        {
            if (TryHandleVideoDoubleClick(msg.hwnd))
            {
                ToggleFullscreen();
                handled = true;
            }
            return;
        }
        if (msg.message != WM_KEYDOWN) return;
        // 模态对话框打开时不拦截：对话框均为 ShowDialog，打开时它就是活动窗口；
        // 否则对话框内的方向键/空格等会同时触发主窗口换台/暂停/全屏（对话框焦点在
        // 按钮等非 TextBox 控件上时，现有的 FocusedElement 守卫拦不住）。
        foreach (Window w in OwnedWindows)
        {
            if (w.IsActive) return;
        }
        // 注：不检查 IsActive——焦点/激活可能落在 VLC 顶层原生窗口上，主窗口 IsActive 为 false；
        // ThreadFilterMessage 只会收到本线程窗口的消息，天然不会拦截其他应用的按键
        var key = KeyInterop.KeyFromVirtualKey((int)msg.wParam);
        if (HandleGlobalKey(key)) handled = true;
    }

    /// <summary>视频区双击切换全屏：全屏时双击退出，窗口化时双击进入（与 F11 一致）。
    /// 只认落到主窗口（含 VLC 原生视频子窗口）且落在视频区内的按下；小窗/独立频道窗口/
    /// 对话框、侧栏/状态栏/全屏浮层上的按下不算。返回 true 表示本次按下构成双击，调用方负责切换。</summary>
    private bool TryHandleVideoDoubleClick(IntPtr hwnd)
    {
        if (_closing || !IsLoaded) return false;
        // 刚切过全屏 300ms 内忽略：双击“退出全屏”按钮时，第一下退出全屏，第二下不能再切回来
        if ((DateTime.UtcNow - _lastFullscreenToggleUtc).TotalMilliseconds < 300) return false;
        // 模态对话框打开时不拦截
        foreach (Window w in OwnedWindows)
        {
            if (w.IsActive) return false;
        }
        // 只处理主窗口（含 VLC 原生视频子窗口）的消息：小窗/独立频道窗口是顶层窗口（Owner 不是父子关系），不在此列
        var source = PresentationSource.FromVisual(this) as HwndSource;
        if (source == null) return false;
        var mainHwnd = source.Handle;
        if (hwnd != mainHwnd && !IsChild(mainHwnd, hwnd)) return false;
        // 只认落在视频区内的按下：用光标屏幕坐标比对 VideoView 的屏幕矩形；
        // 全屏浮层、换台 OSD 盖在视频区上时，它们那块不算视频区
        if (!GetCursorPos(out var pt)) return false;
        return TryHandleVideoDoubleClickAt(new Point(pt.X, pt.Y));
    }

    /// <summary>视频区双击配对（供线程消息层与底层鼠标钩子共用）：两次按下都在双击时间与
    /// 矩形内即为双击。注意：只做配对判断，不切换全屏，切换由调用方做（钩子侧用 BeginInvoke
    /// 延迟切，避免与线程消息层的同步切换重复触发）。同一次物理按下只计一次（50ms 去重，
    /// v1.4.15 2-1）：钩子与消息层都会看到同一按下，视频面不存在时两路各记一次会误算双击。</summary>
    private bool TryHandleVideoDoubleClickAt(Point point)
    {
        var now = DateTime.UtcNow;
        // 同一次物理按下只计一次：钩子与线程消息层先后看到同一按下时，第二路直接返回，
        // 否则未开播时单击会被两路各记一次、误算成双击（2-1）。50ms 窗口远小于人手双击间隔。
        if ((now - _lastClickDedupeUtc).TotalMilliseconds <= 50
            && Math.Abs(point.X - _lastClickDedupePoint.X) <= 4
            && Math.Abs(point.Y - _lastClickDedupePoint.Y) <= 4)
            return false;
        _lastClickDedupeUtc = now;
        _lastClickDedupePoint = point;
        if (!IsPointInMainVideo(point)) return false;
        if (IsPointOnMainOverlayOrOsd(point)) return false;
        var doubleClickTime = TimeSpan.FromMilliseconds(GetDoubleClickTime());
        var dx = Math.Abs(point.X - _lastVideoClickPoint.X);
        var dy = Math.Abs(point.Y - _lastVideoClickPoint.Y);
        var doubleClickWidth = GetSystemMetrics(36);  // SM_CXDOUBLECLK
        var doubleClickHeight = GetSystemMetrics(37); // SM_CYDOUBLECLK
        var isDouble = _lastVideoClickUtc != DateTime.MinValue
            && (now - _lastVideoClickUtc) <= doubleClickTime
            && dx <= doubleClickWidth / 2 + 2
            && dy <= doubleClickHeight / 2 + 2;
        _lastVideoClickUtc = now;
        _lastVideoClickPoint = point;
        if (!isDouble) return false;
        _lastVideoClickUtc = DateTime.MinValue; // 本次双击已消费，避免三连击又算一次
        return true;
    }

    private bool IsPointInMainVideo(Point screenPoint)
    {
        if (!IsLoaded || VideoView.ActualWidth <= 0 || VideoView.ActualHeight <= 0) return false;
        var videoTopLeft = VideoView.PointToScreen(new Point(0, 0));
        return new Rect(videoTopLeft, new Size(VideoView.ActualWidth, VideoView.ActualHeight)).Contains(screenPoint);
    }

    private bool IsPointOnMainOverlayOrOsd(Point screenPoint)
    {
        if (FullscreenOverlay.Visibility == Visibility.Visible && IsPointInElement(FullscreenOverlay, screenPoint)) return true;
        if (ChannelOsd.Visibility == Visibility.Visible && IsPointInElement(ChannelOsd, screenPoint)) return true;
        return false;
    }

    private static bool IsPointInElement(FrameworkElement element, Point screenPoint)
    {
        var topLeft = element.PointToScreen(new Point(0, 0));
        return new Rect(topLeft, new Size(element.ActualWidth, element.ActualHeight)).Contains(screenPoint);
    }

    private void InstallMouseHook()
    {
        try
        {
            _mouseHookProc = OnLowLevelMouse;
            _mouseHook = SetWindowsHookEx(WH_MOUSE_LL, _mouseHookProc, GetModuleHandle(null), 0);
            if (_mouseHook == IntPtr.Zero) AppLog.Error("install mouse hook failed");
        }
        catch (Exception ex) { AppLog.Error($"install mouse hook failed: {ex.Message}"); }
    }

    private void UninstallMouseHook()
    {
        try
        {
            if (_mouseHook != IntPtr.Zero) { UnhookWindowsHookEx(_mouseHook); _mouseHook = IntPtr.Zero; }
            _mouseHookProc = null;
        }
        catch { }
    }

    /// <summary>底层鼠标钩子回调（UI 线程）：只观察、永不吞消息；重活一律 BeginInvoke/PostMessage，钩子内不阻塞。
    /// WM_MOUSEMOVE 只在小窗拖动候选期间才处理，平时直接放行，避免系统范围的鼠标移动都走 Win32 调用。</summary>
    private IntPtr OnLowLevelMouse(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && !_closing && IsLoaded)
        {
            try
            {
                var msg = wParam.ToInt32();
                if (msg == WM_LBUTTONDOWN || msg == WM_LBUTTONDBLCLK || msg == WM_LBUTTONUP
                    || msg == WM_RBUTTONUP
                    || (msg == WM_MOUSEMOVE && _pipVideoDownPoint != null && !_pipDragging))
                {
                    var data = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
                    HandleLowLevelMouse(msg, new Point(data.pt.X, data.pt.Y));
                }
            }
            catch { /* 钩子永不抛错 */ }
        }
        return CallNextHookEx(_mouseHook, nCode, wParam, lParam);
    }

    private void HandleLowLevelMouse(int msg, Point point)
    {
        if (msg == WM_LBUTTONUP) { _pipVideoDownPoint = null; _pipDragging = false; }
        var fg = GetForegroundWindow();
        var mainHwnd = new WindowInteropHelper(this).Handle;
        // 主窗口在前台：视频区双击切换主窗口全屏（线程消息层收不到视频窗口的消息，这里是主入口）
        if (fg == mainHwnd && mainHwnd != IntPtr.Zero)
        {
            // v1.4.33 修复（用户 11:20 报点右键没反应）：视频区右键开菜单。视频窗口是原生窗口，
            // 右键根本到不了 WPF，默认 ContextMenu 永远打不开；这里在钩子收到 WM_RBUTTONUP 后
            // 在 UI 线程复用列表的 ContextMenu（同一份 7 项，排序勾选态与列表共用）。
            if (msg == WM_RBUTTONUP)
            {
                if (IsPointInMainVideo(point) && !IsPointOnMainOverlayOrOsd(point))
                    OpenVideoContextMenu();
                return;
            }
            if (msg == WM_LBUTTONDBLCLK)
            {
                // 系统已认定双击（视频窗口类带 CS_DBLCLKS 时第二下是 DBLCLK 而不是 DOWN）：直接处理
                _lastVideoClickUtc = DateTime.MinValue;
                if (IsPointInMainVideo(point) && !IsPointOnMainOverlayOrOsd(point))
                    RequestToggleFullscreen();
                return;
            }
            if (msg == WM_LBUTTONDOWN && TryHandleVideoDoubleClickAt(point))
                RequestToggleFullscreen();
            return;
        }
        // 小窗在前台：视频区双击切小窗全屏；按下后移动则拖动小窗
        if (_pipWindow == null) return;
        var pipHwnd = new WindowInteropHelper(_pipWindow).Handle;
        if (pipHwnd == IntPtr.Zero || fg != pipHwnd) return;
        if (msg == WM_LBUTTONDBLCLK)
        {
            _lastPipClickUtc = DateTime.MinValue;
            _pipVideoDownPoint = null;
            if (IsPointInPipVideo(point))
            {
                var pip = _pipWindow;
                Dispatcher.BeginInvoke(new Action(() => pip.TogglePipFullscreen()));
            }
            return;
        }
        if (msg == WM_LBUTTONDOWN)
        {
            if (!IsPointInPipVideo(point)) return;
            _pipVideoDownPoint = point;
            if (TryHandlePipDoubleClickAt(point))
            {
                var pip = _pipWindow;
                Dispatcher.BeginInvoke(new Action(() => pip.TogglePipFullscreen()));
            }
            return;
        }
        // WM_MOUSEMOVE：按下后移动超 4px 且小窗未全屏 → 发起系统拖动（PostMessage，不阻塞 vout 线程）
        if (msg == WM_MOUSEMOVE && _pipVideoDownPoint is { } down && !_pipDragging && !_pipWindow.IsPipFullscreen)
        {
            if ((GetAsyncKeyState(VK_LBUTTON) & 0x8000) != 0
                && (Math.Abs(point.X - down.X) > 4 || Math.Abs(point.Y - down.Y) > 4))
            {
                _pipDragging = true;
                PostMessage(pipHwnd, WM_NCLBUTTONDOWN, (IntPtr)HTCAPTION, IntPtr.Zero);
            }
        }
    }

    /// <summary>视频区右键菜单（v1.4.33 修复）：钩子回调内不同步改 UI，一律 BeginInvoke。
    /// 复用列表的 ContextMenu（同一份 7 项），先把当前播的台选上（菜单项都按 SelectedItem 办事），
    /// 再定位到鼠标处打开。菜单打开失败也不影响播放。</summary>
    private void OpenVideoContextMenu()
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_closing || !IsLoaded) return;
            var menu = ChannelList.ContextMenu;
            if (menu == null) return;
            if (_current != null) ChannelList.SelectedItem = _current;
            menu.PlacementTarget = ChannelList;
            menu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
            menu.IsOpen = true;
        }));
    }

    /// <summary>延迟切换主窗口全屏：钩子回调内不同步改窗口状态；300ms 防重入（与线程消息层共用时间戳）。</summary>
    private void RequestToggleFullscreen()
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_closing || !IsLoaded) return;
            if ((DateTime.UtcNow - _lastFullscreenToggleUtc).TotalMilliseconds < 300) return;
            ToggleFullscreen();
        }));
    }

    private bool TryHandlePipDoubleClickAt(Point point)
    {
        if (!IsPointInPipVideo(point)) return false;
        var now = DateTime.UtcNow;
        var doubleClickTime = TimeSpan.FromMilliseconds(GetDoubleClickTime());
        var dx = Math.Abs(point.X - _lastPipClickPoint.X);
        var dy = Math.Abs(point.Y - _lastPipClickPoint.Y);
        var doubleClickWidth = GetSystemMetrics(36);
        var doubleClickHeight = GetSystemMetrics(37);
        var isDouble = _lastPipClickUtc != DateTime.MinValue
            && (now - _lastPipClickUtc) <= doubleClickTime
            && dx <= doubleClickWidth / 2 + 2
            && dy <= doubleClickHeight / 2 + 2;
        _lastPipClickUtc = now;
        _lastPipClickPoint = point;
        if (!isDouble) return false;
        _lastPipClickUtc = DateTime.MinValue;
        return true;
    }

    /// <summary>点是否落在小窗视频区：小窗矩形去掉顶部 30px 标题栏。</summary>
    private bool IsPointInPipVideo(Point screenPoint)
    {
        var pip = _pipWindow;
        if (pip == null || !pip.IsVisible) return false;
        var rect = new Rect(pip.Left, pip.Top + 30, Math.Max(0, pip.Width), Math.Max(0, pip.Height - 30));
        return rect.Contains(screenPoint);
    }

    // ---------- 启动 ----------

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        Title = AppTitleBase;   // v1.4.35：标题栏显示版本号
        AppLog.Info($"start v{System.Reflection.Assembly.GetExecutingAssembly().GetName().Version}");
        InstallCloseSourceHook(); // v1.4.43：记关闭来源（只观察，不拦截；Loaded 时 HWND 已建）
        _config = AppConfig.Load();
        ApplyTheme(_config.Theme);      // L11：启动时加载保存的主题（带缺失容错，见 ApplyTheme）
        RestoreWindowPlacement();   // V1.4：恢复上次窗口位置/尺寸（边界校验通过才应用）
        // F2：仅在 Window_Loaded 检查一次 LastLoadError（每次 Load() 后不弹）。
        // 三种语义严格区分，文案约束见 AppConfig.LastLoadError 注释。
        if (!string.IsNullOrEmpty(AppConfig.LastLoadError))
        {
            string msg;
            if (AppConfig.ReadFailurePending)
            {
                // 读盘失败：不得含“损坏”字样，也不得含保全路径。
                msg = "配置读取失败，原文件未动，请重试。本次以默认配置启动（仅内存态），下一次保存前将提示确认，避免覆盖原文件。";
            }
            else if (AppConfig.LastLoadError.Contains("config.corrupt-"))
            {
                // 损坏：给出保全文件名（仅文件名，不给完整路径）。
                var err = AppConfig.LastLoadError;
                var idx = err.IndexOf("config.corrupt-", StringComparison.Ordinal);
                var parts = err[idx..].Split(new[] { ' ', '"', '\'', '\r', '\n', '，', '。', ',', ';' }, StringSplitOptions.RemoveEmptyEntries);
                var fileName = parts.Length > 0 ? parts[0] : "config.corrupt-*.json";
                msg = $"配置文件已损坏，已保全为 {fileName}，本次以默认配置启动。";
            }
            else if (AppConfig.LastLoadError.Contains("无法解密") || AppConfig.LastLoadError.Contains("重新输入"))
            {
                // 解密失败：不得提“配置文件损坏”或保全路径；其余设置已正常加载。
                msg = "Xtream 登录凭据无法解密，已清空密码，请重新输入密码后保存；其余设置已正常加载。";
            }
            else
            {
                msg = AppConfig.LastLoadError;
            }
            MessageBox.Show(this, msg, "配置加载提示", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        VolumeText.Text = $"音量 {_config.Volume}%";
        _aspectRatio = _config.AspectRatio ?? "";
        _playbackRate = (float)(_config.PlaybackRate > 0 ? _config.PlaybackRate : 1.0);
        RefreshPlaylistCombo();
        _ = EnsureEngineAsync();          // 后台初始化，不阻塞界面
        _progressTimer.Start();           // 进度条/时间刷新
        _epgRefreshTimer.Start();         // EPG 每分钟刷新本地正在播放显示（V1.4）
        await LoadPlaylistAsync(false, _netCts.Token);   // F6(c)：初始加载改传 _netCts.Token，不再传 CancellationToken.None；缓存优先秒开，再后台刷新
        ChannelList.Focus();              // 启动焦点给频道列表（否则默认落在搜索框，方向键失效）
        _ = CheckUpdateOnStartupAsync();   // v1.4.57：启动时自动检测更新（开关开着才查；后台跑，不卡启动）
    }

    private async Task EnsureEngineAsync()
    {
        if (_engineReady || _engineFailed) return;   // 已就绪或已确认失败，不再重试
        try
        {
            await _engineGate.WaitAsync();
        }
        catch (ObjectDisposedException)
        {
            return;   // L10：关闭时信号量已释放，属正常关闭
        }
        try
        {
            if (_engineReady || _engineFailed) return;
            PlayState.Text = "引擎初始化…";
            _libvlc = await Task.Run(() =>
            {
                Core.Initialize();
                // no-osd 不显示标题水印；avcodec-hw 按用户设置启用/禁用硬件解码
                var args = new List<string> { "--no-osd" };
                args.Add(_config.HardwareDecode ? "--avcodec-hw=any" : "--avcodec-hw=disabled");
                // 诊断用：VlcVerbose 开启时输出 LibVLC 详细日志（写 vlc-log.txt）
                if (_config.VlcVerbose) args.Add("--verbose=2");
                // 本地代理（v1.4.39/v1.4.41）：笔记本直连 Cloudflare 极慢（直播分片 8.4 KB/s），
                // 本机 10809 代理能到 164 KB/s。代理只在每次建 Media 时以 :http-proxy 媒体选项
                // 现探现加（见 PlayAsync / LocalProxyProbe），引擎级不再带 --http-proxy：
                // 引擎级参数一旦带上就改不了，代理退出后只能重启才直连（v1.4.41 修掉）；
                // 媒体选项是每次播放现探的，代理出现/消失都不用重启。
                // UseLocalProxy=false 可在配置里关掉。ChannelWindow/PipWindow 共用这个
                // LibVLC 实例，所以所有播放窗口都走同一条代理。
                // 这里只探一次记个基线（启动日志 + LogProxyTransition 的状态变化判断）。
                if (_config.UseLocalProxy)
                {
                    _lastProxyListening = LocalProxyProbe.IsListening();
                    if (_lastProxyListening)
                    {
                        AppLog.Info("local proxy 127.0.0.1:10809 detected, LibVLC HTTP via proxy");
                    }
                    else
                    {
                        AppLog.Info("no local proxy on 127.0.0.1:10809, LibVLC connects directly");
                    }
                }
                else _lastProxyListening = false;
                return new LibVLC(args.ToArray());
            });
            // 诊断用：VlcVerbose 开启时订阅 LibVLC 日志，写 vlc-log.txt（独立文件，不污染主日志）
            if (_config.VlcVerbose)
            {
                _libvlc.Log += (_, e) =>
                {
                    try { VlcLog.Write(e.Level.ToString(), e.Module ?? "", e.Message ?? ""); } catch { }
                };
                AppLog.Info("vlc verbose logging enabled");
            }
            _player = new MediaPlayer(_libvlc) { Volume = _config.Volume };
            _player.Playing += (_, _) => Dispatcher.BeginInvoke(() =>
            {
                // 只记时间，不清零失败计数：持续播满 10 秒才算真正播起来（见看门狗），
                // 硬解失败时 Playing 闪一下就断，立即清零会让重连上限永不到、无限循环。
                _lastPlayingAt = DateTime.UtcNow;
                _lastBufferPercent = 100;   // v1.4.67：播起来了，缓冲百分比清到 100
                _lastBufferPercentChangedAtUtc = DateTime.MinValue;
                PlayState.Text = "播放中";
                ShowOsd();
            });
            _player.Buffering += (_, args) => Dispatcher.BeginInvoke(() =>
            {
                // v1.4.67：先记百分比再去重——Time 恒 0 的流靠百分比是否冻住判停滞。
                // 只在变化 ≥1 个百分点时更新变化时刻：百分比缓慢爬升会累积触发，
                // 同值事件连发不会把冻住的百分比刷成"还在动"。
                if (_lastBufferPercent < 0 || Math.Abs(args.Cache - _lastBufferPercent) >= 1)
                {
                    _lastBufferPercent = args.Cache;
                    _lastBufferPercentChangedAtUtc = DateTime.UtcNow;
                }
                var txt = args.Cache < 100 ? $"缓冲中 {args.Cache:F0}%" : "播放中";
                if (PlayState.Text == txt) return;   // 高频事件去重，避免无效 UI 刷新
                PlayState.Text = txt;
                ShowOsd();
            });
            _player.EncounteredError += (_, _) => Dispatcher.BeginInvoke(HandlePlayError);
            // v1.4.16：直播流播完（EndReached）不是正常结束——HLS 窗口耗尽/playlist 刷新失败时
            // libvlc 会停在这里；点播文件播完才是正常的，由 OnPlayerEndReached 里的 IsLiveStream 区分。
            _player.EndReached += (_, _) => Dispatcher.BeginInvoke(OnPlayerEndReached);
            VideoView.MediaPlayer = _player;
            _engineReady = true;
            _stallWatch.Start();
            AppLog.Info($"engine ready libVLC {_libvlc.Version}");
            // 直播实时字幕：设置里开着时随引擎就绪启动（播放器只建一次，服务也只建一次）。
            if (_config.LiveSubtitleEnabled) EnsureSubtitleService();
            if (PlayState.Text == "引擎初始化…") PlayState.Text = "就绪";
        }
        catch (Exception ex)
        {
            // L10：关闭中不弹框、不写 UI 状态（关闭时信号量释放会使等待中的调用以 ObjectDisposedException 到此）。
            if (_closing) return;
            _engineFailed = true;            // 标记失败，后续不再反复初始化/弹窗
            PlayState.Text = "引擎初始化失败";
            AppLog.Error("engine init failed: " + ex.Message);
            // v1.4.15 迭代 1：关闭期间不弹窗，否则弹窗会挡住关闭流程。
            if (!_closing)
                MessageBox.Show(this, "VLC 引擎初始化失败：" + ex.Message, "错误",
                    MessageBoxButton.OK, MessageBoxImage.Error);
        }
        // L10：关闭时信号量可能已释放，Release 抛 ObjectDisposedException 属正常关闭。
        finally { try { _engineGate.Release(); } catch (ObjectDisposedException) { } }
    }

    // ---------- 频道数据 ----------

    private async Task LoadPlaylistAsync(bool forceRefresh, CancellationToken ct)
    {
        var seq = ++_loadSeq;   // 本次请求序号
        try
        {
            await _loadGate.WaitAsync(ct);
            try
            {
                // 若等待期间又有更新的加载请求，本次结果作废
                if (seq != _loadSeq) return;
                await LoadCoreAsync(forceRefresh, ct);
            }
            // L10：关闭时信号量可能已释放，Release 抛 ObjectDisposedException 属正常关闭。
            finally { try { _loadGate.Release(); } catch (ObjectDisposedException) { } }
        }
        catch (OperationCanceledException)
        {
            // F6(c)：取消属正常关闭/切换，不上抛到 async void 的 Window_Loaded。
        }
        catch (ObjectDisposedException)
        {
            // L10：关闭时信号量已释放，等待中的调用到此属正常关闭，不上抛。
        }
    }

    private async Task LoadCoreAsync(bool forceRefresh, CancellationToken ct)
    {
        // F6(c)：触 UI 前检查取消/关闭状态。
        if (_closing || ct.IsCancellationRequested) return;
        // v1.4.35：刷新按钮的反馈——记下刷新前的频道数，成功后告诉用户刷了多少、
        // 有没有变化、几点刷的；以前只写“已载入 N 个频道”，和初次加载一个样，
        // 用户点了刷新、列表没变时根本看不出它干没干活。
        var beforeCount = _all.Count;
        if (forceRefresh) PlayState.Text = "正在刷新…";
        var src = _config.Playlists.FirstOrDefault(p => p.Name == _config.ActivePlaylist)
                  ?? _config.Playlists.FirstOrDefault();
        if (src is null)
        {
            EmptyState.Visibility = Visibility.Visible;
            // v1.4.27（M28）：首跑无播放列表时也要隐藏视频面，否则原生 STATIC 子窗口
            // 的浅色底盖住空状态，“暂无频道”和添加入口看不见、点不到。
            ClearVideoSurface();
            PlayState.Text = "未添加播放列表";
            return;
        }
        _config.ActivePlaylist = src.Name;

        // 1) 磁盘缓存：秒开
        // 深查第 21 轮：旧条件只在 _all 为空时读缓存，切源（forceRefresh）永远跳过，
        // 新源网络一失败就只能显示旧源的频道。改为列表为空或当前列表属于另一源时
        // 都先上缓存；同源刷新仍只走网络，避免缓存回滚刚刷新的列表。
        if (NeedsCacheFirst(_all.Count, _loadedSourceUrl, src.Url))
        {
            var cached = await Task.Run(() => ChannelCache.Load(src.Url));
            // F6(c)：缓存采纳（AdoptChannels 触 UI）前再检查取消/关闭。
            if (_closing || ct.IsCancellationRequested) return;
            if (cached.Count > 0)
            {
                AdoptChannels(cached);
                _loadedSourceUrl = src.Url;
                PlayState.Text = $"已载入 {cached.Count} 个频道（缓存）";
                await ResumeLastAsync();
            }
        }

        // 2) 网络刷新
        try
        {
            var text = await FetchTextAsync(src.Url, ct);
            var list = await Task.Run(() => M3uParser.Parse(text), ct);
            // F6(c)：网络结果采纳（AdoptChannels 触 UI）前再检查取消/关闭。
            if (_closing || ct.IsCancellationRequested) return;
            if (list.Count == 0 && text.Contains("#EXT-X-"))
            {
                // 单流地址（HLS 直播流）：自动包装为单频道，直接贴流地址也能看
                list.Add(new ChannelItem
                {
                    Name = GuessChannelName(src.Url),
                    Url = src.Url,
                    Group = "直播流"
                });
            }
            if (list.Count > 0)
            {
                AdoptChannels(list);
                _loadedSourceUrl = src.Url;
                _ = Task.Run(() => ChannelCache.Save(src.Url, list));   // 后台写盘，大清单不卡 UI
                // v1.4.35：刷新按钮的反馈——“已刷新”+ 数量 + 变化/时间，证明它刚跑过；
                // 初次加载仍写“已载入 N 个频道”。只刷频道列表，不重拉节目单数据
                // （节目单靠每小时自动刷新；见 EpgRefreshPolicy）。
                if (forceRefresh)
                {
                    PlayState.Text = list.Count != beforeCount
                        ? $"已刷新：{list.Count} 个频道（之前 {beforeCount} 个）"
                        : $"已刷新：{list.Count} 个频道 {DateTime.Now:HH:mm}";
                    AppLog.Info($"playlist refreshed: {list.Count} channels (was {beforeCount})");
                }
                else PlayState.Text = $"已载入 {list.Count} 个频道";
                await ResumeLastAsync();
                // 尝试从 M3U 头部解析 EPG 源并加载节目单
                // M3：_epgUrl 只在 LoadEpgAsync 成功后才更新（失败时保持旧值，下次刷新可重试）；
                // _epgLoadingUrl 防止同一地址在加载中被重复发起。
                var epgUrl = ExtractEpgUrl(text);
                // v1.4.55：记下最近一次解析出的 EPG 地址（无论加载成败）——首抓失败时
                // _epgUrl 仍为 null，自动刷新凭 _epgKnownUrl 重试，见 TryRefreshEpgIfDue。
                if (epgUrl != null) _epgKnownUrl = epgUrl;
                if (epgUrl != null && epgUrl != _epgUrl && epgUrl != _epgLoadingUrl)
                {
                    _epgLoadingUrl = epgUrl;
                    _ = LoadEpgAsync(epgUrl, ct);
                }
            }
            else if (_all.Count == 0)
            {
                // v1.4.27（M28）：源解析出 0 个频道时走 AdoptChannels 空列表——
                // 旧代码只写状态文案，EmptyState 从不显示；空列表还会隐藏视频面，
                // 空状态才能露出来、点得到。
                AdoptChannels(new List<ChannelItem>());
                PlayState.Text = "播放列表为空";
            }
            else if (_loadedSourceUrl == src.Url)
            {
                // v1.4.27：同源刷新解析出 0 个频道，旧列表保留、状态文案也要更新，
                // 否则用户看不到任何反馈，还以为刷新成功或根本没刷新。
                PlayState.Text = "刷新结果为空，保留旧列表";
            }
        }
        catch (OperationCanceledException)
        {
            // F6(c)：取消透传给 LoadPlaylistAsync 统一静默处理，不写失败状态。
            throw;
        }
        catch (Exception ex)
        {
            if (_all.Count == 0) PlayState.Text = "加载失败: " + ex.Message;
            else if (_loadedSourceUrl != src.Url)
            {
                // 深查第 21 轮：切源后网络失败且新源无缓存——当前列表属于旧源，
                // 继续显示会误导用户以为是新源内容，清空并明确报错。
                AdoptChannels(new List<ChannelItem>());
                _loadedSourceUrl = null;
                PlayState.Text = "加载失败: " + ex.Message;
            }
            else PlayState.Text = "刷新失败，使用缓存";
        }
    }

    private void AdoptChannels(List<ChannelItem> list)
    {
        var favs = _config.Favorites.ToHashSet();
        foreach (var c in list) c.IsFavorite = favs.Contains(c.Url);

        var keepUrl = _current?.Url;
        var wasPlayingUrl = _playingItem?.Url;   // V1.4：旧列表中处于播放态的频道，新列表中恢复高亮
        _all = list;
        // P3：建归一化名 → 同名频道表（首个为准的顺序与原 FirstOrDefault 一致）
        _backupByName = new Dictionary<string, List<ChannelItem>>();
        foreach (var c in list)
        {
            var key = NormalizeName(c.Name);
            if (!_backupByName.TryGetValue(key, out var bucket))
            {
                bucket = new List<ChannelItem>();
                _backupByName[key] = bucket;
            }
            bucket.Add(c);
        }
        _view = CollectionViewSource.GetDefaultView(_all);   // 重新绑定视图（_all 被整体替换）
        ChannelList.ItemsSource = _view;
        RebuildGroups();
        ApplyFilter();
        EmptyState.Visibility = _all.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        if (keepUrl != null)
        {
            var again = _all.FirstOrDefault(c => c.Url == keepUrl);
            if (again != null)
            {
                _current = again;
                if (wasPlayingUrl == keepUrl)
                {
                    _playingItem = again;
                    again.IsPlaying = true;
                }
                SelectInList(again);
            }
        }

        // v1.4.27（M28）：空列表且无正在播的频道时隐藏视频面（黑底），空状态
        // （AdoptChannels 上面已按 _all.Count 置 Visible）才能露出来、点得到；
        // 有正在播的频道时不动——切源失败清列表的路径 _current 已由 ActivatePlaylist
        // 清掉，走得到这里；同源刷新失败用缓存的路径不调 AdoptChannels。
        if (_all.Count == 0 && _current == null) ClearVideoSurface();
    }

    private async Task ResumeLastAsync()
    {
        if (_current != null) return;
        if (_config.ActiveChannelUrl is not string last) return;
        var ch = _all.FirstOrDefault(c => c.Url == last);
        if (ch == null) return;
        SelectInList(ch);
        await PlayAsync(ch);
    }

    // 响应体上限（深查第 13 轮）：播放列表/Xtream 走 20MB（实测全球源约 697KB，
    // 20MB 已是 28 倍余量）；EPG XMLTV 全量可达数十 MB，单独放宽到 200MB。
    // 上限防的是失控/恶意源把旧 GetStringAsync 的无界缓冲撑爆内存（Logo 下载同类
    // 缺口已在第 5 轮以流式限长堵上，本处是同一缺口在清单拉取侧的版本）。
    private const long MaxPlaylistBytes = 20L * 1024 * 1024;
    private const long MaxEpgBytes = 200L * 1024 * 1024;

    /// <summary>响应体超限：确定性失败，不重试（见 FetchTextAsync）。</summary>
    internal sealed class ResponseTooLargeException : Exception
    {
        public ResponseTooLargeException(long limit) : base($"响应体超过上限 {limit} 字节，已拒绝") { }
    }

    private Task<string> FetchTextAsync(string url, CancellationToken ct)
        => FetchTextAsync(url, ct, MaxPlaylistBytes);

    /// <summary>按调用方上限拉取文本：流式限长读体，超限抛 ResponseTooLargeException（不重试）。</summary>
    private async Task<string> FetchTextAsync(string url, CancellationToken ct, long maxBytes)
    {
        if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            // 网络抖动容错：最多重试 2 次（间隔 1s），仅对瞬时失败重试
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    var resolved = AppConfig.ResolveXtreamUrl(url, _config.XtreamServer, _config.XtreamUsername, _config.XtreamPassword);
                    // ResponseHeadersRead + 自建 60 秒 CTS：HttpClient.Timeout 在收到响应头后
                    // 不再约束读体（LogoService 同款处理），慢速滴流的源否则可无限挂起。
                    using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    cts.CancelAfter(TimeSpan.FromSeconds(60));
                    using var resp = await _http.GetAsync(resolved, HttpCompletionOption.ResponseHeadersRead, cts.Token);
                    resp.EnsureSuccessStatusCode();
                    return await ReadResponseTextCappedAsync(resp, maxBytes, cts.Token);
                }
                // 超限是确定性失败：重试只会再下载 20MB，不重试、不记失败日志，直接透传。
                catch (ResponseTooLargeException) { throw; }
                // 仅对瞬时失败重试；调用方取消（窗口关闭/切换源）不重试、不记失败日志，
                // 直接透传 OperationCanceledException。注意不能按异常类型排除：
                // HttpClient 超时抛的也是 TaskCanceledException（OperationCanceledException
                // 子类），但此时 ct 未取消，仍属可重试的瞬时失败，故按 ct 判定。
                catch (Exception ex) when (attempt < 2 && !ct.IsCancellationRequested)
                {
                    AppLog.Error($"fetch retry {attempt + 1} [{AppConfig.RedactUrlForLog(url)}]: {ex.Message}");
                    await Task.Delay(1000, ct);
                }
            }
        }
        // 本地文件：先按长度拒收超限文件，再读盘（不存在的文件仍由 ReadAllTextAsync 抛错，行为不变）。
        if (File.Exists(url) && new FileInfo(url).Length > maxBytes) throw new ResponseTooLargeException(maxBytes);
        return await File.ReadAllTextAsync(url, ct);
    }

    /// <summary>流式限长读响应体并解码：超限在读满上限后即停读并抛 ResponseTooLargeException；
    /// 编码优先用响应头 CharSet（与旧 GetStringAsync 口径一致），缺失/非法时回落 UTF-8。</summary>
    internal static async Task<string> ReadResponseTextCappedAsync(HttpResponseMessage resp, long maxBytes, CancellationToken ct)
    {
        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        var bytes = await LogoService.ReadCappedAsync(stream, maxBytes, ct);
        if (bytes == null) throw new ResponseTooLargeException(maxBytes);
        var charset = resp.Content.Headers.ContentType?.CharSet;
        Encoding enc;
        try { enc = string.IsNullOrWhiteSpace(charset) ? Encoding.UTF8 : Encoding.GetEncoding(charset); }
        catch { enc = Encoding.UTF8; }
        return enc.GetString(bytes);
    }

    /// <summary>从地址推断频道名：取 URL/路径的最后一段文件名（如 cctv1.m3u8 → cctv1）</summary>
    private static string GuessChannelName(string url)
    {
        try
        {
            var path = url.Contains("://") ? new Uri(url).AbsolutePath : url;
            var name = Path.GetFileNameWithoutExtension(path);
            return string.IsNullOrWhiteSpace(name) ? url : name;
        }
        catch { return url; }
    }

    private void RebuildGroups()
    {
        _suppressEvents = true;
        var prev = GroupCombo.SelectedItem as string;
        var groups = _all.Select(c => c.Group).Distinct()
                         .OrderBy(g => g, StringComparer.CurrentCulture).ToList();
        GroupCombo.Items.Clear();
        GroupCombo.Items.Add("全部");
        foreach (var g in groups) GroupCombo.Items.Add(g);
        GroupCombo.SelectedItem = prev != null && (prev == "全部" || groups.Contains(prev)) ? prev : "全部";
        _suppressEvents = false;
    }

    private void ApplyFilter()
    {
        var q = SearchBox.Text.Trim();
        var group = GroupCombo.SelectedItem as string;
        var hidden = _config.HiddenChannels.ToHashSet();
        var favOnly = _favOnly;

        // v1.4.35：把“已隐藏”标记同步到每一行（打开“显示隐藏频道”时，
        // 已隐藏的台重新出现并带标记，再点“显示频道”取消隐藏）。
        foreach (var c in _all) c.IsHidden = hidden.Contains(c.Url);

        // 过滤：隐藏频道 / 收藏 / 分组 / 搜索关键词
        // v1.4.33：搜关键词时忽略分组（分组选中"央视频道"时搜"湖南"不该出空结果）；
        // 匹配规则抽到 ChannelSearch（台号 + 央视别名），见 ChannelSearch.Matches。
        _view.Filter = c =>
        {
            var ch = (ChannelItem)c;
            if (!ChannelHiding.ShouldShow(ch.Url, hidden, _showHidden)) return false;
            if (favOnly && !ch.IsFavorite) return false;
            if (q.Length == 0 && group is string g && g != "全部" && ch.Group != g) return false;
            if (q.Length > 0 && !ChannelSearch.Matches(ch.Name, ch.Group, ch.Number, q)) return false;
            return true;
        };

        // 排序：号码（默认）或名称
        using (var defer = _view.DeferRefresh())
        {
            _view.SortDescriptions.Clear();
            _view.SortDescriptions.Add(new SortDescription(
                _sortMode == "名称" ? "Name" : "Number", ListSortDirection.Ascending));
        }

        // P1：一次枚举同时建出过滤后列表与数量，供翻台/回车直接取用，
        // 不再每按键重枚举过滤视图（L7 的计数循环并入此处）。
        _filtered.Clear();
        foreach (ChannelItem item in _view) _filtered.Add(item);
        var filteredCount = _filtered.Count;
        CountText.Text = $"{filteredCount} 个频道";
        // V1.4：有频道但被过滤得一个不剩时，给出明确反馈而不是空白列表
        NoMatchText.Visibility = _all.Count > 0 && filteredCount == 0
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SelectInList(ChannelItem ch)
    {
        if (!_view.Contains(ch))
        {
            ch = _view.Cast<ChannelItem>().FirstOrDefault(c => c.Url == ch.Url) ?? ch;
        }
        ChannelList.SelectedItem = ch;
        ChannelList.ScrollIntoView(ch);
    }

    // ---------- 播放 ----------

    /// <summary>代理状态变了才记一行（v1.4.40）：启动时引擎已记过一次，之后每次播放现探；
    /// 代理后启动→这次起走代理；代理没了→这次起直连（v1.4.41 起引擎级参数已去掉，
    /// 两个方向都不用重启）。</summary>
    private void LogProxyTransition(bool listening)
    {
        if (_lastProxyListening == listening) return;
        _lastProxyListening = listening;
        AppLog.Info(listening
            ? "local proxy 127.0.0.1:10809 appeared after startup, this playback via proxy"
            : "local proxy 127.0.0.1:10809 gone since startup, this playback connects directly");
    }

    private Task PlayAsync(ChannelItem ch) => PlayAsync(ch, false);

    private async Task PlayAsync(ChannelItem ch, bool watchdogReconnect)
    {
        if (_closing) return;                 // 窗口关闭中，不再启动播放
        if (watchdogReconnect)
        {
            // 防重复重播（CCTV-6 云电脑修复）：EndReached 与 EncounteredError 可能为同一次
            // 失败各触发一次重连，3 秒内同一 URL 只播一次，避免两个 Media 互相顶掉、秒断连锁。
            var now = DateTime.UtcNow;
            if (_lastAutoPlayUrl == ch.Url && (now - _lastAutoPlayUtc).TotalSeconds < 3) return;
            _lastAutoPlayUrl = ch.Url;
            _lastAutoPlayUtc = now;
        }
        await EnsureEngineAsync();
        if (_player is null || _libvlc is null) return;

        _switchDebounce.Stop();               // 新播放请求使挂起的防抖播放失效
        _pendingPlay = null;
        if (!watchdogReconnect)              // 用户主动播放：看门狗计数与失败计数重新开始
        {
            _stallRetryCount = 0;
            _autoReconnectCount = 0;         // v1.4.16：手动换台/重进，自动重连计数重新开始
            _lastStallAt = DateTime.MinValue;
            _lastStallRetryAt = DateTime.MinValue;
            _failCount = 0;                  // 用户手动换台：重置坏源失败链，避免永久停止自动跳台
            _recentFailedUrls.Clear();
            _fastFailStreak = 0;             // v1.4.36：手动换台新开一轮，秒断链与自动跳台计数重新开始
            _fastFailUrl = null;
            _fastFailProbed = false;
            _autoSkipCount = 0;
        }
        _lastMediaTime = -1;                  // 停滞看门狗重新计位
        _stallTicks = 0;
        _bufferingTicks = 0;
        // v1.4.72：停播 2 tick 防抖与播稳计时也随新播放清零（小窗/独立窗口 Play
        // 都有、主窗口此前漏了）——上一台残留 _stopTicks=1 时，新台开播瞬间状态
        // 落在 NothingSpecial/Stopped 的第一 tick 就凑满 2 误触发重连、烧重连计数；
        // _lastPlayingAt 残留上一台的时刻，新台位置一前进就可能按旧时长误清失败链。
        _stopTicks = 0;
        _lastPlayingAt = DateTime.MinValue;
        // v1.4.69：新播放重置后台读缓存并给 12 秒宽限（小窗/独立窗口已有、
        // 主窗口此前漏了）——旧逻辑重播后缓存仍是上一路流的过期状态，看门狗
        // 下一 tick 就按读卡死再排一次重连，烧重连计数、顶掉刚起的新播放。
        // 代号递增作废在途旧读；守卫不清，弃读逻辑到点自会起新读。
        _progressReadGeneration++;
        _cachedIsPlaying = false;
        _cachedPlayerState = VLCState.Opening;
        _cachedPlayerTime = -1;
        _cachedPlayerLength = -1;
        _cachedPlayerReadAt = DateTime.UtcNow;
        _lastBufferPercent = -1;              // v1.4.67：新播放缓冲百分比重新记
        _lastBufferPercentChangedAtUtc = DateTime.MinValue;

        // v1.4.33：换台前记下是不是新台；只有真正切到别的台才把翻译手动强制清零恢复自动
        // （同台重播/看门狗重连不恢复，让用户在同一台上做的强制开/关保持）。
        var channelChanged = _current is null || !ReferenceEquals(_current, ch);
        var previousUrl = _current?.Url;   // v1.4.44：选中同步判定用（换台才同步，见下方）

        _current = ch;
        _playSeq++;   // v1.4.15：新播放提交，代号递增，作废此前挂起的后台 Stop（2-2/2-3/2-4）
        if (channelChanged)
        {
            _subtitleForceOverride = null;
            UpdateLiveSubtitleForChannel(ch);
        }
        NowPlaying.Text = ch.Name;
        PlayState.Text = "连接中…";
        EmptyState.Visibility = Visibility.Collapsed;
        ShowOsd();
        ShowChannelOsd(ch);   // V1.4：换台信息条（频道名 + 来源徽标 + 正在播放 / 稍后播放）
        _isPaused = false;
        UpdatePauseOverlay();
        BtnPlayPause.Content = "⏸";
        FsPlayPause.Content = "⏸";
        SeekBar.Value = 0;
        TimeText.Text = "00:00";
        DurationText.Text = "--:--";
        ShowEpgForChannel(ch);

        var url = ch.Url;
        try
        {
            // 播放串行化：快速换台时避免并发调用 _player.Play（libVLC 非线程安全）
            await _playGate.WaitAsync();
            try
            {
                // v1.4.15 迭代 3：等锁期间可能已被停止（_current 已清）或被更新的换台取代
                // （_current 已指向另一 Url），此时不再启动本次播放——否则停止后流又自己起播。
                // 按 Url 比对：列表刷新后 _current 会换成同 Url 的新对象，引用比对会误判。
                if (_closing || _current?.Url != ch.Url) return;
                // v1.4.26：停止时 VideoView 被隐藏（防白屏），重播前先恢复可见再挂回视频面，
                // 否则只有声音没有画面；小窗效果进行中不恢复不挂（主窗口应保持黑屏）。
                // 挂面必须放在拿锁之后：挂面（set Hwnd）与后台 Play 拆建输入并发触同一个
                // native 播放器，03:55 长时间播放崩溃即此类竞态；拿锁后同一时间只有一个 Play 在跑。
                if (!_pipEffectActive && VideoView.Visibility != Visibility.Visible) VideoView.Visibility = Visibility.Visible;
                if (!_pipEffectActive && VideoView.MediaPlayer != _player) VideoView.MediaPlayer = _player;
                _lastPlayStartedUtc = DateTime.UtcNow;   // v1.4.36：记下播放提交时间，秒断判定用
                await Task.Run(() =>
                {
                    // 与后台 Stop 用同一把 _mainPlayerLock 串行化：锁内再校验一次，
                    // 堵住“检查通过后、Play 之前”被停止的微秒窗口。
                    lock (_mainPlayerLock)
                    {
                        if (_closing || _current?.Url != ch.Url) return;
                        // 直播实时字幕：音频回调须在 Play 之前挂上（格式协商在流启动时进行，
                        // 播起来之后再挂要等下次 Play 才生效）；挂接本身幂等，只挂一次。
                        _subtitleService?.EnsureAudioAttached();
                        // 创建新 Media 并播放，然后释放旧的（顺序：先播新的，再释放旧的，避免黑屏）
                        var media = url.Contains("://")
                            ? new Media(_libvlc!, new Uri(url))
                            : new Media(_libvlc!, url, FromType.FromPath);
                        media.AddOption($":network-caching={_config.NetworkCache}");
                        // v1.4.40/v1.4.41：每次建 Media 都现探一次本机代理——:http-proxy 是媒体选项，
                        // VLC 3.0 的 http 接入模块从输入对象继承它（与 :network-caching 同款），
                        // 现探现加才跟得上代理后启动/退出；引擎级 --http-proxy 在 v1.4.41 已去掉，
                        // 代理消失方向也不再需要重启（消失后下次播放直接直连）。
                        if (_config.UseLocalProxy)
                        {
                            var proxyOpt = LocalProxyProbe.GetHttpProxyMediaOption();
                            if (proxyOpt != null) media.AddOption(proxyOpt);
                            LogProxyTransition(proxyOpt != null);
                        }
                        _player!.Play(media);
                        lock (_mediaLock)
                        {
                            var old = _currentMedia;
                            _currentMedia = media;   // 新 Media 接管播放
                            old?.Dispose();          // 旧 Media 已停止，安全释放
                        }
                    }
                });
            }
            // L10：关闭时信号量可能已释放，Release 抛 ObjectDisposedException 属正常关闭。
            finally { try { _playGate.Release(); } catch (ObjectDisposedException) { } }
        }
        catch (Exception ex)
        {
            // L10：关闭中不写 UI、不记日志（关闭时信号量释放会使等待中的调用以 ObjectDisposedException 到此）。
            if (_closing) return;
            PlayState.Text = "播放失败";
            AppLog.Error($"play failed [{ch.Name}] {AppConfig.RedactUrlForLog(url)}: {ex.Message}");
            return;                            // 失败不写断点、不抢焦点
        }
        // F6(a)：_playGate 释放后、后续触 UI（焦点/断点保存）前再检查关闭状态。
        if (_closing) return;
        AppLog.Info($"play [{ch.Name}] {AppConfig.RedactUrlForLog(url)}");

        // V1.4：标记正在播放的频道（列表高亮）+ 标题栏同步频道名
        SetPlayingChannel(ch);
        // v1.4.44：真正换台后把列表选中同步到在播台——备用线路自动切换等路径
        // 不经选中就换台，选中停在旧台会与在播高亮不一致（回车还会重播旧台）；
        // 同台重连/重试不同步，不打扰用户正在浏览的选中位置。判定见 PlaybackHotkeys。
        if (_view != null)
        {
            var viewItem = _view.Cast<ChannelItem>().FirstOrDefault(c => c.Url == ch.Url);
            if (PlaybackHotkeys.ShouldSyncSelectionToPlaying(previousUrl, ch.Url, viewItem != null))
            {
                ChannelList.SelectedItem = viewItem;
                ChannelList.ScrollIntoView(viewItem);
            }
        }
        Title = AppTitleBase + " - " + ch.Name;

        // 应用用户设置的倍速与画面比例（MediaPlayer 级别，播放后生效）
        try
        {
            if (Math.Abs(_playbackRate - 1.0f) > 0.01f) _player.SetRate(_playbackRate);
            if (!string.IsNullOrEmpty(_aspectRatio)) ApplyAspectRatio(_aspectRatio);
        }
        catch (Exception ex) { AppLog.Error($"apply playback settings failed: {ex.Message}"); }

        // 播放启动后焦点归还频道列表：VideoView 的原生 HWND 会抢走键盘焦点，
        // 不归还会导致后续 ↑↓ 换台失效（真实用户高频场景）
        ChannelList.Focus();

        _config.ActiveChannelUrl = url;
        QueueSave();
    }

    private void AdjustVolume(int delta)
    {
        _config.Volume = Math.Clamp(_config.Volume + delta, 0, 125);
        if (_player != null) _player.Volume = _config.Volume;
        VolumeText.Text = $"音量 {_config.Volume}%";
        ShowOsd();
        QueueSave();
    }

    // ---------- 播放控制（暂停/停止/进度/倍速/画面比例） ----------

    private void BtnPlayPause_Click(object sender, RoutedEventArgs e) => TogglePlayPause();

    /// <summary>暂停恢复后清看门狗防抖计数（v1.4.73 手动恢复、v1.4.74 补新窗口
    /// 关闭自动恢复共用）：暂停期间看门狗被 _isPaused 排除、没机会清，暂停前
    /// 残留 _stopTicks=1/_bufferingTicks=4 时恢复后第一个停播/缓冲 tick 就
    /// 凑满误重连、烧重连计数；缓冲百分比变化时刻刷新给 20 秒宽限（暂停
    /// 期间百分比冻住不算卡死，Time 恒 0 的流不误判）；播稳计时清零，
    /// 暂停时长不算播稳（恢复后 Playing 事件会重新记时刻）。</summary>
    private void ResetWatchdogAfterResume()
    {
        _stopTicks = 0;
        _bufferingTicks = 0;
        _stallTicks = 0;
        _lastMediaTime = -1;
        _lastPlayingAt = DateTime.MinValue;
        if (StreamRecovery.ShouldRefreshBufferGrace(_lastBufferPercent))
            _lastBufferPercentChangedAtUtc = DateTime.UtcNow;
    }

    /// <summary>播放/暂停切换</summary>
    private void TogglePlayPause()
    {
        if (_player is null) return;
        // v1.4.35：用户手动按暂停/播放 = 接管了暂停态，关新窗口时不再自动恢复主窗口。
        _pausedForNewWindow = false;
        if (_current is null)
        {
            // 停止后按播放/暂停（按钮或空格）：重播当前选中的频道；旧代码直接 return，
            // 停止后播放键是死的，再按也不会恢复播放。
            // v1.4.26：选中项可能为空（列表刷新后选择丢失）时，退到上次播放的频道
            // （_config.ActiveChannelUrl，停止时不清），再按播放键一定能恢复。
            // v1.4.27（轻微 8）：上次频道已随旧源被删（last 为空）时旧代码直接落空、
            // 按钮按了没任何反馈；改为退到第一个可用频道，都没有时给状态提示。
            if (ChannelList.SelectedItem is ChannelItem ch) _ = PlayAsync(ch);
            else
            {
                ChannelItem? target = null;
                if (!string.IsNullOrEmpty(_config.ActiveChannelUrl))
                    target = _all.FirstOrDefault(c => c.Url == _config.ActiveChannelUrl);
                target ??= _all.FirstOrDefault();
                if (target != null) { SelectInList(target); _ = PlayAsync(target); }
                else PlayState.Text = "没有可播放的频道，请先添加播放列表";
            }
            return;
        }
        if (_isPaused)
        {
            _player.Play();
            _isPaused = false;
            ResetWatchdogAfterResume(); // v1.4.73/v1.4.74：清防抖计数+缓冲宽限
            BtnPlayPause.Content = "⏸";
            FsPlayPause.Content = "⏸";
            PlayState.Text = "播放中";
        }
        else
        {
            _player.Pause();
            _isPaused = true;
            BtnPlayPause.Content = "▶";
            FsPlayPause.Content = "▶";
            PlayState.Text = "已暂停";
        }
        UpdatePauseOverlay();
        ShowOsd();
    }

    /// <summary>回车播选中台（v1.4.44）：选中台就是当前台且正在播时不重播（只弹信息条），
    /// 暂停时只恢复播放，当前台已停/出错时重试；其余情况照常切台。判定见 PlaybackHotkeys.DecideEnter。
    /// v1.4.47 起鼠标双击与搜索单击也走这里，鼠标与回车语义一致。</summary>
    private void PlayOnEnter(ChannelItem ch)
    {
        var selectionIsCurrent = _current != null && _current.Url == ch.Url;
        // Opening（连接中）与 Buffering 同等对待：流还在建连时回车不拆了重连（v1.4.45，
        // 云电脑实测 CCTV-5 连接中回车多播一次）；已停/出错才走重试。
        var playingOrBuffering = _cachedIsPlaying || _cachedPlayerState == VLCState.Buffering
            || _cachedPlayerState == VLCState.Opening;
        switch (PlaybackHotkeys.DecideEnter(selectionIsCurrent, _isPaused, playingOrBuffering))
        {
            case PlaybackHotkeys.EnterAction.Play:
                _ = PlayAsync(ch);
                break;
            case PlaybackHotkeys.EnterAction.Resume:
                TogglePlayPause();
                break;
            default:
                ShowChannelOsd(ch);   // 已在播：只给信息条反馈，不拆流重连
                break;
        }
    }

    /// <summary>暂停提示显隐（v1.4.34）：只跟 _isPaused 走；停止/换台时 _isPaused=false 即藏。
    /// 覆盖窗口不跟随 VideoView.Visibility 隐藏，ClearVideoSurface 里也要显式藏一次。</summary>
    private void UpdatePauseOverlay()
    {
        PauseOverlay.Visibility = _isPaused ? Visibility.Visible : Visibility.Collapsed;
    }

    private void BtnStop_Click(object sender, RoutedEventArgs e) => StopPlayback();

    /// <summary>清空视频面（v1.4.27，M27/M28/轻微7 共用）：断开 MediaPlayer、隐藏 VideoView、
    /// 立即隐藏换台信息条。只断开 MediaPlayer 不够——VideoView.MediaPlayer = null 只清 libvlc
    /// 的 Hwnd 指针，原生 STATIC 子窗口仍在，停播后只剩浅色底会盖住 WPF 黑底变白屏
    /// （见 StopPlayback 的 v1.4.26 注释）；信息条住在 VideoView.Content 的覆盖窗口里，
    /// 不跟随 VideoView.Visibility 隐藏，不立即藏会在黑屏上再漂最多 5 秒。
    /// 停止、切源、删源、空源都走这里，保证无频道可播时视频区是黑底、空状态可见可点；
    /// 重播时由 PlayAsync 恢复可见并重挂视频面。停播同时收起节目单面板（v1.4.33）。</summary>
    private void ClearVideoSurface()
    {
        try { HideChannelOsd(); } catch { }
        try { PauseOverlay.Visibility = Visibility.Collapsed; } catch { }
        try { _epgPanelManuallyOpen = false; EpgPanel.Visibility = Visibility.Collapsed; } catch { }
        // 只隐藏不拆面：VideoView.MediaPlayer = null（set Hwnd=0）与后台 Stop/Play
        // 拆建输入并发触同一个 native 播放器，长时间播放崩溃即此类竞态；
        // 隐藏已足够黑屏（子 HWND 还在、只是看不见，帧送到隐藏窗口无害），
        // 拆面只在后台 Stop 完成后的关闭/小窗路径里做（见 StartMainTeardown / ApplyPipMainEffect）。
        try { VideoView.Visibility = Visibility.Hidden; } catch { }
    }

    /// <summary>停止播放：停止当前流并清空进度</summary>
    private void StopPlayback()
    {
        // 深查第 21 轮：150ms 防抖窗口内按下的 ↑/↓ 仍挂着 _pendingPlay，停止后
        // 防抖到期会重新播起来；先清掉挂起的换台（_player 为空时同样要清）。
        _pendingPlay = null;
        _switchDebounce.Stop();
        var playerToStop = _player;
        if (playerToStop is null) return;
        // v1.4.15 2-2：代号与 _current 都在 UI 线程同步定好再排后台 Stop——
        // 旧代码把“_current 是否为空”的判断放在后台线程里，后台若抢在 UI 线程
        // 清 _current 之前跑，就会误判为“已重播”而跳过 Stop，声音继续播。
        // 代号校验：之后若有新播放提交（_playSeq 递增），迟到的 Stop 直接跳过。
        var seqAtStop = _playSeq;
        _current = null;
        _ = Task.Run(() =>
        {
            // 关闭后排队的过期 Stop 不再执行：后台释放可能已 Dispose 播放器，
            // 再 Stop 就是释放后使用；_closing 置位即停手。
            try { lock (_mainPlayerLock) { if (_closing || seqAtStop != _playSeq) return; playerToStop.Stop(); } } catch { }
        });
        // v1.4.26：只断开 MediaPlayer 不够——VideoView.MediaPlayer = null 只清 libvlc
        // 的 Hwnd 指针（VideoView.cs：mediaPlayer.Hwnd = IntPtr.Zero），VideoHwndHost
        // 的原生 STATIC 子窗口本身不会被销毁；libvlc 停掉 vout 后它只剩默认浅色底，
        // HWND 空域盖住 WPF 黑色背景，停播仍是白屏——这就是 v1.4.25 修复没起作用的原因。
        // 必须把 VideoView 整个隐藏（HwndHost 会随之隐藏子 HWND），露出 WPF 黑色背景
        // 才真正黑屏。重播时由 PlayAsync 恢复可见（重挂视频面前先恢复）。
        // v1.4.27：抽到 ClearVideoSurface（切源/删源/空源共用），并顺手立即隐藏信息条
        // （轻微 7：覆盖窗口不跟随 VideoView 隐藏，否则在黑屏上再漂最多 3 秒）。
        ClearVideoSurface();
        HideLiveSubtitle();   // 停止时字幕条立即隐藏（覆盖窗口不跟随 VideoView 隐藏）
        try
        {
            _isPaused = false;
            UpdatePauseOverlay();
            ClearPlayingChannel();          // V1.4：取消列表播放高亮
            Title = AppTitleBase;           // V1.4：标题栏恢复
            BtnPlayPause.Content = "▶";     // 已停止：显示播放图标，按下可恢复播放
            FsPlayPause.Content = "▶";
            SeekBar.Value = 0;
            TimeText.Text = "00:00";
            DurationText.Text = "--:--";
            PlayState.Text = "已停止";
            NowPlaying.Text = "未播放";
        }
        catch (Exception ex) { AppLog.Error($"stop playback failed: {ex.Message}"); }
    }

    /// <summary>进度条/时间刷新（500ms 定时器驱动）</summary>
    /// <summary>后台读播放器进度（单飞）：读 Time/Length/IsPlaying/State，写缓存，
    /// 再把数值贴回 UI。读本身可能在流卡住时阻塞几分钟——在后台线程上阻塞不影响界面；
    /// 单飞守卫保证同一时间只有一个读在跑，不会堆积线程。</summary>
    private void PollPlayerProgress()
    {
        if (_closing || _player is null || _seekDragging) return;
        // v1.4.69：上一次读满 12 秒没回来就弃掉它起新读——旧逻辑单飞守卫
        // 永不释放，缓存永远过期，看门狗反复杀已恢复的播放。
        if (_progressReadInFlight != 0
            && !StreamRecovery.ShouldAbandonPlayerRead(_progressReadStartedUtc, DateTime.UtcNow)) return;
        var generation = ++_progressReadGeneration;
        _progressReadOwner = generation;
        _progressReadStartedUtc = DateTime.UtcNow;
        Interlocked.Exchange(ref _progressReadInFlight, 1);
        var player = _player;
        var current = _current;
        _ = Task.Run(() =>
        {
            long t = -1, len = -1;
            var playing = false;
            var state = VLCState.NothingSpecial;
            try
            {
                if (player != null && current != null)
                {
                    playing = player.IsPlaying;
                    state = player.State;
                    // v1.4.37：直播流不读 Length——转储证实，流卡住/重连时 libvlc 的
                    // get_length（原生调用）在 UI 线程上阻塞，把界面冻住。直播本来就不用
                    // Length（只显示“直播”+当前时间），所以先判直播再读 Time。
                    if (IsLiveStream(current.Url)) t = player.Time;
                    else { len = player.Length; t = player.Time; }
                }
            }
            catch (Exception ex) { AppLog.Error($"poll player progress failed: {ex.Message}"); }
            // v1.4.69：只清自己持有的守卫；被弃/被新播放作废的旧读不写缓存。
            if (_progressReadOwner == generation) Interlocked.Exchange(ref _progressReadInFlight, 0);
            if (generation != _progressReadGeneration) return;
            _cachedPlayerTime = t;
            _cachedPlayerLength = len;
            _cachedIsPlaying = playing;
            _cachedPlayerState = state;
            _cachedPlayerReadAt = DateTime.UtcNow;
            // 只把数值贴回 UI 线程，不在 UI 线程碰播放器；频道已换则不贴（读的是旧台的数值）。
            var readChannel = current;
            Dispatcher.BeginInvoke(() => ApplyProgress(readChannel, t, len));
        });
    }

    /// <summary>把后台读到的进度数值写到界面（只碰 UI 控件，不碰播放器）。</summary>
    private void ApplyProgress(ChannelItem? readChannel, long t, long len)
    {
        if (_closing || _seekDragging) return;
        if (readChannel != _current) return; // 读的时候已切台，旧数值不贴
        try
        {
            if (_current != null && IsLiveStream(_current.Url))
            {
                DurationText.Text = "直播";
                TimeText.Text = FormatTime(t);
                return;
            }
            if (_current is null) return;
            // v1.4.16：直播流没有总时长——libvlc 报的 Length 只是 HLS 滑动窗口（十几秒），
            // 拿它当总时长会显示 00:18/00:16 这种“已播超总时长”；直播只显示“直播”，不驱动进度条。
            if (len > 0)
            {
                SeekBar.Maximum = len;
                if (!_seekDragging) SeekBar.Value = Math.Clamp(t, 0, len);
                DurationText.Text = FormatTime(len);
            }
            TimeText.Text = FormatTime(t);
        }
        catch (Exception ex) { AppLog.Error($"update progress failed: {ex.Message}"); }
    }

    private static string FormatTime(long ms)
    {
        if (ms < 0) return "00:00";
        var ts = TimeSpan.FromMilliseconds(ms);
        return ts.Hours > 0 ? $"{ts.Hours}:{ts.Minutes:00}:{ts.Seconds:00}" : $"{ts.Minutes:00}:{ts.Seconds:00}";
    }

    private void SeekBar_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        _seekDragging = true;
        _seekPending = true;
    }

    private void SeekBar_PreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        _seekDragging = false;
        if (_seekPending && _player != null)
        {
            _seekPending = false;
            try { _player.Time = (long)SeekBar.Value; } catch (Exception ex) { AppLog.Error($"seek failed: {ex.Message}"); }
        }
    }

    private void SeekBar_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_seekDragging) TimeText.Text = FormatTime((long)e.NewValue);
    }

    /// <summary>设置倍速（0.5x-2x）</summary>
    private void SetPlaybackRate(float rate)
    {
        _playbackRate = Math.Clamp(rate, 0.5f, 2.0f);
        if (_player != null) { try { _player.SetRate(_playbackRate); } catch (Exception ex) { AppLog.Error($"set rate failed: {ex.Message}"); } }
        ShowOsd();
    }

    /// <summary>设置画面比例：空=原始，16:9/4:3/拉伸</summary>
    private void SetAspectRatio(string ratio)
    {
        _aspectRatio = ratio;
        ApplyAspectRatio(ratio);
        ShowOsd();
    }

    private void ApplyAspectRatio(string ratio)
    {
        if (_player is null) return;
        try
        {
            // v1.4.27（轻微 5）：拉伸真正拉伸——libvlc 里拉伸不是 Scale=0（那是自适应
            // 贴合、不拉伸），而是把 AspectRatio 设成与输出窗口相同的比例：Scale=0 让画面
            // 贴合窗口、DAR 被强制成窗口比例，内容横向/纵向拉满、不留黑边。旧代码把拉伸
            // 写成与原始逐字相同，选项有名无实。
            if (ratio == "拉伸") { _player.Scale = 0; _player.AspectRatio = WindowAspectRatio(); }
            // v1.4.26：原始（空）之前用 Scale=1（libvlc 里是 1:1 像素映射，不是自适应），
            // 与“16:9/4:3/21:9”分支的 Scale=0 不一致；Scale=0 才是文档说的“自适应输出窗口”，
            // 与具体比例分支同款写法，原始比例贴合窗口、不拉伸不压扁。用户截图的 2.39:1 内容
            // 是 CCTV-4 播的宽银幕节目本身带进 16:9 信号里的黑边，不是应用拉伸——应用不改尺寸，
            // 只把这个不一致修掉，保证以后进设置保存后画面仍是正确的自适应。
            else if (string.IsNullOrEmpty(ratio)) { _player.Scale = 0; _player.AspectRatio = ""; }
            else { _player.Scale = 0; _player.AspectRatio = ratio; }
        }
        catch (Exception ex) { AppLog.Error($"apply aspect ratio failed: {ex.Message}"); }
    }

    /// <summary>当前视频区的宽高比（约分后 "W:H"，如 16:9）：拉伸模式的 DAR 目标。
    /// 窗口未布局或尺寸异常时回落 16:9，避免 1:1 这类无意义的比例。</summary>
    private string WindowAspectRatio()
    {
        var w = (int)Math.Round(VideoView.ActualWidth);
        var h = (int)Math.Round(VideoView.ActualHeight);
        if (w < 10 || h < 10) return "16:9";
        var g = Gcd(w, h);
        return $"{w / g}:{h / g}";
    }

    private static int Gcd(int a, int b)
    {
        while (b != 0) { var t = b; b = a % b; a = t; }
        return a;
    }

    private void ToggleFavorite(ChannelItem ch)
    {
        ch.IsFavorite = !ch.IsFavorite;
        if (ch.IsFavorite)
        {
            if (!_config.Favorites.Contains(ch.Url)) _config.Favorites.Add(ch.Url);
        }
        else _config.Favorites.Remove(ch.Url);
        if (_favOnly) ApplyFilter();
        QueueSave();
    }

    private void QueueSave()
    {
        _saveDebounce.Stop();
        _saveDebounce.Start();
    }

    /// <summary>配置保存放后台线程（v1.4.15 迭代 3）：Save 含 DPAPI 加密 + 原子换名，
    /// 同步写盘在慢盘/杀毒扫描时会卡 UI；迭代 1 只改了防抖路径，本处补上其余 6 处直接调用。
    /// 读盘失败待确认时仍走 UI 线程（Save 里要弹确认框）；退出时的最后一次保存见 Window_Closing。</summary>
    private void SaveConfigAsync()
    {
        if (AppConfig.ReadFailurePending) _config.Save();
        else _ = Task.Run(() => _config.Save());
    }

    private void ToggleFullscreen()
    {
        _lastFullscreenToggleUtc = DateTime.UtcNow; // 双击识别的防重入时间戳：切完 300ms 内忽略左键按下
        if (!_fullscreen)
        {
            // 小窗播时主窗口是黑+最小化：用户主动切全屏时先解除该效果，后面正常进全屏
            // （小窗不设 Owner，最小化主窗口不会连带隐藏小窗，无需恢复 Owner 关系）
            if (_pipEffectActive)
            {
                _pipEffectActive = false;
            }
            // 进全屏前记住当前状态与位置：退出时原样恢复（最大化回 Maximized，普通窗口回原尺寸位置）
            _preFullscreenState = WindowState == WindowState.Minimized ? WindowState.Normal : WindowState;
            _preFullscreenBounds = WindowState == WindowState.Maximized
                ? RestoreBounds
                : new Rect(Left, Top, Width, Height);
            // 侧栏宽度只在展开时保存：小窗开着或用户已手动收起时 SideCol.Width 是 0，
            // 直接保存会把 _sideWidth 覆写为 0，退出全屏/关小窗后侧栏再也拉不出来（v1.4.8 bug）。
            if (SideCol.Width.Value > 0) _sideWidth = SideCol.Width;
            _fsSideCollapsed = _sideCollapsed || SideCol.Width.Value <= 0;
            SideCol.Width = new GridLength(0);
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            WindowState = WindowState.Maximized;
            _fullscreen = true;
            StatusBar.Visibility = Visibility.Collapsed;  // 全屏沉浸：隐藏状态栏
            SideToggleBtn.Visibility = Visibility.Collapsed; // 全屏隐藏侧栏按钮
            if (_pipWindow != null) _pipWindow.HidePipForFullscreen(); // 全屏隐藏小窗（不触动托盘图标）
            // 全屏控制浮层：鼠标移动显示，静止自动隐藏
            MouseMove += Fullscreen_MouseMove;
            ShowFullscreenOverlay();
            ReattachVideoSurface(); // WindowStyle 改变会重建顶层 HWND，VideoView 原生视频子 HWND 随之销毁，需重挂
        }
        else
        {
            // 退出全屏恢复侧栏：小窗还开着时侧栏仍由小窗管着（保持收起，关小窗时再恢复，
            // 小窗已关则清掉 _pipCollapsedSidebar，走下面的正常恢复）；
            // 进全屏前用户已手动收起时保持收起；否则恢复展开宽度。
            if (_pipCollapsedSidebar && _pipWindow != null)
            {
                SideCol.Width = new GridLength(0);
            }
            else
            {
                _pipCollapsedSidebar = false;
                SideCol.Width = _fsSideCollapsed ? new GridLength(0) : ExpandedSideWidth();
            }
            _sideCollapsed = SideCol.Width.Value <= 0;
            WindowStyle = WindowStyle.SingleBorderWindow;
            ResizeMode = ResizeMode.CanResize;
            // 按进全屏前的状态恢复：最大化回 Maximized，普通窗口回原尺寸位置，不再写死 Normal。
            // 写死 Normal 会让最大化窗口退出时缩成小窗，双击第二下落到任务栏上，点任务栏图标即最小化。
            if (_preFullscreenState == WindowState.Maximized)
            {
                WindowState = WindowState.Maximized;
            }
            else
            {
                WindowState = WindowState.Normal;
                if (WindowPlacement.CanRestore(_preFullscreenBounds.Left, _preFullscreenBounds.Top,
                        _preFullscreenBounds.Width, _preFullscreenBounds.Height))
                {
                    var (cl, ct, cw, ch) = WindowPlacement.ClampToVisible(
                        _preFullscreenBounds.Left, _preFullscreenBounds.Top,
                        _preFullscreenBounds.Width, _preFullscreenBounds.Height);
                    Left = cl;
                    Top = ct;
                    Width = cw;
                    Height = ch;
                }
            }
            _fullscreen = false;
            _osdTimer.Stop();
            _fsHideTimer.Stop();
            MouseMove -= Fullscreen_MouseMove;
            FullscreenOverlay.Visibility = Visibility.Collapsed; // 退出全屏隐藏浮层
            StatusBar.Visibility = Visibility.Visible;    // 退出全屏恢复状态栏
            SideToggleBtn.Visibility = Visibility.Visible; // 恢复侧栏按钮
            SideToggleBtn.SetValue(TextBlock.TextProperty, _sideCollapsed ? "▶" : "◀"); // 箭头跟随侧栏实际状态
            if (_pipWindow != null && _pipChannel != null) _pipWindow.ShowPip(); // 恢复小窗（顺带撤掉托盘图标）
            ReattachVideoSurface(); // 同上：样式改完重挂视频面，否则 libvlc 往已销毁的 HWND 送帧导致黑屏
            ApplyPipMainEffect(); // 小窗开着：退出全屏后主窗口仍应黑+最小化（重挂的延迟回调会被效果标志拦住）
        }
    }

    /// <summary>重挂视频面：WindowStyle 改变会重建顶层 HWND，VideoView 的原生视频子 HWND
    /// 随之销毁，libvlc 仍往已销毁的 HWND 送帧导致黑屏；把 MediaPlayer 先置 null 再挂回，
    /// 强制 VideoView 重建视频面。Dispatcher 上执行，等样式切换完成后再挂。</summary>
    private void ReattachVideoSurface()
    {
        if (_player is null || _closing) return;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_player is null || _closing) return;
            if (_pipEffectActive) return; // 小窗播时主窗口应保持黑屏，不重挂
            try
            {
                VideoView.MediaPlayer = null;
                VideoView.MediaPlayer = _player;
                // v1.4.26：停止后 VideoView 是隐藏的（防白屏）；全屏切换/小窗恢复后重挂时，
                // 有正在播的频道才恢复可见——已停止（_current 为空）时保持隐藏，否则重挂的
                // 已停播放器的空 STATIC 窗口又会露出来变白。
                if (_current != null) VideoView.Visibility = Visibility.Visible;
                AppLog.Info("video surface reattached after fullscreen toggle");
                // 1 秒后检查：重挂后仍未恢复播放（不含用户主动暂停），重播当前频道兜底
                _reattachCheckTimer.Stop();
                _reattachCheckTimer.Start();
                // 小窗开着时按 F11 进主全屏：主播放器是停着的，别等 1 秒检查，直接重播当前频道。
                // （退出全屏且小窗开着时，回调跑到这里之前 ApplyPipMainEffect 已把标志置回真，
                // 上面的 _pipEffectActive 守卫会提前返回，走不到这里，不会跟小窗效果打架）
                // v1.4.27（轻微 6）：补上 1 秒检查同款 Buffering 守卫——缓冲中 IsPlaying 为
                // false，慢启动流会被误判为“没恢复”而多播一次（新建 Media、重新缓冲，画面闪断）。
                // v1.4.37：这里读后台缓存，不直接读播放器（is_playing/get_state 是原生调用，
                // 流卡住时会在 UI 线程上阻塞）。缓存最多滞后 500ms，重挂 1 秒后检查时已刷新过。
                if (_current != null && !_isPaused && !_cachedIsPlaying && _cachedPlayerState != VLCState.Buffering)
                    _ = PlayAsync(_current);
            }
            catch (Exception ex) { AppLog.Error($"reattach video surface failed: {ex.Message}"); }
        }), DispatcherPriority.Loaded);
    }

    /// <summary>重挂后 1 秒检查：播放器已停且非用户暂停时，重播当前频道兜底。</summary>
    private void OnReattachCheckTick()
    {
        _reattachCheckTimer.Stop();
        if (_pipEffectActive) return; // 小窗播时主窗口应保持黑屏，不重播
        if (_closing || _player is null || _current is null || _isPaused) return;
        try
        {
            // v1.4.15 迭代 1：缓冲中（Buffering）时 IsPlaying 为 false，慢启动流会被误判
            // 未恢复而多播一次；缓冲态也视为“正在播”，不重播。
            // v1.4.37：读后台缓存，不直接读播放器（is_playing/get_state 是原生调用，
            // 流卡住时会在 UI 线程上阻塞）。
            if (!_cachedIsPlaying && _cachedPlayerState != VLCState.Buffering)
            {
                AppLog.Info("video surface still not playing after reattach, replaying current channel");
                _ = PlayAsync(_current);
            }
        }
        catch (Exception ex) { AppLog.Error($"reattach check failed: {ex.Message}"); }
    }

    /// <summary>全屏鼠标移动：显示控制浮层并重置隐藏计时</summary>
    private void Fullscreen_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_fullscreen) return;
        ShowFullscreenOverlay();
    }

    /// <summary>显示全屏控制浮层并更新当前频道名，3 秒后自动隐藏</summary>
    private void ShowFullscreenOverlay()
    {
        if (!_fullscreen) return;
        FsNowPlaying.Text = _current?.Name ?? "未播放";
        FsPlayPause.Content = _isPaused ? "▶" : "⏸";
        FullscreenOverlay.Visibility = Visibility.Visible;
        _fsHideTimer.Stop();
        _fsHideTimer.Start();
    }

    // ---------- 侧栏收起/展开 ----------

    /// <summary>侧栏展开宽度：_sideWidth 只在展开时保存，正常是上次的展开宽度；
    /// 一旦被覆写为 0（v1.4.8 全屏入口无条件保存的 bug），回落 300，避免侧栏再也拉不出来。</summary>
    private GridLength ExpandedSideWidth() =>
        _sideWidth.Value > 0 ? _sideWidth : new GridLength(300);

    /// <summary>侧栏边缘按钮：收起/展开侧栏</summary>
    private void SideToggle_Click(object sender, RoutedEventArgs e) => ToggleSidebar();

    /// <summary>收起/展开侧栏：收起时缩进最左，视频区占满</summary>
    private void ToggleSidebar()
    {
        if (_sideCollapsed)
        {
            // 展开：恢复之前宽度（_sideWidth 被覆写为 0 时回落 300，否则再也拉不出来）
            SideCol.Width = ExpandedSideWidth();
            _sideCollapsed = false;
            SideToggleBtn.SetValue(TextBlock.TextProperty, "◀");
        }
        else
        {
            // 收起：只在展开时记录当前宽度；小窗/全屏已把宽度压到 0 时不再保存，否则 _sideWidth 被覆写为 0
            if (SideCol.Width.Value > 0) _sideWidth = SideCol.Width;
            SideCol.Width = new GridLength(0);
            _sideCollapsed = true;
            SideToggleBtn.SetValue(TextBlock.TextProperty, "▶");
        }
    }

    /// <summary>一键恢复初始布局：侧栏展开、小窗关闭、退出全屏</summary>
    private void ResetLayout()
    {
        // 退出全屏
        if (_fullscreen) ToggleFullscreen();
        // 关闭小窗
        if (_pipWindow != null && _pipWindow.IsVisible) ClosePip();
        // 展开侧栏
        if (_sideCollapsed)
        {
            SideCol.Width = ExpandedSideWidth();
            _sideCollapsed = false;
            SideToggleBtn.SetValue(TextBlock.TextProperty, "◀");
        }
        // 恢复状态栏
        StatusBar.Visibility = Visibility.Visible;
        AppLog.Info("layout reset");
    }

    // ---------- 数字键换台 / 换台 OSD / 播放高亮（V1.4） ----------

    /// <summary>数字键输入：缓冲 → OSD 预览 → 唯一匹配立即提交，否则 1.2s 超时提交</summary>
    private void HandleDigit(char d)
    {
        _digitBuf = DigitTuner.AppendDigit(_digitBuf, d);
        OsdName.Text = _digitBuf;
        OsdNow.Text = "输入频道号…";
        OsdNow.Visibility = Visibility.Visible;
        OsdNowProgress.Visibility = Visibility.Collapsed;
        OsdNext.Visibility = Visibility.Collapsed;
        OsdNext2.Visibility = Visibility.Collapsed;
        OsdSourceBadge.Visibility = Visibility.Collapsed;
        ChannelOsd.Visibility = Visibility.Visible;
        _osdHideTimer.Stop();
        _osdHideTimer.Start();
        if (DigitTuner.ShouldCommit(_all, _digitBuf))
        {
            CommitDigits();
            return;
        }
        _digitTimer.Stop();
        _digitTimer.Start();
    }

    /// <summary>提交当前数字缓冲：匹配频道则换台，无匹配则提示后消失</summary>
    private void CommitDigits()
    {
        _digitTimer.Stop();
        var buf = _digitBuf;
        _digitBuf = "";
        if (buf.Length == 0) return;
        if (_closing) return;
        var ch = DigitTuner.Match(_all, buf);
        if (ch is null)
        {
            OsdName.Text = $"无 {buf} 号频道";
            OsdNow.Visibility = Visibility.Collapsed;
            OsdNowProgress.Visibility = Visibility.Collapsed;
            OsdNext.Visibility = Visibility.Collapsed;
            OsdNext2.Visibility = Visibility.Collapsed;
            OsdSourceBadge.Visibility = Visibility.Collapsed;
            ChannelOsd.Visibility = Visibility.Visible;
            _osdHideTimer.Stop();
            _osdHideTimer.Start();
            AppLog.Info($"digit tune miss: {buf}");
            return;
        }
        SelectInList(ch);
        NowPlaying.Text = ch.Name;
        ShowChannelOsd(ch);
        _ = PlayAsync(ch);
    }

    /// <summary>换台信息条（v1.4.33）：切台时在画面左下角弹出小卡片（频道名 + 正在播放含时间段与进度 +
    /// 接下来 2 个节目），5 秒自动隐藏（任意键/点鼠标也消失）。卡片小、半透明，尽量不挡画面。
    /// 数字键输入时也复用这块卡片（只填频道号/提示，不显示节目）。无 EPG 时只显示频道名。
    /// 显示期间字幕条抬高避让（SubtitleBar.Margin 从 70 改到 150），隐藏时由 HideChannelOsd 恢复。
    /// 信息条放在 VideoView.Content 里（覆盖窗口浮在视频之上），XAML 里已移到底部左侧。</summary>
    private void ShowChannelOsd(ChannelItem ch)
    {
        if (_digitBuf.Length > 0) return;
        OsdName.Text = ch.Name;
        // 来源徽标：流地址 host 是字面 IP 时才显示（IPv4→IPV4，IPv6→IPV6），域名不编。
        var badge = SourceBadge(ch.Url);
        OsdSourceText.Text = badge ?? "";
        OsdSourceBadge.Visibility = badge is null ? Visibility.Collapsed : Visibility.Visible;
        var now = DateTime.Now;
        var progs = GetPrograms(ch);
        var pick = EpgOverlay.PickCurrentAndNext(progs, now);
        var cur = pick.Current;
        if (cur != null)
        {
            OsdNow.Text = $"正在播放：{cur.Title}  {cur.Start:HH:mm}–{cur.Stop:HH:mm}";
            OsdNow.Visibility = Visibility.Visible;
            var total = (cur.Stop - cur.Start).TotalMinutes;
            var progress = total > 0 ? Math.Clamp((now - cur.Start).TotalMinutes / total, 0, 1) : 0;
            OsdNowProgress.Value = progress;
            OsdNowProgress.Visibility = Visibility.Visible;
        }
        else if (pick.Next.Count == 0)
        {
            // v1.4.35：这个台在节目单里没有任何节目（凤凰/澳门/BBC 等 6 个台，
            // 服务端 epg.xml 里本来就没有它们的数据）——卡片只剩台名会让人以为
            // 信息条没出来；明说“暂无节目信息”，不要装作有节目。
            OsdNow.Text = "暂无节目信息";
            OsdNow.Visibility = Visibility.Visible;
            OsdNowProgress.Visibility = Visibility.Collapsed;
        }
        else
        {
            OsdNow.Visibility = Visibility.Collapsed;
            OsdNowProgress.Visibility = Visibility.Collapsed;
        }
        if (pick.Next.Count >= 1)
        {
            OsdNext.Text = $"接下来  {pick.Next[0].Start:HH:mm}  {pick.Next[0].Title}";
            OsdNext.Visibility = Visibility.Visible;
        }
        else OsdNext.Visibility = Visibility.Collapsed;
        if (pick.Next.Count >= 2)
        {
            OsdNext2.Text = $"接下来  {pick.Next[1].Start:HH:mm}  {pick.Next[1].Title}";
            OsdNext2.Visibility = Visibility.Visible;
        }
        else OsdNext2.Visibility = Visibility.Collapsed;
        ChannelOsd.Visibility = Visibility.Visible;
        // 显示期间字幕条抬高避让（v1.4.33：卡片在左下角，字幕条默认在底部中央，高度上会重叠）
        SubtitleBar.Margin = new Thickness(0, 0, 0, 150);
        _osdHideTimer.Stop();
        _osdHideTimer.Start();
    }

    /// <summary>隐藏换台信息条（v1.4.33）：5 秒定时器、按任意键、点鼠标、停播都走这里，
    /// 顺便把字幕条的抬高恢复回去。</summary>
    private void HideChannelOsd()
    {
        _osdHideTimer.Stop();
        ChannelOsd.Visibility = Visibility.Collapsed;
        SubtitleBar.Margin = new Thickness(0, 0, 0, 70);
    }

    /// <summary>
    /// 按当前台的语种决定翻译开/关（v1.4.33）：只翻英语（Whisper tiny.en 本来也只认英语）。
    /// 决定 = ResolveTranslationActive(总开关, 模式, 台名, 手动强制)；结果写进
    /// LiveSubtitleService.TranslationActive——关时服务只丢窗（不听写、不翻译、不出字幕），
    /// 音频捕获与模型保持加载，切回英语台立刻恢复。状态栏按钮文案同步更新。
    /// </summary>
    private void UpdateLiveSubtitleForChannel(ChannelItem? ch)
    {
        var active = ChannelLanguage.ResolveTranslationActive(
            _config.LiveSubtitleEnabled,
            _config.LiveSubtitleTranslationMode,
            ch?.Name,
            _subtitleForceOverride);
        var svc = _subtitleService;
        if (svc is not null) svc.TranslationActive = active;
        UpdateTranslateToggleText();
    }

    /// <summary>状态栏翻译按钮文案（v1.4.33）：自动/强制开/强制关；tooltip 显示当前实际生效状态。</summary>
    private void UpdateTranslateToggleText()
    {
        var label = _subtitleForceOverride switch
        {
            true => "翻译: 开",
            false => "翻译: 关",
            _ => "翻译: 自动",
        };
        BtnTranslateToggle.Content = label;
        var eff = _subtitleService is not null && _subtitleService.TranslationActive ? "开" : "关";
        BtnTranslateToggle.ToolTip = $"翻译强制开关：自动 → 强制开 → 强制关（只对当前台，切台后恢复自动）；当前实际：{eff}";
    }

    /// <summary>翻译强制开关（v1.4.33）：自动 → 强制开 → 强制关 → 自动；只对当前台有效。
    /// v1.4.34：点到"强制开"时总开关必须一起开——总开关关着时 ResolveTranslationActive
    /// 直接返回 false，按钮文案变了、字幕却永远不出，用户看到的就是"开关打不开"
    /// （台式机实测：总开关关时点了十几次翻译强制都只改文案、不生效）。点到"关/自动"
    /// 不动总开关；总开关刚打开时建服务并重播当前频道，让开关立刻生效。</summary>
    private void BtnTranslateToggle_Click(object sender, RoutedEventArgs e)
    {
        var (master, force) = TranslationToggle.Cycle(_config.LiveSubtitleEnabled, _subtitleForceOverride);
        _subtitleForceOverride = force;
        if (master && !_config.LiveSubtitleEnabled)
        {
            _config.LiveSubtitleEnabled = true;
            SaveConfigAsync();
            PlayState.Text = "已打开实时字幕（总开关）";
            ApplyLiveSubtitleSettings();
        }
        else
        {
            UpdateLiveSubtitleForChannel(_current);
        }
        AppLog.Info($"[Subtitle] 翻译强制: {(_subtitleForceOverride?.ToString() ?? "自动")}");
    }

    /// <summary>节目单面板手动开关（v1.4.33）：默认不常驻；E 键打开/关闭。
    /// v1.4.35：工具栏上的“节目单”按钮已去掉（切台自动显示信息条，不用单独点按钮），
    /// 完整节目单仍可用 E 键打开。</summary>
    private void ToggleEpgPanel()
    {
        _epgPanelManuallyOpen = !_epgPanelManuallyOpen;
        EpgPanel.Visibility = _epgPanelManuallyOpen ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>来源徽标：流地址 host 是字面 IP 时返回 IPV4/IPV6，域名返回 null（不编）。</summary>
    private static string? SourceBadge(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return null;
        if (!IPAddress.TryParse(uri.Host, out var ip)) return null;
        return ip.AddressFamily == AddressFamily.InterNetwork ? "IPV4" : "IPV6";
    }

    /// <summary>标记正在播放的列表项（左侧蓝色指示条）；旧项取消高亮</summary>
    private void SetPlayingChannel(ChannelItem ch)
    {
        if (ReferenceEquals(_playingItem, ch)) return;
        var old = _playingItem;
        _playingItem = ch;
        if (old != null) old.IsPlaying = false;
        ch.IsPlaying = true;
    }

    /// <summary>清除播放态高亮（停止播放/切换源时）</summary>
    private void ClearPlayingChannel()
    {
        if (_playingItem is null) return;
        _playingItem.IsPlaying = false;
        _playingItem = null;
    }

    /// <summary>EPG 每分钟刷新本地正在播放显示：节目跨档后“正在播放”保持准确，OSD 可见时同步刷新</summary>
    private void OnEpgRefreshTick()
    {
        // v1.4.22 加固：定时器回调无 try/catch，
        // 异常会直达全局弹窗（每分钟一次）；整段包住，只记日志，下次 tick 继续刷新。
        try
        {
            if (_closing || _current is null) return;
            ShowEpgForChannel(_current);
            // v1.4.32：每分钟 tick 顺带检查节目单时效——超 1 小时或当前频道节目已过期就重抓服务端。
            TryRefreshEpgIfDue();
            if (ChannelOsd.Visibility == Visibility.Visible && _digitBuf.Length == 0)
                ShowChannelOsd(_current);   // 顺带重置隐藏计时，刷新后重新计 5 秒
        }
        catch (Exception ex) { AppLog.Error($"EPG refresh tick failed: {ex.Message}"); }
    }

    /// <summary>频道 Logo 异步加载：内存/磁盘缓存命中即显示，失败留在首字符占位</summary>
    private void LogoImg_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is not Image img) return;
        img.Source = null;
        if (img.DataContext is not ChannelItem ch || string.IsNullOrWhiteSpace(ch.Logo)) return;
        _ = LoadLogoInto(img, ch.Logo);
    }

    private async Task LoadLogoInto(Image img, string url)
    {
        var bmp = await LogoService.GetAsync(url);
        // 虚拟化回收后 DataContext 可能已换绑到其他频道：仅当仍是原图请求时才赋值
        if (img.DataContext is not ChannelItem cur || cur.Logo != url) return;
        img.Source = bmp;
        if (img.Parent is Grid g && g.Children.Count > 0 && g.Children[0] is Border fallback)
            fallback.Visibility = bmp != null ? Visibility.Collapsed : Visibility.Visible;
    }

    // ---------- 窗口位置记忆（V1.4） ----------

    /// <summary>启动时恢复上次窗口位置/尺寸：校验通过才应用（并钳制到可见屏幕内），
    /// 非法/越界/非有限值时不应用记忆值、回落 XAML 默认（CenterScreen，1120x640），最大化状态单独恢复</summary>
    private void RestoreWindowPlacement()
    {
        if (_config.WindowMaximized) WindowState = WindowState.Maximized;
        if (_config.WindowWidth is double w && _config.WindowHeight is double h &&
            w >= MinWidth && h >= MinHeight &&
            _config.WindowLeft is double l && _config.WindowTop is double t &&
            WindowPlacement.CanRestore(l, t, w, h))
        {
            var (cl, ct, cw, ch) = WindowPlacement.ClampToVisible(l, t, w, h);
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = cl;
            Top = ct;
            Width = cw;
            Height = ch;
        }
        else if (!_config.WindowMaximized)
        {
            // 显式回落：不以记忆值覆盖默认位置（此前是隐式不应用，此处写明意图）。
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }
    }

    /// <summary>关闭时保存窗口位置/尺寸；最大化只记标志，避免存下异常坐标</summary>
    private void SaveWindowPlacement()
    {
        if (WindowState == WindowState.Normal && !_fullscreen)
        {
            _config.WindowLeft = Left;
            _config.WindowTop = Top;
            _config.WindowWidth = Width;
            _config.WindowHeight = Height;
        }
        _config.WindowMaximized = WindowState == WindowState.Maximized;
    }

    // ---------- 小窗播放（画中画） ----------

    private void BtnPip_Click(object sender, RoutedEventArgs e)
    {
        // 工具栏小窗按钮：若小窗开着则关闭，否则小窗播放当前选中/正在播放的频道。
        // 全屏时小窗只是隐藏（IsVisible 为假），仍算开着，点按钮应关闭而不是重开。
        // 小窗已最小化（隐藏）时则是恢复而不是关闭——小窗不进任务栏，最小化后没有别的恢复入口。
        if (_pipWindow != null)
        {
            if (!_fullscreen && (_pipWindow.WindowState == WindowState.Minimized || !_pipWindow.IsVisible))
            {
                // 小窗已最小化（隐藏 + 托盘图标）：恢复而不是关闭，走 RestorePip 以撤掉托盘图标。
                _pipWindow.RestorePip();
                return;
            }
            ClosePip(); return;
        }
        var ch = ChannelList.SelectedItem as ChannelItem ?? _current;
        if (ch != null) OpenPip(ch);
    }

    private void MiPip_Click(object sender, RoutedEventArgs e)
    {
        if (ChannelList.SelectedItem is ChannelItem ch) OpenPip(ch);
    }

    /// <summary>新窗口播放：打开独立频道窗口（多窗口同时播放）</summary>
    private async void MiNewWin_Click(object sender, RoutedEventArgs e)
    {
        if (_closing) return;
        if (ChannelList.SelectedItem is not ChannelItem ch) return;
        await EnsureEngineAsync();
        if (_closing) return;   // M4：等待期间窗口可能已关闭并释放引擎，不得再用 _libvlc 建播放器
        if (_libvlc is null) return;
        var win = new ChannelWindow(_libvlc, _config.Volume, _config.NetworkCache, _config.UseLocalProxy) { Owner = this };
        _channelWindows.Add(win);
        win.Closed += (_, _) =>
        {
            _channelWindows.Remove(win);
            ResumeMainAfterNewWindow();
        };
        win.Show();
        win.Play(ch);
        // v1.4.35：新窗口一开，主窗口必须停——两个窗口同时播就是两个声音。
        // 只要主窗口有当前台就暂停（补 3：不只看 IsPlaying——流卡在缓冲/重连时
        // IsPlaying 是 false，但恢复后会出声；_player 可能为空时直接跳过）。
        // 恢复由最后一个新窗口关闭时 ResumeMainAfterNewWindow 处理。
        if (_player is not null && NewWindowPlayback.ShouldPauseMain(_current != null, _isPaused))
        {
            _player.Pause();
            _isPaused = true;
            _pausedForNewWindow = true;
            BtnPlayPause.Content = "▶";
            FsPlayPause.Content = "▶";
            PlayState.Text = "新窗口播放中，主窗口已暂停";
            UpdatePauseOverlay();
            AppLog.Info($"new window play [{ch.Name}]: main paused");
        }
    }

    /// <summary>最后一个新窗口关闭：主窗口是被新窗口暂停的、用户中途没手动操作过暂停/
    /// 播放，就恢复主窗口播放（同款逻辑见小窗关闭恢复主窗口）。手动停播后当前频道已清，
    /// 不恢复。</summary>
    private void ResumeMainAfterNewWindow()
    {
        if (!NewWindowPlayback.ShouldResumeMain(_pausedForNewWindow, _isPaused, _current != null, _channelWindows.Count)) return;
        _pausedForNewWindow = false;
        if (_player is null || _current is null) return;
        _player.Play();
        _isPaused = false;
        // v1.4.74：自动恢复与手动恢复同口径清看门狗计数+缓冲宽限——此前
        // 这条路径漏了 v1.4.73 的修复，新窗口开多久主窗口就暂停多久，
        // 残留计数/冻住的缓冲百分比在恢复后第一个 tick 就误重连。
        ResetWatchdogAfterResume();
        BtnPlayPause.Content = "⏸";
        FsPlayPause.Content = "⏸";
        PlayState.Text = "播放中";
        UpdatePauseOverlay();
        AppLog.Info("new window closed: main resumed");
    }

    /// <summary>打开小窗播放指定频道；小窗模式下自动收起节目列表（侧栏）</summary>
    private async void OpenPip(ChannelItem ch)
    {
        if (_closing) return;
        var seq = ++_pipSeq;   // 本次打开序号
        await EnsureEngineAsync();
        // await 期间可能已关闭主窗口、或用户已关小窗又开了新的：过期续体直接返回。
        // 不复查会在已释放的引擎上建小窗（崩溃）或把已关掉的小窗复活。
        if (_closing || seq != _pipSeq) return;
        if (_libvlc is null) return;

        // 小窗播放时自动隐藏节目列表（侧栏收起），腾出视频区
        if (SideCol.Width.Value > 0)
        {
            _sideWidth = SideCol.Width;
            SideCol.Width = new GridLength(0);
            _pipCollapsedSidebar = true;
        }

        _pipChannel = ch;

        if (_pipWindow == null)
        {
            // 小窗不设 Owner：有 Owner 时最小化主窗口会连带隐藏小窗，v1.4.8 为此在可见状态下
            // 反复改 Owner（开小窗时清掉、进全屏时恢复），小窗因此丢激活、点不动；
            // 无 Owner 的独立顶层窗口不受主窗口最小化影响。主窗口关闭时已显式关小窗（见 Window_Closing）。
            _pipWindow = new PipWindow(_libvlc, _config.Volume, _config.NetworkCache, _config.UseLocalProxy);
            RestorePipPlacement(_pipWindow);
            _pipWindow.Closed += (_, _) =>
            {
                ++_pipSeq;   // 小窗已关：作废挂起的旧 OpenPip 续体
                SavePipPlacement(_pipWindow);
                RestoreMainAfterPip(); // 小窗关闭：主窗口恢复可见并恢复播放
                _pipWindow = null;
                _pipChannel = null;
                // 小窗关闭后恢复侧栏：仅恢复小窗自己收起的（见 _pipCollapsedSidebar）
                if (!_fullscreen && _pipCollapsedSidebar)
                {
                    SideCol.Width = ExpandedSideWidth();
                    _sideCollapsed = false;
                    SideToggleBtn.SetValue(TextBlock.TextProperty, "◀");
                    _pipCollapsedSidebar = false;
                }
            };
            _pipWindow.Show();
            // 全屏时新建的小窗先隐藏，退出全屏再由 ToggleFullscreen 恢复显示；
            // 同一 UI 帧内 Show 后 Hidden，不会闪现。
            if (_fullscreen) _pipWindow.Visibility = Visibility.Hidden;
            else _pipWindow.Activate(); // 主动激活：小窗要成为前台窗口才能接收鼠标，否则只见画面点不动
        }
        else if (_pipWindow.WindowState == WindowState.Minimized || !_pipWindow.IsVisible)
        {
            // 已最小化：先恢复成普通窗口再换台，否则只换台不显示；
            // 全屏隐藏的小窗只换台不显示，避免全屏时小窗弹出来盖住画面。
            // 全屏时不走 RestorePip（它会显示窗口并抢焦点），保持隐藏、托盘图标不动。
            if (_fullscreen)
            {
                _pipWindow.WindowState = WindowState.Normal;
                _pipWindow.Show();
                _pipWindow.Visibility = Visibility.Hidden;
            }
            else
            {
                _pipWindow.RestorePip();
            }
        }

        _pipWindow.Play(ch);
        ApplyPipMainEffect(); // 小窗开播：主窗口变黑并最小化（用户要的效果）
        AppLog.Info($"pip play [{ch.Name}]");
    }

    /// <summary>记忆小窗位置：关闭时保存到配置，下次打开恢复</summary>
    private void SavePipPlacement(PipWindow? win)
    {
        if (win == null) return;
        // v1.4.15 2-5：全屏时 Left/Top/Width/Height 就是满屏尺寸，存下它下次开小窗
        // 会变成满屏巨窗；全屏关闭时跳过保存，保留上次正常尺寸。
        if (win.IsPipFullscreen) return;
        _config.PipLeft = win.Left;
        _config.PipTop = win.Top;
        _config.PipWidth = win.Width;
        _config.PipHeight = win.Height;
        QueueSave();
    }

    /// <summary>恢复小窗位置：校验在屏内（副屏断开不恢复到屏幕外），部分出屏则钳制进屏内</summary>
    private void RestorePipPlacement(PipWindow win)
    {
        var (l, t, w, h) = (_config.PipLeft, _config.PipTop, _config.PipWidth, _config.PipHeight);
        if (l is null || t is null || w is null || h is null) return;
        // 小窗最小化 bug 的遗留：旧版把最小化后的白色标题栏尺寸（约 100×27）也存了下来，
        // 下次开小窗会恢复成一条细条，看着像 bug 还在。小于可用下限的直接忽略，用默认尺寸。
        if (w.Value < 160 || h.Value < 100) return;
        if (!WindowPlacement.CanRestore(l.Value, t.Value, w.Value, h.Value)) return;
        var c = WindowPlacement.ClampToVisible(l.Value, t.Value, w.Value, h.Value);
        win.Left = c.Left;
        win.Top = c.Top;
        win.Width = c.Width;
        win.Height = c.Height;
    }

    private void ClosePip()
    {
        if (_pipWindow != null)
        {
            // 直接 Close()，让 PipWindow 自己后台释放 _media/_player；
            // 主窗口关闭路径同款（见 Window_Closing），不再先 DetachEngine。
            try { _pipWindow.Close(); } catch { }
            _pipWindow = null;
        }
        RestoreMainAfterPip(); // 兜底：Closed 回调里已恢复时为空操作
        _pipChannel = null;
        // 恢复侧栏：仅恢复小窗自己收起的（Closed 回调已处理时此处的标志已清零，不会重复恢复）
        if (!_fullscreen && _pipCollapsedSidebar)
        {
            SideCol.Width = ExpandedSideWidth();
            _sideCollapsed = false;
            SideToggleBtn.SetValue(TextBlock.TextProperty, "◀");
            _pipCollapsedSidebar = false;
        }
    }

    /// <summary>
    /// 小窗开播时主窗口的效果（用户要的效果）：主窗口变黑并最小化，小窗浮在桌面上。
    /// 注意：不能用 StopPlayback()——它会清 _current，关小窗后就不知道播哪个频道了；
    /// 这里直接 _player.Stop()（只停流、不清频道），再断开视频面保证黑屏。
    /// 另：先断开小窗的 Owner，否则最小化主窗口会连带隐藏小窗（Win32 owned window 规则）。
    /// 全屏时小窗先隐藏，不做该效果；退出全屏时由 ToggleFullscreen 退出分支补做。
    /// </summary>
    private void ApplyPipMainEffect()
    {
        if (_fullscreen || _pipWindow == null || _closing || _pipEffectActive) return;
        _prePipState = WindowState;
        // 小窗无 Owner（见 OpenPip），最小化主窗口不会连带隐藏小窗，直接最小化即可。
        // 主画面变黑：停主播放器（不停小窗的独立播放器）并断开视频面。
        // 注意：MediaPlayer.Stop() 可能阻塞（等输入/输出线程拆掉卡住的直播流），
        // 必须放后台线程——UI 线程卡在这里时小窗画不出画面（黑屏）、底层鼠标钩子
        // 也跑不了（鼠标全系统卡住），就是 v1.4.12 报的“小窗黑屏 + 卡死”。
        // 与 ActivatePlaylist/RemovePlaylist 的后台 Stop 同款处理。
        // v1.4.15 2-3：标志先同步置位再排后台 Stop（旧代码先排队后置位，后台若抢跑
        // 会误判效果未生效而跳过 Stop）；执行前在锁内再校验代号与标志——
        // 关小窗后若已重播（代号变了），迟到的 Stop 直接跳过，避免停掉新起的流。
        _pipEffectActive = true;
        var mainPlayer = _player;
        if (mainPlayer != null)
        {
            var seqAtEffect = _playSeq;
            _ = Task.Run(() =>
            {
                var stopped = false;
                try
                {
                    lock (_mainPlayerLock)
                    {
                        // 关闭后排队的过期 Stop 不再执行（后台释放可能已 Dispose 播放器）。
                        if (seqAtEffect == _playSeq && _pipEffectActive && !_closing)
                        {
                            mainPlayer.Stop();
                            stopped = true;
                        }
                    }
                }
                catch { }
                // Stop 完成后再回 UI 线程断开视频面：断面与 Stop 不再并发触同一个 native 播放器。
                // 主窗口已靠隐藏 VideoView 变黑，断面晚一点不影响显示；Stop 没跑就不拆面。
                if (!stopped) return;
                try
                {
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        try { VideoView.MediaPlayer = null; } catch { }
                    }));
                }
                catch { }
            });
        }
        // 只隐藏不拆面（见 ClearVideoSurface 的注释）：拆面等后台 Stop 完成后再做。
        // v1.4.26：只拆面不够——原生 STATIC 子窗口仍在，主窗口若被手动还原（未关小窗）
        // 会露白，直接隐藏 VideoView 保证主窗口真黑。关小窗后由
        // RestoreMainAfterPip → ReattachVideoSurface 恢复可见。
        try { VideoView.Visibility = Visibility.Hidden; } catch { }
        PlayState.Text = "小窗播放中";
        WindowState = WindowState.Minimized;
        // 主窗口最小化后把小窗推到前台并激活：它是唯一可见的窗口，必须拿到输入焦点，否则只见画面点不动。
        try { _pipWindow.Activate(); } catch { }
        AppLog.Info("pip effect applied: main black + minimized");
    }

    /// <summary>小窗关闭：主窗口恢复可见并恢复播放。效果未生效或应用正在关闭时为空操作。</summary>
    private void RestoreMainAfterPip()
    {
        if (!_pipEffectActive) return;
        _pipEffectActive = false;
        if (_closing) return;
        WindowState = _prePipState == WindowState.Minimized ? WindowState.Normal : _prePipState;
        try { Activate(); } catch { } // 主窗口回到前台并拿回焦点
        ReattachVideoSurface(); // 重挂视频面（自带 1 秒检查：未播则重播当前频道）
        AppLog.Info("pip effect cleared: main restored");
    }

    // ---------- 网盘播放 ----------

    /// <summary>网盘按钮：未配 OpenList 时提示去设置，配好后打开网盘浏览窗</summary>
    private void BtnCloud_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_config.OpenListServer) ||
            string.IsNullOrWhiteSpace(_config.OpenListUsername) ||
            string.IsNullOrWhiteSpace(_config.OpenListPassword))
        {
            if (MessageBox.Show("请先在设置里填写 OpenList 服务器地址和账号密码。\n现在打开设置吗？", "网盘未配置",
                    MessageBoxButton.YesNo, MessageBoxImage.Information) == MessageBoxResult.Yes)
                BtnSettings_Click(this, e);
            return;
        }
        var dlg = new Dialogs.CloudDriveWindow(this, _config) { Owner = this };
        dlg.ShowDialog();
    }

    /// <summary>供网盘对话框调用：播放一个网盘项（主窗口或小窗）</summary>
    internal void PlayCloudItem(ChannelItem ch, bool pip)
    {
        if (_closing) return;
        if (pip) OpenPip(ch);
        else _ = PlayAsync(ch);
    }

    // ---------- 播放列表管理（供管理对话框调用） ----------

    internal List<PlaylistSource> Playlists => _config.Playlists;
    internal string? ActivePlaylistName => _config.ActivePlaylist;

    /// <summary>刷新主界面源列表面板</summary>
    private void RefreshPlaylistCombo()
    {
        _suppressSrcList = true;
        var lists = _config.Playlists;
        SrcList.ItemsSource = null;
        SrcList.ItemsSource = lists;
        // 当前激活源高亮
        var active = lists.FirstOrDefault(p => p.Name == _config.ActivePlaylist);
        if (active != null) SrcList.SelectedItem = active;
        _suppressSrcList = false;
    }

    /// <summary>展开/收起源列表面板</summary>
    private void SrcToggle_Click(object sender, RoutedEventArgs e)
    {
        var show = SrcPanel.Visibility != Visibility.Visible;
        SrcPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        SrcToggleBtn.Content = show ? "▴" : "▾";
        RefreshPlaylistCombo();
    }

    /// <summary>点击源列表切换源</summary>
    private void SrcList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSrcList) return;
        if (SrcList.SelectedItem is PlaylistSource sel && sel.Name != _config.ActivePlaylist)
        {
            ActivatePlaylist(sel.Name);
        }
        else
        {
            // 无效选择：回弹到当前激活
            _suppressSrcList = true;
            SrcList.SelectedItem = _config.Playlists.FirstOrDefault(p => p.Name == _config.ActivePlaylist);
            _suppressSrcList = false;
        }
    }

    /// <summary>切换当前播放列表并重载</summary>
    internal void ActivatePlaylist(string name)
    {
        if (name == _config.ActivePlaylist) { RefreshPlaylistCombo(); return; }
        _config.ActivePlaylist = name;
        SaveConfigAsync();
        // 切换源：停掉旧频道并清空视频面。v1.4.27（M27）：旧代码只做后台 Stop，
        // 不断开 MediaPlayer 也不隐藏 VideoView，新源为空/加载失败时白屏一直留着；
        // 与停止按钮走同一套清理（StopPlayback：后台 Stop + 代号校验 + 清视频面），
        // 再补一次 ClearVideoSurface 覆盖 _player 为空的边界；新源播起来时 PlayAsync
        // 会恢复可见、重挂视频面。
        // v1.4.15 2-4：代号校验——切源后若已播新频道（代号变了），迟到的 Stop 直接跳过，
        // 否则会停掉新起的流；此处无 1 秒重播兜底，停掉就黑屏无声。
        StopPlayback();
        ClearVideoSurface();
        _current = null;
        ClearPlayingChannel();
        Title = AppTitleBase;
        NowPlaying.Text = "未播放";
        PlayState.Text = "未播放";
        _ = LoadPlaylistAsync(true, _netCts.Token);
        RefreshPlaylistCombo();
    }

    /// <summary>删除播放列表；删的是当前列表时自动切到剩余第一个</summary>
    internal void RemovePlaylist(PlaylistSource s)
    {
        var wasActive = _config.ActivePlaylist == s.Name;
        _config.Playlists.Remove(s);
        if (wasActive)
        {
            _config.ActivePlaylist = _config.Playlists.FirstOrDefault()?.Name;
            SaveConfigAsync();
            // v1.4.27（M27）：同 ActivatePlaylist，与停止按钮走同一套清理，
            // 否则删掉当前源后新源为空/加载失败时白屏一直留着。
            // v1.4.15 2-4：同 ActivatePlaylist，代号校验防迟到的 Stop 停掉新流。
            StopPlayback();
            ClearVideoSurface();
            _current = null;
            ClearPlayingChannel();
            Title = AppTitleBase;
            NowPlaying.Text = "未播放";
            PlayState.Text = "未播放";
            _ = LoadPlaylistAsync(false, _netCts.Token);
        }
        else SaveConfigAsync();
        RefreshPlaylistCombo();
    }

    /// <summary>重命名；重名/空名拒绝；当前列表改名后激活指针同步</summary>
    internal void RenamePlaylist(PlaylistSource s, string newName)
    {
        newName = newName.Trim();
        if (newName.Length == 0) return;
        if (_config.Playlists.Any(p => p != s && p.Name == newName)) return;
        var wasActive = _config.ActivePlaylist == s.Name;
        s.Name = newName;
        if (wasActive) _config.ActivePlaylist = newName;
        SaveConfigAsync();
        RefreshPlaylistCombo();
    }

    /// <summary>自动名防重号：找一个未被占用的“播放列表 N”</summary>
    private string NextAutoName()
    {
        for (var i = _config.Playlists.Count + 1; ; i++)
        {
            var candidate = $"播放列表 {i}";
            if (_config.Playlists.All(p => p.Name != candidate)) return candidate;
        }
    }

    /// <summary>名称唯一化：重名时追加 (2)(3)…后缀</summary>
    private string EnsureUniqueName(string name, PlaylistSource? self)
    {
        var others = _config.Playlists.Where(p => p != self).ToList();
        if (others.All(p => p.Name != name)) return name;
        for (var i = 2; ; i++)
        {
            var n = $"{name} ({i})";
            if (others.All(p => p.Name != n)) return n;
        }
    }

    // ---------- 界面事件 ----------

    private void BtnAdd_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new AddPlaylistWindow(this) { Owner = this };
        if (dlg.ShowDialog() == true)
        {
            var name = string.IsNullOrWhiteSpace(dlg.SourceName)
                ? NextAutoName()
                : dlg.SourceName;
            var existing = _config.Playlists.FirstOrDefault(p => p.Url == dlg.SourceUrl);
            if (existing != null)
            {
                // 深查第 11 轮：旧代码只改 existing.Name、不回写 name，
                // 重名时 EnsureUniqueName 返回 "源名 (2)"、name 仍是原名，
                // 随后 ActivatePlaylist(name) 会激活同名的另一个播放列表，
                // 而不是用户刚改名的这条。回写 name，与 else 分支口径一致。
                name = EnsureUniqueName(name, existing);
                existing.Name = name;
            }
            else
            {
                name = EnsureUniqueName(name, null);
                _config.Playlists.Add(new PlaylistSource { Name = name, Url = dlg.SourceUrl });
            }
            SaveConfigAsync();
            ActivatePlaylist(name);   // 切到新源：停旧播、重载、刷新下拉
        }
    }

    private void BtnRefresh_Click(object sender, RoutedEventArgs e) => _ = LoadPlaylistAsync(true, _netCts.Token);

    private void BtnFav_Click(object sender, RoutedEventArgs e)
    {
        _favOnly = !_favOnly;
        (sender as Button)!.Content = _favOnly ? "★ 收藏中" : "收藏";
        ApplyFilter();
    }

    private void BtnFull_Click(object sender, RoutedEventArgs e) => ToggleFullscreen();

    /// <summary>启动时自动检测更新（v1.4.57）：开关开着才查；后台跑，不卡启动；
    /// 有新版才在状态栏露个提示（不弹框、不抢焦点、不自动下载）；已是最新或查失败都安静。</summary>
    private async Task CheckUpdateOnStartupAsync()
    {
        if (!UpdateChecker.ShouldAutoCheck(_config.AutoCheckUpdate)) return;
        UpdateChecker.CheckResult result;
        try
        {
            var current = AppVersion.Display(AppVersion.Current);
            result = await UpdateChecker.CheckAsync(current).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // 自动检测失败不打扰用户，只记日志（手动“检查更新”仍可用）。
            AppLog.Error($"auto update check failed: {ex.Message}");
            return;
        }
        if (_closing || !IsLoaded) return;
        if (!UpdateChecker.ShouldShowUpdateBadge(_config.AutoCheckUpdate, result)) return;
        await Dispatcher.BeginInvoke(() =>
        {
            if (_closing || !IsLoaded) return;
            UpdateBadge.Content = $"发现新版本 {result.LatestTag}";
            UpdateBadge.Visibility = Visibility.Visible;
            AppLog.Info($"auto update check: new version {result.LatestTag} available");
        });
    }

    /// <summary>状态栏“发现新版本”提示（v1.4.57）：点开设置，手动“检查更新”会再次确认并给出下载按钮。</summary>
    private void UpdateBadge_Click(object sender, RoutedEventArgs e)
    {
        BtnSettings_Click(sender, e);
    }

    private void BtnSettings_Click(object sender, RoutedEventArgs e)
    {
        // 诊断（H01：设置按钮点不开）：确认 Click 是否触发、对话框是否真的打开。
        AppLog.Info("settings button clicked");
        // 深查第 9 轮：必须设 Owner——OnThreadFilterMessage 的模态守卫只查 OwnedWindows，
        // 不设 Owner 时设置对话框打开期间 ↑/↓/空格/F 等全局键会漏拦截、在对话框背后换台/暂停/切全屏。
        var dlg = new Dialogs.SettingsWindow(_config) { Owner = this };
        AppLog.Info("settings window constructed, showing dialog");
        var dlgResult = dlg.ShowDialog();
        AppLog.Info($"settings dialog returned: {dlgResult}");
        if (dlgResult == true)
        {
            // 应用设置：画面比例、倍速、主题
            _aspectRatio = _config.AspectRatio ?? "";
            _playbackRate = (float)(_config.PlaybackRate > 0 ? _config.PlaybackRate : 1.0);
            ApplyAspectRatio(_aspectRatio);
            if (_player != null) { try { _player.SetRate(_playbackRate); } catch (Exception ex) { AppLog.Error($"apply rate from settings failed: {ex.Message}"); } }
            ApplyTheme(_config.Theme);
            // 直播实时字幕：开关/模型/地址改了立即生效（开→建服务并重播当前频道挂回调；关→停服务藏字幕）。
            ApplyLiveSubtitleSettings();
            // Xtream：配好凭据后要让源列表里出现 Xtream 项。旧代码只在没有任何播放列表时
            // 才加载，已有 M3U 源的用户填了 Xtream、保存后什么也不会发生（功能静默失效，
            // 也没有任何提示）。本处：无源、当前就是 Xtream、或未激活任何源时直接加载
            //（旧行为）；否则只保证源列表里有一条与当前服务器一致的 Xtream 项，
            // 用户从源列表点它即可切换——切源走 LoadPlaylistAsync，FetchTextAsync 会
            // 经 ResolveXtreamUrl 把凭据拼回 get.php 地址再拉取，无需在此处改源。
            if (!string.IsNullOrEmpty(_config.XtreamServer) &&
                !string.IsNullOrEmpty(_config.XtreamUsername) &&
                !string.IsNullOrEmpty(_config.XtreamPassword))
            {
                if (_config.Playlists.Count == 0 || _config.ActivePlaylist == "Xtream" || _config.ActivePlaylist == null)
                    _ = LoadXtreamAsync(_netCts.Token);
                else
                {
                    var xtreamUrl = $"{_config.XtreamServer.TrimEnd('/')}/get.php?type=live&output=m3u8";
                    var existing = _config.Playlists.FirstOrDefault(p => p.Name == "Xtream");
                    if (existing == null)
                    {
                        _config.Playlists.Add(new PlaylistSource { Name = "Xtream", Url = xtreamUrl });
                        SaveConfigAsync();
                        RefreshPlaylistCombo();
                        PlayState.Text = "已添加 Xtream 源，可在源列表中切换";
                    }
                    else if (existing.Url != xtreamUrl)
                    {
                        // 服务器地址改了：旧 Xtream 项的占位地址跟着更新（与 LoadXtreamAsync
                        // 的先删后加口径一致），否则切过去拉的还是旧服务器。
                        existing.Url = xtreamUrl;
                        SaveConfigAsync();
                    }
                }
            }
        }
    }

    /// <summary>
    /// 直播实时字幕：建服务并启动（只建一次；引擎未就绪时不建，由 EnsureEngineAsync 就绪后补建）。
    /// 服务事件在后台线程触发，显示一律切回 UI 线程。
    /// </summary>
    private void EnsureSubtitleService()
    {
        if (_subtitleService != null || _player is null || _closing) return;
        var service = new LiveSubtitleService(_player, _config);
        service.SubtitleReady += line => Dispatcher.BeginInvoke(() => ShowLiveSubtitle(line));
        service.StatusChanged += status => Dispatcher.BeginInvoke(() => ShowLiveSubtitleStatus(status));
        _subtitleService = service;
        service.Start();
    }

    /// <summary>
    /// 设置保存后应用实时字幕开关：开→建服务，重播当前频道让音频回调生效；
    /// 关→停服务、藏字幕条。听写模型/窗口/服务商/Key 改了要重建服务才生效（翻译器与切块器在构造时定死）。
    /// </summary>
    private void ApplyLiveSubtitleSettings()
    {
        if (_config.LiveSubtitleEnabled)
        {
            var transcribeThreads = LiveSubtitleService.ResolveTranscribeThreads(_config);
            if (_subtitleService != null &&
                (_subtitleService.WhisperModel != _config.LiveSubtitleWhisperModel ||
                 _subtitleService.WindowSeconds != _config.LiveSubtitleWindowSeconds ||
                 _subtitleService.FreeApiProvider != _config.FreeApiProvider ||
                 _subtitleService.FreeApiKey != _config.FreeApiKey ||
                 _subtitleService.AzureRegion != _config.AzureRegion ||
                 _subtitleService.CloudflareAccountId != _config.CloudflareAccountId ||
                 _subtitleService.CloudflareApiToken != _config.CloudflareApiToken ||
                 _subtitleService.TranscribeThreads != transcribeThreads))
            {
                _subtitleService.Stop();
                _subtitleService.Dispose();
                _subtitleService = null;
                HideLiveSubtitle();
            }
            var wasRunning = _subtitleService != null;
            EnsureSubtitleService();
            // 刚开启：音频回调须在 Play 之前挂上，重播当前频道让格式协商在回调生效的状态下进行。
            if (!wasRunning && _current != null && _player != null && !_closing)
                _ = PlayAsync(_current);
        }
        else if (_subtitleService != null)
        {
            _subtitleService.Stop();
            _subtitleService.Dispose();
            _subtitleService = null;
            HideLiveSubtitle();
        }
        // v1.4.33：服务建好/换好后，按当前台语种 + 翻译模式决定翻译开/关；
        // 总开关关着时服务已停，这里只写按钮文案。
        UpdateLiveSubtitleForChannel(_current);
    }

    /// <summary>显示一条实时字幕：中文大字 + 英文原文（按设置），5 秒无新字幕自动隐藏。</summary>
    private void ShowLiveSubtitle(LiveSubtitleLine line)
    {
        if (_closing) return;
        SubtitleChinese.Text = line.Chinese;
        SubtitleEnglish.Text = line.English;
        SubtitleEnglish.Visibility = _config.LiveSubtitleShowEnglish ? Visibility.Visible : Visibility.Collapsed;
        SubtitleBar.Visibility = Visibility.Visible;
        _subtitleHideTimer.Stop();
        _subtitleHideTimer.Start();
    }

    /// <summary>字幕状态提示（模型下载中、翻译服务连不上等）：空字符串 = 清除提示。
    /// v1.4.35：提示 5 秒自动消失（UnBox 0.9.16 同款）；同一条提示每个会话只显示一次，
    /// 服务重建（切台）时不再反复弹。否则中文台没有字幕行触发隐藏，这条圆角提示
    /// 会一直挂在视频上（用户 2026-11-19 照片里的那条就是它）。</summary>
    private void ShowLiveSubtitleStatus(string status)
    {
        if (_closing) return;
        _subtitleStatusTimer.Stop();
        if (string.IsNullOrEmpty(status))
        {
            SubtitleStatus.Visibility = Visibility.Collapsed;
            SubtitleStatus.Text = "";
            return;
        }
        if (!SubtitleStatusPolicy.ShouldShow(status, _lastSubtitleStatus)) return;
        _lastSubtitleStatus = status;
        SubtitleStatus.Text = status;
        SubtitleStatus.Visibility = Visibility.Visible;
        // 有状态无字幕时也把字幕条露出来，否则提示没地方显示。
        if (SubtitleBar.Visibility != Visibility.Visible)
        {
            SubtitleChinese.Text = "";
            SubtitleEnglish.Text = "";
            SubtitleEnglish.Visibility = Visibility.Collapsed;
            SubtitleBar.Visibility = Visibility.Visible;
        }
        _subtitleStatusTimer.Start();
    }

    private void HideLiveSubtitle()
    {
        _subtitleHideTimer.Stop();
        _subtitleStatusTimer.Stop();
        SubtitleBar.Visibility = Visibility.Collapsed;
    }

    /// <summary>从 M3U 头部解析 EPG 源地址（#EXTM3U url-tvg / x-tvg-url）；
    /// v1.4.60 抽到 Services/EpgUrlExtractor 纯逻辑并补单引号/等号空白/空值回落，
    /// 这里只转发（SelfTest 仍走这个入口）。</summary>
    internal static string? ExtractEpgUrl(string m3uText) => EpgUrlExtractor.Extract(m3uText);

    /// <summary>加载 EPG 节目单（XMLTV）</summary>
    private async Task LoadEpgAsync(string url, CancellationToken ct)
    {
        // F7：与 _loadSeq 同模式的序号，并捕获调用时的 url；完成时比对不一致则丢弃。
        var seq = ++_epgSeq;
        _lastEpgFetchAttempt = DateTime.Now;   // v1.4.32：记一次拉取尝试（含失败），5 分钟内不重复发起
        try
        {
            var xml = await FetchTextAsync(url, ct, MaxEpgBytes);
            // display-name 表要带出 Task.Run：out var 只能活在 lambda 内，先在外层声明再在 lambda 里赋值。
            Dictionary<string, string> displayNames = new();
            var epg = await Task.Run(() =>
            {
                var parsed = EpgParser.Parse(xml, out var names);
                displayNames = names;
                return parsed;
            }, ct);
            if (seq != _epgSeq) return;   // 已有更新的 EPG 请求，丢弃旧结果，不覆盖 _epg、不刷新当前频道节目
            _epgUrl = url;   // M3：仅成功后才更新 _epgUrl，失败时保持旧值，下次刷新仍会重试
            _epgLoadedAt = DateTime.Now;   // v1.4.32：成功才记时，失败不刷新计时（下次 tick/回前台可再试）
            _epg = epg;
            // L7：同步重建名称索引（TryAdd：仅大小写不同的 id 碰撞时先到先得，与旧线性扫描的首个匹配一致）。
            // 旧代码只把 id 键原样抄进名称索引，GetPrograms 用频道名查它时只有名字恰好等于
            // 某个 id 才命中——tvg-id 为空的频道永远看不到节目。现用解析器收到的
            // display-name → id 建索引：id 键仍先占位（名字与别台 id 撞名时 id 优先，
            // 口径与旧实现一致），display-name 只填空缺。
            _epgByName = new Dictionary<string, List<EpgProgram>>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in epg) _epgByName.TryAdd(kv.Key, kv.Value);
            foreach (var (name, id) in displayNames)
                if (epg.TryGetValue(id, out var byNameList)) _epgByName.TryAdd(name, byNameList);
            AppLog.Info($"epg loaded {epg.Count} channels from {AppConfig.RedactUrlForLog(url)}");
            // 刷新当前频道节目显示
            if (_current != null) ShowEpgForChannel(_current);
        }
        catch (OperationCanceledException)
        {
            // 取消属正常关闭/切换，静默返回。
        }
        catch (Exception ex)
        {
            // F7：失败不清空已有 _epg，仅记日志，当前节目显示保持旧数据。
            AppLog.Error($"epg load failed: {ex.Message}");
        }
        finally
        {
            // M3：加载结束（成功/失败/取消/被新请求取代）后清除在途标记；若已有更新的
            // 加载启动（标记已被覆写为新地址），不清除他人的标记。
            if (_epgLoadingUrl == url) _epgLoadingUrl = null;
        }
    }

    /// <summary>按三路触发检查节目单时效，到期就重抓（v1.4.32）：每分钟 tick、回前台时调用。
    /// 首抓失败时也重试（v1.4.55）：_epgUrl 只在成功后才赋值，首抓失败时它为 null，
    /// 旧逻辑到此直接 return，每分钟 tick/回前台永远等不到重试，节目单永久空白；
    /// 现改用最近一次解析出的地址（_epgKnownUrl）发起，仍受 5 分钟节流约束。
    /// 只在有地址且不在加载中时发起；失败不清空旧数据
    /// （LoadEpgAsync 失败分支只记日志），下次检查可再试。判定在 EpgRefreshPolicy（纯逻辑可单测）。</summary>
    private void TryRefreshEpgIfDue()
    {
        try
        {
            // v1.4.55：_epgUrl 为 null 时用最近一次解析出的地址重试首抓；两个都没有才不发起。
            var url = _epgUrl ?? _epgKnownUrl;
            if (_closing || url is null || _epgLoadingUrl != null) return;
            var expired = _current != null && EpgRefreshPolicy.EpgDataExpired(GetPrograms(_current), DateTime.Now);
            if (!EpgRefreshPolicy.ShouldRefetchEpg(_epgLoadedAt, _lastEpgFetchAttempt, DateTime.Now, expired)) return;
            AppLog.Info($"epg auto-refresh: refetching {AppConfig.RedactUrlForLog(url)} (loaded {_epgLoadedAt:HH:mm}, expired={expired})");
            _epgLoadingUrl = url;
            _ = LoadEpgAsync(url, _netCts.Token);
        }
        catch (Exception ex) { AppLog.Error($"epg auto-refresh check failed: {ex.Message}"); }
    }

    /// <summary>获取频道当前/即将播出的节目</summary>
    private List<EpgProgram> GetPrograms(ChannelItem ch) =>
        LookupPrograms(ch.TvgId, ch.Name, _epg, _epgByName);

    /// <summary>EPG 查询（纯函数，供 SelfTest 覆盖）：先按 tvg-id 查，查不到或 id 为空时
    /// 按频道名查回退索引。注意：tvg-id 为空的频道不能直接返回空——第 3 轮建的名称回退索引
    /// 正是为这类频道准备的，空 id 直接 return 会让回退永远走不到（第 4 轮 R4-A）。</summary>
    internal static List<EpgProgram> LookupPrograms(
        string? tvgId, string name,
        IReadOnlyDictionary<string, List<EpgProgram>> byId,
        IReadOnlyDictionary<string, List<EpgProgram>> byName)
    {
        if (!string.IsNullOrEmpty(tvgId) && byId.TryGetValue(tvgId, out var list)) return list;
        // 名称回退：查预建的索引，不再线性扫整个 EPG 字典（每次换台都触发，见 L7）。
        if (!string.IsNullOrEmpty(name) && byName.TryGetValue(name, out var byNameList)) return byNameList;
        return new List<EpgProgram>();
    }

    private void ShowEpgForChannel(ChannelItem ch)
    {
        var progs = GetPrograms(ch);
        // v1.4.33：这里只刷新面板内容，不决定面板显隐——面板默认不常驻，只有用户
        // 手动打开（"节目单"按钮或 E 键）时才显示；无节目时就算手动打开也只显示空面板。
        EpgPanel.Visibility = _epgPanelManuallyOpen ? Visibility.Visible : Visibility.Collapsed;
        if (progs.Count == 0)
        {
            EpgList.ItemsSource = null;
            EpgNow.Visibility = Visibility.Collapsed;
            return;
        }
        var now = DateTime.Now;
        var current = progs.FirstOrDefault(p => p.Start <= now && now < p.Stop);
        var upcoming = progs.Where(p => p.Start > now).Take(4).ToList();
        EpgList.ItemsSource = upcoming;
        if (current != null)
        {
            EpgNow.Text = $"正在播放：{current.Title}  {current.TimeRange}";
            EpgNow.Visibility = Visibility.Visible;
        }
        else EpgNow.Visibility = Visibility.Collapsed;
    }

    /// <summary>加载 Xtream Codes 频道列表：通过 M3U 输出接口获取</summary>
    private async Task LoadXtreamAsync(CancellationToken ct)
    {
        if (string.IsNullOrEmpty(_config.XtreamServer) ||
            string.IsNullOrEmpty(_config.XtreamUsername) ||
            string.IsNullOrEmpty(_config.XtreamPassword)) return;

        var server = _config.XtreamServer.TrimEnd('/');
        var url = $"{server}/get.php?username={Uri.EscapeDataString(_config.XtreamUsername)}" +
                  $"&password={Uri.EscapeDataString(_config.XtreamPassword)}&type=live&output=m3u8";
        try
        {
            PlayState.Text = "加载 Xtream…";
            var text = await FetchTextAsync(url, ct);
            var list = await Task.Run(() => M3uParser.Parse(text), ct);
            if (list.Count > 0)
            {
                AdoptChannels(list);
                _loadedSourceUrl = $"{server}/get.php?type=live&output=m3u8";
                _config.ActivePlaylist = "Xtream";
                // F7：追加前先按 Name 去重，保证 Xtream 项恰为 1。
                _config.Playlists.RemoveAll(p => p.Name == "Xtream");
                _config.Playlists.Add(new PlaylistSource { Name = "Xtream", Url = _loadedSourceUrl });
                SaveConfigAsync();
                // 深查第 14 轮：改动播放列表的各处（增/删/改名/切换）都会 RefreshPlaylistCombo，
                // 唯独本处漏了——Xtream 项已入库，源列表面板仍显示旧内容（空），要点开收起才刷新。
                RefreshPlaylistCombo();
                PlayState.Text = $"已载入 {list.Count} 个频道（Xtream）";
                AppLog.Info($"xtream loaded {list.Count} channels");
            }
            else PlayState.Text = "Xtream 无频道";
        }
        catch (Exception ex)
        {
            PlayState.Text = "Xtream 加载失败";
            AppLog.Error($"xtream load failed: {ex.Message}");
        }
    }

    /// <summary>应用主题（深色/浅色）：加载 Themes/*.xaml 资源字典。
    /// L11：主题是松散 Content 文件，缺失/损坏时加载抛错——先加载成功再替换旧字典，
    /// 失败时保持当前主题（启动时即 WPF 默认配色）并记日志，不崩溃。</summary>
    private void ApplyTheme(string theme)
    {
        var isDark = theme != "浅色";
        var merged = Application.Current.Resources.MergedDictionaries;
        var old = merged.Where(d => d.Source != null && d.Source.OriginalString.Contains("Themes/")).ToList();
        try
        {
            // 先加载：ResourceDictionary 的 Source 在设置时立即解析文件，缺失即抛错。
            var dict = new ResourceDictionary
            {
                Source = new Uri(isDark ? "Themes/Dark.xaml" : "Themes/Light.xaml", UriKind.Relative)
            };
            // 加载成功后再替换旧字典，失败时旧主题保持生效。
            foreach (var d in old) merged.Remove(d);
            merged.Add(dict);
        }
        catch (Exception ex)
        {
            AppLog.Error($"apply theme failed ({theme}): {ex.Message}，保持当前主题");
        }
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        _searchDebounce.Stop();
        _searchDebounce.Start();
    }

    /// <summary>搜索框键盘（v1.4.33）：Esc 清空；↑/↓ 在结果里移动选中（不直接播）；
    /// 回车播选中的那条（有选中时），没选中才播第一条——旧代码回车永远播第一条，
    /// 搜"凤凰"回车却播了"凤凰中文"以外的第一条就是这么来的。</summary>
    private void SearchBox_KeyDown(object sender, KeyEventArgs e)
    {
        // v1.4.73：只认无修饰键——Ctrl+回车/Ctrl+↑↓/Shift+Esc 等组合是文本
        // 编辑/系统操作，旧判定不看修饰键会误播选中台、误清搜索、误移选中。
        if (Keyboard.Modifiers != ModifierKeys.None) return;
        if (e.Key == Key.Escape)
        {
            SearchBox.Text = "";
            e.Handled = true;
        }
        else if (e.Key == Key.Down || e.Key == Key.Up)
        {
            if (_filtered.Count == 0) return;
            var idx = ChannelList.SelectedIndex < 0 ? 0 : ChannelList.SelectedIndex;
            idx = e.Key == Key.Down
                ? Math.Min(idx + 1, _filtered.Count - 1)
                : Math.Max(idx - 1, 0);
            var ch = _filtered[idx];
            ChannelList.SelectedItem = ch;
            ChannelList.ScrollIntoView(ch);
            e.Handled = true;
        }
        else if (e.Key == Key.Enter)
        {
            var target = ChannelList.SelectedItem as ChannelItem
                         ?? (_filtered.Count > 0 ? _filtered[0] : null);
            if (target != null)
            {
                SelectInList(target);
                PlayOnEnter(target);   // v1.4.44：与全局回车同语义（已在播不重播）
            }
            ChannelList.Focus();
            e.Handled = true;
        }
    }

    private void GroupCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_suppressEvents) ApplyFilter();
    }

    /// <summary>鼠标点中的频道（v1.4.47）：与右键菜单同款 ContainerFromElement 命中判定，
    /// 点在列表空白处返回 null。旧双击/搜索单击直接播 SelectedItem，
    /// 点空白也会把选中台重播一遍。</summary>
    private ChannelItem? ClickedChannel(MouseButtonEventArgs e)
    {
        var hit = e.OriginalSource as DependencyObject;
        var item = hit != null ? ItemsControl.ContainerFromElement(ChannelList, hit) as ListBoxItem : null;
        return item?.Content as ChannelItem;
    }

    private void ChannelList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        // v1.4.47：与回车同语义（已在播不重播、暂停只恢复、已停可重试，见 PlayOnEnter）；
        // 旧代码无条件 PlayAsync，双击正在播的台会拆流重连。
        if (ClickedChannel(e) is ChannelItem ch) PlayOnEnter(ch);
    }

    /// <summary>搜索结果单击即播（v1.4.33）：搜出结果后点一下就切台，不用再双击。
    /// 只在搜索框有内容时生效——平时浏览仍是双击播，避免误触；★收藏按钮的点击
    /// 会走到 FavStar_Click（那里已 e.Handled），这里按视觉树向上找，撞上星标就放行。</summary>
    private void ChannelList_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(SearchBox.Text)) return;
        if (e.OriginalSource is DependencyObject src)
        {
            var cur = src;
            while (cur != null)
            {
                if (cur is Button) return;   // 点到星标等按钮上：交给按钮自己处理
                cur = VisualTreeHelper.GetParent(cur);
            }
        }
        // v1.4.47：只播点中的那一项且与回车同语义（已在播不重播）；
        // 旧代码播 SelectedItem，点空白会误播选中台、点正在播的台会拆流重连。
        if (ClickedChannel(e) is ChannelItem ch) PlayOnEnter(ch);
    }

    /// <summary>列表右键菜单（v1.4.33 修复，用户 11:20 报点右键没反应）：右键先把光标下的项选为当前项
    /// （WPF 右键默认不改选中，菜单会作用到错台上），再直接打开列表的 ContextMenu，
    /// 不依赖默认路由（默认路由在某些状态下不出菜单）。只在成功打开时标 Handled，
    /// 失败时放行默认行为（不标 Handled），菜单出不来也不影响播放。</summary>
    private void ChannelList_PreviewMouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        try
        {
            var menu = ChannelList.ContextMenu;
            if (menu == null) return;
            var hit = e.OriginalSource as DependencyObject;
            var item = hit != null ? ItemsControl.ContainerFromElement(ChannelList, hit) as ListBoxItem : null;
            if (item?.Content is ChannelItem ch)
            {
                ChannelList.SelectedItem = ch;
                // v1.4.35：右键菜单按选中台是否已隐藏，在“隐藏频道 / 显示频道”
                // 之间只显示一个；“显示隐藏频道”勾选态与当前开关同步。
                var isHidden = ChannelHiding.IsHidden(ch.Url, _config.HiddenChannels);
                MiHideItem.Visibility = isHidden ? Visibility.Collapsed : Visibility.Visible;
                MiUnhideItem.Visibility = isHidden ? Visibility.Visible : Visibility.Collapsed;
            }
            else
            {
                MiHideItem.Visibility = Visibility.Visible;
                MiUnhideItem.Visibility = Visibility.Collapsed;
            }
            MiShowHiddenItem.IsChecked = _showHidden;
            menu.PlacementTarget = ChannelList;
            menu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
            menu.IsOpen = true;
            e.Handled = true;
        }
        catch (Exception ex) { AppLog.Error($"open channel context menu failed: {ex.Message}"); }
    }

    private void MiFavorite_Click(object sender, RoutedEventArgs e)
    {
        if (ChannelList.SelectedItem is ChannelItem ch) ToggleFavorite(ch);
    }

    /// <summary>频道列表项星标点击：直接收藏/取消收藏（更直观的交互）</summary>
    private void FavStar_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ChannelItem ch }) ToggleFavorite(ch);
        e.Handled = true;   // 阻止冒泡触发列表项选中/双击
    }

    /// <summary>隐藏当前频道（从列表移除，可恢复：打开“显示隐藏频道”后对它点“显示频道”）</summary>
    private void MiHide_Click(object sender, RoutedEventArgs e)
    {
        if (ChannelList.SelectedItem is not ChannelItem ch) return;
        ChannelHiding.Hide(_config.HiddenChannels, ch.Url);
        QueueSave();
        ApplyFilter();
        AppLog.Info($"hide channel [{ch.Name}]");
    }

    /// <summary>显示当前频道（取消隐藏；只对已隐藏的台显示这个菜单项）</summary>
    private void MiUnhide_Click(object sender, RoutedEventArgs e)
    {
        if (ChannelList.SelectedItem is not ChannelItem ch) return;
        if (!ChannelHiding.Unhide(_config.HiddenChannels, ch.Url)) return;
        QueueSave();
        ApplyFilter();
        AppLog.Info($"unhide channel [{ch.Name}]");
    }

    /// <summary>显示/隐藏“已隐藏频道”开关：勾上后已隐藏的台重新出现在列表里（带“已隐藏”标记），
    /// 再右键点“显示频道”取消隐藏；不勾时隐藏的台不在列表里。</summary>
    private void MiShowHidden_Click(object sender, RoutedEventArgs e)
    {
        _showHidden = MiShowHiddenItem.IsChecked == true;
        ApplyFilter();
        AppLog.Info($"show hidden channels: {_showHidden}");
    }

    private void SortByNumber_Click(object sender, RoutedEventArgs e)
    {
        _sortMode = "号码";
        SortByNumber.IsChecked = true;
        SortByName.IsChecked = false;
        ApplyFilter();
    }

    private void SortByName_Click(object sender, RoutedEventArgs e)
    {
        _sortMode = "名称";
        SortByNumber.IsChecked = false;
        SortByName.IsChecked = true;
        ApplyFilter();
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        // v1.4.33：换台信息条显示时按任意键先把它关掉（用户要的就是"按任意键消失"）；
        // 换台键（数字/↑↓）本身也继续走正常处理，换台会重新弹出信息条。
        if (ChannelOsd.Visibility == Visibility.Visible) HideChannelOsd();
        e.Handled = HandleGlobalKey(e.Key);
    }

    /// <summary>点鼠标也关换台信息条（v1.4.33）。视频区点的是原生 HWND，到不了 WPF 层，
    /// 那种情况靠 5 秒自动隐藏兜底；列表/按钮区的点击能收到。</summary>
    private void Window_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (ChannelOsd.Visibility == Visibility.Visible) HideChannelOsd();
    }

    /// <summary>全局快捷键统一处理：消息层拦截与 WPF 路由共用，焦点在 VLC 原生窗口时也生效</summary>
    private bool HandleGlobalKey(Key key)
    {
        if (Keyboard.FocusedElement is TextBox or MenuItem or ComboBox) return false; // 输入/菜单/下拉中不接管

        // 小窗在前台时：只放行小窗全屏相关键（F11 / 无修饰 F / Esc 由下方分支转给小窗），
        // 其余主窗口快捷键一律不接管——否则 ↑/↓ 换台、数字键、空格、S、回车会在已最小化、
        // 已停止的主播放器上重新出声，与小窗双音轨；小窗本身没有键盘操作，也不该被抢键。
        // （小窗不设 Owner，不在 OwnedWindows 里，OnThreadFilterMessage 的模态守卫拦不住它，
        // 只能在这里按 _pipWindow.IsActive 守。）
        if (_pipWindow != null && _pipWindow.IsActive)
        {
            var plainF = key == Key.F && Keyboard.Modifiers == ModifierKeys.None;
            if (key != Key.F11 && !plainF && key != Key.Escape) return false;
        }

        // 数字键换台（V1.4）：主键盘 + 小键盘，无修饰键时拦截
        var k = (int)key;
        if (Keyboard.Modifiers == ModifierKeys.None && k is >= (int)Key.D0 and <= (int)Key.D9)
        {
            HandleDigit((char)('0' + (k - (int)Key.D0)));
            return true;
        }
        if (Keyboard.Modifiers == ModifierKeys.None && k is >= (int)Key.NumPad0 and <= (int)Key.NumPad9)
        {
            HandleDigit((char)('0' + (k - (int)Key.NumPad0)));
            return true;
        }

        switch (key)
        {
            case Key.Tab when Keyboard.Modifiers == ModifierKeys.None:
                ToggleSidebar();
                return true;
            case Key.E when Keyboard.Modifiers == ModifierKeys.None:
                // v1.4.33：节目单手动开关（默认不常驻，E 键/按钮打开完整节目单）
                ToggleEpgPanel();
                return true;
            case Key.R when Keyboard.Modifiers == ModifierKeys.Control:
                ResetLayout();
                return true;
            case Key.Up when Keyboard.Modifiers == ModifierKeys.None && _filtered.Count > 0:
                MoveChannel(-1);
                return true;
            case Key.Down when Keyboard.Modifiers == ModifierKeys.None && _filtered.Count > 0:
                MoveChannel(1);
                return true;
            case Key.F when Keyboard.Modifiers == ModifierKeys.Control:
                SearchBox.Focus();
                SearchBox.SelectAll();
                return true;
            case Key.F11 when PlaybackHotkeys.ShouldHandleFullscreenKey(Keyboard.Modifiers != ModifierKeys.None):
            case Key.F when Keyboard.Modifiers == ModifierKeys.None:
                // 小窗在前台时全屏的是小窗本身：主窗口播停了、画面已断开，全屏主窗口只会看到黑屏
                if (_pipWindow != null && _pipWindow.IsActive && !_fullscreen)
                {
                    _pipWindow.TogglePipFullscreen();
                    return true;
                }
                ToggleFullscreen();
                return true;
            case Key.Escape when Keyboard.Modifiers == ModifierKeys.None
                && _pipWindow is { } pipEsc && pipEsc.IsPipFullscreen:
                pipEsc.TogglePipFullscreen();
                return true;
            case Key.Escape when Keyboard.Modifiers == ModifierKeys.None && _fullscreen:
                ToggleFullscreen();
                return true;
            // v1.4.72：音量键只认无修饰或 Shift（主键盘 + 本身要 Shift+=）——
            // Ctrl+= / Ctrl+- 等组合不再误调音量。
            case Key.OemPlus when Keyboard.Modifiers is ModifierKeys.None or ModifierKeys.Shift:
            case Key.Add when Keyboard.Modifiers is ModifierKeys.None or ModifierKeys.Shift:
                AdjustVolume(5);
                return true;
            case Key.OemMinus when Keyboard.Modifiers is ModifierKeys.None or ModifierKeys.Shift:
            case Key.Subtract when Keyboard.Modifiers is ModifierKeys.None or ModifierKeys.Shift:
                AdjustVolume(-5);
                return true;
            case Key.Up when Keyboard.Modifiers == ModifierKeys.Control:
                AdjustVolume(5);
                return true;
            case Key.Down when Keyboard.Modifiers == ModifierKeys.Control:
                AdjustVolume(-5);
                return true;
            case Key.Enter when Keyboard.Modifiers == ModifierKeys.None
                && ChannelList.SelectedItem is ChannelItem ch:
                PlayOnEnter(ch);   // v1.4.44：已在播不重播，暂停只恢复（见 PlayOnEnter）
                return true;
            case Key.Space when PlaybackHotkeys.ShouldTogglePauseOnSpace(
                _player != null, Keyboard.FocusedElement is TextBox or MenuItem or ComboBox,
                Keyboard.Modifiers != ModifierKeys.None):
                // v1.4.34：空格暂停/继续（直播/点播都走同一条 LibVLC Pause/Play）；
                // 焦点在搜索框/下拉框/菜单里时空格是打字，不抢（见 PlaybackHotkeys）。
                TogglePlayPause();
                return true;
            case Key.S when Keyboard.Modifiers == ModifierKeys.None && _player != null:
                StopPlayback();
                return true;
            case Key.OemOpenBrackets when Keyboard.Modifiers == ModifierKeys.Control:
                SetPlaybackRate(_playbackRate - 0.25f);
                return true;
            case Key.OemCloseBrackets when Keyboard.Modifiers == ModifierKeys.Control:
                SetPlaybackRate(_playbackRate + 0.25f);
                return true;
            case Key.D0 when Keyboard.Modifiers == ModifierKeys.Control:
                SetPlaybackRate(1.0f);
                return true;
        }
        return false;
    }

    private void MoveChannel(int delta)
    {
        // P1：用 ApplyFilter 缓存的 _filtered，不再每按键 ToList 全量枚举。
        if (_filtered.Count == 0) return;
        int idx;
        if (ChannelList.SelectedIndex < 0)
            idx = delta > 0 ? 0 : _filtered.Count - 1;  // 无选中：↓从第1个开始，↑从最后1个开始
        else
            idx = (ChannelList.SelectedIndex + delta + _filtered.Count) % _filtered.Count;
        var ch = _filtered[idx];
        ChannelList.SelectedItem = ch;
        ChannelList.ScrollIntoView(ch);
        NowPlaying.Text = ch.Name;             // 选中/滚动/名称即时反馈
        _pendingPlay = ch;                     // 防抖 150ms：连按时只播最后一个
        _switchDebounce.Stop();
        _switchDebounce.Start();
        ShowOsd();
        ShowChannelOsd(ch);                    // V1.4：换台 OSD 即时预览
    }

    // ---------- 坏源容错 ----------

    /// <summary>记一次播放失败（v1.4.36）：3 秒内断即秒断，同一 URL 连着秒断就加链；
    /// 首个秒断触发分片探针（只探一次），把分片真实返回码/耗时记进日志——
    /// 播放列表 200 说明不了什么，分片 403 才是 demuxer 建不出的原因。</summary>
    private void NoteFastFail(ChannelItem ch)
    {
        if (!IsLiveStream(ch.Url)) return;
        if (_lastPlayStartedUtc != DateTime.MinValue && StreamRecovery.IsFastFail(DateTime.UtcNow - _lastPlayStartedUtc))
        {
            if (_fastFailUrl == ch.Url) _fastFailStreak++;
            else { _fastFailUrl = ch.Url; _fastFailStreak = 1; }
            if (!_fastFailProbed)
            {
                _fastFailProbed = true;
                _ = ProbeSegmentAsync(ch);
            }
        }
        else
        {
            _fastFailStreak = 0;
            _fastFailUrl = ch.Url;
        }
    }

    private async Task ProbeSegmentAsync(ChannelItem ch)
    {
        try
        {
            var r = await HlsSegmentProbe.ProbeFirstSegmentAsync(_http, ch.Url, _netCts.Token);
            AppLog.Error($"segment probe: [{ch.Name}] playlist={r.PlaylistStatus?.ToString() ?? "?"} segment={r.SegmentStatus?.ToString() ?? "?"} {r.SegmentMs}ms bytes={r.SegmentBytes} err={r.Error ?? "-"}");
        }
        catch (Exception ex) { AppLog.Error($"segment probe failed [{ch.Name}]: {ex.Message}"); }
    }

    /// <summary>直播流意外播完（v1.4.16）：HLS 窗口耗尽或 playlist 刷新失败时 libvlc 停在这里；
    /// 点播文件播完是正常的，不重连；直播则自动重连同一频道，不用用户手动重进。</summary>
    private void OnPlayerEndReached()
    {
        if (_closing || _isPaused || _pipEffectActive) return;
        if (_current is not { } ch) return;
        if (!IsLiveStream(ch.Url)) return;
        NoteFastFail(ch);
        // v1.4.46：先拿到重连结果再写日志与状态——旧逻辑先写“自动重连…”再判触顶，
        // 降频期内实际没重连，状态栏却一直撒谎到看门狗下一次纠正为止。
        switch (TryAutoReconnect(ch))
        {
            case ReconnectOutcome.Queued:
                AppLog.Error($"live stream ended unexpectedly, reconnect: [{ch.Name}]");
                PlayState.Text = "直播中断，自动重连…";
                break;
            case ReconnectOutcome.AlreadyPending:
                // v1.4.48：已有一次重连在排队，本次没有新排——只写状态、不再重复记
                // 一条 reconnect ERROR（排队那次已经记过），与看门狗路径口径一致。
                PlayState.Text = "直播中断，自动重连…";
                break;
            case ReconnectOutcome.Capped:
                // v1.4.48：触顶日志同频道 10 分钟只记一次（专用去重状态），
                // 与其余三条触顶路径（重连上限/看门狗/错误）同一口径。
                if (ReconnectLimitLogDue(_endCappedLoggedUrl, _endCappedLoggedUtc, ch.Url, DateTime.UtcNow))
                {
                    AppLog.Info($"live stream ended unexpectedly, reconnect skipped (capped): [{ch.Name}]");
                    _endCappedLoggedUrl = ch.Url;
                    _endCappedLoggedUtc = DateTime.UtcNow;
                }
                PlayState.Text = StreamRecovery.CannotPlayText;
                break;
            // AutoSkipped / HardwareFallback：各自已记日志、已写状态，这里不再覆盖。
        }
    }

    /// <summary>自动重连同一频道（v1.4.16）：EndReached / 意外停播共用；连续 5 次都没播起来
    /// 就停手（流可能真死了），显示文案等用户手动处理，避免无限循环重播。
    /// CCTV-6 云电脑修复：重播前等 4 秒（3 秒分片至少轮换 1 个，避开刚失败的那批分片，
    /// 也给 SCF/CDN 一个恢复窗口）；上次重连已是 60 秒前的事则计数清零——播稳后偶发
    /// 断一次不再累计进旧失败链；真死流仍会在 5 次内停手（HW 回退照常），60 秒冷却后
    /// 看门狗会再试一次（直播流值得等它恢复，而不是永久黑屏）。
    /// v1.4.31：触顶后降频——5 分钟内不再重试、触顶 ERROR 只记一次；旧逻辑里看门狗
    /// 每 8 秒调一次就记一条 ERROR，60 秒冷却一到又重连 5 次，死源等于无限重试。</summary>
    /// <summary>自动重连结果（v1.4.46）：调用方据此写日志与状态，避免“已触顶却写自动重连中”、
    /// “已跳台却写重连同台”这类措辞误导。Queued=已排延迟重连；AlreadyPending=已有一次在排；
    /// AutoSkipped=已跳下一台；HardwareFallback=已切软解重启；Capped=触顶/降频期停手；
    /// Refused=关闭中/暂停/小窗效果，不处理。</summary>
    internal enum ReconnectOutcome { Queued, AlreadyPending, AutoSkipped, HardwareFallback, Capped, Refused }

    private ReconnectOutcome TryAutoReconnect(ChannelItem ch, bool stuckForce = false)
    {
        if (_closing || _isPaused || _pipEffectActive) return ReconnectOutcome.Refused;
        if (_reconnectPending) return ReconnectOutcome.AlreadyPending;   // 已有一次延迟重连在排队，不重复排
        // v1.4.31：触顶降频期内直接停手，不重试、不刷日志（看门狗每 8 秒调一次）。
        if (InReconnectBackoff(_autoReconnectCount, _autoReconnectCappedUntilUtc, DateTime.UtcNow))
            return ReconnectOutcome.Capped;
        // 冷却重置：上次重连超过 60 秒，旧失败链清零
        if ((DateTime.UtcNow - _lastAutoReconnectUtc).TotalSeconds > 60)
            _autoReconnectCount = 0;
        if (++_autoReconnectCount > 5)
        {
            // 硬解失败回退：连续 5 次都没播起来、且当前用的是硬件解码，
            // 很可能是硬解本身播不了这路流——自动切软解并重启（每会话一次）。
            if (TryHardwareDecodeFallback()) return ReconnectOutcome.HardwareFallback;
            // v1.4.36：秒断死流（分片 403 等）不再死磕同一台：触顶后自动跳下一台继续看
            // （每轮最多 2 次，见 ShouldAutoSkip）；再不行就明确停手显示“无法播放”。
            if (StreamRecovery.ShouldAutoSkip(_fastFailStreak, _autoSkipCount) && _filtered.Count > 1)
            {
                _autoSkipCount++;
                AppLog.Error($"auto-skip dead stream after limit: [{ch.Name}] fast-fail x{_fastFailStreak} (skip {_autoSkipCount}/{StreamRecovery.MaxAutoSkips})");
                PlayState.Text = "当前台无法播放，自动换台…";
                _autoReconnectCount = 0;
                _fastFailStreak = 0;
                MoveChannel(1);
                return ReconnectOutcome.AutoSkipped;
            }
            PlayState.Text = StreamRecovery.CannotPlayText;
            if (ReconnectLimitLogDue(_autoReconnectLimitLoggedUrl, _autoReconnectLimitLoggedUtc, ch.Url, DateTime.UtcNow))
            {
                AppLog.Error($"auto-reconnect stopped after limit: [{ch.Name}]");
                _autoReconnectLimitLoggedUrl = ch.Url;
                _autoReconnectLimitLoggedUtc = DateTime.UtcNow;
            }
            _autoReconnectCappedUntilUtc = DateTime.UtcNow.AddMinutes(5);
            return ReconnectOutcome.Capped;
        }
        _lastAutoReconnectUtc = DateTime.UtcNow;
        _reconnectPending = true;
        // v1.4.67：记下排队时的播放代号——等待期间有新播放（手动换台/别的路径
        // 重播）时，判卡死的延迟重连到期不再顶掉它，新播放自有看门狗盯着。
        _ = ReconnectAfterDelayAsync(ch, stuckForce, _playSeq);
        return ReconnectOutcome.Queued;
    }

    /// <summary>触顶降频期判定（v1.4.31，纯逻辑，自测覆盖）：计数已超限且仍在
    /// 触顶后的 5 分钟降频期内，不再重试。过了降频期则由 60 秒冷却规则清零计数再试。</summary>
    internal static bool InReconnectBackoff(int count, DateTime cappedUntilUtc, DateTime now)
        => count > 5 && now < cappedUntilUtc;

    /// <summary>触顶 ERROR 是否该记（v1.4.31，纯逻辑，自测覆盖）：换了频道、或同频道
    /// 上次记已超过 10 分钟才记；看门狗每 8 秒调一次，旧逻辑每次都记一条 ERROR。</summary>
    internal static bool ReconnectLimitLogDue(string? loggedUrl, DateTime loggedUtc, string url, DateTime now)
        => StreamRecovery.CappedLogDue(loggedUrl, loggedUtc, url, now);

    /// <summary>延迟重连：按退避表等（4/8/15/30/60 秒）再重播同一直播频道。
    /// HLS 清单 3 秒一刷，首等 4 秒足够轮换掉刚失败的分片；连续失败越等越久，
    /// 不撞同一批坏分片。等待期间用户换台或已恢复播放则取消本次重连。</summary>
    private async Task ReconnectAfterDelayAsync(ChannelItem ch, bool stuckForce = false, int queuedPlaySeq = -1)
    {
        await Task.Delay(TimeSpan.FromSeconds(
            StreamRecovery.ReconnectDelaySeconds(_autoReconnectCount)));
        _reconnectPending = false;
        if (_closing || _isPaused || _pipEffectActive) return;
        if (_current?.Url != ch.Url) return;          // 用户已换台
        if (stuckForce)
        {
            // v1.4.67：看门狗判卡死排的重连——冻住时 IsPlaying 本来就可能为 true、
            // 状态本来就在 Buffering/Opening，旧的两条取消条件会把修复抵消。
            // 只在真恢复时取消：后台读缓存新鲜且状态回到 Playing（读缓存不碰
            // 原生播放器，读阻塞时 UI 线程查 IsPlaying 反而会冻界面）。
            // 等待期间已有新播放（代号变了）也取消，不顶掉它。
            if (queuedPlaySeq >= 0 && _playSeq != queuedPlaySeq) return;
            var cacheFresh = _cachedPlayerReadAt != DateTime.MinValue
                && !StreamRecovery.IsPlayerReadStale(_cachedPlayerReadAt, DateTime.UtcNow);
            if (StreamRecovery.WatchdogReconnectRecovered(
                    cacheFresh, _cachedPlayerState == VLCState.Playing)) return;
        }
        else
        {
            // v1.4.70：已恢复判定读后台缓存不碰原生播放器（流卡住时 UI 线程
            // 查 IsPlaying 会阻塞冻界面，v1.4.37 转储同款；小窗/独立窗口
            // v1.4.68 已改，主窗口这三处漏了）。真恢复口径：缓存新鲜+Playing。
            if (StreamRecovery.WatchdogReconnectRecovered(
                    _cachedPlayerReadAt != DateTime.MinValue
                        && !StreamRecovery.IsPlayerReadStale(_cachedPlayerReadAt, DateTime.UtcNow),
                    _cachedPlayerState == VLCState.Playing)) return;
            // v1.4.65：另一条路径（错误退避）已先重播、正 Opening/Buffering 时别再顶掉它
            // （缓冲中 IsPlaying 为 false，只查 IsPlaying 拦不住）。读后台缓存不碰原生播放器。
            if (_cachedPlayerState is VLCState.Opening or VLCState.Buffering) return;
        }
        PlayState.Text = "直播中断，自动重连…";
        await PlayAsync(ch, true);
    }

    /// <summary>硬件解码自动回退：连续失败且当前用硬件解码时，
    //  很可能是硬解播不了这路流（实测：同一央视直播源，软解可连播 30 秒无中断，
    //  硬解 --avcodec-hw=any 下播几秒就断、无限重连）。切为软件解码并重启应用，
    //  重启后引擎按新设置创建，即可正常播放。每会话只触发一次。</summary>
    private bool TryHardwareDecodeFallback()
    {
        if (_closing || _hwFallbackDone) return false;
        if (!_config.HardwareDecode) return false;   // 已是软解：不是硬解问题，不回退
        _hwFallbackDone = true;
        _config.HardwareDecode = false;
        _config.Save();
        AppLog.Error("hardware decode failed repeatedly, switched to software decode and restarting");
        PlayState.Text = "硬件解码失败，已切换为软件解码，正在重启…";
        MessageBox.Show(this,
            "硬件解码播放失败，已自动切换为软件解码。\n点击确定重启应用，重启后即可正常播放。",
            "已切换为软件解码", MessageBoxButton.OK, MessageBoxImage.Information);
        var restarted = false;
        try
        {
            var exe = Environment.ProcessPath
                ?? Process.GetCurrentProcess().MainModule?.FileName;
            if (!string.IsNullOrEmpty(exe))
            {
                Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true });
                restarted = true;
            }
        }
        catch (Exception ex) { AppLog.Error($"restart after hw fallback failed: {ex.Message}"); }
        if (restarted)
        {
            _closeSource = CloseSource.HardwareDecodeFallback;
            Application.Current.Shutdown();
        }
        else
        {
            // 重启失败时不退出：留住窗口，让用户手动重启应用即可生效。
            PlayState.Text = "硬件解码失败，已切换为软件解码，请手动重启应用";
            AppLog.Error("restart after hw fallback failed, please restart manually");
        }
        return true;
    }

    /// <summary>播放出错处理：优先切同频道备用线路；无备用先重连同一频道（3 次），再失败才跳下一个频道</summary>
    private void HandlePlayError()
    {
        if (_closing || _current is not { } ch) return;
        // 同一次失败去重：800ms 内同一 URL 的重复 EncounteredError 直接丢弃。
        var now = DateTime.UtcNow;
        if (_lastPlayErrorUrl == ch.Url && (now - _lastPlayErrorUtc).TotalMilliseconds < 800) return;
        // v1.4.66：同台已有退避重连在排队时，后续错误事件是同一次失败链的余波，
        // 不再重复计数——旧逻辑只有 800ms 去重，退避 4–15 秒内错误连发会把
        // _failCount 灌过阈值、误触发跳台/停手。换台后的新台错误不受旧排队影响。
        if (_errorRetryPending && _errorRetryUrl == ch.Url) return;
        _lastPlayErrorUtc = now;
        _lastPlayErrorUrl = ch.Url;
        _recentFailedUrls.Add(ch.Url);
        ++_failCount;
        NoteFastFail(ch);

        var backup = FindBackupChannel(ch);
        var hasBackup = backup is not null && !_recentFailedUrls.Contains(backup.Url);
        switch (DecideRecovery(_failCount, hasBackup))
        {
            case RecoveryAction.Stop:
                if (TryHardwareDecodeFallback()) return;
                PlayState.Text = StreamRecovery.CannotPlayText;
                AppLog.Error($"auto-skip stopped after limit: [{ch.Name}]");
                return;
            case RecoveryAction.UseBackup:
                PlayState.Text = "线路失败，切备用…";
                AppLog.Info($"switch to backup [{backup!.Name}]");
                _ = PlayAsync(backup);
                return;
            case RecoveryAction.RetrySame:
                // v1.4.36：另一条重连路径也得服从上限——EndReached 那边已触顶时这里不再重连，
                // 否则两条路径各算各的账，5 次上限形同虚设（22:39 事故的第二条路）。
                if (InReconnectBackoff(_autoReconnectCount, _autoReconnectCappedUntilUtc, DateTime.UtcNow))
                {
                    PlayState.Text = StreamRecovery.CannotPlayText;
                    // v1.4.46：触顶 ERROR 同频道 10 分钟只记一次——旧逻辑每次错误事件都记一条
                    // （只有 800ms 去重），降频期内错误事件稍密就刷屏。
                    if (ReconnectLimitLogDue(_errorCappedLoggedUrl, _errorCappedLoggedUtc, ch.Url, DateTime.UtcNow))
                    {
                        AppLog.Error($"channel error, reconnect refused (capped): [{ch.Name}]");
                        _errorCappedLoggedUrl = ch.Url;
                        _errorCappedLoggedUtc = DateTime.UtcNow;
                    }
                    return;
                }
                // v1.4.16：无备用时先重连同一频道——直播闪断常见，直接跳台是错误体验；
                // 3 次还不行再跳台（SkipNext）。Playing 事件会清零 _failCount，长期播得住的台不会累积到跳台。
                if (_errorRetryPending && _errorRetryUrl == ch.Url) return; // v1.4.65/66：同台已有一次退避重连在排，不重复排
                PlayState.Text = "播放出错，自动重连…";
                AppLog.Error($"channel error, reconnect same: [{ch.Name}] {AppConfig.RedactUrlForLog(ch.Url)}");
                // v1.4.63：错误重连也走退避（旧逻辑立即重播，清单未轮换、撞同一批坏分片）。
                _errorRetryPending = true;
                _errorRetryUrl = ch.Url;
                _ = RetryAfterDelayAsync(ch, StreamRecovery.ReconnectDelaySeconds(_failCount));
                return;
            default: // SkipNext
                PlayState.Text = "播放出错，自动跳台…";
                AppLog.Error($"channel error, auto-skip: [{ch.Name}] {AppConfig.RedactUrlForLog(ch.Url)}");
                _ = AutoSkipAsync(ch);
                return;
        }
    }

    private async Task AutoSkipAsync(ChannelItem failed)
    {
        await Task.Delay(1200);                     // 留缓冲，避免瞬间跳走
        if (_closing) return;                      // 窗口已关闭：不再操作 UI
        if (_current?.Url != failed.Url) return;    // 用户已手动换台
        // v1.4.70：事件竞态已恢复判定读缓存（UI 线程不碰原生播放器，见上）。
        if (StreamRecovery.WatchdogReconnectRecovered(
                _cachedPlayerReadAt != DateTime.MinValue
                    && !StreamRecovery.IsPlayerReadStale(_cachedPlayerReadAt, DateTime.UtcNow),
                _cachedPlayerState == VLCState.Playing)) return;
        // 另一条路径已重播、正 Opening/Buffering 时也不跳台，别顶掉正在缓冲的恢复。
        if (_cachedPlayerState is VLCState.Opening or VLCState.Buffering) return;
        // 网盘文件不在列表里：失败后跳到列表下一台是错的（用户看的不是列表频道），
        // 只留失败文案等用户手动处理，不自动跳台。
        if (!_all.Any(c => c.Url == failed.Url))
        {
            PlayState.Text = "播放失败";
            AppLog.Error($"auto-skip skipped (not in list): [{failed.Name}]");
            return;
        }
        MoveChannel(1);
    }

    /// <summary>错误路径退避重连（v1.4.63）：等退避秒数后重播同台；
    /// 等待期间换台/暂停/已恢复播放则取消。</summary>
    private async Task RetryAfterDelayAsync(ChannelItem ch, int delaySeconds)
    {
        await Task.Delay(TimeSpan.FromSeconds(delaySeconds));
        // v1.4.66：只清自己的排队标志——等待期间换台且新台已排了自己的退避重连时，
        // 旧任务到期不能把新台的标志清掉（否则新台错误连发又能重复排队）。
        if (_errorRetryUrl == ch.Url) { _errorRetryPending = false; _errorRetryUrl = null; }
        if (_closing || _isPaused || _pipEffectActive) return;
        if (_current?.Url != ch.Url) return;
        // v1.4.70：已恢复判定读缓存（UI 线程不碰原生播放器，见 ReconnectAfterDelayAsync）。
        if (StreamRecovery.WatchdogReconnectRecovered(
                _cachedPlayerReadAt != DateTime.MinValue
                    && !StreamRecovery.IsPlayerReadStale(_cachedPlayerReadAt, DateTime.UtcNow),
                _cachedPlayerState == VLCState.Playing)) return;
        // v1.4.65：等待期间另一条路径已重播、正 Opening/Buffering 就取消本次，
        // 别顶掉正在缓冲的 Media（缓冲中 IsPlaying 为 false）。
        if (_cachedPlayerState is VLCState.Opening or VLCState.Buffering) return;
        await PlayAsync(ch, true);
    }

    /// <summary>按频道名配对备用线路（去掉常见备用标记后名称相同的另一条 URL）</summary>
    private ChannelItem? FindBackupChannel(ChannelItem failed)
    {
        // P3：查 AdoptChannels 预建的表；同名多条时取第一条非自身的，与原 FirstOrDefault 语义一致。
        if (!_backupByName.TryGetValue(NormalizeName(failed.Name), out var bucket)) return null;
        return bucket.FirstOrDefault(c => c.Url != failed.Url);
    }

    private static string NormalizeName(string name) => name
        .Replace("(SCF备用)", "", StringComparison.OrdinalIgnoreCase)
        .Replace("(备用)", "", StringComparison.OrdinalIgnoreCase)
        .Replace("-备用", "", StringComparison.OrdinalIgnoreCase)
        .Trim();

    /// <summary>全屏时临时显示状态栏/控制浮层（3 秒后自动隐藏）</summary>
    private void ShowOsd()
    {
        if (!_fullscreen) return;
        StatusBar.Visibility = Visibility.Visible;
        ShowFullscreenOverlay();
        _osdTimer.Stop();
        _osdTimer.Start();
    }

    /// <summary>直播停滞看门狗：每 4 秒检查播放位置，IsPlaying 但连续 2 次（8 秒）不前进则自动重连（上限 3 次）；
    /// v1.4.16 增加意外停播分支：播完/停在 Stopped/Error 态也不再是死角，直播流自动重连。</summary>
    private void OnStallWatchTick(object? sender, EventArgs e)
    {
        if (_closing) return;
        if (_player is null) return;
        // v1.4.37：UI 线程不再读播放器——get_time/is_playing/get_state 都是原生调用，
        // 流卡住时会在 UI 线程上阻塞（转储证实）。只读后台进度缓存。
        if (_cachedPlayerReadAt == DateTime.MinValue) return; // 后台还没读到过，等一轮
        var nowUtc = DateTime.UtcNow;
        // v1.4.67 缓存读阻塞：进度每 500ms 读一次，缓存 12 秒没更新说明后台原生读
        // 本身卡住了，缓存里的状态/位置全是旧的——旧注释说超 8 秒算停滞、代码却
        // 没查缓存年龄，看门狗拿旧状态判断，画面冻住永不恢复。直播未暂停/非小窗
        // 效果/没在拖进度条时直接判播放器卡死重连（重连上限与触顶降频照常管住）。
        if (_current != null && !_isPaused && !_pipEffectActive && !_seekDragging
            && IsLiveStream(_current.Url)
            && StreamRecovery.IsPlayerReadStale(_cachedPlayerReadAt, nowUtc))
        {
            switch (TryAutoReconnect(_current, stuckForce: true))
            {
                case ReconnectOutcome.Queued:
                    PlayState.Text = "直播停滞，自动重连…";
                    AppLog.Info($"player read stale {(nowUtc - _cachedPlayerReadAt).TotalSeconds:F0}s, reconnect: [{_current.Name}]");
                    break;
                case ReconnectOutcome.AlreadyPending:
                    PlayState.Text = "直播停滞，自动重连…";
                    break;
                case ReconnectOutcome.Capped:
                    PlayState.Text = StreamRecovery.CannotPlayText;
                    break;
            }
            return;
        }
        var isPlaying = _cachedIsPlaying;
        var state = _cachedPlayerState;
        // v1.4.63 缓冲超时：停在 Buffering/Opening 约 20 秒（5 tick）判卡死重连。
        // v1.4.67：不再以 !IsPlaying 为前提——libvlc 重缓冲/重连时 IsPlaying 可能
        // 为 true，旧前提让这一分支永不触发（CCTV财经冻住+「连接中…」事故）。
        // 暂停/小窗效果仍排除；位置还在前进的 tick 不计数（状态停在 Buffering
        // 但画面在出的流不误杀），位置冻结/Time 恒 0 才计数。
        if (StreamRecovery.ShouldCountBuffering(_current != null, _isPaused, _pipEffectActive,
                _current != null && IsLiveStream(_current.Url),
                state == VLCState.Buffering || state == VLCState.Opening))
        {
            _stopTicks = 0; // v1.4.71：缓冲中（含位置前进）不是停播，停播 2 tick 防抖重新计（独立窗口同款；旧逻辑旧计数残留，下一个停播 tick 就误触发重连）
            var bt = _cachedPlayerTime;
            if (!StreamRecovery.BufferingTickCounts(bt, _lastMediaTime))
            {
                _bufferingTicks = 0;      // 位置在前进，画面在出
                _lastMediaTime = bt;
                ResetFailureChainIfStable();
                return;
            }
            _lastMediaTime = bt;
            if (StreamRecovery.IsBufferingStuck(++_bufferingTicks))
            {
                _bufferingTicks = 0;
                switch (TryAutoReconnect(_current!, stuckForce: true))
                {
                    case ReconnectOutcome.Queued:
                        PlayState.Text = "缓冲超时，自动重连…";
                        AppLog.Info($"buffering stuck, reconnect: [{_current!.Name}]");
                        break;
                    case ReconnectOutcome.AlreadyPending:
                        PlayState.Text = "缓冲超时，自动重连…";
                        break;
                    case ReconnectOutcome.Capped:
                        PlayState.Text = StreamRecovery.CannotPlayText;
                        break;
                }
            }
            return;
        }
        _bufferingTicks = 0;
        // v1.4.16 意外停播：播放器停在 Stopped/Ended/Error 态、当前频道是直播流、不是暂停/
        // 小窗效果 → 自动重连。原来 !IsPlaying 就直接 return，播完/停住只能手动重进。
        // 连续 2 次（8 秒）仍停才动手，避开启动/切台/停止的瞬间状态；小窗效果时主播放器
        // 是故意停着的，必须排除（_pipEffectActive）。
        if (_current != null && !_isPaused && !_pipEffectActive
            && StreamRecovery.IsStopLikeState(isPlaying,
                state is VLCState.Stopped or VLCState.Ended or VLCState.Error,
                state == VLCState.Playing,
                state == VLCState.NothingSpecial,
                state == VLCState.Paused)
            && IsLiveStream(_current.Url))
        {
            _stallTicks = 0; _lastMediaTime = -1;
            if (++_stopTicks >= 2)
            {
                _stopTicks = 0;
                // v1.4.36：只有真正排上重连才显示“直播中断，自动重连…”；触顶/降频期排不上时
                // 显示“无法播放”，不要让状态栏一直撒谎（22:39 事故：触顶后仍每 8 秒刷一次重连中）。
                // v1.4.46：按重连结果分开写——已排队才记 reconnect（排队时已记过的不重复记），
                // 已跳台/已切软解不再误记“重连同台”，触顶日志走专用去重（同频道 10 分钟一条），
                // 不再靠状态栏文字去重（状态栏被别的路径改写就会每 8 秒刷一条）。
                switch (TryAutoReconnect(_current))
                {
                    case ReconnectOutcome.Queued:
                        PlayState.Text = "直播中断，自动重连…";
                        AppLog.Info($"unexpected stop detected, reconnect: [{_current.Name}]");
                        break;
                    case ReconnectOutcome.AlreadyPending:
                        PlayState.Text = "直播中断，自动重连…";
                        break;
                    case ReconnectOutcome.Capped:
                        PlayState.Text = StreamRecovery.CannotPlayText;
                        if (ReconnectLimitLogDue(_stopCappedLoggedUrl, _stopCappedLoggedUtc, _current.Url, DateTime.UtcNow))
                        {
                            AppLog.Info($"unexpected stop detected, reconnect skipped (capped): [{_current.Name}]");
                            _stopCappedLoggedUrl = _current.Url;
                            _stopCappedLoggedUtc = DateTime.UtcNow;
                        }
                        break;
                    // AutoSkipped / HardwareFallback / Refused：各自已处理，不再写日志与状态。
                }
            }
            return;
        }
        _stopTicks = 0;
        if (!isPlaying) { _stallTicks = 0; _lastMediaTime = -1; return; } // 未播/暂停不监控
        var t = _cachedPlayerTime;
        if (t <= 0)
        {
            // 部分流 Time 恒 0，位置停滞没法监控。v1.4.67：改看缓冲百分比——
            // 百分比停在 <100 且 20 秒没变化判卡死重连（状态在 Buffering/Opening
            // 的已由上面的缓冲超时分支管住，这里管状态看似 Playing、百分比却
            // 冻住的）；正常播放的 Time 恒 0 流百分比到 100，不误杀。播稳清零
            // 照走（v1.4.66），但百分比停在 <100 时不算播稳、不清失败链。
            _stallTicks = 0; _lastMediaTime = -1;
            if (_current != null && !_isPaused && !_pipEffectActive
                && IsLiveStream(_current.Url)
                && StreamRecovery.IsZeroTimeBufferStalled(t, _lastBufferPercent,
                    _lastBufferPercentChangedAtUtc, nowUtc))
            {
                switch (TryAutoReconnect(_current, stuckForce: true))
                {
                    case ReconnectOutcome.Queued:
                        PlayState.Text = "直播停滞，自动重连…";
                        AppLog.Info($"zero-time buffer stalled at {_lastBufferPercent:F0}%, reconnect: [{_current.Name}]");
                        break;
                    case ReconnectOutcome.AlreadyPending:
                        PlayState.Text = "直播停滞，自动重连…";
                        break;
                    case ReconnectOutcome.Capped:
                        PlayState.Text = StreamRecovery.CannotPlayText;
                        break;
                }
                return;
            }
            if (StreamRecovery.CanResetStableChainZeroTime(_lastBufferPercent))
                ResetFailureChainIfStable();
            return;
        }

        if (t == _lastMediaTime)
        {
            // v1.4.71：位置停滞重播只对直播（见 StreamRecovery.ShouldCountPositionStall）；
            // 非直播冻结不清失败链也不重播，等它自己恢复。
            if (!StreamRecovery.ShouldCountPositionStall(_current != null && IsLiveStream(_current.Url)))
            {
                _stallTicks = 0;
            }
            else if (++_stallTicks >= 2)
            {
                _stallTicks = 0;
                if (_current is null) return;
                _lastStallAt = DateTime.Now;
                // v1.4.63：停滞前 3 次照常重连，之后降频每 60 秒再试，不再永久停手。
                if (StreamRecovery.StallRetryDue(_stallRetryCount, _lastStallRetryAt, DateTime.Now))
                {
                    // v1.4.36：停滞重连也服从触顶降频——触顶期不再重播，免得第三条路绕过上限。
                    if (InReconnectBackoff(_autoReconnectCount, _autoReconnectCappedUntilUtc, DateTime.UtcNow))
                    {
                        if (PlayState.Text != StreamRecovery.CannotPlayText) PlayState.Text = StreamRecovery.CannotPlayText;
                    }
                    else
                    {
                        _stallRetryCount++;
                        _lastStallRetryAt = DateTime.Now;
                        PlayState.Text = "直播停滞，自动重连…";
                        AppLog.Info($"stall detected, reconnect #{_stallRetryCount}: [{_current.Name}]");
                        _ = PlayAsync(_current, true);
                    }
                }
                else
                {
                    if (PlayState.Text != "直播停滞")   // 降频等待状态只提示一次
                    {
                        PlayState.Text = "直播停滞";
                        AppLog.Error($"stall persists, slow retry every 60s: [{_current.Name}]");
                    }
                }
            }
        }
        else
        {
            _stallTicks = 0;          // 播放正常前进
            ResetFailureChainIfStable();
        }
        _lastMediaTime = t;
    }

    /// <summary>播稳清零失败链（v1.4.66 从看门狗位置前进分支抽出，Time 恒 0 分支共用）：
    /// 持续播满 10 秒才算真正播起来——硬解失败时 Playing 闪一下就断，不立即清零，
    /// 避免重连上限被绕过、无限循环。停滞 1 分钟后仍在播，看门狗计数一并清零。</summary>
    private void ResetFailureChainIfStable()
    {
        if (StreamRecovery.IsStablePlayDuration(_lastPlayingAt, DateTime.UtcNow))
        {
            _failCount = 0;
            _autoReconnectCount = 0;
            _recentFailedUrls.Clear();
            _lastPlayingAt = DateTime.MinValue;
            _fastFailStreak = 0;   // v1.4.36：播稳 10 秒算真正播起来，秒断链与跳台计数清零
            _fastFailUrl = null;
            _fastFailProbed = false;
            _autoSkipCount = 0;
        }
        if (_stallRetryCount > 0 && (DateTime.Now - _lastStallAt).TotalMinutes > 1)
            _stallRetryCount = 0;
    }

    private void Window_Closing(object sender, CancelEventArgs e)
    {
        App.IsShuttingDown = true;          // v1.4.15 迭代 2：退出期间全局异常不再弹窗挡关闭
        _closing = true;                    // 挂起回调（自动跳台/防抖/看门狗）不再操作 UI
        UninstallMouseHook();               // 先卸底层鼠标钩子，关闭过程不再收鼠标消息
        SaveWindowPlacement();              // V1.4：记忆窗口位置/尺寸
        // v1.4.15 1-2：删掉 _playGate.Wait(2s)——PlayAsync 的释放续体需回 UI 线程执行，
        // Window_Closing 正阻塞 UI 线程等这把锁，换台进行中关 App 必冻满 2 秒才超时；
        // _closing 守卫已能拦住关闭后的后续 UI 操作（PlayAsync 释放锁后有 if (_closing) return），
        // 等待本身没有任何保护作用。
        _netCts.Cancel();                  // 取消挂起的网络拉取（播放列表/EPG/Xtream）
        _stallWatch.Stop();
        _progressTimer.Stop();              // L1：此前漏停，关闭后仍每 500ms 读已释放播放器的 Length/Time
        _reattachCheckTimer.Stop();         // 崩溃修复：此前漏停，关闭后仍会触发重播
        _switchDebounce.Stop();
        // 直播实时字幕：先停流水线与音频播出，再释放播放器——回调线程不再往已停的服务里送样本。
        _subtitleService?.Stop();
        _subtitleService?.Dispose();
        _subtitleService = null;
        _osdTimer.Stop();
        _fsHideTimer.Stop();
        _searchDebounce.Stop();
        _saveDebounce.Stop();
        _digitTimer.Stop();
        _osdHideTimer.Stop();
        _epgRefreshTimer.Stop();
        // 取消订阅静态事件，避免窗口对象被静态引用导致无法回收（内存泄漏）
        ComponentDispatcher.ThreadFilterMessage -= OnThreadFilterMessage;
        Activated -= OnWindowActivated;

        // 先关闭所有独立频道窗口：它们在自己的 Window_Closing 里后台释放播放器；
        // 主窗口不再释放 LibVLC 引擎（随进程退出回收），不存在“先释引擎后关子窗口崩溃”的问题。
        foreach (var win in _channelWindows.ToList())
        {
            try { win.Close(); } catch { }
        }
        _channelWindows.Clear();

        // 关闭独立悬浮小窗（同款：自己后台释放播放器）
        if (_pipWindow != null)
        {
            try { _pipWindow.Close(); } catch { }
            _pipWindow = null;
        }

        // v1.4.15 1-1：主播放器释放放后台——Stop → Dispose Media → Dispose Player
        // 全部在后台做，UI 线程绝不碰播放器释放；拆面（VideoView.MediaPlayer = null）
        // 不再先在 UI 线程做：断面与后台 Stop 并发触同一个 native 播放器，
        // 11-12 两次关小窗崩在 Stop 即这一竞态，改成 Stop 完成后再回 UI 线程断面
        // （见 StartMainTeardown）；窗口正在关闭，断面晚一点不影响显示。
        // Window_Closed 里同步 Dispose 会等卡住的直播流拆掉（和 v1.4.12/1.4.13 关小窗
        // 卡死同一根因），进程退出时后台释放不用等，系统回收。
        StartMainTeardown();

        // v1.4.15 迭代 3：退出时的最后一次保存仍同步（关掉进程前把本次改动落盘），
        // 但读盘失败待确认时跳过——Save 会弹确认框挡住退出，且用默认配置覆盖好文件
        // 正是待确认要防的事；跳过本次保存，配置以本次会话前的落盘为准。
        if (!AppConfig.ReadFailurePending) _config.Save();
        AppLog.Info($"exit (close source: {_closeSource})");
        try { _closeSourceHook?.RemoveHook(MainWndProc); } catch { }
    }

    /// <summary>
    /// 后台释放主播放器：Stop → Dispose Media → Dispose Player 全部在后台线程做，
    /// UI 线程绝不碰播放器释放（v1.4.15 1-1）。与后台 Stop（停止/切源/小窗效果）
    /// 用同一把 _mainPlayerLock 串行化，避免 Stop 与 Dispose 在同一个 native 播放器上竞态。
    /// LibVLC 不在这里释放：子窗口播放器共享同一引擎，进程退出时由系统回收；
    /// 在后台释放引擎可能与子窗口的释放竞态导致退出崩溃。
    /// </summary>
    private void StartMainTeardown()
    {
        if (_mainTeardownStarted) return;  // 只启动一次
        _mainTeardownStarted = true;
        var playerToStop = _player;
        if (playerToStop is null) return;
        Media? mediaToDispose;
        lock (_mediaLock) { mediaToDispose = _currentMedia; }
        _ = Task.Run(() =>
        {
            try
            {
                lock (_mainPlayerLock)
                {
                    try { playerToStop.Stop(); } catch { }
                    try { mediaToDispose?.Dispose(); } catch { }
                    try { playerToStop.Dispose(); } catch { }
                }
                // Stop 完成后再回 UI 线程断开视频面：断面与 Stop 不再并发触同一个 native 播放器。
                try
                {
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        try { VideoView.MediaPlayer = null; } catch { }
                    }));
                }
                catch { }
                AppLog.Info("main player released on background thread");
            }
            catch (Exception ex) { AppLog.Error($"main player release failed: {ex.Message}"); }
        });
    }

    private void Window_Closed(object sender, EventArgs e)
    {
        // 主播放器释放已交给后台 StartMainTeardown：UI 线程在这里 Dispose 会阻塞
        // （等卡住的流拆掉），就是 v1.4.12/1.4.13 关小窗卡死的同款根因；
        // LibVLC 随进程退出由系统回收，不再同步释放。
        _http.Dispose();
        // L10：释放其余可释放资源（_netCts 已在 Window_Closing 中 Cancel，此处释放安全；
        // 信号量释放会使仍在等待的调用以 ObjectDisposedException 醒来，各调用方已按关闭处理）。
        try { _netCts.Dispose(); } catch { }
        try { _engineGate.Dispose(); } catch { }
        try { _loadGate.Dispose(); } catch { }
        try { _playGate.Dispose(); } catch { }
    }
}
