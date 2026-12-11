using System.Text.Json;
using ApiGatewayPay.Core.Ports.Messaging;
using ApiGatewayPay.Infrastructure.Platform;
using ApiGatewayPay.Infrastructure.Redis;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ApiGatewayPay.Infrastructure.Messaging;

public sealed class QueueOptions
{
    public const string Section = "Queue";

    public bool Enabled { get; set; } = true;
    public int PollIntervalMilliseconds { get; set; } = 1000;
    public int BatchSize { get; set; } = 10;
    public int LeaseSeconds { get; set; } = 120;
    public int MaxAttempts { get; set; } = 20;
}

public enum JobStatus { Pending, Processing, Done, Dead }

/// <summary>
/// Cola de trabajos en Redis (documento técnico §3.1 y Fase 2: "cola de procesamiento de Webhooks en Redis"). Cada trabajo
/// es un hash y su id está en un sorted set ordenado por el momento en que puede procesarse. Enqueue escribe en la
/// transacción de la operación (<see cref="RedisUnitOfWork"/>): el trabajo y el evento que lo origina se guardan juntos.
/// </summary>
public sealed class RedisJobQueue(RedisUnitOfWork unitOfWork, TimeProvider time) : IJobQueue
{
    public void Enqueue<TPayload>(string jobType, TPayload payload, TimeSpan? delay = null)
    {
        var id = Guid.CreateVersion7();
        var now = time.GetUtcNow().UtcDateTime;
        var due = RedisFormat.Millis(now + (delay ?? TimeSpan.Zero));
        unitOfWork.Pending
            .SetHash(RedisKeys.Job(id), ("type", jobType), ("payload", JsonSerializer.Serialize(payload)), ("status", nameof(JobStatus.Pending)),
                ("attempts", "0"), ("due", RedisFormat.Number(due)), ("lockedBy", ""), ("correlationId", CorrelationContext.Id ?? CorrelationContext.NewId()),
                ("createdAt", RedisFormat.Date(now)))
            .AddToSortedSet(RedisKeys.ReadyJobs, id.ToString("N"), due);
    }
}

