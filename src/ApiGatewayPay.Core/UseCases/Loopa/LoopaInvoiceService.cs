using System.Text.RegularExpressions;
using ApiGatewayPay.Core.Common;
using ApiGatewayPay.Core.Domain.Loopa;
using ApiGatewayPay.Core.Ports.Loopa;
using Microsoft.Extensions.Logging;

namespace ApiGatewayPay.Core.UseCases.Loopa;

public sealed record InvoiceResult(InvoiceRecord Invoice, bool Replayed);

/// <summary>
/// Facturación electrónica de una venta (documento técnico §5.3 y §6: POST /api/v1/ventas/{id}/facturar-electronica).
/// Solo ventas pagadas, con facturación habilitada y resolución vigente. Una venta tiene una sola factura y un solo número:
/// un reintento tras un rechazo o una caída del proveedor reutiliza el número reservado (sin huecos en la numeración).
/// </summary>
public sealed partial class LoopaInvoiceService(
    ILoopaCommerceGateway commerce,
    ILoopaSalesGateway sales,
    ILoopaInvoiceGateway invoices,
    ILoopaInvoicingProvider provider,
    ILoopaInvoiceStore store,
    TimeProvider time,
    ILogger<LoopaInvoiceService> logger)
{
    /// <summary>Una emisión en curso más antigua que esto se considera abandonada y puede retomarse.</summary>
    private static readonly TimeSpan ProcessingLease = TimeSpan.FromMinutes(2);

    /// <summary>Colombia no tiene horario de verano: la fecha local es UTC-5.</summary>
    private static readonly TimeSpan ColombiaOffset = TimeSpan.FromHours(-5);

    public async Task<InvoiceResult> IssueAsync(LoopaContext context, string saleId, InvoiceCustomer customer, CancellationToken ct)
    {
        customer.EnsureValid();
        var settings = await commerce.GetSettingsAsync(context, ct)
            ?? throw AppException.BusinessRule("settings_not_found", "El comercio no tiene parametrización configurada.");
        var resolution = Resolution(settings.Invoicing);
        if (!provider.IsAvailable)
            throw AppException.BusinessRule("invoicing_unavailable", "No hay proveedor de facturación electrónica configurado.");

        var sale = await sales.GetDetailsAsync(context, saleId, ct) ?? throw AppException.NotFound("sale_not_found", "Venta no encontrada.");
        if (sale.Status != SaleStatus.Paid)
            throw AppException.BusinessRule("sale_not_paid", "Solo se facturan ventas pagadas.");

        var reservation = await store.ReserveAsync(context.CommerceId, sale.SaleId, resolution, ct)
            ?? throw AppException.BusinessRule("resolution_exhausted", "Se agotó el rango de numeración de la resolución DIAN.");
        if (reservation.Existing)
        {
            if (reservation.Status == InvoiceReservationStatus.Accepted)
                return new InvoiceResult(await invoices.GetAsync(context, reservation.InvoiceId!, ct)
                    ?? throw AppException.NotFound("invoice_not_found", "Factura no encontrada."), Replayed: true);
            if (reservation.Status == InvoiceReservationStatus.Processing && reservation.StartedAt > time.GetUtcNow().UtcDateTime - ProcessingLease)
                throw InProgress();
            if (!await store.TryResumeAsync(context.CommerceId, sale.SaleId, reservation, ct)) throw InProgress();
        }

        // Desde aquí hay escrituras en el backend y en el proveedor: una desconexión del cliente no debe cortarlas.
        return new InvoiceResult(await SubmitAsync(context, sale, resolution, reservation, customer), Replayed: false);
    }

    private async Task<InvoiceRecord> SubmitAsync(
        LoopaContext context, SaleDetails sale, InvoiceResolution resolution, InvoiceReservation reservation, InvoiceCustomer customer)
    {
        var ct = CancellationToken.None;
        try
        {
            var customerId = await invoices.UpsertCustomerAsync(context, customer, ct);
            var invoice = new ElectronicInvoice(context.CommerceId, sale.Code, resolution, reservation.Number, customer, sale.Totals,
                await sales.GetLinesAsync(context, sale.SaleId, ct), time.GetUtcNow().UtcDateTime);

            var invoiceId = reservation.InvoiceId;
            if (invoiceId is null)
            {
                invoiceId = await invoices.CreateAsync(context, sale.SaleId, customerId, invoice, ct);
                await store.SetInvoiceIdAsync(context.CommerceId, sale.SaleId, invoiceId, ct);
            }
            else
            {
                await invoices.RetryAsync(context, invoiceId, customerId, ct);
            }

            InvoiceSubmission submission;
            try
            {
                submission = await provider.SubmitAsync(context, invoice, ct);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "El proveedor de facturación no respondió para la factura {Number}", invoice.FullNumber);
                await invoices.RecordSubmissionAsync(context, invoiceId,
                    new InvoiceSubmission(InvoiceStatus.PendingSubmission, null, null, null, null, [], ""), ct);
                throw AppException.Unavailable("invoicing_unavailable", "El proveedor de facturación no respondió. Reintente: se usará el mismo número.");
            }

            await invoices.RecordSubmissionAsync(context, invoiceId, submission, ct);
            switch (submission.Status)
            {
                case InvoiceStatus.Accepted:
                    await sales.MarkInvoicedAsync(context, sale.SaleId, ct);
                    await store.SetStatusAsync(context.CommerceId, sale.SaleId, InvoiceReservationStatus.Accepted, ct);
                    break;
                case InvoiceStatus.Rejected:
                    throw AppException.BusinessRule("invoice_rejected", "La DIAN rechazó la factura: " + Summary(submission.Messages));
            }
            // Procesando: el proveedor responde después; un reintento pasado el plazo vuelve a consultar con el mismo número.
            return await invoices.GetAsync(context, invoiceId, ct) ?? throw AppException.NotFound("invoice_not_found", "Factura no encontrada.");
        }
        catch
        {
            // Rechazo o falla: el número queda reservado para esta venta y el siguiente intento lo reutiliza.
            await store.SetStatusAsync(context.CommerceId, sale.SaleId, InvoiceReservationStatus.Rejected, ct);
            throw;
        }
    }

    private InvoiceResolution Resolution(InvoicingSettings s)
    {
        if (!s.Enabled)
            throw AppException.BusinessRule("invoicing_disabled", "La facturación electrónica no está habilitada para este comercio.");
        if (s.Prefix is not { } prefix || !Prefix().IsMatch(prefix) || s.ResolutionNumber is not { } number ||
            s.RangeStart is not { } start || s.RangeEnd is not { } end || start < 1 || start > end || s.ValidUntil is not { } validUntil)
            throw AppException.BusinessRule("resolution_missing", "El comercio no tiene una resolución de facturación completa.");
        if (validUntil < DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime + ColombiaOffset))
            throw AppException.BusinessRule("resolution_expired", "La resolución de facturación DIAN está vencida.");
        return new InvoiceResolution(prefix, number, start, end, validUntil);
    }

    private static string Summary(IReadOnlyList<string> messages)
    {
        var text = messages.Count == 0 ? "sin detalle" : string.Join("; ", messages);
        return text.Length <= 300 ? text : text[..300];
    }

    private static AppException InProgress() =>
        AppException.Conflict("invoice_in_progress", "La factura de esta venta se está emitiendo. Consulte en unos segundos.");

    /// <summary>Prefijo de la resolución: letras y dígitos, máximo 4 (DIAN).</summary>
    [GeneratedRegex("^[A-Z0-9]{1,4}$")]
    private static partial Regex Prefix();
}
