using System.IO;
using System.Text.RegularExpressions;
using TiviMateWin.Models;

namespace TiviMateWin.Services;

/// <summary>M3U / M3U8 播放列表解析器（支持扩展属性与简单格式）</summary>
public static class M3uParser
{
    // P5：4 个属性正则合并为 1 个，一次 Matches 扫出全部属性；
    // 逐个 Match 每行要跑 4 遍正则。命名组按属性区分，匹配顺序不影响结果。
    // v1.4.50：属性值同时认单引号（部分源写 tvg-id='cctv1'）——旧正则只认双引号，
    // 单引号源的分组/logo/tvg-id 全丢，频道回落未分组、节目单按名回退也接不上。
    // 单引号值用独立组名（gq/lq/nq/iq），取值时双/单二选一。
    private static readonly Regex AttrRx = new(
        "(?:group-title\\s*=\\s*(?:\"(?<g>[^\"]*)\"|'(?<gq>[^']*)')|tvg-logo\\s*=\\s*(?:\"(?<l>[^\"]*)\"|'(?<lq>[^']*)')|tvg-name\\s*=\\s*(?:\"(?<n>[^\"]*)\"|'(?<nq>[^']*)')|tvg-id\\s*=\\s*(?:\"(?<i>[^\"]*)\"|'(?<iq>[^']*)'))",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static List<ChannelItem> Parse(string text)
    {
        var result = new List<ChannelItem>();
        if (string.IsNullOrWhiteSpace(text)) return result;

        string pendingName = "";
        string pendingGroup = "未分组";
        string? pendingLogo = null;
        string? pendingTvgId = null;

        // L8：StringReader 逐行读，不再 Replace 整段文本 + Split 建全量行数组
        //（大清单峰值内存从约 3 倍输入降到接近 1 倍）。ReadLine 识别 \r\n、\n、
        // 孤立 \r 三种换行，与旧实现“Replace 归一化 + Split('\n')”的切行口径一致。
        using var reader = new StringReader(text);
        string? raw;
        while ((raw = reader.ReadLine()) != null)
        {
            // P5：无首尾空白时跳过 Trim 分配；有空白才 Trim（与旧口径一致，
            // 前导空白的 #EXTINF 行仍能命中 StartsWith）。
            var line = raw.Length > 0 && (char.IsWhiteSpace(raw[0]) || char.IsWhiteSpace(raw[^1]))
                ? raw.Trim() : raw;
            if (line.Length == 0) continue;

            if (line.StartsWith("#EXTINF", StringComparison.OrdinalIgnoreCase))
            {
                // 名称在第一个不在引号内的逗号之后：属性值（如 group-title="央视,卫视"）
                // 或名称本身（如 "CCTV-1, 综合"）含逗号时，LastIndexOf(',') 会切错位置。
                var commaIdx = IndexOfNameComma(line);
                pendingName = commaIdx >= 0 ? line[(commaIdx + 1)..].Trim() : "";
                pendingGroup = "未分组";
                pendingLogo = null;
                pendingTvgId = null;
                // 深查第 22 轮：无逗号时（如 #EXTINF:-1 tvg-name="CCTV-1"）名称段不存在，
                // 但属性仍在整行里；旧代码只在有逗号时解析属性，tvg-name/分组/logo 全丢、
                // 频道回落为 URL 名。属性段改为有逗号取逗号前、无逗号取整行。
                var attrs = commaIdx >= 0 ? line[..commaIdx] : line;
                // P5：一次 Matches 扫出全部属性（原 4 次 Match）；各属性语义与原来逐个
                // Match 一致（group 为空回落“未分组”；名称仅在逗号后无名时取 tvg-name；
                // 同名属性重复时只取第一次出现，与 Match 口径一致）。
                var hasGroup = false;
                var hasLogo = false;
                var hasTvgId = false;
                foreach (Match am in AttrRx.Matches(attrs))
                {
                    // v1.4.50：双/单引号二选一取值（同一匹配只命中其一）。
                    var g = am.Groups["g"].Success ? am.Groups["g"] : am.Groups["gq"];
                    var l = am.Groups["l"].Success ? am.Groups["l"] : am.Groups["lq"];
                    var n = am.Groups["n"].Success ? am.Groups["n"] : am.Groups["nq"];
                    var i = am.Groups["i"].Success ? am.Groups["i"] : am.Groups["iq"];
                    if (!hasGroup && g.Success) { pendingGroup = g.Value.Trim(); hasGroup = true; }
                    // v1.4.49：tvg-logo 与 group/tvg-id/名称同口径 Trim——此前唯独 logo
                    // 不 Trim，属性值带首尾空白（tvg-logo=" http://… "）时地址原样存入，
                    // LogoService 拿带空白的地址请求与建缓存键，台标静默加载失败。
                    else if (!hasLogo && l.Success) { pendingLogo = l.Value.Trim(); hasLogo = true; }
                    else if (!hasTvgId && i.Success) { pendingTvgId = i.Value.Trim(); hasTvgId = true; }
                    else if (n.Success && string.IsNullOrEmpty(pendingName))
                        pendingName = n.Value.Trim();
                }
                if (string.IsNullOrEmpty(pendingGroup)) pendingGroup = "未分组";
            }
            else if (line.StartsWith('#'))
            {
                continue; // #EXTM3U / #EXTVLCOPT 等忽略
            }
            else
            {
                var url = line;   // P5：line 已在循环头 Trim 过，此处不再重复 Trim 分配
                if (url.Contains("://") || Path.IsPathRooted(url))
                {
                    var name = pendingName.Length > 0 ? pendingName : url;
                    result.Add(new ChannelItem
                    {
                        Number = result.Count + 1,
                        Name = name,
                        Url = url,
                        Group = pendingGroup,
                        Logo = pendingLogo,
                        TvgId = pendingTvgId
                    });
                    pendingName = "";
                    pendingGroup = "未分组";
                    pendingLogo = null;
                    pendingTvgId = null;
                }
                else
                {
                    // v1.4.51：非 URL 的杂行（如相对路径、源里的说明文字）同样消费掉
                    // 当前 EXTINF——旧实现只在 URL 命中时清 pending，杂行之后的下一条
                    // 裸 URL 会串上上一台的名称/分组/logo/tvg-id，节目单与台标全错位。
                    pendingName = "";
                    pendingGroup = "未分组";
                    pendingLogo = null;
                    pendingTvgId = null;
                }
            }
        }

        return result;
    }

    /// <summary>返回分隔属性与显示名的逗号位置：第一个不在引号内的逗号；无则 -1。
    /// v1.4.50：单引号属性值（group-title='央视,卫视'）同样算引号内——只认双引号时
    /// 单引号值里的逗号会被当成分隔逗号，名称与属性段一起切错。两种引号互斥跟踪
    ///（双引号内的单引号只是普通字符，反之亦然）；分隔逗号在名称之前，名称里的
    /// 撇号不会影响判定。</summary>
    private static int IndexOfNameComma(string line)
    {
        var inDouble = false;
        var inSingle = false;
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (c == '"' && !inSingle) inDouble = !inDouble;
            else if (c == '\'' && !inDouble) inSingle = !inSingle;
            else if (c == ',' && !inDouble && !inSingle) return i;
        }
        return -1;
    }
}
