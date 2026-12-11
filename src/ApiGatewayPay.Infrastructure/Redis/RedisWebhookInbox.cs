using ApiGatewayPay.Core.Ports.Persistence;
using Microsoft.Extensions.Options;

namespace ApiGatewayPay.Infrastructure.Redis;

/// <summary>
/// Agrupa las escrituras de la operación (bandeja de webhooks + cola de trabajos) en una sola transacción de Redis: nunca
/// queda un evento recibido sin su trabajo ni un trabajo sin su evento.
/// </summary>
public sealed class RedisUnitOfWork(IRedisStore redis) : IUnitOfWork
{
    internal RedisTransaction Pending { get; private set; } = new();

    public async Task SaveChangesAsync(CancellationToken ct)
    {
        var transaction = Pending;
        Pending = new();
        if (transaction.IsEmpty) return;
        // La única condición es que el evento no esté ya en la bandeja: otra petición lo registró al mismo tiempo.
        if (!await redis.CommitAsync(transaction)) throw new DuplicateKeyException("El evento ya estaba registrado.");
    }
}

/// <summary>Bandeja de webhooks (documento técnico §3.1): anti-replay por nonce y un registro por evento, durante RetentionDays.</summary>
public sealed class RedisWebhookInbox(IRedisStore redis, RedisUnitOfWork unitOfWork, IOptions<RedisOptions> options, TimeProvider time) : IWebhookInbox
{
    /// <summary>SET NX con vencimiento: comprobar y registrar el nonce es una sola operación.</summary>
    public Task<bool> TryRegisterNonceAsync(string provider, string nonce, DateTime expiresAt, CancellationToken ct)
    {
        var key = RedisKeys.WebhookNonce(provider, nonce);
        return redis.CommitAsync(new RedisTransaction().WhenMissing(key).SetString(key, "1", expiresAt - time.GetUtcNow().UtcDateTime));
    }

    public Task<bool> ExistsAsync(string provider, string eventId, CancellationToken ct) => redis.ExistsAsync(RedisKeys.WebhookEvent(provider, eventId));

    public void Add(WebhookInboxItem item)
    {
        var retention = TimeSpan.FromDays(options.Value.RetentionDays);
        var eventKey = RedisKeys.WebhookEvent(item.Provider, item.EventId);
        var key = RedisKeys.WebhookInbox(item.Id);
        unitOfWork.Pending
            .WhenMissing(eventKey)
            .SetString(eventKey, item.Id.ToString("N"), retention)
            .SetHash(key, ("provider", item.Provider), ("eventId", item.EventId), ("eventType", item.EventType), ("reference", item.Reference ?? ""),
                ("receivedAt", RedisFormat.Date(item.ReceivedAt)))
            .Expire(key, retention);
    }

    public async Task<WebhookInboxItem?> GetAsync(Guid id, CancellationToken ct) =>
        await redis.GetHashAsync(RedisKeys.WebhookInbox(id)) is { } w
            ? new WebhookInboxItem(id, w["provider"], w["eventId"], w["eventType"], RedisFormat.Optional(w, "reference"), RedisFormat.ParseDate(w["receivedAt"]))
            : null;

    public Task MarkProcessedAsync(Guid id, string result, CancellationToken ct)
    {
        var key = RedisKeys.WebhookInbox(id);
        return redis.CommitAsync(new RedisTransaction()
            .WhenExists(key)
            .SetHash(key, ("processedAt", RedisFormat.Date(time.GetUtcNow().UtcDateTime)), ("result", result)));
    }
}
