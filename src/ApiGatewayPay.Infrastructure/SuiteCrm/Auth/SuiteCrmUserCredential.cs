using System.Text.Json;
using System.Text.Json.Serialization;
using ApiGatewayPay.Core.Ports.Security;

namespace ApiGatewayPay.Infrastructure.SuiteCrm.Auth;

/// <summary>Tokens de SuiteCRM de un usuario, cifrados (AES-GCM) para guardarse en su sesión. Nunca salen del gateway.</summary>
public static class SuiteCrmUserCredential
{
    private const string Purpose = "suitecrm-user-session";

    public static ValueTask<string> ProtectAsync(IFieldProtector protector, SuiteCrmToken token, CancellationToken ct) =>
        protector.ProtectAsync(JsonSerializer.Serialize(new Payload(token.AccessToken, token.RefreshToken, token.RenewAt)), Purpose, ct);

    public static async Task<SuiteCrmToken> UnprotectAsync(IFieldProtector protector, string credential, CancellationToken ct)
    {
        var payload = JsonSerializer.Deserialize<Payload>(await protector.UnprotectAsync(credential, Purpose, ct))
            ?? throw new InvalidOperationException("Credencial de sesión vacía.");
        return new SuiteCrmToken(payload.AccessToken, payload.RenewAt, payload.RefreshToken);
    }

    private sealed record Payload(
        [property: JsonPropertyName("a")] string AccessToken,
        [property: JsonPropertyName("r")] string? RefreshToken,
        [property: JsonPropertyName("t")] DateTimeOffset RenewAt);
}
