using System.Net;
using System.Net.Sockets;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SharpProxySQL.Core.Contracts;
using SharpProxySQL.Core.Runtime;
using SharpProxySQL.Data;

namespace SharpProxySQL.Proxy;

/// <summary>监听器启停结果；绑定失败不抛异常，由管理 API 转成可读错误返回。</summary>
public sealed record ProxyStartResult(bool Success, int Port, string Error);

/// <summary>
/// MySQL listener that accepts client connections and runs one <see cref="ProxySession"/> per socket
/// (design 8.1 / 8.12). Binding failures are reported, never thrown, so the management API stays up.
/// </summary>
public sealed class ProxyServer : IAsyncDisposable
{
    private readonly ProxyRuntimeState _runtime;
    private readonly BackendPool _pool;
    private readonly ProjectConfigProvider _configProvider;
    private readonly Core.Routing.RoutingEngine _routing;
    private readonly BackendHealthTracker _health;
    private readonly MetricsCollector _metrics;
    private readonly ISqlAuditSink _audit;
    private readonly MasterFailureTracker _writeFailures;
    private readonly ProxySettingsProvider _settings;
    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger<ProxyServer> _logger;
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private readonly SemaphoreSlim _restartGate = new(1, 1);

    private TcpListener? _listener;
    private CancellationTokenSource? _acceptCts;
    private Task? _acceptTask;

    public ProxyServer(
        ProxyRuntimeState runtime,
        BackendPool pool,
        ProjectConfigProvider configProvider,
        Core.Routing.RoutingEngine routing,
        BackendHealthTracker health,
        MetricsCollector metrics,
        ISqlAuditSink audit,
        MasterFailureTracker writeFailures,
        ProxySettingsProvider settings,
        IDbContextFactory<AppDbContext> dbFactory,
        ILoggerFactory loggerFactory)
    {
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
        _loggerFactory = loggerFactory;
        _logger = loggerFactory.CreateLogger<ProxyServer>();
    }

    public bool IsRunning => _listener is not null;

    /// <summary>幂等启动：已在监听则直接返回成功；绑定失败只记录并返回错误，管理端点保持可用（设计 8.1）。</summary>
    public async Task<ProxyStartResult> StartAsync(CancellationToken cancellationToken = default)
    {
        await _lifecycle.WaitAsync(cancellationToken);
        try
        {
            if (_listener is not null)
                return new ProxyStartResult(true, _runtime.Port, "");

            var port = _settings.Current.Port;
            try
            {
                var listener = new TcpListener(IPAddress.Any, port);
                listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                listener.Start(512);
                _listener = listener;
                _acceptCts = new CancellationTokenSource();
                _runtime.MarkListenerStarted(port);
                _acceptTask = Task.Run(() => AcceptLoopAsync(listener, _acceptCts.Token), CancellationToken.None);
                _logger.LogInformation("代理监听已启动，端口 {Port}", port);
                return new ProxyStartResult(true, port, "");
            }
            catch (SocketException ex)
            {
                _runtime.MarkListenerStopped(ex.Message);
                _logger.LogError("代理监听启动失败（端口 {Port}）：{Message}", port, ex.Message);
                return new ProxyStartResult(false, port, $"端口 {port} 无法监听：{ex.Message}");
            }
            catch (Exception ex)
            {
                _runtime.MarkListenerStopped(ex.Message);
                _logger.LogError(ex, "代理监听启动失败（端口 {Port}）", port);
                return new ProxyStartResult(false, port, ex.Message);
            }
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    /// <summary>Stops the listener and terminates existing sessions with 2013 (design 8.9).</summary>
    public async Task StopAsync(bool terminateSessions = true)
    {
        await _lifecycle.WaitAsync();
        try
        {
            if (_listener is null && !_runtime.ListenerRunning)
            {
                if (terminateSessions) await _runtime.TerminateAllAsync(2013, "Lost connection to MySQL server during query");
                return;
            }

            _acceptCts?.Cancel();
            try { _listener?.Stop(); } catch (Exception) { }
            _listener = null;

            if (_acceptTask is not null)
            {
                try { await _acceptTask; } catch (Exception) { }
                _acceptTask = null;
            }

            _acceptCts?.Dispose();
            _acceptCts = null;
            _runtime.MarkListenerStopped();
            _logger.LogInformation("代理监听已停止");

            if (terminateSessions)
                await _runtime.TerminateAllAsync(2013, "Lost connection to MySQL server during query");
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    /// <summary>串行化重启，避免 start/stop 交错；重启会断开现有会话，客户端需重连。</summary>
    public async Task<ProxyStartResult> RestartAsync(CancellationToken cancellationToken = default)
    {
        await _restartGate.WaitAsync(cancellationToken);
        try
        {
            await StopAsync(terminateSessions: true);
            return await StartAsync(cancellationToken);
        }
        finally
        {
            _restartGate.Release();
        }
    }

    /// <summary>每 socket 一个会话；超过全局 MaxConnections 时在握手前直接回 1040（设计 8.12）。</summary>
    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (SocketException ex)
            {
                if (cancellationToken.IsCancellationRequested) return;
                _logger.LogWarning("接受连接失败：{Message}", ex.Message);
                try { await Task.Delay(200, cancellationToken); } catch (OperationCanceledException) { return; }
                continue;
            }

            var limit = Math.Max(1, _settings.Current.MaxConnections);
            if (_runtime.ActiveConnections >= limit)
            {
                _ = RejectAsync(client, 1040, "08004", "Too many connections");
                continue;
            }

            _runtime.AddConnection();
            var sessionId = _runtime.NewSessionId();
            var session = new ProxySession(
                sessionId, client, _runtime, _pool, _configProvider, _routing, _health,
                _metrics, _audit, _writeFailures, _settings, _dbFactory,
                _loggerFactory.CreateLogger<ProxySession>());

            _ = Task.Run(async () =>
            {
                try
                {
                    await session.RunAsync(CancellationToken.None);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "代理会话意外终止（session={SessionId}）", sessionId);
                }
                finally
                {
                    _runtime.RemoveConnection();
                }
            }, CancellationToken.None);
        }
    }

    /// <summary>握手前拒绝：尽力发送 ERR 后关闭，失败不影响接受循环。</summary>
    private async Task RejectAsync(TcpClient client, int code, string state, string message)
    {
        try
        {
            client.NoDelay = true;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var stream = client.GetStream();
            await MySqlPackets.WriteAsync(stream, 0, MySqlPackets.BuildErr(code, state, message), timeout.Token);
            stream.Dispose();
        }
        catch (Exception)
        {
            // Rejecting is best-effort.
        }
        finally
        {
            try { client.Close(); } catch (Exception) { }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync(terminateSessions: true);
        _lifecycle.Dispose();
    }
}
