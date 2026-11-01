using System.Globalization;
using Microsoft.EntityFrameworkCore;
using SharpProxySQL.Api.Infrastructure;
using SharpProxySQL.Core.Contracts;
using SharpProxySQL.Core.Entities;
using SharpProxySQL.Core.Runtime;
using SharpProxySQL.Data;
using SharpProxySQL.Proxy;

namespace SharpProxySQL.Api.Endpoints;

/// <summary>项目仪表盘指标、代理启停与 SQL 审计查询（设计 15）。</summary>
public static class DashboardEndpoints
{
    public static void MapDashboardEndpoints(this IEndpointRouteBuilder app)
    {
        // 所有端点都需要项目作用域；proxy/start|stop 仅切换项目接入开关，不是全局监听（设计 15.4）。
        var group = app.MapGroup("/api/projects/{projectId:int}").RequireAuthorization();
        group.MapGet("/dashboard/overview", OverviewAsync);
        group.MapGet("/dashboard/qps", Qps);
        group.MapGet("/dashboard/traffic", TrafficAsync);
        group.MapPost("/dashboard/proxy/start", StartProxyAsync);
        group.MapPost("/dashboard/proxy/stop", StopProxyAsync);
        group.MapGet("/logs/sql", LogsAsync);
    }

    private static async Task<IResult> OverviewAsync(
        int projectId,
        IDbContextFactory<AppDbContext> dbFactory,
        ProxyRuntimeState runtime,
        MetricsCollector metrics,
        Services.SettingsService settings,
        CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var project = await ProjectGuard.RequireAsync(db, projectId, cancellationToken);

        var running = runtime.ListenerRunning && project.Enabled && project.ProxyEnabled;
        // uptime 为进程级监听器运行时长；项目停用或代理关闭时返回 0（设计 15.1）。
        var uptimeSec = running && runtime.StartedAt is { } startedAt
            ? Math.Max(0, (long)(DateTimeOffset.UtcNow - startedAt).TotalSeconds)
            : 0;

        var slaveCount = await db.Connections.AsNoTracking()
            .CountAsync(c => c.ProjectId == projectId && c.Role == "slave", cancellationToken);

        var counts = metrics.TopUsers(projectId, 50).ToDictionary(item => item.UserId, item => item.Count);
        List<object> topUsers = new();
        if (counts.Count > 0)
        {
            var users = await db.Users.AsNoTracking()
                .Where(u => u.ProjectId == projectId && u.Enabled)
                .ToListAsync(cancellationToken);
            topUsers = users
                .Where(user => counts.ContainsKey(user.Id))
                .OrderByDescending(user => counts[user.Id])
                .Take(5)
                .Select(user => (object)new { username = user.Username, count = counts[user.Id] })
                .ToList();
        }

        return ApiResults.Ok(new
        {
            running,
            version = Services.SettingsService.Version,
            port = settings.Current.Proxy.Port,
            connections = runtime.ActiveSessions(projectId),
            maxConnections = settings.Current.Proxy.MaxConnections,
            uptimeSec,
            slaveCount,
            topUsers
        });
    }

    private static IResult Qps(int projectId, MetricsCollector metrics) =>
        // 近 30 分钟、每 10 秒一个点，共 180 点；标签为服务器本地时间（设计 15.2）。
        ApiResults.Ok(new { points = metrics.QpsPoints(projectId) });

    private static async Task<IResult> TrafficAsync(
        int projectId,
        IDbContextFactory<AppDbContext> dbFactory,
        MetricsCollector metrics,
        CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        await ProjectGuard.RequireAsync(db, projectId, cancellationToken);
        var slaves = await db.Connections.AsNoTracking()
            .Where(c => c.ProjectId == projectId && c.Role == "slave" && c.Enabled)
            .OrderBy(c => c.Id)
            .ToListAsync(cancellationToken);

        var (writeToMaster, readPerTarget, _) = metrics.Window(projectId);
        // 统计窗口为最近 5 分钟，列出所有启用从库，无请求时补 0（设计 15.3）。
        var readToSlaves = slaves.Select(slave => new
        {
            connectionId = slave.Id,
            name = slave.Name,
            count = readPerTarget.GetValueOrDefault(slave.Id)
        }).ToList();

        return ApiResults.Ok(new { writeToMaster, readToSlaves });
    }

    private static async Task<IResult> StartProxyAsync(
        int projectId,
        IDbContextFactory<AppDbContext> dbFactory,
        SqliteWriteGate gate,
        ProjectConfigProvider configProvider,
        CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var project = await ProjectGuard.RequireTrackedAsync(db, projectId, cancellationToken);
        // 仅切换本项目接入开关；项目整体停用时不允许单独启动代理（设计 15.4）。
        if (!project.Enabled)
            throw new BusinessException(ErrorCodes.RuleViolation, "项目已停用，请先在项目管理中启用项目");

        await gate.WriteAsync(async () =>
        {
            project.ProxyEnabled = true;
            project.UpdatedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(cancellationToken);
        }, cancellationToken);

        configProvider.Invalidate(projectId);
        return ApiResults.Ok(new { running = true }, "代理已启动");
    }

