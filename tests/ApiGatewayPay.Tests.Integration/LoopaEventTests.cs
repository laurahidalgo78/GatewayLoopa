using System.Net;

namespace ApiGatewayPay.Tests.Integration;

/// <summary>Canal en tiempo real (documento técnico §3.1 y §5.1 paso 7): GET /api/v1/eventos con Server-Sent Events.</summary>
public class LoopaEventTests(LoopaApiFactory factory) : IClassFixture<LoopaApiFactory>
{
    [Fact]
    public async Task The_app_hears_in_real_time_that_its_qr_sale_was_paid()
    {
        var cashier = await factory.AsAsync("cajero@espiga");
        using var events = await EventStream.OpenAsync(cashier);
        Assert.Equal((HttpStatusCode.OK, "text/event-stream"), (events.Status, events.ContentType));

        var sale = await cashier.PostJsonAsync("/api/v1/ventas", new { tipoPago = "qr_breb", montoMinor = 3_000_000 }, HttpExtensions.NewKey());
        var saleId = (await sale.JsonAsync()).GetProperty("id").GetString()!;
        var chargeId = (string)factory.SuiteCrm.Record("LP_LP_Ventas", saleId)!["attributes"]!["openpay_charge_id_c"]!;
        Assert.Equal(HttpStatusCode.Accepted, (await factory.SendWebhookAsync("/api/v1/webhooks/openpay", "openpay/webhook-secret", "charge.succeeded", chargeId)).StatusCode);

        var paid = (await events.NextAsync("venta.pagada"))!.Value; // la pantalla verde de "Pago Exitoso"
        Assert.Equal((saleId, "pagado", 3_000_000L), (paid.GetProperty("ventaId").GetString(), paid.GetProperty("estado").GetString(), paid.GetProperty("totalMinor").GetInt64()));
        Assert.Equal("venta.pagada", paid.GetProperty("tipo").GetString());
    }

    [Fact]
    public async Task Without_a_token_there_is_no_stream() =>
        Assert.Equal(HttpStatusCode.Unauthorized, (await factory.Anonymous().GetAsync("/api/v1/eventos")).StatusCode);

    [Fact]
    public async Task A_session_cannot_open_unlimited_streams()
    {
        var cashier = await factory.AsAsync("cajero@espiga");
        var open = new List<EventStream>();
        try
        {
            for (var i = 0; i < 3; i++) open.Add(await EventStream.OpenAsync(cashier));
            Assert.All(open, s => Assert.Equal(HttpStatusCode.OK, s.Status));

            var extra = await cashier.GetAsync("/api/v1/eventos");
            Assert.Equal(HttpStatusCode.TooManyRequests, extra.StatusCode);
            Assert.Equal("too_many_connections", await extra.CodeAsync());
        }
        finally
        {
            open.ForEach(s => s.Dispose());
        }
    }
}

/// <summary>Las conexiones no son eternas: terminan al vencer el token o la duración máxima, y la app reconecta.</summary>
public class LoopaEventLifetimeTests(LoopaEventLifetimeTests.ShortStreamsFactory factory) : IClassFixture<LoopaEventLifetimeTests.ShortStreamsFactory>
{
    [Fact]
    public async Task A_stream_ends_when_its_time_is_up()
    {
        using var events = await EventStream.OpenAsync(await factory.AsAsync("cajero@espiga"));
        Assert.Equal(HttpStatusCode.OK, events.Status);
        Assert.True(await events.ClosesWithinAsync(10));
    }

    public sealed class ShortStreamsFactory : LoopaApiFactory
    {
        protected override Dictionary<string, string?> Overrides => new() { ["Loopa:Events:MaxStreamSeconds"] = "1" };
    }
}
