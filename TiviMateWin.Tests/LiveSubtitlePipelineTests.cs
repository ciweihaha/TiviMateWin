using TiviMateWin.Services;
using Xunit;

namespace TiviMateWin.Tests;

/// <summary>
/// 两级流水线测试：听写与翻译并行——听写下一窗的同时翻译上一窗。
/// 用注入的假听写/假翻译（不加载真模型、不联网）；真模型只在云电脑实测。
/// </summary>
public class LiveSubtitlePipelineTests
{
    /// <summary>非静音窗：交替正负大样点，能量门不过滤。</summary>
    private static short[] LoudWindow(int seconds = 3)
    {
        var mono = new short[16000 * seconds];
        for (var i = 0; i < mono.Length; i++) mono[i] = (short)(i % 2 == 0 ? 8000 : -8000);
        return mono;
    }

    [Fact]
    public async Task EnqueueAndProcess_EmitsTranslatedSubtitle_InOrder()
    {
        var emitted = new List<LiveSubtitleLine>();
        var pipeline = new LiveSubtitlePipeline(
            transcribe: (_, _) => Task.FromResult<string?>("hello world"),
            translate: (text, _) => Task.FromResult<string?>("你好世界"));
        pipeline.SubtitleReady += line =>
        {
            lock (emitted) emitted.Add(line);
        };
        pipeline.Start();
        // v1.4.47：逐窗入队、等上一条字幕出了再送下一窗。旧写法同步连塞 3 窗，
        // 但听写队列容量只有 2 且满时丢最旧（直播追新不追旧的设计）：慢机器上
        // 读取循环还没被调度，3 窗已塞满，第 1 窗按设计被丢，实得 2 条挂掉
        // （CI 44444026283、44847217845 与本机沙箱都复现过）。本测试验的是
        // 顺序与内容，突发丢窗另有 Pipeline_TranslateQueueFull 覆盖。
        for (var i = 1; i <= 3; i++)
        {
            pipeline.EnqueueWindow(LoudWindow());
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (true)
            {
                lock (emitted) { if (emitted.Count >= i) break; }
                if (DateTime.UtcNow > deadline) break;
                await Task.Delay(10);
            }
        }
        pipeline.Stop();
        Assert.Equal(3, emitted.Count);
        Assert.All(emitted, line =>
        {
            Assert.Equal("hello world", line.English);
            Assert.Equal("你好世界", line.Chinese);
        });
    }

    [Fact]
    public async Task Pipeline_OverlapsTranscribeAndTranslate()
    {
        // 听写 200ms + 翻译 200ms：串行两窗要 800ms；两级流水线第二条字幕应在 600ms 左右出来。
        var emitted = new List<LiveSubtitleLine>();
        var secondDone = new TaskCompletionSource();
        var pipeline = new LiveSubtitlePipeline(
            transcribe: async (_, ct) => { await Task.Delay(200, ct); return "hello"; },
            translate: async (_, ct) => { await Task.Delay(200, ct); return "你好"; });
        var sw = System.Diagnostics.Stopwatch.StartNew();
        pipeline.SubtitleReady += line =>
        {
            lock (emitted)
            {
                emitted.Add(line);
                if (emitted.Count == 2) secondDone.TrySetResult();
            }
        };
        pipeline.Start();
        pipeline.EnqueueWindow(LoudWindow());
        pipeline.EnqueueWindow(LoudWindow());
        await Task.WhenAny(secondDone.Task, Task.Delay(5000));
        var elapsed = sw.ElapsedMilliseconds;
        pipeline.Stop();
        Assert.Equal(2, emitted.Count);
        // 串行要 800ms；流水线重叠后约 600ms，留 150ms 余量给调度抖动。
        Assert.True(elapsed < 750, $"第二条字幕 {elapsed}ms 才出，未见流水线重叠（串行要 800ms）");
    }

