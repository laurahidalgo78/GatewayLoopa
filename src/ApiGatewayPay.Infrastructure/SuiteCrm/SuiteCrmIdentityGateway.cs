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

        var commerce = await ReadCommerceAsync(clients.ForAccessToken(token.AccessToken), commerceId, ct);
        return new LoopaSignIn(userId!, commerce, await SuiteCrmUserCredential.ProtectAsync(protector, token, ct));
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
        return account is null ? null
            : new LoopaCommerce(account.Id, account.GetString("name") ?? "", account.GetString(SecurityGroupField), account.GetString("estado_comercio_c"));
    }
}
