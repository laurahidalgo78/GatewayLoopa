namespace ApiGatewayPay.Infrastructure.SuiteCrm.Auth;

/// <summary>De dónde sale el access token de cada llamada a SuiteCRM (cuenta de servicio o sesión de un usuario).</summary>
public interface ISuiteCrmTokenSource
{
    ValueTask<string> GetAccessTokenAsync(CancellationToken ct);

    /// <summary>SuiteCRM rechazó <paramref name="rejectedToken"/> con 401: devuelve uno válido.</summary>
    ValueTask<string> RenewAsync(string rejectedToken, CancellationToken ct);
}

/// <summary>Token recién emitido por SuiteCRM, usado una sola vez (p. ej. en el login, antes de crear la sesión). No se renueva.</summary>
public sealed class FixedTokenSource(string accessToken) : ISuiteCrmTokenSource
{
    public ValueTask<string> GetAccessTokenAsync(CancellationToken ct) => ValueTask.FromResult(accessToken);

    public ValueTask<string> RenewAsync(string rejectedToken, CancellationToken ct) =>
        ValueTask.FromException<string>(new SuiteCrmCredentialsRejectedException("SuiteCRM rechazó el token recién emitido."));
}

/// <summary>
/// Token de la cuenta de servicio (client_credentials) con caché, renovación anticipada y protección contra estampidas:
/// muchas peticiones concurrentes con el token vencido provocan una sola solicitud al endpoint de token.
/// </summary>
public sealed class ServiceAccountTokenSource(SuiteCrmTokenClient tokens, TimeProvider time) : ISuiteCrmTokenSource
{
    private readonly SemaphoreSlim _lock = new(1, 1);
    private volatile SuiteCrmToken? _current;

    public ValueTask<string> GetAccessTokenAsync(CancellationToken ct) =>
        _current is { } token && IsFresh(token) ? ValueTask.FromResult(token.AccessToken) : new ValueTask<string>(RefreshAsync(null, ct));

    public ValueTask<string> RenewAsync(string rejectedToken, CancellationToken ct) => new(RefreshAsync(rejectedToken, ct));

    private async Task<string> RefreshAsync(string? rejectedToken, CancellationToken ct)
    {
        await _lock.WaitAsync(ct);
        try
        {
            // Otro hilo pudo renovarlo mientras se esperaba el lock.
            if (_current is { } token && IsFresh(token) && token.AccessToken != rejectedToken) return token.AccessToken;
            var renewed = await tokens.ClientCredentialsAsync(ct);
            _current = renewed;
            return renewed.AccessToken;
        }
        finally
        {
            _lock.Release();
        }
    }

    private bool IsFresh(SuiteCrmToken token) => time.GetUtcNow() < token.RenewAt;
}