    [Fact]
    public async Task Pipeline_TranslateQueueFull_DropsOldest_KeepsNewest()
    {
        // 听写 50ms、翻译 300ms：翻译跟不上，队列满时丢最旧，保最新。
        // 窗编号写进音频数据本身（首样点 = 编号 × 1000），听写从窗里读编号——
        // 这样“line N”标识的是第 N 个入队的窗，而不是第 N 个被听写的窗。
        var emitted = new List<string>();
        var allDone = new TaskCompletionSource();
        var pipeline = new LiveSubtitlePipeline(
            transcribe: async (window, ct) =>
            {
                await Task.Delay(50, ct);
                return "line " + (window[0] / 1000);
            },
            translate: async (text, ct) =>
            {
                await Task.Delay(300, ct);
                return "译 " + text;
            });
        pipeline.SubtitleReady += line =>
        {
            lock (emitted)
            {
                emitted.Add(line.English);
                if (emitted.Count >= 3) allDone.TrySetResult();
            }
        };
        pipeline.Start();
        for (var i = 1; i <= 6; i++)
        {
            var mono = new short[16000 * 3];
            for (var j = 0; j < mono.Length; j++) mono[j] = (short)(i * 1000);
            pipeline.EnqueueWindow(mono);
        }
        await Task.WhenAny(allDone.Task, Task.Delay(8000));
        pipeline.Stop();
        Assert.True(pipeline.WindowsDropped > 0, "翻译跟不上时应丢窗");
        Assert.True(emitted.Count < 6, "6 窗全出说明没丢，与慢翻译矛盾");
        // 最后一条必须是最新窗（丢旧保新），且顺序递增。
        Assert.Equal("line 6", emitted[^1]);
        var numbers = emitted.Select(s => int.Parse(s["line ".Length..])).ToList();
        Assert.Equal(numbers, numbers.OrderBy(n => n).ToList());
    }

    [Fact]
    public async Task Pipeline_SilentWindow_Skipped()
    {
        var emitted = 0;
        var done = new TaskCompletionSource();
        var pipeline = new LiveSubtitlePipeline(
            transcribe: (_, _) => Task.FromResult<string?>("hello"),
            translate: (_, _) => Task.FromResult<string?>("你好"));
        pipeline.SubtitleReady += _ =>
        {
            Interlocked.Increment(ref emitted);
            done.TrySetResult();
        };
        pipeline.Start();
        pipeline.EnqueueWindow(new short[16000 * 3]); // 全零：静音窗
        pipeline.EnqueueWindow(LoudWindow());
        await Task.WhenAny(done.Task, Task.Delay(5000));
        await Task.Delay(300); // 给静音窗留足“本应处理”的时间
        pipeline.Stop();
        Assert.Equal(1, emitted);
    }

    [Fact]
    public async Task Pipeline_WholeMarkerText_Skipped()
    {
        // Whisper 整窗只出 "(upbeat music)" 这类标记：不显示、不翻译。
        var emitted = 0;
        var pipeline = new LiveSubtitlePipeline(
            transcribe: (_, _) => Task.FromResult<string?>("(upbeat music)"),
            translate: (_, _) => Task.FromResult<string?>("（欢快音乐）"));
        pipeline.SubtitleReady += _ => Interlocked.Increment(ref emitted);
        pipeline.Start();
        pipeline.EnqueueWindow(LoudWindow());
        await Task.Delay(800);
        pipeline.Stop();
        Assert.Equal(0, emitted);
    }

    [Fact]
    public async Task Pipeline_EndToEndLatency_Recorded()
    {
        var done = new TaskCompletionSource();
        var pipeline = new LiveSubtitlePipeline(
            transcribe: async (_, ct) => { await Task.Delay(200, ct); return "hello"; },
            translate: async (_, ct) => { await Task.Delay(200, ct); return "你好"; });
        pipeline.SubtitleReady += _ => done.TrySetResult();
        pipeline.Start();
        pipeline.EnqueueWindow(LoudWindow());
        await Task.WhenAny(done.Task, Task.Delay(5000));
        pipeline.Stop();
        // 端到端 = 入队→发出，至少包含听写+翻译的 400ms。
        Assert.True(pipeline.LastEndToEndMs >= 350,
            $"端到端延迟 {pipeline.LastEndToEndMs}ms 小于听写+翻译耗时，不可信");
        Assert.True(pipeline.LastTranscribeMs >= 150, "应记下听写耗时");
        Assert.True(pipeline.LastTranslateMs >= 150, "应记下翻译耗时");
    }

