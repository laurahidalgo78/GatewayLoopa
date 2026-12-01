using System.Net;
using System.Text;
using System.Text.Json;
using System.Web;
using ApiGatewayPay.Api.Security;
using ApiGatewayPay.Core.Common;
using ApiGatewayPay.Core.Ports.Loopa;
using ApiGatewayPay.Core.Ports.Security;
using ApiGatewayPay.Core.UseCases.Loopa;
using ApiGatewayPay.Infrastructure.Platform;
using ApiGatewayPay.Infrastructure.SuiteCrm;
using ApiGatewayPay.Infrastructure.SuiteCrm.Auth;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace ApiGatewayPay.Tests.Unit;

public class LoopaLoginServiceTests
{
    private static readonly LoopaCommerce Espiga = new("acc-espiga", "Panadería La Espiga", "sg-espiga", "Activo");
    private static readonly LoopaCommerce Otra = new("acc-otra", "Otra Tienda", "sg-otra", "Activo");

    [Fact]
    public async Task Cajero_with_one_commerce_gets_a_session_with_the_profile_scopes()
    {
        var sessions = new InMemoryLoopaSessions();
        var session = await Service(new FakeIdentity(["Cajero / Vendedor POS"], [Espiga]), sessions).LoginAsync("cajero", "ok", null, TimeSpan.FromHours(8), default);

        Assert.NotNull(session);
        Assert.Equal(("u-1", "acc-espiga", "sg-espiga", "cajero"), (session.UserId, session.CommerceId, session.SecurityGroupId, session.Role));
        Assert.Equal(new[] { "ventas:read", "ventas:write" }, session.Scopes);
        Assert.Equal("cred-u-1", (await sessions.GetCredentialAsync(session.Id, default))!.Value);
    }

    [Fact]
    public async Task Invalid_credentials_return_null_and_open_no_session()
    {
        var sessions = new InMemoryLoopaSessions();
        Assert.Null(await Service(new FakeIdentity(["Cajero / Vendedor POS"], [Espiga]) { Rejects = true }, sessions)
            .LoginAsync("cajero", "mala", null, TimeSpan.FromHours(8), default));
        Assert.Empty(sessions.All);
    }

    [Fact]
    public async Task Users_without_a_loopa_profile_are_rejected()
    {
        var ex = await Assert.ThrowsAsync<AppException>(() =>
            Service(new FakeIdentity(["Ventas Generales"], [Espiga])).LoginAsync("x", "ok", null, TimeSpan.FromHours(8), default));
        Assert.Equal((ErrorKind.Forbidden, "loopa_profile_required"), (ex.Kind, ex.Code));
    }

    [Fact]
    public async Task Profiles_are_matched_by_acl_role_name_and_their_scopes_combined()
    {
        var session = await Service(new FakeIdentity([" cajero / vendedor pos ", "Contador / Auxiliar Facturación"], [Espiga]))
            .LoginAsync("x", "ok", null, TimeSpan.FromHours(8), default);
        Assert.Equal("contador", session!.Role); // precedencia: orden de Loopa:Access:Roles
        Assert.Equal(new[] { "facturacion:emitir", "pagos:read", "ventas:read", "ventas:write" }, session.Scopes);
    }

    [Theory]
    [InlineData(0, null, "commerce_not_assigned")]
    [InlineData(2, null, "commerce_required")]
    [InlineData(2, "acc-desconocido", "commerce_not_allowed")]
    public async Task Commerce_must_be_unambiguous_and_belong_to_the_user(int commerces, string? requested, string code)
    {
        var identity = new FakeIdentity(["Cajero / Vendedor POS"], new[] { Espiga, Otra }.Take(commerces).ToList());
        var ex = await Assert.ThrowsAsync<AppException>(() => Service(identity).LoginAsync("x", "ok", requested, TimeSpan.FromHours(8), default));
        Assert.Equal(code, ex.Code);
    }

