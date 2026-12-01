using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using ApiGatewayPay.Core.Common;
using ApiGatewayPay.Core.Domain.Loopa;
using ApiGatewayPay.Core.Ports.Loopa;
using ApiGatewayPay.Core.Ports.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace ApiGatewayPay.Infrastructure.Persistence;

public sealed class EfUnitOfWork(AppDbContext db) : IUnitOfWork
{
    public async Task SaveChangesAsync(CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException ex)
        {
            db.ChangeTracker.Clear();
            throw new ConcurrencyConflictException("Conflicto de concurrencia.", ex);
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            db.ChangeTracker.Clear();
            throw new DuplicateKeyException("Clave duplicada.", ex);
        }
    }

    public static bool IsUniqueViolation(DbUpdateException ex) => ex.InnerException switch
    {
        SqliteException s => s.SqliteErrorCode == 19 && s.SqliteExtendedErrorCode is 2067 or 1555,
        SqlException s => s.Number is 2601 or 2627,
        _ => false,
    };
}

public sealed class EfWebhookInbox(AppDbContext db, TimeProvider time) : IWebhookInbox
{
    public async Task<bool> TryRegisterNonceAsync(string provider, string nonce, DateTime expiresAt, CancellationToken ct)
    {
        var now = time.GetUtcNow().UtcDateTime;
        if (await db.WebhookNonces.AnyAsync(n => n.Provider == provider && n.Nonce == nonce && n.ExpiresAt > now, ct))
            return false;
        db.WebhookNonces.Add(new WebhookNonceEntity { Provider = provider, Nonce = nonce, ExpiresAt = expiresAt });
        return true;
    }

    public Task<bool> ExistsAsync(string provider, string eventId, CancellationToken ct) =>
        db.WebhookInbox.AnyAsync(w => w.Provider == provider && w.EventId == eventId, ct);

    public void Add(WebhookInboxItem item) => db.WebhookInbox.Add(new WebhookInboxEntity
    {
        Id = item.Id, Provider = item.Provider, EventId = item.EventId, EventType = item.EventType, Reference = item.Reference,
        ReceivedAt = item.ReceivedAt,
    });

    public async Task<WebhookInboxItem?> GetAsync(Guid id, CancellationToken ct)
    {
        var e = await db.WebhookInbox.AsNoTracking().FirstOrDefaultAsync(w => w.Id == id, ct);
        return e is null ? null : new WebhookInboxItem(e.Id, e.Provider, e.EventId, e.EventType, e.Reference, e.ReceivedAt);
    }

    public async Task MarkProcessedAsync(Guid id, string result, CancellationToken ct)
    {
        var e = await db.WebhookInbox.FirstAsync(w => w.Id == id, ct);
        e.ProcessedAt = time.GetUtcNow().UtcDateTime;
        e.Result = result;
    }
}

public sealed class EfLoopaSessionStore(AppDbContext db, TimeProvider time) : ILoopaSessionStore
{
    public async Task CreateAsync(LoopaSession session, string backendCredential, CancellationToken ct)
    {
        db.LoopaSessions.Add(new LoopaSessionEntity
        {
            Id = session.Id, UserId = session.UserId, CommerceId = session.CommerceId, SecurityGroupId = session.SecurityGroupId,
            Role = session.Role, Scopes = string.Join(' ', session.Scopes), BackendCredential = backendCredential, CredentialVersion = 1,
            CreatedAt = time.GetUtcNow().UtcDateTime, ExpiresAt = session.ExpiresAt,
        });
        await db.SaveChangesAsync(ct);
    }

    public async Task<LoopaSession?> GetActiveAsync(Guid sessionId, CancellationToken ct)
    {
        var e = await Active(sessionId).AsNoTracking().FirstOrDefaultAsync(ct);
        return e is null ? null : new LoopaSession(e.Id, e.UserId, e.CommerceId, e.SecurityGroupId, e.Role,
            e.Scopes.Split(' ', StringSplitOptions.RemoveEmptyEntries), e.ExpiresAt);
    }

