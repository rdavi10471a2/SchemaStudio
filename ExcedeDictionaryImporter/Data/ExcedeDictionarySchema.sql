-- =============================================================================
-- Excede data-dictionary catalog  (target database: VVGBI_Integrations)
-- Idempotent: safe to run repeatedly. Provisions the catalog tables, the TVP
-- types and the merge procs used by the Excede Dictionary Importer.
-- Merge is UPSERT-ONLY (no delete) and skips rows flagged IsCurated = 1, so a
-- re-import of an updated dictionary never clobbers hand-curated metadata.
-- =============================================================================

IF OBJECT_ID(N'dbo.Excede_Tables', N'U') IS NULL
    CREATE TABLE dbo.Excede_Tables
    (
        TableName      varchar(128)  NOT NULL CONSTRAINT PK_Excede_Tables PRIMARY KEY,
        Module         nvarchar(60)   NULL,
        BusinessName   nvarchar(200)  NULL,
        [Description]  nvarchar(4000) NULL,
        Grain          nvarchar(400)  NULL,
        PrimaryKeyText nvarchar(400)  NULL,
        IsCurated      bit            NOT NULL CONSTRAINT DF_Excede_Tables_IsCurated DEFAULT (0),
        UpdatedUtc     datetime2(0)  NOT NULL CONSTRAINT DF_Excede_Tables_UpdatedUtc DEFAULT (SYSUTCDATETIME())
    );
GO

IF OBJECT_ID(N'dbo.Excede_Columns', N'U') IS NULL
    CREATE TABLE dbo.Excede_Columns
    (
        TableName     varchar(128)  NOT NULL,
        ColumnName    varchar(128)  NOT NULL,
        Ordinal       int           NULL,
        BusinessName  nvarchar(200)  NULL,
        [Description] nvarchar(4000) NULL,
        IsSensitive   bit            NOT NULL CONSTRAINT DF_Excede_Columns_IsSensitive DEFAULT (0),
        IsFlag        bit            NOT NULL CONSTRAINT DF_Excede_Columns_IsFlag DEFAULT (0),
        IsTernary     bit            NOT NULL CONSTRAINT DF_Excede_Columns_IsTernary DEFAULT (0),
        FlagDecode    nvarchar(500)  NULL,
        IsCurated     bit            NOT NULL CONSTRAINT DF_Excede_Columns_IsCurated DEFAULT (0),
        UpdatedUtc    datetime2(0)  NOT NULL CONSTRAINT DF_Excede_Columns_UpdatedUtc DEFAULT (SYSUTCDATETIME()),
        CONSTRAINT PK_Excede_Columns PRIMARY KEY (TableName, ColumnName)
    );
GO

-- Evolve a catalog created by an earlier version: add the SPI / flag columns if they are missing.
IF COL_LENGTH(N'dbo.Excede_Columns', N'IsSensitive') IS NULL
    ALTER TABLE dbo.Excede_Columns ADD IsSensitive bit NOT NULL CONSTRAINT DF_Excede_Columns_IsSensitive DEFAULT (0);
GO
IF COL_LENGTH(N'dbo.Excede_Columns', N'IsFlag') IS NULL
    ALTER TABLE dbo.Excede_Columns ADD IsFlag bit NOT NULL CONSTRAINT DF_Excede_Columns_IsFlag DEFAULT (0);
GO
IF COL_LENGTH(N'dbo.Excede_Columns', N'IsTernary') IS NULL
    ALTER TABLE dbo.Excede_Columns ADD IsTernary bit NOT NULL CONSTRAINT DF_Excede_Columns_IsTernary DEFAULT (0);
GO
IF COL_LENGTH(N'dbo.Excede_Columns', N'FlagDecode') IS NULL
    ALTER TABLE dbo.Excede_Columns ADD FlagDecode nvarchar(500) NULL;
GO

IF TYPE_ID(N'dbo.Excede_Tables_TVP') IS NULL
    EXEC(N'
    CREATE TYPE dbo.Excede_Tables_TVP AS TABLE
    (
        TableName      varchar(128)  NOT NULL PRIMARY KEY,
        Module         nvarchar(60)   NULL,
        BusinessName   nvarchar(200)  NULL,
        [Description]  nvarchar(4000) NULL,
        Grain          nvarchar(400)  NULL,
        PrimaryKeyText nvarchar(400)  NULL
    );');
GO

-- The columns TVP evolves (SPI/flag columns added), so drop + recreate it. A table type can't be ALTERed and can't be
-- dropped while a proc references it, so drop the merge proc first; it is recreated (CREATE OR ALTER) below.
DROP PROCEDURE IF EXISTS dbo.Excede_Columns_Merge;
GO
DROP TYPE IF EXISTS dbo.Excede_Columns_TVP;
GO
CREATE TYPE dbo.Excede_Columns_TVP AS TABLE
(
    TableName     varchar(128)  NOT NULL,
    ColumnName    varchar(128)  NOT NULL,
    Ordinal       int           NULL,
    BusinessName  nvarchar(200)  NULL,
    [Description] nvarchar(4000) NULL,
    IsSensitive   bit           NOT NULL,
    IsFlag        bit           NOT NULL,
    IsTernary     bit           NOT NULL,
    FlagDecode    nvarchar(500) NULL,
    PRIMARY KEY (TableName, ColumnName)
);
GO

CREATE OR ALTER PROCEDURE dbo.Excede_Tables_Merge
    @rows dbo.Excede_Tables_TVP READONLY
AS
MERGE dbo.Excede_Tables AS tgt
USING @rows AS src
    ON tgt.TableName = src.TableName
WHEN MATCHED AND tgt.IsCurated = 0 THEN
    UPDATE SET tgt.Module         = src.Module,
               tgt.BusinessName   = src.BusinessName,
               tgt.[Description]   = src.[Description],
               tgt.Grain          = src.Grain,
               tgt.PrimaryKeyText = src.PrimaryKeyText,
               tgt.UpdatedUtc     = SYSUTCDATETIME()
WHEN NOT MATCHED BY TARGET THEN
    INSERT (TableName, Module, BusinessName, [Description], Grain, PrimaryKeyText)
    VALUES (src.TableName, src.Module, src.BusinessName, src.[Description], src.Grain, src.PrimaryKeyText);
GO

CREATE OR ALTER PROCEDURE dbo.Excede_Columns_Merge
    @rows dbo.Excede_Columns_TVP READONLY
AS
MERGE dbo.Excede_Columns AS tgt
USING @rows AS src
    ON tgt.TableName = src.TableName AND tgt.ColumnName = src.ColumnName
WHEN MATCHED AND tgt.IsCurated = 0 THEN
    UPDATE SET tgt.Ordinal       = src.Ordinal,
               tgt.BusinessName  = src.BusinessName,
               tgt.[Description]  = src.[Description],
               tgt.IsSensitive   = src.IsSensitive,
               tgt.IsFlag        = src.IsFlag,
               tgt.IsTernary     = src.IsTernary,
               tgt.FlagDecode    = src.FlagDecode,
               tgt.UpdatedUtc    = SYSUTCDATETIME()
WHEN NOT MATCHED BY TARGET THEN
    INSERT (TableName, ColumnName, Ordinal, BusinessName, [Description], IsSensitive, IsFlag, IsTernary, FlagDecode)
    VALUES (src.TableName, src.ColumnName, src.Ordinal, src.BusinessName, src.[Description], src.IsSensitive, src.IsFlag, src.IsTernary, src.FlagDecode);
GO
