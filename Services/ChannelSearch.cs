using System;
using System.Collections.Generic;

namespace TiviMateWin.Services;

/// <summary>
/// 频道搜索匹配（v1.4.33，纯逻辑）：名字/分组子串 + 台号 + 央视别名。
/// 修之前版本的问题：① 纯数字搜不到台号（只在名字里找数字，如搜 "1" 出空结果）；
/// ② "CCTV1"/"CCTV-1"/"CCTV 1"/"央视一套" 这类写法搜不到（源里名字是 "CCTV综合"
/// 这种中文后缀写法）；③ 分组选中后搜索被分组卡住（分组还是"央视频道"时搜"湖南"
/// 出空结果）——第 ③ 条由 ApplyFilter 在 query 非空时忽略分组来修，本文件只管单条匹配。
/// </summary>
public static class ChannelSearch
{
    // 央视官方编号 → 源里中文名（CCTV-1=综合 … CCTV-17=农业农村；5+ 是体育赛事）。
    private static readonly Dictionary<string, string> CctvNumberToName = new(StringComparer.OrdinalIgnoreCase)
    {
        ["1"] = "CCTV综合", ["2"] = "CCTV财经", ["3"] = "CCTV综艺", ["4"] = "CCTV中文国际",
        ["5"] = "CCTV体育", ["5+"] = "CCTV体育赛事", ["6"] = "CCTV电影", ["7"] = "CCTV国防军事",
        ["8"] = "CCTV电视剧", ["9"] = "CCTV纪录", ["10"] = "CCTV科教", ["11"] = "CCTV戏曲",
        ["12"] = "CCTV社会与法", ["13"] = "CCTV新闻", ["14"] = "CCTV少儿", ["15"] = "CCTV音乐",
        ["16"] = "CCTV奥林匹克", ["17"] = "CCTV农业农村",
    };

    // 中文数字套数 → 编号（一套=1 … 十七套=17）。
    private static readonly Dictionary<string, string> ChineseNumeralToNumber = new()
    {
        ["一"] = "1", ["二"] = "2", ["三"] = "3", ["四"] = "4", ["五"] = "5",
        ["六"] = "6", ["七"] = "7", ["八"] = "8", ["九"] = "9", ["十"] = "10",
        ["十一"] = "11", ["十二"] = "12", ["十三"] = "13", ["十四"] = "14", ["十五"] = "15",
        ["十六"] = "16", ["十七"] = "17",
    };

