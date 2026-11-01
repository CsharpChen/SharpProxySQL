using SharpProxySQL.Api.Contracts;
using SharpProxySQL.Api.Infrastructure;
using SharpProxySQL.Api.Services;
using SharpProxySQL.Core.Contracts;
using SharpProxySQL.Core.Runtime;

namespace SharpProxySQL.Api.Endpoints;

/// <summary>故障转移配置、手动提升与任务进度查询（设计 14）。</summary>
public static class FailoverEndpoints
{
    public static void MapFailoverEndpoints(this IEndpointRouteBuilder app)
    {
        // 提升为异步任务：接口只返回 jobId，前端轮询 jobs/{jobId}（设计 14.2）。
        var group = app.MapGroup("/api/projects/{projectId:int}/failover").RequireAuthorization();
        group.MapGet("/config", GetConfigAsync);
        group.MapPut("/config", SaveConfigAsync);
        group.MapPost("/promote", PromoteAsync);
        group.MapGet("/jobs/{jobId}", GetJob);
    }

    private static async Task<IResult> GetConfigAsync(
        int projectId,
        FailoverService failover,
        CancellationToken cancellationToken)
    {
        var config = await failover.GetConfigAsync(projectId, cancellationToken);
        return ApiResults.Ok(config);
    }

    private static async Task<IResult> SaveConfigAsync(
        int projectId,
        FailoverConfigRequest request,
        FailoverService failover,
        CancellationToken cancellationToken)
    {
        var (config, warning) = await failover.SaveConfigAsync(projectId, request, cancellationToken);
        // 自动模式无候选等风险不阻断保存，但必须以 warning 提醒（设计 14.1）。
        config.Warning = warning;
        return ApiResults.Ok(config, "故障转移配置已保存");
    }

    private static async Task<IResult> PromoteAsync(
        int projectId,
        PromoteRequest request,
        FailoverService failover,
        CancellationToken cancellationToken)
    {
        // 手动提升是高危操作：连接名由用户手输，服务内精确匹配并为项目加锁（设计 14.2 / 18.5）。
        var jobId = await failover.StartPromoteAsync(projectId, request.ConnectionName, "manual", cancellationToken);
        return ApiResults.Ok(new { jobId }, "故障转移任务已提交");
    }

    private static IResult GetJob(int projectId, string jobId, FailoverService failover)
    {
        var job = failover.GetJob(jobId);
        // 任务仅存内存且保留 30 分钟，过期或跨项目访问统一返回 40400（设计 14.2）。
        if (job is null || job.ProjectId != projectId)
            throw new BusinessException(ErrorCodes.NotFound, "任务不存在");

        List<object> steps;
        bool done;
        bool success;
        string message;
        string? report;
        // 后台任务并发写步骤，读取时在同一把锁内取快照，避免返回撕裂状态（设计 14.2）。
        lock (job.Sync)
        {
            steps = job.Steps.Select(step => (object)new { title = step.Title, status = step.Status }).ToList();
            done = job.Done;
            success = job.Success;
            message = job.Message;
            report = job.Report;
        }

        return ApiResults.Ok(new { jobId = job.JobId, steps, done, success, message, report });
    }
}
