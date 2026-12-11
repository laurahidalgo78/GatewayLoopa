using System.Net;
using System.Text;
using System.Text.Json;
using ApiGatewayPay.Core;
using ApiGatewayPay.Core.Common;
using ApiGatewayPay.Infrastructure;
using ApiGatewayPay.Infrastructure.Http;
using ApiGatewayPay.Infrastructure.SuiteCrm;
using ApiGatewayPay.Infrastructure.SuiteCrm.Auth;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace ApiGatewayPay.Tests.Unit;

public class SuiteCrmCatalogTests
{
    [Fact]
    public void Defaults_follow_the_contract_names()
    {
        var catalog = new SuiteCrmCatalog(new SuiteCrmOptions());
        Assert.Equal("LP_LP_Ventas", catalog.Module(LoopaModule.Ventas));
        Assert.Equal("AOS_Products", catalog.Module(LoopaModule.Productos));
        Assert.Equal(new SuiteCrmRelationshipInfo(LoopaModule.Comercios, LoopaModule.Ventas, "accounts_lp_lp_ventas_1"),
            catalog.Relationship(LoopaRelationship.ComercioVentas));
        Assert.Equal("lp_lp_ventas_lp_lp_pagos", catalog.Relationship(LoopaRelationship.VentaPagos).Name);
    }

    [Fact]
    public void Every_module_and_relationship_has_a_name()
    {
        var catalog = new SuiteCrmCatalog(new SuiteCrmOptions());
        Assert.All(Enum.GetValues<LoopaModule>(), m => Assert.NotEmpty(catalog.Module(m)));
        Assert.All(Enum.GetValues<LoopaRelationship>(), r => Assert.NotEmpty(catalog.Relationship(r).Name));
    }

    [Fact]
    public void Names_can_be_overridden_by_configuration()
    {
        var catalog = new SuiteCrmCatalog(new SuiteCrmOptions
        {
            Modules = { ["Ventas"] = "LP_Ventas" },
            Relationships = { ["VentaPagos"] = "lp_ventas_lp_pagos" },
        });
        Assert.Equal("LP_Ventas", catalog.Module(LoopaModule.Ventas));
        Assert.Equal(new SuiteCrmRelationshipInfo(LoopaModule.Ventas, LoopaModule.Pagos, "lp_ventas_lp_pagos"),
            catalog.Relationship(LoopaRelationship.VentaPagos));
    }

    [Theory]
    [InlineData("Ventas", "LP_LP_Ventas/../Users")]
    [InlineData("Ventas", "LP_LP_Ventas?x=1")]
    [InlineData("Venta", "LP_LP_Ventas")]
    public void Invalid_or_unknown_module_names_fail_at_startup(string key, string name) =>
        Assert.Throws<InvalidOperationException>(() => new SuiteCrmCatalog(new SuiteCrmOptions { Modules = { [key] = name } }));
}

public class SuiteCrmValuesTests
{
    [Fact]
    public void Writes_values_like_the_contract()
    {
        var body = JsonApi.WriteResource("LP_LP_Ventas", null, new Dictionary<string, object?>
        {
            ["subtotal_c"] = 35000.00m,
            ["facturada_electronicamente_c"] = false,
            ["fecha_venta_c"] = new DateTime(2026, 11, 27, 20, 30, 0, DateTimeKind.Utc),
            ["fe_vigencia_hasta_c"] = new DateOnly(2027, 12, 31),
            ["tipo_pago_c"] = "QR_BreB_Openpay",
            ["contact_id_c"] = null,
        });
        Assert.Equal(
            """{"data":{"type":"LP_LP_Ventas","attributes":{"subtotal_c":35000.00,"facturada_electronicamente_c":0,"fecha_venta_c":"2026-11-27 20:30:00","fe_vigencia_hasta_c":"2027-12-31","tipo_pago_c":"QR_BreB_Openpay","contact_id_c":null}}}""",
            Encoding.UTF8.GetString(body));
    }

