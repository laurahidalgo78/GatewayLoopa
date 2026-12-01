/* ApiGatewayPay - Rollback - 004 - Idempotencia ventas Loopa
   Sin esta tabla un reintento con la misma Idempotency-Key podría duplicar una venta: desactive Loopa antes de ejecutarlo.
   Ejecutar antes del Rollback 003. */
SET XACT_ABORT ON;
GO
IF DATABASE_PRINCIPAL_ID('agp_app') IS NOT NULL AND OBJECT_ID('dbo.loopa_sale_requests', 'U') IS NOT NULL
    REVOKE SELECT, INSERT, UPDATE, DELETE ON dbo.loopa_sale_requests FROM agp_app;
GO
DROP TABLE IF EXISTS dbo.loopa_sale_requests;
GO
