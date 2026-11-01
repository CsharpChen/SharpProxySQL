using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using SharpProxySQL.Api.Contracts;
using SharpProxySQL.Api.Infrastructure;
using SharpProxySQL.Core.Contracts;
using SharpProxySQL.Core.Entities;
using SharpProxySQL.Core.Runtime;
using SharpProxySQL.Core.Security;
using SharpProxySQL.Data;
using SharpProxySQL.MySql;
using SharpProxySQL.Proxy;

namespace SharpProxySQL.Api.Services;

/// <summary>Failover configuration, manual promotion and the five-step switch pipeline (design 14).</summary>
/// <remarks>同一项目单任务串行执行；失败回滚边界取决于是否已完成提升（设计 14.4）。</remarks>
public sealed class FailoverService
{
    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly SqliteWriteGate _gate;
    private readonly MySqlControlPlane _mysql;
    private readonly FailoverJobStore _jobs;
    private readonly ProxyRuntimeState _runtime;
    private readonly ProjectConfigProvider _configProvider;
    private readonly BackendPool _pool;
    private readonly MasterFailureTracker _writeFailures;
    private readonly ConnectionStringProtector _protector;
    private readonly ILogger<FailoverService> _logger;
    // 保证“检查进行中任务 + 创建任务”原子，避免并发请求各起一个任务（设计 14.2）。
    private readonly object _startLock = new();

    public FailoverService(
        IDbContextFactory<AppDbContext> dbFactory,
        SqliteWriteGate gate,
        MySqlControlPlane mysql,
        FailoverJobStore jobs,
        ProxyRuntimeState runtime,
        ProjectConfigProvider configProvider,
        BackendPool pool,
        MasterFailureTracker writeFailures,
        ConnectionStringProtector protector,
        ILogger<FailoverService> logger)
    {
        _dbFactory = dbFactory;
        _gate = gate;
        _mysql = mysql;
        _jobs = jobs;
        _runtime = runtime;
        _configProvider = configProvider;
        _pool = pool;
        _writeFailures = writeFailures;
        _protector = protector;
        _logger = logger;
    }

    /// <summary>读取故障转移配置；从未保存过时返回 Configured=false 的默认值（设计 14.1）。</summary>
    public async Task<FailoverConfigDto> GetConfigAsync(int projectId, CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        await ProjectGuard.RequireAsync(db, projectId, cancellationToken);
        var config = await db.FailoverConfigs.AsNoTracking()
            .FirstOrDefaultAsync(c => c.ProjectId == projectId, cancellationToken);
        if (config is null) return new FailoverConfigDto { Configured = false };

        var candidates = await LoadCandidatesAsync(db, projectId, cancellationToken);
        return ToDto(config, candidates);
    }

    /// <summary>保存配置与候选（全量替换）；返回的风险提示只提示不阻断（设计 14.1）。</summary>
    public async Task<(FailoverConfigDto Config, string? Warning)> SaveConfigAsync(
        int projectId, FailoverConfigRequest request, CancellationToken cancellationToken = default)
    {
        var mode = string.IsNullOrWhiteSpace(request.Mode) ? "manual" : request.Mode.Trim().ToLowerInvariant();
        if (mode is not ("manual" or "auto"))
            throw new BusinessException(ErrorCodes.Validation, "无效的转移模式");

        var checkInterval = request.CheckIntervalSec ?? 10;
        if (checkInterval is < 1 or > 3600)
            throw new BusinessException(ErrorCodes.Validation, "健康检测间隔需在 1-3600 秒之间");
        var threshold = request.FailureThreshold ?? 2;
        if (threshold is < 1 or > 100)
            throw new BusinessException(ErrorCodes.Validation, "连续失败次数需在 1-100 之间");
        var healthInterval = request.MasterHealthIntervalSec ?? 3;
        if (healthInterval is < 1 or > 3600)
            throw new BusinessException(ErrorCodes.Validation, "健康检查间隔需在 1-3600 秒之间");
        var failbackDelay = request.FailbackDelaySec ?? 120;
        if (failbackDelay is < 0 or > 86400)
            throw new BusinessException(ErrorCodes.Validation, "切回等待时间需在 0-86400 秒之间");
        var promoteMaxLag = request.PromoteMaxLagSec ?? 0;
        if (promoteMaxLag is < 0 or > 86400)
            throw new BusinessException(ErrorCodes.Validation, "允许的最大延迟需在 0-86400 秒之间");
        var catchUpTimeout = request.PromoteCatchUpTimeoutSec ?? 10;
        if (catchUpTimeout is < 1 or > 600)
            throw new BusinessException(ErrorCodes.Validation, "追平等待上限需在 1-600 秒之间");
        var cooldown = request.AutoFailoverCooldownSec ?? 60;
        if (cooldown is < 0 or > 86400)
            throw new BusinessException(ErrorCodes.Validation, "自动转移冷却时间需在 0-86400 秒之间");

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        await ProjectGuard.RequireAsync(db, projectId, cancellationToken);

        List<int>? candidateIds = null;
        if (request.Candidates is not null)
        {
            if (request.Candidates.Count > 64)
                throw new BusinessException(ErrorCodes.Validation, "候选从库最多 64 个");
            candidateIds = request.Candidates.Select(c => c.ConnectionId).ToList();
            if (candidateIds.Distinct().Count() != candidateIds.Count)
                throw new BusinessException(ErrorCodes.Validation, "候选从库不能重复");
            var slaves = await db.Connections.AsNoTracking()
                .Where(c => c.ProjectId == projectId && c.Role == "slave")
                .Select(c => new { c.Id, c.Enabled, c.PendingRejoin })
                .ToListAsync(cancellationToken);
            if (candidateIds.Any(id => slaves.All(s => s.Id != id)))
                throw new BusinessException(ErrorCodes.Validation, "候选从库必须是当前项目的从库");
            // 待回归旧主处于只读+停用状态，提升它会与回归巡检冲突（设计 14.9）。
            if (candidateIds.Any(id => slaves.First(s => s.Id == id).PendingRejoin))
                throw new BusinessException(ErrorCodes.Validation, "待自动回归的旧主库不能作为候选从库");
            if (candidateIds.Any(id => !slaves.First(s => s.Id == id).Enabled))
                throw new BusinessException(ErrorCodes.Validation, "候选从库已停用，请先启用后再加入候选");
        }

        string? warning = null;
        // 配置与候选在同一写门内更新，保持 SQLite 单写者语义（设计 5.5）。
        await _gate.WriteAsync(async () =>
        {
            var config = await db.FailoverConfigs.FirstOrDefaultAsync(c => c.ProjectId == projectId, cancellationToken);
            if (config is null)
            {
                config = new FailoverConfig { ProjectId = projectId };
                db.FailoverConfigs.Add(config);
            }

            config.Mode = mode;
            config.CheckIntervalSec = checkInterval;
            config.FailureThreshold = threshold;
            config.MasterHealthEnabled = request.MasterHealthEnabled ?? config.MasterHealthEnabled;
            config.MasterHealthIntervalSec = healthInterval;
            config.AutoSwitchWriteRoute = request.AutoSwitchWriteRoute ?? config.AutoSwitchWriteRoute;
            // 追平/冷却参数此前只能通过配置文件调整，前端无法修改；此处随保存一并落库（设计 14.3 / 14.7）。
            config.PromoteMaxLagSec = promoteMaxLag;
            config.PromoteCatchUpTimeoutSec = catchUpTimeout;
            config.AutoFailoverCooldownSec = cooldown;
            config.AutoFailback = request.AutoFailback ?? config.AutoFailback;
            config.FailbackDelaySec = failbackDelay;

            if (candidateIds is not null)
            {
                // 全量替换候选：Priority 按请求数组顺序重排为 1..N（设计 14.1）。
                var existing = await db.FailoverCandidates
                    .Where(c => c.ProjectId == projectId).ToListAsync(cancellationToken);
                db.FailoverCandidates.RemoveRange(existing);
                var now = DateTimeOffset.UtcNow;
                for (var index = 0; index < candidateIds.Count; index++)
                {
                    db.FailoverCandidates.Add(new FailoverCandidate
                    {
                        ProjectId = projectId,
                        ConnectionId = candidateIds[index],
                        Priority = index + 1,
                        CreatedAt = now
                    });
                }
            }

            await db.SaveChangesAsync(cancellationToken);
        }, cancellationToken);

        var saved = await db.FailoverConfigs.AsNoTracking()
            .FirstOrDefaultAsync(c => c.ProjectId == projectId, cancellationToken);
        var candidates = await LoadCandidatesAsync(db, projectId, cancellationToken);
        var dto = ToDto(saved!, candidates);
        // 自动模式无候选仍允许保存，仅以 warning 提醒，避免阻断用户先建配置（设计 14.1）。
        if (dto.Mode == "auto" && dto.Candidates.Count == 0)
        {
            var hasSlaves = await db.Connections.AsNoTracking()
                .AnyAsync(c => c.ProjectId == projectId && c.Role == "slave", cancellationToken);
            warning = hasSlaves
                ? "自动故障转移已启用但未配置候选从库，故障时不会自动切换；请补充候选或改用手动模式"
                : "当前项目没有从库（零从库拓扑），自动故障转移不会生效，建议改用手动模式";
        }
        return (dto, warning);
    }

