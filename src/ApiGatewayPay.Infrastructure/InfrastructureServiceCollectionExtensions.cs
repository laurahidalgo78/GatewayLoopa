using ApiGatewayPay.Core.Common;
using ApiGatewayPay.Core.Ports.External;
using ApiGatewayPay.Core.Ports.Loopa;
using ApiGatewayPay.Core.Ports.Messaging;
using ApiGatewayPay.Core.Ports.Persistence;
using ApiGatewayPay.Core.Ports.Security;
using ApiGatewayPay.Core.UseCases.Loopa;
using ApiGatewayPay.Infrastructure.Crypto;
using ApiGatewayPay.Infrastructure.Events;
using ApiGatewayPay.Infrastructure.External;
using ApiGatewayPay.Infrastructure.Http;
using ApiGatewayPay.Infrastructure.Invoicing;
using ApiGatewayPay.Infrastructure.Messaging;
using ApiGatewayPay.Infrastructure.Openpay;
using ApiGatewayPay.Infrastructure.Platform;
using ApiGatewayPay.Infrastructure.Redis;
using ApiGatewayPay.Infrastructure.Secrets;
using ApiGatewayPay.Infrastructure.Security;
using ApiGatewayPay.Infrastructure.SuiteCrm;
using ApiGatewayPay.Infrastructure.SuiteCrm.Auth;
using ApiGatewayPay.Infrastructure.Tls;
using ApiGatewayPay.Infrastructure.Webhooks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace ApiGatewayPay.Infrastructure;

public static class InfrastructureServiceCollectionExtensions
{
    /// <summary>
    /// Composición de adaptadores. El backend es SuiteCRM; las demás implementaciones las decide SOLO la configuración
    /// (Loopa:Payments:Adapter, Loopa:Invoicing:Adapter, Secrets:Provider, Redis:Provider, ExternalServices:*).
    /// </summary>
    public static IServiceCollection AddInfrastructure(this IServiceCollection services, IConfiguration config)
    {
        services.Configure<PlatformOptions>(config.GetSection(PlatformOptions.Section));
        services.Configure<FeatureFlags>(config.GetSection(FeatureFlags.Section));
        services.Configure<SecretsOptions>(config.GetSection(SecretsOptions.Section));
        services.Configure<CryptoOptions>(config.GetSection(CryptoOptions.Section));
        services.Configure<QueueOptions>(config.GetSection(QueueOptions.Section));
        services.Configure<RedisOptions>(config.GetSection(RedisOptions.Section));
        services.Configure<LoopaOptions>(config.GetSection(LoopaOptions.Section));
        services.Configure<LoopaSaleOptions>(config.GetSection(LoopaSaleOptions.Section));
        services.Configure<LoopaSyncOptions>(config.GetSection(LoopaSyncOptions.Section));
        services.Configure<LoopaEventOptions>(config.GetSection(LoopaEventOptions.Section));
        services.AddMemoryCache();

        AddSecrets(services, config);
        services.AddSingleton<CertificateStore>();
        services.AddSingleton<IFieldProtector, AesGcmFieldProtector>();

        AddRedis(services, config);
        AddLoopa(services, config);

        services.AddExternalServices(config, typeof(InfrastructureServiceCollectionExtensions).Assembly);
        services.AddSingleton<IAlertNotifier, AlertNotifier>();

        if (config.GetValue("Workers:Enabled", true))
        {
            services.AddHostedService<JobWorker>();
            services.AddHostedService<CertificateMonitor>();
        }

        services.AddHealthChecks()
            .AddCheck<RedisHealthCheck>("redis", tags: ["ready"])
            .AddCheck<CertificateHealthCheck>("certificates", tags: ["ready"]);
        return services;
    }

    private static void AddSecrets(IServiceCollection services, IConfiguration config)
    {
        var options = config.GetSection(SecretsOptions.Section).Get<SecretsOptions>() ?? new();
        if (options.Provider == "Vault")
            services.AddHardenedHttpClient(VaultSecretProvider.HttpClientName,
                (config.GetSection("Secrets:Vault:Http").Get<OutboundHttpOptions>() ?? new()).WithHostsOf(options.Vault.Address));

        services.AddSingleton<ISecretProvider>(sp =>
        {
            ISecretProvider inner = options.Provider switch
            {
                "Config" => new ConfigurationSecretProvider(config),
                "Environment" => new EnvironmentVariableSecretProvider(),
                "File" => ActivatorUtilities.CreateInstance<FileSecretProvider>(sp),
                "Vault" => ActivatorUtilities.CreateInstance<VaultSecretProvider>(sp),
                _ => throw new InvalidOperationException($"Secrets:Provider desconocido: {options.Provider}"),
            };
            var cached = new CachingSecretProvider(inner, sp.GetRequiredService<IOptions<SecretsOptions>>(), sp.GetRequiredService<TimeProvider>());
            return new EnvironmentScopedSecretProvider(cached, sp.GetRequiredService<IOptions<PlatformOptions>>());
        });
    }

