using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using SharpProxySQL.Core.Security;

namespace SharpProxySQL.Core.Routing;

/// <summary>路由规则快照（配置缓存产物）；内置规则无数据库 Id，用负数占位以保证排序稳定。</summary>
public sealed record RoutingRuleInfo(int Id, string Name, string MatchType, string Pattern, string Target, bool Builtin, bool Enabled);

/// <summary>参与从库选择的节点快照，Healthy=false 的节点本轮不参与。</summary>
public sealed record CandidateNode(int ConnectionId, string Name, int Weight, bool Healthy = true);

/// <summary>会话侧路由上下文；任一为真都说明本语句不能走从库（设计 8.7 步骤 1-2）。</summary>
public sealed record RoutingContext(bool InTransaction, bool AutocommitOff, bool Stateful);

/// <summary>路由结果：Target 取 master / slave；ConnectionId 仅在选中具体从库时非空。</summary>
public sealed record RoutingDecision(string Target, int? ConnectionId, string RuleName, string SqlType, string Reason)
{
    /// <summary>是否写目标，供写门与指标统计使用。</summary>
    public bool IsWrite => Target == "master";
}

/// <summary>
/// 8.7 routing pipeline: transaction/stateful → master, locking reads → master,
/// non-read / multi-statement → master, custom rules (Id desc) → builtin rules →
/// read fallback, slave fallback to master.
/// </summary>
public sealed class RoutingEngine
{
    // Decide 未接收 projectId，轮询计数以“首个从库 Id + 从库数量”作伪键，同拓扑内保持递增。
    private readonly ConcurrentDictionary<int, long> _roundRobin = new();

    // 规则正则在配置快照内是稳定的，缓存可避免每条 SQL 都重新编译；内置规则共 7 条，容量可控。
    private static readonly ConcurrentDictionary<string, Regex> RegexCache = new(StringComparer.Ordinal);

    /// <summary>按设计 8.7 的优先级顺序给出目标；slave 无健康节点时回退 master。</summary>
    public RoutingDecision Decide(
        string sql,
        RoutingContext context,
        IReadOnlyList<RoutingRuleInfo> rules,
        string strategy,
        IReadOnlyList<CandidateNode> slaves,
        int? masterConnectionId)
    {
        var analysis = SqlClassifier.Analyze(sql);
        var stripped = SqlClassifier.StripLeadingComments(sql);

        if (context.InTransaction || context.AutocommitOff)
            return Master("事务/autocommit=0 强制主库", analysis.SqlType, "事务内强制主库");
        if (analysis.IsStateful || context.Stateful)
            return Master("会话状态语句强制主库", analysis.SqlType, "会话状态语句");

        if (analysis.HasLockingRead)
            return Master("锁定读强制主库", analysis.SqlType, "FOR UPDATE / FOR SHARE");

        // 规则只决定“读流量走主库还是从库”。写语句与多语句（首关键字是读但后接写）必须
        // 在主库执行，否则一条自定义 slave 规则就能把写操作送到从库造成数据分叉。
        if (!analysis.IsRead)
            return Master("内置写规则", analysis.SqlType, "写语句路由到主库");
        if (analysis.IsMultiStatement)
            return Master("内置写规则", analysis.SqlType, "多语句强制主库");

        // 自定义规则整体优先于内置规则；组内均按 Id 倒序匹配，一条 SQL 只命中第一条。
        var enabledRules = rules.Where(r => r.Enabled).ToList();
        var custom = enabledRules.Where(r => !r.Builtin).OrderByDescending(r => r.Id);
        var builtin = enabledRules.Where(r => r.Builtin).OrderByDescending(r => r.Id);

        foreach (var rule in custom.Concat(builtin))
        {
            if (!Matches(rule, stripped)) continue;
            if (rule.Target == "slave")
            {
                var node = PickSlave(strategy, slaves);
                if (node is null) return Master(rule.Name, analysis.SqlType, "无可用从库，回退主库");
                return new RoutingDecision("slave", node.ConnectionId, rule.Name, analysis.SqlType, $"命中规则 {rule.Name}");
            }
            return new RoutingDecision("master", masterConnectionId, rule.Name, analysis.SqlType, $"命中规则 {rule.Name}");
        }

        // 兜底读流量：若对应的内置读规则被项目显式停用，这里不能再绕过它把读送回从库。
        if (BuiltinReadRuleEnabled(analysis.FirstKeyword, rules))
        {
            var node = PickSlave(strategy, slaves);
            if (node is null) return Master("内置读规则", analysis.SqlType, "无可用从库，回退主库");
            return new RoutingDecision("slave", node.ConnectionId, "内置读规则", analysis.SqlType, "读语句路由到从库");
        }

        return Master("内置写规则", analysis.SqlType, "内置读规则已停用，读语句回退主库");
    }

