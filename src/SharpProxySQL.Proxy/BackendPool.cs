using System.Collections.Concurrent;

namespace SharpProxySQL.Proxy;

/// <summary>代理运行参数快照，默认值与设计 8.12 的限制表一致，可由全局设置热更新。</summary>
public sealed class ProxyRuntimeSettings
{
    public int Port { get; set; } = 33060;
    public int MaxConnections { get; set; } = 500;
    public int ConnectTimeoutSec { get; set; } = 3;
    public int HandshakeTimeoutSec { get; set; } = 10;
    public int IdleTimeoutSec { get; set; } = 28800;
    public int MaxPacketBytes { get; set; } = 16 * 1024 * 1024;
    public int QueryMaxBytes { get; set; } = 1024 * 1024;
    public int BackendPoolMaxPerConnection { get; set; } = 50;
}

/// <summary>设置的 volatile 容器：整体替换快照，避免读写撕裂，也让运行中的会话即时看到新值。</summary>
public sealed class ProxySettingsProvider
{
    private volatile ProxyRuntimeSettings _current = new();
    public ProxyRuntimeSettings Current
    {
        get => _current;
        set => _current = value;
    }
}

/// <summary>连接配置的已解密运行时快照；Epoch 用于连接被编辑/删除后的会话失效判断（设计 8.9 / 8.10）。</summary>
public sealed record ConnectionEndpoint(
    int ConnectionId,
    string Name,
    string Role,
    string Host,
    int Port,
    string Uid,
    string Password,
    string Database,
    string Charset,
    int MaxConnections,
    bool Enabled,
    long Epoch,
    string ServerVersion);

/// <summary>项目路由拓扑快照（拓扑 + 规则 + 权重），由 ProjectConfigProvider 以 2 秒 TTL 生成。</summary>
public sealed record ProjectConfig(
    int ProjectId,
    string Name,
    bool Enabled,
    bool ProxyEnabled,
    ConnectionEndpoint? Master,
    IReadOnlyList<ConnectionEndpoint> Slaves,
    string Strategy,
    IReadOnlyDictionary<int, int> Weights,
    IReadOnlyList<Core.Routing.RoutingRuleInfo> Rules,
    string GtidMode,
    bool RemoveFailedSlave,
    int ProbeIntervalSec,
    DateTimeOffset LoadedAt);

/// <summary>池键；实现未含 CapabilityFlags，因为代理对后端使用固定能力集（设计 8.10）。</summary>
public readonly record struct BackendKey(int ConnectionId, string Database, string Charset);

/// <summary>
/// Bounded backend pool keyed by (ConnectionId, Database, CapabilityFlags, Charset) per design 8.10.
/// Limits are enforced per ConnectionId (Connections.MaxConnections) and globally (Proxy.MaxConnections).
/// </summary>
public sealed class BackendPool : IAsyncDisposable
{
    private readonly ConcurrentDictionary<BackendKey, ConcurrentStack<BackendConnection>> _idle = new();
    private readonly ConcurrentDictionary<int, int> _perConnection = new();
    private readonly ProxySettingsProvider _settings;
    private int _globalCount;

    public BackendPool(ProxySettingsProvider settings) => _settings = settings;

    /// <summary>优先复用空闲会话（空闲超过 10s 才 ping），否则在双重配额内新建；等待 5s 超时按容量异常返回（设计 8.10）。</summary>
    public async Task<BackendConnection> AcquireAsync(ConnectionEndpoint endpoint, string database, CancellationToken cancellationToken)
    {
        var key = new BackendKey(endpoint.ConnectionId, database, endpoint.Charset);
        var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        while (true)
        {
            if (_idle.TryGetValue(key, out var stack))
            {
                while (stack.TryPop(out var idle))
                {
                    if (!endpoint.Enabled)
                    {
                        await idle.DisposeAsync();
                        Decrement(endpoint.ConnectionId);
                        continue;
                    }
                    if (DateTimeOffset.UtcNow - idle.LastUsedAt > TimeSpan.FromSeconds(10) &&
                        !await idle.PingAsync(cancellationToken))
                    {
                        await idle.DisposeAsync();
                        Decrement(endpoint.ConnectionId);
                        continue;
                    }
                    return idle;
                }
            }

            if (endpoint.Enabled && TryReserve(endpoint))
            {
                try
                {
                    var connection = await BackendConnection.ConnectAsync(
                        endpoint.Host, endpoint.Port, endpoint.Uid, endpoint.Password,
                        database, _settings.Current.ConnectTimeoutSec, cancellationToken);
                    return connection;
                }
                catch
                {
                    Decrement(endpoint.ConnectionId);
                    throw;
                }
            }

            if (DateTimeOffset.UtcNow >= deadline)
                throw new BackendCapacityException("后端连接数已达上限或等待超时");
            await Task.Delay(50, cancellationToken);
        }
    }

