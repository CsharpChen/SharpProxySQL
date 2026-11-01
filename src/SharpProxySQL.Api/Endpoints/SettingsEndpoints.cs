using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using SharpProxySQL.Api.Contracts;
using SharpProxySQL.Api.Infrastructure;
using SharpProxySQL.Api.Services;
using SharpProxySQL.Core.Contracts;
using SharpProxySQL.Core.Runtime;
using SharpProxySQL.Data;
using SharpProxySQL.Proxy;

namespace SharpProxySQL.Api.Endpoints;

/// <summary>全局系统设置、代理重启与健康检查（设计 16 / 19）。</summary>
public static class SettingsEndpoints
{
    // 全局互斥：重启期间拒绝并发重启，避免监听器状态错乱（设计 16.2 / 18.5）。
    private static readonly SemaphoreSlim RestartGate = new(1, 1);

    public static void MapSettingsEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/settings").RequireAuthorization();
        group.MapGet("", GetAsync);
        group.MapPut("", SaveAsync);
        group.MapPost("/restart", RestartAsync);
    }

    /// <summary>注册匿名健康检查端点，路径固定为 /health 与 /health/ready。</summary>
    public static void MapHealthEndpoints(this IEndpointRouteBuilder app)
    {
        // 健康检查保持匿名，供部署探针使用，不要求 JWT（设计 6.3 / 19）。
        app.MapGet("/health", Health);
        app.MapGet("/health/ready", ReadyAsync);
    }

    private static async Task<IResult> GetAsync(SettingsService settings, CancellationToken cancellationToken)
    {
        await settings.LoadAsync(cancellationToken);
        return ApiResults.Ok(settings.Current);
    }

    private static async Task<IResult> SaveAsync(
        SettingsUpdateRequest request,
        SettingsService settings,
        CancellationToken cancellationToken)
    {
        var (current, restartRequired) = await settings.SaveAsync(request, cancellationToken);
        // 端口/最大连接数/超时改动需重启代理才生效，用 restartRequired 告知前端（设计 16.1）。
        return ApiResults.Ok(new
        {
            proxy = current.Proxy,
            storage = current.Storage,
            logging = current.Logging,
            about = current.About,
            restartRequired
        }, "设置已保存");
    }

    private static async Task<IResult> RestartAsync(ProxyServer proxy, CancellationToken cancellationToken)
    {
        // 非阻塞抢锁：已有重启在进行时返回 40902，而不是排队造成前端超时（设计 16.2）。
        if (!await RestartGate.WaitAsync(TimeSpan.Zero, cancellationToken))
            throw new BusinessException(ErrorCodes.Concurrent, "代理正在重启，请稍后重试");
        try
        {
            var result = await proxy.RestartAsync(cancellationToken);
            if (!result.Success)
                throw new BusinessException(ErrorCodes.RuleViolation, "端口被占用，代理未能启动");
            return ApiResults.Ok(new { restartedAt = DateTimeOffset.UtcNow },
                "代理正在重启，现有连接将收到 ERROR 2013");
        }
        finally
        {
            RestartGate.Release();
        }
    }

    private static IResult Health()
    {
        // 未设置 TZ 时按 UTC 处理并在响应中暴露 fallback，便于排查时区问题（设计 6.4）。
        var tz = Environment.GetEnvironmentVariable("TZ");
        var timezone = string.IsNullOrWhiteSpace(tz) ? "UTC" : tz;
        var source = string.IsNullOrWhiteSpace(tz) ? "fallback" : "env";
        return Results.Json(new
        {
            status = "ok",
            version = SettingsService.Version,
            timezone,
            timezoneSource = source,
            uptimeSec = Math.Max(0,
                (long)(DateTimeOffset.UtcNow - Process.GetCurrentProcess().StartTime.ToUniversalTime()).TotalSeconds)
        });
    }

    private static async Task<IResult> ReadyAsync(
        IDbContextFactory<AppDbContext> dbFactory,
        ProxyRuntimeState runtime,
        CancellationToken cancellationToken)
    {
        var dbOk = false;
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
            await db.Database.OpenConnectionAsync(cancellationToken);
            await using var command = db.Database.GetDbConnection().CreateCommand();
            command.CommandText = "SELECT 1";
            await command.ExecuteScalarAsync(cancellationToken);
            dbOk = true;
        }
        catch (Exception)
        {
            dbOk = false;
        }

        var proxyOk = runtime.ListenerRunning;
        // 就绪探针要求数据库可查询且监听器已启动，否则返回 503 让编排系统暂缓流量（设计 19）。
        var body = new { db = dbOk, proxy = proxyOk };
        return Results.Json(body, statusCode: dbOk && proxyOk ? 200 : 503);
    }
}
