using TiviMateWin.Services;
using Xunit;

namespace TiviMateWin.Tests;

/// <summary>EPG 源地址提取测试（v1.4.60 从 MainWindow 抽出纯逻辑后补）：
/// 单引号值、等号两侧空白、url-tvg 为空回落 x-tvg-url 三种写法旧实现都取不到，
/// 节目单静默缺失；既有口径（url-tvg 优先、前导空行、无引号截断）保持不变。</summary>
public class EpgUrlExtractorTests
{
    private const string Url = "http://epg.example.com/epg.xml";

    [Theory]
    [InlineData("#EXTM3U url-tvg=\"" + Url + "\"\n#EXTINF:-1,A\nhttp://a.m3u8")]
    [InlineData("\n\n#EXTM3U url-tvg=\"" + Url + "\"\n#EXTINF:-1,A\nhttp://a.m3u8")]
    [InlineData("#EXTM3U x-tvg-url=\"" + Url + "\"\n#EXTINF:-1,A\nhttp://a.m3u8")]
    [InlineData("#EXTM3U url-tvg=" + Url + " x-tvg-url=\"http://x\"\n#EXTINF:-1,A\nhttp://a.m3u8")]
    // v1.4.60 新增三种写法
    [InlineData("#EXTM3U url-tvg='" + Url + "'\n#EXTINF:-1,A\nhttp://a.m3u8")]
    [InlineData("#EXTM3U x-tvg-url='" + Url + "'\n#EXTINF:-1,A\nhttp://a.m3u8")]
    [InlineData("#EXTM3U url-tvg = \"" + Url + "\"\n#EXTINF:-1,A\nhttp://a.m3u8")]
    [InlineData("#EXTM3U url-tvg=\"\" x-tvg-url=\"" + Url + "\"\n#EXTINF:-1,A\nhttp://a.m3u8")]
    public void Extract_KnownForms_ReturnsUrl(string m3u)
    {
        Assert.Equal(Url, EpgUrlExtractor.Extract(m3u));
    }

    [Fact]
    public void Extract_BothPresent_UrlTvgWins()
    {
        Assert.Equal(Url, EpgUrlExtractor.Extract(
            "#EXTM3U x-tvg-url=\"http://x\" url-tvg=\"" + Url + "\"\n#EXTINF:-1,A\nhttp://a.m3u8"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("\n\n")]
    [InlineData("#EXTM3U\n#EXTINF:-1,A\nhttp://a.m3u8")]
    [InlineData("#EXTM3U url-tvg=\"\"\n#EXTINF:-1,A\nhttp://a.m3u8")]
    public void Extract_MissingOrEmpty_ReturnsNull(string m3u)
    {
        Assert.Null(EpgUrlExtractor.Extract(m3u));
    }
}
