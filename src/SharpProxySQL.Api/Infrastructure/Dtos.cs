using SharpProxySQL.Core.Entities;
using SharpProxySQL.Core.Runtime;
using SharpProxySQL.Core.Security;
using SharpProxySQL.Data;
using SharpProxySQL.MySql;

namespace SharpProxySQL.Api.Infrastructure;

/// <summary>项目列表摘要：主库地址、从库数量及复制/路由/转移配置状态（设计 9.2）。</summary>
public sealed class ProjectSummaryDto
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string Note { get; set; } = "";
    public bool Enabled { get; set; }
    public bool ProxyEnabled { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }
    public string MasterAddress { get; set; } = "";
    public int SlaveCount { get; set; }
    public int MasterCount { get; set; }
    /// <summary>none/pending/ok/error 汇总值，供列表页展示（设计 9.2）。</summary>
    public string ReplicationStatus { get; set; } = "none";
    public string GtidMode { get; set; } = "";
    public bool RoutingConfigured { get; set; }
    public bool FailoverConfigured { get; set; }
}

/// <summary>连接 DTO：连接串只回传掩码值，密码仅以 HasPassword 表示（设计 10.2 / 10.3）。</summary>
public sealed class ConnectionDto
{
    public int Id { get; set; }
    public int ProjectId { get; set; }
    public string Name { get; set; } = "";
    public string Role { get; set; } = "";
    public string Server { get; set; } = "";
    public int Port { get; set; }
    public string Database { get; set; } = "";
    public string Uid { get; set; } = "";
    public string Charset { get; set; } = "utf8mb4";
    /// <summary>密码已替换为 ****** 的连接串，供前端回显编辑（设计 10.3）。</summary>
    public string ConnectionString { get; set; } = "";
    /// <summary>仅表示服务端已保存密码，不回传明文（设计 12.7）。</summary>
    public bool HasPassword { get; set; }
    public int? ServerId { get; set; }
    /// <summary>由最近一次测试结果推导：unknown / connected / error（设计 10.4）。</summary>
    public string Status { get; set; } = "unknown";
    public string ServerVersion { get; set; } = "";
    /// <summary>目标 MySQL 所在平台（Windows/Linux/macOS），来自 @@version_compile_os。</summary>
    public string Platform { get; set; } = "";
    public int? LatencyMs { get; set; }
    public DateTimeOffset? LastTestedAt { get; set; }
    public bool Enabled { get; set; }
    /// <summary>故障转移降级后等待自动回归（设计 14.9）；期间不可手动启用。</summary>
    public bool PendingRejoin { get; set; }
    /// <summary>自动回归进度或阻塞原因，仅用于展示。</summary>
    public string? RejoinMessage { get; set; }
    /// <summary>已回归并等待自动切回（设计 14.10）。</summary>
    public bool FailbackPending { get; set; }
    public string? Note { get; set; }
    /// <summary>从库读权重，主库不使用该值（设计 11.6）。</summary>
    public int Weight { get; set; } = 100;
    public int MaxConnections { get; set; } = 100;
}

/// <summary>代理接入账号 DTO，不含密码哈希（设计 11.1）。</summary>
public sealed class ProxyUserDto
{
    public int Id { get; set; }
    public int ProjectId { get; set; }
    public string Username { get; set; } = "";
    public string? Note { get; set; }
    /// <summary>允许的来源 IP；空表示不限制，支持 % 通配（设计 8.4）。</summary>
    public List<string> AllowedIps { get; set; } = new();
    public bool Enabled { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }
}

/// <summary>控制台管理员 DTO，不含密码哈希（设计 7.3）。</summary>
public sealed class AdminUserDto
{
    public int Id { get; set; }
    public string Username { get; set; } = "";
    public bool Enabled { get; set; }
    public DateTimeOffset? LastLoginAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }
}

/// <summary>读写分离规则 DTO；内置规则的 Key 对应 BuiltinKey（设计 11.3）。</summary>
public sealed class RuleDto
{
    public int? Id { get; set; }
    public int ProjectId { get; set; }
    /// <summary>内置规则标识；自定义规则为 null。</summary>
    public string? Key { get; set; }
    public string Name { get; set; } = "";
    public string MatchType { get; set; } = "prefix";
    public string Pattern { get; set; } = "";
    public string Target { get; set; } = "slave";
    public string SqlMode { get; set; } = "read";
    public string? Description { get; set; }
    public bool Builtin { get; set; }
    public bool Enabled { get; set; }
}

