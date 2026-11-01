namespace SharpProxySQL.Core.Entities;

/// <summary>项目：代理与读写分离配置的顶层作用域，删除时受依赖检查约束（设计 9.4）。</summary>
public class Project
{
    public int Id { get; set; }
    /// <summary>唯一名称，大小写不敏感（唯一索引配合 NOCASE 排序规则）。</summary>
    public string Name { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string Note { get; set; } = "";
    /// <summary>项目是否启用；停用后其下代理账号不可登录。</summary>
    public bool Enabled { get; set; } = true;
    /// <summary>项目级代理开关，关闭时监听仍存活但拒绝该项目连接。</summary>
    public bool ProxyEnabled { get; set; } = true;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }
}

/// <summary>数据库连接：主库或从库，连接串密文存储，保存前须通过测试票据校验（设计 10.2）。</summary>
public class Connection
{
    public int Id { get; set; }
    public int ProjectId { get; set; }
    public string Name { get; set; } = "";
    /// <summary>取值 master / slave；每项目至多一个 master（过滤唯一索引 ux_conn_master）。</summary>
    public string Role { get; set; } = "slave";
    public string Server { get; set; } = "";
    public int Port { get; set; } = 3306;
    public string Database { get; set; } = "";
    public string Uid { get; set; } = "";
    /// <summary>AES-GCM protected connection string. Never expose.</summary>
    public string ConnectionStringCipher { get; set; } = "";
    public string Charset { get; set; } = "utf8mb4";
    public bool Enabled { get; set; } = true;
    public string? Note { get; set; }
    /// <summary>后端连接池上限（每连接），非客户端连接数。</summary>
    public int MaxConnections { get; set; } = 100;
    public DateTimeOffset? LastTestedAt { get; set; }
    /// <summary>最近一次测试成功时的连接串指纹；保存时与当前指纹比对，防止先测后改。</summary>
    public string? LastTestFingerprint { get; set; }
    public string? ServerVersion { get; set; }
    /// <summary>目标 MySQL 所在平台（Windows/Linux/macOS），由 @@version_compile_os 归一化后回写。</summary>
    public string? ServerPlatform { get; set; }
    public int? LastLatencyMs { get; set; }
    /// <summary>MySQL server_id，复制向导用于校验主从 server_id 冲突。</summary>
    public int? ServerId { get; set; }
    /// <summary>故障转移后等待自动回归的旧主库标记；回归成功后清除（设计 14.9）。</summary>
    public bool PendingRejoin { get; set; }
    /// <summary>待回归状态说明（不可达/追平中/GTID 分歧/缺少凭据），仅用于展示，不含密码。</summary>
    public string? RejoinMessage { get; set; }
    /// <summary>
    /// 曾经的主库在自动回归完成后等待自动切回的标记；切回成功或该节点被重新提升时清除（设计 14.10）。
    /// 仅在“故障转移被降级的旧主”上置位，切回时被降级的新主不会置位，避免两节点来回切换。
    /// </summary>
    public bool FailbackPending { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }
}

/// <summary>代理连接账号：控制台管理的 MySQL 用户，仅保存 verifier 不保存明文密码（设计 8.4）。</summary>
public class ProxyUser
{
    public int Id { get; set; }
    public int ProjectId { get; set; }
    public string Username { get; set; } = "";
    /// <summary>mysql_native_password 双 SHA1 verifier（40 位十六进制加前缀 *），不可逆。</summary>
    public string MysqlAuthString { get; set; } = "";
    public string? Note { get; set; }
    /// <summary>IP 白名单，支持 % 通配；空集合表示不限制来源。</summary>
    public List<string> AllowedIps { get; set; } = new();
    public bool Enabled { get; set; } = true;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }
}

/// <summary>控制台管理员账号，密码以 bcrypt 哈希存储（设计 7.3）。</summary>
public class AdminUser
{
    public int Id { get; set; }
    public string Username { get; set; } = "";
    /// <summary>bcrypt 哈希（工作因子 12），不保存明文或可逆密文。</summary>
    public string PasswordHash { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public DateTimeOffset? LastLoginAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }
}

/// <summary>复制关系：每项目一条，记录主库、账号与初始位点（设计 12.4）。</summary>
public class ReplicationRelation
{
    public int Id { get; set; }
    public int ProjectId { get; set; }
    /// <summary>主库连接 Id；为空时按 Role=master 回退解析（设计 14.5）。</summary>
    public int? MasterConnId { get; set; }
    /// <summary>复制账号名。</summary>
    public string? SyncAccount { get; set; }
    /// <summary>复制账号允许的来源 Host（默认 %）；统一账号管理据此创建/重置各节点账号（设计 12.3 / 14.9）。</summary>
    public string? SyncHost { get; set; }
    /// <summary>复制账号密码密文（AES-GCM，与连接串同主密钥），仅用于自动回归/重指向，不日志、不回显（设计 12.7 / 14.9）。</summary>
    public string? SyncPasswordCipher { get; set; }
    /// <summary>FILE 模式初始位点，GTID 模式为空。</summary>
    public string? BinlogFile { get; set; }
    public long? BinlogPosition { get; set; }
    /// <summary>取值 ON / OFF，决定向导与监控以 GTID 还是 FILE 位点判定追平。</summary>
    public string? GtidMode { get; set; }
    public string? GtidExecuted { get; set; }
    /// <summary>延迟阈值（秒），超过即视为未追平。</summary>
    public int LagThresholdSec { get; set; } = 5;
    /// <summary>向导状态：pending（建立中）/ ok（已完成），不代表实时复制健康度。</summary>
    public string Status { get; set; } = "pending";
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }
}

