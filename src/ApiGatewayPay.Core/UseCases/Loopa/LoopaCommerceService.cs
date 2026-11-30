using ApiGatewayPay.Core.Common;
using ApiGatewayPay.Core.Domain.Loopa;
using ApiGatewayPay.Core.Ports.Loopa;

namespace ApiGatewayPay.Core.UseCases.Loopa;

/// <summary>Contexto del comercio (documento técnico §6): parametrización y paquete para operar sin conexión.</summary>
public sealed class LoopaCommerceService(ILoopaCommerceGateway commerce, ILoopaCatalogGateway catalog)
{
    public async Task<CommerceSettings> GetSettingsAsync(LoopaContext context, CancellationToken ct) =>
        await commerce.GetSettingsAsync(context, ct)
        ?? throw AppException.NotFound("settings_not_found", "El comercio no tiene parametrización configurada.");

    /// <summary>Parámetros, plantilla EMVCo y catálogo para el modo contingencia (§5.4).</summary>
    public async Task<OfflinePackage> GetOfflinePackageAsync(LoopaContext context, int maxProducts, CancellationToken ct)
    {
        var settings = await GetSettingsAsync(context, ct);
        if (!settings.Offline.Enabled)
            throw AppException.Forbidden("offline_disabled", "El modo offline no está habilitado para este comercio.");

        var template = await commerce.GetOfflineQrTemplateAsync(context, ct);
        // Sin catálogo visual el comercio opera como datáfono de monto directo: no hace falta descargar productos.
        var products = settings.Sales.CatalogEnabled ? await catalog.ListActiveProductsAsync(context, maxProducts, ct) : new Catalog([], Complete: true);
        return new OfflinePackage(settings, template, products);
    }
}