/// <summary>
/// Consume trabajos con arrendamiento (lease): varias instancias pueden correr a la vez sin procesar el mismo trabajo dos
/// veces de forma concurrente. Al tomar un trabajo, su puntaje pasa al fin del arrendamiento; si la instancia muere, el
/// trabajo vuelve a estar disponible entonces y otra lo retoma. Por eso los handlers son idempotentes (verifican el estado
/// antes de actuar). Los terminados vencen solos; los fallidos (dead-letter) se conservan en jobs:dead para revisión.
/// </summary>
public sealed class JobWorker(
    IRedisStore redis, IServiceScopeFactory scopes, IOptionsMonitor<QueueOptions> options, IOptions<RedisOptions> redisOptions, TimeProvider time,
    ILogger<JobWorker> logger) : BackgroundService
{
    private readonly string _workerId = $"{Environment.MachineName[..Math.Min(15, Environment.MachineName.Length)]}:{Guid.NewGuid():N}";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var processed = 0;
            try
            {
                if (options.CurrentValue.Enabled) processed = await ProcessBatchAsync(stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(ex, "Error en el ciclo del worker de trabajos");
            }
            if (processed == 0)
            {
                try { await Task.Delay(TimeSpan.FromMilliseconds(options.CurrentValue.PollIntervalMilliseconds), time, stoppingToken); }
                catch (OperationCanceledException) { break; }
            }
        }
    }

    public async Task<int> ProcessBatchAsync(CancellationToken ct)
    {
        var o = options.CurrentValue;
        // Pendientes ya disponibles y en proceso con el arrendamiento vencido: ambos tienen su puntaje en el pasado.
        var candidates = await redis.RangeByScoreAsync(RedisKeys.ReadyJobs, RedisFormat.Millis(time.GetUtcNow().UtcDateTime), o.BatchSize);
        var processed = 0;
        foreach (var id in candidates)
        {
            if (await TryProcessAsync(Guid.ParseExact(id, "N"), o, ct)) processed++;
        }
        return processed;
    }

    private async Task<bool> TryProcessAsync(Guid id, QueueOptions o, CancellationToken ct)
    {
        var key = RedisKeys.Job(id);
        var member = id.ToString("N");
        var now = time.GetUtcNow().UtcDateTime;
        if (await redis.GetHashAsync(key) is not { } job)
        {
            await redis.CommitAsync(new RedisTransaction().WhenMissing(key).RemoveFromSortedSet(RedisKeys.ReadyJobs, member));
            return false;
        }
        if (RedisFormat.ParseNumber(job["due"]) > RedisFormat.Millis(now)) return false;

        // Reclamo atómico: solo la instancia que todavía ve el mismo "due" lo toma.
        var attempts = (int)RedisFormat.ParseNumber(job["attempts"]) + 1;
        var leaseUntil = RedisFormat.Millis(now.AddSeconds(o.LeaseSeconds));
        var claimed = await redis.CommitAsync(new RedisTransaction()
            .WhenHashEquals(key, "due", job["due"])
            .SetHash(key, ("status", nameof(JobStatus.Processing)), ("due", RedisFormat.Number(leaseUntil)), ("lockedBy", _workerId),
                ("attempts", RedisFormat.Number(attempts)))
            .AddToSortedSet(RedisKeys.ReadyJobs, member, leaseUntil));
        if (!claimed) return false;

        var type = job["type"];
        var correlationId = job["correlationId"];
        using var scope = scopes.CreateScope();
        var handler = scope.ServiceProvider.GetServices<IJobHandler>().FirstOrDefault(h => h.JobType == type);
        CorrelationContext.Id = correlationId;
        using var logScope = logger.BeginScope(new Dictionary<string, object> { ["CorrelationId"] = correlationId, ["JobType"] = type, ["JobId"] = id });

        JobResult result;
        if (handler is null)
        {
            result = JobResult.Dead("no_handler");
        }
        else
        {
            try
            {
                result = await handler.HandleAsync(job["payload"], new JobContext(id, attempts, correlationId), ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // No se guarda el mensaje de la excepción (podría contener datos sensibles), solo su tipo.
                logger.LogError(ex, "Fallo procesando trabajo {JobType}", type);
                result = JobResult.Retry(Backoff(attempts), ex.GetType().Name);
            }
        }

        if (result.Outcome == JobOutcome.Retry && attempts >= o.MaxAttempts)
            result = JobResult.Dead("max_attempts:" + result.Reason);

        var finishedAt = time.GetUtcNow().UtcDateTime;
        var status = result.Outcome switch { JobOutcome.Done => JobStatus.Done, JobOutcome.Dead => JobStatus.Dead, _ => JobStatus.Pending };
        var error = result.Reason is { Length: > 500 } r ? r[..500] : result.Reason;
        // Solo cierra el trabajo quien lo tiene: si el arrendamiento venció y otra instancia lo tomó, no se pisa.
        var finish = new RedisTransaction()
            .WhenHashEquals(key, "lockedBy", _workerId)
            .SetHash(key, ("status", status.ToString()), ("lockedBy", ""), ("lastError", error ?? ""));
        switch (result.Outcome)
        {
            case JobOutcome.Retry:
                var due = RedisFormat.Millis(finishedAt + (result.RetryAfter ?? Backoff(attempts)));
                finish.SetHash(key, ("due", RedisFormat.Number(due))).AddToSortedSet(RedisKeys.ReadyJobs, member, due);
                break;
            case JobOutcome.Done:
                finish.RemoveFromSortedSet(RedisKeys.ReadyJobs, member).Expire(key, TimeSpan.FromDays(redisOptions.Value.RetentionDays));
                break;
            default:
                finish.RemoveFromSortedSet(RedisKeys.ReadyJobs, member).AddToSortedSet(RedisKeys.DeadJobs, member, RedisFormat.Millis(finishedAt));
                break;
        }
        await redis.CommitAsync(finish);

        Telemetry.AppMetrics.JobProcessed(type, result.Outcome.ToString());
        if (result.Outcome == JobOutcome.Dead)
            logger.LogWarning("Trabajo {JobType} enviado a dead-letter: {Reason}", type, result.Reason);
        return true;
    }

    /// <summary>Backoff exponencial con jitter completo para no sincronizar reintentos entre instancias.</summary>
    private static TimeSpan Backoff(int attempt) =>
        TimeSpan.FromMilliseconds(Random.Shared.Next(0, (int)Math.Min(300_000, 1000 * Math.Pow(2, Math.Min(attempt, 10)))));
}
