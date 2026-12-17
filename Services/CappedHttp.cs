using System.IO;
using System.Net.Http;
using System.Text;

namespace TiviMateWin.Services;

/// <summary>
/// 流式限长读响应体文本（纯逻辑，供测试链接）：翻译接口、OpenList、
/// HLS 探针、检查更新此前都用 ReadAsStringAsync/GetStringAsync 无界缓冲，
/// 失控或恶意服务端可在超时窗口内把任意大的响应体灌进内存。播放列表与
/// Logo 两条路径此前已各自限长（MainWindow.ReadResponseTextCappedAsync /
/// LogoService.ReadCappedAsync），本类把同一口径收敛成一处给其余路径用。
/// 超限返回 null（调用方按失败处理），不抛错；编码优先响应头 CharSet，
/// 缺失/非法回落 UTF-8（与旧 ReadAsStringAsync 口径一致）。
/// </summary>
public static class CappedHttp
{
    /// <summary>限长读文本：累计超过 maxBytes 立即停读返回 null；未超限返回完整文本。</summary>
    public static async Task<string?> ReadTextCappedAsync(HttpContent content, long maxBytes, CancellationToken ct = default)
    {
        await using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var bytes = await ReadBytesCappedAsync(stream, maxBytes, ct).ConfigureAwait(false);
        if (bytes is null) return null;
        return Decode(bytes, content.Headers.ContentType?.CharSet);
    }

    /// <summary>限长读字节：超限停读返回 null；空体返回长度 0 数组。</summary>
    public static async Task<byte[]?> ReadBytesCappedAsync(Stream stream, long maxBytes, CancellationToken ct = default)
    {
        using var ms = new MemoryStream();
        var buf = new byte[8192];
        long total = 0;
        while (true)
        {
            var read = await stream.ReadAsync(buf, ct).ConfigureAwait(false);
            if (read == 0) break;
            total += read;
            if (total > maxBytes) return null;
            ms.Write(buf, 0, read);
        }
        return ms.ToArray();
    }

    /// <summary>按 CharSet 解码（纯逻辑，供测试）：缺失/非法回落 UTF-8。</summary>
    public static string Decode(byte[] bytes, string? charset)
    {
        Encoding enc;
        try { enc = string.IsNullOrWhiteSpace(charset) ? Encoding.UTF8 : Encoding.GetEncoding(charset); }
        catch { enc = Encoding.UTF8; }
        return enc.GetString(bytes);
    }
}
