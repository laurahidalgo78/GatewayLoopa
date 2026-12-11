using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using ApiGatewayPay.Infrastructure.Crypto;
using ApiGatewayPay.Infrastructure.Redis;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace ApiGatewayPay.Tests.Integration;

public class LoopaAuthTests(LoopaApiFactory factory) : IClassFixture<LoopaApiFactory>
{
    [Fact]
    public async Task Login_returns_a_gateway_token_with_the_commerce_context()
    {
        var response = await factory.LoginAsync("cajero@espiga");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.JsonAsync();
        Assert.Equal(LoopaApiFactory.AccountId, body.GetProperty("comercio_id").GetString());
        Assert.False(body.TryGetProperty("role", out _)); // los roles los gestiona SuiteCRM

        var claims = Claims(body.GetProperty("access_token").GetString()!);
        Assert.Equal("u-cajero", claims.GetProperty("sub").GetString());
        Assert.Equal(LoopaApiFactory.AccountId, claims.GetProperty("tid").GetString());
        Assert.Equal(LoopaApiFactory.SecurityGroupId, claims.GetProperty("sgid").GetString());
        Assert.False(claims.TryGetProperty("role", out _));
        Assert.Matches("^[0-9a-f]{32}$", claims.GetProperty("sid").GetString());
        var scopes = claims.GetProperty("scope").GetString()!.Split(' ');
        Assert.Contains("ventas:write", scopes);
        Assert.Contains("pagos:write", scopes); // todos los del gateway: qué puede hacer cada usuario lo decide SuiteCRM

        // Los tokens de SuiteCRM nunca salen del gateway y se guardan cifrados.
        var raw = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain(FakeSuiteCrm.UserToken("u-cajero"), raw, StringComparison.Ordinal);
        var stored = await factory.Redis.GetHashAsync(RedisKeys.Session(Guid.Parse(claims.GetProperty("sid").GetString()!)));
        Assert.NotNull(stored);
        Assert.DoesNotContain("refresh-u-cajero", stored["credential"], StringComparison.Ordinal);
        Assert.Equal((LoopaApiFactory.AccountId, LoopaApiFactory.SecurityGroupId), (stored["commerce"], stored["securityGroup"]));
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

    [Theory]
    [InlineData("externo@otro", LoopaApiFactory.AccountId)] // SuiteCRM no le muestra ese comercio (403)
    [InlineData("cajero@espiga", "comercio-inexistente")]   // no existe (404)
    public async Task A_commerce_suitecrm_does_not_show_to_the_user_is_forbidden(string user, string commerceId)
    {
        var response = await factory.LoginAsync(user, commerceId: commerceId);
        Assert.Equal((HttpStatusCode.Forbidden, "commerce_not_allowed"), (response.StatusCode, await response.CodeAsync()));
    }

    [Fact]
    public async Task Login_without_commerce_resolves_the_users_commerce()
    {
        var response = await factory.Anonymous().PostAsJsonAsync("/api/v1/auth/login", new { username = "cajero@espiga", password = FakeSuiteCrm.Password });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.JsonAsync();
        Assert.Equal(LoopaApiFactory.AccountId, body.GetProperty("comercio_id").GetString());

        var denied = await factory.Anonymous().PostAsJsonAsync("/api/v1/auth/login", new { username = "externo@otro", password = FakeSuiteCrm.Password });
        Assert.Equal((HttpStatusCode.Forbidden, "commerce_not_allowed"), (denied.StatusCode, await denied.CodeAsync()));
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
        Assert.Null(await factory.Redis.GetHashAsync(RedisKeys.Session(sid))); // la sesión y su credencial se borran
    }

    [Fact]
    public async Task Suitecrm_decides_what_each_user_can_do_with_the_users_own_token()
    {
        var login = await (await factory.LoginAsync("cajero@espiga")).JsonAsync();
        var client = factory.Anonymous();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login.GetProperty("access_token").GetString());

        var response = await client.GetAsync("/api/v1/pagos"); // el gateway lo deja pasar; SuiteCRM no le da la tesorería al cajero
        Assert.Equal((HttpStatusCode.Forbidden, "forbidden"), (response.StatusCode, await response.CodeAsync()));
        Assert.Contains(factory.SuiteCrm.Calls, c => c.Path == "/Api/V8/module/LP_LP_Pagos" && c.Token == FakeSuiteCrm.UserToken("u-cajero"));

        Assert.Equal(HttpStatusCode.OK, (await (await factory.AsAsync("admin@espiga")).GetAsync("/api/v1/pagos")).StatusCode);
    }

    private Task<HttpResponseMessage> Refresh(string token) =>
        factory.Anonymous().PostAsJsonAsync("/api/v1/auth/refresh", new { refresh_token = token });

    private static JsonElement Claims(string jwt) => JsonDocument.Parse(Base64Url.Decode(jwt.Split('.')[1])).RootElement;
}
