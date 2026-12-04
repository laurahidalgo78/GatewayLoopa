using System.Text.Json;
using ApiGatewayPay.Core.Common;
using ApiGatewayPay.Core.Domain.Loopa;
using ApiGatewayPay.Core.Ports.External;
using ApiGatewayPay.Core.Ports.Loopa;
using ApiGatewayPay.Core.Ports.Messaging;
using ApiGatewayPay.Core.Ports.Persistence;
using ApiGatewayPay.Core.Ports.Webhooks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ApiGatewayPay.Core.UseCases.Loopa;

/// <summary>
/// Gestor de webhooks (documento técnico §3.1): anti-replay (nonce) → deduplicar por evento → guardar en la bandeja y encolar
/// en la misma transacción. Responde rápido: el efecto se aplica en segundo plano. Común a la pasarela y al proveedor de
/// facturación; cada uno verifica antes la firma con su propio secreto.
/// </summary>
public sealed class WebhookIngestion(IWebhookInbox inbox, IJobQueue jobs, IUnitOfWork uow, TimeProvider time)
{
    private static readonly TimeSpan NonceWindow = TimeSpan.FromMinutes(10);

    /// <param name="reference">Recurso al que se refiere el evento (cargo de Openpay o transacción del proveedor de facturación).</param>
    public async Task<WebhookIngestResult> IngestAsync(
        string provider, string eventId, string eventType, string nonce, string? reference, string jobType, CancellationToken ct)
    {
        if (!await inbox.TryRegisterNonceAsync(provider, nonce, time.GetUtcNow().UtcDateTime + NonceWindow, ct))
            throw new WebhookVerificationException("replayed_nonce");

        // Un reenvío legítimo trae el mismo evento con otro nonce: se acepta sin reprocesar.
        if (await inbox.ExistsAsync(provider, eventId, ct)) return WebhookIngestResult.Duplicate;

        var item = new WebhookInboxItem(Guid.CreateVersion7(), provider, eventId, eventType, reference, time.GetUtcNow().UtcDateTime);
        inbox.Add(item);
        jobs.Enqueue(jobType, new WebhookJob(item.Id));
        try
        {
            await uow.SaveChangesAsync(ct);
        }
        catch (DuplicateKeyException)
        {
            return WebhookIngestResult.Duplicate;
        }
        return WebhookIngestResult.Accepted;
    }
}

/// <summary>Ingesta del webhook de la pasarela (documento técnico §5.1, POST /api/v1/webhooks/openpay).</summary>
public sealed class LoopaPaymentWebhookService(ILoopaQrPaymentProvider provider, WebhookIngestion ingestion, IOptionsMonitor<FeatureFlags> features)
{
    public const string Provider = "openpay";

    public async Task<WebhookIngestResult> IngestAsync(WebhookEnvelope envelope, CancellationToken ct)
    {
        if (!features.CurrentValue.Webhooks) throw AppException.Unavailable("webhooks_disabled", "Webhooks deshabilitados.");
        if (!provider.IsAvailable) throw AppException.Unavailable("payments_unavailable", "No hay pasarela de pagos configurada.");

        var n = await provider.VerifyAndParseWebhookAsync(envelope, ct); // lanza WebhookVerificationException
        return await ingestion.IngestAsync(Provider, n.EventId, n.EventType, n.Nonce, n.ChargeId, JobTypes.ProcessLoopaPaymentWebhook, ct);
    }
}