    /// <summary>手动提升入口；要求连接名精确匹配与候选归属，防误操作后转后台任务执行（设计 14.2）。</summary>
    public async Task<string> StartPromoteAsync(
        int projectId, string? connectionName, string source, CancellationToken cancellationToken = default)
    {
        var name = (connectionName ?? "").Trim();
        if (name.Length == 0)
            throw new BusinessException(ErrorCodes.Validation, "请选择要提升的候选从库");

        int targetId;
        await using (var db = await _dbFactory.CreateDbContextAsync(cancellationToken))
        {
            await ProjectGuard.RequireAsync(db, projectId, cancellationToken);
            var hasCandidates = await db.FailoverCandidates.AnyAsync(c => c.ProjectId == projectId, cancellationToken);
            if (!hasCandidates)
                throw new BusinessException(ErrorCodes.RuleViolation, "请先配置候选从库");

            var target = await db.Connections.AsNoTracking()
                .FirstOrDefaultAsync(c => c.ProjectId == projectId && c.Role == "slave" && c.Name == name, cancellationToken);
            if (target is null)
                throw new BusinessException(ErrorCodes.RuleViolation, "连接名称不匹配，请重新输入候选从库的连接名称");
            if (target.PendingRejoin)
                throw new BusinessException(ErrorCodes.RuleViolation, "该连接是待自动回归的旧主库，不能提升为新主库");

            var inCandidates = await db.FailoverCandidates
                .AnyAsync(c => c.ProjectId == projectId && c.ConnectionId == target.Id, cancellationToken);
            if (!inCandidates)
                throw new BusinessException(ErrorCodes.RuleViolation, "目标从库不在候选列表中");

            targetId = target.Id;
        }

        return CreateAndRunJob(projectId, targetId, name, source);
    }

    /// <summary>
    /// 自动切回入口：目标必须是已完成自动回归、等待切回的旧主库（设计 14.10）。
    /// 切回不使用候选列表，避免旧主库因不在候选中而永远无法回到原位。
    /// </summary>
    public async Task<string> StartSwitchoverAsync(
        int projectId, int targetId, string source, CancellationToken cancellationToken = default)
    {
        string name;
        await using (var db = await _dbFactory.CreateDbContextAsync(cancellationToken))
        {
            await ProjectGuard.RequireAsync(db, projectId, cancellationToken);
            var target = await db.Connections.AsNoTracking()
                .FirstOrDefaultAsync(c => c.Id == targetId && c.ProjectId == projectId, cancellationToken);
            if (target is null || target.Role != "slave")
                throw new BusinessException(ErrorCodes.NotFound, "切回目标必须是当前项目的从库");
            if (!target.Enabled || target.PendingRejoin)
                throw new BusinessException(ErrorCodes.RuleViolation, "切回目标尚未完成自动回归");
            if (!target.FailbackPending)
                throw new BusinessException(ErrorCodes.RuleViolation, "该连接不在待切回状态");
            name = target.Name;
        }

        return CreateAndRunJob(projectId, targetId, name, source);
    }

