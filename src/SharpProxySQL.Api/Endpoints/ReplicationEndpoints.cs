using Microsoft.EntityFrameworkCore;
using SharpProxySQL.Api.Contracts;
using SharpProxySQL.Api.Infrastructure;
using SharpProxySQL.Api.Services;
using SharpProxySQL.Core.Contracts;
using SharpProxySQL.Data;

namespace SharpProxySQL.Api.Endpoints;

/// <summary>主从复制向导、复制监控与延迟阈值操作（设计 12 / 13）。</summary>
public static class ReplicationEndpoints
{
    public static void MapReplicationEndpoints(this IEndpointRouteBuilder app)
    {
        // wizard/* 对应设计 12 的分步向导；status/threshold 与连接级运维对应设计 13。
        var group = app.MapGroup("/api/projects/{projectId:int}/replication").RequireAuthorization();

        group.MapPost("/wizard/check-master", CheckMasterAsync);
        group.MapGet("/wizard/ini-snippet", IniSnippet);
        group.MapPost("/wizard/check-account", CheckAccountAsync);
        group.MapPost("/wizard/create-account", CreateAccountAsync);
        // 项目统一复制账号：查看、存在性探测、接入已有账号、创建、单点验证、全节点验证（设计 12.3）。
        group.MapGet("/account", GetAccountAsync);
        group.MapPost("/account/check", CheckAccountAsync);
        group.MapPost("/account/attach", AttachAccountAsync);
        group.MapPost("/account/create", CreateAccountAsync);
        group.MapPost("/account/test", TestAccountAsync);
        group.MapPost("/account/verify-nodes", VerifyNodesAsync);
        group.MapGet("/wizard/master-status", MasterStatusAsync);
        group.MapPost("/wizard/configure-slave", ConfigureSlaveAsync);
        group.MapGet("/wizard/slave-status", WizardSlaveStatusAsync);
        group.MapPost("/wizard/complete", CompleteAsync);

        group.MapGet("/status", StatusAsync);
        group.MapPut("/threshold", ThresholdAsync);
        group.MapPost("/{connectionId:int}/check", CheckAsync);
        group.MapPost("/{connectionId:int}/restart", RestartAsync);
        group.MapPost("/{connectionId:int}/skip-error", SkipErrorAsync);
    }

    private static async Task<IResult> CheckMasterAsync(
        int projectId,
        CheckMasterRequest request,
        ReplicationService replication,
        CancellationToken cancellationToken)
    {
        if (request.ConnectionId is not { } connectionId)
            throw new BusinessException(ErrorCodes.Validation, "请选择当前项目的主库连接");
        // 体检必须显式指定本项目主库，服务端还会复核连接归属与角色（设计 12.2）。
        var result = await replication.CheckMasterAsync(projectId, connectionId, cancellationToken);
        return ApiResults.Ok(result);
    }

    private static IResult IniSnippet(string? role, bool? gtid, string? platform)
    {
        // gtid 缺省按推荐配置（开启 GTID）生成；FILE 模式前端传 gtid=false 以匹配现状。
        // platform 来自连接测试回写的 @@version_compile_os 归一化值，决定文件名/重启提示（设计 12.2）。
        var (normalized, fileName, content) = ReplicationService.IniSnippet(role, gtid ?? true, platform);
        return ApiResults.Ok(new { role = normalized, fileName, content });
    }

