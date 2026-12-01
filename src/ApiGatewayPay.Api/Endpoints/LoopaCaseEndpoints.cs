using ApiGatewayPay.Api.Contracts;
using ApiGatewayPay.Api.Security;
using ApiGatewayPay.Core.Common;
using ApiGatewayPay.Core.UseCases.Loopa;

namespace ApiGatewayPay.Api.Endpoints;

/// <summary>Soporte (documento técnico §6).</summary>
public static class LoopaCaseEndpoints
{
    public static void MapLoopaCaseEndpoints(this IEndpointRouteBuilder app)
    {
        var casos = app.MapGroup("/api/v1/casos").WithTags("Loopa · Soporte").AddEndpointFilter<ValidationFilter>();
        casos.MapGet("/", List).RequireAuthorization(Policies.Scope(Scopes.CasosRead))
            .WithSummary("Casos de soporte del comercio, los más recientes primero (paginado)");
        casos.MapPost("/", Create).RequireAuthorization(Policies.Scope(Scopes.CasosWrite))
            .WithSummary("Crea un caso de soporte para el equipo de Loopa");
    }

    private static async Task<IResult> List(HttpContext http, LoopaCaseService service, int? pagina, int? limite, CancellationToken ct)
    {
        if (pagina is < 1 || limite is < 1 or > 100)
            throw AppException.Validation("invalid_paging", "pagina debe ser >= 1 y limite estar entre 1 y 100.");
        var page = await service.ListAsync(http.GetLoopaContext(), pagina ?? 1, limite ?? 20, ct);
        return TypedResults.Ok(new CasosResponse(page.Items.Select(CasoResponse.From).ToList(), page.Page, page.HasNext, page.TotalPages));
    }

    private static async Task<IResult> Create(CasoRequest body, HttpContext http, LoopaCaseService service, CancellationToken ct) =>
        TypedResults.Created((string?)null, CasoResponse.From(await service.CreateAsync(http.GetLoopaContext(), body.ToDraft(), ct)));
}
