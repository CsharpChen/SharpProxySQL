using Microsoft.EntityFrameworkCore;
using SharpProxySQL.Api.Contracts;
using SharpProxySQL.Api.Infrastructure;
using SharpProxySQL.Core.Contracts;
using SharpProxySQL.Core.Entities;
using SharpProxySQL.Core.Runtime;
using SharpProxySQL.Core.Security;
using SharpProxySQL.Data;
using SharpProxySQL.MySql;

namespace SharpProxySQL.Api.Services;

/// <summary>Replication wizard, monitoring and threshold operations (design 12 / 13).</summary>
/// <remarks>状态接口走 2 秒缓存，向导类接口一律实时；写库后统一失效缓存。</remarks>
public sealed class ReplicationService
{
    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly SqliteWriteGate _gate;
    private readonly MySqlControlPlane _mysql;
    private readonly ReplicationStatusCache _cache;
    private readonly MasterHealthState _healthState;
    private readonly ConnectionStringProtector _protector;
    private readonly ILogger<ReplicationService> _logger;

    public ReplicationService(
        IDbContextFactory<AppDbContext> dbFactory,
        SqliteWriteGate gate,
        MySqlControlPlane mysql,
        ReplicationStatusCache cache,
        MasterHealthState healthState,
        ConnectionStringProtector protector,
        ILogger<ReplicationService> logger)
    {
        _dbFactory = dbFactory;
        _gate = gate;
        _mysql = mysql;
        _cache = cache;
        _healthState = healthState;
        _protector = protector;
        _logger = logger;
    }

    /// <summary>供配置/拓扑写操作后主动失效项目缓存，避免监控页读到旧拓扑。</summary>
    public void Invalidate(int projectId) => _cache.Invalidate(projectId);

    /// <summary>监控状态聚合：命中 2 秒缓存直接返回，避免轮询打爆 MySQL（设计 13.1）。</summary>
    public async Task<ReplicationStatusDto?> GetStatusAsync(int projectId, CancellationToken cancellationToken = default)
    {
        if (_cache.TryGet<ReplicationStatusDto>(projectId, out var cached) && cached is not null) return cached;

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        await ProjectGuard.RequireAsync(db, projectId, cancellationToken);
        var relation = await db.ReplicationRelations.AsNoTracking()
            .FirstOrDefaultAsync(r => r.ProjectId == projectId, cancellationToken);
        if (relation is null) return null;

        var failover = await db.FailoverConfigs.AsNoTracking()
            .FirstOrDefaultAsync(c => c.ProjectId == projectId, cancellationToken);
        var healthEnabled = failover?.MasterHealthEnabled ?? false;

        var master = relation.MasterConnId is { } masterId
            ? await db.Connections.AsNoTracking().FirstOrDefaultAsync(c => c.Id == masterId && c.ProjectId == projectId, cancellationToken)
            : await db.Connections.AsNoTracking().FirstOrDefaultAsync(c => c.ProjectId == projectId && c.Role == "master", cancellationToken);
        var slaves = await LoadSlavesAsync(db, projectId, cancellationToken);

        var gtidMode = (relation.GtidMode ?? "OFF").Equals("ON", StringComparison.OrdinalIgnoreCase);

        ReplicationHealthDto? health = null;
        bool? healthy = null;
        if (healthEnabled && master is not null)
        {
            var snapshot = _healthState.Get(projectId);
            var interval = Math.Max(5, failover?.MasterHealthIntervalSec ?? 10);
            // 快照过期（约 3 个检查周期）才回源探活，健康页与后台巡检共用同一份状态（设计 13.6）。
            if (snapshot is null || DateTimeOffset.UtcNow - snapshot.CheckedAt > TimeSpan.FromSeconds(interval * 3))
            {
                var result = await _mysql.CheckMasterHealthAsync(master, cancellationToken);
                var checkedAt = DateTimeOffset.TryParse(result.CheckedAt, out var parsed) ? parsed : DateTimeOffset.UtcNow;
                snapshot = new MasterHealthSnapshot
                {
                    SelectOk = result.SelectOk,
                    ReadOnlyOff = result.ReadOnlyOff,
                    Writable = result.Writable,
                    CheckedAt = checkedAt
                };
                if (result.SelectOk && result.Writable) _healthState.ResetFailure(projectId);
                _healthState.Set(projectId, snapshot);
            }
            health = DtoFactory.Health(snapshot);
            healthy = snapshot.SelectOk && snapshot.Writable;
        }

        var statuses = await Task.WhenAll(slaves.Select(async slave =>
        {
            var status = await _mysql.GetSlaveStatusAsync(slave, slave.Id, gtidMode, cancellationToken);
            // 待切回标记来自连接行而非复制状态，补进快照供监控页展示（设计 14.10）。
            return status with { FailbackPending = slave.FailbackPending };
        }));
        // 从库状态并行采集，单个从库慢查询不放大整体响应时间。

        var dto = new ReplicationStatusDto
        {
            Mode = relation.GtidMode ?? "OFF",
            Threshold = relation.LagThresholdSec,
            MasterHealthEnabled = healthEnabled,
            Master = new ReplicationMasterDto
            {
                ConnectionId = master?.Id,
                Name = master?.Name ?? "—",
                Address = master is null ? "—" : $"{master.Server}:{master.Port}",
                BinlogFile = relation.BinlogFile,
                BinlogPosition = relation.BinlogPosition,
                GtidExecuted = relation.GtidExecuted,
                HealthEnabled = healthEnabled,
                Health = health,
                Healthy = healthy
            },
            Slaves = statuses.ToList(),
            UpdatedAt = DateTimeOffset.UtcNow
        };
        dto.Status = ComputeStatus(relation.Status, dto);
        _cache.Set(projectId, dto);
        return dto;
    }

