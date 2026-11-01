using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using SharpProxySQL.Core.Contracts;
using SharpProxySQL.Core.Entities;
using SharpProxySQL.Core.Security;
using SharpProxySQL.Data;

namespace SharpProxySQL.Api.Infrastructure;

/// <summary>项目入口守卫：存在性校验与项目名校验（设计 9.3）。</summary>
internal static partial class ProjectGuard
{
    // 项目名限制为字母/下划线开头，避免生成非法标识符或路径片段。
    private static readonly Regex NamePattern = new("^[A-Za-z_][A-Za-z0-9_]{0,63}$", RegexOptions.Compiled);

    public static bool IsValidProjectName(string name) => NamePattern.IsMatch(name);

    /// <summary>只读校验项目存在，缺失即抛 404；用于所有项目级端点入口。</summary>
    public static async Task<Project> RequireAsync(AppDbContext db, int projectId, CancellationToken cancellationToken)
    {
        var project = await db.Projects.AsNoTracking().FirstOrDefaultAsync(p => p.Id == projectId, cancellationToken);
        if (project is null) throw new BusinessException(ErrorCodes.NotFound, Messages.ProjectNotFound);
        return project;
    }

    /// <summary>返回被跟踪实体供更新，调用方负责 SaveChanges。</summary>
    public static async Task<Project> RequireTrackedAsync(AppDbContext db, int projectId, CancellationToken cancellationToken)
    {
        var project = await db.Projects.FirstOrDefaultAsync(p => p.Id == projectId, cancellationToken);
        if (project is null) throw new BusinessException(ErrorCodes.NotFound, Messages.ProjectNotFound);
        return project;
    }
}

/// <summary>编辑时 ****** 占位密码的还原：只从本项目已存密文取回，密码本身不落前端（设计 10.5）。</summary>
internal static class PasswordResolution
{
    /// <summary>
    /// The edit dialog sends Pwd=****** to mean "keep the stored password" (design 10.5).
    /// Resolves it from the same connection (or a connection with the same endpoint) inside the project.
    /// </summary>
    public static async Task<ParsedConnectionString> ResolveAsync(
        AppDbContext db,
        ConnectionStringProtector protector,
        int projectId,
        ParsedConnectionString parsed,
        int? selfConnectionId,
        CancellationToken cancellationToken)
    {
        if (!ConnectionStringParser.HasMaskedPassword(parsed)) return parsed;

        Connection? stored = null;
        if (selfConnectionId is { } id)
            stored = await db.Connections.AsNoTracking()
                .FirstOrDefaultAsync(c => c.Id == id && c.ProjectId == projectId, cancellationToken);

        if (stored is null)
        {
            // 未提供自身连接 ID 时按 server+port+uid 匹配项目内已存连接，尽量复用已有密码。
            var candidates = await db.Connections.AsNoTracking()
                .Where(c => c.ProjectId == projectId)
                .OrderBy(c => c.Id)
                .ToListAsync(cancellationToken);
            stored = candidates.FirstOrDefault(c =>
                string.Equals(c.Server, parsed.Server, StringComparison.OrdinalIgnoreCase) &&
                c.Port == parsed.Port &&
                string.Equals(c.Uid, parsed.Uid, StringComparison.OrdinalIgnoreCase));
        }

        if (stored is null)
            throw new BusinessException(ErrorCodes.Validation, "请填写密码");

        var plain = protector.Unprotect(stored.ConnectionStringCipher);
        parsed.Password = ConnectionStringParser.Parse(plain).Password;
        return parsed;
    }
}