    [Fact]
    public async Task A_user_with_several_commerces_chooses_one_of_them()
    {
        var session = await Service(new FakeIdentity(["Cajero / Vendedor POS"], [Espiga, Otra])).LoginAsync("x", "ok", "acc-otra", TimeSpan.FromHours(8), default);
        Assert.Equal(("acc-otra", "sg-otra"), (session!.CommerceId, session.SecurityGroupId));
    }

    [Fact]
    public async Task Super_admin_can_operate_any_existing_commerce()
    {
        var identity = new FakeIdentity(["SuperAdmin Loopa"], []) { AnyCommerce = Otra };
        var session = await Service(identity).LoginAsync("admin", "ok", "acc-otra", TimeSpan.FromHours(8), default);
        Assert.Equal(("acc-otra", "super_admin"), (session!.CommerceId, session.Role));
    }

    private static LoopaLoginService Service(FakeIdentity identity, InMemoryLoopaSessions? sessions = null) =>
        new(identity, sessions ?? new InMemoryLoopaSessions(), new StaticMonitor<LoopaAccessOptions>(new LoopaAccessOptions
        {
            Roles =
            [
                new() { Key = "super_admin", AclRoleName = "SuperAdmin Loopa", AllCommerces = true, Scopes = ["comercio:read"] },
                new() { Key = "contador", AclRoleName = "Contador / Auxiliar Facturación", Scopes = ["ventas:read", "pagos:read", "facturacion:emitir"] },
                new() { Key = "cajero", AclRoleName = "Cajero / Vendedor POS", Scopes = ["ventas:write", "ventas:read"] },
            ],
        }), TimeProvider.System);

    private sealed class FakeIdentity(IReadOnlyList<string> aclRoles, IReadOnlyList<LoopaCommerce> commerces) : ILoopaIdentityGateway
    {
        public bool Rejects { get; init; }
        public LoopaCommerce? AnyCommerce { get; init; }

        public Task<LoopaSignIn?> SignInAsync(string username, string password, CancellationToken ct) =>
            Task.FromResult(Rejects ? null : new LoopaSignIn(new LoopaUser("u-1", [new LoopaSecurityGroup("sg-espiga", "SG_COMERCIO_900123456")], aclRoles), "cred-u-1"));

        public Task<IReadOnlyList<LoopaCommerce>> FindCommercesAsync(IReadOnlyList<LoopaSecurityGroup> groups, CancellationToken ct) => Task.FromResult(commerces);

        public Task<LoopaCommerce?> GetCommerceAsync(string commerceId, CancellationToken ct) =>
            Task.FromResult(AnyCommerce?.Id == commerceId ? AnyCommerce : null);
    }
}

public class SuiteCrmIdentityGatewayTests
{
    [Fact]
    public async Task Sign_in_reads_groups_and_roles_from_the_native_relationships_with_the_service_account()
    {
        var crm = new FakeCrm();
        var signIn = await Gateway(crm).SignInAsync("cajero@espiga", FakeCrm.Password, default);

        Assert.NotNull(signIn);
        Assert.Equal("u-cajero", signIn.User.UserId);
        Assert.Equal(new LoopaSecurityGroup("sg-espiga", "SG_COMERCIO_900123456"), Assert.Single(signIn.User.SecurityGroups));
        Assert.Equal("Cajero / Vendedor POS", Assert.Single(signIn.User.AclRoles)); // la relación no trae el nombre: se lee ACLRoles/{id}
        Assert.All(crm.Http.Requests.Where(r => r.Uri.Contains("/Api/V8/", StringComparison.Ordinal)), r => Assert.Equal("Bearer svc-token", r.Authorization));
        Assert.Contains(crm.Http.Requests, r => r.Uri.EndsWith("/Api/V8/module/Users/u-cajero/relationships/SecurityGroups", StringComparison.Ordinal));
        Assert.Contains(crm.Http.Requests, r => r.Uri.EndsWith("/Api/V8/module/Users/u-cajero/relationships/aclroles", StringComparison.Ordinal));
        Assert.DoesNotContain(FakeCrm.UserToken("u-cajero"), signIn.BackendCredential, StringComparison.Ordinal); // credencial cifrada
    }

