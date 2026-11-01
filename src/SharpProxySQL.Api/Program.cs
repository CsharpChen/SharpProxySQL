using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using SharpProxySQL.Api.Endpoints;
using SharpProxySQL.Api.Infrastructure;
using SharpProxySQL.Api.Services;
using SharpProxySQL.Core.Contracts;
using SharpProxySQL.Core.Routing;
using SharpProxySQL.Core.Runtime;
using SharpProxySQL.Core.Security;
using SharpProxySQL.Data;
using SharpProxySQL.MySql;
using SharpProxySQL.Proxy;

// 组合根：配置、DI、JWT、静态站点与启动顺序统一在此装配（设计 3.1 / 4 / 19.1）。
var builder = WebApplication.CreateBuilder(args);
// 环境变量统一使用 SPS_ 前缀，例如 SPS_Jwt__SigningKey（设计 4.1）。
builder.Configuration.AddEnvironmentVariables(prefix: "SPS_");

// 日志级别由可热更新的开关控制，系统设置保存后立即生效（设计 16.1）。
var levelSwitch = new LoggingLevelSwitch(LogEventLevel.Information);
Log.Logger = new LoggerConfiguration()
    .MinimumLevel.ControlledBy(levelSwitch)
    .MinimumLevel.Override("Microsoft.AspNetCore", LogEventLevel.Warning)
    .MinimumLevel.Override("Microsoft.EntityFrameworkCore", LogEventLevel.Warning)
    .Enrich.FromLogContext()
    .WriteTo.Console()
    .WriteTo.File(
        Path.Combine(builder.Environment.ContentRootPath, "logs", "sharpproxysql-.log"),
        rollingInterval: RollingInterval.Day,
        retainedFileCountLimit: 7,
        shared: true)
    .CreateLogger();
builder.Host.UseSerilog();

// 优雅关闭上限 15 秒，避免服务管理器把正常退出误判为卡死（设计 4.3）。
builder.Services.Configure<HostOptions>(options =>
    options.ShutdownTimeout = TimeSpan.FromSeconds(15));

// SQLite 路径可配置，相对路径按内容根解析，首次启动自动创建目录（设计 4.2）。
var databasePath = Path.GetFullPath(
    builder.Configuration["Database:Path"] ?? Path.Combine("data", "config.db"),
    builder.Environment.ContentRootPath);
Directory.CreateDirectory(Path.GetDirectoryName(databasePath)!);
// 回写绝对路径：SettingsService 与备份服务据此定位同一个库，避免工作目录不同导致路径漂移。
builder.Configuration["Database:Path"] = databasePath;

// 单实例保护：独占 config.db.lock，获取失败即退出，避免多进程写同一库（设计 4.4）。
using var instanceLock = SingleInstanceLock.Acquire(databasePath + ".lock");

var keyStorePath = builder.Configuration["Security:KeyStorePath"] ?? Path.Combine("secrets", "master.key");
if (!Path.IsPathRooted(keyStorePath))
    keyStorePath = Path.GetFullPath(Path.Combine(builder.Environment.ContentRootPath, keyStorePath));
// 连接串加密主密钥独立于数据库存放，首次启动生成，明文不落库（设计 10.3 / 18.2）。
var masterKey = ConnectionStringProtector.LoadOrCreateKey(keyStorePath);
var secretsDirectory = Path.GetDirectoryName(keyStorePath) ?? "secrets";

// JWT 签名密钥优先使用配置/环境变量 SPS_Jwt__SigningKey；未配置时在 secrets 下持久化生成，
// 既避免把固定密钥写进 appsettings.json 随发布泄漏，也避免每次重启让全部令牌失效（设计 4.1 / 7.2）。
var jwtOptions = builder.Configuration.GetSection("Jwt").Get<JwtOptions>() ?? new JwtOptions();
if (!jwtOptions.IsUsable)
{
    var jwtKeyPath = Path.Combine(secretsDirectory, "jwt.key");
    jwtOptions.SigningKey = Convert.ToBase64String(ConnectionStringProtector.LoadOrCreateKey(jwtKeyPath));
    Log.Warning("未配置 Jwt:SigningKey，已使用本地密钥文件 {Path}；多实例部署请通过 SPS_Jwt__SigningKey 统一注入",
        jwtKeyPath);
}

