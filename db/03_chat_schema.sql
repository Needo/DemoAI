-- Chat history tables for DemoAI.
-- Idempotent: safe to re-run. Apply after db/01_identity_schema.sql and db/02_audit_schema.sql.
--
-- The app has no EF migrations - tables are created by these scripts - so this file is the
-- schema of record for ChatSessions/ChatMessages and must stay in step with
-- ApplicationDbContext.cs.
--
-- This is a deliberate policy change: chat CONTENT used to live only in the Hermes agent, and
-- the audit trail recorded only that a turn happened. The left-side chat-history panel needs
-- per-user sessions in our own database, so content is stored here - in dedicated tables, NOT
-- in AuditEntries, which must stay content-free (see AuditTests.ChatTurn_RecordsSessionWithoutStoringContent).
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

IF OBJECT_ID(N'dbo.ChatMessages') IS NULL
CREATE TABLE dbo.ChatMessages (
    Id         bigint IDENTITY(1,1) NOT NULL,
    SessionId  uniqueidentifier     NOT NULL,
    Role       nvarchar(20)         NOT NULL,   -- 'user' | 'assistant'
    Content    nvarchar(max)        NOT NULL,
    CreatedUtc datetime2(7)         NOT NULL,
    CONSTRAINT PK_ChatMessages PRIMARY KEY (Id),
    CONSTRAINT FK_ChatMessages_ChatSessions FOREIGN KEY (SessionId)
        REFERENCES dbo.ChatSessions (Id) ON DELETE CASCADE
);
GO

-- Messages are always read per session in insertion order.
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_ChatMessages_SessionId_Id' AND object_id = OBJECT_ID(N'dbo.ChatMessages'))
    CREATE INDEX IX_ChatMessages_SessionId_Id ON dbo.ChatMessages (SessionId, Id);
GO
