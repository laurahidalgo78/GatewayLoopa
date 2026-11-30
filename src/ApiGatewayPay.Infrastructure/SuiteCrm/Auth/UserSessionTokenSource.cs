using ApiGatewayPay.Core.Common;
using ApiGatewayPay.Core.Ports.Loopa;
using ApiGatewayPay.Core.Ports.Security;

namespace ApiGatewayPay.Infrastructure.SuiteCrm.Auth;

/// <summary>
/// Token de SuiteCRM del usuario de una sesión del gateway: con él SuiteCRM aplica sus propios roles y grupos de seguridad
/// (defensa en profundidad). Se renueva con el refresh token, que SuiteCRM rota en cada uso; por eso las renovaciones
/// concurrentes de una misma sesión se serializan, y si otra instancia se adelantó se adopta el token que guardó.
/// </summary>
public sealed class UserSessionTokenSource(
    Guid sessionId, ILoopaSessionStore sessions, SuiteCrmTokenClient tokens, IFieldProtector protector, TimeProvider time) : ISuiteCrmTokenSource
{
    private static readonly SemaphoreSlim[] Gates = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    private static readonly TimeSpan RaceGrace = TimeSpan.FromMilliseconds(250);

    public async ValueTask<string> GetAccessTokenAsync(CancellationToken ct)
    {
        var (token, _) = await ReadAsync(ct);
        return IsFresh(token) ? token.AccessToken : await RenewCoreAsync(token.AccessToken, ct);
    }

    public async ValueTask<string> RenewAsync(string rejectedToken, CancellationToken ct) => await RenewCoreAsync(rejectedToken, ct);

    private async Task<string> RenewCoreAsync(string staleToken, CancellationToken ct)
    {
        var gate = Gates[(sessionId.GetHashCode() & int.MaxValue) % Gates.Length];
        await gate.WaitAsync(ct);
        try
        {
            var (current, version) = await ReadAsync(ct);
            if (current.AccessToken != staleToken && IsFresh(current)) return current.AccessToken; // otra petición ya lo renovó
            if (current.RefreshToken is null) throw await ExpireAsync(ct);

            SuiteCrmToken renewed;
            try
            {
                renewed = await tokens.RefreshAsync(current.RefreshToken, ct);
            }
            catch (SuiteCrmCredentialsRejectedException)
            {
                // Otra instancia pudo consumir el refresh token un instante antes: se le da tiempo a guardar el nuevo.
                for (var attempt = 0; attempt < 3; attempt++)
                {
                    await Task.Delay(RaceGrace, time, ct);
                    var (latest, latestVersion) = await ReadAsync(ct);
                    if (latestVersion != version) return latest.AccessToken;
                }
                throw await ExpireAsync(ct);
            }

            var credential = await SuiteCrmUserCredential.ProtectAsync(protector, renewed with { RefreshToken = renewed.RefreshToken ?? current.RefreshToken }, ct);
            // Si otra instancia guardó antes, se conserva su versión; este token sigue siendo válido hasta que expire.
            await sessions.TryUpdateCredentialAsync(sessionId, version, credential, ct);
            return renewed.AccessToken;
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<(SuiteCrmToken Token, long Version)> ReadAsync(CancellationToken ct)
    {
        var credential = await sessions.GetCredentialAsync(sessionId, ct) ?? throw SessionExpired();
        return (await SuiteCrmUserCredential.UnprotectAsync(protector, credential.Value, ct), credential.Version);
    }

    private async Task<AppException> ExpireAsync(CancellationToken ct)
    {
        await sessions.RevokeAsync(sessionId, ct);
        return SessionExpired();
    }

    private bool IsFresh(SuiteCrmToken token) => time.GetUtcNow() < token.RenewAt;

    private static AppException SessionExpired() =>
        new(ErrorKind.Unauthorized, "session_expired", "La sesión expiró. Inicie sesión nuevamente.");
}
