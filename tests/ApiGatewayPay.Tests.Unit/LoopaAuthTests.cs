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

    [Fact]
    public async Task Valid_credentials_and_a_commerce_the_user_can_see_open_a_session()
    {
        var sessions = new InMemoryLoopaSessions();
        var session = await Service(new FakeIdentity(Espiga), sessions).LoginAsync("cajero", "ok", "acc-espiga", TimeSpan.FromHours(8), default);

        Assert.NotNull(session);
        Assert.Equal(("u-1", "acc-espiga", "sg-espiga"), (session.UserId, session.CommerceId, session.SecurityGroupId));
        Assert.Equal("cred-u-1", (await sessions.GetCredentialAsync(session.Id, default))!.Value);
    }

    [Fact]
    public async Task Invalid_credentials_return_null_and_open_no_session()
    {
        var sessions = new InMemoryLoopaSessions();
        Assert.Null(await Service(new FakeIdentity(Espiga) { Rejects = true }, sessions).LoginAsync("cajero", "mala", "acc-espiga", TimeSpan.FromHours(8), default));
        Assert.Empty(sessions.All);
    }

    [Fact]
    public async Task A_commerce_the_backend_does_not_show_to_the_user_is_forbidden_and_opens_no_session()
    {
        var sessions = new InMemoryLoopaSessions();
        var ex = await Assert.ThrowsAsync<AppException>(() =>
            Service(new FakeIdentity(Espiga), sessions).LoginAsync("cajero", "ok", "acc-otra", TimeSpan.FromHours(8), default));
        Assert.Equal((ErrorKind.Forbidden, "commerce_not_allowed"), (ex.Kind, ex.Code));
        Assert.Empty(sessions.All);
    }

    [Fact]
    public async Task A_commerce_without_security_group_is_accepted()
    {
        var session = await Service(new FakeIdentity(Espiga with { SecurityGroupId = null })).LoginAsync("x", "ok", "acc-espiga", TimeSpan.FromHours(8), default);
        Assert.Equal(("acc-espiga", null), (session!.CommerceId, session.SecurityGroupId));
    }

    private static LoopaLoginService Service(FakeIdentity identity, InMemoryLoopaSessions? sessions = null) =>
        new(identity, sessions ?? new InMemoryLoopaSessions(), TimeProvider.System);

    /// <summary>El backend solo "muestra" al usuario el comercio indicado; cualquier otro id no existe para él.</summary>
    private sealed class FakeIdentity(LoopaCommerce visible) : ILoopaIdentityGateway
    {
        public bool Rejects { get; init; }

        public Task<LoopaSignIn?> SignInAsync(string username, string password, string commerceId, CancellationToken ct) =>
            Task.FromResult(Rejects ? null : new LoopaSignIn("u-1", visible.Id == commerceId ? visible : null, "cred-u-1"));
    }
}

public class SuiteCrmIdentityGatewayTests
{
    [Fact]
    public async Task Sign_in_validates_the_password_and_reads_the_commerce_with_the_user_token()
    {
        var crm = new FakeCrm();
        var signIn = await Gateway(crm).SignInAsync("cajero@espiga", FakeCrm.Password, "acc-espiga", default);

        Assert.NotNull(signIn);
        Assert.Equal("u-cajero", signIn.UserId);
        Assert.Equal(new LoopaCommerce("acc-espiga", "Comercio acc-espiga", "sg-espiga", "Activo"), signIn.Commerce);
        // Ni roles ni grupos: el comercio se pide con el token del usuario y SuiteCRM decide si se lo muestra.
        var api = Assert.Single(crm.Http.Requests, r => r.Uri.Contains("/Api/V8/", StringComparison.Ordinal));
        Assert.EndsWith("/Api/V8/module/Accounts/acc-espiga", api.Uri, StringComparison.Ordinal);
        Assert.Equal("Bearer " + FakeCrm.UserToken("u-cajero"), api.Authorization);
        Assert.DoesNotContain(FakeCrm.UserToken("u-cajero"), signIn.BackendCredential, StringComparison.Ordinal); // credencial cifrada
    }

    [Theory]
    [InlineData("acc-restringido")] // SuiteCRM responde 403
    [InlineData("acc-inexistente")] // SuiteCRM responde 404
    public async Task A_commerce_suitecrm_does_not_show_to_the_user_yields_no_commerce(string commerceId)
    {
        var signIn = await Gateway(new FakeCrm()).SignInAsync("cajero@espiga", FakeCrm.Password, commerceId, default);
        Assert.NotNull(signIn);
        Assert.Null(signIn.Commerce);
    }

    [Fact]
    public async Task Rejected_password_returns_null()
    {
        Assert.Null(await Gateway(new FakeCrm()).SignInAsync("cajero@espiga", "incorrecta", "acc-espiga", default));
    }

    [Fact]
    public async Task Access_token_without_subject_is_a_contract_violation()
    {
        var crm = new FakeCrm { UserTokenOverride = "token-opaco" };
        await Assert.ThrowsAsync<SuiteCrmContractException>(() => Gateway(crm).SignInAsync("cajero@espiga", FakeCrm.Password, "acc-espiga", default));
    }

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

    private static SuiteCrmIdentityGateway Gateway(FakeCrm crm) => new(crm.TokenClient(), crm.Factory(), new FakeProtector());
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
        var session = new LoopaSession(Guid.NewGuid(), "u-cajero", "acc-espiga", "sg-espiga", DateTime.UtcNow.AddHours(1));
        await sessions.CreateAsync(session, Protect("access-0", "refresh-0", renewIn), default);
        return (new UserSessionTokenSource(session.Id, sessions, crm.TokenClient(), new FakeProtector(), TimeProvider.System), sessions, session.Id);
    }

    private static string Protect(string access, string refresh, TimeSpan renewIn) =>
        SuiteCrmUserCredential.ProtectAsync(new FakeProtector(), new SuiteCrmToken(access, DateTimeOffset.UtcNow + renewIn, refresh), default).AsTask().GetAwaiter().GetResult();
}

/// <summary>
/// SuiteCRM simulado para identidad: grants OAuth2 y Accounts por id (acc-espiga visible, acc-restringido prohibido por
/// los permisos de SuiteCRM, cualquier otro inexistente).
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
    /// <summary>Este SuiteCRM simulado sí tiene el campo de impuesto; vacío simula la instancia actual de Loopa, que no lo tiene.</summary>
    public string ProductTaxField { get; init; } = "porcentaje_iva_c";
    public Action? OnRefresh { get; set; }
    private int _refreshes;

    public static string UserToken(string userId) =>
        "eyJhbGciOiJSUzI1NiJ9." + Infrastructure.Crypto.Base64Url.Encode(Encoding.UTF8.GetBytes($$"""{"sub":"{{userId}}"}""")) + ".firma";

    public SuiteCrmTokenClient TokenClient() =>
        new(new SingleHandlerFactory(new DelayedHandler(Http, Delay)), new StaticMonitor<LoopaOptions>(Options()), Secrets(), TimeProvider.System);

    public SuiteCrmClientFactory Factory()
    {
        var options = Options();
        options.SuiteCrm.ProductTaxField = ProductTaxField;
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
            "/Api/V8/module/Accounts/acc-espiga" => Data(
                """{"type":"Accounts","id":"acc-espiga","attributes":{"name":"Comercio acc-espiga","security_group_id_c":"sg-espiga","estado_comercio_c":"Activo"}}"""),
            "/Api/V8/module/Accounts/acc-restringido" => SuiteCrmClientTests.Json(HttpStatusCode.Forbidden, """{"errors":[{"status":403,"title":"Access Denied"}]}"""),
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
