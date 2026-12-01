using System.Net;
using System.Text.Json;

namespace ApiGatewayPay.Tests.Integration;

public class SecurityTests(LoopaApiFactory f) : IClassFixture<LoopaApiFactory>
{
    [Theory]
    [InlineData("/api/v1/comercio/parametrizacion")]
    [InlineData("/api/v1/productos")]
    [InlineData("/api/v1/pagos")]
    [InlineData("/api/v1/casos")]
    public async Task Every_business_endpoint_requires_authentication(string path)
    {
        var r = await f.Anonymous().GetAsync(path);
        Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
        Assert.Equal("application/problem+json", r.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task Forged_or_tampered_tokens_are_rejected()
    {
        var client = f.Anonymous();
        client.DefaultRequestHeaders.Authorization = new("Bearer", "eyJhbGciOiJub25lIn0.eyJzdWIiOiJ4IiwidGlkIjoiY29tZXJjaW8tYiJ9.");
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/v1/productos")).StatusCode);

        var valid = await f.AsAsync("cajero@espiga");
        var token = valid.DefaultRequestHeaders.Authorization!.Parameter!;
        var parts = token.Split('.');
        var payload = JsonSerializer.Deserialize<Dictionary<string, object>>(Convert.FromBase64String(Pad(parts[1])))!;
        payload["tid"] = "otro-comercio";
        var forged = $"{parts[0]}.{Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(payload)).TrimEnd('=').Replace('+', '-').Replace('/', '_')}.{parts[2]}";
        client.DefaultRequestHeaders.Authorization = new("Bearer", forged);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/v1/productos")).StatusCode);

        static string Pad(string s) => s.Replace('-', '+').Replace('_', '/') + new string('=', (4 - s.Length % 4) % 4);
    }

    [Theory]
    [InlineData("""{"tipoPago":"efectivo","montoMinor":100,"estado":"pagado"}""", "invalid_request")] // asignación masiva
    [InlineData("""{"tipoPago":"efectivo","montoMinor":"100"}""", "invalid_request")]                  // número como texto
    [InlineData("""{"tipoPago":"efectivo","montoMinor":100,"montoMinor":1}""", "invalid_request")]     // claves duplicadas
    [InlineData("""{"tipoPago":"efectivo","montoMinor":-5}""", "validation_failed")]
    [InlineData("""{"tipoPago":"<script>alert(1)</script>","montoMinor":100}""", "validation_failed")]
    [InlineData("not json", "invalid_request")]
    public async Task Payloads_are_validated_strictly(string json, string expectedCode)
    {
        var r = await (await f.AsAsync("cajero@espiga")).PostRawAsync("/api/v1/ventas", json, HttpExtensions.NewKey());
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        Assert.Equal(expectedCode, await r.CodeAsync());
        Assert.DoesNotContain("script", await r.Content.ReadAsStringAsync()); // no se refleja la entrada
    }

    [Fact]
    public async Task Oversized_payload_is_rejected()
    {
        var r = await (await f.AsAsync("cajero@espiga")).PostRawAsync("/api/v1/casos", "{\"descripcion\":\"" + new string('a', 70_000) + "\"}");
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, r.StatusCode);
    }

    [Fact]
    public async Task Responses_carry_security_headers_and_uniform_errors()
    {
        // Anónimo: 401 incluso para rutas inexistentes (la política por defecto no revela qué rutas existen).
        Assert.Equal(HttpStatusCode.Unauthorized, (await f.Anonymous().GetAsync("/api/v1/no-existe")).StatusCode);
        var r = await (await f.AsAsync("cajero@espiga")).GetAsync("/api/v1/no-existe");
        Assert.Equal(HttpStatusCode.NotFound, r.StatusCode);
        var error = await r.JsonAsync();
        Assert.Equal("not_found", error.GetProperty("code").GetString());
        Assert.True(error.TryGetProperty("correlationId", out _));
        Assert.False(error.TryGetProperty("stackTrace", out _));
        Assert.Equal("nosniff", r.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal("DENY", r.Headers.GetValues("X-Frame-Options").Single());
        Assert.Contains("default-src 'none'", r.Headers.GetValues("Content-Security-Policy").Single());
        Assert.Equal("no-store", r.Headers.CacheControl!.ToString());
        Assert.False(r.Headers.Contains("Server"));
    }

    [Fact]
    public async Task Correlation_id_is_echoed_only_when_safe()
    {
        var client = f.Anonymous();
        var ok = new HttpRequestMessage(HttpMethod.Get, "/health");
        ok.Headers.Add("X-Correlation-Id", "abc-123-def-456");
        Assert.Equal("abc-123-def-456", (await client.SendAsync(ok)).Headers.GetValues("X-Correlation-Id").Single());

        var evil = new HttpRequestMessage(HttpMethod.Get, "/health");
        evil.Headers.TryAddWithoutValidation("X-Correlation-Id", "x\" injected=\"1");
        Assert.NotEqual("x\" injected=\"1", (await client.SendAsync(evil)).Headers.GetValues("X-Correlation-Id").Single());
    }

    [Fact]
    public async Task Health_endpoints_are_public_and_minimal()
    {
        var health = await f.Anonymous().GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
        var ready = await f.Anonymous().GetAsync("/ready");
        Assert.Equal(HttpStatusCode.OK, ready.StatusCode);
        var checks = (await ready.JsonAsync()).GetProperty("checks").EnumerateArray().Select(c => c.GetProperty("name").GetString()).ToList();
        Assert.Equal(["certificates", "database", "suitecrm"], checks.Order(StringComparer.Ordinal));
    }
}

public class LockoutTests(LoopaApiFactory f) : IClassFixture<LoopaApiFactory>
{
    [Fact]
    public async Task Account_locks_after_repeated_failures_even_with_the_right_password()
    {
        for (var i = 0; i < 5; i++) await f.LoginAsync("admin@espiga", "mala-" + i);
        var r = await f.LoginAsync("admin@espiga");
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
    }
}

public class RateLimitTests(RateLimitTests.StrictFactory f) : IClassFixture<RateLimitTests.StrictFactory>
{
    public sealed class StrictFactory : LoopaApiFactory
    {
        protected override Dictionary<string, string?> Overrides => new() { ["RateLimiting:AuthPerMinute"] = "3" };
    }

    [Fact]
    public async Task Auth_endpoint_is_rate_limited()
    {
        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 5; i++) statuses.Add((await f.LoginAsync("nadie@espiga", "x")).StatusCode);
        Assert.Contains(HttpStatusCode.TooManyRequests, statuses);
    }
}
