namespace ApiGatewayPay.Core.Ports.Messaging;

/// <summary>
/// Cola de trabajos asíncronos. Enqueue NO confirma: el trabajo se guarda en la misma transacción que
/// el cambio que lo origina (patrón outbox), así nunca hay un evento recibido sin su trabajo ni un trabajo sin su evento.
/// </summary>
public interface IJobQueue
{
    void Enqueue<TPayload>(string jobType, TPayload payload, TimeSpan? delay = null);
}

public interface IJobHandler
{
    string JobType { get; }

    Task<JobResult> HandleAsync(string payloadJson, JobContext context, CancellationToken ct);
}

public sealed record JobContext(Guid JobId, int Attempt, string CorrelationId);

public enum JobOutcome { Done, Retry, Dead }

public readonly record struct JobResult(JobOutcome Outcome, TimeSpan? RetryAfter = null, string? Reason = null)
{
    public static JobResult Done() => new(JobOutcome.Done);
    public static JobResult Retry(TimeSpan after, string reason) => new(JobOutcome.Retry, after, reason);
    public static JobResult Dead(string reason) => new(JobOutcome.Dead, null, reason);
}

public static class JobTypes
{
    public const string ProcessLoopaPaymentWebhook = "loopa.payment.webhook";
    public const string ProcessLoopaInvoiceWebhook = "loopa.invoice.webhook";
}

public sealed record WebhookJob(Guid InboxId);
