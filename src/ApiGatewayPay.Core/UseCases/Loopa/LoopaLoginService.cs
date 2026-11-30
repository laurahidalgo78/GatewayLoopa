using ApiGatewayPay.Core.Common;
using ApiGatewayPay.Core.Ports.Loopa;
using Microsoft.Extensions.Options;

namespace ApiGatewayPay.Core.UseCases.Loopa;

public sealed class LoopaAccessOptions
{
    public const string Section = "Loopa:Access";

    /// <summary>Perfiles de Loopa en orden de precedencia: el primero que tenga el usuario es su rol principal.</summary>
    public List<LoopaRoleOptions> Roles { get; set; } = [];
}

public sealed class LoopaRoleOptions
{
    /// <summary>Identificador estable del perfil (claim "role").</summary>
    public string Key { get; set; } = "";

    /// <summary>Nombre del rol ACL en SuiteCRM (ACLRoles).</summary>
    public string AclRoleName { get; set; } = "";

    public List<string> Scopes { get; set; } = [];

    /// <summary>Puede operar cualquier comercio indicando comercio_id (acceso global "All" del SuperAdmin).</summary>
    public bool AllCommerces { get; set; }
}

/// <summary>
/// Inicio de sesión (documento técnico §3.2): las credenciales se validan contra SuiteCRM; los permisos salen de los roles
/// ACL del usuario y el comercio activo de su grupo de seguridad. Si el usuario tiene varios perfiles, sus permisos se suman.
/// </summary>
public sealed class LoopaLoginService(
    ILoopaIdentityGateway identity, ILoopaSessionStore sessions, IOptionsMonitor<LoopaAccessOptions> options, TimeProvider time)
{
    /// <returns>null si las credenciales no son válidas.</returns>
    public async Task<LoopaSession?> LoginAsync(string username, string password, string? commerceId, TimeSpan lifetime, CancellationToken ct)
    {
        var signIn = await identity.SignInAsync(username, password, ct);
        if (signIn is null) return null;

        var roles = ResolveRoles(signIn.User.AclRoles);
        if (roles.Count == 0)
            throw AppException.Forbidden("loopa_profile_required", "El usuario no tiene un perfil de Loopa asignado.");

        var commerce = await SelectCommerceAsync(signIn.User, roles, commerceId, ct);
        var scopes = roles.SelectMany(r => r.Scopes).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        var session = new LoopaSession(Guid.NewGuid(), signIn.User.UserId, commerce.Id, commerce.SecurityGroupId, roles[0].Key, scopes,
            time.GetUtcNow().UtcDateTime + lifetime);
        await sessions.CreateAsync(session, signIn.BackendCredential, ct);
        return session;
    }

    private List<LoopaRoleOptions> ResolveRoles(IReadOnlyList<string> aclRoles) =>
        options.CurrentValue.Roles
            .Where(r => aclRoles.Any(acl => string.Equals(acl.Trim(), r.AclRoleName, StringComparison.OrdinalIgnoreCase)))
            .ToList();

    private async Task<LoopaCommerce> SelectCommerceAsync(LoopaUser user, List<LoopaRoleOptions> roles, string? commerceId, CancellationToken ct)
    {
        var commerces = await identity.FindCommercesAsync(user.SecurityGroups, ct);
        if (commerceId is not null)
        {
            var chosen = commerces.FirstOrDefault(c => c.Id == commerceId);
            if (chosen is null && roles.Any(r => r.AllCommerces)) chosen = await identity.GetCommerceAsync(commerceId, ct);
            return chosen ?? throw AppException.Forbidden("commerce_not_allowed", "El usuario no tiene acceso a ese comercio.");
        }
        return commerces.Count switch
        {
            1 => commerces[0],
            0 => throw AppException.Forbidden("commerce_not_assigned", "El usuario no está asociado a ningún comercio."),
            _ => throw AppException.Conflict("commerce_required", "El usuario pertenece a varios comercios: indique comercio_id."),
        };
    }
}
