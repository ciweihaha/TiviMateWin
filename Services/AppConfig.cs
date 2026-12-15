using System;
using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;

namespace TiviMateWin.Services;

public class PlaylistSource
{
    public string Name { get; set; } = "";
    public string Url { get; set; } = "";
}

/// <summary>应用配置：多播放列表、收藏、音量、播放进度（存于 %AppData%\TiviMateWin）</summary>
public class AppConfig
{
    public List<PlaylistSource> Playlists { get; set; } = new();
    public string? ActivePlaylist { get; set; }
    public string? ActiveChannelUrl { get; set; }
    public int Volume { get; set; } = 80;
    public List<string> Favorites { get; set; } = new();

    // 播放器高级设置
    public int NetworkCache { get; set; } = 800;      // 网络缓存 ms（libVLC network-caching）
    public bool HardwareDecode { get; set; } = true;  // 硬件解码开关
    public bool VlcVerbose { get; set; } = false;     // LibVLC 详细日志开关（诊断用，写 vlc-log.txt）
    public bool UseLocalProxy { get; set; } = true;  // 本地代理开关（默认开）：10809 在监听时 LibVLC 的 HTTP 走本机代理（笔记本直连太慢时用）；关了就永远直连

    // 启动时自动检测更新（v1.4.57）：默认开；只检测、不自动下载安装，
    // 有新版时在状态栏提示（不弹框、不抢焦点）。
    public bool AutoCheckUpdate { get; set; } = UpdateChecker.DefaultAutoCheckUpdate;

    // 直播实时字幕（听写+翻译）：默认关；模型不塞进应用，调本机 Ollama。
    public bool LiveSubtitleEnabled { get; set; } = false;
    // 直播实时字幕翻译范围（v1.4.33）：Off=关闭 / EnglishOnly=仅英语台（默认）/ All=全部台。
    // 只翻英语：Whisper 用 tiny.en，本来也只认英语；法语/德语/日语等不翻译。
    public string LiveSubtitleTranslationMode { get; set; } = ChannelLanguage.DefaultMode;
    // 直播实时字幕翻译服务商（v1.4.33 重构）：Azure=微软（默认，免费额度最大）/
    // Cloudflare。翻译只走免费接口，本地大模型已删掉
    // （用户 10:36：效果不好）。听写仍在本地，只换翻译这步。
    public string FreeApiProvider { get; set; } = FreeApiTranslatorFactory.DefaultProvider;
    // 免费接口 Key（Azure 用；DPAPI 加密存储，与 Xtream 密码同款，日志里绝不出现）。
    public string? FreeApiKey { get; set; }
    // Azure 区域（可选，如 eastasia；不填不发区域头）。
    public string? AzureRegion { get; set; }
    // 免费接口凭据（Cloudflare 服务商用）：CF 账号 ID + API 令牌（令牌需 Workers AI 权限）；
    // 令牌 DPAPI 加密存储（与 Xtream/OpenList 密码同款），日志里绝不出现。
    public string? CloudflareAccountId { get; set; }
    public string? CloudflareApiToken { get; set; }
    public bool LiveSubtitleShowEnglish { get; set; } = true;  // 字幕条同时显示英文原文
    public string LiveSubtitleWhisperModel { get; set; } = "ggml-tiny.en.bin"; // 听写模型文件名；tiny.en 更快（base.en 在台式机上 3 秒窗要 5–6 秒，队列一满端到端就到 10 秒），base.en 更准、可配回
    public double LiveSubtitleWindowSeconds { get; set; } = 1.5; // 切块窗口（秒），1–10；1.5 秒是延迟与质量的平衡点（UnBox 同款默认）
    // 听写分核（0=自动：留 1 核给播放与界面，其余给听写；>0 手动指定，
    // 云电脑上改 config.json 就能调，不用重编）。
    public int LiveSubtitleTranscribeThreads { get; set; } = 0;
    // 串行管线：听写与翻译同一线程依次跑，各用全部核（留 1 核给播放与界面）；
    // false=两级流水线（听写与翻译分核并行）。改了需重建服务（重开字幕开关）才生效。
    public bool LiveSubtitleSerial { get; set; } = true; // 串行（听写→翻译依次跑，各用全核）；第三轮实测比两级流水线更快更稳
    public string AspectRatio { get; set; } = "";      // 画面比例（空=原始，16:9/4:3/拉伸）
    public double PlaybackRate { get; set; } = 1.0;    // 倍速
    public string Theme { get; set; } = "深色";         // 主题：深色/浅色
    public List<string> HiddenChannels { get; set; } = new();  // 隐藏的频道 URL
    public string? XtreamServer { get; set; }          // Xtream 服务器地址
    public string? XtreamUsername { get; set; }        // Xtream 用户名
    public string? XtreamPassword { get; set; }        // Xtream 密码（DPAPI 加密存储，读取时解密）

