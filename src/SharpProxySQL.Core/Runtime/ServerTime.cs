namespace SharpProxySQL.Core.Runtime;

/// <summary>
/// 服务端时间工具：容器内常缺少 TZ 配置，未显式设置时统一按 UTC 处理（设计 6.4）。
/// </summary>
public static class ServerTime
{
    // 仅当显式提供 TZ 环境变量时才信任本地时区，否则用 UTC 避免宿主机时区漂移。
    private static readonly bool TzConfigured = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("TZ"));
    public static TimeZoneInfo Zone { get; } = TzConfigured ? TimeZoneInfo.Local : TimeZoneInfo.Utc;
    /// <summary>时区来源：env（TZ 环境变量）/ fallback（回退 UTC）。</summary>
    public static string TimeZoneSource => TzConfigured ? "env" : "fallback";
    public static string TimeZoneName => Zone.Id;

    /// <summary>解析不带时区的本地时间字符串；非法或空输入返回 null，不抛异常。</summary>
    public static DateTimeOffset? ParseLocal(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var text = value.Trim().Replace(' ', 'T');
        if (!DateTime.TryParse(text, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out var local)) return null;
        // 先标记 Unspecified 再按配置时区换算，避免被服务器本地时区二次偏移。
        var unspecified = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
        return new DateTimeOffset(unspecified, Zone.GetUtcOffset(unspecified));
    }

    /// <summary>统一输出 UTC ISO 字符串，数据库与接口均使用该格式。</summary>
    public static string ToUtcIso(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ");

    /// <summary>转成配置时区的 HH:mm:ss，仅用于图表/日志展示。</summary>
    public static string ToLocalLabel(DateTimeOffset value) =>
        TimeZoneInfo.ConvertTime(value, Zone).ToString("HH:mm:ss");
}
