using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using ApiGatewayPay.Infrastructure.Crypto;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace ApiGatewayPay.Tests.Integration;

/// <summary>API completa con Auth:Mode=Loopa contra un SuiteCRM simulado a nivel HTTP (se prueba el adaptador real).</summary>
public class LoopaApiFactory : ApiFactory
{
    public const string AccountId = "6f1c0a52-0000-4000-8000-000000000001";
    public const string SecurityGroupId = "9a2b0c11-0000-4000-8000-0000000000aa";

    public FakeSuiteCrm SuiteCrm { get; } = new();

    /// <summary>
    /// Program.cs lee el modo de autenticación y el adaptador al componer servicios, antes de que se apliquen los
    /// overrides de ConfigureAppConfiguration; por eso estos valores van como settings del host.
    /// </summary>
    private static readonly Dictionary<string, string> HostSettings = new()
    {
        ["Auth:Mode"] = "Loopa",
        ["Loopa:Adapter"] = "SuiteCrm",
        ["Loopa:SuiteCrm:BaseUrl"] = "https://crm.loopa.test",
        ["Loopa:SuiteCrm:ServiceClient:ClientId"] = "gateway-test",
        ["Loopa:SuiteCrm:UserClient:ClientId"] = "pos-test",
    };

    protected override Dictionary<string, string?> Overrides => new()
    {
        ["DevSecrets:sandbox/suitecrm/service-client-secret"] = "svc-secret",
        ["DevSecrets:sandbox/suitecrm/user-client-secret"] = "user-secret",
    };

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        foreach (var (key, value) in HostSettings) builder.UseSetting(key, value);
        base.ConfigureWebHost(builder);
        // Solo se reemplaza el transporte: allowlist, resiliencia y logging del cliente endurecido siguen activos.
        builder.ConfigureTestServices(services =>
        {
            services.AddHttpClient("suitecrm").ConfigurePrimaryHttpMessageHandler(() => new FakeSuiteCrm.Handler(SuiteCrm));
            services.AddHttpClient("suitecrm-auth").ConfigurePrimaryHttpMessageHandler(() => new FakeSuiteCrm.Handler(SuiteCrm));
        });
    }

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
}

public class LoopaAuthTests(LoopaApiFactory factory) : IClassFixture<LoopaApiFactory>
{
    [Fact]
    public async Task Login_returns_a_gateway_token_with_the_commerce_context()
    {
        var response = await factory.LoginAsync("cajero@espiga");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.JsonAsync();
        Assert.Equal(("cajero", LoopaApiFactory.AccountId), (body.GetProperty("role").GetString(), body.GetProperty("comercio_id").GetString()));

        var claims = Claims(body.GetProperty("access_token").GetString()!);
        Assert.Equal("u-cajero", claims.GetProperty("sub").GetString());
        Assert.Equal(LoopaApiFactory.AccountId, claims.GetProperty("tid").GetString());
        Assert.Equal(LoopaApiFactory.SecurityGroupId, claims.GetProperty("sgid").GetString());
        Assert.Equal("cajero", claims.GetProperty("role").GetString());
        Assert.Matches("^[0-9a-f]{32}$", claims.GetProperty("sid").GetString());
        var scopes = claims.GetProperty("scope").GetString()!.Split(' ');
        Assert.Contains("ventas:write", scopes);
        Assert.DoesNotContain("pagos:write", scopes); // el cajero no registra egresos (§3.2)

        // Los tokens de SuiteCRM nunca salen del gateway y se guardan cifrados.
        var raw = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain(FakeSuiteCrm.UserToken("u-cajero"), raw, StringComparison.Ordinal);
        var stored = factory.WithDb(db => db.LoopaSessions.Single(s => s.Id == Guid.Parse(claims.GetProperty("sid").GetString()!)));
        Assert.DoesNotContain("refresh-u-cajero", stored.BackendCredential, StringComparison.Ordinal);
        Assert.Equal((LoopaApiFactory.AccountId, "cajero"), (stored.CommerceId, stored.Role));
    }

