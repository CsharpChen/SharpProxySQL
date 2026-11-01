using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Serilog.Core;
using Serilog.Events;
using SharpProxySQL.Api.Contracts;
using SharpProxySQL.Core.Contracts;
using SharpProxySQL.Core.Entities;
using SharpProxySQL.Data;
using SharpProxySQL.Proxy;

namespace SharpProxySQL.Api.Services;

/// <summary>代理监听与连接上限设置；变更端口/连接数需重启监听器（设计 16.1）。</summary>
public sealed class ProxySettingsDto
{
    public int Port { get; set; }
    public int MaxConnections { get; set; }
    public int ConnectTimeoutSec { get; set; }
}

/// <summary>SQLite 库路径（只读展示）与自动备份开关。</summary>
public sealed class StorageSettingsDto
{
    public string SqlitePath { get; set; } = "";
    public bool AutoBackup { get; set; }
}

/// <summary>日志级别与 SQL 审计保留天数，均可热更新（设计 15.6）。</summary>
public sealed class LoggingSettingsDto
{
    public string Level { get; set; } = "Information";
    public int AuditRetentionDays { get; set; } = 30;
}

/// <summary>版本展示信息；LatestVersion 与当前版本一致，不联网检查更新。</summary>
public sealed class AboutDto
{
    public string Version { get; set; } = "1.0.0";
    public string LatestVersion { get; set; } = "1.0.0";
}

/// <summary>设置页聚合 DTO，对应 GlobalSettings 与 appsettings 的合并结果。</summary>
public sealed class SettingsDto
{
    public ProxySettingsDto Proxy { get; set; } = new();
    public StorageSettingsDto Storage { get; set; } = new();
    public LoggingSettingsDto Logging { get; set; } = new();
    public AboutDto About { get; set; } = new();
}

/// <summary>GlobalSettings overrides appsettings defaults (design 16.1).</summary>
public sealed class SettingsService
{
    // 日志级别白名单，与 Serilog 的 LogEventLevel 对齐。
    private static readonly HashSet<string> Levels = new(StringComparer.OrdinalIgnoreCase)
        { "Verbose", "Debug", "Information", "Warning", "Error", "Fatal" };

    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly SqliteWriteGate _gate;
    private readonly ProxySettingsProvider _runtimeSettings;
    private readonly IConfiguration _configuration;
    private readonly ILogger<SettingsService> _logger;

    /// <summary>Serilog 动态级别开关，保存设置后立即生效，无需重启（设计 16.1）。</summary>
    public LoggingLevelSwitch LevelSwitch { get; }
    /// <summary>当前生效设置的内存快照，仅在 LoadAsync 后整体替换。</summary>
    public SettingsDto Current { get; private set; } = new();
    /// <summary>SQLite 绝对路径，供备份与页面展示统一使用。</summary>
    public string DatabasePath { get; }
    /// <summary>慢查询阈值（毫秒），审计写入时据此标记 Slow（设计 15.6）。</summary>
    public int SlowQueryMs { get; }
    public int AuditRetentionDays => Current.Logging.AuditRetentionDays;

    /// <summary>程序集版本的三段展示值。</summary>
    public static string Version { get; } =
        (Assembly.GetExecutingAssembly().GetName().Version ?? new Version(1, 0, 0))
        .ToString(3);

    public SettingsService(
        IDbContextFactory<AppDbContext> dbFactory,
        SqliteWriteGate gate,
        ProxySettingsProvider runtimeSettings,
        IConfiguration configuration,
        LoggingLevelSwitch levelSwitch,
        ILogger<SettingsService> logger)
    {
        _dbFactory = dbFactory;
        _gate = gate;
        _runtimeSettings = runtimeSettings;
        _configuration = configuration;
        LevelSwitch = levelSwitch;
        _logger = logger;
        DatabasePath = Path.GetFullPath(configuration["Database:Path"] ?? "data/config.db");
        SlowQueryMs = int.TryParse(configuration["Logging:SlowQueryMs"], out var slow) ? slow : 500;
    }

