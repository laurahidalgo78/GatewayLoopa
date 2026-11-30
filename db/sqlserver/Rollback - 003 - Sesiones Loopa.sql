/* ApiGatewayPay - Rollback - 003 - Sesiones Loopa
   Cierra todas las sesiones de Loopa: los usuarios deberán iniciar sesión de nuevo. Ejecutar antes del Rollback 002. */
SET XACT_ABORT ON;
GO
IF DATABASE_PRINCIPAL_ID('agp_app') IS NOT NULL AND OBJECT_ID('dbo.loopa_sessions', 'U') IS NOT NULL
    REVOKE SELECT, INSERT, UPDATE ON dbo.loopa_sessions FROM agp_app;
GO
DROP TABLE IF EXISTS dbo.loopa_sessions;
GO
