using System.Net;
using System.Security.Cryptography;
using System.Text;
using ApiGatewayPay.Api.Security;
using ApiGatewayPay.Core.Common;
using ApiGatewayPay.Core.Ports.Webhooks;
using ApiGatewayPay.Infrastructure.Crypto;
using ApiGatewayPay.Infrastructure.Http;
using ApiGatewayPay.Infrastructure.Platform;
using ApiGatewayPay.Infrastructure.Secrets;
using ApiGatewayPay.Infrastructure.Webhooks;
using Microsoft.Extensions.Options;

namespace ApiGatewayPay.Tests.Unit;

public class SsrfGuardTests
{
    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("10.20.30.40")]
    [InlineData("172.16.0.1")]
    [InlineData("192.168.1.10")]
    [InlineData("169.254.169.254")]   // metadatos AWS/Azure/GCP
    [InlineData("100.100.100.200")]   // metadatos Alibaba
    [InlineData("0.0.0.0")]
    [InlineData("::1")]
    [InlineData("fd00:ec2::254")]     // metadatos AWS IPv6
    [InlineData("fe80::1")]
    [InlineData("::ffff:127.0.0.1")]  // IPv4 mapeada en IPv6
    [InlineData("::ffff:169.254.169.254")]
    public void Blocks_internal_and_metadata_addresses(string ip) => Assert.True(SsrfGuard.IsBlocked(IPAddress.Parse(ip)));

    [Theory]
    [InlineData("8.8.8.8")]
    [InlineData("1.1.1.1")]
    [InlineData("2606:4700:4700::1111")]
    public void Allows_public_addresses(string ip) => Assert.False(SsrfGuard.IsBlocked(IPAddress.Parse(ip)));

    [Theory]
    [InlineData("10.20.0.15", false)]      // la excepción configurada
    [InlineData("::ffff:10.20.0.15", false)]
    [InlineData("10.20.0.16", true)]       // la IP vecina sigue bloqueada
    [InlineData("192.168.1.10", true)]
    [InlineData("169.254.169.254", true)]
    [InlineData("127.0.0.1", true)]
    [InlineData("8.8.8.8", false)]
    public void Allowed_private_networks_open_only_the_configured_addresses(string ip, bool blocked)
    {
        var allowed = SsrfGuard.ParseAllowedPrivateNetworks("suitecrm", ["10.20.0.15/32"]);
        Assert.Equal(blocked, SsrfGuard.IsBlocked(IPAddress.Parse(ip), allowed));
    }

    [Fact]
    public void Cloud_metadata_cannot_be_opened_even_inside_an_allowed_private_range() =>
        Assert.True(SsrfGuard.IsBlocked(IPAddress.Parse("fd00:ec2::254"), SsrfGuard.ParseAllowedPrivateNetworks("x", ["fd00::/8"])));

    [Theory]
    [InlineData("169.254.0.0/16")]
    [InlineData("127.0.0.0/8")]
    [InlineData("100.64.0.0/10")]
    [InlineData("0.0.0.0/0")]
    [InlineData("8.8.8.0/24")]
    [InlineData("10.0.0.0/7")]
    [InlineData("no-es-un-cidr")]
    public void Only_well_formed_private_ranges_can_be_allowed(string cidr) =>
        Assert.Throws<InvalidOperationException>(() => SsrfGuard.ParseAllowedPrivateNetworks("suitecrm", [cidr]));

    [Theory]
    [InlineData("crm.loopa.example", true)]
    [InlineData("CRM.LOOPA.EXAMPLE", true)]
    [InlineData("x.partner.com", true)]
    [InlineData("partner.com", false)]          // el comodín no cubre el dominio raíz
    [InlineData("evilpartner.com", false)]      // sufijo sin punto
    [InlineData("crm.loopa.example.evil.io", false)]
    [InlineData("169.254.169.254", false)]
    public void Host_allowlist_is_exact_or_subdomain_wildcard(string host, bool allowed) =>
        Assert.Equal(allowed, HostAllowlistHandler.IsAllowed(host, ["crm.loopa.example", "*.partner.com"]));

    [Fact]
    public async Task Allowlist_handler_blocks_before_any_network_io()
    {
        var handler = new HostAllowlistHandler("suitecrm", new OutboundHttpOptions { AllowedHosts = ["crm.loopa.example"] }) { InnerHandler = new ThrowingHandler() };
        using var client = new HttpClient(handler);
        await Assert.ThrowsAsync<OutboundRequestBlockedException>(() => client.GetAsync("https://evil.com/x"));
        await Assert.ThrowsAsync<OutboundRequestBlockedException>(() => client.GetAsync("http://crm.loopa.example/x"));       // https obligatorio
        await Assert.ThrowsAsync<OutboundRequestBlockedException>(() => client.GetAsync("https://user:pass@crm.loopa.example/")); // credenciales en URL
    }

    [Fact]
    public void Writes_are_never_retried_unless_marked_idempotent()
    {
        Assert.False(HardenedHttpClientExtensions.IsRetryable(new HttpRequestMessage(HttpMethod.Post, "https://crm.loopa.example/Api/V8/module")));
        Assert.True(HardenedHttpClientExtensions.IsRetryable(new HttpRequestMessage(HttpMethod.Get, "https://crm.loopa.example/Api/V8/module/LP_LP_Ventas/1")));
        var markedIdempotent = new HttpRequestMessage(HttpMethod.Post, "https://crm.loopa.example/Api/access_token");
        markedIdempotent.Options.Set(HardenedHttpClientExtensions.Retryable, true);
        Assert.True(HardenedHttpClientExtensions.IsRetryable(markedIdempotent));
    }

    [Theory]
    [InlineData("/Api/V8/module/Contacts/0012345678901", "/Api/V8/module/Contacts/***8901")]
    [InlineData("/Api/V8/module/LP_LP_Ventas/abc", "/Api/V8/module/LP_LP_Ventas/abc")]
    public void Outbound_log_paths_are_redacted(string path, string expected) => Assert.Equal(expected, OutboundLoggingHandler.RedactPath(path));

    private sealed class ThrowingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("No debería llegar a la red");
    }
}

