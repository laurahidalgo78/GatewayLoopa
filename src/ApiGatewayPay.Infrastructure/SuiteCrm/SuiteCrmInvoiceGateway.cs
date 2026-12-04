using ApiGatewayPay.Core.Domain.Loopa;
using ApiGatewayPay.Core.Ports.Loopa;

namespace ApiGatewayPay.Infrastructure.SuiteCrm;

/// <summary>
/// Facturación en SuiteCRM con el token del usuario: adquirientes en Contacts y facturas en LP_FacturacionElectronica
/// (vinculadas a la venta por lp_lp_ventas_lp_lp_facturacionelectronica). Todo filtrado y asignado por account_id_c del
/// comercio del contexto. Montos en pesos (decimal). Los avisos del proveedor (sin usuario) usan la cuenta de servicio.
/// </summary>
public sealed class SuiteCrmInvoiceGateway(SuiteCrmClientFactory clients, ILoopaSessionStore sessions) : ILoopaInvoiceGateway
{
    private const string CommerceField = "account_id_c";
    private const int MaxProviderResponse = 8000;

    public async Task<string> UpsertCustomerAsync(LoopaContext context, InvoiceCustomer customer, CancellationToken ct)
    {
        var client = Client(context);
        var query = new SuiteCrmQuery()
            .Where("numero_identificacion_c", SuiteCrmOperator.Eq, customer.IdNumber)
            .Where("tipo_identificacion_c", SuiteCrmOperator.Eq, SuiteCrmInvoiceKeys.IdType(customer.IdType))
            .Where(CommerceField, SuiteCrmOperator.Eq, context.CommerceId)
            .Page(1, 2);
        var found = (await client.ListAsync(LoopaModule.Clientes, query, ct)).Items;

        // Los datos fiscales que confirma el cajero son los vigentes: actualizan el registro existente.
        var fiscal = new Dictionary<string, object?>
        {
            ["last_name"] = customer.Name,
            ["email1"] = customer.Email,
            ["phone_mobile"] = customer.Phone,
            ["digito_verificacion_c"] = customer.CheckDigit,
            ["regimen_tributario_c"] = SuiteCrmInvoiceKeys.Regime(customer.Regime),
        };
        if (found.Count > 0)
        {
            await client.UpdateAsync(LoopaModule.Clientes, found[0].Id, fiscal, ct);
            return found[0].Id;
        }
        fiscal["tipo_identificacion_c"] = SuiteCrmInvoiceKeys.IdType(customer.IdType);
        fiscal["numero_identificacion_c"] = customer.IdNumber;
        fiscal[CommerceField] = context.CommerceId;
        return (await client.CreateAsync(LoopaModule.Clientes, fiscal, ct)).Id;
    }

    public async Task<string> CreateAsync(LoopaContext context, string saleId, string customerId, ElectronicInvoice invoice, CancellationToken ct)
    {
        var client = Client(context);
        var t = invoice.Totals;
        var record = await client.CreateAsync(LoopaModule.FacturacionElectronica, new Dictionary<string, object?>
        {
            ["name"] = invoice.FullNumber,
            [CommerceField] = context.CommerceId,
            ["venta_id_c"] = saleId,
            ["contact_id_c"] = customerId,
            ["prefijo_c"] = invoice.Resolution.Prefix,
            ["consecutivo_c"] = invoice.Number,
            ["subtotal_c"] = t.SubtotalMinor / 100m,
            ["total_impuestos_c"] = t.TaxMinor / 100m,
            ["total_factura_c"] = t.TotalMinor / 100m,
            ["estado_dian_c"] = SuiteCrmInvoiceKeys.Status(InvoiceStatus.Processing),
        }, ct);
        await client.LinkAsync(LoopaRelationship.VentaFacturas, saleId, record.Id, ct);
        return record.Id;
    }

    public Task RetryAsync(LoopaContext context, string invoiceId, string customerId, CancellationToken ct) =>
        Client(context).UpdateAsync(LoopaModule.FacturacionElectronica, invoiceId, new Dictionary<string, object?>
        {
            ["contact_id_c"] = customerId,
            ["estado_dian_c"] = SuiteCrmInvoiceKeys.Status(InvoiceStatus.Processing),
        }, ct);

