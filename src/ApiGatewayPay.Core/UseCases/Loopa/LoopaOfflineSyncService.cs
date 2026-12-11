using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using ApiGatewayPay.Core.Common;
using ApiGatewayPay.Core.Domain.Loopa;
using ApiGatewayPay.Core.Ports.Loopa;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ApiGatewayPay.Core.UseCases.Loopa;

public sealed class LoopaSyncOptions
{
    public const string Section = "Loopa:Sync";

    /// <summary>Ventas por lote: se registran una por una dentro de la misma petición.</summary>
    public int MaxBatchSize { get; set; } = 25;

    /// <summary>Una venta con fecha del dispositivo más antigua que esto se registra en conflicto.</summary>
    public int MaxDeviceAgeDays { get; set; } = 30;

    /// <summary>Tolerancia del reloj del dispositivo hacia el futuro.</summary>
    public int ClockSkewMinutes { get; set; } = 5;
}

/// <summary>Línea vendida sin conexión, con el precio y el IVA del paquete offline que tenía el dispositivo.</summary>
/// <param name="Description">Nombre que vio el cajero; se usa si el producto ya no está en el catálogo.</param>
public sealed record OfflineSaleItemCommand(string ProductId, string? Description, decimal Quantity, long UnitPriceMinor, decimal TaxPercentage);

/// <param name="Uuid">uuid_offline_c: clave de idempotencia generada en el dispositivo.</param>
/// <param name="Items">Ventas con catálogo. Excluyente con <paramref name="AmountMinor"/> (cobro rápido de monto directo).</param>
/// <param name="ChargedMinor">Monto cobrado: el del QR local o el recibido en efectivo.</param>
public sealed record OfflineSaleCommand(
    string Uuid, DateTime DeviceCreatedAt, SalePaymentMethod Method, IReadOnlyList<OfflineSaleItemCommand> Items, long? AmountMinor,
    long DiscountMinor, long TipMinor, long ChargedMinor, bool QrLocked, string? ReceiptUrl)
{
    /// <summary>Huella canónica: el mismo uuid con otro contenido es un error, no un reenvío.</summary>
    public string ComputeHash()
    {
        var items = string.Join(';', Items.Select(i => string.Create(CultureInfo.InvariantCulture,
            $"{i.ProductId}*{i.Quantity}*{i.UnitPriceMinor}*{i.TaxPercentage}")));
        var canonical = string.Create(CultureInfo.InvariantCulture,
            $"offline|{DeviceCreatedAt:O}|{Method}|{items}|{AmountMinor}|{DiscountMinor}|{TipMinor}|{ChargedMinor}|{QrLocked}|{ReceiptUrl}");
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }
}

public enum OfflineSyncOutcome
{
    /// <summary>Registrada y Sincronizado.</summary>
    Synced,
    /// <summary>Registrada y en Conflicto Revision.</summary>
    Conflict,
    /// <summary>Ya estaba registrada.</summary>
    Duplicate,
    /// <summary>No se registró y reenviarla igual no cambiaría el resultado.</summary>
    Rejected,
    /// <summary>No se registró por una falla temporal o porque otra petición la está registrando.</summary>
    Retry,
}

/// <param name="Reasons">Conflictos de la venta registrada, o el motivo del rechazo o del reintento.</param>
public sealed record OfflineSyncResult(string Uuid, OfflineSyncOutcome Outcome, string? SaleId, string? Code, IReadOnlyList<string> Reasons);

