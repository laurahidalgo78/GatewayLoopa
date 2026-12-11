using System.Reflection;
using ApiGatewayPay.Infrastructure.Platform;
using Microsoft.Extensions.Configuration;

namespace ApiGatewayPay.Tests.Unit;

public class EnvironmentGuardTests
{
    private static IConfiguration Config(Dictionary<string, string?> values) => new ConfigurationBuilder().AddInMemoryCollection(values).Build();

    private static Dictionary<string, string?> ValidProduction() => new()
    {
        ["Platform:Environment"] = "Production",
        ["Secrets:Provider"] = "Vault",
        ["Redis:ConnectionStringSecretName"] = "redis/connection-string",
        ["Security:RequireHttps"] = "true",
        ["Auth:Loopa:Issuer"] = "https://api.loopa.co",
        ["Auth:Loopa:SigningKeySecretName"] = "auth/loopa-signing-key",
        ["Loopa:SuiteCrm:BaseUrl"] = "https://crm.loopa.co",
        ["Loopa:OfflineBundle:SigningKeySecretName"] = "loopa/offline-bundle-signing-key",
    };

    [Fact]
    public void Valid_production_configuration_passes() => Assert.Empty(EnvironmentGuard.Validate(Config(ValidProduction())));

    [Theory]
    [InlineData("Secrets:Provider", "Config")]
    [InlineData("Redis:Provider", "InMemory")]  // se perderían sesiones, idempotencia y numeración DIAN al reiniciar
    [InlineData("Redis:ConnectionStringSecretName", "")]  // la contraseña de Redis no va en la configuración
    [InlineData("Security:RequireHttps", "false")]
    [InlineData("Auth:Loopa:SigningKeySecretName", "")]  // clave efímera
    [InlineData("Auth:Loopa:Issuer", "http://api.loopa.co")]
    [InlineData("Loopa:OfflineBundle:SigningKeySecretName", "")]  // las apps no podrían verificar el paquete
    [InlineData("Loopa:Payments:Adapter", "Mock")]  // QR de cobro simulado
    [InlineData("Loopa:Invoicing:Adapter", "Mock")]  // facturas DIAN simuladas
    [InlineData("DevSecrets:production/x", "leaked")]
    [InlineData("ExternalServices:mail:Enabled", "true")]
    public void Production_rejects_insecure_or_mixed_settings(string key, string value)
    {
        var cfg = ValidProduction();
        cfg[key] = value;
        if (key.StartsWith("ExternalServices", StringComparison.Ordinal)) cfg["ExternalServices:mail:Type"] = "email-console";
        Assert.NotEmpty(EnvironmentGuard.Validate(Config(cfg)));
    }

    [Fact]
    public void Production_accepts_suitecrm_over_tls_inside_an_allowed_private_network()
    {
        var cfg = ValidProduction();
        cfg["Loopa:SuiteCrm:Http:AllowedPrivateNetworks:0"] = "10.1.2.3/32";
        Assert.Empty(EnvironmentGuard.Validate(Config(cfg)));
    }

    [Theory]
    [InlineData("Loopa:SuiteCrm:BaseUrl", "http://10.1.2.3:8094")]
    [InlineData("Loopa:SuiteCrm:BaseUrl", "https://crm.sandbox.loopa.co")]
    [InlineData("Loopa:SuiteCrm:Http:RequireHttps", "false")]
    [InlineData("Loopa:SuiteCrm:Http:AllowPrivateNetworks", "true")]
    public void Production_rejects_insecure_suitecrm_settings(string key, string value)
    {
        var cfg = ValidProduction();
        cfg[key] = value;
        Assert.NotEmpty(EnvironmentGuard.Validate(Config(cfg)));
    }

    [Fact]
    public void EnsureValid_throws_and_lists_all_problems()
    {
        var cfg = ValidProduction();
        cfg["Loopa:Payments:Adapter"] = "Mock";
        cfg["Secrets:Provider"] = "Config";
        var ex = Assert.Throws<InvalidOperationException>(() => EnvironmentGuard.EnsureValid(Config(cfg)));
        Assert.Contains("Loopa:Payments:Adapter", ex.Message);
        Assert.Contains("Secrets:Provider", ex.Message);
    }
}

public class ArchitectureTests
{
    /// <summary>Regla hexagonal: el núcleo no depende de infraestructura, ASP.NET, EF Core ni clientes HTTP concretos.</summary>
    [Fact]
    public void Core_does_not_depend_on_adapters_or_frameworks()
    {
        var core = typeof(Core.CoreServiceCollectionExtensions).Assembly;
        var forbidden = new[] { "ApiGatewayPay.Infrastructure", "ApiGatewayPay.Api", "Microsoft.EntityFrameworkCore", "Microsoft.AspNetCore", "Polly", "Microsoft.Data" };
        var references = core.GetReferencedAssemblies().Select(a => a.Name!).ToList();
        Assert.DoesNotContain(references, r => forbidden.Any(f => r.StartsWith(f, StringComparison.Ordinal)));
    }

    [Fact]
    public void Every_external_service_type_is_discoverable()
    {
        var types = Infrastructure.External.ExternalServiceDiscovery.DiscoverTypes(typeof(Infrastructure.InfrastructureServiceCollectionExtensions).Assembly);
        Assert.Contains("email-console", types.Keys);
        Assert.Contains("signed-webhook", types.Keys);
        Assert.Contains("sms-gateway", types.Keys);
    }
}
