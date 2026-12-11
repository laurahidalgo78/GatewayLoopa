using System.ComponentModel.DataAnnotations;
using ApiGatewayPay.Core.Domain.Loopa;

namespace ApiGatewayPay.Api.Contracts;

public static class ProductTypes
{
    public const string Good = "bien";
    public const string Service = "servicio";

    public static string? ToApi(ProductType? type) => type switch
    {
        ProductType.Good => Good,
        ProductType.Service => Service,
        _ => null,
    };
}

/// <summary>
/// Alta o reemplazo (PUT) de un producto. No hay campo de comercio: lo pone el gateway desde el token.
/// Textos sin caracteres de control ni &lt; &gt; (se muestran en el micrositio público).
/// </summary>
public sealed record ProductoRequest
{
    public const string DisplayText = @"^[^\p{C}<>]+$";

    [Required, StringLength(150, MinimumLength = 1), RegularExpression(DisplayText)] public string Nombre { get; init; } = default!;
    [StringLength(50), RegularExpression(DisplayText)] public string? Sku { get; init; }
    [Required, RegularExpression("^(bien|servicio)$")] public string Tipo { get; init; } = default!;
    [Required, Range(0, 99_999_999_999_999)] public long? PrecioMinor { get; init; }
    [Range(0, 99_999_999_999_999)] public long? CostoMinor { get; init; }
    /// <summary>Impuesto del producto (IVA/INC, 0-100). Opcional, 0 si no se envía: mientras SuiteCRM no tenga el campo, solo se acepta 0.</summary>
    [Range(typeof(decimal), "0", "100", ParseLimitsInInvariantCulture = true, ConvertValueInInvariantCulture = true)]
    public decimal PorcentajeIva { get; init; }
    [Range(0, 999_999_999)] public long? Stock { get; init; }
    public bool ControlaStock { get; init; }
    public bool Activo { get; init; } = true;

    public ProductDraft ToDraft() => new(Nombre.Trim(), string.IsNullOrWhiteSpace(Sku) ? null : Sku.Trim(),
        Tipo == ProductTypes.Service ? ProductType.Service : ProductType.Good, PrecioMinor!.Value, CostoMinor, PorcentajeIva,
        Stock, ControlaStock, Activo);
}

/// <param name="CostoMinor">Solo para quien puede editar el catálogo (productos:write): el costo revela el margen.</param>
public sealed record ProductoResponse(
    string Id, string Nombre, string? Sku, string? Tipo, long? PrecioMinor, long? CostoMinor, decimal PorcentajeIva,
    long? Stock, bool ControlaStock, bool Activo)
{
    /// <summary>El costo se muestra siempre: si un usuario no debe verlo, lo restringe SuiteCRM.</summary>
    public static ProductoResponse From(Product p) => new(p.Id, p.Name, p.Sku, ProductTypes.ToApi(p.Type), p.PriceMinor,
        p.CostMinor, p.TaxPercentage, p.Stock, p.TracksStock, p.Active);
}

public sealed record ProductosResponse(IReadOnlyList<ProductoResponse> Items, int Pagina, bool HaySiguiente, int? TotalPaginas);

/// <summary>GET /api/public/v1/perfil/{slug}: solo datos de presentación del comercio. Montos en centavos de COP.</summary>
public sealed record PerfilPublicoResponse(
    string Slug, string Nombre, string? TipoNegocio, string? Descripcion, string? Servicios, UbicacionResponse? Ubicacion,
    string? LogoUrl, string? BannerUrl, IReadOnlyList<string> Galeria, string? Whatsapp, string? EnlacePagina, string? QrMicrositioUrl,
    bool PagoQrHabilitado, IReadOnlyList<ProductoPublicoResponse>? Productos)
{
    public static PerfilPublicoResponse From(PublicProfile p) => new(
        p.Slug, p.CommerceName, p.BusinessType, p.Description, p.Services,
        p.Location is { } l ? new UbicacionResponse(l.Address, l.Latitude, l.Longitude, l.MapsUrl) : null,
        p.LogoUrl, p.BannerUrl, p.Gallery, p.WhatsApp, p.PageUrl, p.QrUrl, p.QrPaymentEnabled,
        p.Products?.Select(x => new ProductoPublicoResponse(x.Name, x.Description, ProductTypes.ToApi(x.Type), x.PriceMinor)).ToList());
}

public sealed record UbicacionResponse(string? Direccion, decimal? Latitud, decimal? Longitud, string? MapsUrl);

public sealed record ProductoPublicoResponse(string Nombre, string? Descripcion, string? Tipo, long? PrecioMinor);
