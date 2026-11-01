using System.Collections.Concurrent;

namespace SharpProxySQL.Core.Runtime;

/// <summary>故障转移步骤状态字符串，与任务接口返回值一致（设计 14.2）。</summary>
public static class FailoverStepStatus
{
    public const string Pending = "pending";
    public const string Running = "running";
    public const string Success = "success";
    public const string Failed = "failed";
}

/// <summary>单个转移步骤：标题固定，状态随任务推进更新。</summary>
public sealed class FailoverStep
{
    public string Title { get; init; } = "";
    public string Status { get; set; } = FailoverStepStatus.Pending;
}

/// <summary>一次故障转移任务的内存快照，异步执行、前端按 jobId 轮询。</summary>
public sealed class FailoverJob
{
    public string JobId { get; init; } = "";
    public int ProjectId { get; init; }
    /// <summary>触发来源：manual（手动提升）/ auto（自动转移）。</summary>
    public string Source { get; init; } = "manual";
    public string TargetConnectionName { get; init; } = "";
    public DateTimeOffset CreatedAt { get; init; }
    public List<FailoverStep> Steps { get; init; } = new();
    public bool Done { get; set; }
    public bool Success { get; set; }
    public string Message { get; set; } = "切换进行中";
    public string? Report { get; set; }
    /// <summary>保护 Steps/Message/Report 的锁；后台任务与查询请求并发读写。</summary>
    public object Sync { get; } = new();
}

/// <summary>In-memory failover jobs, kept 30 minutes (design 14.2).</summary>
public sealed class FailoverJobStore
{
    private static readonly TimeSpan Retain = TimeSpan.FromMinutes(30);
    private readonly ConcurrentDictionary<string, FailoverJob> _jobs = new();

    /// <summary>固定五步流程，与设计 14.4 一一对应。</summary>
    public static readonly string[] StepTitles =
    {
        "停止旧主库写入", "校验从库追平", "提升为新主库", "代理写路由切换", "完成报告"
    };

    /// <summary>创建任务并注册；顺带清理过期任务，避免字典无限增长。</summary>
    public FailoverJob Create(int projectId, string targetConnectionName, string source)
    {
        Cleanup();
        var job = new FailoverJob
        {
            JobId = Guid.NewGuid().ToString("N"),
            ProjectId = projectId,
            Source = source,
            TargetConnectionName = targetConnectionName,
            CreatedAt = DateTimeOffset.UtcNow,
            Steps = StepTitles.Select(title => new FailoverStep { Title = title }).ToList()
        };
        _jobs[job.JobId] = job;
        return job;
    }

    /// <summary>读取任务；超过保留期视为不存在（接口返回 40400）。</summary>
    public FailoverJob? Get(string jobId)
    {
        if (!_jobs.TryGetValue(jobId, out var job)) return null;
        if (DateTimeOffset.UtcNow - job.CreatedAt > Retain) return null;
        return job;
    }

    /// <summary>取项目最近一个未过期任务，用于“已有任务进行中”的并发检查。</summary>
    public FailoverJob? ActiveForProject(int projectId) =>
        _jobs.Values.Where(j => j.ProjectId == projectId)
            .Where(j => DateTimeOffset.UtcNow - j.CreatedAt <= Retain)
            .OrderByDescending(j => j.CreatedAt)
            .FirstOrDefault();

    /// <summary>把 stepIndex 之前的步骤标为成功、当前步骤标为运行中（步骤顺序推进）。</summary>
    public void MarkRunning(FailoverJob job, int stepIndex, string? message = null)
    {
        lock (job.Sync)
        {
            for (var i = 0; i < job.Steps.Count; i++)
            {
                if (i < stepIndex) job.Steps[i].Status = FailoverStepStatus.Success;
                else if (i == stepIndex) job.Steps[i].Status = FailoverStepStatus.Running;
            }
            if (message is not null) job.Message = message;
        }
    }

    /// <summary>结束任务并落最终状态；失败时确保至少有一个步骤被标为 failed 便于前端定位。</summary>
    public void Complete(FailoverJob job, bool success, string message, string? report = null)
    {
        lock (job.Sync)
        {
            job.Done = true;
            job.Success = success;
            job.Message = message;
            job.Report = report;
            foreach (var step in job.Steps)
            {
                if (step.Status == FailoverStepStatus.Running)
                    step.Status = success ? FailoverStepStatus.Success : FailoverStepStatus.Failed;
                // 失败时末步若仍为 pending（中途异常终止），也标为失败，表示流程未走完。
                else if (!success && step.Status == FailoverStepStatus.Pending && step == job.Steps[^1])
                    step.Status = FailoverStepStatus.Failed;
            }
            if (!success)
            {
                var running = job.Steps.FirstOrDefault(s => s.Status == FailoverStepStatus.Failed);
                running ??= job.Steps[0];
                running.Status = FailoverStepStatus.Failed;
            }
        }
    }

    /// <summary>进程重启后没有执行者，遗留任务统一标记失败（设计 14.2）。</summary>
    public void FailRunningJobsOnStartup()
    {
        foreach (var job in _jobs.Values.Where(j => !j.Done))
            Complete(job, false, "服务重启，任务已中断");
    }

    private void Cleanup()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var (key, job) in _jobs)
        {
            if (now - job.CreatedAt > Retain) _jobs.TryRemove(key, out _);
        }
    }

    /// <summary>供后台定时任务调用的过期清理入口。</summary>
    public void CleanupExpired() => Cleanup();
}
