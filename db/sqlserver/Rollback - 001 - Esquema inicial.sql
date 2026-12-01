/* =============================================================================
   ApiGatewayPay - Rollback - 001 - Esquema inicial
   Elimina las tablas técnicas del gateway: se cierran todas las sesiones y se pierden los webhooks pendientes.
   Ejecutar después de los rollbacks 005, 004, 003 y 002.
   ============================================================================= */
SET XACT_ABORT ON;
GO
DROP TABLE IF EXISTS dbo.refresh_tokens;
DROP TABLE IF EXISTS dbo.webhook_nonces;
DROP TABLE IF EXISTS dbo.webhook_inbox;
DROP TABLE IF EXISTS dbo.jobs;
GO
