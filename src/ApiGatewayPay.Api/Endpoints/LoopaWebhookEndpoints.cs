using System.Net;
using ApiGatewayPay.Api.Middleware;
using ApiGatewayPay.Core.Ports.Webhooks;
using ApiGatewayPay.Core.UseCases.Loopa;
using ApiGatewayPay.Infrastructure.SuiteCrm;
using Microsoft.Extensions.Options;

namespace ApiGatewayPay.Api.Endpoints;

/// <summary>
/// Gestor de webhooks (documento técnico §3.1): avisos de Openpay (§6) y del proveedor de facturación electrónica. Sin
/// usuario: la autenticidad la dan la firma, el timestamp, el nonce y (si se configura) la IP de origen de cada emisor.
/// Responden enseguida; el efecto se aplica en segundo plano desde la cola en Redis.
/// </summary>
public static class LoopaWebhookEndpoints
{
    public static void MapLoopaWebhookEndpoints(this IEndpointRouteBuilder app)
    {
        var webhooks = app.MapGroup("/api/v1/webhooks").AllowAnonymous().RequireRateLimiting("webhooks").WithTags("Loopa · Webhooks");
        webhooks.MapPost("/openpay", (HttpContext http, LoopaPaymentWebhookService service, IOptionsMonitor<LoopaOptions> options, CancellationToken ct) =>
                ReceiveAsync(http, options.CurrentValue.Payments.Webhooks.AllowedCidrs, service.IngestAsync, ct))
            .WithSummary("Receptor de notificaciones de la pasarela; el pago se confirma consultando la pasarela, no con el webhook");
        webhooks.MapPost("/facturacion", (HttpContext http, LoopaInvoiceWebhookService service, IOptionsMonitor<LoopaOptions> options, CancellationToken ct) =>
                ReceiveAsync(http, options.CurrentValue.Invoicing.Webhooks.AllowedCidrs, service.IngestAsync, ct))
            .WithSummary("Receptor de avisos del proveedor de facturación electrónica; el resultado de la DIAN se confirma consultando al proveedor");
    }

    private static async Task<IResult> ReceiveAsync(
        HttpContext http, List<string> allowedCidrs, Func<WebhookEnvelope, CancellationToken, Task<WebhookIngestResult>> ingest, CancellationToken ct)
    {
        var ip = http.Connection.RemoteIpAddress;
        if (ip is { IsIPv4MappedToIPv6: true }) ip = ip.MapToIPv4();
        if (allowedCidrs.Count > 0 && (ip is null || !allowedCidrs.Any(c => IPNetwork.Parse(c).Contains(ip))))
        {
            Infrastructure.Telemetry.AppMetrics.WebhookRejected("ip_not_allowed");
            await ProblemWriter.WriteAsync(http, 403, "webhook_rejected", "Origen no permitido.");
            return Results.Empty;
        }

        using var buffer = new MemoryStream();
        await http.Request.Body.CopyToAsync(buffer, ct); // limitado por Kestrel MaxRequestBodySize
        var headers = http.Request.Headers.ToDictionary(h => h.Key, h => h.Value.ToString(), StringComparer.OrdinalIgnoreCase);
        var result = await ingest(new WebhookEnvelope(headers, buffer.ToArray()), ct);
        return result == WebhookIngestResult.Accepted
            ? TypedResults.Accepted((string?)null, new { status = "accepted" })
            : TypedResults.Ok(new { status = "duplicate" });
    }
}
