using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using SharpProxySQL.Api.Infrastructure;
using SharpProxySQL.Api.Services;
using SharpProxySQL.Core.Contracts;
using SharpProxySQL.Core.Entities;
using SharpProxySQL.Core.Security;
using SharpProxySQL.Data;

namespace SharpProxySQL.Api.Endpoints;

/// <summary>端点层共用的名称/密码校验、加密连接串解析与项目摘要组装（设计 6.4 / 9.2 / 10.3）。</summary>
internal static partial class EndpointHelpers
{
    // 限定用户名与复制主机的字符集，避免控制字符或异常通配进入鉴权与授权语句（设计 18.4）。
    private static readonly Regex UserNamePattern = new("^[A-Za-z0-9._-]{1,32}$", RegexOptions.Compiled);
    private static readonly Regex AdminNamePattern = new("^[A-Za-z0-9._-]{3,32}$", RegexOptions.Compiled);
    private static readonly Regex ReplicationHostPattern = new("^[A-Za-z0-9.%:_-]{1,255}$", RegexOptions.Compiled);

    /// <summary>代理账号（Users）用户名：字母/数字/点/下划线/短横线，1~32 位（设计 11.1）。</summary>
    public static bool IsValidProxyUsername(string name) => UserNamePattern.IsMatch(name);

    /// <summary>控制台管理员用户名：同字符集但至少 3 位，避免过短账号（设计 7.3）。</summary>
    public static bool IsValidAdminUsername(string name) => AdminNamePattern.IsMatch(name);

    /// <summary>复制账号 Host 允许 % 通配与 IPv6 冒号（设计 12.3）。</summary>
    public static bool IsValidReplicationHost(string host) => ReplicationHostPattern.IsMatch(host);

    /// <summary>密码只做非空与长度上限校验，不在此处做强度策略。</summary>
    public static void ValidatePassword(string? password, string requiredMessage)
    {
        // 只约束非空与上限 128；强度策略由前端提示，避免历史账号被后端拒绝（设计 7.3 / 11.1）。
        if (string.IsNullOrEmpty(password))
            throw new BusinessException(ErrorCodes.Validation, requiredMessage);
        if (password.Length > 128)
            throw new BusinessException(ErrorCodes.Validation, "密码长度不能超过 128 个字符");
    }

    /// <summary>解密连接串；失败时不抛异常而是回退实体列并置 decrypted=false，保证列表/编辑页可用。</summary>
    public static ParsedConnectionString ParseProtected(
        ConnectionStringProtector protector, Connection connection, out bool decrypted)
    {
        try
        {
            var parsed = ConnectionStringParser.Parse(protector.Unprotect(connection.ConnectionStringCipher));
            decrypted = true;
            return parsed;
        }
        catch (Exception)
        {
            // 解密失败（如主密钥更换）时回退到连接行上的元数据，保证列表页可读（设计 10.3）。
            decrypted = false;
            var parsed = new ParsedConnectionString
            {
                Server = connection.Server,
                Port = connection.Port,
                Database = connection.Database,
                Uid = connection.Uid,
                Charset = connection.Charset
            };
            return parsed;
        }
    }

    /// <summary>读取从库读权重；未配置时用默认 100（设计 11.6）。</summary>
    public static int WeightOf(IReadOnlyDictionary<int, int> weights, int connectionId) =>
        weights.TryGetValue(connectionId, out var weight) ? weight : 100;

    /// <summary>组装项目列表摘要：一次查询取拓扑，复制状态走 CompositeStatusAsync 的降级逻辑（设计 9.2）。</summary>
    public static async Task<ProjectSummaryDto> BuildProjectSummaryAsync(
        AppDbContext db,
        Project project,
        ReplicationService replication,
        CancellationToken cancellationToken)
    {
        // 摘要同时汇总拓扑与复制判定：关系缺失为 none，其余由服务综合 IO/SQL 与延迟（设计 9.2）。
        var connections = await db.Connections.AsNoTracking()
            .Where(c => c.ProjectId == project.Id)
            .ToListAsync(cancellationToken);
        var master = connections.FirstOrDefault(c => c.Role == "master");
        var relation = await db.ReplicationRelations.AsNoTracking()
            .FirstOrDefaultAsync(r => r.ProjectId == project.Id, cancellationToken);
        var routingExists = await db.RoutingConfigs.AsNoTracking()
            .AnyAsync(r => r.ProjectId == project.Id, cancellationToken);
        var failoverExists = await db.FailoverConfigs.AsNoTracking()
            .AnyAsync(r => r.ProjectId == project.Id, cancellationToken);

        var replicationStatus = relation is null
            ? "none"
            : await replication.CompositeStatusAsync(project.Id, cancellationToken);

        return new ProjectSummaryDto
        {
            Id = project.Id,
            Name = project.Name,
            DisplayName = project.DisplayName,
            Note = project.Note,
            Enabled = project.Enabled,
            ProxyEnabled = project.ProxyEnabled,
            CreatedAt = project.CreatedAt,
            UpdatedAt = project.UpdatedAt,
            MasterAddress = master is null ? "" : $"{master.Server}:{master.Port}",
            SlaveCount = connections.Count(c => c.Role == "slave"),
            MasterCount = master is null ? 0 : 1,
            ReplicationStatus = replicationStatus,
            GtidMode = relation?.GtidMode ?? "",
            RoutingConfigured = routingExists,
            FailoverConfigured = failoverExists
        };
    }
}
