using ApiGatewayPay.Core.Domain.Loopa;

namespace ApiGatewayPay.Api.Contracts;

/// <summary>GET /api/v1/comercio/parametrizacion: feature flags, modo de ventas, credenciales públicas y plan. Montos en centavos.</summary>
public sealed record ParametrizacionResponse(
    string ComercioId, PasarelaResponse Pasarela, FacturacionResponse Facturacion, VentasResponse Ventas, IaResponse Ia,
    OfflineResponse Offline, PlanResponse Plan, ComercioResumenResponse? Comercio = null)
{
    public const string Currency = "COP";

    public static ParametrizacionResponse From(CommerceSettings s) => new(
        s.CommerceId,
        new PasarelaResponse(s.Gateway.Enabled, s.Gateway.MerchantId, s.Gateway.PublicKey, s.Gateway.Environment, s.Gateway.BrebKeyMasked),
        new FacturacionResponse(s.Invoicing.Enabled, s.Invoicing.Provider, s.Invoicing.Prefix, s.Invoicing.ResolutionNumber,
            s.Invoicing.RangeStart, s.Invoicing.RangeEnd, s.Invoicing.ValidUntil),
        new VentasResponse(s.Sales.CatalogEnabled, s.Sales.InventoryControl, s.Sales.Mode, s.Sales.TipsEnabled, s.Sales.DiscountsEnabled),
        new IaResponse(s.Ai.Enabled, s.Ai.Provider, s.Ai.MonthlyQuota, s.Ai.CatalogAssistant),
        new OfflineResponse(s.Offline.Enabled, s.Offline.QrMethods, s.Offline.MaxAmountMinor, Currency),
        new PlanResponse(s.Plan.BusinessType, s.Plan.Plan, s.Plan.ExpiresOn),
        s.Commerce is { } c
            ? new ComercioResumenResponse(c.Nombre, c.RazonSocial, c.TipoIdentificacion, c.NumeroIdentificacion, c.DigitoVerificacion,
                c.RegimenTributario, c.Estado, c.Whatsapp, c.Ciudad, c.Telefono, c.Email, c.Direccion, c.Slug)
            : null);
}

public sealed record ComercioResumenResponse(
    string Nombre, string? RazonSocial, string? TipoIdentificacion, string? NumeroIdentificacion, string? DigitoVerificacion,
    string? RegimenTributario, string? Estado, string? Whatsapp, string? Ciudad, string? Telefono, string? Email, string? Direccion, string? Slug);

public sealed record PasarelaResponse(bool Habilitada, string? MerchantId, string? LlavePublica, string? Ambiente, string? LlaveBrebEnmascarada);

public sealed record FacturacionResponse(
    bool Habilitada, string? Proveedor, string? Prefijo, string? ResolucionNumero, long? RangoInicial, long? RangoFinal, DateOnly? VigenciaHasta);

public sealed record VentasResponse(bool CatalogoActivo, bool ControlInventario, string? Modo, bool Propinas, bool Descuentos);

public sealed record IaResponse(bool Habilitada, string? Proveedor, long? CuotaMensual, bool AsistenteCatalogo);

public sealed record OfflineResponse(bool Habilitado, IReadOnlyList<string> MediosQr, long? LimiteMontoMinor, string Moneda);

public sealed record PlanResponse(string? TipoNegocio, string? Plan, DateOnly? Vencimiento);

/// <summary>Respuesta de GET /api/v1/comercio/offline-bundle: el paquete va cifrado para el dispositivo que lo pidió.</summary>
public sealed record OfflineBundleResponse(string Bundle, DateTime ExpiraEn, string Kid);

/// <summary>Contenido firmado y cifrado del paquete offline (claim "contenido" del JWS).</summary>
public sealed record OfflineBundleContent(ParametrizacionResponse Parametrizacion, QrOfflineContent QrOffline, CatalogoContent Catalogo)
{
    public static OfflineBundleContent From(OfflinePackage p) => new(
        ParametrizacionResponse.From(p.Settings),
        new QrOfflineContent(p.QrTemplate, p.Settings.Offline.QrMethods, p.Settings.Offline.MaxAmountMinor, ParametrizacionResponse.Currency),
        new CatalogoContent(p.Catalog.Complete, p.Catalog.Products
            .Select(x => new ProductoContent(x.Id, x.Name, x.Sku, ProductTypes.ToApi(x.Type), x.PriceMinor, x.Stock, x.TracksStock, x.TaxPercentage)).ToList()));
}

/// <param name="PlantillaEmvco">Parte fija del QR EMVCo del comercio; la app agrega monto (54), referencia (62) y CRC (63).</param>
public sealed record QrOfflineContent(string? PlantillaEmvco, IReadOnlyList<string> Medios, long? LimiteMontoMinor, string Moneda);

public sealed record CatalogoContent(bool Completo, IReadOnlyList<ProductoContent> Productos);

/// <param name="PorcentajeIva">IVA del producto (0-100), el mismo concepto que porcentaje_iva_c de LP_VentaItems. 0 si no está definido.</param>
public sealed record ProductoContent(
    string Id, string Nombre, string? Sku, string? Tipo, long? PrecioMinor, long? Stock, bool ControlaStock, decimal PorcentajeIva);
