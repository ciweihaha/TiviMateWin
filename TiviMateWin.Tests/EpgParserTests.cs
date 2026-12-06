using TiviMateWin.Services;
using Xunit;

namespace TiviMateWin.Tests;

/// <summary>EPG 解析测试（v1.4.48 起进单元测试）：此前 EpgParser 只在 SelfTest 里覆盖，
/// 单元测试工程没有链接它。本轮修复 programme 的 channel 属性未 Trim 的口径不一致——
/// <channel id> 一直 Trim、programme 侧没 Trim 时，带首尾空白的 channel（如
/// channel=" cctv1 "）存进带空白的键，tvg-id 查找（M3uParser 已 Trim）永远查不到，
/// 节目单静默丢失。测试同时钉住既有口径：id 大小写不敏感、display-name 回退、
/// 无 channel 元素兼容、空输入返回空表。</summary>
public class EpgParserTests
{
    private const string Programme =
        "<programme start=\"20260101120000 +0800\" stop=\"20260101130000 +0800\" channel=\"{0}\"><title>新闻联播</title></programme>";

    [Fact]
    public void PaddedChannelAttribute_MatchesTrimmedId()
    {
        var epg = EpgParser.Parse($"<tv>{string.Format(Programme, " cctv1 ")}</tv>");
        Assert.True(epg.TryGetValue("cctv1", out var list));
        Assert.Single(list);
        Assert.Equal("新闻联播", list[0].Title);
        Assert.Equal("cctv1", list[0].ChannelId);
    }

    [Fact]
    public void WhitespaceOnlyChannel_IsSkipped()
    {
        var epg = EpgParser.Parse($"<tv>{string.Format(Programme, "  ")}</tv>");
        Assert.Empty(epg);
    }

    [Fact]
    public void ChannelIdLookup_IsCaseInsensitive()
    {
        var epg = EpgParser.Parse($"<tv>{string.Format(Programme, "CCTV1")}</tv>");
        Assert.True(epg.TryGetValue("cctv1", out var list));
        Assert.Single(list);
    }

    [Fact]
    public void DisplayNames_MapToChannelId()
    {
        var xml = "<tv><channel id=\"cctv1\"><display-name>CCTV-1 综合</display-name></channel>" +
                  string.Format(Programme, "cctv1") + "</tv>";
        var epg = EpgParser.Parse(xml, out var names);
        Assert.True(names.TryGetValue("CCTV-1 综合", out var id));
        Assert.Equal("cctv1", id);
        Assert.True(epg.ContainsKey("cctv1"));
    }

    [Fact]
    public void NoChannelElement_ParsesProgrammesWithEmptyNameTable()
    {
        var epg = EpgParser.Parse($"<tv>{string.Format(Programme, "cctv1")}</tv>", out var names);
        Assert.Single(epg);
        Assert.Empty(names);
    }

    [Fact]
    public void EmptyInput_ReturnsEmpty()
    {
        Assert.Empty(EpgParser.Parse(""));
        Assert.Empty(EpgParser.Parse("   "));
    }

    // v1.4.50：畸形/越界时区偏移不再丢节目——旧实现对 +08:0 直接 int.Parse(":0")
    // 抛错成 MinValue 整条跳过，+2400 在 DateTimeOffset 构造时抛错同样丢节目；
    // 现在偏移读不出就按无偏移墙钟时间保留节目。
    [Theory]
    [InlineData("20260101120000 +08:0")]   // 冒号后只有一位数字（截断）
    [InlineData("20260101120000 +2400")]   // 小时越界
    [InlineData("20260101120000 +1460")]   // 分钟越界
    [InlineData("20260101120000 +08")]     // 只有小时（截断）
    public void MalformedOffset_KeepsProgrammeAsWallClock(string start)
    {
        var xml = $"<tv><programme start=\"{start}\" stop=\"20260101130000\" channel=\"cctv1\"><title>新闻联播</title></programme></tv>";
        var epg = EpgParser.Parse(xml);
        Assert.True(epg.TryGetValue("cctv1", out var list));
        Assert.Single(list);
        Assert.Equal(new DateTime(2026, 1, 1, 12, 0, 0), list[0].Start);
    }

    [Fact]
    public void ValidColonOffset_StillConverts()
    {
        // +08:00 的 12:00 换算为 UTC 是 04:00；与 +0800 写法结果一致即为换算生效
        //（本地时区无关：两种写法必须给出同一时刻）。
        var colon = EpgParser.Parse("<tv><programme start=\"20260101120000 +08:00\" stop=\"20260101130000 +08:00\" channel=\"cctv1\"><title>新闻联播</title></programme></tv>");
        var plain = EpgParser.Parse("<tv><programme start=\"20260101120000 +0800\" stop=\"20260101130000 +0800\" channel=\"cctv1\"><title>新闻联播</title></programme></tv>");
        Assert.Equal(plain["cctv1"][0].Start, colon["cctv1"][0].Start);
        Assert.Equal(plain["cctv1"][0].Stop, colon["cctv1"][0].Stop);
    }

