/* =============================================================================
   ApiGatewayPay - 003 - Sesiones de Loopa (Auth:Mode=Loopa)
   Una fila por sesión de usuario en su comercio activo. Id = familia de refresh tokens (claim sid).
   BackendCredential guarda los tokens de SuiteCRM cifrados (AES-GCM) por la aplicación; nunca en claro.
   Generado desde el modelo EF Core:
     dotnet run --project src/ApiGatewayPay.Api --no-launch-profile -- --print-sqlserver-schema
   Requiere 001 y 002. Rollback: "Rollback - 003 - Sesiones Loopa.sql"
   ============================================================================= */
SET XACT_ABORT ON;
GO

IF OBJECT_ID('dbo.loopa_sessions', 'U') IS NULL
BEGIN
    CREATE TABLE [loopa_sessions] (
        [Id] uniqueidentifier NOT NULL,
        [UserId] nvarchar(64) NOT NULL,
        [CommerceId] nvarchar(64) NOT NULL,
        [SecurityGroupId] nvarchar(128) NOT NULL,
        [Role] nvarchar(32) NOT NULL,
        [Scopes] nvarchar(1024) NOT NULL,
        [BackendCredential] nvarchar(max) NOT NULL,
        [CredentialVersion] bigint NOT NULL,
        [CreatedAt] datetime2 NOT NULL,
        [ExpiresAt] datetime2 NOT NULL,
        [RevokedAt] datetime2 NULL,
        CONSTRAINT [PK_loopa_sessions] PRIMARY KEY ([Id])
    );
    CREATE INDEX [IX_loopa_sessions_UserId] ON [loopa_sessions] ([UserId]);
END
GO

/* Mínimo privilegio: la aplicación revoca sesiones con UPDATE; no necesita DELETE. */
IF DATABASE_PRINCIPAL_ID('agp_app') IS NULL CREATE ROLE agp_app;
GO
GRANT SELECT, INSERT, UPDATE ON dbo.loopa_sessions TO agp_app;
GO
