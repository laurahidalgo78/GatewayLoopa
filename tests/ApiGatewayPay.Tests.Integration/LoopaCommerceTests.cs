using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ApiGatewayPay.Api.Security;
using ApiGatewayPay.Infrastructure.Crypto;
using Microsoft.Extensions.DependencyInjection;

namespace ApiGatewayPay.Tests.Integration;

public class LoopaCommerceTests(LoopaApiFactory factory) : IClassFixture<LoopaApiFactory>
{
    [Fact]
    public async Task Settings_expose_only_public_data_of_the_token_commerce()
    {
        var response = await (await factory.AsAsync("cajero@espiga")).GetAsync("/api/v1/comercio/parametrizacion");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.JsonAsync();

        Assert.Equal(LoopaApiFactory.AccountId, body.GetProperty("comercioId").GetString());
        var pasarela = body.GetProperty("pasarela");
        Assert.Equal(("pk_test_espiga", "sandbox", "******4567"),
            (pasarela.GetProperty("llavePublica").GetString(), pasarela.GetProperty("ambiente").GetString(), pasarela.GetProperty("llaveBrebEnmascarada").GetString()));
        Assert.Equal("hibrido", body.GetProperty("ventas").GetProperty("modo").GetString());
        Assert.Equal(("2027-12-31", 5000), (body.GetProperty("facturacion").GetProperty("vigenciaHasta").GetString(), body.GetProperty("facturacion").GetProperty("rangoFinal").GetInt32()));
        var offline = body.GetProperty("offline");
        Assert.Equal(new[] { "nequi_qr", "daviplata_qr" }, offline.GetProperty("mediosQr").EnumerateArray().Select(m => m.GetString()));
        Assert.Equal((50_000_000L, "COP"), (offline.GetProperty("limiteMontoMinor").GetInt64(), offline.GetProperty("moneda").GetString()));
        Assert.Equal(("restaurante_cafe", "plan_comercio_pro"), (body.GetProperty("plan").GetProperty("tipoNegocio").GetString(), body.GetProperty("plan").GetProperty("plan").GetString()));

        var raw = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("SECRETO", raw, StringComparison.Ordinal);           // llave privada Openpay y credenciales DIAN
        Assert.DoesNotContain("PLANTILLA-EMVCO", raw, StringComparison.Ordinal);   // solo viaja en el paquete offline cifrado
        Assert.DoesNotContain("3001234567", raw, StringComparison.Ordinal);        // llave Bre-B completa

        // Se lee con el token del usuario (SuiteCRM aplica sus roles y grupos), no con la cuenta de servicio.
        var reads = factory.SuiteCrm.Calls.Where(c => c.Path.Contains("parametrizacion", StringComparison.OrdinalIgnoreCase)).ToList();
        Assert.NotEmpty(reads);
        Assert.All(reads, c => Assert.Equal(FakeSuiteCrm.UserToken("u-cajero"), c.Token));
    }

    [Fact]
    public async Task Settings_require_a_loopa_token() =>
        Assert.Equal(HttpStatusCode.Unauthorized, (await factory.Anonymous().GetAsync("/api/v1/comercio/parametrizacion")).StatusCode);

    [Theory]
    [InlineData(null)]
    [InlineData("no-es-una-clave")]
    [InlineData("p384")]
    public async Task The_offline_bundle_requires_a_p256_device_key(string? deviceKey)
    {
        var client = await factory.AsAsync("cajero@espiga");
        if (deviceKey == "p384")
        {
            using var p384 = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP384);
            deviceKey = Base64Url.Encode(p384.ExportSubjectPublicKeyInfo());
        }
        if (deviceKey is not null) client.DefaultRequestHeaders.Add("X-Device-Key", deviceKey);