public class WebhookVerifierTests
{
    private const string Secret = "webhook-secret-for-tests";
    private static readonly DateTimeOffset Now = new(2026, 6, 1, 10, 0, 0, TimeSpan.Zero);

    private static readonly WebhookSecurityOptions Options = new();

    private static WebhookVerifier Verifier(FakeTime time) => new(new DictionarySecrets(new() { ["openpay/webhook-secret"] = Secret }), time);

    private static WebhookEnvelope Signed(byte[] body, long ts, string nonce, string? signature = null) => new(
        new Dictionary<string, string>
        {
            ["X-Loopa-Timestamp"] = ts.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["X-Loopa-Nonce"] = nonce,
            ["X-Loopa-Signature"] = "v1=" + (signature ?? HmacSignature.Compute(Encoding.UTF8.GetBytes(Secret), ts, nonce, body)),
        }, body);

    [Fact]
    public async Task Accepts_valid_signature()
    {
        var body = "{\"eventId\":\"e1\"}"u8.ToArray();
        var (_, nonce) = await Verifier(new FakeTime(Now)).VerifyAsync(Signed(body, Now.ToUnixTimeSeconds(), "0123456789abcdef0123"), Options, default);
        Assert.Equal("0123456789abcdef0123", nonce);
    }

    [Fact]
    public async Task Rejects_tampered_body()
    {
        var envelope = Signed("{\"amount\":1}"u8.ToArray(), Now.ToUnixTimeSeconds(), "0123456789abcdef0123");
        var tampered = envelope with { Body = "{\"amount\":9}"u8.ToArray() };
        var ex = await Assert.ThrowsAsync<WebhookVerificationException>(() => Verifier(new FakeTime(Now)).VerifyAsync(tampered, Options, default));
        Assert.Equal("invalid_signature", ex.Reason);
    }

    [Fact]
    public async Task Rejects_stale_timestamp()
    {
        var ex = await Assert.ThrowsAsync<WebhookVerificationException>(() =>
            Verifier(new FakeTime(Now)).VerifyAsync(Signed("{}"u8.ToArray(), Now.AddMinutes(-10).ToUnixTimeSeconds(), "0123456789abcdef0123"), Options, default));
        Assert.Equal("stale_timestamp", ex.Reason);
    }

    [Theory]
    [InlineData("short")]
    [InlineData("bad nonce with spaces!!")]
    public async Task Rejects_malformed_nonce(string nonce) =>
        await Assert.ThrowsAsync<WebhookVerificationException>(() =>
            Verifier(new FakeTime(Now)).VerifyAsync(Signed("{}"u8.ToArray(), Now.ToUnixTimeSeconds(), nonce), Options, default));

    [Fact]
    public async Task Rejects_missing_signature()
    {
        var envelope = new WebhookEnvelope(new Dictionary<string, string>(), "{}"u8.ToArray());
        var ex = await Assert.ThrowsAsync<WebhookVerificationException>(() => Verifier(new FakeTime(Now)).VerifyAsync(envelope, Options, default));
        Assert.Equal("missing_signature", ex.Reason);
    }
}

