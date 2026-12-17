using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace TiviMateWin.Services;

/// <summary>OpenList API 客户端：登录取 token、列目录、取文件直链（raw_url）。
/// 只走 OpenList 官方 HTTP API（/api/auth/login、/api/fs/list、/api/fs/get），
/// 不实现各网盘官方 API；直链自带签名，直接交给播放器即可。</summary>
public sealed class OpenListService : IDisposable
{
    /// <summary>目录里的一项（文件夹或文件）</summary>
    public sealed class Entry
    {
        public string Name { get; set; } = "";
        public bool IsDir { get; set; }
        public long Size { get; set; }
        public string Path { get; set; } = "";   // 完整路径（/ 开头）
    }

    private readonly HttpClient _http;
    private readonly string _server;   // 已规范化（去尾部 /）
    private readonly string _username;
    private readonly string _password;
    private string? _token;

    public OpenListService(string server, string username, string password)
    {
        _server = NormalizeServerUrl(server);
        _username = username;
        _password = password;
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
    }

    /// <summary>服务器地址规范化：去空白、去尾部 /</summary>
    public static string NormalizeServerUrl(string? server)
        => (server ?? "").Trim().TrimEnd('/');

    /// <summary>拼接目录与文件名（/ 电影 + a.mp4 → /电影/a.mp4）</summary>
    public static string JoinPath(string dir, string name)
    {
        if (string.IsNullOrEmpty(dir) || dir == "/") return "/" + name.TrimStart('/');
        return dir.TrimEnd('/') + "/" + name.TrimStart('/');
    }

    /// <summary>上级目录（/电影/动作 → /电影；根目录仍为 /）</summary>
    public static string ParentPath(string path)
    {
        if (string.IsNullOrEmpty(path) || path == "/") return "/";
        var p = path.TrimEnd('/');
        var i = p.LastIndexOf('/');
        return i <= 0 ? "/" : p[..i];
    }

    /// <summary>视频文件扩展名（网盘浏览用）</summary>
    public static readonly string[] VideoExtensions =
        { ".mp4", ".mkv", ".m3u8", ".ts", ".webm", ".mov", ".flv", ".avi", ".rmvb", ".mpg", ".mpeg", ".wmv", ".m4v" };

