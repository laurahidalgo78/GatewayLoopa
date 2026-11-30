using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using ApiGatewayPay.Core.Ports.Backend;
using ApiGatewayPay.Core.Ports.Security;
using ApiGatewayPay.Infrastructure.Http;
using Microsoft.Extensions.Options;

namespace ApiGatewayPay.Infrastructure.SuiteCrm.Auth;

/// <param name="RenewAt">Momento a partir del cual conviene renovarlo (antes de que expire).</param>
public sealed record SuiteCrmToken(string AccessToken, DateTimeOffset RenewAt, string? RefreshToken);

/// <summary>
/// Endpoint OAuth2 de SuiteCRM (POST /Api/access_token). Como en el contrato, el cuerpo va en JSON con
/// Content-Type application/vnd.api+json (no form-urlencoded). Nunca registra credenciales ni tokens.
/// </summary>
public sealed class SuiteCrmTokenClient(IHttpClientFactory httpFactory, IOptionsMonitor<LoopaOptions> options, ISecretProvider secrets, TimeProvider time)
{
    public const string HttpClientName = "suitecrm-auth";
    private const int MaxTokenLength = 8192;
    private const int DefaultLifetimeSeconds = 300;
    private const int RenewMarginSeconds = 60;

    /// <summary>Token de la cuenta de servicio de la API Gateway (grant client_credentials).</summary>
    public async Task<SuiteCrmToken> ClientCredentialsAsync(CancellationToken ct)
    {
        var client = options.CurrentValue.SuiteCrm.ServiceClient;
        var body = new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials",
            ["client_id"] = client.ClientId,
            ["client_secret"] = await secrets.GetAsync(client.ClientSecretName, ct),
        };
        // Emitir un token de servicio no tiene efectos de negocio: reintentar un fallo transitorio es seguro.
        return await RequestAsync(body, retryable: true, ct);
    }

    /// <summary>Inicio de sesión de un usuario de comercio (grant password, cliente UserClient).</summary>
    public async Task<SuiteCrmToken> PasswordAsync(string username, string password, CancellationToken ct)
    {
        var client = options.CurrentValue.SuiteCrm.UserClient;
        var body = new Dictionary<string, string>
        {
            ["grant_type"] = "password",
            ["client_id"] = client.ClientId,
            ["client_secret"] = await secrets.GetAsync(client.ClientSecretName, ct),
            ["username"] = username,
            ["password"] = password,
        };
        // Nunca se reintenta: cada intento cuenta como un inicio de sesión ante SuiteCRM.
        return await RequestAsync(body, retryable: false, ct);
    }

    /// <summary>Renueva el token de un usuario. SuiteCRM rota el refresh token: el anterior deja de servir.</summary>
    public async Task<SuiteCrmToken> RefreshAsync(string refreshToken, CancellationToken ct)
    {
        var client = options.CurrentValue.SuiteCrm.UserClient;
        var body = new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["client_id"] = client.ClientId,
            ["client_secret"] = await secrets.GetAsync(client.ClientSecretName, ct),
            ["refresh_token"] = refreshToken,
        };
        // Sin reintento: si la respuesta se perdió, el refresh token ya fue consumido y un segundo intento sería rechazado.
        return await RequestAsync(body, retryable: false, ct);
    }

    /// <summary>
    /// Id del usuario (claim "sub") del access token JWT que SuiteCRM acaba de emitir. No se valida la firma: el token no lo
    /// aporta el cliente, llega en la respuesta directa del endpoint de token. null si no es un JWT con "sub".
    /// </summary>
    public static string? ReadSubject(string accessToken)
    {
        var parts = accessToken.Split('.');
        if (parts.Length != 3) return null;
        try
        {
            using var payload = JsonDocument.Parse(Crypto.Base64Url.Decode(parts[1]));
            return payload.RootElement.ValueKind == JsonValueKind.Object && payload.RootElement.TryGetProperty("sub", out var sub) &&
                   sub.ValueKind == JsonValueKind.String ? sub.GetString() : null;
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            return null;
        }
    }

    private async Task<SuiteCrmToken> RequestAsync(Dictionary<string, string> body, bool retryable, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, options.CurrentValue.SuiteCrm.TokenUrl())
        {
            Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(body)),
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue(JsonApi.MediaType);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(JsonApi.MediaType));
        request.Options.Set(HardenedHttpClientExtensions.Retryable, retryable);

        HttpResponseMessage response;
        try
        {
            response = await httpFactory.CreateClient(HttpClientName).SendAsync(request, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TimeoutException or Polly.CircuitBreaker.BrokenCircuitException or Polly.Timeout.TimeoutRejectedException)
        {
            throw new BackendUnavailableException("SuiteCRM no disponible (emisión de token).", ex);
        }

        using (response)
        {
            // league/oauth2-server responde 400 o 401 ante credenciales inválidas (invalid_client / invalid_grant).
            if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized)
                throw new SuiteCrmCredentialsRejectedException($"SuiteCRM rechazó la solicitud de token ({(int)response.StatusCode}).");
            if (!response.IsSuccessStatusCode)
                throw new BackendUnavailableException($"El endpoint de token de SuiteCRM respondió {(int)response.StatusCode}.");

            TokenResponse? token;
            try
            {
                await using var stream = await response.Content.ReadAsStreamAsync(ct);
                token = await JsonSerializer.DeserializeAsync<TokenResponse>(stream, cancellationToken: ct);
            }
            catch (JsonException)
            {
                throw new SuiteCrmContractException("La respuesta de token no es JSON válido.");
            }
            if (token?.AccessToken is not { Length: > 0 and <= MaxTokenLength } accessToken)
                throw new SuiteCrmContractException("La respuesta de token no trae un access_token válido.");
            if (!string.Equals(token.TokenType, "Bearer", StringComparison.OrdinalIgnoreCase))
                throw new SuiteCrmContractException("token_type no soportado (se esperaba Bearer).");

            var lifetime = token.ExpiresIn > 0 ? token.ExpiresIn : DefaultLifetimeSeconds;
            var renewIn = Math.Max(lifetime / 2, lifetime - RenewMarginSeconds);
            return new SuiteCrmToken(accessToken, time.GetUtcNow().AddSeconds(renewIn), token.RefreshToken);
        }
    }

    private sealed record TokenResponse(
        [property: JsonPropertyName("token_type")] string? TokenType,
        [property: JsonPropertyName("expires_in")] int ExpiresIn,
        [property: JsonPropertyName("access_token")] string? AccessToken,
        [property: JsonPropertyName("refresh_token")] string? RefreshToken);
}
