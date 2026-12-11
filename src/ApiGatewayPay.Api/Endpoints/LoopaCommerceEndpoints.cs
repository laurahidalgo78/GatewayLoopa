using ApiGatewayPay.Api.Contracts;
using ApiGatewayPay.Api.Security;
using ApiGatewayPay.Core.Common;
using ApiGatewayPay.Core.UseCases.Loopa;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace ApiGatewayPay.Api.Endpoints;

/// <summary>Contexto del comercio (documento técnico §6): parametrización y paquete offline.</summary>
public static class LoopaCommerceEndpoints
{
    public const string DeviceKeyHeader = "X-Device-Key";

    public static void MapLoopaCommerceEndpoints(this IEndpointRouteBuilder app)
    {
        var comercio = app.MapGroup("/api/v1/comercio").WithTags("Loopa · Comercio");

        comercio.MapGet("/parametrizacion", GetSettings)
            .RequireAuthorization(Policies.Scope(Scopes.ComercioRead))
            .WithSummary("Feature flags del comercio: catálogo activo, modo de ventas, credenciales públicas y plan");
        comercio.MapGet("/offline-bundle", GetOfflineBundle)
            .RequireAuthorization(Policies.Scope(Scopes.SyncOffline))
            .WithSummary($"Paquete offline (parámetros, plantilla EMVCo y catálogo) firmado y cifrado para la clave pública de {DeviceKeyHeader}");
    }

    private static async Task<IResult> GetSettings(HttpContext http, LoopaCommerceService service, CancellationToken ct) =>
        TypedResults.Ok(ParametrizacionResponse.From(await service.GetSettingsAsync(http.GetLoopaContext(), ct)));

    private static async Task<IResult> GetOfflineBundle([FromHeader(Name = DeviceKeyHeader)] string? deviceKey, HttpContext http,
        LoopaCommerceService service, OfflineBundleSealer sealer, IOptionsMonitor<LoopaOfflineBundleOptions> options, CancellationToken ct)
    {
        // Se valida antes de consultar SuiteCRM: sin una clave válida no hay a quién cifrar el paquete.
        using var device = OfflineBundleSealer.ImportDeviceKey(deviceKey)
            ?? throw AppException.Validation("invalid_device_key", $"{DeviceKeyHeader} debe ser la clave pública P-256 del dispositivo (SPKI en base64url).");
        var context = http.GetLoopaContext();
        var o = options.CurrentValue;
        var package = await service.GetOfflinePackageAsync(context, o.MaxProducts, ct);
        var bundle = sealer.Seal(OfflineBundleContent.From(package), context, device, TimeSpan.FromHours(o.ValidityHours));
        return TypedResults.Ok(new OfflineBundleResponse(bundle.Jwe, bundle.ExpiresAt, bundle.KeyId));
    }
}
