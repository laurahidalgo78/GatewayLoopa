using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using ApiGatewayPay.Infrastructure.Crypto;
using ApiGatewayPay.Infrastructure.Redis;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace ApiGatewayPay.Tests.Integration;

/// <summary>
/// API completa en memoria contra un SuiteCRM simulado a nivel HTTP (se prueba el adaptador real), con Redis en memoria
/// propio, el worker de cola activo y tiempos acelerados.
/// </summary>
public class LoopaApiFactory : WebApplicationFactory<Program>
{
    public const string AccountId = "6f1c0a52-0000-4000-8000-000000000001";
    public const string SecurityGroupId = "9a2b0c11-0000-4000-8000-0000000000aa";
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public FakeSuiteCrm SuiteCrm { get; } = new();

    /// <summary>
    /// Program.cs lee la configuración de SuiteCRM al componer servicios, antes de que se apliquen los overrides de
    /// ConfigureAppConfiguration; por eso estos valores van como settings del host.
    /// </summary>
    private static readonly Dictionary<string, string> HostSettings = new()
    {
        ["Loopa:SuiteCrm:BaseUrl"] = "https://crm.loopa.test",
        ["Loopa:SuiteCrm:ServiceClient:ClientId"] = "gateway-test",
        ["Loopa:SuiteCrm:UserClient:ClientId"] = "pos-test",
        ["Redis:Provider"] = "InMemory",
        ["Loopa:SuiteCrm:ProductTaxField"] = "porcentaje_iva_c", // el SuiteCRM simulado sí lo tiene, aunque el entorno local no
        ["Loopa:SuiteCrm:SaleItemProductField"] = "product_id_c", // ídem: el simulado lo tiene, la instancia no
    };

    protected virtual Dictionary<string, string?> Overrides => new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        foreach (var (key, value) in HostSettings) builder.UseSetting(key, value);
        builder.UseEnvironment("Development");
        builder.ConfigureAppConfiguration((_, c) =>
        {
            var settings = new Dictionary<string, string?>
            {
                ["Queue:PollIntervalMilliseconds"] = "100",
                ["RateLimiting:AuthPerMinute"] = "1000",
                ["RateLimiting:MoneyPerMinute"] = "1000",
                ["RateLimiting:GlobalPerMinute"] = "100000",
                ["DevSecrets:sandbox/suitecrm/service-client-secret"] = "svc-secret",
                ["DevSecrets:sandbox/suitecrm/user-client-secret"] = "user-secret",
                ["DevSecrets:sandbox/invoicing/webhook-secret"] = "invoicing-webhook-test-secret",
            };
            foreach (var (k, v) in Overrides) settings[k] = v;
            c.AddInMemoryCollection(settings);
        });
        // Solo se reemplaza el transporte: allowlist, resiliencia y logging del cliente endurecido siguen activos.
        builder.ConfigureTestServices(services =>
        {
            services.AddHttpClient("suitecrm").ConfigurePrimaryHttpMessageHandler(() => new FakeSuiteCrm.Handler(SuiteCrm));
            services.AddHttpClient("suitecrm-auth").ConfigurePrimaryHttpMessageHandler(() => new FakeSuiteCrm.Handler(SuiteCrm));
        });
    }

    /// <summary>El estado técnico del gateway (sesiones, refresh tokens, idempotencia, webhooks, cola).</summary>
    public IRedisStore Redis => Services.GetRequiredService<IRedisStore>();

    /// <summary>El registro de un webhook en la bandeja, o null si no se registró.</summary>
    public async Task<IReadOnlyDictionary<string, string>?> WebhookAsync(string provider, string eventId) =>
        await Redis.GetStringAsync(RedisKeys.WebhookEvent(provider, eventId)) is { } id
            ? await Redis.GetHashAsync(RedisKeys.WebhookInbox(Guid.ParseExact(id, "N")))
            : null;

    public string Secret(string name) => Services.GetRequiredService<IConfiguration>()[$"DevSecrets:sandbox/{name}"]!;

    /// <summary>Aviso firmado como lo envían Openpay y el proveedor de facturación: HMAC sobre "{timestamp}.{nonce}.{cuerpo}".</summary>
    /// <param name="secretName">Secreto con el que firma el emisor, p. ej. openpay/webhook-secret.</param>
    public Task<HttpResponseMessage> SendWebhookAsync(string url, string secretName, string type, string transactionId,
        string? nonce = null, string? secret = null, bool sign = true)
    {
        var body = Encoding.UTF8.GetBytes($$$"""{"type":"{{{type}}}","event_date":"2026-12-01T15:00:00-05:00","transaction":{"id":"{{{transactionId}}}","status":"completed"}}""");
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        nonce ??= HmacSignature.NewNonce();
        var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new ByteArrayContent(body) };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        request.Headers.Add("X-Loopa-Timestamp", timestamp.ToString(CultureInfo.InvariantCulture));
        request.Headers.Add("X-Loopa-Nonce", nonce);
        if (sign)
        {
            var key = Encoding.UTF8.GetBytes(secret ?? Secret(secretName));
            request.Headers.Add("X-Loopa-Signature", "v1=" + HmacSignature.Compute(key, timestamp, nonce, body));
        }
        return Anonymous().SendAsync(request);
    }

    /// <summary>El webhook se procesa en segundo plano (cola): espera su resultado en la bandeja.</summary>
    public async Task<string?> WaitForWebhookResultAsync(string provider, string eventId)
    {
        for (var i = 0; i < 100; i++)
        {
            if (await WebhookAsync(provider, eventId) is { } webhook && webhook.TryGetValue("result", out var result)) return result;
            await Task.Delay(100);
        }
        return null;
    }

    public HttpClient Anonymous() => CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

    public Task<HttpResponseMessage> LoginAsync(string username, string password = FakeSuiteCrm.Password, string commerceId = AccountId) =>
        Anonymous().PostAsJsonAsync("/api/v1/auth/login", new { username, password, comercio_id = commerceId });

    /// <summary>Cliente con el JWT del gateway de un usuario de comercio.</summary>
    public async Task<HttpClient> AsAsync(string username)
    {
        var login = await LoginAsync(username);
        login.EnsureSuccessStatusCode();
        var client = Anonymous();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", (await login.JsonAsync()).GetProperty("access_token").GetString());
        return client;
    }
}


