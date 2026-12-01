/* =============================================================================
   ApiGatewayPay - 004 - Idempotencia de ventas de Loopa (POST /api/v1/ventas)
   Una sola venta por (comercio, Idempotency-Key): la clave primaria lo garantiza aunque lleguen peticiones concurrentes.
   Status: Processing | Completed | NeedsReview. ResultJson repite la respuesta a un reintento con la misma clave.
   Generado desde el modelo EF Core:
     dotnet run --project src/ApiGatewayPay.Api --no-launch-profile -- --print-sqlserver-schema
   Requiere 001-003. Rollback: "Rollback - 004 - Idempotencia ventas Loopa.sql"
   ============================================================================= */
SET XACT_ABORT ON;
GO

IF OBJECT_ID('dbo.loopa_sale_requests', 'U') IS NULL
BEGIN
    CREATE TABLE [loopa_sale_requests] (
        [CommerceId] nvarchar(64) NOT NULL,
        [IdempotencyKey] nvarchar(64) NOT NULL,
        [RequestHash] nvarchar(64) NOT NULL,
        [Status] nvarchar(16) NOT NULL,
        [SaleId] nvarchar(64) NULL,
        [ResultJson] nvarchar(max) NULL,
        [StartedAt] datetime2 NOT NULL,
        [UpdatedAt] datetime2 NOT NULL,
        CONSTRAINT [PK_loopa_sale_requests] PRIMARY KEY ([CommerceId], [IdempotencyKey])
    );
END
GO

/* DELETE es necesario: una venta compensada libera su clave para que el cliente reintente. */
IF DATABASE_PRINCIPAL_ID('agp_app') IS NULL CREATE ROLE agp_app;
GO
GRANT SELECT, INSERT, UPDATE, DELETE ON dbo.loopa_sale_requests TO agp_app;
GO
