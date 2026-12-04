/*
    Reprocessar split pelo portal: fila no SQL, execucao no ProcessoMonitoraApiArquivos (115).
    Idempotente.
*/

IF COL_LENGTH(N'dbo.Notificacao_Remessa_Aprovacao', N'ReprocessSplitPendente') IS NULL
BEGIN
    ALTER TABLE dbo.Notificacao_Remessa_Aprovacao
        ADD ReprocessSplitPendente BIT NOT NULL
            CONSTRAINT DF_NotRemApr_ReprocessSplitPend DEFAULT (0);
END
GO

IF COL_LENGTH(N'dbo.Notificacao_Remessa_Aprovacao', N'DtReprocessSplitSolicitado') IS NULL
BEGIN
    ALTER TABLE dbo.Notificacao_Remessa_Aprovacao
        ADD DtReprocessSplitSolicitado DATETIME2(0) NULL;
END
GO

IF COL_LENGTH(N'dbo.Notificacao_Remessa_Aprovacao', N'ReprocessSplitOperador') IS NULL
BEGIN
    ALTER TABLE dbo.Notificacao_Remessa_Aprovacao
        ADD ReprocessSplitOperador NVARCHAR(128) NULL;
END
GO

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
     WHERE name = N'IX_Notificacao_Remessa_Aprovacao_ReprocessPendente'
       AND object_id = OBJECT_ID(N'dbo.Notificacao_Remessa_Aprovacao'))
BEGIN
    CREATE NONCLUSTERED INDEX IX_Notificacao_Remessa_Aprovacao_ReprocessPendente
        ON dbo.Notificacao_Remessa_Aprovacao (ReprocessSplitPendente, DtReprocessSplitSolicitado)
        WHERE ReprocessSplitPendente = 1;
END
GO
