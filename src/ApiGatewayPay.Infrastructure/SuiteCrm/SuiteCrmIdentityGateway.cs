using ApiGatewayPay.Core.Common;
using ApiGatewayPay.Core.Ports.Loopa;
using ApiGatewayPay.Core.Ports.Security;
using ApiGatewayPay.Infrastructure.SuiteCrm.Auth;

namespace ApiGatewayPay.Infrastructure.SuiteCrm;

/// <summary>
/// Identidad contra SuiteCRM: las credenciales se validan con el grant password y el comercio (Accounts) se lee con el
/// token del propio usuario. Roles y grupos de seguridad los gestiona SuiteCRM: si no le deja ver ese comercio, no entra.
/// </summary>
public sealed class SuiteCrmIdentityGateway(SuiteCrmTokenClient tokens, SuiteCrmClientFactory clients, IFieldProtector protector) : ILoopaIdentityGateway
{
    private const string SecurityGroupField = "security_group_id_c";

    public async Task<LoopaSignIn?> SignInAsync(string username, string password, string commerceId, CancellationToken ct)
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

        var userClient = clients.ForAccessToken(token.AccessToken);
        var commerce = string.IsNullOrWhiteSpace(commerceId)
            ? await ResolveUserCommerceAsync(userClient, userId!, ct)
            : await ReadCommerceAsync(userClient, commerceId, ct);
        return new LoopaSignIn(userId!, commerce, await SuiteCrmUserCredential.ProtectAsync(protector, token, ct));
    }

    /// <summary>
    /// Resuelve automáticamente el comercio (Accounts) del usuario autenticado usando su propio token de SuiteCRM:
    /// 1) Cuentas donde assigned_user_id == userId, priorizando la que tenga LP_LP_Parametrizacion.
    /// 2) Respaldo: cuentas visibles para el usuario bajo SecuritySuite, priorizando la que tenga LP_LP_Parametrizacion.
    /// </summary>
    private static async Task<LoopaCommerce?> ResolveUserCommerceAsync(ISuiteCrmClient client, string userId, CancellationToken ct)
    {
        try
        {
            var owned = (await client.ListAsync(LoopaModule.Comercios,
                new SuiteCrmQuery().Where("assigned_user_id", SuiteCrmOperator.Eq, userId).Page(1, 10), ct)).Items;
            if (await PickConfiguredAsync(client, owned, ct) is { } ownedConfigured)
                return ToCommerce(ownedConfigured);

            var visible = (await client.ListAsync(LoopaModule.Comercios, new SuiteCrmQuery().Page(1, 10), ct)).Items;
            if (await PickConfiguredAsync(client, visible, ct) is { } visibleConfigured)
                return ToCommerce(visibleConfigured);

            var fallback = owned.FirstOrDefault() ?? visible.FirstOrDefault();
            return fallback is null ? null : ToCommerce(fallback);
        }
        catch (AppException ex) when (ex.Kind is ErrorKind.Forbidden or ErrorKind.NotFound)
        {
            return null;
        }
    }

    private static async Task<SuiteCrmRecord?> PickConfiguredAsync(ISuiteCrmClient client, IReadOnlyList<SuiteCrmRecord> accounts, CancellationToken ct)
    {
        foreach (var account in accounts)
        {
            try
            {
                var related = await client.ListRelatedAsync(LoopaRelationship.ComercioParametrizacion, account.Id, ct);
                if (related.Count > 0) return account;
            }
            catch (AppException ex) when (ex.Kind is ErrorKind.Forbidden or ErrorKind.NotFound)
            {
            }
        }
        return null;
    }

    /// <returns>null si el comercio no existe o SuiteCRM no le permite al usuario verlo.</returns>
    private static async Task<LoopaCommerce?> ReadCommerceAsync(ISuiteCrmClient client, string commerceId, CancellationToken ct)
    {
        if (!JsonApi.IsValidId(commerceId)) return null;
        SuiteCrmRecord? account;
        try
        {
            account = await client.GetAsync(LoopaModule.Comercios, commerceId, ct);
        }
        catch (AppException ex) when (ex.Kind is ErrorKind.Forbidden or ErrorKind.NotFound)
        {
            return null;
        }
        return account is null ? null : ToCommerce(account);
    }

    private static LoopaCommerce ToCommerce(SuiteCrmRecord account) =>
        new(account.Id, account.GetString("name") ?? "", account.GetString(SecurityGroupField), account.GetString("estado_comercio_c"));
}
