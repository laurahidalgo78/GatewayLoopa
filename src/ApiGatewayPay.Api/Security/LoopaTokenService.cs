using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using ApiGatewayPay.Core.Common;
using ApiGatewayPay.Core.Ports.Loopa;
using ApiGatewayPay.Core.UseCases.Loopa;
using ApiGatewayPay.Infrastructure.Security;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace ApiGatewayPay.Api.Security;

/// <summary>Claims propios de los tokens de Loopa (además de sub, tid y scope).</summary>
public static class LoopaClaims
{
    public const string SecurityGroup = "sgid";
    public const string Role = "role";
    public const string Session = "sid";

    /// <summary>Contexto de Loopa del token: usuario (sub), comercio (tid), grupo de seguridad, rol y sesión.</summary>
    public static LoopaContext GetLoopaContext(this HttpContext http)
    {
        var claims = http.RequestServices.GetRequiredService<IOptionsMonitor<AuthOptions>>().CurrentValue.Claims;
        var user = http.User;
        var subject = user.FindFirst("sub")?.Value ?? throw new AppException(ErrorKind.Unauthorized, "unauthenticated", "Autenticación requerida.");
        var commerceId = user.FindFirst(claims.Tenant)?.Value;
        if (commerceId is not { Length: > 0 and <= 64 } || !commerceId.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-'))
            throw AppException.Forbidden("tenant_required", "El token no contiene un comercio válido.");
        if (!Guid.TryParseExact(user.FindFirst(Session)?.Value, "N", out var sessionId) ||
            user.FindFirst(SecurityGroup)?.Value is not { Length: > 0 } securityGroupId ||
            user.FindFirst(Role)?.Value is not { Length: > 0 } role)
            throw AppException.Forbidden("loopa_session_required", "Se requiere una sesión de Loopa.");
        return new LoopaContext(sessionId, subject, commerceId, securityGroupId, role);
    }
}

public sealed record LoopaTokenResponse(
    [property: JsonPropertyName("access_token")] string AccessToken,
    [property: JsonPropertyName("token_type")] string TokenType,
    [property: JsonPropertyName("expires_in")] int ExpiresIn,
    [property: JsonPropertyName("refresh_token")] string RefreshToken,
    [property: JsonPropertyName("scope")] string Scope,
    [property: JsonPropertyName("role")] string Role,
    [property: JsonPropertyName("comercio_id")] string CommerceId);

/// <summary>
/// Emisor de tokens de Loopa. El usuario se autentica contra SuiteCRM; el gateway emite su propio JWT
/// (ES256) con user_id, comercio (tid), grupo de seguridad (sgid), rol y scopes, más un refresh token opaco con rotación
/// y detección de reutilización. Los tokens de SuiteCRM nunca llegan al cliente: quedan cifrados en la sesión (sid).
/// </summary>
public sealed class LoopaTokenService(
    IOptionsMonitor<AuthOptions> options, GatewaySigningKey signingKey, LoopaLoginService login, ILoopaSessionStore sessions,
    RefreshTokenService refreshTokens, IMemoryCache cache, TimeProvider time, ILogger<LoopaTokenService> logger)
{
    private const string PasswordAcr = "urn:agp:loa:pwd";
    private static readonly string[] PasswordAmr = ["pwd"];

    /// <returns>null si las credenciales no son válidas o el usuario está bloqueado temporalmente (mismo resultado: sin enumeración).</returns>
    public async Task<LoopaTokenResponse?> LoginAsync(string username, string password, string? commerceId, CancellationToken ct)
    {
        var o = options.CurrentValue.Loopa;
        var lockKey = "loopa-login-fail:" + username.Trim().ToLowerInvariant();
        if (cache.TryGetValue(lockKey, out int failures) && failures >= o.MaxFailedLogins)
        {
            logger.LogWarning("Inicio de sesión de Loopa bloqueado temporalmente por intentos fallidos");
            return null;
        }

        var session = await login.LoginAsync(username, password, commerceId, TimeSpan.FromHours(o.SessionHours), ct);
        if (session is null)
        {
            cache.Set(lockKey, failures + 1, TimeSpan.FromMinutes(o.LockoutMinutes));
            Infrastructure.Telemetry.AppMetrics.AuthFailure("invalid_grant");
            return null;
        }
        cache.Remove(lockKey);

        var now = time.GetUtcNow().UtcDateTime;
        var grant = new SessionGrant(session.UserId, session.CommerceId, string.Join(' ', session.Scopes), "pwd", PasswordAcr, now);
        var refresh = await refreshTokens.IssueAsync(grant, TimeSpan.FromMinutes(o.RefreshTokenMinutes), session.ExpiresAt - now, ct,
            familyId: session.Id, familyExpiresAt: session.ExpiresAt);
        return Issue(session, now, refresh);
    }

    public async Task<LoopaTokenResponse?> RefreshAsync(string refreshToken, CancellationToken ct)
    {
        var rotated = await refreshTokens.RotateAsync(refreshToken, TimeSpan.FromMinutes(options.CurrentValue.Loopa.RefreshTokenMinutes), ct);
        if (rotated is null) return null;
        var session = await sessions.GetActiveAsync(rotated.Value.FamilyId, ct);
        if (session is null)
        {
            // La sesión se cerró (logout o credencial de SuiteCRM vencida): el refresh token recién emitido tampoco debe servir.
            await refreshTokens.RevokeAsync(rotated.Value.NewToken, ct);
            return null;
        }
        return Issue(session, rotated.Value.Grant.AuthTime, rotated.Value.NewToken);
    }

    public async Task LogoutAsync(string refreshToken, CancellationToken ct)
    {
        if (await refreshTokens.RevokeAsync(refreshToken, ct) is { } sessionId) await sessions.RevokeAsync(sessionId, ct);
    }

    private LoopaTokenResponse Issue(LoopaSession session, DateTime authTime, string refreshToken)
    {
        var o = options.CurrentValue;
        var now = time.GetUtcNow().UtcDateTime;
        var expires = now.AddMinutes(o.Loopa.AccessTokenMinutes);
        if (expires > session.ExpiresAt) expires = session.ExpiresAt;
        var scope = string.Join(' ', session.Scopes);
        var token = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = o.Loopa.Issuer,
            Audience = o.Loopa.Audience,
            IssuedAt = now,
            NotBefore = now,
            Expires = expires,
            SigningCredentials = new SigningCredentials(signingKey.Key, SecurityAlgorithms.EcdsaSha256),
            Claims = new Dictionary<string, object>
            {
                ["sub"] = session.UserId,
                [o.Claims.Tenant] = session.CommerceId,
                [o.Claims.Scope] = scope,
                [LoopaClaims.SecurityGroup] = session.SecurityGroupId,
                [LoopaClaims.Role] = session.Role,
                [LoopaClaims.Session] = session.Id.ToString("N"),
                ["amr"] = PasswordAmr,
                ["acr"] = PasswordAcr,
                ["auth_time"] = new DateTimeOffset(DateTime.SpecifyKind(authTime, DateTimeKind.Utc)).ToUnixTimeSeconds(),
                ["jti"] = Guid.NewGuid().ToString("N"),
            },
        });
        return new LoopaTokenResponse(token, "Bearer", (int)(expires - now).TotalSeconds, refreshToken, scope, session.Role, session.CommerceId);
    }
}