// 仅在配置了允许来源时启用 CORS，默认不放开跨域（设计 4.1）。
var corsOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? Array.Empty<string>();
if (corsOrigins.Length > 0)
{
    builder.Services.AddCors(options => options.AddDefaultPolicy(policy =>
        policy.WithOrigins(corsOrigins).AllowAnyHeader().AllowAnyMethod()));
}

builder.Services.AddSingleton(levelSwitch);
builder.Services.AddSingleton(jwtOptions);
builder.Services.AddSingleton<JwtTokenService>();
builder.Services.AddSingleton(new ConnectionStringProtector(masterKey));
// SQLite 单写者：控制面所有写事务经此串行化，避免 busy/locked 与写竞争（设计 5.5）。
builder.Services.AddSingleton<SqliteWriteGate>();

// 每次操作新建 DbContext；连接拦截器统一设置 WAL 等 PRAGMA，审计拦截器补时间戳（设计 4.2 / 5.5）。
builder.Services.AddDbContextFactory<AppDbContext>(options => options
    .UseSqlite($"Data Source={databasePath}")
    .AddInterceptors(new SqliteConnectionInterceptor(), new AuditingInterceptor()));

// 控制面专用 MySQL 客户端，用于连接测试、复制向导与故障转移操作（设计 10.4 / 12）。
builder.Services.AddSingleton(provider => new MySqlControlPlane(
    provider.GetRequiredService<ConnectionStringProtector>(),
    provider.GetRequiredService<ILogger<MySqlControlPlane>>(),
    builder.Configuration.GetValue("Proxy:ConnectTimeoutSec", 3)));

// 运行状态、指标与缓存必须全局单例，保证控制面与数据面读写同一份状态（设计 3.1）。
builder.Services.AddSingleton<ProxyRuntimeState>();
builder.Services.AddSingleton<MetricsCollector>();
builder.Services.AddSingleton<BackendHealthTracker>();
builder.Services.AddSingleton<RoutingEngine>();
builder.Services.AddSingleton<ProxySettingsProvider>();
builder.Services.AddSingleton<ConnectionTestTicketStore>();
builder.Services.AddSingleton<MasterHealthState>();
builder.Services.AddSingleton<ReplicationStatusCache>();
builder.Services.AddSingleton<MasterFailureTracker>();
builder.Services.AddSingleton<FailoverJobStore>();

builder.Services.AddSingleton<ProjectConfigProvider>();
builder.Services.AddSingleton<BackendPool>();
builder.Services.AddSingleton<ProxyServer>();
builder.Services.AddSingleton<SettingsService>();
builder.Services.AddSingleton<ReplicationService>();
builder.Services.AddSingleton<FailoverService>();

builder.Services.AddSingleton<SqlAuditWriter>();
builder.Services.AddSingleton<ISqlAuditSink>(provider => provider.GetRequiredService<SqlAuditWriter>());
builder.Services.AddHostedService(provider => provider.GetRequiredService<SqlAuditWriter>());
// 自动故障转移巡检常驻后台，按配置周期探测主库与候选（设计 14.7 / 17）。
builder.Services.AddHostedService<FailoverMonitorService>();
// 旧主库自动回归：恢复后置只读、校验 GTID 一致性并重建复制，追平后启用（设计 14.9）。
builder.Services.AddHostedService<RejoinService>();
// 自动切回：旧主库回归追平并通过稳定窗口后把主库角色交还（设计 14.10）。
builder.Services.AddHostedService<FailbackService>();
// 连接状态自动探测：周期性刷新连接延迟与在线状态，列表无需手动测试（设计 10.4）。
builder.Services.AddHostedService<ConnectionHealthService>();
// 每日数据库备份：受系统设置 storage.autoBackup 控制，保留最近 7 份（设计 16.3）。
builder.Services.AddHostedService<AutoBackupService>();

