using TiviMateWin.Services;
using Xunit;

namespace TiviMateWin.Tests;

/// <summary>频道搜索匹配测试（v1.4.33）：修旧版"搜索不好用"——纯数字搜不到台号、
/// CCTV1/央视一套这类别名搜不到、"央视"搜不到。空 query 全匹配。</summary>
public class ChannelSearchTests
{
    [Fact]
    public void ChineseName_SubstringMatches()
    {
        Assert.True(ChannelSearch.Matches("湖南卫视", "卫视频道", 31, "湖南"));
        Assert.True(ChannelSearch.Matches("凤凰中文", "其他地区直播", 51, "凤凰"));
        Assert.True(ChannelSearch.Matches("CCTV综合", "央视频道", 1, "央视"));
        Assert.True(ChannelSearch.Matches("CCTV财经", "央视频道", 2, "央视"));
        Assert.False(ChannelSearch.Matches("湖南卫视", "卫视频道", 31, "央视"));
    }

    [Theory]
    [InlineData("BBC 新闻", "BBC")]
    [InlineData("BBC 新闻", "bbc")]
    [InlineData("CNN International", "CNN")]
    [InlineData("CNN International", "cnn")]
    public void EnglishName_CaseInsensitiveMatches(string name, string q)
    {
        Assert.True(ChannelSearch.Matches(name, "其他地区直播", 56, q));
        Assert.False(ChannelSearch.Matches("CCTV综合", "央视频道", 1, "BBC"));
        Assert.False(ChannelSearch.Matches("BBC 新闻", "其他地区直播", 56, "CNN"));
    }

    [Theory]
    [InlineData("1", 1, true)]
    [InlineData("1", 2, false)]
    [InlineData("50", 50, true)]
    [InlineData("8", 8, true)]
    public void PureDigits_MatchChannelNumberOnly(string q, int number, bool expected)
    {
        // "8" 只按台号 8 匹配，不混进名字里的数字：CCTV8K超高清（台号 18 之类）不应命中。
        Assert.Equal(expected, ChannelSearch.Matches("CCTV8K超高清", "央视频道", number, q));
    }

    [Fact]
    public void PureDigits_DoesNotMatchNameContainingDigit()
    {
        Assert.False(ChannelSearch.Matches("CCTV8K超高清", "央视频道", 18, "8"));
        Assert.False(ChannelSearch.Matches("CCTV8K超高清", "央视频道", 56, "8"));
    }

    [Theory]
    [InlineData("CCTV1", "CCTV综合")]
    [InlineData("CCTV-1", "CCTV综合")]
    [InlineData("CCTV 1", "CCTV综合")]
    [InlineData("cctv1", "CCTV综合")]
    [InlineData("CCTV5+", "CCTV体育赛事")]
    [InlineData("CCTV13", "CCTV新闻")]
    [InlineData("央视1", "CCTV综合")]
    [InlineData("央视一套", "CCTV综合")]
    [InlineData("央视1套", "CCTV综合")]
    [InlineData("央视十三套", "CCTV新闻")]
    [InlineData("央视十七套", "CCTV农业农村")]
    public void CctvAlias_ExpandsToChineseName(string q, string expected)
    {
        Assert.Equal(expected, ChannelSearch.ExpandCctvAlias(q));
        Assert.True(ChannelSearch.Matches(expected, "央视频道", 1, q));
    }

    // v1.4.50：“CCTV体育”是“CCTV体育赛事”的前缀，裸子串会让搜 CCTV5 把 5+ 也搜出来；
    // 别名按台名命中的最长目标判定，CCTV5 只命中体育、CCTV5+ 只命中体育赛事。
    [Fact]
    public void CctvAlias_SportsPrefix_DoesNotCrossMatch()
    {
        Assert.True(ChannelSearch.Matches("CCTV体育", "央视频道", 5, "CCTV5"));
        Assert.False(ChannelSearch.Matches("CCTV体育赛事", "央视频道", 6, "CCTV5"));
        Assert.True(ChannelSearch.Matches("CCTV体育赛事", "央视频道", 6, "CCTV5+"));
        Assert.False(ChannelSearch.Matches("CCTV体育", "央视频道", 5, "CCTV5+"));
        // 带后缀的台名仍命中对应编号
        Assert.True(ChannelSearch.Matches("CCTV体育 HD", "央视频道", 5, "CCTV5"));
        Assert.False(ChannelSearch.Matches("CCTV体育赛事 HD", "央视频道", 6, "CCTV5"));
        // 中文套数写法同口径
        Assert.False(ChannelSearch.Matches("CCTV体育赛事", "央视频道", 6, "央视五套"));
    }

