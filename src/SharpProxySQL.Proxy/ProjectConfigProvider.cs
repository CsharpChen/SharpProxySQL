using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SharpProxySQL.Core.Routing;
using SharpProxySQL.Core.Runtime;
using SharpProxySQL.Core.Security;
using SharpProxySQL.Data;

namespace SharpProxySQL.Proxy;

/// <summary>Caches the routing topology / credentials for each project (2 s TTL, design 8.7).</summary>
public sealed class ProjectConfigProvider
{
    private static readonly TimeSpan Ttl = TimeSpan.FromSeconds(2);
    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly ConnectionStringProtector _protector;
    private readonly ProxyRuntimeState _runtime;
    private readonly ILogger<ProjectConfigProvider> _logger;
    private readonly ConcurrentDictionary<int, ProjectConfig> _cache = new();

    public ProjectConfigProvider(
        IDbContextFactory<AppDbContext> dbFactory,
        ConnectionStringProtector protector,
        ProxyRuntimeState runtime,
        ILogger<ProjectConfigProvider> logger)
    {
        _dbFactory = dbFactory;
        _protector = protector;
        _runtime = runtime;
        _logger = logger;
    }

    /// <summary>配置变更后主动失效单个项目的缓存，避免等待 2 秒 TTL。</summary>
    public void Invalidate(int projectId) => _cache.TryRemove(projectId, out _);
    /// <summary>全量失效，用于连接/规则/权重等可能影响多个项目的批量变更。</summary>
    public void InvalidateAll() => _cache.Clear();

    /// <summary>读取项目拓扑快照；写目标优先取运行时切换结果，允许早于拓扑落库生效（设计 14.4 步骤 4）。</summary>
    public async Task<ProjectConfig?> GetAsync(int projectId, CancellationToken cancellationToken)
    {
        if (_cache.TryGetValue(projectId, out var cached) && DateTimeOffset.UtcNow - cached.LoadedAt < Ttl)
            return cached;

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var project = await db.Projects.AsNoTracking().FirstOrDefaultAsync(p => p.Id == projectId, cancellationToken);
        if (project is null)
        {
            _cache.TryRemove(projectId, out _);
            return null;
        }

        var connections = await db.Connections.AsNoTracking()
            .Where(c => c.ProjectId == projectId).OrderBy(c => c.Id).ToListAsync(cancellationToken);
        var routing = await db.RoutingConfigs.AsNoTracking().FirstOrDefaultAsync(r => r.ProjectId == projectId, cancellationToken);
        var weights = await db.RoutingWeights.AsNoTracking().Where(w => w.ProjectId == projectId)
            .ToDictionaryAsync(w => w.ConnectionId, w => w.Weight, cancellationToken);
        var ruleRows = await db.RoutingRules.AsNoTracking().Where(r => r.ProjectId == projectId)
            .ToListAsync(cancellationToken);
        var rules = BuiltinRoutingRules.BuildRuleInfos(ruleRows);
        var relation = await db.ReplicationRelations.AsNoTracking().FirstOrDefaultAsync(r => r.ProjectId == projectId, cancellationToken);

        var endpoints = new List<ConnectionEndpoint>();
        foreach (var connection in connections)
        {
            try
            {
                var parsed = ConnectionStringParser.Parse(_protector.Unprotect(connection.ConnectionStringCipher));
                endpoints.Add(new ConnectionEndpoint(
                    connection.Id, connection.Name, connection.Role,
                    parsed.Server, parsed.Port, parsed.Uid, parsed.Password,
                    connection.Database, connection.Charset, connection.MaxConnections,
                    connection.Enabled, _runtime.ConnectionEpoch(connection.Id), connection.ServerVersion ?? ""));
            }
            catch (Exception ex)
            {
                _logger.LogWarning("连接 {ConnectionId} 解密失败：{Reason}", connection.Id, ex.GetType().Name);
            }
        }

        var master = endpoints.FirstOrDefault(e => e.Role == "master");
        var slaves = endpoints.Where(e => e.Role == "slave").ToList();
        // A completed failover switches the write target before the topology rows are rewritten (design 14.4 step 4).
        if (_runtime.SwitchState(projectId).NewMasterConnectionId is { } switchedMasterId)
        {
            var switched = endpoints.FirstOrDefault(e => e.ConnectionId == switchedMasterId);
            if (switched is not null)
            {
                master = switched;
                slaves = slaves.Where(s => s.ConnectionId != switchedMasterId).ToList();
            }
        }

        var config = new ProjectConfig(
            project.Id, project.Name, project.Enabled, project.ProxyEnabled,
            master,
            slaves,
            routing?.Strategy ?? "roundRobin",
            weights,
            rules,
            relation?.GtidMode ?? "OFF",
            routing?.RemoveFailedSlave ?? true,
            routing?.ProbeIntervalSec ?? 10,
            DateTimeOffset.UtcNow);

        _cache[projectId] = config;
        return config;
    }
}
