/* ApiGatewayPay - Rollback - 005 - Numeración facturas Loopa
   ¡ATENCIÓN! Sin esta tabla el gateway volvería a numerar desde el inicio del rango y repetiría números ya emitidos ante la
   DIAN. Exporte la tabla y desactive la facturación antes de ejecutarlo. Ejecutar antes del Rollback 004. */
SET XACT_ABORT ON;
GO
IF DATABASE_PRINCIPAL_ID('agp_app') IS NOT NULL AND OBJECT_ID('dbo.loopa_invoices', 'U') IS NOT NULL
    REVOKE SELECT, INSERT, UPDATE ON dbo.loopa_invoices FROM agp_app;
GO
DROP TABLE IF EXISTS dbo.loopa_invoices;
GO
