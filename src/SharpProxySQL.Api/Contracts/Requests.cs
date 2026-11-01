namespace SharpProxySQL.Api.Contracts;

/// <summary>控制台登录请求；用户名/密码仅用于当次校验，不落库（设计 7.1）。</summary>
public sealed class LoginRequest
{
    public string? Username { get; set; }
    public string? Password { get; set; }
}

/// <summary>新建管理员请求；密码仅以 bcrypt 哈希入库（设计 7.3）。</summary>
public sealed class AdminUserCreateRequest
{
    public string? Username { get; set; }
    public string? Password { get; set; }
    /// <summary>省略时默认启用。</summary>
    public bool? Enabled { get; set; }
}

/// <summary>更新管理员；Username 仅用于“不可修改”校验（设计 7.3）。</summary>
public sealed class AdminUserUpdateRequest
{
    public string? Username { get; set; }
    /// <summary>为 null 表示不修改密码。</summary>
    public string? Password { get; set; }
    public bool? Enabled { get; set; }
}

/// <summary>新建项目请求；Name 创建后不可修改（设计 9.3）。</summary>
public sealed class ProjectCreateRequest
{
    public string? Name { get; set; }
    public string? DisplayName { get; set; }
    public string? Note { get; set; }
    /// <summary>省略时默认启用。</summary>
    public bool? Enabled { get; set; }
}

/// <summary>编辑项目请求；Name 仅用于“不可修改”校验，实际只更新显示名与备注（设计 9.3）。</summary>
public sealed class ProjectUpdateRequest
{
    public string? Name { get; set; }
    public string? DisplayName { get; set; }
    public string? Note { get; set; }
}

/// <summary>通用启用/停用开关，项目与代理账号共用。</summary>
public sealed class StatusRequest
{
    public bool Enabled { get; set; }
}

/// <summary>新增/编辑数据库连接；编辑时前端回填的是打星连接串（设计 10.2 / 10.5）。</summary>
public sealed class ConnectionSaveRequest
{
    public string? Name { get; set; }
    public string? Role { get; set; }
    /// <summary>可含掩码密码；编辑时由 PasswordResolution 还原为已存明文（设计 10.5）。</summary>
    public string? ConnectionString { get; set; }
    public string? Note { get; set; }
    public bool? Enabled { get; set; }
    /// <summary>仅从库生效，范围 1-1000，省略时默认 100。</summary>
    public int? Weight { get; set; }
    public int? MaxConnections { get; set; }
}

/// <summary>测试未保存连接；成功后写入 10 分钟有效的内存测试票据（设计 10.4 / 10.5）。</summary>
public sealed class ConnectionTestRequest
{
    public string? ConnectionString { get; set; }
}

/// <summary>新建代理连接账号；明文密码在此传入，仅转成 native 认证串存储（设计 11.1）。</summary>
public sealed class UserCreateRequest
{
    public string? Username { get; set; }
    public string? Password { get; set; }
    public string? Note { get; set; }
    /// <summary>允许的客户端 IP，支持 % 通配；为 null 时默认 ["%"]（不限制）。</summary>
    public List<string>? AllowedIps { get; set; }
    public bool? Enabled { get; set; }
}

/// <summary>编辑代理账号；Password 为空表示不改密码，AllowedIps 为 null 表示不改（设计 11.1）。</summary>
public sealed class UserUpdateRequest
{
    public string? Username { get; set; }
    /// <summary>为 null 表示不修改密码。</summary>
    public string? Password { get; set; }
    public string? Note { get; set; }
    public List<string>? AllowedIps { get; set; }
    public bool? Enabled { get; set; }
}

/// <summary>重置代理账号密码（设计 11.1）。</summary>
public sealed class ResetPasswordRequest
{
    public string? Password { get; set; }
}

/// <summary>复制延迟告警阈值，单位秒，范围 0-86400（设计 13.2）。</summary>
public sealed class ThresholdRequest
{
    public int? Threshold { get; set; }
}

/// <summary>主库体检的目标连接；必须是当前项目的主库（设计 12.2）。</summary>
public sealed class CheckMasterRequest
{
    public int? ConnectionId { get; set; }
}

/// <summary>在指定主库上创建复制账号；ResetPassword 为真时覆盖同名账号密码（设计 12.3）。</summary>
public sealed class CreateReplicationAccountRequest
{
    public int? ConnectionId { get; set; }
    public string? User { get; set; }
    /// <summary>复制账号密码：仅用于本次创建/授权，并以 AES-GCM 密文落库供旧主库自动回归（设计 12.7 / 14.9）。</summary>
    public string? Password { get; set; }
    /// <summary>账号允许的来源主机，省略时默认 %。</summary>
    public string? Host { get; set; }
    /// <summary>为真时对已存在的账号执行 ALTER 重置密码，需谨慎（设计 12.3 / 12.8）。</summary>
    public bool? ResetPassword { get; set; }
}

/// <summary>Step 2 账号存在性探测；不需要密码，仅查询 mysql.user（设计 12.3）。</summary>
public sealed class CheckReplicationAccountRequest
{
    public int? ConnectionId { get; set; }
    public string? User { get; set; }
    /// <summary>账号允许的来源主机，省略时默认 %。</summary>
    public string? Host { get; set; }
}

/// <summary>验证项目统一复制账号；Password 省略时使用已加密保存的凭据（设计 12.3）。</summary>
public sealed class TestReplicationAccountRequest
{
    /// <summary>可选：指定主库连接（Step 2 尚未落库时使用）；为空时取项目当前主库。</summary>
    public int? ConnectionId { get; set; }
    /// <summary>可选：待验证账号；为空时取已保存的统一复制账号。</summary>
    public string? User { get; set; }
    /// <summary>可选：账号允许的来源主机，仅用于校验入参，实际命中 Host 由 MySQL 返回。</summary>
    public string? Host { get; set; }
    /// <summary>仅在本次验证中使用；为空表示验证已保存密码。</summary>
    public string? Password { get; set; }
}

