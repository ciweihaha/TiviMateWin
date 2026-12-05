using TiviMateWin.Services;
using Xunit;

namespace TiviMateWin.Tests;

/// <summary>M3U 解析测试（v1.4.49 新增覆盖）：
/// tvg-logo 属性值与 group/tvg-id/名称同口径 Trim，带首尾空白的台标地址
/// 不得原样存入（LogoService 拿带空白地址请求会静默失败）。</summary>
public class M3uParserTests
{
    [Fact]
    public void Parse_LogoWithSurroundingWhitespace_IsTrimmed()
    {
        var list = M3uParser.Parse(
            "#EXTM3U\n#EXTINF:-1 tvg-logo=\" http://x.com/logo.png \" group-title=\"央视\",CCTV-1\nhttp://c.m3u8");
        Assert.Single(list);
        Assert.Equal("http://x.com/logo.png", list[0].Logo);
    }

    // v1.4.50：单引号属性值同样解析——旧正则只认双引号，单引号源的
    // 分组/logo/tvg-id 全丢。
    [Fact]
    public void Parse_SingleQuotedAttributes_AreRead()
    {
        var list = M3uParser.Parse(
            "#EXTM3U\n#EXTINF:-1 tvg-id='cctv1' tvg-logo='http://x.com/a.png' group-title='央视',CCTV-1\nhttp://c.m3u8");
        Assert.Single(list);
        Assert.Equal("cctv1", list[0].TvgId);
        Assert.Equal("http://x.com/a.png", list[0].Logo);
        Assert.Equal("央视", list[0].Group);
        Assert.Equal("CCTV-1", list[0].Name);
    }

    [Fact]
    public void Parse_SingleQuotedGroupWithComma_NameNotSplitInsideValue()
    {
        var list = M3uParser.Parse(
            "#EXTM3U\n#EXTINF:-1 group-title='央视,卫视',CCTV-2\nhttp://c2.m3u8");
        Assert.Single(list);
        Assert.Equal("央视,卫视", list[0].Group);
        Assert.Equal("CCTV-2", list[0].Name);
    }

    [Fact]
    public void Parse_NormalAttributes_Unchanged()
    {
        var list = M3uParser.Parse(
            "#EXTM3U\n#EXTINF:-1 tvg-id=\"cctv1\" tvg-logo=\"http://x.com/a.png\" group-title=\"央视\",CCTV-1\nhttp://c.m3u8");
        Assert.Single(list);
        Assert.Equal("cctv1", list[0].TvgId);
        Assert.Equal("http://x.com/a.png", list[0].Logo);
        Assert.Equal("央视", list[0].Group);
        Assert.Equal("CCTV-1", list[0].Name);
    }

    // v1.4.51：非 URL 杂行消费当前 EXTINF——旧实现只在 URL 命中时清 pending，
    // 杂行之后的裸 URL 会串上上一台的名称/分组/tvg-id。
    [Fact]
    public void Parse_InvalidLineBetweenExtinfAndUrl_DoesNotLeakPending()
    {
        var list = M3uParser.Parse(
            "#EXTM3U\n#EXTINF:-1 tvg-id=\"cctv1\" group-title=\"央视\",CCTV-1\nnot-a-url\nhttp://bare.m3u8");
        Assert.Single(list);
        Assert.Equal("http://bare.m3u8", list[0].Name);
        Assert.Equal("未分组", list[0].Group);
        Assert.Null(list[0].TvgId);
    }

    [Fact]
    public void Parse_InvalidLineThenNextChannel_KeepsNextChannelAttrs()
    {
        var list = M3uParser.Parse(
            "#EXTM3U\n#EXTINF:-1 tvg-id=\"cctv1\" group-title=\"央视\",CCTV-1\nrelative/path.m3u8\n#EXTINF:-1 tvg-id=\"cctv2\" group-title=\"央视\",CCTV-2\nhttp://c2.m3u8");
        Assert.Single(list);
        Assert.Equal("CCTV-2", list[0].Name);
        Assert.Equal("cctv2", list[0].TvgId);
    }
}
