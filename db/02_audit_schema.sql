-- Audit trail table for DemoAI.
-- Idempotent: safe to re-run. Apply after db/01_identity_schema.sql.
--
-- The app has no EF migrations - tables are created by these scripts - so this file is the
-- schema of record for AuditEntries and must stay in step with ApplicationDbContext.cs.
USE [DemoAI];
GO

IF OBJECT_ID(N'dbo.AuditEntries') IS NULL
CREATE TABLE dbo.AuditEntries (
    Id            bigint IDENTITY(1,1) NOT NULL,
    TimestampUtc  datetime2(7)         NOT NULL,
    Category      nvarchar(50)         NOT NULL,
    Action        nvarchar(100)        NOT NULL,
    ActorUserId   nvarchar(450)        NULL,
    ActorName     nvarchar(256)        NULL,
    TargetId      nvarchar(450)        NULL,
    Details       nvarchar(2000)       NULL,
    CorrelationId nvarchar(64)         NULL,
    IpAddress     nvarchar(64)         NULL,
    CONSTRAINT PK_AuditEntries PRIMARY KEY (Id)
);
GO

-- Every search filters by date first, usually with a category as well. Without these the
-- table degrades into a scan once it grows past a few thousand rows.
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AuditEntries_TimestampUtc' AND object_id = OBJECT_ID(N'dbo.AuditEntries'))
    CREATE INDEX IX_AuditEntries_TimestampUtc ON dbo.AuditEntries (TimestampUtc DESC);
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AuditEntries_Category_TimestampUtc' AND object_id = OBJECT_ID(N'dbo.AuditEntries'))
    CREATE INDEX IX_AuditEntries_Category_TimestampUtc ON dbo.AuditEntries (Category, TimestampUtc DESC);
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AuditEntries_ActorUserId' AND object_id = OBJECT_ID(N'dbo.AuditEntries'))
    CREATE INDEX IX_AuditEntries_ActorUserId ON dbo.AuditEntries (ActorUserId);
GO
