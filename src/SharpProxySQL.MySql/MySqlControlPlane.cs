using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using MySqlConnector;
using SharpProxySQL.Core.Contracts;
using SharpProxySQL.Core.Entities;
using SharpProxySQL.Core.Security;

namespace SharpProxySQL.MySql;

/// <summary>连接测试结果；“先测试后保存”票据依赖 ServerId 判断是否同一实例（设计 10.4 / 10.5）。</summary>
/// <remarks>Platform 由 @@version_compile_os 归一化为 Windows/Linux/macOS，用于连接列表展示与平台化配置提示。</remarks>
public sealed record ConnectionTestResult(bool Ok, string ServerVersion, int? LatencyMs, string Error,
    int? ServerId = null, string? Platform = null);

/// <summary>主库体检结果（设计 12.2）；Issues 为面向用户的中文问题列表，空表示可直接进入下一步。</summary>
/// <remarks>Platform/LowerCaseTableNames 供平台化 ini 片段与跨平台一致性提示使用。</remarks>
public sealed record MasterCheckResult(
    bool ConnectionOk,
    string LogBin,
    int ServerId,
    string BinlogFormat,
    string GtidMode,
    string GtidExecuted,
    string Version,
    List<string> Issues,
    string? Platform = null,
    int? LowerCaseTableNames = null);

/// <summary>主库复制坐标与过滤规则，供从库 CHANGE MASTER 使用（设计 12.4）。</summary>
public sealed record MasterStatusResult(
    string File,
    long Position,
    string GtidMode,
    string GtidExecuted,
    string BinlogDoDB,
    string BinlogIgnoreDB);

/// <summary>
/// 复制账号处理结果；PasswordReset 仅在显式要求重置时为 true，此时旧从库会因 1045 需人工处理（设计 12.7）。
/// CredentialsVerified 为“用该密码登录主库”的即时验证结果，null 表示未验证（未提供密码或无法探测）。
/// </summary>
public sealed record ReplAccountResult(bool ReplAccountExists, bool Executed, bool PasswordReset,
    bool? CredentialsVerified = null, string? MatchedHost = null);

/// <summary>复制账号探测结果；Checked=false 表示查询失败（权限/网络），Error 为脱敏原因（设计 12.3）。</summary>
/// <remarks>Hosts 返回该用户名在 mysql.user 中已存在的全部 Host，便于识别 %/localhost 多份账号。</remarks>
public sealed record ReplAccountCheckResult(bool Checked, bool Exists, string? Error = null, List<string>? Hosts = null);

/// <summary>复制凭据探测：用指定账号密码登录源库并读取 CURRENT_USER()，直接验证复制链路会使用的凭据。</summary>
/// <remarks>CanReplicate/MissingPrivileges 来自登录后的 SHOW GRANTS，用于“已有账号”是否符合复制要求（设计 12.3）。</remarks>
public sealed record ReplCredentialTestResult(bool Ok, string MatchedHost, string Error, int ErrorNumber = 0,
    bool? CanReplicate = null, List<string>? MissingPrivileges = null);

/// <summary>配置从库结果；Ok=false 时 Reason 为机读原因（如 server_id_conflict），Message 为中文提示（设计 12.5）。</summary>
/// <remarks>Warnings 为非阻断提示（如从库未开 log_bin/log_replica_updates），配置成功后仍应展示。</remarks>
public sealed record ConfigureSlaveResult(bool Ok, string? Reason, bool SlaveConfigured, int? MasterServerId,
    int? SlaveServerId, string? Message, List<string>? Steps, List<string>? Warnings = null);

/// <summary>从库复制状态快照（设计 13.1）；GtidAligned 在 GTID 模式返回与故障转移一致的追平判定，FILE 模式为 null。</summary>
public sealed record SlaveStatusResult(
    bool Configured,
    int ConnectionId,
    string Name,
    string Address,
    string SlaveIoRunning,
    string SlaveSqlRunning,
    int? SecondsBehindMaster,
    string RetrievedGtidSet,
    string ExecutedGtidSet,
    bool? GtidAligned,
    int LastIoErrno,
    string LastIoError,
    int LastSqlErrno,
    string LastSqlError,
    string LastCheckedAt,
    string? Error = null,
    bool FailbackPending = false);

/// <summary>主库健康探测：Writable 要求 read_only 与 super_read_only 同时为 0（设计 13.6）。</summary>
public sealed record MasterHealthResult(bool SelectOk, bool ReadOnlyOff, bool Writable, string CheckedAt);

/// <summary>
/// 提升过程中目标节点已经（或可能）变为可写，但后续确认失败。
/// 调用方必须按“已提升”处理并保持旧主只读，绝不能回滚为可写，否则会形成双主（设计 14.4）。
/// </summary>
public sealed class PromotionUncertainException : Exception
{
    public PromotionUncertainException(string message, Exception? inner = null) : base(message, inner) { }
}

/// <summary>All control-plane MySQL operations (design 8.5, 12, 13, 14). Uses short-lived connections.</summary>
public sealed class MySqlControlPlane
{
    /// <summary>故障转移关键路径的探测超时（秒）：与常规控制面超时隔离，避免不可达节点把切换拖到十秒级。</summary>
    public const int FailoverProbeTimeoutSec = 2;

    private readonly ConnectionStringProtector _protector;
    private readonly ILogger<MySqlControlPlane> _logger;
    private readonly int _connectTimeoutSec;

    public MySqlControlPlane(ConnectionStringProtector protector, ILogger<MySqlControlPlane> logger, int connectTimeoutSec)
    {
        _protector = protector;
        _logger = logger;
        _connectTimeoutSec = Math.Clamp(connectTimeoutSec, 1, 300);
    }

    /// <summary>解密连接串并解析；明文密码只在内存中短暂存在，不写日志（设计 10.3）。</summary>
    public ParsedConnectionString Resolve(Connection connection)
    {
        var plain = _protector.Unprotect(connection.ConnectionStringCipher);
        return ConnectionStringParser.Parse(plain);
    }

    /// <summary>测试连接只读 VERSION()/server_id；失败不抛异常，返回中文原因供“先测试后保存”（设计 10.4）。</summary>
    public async Task<ConnectionTestResult> TestAsync(ParsedConnectionString parsed, CancellationToken cancellationToken = default,
        int? connectTimeoutSec = null)
    {
        var stopwatch = Stopwatch.StartNew();
        try
        {
            // 连接超时只覆盖握手；接受 TCP 但命令挂起的实例仍会等满默认命令超时，探测需整体限时。
            using var scope = BoundScope(connectTimeoutSec, cancellationToken, out var token);
            // 连接测试按用户填写的数据库建连，可顺带验证库是否存在（1049）。
            await using var conn = new MySqlConnection(BuildConnectionString(parsed, connectTimeoutSec, includeDatabase: true));
            await conn.OpenAsync(token);
            await using var cmd = new MySqlCommand("SELECT VERSION(), @@server_id, @@version_compile_os", conn);
            await using var reader = await cmd.ExecuteReaderAsync(token);
            var version = "";
            var serverId = 0;
            var compileOs = "";
            if (await reader.ReadAsync(token))
            {
                version = reader.IsDBNull(0) ? "" : reader.GetString(0);
                serverId = reader.IsDBNull(1) ? 0 : Convert.ToInt32(reader.GetValue(1));
                compileOs = reader.IsDBNull(2) ? "" : reader.GetString(2);
            }
            stopwatch.Stop();
            return new ConnectionTestResult(true, version.Split(' ')[0], (int)stopwatch.ElapsedMilliseconds, "",
                serverId, NormalizePlatform(compileOs));
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            return new ConnectionTestResult(false, "", null, MapError(ex, parsed), null);
        }
    }

    public async Task<ConnectionTestResult> TestAsync(Connection connection, CancellationToken cancellationToken = default,
        int? connectTimeoutSec = null)
    {
        var parsed = Resolve(connection);
        return await TestAsync(parsed, cancellationToken, connectTimeoutSec);
    }

