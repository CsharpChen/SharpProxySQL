namespace SharpProxySQL.Core.Security;

/// <summary>Console admin password hashing. bcrypt work factor 12 (design 5.6.2/18.2).</summary>
public static class AdminPasswordHasher
{
    // 工作因子 12 为设计约定的强度/登录耗时平衡点；调整只影响新哈希，旧哈希仍可校验。
    private const int WorkFactor = 12;
    // 预生成的假哈希，用于用户不存在时仍执行一次等价耗时的校验。
    private static readonly string DummyHash = BCrypt.Net.BCrypt.HashPassword("dummy-password-value", WorkFactor);

    public static string Hash(string password) => BCrypt.Net.BCrypt.HashPassword(password, WorkFactor);

    /// <summary>校验密码；非法哈希格式按校验失败处理，避免异常泄漏账号是否存在。</summary>
    public static bool Verify(string password, string hash)
    {
        try
        {
            return BCrypt.Net.BCrypt.Verify(password, hash);
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>Runs a real bcrypt verification even when the user does not exist (timing equalization).</summary>
    public static void VerifyDummy(string password)
    {
        _ = BCrypt.Net.BCrypt.Verify(password, DummyHash);
    }
}
