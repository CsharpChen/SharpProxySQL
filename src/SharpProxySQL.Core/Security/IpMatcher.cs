using System.Net;
using System.Text.RegularExpressions;

namespace SharpProxySQL.Core.Security;

/// <summary>代理账号来源 IP 白名单匹配，支持 % 通配与 localhost（设计 8.4 / 11.1）。</summary>
public static class IpMatcher
{
    /// <summary>统一 IP 表示：IPv4-mapped IPv6 归一为 IPv4，避免同一地址两种写法不相等。</summary>
    public static string NormalizeClientIp(string? ip)
    {
        if (string.IsNullOrWhiteSpace(ip)) return "";
        var value = ip.Trim();
        if (IPAddress.TryParse(value, out var address))
        {
            if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
            return address.ToString();
        }
        return value;
    }

    /// <summary>白名单为空表示不限制；匹配按条短路，任一条命中即放行。</summary>
    public static bool IsAllowed(string? clientIp, IReadOnlyCollection<string>? allowedIps)
    {
        if (allowedIps is null || allowedIps.Count == 0) return true;
        var ip = NormalizeClientIp(clientIp);
        foreach (var raw in allowedIps)
        {
            var pattern = (raw ?? "").Trim();
            if (pattern.Length == 0) continue;
            if (pattern == "%") return true;
            if (pattern.Equals("localhost", StringComparison.OrdinalIgnoreCase))
            {
                if (ip is "127.0.0.1" or "::1" or "localhost") return true;
                continue;
            }
            if (pattern.Contains('%'))
            {
                // 仅 % 是通配符，其余字符转义后按整串匹配，并设 50ms 超时防止恶意模式。
                var regex = "^" + Regex.Escape(pattern).Replace("%", ".*") + "$";
                if (Regex.IsMatch(ip, regex, RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(50))) return true;
            }
            else if (string.Equals(ip, pattern, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }
}