/// <summary>内置规则定义，只读展示用，不落库（设计 11.3）。</summary>
public sealed class BuiltinRuleDto
{
    public string Key { get; set; } = "";
    public string Name { get; set; } = "";
    public string MatchType { get; set; } = "prefix";
    public string Pattern { get; set; } = "";
    public string Target { get; set; } = "slave";
    public string SqlMode { get; set; } = "read";
    public string? Description { get; set; }
    public bool Builtin => true;
}

/// <summary>从库读权重项（设计 11.6）。</summary>
public sealed class WeightDto
{
    public int ConnectionId { get; set; }
    public string Name { get; set; } = "";
    public int Weight { get; set; } = 100;
}

/// <summary>读写分离配置；Weights 为全量语义，未列出的从库权重会被删除（设计 11.2）。</summary>
public sealed class RoutingConfigDto
{
    public bool Configured { get; set; }
    public string Strategy { get; set; } = "roundRobin";
    public bool RemoveFailedSlave { get; set; } = true;
    public int ProbeIntervalSec { get; set; } = 10;
    public bool TransactionForceMaster { get; set; } = true;
    public bool ForUpdateForceMaster { get; set; } = true;
    public List<WeightDto> Weights { get; set; } = new();
}

/// <summary>故障转移候选从库；Priority 从 1 开始，越小越优先（设计 14.1）。</summary>
public sealed class FailoverCandidateDto
{
    public int ConnectionId { get; set; }
    public int Priority { get; set; }
    public string Name { get; set; } = "";
    public string Address { get; set; } = "";
}

/// <summary>故障转移配置；Configured=false 表示尚未保存过配置（设计 14.1）。</summary>
public sealed class FailoverConfigDto
{
    public bool Configured { get; set; }
    public string Mode { get; set; } = "manual";
    public int CheckIntervalSec { get; set; } = 10;
    public int FailureThreshold { get; set; } = 2;
    public bool MasterHealthEnabled { get; set; }
    public int MasterHealthIntervalSec { get; set; } = 3;
    public bool AutoSwitchWriteRoute { get; set; } = true;
    /// <summary>FILE 模式允许的最大延迟秒数；0 表示必须完全追平（设计 14.3）。</summary>
    public int PromoteMaxLagSec { get; set; }
    /// <summary>追平等待上限，超时即取消提升（设计 14.3）。</summary>
    public int PromoteCatchUpTimeoutSec { get; set; } = 10;
    /// <summary>自动转移冷却窗口，避免同一故障反复触发（设计 14.7）。</summary>
    public int AutoFailoverCooldownSec { get; set; } = 60;
    /// <summary>旧主库回归追平后是否自动切回（设计 14.10）。</summary>
    public bool AutoFailback { get; set; } = true;
    /// <summary>切回前的稳定窗口秒数（设计 14.10）。</summary>
    public int FailbackDelaySec { get; set; } = 120;
    public List<FailoverCandidateDto> Candidates { get; set; } = new();
    /// <summary>保存时的配置风险提示，不阻断保存（设计 14.1）。</summary>
    public string? Warning { get; set; }
}

/// <summary>主库健康快照：SELECT 可用且可写才算健康（设计 13.6）。</summary>
public sealed class ReplicationHealthDto
{
    public bool SelectOk { get; set; }
    public bool ReadOnlyOff { get; set; }
    public bool Writable { get; set; }
    public string CheckedAt { get; set; } = "";
}

/// <summary>复制监控中的主库视图，含坐标与健康检查结果（设计 13.1）。</summary>
public sealed class ReplicationMasterDto
{
    public int? ConnectionId { get; set; }
    public string Name { get; set; } = "—";
    public string Address { get; set; } = "—";
    public string? BinlogFile { get; set; }
    public long? BinlogPosition { get; set; }
    public string? GtidExecuted { get; set; }
    public bool HealthEnabled { get; set; }
    public ReplicationHealthDto? Health { get; set; }
    /// <summary>selectOk 且可写；未启用健康检查时为 null（设计 13.1）。</summary>
    public bool? Healthy { get; set; }
}

