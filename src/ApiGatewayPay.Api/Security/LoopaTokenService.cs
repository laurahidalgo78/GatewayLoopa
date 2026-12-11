using System.Text.Json.Serialization;
using ApiGatewayPay.Core.Common;
using ApiGatewayPay.Core.Ports.Loopa;
using ApiGatewayPay.Core.UseCases.Loopa;
using ApiGatewayPay.Infrastructure.Security;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace ApiGatewayPay.Api.Security;

/// <summary>Claims propios de los tokens de Loopa (además de sub, tid y scope). No hay rol: los permisos los decide SuiteCRM.</summary>
public static class LoopaClaims
{
    /// <summary>Grupo de seguridad del comercio en SuiteCRM (solo si el comercio lo tiene).</summary>
    public const string SecurityGroup = "sgid";
    public const string Session = "sid";

    /// <summary>Contexto de Loopa del token: usuario (sub), comercio (tid) y sesión (sid).</summary>
    public static LoopaContext GetLoopaContext(this HttpContext http)
    {
        var claims = http.RequestServices.GetRequiredService<IOptionsMonitor<AuthOptions>>().CurrentValue.Claims;
        var user = http.User;
        var subject = user.FindFirst("sub")?.Value ?? throw new AppException(ErrorKind.Unauthorized, "unauthenticated", "Autenticación requerida.");
        var commerceId = user.FindFirst(claims.Tenant)?.Value;
        if (commerceId is not { Length: > 0 and <= 64 } || !commerceId.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-'))
            throw AppException.Forbidden("tenant_required", "El token no contiene un comercio válido.");
        if (!Guid.TryParseExact(user.FindFirst(Session)?.Value, "N", out var sessionId))
            throw AppException.Forbidden("loopa_session_required", "Se requiere una sesión de Loopa.");
        return new LoopaContext(sessionId, subject, commerceId);
    }
}

public sealed record LoopaTokenResponse(
    [property: JsonPropertyName("access_token")] string AccessToken,
    [property: JsonPropertyName("token_type")] string TokenType,
    [property: JsonPropertyName("expires_in")] int ExpiresIn,
    [property: JsonPropertyName("refresh_token")] string RefreshToken,
    [property: JsonPropertyName("scope")] string Scope,
    [property: JsonPropertyName("comercio_id")] string CommerceId,
    [property: JsonPropertyName("comercio_nombre")] string? CommerceName = null);

/// <summary>
/// Emisor de tokens de Loopa. El usuario se autentica contra SuiteCRM; el gateway emite su propio JWT (ES256) con user_id,
/// comercio (tid) y grupo de seguridad del comercio (sgid), más un refresh token opaco con rotación y detección de
/// reutilización. Toda sesión recibe todos los scopes del gateway: qué puede hacer cada usuario lo decide SuiteCRM con su
/// propio token, que nunca llega al cliente (queda cifrado en la sesión, sid).
/// </summary>
public sealed class LoopaTokenService(
    IOptionsMonitor<AuthOptions> options, GatewaySigningKey signingKey, LoopaLoginService login, ILoopaSessionStore sessions,
    RefreshTokenService refreshTokens, IMemoryCache cache, TimeProvider time, ILogger<LoopaTokenService> logger)
{
    private const string PasswordAcr = "urn:agp:loa:pwd";
    private static readonly string AllScopes = string.Join(' ', Scopes.Loopa);
    private static readonly string[] PasswordAmr = ["pwd"];

    /// <returns>null si las credenciales no son válidas o el usuario está bloqueado temporalmente (mismo resultado: sin enumeración).</returns>
    public async Task<LoopaTokenResponse?> LoginAsync(string username, string password, string commerceId, CancellationToken ct)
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
        var grant = new SessionGrant(session.UserId, session.CommerceId, AllScopes, "pwd", PasswordAcr, now);
        var refresh = await refreshTokens.IssueAsync(grant, TimeSpan.FromMinutes(o.RefreshTokenMinutes), session.Id, session.ExpiresAt, ct);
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
        var claims = new Dictionary<string, object>
        {
            ["sub"] = session.UserId,
            [o.Claims.Tenant] = session.CommerceId,
            [o.Claims.Scope] = AllScopes,
            [LoopaClaims.Session] = session.Id.ToString("N"),
            ["amr"] = PasswordAmr,
            ["acr"] = PasswordAcr,
            ["auth_time"] = new DateTimeOffset(DateTime.SpecifyKind(authTime, DateTimeKind.Utc)).ToUnixTimeSeconds(),
            ["jti"] = Guid.NewGuid().ToString("N"),
        };
        if (session.SecurityGroupId is { Length: > 0 } securityGroupId) claims[LoopaClaims.SecurityGroup] = securityGroupId;
        var token = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = o.Loopa.Issuer,
            Audience = o.Loopa.Audience,
            IssuedAt = now,
            NotBefore = now,
            Expires = expires,
            SigningCredentials = new SigningCredentials(signingKey.Key, SecurityAlgorithms.EcdsaSha256),
            Claims = claims,
        });
        return new LoopaTokenResponse(token, "Bearer", (int)(expires - now).TotalSeconds, refreshToken, AllScopes, session.CommerceId, session.CommerceName);
    }
}
