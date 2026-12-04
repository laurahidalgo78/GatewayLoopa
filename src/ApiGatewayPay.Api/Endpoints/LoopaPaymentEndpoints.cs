using ApiGatewayPay.Api.Contracts;
using ApiGatewayPay.Api.Security;
using ApiGatewayPay.Core.Common;
using ApiGatewayPay.Core.Domain.Loopa;
using ApiGatewayPay.Core.UseCases.Loopa;
using Microsoft.AspNetCore.Mvc;

namespace ApiGatewayPay.Api.Endpoints;

/// <summary>Tesorería (documento técnico §6). El webhook de la pasarela está en <see cref="LoopaWebhookEndpoints"/>.</summary>
public static class LoopaPaymentEndpoints
{
    public static void MapLoopaPaymentEndpoints(this IEndpointRouteBuilder app)
    {
        var pagos = app.MapGroup("/api/v1/pagos").WithTags("Loopa · Tesorería").AddEndpointFilter<ValidationFilter>();
        pagos.MapGet("/", List).RequireAuthorization(Policies.Scope(Scopes.PagosRead))
            .WithSummary("Movimientos del comercio (ingresos, egresos, transferencias de pasarela)");
        pagos.MapPost("/", Register).RequireAuthorization(Policies.Scope(Scopes.PagosWrite)).RequireRateLimiting("money")
            .WithSummary("Registra un egreso o una transferencia de pasarela (requiere Idempotency-Key)");
    }

    private static async Task<IResult> List(HttpContext http, LoopaTreasuryService service, string? tipo, DateTimeOffset? desde, DateTimeOffset? hasta,
        int? pagina, int? limite, CancellationToken ct)
    {
        if (pagina is < 1 || limite is < 1 or > 100)
            throw AppException.Validation("invalid_paging", "pagina debe ser >= 1 y limite estar entre 1 y 100.");
        TreasuryType? type = null;
        if (tipo is not null)
            type = TreasuryApiValues.Types.TryGetValue(tipo, out var t) ? t : throw AppException.Validation("invalid_type", "tipo: ingreso, egreso o transferencia_pasarela.");
        var page = await service.ListAsync(http.GetLoopaContext(), new TreasuryFilter(type, desde?.UtcDateTime, hasta?.UtcDateTime), pagina ?? 1, limite ?? 50, ct);
        return TypedResults.Ok(new PagosResponse(page.Items.Select(PagoResponse.From).ToList(), page.Page, page.HasNext, page.TotalPages));
    }

    private static async Task<IResult> Register(PagoRequest body, [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
        HttpContext http, LoopaTreasuryService service, CancellationToken ct)
    {
        if (!Patterns.IsValidIdempotencyKey(idempotencyKey))
            throw AppException.Validation("invalid_idempotency_key", "Idempotency-Key es obligatoria (16-64 caracteres [A-Za-z0-9_-]).");
        var (movement, replayed) = await service.RegisterAsync(http.GetLoopaContext(), body.ToCommand(idempotencyKey!), ct);
        if (replayed) http.Response.Headers["Idempotent-Replayed"] = "true";
        return TypedResults.Created((string?)null, PagoResponse.From(movement));
    }
}
