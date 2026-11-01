using System.Collections.Concurrent;

namespace SharpProxySQL.Core.Runtime;

/// <summary>数据面会话的控制句柄，供控制台踢会话与故障转移断开连接使用。</summary>
public interface IProxySessionControl
{
    long SessionId { get; }
    int ProjectId { get; }
    /// <summary>异步终止会话；实现须幂等，重复调用不得抛异常。</summary>
    Task TerminateAsync(int errorCode, string message, CancellationToken cancellationToken = default);
}

/// <summary>项目切换状态；WriteEpoch 在切换开始/结束/中止时自增，使在途写能识别目标已变。</summary>
public sealed class ProjectSwitchState
{
    public bool Switching;
    /// <summary>写纪元：入队时记录，发送前比对不一致则按新目标重放（设计 8.11 步骤 3a）。</summary>
    public long WriteEpoch;
    public DateTimeOffset SwitchingSince;
    /// <summary>切换完成后的新主库连接 Id，供写路由与报告使用。</summary>
    public int? NewMasterConnectionId;
}

/// <summary>
/// In-memory proxy state shared by the control plane, background jobs and the data plane
/// (design 1.3): listener status, active sessions, epochs and failover switching flags.
/// </summary>
public sealed class ProxyRuntimeState
{
    private readonly ConcurrentDictionary<int, ConcurrentDictionary<long, IProxySessionControl>> _sessions = new();
    // 三类纪元：配置变更后自增，代理侧据此让缓存与会话状态及时失效。
    private readonly ConcurrentDictionary<int, long> _projectEpochs = new();
    private readonly ConcurrentDictionary<int, long> _connectionEpochs = new();
    private readonly ConcurrentDictionary<int, long> _userEpochs = new();
    private readonly ConcurrentDictionary<int, ProjectSwitchState> _switches = new();
    private readonly ConcurrentDictionary<int, int> _writes = new();
    private long _sessionSeq;
    private int _activeConnections;
    private long _startedAtTicks;
    private int _listenerPort;

    public bool ListenerRunning { get; private set; }
    public string ListenerError { get; private set; } = "";

    public DateTimeOffset? StartedAt =>
        Volatile.Read(ref _startedAtTicks) == 0 ? null : new DateTimeOffset(Volatile.Read(ref _startedAtTicks), TimeSpan.Zero);

    public int Port => Volatile.Read(ref _listenerPort);
    public int ActiveConnections => Volatile.Read(ref _activeConnections);

    /// <summary>全局递增的会话 Id，跨项目不重复，供日志与控制台定位。</summary>
    public long NewSessionId() => Interlocked.Increment(ref _sessionSeq);

    /// <summary>监听成功后记录端口与启动时间；ListenerError 清空。</summary>
    public void MarkListenerStarted(int port)
    {
        Volatile.Write(ref _listenerPort, port);
        Volatile.Write(ref _startedAtTicks, DateTimeOffset.UtcNow.UtcTicks);
        ListenerRunning = true;
        ListenerError = "";
    }

    /// <summary>监听停止后清除启动时间，界面据此显示“已停止”而非运行时长。</summary>
    public void MarkListenerStopped(string? error = null)
    {
        ListenerRunning = false;
        ListenerError = error ?? "";
        Volatile.Write(ref _startedAtTicks, 0);
    }

    /// <summary>连接计数用于全局上限判断，必须与 RemoveConnection 配对。</summary>
    public void AddConnection() => Interlocked.Increment(ref _activeConnections);
    public void RemoveConnection() => Interlocked.Decrement(ref _activeConnections);

    /// <summary>会话建立后注册，供踢会话与统计使用；断开时须调用 Unregister。</summary>
    public void Register(IProxySessionControl session)
    {
        var map = _sessions.GetOrAdd(session.ProjectId, _ => new ConcurrentDictionary<long, IProxySessionControl>());
        map[session.SessionId] = session;
    }

    public void Unregister(IProxySessionControl session)
    {
        if (_sessions.TryGetValue(session.ProjectId, out var map)) map.TryRemove(session.SessionId, out _);
    }

    public int ActiveSessions(int projectId) =>
        _sessions.TryGetValue(projectId, out var map) ? map.Count : 0;

    public IReadOnlyCollection<IProxySessionControl> SessionsOf(int projectId) =>
        _sessions.TryGetValue(projectId, out var map) ? map.Values.ToArray() : Array.Empty<IProxySessionControl>();

    /// <summary>逐会话终止项目内连接（停用/删除/配置变更后强制重连）；单个会话失败不影响其他会话。</summary>
    public async Task TerminateProjectAsync(int projectId, int errorCode, string message)
    {
        foreach (var session in SessionsOf(projectId))
        {
            try { await session.TerminateAsync(errorCode, message); }
            catch (Exception) { /* session already gone */ }
        }
    }

