using System.Text.Json;
using System.Text.Json.Serialization;
using ApiGatewayPay.Core.Domain.Loopa;
using ApiGatewayPay.Core.Ports.Loopa;
using ApiGatewayPay.Core.Ports.Persistence;
using Microsoft.Extensions.Options;

namespace ApiGatewayPay.Infrastructure.Redis;

/// <summary>
/// Sesión de un usuario de Loopa (sid en el JWT) con las credenciales de SuiteCRM cifradas (AES-GCM) por el adaptador.
/// Vence sola al terminar la sesión; cerrarla borra la clave y con ella la credencial.
/// </summary>
public sealed class RedisLoopaSessionStore(IRedisStore redis, TimeProvider time) : ILoopaSessionStore
{
    public Task CreateAsync(LoopaSession session, string backendCredential, CancellationToken ct)
    {
        var key = RedisKeys.Session(session.Id);
        return redis.CommitAsync(new RedisTransaction()
            .SetHash(key, ("user", session.UserId), ("username", session.Username ?? ""), ("commerce", session.CommerceId), ("commerceName", session.CommerceName ?? ""),
                ("securityGroup", session.SecurityGroupId ?? ""),
                ("credential", backendCredential), ("version", "1"), ("expiresAt", RedisFormat.Date(session.ExpiresAt)))
            .Expire(key, session.ExpiresAt - time.GetUtcNow().UtcDateTime));
    }

    public async Task<LoopaSession?> GetActiveAsync(Guid sessionId, CancellationToken ct) =>
        await ActiveAsync(sessionId) is { } s
            ? new LoopaSession(sessionId, s["user"], s["commerce"], RedisFormat.Optional(s, "securityGroup"), RedisFormat.ParseDate(s["expiresAt"]), RedisFormat.Optional(s, "commerceName"), RedisFormat.Optional(s, "username"))
            : null;

    public Task RevokeAsync(Guid sessionId, CancellationToken ct) => redis.CommitAsync(new RedisTransaction().Delete(RedisKeys.Session(sessionId)));

    public async Task<LoopaBackendCredential?> GetCredentialAsync(Guid sessionId, CancellationToken ct) =>
        await ActiveAsync(sessionId) is { } s ? new LoopaBackendCredential(s["credential"], RedisFormat.ParseNumber(s["version"])) : null;

    /// <summary>Solo una renovación concurrente gana: la que todavía ve la versión esperada.</summary>
    public Task<bool> TryUpdateCredentialAsync(Guid sessionId, long expectedVersion, string newCredential, CancellationToken ct)
    {
        var key = RedisKeys.Session(sessionId);
        return redis.CommitAsync(new RedisTransaction()
            .WhenHashEquals(key, "version", RedisFormat.Number(expectedVersion))
            .SetHash(key, ("credential", newCredential), ("version", RedisFormat.Number(expectedVersion + 1))));
    }

    private async Task<IReadOnlyDictionary<string, string>?> ActiveAsync(Guid sessionId) =>
        await redis.GetHashAsync(RedisKeys.Session(sessionId)) is { } s && RedisFormat.ParseDate(s["expiresAt"]) > time.GetUtcNow().UtcDateTime ? s : null;
}

/// <summary>Reserva de Idempotency-Key de una venta de Loopa: una sola venta por (comercio, clave), durante RetentionDays.</summary>
public sealed class RedisLoopaSaleRequestStore(IRedisStore redis, IOptions<RedisOptions> options, TimeProvider time) : ILoopaSaleRequestStore
{
    private const int MaxAttempts = 3;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };
    private static readonly string Processing = nameof(SaleRequestStatus.Processing);
    private static readonly string Completed = nameof(SaleRequestStatus.Completed);

    public async Task<SaleRequestRecord?> TryBeginAsync(string commerceId, string idempotencyKey, string requestHash, CancellationToken ct)
    {
        var key = RedisKeys.SaleRequest(commerceId, idempotencyKey);
        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            // Solo una petición crea la clave: las demás leen quién la tiene.
            if (await redis.CommitAsync(new RedisTransaction()
                    .WhenMissing(key)
                    .SetHash(key, ("hash", requestHash), ("status", Processing), ("startedAt", RedisFormat.Date(time.GetUtcNow().UtcDateTime)))
                    .Expire(key, TimeSpan.FromDays(options.Value.RetentionDays))))
                return null;

            if (await redis.GetHashAsync(key) is { } r)
                return new SaleRequestRecord(r["hash"], Enum.Parse<SaleRequestStatus>(r["status"]), RedisFormat.Optional(r, "saleId"),
                    RedisFormat.Optional(r, "result") is { } result ? JsonSerializer.Deserialize<SaleResult>(result, Json) : null,
                    RedisFormat.ParseDate(r["startedAt"]));
            // La clave se liberó entre los dos pasos: se intenta reservar otra vez.
        }
        throw new ConcurrencyConflictException("No se pudo reservar la Idempotency-Key por concurrencia. Reintente.");
    }

    public async Task<bool> TryTakeOverAsync(string commerceId, string idempotencyKey, DateTime startedBefore, CancellationToken ct)
    {
        var key = RedisKeys.SaleRequest(commerceId, idempotencyKey);
        if (await redis.GetHashAsync(key) is not { } r || r["status"] != Processing || RedisFormat.ParseDate(r["startedAt"]) >= startedBefore)
            return false;
        // Si otra petición la tomó primero, ya cambió startedAt.
        return await redis.CommitAsync(new RedisTransaction()
            .WhenHashEquals(key, "status", Processing)
            .WhenHashEquals(key, "startedAt", r["startedAt"])
            .SetHash(key, ("startedAt", RedisFormat.Date(time.GetUtcNow().UtcDateTime))));
    }

    public Task CompleteAsync(string commerceId, string idempotencyKey, SaleResult result, CancellationToken ct)
    {
        var key = RedisKeys.SaleRequest(commerceId, idempotencyKey);
        return redis.CommitAsync(new RedisTransaction()
            .WhenExists(key)
            .SetHash(key, ("status", Completed), ("saleId", result.SaleId), ("result", JsonSerializer.Serialize(result, Json))));
    }

    public Task ReleaseAsync(string commerceId, string idempotencyKey, CancellationToken ct)
    {
        var key = RedisKeys.SaleRequest(commerceId, idempotencyKey);
        return redis.CommitAsync(new RedisTransaction().WhenHashNotEquals(key, "status", Completed).Delete(key));
    }

    public Task MarkForReviewAsync(string commerceId, string idempotencyKey, string? saleId, CancellationToken ct)
    {
        var key = RedisKeys.SaleRequest(commerceId, idempotencyKey);
        return redis.CommitAsync(new RedisTransaction()
            .WhenExists(key)
            .SetHash(key, ("status", nameof(SaleRequestStatus.NeedsReview)), ("saleId", saleId ?? "")));
    }
}

