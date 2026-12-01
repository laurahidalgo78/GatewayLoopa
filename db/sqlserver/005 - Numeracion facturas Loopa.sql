/* =============================================================================
   ApiGatewayPay - 005 - Numeración de facturas electrónicas de Loopa
   (POST /api/v1/ventas/{id}/facturar-electronica)
   - PK (CommerceId, SaleId): una sola factura por venta.
   - Índice único (CommerceId, Prefix, Number): un número por factura dentro de la resolución.
   Un rechazo o una caída del proveedor reutiliza el número reservado: sin huecos en la numeración.
   Generado desde el modelo EF Core:
     dotnet run --project src/ApiGatewayPay.Api --no-launch-profile -- --print-sqlserver-schema
   Requiere 001-004. Rollback: "Rollback - 005 - Numeracion facturas Loopa.sql"
   ============================================================================= */
SET XACT_ABORT ON;
GO

IF OBJECT_ID('dbo.loopa_invoices', 'U') IS NULL
BEGIN
    CREATE TABLE [loopa_invoices] (
        [CommerceId] nvarchar(64) NOT NULL,
        [SaleId] nvarchar(64) NOT NULL,
        [Prefix] nvarchar(8) NOT NULL,
        [Number] bigint NOT NULL,
        [ResolutionNumber] nvarchar(64) NOT NULL,
        [InvoiceId] nvarchar(64) NULL,
        [Status] nvarchar(16) NOT NULL,
        [StartedAt] datetime2 NOT NULL,
        [UpdatedAt] datetime2 NOT NULL,
        CONSTRAINT [PK_loopa_invoices] PRIMARY KEY ([CommerceId], [SaleId])
    );
    CREATE UNIQUE INDEX [IX_loopa_invoices_CommerceId_Prefix_Number] ON [loopa_invoices] ([CommerceId], [Prefix], [Number]);
END
GO

/* La numeración nunca se borra: sin DELETE para la aplicación. */
IF DATABASE_PRINCIPAL_ID('agp_app') IS NULL CREATE ROLE agp_app;
GO
GRANT SELECT, INSERT, UPDATE ON dbo.loopa_invoices TO agp_app;
GO
