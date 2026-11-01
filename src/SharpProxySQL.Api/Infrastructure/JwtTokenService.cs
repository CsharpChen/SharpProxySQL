using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using Microsoft.IdentityModel.Tokens;
using SharpProxySQL.Core.Entities;

namespace SharpProxySQL.Api.Infrastructure;

/// <summary>控制台 JWT 配置；签名密钥不足 32 字节视为不可用，由 Program.cs 回退到 secrets/jwt.key（设计 7.2）。</summary>
public sealed class JwtOptions
{
    public string Issuer { get; set; } = "SharpProxySQL";
    public string Audience { get; set; } = "SharpProxySQL.Console";
    public string SigningKey { get; set; } = "";
    public int ExpiresMinutes { get; set; } = 720;

    /// <summary>HMAC-SHA256 要求至少 256 位密钥，过短则拒绝签发。</summary>
    public bool IsUsable => Encoding.UTF8.GetByteCount(SigningKey) >= 32;
}

/// <summary>签发管理员访问令牌；有效期钳制在 5 分钟到 7 天之间（设计 7.2）。</summary>
public sealed class JwtTokenService
{
    private readonly JwtOptions _options;

    public JwtTokenService(JwtOptions options) => _options = options;

    /// <summary>签发令牌并返回过期时间；权限固定为 admin，JTI 用于区分会话。</summary>
    public (string Token, DateTimeOffset ExpiresAt) Create(AdminUser user)
    {
        var expires = DateTimeOffset.UtcNow.AddMinutes(Math.Clamp(_options.ExpiresMinutes, 5, 10080));
        var creds = new SigningCredentials(
            new SymmetricSecurityKey(Encoding.UTF8.GetBytes(_options.SigningKey)),
            SecurityAlgorithms.HmacSha256);

        var token = new JwtSecurityToken(
            issuer: _options.Issuer,
            audience: _options.Audience,
            claims: new[]
            {
                new Claim(JwtRegisteredClaimNames.Sub, user.Id.ToString()),
                new Claim(JwtRegisteredClaimNames.UniqueName, user.Username),
                new Claim(ClaimTypes.Name, user.Username),
                new Claim(ClaimTypes.Role, "admin"),
                new Claim(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString("N"))
            },
            // 允许 5 秒时钟偏差，避免校验端时间略慢导致令牌“尚未生效”。
            notBefore: DateTime.UtcNow.AddSeconds(-5),
            expires: expires.UtcDateTime,
            signingCredentials: creds);

        return (new JwtSecurityTokenHandler().WriteToken(token), expires);
    }
}
