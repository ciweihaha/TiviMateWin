using System.IO;
using System.Xml;
using System.Xml.Linq;
using TiviMateWin.Models;

namespace TiviMateWin.Services;

/// <summary>XMLTV EPG 解析器：解析节目单数据，按频道 id 索引。
/// 用 XmlReader 流式读取每个 programme 元素（XElement.ReadFrom），
/// 避免 XDocument 全量加载大 XML 造成的内存 spike。
/// 同一遍扫描里也收 &lt;channel id&gt; 下的 display-name（名称回退用）：
/// 很多 M3U 的 tvg-id 为空、只有频道名，节目单里频道只有 id 没有名，
/// 不收 display-name 时名称回退永远查不到；id 字典用 OrdinalIgnoreCase，
/// M3U 的 tvg-id 与 EPG 的 channel id 大小写不一致时仍能匹配。</summary>
public static class EpgParser
{
    /// <summary>解析 XMLTV 数据，返回 频道id → 节目列表（按开始时间排序）</summary>
    public static Dictionary<string, List<EpgProgram>> Parse(string xml) => Parse(xml, out _);

    /// <summary>解析 XMLTV 数据，返回 频道id → 节目列表；另出 display-name → 频道id
    ///（同一遍扫描收集，一个频道可有多个 display-name，先到先得；无 &lt;channel&gt;
    /// 元素时为空字典）。调用方用它建“频道名 → 节目列表”的回退索引。</summary>
    public static Dictionary<string, List<EpgProgram>> Parse(string xml, out Dictionary<string, string> channelDisplayNames)
    {
        var result = new Dictionary<string, List<EpgProgram>>(StringComparer.OrdinalIgnoreCase);
        channelDisplayNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(xml)) return result;

