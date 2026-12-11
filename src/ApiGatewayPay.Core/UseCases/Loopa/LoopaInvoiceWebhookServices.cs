using System.Text.Json;
using ApiGatewayPay.Core.Common;
using ApiGatewayPay.Core.Domain.Loopa;
using ApiGatewayPay.Core.Ports.External;
using ApiGatewayPay.Core.Ports.Loopa;
using ApiGatewayPay.Core.Ports.Messaging;
using ApiGatewayPay.Core.Ports.Persistence;
using ApiGatewayPay.Core.Ports.Webhooks;
using Microsoft.Extensions.Options;

namespace ApiGatewayPay.Core.UseCases.Loopa;

/// <summary>
/// Ingesta de los avisos del proveedor de facturación electrónica (documento técnico §3.1: el gestor de webhooks "recibe
/// notificaciones de Openpay y del proveedor de Facturación Electrónica"; POST /api/v1/webhooks/facturacion).
/// </summary>
public sealed class LoopaInvoiceWebhookService(ILoopaInvoicingProvider provider, WebhookIngestion ingestion, IOptionsMonitor<FeatureFlags> features)
{
    public const string Provider = "facturacion";

    public async Task<WebhookIngestResult> IngestAsync(WebhookEnvelope envelope, CancellationToken ct)
    {
        if (!features.CurrentValue.Webhooks) throw AppException.Unavailable("webhooks_disabled", "Webhooks deshabilitados.");
        if (!provider.IsAvailable) throw AppException.Unavailable("invoicing_unavailable", "No hay proveedor de facturación electrónica configurado.");

        var n = await provider.VerifyAndParseWebhookAsync(envelope, ct); // lanza WebhookVerificationException
        return await ingestion.IngestAsync(Provider, n.EventId, n.EventType, n.Nonce, n.TransactionId, JobTypes.ProcessLoopaInvoiceWebhook, ct);
    }
}

/// <summary>
/// Aplica el resultado de la DIAN que avisa el proveedor (documento técnico §5.3, paso 4) a una factura que quedó en
/// Procesando: aceptada (CUFE, XML, PDF y venta facturada) o rechazada (el siguiente intento reutiliza el número), y avisa en
/// tiempo real a las apps del comercio. El aviso solo dispara el proceso: el resultado se toma de una consulta autenticada al
/// proveedor, así un aviso falsificado no puede cambiar una factura. Idempotente.
/// </summary>
public sealed class LoopaInvoiceConfirmationService(
    ILoopaInvoiceGateway invoices,
    ILoopaSalesGateway sales,
    ILoopaInvoicingProvider provider,
    ILoopaInvoiceStore store,
    IAlertNotifier alerts,
    ILoopaEventPublisher events,
    TimeProvider time)
{
    /// <returns>Resultado para la bandeja de webhooks.</returns>
    public async Task<string> ProcessAsync(string? transactionId, CancellationToken ct)
    {
        if (transactionId is null) return "missing_transaction";
        if (await invoices.FindByProviderTransactionAsync(transactionId, ct) is not { } invoice)
        {
            await alerts.NotifyAsync(new Alert(AlertSeverity.High, "loopa_invoice_without_record", "Aviso del proveedor de facturación sin factura asociada.",
                new Dictionary<string, string> { ["transaction"] = transactionId }), CancellationToken.None);
            return "no_matching_invoice";
        }

        var context = LoopaContext.ForSystem(invoice.CommerceId);
        var current = await invoices.GetAsync(context, invoice.InvoiceId, ct);
        if (current is null) return "invoice_not_found";
        if (current.Status == InvoiceStatus.Accepted) return "already_accepted";

        var submission = await provider.GetSubmissionAsync(invoice.CommerceId, transactionId, ct);
        switch (submission?.Status)
        {
            case null:
                return "not_found_in_provider";
            case InvoiceStatus.Accepted:
                await invoices.RecordSubmissionAsync(context, invoice.InvoiceId, submission, ct);
                await sales.MarkInvoicedAsync(context, invoice.SaleId, ct);
                await store.SetStatusAsync(invoice.CommerceId, invoice.SaleId, InvoiceReservationStatus.Accepted, ct);
                await PublishAsync(invoice, "aceptada", null, ct);
                return "invoice_accepted";
            case InvoiceStatus.Rejected when current.Status != InvoiceStatus.Rejected:
                await invoices.RecordSubmissionAsync(context, invoice.InvoiceId, submission, ct);
                // Un nuevo POST .../facturar-electronica la retoma con el mismo número y los datos corregidos.
                await store.SetStatusAsync(invoice.CommerceId, invoice.SaleId, InvoiceReservationStatus.Rejected, ct);
                await PublishAsync(invoice, "rechazada", Summary(submission.Messages), ct);
                return "invoice_rejected";
            case InvoiceStatus.Rejected:
                return "already_rejected";
            default:
                return "still_processing";
        }
    }

    private Task PublishAsync(InvoiceReference invoice, string status, string? messages, CancellationToken ct)
    {
        var data = new Dictionary<string, object?>
        {
            ["ventaId"] = invoice.SaleId, ["facturaId"] = invoice.InvoiceId, ["numero"] = invoice.FullNumber, ["estado"] = status,
        };
        if (messages is not null) data["mensajes"] = messages;
        return events.PublishAsync(LoopaEvent.Create(LoopaEventTypes.InvoiceUpdated, invoice.CommerceId, time.GetUtcNow().UtcDateTime, data), ct);
    }

    private static string Summary(IReadOnlyList<string> messages)
    {
        var text = messages.Count == 0 ? "sin detalle" : string.Join("; ", messages);
        return text.Length <= 300 ? text : text[..300];
    }
}

/// <summary>Procesa en segundo plano los avisos del proveedor de facturación guardados en la bandeja.</summary>
public sealed class ProcessLoopaInvoiceWebhookHandler(IWebhookInbox inbox, IUnitOfWork uow, LoopaInvoiceConfirmationService confirmations) : IJobHandler
{
    public string JobType => JobTypes.ProcessLoopaInvoiceWebhook;

    /// <remarks>Un backend o un proveedor caído lanza excepción y la cola reintenta con espera creciente.</remarks>
    public async Task<JobResult> HandleAsync(string payloadJson, JobContext context, CancellationToken ct)
    {
        var job = JsonSerializer.Deserialize<WebhookJob>(payloadJson)!;
        var item = await inbox.GetAsync(job.InboxId, ct);
        if (item is null) return JobResult.Dead("inbox_item_not_found");

        var result = await confirmations.ProcessAsync(item.Reference, ct);
        await inbox.MarkProcessedAsync(item.Id, result, ct);
        await uow.SaveChangesAsync(ct);
        return JobResult.Done();
    }
}
