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
}
