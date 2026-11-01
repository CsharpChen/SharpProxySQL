using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using SharpProxySQL.Core.Contracts;
using SharpProxySQL.Core.Entities;
using SharpProxySQL.Core.Runtime;
using SharpProxySQL.Core.Security;
using SharpProxySQL.Data;
using SharpProxySQL.MySql;

namespace SharpProxySQL.Api.Services;

/// <summary>
/// 自动切回：旧主库自动回归完成并持续追平后，把主库角色交还给原主库，原新主库降级为从库（设计 14.10）。
/// </summary>
/// <remarks>
/// 只在 GTID 模式下生效：切回要求“原主已执行当前主库全部事务”的精确判定。
/// 稳定窗口 FailbackDelaySec 过滤恢复抖动，任务失败按 AutoFailoverCooldownSec 冷却，成功后不再切回。
/// </remarks>
public sealed class FailbackService : BackgroundService
{
    // 巡检节奏：稳定窗口按秒计，5 秒轮询可保证切回及时且不打爆 SQLite。
    private static readonly TimeSpan TickInterval = TimeSpan.FromSeconds(5);
    // 配置缓存有效期：改配置后尽快生效，同时避免每轮读库。
    private static readonly TimeSpan ConfigReloadInterval = TimeSpan.FromSeconds(10);

    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly MySqlControlPlane _mysql;
    private readonly FailoverService _failover;
    private readonly FailoverJobStore _jobs;
    private readonly ProxyRuntimeState _runtime;
    private readonly ILogger<FailbackService> _logger;

    // 以下字典均按项目隔离：稳定窗口起点、失败冷却截止、待判定结果的切回任务、已记录状态文案。
    private readonly ConcurrentDictionary<int, DateTimeOffset> _readySince = new();
    private readonly ConcurrentDictionary<int, DateTimeOffset> _cooldownUntil = new();
    private readonly ConcurrentDictionary<int, string> _pendingJobs = new();
    private readonly ConcurrentDictionary<int, string> _logged = new();

    private List<FailbackConfig> _configs = new();
    private DateTimeOffset _configsLoadedAt;

