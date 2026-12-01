namespace ApiGatewayPay.Api.Security;

/// <summary>
/// Autenticación del gateway: el usuario inicia sesión con su cuenta de SuiteCRM (POST /api/v1/auth/login) y el gateway
/// emite su propio JWT para la App Móvil y el Portal Angular de Loopa.
/// </summary>
public sealed class AuthOptions
{
    public const string Section = "Auth";

    public ClaimNames Claims { get; set; } = new();
    public LoopaAuthOptions Loopa { get; set; } = new();
}

/// <summary>Tokens que emite el gateway.</summary>
public sealed class LoopaAuthOptions
{
    public string Issuer { get; set; } = "https://localhost/loopa";
    public string Audience { get; set; } = "loopa-gateway";
    public int AccessTokenMinutes { get; set; } = 5;
    public int RefreshTokenMinutes { get; set; } = 60;
    /// <summary>Duración máxima de la sesión (un turno de caja), aunque se siga refrescando.</summary>
    public int SessionHours { get; set; } = 12;
    /// <summary>PEM EC P-256. Obligatorio en producción; vacío en desarrollo = clave efímera.</summary>
    public string? SigningKeySecretName { get; set; }
    public int MaxFailedLogins { get; set; } = 5;
    public int LockoutMinutes { get; set; } = 15;
}

public sealed class ClaimNames
{
    /// <summary>Comercio (account_id de SuiteCRM).</summary>
    public string Tenant { get; set; } = "tid";
    public string Scope { get; set; } = "scope";
}

/// <summary>Un scope por grupo de endpoints del documento técnico (§6). Se asignan por perfil en Loopa:Access:Roles.</summary>
public static class Scopes
{
    public const string ComercioRead = "comercio:read";
    public const string ProductosRead = "productos:read";
    public const string ProductosWrite = "productos:write";
    public const string VentasRead = "ventas:read";
    public const string VentasWrite = "ventas:write";
    public const string PagosRead = "pagos:read";
    public const string PagosWrite = "pagos:write";
    public const string FacturacionEmitir = "facturacion:emitir";
    public const string CasosRead = "casos:read";
    public const string CasosWrite = "casos:write";
    public const string SyncOffline = "sync:offline";

    public static readonly string[] Loopa =
    [
        ComercioRead, ProductosRead, ProductosWrite, VentasRead, VentasWrite, PagosRead, PagosWrite, FacturacionEmitir,
        CasosRead, CasosWrite, SyncOffline,
    ];
}
