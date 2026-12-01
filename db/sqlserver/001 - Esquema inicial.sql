/* =============================================================================
   ApiGatewayPay - 001 - Esquema inicial (SQL Server 2019+ / Azure SQL)
   Tablas técnicas del gateway (los datos de negocio viven en SuiteCRM):
     - jobs: cola de trabajos (outbox) del procesamiento de webhooks.
     - refresh_tokens: refresh tokens con rotación y detección de reutilización.
     - webhook_inbox / webhook_nonces: deduplicación y anti-replay de los webhooks de la pasarela.
   Generado desde el modelo EF Core:
     dotnet run --project src/ApiGatewayPay.Api --no-launch-profile -- --print-sqlserver-schema
   Ejecutar con sqlcmd o SSMS (modo SQLCMD no requerido; usa lotes GO).
   Rollback: "Rollback - 001 - Esquema inicial.sql"
   ============================================================================= */
SET XACT_ABORT ON;
GO

CREATE TABLE [jobs] (
    [Id] uniqueidentifier NOT NULL,
    [Type] nvarchar(64) NOT NULL,
    [Payload] nvarchar(4000) NOT NULL,
    [Status] nvarchar(32) NOT NULL,
    [Attempts] int NOT NULL,
    [AvailableAt] datetime2 NOT NULL,
    [LockedUntil] datetime2 NULL,
    [LockedBy] nvarchar(512) NULL,
    [LastError] nvarchar(512) NULL,
    [CorrelationId] nvarchar(512) NOT NULL,
    [CreatedAt] datetime2 NOT NULL,
    [UpdatedAt] datetime2 NOT NULL,
    CONSTRAINT [PK_jobs] PRIMARY KEY ([Id])
);
GO

CREATE TABLE [refresh_tokens] (
    [Id] uniqueidentifier NOT NULL,
    [TokenHash] nvarchar(64) NOT NULL,
    [FamilyId] uniqueidentifier NOT NULL,
    [Subject] nvarchar(512) NOT NULL,
    [TenantId] nvarchar(512) NOT NULL,
    [Scopes] nvarchar(512) NOT NULL,
    [Amr] nvarchar(512) NOT NULL,
    [Acr] nvarchar(512) NOT NULL,
    [AuthTime] datetime2 NOT NULL,
    [CreatedAt] datetime2 NOT NULL,
    [ExpiresAt] datetime2 NOT NULL,
    [FamilyExpiresAt] datetime2 NOT NULL,
    [UsedAt] datetime2 NULL,
    [RevokedAt] datetime2 NULL,
    CONSTRAINT [PK_refresh_tokens] PRIMARY KEY ([Id])
);
GO

CREATE TABLE [webhook_inbox] (
    [Id] uniqueidentifier NOT NULL,
    [Provider] nvarchar(32) NOT NULL,
    [EventId] nvarchar(128) NOT NULL,
    [EventType] nvarchar(512) NOT NULL,
    [Reference] nvarchar(64) NULL,
    [ReceivedAt] datetime2 NOT NULL,
    [ProcessedAt] datetime2 NULL,
    [Result] nvarchar(512) NULL,
    CONSTRAINT [PK_webhook_inbox] PRIMARY KEY ([Id])
);
GO

CREATE TABLE [webhook_nonces] (
    [Provider] nvarchar(32) NOT NULL,
    [Nonce] nvarchar(128) NOT NULL,
    [ExpiresAt] datetime2 NOT NULL,
    CONSTRAINT [PK_webhook_nonces] PRIMARY KEY ([Provider], [Nonce])
);
GO

CREATE INDEX [IX_jobs_Status_AvailableAt] ON [jobs] ([Status], [AvailableAt]);
GO

CREATE INDEX [IX_refresh_tokens_FamilyId] ON [refresh_tokens] ([FamilyId]);
GO

CREATE UNIQUE INDEX [IX_refresh_tokens_TokenHash] ON [refresh_tokens] ([TokenHash]);
GO

CREATE UNIQUE INDEX [IX_webhook_inbox_Provider_EventId] ON [webhook_inbox] ([Provider], [EventId]);
GO

CREATE INDEX [IX_webhook_nonces_ExpiresAt] ON [webhook_nonces] ([ExpiresAt]);
GO
