/*
    Vencimento e quantidade de registros (linhas tipo '2') por remessa/arquivo.
    Idempotente.
*/

IF COL_LENGTH('dbo.Hapvida_Remessa_Aprovacao', 'DtVencimento') IS NULL
    ALTER TABLE dbo.Hapvida_Remessa_Aprovacao ADD DtVencimento DATE NULL;
GO

IF COL_LENGTH('dbo.Hapvida_Remessa_Aprovacao', 'QtdRegistros') IS NULL
    ALTER TABLE dbo.Hapvida_Remessa_Aprovacao ADD QtdRegistros INT NULL;
GO

IF COL_LENGTH('dbo.Hapvida_Remessa_Arquivo', 'DtVencimento') IS NULL
    ALTER TABLE dbo.Hapvida_Remessa_Arquivo ADD DtVencimento DATE NULL;
GO

IF COL_LENGTH('dbo.Hapvida_Remessa_Arquivo', 'QtdRegistros') IS NULL
    ALTER TABLE dbo.Hapvida_Remessa_Arquivo ADD QtdRegistros INT NULL;
GO

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
     WHERE name = 'IX_Hapvida_Remessa_Aprovacao_Vencimento'
       AND object_id = OBJECT_ID('dbo.Hapvida_Remessa_Aprovacao'))
    CREATE NONCLUSTERED INDEX IX_Hapvida_Remessa_Aprovacao_Vencimento
        ON dbo.Hapvida_Remessa_Aprovacao (DtVencimento DESC, DtDownload DESC);
GO
