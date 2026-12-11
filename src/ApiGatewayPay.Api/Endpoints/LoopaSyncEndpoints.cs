using ApiGatewayPay.Api.Contracts;
using ApiGatewayPay.Api.Security;
using ApiGatewayPay.Core.Common;
using ApiGatewayPay.Core.UseCases.Loopa;
using Microsoft.Extensions.Options;

namespace ApiGatewayPay.Api.Endpoints;

/// <summary>Sincronización offline (documento técnico §5.4 y §6).</summary>
public static class LoopaSyncEndpoints
{
    public static void MapLoopaSyncEndpoints(this IEndpointRouteBuilder app)
    {
        var sync = app.MapGroup("/api/v1/sync").WithTags("Loopa · Sincronización").AddEndpointFilter<ValidationFilter>();
        sync.MapPost("/offline-batch", SyncOfflineBatch)
            .RequireAuthorization(Policies.Scope(Scopes.SyncOffline)).RequireRateLimiting("money")
            .WithSummary("Sincroniza en lote las ventas hechas sin conexión, idempotente por uuidOffline; devuelve un resultado por venta");
    }

    private static async Task<IResult> SyncOfflineBatch(OfflineBatchRequest body, HttpContext http, LoopaOfflineSyncService service,
        IOptionsMonitor<LoopaSyncOptions> options, CancellationToken ct)
    {
        var ventas = body.Ventas!;
        var max = options.CurrentValue.MaxBatchSize;
        if (ventas.Count > max) throw AppException.Validation("batch_too_large", $"El lote admite hasta {max} ventas.");

        // Una venta mal formada se rechaza sola: no debe impedir que se sincronicen las demás.
        var parsed = ventas.Select(VentaOfflineRequest.Parse).ToList();
        var synced = await service.SyncAsync(http.GetLoopaContext(), parsed.Where(p => p.Command is not null).Select(p => p.Command!).ToList(), ct);

        var results = new List<VentaSyncResponse>(parsed.Count);
        var next = 0;
        for (var i = 0; i < parsed.Count; i++)
            results.Add(parsed[i].Command is null ? VentaSyncResponse.Invalid(i, parsed[i].Uuid, parsed[i].InvalidFields) : VentaSyncResponse.From(i, synced[next++]));
        return TypedResults.Ok(OfflineBatchResponse.From(results));
    }
}
