using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using ApiGatewayPay.Infrastructure.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace ApiGatewayPay.Tests.Integration;

/// <summary>
/// API completa en memoria contra un SuiteCRM simulado a nivel HTTP (se prueba el adaptador real), sobre una base SQLite
/// propia, con el worker de cola activo y tiempos acelerados.
/// </summary>
public class LoopaApiFactory : WebApplicationFactory<Program>
{
    public const string AccountId = "6f1c0a52-0000-4000-8000-000000000001";
    public const string SecurityGroupId = "9a2b0c11-0000-4000-8000-0000000000aa";
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly string _db = Path.Combine(Path.GetTempPath(), $"agp-test-{Guid.NewGuid():N}.db");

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
                ["Persistence:ConnectionString"] = $"Data Source={_db}",
                ["Queue:PollIntervalMilliseconds"] = "100",
                ["RateLimiting:AuthPerMinute"] = "1000",
                ["RateLimiting:MoneyPerMinute"] = "1000",
                ["RateLimiting:GlobalPerMinute"] = "100000",
                ["DevSecrets:sandbox/suitecrm/service-client-secret"] = "svc-secret",
                ["DevSecrets:sandbox/suitecrm/user-client-secret"] = "user-secret",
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

    public T WithDb<T>(Func<AppDbContext, T> query)
    {
        using var scope = Services.CreateScope();
        return query(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }

    public string Secret(string name) => Services.GetRequiredService<IConfiguration>()[$"DevSecrets:sandbox/{name}"]!;

    public HttpClient Anonymous() => CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

    public Task<HttpResponseMessage> LoginAsync(string username, string password = FakeSuiteCrm.Password) =>
        Anonymous().PostAsJsonAsync("/api/v1/auth/login", new { username, password });

    /// <summary>Cliente con el JWT del gateway de un usuario de comercio.</summary>
    public async Task<HttpClient> AsAsync(string username)
    {
        var login = await LoginAsync(username);
        login.EnsureSuccessStatusCode();
        var client = Anonymous();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", (await login.JsonAsync()).GetProperty("access_token").GetString());
        return client;
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        foreach (var f in new[] { _db, _db + "-wal", _db + "-shm" })
            try { File.Delete(f); } catch (IOException) { }
    }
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