    /// <summary>检查项目内无进行中任务后创建并异步执行管线；同一项目严格串行（设计 14.2）。</summary>
    private string CreateAndRunJob(int projectId, int targetId, string name, string source)
    {
        FailoverJob job;
        lock (_startLock)
        {
            // 同一项目只允许一个进行中的任务（设计 14.2 的 40902）。
            var active = _jobs.ActiveForProject(projectId);
            if (active is { Done: false })
                throw new BusinessException(ErrorCodes.Concurrent, "已有故障转移任务进行中");
            job = _jobs.Create(projectId, name, source);
        }

        _logger.LogWarning("故障转移任务启动：project={ProjectId} target={Target} source={Source}",
            projectId, name, source);
        _ = Task.Run(() => RunAsync(job, targetId), CancellationToken.None);
        return job.JobId;
    }

    /// <summary>按 jobId 查询内存中的任务快照；进程重启后不保留（设计 14.2）。</summary>
    public FailoverJob? GetJob(string jobId) => _jobs.Get(jobId);

    private async Task RunAsync(FailoverJob job, int targetId)
    {
        var projectId = job.ProjectId;
        var stopwatch = Stopwatch.StartNew();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var cancellationToken = timeout.Token;
        var report = new List<string>();
        // 切回与故障转移共用同一管线：差异在封写失败处理、追平严格性与原主库落库后的处理（设计 14.10）。
        var failback = string.Equals(job.Source, "failback", StringComparison.OrdinalIgnoreCase);
        // abortSwitch/promoted 决定失败回滚边界：只有“尚未提升”才允许解除写阻断并恢复旧主可写（设计 14.4）。
        var abortSwitch = false;
        var promoted = false;
        var oldMasterReadOnlySet = false;
        // fencing 成功说明旧主仍在线，才需要在途写排空；不可达时排空没有意义（设计 14.4）。
        var fenced = false;
        Connection? oldMaster = null;
        Connection? target = null;

        try
        {
            FailoverConfig? config;
            string gtidMode;
            await using (var db = await _dbFactory.CreateDbContextAsync(cancellationToken))
            {
                var relation = await db.ReplicationRelations.AsNoTracking()
                    .FirstOrDefaultAsync(r => r.ProjectId == projectId, cancellationToken);
                config = await db.FailoverConfigs.AsNoTracking()
                    .FirstOrDefaultAsync(c => c.ProjectId == projectId, cancellationToken);
                gtidMode = relation?.GtidMode ?? "OFF";

                oldMaster = relation?.MasterConnId is { } masterConnId
                    ? await db.Connections.AsNoTracking()
                        .FirstOrDefaultAsync(c => c.Id == masterConnId && c.ProjectId == projectId, cancellationToken)
                    : await db.Connections.AsNoTracking()
                        .FirstOrDefaultAsync(c => c.ProjectId == projectId && c.Role == "master", cancellationToken);
                target = await db.Connections.AsNoTracking()
                    .FirstOrDefaultAsync(c => c.Id == targetId && c.ProjectId == projectId, cancellationToken);

                if (oldMaster is null)
                    throw new FailoverAbortedException("当前项目缺少主库连接");
            }

            if (target is null)
                throw new FailoverAbortedException("目标从库连接不存在");
            if (target.PendingRejoin)
                throw new FailoverAbortedException("目标从库是待自动回归的旧主库，不能提升");
            if (!target.Enabled)
                throw new FailoverAbortedException("目标从库已停用，请先启用后重试");

            var maxLag = config?.PromoteMaxLagSec ?? 0;
            var catchUpTimeout = TimeSpan.FromSeconds(Math.Max(1, config?.PromoteCatchUpTimeoutSec ?? 10));
            var gtid = string.Equals(gtidMode, "ON", StringComparison.OrdinalIgnoreCase);

            // Step 1: block new writes and demote the old master.
            _jobs.MarkRunning(job, 0);
            // 先置位再阻断：此后任何异常都必须走回滚分支，否则写请求会被永久挂起。
            abortSwitch = true;
            _runtime.BeginSwitch(projectId);
            _configProvider.Invalidate(projectId);

            if (oldMaster is null)
            {
                report.Add("旧主库：未配置，跳过降级");
            }
            else
            {
                try
                {
                    await _mysql.SetReadOnlyAsync(oldMaster, cancellationToken, MySqlControlPlane.FailoverProbeTimeoutSec);
                    oldMasterReadOnlySet = true;
                    fenced = true;
                    report.Add($"旧主库 {oldMaster.Name} 已设置 read_only/super_read_only=ON");
                }
                catch (Exception ex) when (!failback)
                {
                    // 封写失败有两种可能：真不可达，或可达但权限不足。后者继续提升会形成双主，
                    // 因此必须再探一次可达性，不能把任何异常都当成“旧主已宕机”（设计 14.4）。
                    var reachable = await _mysql.IsReachableAsync(oldMaster, cancellationToken,
                        MySqlControlPlane.FailoverProbeTimeoutSec);
                    if (reachable)
                    {
                        _logger.LogError(ex, "旧主库可达但无法置只读，取消故障转移以避免双主（project={ProjectId}）",
                            projectId);
                        // 中止后仍由旧主承担写入，尽力恢复其可写状态（可能只执行了 read_only=ON）。
                        try { await _mysql.SetWritableAsync(oldMaster, CancellationToken.None); }
                        catch (Exception restoreEx)
                        {
                            _logger.LogError(restoreEx, "恢复旧主库可写失败（project={ProjectId}）", projectId);
                        }
                        throw new FailoverAbortedException(
                            "旧主库仍可访问但无法设置只读（可能权限不足），已取消故障转移以避免双主");
                    }
                    // 旧主确实不可达：继续提升并在报告中标注写入丢失风险（设计 14.4）。
                    _logger.LogWarning(ex, "旧主库不可达，跳过 read_only（project={ProjectId}）", projectId);
                    report.Add("旧主库不可达，跳过 read_only（存在写入丢失风险）");
                }
                catch (Exception ex)
                {
                    // 切回时当前主库仍在线：无法封写说明连接异常，继续提升会形成双写，必须中止（设计 14.10）。
                    _logger.LogWarning(ex, "自动切回前无法锁定当前主库（project={ProjectId}）", projectId);
                    throw new FailoverAbortedException("当前主库不可达或无法置只读，已取消自动切回");
                }
            }

            // 旧主不可达时在途写只会在建连失败后丢弃，排空等待缩短到 1 秒，避免白等 5 秒（设计 14.4）。
            var drainTimeout = TimeSpan.FromSeconds(fenced ? 5 : 1);
            if (!await _runtime.WaitForWritesAsync(projectId, drainTimeout, cancellationToken))
            {
                // 不 KILL 旧主大事务（避免回滚风暴），超时只记录风险后继续提升（设计 14.4）。
                report.Add(fenced ? "旧主库存在未提交事务，可能丢失写入" : "旧主库不可达，未等待在途写完成");
                _logger.LogWarning("故障转移等待写事务超时（project={ProjectId} fenced={Fenced}）", projectId, fenced);
            }
            else
            {
                report.Add(fenced ? "代理写请求已停止，旧主库写事务已排空" : "旧主库不可达，代理写请求已停止");
            }

            // Step 2: wait until the target replica has caught up.
            // 未追平即中止；旧主不可达时降级为“无法校验”并继续，风险写入报告（设计 14.3）。
            _jobs.MarkRunning(job, 1);
            var unverified = await WaitForCatchUpAsync(oldMaster, target, gtid, maxLag, catchUpTimeout, failback,
                cancellationToken);
            report.Add(unverified is null
                ? $"从库 {target.Name} 已追平（{(gtid ? "GTID" : "FILE")}）"
                : $"主库不可达，无法校验从库 {target.Name} 是否追平；{unverified}（可能丢失未传送到从库的写入）");

            // Step 3: promote the target.
            _jobs.MarkRunning(job, 2);
            try
            {
                await _mysql.PromoteAsync(target, cancellationToken, MySqlControlPlane.FailoverProbeTimeoutSec);
            }
            catch (PromotionUncertainException ex)
            {
                // super_read_only=OFF 一旦执行，目标节点已具备写入能力；后续确认失败不能在回滚时
                // 把旧主恢复可写（双主），因此按“已提升”继续切换并提示人工核对（设计 14.4）。
                _logger.LogWarning(ex, "目标从库已可写但提升确认失败，按已提升继续（project={ProjectId}）", projectId);
                report.Add($"目标从库 {target.Name} 已切换为可写，但确认阶段异常，按已提升继续（请核对复制状态）");
            }
            promoted = true;

            // Step 4: switch the proxy write route.
            _jobs.MarkRunning(job, 3);
            // 解除写阻断后立刻失效配置与后端池，保证下一次取连接即命中新主（设计 8.11）。
            abortSwitch = false;
            _runtime.CompleteSwitch(projectId, target.Id);
            // 纪元自增让旧后端会话失效，避免连接池继续复用旧角色的连接。
            _runtime.IncrementConnectionEpoch(target.Id);
            _configProvider.Invalidate(projectId);
            _pool.Invalidate(target.Id);
            if (oldMaster is not null)
            {
                _runtime.IncrementConnectionEpoch(oldMaster.Id);
                _pool.Invalidate(oldMaster.Id);
            }
            if (!await _runtime.WaitForWritesAsync(projectId, TimeSpan.FromSeconds(5), cancellationToken))
                report.Add("仍有提交中的写请求，可能因切换失败");
            report.Add($"代理写路由已切换到 {target.Name}");

            // 坐标只用于落库与其他从库重指向，放在写路由切换之后，避免占用写恢复的关键路径（设计 14.4）。
            MasterStatusResult? coordinates = null;
            try
            {
                coordinates = await _mysql.GetMasterStatusAsync(target, cancellationToken, MySqlControlPlane.FailoverProbeTimeoutSec);
                report.Add($"新主库坐标：{coordinates.File}:{coordinates.Position}");
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "读取新主库坐标失败（project={ProjectId}）", projectId);
                report.Add("读取新主库坐标失败，其他从库重指向可能受限");
            }

            // Step 5: persist the new topology and generate the report.
            // 落库与其他从库重指向分离：后者失败不回滚已完成的提升（设计 14.5 / 14.6）。
            _jobs.MarkRunning(job, 4);
            // 故障转移：旧主降级停用并等待自动回归；切回：原主库直接降级为可读从库（设计 14.10）。
            await PersistTopologyAsync(projectId, oldMaster, target, coordinates, gtid, failback, cancellationToken);

            var repointResults = await RepointOtherSlavesAsync(projectId, target, oldMaster, coordinates, gtid, cancellationToken);
            report.AddRange(repointResults);
            if (failback)
            {
                // 原主库此前是主库、没有复制链路：落库后必须单独重建复制并重新加入候选（设计 14.10）。
                var demotedResult = await RepointDemotedMasterAsync(projectId, target, oldMaster!, cancellationToken);
                if (demotedResult is not null) report.Add(demotedResult);
            }
            else if (oldMaster is not null)
            {
                report.Add($"旧主库 {oldMaster.Name} 已降级停用；恢复上线后将自动置只读并回归为从库（设计 14.9）");
            }

            stopwatch.Stop();
            report.Insert(0, failback
                ? $"切回主库：{target.Name}（{target.Server}:{target.Port}）"
                : $"新主库：{target.Name}（{target.Server}:{target.Port}）");
            if (oldMaster is not null)
            {
                report.Insert(1, failback
                    ? $"原主库：{oldMaster.Name}（{oldMaster.Server}:{oldMaster.Port}）"
                    : $"旧主库：{oldMaster.Name}（{oldMaster.Server}:{oldMaster.Port}）");
            }
            report.Insert(oldMaster is null ? 1 : 2, $"耗时：{stopwatch.Elapsed.TotalSeconds:F1}s");

            _writeFailures.Reset(projectId);
            var summary = job.Source switch
            {
                "auto" => $"自动提升 {target.Name} 为新主库，代理写路由已切换",
                "failback" => $"旧主库 {target.Name} 已自动切回为主库，代理写路由已切换",
                _ => $"手动提升 {target.Name} 为新主库，代理写路由已切换"
            };
            _jobs.Complete(job, true, summary, string.Join("\n", report));
            _logger.LogWarning("故障转移成功：project={ProjectId} newMaster={Target} source={Source}",
                projectId, target.Name, job.Source);
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            var message = ex is FailoverAbortedException ? ex.Message : $"故障转移失败：{ex.Message}";
            // 仅在“尚未提升”时回滚；已提升后恢复旧主可写会形成双主（设计 14.4 / 14.8）。
            if (!promoted)
            {
                if (abortSwitch) _runtime.AbortSwitch(projectId);
                _configProvider.Invalidate(projectId);
                if (oldMaster is not null && oldMasterReadOnlySet)
                {
                    try { await _mysql.SetWritableAsync(oldMaster, CancellationToken.None); }
                    catch (Exception restoreEx)
                    {
                        _logger.LogError(restoreEx, "恢复旧主库可写失败（project={ProjectId}）", projectId);
                    }
                }
            }
            else
            {
                // Promotion succeeded and the write route is on the new master. Re-enabling the old
                // master would produce a second writable node (split brain), so keep it read-only
                // until an operator reconciles the topology.
                _configProvider.Invalidate(projectId);
                _logger.LogCritical("故障转移在提升完成后失败，旧主库保持只读（project={ProjectId}）", projectId);
                report.Add(oldMaster is null
                    ? "提升已完成但后续步骤失败，请人工核对拓扑"
                    : $"提升已完成但后续步骤失败；旧主库 {oldMaster.Name} 保持只读，禁止写入，请人工核对拓扑");
                if (abortSwitch)
                    report.Add("代理写路由未切换，写请求仍被阻断，请人工核对或重新执行故障转移");
            }

            _logger.LogError(ex, "故障转移失败：project={ProjectId} source={Source}", projectId, job.Source);

            report.Insert(0, $"耗时：{stopwatch.Elapsed.TotalSeconds:F1}s");
            report.Insert(0, $"失败原因：{message}");
            _jobs.Complete(job, false, message, string.Join("\n", report));
        }
    }

    /// <summary>
    /// Waits for the replica to catch up. When the SQL thread is applying but the IO thread is down,
    /// catch-up can no longer be verified: promotion is allowed only if the old master is unreachable,
    /// and the unverified state is returned so the report records the data-loss risk (design 14.3).
    /// </summary>
    /// <remarks>切回（strict=true）必须确认追平：IO 线程停止即中止，避免把落后节点提升为主库（设计 14.10）。</remarks>
    private async Task<string?> WaitForCatchUpAsync(Connection? oldMaster, Connection target, bool gtid,
        int maxLagSec, TimeSpan timeout, bool strict, CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (true)
        {
            var status = await _mysql.GetSlaveStatusAsync(target, target.Id, gtid, cancellationToken,
                MySqlControlPlane.FailoverProbeTimeoutSec);
            if (!status.Configured)
                throw new FailoverAbortedException(strict ? "切回目标复制未运行，已取消自动切回" : "从库复制线程未运行，无法提升");
            if (!string.Equals(status.SlaveSqlRunning, "Yes", StringComparison.OrdinalIgnoreCase))
                throw new FailoverAbortedException(strict ? "切回目标复制 SQL 线程未运行，已取消自动切回" : "从库复制线程未运行，无法提升");

            if (!string.Equals(status.SlaveIoRunning, "Yes", StringComparison.OrdinalIgnoreCase))
            {
                if (strict)
                    throw new FailoverAbortedException(
                        $"切回目标复制 IO 线程未运行{DescribeIoError(status)}，无法确认追平，已取消自动切回");
                if (await _mysql.IsReachableAsync(oldMaster, cancellationToken, MySqlControlPlane.FailoverProbeTimeoutSec))
                    throw new FailoverAbortedException("从库复制线程未运行，无法提升");
                return $"复制 IO 线程未运行{DescribeIoError(status)}，已按从库当前执行位点提升";
            }

            // GTID 看 Executed 是否覆盖 Retrieved；Retrieved 为空（无新事务可拉取）不算未追平（设计 14.3）。
            var caughtUp = gtid
                ? GtidSet.IsCaughtUp(status.ExecutedGtidSet, status.RetrievedGtidSet)
                : status.SecondsBehindMaster is { } lag && lag <= maxLagSec;
            if (caughtUp) return null;
            if (DateTimeOffset.UtcNow >= deadline)
                throw new FailoverAbortedException("从库尚未追平，已取消提升");
            await Task.Delay(500, cancellationToken);
        }
    }

    private static string DescribeIoError(SlaveStatusResult status)
    {
        if (status.LastIoErrno == 0 && string.IsNullOrWhiteSpace(status.LastIoError)) return "";
        return $"（Last_IO_Errno={status.LastIoErrno}: {status.LastIoError}）";
    }

    /// <summary>
    /// 单事务落库新拓扑：先降级旧主再提升目标，避免 ux_conn_master 唯一索引冲突（设计 14.5）。
    /// </summary>
    /// <remarks>
    /// failback=false（故障转移）：旧主停用并标记待回归/待切回（设计 14.9）；
    /// failback=true（自动切回）：原主库直接降级为可读从库，复制由 RepointDemotedMasterAsync 重建（设计 14.10）。
    /// </remarks>
    private async Task PersistTopologyAsync(int projectId, Connection? oldMaster, Connection target,
        MasterStatusResult? coordinates, bool gtid, bool failback, CancellationToken cancellationToken)
    {
        await _gate.WriteAsync(async () =>
        {
            await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            var now = DateTimeOffset.UtcNow;

            // Demote before promote: the filtered unique index ux_conn_master allows one master row.
            if (oldMaster is not null)
            {
                var oldRow = await db.Connections.FirstOrDefaultAsync(
                    c => c.Id == oldMaster.Id && c.ProjectId == projectId, cancellationToken);
                if (oldRow is not null)
                {
                    oldRow.Role = "slave";
                    if (failback)
                    {
                        // 切回后原主库立即作为从库继续服务读流量，不再进入待回归（设计 14.10）。
                        oldRow.Enabled = true;
                        oldRow.PendingRejoin = false;
                        oldRow.FailbackPending = false;
                        oldRow.RejoinMessage = null;
                    }
                    else
                    {
                        oldRow.Enabled = false;
                        // 标记待回归：旧主恢复后由回归巡检自动 fencing 并重建复制（设计 14.9）。
                        oldRow.PendingRejoin = true;
                        // 回归追平后由切回巡检决定何时回到主库角色（设计 14.10）。
                        oldRow.FailbackPending = true;
                        oldRow.RejoinMessage = "故障转移降级，等待旧主库恢复后自动回归";
                    }
                    oldRow.UpdatedAt = now;
                }
                await db.SaveChangesAsync(cancellationToken);
            }

            var newRow = await db.Connections.FirstOrDefaultAsync(
                c => c.Id == target.Id && c.ProjectId == projectId, cancellationToken);
            if (newRow is null)
                throw new BusinessException(ErrorCodes.NotFound, "目标从库连接不存在");
            newRow.Role = "master";
            newRow.Enabled = true;
            newRow.FailbackPending = false;
            newRow.UpdatedAt = now;
            await db.SaveChangesAsync(cancellationToken);

            // 一次拓扑变更只保留一个待切回节点；否则多次转移后会出现多个旧主同时申请切回（设计 14.10）。
            var keepFailbackId = failback ? -1 : oldMaster?.Id ?? -1;
            var staleFailbacks = await db.Connections
                .Where(c => c.ProjectId == projectId && c.FailbackPending
                            && c.Id != keepFailbackId && c.Id != target.Id)
                .ToListAsync(cancellationToken);
            foreach (var row in staleFailbacks) row.FailbackPending = false;
            await db.SaveChangesAsync(cancellationToken);

            var relation = await db.ReplicationRelations.FirstOrDefaultAsync(
                r => r.ProjectId == projectId, cancellationToken);
            if (relation is null)
            {
                relation = new ReplicationRelation { ProjectId = projectId };
                db.ReplicationRelations.Add(relation);
            }
            relation.MasterConnId = target.Id;
            relation.BinlogFile = coordinates?.File;
            relation.BinlogPosition = coordinates?.Position;
            relation.GtidMode = coordinates?.GtidMode ?? (gtid ? "ON" : "OFF");
            relation.GtidExecuted = coordinates?.GtidExecuted;
            relation.Status = "ok";
            await db.SaveChangesAsync(cancellationToken);

            var links = await db.ReplicationLinks
                .Where(l => l.RelationId == relation.Id).ToListAsync(cancellationToken);
            var targetLink = links.FirstOrDefault(l => l.SlaveConnId == target.Id);
            if (targetLink is not null) db.ReplicationLinks.Remove(targetLink);

            var targetWeight = await db.RoutingWeights.FirstOrDefaultAsync(
                w => w.ProjectId == projectId && w.ConnectionId == target.Id, cancellationToken);
            if (targetWeight is not null) db.RoutingWeights.Remove(targetWeight);

            if (oldMaster is not null)
            {
                // 旧主保留默认读权重但已停用，待人工确认追平后再启用（设计 14.5）。
                var oldWeight = await db.RoutingWeights.FirstOrDefaultAsync(
                    w => w.ProjectId == projectId && w.ConnectionId == oldMaster.Id, cancellationToken);
                if (oldWeight is null)
                {
                    db.RoutingWeights.Add(new RoutingWeight
                    {
                        ProjectId = projectId,
                        ConnectionId = oldMaster.Id,
                        Weight = 100
                    });
                }
            }

            // 新主从候选中移除；旧主不自动加入，避免二次切换回问题节点（设计 14.5）。
            var candidate = await db.FailoverCandidates.FirstOrDefaultAsync(
                c => c.ProjectId == projectId && c.ConnectionId == target.Id, cancellationToken);
            if (candidate is not null) db.FailoverCandidates.Remove(candidate);

            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }, cancellationToken);
    }

    /// <summary>
    /// best-effort 重指向其余从库：优先使用统一复制凭据并确保新主库账号可用，失败不阻断新主接管（设计 14.6 / 14.9）。
    /// </summary>
    private async Task<List<string>> RepointOtherSlavesAsync(int projectId, Connection newMaster,
        Connection? oldMaster, MasterStatusResult? coordinates, bool gtid, CancellationToken cancellationToken)
    {
        var results = new List<string>();
        List<Connection> others;
        string? syncUser = null;
        string? syncPassword = null;
        string syncHost = "%";
        await using (var db = await _dbFactory.CreateDbContextAsync(cancellationToken))
        {
            var relation = await db.ReplicationRelations.AsNoTracking()
                .FirstOrDefaultAsync(r => r.ProjectId == projectId, cancellationToken);
            if (relation is null) return results;
            var ids = await db.ReplicationLinks.AsNoTracking()
                .Where(l => l.RelationId == relation.Id && l.SlaveConnId != newMaster.Id)
                .Select(l => l.SlaveConnId)
                .ToListAsync(cancellationToken);
            if (oldMaster is not null) ids = ids.Where(id => id != oldMaster.Id).ToList();
            if (ids.Count == 0) return results;
            others = await db.Connections.AsNoTracking()
                .Where(c => c.ProjectId == projectId && ids.Contains(c.Id))
                .ToListAsync(cancellationToken);

            if (!string.IsNullOrWhiteSpace(relation.SyncAccount) &&
                !string.IsNullOrWhiteSpace(relation.SyncPasswordCipher))
            {
                try
                {
                    syncPassword = _protector.Unprotect(relation.SyncPasswordCipher);
                    syncUser = relation.SyncAccount;
                    syncHost = string.IsNullOrWhiteSpace(relation.SyncHost) ? "%" : relation.SyncHost!;
                }
                catch (Exception ex)
                {
                    // 仅记录异常类型，避免密文或密码进入日志。
                    _logger.LogWarning("复制凭据解密失败，退回使用从库既有账号（project={ProjectId} error={Error}）",
                        projectId, ex.GetType().Name);
                }
            }
        }

        // 新主库原本只是从库，未必存在复制账号：先验证，缺失或密码不一致时按统一凭据重建。
        var credentialsReady = syncUser is not null && syncPassword is not null;
        if (credentialsReady)
        {
            try
            {
                var probe = await _mysql.TestReplicationCredentialsAsync(newMaster, syncUser!, syncPassword!,
                    cancellationToken);
                if (!probe.Ok)
                {
                    await _mysql.EnsureReplicationAccountAsync(newMaster, syncUser!, syncPassword!, syncHost,
                        true, true, cancellationToken);
                    results.Add($"新主库复制账号 {syncUser} 已按统一凭据重置");
                }
            }
            catch (Exception ex)
            {
                credentialsReady = false;
                _logger.LogWarning(ex, "新主库统一复制账号准备失败，退回使用从库既有账号（project={ProjectId}）",
                    projectId);
                results.Add($"新主库复制账号 {syncUser} 准备失败，其他从库重指向可能仍需手动处理");
            }
        }

        foreach (var other in others)
        {
            // 逐个重指向，单个失败只停用链路并列入人工处理，不影响其他从库（设计 14.6）。
            try
            {
                await _mysql.RepointSlaveAsync(newMaster, other, gtid, coordinates?.File, coordinates?.Position,
                    credentialsReady ? syncUser : null, credentialsReady ? syncPassword : null, cancellationToken);
                results.Add($"从库 {other.Name} 已重指向新主库");
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "从库重指向失败（project={ProjectId} connection={ConnectionId}）",
                    projectId, other.Id);
                await MarkLinkDisabledAsync(projectId, other.Id, cancellationToken);
                results.Add($"需手动重建复制：{other.Name}（{other.Server}:{other.Port}）");
            }
        }
        return results;
    }

    /// <summary>重指向失败后停用链路，避免监控继续把该从库计为健康（设计 14.6）。</summary>
    private async Task MarkLinkDisabledAsync(int projectId, int connectionId, CancellationToken cancellationToken)
    {
        try
        {
            await _gate.WriteAsync(async () =>
            {
                await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
                var relation = await db.ReplicationRelations
                    .FirstOrDefaultAsync(r => r.ProjectId == projectId, cancellationToken);
                if (relation is null) return;
                var link = await db.ReplicationLinks
                    .FirstOrDefaultAsync(l => l.RelationId == relation.Id && l.SlaveConnId == connectionId, cancellationToken);
                if (link is null) return;
                link.Enabled = false;
                await db.SaveChangesAsync(cancellationToken);
            }, cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "标记复制链路停用失败（connection={ConnectionId}）", connectionId);
        }
    }

    /// <summary>
    /// 切回后把原主库重建为从库：原主库此前没有复制链路，需要按统一凭据重新 CHANGE/START，
    /// 成功后补链路、权重并重新加入候选末尾（设计 14.10）。
    /// </summary>
    /// <remarks>失败时把原主库交回自动回归托管（停用 + 待回归），避免其以无复制状态继续接收读流量。</remarks>
    private async Task<string?> RepointDemotedMasterAsync(int projectId, Connection newMaster, Connection demoted,
        CancellationToken cancellationToken)
    {
        // 切回仅在 GTID 模式开放（FailbackService 已校验），此处防御性降级为人工处理。
        string? syncUser = null;
        string? syncPassword = null;
        var syncHost = "%";
        await using (var db = await _dbFactory.CreateDbContextAsync(cancellationToken))
        {
            var relation = await db.ReplicationRelations.AsNoTracking()
                .FirstOrDefaultAsync(r => r.ProjectId == projectId, cancellationToken);
            if (relation is null)
            {
                await MarkDemotedFailedAsync(projectId, demoted, "切回后缺少复制关系，等待自动重建复制",
                    cancellationToken);
                return $"原主库 {demoted.Name} 已降级为从库；缺少复制关系，需人工重建复制";
            }

            if (!string.Equals(relation.GtidMode, "ON", StringComparison.OrdinalIgnoreCase))
            {
                await MarkDemotedFailedAsync(projectId, demoted, "FILE 复制模式无法自动重建切回后的复制",
                    cancellationToken);
                return $"原主库 {demoted.Name} 已降级为从库；FILE 模式无法自动重建复制，请人工执行复制向导";
            }

            if (!string.IsNullOrWhiteSpace(relation.SyncAccount) &&
                !string.IsNullOrWhiteSpace(relation.SyncPasswordCipher))
            {
                try
                {
                    syncPassword = _protector.Unprotect(relation.SyncPasswordCipher);
                    syncUser = relation.SyncAccount;
                    syncHost = string.IsNullOrWhiteSpace(relation.SyncHost) ? "%" : relation.SyncHost!;
                }
                catch (Exception ex)
                {
                    // 仅记录异常类型，避免密文或密码进入日志。
                    _logger.LogWarning("复制凭据解密失败，无法自动重建切回后的复制（project={ProjectId} error={Error}）",
                        projectId, ex.GetType().Name);
                }
            }
        }

        if (syncUser is null || syncPassword is null)
        {
            await MarkDemotedFailedAsync(projectId, demoted, "切回后缺少统一复制凭据，等待自动重建复制",
                cancellationToken);
            return $"原主库 {demoted.Name} 已降级为从库；缺少统一复制凭据，需人工重建复制";
        }

        // 新主库刚刚由从库提升，复制账号可能缺失或密码漂移：先验证，失败按统一凭据重置（设计 14.9）。
        try
        {
            var probe = await _mysql.TestReplicationCredentialsAsync(newMaster, syncUser, syncPassword,
                cancellationToken);
            if (!probe.Ok)
            {
                await _mysql.EnsureReplicationAccountAsync(newMaster, syncUser, syncPassword, syncHost, true, true,
                    cancellationToken);
            }
        }
        catch (Exception ex)
        {
            // 账号准备失败仍尝试 CHANGE：新主库可能已存在可用账号，由复制线程反馈真实错误。
            _logger.LogWarning(ex, "切回后新主库复制账号准备失败（project={ProjectId}）", projectId);
        }

        try
        {
            var result = await _mysql.ConfigureSlaveAsync(newMaster, demoted, syncUser, syncPassword,
                null, null, true, "ON", cancellationToken);
            if (!result.Ok)
            {
                await MarkDemotedFailedAsync(projectId, demoted,
                    $"切回后重建复制失败：{result.Message ?? "未知原因"}", cancellationToken);
                return $"原主库 {demoted.Name} 已降级为从库，但重建复制失败，已交由自动回归继续尝试";
            }
        }
        catch (Exception ex)
        {
            // 不记录异常消息，避免 MySQL 语法错误回显中包含密码。
            _logger.LogError("切回后重建复制失败（project={ProjectId} connection={ConnectionId} error={Error}）",
                projectId, demoted.Id, ex.GetType().Name);
            await MarkDemotedFailedAsync(projectId, demoted, "切回后重建复制失败，已交由自动回归继续尝试",
                cancellationToken);
            return $"原主库 {demoted.Name} 已降级为从库，但重建复制失败，已交由自动回归继续尝试";
        }

        await _gate.WriteAsync(async () =>
        {
            await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            var now = DateTimeOffset.UtcNow;

            var relation = await db.ReplicationRelations
                .FirstOrDefaultAsync(r => r.ProjectId == projectId, cancellationToken);
            if (relation is not null)
            {
                var link = await db.ReplicationLinks.FirstOrDefaultAsync(
                    l => l.RelationId == relation.Id && l.SlaveConnId == demoted.Id, cancellationToken);
                if (link is null)
                {
                    db.ReplicationLinks.Add(new ReplicationLink
                    {
                        RelationId = relation.Id,
                        SlaveConnId = demoted.Id,
                        Enabled = true,
                        CreatedAt = now
                    });
                }
                else
                {
                    link.Enabled = true;
                    link.UpdatedAt = now;
                }
            }

            var weight = await db.RoutingWeights.FirstOrDefaultAsync(
                w => w.ProjectId == projectId && w.ConnectionId == demoted.Id, cancellationToken);
            if (weight is null)
            {
                db.RoutingWeights.Add(new RoutingWeight
                {
                    ProjectId = projectId,
                    ConnectionId = demoted.Id,
                    Weight = 100,
                    CreatedAt = now
                });
            }

            // 原主库回到从库角色后重新加入候选末尾，保证下一次故障转移仍有节点可选（设计 14.9 / 14.10）。
            var hasConfig = await db.FailoverConfigs
                .AnyAsync(c => c.ProjectId == projectId, cancellationToken);
            var inCandidates = await db.FailoverCandidates
                .AnyAsync(c => c.ProjectId == projectId && c.ConnectionId == demoted.Id, cancellationToken);
            if (hasConfig && !inCandidates)
            {
                var maxPriority = await db.FailoverCandidates
                    .Where(c => c.ProjectId == projectId)
                    .Select(c => (int?)c.Priority)
                    .MaxAsync(cancellationToken) ?? 0;
                db.FailoverCandidates.Add(new FailoverCandidate
                {
                    ProjectId = projectId,
                    ConnectionId = demoted.Id,
                    Priority = maxPriority + 1,
                    CreatedAt = now
                });
            }

            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }, cancellationToken);

        _logger.LogWarning("自动切回完成：原主库已降级为从库并重建复制（project={ProjectId} connection={ConnectionId}）",
            projectId, demoted.Id);
        return $"原主库 {demoted.Name} 已降级为从库并重指向 {newMaster.Name}";
    }

    /// <summary>切回后重建复制失败：交回自动回归托管，避免原主库以无复制状态继续接收读流量（设计 14.10）。</summary>
    private async Task MarkDemotedFailedAsync(int projectId, Connection demoted, string message,
        CancellationToken cancellationToken)
    {
        try
        {
            await _gate.WriteAsync(async () =>
            {
                await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
                var row = await db.Connections.FirstOrDefaultAsync(
                    c => c.Id == demoted.Id && c.ProjectId == projectId, cancellationToken);
                if (row is null) return;
                row.Enabled = false;
                row.PendingRejoin = true;
                row.FailbackPending = false;
                row.RejoinMessage = message;
                row.UpdatedAt = DateTimeOffset.UtcNow;

                var relation = await db.ReplicationRelations
                    .FirstOrDefaultAsync(r => r.ProjectId == projectId, cancellationToken);
                if (relation is not null)
                {
                    var link = await db.ReplicationLinks.FirstOrDefaultAsync(
                        l => l.RelationId == relation.Id && l.SlaveConnId == demoted.Id, cancellationToken);
                    if (link is not null)
                    {
                        link.Enabled = false;
                        link.UpdatedAt = DateTimeOffset.UtcNow;
                    }
                }
                await db.SaveChangesAsync(cancellationToken);
            }, cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "更新切回失败状态失败（connection={ConnectionId}）", demoted.Id);
        }
    }

    /// <summary>读取候选并按 Priority 排序，从 Connections 补齐名称/地址；连接已删时降级显示（设计 14.1）。</summary>
    private static async Task<List<FailoverCandidateDto>> LoadCandidatesAsync(
        AppDbContext db, int projectId, CancellationToken cancellationToken)
    {
        var rows = await db.FailoverCandidates.AsNoTracking()
            .Where(c => c.ProjectId == projectId)
            .OrderBy(c => c.Priority)
            .ToListAsync(cancellationToken);
        if (rows.Count == 0) return new List<FailoverCandidateDto>();
        var ids = rows.Select(r => r.ConnectionId).ToList();
        var connections = await db.Connections.AsNoTracking()
            .Where(c => c.ProjectId == projectId && ids.Contains(c.Id))
            .ToListAsync(cancellationToken);
        var byId = connections.ToDictionary(c => c.Id);
        return rows.Select(row =>
        {
            byId.TryGetValue(row.ConnectionId, out var connection);
            return new FailoverCandidateDto
            {
                ConnectionId = row.ConnectionId,
                Priority = row.Priority,
                Name = connection?.Name ?? $"连接 #{row.ConnectionId}",
                Address = connection is null ? "" : $"{connection.Server}:{connection.Port}"
            };
        }).ToList();
    }

    private static FailoverConfigDto ToDto(FailoverConfig config, List<FailoverCandidateDto> candidates) => new()
    {
        Configured = true,
        Mode = config.Mode,
        CheckIntervalSec = config.CheckIntervalSec,
        FailureThreshold = config.FailureThreshold,
        MasterHealthEnabled = config.MasterHealthEnabled,
        MasterHealthIntervalSec = config.MasterHealthIntervalSec,
        AutoSwitchWriteRoute = config.AutoSwitchWriteRoute,
        PromoteMaxLagSec = config.PromoteMaxLagSec,
        PromoteCatchUpTimeoutSec = config.PromoteCatchUpTimeoutSec,
        AutoFailoverCooldownSec = config.AutoFailoverCooldownSec,
        AutoFailback = config.AutoFailback,
        FailbackDelaySec = config.FailbackDelaySec,
        Candidates = candidates
    };

    /// <summary>预期内的中止原因，消息直接作为任务失败摘要展示，不再追加“故障转移失败”前缀。</summary>
    private sealed class FailoverAbortedException : Exception
    {
        public FailoverAbortedException(string message) : base(message) { }
    }
}
