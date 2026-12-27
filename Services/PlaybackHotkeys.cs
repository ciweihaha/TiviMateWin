namespace TiviMateWin.Services;

/// <summary>
/// 空格键暂停/继续的纯逻辑（v1.4.34，供 MainWindow 与测试共用）：
/// - 空格只在已有播放器、焦点不在输入类控件上时才切换暂停；
///   焦点在搜索框/下拉框/菜单里时空格是打字或菜单操作，不能抢。
/// - 暂停状态切换就是取反；真正的暂停/继续走 LibVLC 的 Pause/Play
///   （见 MainWindow.TogglePlayPause），这里只定"该不该切"和"切到哪边"。
/// </summary>
public static class PlaybackHotkeys
{
    /// <summary>空格键是否应切换暂停/继续。v1.4.72：带修饰键（Ctrl/Shift/Alt+空格）
    /// 不是暂停快捷键——旧判定不看修饰键，Ctrl+空格（输入法切换等系统组合）会误暂停。</summary>
    public static bool ShouldTogglePauseOnSpace(bool hasPlayer, bool focusIsTextInput, bool hasModifiers = false)
    {
        if (!hasPlayer || hasModifiers) return false;
        return !focusIsTextInput;
    }

    /// <summary>F11/Esc 全屏键是否应接管（v1.4.73）：只认无修饰键——旧判定不看
    /// 修饰键，Ctrl/Alt+F11、Shift/Ctrl+Esc 等组合会误切/误退全屏（v1.4.72
    /// 修空格/回车/音量键时漏了这两个）。</summary>
    public static bool ShouldHandleFullscreenKey(bool hasModifiers) => !hasModifiers;

    /// <summary>暂停状态切换：暂停→播放，播放→暂停。</summary>
    public static bool TogglePaused(bool isPaused) => !isPaused;

    /// <summary>回车键对选中频道的动作（v1.4.44）。</summary>
    public enum EnterAction
    {
        /// <summary>播放选中频道（切台，或当前台已停/出错时重试）。</summary>
        Play,
        /// <summary>选中台就是当前台且处于暂停：只恢复播放，不重建流。</summary>
        Resume,
        /// <summary>选中台就是当前台且正在播（或缓冲中）：什么都不做，不重播。</summary>
        None,
    }

    /// <summary>回车语义（v1.4.44）：选中台与当前台是同一台时，正在播就不重播
    /// （旧代码无条件 PlayAsync，回车会把正在播的台拆掉重连，实测日志多出一条 play）；
    /// 暂停时回车只恢复；当前台已停/出错（非暂停、非播放/缓冲）时回车仍可重试。
    /// 选中台不是当前台时照常切台播放。</summary>
    public static EnterAction DecideEnter(bool selectionIsCurrent, bool isPaused, bool isPlayingOrBuffering)
    {
        if (!selectionIsCurrent) return EnterAction.Play;
        if (isPaused) return EnterAction.Resume;
        return isPlayingOrBuffering ? EnterAction.None : EnterAction.Play;
    }

    /// <summary>播放提交后是否把列表选中同步到正在播的台（v1.4.44）：真正换了台
    /// （URL 变了）且新台在当前列表视图里时才同步——备用线路自动切换走 PlayAsync
    /// 但不改选中，旧代码选中停在失败台上，与在播高亮不一致，回车还会重播失败台。
    /// 同台重连/重试（URL 没变）不同步，不打扰用户正在浏览的选中位置；
    /// 网盘文件等不在列表里的台不同步（不清空列表选中）。</summary>
    public static bool ShouldSyncSelectionToPlaying(string? previousUrl, string newUrl, bool newItemInView)
    {
        if (!newItemInView) return false;
        return !string.Equals(previousUrl, newUrl, System.StringComparison.Ordinal);
    }
}
