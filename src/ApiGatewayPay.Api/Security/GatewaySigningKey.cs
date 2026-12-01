using System.Security.Cryptography;
using ApiGatewayPay.Core.Ports.Security;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;

namespace ApiGatewayPay.Api.Security;

/// <summary>
/// Clave de firma (ES256) de los tokens que emite el gateway. Se carga del gestor de secretos; si no existe (solo
/// desarrollo) se genera una efímera: los tokens dejan de valer al reiniciar, lo cual es aceptable fuera de producción.
/// </summary>
public sealed class GatewaySigningKey
{
    public GatewaySigningKey(IOptions<AuthOptions> options, ISecretProvider secrets)
    {
        var ecdsa = LoadP256(options.Value.Loopa.SigningKeySecretName, secrets);
        Key = new ECDsaSecurityKey(ecdsa) { KeyId = KeyIdOf(ecdsa) };
    }

    public ECDsaSecurityKey Key { get; }

    /// <summary>Clave P-256 del gestor de secretos (PEM) o, sin nombre configurado, una efímera.</summary>
    internal static ECDsa LoadP256(string? secretName, ISecretProvider secrets)
    {
        var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        if (secretName is { Length: > 0 } name)
            ecdsa.ImportFromPem(secrets.GetAsync(name, CancellationToken.None).AsTask().GetAwaiter().GetResult());
        return ecdsa;
    }

    internal static string KeyIdOf(ECDsa key) => Convert.ToHexStringLower(SHA256.HashData(key.ExportSubjectPublicKeyInfo()))[..16];
}