    /// <summary>项目列表用的轻量状态；异常降级为 error，不拖垮列表接口（设计 9.2）。</summary>
    public async Task<string> CompositeStatusAsync(int projectId, CancellationToken cancellationToken = default)
    {
        try
        {
            var status = await GetStatusAsync(projectId, cancellationToken);
            return status?.Status ?? "none";
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "复制状态汇总失败（project={ProjectId}）", projectId);
            return "error";
        }
    }

    /// <summary>关系未完成返回 pending；线程异常、延迟超阈或 GTID 未对齐均判 error（设计 13.1）。</summary>
    private static string ComputeStatus(string relationStatus, ReplicationStatusDto dto)
    {
        if (!string.Equals(relationStatus, "ok", StringComparison.OrdinalIgnoreCase)) return "pending";
        foreach (var slave in dto.Slaves)
        {
            if (!string.Equals(slave.SlaveIoRunning, "Yes", StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(slave.SlaveSqlRunning, "Yes", StringComparison.OrdinalIgnoreCase))
                return "error";
            if (slave.SecondsBehindMaster is { } lag && lag > dto.Threshold) return "error";
            if (string.Equals(dto.Mode, "ON", StringComparison.OrdinalIgnoreCase) && slave.GtidAligned == false)
                return "error";
        }
        return "ok";
    }

    /// <summary>以 ReplicationLinks 为准枚举从库，未建 link 的连接不纳入拓扑（设计 12.5）。</summary>
    private static async Task<List<Connection>> LoadSlavesAsync(
        AppDbContext db, int projectId, CancellationToken cancellationToken)
    {
        var links = await db.ReplicationLinks.AsNoTracking().ToListAsync(cancellationToken);
        var relation = await db.ReplicationRelations.AsNoTracking()
            .FirstOrDefaultAsync(r => r.ProjectId == projectId, cancellationToken);
        if (relation is null) return new List<Connection>();

        var ids = links.Where(l => l.RelationId == relation.Id).Select(l => l.SlaveConnId).ToHashSet();
        if (ids.Count == 0) return new List<Connection>();
        return await db.Connections.AsNoTracking()
            .Where(c => c.ProjectId == projectId && ids.Contains(c.Id))
            .OrderBy(c => c.Id)
            .ToListAsync(cancellationToken);
    }

    /// <summary>向导 Step 1：只允许本项目 Role=master 的连接做体检（设计 12.2）。</summary>
    public async Task<MasterCheckResult> CheckMasterAsync(int projectId, int connectionId, CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var connection = await RequireMasterAsync(db, projectId, connectionId, cancellationToken);
        return await _mysql.CheckMasterAsync(connection, cancellationToken);
    }

    /// <summary>向导 Step 3：读取主库坐标并写入关系表，作为监控展示与重指向的基准（设计 12.4）。</summary>
    public async Task<MasterStatusResult> GetMasterStatusAsync(int projectId, int connectionId, CancellationToken cancellationToken = default)
    {
        MasterStatusResult status;
        int masterId;
        await using (var db = await _dbFactory.CreateDbContextAsync(cancellationToken))
        {
            var connection = await RequireMasterAsync(db, projectId, connectionId, cancellationToken);
            masterId = connection.Id;
            status = await _mysql.GetMasterStatusAsync(connection, cancellationToken);
            var relation = await db.ReplicationRelations.FirstOrDefaultAsync(r => r.ProjectId == projectId, cancellationToken);
            if (relation is null)
            {
                relation = new ReplicationRelation { ProjectId = projectId, Status = "pending" };
                db.ReplicationRelations.Add(relation);
            }
            relation.MasterConnId = masterId;
            // Step 3 是坐标的唯一写入点；Step 4 刻意不回写，避免备份起点覆盖监控展示（设计 12.4 / 12.5）。
            relation.BinlogFile = status.File;
            relation.BinlogPosition = status.Position;
            relation.GtidMode = status.GtidMode;
            relation.GtidExecuted = status.GtidExecuted;
            await _gate.WriteAsync(async () => await db.SaveChangesAsync(cancellationToken), cancellationToken);
        }
        _cache.Invalidate(projectId);
        return status;
    }

    /// <summary>
    /// 向导 Step 2 的配置片段；角色非法时按主库生成，避免返回空内容。
    /// 每个节点都可能被提升为主库，因此主从片段都包含 log_bin/log_replica_updates/GTID 等可切换参数（设计 12.3 / 14.9）。
    /// </summary>
    /// <remarks>
    /// 选项文件统一使用下划线写法：Windows 与 Linux 的 my.ini/my.cnf 都接受 server_id，且与 SQL 变量名一致，
    /// 避免“Windows 必须用 server_id”的误解；仅文件位置、文件名与重启命令随平台变化（设计 12.2）。
    /// </remarks>
    public static (string Role, string FileName, string Content) IniSnippet(
        string? role, bool gtid = true, string? platform = null)
    {
        var normalized = role == "slave" ? "slave" : "master";
        var windows = platform?.Contains("Windows", StringComparison.OrdinalIgnoreCase) == true;
        var mac = platform?.Contains("mac", StringComparison.OrdinalIgnoreCase) == true;
        var unix = !windows && !string.IsNullOrWhiteSpace(platform);
        var fileName = windows ? "my.ini" : unix ? "my.cnf" : "my.ini / my.cnf";
        var osLabel = windows ? "Windows" : mac ? "macOS" : unix ? "Linux" : "Windows / Linux";
        var restartHint = windows
            ? "# 重启：net stop mysql && net start mysql（服务名以实际安装为准）"
            : unix
                ? "# 重启：systemctl restart mysqld（服务名以实际安装为准）"
                : "# 重启：Windows 执行 net stop mysql && net start mysql；Linux 执行 systemctl restart mysqld";

        var lines = new List<string>
        {
            normalized == "master"
                ? $"# 主库配置片段（{osLabel} {fileName}；server_id 必须与项目内所有节点不同）"
                : $"# 从库配置片段（{osLabel} {fileName}；server_id 与其他节点不同，建议从 2 递增）",
            gtid
                ? "# 模式：GTID（支持故障转移后旧主库自动回归与自动切回；回归需项目已保存统一复制凭据）"
                : "# 模式：FILE（仅 file+position 复制；不支持故障转移后自动回归 / 自动切回）",
            // 选项文件两种写法等价，但下划线在 Windows/Linux 与 SQL 变量名保持一致，最不易出错。
            "# server_id 与 server-id 在选项文件中等价；SQL 中只能写 @@server_id / SET GLOBAL server_id",
            "[mysqld]",
            normalized == "master" ? "server_id=101" : "server_id=102",
            "log_bin=mysql-bin",
            "binlog_format=ROW",
            "binlog_row_image=FULL",
            // 故障转移会把主库降级为从库，再由从库升回主库；两个方向都需要写 binlog。
            "log_replica_updates=ON",
            "# MySQL 5.7 请改用 log_slave_updates=ON",
            "relay_log=mysql-relay-bin",
            "relay_log_recovery=ON"
        };
        if (gtid)
        {
            lines.Add("gtid_mode=ON");
            lines.Add("enforce_gtid_consistency=ON");
        }
        else
        {
            lines.Add("# 如需故障转移后的自动回归 / 自动切回，请改为上述 GTID 配置后重启，并重新执行复制向导");
        }

        if (normalized == "master")
        {
            lines.Add("read_only=OFF");
        }
        else
        {
            lines.Add("read_only=ON");
            lines.Add("# 提升为主库后 SET GLOBAL 不会持久化，请同步把本行改为 OFF 或删除");
        }

        // 跨平台复制的隐性坑：Windows 默认 1、Linux 默认 0，且 8.0 初始化后不可修改。
        lines.Add("# 跨平台注意：所有节点 lower_case_table_names 必须一致（Windows 默认 1、Linux 默认 0，初始化后不可改）");
        lines.Add(restartHint);
        return (normalized, fileName, string.Join('\n', lines));
    }

    /// <summary>
    /// 向导 Step 2 / 复制账号管理：创建、授权或重置复制账号，并把统一账号密码加密落库（设计 12.3 / 12.7 / 14.9）。
    /// </summary>
    /// <remarks>显式重置时同步重置同名账号在 mysql.user 的全部 Host，避免 localhost 覆盖导致 1045 无法自愈。</remarks>
    public async Task<ReplAccountResult> CreateAccountAsync(
        CreateReplicationAccountRequest request, CancellationToken cancellationToken = default)
    {
        if (request.ConnectionId is not { } connectionId)
            throw new BusinessException(ErrorCodes.Validation, "请选择当前项目的主库连接");
        if (string.IsNullOrWhiteSpace(request.User))
            throw new BusinessException(ErrorCodes.Validation, "请填写复制账号");

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var connection = await db.Connections.AsNoTracking().FirstOrDefaultAsync(c => c.Id == connectionId, cancellationToken);
        if (connection is null || connection.Role != "master")
            throw new BusinessException(ErrorCodes.Validation, "请选择当前项目的主库连接");

        var user = request.User.Trim();
        var host = string.IsNullOrWhiteSpace(request.Host) ? "%" : request.Host.Trim();
        var reset = request.ResetPassword ?? false;
        var result = await _mysql.EnsureReplicationAccountAsync(connection, user,
            request.Password ?? "", host, reset, reset, cancellationToken);

        // 用新密码实际登录一次：能在进入 Step 4 前暴露密码错误 / Host 覆盖问题（设计 12.3）。
        if (!string.IsNullOrEmpty(request.Password))
        {
            var probe = await _mysql.TestReplicationCredentialsAsync(connection, user, request.Password!, cancellationToken);
            result = result with { CredentialsVerified = probe.Ok, MatchedHost = probe.MatchedHost };
        }

        var relation = await db.ReplicationRelations.FirstOrDefaultAsync(r => r.ProjectId == connection.ProjectId, cancellationToken);
        if (relation is null)
        {
            relation = new ReplicationRelation { ProjectId = connection.ProjectId, Status = "pending" };
            db.ReplicationRelations.Add(relation);
        }
        relation.MasterConnId = connection.Id;
        relation.SyncAccount = user;
        relation.SyncHost = host;
        // 仅新建/显式重置或验证通过时覆盖密文，避免把错误密码写库后拖垮自动回归（设计 12.7 / 14.9）。
        if (!string.IsNullOrEmpty(request.Password) && (result.PasswordReset || result.CredentialsVerified == true))
            relation.SyncPasswordCipher = _protector.Protect(request.Password);
        relation.UpdatedAt = DateTimeOffset.UtcNow;
        await _gate.WriteAsync(async () => await db.SaveChangesAsync(cancellationToken), cancellationToken);
        _cache.Invalidate(connection.ProjectId);
        return result;
    }

    /// <summary>
    /// 复制账号管理页“已有账号”接入：先验证登录与复制权限，缺权限时用主库管理凭据自动补齐并复验，全部通过后才加密保存（设计 12.3 / 12.7）。
    /// </summary>
    /// <remarks>
    /// 验证顺序不可颠倒：密码错误时绝不补授权、不落库，避免把错误凭据写入项目统一账号并拖垮旧主自动回归。
    /// 授权对象使用 SHOW GRANTS 实际命中的 Host，兼容账号只存在 localhost 的情况。
    /// </remarks>
    public async Task<ReplicationAccountSaveDto> AttachAccountAsync(
        int projectId, CreateReplicationAccountRequest request, CancellationToken cancellationToken = default)
    {
        if (request.ConnectionId is not { } connectionId)
            throw new BusinessException(ErrorCodes.Validation, "请选择当前项目的主库连接");
        if (string.IsNullOrWhiteSpace(request.User))
            throw new BusinessException(ErrorCodes.Validation, "请填写复制账号");
        if (string.IsNullOrEmpty(request.Password))
            throw new BusinessException(ErrorCodes.Validation, "请填写复制账号密码，用于验证已有账号");

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var connection = await db.Connections.AsNoTracking()
            .FirstOrDefaultAsync(c => c.Id == connectionId && c.ProjectId == projectId, cancellationToken);
        if (connection is null || connection.Role != "master")
            throw new BusinessException(ErrorCodes.Validation, "请选择当前项目的主库连接");

        var user = request.User.Trim();
        var probe = await _mysql.TestReplicationCredentialsAsync(connection, user, request.Password, cancellationToken);
        if (!probe.Ok)
            return new ReplicationAccountSaveDto { User = user, Error = probe.Error };

        var granted = new List<string>();
        if (probe.CanReplicate == false && probe.MissingPrivileges is { Count: > 0 } missing)
        {
            if (string.IsNullOrWhiteSpace(probe.MatchedHost))
                return new ReplicationAccountSaveDto { User = user, Error = "无法识别账号实际命中的 Host，不能自动补授权" };
            await _mysql.GrantReplicationPrivilegesAsync(connection, user, probe.MatchedHost, cancellationToken);
            granted.AddRange(missing);
            // 补授权后复验，确保权限确实生效（GRANT 失败或 Host 不一致都会在这里暴露）。
            probe = await _mysql.TestReplicationCredentialsAsync(connection, user, request.Password, cancellationToken);
        }

        if (!probe.Ok || probe.CanReplicate != true)
        {
            return new ReplicationAccountSaveDto
            {
                User = user,
                MatchedHost = probe.MatchedHost,
                GrantedPrivileges = granted,
                Error = !string.IsNullOrEmpty(probe.Error)
                    ? probe.Error
                    : "账号缺少 REPLICATION SLAVE / REPLICATION CLIENT 权限，自动补授权未生效"
            };
        }

        var relation = await db.ReplicationRelations.FirstOrDefaultAsync(
            r => r.ProjectId == projectId, cancellationToken);
        if (relation is null)
        {
            relation = new ReplicationRelation { ProjectId = projectId, Status = "pending" };
            db.ReplicationRelations.Add(relation);
        }
        relation.MasterConnId = connection.Id;
        relation.SyncAccount = user;
        // 保存实际命中的 Host：后续节点提升时 Ensure 会按该 Host 重建/授权，避免 localhost 覆盖导致 1045。
        relation.SyncHost = string.IsNullOrWhiteSpace(probe.MatchedHost) ? "%" : probe.MatchedHost;
        relation.SyncPasswordCipher = _protector.Protect(request.Password!);
        relation.UpdatedAt = DateTimeOffset.UtcNow;
        await _gate.WriteAsync(async () => await db.SaveChangesAsync(cancellationToken), cancellationToken);
        _cache.Invalidate(projectId);

        return new ReplicationAccountSaveDto
        {
            Ok = true,
            Saved = true,
            User = user,
            MatchedHost = relation.SyncHost!,
            GrantedPrivileges = granted
        };
    }

    /// <summary>读取项目统一复制账号（不含密码），供复制账号管理与向导复用（设计 12.3）。</summary>
    public async Task<ReplicationAccountDto> GetAccountAsync(int projectId, CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        await ProjectGuard.RequireAsync(db, projectId, cancellationToken);
        var relation = await db.ReplicationRelations.AsNoTracking()
            .FirstOrDefaultAsync(r => r.ProjectId == projectId, cancellationToken);
        var master = await ResolveMasterAsync(db, projectId, relation, cancellationToken);
        return new ReplicationAccountDto
        {
            MasterConnectionId = master?.Id,
            MasterName = master?.Name ?? "—",
            MasterAddress = master is null ? "—" : $"{master.Server}:{master.Port}",
            User = string.IsNullOrWhiteSpace(relation?.SyncAccount) ? "repl" : relation!.SyncAccount!,
            Host = string.IsNullOrWhiteSpace(relation?.SyncHost) ? "%" : relation!.SyncHost!,
            HasPassword = !string.IsNullOrWhiteSpace(relation?.SyncPasswordCipher),
            UpdatedAt = relation?.UpdatedAt
        };
    }

    /// <summary>用已保存密文或本次输入验证复制凭据；返回 MySQL 实际命中的 Host（设计 12.3）。</summary>
    public async Task<ReplicationCredentialTestDto> TestAccountAsync(
        int projectId, TestReplicationAccountRequest request, CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        await ProjectGuard.RequireAsync(db, projectId, cancellationToken);
        var relation = await db.ReplicationRelations.AsNoTracking()
            .FirstOrDefaultAsync(r => r.ProjectId == projectId, cancellationToken);
        // Step 2 尚未落库时允许显式传入账号与主库连接，避免首次建号前无法试密码（设计 12.3）。
        var user = string.IsNullOrWhiteSpace(request.User) ? relation?.SyncAccount : request.User.Trim();
        if (string.IsNullOrWhiteSpace(user))
            throw new BusinessException(ErrorCodes.RuleViolation, "尚未保存复制账号，请先填写账号或保存统一账号");

        Connection? master;
        if (request.ConnectionId is { } connectionId)
        {
            master = await db.Connections.AsNoTracking()
                .FirstOrDefaultAsync(c => c.Id == connectionId && c.ProjectId == projectId, cancellationToken);
            if (master is null || master.Role != "master")
                throw new BusinessException(ErrorCodes.Validation, "请选择当前项目的主库连接");
        }
        else
        {
            master = await ResolveMasterAsync(db, projectId, relation, cancellationToken)
                     ?? throw new BusinessException(ErrorCodes.RuleViolation, "当前项目缺少主库连接");
        }

        string password;
        var source = "saved";
        if (!string.IsNullOrEmpty(request.Password))
        {
            password = request.Password;
            source = "input";
        }
        else
        {
            if (string.IsNullOrWhiteSpace(relation?.SyncPasswordCipher))
                throw new BusinessException(ErrorCodes.RuleViolation, "尚未保存复制账号密码，请填写密码验证或先保存");
            password = UnprotectOrThrow(relation.SyncPasswordCipher!, projectId);
        }

        var probe = await _mysql.TestReplicationCredentialsAsync(master, user, password, cancellationToken);
        return new ReplicationCredentialTestDto
        {
            Ok = probe.Ok,
            User = user,
            MatchedHost = probe.MatchedHost,
            Error = probe.Error,
            Source = source,
            CanReplicate = probe.CanReplicate,
            MissingPrivileges = probe.MissingPrivileges ?? new List<string>()
        };
    }

    /// <summary>在项目内全部节点（主库 + 从库 + 待回归旧主）上验证统一复制凭据，确保任一节点提升后都可被复制连接（设计 12.3 / 14.9）。</summary>
    public async Task<List<ReplicationCredentialNodeDto>> VerifyAccountNodesAsync(
        int projectId, CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        await ProjectGuard.RequireAsync(db, projectId, cancellationToken);
        var relation = await db.ReplicationRelations.AsNoTracking()
            .FirstOrDefaultAsync(r => r.ProjectId == projectId, cancellationToken);
        if (string.IsNullOrWhiteSpace(relation?.SyncAccount) || string.IsNullOrWhiteSpace(relation.SyncPasswordCipher))
            throw new BusinessException(ErrorCodes.RuleViolation, "尚未保存完整的复制账号与密码");
        var password = UnprotectOrThrow(relation.SyncPasswordCipher!, projectId);

        var connections = await db.Connections.AsNoTracking()
            .Where(c => c.ProjectId == projectId)
            .OrderBy(c => c.Role == "master" ? 0 : 1).ThenBy(c => c.Id)
            .ToListAsync(cancellationToken);
        var result = new List<ReplicationCredentialNodeDto>(connections.Count);
        foreach (var connection in connections)
        {
            var probe = await _mysql.TestReplicationCredentialsAsync(connection, relation.SyncAccount!, password,
                cancellationToken);
            result.Add(new ReplicationCredentialNodeDto
            {
                ConnectionId = connection.Id,
                Name = connection.Name,
                Address = $"{connection.Server}:{connection.Port}",
                Role = connection.Role,
                Enabled = connection.Enabled,
                PendingRejoin = connection.PendingRejoin,
                Ok = probe.Ok,
                MatchedHost = probe.MatchedHost,
                Error = probe.Error,
                CanReplicate = probe.CanReplicate,
                MissingPrivileges = probe.MissingPrivileges ?? new List<string>()
            });
        }
        return result;
    }

    /// <summary>
    /// 向导 Step 2：探测复制账号是否已存在；不落库、不改关系，供前端决定“使用已有账号/创建”（设计 12.3）。
    /// </summary>
    public async Task<ReplAccountCheckResult> CheckAccountAsync(
        int projectId, CheckReplicationAccountRequest request, CancellationToken cancellationToken = default)
    {
        if (request.ConnectionId is not { } connectionId)
            throw new BusinessException(ErrorCodes.Validation, "请选择当前项目的主库连接");
        if (string.IsNullOrWhiteSpace(request.User))
            throw new BusinessException(ErrorCodes.Validation, "请填写复制账号");

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var connection = await db.Connections.AsNoTracking()
            .FirstOrDefaultAsync(c => c.Id == connectionId && c.ProjectId == projectId, cancellationToken);
        if (connection is null || connection.Role != "master")
            throw new BusinessException(ErrorCodes.Validation, "请选择当前项目的主库连接");

        var host = string.IsNullOrWhiteSpace(request.Host) ? "%" : request.Host.Trim();
        return await _mysql.CheckReplicationAccountAsync(connection, request.User.Trim(), host, cancellationToken);
    }

    /// <summary>
    /// 向导 Step 4：在从库执行 CHANGE MASTER 并 upsert 关系与链路；复制密码加密落库供自动回归复用（设计 12.7 / 14.9）。
    /// </summary>
    public async Task<ConfigureSlaveResult> ConfigureSlaveAsync(
        int projectId, ConfigureSlaveRequest request, CancellationToken cancellationToken = default)
    {
        if (request.SlaveConnectionId is not { } slaveId)
            throw new BusinessException(ErrorCodes.Validation, "请选择当前项目的从库连接");
        if (string.IsNullOrWhiteSpace(request.MasterUser))
            throw new BusinessException(ErrorCodes.Validation, "请填写复制账号");

        ConfigureSlaveResult result;
        await using (var db = await _dbFactory.CreateDbContextAsync(cancellationToken))
        {
            var slave = await db.Connections.AsNoTracking()
                .FirstOrDefaultAsync(c => c.Id == slaveId && c.ProjectId == projectId, cancellationToken);
            if (slave is null || slave.Role != "slave")
                throw new BusinessException(ErrorCodes.Validation, "请选择当前项目的从库连接");
            // 故障转移降级的原主库由回归 / 切回巡检接管：人工重配会清掉待回归标记却不恢复启用，
            // 使两个巡检都不再处理该连接（设计 14.9 / 14.10）。
            if (slave.PendingRejoin)
                throw new BusinessException(ErrorCodes.RuleViolation,
                    "该连接是故障转移降级、正在自动回归的原主库，追平后由系统自动启用，请勿手动配置为从库");
            if (slave.FailbackPending)
                throw new BusinessException(ErrorCodes.RuleViolation,
                    "该连接已完成自动回归、等待自动切回主库，不能作为从库手动配置；请等待自动切回完成");

            var relation = await db.ReplicationRelations.FirstOrDefaultAsync(r => r.ProjectId == projectId, cancellationToken);
            var master = relation?.MasterConnId is { } masterId
                ? await db.Connections.AsNoTracking().FirstOrDefaultAsync(c => c.Id == masterId && c.ProjectId == projectId, cancellationToken)
                : await db.Connections.AsNoTracking().FirstOrDefaultAsync(c => c.ProjectId == projectId && c.Role == "master", cancellationToken);
            if (master is null)
                throw new BusinessException(ErrorCodes.RuleViolation, "当前项目缺少主库连接");

            // 密码留空表示复用项目统一复制凭据（AES-GCM 密文），避免向导刷新后要求再次输入（设计 12.3 / 14.9）。
            var password = request.MasterPassword;
            if (string.IsNullOrEmpty(password))
            {
                if (string.IsNullOrWhiteSpace(relation?.SyncPasswordCipher))
                    throw new BusinessException(ErrorCodes.Validation, "请输入复制账号密码，或先在复制账号管理中保存统一凭据");
                password = UnprotectOrThrow(relation!.SyncPasswordCipher!, projectId);
            }

            var gtidMode = relation?.GtidMode ?? "OFF";
            result = await _mysql.ConfigureSlaveAsync(master, slave, request.MasterUser.Trim(), password,
                request.File, request.Position, request.AutoPosition ?? false, gtidMode, cancellationToken);
            if (!result.Ok) return result;

            // 凭据预检只作提示：控制台主机的来源 Host 可能与从库不同，最终以从库 IO 线程错误为准。
            var probe = await _mysql.TestReplicationCredentialsAsync(master, request.MasterUser.Trim(), password,
                cancellationToken);
            if (!probe.Ok)
            {
                var warnings = result.Warnings is null ? new List<string>() : new List<string>(result.Warnings);
                warnings.Add($"复制凭据从控制台主机验证失败：{probe.Error}");
                result = result with { Warnings = warnings };
            }

            var targetMasterId = master.Id;
            var account = request.MasterUser.Trim();
            // 关系与链路在同一事务内 upsert，并经单写门串行化（设计 5.5）。
            await _gate.WriteAsync(async () =>
            {
                await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
                var now = DateTimeOffset.UtcNow;

                var current = await db.ReplicationRelations
                    .FirstOrDefaultAsync(r => r.ProjectId == projectId, cancellationToken);
                if (current is null)
                {
                    current = new ReplicationRelation { ProjectId = projectId, CreatedAt = now };
                    db.ReplicationRelations.Add(current);
                }
                current.MasterConnId = targetMasterId;
                current.SyncAccount = account;
                if (string.IsNullOrWhiteSpace(current.SyncHost)) current.SyncHost = "%";
                // 本次输入了密码才覆盖密文；留空复用已保存凭据，不清空（设计 12.7 / 14.9）。
                if (!string.IsNullOrEmpty(request.MasterPassword))
                    current.SyncPasswordCipher = _protector.Protect(request.MasterPassword);
                // 位点由 Step 3（master-status）记录主库当前值；此处不回写，避免存量备份起点覆盖监控展示。
                current.GtidMode = gtidMode;
                current.Status = "pending";
                current.UpdatedAt = now;
                await db.SaveChangesAsync(cancellationToken);

                // 只 upsert 当前从库的 link，同关系下其他从库链路保持不变（设计 12.5）。
                var link = await db.ReplicationLinks
                    .FirstOrDefaultAsync(l => l.RelationId == current.Id && l.SlaveConnId == slaveId,
                        cancellationToken);
                if (link is null)
                {
                    db.ReplicationLinks.Add(new ReplicationLink
                    {
                        RelationId = current.Id,
                        SlaveConnId = slaveId,
                        Enabled = true,
                        CreatedAt = now
                    });
                }
                else
                {
                    link.Enabled = true;
                    link.UpdatedAt = now;
                }
                await db.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
            }, cancellationToken);
        }
        _cache.Invalidate(projectId);
        return result;
    }

    /// <summary>向导 Step 5：实时读取从库状态，不读写状态缓存（设计 12.6）。</summary>
    public async Task<SlaveStatusResult> WizardSlaveStatusAsync(
        int projectId, int connectionId, CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var relation = await db.ReplicationRelations.AsNoTracking()
            .FirstOrDefaultAsync(r => r.ProjectId == projectId, cancellationToken);
        var connection = await db.Connections.AsNoTracking()
            .FirstOrDefaultAsync(c => c.Id == connectionId && c.ProjectId == projectId, cancellationToken);
        if (connection is null || connection.Role != "slave")
            throw new BusinessException(ErrorCodes.Validation, "请选择从库连接");
        var gtid = string.Equals(relation?.GtidMode, "ON", StringComparison.OrdinalIgnoreCase);
        return await _mysql.GetSlaveStatusAsync(connection, connection.Id, gtid, cancellationToken);
    }

    /// <summary>向导收尾：把关系标记为 ok；仅表示建立完成，不代表此刻已追平（设计 12.6）。</summary>
    public async Task<(string Status, string Message)> CompleteAsync(
        int projectId, string? message, CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var relation = await db.ReplicationRelations.FirstOrDefaultAsync(r => r.ProjectId == projectId, cancellationToken);
        if (relation is null)
            throw new BusinessException(ErrorCodes.RuleViolation, "复制关系尚未建立");
        if (!await db.ReplicationLinks.AnyAsync(l => l.RelationId == relation.Id, cancellationToken))
            throw new BusinessException(ErrorCodes.RuleViolation, "复制关系尚未建立");
        relation.Status = "ok";
        await _gate.WriteAsync(async () => await db.SaveChangesAsync(cancellationToken), cancellationToken);
        _cache.Invalidate(projectId);
        return ("ok", string.IsNullOrWhiteSpace(message) ? "复制关系已标记为完成" : message!);
    }

    /// <summary>延迟阈值写入关系表，监控状态据此判红（设计 13.2）。</summary>
    public async Task<int> UpdateThresholdAsync(int projectId, int? threshold, CancellationToken cancellationToken = default)
    {
        if (threshold is not { } value || value < 0 || value > 86400)
            throw new BusinessException(ErrorCodes.Validation, "请输入有效的延迟阈值");
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var relation = await db.ReplicationRelations.FirstOrDefaultAsync(r => r.ProjectId == projectId, cancellationToken);
        if (relation is null)
            throw new BusinessException(ErrorCodes.RuleViolation, Messages.NoReplicationRelation);
        relation.LagThresholdSec = value;
        await _gate.WriteAsync(async () => await db.SaveChangesAsync(cancellationToken), cancellationToken);
        _cache.Invalidate(projectId);
        return value;
    }

    /// <summary>单从库检查强制实时；查询后失效项目缓存，避免监控页继续展示旧值（设计 13.3）。</summary>
    public async Task<SlaveStatusResult> CheckSlaveAsync(int projectId, int connectionId, CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var relation = await db.ReplicationRelations.AsNoTracking()
            .FirstOrDefaultAsync(r => r.ProjectId == projectId, cancellationToken);
        var slave = await RequireSlaveAsync(db, projectId, connectionId, cancellationToken);
        var gtid = string.Equals(relation?.GtidMode, "ON", StringComparison.OrdinalIgnoreCase);
        var status = await _mysql.GetSlaveStatusAsync(slave, slave.Id, gtid, cancellationToken);
        _cache.Invalidate(projectId);
        return status;
    }

    /// <summary>重启复制线程；STOP 报 1199（未运行）由控制面忽略（设计 13.4）。</summary>
    public async Task RestartAsync(int projectId, int connectionId, CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var slave = await RequireSlaveAsync(db, projectId, connectionId, cancellationToken);
        await _mysql.RestartReplicationAsync(slave, cancellationToken);
        _cache.Invalidate(projectId);
    }

    /// <summary>FILE 模式跳过 1 个中继错误；GTID 模式下该手段无效，直接拒绝（设计 13.5）。</summary>
    public async Task SkipErrorAsync(int projectId, int connectionId, CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var relation = await db.ReplicationRelations.AsNoTracking()
            .FirstOrDefaultAsync(r => r.ProjectId == projectId, cancellationToken);
        if (string.Equals(relation?.GtidMode, "ON", StringComparison.OrdinalIgnoreCase))
            throw new BusinessException(ErrorCodes.RuleViolation,
                "GTID 模式下 sql_slave_skip_counter 无效，请使用 SET GTID_NEXT 等专用手段");
        var slave = await RequireSlaveAsync(db, projectId, connectionId, cancellationToken);
        await _mysql.SkipReplicationErrorAsync(slave, cancellationToken);
        _cache.Invalidate(projectId);
    }

    /// <summary>优先按复制关系的 MasterConnId 定位主库，缺失时回退 Role=master（设计 14.5）。</summary>
    private static async Task<Connection?> ResolveMasterAsync(
        AppDbContext db, int projectId, ReplicationRelation? relation, CancellationToken cancellationToken)
    {
        if (relation?.MasterConnId is { } masterId)
        {
            var byRelation = await db.Connections.AsNoTracking()
                .FirstOrDefaultAsync(c => c.Id == masterId && c.ProjectId == projectId, cancellationToken);
            if (byRelation is not null) return byRelation;
        }
        return await db.Connections.AsNoTracking()
            .FirstOrDefaultAsync(c => c.ProjectId == projectId && c.Role == "master", cancellationToken);
    }

    /// <summary>解密复制凭据；失败时记录不含密码的日志并返回可读错误（设计 12.7）。</summary>
    private string UnprotectOrThrow(string cipher, int projectId)
    {
        try
        {
            return _protector.Unprotect(cipher);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "复制账号密码解密失败（project={ProjectId}）", projectId);
            throw new BusinessException(ErrorCodes.RuleViolation, "复制账号密码解密失败，请重新保存复制账号");
        }
    }

    /// <summary>校验连接归属本项目且角色为主库，防止跨项目操作（设计 12.2）。</summary>
    private static async Task<Connection> RequireMasterAsync(
        AppDbContext db, int projectId, int connectionId, CancellationToken cancellationToken)
    {
        var connection = await db.Connections.AsNoTracking()
            .FirstOrDefaultAsync(c => c.Id == connectionId && c.ProjectId == projectId, cancellationToken);
        if (connection is null || connection.Role != "master")
            throw new BusinessException(ErrorCodes.Validation, "请选择当前项目的主库连接");
        return connection;
    }

    /// <summary>校验连接归属本项目且角色为从库，防止误对主库执行复制运维（设计 13.4）。</summary>
    private static async Task<Connection> RequireSlaveAsync(
        AppDbContext db, int projectId, int connectionId, CancellationToken cancellationToken)
    {
        var connection = await db.Connections.AsNoTracking()
            .FirstOrDefaultAsync(c => c.Id == connectionId && c.ProjectId == projectId, cancellationToken);
        if (connection is null || connection.Role != "slave")
            throw new BusinessException(ErrorCodes.NotFound, "从库连接不存在");
        return connection;
    }
}
