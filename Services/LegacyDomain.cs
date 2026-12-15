namespace TiviMateWin.Services;

/// <summary>域名迁移（2026-12-15）：旧域名 ciweihaha.win 已过期，
/// 已存地址若在旧域名下改写到新域名 ciweihaha.dpdns.org
/// （子域名与路径不变）；用户自己的其他地址原样返回。纯逻辑，可单测。</summary>
public static class LegacyDomain
{
    public static string Migrate(string url) =>
        url.Replace(".ciweihaha.win", ".ciweihaha.dpdns.org")
           .Replace("//ciweihaha.win", "//ciweihaha.dpdns.org");
}