    [Fact]
    public async Task Wrong_password_and_unknown_user_get_the_same_answer()
    {
        var wrongPassword = await factory.LoginAsync("cajero@espiga", "incorrecta");
        var unknownUser = await factory.LoginAsync("nadie@espiga", "incorrecta");
        Assert.Equal(HttpStatusCode.BadRequest, wrongPassword.StatusCode);
        Assert.Equal("invalid_grant", await wrongPassword.CodeAsync());
        Assert.Equal((unknownUser.StatusCode, "invalid_grant"), (wrongPassword.StatusCode, await unknownUser.CodeAsync()));
    }

    [Fact]
    public async Task A_user_without_a_loopa_profile_is_forbidden()
    {
        var response = await factory.LoginAsync("sinperfil@espiga");
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("loopa_profile_required", await response.CodeAsync());
    }

    [Fact]
    public async Task Malformed_login_is_rejected_before_reaching_suitecrm()
    {
        var before = factory.SuiteCrm.TokenRequests;
        var response = await factory.Anonymous().PostAsJsonAsync("/api/v1/auth/login", new { username = "cajero@espiga" });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("validation_failed", await response.CodeAsync());
        Assert.Equal(before, factory.SuiteCrm.TokenRequests);
    }

    [Fact]
    public async Task Refresh_rotates_the_token_and_detects_reuse()
    {
        var login = await (await factory.LoginAsync("cajero@espiga")).JsonAsync();
        var first = login.GetProperty("refresh_token").GetString()!;

        var refreshed = await Refresh(first);
        Assert.Equal(HttpStatusCode.OK, refreshed.StatusCode);
        var renewed = await refreshed.JsonAsync();
        var second = renewed.GetProperty("refresh_token").GetString()!;
        Assert.NotEqual(first, second);
        Assert.Equal(Claims(login.GetProperty("access_token").GetString()!).GetProperty("sid").GetString(),
            Claims(renewed.GetProperty("access_token").GetString()!).GetProperty("sid").GetString()); // misma sesión

        Assert.Equal(HttpStatusCode.BadRequest, (await Refresh(first)).StatusCode);  // reutilización
        Assert.Equal(HttpStatusCode.BadRequest, (await Refresh(second)).StatusCode); // la familia quedó revocada
    }

    [Fact]
    public async Task Logout_ends_the_session_and_discards_the_suitecrm_tokens()
    {
        var login = await (await factory.LoginAsync("cajero@espiga")).JsonAsync();
        var refresh = login.GetProperty("refresh_token").GetString()!;
        var sid = Guid.Parse(Claims(login.GetProperty("access_token").GetString()!).GetProperty("sid").GetString()!);

        Assert.Equal(HttpStatusCode.OK, (await factory.Anonymous().PostAsJsonAsync("/api/v1/auth/logout", new { refresh_token = refresh })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Refresh(refresh)).StatusCode);
        var session = factory.WithDb(db => db.LoopaSessions.Single(s => s.Id == sid));
        Assert.NotNull(session.RevokedAt);
        Assert.Empty(session.BackendCredential);
    }

    [Fact]
    public async Task The_gateway_token_authenticates_but_only_grants_its_own_scopes()
    {
        var login = await (await factory.LoginAsync("cajero@espiga")).JsonAsync();
        var client = factory.Anonymous();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login.GetProperty("access_token").GetString());

        var response = await client.GetAsync("/v1/payments"); // requiere payments:read, ajeno a Loopa
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode); // autenticado (no 401) pero sin el scope
        Assert.Equal("insufficient_scope", await response.CodeAsync());
    }

    private Task<HttpResponseMessage> Refresh(string token) =>
        factory.Anonymous().PostAsJsonAsync("/api/v1/auth/refresh", new { refresh_token = token });

    private static JsonElement Claims(string jwt) => JsonDocument.Parse(Base64Url.Decode(jwt.Split('.')[1])).RootElement;
}