public class CryptoTests
{
    private static readonly string Key1 = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
    private static readonly string Key2 = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

    private static AesGcmFieldProtector Protector(int activeVersion) => new(
        new DictionarySecrets(new() { ["crypto/field-key-v1"] = Key1, ["crypto/field-key-v2"] = Key2, ["crypto/fingerprint-key"] = Key1 }),
        new StaticMonitor<CryptoOptions>(new CryptoOptions { ActiveKeyVersion = activeVersion }));

    [Fact]
    public async Task Field_encryption_roundtrips_and_hides_plaintext()
    {
        var cipher = await Protector(1).ProtectAsync("0012345678", "loopa.session:t1", default);
        Assert.StartsWith("v1.", cipher);
        Assert.DoesNotContain("0012345678", cipher);
        Assert.Equal("0012345678", await Protector(1).UnprotectAsync(cipher, "loopa.session:t1", default));
    }

    [Fact]
    public async Task Ciphertext_is_bound_to_its_purpose_tenant()
    {
        var cipher = await Protector(1).ProtectAsync("0012345678", "loopa.session:t1", default);
        await Assert.ThrowsAnyAsync<CryptographicException>(async () => await Protector(1).UnprotectAsync(cipher, "loopa.session:t2", default));
    }

    [Fact]
    public async Task Tampered_ciphertext_is_rejected()
    {
        var cipher = await Protector(1).ProtectAsync("0012345678", "p", default);
        var bytes = Base64Url.Decode(cipher[3..]);
        bytes[^1] ^= 0x01;
        await Assert.ThrowsAnyAsync<CryptographicException>(async () => await Protector(1).UnprotectAsync("v1." + Base64Url.Encode(bytes), "p", default));
    }

    [Fact]
    public async Task Key_rotation_keeps_old_ciphertexts_readable()
    {
        var old = await Protector(1).ProtectAsync("secret", "p", default);
        var rotated = Protector(2);
        Assert.StartsWith("v2.", await rotated.ProtectAsync("secret", "p", default));
        Assert.Equal("secret", await rotated.UnprotectAsync(old, "p", default));
    }

    [Fact]
    public async Task Fingerprint_is_deterministic_per_purpose()
    {
        var p = Protector(1);
        Assert.Equal(await p.FingerprintAsync("x", "a", default), await p.FingerprintAsync("x", "a", default));
        Assert.NotEqual(await p.FingerprintAsync("x", "a", default), await p.FingerprintAsync("x", "b", default));
    }

    [Fact]
    public void Hmac_verification_is_exact()
    {
        var key = "k"u8.ToArray();
        var sig = HmacSignature.Compute(key, 100, "nonce", "body"u8);
        Assert.True(HmacSignature.Verify(key, 100, "nonce", "body"u8, sig));
        Assert.False(HmacSignature.Verify(key, 101, "nonce", "body"u8, sig));
        Assert.False(HmacSignature.Verify(key, 100, "nonce2", "body"u8, sig));
    }
}

public class SecretIsolationTests
{
    private sealed class Recording : Core.Ports.Security.ISecretProvider
    {
        public string? Last;
        public ValueTask<string> GetAsync(string name, CancellationToken ct) { Last = name; return ValueTask.FromResult("v"); }
    }

    [Fact]
    public async Task Secrets_are_scoped_to_the_platform_environment()
    {
        var inner = new Recording();
        var sandbox = new EnvironmentScopedSecretProvider(inner, Options.Create(new PlatformOptions { Environment = PlatformEnvironment.Sandbox }));
        await sandbox.GetAsync("suitecrm/key", default);
        Assert.Equal("sandbox/suitecrm/key", inner.Last);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await sandbox.GetAsync("production/suitecrm/key", default));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await sandbox.GetAsync("../production/suitecrm/key", default));
    }

    [Fact]
    public async Task External_services_only_reach_their_own_namespace()
    {
        var inner = new Recording();
        var scoped = new PrefixedSecretProvider(inner, "services/sms");
        await scoped.GetAsync("api-key", default);
        Assert.Equal("services/sms/api-key", inner.Last);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await scoped.GetAsync("../../suitecrm/key", default));
    }

    [Theory]
    [InlineData("0012345678901", "********8901")]
    [InlineData("123", "***")]
    public void Account_numbers_are_masked(string input, string expected) => Assert.Equal(expected, Masking.MaskAccount(input));
}
