namespace TiviMateWin.Services;

/// <summary>
/// 主窗口关闭来源的纯逻辑（v1.4.43）：只根据 Win32 消息推断关闭请求从哪来，
/// 供 Window_Closing 记日志用。背景：笔记本上出现过三次日志只有 exit 的干净退出，
/// 代码里 exit 只在 Window_Closing 写，说明是收到关闭请求而不是崩溃；但当时日志
/// 分不清是用户点关闭、系统关机，还是外部程序发 WM_CLOSE。这里把来源记下来，
/// 下次再出现时能直接定位。只观察、不拦截任何消息。
/// </summary>
public static class CloseSource
{
    public const string Unknown = "unknown";
    public const string SysCommandClose = "syscommand-close";
    public const string WmClose = "wm-close";
    public const string SessionEndingQuery = "session-ending-query";
    public const string SessionEnding = "session-ending";
    public const string HardwareDecodeFallback = "hardware-decode-fallback-restart";

    private const int WmCloseMessage = 0x0010;
    private const int WmQueryEndSession = 0x0011;
    private const int WmEndSession = 0x0016;
    private const int WmSysCommand = 0x0112;
    private const long ScClose = 0xF060;

    /// <summary>
    /// 根据一条窗口消息更新关闭来源。点关闭按钮/Alt+F4 先来 WM_SYSCOMMAND(SC_CLOSE)
    /// 再来 WM_CLOSE，后者不能覆盖前者；外部程序直接发 WM_CLOSE（CloseMainWindow、
    /// UIA 关闭、任务管理器结束任务的第一步）则记为 wm-close。
    /// </summary>
    public static string FromMessage(int message, long wParam, string current)
    {
        if (message == WmSysCommand && (wParam & 0xFFF0) == ScClose)
            return SysCommandClose;
        if (message == WmQueryEndSession)
            return SessionEndingQuery;
        if (message == WmEndSession)
            return SessionEnding;
        if (message == WmCloseMessage)
            return current == Unknown ? WmClose : current;
        return current;
    }
}