    [Fact]
    public async Task Rejected_password_returns_null()
    {
        Assert.Null(await Gateway(new FakeCrm()).SignInAsync("cajero@espiga", "incorrecta", default));
    }

    [Fact]
    public async Task Access_token_without_subject_is_a_contract_violation()
    {
        var crm = new FakeCrm { UserTokenOverride = "token-opaco" };
        await Assert.ThrowsAsync<SuiteCrmContractException>(() => Gateway(crm).SignInAsync("cajero@espiga", FakeCrm.Password, default));
    }

    [Fact]
    public async Task Commerce_is_found_by_security_group_id_or_by_its_name()
    {
        var crm = new FakeCrm();
        var commerces = await Gateway(crm).FindCommercesAsync(
            [new LoopaSecurityGroup("sg-espiga", "SG_COMERCIO_900123456"), new LoopaSecurityGroup("sg-nombre", "SG_COMERCIO_800111222"),
             new LoopaSecurityGroup("sg-soporte", "Soporte Loopa")], default);

        Assert.Equal(new[] { ("acc-espiga", "sg-espiga"), ("acc-nombre", "sg-nombre") }, commerces.Select(c => (c.Id, c.SecurityGroupId)));
        Assert.Equal("Activo", commerces[0].Status);
    }

    [Fact]
    public async Task A_security_group_shared_by_two_commerces_is_ignored() =>
        Assert.Empty(await Gateway(new FakeCrm()).FindCommercesAsync([new LoopaSecurityGroup("sg-compartido", "SG_COMPARTIDO")], default));

    [Theory]
    [InlineData("eyJhbGciOiJSUzI1NiJ9.eyJzdWIiOiJ1LTEiLCJzY29wZXMiOltdfQ.firma", "u-1")]
    [InlineData("token-opaco", null)]
    [InlineData("a.!!!.c", null)]
    [InlineData("eyJhbGciOiJSUzI1NiJ9.eyJzY29wZXMiOltdfQ.firma", null)]
    public void Subject_is_read_from_the_suitecrm_jwt(string token, string? expected) => Assert.Equal(expected, SuiteCrmTokenClient.ReadSubject(token));

    [Fact]
    public async Task Password_and_refresh_grants_follow_the_contract_and_are_never_retried()
    {
        var crm = new FakeCrm();
        var tokens = crm.TokenClient();
        var issued = await tokens.PasswordAsync("cajero@espiga", FakeCrm.Password, default);
        await tokens.RefreshAsync(issued.RefreshToken!, default);

        var grants = crm.Http.Requests.Where(r => r.Uri.EndsWith("/Api/access_token", StringComparison.Ordinal)).ToList();
        Assert.Equal($$$"""{"grant_type":"password","client_id":"pos-test","client_secret":"user-secret","username":"cajero@espiga","password":"{{{FakeCrm.Password}}}"}""", grants[0].Body);
        Assert.Equal("""{"grant_type":"refresh_token","client_id":"pos-test","client_secret":"user-secret","refresh_token":"refresh-1"}""", grants[1].Body);
        Assert.All(grants, g => Assert.False(g.Retryable));
    }

    private static SuiteCrmIdentityGateway Gateway(FakeCrm crm) =>
        new(crm.TokenClient(), crm.Factory(), new FakeProtector(), NullLogger<SuiteCrmIdentityGateway>.Instance);
}

public class UserSessionTokenSourceTests
{
    [Fact]
    public async Task A_fresh_token_is_used_without_calling_suitecrm()
    {
        var crm = new FakeCrm();
        var (source, _, _) = await Source(crm, renewIn: TimeSpan.FromMinutes(30));
        Assert.Equal("access-0", await source.GetAccessTokenAsync(default));
        Assert.Empty(crm.Http.Requests);
    }

