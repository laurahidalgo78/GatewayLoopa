using ApiGatewayPay.Core.Domain.Loopa;
using ApiGatewayPay.Core.Ports.Loopa;

namespace ApiGatewayPay.Infrastructure.SuiteCrm;

/// <summary>Catálogo activo para el paquete offline, leído con el token del usuario y filtrado por su comercio.</summary>
public sealed class SuiteCrmCatalogGateway(SuiteCrmClientFactory clients, ILoopaSessionStore sessions) : ILoopaCatalogGateway
{
    public async Task<Catalog> ListActiveProductsAsync(LoopaContext context, int max, CancellationToken ct)
    {
        var (records, complete) = await SuiteCrmProducts.ListActiveAsync(clients.For(context, sessions), context.CommerceId, max, ct);
        return new Catalog(records.Select(r => SuiteCrmProducts.ToCatalogProduct(r, clients.Catalog.ProductTaxField)).ToList(), complete);
    }
}
