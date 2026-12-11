using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ApiGatewayPay.Core.Common;
using ApiGatewayPay.Core.Ports.Loopa;
using ApiGatewayPay.Infrastructure.SuiteCrm.Auth;
using Microsoft.Extensions.Options;

namespace ApiGatewayPay.Infrastructure.SuiteCrm;

/// <summary>
/// Cambio de contraseña del usuario autenticado contra SuiteCRM:
/// 1) Verifica la contraseña actual con grant password en SuiteCRM.
/// 2) Actualiza user_hash vía SuiteCRM REST v4_1 (/legacy/service/v4_1/rest.php) o V8 PATCH Users.
/// </summary>
public sealed class SuiteCrmPasswordService(
    SuiteCrmTokenClient tokens,
    SuiteCrmClientFactory clients,
    ILoopaSessionStore sessions,
    IHttpClientFactory httpFactory,
    IOptionsMonitor<LoopaOptions> options)
{
    public async Task ChangePasswordAsync(
        LoopaContext context,
        string currentPassword,
        string newPassword,
        CancellationToken ct)
    {
        var session = await sessions.GetActiveAsync(context.SessionId, ct)
            ?? throw new AppException(ErrorKind.Unauthorized, "unauthenticated", "Sesión expirada o revocada.");

        var username = await ResolveUsernameAsync(context, session, ct);

        // 1. Validar contraseña actual directamente contra SuiteCRM OAuth2
        try
        {
            _ = await tokens.PasswordAsync(username, currentPassword, ct);
        }
        catch (SuiteCrmCredentialsRejectedException)
        {
            throw AppException.Validation("invalid_current_password", "La contraseña actual no es correcta.");
        }

        // 2. Intentar actualización vía /legacy/service/v4_1/rest.php (login + set_entry Users)
        var baseUrl = options.CurrentValue.SuiteCrm.BaseUrl.TrimEnd('/');
        var http = httpFactory.CreateClient(SuiteCrmClient.HttpClientName);

        var sessionId = await LegacyLoginAsync(http, baseUrl, username, currentPassword, ct);
        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            var ok = await LegacySetPasswordAsync(http, baseUrl, sessionId, context.UserId, newPassword, ct);
            if (ok) return;
        }

        // 3. Respaldo: intentar PATCH V8 Users con la cuenta de servicio
        try
        {
            await clients.ForService().UpdateAsync(LoopaModule.Usuarios, context.UserId, new Dictionary<string, object?>
            {
                ["user_hash"] = Md5Hex(newPassword),
            }, ct);
        }
        catch (AppException ex) when (ex.Kind == ErrorKind.Validation || ex.Kind == ErrorKind.Forbidden)
        {
            throw AppException.Conflict("suitecrm_password_readonly",
                "SuiteCRM no habilitó escritura directa de user_hash vía API para este usuario. Verifica el permiso v4_1/V8 en SuiteCRM.");
        }
    }

    private async Task<string> ResolveUsernameAsync(LoopaContext context, LoopaSession session, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(session.Username)) return session.Username;
        var user = await clients.ForService().GetAsync(LoopaModule.Usuarios, context.UserId, ct);
        var uname = user?.GetString("user_name");
        if (!string.IsNullOrWhiteSpace(uname)) return uname;
        throw AppException.Validation("username_unavailable", "No se pudo identificar el nombre de usuario en SuiteCRM.");
    }

    private static async Task<string?> LegacyLoginAsync(HttpClient http, string baseUrl, string username, string password, CancellationToken ct)
    {
        var payload = JsonSerializer.Serialize(new
        {
            user_auth = new { user_name = username, password = Md5Hex(password) },
            application_name = "LoopaGateway",
        });
        var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["method"] = "login",
            ["input_type"] = "JSON",
            ["response_type"] = "JSON",
            ["rest_data"] = payload,
        });

        try
        {
            using var res = await http.PostAsync($"{baseUrl}/legacy/service/v4_1/rest.php", form, ct);
            if (!res.IsSuccessStatusCode) return null;
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct));
            return doc.RootElement.TryGetProperty("id", out var idProp) ? idProp.GetString() : null;
        }
        catch
        {
            return null;
        }
    }

    private static async Task<bool> LegacySetPasswordAsync(HttpClient http, string baseUrl, string sessionId, string userId, string newPassword, CancellationToken ct)
    {
        var payload = JsonSerializer.Serialize(new
        {
            session = sessionId,
            module_name = "Users",
            name_value_list = new[]
            {
                new { name = "id", value = userId },
                new { name = "user_hash", value = Md5Hex(newPassword) },
            },
        });
        var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["method"] = "set_entry",
            ["input_type"] = "JSON",
            ["response_type"] = "JSON",
            ["rest_data"] = payload,
        });

        try
        {
            using var res = await http.PostAsync($"{baseUrl}/legacy/service/v4_1/rest.php", form, ct);
            if (!res.IsSuccessStatusCode) return false;
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct));
            return doc.RootElement.TryGetProperty("id", out var idProp) && !string.IsNullOrWhiteSpace(idProp.GetString());
        }
        catch
        {
            return false;
        }
    }

    private static string Md5Hex(string input)
    {
        var bytes = MD5.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexStringLower(bytes);
    }
}
