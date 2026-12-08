using System.Diagnostics;
using System.Threading.Channels;

namespace TiviMateWin.Services;

/// <summary>一条实时字幕：英文原文 + 中文译文（翻译失败时中文即英文原文）。</summary>
public sealed record LiveSubtitleLine(string English, string Chinese, DateTimeOffset At);

/// <summary>
/// 直播实时字幕两级流水线：听写与翻译并行——听写下一窗的同时翻译上一窗。
/// 串行管线每窗耗时 = 听写 + 翻译（1.5 秒窗约 2–3 秒 &gt; 窗长，个别窗会掉队丢弃、
/// 追新不追旧）；两级流水线吞吐由最慢的一级决定（窗长 / max(听写, 翻译)），端到端延迟 =
/// 两级流水线吞吐由最慢的一级决定（窗长 / max(听写, 翻译)），端到端延迟 =
/// 窗（等窗满）+ 听写 + 翻译（不含排队等待）。两级之间用有界队列交接，
/// 满时丢最旧（直播追新不追旧，宁可丢窗也不积压出越来越慢的字幕）；
/// 每级串行、FIFO，字幕顺序天然保持。
/// 任何一步失败只记日志、当窗跳过，永不挡播放；翻译失败只跳过该行（显示英文原文），
/// 不停字幕（v1.4.33 重构：本地翻译熔断已随本地大模型一起删掉）。
/// </summary>
public sealed class LiveSubtitlePipeline : IDisposable
{
    // 两级队列各最多攒 2 窗：再多就是陈旧音频，丢了比晚显示强。
    private const int QueueCapacity = 2;

    private readonly Func<short[], CancellationToken, Task<string?>> _transcribe;
    private readonly Func<string, CancellationToken, Task<string?>> _translate;
    private readonly Func<short[], bool> _isSilent;

    private readonly Channel<TranscribeItem> _transcribeChannel;
    private readonly Channel<TranslateItem> _translateChannel;

    // v1.4.38：Dispose 等两级循环退出的上限。循环里在途的听写/翻译都联动了本 CTS
    //（听写 6 秒超时、翻译 8 秒超时都 link 了它），取消后正常毫秒级退出；
    // 5 秒只是原生/网络调用卡住时的上限，不无限等 UI 线程。
    private const int DisposeJoinTimeoutMs = 5000;

    private CancellationTokenSource? _cts;
    private Task? _transcribeTask;
    private Task? _translateTask;
    private long _seq;
    private long _received;
    private long _dropped;
    private long _transcribed;
    private long _translated;
    private bool _disposed;

    /// <summary>新字幕就绪（后台线程触发，调用方自行切回 UI 线程）。</summary>
    public event Action<LiveSubtitleLine>? SubtitleReady;

    /// <summary>已入队的窗口数（含被丢弃的）。</summary>
    public long WindowsReceived => Interlocked.Read(ref _received);

    /// <summary>队列满时丢掉的窗口数（听写级 + 翻译级合计）。</summary>
    public long WindowsDropped => Interlocked.Read(ref _dropped);

    /// <summary>听写出英文的窗口数。</summary>
    public long WindowsTranscribed => Interlocked.Read(ref _transcribed);

    /// <summary>发出字幕的窗口数。</summary>
    public long WindowsTranslated => Interlocked.Read(ref _translated);

    /// <summary>最近一窗听写耗时（毫秒）。</summary>
    public long LastTranscribeMs { get; private set; }

    /// <summary>最近一窗翻译耗时（毫秒）。</summary>
    public long LastTranslateMs { get; private set; }

    /// <summary>最近一窗端到端延迟（毫秒：窗口入队 → 字幕发出，含两级处理与排队）。</summary>
    public long LastEndToEndMs { get; private set; }