    /// <summary>Step 1 主库体检：检查 binlog/server_id/binlog_format/gtid_mode 与版本，问题项以中文返回（设计 12.2）。</summary>
    public async Task<MasterCheckResult> CheckMasterAsync(Connection connection, CancellationToken cancellationToken = default)
    {
        var parsed = Resolve(connection);
        try
        {
            await using var conn = new MySqlConnection(BuildConnectionString(parsed));
            await conn.OpenAsync(cancellationToken);
            var variables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            await using (var cmd = new MySqlCommand(
                             "SHOW VARIABLES WHERE Variable_name IN ('log_bin','server_id','binlog_format','binlog_row_image','gtid_mode','enforce_gtid_consistency','log_replica_updates','version','version_compile_os','lower_case_table_names')", conn))
            await using (var reader = await cmd.ExecuteReaderAsync(cancellationToken))
            {
                while (await reader.ReadAsync(cancellationToken))
                {
                    if (reader.FieldCount >= 2) variables[reader.GetString(0)] = reader.IsDBNull(1) ? "" : reader.GetString(1);
                }
            }

            var version = variables.GetValueOrDefault("version", "");
            var gtidMode = variables.GetValueOrDefault("gtid_mode", "OFF");
            var issues = new List<string>();
            var logBin = variables.GetValueOrDefault("log_bin", "OFF");
            var binlogFormat = variables.GetValueOrDefault("binlog_format", "");
            var serverId = int.TryParse(variables.GetValueOrDefault("server_id", "0"), out var id) ? id : 0;

            if (!logBin.Equals("ON", StringComparison.OrdinalIgnoreCase))
                issues.Add("log_bin=OFF，请开启二进制日志并重启 MySQL");
            if (serverId == 0)
                issues.Add("server_id 未设置或为 0");
            if (!binlogFormat.Equals("ROW", StringComparison.OrdinalIgnoreCase))
                issues.Add("binlog_format 必须为 ROW，否则复制数据可能不一致");
            if (!variables.GetValueOrDefault("binlog_row_image", "FULL").Equals("FULL", StringComparison.OrdinalIgnoreCase))
                issues.Add("binlog_row_image 不是 FULL，部分行变更无法完整复制，请改为 FULL 后重启");
            if (!gtidMode.Equals("ON", StringComparison.OrdinalIgnoreCase))
                issues.Add("gtid_mode 未开启，将使用 FILE / POSITION 模式（故障转移后的自动回归不可用）");
            else if (!variables.GetValueOrDefault("enforce_gtid_consistency", "OFF").Equals("ON", StringComparison.OrdinalIgnoreCase))
                issues.Add("gtid_mode=ON 但 enforce_gtid_consistency=OFF，请一并开启后重启");
            // 故障转移会把主库降级为从库；未开启 log_replica_updates 时它应用的事务不会写回 binlog，
            // 再次被提升后无法继续为其他从库提供增量（设计 14.5 / 14.9）。
            if (!variables.GetValueOrDefault("log_replica_updates", "OFF").Equals("ON", StringComparison.OrdinalIgnoreCase))
                issues.Add("log_replica_updates=OFF，故障转移降级后应用的事务不会写入 binlog，请开启后重启");

            var isMariaDb = version.Contains("MariaDB", StringComparison.OrdinalIgnoreCase);
            if (isMariaDb)
            {
                issues.Add("暂不支持 MariaDB，请使用 MySQL");
            }
            else if (Version.TryParse(StripVersion(version), out var parsedVersion) && parsedVersion < new Version(5, 7))
            {
                issues.Add("仅支持 MySQL 5.7 及以上");
            }

            var gtidExecuted = "";
            if (gtidMode.Equals("ON", StringComparison.OrdinalIgnoreCase))
            {
                gtidExecuted = await ScalarStringAsync(conn, "SELECT @@GLOBAL.gtid_executed", cancellationToken);
            }

            var platform = NormalizePlatform(variables.GetValueOrDefault("version_compile_os", ""));
            var lowerCaseTableNames = int.TryParse(variables.GetValueOrDefault("lower_case_table_names", ""), out var lctn)
                ? lctn
                : (int?)null;
            return new MasterCheckResult(true, logBin, serverId, binlogFormat, gtidMode, gtidExecuted, version, issues,
                platform, lowerCaseTableNames);
        }
        catch (Exception ex)
        {
            var message = MapError(ex, parsed);
            return new MasterCheckResult(false, "", 0, "", "", "", "", new List<string> { $"无法连接主库：{message}" });
        }
    }

    /// <summary>读主库坐标；优先 SHOW MASTER STATUS，新版只支持 SHOW BINARY LOG STATUS 时回退（设计 12.4）。</summary>
    public async Task<MasterStatusResult> GetMasterStatusAsync(Connection connection, CancellationToken cancellationToken = default,
        int? connectTimeoutSec = null)
    {
        var parsed = Resolve(connection);
        using var scope = BoundScope(connectTimeoutSec, cancellationToken, out var token);
        await using var conn = new MySqlConnection(BuildConnectionString(parsed, connectTimeoutSec));
        await conn.OpenAsync(token);

        var gtidMode = await ScalarStringAsync(conn, "SELECT @@GLOBAL.gtid_mode", token);
        if (string.IsNullOrEmpty(gtidMode)) gtidMode = "OFF";
        var gtidExecuted = gtidMode.Equals("ON", StringComparison.OrdinalIgnoreCase)
            ? await ScalarStringAsync(conn, "SELECT @@GLOBAL.gtid_executed", token)
            : "";

        var status = await TryShowStatusAsync(conn, "SHOW MASTER STATUS", token)
                     ?? await TryShowStatusAsync(conn, "SHOW BINARY LOG STATUS", token);
        // 命令存在但结果为空行同样表示没有 binlog 位点（log_bin=OFF），不能把空坐标当作有效位置下发给从库。
        if (status is null || !status.TryGetValue("File", out var binlogFile) || string.IsNullOrWhiteSpace(binlogFile))
            throw new BusinessException(ErrorCodes.RuleViolation, "主库未开启 binlog，无法获取坐标");

        return new MasterStatusResult(
            binlogFile,
            long.TryParse(status.GetValueOrDefault("Position", "0"), out var pos) ? pos : 0,
            gtidMode,
            gtidExecuted,
            status.GetValueOrDefault("Binlog_Do_DB", ""),
            status.GetValueOrDefault("Binlog_Ignore_DB", ""));
    }

    /// <summary>创建或授权复制账号；默认不改密码，只有显式 resetPassword 才会 ALTER USER（设计 12.3 / 12.7）。</summary>
    public Task<ReplAccountResult> CreateReplicationAccountAsync(
        Connection master, string user, string password, string host, bool resetPassword = false,
        CancellationToken cancellationToken = default)
        => EnsureReplicationAccountAsync(master, user, password, host, resetPassword, false, cancellationToken);

