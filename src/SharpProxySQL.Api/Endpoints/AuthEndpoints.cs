using Microsoft.EntityFrameworkCore;
using SharpProxySQL.Api.Contracts;
using SharpProxySQL.Api.Infrastructure;
using SharpProxySQL.Core.Contracts;
using SharpProxySQL.Core.Entities;
using SharpProxySQL.Core.Security;
using SharpProxySQL.Data;

namespace SharpProxySQL.Api.Endpoints;

/// <summary>控制台登录与管理员账号管理（设计 7）。</summary>
public static class AuthEndpoints
{
    public static void MapAuthEndpoints(this IEndpointRouteBuilder app)
    {
        // 登录必须匿名；管理员组为全局接口，统一要求 JWT（设计 6.3 / 7.3）。
        // 登录按来源 IP 限流，避免暴力破解把 CPU 消耗在 bcrypt 上（设计 7.1）。
        app.MapPost("/api/auth/login", LoginAsync).RequireRateLimiting("login");
        var admins = app.MapGroup("/api/admin-users").RequireAuthorization();
        admins.MapGet("", ListAsync);
        admins.MapPost("", CreateAsync);
        admins.MapPut("/{id:int}", UpdateAsync);
        admins.MapDelete("/{id:int}", DeleteAsync);
    }

    private static async Task<IResult> LoginAsync(
        LoginRequest request,
        IDbContextFactory<AppDbContext> dbFactory,
        SqliteWriteGate gate,
        JwtTokenService jwt,
        IConfiguration configuration,
        IHostEnvironment environment,
        ILoggerFactory loggerFactory)
    {
        // 只查启用的管理员，失败原因不区分账号不存在/密码错误/已停用（设计 7.1）。
        var username = (request.Username ?? "").Trim();
        var password = request.Password ?? "";
        // 限制凭证长度：超长输入会让 bcrypt 白耗 CPU，也是典型的撞库放大攻击面。
        if (username.Length is 0 or > 64 || password.Length is 0 or > 128) return LoginFailure();

        await using var db = await dbFactory.CreateDbContextAsync();
        var admin = await db.AdminUsers.FirstOrDefaultAsync(a => a.Username == username && a.Enabled);
        if (admin is null)
        {
            // 账号不存在也跑一次 bcrypt，降低按响应耗时枚举用户名的风险（设计 7.1）。
            AdminPasswordHasher.VerifyDummy(password);
            return LoginFailure();
        }
        if (!AdminPasswordHasher.Verify(password, admin.PasswordHash)) return LoginFailure();

        var (token, _) = jwt.Create(admin);
        admin.LastLoginAt = DateTimeOffset.UtcNow;
        await gate.WriteAsync(async () => await db.SaveChangesAsync());

        var logger = loggerFactory.CreateLogger("SharpProxySQL.Auth");
        logger.LogInformation("管理员 {Username} 登录成功", admin.Username);
        // 随机初始密码文件只服务于“首次登录”，登录成功后立即删除，避免明文长期留在磁盘（设计 5.6 / 18.2）。
        TryDeleteInitialAdminFile(environment, configuration, logger);
        return ApiResults.Ok(new { token, username = admin.Username });
    }