    [Fact]
    public void Rejects_ambiguous_types_local_dates_and_reserved_fields()
    {
        Assert.Throws<ArgumentException>(() => SuiteCrmValues.ToWire(1.5d)); // montos solo como decimal
        Assert.Throws<ArgumentException>(() => SuiteCrmValues.ToWire(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Unspecified)));
        Assert.Throws<ArgumentException>(() => JsonApi.WriteResource("Accounts", null, new Dictionary<string, object?> { ["id"] = "x" }));
    }

    [Fact]
    public void Reads_the_loose_formats_returned_by_suitecrm()
    {
        var record = Record("""{"a":"1","b":0,"c":"41300.000000","d":"2026-11-27 20:30:00","e":"2026-11-27T15:30:00-05:00","f":"2027-12-31","g":"","h":"45"}""");
        Assert.True(record.GetBool("a"));
        Assert.False(record.GetBool("b"));
        Assert.Equal(41300m, record.GetDecimal("c"));
        var utc = new DateTime(2026, 11, 27, 20, 30, 0, DateTimeKind.Utc);
        Assert.Equal((utc, DateTimeKind.Utc), (record.GetDateTime("d")!.Value, record.GetDateTime("d")!.Value.Kind));
        Assert.Equal((utc, DateTimeKind.Utc), (record.GetDateTime("e")!.Value, record.GetDateTime("e")!.Value.Kind));
        Assert.Equal(new DateOnly(2027, 12, 31), record.GetDate("f"));
        Assert.Null(record.GetDecimal("g"));
        Assert.Null(record.GetString("g"));
        Assert.Equal(45, record.GetInteger("h"));
        Assert.Null(record.GetString("no_existe"));
    }

    [Fact]
    public void Unreadable_values_are_contract_violations()
    {
        var record = Record("""{"a":"quizas","c":"mucho","d":"ayer"}""");
        Assert.Throws<SuiteCrmContractException>(() => record.GetBool("a"));
        Assert.Throws<SuiteCrmContractException>(() => record.GetDecimal("c"));
        Assert.Throws<SuiteCrmContractException>(() => record.GetDateTime("d"));
    }

    private static SuiteCrmRecord Record(string attributes)
    {
        using var document = JsonDocument.Parse($$$"""{"data":{"type":"Accounts","id":"{{{SuiteCrmClientTests.AccountId}}}","attributes":{{{attributes}}}}}""");
        return JsonApi.ReadResource(document.RootElement, "Accounts");
    }
}

public class SuiteCrmQueryTests
{
    [Fact]
    public void Contract_style_matches_the_loopav1_filter_and_paging_syntax()
    {
        var qs = new SuiteCrmQuery().Where("name", SuiteCrmOperator.Like, "%Espiga%").Page(1, 10).ToQueryString(SuiteCrmFilterStyle.OperatorValue, 100);
        Assert.Equal("filter[name][operator]=like&filter[name][value]=%25Espiga%25&page[number]=1&page[size]=10", qs);
    }

    [Fact]
    public void Documented_style_combines_filters_with_and()
    {
        var qs = new SuiteCrmQuery()
            .Where("slug_url_c", SuiteCrmOperator.Eq, "panaderia-la-espiga")
            .Where("publicado_c", SuiteCrmOperator.Eq, true)
            .ToQueryString(SuiteCrmFilterStyle.OperatorKey, 100);
        Assert.Equal("filter[operator]=and&filter[slug_url_c][eq]=panaderia-la-espiga&filter[publicado_c][eq]=1&page[number]=1&page[size]=20", qs);
    }

    [Fact]
    public void Page_size_is_capped() =>
        Assert.EndsWith("page[number]=2&page[size]=100", new SuiteCrmQuery().Page(2, 5000).ToQueryString(SuiteCrmFilterStyle.OperatorValue, 100));

    [Fact]
    public void Values_are_escaped() =>
        Assert.Contains("filter[name][value]=a%26page%5Bsize%5D%3D9999",
            new SuiteCrmQuery().Where("name", SuiteCrmOperator.Eq, "a&page[size]=9999").ToQueryString(SuiteCrmFilterStyle.OperatorValue, 100));

