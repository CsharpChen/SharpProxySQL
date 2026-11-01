using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using SharpProxySQL.Core.Entities;

namespace SharpProxySQL.Data;

/// <summary>Serializes all SQLite write transactions and retries SQLITE_BUSY (design 5.5).</summary>
public sealed class SqliteWriteGate
{
    // 信号量保证进程内只有一个写事务，SQLite 只允许单写者（设计 5.5）。
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>串行执行写操作；遇 SQLITE_BUSY/LOCKED 按 50/150/400ms 退避重试，最多 3 次后抛出。</summary>
    public async Task<T> WriteAsync<T>(Func<Task<T>> action, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            // 退避序列基于 busy_timeout=5000 之外的补充重试，避免瞬时锁竞争直接失败。
            var delays = new[] { 50, 150, 400 };
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    return await action();
                }
                catch (DbUpdateException ex) when (IsBusy(ex) && attempt < delays.Length)
                {
                    await Task.Delay(delays[attempt], cancellationToken);
                }
                catch (SqliteException ex) when (IsBusy(ex) && attempt < delays.Length)
                {
                    await Task.Delay(delays[attempt], cancellationToken);
                }
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task WriteAsync(Func<Task> action, CancellationToken cancellationToken = default) =>
        WriteAsync(async () => { await action(); return true; }, cancellationToken);

    private static bool IsBusy(DbUpdateException ex) =>
        ex.InnerException is SqliteException sqlite && IsBusy(sqlite);

    // 5 = SQLITE_BUSY，6 = SQLITE_LOCKED，都是可重试的锁竞争而非数据错误。
    private static bool IsBusy(SqliteException ex) => ex.SqliteErrorCode is 5 or 6;
}

/// <summary>保存变更时自动填充 CreatedAt/UpdatedAt（UTC），避免各服务重复赋值。</summary>
public sealed class AuditingInterceptor : SaveChangesInterceptor
{
    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        Apply(eventData.Context);
        return base.SavingChanges(eventData, result);
    }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        Apply(eventData.Context);
        return base.SavingChangesAsync(eventData, result, cancellationToken);
    }

    private static void Apply(DbContext? context)
    {
        if (context is null) return;
        var now = DateTimeOffset.UtcNow;
        foreach (var entry in context.ChangeTracker.Entries())
        {
            // 显式分支针对常用实体，其余实体走反射兜底，新增实体无需改拦截器。
            if (entry.State == EntityState.Added)
            {
                if (entry.Entity is Project project)
                {
                    if (project.CreatedAt == default) project.CreatedAt = now;
                    project.UpdatedAt ??= now;
                }
                else if (entry.Entity is Connection connection)
                {
                    if (connection.CreatedAt == default) connection.CreatedAt = now;
                    connection.UpdatedAt ??= now;
                }
                else if (entry.Entity is ProxyUser user)
                {
                    if (user.CreatedAt == default) user.CreatedAt = now;
                    user.UpdatedAt ??= now;
                }
                else if (entry.Entity is AdminUser admin)
                {
                    if (admin.CreatedAt == default) admin.CreatedAt = now;
                    admin.UpdatedAt ??= now;
                }
                else if (entry.Entity is GlobalSetting setting)
                {
                    setting.UpdatedAt = now;
                }
                else
                {
                    SetCreatedAndUpdated(entry.Entity, now);
                }
            }
            else if (entry.State == EntityState.Modified)
            {
                SetUpdated(entry.Entity, now);
            }
        }
    }

    private static void SetCreatedAndUpdated(object entity, DateTimeOffset now)
    {
        var type = entity.GetType();
        var created = type.GetProperty("CreatedAt");
        if (created is not null && created.GetValue(entity) is DateTimeOffset value && value == default)
            created.SetValue(entity, now);
        var updated = type.GetProperty("UpdatedAt");
        if (updated is not null && updated.GetValue(entity) is null)
            updated.SetValue(entity, now);
    }

    private static void SetUpdated(object entity, DateTimeOffset now)
    {
        var updated = entity.GetType().GetProperty("UpdatedAt");
        if (updated is not null) updated.SetValue(entity, now);
    }
}

/// <summary>每个物理连接打开时设置 WAL、外键与忙等待，确保所有连接行为一致（设计 5.5）。</summary>
public sealed class SqliteConnectionInterceptor : DbConnectionInterceptor
{
    public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData) => Apply(connection);

    public override async Task ConnectionOpenedAsync(
        DbConnection connection, ConnectionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        Apply(connection);
        await Task.CompletedTask;
    }

    private static void Apply(System.Data.Common.DbConnection connection)
    {
        if (connection is not SqliteConnection sqlite) return;
        using var command = sqlite.CreateCommand();
        // WAL 让读不阻塞写；foreign_keys 每个连接独立开启，busy_timeout 覆盖迁移与后台任务。
        command.CommandText = "PRAGMA journal_mode=WAL; PRAGMA foreign_keys=ON; PRAGMA busy_timeout=5000; PRAGMA synchronous=NORMAL;";
        command.ExecuteNonQuery();
    }
}