    public Task RevokeAsync(Guid sessionId, CancellationToken ct)
    {
        var now = time.GetUtcNow().UtcDateTime;
        return db.LoopaSessions.Where(x => x.Id == sessionId && x.RevokedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.RevokedAt, now).SetProperty(x => x.BackendCredential, ""), ct);
    }

    public Task<LoopaBackendCredential?> GetCredentialAsync(Guid sessionId, CancellationToken ct) =>
        Active(sessionId).Select(x => new LoopaBackendCredential(x.BackendCredential, x.CredentialVersion)).FirstOrDefaultAsync(ct);

    public async Task<bool> TryUpdateCredentialAsync(Guid sessionId, long expectedVersion, string newCredential, CancellationToken ct) =>
        await Active(sessionId).Where(x => x.CredentialVersion == expectedVersion)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.BackendCredential, newCredential).SetProperty(x => x.CredentialVersion, expectedVersion + 1), ct) == 1;

    private IQueryable<LoopaSessionEntity> Active(Guid sessionId)
    {
        var now = time.GetUtcNow().UtcDateTime;
        return db.LoopaSessions.Where(x => x.Id == sessionId && x.RevokedAt == null && x.ExpiresAt > now);
    }
}

public sealed class EfLoopaSaleRequestStore(AppDbContext db, TimeProvider time) : ILoopaSaleRequestStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    public async Task<SaleRequestRecord?> TryBeginAsync(string commerceId, string idempotencyKey, string requestHash, CancellationToken ct)
    {
        var now = time.GetUtcNow().UtcDateTime;
        db.LoopaSaleRequests.Add(new LoopaSaleRequestEntity
        {
            CommerceId = commerceId, IdempotencyKey = idempotencyKey, RequestHash = requestHash,
            Status = nameof(SaleRequestStatus.Processing), StartedAt = now, UpdatedAt = now,
        });
        try
        {
            await db.SaveChangesAsync(ct);
            return null;
        }
        catch (DbUpdateException ex) when (EfUnitOfWork.IsUniqueViolation(ex))
        {
            // Otra petición (o un intento anterior) ya tiene la clave: el índice único decide quién registra la venta.
            db.ChangeTracker.Clear();
            var e = await Request(commerceId, idempotencyKey).AsNoTracking().FirstAsync(ct);
            return new SaleRequestRecord(e.RequestHash, Enum.Parse<SaleRequestStatus>(e.Status), e.SaleId,
                e.ResultJson is null ? null : JsonSerializer.Deserialize<SaleResult>(e.ResultJson, Json), e.StartedAt);
        }
    }

    public async Task<bool> TryTakeOverAsync(string commerceId, string idempotencyKey, DateTime startedBefore, CancellationToken ct)
    {
        var now = time.GetUtcNow().UtcDateTime;
        return await Request(commerceId, idempotencyKey)
            .Where(x => x.Status == nameof(SaleRequestStatus.Processing) && x.StartedAt < startedBefore)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.StartedAt, now).SetProperty(x => x.UpdatedAt, now), ct) == 1;
    }

    public Task CompleteAsync(string commerceId, string idempotencyKey, SaleResult result, CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(result, Json);
        var now = time.GetUtcNow().UtcDateTime;
        return Request(commerceId, idempotencyKey).ExecuteUpdateAsync(s => s
            .SetProperty(x => x.Status, nameof(SaleRequestStatus.Completed))
            .SetProperty(x => x.SaleId, result.SaleId)
            .SetProperty(x => x.ResultJson, json)
            .SetProperty(x => x.UpdatedAt, now), ct);
    }

    public Task ReleaseAsync(string commerceId, string idempotencyKey, CancellationToken ct) =>
        Request(commerceId, idempotencyKey).Where(x => x.Status != nameof(SaleRequestStatus.Completed)).ExecuteDeleteAsync(ct);

    public Task MarkForReviewAsync(string commerceId, string idempotencyKey, string? saleId, CancellationToken ct)
    {
        var now = time.GetUtcNow().UtcDateTime;
        return Request(commerceId, idempotencyKey).ExecuteUpdateAsync(s => s
            .SetProperty(x => x.Status, nameof(SaleRequestStatus.NeedsReview))
            .SetProperty(x => x.SaleId, saleId)
            .SetProperty(x => x.UpdatedAt, now), ct);
    }

    private IQueryable<LoopaSaleRequestEntity> Request(string commerceId, string idempotencyKey) =>
        db.LoopaSaleRequests.Where(x => x.CommerceId == commerceId && x.IdempotencyKey == idempotencyKey);
}

