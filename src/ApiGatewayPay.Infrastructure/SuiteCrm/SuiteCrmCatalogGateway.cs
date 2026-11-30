using ApiGatewayPay.Core.Domain.Loopa;
using ApiGatewayPay.Core.Ports.Loopa;

namespace ApiGatewayPay.Infrastructure.SuiteCrm;

/// <summary>
/// Catálogo del comercio (AOS_Products). Se filtra siempre por account_id_c (documento técnico §4.2.6) con el token del
/// usuario; el cliente descarta además todo registro que no traiga ese comercio (fail-closed).
/// </summary>
public sealed class SuiteCrmCatalogGateway(SuiteCrmClientFactory clients, ILoopaSessionStore sessions) : ILoopaCatalogGateway
{
    private const int PageSize = 100;

    /// <summary>
    /// AOS_Products no tiene un campo nativo de impuesto (vat solo existe en AOS_Products_Quotes): es el campo extendido
    /// porcentaje_iva_c de aos_products_cstm, con el mismo nombre que en LP_VentaItems.
    /// </summary>
    private const string TaxPercentageField = "porcentaje_iva_c";

    public async Task<Catalog> ListActiveProductsAsync(LoopaContext context, int max, CancellationToken ct)
    {
        var client = clients.ForSession(context.SessionId, sessions);
        var products = new List<CatalogProduct>();
        // Tope de páginas: si SuiteCRM ignorara el filtro, no se recorre el catálogo de todos los comercios.
        var maxPages = max / PageSize + 2;
        for (var page = 1; page <= maxPages; page++)
        {
            var query = new SuiteCrmQuery()
                .Where("account_id_c", SuiteCrmOperator.Eq, context.CommerceId)
                .Where("activo_c", SuiteCrmOperator.Eq, true)
                .Page(page, PageSize);
            var result = await client.ListAsync(LoopaModule.Productos, query, ct);
            foreach (var record in result.Items)
            {
                if (products.Count == max) return new Catalog(products, Complete: false);
                products.Add(new CatalogProduct(record.Id, record.GetString("name") ?? "", record.GetString("part_number"), record.GetKey("type"),
                    record.GetMinorUnits("price"), record.GetInteger("stock_actual_c"), record.GetBool("controlar_stock_c") ?? false, TaxPercentage(record)));
            }
            if (!result.HasNext) return new Catalog(products, Complete: true);
        }
        return new Catalog(products, Complete: false);
    }

    /// <summary>Sin el atributo se asume 0; un valor fuera de 0-100 es un dato inválido.</summary>
    private static decimal TaxPercentage(SuiteCrmRecord record) => record.GetDecimal(TaxPercentageField) switch
    {
        null => 0m,
        >= 0m and <= 100m and var tax => tax,
        var tax => throw new SuiteCrmContractException($"{record.Type}.{TaxPercentageField}: porcentaje fuera de rango ({tax})."),
    };
}
