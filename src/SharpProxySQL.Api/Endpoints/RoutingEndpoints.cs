using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using SharpProxySQL.Api.Contracts;
using SharpProxySQL.Api.Infrastructure;
using SharpProxySQL.Core.Contracts;
using SharpProxySQL.Core.Entities;
using SharpProxySQL.Core.Routing;
using SharpProxySQL.Data;
using SharpProxySQL.Proxy;

namespace SharpProxySQL.Api.Endpoints;

/// <summary>读写分离配置、SQL 规则与路由决策预览（设计 11.2 / 11.3 / 11.4）。</summary>
public static class RoutingEndpoints
{
    // 仅用于“路由测试”的纯决策实例，不复用数据面 RoutingEngine，避免测试影响线上状态。
    private static readonly RoutingEngine Engine = new();

    public static void MapRoutingEndpoints(this IEndpointRouteBuilder app)
    {
        // 内置规则定义随代码发布，全局只读；项目级规则与配置按项目隔离（设计 11.3）。
        var global = app.MapGroup("/api/routing").RequireAuthorization();
        global.MapGet("/builtin-rules", ListBuiltinRulesAsync);

        var group = app.MapGroup("/api/projects/{projectId:int}/routing").RequireAuthorization();
        group.MapGet("/config", GetConfigAsync);
        group.MapPut("/config", SaveConfigAsync);
        group.MapGet("/rules", ListRulesAsync);
        group.MapPost("/rules", CreateRuleAsync);
        group.MapPut("/rules/{id:int}", UpdateRuleAsync);
        group.MapPut("/rules/builtin/{key}", UpdateBuiltinRuleAsync);
        group.MapDelete("/rules/{id:int}", DeleteRuleAsync);
        group.MapPost("/test", TestAsync);
    }

    private static IResult ListBuiltinRulesAsync() =>
        ApiResults.Ok(BuiltinRoutingRules.Definitions.Select(DtoFactory.BuiltinDefinition).ToList());

