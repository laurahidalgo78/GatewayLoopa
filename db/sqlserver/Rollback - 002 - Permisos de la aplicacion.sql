/* ApiGatewayPay - Rollback - 002 - Permisos de la aplicación
   Ejecutar después de los rollbacks 005, 004 y 003 (que retiran los permisos sobre sus tablas). */
SET XACT_ABORT ON;
GO
IF DATABASE_PRINCIPAL_ID('agp_app') IS NOT NULL
BEGIN
    REVOKE SELECT, INSERT, UPDATE, DELETE ON dbo.jobs FROM agp_app;
    REVOKE SELECT, INSERT, UPDATE, DELETE ON dbo.webhook_inbox FROM agp_app;
    REVOKE SELECT, INSERT, UPDATE, DELETE ON dbo.webhook_nonces FROM agp_app;
    REVOKE SELECT, INSERT, UPDATE, DELETE ON dbo.refresh_tokens FROM agp_app;
    REVOKE ALTER ON SCHEMA::dbo FROM agp_app;
    DROP ROLE agp_app;
END
GO
