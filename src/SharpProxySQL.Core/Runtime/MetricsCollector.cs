using System.Collections.Concurrent;

namespace SharpProxySQL.Core.Runtime;

/// <summary>
/// Per-project metrics: 1800 x 1s buckets for QPS (30 min) and 300 x 1s buckets with user/target
/// dictionaries for the 5 minute windows (design 15.5).
/// </summary>
public sealed class MetricsCollector
{
    private const int QpsBuckets = 1800;
    private const int WindowBuckets = 300;

    /// <summary>单项目的环形桶集合；数组按秒取模复用，Second 用于识别槽位是否过期。</summary>
    private sealed class ProjectMetrics
    {
        public readonly long[] Total = new long[QpsBuckets];
        public readonly long[] Write = new long[QpsBuckets];
        public readonly long[] Read = new long[QpsBuckets];
        public readonly long[] Seconds = new long[QpsBuckets];
        public readonly object Sync = new();
        public readonly WindowBucket[] Window = Enumerable.Range(0, WindowBuckets)
            .Select(_ => new WindowBucket()).ToArray();
    }

    /// <summary>5 分钟窗口内的一个秒桶：写主库次数 + 按用户/目标连接的请求计数。</summary>
    private sealed class WindowBucket
    {
        public long Second = -1;
        public int WriteToMaster;
        public Dictionary<int, int> UserCounts { get; } = new();
        public Dictionary<int, int> TargetCounts { get; } = new();
    }

    private readonly ConcurrentDictionary<int, ProjectMetrics> _projects = new();

    /// <summary>命令完成时采集一次；按项目加锁，避免多会话并发写同一秒桶。</summary>
    public void Record(int projectId, int userId, int? targetConnectionId, bool isRead, bool isWrite)
    {
        var metrics = _projects.GetOrAdd(projectId, _ => new ProjectMetrics());
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var index = (int)(now % QpsBuckets);
        lock (metrics.Sync)
        {
            // 槽位每 1800 秒复用一次，秒值不相等说明是旧数据，需整体清零。
            if (metrics.Seconds[index] != now)
            {
                metrics.Seconds[index] = now;
                metrics.Total[index] = 0;
                metrics.Write[index] = 0;
                metrics.Read[index] = 0;
            }
            metrics.Total[index]++;
            if (isWrite) metrics.Write[index]++;
            if (isRead) metrics.Read[index]++;

            var windowIndex = (int)(now % WindowBuckets);
            var bucket = metrics.Window[windowIndex];
            if (bucket.Second != now)
            {
                bucket.Second = now;
                bucket.WriteToMaster = 0;
                bucket.UserCounts.Clear();
                bucket.TargetCounts.Clear();
            }
            if (isWrite) bucket.WriteToMaster++;
            // 0 表示未鉴权或已删除账号，不进入用户维度统计。
            if (userId > 0) bucket.UserCounts[userId] = bucket.UserCounts.GetValueOrDefault(userId) + 1;
            if (targetConnectionId is > 0)
                bucket.TargetCounts[targetConnectionId.Value] =
                    bucket.TargetCounts.GetValueOrDefault(targetConnectionId.Value) + 1;
        }
    }

    /// <summary>返回 QPS 曲线点（按 stepSeconds 聚合）；项目无数据时返回等长全零点，避免前端断线。</summary>
    public List<object> QpsPoints(int projectId, int points = 180, int stepSeconds = 10)
    {
        var list = new List<object>(points);
        if (!_projects.TryGetValue(projectId, out var metrics))
        {
            var emptyNow = DateTimeOffset.Now;
            for (var i = points - 1; i >= 0; i--)
            {
                var label = emptyNow.AddSeconds(-i * stepSeconds);
                list.Add(new { time = label.ToString("HH:mm:ss"), total = 0, write = 0, read = 0 });
            }
            return list;
        }

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var localNow = DateTimeOffset.Now;
        for (var i = points - 1; i >= 0; i--)
        {
            var endSecond = now - i * stepSeconds;
            var total = 0L;
            var write = 0L;
            var read = 0L;
            for (var s = 0; s < stepSeconds; s++)
            {
                var second = endSecond - s;
                // 取模后再补一轮，兼容时钟回拨产生的负时间戳。
                var index = (int)(((second % QpsBuckets) + QpsBuckets) % QpsBuckets);
                lock (metrics.Sync)
                {
                    // 秒值不一致说明该槽位已被更新的秒覆盖，跳过以免串数据。
                    if (metrics.Seconds[index] != second) continue;
                    total += metrics.Total[index];
                    write += metrics.Write[index];
                    read += metrics.Read[index];
                }
            }
            // 曲线标签用本地时区展示，桶本身仍按 UTC 秒存储。
            var label = localNow.AddSeconds(-i * stepSeconds);
            list.Add(new { time = label.ToString("HH:mm:ss"), total = (int)total, write = (int)write, read = (int)read });
        }
        return list;
    }

    /// <summary>5 分钟窗口统计：写主库次数、各目标请求数、各用户请求数。</summary>
    public (int writeToMaster, Dictionary<int, int> readPerTarget, Dictionary<int, int> userCounts) Window(int projectId)
    {
        var reads = new Dictionary<int, int>();
        var users = new Dictionary<int, int>();
        var writes = 0;
        if (!_projects.TryGetValue(projectId, out var metrics)) return (0, reads, users);

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        for (var i = 0; i < WindowBuckets; i++)
        {
            var bucket = metrics.Window[i];
            lock (metrics.Sync)
            {
                // 只累计最近 300 秒内的桶，旧槽位在复用前仍可能残留数据。
                if (bucket.Second < now - WindowBuckets) continue;
                writes += bucket.WriteToMaster;
                foreach (var (key, value) in bucket.UserCounts) users[key] = users.GetValueOrDefault(key) + value;
                foreach (var (key, value) in bucket.TargetCounts) reads[key] = reads.GetValueOrDefault(key) + value;
            }
        }
        return (writes, reads, users);
    }

    /// <summary>按 5 分钟窗口请求数取 Top N 用户。</summary>
    public List<(int UserId, int Count)> TopUsers(int projectId, int take = 5)
    {
        var (_, _, users) = Window(projectId);
        return users.OrderByDescending(kv => kv.Value).Take(take).Select(kv => (kv.Key, kv.Value)).ToList();
    }
}