/// <summary>配置从库复制；AutoPosition 为真按 GTID 自动定位，否则必须提供 File/Position（设计 12.5）。</summary>
public sealed class ConfigureSlaveRequest
{
    public int? SlaveConnectionId { get; set; }
    public string? MasterUser { get; set; }
    /// <summary>主库复制账号密码：执行栈内使用，并以 AES-GCM 密文落库供旧主库自动回归（设计 12.7 / 14.9）。</summary>
    public string? MasterPassword { get; set; }
    /// <summary>为真使用 MASTER_AUTO_POSITION，忽略 File/Position。</summary>
    public bool? AutoPosition { get; set; }
    /// <summary>FILE 模式下的 binlog 文件名，AutoPosition 为真时忽略。</summary>
    public string? File { get; set; }
    /// <summary>FILE 模式下的 binlog 位点，AutoPosition 为真时忽略。</summary>
    public long? Position { get; set; }
}

/// <summary>完成复制向导；Message 为可选备注，可携带向导过程摘要（设计 12.1）。</summary>
public sealed class CompleteWizardRequest
{
    public string? Message { get; set; }
}

/// <summary>故障转移配置；Candidates 为全量替换并按数组顺序重排优先级（设计 14.1）。</summary>
public sealed class FailoverConfigRequest
{
    public string? Mode { get; set; }
    public int? CheckIntervalSec { get; set; }
    public int? FailureThreshold { get; set; }
    public bool? MasterHealthEnabled { get; set; }
    public int? MasterHealthIntervalSec { get; set; }
    /// <summary>提升后是否自动把代理写路由切到新主库，默认 true（设计 14.5）。</summary>
    public bool? AutoSwitchWriteRoute { get; set; }
    /// <summary>FILE 模式允许的最大延迟秒数；0 表示必须完全追平（设计 14.3）。</summary>
    public int? PromoteMaxLagSec { get; set; }
    /// <summary>追平等待上限秒数，超时取消提升（设计 14.3）。</summary>
    public int? PromoteCatchUpTimeoutSec { get; set; }
    /// <summary>自动转移冷却窗口秒数，避免同一故障反复触发（设计 14.7）。</summary>
    public int? AutoFailoverCooldownSec { get; set; }
    /// <summary>旧主库回归追平后是否自动切回（设计 14.10）。</summary>
    public bool? AutoFailback { get; set; }
    /// <summary>切回前要求旧主库持续健康的稳定窗口秒数（设计 14.10）。</summary>
    public int? FailbackDelaySec { get; set; }
    public List<FailoverCandidateRequest>? Candidates { get; set; }
}

/// <summary>候选从库；Priority 由后端按提交顺序写为 1..N，传入值会被覆盖（设计 14.1）。</summary>
public sealed class FailoverCandidateRequest
{
    public int ConnectionId { get; set; }
    public int? Priority { get; set; }
}

/// <summary>手动提升请求；ConnectionName 需与候选从库名精确匹配（设计 14.2）。</summary>
public sealed class PromoteRequest
{
    public string? ConnectionName { get; set; }
}

/// <summary>读写分离配置；Weights 为全量语义，未列出的从库权重行会被删除（设计 11.2）。</summary>
public sealed class RoutingConfigRequest
{
    public string? Strategy { get; set; }
    public bool? RemoveFailedSlave { get; set; }
    public int? ProbeIntervalSec { get; set; }
    public bool? TransactionForceMaster { get; set; }
    public bool? ForUpdateForceMaster { get; set; }
    public List<RoutingWeightRequest>? Weights { get; set; }
}

/// <summary>从库权重项，权重范围 1-1000（设计 11.2）。</summary>
public sealed class RoutingWeightRequest
{
    public int ConnectionId { get; set; }
    public int Weight { get; set; }
}

/// <summary>SQL 路由规则；内置规则仅允许改 Enabled，其余字段只属于自定义规则（设计 11.3）。</summary>
public sealed class RoutingRuleRequest
{
    public string? Name { get; set; }
    public string? MatchType { get; set; }
    public string? Pattern { get; set; }
    public string? Target { get; set; }
    public string? SqlMode { get; set; }
    public string? Description { get; set; }
    public bool? Enabled { get; set; }
}

/// <summary>路由测试 SQL；只做决策预览，不会真正执行（设计 11.4）。</summary>
public sealed class RoutingTestRequest
{
    public string? Sql { get; set; }
}

/// <summary>全局设置更新；各段与字段为 null 时保持原值，Storage 仅支持 AutoBackup（设计 16.1）。</summary>
public sealed class SettingsUpdateRequest
{
    public ProxySettingsInput? Proxy { get; set; }
    public StorageSettingsInput? Storage { get; set; }
    public LoggingSettingsInput? Logging { get; set; }
}

/// <summary>代理监听设置；端口/最大连接数/超时的变更需重启代理生效（设计 16.1）。</summary>
public sealed class ProxySettingsInput
{
    public int? Port { get; set; }
    public int? MaxConnections { get; set; }
    public int? ConnectTimeoutSec { get; set; }
}

/// <summary>存储设置；SQLite 路径只读，PUT 忽略该字段（设计 16.1）。</summary>
public sealed class StorageSettingsInput
{
    public bool? AutoBackup { get; set; }
}

/// <summary>日志设置；Level 立即生效，AuditRetentionDays 在下一次清理任务生效（设计 16.1）。</summary>
public sealed class LoggingSettingsInput
{
    public string? Level { get; set; }
    public int? AuditRetentionDays { get; set; }
}
