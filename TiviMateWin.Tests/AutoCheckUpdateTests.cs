using TiviMateWin.Services;
using Xunit;

namespace TiviMateWin.Tests;

/// <summary>自动检测更新（v1.4.57）：默认开关、启动检测门、状态栏提示门。
/// 配置落盘 round-trip 走 AppConfig 属性初始化器（与 HardwareDecode/UseLocalProxy
/// 同机制：JSON 缺字段时初始化器默认值生效），此处只测纯逻辑层。</summary>
public class AutoCheckUpdateTests
{
    [Fact]
    public void DefaultAutoCheckUpdate_IsTrue()
    {
        Assert.True(UpdateChecker.DefaultAutoCheckUpdate);
    }

    [Fact]
    public void ShouldAutoCheck_RespectsSwitch()
    {
        Assert.True(UpdateChecker.ShouldAutoCheck(true));
        Assert.False(UpdateChecker.ShouldAutoCheck(false));
    }

    [Fact]
    public void ShouldShowUpdateBadge_OnlyWhenEnabledAndNewer()
    {
        var newer = new UpdateChecker.CheckResult("v1.4.58", true, null);
        var latest = new UpdateChecker.CheckResult("v1.4.57", false, null);
        var failed = new UpdateChecker.CheckResult(null, false, "检查失败（网络不通），稍后再试");

        Assert.True(UpdateChecker.ShouldShowUpdateBadge(true, newer));
        // 开关关着：就算传进来一个有新版的结果也不露（启动不检测就不会有结果，防御性再判一次）。
        Assert.False(UpdateChecker.ShouldShowUpdateBadge(false, newer));
        Assert.False(UpdateChecker.ShouldShowUpdateBadge(true, latest));
        Assert.False(UpdateChecker.ShouldShowUpdateBadge(true, failed));
        Assert.False(UpdateChecker.ShouldShowUpdateBadge(false, latest));
    }
}
