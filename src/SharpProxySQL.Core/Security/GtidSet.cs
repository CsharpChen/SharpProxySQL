namespace SharpProxySQL.Core.Security;

/// <summary>GTID set parsing and containment checks (design 12.6).</summary>
public static class GtidSet
{
    /// <summary>
    /// 判断 executed 是否覆盖 retrieved 的全部区间；任一集合为空或无法解析时返回 null（不判对齐）。
    /// </summary>
    public static bool? Contains(string? executed, string? retrieved)
    {
        if (string.IsNullOrWhiteSpace(executed) || string.IsNullOrWhiteSpace(retrieved)) return null;
        var executedMap = Parse(executed);
        var retrievedMap = Parse(retrieved);
        if (executedMap.Count == 0 || retrievedMap.Count == 0) return null;

        foreach (var (uuid, ranges) in retrievedMap)
        {
            if (!executedMap.TryGetValue(uuid, out var executedRanges)) return false;
            foreach (var (start, end) in ranges)
            {
                // Parse 已合并相邻/重叠区间，这里要求单个已执行区间完整覆盖该区间。
                var covered = executedRanges.Any(r => r.Start <= start && r.End >= end);
                if (!covered) return false;
            }
        }
        return true;
    }

    /// <summary>
    /// 故障转移、复制监控与向导 Step 5 共用的追平判定：Retrieved 为空且 Executed 非空表示没有待应用事务，视为已追平；
    /// Executed 也为空说明从库尚无任何数据，保守判为未追平（设计 12.6 / 14.3）。
    /// </summary>
    public static bool IsCaughtUp(string? executed, string? retrieved)
    {
        // Executed 必须是可解析的集合，避免把格式异常的值当作“无待应用事务”而误判追平。
        if (string.IsNullOrWhiteSpace(retrieved))
            return !string.IsNullOrWhiteSpace(executed) && Parse(executed).Count > 0;
        return Contains(executed, retrieved) == true;
    }

    /// <summary>判断 subset 是否完全被 superset 覆盖；空 subset 视为安全，用于回归前 GTID 分歧校验（设计 14.9）。</summary>
    public static bool IsSubset(string? subset, string? superset)
    {
        if (string.IsNullOrWhiteSpace(subset)) return true;
        return Contains(superset, subset) == true;
    }

    /// <summary>
    /// 解析 uuid:1-5:7 与 MySQL 8.4 标签形式 uuid:tag:1-5 的 GTID 集合。
    /// 任一语法片段非法时返回空字典（调用方据此判为“无法判定”），绝不静默丢弃片段，
    /// 否则丢失的事务会让覆盖判定错误地显示为已追平。
    /// </summary>
    public static Dictionary<string, List<(long Start, long End)>> Parse(string gtidSet)
    {
        var result = new Dictionary<string, List<(long, long)>>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in gtidSet.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (entry.Length == 0) continue;

            var pieces = entry.Split(':');
            if (pieces.Length < 2) return new Dictionary<string, List<(long, long)>>(StringComparer.OrdinalIgnoreCase);

            var uuid = pieces[0].Trim();
            if (uuid.Length == 0) return new Dictionary<string, List<(long, long)>>(StringComparer.OrdinalIgnoreCase);

            // 标签 GTID 的标签是独立命名空间，必须并入键参与比较，否则不同标签的事务会被误认为同一序列。
            // 标签允许字母/数字/下划线，但纯数字标签与经典区间写法无法区分，MySQL 也不允许纯数字标签。
            var index = 1;
            var key = uuid;
            if (pieces.Length >= 3 && !LooksLikeInterval(pieces[1]))
            {
                var tag = pieces[1].Trim();
                if (!IsValidTag(tag)) return new Dictionary<string, List<(long, long)>>(StringComparer.OrdinalIgnoreCase);
                key = uuid + ":" + tag;
                index = 2;
            }

            if (!result.TryGetValue(key, out var ranges))
            {
                ranges = new List<(long, long)>();
                result[key] = ranges;
            }

            var before = ranges.Count;
            for (; index < pieces.Length; index++)
            {
                if (!TryParseRange(pieces[index].Trim(), out var start, out var end))
                    return new Dictionary<string, List<(long, long)>>(StringComparer.OrdinalIgnoreCase);
                ranges.Add((start, end));
            }
            if (ranges.Count == before) return new Dictionary<string, List<(long, long)>>(StringComparer.OrdinalIgnoreCase);
        }

        // 合并同一 UUID（含标签）下的相邻/重叠区间，避免 executed 分段输出导致覆盖判定误判为未追平。
        foreach (var key in result.Keys)
            result[key] = Normalize(result[key]);
        return result;
    }

    /// <summary>纯数字与连字符组成的片段是区间（如 1-5），否则视为标签。</summary>
    private static bool LooksLikeInterval(string piece)
    {
        var value = piece.Trim();
        if (value.Length == 0) return false;
        foreach (var ch in value)
        {
            if (!char.IsAsciiDigit(ch) && ch != '-') return false;
        }
        return true;
    }

    /// <summary>MySQL 8.4 标签仅允许字母、数字与下划线，且不能是纯数字。</summary>
    private static bool IsValidTag(string tag)
    {
        if (tag.Length == 0) return false;
        var hasNonDigit = false;
        foreach (var ch in tag)
        {
            if (ch != '_' && !char.IsAsciiLetterOrDigit(ch)) return false;
            if (!char.IsAsciiDigit(ch)) hasNonDigit = true;
        }
        return hasNonDigit;
    }

    /// <summary>解析单笔事务（5）或区间（5-9）；负数、倒序区间均视为非法。</summary>
    private static bool TryParseRange(string part, out long start, out long end)
    {
        start = 0;
        end = 0;
        if (part.Length == 0) return false;
        var dash = part.IndexOf('-');
        if (dash < 0)
        {
            if (!long.TryParse(part, out start) || start < 0) return false;
            end = start;
            return true;
        }
        return long.TryParse(part[..dash], out start) && long.TryParse(part[(dash + 1)..], out end) &&
               start >= 0 && end >= start;
    }

    /// <summary>按起点排序并合并相邻/重叠区间，产出规范化的覆盖区间列表。</summary>
    private static List<(long Start, long End)> Normalize(List<(long Start, long End)> ranges)
    {
        if (ranges.Count <= 1) return ranges;
        ranges.Sort((left, right) => left.Start.CompareTo(right.Start));
        var merged = new List<(long Start, long End)>(ranges.Count);
        foreach (var range in ranges)
        {
            if (merged.Count > 0)
            {
                var last = merged[^1];
                var adjacentOrOverlapping = range.Start <= last.End ||
                                            (range.Start > 0 && range.Start - 1 == last.End);
                if (adjacentOrOverlapping)
                {
                    if (range.End > last.End) merged[^1] = (last.Start, range.End);
                    continue;
                }
            }
            merged.Add(range);
        }
        return merged;
    }
}