/// <summary>复制关系与从库连接的关联，一条关系可挂多个从库。</summary>
public class ReplicationLink
{
    public int Id { get; set; }
    public int RelationId { get; set; }
    public int SlaveConnId { get; set; }
    public bool Enabled { get; set; } = true;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }
}

/// <summary>项目读写分离配置（设计 11.2）。</summary>
public class RoutingConfig
{
    public int Id { get; set; }
    public int ProjectId { get; set; }
    /// <summary>从库选择策略：roundRobin / weighted。</summary>
    public string Strategy { get; set; } = "roundRobin";
    /// <summary>是否启用熔断剔除失败从库；关闭时仅跳过单次请求。</summary>
    public bool RemoveFailedSlave { get; set; } = true;
    /// <summary>熔断后的半开探测间隔（秒）。</summary>
    public int ProbeIntervalSec { get; set; } = 10;
    /// <summary>事务内强制主库；一期固定生效，配置保留仅为兼容前端（设计 11.5）。</summary>
    public bool TransactionForceMaster { get; set; } = true;
    /// <summary>FOR UPDATE / FOR SHARE 强制主库；一期同样固定生效。</summary>
    public bool ForUpdateForceMaster { get; set; } = true;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }
}

/// <summary>从库权重，仅在 weighted 策略下参与累积随机选择。</summary>
public class RoutingWeight
{
    public int Id { get; set; }
    public int ProjectId { get; set; }
    public int ConnectionId { get; set; }
    /// <summary>相对权重，缺省 100；0 视为不参与（API 校验最小 1）。</summary>
    public int Weight { get; set; } = 100;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }
}

/// <summary>路由规则：自定义规则或内置规则的项目级停用覆盖行（设计 11.3）。</summary>
public class RoutingRule
{
    public int Id { get; set; }
    public int ProjectId { get; set; }
    /// <summary>非空表示内置规则的覆盖行，值为内置 Key；此类行只允许 Enabled=false。</summary>
    public string? BuiltinKey { get; set; }
    public string Name { get; set; } = "";
    /// <summary>匹配方式：prefix / regex。</summary>
    public string MatchType { get; set; } = "prefix";
    public string Pattern { get; set; } = "";
    /// <summary>目标：master / slave。</summary>
    public string Target { get; set; } = "slave";
    /// <summary>语句类型标注：read / write，仅用于展示与审计。</summary>
    public string SqlMode { get; set; } = "read";
    public string? Description { get; set; }
    /// <summary>内置规则不可编辑或删除，随代码发布。</summary>
    public bool Builtin { get; set; }
    public bool Enabled { get; set; } = true;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }
}

/// <summary>项目故障转移配置（设计 14.1）。</summary>
public class FailoverConfig
{
    public int Id { get; set; }
    public int ProjectId { get; set; }
    /// <summary>转移模式：manual（仅手动）/ auto（按阈值自动触发）。</summary>
    public string Mode { get; set; } = "manual";
    /// <summary>从库状态检查间隔（秒）。</summary>
    public int CheckIntervalSec { get; set; } = 10;
    /// <summary>连续失败多少次后触发自动转移。</summary>
    public int FailureThreshold { get; set; } = 2;
    public bool MasterHealthEnabled { get; set; }
    public int MasterHealthIntervalSec { get; set; } = 3;
    /// <summary>提升成功后是否自动把代理写路由切到新主库。</summary>
    public bool AutoSwitchWriteRoute { get; set; } = true;
    /// <summary>允许提升的最大延迟秒数，0 表示必须完全追平（GTID 模式按集合包含判定）。</summary>
    public int PromoteMaxLagSec { get; set; }
    /// <summary>等待从库追平的最长时间，超时则任务失败。</summary>
    public int PromoteCatchUpTimeoutSec { get; set; } = 10;
    /// <summary>两次自动转移之间的冷却时间（秒），避免抖动引发连环切换。</summary>
    public int AutoFailoverCooldownSec { get; set; } = 60;
    /// <summary>旧主库恢复并追平后是否自动切回（设计 14.10）。</summary>
    public bool AutoFailback { get; set; } = true;
    /// <summary>切回前要求旧主库持续健康且追平的稳定窗口（秒），避免恢复抖动立即切回。</summary>
    public int FailbackDelaySec { get; set; } = 120;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }
}

/// <summary>故障转移候选从库；仅候选列表内节点可被提升（设计 14.2）。</summary>
public class FailoverCandidate
{
    public int Id { get; set; }
    public int ProjectId { get; set; }
    public int ConnectionId { get; set; }
    /// <summary>优先级，1 最高，按配置时的数组顺序重排。</summary>
    public int Priority { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }
}

/// <summary>SQL 审计日志，SQL 文本入库前已脱敏与截断（设计 15.6 / 15.7）。</summary>
public class SqlLog
{
    public long Id { get; set; }
    public int ProjectId { get; set; }
    public int? UserId { get; set; }
    public string Username { get; set; } = "";
    public string? SourceIp { get; set; }
    public int? ConnectionId { get; set; }
    /// <summary>实际目标角色：master / slave；未路由成功时为 null。</summary>
    public string? TargetRole { get; set; }
    public string? TargetName { get; set; }
    /// <summary>read / write。</summary>
    public string SqlType { get; set; } = "read";
    public string SqlText { get; set; } = "";
    public string? SqlSummary { get; set; }
    public int DurationMs { get; set; }
    public bool Success { get; set; }
    public int? ErrorCode { get; set; }
    public string? ErrorMessage { get; set; }
    /// <summary>执行耗时超过慢查询阈值，供 slowOnly 过滤。</summary>
    public bool Slow { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>全局键值配置（代理端口、审计保留天数等），Key 为主键。</summary>
public class GlobalSetting
{
    public string Key { get; set; } = "";
    public string Value { get; set; } = "";
    public DateTimeOffset UpdatedAt { get; set; }
}
