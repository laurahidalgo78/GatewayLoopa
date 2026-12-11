using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ApiGatewayPay.Api.Security;
using ApiGatewayPay.Core.Common;
using ApiGatewayPay.Core.Domain.Loopa;
using ApiGatewayPay.Core.Ports.Loopa;
using ApiGatewayPay.Core.UseCases.Loopa;
using ApiGatewayPay.Infrastructure.Crypto;
using ApiGatewayPay.Infrastructure.SuiteCrm;
using Microsoft.Extensions.Options;

namespace ApiGatewayPay.Tests.Unit;

public class SuiteCrmListValuesTests
{
    [Theory]
    [InlineData("Cobro Rápido", "cobro_rapido")]
    [InlineData("Cobro_Rapido", "cobro_rapido")]
    [InlineData("Restaurante / Cafe", "restaurante_cafe")]
    [InlineData("Plan_Comercio_Pro", "plan_comercio_pro")]
    [InlineData("  Bancolombia / Bre-B QR ", "bancolombia_bre_b_qr")]
    public void List_keys_and_labels_normalize_to_the_same_value(string value, string expected) =>
        Assert.Equal(expected, SuiteCrmValues.NormalizeKey(value));

    [Theory]
    [InlineData("\"^Nequi_QR^,^Daviplata_QR^\"")]
    [InlineData("[\"Nequi QR\",\"Daviplata QR\",\"Nequi_QR\"]")]
    public void Multienum_values_are_read_in_both_formats(string json)
    {
        using var document = JsonDocument.Parse(json);
        Assert.Equal(new[] { "nequi_qr", "daviplata_qr" }, SuiteCrmValues.ReadKeys(document.RootElement));
    }

    [Theory]
    [InlineData("\"500000.000000\"", 50_000_000L)]
    [InlineData("17500.5", 1_750_050L)]
    [InlineData("\"\"", null)]
    public void Amounts_become_minor_units(string json, long? expected)
    {
        using var document = JsonDocument.Parse(json);
        Assert.Equal(expected, SuiteCrmValues.ReadMinorUnits(document.RootElement));
    }

    [Fact]
    public void Amounts_with_sub_cent_precision_are_rejected_not_rounded()
    {
        using var document = JsonDocument.Parse("""{"data":{"type":"AOS_Products","id":"p1","attributes":{"price":"10.005"}}}""");
        Assert.Throws<SuiteCrmContractException>(() => JsonApi.ReadResource(document.RootElement, "AOS_Products").GetMinorUnits("price"));
    }
}

public class SuiteCrmCatalogGatewayTests
{
    [Fact]
    public async Task Tax_percentage_comes_from_porcentaje_iva_c_and_defaults_to_zero()
    {
        var catalog = await Gateway(new FakeCrm()).ListActiveProductsAsync(await Context(), 100, default);
        Assert.Equal(new[] { ("prod-iva", 19m), ("prod-sin-iva", 0m) }, catalog.Products.Select(p => (p.Id, p.TaxPercentage)));
    }

    [Fact]
    public async Task Without_a_tax_field_every_product_is_read_without_tax()
    {
        var catalog = await Gateway(new FakeCrm { ProductTaxField = "" }).ListActiveProductsAsync(await Context(), 100, default);
        Assert.All(catalog.Products, p => Assert.Equal(0m, p.TaxPercentage));
    }

    [Fact]
    public async Task A_tax_percentage_out_of_range_is_a_contract_violation()
    {
        var crm = new FakeCrm { ProductTax = "190" };
        await Assert.ThrowsAsync<SuiteCrmContractException>(async () => await Gateway(crm).ListActiveProductsAsync(await Context(), 100, default));
    }

    private readonly InMemoryLoopaSessions _sessions = new();

    private SuiteCrmCatalogGateway Gateway(FakeCrm crm) => new(crm.Factory(), _sessions);

    private async Task<LoopaContext> Context()
    {
        var session = new LoopaSession(Guid.NewGuid(), "u-cajero", "acc-espiga", "sg-espiga", DateTime.UtcNow.AddHours(1));
        var token = new Infrastructure.SuiteCrm.Auth.SuiteCrmToken("user-token", DateTimeOffset.UtcNow.AddMinutes(30), "refresh");
        await _sessions.CreateAsync(session, await Infrastructure.SuiteCrm.Auth.SuiteCrmUserCredential.ProtectAsync(new FakeProtector(), token, default), default);
        return new LoopaContext(session.Id, session.UserId, session.CommerceId);
    }
}

public class LoopaCommerceServiceTests
{
    private static readonly LoopaContext Context = new(Guid.NewGuid(), "u-1", "acc-1");