    [Theory]
    [InlineData("name]&filter[deleted")]
    [InlineData("Name")]
    [InlineData("id")]
    public void Field_names_cannot_inject_parameters(string field) =>
        Assert.Throws<ArgumentException>(() => new SuiteCrmQuery().Where(field, SuiteCrmOperator.Eq, "x"));
}

public class SuiteCrmClientTests
{
    public const string AccountId = "0f6c2c7e-1d2b-4c3a-9e8f-1234567890ab";
    private const string VentaId = "7d1e5f00-aaaa-4bbb-8ccc-000000000001";

    [Fact]
    public async Task Create_posts_a_jsonapi_document_with_the_bearer_token()
    {
        var http = new SuiteCrmHttpFake(_ => Resource(HttpStatusCode.Created, "LP_LP_Ventas", VentaId, """{"estado_pago_c":"Pendiente"}"""));
        var record = await Client(http).CreateAsync(LoopaModule.Ventas,
            new Dictionary<string, object?> { ["estado_pago_c"] = "Pendiente", ["propina_c"] = 3500.00m }, default);

        var request = Assert.Single(http.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://crm.loopa.test/Api/V8/module", request.Uri);
        Assert.Equal("Bearer token-1", request.Authorization);
        Assert.Equal(JsonApi.MediaType, request.ContentType);
        Assert.Equal("""{"data":{"type":"LP_LP_Ventas","attributes":{"estado_pago_c":"Pendiente","propina_c":3500.00}}}""", request.Body);
        Assert.False(request.Retryable); // crear no es idempotente
        Assert.Equal((VentaId, "Pendiente"), (record.Id, record.GetString("estado_pago_c")));
    }

    [Fact]
    public async Task Get_returns_null_when_missing_and_reads_are_retryable()
    {
        var http = new SuiteCrmHttpFake(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        Assert.Null(await Client(http).GetAsync(LoopaModule.Comercios, AccountId, default));
        Assert.Equal($"https://crm.loopa.test/Api/V8/module/Accounts/{AccountId}", http.Requests[0].Uri);
        Assert.True(http.Requests[0].Retryable);
    }

    [Fact]
    public async Task Update_patches_with_type_and_id()
    {
        var http = new SuiteCrmHttpFake(_ => Resource(HttpStatusCode.OK, "LP_LP_Ventas", VentaId, """{"estado_pago_c":"Pagado"}"""));
        await Client(http).UpdateAsync(LoopaModule.Ventas, VentaId, new Dictionary<string, object?> { ["estado_pago_c"] = "Pagado" }, default);
        Assert.Equal(HttpMethod.Patch, http.Requests[0].Method);
        Assert.Equal($$$$"""{"data":{"type":"LP_LP_Ventas","id":"{{{{VentaId}}}}","attributes":{"estado_pago_c":"Pagado"}}}""", http.Requests[0].Body);
        Assert.False(http.Requests[0].Retryable);
    }

    [Fact]
    public async Task A_record_that_does_not_exist_or_was_deleted_is_not_found_even_with_a_400()
    {
        // SuiteCRM V8 responde 400 (no 404) a un registro inexistente o eliminado.
        HttpResponseMessage NotFound(SuiteCrmCapturedRequest _) => Json(HttpStatusCode.BadRequest,
            $$$"""{"errors":{"status":400,"title":null,"detail":"The LP_LP_Ventas with id {{{VentaId}}} is not found"}}""");
        Assert.Null(await Client(new SuiteCrmHttpFake(NotFound)).GetAsync(LoopaModule.Ventas, VentaId, default));
        Assert.False(await Client(new SuiteCrmHttpFake(NotFound)).DeleteAsync(LoopaModule.Ventas, VentaId, default));
        Assert.Empty(await Client(new SuiteCrmHttpFake(NotFound)).ListRelatedInverseAsync(LoopaRelationship.ComercioVentas, VentaId, default));
    }

    [Fact]
    public async Task Any_other_400_is_still_a_rejection()
    {
        var http = new SuiteCrmHttpFake(_ => Json(HttpStatusCode.BadRequest,
            """{"errors":{"status":400,"title":"Bad Request","detail":"Property venta_id_c in LP_LP_VentaItems module is invalid"}}"""));
        var ex = await Assert.ThrowsAsync<AppException>(() => Client(http).GetAsync(LoopaModule.Ventas, VentaId, default));
        Assert.Equal("backend_rejected", ex.Code);
    }

    [Fact]
    public async Task Delete_is_idempotent()
    {
        var http = new SuiteCrmHttpFake(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        Assert.False(await Client(http).DeleteAsync(LoopaModule.Ventas, VentaId, default));
        Assert.Equal(HttpMethod.Delete, http.Requests[0].Method);
    }

    [Fact]
    public async Task Link_uses_the_relationship_endpoint_of_the_contract()
    {
        var http = new SuiteCrmHttpFake(_ => Json(HttpStatusCode.OK, """{"meta":{"message":"ok"}}"""));
        await Client(http).LinkAsync(LoopaRelationship.ComercioVentas, AccountId, VentaId, default);
        Assert.Equal($"https://crm.loopa.test/Api/V8/module/Accounts/{AccountId}/relationships/accounts_lp_lp_ventas_1", http.Requests[0].Uri);
        Assert.Equal($$$"""{"data":{"type":"LP_LP_Ventas","id":"{{{VentaId}}}"}}""", http.Requests[0].Body);
    }

    [Fact]
    public async Task The_commerce_of_a_sale_is_read_from_the_sale_side_of_the_relationship()
    {
        var http = new SuiteCrmHttpFake(_ => Json(HttpStatusCode.OK, $$$"""{"data":[{"type":"Account","id":"{{{AccountId}}}"}]}"""));
        var owners = await Client(http).ListRelatedInverseAsync(LoopaRelationship.ComercioVentas, VentaId, default);
        Assert.Equal($"https://crm.loopa.test/Api/V8/module/LP_LP_Ventas/{VentaId}/relationships/accounts_lp_lp_ventas_1", http.Requests[0].Uri);
        Assert.Equal(AccountId, Assert.Single(owners).Id);
    }

    [Theory]
    [InlineData("""{"data":[]}""", 0)]
    [InlineData("""{"data":null}""", 0)]
    [InlineData("""{"data":{"type":"Account","id":"acc-1"}}""", 1)]
    public void A_relationship_with_one_or_no_record_is_read(string json, int count)
    {
        using var document = JsonDocument.Parse(json);
        Assert.Equal(count, JsonApi.ReadRelated(document.RootElement, "Accounts").Count);
    }

    [Fact]
    public async Task List_discards_records_that_do_not_match_an_equality_filter()
    {
        var http = new SuiteCrmHttpFake(_ => Json(HttpStatusCode.OK, """
            {"meta":{"total-pages":3},"data":[
              {"type":"LP_LP_PerfilEmpresa","id":"p1","attributes":{"slug_url_c":"panaderia-la-espiga"}},
              {"type":"LP_LP_PerfilEmpresa","id":"p2","attributes":{"slug_url_c":"otro-comercio"}},
              {"type":"LP_LP_PerfilEmpresa","id":"p3","attributes":{}}]}
            """));
        var page = await Client(http).ListAsync(LoopaModule.PerfilEmpresa,
            new SuiteCrmQuery().Where("slug_url_c", SuiteCrmOperator.Eq, "panaderia-la-espiga"), default);

        Assert.Equal("p1", Assert.Single(page.Items).Id);
        Assert.Equal((3, true), (page.TotalPages, page.HasNext));
        Assert.Contains("filter[slug_url_c][eq]=panaderia-la-espiga", http.Requests[0].Uri); // sintaxis que acepta SuiteCRM V8 (por defecto)
    }

    [Fact]
    public async Task Unauthorized_renews_the_token_once_and_repeats_the_request()
    {
        var http = new SuiteCrmHttpFake(r => r.Authorization == "Bearer token-1"
            ? new HttpResponseMessage(HttpStatusCode.Unauthorized)
            : Resource(HttpStatusCode.OK, "Accounts", AccountId, "{}"));
        var tokens = new SuiteCrmTokensFake();
        Assert.NotNull(await Client(http, tokens).GetAsync(LoopaModule.Comercios, AccountId, default));
        Assert.Equal(new[] { "Bearer token-1", "Bearer token-2" }, http.Requests.Select(r => r.Authorization));
        Assert.Equal("token-1", tokens.Rejected);
    }

    [Fact]
    public async Task A_second_unauthorized_means_rejected_credentials()
    {
        var http = new SuiteCrmHttpFake(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized));
        await Assert.ThrowsAsync<SuiteCrmCredentialsRejectedException>(() => Client(http).GetAsync(LoopaModule.Comercios, AccountId, default));
        Assert.Equal(2, http.Requests.Count);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, ErrorKind.Forbidden)]
    [InlineData(HttpStatusCode.NotFound, ErrorKind.NotFound)]
    [InlineData(HttpStatusCode.BadRequest, ErrorKind.BusinessRule)]
    [InlineData(HttpStatusCode.UnprocessableEntity, ErrorKind.BusinessRule)]
    public async Task Backend_rejections_become_stable_errors_without_backend_details(HttpStatusCode status, ErrorKind kind)
    {
        var http = new SuiteCrmHttpFake(_ => Json(status, """{"errors":{"status":400,"title":"Bad Request","detail":"SQL error near accounts"}}"""));
        var ex = await Assert.ThrowsAsync<AppException>(() =>
            Client(http).CreateAsync(LoopaModule.Casos, new Dictionary<string, object?> { ["name"] = "Duda" }, default));
        Assert.Equal(kind, ex.Kind);
        Assert.DoesNotContain("SQL", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task Server_errors_mean_backend_unavailable(HttpStatusCode status) =>
        await Assert.ThrowsAsync<BackendUnavailableException>(() =>
            Client(new SuiteCrmHttpFake(_ => Json(status, "{}"))).GetAsync(LoopaModule.Comercios, AccountId, default));

    [Fact]
    public async Task Transport_failures_mean_backend_unavailable() =>
        await Assert.ThrowsAsync<BackendUnavailableException>(() =>
            Client(new SuiteCrmHttpFake(_ => throw new HttpRequestException("reset"))).GetAsync(LoopaModule.Comercios, AccountId, default));

    [Theory]
    [InlineData("""{"data":{"type":"Users","id":"x1","attributes":{}}}""")]          // tipo distinto al pedido
    [InlineData("""{"data":{"type":"Accounts","id":"../x","attributes":{}}}""")]     // id inseguro
    [InlineData("""{"data":{"type":"Accounts","id":"otro-id","attributes":{}}}""")]  // otro registro
    [InlineData("""{"data":{"type":"Accounts","id":"x1","attributes":"texto"}}""")]
    [InlineData("""{"errors":[]}""")]
    [InlineData("""no es json""")]
    public async Task Responses_that_break_the_contract_are_rejected(string body) =>
        await Assert.ThrowsAsync<SuiteCrmContractException>(() =>
            Client(new SuiteCrmHttpFake(_ => Json(HttpStatusCode.OK, body))).GetAsync(LoopaModule.Comercios, AccountId, default));

    [Fact]
    public async Task Html_responses_are_rejected() =>
        await Assert.ThrowsAsync<SuiteCrmContractException>(() =>
            Client(new SuiteCrmHttpFake(_ => Json(HttpStatusCode.OK, "<html></html>", "text/html"))).GetAsync(LoopaModule.Comercios, AccountId, default));

    [Theory]
    [InlineData("../Users/1")]
    [InlineData("abc?x=1")]
    [InlineData("")]
    public async Task Unsafe_ids_never_reach_the_network(string id)
    {
        var http = new SuiteCrmHttpFake(_ => new HttpResponseMessage(HttpStatusCode.OK));
        var ex = await Assert.ThrowsAsync<AppException>(() => Client(http).GetAsync(LoopaModule.Comercios, id, default));
        Assert.Equal(ErrorKind.Validation, ex.Kind);
        Assert.Empty(http.Requests);
    }

    public static LoopaOptions Options() => new()
    {
        SuiteCrm = new SuiteCrmOptions { BaseUrl = "https://crm.loopa.test", ServiceClient = { ClientId = "gateway-test" } },
    };

    public static HttpResponseMessage Json(HttpStatusCode status, string body, string mediaType = JsonApi.MediaType) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, mediaType) };

    private static HttpResponseMessage Resource(HttpStatusCode status, string type, string id, string attributes) =>
        Json(status, $$$"""{"data":{"type":"{{{type}}}","id":"{{{id}}}","attributes":{{{attributes}}}}}""");

    private static SuiteCrmClient Client(SuiteCrmHttpFake http, SuiteCrmTokensFake? tokens = null)
    {
        var options = Options();
        return new SuiteCrmClient(new SingleHandlerFactory(http), new SuiteCrmCatalog(options.SuiteCrm), new StaticMonitor<LoopaOptions>(options),
            tokens ?? new SuiteCrmTokensFake(), NullLogger<SuiteCrmClient>.Instance);
    }
}

public class SuiteCrmTokenTests
{
    [Fact]
    public async Task Client_credentials_are_sent_as_json_like_the_contract()
    {
        var http = new SuiteCrmHttpFake(_ => TokenResponse("abc", 3600));
        var token = await TokenClient(http).ClientCredentialsAsync(default);

        var request = Assert.Single(http.Requests);
        Assert.Equal("https://crm.loopa.test/Api/access_token", request.Uri);
        Assert.Equal(JsonApi.MediaType, request.ContentType);
        Assert.Equal("""{"grant_type":"client_credentials","client_id":"gateway-test","client_secret":"s3cr3t"}""", request.Body);
        Assert.Null(request.Authorization);
        Assert.True(request.Retryable);
        Assert.Equal("abc", token.AccessToken);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.Unauthorized)]
    public async Task Invalid_client_credentials_are_reported(HttpStatusCode status) =>
        await Assert.ThrowsAsync<SuiteCrmCredentialsRejectedException>(() =>
            TokenClient(new SuiteCrmHttpFake(_ => SuiteCrmClientTests.Json(status, """{"error":"invalid_client"}""", "application/json"))).ClientCredentialsAsync(default));

