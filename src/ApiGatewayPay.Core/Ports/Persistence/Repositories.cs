namespace ApiGatewayPay.Core.Ports.Persistence;

/// <summary>Confirma atómicamente todos los cambios de la operación (bandeja de webhooks + cola de trabajos).</summary>
public interface IUnitOfWork
{
    Task SaveChangesAsync(CancellationToken ct);
}

/// <summary>Violación de clave única (p. ej. el mismo evento recibido dos veces a la vez).</summary>
public class DuplicateKeyException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Otro proceso modificó el registro (concurrencia optimista).</summary>
public class ConcurrencyConflictException(string message, Exception? inner = null) : Exception(message, inner);

/// <param name="Reference">Recurso al que se refiere el evento (en Openpay, el id del cargo).</param>
public sealed record WebhookInboxItem(Guid Id, string Provider, string EventId, string EventType, string? Reference, DateTime ReceivedAt);

public interface IWebhookInbox
{
    /// <summary>Registra el nonce; false si ya fue usado dentro de la ventana (replay).</summary>
    Task<bool> TryRegisterNonceAsync(string provider, string nonce, DateTime expiresAt, CancellationToken ct);

    Task<bool> ExistsAsync(string provider, string eventId, CancellationToken ct);

    void Add(WebhookInboxItem item);

    Task<WebhookInboxItem?> GetAsync(Guid id, CancellationToken ct);

    Task MarkProcessedAsync(Guid id, string result, CancellationToken ct);
}
