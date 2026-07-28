-- Catalogo Recupera sincronizado pelo worker (portal Azure le do SQL)
-- Executar no banco do PortalEnvios (DefaultConnection)

IF OBJECT_ID(N'dbo.Recupera_ProcessCatalog', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.Recupera_ProcessCatalog (
        CatalogId             NVARCHAR(128)  NOT NULL CONSTRAINT PK_Recupera_ProcessCatalog PRIMARY KEY,
        ProcessName           NVARCHAR(256)  NOT NULL,
        ClassName             NVARCHAR(128)  NULL,
        MethodName            NVARCHAR(128)  NULL,
        Summary               NVARCHAR(2000) NOT NULL,
        DetailsJson           NVARCHAR(MAX)  NOT NULL,
        PipelineNote          NVARCHAR(1000) NULL,
        SourceHint            NVARCHAR(500)  NULL,
        HandlerSource         NVARCHAR(32)   NULL,
        SourceFile            NVARCHAR(256)  NULL,
        MethodSourceExcerpt   NVARCHAR(MAX)  NULL,
        UpdatedAtUtc          DATETIME2(3)   NOT NULL CONSTRAINT DF_Recupera_ProcessCatalog_UpdatedAt DEFAULT SYSUTCDATETIME()
    );

    CREATE INDEX IX_Recupera_ProcessCatalog_ProcessName
        ON dbo.Recupera_ProcessCatalog (ProcessName);
END
GO

IF OBJECT_ID(N'dbo.Recupera_ProcessCatalogMeta', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.Recupera_ProcessCatalogMeta (
        Id            INT            NOT NULL CONSTRAINT PK_Recupera_ProcessCatalogMeta PRIMARY KEY DEFAULT 1,
        LastSyncUtc   DATETIME2(3)   NOT NULL,
        ItemCount     INT            NOT NULL,
        SyncedBy      NVARCHAR(100)  NOT NULL,
        CONSTRAINT CK_Recupera_ProcessCatalogMeta_Single CHECK (Id = 1)
    );
END
GO
