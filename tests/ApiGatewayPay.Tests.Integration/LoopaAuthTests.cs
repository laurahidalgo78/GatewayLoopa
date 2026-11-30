using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Web;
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
        Assert.DoesNotContain("refresh-cajero", stored.BackendCredential, StringComparison.Ordinal);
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

/// <summary>SuiteCRM simulado: grants OAuth2, relaciones nativas del usuario y Accounts por security_group_id_c.</summary>
public sealed class FakeSuiteCrm
{
    public const string Password = "Clave-Correcta-1";
    private int _tokenRequests;

    public int TokenRequests => Volatile.Read(ref _tokenRequests);

    public static string UserToken(string userId) =>
        "eyJhbGciOiJSUzI1NiJ9." + Base64Url.Encode(Encoding.UTF8.GetBytes($$"""{"sub":"{{userId}}"}""")) + ".firma";

    private async Task<HttpResponseMessage> RouteAsync(HttpRequestMessage request)
    {
        var path = request.RequestUri!.AbsolutePath;
        if (path == "/Api/access_token")
        {
            Interlocked.Increment(ref _tokenRequests);
            return Token(JsonDocument.Parse(await request.Content!.ReadAsStringAsync()).RootElement);
        }
        var token = request.Headers.Authorization?.Parameter;
        // Datos del comercio: solo con el token del propio usuario, como cuando SuiteCRM aplica sus roles y grupos.
        if (path.StartsWith("/Api/V8/module/LP_", StringComparison.Ordinal) || path.StartsWith("/Api/V8/module/AOS_", StringComparison.Ordinal) ||
            path.Contains("/relationships/accounts_lp_", StringComparison.Ordinal))
            return token == UserToken("u-cajero") ? CommerceData(path) : new HttpResponseMessage(HttpStatusCode.Unauthorized);
        // Identidad (usuarios, grupos, roles, cruce de comercios): solo la cuenta de servicio.
        if (token != "svc-token") return new HttpResponseMessage(HttpStatusCode.Unauthorized);
        return path switch
        {
            "/Api/V8/module/Users/u-cajero/relationships/SecurityGroups" or "/Api/V8/module/Users/u-sinperfil/relationships/SecurityGroups" =>
                Data($$$"""[{"type":"SecurityGroups","id":"{{{LoopaApiFactory.SecurityGroupId}}}","attributes":{"name":"SG_COMERCIO_900123456"}}]"""),
            "/Api/V8/module/Users/u-cajero/relationships/aclroles" => Data("""[{"type":"ACLRoles","id":"r-cajero","attributes":{"name":"Cajero / Vendedor POS"}}]"""),
            "/Api/V8/module/Users/u-sinperfil/relationships/aclroles" => Data("""[{"type":"ACLRoles","id":"r-otro","attributes":{"name":"Ventas Generales"}}]"""),
            "/Api/V8/module/Accounts" when HttpUtility.ParseQueryString(request.RequestUri.Query)["filter[security_group_id_c][value]"] == LoopaApiFactory.SecurityGroupId =>
                Data($$$"""[{"type":"Accounts","id":"{{{LoopaApiFactory.AccountId}}}","attributes":{"name":"Panadería La Espiga","security_group_id_c":"{{{LoopaApiFactory.SecurityGroupId}}}","estado_comercio_c":"Activo"}}]"""),
            "/Api/V8/module/Accounts" => Data("[]"),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        };
    }

