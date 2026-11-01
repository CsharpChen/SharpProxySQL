using System.Text.RegularExpressions;

namespace SharpProxySQL.Core.Security;

/// <summary>Masks secrets before audit persistence/logging (design 15.7).</summary>
public static partial class SqlMasker
{
    public const int MaxSqlBytes = 16 * 1024;
    public const int MaxSummaryChars = 512;
    public const int MaxErrorChars = 1024;

    // 支持单/双引号并正确处理反斜杠转义，避免 IDENTIFIED BY 'a\'b' 这类密码漏脱敏。
    private const string QuotedLiteral = @"(?:'(?:[^'\\]|\\.)*'|""(?:[^""\\]|\\.)*"")";

    // 以下正则覆盖创建用户/改密、复制账号密码、连接串密码、Bearer Token 等常见泄密形态。
    // IDENTIFIED WITH ... AS '<hash>' 与 IDENTIFIED BY PASSWORD '<hash>' 也是常见泄密写法。
    [GeneratedRegex(@"IDENTIFIED\s+(?:WITH\s+\S+\s+)?(?:BY|AS)\s+(?:PASSWORD\s+)?" + QuotedLiteral,
        RegexOptions.IgnoreCase)]
    private static partial Regex IdentifiedByRegex();

    // SET PASSWORD [FOR user] = '<secret>' 不包含 IDENTIFIED 关键字，需单独覆盖。
    [GeneratedRegex(@"SET\s+PASSWORD\s+(?:FOR\s+\S+\s*)?=\s*" + QuotedLiteral, RegexOptions.IgnoreCase)]
    private static partial Regex SetPasswordRegex();

    [GeneratedRegex(@"(?:OLD_)?PASSWORD\s*\(\s*" + QuotedLiteral + @"\s*\)", RegexOptions.IgnoreCase)]
    private static partial Regex PasswordFuncRegex();

    [GeneratedRegex(@"(MASTER_PASSWORD|SOURCE_PASSWORD)\s*=\s*" + QuotedLiteral, RegexOptions.IgnoreCase)]
    private static partial Regex ReplicationPasswordRegex();

    [GeneratedRegex(@"\b(Pwd|Password)\s*=[^;]*", RegexOptions.IgnoreCase)]
    private static partial Regex ConnectionStringPasswordRegex();

    [GeneratedRegex(@"Authorization:\s*Bearer\s+\S+", RegexOptions.IgnoreCase)]
    private static partial Regex BearerRegex();

    // 超长单/双引号字面量可能是误贴的密钥，保留前 256 字符并标注截断。
    [GeneratedRegex(@"(?:'(?:[^'\\]|\\.){256,}'|""(?:[^""\\]|\\.){256,}"")", RegexOptions.Singleline)]
    private static partial Regex LongLiteralRegex();

    /// <summary>依次脱敏各类密钥形态，最后按 16KB 上限截断。</summary>
    public static string Mask(string? sql)
    {
        if (string.IsNullOrEmpty(sql)) return "";
        var text = sql;
        // 先处理更具体的 SET PASSWORD，再处理通用 IDENTIFIED，避免重复替换同一段时丢失结构。
        text = SetPasswordRegex().Replace(text, "SET PASSWORD = '******'");
        text = IdentifiedByRegex().Replace(text, "IDENTIFIED BY '******'");
        text = PasswordFuncRegex().Replace(text, "PASSWORD('******')");
        text = ReplicationPasswordRegex().Replace(text, "$1='******'");
        text = ConnectionStringPasswordRegex().Replace(text, m => $"{m.Groups[1].Value}=******");
        text = BearerRegex().Replace(text, "Authorization: Bearer ******");
        text = LongLiteralRegex().Replace(text, m => m.Value[..256] + "...[truncated]" + m.Value[^1]);
        return Truncate(text, MaxSqlBytes, "...[truncated]");
    }

    /// <summary>按 UTF-8 字节数截断，按 rune 累加以保证不截断多字节字符。</summary>
    public static string Truncate(string text, int maxBytes, string marker)
    {
        if (string.IsNullOrEmpty(text)) return "";
        if (System.Text.Encoding.UTF8.GetByteCount(text) <= maxBytes) return text;
        // 预留标记本身的字节数，保证结果不超过 maxBytes。
        var limit = Math.Max(0, maxBytes - System.Text.Encoding.UTF8.GetByteCount(marker));
        var builder = new System.Text.StringBuilder(Math.Min(text.Length, limit));
        var bytes = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            var size = System.Text.Encoding.UTF8.GetByteCount(rune.ToString());
            if (bytes + size > limit) break;
            builder.Append(rune.ToString());
            bytes += size;
        }
        return builder + marker;
    }

    /// <summary>生成列表摘要：折叠连续空白为单空格后截断（设计 15.6）。</summary>
    public static string Summary(string? sql)
    {
        if (string.IsNullOrEmpty(sql)) return "";
        var collapsed = Regex.Replace(sql, @"\s+", " ").Trim();
        // 按 4 字节/字符折算字节预算，仅为控制摘要长度，不做严格字符数保证。
        return Truncate(collapsed, MaxSummaryChars * 4, "...[truncated]");
    }

    /// <summary>错误信息同样可能带密码，落库前先脱敏再截断。</summary>
    public static string MaskError(string? message)
    {
        if (string.IsNullOrEmpty(message)) return "";
        return Truncate(Mask(message), MaxErrorChars * 4, "...[truncated]");
    }
}