    [Fact]
    public async Task Token_endpoint_outage_means_backend_unavailable() =>
        await Assert.ThrowsAsync<BackendUnavailableException>(() =>
            TokenClient(new SuiteCrmHttpFake(_ => SuiteCrmClientTests.Json(HttpStatusCode.BadGateway, "{}"))).ClientCredentialsAsync(default));

    [Theory]
    [InlineData("""{"token_type":"Bearer","expires_in":3600}""")]
    [InlineData("""{"token_type":"MAC","expires_in":3600,"access_token":"x"}""")]
    [InlineData("""no es json""")]
    public async Task Malformed_token_responses_are_rejected(string body) =>
        await Assert.ThrowsAsync<SuiteCrmContractException>(() =>
            TokenClient(new SuiteCrmHttpFake(_ => SuiteCrmClientTests.Json(HttpStatusCode.OK, body, "application/json"))).ClientCredentialsAsync(default));

    [Fact]
    public async Task Service_token_is_cached_and_renewed_before_it_expires()
    {
        var time = new FakeTime(DateTimeOffset.Parse("2026-11-30T12:00:00Z", System.Globalization.CultureInfo.InvariantCulture));
        var issued = 0;
        var http = new SuiteCrmHttpFake(_ => TokenResponse($"t{Interlocked.Increment(ref issued)}", 3600));
        var source = new ServiceAccountTokenSource(TokenClient(http, time), time);

        Assert.Equal("t1", await source.GetAccessTokenAsync(default));
        time.Advance(TimeSpan.FromMinutes(58));
        Assert.Equal("t1", await source.GetAccessTokenAsync(default));
        time.Advance(TimeSpan.FromMinutes(1)); // a 60 s de expirar se renueva
        Assert.Equal("t2", await source.GetAccessTokenAsync(default));
    }

