using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using ApiGatewayPay.Infrastructure.Crypto;

namespace ApiGatewayPay.Tests.Integration;

public class LoopaPaymentTests(LoopaApiFactory factory) : IClassFixture<LoopaApiFactory>
{
    private const string WebhookUrl = "/api/v1/webhooks/openpay";

    [Fact]
    public async Task A_qr_sale_is_paid_when_its_webhook_arrives_and_the_gateway_confirms_it()
    {
        var (saleId, chargeId) = await CreateQrSaleAsync(2_000_000);

        var response = await SendWebhookAsync("charge.succeeded", chargeId);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        await WaitUntilPaidAsync(saleId);

        var income = Assert.Single(Incomes(saleId))["attributes"]!;
        Assert.Equal(("Ingreso", "Openpay_BreB", chargeId, "Confirmado"),
            ((string)income["tipo_registro_c"]!, (string)income["medio_pago_c"]!, (string)income["referencia_externa_c"]!, (string)income["estado_conciliacion_c"]!));
        Assert.Equal((20_000m, 0m, 20_000m), ((decimal)income["monto_bruto_c"]!, (decimal)income["comision_pasarela_c"]!, (decimal)income["monto_neto_c"]!));

        // Sin usuario: la confirmación escribe con la cuenta de servicio, en nombre del comercio de la venta.
        Assert.Contains(factory.SuiteCrm.Calls, c => c.Method == "PATCH" && c.Token == FakeSuiteCrm.ServiceToken && c.Body!.Contains("Pagado", StringComparison.Ordinal));
        Assert.Equal(LoopaApiFactory.AccountId, (string)income["account_id_c"]!);
    }

    [Fact]
    public async Task A_repeated_notification_is_not_applied_twice_and_a_replayed_nonce_is_rejected()
    {
        var (saleId, chargeId) = await CreateQrSaleAsync(1_000_000);
        var nonce = HmacSignature.NewNonce();
        Assert.Equal(HttpStatusCode.Accepted, (await SendWebhookAsync("charge.succeeded", chargeId, nonce)).StatusCode);
        await WaitUntilPaidAsync(saleId);

        var resent = await SendWebhookAsync("charge.succeeded", chargeId); // reenvío legítimo: mismo evento, otro nonce
        Assert.Equal(HttpStatusCode.OK, resent.StatusCode);
        Assert.Equal("duplicate", (await resent.JsonAsync()).GetProperty("status").GetString());

        var replayed = await SendWebhookAsync("charge.succeeded", chargeId, nonce);
        Assert.Equal(HttpStatusCode.Unauthorized, replayed.StatusCode);
        Assert.Equal("webhook_rejected", await replayed.CodeAsync());

        await Task.Delay(500);
        Assert.Single(Incomes(saleId));
    }

    [Theory]
    [InlineData("firma-incorrecta")]
    [InlineData("sin-firma")]
    public async Task Unsigned_or_forged_notifications_are_rejected(string variant)
    {
        var response = await SendWebhookAsync("charge.succeeded", "tr_falso", secret: variant == "firma-incorrecta" ? "otro-secreto" : null, sign: variant != "sin-firma");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("webhook_rejected", await response.CodeAsync());
        Assert.False(factory.WithDb(db => db.WebhookInbox.Any(w => w.EventId == "charge.succeeded:tr_falso")));
    }

    [Fact]
    public async Task A_notification_without_a_sale_is_recorded_but_changes_nothing()
    {
        Assert.Equal(HttpStatusCode.Accepted, (await SendWebhookAsync("charge.succeeded", "tr_sin_venta")).StatusCode);
        var result = await WaitForInboxResultAsync("charge.succeeded:tr_sin_venta");
        Assert.Equal("no_matching_sale", result);
    }

    [Fact]
    public async Task Movements_are_listed_only_for_the_commerce_and_only_for_treasury_profiles()
    {
        var sale = await (await Cashier()).PostJsonAsync("/api/v1/ventas", new { tipoPago = "efectivo", montoMinor = 55_000 }, HttpExtensions.NewKey());
        var saleId = (await sale.JsonAsync()).GetProperty("id").GetString();

        var list = await (await (await Admin()).GetAsync("/api/v1/pagos?tipo=ingreso")).JsonAsync();
        var items = list.GetProperty("items").EnumerateArray().ToList();
        Assert.Contains(items, i => i.GetProperty("ventaId").GetString() == saleId && i.GetProperty("montoBrutoMinor").GetInt64() == 55_000);
        Assert.DoesNotContain(items, i => i.GetProperty("id").GetString() == "pago-ajeno"); // devuelto por SuiteCRM, descartado por el gateway
        Assert.All(items, i => Assert.Equal("ingreso", i.GetProperty("tipo").GetString()));

        Assert.Equal(HttpStatusCode.Forbidden, (await (await Cashier()).GetAsync("/api/v1/pagos")).StatusCode);
    }