/// <summary>
/// Número de factura electrónica reservado para una venta: una factura por venta y un número por factura, consecutivo por
/// (comercio, prefijo). No vence: la reserva impide facturar dos veces una venta y el contador impide repetir números ante la
/// DIAN. Por eso Redis debe tener persistencia (AOF) y maxmemory-policy noeviction.
/// </summary>
public sealed class RedisLoopaInvoiceStore(IRedisStore redis, TimeProvider time) : ILoopaInvoiceStore
{
    private const int MaxAttempts = 5;

    public async Task<InvoiceReservation?> ReserveAsync(string commerceId, string saleId, InvoiceResolution resolution, CancellationToken ct)
    {
        var key = RedisKeys.Invoice(commerceId, saleId);
        var sequence = RedisKeys.InvoiceSequence(commerceId, resolution.Prefix);
        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            if (await redis.GetHashAsync(key) is { } existing) return Map(existing, existing: true);

            var last = await redis.GetStringAsync(sequence);
            var next = Math.Max((last is null ? 0 : RedisFormat.ParseNumber(last)) + 1, resolution.RangeStart);
            if (next > resolution.RangeEnd) return null;

            // Número y reserva se escriben juntos y solo si nadie tomó ese número ni reservó esta venta; si no, se vuelve a mirar.
            var startedAt = time.GetUtcNow().UtcDateTime;
            var transaction = new RedisTransaction().WhenMissing(key);
            if (last is null) transaction.WhenMissing(sequence);
            else transaction.WhenStringEquals(sequence, last);
            transaction
                .SetString(sequence, RedisFormat.Number(next))
                .SetHash(key, ("prefix", resolution.Prefix), ("number", RedisFormat.Number(next)), ("resolution", resolution.ResolutionNumber),
                    ("status", nameof(InvoiceReservationStatus.Processing)), ("startedAt", RedisFormat.Date(startedAt)));
            if (await redis.CommitAsync(transaction))
                return new InvoiceReservation(next, null, InvoiceReservationStatus.Processing, RedisFormat.ParseDate(RedisFormat.Date(startedAt)), Existing: false);
        }
        throw new ConcurrencyConflictException("No se pudo reservar un número de factura por concurrencia. Reintente.");
    }

    public Task<bool> TryResumeAsync(string commerceId, string saleId, InvoiceReservation current, CancellationToken ct)
    {
        var key = RedisKeys.Invoice(commerceId, saleId);
        return redis.CommitAsync(new RedisTransaction()
            .WhenHashEquals(key, "status", current.Status.ToString())
            .WhenHashEquals(key, "startedAt", RedisFormat.Date(current.StartedAt))
            .SetHash(key, ("status", nameof(InvoiceReservationStatus.Processing)), ("startedAt", RedisFormat.Date(time.GetUtcNow().UtcDateTime))));
    }

    public Task SetInvoiceIdAsync(string commerceId, string saleId, string invoiceId, CancellationToken ct) => Update(commerceId, saleId, ("invoiceId", invoiceId));

    public Task SetStatusAsync(string commerceId, string saleId, InvoiceReservationStatus status, CancellationToken ct) =>
        Update(commerceId, saleId, ("status", status.ToString()));

    private Task<bool> Update(string commerceId, string saleId, (string Field, string Value) field)
    {
        var key = RedisKeys.Invoice(commerceId, saleId);
        return redis.CommitAsync(new RedisTransaction().WhenExists(key).SetHash(key, field));
    }

    private static InvoiceReservation Map(IReadOnlyDictionary<string, string> r, bool existing) =>
        new(RedisFormat.ParseNumber(r["number"]), RedisFormat.Optional(r, "invoiceId"), Enum.Parse<InvoiceReservationStatus>(r["status"]),
            RedisFormat.ParseDate(r["startedAt"]), existing);
}
