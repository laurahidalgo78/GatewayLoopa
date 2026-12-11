using ApiGatewayPay.Core.Domain.Loopa;

namespace ApiGatewayPay.Core.Ports.Loopa;

/// <summary>
/// Ventas en el backend (LP_Ventas, LP_VentaItems, LP_Pagos). Cada operación es un paso separado: el backend no tiene
/// transacciones, así que el caso de uso decide el orden y compensa si un paso falla.
/// </summary>
public interface ILoopaSalesGateway
{
    /// <summary>
    /// Venta registrada con esta clave (uuid_offline_c) que es del comercio o que aún no quedó vinculada a ninguno (la creación
    /// no respondió o el proceso murió antes del vínculo): para saber si una creación sin respuesta llegó.
    /// </summary>
    Task<string?> FindSaleIdAsync(LoopaContext context, string idempotencyKey, CancellationToken ct);

    /// <summary>Todas las ventas del comercio, sin orden: el caso de uso filtra y pagina.</summary>
    Task<IReadOnlyList<SaleSummary>> ListAllAsync(LoopaContext context, CancellationToken ct);

    /// <returns>null si no existe o pertenece a otro comercio.</returns>
    Task<SaleSummary?> GetAsync(LoopaContext context, string saleId, CancellationToken ct);

    /// <summary>Edita una venta ya verificada como del comercio.</summary>
    Task UpdateAsync(LoopaContext context, string saleId, SaleChanges changes, CancellationToken ct);

    /// <summary>Elimina una venta ya verificada como del comercio.</summary>
    /// <returns>false si ya no existía.</returns>
    Task<bool> DeleteAsync(LoopaContext context, string saleId, CancellationToken ct);

    /// <summary>Crea el registro de la venta (sin ítems) en el comercio del contexto.</summary>
    Task<string> CreateSaleAsync(LoopaContext context, SaleDraft draft, CancellationToken ct);

    /// <summary>Vincula la venta al comercio y registra sus ítems.</summary>
    Task AddLinesAsync(LoopaContext context, string saleId, SaleDraft draft, CancellationToken ct);

    /// <summary>Ingreso en tesorería (LP_Pagos, tipo Ingreso) de una venta pagada, vinculado a la venta.</summary>
    Task RecordIncomeAsync(LoopaContext context, string saleId, IncomeRecord income, CancellationToken ct);

    /// <summary>true si la venta ya tiene un ingreso con esa referencia externa (para no duplicarlo en un reintento).</summary>
    Task<bool> HasIncomeAsync(LoopaContext context, string saleId, string externalReference, CancellationToken ct);

    Task MarkPaidAsync(LoopaContext context, string saleId, CancellationToken ct);

    /// <summary>Ítems registrados de una venta.</summary>
    Task<IReadOnlyList<SaleLine>> GetLinesAsync(LoopaContext context, string saleId, CancellationToken ct);

    /// <summary>
    /// Venta de cualquier comercio con esa orden de cobro (búsqueda de sistema, cuenta de servicio): un webhook de pago no
    /// trae el comercio, así que se toma de la venta.
    /// </summary>
    Task<SaleReference?> FindByChargeAsync(string chargeId, CancellationToken ct);

    Task AttachQrChargeAsync(LoopaContext context, string saleId, QrCharge charge, CancellationToken ct);

    /// <summary>Compensación: anula una venta que no terminó de registrarse y libera su clave para un reintento.</summary>
    Task VoidAsync(LoopaContext context, string saleId, CancellationToken ct);

    /// <summary>Descuenta inventario de los productos con control de stock.</summary>
    Task DecrementStockAsync(LoopaContext context, IReadOnlyList<SaleLine> lines, CancellationToken ct);

    /// <returns>null si no existe o pertenece a otro comercio.</returns>
    Task<SaleState?> GetStateAsync(LoopaContext context, string saleId, CancellationToken ct);

