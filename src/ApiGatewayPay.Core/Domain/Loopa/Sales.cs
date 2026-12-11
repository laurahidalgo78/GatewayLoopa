using ApiGatewayPay.Core.Common;

namespace ApiGatewayPay.Core.Domain.Loopa;

/// <summary>Medio de pago de una venta (tipo_pago_c, documento técnico §4.2.3). Tarjeta y Mixto aún no se registran por el gateway.</summary>
public enum SalePaymentMethod
{
    QrBreB,
    Nequi,
    Daviplata,
    Cash,
    BankTransfer,
}

/// <summary>Estado de pago de una venta (estado_pago_c).</summary>
public enum SaleStatus
{
    Pending,
    Paid,
    Failed,
    Expired,
    Voided,
}

/// <param name="SubtotalMinor">Precio × cantidad, antes de descuento e impuestos.</param>
/// <param name="TaxMinor">IVA de la línea sobre su base después del descuento prorrateado.</param>
public sealed record SaleLine(
    string? ProductId, string Description, decimal Quantity, long UnitPriceMinor, decimal TaxPercentage, long SubtotalMinor, long TaxMinor);

/// <summary>Totales en centavos de COP: Total = Subtotal - Descuento + Impuestos + Propina.</summary>
public sealed record SaleTotals(long SubtotalMinor, long DiscountMinor, long TaxMinor, long TipMinor, long TotalMinor);

/// <summary>Venta calculada y validada, lista para registrarse en el backend.</summary>
/// <param name="Offline">Solo en ventas hechas sin conexión (origen Offline Contingencia).</param>
public sealed record SaleDraft(
    string Code, string IdempotencyKey, SalePaymentMethod Method, SaleStatus Status, IReadOnlyList<SaleLine> Lines,
    SaleTotals Totals, string? ReceiptUrl, DateTime SoldAt, OfflineSaleInfo? Offline = null);

/// <summary>Datos de una venta hecha sin conexión y sincronizada después (documento técnico §4.2.3 y §5.4).</summary>
/// <param name="QrLocked">Cobrada con QR local de monto y destino bloqueados (qr_offline_bloqueado_c).</param>
/// <param name="ChargedMinor">Monto cobrado en el dispositivo: es el del Ingreso aunque no cuadre con el calculado.</param>
/// <param name="Conflicts">Motivos de revisión; con alguno, la venta queda en Conflicto Revision.</param>
public sealed record OfflineSaleInfo(
    DateTime DeviceCreatedAt, bool QrLocked, long ChargedMinor, ReconciliationStatus Reconciliation, IReadOnlyList<string> Conflicts);

/// <summary>Orden de cobro QR Bre-B (Openpay): payload EMVCo que la app muestra al cliente.</summary>
public sealed record QrCharge(string ChargeId, string Payload, DateTime ExpiresAt);

/// <summary>Resultado de registrar una venta. Se guarda para responder igual a un reintento con la misma Idempotency-Key.</summary>
/// <param name="ChangeMinor">Cambio a devolver en ventas en efectivo.</param>
public sealed record SaleResult(
    string SaleId, string Code, SaleStatus Status, SalePaymentMethod Method, SaleTotals Totals, QrCharge? Qr, long? ChangeMinor);

/// <summary>Estado de una venta para el polling de confirmación de pago.</summary>
public sealed record SaleState(
    string SaleId, string Code, SaleStatus Status, SalePaymentMethod? Method, long? TotalMinor, QrCharge? Qr, DateTime? UpdatedAt);

/// <summary>Venta tal como está registrada en el backend (listado y detalle).</summary>
/// <param name="Status">null si el backend tiene un estado que el gateway no conoce.</param>
/// <param name="Origin">Clave de origen_registro_c normalizada (online, offline_contingencia…).</param>
/// <param name="SoldAt">Fecha de la venta (fecha_venta_c) o, si falta, la de creación del registro.</param>
public sealed record SaleSummary(
    string SaleId, string Code, SaleStatus? Status, SalePaymentMethod? Method, SaleTotals Totals, bool Invoiced,
    string? Origin, DateTime? SoldAt, QrCharge? Qr, DateTime? UpdatedAt, string? ClienteId = null, string? ClienteNombre = null);

public sealed record SalePage(IReadOnlyList<SaleSummary> Items, int Page, bool HasNext, int TotalPages);

/// <param name="Code">Texto contenido en el código de la venta (name), sin distinguir mayúsculas.</param>
public sealed record SaleFilter(SaleStatus? Status, SalePaymentMethod? Method, string? Code)
{
    public bool Matches(SaleSummary sale) =>
        (Status is null || sale.Status == Status) && (Method is null || sale.Method == Method) &&
        (Code is null || sale.Code.Contains(Code, StringComparison.OrdinalIgnoreCase));
}

/// <summary>Cambios que admite la edición de una venta; null = sin cambio. Montos, medio de pago y facturada no se editan.</summary>
public sealed record SaleChanges(string? Code, SaleStatus? Status);

/// <summary>
/// Cálculo de totales, igual que en el contrato (loopav1.json): los precios no incluyen impuestos y
/// Total = Subtotal - Descuento + Impuestos + Propina. El descuento reduce la base gravable de cada línea en proporción
/// a su subtotal. Redondeo al centavo, mitades hacia arriba.
/// </summary>
public static class SaleCalculator
{
    public static SaleLine Line(string? productId, string description, decimal quantity, long unitPriceMinor, decimal taxPercentage) =>
        new(productId, description, quantity, unitPriceMinor, taxPercentage, Round(unitPriceMinor * quantity), 0);

    /// <summary>Cobro rápido (datáfono de monto directo): una sola línea con el monto digitado, sin impuestos.</summary>
    public static SaleLine QuickCharge(long amountMinor) => Line(null, "Cobro rápido", 1, amountMinor, 0m);

    public static (IReadOnlyList<SaleLine> Lines, SaleTotals Totals) Calculate(IReadOnlyList<SaleLine> lines, long discountMinor, long tipMinor)
    {
        var subtotal = lines.Sum(l => l.SubtotalMinor);
        if (discountMinor < 0 || discountMinor > subtotal)
            throw AppException.Validation("invalid_discount", "El descuento no puede superar el subtotal.");

        var baseFactor = subtotal == 0 ? 0m : (decimal)(subtotal - discountMinor) / subtotal;
        var taxed = lines.Select(l => l with { TaxMinor = Round(l.SubtotalMinor * baseFactor * l.TaxPercentage / 100m) }).ToList();
        var tax = taxed.Sum(l => l.TaxMinor);
        var total = subtotal - discountMinor + tax + tipMinor;
        if (total <= 0) throw AppException.Validation("invalid_total", "El total de la venta debe ser mayor que cero.");
        return (taxed, new SaleTotals(subtotal, discountMinor, tax, tipMinor, total));
    }

    private static long Round(decimal minor) => (long)decimal.Round(minor, 0, MidpointRounding.AwayFromZero);
}
