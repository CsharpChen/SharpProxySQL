using System.Security.Cryptography;
using System.Text;

namespace SharpProxySQL.Core.Security;

/// <summary>
/// AES-256-GCM protection for connection strings (design 10.3). Stored format: enc:v1:base64(nonce||cipher||tag).
/// </summary>
public sealed class ConnectionStringProtector
{
    // 版本前缀便于将来更换算法时识别旧密文。
    private const string Prefix = "enc:v1:";
    // AAD 绑定用途，防止密文被挪用到其他字段仍能解密。
    private static readonly byte[] Aad = Encoding.UTF8.GetBytes("SharpProxySQL.ConnectionString");
    private readonly byte[] _key;

    public ConnectionStringProtector(byte[] key)
    {
        if (key.Length != 32) throw new ArgumentException("AES-256 key must be 32 bytes", nameof(key));
        _key = key;
    }

    /// <summary>读取主密钥文件，不存在则生成 32 字节随机密钥并尽量收紧文件权限。</summary>
    public static byte[] LoadOrCreateKey(string keyStorePath)
    {
        var fullPath = Path.GetFullPath(keyStorePath);
        if (File.Exists(fullPath))
        {
            var existing = File.ReadAllBytes(fullPath);
            if (existing.Length == 32) return existing;
            throw new InvalidOperationException($"密钥文件格式不正确：{fullPath}");
        }

        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        var key = RandomNumberGenerator.GetBytes(32);
        File.WriteAllBytes(fullPath, key);
        TryRestrictPermissions(fullPath);
        return key;
    }

    /// <summary>尽力收紧权限（Windows ACL / Unix 0600）；失败不阻断启动。</summary>
    private static void TryRestrictPermissions(string path)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var info = new FileInfo(path);
                var security = info.GetAccessControl();
                security.SetAccessRuleProtection(true, false);
                var current = System.Security.Principal.WindowsIdentity.GetCurrent().User;
                if (current is not null)
                {
                    security.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
                        current, System.Security.AccessControl.FileSystemRights.FullControl,
                        System.Security.AccessControl.AccessControlType.Allow));
                }
                info.SetAccessControl(security);
            }
            else
            {
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
        }
        catch (Exception)
        {
            // Best effort only; the file still contains a random key.
        }
    }

    /// <summary>加密明文连接串，输出 enc:v1: 前缀的 Base64（nonce 12 + 密文 + tag 16）。</summary>
    public string Protect(string plaintext)
    {
        var plain = Encoding.UTF8.GetBytes(plaintext);
        var nonce = RandomNumberGenerator.GetBytes(12);
        var cipher = new byte[plain.Length];
        var tag = new byte[16];
        using var aes = new AesGcm(_key, 16);
        aes.Encrypt(nonce, plain, cipher, tag, Aad);
        var payload = new byte[nonce.Length + cipher.Length + tag.Length];
        Buffer.BlockCopy(nonce, 0, payload, 0, nonce.Length);
        Buffer.BlockCopy(cipher, 0, payload, nonce.Length, cipher.Length);
        Buffer.BlockCopy(tag, 0, payload, nonce.Length + cipher.Length, tag.Length);
        return Prefix + Convert.ToBase64String(payload);
    }

    /// <summary>解密连接串；格式或长度非法直接抛 CryptographicException，不返回部分明文。</summary>
    public string Unprotect(string protectedText)
    {
        if (string.IsNullOrWhiteSpace(protectedText)) return "";
        if (!protectedText.StartsWith(Prefix, StringComparison.Ordinal))
            throw new CryptographicException("连接串密文格式不正确");
        var payload = Convert.FromBase64String(protectedText[Prefix.Length..]);
        if (payload.Length < 12 + 16) throw new CryptographicException("连接串密文长度不正确");
        var nonce = payload.AsSpan(0, 12);
        var cipher = payload.AsSpan(12, payload.Length - 12 - 16);
        var tag = payload.AsSpan(payload.Length - 16, 16);
        var plain = new byte[cipher.Length];
        using var aes = new AesGcm(_key, 16);
        aes.Decrypt(nonce, cipher, tag, plain, Aad);
        return Encoding.UTF8.GetString(plain);
    }
}
