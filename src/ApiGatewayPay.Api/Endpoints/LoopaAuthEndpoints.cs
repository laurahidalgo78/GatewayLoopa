using ApiGatewayPay.Api.Contracts;
using ApiGatewayPay.Api.Middleware;
using ApiGatewayPay.Api.Security;
using ApiGatewayPay.Core.Common;
using ApiGatewayPay.Infrastructure.SuiteCrm;

namespace ApiGatewayPay.Api.Endpoints;

/// <summary>Autenticación de Loopa (documento técnico §6): login contra SuiteCRM, refresh con rotación, cambio de clave y logout.</summary>
public static class LoopaAuthEndpoints
{
    public static void MapLoopaAuthEndpoints(this IEndpointRouteBuilder app)
    {
        var auth = app.MapGroup("/api/v1/auth").WithTags("Loopa · Autenticación")
            .AllowAnonymous().RequireRateLimiting("auth").AddEndpointFilter<ValidationFilter>();

        auth.MapPost("/login", Login)
            .WithSummary("Inicia sesión con usuario y contraseña de SuiteCRM; resuelve el comercio y devuelve el JWT del gateway");
        auth.MapPost("/refresh", Refresh).WithSummary("Renueva el JWT; el refresh token se rota en cada uso");
        auth.MapPost("/logout", Logout).WithSummary("Cierra la sesión: revoca los refresh tokens y descarta los tokens de SuiteCRM");

        app.MapPost("/api/v1/auth/cambiar-clave", ChangePassword)
            .WithTags("Loopa · Autenticación")
            .RequireAuthorization()
            .RequireRateLimiting("auth")
            .AddEndpointFilter<ValidationFilter>()
            .WithSummary("Cambia la contraseña del usuario autenticado verificando la clave actual contra SuiteCRM");
    }

    private static async Task<IResult> ChangePassword(
        LoopaChangePasswordRequest body,
        HttpContext http,
        SuiteCrmPasswordService passwordService,
        CancellationToken ct)
    {
        if (body.ConfirmPassword is not null && body.NewPassword != body.ConfirmPassword)
            throw AppException.Validation("password_mismatch", "La confirmación de la nueva contraseña no coincide.");
        if (body.NewPassword == body.CurrentPassword)
            throw AppException.Validation("password_unchanged", "La nueva contraseña debe ser diferente a la actual.");

        await passwordService.ChangePasswordAsync(http.GetLoopaContext(), body.CurrentPassword, body.NewPassword, ct);
        return TypedResults.Ok(new { message = "Contraseña actualizada correctamente." });
    }

    private static async Task<IResult> Login(LoopaLoginRequest body, HttpContext http, LoopaTokenService tokens, CancellationToken ct)
    {
        var response = await tokens.LoginAsync(body.Username, body.Password, body.ComercioId?.Trim() ?? "", ct);
        // Mismo error para usuario inexistente, contraseña errada o bloqueo temporal (sin enumeración).
        return response is null ? await InvalidGrant(http) : TypedResults.Ok(response);
    }

    private static async Task<IResult> Refresh(LoopaRefreshRequest body, HttpContext http, LoopaTokenService tokens, CancellationToken ct)
    {
        var response = await tokens.RefreshAsync(body.RefreshToken, ct);
        return response is null ? await InvalidGrant(http) : TypedResults.Ok(response);
    }

    private static async Task<IResult> Logout(LoopaRefreshRequest body, LoopaTokenService tokens, CancellationToken ct)
    {
        await tokens.LogoutAsync(body.RefreshToken, ct);
        return TypedResults.Ok(); // como RFC 7009: siempre 200, exista o no el token
    }

    private static async Task<IResult> InvalidGrant(HttpContext http)
    {
        await ProblemWriter.WriteAsync(http, 400, "invalid_grant", "Credenciales o token inválidos.");
        return Results.Empty;
    }
}
