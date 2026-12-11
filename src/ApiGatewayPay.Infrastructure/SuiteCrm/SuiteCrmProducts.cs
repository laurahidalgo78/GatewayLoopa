using ApiGatewayPay.Core.Common;
using ApiGatewayPay.Core.Domain.Loopa;

namespace ApiGatewayPay.Infrastructure.SuiteCrm;

/// <summary>Traducción de AOS_Products (documento técnico §4.2.6) y la consulta de productos activos de un comercio.</summary>
internal static class SuiteCrmProducts
{
    /// <summary>Relate → Accounts. Todo acceso a productos filtra por este campo.</summary>
    public const string CommerceField = "account_id_c";
    public const string ActiveField = "activo_c";

    private const int PageSize = 100;

    /// <summary>
    /// Productos activos del comercio. El cliente descarta además todo registro que no traiga ese comercio (fail-closed),
    /// y el tope de páginas evita recorrer el catálogo de todos los comercios si SuiteCRM ignorara el filtro.
    /// </summary>
    public static async Task<(List<SuiteCrmRecord> Records, bool Complete)> ListActiveAsync(
        ISuiteCrmClient client, string commerceId, int max, CancellationToken ct)
    {
        var records = new List<SuiteCrmRecord>();
        var maxPages = max / PageSize + 2;
        for (var page = 1; page <= maxPages; page++)
        {
            var query = new SuiteCrmQuery()
                .Where(CommerceField, SuiteCrmOperator.Eq, commerceId)
                .Where(ActiveField, SuiteCrmOperator.Eq, true)
                .Page(page, PageSize);
            var result = await client.ListAsync(LoopaModule.Productos, query, ct);
            foreach (var record in result.Items)
            {
                if (records.Count == max) return (records, false);
                records.Add(record);
            }
            if (!result.HasNext) return (records, true);
        }
        return (records, false);
    }

    /// <param name="taxField">Campo de impuesto de la instancia (<see cref="SuiteCrmCatalog.ProductTaxField"/>).</param>
    public static Product ToProduct(SuiteCrmRecord r, string? taxField) => new(
        r.Id, r.GetString("name") ?? "", r.GetString("part_number"), Type(r), r.GetMinorUnits("price"), r.GetMinorUnits("cost"),
        TaxPercentage(r, taxField), r.GetInteger("stock_actual_c"), r.GetBool("controlar_stock_c") ?? false, r.GetBool(ActiveField) ?? false);

    public static CatalogProduct ToCatalogProduct(SuiteCrmRecord r, string? taxField) => new(
        r.Id, r.GetString("name") ?? "", r.GetString("part_number"), Type(r), r.GetMinorUnits("price"), r.GetInteger("stock_actual_c"),
        r.GetBool("controlar_stock_c") ?? false, TaxPercentage(r, taxField));

    /// <summary>Atributos editables. El comercio no está aquí: lo agrega solo la creación, desde el contexto.</summary>
    public static Dictionary<string, object?> ToAttributes(ProductDraft d, string? taxField)
    {
        EnsureTaxSupported(d, taxField);
        var attributes = new Dictionary<string, object?>
        {
            ["name"] = d.Name,
            ["part_number"] = d.Sku,
            ["type"] = d.Type == ProductType.Service ? "Service" : "Good",
            ["price"] = d.PriceMinor / 100m,
            ["cost"] = d.CostMinor is { } cost ? cost / 100m : null,
            ["stock_actual_c"] = d.Stock,
            ["controlar_stock_c"] = d.TracksStock,
            [ActiveField] = d.Active,
        };
        if (taxField is not null) attributes[taxField] = d.TaxPercentage;
        return attributes;
    }

    /// <summary>Sin campo de impuesto en la instancia, un producto gravado se rechaza: guardarlo sin su impuesto lo perdería en silencio.</summary>
    private static void EnsureTaxSupported(ProductDraft d, string? taxField)
    {
        if (taxField is null && d.TaxPercentage != 0)
            throw AppException.BusinessRule("product_tax_unavailable",
                "SuiteCRM aún no tiene el campo de impuesto del producto: por ahora solo se aceptan productos con porcentajeIva 0.");
    }

    public static ProductType? Type(SuiteCrmRecord r) => r.GetKey("type") switch
    {
        "good" => ProductType.Good,
        "service" => ProductType.Service,
        _ => null,
    };

    /// <summary>
    /// AOS_Products no tiene un campo nativo de impuesto (vat solo existe en AOS_Products_Quotes): es un campo extendido
    /// (por defecto porcentaje_iva_c, como en LP_VentaItems). Sin el campo o sin el atributo se asume 0; un valor fuera de
    /// 0-100 es un dato inválido.
    /// </summary>
    public static decimal TaxPercentage(SuiteCrmRecord r, string? taxField) => taxField is null ? 0m : r.GetDecimal(taxField) switch
    {
        null => 0m,
        >= 0m and <= 100m and var tax => tax,
        var tax => throw new SuiteCrmContractException($"{r.Type}.{taxField}: porcentaje fuera de rango ({tax})."),
    };
}