    /// <summary>Parametrización con secretos (que nunca deben salir del gateway) y catálogo con productos ajenos o inactivos.</summary>
    private static HttpResponseMessage CommerceData(string path) => path switch
    {
        $"/Api/V8/module/Accounts/{LoopaApiFactory.AccountId}/relationships/accounts_lp_lp_parametrizacion_1" =>
            Data("""[{"type":"LP_LP_Parametrizacion","id":"par-espiga"}]"""),
        "/Api/V8/module/LP_LP_Parametrizacion/par-espiga" => Data("""
            {"type":"LP_LP_Parametrizacion","id":"par-espiga","attributes":{"name":"Parametrización La Espiga",
             "openpay_habilitado_c":"1","openpay_merchant_id_c":"mb-espiga-01","openpay_private_key_c":"sk_test_SECRETO",
             "openpay_public_key_c":"pk_test_espiga","openpay_ambiente_c":"Sandbox","llave_breb_comercio_c":"3001234567",
             "fe_habilitada_c":"1","fe_proveedor_tecnologico_c":"Proveedor_Integrado","fe_credenciales_api_c":"token-dian-SECRETO",
             "fe_prefijo_c":"FE","fe_resolucion_numero_c":"18760000099","fe_rango_inicial_c":"1","fe_rango_final_c":"5000","fe_vigencia_hasta_c":"2027-12-31",
             "visual_productos_activa_c":"1","control_inventario_c":"1","visual_ventas_modo_c":"Hibrido","habilitar_propinas_c":"1","habilitar_descuentos_c":"0",
             "ia_habilitada_c":"0","ia_proveedor_c":"","ia_cuota_mensual_c":"","ia_asistente_catalogo_c":"0",
             "offline_habilitado_c":"1","qr_offline_medios_habilitados_c":"^Nequi_QR^,^Daviplata_QR^",
             "qr_offline_plantilla_emvco_c":"PLANTILLA-EMVCO-SECRETA","limite_monto_offline_c":"500000.000000",
             "tipo_negocio_c":"Restaurante_Cafe","plan_adquirido_c":"Plan_Comercio_Pro","fecha_vencimiento_plan_c":"2027-01-01"}}
            """),
        "/Api/V8/module/AOS_Products" => Data($$$"""
            [{"type":"AOS_Products","id":"prod-cafe","attributes":{"name":"Café Huila 300g","part_number":"CF-300","type":"Good","price":"17500.000000",
              "stock_actual_c":"45","controlar_stock_c":"1","activo_c":"1","account_id_c":"{{{LoopaApiFactory.AccountId}}}","porcentaje_iva_c":"19.00"}},
             {"type":"AOS_Products","id":"prod-ajeno","attributes":{"name":"De otro comercio","price":"1000","activo_c":"1","account_id_c":"otro-comercio"}},
             {"type":"AOS_Products","id":"prod-inactivo","attributes":{"name":"Inactivo","price":"1000","activo_c":"0","account_id_c":"{{{LoopaApiFactory.AccountId}}}"}}]
            """),
        _ => new HttpResponseMessage(HttpStatusCode.NotFound),
    };

    private static HttpResponseMessage Token(JsonElement body)
    {
        var grant = body.GetProperty("grant_type").GetString();
        if (grant == "client_credentials" && body.GetProperty("client_secret").GetString() == "svc-secret") return TokenResponse("svc-token", null);
        if (grant == "password" && body.GetProperty("client_secret").GetString() == "user-secret" && body.GetProperty("password").GetString() == Password)
        {
            var user = body.GetProperty("username").GetString() switch { "cajero@espiga" => "u-cajero", "sinperfil@espiga" => "u-sinperfil", _ => null };
            if (user is not null) return TokenResponse(UserToken(user), "refresh-cajero");
        }
        return Json(HttpStatusCode.Unauthorized, """{"error":"invalid_grant"}""", "application/json");
    }

    private static HttpResponseMessage Data(string data) => Json(HttpStatusCode.OK, $$"""{"data":{{data}}}""", "application/vnd.api+json");

    private static HttpResponseMessage TokenResponse(string access, string? refresh) => Json(HttpStatusCode.OK,
        JsonSerializer.Serialize(new Dictionary<string, object?> { ["token_type"] = "Bearer", ["expires_in"] = 3600, ["access_token"] = access, ["refresh_token"] = refresh }),
        "application/json");

    private static HttpResponseMessage Json(HttpStatusCode status, string body, string mediaType) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, mediaType) };

    public sealed class Handler(FakeSuiteCrm crm) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => crm.RouteAsync(request);
    }
}
