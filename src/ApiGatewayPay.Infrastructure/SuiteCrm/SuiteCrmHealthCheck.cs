using ApiGatewayPay.Core.Common;
using ApiGatewayPay.Core.Ports.Backend;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace ApiGatewayPay.Infrastructure.SuiteCrm;

/// <summary>
/// Comprueba token de servicio + una lectura mínima (1 comercio). Degradado y no caído: el resto del gateway sigue atendiendo.
/// </summary>
public sealed class SuiteCrmHealthCheck(SuiteCrmClientFactory clients) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct = default)
    {
        try
        {
            await clients.ForService().ListAsync(LoopaModule.Comercios, new SuiteCrmQuery().Page(1, 1), ct);
            return HealthCheckResult.Healthy();
        }
        catch (Exception ex) when (ex is BackendUnavailableException or AppException)
        {
            return HealthCheckResult.Degraded(ex is SuiteCrmCredentialsRejectedException ? "suitecrm_credentials_rejected" : "suitecrm_unreachable");
        }
    }
}
