using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using ApiGatewayPay.Core.Common;
using ApiGatewayPay.Core.Domain.Loopa;
using ApiGatewayPay.Core.Ports.External;
using ApiGatewayPay.Core.Ports.Loopa;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ApiGatewayPay.Core.UseCases.Loopa;

public sealed class LoopaSaleOptions
{
    public const string Section = "Loopa:Sales";

    /// <summary>Vigencia del QR dinámico de cobro.</summary>
    public int QrMinutes { get; set; } = 10;

    /// <summary>Tope regulatorio Bre-B por operación (1.000 UVB = $12.110.000 COP en 2026, documento técnico §2), en centavos.</summary>
    public long BrebMaxAmountMinor { get; set; } = 1_211_000_000;

    /// <summary>Una reserva de Idempotency-Key en proceso más antigua que esto se considera abandonada (el proceso murió).</summary>
    public int ProcessingLeaseSeconds { get; set; } = 120;
}

public sealed record SaleItemCommand(string ProductId, decimal Quantity);

/// <param name="Items">Ventas con catálogo. Excluyente con <paramref name="AmountMinor"/> (cobro rápido de monto directo).</param>
public sealed record SaleCommand(
    SalePaymentMethod Method, IReadOnlyList<SaleItemCommand> Items, long? AmountMinor, long DiscountMinor, long TipMinor,
    long? CashReceivedMinor, string? ReceiptUrl, string IdempotencyKey)
{
    /// <summary>Huella canónica: la misma Idempotency-Key con otro contenido es un error, no una reutilización.</summary>
    public string ComputeHash()
    {
        var items = string.Join(';', Items.Select(i => $"{i.ProductId}*{i.Quantity.ToString(CultureInfo.InvariantCulture)}"));
        var canonical = $"{Method}|{items}|{AmountMinor}|{DiscountMinor}|{TipMinor}|{CashReceivedMinor}|{ReceiptUrl}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }
}

/// <summary>
/// Registro de ventas (documento técnico §5.1, §5.2 y §6: POST /api/v1/ventas).
/// - Manual (Nequi, Daviplata, efectivo, transferencia): nace Pagada y genera su Ingreso en LP_Pagos.
/// - QR Bre-B: nace Pendiente con la orden de cobro de Openpay; el pago lo confirma el webhook.
/// El backend no tiene transacciones: los pasos se ejecutan en orden y, si uno falla, la venta se anula (compensación) y
/// la Idempotency-Key se libera para reintentar. Si la compensación falla, la clave queda en revisión con una alerta.
/// </summary>
public sealed class LoopaSaleService(
    ILoopaCommerceGateway commerce,
    ILoopaProductGateway products,
    ILoopaSalesGateway sales,
    ILoopaQrPaymentProvider qrProvider,
    ILoopaSaleRequestStore requests,
    IAlertNotifier alerts,
    IOptionsMonitor<LoopaSaleOptions> options,
    TimeProvider time,
    ILogger<LoopaSaleService> logger)
{
    public async Task<(SaleResult Result, bool Replayed)> CreateAsync(LoopaContext context, SaleCommand command, CancellationToken ct)
    {
        var hash = command.ComputeHash();
        if (await requests.TryBeginAsync(context.CommerceId, command.IdempotencyKey, hash, ct) is { } existing &&
            await ResolveExistingAsync(context, command.IdempotencyKey, hash, existing, ct) is { } replay)
            return (replay, true);

        (SaleDraft Draft, CommerceSettings Settings) prepared;
        try
        {
            prepared = await PrepareAsync(context, command, ct);
        }
        catch
        {
            await requests.ReleaseAsync(context.CommerceId, command.IdempotencyKey, CancellationToken.None);
            throw;
        }

        // Desde aquí hay escrituras en el backend: una desconexión del cliente no debe dejarlas a medias.
        var result = await RegisterAsync(context, command, prepared.Draft);
        await requests.CompleteAsync(context.CommerceId, command.IdempotencyKey, result, CancellationToken.None);
        if (result.Status == SaleStatus.Paid && prepared.Settings.Sales.InventoryControl)
            await TryDecrementStockAsync(context, result.SaleId, prepared.Draft.Lines);
        return (result, false);
    }

    /// <summary>Polling de respaldo de la confirmación de pago (GET /api/v1/ventas/{id}/estado).</summary>
    public async Task<SaleState> GetStateAsync(LoopaContext context, string saleId, CancellationToken ct)
    {
        var state = await sales.GetStateAsync(context, saleId, ct)
            ?? throw AppException.NotFound("sale_not_found", "Venta no encontrada.");
        // Un QR vencido sin pago se informa como expirado aunque el backend aún diga Pendiente.
        return state.Status == SaleStatus.Pending && state.Qr is { } qr && qr.ExpiresAt <= time.GetUtcNow().UtcDateTime
            ? state with { Status = SaleStatus.Expired }
            : state;
    }

    /// <returns>El resultado a repetir, o null si se tomó una reserva abandonada y hay que registrar la venta.</returns>
    private async Task<SaleResult?> ResolveExistingAsync(LoopaContext context, string key, string hash, SaleRequestRecord existing, CancellationToken ct)
    {
        if (!string.Equals(existing.RequestHash, hash, StringComparison.Ordinal))
            throw new AppException(ErrorKind.IdempotencyMismatch, "idempotency_key_reused", "La Idempotency-Key ya se usó con un contenido distinto.");
        switch (existing.Status)
        {
            case SaleRequestStatus.Completed:
                return existing.Result!;
            case SaleRequestStatus.NeedsReview:
                throw NeedsReview();
            default:
                var cutoff = time.GetUtcNow().UtcDateTime.AddSeconds(-options.CurrentValue.ProcessingLeaseSeconds);
                if (existing.StartedAt > cutoff)
                    throw AppException.Conflict("sale_in_progress", "Ya hay una venta en curso con esta Idempotency-Key. Consulte en unos segundos.");
                // Reserva abandonada: si la venta alcanzó a crearse no se sabe cuánto quedó registrado.
                if (await sales.FindSaleIdAsync(context, key, ct) is { } saleId)
                {
                    await requests.MarkForReviewAsync(context.CommerceId, key, saleId, CancellationToken.None);
                    await AlertReviewAsync(context, saleId);
                    throw NeedsReview();
                }
                if (!await requests.TryTakeOverAsync(context.CommerceId, key, cutoff, ct))
                    throw AppException.Conflict("sale_in_progress", "Ya hay una venta en curso con esta Idempotency-Key. Consulte en unos segundos.");
                return null;
        }
    }

    /// <summary>Valida y calcula la venta sin escribir nada en el backend.</summary>
    private async Task<(SaleDraft, CommerceSettings)> PrepareAsync(LoopaContext context, SaleCommand c, CancellationToken ct)
    {
        var settings = await commerce.GetSettingsAsync(context, ct)
            ?? throw AppException.BusinessRule("settings_not_found", "El comercio no tiene parametrización configurada.");
        if (c.Method == SalePaymentMethod.QrBreB && (!settings.Gateway.Enabled || !qrProvider.IsAvailable))
            throw AppException.BusinessRule("qr_payments_unavailable", "El cobro con QR Bre-B no está habilitado para este comercio.");
        if (c.TipMinor > 0 && !settings.Sales.TipsEnabled)
            throw AppException.BusinessRule("tips_disabled", "El comercio no tiene habilitadas las propinas.");
        if (c.DiscountMinor > 0 && !settings.Sales.DiscountsEnabled)
            throw AppException.BusinessRule("discounts_disabled", "El comercio no tiene habilitados los descuentos.");

        var lines = c.AmountMinor is { } amount
            ? new List<SaleLine> { SaleCalculator.QuickCharge(amount) }
            : await PriceLinesAsync(context, c.Items, settings, ct);
        var (pricedLines, totals) = SaleCalculator.Calculate(lines, c.DiscountMinor, c.TipMinor);

        if (c.Method == SalePaymentMethod.QrBreB && totals.TotalMinor > options.CurrentValue.BrebMaxAmountMinor)
            throw AppException.BusinessRule("breb_limit_exceeded", "El total supera el tope Bre-B por operación (1.000 UVB).");
        if (c.CashReceivedMinor is { } received && received < totals.TotalMinor)
            throw AppException.Validation("insufficient_cash", "El efectivo recibido es menor que el total de la venta.");

        var now = time.GetUtcNow().UtcDateTime;
        var status = c.Method == SalePaymentMethod.QrBreB ? SaleStatus.Pending : SaleStatus.Paid;
        return (new SaleDraft(SaleCode(now, c.IdempotencyKey), c.IdempotencyKey, c.Method, status, pricedLines, totals, c.ReceiptUrl, now), settings);
    }

    /// <summary>Precio, IVA y nombre salen del catálogo del comercio, nunca del cliente.</summary>
    private async Task<List<SaleLine>> PriceLinesAsync(LoopaContext context, IReadOnlyList<SaleItemCommand> items, CommerceSettings settings, CancellationToken ct)
    {
        var catalog = new Dictionary<string, Product>(StringComparer.Ordinal);
        foreach (var id in items.Select(i => i.ProductId).Distinct(StringComparer.Ordinal))
        {
            var product = await products.GetAsync(context, id, ct);
            if (product is not { Active: true, PriceMinor: not null })
                throw AppException.BusinessRule("product_unavailable", "Uno de los productos no existe, no está activo o no tiene precio.");
            var requested = items.Where(i => i.ProductId == id).Sum(i => i.Quantity);
            if (settings.Sales.InventoryControl && product.TracksStock && product.Stock is { } stock && stock < requested)
                throw AppException.BusinessRule("insufficient_stock", $"No hay inventario suficiente de {product.Name}.");
            catalog[id] = product;
        }
        return items.Select(i =>
        {
            var product = catalog[i.ProductId];
            return SaleCalculator.Line(product.Id, product.Name, i.Quantity, product.PriceMinor!.Value, product.TaxPercentage);
        }).ToList();
    }

    private async Task<SaleResult> RegisterAsync(LoopaContext context, SaleCommand command, SaleDraft draft)
    {
        var ct = CancellationToken.None;
        string? saleId = null;
        QrCharge? charge = null;
        try
        {
            saleId = await sales.CreateSaleAsync(context, draft, ct);
            await sales.AddLinesAsync(context, saleId, draft, ct);
            if (draft.Method == SalePaymentMethod.QrBreB)
            {
                var expires = time.GetUtcNow().UtcDateTime.AddMinutes(options.CurrentValue.QrMinutes);
                charge = await qrProvider.CreateChargeAsync(context,
                    new QrChargeRequest(context.CommerceId, saleId, draft.Code, draft.Totals.TotalMinor, $"Venta {draft.Code}", expires), ct);
                await sales.AttachQrChargeAsync(context, saleId, charge, ct);
            }
            else
            {
                await sales.RecordIncomeAsync(context, saleId,
                    new IncomeRecord(draft.Code, draft.Method, draft.Totals.TotalMinor, 0, draft.Code, draft.SoldAt), ct);
            }
            var change = draft.Method == SalePaymentMethod.Cash && command.CashReceivedMinor is { } received ? received - draft.Totals.TotalMinor : (long?)null;
            return new SaleResult(saleId, draft.Code, draft.Status, draft.Method, draft.Totals, charge, change);
        }
        catch (Exception ex)
        {
            await CompensateAsync(context, draft.IdempotencyKey, saleId, charge, ex);
            // Un rechazo de negocio del backend se informa tal cual; cualquier otro fallo, como no registrada.
            if (ex is AppException { Kind: ErrorKind.BusinessRule or ErrorKind.Validation or ErrorKind.Forbidden }) throw;
            throw AppException.Unavailable("sale_not_registered", "La venta no se registró. Reintente con la misma Idempotency-Key.");
        }
    }

    private async Task CompensateAsync(LoopaContext context, string key, string? saleId, QrCharge? charge, Exception cause)
    {
        var ct = CancellationToken.None;
        try
        {
            if (charge is not null) await qrProvider.CancelChargeAsync(context, charge.ChargeId, ct);
            // Si la creación no respondió, la venta pudo quedar creada: se busca por su clave.
            saleId ??= await sales.FindSaleIdAsync(context, key, ct);
            if (saleId is not null) await sales.VoidAsync(context, saleId, ct);
            await requests.ReleaseAsync(context.CommerceId, key, ct);
            logger.LogWarning(cause, "Venta no registrada en el comercio {CommerceId}; se compensó (venta {SaleId})", context.CommerceId, saleId);
        }
        catch (Exception compensationError)
        {
            logger.LogError(compensationError, "Falló la compensación de una venta del comercio {CommerceId}; queda en revisión", context.CommerceId);
            await requests.MarkForReviewAsync(context.CommerceId, key, saleId, ct);
            await AlertReviewAsync(context, saleId);
        }
    }

    /// <summary>El inventario es un contador de apoyo: si falla, la venta (ya registrada y pagada) sigue siendo válida.</summary>
    private async Task TryDecrementStockAsync(LoopaContext context, string saleId, IReadOnlyList<SaleLine> lines)
    {
        try
        {
            await sales.DecrementStockAsync(context, lines, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "No se pudo descontar el inventario de la venta {SaleId}", saleId);
        }
    }

    private Task AlertReviewAsync(LoopaContext context, string? saleId) => alerts.NotifyAsync(
        new Alert(AlertSeverity.High, "loopa_sale_needs_review", "Venta incompleta en SuiteCRM: requiere revisión manual.",
            new Dictionary<string, string> { ["commerce"] = context.CommerceId, ["sale"] = saleId ?? "desconocida" }),
        CancellationToken.None);

    private static AppException NeedsReview() =>
        AppException.Conflict("sale_needs_review", "La venta con esta Idempotency-Key quedó incompleta y está en revisión.");

    /// <summary>
    /// Código de venta (name). Derivado de la Idempotency-Key para no depender de un consecutivo compartido entre instancias;
    /// un consecutivo VTA-2026-000145 requiere un generador en SuiteCRM (logic hook).
    /// </summary>
    private static string SaleCode(DateTime soldAt, string key) =>
        $"VTA-{soldAt.ToString("yyyyMMdd", CultureInfo.InvariantCulture)}-{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..8]}";
}
