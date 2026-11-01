using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SharpProxySQL.Core.Contracts;
using SharpProxySQL.Core.Entities;
using SharpProxySQL.Core.Routing;
using SharpProxySQL.Core.Runtime;
using SharpProxySQL.Core.Security;
using SharpProxySQL.Data;

namespace SharpProxySQL.Proxy;

/// <summary>需要立即回 ERR 并关闭会话的致命错误（1045/1049/2013 等），由命令循环统一捕获。</summary>
internal sealed class SessionFatalException : Exception
{
    public int Code { get; }
    public string SqlState { get; }

    public SessionFatalException(int code, string sqlState, string message) : base(message)
    {
        Code = code;
        SqlState = sqlState;
    }
}

/// <summary>客户端语句 ID 到后端语句的映射；BackendStatementId 为 0 表示后端会话已失效、需重新 prepare（设计 8.8）。</summary>
internal sealed class PreparedStatement
{
    public int ClientStatementId { get; init; }
    public string Sql { get; init; } = "";
    public int ConnectionId { get; set; }
    public int BackendStatementId { get; set; }
    public string TargetRole { get; set; } = "master";
    public string TargetName { get; set; } = "";
    public string SqlType { get; init; } = "read";
    public bool IsRead { get; init; }
    public string AnalysisKeyword { get; init; } = "";
}

/// <summary>
/// One client connection: handshake, project resolution, proxy account auth and command forwarding
/// (design 8.3 - 8.11).
/// </summary>
public sealed class ProxySession : IProxySessionControl
{
    private const string UnknownCommandMessage = "Unknown command";
    private readonly TcpClient _client;
    private readonly NetworkStream _stream;
    private readonly ProxyRuntimeState _runtime;
    private readonly BackendPool _pool;
    private readonly ProjectConfigProvider _configProvider;
    private readonly RoutingEngine _routing;
    private readonly BackendHealthTracker _health;
    private readonly MetricsCollector _metrics;
    private readonly ISqlAuditSink _audit;
    private readonly MasterFailureTracker _writeFailures;
    private readonly ProxySettingsProvider _settings;
    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly ILogger<ProxySession> _logger;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly byte[] _scramble = new byte[20];
    // 专用后端会话：事务/状态类语句/预处理语句按 ConnectionId 粘滞，不走池（设计 8.8）。
    private readonly Dictionary<int, BackendConnection> _dedicated = new();
    // 会话内预处理语句映射，上限 1024，超出返回 1461（设计 8.8）。
    private readonly Dictionary<int, PreparedStatement> _statements = new();
    private CancellationTokenSource? _lifetime;
    private int _nextStatementId = 1;
    private bool _clientDeprecateEof;
    private bool _closed;
    private bool _handshakeCompleted;
    private byte _handshakeLastSequence;
    private long _lastGuardAtTicks;
    private DateTimeOffset _lastActivity = DateTimeOffset.UtcNow;

    public long SessionId { get; }
    public int ProjectId { get; private set; }
    public int UserId { get; private set; }
    public string Username { get; private set; } = "";
    public string ClientIp { get; }
    public string CurrentDatabase { get; private set; } = "";
    private string _projectDatabase = "";
    public bool InTransaction { get; private set; }
    public bool AutocommitOff { get; private set; }
    public bool Stateful { get; private set; }

    // 建立会话时记录的纪元快照：项目/用户变更与写目标切换都靠比对它发现（设计 8.9 / 8.11）。
    private long _projectEpoch;
    private long _userEpoch;
    private long _writeEpoch;
    private int? _masterConnectionId;

    public ProxySession(
        long sessionId, TcpClient client, ProxyRuntimeState runtime, BackendPool pool,
        ProjectConfigProvider configProvider, RoutingEngine routing, BackendHealthTracker health,
        MetricsCollector metrics, ISqlAuditSink audit, MasterFailureTracker writeFailures,
        ProxySettingsProvider settings, IDbContextFactory<AppDbContext> dbFactory, ILogger<ProxySession> logger)
    {
        SessionId = sessionId;
        _client = client;
        _client.NoDelay = true;
        _stream = client.GetStream();
        ClientIp = IpMatcher.NormalizeClientIp((client.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString());
        _runtime = runtime;
        _pool = pool;
        _configProvider = configProvider;
        _routing = routing;
        _health = health;
        _metrics = metrics;
        _audit = audit;
        _writeFailures = writeFailures;
        _settings = settings;
        _dbFactory = dbFactory;
        _logger = logger;
    }

    /// <summary>会话入口：完成握手后进入命令循环；网络异常静默结束，其余异常回 2013（设计 8.2）。</summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = _lifetime.Token;
        try
        {
            await HandshakeAsync(token);
            await CommandLoopAsync(token);
        }
        catch (SessionFatalException ex)
        {
            await TrySendErrorAsync(ex.Code, ex.SqlState, ex.Message, CancellationToken.None);
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
        {
            // Client went away or idle timeout; no error packet.
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "代理会话异常（session={SessionId}）", SessionId);
            await TrySendErrorAsync(2013, "HY000", "Lost connection to MySQL server during query", CancellationToken.None);
        }
        finally
        {
            await CleanupAsync();
        }
    }