    /// <summary>单条匹配（query 已去空白；空 query 全匹配）。</summary>
    public static bool Matches(string name, string group, int number, string query)
    {
        if (string.IsNullOrWhiteSpace(query)) return true;
        var q = query.Trim();
        // 纯数字：按台号精确匹配（不混进名字里的数字，如 "8" 不应命中 "CCTV8K超高清"）。
        if (int.TryParse(q, out var num)) return number == num;
        // 央视别名：CCTV1 / CCTV-1 / CCTV 1 / 央视1 / 央视一套 → 中文名。
        var cctvTarget = ExpandCctvAlias(q);
        if (cctvTarget != null)
            return MatchesCctvAlias(name, cctvTarget) || MatchesLiteralCctvNumber(name, q);
        // "央视"：名字或分组含 CCTV/央视。
        if (q == "央视")
            return name.Contains("CCTV", StringComparison.OrdinalIgnoreCase)
                || group.Contains("央视", StringComparison.OrdinalIgnoreCase);
        return name.Contains(q, StringComparison.OrdinalIgnoreCase)
            || group.Contains(q, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 央视别名展开：返回源里对应的中文台名（如 "CCTV综合"），不是央视写法返回 null。
    /// 接受：CCTV1、CCTV-1、CCTV 1、CCTV5+、央视1、央视一套、央视1套。
    /// </summary>
    public static string? ExpandCctvAlias(string query)
    {
        if (string.IsNullOrWhiteSpace(query)) return null;
        var q = query.Trim().ToUpperInvariant().Replace(" ", "").Replace("-", "").Replace("·", "");
        string? num = null;
        if (q.StartsWith("CCTV", StringComparison.Ordinal))
        {
            var rest = q["CCTV".Length..];
            if (rest.Length == 0) return null; // 光 "CCTV" 不是别名，走普通子串匹配
            num = rest;
        }
        else if (q.StartsWith("央视", StringComparison.Ordinal))
        {
            var rest = q["央视".Length..].Replace("套", "").Replace("台", "");
            if (rest.Length == 0) return null; // 光 "央视" 走普通匹配
            if (ChineseNumeralToNumber.TryGetValue(rest, out var mapped)) num = mapped;
            else num = rest;
        }
        else return null;
        if (num != null) num = NormalizeCctvNumber(num);
        return num != null && CctvNumberToName.TryGetValue(num, out var target) ? target : null;
    }

    /// <summary>别名目标与台名匹配（v1.4.50）：编号别名是精确指向，不能用裸子串——
    /// “CCTV体育”是“CCTV体育赛事”的前缀，裸子串会让搜 CCTV5 把 CCTV5+（体育赛事）
    /// 也搜出来。改判台名里实际命中的最长别名目标：台名含更长目标时它属于那个
    /// 编号（如含“体育赛事”的是 5+，不算 5）；最长目标与所搜目标一致才算命中，
    /// 带后缀的台名（如“CCTV体育 HD”）仍命中。</summary>
    private static bool MatchesCctvAlias(string name, string target)
    {
        string? longest = null;
        foreach (var candidate in CctvNumberToName.Values)
        {
            if (name.Contains(candidate, StringComparison.OrdinalIgnoreCase)
                && (longest is null || candidate.Length > longest.Length))
                longest = candidate;
        }
        return longest is not null && string.Equals(longest, target, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>字面编号台名匹配（v1.4.52）：别名展开只认源里的中文名（CCTV综合），
    /// 但不少源把台名写成字面编号（CCTV-1 综合、CCTV1、CCTV 5+）——这类台名不含
    /// 中文目标，搜 CCTV1 时别名判定恒假、普通子串也因连字符/空格对不上，整台搜不到。
    /// 补一条字面判定：台名与查询同口径归一化（去空格/连字符/间隔号、转大写）后含
    /// “CCTV+编号”，且编号后紧跟的字符不是数字也不是 '+'——否则 CCTV1 会串到
    /// CCTV15、CCTV5 会串到 CCTV5+（与 v1.4.50 的最长目标判定同一防串原则）。</summary>
    private static bool MatchesLiteralCctvNumber(string name, string query)
    {
        var q = query.Trim().ToUpperInvariant().Replace(" ", "").Replace("-", "").Replace("·", "");
        string? num = null;
        if (q.StartsWith("CCTV", StringComparison.Ordinal)) num = q["CCTV".Length..];
        else if (q.StartsWith("央视", StringComparison.Ordinal))
        {
            var rest = q["央视".Length..].Replace("套", "").Replace("台", "");
            num = ChineseNumeralToNumber.TryGetValue(rest, out var mapped) ? mapped : rest;
        }
        if (num is not null) num = NormalizeCctvNumber(num);
        if (num is null || !CctvNumberToName.ContainsKey(num)) return false;

        var normalized = name.ToUpperInvariant().Replace(" ", "").Replace("-", "").Replace("·", "");
        // v1.4.60：台名带前导零（CCTV-01 综合）与查询同口径归一——CCTV 后紧跟
        // "0+数字" 时去掉那个 0（循环处理 CCTV001），否则 needle "CCTV1" 在
        // "CCTV01综合" 里永远找不到。
        for (var zi = 0; (zi = normalized.IndexOf("CCTV0", zi, StringComparison.Ordinal)) >= 0;)
        {
            if (zi + 5 < normalized.Length && char.IsDigit(normalized[zi + 5]))
                normalized = normalized.Remove(zi + 4, 1); // 去掉后原地复查（CCTV001）
            else
                zi += 5;
        }
        var needle = "CCTV" + num;
        var idx = 0;
        while ((idx = normalized.IndexOf(needle, idx, StringComparison.Ordinal)) >= 0)
        {
            var after = idx + needle.Length;
            if (after >= normalized.Length) return true;
            var next = normalized[after];
            if (!char.IsDigit(next) && next != '+') return true;
            idx++;
        }
        return false;
    }

    /// <summary>编号前导零归一（v1.4.60）："01"→"1"、"05+"→"5+"，与数字键/纯数字
    /// 搜索按数值匹配的口径一致；非数字编号原样返回（查表自然落空）。</summary>
    private static string NormalizeCctvNumber(string num)
    {
        var plus = num.EndsWith('+');
        var digits = plus ? num[..^1] : num;
        if (digits.Length == 0 || !digits.All(char.IsDigit)) return num;
        var trimmed = digits.TrimStart('0');
        if (trimmed.Length == 0) trimmed = "0";
        return plus ? trimmed + "+" : trimmed;
    }
}
