using System.Security.Claims;
using ApiGatewayPay.Api.Middleware;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.Extensions.Options;

namespace ApiGatewayPay.Api.Security;

public static class Policies
{
    public static string Scope(string scope) => "scope:" + scope;

    /// <summary>Una política por scope. La política por defecto exige autenticación (deny by default).</summary>
    public static void Register(AuthorizationOptions options)
    {
        foreach (var scope in Scopes.Loopa)
            options.AddPolicy(Scope(scope), p => p.RequireAuthenticatedUser().AddRequirements(new ScopeRequirement(scope)));
        options.FallbackPolicy = new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build();
    }
}

public sealed record ScopeRequirement(string Scope) : IAuthorizationRequirement;

public sealed class ScopeHandler(IOptionsMonitor<AuthOptions> options) : AuthorizationHandler<ScopeRequirement>
{
    protected override Task HandleRequirementAsync(AuthorizationHandlerContext context, ScopeRequirement requirement)
    {
        if (context.User.GetScopes(options.CurrentValue.Claims.Scope).Contains(requirement.Scope)) context.Succeed(requirement);
        return Task.CompletedTask;
    }
}

public static class PrincipalExtensions
{
    public static HashSet<string> GetScopes(this ClaimsPrincipal user, string claimName) =>
        user.FindAll(claimName).Concat(user.FindAll("scp"))
            .SelectMany(c => c.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries)).ToHashSet(StringComparer.Ordinal);
}

/// <summary>Respuestas 401/403 uniformes en problem+json.</summary>
public sealed class ProblemAuthorizationResultHandler : IAuthorizationMiddlewareResultHandler
{
    private readonly AuthorizationMiddlewareResultHandler _default = new();

    public async Task HandleAsync(RequestDelegate next, HttpContext context, AuthorizationPolicy policy, PolicyAuthorizationResult result)
    {
        if (result.Succeeded)
        {
            await _default.HandleAsync(next, context, policy, result);
            return;
        }

        if (result.Challenged)
        {
            await _default.HandleAsync(next, context, policy, result);
            Infrastructure.Telemetry.AppMetrics.AuthFailure("unauthenticated");
            await ProblemWriter.WriteAsync(context, StatusCodes.Status401Unauthorized, "unauthenticated", "Autenticación requerida o credenciales inválidas.");
            return;
        }

        Infrastructure.Telemetry.AppMetrics.AuthFailure("forbidden");
        await ProblemWriter.WriteAsync(context, StatusCodes.Status403Forbidden, "insufficient_scope", "No tiene permisos para esta operación.");
    }
}