public sealed class EfLoopaInvoiceStore(AppDbContext db, TimeProvider time) : ILoopaInvoiceStore
{
    private const int MaxAttempts = 5;

    public async Task<InvoiceReservation?> ReserveAsync(string commerceId, string saleId, InvoiceResolution resolution, CancellationToken ct)
    {
        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            if (await Invoice(commerceId, saleId).AsNoTracking().FirstOrDefaultAsync(ct) is { } existing) return Map(existing, existing: true);

            var last = await db.LoopaInvoices.Where(x => x.CommerceId == commerceId && x.Prefix == resolution.Prefix).MaxAsync(x => (long?)x.Number, ct);
            var next = Math.Max((last ?? 0) + 1, resolution.RangeStart);
            if (next > resolution.RangeEnd) return null;

            var now = time.GetUtcNow().UtcDateTime;
            var entity = new LoopaInvoiceEntity
            {
                CommerceId = commerceId, SaleId = saleId, Prefix = resolution.Prefix, Number = next, ResolutionNumber = resolution.ResolutionNumber,
                Status = nameof(InvoiceReservationStatus.Processing), StartedAt = now, UpdatedAt = now,
            };
            db.LoopaInvoices.Add(entity);
            try
            {
                await db.SaveChangesAsync(ct);
                return Map(entity, existing: false);
            }
            catch (DbUpdateException ex) when (EfUnitOfWork.IsUniqueViolation(ex))
            {
                // Otra venta tomó ese número u otra petición reservó esta venta: los índices únicos deciden; se vuelve a mirar.
                db.ChangeTracker.Clear();
            }
        }
        throw new ConcurrencyConflictException("No se pudo reservar un número de factura por concurrencia. Reintente.");
    }

    public async Task<bool> TryResumeAsync(string commerceId, string saleId, InvoiceReservation current, CancellationToken ct)
    {
        var now = time.GetUtcNow().UtcDateTime;
        var status = current.Status.ToString();
        return await Invoice(commerceId, saleId)
            .Where(x => x.Status == status && x.StartedAt == current.StartedAt)
            .ExecuteUpdateAsync(s => s
                .SetProperty(x => x.Status, nameof(InvoiceReservationStatus.Processing))
                .SetProperty(x => x.StartedAt, now)
                .SetProperty(x => x.UpdatedAt, now), ct) == 1;
    }

    public Task SetInvoiceIdAsync(string commerceId, string saleId, string invoiceId, CancellationToken ct)
    {
        var now = time.GetUtcNow().UtcDateTime;
        return Invoice(commerceId, saleId).ExecuteUpdateAsync(s => s.SetProperty(x => x.InvoiceId, invoiceId).SetProperty(x => x.UpdatedAt, now), ct);
    }

    public Task SetStatusAsync(string commerceId, string saleId, InvoiceReservationStatus status, CancellationToken ct)
    {
        var now = time.GetUtcNow().UtcDateTime;
        var value = status.ToString();
        return Invoice(commerceId, saleId).ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, value).SetProperty(x => x.UpdatedAt, now), ct);
    }

    private IQueryable<LoopaInvoiceEntity> Invoice(string commerceId, string saleId) =>
        db.LoopaInvoices.Where(x => x.CommerceId == commerceId && x.SaleId == saleId);

    private static InvoiceReservation Map(LoopaInvoiceEntity e, bool existing) =>
        new(e.Number, e.InvoiceId, Enum.Parse<InvoiceReservationStatus>(e.Status), e.StartedAt, existing);
}
