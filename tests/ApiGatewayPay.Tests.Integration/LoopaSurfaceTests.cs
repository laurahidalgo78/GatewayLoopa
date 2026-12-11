using System.Net;

namespace ApiGatewayPay.Tests.Integration;

/// <summary>El gateway solo expone los endpoints del documento técnico (§6), más refresh/logout y los chequeos de salud.</summary>
public class LoopaSurfaceTests(LoopaApiFactory factory) : IClassFixture<LoopaApiFactory>
{
    [Theory]
    [InlineData("GET", "/v1/payments")]
    [InlineData("POST", "/v1/payments")]
    [InlineData("GET", "/v1/beneficiaries")]
    [InlineData("GET", "/v1/accounts")]
    [InlineData("POST", "/v1/webhooks/bank/mock")]
    [InlineData("GET", "/v1/admin/kill-switch")]
    [InlineData("GET", "/v1/admin/api-keys")]
    [InlineData("GET", "/v1/admin/ledger/verify")]
    [InlineData("POST", "/v1/auth/token")]
    public async Task Endpoints_outside_the_technical_document_do_not_exist(string method, string path)
    {
        // Con un usuario autenticado: si la ruta existiera respondería 403 (sin permiso) o 400, no 404.
        using var request = new HttpRequestMessage(new HttpMethod(method), path) { Content = method == "POST" ? new StringContent("{}") : null };
        Assert.Equal(HttpStatusCode.NotFound, (await (await factory.AsAsync("cajero@espiga")).SendAsync(request)).StatusCode);
    }

    [Fact]
    public async Task Health_checks_remain_available() =>
        Assert.Equal(HttpStatusCode.OK, (await factory.CreateClient().GetAsync("/health")).StatusCode);
}
