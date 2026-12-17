using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using GroupBuyLedger.Api.Contracts;
using GroupBuyLedger.Api.Data;
using GroupBuyLedger.Api.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;

namespace GroupBuyLedger.Api.Modules;

public sealed record JwtSettings(
    string Issuer,
    string Audience,
    string SigningKey,
    int ExpirationMinutes = 120);

/// <summary>
/// 團主身分驗證與 JWT 簽發模組。
/// </summary>
public sealed class AuthModule
{
    private readonly LedgerDbContext _db;
    private readonly JwtSettings _jwtSettings;

    public AuthModule(LedgerDbContext db, JwtSettings jwtSettings)
    {
        _db = db;
        _jwtSettings = jwtSettings;
    }

    public async Task<LoginResponse> LoginAsync(LoginRequest request, CancellationToken ct)
    {
        var normalizedEmail = request.Email.Trim().ToLowerInvariant();

        // 全程透過 EF Core 參數化查詢，絕不拼接 SQL 字串
        var host = await _db.Hosts
            .AsNoTracking()
            .FirstOrDefaultAsync(h => h.Email == normalizedEmail, ct);

        if (host is null || !SecurityPrimitives.VerifySecret(request.Password, host.PasswordHash))
        {
            // 統一錯誤訊息，不揭露帳號是否存在
            throw DomainException.Unauthorized("INVALID_CREDENTIALS", "帳號或密碼錯誤。");
        }

        var now = DateTime.UtcNow;
        var expiresAt = now.AddMinutes(_jwtSettings.ExpirationMinutes);

        var claims = new[]
        {
            new Claim(JwtRegisteredClaimNames.Sub, host.Id.ToString()),
            new Claim(ClaimTypes.NameIdentifier, host.Id.ToString()),
            new Claim(JwtRegisteredClaimNames.Email, host.Email),
            new Claim("display_name", host.DisplayName),
            new Claim(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString("N"))
        };

        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(_jwtSettings.SigningKey));
        var credentials = new SigningCredentials(key, SecurityAlgorithms.HmacSha256);

        var token = new JwtSecurityToken(
            issuer: _jwtSettings.Issuer,
            audience: _jwtSettings.Audience,
            claims: claims,
            notBefore: now,
            expires: expiresAt,
            signingCredentials: credentials);

        var accessToken = new JwtSecurityTokenHandler().WriteToken(token);

        return new LoginResponse(
            AccessToken: accessToken,
            TokenType: "Bearer",
            ExpiresAtUtc: expiresAt,
            HostId: host.Id,
            DisplayName: host.DisplayName,
            Email: host.Email);
    }
}