    [Fact]
    public async Task An_expiring_token_is_refreshed_with_rotation_and_stored()
    {
        var crm = new FakeCrm();
        var (source, sessions, id) = await Source(crm, renewIn: TimeSpan.Zero);

        Assert.Equal("access-1", await source.GetAccessTokenAsync(default));
        var stored = (await sessions.GetCredentialAsync(id, default))!;
        Assert.Equal(2, stored.Version);
        var token = await SuiteCrmUserCredential.UnprotectAsync(new FakeProtector(), stored.Value, default);
        Assert.Equal(("access-1", "refresh-1"), (token.AccessToken, token.RefreshToken));
        Assert.Equal("access-1", await source.GetAccessTokenAsync(default)); // ya no vuelve a renovar
        Assert.Single(crm.Http.Requests);
    }

    [Fact]
    public async Task Concurrent_requests_of_a_session_refresh_only_once()
    {
        var crm = new FakeCrm { Delay = TimeSpan.FromMilliseconds(50) };
        var (source, _, _) = await Source(crm, renewIn: TimeSpan.Zero);
        var tokens = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => source.GetAccessTokenAsync(default).AsTask()));
        Assert.All(tokens, t => Assert.Equal("access-1", t));
        Assert.Single(crm.Http.Requests);
    }

    [Fact]
    public async Task A_rejected_refresh_token_ends_the_session()
    {
        var crm = new FakeCrm { RejectRefresh = true };
        var (source, sessions, id) = await Source(crm, renewIn: TimeSpan.Zero);
        var ex = await Assert.ThrowsAsync<AppException>(async () => await source.GetAccessTokenAsync(default));
        Assert.Equal((ErrorKind.Unauthorized, "session_expired"), (ex.Kind, ex.Code));
        Assert.Null(await sessions.GetActiveAsync(id, default));
    }

    [Fact]
    public async Task A_refresh_won_by_another_instance_is_adopted()
    {
        var crm = new FakeCrm { RejectRefresh = true };
        var (source, sessions, id) = await Source(crm, renewIn: TimeSpan.Zero);
        crm.OnRefresh = () => sessions.TryUpdateCredentialAsync(id, 1, Protect("access-otra-instancia", "refresh-x", TimeSpan.FromMinutes(30)), default).GetAwaiter().GetResult();

        Assert.Equal("access-otra-instancia", await source.GetAccessTokenAsync(default));
        Assert.NotNull(await sessions.GetActiveAsync(id, default));
    }

    [Fact]
    public async Task A_revoked_session_cannot_obtain_tokens()
    {
        var (source, sessions, id) = await Source(new FakeCrm(), renewIn: TimeSpan.FromMinutes(30));
        await sessions.RevokeAsync(id, default);
        var ex = await Assert.ThrowsAsync<AppException>(async () => await source.GetAccessTokenAsync(default));
        Assert.Equal("session_expired", ex.Code);
    }

    private static async Task<(UserSessionTokenSource Source, InMemoryLoopaSessions Sessions, Guid Id)> Source(FakeCrm crm, TimeSpan renewIn)
    {
        var sessions = new InMemoryLoopaSessions();
        var session = new LoopaSession(Guid.NewGuid(), "u-cajero", "acc-espiga", "sg-espiga", "cajero", ["ventas:read"], DateTime.UtcNow.AddHours(1));
        await sessions.CreateAsync(session, Protect("access-0", "refresh-0", renewIn), default);
        return (new UserSessionTokenSource(session.Id, sessions, crm.TokenClient(), new FakeProtector(), TimeProvider.System), sessions, session.Id);
    }

    private static string Protect(string access, string refresh, TimeSpan renewIn) =>
        SuiteCrmUserCredential.ProtectAsync(new FakeProtector(), new SuiteCrmToken(access, DateTimeOffset.UtcNow + renewIn, refresh), default).AsTask().GetAwaiter().GetResult();
}

