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
/// Periodic master health probe, proxy write-failure signal and auto failover coordinator (design 14.7 / 17).
/// </summary>
/// <remarks>配置每 5 秒重载；候选缺失日志按项目去重，避免故障期间刷屏（设计 14.1）。</remarks>
public sealed class FailoverMonitorService : BackgroundService
{
    // 配置缓存有效期：兼顾改配置后尽快生效与巡检不打爆 SQLite。
    private static readonly TimeSpan ConfigReloadInterval = TimeSpan.FromSeconds(5);
    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly MySqlControlPlane _mysql;
    private readonly FailoverService _failover;
    private readonly ProxyRuntimeState _runtime;
    private readonly MasterHealthState _healthState;
    private readonly MasterFailureTracker _writeFailures;
    private readonly FailoverJobStore _jobs;
    private readonly ConnectionTestTicketStore _tickets;
    private readonly ILogger<FailoverMonitorService> _logger;

    // 以下字典均按项目隔离：连续健康失败数、下次探活时间、冷却截止、已记录的候选缺失原因、待判定结果的自动任务。
    private readonly ConcurrentDictionary<int, int> _healthFailures = new();
    private readonly ConcurrentDictionary<int, DateTimeOffset> _nextHealthCheck = new();
    private readonly ConcurrentDictionary<int, DateTimeOffset> _cooldownUntil = new();
    private readonly ConcurrentDictionary<int, string> _candidateMissLogged = new();
    private readonly ConcurrentDictionary<int, string> _pendingJobs = new();

    private List<AutoConfig> _configs = new();
    private DateTimeOffset _configsLoadedAt;

    public FailoverMonitorService(
        IDbContextFactory<AppDbContext> dbFactory,
        MySqlControlPlane mysql,
        FailoverService failover,
        ProxyRuntimeState runtime,
        MasterHealthState healthState,
        MasterFailureTracker writeFailures,
        FailoverJobStore jobs,
        ConnectionTestTicketStore tickets,
        ILogger<FailoverMonitorService> logger)
    {
        _dbFactory = dbFactory;
        _mysql = mysql;
        _failover = failover;
        _runtime = runtime;
        _healthState = healthState;
        _writeFailures = writeFailures;
        _jobs = jobs;
        _tickets = tickets;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // 进行中的任务只存内存，进程重启后无法续跑，统一标记失败（设计 14.2）。
        _jobs.FailRunningJobsOnStartup();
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
                _logger.LogWarning(ex, "自动故障转移巡检失败");
            }

