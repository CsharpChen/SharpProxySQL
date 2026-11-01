using Microsoft.EntityFrameworkCore;
using SharpProxySQL.Api.Contracts;
using SharpProxySQL.Api.Infrastructure;
using SharpProxySQL.Core.Contracts;
using SharpProxySQL.Core.Entities;
using SharpProxySQL.Core.Runtime;
using SharpProxySQL.Core.Security;
using SharpProxySQL.Data;

namespace SharpProxySQL.Api.Endpoints;

/// <summary>项目代理连接账号管理，密码以 MySQL native 认证串存储（设计 11.1）。</summary>
public static class UserEndpoints
{
    public static void MapUserEndpoints(this IEndpointRouteBuilder app)
    {
        // 账号按项目隔离，同一项目内用户名唯一，不同项目可同名（设计 11.1）。
        var group = app.MapGroup("/api/projects/{projectId:int}/users").RequireAuthorization();
        group.MapGet("", ListAsync);
        group.MapPost("", CreateAsync);
        group.MapPut("/{id:int}", UpdateAsync);
        group.MapDelete("/{id:int}", DeleteAsync);
        group.MapPost("/{id:int}/reset-password", ResetPasswordAsync);
        group.MapPatch("/{id:int}/status", SetStatusAsync);
    }

    private static async Task<IResult> ListAsync(
        int projectId,
        string? keyword,
        IDbContextFactory<AppDbContext> dbFactory)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        await ProjectGuard.RequireAsync(db, projectId, CancellationToken.None);
        var users = await db.Users.AsNoTracking()
            .Where(u => u.ProjectId == projectId)
            .OrderBy(u => u.Id)
            .ToListAsync();
        if (!string.IsNullOrWhiteSpace(keyword))
        {
            var text = keyword.Trim();
            users = users.Where(u =>
                    u.Username.Contains(text, StringComparison.OrdinalIgnoreCase) ||
                    (u.Note ?? "").Contains(text, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }
        return ApiResults.Ok(users.Select(DtoFactory.User).ToList());
    }

    private static async Task<IResult> CreateAsync(
        int projectId,
        UserCreateRequest request,
        IDbContextFactory<AppDbContext> dbFactory,
        SqliteWriteGate gate)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        await ProjectGuard.RequireAsync(db, projectId, CancellationToken.None);

        var username = (request.Username ?? "").Trim();
        if (username.Length == 0) throw new BusinessException(ErrorCodes.Validation, "请填写用户名");
        if (!EndpointHelpers.IsValidProxyUsername(username))
            throw new BusinessException(ErrorCodes.Validation,
                "用户名需为 1-32 位字母、数字、点、下划线或短横线");
        EndpointHelpers.ValidatePassword(request.Password, "请填写密码");
        if (await db.Users.AnyAsync(u => u.ProjectId == projectId && u.Username == username))
            throw new BusinessException(ErrorCodes.Conflict, "用户名已存在");

        var user = new ProxyUser
        {
            ProjectId = projectId,
            Username = username,
            // 只存握手所需的认证串，明文密码不入库、不回显（设计 8.4 / 11.1）。
            MysqlAuthString = MysqlNativePassword.CreateAuthString(request.Password!),
            Note = (request.Note ?? "").Trim(),
            AllowedIps = request.AllowedIps is null
                ? new List<string> { "%" }
                : DtoFactory.NormalizeAllowedIps(request.AllowedIps),
            Enabled = request.Enabled ?? true
        };
        await gate.WriteAsync(async () =>
        {
            db.Users.Add(user);
            await db.SaveChangesAsync();
        });
        return ApiResults.Ok(DtoFactory.User(user), "用户已创建");
    }

