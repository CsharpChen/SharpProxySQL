using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using SharpProxySQL.Core.Entities;
using SharpProxySQL.Core.Runtime;
using SharpProxySQL.Core.Security;
using SharpProxySQL.Data;
using SharpProxySQL.MySql;
using SharpProxySQL.Proxy;

namespace SharpProxySQL.Api.Services;

/// <summary>
/// 旧主库自动回归：探测恢复、立即 fencing、GTID 分歧校验、用已存凭据重建复制，追平后启用连接（设计 14.9）。
/// </summary>
/// <remarks>
/// 仅处理故障转移降级（PendingRejoin=1）的旧主库；复制凭据来自复制向导的加密落库，
/// 密码只出现在执行栈中，不写日志、不回显（设计 12.7）。
/// </remarks>
public sealed class RejoinService : BackgroundService
{
    // 巡检节奏：旧主恢复后最多一个周期内被置只读，缩短双主写入窗口。
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);
    // 可重试失败（重建复制失败/追平异常）的退避。
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(30);
    // 不可自动处理的阻塞状态（GTID 分歧/缺少凭据/FILE 模式）的退避。
    private static readonly TimeSpan BlockedRetryDelay = TimeSpan.FromMinutes(5);
    // 刚发起复制重建后的启动宽限期，避免线程尚未 Yes 时重复 STOP/RESET/CHANGE。
    private static readonly TimeSpan ConfigureGrace = TimeSpan.FromSeconds(60);
    // 连续异常达到该次数后主动重置并重建：人工修复 MySQL 侧后线程不会自行重启（设计 14.9）。
    private const int RebuildAfterErrors = 3;

    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly MySqlControlPlane _mysql;
    private readonly ConnectionStringProtector _protector;
    private readonly SqliteWriteGate _gate;
    private readonly ProxyRuntimeState _runtime;
    private readonly ProjectConfigProvider _configProvider;
    private readonly BackendPool _pool;
    private readonly ReplicationStatusCache _cache;
    private readonly FailoverJobStore _jobs;
    private readonly ILogger<RejoinService> _logger;

    // 以下字典均按连接隔离：下次尝试时间、最近一次重建复制时间、已记录的状态文案。
    private readonly ConcurrentDictionary<int, DateTimeOffset> _nextAttempt = new();
    private readonly ConcurrentDictionary<int, DateTimeOffset> _configuredAt = new();
    private readonly ConcurrentDictionary<int, string> _logged = new();
    // 连续 IO/SQL 错误次数：达阈值后转为重置重建，成功运行即清零。
    private readonly ConcurrentDictionary<int, int> _ioErrorCount = new();

    public RejoinService(
        IDbContextFactory<AppDbContext> dbFactory,
        MySqlControlPlane mysql,
        ConnectionStringProtector protector,
        SqliteWriteGate gate,
        ProxyRuntimeState runtime,
        ProjectConfigProvider configProvider,
        BackendPool pool,
        ReplicationStatusCache cache,
        FailoverJobStore jobs,
        ILogger<RejoinService> logger)
    {
        _dbFactory = dbFactory;
        _mysql = mysql;
        _protector = protector;
        _gate = gate;
        _runtime = runtime;
        _configProvider = configProvider;
        _pool = pool;
        _cache = cache;
        _jobs = jobs;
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
                _logger.LogWarning(ex, "旧主库回归巡检失败");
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

    /// <summary>单轮巡检：只处理待回归旧主，跳过切换中或仍有故障转移任务的项目。</summary>
    private async Task TickAsync(CancellationToken cancellationToken)
    {
        List<Connection> pending;
        await using (var db = await _dbFactory.CreateDbContextAsync(cancellationToken))
        {
            pending = await db.Connections.AsNoTracking()
                .Where(c => c.PendingRejoin && c.Role == "slave")
                .ToListAsync(cancellationToken);
        }

        foreach (var connection in pending)
        {
            if (_runtime.IsSwitching(connection.ProjectId)) continue;
            if (_jobs.ActiveForProject(connection.ProjectId) is { Done: false }) continue;
            var next = _nextAttempt.GetValueOrDefault(connection.Id, DateTimeOffset.MinValue);
            if (DateTimeOffset.UtcNow < next) continue;
            await TryRejoinAsync(connection, cancellationToken);
        }
    }

    private async Task TryRejoinAsync(Connection connection, CancellationToken cancellationToken)
    {
        var projectId = connection.ProjectId;
        ReplicationRelation? relation;
        Connection? master;
        await using (var db = await _dbFactory.CreateDbContextAsync(cancellationToken))
        {
            var project = await db.Projects.AsNoTracking()
                .FirstOrDefaultAsync(p => p.Id == projectId, cancellationToken);
            if (project is not { Enabled: true }) return;

            relation = await db.ReplicationRelations.AsNoTracking()
                .FirstOrDefaultAsync(r => r.ProjectId == projectId, cancellationToken);
            master = relation?.MasterConnId is { } masterId
                ? await db.Connections.AsNoTracking()
                    .FirstOrDefaultAsync(c => c.Id == masterId && c.ProjectId == projectId, cancellationToken)
                : await db.Connections.AsNoTracking()
                    .FirstOrDefaultAsync(c => c.ProjectId == projectId && c.Role == "master", cancellationToken);
        }

        if (relation is null || master is null || master.Id == connection.Id)
        {
            await SetStateAsync(connection, "缺少新主库或复制关系，无法自动回归", BlockedRetryDelay,
                LogLevel.Critical, cancellationToken);
            return;
        }

        // 恢复上线先 fencing：旧主不可达时不重试退避，恢复后一个周期内即可置只读（设计 14.9）。
        try
        {
            await _mysql.SetReadOnlyAsync(connection, cancellationToken);
        }
        catch (Exception ex)
        {
            await SetStateAsync(connection, "旧主库当前不可达，等待恢复上线", null,
                LogLevel.Debug, cancellationToken);
            _logger.LogDebug(ex, "旧主库回归探活失败（project={ProjectId} connection={ConnectionId}）",
                projectId, connection.Id);
            return;
        }

        var gtid = string.Equals(relation.GtidMode, "ON", StringComparison.OrdinalIgnoreCase);
        if (!gtid)
        {
            await SetStateAsync(connection,
                "当前为 FILE 复制模式，无法校验回归一致性，请使用复制向导人工重建", BlockedRetryDelay,
                LogLevel.Warning, cancellationToken);
            return;
        }

        var status = await _mysql.GetSlaveStatusAsync(connection, connection.Id, gtid, cancellationToken);
        var recentlyConfigured = _configuredAt.TryGetValue(connection.Id, out var configuredAt) &&
                                 DateTimeOffset.UtcNow - configuredAt < ConfigureGrace;

        if (status.Configured &&
            string.Equals(status.SlaveIoRunning, "Yes", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(status.SlaveSqlRunning, "Yes", StringComparison.OrdinalIgnoreCase))
        {
            _ioErrorCount.TryRemove(connection.Id, out _);
            string? masterExecuted;
            try
            {
                masterExecuted = (await _mysql.GetMasterStatusAsync(master, cancellationToken)).GtidExecuted;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "读取新主库 GTID 失败（project={ProjectId}）", projectId);
                await SetStateAsync(connection, "已重建复制，等待追平", null, LogLevel.Debug, cancellationToken);
                return;
            }

            // 回归完成条件：旧主已执行的事务覆盖新主库当前全部事务（不能只看 Retrieved，因其可能为空）。
            if (GtidSet.IsSubset(masterExecuted, status.ExecutedGtidSet))
            {
                await CompleteAsync(connection, cancellationToken);
                return;
            }

            await SetStateAsync(connection, "已重建复制，等待追平", null, LogLevel.Debug, cancellationToken);
            return;
        }

        // 1045 多为新主库账号密码与已存密文不一致（或 localhost 账号覆盖）：用密文重置后重启线程，避免长期停用。
        if (status.Configured && (status.LastIoErrno == 1045 || status.LastSqlErrno == 1045))
        {
            var rejoinPassword = TryUnprotect(relation);
            if (rejoinPassword is not null && await EnsureCredentialsAsync(master, relation, rejoinPassword, cancellationToken))
            {
                try
                {
                    await _mysql.RestartReplicationAsync(connection, cancellationToken);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "重置复制账号后重启复制线程失败（project={ProjectId} connection={ConnectionId}）",
                        projectId, connection.Id);
                }
                _configuredAt[connection.Id] = DateTimeOffset.UtcNow;
                await SetStateAsync(connection, "复制认证失败，已重置新主库复制账号密码并重启复制线程", RetryDelay,
                    LogLevel.Warning, cancellationToken);
                return;
            }
            await SetStateAsync(connection, "复制认证失败（1045），缺少可用凭据，请在复制账号管理中重置密码",
                BlockedRetryDelay, LogLevel.Critical, cancellationToken);
            return;
        }

        // 线程已停且带错误号说明重建失败（如 1236 binlog 缺失），原样反馈便于人工判断。
        if (status.Configured && (status.LastIoErrno != 0 || status.LastSqlErrno != 0))
        {
            var reason = !string.IsNullOrWhiteSpace(status.LastIoError) ? status.LastIoError
                : !string.IsNullOrWhiteSpace(status.LastSqlError) ? status.LastSqlError
                : $"IO/SQL 线程停止（{status.LastIoErrno}/{status.LastSqlErrno}）";
            // 线程停止后不会自行重连：人工修复 MySQL 侧后必须重新发起 CHANGE/START 才能恢复，
            // 因此连续异常达阈值时主动重置重建，避免永远停在报错状态（设计 14.9）。
            var attempts = _ioErrorCount.AddOrUpdate(connection.Id, 1, (_, count) => count + 1);
            if (attempts >= RebuildAfterErrors)
            {
                _ioErrorCount[connection.Id] = 0;
                _logger.LogWarning(
                    "旧主库复制连续 {Attempts} 次异常，尝试重置并重建（project={ProjectId} connection={ConnectionId}）",
                    attempts, projectId, connection.Id);
                if (await TryRebuildAsync(connection, master, relation, cancellationToken))
                {
                    _configuredAt[connection.Id] = DateTimeOffset.UtcNow;
                    _nextAttempt[connection.Id] = DateTimeOffset.UtcNow.AddSeconds(5);
                    await SetStateAsync(connection, "复制持续异常，已重置并重建复制，等待追平", null,
                        LogLevel.Warning, cancellationToken);
                }
                return;
            }
            await SetStateAsync(connection, $"复制线程异常：{Truncate(reason, 160)}", RetryDelay * 2,
                LogLevel.Warning, cancellationToken);
            return;
        }

        if (status.Configured && recentlyConfigured)
        {
            await SetStateAsync(connection, "回归复制线程启动中", null, LogLevel.Debug, cancellationToken);
            return;
        }

        if (!await TryRebuildAsync(connection, master, relation, cancellationToken)) return;

        _configuredAt[connection.Id] = DateTimeOffset.UtcNow;
        _nextAttempt[connection.Id] = DateTimeOffset.UtcNow.AddSeconds(5);
        await SetStateAsync(connection, "已重建复制，等待追平", null, LogLevel.Information, cancellationToken);
        _logger.LogWarning("旧主库已重建复制，等待追平（project={ProjectId} connection={ConnectionId}）",
            projectId, connection.Id);
    }

    /// <summary>
    /// 用已存凭据重建复制：先校验凭据可用与 GTID 无分歧，再执行 CHANGE/START（设计 14.9）。
    /// 失败时由本方法落库具体原因并设置退避；返回 true 仅表示已成功发起复制。
    /// </summary>
    private async Task<bool> TryRebuildAsync(Connection connection, Connection master,
        ReplicationRelation relation, CancellationToken cancellationToken)
    {
        var projectId = connection.ProjectId;
        if (string.IsNullOrWhiteSpace(relation.SyncAccount) ||
            string.IsNullOrWhiteSpace(relation.SyncPasswordCipher))
        {
            await SetStateAsync(connection,
                "缺少复制账号密码，请重新执行一次复制向导以启用自动回归", BlockedRetryDelay,
                LogLevel.Warning, cancellationToken);
            return false;
        }

        var password = TryUnprotect(relation);
        if (password is null)
        {
            await SetStateAsync(connection, "复制账号密码解密失败，请重新执行复制向导或保存统一凭据", BlockedRetryDelay,
                LogLevel.Critical, cancellationToken);
            return false;
        }

        string? oldExecuted;
        string? newExecuted;
        try
        {
            oldExecuted = (await _mysql.GetMasterStatusAsync(connection, cancellationToken)).GtidExecuted;
            newExecuted = (await _mysql.GetMasterStatusAsync(master, cancellationToken)).GtidExecuted;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "读取 GTID 位点失败（project={ProjectId}）", projectId);
            await SetStateAsync(connection, "读取复制位点失败，稍后重试", RetryDelay, LogLevel.Debug,
                cancellationToken);
            return false;
        }

        // 旧主若存在新主没有的事务（转移后仍写入/未传送写入），复制无法回滚这些事务，禁止自动回归。
        if (!GtidSet.IsSubset(oldExecuted, newExecuted))
        {
            await SetStateAsync(connection,
                "旧主库存在新主库没有的事务（GTID 分歧），已置只读；请人工重建或确认数据后重新加入",
                BlockedRetryDelay, LogLevel.Critical, cancellationToken);
            return false;
        }

        // 新主库账号可能缺失或密码与已存密文不一致：先实际登录验证，失败则按全部 Host 重置后重试。
        if (!await EnsureCredentialsAsync(master, relation, password, cancellationToken))
        {
            await SetStateAsync(connection,
                "新主库复制账号不可用：认证失败且自动重置未成功，请检查主库管理员权限或手动重置密码",
                RetryDelay, LogLevel.Warning, cancellationToken);
            return false;
        }

        try
        {
            var result = await _mysql.ConfigureSlaveAsync(master, connection, relation.SyncAccount, password,
                null, null, true, "ON", cancellationToken);
            if (!result.Ok)
            {
                await SetStateAsync(connection, $"重建复制失败：{result.Reason ?? "未知原因"}", RetryDelay,
                    LogLevel.Warning, cancellationToken);
                return false;
            }
        }
        catch (Exception ex)
        {
            // 不记录异常消息，避免 MySQL 语法错误回显中包含密码。
            _logger.LogError("旧主库重建复制失败（project={ProjectId} connection={ConnectionId} error={Error}）",
                projectId, connection.Id, ex.GetType().Name);
            await SetStateAsync(connection, "重建复制失败，稍后重试", RetryDelay, LogLevel.Warning,
                cancellationToken);
            return false;
        }

        return true;
    }

    /// <summary>追平后启用连接、补齐复制链路并清空待回归标记，恢复读流量。</summary>
    private async Task CompleteAsync(Connection connection, CancellationToken cancellationToken)
    {
        var projectId = connection.ProjectId;
        await _gate.WriteAsync(async () =>
        {
            await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            var now = DateTimeOffset.UtcNow;

            var row = await db.Connections
                .FirstOrDefaultAsync(c => c.Id == connection.Id && c.ProjectId == projectId, cancellationToken);
            if (row is null) return;

            row.Enabled = true;
            row.PendingRejoin = false;
            row.RejoinMessage = null;
            row.UpdatedAt = now;

            var relation = await db.ReplicationRelations
                .FirstOrDefaultAsync(r => r.ProjectId == projectId, cancellationToken);
            if (relation is not null)
            {
                var link = await db.ReplicationLinks
                    .FirstOrDefaultAsync(l => l.RelationId == relation.Id && l.SlaveConnId == connection.Id,
                        cancellationToken);
                if (link is null)
                {
                    db.ReplicationLinks.Add(new ReplicationLink
                    {
                        RelationId = relation.Id,
                        SlaveConnId = connection.Id,
                        Enabled = true,
                        CreatedAt = now
                    });
                }
                else
                {
                    link.Enabled = true;
                    link.UpdatedAt = now;
                }

                // 回归的旧主重新回到候选末尾：故障转移会移除新主，候选列表可能已空，
                // 不补回将导致下一次故障没有任何可提升节点（设计 14.9 / 14.10）。
                var hasConfig = await db.FailoverConfigs
                    .AnyAsync(c => c.ProjectId == projectId, cancellationToken);
                var inCandidates = await db.FailoverCandidates
                    .AnyAsync(c => c.ProjectId == projectId && c.ConnectionId == connection.Id, cancellationToken);
                if (hasConfig && !inCandidates)
                {
                    var maxPriority = await db.FailoverCandidates
                        .Where(c => c.ProjectId == projectId)
                        .Select(c => (int?)c.Priority)
                        .MaxAsync(cancellationToken) ?? 0;
                    db.FailoverCandidates.Add(new FailoverCandidate
                    {
                        ProjectId = projectId,
                        ConnectionId = connection.Id,
                        Priority = maxPriority + 1,
                        CreatedAt = now
                    });
                }
            }

            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }, cancellationToken);

        _configuredAt.TryRemove(connection.Id, out _);
        _nextAttempt.TryRemove(connection.Id, out _);
        _logged.TryRemove(connection.Id, out _);
        _ioErrorCount.TryRemove(connection.Id, out _);
        _cache.Invalidate(projectId);
        _configProvider.Invalidate(projectId);
        _pool.Invalidate(connection.Id);
        _runtime.IncrementConnectionEpoch(connection.Id);
        _runtime.IncrementProjectEpoch(projectId);
        _logger.LogWarning("旧主库自动回归完成，已启用为从库（project={ProjectId} connection={ConnectionId}）",
            projectId, connection.Id);
    }

    /// <summary>
    /// 落库回归状态；文案未变化不重复写库，按状态变化记录一次日志，避免恢复期间刷屏。
    /// delay 为空表示下一轮继续检查（探活/追平阶段）。
    /// </summary>
    private async Task SetStateAsync(Connection connection, string message, TimeSpan? delay,
        LogLevel level, CancellationToken cancellationToken)
    {
        if (delay is { } retry) _nextAttempt[connection.Id] = DateTimeOffset.UtcNow + retry;

        if (string.Equals(connection.RejoinMessage, message, StringComparison.Ordinal)) return;

        await _gate.WriteAsync(async () =>
        {
            await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
            var row = await db.Connections.FirstOrDefaultAsync(
                c => c.Id == connection.Id && c.ProjectId == connection.ProjectId, cancellationToken);
            if (row is null) return;
            row.RejoinMessage = message;
            row.UpdatedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(cancellationToken);
        }, cancellationToken);
        _cache.Invalidate(connection.ProjectId);

        var previous = _logged.TryGetValue(connection.Id, out var last) ? last : "";
        if (string.Equals(previous, message, StringComparison.Ordinal)) return;
        _logged[connection.Id] = message;
        _logger.Log(level, "旧主库回归状态（project={ProjectId} connection={ConnectionId}）：{Message}",
            connection.ProjectId, connection.Id, message);
    }

    /// <summary>解密已存复制凭据；密文缺失或损坏时返回 null，由调用方按阻塞状态处理。</summary>
    private string? TryUnprotect(ReplicationRelation relation)
    {
        if (string.IsNullOrWhiteSpace(relation.SyncPasswordCipher)) return null;
        try
        {
            return _protector.Unprotect(relation.SyncPasswordCipher);
        }
        catch (Exception ex)
        {
            // 不记录密文内容，仅记录异常类型。
            _logger.LogError("复制账号密码解密失败（project={ProjectId} error={Error}）",
                relation.ProjectId, ex.GetType().Name);
            return null;
        }
    }

    /// <summary>
    /// 验证新主库上的统一复制凭据：先实际登录；失败则按全部 Host 重置密码后复验（设计 14.9）。
    /// </summary>
    /// <remarks>
    /// 复制线程命中 &lt;user&gt;@localhost 时会以 1045 长期停摆，只重置 &lt;user&gt;@% 无效，
    /// 因此这里统一按用户名重置所有 Host，使旧主库无需人工干预即可恢复复制。
    /// </remarks>
    private async Task<bool> EnsureCredentialsAsync(Connection master, ReplicationRelation relation,
        string password, CancellationToken cancellationToken)
    {
        var user = relation.SyncAccount!;
        var probe = await _mysql.TestReplicationCredentialsAsync(master, user, password, cancellationToken);
        if (probe.Ok) return true;

        var host = string.IsNullOrWhiteSpace(relation.SyncHost) ? "%" : relation.SyncHost!;
        try
        {
            await _mysql.EnsureReplicationAccountAsync(master, user, password, host, true, true, cancellationToken);
            _logger.LogWarning(
                "新主库复制账号认证失败（{Error}），已按全部 Host 重置密码（project={ProjectId}）",
                probe.Error, relation.ProjectId);
            return (await _mysql.TestReplicationCredentialsAsync(master, user, password, cancellationToken)).Ok;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "自动重置新主库复制账号失败（project={ProjectId}）", relation.ProjectId);
            return false;
        }
    }

    /// <summary>截断 MySQL 原始错误，避免状态文案过长或带换行破坏展示。</summary>
    private static string Truncate(string text, int max)
    {
        var flat = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return flat.Length <= max ? flat : flat[..max] + "…";
    }
}
