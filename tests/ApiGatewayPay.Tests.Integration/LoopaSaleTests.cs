using System.Net;
using System.Net.Http.Json;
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
        Assert.Equal(("Pagado", "Efectivo", key, "Online"),
            ((string)sale["estado_pago_c"]!, (string)sale["tipo_pago_c"]!, (string)sale["uuid_offline_c"]!, (string)sale["origen_registro_c"]!));
        Assert.Equal(45_150m, (decimal)sale["valor_total_c"]!);
        // LP_Ventas y LP_Pagos no tienen account_id_c: el comercio de la venta es el de su vínculo.
        Assert.False(sale.AsObject().ContainsKey("account_id_c"));
        Assert.True(factory.SuiteCrm.IsLinked(FakeSuiteCrm.SalesRelationship, $"Accounts/{LoopaApiFactory.AccountId}", $"LP_LP_Ventas/{id}"));

        var item = Assert.Single(factory.SuiteCrm.Linked("lp_lp_ventas_lp_lp_ventaitems", $"LP_LP_Ventas/{id}"))["attributes"]!;
        Assert.False(item.AsObject().ContainsKey("venta_id_c")); // la instancia no lo tiene: el ítem se vincula a la venta
        Assert.Equal(("prod-cafe", 2m, 17_500m, 19m, 35_000m), ((string)item["product_id_c"]!, (decimal)item["cantidad_c"]!,
            (decimal)item["precio_unitario_c"]!, (decimal)item["porcentaje_iva_c"]!, (decimal)item["subtotal_item_c"]!));

        var income = Assert.Single(factory.SuiteCrm.Linked("lp_lp_ventas_lp_lp_pagos", $"LP_LP_Ventas/{id}"))["attributes"]!;
        Assert.Equal(("Ingreso", "Efectivo", 45_150m, "Confirmado"), ((string)income["tipo_registro_c"]!,
            (string)income["medio_pago_c"]!, (decimal)income["monto_bruto_c"]!, (string)income["estado_conciliacion_c"]!));
        Assert.False(income.AsObject().ContainsKey("account_id_c"));
        Assert.False(income.AsObject().ContainsKey("venta_id_c"));

        var links = factory.SuiteCrm.Calls.Where(c => c.Path.Contains("/relationships/", StringComparison.Ordinal) && c.Method == "POST").Select(c => c.Path).ToList();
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
        Assert.Empty(factory.SuiteCrm.Linked("lp_lp_ventas_lp_lp_pagos", $"LP_LP_Ventas/{id}")); // el ingreso llega con el pago

        var state = await (await client.GetAsync($"{Url}/{id}/estado")).JsonAsync();
        Assert.Equal(("pendiente", payload), (state.GetProperty("estado").GetString(), state.GetProperty("qr").GetProperty("payload").GetString()));
    }

    [Fact]
    public async Task A_failure_midway_voids_the_sale_and_frees_the_key()
    {
        var key = HttpExtensions.NewKey();
        var client = await Cashier();
        var before = factory.SuiteCrm.Records("LP_LP_Ventas").Select(s => (string)s["id"]!).ToHashSet();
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
        var voided = Assert.Single(factory.SuiteCrm.Records("LP_LP_Ventas"), s => !before.Contains((string)s["id"]!));
        Assert.Equal("Anulado", (string)voided["attributes"]!["estado_pago_c"]!);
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

    [Fact]
    public async Task Sales_of_the_commerce_are_listed_newest_first_with_filters_and_paging()
    {
        var client = await Cashier();
        var cash = await CreateAsync(client, new { tipoPago = "efectivo", montoMinor = 30_000 });
        var qr = await CreateAsync(client, new { tipoPago = "qr_breb", montoMinor = 40_000 });

        var all = await (await client.GetAsync(Url)).JsonAsync();
        var ids = all.GetProperty("items").EnumerateArray().Select(s => s.GetProperty("id").GetString()).ToList();
        Assert.Contains(cash, ids);
        Assert.Contains(qr, ids);
        Assert.DoesNotContain("venta-ajena", ids); // vinculada a otro comercio
        var fechas = all.GetProperty("items").EnumerateArray().Select(s => s.GetProperty("fecha").GetDateTime()).ToList();
        Assert.Equal(fechas.OrderByDescending(f => f), fechas);

        var pending = await (await client.GetAsync($"{Url}?estado=pendiente&tipoPago=qr_breb")).JsonAsync();
        Assert.All(pending.GetProperty("items").EnumerateArray(), s => Assert.Equal(("pendiente", "qr_breb"),
            (s.GetProperty("estado").GetString(), s.GetProperty("tipoPago").GetString())));
        Assert.Contains(qr, pending.GetProperty("items").EnumerateArray().Select(s => s.GetProperty("id").GetString()));

        var first = await (await client.GetAsync($"{Url}?limite=1")).JsonAsync();
        Assert.Equal((1, true), (first.GetProperty("items").GetArrayLength(), first.GetProperty("haySiguiente").GetBoolean()));

        var invalid = await client.GetAsync($"{Url}?estado=cobrado");
        Assert.Equal((HttpStatusCode.BadRequest, "invalid_status"), (invalid.StatusCode, await invalid.CodeAsync()));
    }

    [Fact]
    public async Task The_detail_of_a_sale_includes_its_items()
    {
        var client = await Cashier();
        var id = await CreateAsync(client, new { tipoPago = "nequi", items = new[] { new { productoId = "prod-cafe", cantidad = 1 } } });

        var detail = await (await client.GetAsync($"{Url}/{id}")).JsonAsync();
        Assert.Equal(("pagado", "nequi", "online", false), (detail.GetProperty("estado").GetString(), detail.GetProperty("tipoPago").GetString(),
            detail.GetProperty("origen").GetString(), detail.GetProperty("facturada").GetBoolean()));
        Assert.Equal(2_082_500L, detail.GetProperty("totales").GetProperty("totalMinor").GetInt64());
        var item = Assert.Single(detail.GetProperty("items").EnumerateArray());
        Assert.Equal(("prod-cafe", 1m, 1_750_000L), (item.GetProperty("productoId").GetString(), item.GetProperty("cantidad").GetDecimal(),
            item.GetProperty("precioUnitarioMinor").GetInt64()));
    }

    [Fact]
    public async Task A_sale_can_be_renamed_or_change_state_but_a_qr_sale_is_not_marked_paid_by_hand()
    {
        var client = await Cashier();
        var cash = await CreateAsync(client, new { tipoPago = "efectivo", montoMinor = 15_000 });

        var renamed = await client.PatchAsJsonAsync($"{Url}/{cash}", new { codigo = "VTA-MESA-4", estado = "anulado" });
        Assert.Equal(HttpStatusCode.OK, renamed.StatusCode);
        var body = await renamed.JsonAsync();
        Assert.Equal(("VTA-MESA-4", "anulado"), (body.GetProperty("codigo").GetString(), body.GetProperty("estado").GetString()));
        var stored = factory.SuiteCrm.Record("LP_LP_Ventas", cash)!["attributes"]!;
        Assert.Equal(("VTA-MESA-4", "Anulado"), ((string)stored["name"]!, (string)stored["estado_pago_c"]!));

        var qr = await CreateAsync(client, new { tipoPago = "qr_breb", montoMinor = 15_000 });
        var paidByHand = await client.PatchAsJsonAsync($"{Url}/{qr}", new { estado = "pagado" });
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "qr_payment_not_confirmed"), (paidByHand.StatusCode, await paidByHand.CodeAsync()));
        Assert.Equal("Pendiente", (string)factory.SuiteCrm.Record("LP_LP_Ventas", qr)!["attributes"]!["estado_pago_c"]!);

        var amounts = await client.PatchAsync($"{Url}/{cash}", new StringContent("""{"valorTotalMinor":1}""", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, amounts.StatusCode); // montos y facturada no se editan
        var empty = await client.PatchAsJsonAsync($"{Url}/{cash}", new { });
        Assert.Equal((HttpStatusCode.BadRequest, "validation_failed"), (empty.StatusCode, await empty.CodeAsync()));
    }

    [Fact]
    public async Task A_sale_can_be_deleted_and_is_no_longer_found()
    {
        var client = await Cashier();
        var id = await CreateAsync(client, new { tipoPago = "daviplata", montoMinor = 9_000 });

        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"{Url}/{id}")).StatusCode);
        Assert.Null(factory.SuiteCrm.Record("LP_LP_Ventas", id));
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"{Url}/{id}")).StatusCode);
        Assert.DoesNotContain(id, (await (await client.GetAsync(Url)).JsonAsync()).GetProperty("items").EnumerateArray().Select(s => s.GetProperty("id").GetString()));
    }

    [Fact]
    public async Task A_sale_of_another_commerce_cannot_be_read_edited_or_deleted()
    {
        var client = await Cashier();
        var responses = new[]
        {
            await client.GetAsync($"{Url}/venta-ajena"),
            await client.PatchAsJsonAsync($"{Url}/venta-ajena", new { estado = "anulado" }),
            await client.DeleteAsync($"{Url}/venta-ajena"),
        };
        Assert.All(responses, r => Assert.Equal(HttpStatusCode.NotFound, r.StatusCode));
        Assert.DoesNotContain(factory.SuiteCrm.Calls, c => (c.Method == "PATCH" && c.Body!.Contains("venta-ajena", StringComparison.Ordinal)) ||
                                                           (c.Method == "DELETE" && c.Path.Contains("venta-ajena", StringComparison.Ordinal)));
    }

    private static async Task<string> CreateAsync(HttpClient client, object sale)
    {
        var response = await client.PostJsonAsync(Url, sale, HttpExtensions.NewKey());
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.JsonAsync()).GetProperty("id").GetString()!;
    }

    private Task<HttpClient> Cashier() => factory.AsAsync("cajero@espiga");

    private static Task<HttpResponseMessage> PostRaw(HttpClient client, string json, string key) => client.PostRawAsync(Url, json, key);
}
