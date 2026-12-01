using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace ApiGatewayPay.Infrastructure.Persistence;

public sealed class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    public DbSet<JobEntity> Jobs => Set<JobEntity>();
    public DbSet<WebhookInboxEntity> WebhookInbox => Set<WebhookInboxEntity>();
    public DbSet<WebhookNonceEntity> WebhookNonces => Set<WebhookNonceEntity>();
    public DbSet<RefreshTokenEntity> RefreshTokens => Set<RefreshTokenEntity>();
    public DbSet<LoopaSessionEntity> LoopaSessions => Set<LoopaSessionEntity>();
    public DbSet<LoopaSaleRequestEntity> LoopaSaleRequests => Set<LoopaSaleRequestEntity>();
    public DbSet<LoopaInvoiceEntity> LoopaInvoices => Set<LoopaInvoiceEntity>();

    protected override void ConfigureConventions(ModelConfigurationBuilder b)
    {
        // Todas las fechas en UTC; al leer se marca Kind=Utc (SQLite las devuelve sin zona).
        b.Properties<DateTime>().HaveConversion<UtcConverter>();
        b.Properties<DateTime?>().HaveConversion<NullableUtcConverter>();
        b.Properties<JobStatus>().HaveConversion<string>().HaveMaxLength(32);
        b.Properties<string>().HaveMaxLength(512);
    }

    protected override void OnModelCreating(ModelBuilder m)
    {
        m.Entity<JobEntity>(e =>
        {
            e.ToTable("jobs");
            e.HasKey(x => x.Id);
            e.Property(x => x.Type).HasMaxLength(64);
            e.Property(x => x.Payload).HasMaxLength(4000);
            e.Property(x => x.LastError).HasMaxLength(512);
            e.HasIndex(x => new { x.Status, x.AvailableAt });
        });

        m.Entity<WebhookInboxEntity>(e =>
        {
            e.ToTable("webhook_inbox");
            e.HasKey(x => x.Id);
            e.Property(x => x.Provider).HasMaxLength(32);
            e.Property(x => x.EventId).HasMaxLength(128);
            e.Property(x => x.Reference).HasMaxLength(64);
            e.HasIndex(x => new { x.Provider, x.EventId }).IsUnique();
        });

        m.Entity<WebhookNonceEntity>(e =>
        {
            e.ToTable("webhook_nonces");
            e.HasKey(x => new { x.Provider, x.Nonce });
            e.Property(x => x.Provider).HasMaxLength(32);
            e.Property(x => x.Nonce).HasMaxLength(128);
            e.HasIndex(x => x.ExpiresAt);
        });

        m.Entity<RefreshTokenEntity>(e =>
        {
            e.ToTable("refresh_tokens");
            e.HasKey(x => x.Id);
            e.Property(x => x.TokenHash).HasMaxLength(64);
            e.HasIndex(x => x.TokenHash).IsUnique();
            e.HasIndex(x => x.FamilyId);
        });

        m.Entity<LoopaSessionEntity>(e =>
        {
            e.ToTable("loopa_sessions");
            e.HasKey(x => x.Id);
            e.Property(x => x.UserId).HasMaxLength(64);
            e.Property(x => x.CommerceId).HasMaxLength(64);
            e.Property(x => x.SecurityGroupId).HasMaxLength(128);
            e.Property(x => x.Role).HasMaxLength(32);
            e.Property(x => x.Scopes).HasMaxLength(1024);
            // Tokens JWT del backend cifrados: supera los 512 de la convención (> 4000 = nvarchar(max) en SQL Server).
            e.Property(x => x.BackendCredential).HasMaxLength(16384);
            e.Property(x => x.CredentialVersion).IsConcurrencyToken();
            e.HasIndex(x => x.UserId);
        });

        m.Entity<LoopaSaleRequestEntity>(e =>
        {
            e.ToTable("loopa_sale_requests");
            e.HasKey(x => new { x.CommerceId, x.IdempotencyKey }); // una sola venta por (comercio, Idempotency-Key)
            e.Property(x => x.CommerceId).HasMaxLength(64);
            e.Property(x => x.IdempotencyKey).HasMaxLength(64);
            e.Property(x => x.RequestHash).HasMaxLength(64);
            e.Property(x => x.Status).HasMaxLength(16);
            e.Property(x => x.SaleId).HasMaxLength(64);
            e.Property(x => x.ResultJson).HasMaxLength(16384);
        });

        m.Entity<LoopaInvoiceEntity>(e =>
        {
            e.ToTable("loopa_invoices");
            e.HasKey(x => new { x.CommerceId, x.SaleId });                          // una factura por venta
            e.HasIndex(x => new { x.CommerceId, x.Prefix, x.Number }).IsUnique();  // un número por factura
            e.Property(x => x.CommerceId).HasMaxLength(64);
            e.Property(x => x.SaleId).HasMaxLength(64);
            e.Property(x => x.Prefix).HasMaxLength(8);
            e.Property(x => x.ResolutionNumber).HasMaxLength(64);
            e.Property(x => x.InvoiceId).HasMaxLength(64);
            e.Property(x => x.Status).HasMaxLength(16);
        });
    }

    private sealed class UtcConverter() : ValueConverter<DateTime, DateTime>(
        v => v.Kind == DateTimeKind.Utc ? v : v.ToUniversalTime(),
        v => DateTime.SpecifyKind(v, DateTimeKind.Utc));

    private sealed class NullableUtcConverter() : ValueConverter<DateTime?, DateTime?>(
        v => v == null ? v : v.Value.Kind == DateTimeKind.Utc ? v : v.Value.ToUniversalTime(),
        v => v == null ? v : DateTime.SpecifyKind(v.Value, DateTimeKind.Utc));
}
