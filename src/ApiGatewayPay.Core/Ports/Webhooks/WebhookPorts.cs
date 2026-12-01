namespace ApiGatewayPay.Core.Ports.Webhooks;

/// <summary>Webhook recibido tal cual: cabeceras y cuerpo sin interpretar (la firma se verifica sobre los bytes exactos).</summary>
public sealed record WebhookEnvelope(IReadOnlyDictionary<string, string> Headers, byte[] Body);

public enum WebhookIngestResult { Accepted, Duplicate }

/// <summary>Webhook no auténtico (firma, timestamp, nonce o contenido inválidos).</summary>
public class WebhookVerificationException(string reason) : Exception(reason)
{
    public string Reason { get; } = reason;
}

/// <summary>Verificación de un emisor de webhooks: firma sobre "{timestamp}.{nonce}.{cuerpo}", tolerancia y rangos IP.</summary>
public sealed class WebhookSecurityOptions
{
    public int ToleranceSeconds { get; set; } = 300;
    /// <summary>Rangos CIDR desde los que el emisor envía webhooks. Vacío = no se filtra por IP.</summary>
    public List<string> AllowedCidrs { get; set; } = [];
    public string SignatureHeader { get; set; } = "X-Loopa-Signature";
    public string TimestampHeader { get; set; } = "X-Loopa-Timestamp";
    public string NonceHeader { get; set; } = "X-Loopa-Nonce";
    /// <summary>HmacSha256 (secreto compartido) | RsaSha256 | EcdsaSha256 (clave pública del emisor en PEM).</summary>
    public string Algorithm { get; set; } = "HmacSha256";
    /// <summary>Secreto HMAC o clave pública PEM del emisor, según el algoritmo.</summary>
    public string SecretName { get; set; } = "openpay/webhook-secret";
}
