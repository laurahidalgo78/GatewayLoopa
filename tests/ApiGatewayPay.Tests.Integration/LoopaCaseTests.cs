using System.Net;

namespace ApiGatewayPay.Tests.Integration;

public class LoopaCaseTests(LoopaApiFactory factory) : IClassFixture<LoopaApiFactory>
{
    private const string Url = "/api/v1/casos";

    [Fact]
    public async Task A_case_is_created_for_the_commerce_and_listed_without_foreign_cases()
    {
        var created = await (await Cashier()).PostJsonAsync(Url,
            new { asunto = "  Duda con dispersión de saldo Bre-B ", descripcion = "El abono de ayer no aparece.\nReferencia del extracto: 12345", prioridad = "alta" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var body = await created.JsonAsync();
        var id = body.GetProperty("id").GetString()!;
        Assert.Equal(("Duda con dispersión de saldo Bre-B", "nuevo", true, "alta"), (body.GetProperty("asunto").GetString(),
            body.GetProperty("estado").GetString(), body.GetProperty("abierto").GetBoolean(), body.GetProperty("prioridad").GetString()));
        Assert.Matches("^[0-9]+$", body.GetProperty("numero").GetString());

        var stored = factory.SuiteCrm.Record("Cases", id)!["attributes"]!;
        Assert.Equal((LoopaApiFactory.AccountId, "New", "P1"), ((string)stored["account_id"]!, (string)stored["status"]!, (string)stored["priority"]!));
        Assert.Contains(factory.SuiteCrm.Calls, c => c is { Method: "POST", Token: not "svc-token" } && c.Body!.Contains("\"Cases\"", StringComparison.Ordinal));

        var list = await (await (await Cashier()).GetAsync(Url + "?pagina=1&limite=20")).JsonAsync();
        var ids = list.GetProperty("items").EnumerateArray().Select(c => c.GetProperty("id").GetString()).ToList();
        Assert.Contains(id, ids);
        Assert.DoesNotContain("caso-ajeno", ids);
    }

    [Theory]
    [InlineData("""{"asunto":"<script>alert(1)</script>","descripcion":"texto"}""")]
    [InlineData("""{"asunto":"Asunto válido","descripcion":"<b>negrita</b>"}""")]
    [InlineData("""{"asunto":"Asunto válido","descripcion":"texto","prioridad":"urgente"}""")]
    [InlineData("""{"asunto":"Asunto válido"}""")]
    public async Task Invalid_cases_are_rejected_without_reaching_suitecrm(string json)
    {
        var before = factory.SuiteCrm.Records("Cases").Count;
        var response = await (await Cashier()).PostRawAsync(Url, json);
        Assert.Equal((HttpStatusCode.BadRequest, "validation_failed"), (response.StatusCode, await response.CodeAsync()));
        Assert.Equal(before, factory.SuiteCrm.Records("Cases").Count);
    }

    [Fact]
    public async Task Paging_is_validated_and_authentication_required()
    {
        var paging = await (await Cashier()).GetAsync(Url + "?limite=500");
        Assert.Equal((HttpStatusCode.BadRequest, "invalid_paging"), (paging.StatusCode, await paging.CodeAsync()));
        Assert.Equal(HttpStatusCode.Unauthorized, (await factory.CreateClient().GetAsync(Url)).StatusCode);
    }

    private Task<HttpClient> Cashier() => factory.AsAsync("cajero@espiga");
}
