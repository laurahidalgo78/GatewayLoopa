using ApiGatewayPay.Core.Domain.Loopa;
using ApiGatewayPay.Core.Ports.Webhooks;

namespace ApiGatewayPay.Core.Ports.Loopa;

/// <summary>Facturación electrónica en el backend: adquirientes (Contacts) y LP_FacturacionElectronica del comercio.</summary>
public interface ILoopaInvoiceGateway
{
    /// <summary>Adquiriente del comercio con esa identificación, actualizado con los datos fiscales recibidos; si no existe, lo crea.</summary>
    Task<string> UpsertCustomerAsync(LoopaContext context, InvoiceCustomer customer, CancellationToken ct);

    /// <summary>Crea la factura en estado Procesando, vinculada a la venta y al adquiriente.</summary>
    Task<string> CreateAsync(LoopaContext context, string saleId, string customerId, ElectronicInvoice invoice, CancellationToken ct);

    /// <summary>Reintento de una factura rechazada o sin respuesta: vuelve a Procesando con el adquiriente corregido.</summary>
    Task RetryAsync(LoopaContext context, string invoiceId, string customerId, CancellationToken ct);

    Task RecordSubmissionAsync(LoopaContext context, string invoiceId, InvoiceSubmission submission, CancellationToken ct);

    /// <returns>null si no existe o es de otro comercio.</returns>
    Task<InvoiceRecord?> GetAsync(LoopaContext context, string invoiceId, CancellationToken ct);

    /// <summary>Con la cuenta de servicio (aviso del proveedor, sin usuario).</summary>
    /// <returns>null si ninguna factura, o más de una, tiene ese id de transacción.</returns>
    Task<InvoiceReference?> FindByProviderTransactionAsync(string transactionId, CancellationToken ct);
}

/// <summary>Proveedor tecnológico de facturación electrónica ante la DIAN (documento técnico §4.2.5 y §5.3).</summary>
public interface ILoopaInvoicingProvider
{
    bool IsAvailable { get; }

    /// <summary>
    /// Timbra la factura. Debe ser idempotente por número (prefijo + consecutivo): un reintento del mismo número devuelve el
    /// mismo resultado en lugar de emitir otra factura.
    /// </summary>
    Task<InvoiceSubmission> SubmitAsync(LoopaContext context, ElectronicInvoice invoice, CancellationToken ct);

    /// <summary>Consulta autenticada del resultado de una factura. Es la fuente de verdad: el aviso solo la dispara.</summary>
    /// <returns>null si el proveedor no conoce esa transacción.</returns>
    Task<InvoiceSubmission?> GetSubmissionAsync(string commerceId, string transactionId, CancellationToken ct);

    /// <summary>Verifica la autenticidad del aviso (firma, timestamp, nonce) y lo interpreta.</summary>
    /// <exception cref="WebhookVerificationException">Aviso no auténtico o mal formado.</exception>
    Task<InvoiceNotification> VerifyAndParseWebhookAsync(WebhookEnvelope envelope, CancellationToken ct);
}

public enum InvoiceReservationStatus
{
    Processing,
    Accepted,
    Rejected,
}

/// <param name="Existing">true si la venta ya tenía número (reintento o petición concurrente).</param>
public sealed record InvoiceReservation(long Number, string? InvoiceId, InvoiceReservationStatus Status, DateTime StartedAt, bool Existing);

/// <summary>
/// Numeración local de facturas: una sola factura por venta y un número por factura dentro del rango de la resolución, aun
/// con peticiones concurrentes. El backend no puede garantizarlo (no tiene contadores atómicos).
/// </summary>
public interface ILoopaInvoiceStore
{
    /// <returns>La reserva (nueva o existente) o null si el rango de la resolución está agotado.</returns>
    Task<InvoiceReservation?> ReserveAsync(string commerceId, string saleId, InvoiceResolution resolution, CancellationToken ct);

    /// <summary>Retoma una reserva rechazada o abandonada (mismo número). false si otra petición la retomó.</summary>
    Task<bool> TryResumeAsync(string commerceId, string saleId, InvoiceReservation current, CancellationToken ct);

    Task SetInvoiceIdAsync(string commerceId, string saleId, string invoiceId, CancellationToken ct);

    Task SetStatusAsync(string commerceId, string saleId, InvoiceReservationStatus status, CancellationToken ct);
}
