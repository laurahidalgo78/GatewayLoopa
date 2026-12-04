using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ApiGatewayPay.Core.Domain.Loopa;
using ApiGatewayPay.Core.Ports.Loopa;
using ApiGatewayPay.Core.Ports.Webhooks;
using ApiGatewayPay.Infrastructure.SuiteCrm;
using ApiGatewayPay.Infrastructure.Webhooks;
using Microsoft.Extensions.Options;

namespace ApiGatewayPay.Infrastructure.Invoicing;

/// <summary>Sin proveedor configurado (Loopa:Invoicing:Adapter=None): la emisión se rechaza antes de reservar número.</summary>
public sealed class UnavailableInvoicingProvider : ILoopaInvoicingProvider
{
    public bool IsAvailable => false;

    public Task<InvoiceSubmission> SubmitAsync(LoopaContext context, ElectronicInvoice invoice, CancellationToken ct) =>
        throw new InvalidOperationException("No hay proveedor de facturación electrónica configurado.");

    public Task<InvoiceSubmission?> GetSubmissionAsync(string commerceId, string transactionId, CancellationToken ct) =>
        Task.FromResult<InvoiceSubmission?>(null);

    public Task<InvoiceNotification> VerifyAndParseWebhookAsync(WebhookEnvelope envelope, CancellationToken ct) =>
        Task.FromException<InvoiceNotification>(new WebhookVerificationException("invoicing_unavailable"));
}

/// <summary>
/// SOLO DESARROLLO (Loopa:Invoicing:Adapter=Mock; EnvironmentGuard lo prohíbe en producción). Sustituye al proveedor
/// tecnológico mientras no haya contrato. Acepta toda factura con un CUFE determinista por número (SHA-384, como el real),
/// de modo que reintentar el mismo número da el mismo resultado. Marcas en el nombre del adquiriente:
/// <list type="bullet">
/// <item>"RECHAZO": la DIAN la rechaza.</item>
/// <item>"PENDIENTE": queda en Procesando y el resultado llega después por el aviso firmado a POST /api/v1/webhooks/facturacion
/// (lo envía quien prueba, con el id de transacción que quedó en proveedor_tx_id_c).</item>
/// </list>
/// Las URL de XML y PDF son ficticias (dominio .example).
/// </summary>
public sealed class SimulatedInvoicingProvider(WebhookVerifier verifier, IOptionsMonitor<LoopaOptions> options) : ILoopaInvoicingProvider
{
    private readonly ConcurrentDictionary<string, InvoiceSubmission> _results = new(StringComparer.Ordinal);

    public bool IsAvailable => true;

    public Task<InvoiceSubmission> SubmitAsync(LoopaContext context, ElectronicInvoice invoice, CancellationToken ct)
    {
        var cufe = Convert.ToHexStringLower(SHA384.HashData(Encoding.UTF8.GetBytes(
            $"{invoice.CommerceId}|{invoice.Resolution.ResolutionNumber}|{invoice.FullNumber}|{invoice.Totals.TotalMinor}|{invoice.Customer.IdNumber}|SIMULADO")));
        var transactionId = "sim-fe-" + cufe[..16];
        var name = invoice.Customer.Name;

        InvoiceSubmission result;
        if (name.Contains("RECHAZO", StringComparison.OrdinalIgnoreCase))
        {
            string[] messages = ["FAD06: Simulación de rechazo de la DIAN (adquiriente marcado RECHAZO)."];
            result = new InvoiceSubmission(InvoiceStatus.Rejected, null, null, null, transactionId, messages,
                JsonSerializer.Serialize(new { simulado = true, estado = "Rechazada", mensajes = messages }));
        }
        else
        {
            var baseUrl = $"https://facturacion.loopa.example/simulado/{invoice.CommerceId}/{invoice.FullNumber}";
            result = new InvoiceSubmission(InvoiceStatus.Accepted, cufe, baseUrl + ".xml", baseUrl + ".pdf", transactionId, [],
                JsonSerializer.Serialize(new { simulado = true, estado = "Aceptada", cufe }));
        }
        _results[transactionId] = result;

        return Task.FromResult(name.Contains("PENDIENTE", StringComparison.OrdinalIgnoreCase)
            ? new InvoiceSubmission(InvoiceStatus.Processing, null, null, null, transactionId, [],
                JsonSerializer.Serialize(new { simulado = true, estado = "Procesando" }))
            : result);
    }

    public Task<InvoiceSubmission?> GetSubmissionAsync(string commerceId, string transactionId, CancellationToken ct) =>
        Task.FromResult(_results.TryGetValue(transactionId, out var result) ? result : null);

    public async Task<InvoiceNotification> VerifyAndParseWebhookAsync(WebhookEnvelope envelope, CancellationToken ct)
    {
        var webhook = await TransactionWebhooks.VerifyAndParseAsync(verifier, options.CurrentValue.Invoicing.Webhooks, envelope, ct);
        return new InvoiceNotification(webhook.EventId, webhook.EventType, webhook.Nonce, webhook.TransactionId);
    }
}