    // v1.4.50：stop<=start（结束写到开始之前/零时长）按缺失处理补 1 小时，
    // 不再原样保留成“13:00 - 12:00”且永远判不成正在播放。
    [Theory]
    [InlineData("20260101120000", "20260101110000")]  // 结束早于开始
    [InlineData("20260101120000", "20260101120000")]  // 零时长
    public void StopNotAfterStart_FallsBackToOneHour(string start, string stop)
    {
        var xml = $"<tv><programme start=\"{start}\" stop=\"{stop}\" channel=\"cctv1\"><title>新闻联播</title></programme></tv>";
        var epg = EpgParser.Parse(xml);
        var prog = Assert.Single(epg["cctv1"]);
        Assert.Equal(prog.Start.AddHours(1), prog.Stop);
    }

    // v1.4.51：XMLTV DTD 允许时间截断为初始子串（无秒 12 位、无分秒 10 位、
    // 仅日期 8 位，缺失部分按 0）——旧实现要求至少 14 字符，截断时间整条丢节目。
    [Theory]
    [InlineData("202601011200", 12, 0, 0)]   // 无秒
    [InlineData("2026010112", 12, 0, 0)]     // 无分秒
    [InlineData("20260101", 0, 0, 0)]        // 仅日期（零点）
    public void TruncatedTime_KeepsProgramme(string start, int hour, int minute, int second)
    {
        var xml = $"<tv><programme start=\"{start}\" stop=\"20260101130000\" channel=\"cctv1\"><title>新闻联播</title></programme></tv>";
        var epg = EpgParser.Parse(xml);
        var prog = Assert.Single(epg["cctv1"]);
        Assert.Equal(new DateTime(2026, 1, 1, hour, minute, second), prog.Start);
    }

    [Fact]
    public void TruncatedTimeWithOffset_ConvertsLikeFullForm()
    {
        // 12 位无秒 + 偏移须与 14 位完整写法给出同一时刻（本地时区无关）。
        var truncated = EpgParser.Parse("<tv><programme start=\"202601011200 +0800\" stop=\"202601011300 +0800\" channel=\"cctv1\"><title>新闻联播</title></programme></tv>");
        var full = EpgParser.Parse("<tv><programme start=\"20260101120000 +0800\" stop=\"20260101130000 +0800\" channel=\"cctv1\"><title>新闻联播</title></programme></tv>");
        Assert.Equal(full["cctv1"][0].Start, truncated["cctv1"][0].Start);
        Assert.Equal(full["cctv1"][0].Stop, truncated["cctv1"][0].Stop);
    }

    // v1.4.52：多语言 title 首个为空时旧实现整条丢节目——XMLTV 允许同一节目带
    // 多个 title，须取第一个非空的；desc/category 同口径。
    [Fact]
    public void EmptyFirstTitle_FallsBackToNextTitle()
    {
        var xml = "<tv><programme start=\"20260101120000 +0800\" stop=\"20260101130000 +0800\" channel=\"cctv1\">" +
                  "<title lang=\"en\"></title><title lang=\"zh\">新闻联播</title>" +
                  "<desc>  </desc><desc>晚间新闻</desc><category></category><category>新闻</category>" +
                  "</programme></tv>";
        var prog = Assert.Single(EpgParser.Parse(xml)["cctv1"]);
        Assert.Equal("新闻联播", prog.Title);
        Assert.Equal("晚间新闻", prog.Description);
        Assert.Equal("新闻", prog.Category);
    }

    [Fact]
    public void AllTitlesEmpty_StillDropped()
    {
        var xml = "<tv><programme start=\"20260101120000 +0800\" stop=\"20260101130000 +0800\" channel=\"cctv1\">" +
                  "<title></title><title>  </title></programme></tv>";
        Assert.Empty(EpgParser.Parse(xml));
    }

    [Fact]
    public void OddLengthTime_IsStillDropped()
    {
        // 11 位（奇数位截断）不是合法初始子串，本体畸形仍整条丢弃。
        var xml = "<tv><programme start=\"20260101120\" stop=\"20260101130000\" channel=\"cctv1\"><title>新闻联播</title></programme></tv>";
        Assert.Empty(EpgParser.Parse(xml));
    }
}