    public Task RecordSubmissionAsync(LoopaContext context, string invoiceId, InvoiceSubmission submission, CancellationToken ct) =>
        Client(context).UpdateAsync(LoopaModule.FacturacionElectronica, invoiceId, new Dictionary<string, object?>
        {
            ["estado_dian_c"] = SuiteCrmInvoiceKeys.Status(submission.Status),
            ["cufe_c"] = submission.Cufe,
            ["proveedor_tx_id_c"] = submission.ProviderTransactionId,
            ["respuesta_proveedor_json_c"] = submission.RawResponse.Length <= MaxProviderResponse ? submission.RawResponse : submission.RawResponse[..MaxProviderResponse],
            ["xml_url_c"] = submission.XmlUrl,
            ["pdf_url_c"] = submission.PdfUrl,
        }, ct);

    public async Task<InvoiceRecord?> GetAsync(LoopaContext context, string invoiceId, CancellationToken ct)
    {
        var r = await Client(context).GetAsync(LoopaModule.FacturacionElectronica, invoiceId, ct);
        if (r is null || r.GetString(CommerceField) != context.CommerceId) return null;
        return new InvoiceRecord(r.Id, r.GetString("name") ?? "", r.GetString("prefijo_c"), r.GetInteger("consecutivo_c"),
            SuiteCrmInvoiceKeys.ReadStatus(r.GetKey("estado_dian_c")), r.GetString("cufe_c"), r.GetString("pdf_url_c"), r.GetString("xml_url_c"),
            r.GetMinorUnits("subtotal_c"), r.GetMinorUnits("total_impuestos_c"), r.GetMinorUnits("total_factura_c"));
    }

    public async Task<InvoiceReference?> FindByProviderTransactionAsync(string transactionId, CancellationToken ct)
    {
        var query = new SuiteCrmQuery().Where("proveedor_tx_id_c", SuiteCrmOperator.Eq, transactionId).Page(1, 2);
        var found = (await clients.ForService().ListAsync(LoopaModule.FacturacionElectronica, query, ct)).Items;
        if (found.Count != 1) return null; // ninguna, o la misma transacción en dos facturas: no se actualiza a ciegas
        var r = found[0];
        return r.GetString(CommerceField) is { } commerceId && JsonApi.IsValidId(commerceId) && r.GetString("venta_id_c") is { } saleId && JsonApi.IsValidId(saleId)
            ? new InvoiceReference(r.Id, commerceId, saleId, r.GetString("name") ?? "")
            : null;
    }

    private ISuiteCrmClient Client(LoopaContext context) => clients.For(context, sessions);
}

/// <summary>
/// Claves de lista de facturación. Confirmadas en el contrato: NIT, CC, Responsable_de_IVA, Aceptada_DIAN; No_Responsable_IVA
/// (sin "de") se vio en un Account real de SuiteCRM. El resto sigue la
/// misma convención (etiqueta del documento técnico con guion bajo).
/// </summary>
internal static class SuiteCrmInvoiceKeys
{
    public static string IdType(IdentificationType type) => type.ToString().ToUpperInvariant();

    public static string Regime(TaxRegime regime) => regime switch
    {
        TaxRegime.NotVatResponsible => "No_Responsable_IVA",
        TaxRegime.VatResponsible => "Responsable_de_IVA",
        TaxRegime.SimpleRegime => "Regimen_Simple_RST",
        TaxRegime.LargeTaxpayer => "Gran_Contribuyente",
        _ => throw new ArgumentOutOfRangeException(nameof(regime)),
    };

    public static string Status(InvoiceStatus status) => status switch
    {
        InvoiceStatus.PendingSubmission => "Pendiente_Envio",
        InvoiceStatus.Processing => "Procesando",
        InvoiceStatus.Accepted => "Aceptada_DIAN",
        InvoiceStatus.Rejected => "Rechazada_DIAN",
        InvoiceStatus.CreditNoteApplied => "Nota_Credito_Aplicada",
        _ => throw new ArgumentOutOfRangeException(nameof(status)),
    };

    public static InvoiceStatus? ReadStatus(string? key) => key switch
    {
        "pendiente_envio" => InvoiceStatus.PendingSubmission,
        "procesando" => InvoiceStatus.Processing,
        "aceptada_dian" => InvoiceStatus.Accepted,
        "rechazada_dian" => InvoiceStatus.Rejected,
        "nota_credito_aplicada" => InvoiceStatus.CreditNoteApplied,
        _ => null,
    };
}
