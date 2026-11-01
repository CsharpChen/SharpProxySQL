using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SharpProxySQL.Core.Entities;
using SharpProxySQL.Core.Security;

namespace SharpProxySQL.Data;

/// <summary>种子参数，由启动配置（含 SPS_ 环境变量）映射而来。</summary>
public sealed class SeedOptions
{
    public bool IsDevelopment { get; init; }
    /// <summary>环境变量指定的首个管理员名；为空时用 admin。</summary>
    public string? AdminUsername { get; init; }
    /// <summary>环境变量指定的管理员密码；为空时按开发默认或随机生成（设计 5.6.2）。</summary>
    public string? AdminPassword { get; init; }
    /// <summary>随机管理员密码的落盘目录，文件权限尽量收紧。</summary>
    public string SecretsDirectory { get; init; } = "secrets";
    public int ProxyDefaultPort { get; init; } = 33060;
    public int ProxyMaxConnections { get; init; } = 500;
    public int ProxyConnectTimeoutSec { get; init; } = 3;
    public ILogger? Logger { get; init; }
}

/// <summary>Baseline seeding (design 5.6): settings defaults + first admin only. Idempotent; never overwrites existing rows.</summary>
public static class DbInitializer
{
    /// <summary>启动时调用；缺省配置与首个管理员补齐后统一提交。</summary>
    public static async Task InitializeAsync(AppDbContext db, SeedOptions options, CancellationToken cancellationToken = default)
    {
        await EnsureSettingsAsync(db, options, cancellationToken);
        await EnsureFirstAdminAsync(db, options, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
    }

    private static async Task EnsureSettingsAsync(AppDbContext db, SeedOptions options, CancellationToken cancellationToken)
    {
        var defaults = new Dictionary<string, string>
        {
            ["proxy.port"] = options.ProxyDefaultPort.ToString(),
            ["proxy.maxConnections"] = options.ProxyMaxConnections.ToString(),
            ["proxy.connectTimeoutSec"] = options.ProxyConnectTimeoutSec.ToString(),
            ["logging.level"] = "Information",
            ["logging.auditRetentionDays"] = "30",
            ["storage.autoBackup"] = "true",
            ["seed.version"] = "1"
        };

        var existing = await db.GlobalSettings.Select(s => s.Key).ToListAsync(cancellationToken);
        var now = DateTimeOffset.UtcNow;
        foreach (var (key, value) in defaults)
        {
            // 仅补缺失键，已存在的值可能是运维手工调整过的，不能被默认值覆盖。
            if (existing.Contains(key)) continue;
            db.GlobalSettings.Add(new GlobalSetting { Key = key, Value = value, UpdatedAt = now });
        }
    }

    /// <summary>仅在管理员表为空时创建首个账号；密码来源优先级：环境变量 → 开发默认 → 随机生成。</summary>
    private static async Task EnsureFirstAdminAsync(AppDbContext db, SeedOptions options, CancellationToken cancellationToken)
    {
        if (await db.AdminUsers.AnyAsync(cancellationToken)) return;

        string username;
        string password;
        string source;

        if (!string.IsNullOrWhiteSpace(options.AdminPassword))
        {
            username = string.IsNullOrWhiteSpace(options.AdminUsername) ? "admin" : options.AdminUsername.Trim();
            password = options.AdminPassword!;
            source = "环境变量";
        }
        else if (options.IsDevelopment)
        {
            // 开发环境使用固定弱口令便于本地登录；生产不会走到该分支。
            username = "admin";
            password = "admin123";
            source = "开发默认";
        }
        else
        {
            username = string.IsNullOrWhiteSpace(options.AdminUsername) ? "admin" : options.AdminUsername.Trim();
            password = GeneratePassword(20);
            source = "随机生成";
            WriteInitialAdminFile(options.SecretsDirectory, username, password, options.Logger);
        }

        db.AdminUsers.Add(new AdminUser
        {
            Username = username,
            PasswordHash = AdminPasswordHasher.Hash(password),
            Enabled = true,
            CreatedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync(cancellationToken);
        options.Logger?.LogInformation("已初始化首个管理员（来源：{Source}，用户名：{Username}）", source, username);
    }

    /// <summary>
    /// 把随机密码写入 secrets/initial-admin.txt；写失败不阻断启动，但必须告警——
    /// 否则运维不知道初始密码无处可查。首次成功登录后由控制面删除该文件（设计 5.6 / 18.2）。
    /// </summary>
    private static void WriteInitialAdminFile(string secretsDirectory, string username, string password,
        ILogger? logger)
    {
        try
        {
            Directory.CreateDirectory(secretsDirectory);
            var path = Path.Combine(secretsDirectory, "initial-admin.txt");
            File.WriteAllText(path, $"username={username}\npassword={password}\n");
            // Unix 下限制为仅属主可读写，避免同机其他用户读取初始密码。
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            logger?.LogWarning("已生成随机管理员密码，请从 {Path} 读取并在首次登录后修改", path);
        }
        catch (Exception ex)
        {
            logger?.LogError(ex, "初始管理员密码文件写入失败，请通过 SPS_ADMIN_PASSWORD 重置后重启");
        }
    }

    /// <summary>生成随机密码；字符集刻意剔除 0/O/1/I/l 等易混淆字符。</summary>
    private static string GeneratePassword(int length)
    {
        const string alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789!@#$%";
        var chars = new char[length];
        for (var i = 0; i < length; i++) chars[i] = alphabet[RandomNumberGenerator.GetInt32(alphabet.Length)];
        return new string(chars);
    }
}
