using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using SharpProxySQL.Core.Entities;
using SharpProxySQL.Data;
using SharpProxySQL.MySql;

namespace SharpProxySQL.Api.Services;

/// <summary>
/// 连接状态自动探测：周期性只读探测已启用项目下启用的连接，刷新 LastTestedAt/延迟/版本，
/// 使数据库连接页无需手动“测试”即可反映节点是否在线（设计 10.4）。
/// </summary>
/// <remarks>探测只执行 SELECT VERSION(), @@server_id，不改动目标实例；写入统一经 SqliteWriteGate 串行化。</remarks>
public sealed class ConnectionHealthService : BackgroundService
{
    // 15 秒足以发现宕机，又不至于对 MySQL 与 SQLite 造成可见压力。
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(15);
    // 启动后等待应用完成迁移与代理初始化，避免抢资源。
    private static readonly TimeSpan StartupDelay = TimeSpan.FromSeconds(5);
    // 并发探测上限：节点较多时压缩单轮耗时，同时避免瞬时打出大量连接。
    private const int MaxParallelism = 8;

    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly SqliteWriteGate _gate;
    private readonly MySqlControlPlane _mysql;
    private readonly ILogger<ConnectionHealthService> _logger;

    public ConnectionHealthService(
        IDbContextFactory<AppDbContext> dbFactory,
        SqliteWriteGate gate,
        MySqlControlPlane mysql,
        ILogger<ConnectionHealthService> logger)
    {
        _dbFactory = dbFactory;
        _gate = gate;
        _mysql = mysql;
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
                await ProbeAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "连接状态自动探测失败");
            }

            try
            {
                await Task.Delay(Interval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <summary>单轮探测：并发测试全部目标，再在单个写门内一次性落库，避免逐条写放大。</summary>
    private async Task ProbeAsync(CancellationToken cancellationToken)
    {
        List<Connection> connections;
        await using (var db = await _dbFactory.CreateDbContextAsync(cancellationToken))
        {
            // 探测启用项目中的启用连接，以及待回归旧主：后者被系统停用，
            // 但仍需展示其在线状态；纯人工停用的连接不探测。
            connections = await (
                from c in db.Connections.AsNoTracking()
                join p in db.Projects.AsNoTracking() on c.ProjectId equals p.Id
                where p.Enabled && (c.Enabled || c.PendingRejoin)
                orderby c.Id
                select c).ToListAsync(cancellationToken);
        }
        if (connections.Count == 0) return;

        var results = new ConcurrentBag<ProbeResult>();
        await Parallel.ForEachAsync(connections, new ParallelOptions
        {
            MaxDegreeOfParallelism = MaxParallelism,
            CancellationToken = cancellationToken
        }, async (connection, token) =>
        {
            var result = await _mysql.TestAsync(connection, token);
            results.Add(new ProbeResult(connection.Id, result));
        });

        var byId = results.ToDictionary(r => r.ConnectionId);
        if (byId.Count == 0) return;

        await _gate.WriteAsync(async () =>
        {
            await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
            var ids = byId.Keys.ToList();
            var rows = await db.Connections
                .Where(c => ids.Contains(c.Id))
                .ToListAsync(cancellationToken);
            var now = DateTimeOffset.UtcNow;
            foreach (var row in rows)
            {
                if (!byId.TryGetValue(row.Id, out var probe)) continue;
                row.LastTestedAt = now;
                // 失败清空延迟，列表据此展示为断开；版本仅在成功时更新，避免一次抖动抹掉信息。
                row.LastLatencyMs = probe.Result.Ok ? probe.Result.LatencyMs : null;
                if (probe.Result.Ok)
                {
                    row.ServerVersion = probe.Result.ServerVersion;
                    row.ServerPlatform = probe.Result.Platform;
                    if (probe.Result.ServerId is { } serverId) row.ServerId = serverId;
                }
            }
            await db.SaveChangesAsync(cancellationToken);
        }, cancellationToken);
    }

    private sealed record ProbeResult(int ConnectionId, ConnectionTestResult Result);
}
