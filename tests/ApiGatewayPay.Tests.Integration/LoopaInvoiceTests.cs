using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ApiGatewayPay.Tests.Integration;

public class LoopaInvoiceTests(LoopaApiFactory factory) : IClassFixture<LoopaApiFactory>
{
    /// <summary>NIT público de la DIAN con su dígito de verificación correcto.</summary>
    private static object Customer(string name = "Comercializadora Ejemplo SAS") => new
    {
        tipoIdentificacion = "NIT", numeroIdentificacion = "800197268", digitoVerificacion = "4", nombre = name,
        correo = "facturas@ejemplo.co", regimen = "responsable_iva",
    };

    [Fact]
    public async Task A_paid_sale_is_invoiced_with_cufe_and_pdf_and_marked_as_invoiced()
    {
        var saleId = await PaidSaleAsync(119_000);
        var response = await Invoice(saleId, Customer());
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var body = await response.JsonAsync();
        Assert.Equal("aceptada", body.GetProperty("estado").GetString());
        Assert.Matches("^FE-[0-9]+$", body.GetProperty("numero").GetString());
        Assert.Matches("^[0-9a-f]{96}$", body.GetProperty("cufe").GetString());
        Assert.StartsWith("https://", body.GetProperty("pdfUrl").GetString());
        Assert.Equal(119_000L, body.GetProperty("totalMinor").GetInt64());

        var invoice = factory.SuiteCrm.Record("LP_LP_FacturacionElectronica", body.GetProperty("id").GetString()!)!["attributes"]!;
        Assert.Equal(("Aceptada_DIAN", saleId, LoopaApiFactory.AccountId, "FE"), ((string)invoice["estado_dian_c"]!, (string)invoice["venta_id_c"]!,
            (string)invoice["account_id_c"]!, (string)invoice["prefijo_c"]!));
        var customer = factory.SuiteCrm.Record("Contacts", (string)invoice["contact_id_c"]!)!["attributes"]!;
        Assert.Equal(("NIT", "800197268", "4", "Responsable_de_IVA", LoopaApiFactory.AccountId), ((string)customer["tipo_identificacion_c"]!,
            (string)customer["numero_identificacion_c"]!, (string)customer["digito_verificacion_c"]!, (string)customer["regimen_tributario_c"]!,
            (string)customer["account_id_c"]!));

        Assert.Equal(1, (int)factory.SuiteCrm.Record("LP_LP_Ventas", saleId)!["attributes"]!["facturada_electronicamente_c"]!);
        Assert.Contains(factory.SuiteCrm.Calls, c => c.Path.EndsWith("/relationships/lp_lp_ventas_lp_lp_facturacionelectronica", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_sale_has_one_invoice_and_consecutive_sales_get_consecutive_numbers_reusing_the_customer()
    {
        var first = await (await Invoice(await PaidSaleAsync(50_000), Customer())).JsonAsync();
        var secondSale = await PaidSaleAsync(60_000);
        var second = await (await Invoice(secondSale, Customer())).JsonAsync();
        Assert.Equal(first.GetProperty("consecutivo").GetInt64() + 1, second.GetProperty("consecutivo").GetInt64());

        var invoices = factory.SuiteCrm.Records("LP_LP_FacturacionElectronica").Count;
        var replay = await Invoice(secondSale, Customer());
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal("true", replay.Headers.GetValues("Idempotent-Replayed").Single());
        Assert.Equal(second.GetProperty("numero").GetString(), (await replay.JsonAsync()).GetProperty("numero").GetString());
        Assert.Equal(invoices, factory.SuiteCrm.Records("LP_LP_FacturacionElectronica").Count);

        Assert.Single(factory.SuiteCrm.Records("Contacts"), c => (string?)c["attributes"]!["numero_identificacion_c"] == "800197268");
    }

    [Fact]
    public async Task A_rejected_invoice_is_retried_with_the_same_number_once_corrected()
    {
        var saleId = await PaidSaleAsync(70_000);
        var rejected = await Invoice(saleId, Customer("RECHAZO SAS"));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, rejected.StatusCode);
        Assert.Equal("invoice_rejected", await rejected.CodeAsync());
        var stored = Assert.Single(factory.SuiteCrm.Records("LP_LP_FacturacionElectronica"), f => (string?)f["attributes"]!["venta_id_c"] == saleId);
        Assert.Equal("Rechazada_DIAN", (string)stored["attributes"]!["estado_dian_c"]!);

        var corrected = await (await Invoice(saleId, Customer())).JsonAsync();
        Assert.Equal(("aceptada", (string)stored["id"]!, (string)stored["attributes"]!["name"]!),
            (corrected.GetProperty("estado").GetString(), corrected.GetProperty("id").GetString(), corrected.GetProperty("numero").GetString()));
    }

    [Fact]
    public async Task Only_paid_sales_of_the_commerce_are_invoiced()
    {
        var qr = await (await Cashier()).PostJsonAsync("/api/v1/ventas", new { tipoPago = "qr_breb", montoMinor = 80_000 }, HttpExtensions.NewKey());
        var pending = await Invoice((await qr.JsonAsync()).GetProperty("id").GetString()!, Customer());
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "sale_not_paid"), (pending.StatusCode, await pending.CodeAsync()));

        var foreign = await Invoice("venta-ajena", Customer());
        Assert.Equal((HttpStatusCode.NotFound, "sale_not_found"), (foreign.StatusCode, await foreign.CodeAsync()));
    }

