namespace ApiGatewayPay.Infrastructure.Persistence;

public enum JobStatus { Pending, Processing, Done, Dead }

public sealed class JobEntity
{
    public Guid Id { get; set; }
    public string Type { get; set; } = default!;
    public string Payload { get; set; } = default!;
    public JobStatus Status { get; set; }
    public int Attempts { get; set; }
    public DateTime AvailableAt { get; set; }
    public DateTime? LockedUntil { get; set; }
    public string? LockedBy { get; set; }
    public string? LastError { get; set; }
    public string CorrelationId { get; set; } = default!;
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}

public sealed class WebhookInboxEntity
{
    public Guid Id { get; set; }
    public string Provider { get; set; } = default!;
    public string EventId { get; set; } = default!;
    public string EventType { get; set; } = default!;
    /// <summary>Recurso al que se refiere el evento (en Openpay, el id del cargo).</summary>
    public string? Reference { get; set; }
    public DateTime ReceivedAt { get; set; }
    public DateTime? ProcessedAt { get; set; }
    public string? Result { get; set; }
}

public sealed class WebhookNonceEntity
{
    public string Provider { get; set; } = default!;
    public string Nonce { get; set; } = default!;
    public DateTime ExpiresAt { get; set; }
}

public sealed class RefreshTokenEntity
{
    public Guid Id { get; set; }
    public string TokenHash { get; set; } = default!;
    public Guid FamilyId { get; set; }
    public string Subject { get; set; } = default!;
    public string TenantId { get; set; } = default!;
    public string Scopes { get; set; } = default!;
    public string Amr { get; set; } = default!;
    public string Acr { get; set; } = default!;
    public DateTime AuthTime { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime ExpiresAt { get; set; }
    public DateTime FamilyExpiresAt { get; set; }
    public DateTime? UsedAt { get; set; }
    public DateTime? RevokedAt { get; set; }
}

/// <summary>Sesión de un usuario de Loopa. Id = familia de refresh tokens del gateway (sid en el JWT).</summary>
public sealed class LoopaSessionEntity
{
    public Guid Id { get; set; }
    public string UserId { get; set; } = default!;
    public string CommerceId { get; set; } = default!;
    public string SecurityGroupId { get; set; } = default!;
    public string Role { get; set; } = default!;
    /// <summary>Scopes separados por espacio.</summary>
    public string Scopes { get; set; } = default!;
    /// <summary>Tokens del backend cifrados (AES-GCM) por el adaptador. Vacío una vez revocada la sesión.</summary>
    public string BackendCredential { get; set; } = default!;
    public long CredentialVersion { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime ExpiresAt { get; set; }
    public DateTime? RevokedAt { get; set; }
}

/// <summary>Reserva de Idempotency-Key de una venta de Loopa: una sola venta por (comercio, clave).</summary>
public sealed class LoopaSaleRequestEntity
{
    public string CommerceId { get; set; } = default!;
    public string IdempotencyKey { get; set; } = default!;
    public string RequestHash { get; set; } = default!;
    /// <summary>Processing | Completed | NeedsReview</summary>
    public string Status { get; set; } = default!;
    public string? SaleId { get; set; }
    /// <summary>Resultado (JSON) para responder igual a un reintento.</summary>
    public string? ResultJson { get; set; }
    public DateTime StartedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}

/// <summary>Número de factura electrónica reservado para una venta de Loopa: una factura por venta, un número por factura.</summary>
public sealed class LoopaInvoiceEntity
{
    public string CommerceId { get; set; } = default!;
    public string SaleId { get; set; } = default!;
    public string Prefix { get; set; } = default!;
    public long Number { get; set; }
    public string ResolutionNumber { get; set; } = default!;
    /// <summary>Id de LP_FacturacionElectronica, una vez creada.</summary>
    public string? InvoiceId { get; set; }
    /// <summary>Processing | Accepted | Rejected</summary>
    public string Status { get; set; } = default!;
    public DateTime StartedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}