    public async Task TerminateAllAsync(int errorCode, string message)
    {
        foreach (var projectId in _sessions.Keys.ToArray())
            await TerminateProjectAsync(projectId, errorCode, message);
    }

    // 纪元只增不减；读取用 GetOrAdd 保证未初始化时返回 0，与首次自增后的 1 可区分。
    public long ProjectEpoch(int projectId) => _projectEpochs.GetOrAdd(projectId, 0);
    public long ConnectionEpoch(int connectionId) => _connectionEpochs.GetOrAdd(connectionId, 0);
    public long UserEpoch(int userId) => _userEpochs.GetOrAdd(userId, 0);

    public long IncrementProjectEpoch(int projectId) => _projectEpochs.AddOrUpdate(projectId, 1, (_, value) => value + 1);
    public long IncrementConnectionEpoch(int connectionId) => _connectionEpochs.AddOrUpdate(connectionId, 1, (_, value) => value + 1);
    public long IncrementUserEpoch(int userId) => _userEpochs.AddOrUpdate(userId, 1, (_, value) => value + 1);

    /// <summary>In-flight write commands, used to wait for the old master to drain (design 14.4 step 1).</summary>
    public void EnterWrite(int projectId) => _writes.AddOrUpdate(projectId, 1, (_, value) => value + 1);
    /// <summary>必须与 EnterWrite 在 finally 中配对，计数下溢时按 0 处理，避免等待永远无法结束。</summary>
    public void ExitWrite(int projectId) => _writes.AddOrUpdate(projectId, 0, (_, value) => value > 0 ? value - 1 : 0);

    /// <summary>
    /// Atomically checks the switch flag and write epoch, then registers an in-flight write
    /// (design 8.11 step 3a / implementation constraint).
    /// </summary>
    public bool TryEnterWrite(int projectId, long expectedEpoch)
    {
        var state = SwitchState(projectId);
        // 检查与计数必须同锁，否则可能在检查通过后、计数前被切换插入。
        lock (state)
        {
            if (state.Switching || state.WriteEpoch != expectedEpoch) return false;
            _writes.AddOrUpdate(projectId, 1, (_, value) => value + 1);
            return true;
        }
    }
    public int WriteInFlight(int projectId) => _writes.TryGetValue(projectId, out var value) ? value : 0;

    /// <summary>轮询等待在途写清零；超时返回 false，调用方继续提升而不强制 KILL。</summary>
    public async Task<bool> WaitForWritesAsync(int projectId, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (WriteInFlight(projectId) > 0)
        {
            if (DateTimeOffset.UtcNow >= deadline) return false;
            await Task.Delay(25, cancellationToken);
        }
        return true;
    }

    /// <summary>取项目切换状态（首次访问时创建）；返回对象可被并发修改，读写需锁 state。</summary>
    public ProjectSwitchState SwitchState(int projectId) =>
        _switches.GetOrAdd(projectId, _ => new ProjectSwitchState());

    public bool IsSwitching(int projectId)
    {
        var state = SwitchState(projectId);
        lock (state) return state.Switching;
    }

    public long WriteEpoch(int projectId)
    {
        var state = SwitchState(projectId);
        lock (state) return state.WriteEpoch;
    }

    /// <summary>进入切换：立即置位并自增纪元，新写被 TryEnterWrite 拒绝。</summary>
    public void BeginSwitch(int projectId)
    {
        var state = SwitchState(projectId);
        lock (state)
        {
            state.Switching = true;
            state.SwitchingSince = DateTimeOffset.UtcNow;
            state.WriteEpoch++;
        }
    }

    /// <summary>切换成功：记录新主库并再次自增纪元，放行写请求。</summary>
    public void CompleteSwitch(int projectId, int newMasterConnectionId)
    {
        var state = SwitchState(projectId);
        lock (state)
        {
            state.NewMasterConnectionId = newMasterConnectionId;
            state.WriteEpoch++;
            state.Switching = false;
        }
    }

    /// <summary>切换中止：同样自增纪元，令按旧目标排队的写重新决策。</summary>
    public void AbortSwitch(int projectId)
    {
        var state = SwitchState(projectId);
        lock (state)
        {
            state.Switching = false;
            state.WriteEpoch++;
        }
    }

    /// <summary>清空所有项目的切换标记；仅在确认没有进行中的转移时调用。</summary>
    public void ResetSwitches()
    {
        _switches.Clear();
    }

    /// <summary>Waits while the project is switching; returns false on timeout (design 8.11 step 3a).</summary>
    public async Task<bool> WaitForSwitchAsync(int projectId, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var state = SwitchState(projectId);
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (Volatile.Read(ref state.Switching))
        {
            if (DateTimeOffset.UtcNow >= deadline) return false;
            await Task.Delay(25, cancellationToken);
        }
        return true;
    }
}