    [Fact]
    public async Task An_expense_is_registered_once_per_idempotency_key()
    {
        var key = HttpExtensions.NewKey();
        var admin = await Admin();
        var body = new { tipo = "egreso", medioPago = "efectivo", montoMinor = 1_500_000, concepto = "Compra de harina" };

        var created = await admin.PostJsonAsync("/api/v1/pagos", body, key);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var id = (await created.JsonAsync()).GetProperty("id").GetString()!;
        var expense = factory.SuiteCrm.Record("LP_LP_Pagos", id)!["attributes"]!;
        Assert.Equal(("Egreso", "Efectivo", 15_000m, "Confirmado", LoopaApiFactory.AccountId, "Compra de harina"),
            ((string)expense["tipo_registro_c"]!, (string)expense["medio_pago_c"]!, (decimal)expense["monto_bruto_c"]!,
             (string)expense["estado_conciliacion_c"]!, (string)expense["account_id_c"]!, (string)expense["observaciones_c"]!));

        var retry = await admin.PostJsonAsync("/api/v1/pagos", body, key);
        Assert.Equal("true", retry.Headers.GetValues("Idempotent-Replayed").Single());
        Assert.Equal(id, (await retry.JsonAsync()).GetProperty("id").GetString());
    }

    [Fact]
    public async Task A_gateway_transfer_is_recorded_as_dispersed_with_its_fee()
    {
        var response = await (await Admin()).PostJsonAsync("/api/v1/pagos",
            new { tipo = "transferencia_pasarela", medioPago = "qr_breb", montoMinor = 4_130_000, comisionMinor = 110_000, concepto = "Liquidación Openpay" },
            HttpExtensions.NewKey());
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var body = await response.JsonAsync();
        Assert.Equal(("transferencia_pasarela", "dispersado", 4_020_000L), (body.GetProperty("tipo").GetString(),
            body.GetProperty("estadoConciliacion").GetString(), body.GetProperty("montoNetoMinor").GetInt64()));
    }

    [Theory]
    [InlineData("cajero@espiga", """{"tipo":"egreso","medioPago":"efectivo","montoMinor":1000,"concepto":"Insumos"}""", 403, "insufficient_scope")]
    [InlineData("admin@espiga", """{"tipo":"ingreso","medioPago":"efectivo","montoMinor":1000,"concepto":"Ingreso inventado"}""", 400, "validation_failed")]
    [InlineData("admin@espiga", """{"tipo":"egreso","medioPago":"efectivo","montoMinor":1000,"comisionMinor":10,"concepto":"Insumos"}""", 400, "invalid_fee")]
    [InlineData("admin@espiga", """{"tipo":"egreso","medioPago":"efectivo","montoMinor":1000,"concepto":"Insumos","fecha":"2099-01-01T00:00:00Z"}""", 400, "future_date")]
    public async Task Treasury_rules_are_enforced(string user, string json, int status, string code)
    {
        var response = await (await factory.AsAsync(user)).PostRawAsync("/api/v1/pagos", json, HttpExtensions.NewKey());
        Assert.Equal((HttpStatusCode)status, response.StatusCode);
        Assert.Equal(code, await response.CodeAsync());
    }

    private Task<HttpClient> Cashier() => factory.AsAsync("cajero@espiga");

    private Task<HttpClient> Admin() => factory.AsAsync("admin@espiga");

    private async Task<(string SaleId, string ChargeId)> CreateQrSaleAsync(long amountMinor)
    {
        var response = await (await Cashier()).PostJsonAsync("/api/v1/ventas", new { tipoPago = "qr_breb", montoMinor = amountMinor }, HttpExtensions.NewKey());
        var saleId = (await response.JsonAsync()).GetProperty("id").GetString()!;
        return (saleId, (string)factory.SuiteCrm.Record("LP_LP_Ventas", saleId)!["attributes"]!["openpay_charge_id_c"]!);
    }

    private List<JsonObject> Incomes(string saleId) =>
        [.. factory.SuiteCrm.Records("LP_LP_Pagos").Where(p => (string?)p["attributes"]!["venta_id_c"] == saleId)];

    /// <summary>El pago se aplica en segundo plano (cola): se consulta el estado como lo haría la app (polling).</summary>
    private async Task WaitUntilPaidAsync(string saleId)
    {
        var client = await Cashier();
        for (var i = 0; i < 100; i++)
        {
            var state = await (await client.GetAsync($"/api/v1/ventas/{saleId}/estado")).JsonAsync();
            if (state.GetProperty("estado").GetString() == "pagado") return;
            await Task.Delay(100);
        }
        Assert.Fail("La venta no quedó pagada.");
    }

    private async Task<string?> WaitForInboxResultAsync(string eventId)
    {
        for (var i = 0; i < 100; i++)
        {
            var result = factory.WithDb(db => db.WebhookInbox.Where(w => w.EventId == eventId).Select(w => w.Result).FirstOrDefault());
            if (result is not null) return result;
            await Task.Delay(100);
        }
        return null;
    }

    private Task<HttpResponseMessage> SendWebhookAsync(string type, string transactionId, string? nonce = null, string? secret = null, bool sign = true)
    {
        var body = Encoding.UTF8.GetBytes($$$"""{"type":"{{{type}}}","event_date":"2026-12-01T15:00:00-05:00","transaction":{"id":"{{{transactionId}}}","status":"completed"}}""");
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        nonce ??= HmacSignature.NewNonce();
        var request = new HttpRequestMessage(HttpMethod.Post, WebhookUrl) { Content = new ByteArrayContent(body) };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        request.Headers.Add("X-Loopa-Timestamp", timestamp.ToString(CultureInfo.InvariantCulture));
        request.Headers.Add("X-Loopa-Nonce", nonce);
        if (sign)
        {
            var key = Encoding.UTF8.GetBytes(secret ?? factory.Secret("openpay/webhook-secret"));
            request.Headers.Add("X-Loopa-Signature", "v1=" + HmacSignature.Compute(key, timestamp, nonce, body));
        }
        return factory.Anonymous().SendAsync(request);
    }
}
