using SharpProxySQL.Core.Entities;
using SharpProxySQL.Core.Routing;

namespace SharpProxySQL.Data;

/// <summary>
/// The seven builtin routing rules are shared by every project (design 9.3 / 11.3).
/// The database only stores a project-level override when a builtin rule is disabled.
/// </summary>
public static class BuiltinRoutingRules
{
    /// <summary>内置规则定义；Key 是稳定标识，前端与覆盖行均以它引用。</summary>
    public sealed record Definition(
        string Key, string Name, string MatchType, string Pattern, string Target, string SqlMode, string Description);

    /// <summary>固定七条内置规则：读类指向从库，写类与 DDL 指向主库（设计 11.3）。</summary>
    public static readonly IReadOnlyList<Definition> Definitions = new[]
    {
        new Definition("select", "SELECT 查询", "prefix", "SELECT", "slave", "read", "内置：SELECT → 从库"),
        new Definition("show", "SHOW 查询", "prefix", "SHOW", "slave", "read", "内置：SHOW → 从库"),
        new Definition("explain", "EXPLAIN 查询", "prefix", "EXPLAIN", "slave", "read", "内置：EXPLAIN → 从库"),
        new Definition("insert", "INSERT 写入", "prefix", "INSERT", "master", "write", "内置：INSERT → 主库"),
        new Definition("update", "UPDATE 写入", "prefix", "UPDATE", "master", "write", "内置：UPDATE → 主库"),
        new Definition("delete", "DELETE 写入", "prefix", "DELETE", "master", "write", "内置：DELETE → 主库"),
        new Definition("ddl", "DDL 语句", "regex", "^(CREATE|ALTER|DROP|TRUNCATE|RENAME)\\b", "master", "write",
            "内置：DDL → 主库")
    };

    /// <summary>按 Key 查定义（大小写不敏感），用于内置规则的启停接口。</summary>
    public static bool TryGet(string key, out Definition definition)
    {
        foreach (var item in Definitions)
        {
            if (!string.Equals(item.Key, key, StringComparison.OrdinalIgnoreCase)) continue;
            definition = item;
            return true;
        }
        definition = null!;
        return false;
    }

    /// <summary>生成停用覆盖行（Enabled=false）；重新启用时删除该行即可恢复内置默认。</summary>
    public static RoutingRule CreateOverride(int projectId, Definition definition, DateTimeOffset now) => new()
    {
        ProjectId = projectId,
        BuiltinKey = definition.Key,
        Name = definition.Name,
        MatchType = definition.MatchType,
        Pattern = definition.Pattern,
        Target = definition.Target,
        SqlMode = definition.SqlMode,
        Description = definition.Description,
        Builtin = true,
        Enabled = false,
        CreatedAt = now
    };

    /// <summary>组装路由引擎使用的规则列表：内置在前、自定义在后；内置用负数 Id 占位。</summary>
    public static List<RoutingRuleInfo> BuildRuleInfos(IReadOnlyCollection<RoutingRule> projectRules)
    {
        // 只关心项目是否停用某条内置规则；覆盖行本身不参与匹配，故不输出到结果。
        var overrides = projectRules
            .Where(r => r.BuiltinKey is not null)
            .ToDictionary(r => r.BuiltinKey!, r => r.Enabled, StringComparer.OrdinalIgnoreCase);

        var result = new List<RoutingRuleInfo>(Definitions.Count + projectRules.Count);
        for (var index = 0; index < Definitions.Count; index++)
        {
            var definition = Definitions[index];
            // 负数 Id 从 -1 递减，确保与自定义规则的真实 Id 不冲突。
            result.Add(new RoutingRuleInfo(
                -(index + 1), definition.Name, definition.MatchType, definition.Pattern, definition.Target, true,
                !overrides.TryGetValue(definition.Key, out var enabled) || enabled));
        }

        result.AddRange(projectRules
            .Where(r => r.BuiltinKey is null && !r.Builtin)
            .OrderBy(r => r.Id)
            .Select(r => new RoutingRuleInfo(r.Id, r.Name, r.MatchType, r.Pattern, r.Target, false, r.Enabled)));
        return result;
    }
}
