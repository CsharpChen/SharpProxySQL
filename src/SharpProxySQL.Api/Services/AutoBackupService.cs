using Microsoft.Data.Sqlite;
using SharpProxySQL.Api.Infrastructure;

namespace SharpProxySQL.Api.Services;

/// <summary>
/// 每日自动备份 config.db（设计 16.3）：storage.autoBackup 打开时每天生成一份快照，保留最近 7 份。
/// 使用 SQLite 在线备份 API 而非直接复制文件，避免 WAL 模式下复制到写入一半的数据页。
/// </summary>
public sealed class AutoBackupService : BackgroundService
{
    // 启动后先让迁移/种子/首轮巡检完成，再开始备份，避免与应用启动争 IO。
    private static readonly TimeSpan StartupDelay = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan CheckInterval = TimeSpan.FromHours(1);
    private const int KeepBackups = 7;

    private readonly SettingsService _settings;
    private readonly ILogger<AutoBackupService> _logger;

    public AutoBackupService(SettingsService settings, ILogger<AutoBackupService> logger)
    {
        _settings = settings;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(StartupDelay, stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                // 每次循环读取内存快照，设置页开关保存后无需重启即可生效。
                if (_settings.Current.Storage.AutoBackup) BackupIfNeeded();
            }
            catch (Exception ex)
            {
                // 备份失败只记录日志，不能拖垮宿主服务。
                _logger.LogError(ex, "自动备份失败");
            }

            try
            {
                await Task.Delay(CheckInterval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <summary>每天只备份一次：目录中已有当天文件就跳过，避免每小时重复占用磁盘。</summary>
    private void BackupIfNeeded()
    {
        var databasePath = _settings.DatabasePath;
        if (!File.Exists(databasePath)) return;

        var directory = Path.Combine(Path.GetDirectoryName(databasePath)!, "backups");
        Directory.CreateDirectory(directory);
        var todayPrefix = $"config-{DateTimeOffset.UtcNow:yyyyMMdd}-";
        if (Directory.GetFiles(directory, todayPrefix + "*.db").Length > 0) return;

        var target = Path.Combine(directory, $"{todayPrefix}{DateTimeOffset.UtcNow:HHmmss}.db");
        var sourceBuilder = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false
        };
        var targetBuilder = new SqliteConnectionStringBuilder
        {
            DataSource = target,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false
        };

        using (var source = new SqliteConnection(sourceBuilder.ToString()))
        using (var destination = new SqliteConnection(targetBuilder.ToString()))
        {
            source.Open();
            destination.Open();
            source.BackupDatabase(destination);
        }

        DatabaseBackup.TrimBackups(directory, KeepBackups);
        _logger.LogInformation("已生成每日数据库备份：{Backup}", target);
    }
}
