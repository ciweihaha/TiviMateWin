using TiviMateWin.Services;
using Xunit;

namespace TiviMateWin.Tests;

/// <summary>空格键暂停/继续测试（v1.4.34）：直播/点播都按空格暂停、再按继续；
/// 没播放器时不触发；焦点在搜索框等输入控件上时空格是打字，不抢。</summary>
public class PlaybackHotkeysTests
{
    [Fact]
    public void Space_WithPlayerAndNormalFocus_Toggles()
    {
        Assert.True(PlaybackHotkeys.ShouldTogglePauseOnSpace(true, false));
    }

    [Fact]
    public void Space_WithoutPlayer_NeverToggles()
    {
        Assert.False(PlaybackHotkeys.ShouldTogglePauseOnSpace(false, false));
        Assert.False(PlaybackHotkeys.ShouldTogglePauseOnSpace(false, true));
    }

    [Fact]
    public void Space_InTextInput_DoesNotToggle()
    {
        // 焦点在搜索框/下拉框/菜单里：空格是打字，不能抢去暂停。
        Assert.False(PlaybackHotkeys.ShouldTogglePauseOnSpace(true, true));
    }

    [Fact]
    public void Space_WithModifiers_DoesNotToggle()
    {
        // v1.4.72：Ctrl/Shift/Alt+空格不是暂停快捷键（输入法切换等系统组合不误暂停）。
        Assert.False(PlaybackHotkeys.ShouldTogglePauseOnSpace(true, false, hasModifiers: true));
        Assert.True(PlaybackHotkeys.ShouldTogglePauseOnSpace(true, false, hasModifiers: false));
    }

    [Fact]
    public void TogglePaused_FlipsState()
    {
        Assert.True(PlaybackHotkeys.TogglePaused(false));
        Assert.False(PlaybackHotkeys.TogglePaused(true));
    }

    [Fact]
    public void TogglePaused_Twice_ReturnsToOriginal()
    {
        Assert.False(PlaybackHotkeys.TogglePaused(PlaybackHotkeys.TogglePaused(false)));
        Assert.True(PlaybackHotkeys.TogglePaused(PlaybackHotkeys.TogglePaused(true)));
    }

    // ---- 回车语义（v1.4.44）：已在播不重播，暂停只恢复，已停/出错可重试 ----

    [Fact]
    public void Enter_OtherChannel_Plays()
    {
        Assert.Equal(PlaybackHotkeys.EnterAction.Play,
            PlaybackHotkeys.DecideEnter(selectionIsCurrent: false, isPaused: false, isPlayingOrBuffering: true));
        Assert.Equal(PlaybackHotkeys.EnterAction.Play,
            PlaybackHotkeys.DecideEnter(selectionIsCurrent: false, isPaused: true, isPlayingOrBuffering: false));
    }

    [Fact]
    public void Enter_CurrentPlaying_DoesNothing()
    {
        // 选中台就是当前台且正在播/缓冲：回车不拆流重连（v1.4.43 实测会多播一次）。
        Assert.Equal(PlaybackHotkeys.EnterAction.None,
            PlaybackHotkeys.DecideEnter(selectionIsCurrent: true, isPaused: false, isPlayingOrBuffering: true));
    }

    [Fact]
    public void Enter_CurrentPaused_Resumes()
    {
        Assert.Equal(PlaybackHotkeys.EnterAction.Resume,
            PlaybackHotkeys.DecideEnter(selectionIsCurrent: true, isPaused: true, isPlayingOrBuffering: false));
    }

    [Fact]
    public void Enter_CurrentStoppedOrError_Retries()
    {
        // 当前台已停/出错（非暂停、非播放/缓冲）：回车仍可重试，不堵死手动恢复。
        Assert.Equal(PlaybackHotkeys.EnterAction.Play,
            PlaybackHotkeys.DecideEnter(selectionIsCurrent: true, isPaused: false, isPlayingOrBuffering: false));
    }

    // ---- 鼠标播台（v1.4.47）：双击/搜索单击与回车共用 DecideEnter 判定 ----

    [Fact]
    public void MousePlay_CurrentPlaying_DoesNotRestart()
    {
        // 双击/搜索单击正在播的台：不拆流重连（旧鼠标路径无条件 PlayAsync 会重播）。
        Assert.Equal(PlaybackHotkeys.EnterAction.None,
            PlaybackHotkeys.DecideEnter(selectionIsCurrent: true, isPaused: false, isPlayingOrBuffering: true));
    }

    [Fact]
    public void MousePlay_CurrentPausedOrStopped_ResumesOrRetries()
    {
        // 暂停时鼠标点当前台只恢复；已停/出错时仍可重试，不堵死手动恢复。
        Assert.Equal(PlaybackHotkeys.EnterAction.Resume,
            PlaybackHotkeys.DecideEnter(selectionIsCurrent: true, isPaused: true, isPlayingOrBuffering: false));
        Assert.Equal(PlaybackHotkeys.EnterAction.Play,
            PlaybackHotkeys.DecideEnter(selectionIsCurrent: true, isPaused: false, isPlayingOrBuffering: false));
    }

    // ---- 选中同步（v1.4.44）：换台才同步，同台重连与列表外台不同步 ----

    [Fact]
    public void SyncSelection_ChannelChangedInView_Syncs()
    {
        Assert.True(PlaybackHotkeys.ShouldSyncSelectionToPlaying("http://a/1.m3u8", "http://a/2.m3u8", newItemInView: true));
        // 首次播放（无上一台）也同步。
        Assert.True(PlaybackHotkeys.ShouldSyncSelectionToPlaying(null, "http://a/1.m3u8", newItemInView: true));
    }

    [Fact]
    public void SyncSelection_SameChannelReconnect_DoesNotSync()
    {
        Assert.False(PlaybackHotkeys.ShouldSyncSelectionToPlaying("http://a/1.m3u8", "http://a/1.m3u8", newItemInView: true));
    }

    [Fact]
    public void FullscreenKey_WithModifiers_DoesNotHandle()
    {
        // v1.4.73：Ctrl/Alt+F11、Shift/Ctrl+Esc 不是全屏快捷键，不误切/误退全屏。
        Assert.True(PlaybackHotkeys.ShouldHandleFullscreenKey(hasModifiers: false));
        Assert.False(PlaybackHotkeys.ShouldHandleFullscreenKey(hasModifiers: true));
    }

    [Fact]
    public void SyncSelection_NotInView_DoesNotSync()
    {
        // 网盘文件等不在列表里的台：不同步，不清空列表选中。
        Assert.False(PlaybackHotkeys.ShouldSyncSelectionToPlaying("http://a/1.m3u8", "http://a/2.m3u8", newItemInView: false));
        Assert.False(PlaybackHotkeys.ShouldSyncSelectionToPlaying(null, "http://a/1.m3u8", newItemInView: false));
    }
}