    /// <summary>
    /// 创建/授权/重置复制账号；allHosts=true 时同步重置该用户名在 mysql.user 中的全部 Host。
    /// </summary>
    /// <remarks>
    /// MySQL 账号按 Host 最具体匹配：连接来自 localhost 时会优先命中 &lt;user&gt;@localhost，
    /// 即使 &lt;user&gt;@% 密码正确也会返回 1045。自动回归因此需要按用户名重置全部 Host（设计 12.3 / 14.9）。
    /// </remarks>
    public async Task<ReplAccountResult> EnsureReplicationAccountAsync(
        Connection master, string user, string password, string host, bool resetPassword, bool allHosts,
        CancellationToken cancellationToken = default)
    {
        if (!Regex.IsMatch(user, "^[A-Za-z0-9._-]{1,32}$"))
            throw new BusinessException(ErrorCodes.Validation, "复制账号格式不正确");
        if (!Regex.IsMatch(host, "^[A-Za-z0-9.%:_-]{1,255}$"))
            throw new BusinessException(ErrorCodes.Validation, "复制账号主机格式不正确");
        // 密码只在“新建账号”或“显式重置”时必填；仅补齐授权时允许留空（设计 12.3）。
        if (!string.IsNullOrEmpty(password) && password.Length > 128)
            throw new BusinessException(ErrorCodes.Validation, "复制账号密码不能超过 128 个字符");

        var parsed = Resolve(master);
        try
        {
            await using var conn = new MySqlConnection(BuildConnectionString(parsed));
            await conn.OpenAsync(cancellationToken);

            var account = $"'{EscapeLiteral(user)}'@'{EscapeLiteral(host)}'";
            var grant = $"GRANT REPLICATION SLAVE, REPLICATION CLIENT ON *.* TO {account}";
            var version = await ScalarStringAsync(conn, "SELECT VERSION()", cancellationToken);
            var plugin = Version.TryParse(StripVersion(version), out var v) && v >= new Version(8, 0)
                ? "caching_sha2_password"
                : "mysql_native_password";

            // 云托管主库的管理账号常被禁止读取 mysql.user（1142），无法“先查后建”。
            // 此时退化为 CREATE USER IF NOT EXISTS + GRANT 的幂等路径，避免探测权限阻断建号、自动回归与故障转移（设计 12.3）。
            var hosts = await TryQueryAccountHostsAsync(conn, user, cancellationToken);
            if (hosts is null)
            {
                if (string.IsNullOrEmpty(password))
                    throw new BusinessException(ErrorCodes.Validation,
                        "主库管理账号无 mysql 库读取权限，无法确认复制账号是否存在；请填写密码后执行（已存在时不会修改密码）");

                var exists = await CreateUserIfNotExistsAsync(conn, account, plugin, password, cancellationToken);
                if (resetPassword)
                {
                    // 新建账号已带密码；已存在账号需显式 ALTER 才能换密。
                    if (exists)
                        await ExecuteAsync(conn, $"ALTER USER {account} IDENTIFIED WITH {plugin} BY '{EscapeLiteral(password)}'",
                            cancellationToken);
                    await ExecuteAsync(conn, grant, cancellationToken);
                    if (allHosts)
                        _logger.LogWarning("主库管理账号无 mysql.user 读取权限，复制账号 {User} 仅重置配置 Host {Host}",
                            user, host);
                    return new ReplAccountResult(exists, true, true);
                }

                await ExecuteAsync(conn, grant, cancellationToken);
                return new ReplAccountResult(exists, true, false);
            }

            var existed = hosts.Count > 0;

            // 配置的 host 不存在时创建；同用户名在其他 host 存在不影响这一步。
            // 必须用 IF NOT EXISTS：账号 DDL 会写入主库 binlog，从库按 GTID 重放时若本地已有同名账号，
            // 普通 CREATE USER 会报 1396（Operation CREATE USER failed）并停止 SQL 线程（设计 12.3）。
            if (!hosts.Contains(host, StringComparer.OrdinalIgnoreCase))
            {
                if (string.IsNullOrEmpty(password))
                    throw new BusinessException(ErrorCodes.Validation, "请填写复制账号密码");
                await ExecuteAsync(conn,
                    $"CREATE USER IF NOT EXISTS {account} IDENTIFIED WITH {plugin} BY '{EscapeLiteral(password)}'",
                    cancellationToken);
            }

            await ExecuteAsync(conn, grant, cancellationToken);
            if (!resetPassword) return new ReplAccountResult(existed, true, false);

            if (string.IsNullOrEmpty(password))
                throw new BusinessException(ErrorCodes.Validation, "重置密码时请填写复制账号密码");
            // Opt-in reset: existing slaves keep their stored credentials and will fail with 1045 on reconnect.
            await ExecuteAsync(conn, $"ALTER USER {account} IDENTIFIED WITH {plugin} BY '{EscapeLiteral(password)}'",
                cancellationToken);

            if (allHosts)
            {
                foreach (var otherHost in hosts.Where(h => !string.Equals(h, host, StringComparison.OrdinalIgnoreCase)))
                {
                    var otherAccount = $"'{EscapeLiteral(user)}'@'{EscapeLiteral(otherHost)}'";
                    await ExecuteAsync(conn,
                        $"ALTER USER {otherAccount} IDENTIFIED WITH {plugin} BY '{EscapeLiteral(password)}'",
                        cancellationToken);
                    await ExecuteAsync(conn,
                        $"GRANT REPLICATION SLAVE, REPLICATION CLIENT ON *.* TO {otherAccount}", cancellationToken);
                }
            }

            return new ReplAccountResult(existed, true, true);
        }
        catch (MySqlException ex)
        {
            // DDL/GRANT 失败必须转成业务错误：原始异常会落到全局中间件变成 50000，
            // 且其消息可能携带 SQL 片段（含密码），不能透传或记录（设计 12.3 / 12.8）。
            throw MapAccountOperationError(ex, parsed);
        }
    }

    /// <summary>
    /// 为已存在的账号补齐复制权限（REPLICATION SLAVE / REPLICATION CLIENT）；不创建账号、不改密码。
    /// 仅用于“已有复制账号”接入：登录验证通过后按实际命中的 Host 授权（设计 12.3 / 12.7）。
    /// </summary>
    public async Task GrantReplicationPrivilegesAsync(
        Connection master, string user, string host, CancellationToken cancellationToken = default)
    {
        if (!Regex.IsMatch(user, "^[A-Za-z0-9._-]{1,32}$"))
            throw new BusinessException(ErrorCodes.Validation, "复制账号格式不正确");
        if (!Regex.IsMatch(host, "^[A-Za-z0-9.%:_-]{1,255}$"))
            throw new BusinessException(ErrorCodes.Validation, "复制账号主机格式不正确");

        var parsed = Resolve(master);
        try
        {
            await using var conn = new MySqlConnection(BuildConnectionString(parsed));
            await conn.OpenAsync(cancellationToken);
            var account = $"'{EscapeLiteral(user)}'@'{EscapeLiteral(host)}'";
            await ExecuteAsync(conn, $"GRANT REPLICATION SLAVE, REPLICATION CLIENT ON *.* TO {account}", cancellationToken);
        }
        catch (MySqlException ex)
        {
            // 补授权失败同样按业务错误返回，避免权限不足时前端只看到 50000（设计 12.3 / 12.8）。
            throw MapAccountOperationError(ex, parsed);
        }
    }

    /// <summary>用复制凭据实际登录源库，返回命中的 Host；错误号 1045 时提示 Host 覆盖问题（设计 12.3 / 14.9）。</summary>
    public async Task<ReplCredentialTestResult> TestReplicationCredentialsAsync(
        Connection master, string user, string password, CancellationToken cancellationToken = default)
    {
        var parsed = Resolve(master);
        // 复用源库地址/SSL 设置，只替换账号密码；数据库留空，避免目标库不存在导致误判。
        var probe = new ParsedConnectionString
        {
            Server = parsed.Server,
            Port = parsed.Port,
            Uid = user,
            Password = password,
            Charset = parsed.Charset,
            SslMode = parsed.SslMode
        };
        foreach (var (key, value) in parsed.Extras) probe.Extras[key] = value;
        try
        {
            await using var conn = new MySqlConnection(BuildConnectionString(probe));
            await conn.OpenAsync(cancellationToken);
            await using var cmd = new MySqlCommand("SELECT CURRENT_USER()", conn);
            var current = Convert.ToString(await cmd.ExecuteScalarAsync(cancellationToken)) ?? "";
            var at = current.LastIndexOf('@');
            var (canReplicate, missing) = await CheckReplicationGrantsAsync(conn, cancellationToken);
            return new ReplCredentialTestResult(true, at >= 0 ? current[(at + 1)..] : current, "",
                CanReplicate: canReplicate, MissingPrivileges: missing);
        }
        catch (MySqlException ex)
        {
            var message = ex.Number == 1045
                ? "认证失败（1045）：账号或密码错误，或来源被更精确的 Host 账号（如 localhost）覆盖"
                : MapError(ex, probe);
            return new ReplCredentialTestResult(false, "", message, ex.Number);
        }
        catch (Exception ex)
        {
            return new ReplCredentialTestResult(false, "", MapError(ex, probe));
        }
    }

