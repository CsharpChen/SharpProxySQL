using System.Security.Cryptography;
using System.Text;

namespace SharpProxySQL.Core.Security;

/// <summary>解析结果：仅在内存中携带明文密码，落库前必须加密。</summary>
public sealed class ParsedConnectionString
{
    public string Server { get; set; } = "";
    public int Port { get; set; } = 3306;
    public string Database { get; set; } = "";
    public string Uid { get; set; } = "";
    /// <summary>明文密码；编辑回显时应使用掩码值，禁止写日志。</summary>
    public string Password { get; set; } = "";
    public string Charset { get; set; } = "utf8mb4";
    public string? SslMode { get; set; }
    /// <summary>未识别的扩展键，原样保留并参与规范化，避免丢失驱动参数。</summary>
    public Dictionary<string, string> Extras { get; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// Parses the dual-mode connection string used by the frontend, builds the normalized form and
/// computes the test fingerprint (design 10.3).
/// </summary>
public static class ConnectionStringParser
{
    // 前端会把备注、权重等非连接字段混在同一字符串里，规范化时需剔除（设计 10.3）。
    private static readonly HashSet<string> NonConnectionKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "note", "weight", "maxconnections", "enabled", "name", "role", "status"
    };

    // 以下别名集合兼容 MySQL Connector/NET 与常见前端表单习惯，键名大小写不敏感。
    private static readonly HashSet<string> ServerKeys = new(StringComparer.OrdinalIgnoreCase)
        { "server", "host", "data source", "datasource", "address", "addr", "network address" };

    private static readonly HashSet<string> DatabaseKeys = new(StringComparer.OrdinalIgnoreCase)
        { "database", "initial catalog" };

    private static readonly HashSet<string> UserKeys = new(StringComparer.OrdinalIgnoreCase)
        { "uid", "user", "user id", "userid", "username" };

    private static readonly HashSet<string> PasswordKeys = new(StringComparer.OrdinalIgnoreCase)
        { "pwd", "password" };

    private static readonly HashSet<string> CharsetKeys = new(StringComparer.OrdinalIgnoreCase)
        { "charset", "character set" };

    /// <summary>前端回显用的密码掩码；回传该值时表示“沿用已保存密码”。</summary>
    public const string MaskedPassword = "******";

    /// <summary>解析双模式连接串：未知但非界面字段的键进入 Extras。</summary>
    public static ParsedConnectionString Parse(string? raw)
    {
        var result = new ParsedConnectionString();
        foreach (var segment in (raw ?? "").Split(';'))
        {
            if (string.IsNullOrWhiteSpace(segment)) continue;
            var index = segment.IndexOf('=');
            if (index <= 0) continue;
            var key = segment[..index].Trim();
            var value = segment[(index + 1)..].Trim();
            var lower = key.ToLowerInvariant();

            if (ServerKeys.Contains(lower)) result.Server = value;
            else if (lower == "port") result.Port = int.TryParse(value, out var port) ? port : 3306;
            else if (DatabaseKeys.Contains(lower)) result.Database = value;
            else if (UserKeys.Contains(lower)) result.Uid = value;
            else if (PasswordKeys.Contains(lower)) result.Password = value;
            else if (CharsetKeys.Contains(lower)) result.Charset = value;
            else if (lower == "sslmode") result.SslMode = value;
            else if (!NonConnectionKeys.Contains(lower)) result.Extras[key] = value;
        }
        return result;
    }

    /// <summary>生成规范化连接串：键名小写、字典序排列、补齐端口与 sslmode，作为指纹输入。</summary>
    public static string Normalize(ParsedConnectionString parsed)
    {
        var map = new SortedDictionary<string, string>(StringComparer.Ordinal);
        if (!string.IsNullOrEmpty(parsed.Server)) map["server"] = parsed.Server.Trim();
        map["port"] = parsed.Port.ToString();
        if (!string.IsNullOrEmpty(parsed.Database)) map["database"] = parsed.Database.Trim();
        if (!string.IsNullOrEmpty(parsed.Uid)) map["uid"] = parsed.Uid.Trim();
        map["pwd"] = parsed.Password;
        if (!string.IsNullOrEmpty(parsed.Charset)) map["charset"] = parsed.Charset.Trim();
        map["sslmode"] = string.IsNullOrWhiteSpace(parsed.SslMode) ? "Preferred" : parsed.SslMode.Trim();
        foreach (var (key, value) in parsed.Extras)
        {
            if (!string.IsNullOrWhiteSpace(value)) map[key.ToLowerInvariant().Trim()] = value.Trim();
        }
        return string.Join(";", map.Select(kv => $"{kv.Key}={kv.Value}")) + ";";
    }

    /// <summary>连接串指纹（归一化后 SHA-256），用于先测后存校验与缓存键。</summary>
    public static string Fingerprint(ParsedConnectionString parsed)
    {
        var normalized = Normalize(parsed);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized))).ToLowerInvariant();
    }

    /// <summary>判断是否回传了掩码密码；此时保存应沿用库中已存密码而非覆盖。</summary>
    public static bool HasMaskedPassword(ParsedConnectionString parsed) => parsed.Password == MaskedPassword;

    /// <summary>保存前校验必填项与禁用参数；不通过抛 BusinessException（42200/40001）。</summary>
    public static void ValidateForSave(ParsedConnectionString parsed)
    {
        if (string.IsNullOrWhiteSpace(parsed.Server))
            throw new Contracts.BusinessException(Contracts.ErrorCodes.Validation, "请填写 Server");
        if (parsed.Port is < 1 or > 65535)
            throw new Contracts.BusinessException(Contracts.ErrorCodes.Validation, "端口需在 1-65535 之间");
        if (string.IsNullOrWhiteSpace(parsed.Uid))
            throw new Contracts.BusinessException(Contracts.ErrorCodes.Validation, "请填写 Uid");
        // AllowLoadLocalInfile 可被恶意服务端用于读取代理主机文件，控制面一律拒绝。
        if (parsed.Extras.TryGetValue("AllowLoadLocalInfile", out var localInfile) &&
            localInfile.Equals("true", StringComparison.OrdinalIgnoreCase))
            throw new Contracts.BusinessException(Contracts.ErrorCodes.RuleViolation, "不允许启用 AllowLoadLocalInfile");
    }

    /// <summary>生成回显用连接串：仅密码替换为掩码，其余字段保持原样。</summary>
    public static string MaskedString(ParsedConnectionString parsed)
    {
        var clone = new ParsedConnectionString
        {
            Server = parsed.Server,
            Port = parsed.Port,
            Database = parsed.Database,
            Uid = parsed.Uid,
            Password = MaskedPassword,
            Charset = parsed.Charset,
            SslMode = parsed.SslMode
        };
        foreach (var (key, value) in parsed.Extras) clone.Extras[key] = value;
        var map = new SortedDictionary<string, string>(StringComparer.Ordinal);
        if (!string.IsNullOrEmpty(clone.Server)) map["Server"] = clone.Server;
        map["Port"] = clone.Port.ToString();
        if (!string.IsNullOrEmpty(clone.Database)) map["Database"] = clone.Database;
        if (!string.IsNullOrEmpty(clone.Uid)) map["Uid"] = clone.Uid;
        if (!string.IsNullOrEmpty(clone.Charset)) map["CharSet"] = clone.Charset;
        map["Pwd"] = MaskedPassword;
        foreach (var (key, value) in clone.Extras) map[key] = value;
        return string.Join(";", map.Select(kv => $"{kv.Key}={kv.Value}")) + ";";
    }
}