            try
            {
                await Task.Delay(1000, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <summary>单轮巡检：重载配置、汇总触发信号、执行冷却判断并提交自动转移（设计 14.7）。</summary>
    private async Task TickAsync(CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        if (now - _configsLoadedAt >= ConfigReloadInterval)
        {
            _configs = await LoadAutoConfigsAsync(cancellationToken);
            _configsLoadedAt = now;
        }

        _jobs.CleanupExpired();
        _tickets.CleanupExpired();

        foreach (var config in _configs)
        {
            // 自动任务提交后只按任务结果决定是否冷却：成功不冷却（新主再故障应立即转移），
            // 失败才进入冷却，避免每个巡检周期重复尝试（设计 14.7）。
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
                        _logger.LogCritical("自动故障转移任务失败（project={ProjectId} job={JobId}）：{Message}",
                            config.ProjectId, pendingJobId, pendingJob.Message);
                    }
                }
            }

            if (_runtime.IsSwitching(config.ProjectId)) continue;

            var proxyFailures = _writeFailures.Failures(config.ProjectId);
            // 数据面写失败与健康探活是两条独立信号，任一达到阈值即触发（设计 14.7）。
            var trigger = proxyFailures >= config.FailureThreshold;

            if (config.MasterHealthEnabled && !trigger)
            {
                var next = _nextHealthCheck.GetValueOrDefault(config.ProjectId, DateTimeOffset.MinValue);
                if (now >= next)
                {
                    var healthy = await ProbeAsync(config, now, cancellationToken);
                    if (healthy)
                    {
                        _healthFailures.TryRemove(config.ProjectId, out _);
                        // 正常时按配置间隔；用探活开始时刻计时，避免探活耗时缩短间隔（设计 14.1）。
                        _nextHealthCheck[config.ProjectId] = now.AddSeconds(config.MasterHealthIntervalSec);
                    }
                    else
                    {
                        // 失败后 1 秒复探：空闲系统不再被探活间隔拖到 20 秒以上（设计 14.1 / 14.7）。
                        _nextHealthCheck[config.ProjectId] = DateTimeOffset.UtcNow.AddSeconds(1);
                        var failures = _healthFailures.AddOrUpdate(config.ProjectId, 1, (_, value) => value + 1);
                        if (failures >= config.FailureThreshold)
                        {
                            _logger.LogCritical(
                                "主库连续 {Failures} 次健康检查失败（project={ProjectId}），准备自动故障转移",
                                failures, config.ProjectId);
                            trigger = true;
                        }
                    }
                }
            }

            if (!trigger) continue;
            // 冷却期内不再触发，失败路径同样进入冷却（设计 14.7）。
            if (_cooldownUntil.TryGetValue(config.ProjectId, out var until) && now < until) continue;

            await TryAutoFailoverAsync(config, cancellationToken);
        }
    }

    /// <summary>主库探活：SELECT 1 且可写才算健康，快照写入共享状态供监控页复用（设计 13.6）。</summary>
    private async Task<bool> ProbeAsync(AutoConfig config, DateTimeOffset now, CancellationToken cancellationToken)
    {
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
            var master = await ResolveMasterAsync(db, config.ProjectId, cancellationToken);
            if (master is null) return false;

            var result = await _mysql.CheckMasterHealthAsync(master, cancellationToken,
                MySqlControlPlane.FailoverProbeTimeoutSec);
            var healthy = result.SelectOk && result.Writable;
            _healthState.Set(config.ProjectId, new MasterHealthSnapshot
            {
                SelectOk = result.SelectOk,
                ReadOnlyOff = result.ReadOnlyOff,
                Writable = result.Writable,
                CheckedAt = now
            });
            if (healthy) _healthState.ResetFailure(config.ProjectId);
            return healthy;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "主库健康检查异常（project={ProjectId}）", config.ProjectId);
            return false;
        }
    }

    /// <summary>
    /// 选主并提交与手动提升相同的管线；无可用候选只记一次 Critical，不进入冷却（设计 14.7）。
    /// </summary>
    private async Task TryAutoFailoverAsync(AutoConfig config, CancellationToken cancellationToken)
    {
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
            var candidates = await db.FailoverCandidates.AsNoTracking()
                .Where(c => c.ProjectId == config.ProjectId)
                .OrderBy(c => c.Priority)
                .ToListAsync(cancellationToken);
            if (candidates.Count == 0)
            {
                var hasSlaves = await db.Connections.AsNoTracking()
                    .AnyAsync(c => c.ProjectId == config.ProjectId && c.Role == "slave", cancellationToken);
                LogCandidateMissOnce(config.ProjectId, hasSlaves ? "no-candidates" : "no-slaves",
                    hasSlaves
                        ? "当前项目未配置候选从库，无法自动切换"
                        : "当前项目没有从库（零从库拓扑），无法自动切换；请改用手动模式或补充从库");
                return;
            }

            var relation = await db.ReplicationRelations.AsNoTracking()
                .FirstOrDefaultAsync(r => r.ProjectId == config.ProjectId, cancellationToken);
            var gtid = string.Equals(relation?.GtidMode, "ON", StringComparison.OrdinalIgnoreCase);
            var master = await ResolveMasterAsync(db, config.ProjectId, cancellationToken);

            var candidateIds = candidates.Select(c => c.ConnectionId).ToList();
            var slaves = await db.Connections.AsNoTracking()
                .Where(c => c.ProjectId == config.ProjectId && candidateIds.Contains(c.Id))
                .ToListAsync(cancellationToken);
            var byId = slaves.ToDictionary(c => c.Id);

            // 旧主可达性最多探测一次：仅当候选 IO 线程已停时，用它区分“主库故障”和“复制故障”（设计 14.3/14.7）。
            var masterReachable = new Lazy<Task<bool>>(
                () => _mysql.IsReachableAsync(master, cancellationToken, MySqlControlPlane.FailoverProbeTimeoutSec),
                LazyThreadSafetyMode.ExecutionAndPublication);

            // 候选并行探测：不可达候选不再串行等满建连超时，避免把切换拖到十秒级（设计 14.7）。
            var evaluated = await Task.WhenAll(candidates.Select(candidate =>
                EvaluateCandidateAsync(candidate, byId, gtid, config, masterReachable, cancellationToken)));

            // 数据新鲜度（未验证最差）优先，再比复制延迟、响应耗时，最后按 Priority 兜底；同分保留候选顺序。
            CandidatePick? best = null;
            foreach (var pick in evaluated)
            {
                if (pick is null) continue;
                if (best is null || pick.Score.CompareTo(best.Score) < 0) best = pick;
            }

            var selected = best?.Connection;
            if (selected is null)
            {
                LogCandidateMissOnce(config.ProjectId, "unusable",
                    "没有通过校验的候选从库（停用/复制异常/未追平/主库仍可达），不会自动切换");
                return;
            }

            _candidateMissLogged.TryRemove(config.ProjectId, out _);
            var jobId = await _failover.StartPromoteAsync(config.ProjectId, selected.Name, "auto", cancellationToken);
            // 任务结果在后续巡检中判定：运行中跳过，失败才冷却（设计 14.7）。
            _pendingJobs[config.ProjectId] = jobId;
            _healthFailures.TryRemove(config.ProjectId, out _);
            _writeFailures.Reset(config.ProjectId);
            _logger.LogWarning("自动故障转移已提交：project={ProjectId} target={Target} job={JobId}",
                config.ProjectId, selected.Name, jobId);
        }
        catch (BusinessException ex) when (ex.Code == ErrorCodes.Concurrent)
        {
            // Another failover for this project is already running.
        }
        catch (Exception ex)
        {
            // 异常也进入冷却，避免每个 tick 重复尝试并刷 Critical 日志。
            _cooldownUntil[config.ProjectId] = DateTimeOffset.UtcNow.AddSeconds(config.AutoFailoverCooldownSec);
            _logger.LogCritical(ex, "自动故障转移失败（project={ProjectId}）", config.ProjectId);
        }
    }

    /// <summary>单个候选的校验与打分；不可用返回 null，异常按不可用处理，不影响其它候选（设计 14.7）。</summary>
    private async Task<CandidatePick?> EvaluateCandidateAsync(FailoverCandidate candidate,
        IReadOnlyDictionary<int, Connection> byId, bool gtid, AutoConfig config,
        Lazy<Task<bool>> masterReachable, CancellationToken cancellationToken)
    {
        try
        {
            if (!byId.TryGetValue(candidate.ConnectionId, out var slave) || !slave.Enabled) return null;
            var status = await _mysql.GetSlaveStatusAsync(slave, slave.Id, gtid, cancellationToken,
                MySqlControlPlane.FailoverProbeTimeoutSec);
            if (!status.Configured) return null;
            if (!string.Equals(status.SlaveSqlRunning, "Yes", StringComparison.OrdinalIgnoreCase)) return null;

            var unverified = 0;
            if (string.Equals(status.SlaveIoRunning, "Yes", StringComparison.OrdinalIgnoreCase))
            {
                var caughtUp = gtid
                    ? GtidSet.IsCaughtUp(status.ExecutedGtidSet, status.RetrievedGtidSet)
                    : status.SecondsBehindMaster is { } lag && lag <= config.PromoteMaxLagSec;
                if (!caughtUp) return null;
            }
            else
            {
                // IO down: catch-up cannot be verified. Accept the replica only when the old
                // master is unreachable, matching the promotion pipeline (design 14.3/14.7).
                if (await masterReachable.Value) return null;
                unverified = 1;
            }

            // 一次只读探测换取真实响应耗时，作为“最快”的次级依据；探测失败按最慢处理。
            var latency = int.MaxValue;
            var probe = await _mysql.TestAsync(slave, cancellationToken, MySqlControlPlane.FailoverProbeTimeoutSec);
            if (probe.Ok) latency = probe.LatencyMs ?? 0;

            return new CandidatePick(slave, (unverified, status.SecondsBehindMaster ?? 0, latency, candidate.Priority));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "候选从库探测失败（project={ProjectId} connection={ConnectionId}）",
                config.ProjectId, candidate.ConnectionId);
            return null;
        }
    }

    /// <summary>只加载已启用项目的 auto 模式配置；读取失败时返回空表，下一轮重试。</summary>
    private async Task<List<AutoConfig>> LoadAutoConfigsAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
            var enabledProjectIds = await db.Projects.AsNoTracking()
                .Where(p => p.Enabled)
                .Select(p => p.Id)
                .ToListAsync(cancellationToken);
            var rows = await db.FailoverConfigs.AsNoTracking()
                .Where(c => c.Mode == "auto")
                .ToListAsync(cancellationToken);
            return rows
                .Where(row => enabledProjectIds.Contains(row.ProjectId))
                .Select(row => new AutoConfig(
                    row.ProjectId,
                    row.FailureThreshold,
                    row.MasterHealthEnabled,
                    row.MasterHealthIntervalSec,
                    row.PromoteMaxLagSec,
                    row.AutoFailoverCooldownSec))
                .ToList();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "加载自动故障转移配置失败");
            return new List<AutoConfig>();
        }
    }

    /// <summary>同一项目同一原因只记一次 Critical，原因变化才重新记录（设计 14.1 / 14.7）。</summary>
    private void LogCandidateMissOnce(int projectId, string reason, string message)
    {
        if (_candidateMissLogged.TryGetValue(projectId, out var last) && last == reason) return;
        _candidateMissLogged[projectId] = reason;
        _logger.LogCritical("自动故障转移已触发，但{Reason}（project={ProjectId}）", message, projectId);
    }

    /// <summary>优先按复制关系的 MasterConnId 定位主库，缺失时回退 Role=master（设计 14.5）。</summary>
    private static async Task<Connection?> ResolveMasterAsync(
        AppDbContext db, int projectId, CancellationToken cancellationToken)
    {
        var relation = await db.ReplicationRelations.AsNoTracking()
            .FirstOrDefaultAsync(r => r.ProjectId == projectId, cancellationToken);
        if (relation?.MasterConnId is { } masterId)
        {
            var byRelation = await db.Connections.AsNoTracking()
                .FirstOrDefaultAsync(c => c.Id == masterId && c.ProjectId == projectId, cancellationToken);
            if (byRelation is not null) return byRelation;
        }
        return await db.Connections.AsNoTracking()
            .FirstOrDefaultAsync(c => c.ProjectId == projectId && c.Role == "master", cancellationToken);
    }

    /// <summary>候选评分结果；元组顺序与比较语义对应“最新鲜、延迟最低、响应最快、优先级最高”。</summary>
    private sealed record CandidatePick(Connection Connection, (int Unverified, int Lag, int Latency, int Priority) Score);

    /// <summary>巡检所需的自动转移配置快照，避免每轮重复访问实体。</summary>
    private sealed record AutoConfig(
        int ProjectId,
        int FailureThreshold,
        bool MasterHealthEnabled,
        int MasterHealthIntervalSec,
        int PromoteMaxLagSec,
        int AutoFailoverCooldownSec);
}