// JWT 是控制台唯一认证方式：HS256 校验 Issuer/Audience/有效期，时钟偏移 30 秒（设计 7.2）。
builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.RequireHttpsMetadata = false;
        options.SaveToken = false;
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = jwtOptions.Issuer,
            ValidateAudience = true,
            ValidAudience = jwtOptions.Audience,
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtOptions.SigningKey)),
            ValidateLifetime = true,
            ClockSkew = TimeSpan.FromSeconds(30),
            NameClaimType = System.Security.Claims.ClaimTypes.Name
        };
        options.Events = new JwtBearerEvents
        {
            OnChallenge = async context =>
            {
                // 覆盖默认空响应，统一输出 {code,message,data}，前端据此清理 token 并跳登录（设计 6.1 / 7.2）。
                context.HandleResponse();
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                context.Response.ContentType = "application/json; charset=utf-8";
                await context.Response.WriteAsync(JsonSerializer.Serialize(
                    new { code = ErrorCodes.Unauthorized, message = "登录已过期，请重新登录", data = (object?)null },
                    new JsonSerializerOptions { Encoder = JavaScriptEncoder.Create(UnicodeRanges.All) }));
            }
        };
    });
builder.Services.AddAuthorization();

// 登录端点限流：同一来源每分钟最多 20 次尝试，配合 bcrypt 成本抵御撞库与 CPU 放大攻击（设计 7.1）。
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.OnRejected = async (context, cancellationToken) =>
    {
        // 与统一响应包装保持一致，前端可按 code 展示提示而不是解析 HTML。
        context.HttpContext.Response.ContentType = "application/json; charset=utf-8";
        await context.HttpContext.Response.WriteAsync(JsonSerializer.Serialize(
            new { code = ErrorCodes.TooManyRequests, message = "登录尝试过于频繁，请稍后再试", data = (object?)null },
            new JsonSerializerOptions { Encoder = JavaScriptEncoder.Create(UnicodeRanges.All) }), cancellationToken);
    };
    options.AddPolicy("login", context => RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 20,
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0
        }));
});

// 时间统一以 UTC ISO 8601 输出，避免前后端时区歧义（设计 6.4）。
builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.Converters.Add(new UtcDateTimeOffsetJsonConverter());
    options.SerializerOptions.Converters.Add(new UtcNullableDateTimeOffsetJsonConverter());
});

var app = builder.Build();

app.UseSerilogRequestLogging();
// 异常中间件必须早于认证与端点，保证所有异常都转换成统一响应包装（设计 6.5）。
app.UseMiddleware<ApiExceptionMiddleware>();
// 控制台与 API 同源提供，补齐基础安全响应头，防止 MIME 嗅探、点击劫持与 Referer 泄漏（设计 6.1）。
app.Use(async (context, next) =>
{
    var headers = context.Response.Headers;
    headers["X-Content-Type-Options"] = "nosniff";
    headers["X-Frame-Options"] = "DENY";
    headers["Referrer-Policy"] = "no-referrer";
    headers["X-Permitted-Cross-Domain-Policies"] = "none";
    // 前端资源全部同源；Element Plus 需要内联样式，故 style-src 放开 unsafe-inline，脚本仍限制为同源。
    headers["Content-Security-Policy"] =
        "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; " +
        "img-src 'self' data: blob:; font-src 'self' data:; connect-src 'self'; " +
        "object-src 'none'; base-uri 'self'; frame-ancestors 'none'";
    await next();
});
if (corsOrigins.Length > 0) app.UseCors();
app.UseDefaultFiles();
// 控制台静态文件；index.html 禁止缓存，保证升级后立即加载新的资源指纹（设计 19.1）。
app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = context =>
    {
        if (string.Equals(context.File.Name, "index.html", StringComparison.OrdinalIgnoreCase))
            context.Context.Response.Headers.CacheControl = "no-cache, no-store, must-revalidate";
    }
});
app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();