    /// <summary>文件名/链接是否像视频文件（按扩展名判断，忽略 query 与 fragment）</summary>
    public static bool IsVideoFile(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        var clean = name.Split('?')[0].Split('#')[0];
        var ext = Path.GetExtension(clean);
        return VideoExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>登录取 token；失败返回 false（不抛错，调用方显示提示即可）</summary>
    public async Task<bool> LoginAsync(CancellationToken ct = default)
    {
        _token = null;
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, _server + "/api/auth/login");
            req.Content = new StringContent(
                JsonSerializer.Serialize(new { username = _username, password = _password }),
                Encoding.UTF8, "application/json");
            using var res = await _http.SendAsync(req, ct);
            if (!res.IsSuccessStatusCode) return false;
            var text = await CappedHttp.ReadTextCappedAsync(res.Content, 64 * 1024, ct);
            if (text is null) return false;
            using var doc = JsonDocument.Parse(text);
            _token = ParseLoginToken(doc.RootElement);
            return !string.IsNullOrEmpty(_token);
        }
        catch { return false; }
    }

    /// <summary>从登录响应取 token（纯逻辑，供测试）：OpenList 返回
    /// {code:200, message:"success", data:{token:"..."}}；形状对不上
    ///（根/data 非对象、token 非字符串或空白）一律返回 null，不抛错——
    /// v1.4.54：与 ParseListPage/ParseRawUrl 同类问题，旧实现直接在
    /// LoginAsync 里 TryGetProperty/GetString，未判 ValueKind，data 非对象
    /// 时 TryGetProperty、token 非字符串时 GetString 都会抛
    /// InvalidOperationException（虽被外层 catch 兜住返回 false，但与本类
    /// “失败返回空/不抛错”的约定不符，抽纯逻辑先判 ValueKind 再取字段）。</summary>
    public static string? ParseLoginToken(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return null;
        if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
            return null;
        if (!data.TryGetProperty("token", out var tok) || tok.ValueKind != JsonValueKind.String)
            return null;
        var token = tok.GetString();
        return string.IsNullOrWhiteSpace(token) ? null : token;
    }

    // 带 token 的 POST：401 时重新登录一次再试；网络/解析失败返回 null（不抛错）
    private async Task<JsonDocument?> PostApiAsync(string path, object payload, CancellationToken ct, bool retryLogin = true)
    {
        try
        {
            if (string.IsNullOrEmpty(_token) && !await LoginAsync(ct)) return null;
            using var req = new HttpRequestMessage(HttpMethod.Post, _server + path);
            // OpenList 的 Authorization 头不带任何 scheme：服务端取整个头值当 token
            //（auth.go：token := c.GetHeader("Authorization")，与 admin token 全值比对，
            // 否则直接喂给 ParseToken；jwt-go 还会拒收带 "bearer " 前缀的串）。
            // 旧代码用 AuthenticationHeaderValue("Authorization", token) 发出的是
            // "Authorization: Authorization <token>"，每次调用都 401（登录本身不要 token
            // 所以看起来“登录成功、目录为空”）；401 重试重登后仍是同一错头，必然再 401，
            // 网盘浏览/取直链全灭。改发裸 token。
            req.Headers.TryAddWithoutValidation("Authorization", _token);
            req.Content = new StringContent(
                JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
            using var res = await _http.SendAsync(req, ct);
            if (res.StatusCode == HttpStatusCode.Unauthorized && retryLogin)
            {
                if (await LoginAsync(ct)) return await PostApiAsync(path, payload, ct, false);
                return null;
            }
            if (!res.IsSuccessStatusCode) return null;
            var text = await CappedHttp.ReadTextCappedAsync(res.Content, 8 * 1024 * 1024, ct);
            if (text is null) return null;
            return JsonDocument.Parse(text);   // 调用方负责 Dispose
        }
        catch { return null; }
    }

    /// <summary>解析一页目录响应（纯逻辑，供测试）：返回本页条目与原始条数
    /// （分页终止判定用原始条数，不受坏条目过滤影响）。形状对不上的响应
    ///（根/data 非对象、content 非数组）返回空页；单条坏条目（name 非字符串、
    /// is_dir 非布尔、size 非数字）只跳过该条或按默认值处理，不拖垮整页——v1.4.53 前 GetString/GetBoolean/
    /// TryGetProperty/TryGetInt64 未判 ValueKind，服务端返回畸形形状时整页抛
    /// InvalidOperationException，与本类“失败返回空/不抛错”的约定不符
    ///（与 v1.4.49 翻译响应同类问题）。</summary>
    public static (List<Entry> Entries, int RawCount) ParseListPage(JsonElement root, string path)
    {
        var entries = new List<Entry>();
        if (root.ValueKind != JsonValueKind.Object) return (entries, 0);
        if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
            return (entries, 0);
        if (!data.TryGetProperty("content", out var content) ||
            content.ValueKind != JsonValueKind.Array) return (entries, 0);
        var rawCount = content.GetArrayLength();
        foreach (var item in content.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var name = item.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String
                ? n.GetString() : null;
            if (string.IsNullOrEmpty(name)) continue;
            var isDir = item.TryGetProperty("is_dir", out var d) && d.ValueKind == JsonValueKind.True;
            var size = item.TryGetProperty("size", out var s) && s.ValueKind == JsonValueKind.Number && s.TryGetInt64(out var sz) ? sz : 0;
            entries.Add(new Entry { Name = name, IsDir = isDir, Size = size, Path = JoinPath(path, name) });
        }
        return (entries, rawCount);
    }

    /// <summary>从 /api/fs/get 响应取直链（纯逻辑，供测试）：形状对不上
    ///（根/data 非对象、raw_url 非字符串或为空）一律返回 null，不抛错。</summary>
    public static string? ParseRawUrl(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return null;
        if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
            return null;
        if (!data.TryGetProperty("raw_url", out var raw) || raw.ValueKind != JsonValueKind.String)
            return null;
        var url = raw.GetString();
        return string.IsNullOrWhiteSpace(url) ? null : url;
    }

    /// <summary>列目录：返回子文件夹与文件（失败返回空列表）。
    /// 大目录分页拉取：单页 200 条，循环拉到不足一页为止；页数上限 50 页（1 万项），
    /// 避免异常服务端无限返回。失败页返回已有结果（不抛错）。</summary>
    public async Task<List<Entry>> ListAsync(string path, CancellationToken ct = default)
    {
        var result = new List<Entry>();
        const int perPage = 200;
        const int maxPages = 50;
        for (var page = 1; page <= maxPages; page++)
        {
            using var doc = await PostApiAsync("/api/fs/list",
                new { path, password = "", page, per_page = perPage, refresh = false }, ct);
            if (doc is null) break;
            var (entries, rawCount) = ParseListPage(doc.RootElement, path);
            result.AddRange(entries);
            if (rawCount < perPage) break;
        }
        return result;
    }

    /// <summary>取文件直链（raw_url，自带签名）；失败返回 null</summary>
    public async Task<string?> GetRawUrlAsync(string path, CancellationToken ct = default)
    {
        using var doc = await PostApiAsync("/api/fs/get", new { path, password = "" }, ct);
        return doc is null ? null : ParseRawUrl(doc.RootElement);
    }

    public void Dispose() => _http.Dispose();
}