    private static async Task<IResult> StopProxyAsync(
        int projectId,
        IDbContextFactory<AppDbContext> dbFactory,
        SqliteWriteGate gate,
        ProxyRuntimeState runtime,
        ProjectConfigProvider configProvider,
        CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var project = await ProjectGuard.RequireTrackedAsync(db, projectId, cancellationToken);

        await gate.WriteAsync(async () =>
        {
            project.ProxyEnabled = false;
            project.UpdatedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(cancellationToken);
        }, cancellationToken);

        runtime.IncrementProjectEpoch(projectId);
        configProvider.Invalidate(projectId);
        // 关闭项目代理入口后，现有会话统一下一条命令收到 2013 并断开（设计 9.4 / 15.4）。
        await runtime.TerminateProjectAsync(projectId, 2013, "Lost connection to MySQL server during query");
        return ApiResults.Ok(new { running = false }, "代理已停止，现有客户端连接将收到 ERROR 2013");
    }

    private static async Task<IResult> LogsAsync(
        int projectId,
        int? page,
        int? size,
        string? timeFrom,
        string? timeTo,
        string? user,
        string? target,
        string? type,
        string? keyword,
        bool? slowOnly,
        IDbContextFactory<AppDbContext> dbFactory,
        Services.SettingsService settings,
        CancellationToken cancellationToken)
    {
        // 分页默认 20、上限 100；关键词截断到 128 字符，避免超长 LIKE 拖慢审计表（设计 6.4 / 15.6）。
        var pageNo = Math.Max(1, page ?? 1);
        var pageSize = Math.Clamp(size ?? 20, 1, 100);

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        await ProjectGuard.RequireAsync(db, projectId, cancellationToken);

        var query = db.SqlLogs.AsNoTracking().Where(log => log.ProjectId == projectId);

        if (!string.IsNullOrWhiteSpace(user))
        {
            var name = user.Trim();
            query = query.Where(log => log.Username == name);
        }
        if (!string.IsNullOrWhiteSpace(target))
        {
            var name = target.Trim();
            query = query.Where(log => log.TargetName == name);
        }
        if (!string.IsNullOrWhiteSpace(type))
        {
            var kind = type.Trim().ToLowerInvariant();
            if (kind is "read" or "write") query = query.Where(log => log.SqlType == kind);
        }
        if (!string.IsNullOrWhiteSpace(keyword))
        {
            var text = keyword.Trim();
            if (text.Length > 128) text = text[..128];
            query = query.Where(log => log.SqlText.Contains(text));
        }
        var from = ParseLocal(timeFrom);
        if (from is { } fromValue) query = query.Where(log => log.CreatedAt >= fromValue);
        var to = ParseLocal(timeTo);
        if (to is { } toValue) query = query.Where(log => log.CreatedAt <= toValue);
        if (slowOnly == true) query = query.Where(log => log.Slow);

        var total = await query.CountAsync(cancellationToken);
        // (pageNo-1)*pageSize 在极大页码下会溢出 int，先按 long 计算；超出总数直接返回空页，避免无效的大偏移查询。
        var offset = (long)(pageNo - 1) * pageSize;
        var rows = offset >= total
            ? new List<SharpProxySQL.Core.Entities.SqlLog>()
            : await query.OrderByDescending(log => log.CreatedAt)
                .Skip((int)offset)
                .Take(pageSize)
                .ToListAsync(cancellationToken);

        var slowMs = settings.SlowQueryMs;
        // 慢查询判定取库内标记与当前阈值二者之一，阈值调整后历史日志也能正确展示（设计 15.6）。
        var list = rows.Select(log => new SqlLogDto
        {
            Id = log.Id,
            Time = log.CreatedAt,
            User = log.Username,
            SourceIp = log.SourceIp,
            Sql = log.SqlText,
            Type = log.SqlType,
            Target = log.TargetName,
            DurationMs = log.DurationMs,
            Success = log.Success,
            Error = log.ErrorMessage,
            Slow = log.Slow || log.DurationMs >= slowMs
        }).ToList();

        return ApiResults.Ok(new { list, total, page = pageNo, size = pageSize });
    }

    private static DateTimeOffset? ParseLocal(string? text)
    {
        // 前端时间按服务器本地时区解析，查询前统一转 UTC（设计 6.4）。
        if (string.IsNullOrWhiteSpace(text)) return null;
        return DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeLocal, out var parsed)
            ? parsed.ToUniversalTime()
            : null;
    }
}
