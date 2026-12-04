using TiviMateWin.Models;

namespace TiviMateWin.Services;

/// <summary>
/// 数字键换台的纯逻辑部分（V1.4 新增，便于 SelfTest 无界面验证）：
/// 输入缓冲长度限制、按频道号精确匹配、是否存在更长号码（决定是否可立即提交）。
/// UI 层只负责按键转发与 OSD 展示，不掺杂匹配规则。
/// </summary>
public static class DigitTuner
{
    public const int MaxDigits = 4;   // 频道号上限 9999，与列表规模匹配

    /// <summary>追加一位数字；超出上限丢弃最早一位（保留最近 MaxDigits 位），非数字字符原样返回。</summary>
    public static string AppendDigit(string buf, char d)
    {
        if (d < '0' || d > '9') return buf;
        buf += d;
        return buf.Length > MaxDigits ? buf[^MaxDigits..] : buf;
    }

    /// <summary>按频道号精确匹配；缓冲非纯数字或越界时返回 null。</summary>
    public static ChannelItem? Match(IEnumerable<ChannelItem> list, string buf)
    {
        if (buf.Length == 0 || !int.TryParse(buf, out var n)) return null;
        return list.FirstOrDefault(c => c.Number == n);
    }

    /// <summary>是否存在以当前输入为前缀的更大号码（如输入 "1" 时存在 ≥10 号）。
    /// 存在则不能立即提交（用户可能还想输入下一位），须等待超时。
    /// 深查第 1 轮：旧实现用 (n+1)*10 作下界，输入 "12" 时下界 130，
    /// 把已存在的 125 漏掉，误判为可立即提交。改为字符串前缀判定：
    /// 号码文本以输入开头且位数更多，即为更长号码。
    /// v1.4.49：前缀判定改用规范化数字文本（去掉前导零）——Match 按数值匹配，
    /// 输入 "01" 命中 1 号，但旧判定拿 "01" 做字符串前缀，10–19 号文本都不以
    /// "01" 开头，误判无更长号码而立即提交到 1 号，用户再按一位想去 12 号已晚；
    /// "05" 同理会抢先提交到 5 号。规范化后 "01" 按 "1" 判，与 Match 口径一致。</summary>
    public static bool HasLongerNumber(IEnumerable<ChannelItem> list, string buf)
    {
        if (buf.Length == 0 || !int.TryParse(buf, out var n)) return false;
        var prefix = n.ToString();
        return list.Any(c =>
        {
            var s = c.Number.ToString();
            return s.Length > prefix.Length && s.StartsWith(prefix, StringComparison.Ordinal);
        });
    }

    /// <summary>是否可立即提交（存在精确匹配且不存在更长号码）。
    /// P2：单次扫描同时算出精确匹配与更长前缀，旧实现 Match + HasLongerNumber
    /// 各扫一遍、HasLongerNumber 内每个号码还 ToString 两次。
    /// v1.4.49：更长判定与 HasLongerNumber 同口径用规范化文本，前导零输入
    ///（"01"/"05"）不再抢先提交。</summary>
    public static bool ShouldCommit(IEnumerable<ChannelItem> list, string buf)
    {
        if (buf.Length == 0 || !int.TryParse(buf, out var n)) return false;
        var prefix = n.ToString();
        var exact = false;
        foreach (var c in list)
        {
            if (c.Number == n)
            {
                // 与 n 相等的号码文本即规范化文本本身，不可能更长
                exact = true;
            }
            else
            {
                var s = c.Number.ToString();
                if (s.Length > prefix.Length && s.StartsWith(prefix, StringComparison.Ordinal)) return false;
            }
        }
        return exact;
    }
}
