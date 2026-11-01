using System.Text.RegularExpressions;

namespace SharpProxySQL.Core.Routing;

/// <summary>单条 SQL 的分类结果，供路由与审计共用。</summary>
public sealed record SqlAnalysis(
    string FirstKeyword,
    bool IsRead,
    bool IsStateful,
    bool HasLockingRead,
    bool IsMultiStatement,
    bool AutocommitOff,
    bool AutocommitOn)
{
    /// <summary>审计落库的语句类型：read / write。</summary>
    public string SqlType => IsRead ? "read" : "write";
}

/// <summary>SQL classification used by routing and audit (design 8.7).</summary>
public static partial class SqlClassifier
{
    // 仅这些首关键字可安全走从库；DESC/DESCRIBE 与 SHOW 同属元数据读取。
    private static readonly HashSet<string> ReadKeywords = new(StringComparer.OrdinalIgnoreCase)
        { "SELECT", "SHOW", "EXPLAIN", "DESC", "DESCRIBE" };

    // 会话或连接状态类语句：在从库执行会与主库状态分叉，故一律强制主库。
    private static readonly HashSet<string> StatefulKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "SET", "USE", "BEGIN", "COMMIT", "ROLLBACK", "SAVEPOINT", "RELEASE", "LOCK", "UNLOCK",
        "PREPARE", "EXECUTE", "DEALLOCATE", "CALL", "LOAD", "XA"
    };

    // 允许 FOR 与 UPDATE/SHARE 之间插入块注释（FOR /* x */ UPDATE），避免绕过主库强制。
    [GeneratedRegex(@"\bFOR\s+(?:/\*[\s\S]*?\*/\s*)*(UPDATE|SHARE)\b|\bLOCK\s+IN\s+SHARE\s+MODE\b",
        RegexOptions.IgnoreCase)]
    private static partial Regex LockingReadRegex();

    // 用于判断 WITH（CTE）语句内部是否夹带写操作，避免把数据修改误判为读。
    [GeneratedRegex(@"\b(INSERT|UPDATE|DELETE|REPLACE|MERGE|CREATE|ALTER|DROP|TRUNCATE|CALL|LOAD)\b", RegexOptions.IgnoreCase)]
    private static partial Regex WriteKeywordRegex();

    // EXPLAIN ANALYZE（MySQL 8.0.18+）会真实执行语句，需结合写关键字判断是否为写操作。
    [GeneratedRegex(@"\bANALYZE\b", RegexOptions.IgnoreCase)]
    private static partial Regex AnalyzeKeywordRegex();

    // SELECT ... INTO OUTFILE/DUMPFILE 会在服务端落盘，属于有副作用的语句，必须走主库。
    [GeneratedRegex(@"\bINTO\s+(OUTFILE|DUMPFILE)\b", RegexOptions.IgnoreCase)]
    private static partial Regex SelectIntoFileRegex();

    // 识别 SET autocommit 的各种写法：SESSION/LOCAL 前缀、@@autocommit、@@session.autocommit、
    // "=" 或 ":=" 赋值；需与真实会话状态保持一致，漏判会让事务内语句跑到从库。
    [GeneratedRegex(@"^\s*SET\s+(?:SESSION\s+|@@(?:SESSION\.|LOCAL\.)?|LOCAL\s+)?AUTOCOMMIT\s*:?=\s*([01]|ON|OFF)\b",
        RegexOptions.IgnoreCase)]
    private static partial Regex AutocommitRegex();

    /// <summary>分析单条 SQL；空串按不可识别处理（走主库）。</summary>
    public static SqlAnalysis Analyze(string? sql)
    {
        var text = sql ?? "";
        var stripped = StripLeadingComments(text);
        var keyword = FirstKeyword(stripped);
        // START TRANSACTION 的首关键字是 START，需额外比对第二个词才算会话状态语句。
        var isStateful = StatefulKeywords.Contains(keyword) ||
                         (keyword.Equals("START", StringComparison.OrdinalIgnoreCase) && StartsWithWord(stripped, "START", 1, "TRANSACTION"));

        var isRead = ReadKeywords.Contains(keyword);
        // WITH 语句按内部是否出现写关键字判定；保守起见命中写关键字即走主库。
        if (keyword.Equals("WITH", StringComparison.OrdinalIgnoreCase))
        {
            isRead = !WriteKeywordRegex().IsMatch(stripped);
        }
        // EXPLAIN ANALYZE 会执行被解释的语句，DML 会产生真实写入，不能当作只读。
        else if (keyword.Equals("EXPLAIN", StringComparison.OrdinalIgnoreCase) &&
                 AnalyzeKeywordRegex().IsMatch(stripped) &&
                 WriteKeywordRegex().IsMatch(stripped))
        {
            isRead = false;
        }
        // SELECT ... INTO OUTFILE/DUMPFILE 在服务端生成文件，属于有副作用的语句。
        else if (isRead && SelectIntoFileRegex().IsMatch(stripped))
        {
            isRead = false;
        }

        var autocommit = AutocommitRegex().Match(stripped);
        var off = false;
        var on = false;
        if (autocommit.Success)
        {
            var value = autocommit.Groups[1].Value;
            off = value == "0" || value.Equals("OFF", StringComparison.OrdinalIgnoreCase);
            on = value == "1" || value.Equals("ON", StringComparison.OrdinalIgnoreCase);
        }

        return new SqlAnalysis(
            keyword.ToUpperInvariant(),
            isRead,
            isStateful,
            LockingReadRegex().IsMatch(stripped),
            IsMultiStatement(stripped),
            off,
            on);
    }

    /// <summary>去除前导空白与注释（#、-- 后跟空白、块注释），使首关键字判定不受注释干扰。</summary>
    public static string StripLeadingComments(string sql)
    {
        var index = 0;
        while (index < sql.Length)
        {
            while (index < sql.Length && char.IsWhiteSpace(sql[index])) index++;
            if (index >= sql.Length) break;

            if (sql[index] == '#')
            {
                index = SkipToLineEnd(sql, index);
                continue;
            }
            // MySQL 要求 "--" 后必须是空白或控制字符，否则是减号表达式而非注释。
            if (sql[index] == '-' && index + 1 < sql.Length && sql[index + 1] == '-' &&
                (index + 2 >= sql.Length || char.IsWhiteSpace(sql[index + 2]) || char.IsControl(sql[index + 2])))
            {
                index = SkipToLineEnd(sql, index);
                continue;
            }
            if (sql[index] == '/' && index + 1 < sql.Length && sql[index + 1] == '*')
            {
                var end = sql.IndexOf("*/", index + 2, StringComparison.Ordinal);
                index = end < 0 ? sql.Length : end + 2;
                continue;
            }
            break;
        }
        return sql[index..];
    }

    private static int SkipToLineEnd(string sql, int index)
    {
        var newline = sql.IndexOf('\n', index);
        return newline < 0 ? sql.Length : newline + 1;
    }

    /// <summary>取第一个由字母开头的词，跳过前导括号等符号（如 (SELECT 1)）。</summary>
    private static string FirstKeyword(string sql)
    {
        var index = 0;
        while (index < sql.Length && !char.IsLetter(sql[index])) index++;
        var start = index;
        while (index < sql.Length && (char.IsLetterOrDigit(sql[index]) || sql[index] == '_')) index++;
        return sql[start..index];
    }

    /// <summary>跳过 first 及其后 skipWords 个词，判断下一个词是否为 expected（用于 START TRANSACTION）。</summary>
    private static bool StartsWithWord(string sql, string first, int skipWords, string expected)
    {
        var index = sql.IndexOf(first, StringComparison.OrdinalIgnoreCase);
        if (index < 0) return false;
        index += first.Length;
        for (var i = 0; i < skipWords; i++)
        {
            while (index < sql.Length && (char.IsWhiteSpace(sql[index]) || sql[index] == '/')) index++;
            while (index < sql.Length && !char.IsWhiteSpace(sql[index])) index++;
        }
        while (index < sql.Length && char.IsWhiteSpace(sql[index])) index++;
        return sql.AsSpan(index).StartsWith(expected, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>True when the statement contains more than one statement (semicolon followed by content).</summary>
    public static bool IsMultiStatement(string sql)
    {
        // 状态机扫描：引号字符串与注释内的分号不算语句分隔，转义用反斜杠跳过。
        var inSingle = false;
        var inDouble = false;
        var inBacktick = false;
        var inComment = false;
        for (var i = 0; i < sql.Length; i++)
        {
            var c = sql[i];
            if (inComment)
            {
                if (c == '*' && i + 1 < sql.Length && sql[i + 1] == '/') { inComment = false; i++; }
                continue;
            }
            if (inSingle)
            {
                if (c == '\\') { i++; continue; }
                if (c == '\'') inSingle = false;
                continue;
            }
            if (inDouble)
            {
                if (c == '\\') { i++; continue; }
                if (c == '"') inDouble = false;
                continue;
            }
            if (inBacktick)
            {
                if (c == '`') inBacktick = false;
                continue;
            }
            // 行注释内的分号不是语句分隔；跳到行尾后由循环继续扫描。
            if (c == '#')
            {
                i = SkipToLineEnd(sql, i) - 1;
                continue;
            }
            if (c == '-' && i + 1 < sql.Length && sql[i + 1] == '-' &&
                (i + 2 >= sql.Length || char.IsWhiteSpace(sql[i + 2]) || char.IsControl(sql[i + 2])))
            {
                i = SkipToLineEnd(sql, i) - 1;
                continue;
            }
            if (c == '\'') { inSingle = true; continue; }
            if (c == '"') { inDouble = true; continue; }
            if (c == '`') { inBacktick = true; continue; }
            if (c == '/' && i + 1 < sql.Length && sql[i + 1] == '*') { inComment = true; i++; continue; }
            if (c == ';')
                return HasContentAfter(sql, i + 1);
        }
        return false;
    }

    /// <summary>判断分号之后除空白与注释外是否还有内容（即是否存在第二条语句）。</summary>
    private static bool HasContentAfter(string sql, int index)
    {
        while (index < sql.Length)
        {
            if (char.IsWhiteSpace(sql[index])) { index++; continue; }
            if (sql[index] == '#') { index = SkipToLineEnd(sql, index); continue; }
            if (sql[index] == '-' && index + 1 < sql.Length && sql[index + 1] == '-' &&
                (index + 2 >= sql.Length || char.IsWhiteSpace(sql[index + 2]) || char.IsControl(sql[index + 2])))
            {
                index = SkipToLineEnd(sql, index);
                continue;
            }
            if (sql[index] == '/' && index + 1 < sql.Length && sql[index + 1] == '*')
            {
                var end = sql.IndexOf("*/", index + 2, StringComparison.Ordinal);
                // 未闭合块注释视为尾部注释，其后没有可执行内容。
                if (end < 0) return false;
                index = end + 2;
                continue;
            }
            return true;
        }
        return false;
    }
}