    [Fact]
    public async Task Concurrent_callers_trigger_a_single_token_request()
    {
        var issued = 0;
        var http = new SuiteCrmHttpFake(_ => TokenResponse($"t{Interlocked.Increment(ref issued)}", 3600), TimeSpan.FromMilliseconds(50));
        var source = new ServiceAccountTokenSource(TokenClient(http), TimeProvider.System);

        var tokens = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => source.GetAccessTokenAsync(default).AsTask()));
        Assert.All(tokens, t => Assert.Equal("t1", t));
        Assert.Single(http.Requests);
    }

    [Fact]
    public async Task Renew_replaces_only_the_rejected_token()
    {
        var issued = 0;
        var http = new SuiteCrmHttpFake(_ => TokenResponse($"t{Interlocked.Increment(ref issued)}", 3600));
        var source = new ServiceAccountTokenSource(TokenClient(http), TimeProvider.System);

        Assert.Equal("t1", await source.GetAccessTokenAsync(default));
        Assert.Equal("t2", await source.RenewAsync("t1", default));
        Assert.Equal("t2", await source.RenewAsync("t1", default)); // un segundo 401 rezagado no pide otro token
        Assert.Equal(2, http.Requests.Count);
    }

    private static HttpResponseMessage TokenResponse(string token, int expiresIn) =>
        SuiteCrmClientTests.Json(HttpStatusCode.OK, $$"""{"token_type":"Bearer","expires_in":{{expiresIn}},"access_token":"{{token}}"}""", "application/json");

    private static SuiteCrmTokenClient TokenClient(SuiteCrmHttpFake http, TimeProvider? time = null) =>
        new(new SingleHandlerFactory(http), new StaticMonitor<LoopaOptions>(SuiteCrmClientTests.Options()),
            new DictionarySecrets(new() { ["suitecrm/service-client-secret"] = "s3cr3t" }), time ?? TimeProvider.System);
}