    private static async Task<IResult> CreateAccountAsync(
        int projectId,
        CreateReplicationAccountRequest request,
        ReplicationService replication,
        IDbContextFactory<AppDbContext> dbFactory,
        CancellationToken cancellationToken)
    {
        if (request.ConnectionId is not { } connectionId)
            throw new BusinessException(ErrorCodes.Validation, "请选择当前项目的主库连接");
        await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken))
        {
            // 危险操作兜底：创建复制账号前再次确认项目存在且连接确为本项目主库（设计 18.5）。
            await ProjectGuard.RequireAsync(db, projectId, cancellationToken);
            var connection = await db.Connections.AsNoTracking()
                .FirstOrDefaultAsync(c => c.Id == connectionId && c.ProjectId == projectId, cancellationToken);
            if (connection is null || connection.Role != "master")
                throw new BusinessException(ErrorCodes.Validation, "请选择当前项目的主库连接");
        }

        if (string.IsNullOrWhiteSpace(request.User))
            throw new BusinessException(ErrorCodes.Validation, "请填写复制账号");
        if (!EndpointHelpers.IsValidProxyUsername(request.User.Trim()))
            throw new BusinessException(ErrorCodes.Validation,
                "复制账号需为 1-32 位字母、数字、点、下划线或短横线");
        // 账号已存在且仅补授权时密码可留空，只有新建/重置才强制要求（设计 12.3）。
        if (!string.IsNullOrEmpty(request.Password))
            EndpointHelpers.ValidatePassword(request.Password, "请填写复制账号密码");

        var host = string.IsNullOrWhiteSpace(request.Host) ? "%" : request.Host.Trim();
        if (!EndpointHelpers.IsValidReplicationHost(host))
            throw new BusinessException(ErrorCodes.Validation, "复制账号主机格式不正确");

        // 复制账号密码只存在于请求与执行栈，不落库、不写日志、不回显（设计 12.7）。
        var result = await replication.CreateAccountAsync(request, cancellationToken);
        return ApiResults.Ok(result);
    }

    private static async Task<IResult> AttachAccountAsync(
        int projectId,
        CreateReplicationAccountRequest request,
        ReplicationService replication,
        IDbContextFactory<AppDbContext> dbFactory,
        CancellationToken cancellationToken)
    {
        if (request.ConnectionId is not { } connectionId)
            throw new BusinessException(ErrorCodes.Validation, "请选择当前项目的主库连接");
        await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken))
        {
            // 接入已有账号会执行 GRANT，属于写操作，同样复核项目与主库归属（设计 18.5）。
            await ProjectGuard.RequireAsync(db, projectId, cancellationToken);
            var connection = await db.Connections.AsNoTracking()
                .FirstOrDefaultAsync(c => c.Id == connectionId && c.ProjectId == projectId, cancellationToken);
            if (connection is null || connection.Role != "master")
                throw new BusinessException(ErrorCodes.Validation, "请选择当前项目的主库连接");
        }

        if (string.IsNullOrWhiteSpace(request.User))
            throw new BusinessException(ErrorCodes.Validation, "请填写复制账号");
        if (!EndpointHelpers.IsValidProxyUsername(request.User.Trim()))
            throw new BusinessException(ErrorCodes.Validation,
                "复制账号需为 1-32 位字母、数字、点、下划线或短横线");
        // 接入已有账号必须提供密码：先登录验证，缺权限时再用主库管理凭据补授权（设计 12.3）。
        EndpointHelpers.ValidatePassword(request.Password ?? "", "请填写复制账号密码");
        var host = string.IsNullOrWhiteSpace(request.Host) ? "%" : request.Host.Trim();
        if (!EndpointHelpers.IsValidReplicationHost(host))
            throw new BusinessException(ErrorCodes.Validation, "复制账号主机格式不正确");

        var result = await replication.AttachAccountAsync(projectId, request, cancellationToken);
        return ApiResults.Ok(result);
    }

    private static async Task<IResult> CheckAccountAsync(
        int projectId,
        CheckReplicationAccountRequest request,
        ReplicationService replication,
        CancellationToken cancellationToken)
    {
        if (request.ConnectionId is not { } connectionId)
            throw new BusinessException(ErrorCodes.Validation, "请选择当前项目的主库连接");
        // 只读探测，不执行任何 SQL 变更；连接归属/角色由服务层复核（设计 12.3）。
        var result = await replication.CheckAccountAsync(projectId, request, cancellationToken);
        return ApiResults.Ok(result);
    }

    private static async Task<IResult> GetAccountAsync(
        int projectId,
        ReplicationService replication,
        CancellationToken cancellationToken)
    {
        var result = await replication.GetAccountAsync(projectId, cancellationToken);
        return ApiResults.Ok(result);
    }

    private static async Task<IResult> TestAccountAsync(
        int projectId,
        TestReplicationAccountRequest request,
        ReplicationService replication,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrEmpty(request.Password))
            EndpointHelpers.ValidatePassword(request.Password, "复制账号密码格式不正确");
        if (!string.IsNullOrWhiteSpace(request.User) && !EndpointHelpers.IsValidProxyUsername(request.User.Trim()))
            throw new BusinessException(ErrorCodes.Validation,
                "复制账号需为 1-32 位字母、数字、点、下划线或短横线");
        var result = await replication.TestAccountAsync(projectId, request, cancellationToken);
        return ApiResults.Ok(result);
    }

    private static async Task<IResult> VerifyNodesAsync(
        int projectId,
        ReplicationService replication,
        CancellationToken cancellationToken)
    {
        var result = await replication.VerifyAccountNodesAsync(projectId, cancellationToken);
        return ApiResults.Ok(result);
    }

    private static async Task<IResult> MasterStatusAsync(
        int projectId,
        int? connectionId,
        ReplicationService replication,
        CancellationToken cancellationToken)
    {
        if (connectionId is not { } id)
            throw new BusinessException(ErrorCodes.Validation, "请选择当前项目的主库连接");
        var result = await replication.GetMasterStatusAsync(projectId, id, cancellationToken);
        return ApiResults.Ok(result);
    }

    private static async Task<IResult> ConfigureSlaveAsync(
        int projectId,
        ConfigureSlaveRequest request,
        ReplicationService replication,
        CancellationToken cancellationToken)
    {
        // 危险操作：坐标合法性、server_id 冲突与追平判据均由服务内校验（设计 12.5 / 18.5）。
        var result = await replication.ConfigureSlaveAsync(projectId, request, cancellationToken);
        return ApiResults.Ok(result);
    }

    private static async Task<IResult> WizardSlaveStatusAsync(
        int projectId,
        int? connectionId,
        ReplicationService replication,
        CancellationToken cancellationToken)
    {
        if (connectionId is not { } id)
            throw new BusinessException(ErrorCodes.Validation, "请选择从库连接");
        var result = await replication.WizardSlaveStatusAsync(projectId, id, cancellationToken);
        return ApiResults.Ok(result);
    }

    private static async Task<IResult> CompleteAsync(
        int projectId,
        CompleteWizardRequest? request,
        ReplicationService replication,
        CancellationToken cancellationToken)
    {
        // 向导完成只落“关系已建立”，真实健康状态仍由监控任务按 13.1 规则刷新。
        var (status, message) = await replication.CompleteAsync(projectId, request?.Message, cancellationToken);
        return ApiResults.Ok(new { status, message });
    }

    private static async Task<IResult> StatusAsync(
        int projectId,
        ReplicationService replication,
        CancellationToken cancellationToken)
    {
        var status = await replication.GetStatusAsync(projectId, cancellationToken);
        return status is null
            ? ApiResults.Ok(null, Messages.NoReplicationRelation)
            : ApiResults.Ok(status);
    }

    private static async Task<IResult> ThresholdAsync(
        int projectId,
        ThresholdRequest request,
        ReplicationService replication,
        CancellationToken cancellationToken)
    {
        // 阈值单位秒、范围 0-86400；无复制关系时服务返回 42200（设计 13.2）。
        var threshold = await replication.UpdateThresholdAsync(projectId, request.Threshold, cancellationToken);
        return ApiResults.Ok(new { threshold }, "告警阈值已更新");
    }

    private static async Task<IResult> CheckAsync(
        int projectId,
        int connectionId,
        ReplicationService replication,
        CancellationToken cancellationToken)
    {
        // 单从库检查强制实时，跳过项目级 2 秒 TTL 缓存（设计 13.3）。
        var status = await replication.CheckSlaveAsync(projectId, connectionId, cancellationToken);
        return ApiResults.Ok(status);
    }

    private static async Task<IResult> RestartAsync(
        int projectId,
        int connectionId,
        ReplicationService replication,
        IDbContextFactory<AppDbContext> dbFactory,
        CancellationToken cancellationToken)
    {
        await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken))
        {
            var connection = await db.Connections.AsNoTracking()
                .FirstOrDefaultAsync(c => c.Id == connectionId && c.ProjectId == projectId, cancellationToken);
            // 只允许从库重启复制线程；主库没有可重启的复制链路（设计 13.4）。
            if (connection is not null && connection.Role == "master")
                throw new BusinessException(ErrorCodes.RuleViolation, "主库不支持重启复制线程");
        }

        await replication.RestartAsync(projectId, connectionId, cancellationToken);
        return ApiResults.Ok(new { ok = true, message = "复制线程已重启（STOP SLAVE; START SLAVE;）" });
    }

    private static async Task<IResult> SkipErrorAsync(
        int projectId,
        int connectionId,
        ReplicationService replication,
        CancellationToken cancellationToken)
    {
        // 跳过中继错误会牺牲一致性，仅作临时绕过；GTID 模式下服务直接拒绝（设计 13.5）。
        await replication.SkipErrorAsync(projectId, connectionId, cancellationToken);
        return ApiResults.Ok(new { ok = true, message = "已跳过 1 个中继错误（会跳过快照一致性，仅临时绕过）" });
    }
}
