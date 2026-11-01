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

namespace SharpProxySQL.Api.Endpoints;

/// <summary>项目数据库连接管理：列表、增删改与连接测试（设计 10）。</summary>
public static class ConnectionEndpoints
{
    public static void MapConnectionEndpoints(this IEndpointRouteBuilder app)
    {
        // /test 测试未保存连接，/{id}/test 测试已保存连接（设计 10.1）。
        var group = app.MapGroup("/api/projects/{projectId:int}/connections").RequireAuthorization();
        group.MapGet("", ListAsync);
        group.MapPost("", CreateAsync);
        group.MapPost("/test", TestUnsavedAsync);
        group.MapPut("/{id:int}", UpdateAsync);
        group.MapDelete("/{id:int}", DeleteAsync);
        // 退役故障转移降级且不再回接的旧主库：删除连接并停掉回归/切回的悬挂状态（设计 14.11）。
        group.MapPost("/{id:int}/retire", RetireAsync);
        group.MapPost("/{id:int}/test", TestSavedAsync);
    }

    private static async Task<IResult> ListAsync(
        int projectId,
        string? role,
        string? keyword,
        IDbContextFactory<AppDbContext> dbFactory,
        ConnectionStringProtector protector)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        await ProjectGuard.RequireAsync(db, projectId, CancellationToken.None);

        var query = db.Connections.AsNoTracking().Where(c => c.ProjectId == projectId);
        if (!string.IsNullOrWhiteSpace(role)) query = query.Where(c => c.Role == role);
        if (!string.IsNullOrWhiteSpace(keyword))
        {
            var text = keyword.Trim();
            query = query.Where(c => c.Name.Contains(text) || c.Server.Contains(text));
        }
        var connections = await query.OrderBy(c => c.Id).ToListAsync();
        var weights = await db.RoutingWeights.AsNoTracking()
            .Where(w => w.ProjectId == projectId)
            .ToDictionaryAsync(w => w.ConnectionId, w => w.Weight);

