IF OBJECT_ID('dbo.ComunicadoEspecial_ImportDraft', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.ComunicadoEspecial_ImportDraft
    (
        DraftId       UNIQUEIDENTIFIER NOT NULL CONSTRAINT PK_ComunicadoEspecial_ImportDraft PRIMARY KEY,
        Tipo          NVARCHAR(20)     NOT NULL,
        FileName      NVARCHAR(260)    NOT NULL,
        BlobPath      NVARCHAR(500)    NOT NULL,
        Status        NVARCHAR(20)     NOT NULL CONSTRAINT DF_ComunicadoEspecial_ImportDraft_Status DEFAULT ('Draft'),
        [RowCount]    INT              NOT NULL,
        ImportedBy    NVARCHAR(200)    NOT NULL,
        ImportedAt    DATETIME2(0)     NOT NULL CONSTRAINT DF_ComunicadoEspecial_ImportDraft_ImportedAt DEFAULT (SYSUTCDATETIME()),
        FileHash      VARBINARY(32)    NULL
    );
END;
GO

IF NOT EXISTS (
    SELECT 1
    FROM sys.indexes
    WHERE name = 'IX_ComunicadoEspecial_ImportDraft_ImportedAt'
      AND object_id = OBJECT_ID('dbo.ComunicadoEspecial_ImportDraft')
)
BEGIN
    CREATE INDEX IX_ComunicadoEspecial_ImportDraft_ImportedAt
        ON dbo.ComunicadoEspecial_ImportDraft (ImportedAt DESC);
END;
GO

IF NOT EXISTS (
    SELECT 1
    FROM sys.indexes
    WHERE name = 'IX_ComunicadoEspecial_ImportDraft_ImportedBy'
      AND object_id = OBJECT_ID('dbo.ComunicadoEspecial_ImportDraft')
)
BEGIN
    CREATE INDEX IX_ComunicadoEspecial_ImportDraft_ImportedBy
        ON dbo.ComunicadoEspecial_ImportDraft (ImportedBy);
END;
GO