    [Fact]
    public async Task Pipeline_Stop_NoMoreSubtitles()
    {
        var emitted = 0;
        var pipeline = new LiveSubtitlePipeline(
            transcribe: async (_, ct) => { await Task.Delay(300, ct); return "hello"; },
            translate: async (_, ct) => { await Task.Delay(300, ct); return "你好"; });
        pipeline.SubtitleReady += _ => Interlocked.Increment(ref emitted);
        pipeline.Start();
        pipeline.EnqueueWindow(LoudWindow());
        pipeline.Stop();
        await Task.Delay(1000);
        var count = emitted;
        pipeline.EnqueueWindow(LoudWindow());
        await Task.Delay(1000);
        Assert.Equal(count, emitted);
    }

    /// <summary>v1.4.38：Dispose 必须等在途翻译真正退出再返回，且停后不发出字幕。
    /// 旧逻辑取消后立刻释 CTS——循环还在翻译里，随后摸已释放的 CTS 抛
    /// ObjectDisposedException（假 stage failed ERROR），调用方紧接着释翻译器
    /// 时在途翻译还可能摸到已释放的 HttpClient。假翻译故意不理取消 token、
    /// 400ms 才返回，模拟慢调用：Dispose 应当等它（≥300ms），而不是立刻返回，
    /// 且翻译回来时已停，不发出字幕。</summary>
    [Fact]
    public async Task Dispose_WaitsForInFlightTranslate_NoLateSubtitle()
    {
        var emitted = 0;
        var enteredTranslate = new TaskCompletionSource();
        var pipeline = new LiveSubtitlePipeline(
            transcribe: (_, _) => Task.FromResult<string?>("hello"),
            translate: async (_, _) =>
            {
                enteredTranslate.TrySetResult();
                await Task.Delay(400);
                return "你好";
            });
        pipeline.SubtitleReady += _ => Interlocked.Increment(ref emitted);
        pipeline.Start();
        pipeline.EnqueueWindow(LoudWindow());
        await Task.WhenAny(enteredTranslate.Task, Task.Delay(5000));
        Assert.True(enteredTranslate.Task.IsCompleted, "翻译应已开始");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        pipeline.Dispose();
        sw.Stop();
        Assert.True(sw.ElapsedMilliseconds >= 300,
            $"Dispose 只用了 {sw.ElapsedMilliseconds}ms 就返回，没等在途翻译退出");
        Assert.Equal(0, emitted);
    }

    /// <summary>v1.4.38：空闲时 Dispose 应立刻返回、重复调用不抛异常。</summary>
    [Fact]
    public void Dispose_Idle_ReturnsPromptly_AndIdempotent()
    {
        var pipeline = new LiveSubtitlePipeline(
            transcribe: (_, _) => Task.FromResult<string?>("hello"),
            translate: (text, _) => Task.FromResult<string?>(text));
        pipeline.Start();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        pipeline.Dispose();
        sw.Stop();
        Assert.True(sw.ElapsedMilliseconds < 2000, $"空闲 Dispose 用了 {sw.ElapsedMilliseconds}ms");
        pipeline.Dispose();
    }

