using ApiGatewayPay.Core.Ports.Messaging;
using ApiGatewayPay.Core.UseCases.Loopa;
using Microsoft.Extensions.DependencyInjection;

namespace ApiGatewayPay.Core;

public static class CoreServiceCollectionExtensions
{
    /// <summary>Casos de uso de Loopa (documento técnico §6).</summary>
    public static IServiceCollection AddCore(this IServiceCollection services)
    {
        services.AddSingleton(TimeProvider.System);
        services.AddScoped<LoopaLoginService>();
        services.AddScoped<LoopaCommerceService>();
        services.AddScoped<LoopaProductService>();
        services.AddScoped<LoopaPublicProfileService>();
        services.AddScoped<LoopaSaleRegistrar>();
        services.AddScoped<LoopaSaleService>();
        services.AddScoped<LoopaOfflineSyncService>();
        services.AddScoped<LoopaCaseService>();
        services.AddScoped<WebhookIngestion>();
        services.AddScoped<LoopaPaymentWebhookService>();
        services.AddScoped<LoopaPaymentConfirmationService>();
        services.AddScoped<IJobHandler, ProcessLoopaPaymentWebhookHandler>();
        services.AddScoped<LoopaTreasuryService>();
        services.AddScoped<LoopaInvoiceService>();
        services.AddScoped<LoopaInvoiceWebhookService>();
        services.AddScoped<LoopaInvoiceConfirmationService>();
        services.AddScoped<IJobHandler, ProcessLoopaInvoiceWebhookHandler>();
        return services;
    }
}
