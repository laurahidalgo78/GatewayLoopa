using ApiGatewayPay.Api.Contracts;
using ApiGatewayPay.Api.Security;
using ApiGatewayPay.Core.Common;
using ApiGatewayPay.Core.UseCases.Loopa;
using Microsoft.AspNetCore.Mvc;

namespace ApiGatewayPay.Api.Endpoints;

/// <summary>Ventas, POS y cobros QR (documento técnico §6).</summary>
public static class LoopaSaleEndpoints
{
    public static void MapLoopaSaleEndpoints(this IEndpointRouteBuilder app)
    {
        var ventas = app.MapGroup("/api/v1/ventas").WithTags("Loopa · Ventas").AddEndpointFilter<ValidationFilter>();
        ventas.MapPost("/", Create)
            .RequireAuthorization(Policies.Scope(Scopes.VentasWrite)).RequireRateLimiting("money")
            .WithSummary("Registra una venta: manual (nace pagada con su ingreso) o QR Bre-B (pendiente, con el QR de cobro). Requiere Idempotency-Key");
        ventas.MapGet("/{id}/estado", GetState)
            .RequireAuthorization(Policies.Scope(Scopes.VentasRead))
            .WithSummary("Estado de pago de una venta (polling de respaldo de la confirmación)");
    }

    private static async Task<IResult> Create(VentaRequest body, [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
        HttpContext http, LoopaSaleService service, CancellationToken ct)
    {
        if (!Patterns.IsValidIdempotencyKey(idempotencyKey))
            throw AppException.Validation("invalid_idempotency_key", "Idempotency-Key es obligatoria (16-64 caracteres [A-Za-z0-9_-]); se recomienda un UUID generado en el dispositivo.");
        var (result, replayed) = await service.CreateAsync(http.GetLoopaContext(), body.ToCommand(idempotencyKey!), ct);
        if (replayed) http.Response.Headers["Idempotent-Replayed"] = "true";
        return TypedResults.Created((string?)null, VentaResponse.From(result));
    }

    private static async Task<IResult> GetState(string id, HttpContext http, LoopaSaleService service, CancellationToken ct) =>
        TypedResults.Ok(VentaEstadoResponse.From(await service.GetStateAsync(http.GetLoopaContext(), id, ct)));
}
