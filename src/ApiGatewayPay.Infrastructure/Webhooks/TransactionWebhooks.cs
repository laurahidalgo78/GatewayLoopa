using System.Text.Json;
using System.Text.RegularExpressions;
using ApiGatewayPay.Core.Ports.Webhooks;

namespace ApiGatewayPay.Infrastructure.Webhooks;

/// <summary>Aviso firmado ya verificado: tipo de evento, nonce e id de la transacción a la que se refiere.</summary>
public sealed record TransactionWebhook(string EventType, string Nonce, string TransactionId)
{
    /// <summary>Deduplicación por evento + transacción: dos eventos distintos de la misma transacción se registran ambos.</summary>
    public string EventId => $"{EventType}:{TransactionId}";
}

/// <summary>
/// Avisos con la forma {"type":"recurso.evento","transaction":{"id":"…"}}: la de Openpay y, hasta tener el contrato del
/// proveedor de facturación, también la suya. Primero se verifica la firma; después se valida el contenido.
/// </summary>
public static partial class TransactionWebhooks
{
    public static async Task<TransactionWebhook> VerifyAndParseAsync(
        WebhookVerifier verifier, WebhookSecurityOptions options, WebhookEnvelope envelope, CancellationToken ct)
    {
        var (_, nonce) = await verifier.VerifyAsync(envelope, options, ct);
        try
        {
            using var document = JsonDocument.Parse(envelope.Body, new JsonDocumentOptions { MaxDepth = 16 });
            var type = document.RootElement.GetProperty("type").GetString();
            var transactionId = document.RootElement.GetProperty("transaction").GetProperty("id").GetString();
            if (type is null || !EventType().IsMatch(type) || transactionId is null || !TransactionId().IsMatch(transactionId))
                throw new WebhookVerificationException("invalid_payload");
            return new TransactionWebhook(type, nonce, transactionId);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            throw new WebhookVerificationException("invalid_payload");
        }
    }

    [GeneratedRegex("^[a-z_]{1,32}\\.[a-z_]{1,32}$")]
    private static partial Regex EventType();

    [GeneratedRegex("^[A-Za-z0-9_-]{1,64}$")]
    private static partial Regex TransactionId();
}
