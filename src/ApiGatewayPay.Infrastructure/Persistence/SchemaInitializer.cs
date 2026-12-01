using Microsoft.EntityFrameworkCore;

namespace ApiGatewayPay.Infrastructure.Persistence;

/// <summary>Solo desarrollo/pruebas: crea el esquema. En SQL Server use db/sqlserver/*.sql (permisos mínimos).</summary>
public static class SchemaInitializer
{
    public static async Task EnsureCreatedAsync(AppDbContext db, CancellationToken ct = default)
    {
        await db.Database.EnsureCreatedAsync(ct);
        // WAL: lecturas concurrentes con una escritura (API + worker sobre el mismo archivo).
        if (db.Database.IsSqlite()) await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;", ct);
    }

    /// <summary>Script DDL de SQL Server generado desde el modelo (base de db/sqlserver/).</summary>
    public static string GenerateSqlServerScript()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlServer("Server=.;Database=ApiGatewayPay;Integrated Security=true").Options;
        using var db = new AppDbContext(options);
        return db.Database.GenerateCreateScript();
    }
}