public class JsonApiTypeTests
{
    [Theory]
    [InlineData("Accounts", "Accounts", true)]
    [InlineData("Account", "Accounts", true)]          // SuiteCRM V8 responde el nombre del objeto (singular)
    [InlineData("Case", "Cases", true)]
    [InlineData("Contact", "Contacts", true)]
    [InlineData("LP_LP_Ventas", "LP_LP_Ventas", true)]
    [InlineData("Contact", "Accounts", false)]         // otro módulo sigue siendo un error de contrato
    [InlineData("Accountss", "Accounts", false)]
    public void Record_type_accepts_the_module_name_or_its_singular_object_name(string actual, string module, bool expected) =>
        Assert.Equal(expected, JsonApi.IsExpectedType(actual, module));

    [Fact]
    public void A_singular_type_is_read_as_the_requested_module()
    {
        using var document = JsonDocument.Parse("""{"data":{"type":"Account","id":"acc-1","attributes":{"name":"La Espiga"}}}""");
        var record = JsonApi.ReadResource(document.RootElement, "Accounts");
        Assert.Equal(("Accounts", "acc-1", "La Espiga"), (record.Type, record.Id, record.GetString("name")));
    }

    [Theory]
    [InlineData("""{"errors":{"status":400,"title":"Bad Request","detail":"Filter field account_id_c in AOS_Products module is not found"}}""",
        "Bad Request: Filter field account_id_c in AOS_Products module is not found")] // forma de SuiteCRM V8
    [InlineData("""{"errors":[{"title":"Access Denied"}]}""", "Access Denied")]
    [InlineData("""{"meta":{}}""", null)]
    public void The_log_keeps_the_reason_suitecrm_gives_for_a_rejection(string json, string? expected)
    {
        using var document = JsonDocument.Parse(json);
        Assert.Equal(expected, JsonApi.TryReadError(document.RootElement));
    }
}