        var list = connections.Select(connection =>
        {
            // DTO 中连接串始终打星，明文只在建立后端连接时解密（设计 10.2）。
            var parsed = EndpointHelpers.ParseProtected(protector, connection, out _);
            var weight = connection.Role == "master" ? 100 : EndpointHelpers.WeightOf(weights, connection.Id);
            return DtoFactory.Connection(connection, parsed, weight);
        }).ToList();
        return ApiResults.Ok(list);
    }

    private static async Task<IResult> CreateAsync(
        int projectId,
        ConnectionSaveRequest request,
        IDbContextFactory<AppDbContext> dbFactory,
        SqliteWriteGate gate,
        MySqlControlPlane mysql,
        ConnectionStringProtector protector,
        ConnectionTestTicketStore tickets,
        ProjectConfigProvider configProvider)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var project = await ProjectGuard.RequireAsync(db, projectId, CancellationToken.None);

        var name = (request.Name ?? "").Trim();
        if (name.Length == 0) throw new BusinessException(ErrorCodes.Validation, "请填写连接名称");
        if (name.Length > 64) throw new BusinessException(ErrorCodes.Validation, "连接名称不能超过 64 个字符");
        var role = (request.Role ?? "").Trim();
        if (role is not ("master" or "slave"))
            throw new BusinessException(ErrorCodes.Validation, "请选择连接角色");

        var parsed = ConnectionStringParser.Parse(request.ConnectionString);
        if (ConnectionStringParser.HasMaskedPassword(parsed))
            throw new BusinessException(ErrorCodes.Validation, "请填写密码");
        if (string.IsNullOrWhiteSpace(parsed.Database)) parsed.Database = project.Name;
        if (string.IsNullOrWhiteSpace(parsed.Charset)) parsed.Charset = "utf8mb4";
        ConnectionStringParser.ValidateForSave(parsed);

        var fingerprint = ConnectionStringParser.Fingerprint(parsed);
        // 先测试后保存：必须存在同一连接串指纹的测试票据，前端绕过也无效（设计 10.5）。
        var ticket = tickets.Get(projectId, fingerprint)
                     ?? throw new BusinessException(ErrorCodes.RuleViolation, Messages.MustTestBeforeSave);

        // 每项目仅允许一个主库，并发由 ux_conn_master 唯一索引兜底（设计 10.6）。
        if (role == "master" && await db.Connections.AnyAsync(c => c.ProjectId == projectId && c.Role == "master"))
            throw new BusinessException(ErrorCodes.Conflict, Messages.OnlyOneMaster);
        if (await db.Connections.AnyAsync(c => c.ProjectId == projectId && c.Name == name))
            throw new BusinessException(ErrorCodes.Conflict, "连接名称在该项目内已存在");

        var weight = role == "slave" ? Math.Clamp(request.Weight ?? 100, 1, 1000) : 100;
        var connection = new Connection
        {
            ProjectId = projectId,
            Name = name,
            Role = role,
            Server = parsed.Server.Trim(),
            Port = parsed.Port,
            Database = parsed.Database.Trim(),
            Uid = parsed.Uid.Trim(),
            Charset = parsed.Charset.Trim(),
            ConnectionStringCipher = protector.Protect(ConnectionStringParser.Normalize(parsed)),
            Enabled = request.Enabled ?? true,
            Note = (request.Note ?? "").Trim(),
            MaxConnections = Math.Clamp(request.MaxConnections ?? 100, 1, 10000),
            LastTestedAt = ticket.TestedAt,
            LastTestFingerprint = fingerprint,
            ServerVersion = ticket.ServerVersion,
            ServerPlatform = ticket.Platform,
            ServerId = ticket.ServerId,
            LastLatencyMs = ticket.LatencyMs
        };

        await gate.WriteAsync(async () =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            db.Connections.Add(connection);
            await db.SaveChangesAsync();
            if (role == "slave")
            {
                db.RoutingWeights.Add(new RoutingWeight
                {
                    ProjectId = projectId,
                    ConnectionId = connection.Id,
                    Weight = weight
                });
                await db.SaveChangesAsync();
            }
            await transaction.CommitAsync();
        });

        configProvider.Invalidate(projectId);
        return ApiResults.Ok(DtoFactory.Connection(connection, parsed, weight), "连接已创建");
    }

    private static async Task<IResult> UpdateAsync(
        int projectId,
        int id,
        ConnectionSaveRequest request,
        IDbContextFactory<AppDbContext> dbFactory,
        SqliteWriteGate gate,
        ConnectionStringProtector protector,
        ConnectionTestTicketStore tickets,
        ProxyRuntimeState runtime,
        BackendPool pool,
        ProjectConfigProvider configProvider)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        await ProjectGuard.RequireAsync(db, projectId, CancellationToken.None);
        var connection = await db.Connections.FirstOrDefaultAsync(c => c.Id == id && c.ProjectId == projectId);
        if (connection is null) throw new BusinessException(ErrorCodes.NotFound, Messages.ConnectionNotFound);

        var role = (request.Role ?? "").Trim();
        if (role.Length > 0 && !string.Equals(role, connection.Role, StringComparison.Ordinal))
            // 角色决定拓扑语义，变更必须删除重建，避免复制关系与权重错乱（设计 10.5 / 10.6）。
            throw new BusinessException(ErrorCodes.RuleViolation, Messages.RoleImmutable);
        // 待回归旧主追平后由回归巡检自动启用；人工提前启用会让读流量落到未追平节点（设计 14.9）。
        if (request.Enabled == true && connection.PendingRejoin)
            throw new BusinessException(ErrorCodes.Conflict, "旧主库正在自动回归，追平后将自动启用");

        var parsed = ConnectionStringParser.Parse(request.ConnectionString);
        // 编辑时前端回填的是打星连接串；密码为掩码则沿用已保存的明文（设计 10.2 / 10.5）。
        parsed = await PasswordResolution.ResolveAsync(db, protector, projectId, parsed, connection.Id, CancellationToken.None);
        if (string.IsNullOrWhiteSpace(parsed.Database)) parsed.Database = connection.Database;
        if (string.IsNullOrWhiteSpace(parsed.Charset)) parsed.Charset = connection.Charset;
        ConnectionStringParser.ValidateForSave(parsed);

        var name = (request.Name ?? "").Trim();
        if (name.Length == 0) name = connection.Name;
        if (name.Length > 64) throw new BusinessException(ErrorCodes.Validation, "连接名称不能超过 64 个字符");
        if (await db.Connections.AnyAsync(c => c.ProjectId == projectId && c.Name == name && c.Id != id))
            throw new BusinessException(ErrorCodes.Conflict, "连接名称在该项目内已存在");

        var fingerprint = ConnectionStringParser.Fingerprint(parsed);
        ConnectionTestTicket? ticket = null;
        // 仅名称/备注/权重等非连接字段变化时免测；连接串指纹变化必须有新票据（设计 10.5）。
        if (!string.Equals(fingerprint, connection.LastTestFingerprint, StringComparison.Ordinal))
        {
            ticket = tickets.Get(projectId, fingerprint)
                     ?? throw new BusinessException(ErrorCodes.RuleViolation, Messages.MustTestBeforeSave);
        }

        var weight = connection.Role == "slave" ? Math.Clamp(request.Weight ?? 100, 1, 1000) : 100;
        var changedEndpoint = !string.Equals(fingerprint, connection.LastTestFingerprint, StringComparison.Ordinal);

        await gate.WriteAsync(async () =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            connection.Name = name;
            connection.Server = parsed.Server.Trim();
            connection.Port = parsed.Port;
            connection.Database = parsed.Database.Trim();
            connection.Uid = parsed.Uid.Trim();
            connection.Charset = parsed.Charset.Trim();
            connection.ConnectionStringCipher = protector.Protect(ConnectionStringParser.Normalize(parsed));
            connection.Note = (request.Note ?? connection.Note ?? "").Trim();
            if (request.Enabled is { } enabled) connection.Enabled = enabled;
            if (request.MaxConnections is { } maxConnections)
                connection.MaxConnections = Math.Clamp(maxConnections, 1, 10000);
            if (ticket is not null)
            {
                connection.LastTestedAt = ticket.TestedAt;
                connection.LastTestFingerprint = fingerprint;
                connection.ServerVersion = ticket.ServerVersion;
                connection.ServerPlatform = ticket.Platform;
                connection.ServerId = ticket.ServerId;
                connection.LastLatencyMs = ticket.LatencyMs;
            }

            if (connection.Role == "slave")
            {
                var row = await db.RoutingWeights
                    .FirstOrDefaultAsync(w => w.ProjectId == projectId && w.ConnectionId == id);
                if (row is null)
                    db.RoutingWeights.Add(new RoutingWeight
                    {
                        ProjectId = projectId,
                        ConnectionId = id,
                        Weight = weight
                    });
                else
                    row.Weight = weight;
            }

            await db.SaveChangesAsync();
            await transaction.CommitAsync();
        });

        if (changedEndpoint)
        {
            // 递增连接 Epoch 让数据面旧会话失效，并清空该连接的后端池（设计 8.10 / 10.5）。
            runtime.IncrementConnectionEpoch(id);
            pool.Invalidate(id);
        }
        configProvider.Invalidate(projectId);
        return ApiResults.Ok(DtoFactory.Connection(connection, parsed, weight), "连接已保存");
    }

    private static async Task<IResult> TestUnsavedAsync(
        int projectId,
        ConnectionTestRequest request,
        IDbContextFactory<AppDbContext> dbFactory,
        MySqlControlPlane mysql,
        ConnectionTestTicketStore tickets)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        await ProjectGuard.RequireAsync(db, projectId, CancellationToken.None);

        var parsed = ConnectionStringParser.Parse(request.ConnectionString);
        if (string.IsNullOrWhiteSpace(parsed.Server))
            return ApiResults.Ok(new { ok = false, serverVersion = "", latencyMs = (int?)null, error = "Server 不能为空" });
        // 未保存连接的测试同样拒绝掩码密码，避免“测试通过但保存的是星号”（设计 10.4）。
        if (ConnectionStringParser.HasMaskedPassword(parsed))
            return ApiResults.Ok(new { ok = false, serverVersion = "", latencyMs = (int?)null, error = "请填写密码" });
        // 禁止服务端通过 LOAD DATA LOCAL 诱导客户端读取本地文件（设计 10.3 / 18.4）。
        if (parsed.Extras.TryGetValue("AllowLoadLocalInfile", out var allowLocal) &&
            allowLocal.Equals("true", StringComparison.OrdinalIgnoreCase))
            return ApiResults.Ok(new { ok = false, serverVersion = "", latencyMs = (int?)null, error = "不允许启用 AllowLoadLocalInfile" });

        var result = await mysql.TestAsync(parsed);
        if (result.Ok)
        {
            // 票据 TTL 10 分钟且仅在内存：保存时凭指纹复用，进程重启后需重测（设计 10.5）。
            tickets.Put(projectId, ConnectionStringParser.Fingerprint(parsed), new ConnectionTestTicket(
                result.ServerVersion, result.ServerId, result.LatencyMs ?? 0, DateTimeOffset.UtcNow, result.Platform));
        }
        return ApiResults.Ok(new
        {
            ok = result.Ok,
            serverVersion = result.ServerVersion,
            platform = result.Platform,
            latencyMs = result.LatencyMs,
            error = result.Error
        });
    }

    private static async Task<IResult> TestSavedAsync(
        int projectId,
        int id,
        IDbContextFactory<AppDbContext> dbFactory,
        SqliteWriteGate gate,
        MySqlControlPlane mysql,
        ConnectionStringProtector protector,
        ConnectionTestTicketStore tickets)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        await ProjectGuard.RequireAsync(db, projectId, CancellationToken.None);
        var connection = await db.Connections.FirstOrDefaultAsync(c => c.Id == id && c.ProjectId == projectId);
        if (connection is null) throw new BusinessException(ErrorCodes.NotFound, Messages.ConnectionNotFound);

        var parsed = mysql.Resolve(connection);
        var result = await mysql.TestAsync(parsed);

        await gate.WriteAsync(async () =>
        {
            // 测试失败也要落库：刷新 LastTestedAt 并清空延迟，供列表展示 disconnected（设计 10.2）。
            connection.LastTestedAt = DateTimeOffset.UtcNow;
            connection.LastLatencyMs = result.Ok ? result.LatencyMs : null;
            connection.ServerVersion = result.Ok ? result.ServerVersion : "";
            if (result.Ok && result.ServerId is { } serverId) connection.ServerId = serverId;
            if (result.Ok) connection.ServerPlatform = result.Platform;
            await db.SaveChangesAsync();
        });

        if (result.Ok)
        {
            tickets.Put(projectId, ConnectionStringParser.Fingerprint(parsed), new ConnectionTestTicket(
                result.ServerVersion, result.ServerId, result.LatencyMs ?? 0, DateTimeOffset.UtcNow, result.Platform));
        }
        return ApiResults.Ok(new
        {
            ok = result.Ok,
            serverVersion = result.ServerVersion,
            platform = result.Platform,
            latencyMs = result.LatencyMs,
            error = result.Error
        });
    }

    private static async Task<IResult> DeleteAsync(
        int projectId,
        int id,
        IDbContextFactory<AppDbContext> dbFactory,
        SqliteWriteGate gate,
        ProxyRuntimeState runtime,
        BackendPool pool,
        ProjectConfigProvider configProvider)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        await ProjectGuard.RequireAsync(db, projectId, CancellationToken.None);
        var connection = await db.Connections.FirstOrDefaultAsync(c => c.Id == id && c.ProjectId == projectId);
        if (connection is null) throw new BusinessException(ErrorCodes.NotFound, Messages.ConnectionNotFound);
        var role = connection.Role;

        await gate.WriteAsync(async () =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            // 删除从库连带其权重与复制链路；删除主库连带整条复制关系，需按 5.4 顺序（设计 10.6）。
            await CleanupConnectionAsync(db, projectId, connection);
            await transaction.CommitAsync();
        });

        runtime.IncrementConnectionEpoch(id);
        runtime.IncrementProjectEpoch(projectId);
        pool.Invalidate(id);
        configProvider.Invalidate(projectId);
        // 断开该项目现有会话，避免客户端继续使用已删除的连接配置（设计 10.6）。
        await runtime.TerminateProjectAsync(projectId, 2013, "Lost connection to MySQL server during query");
        return ApiResults.Ok(null, role == "master" ? "主库连接及复制关系已清理" : "连接已删除");
    }

    /// <summary>
    /// 退役旧主库：故障转移 / 切回降级后不再回接的连接一次性删除，停掉回归与切回巡检对它的悬挂等待（设计 14.11）。
    /// </summary>
    /// <remarks>
    /// 只有待回归（PendingRejoin）或待切回（FailbackPending）的从库可退役；当前主库与普通从库仍走 DELETE。
    /// 退役节点已停用，这里不主动断开项目会话，避免无关客户端被 2013 打断。
    /// </remarks>
    private static async Task<IResult> RetireAsync(
        int projectId,
        int id,
        IDbContextFactory<AppDbContext> dbFactory,
        SqliteWriteGate gate,
        ProxyRuntimeState runtime,
        BackendPool pool,
        ProjectConfigProvider configProvider)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        await ProjectGuard.RequireAsync(db, projectId, CancellationToken.None);
        var connection = await db.Connections.FirstOrDefaultAsync(c => c.Id == id && c.ProjectId == projectId);
        if (connection is null) throw new BusinessException(ErrorCodes.NotFound, Messages.ConnectionNotFound);

        if (connection.Role == "master")
            throw new BusinessException(ErrorCodes.RuleViolation, "当前主库不能退役，请先提升新的主库");
        if (!connection.PendingRejoin && !connection.FailbackPending)
            throw new BusinessException(ErrorCodes.RuleViolation, "该连接不是待回归 / 待切回的旧主库，请直接删除");
        // 切换进行中删除连接会与回归 / 切回 / 重指向任务互相踩踏（设计 14.9 / 14.10）。
        if (runtime.IsSwitching(projectId))
            throw new BusinessException(ErrorCodes.Concurrent, "项目正在执行故障转移，请稍后再退役旧主库");

        await gate.WriteAsync(async () =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            // 此刻该连接已是 slave，只清理自身链路，不会动新主库与其他从库（设计 5.4）。
            await CleanupConnectionAsync(db, projectId, connection);
            await transaction.CommitAsync();
        });

        runtime.IncrementConnectionEpoch(id);
        runtime.IncrementProjectEpoch(projectId);
        pool.Invalidate(id);
        configProvider.Invalidate(projectId);

        // 退役后候选可能为空：自动故障转移将不再触发，必须显式提醒，避免留下“以为还有备援”的假象。
        await using var checkDb = await dbFactory.CreateDbContextAsync();
        var hasCandidates = await checkDb.FailoverCandidates.AnyAsync(c => c.ProjectId == projectId);
        var hasSlaves = await checkDb.Connections.AnyAsync(c => c.ProjectId == projectId && c.Role == "slave");
        var warning = hasSlaves && !hasCandidates
            ? "当前项目没有候选从库，自动故障转移不会触发，请到故障转移配置补充"
            : null;
        return ApiResults.Ok(new { retired = connection.Name, warning }, "旧主库已退役");
    }

    /// <summary>
    /// 按 5.4 顺序清理连接及其路由权重、故障转移候选与复制链路；事务由调用方负责（设计 10.6）。
    /// </summary>
    private static async Task CleanupConnectionAsync(AppDbContext db, int projectId, Connection connection)
    {
        var id = connection.Id;
        await db.RoutingWeights.Where(w => w.ProjectId == projectId && w.ConnectionId == id).ExecuteDeleteAsync();
        await db.FailoverCandidates.Where(c => c.ProjectId == projectId && c.ConnectionId == id).ExecuteDeleteAsync();

        if (connection.Role == "slave")
        {
            await db.ReplicationLinks.Where(l => l.SlaveConnId == id).ExecuteDeleteAsync();
        }
        else
        {
            var relationId = await db.ReplicationRelations.AsNoTracking()
                .Where(r => r.ProjectId == projectId)
                .Select(r => (int?)r.Id)
                .FirstOrDefaultAsync();
            if (relationId is { } relation)
            {
                await db.ReplicationLinks.Where(l => l.RelationId == relation).ExecuteDeleteAsync();
                await db.ReplicationRelations.Where(r => r.Id == relation).ExecuteDeleteAsync();
            }
        }

        await db.Connections.Where(c => c.Id == id).ExecuteDeleteAsync();
    }
}
