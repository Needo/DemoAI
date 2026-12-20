-- Chat session index for DemoAI.
-- Idempotent: safe to re-run. Apply after db/01_identity_schema.sql and db/02_audit_schema.sql.
--
-- The app has no EF migrations - tables are created by these scripts - so this file is the
-- schema of record for ChatSessions and must stay in step with ApplicationDbContext.cs.
--
-- Storage policy: the conversation CONTENT lives in Hermes' own session storage (state.db),
-- not here. Each ChatSessions.Id is sent to Hermes as the X-Hermes-Session-Id header, Hermes
-- keeps and fills the history server-side, and the UI reads it back through the Hermes API
-- (GET /api/sessions/{id}/messages proxied by ChatController). This table is only the
-- per-user index Hermes cannot provide: which sessions exist, their titles and owners.
-- AuditEntries stay content-free as always (AuditTests.ChatTurn_RecordsSessionWithoutStoringContent).
USE [DemoAI];
GO

IF OBJECT_ID(N'dbo.ChatSessions') IS NULL
CREATE TABLE dbo.ChatSessions (
    Id         uniqueidentifier NOT NULL,
    UserId     nvarchar(450)    NOT NULL,
    Title      nvarchar(200)    NOT NULL,
    CreatedUtc datetime2(7)     NOT NULL,
    UpdatedUtc datetime2(7)     NOT NULL,
    CONSTRAINT PK_ChatSessions PRIMARY KEY (Id)
);
GO

-- The panel lists one user's sessions newest-first; without this index it is a scan + sort
-- once the table grows.
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_ChatSessions_UserId_UpdatedUtc' AND object_id = OBJECT_ID(N'dbo.ChatSessions'))
    CREATE INDEX IX_ChatSessions_UserId_UpdatedUtc ON dbo.ChatSessions (UserId, UpdatedUtc DESC);
GO

-- An earlier build of this feature copied message content into ChatMessages. That content is
-- now stored by Hermes instead, so the table is dropped on upgrade. Sessions created by that
-- build keep working: the same Guid is still the Hermes session id, and Hermes has been
-- recording its own copy of every turn all along.
IF OBJECT_ID(N'dbo.ChatMessages') IS NOT NULL
    DROP TABLE dbo.ChatMessages;
GO