        try
        {
            using var reader = XmlReader.Create(new StringReader(xml), new XmlReaderSettings
            {
                IgnoreWhitespace = true,
                IgnoreComments = true,
                DtdProcessing = DtdProcessing.Ignore
            });

            while (reader.Read())
            {
                if (reader.NodeType != XmlNodeType.Element) continue;

                // &lt;channel id="cctv1"&gt;&lt;display-name&gt;CCTV-1 综合&lt;/display-name&gt;…：只收名字，
                // 不建节目；programme 仍按 channel 属性归组，顺序无关（调用方在解析完成后建索引）。
                if (reader.Name == "channel")
                {
                    using var channelSubtree = reader.ReadSubtree();
                    var cel = (XElement)XElement.Load(channelSubtree);
                    var id = ((string?)cel.Attribute("id"))?.Trim() ?? "";
                    if (id.Length == 0) continue;
                    foreach (var dn in cel.Elements("display-name"))
                    {
                        var name = dn.Value?.Trim() ?? "";
                        if (name.Length > 0) channelDisplayNames.TryAdd(name, id);
                    }
                    continue;
                }

                if (reader.Name != "programme") continue;

                // 用 ReadSubtree 只加载当前 programme 子树，reader 自动移到下一个节点
                using var subtree = reader.ReadSubtree();
                var el = (XElement)XElement.Load(subtree);

                // v1.4.48：programme 的 channel 属性与 <channel id> 同口径 Trim——
                // id 侧一直 Trim、programme 侧没 Trim 时，带首尾空白的 channel
                //（如 channel=" cctv1 "）存进带空白的键，tvg-id 查找（M3uParser
                // 已 Trim）永远查不到，节目单静默丢失。
                var channelId = ((string?)el.Attribute("channel"))?.Trim() ?? "";
                if (channelId.Length == 0) continue;

                var startStr = (string?)el.Attribute("start") ?? "";
                var stopStr = (string?)el.Attribute("stop") ?? "";
                var start = ParseXmltvTime(startStr);
                var stop = ParseXmltvTime(stopStr);
                if (start == DateTime.MinValue) continue;
                // v1.4.50：stop 缺失/解析失败之外，stop<=start（源数据把结束写到开始之前
                // 或写成零时长）同样按缺失处理补 1 小时——旧实现原样保留，时间段显示
                // 成“13:00 - 12:00”，且该节目永远判不成“正在播放”。
                if (stop == DateTime.MinValue || stop <= start) stop = start.AddHours(1);

                // v1.4.52：title/desc/category 取第一个非空元素——XMLTV 允许同一节目带
                // 多个不同语言的 title（如 <title lang="en"></title><title lang="zh">新闻联播</title>），
                // 旧实现只看第一个，首个为空时整条节目被丢、desc/category 同理白丢。
                var title = FirstNonEmpty(el, "title") ?? "";
                if (title.Length == 0) continue;

                var prog = new EpgProgram
                {
                    ChannelId = channelId,
                    Title = title,
                    Description = FirstNonEmpty(el, "desc"),
                    Category = FirstNonEmpty(el, "category"),
                    Start = start,
                    Stop = stop
                };

                if (!result.TryGetValue(channelId, out var list))
                {
                    list = new List<EpgProgram>();
                    result[channelId] = list;
                }
                list.Add(prog);
            }

            foreach (var kv in result)
                kv.Value.Sort((a, b) => a.Start.CompareTo(b.Start));
        }
        catch (Exception ex)
        {
            // L4：畸形 XML 导致解析中途失败时，返回已解析的部分结果，但记一条日志
            //（仅异常类型与消息，不含 XML 内容），便于区分源问题与解析问题。
            AppLog.Error($"epg parse failed: {ex.GetType().Name}: {ex.Message}");
        }
        return result;
    }

    /// <summary>取同名子元素中第一个非空文本（已 Trim）；全空或不存在返回 null。</summary>
    private static string? FirstNonEmpty(XElement el, string name)
    {
        foreach (var child in el.Elements(name))
        {
            var value = child.Value?.Trim();
            if (!string.IsNullOrEmpty(value)) return value;
        }
        return null;
    }

    /// <summary>解析 XMLTV 时间格式：yyyyMMddHHmmss +ZZZZ（如 20260101120000 +0800），
    /// 偏移也接受 ISO 8601 冒号写法 +08:00 与 Z 后缀（UTC）。返回本地时间：有偏移时按偏移换算为本机本地时间（调用方 ShowEpgForChannel
    /// 用 DateTime.Now 比较、TimeRange 直接显示本地时间，口径须一致）；无偏移时原样返回墙钟时间。</summary>
    private static DateTime ParseXmltvTime(string s)
    {
        if (string.IsNullOrEmpty(s)) return DateTime.MinValue;
        s = s.Trim();

        try
        {
            // P6：用 ReadOnlySpan 切片 + int.Parse(span) 零分配解析，
            // 原 6 次 int.Parse(Substring) + 2 次偏移 Substring 全是短命字符串。
            ReadOnlySpan<char> span = s.AsSpan();
            // v1.4.51：XMLTV DTD 允许时间截断为初始子串（'YYYYMMDDhhmmss' 或其前缀，
            // 如 '200007281733' 无秒、'YYYYMMDDhh' 无分秒）——旧实现要求整段至少
            // 14 字符，12 位无秒时间整条节目被丢。现按前导数字位数取基长
            //（8/10/12/14），缺失的时/分/秒按 0；奇数位或不足 8 位仍视为本体畸形。
            var baseLen = 0;
            while (baseLen < span.Length && char.IsDigit(span[baseLen])) baseLen++;
            if (baseLen is not (8 or 10 or 12 or 14)) return DateTime.MinValue;
            var y = int.Parse(span[..4]);
            var mo = int.Parse(span.Slice(4, 2));
            var d = int.Parse(span.Slice(6, 2));
            var h = baseLen >= 10 ? int.Parse(span.Slice(8, 2)) : 0;
            var mi = baseLen >= 12 ? int.Parse(span.Slice(10, 2)) : 0;
            var se = baseLen >= 14 ? int.Parse(span.Slice(12, 2)) : 0;

            var dt = new DateTime(y, mo, d, h, mi, se, DateTimeKind.Unspecified);

            // 处理时区偏移 +ZZZZ。XMLTV 标准写法在偏移前有一个空格
            //（如 20260101120000 +0800），旧实现只认 s[14] 为 +/-，
            // 标准写法 s[14] 是空格导致偏移被静默丢弃；而无空格写法
            // 又把结果换算成 UTC，与调用方的本地时间比较口径不一。
            // 现统一跳过可选空格再读偏移，并换算为本地时间返回。
            var off = baseLen;
            if (off < span.Length && span[off] == ' ') off++;
            // Z 后缀（ISO 8601 的 UTC 标志，XMLTV DTD 称时间格式“loosely based on
            // ISO 8601”）：与 +0000 同义，须换算为本地时间。旧实现把 Z 当作无偏移
            // 墙钟处理，同一时刻与 +0000 写法相差一个本地时区偏移（上海差 8 小时），
            // “正在播放”判断随之错位。无偏移（既无 Z 也无 +/-）仍原样返回墙钟时间，
            // 该口径是第 2–3 轮既定约定，本轮不动。
            if (off < span.Length && span[off] == 'Z')
            {
                return new DateTimeOffset(dt, TimeSpan.Zero).LocalDateTime;
            }
            if (off < span.Length && (span[off] == '+' || span[off] == '-'))
            {
                // v1.4.50：偏移逐位校验后再换算——旧实现对截断/畸形偏移（如 +08:0）
                // 直接 int.Parse(":0") 抛错被外层 catch 成 MinValue，整条节目被丢；
                // 越界偏移（如 +2400、+1460）同样在 DateTimeOffset 构造时抛错丢节目。
                // 偏移读不出/不合法时按无偏移口径返回墙钟时间，节目保留（与无偏移
                // 既定约定一致），只有日期时间本体畸形才返回 MinValue。
                var sign = span[off] == '+' ? 1 : -1;
                if (TryParseOffset(span, off, sign, out var offset))
                    return new DateTimeOffset(dt, offset).LocalDateTime;
                return dt;
            }
            return dt;
        }
        catch { return DateTime.MinValue; }
    }

    /// <summary>解析时区偏移（v1.4.50）：接受 +ZZZZ 与冒号写法 +ZZ:ZZ，逐位校验数字
    /// 与范围（小时 ≤14、分钟 ≤59，且 +14 只许整点，与 DateTimeOffset 的合法范围一致）；
    /// 截断、非数字、越界一律返回 false，调用方按无偏移墙钟时间处理，不丢节目。</summary>
    private static bool TryParseOffset(ReadOnlySpan<char> span, int off, int sign, out TimeSpan offset)
    {
        offset = TimeSpan.Zero;
        // 小时两位：off+1、off+2 必须都在界内且为数字
        if (off + 3 > span.Length || !char.IsDigit(span[off + 1]) || !char.IsDigit(span[off + 2]))
            return false;
        var oh = (span[off + 1] - '0') * 10 + (span[off + 2] - '0');
        var miOff = off + 3;
        // 冒号写法 +08:00：冒号后必须紧跟两位数字，否则视为畸形偏移
        if (miOff < span.Length && span[miOff] == ':') miOff++;
        if (miOff + 2 > span.Length || !char.IsDigit(span[miOff]) || !char.IsDigit(span[miOff + 1]))
            return false;
        var om = (span[miOff] - '0') * 10 + (span[miOff + 1] - '0');
        if (oh > 14 || om > 59 || (oh == 14 && om != 0)) return false;
        offset = new TimeSpan(sign * oh, sign * om, 0);
        return true;
    }
}