    private static async Task<IResult> UpdateAsync(
        int projectId,
        int id,
        UserUpdateRequest request,
        IDbContextFactory<AppDbContext> dbFactory,
        SqliteWriteGate gate,
        ProxyRuntimeState runtime)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        await ProjectGuard.RequireAsync(db, projectId, CancellationToken.None);
        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == id && u.ProjectId == projectId);
        if (user is null) throw new BusinessException(ErrorCodes.NotFound, Messages.UserNotFound);

        var username = (request.Username ?? "").Trim();
        if (username.Length > 0 && !string.Equals(username, user.Username, StringComparison.Ordinal))
        {
            if (!EndpointHelpers.IsValidProxyUsername(username))
                throw new BusinessException(ErrorCodes.Validation,
                    "用户名需为 1-32 位字母、数字、点、下划线或短横线");
            if (await db.Users.AnyAsync(u => u.ProjectId == projectId && u.Username == username && u.Id != id))
                throw new BusinessException(ErrorCodes.Conflict, "用户名已存在");
        }
        if (request.Password is not null)
            EndpointHelpers.ValidatePassword(request.Password, "请填写密码");

        var passwordChanged = !string.IsNullOrEmpty(request.Password);
        var disabled = request.Enabled is false && user.Enabled;

        await gate.WriteAsync(async () =>
        {
            if (username.Length > 0) user.Username = username;
            if (passwordChanged) user.MysqlAuthString = MysqlNativePassword.CreateAuthString(request.Password!);
            if (request.Note is not null) user.Note = request.Note.Trim();
            if (request.AllowedIps is not null) user.AllowedIps = DtoFactory.NormalizeAllowedIps(request.AllowedIps);
            if (request.Enabled is { } enabled) user.Enabled = enabled;
            await db.SaveChangesAsync();
        });

        // 改密或停用后递增 UserEpoch，已有会话在下一条命令返回 1045 并关闭（设计 11.1）。
        if (passwordChanged || disabled) runtime.IncrementUserEpoch(id);
        return ApiResults.Ok(DtoFactory.User(user), "用户已更新");
    }

    private static async Task<IResult> DeleteAsync(
        int projectId,
        int id,
        IDbContextFactory<AppDbContext> dbFactory,
        SqliteWriteGate gate,
        ProxyRuntimeState runtime)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        await ProjectGuard.RequireAsync(db, projectId, CancellationToken.None);
        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == id && u.ProjectId == projectId);
        if (user is null) throw new BusinessException(ErrorCodes.NotFound, Messages.UserNotFound);

        await gate.WriteAsync(async () =>
        {
            db.Users.Remove(user);
            await db.SaveChangesAsync();
        });
        // 删除同样递增 UserEpoch，立即吊销该账号已建立的代理会话（设计 11.1）。
        runtime.IncrementUserEpoch(id);
        return ApiResults.Ok(null, "用户已删除");
    }

    private static async Task<IResult> ResetPasswordAsync(
        int projectId,
        int id,
        ResetPasswordRequest request,
        IDbContextFactory<AppDbContext> dbFactory,
        SqliteWriteGate gate,
        ProxyRuntimeState runtime)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        await ProjectGuard.RequireAsync(db, projectId, CancellationToken.None);
        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == id && u.ProjectId == projectId);
        if (user is null) throw new BusinessException(ErrorCodes.NotFound, Messages.UserNotFound);
        EndpointHelpers.ValidatePassword(request.Password, "请填写新密码");

        await gate.WriteAsync(async () =>
        {
            user.MysqlAuthString = MysqlNativePassword.CreateAuthString(request.Password!);
            await db.SaveChangesAsync();
        });
        // 重置密码视同凭据变更，旧会话必须立即失效（设计 11.1）。
        runtime.IncrementUserEpoch(id);
        return ApiResults.Ok(null, "密码已重置");
    }

    private static async Task<IResult> SetStatusAsync(
        int projectId,
        int id,
        StatusRequest request,
        IDbContextFactory<AppDbContext> dbFactory,
        SqliteWriteGate gate,
        ProxyRuntimeState runtime)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        await ProjectGuard.RequireAsync(db, projectId, CancellationToken.None);
        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == id && u.ProjectId == projectId);
        if (user is null) throw new BusinessException(ErrorCodes.NotFound, Messages.UserNotFound);

        var disabled = !request.Enabled && user.Enabled;
        await gate.WriteAsync(async () =>
        {
            user.Enabled = request.Enabled;
            await db.SaveChangesAsync();
        });
        // 仅在真正由启用转为停用时递增，避免重复停用造成无意义断连（设计 11.1）。
        if (disabled) runtime.IncrementUserEpoch(id);
        return ApiResults.Ok(null, request.Enabled ? "用户已启用" : "用户已停用");
    }
}
