namespace ApiGatewayPay.Core.Domain.Loopa;

public enum ProductType
{
    Good,
    Service,
}

/// <summary>Producto o servicio del catálogo del comercio (AOS_Products, documento técnico §4.2.6). Montos en centavos de COP.</summary>
public sealed record Product(
    string Id, string Name, string? Sku, ProductType? Type, long? PriceMinor, long? CostMinor, decimal TaxPercentage,
    long? Stock, bool TracksStock, bool Active);

/// <summary>Datos editables de un producto. No incluye el comercio: siempre se toma del token, nunca del cliente.</summary>
public sealed record ProductDraft(
    string Name, string? Sku, ProductType Type, long PriceMinor, long? CostMinor, decimal TaxPercentage,
    long? Stock, bool TracksStock, bool Active);

public sealed record ProductPage(IReadOnlyList<Product> Items, int Page, bool HasNext, int? TotalPages);

/// <summary>
/// Micrositio público del comercio (loopa.co/t/{slug}, documento técnico §3.1 y §4.2.7). Solo datos de presentación:
/// nunca identificadores internos, credenciales ni datos operativos (stock, costo).
/// </summary>
public sealed record PublicProfile(
    string Slug, string CommerceName, string? BusinessType, string? Description, string? Services, PublicLocation? Location,
    string? LogoUrl, string? BannerUrl, IReadOnlyList<string> Gallery, string? WhatsApp, string? PageUrl, string? QrUrl,
    bool QrPaymentEnabled, IReadOnlyList<PublicProduct>? Products);

public sealed record PublicLocation(string? Address, decimal? Latitude, decimal? Longitude, string? MapsUrl);

public sealed record PublicProduct(string Name, string? Description, ProductType? Type, long? PriceMinor);
