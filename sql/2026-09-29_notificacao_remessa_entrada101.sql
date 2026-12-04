-- Rastreio da copia Email -> ENTRADA_NOTIFICACAO (101) na liberacao de envio.

IF COL_LENGTH('dbo.Notificacao_Remessa_Aprovacao', 'CaminhoEntrada101') IS NULL
    ALTER TABLE dbo.Notificacao_Remessa_Aprovacao ADD CaminhoEntrada101 NVARCHAR(1000) NULL;

IF COL_LENGTH('dbo.Notificacao_Remessa_Aprovacao', 'HashEntrada101') IS NULL
    ALTER TABLE dbo.Notificacao_Remessa_Aprovacao ADD HashEntrada101 CHAR(64) NULL;

IF COL_LENGTH('dbo.Notificacao_Remessa_Aprovacao', 'DtCopiaEntrada101') IS NULL
    ALTER TABLE dbo.Notificacao_Remessa_Aprovacao ADD DtCopiaEntrada101 DATETIME2(3) NULL;

GO
