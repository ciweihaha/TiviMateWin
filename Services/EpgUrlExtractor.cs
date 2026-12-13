namespace TiviMateWin.Services;

/// <summary>从 M3U 头部解析 EPG 源地址（#EXTM3U url-tvg="..." 或 x-tvg-url="..."）；
/// v1.4.31：标准 M3U 属性名是 x-tvg-url，旧实现只认 url-tvg——直播源首行是
/// x-tvg-url 时解析返回 null，LoadEpgAsync 从不执行，节目单永远不显示。
/// 两者都有时 url-tvg 优先（历史行为不变）。
/// v1.4.60：从 MainWindow 抽出为纯逻辑（可单测），并补三种写法——单引号值
/// （与 M3uParser v1.4.50 的单引号属性同口径，旧实现把引号一起当地址、拉取必失败）、
/// 等号两侧空白（url-tvg = "..." 旧实现整条认不出）、url-tvg 为空时回落
/// x-tvg-url（旧实现取到空就返回 null，明明有备用地址也不用）。</summary>
public static class EpgUrlExtractor
{
    public static string? Extract(string m3uText)
    {
        try
        {
            // 深查第 10 轮：旧实现只看 Split('\n')[0]，清单首行是空行时
            // （部分采集器输出带前导空行）url-tvg 永远取不到，EPG 静默缺失。
            // 改为取首个非空行；M3uParser 同样跳过空行，口径一致。
            // L6：用 IndexOf 逐行找首个非空行，不再对整个清单 Split（20MB 清单只为
            // 取首行就切成行数组，M3uParser 还要再 Split 一次，纯属重复分配）。
            string? firstLine = null;
            var start = 0;
            while (start <= m3uText.Length)
            {
                var nl = m3uText.IndexOf('\n', start);
                var line = nl < 0 ? m3uText[start..] : m3uText[start..nl];
                if (!string.IsNullOrWhiteSpace(line)) { firstLine = line; break; }
                if (nl < 0) break;
                start = nl + 1;
            }
            if (firstLine is null) return null;
            // url-tvg 优先；取不到或为空再回落 x-tvg-url（v1.4.60）。
            return ExtractAttr(firstLine, "url-tvg") ?? ExtractAttr(firstLine, "x-tvg-url");
        }
        catch { return null; }
    }

    /// <summary>取首行里某个属性的值：认双引号、单引号、无引号（空白截断）三种写法，
    /// 等号两侧可有空白；属性不存在或值为空返回 null。</summary>
    private static string? ExtractAttr(string line, string attr)
    {
        var idx = line.IndexOf(attr, StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return null;
        var rest = line[(idx + attr.Length)..].TrimStart();
        if (!rest.StartsWith('=')) return null;
        rest = rest[1..].TrimStart();
        if (rest.Length > 0 && (rest[0] == '"' || rest[0] == '\''))
        {
            var quote = rest[0];
            rest = rest[1..];
            var end = rest.IndexOf(quote);
            if (end >= 0) rest = rest[..end];
        }
        else
        {
            // 深查第 22 轮：无引号写法（如 url-tvg=http://epg.xml x-tvg-url="..."）
            // 旧代码把后随属性一并当成地址，拉取必失败；以空白截断。
            var sp = rest.IndexOfAny(new[] { ' ', '\t', '\r' });
            if (sp >= 0) rest = rest[..sp];
        }
        rest = rest.Trim();
        return rest.Length > 0 ? rest : null;
    }
}