    /// <summary>读取登录账号自己的 SHOW GRANTS，判断是否具备复制所需权限（设计 12.3）。</summary>
    /// <remarks>MySQL 8.0.22+ 的 SHOW GRANTS 可能显示 REPLICATION REPLICA，与 REPLICATION SLAVE 视为等价。</remarks>
    private static async Task<(bool CanReplicate, List<string> Missing)> CheckReplicationGrantsAsync(
        MySqlConnection conn, CancellationToken cancellationToken)
    {
        var grants = new List<string>();
        await using (var cmd = new MySqlCommand("SHOW GRANTS", conn))
        await using (var reader = await cmd.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                if (!reader.IsDBNull(0)) grants.Add(reader.GetString(0));
            }
        }

        var text = string.Join('\n', grants).ToUpperInvariant();
        var globalAll = text.Contains("ALL PRIVILEGES ON *.*");
        var hasSlave = globalAll
                       || text.Contains("REPLICATION SLAVE")
                       || text.Contains("REPLICATION REPLICA");
        var hasClient = globalAll || text.Contains("REPLICATION CLIENT");

        var missing = new List<string>();
        if (!hasSlave) missing.Add("REPLICATION SLAVE");
        if (!hasClient) missing.Add("REPLICATION CLIENT");
        return (missing.Count == 0, missing);
    }

    /// <summary>把 @@version_compile_os 归一化为用户可读平台；未知值原样返回。</summary>
    private static string? NormalizePlatform(string compileOs)
    {
        if (string.IsNullOrWhiteSpace(compileOs)) return null;
        var value = compileOs.Trim();
        if (value.Contains("win", StringComparison.OrdinalIgnoreCase)) return "Windows";
        if (value.Contains("linux", StringComparison.OrdinalIgnoreCase)) return "Linux";
        if (value.Contains("mac", StringComparison.OrdinalIgnoreCase)
            || value.Contains("osx", StringComparison.OrdinalIgnoreCase)
            || value.Contains("darwin", StringComparison.OrdinalIgnoreCase)) return "macOS";
        return value.Length > 32 ? value[..32] : value;
    }

    /// <summary>列出用户名在 mysql.user 中的全部 Host；无读取权限时抛异常，由调用方降级。</summary>
    private static async Task<List<string>> QueryAccountHostsAsync(
        MySqlConnection conn, string user, CancellationToken cancellationToken)
    {
        var hosts = new List<string>();
        await using var cmd = new MySqlCommand(
            $"SELECT Host FROM mysql.user WHERE User='{EscapeLiteral(user)}'", conn);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            if (!reader.IsDBNull(0)) hosts.Add(reader.GetString(0));
        }
        return hosts;
    }

    /// <summary>读取用户名在 mysql.user 中的全部 Host；管理账号无 mysql 库读取权限时返回 null，由调用方降级。</summary>
    /// <remarks>
    /// 云托管实例（如 RDS）常对高权限账号也禁用 mysql 库读取，表现为 1142/1143/1044；
    /// 1227 是同一类“权限不足”的另一种返回，一并降级，避免探测失败阻断后续幂等建号（设计 12.3）。
    /// </remarks>
    private static async Task<List<string>?> TryQueryAccountHostsAsync(
        MySqlConnection conn, string user, CancellationToken cancellationToken)
    {
        try
        {
            return await QueryAccountHostsAsync(conn, user, cancellationToken);
        }
        catch (MySqlException ex) when (ex.Number is 1044 or 1142 or 1143 or 1227)
        {
            return null;
        }
    }

    /// <summary>创建账号（已存在则忽略并保持原密码），返回账号原本是否已存在；不依赖 mysql.user 读取权限。</summary>
    /// <remarks>IF NOT EXISTS 命中已有账号时 MySQL 返回 3163 警告；早期 5.7 对带密码的写法仍报 1396（Bug #80636）。</remarks>
    private static async Task<bool> CreateUserIfNotExistsAsync(
        MySqlConnection conn, string account, string plugin, string password, CancellationToken cancellationToken)
    {
        try
        {
            await ExecuteAsync(conn,
                $"CREATE USER IF NOT EXISTS {account} IDENTIFIED WITH {plugin} BY '{EscapeLiteral(password)}'",
                cancellationToken);
        }
        catch (MySqlException ex) when (ex.Number == 1396)
        {
            return true;
        }

        await using var cmd = new MySqlCommand("SHOW WARNINGS", conn);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            if (reader.FieldCount > 1 && !reader.IsDBNull(1) && Convert.ToInt32(reader.GetValue(1)) == 3163)
                return true;
        }
        return false;
    }

    /// <summary>只读探测复制账号是否存在；查询失败不抛异常，返回 Checked=false 供前端降级（设计 12.3）。</summary>
    public async Task<ReplAccountCheckResult> CheckReplicationAccountAsync(
        Connection master, string user, string host, CancellationToken cancellationToken = default)
    {
        if (!Regex.IsMatch(user, "^[A-Za-z0-9._-]{1,32}$"))
            throw new BusinessException(ErrorCodes.Validation, "复制账号格式不正确");
        if (!Regex.IsMatch(host, "^[A-Za-z0-9.%:_-]{1,255}$"))
            throw new BusinessException(ErrorCodes.Validation, "复制账号主机格式不正确");

        var parsed = Resolve(master);
        try
        {
            await using var conn = new MySqlConnection(BuildConnectionString(parsed));
            await conn.OpenAsync(cancellationToken);
            // 按用户名取全部 Host：只查单一 Host 会漏掉 localhost 等更精确账号（设计 12.3）。
            var hosts = await TryQueryAccountHostsAsync(conn, user, cancellationToken);
            if (hosts is null)
            {
                // 检测失败不代表建号失败：创建/补授权会走不看 mysql.user 的幂等路径。
                return new ReplAccountCheckResult(false, false,
                    "主库管理账号无 mysql 库读取权限，已跳过自动检测；填写密码后可直接创建或补齐授权");
            }
            return new ReplAccountCheckResult(true, hosts.Count > 0, null, hosts);
        }
        catch (Exception ex)
        {
            // 网络异常等仍降级为“未知”，由前端提示原因并允许手动创建。
            return new ReplAccountCheckResult(false, false, MapError(ex, parsed));
        }
    }

    /// <summary>Step 4 配置从库：拒绝相同 server_id，按版本选用 REPLICA/MASTER 语法，GTID 用 AUTO_POSITION（设计 12.5）。</summary>
    public async Task<ConfigureSlaveResult> ConfigureSlaveAsync(
        Connection master, Connection slave, string masterUser, string masterPassword,
        string? file, long? position, bool autoPosition, string gtidMode, CancellationToken cancellationToken = default)
    {
        if (!Regex.IsMatch(masterUser, "^[A-Za-z0-9._-]{1,32}$"))
            throw new BusinessException(ErrorCodes.Validation, "请填写复制账号");
        if (string.IsNullOrEmpty(masterPassword))
            throw new BusinessException(ErrorCodes.Validation, "请输入复制账号密码");

        var masterParsed = Resolve(master);
        var slaveParsed = Resolve(slave);
        await using var slaveConn = new MySqlConnection(BuildConnectionString(slaveParsed));
        await slaveConn.OpenAsync(cancellationToken);

        var (masterServerId, masterLowerCase) = await ServerIdentityAsync(BuildConnectionString(masterParsed), cancellationToken);
        // MySqlConnection.ConnectionString drops the password once opened, so rebuild from the parsed source.
        var (slaveServerId, slaveLowerCase) = await ServerIdentityAsync(BuildConnectionString(slaveParsed), cancellationToken);
        if (masterServerId == slaveServerId)
        {
            return new ConfigureSlaveResult(false, "server_id_conflict", false, masterServerId, slaveServerId,
                "主从 server_id 必须不同", null);
        }

        var gtid = gtidMode.Equals("ON", StringComparison.OrdinalIgnoreCase) || autoPosition;
        if (!gtid && (string.IsNullOrWhiteSpace(file) || position is null or <= 0))
            throw new BusinessException(ErrorCodes.Validation, "请选择有效的 binlog 坐标");

        var version = await ScalarStringAsync(slaveConn, "SELECT VERSION()", cancellationToken);
        var modern = Version.TryParse(StripVersion(version), out var v) && v >= new Version(8, 0, 23);

        // GTID 模式要求主从一致；从库 gtid_mode=OFF 时 CHANGE ... AUTO_POSITION 必然启动失败，提前拦截。
        var slaveVariables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        await using (var variablesCmd = new MySqlCommand(
                         "SHOW VARIABLES WHERE Variable_name IN ('log_bin','log_replica_updates','gtid_mode')",
                         slaveConn))
        await using (var reader = await variablesCmd.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
                slaveVariables[reader.GetString(0)] = reader.IsDBNull(1) ? "" : reader.GetString(1);
        }
        var slaveGtidMode = slaveVariables.GetValueOrDefault("gtid_mode", "OFF");
        if (gtid && !slaveGtidMode.Equals("ON", StringComparison.OrdinalIgnoreCase))
        {
            return new ConfigureSlaveResult(false, "slave_gtid_off", false, masterServerId, slaveServerId,
                "从库 gtid_mode 未开启，与主库的 GTID 模式不一致；请按 my.ini 片段开启 gtid_mode/enforce_gtid_consistency 后重启",
                null);
        }
        var warnings = new List<string>();
        // 跨 Windows/Linux 复制时表名大小写解析规则不同，lower_case_table_names 不一致会在涉及表名大小写的 DDL/DML 上中断。
        if (masterLowerCase is { } masterCase && slaveLowerCase is { } slaveCase && masterCase != slaveCase)
        {
            warnings.Add(
                $"主从 lower_case_table_names 不一致（主库 {masterCase}、从库 {slaveCase}）；" +
                "Windows 默认 1、Linux 默认 0，跨平台复制可能因表名大小写解析不同而中断，建议初始化实例时统一");
        }
        if (!slaveVariables.GetValueOrDefault("log_bin", "OFF").Equals("ON", StringComparison.OrdinalIgnoreCase))
            warnings.Add("从库未开启 log_bin，故障转移提升为主库后将无法为其他从库提供 binlog");
        if (!slaveVariables.GetValueOrDefault("log_replica_updates", "OFF").Equals("ON", StringComparison.OrdinalIgnoreCase))
            warnings.Add("从库 log_replica_updates=OFF，提升为主库后无法继续级联复制");

        var stop = modern ? "STOP REPLICA" : "STOP SLAVE";
        var reset = modern ? "RESET REPLICA ALL" : "RESET SLAVE ALL";
        var start = modern ? "START REPLICA" : "START SLAVE";

        await TryExecuteIgnoreAsync(slaveConn, stop, 1199, cancellationToken);
        await ExecuteAsync(slaveConn, reset, cancellationToken);

        var host = masterParsed.Server;
        var port = masterParsed.Port;
        var user = EscapeLiteral(masterUser);
        var pwd = EscapeLiteral(masterPassword);
        // 主库要求 TLS 时，复制链路也要走加密连接，否则 CHANGE 会因主库拒绝明文而启动失败（设计 12.5）。
        var sslClause = BuildReplicationSslClause(masterParsed, modern);

        string changeSql;
        if (modern)
        {
            changeSql = gtid
                ? $"CHANGE REPLICATION SOURCE TO SOURCE_HOST='{EscapeLiteral(host)}', SOURCE_PORT={port}, SOURCE_USER='{user}', SOURCE_PASSWORD='{pwd}', SOURCE_AUTO_POSITION=1, GET_SOURCE_PUBLIC_KEY=1{sslClause}"
                : $"CHANGE REPLICATION SOURCE TO SOURCE_HOST='{EscapeLiteral(host)}', SOURCE_PORT={port}, SOURCE_USER='{user}', SOURCE_PASSWORD='{pwd}', SOURCE_LOG_FILE='{EscapeLiteral(file!)}', SOURCE_LOG_POS={position}, GET_SOURCE_PUBLIC_KEY=1{sslClause}";
        }
        else
        {
            changeSql = gtid
                ? $"CHANGE MASTER TO MASTER_HOST='{EscapeLiteral(host)}', MASTER_PORT={port}, MASTER_USER='{user}', MASTER_PASSWORD='{pwd}', MASTER_AUTO_POSITION=1{sslClause}"
                : $"CHANGE MASTER TO MASTER_HOST='{EscapeLiteral(host)}', MASTER_PORT={port}, MASTER_USER='{user}', MASTER_PASSWORD='{pwd}', MASTER_LOG_FILE='{EscapeLiteral(file!)}', MASTER_LOG_POS={position}{sslClause}";
        }

        await ExecuteAsync(slaveConn, changeSql, cancellationToken);
        await ExecuteAsync(slaveConn, start, cancellationToken);

        return new ConfigureSlaveResult(true, null, true, masterServerId, slaveServerId, null,
            new List<string> { stop, modern ? "CHANGE REPLICATION SOURCE TO" : "CHANGE MASTER TO", start, "完成" },
            warnings.Count > 0 ? warnings : null);
    }

    /// <summary>读从库复制状态；字段名按 8.0.22+ 与旧名依次回退，未配置复制时返回 Configured=false（设计 13.1）。</summary>
    public async Task<SlaveStatusResult> GetSlaveStatusAsync(Connection slave, int connectionId, bool gtidMode,
        CancellationToken cancellationToken = default, int? connectTimeoutSec = null)
    {
        var parsed = Resolve(slave);
        var checkedAt = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
        try
        {
            using var scope = BoundScope(connectTimeoutSec, cancellationToken, out var token);
            await using var conn = new MySqlConnection(BuildConnectionString(parsed, connectTimeoutSec));
            await conn.OpenAsync(token);
            var row = await TryShowStatusAsync(conn, "SHOW REPLICA STATUS", token)
                      ?? await TryShowStatusAsync(conn, "SHOW SLAVE STATUS", token);

            if (row is null || row.Count == 0)
            {
                return new SlaveStatusResult(false, connectionId, slave.Name, $"{parsed.Server}:{parsed.Port}",
                    "No", "No", null, "", "", null, 0, "", 0, "", checkedAt, "从库尚未配置复制");
            }

            var io = row.GetValueOrDefault("Replica_IO_Running", row.GetValueOrDefault("Slave_IO_Running", "No"));
            var sql = row.GetValueOrDefault("Replica_SQL_Running", row.GetValueOrDefault("Slave_SQL_Running", "No"));
            var lagText = row.GetValueOrDefault("Seconds_Behind_Source", row.GetValueOrDefault("Seconds_Behind_Master", ""));
            int? lag = int.TryParse(lagText, out var seconds) ? seconds : null;
            var retrieved = gtidMode ? row.GetValueOrDefault("Retrieved_Gtid_Set", "") : "";
            var executed = gtidMode ? row.GetValueOrDefault("Executed_Gtid_Set", "") : "";

            return new SlaveStatusResult(true, connectionId, slave.Name, $"{parsed.Server}:{parsed.Port}",
                io, sql, lag, retrieved, executed, gtidMode ? GtidSet.IsCaughtUp(executed, retrieved) : null,
                ParseInt(row.GetValueOrDefault("Last_IO_Errno", "0")),
                row.GetValueOrDefault("Last_IO_Error", ""),
                ParseInt(row.GetValueOrDefault("Last_SQL_Errno", "0")),
                row.GetValueOrDefault("Last_SQL_Error", ""),
                checkedAt);
        }
        catch (Exception ex)
        {
            var message = MapError(ex, parsed);
            return new SlaveStatusResult(false, connectionId, slave.Name, $"{parsed.Server}:{parsed.Port}",
                "No", "No", null, "", "", null, 0, message, 0, "", checkedAt, message);
        }
    }

    /// <summary>重启复制线程：STOP 的 1199（未运行）可忽略，START 失败则向上抛出（设计 13.4）。</summary>
    public async Task RestartReplicationAsync(Connection slave, CancellationToken cancellationToken = default)
    {
        var parsed = Resolve(slave);
        await using var conn = new MySqlConnection(BuildConnectionString(parsed));
        await conn.OpenAsync(cancellationToken);
        var modern = await IsModernAsync(conn, cancellationToken);
        await TryExecuteIgnoreAsync(conn, modern ? "STOP REPLICA" : "STOP SLAVE", 1199, cancellationToken);
        await ExecuteAsync(conn, modern ? "START REPLICA" : "START SLAVE", cancellationToken);
    }

    /// <summary>跳过 1 个中继错误后重启复制；GTID 模式下该手段无效，由服务层提前拒绝（设计 13.5）。</summary>
    public async Task SkipReplicationErrorAsync(Connection slave, CancellationToken cancellationToken = default)
    {
        var parsed = Resolve(slave);
        await using var conn = new MySqlConnection(BuildConnectionString(parsed));
        await conn.OpenAsync(cancellationToken);
        var modern = await IsModernAsync(conn, cancellationToken);
        await ExecuteAsync(conn, "SET GLOBAL sql_slave_skip_counter = 1", cancellationToken);
        await ExecuteAsync(conn, modern ? "START REPLICA" : "START SLAVE", cancellationToken);
    }

    /// <summary>
    /// Reachability gate for catch-up verification: a master that is down or unresponsive is unreachable.
    /// Used to tell "master outage" apart from "replication broke while the master is alive" (design 14.3).
    /// </summary>
    public async Task<bool> IsReachableAsync(Connection? master, CancellationToken cancellationToken = default,
        int? connectTimeoutSec = null)
    {
        if (master is null) return false;
        try
        {
            return (await CheckMasterHealthAsync(master, cancellationToken, connectTimeoutSec)).SelectOk;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>主库健康探测：SELECT 1 成功且两个只读变量均为 0 才算健康，异常一律按不健康上报（设计 13.6）。</summary>
    public async Task<MasterHealthResult> CheckMasterHealthAsync(Connection master, CancellationToken cancellationToken = default,
        int? connectTimeoutSec = null)
    {
        var parsed = Resolve(master);
        var checkedAt = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
        try
        {
            using var scope = BoundScope(connectTimeoutSec, cancellationToken, out var token);
            await using var conn = new MySqlConnection(BuildConnectionString(parsed, connectTimeoutSec));
            await conn.OpenAsync(token);
            await ExecuteAsync(conn, "SELECT 1", token);
            var row = new Dictionary<string, string>();
            await using (var cmd = new MySqlCommand("SELECT @@GLOBAL.read_only, @@GLOBAL.super_read_only", conn))
            await using (var reader = await cmd.ExecuteReaderAsync(token))
            {
                if (await reader.ReadAsync(token))
                {
                    row["read_only"] = reader.IsDBNull(0) ? "0" : Convert.ToString(reader.GetValue(0)) ?? "0";
                    row["super_read_only"] = reader.FieldCount > 1 && !reader.IsDBNull(1)
                        ? Convert.ToString(reader.GetValue(1)) ?? "0" : "0";
                }
            }
            var readOnlyOff = row.GetValueOrDefault("read_only", "1") == "0";
            var superOff = row.GetValueOrDefault("super_read_only", "1") == "0";
            return new MasterHealthResult(true, readOnlyOff, readOnlyOff && superOff, checkedAt);
        }
        catch (Exception)
        {
            return new MasterHealthResult(false, false, false, checkedAt);
        }
    }

    /// <summary>切换第 1 步封写：先 read_only 再 super_read_only；连接失败不重试，由调用方记录“旧主库不可达”（设计 14.4）。</summary>
    public async Task SetReadOnlyAsync(Connection master, CancellationToken cancellationToken = default,
        int? connectTimeoutSec = null)
    {
        var parsed = Resolve(master);
        // 连接超时只覆盖握手；接受 TCP 但卡住的实例必须靠整体限时才算“不可达”，
        // 否则故障转移会在 fencing 阶段白等满命令默认超时（设计 14.4）。
        using var scope = BoundScope(connectTimeoutSec, cancellationToken, out var token);
        await using var conn = new MySqlConnection(BuildConnectionString(parsed, connectTimeoutSec));
        await conn.OpenAsync(token);
        await ExecuteAsync(conn, "SET GLOBAL read_only=ON", token);
        await ExecuteAsync(conn, "SET GLOBAL super_read_only=ON", token);
    }

    /// <summary>Restores the original master after a failed promotion attempt (design 14.4 step 2).</summary>
    public async Task SetWritableAsync(Connection master, CancellationToken cancellationToken = default)
    {
        var parsed = Resolve(master);
        await using var conn = new MySqlConnection(BuildConnectionString(parsed));
        await conn.OpenAsync(cancellationToken);
        await ExecuteAsync(conn, "SET GLOBAL super_read_only=OFF", cancellationToken);
        await ExecuteAsync(conn, "SET GLOBAL read_only=OFF", cancellationToken);
    }

    /// <summary>第 3 步提升：停止并清空复制、关闭两层只读，再复核 read_only/super_read_only 确实为 0（设计 14.4）。</summary>
    /// <remarks>
    /// 关闭 super_read_only 的瞬间写入能力就已打开（MySQL 会隐式同时关闭 read_only），
    /// 因此此后任何失败都抛 <see cref="PromotionUncertainException"/>，由上层按“已提升”处理并保持旧主只读。
    /// </remarks>
    public async Task<string> PromoteAsync(Connection slave, CancellationToken cancellationToken = default,
        int? connectTimeoutSec = null)
    {
        var parsed = Resolve(slave);
        // 故障转移关键路径必须有整体限时，否则命令级挂起会把切换拖到分钟级（设计 14.4 / 14.7）。
        using var scope = BoundScope(connectTimeoutSec, cancellationToken, out var token);
        await using var conn = new MySqlConnection(BuildConnectionString(parsed, connectTimeoutSec, includeDatabase: false));
        await conn.OpenAsync(token);
        var modern = await IsModernAsync(conn, token);
        await TryExecuteIgnoreAsync(conn, modern ? "STOP REPLICA" : "STOP SLAVE", 1199, token);
        await ExecuteAsync(conn, modern ? "RESET REPLICA ALL" : "RESET SLAVE ALL", token);

        var writable = false;
        try
        {
            await ExecuteAsync(conn, "SET GLOBAL super_read_only=OFF", token);
            // super_read_only=OFF 会隐式把 read_only 置 0；显式再执行一次用于兼容旧版本/特殊配置。
            writable = true;
            await ExecuteAsync(conn, "SET GLOBAL read_only=OFF", token);

            var readOnly = await ScalarStringAsync(conn, "SELECT @@GLOBAL.read_only", token);
            var superReadOnly = await ScalarStringAsync(conn, "SELECT @@GLOBAL.super_read_only", token);
            if (readOnly != "0" || superReadOnly != "0")
                throw new BusinessException(ErrorCodes.RuleViolation, "目标从库未能切换为可写状态");
            return "提升完成";
        }
        catch (Exception ex) when (writable && ex is not PromotionUncertainException)
        {
            throw new PromotionUncertainException("目标从库已切换为可写，但提升确认失败", ex);
        }
    }

    /// <summary>重指向其他从库；不传凭据时沿用该从库已有账号密码（设计 14.6）。</summary>
    public Task RepointSlaveAsync(Connection newMaster, Connection otherSlave, bool autoPosition,
        string? file, long? position, CancellationToken cancellationToken = default)
        => RepointSlaveAsync(newMaster, otherSlave, autoPosition, file, position, null, null, cancellationToken);

    /// <summary>重指向其他从库；提供统一复制凭据时一并写入 CHANGE，避免账号密码漂移（设计 14.6 / 14.9）。</summary>
    public async Task RepointSlaveAsync(Connection newMaster, Connection otherSlave, bool autoPosition,
        string? file, long? position, string? user, string? password,
        CancellationToken cancellationToken = default)
    {
        var masterParsed = Resolve(newMaster);
        var parsed = Resolve(otherSlave);
        await using var conn = new MySqlConnection(BuildConnectionString(parsed));
        await conn.OpenAsync(cancellationToken);
        var modern = await IsModernAsync(conn, cancellationToken);

        var credentials = string.IsNullOrWhiteSpace(user) || string.IsNullOrEmpty(password)
            ? ""
            : ", SOURCE_USER='" + EscapeLiteral(user) + "', SOURCE_PASSWORD='" + EscapeLiteral(password) + "'";
        var legacyCredentials = string.IsNullOrWhiteSpace(user) || string.IsNullOrEmpty(password)
            ? ""
            : ", MASTER_USER='" + EscapeLiteral(user) + "', MASTER_PASSWORD='" + EscapeLiteral(password) + "'";

        await TryExecuteIgnoreAsync(conn, modern ? "STOP REPLICA" : "STOP SLAVE", 1199, cancellationToken);
        // 新主库要求 TLS 时同样需要把 SSL 参数写入 CHANGE，否则重指向后复制线程无法建连（设计 14.6）。
        var sslClause = BuildReplicationSslClause(masterParsed, modern);
        string sql;
        if (modern)
        {
            sql = autoPosition
                ? $"CHANGE REPLICATION SOURCE TO SOURCE_HOST='{EscapeLiteral(masterParsed.Server)}', SOURCE_PORT={masterParsed.Port}, SOURCE_AUTO_POSITION=1, GET_SOURCE_PUBLIC_KEY=1{credentials}{sslClause}"
                : $"CHANGE REPLICATION SOURCE TO SOURCE_HOST='{EscapeLiteral(masterParsed.Server)}', SOURCE_PORT={masterParsed.Port}, SOURCE_LOG_FILE='{EscapeLiteral(file ?? "")}', SOURCE_LOG_POS={position ?? 0}, GET_SOURCE_PUBLIC_KEY=1{credentials}{sslClause}";
        }
        else
        {
            sql = autoPosition
                ? $"CHANGE MASTER TO MASTER_HOST='{EscapeLiteral(masterParsed.Server)}', MASTER_PORT={masterParsed.Port}, MASTER_AUTO_POSITION=1{legacyCredentials}{sslClause}"
                : $"CHANGE MASTER TO MASTER_HOST='{EscapeLiteral(masterParsed.Server)}', MASTER_PORT={masterParsed.Port}, MASTER_LOG_FILE='{EscapeLiteral(file ?? "")}', MASTER_LOG_POS={position ?? 0}{legacyCredentials}{sslClause}";
        }
        await ExecuteAsync(conn, sql, cancellationToken);
        await ExecuteAsync(conn, modern ? "START REPLICA" : "START SLAVE", cancellationToken);
    }

    /// <summary>读 server_id 用于候选排序/冲突检测；不可达返回 null 而不抛异常。</summary>
    public async Task<int?> ReadServerIdAsync(Connection connection, CancellationToken cancellationToken = default)
    {
        var parsed = Resolve(connection);
        try
        {
            await using var conn = new MySqlConnection(BuildConnectionString(parsed));
            await conn.OpenAsync(cancellationToken);
            var value = await ScalarStringAsync(conn, "SELECT @@server_id", cancellationToken);
            return int.TryParse(value, out var id) ? id : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>故障转移探测的整体限时：连接超时只覆盖握手，挂起的实例仍需命令级取消才能算“不可达”（设计 14.4 / 14.7）。</summary>
    private static CancellationTokenSource? BoundScope(int? connectTimeoutSec, CancellationToken cancellationToken,
        out CancellationToken token)
    {
        if (connectTimeoutSec is not { } seconds)
        {
            token = cancellationToken;
            return null;
        }
        var source = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        source.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(seconds, 1, 300)));
        token = source.Token;
        return source;
    }

    /// <summary>
    /// 构造控制面短连接串：禁用连接池与 LOCAL INFILE，未知扩展键忽略以保证向前兼容（设计 8.5）。
    /// 默认不携带业务库名：健康探测/提升/复制配置只需连上实例，若配置库里尚无该库，
    /// 带库建连会以 1049 失败并被误判为节点不可达（设计 13.6 / 14.4）。
    /// </summary>
    public string BuildConnectionString(ParsedConnectionString parsed, int? connectTimeoutSec = null,
        bool includeDatabase = false)
    {
        var builder = new MySqlConnectionStringBuilder
        {
            Server = parsed.Server,
            Port = (uint)parsed.Port,
            Database = includeDatabase ? parsed.Database : "",
            UserID = parsed.Uid,
            Password = parsed.Password,
            CharacterSet = string.IsNullOrWhiteSpace(parsed.Charset) ? "utf8mb4" : parsed.Charset,
            ConnectionTimeout = (uint)Math.Clamp(connectTimeoutSec ?? _connectTimeoutSec, 1, 300),
            AllowLoadLocalInfile = false,
            Pooling = false,
            SslMode = ParseSslMode(parsed.SslMode)
        };
        foreach (var (key, value) in parsed.Extras)
        {
            if (string.Equals(key, "AllowLoadLocalInfile", StringComparison.OrdinalIgnoreCase)) continue;
            try { builder[key] = value; } catch (Exception) { /* extension keys unsupported by the driver are ignored */ }
        }
        return builder.ConnectionString;
    }

    /// <summary>把驱动异常翻译成中文原因；只暴露地址与错误号，绝不回显连接串或密码（设计 12.8）。</summary>
    public string MapError(Exception ex, ParsedConnectionString parsed)
    {
        if (ex is BusinessException) return ex.Message;
        var endpoint = $"{parsed.Server}:{parsed.Port}";
        if (ex is MySqlException mysql)
        {
            _logger.LogWarning("MySQL 操作失败：{Code}（{Endpoint}）", mysql.Number, endpoint);
            return mysql.Number switch
            {
                1045 => "账号或密码错误",
                1049 => "数据库不存在",
                2003 or 2013 or 2012 or 10061 or 1042 => $"网络不通或 MySQL 未启动（{endpoint}）",
                _ => $"MySQL 错误 {mysql.Number}"
            };
        }
        if (ex is TimeoutException or OperationCanceledException) return "连接超时";
        var message = ex.Message;
        if (message.Contains("SSL", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("handshake", StringComparison.OrdinalIgnoreCase))
            return "SSL 证书/握手失败";
        if (message.Contains("timed out", StringComparison.OrdinalIgnoreCase)) return "连接超时";
        if (message.Contains("refused", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("No such host", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("unreachable", StringComparison.OrdinalIgnoreCase))
            return $"网络不通或 MySQL 未启动（{endpoint}）";
        return "连接失败";
    }

    /// <summary>
    /// 把创建/授权复制账号时的 MySQL 异常翻译成可执行的业务错误：只按错误号给出固定文案，
    /// 不回显原始消息、SQL 或密码，避免 DDL 语法错误中的字面量进入响应与日志（设计 12.3 / 12.8）。
    /// </summary>
    private BusinessException MapAccountOperationError(MySqlException ex, ParsedConnectionString parsed)
    {
        var endpoint = $"{parsed.Server}:{parsed.Port}";
        _logger.LogWarning("复制账号操作失败：{Code}（{Endpoint}）", ex.Number, endpoint);
        var message = ex.Number switch
        {
            1045 => "主库管理账号认证失败（1045），请检查连接配置中的用户名与密码",
            1044 or 1142 or 1143 or 1227 =>
                $"主库管理账号权限不足（{ex.Number}），无法创建或授权复制账号；请使用具备 CREATE USER 与 GRANT OPTION 权限的账号",
            1064 => "主库不支持该建号语法（1064），请将 MySQL 升级到 5.7+ 或手动创建复制账号",
            1290 or 1836 => $"主库处于只读模式（{ex.Number}），无法创建或授权复制账号；请确认连接的是可写主库",
            1396 => "创建复制账号失败（1396）：同名账号已存在或 Host 冲突，请核对账号与 Host 后重试",
            1410 => "主库不允许通过 GRANT 隐式创建账号（1410），请确认管理账号具备 CREATE USER 权限",
            1524 => "主库未加载认证插件（1524），请确认 caching_sha2_password 或 mysql_native_password 已启用",
            1819 or 1820 => $"密码不符合主库密码策略（{ex.Number}），请更换更强的密码后重试",
            2003 or 2013 or 2012 or 10061 or 1042 => $"网络不通或 MySQL 未启动（{endpoint}）",
            _ => $"创建或授权复制账号失败：MySQL 错误 {ex.Number}"
        };
        return new BusinessException(ErrorCodes.RuleViolation, message);
    }

    /// <summary>
    /// 兼容多种 SSL 模式写法；为空时退回 Preferred（优先 TLS，允许回退）。
    /// 非空但无法识别时直接报错，避免把 VerifyFull 拼写错误静默降级为 Preferred 造成 TLS 降级（设计 10.3）。
    /// </summary>
    private static MySqlSslMode ParseSslMode(string? mode)
    {
        switch ((mode ?? "").Trim().ToLowerInvariant())
        {
            case "" or "preferred":
                return MySqlSslMode.Preferred;
            case "none" or "disabled":
                return MySqlSslMode.None;
            case "required":
                return MySqlSslMode.Required;
            case "verifyca" or "verify_ca" or "verify-ca":
                return MySqlSslMode.VerifyCA;
            case "verifyfull" or "verify_full" or "verify-full":
                return MySqlSslMode.VerifyFull;
            default:
                throw new BusinessException(ErrorCodes.Validation, $"未知的 SSL 模式：{mode}");
        }
    }

    /// <summary>
    /// 主库要求 TLS 时生成 CHANGE REPLICATION SOURCE 的 SSL 参数；连接串里带证书路径时一并下发。
    /// 仅 Required/VerifyCA/VerifyFull 需要显式开启，Preferred 由服务端协商即可（设计 12.5 / 14.6）。
    /// </summary>
    private static string BuildReplicationSslClause(ParsedConnectionString parsed, bool modern)
    {
        var mode = ParseSslMode(parsed.SslMode);
        if (mode is not (MySqlSslMode.Required or MySqlSslMode.VerifyCA or MySqlSslMode.VerifyFull))
            return "";

        var prefix = modern ? "SOURCE" : "MASTER";
        var builder = new StringBuilder($", {prefix}_SSL=1");
        AppendExtra("SslCa", prefix + "_SSL_CA");
        AppendExtra("SslCert", prefix + "_SSL_CERT");
        AppendExtra("SslKey", prefix + "_SSL_KEY");
        return builder.ToString();

        void AppendExtra(string key, string option)
        {
            foreach (var (name, value) in parsed.Extras)
            {
                if (!string.Equals(name, key, StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(value))
                    continue;
                builder.Append($", {option}='{EscapeLiteral(value)}'");
                return;
            }
        }
    }

    /// <summary>转义字符串字面量；复制账号、主机与坐标是拼接进 SQL 的，必须经过此处防注入。</summary>
    private static string EscapeLiteral(string value) => value.Replace("\\", "\\\\").Replace("'", "''");

    /// <summary>去掉版本串的发行后缀（如 8.0.36-log、5.7.44-0ubuntu）后再做版本比较（设计 12.2）。</summary>
    private static string StripVersion(string version)
    {
        var space = version.IndexOf(' ');
        var text = space > 0 ? version[..space] : version;
        var dash = text.IndexOf('-');
        return dash > 0 ? text[..dash] : text;
    }

    private static int ParseInt(string value) => int.TryParse(value, out var number) ? number : 0;

    private static async Task ExecuteAsync(MySqlConnection conn, string sql, CancellationToken cancellationToken)
    {
        await using var cmd = new MySqlCommand(sql, conn);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>执行并忽略指定错误号（如 STOP SLAVE 的 1199），使流程可重复执行（设计 12.5）。</summary>
    private static async Task TryExecuteIgnoreAsync(MySqlConnection conn, string sql, int ignoreError, CancellationToken cancellationToken)
    {
        try
        {
            await ExecuteAsync(conn, sql, cancellationToken);
        }
        catch (MySqlException ex) when (ex.Number == ignoreError)
        {
            // Statement had no effect; documented as ignorable (design 12.5 step 5).
        }
    }

    /// <summary>读取可选标量（如 gtid_executed）；变量不存在时返回空串而非抛错，兼容不同版本/权限。</summary>
    private static async Task<string> ScalarStringAsync(MySqlConnection conn, string sql, CancellationToken cancellationToken)
    {
        try
        {
            await using var cmd = new MySqlCommand(sql, conn);
            var value = await cmd.ExecuteScalarAsync(cancellationToken);
            return value is null or DBNull ? "" : Convert.ToString(value) ?? "";
        }
        catch (MySqlException)
        {
            return "";
        }
    }

    private static async Task<long> ScalarLongAsync(MySqlConnection conn, string sql, CancellationToken cancellationToken)
    {
        await using var cmd = new MySqlCommand(sql, conn);
        var value = await cmd.ExecuteScalarAsync(cancellationToken);
        return value is null or DBNull ? 0 : Convert.ToInt64(value);
    }

    /// <summary>8.0.23+ 使用 REPLICA/SOURCE 语法，旧版本退回 SLAVE/MASTER（设计 12.5 / 14.6）。</summary>
    private static async Task<bool> IsModernAsync(MySqlConnection conn, CancellationToken cancellationToken)
    {
        var version = await ScalarStringAsync(conn, "SELECT VERSION()", cancellationToken);
        return Version.TryParse(StripVersion(version), out var parsed) && parsed >= new Version(8, 0, 23);
    }

    /// <summary>
    /// 独立建连读取 server_id 与 lower_case_table_names；已打开的 MySqlConnection 连接串会隐藏密码，不能复用。
    /// 两者用于 Step 4 的 server_id 冲突阻断与跨平台表名大小写告警（设计 12.5）。
    /// </summary>
    private static async Task<(int ServerId, int? LowerCaseTableNames)> ServerIdentityAsync(
        string connectionString, CancellationToken cancellationToken)
    {
        await using var conn = new MySqlConnection(connectionString);
        await conn.OpenAsync(cancellationToken);
        await using var cmd = new MySqlCommand("SELECT @@server_id, @@lower_case_table_names", conn);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return (0, null);
        var serverId = reader.IsDBNull(0) ? 0 : Convert.ToInt32(reader.GetValue(0));
        int? lowerCase = reader.IsDBNull(1) ? null : Convert.ToInt32(reader.GetValue(1));
        return (serverId, lowerCase);
    }

    /// <summary>读取 SHOW 单行结果；语法/对象不存在（1064/1146/1193/1235）返回 null，以便回退到旧命令名。</summary>
    private static async Task<Dictionary<string, string>?> TryShowStatusAsync(
        MySqlConnection conn, string sql, CancellationToken cancellationToken)
    {
        try
        {
            await using var cmd = new MySqlCommand(sql, conn);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) return new Dictionary<string, string>();
            var row = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < reader.FieldCount; i++)
            {
                var name = reader.GetName(i);
                row[name] = reader.IsDBNull(i) ? "" : Convert.ToString(reader.GetValue(i)) ?? "";
            }
            return row;
        }
        catch (MySqlException ex) when (ex.Number is 1064 or 1146 or 1193 or 1235)
        {
            return null;
        }
    }
}
