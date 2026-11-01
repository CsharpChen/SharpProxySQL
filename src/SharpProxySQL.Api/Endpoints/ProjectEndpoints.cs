using Microsoft.EntityFrameworkCore;
using SharpProxySQL.Api.Contracts;
using SharpProxySQL.Api.Infrastructure;
using SharpProxySQL.Api.Services;
using SharpProxySQL.Core.Contracts;
using SharpProxySQL.Core.Entities;
using SharpProxySQL.Core.Runtime;
using SharpProxySQL.Data;
using SharpProxySQL.Proxy;

namespace SharpProxySQL.Api.Endpoints;

/// <summary>项目管理：摘要、新建、启停与删除（设计 9）。</summary>
public static class ProjectEndpoints
{
    public static void MapProjectEndpoints(this IEndpointRouteBuilder app)
    {
        // 所有项目接口都要求 JWT；项目作用域由 ProjectGuard 统一校验存在性（设计 6.3）。
        var projects = app.MapGroup("/api/projects").RequireAuthorization();
        projects.MapGet("", ListAsync);
        projects.MapPost("", CreateAsync);
        projects.MapPost("/check-name", CheckNameAsync);
        projects.MapGet("/{projectId:int}", GetAsync);
        projects.MapPut("/{projectId:int}", UpdateAsync);
        projects.MapPatch("/{projectId:int}/status", SetStatusAsync);
        projects.MapDelete("/{projectId:int}", DeleteAsync);
    }

