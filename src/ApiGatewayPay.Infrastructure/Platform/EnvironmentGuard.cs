using ApiGatewayPay.Infrastructure.External;
using ApiGatewayPay.Infrastructure.Http;
using ApiGatewayPay.Infrastructure.SuiteCrm;
using Microsoft.Extensions.Configuration;

namespace ApiGatewayPay.Infrastructure.Platform;

/// <summary>
/// Validación de arranque (fail-fast): la aplicación NO inicia si la configuración mezcla entornos o
/// deja activos componentes de desarrollo en producción. Es la barrera técnica principal contra
/// "credenciales de sandbox en producción" o "pasarela o facturación simuladas en producción".
/// </summary>
public static class EnvironmentGuard
{
    private static readonly string[] DefaultSandboxMarkers = ["sandbox", "test", "uat", "qa", "dev", "staging", "localhost", "mock"];

    public static IReadOnlyList<string> Validate(IConfiguration c)
    {
        var errors = new List<string>();
        var platform = c.GetSection(PlatformOptions.Section).Get<PlatformOptions>() ?? new();
        var loopa = c.GetSection(LoopaOptions.Section).Get<LoopaOptions>() ?? new();
        var sandboxMarkers = c.GetSection("Platform:SandboxHostMarkers").Get<string[]>() ?? DefaultSandboxMarkers;

        if (platform.Environment == PlatformEnvironment.Production)
        {
            // Una clave efímera invalida las sesiones en cada reinicio y no funciona con varias instancias.
            Require(errors, !string.IsNullOrWhiteSpace(c["Auth:Loopa:SigningKeySecretName"]),
                "Auth:Loopa:SigningKeySecretName es obligatorio en producción (clave de firma persistente).");
            Require(errors, Uri.TryCreate(c["Auth:Loopa:Issuer"], UriKind.Absolute, out var issuer) && issuer.Scheme == Uri.UriSchemeHttps,
                "Auth:Loopa:Issuer debe ser una URL https en producción.");
            // Las apps verifican el paquete offline con la clave pública embebida: debe ser estable.
            Require(errors, !string.IsNullOrWhiteSpace(c["Loopa:OfflineBundle:SigningKeySecretName"]),
                "Loopa:OfflineBundle:SigningKeySecretName es obligatorio en producción (firma del paquete offline).");
            Require(errors, c["Secrets:Provider"] is "Vault" or "File" or "Environment", "Secrets:Provider no puede ser Config en producción.");
            Require(errors, !c.GetSection("DevSecrets").GetChildren().Any(), "La sección DevSecrets debe estar vacía en producción.");
            // En memoria, las sesiones, la idempotencia y la numeración DIAN se perderían al reiniciar y no se compartirían entre instancias.
            Require(errors, (c["Redis:Provider"] ?? "Redis") == "Redis", "Redis:Provider debe ser Redis en producción (InMemory es solo de desarrollo).");
            Require(errors, !string.IsNullOrWhiteSpace(c["Redis:ConnectionStringSecretName"]),
                "Redis:ConnectionStringSecretName es obligatorio en producción (la cadena de conexión lleva la contraseña).");
            Require(errors, c.GetValue("Security:RequireHttps", false), "Security:RequireHttps debe ser true en producción.");

            // SuiteCRM puede vivir en la red interna (AllowedPrivateNetworks acotado), pero siempre con TLS:
            // por esta conexión viajan contraseñas de usuarios y tokens.
            CheckUrl(errors, "Loopa:SuiteCrm:BaseUrl", loopa.SuiteCrm.BaseUrl, sandboxMarkers);
            CheckHttp(errors, "Loopa:SuiteCrm:Http", loopa.SuiteCrm.Http);
            Require(errors, loopa.Payments.Adapter != "Mock", "Loopa:Payments:Adapter no puede ser Mock en producción (QR de cobro simulado).");
            Require(errors, loopa.Invoicing.Adapter != "Mock", "Loopa:Invoicing:Adapter no puede ser Mock en producción (facturas DIAN simuladas).");

            foreach (var s in c.GetSection(ExternalServiceDiscovery.Section).GetChildren())
            {
                var o = s.Get<ExternalServiceOptions>() ?? new();
                if (!o.Enabled) continue;
                Require(errors, !o.Type.Contains("console", StringComparison.OrdinalIgnoreCase) && !o.Type.Contains("mock", StringComparison.OrdinalIgnoreCase),
                    $"ExternalServices:{s.Key}: el tipo {o.Type} es de desarrollo.");
                CheckHttp(errors, $"ExternalServices:{s.Key}:Http", o.Http);
            }
        }
        return errors;
    }

    public static void EnsureValid(IConfiguration configuration)
    {
        var errors = Validate(configuration);
        if (errors.Count > 0)
            throw new InvalidOperationException("Configuración insegura, la aplicación no arranca:\n - " + string.Join("\n - ", errors));
    }

    private static void CheckUrl(List<string> errors, string key, string url, string[] markers)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
        {
            errors.Add($"{key} debe ser una URL https absoluta.");
            return;
        }
        var labels = uri.Host.Split('.', '-');
        if (labels.Any(l => markers.Contains(l, StringComparer.OrdinalIgnoreCase)))
            errors.Add($"{key} parece un host de sandbox/pruebas ({uri.Host}).");
    }

    private static void CheckHttp(List<string> errors, string key, OutboundHttpOptions o)
    {
        Require(errors, o.RequireHttps, $"{key}:RequireHttps debe ser true en producción.");
        Require(errors, !o.AllowPrivateNetworks, $"{key}:AllowPrivateNetworks debe ser false en producción.");
    }

    private static void Require(List<string> errors, bool condition, string message)
    {
        if (!condition) errors.Add(message);
    }
}