    /// <summary>DB 值优先于 appsettings 默认值，加载后同步运行时参数与日志级别（设计 16.1）。</summary>
    public async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var values = await db.GlobalSettings.AsNoTracking().ToDictionaryAsync(s => s.Key, s => s.Value, cancellationToken);

        Current = new SettingsDto
        {
            Proxy = new ProxySettingsDto
            {
                Port = Int(values, "proxy.port", _configuration.GetValue("Proxy:Port", 33060)),
                MaxConnections = Int(values, "proxy.maxConnections", _configuration.GetValue("Proxy:MaxConnections", 500)),
                ConnectTimeoutSec = Int(values, "proxy.connectTimeoutSec", _configuration.GetValue("Proxy:ConnectTimeoutSec", 3))
            },
            Storage = new StorageSettingsDto
            {
                SqlitePath = DatabasePath,
                AutoBackup = Bool(values, "storage.autoBackup", _configuration.GetValue("Storage:AutoBackup", true))
            },
            Logging = new LoggingSettingsDto
            {
                Level = NormalizeLevel(values.GetValueOrDefault("logging.level")
                                       ?? _configuration["Logging:Level"] ?? "Information"),
                AuditRetentionDays = Int(values, "logging.auditRetentionDays",
                    _configuration.GetValue("Logging:AuditRetentionDays", 30))
            },
            About = new AboutDto { Version = Version, LatestVersion = Version }
        };