public class SuiteCrmWiringTests
{
    private static readonly Dictionary<string, string?> Valid = new()
    {
        ["Loopa:SuiteCrm:BaseUrl"] = "https://crm.loopa.test",
        ["Loopa:SuiteCrm:ServiceClient:ClientId"] = "gateway-test",
        ["Loopa:SuiteCrm:UserClient:ClientId"] = "gateway-users-test",
    };

    [Fact]
    public void SuiteCrm_adapter_registers_the_client_and_a_readiness_check()
    {
        using var provider = Build(Valid);
        Assert.IsType<SuiteCrmClient>(provider.GetRequiredService<SuiteCrmClientFactory>().ForService());
        var checks = provider.GetRequiredService<IOptions<HealthCheckServiceOptions>>().Value.Registrations;
        Assert.Contains(checks, c => c.Name == "suitecrm" && c.Tags.Contains("ready"));
    }

    [Fact]
    public void The_gateway_does_not_start_without_suitecrm() => Assert.Throws<InvalidOperationException>(() => Build(new()));

    [Theory]
    [InlineData("Loopa:Payments:Adapter", "Otro")]
    [InlineData("Loopa:SuiteCrm:UserClient:ClientId", "")]
    [InlineData("Loopa:SuiteCrm:BaseUrl", "crm.loopa.test")]
    [InlineData("Loopa:SuiteCrm:BaseUrl", "https://usuario:clave@crm.loopa.test")]
    [InlineData("Loopa:SuiteCrm:ServiceClient:ClientId", "")]
    [InlineData("Loopa:SuiteCrm:Modules:Ventas", "LP/../x")]
    [InlineData("Loopa:SuiteCrm:Http:AllowedPrivateNetworks:0", "169.254.0.0/16")]
    public void Invalid_configuration_fails_at_startup(string key, string value)
    {
        var config = new Dictionary<string, string?>(Valid) { [key] = value };
        Assert.Throws<InvalidOperationException>(() => Build(config));
    }

