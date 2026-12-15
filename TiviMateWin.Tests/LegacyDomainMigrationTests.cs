using TiviMateWin.Services;
using Xunit;

namespace TiviMateWin.Tests;

/// <summary>域名迁移：已存旧域名播放列表地址加载时改写新域名，其他地址不动。</summary>
public class LegacyDomainMigrationTests
{
    [Fact]
    public void LegacySubdomainUrlRewritten()
    {
        Assert.Equal(
            "https://live.ciweihaha.dpdns.org/live.m3u",
            AppConfig.MigrateLegacyDomain("https://live.ciweihaha.win/live.m3u"));
    }

    [Fact]
    public void NewDomainAndOtherUrlsUnchanged()
    {
        Assert.Equal(
            "https://live.ciweihaha.dpdns.org/live.m3u",
            AppConfig.MigrateLegacyDomain("https://live.ciweihaha.dpdns.org/live.m3u"));
        Assert.Equal(
            "https://example.com/live.m3u",
            AppConfig.MigrateLegacyDomain("https://example.com/live.m3u"));
        Assert.Equal("", AppConfig.MigrateLegacyDomain(""));
    }
}
