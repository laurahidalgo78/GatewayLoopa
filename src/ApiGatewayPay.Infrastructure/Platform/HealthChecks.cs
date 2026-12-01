using ApiGatewayPay.Infrastructure.Persistence;
using ApiGatewayPay.Infrastructure.Tls;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace ApiGatewayPay.Infrastructure.Platform;

public sealed class DatabaseHealthCheck(AppDbContext db) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct = default) =>
        await db.Database.CanConnectAsync(ct) ? HealthCheckResult.Healthy() : HealthCheckResult.Unhealthy("database");
}

public sealed class CertificateHealthCheck(CertificateStore store, TimeProvider time) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct = default)
    {
        var now = time.GetUtcNow().UtcDateTime;
        var certs = store.Snapshot();
        if (certs.Any(c => c.NotAfter <= now)) return Task.FromResult(HealthCheckResult.Unhealthy("certificate_expired"));
        if (certs.Any(c => (c.NotAfter - now).TotalDays <= 7)) return Task.FromResult(HealthCheckResult.Degraded("certificate_expiring"));
        return Task.FromResult(HealthCheckResult.Healthy());
    }
}