    // OpenList 网盘接入（可选）：服务器地址 + 账号，密码 DPAPI 加密存储（与 Xtream 同款）
    public string? OpenListServer { get; set; }
    public string? OpenListUsername { get; set; }
    public string? OpenListPassword { get; set; }

    // 小窗位置记忆：null = 未记忆；恢复前经 WindowPlacement.CanRestore 校验
    public double? PipLeft { get; set; }
    public double? PipTop { get; set; }
    public double? PipWidth { get; set; }
    public double? PipHeight { get; set; }

    // 窗口位置记忆（V1.4）：null = 未记忆/使用默认定位；Maximized 只存标志，
    // 恢复时位置字段仅在 IsOnAnyScreen 校验通过后应用，防止投影断开后窗口“消失”在屏幕外。
    public double? WindowLeft { get; set; }
    public double? WindowTop { get; set; }
    public double? WindowWidth { get; set; }
    public double? WindowHeight { get; set; }
    public bool WindowMaximized { get; set; }

    // DPAPI 加密/解密 Xtream 密码：避免明文存盘
    // 存储格式：Base64(DPAPI(UTF8(明文)))，带 "DPAPI:" 前缀便于识别
    // 兼容旧配置：无前缀的旧明文密码直接返回（首次保存时自动加密）
    // SECURITY(fail-closed)：加密失败时抛错，绝不以降级明文回写入配置文件
    private static string? EncryptSecret(string? plain)
    {
        if (string.IsNullOrEmpty(plain)) return null;
        try
        {
            var bytes = Encoding.UTF8.GetBytes(plain);
            var enc = ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser);
            return "DPAPI:" + Convert.ToBase64String(enc);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("DPAPI 加密失败：拒绝以明文保存 Xtream 密码", ex);
        }
    }

    private static string? DecryptSecret(string? stored)
    {
        if (string.IsNullOrEmpty(stored)) return null;
        if (!stored.StartsWith("DPAPI:", StringComparison.Ordinal)) return stored; // 旧明文
        try
        {
            var bytes = Convert.FromBase64String(stored[6..]);
            var dec = ProtectedData.Unprotect(bytes, null, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(dec);
        }
        catch (Exception ex)
        {
            // SECURITY(fail-closed)：解密失败（如换了用户/配置被替换）时不静默回退，抛错
            throw new InvalidOperationException("DPAPI 解密失败：存储的 Xtream 密码不可用", ex);
        }
    }

    // 纵深防御：Playlists[].Url 不得把凭据带进 config.json。触发条件是 query 含 password= 时，
    // 同时剥离 username=/password= 两个凭据参数，保留 type/output 等非凭据参数；
    // 若不含 password=，原样返回（不改动普通播放列表地址）。
    internal static string StripCredentialQuery(string url)
    {
        if (string.IsNullOrEmpty(url)) return url;
        var q = url.IndexOf('?');
        if (q < 0) return url;
        var query = url[(q + 1)..];
        var hash = query.IndexOf('#');
        var fragment = hash >= 0 ? query[hash..] : "";
        if (hash >= 0) query = query[..hash];
        var kept = new List<string>();
        var hasPassword = false;
        foreach (var part in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = part.IndexOf('=');
            var key = eq >= 0 ? part[..eq] : part;
            if (key.Equals("password", StringComparison.OrdinalIgnoreCase)) { hasPassword = true; continue; }
            if (key.Equals("username", StringComparison.OrdinalIgnoreCase)) continue;
            kept.Add(part);
        }
        if (!hasPassword) return url;
        var baseUrl = url[..q];
        return kept.Count == 0 ? baseUrl + fragment : baseUrl + "?" + string.Join("&", kept) + fragment;
    }

    // 缓存键脱敏（供 LogoService.DiskPath/内存缓存键使用，不改 StripCredentialQuery 本身，
    // 以免影响配置落盘语义）。实读缺口：StripCredentialQuery 仅在含 password= 时才剥离，
    // 且不处理 userinfo——以下两种带凭据 logo URL 会原样进入原哈希输入：
    // （1）仅含 username=（无 password=）时原方法原样返回；
    // （2）scheme://user[:pass]@host 形式的 userinfo 不在 query 中，原方法不动。
    // 本方法先走 StripCredentialQuery，再无条件补剥 username=/password=、剥离 userinfo、
    // 并去掉 fragment（fragment 不发往服务器、不影响响应字节，同图不应多键）；
    // 其余 query 参数原样保留，避免仅 query 不同的图片误撞同一缓存键。
    // 未处理：token= 等其他参数——仓库内无 logo URL 带此类参数的证据，不凭空扩展剥离表；
    // 幂等：对已脱敏地址再跑一次结果不变，LogoService 两处调用可安全叠加。
    // P4(a)：脱敏键记忆——LogoService 每次取图/落盘都对同一 URL 跑一遍
    // Split/Join/IndexOf 字符串手术；频道数有界（通常 < 5000），用有上限的
    // 记忆表缓存结果，满了清空重建，避免无界增长。
    private static readonly ConcurrentDictionary<string, string> CacheKeyMemo = new();
    private const int CacheKeyMemoMax = 4096;

    internal static string StripCredentialsForCacheKey(string url)
    {
        if (string.IsNullOrEmpty(url)) return url;
        if (CacheKeyMemo.TryGetValue(url, out var memo)) return memo;
        var stripped = StripCredentialQuery(url);
        var hash = stripped.IndexOf('#');
        if (hash >= 0) stripped = stripped[..hash];
        var scheme = stripped.IndexOf("://", StringComparison.Ordinal);
        if (scheme >= 0)
        {
            var authStart = scheme + 3;
            var authEnd = stripped.IndexOfAny(new[] { '/', '?' }, authStart);
            if (authEnd < 0) authEnd = stripped.Length;
            if (authEnd > authStart)
            {
                var at = stripped.LastIndexOf('@', authEnd - 1, authEnd - authStart);
                if (at >= authStart) stripped = stripped[..authStart] + stripped[(at + 1)..];
            }
        }
        var q = stripped.IndexOf('?');
        if (q >= 0)
        {
            var kept = new List<string>();
            foreach (var part in stripped[(q + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var eq = part.IndexOf('=');
                var key = eq >= 0 ? part[..eq] : part;
                if (key.Equals("username", StringComparison.OrdinalIgnoreCase) ||
                    key.Equals("password", StringComparison.OrdinalIgnoreCase)) continue;
                kept.Add(part);
            }
            var baseUrl = stripped[..q];
            stripped = kept.Count == 0 ? baseUrl : baseUrl + "?" + string.Join("&", kept);
        }
        // P4(a)：记入记忆表（有上限，满了清空重建）。
        if (CacheKeyMemo.Count >= CacheKeyMemoMax) CacheKeyMemo.Clear();
        CacheKeyMemo[url] = stripped;
        return stripped;
    }

    // 日志脱敏：只留 scheme://host[:port]+path，剥离 query 与 fragment；非绝对地址则剥离 ? 之后部分。
    internal static string RedactUrlForLog(string url)
    {
        if (string.IsNullOrEmpty(url)) return url;
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            var port = uri.IsDefaultPort ? "" : ":" + uri.Port;
            return uri.Scheme + "://" + uri.Host + port + uri.AbsolutePath;
        }
        var q = url.IndexOf('?');
        return q >= 0 ? url[..q] : url;
    }

    // 日志脱敏（自由文本版，与 F1 的 RedactUrlForLog 同规则）：把文本中出现的 http(s) 地址逐个脱敏为 scheme://host[:port]+path，
    // 剥离 query 与 fragment；不含地址的文本原样返回。供全局异常日志等自由文本场景使用
    //（直接对整段异常文本调用 RedactUrlForLog 会因非绝对地址而截断问号之后的内容，故需按地址逐个处理）。
    internal static string RedactUrlsInText(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        return Regex.Replace(text, @"https?://[^\s""'<>]+", m => RedactUrlForLog(m.Value));
    }

    // 请求时重拼 Xtream 凭据 URL：仅当地址是与 XtreamServer 同源的 get.php 占位标识
    //（不含 username=/password=）时，才由 XtreamServer/Username/Password 实时拼出完整地址；
    // 已含凭据或与当前服务器不匹配的地址原样返回，不改动普通播放列表。
    internal static string ResolveXtreamUrl(string url, string? server, string? username, string? password)
    {
        if (string.IsNullOrEmpty(url) || string.IsNullOrEmpty(server) ||
            string.IsNullOrEmpty(username) || string.IsNullOrEmpty(password)) return url;
        if (url.Contains("username=", StringComparison.OrdinalIgnoreCase) ||
            url.Contains("password=", StringComparison.OrdinalIgnoreCase)) return url;
        var serverBase = server.TrimEnd('/') + "/get.php";
        var q = url.IndexOf('?');
        var baseUrl = q >= 0 ? url[..q] : url;
        if (!baseUrl.Equals(serverBase, StringComparison.OrdinalIgnoreCase)) return url;
        var query = q >= 0 ? url[(q + 1)..] : "";
        var hash = query.IndexOf('#');
        var fragment = hash >= 0 ? query[hash..] : "";
        if (hash >= 0) query = query[..hash];
        var rest = string.IsNullOrEmpty(query) ? "" : "&" + query;
        return baseUrl + "?username=" + Uri.EscapeDataString(username) +
            "&password=" + Uri.EscapeDataString(password) + rest + fragment;
    }

    /// <summary>测试隔离：SelfTest 可注入临时目录，避免污染真实配置</summary>
    public static string? OverrideDir { get; set; }

    private static string Dir => OverrideDir ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "TiviMateWin");
    private static string ConfigPath => Path.Combine(Dir, "config.json");

    /// <summary>
    /// 最近一次 Load 的错误说明；加载成功或文件不存在时为 null。
    /// 三种非空情形语义不同、不得混淆：
    /// （1）配置文件损坏：含保全路径 config.corrupt-…，本次以默认配置启动（见 HandleCorruptConfig）；
    /// （2）凭据解密失败：文件本身未损坏、其余设置已正常加载，仅 Xtream 密码被清空、需重新输入。
    /// 调用方可据此向用户提示，避免凭据静默丢失。提示文本不得含“配置文件损坏”或保全路径，以免与损坏分支混淆；
    /// （3）读盘失败：见 HandleReadFailure，文案为“读取失败，原文件未动，请重试”，不得含“损坏”字样，也不得含保全路径。
    /// </summary>
    public static string? LastLoadError { get; private set; }

    /// <summary>最近一次 Load 是否因读盘失败（IO/权限）返回默认配置；为 true 时下一次 Save 前须提示用户确认，避免用默认配置覆盖好文件。</summary>
    public static bool ReadFailurePending { get; private set; }

    /// <summary>旧域名 ciweihaha.win 地址改写到新域名 ciweihaha.dpdns.org；其他地址原样返回。</summary>
    public static string MigrateLegacyDomain(string url) =>
        url.Replace(".ciweihaha.win", ".ciweihaha.dpdns.org")
           .Replace("//ciweihaha.win", "//ciweihaha.dpdns.org");

    public static AppConfig Load()
    {
        LastLoadError = null;
        ReadFailurePending = false;
        if (!File.Exists(ConfigPath))
            return new AppConfig(); // 文件不存在：首次运行，用默认配置（不算错误）
        try
        {
            var cfg = JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(ConfigPath));
            if (cfg == null)
                return HandleCorruptConfig(new JsonException("配置文件内容为空或无法解析为配置对象"));
            try
            {
                cfg.XtreamPassword = DecryptSecret(cfg.XtreamPassword); // 解密密码
            }
            catch (InvalidOperationException)
            {
                // 解密失败时清空密码（需重新输入），绝不把加密串当作密码使用；
                // 并置 LastLoadError + 记脱敏日志，让调用方得知凭据已丢。
                // 注意：此分支与配置文件损坏分支语义不同——文件本身未损坏、其余设置
                // 已正常加载，不走保全流程；提示文本不得含“配置文件损坏”或保全路径，
                // 以免与损坏分支混淆。日志为固定文本，不含密码、密文或异常详情。
                cfg.XtreamPassword = null;
                LastLoadError = "Xtream 登录凭据无法解密，已清空密码，请重新输入密码后保存；配置文件本身未损坏，其余设置已正常加载。";
                AppLog.Error("Xtream 凭据解密失败，已清空密码，需重新输入（日志中不记录密码或密文）。");
            }
            try
            {
                cfg.OpenListPassword = DecryptSecret(cfg.OpenListPassword); // 解密密码（与 Xtream 同款）
            }
            catch (InvalidOperationException)
            {
                cfg.OpenListPassword = null;
                var msg = "OpenList 登录凭据无法解密，已清空密码，请重新输入密码后保存。";
                LastLoadError = LastLoadError == null ? msg : LastLoadError + " " + msg;
                AppLog.Error("OpenList 凭据解密失败，已清空密码，需重新输入（日志中不记录密码或密文）。");
            }
            // JSON 显式 null 会覆盖属性初始化器（= new()）：若配置文件里把
            // Playlists/Favorites/HiddenChannels 写成 null，反序列化后它们就是
            // null——而非缺失字段时的空集合。调用方（RefreshPlaylistCombo、
            // LoadCoreAsync、AdoptChannels、ApplyFilter 等）均未判空，启动即
            // NullReferenceException（Window_Loaded 是 async void，LoadPlaylistAsync
            // 只接 OperationCanceledException，异常无处可接）。缺失字段不受影响，
            // 故只须在此把 null 归一化为空集合，与“字段缺失”语义一致；文件本身
            // 是合法 JSON，不走损坏保全分支。
            cfg.Playlists ??= new();
            cfg.Favorites ??= new();
            cfg.HiddenChannels ??= new();
            // 深查第 8 轮：集合元素本身也可能为 null（{"Playlists": [null]}），
            // 或 Name/Url 为 null——JSON null 同样覆盖初始化器。旧代码在随后的
            // foreach (p.Url) 直接空引用，落进通用 catch 被误判为“配置文件损坏”
            // （原文件被移走、当轮设置全丢）；空 Url 的源还会在 ChannelCache.Load
            // 的 GetBytes(null) 抛 ArgumentNullException，且缓存采纳在 try 之外，
            // 启动即弹全局异常框。故与第 6 轮集合归一化同处：丢弃 null 元素、
            // Name/Url 的 null 归一化为空串（保留条目本身，不丢用户数据）；
            // Favorites/HiddenChannels 中的 null 串同样丢弃。
            cfg.Playlists.RemoveAll(p => p is null);
            foreach (var p in cfg.Playlists)
            {
                p.Name ??= "";
                p.Url ??= "";
            }
            // 域名迁移（2026-12-15）：旧域名 ciweihaha.win 已过期，已存播放
            // 列表/当前频道地址若在旧域名下，加载时改写到新域名
            // ciweihaha.dpdns.org（子域名与路径不变），下次 Save 落盘；
            // 用户自己的其他地址不动。本应用无内置默认播放列表。
            foreach (var p in cfg.Playlists)
                p.Url = MigrateLegacyDomain(p.Url);
            if (!string.IsNullOrEmpty(cfg.ActiveChannelUrl))
                cfg.ActiveChannelUrl = MigrateLegacyDomain(cfg.ActiveChannelUrl);
            cfg.Favorites.RemoveAll(s => s is null);
            cfg.HiddenChannels.RemoveAll(s => s is null);
            // 纵深防御：已落盘的旧配置若含 password= 的 URL，加载时同样剥离，
            // 避免它在下一次 Save 时重新写回明文；凭据改由 XtreamServer/Username/Password 在请求时重拼。
            foreach (var p in cfg.Playlists)
            {
                if (!string.IsNullOrEmpty(p.Url) &&
                    p.Url.Contains("password=", StringComparison.OrdinalIgnoreCase))
                    p.Url = StripCredentialQuery(p.Url);
            }
            // L5：数值钳制——手改 config.json 的越界值不得直接传入 libVLC；
            // 与 SettingsWindow 滑条/UI 约束一致：Volume 0–125，NetworkCache 200–10000ms。
            // 上限 10000：CCTV-6 这类 3 秒短分片 HLS 在云电脑上偶发分片下载被截断，
            // 大缓存能多扛几次失败再断（实测 800ms 不到 1 秒就断、5000ms 能撑 100–146 秒）。
            cfg.Volume = Math.Clamp(cfg.Volume, 0, 125);
            cfg.NetworkCache = Math.Clamp(cfg.NetworkCache, 200, 10000);
            cfg.LiveSubtitleWindowSeconds = Math.Clamp(cfg.LiveSubtitleWindowSeconds, 1, 10);
            // v1.4.33：翻译模式非法/空值回落默认（仅英语台），旧配置缺字段时也是默认。
            cfg.LiveSubtitleTranslationMode = ChannelLanguage.NormalizeMode(cfg.LiveSubtitleTranslationMode);
            // v1.4.33 重构：翻译服务商非法/空值回落 Azure（默认）。旧版无此字段时也是默认。
            cfg.FreeApiProvider = FreeApiTranslatorFactory.NormalizeProvider(cfg.FreeApiProvider);
            try
            {
                cfg.FreeApiKey = DecryptSecret(cfg.FreeApiKey); // 解密 Key（与 Xtream 同款）
            }
            catch (InvalidOperationException)
            {
                cfg.FreeApiKey = null;
                var msg = "免费接口 Key 无法解密，已清空，请重新输入后保存。";
                LastLoadError = LastLoadError == null ? msg : LastLoadError + " " + msg;
                AppLog.Error("免费接口 Key 解密失败，已清空，需重新输入（日志中不记录 Key 或密文）。");
            }
            try
            {
                cfg.CloudflareApiToken = DecryptSecret(cfg.CloudflareApiToken); // 解密令牌（与 Xtream 同款）
            }
            catch (InvalidOperationException)
            {
                cfg.CloudflareApiToken = null;
                var msg = "Cloudflare 免费接口令牌无法解密，已清空，请重新输入后保存。";
                LastLoadError = LastLoadError == null ? msg : LastLoadError + " " + msg;
                AppLog.Error("Cloudflare 令牌解密失败，已清空，需重新输入（日志中不记录令牌或密文）。");
            }
            cfg.LiveSubtitleTranscribeThreads = Math.Clamp(cfg.LiveSubtitleTranscribeThreads, 0, 16);
            return cfg;
        }
        catch (JsonException ex)
        {
            return HandleCorruptConfig(ex);
        }
        catch (IOException ex)
        {
            return HandleReadFailure(ex);
        }
        catch (UnauthorizedAccessException ex)
        {
            return HandleReadFailure(ex);
        }
        catch (Exception ex)
        {
            return HandleCorruptConfig(ex);
        }
    }

    /// <summary>
    /// 配置文件存在但损坏（JSON 截断/格式错误/反序列化空结果）时的兜底：先把原文件保全为
    /// 同目录 config.corrupt-&lt;时间戳&gt;.json（改名失败则复制），记录错误并置 LastLoadError，
    /// 再返回默认配置——原数据不丢，之后保存默认配置也不会把用户原有设置覆盖没。
    /// 注意：瞬时读盘异常（IOException/UnauthorizedAccessException）不走本分支，见 HandleReadFailure。
    /// </summary>
    private static AppConfig HandleCorruptConfig(Exception ex)
    {
        var preserved = "(保全失败)";
        try
        {
            var stamp = DateTime.Now.ToString("yyyyMMddHHmmss");
            var dest = Path.Combine(Dir, $"config.corrupt-{stamp}.json");
            var n = 1;
            while (File.Exists(dest)) // 同秒多次损坏时避免覆盖更早的保全
                dest = Path.Combine(Dir, $"config.corrupt-{stamp}-{n++}.json");
            try { File.Move(ConfigPath, dest); }
            catch { File.Copy(ConfigPath, dest); } // 改名失败则复制保全，原文件留待后续保存替换
            preserved = dest;
        }
        catch (Exception pex)
        {
            preserved = $"(保全失败: {pex.Message})";
        }
        LastLoadError = $"配置文件损坏，已保全至 {preserved}，本次以默认配置启动。原因: {ex.Message}";
        AppLog.Error($"配置加载失败: {LastLoadError}");
        return new AppConfig();
    }

    /// <summary>
    /// 读盘失败（瞬时 IO/权限异常，如文件被独占锁定）时的分支：与损坏分支严格区分——
    /// 不移动、不复制原文件，只置 LastLoadError 并返回默认配置（内存态），且置 ReadFailurePending，
    /// 下一次 Save 前须提示用户确认，避免用默认配置覆盖好文件。
    /// LastLoadError 文案不得含“损坏”字样，也不得含保全路径。
    /// </summary>
    private static AppConfig HandleReadFailure(Exception ex)
    {
        ReadFailurePending = true;
        LastLoadError = "配置读取失败，原文件未动，请重试。本次以默认配置启动（仅内存态），下一次保存前将提示确认，避免覆盖原文件。";
        AppLog.Error($"配置读取失败，原文件未动: {ex.Message}");
        return new AppConfig();
    }

    // 写锁：与 ChannelCache.Gate 同模式，串行化进程内配置保存，避免并发写同一文件冲突。
    // 边界：锁只解决进程内，跨进程仍是最后写入者胜出（字段级合并未做）；不设单实例 Mutex（需产品层面确认，不在本次授权内）。
    private static readonly object SaveGate = new();

    /// <summary>
    /// 保存配置。成功返回 true；失败返回 false 并记录日志，调用方据此感知失败（不再静默吞掉）。
    /// 内存中的 XtreamPassword 在 finally 中无条件恢复为保存前的明文——无论写盘成功、
    /// 写盘失败还是加密抛错，都不会让 DPAPI 密文串留在会话里冒充密码。
    /// 序列化前还会剥离 Playlists[].Url 中含 password= 的凭据参数（见 StripCredentialQuery），
    /// 仅影响落盘内容；finally 中把内存中的原始 Url 一并恢复。
    /// 临时文件不再用固定 config.json.tmp，改为 config.&lt;pid&gt;.&lt;guid&gt;.tmp，避免并发/残留冲突。
    /// 读盘失败待确认时（ReadFailurePending）：保存前先弹确认框，用户拒绝则不写盘且保留待确认状态。
    /// </summary>
    public bool Save()
    {
        lock (SaveGate)
        {
            if (ReadFailurePending)
            {
                var answer = MessageBox.Show(
                    "上次配置读取失败，本次以默认配置启动；保存将覆盖原配置文件。是否继续保存？\n若原文件本身无问题，请先选择“否”，检查文件后再保存。",
                    "配置保存确认", MessageBoxButton.YesNo, MessageBoxImage.Warning);
                if (answer != MessageBoxResult.Yes) return false;
                ReadFailurePending = false;
            }
            // 后台保存（SaveConfigAsync / 设置保存走 Task.Run）与 UI 线程的增删播放列表/
            // 收藏/隐藏并发时，序列化枚举集合可能抛 InvalidOperationException
            //（"Collection was modified"）：旧代码在 try 外快照 Url、try 内序列化——
            // try 内抛错被 catch 吃掉返回 false 静默丢改动，try 外抛错直接冲到
            // Task.Run 成为未观察异常、保存也丢了。改为整轮重试（最多 3 次）：
            // 快照与序列化都在 try 内，每次重拍快照、重做剥离；UI 的增删是
            // 单次 Add/Remove，瞬间即完成，重试几乎必然成功；3 次都撞上才返回 false。
            // 第 4 轮 R4-B：DPAPI 加密只做一次（循环外）——加密失败是确定性错误
            // （如用户配置文件损坏），重试多少次都一样，且会被重试 catch 当成
            // “集合被并发修改”误记日志；加密失败直接记日志返回 false，不进重试。
            var plain = XtreamPassword;
            var plainOl = OpenListPassword;
            var plainCf = CloudflareApiToken;
            var plainKey = FreeApiKey;
            string? encXtream;
            string? encOl;
            string? encCf;
            string? encKey;
            try
            {
                encXtream = !string.IsNullOrEmpty(plain) && !plain.StartsWith("DPAPI:", StringComparison.Ordinal)
                    ? EncryptSecret(plain) : plain;
                encOl = !string.IsNullOrEmpty(plainOl) && !plainOl.StartsWith("DPAPI:", StringComparison.Ordinal)
                    ? EncryptSecret(plainOl) : plainOl;
                encCf = !string.IsNullOrEmpty(plainCf) && !plainCf.StartsWith("DPAPI:", StringComparison.Ordinal)
                    ? EncryptSecret(plainCf) : plainCf;
                encKey = !string.IsNullOrEmpty(plainKey) && !plainKey.StartsWith("DPAPI:", StringComparison.Ordinal)
                    ? EncryptSecret(plainKey) : plainKey;
            }
            catch (Exception ex)
            {
                AppLog.Error($"配置保存失败: {ex.Message}");
                return false;
            }
            for (var attempt = 0; attempt < 3; attempt++)
            {
                var originalUrls = new Dictionary<PlaylistSource, string>();
                var path = ConfigPath;
                string? tmp = null;
                try
                {
                    // 按对象身份快照原始 Url：保存放后台线程时 UI 线程可能增删播放列表，
                    // 按下标恢复会把 Url 写到错位的条目上（甚至把已剥离的凭据写回别的条目）；
                    // PlaylistSource 未重写 Equals，用对象引用做键；保存期间新增的条目不在表里、
                    // 不会被误恢复，删除的条目自然失效。
                    if (Playlists != null)
                        foreach (var p in Playlists) originalUrls[p] = p.Url;
                    tmp = Path.Combine(Dir, $"config.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp");
                    Directory.CreateDirectory(Dir);
                    // 加密值已在循环外算好，这里只赋值（若已是加密值则不重复加密）；
                    // 循环内不再调 EncryptSecret，避免确定性加密失败被当成集合竞争重试。
                    XtreamPassword = encXtream;
                    OpenListPassword = encOl;
                    CloudflareApiToken = encCf;
                    FreeApiKey = encKey;
                    // 纵深防御：序列化前剥离 Playlists[].Url 中的凭据参数，仅影响落盘内容。
                    if (Playlists != null)
                    {
                        foreach (var p in Playlists)
                        {
                            if (!string.IsNullOrEmpty(p.Url) &&
                                p.Url.Contains("password=", StringComparison.OrdinalIgnoreCase))
                                p.Url = StripCredentialQuery(p.Url);
                        }
                    }
                    // 原子写：先写同目录（同卷）临时文件，再 File.Replace 原子换名——与 ChannelCache 同一模式，
                    // 不存在「旧文件写一半被截断」的窗口；替换失败时旧文件保持原样。
                    File.WriteAllText(tmp,
                        JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
                    if (File.Exists(path))
                    {
                        var bak = path + ".bak";
                        File.Replace(tmp, path, bak);
                        try { File.Delete(bak); } catch { }
                    }
                    else
                    {
                        File.Move(tmp, path);
                    }
                    return true;
                }
                catch (InvalidOperationException ex) when (attempt < 2)
                {
                    // 集合被 UI 线程并发修改：finally 已恢复内存状态，下一轮重拍快照再试。
                    AppLog.Error($"配置保存重试 (集合被并发修改): {ex.Message}");
                    try { if (tmp != null && File.Exists(tmp)) File.Delete(tmp); } catch { }
                }
                catch (Exception ex)
                {
                    AppLog.Error($"配置保存失败: {ex.Message}");
                    try { if (tmp != null && File.Exists(tmp)) File.Delete(tmp); } catch { }
                    return false;
                }
                finally
                {
                    XtreamPassword = plain; // 恢复明文，供本次会话继续使用（成功、失败都执行）
                    OpenListPassword = plainOl; // 同上
                    CloudflareApiToken = plainCf; // 同上（v1.4.33）
                    FreeApiKey = plainKey; // 同上
                    // 第 4 轮 R4-B：从快照字典的键恢复，不再枚举正在被 UI 线程修改的
                    // Playlists 列表——旧代码枚举活列表，恢复中途也可能抛
                    // InvalidOperationException（注释里承认了这一点）；快照字典是本轮
                    // 私有的，UI 线程碰不到，枚举它不会竞争。新增条目不在表里不恢复，
                    // 删除条目自然失效，与旧语义一致。
                    foreach (var (p, orig) in originalUrls) p.Url = orig;
                }
            }
            return false;
        }
    }
}