/// <summary>项目复制监控聚合：主库 + 各从库实时状态 + 汇总判定（设计 13.1）。</summary>
public sealed class ReplicationStatusDto
{
    public string Mode { get; set; } = "OFF";
    public int Threshold { get; set; }
    public bool MasterHealthEnabled { get; set; }
    public ReplicationMasterDto Master { get; set; } = new();
    public List<SlaveStatusResult> Slaves { get; set; } = new();
    public DateTimeOffset UpdatedAt { get; set; }
    /// <summary>ok/pending/error 汇总；关系未建立时由调用方返回 none。</summary>
    public string Status { get; set; } = "ok";
}

/// <summary>项目统一复制账号视图；只暴露账号与是否已保存密码，绝不返回密文或明文（设计 12.3）。</summary>
public sealed class ReplicationAccountDto
{
    public int? MasterConnectionId { get; set; }
    public string MasterName { get; set; } = "—";
    public string MasterAddress { get; set; } = "—";
    public string User { get; set; } = "repl";
    public string Host { get; set; } = "%";
    /// <summary>是否已保存加密密码（自动回归与“留空复用”依赖该标记）。</summary>
    public bool HasPassword { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }
}

/// <summary>
/// 复制账号接入/新建结果：只有登录验证通过（必要时先补授权再复验）才 Saved=true，密码以密文落库（设计 12.3 / 12.7）。
/// </summary>
public sealed class ReplicationAccountSaveDto
{
    public bool Ok { get; set; }
    /// <summary>是否已加密保存到项目统一复制凭据；验证失败时为 false。</summary>
    public bool Saved { get; set; }
    public string User { get; set; } = "";
    /// <summary>MySQL 实际命中的账号 Host，用于诊断 localhost/% 覆盖问题。</summary>
    public string MatchedHost { get; set; } = "";
    /// <summary>本次补授权时缺口的权限（已有账号接入场景）。</summary>
    public List<string> GrantedPrivileges { get; set; } = new();
    public string Error { get; set; } = "";
}

/// <summary>复制凭据单点验证结果；MatchedHost 为 MySQL 实际命中的账号 Host（设计 12.3）。</summary>
public sealed class ReplicationCredentialTestDto
{
    public bool Ok { get; set; }
    public string User { get; set; } = "";
    public string MatchedHost { get; set; } = "";
    public string Error { get; set; } = "";
    /// <summary>来源：saved（已保存密文）/ input（本次输入）。</summary>
    public string Source { get; set; } = "saved";
    /// <summary>该账号是否具备 REPLICATION SLAVE + REPLICATION CLIENT；null 表示未判定。</summary>
    public bool? CanReplicate { get; set; }
    /// <summary>缺少的复制权限，供账号管理页提示并可一键补齐。</summary>
    public List<string> MissingPrivileges { get; set; } = new();
}

/// <summary>复制凭据在某节点上的验证结果，用于确认统一账号在全部可提升节点可用（设计 12.3 / 14.9）。</summary>
public sealed class ReplicationCredentialNodeDto
{
    public int ConnectionId { get; set; }
    public string Name { get; set; } = "";
    public string Address { get; set; } = "";
    public string Role { get; set; } = "slave";
    public bool Enabled { get; set; }
    public bool PendingRejoin { get; set; }
    public bool Ok { get; set; }
    public string MatchedHost { get; set; } = "";
    public string Error { get; set; } = "";
    /// <summary>该节点上账号的复制权限是否齐备；null 表示未判定。</summary>
    public bool? CanReplicate { get; set; }
    /// <summary>该节点上缺少的复制权限。</summary>
    public List<string> MissingPrivileges { get; set; } = new();
}

/// <summary>SQL 审计列表项；SQL 与错误信息均已脱敏（设计 15.6 / 15.7）。</summary>
public sealed class SqlLogDto
{
    public long Id { get; set; }
    public DateTimeOffset Time { get; set; }
    public string User { get; set; } = "";
    public string? SourceIp { get; set; }
    public string Sql { get; set; } = "";
    public string Type { get; set; } = "read";
    public string? Target { get; set; }
    public int DurationMs { get; set; }
    public bool Success { get; set; }
    public string? Error { get; set; }
    /// <summary>耗时达到慢查询阈值时为 true（设计 15.6）。</summary>
    public bool Slow { get; set; }
}

