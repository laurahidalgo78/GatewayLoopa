using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ApiGatewayPay.Core.Ports.Loopa;
using ApiGatewayPay.Core.Ports.Security;
using ApiGatewayPay.Infrastructure.Crypto;
using Microsoft.Extensions.Options;

namespace ApiGatewayPay.Api.Security;

public sealed class LoopaOfflineBundleOptions
{
    public const string Section = "Loopa:OfflineBundle";

    /// <summary>PEM EC P-256 con el que se firma el paquete. Obligatorio en producción; vacío en desarrollo = clave efímera.</summary>
    public string? SigningKeySecretName { get; set; }

    /// <summary>Vigencia del paquete: pasado este tiempo la app debe descargarlo de nuevo al tener conexión.</summary>
    public int ValidityHours { get; set; } = 24;

    public int MaxProducts { get; set; } = 2000;
}

/// <summary>Clave ES256 del paquete offline, distinta de la de los JWT: las apps llevan su clave pública embebida (kid).</summary>
public sealed class OfflineBundleSigningKey(IOptions<LoopaOfflineBundleOptions> options, ISecretProvider secrets)
{
    public ECDsa Key { get; } = GatewaySigningKey.LoadP256(options.Value.SigningKeySecretName, secrets);

    public string KeyId => GatewaySigningKey.KeyIdOf(Key);
}

public sealed record SealedBundle(string Jwe, DateTime ExpiresAt, string KeyId);

/// <summary>
/// Paquete offline firmado y cifrado para un solo dispositivo (documento técnico §5.4: plantilla EMVCo "cifrada y firmada").
/// Formato estándar para que las apps usen librerías JOSE:
///   JWE compacto (RFC 7516) alg=ECDH-ES, enc=A256GCM, cty=JWT, cifrado para la clave P-256 que envía el dispositivo,
///   que contiene un JWS compacto (RFC 7515) alg=ES256 firmado por el gateway.
/// Solo el dispositivo con la clave privada (no exportable) puede abrirlo, y cualquier alteración invalida la firma.
/// </summary>
public sealed class OfflineBundleSealer(OfflineBundleSigningKey signingKey, IOptionsMonitor<AuthOptions> auth, TimeProvider time)
{
    public const string Audience = "loopa-offline-bundle";
    public const string TokenType = "loopa-offline-bundle+jwt";
    private const string P256Oid = "1.2.840.10045.3.1.7";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>Clave pública del dispositivo: SubjectPublicKeyInfo P-256 en base64url. null si no es válida.</summary>
    public static ECDiffieHellman? ImportDeviceKey(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 256) return null;
        var key = ECDiffieHellman.Create();
        try
        {
            var spki = Base64Url.Decode(value);
            key.ImportSubjectPublicKeyInfo(spki, out var read);
            var curve = key.ExportParameters(includePrivateParameters: false).Curve;
            if (read == spki.Length && key.KeySize == 256 && curve.IsNamed && (curve.Oid.Value == P256Oid || curve.Oid.FriendlyName is "nistP256" or "ECDH_P256"))
                return key;
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException)
        {
        }
        key.Dispose();
        return null;
    }

    public SealedBundle Seal(object content, LoopaContext context, ECDiffieHellman deviceKey, TimeSpan validity)
    {
        var now = time.GetUtcNow();
        var expires = now + validity;
        var claims = new Dictionary<string, object>
        {
            ["iss"] = auth.CurrentValue.Loopa.Issuer,
            ["aud"] = Audience,
            ["sub"] = context.UserId,
            ["tid"] = context.CommerceId,
            ["sid"] = context.SessionId.ToString("N"),
            ["iat"] = now.ToUnixTimeSeconds(),
            ["nbf"] = now.ToUnixTimeSeconds(),
            ["exp"] = expires.ToUnixTimeSeconds(),
            ["jti"] = Guid.NewGuid().ToString("N"),
            ["contenido"] = content,
        };
        var jws = Sign(claims);
        return new SealedBundle(Encrypt(Encoding.ASCII.GetBytes(jws), deviceKey), expires.UtcDateTime, signingKey.KeyId);
    }

    private string Sign(Dictionary<string, object> claims)
    {
        var header = Encode(new Dictionary<string, string> { ["alg"] = "ES256", ["typ"] = TokenType, ["kid"] = signingKey.KeyId });
        var payload = Base64Url.Encode(JsonSerializer.SerializeToUtf8Bytes(claims, Json));
        // .NET firma en formato IEEE P1363 (r||s), el que exige JWS.
        var signature = signingKey.Key.SignData(Encoding.ASCII.GetBytes($"{header}.{payload}"), HashAlgorithmName.SHA256);
        return $"{header}.{payload}.{Base64Url.Encode(signature)}";
    }

    internal static string Encrypt(byte[] plaintext, ECDiffieHellman recipient)
    {
        using var ephemeral = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var q = ephemeral.ExportParameters(includePrivateParameters: false).Q;
        var protectedHeader = Encode(new Dictionary<string, object>
        {
            ["alg"] = "ECDH-ES",
            ["enc"] = "A256GCM",
            ["cty"] = "JWT",
            ["epk"] = new Dictionary<string, string> { ["kty"] = "EC", ["crv"] = "P-256", ["x"] = Base64Url.Encode(q.X), ["y"] = Base64Url.Encode(q.Y) },
        });

        var cek = ConcatKdf(ephemeral, recipient.PublicKey, "A256GCM", 256, [], []);
        var iv = RandomNumberGenerator.GetBytes(12);
        var ciphertext = new byte[plaintext.Length];
        var tag = new byte[16];
        try
        {
            using var gcm = new AesGcm(cek, tag.Length);
            gcm.Encrypt(iv, plaintext, ciphertext, tag, Encoding.ASCII.GetBytes(protectedHeader)); // AAD = cabecera protegida
        }
        finally
        {
            CryptographicOperations.ZeroMemory(cek);
        }
        // ECDH-ES directo: la clave de contenido no viaja, por eso el segundo segmento va vacío.
        return $"{protectedHeader}..{Base64Url.Encode(iv)}.{Base64Url.Encode(ciphertext)}.{Base64Url.Encode(tag)}";
    }

    /// <summary>
    /// Concat KDF (NIST SP 800-56A) con SHA-256 como define RFC 7518 §4.6.2. Para claves de hasta 256 bits basta una ronda:
    /// SHA-256(contador=1 || Z || AlgorithmID || PartyUInfo || PartyVInfo || keydatalen).
    /// </summary>
    internal static byte[] ConcatKdf(ECDiffieHellman privateKey, ECDiffieHellmanPublicKey publicKey, string algorithmId, int keyBits, byte[] apu, byte[] apv)
    {
        var keyDataLength = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(keyDataLength, keyBits);
        byte[] otherInfo = [.. LengthPrefixed(Encoding.ASCII.GetBytes(algorithmId)), .. LengthPrefixed(apu), .. LengthPrefixed(apv), .. keyDataLength];
        var derived = privateKey.DeriveKeyFromHash(publicKey, HashAlgorithmName.SHA256, [0, 0, 0, 1], otherInfo);
        return derived[..(keyBits / 8)];
    }

    private static byte[] LengthPrefixed(byte[] data)
    {
        var result = new byte[4 + data.Length];
        BinaryPrimitives.WriteInt32BigEndian(result, data.Length);
        data.CopyTo(result, 4);
        return result;
    }

    private static string Encode<T>(T header) => Base64Url.Encode(JsonSerializer.SerializeToUtf8Bytes(header));
}