    /// <returns>null si no existe o pertenece a otro comercio.</returns>
    Task<SaleDetails?> GetDetailsAsync(LoopaContext context, string saleId, CancellationToken ct);

    /// <summary>Marca la venta con factura DIAN asociada (facturada_electronicamente_c).</summary>
    Task MarkInvoicedAsync(LoopaContext context, string saleId, CancellationToken ct);
}

public sealed record QrChargeRequest(string CommerceId, string SaleId, string Reference, long AmountMinor, string Description, DateTime ExpiresAt);

/// <summary>Pasarela de cobro con QR Bre-B (Openpay Colombia, documento técnico §2 y §5.1).</summary>
public interface ILoopaQrPaymentProvider
{
    /// <summary>false si no hay pasarela configurada: los cobros QR se rechazan y las ventas manuales siguen funcionando.</summary>
    bool IsAvailable { get; }

    Task<QrCharge> CreateChargeAsync(LoopaContext context, QrChargeRequest request, CancellationToken ct);

    /// <summary>Compensación: cancela una orden de cobro cuya venta no quedó registrada, para que nadie la pague.</summary>
    Task CancelChargeAsync(LoopaContext context, string chargeId, CancellationToken ct);

    /// <summary>Estado real de la orden según la pasarela (consulta autenticada): la verdad no la da el webhook.</summary>
    Task<ChargeInfo> GetChargeAsync(string commerceId, string chargeId, CancellationToken ct);

    /// <summary>Verifica (firma, timestamp, nonce) y lee una notificación. Lanza WebhookVerificationException si no es auténtica.</summary>
    Task<PaymentNotification> VerifyAndParseWebhookAsync(Webhooks.WebhookEnvelope envelope, CancellationToken ct);
}

/// <summary>Tesorería del comercio (LP_Pagos): ingresos, egresos y transferencias de pasarela.</summary>
public interface ILoopaTreasuryGateway
{
    Task<TreasuryPage> ListAsync(LoopaContext context, TreasuryFilter filter, int page, int pageSize, CancellationToken ct);

    /// <returns>El movimiento del comercio con esa referencia (name), o null.</returns>
    Task<TreasuryMovement?> FindByReferenceAsync(LoopaContext context, string reference, CancellationToken ct);

    Task<TreasuryMovement> CreateAsync(LoopaContext context, TreasuryMovementDraft draft, CancellationToken ct);
}

public enum SaleRequestStatus
{
    Processing,
    Completed,
    NeedsReview,
}

public sealed record SaleRequestRecord(string RequestHash, SaleRequestStatus Status, string? SaleId, SaleResult? Result, DateTime StartedAt);

/// <summary>
/// Registro local de idempotencia: una sola venta por (comercio, Idempotency-Key) aunque lleguen peticiones concurrentes.
/// El backend no puede garantizarlo: consultar y luego crear no es atómico.
/// </summary>
public interface ILoopaSaleRequestStore
{
    /// <returns>null si la clave quedó reservada para esta petición; si ya existía, su registro.</returns>
    Task<SaleRequestRecord?> TryBeginAsync(string commerceId, string idempotencyKey, string requestHash, CancellationToken ct);

    /// <summary>Toma una reserva abandonada (en proceso desde antes de <paramref name="startedBefore"/>). false si otra petición la tomó.</summary>
    Task<bool> TryTakeOverAsync(string commerceId, string idempotencyKey, DateTime startedBefore, CancellationToken ct);

    Task CompleteAsync(string commerceId, string idempotencyKey, SaleResult result, CancellationToken ct);

    /// <summary>La venta no quedó registrada (o se anuló): la clave puede reintentarse.</summary>
    Task ReleaseAsync(string commerceId, string idempotencyKey, CancellationToken ct);

    /// <summary>Estado incierto en el backend: requiere revisión manual; los reintentos con la clave se rechazan.</summary>
    Task MarkForReviewAsync(string commerceId, string idempotencyKey, string? saleId, CancellationToken ct);
}