    // v1.4.52：源把台名写成字面编号（CCTV-1 综合）时，中文目标判定恒假、普通子串
    // 也因连字符对不上，搜 CCTV1 整台搜不到；补字面编号判定，编号后防串（1 不串 15、5 不串 5+）。
    [Fact]
    public void CctvAlias_LiteralNumberedName_Matches()
    {
        Assert.True(ChannelSearch.Matches("CCTV-1 综合", "央视频道", 1, "CCTV1"));
        Assert.True(ChannelSearch.Matches("CCTV1", "央视频道", 1, "CCTV-1"));
        Assert.True(ChannelSearch.Matches("CCTV 13 新闻", "央视频道", 13, "央视十三套"));
        Assert.True(ChannelSearch.Matches("CCTV-5+ 体育赛事", "央视频道", 6, "CCTV5+"));
        // 防串：编号后紧跟数字或 '+' 不算命中
        Assert.False(ChannelSearch.Matches("CCTV15 音乐", "央视频道", 15, "CCTV1"));
        Assert.False(ChannelSearch.Matches("CCTV-5+ 体育赛事", "央视频道", 6, "CCTV5"));
        Assert.True(ChannelSearch.Matches("CCTV15 音乐", "央视频道", 15, "CCTV15"));
    }

    // v1.4.60：编号带前导零的写法（CCTV01 / CCTV-05 / 央视01套）与源里台名带
    // 前导零（CCTV-01 综合）都应认——旧实现编号原样查表，"01" 不在表里别名展开
    // 返回 null、字面判定也对不上，整台搜不到（数字键与纯数字搜索早已认前导零）。
    [Fact]
    public void CctvAlias_LeadingZeroNumber_Matches()
    {
        Assert.True(ChannelSearch.Matches("CCTV综合", "央视频道", 1, "CCTV01"));
        Assert.True(ChannelSearch.Matches("CCTV体育", "央视频道", 5, "CCTV-05"));
        Assert.True(ChannelSearch.Matches("CCTV综合", "央视频道", 1, "央视01套"));
        Assert.True(ChannelSearch.Matches("CCTV-01 综合", "央视频道", 1, "CCTV1"));
        Assert.True(ChannelSearch.Matches("CCTV05 体育", "央视频道", 5, "CCTV5"));
        // 防串不变：CCTV01 不能串到 CCTV15，CCTV05 不能串到 5+
        Assert.False(ChannelSearch.Matches("CCTV15 音乐", "央视频道", 15, "CCTV01"));
        Assert.False(ChannelSearch.Matches("CCTV体育赛事", "央视频道", 6, "CCTV05"));
    }

    [Fact]
    public void CctvAlias_NonCctv_ReturnsNull()
    {
        Assert.Null(ChannelSearch.ExpandCctvAlias("湖南"));
        Assert.Null(ChannelSearch.ExpandCctvAlias("BBC"));
        Assert.Null(ChannelSearch.ExpandCctvAlias("CCTV99"));
    }

    [Fact]
    public void EmptyQuery_MatchesAll()
    {
        Assert.True(ChannelSearch.Matches("CCTV综合", "央视频道", 1, ""));
        Assert.True(ChannelSearch.Matches("湖南卫视", "卫视频道", 31, "  "));
    }

    [Fact]
    public void GroupSubstring_StillMatches()
    {
        Assert.True(ChannelSearch.Matches("湖南卫视", "卫视频道", 31, "卫视"));
        Assert.False(ChannelSearch.Matches("湖南卫视", "卫视频道", 31, "央视"));
    }
}