    private static async Task<IResult> ListAsync(
        IDbContextFactory<AppDbContext> dbFactory,
        ReplicationService replication)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var projects = await db.Projects.AsNoTracking().OrderBy(p => p.Id).ToListAsync();
        var result = new List<ProjectSummaryDto>(projects.Count);
        foreach (var project in projects)
            result.Add(await EndpointHelpers.BuildProjectSummaryAsync(db, project, replication, CancellationToken.None));
        return ApiResults.Ok(result);
    }

    private static async Task<IResult> GetAsync(
        int projectId,
        IDbContextFactory<AppDbContext> dbFactory,
        ReplicationService replication)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var project = await ProjectGuard.RequireAsync(db, projectId, CancellationToken.None);
        return ApiResults.Ok(await EndpointHelpers.BuildProjectSummaryAsync(db, project, replication, CancellationToken.None));
    }

    private static async Task<IResult> CreateAsync(
        ProjectCreateRequest request,
        IDbContextFactory<AppDbContext> dbFactory,
        SqliteWriteGate gate,
        ReplicationService replication)
    {
        var name = (request.Name ?? "").Trim();
        if (!ProjectGuard.IsValidProjectName(name))
            throw new BusinessException(ErrorCodes.Validation,
                "项目名需以字母或下划线开头，仅包含字母、数字、下划线，且不超过 64 个字符");

        await using var db = await dbFactory.CreateDbContextAsync();
        // 大小写不敏感查重，唯一索引 COLLATE NOCASE 兜底并发（设计 9.3）。
        if (await db.Projects.AnyAsync(p => p.Name.ToLower() == name.ToLower()))
            throw new BusinessException(ErrorCodes.Conflict, Messages.ProjectNameExists);

        var project = new Project
        {
            Name = name,
            DisplayName = (request.DisplayName ?? "").Trim(),
            Note = (request.Note ?? "").Trim(),
            Enabled = request.Enabled ?? true,
            ProxyEnabled = true
        };

        await gate.WriteAsync(async () =>
        {
            db.Projects.Add(project);
            await db.SaveChangesAsync();
        });

        return ApiResults.Ok(
            await EndpointHelpers.BuildProjectSummaryAsync(db, project, replication, CancellationToken.None),
            "项目创建成功");
    }

    private static async Task<IResult> CheckNameAsync(
        ProjectCreateRequest request,
        IDbContextFactory<AppDbContext> dbFactory)
    {
        // 仅提供前端即时提示；并发下仍以唯一索引与创建时的冲突为准（设计 9.3）。
        var name = (request.Name ?? "").Trim();
        if (name.Length == 0) return ApiResults.Ok(new { available = false });
        await using var db = await dbFactory.CreateDbContextAsync();
        var taken = await db.Projects.AnyAsync(p => p.Name.ToLower() == name.ToLower());
        return ApiResults.Ok(new { available = !taken });
    }

    private static async Task<IResult> UpdateAsync(
        int projectId,
        ProjectUpdateRequest request,
        IDbContextFactory<AppDbContext> dbFactory,
        SqliteWriteGate gate,
        ReplicationService replication)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var project = await ProjectGuard.RequireTrackedAsync(db, projectId, CancellationToken.None);

        var name = (request.Name ?? "").Trim();
        if (name.Length > 0 && !string.Equals(name, project.Name, StringComparison.Ordinal))
            // 项目名即默认库名与代理解析键，创建后不可修改（设计 9.3）。
            throw new BusinessException(ErrorCodes.RuleViolation, "项目名创建后不可修改");

        await gate.WriteAsync(async () =>
        {
            if (request.DisplayName is not null) project.DisplayName = request.DisplayName.Trim();
            if (request.Note is not null) project.Note = request.Note.Trim();
            await db.SaveChangesAsync();
        });

        return ApiResults.Ok(
            await EndpointHelpers.BuildProjectSummaryAsync(db, project, replication, CancellationToken.None),
            "项目已更新");
    }

    private static async Task<IResult> SetStatusAsync(
        int projectId,
        StatusRequest request,
        IDbContextFactory<AppDbContext> dbFactory,
        SqliteWriteGate gate,
        ProxyRuntimeState runtime,
        ProjectConfigProvider configProvider,
        ReplicationService replication)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var project = await ProjectGuard.RequireTrackedAsync(db, projectId, CancellationToken.None);

        await gate.WriteAsync(async () =>
        {
            project.Enabled = request.Enabled;
            await db.SaveChangesAsync();
        });

        runtime.IncrementProjectEpoch(projectId);
        configProvider.Invalidate(projectId);
        if (!request.Enabled)
            // 停用后新连接 1049，已有会话在下一条命令收到 2013 并关闭（设计 9.4）。
            await runtime.TerminateProjectAsync(projectId, 2013, "Lost connection to MySQL server during query");

        return ApiResults.Ok(
            await EndpointHelpers.BuildProjectSummaryAsync(db, project, replication, CancellationToken.None),
            request.Enabled ? "项目已启用" : "项目已停用");
    }

    private static async Task<IResult> DeleteAsync(
        int projectId,
        IDbContextFactory<AppDbContext> dbFactory,
        SqliteWriteGate gate,
        ProxyRuntimeState runtime,
        ProjectConfigProvider configProvider)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var project = await ProjectGuard.RequireAsync(db, projectId, CancellationToken.None);

        var hasConnections = await db.Connections.AnyAsync(c => c.ProjectId == projectId);
        var hasRelation = await db.ReplicationRelations.AnyAsync(r => r.ProjectId == projectId);
        var hasUsers = await db.Users.AnyAsync(u => u.ProjectId == projectId);
        // 有依赖数据时拒绝删除（40901），避免误删生产配置（设计 9.4 / 18.5）。
        if (hasConnections || hasRelation || hasUsers)
            throw new BusinessException(ErrorCodes.HasDependents, Messages.ProjectDeleteBlocked);

        // 先关会话再删数据，防止数据面继续引用已删除的项目配置（设计 9.4）。
        await runtime.TerminateProjectAsync(projectId, 2013, "Lost connection to MySQL server during query");

        await gate.WriteAsync(async () =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            // 严格按设计 5.4 的依赖顺序手工清理，不使用静默级联（设计 5.4）。
            await db.RoutingWeights.Where(w => w.ProjectId == projectId).ExecuteDeleteAsync();
            await db.FailoverCandidates.Where(c => c.ProjectId == projectId).ExecuteDeleteAsync();
            await db.RoutingRules.Where(r => r.ProjectId == projectId).ExecuteDeleteAsync();
            await db.RoutingConfigs.Where(c => c.ProjectId == projectId).ExecuteDeleteAsync();
            await db.FailoverConfigs.Where(c => c.ProjectId == projectId).ExecuteDeleteAsync();
            await db.ReplicationLinks.Where(l =>
                    db.ReplicationRelations.Any(r => r.Id == l.RelationId && r.ProjectId == projectId))
                .ExecuteDeleteAsync();
            await db.ReplicationRelations.Where(r => r.ProjectId == projectId).ExecuteDeleteAsync();
            await db.Users.Where(u => u.ProjectId == projectId).ExecuteDeleteAsync();
            await db.Connections.Where(c => c.ProjectId == projectId).ExecuteDeleteAsync();
            await db.Projects.Where(p => p.Id == projectId).ExecuteDeleteAsync();
            await transaction.CommitAsync();
        });

        configProvider.Invalidate(projectId);
        return ApiResults.Ok(null, "项目已删除");
    }
}