/// <summary>Cliente mínimo de Server-Sent Events, como el de la app: lee "event:" y "data:" hasta la línea en blanco.</summary>
public sealed class EventStream : IDisposable
{
    private readonly HttpResponseMessage _response;
    private readonly StreamReader _reader;

    private EventStream(HttpResponseMessage response, StreamReader reader) => (_response, _reader) = (response, reader);

    public HttpStatusCode Status => _response.StatusCode;

    public string? ContentType => _response.Content.Headers.ContentType?.MediaType;

    public static async Task<EventStream> OpenAsync(HttpClient client)
    {
        var response = await client.GetAsync("/api/v1/eventos", HttpCompletionOption.ResponseHeadersRead);
        return new EventStream(response, new StreamReader(await response.Content.ReadAsStreamAsync()));
    }

    /// <returns>Los datos del siguiente evento de ese tipo, o null si el servidor cerró la conexión antes.</returns>
    public async Task<JsonElement?> NextAsync(string type, int timeoutSeconds = 10)
    {
        string? current = null;
        while (await ReadLineAsync(timeoutSeconds) is { } line)
        {
            if (line.StartsWith("event: ", StringComparison.Ordinal)) current = line["event: ".Length..];
            else if (line.StartsWith("data: ", StringComparison.Ordinal) && current == type) return JsonDocument.Parse(line["data: ".Length..]).RootElement.Clone();
            else if (line.Length == 0) current = null;
        }
        return null;
    }

    /// <summary>true si el servidor cierra la conexión dentro del plazo.</summary>
    public async Task<bool> ClosesWithinAsync(int timeoutSeconds)
    {
        try
        {
            while (await ReadLineAsync(timeoutSeconds) is not null) { }
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    public void Dispose()
    {
        _reader.Dispose();
        _response.Dispose();
    }

    private Task<string?> ReadLineAsync(int timeoutSeconds) => _reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(timeoutSeconds));
}

public static class HttpExtensions
{
    public static async Task<JsonElement> JsonAsync(this HttpResponseMessage r) => await r.Content.ReadFromJsonAsync<JsonElement>();

    public static async Task<string> CodeAsync(this HttpResponseMessage r) => (await r.JsonAsync()).GetProperty("code").GetString()!;

    public static Task<HttpResponseMessage> PostJsonAsync(this HttpClient c, string url, object body, string? idempotencyKey = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(body, options: LoopaApiFactory.Json) };
        if (idempotencyKey is not null) request.Headers.Add("Idempotency-Key", idempotencyKey);
        return c.SendAsync(request);
    }

    public static Task<HttpResponseMessage> PostRawAsync(this HttpClient c, string url, string json, string? idempotencyKey = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };
        if (idempotencyKey is not null) request.Headers.Add("Idempotency-Key", idempotencyKey);
        return c.SendAsync(request);
    }

    public static string NewKey() => Guid.NewGuid().ToString("N");
}