    public FailbackService(
        IDbContextFactory<AppDbContext> dbFactory,
        MySqlControlPlane mysql,
        FailoverService failover,
        FailoverJobStore jobs,
        ProxyRuntimeState runtime,
        ILogger<FailbackService> logger)
    {
        _dbFactory = dbFactory;
        _mysql = mysql;
        _failover = failover;
        _jobs = jobs;
        _runtime = runtime;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await TickAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "自动切回巡检失败");
            }

            try
            {
                await Task.Delay(TickInterval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <summary>单轮巡检：重载配置、判定上一任务结果、逐项目检查是否满足切回条件（设计 14.10）。</summary>
    private async Task TickAsync(CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        if (now - _configsLoadedAt >= ConfigReloadInterval)
        {
            _configs = await LoadConfigsAsync(cancellationToken);
            _configsLoadedAt = now;
        }
        if (_configs.Count == 0) return;

        foreach (var config in _configs)
        {
            // 自动任务提交后按结果决定冷却：成功清理状态，失败进入冷却避免每轮重试（设计 14.10）。
            if (_pendingJobs.TryGetValue(config.ProjectId, out var pendingJobId))
            {
                var pendingJob = _jobs.Get(pendingJobId);
                if (pendingJob is null)
                {
                    _pendingJobs.TryRemove(config.ProjectId, out _);
                }
                else if (!pendingJob.Done)
                {
                    continue;
                }
                else
                {
                    _pendingJobs.TryRemove(config.ProjectId, out _);
                    if (!pendingJob.Success)
                    {
                        _cooldownUntil[config.ProjectId] =
                            DateTimeOffset.UtcNow.AddSeconds(config.AutoFailoverCooldownSec);
                        _logger.LogCritical("自动切回任务失败（project={ProjectId} job={JobId}）：{Message}",
                            config.ProjectId, pendingJobId, pendingJob.Message);
                    }
                    else
                    {
                        _cooldownUntil.TryRemove(config.ProjectId, out _);
                        _logged.TryRemove(config.ProjectId, out _);
                    }
                }
            }

            if (_runtime.IsSwitching(config.ProjectId)) continue;
            if (_jobs.ActiveForProject(config.ProjectId) is { Done: false }) continue;
            if (_cooldownUntil.TryGetValue(config.ProjectId, out var until) && now < until) continue;

            await TryFailbackAsync(config, now, cancellationToken);
        }
    }

    /// <summary>检查待切回节点是否追平且稳定；满足稳定窗口后提交与手动提升相同的切换管线。</summary>
    private async Task TryFailbackAsync(FailbackConfig config, DateTimeOffset now, CancellationToken cancellationToken)
    {
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);

            var relation = await db.ReplicationRelations.AsNoTracking()
                .FirstOrDefaultAsync(r => r.ProjectId == config.ProjectId, cancellationToken);
            if (relation is null ||
                !string.Equals(relation.GtidMode, "ON", StringComparison.OrdinalIgnoreCase))
            {
                ResetReady(config.ProjectId);
                LogOnce(config.ProjectId, "no-gtid", "复制关系未启用 GTID，自动切回不可用");
                return;
            }

            var master = relation.MasterConnId is { } masterId
                ? await db.Connections.AsNoTracking()
                    .FirstOrDefaultAsync(c => c.Id == masterId && c.ProjectId == config.ProjectId, cancellationToken)
                : await db.Connections.AsNoTracking()
                    .FirstOrDefaultAsync(c => c.ProjectId == config.ProjectId && c.Role == "master", cancellationToken);
            if (master is null || !master.Enabled)
            {
                ResetReady(config.ProjectId);
                LogOnce(config.ProjectId, "no-master", "缺少可用的当前主库，暂不自动切回");
                return;
            }

            // 待切回节点：已完成自动回归（非 PendingRejoin）且仍保留待切回标记（设计 14.10）。
            var pendingTargets = await db.Connections.AsNoTracking()
                .Where(c => c.ProjectId == config.ProjectId && c.Role == "slave" && c.FailbackPending)
                .OrderBy(c => c.Id)
                .ToListAsync(cancellationToken);
            if (pendingTargets.Count == 0)
            {
                ResetReady(config.ProjectId);
                _logged.TryRemove(config.ProjectId, out _);
                return;
            }

            var target = pendingTargets.FirstOrDefault(c => c.Enabled && !c.PendingRejoin);
            if (target is null)
            {
                // 目标存在但不可用时必须暴露原因：否则连接停在“停用 / 待回归”时切回会永久静默（设计 14.10）。
                ResetReady(config.ProjectId);
                var blocked = pendingTargets[0];
                if (blocked.PendingRejoin)
                {
                    LogOnce(config.ProjectId, "target-rejoining",
                        $"待切回节点 {blocked.Name} 仍在自动回归，暂不切回");
                }
                else
                {
                    LogOnce(config.ProjectId, "target-disabled",
                        $"待切回节点 {blocked.Name} 当前已停用，启用后才会自动切回");
                }
                return;
            }

            // 当前主库必须在线且可写：主库故障由故障转移接管，此时切回会把写入引到未确认的旧主（设计 14.10）。
            var masterHealth = await _mysql.CheckMasterHealthAsync(master, cancellationToken);
            if (!masterHealth.SelectOk || !masterHealth.Writable)
            {
                ResetReady(config.ProjectId);
                LogOnce(config.ProjectId, "master-unhealthy", $"当前主库 {master.Name} 不健康，暂停自动切回");
                return;
            }

            var status = await _mysql.GetSlaveStatusAsync(target, target.Id, true, cancellationToken);
            if (!status.Configured ||
                !string.Equals(status.SlaveIoRunning, "Yes", StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(status.SlaveSqlRunning, "Yes", StringComparison.OrdinalIgnoreCase) ||
                status.LastIoErrno != 0 || status.LastSqlErrno != 0)
            {
                ResetReady(config.ProjectId);
                LogOnce(config.ProjectId, "replication-broken",
                    $"待切回节点 {target.Name} 复制未正常运行，暂停自动切回");
                return;
            }

            // 追平判定：当前主库已执行的全部事务都必须已在待切回节点执行，不能只看 Retrieved。
            string? masterExecuted;
            try
            {
                masterExecuted = (await _mysql.GetMasterStatusAsync(master, cancellationToken)).GtidExecuted;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "读取当前主库 GTID 失败（project={ProjectId}）", config.ProjectId);
                ResetReady(config.ProjectId);
                return;
            }
            if (!GtidSet.IsSubset(masterExecuted, status.ExecutedGtidSet))
            {
                ResetReady(config.ProjectId);
                LogOnce(config.ProjectId, "not-caught-up", $"待切回节点 {target.Name} 尚未追平，等待追平后切回");
                return;
            }

            // 稳定窗口：任一条不满足都会清零计时，恢复抖动不会立即触发切回（设计 14.10）。
            var readySince = _readySince.GetOrAdd(config.ProjectId, now);
            if (now - readySince < TimeSpan.FromSeconds(config.FailbackDelaySec))
            {
                LogOnce(config.ProjectId, "waiting",
                    $"旧主库 {target.Name} 已追平，{config.FailbackDelaySec} 秒稳定窗口后自动切回");
                return;
            }

            _readySince.TryRemove(config.ProjectId, out _);
            _logged.TryRemove(config.ProjectId, out _);
            var jobId = await _failover.StartSwitchoverAsync(config.ProjectId, target.Id, "failback", cancellationToken);
            _pendingJobs[config.ProjectId] = jobId;
            _logger.LogWarning("自动切回已提交：project={ProjectId} target={Target} job={JobId}",
                config.ProjectId, target.Name, jobId);
        }
        catch (BusinessException ex) when (ex.Code == ErrorCodes.Concurrent)
        {
            // 已有切换任务在执行，下一轮重新判断。
        }
        catch (Exception ex)
        {
            // 异常也进入冷却，避免每个巡检周期重复尝试并刷 Critical 日志。
            _cooldownUntil[config.ProjectId] = DateTimeOffset.UtcNow.AddSeconds(config.AutoFailoverCooldownSec);
            _logger.LogCritical(ex, "自动切回检查失败（project={ProjectId}）", config.ProjectId);
        }
    }

    /// <summary>只加载已启用且开启自动切回的项目配置；读取失败返回空表，下一轮重试。</summary>
    private async Task<List<FailbackConfig>> LoadConfigsAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
            var enabledProjectIds = await db.Projects.AsNoTracking()
                .Where(p => p.Enabled)
                .Select(p => p.Id)
                .ToListAsync(cancellationToken);
            var rows = await db.FailoverConfigs.AsNoTracking()
                .Where(c => c.AutoFailback)
                .ToListAsync(cancellationToken);
            return rows
                .Where(row => enabledProjectIds.Contains(row.ProjectId))
                .Select(row => new FailbackConfig(
                    row.ProjectId,
                    row.AutoFailoverCooldownSec,
                    Math.Max(0, row.FailbackDelaySec)))
                .ToList();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "加载自动切回配置失败");
            return new List<FailbackConfig>();
        }
    }

    /// <summary>清除稳定窗口计时：任一前提条件不满足都重新计时（设计 14.10）。</summary>
    private void ResetReady(int projectId) => _readySince.TryRemove(projectId, out _);

    /// <summary>同一项目同一状态只记录一次，状态变化才重新记录，避免恢复期间刷屏。</summary>
    private void LogOnce(int projectId, string reason, string message)
    {
        if (_logged.TryGetValue(projectId, out var last) && last == reason) return;
        _logged[projectId] = reason;
        _logger.LogInformation("自动切回状态（project={ProjectId}）：{Message}", projectId, message);
    }

    /// <summary>巡检所需的切回配置快照，避免每轮重复访问实体。</summary>
    private sealed record FailbackConfig(int ProjectId, int AutoFailoverCooldownSec, int FailbackDelaySec);
}