    /// <summary>v1.4.58：听写级单窗抛错只跳过当窗，不杀循环——旧逻辑外层 try 包住整个
    /// foreach，第一窗抛错后听写级永久停摆，后面的窗再也出不了字幕。假听写第一窗
    /// 抛错、之后正常：第二窗的字幕必须照常出来。</summary>
    [Fact]
    public async Task TranscribeItemThrows_FirstWindowSkipped_NextWindowStillProcessed()
    {
        var emitted = new List<LiveSubtitleLine>();
        var calls = 0;
        var pipeline = new LiveSubtitlePipeline(
            transcribe: (_, _) =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                    throw new InvalidOperationException("fake transcribe boom");
                return Task.FromResult<string?>("hello world");
            },
            translate: (text, _) => Task.FromResult<string?>("你好世界"));
        pipeline.SubtitleReady += line =>
        {
            lock (emitted) emitted.Add(line);
        };
        pipeline.Start();
        pipeline.EnqueueWindow(LoudWindow());
        await Task.Delay(500); // 让第一窗走完抛错路径
        pipeline.EnqueueWindow(LoudWindow());
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (true)
        {
            lock (emitted) { if (emitted.Count >= 1) break; }
            if (DateTime.UtcNow > deadline) break;
            await Task.Delay(10);
        }
        pipeline.Stop();
        Assert.Equal(2, calls);
        Assert.Single(emitted);
        Assert.Equal("hello world", emitted[0].English);
        Assert.Equal("你好世界", emitted[0].Chinese);
    }

    /// <summary>v1.4.58：翻译级单窗抛错只跳过当窗，不杀循环——假翻译第一窗抛错、
    /// 之后正常：第二窗的字幕必须照常出来。</summary>
    [Fact]
    public async Task TranslateItemThrows_FirstWindowSkipped_NextWindowStillProcessed()
    {
        var emitted = new List<LiveSubtitleLine>();
        var calls = 0;
        var pipeline = new LiveSubtitlePipeline(
            transcribe: (_, _) => Task.FromResult<string?>("hello world"),
            translate: (_, _) =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                    throw new InvalidOperationException("fake translate boom");
                return Task.FromResult<string?>("你好世界");
            });
        pipeline.SubtitleReady += line =>
        {
            lock (emitted) emitted.Add(line);
        };
        pipeline.Start();
        pipeline.EnqueueWindow(LoudWindow());
        await Task.Delay(500); // 让第一窗走完抛错路径
        pipeline.EnqueueWindow(LoudWindow());
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (true)
        {
            lock (emitted) { if (emitted.Count >= 1) break; }
            if (DateTime.UtcNow > deadline) break;
            await Task.Delay(10);
        }
        pipeline.Stop();
        Assert.Equal(2, calls);
        Assert.Single(emitted);
        Assert.Equal("hello world", emitted[0].English);
        Assert.Equal("你好世界", emitted[0].Chinese);
    }

    /// <summary>v1.4.58：订阅方回调抛错（如主窗口 Dispatcher 已关时 BeginInvoke 抛
    /// InvalidOperationException）只丢当窗字幕，不杀翻译级循环——第一窗的回调抛错、
    /// 第二窗的回调正常收：第二条字幕必须照常出来。</summary>
    [Fact]
    public async Task SubscriberThrows_FirstWindowSkipped_NextWindowStillEmitted()
    {
        var emitted = new List<LiveSubtitleLine>();
        var invokes = 0;
        var pipeline = new LiveSubtitlePipeline(
            transcribe: (_, _) => Task.FromResult<string?>("hello world"),
            translate: (text, _) => Task.FromResult<string?>("你好世界"));
        pipeline.SubtitleReady += line =>
        {
            if (Interlocked.Increment(ref invokes) == 1)
                throw new InvalidOperationException("fake subscriber boom");
            lock (emitted) emitted.Add(line);
        };
        pipeline.Start();
        pipeline.EnqueueWindow(LoudWindow());
        await Task.Delay(500); // 让第一窗走完抛错路径
        pipeline.EnqueueWindow(LoudWindow());
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (true)
        {
            lock (emitted) { if (emitted.Count >= 1) break; }
            if (DateTime.UtcNow > deadline) break;
            await Task.Delay(10);
        }
        pipeline.Stop();
        Assert.Equal(2, invokes);
        Assert.Single(emitted);
        Assert.Equal("hello world", emitted[0].English);
        Assert.Equal("你好世界", emitted[0].Chinese);
    }
}
