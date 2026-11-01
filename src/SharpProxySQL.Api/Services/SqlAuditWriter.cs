using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using SharpProxySQL.Api.Services;
using SharpProxySQL.Core.Contracts;
using SharpProxySQL.Core.Entities;
using SharpProxySQL.Core.Security;
using SharpProxySQL.Data;

namespace SharpProxySQL.Api.Services;

/// <summary>
/// Bounded audit queue + batch writer (design 15.6/15.7/17). Dropping is counted and never blocks the proxy.
/// </summary>
/// <remarks>队列满时丢弃并计数，审计绝不反压代理命令循环（设计 5.5）。</remarks>
public sealed class SqlAuditWriter : BackgroundService, ISqlAuditSink
{
    private readonly Channel<SqlAuditRecord> _channel;
    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly SqliteWriteGate _gate;
    private readonly SettingsService _settings;
    private readonly ILogger<SqlAuditWriter> _logger;
    private readonly int _batchSize;
    private readonly TimeSpan _flushInterval;
    // 丢弃计数与上次保留期清理时间：前者供观测，后者把清理频率限制为每小时一次。
    private long _dropped;
    private long _reportedDropped;
    private DateTimeOffset _lastRetention = DateTimeOffset.MinValue;

    public SqlAuditWriter(
        IDbContextFactory<AppDbContext> dbFactory,
        SqliteWriteGate gate,
        SettingsService settings,
        IConfiguration configuration,
        ILogger<SqlAuditWriter> logger)
    {
        _dbFactory = dbFactory;
        _gate = gate;
        _settings = settings;
        _logger = logger;
        var capacity = Math.Max(100, configuration.GetValue("Audit:QueueCapacity", 20000));
        _batchSize = Math.Max(1, configuration.GetValue("Audit:BatchSize", 500));
        _flushInterval = TimeSpan.FromMilliseconds(Math.Max(100, configuration.GetValue("Audit:FlushIntervalMs", 500)));
        _channel = Channel.CreateBounded<SqlAuditRecord>(new BoundedChannelOptions(capacity)
        {
            SingleReader = true,
            SingleWriter = false,
            // 满队列直接丢弃：审计不允许阻塞代理数据面（设计 5.5）。
            FullMode = BoundedChannelFullMode.DropWrite
        });
    }

    /// <summary>累计丢弃记录数，供指标与日志观测队列压力。</summary>
    public long DroppedCount => Interlocked.Read(ref _dropped);

    /// <summary>非阻塞入队；队列满即丢弃并计数，调用方（代理）永不等待。</summary>
    public void Enqueue(SqlAuditRecord record)
    {
        if (!_channel.Writer.TryWrite(record)) Interlocked.Increment(ref _dropped);
    }

    /// <summary>单读者循环：凑批落库并按小时清理过期审计；失败退避后继续，不退出后台任务。</summary>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var batch = await CollectBatchAsync(stoppingToken);
                if (batch.Count > 0) await PersistAsync(batch, stoppingToken);
                ReportDropped();
                await TryCleanupAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "审计写入失败（已丢弃 {Dropped} 条）", DroppedCount);
                await Task.Delay(1000, stoppingToken);
            }
        }
    }

    /// <summary>凑批：达到批量上限、刷盘间隔到期或通道关闭，三者先到先返回（设计 15.6）。</summary>
    private async Task<List<SqlAuditRecord>> CollectBatchAsync(CancellationToken cancellationToken)
    {
        var batch = new List<SqlAuditRecord>(_batchSize);
        var deadline = DateTimeOffset.UtcNow + _flushInterval;
        while (batch.Count < _batchSize)
        {
            while (batch.Count < _batchSize && _channel.Reader.TryRead(out var record))
                batch.Add(record);
            if (batch.Count >= _batchSize) break;

            var remaining = deadline - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero) break;

            // 用带超时的等待代替 WhenAny：超时即取消等待，否则未完成的 WaitToReadAsync 会一直寄存，
            // 长时间运行时每条刷盘周期都会泄漏一个等待者。
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            wait.CancelAfter(remaining);
            try
            {
                if (!await _channel.Reader.WaitToReadAsync(wait.Token)) return batch;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // 刷盘间隔到期，返回当前已收集的批次。
                break;
            }
        }
        return batch;
    }

    /// <summary>丢弃量跨过千位时告警一次，避免每条批次都刷日志。</summary>
    private void ReportDropped()
    {
        var dropped = DroppedCount;
        if (dropped == 0 || dropped / 1000 <= _reportedDropped / 1000) return;
        _reportedDropped = dropped;
        _logger.LogWarning("审计队列持续满载，已累计丢弃 {Dropped} 条记录（审计不阻塞数据面）", dropped);
    }

    /// <summary>整批单事务写入；落库前统一脱敏/截断，并按阈值标记慢查询（设计 15.6 / 15.7）。</summary>
    private async Task PersistAsync(List<SqlAuditRecord> batch, CancellationToken cancellationToken)
    {
        // 审计批次走独立短事务，经 SqliteWriteGate 串行化，减少与业务写争锁（设计 5.5）。
        await _gate.WriteAsync(async () =>
        {
            await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
            var slowQueryMs = _settings.SlowQueryMs;
            foreach (var record in batch)
            {
                db.SqlLogs.Add(new SqlLog
                {
                    ProjectId = record.ProjectId,
                    UserId = record.UserId,
                    Username = record.Username,
                    SourceIp = record.SourceIp,
                    ConnectionId = record.ConnectionId,
                    TargetRole = record.TargetRole,
                    TargetName = record.TargetName,
                    SqlType = record.SqlType,
                    // 落库前脱敏并截断，避免密码/令牌等敏感信息进入审计库（设计 15.7）。
                    SqlText = SqlMasker.Mask(record.SqlText),
                    SqlSummary = SqlMasker.Summary(record.SqlText),
                    DurationMs = record.DurationMs,
                    Success = record.Success,
                    ErrorCode = record.ErrorCode,
                    ErrorMessage = string.IsNullOrEmpty(record.ErrorMessage) ? null : SqlMasker.MaskError(record.ErrorMessage),
                    // 慢查询按当前阈值即时判定，阈值调整不回溯历史数据。
                    Slow = record.DurationMs >= slowQueryMs,
                    CreatedAt = DateTimeOffset.UtcNow
                });
            }
            await db.SaveChangesAsync(cancellationToken);
        }, cancellationToken);
    }

    /// <summary>每小时最多清理一次，按 AuditRetentionDays 删除过期审计（设计 15.6）。</summary>
    private async Task TryCleanupAsync(CancellationToken cancellationToken)
    {
        if (DateTimeOffset.UtcNow - _lastRetention < TimeSpan.FromHours(1)) return;
        _lastRetention = DateTimeOffset.UtcNow;
        var days = Math.Max(1, _settings.AuditRetentionDays);
        var cutoff = DateTimeOffset.UtcNow.AddDays(-days);
        await _gate.WriteAsync(async () =>
        {
            await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
            await db.SqlLogs.Where(log => log.CreatedAt < cutoff).ExecuteDeleteAsync(cancellationToken);
        }, cancellationToken);
    }
}