// 端点组按设计章节拆分；除登录与健康检查外均要求 JWT（设计 6.3）。
app.MapAuthEndpoints();
app.MapProjectEndpoints();
app.MapConnectionEndpoints();
app.MapUserEndpoints();
app.MapRoutingEndpoints();
app.MapReplicationEndpoints();
app.MapFailoverEndpoints();
app.MapDashboardEndpoints();
app.MapSettingsEndpoints();
app.MapHealthEndpoints();

// Serve the SPA from wwwroot (frontend build output) so a publish of this project is self-contained.
// Unknown /api paths must stay 404 instead of falling through to index.html.
// /api 兜底必须返回 JSON 404，否则前端会把 HTML 当接口响应解析（设计 6.1 / 19.1）。
app.MapFallback("/api/{**rest}", () => Results.NotFound(new
{
    code = ErrorCodes.NotFound,
    message = "接口不存在",
    data = (object?)null
}));
app.MapFallbackToFile("index.html");

// 启动前初始化：迁移、种子数据；任何一步失败都中止启动，避免带病运行（设计 4.2 / 5.6）。
await using (var scope = app.Services.CreateAsyncScope())
{
    var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<AppDbContext>>();
    await using var db = await dbFactory.CreateDbContextAsync();

    var existingDatabase = File.Exists(databasePath) && new FileInfo(databasePath).Length > 0;
    if (existingDatabase)
    {
        // 迁移前先备份，备份失败即中止，避免留下半迁移的库（设计 4.2 / 16.3）。
        var backupDirectory = Path.Combine(Path.GetDirectoryName(databasePath)!, "backups");
        var backup = DatabaseBackup.BackupBeforeMigration(databasePath, backupDirectory);
        if (backup is null)
            throw new InvalidOperationException("迁移前数据库备份失败，已中止启动");
        Log.Information("迁移前已备份数据库：{Backup}", backup);
    }

    await db.Database.MigrateAsync();

    // 幂等种子：首个管理员与全局设置默认值，不预置任何业务数据（设计 5.6）。
    var seedOptions = new SeedOptions
    {
        IsDevelopment = app.Environment.IsDevelopment(),
        AdminUsername = Environment.GetEnvironmentVariable("SPS_ADMIN_USERNAME"),
        AdminPassword = Environment.GetEnvironmentVariable("SPS_ADMIN_PASSWORD"),
        SecretsDirectory = secretsDirectory,
        ProxyDefaultPort = builder.Configuration.GetValue("Proxy:Port", 33060),
        ProxyMaxConnections = builder.Configuration.GetValue("Proxy:MaxConnections", 500),
        ProxyConnectTimeoutSec = builder.Configuration.GetValue("Proxy:ConnectTimeoutSec", 3),
        Logger = scope.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger("Seed")
    };
    await DbInitializer.InitializeAsync(db, seedOptions);
}

var settings = app.Services.GetRequiredService<SettingsService>();
await settings.LoadAsync();

// 代理绑定失败不阻断 API，允许在系统设置改端口后重启（设计 4.2 第 6 步）。
var proxy = app.Services.GetRequiredService<ProxyServer>();
var startResult = await proxy.StartAsync();
if (!startResult.Success)
    Log.Fatal("代理监听启动失败（端口 {Port}）：{Error}；API 继续运行，可在系统设置中修改端口后重启代理",
        startResult.Port, startResult.Error);

Log.Information("SharpProxySQL 已启动：版本 {Version}，API {Urls}，代理端口 {Port}，数据库 {Database}",
    SettingsService.Version, builder.Configuration["Urls"] ?? "http://127.0.0.1:5080",
    startResult.Port, databasePath);

try
{
    await app.RunAsync();
}
finally
{
    // 退出时先停代理并向客户端发 2013，再刷新日志确保审计队列落库（设计 4.3）。
    await proxy.StopAsync();
    Log.Information("SharpProxySQL 已停止");
    await Log.CloseAndFlushAsync();
}