    private static ServiceProvider Build(Dictionary<string, string?> values)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(values).AddInMemoryCollection([new("Workers:Enabled", "false")]).Build();
        var services = new ServiceCollection().AddLogging();
        services.AddSingleton<IConfiguration>(config);
        services.AddCore().AddInfrastructure(config);
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
    }
}

internal sealed record SuiteCrmCapturedRequest(HttpMethod Method, string Uri, string? Authorization, string? ContentType, string? Body, bool Retryable);

/// <summary>SuiteCRM simulado: registra cada petición (ya leída, porque el cliente la libera) y responde con la función dada.</summary>
internal sealed class SuiteCrmHttpFake(Func<SuiteCrmCapturedRequest, HttpResponseMessage> respond, TimeSpan? delay = null) : HttpMessageHandler
{
    private readonly List<SuiteCrmCapturedRequest> _requests = [];

    public IReadOnlyList<SuiteCrmCapturedRequest> Requests
    {
        get
        {
            lock (_requests) return [.. _requests];
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var captured = new SuiteCrmCapturedRequest(request.Method, request.RequestUri!.AbsoluteUri, request.Headers.Authorization?.ToString(),
            request.Content?.Headers.ContentType?.MediaType,
            request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken),
            HardenedHttpClientExtensions.IsRetryable(request));
        lock (_requests) _requests.Add(captured);
        if (delay is { } d) await Task.Delay(d, cancellationToken);
        return respond(captured);
    }
}

internal sealed class SingleHandlerFactory(HttpMessageHandler handler) : IHttpClientFactory
{
    public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
}

internal sealed class SuiteCrmTokensFake : ISuiteCrmTokenSource
{
    private int _version = 1;

    public string? Rejected { get; private set; }

    public ValueTask<string> GetAccessTokenAsync(CancellationToken ct) => ValueTask.FromResult($"token-{_version}");

    public ValueTask<string> RenewAsync(string rejectedToken, CancellationToken ct)
    {
        Rejected = rejectedToken;
        _version++;
        return ValueTask.FromResult($"token-{_version}");
    }
}