public class LoopaConfigurationTests
{
    private static Dictionary<string, string?> ValidProduction() => new()
    {
        ["Platform:Environment"] = "Production",
        ["Bank:Adapter"] = "Real",
        ["Bank:Real:BaseUrl"] = "https://api.banco.com",
        ["Backend:Adapter"] = "Http",
        ["Backend:Http:BaseUrl"] = "https://backend.empresa.com",
        ["Secrets:Provider"] = "Vault",
        ["Persistence:Provider"] = "SqlServer",
        ["Security:RequireHttps"] = "true",
        ["Auth:Mode"] = "Loopa",
        ["Auth:Loopa:Issuer"] = "https://api.loopa.co",
        ["Auth:Loopa:SigningKeySecretName"] = "auth/loopa-signing-key",
        ["Loopa:Adapter"] = "SuiteCrm",
        ["Loopa:SuiteCrm:BaseUrl"] = "https://crm.loopa.co",
        ["Loopa:OfflineBundle:SigningKeySecretName"] = "loopa/offline-bundle-signing-key",
    };

    [Fact]
    public void Production_accepts_the_loopa_issuer_backed_by_suitecrm() =>
        Assert.Empty(EnvironmentGuard.Validate(new ConfigurationBuilder().AddInMemoryCollection(ValidProduction()).Build()));

    [Theory]
    [InlineData("Auth:Loopa:SigningKeySecretName", "")]  // clave efímera
    [InlineData("Loopa:OfflineBundle:SigningKeySecretName", "")]  // las apps no podrían verificar el paquete
    [InlineData("Loopa:Payments:Adapter", "Mock")]  // QR de cobro simulado
    [InlineData("Loopa:Invoicing:Adapter", "Mock")]  // facturas DIAN simuladas
    [InlineData("Auth:Loopa:Issuer", "http://api.loopa.co")]
    [InlineData("Loopa:Adapter", "None")]
    public void Production_rejects_an_incomplete_loopa_issuer(string key, string value)
    {
        var cfg = ValidProduction();
        cfg[key] = value;
        Assert.NotEmpty(EnvironmentGuard.Validate(new ConfigurationBuilder().AddInMemoryCollection(cfg).Build()));
    }

    [Fact]
    public void Default_profiles_only_use_known_scopes() =>
        LoopaAuthConfiguration.EnsureValid(new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(AppContext.BaseDirectory, "appsettings.json"))
            .AddInMemoryCollection([new("Loopa:Adapter", "SuiteCrm")]).Build());

    [Theory]
    [InlineData("Loopa:Access:Roles:0:Scopes:0", "payments:write")]
    [InlineData("Loopa:Access:Roles:1:Key", "super_admin")]
    [InlineData("Loopa:Access:Roles:0:Key", "Super Admin")]
    [InlineData("Loopa:Adapter", "None")]
    public void Invalid_profiles_stop_the_startup(string key, string value)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Loopa:Adapter"] = "SuiteCrm",
            ["Loopa:Access:Roles:0:Key"] = "super_admin",
            ["Loopa:Access:Roles:0:AclRoleName"] = "SuperAdmin Loopa",
            ["Loopa:Access:Roles:0:Scopes:0"] = "ventas:read",
            ["Loopa:Access:Roles:1:Key"] = "cajero",
            ["Loopa:Access:Roles:1:AclRoleName"] = "Cajero / Vendedor POS",
            [key] = value,
        }).Build();
        Assert.Throws<InvalidOperationException>(() => LoopaAuthConfiguration.EnsureValid(config));
    }
}

/// <summary>
/// SuiteCRM simulado para identidad: grants OAuth2, relaciones nativas Users → SecurityGroups / ACLRoles y Accounts
/// filtrados por security_group_id_c.
/// </summary>
internal sealed class FakeCrm
{
    public const string Password = "Clave-Correcta-1";

    public FakeCrm() => Http = new SuiteCrmHttpFake(Route, null);

    public SuiteCrmHttpFake Http { get; }
    public TimeSpan? Delay { get; init; }
    public bool RejectRefresh { get; init; }
    public string? UserTokenOverride { get; init; }
    /// <summary>porcentaje_iva_c del producto "prod-iva" (el otro producto no trae el atributo).</summary>
    public string ProductTax { get; init; } = "19.00";
    public Action? OnRefresh { get; set; }
    private int _refreshes;

