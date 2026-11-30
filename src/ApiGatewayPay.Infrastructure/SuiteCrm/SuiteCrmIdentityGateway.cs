using ApiGatewayPay.Core.Ports.Loopa;
using ApiGatewayPay.Core.Ports.Security;
using ApiGatewayPay.Infrastructure.SuiteCrm.Auth;
using Microsoft.Extensions.Logging;

namespace ApiGatewayPay.Infrastructure.SuiteCrm;

/// <summary>
/// Identidad contra SuiteCRM (documento técnico §3.2): las credenciales se validan con el grant password; los grupos de
/// seguridad y roles salen de las relaciones nativas del usuario (Users → SecurityGroups, Users → ACLRoles) y el comercio
/// de cruzar el grupo con Accounts.security_group_id_c.
/// </summary>
public sealed class SuiteCrmIdentityGateway(
    SuiteCrmTokenClient tokens,
    SuiteCrmClientFactory clients,
    IFieldProtector protector,
    ILogger<SuiteCrmIdentityGateway> logger) : ILoopaIdentityGateway
{
    private const string SecurityGroupField = "security_group_id_c";

    public async Task<LoopaSignIn?> SignInAsync(string username, string password, CancellationToken ct)
    {
        SuiteCrmToken token;
        try
        {
            token = await tokens.PasswordAsync(username, password, ct);
        }
        catch (SuiteCrmCredentialsRejectedException)
        {
            return null;
        }

        var userId = SuiteCrmTokenClient.ReadSubject(token.AccessToken);
        if (!JsonApi.IsValidId(userId))
            throw new SuiteCrmContractException("El access token de SuiteCRM no identifica al usuario (claim sub).");

        // Grupos y roles se leen con la cuenta de servicio: SecurityGroups y ACLRoles son módulos de administración
        // que un usuario de comercio (p. ej. un cajero) no puede consultar con su propio token.
        var service = clients.ForService();
        var groups = await ReadRelatedNamesAsync(service, LoopaRelationship.UsuarioGruposSeguridad, LoopaModule.GruposSeguridad, userId!, ct);
        var roles = await ReadRelatedNamesAsync(service, LoopaRelationship.UsuarioRoles, LoopaModule.Roles, userId!, ct);

        var user = new LoopaUser(userId!, groups.Select(g => new LoopaSecurityGroup(g.Id, g.Name)).ToList(), roles.Select(r => r.Name).ToList());
        return new LoopaSignIn(user, await SuiteCrmUserCredential.ProtectAsync(protector, token, ct));
    }

    public async Task<IReadOnlyList<LoopaCommerce>> FindCommercesAsync(IReadOnlyList<LoopaSecurityGroup> groups, CancellationToken ct)
    {
        var service = clients.ForService();
        var commerces = new List<LoopaCommerce>();
        foreach (var group in groups)
        {
            // security_group_id_c guarda el id del grupo; se acepta también su nombre (SG_COMERCIO_<NIT>), como en el contrato.
            var accounts = await FindAccountsAsync(service, group.Id, ct);
            if (accounts.Count == 0 && group.Name != group.Id) accounts = await FindAccountsAsync(service, group.Name, ct);
            if (accounts.Count > 1)
            {
                // Un grupo compartido por dos comercios rompe el aislamiento: no se elige ninguno.
                logger.LogWarning("El grupo de seguridad {GroupId} está asignado a varios comercios; se ignora", group.Id);
                continue;
            }
            if (accounts.Count == 1 && commerces.All(c => c.Id != accounts[0].Id))
                commerces.Add(ToCommerce(accounts[0], group.Id));
        }
        return commerces;
    }

    public async Task<LoopaCommerce?> GetCommerceAsync(string commerceId, CancellationToken ct)
    {
        var account = await clients.ForService().GetAsync(LoopaModule.Comercios, commerceId, ct);
        return account?.GetString(SecurityGroupField) is { } securityGroupId ? ToCommerce(account, securityGroupId) : null;
    }

    /// <summary>Según la versión de SuiteCRM, la relación trae el recurso completo o solo su identificador.</summary>
    private static async Task<List<(string Id, string Name)>> ReadRelatedNamesAsync(
        ISuiteCrmClient client, LoopaRelationship relationship, LoopaModule module, string userId, CancellationToken ct)
    {
        var result = new List<(string Id, string Name)>();
        foreach (var related in await client.ListRelatedAsync(relationship, userId, ct))
        {
            var name = related.GetString("name") ?? (await client.GetAsync(module, related.Id, ct))?.GetString("name");
            if (name is not null) result.Add((related.Id, name));
        }
        return result;
    }

    private static async Task<IReadOnlyList<SuiteCrmRecord>> FindAccountsAsync(ISuiteCrmClient client, string securityGroup, CancellationToken ct) =>
        (await client.ListAsync(LoopaModule.Comercios, new SuiteCrmQuery().Where(SecurityGroupField, SuiteCrmOperator.Eq, securityGroup).Page(1, 2), ct)).Items;

    private static LoopaCommerce ToCommerce(SuiteCrmRecord account, string securityGroupId) =>
        new(account.Id, account.GetString("name") ?? "", securityGroupId, account.GetString("estado_comercio_c"));
}
