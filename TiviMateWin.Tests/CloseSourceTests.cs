using TiviMateWin.Services;
using Xunit;

namespace TiviMateWin.Tests;

/// <summary>关闭来源推断测试（v1.4.43）：点关闭/Alt+F4 是 SC_CLOSE 后跟 WM_CLOSE，
/// 不能被后来的 WM_CLOSE 覆盖；外部直接发 WM_CLOSE 单独记；关机/注销单独记。</summary>
public class CloseSourceTests
{
    private const int WmClose = 0x0010;
    private const int WmQueryEndSession = 0x0011;
    private const int WmEndSession = 0x0016;
    private const int WmSysCommand = 0x0112;
    private const long ScClose = 0xF060;

    [Fact]
    public void SysCommandClose_IsUserOrSystemCloseCommand()
    {
        Assert.Equal(CloseSource.SysCommandClose,
            CloseSource.FromMessage(WmSysCommand, ScClose, CloseSource.Unknown));
    }

    [Fact]
    public void WmCloseAfterSysCommandClose_DoesNotOverwrite()
    {
        var source = CloseSource.FromMessage(WmSysCommand, ScClose, CloseSource.Unknown);
        Assert.Equal(CloseSource.SysCommandClose,
            CloseSource.FromMessage(WmClose, 0, source));
    }

    [Fact]
    public void DirectWmClose_IsExternalCloseRequest()
    {
        Assert.Equal(CloseSource.WmClose,
            CloseSource.FromMessage(WmClose, 0, CloseSource.Unknown));
    }

    [Fact]
    public void SessionEndingMessages_AreRecorded()
    {
        Assert.Equal(CloseSource.SessionEndingQuery,
            CloseSource.FromMessage(WmQueryEndSession, 0, CloseSource.Unknown));
        Assert.Equal(CloseSource.SessionEnding,
            CloseSource.FromMessage(WmEndSession, 1, CloseSource.SessionEndingQuery));
    }

    [Fact]
    public void UnrelatedMessage_KeepsCurrent()
    {
        Assert.Equal(CloseSource.Unknown,
            CloseSource.FromMessage(0x0200, 0, CloseSource.Unknown));
        Assert.Equal(CloseSource.WmClose,
            CloseSource.FromMessage(WmSysCommand, 0xF010, CloseSource.WmClose));
    }
}
