namespace SharpProxySQL.Core.Contracts;

/// <summary>Audit record enqueued by the data plane; masked before it reaches the sink.</summary>
public sealed record SqlAuditRecord(
    int ProjectId,
    // 代理账号 Id；账号已删除或匿名时为 null。
    int? UserId,
    string Username,
    string SourceIp,
    // 代理侧会话 Id，便于与控制台连接列表对照。
    int? ConnectionId,
    // 实际目标角色：master / slave；未路由成功时为 null。
    string? TargetRole,
    string? TargetName,
    // read / write，与 SqlLogs.SqlType 取值范围一致。
    string SqlType,
    string SqlText,
    // 单行摘要，供列表展示，避免加载完整 SQL。
    string SqlSummary,
    int DurationMs,
    bool Success,
    int? ErrorCode,
    string? ErrorMessage);

/// <summary>数据面到审计落库的异步队列抽象，入队不得阻塞命令循环（设计 15.6）。</summary>
public interface ISqlAuditSink
{
    /// <summary>非阻塞入队；队列满时丢弃并计数。</summary>
    void Enqueue(SqlAuditRecord record);
    /// <summary>累计丢弃条数，用于告警与日志汇总。</summary>
    long DroppedCount { get; }
}