    /// <summary>Returns a clean connection to the pool. Unclean sessions are closed (design 8.10).</summary>
    public async Task ReturnAsync(BackendConnection connection, ConnectionEndpoint endpoint, bool clean)
    {
        if (!clean)
        {
            await connection.DisposeAsync();
            Decrement(endpoint.ConnectionId);
            return;
        }

        connection.LastUsedAt = DateTimeOffset.UtcNow;
        if (await connection.ResetAsync(CancellationToken.None))
        {
            var key = new BackendKey(endpoint.ConnectionId, connection.CurrentDatabase, endpoint.Charset);
            _idle.GetOrAdd(key, _ => new ConcurrentStack<BackendConnection>()).Push(connection);
        }
        else
        {
            await connection.DisposeAsync();
            Decrement(endpoint.ConnectionId);
        }
    }

    /// <summary>丢弃连接且不再复用（故障或状态不可判定）；必须同时扣减计数，否则池会假性饱和。</summary>
    public void Discard(BackendConnection connection, int connectionId)
    {
        _ = connection.DisposeAsync();
        Decrement(connectionId);
    }

    /// <summary>连接被编辑/删除（ConnectionEpoch 变化）时清空其全部空闲会话；借出中的由会话自行丢弃（设计 8.10）。</summary>
    public void Invalidate(int connectionId)
    {
        foreach (var (key, stack) in _idle)
        {
            if (key.ConnectionId != connectionId) continue;
            while (stack.TryPop(out var connection))
            {
                _ = connection.DisposeAsync();
                Decrement(connectionId);
            }
        }
    }

    /// <summary>先占连接级配额再占全局配额，任一超限立即回滚，防止计数漂移导致永久饱和。</summary>
    private bool TryReserve(ConnectionEndpoint endpoint)
    {
        var perConnection = _perConnection.AddOrUpdate(endpoint.ConnectionId, 1, (_, value) => value + 1);
        if (perConnection > Math.Max(1, endpoint.MaxConnections))
        {
            // 此时只持有连接级配额，尚未递增全局计数：只能回滚连接级，不能调用 Decrement。
            ReleasePerConnection(endpoint.ConnectionId);
            return false;
        }
        var global = Interlocked.Increment(ref _globalCount);
        if (global > Math.Max(1, _settings.Current.MaxConnections))
        {
            Interlocked.Decrement(ref _globalCount);
            ReleasePerConnection(endpoint.ConnectionId);
            return false;
        }
        return true;
    }

    /// <summary>释放连接级配额；对计数做下限保护，容忍重复丢弃而不出现负数。</summary>
    private void ReleasePerConnection(int connectionId)
    {
        var value = _perConnection.AddOrUpdate(connectionId, 0, (_, current) => current > 0 ? current - 1 : 0);
        if (value == 0) _perConnection.TryRemove(connectionId, out _);
    }

    /// <summary>释放一条已计入全局配额的连接：连接级与全局计数必须同时回滚。</summary>
    private void Decrement(int connectionId)
    {
        ReleasePerConnection(connectionId);
        var global = Interlocked.Decrement(ref _globalCount);
        if (global < 0) Interlocked.Exchange(ref _globalCount, 0);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var stack in _idle.Values)
        {
            while (stack.TryPop(out var connection)) await connection.DisposeAsync();
        }
        _idle.Clear();
        _perConnection.Clear();
        Interlocked.Exchange(ref _globalCount, 0);
    }
}

/// <summary>Circuit breaker for backend connections (design 8.7).</summary>
public sealed class BackendHealthTracker
{
    /// <summary>单节点熔断状态：连续 3 次网络/连接类失败后打开，到期半开放行一次探测（设计 8.7）。</summary>
    private sealed class State
    {
        public int Failures;
        public DateTimeOffset OpenUntil;
        public int ProbeIntervalSec;
    }

    private readonly ConcurrentDictionary<int, State> _states = new();

    /// <summary>熔断打开期间返回 false 以跳过该节点；到期后半开放行一次探测。</summary>
    public bool IsHealthy(int connectionId)
    {
        if (!_states.TryGetValue(connectionId, out var state)) return true;
        lock (state)
        {
            if (state.OpenUntil == default) return true;
            var now = DateTimeOffset.UtcNow;
            if (now < state.OpenUntil) return false;
            // 半开只放行一次探测，并立即重新武装窗口，避免并发请求同时打到故障节点；
            // 探测失败会再次打开，探测成功由 RecordSuccess 清零。
            state.OpenUntil = now.AddSeconds(Math.Max(1, state.ProbeIntervalSec));
            return true;
        }
    }

    /// <summary>探测/请求成功即闭合熔断并清零失败计数。</summary>
    public void RecordSuccess(int connectionId)
    {
        if (!_states.TryGetValue(connectionId, out var state)) return;
        lock (state)
        {
            state.Failures = 0;
            state.OpenUntil = default;
        }
    }

    /// <summary>记录一次失败；SQL 语义错误与 BackendCapacityException 不应调用，避免池饱和误判节点故障（设计 8.7 / 14.7）。</summary>
    public void RecordFailure(int connectionId, int probeIntervalSec)
    {
        var state = _states.GetOrAdd(connectionId, _ => new State());
        lock (state)
        {
            state.ProbeIntervalSec = Math.Max(1, probeIntervalSec);
            state.Failures++;
            if (state.Failures >= 3)
                state.OpenUntil = DateTimeOffset.UtcNow.AddSeconds(state.ProbeIntervalSec);
        }
    }
}
