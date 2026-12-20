-- Runs against master by the SQL Server image's entrypoint, BEFORE db/01 and db/02, which both
-- open with `USE [DemoAI];` and would otherwise fail on a fresh instance.
--
-- The scripts reach this folder as /docker-entrypoint-initdb.d in filename order:
--   00-create-database.sql  (this file, from docker/sql-init/)
--   01-identity.sql         (mounted from db/01_identity_schema.sql)
--   02-audit.sql            (mounted from db/02_audit_schema.sql)
-- db/ stays the single source of truth for the schema - nothing is duplicated here.
--
-- Note: /docker-entrypoint-initdb.d only runs when the data volume is empty. To rebuild the
-- database from scratch: docker compose down -v && docker compose up -d

IF DB_ID(N'DemoAI') IS NULL
BEGIN
    CREATE DATABASE [DemoAI];
    PRINT 'Created database DemoAI';
END
ELSE
    PRINT 'Database DemoAI already exists';
GO