        var response = await client.GetAsync("/api/v1/comercio/offline-bundle");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("invalid_device_key", await response.CodeAsync());
    }

    [Fact]
    public async Task The_offline_bundle_is_encrypted_for_the_device_and_signed_by_the_gateway()
    {
        using var device = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var client = await factory.AsAsync("cajero@espiga");
        client.DefaultRequestHeaders.Add("X-Device-Key", Base64Url.Encode(device.ExportSubjectPublicKeyInfo()));

        var response = await client.GetAsync("/api/v1/comercio/offline-bundle");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var raw = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("PLANTILLA-EMVCO", raw, StringComparison.Ordinal); // en tránsito y en reposo solo va cifrada
        var body = JsonDocument.Parse(raw).RootElement;
        var signingKey = factory.Services.GetRequiredService<OfflineBundleSigningKey>();
        Assert.Equal(signingKey.KeyId, body.GetProperty("kid").GetString());

        var payload = Open(body.GetProperty("bundle").GetString()!, device, signingKey.Key);
        Assert.Equal((OfflineBundleSealer.Audience, LoopaApiFactory.AccountId), (payload.GetProperty("aud").GetString(), payload.GetProperty("tid").GetString()));
        var contenido = payload.GetProperty("contenido");
        Assert.Equal("PLANTILLA-EMVCO-SECRETA", contenido.GetProperty("qrOffline").GetProperty("plantillaEmvco").GetString());
        Assert.Equal(50_000_000L, contenido.GetProperty("qrOffline").GetProperty("limiteMontoMinor").GetInt64());

        // Solo los productos activos de este comercio: el ajeno y el inactivo se descartan aunque SuiteCRM los devuelva.
        var catalogo = contenido.GetProperty("catalogo");
        Assert.True(catalogo.GetProperty("completo").GetBoolean());
        var producto = Assert.Single(catalogo.GetProperty("productos").EnumerateArray());
        Assert.Equal(("prod-cafe", 1_750_000L, 45L), (producto.GetProperty("id").GetString(), producto.GetProperty("precioMinor").GetInt64(), producto.GetProperty("stock").GetInt64()));
        Assert.Equal(19m, producto.GetProperty("porcentajeIva").GetDecimal()); // porcentaje_iva_c del producto
        // Contrato del producto offline: estos campos y ninguno más (p. ej. nunca el costo, que revela el margen).
        Assert.Equal(new[] { "id", "nombre", "sku", "tipo", "precioMinor", "stock", "controlaStock", "porcentajeIva" }, producto.EnumerateObject().Select(p => p.Name));

        // La parametrización del paquete tampoco lleva secretos del backend.
        Assert.DoesNotContain("SECRETO", contenido.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Another_device_cannot_open_the_bundle()
    {
        using var device = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        using var thief = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var client = await factory.AsAsync("cajero@espiga");
        client.DefaultRequestHeaders.Add("X-Device-Key", Base64Url.Encode(device.ExportSubjectPublicKeyInfo()));
        var bundle = (await (await client.GetAsync("/api/v1/comercio/offline-bundle")).JsonAsync()).GetProperty("bundle").GetString()!;

        Assert.ThrowsAny<CryptographicException>(() => Open(bundle, thief, factory.Services.GetRequiredService<OfflineBundleSigningKey>().Key));
    }

    /// <summary>Lo que hace la app: descifra el JWE con la clave del dispositivo y verifica la firma ES256 del gateway.</summary>
    private static JsonElement Open(string jwe, ECDiffieHellman device, ECDsa gatewayKey)
    {
        var parts = jwe.Split('.');
        var epk = JsonDocument.Parse(Base64Url.Decode(parts[0])).RootElement.GetProperty("epk");
        using var ephemeral = ECDiffieHellman.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint { X = Base64Url.Decode(epk.GetProperty("x").GetString()!), Y = Base64Url.Decode(epk.GetProperty("y").GetString()!) },
        });
        var cek = OfflineBundleSealer.ConcatKdf(device, ephemeral.PublicKey, "A256GCM", 256, [], []);
        var ciphertext = Base64Url.Decode(parts[3]);
        var plaintext = new byte[ciphertext.Length];
        using (var gcm = new AesGcm(cek, 16))
            gcm.Decrypt(Base64Url.Decode(parts[2]), ciphertext, Base64Url.Decode(parts[4]), plaintext, Encoding.ASCII.GetBytes(parts[0]));

        var jws = Encoding.ASCII.GetString(plaintext).Split('.');
        Assert.True(gatewayKey.VerifyData(Encoding.ASCII.GetBytes($"{jws[0]}.{jws[1]}"), Base64Url.Decode(jws[2]), HashAlgorithmName.SHA256));
        return JsonDocument.Parse(Base64Url.Decode(jws[1])).RootElement;
    }
}
