using System.Collections.Generic;
using TiviMateWin.Models;
using TiviMateWin.Services;
using Xunit;

namespace TiviMateWin.Tests;

/// <summary>数字键换台纯逻辑测试（v1.4.49 新增覆盖）：
/// 重点是前导零输入——Match 按数值匹配（"01" 命中 1 号），更长号码判定
/// 必须同口径按规范化数字判，否则 "01"/"05" 会误判无更长号码而立即提交，
/// 用户再按一位想去 12/52 号已晚。</summary>
public class DigitTunerTests
{
    private static readonly List<ChannelItem> List = new()
    {
        new() { Number = 1, Name = "CCTV-1", Url = "http://d1.m3u8" },
        new() { Number = 5, Name = "CCTV-5", Url = "http://d5.m3u8" },
        new() { Number = 12, Name = "CCTV-12", Url = "http://d12.m3u8" },
        new() { Number = 52, Name = "卫视52", Url = "http://d52.m3u8" },
        new() { Number = 125, Name = "卫视125", Url = "http://d125.m3u8" },
    };

    [Fact]
    public void HasLongerNumber_PlainPrefix()
    {
        Assert.True(DigitTuner.HasLongerNumber(List, "1"));
        Assert.True(DigitTuner.HasLongerNumber(List, "12"));
        Assert.False(DigitTuner.HasLongerNumber(List, "125"));
        Assert.False(DigitTuner.HasLongerNumber(List, "9"));
    }

    [Fact]
    public void HasLongerNumber_LeadingZero_UsesNumericPrefix()
    {
        // "01" 数值上是 1，后面还能接出 12/125，不得误判无更长号码。
        Assert.True(DigitTuner.HasLongerNumber(List, "01"));
        Assert.True(DigitTuner.HasLongerNumber(List, "05"));
        Assert.True(DigitTuner.HasLongerNumber(List, "012"));
        Assert.False(DigitTuner.HasLongerNumber(List, "0125"));
    }

    [Fact]
    public void ShouldCommit_LeadingZero_DoesNotCommitEarly()
    {
        Assert.False(DigitTuner.ShouldCommit(List, "01"));   // 还能去 12/125
        Assert.False(DigitTuner.ShouldCommit(List, "05"));   // 还能去 52
        Assert.True(DigitTuner.ShouldCommit(List, "0125"));  // 已无更长号码
        Assert.True(DigitTuner.ShouldCommit(List, "52"));
    }

    [Fact]
    public void Match_LeadingZero_MatchesNumerically()
    {
        Assert.Equal("CCTV-12", DigitTuner.Match(List, "012")?.Name);
        Assert.Null(DigitTuner.Match(List, "0"));
    }
}