    /// <summary>Estado técnico del gateway en Redis (documento técnico §3.1); InMemory solo en desarrollo y pruebas.</summary>
    private static void AddRedis(IServiceCollection services, IConfiguration config)
    {
        var options = config.GetSection(RedisOptions.Section).Get<RedisOptions>() ?? new();
        _ = options.Provider switch
        {
            "Redis" => services
                .AddSingleton(sp => RedisServerStore.Connect(options, sp.GetRequiredService<ISecretProvider>()))
                .AddSingleton<IRedisStore, RedisServerStore>(),
            "InMemory" => services.AddSingleton<IRedisStore, InMemoryRedisStore>(),
            _ => throw new InvalidOperationException($"Redis:Provider desconocido: {options.Provider}"),
        };
        services.AddScoped<RedisUnitOfWork>();
        services.AddScoped<IUnitOfWork>(sp => sp.GetRequiredService<RedisUnitOfWork>());
        services.AddScoped<IWebhookInbox, RedisWebhookInbox>();
        services.AddScoped<IJobQueue, RedisJobQueue>();
        services.AddScoped<RefreshTokenService>();
    }

    private static void AddLoopa(IServiceCollection services, IConfiguration config)
    {
        var options = config.GetSection(LoopaOptions.Section).Get<LoopaOptions>() ?? new();
        var suiteCrm = options.SuiteCrm;
        if (suiteCrm.Validate() is { Count: > 0 } errors)
            throw new InvalidOperationException("Configuración de Loopa:SuiteCrm inválida:\n - " + string.Join("\n - ", errors));
        services.AddSingleton(new SuiteCrmCatalog(suiteCrm)); // nombres inválidos fallan aquí, al arrancar
        services.AddHardenedHttpClient(SuiteCrmClient.HttpClientName, suiteCrm.Http.WithHostsOf(suiteCrm.BaseUrl));
        services.AddHardenedHttpClient(SuiteCrmTokenClient.HttpClientName, suiteCrm.Http.WithHostsOf(suiteCrm.BaseUrl));
        services.AddSingleton<SuiteCrmTokenClient>();
        services.AddSingleton<ServiceAccountTokenSource>();
        services.AddSingleton<SuiteCrmClientFactory>();
        services.AddSingleton<ILoopaIdentityGateway, SuiteCrmIdentityGateway>();
        services.AddScoped<ILoopaSessionStore, RedisLoopaSessionStore>();
        services.AddScoped<ILoopaCommerceGateway, SuiteCrmCommerceGateway>();
        services.AddScoped<ILoopaCatalogGateway, SuiteCrmCatalogGateway>();
        services.AddScoped<ILoopaProductGateway, SuiteCrmProductGateway>();
        services.AddSingleton<ILoopaPublicProfileGateway, SuiteCrmPublicProfileGateway>();
        services.AddScoped<ILoopaSalesGateway, SuiteCrmSalesGateway>();
        services.AddScoped<ILoopaSaleRequestStore, RedisLoopaSaleRequestStore>();
        services.AddScoped<ILoopaTreasuryGateway, SuiteCrmTreasuryGateway>();
        services.AddScoped<ILoopaInvoiceGateway, SuiteCrmInvoiceGateway>();
        services.AddScoped<ILoopaCaseGateway, SuiteCrmCaseGateway>();
        services.AddScoped<SuiteCrmCustomerService>();
        services.AddScoped<SuiteCrmPasswordService>();
        services.AddScoped<ILoopaInvoiceStore, RedisLoopaInvoiceStore>();
        _ = options.Invoicing.Adapter switch
        {
            "None" => services.AddSingleton<ILoopaInvoicingProvider, UnavailableInvoicingProvider>(),
            "Mock" => services.AddSingleton<ILoopaInvoicingProvider, SimulatedInvoicingProvider>(),
            _ => throw new InvalidOperationException($"Loopa:Invoicing:Adapter desconocido: {options.Invoicing.Adapter}"),
        };
        _ = options.Payments.Adapter switch
        {
            "None" => services.AddSingleton<ILoopaQrPaymentProvider, UnavailableQrPaymentProvider>(),
            "Mock" => services.AddSingleton<ILoopaQrPaymentProvider, SimulatedQrPaymentProvider>(),
            _ => throw new InvalidOperationException($"Loopa:Payments:Adapter desconocido: {options.Payments.Adapter}"),
        };
        services.AddHealthChecks().AddCheck<SuiteCrmHealthCheck>("suitecrm", tags: ["ready"]);
        services.AddSingleton<WebhookVerifier>();
        services.AddSingleton<LoopaEventHub>();
        services.AddSingleton<ILoopaEventPublisher>(sp => sp.GetRequiredService<LoopaEventHub>());
    }
}