/// <summary>Validación de arranque de los perfiles de Loopa: claves únicas y solo scopes conocidos.</summary>
public static partial class LoopaAuthConfiguration
{
    public static void EnsureValid(IConfiguration config)
    {
        var errors = new List<string>();
        var roles = config.GetSection(LoopaAccessOptions.Section).Get<LoopaAccessOptions>()?.Roles ?? [];
        if (roles.Count == 0) errors.Add("Loopa:Access:Roles no define ningún perfil.");
        foreach (var role in roles)
        {
            if (!RoleKey().IsMatch(role.Key)) errors.Add($"Loopa:Access:Roles: clave de perfil inválida ({role.Key}).");
            if (string.IsNullOrWhiteSpace(role.AclRoleName)) errors.Add($"Loopa:Access:Roles:{role.Key}: falta AclRoleName.");
            errors.AddRange(role.Scopes.Where(s => !Scopes.Loopa.Contains(s)).Select(s => $"Loopa:Access:Roles:{role.Key}: scope desconocido ({s})."));
        }
        errors.AddRange(roles.GroupBy(r => r.Key).Where(g => g.Count() > 1).Select(g => $"Loopa:Access:Roles: perfil duplicado ({g.Key})."));
        if (errors.Count > 0)
            throw new InvalidOperationException("Configuración de Loopa:Access inválida:\n - " + string.Join("\n - ", errors));
    }

    [GeneratedRegex("^[a-z][a-z_]{1,31}$")]
    private static partial Regex RoleKey();
}