    /// <summary>发送握手并鉴权：scramble 避开 0x00，客户端声明非 native 插件时先切插件再校验（设计 8.3）。</summary>
    private async Task HandshakeAsync(CancellationToken cancellationToken)
    {
        var settings = _settings.Current;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, settings.HandshakeTimeoutSec)));
        var ct = timeout.Token;

        RandomNumberGenerator.Fill(_scramble);
        for (var i = 0; i < _scramble.Length; i++)
        {
            if (_scramble[i] == 0) _scramble[i] = 1;
        }

        var capabilities = CapabilityFlags.Protocol41 | CapabilityFlags.SecureConnection |
                           CapabilityFlags.PluginAuth | CapabilityFlags.PluginAuthLenencClientData |
                           CapabilityFlags.ConnectWithDb | CapabilityFlags.Transactions |
                           CapabilityFlags.MultiResults | CapabilityFlags.PsMultiResults |
                           CapabilityFlags.DeprecateEof | CapabilityFlags.LongPassword | CapabilityFlags.LongFlag;

        var handshake = MySqlPackets.BuildHandshake((uint)SessionId, _scramble, capabilities,
            "8.0.36-SharpProxySQL", 45);
        await MySqlPackets.WriteAsync(_stream, 0, handshake, ct);

        var response = await MySqlPackets.ReadAsync(_stream, settings.MaxPacketBytes, ct);
        _handshakeLastSequence = response.Sequence;
        var (username, database, token, plugin) = ParseHandshakeResponse(response.Payload);

        if (!string.Equals(plugin, "mysql_native_password", StringComparison.OrdinalIgnoreCase))
        {
            var switchPayload = BuildAuthSwitchRequest(_scramble);
            await MySqlPackets.WriteAsync(_stream, (byte)(response.Sequence + 1), switchPayload, ct);
            var switched = await MySqlPackets.ReadAsync(_stream, settings.MaxPacketBytes, ct);
            token = switched.Payload;
            response = switched;
            _handshakeLastSequence = switched.Sequence;
        }

        await AuthenticateAsync(username, database, token, ct);

        var ok = MySqlPackets.BuildOk(StatusFlags.Autocommit, capability: CapabilityFlags.Protocol41);
        await MySqlPackets.WriteAsync(_stream, (byte)(response.Sequence + 1), ok, ct);
        _handshakeCompleted = true;

        _runtime.Register(this);
        _projectEpoch = _runtime.ProjectEpoch(ProjectId);
        _userEpoch = _runtime.UserEpoch(UserId);
        _writeEpoch = _runtime.WriteEpoch(ProjectId);
        _lastActivity = DateTimeOffset.UtcNow;
    }

    /// <summary>AuthSwitchRequest：把 caching_sha2_password 客户端切到代理唯一支持的 mysql_native_password（设计 8.3）。</summary>
    private static byte[] BuildAuthSwitchRequest(byte[] scramble)
    {
        using var ms = new MemoryStream();
        ms.WriteByte(0xFE);
        MySqlPackets.WriteNullTerminated(ms, "mysql_native_password");
        ms.Write(scramble);
        ms.WriteByte(0);
        return ms.ToArray();
    }

    /// <summary>解析 HandshakeResponse41：按能力位兼容 lenenc、单字节长度与 NUL 结尾三种 auth response 编码。</summary>
    private (string Username, string Database, byte[] Token, string Plugin) ParseHandshakeResponse(byte[] payload)
    {
        // 固定头部 4+4+1+23 字节，短包直接按认证失败处理，避免越界异常被当成服务端错误。
        if (payload.Length < 32)
            throw new SessionFatalException(1045, "28000", "Access denied (malformed handshake response)");

        var index = 0;
        var capabilities = BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(index));
        index += 4;
        index += 4; // max packet
        index += 1; // charset
        index += 23;
        var username = MySqlPackets.ReadNullTerminated(payload, ref index);

        byte[] token;
        if ((capabilities & CapabilityFlags.PluginAuthLenencClientData) != 0)
        {
            var length = (int)MySqlPackets.ReadLengthEncoded(payload, ref index);
            token = payload[index..(index + Math.Min(length, payload.Length - index))];
            index += Math.Min(length, payload.Length - index);
        }
        else if ((capabilities & CapabilityFlags.SecureConnection) != 0)
        {
            var length = index < payload.Length ? payload[index++] : 0;
            token = payload[index..(index + Math.Min(length, payload.Length - index))];
            index += Math.Min(length, payload.Length - index);
        }
        else
        {
            var start = index;
            while (index < payload.Length && payload[index] != 0) index++;
            token = payload[start..index];
            if (index < payload.Length) index++;
        }

        var database = "";
        if ((capabilities & CapabilityFlags.ConnectWithDb) != 0 && index < payload.Length)
            database = MySqlPackets.ReadNullTerminated(payload, ref index);
        var plugin = "mysql_native_password";
        if ((capabilities & CapabilityFlags.PluginAuth) != 0 && index < payload.Length)
            plugin = MySqlPackets.ReadNullTerminated(payload, ref index);

        _clientDeprecateEof = (capabilities & CapabilityFlags.DeprecateEof) != 0;
        return (username, database, token, plugin);
    }

    /// <summary>先按库名（项目名）解析项目，再在项目内校验账号/IP/密码；任何失败都统一 1045/1049，不暴露原因（设计 8.4）。</summary>
    private async Task AuthenticateAsync(string username, string database, byte[] token, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(database))
            throw new SessionFatalException(1049, "42000", "Unknown database ''");

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var normalized = database.ToLowerInvariant();
        var project = await db.Projects.AsNoTracking()
            .FirstOrDefaultAsync(p => p.Name.ToLower() == normalized, cancellationToken);
        if (project is null || !project.Enabled || !project.ProxyEnabled)
        {
            _logger.LogInformation("代理连接被拒绝：数据库/项目 {Database} 不可用（来源 {Ip}）", Clip(database, 64), ClientIp);
            throw new SessionFatalException(1049, "42000", $"Unknown database '{Clip(database, 64)}'");
        }

        var user = await db.Users.AsNoTracking()
            .FirstOrDefaultAsync(u => u.ProjectId == project.Id && u.Username == username, cancellationToken);

        var passwordProvided = token.Length > 0;
        var allowed = user is not null && user.Enabled &&
                      IpMatcher.IsAllowed(ClientIp, user.AllowedIps) &&
                      passwordProvided &&
                      MysqlNativePassword.VerifyToken(user.MysqlAuthString, _scramble, token);
        if (!allowed)
        {
            _logger.LogInformation("代理账号认证失败（项目 {ProjectId}，来源 {Ip}）", project.Id, ClientIp);
            throw new SessionFatalException(1045, "28000",
                $"Access denied for user '{Clip(username, 64)}'@'{ClientIp}' (using password: {(passwordProvided ? "YES" : "NO")})");
        }

        ProjectId = project.Id;
        UserId = user!.Id;
        Username = user.Username;
        _projectDatabase = project.Name;
        CurrentDatabase = database;
        _logger.LogInformation("代理会话已建立：project={ProjectId} user={Username} ip={Ip} session={SessionId}",
            ProjectId, Username, ClientIp, SessionId);
    }

    /// <summary>命令循环：每条命令先做失效检查，未知/不支持命令统一回 1047（设计 8.6 / 8.9）。</summary>
    private async Task CommandLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            MySqlPacket packet;
            try
            {
                packet = await ReadClientPacketAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (MySqlPacketTooLargeException)
            {
                // 客户端命令包超限必须回 1153 后断开；该异常发生在命令 try 之外，需在此单独处理。
                await TrySendErrorAsync(1153, "08S01",
                    "Got a packet bigger than 'max_allowed_packet' bytes", cancellationToken);
                return;
            }

            if (packet.Payload.Length == 0)
            {
                await SendErrorAsync(1047, "08S01", UnknownCommandMessage, (byte)(packet.Sequence + 1), cancellationToken);
                continue;
            }

            _lastActivity = DateTimeOffset.UtcNow;
            var command = packet.Payload[0];
            try
            {
                await GuardAsync(cancellationToken);
                switch (command)
                {
                    case CommandType.Quit:
                        return;
                    case CommandType.Ping:
                        await SendOkAsync((byte)(packet.Sequence + 1), StatusFlags.Autocommit, cancellationToken);
                        break;
                    case CommandType.InitDb:
                        await HandleInitDbAsync(packet, cancellationToken);
                        break;
                    case CommandType.Query:
                        await HandleQueryAsync(packet, cancellationToken);
                        break;
                    case CommandType.FieldList:
                        await HandleFieldListAsync(packet, cancellationToken);
                        break;
                    case CommandType.StmtPrepare:
                        await HandlePrepareAsync(packet, cancellationToken);
                        break;
                    case CommandType.StmtExecute:
                        await HandleExecuteAsync(packet, cancellationToken);
                        break;
                    case CommandType.StmtSendLongData:
                        await HandleSendLongDataAsync(packet, cancellationToken);
                        break;
                    case CommandType.StmtClose:
                        await HandleStmtCloseAsync(packet);
                        break;
                    case CommandType.StmtReset:
                        await HandleStmtForwardAsync(packet, cancellationToken);
                        break;
                    case CommandType.StmtFetch:
                        await HandleStmtForwardAsync(packet, cancellationToken);
                        break;
                    case CommandType.SetOption:
                        await HandleSetOptionAsync(packet, cancellationToken);
                        break;
                    case CommandType.ResetConnection:
                        await HandleResetConnectionAsync(packet, cancellationToken);
                        break;
                    case CommandType.ChangeUser:
                        await SendErrorAsync(1047, "08S01", UnknownCommandMessage, (byte)(packet.Sequence + 1), cancellationToken);
                        break;
                    default:
                        await SendErrorAsync(1047, "08S01", UnknownCommandMessage, (byte)(packet.Sequence + 1), cancellationToken);
                        break;
                }
            }
            catch (SessionFatalException ex)
            {
                await TrySendErrorAsync(ex.Code, ex.SqlState, ex.Message, cancellationToken);
                return;
            }
            catch (MySqlPacketTooLargeException)
            {
                await TrySendErrorAsync(1153, "08S01", "Got a packet bigger than 'max_allowed_packet' bytes", cancellationToken);
                return;
            }
            catch (MySqlBackendException ex)
            {
                await TrySendErrorAsync(2013, "HY000", "Lost connection to MySQL server during query", cancellationToken);
                _logger.LogWarning("后端连接错误：{Number}（session={SessionId}）", ex.Number, SessionId);
            }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "代理命令处理失败（session={SessionId}）", SessionId);
                await TrySendErrorAsync(2013, "HY000", "Lost connection to MySQL server during query", cancellationToken);
                return;
            }
        }
    }

    /// <summary>读客户端命令包；空闲超过 IdleTimeoutSec 直接断开，不发送错误（设计 8.12）。</summary>
    private async Task<MySqlPacket> ReadClientPacketAsync(CancellationToken cancellationToken)
    {
        var settings = _settings.Current;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, settings.IdleTimeoutSec)));
        return await MySqlPackets.ReadAsync(_stream, settings.MaxPacketBytes, timeout.Token);
    }

    /// <summary>每条命令前的失效检查：纪元比对廉价，DB 复核按 1 秒节流以降低 SQLite 压力（设计 8.9）。</summary>
    private async Task GuardAsync(CancellationToken cancellationToken)
    {
        if (_runtime.ProjectEpoch(ProjectId) != _projectEpoch)
            throw new SessionFatalException(2013, "HY000", "Lost connection to MySQL server during query");
        if (_runtime.UserEpoch(UserId) != _userEpoch)
            throw new SessionFatalException(1045, "28000",
                $"Access denied for user '{Username}'@'{ClientIp}' (using password: YES)");

        var now = Stopwatch.GetTimestamp();
        var last = Interlocked.Read(ref _lastGuardAtTicks);
        if (last != 0 && Stopwatch.GetElapsedTime(last, now) < TimeSpan.FromSeconds(1)) return;
        Interlocked.Exchange(ref _lastGuardAtTicks, now);

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var project = await db.Projects.AsNoTracking().FirstOrDefaultAsync(p => p.Id == ProjectId, cancellationToken);
        if (project is null || !project.Enabled || !project.ProxyEnabled)
            throw new SessionFatalException(2013, "HY000", "Lost connection to MySQL server during query");
        var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == UserId, cancellationToken);
        if (user is null || !user.Enabled)
            throw new SessionFatalException(1045, "28000",
                $"Access denied for user '{Username}'@'{ClientIp}' (using password: YES)");
    }

    /// <summary>取项目拓扑快照；项目被删除、停用或代理关闭时按 2013 结束会话（设计 8.1 / 8.9）。</summary>
    private async Task<ProjectConfig> RequireConfigAsync(CancellationToken cancellationToken)
    {
        var config = await _configProvider.GetAsync(ProjectId, cancellationToken);
        if (config is null || !config.Enabled || !config.ProxyEnabled)
            throw new SessionFatalException(2013, "HY000", "Lost connection to MySQL server during query");
        return config;
    }

    /// <summary>组装候选从库（启用 + 权重 + 熔断状态）后交给路由引擎；主库目标回填唯一主库 ID（设计 8.7）。</summary>
    private RoutingDecision Decide(string sql, ProjectConfig config)
    {
        var slaves = new List<CandidateNode>();
        foreach (var slave in config.Slaves.Where(s => s.Enabled))
        {
            slaves.Add(new CandidateNode(slave.ConnectionId, slave.Name,
                config.Weights.GetValueOrDefault(slave.ConnectionId, 100), _health.IsHealthy(slave.ConnectionId)));
        }
        var context = new RoutingContext(InTransaction, AutocommitOff, Stateful);
        var decision = _routing.Decide(sql, context, config.Rules, config.Strategy, slaves, config.Master?.ConnectionId);
        if (decision.Target == "master" && decision.ConnectionId is null)
            return decision with { ConnectionId = config.Master?.ConnectionId };
        return decision;
    }

    private ConnectionEndpoint? ResolveEndpoint(ProjectConfig config, RoutingDecision decision) =>
        decision.Target == "master"
            ? config.Master
            : config.Slaves.FirstOrDefault(s => s.ConnectionId == decision.ConnectionId);

    /// <summary>COM_QUERY 主流程：分类 → 路由 → 写门 → 转发 → 审计；只有纯读才可能落到池连接。</summary>
    private async Task HandleQueryAsync(MySqlPacket packet, CancellationToken cancellationToken)
    {
        var settings = _settings.Current;
        var sql = Encoding.UTF8.GetString(packet.Payload, 1, packet.Payload.Length - 1);
        if (Encoding.UTF8.GetByteCount(sql) > settings.QueryMaxBytes)
            throw new SessionFatalException(1153, "08S01", "Got a packet bigger than 'max_allowed_packet' bytes");

        var config = await RequireConfigAsync(cancellationToken);
        var decision = Decide(sql, config);
        var analysis = SqlClassifier.Analyze(sql);
        // 临时表只在当前会话可见：语句本身与后续命令都必须固定在主库（设计 8.8）。
        var temporaryTable = sql.Contains("TEMPORARY", StringComparison.OrdinalIgnoreCase);
        // 会话状态类语句、autocommit 切换与临时表都要求后续命令留在同一后端（设计 8.8）。
        var pin = analysis.IsStateful || analysis.AutocommitOff || analysis.AutocommitOn || temporaryTable;

        var endpoint = ResolveEndpoint(config, decision);
        if (endpoint is null)
        {
            await SendErrorAsync(2013, "HY000", "代理未配置可用的主库连接", (byte)(packet.Sequence + 1), cancellationToken);
            RecordAudit(sql, decision, analysis, 0, false, 2013, "无可用主库连接", null);
            return;
        }

        // 写请求一律经写门（不允许自定义路由规则把写语句引到从库，设计 8.11）。
        var gatedWrite = !analysis.IsRead;
        var writeEntered = false;
        if (gatedWrite)
        {
            var writeTarget = await BeginMasterWriteAsync(sql, cancellationToken);
            if (writeTarget is null)
            {
                await SendErrorAsync(2013, "HY000", "代理未配置可用的主库连接", (byte)(packet.Sequence + 1), cancellationToken);
                RecordAudit(sql, decision, analysis, 0, false, 2013, "无可用主库连接", null);
                return;
            }
            (config, decision, endpoint) = writeTarget.Value;
            writeEntered = true;
        }

        var stopwatch = Stopwatch.StartNew();
        var startedPinned = pin;
        BackendConnection? connection = null;
        var pooled = false;
        RelayOutcome outcome;
        // 记录是否已向客户端写过字节：未写过才允许在从库失败后安全改投主库。
        var progress = new RelayProgress();
        try
        {
            connection = await AcquireBackendAsync(endpoint, decision, config, pin, cancellationToken);
            pooled = !pin && !_dedicated.ContainsKey(endpoint.ConnectionId);
            await connection.SendCommandAsync(CommandType.Query, Encoding.UTF8.GetBytes(sql), cancellationToken);
            outcome = await RelayResponseAsync(connection, packet.Sequence, cancellationToken, progress);
        }
        catch (BackendCapacityException)
        {
            // Pool saturation, not a backend outage: must not feed the failover trigger.
            throw;
        }
        catch (MySqlBackendException) when (connection is not null)
        {
            if (pooled) _pool.Discard(connection!, endpoint.ConnectionId);
            // 节点故障时同批空闲连接通常也已失效，直接清空避免后续请求继续命中。
            _pool.Invalidate(endpoint.ConnectionId);
            _health.RecordFailure(endpoint.ConnectionId, config.ProbeIntervalSec);
            if (gatedWrite && !_runtime.IsSwitching(ProjectId))
                _writeFailures.RecordWriteFailure(ProjectId);
            // 从库连接类失败：按配置剔除并回退主库执行，避免读请求直接失败（设计 8.7）。
            if (decision.Target == "slave" && config.RemoveFailedSlave && config.Master is not null)
            {
                var fallback = await TryFallbackToMasterAsync(sql, packet, config, analysis, stopwatch, cancellationToken);
                if (fallback is not null) return;
            }
            throw;
        }
        catch (MySqlBackendException)
        {
            // Auth/protocol failure while acquiring: a configuration problem, not a master outage.
            throw;
        }
        catch (Exception ex) when (connection is null && IsBackendConnectivityFailure(ex, cancellationToken))
        {
            // 后端未建立（拒绝/超时）：主库视为真实故障信号；从库则立即回退主库，避免读请求失败（设计 8.7）。
            _pool.Invalidate(endpoint.ConnectionId);
            _health.RecordFailure(endpoint.ConnectionId, config.ProbeIntervalSec);
            if (gatedWrite && !_runtime.IsSwitching(ProjectId))
                _writeFailures.RecordWriteFailure(ProjectId);
            if (decision.Target == "slave" && config.RemoveFailedSlave && config.Master is not null)
            {
                var fallback = await TryFallbackToMasterAsync(sql, packet, config, analysis, stopwatch, cancellationToken);
                if (fallback is not null) return;
            }
            throw;
        }
        catch (Exception ex) when (connection is not null && !progress.Started &&
                                   IsBackendConnectivityFailure(ex, cancellationToken))
        {
            // 连接已建立但发送/读取阶段断开：只要还没向客户端写任何字节，读请求改投主库仍是安全的（设计 8.7）。
            if (pooled) _pool.Discard(connection!, endpoint.ConnectionId);
            else DropDedicated(endpoint.ConnectionId);
            _pool.Invalidate(endpoint.ConnectionId);
            _health.RecordFailure(endpoint.ConnectionId, config.ProbeIntervalSec);
            if (decision.Target == "slave" && config.RemoveFailedSlave && config.Master is not null)
            {
                var fallback = await TryFallbackToMasterAsync(sql, packet, config, analysis, stopwatch, cancellationToken);
                if (fallback is not null) return;
            }
            throw;
        }
        catch
        {
            if (connection is not null && pooled) _pool.Discard(connection, endpoint.ConnectionId);
            throw;
        }
        finally
        {
            // 任何异常路径都必须释放写门，否则 WaitForWritesAsync 会一直等到超时（设计 8.11）。
            if (writeEntered) _runtime.ExitWrite(ProjectId);
        }

        _health.RecordSuccess(endpoint.ConnectionId);
        if (gatedWrite) _writeFailures.RecordWriteSuccess(ProjectId);
        stopwatch.Stop();

        if (pooled)
            await _pool.ReturnAsync(connection, endpoint, CleanForPool(outcome, startedPinned));

        ApplyOutcome(outcome, analysis, startedPinned);
        RecordAudit(sql, decision, analysis, (int)stopwatch.ElapsedMilliseconds, outcome.Success,
            outcome.ErrorCode == 0 ? null : outcome.ErrorCode, outcome.ErrorMessage, endpoint);

        // 临时表在会话结束前一直存在：后续语句必须继续命中同一后端，否则会报 table doesn't exist。
        if (outcome.Success && (analysis.IsStateful || temporaryTable)) Stateful = true;

        if (StartsWithKeyword(sql, "USE") && outcome.Success)
        {
            var newDb = ExtractUseDatabase(sql);
            if (!string.IsNullOrEmpty(newDb)) await SwitchDatabaseAsync(newDb, keepMaster: true);
        }
    }

    /// <summary>从库失败时改投主库；回退本身失败只记录健康状态并放弃，不掩盖原始错误。</summary>
    /// <remarks>借出的池连接必须在所有路径归还或丢弃，否则连接级/全局配额会永久泄漏。</remarks>
    private async Task<RelayOutcome?> TryFallbackToMasterAsync(string sql, MySqlPacket packet,
        ProjectConfig config, SqlAnalysis analysis, Stopwatch stopwatch, CancellationToken cancellationToken)
    {
        var master = config.Master;
        if (master is null) return null;
        BackendConnection? connection = null;
        try
        {
            var decision = new RoutingDecision("master", master.ConnectionId, "回退主库", analysis.SqlType, "从库不可用，回退主库");
            connection = await AcquireBackendAsync(master, decision, config, false, cancellationToken);
            await connection.SendCommandAsync(CommandType.Query, Encoding.UTF8.GetBytes(sql), cancellationToken);
            var outcome = await RelayResponseAsync(connection, packet.Sequence, cancellationToken);
            await _pool.ReturnAsync(connection, master, CleanForPool(outcome, false));
            connection = null;
            stopwatch.Stop();
            _health.RecordSuccess(master.ConnectionId);
            ApplyOutcome(outcome, analysis, false);
            RecordAudit(sql, decision, analysis, (int)stopwatch.ElapsedMilliseconds, outcome.Success,
                outcome.ErrorCode == 0 ? null : outcome.ErrorCode, outcome.ErrorMessage, master);
            return outcome;
        }
        catch (BackendCapacityException)
        {
            // 容量耗尽不代表主库故障，不能计入熔断（设计 8.7）。
            return null;
        }
        catch (Exception ex) when (ex is not SessionFatalException)
        {
            _health.RecordFailure(master.ConnectionId, config.ProbeIntervalSec);
            return null;
        }
        finally
        {
            if (connection is not null) _pool.Discard(connection, master.ConnectionId);
        }
    }

    /// <summary>写门 + 纪元：先等在途切换结束，再按最新 WriteEpoch 取门；取门后必须复核目标未变（设计 8.11 步骤 3a）。</summary>
    private async Task<(ProjectConfig Config, RoutingDecision Decision, ConnectionEndpoint Endpoint)?> BeginMasterWriteAsync(
        string sql, CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(5);
        while (true)
        {
            var remaining = deadline - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero ||
                !await _runtime.WaitForSwitchAsync(ProjectId, remaining, cancellationToken))
                throw new SessionFatalException(2013, "HY000", "Lost connection to MySQL server during query");

            var epoch = _runtime.WriteEpoch(ProjectId);
            if (epoch != _writeEpoch)
            {
                _writeEpoch = epoch;
                ResetMasterConnection();
            }

            var config = await RequireConfigAsync(cancellationToken);
            var master = config.Master;
            _masterConnectionId = master?.ConnectionId;
            if (master is null) return null;

            var decision = new RoutingDecision("master", master.ConnectionId, "写请求", "write", "写请求强制主库");
            if (_runtime.TryEnterWrite(ProjectId, _writeEpoch))
                return (config, decision, master);
        }
    }

    /// <summary>Drops the dedicated session bound to the previous master after a write switch (design 8.11).</summary>
    private void ResetMasterConnection()
    {
        if (_masterConnectionId is not { } masterId) return;
        if (_dedicated.Remove(masterId, out var connection))
        {
            _ = connection.DisposeAsync();
            _pool.Discard(connection, masterId);
        }
        foreach (var statement in _statements.Values.Where(s => s.ConnectionId == masterId))
            statement.BackendStatementId = 0;
    }

    /// <summary>池复用判据：仅纯读成功、无事务/状态/语句且状态位仍为 autocommit 的会话可归还（设计 8.10）。</summary>
    private bool CleanForPool(RelayOutcome outcome, bool pinned) =>
        outcome.Success && !pinned && !InTransaction && !AutocommitOff && !Stateful && _statements.Count == 0 &&
        (outcome.Status & StatusFlags.Autocommit) != 0;

    /// <summary>按后端状态位同步事务/autocommit；失败语句不改变状态，避免把仍在事务中的会话误判为已结束（设计 8.8）。</summary>
    private void ApplyOutcome(RelayOutcome outcome, SqlAnalysis analysis, bool pinned)
    {
        // ERR 包没有状态位；失败语句（如死锁回滚、语法错误）不能据此把 InTransaction 清掉。
        // 保守保留事务标记只会让后续语句继续走主库，而错误清除会把事务内读取路由到从库。
        if (outcome.Success)
        {
            // 以服务端状态位为唯一权威：ROLLBACK TO SAVEPOINT / COMMIT AND CHAIN 都仍处于事务中。
            InTransaction = (outcome.Status & StatusFlags.InTrans) != 0;
            if ((outcome.Status & StatusFlags.Autocommit) != 0) AutocommitOff = false;
            if (analysis.AutocommitOff) AutocommitOff = true;
            if (analysis.AutocommitOn) AutocommitOff = false;
        }
        _lastActivity = DateTimeOffset.UtcNow;
    }

    // The handshake database is the routing key (project name); until USE/COM_INIT_DB it is not a real schema (design 8.5.5).
    /// <summary>选后端默认库：连接配置了 Database 且尚未 USE 其它库时用它，否则沿用当前库。</summary>
    private string ResolveBackendDatabase(ConnectionEndpoint endpoint)
    {
        if (string.IsNullOrEmpty(endpoint.Database)) return CurrentDatabase;
        return string.Equals(CurrentDatabase, _projectDatabase, StringComparison.OrdinalIgnoreCase)
            ? endpoint.Database
            : CurrentDatabase;
    }

    /// <summary>取后端会话：需粘滞（事务/状态/语句）用专用会话，否则走池；纪元变化先失效该连接的旧会话（设计 8.10）。</summary>
    private async Task<BackendConnection> AcquireBackendAsync(ConnectionEndpoint endpoint, RoutingDecision decision,
        ProjectConfig config, bool pin, CancellationToken cancellationToken)
    {
        if (config.Master?.ConnectionId == endpoint.ConnectionId)
            _masterConnectionId = endpoint.ConnectionId;

        if (_runtime.ConnectionEpoch(endpoint.ConnectionId) != endpoint.Epoch)
        {
            DropDedicated(endpoint.ConnectionId);
            _pool.Invalidate(endpoint.ConnectionId);
        }

        if (pin || _dedicated.ContainsKey(endpoint.ConnectionId) || _statements.Values.Any(s => s.ConnectionId == endpoint.ConnectionId))
            return await GetDedicatedAsync(endpoint, cancellationToken);

        var master = config.Master;
        if (InTransaction && master is not null)
            return await GetDedicatedAsync(master, cancellationToken);

        return await _pool.AcquireAsync(endpoint, ResolveBackendDatabase(endpoint), cancellationToken);
    }

    /// <summary>每个端点最多一条专用会话，事务与语句 ID 都绑定在它上面（设计 8.8）。</summary>
    private async Task<BackendConnection> GetDedicatedAsync(ConnectionEndpoint endpoint, CancellationToken cancellationToken)
    {
        if (_dedicated.TryGetValue(endpoint.ConnectionId, out var existing)) return existing;
        var connection = await _pool.AcquireAsync(endpoint, ResolveBackendDatabase(endpoint), cancellationToken);
        _dedicated[endpoint.ConnectionId] = connection;
        return connection;
    }

    /// <summary>丢弃专用会话，并把其语句标记为 BackendStatementId=0 以便下次执行时重新 prepare（设计 8.8）。</summary>
    private void DropDedicated(int connectionId)
    {
        foreach (var statement in _statements.Values.Where(s => s.ConnectionId == connectionId))
            statement.BackendStatementId = 0;
        if (!_dedicated.Remove(connectionId, out var connection)) return;
        _ = connection.DisposeAsync();
        _pool.Discard(connection, connectionId);
    }

    /// <summary>COM_INIT_DB 只切当前库、不切项目；固定转发到主库专用会话（设计 8.6）。</summary>
    private async Task HandleInitDbAsync(MySqlPacket packet, CancellationToken cancellationToken)
    {
        var database = Encoding.UTF8.GetString(packet.Payload, 1, packet.Payload.Length - 1);
        var config = await RequireConfigAsync(cancellationToken);
        var master = config.Master ?? throw new SessionFatalException(2013, "HY000", "代理未配置主库连接");
        _masterConnectionId = master.ConnectionId;
        var connection = await GetDedicatedAsync(master, cancellationToken);
        if (await connection.InitDatabaseAsync(database, cancellationToken))
        {
            await SwitchDatabaseAsync(database, keepMaster: true);
            await SendOkAsync((byte)(packet.Sequence + 1), StatusFlags.Autocommit, cancellationToken);
        }
        else
        {
            await SendErrorAsync(1049, "42000", $"Unknown database '{Clip(database, 64)}'", (byte)(packet.Sequence + 1), cancellationToken);
        }
    }

    /// <summary>切库后关闭除主库外的专用会话，避免它们停留在旧库；主库会话保留以免无谓重连。</summary>
    private async Task SwitchDatabaseAsync(string database, bool keepMaster)
    {
        CurrentDatabase = database;
        var masterId = keepMaster
            ? (await _configProvider.GetAsync(ProjectId, CancellationToken.None))?.Master?.ConnectionId
            : null;
        foreach (var connectionId in _dedicated.Keys.ToArray())
        {
            if (connectionId == masterId) continue;
            // 必须走 DropDedicated：它会同时把该节点上的预处理语句标记为失效，否则旧语句 ID 会被发到新会话。
            DropDedicated(connectionId);
        }
    }

    /// <summary>COM_FIELD_LIST 仅兼容旧客户端，固定走主库而不是按 SQL 路由（设计 8.6）。</summary>
    private async Task HandleFieldListAsync(MySqlPacket packet, CancellationToken cancellationToken)
    {
        var config = await RequireConfigAsync(cancellationToken);
        var master = config.Master ?? throw new SessionFatalException(2013, "HY000", "代理未配置主库连接");
        var connection = await GetDedicatedAsync(master, cancellationToken);
        await connection.SendCommandAsync(CommandType.FieldList, packet.Payload.AsMemory(1), cancellationToken);
        await RelayUntilTerminatorAsync(connection, packet.Sequence, cancellationToken);
    }

    /// <summary>COM_STMT_PREPARE：分类选节点、后端 prepare 后把语句 ID 重写为客户端 ID，列/参数定义原样转发（设计 8.8）。</summary>
    private async Task HandlePrepareAsync(MySqlPacket packet, CancellationToken cancellationToken)
    {
        if (_statements.Count >= 1024)
        {
            await SendErrorAsync(1461, "42000", "Can't create more than max_prepared_stmt_count statements", (byte)(packet.Sequence + 1), cancellationToken);
            return;
        }

        var sql = Encoding.UTF8.GetString(packet.Payload, 1, packet.Payload.Length - 1);
        var config = await RequireConfigAsync(cancellationToken);
        var decision = Decide(sql, config);
        var analysis = SqlClassifier.Analyze(sql);
        var endpoint = ResolveEndpoint(config, decision);
        if (endpoint is null)
        {
            await SendErrorAsync(2013, "HY000", "代理未配置可用的主库连接", (byte)(packet.Sequence + 1), cancellationToken);
            return;
        }
        if (config.Master?.ConnectionId == endpoint.ConnectionId)
            _masterConnectionId = endpoint.ConnectionId;

        BackendConnection connection;
        try
        {
            connection = await GetDedicatedAsync(endpoint, cancellationToken);
        }
        catch (Exception ex) when (IsBackendConnectivityFailure(ex, cancellationToken))
        {
            _pool.Invalidate(endpoint.ConnectionId);
            _health.RecordFailure(endpoint.ConnectionId, config.ProbeIntervalSec);
            // 从库不可用：改在主库 prepare，语句随后固定走主库（设计 8.7 / 8.8）。
            if (decision.Target != "slave" || !config.RemoveFailedSlave || config.Master is not { } master)
                throw;
            endpoint = master;
            decision = new RoutingDecision("master", master.ConnectionId, "回退主库", analysis.SqlType, "从库不可用，回退主库");
            _masterConnectionId = master.ConnectionId;
            connection = await GetDedicatedAsync(master, cancellationToken);
        }

        await connection.SendCommandAsync(CommandType.StmtPrepare, Encoding.UTF8.GetBytes(sql), cancellationToken);

        var first = await connection.ReadPacketAsync(_settings.Current.MaxPacketBytes, cancellationToken);
        if (first.Payload.Length == 0 || first.Payload[0] == MySqlPackets.HeaderErr)
        {
            await WritePacketAsync(first, cancellationToken);
            return;
        }
        if (first.Payload[0] != MySqlPackets.HeaderOk || first.Payload.Length < 9)
        {
            await WritePacketAsync(first, cancellationToken);
            return;
        }

        var backEndStatementId = (int)BinaryPrimitives.ReadUInt32LittleEndian(first.Payload.AsSpan(1));
        var numColumns = BinaryPrimitives.ReadUInt16LittleEndian(first.Payload.AsSpan(5));
        var numParams = BinaryPrimitives.ReadUInt16LittleEndian(first.Payload.AsSpan(7));
        var clientStatementId = AllocateStatementId();

        // 只替换语句 ID，列数与参数数保持不变，客户端拿到的仍是它自己的 ID（设计 8.8）。
        var rewritten = (byte[])first.Payload.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(rewritten.AsSpan(1), (uint)clientStatementId);
        var sequence = await WriteAsync((byte)(packet.Sequence + 1), rewritten, cancellationToken);

        sequence = await RelayDefinitionsAsync(connection, numParams, sequence, cancellationToken);
        sequence = await RelayDefinitionsAsync(connection, numColumns, sequence, cancellationToken);

        _statements[clientStatementId] = new PreparedStatement
        {
            ClientStatementId = clientStatementId,
            Sql = sql,
            ConnectionId = endpoint.ConnectionId,
            BackendStatementId = backEndStatementId,
            TargetRole = decision.Target,
            TargetName = endpoint.Name,
            SqlType = analysis.SqlType,
            IsRead = analysis.IsRead,
            AnalysisKeyword = analysis.FirstKeyword
        };
    }

    /// <summary>转发 prepare 的参数/列定义；DEPRECATE_EOF 客户端不发送元数据终止包（设计 8.9）。</summary>
    /// <remarks>MySQL 仅在数量大于 0 时才发送定义和终止包；数量为 0 时多读一个包会永久阻塞。</remarks>
    private async Task<byte> RelayDefinitionsAsync(BackendConnection connection, int count, byte sequence,
        CancellationToken cancellationToken)
    {
        if (count <= 0) return sequence;
        for (var i = 0; i < count; i++)
        {
            var definition = await connection.ReadPacketAsync(_settings.Current.MaxPacketBytes, cancellationToken);
            sequence = await WriteAsync(sequence, definition.Payload, cancellationToken);
        }
        var terminator = await connection.ReadPacketAsync(_settings.Current.MaxPacketBytes, cancellationToken);
        if (!_clientDeprecateEof)
            sequence = await WriteAsync(sequence, terminator.Payload, cancellationToken);
        return sequence;
    }

    /// <summary>COM_STMT_EXECUTE：查映射、必要时在新后端重新 prepare，重写语句 ID 后转发；失败不自动重试（设计 8.8）。</summary>
    private async Task HandleExecuteAsync(MySqlPacket packet, CancellationToken cancellationToken)
    {
        if (packet.Payload.Length < 5)
        {
            await SendErrorAsync(1047, "08S01", UnknownCommandMessage, (byte)(packet.Sequence + 1), cancellationToken);
            return;
        }
        var clientStatementId = (int)BinaryPrimitives.ReadUInt32LittleEndian(packet.Payload.AsSpan(1));
        if (!_statements.TryGetValue(clientStatementId, out var statement))
        {
            await SendErrorAsync(1243, "HY000", "Unknown prepared statement handler given to mysqld_stmt_execute", (byte)(packet.Sequence + 1), cancellationToken);
            return;
        }

        // 预处理语句按 prepare 时的分类决定是否走写门，避免执行期重新分类产生分歧（设计 8.8）。
        var gatedWrite = !statement.IsRead;
        var writeEntered = false;
        var analysis = SqlClassifier.Analyze(statement.Sql);
        try
        {
            ProjectConfig config;
            RoutingDecision decision;
            ConnectionEndpoint? endpoint;
            if (gatedWrite)
            {
                var target = await BeginMasterWriteAsync(statement.Sql, cancellationToken);
                if (target is null)
                {
                    await SendErrorAsync(2013, "HY000", "代理未配置可用的主库连接", (byte)(packet.Sequence + 1), cancellationToken);
                    return;
                }
                config = target.Value.Config;
                endpoint = target.Value.Endpoint;
                writeEntered = true;
                decision = new RoutingDecision("master", endpoint.ConnectionId, "写请求", "write", "写请求强制主库");
            }
            else
            {
                config = await RequireConfigAsync(cancellationToken);
                // 先按当前会话状态重新决策：进入事务/autocommit=0/状态化后，即使是读语句也必须回主库。
                decision = Decide(statement.Sql, config);
                if (!statement.IsRead || statement.TargetRole == "master" ||
                    InTransaction || AutocommitOff || Stateful)
                {
                    var master = config.Master;
                    if (master is null)
                    {
                        await SendErrorAsync(2013, "HY000", "代理未配置可用的主库连接", (byte)(packet.Sequence + 1), cancellationToken);
                        return;
                    }
                    decision = new RoutingDecision("master", master.ConnectionId, decision.RuleName, analysis.SqlType,
                        "会话状态要求主库");
                    endpoint = master;
                }
                else
                {
                    // 读语句沿用 prepare 时的从库选择；该节点被停用/删除时才重新路由。
                    var pinned = config.Slaves.FirstOrDefault(s => s.ConnectionId == statement.ConnectionId && s.Enabled);
                    endpoint = pinned is not null
                        ? pinned
                        : ResolveEndpoint(config, decision);
                    if (endpoint is null)
                    {
                        await SendErrorAsync(2013, "HY000", "代理未配置可用的主库连接", (byte)(packet.Sequence + 1), cancellationToken);
                        return;
                    }
                    decision = decision with { Target = "slave", ConnectionId = endpoint.ConnectionId };
                }
                if (config.Master?.ConnectionId == endpoint.ConnectionId)
                    _masterConnectionId = endpoint.ConnectionId;
            }

            // 目标节点与 prepare 时不同（故障转移/从库被剔除/事务重新粘主）：语句 ID 不跨节点复用，重新 prepare。
            if (endpoint.ConnectionId != statement.ConnectionId)
            {
                statement.ConnectionId = endpoint.ConnectionId;
                statement.TargetRole = decision.Target;
                statement.TargetName = endpoint.Name;
                statement.BackendStatementId = 0;
            }

            BackendConnection connection;
            try
            {
                connection = await GetDedicatedAsync(endpoint, cancellationToken);
            }
            catch (Exception ex) when (IsBackendConnectivityFailure(ex, cancellationToken))
            {
                // 后端未建立（拒绝/超时）：主库视为真实故障信号；读语句在从库失败则改投主库。
                _pool.Invalidate(endpoint.ConnectionId);
                _health.RecordFailure(endpoint.ConnectionId, config.ProbeIntervalSec);
                if (gatedWrite && !_runtime.IsSwitching(ProjectId))
                    _writeFailures.RecordWriteFailure(ProjectId);
                if (gatedWrite || decision.Target != "slave" || !config.RemoveFailedSlave ||
                    config.Master is not { } master)
                    throw;

                // 尚未向客户端发送任何响应，改投主库并重新 prepare 不会重复执行（设计 8.7）。
                endpoint = master;
                decision = new RoutingDecision("master", master.ConnectionId, "回退主库", analysis.SqlType, "从库不可用，回退主库");
                _masterConnectionId = master.ConnectionId;
                statement.TargetRole = "master";
                statement.TargetName = master.Name;
                statement.ConnectionId = master.ConnectionId;
                statement.BackendStatementId = 0;
                connection = await GetDedicatedAsync(master, cancellationToken);
            }
            // 后端语句已失效（节点故障/切换）：按原 SQL 重新 prepare，并丢弃定义包（客户端已持有旧定义）。
            if (!IsBackendStatementAlive(statement))
            {
                await connection.SendCommandAsync(CommandType.StmtPrepare, Encoding.UTF8.GetBytes(statement.Sql), cancellationToken);
                var prepare = await connection.ReadPacketAsync(_settings.Current.MaxPacketBytes, cancellationToken);
                if (prepare.Payload.Length < 9 || prepare.Payload[0] != MySqlPackets.HeaderOk)
                {
                    await SendErrorAsync(1243, "HY000", "Prepared statement is no longer valid", (byte)(packet.Sequence + 1), cancellationToken);
                    return;
                }
                statement.BackendStatementId = (int)BinaryPrimitives.ReadUInt32LittleEndian(prepare.Payload.AsSpan(1));
                var columns = BinaryPrimitives.ReadUInt16LittleEndian(prepare.Payload.AsSpan(5));
                var parameters = BinaryPrimitives.ReadUInt16LittleEndian(prepare.Payload.AsSpan(7));
                await ConsumeDefinitionsAsync(connection, parameters, cancellationToken);
                await ConsumeDefinitionsAsync(connection, columns, cancellationToken);
            }

            var rewritten = (byte[])packet.Payload.Clone();
            BinaryPrimitives.WriteUInt32LittleEndian(rewritten.AsSpan(1), (uint)statement.BackendStatementId);
            var stopwatch = Stopwatch.StartNew();
            RelayOutcome outcome;
            try
            {
                await connection.SendCommandAsync(CommandType.StmtExecute, rewritten.AsMemory(1), cancellationToken);
                outcome = await RelayResponseAsync(connection, packet.Sequence, cancellationToken);
            }
            catch (MySqlBackendException)
            {
                DropDedicated(statement.ConnectionId);
                _health.RecordFailure(statement.ConnectionId, config.ProbeIntervalSec);
                if (gatedWrite && !_runtime.IsSwitching(ProjectId))
                    _writeFailures.RecordWriteFailure(ProjectId);
                throw;
            }
            catch (Exception ex) when (IsBackendConnectivityFailure(ex, cancellationToken))
            {
                // Connection dropped mid-statement: same outage signal as a backend error.
                DropDedicated(statement.ConnectionId);
                _health.RecordFailure(statement.ConnectionId, config.ProbeIntervalSec);
                if (gatedWrite && !_runtime.IsSwitching(ProjectId))
                    _writeFailures.RecordWriteFailure(ProjectId);
                throw;
            }
            stopwatch.Stop();
            _health.RecordSuccess(endpoint.ConnectionId);
            if (gatedWrite) _writeFailures.RecordWriteSuccess(ProjectId);
            ApplyOutcome(outcome, analysis, false);
            // 预处理语句若创建了临时表，后续命令同样必须粘在本会话的主库连接上。
            if (outcome.Success && statement.Sql.Contains("TEMPORARY", StringComparison.OrdinalIgnoreCase))
                Stateful = true;
            RecordAudit(statement.Sql, decision, analysis, (int)stopwatch.ElapsedMilliseconds, outcome.Success,
                outcome.ErrorCode == 0 ? null : outcome.ErrorCode, outcome.ErrorMessage, endpoint);
        }
        finally
        {
            // 与 COM_QUERY 相同：写门必须在所有返回路径释放（设计 8.11）。
            if (writeEntered) _runtime.ExitWrite(ProjectId);
        }
    }

    private static bool IsBackendStatementAlive(PreparedStatement statement) =>
        statement.BackendStatementId > 0;

    /// <summary>只有建连/传输类失败才算“主库真实不可用”；认证、协议与容量异常不计入故障判定（设计 8.11 / 14.7）。</summary>
    private static bool IsBackendConnectivityFailure(Exception ex, CancellationToken cancellationToken) =>
        !cancellationToken.IsCancellationRequested &&
        ex is SocketException or IOException or TimeoutException or OperationCanceledException;

    /// <summary>重新 prepare 后静默读掉参数/列定义及终止包，避免污染后续响应流。</summary>
    private async Task ConsumeDefinitionsAsync(BackendConnection connection, int count, CancellationToken cancellationToken)
    {
        // 数量为 0 时服务端不发送任何定义包（也没有终止包），多读会与下一条响应争抢字节流。
        if (count <= 0) return;
        for (var i = 0; i < count; i++)
            await connection.ReadPacketAsync(_settings.Current.MaxPacketBytes, cancellationToken);
        await connection.ReadPacketAsync(_settings.Current.MaxPacketBytes, cancellationToken);
    }

    /// <summary>COM_STMT_SEND_LONG_DATA 转发到语句所属后端且不回包；语句已失效时静默丢弃（设计 8.6）。</summary>
    private async Task HandleSendLongDataAsync(MySqlPacket packet, CancellationToken cancellationToken)
    {
        if (packet.Payload.Length < 5) return;
        var clientStatementId = (int)BinaryPrimitives.ReadUInt32LittleEndian(packet.Payload.AsSpan(1));
        if (!_statements.TryGetValue(clientStatementId, out var statement)) return;
        if (statement.BackendStatementId <= 0) return;
        if (!_dedicated.TryGetValue(statement.ConnectionId, out var connection)) return;
        var rewritten = (byte[])packet.Payload.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(rewritten.AsSpan(1), (uint)statement.BackendStatementId);
        await connection.SendCommandAsync(CommandType.StmtSendLongData, rewritten.AsMemory(1), cancellationToken);
    }

    /// <summary>COM_STMT_CLOSE：删除映射并转发关闭；该命令本身没有响应包（设计 8.6 / 8.8）。</summary>
    private async Task HandleStmtCloseAsync(MySqlPacket packet)
    {
        if (packet.Payload.Length < 5) return;
        var clientStatementId = (int)BinaryPrimitives.ReadUInt32LittleEndian(packet.Payload.AsSpan(1));
        if (!_statements.Remove(clientStatementId, out var statement)) return;
        if (statement.BackendStatementId <= 0) return;
        if (_dedicated.TryGetValue(statement.ConnectionId, out var connection))
        {
            var rewritten = (byte[])packet.Payload.Clone();
            BinaryPrimitives.WriteUInt32LittleEndian(rewritten.AsSpan(1), (uint)statement.BackendStatementId);
            try
            {
                await connection.SendCommandAsync(CommandType.StmtClose, rewritten.AsMemory(1), CancellationToken.None);
            }
            catch (Exception)
            {
                // Statement already gone with the backend session.
            }
        }
    }

    /// <summary>COM_STMT_RESET / COM_STMT_FETCH：重写语句 ID 后转发；RESET 回 OK，FETCH 转发游标行（设计 8.6）。</summary>
    /// <remarks>即使后端语句已失效也必须回包，否则驱动会一直等待（RESET→OK，FETCH→1243）。</remarks>
    private async Task HandleStmtForwardAsync(MySqlPacket packet, CancellationToken cancellationToken)
    {
        var clientSequence = (byte)(packet.Sequence + 1);
        var isFetch = packet.Payload.Length > 0 && packet.Payload[0] == CommandType.StmtFetch;
        if (packet.Payload.Length < 5)
        {
            await SendErrorAsync(1243, "HY000", "Unknown prepared statement handler", clientSequence, cancellationToken);
            return;
        }
        var clientStatementId = (int)BinaryPrimitives.ReadUInt32LittleEndian(packet.Payload.AsSpan(1));
        // 后端语句不存在时：RESET 语义上是空操作，回 OK；FETCH 必须报语句失效。
        if (!_statements.TryGetValue(clientStatementId, out var statement) ||
            statement.BackendStatementId <= 0 ||
            !_dedicated.TryGetValue(statement.ConnectionId, out var connection))
        {
            if (isFetch)
                await SendErrorAsync(1243, "HY000", "Prepared statement is no longer valid", clientSequence, cancellationToken);
            else
                await SendOkAsync(clientSequence, StatusFlags.Autocommit, cancellationToken);
            return;
        }

        var rewritten = (byte[])packet.Payload.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(rewritten.AsSpan(1), (uint)statement.BackendStatementId);
        await connection.SendCommandAsync(packet.Payload[0], rewritten.AsMemory(1), cancellationToken);
        if (isFetch)
            await RelayStmtFetchAsync(connection, packet.Sequence, cancellationToken);
        else
            await RelayResponseAsync(connection, packet.Sequence, cancellationToken);
    }

    /// <summary>COM_STMT_FETCH 的响应是“二进制行 + EOF”，没有列数包头，不能复用普通结果集中继。</summary>
    private async Task RelayStmtFetchAsync(BackendConnection connection, byte clientSequence,
        CancellationToken cancellationToken)
    {
        var sequence = (byte)(clientSequence + 1);
        while (true)
        {
            var packet = await connection.ReadPacketAsync(_settings.Current.MaxPacketBytes, cancellationToken);
            var payload = packet.Payload;
            if (payload.Length > 0 && payload[0] == MySqlPackets.HeaderErr)
            {
                await WriteAsync(sequence, payload, cancellationToken);
                return;
            }
            // 后端未宣告 CLIENT_DEPRECATE_EOF，终止包固定是 0xFE EOF；行数据首字节为 0x00，不能按状态包解析。
            if (MySqlPackets.IsEof(payload))
            {
                await WriteAsync(sequence, _clientDeprecateEof ? MySqlPackets.EofToOk(packet) : payload,
                    cancellationToken);
                return;
            }
            sequence = await WriteAsync(sequence, payload, cancellationToken);
        }
    }

    /// <summary>COM_SET_OPTION 只接受关闭多语句；DEPRECATE_EOF 客户端回 OK，否则回 EOF（设计 8.6）。</summary>
    private async Task HandleSetOptionAsync(MySqlPacket packet, CancellationToken cancellationToken)
    {
        var seq = (byte)(packet.Sequence + 1);
        // 选项 0 = MULTI_STATEMENTS_ON：代理未向后端宣告该能力，打开它会让后续分号语句行为不确定。
        if (packet.Payload.Length >= 3 && BinaryPrimitives.ReadUInt16LittleEndian(packet.Payload.AsSpan(1)) == 0)
        {
            await SendErrorAsync(1047, "08S01", "Unknown command", seq, cancellationToken);
            return;
        }
        if (_clientDeprecateEof)
            await SendOkAsync(seq, StatusFlags.Autocommit, cancellationToken);
        else
            await WriteAsync(seq, MySqlPackets.BuildEof(StatusFlags.Autocommit), cancellationToken);
    }

    /// <summary>COM_RESET_CONNECTION：关闭全部后端会话并清空事务/状态/语句映射，回到干净会话（设计 8.6）。</summary>
    private async Task HandleResetConnectionAsync(MySqlPacket packet, CancellationToken cancellationToken)
    {
        foreach (var (connectionId, connection) in _dedicated.ToArray())
        {
            _dedicated.Remove(connectionId);
            await connection.DisposeAsync();
            _pool.Discard(connection, connectionId);
        }
        _statements.Clear();
        InTransaction = false;
        AutocommitOff = false;
        Stateful = false;
        await SendOkAsync((byte)(packet.Sequence + 1), StatusFlags.Autocommit, cancellationToken);
    }

    /// <summary>转发结果摘要：是否成功、错误号/消息与终止包状态位，供审计和池清洁判定复用。</summary>
    private sealed record RelayOutcome(bool Success, int ErrorCode, string ErrorMessage, ushort Status);

    /// <summary>流式转发的进度标记：Started=true 表示已向客户端写出字节，此时不能再重试到其他节点。</summary>
    private sealed class RelayProgress
    {
        public bool Started { get; set; }
    }

    /// <summary>流式转发结果集：序号连续、支持多结果，并按 CLIENT_DEPRECATE_EOF 双向适配终止包（设计 8.9）。</summary>
    /// <remarks>
    /// 后端连接未宣告 CLIENT_DEPRECATE_EOF，因此服务端终止包始终是 0xFE EOF；
    /// 不能把“首字节 0x00 且长度较短”的包当作 OK，否则单列小行（如 SELECT 0）会被误判为终止包并吞掉。
    /// </remarks>
    private async Task<RelayOutcome> RelayResponseAsync(BackendConnection connection, byte clientSequence,
        CancellationToken cancellationToken, RelayProgress? progress = null)
    {
        var sequence = (byte)(clientSequence + 1);
        var more = true;
        var success = true;
        var errorCode = 0;
        var errorMessage = "";
        ushort status = 0;

        async Task<byte> Send(byte seq, byte[] data)
        {
            if (progress is not null) progress.Started = true;
            return await WriteAsync(seq, data, cancellationToken);
        }

        while (more)
        {
            var first = await connection.ReadPacketAsync(_settings.Current.MaxPacketBytes, cancellationToken);
            var payload = first.Payload;
            if (payload.Length == 0)
            {
                await Send(sequence, payload);
                return new RelayOutcome(true, 0, "", status);
            }

            if (payload[0] == MySqlPackets.HeaderErr)
            {
                var (code, message) = MySqlPackets.ParseError(payload);
                await Send(sequence, payload);
                return new RelayOutcome(false, code, message, status);
            }

            if (payload[0] == MySqlPackets.HeaderOk)
            {
                status = MySqlPackets.ParseTerminatorStatus(payload);
                sequence = await Send(sequence, payload);
                more = (status & StatusFlags.MoreResults) != 0;
                continue;
            }

            // 代理未宣告 CLIENT_LOCAL_FILES，客户端仍发起 LOAD DATA LOCAL 时按 1148 拒绝（设计 8.9）。
            if (payload[0] == MySqlPackets.HeaderLocalInfile)
            {
                await Send(sequence, MySqlPackets.BuildErr(1148, "42000", "The used command is not allowed"));
                return new RelayOutcome(false, 1148, "The used command is not allowed", status);
            }

            var index = 0;
            var columnCount = (int)MySqlPackets.ReadLengthEncoded(payload, ref index);
            sequence = await Send(sequence, payload);

            for (var i = 0; i < columnCount; i++)
            {
                var definition = await connection.ReadPacketAsync(_settings.Current.MaxPacketBytes, cancellationToken);
                sequence = await Send(sequence, definition.Payload);
            }

            var headerTerminator = await connection.ReadPacketAsync(_settings.Current.MaxPacketBytes, cancellationToken);
            status = MySqlPackets.ParseTerminatorStatus(headerTerminator.Payload);
            // CLIENT_DEPRECATE_EOF clients expect no metadata terminator at all (design 8.5 protocol handling).
            if (!_clientDeprecateEof)
                sequence = await Send(sequence, headerTerminator.Payload);

            while (true)
            {
                var row = await connection.ReadPacketAsync(_settings.Current.MaxPacketBytes, cancellationToken);
                var rowPayload = row.Payload;
                if (rowPayload.Length > 0 && rowPayload[0] == MySqlPackets.HeaderErr)
                {
                    var (code, message) = MySqlPackets.ParseError(rowPayload);
                    await Send(sequence, rowPayload);
                    return new RelayOutcome(false, code, message, status);
                }
                // 只有 EOF 才是行终止；错误包与二进制/文本行都以各自首字节区分（0x00 也可能是数据行）。
                if (MySqlPackets.IsEof(rowPayload))
                {
                    status = MySqlPackets.ParseTerminatorStatus(rowPayload);
                    await Send(sequence, _clientDeprecateEof ? MySqlPackets.EofToOk(row) : rowPayload);
                    break;
                }
                sequence = await Send(sequence, rowPayload);
            }

            more = (status & StatusFlags.MoreResults) != 0;
        }

        return new RelayOutcome(success, errorCode, errorMessage, status);
    }

    /// <summary>用于 COM_FIELD_LIST 等无列数包头的结果：逐包转发到 EOF/ERR 终止。</summary>
    private async Task RelayUntilTerminatorAsync(BackendConnection connection, byte clientSequence,
        CancellationToken cancellationToken)
    {
        var sequence = (byte)(clientSequence + 1);
        while (true)
        {
            var packet = await connection.ReadPacketAsync(_settings.Current.MaxPacketBytes, cancellationToken);
            var payload = packet.Payload;
            if (payload.Length > 0 && payload[0] == MySqlPackets.HeaderErr)
            {
                await WriteAsync(sequence, payload, cancellationToken);
                return;
            }
            if (MySqlPackets.IsEof(payload))
            {
                await WriteAsync(sequence, _clientDeprecateEof ? MySqlPackets.EofToOk(packet) : payload, cancellationToken);
                return;
            }
            sequence = await WriteAsync(sequence, payload, cancellationToken);
        }
    }

    /// <summary>写审计与指标；SQL 与错误消息先脱敏，审计异常绝不影响数据面（设计 8.9 / 15.7）。</summary>
    private void RecordAudit(string sql, RoutingDecision decision, SqlAnalysis analysis, int durationMs,
        bool success, int? errorCode, string? errorMessage, ConnectionEndpoint? endpoint)
    {
        try
        {
            _metrics.Record(ProjectId, UserId, endpoint?.ConnectionId, analysis.IsRead, !analysis.IsRead);
            var masked = SqlMasker.Mask(sql);
            _audit.Enqueue(new SqlAuditRecord(
                ProjectId, UserId, Username, ClientIp, endpoint?.ConnectionId,
                decision.Target, endpoint?.Name ?? decision.RuleName,
                analysis.SqlType, masked, SqlMasker.Summary(masked), durationMs, success,
                errorCode, errorMessage is null ? null : SqlMasker.MaskError(errorMessage)));
        }
        catch (Exception)
        {
            // Auditing must never break the data plane.
        }
    }

    /// <summary>分配会话内客户端语句 ID；达到上限后回绕，映射表以字典覆盖为准（设计 8.8）。</summary>
    private int AllocateStatementId()
    {
        var id = _nextStatementId;
        _nextStatementId = _nextStatementId >= int.MaxValue ? 1 : _nextStatementId + 1;
        return id;
    }

    private static bool StartsWithKeyword(string sql, string keyword)
    {
        var stripped = SqlClassifier.StripLeadingComments(sql);
        return stripped.StartsWith(keyword, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>截断客户端可控字符串（库名/用户名）：避免超长握手包把日志和 ERR 包撑爆。</summary>
    private static string Clip(string value, int max) =>
        string.IsNullOrEmpty(value) || value.Length <= max ? value : value[..max];

    /// <summary>从 USE 语句提取目标库名，去掉注释、反引号与分号；非 USE 语句返回 null。</summary>
    private static string? ExtractUseDatabase(string sql)
    {
        var stripped = SqlClassifier.StripLeadingComments(sql).Trim();
        if (!stripped.StartsWith("USE", StringComparison.OrdinalIgnoreCase)) return null;
        var rest = stripped[3..].Trim().Trim('`', ';', ' ');
        var space = rest.IndexOfAny(new[] { ' ', '\t', '\r', '\n' });
        return space > 0 ? rest[..space].Trim('`') : rest;
    }

    private async Task SendOkAsync(byte sequence, ushort status, CancellationToken cancellationToken) =>
        await WriteAsync(sequence, MySqlPackets.BuildOk(status, capability: CapabilityFlags.Protocol41), cancellationToken);

    private async Task SendErrorAsync(int code, string state, string message, byte sequence, CancellationToken cancellationToken) =>
        await WriteAsync(sequence, MySqlPackets.BuildErr(code, state, message), cancellationToken);

    /// <summary>写串行化：同一会话的多个响应流可能交错，必须锁住整包写入以保持包边界。</summary>
    /// <remarks>返回下一个可用序号（大包被拆成续包时会额外消耗序号），调用方不得自行 +1。</remarks>
    private async Task<byte> WriteAsync(byte sequence, byte[] payload, CancellationToken cancellationToken)
    {
        await _writeLock.WaitAsync(cancellationToken);
        try
        {
            return await MySqlPackets.WriteAsync(_stream, sequence, payload, cancellationToken);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private Task<byte> WritePacketAsync(MySqlPacket packet, CancellationToken cancellationToken) =>
        WriteAsync(packet.Sequence, packet.Payload, cancellationToken);

    /// <summary>补发错误：握手阶段的序号要接续客户端包，命令阶段响应固定从 1 开始（设计 8.2）。</summary>
    private async Task TrySendErrorAsync(int code, string state, string message, CancellationToken cancellationToken)
    {
        try
        {
            // The handshake error must continue the packet sequence; command replies restart at 1.
            var sequence = _handshakeCompleted ? (byte)1 : (byte)(_handshakeLastSequence + 1);
            await SendErrorAsync(code, state, message, sequence, cancellationToken);
        }
        catch (Exception)
        {
            // Connection already closed.
        }
    }

    /// <summary>由运行时主动终止会话（停用/删除/超限）：尽力回 ERR 后关闭 socket 并取消命令循环（设计 8.9）。</summary>
    public async Task TerminateAsync(int errorCode, string message, CancellationToken cancellationToken = default)
    {
        if (_closed) return;
        _closed = true;
        try
        {
            await SendErrorAsync(errorCode, errorCode == 1045 ? "28000" : "HY000", message, 1, cancellationToken);
        }
        catch (Exception)
        {
            // Ignore: socket may already be gone.
        }
        finally
        {
            try { _client.Close(); } catch (Exception) { }
            _lifetime?.Cancel();
        }
    }

    /// <summary>会话收尾：注销计数、关闭并丢弃全部专用会话，语句映射随之失效。</summary>
    private async Task CleanupAsync()
    {
        _closed = true;
        _runtime.Unregister(this);
        foreach (var (connectionId, connection) in _dedicated.ToArray())
        {
            _dedicated.Remove(connectionId);
            await connection.DisposeAsync();
            _pool.Discard(connection, connectionId);
        }
        _statements.Clear();
        try { _stream.Dispose(); } catch (Exception) { }
        _client.Dispose();
    }
}
