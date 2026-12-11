using System.ComponentModel.DataAnnotations;
using ApiGatewayPay.Api.Security;
using ApiGatewayPay.Core.Common;
using ApiGatewayPay.Infrastructure.SuiteCrm;

namespace ApiGatewayPay.Api.Endpoints;

public sealed record ClienteUpsertRequest
{
    [StringLength(16), RegularExpression("^(CC|NIT|CE|cc|nit|ce)$")] public string TipoIdentificacion { get; init; } = "CC";
    [Required, StringLength(32, MinimumLength = 3)] public string NumeroIdentificacion { get; init; } = default!;
    [StringLength(4)] public string? DigitoVerificacion { get; init; }
    [Required, StringLength(120, MinimumLength = 1)] public string Nombre { get; init; } = default!;
    [StringLength(120)] public string? Apellido { get; init; }
    [EmailAddress, StringLength(180)] public string? Email { get; init; }
    [StringLength(40)] public string? Telefono { get; init; }
    [StringLength(200)] public string? Direccion { get; init; }
    [StringLength(100)] public string? Ciudad { get; init; }
    [StringLength(40)] public string RegimenTributario { get; init; } = "no_responsable_iva";
    public bool Fidelizado { get; init; }
    public bool EsConsumidorFinal { get; init; }

    public ClienteUpsertCommand ToCommand() => new(
        TipoIdentificacion,
        NumeroIdentificacion,
        DigitoVerificacion,
        Nombre,
        Apellido,
        Email,
        Telefono,
        Direccion,
        Ciudad,
        RegimenTributario,
        Fidelizado,
        EsConsumidorFinal);
}

public sealed record PublicClienteUpdateRequest
{
    [StringLength(16), RegularExpression("^(CC|NIT|CE|cc|nit|ce)$")] public string TipoIdentificacion { get; init; } = "CC";
    [StringLength(4)] public string? DigitoVerificacion { get; init; }
    [Required, StringLength(120, MinimumLength = 1)] public string Nombre { get; init; } = default!;
    [StringLength(120)] public string? Apellido { get; init; }
    [EmailAddress, StringLength(180)] public string? Email { get; init; }
    [StringLength(40)] public string? Telefono { get; init; }
    [StringLength(200)] public string? Direccion { get; init; }
    [StringLength(100)] public string? Ciudad { get; init; }
    [StringLength(40)] public string RegimenTributario { get; init; } = "no_responsable_iva";
    public bool Fidelizado { get; init; }

    public ClienteUpsertCommand ToCommand(string documento) => new(
        TipoIdentificacion,
        documento,
        DigitoVerificacion,
        Nombre,
        Apellido,
        Email,
        Telefono,
        Direccion,
        Ciudad,
        RegimenTributario,
        Fidelizado,
        false);
}

public sealed record VentaAttachClienteRequest
{
    [StringLength(64)] public string? ClienteId { get; init; }
    public ClienteUpsertRequest? Cliente { get; init; }
}

