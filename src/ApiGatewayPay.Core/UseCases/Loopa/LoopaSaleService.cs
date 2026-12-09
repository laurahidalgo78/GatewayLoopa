using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using ApiGatewayPay.Core.Common;
using ApiGatewayPay.Core.Domain.Loopa;
using ApiGatewayPay.Core.Ports.Loopa;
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
/// La idempotencia, las escrituras y la compensación están en <see cref="LoopaSaleRegistrar"/>.
/// </summary>
public sealed class LoopaSaleService(
    ILoopaCommerceGateway commerce,
    ILoopaProductGateway products,
    ILoopaSalesGateway sales,
    ILoopaQrPaymentProvider qrProvider,
    LoopaSaleRegistrar registrar,
    IOptionsMonitor<LoopaSaleOptions> options,
    TimeProvider time)
{
    public async Task<(SaleResult Result, bool Replayed)> CreateAsync(LoopaContext context, SaleCommand command, CancellationToken ct)
    {
        if (await registrar.BeginAsync(context, command.IdempotencyKey, command.ComputeHash(), ct) is { } replay)
            return (replay, true);

        (SaleDraft Draft, CommerceSettings Settings) prepared;
        try
        {
            prepared = await PrepareAsync(context, command, ct);
        }
        catch
        {
            await registrar.ReleaseAsync(context, command.IdempotencyKey);
            throw;
        }

        var draft = prepared.Draft;
        var change = draft.Method == SalePaymentMethod.Cash && command.CashReceivedMinor is { } received ? received - draft.Totals.TotalMinor : (long?)null;
        return (await registrar.RegisterAsync(context, draft, prepared.Settings.Sales.InventoryControl, change), false);
    }

    /// <summary>Polling de respaldo de la confirmación de pago (GET /api/v1/ventas/{id}/estado).</summary>
    public async Task<SaleState> GetStateAsync(LoopaContext context, string saleId, CancellationToken ct)
    {
        var state = await sales.GetStateAsync(context, saleId, ct) ?? throw SaleNotFound();
        return IsExpired(state.Status, state.Qr) ? state with { Status = SaleStatus.Expired } : state;
    }

    /// <summary>Ventas del comercio, las más recientes primero (GET /api/v1/ventas).</summary>
    public async Task<SalePage> ListAsync(LoopaContext context, SaleFilter filter, int page, int pageSize, CancellationToken ct)
    {
        var matching = (await sales.ListAllAsync(context, ct))
            .Select(Effective)
            .Where(filter.Matches)
            .OrderByDescending(s => s.SoldAt ?? DateTime.MinValue).ThenBy(s => s.Code, StringComparer.Ordinal)
            .ToList();
        var totalPages = Math.Max(1, (matching.Count + pageSize - 1) / pageSize);
        return new SalePage(matching.Skip((page - 1) * pageSize).Take(pageSize).ToList(), page, page < totalPages, totalPages);
    }

    /// <summary>Detalle de una venta del comercio con sus ítems (GET /api/v1/ventas/{id}).</summary>
    public async Task<(SaleSummary Sale, IReadOnlyList<SaleLine> Lines)> GetAsync(LoopaContext context, string saleId, CancellationToken ct)
    {
        var sale = await RequireAsync(context, saleId, ct);
        return (sale, await sales.GetLinesAsync(context, saleId, ct));
    }

    /// <summary>
    /// PATCH /api/v1/ventas/{id}: código y estado de pago. Una venta QR Bre-B solo pasa a pagada cuando la pasarela confirma
    /// el cobro (webhook + consulta), nunca a mano. Cambiar el estado no crea ni reversa el Ingreso en LP_Pagos.
    /// </summary>
    public async Task<(SaleSummary Sale, IReadOnlyList<SaleLine> Lines)> UpdateAsync(LoopaContext context, string saleId, SaleChanges changes, CancellationToken ct)
    {
        var sale = await RequireAsync(context, saleId, ct);
        if (changes.Status == SaleStatus.Paid && sale.Method == SalePaymentMethod.QrBreB && sale.Status != SaleStatus.Paid)
            throw AppException.BusinessRule("qr_payment_not_confirmed", "Una venta QR Bre-B solo pasa a pagada cuando la pasarela confirma el cobro.");
        await sales.UpdateAsync(context, saleId, changes, ct);
        return await GetAsync(context, saleId, ct);
    }

    /// <summary>DELETE /api/v1/ventas/{id}: cualquier venta del comercio (SuiteCRM la marca como eliminada).</summary>
    public async Task DeleteAsync(LoopaContext context, string saleId, CancellationToken ct)
    {
        await RequireAsync(context, saleId, ct);
        if (!await sales.DeleteAsync(context, saleId, ct)) throw SaleNotFound();
    }

    private async Task<SaleSummary> RequireAsync(LoopaContext context, string saleId, CancellationToken ct) =>
        Effective(await sales.GetAsync(context, saleId, ct) ?? throw SaleNotFound());

    private SaleSummary Effective(SaleSummary sale) => IsExpired(sale.Status, sale.Qr) ? sale with { Status = SaleStatus.Expired } : sale;

    /// <summary>Un QR vencido sin pago se informa como expirado aunque el backend aún diga Pendiente.</summary>
    private bool IsExpired(SaleStatus? status, QrCharge? qr) =>
        status == SaleStatus.Pending && qr is { } q && q.ExpiresAt <= time.GetUtcNow().UtcDateTime;

    private static AppException SaleNotFound() => AppException.NotFound("sale_not_found", "Venta no encontrada.");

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
        return (new SaleDraft(LoopaSaleRegistrar.SaleCode(now, c.IdempotencyKey), c.IdempotencyKey, c.Method, status, pricedLines, totals, c.ReceiptUrl, now), settings);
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
}