/// <summary>
/// Aplica un pago confirmado (documento técnico §5.1, paso 7): la venta pasa a Pagado, se crea su Ingreso en LP_Pagos con
/// la comisión de la pasarela, se descuenta el inventario y se avisa en tiempo real a las apps del comercio. El webhook solo
/// dispara el proceso: el estado se toma de una consulta autenticada a la pasarela, así un webhook falsificado no puede
/// marcar una venta como pagada. Idempotente: un reintento no duplica el ingreso.
/// </summary>
public sealed class LoopaPaymentConfirmationService(
    ILoopaSalesGateway sales,
    ILoopaQrPaymentProvider provider,
    ILoopaCommerceGateway commerce,
    IAlertNotifier alerts,
    ILoopaEventPublisher events,
    TimeProvider time,
    ILogger<LoopaPaymentConfirmationService> logger)
{
    public const string ChargeSucceeded = "charge.succeeded";

    /// <returns>Resultado para la bandeja de webhooks.</returns>
    public async Task<string> ProcessAsync(string eventType, string? chargeId, CancellationToken ct)
    {
        // charge.created no cambia nada; charge.refunded y payout.succeeded quedan registrados en la bandeja hasta definir su tratamiento.
        if (eventType != ChargeSucceeded) return "ignored_" + eventType;
        if (chargeId is null) return "missing_charge";

        if (await sales.FindByChargeAsync(chargeId, ct) is not { } sale)
        {
            await AlertAsync("loopa_payment_without_sale", "Pago confirmado sin venta asociada.", null, chargeId);
            return "no_matching_sale";
        }

        var context = LoopaContext.ForSystem(sale.CommerceId);
        var charge = await provider.GetChargeAsync(sale.CommerceId, chargeId, ct);
        if (charge.Status != ChargeStatus.Paid) return "not_paid_in_provider_" + charge.Status.ToString().ToLowerInvariant();

        var state = await sales.GetStateAsync(context, sale.SaleId, ct);
        switch (state?.Status)
        {
            case null:
                return "sale_not_found";
            case SaleStatus.Paid:
                return "already_paid";
            case SaleStatus.Voided or SaleStatus.Failed:
                // Dinero recibido para una venta que no vale: hay que devolverlo o registrarlo a mano.
                await AlertAsync("loopa_payment_on_voided_sale", "Pago recibido para una venta anulada o fallida.", sale, chargeId);
                return "paid_on_voided_sale";
        }
        if (state.TotalMinor is not { } total || (charge.AmountMinor is { } amount && amount != total))
        {
            await AlertAsync("loopa_payment_amount_mismatch", "El monto pagado no coincide con el total de la venta.", sale, chargeId);
            return "amount_mismatch";
        }

        var reference = charge.TransactionId ?? chargeId;
        if (!await sales.HasIncomeAsync(context, sale.SaleId, reference, ct))
            await sales.RecordIncomeAsync(context, sale.SaleId,
                new IncomeRecord(state.Code, SalePaymentMethod.QrBreB, total, charge.FeeMinor, reference, time.GetUtcNow().UtcDateTime), ct);
        await sales.MarkPaidAsync(context, sale.SaleId, ct);
        await TryDecrementStockAsync(context, sale.SaleId, ct);
        await events.PublishAsync(LoopaEvent.Create(LoopaEventTypes.SalePaid, sale.CommerceId, time.GetUtcNow().UtcDateTime,
            new Dictionary<string, object?> { ["ventaId"] = sale.SaleId, ["codigo"] = state.Code, ["estado"] = "pagado", ["totalMinor"] = total }), ct);
        return "sale_paid";
    }

    /// <summary>Solo después de marcarla pagada, y sin reintentos: un descuento repetido falsearía el inventario.</summary>
    private async Task TryDecrementStockAsync(LoopaContext context, string saleId, CancellationToken ct)
    {
        try
        {
            if ((await commerce.GetSettingsAsync(context, ct))?.Sales.InventoryControl != true) return;
            await sales.DecrementStockAsync(context, await sales.GetLinesAsync(context, saleId, ct), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "No se pudo descontar el inventario de la venta {SaleId}", saleId);
        }
    }

    private Task AlertAsync(string code, string message, SaleReference? sale, string chargeId) => alerts.NotifyAsync(
        new Alert(AlertSeverity.High, code, message, new Dictionary<string, string>
        {
            ["charge"] = chargeId,
            ["sale"] = sale?.SaleId ?? "desconocida",
            ["commerce"] = sale?.CommerceId ?? "desconocido",
        }), CancellationToken.None);
}