    /// <summary>
    /// 判断某读关键字对应的内置规则是否仍启用；DESC/DESCRIBE 没有独立内置规则，
    /// 沿用读流量默认路由（与 EXPLAIN 语义一致）。
    /// </summary>
    private static bool BuiltinReadRuleEnabled(string keyword, IReadOnlyList<RoutingRuleInfo> rules)
    {
        if (keyword.Equals("DESC", StringComparison.OrdinalIgnoreCase) ||
            keyword.Equals("DESCRIBE", StringComparison.OrdinalIgnoreCase))
            return true;

        var rule = rules.FirstOrDefault(r => r.Builtin && r.Target == "slave" &&
                                             string.Equals(r.Pattern, keyword, StringComparison.OrdinalIgnoreCase));
        return rule is null || rule.Enabled;
    }

    /// <summary>构造主库决策；主库目标不绑定具体连接，由写路由在发送前解析。</summary>
    public RoutingDecision Master(string ruleName, string sqlType, string reason) =>
        new("master", null, ruleName, sqlType, reason);

    /// <summary>按 prefix / regex 匹配已去除前导注释的 SQL；异常正则或超时一律视为不匹配。</summary>
    public static bool Matches(RoutingRuleInfo rule, string strippedSql)
    {
        try
        {
            if (rule.MatchType == "prefix")
                return strippedSql.StartsWith(rule.Pattern, StringComparison.OrdinalIgnoreCase);

            var regex = RegexCache.GetOrAdd(rule.Pattern, pattern =>
                CreateRegex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant));
            return regex.IsMatch(strippedSql);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    /// <summary>优先 NonBacktracking 以规避灾难性回溯；不支持的构造回退普通模式，仍保留 50ms 超时。</summary>
    public static Regex CreateRegex(string pattern, RegexOptions options)
    {
        try
        {
            return new Regex(pattern, options | RegexOptions.NonBacktracking, TimeSpan.FromMilliseconds(50));
        }
        catch (NotSupportedException)
        {
            return new Regex(pattern, options, TimeSpan.FromMilliseconds(50));
        }
    }

    /// <summary>按策略从健康从库中选择节点；无健康节点返回 null，由调用方回退主库。</summary>
    public CandidateNode? PickSlave(string strategy, IReadOnlyList<CandidateNode> slaves)
    {
        var available = slaves.Where(s => s.Healthy).ToList();
        if (available.Count == 0) return null;
        if (available.Count == 1) return available[0];

        if (strategy == "weighted")
        {
            var total = available.Sum(s => Math.Max(0, s.Weight));
            if (total <= 0) return available[0];
            // 权重累积随机：在 [1, total] 取点，落在哪段累积区间就选哪个节点。
            var pick = Random.Shared.Next(1, total + 1);
            var cumulative = 0;
            foreach (var node in available)
            {
                cumulative += Math.Max(0, node.Weight);
                if (pick <= cumulative) return node;
            }
            return available[^1];
        }

        var key = slaves.Count == 0 ? 0 : slaves[0].ConnectionId ^ slaves.Count;
        var counter = _roundRobin.AddOrUpdate(key, 1, (_, value) => value + 1);
        return available[(int)((counter - 1) % available.Count)];
    }
}
