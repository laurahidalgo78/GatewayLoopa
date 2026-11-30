namespace ApiGatewayPay.Core.Ports.Loopa;

/// <summary>
/// Identidad de los usuarios de Loopa en el backend (SuiteCRM): credenciales, grupos de seguridad (uno por comercio)
/// y roles ACL. El núcleo no conoce tokens del backend: recibe una credencial opaca ya cifrada por el adaptador.
/// </summary>
public interface ILoopaIdentityGateway
{
    /// <returns>null si el usuario o la contraseña no son válidos.</returns>
    Task<LoopaSignIn?> SignInAsync(string username, string password, CancellationToken ct);

    /// <summary>Comercios cuyo grupo de seguridad es alguno de <paramref name="groups"/>.</summary>
    Task<IReadOnlyList<LoopaCommerce>> FindCommercesAsync(IReadOnlyList<LoopaSecurityGroup> groups, CancellationToken ct);

    /// <returns>null si el comercio no existe o no tiene grupo de seguridad.</returns>
    Task<LoopaCommerce?> GetCommerceAsync(string commerceId, CancellationToken ct);
}

/// <param name="BackendCredential">Credencial para actuar en el backend en nombre del usuario, cifrada y opaca para el núcleo.</param>
public sealed record LoopaSignIn(LoopaUser User, string BackendCredential);

/// <param name="AclRoles">Nombres de los roles ACL del usuario en el backend.</param>
public sealed record LoopaUser(string UserId, IReadOnlyList<LoopaSecurityGroup> SecurityGroups, IReadOnlyList<string> AclRoles);

public sealed record LoopaSecurityGroup(string Id, string Name);

public sealed record LoopaCommerce(string Id, string Name, string SecurityGroupId, string? Status);

/// <summary>Sesión de un usuario en su comercio activo. Su id (sid) es también la familia de refresh tokens del gateway.</summary>
public sealed record LoopaSession(
    Guid Id, string UserId, string CommerceId, string SecurityGroupId, string Role, IReadOnlyList<string> Scopes, DateTime ExpiresAt);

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
