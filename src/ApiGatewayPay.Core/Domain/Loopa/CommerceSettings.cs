namespace ApiGatewayPay.Core.Domain.Loopa;

/// <summary>
/// Parametrización pública de un comercio (documento técnico §4.2.2): feature flags, modo de ventas, credenciales públicas y
/// plan. Por construcción no tiene dónde guardar llaves privadas ni credenciales: no pueden filtrarse hacia un cliente.
/// Los valores de lista llegan normalizados (p. ej. "cobro_rapido", "plan_comercio_pro").
/// </summary>
public sealed record CommerceSettings(
    string CommerceId,
    PaymentGatewaySettings Gateway,
    InvoicingSettings Invoicing,
    SalesSettings Sales,
    AiSettings Ai,
    OfflineSettings Offline,
    PlanSettings Plan,
    CommerceSummary? Commerce = null);

public sealed record CommerceSummary(
    string Nombre,
    string? RazonSocial,
    string? TipoIdentificacion,
    string? NumeroIdentificacion,
    string? DigitoVerificacion,
    string? RegimenTributario,
    string? Estado,
    string? Whatsapp,
    string? Ciudad,
    string? Telefono,
    string? Email,
    string? Direccion,
    string? Slug);

/// <param name="BrebKeyMasked">Llave Bre-B enmascarada: el número personal nunca se muestra completo.</param>
public sealed record PaymentGatewaySettings(bool Enabled, string? MerchantId, string? PublicKey, string? Environment, string? BrebKeyMasked);

public sealed record InvoicingSettings(
    bool Enabled, string? Provider, string? Prefix, string? ResolutionNumber, long? RangeStart, long? RangeEnd, DateOnly? ValidUntil);

/// <param name="CatalogEnabled">true: catálogo con fotos; false: datáfono de monto directo.</param>
/// <param name="Mode">cobro_rapido | catalogo_pos | hibrido</param>
public sealed record SalesSettings(bool CatalogEnabled, bool InventoryControl, string? Mode, bool TipsEnabled, bool DiscountsEnabled);

public sealed record AiSettings(bool Enabled, string? Provider, long? MonthlyQuota, bool CatalogAssistant);

/// <param name="MaxAmountMinor">Tope por venta offline en centavos de COP.</param>
public sealed record OfflineSettings(bool Enabled, IReadOnlyList<string> QrMethods, long? MaxAmountMinor);

public sealed record PlanSettings(string? BusinessType, string? Plan, DateOnly? ExpiresOn);

/// <param name="PriceMinor">Precio de venta en centavos de COP (null si el producto no tiene precio).</param>
/// <param name="TaxPercentage">Porcentaje de IVA (0-100); 0 si el producto no lo tiene definido.</param>
public sealed record CatalogProduct(
    string Id, string Name, string? Sku, ProductType? Type, long? PriceMinor, long? Stock, bool TracksStock, decimal TaxPercentage);

/// <param name="Complete">false si el catálogo superó el máximo que cabe en el paquete offline.</param>
public sealed record Catalog(IReadOnlyList<CatalogProduct> Products, bool Complete);

/// <summary>Contenido del paquete offline antes de firmarlo y cifrarlo. QrTemplate es secreto (plantilla EMVCo base).</summary>
public sealed record OfflinePackage(CommerceSettings Settings, string? QrTemplate, Catalog Catalog);
