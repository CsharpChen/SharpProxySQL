namespace SharpProxySQL.Api.Infrastructure;

/// <summary>
/// Exclusive lock next to config.db so two instances never migrate/seed the same file (design 4.4).
/// </summary>
public sealed class SingleInstanceLock : IDisposable
{
    private readonly FileStream _stream;

    private SingleInstanceLock(FileStream stream) => _stream = stream;

    /// <summary>获取独占锁；被占用时转为可读异常，让启动阶段明确失败（设计 4.4）。</summary>
    public static SingleInstanceLock Acquire(string lockPath)
    {
        var directory = Path.GetDirectoryName(lockPath);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        try
        {
            // FileShare.None 即独占锁，进程退出释放句柄后自动解锁，无需清理残留文件。
            var stream = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None,
                64, FileOptions.WriteThrough);
            stream.SetLength(0);
            var info = System.Text.Encoding.UTF8.GetBytes($"pid={Environment.ProcessId} started={DateTimeOffset.UtcNow:O}");
            stream.Write(info);
            stream.Flush();
            return new SingleInstanceLock(stream);
        }
        catch (IOException ex)
        {
            throw new InvalidOperationException($"另一个 SharpProxySQL 实例正在使用同一数据库（{lockPath}）", ex);
        }
    }

    public void Dispose()
    {
        try { _stream.Dispose(); } catch (Exception) { }
    }
}