/// <summary>Procesa en segundo plano los webhooks de pago guardados en la bandeja.</summary>
public sealed class ProcessLoopaPaymentWebhookHandler(IWebhookInbox inbox, IUnitOfWork uow, LoopaPaymentConfirmationService confirmations) : IJobHandler
{
    public string JobType => JobTypes.ProcessLoopaPaymentWebhook;

    /// <remarks>Un backend caído lanza excepción y la cola reintenta con espera creciente.</remarks>
    public async Task<JobResult> HandleAsync(string payloadJson, JobContext context, CancellationToken ct)
    {
        var job = JsonSerializer.Deserialize<WebhookJob>(payloadJson)!;
        var item = await inbox.GetAsync(job.InboxId, ct);
        if (item is null) return JobResult.Dead("inbox_item_not_found");

        var result = await confirmations.ProcessAsync(item.EventType, item.Reference, ct);
        await inbox.MarkProcessedAsync(item.Id, result, ct);
        await uow.SaveChangesAsync(ct);
        return JobResult.Done();
    }
}

public sealed record TreasuryCommand(
    TreasuryType Type, SalePaymentMethod Method, long GrossMinor, long FeeMinor, string Notes, string? ExternalReference, DateTime? Date,
    string IdempotencyKey);

/// <summary>Tesorería del comercio (documento técnico §4.2.4 y §6: GET / POST /api/v1/pagos).</summary>
public sealed class LoopaTreasuryService(ILoopaTreasuryGateway treasury, TimeProvider time)
{
    private static readonly TimeSpan ClockSkew = TimeSpan.FromMinutes(5);

    public Task<TreasuryPage> ListAsync(LoopaContext context, TreasuryFilter filter, int page, int pageSize, CancellationToken ct)
    {
        if (filter.From is { } from && filter.To is { } to && from >= to)
            throw AppException.Validation("invalid_range", "desde debe ser anterior a hasta.");
        return treasury.ListAsync(context, filter, page, pageSize, ct);
    }

    /// <summary>Registra un egreso o una transferencia de pasarela. Un reintento con la misma Idempotency-Key devuelve el mismo movimiento.</summary>
    public async Task<(TreasuryMovement Movement, bool Replayed)> RegisterAsync(LoopaContext context, TreasuryCommand c, CancellationToken ct)
    {
        if (c.Type == TreasuryType.Income)
            throw AppException.BusinessRule("income_from_sales_only", "Los ingresos se registran con las ventas.");
        if (c.FeeMinor < 0 || c.FeeMinor >= c.GrossMinor)
            throw AppException.Validation("invalid_fee", "La comisión debe ser menor que el monto.");
        if (c.Type == TreasuryType.Expense && c.FeeMinor > 0)
            throw AppException.Validation("invalid_fee", "Un egreso no lleva comisión de pasarela.");
        var now = time.GetUtcNow().UtcDateTime;
        if (c.Date > now + ClockSkew)
            throw AppException.Validation("future_date", "La fecha del movimiento no puede ser futura.");

        var reference = Reference(c.Type, context.CommerceId, c.IdempotencyKey);
        if (await treasury.FindByReferenceAsync(context, reference, ct) is { } existing) return (existing, true);
        var draft = new TreasuryMovementDraft(reference, c.Type, c.Method, c.GrossMinor, c.FeeMinor, c.Notes, c.ExternalReference, c.Date ?? now);
        return (await treasury.CreateAsync(context, draft, ct), false);
    }

    /// <summary>Referencia (name) derivada de la Idempotency-Key: un reintento encuentra el movimiento ya creado.</summary>
    private static string Reference(TreasuryType type, string commerceId, string key)
    {
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"{commerceId}|{key}")))[..12];
        return (type == TreasuryType.Expense ? "EGR-" : "TRF-") + hash;
    }
}