/// <summary>实体到 DTO 的统一映射，避免各端点重复拼装并防止密码泄露（设计 10.2）。</summary>
internal static class DtoFactory
{
    /// <summary>仅按最近一次测试结果判定展示状态，不触发实时探测。</summary>
    public static string ConnectionStatus(Connection connection) =>
        connection.LastTestedAt is null ? "unknown"
        : connection.LastLatencyMs is not null ? "connected"
        : "error";

    public static ConnectionDto Connection(Connection connection, ParsedConnectionString parsed, int weight) => new()
    {
        Id = connection.Id,
        ProjectId = connection.ProjectId,
        Name = connection.Name,
        Role = connection.Role,
        Server = connection.Server,
        Port = connection.Port,
        Database = connection.Database,
        Uid = connection.Uid,
        Charset = connection.Charset,
        ConnectionString = ConnectionStringParser.MaskedString(parsed),
        HasPassword = !string.IsNullOrEmpty(parsed.Password),
        ServerId = connection.ServerId,
        Status = ConnectionStatus(connection),
        ServerVersion = connection.ServerVersion ?? "",
        Platform = connection.ServerPlatform ?? "",
        LatencyMs = connection.LastLatencyMs,
        LastTestedAt = connection.LastTestedAt,
        Enabled = connection.Enabled,
        PendingRejoin = connection.PendingRejoin,
        RejoinMessage = connection.RejoinMessage,
        FailbackPending = connection.FailbackPending,
        Note = connection.Note,
        Weight = weight,
        MaxConnections = connection.MaxConnections
    };

    public static ProxyUserDto User(ProxyUser user) => new()
    {
        Id = user.Id,
        ProjectId = user.ProjectId,
        Username = user.Username,
        Note = user.Note,
        AllowedIps = user.AllowedIps.ToList(),
        Enabled = user.Enabled,
        CreatedAt = user.CreatedAt,
        UpdatedAt = user.UpdatedAt
    };

    public static AdminUserDto Admin(AdminUser admin) => new()
    {
        Id = admin.Id,
        Username = admin.Username,
        Enabled = admin.Enabled,
        LastLoginAt = admin.LastLoginAt,
        CreatedAt = admin.CreatedAt,
        UpdatedAt = admin.UpdatedAt
    };

    public static RuleDto Rule(RoutingRule rule) => new()
    {
        Id = rule.Id,
        ProjectId = rule.ProjectId,
        Key = rule.BuiltinKey,
        Name = rule.Name,
        MatchType = rule.MatchType,
        Pattern = rule.Pattern,
        Target = rule.Target,
        SqlMode = rule.SqlMode,
        Description = rule.Description,
        Builtin = rule.Builtin,
        Enabled = rule.Enabled
    };

    public static RuleDto BuiltinRule(int projectId, BuiltinRoutingRules.Definition definition, bool enabled) => new()
    {
        Id = null,
        ProjectId = projectId,
        Key = definition.Key,
        Name = definition.Name,
        MatchType = definition.MatchType,
        Pattern = definition.Pattern,
        Target = definition.Target,
        SqlMode = definition.SqlMode,
        Description = definition.Description,
        Builtin = true,
        Enabled = enabled
    };

    public static BuiltinRuleDto BuiltinDefinition(BuiltinRoutingRules.Definition definition) => new()
    {
        Key = definition.Key,
        Name = definition.Name,
        MatchType = definition.MatchType,
        Pattern = definition.Pattern,
        Target = definition.Target,
        SqlMode = definition.SqlMode,
        Description = definition.Description
    };

    public static ReplicationHealthDto Health(MasterHealthResult result, string checkedAt) => new()
    {
        SelectOk = result.SelectOk,
        ReadOnlyOff = result.ReadOnlyOff,
        Writable = result.Writable,
        CheckedAt = checkedAt
    };

    public static ReplicationHealthDto Health(MasterHealthSnapshot snapshot) => new()
    {
        SelectOk = snapshot.SelectOk,
        ReadOnlyOff = snapshot.ReadOnlyOff,
        Writable = snapshot.Writable,
        CheckedAt = snapshot.CheckedAt.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ")
    };

    public static List<string> NormalizeAllowedIps(IEnumerable<string>? values)
    {
        if (values is null) return new List<string>();
        return values
            .Select(value => (value ?? "").Trim())
            .Where(value => value.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }
}
