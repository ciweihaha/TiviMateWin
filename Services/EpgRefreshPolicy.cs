using TiviMateWin.Models;

namespace TiviMateWin.Services;

/// <summary>EPG 自动重抓判定（v1.4.32，纯逻辑，无 WPF 依赖，可单测）：
/// 服务端节目单每天更新，但 app 以前只在加载播放列表时抓一次，之后每分钟定时器
/// 只重绘本地显示、从不重抓，节目单会停在昨天。满足任一条件就重抓：缓存已超
/// 1 小时；或当前频道节目已过期。5 分钟内不重复发起（失败后 tick/回前台不会刷屏重试）。
/// v1.4.55：从未成功抓到过也不再直接返回 false——首抓失败（如启动时 epg.xml 拉取
/// 失败）后，旧逻辑里 TryRefreshEpgIfDue 因 _epgUrl 为 null 直接 return，每分钟
/// tick/回前台永远等不到重试，节目单永久空白，只能靠手动刷新播放列表或重启。
/// 现按同一 5 分钟节流重试首抓（调用方凭最近一次解析出的地址发起），网络恢复后
/// 节目单能自己回来；5 分钟内仍不重复发起。</summary>
public static class EpgRefreshPolicy
{
    public static bool ShouldRefetchEpg(DateTime? loadedAt, DateTime lastAttemptAt, DateTime now, bool dataExpired)
    {
        if (now - lastAttemptAt < TimeSpan.FromMinutes(5)) return false;
        if (loadedAt is null) return true;   // v1.4.55：从未成功抓到过：按 5 分钟节流重试首抓
        if (dataExpired) return true;
        return now - loadedAt.Value >= TimeSpan.FromHours(1);
    }

    /// <summary>当前频道缓存节目是否已过期：当前时间已越过该频道最后一条节目的
    /// 结束时间。节目表为空不算过期（该频道本来就没节目单，重抓也拿不到东西）；
    /// 节目之间有空档（当前无节目、但后面还有）也不算过期。</summary>
    public static bool EpgDataExpired(IReadOnlyList<EpgProgram> programs, DateTime now)
    {
        if (programs.Count == 0) return false;
        var lastStop = programs[0].Stop;
        foreach (var p in programs)
            if (p.Stop > lastStop) lastStop = p.Stop;
        return now >= lastStop;
    }
}