    [Theory]
    [InlineData("""{"tipoIdentificacion":"NIT","numeroIdentificacion":"800197268","digitoVerificacion":"5","nombre":"X SAS","correo":"a@b.co","regimen":"responsable_iva"}""", "invalid_check_digit")]
    [InlineData("""{"tipoIdentificacion":"NIT","numeroIdentificacion":"800197268","nombre":"X SAS","correo":"a@b.co","regimen":"responsable_iva"}""", "validation_failed")]
    [InlineData("""{"tipoIdentificacion":"CC","numeroIdentificacion":"1018273645","nombre":"Carlos","correo":"no-es-correo","regimen":"no_responsable_iva"}""", "validation_failed")]
    [InlineData("""{"tipoIdentificacion":"CC","numeroIdentificacion":"1018273645","nombre":"Carlos","correo":"c@x.co"}""", "validation_failed")]
    public async Task Customer_fiscal_data_is_validated(string json, string code)
    {
        var saleId = await PaidSaleAsync(10_000);
        var response = await (await Cashier()).PostRawAsync($"/api/v1/ventas/{saleId}/facturar-electronica", json);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(code, await response.CodeAsync());
        Assert.DoesNotContain(factory.SuiteCrm.Records("LP_LP_FacturacionElectronica"), f => (string?)f["attributes"]!["venta_id_c"] == saleId);
    }

    [Fact]
    public async Task An_invoice_left_processing_is_completed_by_the_provider_notification()
    {
        var saleId = await PaidSaleAsync(90_000);
        var pending = await Invoice(saleId, Customer("Cliente PENDIENTE SAS")); // el simulador deja la factura en Procesando
        Assert.Equal(HttpStatusCode.Accepted, pending.StatusCode);
        var invoiceId = (await pending.JsonAsync()).GetProperty("id").GetString()!;
        var record = factory.SuiteCrm.Record("LP_LP_FacturacionElectronica", invoiceId)!["attributes"]!;
        Assert.Equal("Procesando", (string)record["estado_dian_c"]!);
        var transactionId = (string)record["proveedor_tx_id_c"]!;

        using var events = await EventStream.OpenAsync(await Cashier());
        var notice = await factory.SendWebhookAsync(InvoicingWebhookUrl, "invoicing/webhook-secret", "invoice.accepted", transactionId);
        Assert.Equal(HttpStatusCode.Accepted, notice.StatusCode);

        var updated = (await events.NextAsync("factura.actualizada"))!.Value;
        Assert.Equal((saleId, invoiceId, "aceptada"), (updated.GetProperty("ventaId").GetString(), updated.GetProperty("facturaId").GetString(),
            updated.GetProperty("estado").GetString()));
        Assert.Equal("invoice_accepted", await factory.WaitForWebhookResultAsync("facturacion", "invoice.accepted:" + transactionId));

        record = factory.SuiteCrm.Record("LP_LP_FacturacionElectronica", invoiceId)!["attributes"]!;
        Assert.Equal("Aceptada_DIAN", (string)record["estado_dian_c"]!);
        Assert.Matches("^[0-9a-f]{96}$", (string)record["cufe_c"]!);
        Assert.Equal(1, (int)factory.SuiteCrm.Record("LP_LP_Ventas", saleId)!["attributes"]!["facturada_electronicamente_c"]!);
        Assert.Contains(factory.SuiteCrm.Calls, c => c.Method == "PATCH" && c.Token == FakeSuiteCrm.ServiceToken && c.Body!.Contains("Aceptada_DIAN", StringComparison.Ordinal));

        var replay = await Invoice(saleId, Customer("Cliente PENDIENTE SAS")); // la app pide la factura ya emitida
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal("aceptada", (await replay.JsonAsync()).GetProperty("estado").GetString());
    }

    [Fact]
    public async Task Unsigned_invoicing_notifications_are_rejected()
    {
        var response = await factory.SendWebhookAsync(InvoicingWebhookUrl, "invoicing/webhook-secret", "invoice.accepted", "sim-fe-falsa", secret: "otro-secreto");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("webhook_rejected", await response.CodeAsync());
        Assert.Null(await factory.WebhookAsync("facturacion", "invoice.accepted:sim-fe-falsa"));
    }

    private const string InvoicingWebhookUrl = "/api/v1/webhooks/facturacion";

    private Task<HttpClient> Cashier() => factory.AsAsync("cajero@espiga");

    private async Task<string> PaidSaleAsync(long amountMinor)
    {
        var response = await (await Cashier()).PostJsonAsync("/api/v1/ventas", new { tipoPago = "efectivo", montoMinor = amountMinor }, HttpExtensions.NewKey());
        return (await response.JsonAsync()).GetProperty("id").GetString()!;
    }

    private async Task<HttpResponseMessage> Invoice(string saleId, object customer) =>
        await (await Cashier()).PostJsonAsync($"/api/v1/ventas/{saleId}/facturar-electronica", customer);
}
