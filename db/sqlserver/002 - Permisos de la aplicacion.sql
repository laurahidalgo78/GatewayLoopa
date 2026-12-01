/* =============================================================================
   ApiGatewayPay - 002 - Permisos mínimos de la aplicación
   Rol agp_app: solo DML sobre las tablas del gateway y sin permisos DDL (los scripts 003-005 le dan
   acceso a sus propias tablas).
   Rollback: "Rollback - 002 - Permisos de la aplicacion.sql"
   ============================================================================= */
SET XACT_ABORT ON;
GO

IF DATABASE_PRINCIPAL_ID('agp_app') IS NULL CREATE ROLE agp_app;
GO
GRANT SELECT, INSERT, UPDATE, DELETE ON dbo.jobs TO agp_app;
GRANT SELECT, INSERT, UPDATE, DELETE ON dbo.webhook_inbox TO agp_app;
GRANT SELECT, INSERT, UPDATE, DELETE ON dbo.webhook_nonces TO agp_app;
GRANT SELECT, INSERT, UPDATE, DELETE ON dbo.refresh_tokens TO agp_app;
DENY ALTER ON SCHEMA::dbo TO agp_app;
GO

/* Usuario de la aplicación: preferir identidad administrada (Azure) o autenticación integrada (sin contraseña).
   Ejemplo con login SQL (la contraseña vive en el gestor de secretos, nunca en este script):
   CREATE USER agp_app_user FOR LOGIN agp_app_login;
   ALTER ROLE agp_app ADD MEMBER agp_app_user;
*/

/* Cifrado en reposo: habilitar TDE (Azure SQL lo trae activo) y backups cifrados.
   Las credenciales de SuiteCRM de cada sesión ya llegan cifradas (AES-256-GCM) desde la aplicación. */
