using ApiGatewayPay.Core.Domain.Loopa;

namespace ApiGatewayPay.Core.Ports.Loopa;

/// <summary>
/// Quién opera y en qué comercio, tomado del token del gateway. El comercio nunca lo elige el cliente en cada petición:
/// todo acceso al backend parte de CommerceId (aislamiento por grupo de seguridad, documento técnico §3.2).
/// </summary>
public sealed record LoopaContext(Guid SessionId, string UserId, string CommerceId, string SecurityGroupId, string Role)
{
    /// <summary>Flujo de sistema sin usuario (p. ej. el webhook de pago): actúa con la cuenta de servicio, en nombre de un comercio.</summary>
    public bool IsSystem => SessionId == Guid.Empty;

    /// <summary>
    /// Contexto de sistema acotado a un comercio. El comercio debe venir de un dato confiable del backend (p. ej. la venta
    /// encontrada por su orden de cobro), nunca de la petición.
    /// </summary>
    public static LoopaContext ForSystem(string commerceId) => new(Guid.Empty, "system", commerceId, "", "system");
}

public interface ILoopaCommerceGateway
{
    /// <returns>null si el comercio no tiene parametrización.</returns>
    Task<CommerceSettings?> GetSettingsAsync(LoopaContext context, CancellationToken ct);

    /// <summary>Plantilla EMVCo base para QR offline. Secreto: solo viaja dentro del paquete offline cifrado.</summary>
    Task<string?> GetOfflineQrTemplateAsync(LoopaContext context, CancellationToken ct);
}

public interface ILoopaCatalogGateway
{
    /// <summary>Productos activos del comercio, como máximo <paramref name="max"/>.</summary>
    Task<Catalog> ListActiveProductsAsync(LoopaContext context, int max, CancellationToken ct);
}

/// <summary>Administración del catálogo. Toda operación se limita a los productos del comercio del contexto.</summary>
public interface ILoopaProductGateway
{
    Task<ProductPage> ListAsync(LoopaContext context, int page, int pageSize, bool? active, CancellationToken ct);

    /// <returns>null si no existe o pertenece a otro comercio (anti-BOLA: no se distingue).</returns>
    Task<Product?> GetAsync(LoopaContext context, string productId, CancellationToken ct);

    Task<Product> CreateAsync(LoopaContext context, ProductDraft draft, CancellationToken ct);

    Task UpdateAsync(LoopaContext context, string productId, ProductDraft draft, CancellationToken ct);
}

public interface ILoopaPublicProfileGateway
{
    /// <returns>null si el perfil no existe, no está publicado o el slug es ambiguo.</returns>
    Task<PublicProfile?> FindPublishedAsync(string slug, CancellationToken ct);
}