        ApplyRuntimeSettings();
        ApplyLevel();
    }

    /// <summary>
    /// 校验后只 upsert 白名单键；代理监听类参数变更时返回 restartRequired（设计 16.1）。
    /// </summary>
    public async Task<(SettingsDto Settings, bool RestartRequired)> SaveAsync(
        SettingsUpdateRequest request, CancellationToken cancellationToken = default)
    {
        var restartRequired = false;
        var updates = new Dictionary<string, string>();

        if (request.Proxy is not null)
        {
            // 监听端口/连接数/超时只影响下次启动的监听器，因此单独标记需重启。
            if (request.Proxy.Port is { } port)
            {
                if (port is < 1 or > 65535)
                    throw new BusinessException(ErrorCodes.Validation, "监听端口需在 1-65535 之间");
                restartRequired |= port != Current.Proxy.Port;
                updates["proxy.port"] = port.ToString();
            }
            if (request.Proxy.MaxConnections is { } max)
            {
                if (max is < 1 or > 10000)
                    throw new BusinessException(ErrorCodes.Validation, "最大连接数需在 1-10000 之间");
                restartRequired |= max != Current.Proxy.MaxConnections;
                updates["proxy.maxConnections"] = max.ToString();
            }
            if (request.Proxy.ConnectTimeoutSec is { } timeout)
            {
                if (timeout is < 1 or > 300)
                    throw new BusinessException(ErrorCodes.Validation, "连接超时需在 1-300 秒之间");
                restartRequired |= timeout != Current.Proxy.ConnectTimeoutSec;
                updates["proxy.connectTimeoutSec"] = timeout.ToString();
            }
        }

        if (request.Storage?.AutoBackup is { } autoBackup)
            updates["storage.autoBackup"] = autoBackup ? "true" : "false";

        if (request.Logging is not null)
        {
            if (!string.IsNullOrWhiteSpace(request.Logging.Level))
            {
                var level = NormalizeLevel(request.Logging.Level);
                if (!Levels.Contains(level))
                    throw new BusinessException(ErrorCodes.Validation, "无效的日志级别");
                updates["logging.level"] = level;
            }
            if (request.Logging.AuditRetentionDays is { } days)
            {
                if (days is < 1 or > 3650)
                    throw new BusinessException(ErrorCodes.Validation, "审计保留天数需在 1-3650 之间");
                updates["logging.auditRetentionDays"] = days.ToString();
            }
        }

        if (updates.Count > 0)
        {
            // 设置写入同样经单写门串行化，避免与巡检、审计批量写争锁（设计 5.5）。
            await _gate.WriteAsync(async () =>
            {
                await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
                var keys = updates.Keys.ToList();
                var rows = await db.GlobalSettings.Where(s => keys.Contains(s.Key)).ToListAsync(cancellationToken);
                foreach (var (key, value) in updates)
                {
                    var row = rows.FirstOrDefault(r => r.Key == key);
                    if (row is null)
                        db.GlobalSettings.Add(new GlobalSetting { Key = key, Value = value, UpdatedAt = DateTimeOffset.UtcNow });
                    else
                        row.Value = value;
                }
                await db.SaveChangesAsync(cancellationToken);
            }, cancellationToken);
        }

        await LoadAsync(cancellationToken);
        _logger.LogInformation("系统设置已更新（需重启代理：{RestartRequired}）", restartRequired);
        return (Current, restartRequired);
    }

    /// <summary>把当前级别同步到 Serilog；未知值按 Information 处理。</summary>
    public void ApplyLevel()
    {
        LevelSwitch.MinimumLevel = ParseLevel(Current.Logging.Level);
    }

    /// <summary>只热更新监听端口/连接上限/超时；握手、空闲、包大小等仍取 appsettings。</summary>
    private void ApplyRuntimeSettings()
    {
        var defaults = _configuration;
        _runtimeSettings.Current = new ProxyRuntimeSettings
        {
            Port = Current.Proxy.Port,
            MaxConnections = Current.Proxy.MaxConnections,
            ConnectTimeoutSec = Current.Proxy.ConnectTimeoutSec,
            HandshakeTimeoutSec = defaults.GetValue("Proxy:HandshakeTimeoutSec", 10),
            IdleTimeoutSec = defaults.GetValue("Proxy:IdleTimeoutSec", 28800),
            MaxPacketBytes = defaults.GetValue("Proxy:MaxPacketBytes", 16 * 1024 * 1024),
            QueryMaxBytes = defaults.GetValue("Proxy:QueryMaxBytes", 1024 * 1024),
            BackendPoolMaxPerConnection = defaults.GetValue("Proxy:BackendPoolMaxPerConnection", 50)
        };
    }

    /// <summary>兼容 Info/Warn 简写并统一大小写，避免前端传入非规范值被拒。</summary>
    private static string NormalizeLevel(string value)
    {
        var text = value.Trim();
        if (text.Equals("Info", StringComparison.OrdinalIgnoreCase)) return "Information";
        if (text.Equals("Warn", StringComparison.OrdinalIgnoreCase)) return "Warning";
        foreach (var level in new[] { "Verbose", "Debug", "Information", "Warning", "Error", "Fatal" })
        {
            if (level.Equals(text, StringComparison.OrdinalIgnoreCase)) return level;
        }
        return text;
    }

    private static LogEventLevel ParseLevel(string level) =>
        level switch
        {
            "Verbose" => LogEventLevel.Verbose,
            "Debug" => LogEventLevel.Debug,
            "Warning" => LogEventLevel.Warning,
            "Error" => LogEventLevel.Error,
            "Fatal" => LogEventLevel.Fatal,
            _ => LogEventLevel.Information
        };

    // DB 值缺失或无法解析时回退 appsettings 默认值，保证设置页始终有值。
    private static int Int(Dictionary<string, string> values, string key, int fallback) =>
        values.TryGetValue(key, out var raw) && int.TryParse(raw, out var value) ? value : fallback;

    private static bool Bool(Dictionary<string, string> values, string key, bool fallback) =>
        values.TryGetValue(key, out var raw) && bool.TryParse(raw, out var value) ? value : fallback;
}
