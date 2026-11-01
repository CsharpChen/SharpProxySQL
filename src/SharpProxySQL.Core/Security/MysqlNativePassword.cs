using System.Security.Cryptography;
using System.Text;

namespace SharpProxySQL.Core.Security;

/// <summary>mysql_native_password verifier generation and challenge verification (design 8.4).</summary>
public static class MysqlNativePassword
{
    /// <summary>按 mysql_native_password 规则生成 verifier：* + SHA1(SHA1(password))。</summary>
    public static string CreateAuthString(string password)
    {
        var stage1 = SHA1.HashData(Encoding.UTF8.GetBytes(password));
        var stage2 = SHA1.HashData(stage1);
        return "*" + Convert.ToHexString(stage2);
    }

    /// <summary>从 verifier 提取 stage2；长度或前缀不符返回 null，视为不可校验。</summary>
    public static byte[]? ExtractStage2(string authString)
    {
        if (string.IsNullOrWhiteSpace(authString)) return null;
        var hex = authString.Trim();
        if (!hex.StartsWith('*') || hex.Length != 41) return null;
        try
        {
            var bytes = Convert.FromHexString(hex[1..]);
            return bytes.Length == 20 ? bytes : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    /// <summary>Verifies the 20-byte token from HandshakeResponse41 against the stored verifier.</summary>
    public static bool VerifyToken(string storedAuthString, ReadOnlySpan<byte> scramble, ReadOnlySpan<byte> token)
    {
        var stage2 = ExtractStage2(storedAuthString);
        if (stage2 is null || token.Length != 20 || scramble.Length == 0) return false;

        var buffer = new byte[scramble.Length + 20];
        scramble.CopyTo(buffer);
        stage2.CopyTo(buffer, scramble.Length);
        var salt = SHA1.HashData(buffer);

        // token = stage1 XOR SHA1(scramble + stage2)，异或还原 stage1 后再哈希比对。
        var stage1 = new byte[20];
        for (var i = 0; i < 20; i++) stage1[i] = (byte)(token[i] ^ salt[i]);
        var candidate = SHA1.HashData(stage1);
        // 固定时间比较，避免通过响应耗时侧信道推测 verifier。
        return CryptographicOperations.FixedTimeEquals(candidate, stage2);
    }
}
