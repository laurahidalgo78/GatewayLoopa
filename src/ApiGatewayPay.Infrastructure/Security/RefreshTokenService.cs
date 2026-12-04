using System.Security.Cryptography;
using System.Text;
using ApiGatewayPay.Core.Ports.External;
using ApiGatewayPay.Infrastructure.Crypto;
using ApiGatewayPay.Infrastructure.Redis;

namespace ApiGatewayPay.Infrastructure.Security;

/// <summary>Datos de la sesión original. auth_time y amr NO se renuevan al refrescar: un refresh no equivale a MFA.</summary>
public sealed record SessionGrant(string Subject, string TenantId, string Scopes, string Amr, string Acr, DateTime AuthTime);

/// <summary>
/// Refresh tokens opacos en Redis con rotación en cada uso y detección de reutilización: presentar un token ya usado revoca
/// toda la familia (indicio de robo, RFC 9700 §4.14). Solo se guarda su SHA-256. La familia es la sesión: su clave existe
/// mientras la sesión esté vigente, y borrarla invalida todos sus tokens. Cada token se conserva hasta el fin de la familia
/// para poder detectar su reutilización aunque ya haya vencido.
/// </summary>
public sealed class RefreshTokenService(IRedisStore redis, IAlertNotifier alerts, TimeProvider time)
{
    /// <summary>Primer refresh token de una sesión: abre la familia, que vence con la sesión.</summary>
    public Task<string> IssueAsync(SessionGrant grant, TimeSpan lifetime, Guid familyId, DateTime familyExpiresAt, CancellationToken ct) =>
        WriteAsync(grant, lifetime, familyId, familyExpiresAt, openFamily: true);

    /// <returns>FamilyId identifica la sesión: se mantiene en todas las rotaciones.</returns>
    public async Task<(SessionGrant Grant, string NewToken, Guid FamilyId)?> RotateAsync(string token, TimeSpan lifetime, CancellationToken ct)
    {
        var key = RedisKeys.RefreshToken(Hash(token));
        if (await redis.GetHashAsync(key) is not { } t || RedisFormat.ParseDate(t["expiresAt"]) <= time.GetUtcNow().UtcDateTime) return null;
        var familyId = Guid.ParseExact(t["family"], "N");
        var family = RedisKeys.RefreshFamily(familyId);
        if (!await redis.ExistsAsync(family)) return null; // sesión cerrada o revocada

        if (t.ContainsKey("usedAt"))
        {
            await RevokeFamilyAsync(familyId);
            await alerts.NotifyAsync(new Alert(AlertSeverity.High, "refresh_token_reuse", "Reutilización de refresh token: familia revocada.",
                new Dictionary<string, string> { ["subject"] = t["subject"] }), ct);
            return null;
        }

        // Marcado condicional: si dos peticiones concurrentes usan el mismo token, solo una gana.
        var claimed = await redis.CommitAsync(new RedisTransaction()
            .WhenHashFieldMissing(key, "usedAt")
            .WhenExists(family)
            .SetHash(key, ("usedAt", RedisFormat.Date(time.GetUtcNow().UtcDateTime))));
        if (!claimed)
        {
            await RevokeFamilyAsync(familyId);
            return null;
        }

        var grant = new SessionGrant(t["subject"], t["tenant"], t["scopes"], t["amr"], t["acr"], RedisFormat.ParseDate(t["authTime"]));
        var newToken = await WriteAsync(grant, lifetime, familyId, RedisFormat.ParseDate(t["familyExpiresAt"]), openFamily: false);
        return (grant, newToken, familyId);
    }

    /// <returns>La familia revocada, o null si el token no existe.</returns>
    public async Task<Guid?> RevokeAsync(string token, CancellationToken ct)
    {
        if (await redis.GetHashAsync(RedisKeys.RefreshToken(Hash(token))) is not { } t) return null;
        var familyId = Guid.ParseExact(t["family"], "N");
        await RevokeFamilyAsync(familyId);
        return familyId;
    }

    /// <param name="openFamily">Solo al iniciar sesión: una rotación nunca debe revivir una familia revocada.</param>
    private async Task<string> WriteAsync(SessionGrant grant, TimeSpan lifetime, Guid familyId, DateTime familyExpiresAt, bool openFamily)
    {
        var token = Base64Url.Encode(RandomNumberGenerator.GetBytes(32));
        var now = time.GetUtcNow().UtcDateTime;
        var expiresAt = now + lifetime < familyExpiresAt ? now + lifetime : familyExpiresAt;
        var key = RedisKeys.RefreshToken(Hash(token));
        var transaction = new RedisTransaction()
            .SetHash(key, ("family", familyId.ToString("N")), ("subject", grant.Subject), ("tenant", grant.TenantId), ("scopes", grant.Scopes),
                ("amr", grant.Amr), ("acr", grant.Acr), ("authTime", RedisFormat.Date(grant.AuthTime)), ("expiresAt", RedisFormat.Date(expiresAt)),
                ("familyExpiresAt", RedisFormat.Date(familyExpiresAt)))
            .Expire(key, familyExpiresAt - now);
        if (openFamily) transaction.SetString(RedisKeys.RefreshFamily(familyId), "1", familyExpiresAt - now);
        await redis.CommitAsync(transaction);
        return token;
    }

    private Task<bool> RevokeFamilyAsync(Guid familyId) => redis.CommitAsync(new RedisTransaction().Delete(RedisKeys.RefreshFamily(familyId)));

    private static string Hash(string token) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
}