    public LiveSubtitlePipeline(
        Func<short[], CancellationToken, Task<string?>> transcribe,
        Func<string, CancellationToken, Task<string?>> translate,
        Func<short[], bool>? isSilent = null)
    {
        _transcribe = transcribe;
        _translate = translate;
        _isSilent = isSilent ?? (w => LiveSubtitleChunker.IsSilent(w));
        _transcribeChannel = Channel.CreateBounded<TranscribeItem>(new BoundedChannelOptions(QueueCapacity)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = true,
        });
        _translateChannel = Channel.CreateBounded<TranslateItem>(new BoundedChannelOptions(QueueCapacity)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = true,
        });
    }

    /// <summary>启动两级处理任务（幂等）；停止用 <see cref="Stop"/>。
    /// 注意：这里直接调用循环方法、不用 Task.Run——async 方法会同步执行到第一个
    /// 未完成的 await（空队列上的 channel 读取），所以 Start() 返回时两级循环已
    /// 经挂在队列上等数据；刚启动就入队也不会丢窗。Task.Run 则是排队调度，负载大
    /// 时循环还没跑起来、容量 2 的 DropOldest 队列已满，第 1 窗会被丢掉
    /// （CI tag 构建 44444026283 与 44847217845 都是这么挂的：期望 3 条实得 2 条）。</summary>
    public void Start()
    {
        if (_disposed || _cts is not null) return;
        _cts = new CancellationTokenSource();
        _transcribeTask = TranscribeLoopAsync(_cts.Token);
        _translateTask = TranslateLoopAsync(_cts.Token);
    }

    /// <summary>停掉两级处理任务（幂等）；已在队列里的窗直接丢弃，不再出字幕。</summary>
    public void Stop()
    {
        try { _cts?.Cancel(); } catch { }
    }

    /// <summary>送入一窗 16kHz 单声道音频；队列满时丢最旧的窗（记入 WindowsDropped）。</summary>
    public void EnqueueWindow(short[] window)
    {
        if (_disposed) return;
        Interlocked.Increment(ref _received);
        if (_transcribeChannel.Reader.Count >= QueueCapacity)
            Interlocked.Increment(ref _dropped);
        _transcribeChannel.Writer.TryWrite(new TranscribeItem(
            Interlocked.Increment(ref _seq), window, DateTimeOffset.UtcNow));
    }

    private async Task TranscribeLoopAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var item in _transcribeChannel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                if (ct.IsCancellationRequested) return;
                try
                {
                    await TranscribeItemAsync(item, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // 停止：正常退出。
                    return;
                }
                catch (Exception ex)
                {
                    // v1.4.58：单窗失败只记日志、当窗跳过，不杀整级循环——旧逻辑里
                    // 外层 try 包住整个 foreach，任一窗抛错（如订阅方回调异常）
                    // 都会让听写级永久停摆，后面的窗再也出不了字幕，与“当窗跳过”
                    // 的约定不符。
                    AppLog.Error($"live subtitle transcribe stage item failed, window skipped: {ex.Message}");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 正常停止
        }
        catch (Exception ex)
        {
            AppLog.Error($"live subtitle transcribe stage failed: {ex.Message}");
        }
    }

    /// <summary>听写一级的一窗（TranscribeLoopAsync 内联出来，便于单窗失败隔离）：
    /// 静音窗跳过；听写出英文后送翻译级（停了就不送）。</summary>
    private async Task TranscribeItemAsync(TranscribeItem item, CancellationToken ct)
    {
        if (_isSilent(item.Window)) return;
        var sw = Stopwatch.StartNew();
        var english = await _transcribe(item.Window, ct).ConfigureAwait(false);
        sw.Stop();
        LastTranscribeMs = sw.ElapsedMilliseconds;
        if (string.IsNullOrWhiteSpace(english)) return;
        // 整窗只是非语音标记（如 "(upbeat music)"）：不显示、不翻译。
        if (LiveSubtitleChunker.IsNonSpeechMarker(english)) return;
        Interlocked.Increment(ref _transcribed);
        // v1.4.38：停了就不往翻译级送——否则 Stop 后在途的窗还会继续翻译、
        // 在 Dispose 之后才发出字幕。
        if (ct.IsCancellationRequested) return;
        if (_translateChannel.Reader.Count >= QueueCapacity)
            Interlocked.Increment(ref _dropped);
        _translateChannel.Writer.TryWrite(new TranslateItem(
            item.Seq, english, item.EnqueuedAt, sw.ElapsedMilliseconds));
    }

    private async Task TranslateLoopAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var item in _translateChannel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                if (ct.IsCancellationRequested) return;
                try
                {
                    await TranslateItemAsync(item, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // 停止：正常退出。
                    return;
                }
                catch (Exception ex)
                {
                    // v1.4.58：与听写级同理——单窗失败（翻译抛错、订阅方回调抛错）
                    // 只记日志、当窗跳过，不杀翻译级循环。
                    AppLog.Error($"live subtitle translate stage item failed, window skipped: {ex.Message}");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 正常停止
        }
        catch (Exception ex)
        {
            AppLog.Error($"live subtitle translate stage failed: {ex.Message}");
        }
    }

    /// <summary>翻译一级的一窗（TranslateLoopAsync 内联出来，便于单窗失败隔离）：
    /// 翻译后出字幕（停了就不出，免得关字幕后还飘字）。</summary>
    private async Task TranslateItemAsync(TranslateItem item, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var chinese = await _translate(item.English, ct).ConfigureAwait(false);
        sw.Stop();
        LastTranslateMs = sw.ElapsedMilliseconds;
        // v1.4.38：停了就不出字幕——在途翻译回来时服务可能已经停了，
        // 这行字幕再发出去就是关字幕后还飘字。
        if (ct.IsCancellationRequested) return;
        Interlocked.Increment(ref _translated);
        LastEndToEndMs = (long)(DateTimeOffset.UtcNow - item.EnqueuedAt).TotalMilliseconds;
        SubtitleReady?.Invoke(new LiveSubtitleLine(
            item.English, chinese ?? item.English, DateTimeOffset.UtcNow));
        AppLog.Info($"live subtitle: [{item.English}] => [{chinese ?? item.English}]");
        AppLog.Info($"live subtitle: transcribe {item.TranscribeMs}ms " +
                    $"translate {LastTranslateMs}ms end-to-end {LastEndToEndMs}ms");
    }

    /// <summary>释放流水线：先停两级循环，等它们真正退出再释 CTS。
    /// v1.4.38：旧逻辑取消后立刻释 CTS——循环可能还在 in-flight 的听写/翻译里，
    /// 随后摸已释放的 CTS 抛 ObjectDisposedException（记一条假的 stage failed
    /// ERROR）；且调用方 LiveSubtitleService.Dispose 紧接着释听写器/翻译器，
    /// 在途翻译还可能摸到已释放的 HttpClient。等循环退出（有 5 秒上限）再释，
    /// 这两个竞态就没了；正常停表毫秒级退出，不拖 UI。</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
        _transcribeChannel.Writer.TryComplete();
        _translateChannel.Writer.TryComplete();
        try
        {
            var tasks = new[] { _transcribeTask, _translateTask }.Where(t => t is not null).Select(t => t!).ToArray();
            if (tasks.Length > 0) Task.WaitAll(tasks, TimeSpan.FromMilliseconds(DisposeJoinTimeoutMs));
        }
        catch { }
        try { _cts?.Dispose(); } catch { }
    }

    private sealed record TranscribeItem(long Seq, short[] Window, DateTimeOffset EnqueuedAt);

    private sealed record TranslateItem(long Seq, string English, DateTimeOffset EnqueuedAt, long TranscribeMs);
}
