using ApiGatewayPay.Core.Domain.Loopa;

namespace ApiGatewayPay.Core.Ports.Loopa;

/// <summary>
/// Quién opera y en qué comercio, tomado del token del gateway. El comercio nunca lo elige el cliente en cada petición:
/// todo acceso al backend parte de CommerceId (aislamiento por grupo de seguridad, documento técnico §3.2).
/// </summary>
public sealed record LoopaContext(Guid SessionId, string UserId, string CommerceId, string SecurityGroupId, string Role);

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