/// <summary>
/// Endpoints de Clientes (CRM + Fidelización), Reportería, Asociación Venta-Cliente
/// y Portal Público sin login (consulta por cédula, actualización paso a paso y catálogo de comercios).
/// </summary>
public static class LoopaPortalAndCrmEndpoints
{
    public static void MapLoopaPortalAndCrmEndpoints(this IEndpointRouteBuilder app)
    {
        var clientes = app.MapGroup("/api/v1/clientes").WithTags("Loopa · Clientes").AddEndpointFilter<Contracts.ValidationFilter>();
        clientes.MapGet("/", ListClientes).RequireAuthorization(Policies.Scope(Scopes.VentasRead));
        clientes.MapPost("/", CreateOrUpdateCliente).RequireAuthorization(Policies.Scope(Scopes.VentasWrite));
        clientes.MapPut("/{id}", UpdateCliente).RequireAuthorization(Policies.Scope(Scopes.VentasWrite));
        clientes.MapGet("/{id}/ventas", GetClienteVentas).RequireAuthorization(Policies.Scope(Scopes.VentasRead));

        app.MapGroup("/api/v1/ventas").WithTags("Loopa · Ventas").AddEndpointFilter<Contracts.ValidationFilter>()
            .MapPost("/{id}/cliente", AttachClienteToVenta)
            .RequireAuthorization(Policies.Scope(Scopes.VentasWrite));

        app.MapGroup("/api/v1/reportes").WithTags("Loopa · Reportería")
            .MapGet("/resumen", GetReportResumen)
            .RequireAuthorization(Policies.Scope(Scopes.VentasRead));

        var pub = app.MapGroup("/api/public/v1").WithTags("Loopa · Público").AllowAnonymous().RequireRateLimiting("public")
            .AddEndpointFilter<Contracts.ValidationFilter>();
        pub.MapGet("/clientes/{documento}", GetPublicClient);
        pub.MapPut("/clientes/{documento}", UpdatePublicClient);
        pub.MapGet("/comercios", ListPublicComercios);
    }

    private static async Task<IResult> ListClientes(HttpContext http, SuiteCrmCustomerService service, string? q, CancellationToken ct) =>
        TypedResults.Ok(new { items = await service.ListClientesAsync(http.GetLoopaContext(), q, ct) });

    private static async Task<IResult> CreateOrUpdateCliente(ClienteUpsertRequest body, HttpContext http, SuiteCrmCustomerService service, CancellationToken ct) =>
        TypedResults.Ok(await service.UpsertClienteAsync(http.GetLoopaContext(), body.ToCommand(), null, ct));

    private static async Task<IResult> UpdateCliente(string id, ClienteUpsertRequest body, HttpContext http, SuiteCrmCustomerService service, CancellationToken ct) =>
        TypedResults.Ok(await service.UpsertClienteAsync(http.GetLoopaContext(), body.ToCommand(), id, ct));

    private static async Task<IResult> GetClienteVentas(string id, HttpContext http, SuiteCrmCustomerService service, CancellationToken ct) =>
        TypedResults.Ok(await service.GetClienteDetailAsync(http.GetLoopaContext(), id, ct));

    private static async Task<IResult> AttachClienteToVenta(string id, VentaAttachClienteRequest body, HttpContext http, SuiteCrmCustomerService service, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(body.ClienteId) && body.Cliente is null)
            throw AppException.Validation("client_required", "Indica clienteId o datos del cliente.");
        var linked = await service.AttachClienteToVentaAsync(http.GetLoopaContext(), id, body.ClienteId, body.Cliente?.ToCommand(), ct);
        return TypedResults.Ok(linked);
    }

    private static async Task<IResult> GetReportResumen(HttpContext http, SuiteCrmCustomerService service, CancellationToken ct) =>
        TypedResults.Ok(await service.GetReportResumenAsync(http.GetLoopaContext(), ct));

    private static async Task<IResult> GetPublicClient(string documento, SuiteCrmCustomerService service, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(documento) || documento.Trim().Length < 3)
            throw AppException.Validation("invalid_document", "Ingresa un número de documento válido.");
        return TypedResults.Ok(await service.FindPublicClientByDocumentAsync(documento, ct));
    }

    private static async Task<IResult> UpdatePublicClient(string documento, PublicClienteUpdateRequest body, SuiteCrmCustomerService service, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(documento) || documento.Trim().Length < 3)
            throw AppException.Validation("invalid_document", "Ingresa un número de documento válido.");
        return TypedResults.Ok(await service.UpdatePublicClientByDocumentAsync(documento, body.ToCommand(documento), ct));
    }

    private static async Task<IResult> ListPublicComercios(SuiteCrmCustomerService service, CancellationToken ct) =>
        TypedResults.Ok(new { items = await service.ListPublicComerciosAsync(ct) });
}