/// <summary>
/// Sincronización masiva de ventas hechas sin conexión (documento técnico §5.4 paso 7 y §6: POST /api/v1/sync/offline-batch).
/// Cada venta se registra una sola vez por su uuid_offline_c, ya pagada y con origen Offline Contingencia, con el mismo
/// registro y compensación que las ventas en línea. Una venta que ya ocurrió no se pierde: lo que no cuadra con la
/// parametrización o el catálogo actual se registra igual en Conflicto Revision, con los motivos. Solo se rechaza lo que no
/// puede registrarse (montos imposibles o un uuid reutilizado con otro contenido); una falla del backend se reintenta.
/// </summary>
public sealed class LoopaOfflineSyncService(
    ILoopaCommerceGateway commerce,
    ILoopaProductGateway products,
    ILoopaSalesGateway sales,
    LoopaSaleRegistrar registrar,
    IOptionsMonitor<LoopaSyncOptions> options,
    TimeProvider time,
    ILogger<LoopaOfflineSyncService> logger)
{
    /// <returns>Un resultado por venta, en el mismo orden.</returns>
    public async Task<IReadOnlyList<OfflineSyncResult>> SyncAsync(LoopaContext context, IReadOnlyList<OfflineSaleCommand> batch, CancellationToken ct)
    {
        var settings = await commerce.GetSettingsAsync(context, ct)
            ?? throw AppException.BusinessRule("settings_not_found", "El comercio no tiene parametrización configurada.");
        var catalog = new Dictionary<string, Product?>(StringComparer.Ordinal);
        var results = new List<OfflineSyncResult>(batch.Count);
        foreach (var sale in batch)
        {
            ct.ThrowIfCancellationRequested();
            results.Add(await SyncOneAsync(context, settings, catalog, sale, ct));
        }
        return results;
    }

    private async Task<OfflineSyncResult> SyncOneAsync(
        LoopaContext context, CommerceSettings settings, Dictionary<string, Product?> catalog, OfflineSaleCommand c, CancellationToken ct)
    {
        SaleResult? replay;
        try
        {
            replay = await registrar.BeginAsync(context, c.Uuid, c.ComputeHash(), ct);
        }
        catch (AppException ex) when (ex.Kind == ErrorKind.IdempotencyMismatch)
        {
            return Rejected(c, "uuid_reused");
        }
        catch (AppException ex) when (ex.Code == "sale_needs_review")
        {
            return Rejected(c, ex.Code); // quedó incompleta en el backend y la revisa una persona
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Retry(c, ex);
        }
        if (replay is not null) return new OfflineSyncResult(c.Uuid, OfflineSyncOutcome.Duplicate, replay.SaleId, replay.Code, []);

        SaleDraft draft;
        try
        {
            // Ya registrada por otra vía o con el registro local perdido: uuid_offline_c es único en LP_Ventas.
            if (await sales.FindSaleIdAsync(context, c.Uuid, ct) is { } existing)
            {
                await registrar.ReleaseAsync(context, c.Uuid);
                return new OfflineSyncResult(c.Uuid, OfflineSyncOutcome.Duplicate, existing, null, []);
            }
            draft = await PrepareAsync(context, settings, catalog, c, ct);
        }
        catch (Exception ex)
        {
            await registrar.ReleaseAsync(context, c.Uuid);
            return ex is AppException { Kind: ErrorKind.Validation } invalid ? Rejected(c, invalid.Code) : Retry(c, ex);
        }

        try
        {
            var result = await registrar.RegisterAsync(context, draft, settings.Sales.InventoryControl);
            var conflicts = draft.Offline!.Conflicts;
            if (conflicts.Count > 0)
                logger.LogInformation("Venta offline {SaleId} registrada en conflicto: {Conflicts}", result.SaleId, string.Join(", ", conflicts));
            return new OfflineSyncResult(c.Uuid, conflicts.Count == 0 ? OfflineSyncOutcome.Synced : OfflineSyncOutcome.Conflict,
                result.SaleId, result.Code, conflicts);
        }
        catch (Exception ex)
        {
            // Cualquier falla del backend se reintenta: descartar en el dispositivo una venta que ya ocurrió es peor.
            return Retry(c, ex);
        }
    }

    /// <summary>Calcula la venta con los precios del dispositivo (lo que se cobró) y anota lo que no cuadra con el comercio hoy.</summary>
    private async Task<SaleDraft> PrepareAsync(
        LoopaContext context, CommerceSettings settings, Dictionary<string, Product?> catalog, OfflineSaleCommand c, CancellationToken ct)
    {
        var conflicts = new List<string>();
        void Flag(string code)
        {
            if (!conflicts.Contains(code)) conflicts.Add(code);
        }

        var lines = new List<SaleLine>();
        if (c.AmountMinor is { } amount) lines.Add(SaleCalculator.QuickCharge(amount));
        foreach (var item in c.Items)
        {
            if (!catalog.TryGetValue(item.ProductId, out var product))
                catalog[item.ProductId] = product = await products.GetAsync(context, item.ProductId, ct);
            if (product is not { Active: true }) Flag("product_unavailable");
            else if (product.PriceMinor != item.UnitPriceMinor || product.TaxPercentage != item.TaxPercentage) Flag("price_changed");
            // Un producto que no es del comercio (o ya no existe) no se vincula a la línea.
            lines.Add(SaleCalculator.Line(product?.Id, product?.Name ?? item.Description ?? "Producto fuera del catálogo",
                item.Quantity, item.UnitPriceMinor, item.TaxPercentage));
        }
        var (pricedLines, totals) = SaleCalculator.Calculate(lines, c.DiscountMinor, c.TipMinor);

        var offline = settings.Offline;
        if (!offline.Enabled) Flag("offline_disabled");
        if (c.QrLocked && !QrMethodEnabled(offline.QrMethods, c.Method)) Flag("qr_method_disabled");
        if (offline.MaxAmountMinor is { } max && c.ChargedMinor > max) Flag("offline_limit_exceeded");
        if (c.DiscountMinor > 0 && !settings.Sales.DiscountsEnabled) Flag("discounts_disabled");
        if (c.TipMinor > 0 && !settings.Sales.TipsEnabled) Flag("tips_disabled");
        if (c.ChargedMinor != totals.TotalMinor) Flag("amount_mismatch");
        var now = time.GetUtcNow().UtcDateTime;
        if (c.DeviceCreatedAt > now.AddMinutes(options.CurrentValue.ClockSkewMinutes)) Flag("device_date_future");
        else if (c.DeviceCreatedAt < now.AddDays(-options.CurrentValue.MaxDeviceAgeDays)) Flag("device_date_too_old");

        // El efectivo lo recibió el cajero; un QR local nadie lo verificó con la entidad: queda pendiente de conciliar.
        var reconciliation = c.Method == SalePaymentMethod.Cash ? ReconciliationStatus.Confirmed : ReconciliationStatus.Pending;
        return new SaleDraft(LoopaSaleRegistrar.SaleCode(c.DeviceCreatedAt, c.Uuid), c.Uuid, c.Method, SaleStatus.Paid, pricedLines, totals,
            c.ReceiptUrl, c.DeviceCreatedAt, new OfflineSaleInfo(c.DeviceCreatedAt, c.QrLocked, c.ChargedMinor, reconciliation, conflicts));
    }

    /// <summary>Medios del QR local (qr_offline_medios_habilitados_c): Nequi QR, Daviplata QR, Bancolombia / Bre-B QR, Otros Bancos EMVCo.</summary>
    private static bool QrMethodEnabled(IReadOnlyList<string> enabled, SalePaymentMethod method)
    {
        static bool IsWallet(string key) => key.StartsWith("nequi", StringComparison.Ordinal) || key.StartsWith("daviplata", StringComparison.Ordinal);
        return method switch
        {
            SalePaymentMethod.Nequi => enabled.Any(k => k.StartsWith("nequi", StringComparison.Ordinal)),
            SalePaymentMethod.Daviplata => enabled.Any(k => k.StartsWith("daviplata", StringComparison.Ordinal)),
            SalePaymentMethod.BankTransfer => enabled.Any(k => !IsWallet(k)),
            _ => false,
        };
    }

    private static OfflineSyncResult Rejected(OfflineSaleCommand c, string code) => new(c.Uuid, OfflineSyncOutcome.Rejected, null, null, [code]);

    private OfflineSyncResult Retry(OfflineSaleCommand c, Exception ex)
    {
        logger.LogWarning(ex, "La venta offline {Uuid} no se sincronizó; el dispositivo debe reenviarla", c.Uuid);
        return new OfflineSyncResult(c.Uuid, OfflineSyncOutcome.Retry, null, null, [ex is AppException app ? app.Code : "backend_unavailable"]);
    }
}
