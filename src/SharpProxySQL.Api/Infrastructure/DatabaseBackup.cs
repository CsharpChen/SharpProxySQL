namespace SharpProxySQL.Api.Infrastructure;

/// <summary>Pre-migration copy of config.db (design 4.2 / 19.5).</summary>
public static class DatabaseBackup
{
    /// <summary>
    /// 迁移前复制 config.db 及 WAL/SHM 旁文件，并只保留最近 keep 份；失败返回 null 不阻断迁移（设计 4.2 / 19.5）。
    /// </summary>
    public static string? BackupBeforeMigration(string databasePath, string backupDirectory, int keep = 20)
    {
        if (!File.Exists(databasePath)) return null;
        try
        {
            Directory.CreateDirectory(backupDirectory);
            var name = $"config-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}.db";
            var target = Path.Combine(backupDirectory, name);
            File.Copy(databasePath, target, overwrite: true);
            // WAL 模式下未检查点的事务在 -wal 中，必须一并复制才能还原到一致状态。
            foreach (var suffix in new[] { "-wal", "-shm" })
            {
                if (File.Exists(databasePath + suffix))
                    File.Copy(databasePath + suffix, target + suffix, overwrite: true);
            }

            TrimBackups(backupDirectory, keep);
            return target;
        }
        catch (Exception)
        {
            // Backup is best-effort; the migration itself must still run.
            return null;
        }
    }

    /// <summary>
    /// 只保留最近 keep 份 config-*.db；删除时连同 -wal/-shm 旁文件一起清理，
    /// 否则残留旁文件会与同名主库文件错配，恢复时反而产生不一致（设计 16.3）。
    /// </summary>
    public static void TrimBackups(string backupDirectory, int keep)
    {
        if (keep < 1) keep = 1;
        var old = Directory.GetFiles(backupDirectory, "config-*.db")
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .Skip(keep)
            .ToList();
        foreach (var file in old)
        {
            TryDelete(file);
            foreach (var suffix in new[] { "-wal", "-shm" })
                TryDelete(file + suffix);
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception)
        {
            // 备份清理失败不应影响主流程，下次启动会继续尝试。
        }
    }
}