    private static async Task<IResult> GetConfigAsync(
        int projectId,
        IDbContextFactory<AppDbContext> dbFactory)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        await ProjectGuard.RequireAsync(db, projectId, CancellationToken.None);
        var config = await db.RoutingConfigs.AsNoTracking()
            .FirstOrDefaultAsync(c => c.ProjectId == projectId);
        var weights = await BuildWeightsAsync(db, projectId);
        return ApiResults.Ok(ToDto(config, weights));
    }

    private static async Task<IResult> SaveConfigAsync(
        int projectId,
        RoutingConfigRequest request,
        IDbContextFactory<AppDbContext> dbFactory,
        SqliteWriteGate gate,
        ProjectConfigProvider configProvider)
    {
        // 策略与探测间隔先于项目校验做静态检查，避免无谓查库（设计 11.2）。
        var strategy = (request.Strategy ?? "").Trim();
        if (strategy is not ("roundRobin" or "weighted"))
            throw new BusinessException(ErrorCodes.Validation, "无效的负载均衡策略");
        var probeInterval = request.ProbeIntervalSec ?? 10;
        if (probeInterval is < 1 or > 3600)
            throw new BusinessException(ErrorCodes.Validation, "探测间隔需在 1-3600 秒之间");

        await using var db = await dbFactory.CreateDbContextAsync();
        await ProjectGuard.RequireAsync(db, projectId, CancellationToken.None);

        var slaves = await db.Connections.AsNoTracking()
            .Where(c => c.ProjectId == projectId && c.Role == "slave")
            .Select(c => c.Id)
            .ToListAsync();
        // 权重只能指向本项目从库；PUT 为全量语义，未列出的从库权重行将被删除（设计 11.2）。
        var weights = request.Weights ?? new List<RoutingWeightRequest>();
        if (weights.Count > 0)
        {
            if (weights.Select(w => w.ConnectionId).Distinct().Count() != weights.Count)
                throw new BusinessException(ErrorCodes.Validation, "权重配置存在重复连接");
            foreach (var weight in weights)
            {
                if (!slaves.Contains(weight.ConnectionId))
                    throw new BusinessException(ErrorCodes.Validation, "权重配置的连接必须是当前项目的从库");
                if (weight.Weight is < 1 or > 1000)
                    throw new BusinessException(ErrorCodes.Validation, "权重需在 1-1000 之间");
            }
        }

        await gate.WriteAsync(async () =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            var config = await db.RoutingConfigs.FirstOrDefaultAsync(c => c.ProjectId == projectId);
            if (config is null)
            {
                config = new RoutingConfig { ProjectId = projectId };
                db.RoutingConfigs.Add(config);
            }
            config.Strategy = strategy;
            config.RemoveFailedSlave = request.RemoveFailedSlave ?? true;
            config.ProbeIntervalSec = probeInterval;
            config.TransactionForceMaster = request.TransactionForceMaster ?? true;
            config.ForUpdateForceMaster = request.ForUpdateForceMaster ?? true;

            var existing = await db.RoutingWeights.Where(w => w.ProjectId == projectId).ToListAsync();
            db.RoutingWeights.RemoveRange(existing);
            // 注意：故障转移会为旧主库插入权重行，本接口的全量替换会将其删除（设计 11.2 / 14.5）。
            foreach (var weight in weights)
            {
                db.RoutingWeights.Add(new RoutingWeight
                {
                    ProjectId = projectId,
                    ConnectionId = weight.ConnectionId,
                    Weight = weight.Weight
                });
            }
            await db.SaveChangesAsync();
            await transaction.CommitAsync();
        });

        configProvider.Invalidate(projectId);
        var saved = await db.RoutingConfigs.AsNoTracking().FirstOrDefaultAsync(c => c.ProjectId == projectId);
        return ApiResults.Ok(ToDto(saved, await BuildWeightsAsync(db, projectId)), "读写分离策略已保存");
    }

    private static async Task<IResult> ListRulesAsync(
        int projectId,
        IDbContextFactory<AppDbContext> dbFactory)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        await ProjectGuard.RequireAsync(db, projectId, CancellationToken.None);
        var rows = await db.RoutingRules.AsNoTracking()
            .Where(r => r.ProjectId == projectId)
            .ToListAsync();
        var overrides = rows
            .Where(r => r.BuiltinKey is not null)
            .ToDictionary(r => r.BuiltinKey!, r => r.Enabled, StringComparer.OrdinalIgnoreCase);
        // 内置规则由代码定义，数据库只保存“停用覆盖行”；未覆盖即默认启用（设计 11.3）。
        var result = BuiltinRoutingRules.Definitions
            .Select(definition => DtoFactory.BuiltinRule(
                projectId, definition,
                !overrides.TryGetValue(definition.Key, out var enabled) || enabled))
            .ToList();
        result.AddRange(rows
            .Where(r => r.BuiltinKey is null && !r.Builtin)
            .OrderBy(r => r.Id)
            .Select(DtoFactory.Rule));
        return ApiResults.Ok(result);
    }

    private static async Task<IResult> CreateRuleAsync(
        int projectId,
        RoutingRuleRequest request,
        IDbContextFactory<AppDbContext> dbFactory,
        SqliteWriteGate gate,
        ProjectConfigProvider configProvider)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        await ProjectGuard.RequireAsync(db, projectId, CancellationToken.None);

        var matchType = (request.MatchType ?? "").Trim();
        var target = (request.Target ?? "").Trim();
        var sqlMode = string.IsNullOrWhiteSpace(request.SqlMode) ? "read" : request.SqlMode.Trim();
        var pattern = (request.Pattern ?? "").Trim();
        ValidateRule(matchType, target, sqlMode, pattern);

        var rule = new RoutingRule
        {
            ProjectId = projectId,
            Name = string.IsNullOrWhiteSpace(request.Name) ? "自定义规则" : request.Name.Trim(),
            MatchType = matchType,
            Pattern = pattern,
            Target = target,
            SqlMode = sqlMode,
            Description = (request.Description ?? "").Trim(),
            Builtin = false,
            Enabled = request.Enabled ?? true
        };
        await gate.WriteAsync(async () =>
        {
            db.RoutingRules.Add(rule);
            await db.SaveChangesAsync();
        });
        configProvider.Invalidate(projectId);
        return ApiResults.Ok(DtoFactory.Rule(rule), "规则已添加");
    }

    private static async Task<IResult> UpdateRuleAsync(
        int projectId,
        int id,
        RoutingRuleRequest request,
        IDbContextFactory<AppDbContext> dbFactory,
        SqliteWriteGate gate,
        ProjectConfigProvider configProvider)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        await ProjectGuard.RequireAsync(db, projectId, CancellationToken.None);
        var rule = await db.RoutingRules.FirstOrDefaultAsync(r =>
            r.Id == id && r.ProjectId == projectId && r.BuiltinKey == null);
        if (rule is null) throw new BusinessException(ErrorCodes.NotFound, "规则不存在");
        if (rule.Builtin)
            // 内置规则的匹配内容是代码资产，只允许改启用状态（设计 11.3）。
            throw new BusinessException(ErrorCodes.RuleViolation, "内置规则仅支持启用/停用");

        var matchType = string.IsNullOrWhiteSpace(request.MatchType) ? rule.MatchType : request.MatchType.Trim();
        var target = string.IsNullOrWhiteSpace(request.Target) ? rule.Target : request.Target.Trim();
        var sqlMode = string.IsNullOrWhiteSpace(request.SqlMode) ? rule.SqlMode : request.SqlMode.Trim();
        var pattern = request.Pattern is null ? rule.Pattern : request.Pattern.Trim();
        ValidateRule(matchType, target, sqlMode, pattern);

        await gate.WriteAsync(async () =>
        {
            if (request.Name is not null)
                rule.Name = string.IsNullOrWhiteSpace(request.Name) ? "自定义规则" : request.Name.Trim();
            rule.MatchType = matchType;
            rule.Target = target;
            rule.SqlMode = sqlMode;
            rule.Pattern = pattern;
            if (request.Description is not null) rule.Description = request.Description.Trim();
            if (request.Enabled is { } enabled) rule.Enabled = enabled;
            await db.SaveChangesAsync();
        });
        configProvider.Invalidate(projectId);
        return ApiResults.Ok(DtoFactory.Rule(rule), "规则已更新");
    }

    private static async Task<IResult> UpdateBuiltinRuleAsync(
        int projectId,
        string key,
        RoutingRuleRequest request,
        IDbContextFactory<AppDbContext> dbFactory,
        SqliteWriteGate gate,
        ProjectConfigProvider configProvider)
    {
        if (!BuiltinRoutingRules.TryGet(key, out var definition))
            throw new BusinessException(ErrorCodes.NotFound, "规则不存在");
        // 内置规则只接受 enabled 字段，任何匹配内容变更都拒绝，防止被当作自定义规则改写（设计 11.3）。
        if (request.Name is not null || request.MatchType is not null || request.Pattern is not null ||
            request.Target is not null || request.SqlMode is not null || request.Description is not null)
            throw new BusinessException(ErrorCodes.RuleViolation, "内置规则仅支持启用/停用");
        if (request.Enabled is not { } enabled)
            throw new BusinessException(ErrorCodes.Validation, "内置规则仅支持启用/停用");

        await using var db = await dbFactory.CreateDbContextAsync();
        await ProjectGuard.RequireAsync(db, projectId, CancellationToken.None);
        var rule = await db.RoutingRules.FirstOrDefaultAsync(r =>
            r.ProjectId == projectId && r.BuiltinKey == definition.Key);

        await gate.WriteAsync(async () =>
        {
            // 启用即删除停用覆盖行；停用则插入或复用覆盖行，保持数据最小（设计 11.3）。
            if (enabled)
            {
                if (rule is not null) db.RoutingRules.Remove(rule);
            }
            else if (rule is null)
            {
                db.RoutingRules.Add(BuiltinRoutingRules.CreateOverride(
                    projectId, definition, DateTimeOffset.UtcNow));
            }
            else
            {
                rule.Enabled = false;
            }
            await db.SaveChangesAsync();
        });

        configProvider.Invalidate(projectId);
        return ApiResults.Ok(DtoFactory.BuiltinRule(projectId, definition, enabled), "规则状态已更新");
    }

    private static async Task<IResult> DeleteRuleAsync(
        int projectId,
        int id,
        IDbContextFactory<AppDbContext> dbFactory,
        SqliteWriteGate gate,
        ProjectConfigProvider configProvider)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        await ProjectGuard.RequireAsync(db, projectId, CancellationToken.None);
        var rule = await db.RoutingRules.FirstOrDefaultAsync(r =>
            r.Id == id && r.ProjectId == projectId && r.BuiltinKey == null);
        if (rule is null) throw new BusinessException(ErrorCodes.NotFound, "规则不存在");
        if (rule.Builtin)
            // 内置规则只能停用，删除会让它因“无覆盖行”而重新启用（设计 11.3）。
            throw new BusinessException(ErrorCodes.RuleViolation, "内置规则只可停用，不可删除");

        await gate.WriteAsync(async () =>
        {
            db.RoutingRules.Remove(rule);
            await db.SaveChangesAsync();
        });
        configProvider.Invalidate(projectId);
        return ApiResults.Ok(null, "规则已删除");
    }

    private static async Task<IResult> TestAsync(
        int projectId,
        RoutingTestRequest request,
        IDbContextFactory<AppDbContext> dbFactory,
        BackendHealthTracker health)
    {
        var sql = (request.Sql ?? "").Trim();
        if (sql.Length == 0) throw new BusinessException(ErrorCodes.Validation, "请输入 SQL");

        await using var db = await dbFactory.CreateDbContextAsync();
        await ProjectGuard.RequireAsync(db, projectId, CancellationToken.None);

        var config = await db.RoutingConfigs.AsNoTracking().FirstOrDefaultAsync(c => c.ProjectId == projectId);
        var connections = await db.Connections.AsNoTracking()
            .Where(c => c.ProjectId == projectId)
            .OrderBy(c => c.Id)
            .ToListAsync();
        var weights = await db.RoutingWeights.AsNoTracking()
            .Where(w => w.ProjectId == projectId)
            .ToDictionaryAsync(w => w.ConnectionId, w => w.Weight);
        var ruleRows = await db.RoutingRules.AsNoTracking()
            .Where(r => r.ProjectId == projectId)
            .ToListAsync();
        var rules = BuiltinRoutingRules.BuildRuleInfos(ruleRows);

        var master = connections.FirstOrDefault(c => c.Role == "master");
        var slaves = connections.Where(c => c.Role == "slave").ToList();
        var candidates = slaves
            .Select(s => new CandidateNode(s.Id, s.Name, EndpointHelpers.WeightOf(weights, s.Id), health.IsHealthy(s.Id)))
            .ToList();

        var decision = Engine.Decide(sql, new RoutingContext(false, false, false), rules,
            config?.Strategy ?? "roundRobin", candidates, master?.Id);

        // 只返回决策结果，不真正执行 SQL；健康状态取数据面探活缓存（设计 11.4）。
        var node = decision.ConnectionId is { } connectionId
            ? connections.FirstOrDefault(c => c.Id == connectionId)?.Name ?? $"连接 #{connectionId}"
            : decision.Target == "master"
                ? master?.Name ?? "主库"
                : "无可用从库（将回退主库）";

        return ApiResults.Ok(new
        {
            target = decision.Target,
            node,
            rule = decision.RuleName,
            sqlType = decision.SqlType
        });
    }

    private static void ValidateRule(string matchType, string target, string sqlMode, string pattern)
    {
        // 枚举值白名单避免客户端传入数据面无法识别的目标；正则在保存前预编译校验（设计 11.3）。
        if (matchType is not ("prefix" or "regex"))
            throw new BusinessException(ErrorCodes.Validation, "请选择匹配方式");
        if (target is not ("master" or "slave"))
            throw new BusinessException(ErrorCodes.Validation, "请选择目标库");
        if (sqlMode is not ("read" or "write"))
            throw new BusinessException(ErrorCodes.Validation, "请选择 SQL 类型");
        if (pattern.Length == 0)
            throw new BusinessException(ErrorCodes.Validation, "请填写匹配内容");
        if (matchType == "prefix" && pattern.Length > 256)
            throw new BusinessException(ErrorCodes.Validation, "前缀匹配内容不能超过 256 个字符");
        if (matchType == "regex")
        {
            if (pattern.Length > 512)
                throw new BusinessException(ErrorCodes.Validation, "正则表达式不能超过 512 个字符");
            try
            {
                _ = RoutingEngine.CreateRegex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            }
            catch (ArgumentException)
            {
                throw new BusinessException(ErrorCodes.Validation, "正则表达式不合法");
            }
        }
    }

    private static RoutingConfigDto ToDto(RoutingConfig? config, List<WeightDto> weights) => new()
    {
        // 无配置行时返回与前端一致的默认值，configured=false，便于首次保存（设计 11.2）。
        Configured = config is not null,
        Strategy = config?.Strategy ?? "roundRobin",
        RemoveFailedSlave = config?.RemoveFailedSlave ?? true,
        ProbeIntervalSec = config?.ProbeIntervalSec ?? 10,
        TransactionForceMaster = config?.TransactionForceMaster ?? true,
        ForUpdateForceMaster = config?.ForUpdateForceMaster ?? true,
        Weights = weights
    };

    private static async Task<List<WeightDto>> BuildWeightsAsync(AppDbContext db, int projectId)
    {
        var slaves = await db.Connections.AsNoTracking()
            .Where(c => c.ProjectId == projectId && c.Role == "slave")
            .OrderBy(c => c.Id)
            .ToListAsync();
        var weights = await db.RoutingWeights.AsNoTracking()
            .Where(w => w.ProjectId == projectId)
            .ToDictionaryAsync(w => w.ConnectionId, w => w.Weight);
        return slaves.Select(s => new WeightDto
        {
            ConnectionId = s.Id,
            Name = s.Name,
            Weight = EndpointHelpers.WeightOf(weights, s.Id)
        }).ToList();
    }
}