    public static string UserToken(string userId) =>
        "eyJhbGciOiJSUzI1NiJ9." + Infrastructure.Crypto.Base64Url.Encode(Encoding.UTF8.GetBytes($$"""{"sub":"{{userId}}"}""")) + ".firma";

    public SuiteCrmTokenClient TokenClient() =>
        new(new SingleHandlerFactory(new DelayedHandler(Http, Delay)), new StaticMonitor<LoopaOptions>(Options()), Secrets(), TimeProvider.System);

    public SuiteCrmClientFactory Factory()
    {
        var options = Options();
        var tokens = TokenClient();
        return new SuiteCrmClientFactory(new SingleHandlerFactory(Http), new SuiteCrmCatalog(options.SuiteCrm), new StaticMonitor<LoopaOptions>(options),
            new ServiceAccountTokenSource(tokens, TimeProvider.System), tokens, new FakeProtector(), TimeProvider.System, NullLogger<SuiteCrmClient>.Instance);
    }

    private static LoopaOptions Options()
    {
        var options = SuiteCrmClientTests.Options();
        options.SuiteCrm.UserClient.ClientId = "pos-test";
        return options;
    }

    private static DictionarySecrets Secrets() =>
        new(new() { ["suitecrm/service-client-secret"] = "s3cr3t", ["suitecrm/user-client-secret"] = "user-secret" });

    private HttpResponseMessage Route(SuiteCrmCapturedRequest r)
    {
        var path = new Uri(r.Uri).AbsolutePath;
        if (path == "/Api/access_token") return Token(JsonDocument.Parse(r.Body!).RootElement);
        return path switch
        {
            "/Api/V8/module/Users/u-cajero/relationships/SecurityGroups" =>
                Data("""[{"type":"SecurityGroups","id":"sg-espiga","attributes":{"name":"SG_COMERCIO_900123456"}}]"""),
            "/Api/V8/module/Users/u-cajero/relationships/aclroles" => Data("""[{"type":"ACLRoles","id":"r-cajero"}]"""),
            "/Api/V8/module/ACLRoles/r-cajero" => Data("""{"type":"ACLRoles","id":"r-cajero","attributes":{"name":"Cajero / Vendedor POS"}}"""),
            "/Api/V8/module/Accounts" => Accounts(HttpUtility.ParseQueryString(new Uri(r.Uri).Query)["filter[security_group_id_c][value]"]),
            "/Api/V8/module/AOS_Products" => Data($$$"""
                [{"type":"AOS_Products","id":"prod-iva","attributes":{"name":"Café","price":"17500","activo_c":"1","account_id_c":"acc-espiga","porcentaje_iva_c":"{{{ProductTax}}}"}},
                 {"type":"AOS_Products","id":"prod-sin-iva","attributes":{"name":"Pan","price":"3000","activo_c":"1","account_id_c":"acc-espiga"}}]
                """),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        };
    }

    private HttpResponseMessage Token(JsonElement body)
    {
        var grant = body.GetProperty("grant_type").GetString();
        if (grant == "client_credentials") return TokenResponse("svc-token", null);
        if (grant == "password")
            return body.GetProperty("password").GetString() == Password
                ? TokenResponse(UserTokenOverride ?? UserToken("u-cajero"), "refresh-1")
                : SuiteCrmClientTests.Json(HttpStatusCode.Unauthorized, """{"error":"invalid_grant"}""", "application/json");
        OnRefresh?.Invoke();
        if (RejectRefresh) return SuiteCrmClientTests.Json(HttpStatusCode.BadRequest, """{"error":"invalid_request"}""", "application/json");
        var n = Interlocked.Increment(ref _refreshes);
        return TokenResponse($"access-{n}", $"refresh-{n}");
    }

