using ApiGatewayPay.Api.Contracts;
using ApiGatewayPay.Api.Security;
using ApiGatewayPay.Core.Common;
using ApiGatewayPay.Core.UseCases.Loopa;
using Microsoft.Extensions.Options;

namespace ApiGatewayPay.Api.Endpoints;

/// <summary>Catálogo y perfil público (documento técnico §6).</summary>
public static class LoopaCatalogEndpoints
{
    public static void MapLoopaCatalogEndpoints(this IEndpointRouteBuilder app)
    {
        var productos = app.MapGroup("/api/v1/productos").WithTags("Loopa · Productos").AddEndpointFilter<ValidationFilter>();
        productos.MapGet("/", List).RequireAuthorization(Policies.Scope(Scopes.ProductosRead))
            .WithSummary("Productos del comercio (paginado; filtro opcional por activo)");
        productos.MapPost("/", Create).RequireAuthorization(Policies.Scope(Scopes.ProductosWrite))
            .WithSummary("Crea un producto en el catálogo del comercio");
        productos.MapPut("/{id}", Update).RequireAuthorization(Policies.Scope(Scopes.ProductosWrite))
            .WithSummary("Reemplaza un producto del comercio (para retirarlo: activo = false)");

        app.MapGroup("/api/public/v1").WithTags("Loopa · Público").AllowAnonymous().RequireRateLimiting("public")
            .MapGet("/perfil/{slug}", GetPublicProfile)
            .WithSummary("Micrositio público del comercio (sin autenticación)");
    }

    private static async Task<IResult> List(HttpContext http, LoopaProductService service, IOptionsMonitor<AuthOptions> auth,
        int? pagina, int? limite, bool? activo, CancellationToken ct)
    {
        if (pagina is < 1 || limite is < 1 or > 100)
            throw AppException.Validation("invalid_paging", "pagina debe ser >= 1 y limite estar entre 1 y 100.");
        var page = await service.ListAsync(http.GetLoopaContext(), pagina ?? 1, limite ?? 50, activo, ct);
        var includeCost = CanEditCatalog(http, auth);
        return TypedResults.Ok(new ProductosResponse(page.Items.Select(p => ProductoResponse.From(p, includeCost)).ToList(),
            page.Page, page.HasNext, page.TotalPages));
    }

    private static async Task<IResult> Create(ProductoRequest body, HttpContext http, LoopaProductService service, CancellationToken ct)
    {
        var product = await service.CreateAsync(http.GetLoopaContext(), body.ToDraft(), ct);
        return TypedResults.Created((string?)null, ProductoResponse.From(product, includeCost: true));
    }

    private static async Task<IResult> Update(string id, ProductoRequest body, HttpContext http, LoopaProductService service, CancellationToken ct) =>
        TypedResults.Ok(ProductoResponse.From(await service.UpdateAsync(http.GetLoopaContext(), id, body.ToDraft(), ct), includeCost: true));

    private static async Task<IResult> GetPublicProfile(string slug, LoopaPublicProfileService service, CancellationToken ct) =>
        TypedResults.Ok(PerfilPublicoResponse.From(await service.GetAsync(slug, ct)));

    private static bool CanEditCatalog(HttpContext http, IOptionsMonitor<AuthOptions> auth) =>
        http.User.GetScopes(auth.CurrentValue.Claims.Scope).Contains(Scopes.ProductosWrite);
}
