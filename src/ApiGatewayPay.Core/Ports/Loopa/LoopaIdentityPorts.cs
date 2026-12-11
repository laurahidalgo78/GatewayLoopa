namespace ApiGatewayPay.Core.Ports.Loopa;

/// <summary>
/// Identidad de los usuarios de Loopa en el backend (SuiteCRM), que gestiona los roles y permisos: el gateway no los consulta.
/// El núcleo no conoce tokens del backend: recibe una credencial opaca ya cifrada por el adaptador.
/// </summary>
public interface ILoopaIdentityGateway
{
    /// <summary>
    /// Valida usuario y contraseña y lee el comercio con la credencial del propio usuario: si el backend no se lo deja ver
    /// (no existe o no tiene permiso), <see cref="LoopaSignIn.Commerce"/> es null.
    /// </summary>
    /// <returns>null si el usuario o la contraseña no son válidos.</returns>
    Task<LoopaSignIn?> SignInAsync(string username, string password, string commerceId, CancellationToken ct);
}

/// <param name="BackendCredential">Credencial para actuar en el backend en nombre del usuario, cifrada y opaca para el núcleo.</param>
public sealed record LoopaSignIn(string UserId, LoopaCommerce? Commerce, string BackendCredential);

/// <param name="SecurityGroupId">Grupo de seguridad del comercio en el backend (Accounts.security_group_id_c), si lo tiene.</param>
public sealed record LoopaCommerce(string Id, string Name, string? SecurityGroupId, string? Status);

/// <summary>Sesión de un usuario en su comercio activo. Su id (sid) es también la familia de refresh tokens del gateway.</summary>
public sealed record LoopaSession(Guid Id, string UserId, string CommerceId, string? SecurityGroupId, DateTime ExpiresAt, string? CommerceName = null, string? Username = null);

/// <param name="Version">Para concurrencia optimista: cada renovación de la credencial la incrementa.</param>
public sealed record LoopaBackendCredential(string Value, long Version);

public interface ILoopaSessionStore
{
    Task CreateAsync(LoopaSession session, string backendCredential, CancellationToken ct);

    /// <returns>null si no existe, expiró o fue revocada.</returns>
    Task<LoopaSession?> GetActiveAsync(Guid sessionId, CancellationToken ct);

    /// <summary>Revoca la sesión y borra la credencial del backend.</summary>
    Task RevokeAsync(Guid sessionId, CancellationToken ct);

    /// <returns>null si la sesión no está activa.</returns>
    Task<LoopaBackendCredential?> GetCredentialAsync(Guid sessionId, CancellationToken ct);

    /// <returns>false si otra petición la actualizó antes (la versión ya no coincide).</returns>
    Task<bool> TryUpdateCredentialAsync(Guid sessionId, long expectedVersion, string newCredential, CancellationToken ct);
}