    private static HttpResponseMessage Accounts(string? securityGroup)
    {
        static string Account(string id, string sg) =>
            $$$"""{"type":"Accounts","id":"{{{id}}}","attributes":{"name":"Comercio {{{id}}}","security_group_id_c":"{{{sg}}}","estado_comercio_c":"Activo"}}""";
        return securityGroup switch
        {
            "sg-espiga" => Data($"[{Account("acc-espiga", "sg-espiga")}]"),
            "SG_COMERCIO_800111222" => Data($"[{Account("acc-nombre", "SG_COMERCIO_800111222")}]"),
            "sg-compartido" => Data($"[{Account("acc-a", "sg-compartido")},{Account("acc-b", "sg-compartido")}]"),
            _ => Data("[]"),
        };
    }

    private static HttpResponseMessage Data(string data) => SuiteCrmClientTests.Json(HttpStatusCode.OK, $$"""{"data":{{data}}}""");

    private static HttpResponseMessage TokenResponse(string access, string? refresh) => SuiteCrmClientTests.Json(HttpStatusCode.OK,
        JsonSerializer.Serialize(new Dictionary<string, object?> { ["token_type"] = "Bearer", ["expires_in"] = 3600, ["access_token"] = access, ["refresh_token"] = refresh }),
        "application/json");

    private sealed class DelayedHandler(HttpMessageHandler inner, TimeSpan? delay) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (delay is { } d) await Task.Delay(d, cancellationToken);
            return await base.SendAsync(request, cancellationToken);
        }
    }
}

/// <summary>Cifrado reversible de prueba (no es criptografía): basta para verificar que nada se guarda en claro.</summary>
internal sealed class FakeProtector : IFieldProtector
{
    public ValueTask<string> ProtectAsync(string plaintext, string purpose, CancellationToken ct) =>
        ValueTask.FromResult($"{purpose}:{Convert.ToBase64String(Encoding.UTF8.GetBytes(plaintext))}");

    public ValueTask<string> UnprotectAsync(string ciphertext, string purpose, CancellationToken ct) =>
        ValueTask.FromResult(Encoding.UTF8.GetString(Convert.FromBase64String(ciphertext[(purpose.Length + 1)..])));

    public ValueTask<string> FingerprintAsync(string value, string purpose, CancellationToken ct) => ValueTask.FromResult(value);
}

internal sealed class InMemoryLoopaSessions : ILoopaSessionStore
{
    private readonly Dictionary<Guid, (LoopaSession Session, string Credential, long Version, bool Revoked)> _sessions = [];

    public IReadOnlyCollection<Guid> All
    {
        get
        {
            lock (_sessions) return [.. _sessions.Keys];
        }
    }

    public Task CreateAsync(LoopaSession session, string backendCredential, CancellationToken ct)
    {
        lock (_sessions) _sessions[session.Id] = (session, backendCredential, 1, false);
        return Task.CompletedTask;
    }

    public Task<LoopaSession?> GetActiveAsync(Guid sessionId, CancellationToken ct)
    {
        lock (_sessions) return Task.FromResult(_sessions.TryGetValue(sessionId, out var s) && !s.Revoked ? s.Session : null);
    }

    public Task RevokeAsync(Guid sessionId, CancellationToken ct)
    {
        lock (_sessions)
            if (_sessions.TryGetValue(sessionId, out var s)) _sessions[sessionId] = s with { Credential = "", Revoked = true };
        return Task.CompletedTask;
    }

    public Task<LoopaBackendCredential?> GetCredentialAsync(Guid sessionId, CancellationToken ct)
    {
        lock (_sessions)
            return Task.FromResult(_sessions.TryGetValue(sessionId, out var s) && !s.Revoked ? new LoopaBackendCredential(s.Credential, s.Version) : null);
    }

    public Task<bool> TryUpdateCredentialAsync(Guid sessionId, long expectedVersion, string newCredential, CancellationToken ct)
    {
        lock (_sessions)
        {
            if (!_sessions.TryGetValue(sessionId, out var s) || s.Revoked || s.Version != expectedVersion) return Task.FromResult(false);
            _sessions[sessionId] = s with { Credential = newCredential, Version = expectedVersion + 1 };
            return Task.FromResult(true);
        }
    }
}
