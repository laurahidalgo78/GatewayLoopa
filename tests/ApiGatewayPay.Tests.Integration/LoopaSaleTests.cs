using System.Net;
using System.Text;
using System.Text.Json;
using ApiGatewayPay.Infrastructure.Openpay;

namespace ApiGatewayPay.Tests.Integration;

public class LoopaSaleTests(LoopaApiFactory factory) : IClassFixture<LoopaApiFactory>
{
    private const string Url = "/api/v1/ventas";

    [Fact]
    public async Task A_cash_sale_is_born_paid_with_its_items_income_and_inventory()
    {
        var key = HttpExtensions.NewKey();
        var response = await (await Cashier()).PostJsonAsync(Url, new
        {
            tipoPago = "efectivo",
            items = new[] { new { productoId = "prod-cafe", cantidad = 2 } },
            propinaMinor = 350_000,
            efectivoRecibidoMinor = 5_000_000,
        }, key);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var body = await response.JsonAsync();
        Assert.Equal(("pagado", "efectivo", 485_000L), (body.GetProperty("estado").GetString(), body.GetProperty("tipoPago").GetString(), body.GetProperty("cambioMinor").GetInt64()));
        var totales = body.GetProperty("totales");
        Assert.Equal((3_500_000L, 665_000L, 350_000L, 4_515_000L), (totales.GetProperty("subtotalMinor").GetInt64(),
            totales.GetProperty("impuestosMinor").GetInt64(), totales.GetProperty("propinaMinor").GetInt64(), totales.GetProperty("totalMinor").GetInt64()));
        Assert.StartsWith("VTA-", body.GetProperty("codigo").GetString());

        var id = body.GetProperty("id").GetString()!;
        var sale = factory.SuiteCrm.Record("LP_LP_Ventas", id)!["attributes"]!;
        Assert.Equal((LoopaApiFactory.AccountId, "Pagado", "Efectivo", key, "Online"),
            ((string)sale["account_id_c"]!, (string)sale["estado_pago_c"]!, (string)sale["tipo_pago_c"]!, (string)sale["uuid_offline_c"]!, (string)sale["origen_registro_c"]!));
        Assert.Equal(45_150m, (decimal)sale["valor_total_c"]!);

        var item = Assert.Single(factory.SuiteCrm.Records("LP_LP_VentaItems"), i => (string?)i["attributes"]!["venta_id_c"] == id)["attributes"]!;
        Assert.Equal(("prod-cafe", 2m, 17_500m, 19m, 35_000m), ((string)item["product_id_c"]!, (decimal)item["cantidad_c"]!,
            (decimal)item["precio_unitario_c"]!, (decimal)item["porcentaje_iva_c"]!, (decimal)item["subtotal_item_c"]!));

        var income = Assert.Single(factory.SuiteCrm.Records("LP_LP_Pagos"), p => (string?)p["attributes"]!["venta_id_c"] == id)["attributes"]!;
        Assert.Equal(("Ingreso", "Efectivo", 45_150m, "Confirmado", LoopaApiFactory.AccountId), ((string)income["tipo_registro_c"]!,
            (string)income["medio_pago_c"]!, (decimal)income["monto_bruto_c"]!, (string)income["estado_conciliacion_c"]!, (string)income["account_id_c"]!));

        var links = factory.SuiteCrm.Calls.Where(c => c.Path.Contains("/relationships/", StringComparison.Ordinal) && c.Method == "POST").Select(c => c.Path).ToList();
        Assert.Contains(links, p => p.EndsWith("/relationships/accounts_lp_lp_ventas_1", StringComparison.Ordinal));
        Assert.Contains(links, p => p.EndsWith("/relationships/lp_lp_ventas_lp_lp_ventaitems", StringComparison.Ordinal));
        Assert.Contains(links, p => p.EndsWith("/relationships/lp_lp_ventas_lp_lp_pagos", StringComparison.Ordinal));

        Assert.Equal(43, (int)factory.SuiteCrm.Record("AOS_Products", "prod-cafe")!["attributes"]!["stock_actual_c"]!); // 45 - 2
        Assert.All(factory.SuiteCrm.Calls.Where(c => c.Method is "POST" or "PATCH"), c => Assert.Equal(FakeSuiteCrm.UserToken("u-cajero"), c.Token));
    }