    /// <summary>删除 secrets/initial-admin.txt；不存在或删除失败都不影响登录。</summary>
    private static void TryDeleteInitialAdminFile(IHostEnvironment environment, IConfiguration configuration,
        ILogger logger)
    {
        try
        {
            var keyStore = configuration["Security:KeyStorePath"] ?? Path.Combine("secrets", "master.key");
            var fullKeyStore = Path.IsPathRooted(keyStore)
                ? keyStore
                : Path.GetFullPath(Path.Combine(environment.ContentRootPath, keyStore));
            var directory = Path.GetDirectoryName(fullKeyStore) ?? environment.ContentRootPath;
            var path = Path.Combine(directory, "initial-admin.txt");
            if (!File.Exists(path)) return;
            File.Delete(path);
            logger.LogInformation("已删除初始管理员密码文件 {Path}", path);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "删除初始管理员密码文件失败");
        }
    }

    private static IResult LoginFailure() =>
        // 登录失败返回 HTTP 200 + code 401，避免前端拦截器误判为登录过期（设计 7.1）。
        Results.Json(new ApiResponse<object?>(ErrorCodes.Unauthorized, "用户名或密码错误", null));

    private static async Task<IResult> ListAsync(IDbContextFactory<AppDbContext> dbFactory)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var rows = await db.AdminUsers.AsNoTracking().OrderBy(a => a.Id).ToListAsync();
        return ApiResults.Ok(rows.Select(DtoFactory.Admin).ToList());
    }

    private static async Task<IResult> CreateAsync(
        AdminUserCreateRequest request,
        IDbContextFactory<AppDbContext> dbFactory,
        SqliteWriteGate gate)
    {
        var username = (request.Username ?? "").Trim();
        if (username.Length == 0)
            throw new BusinessException(ErrorCodes.Validation, "请填写用户名");
        if (!EndpointHelpers.IsValidAdminUsername(username))
            throw new BusinessException(ErrorCodes.Validation,
                "用户名需为 3-32 位字母、数字、点、下划线或短横线");
        EndpointHelpers.ValidatePassword(request.Password, "请填写密码");

        await using var db = await dbFactory.CreateDbContextAsync();
        if (await db.AdminUsers.AnyAsync(a => a.Username == username))
            throw new BusinessException(ErrorCodes.Conflict, "用户名已存在");

        var admin = new AdminUser
        {
            Username = username,
            PasswordHash = AdminPasswordHasher.Hash(request.Password!),
            Enabled = request.Enabled ?? true
        };
        await gate.WriteAsync(async () =>
        {
            db.AdminUsers.Add(admin);
            await db.SaveChangesAsync();
        });
        return ApiResults.Ok(DtoFactory.Admin(admin), "管理员账号已创建");
    }

    private static async Task<IResult> UpdateAsync(
        int id,
        AdminUserUpdateRequest request,
        IDbContextFactory<AppDbContext> dbFactory,
        SqliteWriteGate gate)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var admin = await db.AdminUsers.FirstOrDefaultAsync(a => a.Id == id);
        if (admin is null) throw new BusinessException(ErrorCodes.NotFound, Messages.AdminNotFound);

        var username = (request.Username ?? "").Trim();
        if (username.Length > 0 && !string.Equals(username, admin.Username, StringComparison.Ordinal))
            // 用户名是审计与 JWT 的标识，创建后不可改，避免历史日志与令牌语义漂移（设计 7.3）。
            throw new BusinessException(ErrorCodes.RuleViolation, "用户名不可修改，改名请删除重建");
        if (request.Password is not null)
            EndpointHelpers.ValidatePassword(request.Password, "请填写密码");

        await gate.WriteAsync(async () =>
        {
            // 安全护栏：不允许停用最后一个启用管理员，否则控制台将永久锁死（设计 7.3）。
            // 计数必须放在写门内，避免并发请求各自看到“还有 2 个”后同时停用（设计 5.5）。
            if (request.Enabled is false && admin.Enabled)
            {
                var enabledCount = await db.AdminUsers.CountAsync(a => a.Enabled);
                if (enabledCount <= 1)
                    throw new BusinessException(ErrorCodes.RuleViolation, Messages.LastAdmin);
            }

            if (!string.IsNullOrEmpty(request.Password))
                admin.PasswordHash = AdminPasswordHasher.Hash(request.Password);
            if (request.Enabled is { } enabled) admin.Enabled = enabled;
            await db.SaveChangesAsync();
        });
        return ApiResults.Ok(DtoFactory.Admin(admin), "管理员账号已更新");
    }

    private static async Task<IResult> DeleteAsync(
        int id,
        IDbContextFactory<AppDbContext> dbFactory,
        SqliteWriteGate gate)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var admin = await db.AdminUsers.FirstOrDefaultAsync(a => a.Id == id);
        if (admin is null) throw new BusinessException(ErrorCodes.NotFound, Messages.AdminNotFound);

        await gate.WriteAsync(async () =>
        {
            // 删除同样受“最后一个启用管理员”保护（设计 7.3）；计数在写门内执行，防止并发删除绕过。
            if (admin.Enabled)
            {
                var enabled = await db.AdminUsers.CountAsync(a => a.Enabled);
                if (enabled <= 1)
                    throw new BusinessException(ErrorCodes.RuleViolation, Messages.LastAdminDelete);
            }

            db.AdminUsers.Remove(admin);
            await db.SaveChangesAsync();
        });
        return ApiResults.Ok(null, "管理员账号已删除");
    }
}
