using System.Collections.Concurrent;

namespace SharpProxySQL.Core.Runtime;

/// <summary>测试连接成功票据，保存连接时据此校验“先测后存”（设计 10.5）。</summary>
public sealed record ConnectionTestTicket(string ServerVersion, int? ServerId, int LatencyMs, DateTimeOffset TestedAt,
    string? Platform = null);

/// <summary>In-memory "test before save" tickets, TTL 10 minutes (design 10.5).</summary>
public sealed class ConnectionTestTicketStore
{
    private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(10);
    // 键包含连接串指纹，改动连接串后旧票据自然失效。
    private readonly ConcurrentDictionary<(int ProjectId, string Fingerprint), ConnectionTestTicket> _tickets = new();

    /// <summary>登记票据；顺带清理过期项，避免长期运行后字典膨胀。</summary>
    public void Put(int projectId, string fingerprint, ConnectionTestTicket ticket)
    {
        Cleanup();
        _tickets[(projectId, fingerprint)] = ticket;
    }

    /// <summary>取票据；过期即移除并返回 null。</summary>
    public ConnectionTestTicket? Get(int projectId, string fingerprint)
    {
        if (!_tickets.TryGetValue((projectId, fingerprint), out var ticket)) return null;
        if (DateTimeOffset.UtcNow - ticket.TestedAt > Ttl)
        {
            _tickets.TryRemove((projectId, fingerprint), out _);
            return null;
        }
        return ticket;
    }

    public void CleanupExpired() => Cleanup();

    private void Cleanup()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var (key, value) in _tickets)
        {
            if (now - value.TestedAt > Ttl) _tickets.TryRemove(key, out _);
        }
    }
}

/// <summary>主库健康探测结果：可连接、read_only 已关闭且确认可写才算健康（设计 13.6）。</summary>
public sealed class MasterHealthSnapshot
{
    /// <summary>SELECT 1 是否成功。</summary>
    public bool SelectOk { get; set; }
    /// <summary>read_only / super_read_only 是否均为关闭。</summary>
    public bool ReadOnlyOff { get; set; }
    /// <summary>综合可写判定，自动故障转移以此为准。</summary>
    public bool Writable { get; set; }
    public DateTimeOffset CheckedAt { get; set; }
    public int ConsecutiveFailures { get; set; }
}

/// <summary>Last master health probe result per project (design 13.6).</summary>
public sealed class MasterHealthState
{
    private readonly ConcurrentDictionary<int, MasterHealthSnapshot> _snapshots = new();

    public void Set(int projectId, MasterHealthSnapshot snapshot) => _snapshots[projectId] = snapshot;

    public MasterHealthSnapshot? Get(int projectId) => _snapshots.TryGetValue(projectId, out var snapshot) ? snapshot : null;

    /// <summary>探测失败计数递增；锁快照对象，避免与 ResetFailure 竞争。</summary>
    public int IncrementFailure(int projectId)
    {
        var snapshot = _snapshots.GetOrAdd(projectId, _ => new MasterHealthSnapshot());
        lock (snapshot) return ++snapshot.ConsecutiveFailures;
    }

    public void ResetFailure(int projectId)
    {
        if (_snapshots.TryGetValue(projectId, out var snapshot))
        {
            lock (snapshot) snapshot.ConsecutiveFailures = 0;
        }
    }
}

/// <summary>2 second TTL cache for replication status snapshots (design 13.1).</summary>
public sealed class ReplicationStatusCache
{
    private static readonly TimeSpan Ttl = TimeSpan.FromSeconds(2);
    private readonly ConcurrentDictionary<int, (DateTimeOffset At, object Payload)> _cache = new();

    /// <summary>命中缓存时才返回；超过 2 秒视为过期，由调用方回源查询。</summary>
    public bool TryGet<T>(int projectId, out T? payload)
    {
        payload = default;
        if (!_cache.TryGetValue(projectId, out var entry)) return false;
        if (DateTimeOffset.UtcNow - entry.At > Ttl) return false;
        // 泛型载荷按实际类型判断，类型不符视为未命中而非抛出。
        if (entry.Payload is T typed)
        {
            payload = typed;
            return true;
        }
        return false;
    }

    public void Set(int projectId, object payload) => _cache[projectId] = (DateTimeOffset.UtcNow, payload);
    public void Invalidate(int projectId) => _cache.TryRemove(projectId, out _);
}

/// <summary>
/// Consecutive write failures toward the master, fed by the data plane.
/// Auto failover uses this signal in addition to the health probe (design 14.7).
/// </summary>
public sealed class MasterFailureTracker
{
    private readonly ConcurrentDictionary<int, int> _failures = new();

    /// <summary>连续失败达到阈值才视为主库不可用；成功一次即清零，避免偶发抖动误判。</summary>
    public void RecordWriteFailure(int projectId) => _failures.AddOrUpdate(projectId, 1, (_, value) => value + 1);

    public void RecordWriteSuccess(int projectId) => _failures.TryRemove(projectId, out _);

    public int Failures(int projectId) => _failures.TryGetValue(projectId, out var value) ? value : 0;

    public void Reset(int projectId) => _failures.TryRemove(projectId, out _);
}