    [Fact]
    public async Task A_retry_with_the_same_key_returns_the_same_sale_without_registering_it_again()
    {
        var key = HttpExtensions.NewKey();
        var client = await Cashier();
        var first = await (await client.PostJsonAsync(Url, new { tipoPago = "nequi", montoMinor = 120_000 }, key)).JsonAsync();
        var writes = factory.SuiteCrm.Calls.Count(c => c.Method == "POST");

        var retry = await client.PostJsonAsync(Url, new { tipoPago = "nequi", montoMinor = 120_000 }, key);
        Assert.Equal("true", retry.Headers.GetValues("Idempotent-Replayed").Single());
        Assert.Equal(first.GetProperty("id").GetString(), (await retry.JsonAsync()).GetProperty("id").GetString());
        Assert.Equal(writes, factory.SuiteCrm.Calls.Count(c => c.Method == "POST"));

        var reused = await client.PostJsonAsync(Url, new { tipoPago = "nequi", montoMinor = 999_000 }, key);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, reused.StatusCode);
        Assert.Equal("idempotency_key_reused", await reused.CodeAsync());
    }

    [Fact]
    public async Task A_qr_sale_is_pending_with_a_valid_emvco_code_and_can_be_polled()
    {
        var client = await Cashier();
        var response = await client.PostJsonAsync(Url, new { tipoPago = "qr_breb", montoMinor = 2_000_000 }, HttpExtensions.NewKey());
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var body = await response.JsonAsync();
        Assert.Equal("pendiente", body.GetProperty("estado").GetString());
        var payload = body.GetProperty("qr").GetProperty("payload").GetString()!;
        Assert.StartsWith("000201010212", payload);
        Assert.Equal(EmvQr.Crc16Ccitt(Encoding.ASCII.GetBytes(payload[..^4])).ToString("X4"), payload[^4..]);

        var id = body.GetProperty("id").GetString()!;
        var sale = factory.SuiteCrm.Record("LP_LP_Ventas", id)!["attributes"]!;
        Assert.Equal(("Pendiente", "QR_BreB_Openpay", payload), ((string)sale["estado_pago_c"]!, (string)sale["tipo_pago_c"]!, (string)sale["qr_breb_payload_c"]!));
        Assert.DoesNotContain(factory.SuiteCrm.Records("LP_LP_Pagos"), p => (string?)p["attributes"]!["venta_id_c"] == id); // el ingreso llega con el pago

        var state = await (await client.GetAsync($"{Url}/{id}/estado")).JsonAsync();
        Assert.Equal(("pendiente", payload), (state.GetProperty("estado").GetString(), state.GetProperty("qr").GetProperty("payload").GetString()));
    }

    [Fact]
    public async Task A_failure_midway_voids_the_sale_and_frees_the_key()
    {
        var key = HttpExtensions.NewKey();
        var client = await Cashier();
        factory.SuiteCrm.FailCreatesOf("LP_LP_Pagos", true);
        try
        {
            var failed = await client.PostJsonAsync(Url, new { tipoPago = "efectivo", montoMinor = 80_000 }, key);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, failed.StatusCode);
            Assert.Equal("sale_not_registered", await failed.CodeAsync());
        }
        finally
        {
            factory.SuiteCrm.FailCreatesOf("LP_LP_Pagos", false);
        }

        // La venta a medias queda anulada (no borrada) y sin clave.
        var voided = Assert.Single(factory.SuiteCrm.Records("LP_LP_Ventas"), s => (string?)s["attributes"]!["estado_pago_c"] == "Anulado");
        Assert.Null(voided["attributes"]!["uuid_offline_c"]);

        var retry = await client.PostJsonAsync(Url, new { tipoPago = "efectivo", montoMinor = 80_000 }, key);
        Assert.Equal(HttpStatusCode.Created, retry.StatusCode);
        Assert.NotEqual((string)voided["id"]!, (await retry.JsonAsync()).GetProperty("id").GetString());
    }

    [Theory]
    [InlineData("""{"tipoPago":"efectivo","montoMinor":10000,"descuentoMinor":100}""", 422, "discounts_disabled")]
    [InlineData("""{"tipoPago":"efectivo","items":[{"productoId":"prod-ajeno","cantidad":1}]}""", 422, "product_unavailable")]
    [InlineData("""{"tipoPago":"qr_breb","montoMinor":1300000000}""", 422, "breb_limit_exceeded")]
    [InlineData("""{"tipoPago":"efectivo","montoMinor":10000,"efectivoRecibidoMinor":5000}""", 400, "insufficient_cash")]
    [InlineData("""{"tipoPago":"efectivo","montoMinor":10000,"items":[{"productoId":"prod-cafe","cantidad":1}]}""", 400, "validation_failed")]
    [InlineData("""{"tipoPago":"nequi","montoMinor":10000,"efectivoRecibidoMinor":20000}""", 400, "validation_failed")]
    [InlineData("""{"tipoPago":"nequi","montoMinor":10000,"comprobanteUrl":"http://inseguro.example/x.png"}""", 400, "validation_failed")]
    [InlineData("""{"tipoPago":"tarjeta","montoMinor":10000}""", 400, "validation_failed")]
    [InlineData("""{"tipoPago":"efectivo","items":[{"productoId":"prod-cafe","cantidad":0.0001}]}""", 400, "validation_failed")]
    public async Task Sale_rules_are_enforced_before_registering_anything(string json, int status, string code)
    {
        var writes = factory.SuiteCrm.Calls.Count(c => c.Method is "POST" or "PATCH");
        var response = await PostRaw(await Cashier(), json, HttpExtensions.NewKey());
        Assert.Equal((HttpStatusCode)status, response.StatusCode);
        Assert.Equal(code, await response.CodeAsync());
        Assert.Equal(writes, factory.SuiteCrm.Calls.Count(c => c.Method is "POST" or "PATCH"));
    }

    [Fact]
    public async Task The_idempotency_key_is_required()
    {
        var response = await (await Cashier()).PostJsonAsync(Url, new { tipoPago = "efectivo", montoMinor = 10_000 });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("invalid_idempotency_key", await response.CodeAsync());
    }

    [Fact]
    public async Task The_state_of_a_sale_of_another_commerce_is_not_found()
    {
        var response = await (await Cashier()).GetAsync($"{Url}/venta-ajena/estado");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("sale_not_found", await response.CodeAsync());
    }

    private Task<HttpClient> Cashier() => factory.AsAsync("cajero@espiga");

    private static Task<HttpResponseMessage> PostRaw(HttpClient client, string json, string key) => client.PostRawAsync(Url, json, key);
}
