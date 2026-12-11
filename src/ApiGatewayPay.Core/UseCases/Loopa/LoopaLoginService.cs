using ApiGatewayPay.Core.Common;
using ApiGatewayPay.Core.Ports.Loopa;

namespace ApiGatewayPay.Core.UseCases.Loopa;

/// <summary>
/// Inicio de sesión: usuario, contraseña y comercio se validan contra SuiteCRM, que gestiona los roles y permisos. El gateway
/// no consulta roles: lee el comercio con el token del propio usuario (si SuiteCRM no se lo muestra, no entra) y cada
/// operación posterior viaja a SuiteCRM con ese mismo token, de modo que SuiteCRM decide qué puede hacer.
/// </summary>
public sealed class LoopaLoginService(ILoopaIdentityGateway identity, ILoopaSessionStore sessions, TimeProvider time)
{
    /// <returns>null si las credenciales no son válidas.</returns>
    public async Task<LoopaSession?> LoginAsync(string username, string password, string commerceId, TimeSpan lifetime, CancellationToken ct)
    {
        var signIn = await identity.SignInAsync(username, password, commerceId, ct);
        if (signIn is null) return null;

        var commerce = signIn.Commerce
            ?? throw AppException.Forbidden("commerce_not_allowed", "El comercio no existe o el usuario no tiene acceso a él.");
        var session = new LoopaSession(Guid.NewGuid(), signIn.UserId, commerce.Id, commerce.SecurityGroupId, time.GetUtcNow().UtcDateTime + lifetime, commerce.Name, username.Trim());
        await sessions.CreateAsync(session, signIn.BackendCredential, ct);
        return session;
    }
}