    [Fact]
    public async Task Missing_settings_are_reported_as_not_found()
    {
        var ex = await Assert.ThrowsAsync<AppException>(() => new LoopaCommerceService(new FakeCommerce(null), new FakeCatalog()).GetSettingsAsync(Context, default));
        Assert.Equal((ErrorKind.NotFound, "settings_not_found"), (ex.Kind, ex.Code));
    }

    [Fact]
    public async Task The_offline_package_requires_offline_mode()
    {
        var service = new LoopaCommerceService(new FakeCommerce(Settings(offline: false, catalog: true)), new FakeCatalog());
        var ex = await Assert.ThrowsAsync<AppException>(() => service.GetOfflinePackageAsync(Context, 100, default));
        Assert.Equal((ErrorKind.Forbidden, "offline_disabled"), (ex.Kind, ex.Code));
    }

    [Fact]
    public async Task Without_visual_catalog_no_products_are_downloaded()
    {
        var catalog = new FakeCatalog();
        var package = await new LoopaCommerceService(new FakeCommerce(Settings(offline: true, catalog: false)), catalog).GetOfflinePackageAsync(Context, 100, default);
        Assert.Equal(("plantilla", 0, 0), (package.QrTemplate, package.Catalog.Products.Count, catalog.Calls));
    }

    [Fact]
    public async Task The_offline_package_carries_template_and_catalog()
    {
        var catalog = new FakeCatalog();
        var package = await new LoopaCommerceService(new FakeCommerce(Settings(offline: true, catalog: true)), catalog).GetOfflinePackageAsync(Context, 100, default);
        Assert.Equal(("plantilla", "p1", 100), (package.QrTemplate, Assert.Single(package.Catalog.Products).Id, catalog.LastMax));
    }

    private static CommerceSettings Settings(bool offline, bool catalog) => new("acc-1",
        new PaymentGatewaySettings(true, "m1", "pk", "sandbox", "***4567"), new InvoicingSettings(false, null, null, null, null, null, null),
        new SalesSettings(catalog, false, "hibrido", false, false), new AiSettings(false, null, null, false),
        new OfflineSettings(offline, ["nequi_qr"], 50_000_000), new PlanSettings(null, null, null));

    private sealed class FakeCommerce(CommerceSettings? settings) : ILoopaCommerceGateway
    {
        public Task<CommerceSettings?> GetSettingsAsync(LoopaContext context, CancellationToken ct) => Task.FromResult(settings);

        public Task<string?> GetOfflineQrTemplateAsync(LoopaContext context, CancellationToken ct) => Task.FromResult<string?>("plantilla");
    }

    private sealed class FakeCatalog : ILoopaCatalogGateway
    {
        public int Calls { get; private set; }
        public int LastMax { get; private set; }

        public Task<Catalog> ListActiveProductsAsync(LoopaContext context, int max, CancellationToken ct)
        {
            (Calls, LastMax) = (Calls + 1, max);
            return Task.FromResult(new Catalog([new CatalogProduct("p1", "Café", "CF", ProductType.Good, 1_750_000, 10, true, 19m)], Complete: true));
        }
    }
}

public class OfflineBundleSealerTests
{
    /// <summary>Vector de RFC 7518, Apéndice C: garantiza interoperabilidad con cualquier librería JOSE.</summary>
    [Fact]
    public void Concat_kdf_matches_the_rfc_7518_test_vector()
    {
        using var alice = ECDiffieHellman.Create(Key("gI0GAILBdu7T53akrFmMyGcsF3n5dO7MmwNBHKW5SV0", "SLW_xSffzlPWrHEVI30DHM_4egVwt3NQqeUD7nMFpps", null));
        using var bob = ECDiffieHellman.Create(Key("weNJy2HscCSM6AEDTDg04biOvhFhyyWvOHQfeF_PxMQ", "e8lnCO-AlStT-NJVX-crhB7QRYhiix03illJOVAOyck",
            "VEmDZpDXXK8p8N0Cndsxs924q6nS1RXFASRl6BfUqdw"));

        var key = OfflineBundleSealer.ConcatKdf(bob, alice.PublicKey, "A128GCM", 128, "Alice"u8.ToArray(), "Bob"u8.ToArray());
        Assert.Equal("VqqN6vgjbSBcIijNcacQGg", Base64Url.Encode(key));
    }

