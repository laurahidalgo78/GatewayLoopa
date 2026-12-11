using ApiGatewayPay.Api.Contracts;
using ApiGatewayPay.Api.Security;
using ApiGatewayPay.Core.Common;
using ApiGatewayPay.Core.Domain.Loopa;
using ApiGatewayPay.Core.UseCases.Loopa;
using ApiGatewayPay.Infrastructure.SuiteCrm;
using Microsoft.AspNetCore.Mvc;

namespace ApiGatewayPay.Api.Endpoints;

/// <summary>Ventas, POS y cobros QR (documento técnico §6).</summary>
public static class LoopaSaleEndpoints
{
    public static void MapLoopaSaleEndpoints(this IEndpointRouteBuilder app)
    {
        var ventas = app.MapGroup("/api/v1/ventas").WithTags("Loopa · Ventas").AddEndpointFilter<ValidationFilter>();
        ventas.MapGet("/", List)
            .RequireAuthorization(Policies.Scope(Scopes.VentasRead))
            .WithSummary("Ventas del comercio, las más recientes primero (paginado; filtros opcionales por estado, tipoPago y codigo)");
        ventas.MapPost("/", Create)
            .RequireAuthorization(Policies.Scope(Scopes.VentasWrite)).RequireRateLimiting("money")
            .WithSummary("Registra una venta: manual (nace pagada con su ingreso) o QR Bre-B (pendiente, con el QR de cobro). Requiere Idempotency-Key");
        ventas.MapGet("/{id}", Get)
            .RequireAuthorization(Policies.Scope(Scopes.VentasRead))
            .WithSummary("Detalle de una venta del comercio con sus ítems");
        ventas.MapPatch("/{id}", Update)
            .RequireAuthorization(Policies.Scope(Scopes.VentasWrite)).RequireRateLimiting("money")
            .WithSummary("Cambia el código o el estado de pago de una venta (una venta QR Bre-B solo pasa a pagada con la confirmación de la pasarela)");
        ventas.MapDelete("/{id}", Delete)
            .RequireAuthorization(Policies.Scope(Scopes.VentasWrite)).RequireRateLimiting("money")
            .WithSummary("Elimina una venta del comercio (SuiteCRM la marca como eliminada; sus ítems e ingresos se conservan)");
        ventas.MapGet("/{id}/estado", GetState)
            .RequireAuthorization(Policies.Scope(Scopes.VentasRead))
            .WithSummary("Estado de pago de una venta (polling de respaldo de la confirmación)");
        ventas.MapPost("/{id}/facturar-electronica", Invoice)
            .RequireAuthorization(Policies.Scope(Scopes.FacturacionEmitir)).RequireRateLimiting("money")
            .WithSummary("Emite la factura electrónica DIAN de una venta pagada y devuelve CUFE y PDF");
    }

    private static async Task<IResult> Invoice(string id, FacturaRequest body, HttpContext http, LoopaInvoiceService service, CancellationToken ct)
    {
        var (invoice, replayed) = await service.IssueAsync(http.GetLoopaContext(), id, body.ToCustomer(), ct);
        if (replayed)
        {
            http.Response.Headers["Idempotent-Replayed"] = "true";
            return TypedResults.Ok(FacturaResponse.From(invoice));
        }
        // Procesando: el proveedor aún no responde; la app puede reintentar la misma petición (mismo número).
        return invoice.Status == Core.Domain.Loopa.InvoiceStatus.Processing
            ? TypedResults.Accepted((string?)null, FacturaResponse.From(invoice))
            : TypedResults.Created((string?)null, FacturaResponse.From(invoice));
    }

    private static async Task<IResult> Create(VentaRequest body, [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
        HttpContext http, LoopaSaleService service, SuiteCrmCustomerService customers, CancellationToken ct)
    {
        if (!Patterns.IsValidIdempotencyKey(idempotencyKey))
            throw AppException.Validation("invalid_idempotency_key", "Idempotency-Key es obligatoria (16-64 caracteres [A-Za-z0-9_-]); se recomienda un UUID generado en el dispositivo.");
        var context = http.GetLoopaContext();
        var (result, replayed) = await service.CreateAsync(context, body.ToCommand(idempotencyKey!), ct);
        string? clienteId = null;
        string? clienteNombre = null;
        if (!replayed && (!string.IsNullOrWhiteSpace(body.ClienteId) || body.Cliente is not null))
        {
            var linked = await customers.AttachClienteToVentaAsync(context, result.SaleId, body.ClienteId, body.Cliente?.ToCommand(), ct);
            clienteId = linked.Id;
            clienteNombre = linked.NombreCompleto;
        }
        if (replayed) http.Response.Headers["Idempotent-Replayed"] = "true";
        return TypedResults.Created((string?)null, VentaResponse.From(result, clienteId, clienteNombre));
    }

    private static async Task<IResult> GetState(string id, HttpContext http, LoopaSaleService service, CancellationToken ct) =>
        TypedResults.Ok(VentaEstadoResponse.From(await service.GetStateAsync(http.GetLoopaContext(), id, ct)));

    private static async Task<IResult> List(HttpContext http, LoopaSaleService service, string? estado, string? tipoPago, string? codigo,
        int? pagina, int? limite, CancellationToken ct)
    {
        if (pagina is < 1 || limite is < 1 or > 100)
            throw AppException.Validation("invalid_paging", "pagina debe ser >= 1 y limite estar entre 1 y 100.");
        SaleStatus? status = null;
        if (estado is not null)
            status = SaleApiValues.Statuses.TryGetValue(estado, out var s) ? s : throw AppException.Validation("invalid_status", "estado: pendiente, pagado, fallido, expirado o anulado.");
        SalePaymentMethod? method = null;
        if (tipoPago is not null)
            method = SaleApiValues.Methods.TryGetValue(tipoPago, out var m) ? m : throw AppException.Validation("invalid_payment_type", "tipoPago: qr_breb, nequi, daviplata, efectivo o transferencia.");
        if (codigo is { Length: > 150 }) throw AppException.Validation("invalid_code", "codigo admite hasta 150 caracteres.");

        var page = await service.ListAsync(http.GetLoopaContext(), new SaleFilter(status, method, string.IsNullOrWhiteSpace(codigo) ? null : codigo.Trim()),
            pagina ?? 1, limite ?? 50, ct);
        return TypedResults.Ok(new VentasPaginaResponse(page.Items.Select(s => VentaDetalleResponse.From(s)).ToList(), page.Page, page.HasNext, page.TotalPages));
    }

    private static async Task<IResult> Get(string id, HttpContext http, LoopaSaleService service, CancellationToken ct)
    {
        var (sale, lines) = await service.GetAsync(http.GetLoopaContext(), id, ct);
        return TypedResults.Ok(VentaDetalleResponse.From(sale, lines));
    }

    private static async Task<IResult> Update(string id, VentaPatchRequest body, HttpContext http, LoopaSaleService service, CancellationToken ct)
    {
        var (sale, lines) = await service.UpdateAsync(http.GetLoopaContext(), id, body.ToChanges(), ct);
        return TypedResults.Ok(VentaDetalleResponse.From(sale, lines));
    }

    private static async Task<IResult> Delete(string id, HttpContext http, LoopaSaleService service, CancellationToken ct)
    {
        await service.DeleteAsync(http.GetLoopaContext(), id, ct);
        return TypedResults.NoContent();
    }
}
