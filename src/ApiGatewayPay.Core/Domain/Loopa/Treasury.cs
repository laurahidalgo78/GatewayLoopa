namespace ApiGatewayPay.Core.Domain.Loopa;

/// <summary>Tipo de movimiento de tesorería (tipo_registro_c, documento técnico §4.2.4).</summary>
public enum TreasuryType
{
    Income,
    Expense,
    GatewayTransfer,
}

/// <summary>Estado de conciliación (estado_conciliacion_c).</summary>
public enum ReconciliationStatus
{
    Pending,
    Confirmed,
    Dispersed,
    Rejected,
}

/// <summary>Movimiento de LP_Pagos. Montos en centavos de COP.</summary>
public sealed record TreasuryMovement(
    string Id, string Reference, TreasuryType? Type, SalePaymentMethod? Method, long? GrossMinor, long? FeeMinor, long? NetMinor,
    string? ExternalReference, ReconciliationStatus? Status, DateTime? Date, string? Notes, string? SaleId);

/// <summary>Egreso o transferencia de pasarela registrado por el comercio. Los ingresos solo nacen de ventas.</summary>
public sealed record TreasuryMovementDraft(
    string Reference, TreasuryType Type, SalePaymentMethod Method, long GrossMinor, long FeeMinor, string Notes, string? ExternalReference, DateTime Date);

public sealed record TreasuryPage(IReadOnlyList<TreasuryMovement> Items, int Page, bool HasNext, int? TotalPages);

/// <param name="From">Desde (inclusive), UTC.</param>
/// <param name="To">Hasta (exclusivo), UTC.</param>
public sealed record TreasuryFilter(TreasuryType? Type, DateTime? From, DateTime? To);

/// <summary>Ingreso de una venta pagada (LP_Pagos tipo Ingreso).</summary>
/// <param name="ExternalReference">Código de la venta (manual) o id de la transacción de la pasarela (QR).</param>
/// <param name="Notes">Observaciones; sin ellas, "Venta {código}".</param>
public sealed record IncomeRecord(
    string SaleCode, SalePaymentMethod Method, long GrossMinor, long FeeMinor, string ExternalReference, DateTime Date,
    ReconciliationStatus Reconciliation = ReconciliationStatus.Confirmed, string? Notes = null);

/// <summary>Estado de una orden de cobro según la pasarela (consulta autenticada).</summary>
public enum ChargeStatus
{
    NotFound,
    Pending,
    Paid,
    Failed,
    Cancelled,
    Refunded,
}

public sealed record ChargeInfo(string ChargeId, ChargeStatus Status, long? AmountMinor, long FeeMinor, string? TransactionId);

/// <summary>Notificación de la pasarela ya verificada (firma, timestamp y nonce).</summary>
/// <param name="EventId">Identificador de deduplicación: tipo de evento + transaction.id.</param>
public sealed record PaymentNotification(string EventId, string EventType, string Nonce, string? ChargeId);

/// <summary>Venta encontrada por su orden de cobro, con el comercio al que pertenece.</summary>
public sealed record SaleReference(string SaleId, string CommerceId);