    [Fact]
    public void The_bundle_is_a_jwe_for_the_device_containing_a_jws_signed_by_the_gateway()
    {
        var (sealer, signingKey) = Sealer();
        using var device = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var context = new LoopaContext(Guid.NewGuid(), "u-1", "acc-1");

        var bundle = sealer.Seal(new { plantilla = "000201010212" }, context, device, TimeSpan.FromHours(24));

        var (jweHeader, jwsHeader, payload) = BundleOpener.Open(bundle.Jwe, device, signingKey.Key);
        Assert.Equal(("ECDH-ES", "A256GCM", "JWT"), (jweHeader.GetProperty("alg").GetString(), jweHeader.GetProperty("enc").GetString(), jweHeader.GetProperty("cty").GetString()));
        Assert.Equal(("ES256", OfflineBundleSealer.TokenType, bundle.KeyId), (jwsHeader.GetProperty("alg").GetString(), jwsHeader.GetProperty("typ").GetString(), jwsHeader.GetProperty("kid").GetString()));
        Assert.Equal((OfflineBundleSealer.Audience, "acc-1", context.SessionId.ToString("N")),
            (payload.GetProperty("aud").GetString(), payload.GetProperty("tid").GetString(), payload.GetProperty("sid").GetString()));
        Assert.Equal("000201010212", payload.GetProperty("contenido").GetProperty("plantilla").GetString());
        Assert.DoesNotContain("000201010212", bundle.Jwe, StringComparison.Ordinal);
    }

    [Fact]
    public void Another_device_cannot_open_the_bundle()
    {
        var (sealer, signingKey) = Sealer();
        using var device = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        using var otherDevice = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var bundle = sealer.Seal(new { x = 1 }, new LoopaContext(Guid.NewGuid(), "u", "acc"), device, TimeSpan.FromHours(1));
        Assert.ThrowsAny<CryptographicException>(() => BundleOpener.Open(bundle.Jwe, otherDevice, signingKey.Key));
    }

    [Fact]
    public void A_tampered_bundle_is_rejected()
    {
        var (sealer, signingKey) = Sealer();
        using var device = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var parts = sealer.Seal(new { x = 1 }, new LoopaContext(Guid.NewGuid(), "u", "acc"), device, TimeSpan.FromHours(1)).Jwe.Split('.');
        var ciphertext = Base64Url.Decode(parts[3]);
        ciphertext[0] ^= 1;
        parts[3] = Base64Url.Encode(ciphertext);
        Assert.ThrowsAny<CryptographicException>(() => BundleOpener.Open(string.Join('.', parts), device, signingKey.Key));
    }

    [Fact]
    public void Only_p256_public_keys_are_accepted_as_device_keys()
    {
        using var p256 = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        using var p384 = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP384);
        using var rsa = RSA.Create(2048);

        using var imported = OfflineBundleSealer.ImportDeviceKey(Base64Url.Encode(p256.ExportSubjectPublicKeyInfo()));
        Assert.NotNull(imported);
        Assert.Null(OfflineBundleSealer.ImportDeviceKey(Base64Url.Encode(p384.ExportSubjectPublicKeyInfo())));
        Assert.Null(OfflineBundleSealer.ImportDeviceKey(Base64Url.Encode(rsa.ExportSubjectPublicKeyInfo())));
        Assert.Null(OfflineBundleSealer.ImportDeviceKey("no-es-una-clave"));
        Assert.Null(OfflineBundleSealer.ImportDeviceKey(""));
        Assert.Null(OfflineBundleSealer.ImportDeviceKey(null));
    }

    private static (OfflineBundleSealer Sealer, OfflineBundleSigningKey Key) Sealer()
    {
        var key = new OfflineBundleSigningKey(Options.Create(new LoopaOfflineBundleOptions()), new DictionarySecrets(new()));
        return (new OfflineBundleSealer(key, new StaticMonitor<AuthOptions>(new AuthOptions()), TimeProvider.System), key);
    }

    private static ECParameters Key(string x, string y, string? d) => new()
    {
        Curve = ECCurve.NamedCurves.nistP256,
        Q = new ECPoint { X = Base64Url.Decode(x), Y = Base64Url.Decode(y) },
        D = d is null ? null : Base64Url.Decode(d),
    };
}

/// <summary>Lo que hace la app: descifra el JWE con la clave del dispositivo y verifica la firma con la clave pública del gateway.</summary>
internal static class BundleOpener
{
    public static (JsonElement JweHeader, JsonElement JwsHeader, JsonElement Payload) Open(string jwe, ECDiffieHellman device, ECDsa gatewayKey)
    {
        var parts = jwe.Split('.');
        Assert.Equal(5, parts.Length);
        Assert.Empty(parts[1]); // ECDH-ES directo: sin clave cifrada
        var header = JsonDocument.Parse(Base64Url.Decode(parts[0])).RootElement;
        var epk = header.GetProperty("epk");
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
        if (!gatewayKey.VerifyData(Encoding.ASCII.GetBytes($"{jws[0]}.{jws[1]}"), Base64Url.Decode(jws[2]), HashAlgorithmName.SHA256))
            throw new CryptographicException("Firma del paquete inválida.");
        return (header, JsonDocument.Parse(Base64Url.Decode(jws[0])).RootElement, JsonDocument.Parse(Base64Url.Decode(jws[1])).RootElement);
    }
}
