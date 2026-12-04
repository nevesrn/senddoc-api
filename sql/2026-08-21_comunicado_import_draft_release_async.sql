-- Liberação assíncrona de importação (campanhas grandes).
IF COL_LENGTH('dbo.ComunicadoEspecial_ImportDraft', 'ReleaseRequestedBy') IS NULL
    ALTER TABLE dbo.ComunicadoEspecial_ImportDraft ADD ReleaseRequestedBy NVARCHAR(200) NULL;
GO

IF COL_LENGTH('dbo.ComunicadoEspecial_ImportDraft', 'ReleaseAllowDuplicate') IS NULL
    ALTER TABLE dbo.ComunicadoEspecial_ImportDraft ADD ReleaseAllowDuplicate BIT NULL;
GO

IF COL_LENGTH('dbo.ComunicadoEspecial_ImportDraft', 'ReleaseStartedAt') IS NULL
    ALTER TABLE dbo.ComunicadoEspecial_ImportDraft ADD ReleaseStartedAt DATETIME2(0) NULL;
GO

IF COL_LENGTH('dbo.ComunicadoEspecial_ImportDraft', 'ReleaseCompletedAt') IS NULL
    ALTER TABLE dbo.ComunicadoEspecial_ImportDraft ADD ReleaseCompletedAt DATETIME2(0) NULL;
GO

IF COL_LENGTH('dbo.ComunicadoEspecial_ImportDraft', 'ReleaseProcessed') IS NULL
    ALTER TABLE dbo.ComunicadoEspecial_ImportDraft ADD ReleaseProcessed INT NULL;
GO

IF COL_LENGTH('dbo.ComunicadoEspecial_ImportDraft', 'ReleaseLoteId') IS NULL
    ALTER TABLE dbo.ComunicadoEspecial_ImportDraft ADD ReleaseLoteId BIGINT NULL;
GO

IF COL_LENGTH('dbo.ComunicadoEspecial_ImportDraft', 'ReleaseError') IS NULL
    ALTER TABLE dbo.ComunicadoEspecial_ImportDraft ADD ReleaseError NVARCHAR(MAX) NULL;
GO

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE name = 'IX_ComunicadoEspecial_ImportDraft_Releasing'
      AND object_id = OBJECT_ID('dbo.ComunicadoEspecial_ImportDraft')
)
BEGIN
    CREATE INDEX IX_ComunicadoEspecial_ImportDraft_Releasing
        ON dbo.ComunicadoEspecial_ImportDraft (Status, ReleaseStartedAt)
        WHERE Status = N'Releasing';
END;
GO
